using System.Numerics;
using System.Reflection;
using Dalamud.Plugin;

namespace NavexBridge;

internal sealed class NavexRuntime
{
    private readonly object service;
    private readonly MethodInfo planAsync;
    private readonly PropertyInfo result, ground, mesh;
    private readonly Func<object?> current;
    private readonly Func<Vector3> position;
    private readonly Func<bool> diving, flying;
    private readonly Func<Vector3, bool> underwater;
    private readonly Func<Vector3, float, bool> onGround;
    private readonly object groundMode, flightMode, hybridMode;
    private readonly IGroundQuery floor;
    private readonly PathCodec paths;
    private readonly Func<ulong, bool> execute;
    private readonly Func<ulong> currentId;
    private readonly Func<ulong, string?> planState;
    private readonly Action stop;
    private readonly Func<bool> running;
    private readonly Func<List<Vector3>> remaining;
    private readonly Func<object?> activePath;
    private readonly Func<int> activeIndex;
    private object? ownedPath;
    private bool nativePath;
    public Func<long> Epoch { get; }
    public Func<bool> IsCurrent { get; private init; } = () => true;
    public string GroundBackend => mesh.Name;

    public NavexControls Controls { get; init; } = null!;
    private readonly Func<bool> allowed;
    private readonly Action<bool> setAllowed;
    public bool MovementAllowed { get => allowed(); set => setAllowed(value); }
    private readonly RoutePlanner planner;

    public static NavexRuntime Bind(IExposedPlugin plugin, IDalamudPluginInterface pi)
    {
        var local = ReflectionAccess.Field(plugin, "<plugin>P");
        var field = ReflectionAccess.FindField(local, "instance");
        var instance = field.GetValue(local) ?? throw new InvalidOperationException("Navex is unloading");
        var provider = (IServiceProvider)ReflectionAccess.Field(instance, "serviceProvider");
        var assembly = instance.GetType().Assembly;
        object Get(string name) => provider.GetService(assembly.Require("Navex." + name))
            ?? throw new InvalidOperationException("Missing Navex service " + name);
        return new(Get("Runtime.NavDataStore"), Get("Runtime.NavigationService"), Get("Runtime.NavigationPlanStore"),
            Get("Runtime.NavigationMoveExecutor"), Get("Game.GameWorldState"), Get("Game.GameControlService"),
            pi.GetIpcSubscriber<ulong, bool>("Navex.Move.Execute").InvokeFunc,
            pi.GetIpcSubscriber<object>("Navex.Move.Stop").InvokeAction, provider.GetService)
        {
            Controls = new(Get("Hosting.PluginConfigStore"), Get("UI.Windows.MainWindow"), Get("Game.GameWorldState")),
            // A reload can replace LocalPlugin.instance between two consecutive framework updates.
            IsCurrent = () => ReferenceEquals(field.GetValue(local), instance)
        };
    }

    internal NavexRuntime(object data, object service, object store, object executor, object world, object control,
        Func<ulong, bool> execute, Action stop, Func<Type, object?> resolve)
    {
        this.service = service;
        this.execute = execute;
        this.stop = stop;
        Epoch = data.Getter<long>("SessionEpoch");
        current = data.Getter<object?>("Current");
        ground = data.GetType().Property("Current").PropertyType.Property("Ground");
        if (ground.PropertyType.GetProperty("Surface") is { } surface)
        {
            mesh = surface;
            floor = SurfaceQuery.Bind(surface.PropertyType);
        }
        else
        {
            mesh = ground.PropertyType.Property("Mesh");
            floor = new FloorQuery(mesh.PropertyType, ground.PropertyType.Assembly);
        }
        paths = new(store);
        position = world.Getter<Vector3>("ReferencePosition");
        // 1.0 moved the condition + movement-state checks into GameControlService.
        Func<bool> State(string name) => executor.GetType().GetProperty(name,
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public) is { } property
            ? property.GetMethod!.CreateDelegate<Func<bool>>(executor)
            : control.GetType().Method(name).CreateDelegate<Func<bool>>(control);
        diving = State("IsDiving");
        flying = State("IsFlying");
        currentId = executor.Getter<ulong>("CurrentPlanID");
        var info = store.GetType().Method("GetInfo", typeof(ulong));
        var state = info.ReturnType.Property("State");
        planState = id => state.GetValue(info.Invoke(store, [id]))?.ToString();
        running = executor.Getter<bool>("IsRunning");
        allowed = executor.Getter<bool>("MovementAllowed");
        setAllowed = executor.GetType().Property("MovementAllowed").SetMethod!.CreateDelegate<Action<bool>>(executor);
        planner = new(data, service, control, resolve);
        remaining = executor.Getter<List<Vector3>>("Waypoints");
        activePath = executor.GetType().Method("GetActivePath").CreateDelegate<Func<object?>>(executor);
        activeIndex = executor.GetType().Method("GetActiveStepIndex").CreateDelegate<Func<int>>(executor);
        underwater = service.GetType().Method("IsUnderWater", typeof(Vector3)).CreateDelegate<Func<Vector3, bool>>(service);
        onGround = service.GetType().Method("IsPointOnGroundMesh", typeof(Vector3), typeof(float))
            .CreateDelegate<Func<Vector3, float, bool>>(service);
        planAsync = service.GetType().GetMethod("PlanAsync") ?? throw new MissingMethodException("PlanAsync");
        result = planAsync.ReturnType.Property("Result");
        var mode = planAsync.GetParameters().Single(p => p.ParameterType.IsEnum).ParameterType;
        groundMode = Enum.Parse(mode, "Ground");
        flightMode = Enum.Parse(mode, "Flight");
        hybridMode = Enum.Parse(mode, "Hybrid");
    }

    public Vector3? Floor(Vector3 p, bool allowUnreachable, float range)
    {
        if (current() is not { } snapshot || ground.GetValue(snapshot) is not { } terrain) return null;
        return floor.Find(mesh.GetValue(terrain)!, p, allowUnreachable, range);
    }

    private object? Mesh => current() is { } snapshot && ground.GetValue(snapshot) is { } terrain
        ? mesh.GetValue(terrain) : null;

    public Vector3? Nearest(Vector3 p, float xz, float height, bool allow) =>
        Mesh is { } m ? floor.NearestPoint(m, p, xz, height, allow) : null;

    public bool Contains(Vector3 p, float height, bool allow) =>
        Mesh is { } m && floor.Contains(m, p, height, allow);

    public Vector3? Flag() => Controls.Flag() is { } p ? Floor(new(p.X, 1024, p.Y), true, 5) : null;

    public (Vector3, Vector3) Bitmap(List<Vector3> starts, string file, float size, Vector3? min = null, Vector3? max = null) =>
        floor.Bitmap(Mesh ?? throw new InvalidOperationException("Ground mesh not ready"), starts, file, size, min, max);

    // Match HybridPlanner's landing test. A flight may intentionally end in
    // mid-air (Questionable also offsets some destinations for its own LandTask).
    private bool GroundTarget(Vector3 to, float range) => range == 0 && onGround(to, 2f);

    // In 1.0 even Move.To(Flight) adds Land and discards the approach radius near a floor.
    public bool NeedsExplicitPlan(Vector3 to, bool fly, float range) => !diving() &&
        (fly ? (range == 0 || planner.Unified) && !underwater(to) && onGround(to, 2f) : flying());

    public int Mode(Vector3 to, bool fly) =>
        Convert.ToInt32(!fly ? groundMode : diving() || underwater(to) ? hybridMode : flightMode);
    public ulong CurrentId => currentId();
    // Navex.ExecutePath can be running without a plan-store ID.
    public bool OccupiedByOther(ulong id)
    {
        var current = currentId();
        return current == 0 ? running() : current != id;
    }
    public string? PlanState(ulong id) => planState(id);
    public bool Diving => diving();
    public bool Flying => flying();
    public bool FlightAllowed => planner.FlightAllowed;
    public bool IsLandable(Vector3 point) => LandingBelow(point) != null;
    public bool AcceptsSteps(Route route, bool jumps, bool walkOnly, float maxDrop) =>
        paths.AcceptsSteps(route.Path, jumps, walkOnly, maxDrop);
    public void Release(ulong id) => paths.Release(id);

    private Vector3? LandingBelow(Vector3 start)
    {
        // Don't snap up to a bridge overhead or descend through a higher, unwalkable surface.
        return Mesh is { } m && floor.LandingBelow(m, start) is { } p && onGround(p, 0.25f) ? p : null;
    }

    public async Task<Route> Plan(Vector3 from, Vector3 to, bool fly, float range, CancellationToken token, AvoidZone? avoid = null)
    {
        var inDive = diving();
        var inFlight = flying();
        var nearPlayer = Vector3.DistanceSquared(from, Position) <= 4;
        var dive = fly && (inDive || underwater(from) || underwater(to));
        var land = fly && !dive && GroundTarget(to, range);
        object mode = !fly ? groundMode : dive || land ? hybridMode : flightMode;
        var epoch = Epoch();
        var links = planner.CaptureLinks();
        if (!fly && inFlight && !inDive && nearPlayer)
        {
            if (LandingBelow(from) is not { } touchdown) return paths.NoLanding(to, range);
            from = touchdown;
        }
        if (avoid is not { Radius: > 0 } zone)
        {
            var task = dive && !planner.Unified ? (Task)planAsync.Invoke(service, [from, to, mode, range, token])!
                : planner.Start(from, to, mode, range, null, links, token, nearPlayer ? inDive : null, nearPlayer ? inFlight : null);
            var route = await ReadRoute(task, !fly && range == 0 ? from : null).ConfigureAwait(false);
            if (!route.IsPartial) return route;
            return await RefineGround(route, from, to, links, epoch, token).ConfigureAwait(false);
        }

        // Navex treats avoidance as a cost. On a large convex polygon it may still pick a straight line.
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(8));
        var direct = await ReadRoute(planner.Start(from, to, mode, range, zone, links, budget.Token,
            nearPlayer ? inDive : null, nearPlayer ? inFlight : null)).ConfigureAwait(false);
        if (zone.Clear(from, direct.Ends, fly)) return direct;
        // Retry only pure mesh / volume searches off-thread. A landing can keep
        // its native final descent when the collision is on the airborne leg.
        Route? descent = null;
        if (Equals(mode, hybridMode))
        {
            if (!land || !nearPlayer || !inFlight) return new(direct.Path, []);
            descent = paths.LandingTail(direct);
            if (descent == null || !zone.Clear(direct.Ends[^2], descent.Ends, true)) return new(direct.Path, []);
            mode = flightMode;
            to = direct.Ends[^2];
        }
        foreach (var via in zone.Detours(from, to, fly))
        {
            if (!zone.Clear(from, [via, to], fly)) continue;
            budget.Token.ThrowIfCancellationRequested();
            if (epoch != Epoch()) throw new OperationCanceledException();
            var first = await ReadRoute(planner.Start(from, via, mode, 0, zone, links, budget.Token)).ConfigureAwait(false);
            if (first.Ends.Length == 0 || !zone.Clear(from, first.Ends, fly)) continue;
            if (epoch != Epoch()) throw new OperationCanceledException();
            var second = await ReadRoute(planner.Start(first.Ends[^1], to, mode, range, zone, links, budget.Token)).ConfigureAwait(false);
            if (second.Ends.Length == 0 || !zone.Clear(first.Ends[^1], second.Ends, fly)) continue;
            if (descent != null && second.Ends[^1] != to) continue;
            var joined = paths.Join(first, second, to, fly, range);
            return descent == null ? joined : paths.Join(joined, descent, descent.Ends[^1], true, 0);
        }
        return new(direct.Path, []);
    }

    private async Task<Route> RefineGround(Route partial, Vector3 from, Vector3 to, object? links, long epoch, CancellationToken token)
    {
        void CheckScene()
        {
            token.ThrowIfCancellationRequested();
            if (epoch != Epoch()) throw new OperationCanceledException();
        }

        try
        {
            CheckScene();
            var last = partial.Ends[^1];
            var distanceSquared = Vector3.DistanceSquared(last, to);
            bool Closer(Vector3 point) => Vector3.DistanceSquared(point, to) < distanceSquared;
            if (Mesh is not { } mesh || floor.Approach(mesh, last, to) is not { } candidate || !Closer(candidate))
                return partial;

            // A projected point is only a candidate. Ask Navex for a complete native
            // path from the original start, never append an unchecked straight segment.
            CheckScene();
            var retry = await ReadRoute(planner.Start(from, candidate, groundMode, 0, null, links, token))
                .ConfigureAwait(false);
            CheckScene();
            if (retry.Ends.Length == 0 || !Closer(retry.Ends[^1])) return partial;
            return retry with { IsPartial = true, Diagnostic = $"Ground Partial, requested={to}, original={last}, " +
                $"replanned to reachable endpoint={retry.Ends[^1]}, steps={retry.Ends.Length}" };
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !token.IsCancellationRequested && epoch == Epoch())
        {
            return partial with { Diagnostic = $"{partial.Diagnostic}, refinement failed: {ex.GetBaseException().Message}" };
        }
    }

    private async Task<Route> ReadRoute(Task task, Vector3? groundStart = null)
    {
        await task.ConfigureAwait(false);
        var path = result.GetValue(task)!;
        return paths.Decode(path, groundStart);
    }

    public Vector3 Position => position();
    private bool LandAtEnd(Vector3 point) => NeedsExplicitPlan(point, true, 0) &&
        Mesh is { } m && floor.CanLandAt(m, point);

    public ulong Execute(Route? original, List<Vector3> points, bool fly, float tolerance, long epoch)
    {
        var start = Position;
        var path = original == null
            ? paths.Import(start, points, fly, fly && diving(), tolerance, fly && LandAtEnd(points[^1]))
            : paths.WithTolerance(original.Path, tolerance);
        // Hybrid can return a short ground route even when the caller requested flight.
        if (paths.IsGround(path) && flying() && !diving())
        {
            if (LandingBelow(start) is not { } touchdown) return 0;
            path = paths.PrependLanding(path, start, touchdown);
        }
        var id = paths.Execute(path, points[^1], epoch, execute);
        if (id != 0)
        {
            ownedPath = path;
            nativePath = original != null;
        }
        return id;
    }

    // Newer Navex has no follow tolerance and walks on to the exact last point, which may lie inside
    // an NPC or an object. Finish the bridge's own route the way step radii used to.
    public void FinishWithin(ulong id, float tolerance)
    {
        if (paths.HasStepTolerance || ownedPath == null || RemainingCount(id) != 1 || !MovementAllowed ||
            !ReferenceEquals(activePath(), ownedPath) || paths.ToleranceAction(ownedPath, nativePath) is not { } action ||
            remaining() is not [var end]) return;
        var offset = Position - end;
        if (action == "Walk")
        {
            // Within one climbable step, so a point on another floor never counts.
            if (flying() || MathF.Abs(offset.Y) > 0.5f) return;
            offset.Y = 0;
        }
        if (offset.LengthSquared() > tolerance * tolerance) return;
        // Record the arrival first. Stop leaves a finished plan alone, but marks a running one as canceled.
        paths.Finish(id);
        Stop(id);
    }

    public void UpdateTolerance(ulong id, float tolerance)
    {
        if (Running(id) && ownedPath != null && ReferenceEquals(activePath(), ownedPath))
            paths.SetTolerance(ownedPath, tolerance, nativePath);
    }

    public int RemainingCount(ulong id)
    {
        if (!Running(id)) return 0;
        var count = activePath() is { } path ? paths.Count(path) : -1;
        return count < 0 ? remaining().Count : Math.Max(0, count - activeIndex());
    }

    public bool Owns(ulong id) => id != 0 && currentId() == id;
    public bool Running(ulong id) => Owns(id) && running();
    public List<Vector3> Remaining(ulong id) => Running(id) ? remaining() : [];
    public void Stop(ulong id)
    {
        if (Owns(id)) stop();
    }
}

internal sealed record Route(object Path, Vector3[] Ends, string? Diagnostic = null, bool IsPartial = false);

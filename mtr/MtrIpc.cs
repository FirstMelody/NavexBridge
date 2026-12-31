using System.Numerics;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;

namespace NavexBridge.Mtr;

internal sealed partial class MtrIpc : IDisposable
{
    private readonly IDalamudPluginInterface pi;
    private readonly IFramework framework;
    private readonly IGame game;
    private readonly List<Action> unregister = [];
    private readonly Queue<Action> incoming = [];
    private readonly CancellationTokenSource shutdown = new();
    private readonly CancellationToken token;
    private volatile bool disposed;
    private volatile MtrRouter? router;
    private sealed record Snapshot(bool Ready, MeshStatus Mesh, bool Fly, string? Owner,
        bool Moving, bool Searching, string Status);
    private static readonly Snapshot Offline = new(false, (0, false, false, false, false, -1),
        false, null, false, false, "Idle");
    private volatile Snapshot snapshot = Offline;
    private long nextSnapshot;
    private bool Main => framework.IsInFrameworkUpdateThread;
    private MtrRouter Router => router ?? throw new TravelError("Unavailable", "Navex is not bound. Check /navexmtr.");

    public MtrIpc(IDalamudPluginInterface pi, IFramework framework, IGame game)
    {
        this.pi = pi;
        this.framework = framework;
        this.game = game;
        token = shutdown.Token;
        try { Register(); }
        catch { Dispose(); throw; }
    }

    public void Bind(MtrRouter? current)
    {
        router = current;
        snapshot = Offline;
        nextSnapshot = 0;
    }

    public void Update()
    {
        Drain();
        if (router is not { } current) return;
        current.Tick();
        // Main-thread subscribers read live values. Avoid polling six Navex gates
        // every idle frame solely for consumers that might be on another thread.
        var previous = snapshot;
        var now = Environment.TickCount64;
        var ready = game.Available;
        var moving = current.Moving;
        var searching = current.Searching;
        if (now < nextSnapshot && ready == previous.Ready && game.Territory == previous.Mesh.TerritoryId &&
            current.Owner == previous.Owner && moving == previous.Moving && searching == previous.Searching &&
            current.Status == previous.Status) return;
        nextSnapshot = now + 100;
        snapshot = new(ready, game.Mesh, current.CanFly, current.Owner, moving, searching, current.Status);
    }

    // Capture the caller while the gate context is still on the stack. Route
    // mutations, including worker-thread Stop, are then processed in call order.
    private Task<T> Dispatch<T>(Func<Task<T>> run)
    {
        if (disposed) return Task.FromCanceled<T>(new CancellationToken(true));
        if (Main)
        {
            Drain();
            try { return run(); }
            catch (Exception ex) { return Task.FromException<T>(ex); }
        }
        var completion = new TaskCompletionSource<Task<T>>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (incoming)
        {
            if (disposed) return Task.FromCanceled<T>(new CancellationToken(true));
            incoming.Enqueue(() =>
            {
                if (disposed) { completion.TrySetCanceled(); return; }
                try { completion.TrySetResult(run()); }
                catch (Exception ex) { completion.TrySetException(ex); }
            });
        }
        return completion.Task.Unwrap();
    }

    private void Drain()
    {
        while (true)
        {
            Action? dispatch;
            lock (incoming) if (!incoming.TryDequeue(out dispatch)) return;
            dispatch();
        }
    }

    private Task<RouteResult> Start(string owner, Request request, TravelOptions? options)
    {
        // Copy arrays before worker requests return to their callers.
        try
        {
            var copy = request.Snapshot();
            var settings = options?.Snapshot() ?? new();
            return Dispatch(() => Router.Submit(owner, copy, settings));
        }
        catch (Exception ex) { return Task.FromException<RouteResult>(ex); }
    }

    private Task Go(string owner, Request request, TravelOptions? options = null) => Start(owner, request, options);
    public void StopAll()
    {
        Drain();
        router?.StopAll();
    }
    private Task Stop(string owner) => Dispatch(() =>
    {
        if (owner.Length != 0) router?.Stop(owner);
        return Task.FromResult(true);
    });

    private async Task<Location[]> Locations(uint id, CancellationToken cancel)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, token);
        linked.Token.ThrowIfCancellationRequested();
        var catalog = await game.Catalog.WaitAsync(linked.Token).ConfigureAwait(false);
        return catalog.Places[id].Select(p => (p.Zone, p.Position)).Distinct().ToArray();
    }

    private async Task<Mender[]> Menders(CancellationToken cancel)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, token);
        linked.Token.ThrowIfCancellationRequested();
        return [.. (await game.Catalog.WaitAsync(linked.Token).ConfigureAwait(false)).Menders];
    }

    private async Task<bool> Reach(uint zone, Vector3 point, CancellationToken cancel, TravelOptions? options)
    {
        var settings = options?.Snapshot() ?? new();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, token);
        linked.Token.ThrowIfCancellationRequested();
        var current = Router;
        if (zone != (Main ? game.Territory : snapshot.Mesh.TerritoryId) && settings.StayInZone != true)
            await game.Catalog.WaitAsync(linked.Token).ConfigureAwait(false);
        return await Dispatch(() => current == router ? current.CanReach(zone, point, linked.Token, settings) :
            Task.FromCanceled<bool>(new(true))).ConfigureAwait(false);
    }

    private async Task<int> Closest(Location[] destinations, CancellationToken cancel)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, token);
        var ct = linked.Token;
        ct.ThrowIfCancellationRequested();
        if (destinations.Length == 0) return -1;
        var candidates = destinations.Select((p, i) =>
        {
            Validate.Point(p.Position);
            return new Goal(p.TerritoryId, p.Position, (uint)i);
        }).ToArray();
        var current = Router;
        var (origin, start) = await Dispatch(() => Task.FromResult(current.Origin())).ConfigureAwait(false);
        foreach (var goal in candidates.Where(g => g.Zone == origin)
                     .OrderBy(g => Vector3.DistanceSquared(start, g.Position!.Value)))
        {
            ct.ThrowIfCancellationRequested();
            var reached = await Dispatch(() =>
            {
                if (current != router || game.Territory != origin) throw new OperationCanceledException();
                return current.CanReach(origin, goal.Position!.Value, ct, new());
            }).ConfigureAwait(false);
            if (reached) return (int)goal.Id;
        }
        var remote = candidates.Where(g => g.Zone != origin).ToArray();
        if (remote.Length == 0) return -1;
        await game.Catalog.WaitAsync(ct).ConfigureAwait(false);
        return await Dispatch(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (current != router || game.Territory != origin) throw new OperationCanceledException();
            var trip = TravelPlanner.Choose(game, start, new(), remote);
            return Task.FromResult(trip == null ? -1 : (int)trip.Goal.Id);
        }).ConfigureAwait(false);
    }

    private async Task<bool> BuildZone(uint zone)
    {
        var until = Environment.TickCount64 + 180_000;
        while (zone != 0 && Environment.TickCount64 < until)
        {
            var state = await Dispatch(() => Task.FromResult(router == null ? Offline.Mesh : game.Mesh)).ConfigureAwait(false);
            if (state.TerritoryId != zone) return false; // Navex only builds the live scene.
            if (state.GroundReady || !state.IsBuilding) return state.GroundReady;
            await Task.Delay(250, token).ConfigureAwait(false);
        }
        return false;
    }

    private async Task BuildJumps()
    {
        var zone = Main ? game.Territory : snapshot.Mesh.TerritoryId;
        if (!await BuildZone(zone).ConfigureAwait(false))
            throw new TravelError("Unavailable", "Navex has no ground data for this zone.");
    }

    private void Register()
    {
        Bind("IsReady", (string _) => Main ? router != null && game.Available : snapshot.Ready);
        Bind("GetMeshStatus", (string _) => Main && router != null ? game.Mesh : snapshot.Mesh);
        Bind("IsMoving", (string _) => Main ? router?.Moving == true : snapshot.Moving);
        Bind("IsPathfinding", (string _) => Main ? router?.Searching == true : snapshot.Searching);
        Bind("IsPathing", (string _) => (Main ? router?.Owner : snapshot.Owner) != null);
        Bind("IsPathingForCaller", (string owner) => owner.Length > 0 && (Main ? router?.Owner : snapshot.Owner) == owner);
        Bind("GetNavigationStatus", (string _) => Main ? router?.Status ?? "Idle" : snapshot.Status);
        Bind("GetLastRouteFailure", (string owner) => router?.Failure(owner) ?? ("", "", ""));
        Bind("CanFly", (string _) => Main ? router?.CanFly == true : snapshot.Fly);
        Bind("IsLandable", (string _, Vector3 p) => Main ? router?.IsLandable(p) : null);
        Bind("GetProfiles", (string _) => Array.Empty<string>());
        Bind("GetJumpsEnabled", (string _) => router != null);
        Bind("BuildZone", (string _, uint zone) => BuildZone(zone));
        Bind("BuildJumps", (string _) => BuildJumps());
        Bind("GetMapFlagPosition", (string _) => Main ? router?.Flag() : null);
        Bind("GetNearestPointOnMesh", (string _, Vector3 point, float xz, float y) =>
            Main ? router?.Nearest(point, xz, y) : null);
        Bind("GetFloor", (string _, Vector3 point, bool allow, float range) =>
            Main ? router?.Ground(point, allow, range) : null);
        Bind("GetUnlocks", (string _, uint zone) => Main ? game.Unlocks(zone) : Array.Empty<Unlock>());
        Bind("GetObjectLocations", (string _, uint id, CancellationToken ct) => Locations(id, ct));
        Bind("GetMenders", (string _, CancellationToken ct) => Menders(ct));
        Bind("GetMovementPolicy", (string _) => (true, true, 0u, true, true, 30u, 30u));
        Bind("GetTravelSettings", (string _) => System.Text.Json.JsonSerializer.Serialize(new
        {
            Provider = "NavexBridge (MTR)", UseMount = true, UseFlight = true, UseJumps = true, UseSprint = true,
            UseAetherytes = Main && game.CanTeleport, UseAethernet = Main && game.CanUseAethernet,
            UseWarps = false, UseChocoboPorter = false, MinMountDistance = 30, MinRunDistance = 30
        }));

        Bind("CalculatePath", (string owner, Vector3 a, Vector3 b, bool fly, CancellationToken ct) =>
            Dispatch(() => Router.Calculate(a, b, fly, ct, cacheFor: owner)));
        Bind("CalculateWalkingPath", (string owner, Vector3 a, Vector3 b, float drop, CancellationToken ct) =>
            Dispatch(() => Router.Calculate(a, b, false, ct, drop, cacheFor: owner)));
        Bind("GetPathDistance", (string _, Vector3 a, Vector3 b, bool fly, CancellationToken ct) =>
            Dispatch(() => Router.Distance(a, b, fly, ct)));
        Bind("CanReach", (string _, uint zone, Vector3 p, CancellationToken ct, TravelOptions? o) => Reach(zone, p, ct, o));
        Bind("FindClosestDestination", (string _, Location[] destinations, CancellationToken ct) => Closest(destinations, ct));
        Bind("MoveTo", (string c, Vector3 p, bool fly) => Go(c, new(Destination.Position, Point: p, Fly: fly)));
        Bind("MoveToWithOptions", (string c, Vector3 p, bool fly, TravelOptions? o) =>
            Go(c, new(Destination.Position, Point: p, Fly: fly), o));
        Bind("MoveAlongPath", (string c, Vector3[] path, bool fly) =>
            Go(c, new(Destination.Waypoints, Points: path, Fly: fly)));
        Bind("PathToMapFlag", (string c) => Go(c, new(Destination.Flag)));
        Bind("PathToTerritory", (string c, uint zone, TravelOptions? o) => Go(c, new(Destination.Territory, zone), o));
        Bind("PathTo", (string c, uint zone, Vector3 point, TravelOptions? o) =>
            Go(c, new(Destination.Position, zone, point), o));
        Bind("PathToAllowPartial", (string c, uint zone, Vector3 point, TravelOptions? o) =>
            Start(c, new(Destination.Position, zone, point, Partial: true), o));
        Bind("PathToArea", (string c, uint zone, Vector3 point, float radius, bool height, TravelOptions? o) =>
            Go(c, new(Destination.Area, zone, point, radius, height), o));
        Bind("PathToInteractable", (string c, uint zone, Vector3 point, uint id, float range, TravelOptions? o) =>
            Go(c, new(Destination.Interactable, zone, point == Vector3.Zero ? null : point, range, Ids: [id]), o));
        Bind("PathToInteractableById", (string c, uint zone, uint id, float range, TravelOptions? o) =>
            Go(c, new(Destination.Interactable, zone, Radius: range, Ids: [id]), o));
        Bind("PathToAnyInteractable", (string c, uint zone, Vector3 point, uint[] ids, TravelOptions? o) =>
            Go(c, new(Destination.Interactable, zone, point, Ids: ids), o));
        Bind("PathToNearestInteractable", (string c, uint[] ids, TravelOptions? o) =>
            Go(c, new(Destination.Interactable, Ids: ids), o));
        Bind("PathToNearestEnpc", (string c, uint[] ids, TravelOptions? o) =>
            Go(c, new(Destination.Interactable, Ids: ids, Actor: ActorKind.Npc), o));
        Bind("PathToEnpc", (string c, uint id, TravelOptions? o) =>
            Go(c, new(Destination.Interactable, Ids: [id], Actor: ActorKind.Npc), o));
        Bind("PathToNearestEobj", (string c, uint[] ids, TravelOptions? o) =>
            Go(c, new(Destination.Interactable, Ids: ids, Actor: ActorKind.Object), o));
        Bind("PathToNearestMender", (string c, TravelOptions? o) => Go(c, new(Destination.Mender, Actor: ActorKind.Npc), o));
        Bind("FollowObject", (string c, ulong id, float min, float max, bool approach, TravelOptions? o) =>
            Go(c, new(Destination.Follow, Radius: max, ObjectId: id, Minimum: min, Approach: approach), o));
        Bind("FollowNpc", (string c, uint id, float min, float max) =>
            Go(c, new(Destination.Follow, Radius: max, Minimum: min, Ids: [id], Actor: ActorKind.Npc)));
        Bind("TravelToVesperBay", (string c, TravelOptions? o) => Go(c, new(Destination.VesperBay), o));
        Bind("StopAsync", (string c) => Stop(c));
        var stop = pi.GetIpcProvider<object>(Channel("Stop"));
        stop.RegisterAction(() => _ = Stop(Caller(stop)));
        unregister.Add(stop.UnregisterAction);
        // Publish client discovery last, after all required gates are usable.
        Bind("ApiVersion", (string _) => 1);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        shutdown.Cancel();
        Drain();
        for (var i = unregister.Count - 1; i >= 0; i--) unregister[i]();
        unregister.Clear();
        shutdown.Dispose();
    }
}

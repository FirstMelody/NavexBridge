using System.Numerics;
using System.Runtime.InteropServices;

namespace NavexBridge;

// All mutations happen on the framework thread. The worker only produces immutable route snapshots.
internal sealed class NavigationSession(NavexRuntime nav, Action<string> trace, Func<long>? clock = null)
{
    private sealed record Pending(Vector3 From, bool Fly, CancellationTokenSource Cancel,
        Task<Route> Worker, TaskCompletionSource<List<Vector3>> Completion);
    private sealed record Candidate(Vector3 From, bool Fly, Route Route, long Created)
    {
        // vnavmesh 1.2.3.15 NavmeshQuery.PathfindMesh appends a goal after the
        // straight path. Keep the last navigable point even if the caller drops
        // that goal. Use Navex's resolved end, never extend a partial route.
        public List<Vector3> Export() => Fly
            ? [From, .. Route.Ends]
            : [From, .. Route.Ends, Route.Ends[^1]];

        // The start and trailing goal belong to the IPC representation, not to
        // the native plan. Callers may strip either without editing its steps.
        public bool Matches(List<Vector3> points)
        {
            ReadOnlySpan<Vector3> path = CollectionsMarshal.AsSpan(points);
            return MatchesSteps(path) || (path[0] == From && MatchesSteps(path[1..]));
        }

        private bool MatchesSteps(ReadOnlySpan<Vector3> path) => path.SequenceEqual(Route.Ends) ||
            (!Fly && path.Length == Route.Ends.Length + 1 && path[^1] == Route.Ends[^1] &&
             path[..^1].SequenceEqual(Route.Ends));
    }

    private sealed record SimplePlan(Vector3 Target, bool Fly, float Range, int Attempt,
        CancellationTokenSource Cancel, Task<Route> Worker);
    private sealed record GroundRetry(Vector3 Target, int Attempt, long Due);
    private const int MaxGroundRetries = 3;

    private sealed record Queued(Vector3 From, Vector3 To, bool Fly, CancellationToken Token, float Range,
        AvoidZone? Avoid, TaskCompletionSource<List<Vector3>> Completion);
    private readonly Queue<Queued> queue = [];
    private Pending? pending;
    private SimplePlan? simplePlan;
    private GroundRetry? retry;
    private long Now => clock?.Invoke() ?? Environment.TickCount64;
    public string? SimpleFailure { get; private set; }
    private bool movementAllowed = true;
    private readonly List<Candidate> cache = [];
    private long epoch = nav.Epoch();
    private ulong active;
    private bool simple;
    private float tolerance = 0.25f;

    public bool Running => nav.Running(active);
    // Navex can finish a segment before our framework tick. Do not expose an idle
    // frame between that segment and the next query for the original destination.
    public bool SimplePending => simplePlan != null || (retry != null && !Running) ||
        (simple && nav.Owns(active) && !Running);
    public List<Vector3> Remaining => nav.Remaining(active);
    public int RemainingCount => nav.RemainingCount(active);
    public int PendingCount => queue.Count + (pending == null ? 0 : 1) + (SimplePending ? 1 : 0);
    public int QueuedCount => queue.Count;
    public bool MovementAllowed
    {
        get => nav.Owns(active) ? nav.MovementAllowed : movementAllowed;
        set
        {
            movementAllowed = value;
            if (nav.Owns(active)) nav.MovementAllowed = value;
        }
    }
    public Vector3 Direction => Remaining is { Count: > 0 } points ? points[0] - nav.Position : default;
    public float Tolerance
    {
        get => tolerance;
        set
        {
            if (!float.IsFinite(value) || value < 0) throw new ArgumentOutOfRangeException(nameof(value));
            if (value == tolerance) return;
            tolerance = value;
            nav.UpdateTolerance(active, tolerance);
        }
    }

    private static bool Finite(Vector3 p) => float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z);

    public void CheckScene()
    {
        var current = nav.Epoch();
        if (epoch == current) return;
        Reset(false);
        epoch = current;
    }

    public Task<List<Vector3>> Plan(Vector3 from, Vector3 to, bool fly, CancellationToken token, float range = 0, AvoidZone? avoid = null)
    {
        CheckScene();
        if (token.IsCancellationRequested) return Task.FromCanceled<List<Vector3>>(token);
        if (!Finite(from) || !Finite(to)) return Task.FromResult(new List<Vector3>());
        if (!float.IsFinite(range) || range < 0 || avoid is { } zone &&
            (!float.IsFinite(zone.Radius) || zone.Radius < 0 || !float.IsFinite(zone.Center.LengthSquared())))
            return Task.FromException<List<Vector3>>(new ArgumentOutOfRangeException(nameof(range)));
        var completion = new TaskCompletionSource<List<Vector3>>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Enqueue(new(from, to, fly, token, range, avoid, completion));
        StartNext();
        return completion.Task;
    }

    private void StartNext()
    {
        while (pending == null && queue.TryDequeue(out var q))
        {
            if (q.Token.IsCancellationRequested) { q.Completion.TrySetCanceled(q.Token); continue; }
            var cancel = CancellationTokenSource.CreateLinkedTokenSource(q.Token);
            pending = new(q.From, q.Fly, cancel, nav.Plan(q.From, q.To, q.Fly, q.Range, cancel.Token, q.Avoid), q.Completion);
        }
    }

    public void Tick()
    {
        CheckScene();
        if (nav.Owns(active)) movementAllowed = nav.MovementAllowed;
        nav.FinishWithin(active, tolerance);
        if (retry is { } next) UpdateRetry(next);
        if (simplePlan is { } plan) UpdateSimplePlan(plan);
        cache.RemoveAll(c => Environment.TickCount64 - c.Created > 30000);
        if (pending is { Worker.IsCompleted: true } request)
        {
            var task = request.Worker;
            pending = null;
            // Detach the caller's token BEFORE handing the path back. Questionable cancels it after MoveTo.
            var canceled = request.Cancel.IsCancellationRequested;
            request.Cancel.Dispose();
            if (task.IsFaulted)
                request.Completion.TrySetException(task.Exception!.InnerExceptions);
            else if (task.IsCanceled || canceled)
                request.Completion.TrySetCanceled();
            else
            {
                var route = task.Result;
                if (route.Diagnostic != null) trace($"Pathfind from={request.From}, {route.Diagnostic}");
                if (route.Ends.Length == 0)
                    request.Completion.TrySetResult([]);
                else
                {
                    if (cache.Count >= 32) cache.RemoveAt(0);
                    var candidate = new Candidate(request.From, request.Fly, route, Environment.TickCount64);
                    cache.Add(candidate);
                    request.Completion.TrySetResult(candidate.Export());
                }
            }
            StartNext();
        }
    }

    public void Move(List<Vector3> points, bool fly)
    {
        CheckScene();
        if (points.Count == 0) { Stop(); return; }
        if (points.Any(p => !Finite(p)))
            throw new ArgumentException("Non-finite waypoint");
        CancelSimplePlan();
        if (nav.OccupiedByOther(active))
            throw new InvalidOperationException("Another Navex plan is active");

        var start = nav.Position;
        // Questionable can offset flight starts vertically.
        var matches = cache.Where(c => c.Fly == fly && Vector3.DistanceSquared(c.From, start) <= 4 &&
            c.Matches(points)).ToArray();
        var original = matches.Length == 1 ? matches[0].Route : null;
        foreach (var c in matches) cache.Remove(c);
        var id = nav.Execute(original, points, fly, tolerance, epoch);
        if (id == 0) throw new InvalidOperationException("Navex rejected the movement plan");
        SimpleFailure = null;
        active = id;
        if (!movementAllowed) nav.MovementAllowed = false;
        simple = false;
        trace($"Plan {id}, {(original == null ? "external" : "native")}, {points.Count} waypoints");
    }

    public bool Simple(Vector3 to, bool fly, float range, Func<Vector3, int, float, ulong> move)
    {
        CheckScene();
        if (!Finite(to) || !float.IsFinite(range) || range < 0) return false;
        if (nav.OccupiedByOther(active)) return false;
        if (!fly && nav.Diving) return false;
        if (SimplePending)
        {
            // Keep the original busy contract for concurrent queries. A new goal
            // may replace recovery work; repeated polls must not reset its budget.
            var recovering = retry?.Target ?? (simplePlan is { Attempt: > 0 } p ? p.Target : null);
            if (recovering == null || (recovering == to && !fly && range == 0)) return false;
            CancelSimplePlan();
        }
        SimpleFailure = null;
        // Move.To discards partial ground corridors. Match Nav.Pathfind's exact
        // ground requests, while preserving strict positive-radius semantics.
        if ((!fly && range == 0) || nav.NeedsExplicitPlan(to, fly, range))
        {
            // Callers poll Path.IsRunning right after changing the destination.
            // Like vnavmesh, keep the old route until its replacement is ready.
            if (Running) simple = false;
            else Stop();
            StartSimplePlan(to, fly, range, 0);
            return true;
        }
        var id = move(to, nav.Mode(to, fly), range > 0 ? range : tolerance);
        if (id == 0)
        {
            SimpleFailure = $"Navex rejected movement to {to}";
            return false;
        }
        retry = null;
        active = id;
        if (!movementAllowed) nav.MovementAllowed = false;
        simple = true;
        return true;
    }

    public void Stop()
    {
        CancelSimplePlan();
        nav.Stop(active);
        active = 0;
        simple = false;
        // A completed query may still be about to execute (Stop -> MoveTo).
    }

    private void StartSimplePlan(Vector3 target, bool fly, float range, int attempt)
    {
        var cancel = new CancellationTokenSource();
        simplePlan = new(target, fly, range, attempt, cancel, nav.Plan(nav.Position, target, fly, range, cancel.Token));
    }

    private void UpdateRetry(GroundRetry next)
    {
        if (nav.Owns(active)) return;
        // A stop, user input or takeover must never restart movement.
        var previous = active;
        active = 0;
        if (nav.OccupiedByOther(0) || nav.Diving)
        {
            retry = null;
            return;
        }
        var state = previous != 0 ? nav.PlanState(previous) : null;
        if (previous != 0 && state != "Arrived")
        {
            retry = null;
            if (state is "StuckAborted" or "PlanFailed")
                SimpleFailure = $"{state} while approaching {next.Target}";
            return;
        }
        if (Now < next.Due) return;
        retry = null;
        if (Vector3.Distance(nav.Position, next.Target) <= tolerance) return;
        if (next.Attempt > MaxGroundRetries)
        {
            SimpleFailure = $"Ground destination unreachable: from={nav.Position}, target={next.Target}";
            trace(SimpleFailure);
            return;
        }
        StartSimplePlan(next.Target, false, 0, next.Attempt);
    }

    private void UpdateSimplePlan(SimplePlan plan)
    {
        if (nav.OccupiedByOther(active)) { CancelSimplePlan(); return; }
        if (!plan.Fly && nav.Diving) { Stop(); return; }
        if (!plan.Worker.IsCompleted) return;
        simplePlan = null;
        plan.Cancel.Dispose();
        var previous = active;
        active = 0;
        if (plan.Worker.IsCanceled) { nav.Stop(previous); return; }
        if (plan.Worker.IsFaulted)
        {
            nav.Stop(previous);
            SimpleFailure = plan.Worker.Exception!.GetBaseException().Message;
            trace(SimpleFailure);
            return;
        }
        var route = plan.Worker.Result;
        if (route.Diagnostic != null) trace(route.Diagnostic);
        // A partial segment inside the current follow tolerance cannot advance
        // the character. Treat it as blocked rather than repeatedly starting it.
        if (route.Ends.Length > 0 && (!route.IsPartial ||
            (Vector3.Distance(nav.Position, route.Ends[^1]) > tolerance &&
             Vector3.DistanceSquared(route.Ends[^1], plan.Target) < Vector3.DistanceSquared(nav.Position, plan.Target))))
            active = nav.Execute(route, [.. route.Ends], plan.Fly, tolerance, epoch);
        if (active == 0) nav.Stop(previous);
        if (active != 0 && !movementAllowed) nav.MovementAllowed = false;
        if (active != 0 && !route.IsPartial) return;
        if (!plan.Fly && plan.Range == 0)
        {
            // Retry from the live position, never append a straight line across a gap.
            // Back off on empty results so a polling caller cannot spin every frame.
            var due = active == 0 && plan.Attempt < MaxGroundRetries ? Now + (500L << plan.Attempt) : 0;
            retry = new(plan.Target, plan.Attempt + 1, due);
        }
        else if (active == 0)
            SimpleFailure = $"No executable route to {plan.Target}";
    }

    private void CancelSimplePlan()
    {
        retry = null;
        if (simplePlan is not { } plan) return;
        simplePlan = null;
        CancelWorker(plan.Worker, plan.Cancel);
    }

    private void CancelWorker(Task<Route> worker, CancellationTokenSource cancel)
    {
        _ = worker.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        try { cancel.Cancel(); }
        catch (AggregateException ex) { trace(ex.Message); }
        cancel.Dispose();
    }

    public void CancelAll()
    {
        if (SimplePending) Stop();
        retry = null;
        CancelQueries();
    }

    private void CancelQueries()
    {
        while (queue.TryDequeue(out var waiting)) waiting.Completion.TrySetCanceled();
        if (pending is { } request)
        {
            pending = null;
            request.Completion.TrySetCanceled();
            CancelWorker(request.Worker, request.Cancel);
        }
        cache.Clear();
    }

    public void Reset(bool stop)
    {
        CancelSimplePlan();
        SimpleFailure = null;
        CancelQueries();
        if (stop) Stop();
        active = 0;
        simple = false;
    }
}

using System.Numerics;

namespace NavexBridge;

// All mutations happen on the framework thread. The worker only produces immutable route snapshots.
internal sealed class NavigationSession(NavexRuntime nav, Action<string> trace)
{
    private sealed record Pending(Vector3 From, bool Fly, CancellationTokenSource Cancel,
        Task<Route> Worker, TaskCompletionSource<List<Vector3>> Completion);
    private sealed record Candidate(Vector3 From, bool Fly, Route Route, long Created);
    private sealed record SimplePlan(bool Fly, CancellationTokenSource Cancel, Task<Route> Worker);

    private sealed record Queued(Vector3 From, Vector3 To, bool Fly, CancellationToken Token, float Range,
        AvoidZone? Avoid, TaskCompletionSource<List<Vector3>> Completion);
    private readonly Queue<Queued> queue = [];
    private Pending? pending;
    private SimplePlan? landingPlan;
    private bool movementAllowed = true;
    private readonly List<Candidate> cache = [];
    private long epoch = nav.Epoch();
    private ulong active;
    private bool simple;
    private float tolerance = 0.25f;

    public bool Running => nav.Running(active);
    public bool SimplePending => landingPlan != null || (simple && nav.Owns(active) && !nav.Running(active));
    public List<Vector3> Remaining => nav.Remaining(active);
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
        set => tolerance = float.IsFinite(value) && value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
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
        if (landingPlan is { } plan) UpdateLandingPlan(plan);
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
                    cache.Add(new(request.From, request.Fly, route, Environment.TickCount64));
                    request.Completion.TrySetResult([request.From, .. route.Ends]);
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

        var start = nav.Position;
        // Questionable offsets flight starts vertically and normally removes the start from the list.
        var matches = cache.Where(c => c.Fly == fly && Vector3.DistanceSquared(c.From, start) <= 4 &&
            (points.SequenceEqual(c.Route.Ends) ||
             (points[0] == c.From && points.Skip(1).SequenceEqual(c.Route.Ends)))).ToArray();
        var original = matches.Length == 1 ? matches[0].Route : null;
        foreach (var c in matches) cache.Remove(c);
        var id = nav.Execute(original, points, fly, tolerance, epoch);
        if (id == 0) throw new InvalidOperationException("Navex rejected the movement plan");
        CancelLandingPlan();
        active = id;
        if (!movementAllowed) nav.MovementAllowed = false;
        simple = false;
        trace($"Plan {id}, {(original == null ? "external" : "native")}, {points.Count} waypoints");
    }

    public bool Simple(Vector3 to, bool fly, float range, Func<Vector3, int, float, ulong> move)
    {
        CheckScene();
        if (SimplePending || !Finite(to) || !float.IsFinite(range) || range < 0) return false;
        // Move.To applies a nonzero default tolerance and cannot prepend Land
        // to a walking plan. Use the same exact paths as Path.MoveTo for transitions.
        if (nav.NeedsExplicitPlan(to, fly, range))
        {
            if (nav.CurrentId != 0 && !nav.Owns(active)) return false;
            Stop();
            var cancel = new CancellationTokenSource();
            landingPlan = new(fly, cancel, nav.Plan(nav.Position, to, fly, range, cancel.Token));
            return true;
        }
        var id = move(to, nav.Mode(to, fly), range);
        if (id == 0) return false;
        active = id;
        if (!movementAllowed) nav.MovementAllowed = false;
        simple = true;
        return true;
    }

    public void Stop()
    {
        CancelLandingPlan();
        nav.Stop(active);
        active = 0;
        simple = false;
        // A completed query may still be about to execute (Stop -> MoveTo).
    }

    private void UpdateLandingPlan(SimplePlan plan)
    {
        if (nav.CurrentId != 0) { CancelLandingPlan(); return; }
        if (!plan.Worker.IsCompleted) return;
        landingPlan = null;
        plan.Cancel.Dispose();
        if (plan.Worker.IsFaulted) trace(plan.Worker.Exception!.GetBaseException().Message);
        if (!plan.Worker.IsCompletedSuccessfully) return;
        var route = plan.Worker.Result;
        if (route.Diagnostic != null) trace(route.Diagnostic);
        if (route.Ends.Length == 0) return;
        active = nav.Execute(route, [.. route.Ends], plan.Fly, tolerance, epoch);
        if (active != 0 && !movementAllowed) nav.MovementAllowed = false;
    }

    private void CancelLandingPlan()
    {
        if (landingPlan is not { } plan) return;
        landingPlan = null;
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
        CancelLandingPlan();
        CancelQueries();
        if (stop) Stop();
        active = 0;
        simple = false;
    }
}

using System.Collections.Concurrent;
using System.Numerics;

namespace NavexBridge.Mtr;

// The framework thread is the only writer. One active route can own one Navex
// plan. The other bridge, manual movement and unrelated callers retain theirs.
internal sealed partial class MtrRouter(NavexRuntime nav, IGame game, Action<string> trace, Func<long>? clock = null)
    : IDisposable
{
    private sealed class Job(string owner, Request request, TravelOptions options)
    {
        public readonly string Owner = owner;
        public readonly Request Request = request;
        public readonly TravelOptions Options = options;
        public readonly TaskCompletionSource<RouteResult> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly CancellationTokenSource Cancel = new();
        public IEnumerator<string>? Steps;
        public ulong Plan;
        public bool Reached = true;
        public bool Planning;
        public long Started;
    }

    private readonly List<Job> jobs = [];
    private readonly ConcurrentDictionary<string, RouteFailure> failures = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly List<(string Owner, long Epoch, long Time, Vector3 From, bool Fly, Route Route)> paths = [];
    private long Now => clock?.Invoke() ?? Environment.TickCount64;
    private int pending;
    private bool detached;
    public string? Owner => jobs.Count == 0 ? null : jobs[0].Owner;
    public bool Moving => nav.OccupiedByOther(0);
    public bool Searching => Volatile.Read(ref pending) > 0 || jobs.Count > 0 && jobs[0].Planning;
    public string Status => jobs.Count > 0 ? jobs[0].Steps?.Current ?? "Planning" :
        Searching ? "Pathfinding" : Moving ? nav.Flying ? "Flying" : "Walking" : "Idle";
    public RouteFailure Failure(string owner) => failures.TryGetValue(owner, out var f) ? f : ("", "", "");
    public bool CanFly => game.Available && nav.FlightAllowed;
    public Location Origin() => game.Available && !detached ? (game.Territory, nav.Position) :
        throw new TravelError("Unavailable", "No active player.");
    public Vector3? Flag() => nav.Flag();
    public bool? IsLandable(Vector3 point)
    {
        Validate.Point(point);
        return game.Available && game.Mesh.GroundReady ? nav.IsLandable(point) : null;
    }
    public Vector3? Ground(Vector3 point, bool allow, float range)
    {
        Validate.Point(point);
        Validate.Range(range);
        return nav.Floor(point, allow, range);
    }

    public Vector3? Nearest(Vector3 point, float horizontal, float vertical)
    {
        Validate.Point(point);
        Validate.Range(horizontal);
        Validate.Range(vertical);
        return nav.Nearest(point, horizontal, vertical, false);
    }

    // Arguments were already validated and copied on the IPC caller's thread.
    public Task<RouteResult> Submit(string owner, Request request, TravelOptions options)
    {
        try
        {
            ObjectDisposedException.ThrowIf(detached, this);
            if (string.IsNullOrWhiteSpace(owner)) throw new TravelError("UnknownCaller", "Missing IPC caller.");
            var replace = options.ReplaceOwnRoute == true;
            if (options.QueueIfBusy != true && jobs.Any(j => !replace || j.Owner != owner))
                throw new TravelError("Busy", $"A route for {Owner} is already active.");
            if (replace) Stop(owner);
            var job = new Job(owner, request, options);
            failures.TryRemove(owner, out _);
            jobs.Add(job);
            return job.Done.Task;
        }
        catch (Exception ex)
        {
            return Task.FromException<RouteResult>(Record(owner, request, ex));
        }
    }

    public void Tick()
    {
        if (jobs.Count == 0) return;
        if (!game.LoggedIn) { StopAll(); return; }
        var job = jobs[0];
        try
        {
            if (job.Steps == null)
            {
                job.Started = Now;
                job.Steps = Travel(job).GetEnumerator();
            }
            if ((job.Request.Kind != Destination.Follow || job.Request.Approach) && Now - job.Started > 600_000)
                throw new TravelError("Timeout", "Travel timed out.");
            if (job.Steps.MoveNext()) return;
            Finish(job, (job.Reached, game.Territory, nav.Position));
        }
        catch (OperationCanceledException) { Finish(job, null); }
        catch (Exception ex) { Finish(job, null, ex); }
    }

    public void Stop(string owner)
    {
        for (int i = jobs.Count - 1; i >= 0; i--)
            if (jobs[i].Owner == owner) Finish(jobs[i], null);
    }

    public void StopAll()
    {
        while (jobs.Count > 0) Finish(jobs[^1], null);
    }

    private void Finish(Job job, RouteResult? result, Exception? error = null)
    {
        if (!jobs.Remove(job)) return;
        try
        {
            job.Cancel.Cancel();
            job.Steps?.Dispose();
        }
        catch (Exception ex) { error ??= ex; }
        finally
        {
            job.Cancel.Dispose();
            try { EndPlan(job); }
            catch (Exception ex) { error ??= ex; }
        }
        if (error != null) job.Done.TrySetException(Record(job.Owner, job.Request, error));
        else if (result.HasValue) job.Done.TrySetResult(result.Value);
        else job.Done.TrySetCanceled();
    }

    private Exception Record(string owner, Request request, Exception ex)
    {
        var reason = ex.GetBaseException();
        var code = reason.Data["MappingTheRealm.Code"] as string ?? "Failed";
        var report = $"{owner} {request.Kind} T{request.Territory} {request.Point} {code}: {reason.Message}";
        failures[owner] = (code, reason.Message, report);
        trace(report);
        return reason;
    }

    private void EndPlan(Job job)
    {
        var id = job.Plan;
        job.Plan = 0;
        if (id == 0 || detached || !nav.IsCurrent()) return;
        nav.Stop(id); // verifies CurrentPlanID, including a possible same-frame takeover
        nav.Release(id);
    }

    public void Detach(bool canStop)
    {
        if (detached) return;
        detached = !canStop;
        StopAll();
        detached = true;
        lifetime.Cancel();
        lifetime.Dispose();
        lock (paths) paths.Clear();
    }

    public void Dispose() => Detach(true);

    public async Task<Vector3[]> Calculate(Vector3 from, Vector3 to, bool fly, CancellationToken token,
        float? maxDrop = null, bool jumps = true, string? cacheFor = null)
    {
        Validate.Point(from);
        Validate.Point(to);
        Validate.Range(maxDrop ?? 0);
        token.ThrowIfCancellationRequested();
        if (!game.Available || !game.Mesh.GroundReady) return [];
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        var epoch = nav.Epoch();
        Interlocked.Increment(ref pending);
        try
        {
            var route = await nav.Plan(from, to, fly, 0, linked.Token).ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            if (epoch != nav.Epoch()) throw new OperationCanceledException("The Navex scene changed.");
            if (route.IsPartial || route.Ends.Length == 0 ||
                !nav.AcceptsSteps(route, jumps && maxDrop == null, maxDrop != null, maxDrop ?? 0)) return [];
            // Only the requesting plugin can replay native actions. Distance and
            // reachability probes must never prime or evict another caller's path.
            if (!string.IsNullOrEmpty(cacheFor))
            {
                lock (paths)
                {
                    linked.Token.ThrowIfCancellationRequested();
                    if (paths.Count == 16) paths.RemoveAt(0);
                    paths.Add((cacheFor, epoch, Now, from, fly, route));
                }
            }
            return [.. route.Ends];
        }
        finally { Interlocked.Decrement(ref pending); }
    }

    private Route? Recall(string owner, Vector3[] points, bool fly)
    {
        lock (paths)
        {
            var epoch = nav.Epoch();
            var now = Now;
            paths.RemoveAll(p => p.Epoch != epoch || now - p.Time > 30_000);
            int i = paths.FindLastIndex(p => p.Owner == owner && p.Fly == fly && Vector3.DistanceSquared(p.From, nav.Position) <= 4 &&
                points.AsSpan().SequenceEqual(p.Route.Ends));
            if (i < 0) return null;
            var route = paths[i].Route;
            paths.RemoveAt(i);
            return route;
        }
    }

    public async Task<float?> Distance(Vector3 from, Vector3 to, bool fly, CancellationToken token)
    {
        var points = await Calculate(from, to, fly, token).ConfigureAwait(false);
        if (points.Length == 0) return null;
        var length = 0f;
        foreach (var point in points)
        {
            length += Vector3.Distance(from, point);
            from = point;
        }
        return length;
    }

    public async Task<bool> CanReach(uint zone, Vector3 to, CancellationToken token, TravelOptions settings)
    {
        token.ThrowIfCancellationRequested();
        Validate.Point(to);
        if (!game.Available || zone == 0) return false;
        var from = nav.Position;
        if (zone != game.Territory)
            return TravelPlanner.Choose(game, from, settings, [new(zone, to)]) != null;
        if (Gap(from, to) <= LocalTolerance) return true;
        var fly = settings.UseFlight != false && settings.UseMount != false && CanFly && game.Mesh.FlightReady;
        var path = await Calculate(from, to, fly, token, jumps: settings.UseJumps != false).ConfigureAwait(false);
        return path.Length != 0 && Vector3.Distance(path[^1], to) <= Math.Max(settings.MaxGroundSnapDistance ?? 0, 1);
    }
}

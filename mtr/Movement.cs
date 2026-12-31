using System.Numerics;

namespace NavexBridge.Mtr;

internal sealed partial class MtrRouter
{
    private const float LocalTolerance = 0.5f;

    private static float Gap(Vector3 from, Vector3 to, bool height = true)
    {
        if (!height) from.Y = to.Y;
        return Vector3.Distance(from, to);
    }

    private IEnumerable<string> Interact(Job job, Goal target)
    {
        var request = job.Request;
        var ids = target.Id != 0 ? new[] { target.Id } : request.Ids!;
        var spot = target.Position!.Value;
        var requested = request.Radius > 0 ? request.Radius : job.Options.InteractionRange ?? 0;
        bool Reached(Actor actor) => actor.Targetable && (!nav.Flying || nav.Diving) &&
            (requested > 0 ? Gap(nav.Position, actor.Position) <= requested :
                Gap(nav.Position, actor.Position) <= 2.5f + actor.Hitbox && game.CanInteract(actor.Instance));
        for (var attempt = 0; attempt < 3; attempt++)
        {
            CheckZone(target.Zone);
            var live = game.Find(ids, 0, request.Actor, spot);
            if (live is { } actor && Gap(spot, actor.Position) < 30) spot = actor.Position;
            else live = null;
            var radius = requested > 0 ? requested : 2.5f + (live?.Hitbox ?? 0) - attempt * 0.75f;
            if (live.HasValue && Reached(live.Value)) yield break;
            foreach (var stage in Move(job, target.Zone, spot, radius, true, null)) yield return stage;

            // A static placement is a hint. A successful object route requires a live
            // target in range; QST uses TargetNotLoaded to apply its own retry policy.
            var started = Now;
            do
            {
                CheckZone(target.Zone);
                live = game.Find(ids, 0, request.Actor, spot);
                if (live is { Targetable: true } nearby && Gap(spot, nearby.Position) < 30) break;
                if (Now - started > 2000)
                    throw new TravelError("TargetNotLoaded", $"Object {ids[0]} is not targetable at {spot}.");
                yield return "Planning";
            } while (true);
            spot = live.Value.Position;
            if (Reached(live.Value)) yield break;
        }
        throw TravelError.NoRoute("The target moved outside interaction range.");
    }

    private IEnumerable<string> Follow(Job job, uint zone)
    {
        var request = job.Request;
        var instance = request.ObjectId;
        var pursuing = false;
        while (true)
        {
            CheckZone(zone);
            var actor = game.Find(request.Ids, instance, request.Actor, nav.Position)
                ?? throw new TravelError("TargetNotLoaded", $"Follow target {instance} is no longer loaded.");
            instance = actor.Instance;
            var gap = Gap(nav.Position, actor.Position);
            var close = Math.Min(request.Radius, Math.Max(LocalTolerance, request.Minimum));
            if (gap <= (pursuing ? close : request.Radius))
            {
                if (request.Approach) yield break;
                pursuing = false;
                yield return "Idle";
                continue;
            }
            pursuing = true;
            var destination = actor.Position;
            var started = Now;
            foreach (var stage in Move(job, zone, destination, close, true, false))
            {
                var current = game.Find(null, instance, request.Actor, nav.Position)
                    ?? throw new TravelError("TargetNotLoaded", $"Follow target {instance} left the area.");
                if (Gap(nav.Position, current.Position) <= close ||
                    Now - started >= 300 && Gap(current.Position, destination) > 1) break;
                yield return stage;
            }
            yield return "Planning";
        }
    }

    private IEnumerable<string> Move(Job job, uint zone, Vector3 goal, float radius, bool height, bool? fly,
        bool partial = false, bool crossing = false)
    {
        var options = job.Options;
        foreach (var wait in WaitForMesh(zone)) yield return wait;
        var distance = Gap(nav.Position, goal, height);
        var threshold = radius > 0 ? radius : LocalTolerance;
        var land = nav.Flying && !nav.Diving &&
            (options.LandAndDismount == true || job.Request.Kind is Destination.Interactable or Destination.Mender);
        if (distance <= threshold && !crossing && !land) yield break;
        if (nav.OccupiedByOther(0)) throw new OperationCanceledException();
        var canFly = fly != false && options.UseFlight != false && game.Mesh.FlightReady && nav.FlightAllowed;
        var allowMount = options.UseMount != false && !game.InCombat && !game.Casting && job.Request.Kind != Destination.Follow;
        if (!game.Mounted && !nav.Diving && allowMount && fly != false &&
            (fly == true || distance >= (options.MinMountDistance ?? 30)) &&
            game.Mount(options.UseMountRoulette == false ? options.MountId ?? 0 : 0))
        {
            var started = Now;
            while (!game.Mounted && Now - started < 7000)
            {
                CheckZone(zone);
                yield return "Planning";
            }
        }
        var useFlight = fly != false && options.UseFlight != false &&
            (nav.Diving || canFly && (nav.Flying || game.Mounted && allowMount));
        if (fly == true && !useFlight)
            throw TravelError.NoRoute("Flight is not currently available.");
        if (options.UseSprint != false && !useFlight && distance >= (options.MinRunDistance ?? 30))
            game.Sprint();

        // For ground interactions and 2D areas, choose real floor near the requested
        // point. Never accept a point on a different level for a height-limited area.
        var target = goal;
        var snap = job.Request.Kind == Destination.Position ? options.MaxGroundSnapDistance ?? 0 : 0;
        if (radius > 0 || snap > 0 || !height)
        {
            var nearby = nav.Nearest(goal, Math.Max(radius, snap), height ? Math.Max(2, Math.Max(radius, snap)) : 1024, false);
            if (nearby is { } candidate && Gap(candidate, goal, height) <= Math.Max(threshold, snap))
                target = candidate;
        }
        var range = radius > 0 && height ? Math.Max(0, radius - Gap(target, goal) - 0.25f) : 0;
        // Hybrid requests need an exact floor target to retain the landing step.
        if (useFlight || crossing) range = 0;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            CheckZone(zone);
            var from = nav.Position;
            var epoch = nav.Epoch();
            Route route;
            using var planning = CancellationTokenSource.CreateLinkedTokenSource(job.Cancel.Token);
            planning.CancelAfter(TimeSpan.FromSeconds(30));
            var worker = nav.Plan(from, target, useFlight, range, planning.Token);
            job.Planning = true;
            try
            {
                while (!worker.IsCompleted)
                {
                    CheckZone(zone);
                    if (planning.IsCancellationRequested) throw new TravelError("Timeout", "Navex query timed out.");
                    yield return "Pathfinding";
                }
                if (worker.IsCanceled && planning.IsCancellationRequested) throw new TravelError("Timeout", "Navex query timed out.");
                route = worker.GetAwaiter().GetResult();
            }
            finally
            {
                job.Planning = false;
                if (!worker.IsCompleted) planning.Cancel();
                if (!worker.IsCompletedSuccessfully)
                    _ = worker.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            }
            CheckZone(zone);
            if (nav.Epoch() != epoch || nav.OccupiedByOther(0)) throw new OperationCanceledException();
            if (route.Ends.Length == 0 && range > 0) { range = 0; continue; }
            if (route.Ends.Length == 0 || !nav.AcceptsSteps(route, options.UseJumps != false, false, 0))
                throw TravelError.NoRoute($"Navex found no permitted route to {goal}.");
            if (route.IsPartial && Gap(from, route.Ends[^1]) <= LocalTolerance)
                throw TravelError.NoRoute("Partial path makes no progress.");

            foreach (var stage in Execute(job, route, route.Ends, useFlight, zone, crossing)) yield return stage;
            if (crossing && (game.Territory != zone || !game.Available)) yield break;
            if (Gap(nav.Position, goal, height) <= Math.Max(threshold, snap)) yield break;
            if (partial) { job.Reached = false; yield break; }
            if (!route.IsPartial || Gap(nav.Position, goal, height) >= Gap(from, goal, height))
                throw TravelError.NoRoute($"Navex stopped outside the requested range of {goal}.");
        }
        throw TravelError.NoRoute("The remaining segment is unreachable.");
    }

    private IEnumerable<string> Execute(Job job, Route? route, Vector3[] points, bool fly, uint zone, bool crossing = false)
    {
        CheckZone(zone);
        if (nav.OccupiedByOther(0)) throw new OperationCanceledException();
        var epoch = nav.Epoch();
        job.Plan = nav.Execute(route, [.. points], fly, 0.25f, epoch);
        if (job.Plan == 0) throw TravelError.NoRoute("Navex rejected the plan.");
        try
        {
            while (true)
            {
                if (crossing && (!game.Available || game.Territory != zone)) yield break;
                CheckZone(zone);
                if (nav.Epoch() != epoch || nav.OccupiedByOther(job.Plan)) throw new OperationCanceledException();
                if (!nav.Running(job.Plan)) break;
                nav.FinishWithin(job.Plan, 0.25f);
                yield return nav.Flying ? "Flying" : "Walking";
            }
            switch (nav.PlanState(job.Plan))
            {
                case "Arrived": yield break;
                case "Canceled" or "UserCanceled" or "Invalid": throw new OperationCanceledException();
                default: throw TravelError.NoRoute($"Navex stopped with state {nav.PlanState(job.Plan)}.");
            }
        }
        finally { EndPlan(job); }
    }
}

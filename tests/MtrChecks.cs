extern alias mtr;
using System.Numerics;
using M = mtr::NavexBridge.Mtr;
using Options = mtr::NavexBridge.Mtr.TravelOptions;
using Bridge = mtr::NavexBridge;

// A separate caller-side type intentionally differs from the bridge's record.
public sealed record ClientOptions(bool QueueIfBusy, bool ReplaceOwnRoute, bool UseMount, bool UseFlight,
    bool StayInZone, bool UseWarps = true, float? MaxGroundSnapDistance = null);

internal static partial class MtrChecks
{
    public static void Run(Action<bool, string> check, object data, object service, object store, Executor exec,
        Player player, GameControl control, Func<ulong, bool> begin, Action stop, Func<Type, object?> resolve)
    {
        var fixture = new MtrFixture();
        var game = fixture.Game;
        var from = new Vector3(2, 1, 2);
        var to = new Vector3(7, 1, 7);
        player.ReferencePosition = from;
        exec.IsFlying = exec.IsDiving = false;
        exec.MovementAllowed = true;
        stop();
        var nav = new Bridge.NavexRuntime(data, service, store, exec, player, control, begin, stop, resolve)
        {
            Controls = new(new ConfigStore(), new MainWindow(), new FlagWorld())
        };
        var path = new Bridge.PathCodec(store);
        long now = 0;
        using var legacy = new NavexBridge.Plugin(fixture.Pi, fixture.Framework, null!, null!, fixture.Commands);
        fixture.AddConflict();
        try
        {
            using var invalid = new M.MtrIpc(fixture.Pi, fixture.Framework, game);
            throw new Exception("MTR provider collision was accepted.");
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("ApiVersion")) { }
        check(fixture.Count == 42 && fixture.Pi.GetIpcSubscriber<int>("MappingTheRealm.ApiVersion").InvokeFunc() == 99,
            "MTR registration rollback preserves legacy gates and the conflicting provider");
        fixture.RemoveConflict();
        using var router = new M.MtrRouter(nav, game, _ => { }, () => now);
        using var ipc = new M.MtrIpc(fixture.Pi, fixture.Framework, game);
        T Gate<T>(string suffix) where T : Delegate => fixture.Gate<T>(suffix);
        bool Read(string suffix) => Gate<Func<bool>>(suffix)();
        string Status() => Gate<Func<string>>("GetNavigationStatus")();
        string Failure() => Gate<Func<(string, string, string)>>("GetLastRouteFailure")().Item1;
        string? Code(Task t) => t.Exception?.GetBaseException().Data["MappingTheRealm.Code"] as string;
        var workerTimeout = TimeSpan.FromSeconds(10);
        T Wait<T>(Task<T> task) => task.WaitAsync(workerTimeout).GetAwaiter().GetResult();
        void Until(Func<bool> ok)
        {
            var deadline = Environment.TickCount64 + 10000;
            while (!ok())
            {
                if (Environment.TickCount64 >= deadline) throw new TimeoutException($"Stalled {Status()} / {Failure()}");
                ipc.Update();
                Thread.Yield();
            }
        }
        void Arrive()
        {
            if (!exec.IsRunning) throw new Exception($"Expected an active Navex plan, got {Status()} / {Failure()}.");
            player.ReferencePosition = exec.Waypoints[^1];
            path.Finish(exec.CurrentPlanID);
            stop();
        }
        void Complete(Task task)
        {
            Until(() => task.IsCompleted || exec.IsRunning);
            if (exec.IsRunning) Arrive();
            Until(() => task.IsCompleted);
            task.GetAwaiter().GetResult();
        }
        check(fixture.MtrCount + 41 == fixture.Count && fixture.Pi.GetIpcSubscriber<bool>("vnavmesh.Nav.IsReady").HasFunction,
            "vnavmesh and MappingTheRealm providers can be loaded together");
        check(Gate<Func<int>>("ApiVersion")() == 1 && !Read("IsReady") && !Read("IsPathing"),
            "MTR discovery is callable before Navex loads");
        ipc.Bind(router);
        ipc.Update();
        var mesh = Gate<Func<(uint, bool, bool, bool, bool, float)>>("GetMeshStatus");
        check(Read("IsReady") && Wait(Task.Run(() => Read("IsReady"))) && Read("CanFly") &&
            Read("GetJumpsEnabled") && mesh() == (1u, true, true, true, false, 1f), "MTR ready and worker snapshot");
        check(!Read("IsPathfinding") && !Read("IsMoving") && Status() == "Idle", "MTR idle state");
        var build = Gate<Func<uint, Task<bool>>>("BuildZone");
        check(Wait(build(1)) && !Wait(build(2)) && Gate<Func<Task>>("BuildJumps")().IsCompletedSuccessfully,
            "MTR does not claim a remote mesh was built");
        check(Gate<Func<(bool, bool, uint, bool, bool, uint, uint)>>("GetMovementPolicy")().Item1 &&
            Gate<Func<string>>("GetTravelSettings")().Contains("NavexBridge"), "MTR movement policy");
        check(Gate<Func<uint, (byte, uint, uint, Vector3, bool, bool)[]>>("GetUnlocks")(3) is [{ Item2: 11 }],
            "QST unlock tuple");
        check(Wait(Gate<Func<uint, CancellationToken, Task<(uint, Vector3)[]>>>("GetObjectLocations")(1234, default))
            .Single() == (1u, to) && Wait(Gate<Func<CancellationToken, Task<(uint, string, uint, Vector3)[]>>>("GetMenders")(default))
            .Single().Item1 == 1234, "MTR object and mender discovery");
        check(Gate<Func<Vector3, bool, float, Vector3?>>("GetFloor")(new(5, 5, 5), false, 1)?.Y == 1 &&
            Gate<Func<Vector3, float, float, Vector3?>>("GetNearestPointOnMesh")(to, 1, 1) == to &&
            Gate<Func<Vector3?>>("GetMapFlagPosition")() is { X: 5, Z: 3 }, "MTR spatial queries");
        var calculate = Gate<Func<Vector3, Vector3, bool, CancellationToken, Task<Vector3[]>>>("CalculatePath");
        var walk = Gate<Func<Vector3, Vector3, float, CancellationToken, Task<Vector3[]>>>("CalculateWalkingPath");
        var reach = Gate<Func<uint, Vector3, CancellationToken, Options?, Task<bool>>>("CanReach");
        var closest = Gate<Func<(uint, Vector3)[], CancellationToken, Task<int>>>("FindClosestDestination");
        var landable = Gate<Func<Vector3, bool?>>("IsLandable");
        check(landable(to with { Y = 3 }) == true && landable(new(50, 3, 50)) == false &&
            Gate<Func<string[]>>("GetProfiles")().Length == 0, "Navex landing probe and no named MTR profiles");
        var choose = closest([(2, to), (1, to), (1, from + Vector3.UnitX)], default);
        Until(() => choose.IsCompleted);
        check(Wait(choose) == 2 && Wait(closest([], default)) == -1 &&
              Wait(closest([(999, to), (3, to)], default)) == 1 && closest([(1, from)], new(true)).IsCanceled,
              "MTR selects the reachable destination's original index");
        var distance = Gate<Func<Vector3, Vector3, bool, CancellationToken, Task<float?>>>("GetPathDistance");
        var points = Wait(calculate(from, to, false, default));
        check(points.Length != 0 && points[^1] == to && Wait(walk(from, to, 0, default))[^1] == to &&
              Wait(reach(1, to, default, null)) && Math.Abs(Wait(distance(from, to, false, default))!.Value -
              Vector3.Distance(from, to)) < 0.01f, "MTR real mesh path, walking path, reachability and distance");
        check(calculate(from, to, false, new(true)).IsCanceled &&
              walk(from, to, -1, default).IsFaulted, "MTR query cancellation and drop validation");
        game.MeshReady = false;
        check(!Read("IsMoving") && Read("IsReady") && mesh() is { Item2: false, Item5: true } && landable(to) == null &&
              Wait(calculate(from, to, false, default)).Length == 0 &&
              Wait(distance(from, to, false, default)) == null, "MTR player readiness is independent of mesh readiness");
        game.MeshReady = true;
        var along = Gate<Func<Vector3[], bool, Task>>("MoveAlongPath");
        float DestinationTolerance() => (float)exec.Path!.GetType().GetProperty("DestinationTolerance")!.GetValue(exec.Path)!;
        fixture.Caller = "Artisan";
        var other = along(points, false);
        ipc.Update();
        check(exec.IsRunning && DestinationTolerance() == 0.25f, "a different caller cannot claim QST's native path");
        ipc.StopAll();
        check(other.IsCanceled, "manual stop cancels MTR movement");
        fixture.Caller = "Questionable";
        var movement = along(points, false);
        points[^1] = Vector3.Zero;
        ipc.Update();
        check(exec.IsRunning && !movement.IsCompleted && Read("IsMoving") && Read("IsPathingForCaller") &&
              exec.Waypoints[^1] == to && DestinationTolerance() == 0 && Status() == "Walking",
              "MTR preserves the caller's calculated native path until arrival");
        Complete(movement);
        check(!Read("IsPathing") && !Read("IsMoving") && player.ReferencePosition == to, "MTR plan arrival");
        var route = Gate<Func<uint, Vector3, Options?, Task>>("PathTo");
        check(Code(route(1, to, new() { Profile = "custom" })) == "Unavailable" &&
            Code(route(1, to, new() { EnterHouse = true })) == "Unavailable", "unsupported profile or house entry fails before movement");
        var area = Gate<Func<uint, Vector3, float, bool, Options?, Task>>("PathToArea");
        var partial = Gate<Func<uint, Vector3, Options?, Task<(bool, uint, Vector3)>>>("PathToAllowPartial");
        check(route(0, to, null).IsFaulted && route(1, new(float.NaN), null).IsFaulted &&
            area(1, to, -1, true, null).IsFaulted && along([], false).IsFaulted && along(null!, false).IsFaulted &&
            !Read("IsPathing"), "invalid inputs cannot start or replace movement");
        Complete(area(1, to with { Y = 200 }, 1, false, null));
        var reached = partial(1, from, null);
        Complete(reached);
        check(Wait(reached) == (true, 1u, from), "MTR 2D area and reached partial result");
        var move = Gate<Func<Vector3, bool, Task>>("MoveTo");
        Complete(move(to, false));
        var withOptions = Gate<Func<Vector3, bool, Options?, Task>>("MoveToWithOptions");
        Complete(withOptions(from, false, new() { MinRunDistance = 1 }));
        check(game.Sprints == 1, "MTR local movement respects sprint threshold");
        Complete(route(1, to, new() { UseFlight = false, UseMountRoulette = false,
            MountId = 12, MinMountDistance = 0, LandAndDismount = true }));
        check(game.MountId == 12 && game.Dismounts == 1 && !game.Mounted, "MTR mount selection and dismount");
        var flagTask = Gate<Func<Task>>("PathToMapFlag")();
        ipc.Update();
        check(Read("IsPathing") || flagTask.IsFaulted && Code(flagTask) == "NoRoute", "MTR map flag dispatch");
        ipc.StopAll();
        player.ReferencePosition = from;
        RunCallers();
        RunObjects();
        RunTravel();
        check(fixture.MtrCount == fixture.Invoked.Count, $"all {fixture.MtrCount} MTR endpoints exercised");
        var waiting = Task.Factory.StartNew(() => route(1, to, null)).GetAwaiter().GetResult();
        ipc.Dispose();
        Until(() => waiting.IsCompleted);
        check(waiting.IsCanceled && fixture.MtrCount == 0 && fixture.Count == 41, "disposing MTR leaves all legacy IPC intact");
        legacy.Dispose();
        check(fixture.Count == 0, "all providers cleanly unregistered");
        stop();
        player.ReferencePosition = from;
        exec.IsFlying = exec.IsDiving = false;
        control.AllowFlight = true;

        void RunCallers()
        {
            var stopAsync = Gate<Func<Task>>("StopAsync");
            var stopNow = Gate<Action>("Stop");
            var subscriber = fixture.Pi.GetIpcSubscriber<uint, Vector3, ClientOptions, Task>("MappingTheRealm.PathTo");
            var options = new ClientOptions(true, true, false, false, true);
            var otherZone = subscriber.InvokeFunc(2, to, options);
            ipc.Update();
            check(Code(otherZone) == "ZoneChange" && Failure() == "ZoneChange",
                "real Dalamud conversion respects a foreign QST options record");
            var active = subscriber.InvokeFunc(1, to, options);
            Until(() => exec.IsRunning || active.IsCompleted);
            check(exec.IsRunning && Read("IsPathingForCaller") && Failure() == "", "QST owns its active route");
            var id = exec.CurrentPlanID;
            fixture.Caller = "Artisan";
            var busy = move(to, false);
            check(Code(busy) == "Busy" && !Read("IsPathingForCaller") && Failure() == "Busy" &&
                Read("IsPathing"), "MTR route ownership is isolated between callers");
            var queued = route(1, to, new() { QueueIfBusy = true });
            stopNow();
            check(queued.IsCanceled && !active.IsCompleted && exec.CurrentPlanID == id,
                "foreign Stop only removes the caller's queued work");
            var next = route(1, to, new() { QueueIfBusy = true });
            fixture.Caller = "Questionable";
            var replacement = subscriber.InvokeFunc(1, from, options);
            check(active.IsCanceled && !exec.IsRunning && !Read("IsPathingForCaller") && !replacement.IsCompleted,
                "QST replace cancels its own active plan and preserves the other caller's place");
            fixture.Caller = "Artisan";
            Complete(next);
            fixture.Caller = "Questionable";
            Complete(replacement);
            check(player.ReferencePosition == from && !Read("IsPathing"), "queued callers complete in order");
            var pending = Task.Factory.StartNew(() => route(1, to, null)).GetAwaiter().GetResult();
            var stopped = Task.Factory.StartNew(stopAsync).GetAwaiter().GetResult();
            fixture.Caller = "AnotherPlugin";
            ipc.Update();
            Until(() => pending.IsCompleted && stopped.IsCompleted);
            check(pending.IsCanceled && stopped.IsCompletedSuccessfully && !exec.IsRunning,
                "worker route and worker StopAsync retain their original caller and order");
            fixture.Caller = "Questionable";
            exec.IsRunning = true;
            exec.CurrentPlanID = 9981;
            var blocked = route(1, to, null);
            ipc.Update();
            var waitForLegacy = route(1, to, new() { QueueIfBusy = true });
            ipc.Update();
            stopNow();
            check(Code(blocked) == "Busy" && waitForLegacy.IsCanceled && exec.CurrentPlanID == 9981 && exec.IsRunning,
                "MTR cannot replace or stop a running vnavmesh/Navex plan");
            stop();
            var taken = route(1, to, null);
            Until(() => exec.IsRunning || taken.IsCompleted);
            exec.CurrentPlanID = 9990;
            ipc.Update();
            check(taken.IsCanceled && exec.CurrentPlanID == 9990 && exec.IsRunning, "foreign takeover protects the new executor");
            stop();
            game.MeshReady = false;
            var timed = move(to, false);
            ipc.Update();
            check(Status() == "WaitingForMesh", "MTR waits for ground data");
            now += 181000;
            ipc.Update();
            check(Code(timed) == "Timeout" && !exec.IsRunning, "mesh wait is bounded");
            game.MeshReady = true;
            var logout = move(to, false);
            game.LoggedIn = false;
            ipc.Update();
            check(logout.IsCanceled && !Read("IsPathing"), "logout cancels pending routes");
            game.LoggedIn = true;
            fixture.Caller = "";
            check(Code(move(to, false)) == "UnknownCaller", "missing IPC identity cannot own anonymous movement");
            fixture.Caller = "Questionable";
        }
        void RunObjects()
        {
            var byId = Gate<Func<uint, uint, float, Options?, Task>>("PathToInteractableById");
            var at = Gate<Func<uint, Vector3, uint, float, Options?, Task>>("PathToInteractable");
            var any = Gate<Func<uint, Vector3, uint[], Options?, Task>>("PathToAnyInteractable");
            var nearest = Gate<Func<uint[], Options?, Task>>("PathToNearestInteractable");
            var npc = Gate<Func<uint, Options?, Task>>("PathToEnpc");
            var enpcs = Gate<Func<uint[], Options?, Task>>("PathToNearestEnpc");
            var eobjs = Gate<Func<uint[], Options?, Task>>("PathToNearestEobj");
            var mender = Gate<Func<Options?, Task>>("PathToNearestMender");
            var follow = Gate<Func<ulong, float, float, bool, Options?, Task>>("FollowObject");
            var followNpc = Gate<Func<uint, float, float, Task>>("FollowNpc");
            check(nearest([], null).IsFaulted && nearest(null!, null).IsFaulted && follow(1, 3, 2, true, null).IsFaulted,
                "MTR target input validation");
            var unknown = byId(1, 999, 0, null);
            ipc.Update();
            check(Code(unknown) == "UnknownLocation", "QST unknown placement fallback");
            player.ReferencePosition = to;
            var missing = at(1, to, 1234, 2, null);
            ipc.Update();
            now += 2100;
            ipc.Update();
            check(Code(missing) == "TargetNotLoaded" && Failure() == "TargetNotLoaded",
                "a static placement alone does not complete an interaction");
            game.Live = new M.Actor(1234, 222, to, 0.5f, M.ActorKind.Npc, Targetable: false);
            var hidden = byId(1, 1234, 0, null);
            ipc.Update();
            now += 2100;
            ipc.Update();
            check(Code(hidden) == "TargetNotLoaded", "QST waits for a targetable actor");
            game.Live = game.Live.Value with { Targetable = true };
            game.InteractionAllowed = false;
            var obstructed = byId(1, 1234, 0, null);
            ipc.Update();
            check(Code(obstructed) == "NoRoute", "default range checks real interactability");
            game.InteractionAllowed = true;
            player.ReferencePosition = from;
            game.Live = new M.Actor(1234, 222, to, 0.5f, M.ActorKind.Npc);
            Complete(byId(1, 1234, 2, null));
            check(Vector3.Distance(player.ReferencePosition, to) <= 2, "MTR approaches a live target in range");
            Complete(at(1, to, 1234, 2, null));
            Complete(any(1, to, [999, 1234], null));
            Complete(nearest([1234], null));
            Complete(npc(1234, null));
            Complete(enpcs([1234], null));
            Complete(mender(null));
            var tracking = followNpc(1234, 2, 3);
            ipc.Update();
            check(!tracking.IsCompleted && !exec.IsRunning, "follow holds position inside the outer radius");
            game.Live = game.Live.Value with { Position = from };
            Until(() => exec.IsRunning || tracking.IsCompleted);
            game.Live = null;
            ipc.Update();
            check(!exec.IsRunning && Code(tracking) == "TargetNotLoaded", "lost follow target releases Navex plan");
            game.Live = new M.Actor(2222, 333, from, 0.5f, M.ActorKind.Object);
            Complete(follow(333, 1, 2, true, null));
            Complete(eobjs([2222], null));
            check(!exec.IsRunning && !Read("IsPathing"), "approach and event-object tasks complete");
            game.Live = null;
            player.ReferencePosition = from;
        }
        void RunTravel()
        {
            var zone = Gate<Func<uint, Options?, Task>>("PathToTerritory");
            var vesper = Gate<Func<Options?, Task>>("TravelToVesperBay");
            Complete(zone(1, null));
            check(!Wait(reach(2, to, default, new() { MinimumGilReserve = 51 })) &&
                  !Wait(reach(2, to, default, new() { ExcludedAetheryteIds = [10] })) &&
                  !Wait(reach(2, to, default, new() { UseAetherytes = false })) &&
                  !Wait(reach(3, to, default, new() { UseAethernet = false })) &&
                  Wait(reach(4, to, default, new() { MinimumGilReserve = 50 })),
                  "teleport, reserve, exclusion, aethernet and exit restrictions");
            game.CanTeleport = false;
            var noRoute = zone(2, null);
            ipc.Update();
            check(Code(noRoute) == "NoRoute" && game.Teleports == 0, "no fictitious cross-zone success without a connection");
            game.CanTeleport = true;
            game.TravelBusy = true;
            var costly = zone(2, new() { MinimumGilReserve = 50 });
            ipc.Update();
            game.Cost++;
            game.TravelBusy = false;
            ipc.Update();
            check(Code(costly) == "NoRoute" && game.Teleports == 0, "revalidate the ticket price before teleporting");
            game.Cost--;
            var travel = zone(4, null);
            ipc.Update();
            check(!travel.IsCompleted && game.Teleports == 1 && Status() == "WaitingForTerritory",
                "provider acknowledgement alone is not arrival");
            game.Territory = 2;
            ipc.Update();
            check(!travel.IsCompleted && game.Shards == 1, "Lifestream shard transfer after the paid hop");
            game.Territory = 3;
            Until(() => exec.IsRunning || travel.IsCompleted);
            check(exec.IsRunning && !travel.IsCompleted, "walk to a zone line");
            game.Available = false;
            ipc.Update();
            check(!exec.IsRunning && !travel.IsCompleted, "zone change releases the old scene plan");
            game.Territory = 4;
            game.Available = true;
            ipc.Update();
            check(travel.IsCompletedSuccessfully && game.Teleports == 1, "three verified transitions, a single paid hop");
            game.Territory = 1;
            var unexpected = zone(2, null);
            ipc.Update();
            game.Territory = 5;
            ipc.Update();
            check(Code(unexpected) == "ZoneChange", "unexpected territory aborts the trip");
            var restricted = vesper(new() { StayInZone = true });
            ipc.Update();
            check(Code(restricted) == "ZoneChange" && game.TicketsUsed == 0, "Vesper Bay respects StayInZone");
            game.Territory = 140;
            player.ReferencePosition = new(-394, 23, -351);
            var ferry = vesper(null);
            ipc.Update();
            check(game.TicketsUsed == 1 && !ferry.IsCompleted, "Vesper Bay requires ticket use even in western Thanalan");
            game.VesperTickets--;
            ipc.Update();
            check(ferry.IsCompletedSuccessfully && game.TicketsUsed == 1, "Vesper Bay destination and consumption confirmed");
            game.Territory = 1;
            player.ReferencePosition = from;
        }
    }
}

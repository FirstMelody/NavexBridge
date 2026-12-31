using System.Numerics;
using System.Reflection;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using NavexBridge;

internal static class IpcChecks
{
    public static void Run(Action<bool, string> check, Assembly nav, Assembly dalamud, object data,
        object service, object store, NavexRuntime backend, Executor executor)
    {
        var gates = new Dictionary<string, Delegate>();
        var frameworkThread = Environment.CurrentManagedThreadId;
        bool OnFramework() => Environment.CurrentManagedThreadId == frameworkThread;
        var config = Directory.CreateTempSubdirectory("NavexBridge-IPC-");
        object? Handle(string name, MethodInfo method, object?[] args)
        {
            if (!OnFramework() && name.StartsWith("Navex."))
                throw new InvalidOperationException("Worker touched the Navex backend: " + name);
            switch (method.Name)
            {
                case "get_HasAction": case "get_HasFunction": return gates.ContainsKey(name);
                case "InvokeFunc": case "InvokeAction": return gates[name].DynamicInvoke(args);
                case "RegisterFunc": case "RegisterAction": gates.Add(name, (Delegate)args[0]!); break;
                case "UnregisterFunc": case "UnregisterAction": gates.Remove(name); break;
            }
            return null;
        }
        object? InterfaceCall(MethodInfo m, object?[] a)
        {
            if (m.Name == "get_ConfigDirectory") return config;
            if (m.Name is not ("GetIpcSubscriber" or "GetIpcProvider")) return null;
            var name = (string)a[0]!;
            var gate = DispatchProxy.Create(m.ReturnType,typeof(Proxy));
            ((Proxy)gate).Handler = (method,args) => Handle(name,method,args);
            return gate;
        }
        var pi = Proxy.Make<IDalamudPluginInterface>(InterfaceCall);
        IFramework.OnUpdateDelegate? update = null;
        var ticks = new System.Collections.Concurrent.ConcurrentQueue<Action>();
        var framework = Proxy.Make<IFramework>((m,args) =>
        {
            switch (m.Name)
            {
                case "get_IsInFrameworkUpdateThread": return OnFramework();
                case "add_Update": update += (IFramework.OnUpdateDelegate)args[0]!; break;
                case "remove_Update": update -= (IFramework.OnUpdateDelegate)args[0]!; break;
                case "RunOnTick" when args[0] is Func<Task<List<Vector3>>> plan:
                    var result = new TaskCompletionSource<Task<List<Vector3>>>(TaskCreationOptions.RunContinuationsAsynchronously);
                    ticks.Enqueue(() => result.SetResult(plan()));
                    return result.Task.Unwrap();
            }
            return null;
        });
        var commands = Proxy.Make<ICommandManager>((_,_) => true);
        Plugin Load() => new(pi, framework, null!, null!, commands);
        using (var plugin = Load())
        {
            check(gates.Count == 41, "40 IPC registrations plus CN voxel query");
            void Expects<T>(string suffix) => check(gates["vnavmesh." + suffix] is T, suffix + " signature");
            foreach (var key in new[] { "Nav.Reload", "Nav.Rebuild", "Nav.IsAutoLoad", "Nav.PathfindInProgress",
                "Window.IsOpen", "DTR.IsShown", "Path.GetMovementAllowed", "Path.GetAlignCamera" })
                Expects<Func<bool>>(key);
            foreach (var key in new[] { "Nav.SetAutoLoad", "Window.SetOpen", "DTR.SetShown", "Path.SetMovementAllowed",
                "Path.SetAlignCamera" }) Expects<Action<bool>>(key);
            Expects<Action>("Nav.PathfindCancelAll");
            Expects<Func<int>>("Nav.PathfindNumQueued");
            Expects<Func<int>>("Path.NumWaypoints");
            Expects<Func<float>>("Path.GetTolerance");
            Expects<Func<Vector3, Vector3, bool, Task<List<Vector3>>>>("Nav.Pathfind");
            Expects<Func<Vector3, Vector3, bool, float, Task<List<Vector3>>>>("Nav.PathfindWithTolerance");
            Expects<Func<Vector3, Vector3, bool, Vector3, float, Task<List<Vector3>>>>("Nav.PathfindAvoid");
            Expects<Func<Vector3, string, float, (Vector3, Vector3)>>("Nav.BuildBitmap");
            Expects<Func<Vector3, string, float, Vector3, Vector3, (Vector3, Vector3)>>("Nav.BuildBitmapBounded");
            Expects<Func<List<Vector3>, string, float, (Vector3, Vector3)>>("Nav.BuildBitmapMulti");
            Expects<Func<List<Vector3>, string, float, Vector3, Vector3, (Vector3, Vector3)>>("Nav.BuildBitmapMultiBounded");
            Expects<Func<Vector3, float, float, Vector3?>>("Query.Mesh.NearestPoint");
            Expects<Func<Vector3, float, float, Vector3?>>("Query.Mesh.NearestPointReachable");
            Expects<Func<Vector3, float, bool, bool>>("Query.Mesh.IsPointOnMesh");
            Expects<Func<Vector3?>>("Query.Mesh.FlagToPoint");
            Expects<Func<Vector3, float, float, Vector3?>>("Query.Voxel.NearestPoint");
            Expects<Func<bool>>("Nav.IsReady");
            Expects<Func<float>>("Nav.BuildProgress");
            Expects<Func<Vector3, Vector3, bool, CancellationToken, Task<List<Vector3>>>>("Nav.PathfindCancelable");
            Expects<Func<bool>>("Path.IsRunning");
            Expects<Func<List<Vector3>>>("Path.ListWaypoints");
            Expects<Action<List<Vector3>, bool>>("Path.MoveTo");
            Expects<Action<float>>("Path.SetTolerance");
            Expects<Action>("Path.Stop");
            Expects<Func<Vector3, bool, float, Vector3?>>("Query.Mesh.PointOnFloor");
            Expects<Func<Vector3, bool, float, bool>>("SimpleMove.PathfindAndMoveCloseTo");
            Expects<Func<Vector3, bool, bool>>("SimpleMove.PathfindAndMoveTo");
            Expects<Func<bool>>("SimpleMove.PathfindInProgress");
            var isReady = (Func<bool>)gates["vnavmesh.Nav.IsReady"];
            bool WorkerReady() => Task.Run(isReady).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            check(!isReady() && !WorkerReady(), "not ready without Navex");
            check((float)gates["vnavmesh.Nav.BuildProgress"].DynamicInvoke()! == 0, "unbound progress");

            // Run Navex's actual IPC registrations in its own load context, with no live game calls.
            var navPi = DispatchProxy.Create(dalamud.Require("Dalamud.Plugin.IDalamudPluginInterface"),typeof(Proxy));
            ((Proxy)navPi).Handler = InterfaceCall;
            var loader = Fixture.Wire(nav.Require("Navex.Runtime.NavDataLoader"),data,service);
            var ipcType = nav.Require("Navex.Integration.PluginIPC");
            var ipc = Fixture.Wire(ipcType,navPi,data,loader,service,store);
            ipcType.Method("Start").Invoke(ipc,null);
            void Input<T>(string suffix) => check(gates["Navex." + suffix] is T, "Navex." + suffix);
            foreach (var name in new[]{"Nav.IsReady","Nav.IsGroundReady","Nav.IsFlightSupported","Nav.IsFlightReady",
                "Nav.IsBuilding","Nav.Reload","Nav.Rebuild"})
                Input<Func<bool>>(name);
            Input<Func<float>>("Nav.GroundProgress");
            Input<Func<float>>("Nav.FlightProgress");
            Input<Func<Vector3,Vector3,Vector3?>>("Query.Flight.NearestPoint");
            Input<Func<Vector3,int,float,ulong>>("Move.To");
            Input<Func<ulong,bool>>("Move.Execute");
            Input<Action>("Move.Stop");
            var target = Proxy.Make<IExposedPlugin>((m,_) => m.Name == "get_IsLoaded" ? true : null);
            ReflectionAccess.FindField(plugin,"target").SetValue(plugin,target);
            ReflectionAccess.FindField(plugin,"runtime").SetValue(plugin,backend);
            var session = new NavigationSession(backend,_ => {});
            ReflectionAccess.FindField(plugin,"session").SetValue(plugin,session);
            check((bool)gates["vnavmesh.Nav.IsReady"].DynamicInvoke()! &&
                (float)gates["vnavmesh.Nav.BuildProgress"].DynamicInvoke()! == -1, "Navex ready reaches Questionable as 100%");
            var point = new Vector3(4,4,4);
            check(gates["vnavmesh.Query.Voxel.NearestPoint"].DynamicInvoke(point,2f,2f) is Vector3,
                "legacy voxel query calls real Navex flight query");
            void Tick()
            {
                while (ticks.TryDequeue(out var start)) start();
                update!(framework);
            }
            Tick();
            check(WorkerReady(), "worker sees ready without calling Navex off-thread");
            check(!Task.Run(() => (bool)gates["vnavmesh.SimpleMove.PathfindAndMoveTo"].DynamicInvoke(point,false)!).GetAwaiter().GetResult(),
                "off-thread synchronous moves remain forbidden even when ready");
            var navReady = gates["Navex.Nav.IsReady"];
            gates["Navex.Nav.IsReady"] = (Func<bool>)(() => false);
            Tick();
            check(!WorkerReady(), "worker sees navigation data invalidated");
            gates["Navex.Nav.IsReady"] = navReady;
            Tick();
            check(WorkerReady(), "worker sees navigation data republished");

            // VBM polls readiness and requests a path on a worker, then drops the trailing goal.
            var pathfind = (Func<Vector3,Vector3,bool,Task<List<Vector3>>>)gates["vnavmesh.Nav.Pathfind"];
            var start = new Vector3(2,1,2);
            var goal = new Vector3(6,1,7);
            var route = Task.Run(() => pathfind(start, goal, false));
            check(SpinWait.SpinUntil(() => { Tick(); return route.IsCompleted; }, 5000), "worker path completes via framework ticks");
            var points = route.GetAwaiter().GetResult();
            check(points.Count >= 3 && points[0] == start && points[^1] == goal && points[^2] == goal,
                "removing the vnavmesh goal leaves the reachable destination, not just the start");
            points.RemoveAt(points.Count - 1);
            session.Move(points,false);
            check(session.Remaining.SequenceEqual([goal]), "trimmed path executes the native step once");
            session.Stop();
            Exercise(gates, session, config, executor, check);
            check(!WorkerReady(), "reload clears the worker snapshot until the next update");
            Tick();
            check(WorkerReady(), "ready after reload completes");
            ipcType.Method("Stop").Invoke(ipc,null);
            Tick();
            check(!isReady() && !WorkerReady(), "unloaded Navex stops reporting ready");
        }
        check(gates.Count == 0, "IPC disposal");
        Action existing = () => {};
        gates["vnavmesh.Path.Stop"] = existing;
        try { using var unexpected = Load(); throw new Exception("Expected collision"); }
        catch (InvalidOperationException e) when (e.Message.Contains("vnavmesh.Path.Stop")) { }
        check(gates.Count == 1 && ReferenceEquals(gates.Values.Single(), existing), "rollback on channel collision");
        config.Delete();
    }

    private static void Exercise(Dictionary<string,Delegate> gates, NavigationSession session,
        DirectoryInfo config, Executor executor, Action<bool,string> check)
    {
        var called = new HashSet<string>();
        object? Call(string suffix, params object[] args)
        {
            var name = "vnavmesh." + suffix;
            var value = gates[name].DynamicInvoke(args);
            called.Add(name);
            return value;
        }
        bool Read(string suffix) => (bool)Call(suffix)!;
        void Until(Func<bool> done)
        {
            if (!SpinWait.SpinUntil(() => { session.Tick(); return done(); },5000))
                throw new TimeoutException("IPC simulation stalled");
        }
        var from = new Vector3(2,1,2);
        var to = new Vector3(7,1,7);
        check(Read("Nav.IsReady") && (float)Call("Nav.BuildProgress")! == -1,"ready progress via IPC");
        foreach (var (set,get) in new[] { ("Nav.SetAutoLoad","Nav.IsAutoLoad"), ("Window.SetOpen","Window.IsOpen"),
            ("DTR.SetShown","DTR.IsShown"), ("Path.SetAlignCamera","Path.GetAlignCamera") })
        {
            Call(set,true);
            check(Read(get), get + " enabled");
            Call(set,false);
            check(!Read(get), get + " disabled");
        }
        check(Call("Query.Mesh.NearestPoint",from,1f,1f) is Vector3 &&
              Call("Query.Mesh.NearestPointReachable",from,1f,1f) is Vector3 &&
              (bool)Call("Query.Mesh.IsPointOnMesh",from,0.25f,false)! &&
              Call("Query.Mesh.PointOnFloor",from,false,1f) is Vector3 &&
              Call("Query.Mesh.FlagToPoint") is Vector3 &&
              Call("Query.Voxel.NearestPoint",to,1f,1f) is Vector3,"mesh, flag and flight IPC results");
        var file = Path.Combine(config.FullName,"map.bmp");
        foreach (var suffix in new[]{"","Multi","Bounded","MultiBounded"})
        {
            object source = suffix.StartsWith("Multi") ? new List<Vector3>{from,to} : from;
            object[] args = suffix.EndsWith("Bounded") ? [source,file,1f,Vector3.Zero,new Vector3(10)] : [source,file,1f];
            var bounds = ((Vector3,Vector3))Call("Nav.BuildBitmap" + suffix,args)!;
            check(bounds.Item2.X == 10 && File.ReadAllBytes(file)[0] == 'B',"bitmap IPC " + suffix);
            File.Delete(file);
        }
        Task<List<Vector3>> Query(string name, params object[] args) =>
            (Task<List<Vector3>>)Call("Nav." + name,args)!;
        var normal = Query("Pathfind",from,to,false);
        var ranged = Query("PathfindWithTolerance",from,to,false,10f);
        var avoid = Query("PathfindAvoid",from,to,false,new Vector3(4,1,4),1f);
        check(Read("Nav.PathfindInProgress") && (int)Call("Nav.PathfindNumQueued")! == 2, "queued IPC queries");
        Until(() => avoid.IsCompleted);
        check(normal.Result[^1] == to && ranged.Result[^1] == from && avoid.Result.Count >= 3,"queued IPC results");
        using var cts = new CancellationTokenSource();
        var pending = Query("PathfindCancelable",from,to,false,cts.Token);
        Call("Nav.PathfindCancelAll");
        check(pending.IsCanceled && !Read("Nav.PathfindInProgress"),"cancel IPC query");
        var quest = Query("PathfindCancelable",from,to,false,cts.Token);
        Until(() => quest.IsCompleted);
        Call("Path.Stop");
        Call("Path.SetTolerance",0.5f);
        var points = quest.Result.Skip(1).ToList();
        Call("Path.MoveTo",points,false);
        cts.Cancel();
        session.Tick();
        check(Read("Path.IsRunning") && (float)Call("Path.GetTolerance")! == 0.5f &&
              (int)Call("Path.NumWaypoints")! == points.Count - 1 &&
              ((List<Vector3>)Call("Path.ListWaypoints")!).SequenceEqual(points.SkipLast(1)),"Questionable IPC sequence");
        Call("Path.SetMovementAllowed",false);
        check(!Read("Path.GetMovementAllowed"), "pause IPC");
        Call("Path.SetMovementAllowed",true);
        Call("Path.Stop");
        check(!Read("Path.IsRunning") && (int)Call("Path.NumWaypoints")! == 0,"stop IPC");
        Call("Path.MoveTo",new List<Vector3>{new(3,1,4),to},false);
        check((int)Call("Path.NumWaypoints")! == 2,"AutoDuty starts with two waypoints");
        executor.StepIndex = 1;
        check((int)Call("Path.NumWaypoints")! == 1,"AutoDuty sees one remaining waypoint");
        Call("Path.SetTolerance",2f);
        var steps = (Array)executor.Path!.GetType().Property("Steps").GetValue(executor.Path)!;
        // Null once Navex drops the radius from its steps. The session then applies it on arrival.
        var radius = steps.GetType().GetElementType()!.GetProperty("Tolerance");
        bool FinalTolerance(float expected) => radius == null || (float)radius.GetValue(steps.GetValue(1))! == expected;
        check(FinalTolerance(2) && (float)Call("Path.GetTolerance")! == 2,"live IPC updates last waypoint");
        executor.CurrentPlanID = 98765;
        Call("Path.SetTolerance",0.25f);
        Call("Path.SetMovementAllowed",false);
        Call("Path.Stop");
        check(executor.CurrentPlanID == 98765 && executor.MovementAllowed && FinalTolerance(2) &&
              !(bool)Call("SimpleMove.PathfindAndMoveTo",to,false)!,"foreign plan protected from IPC writes");
        executor.CurrentPlanID = 0;
        executor.IsRunning = false;
        Call("Path.SetMovementAllowed",true);
        check(!(bool)Call("SimpleMove.PathfindAndMoveTo",new Vector3(float.NaN),false)! &&
              !(bool)Call("SimpleMove.PathfindAndMoveCloseTo",to,false,-1f)!, "invalid simple IPC arguments");
        // No client movement hooks or live map loader in this harness.
        gates["Navex.Move.To"] = (Func<Vector3,int,float,ulong>)((_,_,_) => 0);
        check(!(bool)Call("SimpleMove.PathfindAndMoveCloseTo",to,false,2f)! && !Read("SimpleMove.PathfindInProgress"),
            "native refusal releases pending state");
        gates["Navex.Move.To"] = (Func<Vector3,int,float,ulong>)((p,mode,r) =>
            p == to && mode == 1 && r == 2 ? executor.CurrentPlanID = 77UL : throw new Exception("unexpected native dispatch"));
        check((bool)Call("SimpleMove.PathfindAndMoveCloseTo",to,false,2f)! && Read("SimpleMove.PathfindInProgress"),
            "strict range forwarded to Navex");
        executor.IsRunning = true;
        check(!Read("SimpleMove.PathfindInProgress") && Read("Path.IsRunning"), "native execution takes over");
        Call("Path.MoveTo",new List<Vector3>(),false);
        check(executor.CurrentPlanID == 0, "empty waypoint list stops owned movement");
        check((bool)Call("SimpleMove.PathfindAndMoveTo",to,false)! && Read("SimpleMove.PathfindInProgress"),
            "AutoDuty ground IPC starts without Move.To");
        Until(() => !Read("SimpleMove.PathfindInProgress"));
        check(Read("Path.IsRunning") && (int)Call("Path.NumWaypoints")! > 0,"AutoDuty sees active waypoints");
        foreach (var action in new[]{"Nav.Reload","Nav.Rebuild"})
        {
            var requested = false;
            gates["Navex." + action] = (Func<bool>)(() => requested = true);
            var queued = Query("Pathfind",from,to,false);
            check(Read(action) && requested && queued.IsCanceled && !Read("Path.IsRunning"), action + " clears state");
        }
        check(called.Count == 41 && called.SetEquals(gates.Keys.Where(k => k.StartsWith("vnavmesh."))),
            "all 41 vnavmesh endpoints invoked through registered handlers");
    }
}

public class Proxy : DispatchProxy
{
    public Func<MethodInfo,object?[],object?> Handler { get; set; } = null!;
    protected override object? Invoke(MethodInfo? method, object?[]? args) => Handler(method!, args ?? []);
    public static T Make<T>(Func<MethodInfo,object?[],object?> handler) where T : class
    {
        var proxy = Create<T,Proxy>();
        ((Proxy)(object)proxy).Handler = handler;
        return proxy;
    }
}

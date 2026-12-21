using System.Numerics;
using System.Reflection;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using NavexBridge;

internal static class IpcChecks
{
    public static void Run(Action<bool, string> check, Assembly nav, Assembly dalamud, object data,
        object service, object store, NavexRuntime backend)
    {
        var gates = new Dictionary<string, Delegate>();
        object? Handle(string name, MethodInfo method, object?[] args)
        {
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
            if (m.Name == "get_ConfigDirectory") return new DirectoryInfo(AppContext.BaseDirectory);
            if (m.Name is not ("GetIpcSubscriber" or "GetIpcProvider")) return null;
            var name = (string)a[0]!;
            var gate = DispatchProxy.Create(m.ReturnType,typeof(Proxy));
            ((Proxy)gate).Handler = (method,args) => Handle(name,method,args);
            return gate;
        }
        var pi = Proxy.Make<IDalamudPluginInterface>(InterfaceCall);
        var framework = Proxy.Make<IFramework>((m,_) => m.Name == "get_IsInFrameworkUpdateThread" ? true : null);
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
            check(!(bool)gates["vnavmesh.Nav.IsReady"].DynamicInvoke()!, "not ready without Navex");
            check((float)gates["vnavmesh.Nav.BuildProgress"].DynamicInvoke()! == 0, "unbound progress");

            // Run Navex's actual IPC registrations in its own load context, with no live game calls.
            var navPi = DispatchProxy.Create(dalamud.Require("Dalamud.Plugin.IDalamudPluginInterface"),typeof(Proxy));
            ((Proxy)navPi).Handler = InterfaceCall;
            var loader = Activator.CreateInstance(nav.Require("Navex.Runtime.NavDataLoader"),
                null,null,null,data,null,null,service,null,null,null,null);
            var ipcType = nav.Require("Navex.Integration.PluginIPC");
            var ipc = Activator.CreateInstance(ipcType,navPi,data,loader,service,store,null);
            ipcType.Method("Start").Invoke(ipc,null);
            void Input<T>(string suffix) => check(gates["Navex." + suffix] is T, "Navex." + suffix);
            foreach (var name in new[]{"Nav.IsReady","Nav.IsGroundReady","Nav.IsFlightSupported","Nav.Reload","Nav.Rebuild"})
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
            ReflectionAccess.FindField(plugin,"session").SetValue(plugin,new NavigationSession(backend,_ => {}));
            check((bool)gates["vnavmesh.Nav.IsReady"].DynamicInvoke()! &&
                (float)gates["vnavmesh.Nav.BuildProgress"].DynamicInvoke()! == -1, "Navex ready reaches Questionable as 100%");
            var point = new Vector3(4,4,4);
            check(gates["vnavmesh.Query.Voxel.NearestPoint"].DynamicInvoke(point,2f,2f) is Vector3,
                "legacy voxel query calls real Navex flight query");
            ipcType.Method("Stop").Invoke(ipc,null);
            check(!(bool)gates["vnavmesh.Nav.IsReady"].DynamicInvoke()!, "unloaded Navex stops reporting ready");
        }
        check(gates.Count == 0, "IPC disposal");
        Action existing = () => {};
        gates["vnavmesh.Path.Stop"] = existing;
        try { using var unexpected = Load(); throw new Exception("Expected collision"); }
        catch (InvalidOperationException e) when (e.Message.Contains("vnavmesh.Path.Stop")) { }
        check(gates.Count == 1 && ReferenceEquals(gates.Values.Single(), existing), "rollback on channel collision");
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

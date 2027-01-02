using System.Numerics;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;

namespace NavexBridge;

public sealed class Plugin : IDalamudPlugin
{
    private const string Command = "/navexbridge";
    private readonly IDalamudPluginInterface pi;
    private readonly IFramework framework;
    private readonly IPluginLog log;
    private readonly IChatGui chat;
    private readonly ICommandManager commands;
    private readonly List<Action> unregister = [];
    private readonly ICallGateSubscriber<bool> ready, groundReady, supportsFlight;
    private readonly ICallGateSubscriber<float> groundProgress, flightProgress;
    private readonly ICallGateSubscriber<Vector3, int, float, ulong> move;
    private IExposedPlugin? target;
    private NavigationSession? session;
    private NavexRuntime? runtime;
    private long nextAttempt;
    private string status = "Waiting for Navex";
    private string? lastFailure;
    private bool hasCommand;
    private bool disposed;
    // Worker polls must not touch the live session or block waiting for a framework tick.
    private volatile bool workerReady;
    private bool alignCamera;
    private string CameraSetting => Path.Combine(pi.ConfigDirectory.FullName, "NavexBridge.camera");

    public Plugin(IDalamudPluginInterface pi, IFramework framework, IPluginLog log, IChatGui chat, ICommandManager commands)
    {
        this.pi = pi;
        this.framework = framework;
        this.log = log;
        this.chat = chat;
        this.commands = commands;
        ready = pi.GetIpcSubscriber<bool>("Navex.Nav.IsReady");
        groundReady = pi.GetIpcSubscriber<bool>("Navex.Nav.IsGroundReady");
        supportsFlight = pi.GetIpcSubscriber<bool>("Navex.Nav.IsFlightSupported");
        groundProgress = pi.GetIpcSubscriber<float>("Navex.Nav.GroundProgress");
        flightProgress = pi.GetIpcSubscriber<float>("Navex.Nav.FlightProgress");
        move = pi.GetIpcSubscriber<Vector3, int, float, ulong>("Navex.Move.To");
        try
        {
            alignCamera = File.Exists(CameraSetting);
            Register();
            hasCommand = commands.AddHandler(Command, new CommandInfo((_, _) => Report())
                { HelpMessage = "显示 NavexBridge 的绑定、算路和移动状态" });
            framework.Update += Update;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void Register()
    {
        string Channel(string suffix)
        {
            var name = "vnavmesh." + suffix;
            var gate = pi.GetIpcSubscriber<object>(name);
            if (gate.HasFunction || gate.HasAction)
                throw new InvalidOperationException($"IPC already registered: {name}. Disable the original vnavmesh first.");
            return name;
        }

        void Func0<T>(string suffix, Func<T> fn)
        {
            var p = pi.GetIpcProvider<T>(Channel(suffix));
            p.RegisterFunc(fn);
            unregister.Add(p.UnregisterFunc);
        }

        void Set<T>(string suffix, Action<T> handler)
        {
            var p = pi.GetIpcProvider<T, object>(Channel(suffix));
            p.RegisterAction(handler);
            unregister.Add(p.UnregisterAction);
        }
        void Func3<A, B, C, R>(string suffix, Func<A, B, C, R> handler)
        {
            var p = pi.GetIpcProvider<A, B, C, R>(Channel(suffix));
            p.RegisterFunc(handler);
            unregister.Add(p.UnregisterFunc);
        }
        void Func5<A, B, C, D, E, R>(string suffix, Func<A, B, C, D, E, R> handler)
        {
            var p = pi.GetIpcProvider<A, B, C, D, E, R>(Channel(suffix));
            p.RegisterFunc(handler);
            unregister.Add(p.UnregisterFunc);
        }

        Func0("Nav.IsReady", () => framework.IsInFrameworkUpdateThread ? IsReady() : workerReady);
        Func0("Nav.Reload", () => Reload("Navex.Nav.Reload"));
        Func0("Nav.Rebuild", () => Reload("Navex.Nav.Rebuild"));
        Func0("Nav.IsAutoLoad", () => Active != null && runtime!.Controls.AutoLoad);
        Set<bool>("Nav.SetAutoLoad", v => Backend.Controls.AutoLoad = v);
        Func0("Nav.PathfindInProgress", () => Active?.PendingCount > 0);
        Func0("Nav.PathfindNumQueued", () => Active?.QueuedCount ?? 0);
        Func3("Nav.Pathfind", (Vector3 a, Vector3 b, bool fly) => Plan(a, b, fly, default));
        var withTolerance = pi.GetIpcProvider<Vector3, Vector3, bool, float, Task<List<Vector3>>>(Channel("Nav.PathfindWithTolerance"));
        withTolerance.RegisterFunc((a, b, fly, range) => Plan(a, b, fly, default, range));
        unregister.Add(withTolerance.UnregisterFunc);
        Func5("Nav.PathfindAvoid", (Vector3 a, Vector3 b, bool fly, Vector3 center, float radius) =>
            Plan(a, b, fly, default, 0, new(center, radius)));
        var cancel = pi.GetIpcProvider<object>(Channel("Nav.PathfindCancelAll"));
        cancel.RegisterAction(() => Active?.CancelAll());
        unregister.Add(cancel.UnregisterAction);

        Func3("Nav.BuildBitmap", (Vector3 p, string file, float size) => Backend.Bitmap([p], file, size));
        Func3("Nav.BuildBitmapMulti", (List<Vector3> p, string file, float size) => Backend.Bitmap(p, file, size));
        Func5("Nav.BuildBitmapBounded", (Vector3 p, string file, float size, Vector3 min, Vector3 max) =>
            Backend.Bitmap([p], file, size, min, max));
        Func5("Nav.BuildBitmapMultiBounded", (List<Vector3> p, string file, float size, Vector3 min, Vector3 max) =>
            Backend.Bitmap(p, file, size, min, max));

        Func3("Query.Mesh.NearestPoint", (Vector3 p, float xz, float y) =>
            Active == null ? null : runtime!.Nearest(p, xz, y, true));
        Func3("Query.Mesh.NearestPointReachable", (Vector3 p, float xz, float y) =>
            Active == null ? null : runtime!.Nearest(p, xz, y, false));
        Func3("Query.Mesh.IsPointOnMesh", (Vector3 p, float y, bool allow) =>
            Active != null && runtime!.Contains(p, y, allow));
        Func0("Query.Mesh.FlagToPoint", () => Active == null ? null : runtime!.Flag());
        // Additional endpoint from the archived AtmoOmen CN fork.
        var voxel = pi.GetIpcSubscriber<Vector3, Vector3, Vector3?>("Navex.Query.Flight.NearestPoint");
        Func3("Query.Voxel.NearestPoint", (Vector3 p, float xz, float y) =>
            Active == null ? null : voxel.InvokeFunc(p, new(xz, y, xz)));

        Func0("Path.NumWaypoints", () => Active?.RemainingCount ?? 0);
        Func0("Path.GetMovementAllowed", () => Active?.MovementAllowed == true);
        Set<bool>("Path.SetMovementAllowed", v => RequireActive().MovementAllowed = v);
        Func0("Path.GetTolerance", () => Active?.Tolerance ?? 0.25f);
        Func0("Path.GetAlignCamera", () => alignCamera);
        Set<bool>("Path.SetAlignCamera", SetCamera);
        Func0("Window.IsOpen", () => Active != null && runtime!.Controls.Window);
        Set<bool>("Window.SetOpen", v => Backend.Controls.Window = v);
        Func0("DTR.IsShown", () => Active != null && runtime!.Controls.Dtr);
        Set<bool>("DTR.SetShown", v => Backend.Controls.Dtr = v);
        Func0("Nav.BuildProgress", Progress);
        Func0("Path.IsRunning", () => Active?.Running == true);
        Func0<List<Vector3>>("Path.ListWaypoints", () => Active?.Remaining ?? []);
        Func0("SimpleMove.PathfindInProgress", () => Active?.SimplePending == true);

        var plan = pi.GetIpcProvider<Vector3, Vector3, bool, CancellationToken, Task<List<Vector3>>>(Channel("Nav.PathfindCancelable"));
        plan.RegisterFunc((a, b, fly, token) => Plan(a, b, fly, token));
        unregister.Add(plan.UnregisterFunc);

        var floor = pi.GetIpcProvider<Vector3, bool, float, Vector3?>(Channel("Query.Mesh.PointOnFloor"));
        floor.RegisterFunc((p, allow, range) => Active == null ? null : runtime!.Floor(p, allow, range));
        unregister.Add(floor.UnregisterFunc);

        var follow = pi.GetIpcProvider<List<Vector3>, bool, object>(Channel("Path.MoveTo"));
        follow.RegisterAction((points, fly) => RequireActive().Move(points, fly));
        unregister.Add(follow.UnregisterAction);

        var stop = pi.GetIpcProvider<object>(Channel("Path.Stop"));
        stop.RegisterAction(() => Active?.Stop());
        unregister.Add(stop.UnregisterAction);

        var tolerance = pi.GetIpcProvider<float, object>(Channel("Path.SetTolerance"));
        tolerance.RegisterAction(value => RequireActive().Tolerance = value);
        unregister.Add(tolerance.UnregisterAction);

        var simple = pi.GetIpcProvider<Vector3, bool, bool>(Channel("SimpleMove.PathfindAndMoveTo"));
        simple.RegisterFunc((p, fly) => SimpleMove(p, fly, 0));
        unregister.Add(simple.UnregisterFunc);

        var close = pi.GetIpcProvider<Vector3, bool, float, bool>(Channel("SimpleMove.PathfindAndMoveCloseTo"));
        close.RegisterFunc(SimpleMove);
        unregister.Add(close.UnregisterFunc);
    }

    private NavigationSession? Active => !disposed && framework.IsInFrameworkUpdateThread &&
        ready.HasFunction && target?.IsLoaded == true && runtime?.IsCurrent() == true ? session : null;

    private NavigationSession RequireActive() => Active ??
        throw new InvalidOperationException("NavexBridge requires a loaded Navex and a framework-thread call");

    private NavexRuntime Backend => Active != null ? runtime! : throw new InvalidOperationException("Navex not ready");

    private bool Reload(string name)
    {
        if (Active is not { } current) return false;
        workerReady = false;
        current.Reset(true);
        return pi.GetIpcSubscriber<bool>(name).InvokeFunc();
    }

    private void SetCamera(bool enabled)
    {
        if (enabled == alignCamera) return;
        if (enabled)
        {
            pi.ConfigDirectory.Create();
            File.WriteAllText(CameraSetting, "enabled");
        }
        else File.Delete(CameraSetting);
        alignCamera = enabled;
    }

    private bool IsReady() => Active != null && ready.InvokeFunc();

    private float Progress()
    {
        if (Active == null) return 0;
        if (ready.InvokeFunc()) return -1;
        var ground = groundReady.InvokeFunc() ? 1f : Math.Clamp(groundProgress.InvokeFunc(), 0, 1);
        return supportsFlight.InvokeFunc() ? (ground + Math.Clamp(flightProgress.InvokeFunc(), 0, 1)) / 2 : ground;
    }

    private Task<List<Vector3>> Plan(Vector3 from, Vector3 to, bool fly, CancellationToken token,
        float range = 0, AvoidZone? avoid = null)
    {
        if (!framework.IsInFrameworkUpdateThread)
            return framework.RunOnTick<List<Vector3>>(() => Plan(from, to, fly, token, range, avoid), cancellationToken: token);
        return Active?.Plan(from, to, fly, token, range, avoid) ?? Task.FromResult(new List<Vector3>());
    }

    private bool SimpleMove(Vector3 p, bool fly, float range) =>
        IsReady() && session!.Simple(p, fly, range, move.InvokeFunc);

    private void Report() => chat.Print($"[NavexBridge] {status} | Ready={IsReady()} | " +
        $"Queries={Active?.PendingCount ?? 0} | SimplePending={Active?.SimplePending == true} | Moving={Active?.Running == true}" +
        (Active?.SimpleFailure is { } failure ? $" | SimpleMove failed: {failure}" : ""));

    private void Update(IFramework _)
    {
        IExposedPlugin? plugin = target;
        try
        {
            if (session != null && Active == null) Detach(false);
            if (session == null && Environment.TickCount64 >= nextAttempt)
            {
                nextAttempt = Environment.TickCount64 + 1000;
                if (!ready.HasFunction) return;
                plugin = pi.InstalledPlugins.FirstOrDefault(p => p.InternalName == "Navex" && p.IsLoaded);
                if (plugin == null) return;
                runtime = NavexRuntime.Bind(plugin, pi);
                session = new(runtime, message => log.Debug(message));
                target = plugin;
                lastFailure = null;
                status = $"Navex {plugin.Version} bound ({runtime.GroundBackend})";
                log.Information(status);
            }
            session?.Tick();
            workerReady = session != null && ready.InvokeFunc();
            if (alignCamera && session is { Running: true, MovementAllowed: true })
                CameraAlignment.Update(session.Direction, (float)framework.UpdateDelta.TotalSeconds);
        }
        catch (Exception ex)
        {
            Detach(Active != null);
            nextAttempt = Environment.TickCount64 + 10000;
            status = $"Navex {plugin?.Version} failed: {ex.GetBaseException().Message}";
            // An incompatible version fails the same way on every retry. Report it once.
            if (status != lastFailure) log.Error(ex, status);
            lastFailure = status;
        }
    }

    private void Detach(bool stop)
    {
        workerReady = false;
        var old = session;
        session = null;
        runtime = null;
        target = null;
        status = "Waiting for Navex";
        old?.Reset(stop);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        workerReady = false;
        framework.Update -= Update;
        if (hasCommand) commands.RemoveHandler(Command);
        foreach (var cleanup in unregister) cleanup();
        unregister.Clear();
        Detach(ready.HasFunction && target?.IsLoaded == true && framework.IsInFrameworkUpdateThread &&
               runtime?.IsCurrent() == true);
    }
}

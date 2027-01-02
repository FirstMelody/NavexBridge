using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace NavexBridge.Mtr;

public sealed class Plugin : IDalamudPlugin
{
    private const string Command = "/navexmtr";
    private readonly IDalamudPluginInterface pi;
    private readonly IFramework framework;
    private readonly IPluginLog log;
    private readonly IChatGui chat;
    private readonly ICommandManager commands;
    private readonly CancellationTokenSource lifetime = new();
    private readonly GameWorld game;
    private readonly MtrIpc ipc;
    private readonly bool commandAdded;
    private readonly Dalamud.Plugin.Ipc.ICallGateSubscriber<bool> ready;
    private IExposedPlugin? target;
    private NavexRuntime? backend;
    private MtrRouter? router;
    private string? failure;
    private long retry;
    private bool disposed;

    public Plugin(IDalamudPluginInterface pi, IFramework framework, IPluginLog log, IChatGui chat,
        ICommandManager commands, IClientState client, IObjectTable objects, ICondition condition,
        IAetheryteList aetherytes, IDataManager data)
    {
        this.pi = pi;
        this.framework = framework;
        this.log = log;
        this.chat = chat;
        this.commands = commands;
        ready = pi.GetIpcSubscriber<bool>("Navex.Nav.IsReady");
        try
        {
            game = new(pi, client, objects, condition, aetherytes, data, log, lifetime.Token);
            ipc = new(pi, framework, game);
            commandAdded = commands.AddHandler(Command, new CommandInfo(Report)
                { HelpMessage = "显示 NavexBridge（MTR）状态，使用 /navexmtr stop 取消本桥的所有路线" });
            framework.Update += Update;
        }
        catch { Dispose(); throw; }
    }

    private bool Live => ready.HasFunction && target?.IsLoaded == true && backend?.IsCurrent() == true;

    private void Update(IFramework _)
    {
        try
        {
            if (router != null && !Live) Unbind(false);
            if (router == null && Environment.TickCount64 >= retry)
            {
                retry = Environment.TickCount64 + 1000;
                if (ready.HasFunction && pi.InstalledPlugins.FirstOrDefault(p => p.InternalName == "Navex" && p.IsLoaded) is { } plugin)
                {
                    var nav = NavexRuntime.Bind(plugin, pi);
                    backend = nav;
                    target = plugin;
                    router = new(nav, game, message => log.Debug(message));
                    ipc.Bind(router);
                    failure = null;
                    log.Information($"NavexBridge (MTR) bound Navex {plugin.Version} ({nav.GroundBackend})");
                }
            }
            ipc.Update();
        }
        catch (Exception error)
        {
            Unbind(Live);
            retry = Environment.TickCount64 + 10000;
            var reason = error.GetBaseException().Message;
            if (reason != failure) log.Error(error, "NavexBridge (MTR) binding or update failed");
            failure = reason;
        }
    }

    private void Report(string command, string args)
    {
        if (args.Trim().Equals("stop", StringComparison.OrdinalIgnoreCase)) ipc.StopAll();
        var catalog = game.Catalog.IsCompletedSuccessfully ? $"{game.Catalog.Result.Places.Count} IDs" : game.Catalog.Status.ToString();
        var status = router == null ? failure ?? "等待 Navex" :
            $"Navex {target!.Version} ({backend!.GroundBackend}) | T{game.Territory} | Ground={game.Mesh.GroundReady} | {router.Status} | {router.Owner ?? "-"}";
        chat.Print($"[NavexBridge (MTR)] {status} | Lifestream={game.CanTeleport} | {catalog}");
    }

    private void Unbind(bool stop)
    {
        ipc?.Bind(null);
        router?.Detach(stop);
        router = null;
        backend = null;
        target = null;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        framework.Update -= Update;
        if (commandAdded) commands.RemoveHandler(Command);
        lifetime.Cancel();
        ipc?.Dispose();
        Unbind(framework.IsInFrameworkUpdateThread && Live);
        lifetime.Dispose();
    }
}

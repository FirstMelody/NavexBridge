extern alias mtr;
using System.Numerics;
using System.Reflection;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using M = mtr::NavexBridge.Mtr;

internal sealed class MtrFixture
{
    private readonly int threadId = Environment.CurrentManagedThreadId;
    private readonly Dictionary<string, Delegate> gates = [];
    public readonly HashSet<string> Invoked = [];
    public string Caller = "Questionable";
    public readonly IDalamudPluginInterface Pi;
    public readonly IFramework Framework;
    public readonly ICommandManager Commands = Proxy.Make<ICommandManager>((_, _) => true);
    public readonly World Game = new();
    public const string Prefix = "MappingTheRealm.";
    public int Count => gates.Count;
    public int MtrCount => gates.Keys.Count(s => s.StartsWith(Prefix));
    public void AddConflict() => gates.Add(Prefix + "ApiVersion", (Func<int>)(() => 99));
    public void RemoveConflict() => gates.Remove(Prefix + "ApiVersion");

    public MtrFixture()
    {
        Framework = Proxy.Make<IFramework>((method, _) => method.Name == "get_IsInFrameworkUpdateThread"
            ? Environment.CurrentManagedThreadId == threadId : null);
        Pi = Proxy.Make<IDalamudPluginInterface>((method, args) =>
        {
            if (method.Name == "get_ConfigDirectory") return new DirectoryInfo(AppContext.BaseDirectory);
            if (method.Name is not ("GetIpcSubscriber" or "GetIpcProvider")) return null;
            var name = (string)args[0]!;
            var proxy = DispatchProxy.Create(method.ReturnType, typeof(Proxy));
            ((Proxy)proxy).Handler = (m, a) => Handle(name, m, a);
            return proxy;
        });
    }

    private object? Handle(string name, MethodInfo m, object?[] a)
    {
        switch (m.Name)
        {
            case "get_HasFunction": return gates.TryGetValue(name, out var d) && d.Method.ReturnType != typeof(void);
            case "get_HasAction": return gates.TryGetValue(name, out var action) && action.Method.ReturnType == typeof(void);
            case "RegisterFunc": case "RegisterAction": gates.Add(name, (Delegate)a[0]!); break;
            case "UnregisterFunc": case "UnregisterAction": gates.Remove(name); break;
            case "GetContext":
                var owner = Caller;
                return new IpcContext { SourcePlugin = Proxy.Make<IExposedPlugin>((p, _) =>
                    p.Name == "get_InternalName" ? owner : null) };
            case "InvokeFunc": return Invoke(name, m.ReturnType, a);
            case "InvokeAction": gates[name].DynamicInvoke(a); break;
        }
        return null;
    }

    // Use Dalamud's own argument and return conversion. QST and the provider do not
    // share their options type, and Task<T> where a client expects Task is not safe.
    private object? Invoke(string name, Type result, object?[] args)
    {
        var type = typeof(IDalamudPluginInterface).Assembly.GetType("Dalamud.Plugin.Ipc.Internal.CallGateChannel", true)!;
        var channel = Activator.CreateInstance(type, name)!;
        type.GetProperty("Func")!.SetValue(channel, gates[name]);
        return type.GetMethod("InvokeFunc", BindingFlags.NonPublic | BindingFlags.Instance)!
            .MakeGenericMethod(result).Invoke(channel, [args]);
    }

    public T Gate<T>(string suffix) where T : Delegate
    {
        var d = gates[Prefix + suffix];
        if (d is not T typed || d.Method.ReturnType != typeof(T).GetMethod("Invoke")!.ReturnType)
            throw new Exception($"Unexpected signature for {suffix}: {d.GetType()}");
        Invoked.Add(suffix);
        return typed;
    }

    public sealed class World : M.IGame
    {
        public bool LoggedIn { get; set; } = true;
        public bool Available { get; set; } = true;
        public bool Mounted { get; set; }
        public bool Casting { get; set; }
        public bool InCombat { get; set; }
        public uint Territory { get; set; } = 1;
        public bool MeshReady = true;
        public (uint, bool, bool, bool, bool, float) Mesh => (Territory, MeshReady, MeshReady, MeshReady,
            !MeshReady, MeshReady ? 1 : 0.5f);
        public M.Actor? Live;
        public bool InteractionAllowed { get; set; } = true;
        public bool CanInteract(ulong instance) => InteractionAllowed && Live?.Instance == instance;
        public M.Actor? Find(uint[]? ids, ulong instance, M.ActorKind kind, Vector3 near) =>
            Live is { } a && (instance != 0 ? a.Instance == instance : ids?.Contains(a.Id) == true) &&
            (kind == M.ActorKind.Any || a.Kind == kind) ? a : null;
        public Task<M.TravelCatalog> Catalog { get; set; } = Task.FromResult(new M.TravelCatalog(
            [new(1234, 1, new(7, 1, 7), M.ActorKind.Npc)],
            [new(10, 2, new(2, 1, 2), 1, true), new(11, 3, new(5, 1, 4), 1, false)],
            [new(3, 4, new(6, 1, 6), new(2, 1, 2))], [],
            [(1234, "Mender", 1, new(7, 1, 7))]));
        public bool Unlocked(uint id) => id is 10 or 11;
        public (byte, uint, uint, Vector3, bool, bool)[] Unlocks(uint territory) =>
            [(1, 11, 11, new(5, 1, 4), true, false)];
        public uint Cost = 50;
        public M.Ticket[] Tickets() => [new(10, 0, 2, Cost)];
        public uint Gil { get; set; } = 100;
        public bool CanTeleport { get; set; } = true;
        public bool CanUseAethernet { get; set; } = true;
        public bool TravelBusy { get; set; }
        public int Teleports, Shards, TicketsUsed, Sprints, Dismounts;
        public uint? MountId;
        public bool Teleport(M.Ticket ticket) => ticket.Id == 10 && ++Teleports > 0;
        public bool Aethernet(uint id) => id == 11 && ++Shards > 0;
        public int VesperTickets { get; set; } = 2;
        public bool UseVesperTicket() => ++TicketsUsed > 0;
        public bool Mount(uint id) { MountId = id; return Mounted = true; }
        public bool Dismount() { Dismounts++; Mounted = false; return true; }
        public void Sprint() => Sprints++;
    }
}

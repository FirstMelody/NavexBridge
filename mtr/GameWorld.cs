using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using NativeObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace NavexBridge.Mtr;

// Except for the local asset index, all getters and actions run on the framework thread.
internal sealed class GameWorld : IGame
{
    private readonly IClientState client;
    private readonly IObjectTable objects;
    private readonly ICondition condition;
    private readonly IAetheryteList tickets;
    private readonly ICallGateSubscriber<bool> ground, flight, supportsFlight, building, busy;
    private readonly ICallGateSubscriber<float> groundProgress, flightProgress;
    private readonly ICallGateSubscriber<uint, byte, bool> teleport;
    private readonly ICallGateSubscriber<uint, bool> aethernet;
    public Task<TravelCatalog> Catalog { get; }

    public GameWorld(IDalamudPluginInterface pi, IClientState client, IObjectTable objects, ICondition condition,
        IAetheryteList tickets, IDataManager data, IPluginLog log, CancellationToken token)
    {
        this.client = client;
        this.objects = objects;
        this.condition = condition;
        this.tickets = tickets;
        ground = pi.GetIpcSubscriber<bool>("Navex.Nav.IsGroundReady");
        flight = pi.GetIpcSubscriber<bool>("Navex.Nav.IsFlightReady");
        supportsFlight = pi.GetIpcSubscriber<bool>("Navex.Nav.IsFlightSupported");
        building = pi.GetIpcSubscriber<bool>("Navex.Nav.IsBuilding");
        groundProgress = pi.GetIpcSubscriber<float>("Navex.Nav.GroundProgress");
        flightProgress = pi.GetIpcSubscriber<float>("Navex.Nav.FlightProgress");
        busy = pi.GetIpcSubscriber<bool>("Lifestream.IsBusy");
        teleport = pi.GetIpcSubscriber<uint, byte, bool>("Lifestream.Teleport");
        aethernet = pi.GetIpcSubscriber<uint, bool>("Lifestream.AethernetTeleportById");
        var game = data.GameData;
        Catalog = Task.Run(() => TravelCatalog.Load(game, token, message => log.Warning(message)), token);
        _ = Catalog.ContinueWith(t => log.Error(t.Exception!, "Local travel index failed"), CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    public uint Territory => client.TerritoryType;
    public bool LoggedIn => client.IsLoggedIn;
    public bool Available => LoggedIn && Territory != 0 && objects.LocalPlayer != null &&
        !condition[ConditionFlag.BetweenAreas] && !condition[ConditionFlag.BetweenAreas51];
    public bool Mounted => condition[ConditionFlag.Mounted];
    public bool Casting => objects.LocalPlayer?.IsCasting == true;
    public bool InCombat => condition[ConditionFlag.InCombat];
    public bool TravelBusy => busy.HasFunction && busy.InvokeFunc();
    public bool CanTeleport => busy.HasFunction && teleport.HasFunction;
    public bool CanUseAethernet => busy.HasFunction && aethernet.HasFunction;

    public MeshStatus Mesh
    {
        get
        {
            if (!Available || !ground.HasFunction) return (Territory, false, false, false, false, -1);
            var walk = ground.InvokeFunc();
            var fly = flight.HasFunction && flight.InvokeFunc();
            var air = supportsFlight.HasFunction && supportsFlight.InvokeFunc();
            var loading = building.HasFunction ? building.InvokeFunc() : !walk || air && !fly;
            var progress = walk ? 1f : groundProgress.HasFunction ? Math.Clamp(groundProgress.InvokeFunc(), 0, 1) : 0;
            if (air) progress = (progress + (fly ? 1 : flightProgress.HasFunction ? Math.Clamp(flightProgress.InvokeFunc(), 0, 1) : 0)) / 2;
            // Navex publishes jump links as part of its ground data.
            return (Territory, walk, fly, walk, loading, !loading && !walk ? -1 : progress);
        }
    }

    public Actor? Find(uint[]? ids, ulong instance, ActorKind kind, Vector3 near)
    {
        Actor? found = null;
        var best = float.PositiveInfinity;
        foreach (var obj in objects)
        {
            if (instance != 0 ? obj.GameObjectId != instance : ids == null || !ids.Contains(obj.BaseId)) continue;
            var actorKind = obj.ObjectKind switch
            {
                ObjectKind.EventNpc or ObjectKind.BattleNpc => ActorKind.Npc,
                ObjectKind.EventObj => ActorKind.Object,
                _ => ActorKind.Any,
            };
            if (kind != ActorKind.Any && actorKind != kind) continue;
            var targetable = obj.IsTargetable;
            var distance = Vector3.DistanceSquared(near, obj.Position);
            if (found is { } previous && (previous.Targetable == targetable ? distance >= best : !targetable)) continue;
            best = distance;
            found = new(obj.BaseId, obj.GameObjectId, obj.Position, obj.HitboxRadius, actorKind, targetable);
            if (instance != 0) break;
        }
        return found;
    }

    public unsafe bool CanInteract(ulong instance)
    {
        if (objects.LocalPlayer is not { Address: not 0 } player ||
            objects.SearchById(instance) is not { IsTargetable: true, Address: not 0 } target) return false;
        var events = EventFramework.Instance();
        return events != null && events->CheckInteractRange((NativeObject*)player.Address, (NativeObject*)target.Address, 1, false);
    }

    public unsafe bool Unlocked(uint id)
    {
        var ui = UIState.Instance();
        return ui != null && id < ui->UnlockedAetherytesBitArray.BitCount && ui->IsAetheryteUnlocked(id);
    }

    public unsafe Unlock[] Unlocks(uint territory)
    {
        if (!Available || !Catalog.IsCompletedSuccessfully) return [];
        var ui = UIState.Instance();
        var player = PlayerState.Instance();
        if (ui == null || player == null) return [];
        var result = new List<Unlock>();
        foreach (var spot in Catalog.Result.Discoveries[territory])
        {
            var known = spot.Kind switch
            {
                2 => player->IsAetherCurrentUnlocked(spot.UnlockId),
                3 => ui->IsChocoboTaxiStandUnlocked(spot.UnlockId),
                _ => Unlocked(spot.UnlockId),
            };
            result.Add((spot.Kind, spot.Id, spot.UnlockId, spot.Position, known,
                !known && (spot.Quest == 0 || QuestManager.IsQuestComplete(spot.Quest))));
        }
        return [.. result];
    }

    public Ticket[] Tickets() => [.. tickets.Where(t => !t.IsApartment && !t.IsSharedHouse && t.Ward == 0 && t.Plot == 0)
        .Select(t => new Ticket(t.AetheryteId, t.SubIndex, t.TerritoryId, t.GilCost))];

    public unsafe uint Gil
    {
        get
        {
            var inventory = InventoryManager.Instance();
            return inventory == null ? 0 : inventory->GetGil();
        }
    }
    public bool Teleport(Ticket ticket) => CanTeleport && !TravelBusy && teleport.InvokeFunc(ticket.Id, ticket.SubIndex);
    public bool Aethernet(uint id) => CanUseAethernet && !TravelBusy && aethernet.InvokeFunc(id);

    private const uint VesperTicket = 30362;
    public unsafe int VesperTickets
    {
        get
        {
            var inventory = InventoryManager.Instance();
            return inventory == null ? -1 : inventory->GetInventoryItemCount(VesperTicket);
        }
    }
    public bool UseVesperTicket() => Use(ActionType.Item, VesperTicket, 65535);

    public bool Mount(uint id) => !Mounted && !InCombat &&
        (id == 0 ? Use(ActionType.GeneralAction, 9) : Use(ActionType.Mount, id));
    public bool Dismount() => Mounted && Use(ActionType.GeneralAction, 23);
    public void Sprint()
    {
        if (!Mounted && !InCombat) Use(ActionType.Action, 3);
    }

    private static unsafe bool Use(ActionType type, uint id, uint extra = 0)
    {
        var manager = ActionManager.Instance();
        return manager != null && manager->GetActionStatus(type, id) == 0 && manager->UseAction(type, id, extraParam: extra);
    }
}

global using MeshStatus = (uint TerritoryId, bool GroundReady, bool FlightReady, bool JumpsReady, bool IsBuilding, float Progress);
global using Unlock = (byte Kind, uint DataId, uint UnlockId, System.Numerics.Vector3 Position, bool Unlocked, bool Available);
global using Location = (uint TerritoryId, System.Numerics.Vector3 Position);
global using RouteFailure = (string Code, string Message, string Report);
global using RouteResult = (bool ReachedDestination, uint TerritoryId, System.Numerics.Vector3 Position);
global using Mender = (uint BaseId, string Name, uint TerritoryId, System.Numerics.Vector3 Position);
using System.Numerics;

namespace NavexBridge.Mtr;

// Dalamud converts client-specific option records by property name. Nullable fields
// distinguish a caller's explicit false/zero from an omitted setting.
public sealed record TravelOptions
{
    public bool? QueueIfBusy { get; init; }
    public bool? ReplaceOwnRoute { get; init; }
    public float? InteractionRange { get; init; }
    public float? MaxGroundSnapDistance { get; init; }
    public string? Profile { get; init; }
    public bool? EnterHouse { get; init; }
    public bool? StayInZone { get; init; }
    public bool? UseMount { get; init; }
    public bool? UseMountRoulette { get; init; }
    public uint? MountId { get; init; }
    public bool? UseFlight { get; init; }
    public bool? LandAndDismount { get; init; }
    public bool? UseSprint { get; init; }
    public bool? UseJumps { get; init; }
    public uint? MinMountDistance { get; init; }
    public uint? MinRunDistance { get; init; }
    public bool? UseAetherytes { get; init; }
    public bool? UseAethernet { get; init; }
    public bool? PreferCheapest { get; init; }
    public bool? PreferFastest { get; init; }
    public int? MinimumGilReserve { get; init; }
    public int? MinimumPaidTravelSavingsSeconds { get; init; }
    public uint[]? ExcludedAetheryteIds { get; init; }

    internal TravelOptions Snapshot()
    {
        Validate.Range(InteractionRange ?? 0);
        Validate.Range(MaxGroundSnapDistance ?? 0);
        if (!string.IsNullOrWhiteSpace(Profile) || EnterHouse == true)
            throw new TravelError("Unavailable", "NavexBridge does not support MTR profiles or housing.");
        if (MinimumGilReserve < 0 || MinimumPaidTravelSavingsSeconds < 0)
            throw new ArgumentOutOfRangeException(nameof(MinimumGilReserve));
        return this with { ExcludedAetheryteIds = ExcludedAetheryteIds?.ToArray() };
    }
}

internal enum Destination { Position, Area, Territory, Interactable, Follow, Waypoints, Flag, VesperBay, Mender }
internal enum ActorKind { Any, Npc, Object }

internal sealed record Request(Destination Kind, uint Territory = 0, Vector3? Point = null, float Radius = 0,
    bool IncludeHeight = true, bool? Fly = null, uint[]? Ids = null, ActorKind Actor = ActorKind.Any,
    ulong ObjectId = 0, float Minimum = 0, bool Approach = false, Vector3[]? Points = null, bool Partial = false)
{
    public Request Snapshot()
    {
        if (Point is { } p) Validate.Point(p);
        Validate.Range(Radius);
        Validate.Range(Minimum);
        if (Kind is Destination.Territory or Destination.Area || Kind == Destination.Position && Fly == null)
            ArgumentOutOfRangeException.ThrowIfZero(Territory);
        if (Kind == Destination.Follow && (Minimum >= Radius || ObjectId == 0 && Ids == null))
            throw new ArgumentOutOfRangeException(nameof(Radius));
        if (Kind == Destination.Interactable && Ids == null || Ids is { Length: 0 } || Ids?.Contains(0u) == true)
            throw new ArgumentException("Expected nonzero object IDs.");
        if (Kind == Destination.Waypoints && Points == null) throw new ArgumentNullException(nameof(Points));
        if (Points != null)
        {
            if (Points.Length == 0) throw new ArgumentException("Expected at least one waypoint.");
            foreach (var point in Points) Validate.Point(point);
        }
        return this with { Ids = Ids?.ToArray(), Points = Points?.ToArray() };
    }
}

internal static class Validate
{
    public static void Point(Vector3 p)
    {
        if (!float.IsFinite(p.LengthSquared())) throw new ArgumentOutOfRangeException(nameof(p));
    }

    public static void Range(float range)
    {
        if (!float.IsFinite(range) || range < 0) throw new ArgumentOutOfRangeException(nameof(range));
    }
}

internal sealed class TravelError : InvalidOperationException
{
    public TravelError(string code, string message) : base(message) => Data["MappingTheRealm.Code"] = code;
    public static TravelError NoRoute(string reason) => new("NoRoute", reason);
}

internal readonly record struct Actor(uint Id, ulong Instance, Vector3 Position, float Hitbox, ActorKind Kind, bool Targetable = true);
internal readonly record struct Ticket(uint Id, byte SubIndex, uint Zone, uint Gil);

internal interface IGame
{
    bool LoggedIn { get; }
    bool Available { get; }
    bool Mounted { get; }
    bool Casting { get; }
    int VesperTickets { get; }
    bool InCombat { get; }
    uint Territory { get; }
    MeshStatus Mesh { get; }
    Actor? Find(uint[]? ids, ulong instance, ActorKind kind, Vector3 near);
    bool CanInteract(ulong instance);
    Task<TravelCatalog> Catalog { get; }
    bool Unlocked(uint id);
    Unlock[] Unlocks(uint territory);
    Ticket[] Tickets();
    uint Gil { get; }
    bool CanTeleport { get; }
    bool CanUseAethernet { get; }
    bool TravelBusy { get; }
    bool Teleport(Ticket ticket);
    bool Aethernet(uint id);
    bool UseVesperTicket();
    bool Mount(uint id);
    bool Dismount();
    void Sprint();
}

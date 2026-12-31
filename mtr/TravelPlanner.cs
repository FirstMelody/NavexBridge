using System.Numerics;

namespace NavexBridge.Mtr;

internal readonly record struct Goal(uint Zone, Vector3? Position, uint Id = 0);
internal enum Transfer { Teleport, Aethernet, Exit }
internal sealed record Leg(Transfer Kind, uint From, uint To, Vector3 Origin, Vector3 Arrival,
    Ticket Ticket = default, uint Shard = 0);
internal sealed record Trip(Goal Goal, Leg[] Legs);

// Use a separate state for each arrival point. Two exits into the same zone can
// leave the player on opposite sides of the map. Local segments are validated
// again by Navex when that territory's actual mesh is available.
internal static class TravelPlanner
{
    private sealed record Node(Location At, double Cost, Node? Previous = null, Leg? Via = null);
    private const double Speed = 6; // approximate seconds of walking, not an ETA

    public static Trip? Choose(IGame game, Vector3 start, TravelOptions options, IEnumerable<Goal> destinations)
    {
        var origin = game.Territory;
        var goals = destinations.Where(g => g.Zone != 0).ToLookup(g => g.Zone);
        if (goals.Count == 0) return null;
        if (goals.Contains(origin))
            return new(goals[origin].MinBy(g => Distance(start, g.Position)), []);
        if (options.StayInZone == true || !game.Catalog.IsCompletedSuccessfully) return null;

        var catalog = game.Catalog.Result;
        var exits = catalog.Crossings.ToLookup(e => e.From);
        bool Included(uint id) => options.ExcludedAetheryteIds?.Contains(id) != true;
        var network = options.UseAethernet != false && game.CanUseAethernet
            ? catalog.Crystals.Where(c => c.Group != 0 && Included(c.Id) && game.Unlocked(c.Id)).ToArray()
            : [];
        var origins = network.ToLookup(n => n.Zone);
        var connections = network.ToLookup(n => n.Group);
        var queue = new PriorityQueue<Node, double>();
        var costs = new Dictionary<Location, double>();
        var first = new Node((origin, start), 0);
        queue.Enqueue(first, 0);
        costs.Add(first.At, 0);
        var best = double.PositiveInfinity;
        Node? last = null;
        Goal goal = default;
        void Add(Node parent, Leg leg, double seconds)
        {
            var cost = parent.Cost + seconds;
            var at = (leg.To, leg.Arrival);
            if (cost >= best || (costs.TryGetValue(at, out var earlier) && earlier <= cost)) return;
            costs[at] = cost;
            queue.Enqueue(new(at, cost, parent, leg), cost);
        }

        // Only one paid hop, at the beginning. Never choose houses or incur another
        // charge after a failed or interrupted teleport.
        if (options.UseAetherytes != false && game.CanTeleport)
        {
            var gil = game.Gil;
            var crystals = catalog.Crystals.Where(c => c.Main).ToDictionary(c => c.Id);
            foreach (var ticket in game.Tickets())
            {
                if (ticket.Zone == origin || !Included(ticket.Id) || !Affordable(ticket, gil, options) ||
                    !crystals.TryGetValue(ticket.Id, out var crystal) || crystal.Zone != ticket.Zone) continue;
                var price = ticket.Gil == 0 ? 0 : (double)(options.MinimumPaidTravelSavingsSeconds ?? 0) +
                    (options.PreferCheapest == true ? ticket.Gil * 100000d : 0);
                Add(first, new(Transfer.Teleport, origin, ticket.Zone, start, crystal.Position, ticket), 15 + price);
            }
        }

        while (queue.TryDequeue(out var node, out var cost))
        {
            if (cost >= best) break;
            if (cost > costs[node.At]) continue;
            var (zone, at) = node.At;
            foreach (var target in goals[zone])
            {
                var total = cost + Distance(at, target.Position) / Speed;
                if (total >= best) continue;
                best = total;
                last = node;
                goal = target;
            }
            if (goals.Contains(zone)) continue;
            foreach (var exit in exits[zone])
                Add(node, new(Transfer.Exit, zone, exit.To, exit.Gate, exit.Arrival),
                    6 + Distance(at, exit.Gate) / Speed);
            foreach (var source in origins[zone])
                foreach (var dest in connections[source.Group])
                {
                    if (dest.Zone == zone) continue;
                    Add(node, new(Transfer.Aethernet, zone, dest.Zone, source.Position, dest.Position, Shard: dest.Id),
                        9 + Distance(at, source.Position) / Speed);
                }
        }
        if (last == null) return null;
        var legs = new Stack<Leg>();
        for (var node = last; node?.Via != null; node = node.Previous) legs.Push(node.Via);
        return new(goal, legs.ToArray());
    }

    public static bool Affordable(Ticket ticket, uint gil, TravelOptions options) =>
        ticket.Gil == 0 || (long)ticket.Gil + (options.MinimumGilReserve ?? 0) <= gil;

    private static float Distance(Vector3 from, Vector3? to) => to is { } p ? Vector3.Distance(from, p) : 0;
}

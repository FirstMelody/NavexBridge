using System.Numerics;

namespace NavexBridge.Mtr;

internal sealed partial class MtrRouter
{
    private IEnumerable<string> Travel(Job job)
    {
        var request = job.Request;
        var options = job.Options;
        while (!game.Available || nav.OccupiedByOther(0))
        {
            if (game.Available && options.QueueIfBusy != true)
                throw new TravelError("Busy", "Another Navex movement is active.");
            if (Now - job.Started > 90_000) throw new TravelError("Timeout", "Waiting for the player or Navex.");
            yield return game.Available ? "Planning" : "WaitingForTerritory";
        }
        var initialZone = game.Territory;
        if (request.Kind == Destination.Follow)
        {
            foreach (var stage in Follow(job, initialZone)) yield return stage;
            yield break;
        }
        if (request.Kind == Destination.VesperBay)
        {
            if (options.StayInZone == true) throw new TravelError("ZoneChange", "Travel outside this territory is disabled.");
            foreach (var stage in Dismount(initialZone)) yield return stage;
            var count = game.VesperTickets;
            if (count <= 0) throw new TravelError("NoTicket", "No Vesper Bay ticket in inventory.");
            // A queued item use may not report success immediately. Never send a second
            // request after the item was consumed, including travel within T140.
            bool UseTicket()
            {
                var remaining = game.VesperTickets;
                return remaining >= 0 && (remaining < count || game.UseVesperTicket());
            }
            foreach (var stage in TransferTo(job, initialZone, 140, UseTicket, "Teleporting", count))
                yield return stage;
            yield break;
        }
        var zone = request.Territory != 0 ? request.Territory : initialZone;
        if (zone != initialZone && options.StayInZone == true)
            throw new TravelError("ZoneChange", "Travel outside this territory is disabled.");
        if (request.Kind == Destination.Territory && zone == initialZone) yield break;
        if (request.Kind == Destination.Waypoints)
        {
            foreach (var stage in WaitForMesh(initialZone)) yield return stage;
            var points = request.Points!;
            var fly = request.Fly == true;
            foreach (var stage in Execute(job, Recall(job.Owner, points, fly), points, fly, initialZone)) yield return stage;
            yield break;
        }

        var ids = request.Ids;
        var near = request.Point ?? nav.Position;
        var live = ids != null && zone == initialZone ? game.Find(ids, 0, request.Actor, near) : null;
        Goal target;
        if (live is { } obj && (request.Point == null || Vector3.Distance(near, obj.Position) < 30))
            target = new(zone, obj.Position, obj.Id);
        else if (request.Kind == Destination.Flag)
        {
            foreach (var stage in WaitForMesh(zone)) yield return stage;
            target = new(zone, nav.Flag() ?? throw new TravelError("UnknownLocation", "No map flag in this zone."));
        }
        else if (request.Point != null || request.Kind == Destination.Territory)
            target = new(zone, request.Point, ids is [var id] ? id : 0);
        else target = default;

        if (target.Zone != initialZone)
        {
            while (!game.Catalog.IsCompleted)
            {
                CheckZone(initialZone);
                yield return "Planning";
            }
            var catalog = game.Catalog.GetAwaiter().GetResult();
            var candidates = target.Zone != 0 ? [target] :
                request.Kind == Destination.Mender
                    ? catalog.Menders.Select(m => new Goal(m.TerritoryId, m.Position, m.BaseId)).ToArray()
                    : ids!.SelectMany(id => catalog.Places[id])
                        .Where(p => (request.Territory == 0 || p.Zone == request.Territory) &&
                                    (request.Actor == ActorKind.Any || request.Actor == p.Kind))
                        .Select(p => new Goal(p.Zone, p.Position, p.Id)).ToArray();
            if (candidates.Length == 0)
                throw new TravelError("UnknownLocation", "No local placement for the requested object.");
            var trip = TravelPlanner.Choose(game, nav.Position, options, candidates)
                ?? throw TravelError.NoRoute("No supported connection. Check unlocks, Lifestream and travel options.");
            target = trip.Goal;
            foreach (var leg in trip.Legs)
                foreach (var stage in TransferLeg(job, leg)) yield return stage;
        }
        CheckZone(target.Zone);
        if (request.Kind == Destination.Territory) yield break;
        if (request.Kind is Destination.Interactable or Destination.Mender)
        {
            foreach (var stage in Interact(job, target)) yield return stage;
        }
        else
        {
            var tolerance = request.Kind == Destination.Area ? request.Radius : 0;
            foreach (var stage in Move(job, target.Zone, target.Position!.Value, tolerance,
                         request.IncludeHeight, request.Fly, partial: request.Partial)) yield return stage;
        }
        if (options.LandAndDismount == true)
            foreach (var stage in Dismount(target.Zone)) yield return stage;
    }

    private IEnumerable<string> TransferLeg(Job job, Leg leg)
    {
        CheckZone(leg.From);
        if (leg.Kind == Transfer.Teleport)
        {
            // Recheck the list and cost at dispatch, not just when selecting a route.
            bool Teleport()
            {
                var ticket = game.Tickets().FirstOrDefault(t => t.Id == leg.Ticket.Id &&
                    t.SubIndex == leg.Ticket.SubIndex && t.Zone == leg.To);
                if (ticket.Id == 0 || !TravelPlanner.Affordable(ticket, game.Gil, job.Options))
                    throw TravelError.NoRoute("The selected teleport is no longer affordable or available.");
                return game.Teleport(ticket);
            }
            foreach (var stage in TransferTo(job, leg.From, leg.To, Teleport, "Teleporting")) yield return stage;
        }
        else if (leg.Kind == Transfer.Aethernet)
        {
            foreach (var stage in Move(job, leg.From, leg.Origin, 3, true, false)) yield return stage;
            foreach (var stage in Dismount(leg.From)) yield return stage;
            foreach (var stage in TransferTo(job, leg.From, leg.To, () => game.Unlocked(leg.Shard) && game.Aethernet(leg.Shard),
                         "UseAethernet")) yield return stage;
        }
        else
        {
            // Enter the trigger on foot. The scene may disappear before Navex reports Arrived.
            foreach (var stage in Move(job, leg.From, leg.Origin, 0, false, false, crossing: true)) yield return stage;
            foreach (var stage in WaitForZone(leg.From, leg.To, 20_000)) yield return stage;
        }
    }

    private IEnumerable<string> TransferTo(Job job, uint from, uint to, Func<bool> send, string stage, int? tickets = null)
    {
        var start = Now;
        long retry = 0;
        while (true)
        {
            CheckZone(from);
            if (nav.OccupiedByOther(job.Plan)) throw new OperationCanceledException();
            if (Now - start > 30_000) throw new TravelError("Unavailable", $"{stage} was not accepted.");
            if (Now >= retry && !game.InCombat && !game.Casting && !game.TravelBusy)
            {
                if (send()) break;
                retry = Now + 500;
            }
            yield return stage;
        }
        // A provider acknowledging the request is not a successful transition.
        foreach (var waiting in WaitForZone(from, to, 60_000, tickets)) yield return waiting;
    }

    private IEnumerable<string> WaitForZone(uint from, uint to, int timeout, int? tickets = null)
    {
        var start = Now;
        while (true)
        {
            if (game.Available && game.Territory == to && !game.TravelBusy && !game.Casting &&
                (tickets == null || game.VesperTickets is >= 0 and var left && left < tickets &&
                    Vector3.Distance(nav.Position, new(-394.465f, 23, -351.01f)) < 15)) yield break;
            if (game.Available && game.Territory != from && game.Territory != to)
                throw new TravelError("ZoneChange", $"Unexpected territory {game.Territory} on the way to {to}.");
            if (Now - start > timeout)
                throw new TravelError("Timeout", $"Could not confirm arrival in territory {to}.");
            yield return "WaitingForTerritory";
        }
    }

    private IEnumerable<string> Dismount(uint zone)
    {
        var start = Now;
        long retry = 0;
        while (game.Mounted)
        {
            CheckZone(zone);
            if (Now - start > 8000) throw TravelError.NoRoute("Could not dismount safely.");
            if (Now >= retry && !nav.Flying && !nav.Diving)
            {
                game.Dismount();
                retry = Now + 1000;
            }
            yield return "Planning";
        }
    }

    private IEnumerable<string> WaitForMesh(uint zone)
    {
        var start = Now;
        while (true)
        {
            CheckZone(zone);
            if (game.Mesh.GroundReady) yield break;
            if (Now - start > 180_000) throw new TravelError("Timeout", $"No Navex mesh for territory {zone}.");
            yield return "WaitingForMesh";
        }
    }

    private void CheckZone(uint zone)
    {
        if (!game.Available || game.Territory != zone)
            throw new TravelError("ZoneChange", $"The player left territory {zone}.");
    }
}

using System.Numerics;
using System.Buffers.Binary;
using Lumina;
using Lumina.Data.Parsing.Layer;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace NavexBridge.Mtr;

internal readonly record struct Place(uint Id, uint Zone, Vector3 Position, ActorKind Kind);
internal readonly record struct Crystal(uint Id, uint Zone, Vector3 Position, byte Group, bool Main, uint Quest = 0);
internal readonly record struct Crossing(uint From, uint To, Vector3 Gate, Vector3 Arrival);
internal readonly record struct Discovery(byte Kind, uint Id, uint UnlockId, uint Zone, Vector3 Position, uint Quest = 0);

// This index belongs to the local game version. Never enumerate Dalamud services or
// retain game object handles on the worker that reads the asset files.
internal sealed class TravelCatalog
{
    public ILookup<uint, Place> Places { get; }
    public Crystal[] Crystals { get; }
    public Crossing[] Crossings { get; }
    public ILookup<uint, Discovery> Discoveries { get; }
    public Mender[] Menders { get; }

    internal TravelCatalog(IEnumerable<Place> places, Crystal[] crystals, Crossing[] crossings,
        IEnumerable<Discovery> discoveries, Mender[] menders)
    {
        Places = places.ToLookup(p => p.Id);
        Crystals = crystals;
        Crossings = crossings;
        Discoveries = discoveries.ToLookup(d => d.Zone);
        Menders = menders;
    }

    public static TravelCatalog Load(GameData game, CancellationToken token, Action<string> warn)
    {
        var placements = new HashSet<Place>();
        var crystals = new Dictionary<uint, Crystal>();
        var spawns = new Dictionary<(uint, uint), Vector3>();
        var exits = new List<(uint Zone, LayerItem Item)>();
        var zones = new HashSet<uint>();
        ExcelSheet<T> Sheet<T>() where T : struct, IExcelRow<T> =>
            game.GetExcelSheet<T>() ?? throw new InvalidDataException($"Missing sheet {typeof(T).Name}");
        var sheet = Sheet<Aetheryte>();
        var failures = 0;
        foreach (var territory in Sheet<TerritoryType>())
        {
            token.ThrowIfCancellationRequested();
            var bg = territory.Bg.ToString();
            var slash = bg.LastIndexOf('/');
            var zone = territory.RowId;
            if (zone == 0 || slash < 0 || territory.Name.ToString().EndsWith("_test", StringComparison.Ordinal)) continue;
            if (territory.IsInUse) zones.Add(zone);
            foreach (var plan in Plans)
            {
                var path = $"bg/{bg[..(slash + 1)]}{plan}.lgb";
                try
                {
                    if (game.GetFile(path) is not { } file) continue;
                    ReadLayers(file.Data, item =>
                    {
                        var (type, id, p, _, _, _) = item;
                        if (id == 0) return;
                        switch (type)
                        {
                            case LayerEntryType.EventNPC:
                            case LayerEntryType.EventObject:
                                placements.Add(new(id, zone, p, type == LayerEntryType.EventNPC ? ActorKind.Npc : ActorKind.Object));
                                break;
                            case LayerEntryType.Aetheryte:
                                if (sheet.TryGetRow(id, out var row) && row.Territory.RowId == zone && !row.Invisible)
                                    crystals.TryAdd(id, new(id, zone, p, row.AethernetGroup, row.IsAetheryte, row.RequiredQuest.RowId));
                                break;
                            case LayerEntryType.ExitRange when plan == "planmap" && item.Destination != zone:
                                exits.Add((zone, item));
                                break;
                            case LayerEntryType.PopRange:
                                spawns.TryAdd((zone, id), p);
                                break;
                        }
                    });
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentOutOfRangeException or OverflowException)
                {
                    if (++failures == 1) warn($"Ignoring incompatible map data: {path}: {ex.Message}");
                }
            }
        }
        if (failures > 1) warn($"Ignored {failures} incompatible map files.");
        var crossings = new List<Crossing>();
        foreach (var (zone, exit) in exits)
        {
            if (!zones.Contains(zone) || !zones.Contains(exit.Destination) ||
                !spawns.TryGetValue((exit.Destination, exit.Spawn), out var arrival) ||
                !spawns.TryGetValue((zone, exit.Return), out var back)) continue;
            // Zone lines are tall trigger boxes. The return spawn supplies the floor height.
            crossings.Add(new(zone, exit.Destination, exit.Position with { Y = back.Y }, arrival));
        }

        var discovery = crystals.Values.Select(c =>
            new Discovery(c.Main ? (byte)0 : (byte)1, c.Id, c.Id, c.Zone, c.Position, c.Quest)).ToList();
        var currents = new HashSet<(uint, uint)>();
        foreach (var group in Sheet<AetherCurrentCompFlgSet>())
            foreach (var reference in group.AetherCurrents)
                if (reference.RowId != 0 && reference.ValueNullable is { } current && current.Quest.RowId == 0)
                    currents.Add((group.Territory.RowId, reference.RowId));

        var objects = Sheet<EObj>();
        foreach (var level in Sheet<Level>())
        {
            if (level.Type != (byte)LayerEntryType.EventObject || !objects.TryGetRow(level.Object.RowId, out var obj) ||
                !currents.Contains((level.Territory.RowId, obj.Data.RowId))) continue;
            discovery.Add(new(2, obj.RowId, obj.Data.RowId, level.Territory.RowId, new(level.X, level.Y, level.Z)));
        }

        var people = Sheet<ENpcBase>();
        var names = Sheet<ENpcResident>();
        var menders = new List<Mender>();
        foreach (var group in placements.Where(p => p.Kind == ActorKind.Npc && zones.Contains(p.Zone)).GroupBy(p => p.Id))
        {
            token.ThrowIfCancellationRequested();
            if (!people.TryGetRow(group.Key, out var npc)) continue;
            foreach (var entry in npc.ENpcData)
            {
                if (entry.RowId == 0) continue;
                if (entry.RowId == 720915 && names.TryGetRow(group.Key, out var resident))
                    foreach (var spot in group) menders.Add((spot.Id, resident.Singular.ToString(), spot.Zone, spot.Position));
                if (entry.Is<ChocoboTaxiStand>() && entry.GetValueOrDefault<ChocoboTaxiStand>() is { RowId: > 0 } stand)
                    foreach (var spot in group) discovery.Add(new(3, spot.Id, stand.RowId, spot.Zone, spot.Position));
            }
        }
        return new(placements, [.. crystals.Values], [.. crossings.Distinct()], discovery.Distinct(), [.. menders.Distinct()]);
    }

    private static readonly string[] Plans = ["planmap", "planevent", "planner", "planlive"];
    internal readonly record struct LayerItem(LayerEntryType Type, uint Id, Vector3 Position,
        uint Destination = 0, uint Spawn = 0, uint Return = 0);

    // Read only the fixed fields we need. Some client planners have a padded LGP1
    // header at 0x20. Treating those as compact LGB files can allocate enormous arrays.
    internal static void ReadLayers(ReadOnlySpan<byte> data, Action<LayerItem> accept)
    {
        if (data.Length < 36 || !data.StartsWith("LGB1"u8)) throw new InvalidDataException("Missing LGB1 header.");
        var offset = data[12..].StartsWith("LGP1"u8) ? 20 :
            data[32..].StartsWith("LGP1"u8) ? 48 : throw new InvalidDataException("Missing LGP1 chunk.");
        // In the padded layout table entries can refer backwards into the file.
        var layers = Table(data, offset, out var count);
        for (var i = 0; i < count; i++)
        {
            var layer = checked(layers + Int(data, layers + i * 4));
            var objects = Table(data, layer, out var length);
            for (var j = 0; j < length; j++)
            {
                var record = data[checked(objects + Int(data, objects + j * 4))..];
                var type = (LayerEntryType)Int(record, 0);
                if (type is not (LayerEntryType.EventNPC or LayerEntryType.EventObject or LayerEntryType.Aetheryte
                    or LayerEntryType.PopRange or LayerEntryType.ExitRange)) continue;
                var p = new Vector3(Float(record, 12), Float(record, 16), Float(record, 20));
                if (!float.IsFinite(p.LengthSquared())) continue;
                if (type == LayerEntryType.ExitRange)
                {
                    if ((ExitType)Int(record, 60) == ExitType.ZoneLine)
                        accept(new(type, (uint)Int(record, 4), p, BinaryPrimitives.ReadUInt16LittleEndian(record[66..]),
                            (uint)Int(record, 72), (uint)Int(record, 76)));
                }
                else accept(new(type, (uint)Int(record, type == LayerEntryType.PopRange ? 4 : 48), p));
            }
        }
    }

    private static int Table(ReadOnlySpan<byte> source, int offset, out int count)
    {
        var table = checked(offset + Int(source, checked(offset + 8)));
        count = Int(source, checked(offset + 12));
        if ((uint)table > source.Length || (uint)count > (source.Length - table) / 4)
            throw new InvalidDataException("Truncated offset table.");
        return table;
    }

    private static int Int(ReadOnlySpan<byte> source, int at) => BinaryPrimitives.ReadInt32LittleEndian(source[at..]);
    private static float Float(ReadOnlySpan<byte> source, int at) => BinaryPrimitives.ReadSingleLittleEndian(source[at..]);
}

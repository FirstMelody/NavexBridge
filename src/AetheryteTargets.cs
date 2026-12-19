using System.Numerics;
using Dalamud.Plugin.Services;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Layer;
using Lumina.Excel.Sheets;

namespace NavexBridge;

internal sealed class AetheryteTargets(Func<uint> currentTerritory, Func<uint, Vector3[]> load)
{
    private uint territory;
    private Func<Vector3, bool>? matches;

    public AetheryteTargets(IClientState client, IDataManager data, IPluginLog log)
        : this(() => client.TerritoryType, id => Load(id, data, log)) { }

    // Capture the territory on the framework thread. Read the static layout only for
    // partial paths that would otherwise be rejected, even if the player is far away.
    public Func<Vector3, bool> ForCurrentTerritory()
    {
        var id = currentTerritory();
        if (matches != null && territory == id) return matches;
        territory = id;
        var positions = new Lazy<Vector3[]>(() => load(id));
        return matches = target => positions.Value.Any(p => Vector3.DistanceSquared(p, target) <= 0.1f * 0.1f);
    }

    private static Vector3[] Load(uint id, IDataManager data, IPluginLog log)
    {
        try
        {
            if (id == 0 || data.GetExcelSheet<TerritoryType>().GetRowOrDefault(id) is not { } zone) return [];
            var bg = zone.Bg.ToString();
            var slash = bg.LastIndexOf('/');
            if (slash < 0 || data.GetFile<LgbFile>($"bg/{bg[..slash]}/planmap.lgb") is not { } map) return [];

            var sheet = data.GetExcelSheet<Aetheryte>();
            List<Vector3> result = [];
            foreach (var layer in map.Layers)
            foreach (var instance in layer.InstanceObjects)
            {
                if (instance.Object is not LayerCommon.AetheryteInstanceObject crystal ||
                    sheet.GetRowOrDefault(crystal.ParentData.BaseId) is not { IsAetheryte: true, Invisible: false } row ||
                    row.Territory.RowId != id) continue;
                var p = instance.Transform.Translation;
                result.Add(new(p.X, p.Y, p.Z));
            }
            return [.. result];
        }
        catch (Exception ex)
        {
            log.Debug(ex, $"Could not read aetherytes for territory {id}, keeping the default path limits");
            return [];
        }
    }
}

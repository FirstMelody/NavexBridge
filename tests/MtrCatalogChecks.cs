extern alias mtr;
using System.Numerics;
using System.Reflection;
using Dalamud.Plugin.Services;
using Lumina;
using M = mtr::NavexBridge.Mtr;

internal static partial class MtrChecks
{
    public static void CheckGameFiles(Action<bool, string> check, string directory)
    {
        using var data = new GameData(Path.GetFullPath(directory), new LuminaOptions
        {
            DefaultExcelLanguage = Lumina.Data.Language.ChineseSimplified,
            CacheFileResources = true,
            PanicOnSheetChecksumMismatch = false
        });
        var warnings = new List<string>();
        var catalog = M.TravelCatalog.Load(data, default, warnings.Add);
        foreach (var warning in warnings) Console.WriteLine(warning);
        check(warnings.Count == 0 && catalog.Places.Count > 1000 &&
            catalog.Places.SelectMany(x => x).All(p => p.Id != 0 && float.IsFinite(p.Position.LengthSquared())),
            $"local SqPack assets, {catalog.Places.Count} IDs, {catalog.Places.Sum(g => g.Count())} placements");
        check(catalog.Crystals.Any(c => c.Main && c.Id == 8 && c.Zone == 129) &&
            catalog.Crossings.Any(c => c.From == 128 && c.To == 129) &&
            catalog.Crossings.Any(c => c.From == 129 && c.To == 128),
            $"local crystal and exit data, {catalog.Crystals.Length} crystals, {catalog.Crossings.Length} exits");
        check(catalog.Menders.Length > 0 && new byte[] { 0, 1, 2, 3 }.All(kind =>
            catalog.Discoveries.SelectMany(x => x).Any(d => d.Kind == kind && d.Id != 0 && d.UnlockId != 0)),
            "menders, aetherytes, shards, field currents and chocobo porters");
        var game = new MtrFixture.World { Territory = 128, CanTeleport = false, CanUseAethernet = false, Catalog = Task.FromResult(catalog) };
        check(M.TravelPlanner.Choose(game, Vector3.Zero, new(), [new(134, null)]) is { Legs.Length: 2 } trip &&
            trip.Legs[0].To == 129 && trip.Legs[1].To == 134, "local Limsa upper decks to middle La Noscea via lower decks");

        var fixture = new MtrFixture();
        using (var plugin = new M.Plugin(fixture.Pi, fixture.Framework, Proxy.Make<IPluginLog>((_, _) => null),
            Proxy.Make<IChatGui>((_, _) => null), fixture.Commands, Proxy.Make<IClientState>((_, _) => null),
            Proxy.Make<IObjectTable>((_, _) => null), Proxy.Make<ICondition>((_, _) => null),
            Proxy.Make<IAetheryteList>((_, _) => null), Proxy.Make<IDataManager>((m, _) => m.Name == "get_GameData" ? data : null)))
        {
            var world = (M.IGame)typeof(M.Plugin).GetField("game", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(plugin)!;
            var index = world.Catalog.WaitAsync(TimeSpan.FromSeconds(90)).GetAwaiter().GetResult();
            check(fixture.MtrCount > 0 && fixture.MtrCount == fixture.Count &&
                index.Places.Count == catalog.Places.Count, "standalone MTR plugin constructor and background map index");
        }
        check(fixture.Count == 0, "standalone MTR plugin unload releases every channel");
    }
}

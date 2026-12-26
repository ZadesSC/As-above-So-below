using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using AsAboveSoBelow;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Rwtf;
using Verse;
using Verse.AI.Group;

// RWTF 1.7, native-frames-v1, foundation-0, --rendered --ticks 2000.
// Drive the real caravan command. Use reflection for warning discovery and
// dialog interaction. No test patch replaces settlement or generation.
public sealed class CaravanFloors : CaravanFloorCase
{
    public override string Id => "floors.caravan";
    protected override int Basements => 2;
}

public sealed class CaravanSurface : CaravanFloorCase
{
    public override string Id => "floors.caravan.surface";
    protected override int Basements => 0;
}

// On the settings page, raise the seven-floor limit and restore it, then change this game's default
// floors from 1 above and 1 below to 2 above and 0 below. With the prompt off, settle without a
// prompt and keep those defaults after a reload.
public sealed class CaravanDefault : CaravanFloorCase
{
    public override string Id => "floors.caravan.default";
    protected override int Basements => 0;
    protected override int Above => 2;
    protected override bool ExpectWarning => false;
    protected override bool Ask => false;
}

// Allow more than seven floors in the dialog, for this map only. Assert checks that the setting stays off.
public sealed class CaravanTall : CaravanFloorCase
{
    public override string Id => "floors.caravan.tall";
    protected override int Basements => 0;
    protected override int Above => 7;
    protected override bool ExpectWarning => false;
    protected override bool ClickPastLimit => true;
}

// Two floors above and none below puts the middle of the whole map on an upper floor.
public class CaravanMountain : CaravanFloorCase
{
    public override string Id => "floors.caravan.mountain";
    protected override int Basements => int.Parse(Param("below", "0"));
    protected override int Above => int.Parse(Param("above", "2"));
    protected override bool ExpectWarning => false;
    protected override Hilliness? Hills => Hilliness.Mountainous;
}

// Load Vanilla Expanded Framework as well. Its spawner runs after generation; give it enough
// wrecks to show where they may go. Parameter "wrecks" sets how many.
public sealed class CaravanWrecks : CaravanMountain
{
    public override string Id => "floors.caravan.wrecks";
    public override string[] RequiredPackages => new[] { "OskarPotocki.VanillaFactionsExpanded.Core" };
    private static readonly Stopwatch Spawning = new Stopwatch();
    private static ThingDef wreck;

    public override void Setup(Context c)
    {
        base.Setup(c);
        wreck = c.Def<ThingDef>("AncientRustedCarFrame");
        Type type = AccessTools.TypeByName("VEF.Maps.ObjectSpawnsDef");
        var def = (Def)Activator.CreateInstance(type);
        def.defName = "Test272Wrecks";
        AccessTools.Field(type, "thingDef").SetValue(def, wreck);
        int count = int.Parse(Param("wrecks", "150"));
        AccessTools.Field(type, "numberToSpawn").SetValue(def, new IntRange(count, count));
        AccessTools.Method(typeof(DefDatabase<>).MakeGenericType(type), "Add", new[] { type }).Invoke(null, new object[] { def });
        var spawner = AccessTools.TypeByName("VEF.Maps.VanillaExpandedFramework_MapGenerator_GenerateMap_Patch");
        new Harmony("test.272").Patch(AccessTools.Method(spawner, "DoMapSpawns"),
            prefix: new HarmonyMethod(typeof(CaravanWrecks), nameof(Begin)), postfix: new HarmonyMethod(typeof(CaravanWrecks), nameof(End)));
    }

    private static void Begin() => Spawning.Restart();
    private static void End() => Spawning.Stop();

    protected override void CheckColony(Context c, string stage)
    {
        base.CheckColony(c, stage);
        var map = Find.Maps.Single(m => m.Tile == destination);
        var bands = ABBands.CompOf(map);
        // The surface keeps vanilla's own ancient junk, so upper floors and basements tell the story.
        var where = map.listerThings.ThingsOfDef(wreck).GroupBy(t => bands.BandOf(t.Position) - bands.surfaceBand)
            .OrderBy(g => g.Key).ToDictionary(g => g.Key, g => g.Count());
        var bad = map.listerThings.ThingsOfDef(wreck).SelectMany(t => t.OccupiedRect().Cells).Where(x =>
            bands.InGutter(x) || bands.BandOf(x) < bands.surfaceBand || ABBands.SeesThrough(map.terrainGrid.TerrainAt(x))
            || ABBands.IsRooftop(map.terrainGrid.TerrainAt(x))).ToList();
        var ground = Enumerable.Range(0, bands.bandCount).ToDictionary(b => b - bands.surfaceBand, b => bands.RectOfBand(b).Cells
            .Count(x => ABBands.IsSolid(bands, map.terrainGrid, x) && !ABBands.IsRooftop(map.terrainGrid.TerrainAt(x)) && x.GetFirstBuilding(map) == null));
        c.Event("wrecks", new { stage, perFloor = string.Join(", ", where.Select(p => p.Key + ":" + p.Value)),
            openGround = string.Join(", ", ground.Select(p => p.Key + ":" + p.Value)), spawnMs = Spawning.Elapsed.TotalMilliseconds });
        c.Check("every wreck stands on real ground " + stage, where.Values.Sum() > 0 && bad.Count == 0,
            new { total = where.Values.Sum(), bad = bad.Count, first = string.Join(" ", bad.Take(5)) });
        if (where.Values.Sum() >= 50) c.Check("mountaintops get wrecks too " + stage, where.Any(p => p.Key > 0),
            new { perFloor = string.Join(", ", where.Select(p => p.Key + ":" + p.Value)) });
    }
}

public abstract class CaravanFloorCase : Rwtf.Scenario
{
    protected abstract int Basements { get; }
    protected virtual int Above => 0;
    protected virtual bool ExpectWarning => Basements == 0;
    protected virtual Hilliness? Hills => null;
    protected virtual bool Ask => true;
    // Tick the checkbox and press "+" for the last floor above, instead of setting the fields.
    protected virtual bool ClickPastLimit => false;
    private static readonly Harmony buttons = new Harmony("test.caravan.buttons");
    private static string press, tick;
    private static int skip;

    private static void Press(string label, bool active, ref bool __result)
    {
        if (UnityEngine.Event.current.type != UnityEngine.EventType.Repaint || !active || label != press || skip-- > 0) return;
        press = null;
        __result = true;
    }

    private static void Tick(string label, ref bool checkOn)
    {
        if (UnityEngine.Event.current.type != UnityEngine.EventType.Repaint || label != tick) return;
        tick = null;
        checkOn = !checkOn;
    }

    private static (int above, int below) GameFloors
    {
        get => Traverse.Create(Current.Game.GetComponent<ABGameComp>()).Property<(int above, int below)>("Floors").Value;
        set => Traverse.Create(Current.Game.GetComponent<ABGameComp>()).Property<(int above, int below)>("Floors").Value = value;
    }

    private (int above, int below) NewMapFloors => ((int above, int below))AccessTools
        .Method("AsAboveSoBelow.ABFloorPlan:CountsFor").Invoke(null, new object[] { destination });
    protected string Param(string name, string fallback) => context?.Parameter(name, fallback) ?? fallback;
    private Context context;
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string ProgressionMode => "native-frames-v1";
    public override FixtureProvider Fixture => new HomeFixture();

    private Caravan party;
    protected PlanetTile destination;
    private Map home;
    private int travelerId;
    private int frame;
    private Window dialog;

    private static void Configure(Context c) => c.ConfigureEnvironment(new EnvironmentPolicy
    {
        Weather = "Clear", OutdoorC = 21, Storyteller = false, RandomDiseases = false,
        RandomMentalStates = false, SuppressWildlife = true
    });

    private sealed class HomeFixture : FixtureProvider
    {
        public override FixtureContract Contract => new()
        {
            Id = "foundation-0", Intent = "generated desert functional fixture", HorizonTicks = 10000,
            Capabilities = new[] { "generated-map", "named-subjects", "environment", "save-reload" },
            Interventions = new[] { "storyteller-disabled", "random-diseases-disabled", "random-mental-states-disabled",
                "fixed-weather-temperature", "setup-pawn-world-retirement", "ambient-wildlife-disabled" },
            Invariants = new Dictionary<string, double> { { "population", 0 }, { "mapSize", 100 }, { "outdoorC", 21 } }
        };

        public override void Setup(Context c)
        {
            ABMod.Settings.upperLevels = ABMod.Settings.lowerLevels = 0;
            new MapRecipe { Seed = 43210, Size = 100, Biome = "Desert", Weather = "Clear", Temperature = 21 }.Generate(c);
            Configure(c);
            foreach (var pawn in c.Map.mapPawns.AllPawnsSpawned.ToList())
            {
                pawn.GetLord()?.Notify_PawnLost(pawn, PawnLostCondition.ExitedMap);
                pawn.ownership?.UnclaimAll();
                pawn.jobs?.StopAll();
                pawn.DeSpawn();
                Find.WorldPawns.PassToWorld(pawn, PawnDiscardDecideMode.KeepForever);
            }
        }

        public override void Validate(Context c, string stage)
        {
            bool pass = c.Map.Size.x == 100 && c.Map.Size.z == 100 && c.Map.Biome.defName == "Desert"
                && !c.Map.GetComponent<ABBandMap>().Banded && c.Map.mapPawns.AllPawnsSpawned.Count == 0
                && Math.Abs(c.Map.mapTemperature.OutdoorTemp - 21) < .01;
            c.Check("original surface colony unchanged " + stage, pass);
            c.Event("fixture-validation", new { stage, supported = true, passed = pass, invariants = Contract.Invariants });
        }
    }

    public override void Setup(Context c)
    {
        context = c;
        home = c.Map;
        Find.World.info.initialMapSize = new IntVec3(150, 1, 150);
        Prefs.MaxNumberOfPlayerSettlements = 5;
        ABMod.Settings.upperLevels = ABMod.Settings.lowerLevels = 1;
        ABMod.Settings.allowMoreFloors = false;
        c.Check("new settings ask for floors", ABMod.Settings.askFloors);
        if (!Ask)
        {
            // Older settings files do not hold this choice, and turning it off must last.
            bool asks = Reread().askFloors;
            c.Check("a settings file without the choice asks for floors", asks && !SettingsFile().Contains("askFloors"));
            ABMod.Settings.askFloors = false;
            c.Check("turning the prompt off is saved", !Reread().askFloors);
        }
        var warnings = AccessTools.Method(typeof(SettlementProximityGoodwillUtility), "GetConfirmationDescriptions");
        destination = Enumerable.Range(100, Find.WorldGrid.TilesCount - 100).Select(i => (PlanetTile)i)
            .First(t => t.Tile.PrimaryBiome.defName == "TemperateForest" && TileFinder.IsValidTileForNewSettlement(t)
                && !Find.WorldObjects.AnyWorldObjectAt(t) && (Hills == null || t.Tile.hilliness == Hills)
                && ((IEnumerable<TaggedString>)warnings.Invoke(null, new object[] { t, null })).Any() == ExpectWarning);
        var pawn = PawnGenerator.GeneratePawn(PawnKindDefOf.Colonist, Faction.OfPlayer);
        travelerId = pawn.thingIDNumber;
        party = CaravanMaker.MakeCaravan(new[] { pawn }, Faction.OfPlayer, destination, true);
        c.Check("caravan ready", party.Spawned && party.IsPlayerControlled);
    }

    private static ABSettings Reread()
    {
        ABMod.Settings.Write();
        Mod mod = ABMod.Settings.Mod;
        return LoadedModManager.ReadModSettings<ABSettings>(mod.Content.FolderName, mod.GetType().Name);
    }

    private static string SettingsFile()
    {
        Mod mod = ABMod.Settings.Mod;
        return File.ReadAllText((string)AccessTools.Method(typeof(LoadedModManager), "GetSettingsFilename")
            .Invoke(null, new object[] { mod.Content.FolderName, mod.GetType().Name }));
    }

    private void Open(Context c, int below)
    {
        var command = party.GetGizmos().OfType<Command_Settle>().Single();
        c.Check("vanilla Settle enabled", !command.Disabled);
        command.ProcessInput(null);
        if (ExpectWarning)
        {
            var warning = Find.WindowStack.Windows.OfType<Dialog_MessageBox>().Single();
            c.Check("vanilla warning precedes selector", !Find.WindowStack.Windows.Any(IsSelector));
            warning.buttonAAction();
            warning.Close();
        }
        dialog = Find.WindowStack.Windows.Single(IsSelector);
        var state = Traverse.Create(dialog);
        c.Check("fresh default counts", state.Field<int>("above").Value == 1 && state.Field<int>("below").Value == 1);
        if (!ClickPastLimit && (Above > 1 || below > 1)) state.Field<bool>("allowMore").Value = true;
        state.Field<int>("above").Value = ClickPastLimit ? Above - 1 : Above;
        state.Field<int>("below").Value = below;
    }

    private static void PatchControls()
    {
        buttons.Patch(AccessTools.Method(typeof(Widgets), "ButtonText", new[] { typeof(UnityEngine.Rect), typeof(string),
            typeof(bool), typeof(bool), typeof(bool), typeof(UnityEngine.TextAnchor?) }),
            postfix: new HarmonyMethod(typeof(CaravanFloorCase), nameof(Press)));
        buttons.Patch(AccessTools.Method(typeof(Widgets), nameof(Widgets.CheckboxLabeled)),
            prefix: new HarmonyMethod(typeof(CaravanFloorCase), nameof(Tick)));
    }

    private void OpenSettings()
    {
        PatchControls();
        ShowTab("Floors");
        Prefs.UIScale = 1f;
        Find.WindowStack.Add(dialog = new Dialog_ModSettings(LoadedModManager.GetMod<ABMod>()));
    }

    private static void ShowTab(string name)
    {
        var tab = AccessTools.Field(typeof(ABSettings), "tab");
        tab.SetValue(ABMod.Settings, Enum.Parse(tab.FieldType, name));
    }

    private static void Capture(Context c, string name) =>
        UnityEngine.ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(c.Output, name + ".png"));

    // The settings page is open from frame 10 to 65. The first "−" on it is for the floors above.
    private void UseDefaults(Context c)
    {
        switch (frame)
        {
            case 10: OpenSettings(); break;
            case 14: c.Check("starts from the settings", GameFloors == (1, 1)); break;
            case 15: tick = "AB_FloorsAllowMore".Translate(7); break;
            case 18: GameFloors = (6, 0); break;
            case 20: press = "+"; skip = 0; break;
            case 24:
                c.Check("more than seven floors", ABMod.Settings.allowMoreFloors && GameFloors == (7, 0) && NewMapFloors == (7, 0),
                    new { ABMod.Settings.allowMoreFloors, GameFloors.above, map = NewMapFloors.above });
                Capture(c, "more-floors");
                break;
            case 28: tick = "AB_FloorsAllowMore".Translate(7); break;
            case 32:
                c.Check("back to seven floors", !ABMod.Settings.allowMoreFloors && NewMapFloors == (6, 0),
                    new { ABMod.Settings.allowMoreFloors, map = NewMapFloors.above });
                GameFloors = (1, 1);
                ShowTab("Diagnostics");
                break;
            case 36: Capture(c, "diagnostics"); break;
            case 42: ShowTab("Floors"); break;
            case 47: press = "+"; skip = 0; break;
            case 52: press = "−"; skip = 1; break;
            case 58: Capture(c, "settings"); break;
            case 65:
                dialog.Close();
                buttons.UnpatchAll(buttons.Id);
                c.Check("settings page changes this game only", GameFloors == (2, 0) && ABMod.Settings.upperLevels == 1
                    && ABMod.Settings.lowerLevels == 1, new { GameFloors.above, GameFloors.below });
                break;
            case 75:
                var command = party.GetGizmos().OfType<Command_Settle>().Single();
                c.ReleaseForNativeTransition();
                command.ProcessInput(null);
                c.Check("no selector", !Find.WindowStack.Windows.Any(IsSelector));
                frame = 200;
                break;
        }
    }

    private static bool IsSelector(Window w) => w.GetType().Name == "Dialog_ABSettlementFloors";

    public override bool AdvanceNative(Context c)
    {
        if (!Ask) UseDefaults(c);
        switch (frame++)
        {
            case 0:
                CameraJumper.TryJumpAndSelect(party);
                break;
            case 40:
                Find.WorldSelector.ClearSelection();
                Find.WorldSelector.Select(party, false);
                break;
            case 75:
                Open(c, below: 1);
                break;
            case 110:
                dialog.Close();
                c.Check("cancel leaves caravan and empty tile", party.Spawned && !Find.WorldObjects.AnyMapParentAt(destination));
                break;
            case 145:
                Open(c, Basements);
                break;
            case 150:
                if (!ClickPastLimit) break;
                PatchControls();
                tick = "AB_FloorsAllowMore".Translate(7);
                break;
            case 160:
                if (ClickPastLimit) (press, skip) = ("+", 0);
                break;
            case 170:
                if (!ClickPastLimit) break;
                buttons.UnpatchAll(buttons.Id);
                c.Check("checkbox and + go past seven floors", Traverse.Create(dialog).Field<int>("above").Value == Above && !ABMod.Settings.allowMoreFloors);
                break;
            case 175:
                UnityEngine.ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(c.Output, "selector.png"));
                break;
            case 195:
                c.ReleaseForNativeTransition();
                Traverse.Create(dialog).Method("Confirm").GetValue();
                break;
            case 240:
                CheckColony(c, "generated");
                break;
            case 272:
                Current.Game.CurrentMap = home;
                c.AcquireNativeMap();
                Configure(c);
                break;
        }
        return frame > 292;
    }

    protected virtual void CheckColony(Context c, string stage)
    {
        var map = Find.Maps.Single(m => m.Tile == destination);
        var bands = map.GetComponent<ABBandMap>();
        c.Check("second colony and traveler on surface " + stage, map.IsPlayerHome
            && bands.bandCount == 1 + Basements + Above && bands.surfaceBand == Basements
            && map.mapPawns.FreeColonists.Any(p => p.thingIDNumber == travelerId && bands.BandOf(p.Position) == Basements),
            new { bands.bandCount, bands.surfaceBand, travelerId,
                at = string.Join(" ", map.mapPawns.FreeColonists.Select(p => p.Position + " floor " + (bands.BandOf(p.Position) - bands.surfaceBand))) });
    }

    public override void Assert(Context c)
    {
        c.Check("global defaults unchanged",
            ABMod.Settings.upperLevels == 1 && ABMod.Settings.lowerLevels == 1 && !ABMod.Settings.allowMoreFloors);
    }

    public override void AfterReload(Context c)
    {
        CheckColony(c, "reloaded");
        if (Ask) return;
        // As if another colony had been started with other floors.
        ABMod.Settings.upperLevels = ABMod.Settings.lowerLevels = 3;
        c.Check("saved default floors", GameFloors == (2, 0), new { GameFloors.above, GameFloors.below });
        ABMod.Settings.upperLevels = ABMod.Settings.lowerLevels = 1;
    }
}

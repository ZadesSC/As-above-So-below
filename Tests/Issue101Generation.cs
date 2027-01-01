using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using AsAboveSoBelow;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Rwtf;
using UnityEngine;
using Verse;
using Verse.AI.Group;

// Issue #101: natural generation on the extra floors. Standalone rwtf adapter (Harmony + this mod).
// Host config: fixtureMode "scenario", initialWorldRecipe "finite-no-pawn-v2" (world seed rwtf-finite-no-pawn-v2, Core
// only), fixtureContract mirroring Issue101Fixture.Contract.
//
//   aasb.shared-geysers  Generates one real stacked colony on an unmodified world tile and checks that the colony rolls
//                        one steam geyser count: the ground keeps half (rounded up), the extra floors share the rest,
//                        nothing is placed past the count, spacing and floor footprints hold, basement roofs stay
//                        supported, and positions survive a save and reload. Also checks the count is unchanged on an
//                        ordinary map and the split arithmetic.
//
//   aasb.native-basements Basements without a cavern biome run vanilla's underground cave worker once per floor: one
//                        connected, supported, thick-roofed cave of at least vanilla's 2,000 cells, with vanilla cave
//                        gravel and the inherited underground plant density. basement "None" keeps solid rock.
//                        BasementGeneration.cs checks the ore, the floor bounds and the restored generator state.
//
// Parameters: biome, hilliness, tile (world tile index in the pinned world; "any" takes the first free tile of any world
// that fits, "border" the first that Geological Landforms gives a bordering biome), seed (map seed string), width (default 126),
// upper and lower (floor counts, default 1 each), start (1 makes it the starting tile, which has vanilla's full ore count).
// setting=Random saves that choice instead of the one in basement, which is then the expected result: tile "any" takes a
// tile where the setting gives it.
// road=NS|EW lays a road (roadDef, default AncientAsphaltRoad) over the tile to the two neighbours nearest those directions; hives=1 allows cave hives.
// cold=1 makes tile "any" take one that is below freezing up to the start date; pollution sets the tile's pollution.
// Controls (one per case):
//   block=extra|below     refuse geyser cells on the extra floors / basements (carry and ground retry).
//   block=groundfail      refuse ground cells after the first ground geyser in the original pass (vanilla stops early).
//   block=groundthrow     throw from ScatterAt after the first ground geyser in the original pass.
//   block=floorthrow      throw from ScatterAt on the first floor attempt.
//   countPatch=double     a last-priority postfix doubles CalculateFinalCount; it must run once, on the ground.
//   countPatch=negative   a postfix returns -3; the budget and report stay non-negative.
//   controls=1            add a vanilla geyser step near the map centre and a foreign subclass step (count 0) to the map
//                         generator; neither may get a budget or a floor replay.
// Pinned cases used for #101: TemperateForest Mountainous tile 13 seed 71001 width 126; TemperateForest Flat tile 4
// seed 71004 width 200; BorealForest LargeHills tile 12 seed 71003 width 180; TemperateForest Flat tile 4 seed 71006
// width 250; TemperateForest Mountainous tile 13 seed 71001 width 126 lower 3 upper 2.
public class Issue101Fixture : FixtureProvider
{
    public override FixtureContract Contract => new FixtureContract
    {
        Id = "aasb-issue101-generation",
        Version = "1",
        Intent = "Generate a natural stacked colony on an unmodified world tile in the pinned world",
        HorizonTicks = 30000,
        Capabilities = new[] { "generated-map", "environment", "save-reload" },
        Interventions = new[]
        {
            "placeholder-map-removed", "real-banded-generation", "natural-world-tile-unmodified", "map-seed-string",
            "start-time-noon", "storyteller-disabled", "random-diseases-disabled", "random-mental-states-disabled",
            "clear-weather", "ambient-wildlife-disabled", "setup-pawn-world-retirement",
        },
        Invariants = new Dictionary<string, double> { { "minimumBands", 2 } },
    };

    // Test-only control: "extra" refuses geyser cells off the ground, "below" refuses them on basements. It forces
    // the carry to another floor and the retry on the ground, which natural seeds rarely reach.
    internal static string block = "";
    internal static string countPatch = "";
    internal static int countCalls;
    internal static int countBefore = -1, countAfter = -1;
    internal static readonly Dictionary<string, int> controlRuns = new Dictionary<string, int>();
    internal static readonly Dictionary<string, int> controlDressingRuns = new Dictionary<string, int>();
    internal static bool floorThrown;
    /// <summary>Before generation: the game writes the map's own share back in play.</summary>
    internal static float tilePollution;

    internal static bool Dressing() =>
        (bool)AccessTools.Field(AccessTools.TypeByName("AsAboveSoBelow.ABBandDressing"), "Active").GetValue(null);

    internal static GenStep_ScatterGeysers VanillaStep() =>
        (GenStep_ScatterGeysers)DefDatabase<GenStepDef>.GetNamed("SteamGeysers").genStep;

    // The original pass places only ground geysers (band data is not ready yet), so any geyser outside floor
    // decoration is a ground geyser.
    private static bool OriginalPassPlacedOne(Map map) =>
        !Dressing() && map.listerThings.ThingsOfDef(ThingDefOf.SteamGeyser).Count >= 1;

    // Records every count call on the vanilla step (first), then applies the count patch under test (last).
    private static void RecordCount(GenStep_Scatterer __instance, int __result)
    {
        if (ReferenceEquals(__instance, VanillaStep()))
        {
            countCalls++;
            countBefore = __result;
        }
    }

    private static void PatchCount(GenStep_Scatterer __instance, ref int __result)
    {
        if (!ReferenceEquals(__instance, VanillaStep()))
            return;
        if (countPatch == "double")
            __result *= 2;
        else if (countPatch == "negative")
            __result = -3;
        countAfter = __result;
    }

    private static void ThrowAtGeyser(GenStep_ScatterThings __instance, IntVec3 loc, Map map)
    {
        if (!ReferenceEquals(__instance, VanillaStep()))
            return;
        if (block == "groundthrow" && OriginalPassPlacedOne(map))
            throw new InvalidOperationException("test: ground scatter throws");
        var bands = ABBands.CompOf(map);
        if (bands == null || !bands.Banded)
            return;
        if (block == "floorthrow" && Dressing() && !floorThrown && bands.BandOf(loc) != bands.surfaceBand)
        {
            floorThrown = true;
            throw new InvalidOperationException("test: floor scatter throws");
        }
    }

    // Keeps the injected ground throw out of the game log (MapGenerator would log it as an error). The mod's own
    // finalizer still runs on the throwing call.
    internal static int swallowed;
    private static Exception SwallowTestThrow(Exception __exception)
    {
        if (__exception is InvalidOperationException e && e.Message.StartsWith("test:"))
        {
            swallowed++;
            return null;
        }
        return __exception;
    }

    private static void RecordControlRun(GenStep_ScatterThings __instance)
    {
        string name = __instance.def?.defName;
        if (name == null || !name.StartsWith("AB101"))
            return;
        var d = Dressing() ? controlDressingRuns : controlRuns;
        d.TryGetValue(name, out int n);
        d[name] = n + 1;
    }

    private static bool BlockGeyserCell(GenStep_ScatterThings __instance, IntVec3 loc, Map map, ref bool __result)
    {
        if (!(__instance is GenStep_ScatterGeysers))
            return true;
        if (block == "groundfail" && ReferenceEquals(__instance, VanillaStep()) && OriginalPassPlacedOne(map))
        {
            __result = false;
            return false;
        }
        var bands = ABBands.CompOf(map);
        if (bands == null || !bands.Banded)
            return true;
        int band = bands.BandOf(loc);
        if ((block == "extra" && band != bands.surfaceBand) || (block == "below" && band < bands.surfaceBand))
        {
            __result = false;
            return false;
        }
        return true;
    }

    // Open cells of the cave grid each time vanilla's underground cave worker has run on a basement.
    internal static readonly List<int> nativeDigs = new List<int>();

    private static void AfterDig(Map map) => nativeDigs.Add(map.AllCells.Count(x => MapGenerator.Caves[x] > 0f));

    private static GenStepDef ControlStep(string name, GenStep_ScatterGeysers step)
    {
        var def = new GenStepDef { defName = name, order = 9000f, genStep = step };
        step.def = def;
        step.thingDef = ThingDefOf.SteamGeyser;
        step.count = 0;
        return def;
    }

    private static object GLInfo(int tile) => AccessTools.Method(AccessTools.TypeByName("GeologicalLandforms.WorldTileInfo"), "Get",
        new[] { typeof(int), typeof(bool) }).Invoke(null, new object[] { tile, true });

    private static ICollection GLTile(int tile, string property)
    {
        object info = GLInfo(tile);
        return (ICollection)AccessTools.Property(info.GetType(), property).GetValue(info);
    }

    // What Geological Landforms' own landform picker does.
    private static void SetLandform(int tile, string landform)
    {
        var world = Find.World.components.First(x => x.GetType().FullName == "GeologicalLandforms.LandformData");
        var data = AccessTools.TypeByName("GeologicalLandforms.LandformData+TileData");
        object chosen = Activator.CreateInstance(data, GLInfo(tile));
        AccessTools.Field(data, "Landforms").SetValue(chosen, new List<string> { landform });
        AccessTools.Method(world.GetType(), "Commit").Invoke(world, new[] { (object)tile, chosen });
        AccessTools.Method(AccessTools.TypeByName("GeologicalLandforms.WorldTileInfo"), "InvalidateCache", new[] { typeof(int) })
            .Invoke(null, new object[] { tile });
    }

    internal static int Width(Context c) => int.Parse(c.Parameter("width", "126"));
    internal static int Upper(Context c) => int.Parse(c.Parameter("upper", "1"));
    internal static int Lower(Context c) => int.Parse(c.Parameter("lower", "1"));

    public override void Setup(Context c)
    {
        var settings = ABMod.Settings;
        var old = (settings.upperLevels, settings.lowerLevels);
        settings.upperLevels = settings.lowerLevels = 0;
        try
        {
            new MapRecipe { Size = 75, Seed = 65000, Biome = "Desert", Weather = "Clear", Temperature = 21 }.Generate(c);
        }
        finally
        {
            (settings.upperLevels, settings.lowerLevels) = old;
        }
        Map placeholder = c.Map;
        settings.upperLevels = Upper(c);
        settings.lowerLevels = Lower(c);
        string basement = c.Parameter("basement", "Random");
        settings.basementBiomeChoice = c.Parameter("setting", basement);
        var resolve = AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABBasementBiomes"), "Resolve");
        bool Gives(int i)
        {
            if (settings.basementBiomeChoice == basement)
                return true;
            // The map is generated under its own seed below, so ask under that one.
            string worldSeed = Find.World.info.seedString;
            Find.World.info.seedString = c.Parameter("seed", "71001");
            try
            {
                var gives = (BiomeDef)resolve.Invoke(null, new object[] { Find.WorldGrid[i].tile, settings.basementBiomeChoice });
                return (gives?.defName ?? "Vanilla") == basement;
            }
            finally
            {
                Find.World.info.seedString = worldSeed;
            }
        }

        // Vanilla's snow step counts the freezing twelfths up to the start date, which is the year's third.
        bool Cold(int i) => c.Parameter("cold", "0") != "1" || Enumerable.Range(0, 3).All(x =>
            GenTemperature.AverageTemperatureAtTileForTwelfth(Find.WorldGrid[i].tile, (Twelfth)x) < -3f);
        var biome = c.Def<BiomeDef>(c.Parameter("biome", "TemperateForest"));
        var wanted = (Hilliness)Enum.Parse(typeof(Hilliness), c.Parameter("hilliness", "Mountainous"));
        string where = c.Parameter("tile", "13");
        bool search = where == "any" || where == "border";
        int tile = search ? Enumerable.Range(0, Find.WorldGrid.TilesCount).First(i => Find.WorldGrid[i].PrimaryBiome == biome
            && Find.WorldGrid[i].hilliness == wanted && !Find.WorldObjects.AnyWorldObjectAt(i)
            && (where == "any" || GLTile(i, "BorderingBiomes")?.Count > 0) && Gives(i) && Cold(i)) : int.Parse(where);
        string pinned = c.Parameter("worldSeed", "rwtf-finite-no-pawn-v2");
        if (where != "any" && Find.World.info.seedString != pinned)
            throw new Unsupported("World seed " + Find.World.info.seedString + " is not the pinned " + pinned);
        var st = Find.WorldGrid[tile];
        if (st.PrimaryBiome != biome || st.hilliness != wanted || Find.WorldObjects.AnyWorldObjectAt(tile))
            throw new Unsupported("Tile " + tile + " is " + st.hilliness + " " + st.PrimaryBiome?.defName + ", not "
                + wanted + " " + biome.defName);
        if (c.Parameter("start", "0") == "1")
            Find.GameInfo.startingTile = tile;
        if (c.Parameter("landform", "") != "")
            SetLandform(tile, c.Parameter("landform", ""));
        if (c.Parameter("mutator", "") != "")
            st.AddMutator(c.Def<TileMutatorDef>(c.Parameter("mutator", "")));
        if (c.Parameter("pollution", "") != "")
            st.pollution = float.Parse(c.Parameter("pollution", ""));
        tilePollution = st.pollution;
        Find.Storyteller.difficulty.allowCaveHives = c.Parameter("hives", "0") == "1";
        if (c.Parameter("road", "") != "")
        {
            var near = new List<PlanetTile>();
            Find.WorldGrid.GetTileNeighbors(tile, near);
            foreach (float heading in c.Parameter("road", "") == "NS" ? new[] { 0f, 180f } : new[] { 90f, 270f })
                Find.WorldGrid.OverlayRoad(tile, near.MinBy(n => GenGeo.AngleDifferenceBetween(
                    Find.WorldGrid.GetHeadingFromTo(tile, n), heading)), c.Def<RoadDef>(c.Parameter("roadDef", "AncientAsphaltRoad")));
        }
        c.Event("world-tile", new
        {
            worldSeed = Find.World.info.seedString, tile, biome = st.PrimaryBiome.defName,
            hilliness = st.hilliness.ToString(),
            mutators = st.Mutators?.Select(m => m.defName).ToArray() ?? new string[0],
            biomes = st.Biomes.Select(x => x.defName).ToArray(), st.PlantDensityFactor,
            activeMods = LoadedModManager.RunningModsListForReading.Select(m => m.PackageId).ToArray(),
            settings = new
            {
                settings.upperLevels, settings.lowerLevels, settings.bandFeatures, settings.basementBiomeChoice,
            },
        });
        c.ReleaseEnvironment();
        var parent = (MapParent)WorldObjectMaker.MakeWorldObject(WorldObjectDefOf.Settlement);
        parent.Tile = tile;
        parent.SetFaction(Faction.OfPlayer);
        Find.WorldObjects.Add(parent);
        Find.TickManager.gameStartAbsTick = 10 * GenDate.TicksPerDay + 12 * GenDate.TicksPerHour - Find.TickManager.TicksGame;
        string prior = Find.World.info.seedString;
        string seed = c.Parameter("seed", "71001");
        Find.World.info.seedString = seed;
        c.Event("basement-setting", new { settings.basementBiomeChoice });
        Map map;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        block = c.Parameter("block", "");
        countPatch = c.Parameter("countPatch", "");
        bool controls = c.Parameter("controls", "") == "1";
        countCalls = 0;
        countBefore = countAfter = -1;
        floorThrown = false;
        swallowed = 0;
        controlRuns.Clear();
        controlDressingRuns.Clear();
        var probe = new Harmony("aasb.test.issue101");
        var added = new List<GenStepDef>();
        try
        {
            nativeDigs.Clear();
            probe.Patch(AccessTools.Method(typeof(TileMutatorWorker_UndergroundCave), "GeneratePostElevationFertility"),
                postfix: new HarmonyMethod(typeof(Issue101Fixture), nameof(AfterDig)));
            var countMethod = AccessTools.Method(typeof(GenStep_ScatterGeysers), "CalculateFinalCount");
            probe.Patch(countMethod, postfix: new HarmonyMethod(typeof(Issue101Fixture), nameof(RecordCount)) { priority = Priority.First });
            if (countPatch != "")
                probe.Patch(countMethod, postfix: new HarmonyMethod(typeof(Issue101Fixture), nameof(PatchCount)) { priority = Priority.Last });
            if (block == "extra" || block == "below" || block == "groundfail")
                probe.Patch(AccessTools.Method(typeof(GenStep_ScatterThings), "CanScatterAt"),
                    prefix: new HarmonyMethod(typeof(Issue101Fixture), nameof(BlockGeyserCell)));
            if (block == "groundthrow" || block == "floorthrow")
                probe.Patch(AccessTools.Method(typeof(GenStep_ScatterThings), "ScatterAt"),
                    prefix: new HarmonyMethod(typeof(Issue101Fixture), nameof(ThrowAtGeyser)));
            if (block == "groundthrow")
                probe.Patch(AccessTools.Method(typeof(GenStep_ScatterThings), nameof(GenStep_ScatterThings.Generate)),
                    finalizer: new HarmonyMethod(typeof(Issue101Fixture), nameof(SwallowTestThrow)));
            if (controls)
            {
                probe.Patch(AccessTools.Method(typeof(GenStep_ScatterThings), nameof(GenStep_ScatterThings.Generate)),
                    prefix: new HarmonyMethod(typeof(Issue101Fixture), nameof(RecordControlRun)));
                added.Add(ControlStep("AB101CentreGeysers", new GenStep_ScatterGeysers { nearMapCenter = true }));
                added.Add(ControlStep("AB101ForeignGeysers", new ForeignGeysers()));
                parent.MapGeneratorDef.genSteps.AddRange(added);
            }
            map = MapGenerator.GenerateMap(new IntVec3(Width(c), 1, Width(c)), parent, parent.MapGeneratorDef);
        }
        finally
        {
            foreach (var d in added)
                parent.MapGeneratorDef.genSteps.Remove(d);
            probe.UnpatchAll(probe.Id);
            Find.World.info.seedString = prior;
        }
        c.Event("count-calls", new { countPatch, countCalls, countBefore, countAfter, swallowed, floorThrown });
        if (controls)
            c.Event("control-runs", new { ground = controlRuns, dressing = controlDressingRuns });
        c.Event("map-generated", new
        {
            worldSeed = prior, tile, seed, size = new[] { map.Size.x, map.Size.z },
            generationMs = watch.Elapsed.TotalMilliseconds,
        });
        Current.Game.CurrentMap = map;
        c.Event("native-digs", nativeDigs.ToArray());
        Issue101.RecordGeneration(c, map);
        c.Rebind(false);
        foreach (var pawn in placeholder.mapPawns.AllPawnsSpawned.ToList())
        {
            pawn.GetLord()?.Notify_PawnLost(pawn, PawnLostCondition.ExitedMap);
            pawn.ownership?.UnclaimAll();
            pawn.jobs?.StopAll();
            pawn.DeSpawn();
            Find.WorldPawns.PassToWorld(pawn, PawnDiscardDecideMode.KeepForever);
        }
        Current.Game.DeinitAndRemoveMap(placeholder, false);
        c.ConfigureEnvironment(new EnvironmentPolicy
        {
            Weather = "Clear", Storyteller = false, RandomDiseases = false, RandomMentalStates = false,
            SuppressWildlife = true,
        });
    }

    public override void Validate(Context c, string stage)
    {
        var bands = ABBands.CompOf(c.Map);
        bool pass = c.Map.Size.x == Width(c) && bands != null && bands.Banded
            && bands.bandCount == 1 + Upper(c) + Lower(c) && bands.surfaceBand == Lower(c);
        c.Check("stacked colony fixture " + stage, pass);
        c.Event("fixture-validation", new { stage, supported = true, passed = pass, invariants = Contract.Invariants });
    }
}

// A foreign subclass with no ABBandScatterExtension: floor decoration does not replay it.
public class ForeignGeysers : GenStep_ScatterGeysers
{
}

public static class Issue101
{
    /// <summary>Geological Landforms' Gorge can leave vanilla's start spot search nothing to pick, which it logs as an
    /// error. It does so without this mod too (#428).</summary>
    internal static KnownGameError[] GorgeErrors => Environment.GetEnvironmentVariable("RWTF_PARAMETER_landform") != "Gorge"
        ? new KnownGameError[0]
        : new[]
        {
            new KnownGameError("gorge-no-central-spot", "https://github.com/ZadesSC/As-above-So-below/issues/428", "Error",
                "Verse.Log.Error", "Verse.CellFinderLoose.TryFindCentralCell")
            {
                MessagePrefix = "Found no good central spot. Choosing randomly.",
            },
        };

    internal static readonly Dictionary<string, object> generation = new Dictionary<string, object>();

    internal static List<Dictionary<string, object>> GeyserReports()
    {
        var type = AccessTools.TypeByName("AsAboveSoBelow.ABSharedGeysers");
        var list = (IList)AccessTools.Field(type, "lastReports").GetValue(null);
        var result = new List<Dictionary<string, object>>();
        foreach (object r in list)
        {
            var d = new Dictionary<string, object>();
            foreach (var f in r.GetType().GetFields(AccessTools.all))
                d[f.Name] = f.GetValue(r);
            result.Add(d);
        }
        return result;
    }

    internal static void RecordGeneration(Context c, Map map)
    {
        generation.Clear();
        generation["geysers"] = GeyserReports();
        c.Event("geyser-budget", generation["geysers"]);
        Survey(c, map, "fresh");
    }

    internal static Dictionary<int, List<IntVec3>> GeyserPositions(Map map)
    {
        var bands = ABBands.CompOf(map);
        var result = new Dictionary<int, List<IntVec3>>();
        for (int i = 0; i < bands.bandCount; i++)
            result[i - bands.surfaceBand] = new List<IntVec3>();
        foreach (Thing t in map.listerThings.ThingsOfDef(ThingDefOf.SteamGeyser))
            result[bands.BandOf(t.Position) - bands.surfaceBand].Add(t.Position);
        foreach (var l in result.Values)
            l.Sort((a, b) => a.x != b.x ? a.x.CompareTo(b.x) : a.z.CompareTo(b.z));
        return result;
    }

    /// <summary>Per-floor census plus the floor invariants every #101 case shares.</summary>
    internal static void Survey(Context c, Map m, string stage)
    {
        var b = ABBands.CompOf(m);
        float spacing = ((GenStep_Scatterer)DefDatabase<GenStepDef>.GetNamed("SteamGeysers").genStep).minSpacing;
        for (int i = 0; i < b.bandCount; i++)
        {
            int floor = i - b.surfaceBand;
            var r = b.RectOfBand(i);
            var ts = m.listerThings.AllThings.Where(t => t.Spawned && r.Contains(t.Position)).ToList();
            var open = new HashSet<IntVec3>(r.Cells.Where(x => x.Walkable(m) && x.GetTerrain(m).defName != "AB_OpenAir"));
            int walk = open.Count, big = 0, parts = 0;
            int unsupported = floor < 0 ? open.Count(x => !RoofCollapseUtility.WithinRangeOfRoofHolder(x, m)) : 0;
            int lost = floor < 0 ? open.Count(x => x.GetRoof(m) != RoofDefOf.RoofRockThick) : 0;
            var vents = ts.Where(t => t.def == ThingDefOf.SteamGeyser).ToList();
            bool spaced = true;
            for (int a = 0; a < vents.Count; a++)
                for (int d = a + 1; d < vents.Count; d++)
                    spaced &= (vents[a].Position - vents[d].Position).LengthHorizontalSquared > spacing * spacing;
            bool ventGround = vents.All(v => v.OccupiedRect().Cells.All(x => r.Contains(x)
                && x.GetTerrain(m).defName != "AB_OpenAir"));
            while (open.Count > 0)
            {
                var q = new Queue<IntVec3>();
                q.Enqueue(open.First());
                open.Remove(q.Peek());
                int n = 0;
                parts++;
                while (q.Count > 0)
                {
                    var x = q.Dequeue();
                    n++;
                    foreach (var dir in GenAdj.CardinalDirections)
                        if (open.Remove(x + dir))
                            q.Enqueue(x + dir);
                }
                big = Math.Max(big, n);
            }
            var straddle = ts.Where(t => !t.OccupiedRect().Cells.All(r.Contains)).Select(t => t.def.defName).ToList();
            c.Check("no thing straddles floor " + floor + " (" + stage + ")", straddle.Count == 0, straddle.Take(5));
            c.Check("geysers on floor " + floor + " keep native spacing (" + stage + ")", spaced);
            c.Check("geysers on floor " + floor + " stand on that floor's ground (" + stage + ")", ventGround);
            // A biome mod's own caverns can have halls too wide for vanilla's roof support; the survey reports those.
            // So can BasementGeneration.cs's oversized test ruins.
            if (floor < 0 && b.basementBiome == null && c.Parameter("ruins", "") != "big")
            {
                c.Check("basement " + floor + " walkable cells are supported and thick-roofed (" + stage + ")",
                    unsupported == 0 && lost == 0, new { unsupported, lost });
            }
            c.Event("survey", new
            {
                stage, floor, vents = vents.Count, walk, connected = big, parts, unsupported, lost,
                gravel = r.Cells.Count(x => x.GetTerrain(m) == TerrainDefOf.Gravel),
                water = r.Cells.Count(x => x.GetTerrain(m).IsWater),
                plants = ts.OfType<Plant>().Count(),
                plantDefs = string.Join(",", ts.OfType<Plant>().GroupBy(p => p.def.defName).Select(g => g.Key + "=" + g.Count())),
                biome = m.BiomeAt(r.CenterCell).defName, plantDensity = m.BiomeAt(r.CenterCell).plantDensity,
            });
        }
    }

    internal static object Call(string type, string method, params object[] args) =>
        AccessTools.Method(AccessTools.TypeByName(type), method).Invoke(null, args);
}

public sealed class SharedGeysersScenario : Rwtf.Scenario
{
    public override string Id => "aasb.shared-geysers";
    public override string Intent => "A stacked colony rolls one steam geyser count and shares it across floors";
    public override KnownGameError[] KnownGameErrors => Issue101.GorgeErrors;
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override FixtureProvider Fixture => new Issue101Fixture();
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };

    private static Dictionary<int, List<IntVec3>> freshPositions;

    public override void Assert(Context c)
    {
        Map map = c.Map;
        var bands = ABBands.CompOf(map);
        var reports = (List<Dictionary<string, object>>)Issue101.generation["geysers"];
        var r = reports.FirstOrDefault(x => (string)x["def"] == "SteamGeysers");
        c.Check("the colony recorded one SteamGeysers budget", r != null && reports.Count(x => (string)x["def"] == "SteamGeysers") == 1);
        if (r == null)
            return;
        int total = (int)r["total"], share = (int)r["groundShare"], ground = (int)r["groundPlaced"];
        int floors = (int)r["floorsPlaced"], retry = (int)r["groundRetryPlaced"], unplaced = (int)r["unplaced"];
        freshPositions = Issue101.GeyserPositions(map);
        int onGround = freshPositions[0].Count;
        int offGround = freshPositions.Where(p => p.Key != 0).Sum(p => p.Value.Count);
        c.Check("the ground share is half the colony count, rounded up", share == (total + 1) / 2, r);
        c.Check("the original pass placed no more than the ground share", ground <= share, r);
        c.Check("geysers on the map never exceed the colony count", onGround + offGround <= total,
            new { total, onGround, offGround });
        c.Check("the report accounts for every geyser and every unplaced share",
            onGround == ground + retry && offGround == floors && ground + retry + floors + unplaced == total,
            new { r, onGround, offGround });

        // The split arithmetic: even parts, remainder to the first floors in the seeded order.
        var split = (Dictionary<int, int>)Issue101.Call("AsAboveSoBelow.ABSharedGeysers", "Split", 5, new List<int> { 3, 1, 0 });
        c.Check("split 5 over three floors", split[3] == 2 && split[1] == 2 && split[0] == 1, split);
        var none = (Dictionary<int, int>)Issue101.Call("AsAboveSoBelow.ABSharedGeysers", "Split", 0, new List<int> { 2, 0 });
        c.Check("split nothing", none.Values.All(v => v == 0));
        c.Check("ground share of 0, 1, 2, 3",
            (int)Issue101.Call("AsAboveSoBelow.ABSharedGeysers", "GroundShare", 0) == 0
            && (int)Issue101.Call("AsAboveSoBelow.ABSharedGeysers", "GroundShare", 1) == 1
            && (int)Issue101.Call("AsAboveSoBelow.ABSharedGeysers", "GroundShare", 2) == 1
            && (int)Issue101.Call("AsAboveSoBelow.ABSharedGeysers", "GroundShare", 3) == 2);

        // The step keeps no per-run state after generation.
        var step = (GenStep_ScatterGeysers)DefDatabase<GenStepDef>.GetNamed("SteamGeysers").genStep;
        var used = (List<IntVec3>)AccessTools.Field(typeof(GenStep_Scatterer), "usedSpots").GetValue(step);
        c.Check("the geyser step's used spots are empty after generation", used.Count == 0, used.Count);

        // Ordinary maps: outside generation the count is vanilla's, same seed same answer.
        var method = AccessTools.Method(typeof(GenStep_ScatterGeysers), "CalculateFinalCount");
        int patched;
        Rand.PushState(424242);
        try { patched = (int)method.Invoke(step, new object[] { map }); }
        finally { Rand.PopState(); }
        int expected;
        Rand.PushState(424242);
        try
        {
            float factor = map.Biome.geyserCountFactor;
            foreach (TileMutatorDef mutator in map.TileInfo.Mutators)
                factor *= mutator.geyserCountFactor;
            expected = Mathf.RoundToInt(GenStep_Scatterer.CountFromPer10kCells(step.countPer10kCellsRange.RandomInRange, map) * factor);
        }
        finally { Rand.PopState(); }
        c.Check("outside stacked generation the geyser count is vanilla's", patched == expected, new { patched, expected });
        c.Check("the report has no negative field", total >= 0 && share >= 0 && ground >= 0 && floors >= 0
            && retry >= 0 && unplaced >= 0, r);
        c.Check("the count call is intercepted", AccessTools.Property(AccessTools.TypeByName("AsAboveSoBelow.ABSharedGeysers"), "CountIntercepted")?.GetValue(null) is true);
        c.Check("CalculateFinalCount and its patches ran once for the colony", Issue101Fixture.countCalls == 1,
            new { Issue101Fixture.countCalls });
        if (Issue101Fixture.countPatch == "double")
            c.Check("a doubling count patch applies once: the budget is the doubled count",
                Issue101Fixture.countAfter == 2 * Issue101Fixture.countBefore && total == Issue101Fixture.countAfter,
                new { Issue101Fixture.countBefore, Issue101Fixture.countAfter, total });
        if (Issue101Fixture.countPatch == "negative")
            c.Check("a negative count patch gives an empty budget and no geysers", total == 0 && share == 0
                && onGround + offGround == 0, new { Issue101Fixture.countAfter, total, onGround, offGround });
        var clusterCenter = (IntVec3)AccessTools.Field(typeof(GenStep_ScatterThings), "clusterCenter").GetValue(step);
        var leftInCluster = (int)AccessTools.Field(typeof(GenStep_ScatterThings), "leftInCluster").GetValue(step);
        c.Check("the geyser step's cluster state is reset after generation", !clusterCenter.IsValid && leftInCluster == 0,
            new { clusterCenter = clusterCenter.ToString(), leftInCluster });

        string block = Issue101Fixture.block;
        int remaining = total - ground;
        if (block == "groundfail" || block == "groundthrow")
            c.Check("a partial ground failure keeps one ground geyser and passes the rest on",
                share >= 2 && ground == 1 && ground + retry + floors + unplaced == total, r);
        if (block == "groundthrow")
            c.Check("the ground step threw once", Issue101Fixture.swallowed == 1, Issue101Fixture.swallowed);
        if (block == "floorthrow")
            c.Check("a floor attempt threw", Issue101Fixture.floorThrown);
        if (block == "floorthrow")
            c.Check("a throwing floor attempt keeps the accounting", remaining > 0 && ground + retry + floors + unplaced == total, r);
        if (Issue101Fixture.controlRuns.Count > 0 || Issue101Fixture.controlDressingRuns.Count > 0)
        {
            var shares = AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABSharedGeysers"), "Shares");
            c.Check("only the vanilla SteamGeysers step is shared", shares != null && (bool)shares.Invoke(null, new object[] { step })
                && !(bool)shares.Invoke(null, new object[] { new ForeignGeysers { def = new GenStepDef { defName = "SteamGeysersForeign" } } })
                && !(bool)shares.Invoke(null, new object[] { new GenStep_ScatterGeysers { nearMapCenter = true, def = new GenStepDef { defName = "CentreGeysers" } } }));
            c.Check("control steps ran on the ground once each",
                Issue101Fixture.controlRuns.TryGetValue("AB101CentreGeysers", out int a) && a == 1
                && Issue101Fixture.controlRuns.TryGetValue("AB101ForeignGeysers", out int f) && f == 1,
                Issue101Fixture.controlRuns);
            c.Check("control steps were never replayed on floors", Issue101Fixture.controlDressingRuns.Count == 0,
                Issue101Fixture.controlDressingRuns);
            c.Check("control steps got no budget", reports.Count == 1, reports.Select(x => x["def"]).ToArray());
        }
        if (block == "extra")
            c.Check("blocked extra floors: the remainder retries on the ground", floors == 0 && retry > 0 == remaining > 0
                && retry + unplaced == remaining, r);
        if (block == "below")
            c.Check("blocked basements: their shares carry to the floors above", freshPositions.Where(p => p.Key < 0).Sum(p => p.Value.Count) == 0
                && floors + retry + unplaced == remaining && floors > 0 == remaining > 0, r);
        c.Event("geyser-positions", freshPositions.ToDictionary(p => p.Key.ToString(), p => p.Value.Select(v => v.ToString()).ToArray()));
    }

    public override void AfterReload(Context c)
    {
        Issue101.Survey(c, c.Map, "reload");
        var now = Issue101.GeyserPositions(c.Map);
        c.Check("geyser positions per floor survive reload",
            freshPositions != null && now.Count == freshPositions.Count
            && now.All(p => freshPositions.TryGetValue(p.Key, out var f) && f.SequenceEqual(p.Value)));
    }
}

public sealed class NativeBasementsScenario : Rwtf.Scenario
{
    public override string Id => "aasb.native-basements";
    public override string Intent => "Basements without a cavern biome are dug by vanilla's underground cave worker";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override FixtureProvider Fixture => new Issue101Fixture();
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };

    // TileMutatorWorker_UndergroundCave.MinCaveSize
    private const int MinCaveSize = 2000;

    public override void Assert(Context c) => Check(c, "fresh");

    public override void AfterReload(Context c)
    {
        Issue101.Survey(c, c.Map, "reload");
        Check(c, "reload");
    }

    private static int LargestPart(Map m, List<IntVec3> cells)
    {
        var left = new HashSet<IntVec3>(cells);
        int largest = 0;
        while (left.Count > 0)
        {
            var queue = new Queue<IntVec3>();
            queue.Enqueue(left.First());
            left.Remove(queue.Peek());
            int n = 0;
            while (queue.Count > 0)
            {
                var x = queue.Dequeue();
                n++;
                foreach (var dir in GenAdj.CardinalDirections)
                    if (left.Remove(x + dir))
                        queue.Enqueue(x + dir);
            }
            largest = Math.Max(largest, n);
        }
        return largest;
    }

    private static void Check(Context c, string stage)
    {
        Map m = c.Map;
        var b = ABBands.CompOf(m);
        string basement = c.Parameter("basement", "Random");
        int lower = Issue101Fixture.Lower(c);
        var digs = Issue101Fixture.nativeDigs;
        if (stage == "fresh")
        {
            if (basement == "None")
                c.Check("solid rock mode never digs", digs.Count == 0, digs);
            else
                c.Check("vanilla's cave worker ran once per basement and reached its size", digs.Count == lower
                    && digs.All(d => d >= MinCaveSize), digs);
        }
        for (int i = 0; i < b.surfaceBand; i++)
        {
            int floor = i - b.surfaceBand;
            CellRect r = b.RectOfBand(i);
            var open = r.Cells.Where(x => x.Walkable(m)).ToList();
            int gravel = open.Count(x => x.GetTerrain(m) == TerrainDefOf.Gravel);
            int water = r.Cells.Count(x => x.GetTerrain(m).IsWater);
            var biome = m.BiomeAt(r.CenterCell);
            c.Check("basement " + floor + " uses the inherited underground plant density (" + stage + ")",
                biome.defName == "AB_Underground" && Mathf.Approximately(biome.plantDensity, 0.2f), biome.plantDensity);
            if (basement == "None")
            {
                c.Check("basement " + floor + " is solid rock (" + stage + ")", open.Count == 0, open.Count);
                continue;
            }
            // Vanilla's ruins can wall off a few cells, so they count as part of the cave here.
            var cave = r.Cells.Where(x => x.Walkable(m) || x.GetEdifice(m)?.def.building.isNaturalRock == false).ToList();
            int largest = LargestPart(m, cave);
            c.Check("basement " + floor + " is one connected cave of vanilla's size (" + stage + ")",
                open.Count >= MinCaveSize && largest == cave.Count, new { open = open.Count, cave = cave.Count, largest });
            c.Check("basement " + floor + " has vanilla cave gravel (" + stage + ")", gravel > 0, new { gravel, water });
        }
    }
}

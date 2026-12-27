using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using AsAboveSoBelow;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using RimWorld.SketchGen;
using Rwtf;
using UnityEngine;
using Verse;

// Issue #384, phase 1: basements are made by vanilla's underground steps. Build with Issue101Generation.cs (same pinned
// world and host config, contract id aasb-issue101-generation).
//
//   aasb.basement-generation  Generates one real stacked colony and checks, per floor: the ore pocket count, spacing and
//                             edge margin of vanilla's lump step; no ore on cave cells; one connected vanilla cave; caves,
//                             ore, roof and terrain confined to the floor; upper-floor ore share; and that the ground's
//                             generator state is back after every basement, also when a step throws. During the steps
//                             the floor's mutators and biomes must be its own. Vanilla's underground ruin step runs on
//                             every basement and builds only there. The floors are compared cell by cell after a save
//                             and reload.
//
// Parameters: those of Issue101Generation.cs (use lower=2). basement is "Vanilla", "None", or
//   "TropicalRainforest"  a stand-in for a cavern biome mod: the test registers that biome with two decoration steps of
//                         its own and checks each runs once per basement in that floor's biome. shape=1 also shapes the
//                         floor's elevation, as such a mod does, and vanilla's cave worker must then stand down.
//   "BMT_FungalForest", "BMT_CrystalCaverns", "BMT_EarthenDepths"  the real biomes, with the Biomes! mods loaded.
// throw=1 makes the terrain step of the lowest basement throw in the real run: the other floors must be unaffected.
// badore=1 makes vanilla's ore step pick something that is no building on the first upper floor, as a mod's filter can, so the
// step throws there: that floor gets no ore and everything else must be unaffected. Use upper=2.
// ruins=big makes the ruins 30 cells wide, so some reach past their floor's edge and must be cut off there.
// landform=Gorge gives the tile that Geological Landforms landform. mutator=Dunes adds that mutator to the tile.
// The framework's own start map must hold no pawns, and the cavern mods put animals on every map.
[StaticConstructorOnStartup]
public static class NoAnimalsOnStartMap
{
    static NoAnimalsOnStartMap() => new Harmony("aasb.test.start-map").Patch(AccessTools.Method(typeof(GenSpawn), "Spawn",
        new[] { typeof(Thing), typeof(IntVec3), typeof(Map), typeof(Rot4), typeof(WipeMode), typeof(bool), typeof(bool) }),
        new HarmonyMethod(typeof(NoAnimalsOnStartMap), nameof(Prefix)));

    private static bool Prefix(Thing newThing, Map map, ref Thing __result)
    {
        if (!(newThing is Pawn) || map?.generatorDef?.defName != "RwtfFiniteMapV2")
            return true;
        __result = newThing;
        return false;
    }
}

public sealed class BasementGenerationFixture : Issue101Fixture
{
    public sealed class Pocket
    {
        public IntVec3 spot;
        public CellRect floor;
        public bool upper;
        public List<IntVec3> cells;
    }

    public sealed class StepRun
    {
        public string def, biome;
        public CellRect floor;
        public bool centred, ownRocks;
    }

    public sealed class Ruin
    {
        public IntVec3 spot;
        public CellRect floor, wanted;
        public IntVec2 size;
        public int built, clearedAtEdge;
    }

    private static readonly Type Scope = AccessTools.TypeByName("AsAboveSoBelow.ABBandScope");
    private static readonly Type Gen = AccessTools.TypeByName("AsAboveSoBelow.ABBasementGen");
    private static readonly AccessTools.FieldRef<GenStep_ScatterLumpsMineable, List<IntVec3>> LumpCells =
        AccessTools.FieldRefAccess<GenStep_ScatterLumpsMineable, List<IntVec3>>("recentLumpCells");

    internal static readonly List<Pocket> pockets = new List<Pocket>();
    internal static readonly List<StepRun> steps = new List<StepRun>();
    internal static readonly List<Ruin> ruins = new List<Ruin>();
    private static readonly AccessTools.FieldRef<GenStep_ScatterRuinsSimple, int> RuinSize =
        AccessTools.FieldRefAccess<GenStep_ScatterRuinsSimple, int>("randomSize");
    internal static GenStep_ScatterRuinsSimple RuinStep =>
        (GenStep_ScatterRuinsSimple)DefDatabase<GenStepDef>.GetNamed("Underground_ScatterRuinsSimple").genStep;
    internal static readonly Dictionary<CellRect, HashSet<IntVec3>> caves = new Dictionary<CellRect, HashSet<IntVec3>>();
    internal static readonly Dictionary<int, List<IntVec3>> upperWalls = new Dictionary<int, List<IntVec3>>();
    internal static readonly List<string> problems = new List<string>();
    internal static readonly List<int> cavesOutside = new List<int>();
    /// <summary>Plants on basements that are not their biome's, straight after generation: Biomes! Caverns adds others in play.</summary>
    internal static List<string> strays = new List<string>();
    internal static int workerRuns, postTerrainRuns, basementsMade, throwsSeen, throwsRestored, shaped, stepsChecked;
    internal static float groundShare;
    private static bool throwing, inProbe, shape, throwInLowest;
    private static bool badOre, badOreFloor;
    internal static int badPicks;
    /// <summary>How often each upper floor's ore step ran. A second run means the first pass over the floors failed.</summary>
    internal static readonly Dictionary<int, int> upperOreRuns = new Dictionary<int, int>();
    private static BiomeDef floorBiome;
    private static float groundMin, groundMax, groundOutdoor;
    private static State before;
    /// <summary>Geological Landforms' own biomes for the cells of each basement before it is made: left over from the ground.</summary>
    internal static readonly Dictionary<int, object> glBiomes = new Dictionary<int, object>();

    internal static bool ScopeActive => (bool)AccessTools.Field(Scope, "Active").GetValue(null);
    internal static CellRect ScopeRect => (CellRect)AccessTools.Property(Scope, "Rect").GetValue(null);
    private static bool OnFloor => ScopeActive && (bool)AccessTools.Field(Scope, "FloorIsMap").GetValue(null);

    /// <summary>Everything a floor's steps may touch that belongs to the whole map.</summary>
    private sealed class State
    {
        private readonly Dictionary<string, object> values = new Dictionary<string, object>();
        internal readonly int outside;

        internal State(Map map, CellRect floor)
        {
            var data = (Dictionary<string, object>)AccessTools.Field(typeof(MapGenerator), "data").GetValue(null);
            foreach (var pair in data)
                values["MapGenerator." + pair.Key] = pair.Value;
            values["RockNoises"] = RockNoises.rockNoises;
            values["Biome"] = map.Biome;
            values["Center"] = map.Center;
            values["generatorDef"] = map.generatorDef;
            values["isPocketMap"] = map.info.isPocketMap;
            values["pocketTileInfo"] = map.pocketTileInfo;
            values["TileInfo"] = map.TileInfo;
            values["wildPlantSpawner"] = map.wildPlantSpawner;
            values["mixed biome grid"] = map.MixedBiomeComp.biomeGrid;
            var landform = AccessTools.TypeByName("GeologicalLandforms.GraphEditor.Landform");
            if (landform != null)
            {
                values["GL landforms"] = AccessTools.Property(landform, "GeneratingLandforms").GetValue(null);
                var grid = map.components.First(x => x.GetType().FullName == "GeologicalLandforms.BiomeGrid");
                values["GL biome grid enabled"] = AccessTools.Property(grid.GetType(), "Enabled").GetValue(grid);
            }
            values["regions enabled"] = map.regionAndRoomUpdater.Enabled;
            values["scope active"] = ScopeActive;
            values["floor is map"] = AccessTools.Field(Scope, "FloorIsMap").GetValue(null);
            values["AllCells"] = map.AllCells.Count();
            foreach (IntVec3 c in map.AllCells)
                if (!floor.Contains(c))
                    outside = Cell(outside, map, c);
        }

        internal List<string> Changes(State now) => values.Keys.Union(now.values.Keys).Where(k =>
            !values.TryGetValue(k, out object a) || !now.values.TryGetValue(k, out object b)
            || !(ReferenceEquals(a, b) || a is ValueType && a.Equals(b))).ToList();
    }

    internal static int Cell(int hash, Map map, IntVec3 c)
    {
        hash = Verse.Gen.HashCombineInt(hash, map.terrainGrid.TerrainAt(c)?.shortHash ?? 0);
        hash = Verse.Gen.HashCombineInt(hash, map.roofGrid.RoofAt(c)?.shortHash ?? 0);
        return Verse.Gen.HashCombineInt(hash, c.GetEdifice(map)?.def.shortHash ?? 0);
    }

    private static void BeforeBasement(Map map, ABBandMap bands, int band, bool caves)
    {
        if (inProbe)
            return;
        floorBiome = bands.basementBiome ?? DefDatabase<BiomeDef>.GetNamed("AB_Underground");
        groundMin = Find.WorldGrid[map.Tile].MinTemperature;
        groundMax = Find.WorldGrid[map.Tile].MaxTemperature;
        groundOutdoor = map.mapTemperature.OutdoorTemp;
        var grid = map.components.FirstOrDefault(x => x.GetType().FullName == "GeologicalLandforms.BiomeGrid");
        if (grid != null)
        {
            var at = AccessTools.Method(grid.GetType(), "BiomeAt", new[] { typeof(IntVec3) });
            glBiomes[band] = new
            {
                enabled = AccessTools.Property(grid.GetType(), "Enabled").GetValue(grid),
                biomes = bands.RectOfBand(band).Cells.GroupBy(x => ((BiomeDef)at.Invoke(grid, new object[] { x })).defName)
                    .ToDictionary(g => g.Key, g => g.Count()),
            };
        }
        before = new State(map, bands.RectOfBand(band));
        // First a run whose terrain step throws: the later steps must still run, and the ground's state must come back.
        // Whatever it spawned goes again, so the real run starts from the same floor.
        var cells = bands.RectOfBand(band);
        var there = new HashSet<Thing>(map.listerThings.AllThings.Where(t => cells.Contains(t.Position)));
        inProbe = throwing = true;
        postTerrainRuns = 0;
        Rand.PushState(band);
        try
        {
            AccessTools.Method(Gen, "Generate").Invoke(null, new object[] { map, bands, band, caves });
            if (caves && !shape && bands.basementBiome == null && postTerrainRuns != 1)
                problems.Add("after a throw on band " + band + ": the next step did not run");
        }
        catch (TargetInvocationException e)
        {
            problems.Add("a throwing step ended band " + band + ": " + e.InnerException?.Message);
        }
        finally
        {
            Rand.PopState();
            inProbe = false;
            // Not Destroy: Biomes! Core drops chunks for every stalagmite destroyed.
            foreach (var thing in map.listerThings.AllThings.Where(t => cells.Contains(t.Position) && !there.Contains(t)).ToList())
                thing.DeSpawn();
            var changes = before.Changes(new State(map, bands.RectOfBand(band)));
            if (changes.Count == 0)
                throwsRestored++;
            problems.AddRange(changes.Select(x => "after a throw on band " + band + ": " + x));
            throwing = throwInLowest && band == 0;
            ruins.RemoveAll(u => u.floor == bands.RectOfBand(band));
            foreach (var list in new IList[] { pockets, steps })
                for (int i = list.Count - 1; i >= 0; i--)
                    if ((list[i] is Pocket p ? p.floor : ((StepRun)list[i]).floor) == bands.RectOfBand(band))
                        list.RemoveAt(i);
        }
        workerRuns = shaped = 0;
        before = new State(map, bands.RectOfBand(band));
    }

    internal static readonly List<int> workerRunsPerFloor = new List<int>();

    // The Biomes! framework replaces vanilla's ore placement on every map and leaves out its cave check.
    internal static bool OreIgnoresCaves => ModsConfig.IsActive("BiomesTeam.CoreFramework");

    private static void AfterBasement(Map map, ABBandMap bands, int band)
    {
        if (inProbe)
            return;
        CellRect floor = bands.RectOfBand(band);
        var now = new State(map, floor);
        problems.AddRange(before.Changes(now).Select(x => "after band " + band + ": " + x));
        if (now.outside != before.outside)
            problems.Add("band " + band + " changed terrain, roof or buildings outside its floor");
        workerRunsPerFloor.Add(workerRuns);
        basementsMade++;
        var cave = caves[floor];
        int blocked = cave.Count(x => x.GetEdifice(map)?.def.building is BuildingProperties b && b.isNaturalRock
            && !(OreIgnoresCaves && b.isResourceRock));
        if (blocked > 0)
            problems.Add("band " + band + " has rock or ore on " + blocked + " cave cells");
    }

    private static void ThrowInTerrain()
    {
        if (!throwing || !OnFloor)
            return;
        throwsSeen++;
        throw new InvalidOperationException("test: terrain step throws");
    }

    private static void AfterWorker() => workerRuns++;
    private static void AfterPostTerrain() => postTerrainRuns++;

    /// <summary>What the steps are told about the tile is the floor's own, whatever the ground's tile holds.</summary>
    private static void AfterFloorStep(GenStep __instance, Map map)
    {
        if (!OnFloor || inProbe)
            return;
        stepsChecked++;
        void Want(bool ok, string what)
        {
            if (!ok)
                problems.Add(__instance.GetType().Name + " on " + ScopeRect + ": " + what);
        }
        Want(map.TileInfo.Mutators.Count == 0, "mutators " + string.Join(",", map.TileInfo.Mutators.Select(x => x.defName)));
        Want(map.TileInfo.PlantDensityFactor == 1f, "plant density factor " + map.TileInfo.PlantDensityFactor);
        Want(map.TileInfo.Biomes.SequenceEqual(new[] { floorBiome }), "tile biomes " + string.Join(",", map.TileInfo.Biomes));
        Want(map.Biomes.SequenceEqual(new[] { floorBiome }), "map biomes " + string.Join(",", map.Biomes));
        var here = ScopeRect.Cells.Select(x => map.BiomeAt(x)).Distinct().ToList();
        Want(here.Count == 1 && here[0] == floorBiome, "BiomeAt " + string.Join(",", here));
        Want(!MapGenUtility.IsMixedBiome(map), "counts as a mixed biome map");
        Want(map.TileInfo.MinTemperature == groundMin && map.TileInfo.MaxTemperature == groundMax, "temperatures "
            + map.TileInfo.MinTemperature + " to " + map.TileInfo.MaxTemperature);
        // Making a room reads this, and a mod may rebuild rooms during a step (Dubs Bad Hygiene does).
        try
        {
            float outdoor = map.mapTemperature.OutdoorTemp;
            Want(outdoor == (floorBiome.constantOutdoorTemperature ?? groundOutdoor), "outdoor temperature " + outdoor);
        }
        catch (NullReferenceException e)
        {
            Want(false, "outdoor temperature: " + e.Message);
        }
    }

    private static void AfterRocks(Map map)
    {
        if (!OnFloor)
            return;
        CellRect floor = ScopeRect;
        MapGenFloatGrid grid = MapGenerator.Caves;
        var cells = new HashSet<IntVec3>();
        int outside = 0;
        for (int i = 0; i < map.cellIndices.NumGridCells; i++)
        {
            IntVec3 c = map.cellIndices.IndexToCell(i);
            if (grid[c] <= 0f)
                continue;
            if (floor.Contains(c))
                cells.Add(c);
            else
                outside++;
        }
        caves[floor] = cells;
        cavesOutside.Add(outside);
    }

    private static void AfterLump(GenStep_ScatterLumpsMineable __instance, IntVec3 c)
    {
        if (OnFloor)
            pockets.Add(new Pocket
            {
                spot = c, floor = ScopeRect, cells = LumpCells(__instance).ToList(),
                upper = AccessTools.Field(Scope, "LumpCells").GetValue(null) != null,
            });
    }

    private static List<IntVec3> Edifices(Map map, CellRect floor, bool rock) => floor.Cells.Where(x =>
        x.GetEdifice(map)?.def.building is BuildingProperties b && b.isNaturalRock == rock).ToList();

    private static void BeforeRuin(GenStep_ScatterRuinsSimple __instance, Map map, out List<IntVec3>[] __state) =>
        __state = OnFloor && ReferenceEquals(__instance, RuinStep)
            ? new[] { Edifices(map, ScopeRect, false), Edifices(map, ScopeRect, true) } : null;

    private static IntVec2 monument;
    private static void BeforeSketch(SketchResolveParams parms) => monument = parms.monumentSize ?? IntVec2.Zero;

    private static void AfterRuin(GenStep_ScatterRuinsSimple __instance, IntVec3 c, Map map, List<IntVec3>[] __state)
    {
        if (__state == null)
            return;
        CellRect floor = ScopeRect;
        ruins.Add(new Ruin
        {
            spot = c, floor = floor, size = monument, wanted = CellRect.CenteredOn(c, RuinSize(__instance), RuinSize(__instance)),
            built = Edifices(map, floor, false).Except(__state[0]).Count(),
            // Vanilla leaves the rock within three cells of the edge.
            clearedAtEdge = __state[1].Except(Edifices(map, floor, true)).Count(x => !floor.ContractedBy(3).Contains(x)
                && x.GetEdifice(map) == null),
        });
    }

    private static void BeforeUpperOre(Map map, ABBandMap bands, CellRect floor, List<IntVec3> walls)
    {
        int band = bands.BandOf(floor.CenterCell);
        upperWalls[band] = walls.ToList();
        upperOreRuns[band] = upperOreRuns.TryGetValue(band, out int runs) ? runs + 1 : 1;
        badOreFloor = badOre && band == bands.surfaceBand + 1;
        var ground = bands.RectOfBand(bands.surfaceBand).Cells.Select(x => x.GetEdifice(map)?.def.building)
            .Where(x => x?.isNaturalRock == true).ToList();
        groundShare = ground.Count == 0 ? 0f : (float)ground.Count(x => x.isResourceRock) / ground.Count;
    }

    private static void PickBadOre(ref ThingDef __result)
    {
        if (!badOreFloor || !OnFloor || AccessTools.Field(Scope, "LumpCells").GetValue(null) == null)
            return;
        badPicks++;
        __result = ThingDefOf.Steel;
    }

    // What a cavern biome mod does: open part of the floor through the elevation grid, keyed on the map's biome.
    private static void ShapeFloor(Map map)
    {
        if (!shape || !OnFloor)
            return;
        shaped++;
        foreach (IntVec3 c in map.AllCells)
            if (c.DistanceTo(map.Center) < 20f)
                MapGenerator.Elevation[c] = 0f;
    }

    /// <summary>A decoration step run was seen, on a floor or in the map's own pass.</summary>
    internal static void Record(Map map, GenStep step)
    {
        CellRect rect = ScopeActive ? ScopeRect : CellRect.WholeMap(map);
        var palette = Find.World.NaturalRockTypesIn(map.Tile).Concat(map.Biome.extraRockTypes ?? new List<ThingDef>()).ToList();
        steps.Add(new StepRun
        {
            def = step.def?.defName, biome = map.Biome.defName, floor = rect,
            centred = map.Center == new IntVec3(rect.minX + rect.Width / 2, 0, rect.minZ + rect.Height / 2),
            ownRocks = RockNoises.rockNoises != null && RockNoises.rockNoises.Count > 0
                && RockNoises.rockNoises.All(n => palette.Contains(n.rockDef)),
        });
    }

    private static void AfterStep(GenStep __instance, Map map)
    {
        if (!inProbe)
            Record(map, __instance);
    }

    internal static string Choice(Context c) => c.Parameter("basement", "Vanilla");
    internal static bool Throws(Context c) => c.Parameter("throw", "0") == "1";
    internal static bool BadOre(Context c) => c.Parameter("badore", "0") == "1";
    internal static bool StandIn(Context c) => Choice(c) == "TropicalRainforest";

    public override void Setup(Context c)
    {
        pockets.Clear(); steps.Clear(); ruins.Clear(); caves.Clear(); upperWalls.Clear(); problems.Clear(); cavesOutside.Clear();
        workerRunsPerFloor.Clear(); glBiomes.Clear();
        workerRuns = basementsMade = throwsSeen = throwsRestored = stepsChecked = 0;
        throwInLowest = Throws(c);
        upperOreRuns.Clear();
        badPicks = 0;
        badOre = BadOre(c);
        shape = c.Parameter("shape", "0") == "1";
        var generator = MapGeneratorDefOf.Base_Player;
        var added = new List<GenStepDef>();
        if (StandIn(c))
        {
            GenStepDef Add(string name, GenStep step)
            {
                var def = new GenStepDef { defName = name, order = 9000f, genStep = step };
                step.def = def;
                added.Add(def);
                return def;
            }
            DefDatabase<ABBasementBiomeDef>.Add(new ABBasementBiomeDef
            {
                defName = "AB384StandIn", biome = c.Def<BiomeDef>(Choice(c)),
                formations = Add("AB384Formation", new StandInStep()),
                // Opted in to the per-floor decoration replay, which must leave it alone on basements.
                additionalFormations = Add("AB384Scatter", new StandInScatter()),
            });
            added[1].modExtensions = new List<DefModExtension> { new ABBandScatterExtension() };
            generator.genSteps.AddRange(added);
        }
        var sizes = AccessTools.FieldRefAccess<GenStep_ScatterRuinsSimple, SimpleCurve>("ruinSizeChanceCurve");
        SimpleCurve vanillaSizes = sizes(RuinStep);
        if (c.Parameter("ruins", "") == "big")
            sizes(RuinStep) = new SimpleCurve { new CurvePoint(29.8f, 0f), new CurvePoint(30f, 1f), new CurvePoint(30.2f, 0f) };
        var probe = new Harmony("aasb.test.basement-generation");
        HarmonyMethod Mine(string name) => new HarmonyMethod(typeof(BasementGenerationFixture), name);
        try
        {
            probe.Patch(AccessTools.Method(Gen, "Generate"), Mine(nameof(BeforeBasement)), Mine(nameof(AfterBasement)));
            probe.Patch(AccessTools.Method(typeof(GenStep_Terrain), "Generate"), Mine(nameof(ThrowInTerrain)));
            probe.Patch(AccessTools.Method(typeof(TileMutatorWorker_UndergroundCave), "GeneratePostElevationFertility"),
                postfix: Mine(nameof(AfterWorker)));
            probe.Patch(AccessTools.Method(typeof(TileMutatorWorker_Caves), "GeneratePostTerrain"),
                postfix: Mine(nameof(AfterPostTerrain)));
            foreach (var step in new[] { typeof(GenStep_ElevationFertility), typeof(GenStep_RocksFromGrid), typeof(GenStep_Terrain) })
                probe.Patch(AccessTools.Method(step, "Generate"), postfix: Mine(nameof(AfterFloorStep)));
            probe.Patch(AccessTools.Method(typeof(GenStep_RocksFromGrid), "Generate"), postfix: Mine(nameof(AfterRocks)));
            probe.Patch(AccessTools.Method(typeof(GenStep_ScatterLumpsMineable), "ScatterAt"), postfix: Mine(nameof(AfterLump)));
            probe.Patch(AccessTools.Method(typeof(GenStep_ScatterLumpsMineable), "ChooseThingDef"), postfix: Mine(nameof(PickBadOre)));
            probe.Patch(AccessTools.Method(typeof(GenStep_ScatterRuinsSimple), "ScatterAt"), Mine(nameof(BeforeRuin)), Mine(nameof(AfterRuin)));
            probe.Patch(AccessTools.Method(typeof(SketchGen), "Generate"), Mine(nameof(BeforeSketch)));
            probe.Patch(AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABUpperOre"), "Scatter"), Mine(nameof(BeforeUpperOre)));
            probe.Patch(AccessTools.Method(typeof(GenStep_ElevationFertility), "Generate"), postfix: Mine(nameof(ShapeFloor)));
            var profile = DefDatabase<ABBasementBiomeDef>.AllDefs.FirstOrDefault(d => d.biome?.defName == Choice(c));
            foreach (var def in new[] { profile?.formations, profile?.additionalFormations }.Where(d => d != null).Distinct())
                probe.Patch(AccessTools.Method(def.genStep.GetType(), "Generate"), postfix: Mine(nameof(AfterStep)));
            base.Setup(c);
            var bands = ABBands.CompOf(c.Map);
            strays = Enumerable.Range(0, bands.surfaceBand).SelectMany(i => bands.RectOfBand(i).Cells)
                .Select(x => x.GetPlant(c.Map)?.def).Where(d => d != null && bands.basementBiome?.AllWildPlants.Contains(d) == false)
                .Select(d => d.defName).Distinct().ToList();
        }
        finally
        {
            probe.UnpatchAll(probe.Id);
            sizes(RuinStep) = vanillaSizes;
            foreach (var def in added)
                generator.genSteps.Remove(def);
        }
    }
}

public class StandInStep : GenStep
{
    public override int SeedPart => 384001;
    public override void Generate(Map map, GenStepParams parms) { }
}

public class StandInScatter : GenStep_ScatterThings
{
    public override int SeedPart => 384002;
    public override void Generate(Map map, GenStepParams parms) { }
}

public sealed class BasementGenerationScenario : Rwtf.Scenario
{
    public override string Id => "aasb.basement-generation";
    public override string Intent => "Basements are vanilla underground floors, confined to themselves";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override FixtureProvider Fixture => new BasementGenerationFixture();
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };

    public override KnownGameError[] KnownGameErrors => new[]
    {
        new KnownGameError("test-terrain-step", "The test makes this step throw", "Error", "BasementGenerationFixture.ThrowInTerrain")
        {
            ExceptionType = "System.InvalidOperationException",
            MessagePrefix = "[As above, So below] Error in basement GenStep: System.InvalidOperationException: test: terrain step throws",
        },
        new KnownGameError("test-bad-ore", "The test makes this step pick an ore that is no building", "Error",
            "RimWorld.GenStep_ScatterLumpsMineable.ScatterAt")
        {
            ExceptionType = "System.NullReferenceException",
            MessagePrefix = "[As above, So below] Error in upper floor ore: System.NullReferenceException",
        },
    };

    private const int MinCaveSize = 2000;      // TileMutatorWorker_UndergroundCave.MinCaveSize
    private const float PocketsPer10k = 10f;   // Underground_RocksFromGrid.overrideBlotchesPer10kCells
    private const int EdgeMargin = 5;          // GenStep_Scatterer.TryFindScatterCell
    private const float PocketSpacing = 5f;    // GenStep_ScatterLumpsMineable.Generate

    private static Dictionary<int, int> signatures;

    private static readonly AccessTools.FieldRef<Thing, bool> Revealed = AccessTools.FieldRefAccess<Thing, bool>("beenRevealed");
    private static bool Rock(Map m, IntVec3 c) => c.GetEdifice(m)?.def.building?.isNaturalRock == true;
    private static bool Ore(Map m, IntVec3 c) => c.GetEdifice(m)?.def.building?.isResourceRock == true;

    private static Dictionary<int, int> Signatures(Map m)
    {
        var b = ABBands.CompOf(m);
        return Enumerable.Range(0, b.bandCount).ToDictionary(i => i - b.surfaceBand,
            i => b.RectOfBand(i).Cells.Aggregate(0, (hash, c) => BasementGenerationFixture.Cell(hash, m, c)));
    }

    public override void Assert(Context c)
    {
        Map m = c.Map;
        var b = ABBands.CompOf(m);
        string choice = BasementGenerationFixture.Choice(c);
        bool none = choice == "None", vanilla = choice == "Vanilla", shaped = c.Parameter("shape", "0") == "1";
        var fx = BasementGenerationFixture.problems;

        c.Event("gl-biomes-before", BasementGenerationFixture.glBiomes);
        c.Check("every basement was made", BasementGenerationFixture.basementsMade == b.surfaceBand,
            BasementGenerationFixture.basementsMade);
        c.Check("nothing outside a floor changed and the ground's generator state came back", fx.Count == 0, fx);
        int throws = b.surfaceBand + (BasementGenerationFixture.Throws(c) ? 1 : 0);
        c.Check("a throwing step left the ground's generator state in place on every basement",
            BasementGenerationFixture.throwsSeen == throws && BasementGenerationFixture.throwsRestored == b.surfaceBand,
            new { BasementGenerationFixture.throwsSeen, BasementGenerationFixture.throwsRestored });
        c.Check("every basement step was told of its own floor's tile only", BasementGenerationFixture.stepsChecked >= b.surfaceBand,
            BasementGenerationFixture.stepsChecked);
        c.Check("no cave cell lies outside its floor", BasementGenerationFixture.cavesOutside.Count > 0
            && BasementGenerationFixture.cavesOutside.All(n => n == 0), BasementGenerationFixture.cavesOutside);
        c.Check("vanilla's cave worker runs once per basement unless the choice or a biome mod rules it out",
            BasementGenerationFixture.workerRunsPerFloor.All(n => n == (vanilla || BasementGenerationFixture.StandIn(c) && !shaped ? 1 : 0)),
            BasementGenerationFixture.workerRunsPerFloor);

        // Vanilla's own arithmetic for one floor.
        float per10k = PocketsPer10k * (m.IsStartingMap ? 1f : Find.Storyteller.difficulty.nomadicMineableResourcesFactor);
        // Biomes! Core replaces the rock step on its cavern biomes: 15 on a mountainous tile, on any map.
        if (choice.StartsWith("BMT_"))
            per10k = 15f;
        int expected = GenStep_Scatterer.CountFromPer10kCells(per10k, m);
        for (int i = 0; i < b.surfaceBand; i++)
        {
            int floor = i - b.surfaceBand;
            CellRect r = b.RectOfBand(i);
            var mine = BasementGenerationFixture.pockets.Where(p => p.floor == r).ToList();
            var ore = r.Cells.Where(x => Ore(m, x)).ToList();
            var cave = BasementGenerationFixture.caves[r];
            var open = r.Cells.Where(x => x.Walkable(m)).ToList();
            var biome = m.BiomeAt(r.CenterCell);
            c.Event("basement", new { floor, biome = biome.defName, pockets = mine.Count, expected, ore = ore.Count, cave = cave.Count,
                open = open.Count, rock = r.Cells.Count(x => Rock(m, x)),
                unsupported = open.Count(x => x.Roofed(m) && !RoofCollapseUtility.WithinRangeOfRoofHolder(x, m)),
                plants = r.Cells.Count(x => x.GetPlant(m) != null) });
            // A biome mod's cavern leaves less rock to find a spot in, so only solid ground guarantees the full count.
            c.Check("basement " + floor + " has vanilla's pocket count", mine.Count <= expected
                && mine.Count >= Mathf.FloorToInt(expected * (none || vanilla ? 0.95f : 0.6f)), new { mine.Count, expected });
            bool spaced = true;
            for (int p = 0; p < mine.Count; p++)
                for (int q = p + 1; q < mine.Count; q++)
                    spaced &= (mine[p].spot - mine[q].spot).LengthHorizontalSquared > PocketSpacing * PocketSpacing;
            c.Check("basement " + floor + " keeps vanilla's pocket spacing", spaced);
            c.Check("basement " + floor + " keeps vanilla's edge margin", mine.All(p => r.ContractedBy(EdgeMargin).Contains(p.spot)));
            var lumps = new HashSet<IntVec3>(mine.SelectMany(p => p.cells));
            c.Check("basement " + floor + " ore comes only from vanilla's lumps, on this floor",
                ore.Count > 0 && ore.All(lumps.Contains) && lumps.All(r.Contains), new { ore = ore.Count, lumps = lumps.Count });
            if (!BasementGenerationFixture.OreIgnoresCaves)
                c.Check("basement " + floor + " has no ore on a cave cell", !cave.Any(x => Ore(m, x)) && !lumps.Overlaps(cave));
            c.Check("basement " + floor + " is fully under natural roof", r.Cells.All(x => x.GetRoof(m)?.isNatural == true));
            c.Check("basement " + floor + " has no open air", r.Cells.All(x => x.GetTerrain(m).defName != "AB_OpenAir"));
            var ruins = BasementGenerationFixture.ruins.Where(u => u.floor == r).ToList();
            bool big = c.Parameter("ruins", "") == "big";
            // Vanilla tries 2 to 3 per 10,000 cells and stops early only when it finds no free spot.
            int most = GenStep_Scatterer.CountFromPer10kCells(3f, m), least = GenStep_Scatterer.CountFromPer10kCells(2f, m);
            c.Event("ruins", new { floor, tried = ruins.Count, least, most, built = ruins.Select(u => u.built),
                pastEdge = ruins.Count(u => !u.wanted.FullyContainedWithin(r)) });
            c.Check("basement " + floor + " has vanilla's number of ruins", none ? ruins.Count == 0
                : ruins.Count <= most && ruins.Count >= (big ? 1 : least), new { ruins.Count, least, most });
            c.Check("basement " + floor + " sizes its ruins to fit the floor", ruins.All(u =>
            {
                CellRect fits = u.wanted;
                fits.ClipInsideRect(r);
                return u.size.x == fits.Width && u.size.z == fits.Height;
            }), ruins.Select(u => new { wanted = u.wanted.ToString(), size = u.size.ToString() }));
            // Vanilla picks spots at least 5 cells from the map edge.
            c.Check("basement " + floor + " keeps vanilla's edge distance for ruins", ruins.All(u => r.ContractedBy(5).Contains(u.spot)),
                ruins.Select(u => u.spot.ToString()));
            c.Check("basement " + floor + " has its ruins built", none || ruins.Any(u => u.built > 0), ruins.Select(u => u.built));
            c.Check("basement " + floor + " keeps the rock at its edge around ruins", ruins.All(u => u.clearedAtEdge == 0));
            c.Check("basement " + floor + " is still hidden", r.Cells.All(x => x.Fogged(m)), r.Cells.Count(x => !x.Fogged(m)));
            int seen = r.Cells.Count(x => Rock(m, x) && Revealed(x.GetEdifice(m)));
            c.Check("basement " + floor + " has no rock marked as revealed", seen == 0, seen);
            if (none)
                c.Check("basement " + floor + " is solid rock", cave.Count == 0 && r.Cells.All(x => Rock(m, x)));
            else if (vanilla)
            {
                c.Check("basement " + floor + " has a vanilla-sized cave", cave.Count >= MinCaveSize, cave.Count);
                var left = new HashSet<IntVec3>(cave);
                var queue = new Queue<IntVec3>();
                queue.Enqueue(cave.First());
                left.Remove(queue.Peek());
                while (queue.Count > 0)
                {
                    var x = queue.Dequeue();
                    foreach (var d in GenAdj.CardinalDirections)
                        if (left.Remove(x + d))
                            queue.Enqueue(x + d);
                }
                c.Check("basement " + floor + " is one connected cave", left.Count == 0, left.Count);
            }
            else
                Decorations(c, m, b, i);
            if (choice.StartsWith("BMT_"))
                Plants(c, m, r, floor, biome);
        }

        // ScatterAt checks each part of a ruin in a compiler-made method, which a game update may rename.
        var parts = typeof(GenStep_ScatterRuinsSimple).GetNestedTypes(AccessTools.all).SelectMany(AccessTools.GetDeclaredMethods)
            .Where(x => PatchProcessor.GetOriginalInstructions(x).Any(i => i.operand is MethodInfo call && call.Name == "InBounds")).ToList();
        c.Check("the ruin step's part check stops at the floor's edge", parts.Count > 0 && parts.All(x =>
            Harmony.GetPatchInfo(x)?.Transpilers.Any(t => t.PatchMethod.DeclaringType.Name == "Patch_VanillaBounds_ABFloorEdge") == true),
            parts.Select(x => x.Name));
        if (c.Parameter("ruins", "") == "big")
            c.Check("a ruin was wide enough to reach the next floor", BasementGenerationFixture.ruins.Any(u =>
                Enumerable.Range(0, b.bandCount).Any(i => b.RectOfBand(i) != u.floor && b.RectOfBand(i).Overlaps(u.wanted))));

        for (int i = b.surfaceBand + 1; i < b.bandCount; i++)
        {
            CellRect r = b.RectOfBand(i);
            var walls = new HashSet<IntVec3>(BasementGenerationFixture.upperWalls.TryGetValue(i, out var w) ? w : new List<IntVec3>());
            var ore = r.Cells.Where(x => Ore(m, x)).ToList();
            var mine = BasementGenerationFixture.pockets.Where(p => p.floor == r && p.upper).ToList();
            float share = walls.Count == 0 ? 0f : (float)ore.Count / walls.Count;
            int target = Mathf.RoundToInt(walls.Count * BasementGenerationFixture.groundShare);
            // The last lump may finish past the target. It cannot add more than its own cells.
            int overshoot = mine.Count == 0 ? 0 : mine.Max(p => p.cells.Count);
            c.Event("upper-ore", new { floor = i - b.surfaceBand, rock = walls.Count, ore = ore.Count, target, share, BasementGenerationFixture.groundShare, pockets = mine.Count });
            c.Check("upper floor " + (i - b.surfaceBand) + " has rock to hold ore", walls.Count > 0 && target > 0);
            c.Check("upper floor " + (i - b.surfaceBand) + " was made in one pass",
                BasementGenerationFixture.upperOreRuns.TryGetValue(i, out int runs) && runs == 1, runs);
            if (BasementGenerationFixture.BadOre(c) && i == b.surfaceBand + 1)
            {
                c.Check("the bad ore pick ended this floor's ore and left its rock", BasementGenerationFixture.badPicks == 1
                    && ore.Count == 0 && walls.All(x => Rock(m, x)), new { BasementGenerationFixture.badPicks, ore = ore.Count });
                continue;
            }
            c.Check("upper floor " + (i - b.surfaceBand) + " matches the ground's ore share", ore.Count >= target * 0.8f
                && ore.Count <= target + overshoot, new { ore = ore.Count, target, overshoot });
            c.Check("upper floor " + (i - b.surfaceBand) + " has ore only where it had rock", ore.All(walls.Contains));
        }

        var gutter = m.AllCells.Where(x => !Enumerable.Range(0, b.bandCount).Any(i => b.RectOfBand(i).Contains(x))).ToList();
        c.Check("the gaps between floors stay empty open air", gutter.Count > 0 && gutter.All(x => x.GetEdifice(m) == null
            && x.GetRoof(m) == null && x.GetTerrain(m).defName == "AB_OpenAir"), gutter.Count);
        c.Check("the finished map is an ordinary map of the ground's biome again", !m.info.isPocketMap && m.pocketTileInfo == null
            && m.Biome == Find.WorldGrid[m.Tile].PrimaryBiome && m.generatorDef == m.Parent.MapGeneratorDef
            && m.Center == new IntVec3(m.Size.x / 2, 0, m.Size.z / 2) && !BasementGenerationFixture.ScopeActive);
        signatures = Signatures(m);
    }

    private static void Decorations(Context c, Map m, ABBandMap b, int band)
    {
        CellRect r = b.RectOfBand(band);
        var profile = DefDatabase<ABBasementBiomeDef>.AllDefs.First(d => d.biome == b.basementBiome);
        var here = BasementGenerationFixture.steps.Where(s => s.floor == r).ToList();
        foreach (var def in new[] { profile.formations, profile.additionalFormations }.Where(d => d != null))
        {
            var runs = here.Where(s => s.def == def.defName).ToList();
            c.Check("basement " + (band - b.surfaceBand) + " ran " + def.defName + " exactly once, in its own biome and centre",
                runs.Count == 1 && runs[0].biome == b.basementBiome.defName && runs[0].centred && runs[0].ownRocks,
                runs.Select(s => new { s.biome, s.centred, s.ownRocks }));
        }
    }

    // Vanilla's plant step fills a map to about the number of plants it wants. A native cavern map of these biomes gets
    // 85% to 98%.
    private static void Plants(Context c, Map m, CellRect r, int floor, BiomeDef biome)
    {
        var plants = r.Cells.Select(x => x.GetPlant(m)).Where(x => x != null).ToList();
        float desired = 0f;
        foreach (IntVec3 x in r)
        {
            float fertility = m.fertilityGrid.FertilityAt(x);
            if (x.GetEdifice(m) == null)
                desired += Mathf.Min(fertility * 0.5f * fertility * biome.plantDensity, 1f);
        }
        c.Event("plants", new { floor, plants = plants.Count, desired });
        c.Check("basement " + floor + " is planted to its biome's own density", plants.Count > desired * 0.7f
            && plants.Count < desired * 1.1f, new { plants = plants.Count, desired });
        c.Check("basement " + floor + " was generated with only its biome's plants", BasementGenerationFixture.strays.Count == 0,
            BasementGenerationFixture.strays);
    }

    public override void AfterReload(Context c)
    {
        var now = Signatures(c.Map);
        c.Check("terrain, roof, rock and ore of every floor survive a save and reload",
            signatures != null && now.Count == signatures.Count && now.All(p => signatures[p.Key] == p.Value), new { signatures, now });
        c.Check("the reloaded map keeps its basement biome and is no pocket map",
            !c.Map.info.isPocketMap && (ABBands.CompOf(c.Map).basementBiome?.defName ?? "") == (BasementGenerationFixture.Choice(c) is string s
                && s != "Vanilla" && s != "None" ? s : ""));
    }
}

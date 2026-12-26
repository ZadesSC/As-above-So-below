using System;
using System.Collections.Generic;
using System.Linq;
using AsAboveSoBelow;
using HarmonyLib;
using RimWorld;
using Rwtf;
using UnityEngine;
using Verse;

// Issue #384, phase 3: wild plants and rock chunks per floor. Build with Issue101Generation.cs (same pinned world and
// host config, contract id aasb-issue101-generation).
//
//   aasb.floor-plants  Generates one real stacked colony and checks that every floor holds about the plants vanilla wants
//                      for that floor alone, after generation and again after all plants are removed and the wild plant
//                      spawner has run for some days; that a cavern floor regrows only its own biome's plants; that
//                      the ground is not planted more densely beside another floor than in its middle; that
//                      vanilla's chunk step is shown each floor's own rock; and that all of it survives a reload.
//
// Parameters: those of Issue101Generation.cs. Plants grow back for "days" (default 40).
// Cases: Desert Flat tile 42 and Desert Mountainous tile 259, whose biome is compared with the count for the whole map;
//   TemperateForest Flat tile any, for the ground's edges, also with width=250 where they fall on a region's edge;
//   TemperateForest Mountainous tile 13; the same tile with basement BMT_FungalForest and the Biomes! mods, days=10.
//   Build with BasementGeneration.cs too for the Biomes! case: it keeps their animals off the framework's own map.
public sealed class FloorPlantsFixture : Issue101Fixture
{
    internal static readonly List<string> problems = new List<string>();
    internal static readonly List<int> chunkFloors = new List<int>();
    internal static Dictionary<int, int> generated;
    internal static int regionsSearched, regionsOffGround;
    internal static List<(string strip, int plants, float wanted)> groundStrips;
    private static object elevationBefore;
    private static readonly HashSet<(Map map, CellRect region)> searched = new HashSet<(Map map, CellRect region)>();
    private static bool plantingGround;

    private static void BeforePlants(Map map) => plantingGround = !ABBands.CompOf(map).Banded;
    private static void AfterPlants() => plantingGround = false;

    // Notes every region the plant spawner counts while it plants the ground.
    private static void BeforeSearch(Map map, ref RegionProcessor regionProcessor)
    {
        if (!plantingGround)
            return;
        RegionProcessor vanilla = regionProcessor;
        regionProcessor = region =>
        {
            searched.Add((map, region.extentsClose));
            return vanilla(region);
        };
    }

    private static ABBandMap DressedFloor(Map map, out int band)
    {
        band = -1;
        var bands = ABBands.CompOf(map);
        if (!Dressing())
            return null;
        var scope = AccessTools.TypeByName("AsAboveSoBelow.ABBandScope");
        band = bands.BandOf(((CellRect)AccessTools.Property(scope, "Rect").GetValue(null)).CenterCell);
        return bands;
    }

    internal static bool IsChunk(Thing t) => t.def.thingCategories?.Contains(ThingCategoryDefOf.StoneChunks) == true;
    internal static bool Rock(Map m, IntVec3 c) => c.GetEdifice(m)?.def.building?.isNaturalRock == true;

    private static void BeforeChunks(Map map)
    {
        var bands = DressedFloor(map, out int band);
        if (bands == null)
        {
            elevationBefore = MapGenerator.Elevation;
            return;
        }
        chunkFloors.Add(band - bands.surfaceBand);
        CellRect floor = bands.RectOfBand(band);
        int early = floor.Cells.Count(c => c.GetThingList(map).Any(IsChunk));
        if (early > 0)
            problems.Add("floor " + (band - bands.surfaceBand) + " had " + early + " chunks before vanilla's step");
        if (band < bands.surfaceBand)
        {
            if (!map.generatorDef.isUnderground)
                problems.Add("basement " + (band - bands.surfaceBand) + " is not underground to the chunk step");
            return;
        }
        int wrong = floor.Cells.Count(c => MapGenerator.Elevation[c] >= 0.55f != Rock(map, c));
        if (wrong > 0)
            problems.Add("floor " + (band - bands.surfaceBand) + ": elevation disagrees with the rock on " + wrong + " cells");
    }

    private static void AfterCarve()
    {
        if (!ReferenceEquals(MapGenerator.Elevation, elevationBefore))
            problems.Add("the ground's elevation grid did not come back");
    }

    public override void Setup(Context c)
    {
        problems.Clear();
        chunkFloors.Clear();
        searched.Clear();
        var probe = new Harmony("aasb.test.floor-plants");
        try
        {
            probe.Patch(AccessTools.Method(typeof(GenStep_RockChunks), "Generate"),
                new HarmonyMethod(typeof(FloorPlantsFixture), nameof(BeforeChunks)));
            probe.Patch(AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABBandDressing"), "Dress"),
                postfix: new HarmonyMethod(typeof(FloorPlantsFixture), nameof(AfterCarve)));
            probe.Patch(AccessTools.Method(typeof(GenStep_Plants), "Generate"),
                new HarmonyMethod(typeof(FloorPlantsFixture), nameof(BeforePlants)),
                finalizer: new HarmonyMethod(typeof(FloorPlantsFixture), nameof(AfterPlants)));
            probe.Patch(AccessTools.Method(typeof(RegionTraverser), "BreadthFirstTraverse", new[] { typeof(IntVec3), typeof(Map),
                    typeof(RegionEntryPredicate), typeof(RegionProcessor), typeof(int), typeof(RegionType) }),
                new HarmonyMethod(typeof(FloorPlantsFixture), nameof(BeforeSearch)));
            base.Setup(c);
            CellRect ground = ABBands.CompOf(c.Map).RectOfBand(ABBands.CompOf(c.Map).surfaceBand);
            // The framework's own small map is planted too.
            var here = searched.Where(s => s.map == c.Map).Select(s => s.region).ToList();
            regionsSearched = here.Count;
            regionsOffGround = here.Count(r => !r.Overlaps(ground));
            c.Event("regions-searched", new { regionsSearched, regionsOffGround });
            generated = FloorPlantsScenario.Plants(c.Map).ToDictionary(p => p.Key, p => p.Value.Count);
            groundStrips = FloorPlantsScenario.GroundStrips(c.Map);
        }
        finally
        {
            probe.UnpatchAll(probe.Id);
            searched.Clear();
        }
    }
}

public sealed class FloorPlantsScenario : Rwtf.Scenario
{
    public override string Id => "aasb.floor-plants";
    public override string Intent => "Every floor holds the wild plants and rock chunks vanilla gives a map like it";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override FixtureProvider Fixture => new FloorPlantsFixture();
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };

    private static Dictionary<int, int> progress;

    internal static Dictionary<int, List<Plant>> Plants(Map m)
    {
        var b = ABBands.CompOf(m);
        var all = Enumerable.Range(0, b.bandCount).ToDictionary(i => i - b.surfaceBand, i => new List<Plant>());
        foreach (Plant p in m.listerThings.ThingsInGroup(ThingRequestGroup.NonStumpPlant))
            all[b.LevelOf(p.Position)].Add(p);
        return all;
    }

    // Vanilla's arithmetic (GetDesiredPlantsCountAt) with the floor's own biome.
    private static float Wanted(Map m, int level) =>
        Wanted(m, level, ABBands.CompOf(m).RectOfBand(ABBands.CompOf(m).BandForLevel(level)));

    private static float Wanted(Map m, int level, CellRect cells)
    {
        float wanted = 0f, factor = level < 0 ? 1f : m.TileInfo.PlantDensityFactor;
        foreach (IntVec3 x in cells)
        {
            float fertility = m.fertilityGrid.FertilityAt(x);
            wanted += Mathf.Min(fertility * (x.GetRoof(m)?.isNatural == true ? 0.5f : 1f) * fertility
                * m.BiomeAt(x).plantDensity * factor, 1f);
        }
        return wanted;
    }

    // The ground's outer rows beside another floor, within vanilla's 20 cell search, and the ground between them.
    internal static List<(string strip, int plants, float wanted)> GroundStrips(Map m)
    {
        const int rows = 20;
        var b = ABBands.CompOf(m);
        CellRect ground = b.RectOfBand(b.surfaceBand);
        var strips = new List<(string strip, CellRect cells)>();
        CellRect rest = ground;
        if (b.surfaceBand > 0)
        {
            strips.Add(("south", new CellRect(ground.minX, ground.minZ, ground.Width, rows)));
            rest.minZ += rows;
        }
        if (b.surfaceBand + 1 < b.bandCount)
        {
            strips.Add(("north", new CellRect(ground.minX, ground.maxZ - rows + 1, ground.Width, rows)));
            rest.maxZ -= rows;
        }
        strips.Add(("middle", rest));
        // The Biomes! mods put cavern plants on bare rock themselves. Vanilla wants none there.
        List<Plant> plants = Plants(m)[0].Where(p => m.fertilityGrid.FertilityAt(p.Position) > 0f).ToList();
        return strips.Select(s => (s.strip, plants.Count(p => s.cells.Contains(p.Position)), Wanted(m, 0, s.cells))).ToList();
    }

    private static void CheckGroundStrips(Context c)
    {
        var strips = FloorPlantsFixture.groundStrips;
        c.Event("ground-strips", strips.Select(s => new { s.strip, s.plants, s.wanted }).ToList());
        c.Check("planting the ground counts no region of another floor", FloorPlantsFixture.regionsSearched > 0
            && FloorPlantsFixture.regionsOffGround == 0, new { FloorPlantsFixture.regionsSearched, FloorPlantsFixture.regionsOffGround });
        if (!c.Map.Biome.wildPlantsCareAboutLocalFertility)
            return;
        var middle = strips.Single(s => s.strip == "middle");
        foreach (var s in strips.Where(s => s.strip != "middle"))
            c.Check("the ground's " + s.strip + " edge is not planted more densely than its middle",
                s.plants <= s.wanted * middle.plants / Mathf.Max(middle.wanted, 1f) * 1.3f + 10f, new { s.plants, s.wanted, middlePlants = middle.plants, middleWanted = middle.wanted });
    }

    private static void Regrow(Map m, int days)
    {
        DebugSettings.fastEcologyRegrowRateOnly = true;
        try
        {
            for (int i = 0; i < days * GenDate.TicksPerDay / 2000; i++)
                m.wildPlantSpawner.WildPlantSpawnerTick();
        }
        finally
        {
            DebugSettings.fastEcologyRegrowRateOnly = false;
        }
    }

    private static void CheckCounts(Context c, string stage, Dictionary<int, int> have, float least)
    {
        foreach (var floor in have)
        {
            float wanted = Wanted(c.Map, floor.Key);
            c.Event("floor-plants", new { stage, floor = floor.Key, plants = floor.Value, wanted });
            // Tiny floors stop at the first plant over. Biomes without local counting stop exactly at the wanted number.
            bool whole = !c.Map.BiomeAt(ABBands.CompOf(c.Map).RectOfBand(ABBands.CompOf(c.Map).BandForLevel(floor.Key)).CenterCell)
                .wildPlantsCareAboutLocalFertility;
            c.Check("floor " + floor.Key + " does not exceed the plants vanilla wants there " + stage,
                floor.Value <= (whole ? wanted + 2f : wanted * 1.25f + 25f), new { floor.Value, wanted });
            // Vanilla's cave plants take 130 days to grow back, so a normal basement is only checked for too many.
            if (floor.Key >= 0 || ABBands.CompOf(c.Map).basementBiome != null)
                c.Check("floor " + floor.Key + " is planted " + stage, floor.Value >= wanted * least - 2f, new { floor.Value, wanted });
        }
    }

    private static Dictionary<int, int> Progress(Map m)
    {
        var plants = AccessTools.Field(typeof(ABBandMap), "floorPlants")?.GetValue(ABBands.CompOf(m));
        if (plants == null)
            return null;
        var list = (List<WildPlantSpawner>)AccessTools.Field(plants.GetType(), "spawners").GetValue(plants);
        var cycle = AccessTools.Field(typeof(WildPlantSpawner), "cycleIndex");
        return Enumerable.Range(0, list.Count).ToDictionary(i => i, i => (int)cycle.GetValue(list[i] ?? m.wildPlantSpawner));
    }

    // A cluster plant on the ground's first or last row must not count as near the next floor's edge.
    private static void CheckClusters(Context c)
    {
        Map m = c.Map;
        var b = ABBands.CompOf(m);
        var plants = AccessTools.Field(typeof(ABBandMap), "floorPlants").GetValue(b);
        var list = (List<WildPlantSpawner>)AccessTools.Field(plants.GetType(), "spawners").GetValue(plants);
        var near = AccessTools.Method(typeof(WildPlantSpawner), "CalculateDistancesToNearbyClusters");
        var found = AccessTools.Field(typeof(WildPlantSpawner), "distanceSqToNearbyClusters");
        ThingDef def = DefDatabase<ThingDef>.AllDefs.First(d => d.plant?.GrowsInClusters == true);
        CellRect ground = b.RectOfBand(b.surfaceBand);
        int asked = 0;
        foreach (int other in new[] { b.surfaceBand - 1, b.surfaceBand + 1 }.Where(i => i >= 0 && i < b.bandCount))
        {
            bool below = other < b.surfaceBand;
            CellRect floor = b.RectOfBand(other);
            foreach (Plant p in m.listerThings.ThingsInGroup(ThingRequestGroup.Plant).Cast<Plant>().Where(p => p.def.plant.GrowsInClusters).ToList())
                p.Destroy();
            var row = ground.Cells.Where(x => x.z == (below ? ground.minZ : ground.maxZ) && x.Standable(m)).ToList();
            if (row.Count == 0)
                continue;
            IntVec3 at = row[0];
            var edge = new IntVec3(at.x, 0, below ? floor.maxZ : floor.minZ);
            if (GenRadial.NumCellsInRadius(m.BiomeAt(edge).MaxWildAndCavePlantsClusterRadius * 2)
                <= GenRadial.NumCellsInRadius(Mathf.Abs(at.z - edge.z)))
                continue;
            GenSpawn.Spawn(def, at, m);
            asked++;
            bool Sees(WildPlantSpawner spawner, IntVec3 cell)
            {
                near.Invoke(spawner, new object[] { cell });
                return ((Dictionary<ThingDef, float>)found.GetValue(null)).ContainsKey(def);
            }
            c.Check("floor " + (other - b.surfaceBand) + " does not count the ground's plants as clusters",
                Sees(m.wildPlantSpawner, at) && !Sees(list[other], edge), new { at = at.ToString(), edge = edge.ToString() });
        }
        c.Check("a cluster search reached another floor", asked > 0, asked);
    }

    // Turning the setting off gives upper floors another biome, and with it other plants.
    private static void CheckSkySetting(Context c)
    {
        Map m = c.Map;
        var b = ABBands.CompOf(m);
        if (b.surfaceBand + 1 >= b.bandCount)
            return;
        bool old = ABMod.Settings.skyBiomeInherit;
        Dictionary<ThingDef, float> Weights()
        {
            m.wildPlantSpawner.WildPlantSpawnerTick();
            var plants = AccessTools.Field(typeof(ABBandMap), "floorPlants").GetValue(b);
            var list = (List<WildPlantSpawner>)AccessTools.Field(plants.GetType(), "spawners").GetValue(plants);
            AccessTools.Method(typeof(WildPlantSpawner), "CachePlantCommonalitiesIfShould").Invoke(list[b.surfaceBand + 1], null);
            return new Dictionary<ThingDef, float>((Dictionary<ThingDef, float>)AccessTools.Field(typeof(WildPlantSpawner),
                "cachedPlantCommonalities").GetValue(list[b.surfaceBand + 1]));
        }
        try
        {
            ABMod.Settings.skyBiomeInherit = true;
            Weights();
            ABMod.Settings.skyBiomeInherit = false;
            var sky = Weights();
            BiomeDef biome = m.BiomeAt(b.RectOfBand(b.surfaceBand + 1).CenterCell);
            c.Check("the upper floor uses its new biome's plants once the setting changes", biome != m.Biome
                && biome.AllWildPlants.Where(p => biome.CommonalityOfPlant(p) > 0f).All(p => sky.TryGetValue(p, out float w) && w > 0f),
                new { biome = biome.defName, sky = sky.ToDictionary(x => x.Key.defName, x => x.Value) });
        }
        finally
        {
            ABMod.Settings.skyBiomeInherit = old;
        }
    }

    // The per-floor counts are kept up to date by plant spawns and despawns.
    private static void CheckKeptCounts(Context c, string stage)
    {
        var plants = AccessTools.Field(typeof(ABBandMap), "floorPlants")?.GetValue(ABBands.CompOf(c.Map));
        var kept = plants == null ? null : (int[])AccessTools.Field(plants.GetType(), "countAll").GetValue(plants);
        var real = Plants(c.Map).OrderBy(p => p.Key).Select(p => p.Value.Count).ToArray();
        c.Check("the kept plant counts match the map " + stage, kept != null && kept.SequenceEqual(real), new { kept, real });
    }

    public override void Assert(Context c)
    {
        Map m = c.Map;
        var b = ABBands.CompOf(m);
        c.Check("vanilla's chunk step sees every floor's own rock", FloorPlantsFixture.problems.Count == 0,
            FloorPlantsFixture.problems);
        c.Check("vanilla's chunk step runs once on every other floor", FloorPlantsFixture.chunkFloors.OrderBy(x => x)
            .SequenceEqual(Enumerable.Range(-b.surfaceBand, b.bandCount).Where(x => x != 0)), FloorPlantsFixture.chunkFloors);
        var chunks = m.listerThings.AllThings.Where(FloorPlantsFixture.IsChunk).ToList();
        c.Event("chunks", chunks.GroupBy(t => b.LevelOf(t.Position)).ToDictionary(g => g.Key, g => g.Count()));
        c.Check("no chunk lies in open air or a gap", chunks.All(t => !b.InGutter(t.Position)
            && t.Position.GetTerrain(m) != ABDefOf.AB_OpenAir));

        CheckCounts(c, "after generation", FloorPlantsFixture.generated, 0.5f);
        CheckGroundStrips(c);
        foreach (Plant p in Plants(m).Values.SelectMany(x => x).ToList())
            p.Destroy();
        Regrow(m, int.Parse(c.Parameter("days", "40")));
        var now = Plants(m);
        CheckCounts(c, "after growing back", now.ToDictionary(p => p.Key, p => p.Value.Count), 0.4f);
        if (b.basementBiome != null)
            foreach (var floor in now.Where(p => p.Key < 0))
            {
                var strays = floor.Value.Where(p => !b.basementBiome.AllWildPlants.Contains(p.def)).Select(p => p.def.defName).Distinct().ToList();
                c.Check("floor " + floor.Key + " grew back only its own biome's plants", strays.Count == 0, strays);
            }
        CheckKeptCounts(c, "after growing back");
        progress = Progress(m);
    }

    public override void AfterReload(Context c)
    {
        var now = Progress(c.Map);
        int cells = ABBands.CompOf(c.Map).RectOfBand(ABBands.CompOf(c.Map).surfaceBand).Area;
        // A few ticks pass around the reload, and the place goes back to 0 after the last cell.
        c.Check("every floor's plant spawner keeps its place through a reload", progress != null && now != null
            && progress.Values.All(x => x > 0) && now.All(p => (p.Value - progress[p.Key] + cells) % cells < cells / 10),
            new { progress, now, cells });
        Regrow(c.Map, 1);
        CheckCounts(c, "after a reload", Plants(c.Map).ToDictionary(p => p.Key, p => p.Value.Count), 0.4f);
        CheckKeptCounts(c, "after a reload");
        CheckSkySetting(c);
        CheckClusters(c);
    }
}

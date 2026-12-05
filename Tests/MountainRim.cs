using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using AsAboveSoBelow;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Rwtf;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;

// Issue #88 part 1: band dressing must not paint over the upper-floor mountain rim. Standalone rwtf adapter (Harmony +
// this mod); it needs no other test file. Host config: fixtureMode "scenario", fixtureContract mirrors
// MountainRimFixture.Contract.
//
//   aasb.mountain-rim  Generates one real banded colony (1 floor up, 1 down) on an unmodified world tile and counts, on
//                      every upper floor:
//                      - natural ground (any terrain other than AB_OpenAir, AB_WallTop, AB_MountainTop and the
//                        rooftops, AB_RoofSurface and AB_ThinRockRooftop) with a cardinal neighbour in the same floor that shows the floor below
//                        (AB_OpenAir or AB_WallTop). Classify keeps plateau ground behind a ledge of AB_MountainTop,
//                        so this is ground that dressing painted over the rim;
//                      - natural rock under a thick rock roof that does not stand on AB_MountainTop.
//                      Both must be 0. The scenario also checks the map has an upper-floor mountain and that the band
//                      biome has patch makers, so a pass is not vacuous.
//
// Parameters: biome, hilliness, seed (map seed string), width (default 126), tile (optional world tile index; without it
// the first tile of the biome and hilliness is used). The world is new on every launch unless the host config pins it
// with an initialWorldRecipe (rwtf#118), so quote the world seed and tile with any map seed; both are in the
// "world-tile" event. Pinned repro: initialWorldRecipe "finite-no-pawn-v2" (world seed rwtf-finite-no-pawn-v2, Core
// only), TemperateForest, Mountainous, tile 13, seed 71001, width 126.
//
// Media: set parameter "media" to "1" on a --rendered run. The two census checks are then skipped (the counts are still
// in the "rim-census" event), so an unfixed build reaches the reload and takes its screenshots. "shots" lists
// upper-floor camera positions as "x:z:size" separated by ";"; without it the scenario frames the first rim cell it
// found painted over. Screenshots go to the run's output folder.
public sealed class MountainRimFixture : FixtureProvider
{
    public override FixtureContract Contract => new FixtureContract
    {
        Id = "aasb-mountain-rim",
        Version = "1",
        Intent = "Generate a natural banded colony on an unmodified world tile and census its upper-floor mountain rim",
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

    internal static string DressingSummary;

    static int Width(Context c) => int.Parse(c.Parameter("width", "126"));

    public override void Setup(Context c)
    {
        var settings = ABMod.Settings;
        bool old = settings.multiLevel;
        settings.multiLevel = false;
        try
        {
            new MapRecipe { Size = 75, Seed = 65000, Biome = "Desert", Weather = "Clear", Temperature = 21 }.Generate(c);
        }
        finally
        {
            settings.multiLevel = old;
        }
        Map placeholder = c.Map;
        settings.upperLevels = 1;
        settings.lowerLevels = 1;

        var biome = c.Def<BiomeDef>(c.Parameter("biome", "TemperateForest"));
        var wanted = (Hilliness)Enum.Parse(typeof(Hilliness), c.Parameter("hilliness", "Mountainous"));
        int tile = int.Parse(c.Parameter("tile", "-1"));
        if (tile >= 0)
        {
            // A tile index means a specific map only in the pinned world; anywhere else it is a different map.
            string pinned = c.Parameter("worldSeed", "rwtf-finite-no-pawn-v2");
            bool same = Find.World.info.seedString == pinned;
            c.Check("the world is the pinned one for a quoted tile", same,
                new { worldSeed = Find.World.info.seedString, pinned, tile });
            if (!same)
                throw new Unsupported("World seed " + Find.World.info.seedString + " is not the pinned " + pinned);
        }
        else
        {
            for (int i = 0; i < Find.WorldGrid.TilesCount && tile < 0; i++)
            {
                var t = Find.WorldGrid[i];
                if (!t.WaterCovered && t.PrimaryBiome == biome && t.hilliness == wanted && !Find.WorldObjects.AnyWorldObjectAt(i))
                    tile = i;
            }
        }
        if (tile < 0)
            throw new Unsupported("No " + wanted + " " + biome.defName + " tile in this world");
        var st = Find.WorldGrid[tile];
        if (st.PrimaryBiome != biome || st.hilliness != wanted || Find.WorldObjects.AnyWorldObjectAt(tile))
            throw new Unsupported("Tile " + tile + " is " + st.hilliness + " " + st.PrimaryBiome?.defName + ", not " + wanted + " " + biome.defName);
        c.Event("world-tile", new
        {
            worldSeed = Find.World.info.seedString, tile, biome = st.PrimaryBiome.defName, hilliness = st.hilliness.ToString(),
            st.elevation, st.temperature, st.rainfall, st.swampiness,
            mutators = st.Mutators?.Select(m => m.defName).ToArray() ?? new string[0],
            coastal = st.IsCoastal, rivers = st.Rivers?.Count ?? 0, roads = st.Roads?.Count ?? 0,
            activeMods = LoadedModManager.RunningModsListForReading.Select(m => m.PackageId).ToArray(),
        });
        c.ReleaseEnvironment();
        var parent = (MapParent)WorldObjectMaker.MakeWorldObject(WorldObjectDefOf.Settlement);
        parent.Tile = tile;
        parent.SetFaction(Faction.OfPlayer);
        Find.WorldObjects.Add(parent);
        // Daylight for screenshots: day 10, 12:00.
        Find.TickManager.gameStartAbsTick = 10 * GenDate.TicksPerDay + 12 * GenDate.TicksPerHour - Find.TickManager.TicksGame;
        string prior = Find.World.info.seedString;
        string seed = c.Parameter("seed", "71001");
        Find.World.info.seedString = seed;
        Map map;
        try
        {
            map = MapGenerator.GenerateMap(new IntVec3(Width(c), 1, Width(c)), parent, parent.MapGeneratorDef);
        }
        finally
        {
            Find.World.info.seedString = prior;
        }
        DressingSummary = AccessTools.Field(AccessTools.TypeByName("AsAboveSoBelow.ABBandDressing"), "lastSummary")
            ?.GetValue(null) as string;
        c.Event("map-generated", new { worldSeed = prior, tile, seed, size = new[] { map.Size.x, map.Size.z },
            dressing = DressingSummary });
        Current.Game.CurrentMap = map;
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
        bool pass = c.Map.Size.x == Width(c) && bands != null && bands.Banded && bands.bandCount == 3
                    && bands.surfaceBand == 1;
        c.Check("banded generation fixture " + stage, pass);
        c.Event("fixture-validation", new { stage, supported = true, passed = pass, invariants = Contract.Invariants });
    }
}

public sealed class MountainRimScenario : Rwtf.Scenario
{
    public override string Id => "aasb.mountain-rim";
    public override string Intent => "Band dressing leaves the upper-floor mountain rim on AB_MountainTop";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override FixtureProvider Fixture => new MountainRimFixture();
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };

    static IntVec3 firstPainted = IntVec3.Invalid;

    public override void Assert(Context c)
    {
        Map map = c.Map;
        var bands = ABBands.CompOf(map);
        TerrainGrid tg = map.terrainGrid;
        TerrainDef cap = ABDefOf.AB_MountainTop;
        var groundAtDrop = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var rockOffCap = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var skyTerrain = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var groundSamples = new List<string>();
        var rockSamples = new List<string>();
        int groundCells = 0, groundPairs = 0, rockCells = 0, capCells = 0, thickRock = 0, groundAtGutter = 0;
        firstPainted = IntVec3.Invalid;
        for (int band = bands.surfaceBand + 1; band < bands.bandCount; band++)
        {
            CellRect sky = bands.RectOfBand(band);
            foreach (IntVec3 cell in sky.Cells)
            {
                TerrainDef t = tg.TerrainAt(cell);
                skyTerrain.TryGetValue(t.defName, out int n);
                skyTerrain[t.defName] = n + 1;
                if (t == cap)
                    capCells++;
                Building ed = cell.GetEdifice(map);
                RoofDef roof = map.roofGrid.RoofAt(cell);
                if (ed != null && ed.def.building?.isNaturalRock == true && roof != null && roof.isThickRoof)
                {
                    thickRock++;
                    if (t != cap)
                    {
                        rockCells++;
                        rockOffCap.TryGetValue(t.defName, out int r);
                        rockOffCap[t.defName] = r + 1;
                        if (rockSamples.Count < 12)
                            rockSamples.Add(cell + " " + t.defName + " " + ed.def.defName);
                    }
                }
                if (ABBands.ShowsBelow(t) || t == cap || ABBands.IsRooftop(t))
                    continue;
                int pairs = 0;
                for (int d = 0; d < 4; d++)
                {
                    IntVec3 nb = cell + GenAdj.CardinalDirections[d];
                    if (sky.Contains(nb) && ABBands.ShowsBelow(tg.TerrainAt(nb)))
                        pairs++;
                    else if (!sky.Contains(nb) && nb.InBounds(map) && bands.InGutter(nb))
                        groundAtGutter++;
                }
                if (pairs == 0)
                    continue;
                groundCells++;
                groundPairs += pairs;
                groundAtDrop.TryGetValue(t.defName, out int g);
                groundAtDrop[t.defName] = g + 1;
                if (!firstPainted.IsValid)
                    firstPainted = cell;
                if (groundSamples.Count < 12)
                    groundSamples.Add(cell + " " + t.defName);
            }
        }
        BiomeDef biome = map.Biome;
        int patchMakers = biome.terrainPatchMakers?.Count ?? 0;
        c.Event("rim-census", new
        {
            biome = biome.defName, patchMakers, dressing = MountainRimFixture.DressingSummary,
            groundAtDropCells = groundCells, groundAtDropPairs = groundPairs, groundAtDrop, groundSamples,
            thickRock, rockOffCapCells = rockCells, rockOffCap, rockSamples, capCells,
            groundNextToGutter = groundAtGutter, skyTerrain,
        });
        c.Check("the band biome has terrain patch makers, so dressing paints the upper floor", patchMakers > 0,
            new { biome = biome.defName, patchMakers });
        c.Check("the upper floor has a mountain: AB_MountainTop cells and thick-roofed rock", capCells > 0 && thickRock > 0,
            new { capCells, thickRock });
        if (c.Parameter("media", "0") == "1")
        {
            // A failed check ends the case before the reload, so a media run of an unfixed build would take no
            // screenshots. The census above still records the counts.
            c.Event("rim-checks-skipped-for-media", new { groundCells, rockCells });
            return;
        }
        c.Check("no upper-floor natural ground borders a see-through cell", groundCells == 0,
            new { groundCells, groundPairs, groundAtDrop, groundSamples });
        c.Check("all thick-roofed rock on the upper floor stands on AB_MountainTop", rockCells == 0,
            new { rockCells, rockOffCap, rockSamples });
    }

    public override void AfterReload(Context c)
    {
        if (c.Parameter("media", "0") == "1")
            RimShots.Start(c, firstPainted);
    }

    public override void Teardown(Context c) => RimShots.Stop();
}

public static class RimShots
{
    static GameObject host;

    public static void Start(Context c, IntVec3 fallback)
    {
        Map map = c.Map;
        var bands = ABBands.CompOf(map);
        int up = bands.surfaceBand + 1;
        var shots = new List<Shot>();
        string spec = c.Parameter("shots", "");
        foreach (string part in spec.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string[] f = part.Split(':');
            shots.Add(new Shot { centre = new IntVec3(int.Parse(f[0]), 0, int.Parse(f[1])), size = float.Parse(f[2], System.Globalization.CultureInfo.InvariantCulture) });
        }
        if (shots.Count == 0 && fallback.IsValid)
        {
            shots.Add(new Shot { centre = fallback, size = 8f });
            shots.Add(new Shot { centre = fallback, size = 20f });
        }
        for (int i = 0; i < shots.Count; i++)
            shots[i].name = "rim-" + i + "-" + shots[i].centre.x + "-" + shots[i].centre.z + "-" + (int)shots[i].size;
        Run(c, shots);
    }

    public static void Run(Context c, List<Shot> shots)
    {
        Map map = c.Map;
        int up = ABBands.CompOf(map).surfaceBand + 1;
        c.Event("rim-shots", shots.Select(s => new { s.name, centre = s.centre.ToString(), s.size, band = up, s.ui }).ToArray());
        if (shots.Count == 0)
            return;
        ((UIRoot_Play)Find.UIRoot).screenshotMode.Active = true;
        Screen.SetResolution(2560, 1600, FullScreenMode.Windowed);
        Runner.map = map;
        Runner.band = up;
        Runner.output = c.Output;
        Runner.shots = shots;
        host = new GameObject("aasb-mountain-rim-shots");
        UnityEngine.Object.DontDestroyOnLoad(host);
        host.AddComponent<Runner>();
    }

    public static void Stop()
    {
        if (host != null)
            UnityEngine.Object.Destroy(host);
        host = null;
    }

    public sealed class Shot
    {
        public IntVec3 centre;
        public float size;
        public string name;
        public bool ui;
        public Action pre;
    }

    public sealed class Runner : MonoBehaviour
    {
        public static Map map;
        public static int band;
        public static string output;
        public static List<Shot> shots;
        const int Start = 12, Period = 8, Settle = 7;
        int frame;
        static readonly MethodInfo capture = AppDomain.CurrentDomain.GetAssemblies()
            .Select(a => a.GetType("UnityEngine.ScreenCapture", false)).FirstOrDefault(t => t != null)
            ?.GetMethod("CaptureScreenshot", new[] { typeof(string), typeof(int) });

        void Update()
        {
            try
            {
                frame++;
                int i = (frame - Start) / Period, phase = (frame - Start) % Period;
                if (frame < Start || shots == null || i >= shots.Count)
                    return;
                Shot s = shots[i];
                if (phase == 0)
                {
                    ((UIRoot_Play)Find.UIRoot).screenshotMode.Active = !s.ui;
                    s.pre?.Invoke();
                    ABBandView.SetBand(map, band, false);
                }
                if (phase <= Settle)
                    Find.CameraDriver.SetRootPosAndSize(s.centre.ToVector3Shifted(), s.size);
                if (phase == Settle)
                    capture.Invoke(null, new object[] { Path.Combine(output, s.name + ".png"), 1 });
            }
            catch (Exception e)
            {
                Log.Warning("[aasb-mountain-rim] " + e);
                enabled = false;
            }
        }
    }
}

// Issue #68: the three tops of the floor above. Uses MountainRimFixture (same host config and contract).
//
//   aasb.rooftop-kinds  On the generated map, every upper cell over a thin rock roof holds AB_ThinRockRooftop (or open
//                       air where the floor below doesn't project upward), and AB_ThinRockRooftop appears nowhere else.
//                       Then three 3x3 plots on open ground get a built, a thin rock and a thick rock roof: the floor
//                       above must become AB_RoofSurface, AB_ThinRockRooftop and AB_MountainTop. On the thin rock
//                       rooftop a floor slides under and back, a wall can be built, a colonist walks across, the dressing
//                       guard refuses to paint it, and removing or collapsing the roof below opens the cell to open air.
//                       Before the reload one cell is set back to AB_RoofSurface over its thin rock roof, as a save from
//                       before #68 holds it: the reload must keep it, and the next roof change below must derive the
//                       thin rock rooftop. With "media" set to 1 on a --rendered run it photographs the three plots, then
//                       the thin rock rooftop's info card.
public sealed class RooftopKindsScenario : Rwtf.Scenario
{
    public override string Id => "aasb.rooftop-kinds";
    public override string Intent => "Built, thin rock and thick rock roofs give three different tops on the floor above";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override FixtureProvider Fixture => new MountainRimFixture();
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };

    static IntVec3 plotsOrigin = IntVec3.Invalid;
    static IntVec3 legacyBelow = IntVec3.Invalid;

    static TerrainDef T(string name) => DefDatabase<TerrainDef>.GetNamed(name);

    public override void Assert(Context c)
    {
        Map map = c.Map;
        var bands = ABBands.CompOf(map);
        int slot = bands.Slot, up = bands.surfaceBand + 1;
        TerrainGrid tg = map.terrainGrid;
        TerrainDef thin = T("AB_ThinRockRooftop"), built = T("AB_RoofSurface"), cap = T("AB_MountainTop"),
            air = T("AB_OpenAir");
        c.Check("the thin rock rooftop is labelled and walkable like AB_RoofSurface",
            thin.label == "thin rock rooftop" && thin.passability == built.passability && thin.pathCost == built.pathCost
            && thin.affordances.Count == built.affordances.Count && thin.affordances.All(built.affordances.Contains)
            && thin.layerable == built.layerable,
            new { thin.label, thin.description });

        // ---- generation ----
        CellRect sky = bands.RectOfBand(up);
        int thinOverThin = 0, builtOverThin = 0, airOverThin = 0, otherOverThin = 0, thinElsewhere = 0;
        var otherSamples = new List<string>();
        foreach (IntVec3 cell in sky.Cells)
        {
            IntVec3 below = new IntVec3(cell.x, 0, cell.z - slot);
            TerrainDef t = tg.TerrainAt(cell);
            bool overThin = map.roofGrid.RoofAt(below) == RoofDefOf.RoofRockThin;
            if (!overThin)
            {
                if (t == thin)
                    thinElsewhere++;
                continue;
            }
            if (t == thin) thinOverThin++;
            else if (t == built) builtOverThin++;
            else if (t == air) airOverThin++;
            else
            {
                otherOverThin++;
                if (otherSamples.Count < 8)
                    otherSamples.Add(cell + " " + t.defName + (cell.GetEdifice(map) != null ? "+" + cell.GetEdifice(map).def.defName : ""));
            }
        }
        c.Event("generated-thin-rooftops", new { thinOverThin, builtOverThin, airOverThin, otherOverThin, otherSamples, thinElsewhere });
        c.Check("generation puts the thin rock rooftop over thin rock roofs", thinOverThin > 0 && builtOverThin == 0,
            new { thinOverThin, builtOverThin });
        c.Check("generation puts the thin rock rooftop nowhere else", thinElsewhere == 0, new { thinElsewhere });

        // ---- three plots, live sync ----
        CellRect ground = bands.RectOfBand(bands.surfaceBand);
        Func<IntVec3, IntVec3> Up = x => new IntVec3(x.x, 0, x.z + slot);
        plotsOrigin = IntVec3.Invalid;
        foreach (IntVec3 o in ground.Cells)
        {
            CellRect r = new CellRect(o.x, o.z, 15, 7);
            if (r.minX < 2 || r.maxX > ground.maxX - 2 || r.minZ < ground.minZ + 2 || r.maxZ > ground.maxZ - 2)
                continue;
            if (r.Cells.All(x => x.GetEdifice(map) == null && map.roofGrid.RoofAt(x) == null && !tg.TerrainAt(x).IsWater
                    && !map.fogGrid.IsFogged(x) && tg.TerrainAt(Up(x)) == air && Up(x).GetFirstThing<Thing>(map) == null))
            {
                plotsOrigin = o;
                break;
            }
        }
        c.Check("an open 15x7 ground area with open air above exists for the plots", plotsOrigin.IsValid);
        if (!plotsOrigin.IsValid)
            return;
        foreach (IntVec3 x in new CellRect(plotsOrigin.x, plotsOrigin.z, 15, 7))
            foreach (Thing t in x.GetThingList(map).ToList())
                if (!(t is Pawn)) t.Destroy();
        CellRect plotBuilt = Plot(0), plotThin = Plot(1), plotThick = Plot(2);
        GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Column, ThingDefOf.Steel), plotBuilt.CenterCell, map);
        GenSpawn.Spawn(ThingDefOf.Granite, plotThin.CenterCell, map);
        GenSpawn.Spawn(ThingDefOf.Granite, plotThick.CenterCell, map);
        foreach (IntVec3 x in plotBuilt) map.roofGrid.SetRoof(x, RoofDefOf.RoofConstructed);
        foreach (IntVec3 x in plotThin) map.roofGrid.SetRoof(x, RoofDefOf.RoofRockThin);
        foreach (IntVec3 x in plotThick) map.roofGrid.SetRoof(x, RoofDefOf.RoofRockThick);
        string Kinds(CellRect r) => string.Join(",", r.Cells.Select(x => tg.TerrainAt(Up(x)).defName).Distinct());
        c.Event("rooftop-plots", new { origin = plotsOrigin.ToString(), built = Kinds(plotBuilt), thin = Kinds(plotThin), thick = Kinds(plotThick) });
        c.Check("a built roof gives AB_RoofSurface above", plotBuilt.Cells.All(x => tg.TerrainAt(Up(x)) == built), Kinds(plotBuilt));
        c.Check("a thin rock roof gives AB_ThinRockRooftop above", plotThin.Cells.All(x => tg.TerrainAt(Up(x)) == thin), Kinds(plotThin));
        c.Check("a thick rock roof gives AB_MountainTop above", plotThick.Cells.All(x => tg.TerrainAt(Up(x)) == cap), Kinds(plotThick));

        IntVec3 tMinMin = new IntVec3(plotThin.minX, 0, plotThin.minZ), tMaxMax = new IntVec3(plotThin.maxX, 0, plotThin.maxZ);
        IntVec3 floorCell = Up(new IntVec3(plotThin.minX, 0, plotThin.maxZ));
        IntVec3 wallCell = Up(new IntVec3(plotThin.maxX, 0, plotThin.minZ));
        IntVec3 removeBelow = new IntVec3(plotThin.minX, 0, plotThin.minZ + 1);
        IntVec3 collapseBelow = new IntVec3(plotThin.minX, 0, plotThin.maxZ);
        legacyBelow = plotThin.CenterCell;

        // floor slides under and back
        tg.SetTerrain(floorCell, TerrainDefOf.WoodPlankFloor);
        bool under = tg.TerrainAt(floorCell) == TerrainDefOf.WoodPlankFloor && tg.UnderTerrainAt(floorCell) == thin;
        tg.RemoveTopLayer(floorCell, doLeavings: false);
        c.Check("a floor laid on the thin rock rooftop slides it under, and removing the floor restores it",
            under && tg.TerrainAt(floorCell) == thin && tg.UnderTerrainAt(floorCell) == null);

        // building
        bool canBuild = GenConstruct.CanBuildOnTerrain(ThingDefOf.Wall, wallCell, map, Rot4.North)
            && wallCell.SupportsStructureType(map, ThingDefOf.Wall.terrainAffordanceNeeded);
        Thing wall = GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.Steel), wallCell, map);
        wall.SetFaction(Faction.OfPlayer);
        c.Check("a wall can be built on the thin rock rooftop", canBuild && wall.Spawned && wallCell.GetEdifice(map) == wall
            && tg.TerrainAt(wallCell) == thin);

        // dressing guard
        var scope = AccessTools.TypeByName("AsAboveSoBelow.ABBandScope");
        var counter = AccessTools.Field(scope, "terrainRefusedMountainTopOrRooftop");
        IntVec3 guardCell = Up(new IntVec3(plotThin.minX + 1, 0, plotThin.minZ));
        int before = (int)counter.GetValue(null);
        AccessTools.Method(scope, "Push").Invoke(null, new object[] { map, sky, true, true, false });
        try
        {
            tg.SetTerrain(guardCell, TerrainDefOf.SoilRich);
        }
        finally
        {
            AccessTools.Method(scope, "Pop").Invoke(null, null);
        }
        c.Check("the sky dressing guard refuses to paint the thin rock rooftop",
            tg.TerrainAt(guardCell) == thin && (int)counter.GetValue(null) == before + 1);

        // walking
        Pawn walker = c.SpawnPawn("walker", "Colonist", Up(tMinMin), Faction.OfPlayer);
        IntVec3 dest = Up(new IntVec3(plotThin.maxX, 0, plotThin.maxZ));
        bool reach = map.reachability.CanReach(walker.Position, dest, PathEndMode.OnCell, TraverseParms.For(walker));
        walker.jobs.StartJob(JobMaker.MakeJob(JobDefOf.Goto, dest), JobCondition.InterruptForced);
        JobOutcome walked;
        using (var job = new JobObservation(walker, c))
            walked = job.Wait(1200, 60, () => walker.Position == dest);
        c.Check("a colonist walks across the thin rock rooftop", reach && walked == JobOutcome.Succeeded && walker.Position == dest,
            new { reach, walked = walked.ToString(), at = walker.Position.ToString(), dest = dest.ToString() });

        // removal and collapse
        map.roofGrid.SetRoof(removeBelow, null);
        c.Check("removing the thin rock roof below opens the cell above", tg.TerrainAt(Up(removeBelow)) == air,
            tg.TerrainAt(Up(removeBelow)).defName);
        RoofCollapserImmediate.DropRoofInCells(collapseBelow, map);
        c.Check("a thin rock roof collapse opens the cell above",
            map.roofGrid.RoofAt(collapseBelow) == null && tg.TerrainAt(Up(collapseBelow)) == air,
            new { roof = map.roofGrid.RoofAt(collapseBelow)?.defName, above = tg.TerrainAt(Up(collapseBelow)).defName });

        // a pre-#68 save: AB_RoofSurface over thin rock, kept by the load replay
        tg.SetTerrain(Up(legacyBelow), built);
        c.Event("legacy-cell", new { below = legacyBelow.ToString(), above = Up(legacyBelow).ToString(), edificeBelow = legacyBelow.GetEdifice(map)?.def.defName });
    }

    static CellRect Plot(int i) => new CellRect(plotsOrigin.x + 1 + i * 5, plotsOrigin.z + 2, 3, 3);

    public override void AfterReload(Context c)
    {
        Map map = c.Map;
        var bands = ABBands.CompOf(map);
        int slot = bands.Slot;
        TerrainGrid tg = map.terrainGrid;
        IntVec3 above = new IntVec3(legacyBelow.x, 0, legacyBelow.z + slot);
        c.Check("the reload keeps AB_RoofSurface over thin rock from an older save", tg.TerrainAt(above) == T("AB_RoofSurface"),
            tg.TerrainAt(above).defName);
        // A real roof change: take the thin rock roof off (granite below, so a wall top), then put it back.
        map.roofGrid.SetRoof(legacyBelow, null);
        string removed = tg.TerrainAt(above).defName;
        map.roofGrid.SetRoof(legacyBelow, RoofDefOf.RoofRockThin);
        c.Check("removing and re-adding the thin rock roof below derives the thin rock rooftop",
            legacyBelow.GetEdifice(map)?.def.defName == "Granite" && removed == "AB_WallTop"
            && tg.TerrainAt(above) == T("AB_ThinRockRooftop"),
            new { removed, readded = tg.TerrainAt(above).defName });
        if (c.Parameter("media", "0") != "1")
            return;
        IntVec3 centre = new IntVec3(Plot(1).CenterCell.x, 0, Plot(1).CenterCell.z + slot);
        var shots = new List<RimShots.Shot>
        {
            new RimShots.Shot { centre = centre, size = 6f, name = "three-tops" },
            new RimShots.Shot { centre = centre, size = 6f, name = "three-tops-infocard", ui = true,
                pre = () => Find.WindowStack.Add(new Dialog_InfoCard(T("AB_ThinRockRooftop"))) },
        };
        RimShots.Run(c, shots);
    }

    public override void Teardown(Context c) => RimShots.Stop();
}

// Issues #88 part 2 and #19: how upper-floor edges render. Uses MountainRimFixture (same host config and contract).
//
//   aasb.edge-look  On the generated map, a garden on open ground gets roofs below so the floor above holds a built
//                   rooftop, a thin rock rooftop and mountain top side by side (thin rock touching mountain top), a
//                   mountain top block with a laid floor that reaches the drop (#19), and a mountain top block with
//                   plateau soil running to the drop on two sides. Checks, all through the mountain cap layer:
//                   - the mountain top cell beside the laid floor links to it, so no lip or outline faces the floor;
//                   - every solid kind beside open air (built rooftop, thin rock rooftop, laid floor, plateau soil and
//                     mountain top) casts a drop shadow into the open air cell;
//                   - the thin rock rooftop links to the mountain top beside it;
//                   - a painted floor cell at the drop keeps its paint colour in the cap's inset;
//                   - on a mountain top cell beside soil at a drop, the soil's fade is queued above the lip inset,
//                     and every cap material there is queued below the cutout family;
//                   - a power conduit and a sleeping spot on rim cells sit above everything the cap draws there;
//                   - on the soil rim row, rich soil and sand next to soil keep vanilla's fades: the cap redraws the
//                     soil fade onto a rich soil rim cell and the sand fade onto the next one, over its inset.
//                   - snow at depth 0.5 is drawn over the cap on a mass cell, a soil rim cell and a floor rim cell, with
//                     vanilla's snow cleared there, and is absent at depth 0; vanilla's snow still draws one row in and
//                     on the ground floor; the rim and interior snow match on their shared edge; a depth change dirties
//                     the section's snow; the cap snow sits below cutout and below conduits.
//                   Pollution needs Biotech, so the polluted rim check only runs when Biotech is active.
//                   Also times a full-map regeneration of the cap layer (event "cap-regen-ms").
//                   With "media" set to 1 on a --rendered run the checks are skipped (so an older build still takes
//                   its photos) and it photographs the garden, a natural rim facing each of N, S, E and W, plateau ground
//                   at the gutter, and any "shots" ("x:z:size" separated by ";"). Parameter "snow" adds snow before the
//                   photos: "garden" for the review's garden pattern, or a depth for every cell.
public sealed class EdgeLookScenario : Rwtf.Scenario
{
    public override string Id => "aasb.edge-look";
    public override string Intent => "Upper-floor edges: links, drop shadows and rims around every solid kind";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override FixtureProvider Fixture => new MountainRimFixture();
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };

    static IntVec3 origin = IntVec3.Invalid;
    const int W = 34, H = 12;

    static TerrainDef T(string name) => DefDatabase<TerrainDef>.GetNamed(name);

    // Garden cells, relative to the ground origin; the floor above is +slot.
    static CellRect Built => R(1, 2, 3, 3);
    static CellRect Thin => R(6, 2, 3, 3);
    static CellRect Thick => R(9, 2, 3, 3);
    static CellRect FloorBlock => R(14, 1, 7, 7);
    static CellRect Floor => R(16, 1, 3, 3);
    static CellRect SoilBlock => R(24, 1, 8, 8);
    static CellRect Soil => R(26, 1, 6, 6);
    static CellRect R(int x, int z, int w, int h) => new CellRect(origin.x + x, origin.z + z, w, h);

    static IntVec3 Up(Map map, IntVec3 x) => new IntVec3(x.x, 0, x.z + ABBands.CompOf(map).Slot);

    public override void Assert(Context c)
    {
        Map map = c.Map;
        var bands = ABBands.CompOf(map);
        TerrainGrid tg = map.terrainGrid;
        TerrainDef air = T("AB_OpenAir");
        CellRect ground = bands.RectOfBand(bands.surfaceBand);
        origin = IntVec3.Invalid;
        foreach (IntVec3 o in ground.Cells)
        {
            CellRect r = new CellRect(o.x, o.z, W, H);
            if (r.minX < 2 || r.maxX > ground.maxX - 2 || r.minZ < ground.minZ + 2 || r.maxZ > ground.maxZ - 2)
                continue;
            if (r.Cells.All(x => x.GetEdifice(map) == null && map.roofGrid.RoofAt(x) == null && !tg.TerrainAt(x).IsWater
                    && !map.fogGrid.IsFogged(x) && tg.TerrainAt(Up(map, x)) == air && Up(map, x).GetFirstThing<Thing>(map) == null))
            {
                origin = o;
                break;
            }
        }
        c.Check("an open " + W + "x" + H + " ground area with open air above exists for the garden", origin.IsValid);
        if (!origin.IsValid)
            return;
        foreach (IntVec3 x in new CellRect(origin.x, origin.z, W, H))
            foreach (Thing t in x.GetThingList(map).ToList())
                if (!(t is Pawn))
                {
                    if (t.def.destroyable) t.Destroy();
                    else t.DeSpawn();
                }

        GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Column, ThingDefOf.Steel), Built.CenterCell, map);
        foreach (IntVec3 x in new[] { Thin.CenterCell, Thick.CenterCell, FloorBlock.CenterCell, SoilBlock.CenterCell })
            GenSpawn.Spawn(ThingDefOf.Granite, x, map);
        foreach (IntVec3 x in Built) map.roofGrid.SetRoof(x, RoofDefOf.RoofConstructed);
        foreach (IntVec3 x in Thin) map.roofGrid.SetRoof(x, RoofDefOf.RoofRockThin);
        foreach (IntVec3 x in Thick) map.roofGrid.SetRoof(x, RoofDefOf.RoofRockThick);
        foreach (IntVec3 x in FloorBlock) map.roofGrid.SetRoof(x, RoofDefOf.RoofRockThick);
        foreach (IntVec3 x in SoilBlock) map.roofGrid.SetRoof(x, RoofDefOf.RoofRockThick);
        map.roofCollapseBuffer.Clear();
        foreach (IntVec3 x in Floor) tg.SetTerrain(Up(map, x), TerrainDefOf.WoodPlankFloor);
        foreach (IntVec3 x in Soil) tg.SetTerrain(Up(map, x), TerrainDefOf.Soil);
        // Mixed ground on the soil rim row (the drop is south): soil, rich soil x2, sand x2, and sand one row in.
        TerrainDef richSoil = T("SoilRich"), sand = T("Sand");
        tg.SetTerrain(Up(map, new IntVec3(Soil.minX + 1, 0, Soil.minZ)), richSoil);
        tg.SetTerrain(Up(map, new IntVec3(Soil.minX + 2, 0, Soil.minZ)), richSoil);
        tg.SetTerrain(Up(map, new IntVec3(Soil.minX + 3, 0, Soil.minZ)), sand);
        tg.SetTerrain(Up(map, new IntVec3(Soil.minX + 4, 0, Soil.minZ)), sand);
        tg.SetTerrain(Up(map, new IntVec3(Soil.minX + 3, 0, Soil.minZ + 1)), sand);
        ColorDef paint = DefDatabase<ColorDef>.AllDefs.Where(d => d.colorType == ColorType.Structure)
            .OrderByDescending(d => d.color.r - d.color.g - d.color.b).FirstOrDefault();
        if (paint != null)
            foreach (IntVec3 x in Floor) tg.SetTerrainColor(Up(map, x), paint);
        IntVec3 paintedRim = Up(map, new IntVec3(Floor.minX + 1, 0, Floor.minZ));
        bool biotech = ModsConfig.BiotechActive;
        IntVec3 pollutedRim = Up(map, new IntVec3(Soil.maxX, 0, Soil.minZ + 3));
        if (biotech)
            map.pollutionGrid.SetPolluted(pollutedRim, true);
        // Things that stand on rim cells: a conduit on soil, floor and mountain top at a drop, a spot on the floor.
        var rimThings = new List<Thing>
        {
            GenSpawn.Spawn(ThingDefOf.PowerConduit, Up(map, new IntVec3(Soil.maxX, 0, Soil.minZ + 1)), map),
            GenSpawn.Spawn(ThingDefOf.PowerConduit, Up(map, new IntVec3(Floor.minX, 0, Floor.minZ)), map),
            GenSpawn.Spawn(ThingDefOf.PowerConduit, Up(map, new IntVec3(Thick.maxX, 0, Thick.minZ)), map),
            GenSpawn.Spawn(DefDatabase<ThingDef>.GetNamed("SleepingSpot"), Up(map, new IntVec3(Floor.maxX, 0, Floor.minZ)), map),
        };
        foreach (IntVec3 x in new CellRect(origin.x, origin.z, W, H))
            map.fogGrid.Unfog(Up(map, x));
        string Row(int z) => new string(Enumerable.Range(0, W).Select(i =>
        {
            TerrainDef t = tg.TerrainAt(Up(map, new IntVec3(origin.x + i, 0, origin.z + z)));
            return t == air ? '.' : t == ABDefOf.AB_MountainTop ? 'M' : t == ABDefOf.AB_ThinRockRooftop ? 't'
                : t == ABDefOf.AB_RoofSurface ? 'r' : t == TerrainDefOf.Soil ? 's' : t == TerrainDefOf.WoodPlankFloor ? 'f' : '?';
        }).ToArray());
        c.Event("garden", new { origin = origin.ToString(), above = Up(map, origin).ToString(),
            rows = Enumerable.Range(0, H).Reverse().Select(Row).ToArray() });

        // Link: the mountain top cell west of the laid floor (#19).
        var capType = typeof(SectionLayer_ABMountainCap);
        var linkedMethod = AccessTools.Method(capType, "Linked");
        // Linked(map, c) since round 2 of #122; Linked(map, grid, cap, c) before.
        Func<IntVec3, bool> linkedAt = x => (bool)linkedMethod.Invoke(null, linkedMethod.GetParameters().Length == 2
            ? new object[] { map, x } : new object[] { map, tg, ABDefOf.AB_MountainTop, x });
        IntVec3 floorWest = Up(map, new IntVec3(Floor.minX - 1, 0, Floor.minZ + 1));
        IntVec3 floorCell = Up(map, new IntVec3(Floor.minX, 0, Floor.minZ + 1));
        bool linksFloor = linkedAt(floorCell);
        IntVec3 thinEast = Up(map, new IntVec3(Thin.maxX, 0, Thin.minZ + 1));
        bool thinLinksCap = linkedAt(Up(map, new IntVec3(Thick.minX, 0, Thick.minZ + 1)));
        bool capLinksThin = linkedAt(thinEast);

        // Drop shadows: the open air cell beside each solid kind.
        var shadows = new Dictionary<string, bool>
        {
            { "built rooftop", ShadowIn(map, Up(map, new IntVec3(Built.minX - 1, 0, Built.minZ + 1))) },
            { "thin rock rooftop", ShadowIn(map, Up(map, new IntVec3(Thin.minX - 1, 0, Thin.minZ + 1))) },
            { "laid floor", ShadowIn(map, Up(map, new IntVec3(Floor.minX + 1, 0, Floor.minZ - 1))) },
            { "plateau soil", ShadowIn(map, Up(map, new IntVec3(Soil.maxX + 1, 0, Soil.minZ + 2))) },
            { "mountain top", ShadowIn(map, Up(map, new IntVec3(Thick.maxX + 1, 0, Thick.minZ + 1))) },
        };
        c.Event("edge-links", new { floorWest = floorWest.ToString(), floorCell = floorCell.ToString(), linksFloor,
            thinLinksCap, capLinksThin, shadows });

        // Paint and pollution on rim cells: the cap's materials there carry them.
        Material paintedMat = paint != null ? tg.GetMaterial(TerrainDefOf.WoodPlankFloor, false, paint) : null;
        bool paintKept = paintedMat != null && CapMaterialsIn(map, paintedRim).Any(m => Near(m.color, paintedMat.color));
        Material pollutedMat = tg.GetMaterial(TerrainDefOf.Soil, true, null);
        bool pollutionKept = biotech && CapMaterialsIn(map, pollutedRim).Any(m => m.mainTexture == pollutedMat.mainTexture);
        c.Event("rim-paint", new { paint = paint?.defName, cell = paintedRim.ToString(),
            painted = paintedMat != null ? paintedMat.color.ToString() : null, paintKept, biotech, pollutedRim = pollutedRim.ToString(), pollutionKept,
            capMaterials = CapMaterialsIn(map, paintedRim).Select(m => m.name + " " + m.color + " q" + m.renderQueue).ToArray() });

        // Queue order on a mountain top rim cell beside soil: field < tile < inset < soil fade, all below cutout.
        IntVec3 soilRim = Up(map, new IntVec3(Soil.minX - 1, 0, Soil.minZ));
        var insetClones = AccessTools.Field(capType, "insetClones")?.GetValue(null) as Dictionary<Material, Material>;
        var fadeClones = AccessTools.Field(capType, "fadeClones")?.GetValue(null) as Dictionary<Material, Material>;
        List<Material> soilRimMats = CapMaterialsIn(map, soilRim);
        int insetQueue = soilRimMats.Where(m => insetClones != null && insetClones.ContainsValue(m)).Select(m => m.renderQueue).DefaultIfEmpty(-1).Max();
        int fadeQueue = soilRimMats.Where(m => fadeClones != null && fadeClones.ContainsValue(m)).Select(m => m.renderQueue).DefaultIfEmpty(-1).Min();
        int cutout = ShaderDatabase.Cutout.renderQueue;
        int capMaxQueue = soilRimMats.Select(m => m.renderQueue).DefaultIfEmpty(-1).Max();
        c.Event("rim-queues", new { cell = soilRim.ToString(), insetQueue, fadeQueue, cutout, capMaxQueue,
            materials = soilRimMats.Select(m => m.name + " q" + m.renderQueue).ToArray() });

        // Vanilla's fades on mixed ground at the drop.
        IntVec3 soilIntoRich = Up(map, new IntVec3(Soil.minX + 1, 0, Soil.minZ));
        IntVec3 sandIntoRich = Up(map, new IntVec3(Soil.minX + 2, 0, Soil.minZ));
        bool soilFade = FadeOf(map, fadeClones, soilIntoRich, TerrainDefOf.Soil);
        bool sandFade = FadeOf(map, fadeClones, sandIntoRich, sand);
        c.Event("rim-mixed-ground", new { soilIntoRich = soilIntoRich.ToString(), soilFade, sandIntoRich = sandIntoRich.ToString(), sandFade,
            materials = CapMaterialsIn(map, sandIntoRich).Select(m => m.name + " q" + m.renderQueue).ToArray() });

        // Things on rim cells sit above the cap's geometry there.
        var thingAltitudes = rimThings.Select(t => new
        {
            thing = t.def.defName, cell = t.Position.ToString(), altitude = t.def.altitudeLayer.AltitudeFor(),
            capTop = CapTopIn(map, t.Position),
        }).ToList();
        c.Event("rim-things", thingAltitudes);

        // Snow on cap cells: drawn by the cap snow layer, cleared from vanilla's snow there, and the
        // same as vanilla's snow one row in.
        Type capSnowType = AccessTools.TypeByName("AsAboveSoBelow.SectionLayer_ABCapSnow");
        IntVec3 snowMass = Up(map, Thick.CenterCell);
        IntVec3 snowSoilRim = Up(map, new IntVec3(Soil.maxX, 0, Soil.minZ + 4));
        IntVec3 snowSoilIn = Up(map, new IntVec3(Soil.maxX - 1, 0, Soil.minZ + 4));
        IntVec3 snowFloorRim = Up(map, new IntVec3(Floor.minX + 1, 0, Floor.minZ));
        IntVec3 snowGround = new IntVec3(origin.x + W / 2, 0, origin.z + H - 2);
        IntVec3[] snowCells = { snowMass, snowSoilRim, snowSoilIn, snowFloorRim, snowGround };
        var snowSection = map.mapDrawer.SectionAt(snowSoilRim);
        foreach (IntVec3 x in snowCells)
            map.snowGrid.SetDepth(x, 0f);
        ulong snowFlag = (ulong)MapMeshFlagDefOf.Snow;
        ulong savedFlags = snowSection.dirtyFlags;
        snowSection.dirtyFlags &= ~snowFlag;
        map.snowGrid.SetDepth(snowSoilRim, 0.5f);
        bool snowDirties = (snowSection.dirtyFlags & snowFlag) != 0;
        snowSection.dirtyFlags |= savedFlags;
        foreach (IntVec3 x in snowCells)
            map.snowGrid.SetDepth(x, 0.5f);
        var snowOn = snowCells.ToDictionary(x => x.ToString(), x => new { cap = CapSnowAlpha(map, capSnowType, x), vanilla = VanillaSnowAlpha(map, x) });
        // The rim cell's west-mid vertex and the interior cell's east-mid vertex are the same point.
        int rimEdge = CapSnowAlphaAt(map, capSnowType, snowSoilRim, new Vector3(snowSoilRim.x, 0, snowSoilRim.z + 0.5f));
        int inEdge = VanillaSnowAlphaAt(map, snowSoilIn, new Vector3(snowSoilRim.x, 0, snowSoilRim.z + 0.5f));
        int? capSnowQueue = CapSnowQueue(map, capSnowType, snowSoilRim);
        float capSnowY = CapSnowY(map, capSnowType, snowSoilRim);
        foreach (IntVec3 x in snowCells)
            map.snowGrid.SetDepth(x, 0f);
        var snowOff = snowCells.ToDictionary(x => x.ToString(), x => CapSnowAlpha(map, capSnowType, x));
        bool snowRegenerates = capSnowType != null && snowSection.GetLayer(capSnowType) is SectionLayer snowLayer
            && (snowLayer.relevantChangeTypes & (ulong)MapMeshFlagDefOf.Snow) != 0;
        c.Event("cap-snow", new { mass = snowMass.ToString(), soilRim = snowSoilRim.ToString(), soilIn = snowSoilIn.ToString(),
            floorRim = snowFloorRim.ToString(), ground = snowGround.ToString(), snowOn, snowOff, rimEdge, inEdge, snowDirties, snowRegenerates,
            capSnowQueue, cutout = ShaderDatabase.Cutout.renderQueue, capSnowY });

        // Full-map cap layer regeneration, five passes.
        var times = new List<double>();
        var rootTimes = new List<double>();
        var sections = (Section[,])AccessTools.Field(typeof(MapDrawer), "sections").GetValue(map.mapDrawer);
        Type rootType = AccessTools.TypeByName("AsAboveSoBelow.SectionLayer_ABRockRootFill");
        for (int pass = 0; pass < 6; pass++)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            foreach (Section s in sections)
                s.GetLayer(capType)?.Regenerate();
            sw.Stop();
            var sw2 = System.Diagnostics.Stopwatch.StartNew();
            foreach (Section s in sections)
                s.GetLayer(rootType)?.Regenerate();
            sw2.Stop();
            if (pass > 0)
            {
                times.Add(sw.Elapsed.TotalMilliseconds);
                rootTimes.Add(sw2.Elapsed.TotalMilliseconds);
            }
        }
        times.Sort();
        rootTimes.Sort();
        // The cap snow layer and vanilla's snow layer (with its patch), with snow everywhere.
        var snowTimes = new List<double>();
        var vanillaSnowTimes = new List<double>();
        foreach (IntVec3 x in map.AllCells)
            map.snowGrid.SetDepth(x, 0.5f);
        for (int pass = 0; pass < 6; pass++)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            if (capSnowType != null)
                foreach (Section s in sections)
                    s.GetLayer(capSnowType)?.Regenerate();
            sw.Stop();
            var sw2 = System.Diagnostics.Stopwatch.StartNew();
            foreach (Section s in sections)
                s.GetLayer(typeof(SectionLayer_Snow))?.Regenerate();
            sw2.Stop();
            if (pass > 0)
            {
                snowTimes.Add(sw.Elapsed.TotalMilliseconds);
                vanillaSnowTimes.Add(sw2.Elapsed.TotalMilliseconds);
            }
        }
        foreach (IntVec3 x in map.AllCells)
            map.snowGrid.SetDepth(x, 0f);
        foreach (Section s in sections)
        {
            s.GetLayer(typeof(SectionLayer_Snow))?.Regenerate();
            if (capSnowType != null)
                s.GetLayer(capSnowType)?.Regenerate();
        }
        snowTimes.Sort();
        vanillaSnowTimes.Sort();
        c.Event("cap-regen-ms", new { sections = sections.Length, capMedian = times[times.Count / 2], cap = times,
            rootFillMedian = rootTimes[rootTimes.Count / 2], rootFill = rootTimes,
            capSnowMedian = snowTimes[snowTimes.Count / 2], capSnow = snowTimes,
            vanillaSnowMedian = vanillaSnowTimes[vanillaSnowTimes.Count / 2], vanillaSnow = vanillaSnowTimes });

        if (c.Parameter("media", "0") == "1")
            return;
        c.Check("the mountain top beside a laid floor links to it (#19): no lip or outline faces the floor", linksFloor,
            new { floorWest = floorWest.ToString(), floorCell = floorCell.ToString() });
        c.Check("the thin rock rooftop and mountain top link to each other", thinLinksCap && capLinksThin,
            new { thinLinksCap, capLinksThin });
        foreach (var kv in shadows)
            c.Check("a drop shadow falls into open air beside " + kv.Key, kv.Value);
        c.Check("a painted floor cell at the drop keeps its paint colour in the cap's inset", paintKept,
            new { paint = paint?.defName, cell = paintedRim.ToString() });
        if (biotech)
            c.Check("a polluted soil cell at the drop keeps its polluted look in the cap's inset", pollutionKept);
        else
            c.Event("rim-pollution-skipped", new { reason = "Biotech is not active on the pinned Core world" });
        c.Check("on a mountain top rim cell beside soil, the soil fade is queued above the lip inset",
            insetQueue > 0 && fadeQueue > insetQueue, new { insetQueue, fadeQueue });
        c.Check("every cap material on that rim cell is queued below the cutout family", capMaxQueue > 0 && capMaxQueue < cutout,
            new { capMaxQueue, cutout });
        c.Check("a soil fade is drawn over the cap's inset on a rich soil rim cell beside soil", soilFade);
        c.Check("a sand fade is drawn over the cap's inset on a rich soil rim cell beside sand", sandFade);
        foreach (IntVec3 x in new[] { snowMass, snowSoilRim, snowFloorRim })
        {
            var on = snowOn[x.ToString()];
            c.Check("snow is drawn over the cap at " + x + " at depth 0.5, and vanilla's snow is cleared there", on.cap > 0 && on.vanilla == 0,
                new { on.cap, on.vanilla });
            c.Check("no cap snow at " + x + " at depth 0", snowOff[x.ToString()] == 0);
        }
        c.Check("vanilla's snow still draws one row in and on the ground floor, and the cap snow does not",
            snowOn[snowSoilIn.ToString()].vanilla > 0 && snowOn[snowSoilIn.ToString()].cap == 0
            && snowOn[snowGround.ToString()].vanilla > 0 && snowOn[snowGround.ToString()].cap == 0);
        c.Check("rim snow and vanilla snow one row in match on their shared edge", rimEdge > 0 && rimEdge == inEdge, new { rimEdge, inEdge });
        c.Check("a snow depth change dirties the section's snow, and the cap snow layer regenerates on it", snowDirties && snowRegenerates,
            new { snowDirties, snowRegenerates });
        c.Check("cap snow is queued over the cap and below the cutout family, and drawn below conduits",
            capSnowQueue is int q && q > insetQueue && q < ShaderDatabase.Cutout.renderQueue
            && capSnowY > 0f && capSnowY < AltitudeLayer.Conduits.AltitudeFor(), new { capSnowQueue, capSnowY });
        foreach (var t in thingAltitudes)
            c.Check("the cap draws below a " + t.thing + " on a rim cell", t.capTop > 0f && t.capTop < t.altitude,
                new { t.cell, t.capTop, t.altitude });
    }

    static LayerSubMesh CapSnowMesh(Map map, Type capSnowType, IntVec3 cell)
    {
        if (capSnowType == null)
            return null;
        SectionLayer layer = map.mapDrawer.SectionAt(cell).GetLayer(capSnowType);
        layer.Regenerate();
        return layer.subMeshes.FirstOrDefault(s => s.verts.Count > 0);
    }

    /// <summary>Highest vertex alpha of the cap snow inside the cell (0 when none).</summary>
    static int CapSnowAlpha(Map map, Type capSnowType, IntVec3 cell)
    {
        LayerSubMesh sub = CapSnowMesh(map, capSnowType, cell);
        int best = 0;
        if (sub != null)
            for (int i = 0; i < sub.verts.Count; i++)
                if (Inside(sub.verts[i], cell))
                    best = Math.Max(best, sub.colors[i].a);
        return best;
    }

    static int CapSnowAlphaAt(Map map, Type capSnowType, IntVec3 cell, Vector3 at)
    {
        LayerSubMesh sub = CapSnowMesh(map, capSnowType, cell);
        if (sub != null)
            for (int i = 0; i < sub.verts.Count; i++)
                if (Mathf.Abs(sub.verts[i].x - at.x) < 0.001f && Mathf.Abs(sub.verts[i].z - at.z) < 0.001f && Near(sub.verts[i], cell))
                    return sub.colors[i].a;
        return -1;
    }

    static bool Near(Vector3 v, IntVec3 cell) => v.x >= cell.x && v.x <= cell.x + 1 && v.z >= cell.z && v.z <= cell.z + 1;

    static int? CapSnowQueue(Map map, Type capSnowType, IntVec3 cell) => CapSnowMesh(map, capSnowType, cell)?.material.renderQueue;

    static float CapSnowY(Map map, Type capSnowType, IntVec3 cell) => CapSnowMesh(map, capSnowType, cell)?.verts[0].y ?? -1f;

    static LayerSubMesh VanillaSnowMesh(Map map, IntVec3 cell)
    {
        SectionLayer layer = map.mapDrawer.SectionAt(cell).GetLayer(typeof(SectionLayer_Snow));
        layer.Regenerate();
        return layer.subMeshes.FirstOrDefault(s => s.material == MatBases.Snow);
    }

    /// <summary>Highest vertex alpha of vanilla's snow inside the cell; its 9 verts are the cell's own.</summary>
    static int VanillaSnowAlpha(Map map, IntVec3 cell)
    {
        LayerSubMesh sub = VanillaSnowMesh(map, cell);
        int best = 0;
        if (sub != null && !sub.disabled)
            for (int i = 0; i < sub.verts.Count && i < sub.colors.Count; i++)
                if (Inside(sub.verts[i], cell))
                    best = Math.Max(best, sub.colors[i].a);
        return best;
    }

    static int VanillaSnowAlphaAt(Map map, IntVec3 cell, Vector3 at)
    {
        LayerSubMesh sub = VanillaSnowMesh(map, cell);
        if (sub != null)
            for (int i = 0; i < sub.verts.Count && i < sub.colors.Count; i++)
                if (Mathf.Abs(sub.verts[i].x - at.x) < 0.001f && Mathf.Abs(sub.verts[i].z - at.z) < 0.001f && Near(sub.verts[i], cell)
                    && (i / 9) == IndexOfCell(map, cell))
                    return sub.colors[i].a;
        return -1;
    }

    /// <summary>The cell's slot in vanilla's solid geometry: x outer, z inner, over the clipped 17x17 rect.</summary>
    static int IndexOfCell(Map map, IntVec3 cell)
    {
        Section s = map.mapDrawer.SectionAt(cell);
        CellRect rect = new CellRect(s.botLeft.x, s.botLeft.z, 17, 17);
        rect.ClipInsideMap(map);
        return (cell.x - rect.minX) * rect.Height + (cell.z - rect.minZ);
    }

    /// <summary>True when the cap draws a fade of <paramref name="def"/> over the inset in the cell.</summary>
    static bool FadeOf(Map map, Dictionary<Material, Material> fadeClones, IntVec3 cell, TerrainDef def)
    {
        Texture tex = def.graphic.MatSingle.mainTexture;
        var insetClones = AccessTools.Field(typeof(SectionLayer_ABMountainCap), "insetClones")?.GetValue(null) as Dictionary<Material, Material>;
        int inset = CapMaterialsIn(map, cell).Where(m => insetClones != null && insetClones.ContainsValue(m)).Select(m => m.renderQueue).DefaultIfEmpty(-1).Max();
        return fadeClones != null && CapMaterialsIn(map, cell).Any(m => fadeClones.ContainsValue(m) && m.mainTexture == tex && m.renderQueue > inset && inset > 0);
    }

    /// <summary>The cap layer's materials with geometry inside the cell, after regenerating its section.</summary>
    static List<Material> CapMaterialsIn(Map map, IntVec3 cell)
    {
        var mats = new List<Material>();
        foreach (LayerSubMesh sub in CapSubMeshesIn(map, cell))
            if (!mats.Contains(sub.material))
                mats.Add(sub.material);
        return mats;
    }

    /// <summary>The highest altitude of the cap's own geometry inside the cell (the drop shadow excluded).</summary>
    static float CapTopIn(Map map, IntVec3 cell)
    {
        float top = -1f;
        foreach (LayerSubMesh sub in CapSubMeshesIn(map, cell))
            foreach (Vector3 v in sub.verts)
                if (Inside(v, cell))
                    top = Mathf.Max(top, v.y);
        return top;
    }

    static IEnumerable<LayerSubMesh> CapSubMeshesIn(Map map, IntVec3 cell)
    {
        SectionLayer layer = map.mapDrawer.SectionAt(cell).GetLayer(typeof(SectionLayer_ABMountainCap));
        layer.Regenerate();
        foreach (LayerSubMesh sub in layer.subMeshes)
            if (sub.material != MatBases.EdgeShadow && sub.verts.Any(v => Inside(v, cell)))
                yield return sub;
    }

    static bool Inside(Vector3 v, IntVec3 cell) => v.x > cell.x && v.x < cell.x + 1 && v.z > cell.z && v.z < cell.z + 1;

    static bool Near(Color a, Color b) => Mathf.Abs(a.r - b.r) < 0.01f && Mathf.Abs(a.g - b.g) < 0.01f && Mathf.Abs(a.b - b.b) < 0.01f;

    /// <summary>True when the cap layer's EdgeShadow mesh shades a vertex inside the cell.</summary>
    static bool ShadowIn(Map map, IntVec3 cell)
    {
        Section s = map.mapDrawer.SectionAt(cell);
        SectionLayer layer = s.GetLayer(typeof(SectionLayer_ABMountainCap));
        layer.Regenerate();
        foreach (LayerSubMesh sub in layer.subMeshes)
        {
            if (sub.material != MatBases.EdgeShadow)
                continue;
            for (int i = 0; i < sub.verts.Count; i++)
            {
                Vector3 v = sub.verts[i];
                if (v.x >= cell.x && v.x <= cell.x + 1 && v.z >= cell.z && v.z <= cell.z + 1 && sub.colors[i].r < 255
                    && (v.x > cell.x && v.x < cell.x + 1 || v.z > cell.z && v.z < cell.z + 1))
                    return true;
            }
        }
        return false;
    }

    public override void AfterReload(Context c)
    {
        if (c.Parameter("media", "0") != "1" || !origin.IsValid)
            return;
        Map map = c.Map;
        var bands = ABBands.CompOf(map);
        string tag = c.Parameter("shotTag", "");
        var shots = new List<RimShots.Shot>();
        void Add(string name, IntVec3 groundCentre, float size, bool sky = false) =>
            shots.Add(new RimShots.Shot { centre = sky ? groundCentre : Up(map, groundCentre), size = size, name = name + tag });
        Add("garden", new IntVec3(origin.x + W / 2, 0, origin.z + H / 2), 12f);
        Add("three-tops-garden", Thin.CenterCell, 5f);
        Add("floor19", Floor.CenterCell, 4.5f);
        Add("rooftop-air", Built.CenterCell, 4f);
        Add("rim-things", new IntVec3(Floor.CenterCell.x, 0, Floor.minZ), 3f);
        Add("mixed-ground", new IntVec3(Soil.minX + 2, 0, Soil.minZ + 1), 3f);
        // Snow for the photos: "garden" is the review's pattern (thin and thick rock, the soil block's west half at
        // 1, the floor block's west part at 0.6); a number puts that depth on every cell of the map.
        string snow = c.Parameter("snow", "");
        if (snow == "garden")
        {
            foreach (IntVec3 x in Thick) map.snowGrid.SetDepth(Up(map, x), 1f);
            foreach (IntVec3 x in Thin) map.snowGrid.SetDepth(Up(map, x), 1f);
            foreach (IntVec3 x in new CellRect(SoilBlock.minX, SoilBlock.minZ, 4, 8)) map.snowGrid.SetDepth(Up(map, x), 1f);
            foreach (IntVec3 x in new CellRect(FloorBlock.minX, FloorBlock.minZ, 3, 7)) map.snowGrid.SetDepth(Up(map, x), 0.6f);
        }
        else if (snow != "")
        {
            float depth = float.Parse(snow, System.Globalization.CultureInfo.InvariantCulture);
            foreach (IntVec3 x in map.AllCells) map.snowGrid.SetDepth(x, depth);
        }
        c.Event("media-snow", new { snow });
        Add("plateau-drop", Soil.CenterCell, 5.5f);

        // Natural rim spots: open mountain top with a straight run of five drops on one side.
        TerrainGrid tg = map.terrainGrid;
        CellRect sky = bands.RectOfBand(bands.surfaceBand + 1);
        CellRect garden = new CellRect(origin.x, origin.z + bands.Slot, W, H).ExpandedBy(4);
        string[] names = { "rim-north", "rim-east", "rim-south", "rim-west" };
        for (int d = 0; d < 4; d++)
        {
            IntVec3 dir = GenAdj.CardinalDirections[d == 0 ? 0 : d == 1 ? 1 : d == 2 ? 2 : 3];
            IntVec3 side = new IntVec3(dir.z, 0, dir.x);
            IntVec3 found = IntVec3.Invalid;
            foreach (IntVec3 x in sky.ContractedBy(4).Cells)
            {
                if (garden.Contains(x))
                    continue;
                bool ok = true;
                for (int k = -2; k <= 2 && ok; k++)
                {
                    IntVec3 at = x + side * k;
                    ok = tg.TerrainAt(at) == ABDefOf.AB_MountainTop && at.GetEdifice(map) == null && !map.fogGrid.IsFogged(at)
                        && ABBands.ShowsBelow(tg.TerrainAt(at + dir)) && ABBands.ShowsBelow(tg.TerrainAt(at + dir * 2));
                }
                if (ok)
                {
                    found = x;
                    break;
                }
            }
            c.Event("rim-spot", new { name = names[d], at = found.ToString(),
                roof = found.IsValid ? map.roofGrid.RoofAt(found)?.defName : null,
                glow = found.IsValid ? map.glowGrid.GroundGlowAt(found).ToString() : null,
                psychGlow = found.IsValid ? map.glowGrid.PsychGlowAt(found).ToString() : null });
            if (found.IsValid)
                Add(names[d], found, 4.5f, true);
        }
        // Plateau ground touching the gutter.
        IntVec3 gutter = IntVec3.Invalid;
        foreach (IntVec3 x in sky.Cells)
        {
            TerrainDef t = tg.TerrainAt(x);
            if (ABBands.ShowsBelow(t) || t == ABDefOf.AB_MountainTop || ABBands.IsRooftop(t) || x.GetEdifice(map) != null)
                continue;
            if (GenAdj.CardinalDirections.Any(dd => !sky.Contains(x + dd)))
            {
                gutter = x;
                break;
            }
        }
        c.Event("gutter-spot", new { at = gutter.ToString() });
        if (gutter.IsValid)
            Add("gutter", gutter, 5f, true);
        foreach (string part in c.Parameter("shots", "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string[] f = part.Split(':');
            Add("map-" + f[0] + "-" + f[1] + "-" + f[2], new IntVec3(int.Parse(f[0]), 0, int.Parse(f[1])),
                float.Parse(f[2], System.Globalization.CultureInfo.InvariantCulture), true);
        }
        foreach (var shot in shots)
            c.Event("shot-area", new { shot.name, centre = shot.centre.ToString(), rows = AreaMap(map, shot.centre, 9, 6) });
        RimShots.Run(c, shots);
    }

    /// <summary>Upper-floor cells around a shot, north row first: '.' open air, 'w' wall top, 'R' natural rock,
    /// 'F' fogged, 'M' mountain top, 't' thin rock rooftop, 'r' built rooftop, 'f' floor, 'g' other ground,
    /// '#' gutter.</summary>
    static string[] AreaMap(Map map, IntVec3 centre, int rx, int rz)
    {
        var bands = ABBands.CompOf(map);
        TerrainGrid tg = map.terrainGrid;
        var rows = new List<string>();
        for (int z = centre.z + rz; z >= centre.z - rz; z--)
        {
            var sb = new System.Text.StringBuilder();
            for (int x = centre.x - rx; x <= centre.x + rx; x++)
            {
                IntVec3 c = new IntVec3(x, 0, z);
                if (!c.InBounds(map)) { sb.Append(' '); continue; }
                TerrainDef t = tg.TerrainAt(c);
                Building ed = c.GetEdifice(map);
                char ch = bands.InGutter(c) ? '#' : map.fogGrid.IsFogged(c) ? 'F'
                    : ed != null && ed.def.building?.isNaturalRock == true ? 'R'
                    : t == ABDefOf.AB_OpenAir ? '.' : t == ABDefOf.AB_WallTop ? 'w' : t == ABDefOf.AB_MountainTop ? 'M'
                    : t == ABDefOf.AB_ThinRockRooftop ? 't' : t == ABDefOf.AB_RoofSurface ? 'r'
                    : tg.UnderTerrainAt(c) != null || !t.natural ? 'f' : 'g';
                if (c == centre) ch = char.ToLower(ch) == ch ? char.ToUpper(ch) : char.ToLower(ch);
                sb.Append(ch);
            }
            rows.Add(sb.ToString());
        }
        return rows.ToArray();
    }

    public override void Teardown(Context c) => RimShots.Stop();
}

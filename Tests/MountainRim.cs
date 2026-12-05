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

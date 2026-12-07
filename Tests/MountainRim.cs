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
// Parameters: biome, hilliness, seed (map seed string), width (default 126), upper (upper floors, default 1), tile
// (optional world tile index; without it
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

    /// <summary>Upper floors (parameter "upper", default 1).</summary>
    internal static int Upper(Context c) => int.Parse(c.Parameter("upper", "1"));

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
        settings.upperLevels = Upper(c);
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
        bool pass = c.Map.Size.x == Width(c) && bands != null && bands.Banded && bands.bandCount == 2 + Upper(c)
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
                    // Floor +1, or the shot's own floor when it is higher.
                    ABBandView.SetBand(map, Math.Max(band, ABBands.CompOf(map).BandOf(s.centre)), false);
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
//                   - the painted laid floor at the drop is left to vanilla, a balcony: the cap and the rock root fill
//                     draw nothing on it;
//                   - every rim cell is rock: the cap draws the rock's edge tile on the mountain top and soil rim
//                     cells, and on every ground rim cell (soil, rich soil, sand) the rock root fill covers the cell
//                     over every land terrain, so no corner past the rock outline shows the cell's own terrain;
//                   - on a mountain top rim cell the tile is queued over the field, all below the cutout family;
//                   - mountain top draws flat rock, not the rock's rough terrain;
//                   - with Biotech, a polluted mountain top cell draws the flat rock with vanilla's stone pollution
//                     overlay, fading onto the clean cell beside it, and not under snow or sand (Odyssey) of 0.4 or
//                     more or while the gravship controller hides pollution; polluted soil beside mass fades on in its
//                     polluted material, and in its clean one under snow; on a polluted plateau the rim tile and the
//                     rim's rock fade one row in draw the pollution too, the rim's clear of its outline, lip and
//                     corner notches, without inverting on a one-cell ridge, and fading onto a clean rim cell beside it;
//                     under snow a rim cell is drawn clean; between a rim tile and the mass or soil cell beside it,
//                     the rock fade takes the rim tile's pollution, so the boundary fades both ways;
//                   - a mined floor gets no flat rock field; at a drop it gets the rock's edge tile and the root fill,
//                     and one row in the rim's rock fade;
//                   - a rock wall on mountain top shows flat rock under its rounded corners, polluted (Biotech) on a
//                     polluted ledge; pollution under the wall does not fade onto the clean ledge beside it;
//                   - on an interior mass cell beside soil and the rim: field < meadow fade < the rim's rock fade <
//                     cap snow < cutout; the rock fade is TerrainFadeRough with vanilla's alpha-add noise, on vanilla's
//                     terrain edge fan (9 verts, 8 triangles meeting the centre), opaque on the rim's side; the sand
//                     cell one row in from the rim gets the rock fade too;
//                   - a power conduit and a sleeping spot on rim cells sit above everything the cap draws there;
//                   - snow at depth 0.5 is drawn over the cap on a mass cell, a soil rim cell and the soil cell one row
//                     in (under the rim's rock fade), with vanilla's snow cleared there, and is absent at depth 0;
//                     vanilla's snow draws on the floor balcony, two rows in and on the ground floor; the cap and
//                     vanilla snow match on their shared edge; a depth change dirties the section's snow; the cap snow
//                     sits below cutout and below conduits.
//                   Also times a full-map regeneration of the cap layer and CapCovers over every cell (event "cap-regen-ms").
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

        // The laid floor at the drop is a balcony: nothing from the cap or the root fill on it.
        Type rootType = AccessTools.TypeByName("AsAboveSoBelow.SectionLayer_ABRockRootFill");
        var balconyCap = CapMaterialsIn(map, paintedRim);
        var balconyRoot = LayerMaterialsIn(map, rootType, paintedRim);
        bool balcony = balconyCap.Count == 0 && balconyRoot.Count == 0;
        c.Event("rim-balcony", new { paint = paint?.defName, cell = paintedRim.ToString(), terrain = tg.TerrainAt(paintedRim)?.defName,
            cap = balconyCap.Select(m => m.name).ToArray(), rootFill = balconyRoot.Select(m => m.name).ToArray() });

        // Every rim cell is rock, and no corner shows the cell's own terrain: mountain top and ground rims.
        IntVec3 massRim = Up(map, new IntVec3(Soil.minX - 2, 0, Soil.minZ));
        var rims = new[] { massRim }.Concat(Enumerable.Range(0, Soil.Width).Select(i => Up(map, new IntVec3(Soil.minX + i, 0, Soil.minZ)))
            .Concat(Enumerable.Range(1, Soil.Height - 1).Select(i => Up(map, new IntVec3(Soil.maxX, 0, Soil.minZ + i))))).ToList();
        var rimCells = rims.Select(x =>
        {
            TerrainDef own = tg.TerrainAt(x);
            int ownQueue = own != null ? tg.GetMaterial(own, x.IsPolluted(map), tg.ColorAt(x)).renderQueue : -1;
            // Past the rock outline the root fill draws the ground seen beside the rim.
            var root = LayerMaterialsIn(map, rootType, x);
            return new
            {
                cell = x.ToString(), terrain = own?.defName, ownQueue,
                tile = CapMaterialsIn(map, x).Any(IsAtlasTile),
                coverQueue = root.Select(m => m.renderQueue).DefaultIfEmpty(-1).Max(),
            };
        }).ToList();
        bool massTile = CapMaterialsIn(map, massRim).Any(IsAtlasTile);
        c.Event("rim-rock", new { massRim = massRim.ToString(), massTile, rimCells });

        // Queue order on a mountain top rim cell: field < tile, all below cutout.
        int cutout = ShaderDatabase.Cutout.renderQueue;
        List<Material> massRimMats = CapMaterialsIn(map, massRim);
        int tileQueue = massRimMats.Where(IsAtlasTile).Select(m => m.renderQueue).DefaultIfEmpty(-1).Min();
        int capMaxQueue = massRimMats.Select(m => m.renderQueue).DefaultIfEmpty(-1).Max();

        // Flat rock: the mountain top field is the flat rock material, not the rough terrain.
        IntVec3 massIn = Up(map, Thick.CenterCell);
        List<Material> massInMats = CapMaterialsIn(map, massIn);
        bool flatField = massInMats.Any(m => m.name.StartsWith("AB_FlatRockField_"))
            && !massInMats.Any(m => m.mainTexture != null && m.mainTexture.name.Contains("Rough"));

        // An interior mass cell beside soil and the west rim column: field, meadow fade, rock fade, cap snow.
        var fadeClones = AccessTools.Field(capType, "fadeClones")?.GetValue(null) as Dictionary<Material, Material>;
        IntVec3 massBeside = Up(map, new IntVec3(Soil.minX - 1, 0, Soil.minZ + 2));
        List<Material> besideMats = CapMaterialsIn(map, massBeside);
        int fieldQueue = besideMats.Where(m => m.name.StartsWith("AB_FlatRockField_")).Select(m => m.renderQueue).DefaultIfEmpty(-1).Max();
        int meadowQueue = besideMats.Where(m => fadeClones != null && fadeClones.ContainsValue(m)).Select(m => m.renderQueue).DefaultIfEmpty(-1).Max();
        int rockFadeQueue = besideMats.Where(m => m.name.StartsWith("AB_FlatRockFade_")).Select(m => m.renderQueue).DefaultIfEmpty(-1).Max();
        Material rockFadeMat = besideMats.FirstOrDefault(m => m.name.StartsWith("AB_FlatRockFade_"));
        var rockFadeTris = CellTriangles(map, typeof(SectionLayer_ABMountainCap), massBeside, m => m == rockFadeMat);
        int rockFadeVerts = rockFadeTris.SelectMany(t => t).Distinct().Count();
        Vector3 centre = new Vector3(massBeside.x + 0.5f, 0f, massBeside.z + 0.5f);
        bool rockFadePie = rockFadeTris.Count == 8 && rockFadeTris.All(t => t.Any(v => Mathf.Abs(v.x - centre.x) < 0.001f && Mathf.Abs(v.z - centre.z) < 0.001f));
        // The fan's opaque perimeter points face the rim: a cardinal rim neighbour claims its edge's three points, a
        // diagonal one its corner, and the centre stays clear (SectionLayer_Terrain's coverage).
        var isRimTile = AccessTools.Method(capType, "IsRimTileCell");
        bool RimAt(int dx, int dz) => isRimTile != null
            && (bool)isRimTile.Invoke(null, new object[] { map, ABBands.CompOf(map), massBeside + new IntVec3(dx, 0, dz) });
        var alphaAt = new Dictionary<Vector2, byte>();
        foreach (var t in CellTriangleColours(map, typeof(SectionLayer_ABMountainCap), massBeside, m => m == rockFadeMat))
            foreach (var (pos, col) in t)
                alphaAt[new Vector2(Mathf.Round((pos.x - massBeside.x) * 2f) / 2f, Mathf.Round((pos.z - massBeside.z) * 2f) / 2f)] = col.a;
        bool rimN = RimAt(0, 1), rimS = RimAt(0, -1), rimE = RimAt(1, 0), rimW = RimAt(-1, 0);
        var expectOpaque = new Dictionary<Vector2, bool>
        {
            { new Vector2(0f, 0f), rimS || rimW || RimAt(-1, -1) }, { new Vector2(0f, 0.5f), rimW }, { new Vector2(0f, 1f), rimN || rimW || RimAt(-1, 1) },
            { new Vector2(0.5f, 1f), rimN }, { new Vector2(1f, 1f), rimN || rimE || RimAt(1, 1) }, { new Vector2(1f, 0.5f), rimE },
            { new Vector2(1f, 0f), rimS || rimE || RimAt(1, -1) }, { new Vector2(0.5f, 0f), rimS }, { new Vector2(0.5f, 0.5f), false },
        };
        bool rockFadeSides = alphaAt.Count == 9 && expectOpaque.Values.Any(v => v)
            && expectOpaque.All(kv => alphaAt.TryGetValue(kv.Key, out byte a) && (a > 0) == kv.Value);
        string[] rockFadeAlpha = alphaAt.OrderBy(kv => kv.Key.y).ThenBy(kv => kv.Key.x).Select(kv => kv.Key + "=" + kv.Value).ToArray();
        string[] rockFadeRim = new[] { "N=" + rimN, "S=" + rimS, "E=" + rimE, "W=" + rimW };
        string rockFadeShader = rockFadeMat?.shader?.name;
        Texture rockFadeAdd = rockFadeMat != null && rockFadeMat.HasProperty(ShaderPropertyIDs.AlphaAddTex) ? rockFadeMat.GetTexture(ShaderPropertyIDs.AlphaAddTex) : null;
        IntVec3 sandIn = Up(map, new IntVec3(Soil.minX + 3, 0, Soil.minZ + 1));
        TerrainDef sandInDef = tg.TerrainAt(sandIn);
        int sandQueue = sandInDef != null ? tg.GetMaterial(sandInDef, false, null).renderQueue : -1;
        int sandRockFade = CapMaterialsIn(map, sandIn).Where(m => m.name.StartsWith("AB_FlatRockFade_")).Select(m => m.renderQueue).DefaultIfEmpty(-1).Max();
        c.Event("rim-queues", new { massRim = massRim.ToString(), tileQueue, capMaxQueue, cutout, flatField,
            massIn = massIn.ToString(), massInMaterials = massInMats.Select(m => m.name + " q" + m.renderQueue).ToArray(),
            massBeside = massBeside.ToString(), fieldQueue, meadowQueue, rockFadeQueue,
            besideMaterials = besideMats.Select(m => m.name + " q" + m.renderQueue).ToArray(),
            sandIn = sandIn.ToString(), sandInDef = sandInDef?.defName, sandQueue, sandRockFade,
            rockFadeShader, rockFadeAdd = rockFadeAdd?.name, rockFadeTris = rockFadeTris.Count, rockFadeVerts, rockFadePie,
            rockFadeAlpha, rockFadeRim });

        // Things on rim cells sit above the cap's geometry there.
        var thingAltitudes = rimThings.Select(t => new
        {
            thing = t.def.defName, cell = t.Position.ToString(), altitude = t.def.altitudeLayer.AltitudeFor(),
            capTop = CapTopIn(map, t.Position), onBalcony = tg.TerrainAt(t.Position) == TerrainDefOf.WoodPlankFloor,
        }).ToList();
        c.Event("rim-things", thingAltitudes);

        // Snow on cap cells: drawn by the cap snow layer, cleared from vanilla's snow there, and the
        // same as vanilla's snow one row in.
        Type capSnowType = AccessTools.TypeByName("AsAboveSoBelow.SectionLayer_ABCapSnow");
        IntVec3 snowMass = Up(map, Thick.CenterCell);
        IntVec3 snowSoilRim = Up(map, new IntVec3(Soil.maxX, 0, Soil.minZ + 4));
        IntVec3 snowSoilIn = Up(map, new IntVec3(Soil.maxX - 1, 0, Soil.minZ + 4));
        IntVec3 snowSoilIn2 = Up(map, new IntVec3(Soil.maxX - 2, 0, Soil.minZ + 4));
        IntVec3 snowFloorRim = Up(map, new IntVec3(Floor.minX + 1, 0, Floor.minZ));
        IntVec3 snowGround = new IntVec3(origin.x + W / 2, 0, origin.z + H - 2);
        IntVec3[] snowCells = { snowMass, snowSoilRim, snowSoilIn, snowSoilIn2, snowFloorRim, snowGround };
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
        // The cap snow's last cell (one row in, under the rock fade) meets vanilla's snow two rows in.
        int rimEdge = CapSnowAlphaAt(map, capSnowType, snowSoilIn, new Vector3(snowSoilIn.x, 0, snowSoilIn.z + 0.5f));
        int inEdge = VanillaSnowAlphaAt(map, snowSoilIn2, new Vector3(snowSoilIn.x, 0, snowSoilIn.z + 0.5f));
        int? capSnowQueue = CapSnowQueue(map, capSnowType, snowSoilRim);
        float capSnowY = CapSnowY(map, capSnowType, snowSoilRim);
        foreach (IntVec3 x in snowCells)
            map.snowGrid.SetDepth(x, 0f);
        var snowOff = snowCells.ToDictionary(x => x.ToString(), x => CapSnowAlpha(map, capSnowType, x));
        bool snowRegenerates = capSnowType != null && snowSection.GetLayer(capSnowType) is SectionLayer snowLayer
            && (snowLayer.relevantChangeTypes & (ulong)MapMeshFlagDefOf.Snow) != 0;
        c.Event("cap-snow", new { mass = snowMass.ToString(), soilRim = snowSoilRim.ToString(), soilIn = snowSoilIn.ToString(), soilIn2 = snowSoilIn2.ToString(),
            floorRim = snowFloorRim.ToString(), ground = snowGround.ToString(), snowOn, snowOff, rimEdge, inEdge, snowDirties, snowRegenerates,
            capSnowQueue, cutout = ShaderDatabase.Cutout.renderQueue, capSnowY });

        // Full-map cap layer regeneration, five passes.
        var times = new List<double>();
        var rootTimes = new List<double>();
        var sections = (Section[,])AccessTools.Field(typeof(MapDrawer), "sections").GetValue(map.mapDrawer);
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
        // The per-cell tests the cap snow and sand run: CapCovers (since the rim's rock fade) against CapDrawsOn.
        double CellTestMs(string name)
        {
            var m = AccessTools.Method(capType, name);
            if (m == null)
                return -1;
            var f = (Func<Map, ABBandMap, IntVec3, bool>)Delegate.CreateDelegate(typeof(Func<Map, ABBandMap, IntVec3, bool>), m);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            foreach (IntVec3 x in map.AllCells)
                f(map, bands, x);
            return sw.Elapsed.TotalMilliseconds;
        }
        CellTestMs("CapCovers");
        CellTestMs("CapDrawsOn");
        double capCoversMs = CellTestMs("CapCovers"), capDrawsOnMs = CellTestMs("CapDrawsOn");
        c.Event("cap-regen-ms", new { sections = sections.Length, cells = map.cellIndices.NumGridCells, capCoversMs, capDrawsOnMs,
            capMedian = times[times.Count / 2], cap = times,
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
        c.Check("the painted laid floor at the drop is a balcony: the cap and the rock root fill draw nothing on it", balcony,
            new { cell = paintedRim.ToString(), cap = balconyCap.Count, rootFill = balconyRoot.Count });
        c.Check("the cap draws the rock's edge tile on a mountain top rim cell", massTile, new { massRim = massRim.ToString() });
        foreach (var r in rimCells)
        {
            c.Check("rim cell " + r.cell + " (" + r.terrain + ") is rock: the cap draws the edge tile there", r.tile);
            c.Check("no corner of rim cell " + r.cell + " (" + r.terrain + ") shows its own terrain: something covers it above it",
                r.ownQueue > 0 && r.coverQueue > r.ownQueue, new { r.ownQueue, r.coverQueue });
        }
        c.Check("on a mountain top rim cell the edge tile is queued over the field", tileQueue > 0 && massRimMats.All(m => IsAtlasTile(m) || m.renderQueue < tileQueue),
            new { tileQueue, materials = massRimMats.Select(m => m.name + " q" + m.renderQueue).ToArray() });
        c.Check("every cap material on that rim cell is queued below the cutout family", capMaxQueue > 0 && capMaxQueue < cutout,
            new { capMaxQueue, cutout });
        c.Check("mountain top draws flat rock, not the rock's rough terrain", flatField,
            new { materials = massInMats.Select(m => m.name).ToArray() });
        Pollution(c, map);
        ClippedPollutionFade(c, map);
        RimRockPerSource(c, map, Up(map, new IntVec3(Soil.minX - 1, 0, Soil.minZ + 5)), "mass");
        RimRockPerSource(c, map, Up(map, new IntVec3(Soil.minX + 1, 0, Soil.minZ + 1)), "soil");
        MinedFloors(c, map);
        RockWallCorners(c, map);
        c.Check("beside soil and the rim: field < meadow fade < the rim's rock fade < cap snow < cutout",
            fieldQueue > 0 && meadowQueue > fieldQueue && rockFadeQueue > meadowQueue && capSnowQueue is int cq && cq > rockFadeQueue && cq < cutout,
            new { fieldQueue, meadowQueue, rockFadeQueue, capSnowQueue, cutout });
        c.Check("the rim's rock fade is vanilla's rough stone fade: TerrainFadeRough with its alpha-add noise",
            rockFadeMat != null && rockFadeMat.shader == ShaderDatabase.TerrainFadeRough && rockFadeAdd != null && rockFadeAdd == TexGame.AlphaAddTex,
            new { rockFadeShader, rockFadeAdd = rockFadeAdd?.name });
        c.Check("the rim's rock fade is vanilla's terrain edge fan: 9 verts and 8 triangles meeting the centre per cell",
            rockFadeVerts == 9 && rockFadePie, new { cell = massBeside.ToString(), rockFadeTris = rockFadeTris.Count, rockFadeVerts });
        c.Check("the rim's rock fade is opaque on the rim's side of the cell and clear elsewhere", rockFadeSides,
            new { cell = massBeside.ToString(), rockFadeAlpha, rockFadeRim });
        c.Check("the sand cell one row in from the rim gets the rim's rock fade, over the sand", sandRockFade > sandQueue && sandQueue > 0,
            new { sandIn = sandIn.ToString(), sandInDef = sandInDef?.defName, sandQueue, sandRockFade });
        foreach (IntVec3 x in new[] { snowMass, snowSoilRim, snowSoilIn })
        {
            var on = snowOn[x.ToString()];
            c.Check("snow is drawn over the cap at " + x + " at depth 0.5, and vanilla's snow is cleared there", on.cap > 0 && on.vanilla == 0,
                new { on.cap, on.vanilla });
            c.Check("no cap snow at " + x + " at depth 0", snowOff[x.ToString()] == 0);
        }
        c.Check("vanilla's snow still draws on the floor balcony, two rows in and on the ground floor, and the cap snow does not",
            new[] { snowFloorRim, snowSoilIn2, snowGround }.All(x => snowOn[x.ToString()].vanilla > 0 && snowOn[x.ToString()].cap == 0));
        c.Check("the cap snow and vanilla's snow match on their shared edge", rimEdge > 0 && rimEdge == inEdge, new { rimEdge, inEdge });
        c.Check("a snow depth change dirties the section's snow, and the cap snow layer regenerates on it", snowDirties && snowRegenerates,
            new { snowDirties, snowRegenerates });
        c.Check("cap snow is queued over the cap and below the cutout family, and drawn below conduits",
            capSnowQueue is int q && q > tileQueue && q < ShaderDatabase.Cutout.renderQueue
            && capSnowY > 0f && capSnowY < AltitudeLayer.Conduits.AltitudeFor(), new { capSnowQueue, capSnowY });
        // The sleeping spot and the floor's conduit stand on the laid floor at the drop, a balcony where the cap draws
        // nothing; the soil and mountain top conduits stand on the cap.
        c.Check("two rim things stand on cap cells and two on the floor balcony", thingAltitudes.Count(t => t.onBalcony) == 2
            && thingAltitudes.Count(t => !t.onBalcony) == 2, thingAltitudes.Select(t => t.thing + " " + t.cell + " " + t.onBalcony).ToArray());
        foreach (var t in thingAltitudes)
            c.Check(t.onBalcony ? "the cap draws nothing below a " + t.thing + " on the floor balcony" : "the cap draws below a " + t.thing + " on a rim cell",
                t.onBalcony ? t.capTop == -1f : t.capTop > 0f && t.capTop < t.altitude, new { t.cell, t.capTop, t.altitude, t.onBalcony });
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

    /// <summary>A rim tile with no linked side whose only polluted neighbour is the one to its south west, across a
    /// section edge: that neighbour's fade is clipped away by the tile's mask, so nothing of it may stay in the cap's
    /// rim pollution submesh (vertices with no triangles fail to cook on every rebuild). A: the tile alone; B: the same
    /// tile between two tiles polluted themselves, which must keep their own fades. Needs Biotech. Uses a section of
    /// plain open air, writes pollution silently (no pollution effect next tick), and restores everything after.</summary>
    static void ClippedPollutionFade(Context c, Map map)
    {
        if (!ModsConfig.BiotechActive)
        {
            c.Event("clipped-pollution-skipped", new { reason = "Biotech is not active" });
            return;
        }
        ABBandMap bands = ABBands.CompOf(map);
        TerrainGrid tg = map.terrainGrid;
        // Open air only, with nothing under it, no foundation, temporary terrain or colour, so restoring the top terrain
        // restores the cell.
        bool Free(IntVec3 x) => x.InBounds(map) && bands.BandOf(x) == bands.surfaceBand + 1 && !bands.InGutter(x)
            && x.GetThingList(map).Count == 0 && tg.TerrainAt(x) == ABDefOf.AB_OpenAir && tg.UnderTerrainAt(x) == null
            && tg.FoundationAt(x) == null && tg.TempTerrainAt(x) == null && tg.ColorAt(x) == null;
        CellRect band = bands.RectOfBand(bands.surfaceBand + 1);
        CellRect sec = CellRect.Empty;
        for (int sx = 0; sx + Section.Size <= map.Size.x && sec.IsEmpty; sx += Section.Size)
            for (int sz = (band.minZ / Section.Size + 1) * Section.Size; sz + Section.Size <= band.maxZ && sec.IsEmpty; sz += Section.Size)
            {
                CellRect r = new CellRect(sx, sz, Section.Size, Section.Size);
                if (r.ExpandedBy(2).Cells.All(Free))
                    sec = r;
            }
        if (sec.IsEmpty)
        {
            c.Check("a +1 section of open air with 2 clear cells around it exists for the clipped pollution checks", false);
            return;
        }
        bool sand = ModsConfig.OdysseyActive;
        var was = sec.ExpandedBy(2).Cells.Select(x => (at: x, t: tg.TerrainAt(x), fog: map.fogGrid.IsFogged(x), pol: x.IsPolluted(map),
            snow: map.snowGrid.GetDepth(x), sand: sand ? map.sandGrid.GetDepth(x) : 0f)).ToList();
        SectionLayer cap = map.mapDrawer.SectionAt(sec.CenterCell).GetLayer(typeof(SectionLayer_ABMountainCap));
        List<LayerSubMesh> RimPolluted() => cap.subMeshes.Where(q => q.material != null && q.material.name.StartsWith("AB_FlatRockRimPolluted_")).ToList();
        void Clear()
        {
            foreach (var w in was)
            {
                tg.SetTerrain(w.at, ABDefOf.AB_OpenAir);
                map.fogGrid.Unfog(w.at);
                map.pollutionGrid.SetPolluted(w.at, false, silent: true);
                map.snowGrid.SetDepth(w.at, 0f);
                if (sand)
                    map.sandGrid.SetDepth(w.at, 0f);
            }
        }
        IntVec3 at = new IntVec3(sec.minX + 8, 0, sec.minZ), sw = at + new IntVec3(-1, 0, -1);
        try
        {
            // A. The control first: the tile polluted itself draws its rim pollution.
            Clear();
            tg.SetTerrain(at, ABDefOf.AB_MountainTop);
            tg.SetTerrain(sw, ABDefOf.AB_MountainTop);
            map.pollutionGrid.SetPolluted(at, true, silent: true);
            FloorAboveScenario.Flush(map);
            int controlTris = RimPolluted().Sum(q => q.tris.Count);
            map.pollutionGrid.SetPolluted(at, false, silent: true);
            map.pollutionGrid.SetPolluted(sw, true, silent: true);
            FloorAboveScenario.Flush(map);
            var badA = FloorAboveScenario.BadSubMeshes(cap.subMeshes);
            int rimVertsA = RimPolluted().Sum(q => q.verts.Count);
            c.Event("clipped-pollution-a", new { section = sec.ToString(), at = at.ToString(), sw = sw.ToString(), controlTris, rimVerts = rimVertsA, bad = badA });
            c.Check("a rim tile whose only polluted neighbour's fade is clipped away leaves no rim pollution vertices, and no cap submesh has vertices without triangles",
                controlTris > 0 && rimVertsA == 0 && badA.Count == 0, new { controlTris, rimVerts = rimVertsA, bad = badA });

            // B. The same tile between two tiles three cells away that are polluted themselves.
            IntVec3 a = at + new IntVec3(-3, 0, 0), b = at, cc = at + new IntVec3(3, 0, 0);
            Clear();
            foreach (IntVec3 x in new[] { a, b, cc, sw })
                tg.SetTerrain(x, ABDefOf.AB_MountainTop);
            map.pollutionGrid.SetPolluted(a, true, silent: true);
            map.pollutionGrid.SetPolluted(cc, true, silent: true);
            FloorAboveScenario.Flush(map);
            int before = RimPolluted().Sum(q => q.verts.Count);
            map.pollutionGrid.SetPolluted(sw, true, silent: true);
            FloorAboveScenario.Flush(map);
            var subs = RimPolluted();
            int after = subs.Sum(q => q.verts.Count);
            int inB = subs.Sum(q => q.verts.Count(v => v.x > b.x + 0.001f && v.x < b.x + 0.999f && v.z > b.z + 0.001f && v.z < b.z + 0.999f));
            bool indices = subs.All(q => q.tris.All(i => i < q.verts.Count));
            var badB = FloorAboveScenario.BadSubMeshes(cap.subMeshes);
            c.Event("clipped-pollution-b", new { a = a.ToString(), b = b.ToString(), c = cc.ToString(), before, after, inB, indices, bad = badB });
            c.Check("a clipped pollution fade between two polluted rim tiles leaves their fades whole and nothing inside its own cell",
                before > 0 && after == before && inB == 0 && indices && badB.Count == 0, new { before, after, inB, indices, bad = badB });
        }
        finally
        {
            foreach (var w in was)
            {
                tg.SetTerrain(w.at, w.t);
                map.pollutionGrid.SetPolluted(w.at, w.pol, silent: true);
                map.snowGrid.SetDepth(w.at, w.snow);
                if (sand)
                    map.sandGrid.SetDepth(w.at, w.sand);
                if (w.fog)
                    map.fogGrid.Refog(CellRect.SingleCell(w.at));
            }
            FloorAboveScenario.Flush(map);
        }
    }

    /// <summary>Pollution on an interior mountain top cell, as vanilla draws it on stone floors: the flat rock
    /// with the rough stone pollution overlay (TerrainFadeRoughLinearAdd), not drawn under snow or sand of 0.4 or
    /// more or while the gravship controller hides pollution. Polluted soil beside it fades on in its polluted
    /// material, and in its clean one under snow. On a polluted plateau the rim tile and the rim's rock fade one row in
    /// draw the pollution too. Needs Biotech; the sand check needs Odyssey.</summary>
    static void Pollution(Context c, Map map)
    {
        if (!ModsConfig.BiotechActive)
        {
            c.Event("rim-pollution-skipped", new { reason = "Biotech is not active" });
            return;
        }
        IntVec3 cell = Up(map, new IntVec3(Soil.minX - 1, 0, Soil.minZ + 4));
        bool Polluted(List<Material> mats) => mats.Any(m => m.name.StartsWith("AB_FlatRockPolluted_"));
        bool Clean(List<Material> mats) => mats.Any(m => m.name.StartsWith("AB_FlatRockField_"));
        PropertyInfo hide = AccessTools.Property(typeof(WorldComponent_GravshipController), "DisableDrawingPollution");
        bool hideWas = WorldComponent_GravshipController.DisableDrawingPollution;
        IntVec3 soilCell = cell + IntVec3.East;
        IntVec3 plateauRim = Up(map, new IntVec3(Soil.minX - 2, 0, Soil.minZ + 3)), plateauIn = Up(map, new IntVec3(Soil.minX - 1, 0, Soil.minZ + 5));
        var plateau = GenAdj.CellsAdjacent8Way(new TargetInfo(plateauRim, map)).Concat(GenAdj.CellsAdjacent8Way(new TargetInfo(plateauIn, map)))
            .Concat(new[] { plateauRim, plateauIn }).Where(x => x.InBounds(map)).Distinct().ToList();
        List<Material> clean = CapMaterialsIn(map, cell);
        try
        {
            // The soil beside it fades onto the mass in its vanilla material: polluted, but clean under snow of 0.4 or
            // more (DrawsPolluted).
            var fadeClones = AccessTools.Field(typeof(SectionLayer_ABMountainCap), "fadeClones")?.GetValue(null) as Dictionary<Material, Material>;
            TerrainDef soilDef = map.terrainGrid.TerrainAt(soilCell);
            Material soilClean = map.terrainGrid.GetMaterial(soilDef, false, null), soilPolluted = map.terrainGrid.GetMaterial(soilDef, true, null);
            Material CloneOf(Material src) => fadeClones != null && src != null && fadeClones.TryGetValue(src, out Material m) ? m : null;
            map.pollutionGrid.SetPolluted(soilCell, true);
            List<Material> soilFadePolluted = CapMaterialsIn(map, cell);
            map.snowGrid.SetDepth(soilCell, 0.5f);
            List<Material> soilFadeSnowy = CapMaterialsIn(map, cell);
            map.snowGrid.SetDepth(soilCell, 0f);
            map.pollutionGrid.SetPolluted(soilCell, false);
            bool pollutedFade = CloneOf(soilPolluted) is Material pf && soilFadePolluted.Contains(pf);
            bool snowyClean = CloneOf(soilClean) is Material cf && soilFadeSnowy.Contains(cf)
                && !(CloneOf(soilPolluted) is Material pf2 && soilFadeSnowy.Contains(pf2));
            c.Event("rim-pollution-soil-fade", new { soilCell = soilCell.ToString(), soil = soilDef?.defName,
                polluted = soilFadePolluted.Select(m => m.name).ToArray(), snowy = soilFadeSnowy.Select(m => m.name).ToArray() });
            c.Check("polluted soil fades onto the mountain top beside it in its polluted material", pollutedFade && soilPolluted != soilClean);
            c.Check("polluted soil under snow of 0.4 or more fades onto the mountain top in its clean material, as vanilla", snowyClean);

            map.pollutionGrid.SetPolluted(cell, true);
            List<Material> polluted = CapMaterialsIn(map, cell);
            IntVec3 beside = cell + IntVec3.South;
            List<Material> besideMats = CapMaterialsIn(map, beside);
            bool besideFade = besideMats.Any(m => m.name.StartsWith("AB_FlatRockPollutedFade_")) && Clean(besideMats) && !Polluted(besideMats);
            Material pm = polluted.FirstOrDefault(m => m.name.StartsWith("AB_FlatRockPolluted_"));
            Texture burn = pm != null && pm.HasProperty(ShaderPropertyIDs.BurnTex) ? pm.GetTexture(ShaderPropertyIDs.BurnTex) : null;
            bool vanillaShader = pm != null && pm.shader == ShaderTypeDefOf.TerrainFadeRoughLinearAdd.Shader;
            map.snowGrid.SetDepth(cell, 0.5f);
            List<Material> snowy = CapMaterialsIn(map, cell);
            map.snowGrid.SetDepth(cell, 0f);
            List<Material> sandy = null;
            float sandDepth = -1f;
            if (ModsConfig.OdysseyActive)
            {
                map.sandGrid.SetDepth(cell, 0.5f);
                sandDepth = cell.GetSandDepth(map);
                sandy = CapMaterialsIn(map, cell);
                map.sandGrid.SetDepth(cell, 0f);
            }
            hide.SetValue(null, true);
            List<Material> hidden = CapMaterialsIn(map, cell);
            hide.SetValue(null, hideWas);
            c.Event("rim-pollution", new { cell = cell.ToString(), terrain = map.terrainGrid.TerrainAt(cell)?.defName,
                clean = clean.Select(m => m.name).ToArray(), polluted = polluted.Select(m => m.name).ToArray(),
                snowy = snowy.Select(m => m.name).ToArray(), sandy = sandy?.Select(m => m.name).ToArray(), sandDepth,
                hidden = hidden.Select(m => m.name).ToArray(), burn = burn?.name, shader = pm?.shader?.name });
            c.Check("an unpolluted mountain top cell draws the plain flat rock", Clean(clean) && !Polluted(clean));
            c.Check("a polluted mountain top cell draws the flat rock with vanilla's stone pollution overlay",
                Polluted(polluted) && !Clean(polluted) && vanillaShader && burn != null && burn.name == "RoughStonePollutionOverlay",
                new { burn = burn?.name, shader = pm?.shader?.name });
            c.Check("pollution is not drawn under snow of 0.4 or more, as vanilla", Clean(snowy) && !Polluted(snowy));
            if (sandy != null)
                c.Check("pollution is not drawn under sand of 0.4 or more, as vanilla", sandDepth >= 0.4f && Clean(sandy) && !Polluted(sandy),
                    new { sandDepth, sandy = sandy.Select(m => m.name).ToArray() });
            else
                c.Event("rim-pollution-sand-skipped", new { reason = "Odyssey is not active" });
            c.Check("pollution is not drawn while the gravship controller hides it, as vanilla", Clean(hidden) && !Polluted(hidden),
                new { hidden = hidden.Select(m => m.name).ToArray() });
            c.Check("pollution fades onto the clean mountain top beside it", besideFade,
                new { beside = beside.ToString(), materials = besideMats.Select(m => m.name).ToArray() });
            map.pollutionGrid.SetPolluted(cell, false);

            // A polluted plateau shows its pollution to the drop: the rim tile's flat interior and the rim's rock fade one
            // row in both draw vanilla's stone pollution.
            foreach (IntVec3 x in plateau)
                map.pollutionGrid.SetPolluted(x, true);
            // By triangle centroid: an overlay whose linked sides run to the cell edge can have no vertex strictly inside.
            List<Material> rimMats = LayerMaterialsIn(map, typeof(SectionLayer_ABMountainCap), plateauRim), innerMats = CapMaterialsIn(map, plateauIn);
            Material rimOverlay = rimMats.FirstOrDefault(m => m.name.StartsWith("AB_FlatRockRimPolluted_"));
            Texture rimBurn = rimOverlay != null && rimOverlay.HasProperty(ShaderPropertyIDs.BurnTex) ? rimOverlay.GetTexture(ShaderPropertyIDs.BurnTex) : null;
            // Snow over the whole plateau: each rim tile's fade is drawn as that tile draws.
            foreach (IntVec3 x in plateau)
                map.snowGrid.SetDepth(x, 0.5f);
            List<Material> rimSnowy = LayerMaterialsIn(map, typeof(SectionLayer_ABMountainCap), plateauRim), inSnowy = CapMaterialsIn(map, plateauIn);
            var rimSnowyVerts = RimOverlayVerts(map, plateauRim);
            foreach (IntVec3 x in plateau)
                map.snowGrid.SetDepth(x, 0f);
            c.Event("rim-pollution-plateau", new { rim = plateauRim.ToString(), inner = plateauIn.ToString(),
                rimMats = rimMats.Select(m => m.name).ToArray(), innerMats = innerMats.Select(m => m.name).ToArray(),
                rimSnowy = rimSnowy.Select(m => m.name).ToArray(), inSnowy = inSnowy.Select(m => m.name).ToArray() });
            c.Check("a polluted rim cell draws vanilla's stone pollution over its edge tile",
                rimMats.Any(IsAtlasTile) && rimOverlay != null && rimOverlay.shader == ShaderTypeDefOf.TerrainFadeRoughLinearAdd.Shader
                && rimBurn != null && rimBurn.name == "RoughStonePollutionOverlay" && rimOverlay.renderQueue > rimMats.Where(IsAtlasTile).Max(m => m.renderQueue),
                new { rimMats = rimMats.Select(m => m.name + " q" + m.renderQueue).ToArray(), burn = rimBurn?.name });
            c.Check("the rim's rock fade onto a polluted cell one row in carries the pollution, with no clean fade",
                innerMats.Any(m => m.name.StartsWith("AB_FlatRockFadePolluted_")) && !innerMats.Any(m => m.name.StartsWith("AB_FlatRockFade_")),
                new { innerMats = innerMats.Select(m => m.name).ToArray() });
            c.Check("under snow of 0.4 or more on the plateau the rock fade is drawn clean, as vanilla",
                inSnowy.Any(m => m.name.StartsWith("AB_FlatRockFade_")) && !inSnowy.Any(m => m.name.StartsWith("AB_FlatRockFadePolluted_")),
                new { inSnowy = inSnowy.Select(m => m.name).ToArray() });
            // A snowy rim cell is drawn clean; its polluted neighbours fade onto it, clear at its centre.
            int snowyCentre = rimSnowyVerts.Where(v => Mathf.Abs(v.uv.x - 0.5f) < 0.01f && Mathf.Abs(v.uv.y - 0.5f) < 0.01f).Select(v => (int)v.a).DefaultIfEmpty(0).Max();
            c.Check("under snow of 0.4 or more a polluted rim tile is drawn clean, with only its neighbours' pollution fading onto it",
                snowyCentre == 0, new { snowyCentre, rimSnowy = rimSnowy.Select(m => m.name).ToArray() });
            RimOverlayChecks(c, map, plateauRim, plateauIn);
            RimInnerBoundaryChecks(c, map, plateauIn, "mass");
            RimInnerBoundaryChecks(c, map, Up(map, new IntVec3(Soil.minX + 1, 0, Soil.minZ + 1)), "soil");
            RimInnerBoundaryChecks(c, map, Up(map, new IntVec3(Soil.maxX - 1, 0, Soil.minZ + 3)), "soil");
        }
        finally
        {
            if (ModsConfig.OdysseyActive)
                map.sandGrid.SetDepth(cell, 0f);
            map.snowGrid.SetDepth(cell, 0f);
            map.pollutionGrid.SetPolluted(cell, false);
            map.pollutionGrid.SetPolluted(soilCell, false);
            map.snowGrid.SetDepth(soilCell, 0f);
            foreach (IntVec3 x in plateau)
            {
                map.pollutionGrid.SetPolluted(x, false);
                map.snowGrid.SetDepth(x, 0f);
            }
            hide.SetValue(null, hideWas);
        }
    }

    /// <summary>The rim pollution overlay's vertices over the cell (by triangle centroid), as cell fractions with alpha.</summary>
    static List<(Vector2 uv, byte a)> RimOverlayVerts(Map map, IntVec3 cell) =>
        CellTriangleColours(map, typeof(SectionLayer_ABMountainCap), cell, m => m != null && m.name.StartsWith("AB_FlatRockRimPolluted_"))
            .SelectMany(t => t).Select(v => (new Vector2(v.pos.x - cell.x, v.pos.z - cell.z), v.col.a)).ToList();

    /// <summary>The rim pollution overlay's geometry on a polluted plateau: it stays inside the tile's outline and lip on
    /// open sides, out of a corner's rounded notch, does not invert on a one-cell north-south ridge, and fades from a
    /// polluted rim cell onto a clean one beside it. Terrain and pollution are restored after.</summary>
    static void RimOverlayChecks(Context c, Map map, IntVec3 rim, IntVec3 inner)
    {
        Type capType = typeof(SectionLayer_ABMountainCap);
        var linkedM = AccessTools.Method(capType, "Linked");
        var rimTileM = AccessTools.Method(capType, "IsRimTileCell");
        bool Linked(IntVec3 x) => (bool)linkedM.Invoke(null, new object[] { map, x });
        bool RimTile(IntVec3 x) => (bool)rimTileM.Invoke(null, new object[] { map, ABBands.CompOf(map), x });
        TerrainGrid tg = map.terrainGrid;
        TerrainDef air = ABDefOf.AB_OpenAir;
        const float Inset = 0.25f, InsetSouth = 0.55f;

        // Open sides: nothing visible within the outline and lip.
        bool w = Linked(rim + IntVec3.West), e = Linked(rim + IntVec3.East), so = Linked(rim + IntVec3.South), n = Linked(rim + IntVec3.North);
        var verts = RimOverlayVerts(map, rim);
        var outside = verts.Where(v => v.a > 0 && ((!w && v.uv.x <= Inset + 0.001f) || (!e && v.uv.x >= 1f - Inset - 0.001f)
            || (!so && v.uv.y <= InsetSouth + 0.001f) || (!n && v.uv.y >= 1f - Inset - 0.001f))).Select(v => v.uv + " a" + v.a).ToArray();
        c.Check("the rim pollution overlay is opaque inside the tile and clear over its outline and lip on open sides",
            verts.Any(v => v.a == 255) && outside.Length == 0 && !(w && e && so && n),
            new { rim = rim.ToString(), open = new { w = !w, e = !e, s = !so, n = !n }, outside, verts = verts.Count });

        // A corner whose two sides link but whose diagonal does not shows the tile's rounded notch: no pollution in it.
        var corners = new[] { (dx: -1, dz: -1), (dx: -1, dz: 1), (dx: 1, dz: 1), (dx: 1, dz: -1) };
        IntVec3 notchDiag = IntVec3.Invalid;
        (int dx, int dz) notch = (0, 0);
        foreach (var k in corners)
        {
            IntVec3 d = rim + new IntVec3(k.dx, 0, k.dz);
            if (Linked(rim + new IntVec3(k.dx, 0, 0)) && Linked(rim + new IntVec3(0, 0, k.dz)) && d.InBounds(map)
                && d.GetEdifice(map) == null && tg.TerrainAt(d) != air && !ABBands.ShowsBelow(tg.TerrainAt(d)))
            {
                notchDiag = d;
                notch = k;
                break;
            }
        }
        if (notchDiag.IsValid)
        {
            TerrainDef was = tg.TerrainAt(notchDiag);
            tg.SetTerrain(notchDiag, air);
            try
            {
                var nv = RimOverlayVerts(map, rim);
                Vector2 corner = new Vector2(notch.dx > 0 ? 1f : 0f, notch.dz > 0 ? 1f : 0f);
                var inNotch = nv.Where(v => v.a > 0 && Mathf.Max(Mathf.Abs(v.uv.x - corner.x), Mathf.Abs(v.uv.y - corner.y)) <= Inset + 0.001f)
                    .Select(v => v.uv + " a" + v.a).ToArray();
                c.Check("the rim pollution overlay stays out of a corner's rounded notch (both sides linked, the diagonal open)",
                    nv.Any(v => v.a > 0) && inNotch.Length == 0, new { rim = rim.ToString(), diagonal = notchDiag.ToString(), inNotch });
            }
            finally
            {
                tg.SetTerrain(notchDiag, was);
            }
        }
        else
            c.Event("rim-pollution-notch-skipped", new { rim = rim.ToString(), reason = "no corner with both sides linked and a solid diagonal" });

        // A one-cell north-south ridge: the south lip and north outline insets overlap the fades; nothing inverts.
        IntVec3 ridgeN = inner + IntVec3.North, ridgeS = inner + IntVec3.South;
        TerrainDef wasN = tg.TerrainAt(ridgeN), wasS = tg.TerrainAt(ridgeS);
        tg.SetTerrain(ridgeN, air);
        tg.SetTerrain(ridgeS, air);
        try
        {
            var tris = CellTriangleColours(map, capType, inner, m => m != null && m.name.StartsWith("AB_FlatRockRimPolluted_"));
            // The cap's winding (SW, NW, NE) has a negative signed area; an inverted row flips it.
            float Area((Vector3 pos, Color32 col)[] t) =>
                (t[1].pos.x - t[0].pos.x) * (t[2].pos.z - t[0].pos.z) - (t[1].pos.z - t[0].pos.z) * (t[2].pos.x - t[0].pos.x);
            int flipped = tris.Count(t => Area(t) > 1e-5f);
            var rv = tris.SelectMany(t => t).Where(v => v.col.a > 0).Select(v => v.pos.z - inner.z).ToList();
            bool inBand = rv.Count > 0 && rv.All(z => z > InsetSouth + 0.001f && z < 1f - Inset - 0.001f);
            c.Check("on a one-cell north-south ridge the rim pollution overlay stays between the lip and the outline without inverting",
                tris.Count > 0 && flipped == 0 && inBand, new { cell = inner.ToString(), tris = tris.Count, flipped, zs = rv.Distinct().OrderBy(z => z).ToArray() });
        }
        finally
        {
            tg.SetTerrain(ridgeN, wasN);
            tg.SetTerrain(ridgeS, wasS);
        }

        // Pollution ending between two rim cells fades onto the clean one, as vanilla, instead of stopping at the edge.
        IntVec3 clean = GenAdj.CardinalDirections.Select(d => rim + d).FirstOrDefault(x => x.InBounds(map) && RimTile(x) && x.IsPolluted(map));
        if (clean.IsValid && clean != IntVec3.Zero)
        {
            map.pollutionGrid.SetPolluted(clean, false);
            try
            {
                var cv = RimOverlayVerts(map, clean);
                IntVec3 toward = rim - clean;
                // Distance from the shared edge, in cell fractions.
                float FromEdge(Vector2 uv) => toward.x > 0 ? 1f - uv.x : toward.x < 0 ? uv.x : toward.z > 0 ? 1f - uv.y : uv.y;
                int nearEdge = cv.Where(v => FromEdge(v.uv) < 0.2f).Select(v => (int)v.a).DefaultIfEmpty(0).Max();
                int centre = cv.Where(v => Mathf.Abs(v.uv.x - 0.5f) < 0.01f && Mathf.Abs(v.uv.y - 0.5f) < 0.01f).Select(v => (int)v.a).DefaultIfEmpty(0).Max();
                c.Check("pollution ending between two rim cells fades onto the clean one from the shared edge, clear at its centre",
                    nearEdge > 0 && centre == 0, new { polluted = rim.ToString(), clean = clean.ToString(), nearEdge, centre, verts = cv.Count });
            }
            finally
            {
                map.pollutionGrid.SetPolluted(clean, true);
            }
        }
        else
            c.Event("rim-pollution-boundary-skipped", new { rim = rim.ToString(), reason = "no polluted rim tile beside it" });
    }

    /// <summary>Pollution ending between a rim tile and the interior cell beside it fades both ways, as vanilla: the
    /// rim's rock fade onto the cell takes the rim tile's pollution, not the cell's. For each cardinal rim tile beside
    /// <paramref name="inner"/>: with only the rim polluted, the fade's shared edge is polluted and not clean; with only
    /// the cell polluted, it is clean and not polluted. The rim's pollution comes in once, not also by the mass pollution
    /// fade. Fails when the cell has no cardinal rim tile. Pollution around the cell is restored after.</summary>
    static void RimInnerBoundaryChecks(Context c, Map map, IntVec3 inner, string kind)
    {
        var rimTileM = AccessTools.Method(typeof(SectionLayer_ABMountainCap), "IsRimTileCell");
        bool RimTile(IntVec3 x) => x.InBounds(map) && (bool)rimTileM.Invoke(null, new object[] { map, ABBands.CompOf(map), x });
        var area = CellRect.CenteredOn(inner, 2).ClipInsideMap(map).Cells.ToList();
        var was = area.ToDictionary(x => x, x => x.IsPolluted(map));
        var dirs = GenAdj.CardinalDirections.Where(d => RimTile(inner + d)).ToList();
        c.Check("the fixture has a cardinal rim tile beside the interior " + kind + " cell " + inner,
            dirs.Count > 0 && !RimTile(inner), new { kind, inner = inner.ToString(), dirs = dirs.Count, innerIsRim = RimTile(inner) });
        if (dirs.Count == 0 || RimTile(inner))
            return;
        // The highest alpha of a material's fade vertices at the midpoint of the edge shared with the rim tile.
        int EdgeAlpha(IntVec3 d, string prefix)
        {
            Vector2 mid = new Vector2(0.5f + 0.5f * d.x, 0.5f + 0.5f * d.z);
            return CellTriangleColours(map, typeof(SectionLayer_ABMountainCap), inner, m => m != null && m.name.StartsWith(prefix))
                .SelectMany(t => t).Where(v => (new Vector2(v.pos.x - inner.x, v.pos.z - inner.z) - mid).sqrMagnitude < 1e-4f)
                .Select(v => (int)v.col.a).DefaultIfEmpty(0).Max();
        }
        try
        {
            var rimPolluted = new List<object>();
            var innerPolluted = new List<object>();
            bool rimOk = true, innerOk = true, onceOk = true;
            foreach (IntVec3 d in dirs)
            {
                foreach (IntVec3 x in area)
                    map.pollutionGrid.SetPolluted(x, false);
                map.pollutionGrid.SetPolluted(inner + d, true);
                int p1 = EdgeAlpha(d, "AB_FlatRockFadePolluted_"), c1 = EdgeAlpha(d, "AB_FlatRockFade_");
                // Pollution comes in once: the rim's polluted rock fade, not also the mass pollution fade under it.
                int under = EdgeAlpha(d, "AB_FlatRockPollutedFade_");
                rimOk &= p1 == 255 && c1 == 0;
                onceOk &= under == 0;
                rimPolluted.Add(new { dir = d.ToString(), polluted = p1, clean = c1, pollutionFade = under });
                map.pollutionGrid.SetPolluted(inner + d, false);
                map.pollutionGrid.SetPolluted(inner, true);
                int p2 = EdgeAlpha(d, "AB_FlatRockFadePolluted_"), c2 = EdgeAlpha(d, "AB_FlatRockFade_");
                innerOk &= c2 == 255 && p2 == 0;
                innerPolluted.Add(new { dir = d.ToString(), polluted = p2, clean = c2 });
            }
            c.Check("a polluted rim tile's rock fade carries its pollution onto the clean " + kind + " cell beside it, with no clean fade over it",
                rimOk, new { inner = inner.ToString(), sides = rimPolluted });
            c.Check("a clean rim tile's rock fade onto the polluted " + kind + " cell beside it is clean, as vanilla fades clean onto polluted",
                innerOk, new { inner = inner.ToString(), sides = innerPolluted });
            c.Check("a polluted rim tile's pollution is drawn onto the clean " + kind + " cell beside it by exactly one fade",
                onceOk, new { inner = inner.ToString(), sides = rimPolluted });
        }
        finally
        {
            foreach (var kv in was)
                map.pollutionGrid.SetPolluted(kv.Key, kv.Value);
        }
    }

    /// <summary>The rim's rock fade onto an interior cell is in each rim tile's own rock, not the cell's: with limestone
    /// under a cardinal rim tile and granite under <paramref name="inner"/>, the fade's shared edge is limestone and not
    /// granite. Fails when the cell has no cardinal rim tile or the ground cells are taken. Removes the rocks after.</summary>
    static void RimRockPerSource(Context c, Map map, IntVec3 inner, string kind)
    {
        var rimTileM = AccessTools.Method(typeof(SectionLayer_ABMountainCap), "IsRimTileCell");
        bool RimTile(IntVec3 x) => x.InBounds(map) && (bool)rimTileM.Invoke(null, new object[] { map, ABBands.CompOf(map), x });
        int slot = ABBands.CompOf(map).Slot;
        IntVec3 d = GenAdj.CardinalDirections.FirstOrDefault(x => RimTile(inner + x));
        IntVec3 rimGround = inner + d + new IntVec3(0, 0, -slot), innerGround = inner + new IntVec3(0, 0, -slot);
        ThingDef limestone = DefDatabase<ThingDef>.GetNamed("Limestone"), granite = ThingDefOf.Granite;
        bool fixture = d != IntVec3.Zero && !RimTile(inner) && rimGround.GetEdifice(map) == null && innerGround.GetEdifice(map) == null;
        c.Check("the fixture has a cardinal rim tile beside the interior " + kind + " cell " + inner + " with free ground under both", fixture,
            new { inner = inner.ToString(), dir = d.ToString(), rimGround = rimGround.ToString(), innerGround = innerGround.ToString() });
        if (!fixture)
            return;
        var spawned = new List<Thing> { GenSpawn.Spawn(limestone, rimGround, map), GenSpawn.Spawn(granite, innerGround, map) };
        map.roofCollapseBuffer.Clear();
        try
        {
            Vector2 mid = new Vector2(0.5f + 0.5f * d.x, 0.5f + 0.5f * d.z);
            int EdgeAlpha(string name) => CellTriangleColours(map, typeof(SectionLayer_ABMountainCap), inner, m => m != null && m.name == name)
                .SelectMany(t => t).Where(v => (new Vector2(v.pos.x - inner.x, v.pos.z - inner.z) - mid).sqrMagnitude < 1e-4f)
                .Select(v => (int)v.col.a).DefaultIfEmpty(0).Max();
            int lime = EdgeAlpha("AB_FlatRockFade_Limestone"), gran = EdgeAlpha("AB_FlatRockFade_Granite");
            c.Event("rim-rock-per-source", new { kind, inner = inner.ToString(), dir = d.ToString(), limestone = lime, granite = gran });
            c.Check("the rim's rock fade onto the " + kind + " cell is in the rim tile's own rock, not the cell's", lime == 255 && gran == 0,
                new { limestone = lime, granite = gran });
        }
        finally
        {
            foreach (Thing t in spawned)
                if (t.Spawned)
                    t.DeSpawn();
            map.roofCollapseBuffer.Clear();
        }
    }

    /// <summary>Rough-hewn floor (a rock's mining leave-terrain) keeps vanilla's look: the cap draws no flat rock
    /// field on it. At a drop it is treated as ground: the rock's edge tile, with the rock root fill under it, and one
    /// row in it gets the rim's rock fade. Restores the terrain after.</summary>
    static void MinedFloors(Context c, Map map)
    {
        TerrainGrid tg = map.terrainGrid;
        TerrainDef hewn = ThingDefOf.Granite.building.leaveTerrain;
        Type rootType = AccessTools.TypeByName("AsAboveSoBelow.SectionLayer_ABRockRootFill");
        IntVec3 rim = Up(map, new IntVec3(Soil.minX - 2, 0, Soil.minZ + 3));
        IntVec3 inner = Up(map, new IntVec3(Soil.minX - 1, 0, Soil.minZ + 5));
        TerrainDef rimWas = tg.TerrainAt(rim), innerWas = tg.TerrainAt(inner);
        tg.SetTerrain(rim, hewn);
        tg.SetTerrain(inner, hewn);
        try
        {
            List<Material> rimMats = CapMaterialsIn(map, rim), innerMats = CapMaterialsIn(map, inner);
            List<Material> rootMats = LayerMaterialsIn(map, rootType, rim);
            bool Field(List<Material> mats) => mats.Any(m => m.name.StartsWith("AB_FlatRockField_"));
            bool rimTile = rimMats.Any(IsAtlasTile);
            bool rootUnder = rootMats.Count > 0;
            bool innerFade = innerMats.Any(m => m.name.StartsWith("AB_FlatRockFade_"));
            c.Event("rim-mined-floor", new { hewn = hewn?.defName, rim = rim.ToString(), inner = inner.ToString(),
                rimWas = rimWas?.defName, innerWas = innerWas?.defName,
                rimMats = rimMats.Select(m => m.name).ToArray(), innerMats = innerMats.Select(m => m.name).ToArray(),
                rootMats = rootMats.Select(m => m.name).ToArray() });
            c.Check("a mined floor keeps vanilla's look: no flat rock field on it", !Field(rimMats) && !Field(innerMats),
                new { rimMats = rimMats.Select(m => m.name).ToArray(), innerMats = innerMats.Select(m => m.name).ToArray() });
            c.Check("a mined floor at a drop is a ground rim: the rock's edge tile with the root fill under it", rimTile && rootUnder,
                new { rimTile, rootUnder });
            c.Check("a mined floor one row in from the rim gets the rim's rock fade", innerFade);
        }
        finally
        {
            tg.SetTerrain(rim, rimWas);
            tg.SetTerrain(inner, innerWas);
        }
    }

    /// <summary>A natural rock wall standing on mountain top: its rounded atlas corners show the flat rock the cap
    /// draws on the open ledge beside it, not the rock's rough terrain. Removes the wall after.</summary>
    static void RockWallCorners(Context c, Map map)
    {
        Type rootType = AccessTools.TypeByName("AsAboveSoBelow.SectionLayer_ABRockRootFill");
        IntVec3 cell = Up(map, Thick.CenterCell);
        Building wall = (Building)GenSpawn.Spawn(ThingDefOf.Granite, cell, map);
        try
        {
            List<Material> mats = LayerMaterialsIn(map, rootType, cell);
            bool flat = mats.Any(m => m.name.StartsWith("AB_FlatRockField_"));
            bool rough = mats.Any(m => m.mainTexture != null && m.mainTexture.name.Contains("Rough"));
            c.Event("rim-wall-corners", new { cell = cell.ToString(), mats = mats.Select(m => m.name + " " + m.mainTexture?.name).ToArray() });
            c.Check("a rock wall on mountain top shows flat rock under its rounded corners, not rough terrain", flat && !rough,
                new { mats = mats.Select(m => m.name).ToArray() });
            if (ModsConfig.BiotechActive)
            {
                // Under a floor-covering edifice the polluted cell does not fade onto its clean neighbours, as vanilla
                // counts it Underwall.
                IntVec3 ledge = GenAdj.CardinalDirections.Select(d => cell + d)
                    .FirstOrDefault(x => x.GetEdifice(map) == null && CapMaterialsIn(map, x).Any(m => m.name.StartsWith("AB_FlatRockField_")));
                map.pollutionGrid.SetPolluted(cell, true);
                List<Material> ledgeMats = ledge.IsValid && ledge != IntVec3.Zero ? CapMaterialsIn(map, ledge) : new List<Material>();
                map.pollutionGrid.SetPolluted(cell, false);
                c.Event("rim-wall-polluted-cell", new { ledge = ledge.ToString(), mats = ledgeMats.Select(m => m.name).ToArray() });
                c.Check("pollution under a rock wall does not fade onto the clean open ledge beside it",
                    ledgeMats.Any(m => m.name.StartsWith("AB_FlatRockField_")) && !ledgeMats.Any(m => m.name.StartsWith("AB_FlatRockPollutedFade_")),
                    new { ledge = ledge.ToString(), mats = ledgeMats.Select(m => m.name).ToArray() });
                foreach (IntVec3 x in GenAdj.CellsAdjacent8Way(new TargetInfo(cell, map)))
                    map.pollutionGrid.SetPolluted(x, true);
                List<Material> pmats = LayerMaterialsIn(map, rootType, cell);
                c.Event("rim-wall-corners-polluted", new { mats = pmats.Select(m => m.name).ToArray() });
                c.Check("a rock wall on a polluted ledge shows the polluted flat rock under its rounded corners",
                    pmats.Any(m => m.name.StartsWith("AB_FlatRockPolluted_")), new { mats = pmats.Select(m => m.name).ToArray() });
            }
        }
        finally
        {
            if (ModsConfig.BiotechActive)
            {
                map.pollutionGrid.SetPolluted(cell, false);
                foreach (IntVec3 x in GenAdj.CellsAdjacent8Way(new TargetInfo(cell, map)))
                    map.pollutionGrid.SetPolluted(x, false);
            }
            wall.canChangeTerrainOnDestroyed = false;
            wall.Destroy(DestroyMode.Vanish);
        }
    }

    /// <summary>An atlas sub-tile (vanilla's MaterialAtlasPool scale), the rock's edge tile.</summary>
    static bool IsAtlasTile(Material m) => Mathf.Abs(m.mainTextureScale.x - 0.1875f) < 0.001f;

    /// <summary>A layer's materials with geometry over the cell, after regenerating its section. Projected
    /// meshes (ABProjectedSectionLayer) are drawn shifted north by their drop.</summary>
    static List<Material> LayerMaterialsIn(Map map, Type layerType, IntVec3 cell)
    {
        var mats = new List<Material>();
        SectionLayer layer = layerType != null ? map.mapDrawer.SectionAt(cell).GetLayer(layerType) : null;
        if (layer == null)
            return mats;
        layer.Regenerate();
        foreach (LayerSubMesh sub in layer.subMeshes)
            if (TriangleIn(sub, 0, cell) && !mats.Contains(sub.material))
                mats.Add(sub.material);
        var projected = layer is ABProjectedSectionLayer
            ? AccessTools.Field(typeof(ABProjectedSectionLayer), "projectedInOrder")?.GetValue(layer) as List<(LayerSubMesh mesh, int drop)>
            : null;
        if (projected != null)
            foreach (var (mesh, drop) in projected)
                if (TriangleIn(mesh, drop, cell) && !mats.Contains(mesh.material))
                    mats.Add(mesh.material);
        return mats;
    }

    /// <summary>The triangles (vertex positions, y dropped) of a layer's meshes with a picked material whose centroid
    /// is inside the cell, after regenerating its section. Only meshes drawn in place (drop 0).</summary>
    static List<Vector3[]> CellTriangles(Map map, Type layerType, IntVec3 cell, Func<Material, bool> pick) =>
        CellTriangleColours(map, layerType, cell, pick).Select(t => t.Select(v => v.pos).ToArray()).ToList();

    /// <summary><see cref="CellTriangles"/> with each vertex's colour.</summary>
    static List<(Vector3 pos, Color32 col)[]> CellTriangleColours(Map map, Type layerType, IntVec3 cell, Func<Material, bool> pick)
    {
        var tris = new List<(Vector3 pos, Color32 col)[]>();
        SectionLayer layer = layerType == null ? null : map.mapDrawer.SectionAt(cell).GetLayer(layerType);
        if (layer == null)
            return tris;
        layer.Regenerate();
        var subs = new List<LayerSubMesh>(layer.subMeshes);
        var projected = layer is ABProjectedSectionLayer
            ? AccessTools.Field(typeof(ABProjectedSectionLayer), "projectedInOrder")?.GetValue(layer) as List<(LayerSubMesh mesh, int drop)>
            : null;
        if (projected != null)
            subs.AddRange(projected.Where(p => p.drop == 0 && !subs.Contains(p.mesh)).Select(p => p.mesh));
        foreach (LayerSubMesh s in subs)
        {
            if (!pick(s.material))
                continue;
            for (int i = 0; i + 2 < s.tris.Count; i += 3)
            {
                var t = new (Vector3 pos, Color32 col)[3];
                for (int k = 0; k < 3; k++)
                {
                    int vi = s.tris[i + k];
                    Vector3 v = s.verts[vi];
                    v.y = 0f;
                    t[k] = (v, vi < s.colors.Count ? s.colors[vi] : new Color32(255, 255, 255, 255));
                }
                Vector3 m = (t[0].pos + t[1].pos + t[2].pos) / 3f;
                if (m.x > cell.x && m.x < cell.x + 1 && m.z > cell.z && m.z < cell.z + 1)
                    tris.Add(t);
            }
        }
        return tris;
    }

    /// <summary>True when a triangle of the mesh, shifted north by <paramref name="drop"/>, has its centroid
    /// inside the cell: a full-cell quad has no vertex strictly inside it.</summary>
    static bool TriangleIn(LayerSubMesh sub, int drop, IntVec3 cell)
    {
        for (int t = 0; t + 2 < sub.tris.Count; t += 3)
        {
            Vector3 m = (sub.verts[sub.tris[t]] + sub.verts[sub.tris[t + 1]] + sub.verts[sub.tris[t + 2]]) / 3f;
            if (Inside(new Vector3(m.x, m.y, m.z + drop), cell))
                return true;
        }
        return false;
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

    /// <summary>The highest altitude of the cap's own triangles in the cell (centroid inside; the drop shadow
    /// excluded), or -1 when it has none there.</summary>
    static float CapTopIn(Map map, IntVec3 cell)
    {
        float top = -1f;
        foreach (LayerSubMesh sub in CapSubMeshesIn(map, cell))
            foreach (int t in TrianglesIn(sub, cell))
                for (int k = 0; k < 3; k++)
                    top = Mathf.Max(top, sub.verts[sub.tris[t * 3 + k]].y);
        return top;
    }

    /// <summary>The submesh's triangles whose centroid is inside the cell.</summary>
    internal static IEnumerable<int> TrianglesIn(LayerSubMesh sub, IntVec3 cell)
    {
        for (int t = 0; t < sub.tris.Count / 3; t++)
        {
            Vector3 m = (sub.verts[sub.tris[t * 3]] + sub.verts[sub.tris[t * 3 + 1]] + sub.verts[sub.tris[t * 3 + 2]]) / 3f;
            if (Inside(m, cell))
                yield return t;
        }
    }

    static IEnumerable<LayerSubMesh> CapSubMeshesIn(Map map, IntVec3 cell)
    {
        SectionLayer layer = map.mapDrawer.SectionAt(cell).GetLayer(typeof(SectionLayer_ABMountainCap));
        layer.Regenerate();
        foreach (LayerSubMesh sub in layer.subMeshes)
            if (sub.material != MatBases.EdgeShadow && TrianglesIn(sub, cell).Any())
                yield return sub;
    }

    static bool Inside(Vector3 v, IntVec3 cell) => v.x > cell.x && v.x < cell.x + 1 && v.z > cell.z && v.z < cell.z + 1;

    static bool Near(Color a, Color b) => Mathf.Abs(a.r - b.r) < 0.01f && Mathf.Abs(a.g - b.g) < 0.01f && Mathf.Abs(a.b - b.b) < 0.01f;

    /// <summary>True when the drop shadow's EdgeShadow mesh shades a vertex inside the cell: in the depth shade
    /// layer since #111, in the cap layer before.</summary>
    static bool ShadowIn(Map map, IntVec3 cell)
    {
        Section s = map.mapDrawer.SectionAt(cell);
        SectionLayer layer = s.GetLayer(AccessTools.TypeByName("AsAboveSoBelow.SectionLayer_ABDepthShade") ?? typeof(SectionLayer_ABMountainCap));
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

// Issue #111: make it obvious that an upper floor sits above something. Uses MountainRimFixture.
//
//   aasb.floor-above  Builds a row of 3x3 blocks on open ground under open air, one per solid kind of the floor above
//                     (built rooftop, thin rock rooftop, mountain top, a floor laid on mass, plateau ground), with at
//                     least 8 open rows north of them. Checks:
//                     - drop shadow: with dimming off, the see-through cells 1, 2 and 3 north of each block are shaded,
//                       darkest first, and a cell 7 rows from any solid is not;
//                     - dimming: a see-through cell's shade is 255 x (1 - setting) per level down, at 0, the default
//                       and 0.3, and changing the setting through the settings window's save path regenerates it;
//                     - sun shadows: a shadow mask covers this floor's solid cells after this floor's own sun shadows
//                       and before every lower-floor sun shadow (a wall on the ground under open air), and a wall on
//                       the plateau block still casts its own;
//                     - with parameter upper=2: from two floors up the thin rock rooftop draws like the mountain top
//                       beside it, lower-floor snow on mass draws over the mass, two levels dim twice, and (Biotech) a
//                       polluted rim on the floor below draws vanilla's stone pollution over its edge tile;
//                     - with Odyssey: sand on a mass cell is drawn by the cap's sand layer and cleared from vanilla's;
//                     - a floor laid 0-2 cells inside a section shades the neighbouring section across the edge (west
//                       and south), and removing it clears the shade;
//                     - a rim cell of a section with no see-through cell gets the finalized rim shade; fog on it
//                       removes the shade and lifting the fog brings it back (this needs the depth shade's FogOfWar
//                       flag), and a rock wall on it removes the shade and mining it brings it back (natural rock
//                       covers the floor, so vanilla dirties Terrain there too), through vanilla's dirty-section update;
//                     - opening a cell two cells across a section edge brings the cap's rock fade, cap snow and cap
//                       sand onto the neighbouring section's cell, and closing it removes them.
//                     Also times full-map regenerations of the new layers (event "regen-ms").
//                     Regeneration cost (PerfChecks): the cap snow skips sections with no snow and the cap sand does
//                     nothing without Odyssey; the dimming overlay of an open section is a few rectangles; every
//                     cap-family layer draws the same with the build's regeneration shortcuts off ("perf-digest" events
//                     hash what each layer draws per section, for comparing builds); floor swaps, paint, pollution and
//                     snow on +1 send no reach flags; an item below dirties only the view of it above; mining a rock that
//                     leaves the cap's rock the same dirties no cap-rock box above. Events "perf-regen-ms",
//                     "perf-dim-verts" and "perf-dirty-counts" hold the timings, vertex counts and dirty counts.
//                     Media ("media" = "1" on a --rendered run, "shotTag" suffix): garden at noon and at night, the
//                     repro wide shot, the snowy rim-north camera, dimming at 0, default and 0.4, the two-floor drop
//                     (upper=2), the review round's from-+2 wall shadow and snow shots ("r2", upper=2), +1's mass
//                     block from +2 ("pfcap", upper=2), a polluted mass rim with the regeneration shortcuts off and on
//                     ("poll", Biotech) and a sand deposit (Odyssey); "shots" picks some of them by name. On a build without
//                     these features, "checks" = "0" records the checks as events so the run still reloads for media.
public sealed class FloorAboveScenario : Rwtf.Scenario
{
    public override string Id => "aasb.floor-above";
    public override string Intent => "Upper floors read as above: drop shadow, lower-floor dimming, no lower sun shadows on solids";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override FixtureProvider Fixture => new MountainRimFixture();
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };

    static IntVec3 origin = IntVec3.Invalid;
    static bool checks = true;

    /// <summary>A check, or with parameter checks=0 (media runs on builds without these features, where a failed
    /// check would stop the reload the shots need) only an event.</summary>
    static void Check(Context c, string name, bool ok, object detail = null)
    {
        if (checks)
            c.Check(name, ok, detail);
        else
            c.Event("check-skipped", new { name, ok, detail });
    }
    const int W = 29, H = 12;
    static readonly string[] Kinds = { "built rooftop", "thin rock rooftop", "mountain top", "laid floor", "plateau ground" };

    static CellRect Block(int k) => new CellRect(origin.x + 1 + 6 * k, origin.z + 1, 3, 3);
    static IntVec3 Up(Map map, IntVec3 x, int floors = 1) => new IntVec3(x.x, 0, x.z + floors * ABBands.CompOf(map).Slot);
    static Type ModType(string name) => AccessTools.TypeByName("AsAboveSoBelow." + name);
    static FieldInfo DimField => AccessTools.Field(typeof(ABSettings), "belowDimPerLevel");

    /// <summary>Sets the dimming as the settings window does: the value, the baked-visual flag, then the mod's
    /// WriteSettings, which regenerates the map mesh. False when the build has no such setting.</summary>
    static bool SetDim(float value)
    {
        FieldInfo f = DimField;
        if (f == null)
            return false;
        f.SetValue(ABMod.Settings, value);
        AccessTools.Field(typeof(ABSettings), "bakedVisualDirty")?.SetValue(null, true);
        LoadedModManager.GetMod<ABMod>().WriteSettings();
        return true;
    }

    /// <summary>Red channel the depth shade draws at (px, pz), or 255 when it draws nothing there. Reads the mesh as
    /// last built; <paramref name="regenerate"/> rebuilds it first.</summary>
    static int ShadeAt(Map map, IntVec3 cell, float px, float pz, bool regenerate = true)
    {
        Type t = ModType("SectionLayer_ABDepthShade");
        SectionLayer layer = map.mapDrawer.SectionAt(cell).GetLayer(t ?? typeof(SectionLayer_ABMountainCap));
        if (regenerate)
            layer.Regenerate();
        // The colour drawn at the point, not a vertex's: flat dimming quads may be merged into larger rectangles.
        int best = 255;
        foreach (LayerSubMesh sub in layer.subMeshes)
        {
            if (sub.material?.shader != MatBases.EdgeShadow.shader || sub.colors.Count != sub.verts.Count)
                continue;
            best = Mathf.Min(best, ColourAt(sub, px, pz));
        }
        return best;
    }

    static IEnumerable<LayerSubMesh> Subs(Map map, IntVec3 cell, Type layerType, bool regenerate)
    {
        SectionLayer layer = map.mapDrawer.SectionAt(cell).GetLayer(layerType);
        if (layer == null)
            yield break;
        if (regenerate)
            layer.Regenerate();
        foreach (LayerSubMesh sub in layer.subMeshes)
            yield return sub;
    }

    static bool HasVertIn(LayerSubMesh sub, IntVec3 cell) =>
        sub.verts.Any(v => v.x > cell.x && v.x < cell.x + 1 && v.z > cell.z && v.z < cell.z + 1);

    /// <summary>True when a vertex lies in the cell or on its edges (shadow quads sit exactly on cell corners).</summary>
    static bool TouchesCell(LayerSubMesh sub, IntVec3 cell) =>
        sub.verts.Any(v => v.x >= cell.x && v.x <= cell.x + 1 && v.z >= cell.z && v.z <= cell.z + 1);

    static bool IsShadowShader(Material m) => m?.shader != null && (m.shader == MatBases.SunShadow.shader || m.shader == MatBases.SunShadowFade.shader);

    /// <summary>True when one of the submesh's quads covers the whole cell (a merged rectangle or the cell's own).</summary>
    static bool QuadCovers(LayerSubMesh sub, IntVec3 cell)
    {
        for (int i = 0; i + 3 < sub.verts.Count; i += 4)
        {
            Vector3 a = sub.verts[i], b = sub.verts[i + 2];
            if (Mathf.Min(a.x, b.x) <= cell.x + 0.01f && Mathf.Max(a.x, b.x) >= cell.x + 0.99f
                && Mathf.Min(a.z, b.z) <= cell.z + 0.01f && Mathf.Max(a.z, b.z) >= cell.z + 0.99f)
                return true;
        }
        return false;
    }

    /// <summary>True when the submesh has a quad whose corners are exactly the cell's.</summary>
    static bool QuadOver(LayerSubMesh sub, IntVec3 cell)
    {
        for (int i = 0; i + 3 < sub.verts.Count; i += 4)
        {
            float minX = Mathf.Min(sub.verts[i].x, sub.verts[i + 2].x), minZ = Mathf.Min(sub.verts[i].z, sub.verts[i + 2].z);
            if (Mathf.Abs(minX - cell.x) < 0.01f && Mathf.Abs(minZ - cell.z) < 0.01f)
                return true;
        }
        return false;
    }

    /// <summary>Brightest red vertex colour among the below layer's cutout prints over the view
    /// cell above the item layer's projected altitude, or -1 when none.</summary>
    static int ItemTint(Map map, IntVec3 view)
    {
        float above = AltitudeLayer.Building.AltitudeFor();
        int best = -1;
        foreach (LayerSubMesh sub in Subs(map, view, typeof(SectionLayer_ABBelowV2), false))
        {
            if (sub.material?.shader != ShaderDatabase.Cutout || sub.colors.Count != sub.verts.Count)
                continue;
            for (int i = 0; i < sub.verts.Count; i++)
            {
                Vector3 v = sub.verts[i];
                if (v.y > above && v.x > view.x - 0.2f && v.x < view.x + 1.2f && v.z > view.z - 0.2f && v.z < view.z + 1.2f)
                    best = Mathf.Max(best, sub.colors[i].r);
            }
        }
        return best;
    }

    static double MedianMs(Map map, Type layerType, int runs = 5)
    {
        if (layerType == null)
            return -1;
        var sections = ((Section[,])AccessTools.Field(typeof(MapDrawer), "sections").GetValue(map.mapDrawer)).Cast<Section>().ToArray();
        var times = new List<double>();
        for (int r = 0; r < runs; r++)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            foreach (Section s in sections)
                s.GetLayer(layerType)?.Regenerate();
            times.Add(sw.Elapsed.TotalMilliseconds);
        }
        times.Sort();
        return times[times.Count / 2];
    }

    public override void Assert(Context c)
    {
        checks = c.Parameter("checks", "1") != "0";
        Map map = c.Map;
        var bands = ABBands.CompOf(map);
        TerrainGrid tg = map.terrainGrid;
        TerrainDef air = ABDefOf.AB_OpenAir;
        int upper = bands.bandCount - 1 - bands.surfaceBand;
        CellRect ground = bands.RectOfBand(bands.surfaceBand);
        origin = IntVec3.Invalid;
        foreach (IntVec3 o in ground.Cells)
        {
            CellRect r = new CellRect(o.x, o.z, W, H);
            if (r.minX < 2 || r.maxX > ground.maxX - 2 || r.minZ < ground.minZ + 2 || r.maxZ > ground.maxZ - 2)
                continue;
            if (r.Cells.All(x => x.GetEdifice(map) == null && map.roofGrid.RoofAt(x) == null && !tg.TerrainAt(x).IsWater
                    && !map.fogGrid.IsFogged(x) && Enumerable.Range(1, upper).All(f => tg.TerrainAt(Up(map, x, f)) == air
                        && Up(map, x, f).GetFirstThing<Thing>(map) == null)))
            {
                origin = o;
                break;
            }
        }
        Check(c, "an open " + W + "x" + H + " ground area with open air on every floor above exists", origin.IsValid);
        if (!origin.IsValid)
            return;
        CellRect garden = new CellRect(origin.x, origin.z, W, H);
        foreach (IntVec3 x in garden)
            foreach (Thing t in x.GetThingList(map).ToList())
                if (!(t is Pawn))
                {
                    if (t.def.destroyable) t.Destroy();
                    else t.DeSpawn();
                }
        RoofDef[] roofs = { RoofDefOf.RoofConstructed, RoofDefOf.RoofRockThin, RoofDefOf.RoofRockThick, RoofDefOf.RoofRockThick, RoofDefOf.RoofRockThick };
        for (int k = 0; k < Kinds.Length; k++)
        {
            CellRect b = Block(k);
            if (k == 0)
                GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Column, ThingDefOf.Steel), b.CenterCell, map);
            else
                GenSpawn.Spawn(ThingDefOf.Granite, b.CenterCell, map);
            foreach (IntVec3 x in b)
                map.roofGrid.SetRoof(x, roofs[k]);
        }
        map.roofCollapseBuffer.Clear();
        // Lower-floor things under open air for the dimming shots: a tree, a chunk, a steel stack.
        IntVec3 low = new IntVec3(origin.x + 2, 0, origin.z + 8);
        GenSpawn.Spawn(ThingDefOf.Plant_TreeOak, low, map);
        GenSpawn.Spawn(ThingMaker.MakeThing(DefDatabase<ThingDef>.GetNamed("ChunkGranite")), low + new IntVec3(3, 0, 0), map);
        Thing steel = ThingMaker.MakeThing(ThingDefOf.Steel);
        steel.stackCount = 75;
        GenSpawn.Spawn(steel, low + new IntVec3(5, 0, 0), map);
        IntVec3 steelView = Up(map, steel.Position);
        // A ground wall beside the floor block, for the sun-shadow checks and shots from two floors up.
        GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.Steel), GroundWallAt(), map);
        foreach (IntVec3 x in Block(3)) tg.SetTerrain(Up(map, x), TerrainDefOf.WoodPlankFloor);
        foreach (IntVec3 x in Block(4)) tg.SetTerrain(Up(map, x), TerrainDefOf.Soil);
        foreach (IntVec3 x in garden)
            for (int f = 1; f <= upper; f++)
                map.fogGrid.Unfog(Up(map, x, f));
        string Row(int z, int f) => new string(Enumerable.Range(0, W).Select(i =>
        {
            TerrainDef t = tg.TerrainAt(Up(map, new IntVec3(origin.x + i, 0, origin.z + z), f));
            return t == air ? '.' : t == ABDefOf.AB_MountainTop ? 'M' : t == ABDefOf.AB_ThinRockRooftop ? 't'
                : t == ABDefOf.AB_RoofSurface ? 'r' : t == TerrainDefOf.Soil ? 's' : t == TerrainDefOf.WoodPlankFloor ? 'f' : '?';
        }).ToArray());
        c.Event("floor-above-garden", new { origin = origin.ToString(), upper, slot = bands.Slot,
            floors = Enumerable.Range(1, upper).Select(f => Enumerable.Range(0, H).Reverse().Select(z => Row(z, f)).ToArray()).ToArray() });

        float? oldDim = DimField?.GetValue(ABMod.Settings) as float?;
        try
        {
            // Drop shadow, dimming off: the south-mid vertex of the cells 1-3 north of each block's centre column.
            SetDim(0f);
            var shades = new Dictionary<string, int[]>();
            foreach (var (kind, k) in Kinds.Select((n, i) => (n, i)))
            {
                CellRect b = Block(k);
                int[] s = Enumerable.Range(1, 3).Select(d =>
                {
                    IntVec3 cell = Up(map, new IntVec3(b.CenterCell.x, 0, b.maxZ + d));
                    return ShadeAt(map, cell, cell.x + 0.5f, cell.z);
                }).ToArray();
                shades[kind] = s;
                Check(c, "drop shadow falls off over 1-3 cells from the " + kind, s[0] <= 200 && s[0] < s[1] && s[1] < s[2] && s[2] < 255,
                    new { shades = s });
            }
            // Four rows in from the garden's top, so every cell within 3 is inside the garden; the nearest block is 4
            // away, past the shadow's reach.
            IntVec3 far = Up(map, new IntVec3(Block(2).CenterCell.x, 0, origin.z + H - 4));
            MethodInfo isSolid = AccessTools.Method(typeof(SectionLayer_ABMountainCap), "IsSolidCell", new[] { typeof(Map), typeof(ABBandMap), typeof(IntVec3) });
            var nearSolids = CellRect.CenteredOn(far, 3).Cells.Where(x => x.InBounds(map) && (isSolid == null || (bool)isSolid.Invoke(null, new object[] { map, bands, x })))
                .Select(x => x.ToString()).ToList();
            Check(c, "no solid lies within 3 cells of the far drop shadow probe", nearSolids.Count == 0, new { far = far.ToString(), nearSolids });
            int farShade = Enumerable.Range(0, 3).SelectMany(i => Enumerable.Range(0, 3).Select(j => ShadeAt(map, far, far.x + i * 0.5f, far.z + j * 0.5f))).Min();
            Check(c, "no drop shadow 4 cells from any solid", farShade == 255, new { far = far.ToString(), farShade });
            c.Event("drop-shadow", new { shades, far = far.ToString(), farShade, nearSolids });

            // Dimming: the south-west corner of the far cell (a flat quad away from solids), read without regenerating
            // it after each change.
            var dims = new Dictionary<string, int>();
            bool hasSetting = SetDim(0.12f);
            dims["0.12"] = ShadeAt(map, far, far.x, far.z, false);
            int steelAt12 = ItemTint(map, steelView);
            SetDim(0.3f);
            dims["0.3"] = ShadeAt(map, far, far.x, far.z, false);
            SetDim(0f);
            dims["0"] = ShadeAt(map, far, far.x, far.z, false);
            int steelAt0 = ItemTint(map, steelView);
            Check(c, "a lower-floor item, drawn over the dimming overlay, is dimmed by vertex colour",
                steelAt0 == 255 && Mathf.Abs(steelAt12 - 255 * 0.88f) <= 1, new { steelAt12, steelAt0, steelView = steelView.ToString() });
            Check(c, "lower floor dimming shades a one-level view by the setting", hasSetting
                && Mathf.Abs(dims["0.12"] - 255 * 0.88f) <= 1 && Mathf.Abs(dims["0.3"] - 255 * 0.7f) <= 1 && dims["0"] == 255, dims);
            Check(c, "changing the dimming setting regenerates the mesh", hasSetting && dims["0.12"] != dims["0.3"] && dims["0.3"] != dims["0"], dims);
            float y = Subs(map, far, ModType("SectionLayer_ABDepthShade") ?? typeof(SectionLayer_ABMountainCap), true)
                .Where(s => s.material?.shader == MatBases.EdgeShadow.shader && s.verts.Count > 0).Select(s => s.verts[0].y).DefaultIfEmpty(-1f).First();
            c.Event("dimming", new { dims, y, building = AltitudeLayer.Building.AltitudeFor(), item = AltitudeLayer.Item.AltitudeFor(),
                pawn = AltitudeLayer.Pawn.AltitudeFor() });
            if (upper >= 2)
            {
                SetDim(0.12f);
                IntVec3 far2 = Up(map, new IntVec3(far.x, 0, far.z - bands.Slot), 2);
                int two = ShadeAt(map, far2, far2.x, far2.z, false);
                Check(c, "two levels down dims twice", hasSetting && Mathf.Abs(two - 255 * 0.88f * 0.88f) <= 1, new { cell = far2.ToString(), two });
            }

            // Sun shadows: a wall on the ground under open air casts onto the view; a wall on the plateau block casts
            // its own shadow.
            IntVec3 lowWallAt = new IntVec3(Block(2).maxX + 2, 0, origin.z + 6);
            GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.Steel), lowWallAt, map);
            IntVec3 upWallAt = Up(map, Block(4).CenterCell);
            GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.Steel), upWallAt, map);
            IntVec3 massCell = Up(map, Block(2).CenterCell);
            IntVec3 lowView = Up(map, lowWallAt);
            var lowSubs = Subs(map, lowView, typeof(SectionLayer_ABBelowShadows), true).ToList();
            LayerSubMesh mask = Subs(map, massCell, typeof(SectionLayer_ABBelowShadows), true)
                .FirstOrDefault(s => s.material?.shader == MatBases.ShadowMask.shader && QuadCovers(s, massCell));
            bool maskOverAir = Subs(map, far, typeof(SectionLayer_ABBelowShadows), true)
                .Any(s => s.material?.shader == MatBases.ShadowMask.shader && QuadCovers(s, far));
            var lowShadow = lowSubs.Where(s => IsShadowShader(s.material) && TouchesCell(s, lowView)).ToList();
            var v2Shadows = Subs(map, lowView, typeof(SectionLayer_ABBelowV2), true).Where(s => IsShadowShader(s.material) && s.verts.Count > 0).ToList();
            Type sunT = AccessTools.TypeByName("Verse.SectionLayer_SunShadows");
            var upShadow = Subs(map, upWallAt, sunT, true).Where(s => IsShadowShader(s.material) && s.verts.Count > 0
                && s.verts.Any(v => v.x >= upWallAt.x && v.x <= upWallAt.x + 1 && v.z >= upWallAt.z && v.z <= upWallAt.z + 1)).ToList();
            int maskQueue = mask?.material.renderQueue ?? -1;
            int lowQueue = lowShadow.Concat(v2Shadows).Select(s => s.material.renderQueue).DefaultIfEmpty(-1).Min();
            int upQueue = upShadow.Select(s => s.material.renderQueue).DefaultIfEmpty(int.MaxValue).Max();
            c.Event("sun-shadows", new { massCell = massCell.ToString(), maskQueue, maskOverAir, lowView = lowView.ToString(),
                lowShadows = lowShadow.Select(s => s.material.name + " q" + s.material.renderQueue).ToArray(),
                v2Shadows = v2Shadows.Select(s => s.material.name + " q" + s.material.renderQueue).ToArray(),
                upShadows = upShadow.Select(s => s.material.name + " q" + s.material.renderQueue).ToArray() });
            Check(c, "no lower-floor sun shadow is drawn over an upper-floor solid", mask != null && !maskOverAir
                && lowShadow.Count + v2Shadows.Count > 0 && lowQueue > maskQueue, new { maskQueue, lowQueue, maskOverAir });
            Check(c, "upper-floor things still cast sun shadows on the upper floor", upShadow.Count > 0 && mask != null && upQueue < maskQueue,
                new { upQueue, maskQueue });

            // Vanilla sets the shadow colour (time of day) on its shadow materials every frame; the lower-floor clones
            // must follow it or they keep the colour of the moment they were made.
            var clones = new[] { "shadows", "fadeShadows" }.SelectMany(f => (AccessTools.Field(typeof(SectionLayer_ABBelowShadows), f)
                ?.GetValue(null) as Material[]) ?? new Material[0]).Where(m => m != null).ToList();
            Color vanillaShadow = MatBases.SunShadow.color;
            c.Event("shadow-colours", new { vanilla = vanillaShadow.ToString(), clones = clones.Select(m => m.name + " " + m.color).ToArray() });
            bool Same(Color a, Color b) => Mathf.Abs(a.r - b.r) < 0.01f && Mathf.Abs(a.g - b.g) < 0.01f && Mathf.Abs(a.b - b.b) < 0.01f
                && Mathf.Abs(a.a - b.a) < 0.01f;
            Check(c, "lower-floor sun shadow materials take vanilla's current shadow colour", clones.Count > 0
                && clones.All(m => Same(m.color, m.shader == MatBases.SunShadowFade.shader ? MatBases.SunShadowFade.color : vanillaShadow)));

            if (upper >= 2)
            {
                TwoFloors(c, map, bands, tg);
                NoColumnRock(c, map, tg);
                VariantInteriorFromAbove(c, map, bands, tg);
                if (ModsConfig.BiotechActive)
                {
                    PollutionFadeFromAbove(c, map, bands, tg);
                    ClippedFadeFromAbove(c, map, bands, tg);
                }
                MeadowCornerFromAbove(c, map, bands, tg);
                GroundRockChangeFromAbove(c, map, tg);
                MassBesideFloors(c, map, tg);
            }
            if (upper >= 3)
                ThreeFloors(c, map);
            Sand(c, map, bands);
            SectionEdges(c, map, bands, tg);
            PerfChecks(c, map, bands, tg);

            try
            {
                // Anything else loaded that draws in the queues the shadow masks use.
                c.Event("queues-3165-3200", Resources.FindObjectsOfTypeAll<Material>().Where(m => m != null && m.renderQueue >= 3165 && m.renderQueue <= 3200)
                    .Select(m => m.renderQueue + " " + m.name + " (" + m.shader?.name + ")").Distinct().OrderBy(n => n).ToArray());
            }
            catch (Exception e)
            {
                c.Event("queues-3165-3200", new { error = e.GetType().Name + ": " + e.Message });
            }
            c.Event("regen-ms", new
            {
                sections = ((Section[,])AccessTools.Field(typeof(MapDrawer), "sections").GetValue(map.mapDrawer)).Length,
                depthShade = MedianMs(map, ModType("SectionLayer_ABDepthShade")),
                belowShadows = MedianMs(map, typeof(SectionLayer_ABBelowShadows)),
                capSand = MedianMs(map, ModType("SectionLayer_ABCapSand")),
                capSnow = MedianMs(map, ModType("SectionLayer_ABCapSnow")),
            });
        }
        finally
        {
            if (oldDim.HasValue)
                SetDim(oldDim.Value);
        }
    }

    /// <summary>From floor +2: the thin rock rooftop of floor +1 draws as the mountain top does, and floor +1's
    /// snow on mass draws over its mass silhouette.</summary>
    static void TwoFloors(Context c, Map map, ABBandMap bands, TerrainGrid tg)
    {
        IntVec3 thin1 = Up(map, Block(1).CenterCell), thick1 = Up(map, Block(2).CenterCell);
        IntVec3 thin2 = Up(map, Block(1).CenterCell, 2), thick2 = Up(map, Block(2).CenterCell, 2);
        // Projected below meshes keep the source cell's coordinates.
        List<string> MatsAt(IntVec3 view, IntVec3 source) => Subs(map, view, typeof(SectionLayer_ABBelowV2), true)
            .Where(s => s.verts.Count > 0 && (HasVertIn(s, source) || HasVertIn(s, view))).Select(s => s.material?.name ?? "null").Distinct().OrderBy(n => n).ToList();
        var thinMats = MatsAt(thin2, thin1);
        var thickMats = MatsAt(thick2, thick1);
        string thinOwn = tg.GetMaterial(ABDefOf.AB_ThinRockRooftop, false, null)?.name;
        c.Event("two-floor-tops", new { thin1 = tg.TerrainAt(thin1)?.defName, thin2 = tg.TerrainAt(thin2)?.defName,
            thick1 = tg.TerrainAt(thick1)?.defName, thick2 = tg.TerrainAt(thick2)?.defName, thinMats, thickMats, thinOwn });
        Check(c, "from two floors up the thin rock rooftop draws like the mountain top", tg.TerrainAt(thin1) == ABDefOf.AB_ThinRockRooftop
            && ABBands.ShowsBelow(tg.TerrainAt(thin2)) && thinMats.Count > 0 && thinMats.SequenceEqual(thickMats) && !thinMats.Contains(thinOwn),
            new { thinMats, thickMats });

        // Snow on floor +1's mass, seen from +2: an interior cell and a rim cell. The snow must draw over the mass
        // silhouette by queue and by altitude (the silhouette's tiles write depth).
        foreach (int k in new[] { 1, 2 })
            foreach (IntVec3 x in Block(k).ExpandedBy(1))
                map.snowGrid.SetDepth(Up(map, x), 0.8f);
        var snowCells = new List<object>();
        bool snowOk = true;
        foreach (var (name, src) in new[] { ("interior", Block(2).CenterCell), ("rim", new IntVec3(Block(2).CenterCell.x, 0, Block(2).maxZ)) })
        {
            IntVec3 one = Up(map, src), two = Up(map, src, 2);
            bool In(Vector3 v, IntVec3 cell) => v.x > cell.x && v.x < cell.x + 1 && v.z > cell.z && v.z < cell.z + 1;
            var snow = Subs(map, two, typeof(SectionLayer_ABBelowSnow), true).Where(q => q.colors.Count == q.verts.Count).ToList();
            var snowVerts = snow.SelectMany(q => q.verts.Select((v, i) => (v, a: q.colors[i].a, q: q.material.renderQueue)))
                .Where(t => t.a > 0 && (In(t.v, one) || In(t.v, two))).ToList();
            var mass = Subs(map, two, typeof(SectionLayer_ABBelowV2), true).Where(q => q.material != null && q.material.renderQueue < 2800)
                .SelectMany(q => q.verts.Select(v => (v, q: q.material.renderQueue))).Where(t => In(t.v, one) || In(t.v, two)).ToList();
            float snowY = snowVerts.Select(t => t.v.y).DefaultIfEmpty(-1f).Min();
            float massY = mass.Select(t => t.v.y).DefaultIfEmpty(float.MaxValue).Max();
            int snowQueue = snowVerts.Select(t => t.q).DefaultIfEmpty(-1).Min();
            int massQueue = mass.Select(t => t.q).DefaultIfEmpty(int.MaxValue).Max();
            bool ok = snowVerts.Count > 0 && mass.Count > 0 && snowY > massY && snowQueue > massQueue;
            snowOk &= ok;
            snowCells.Add(new { name, cell = one.ToString(), terrain = tg.TerrainAt(one)?.defName, snowVerts = snowVerts.Count, snowY, massY, snowQueue, massQueue, ok });
        }
        c.Event("two-floor-snow", snowCells);
        Check(c, "from two floors up, snow on the floor below's mass draws over the mass, inside and at the rim", snowOk, snowCells);
        foreach (int k in new[] { 1, 2 })
            foreach (IntVec3 x in Block(k).ExpandedBy(1))
                map.snowGrid.SetDepth(Up(map, x), 0f);

        // Pollution on floor +1's mass seen from +2: the rim tile draws vanilla's stone pollution there too.
        if (ModsConfig.BiotechActive)
        {
            foreach (IntVec3 x in Block(2).ExpandedBy(1))
                map.pollutionGrid.SetPolluted(Up(map, x), true);
            try
            {
                IntVec3 rimSrc = new IntVec3(Block(2).CenterCell.x, 0, Block(2).maxZ);
                IntVec3 one = Up(map, rimSrc), two = Up(map, rimSrc, 2);
                var subs = Subs(map, two, typeof(SectionLayer_ABBelowV2), true).Where(q => q.verts.Count > 0 && HasVertIn(q, one)).ToList();
                var names = subs.Select(q => q.material?.name ?? "null").Distinct().ToArray();
                bool overlay = subs.Any(q => q.material != null && q.material.name.StartsWith("AB_FlatRockRimPolluted_")
                    && q.colors.Where((col, i) => col.a > 0 && q.verts[i].x > one.x && q.verts[i].x < one.x + 1 && q.verts[i].z > one.z && q.verts[i].z < one.z + 1).Any());
                c.Event("two-floor-rim-pollution", new { rim = one.ToString(), view = two.ToString(), names });
                Check(c, "from two floors up, a polluted rim on the floor below draws vanilla's stone pollution over its edge tile", overlay,
                    new { names });
            }
            finally
            {
                foreach (IntVec3 x in Block(2).ExpandedBy(1))
                    map.pollutionGrid.SetPolluted(Up(map, x), false);
            }
        }
        else
            c.Event("two-floor-rim-pollution-skipped", new { reason = "Biotech is not active" });

        // Sun shadows seen from +2. A ground wall beside floor +1's floor block casts onto it from +2's view only
        // after the level 1 mask over the block; floor +1's own wall (on the plateau block) casts before it.
        IntVec3 groundWall = GroundWallAt();
        IntVec3 groundView = Up(map, groundWall, 2);
        var masks = new List<object>();
        bool maskOk = true;
        int level1Mask = int.MaxValue;
        foreach (var (name, src) in new[] { ("floor block", Block(3).CenterCell), ("floor block rim", new IntVec3(Block(3).maxX, 0, Block(3).CenterCell.z)),
            ("mountain top rim", new IntVec3(Block(2).CenterCell.x, 0, Block(2).maxZ)) })
        {
            IntVec3 view = Up(map, src, 2);
            var over = Subs(map, view, typeof(SectionLayer_ABBelowShadows), true)
                .Where(q => q.material?.shader == MatBases.ShadowMask.shader && QuadCovers(q, view)).Select(q => q.material.renderQueue).ToList();
            int q1 = over.DefaultIfEmpty(-1).Max();
            level1Mask = Mathf.Min(level1Mask, q1 < 0 ? int.MaxValue : q1);
            maskOk &= over.Count == 1;
            masks.Add(new { name, view = view.ToString(), queues = over });
        }
        var groundShadow = Subs(map, groundView, typeof(SectionLayer_ABBelowShadows), true)
            .Where(q => IsShadowShader(q.material) && TouchesCell(q, groundView)).Select(q => q.material.renderQueue).ToList();
        IntVec3 upWall = Up(map, Block(4).CenterCell), upWallView = Up(map, Block(4).CenterCell, 2);
        var ownShadow = Subs(map, upWallView, typeof(SectionLayer_ABBelowShadows), true)
            .Where(q => IsShadowShader(q.material) && TouchesCell(q, upWallView)).Select(q => q.material.renderQueue).ToList();
        c.Event("two-floor-sun-shadows", new { groundWall = groundWall.ToString(), groundView = groundView.ToString(), masks, groundShadow,
            upWall = upWall.ToString(), ownShadow });
        Check(c, "from two floors up, ground sun shadows draw after a mask over floor +1's solids, inside and at the rim",
            maskOk && groundShadow.Count > 0 && groundShadow.Min() > level1Mask, new { masks, groundShadow });
        Check(c, "from two floors up, floor +1's own sun shadows draw before that mask", ownShadow.Count > 0 && level1Mask != int.MaxValue
            && ownShadow.Max() < level1Mask, new { ownShadow, level1Mask });
    }

    /// <summary>Names of the below layer's materials with a triangle centred in <paramref name="source"/> or
    /// <paramref name="view"/>, read from the view's section after rebuilding it. Projected meshes keep the source
    /// cell's coordinates; the others are drawn at the view cell.</summary>
    static List<string> BelowMatsIn(Map map, IntVec3 view, IntVec3 source) => Subs(map, view, typeof(SectionLayer_ABBelowV2), true)
        .Where(s => s.material != null && Enumerable.Range(0, s.tris.Count / 3).Any(i =>
        {
            Vector3 m = (s.verts[s.tris[3 * i]] + s.verts[s.tris[3 * i + 1]] + s.verts[s.tris[3 * i + 2]]) / 3f;
            bool In(IntVec3 x) => m.x > x.x && m.x < x.x + 1 && m.z > x.z && m.z < x.z + 1;
            return In(source) || In(view);
        })).Select(s => s.material.name).Distinct().OrderBy(n => n).ToList();

    /// <summary>From +2, the interior cell of floor +1's mountain top and thin rock rooftop draws the cap's flat rock
    /// field when no rock stands in its column (every natural rock under the block's centre removed, down to the lowest
    /// floor), not the terrain's own texture. Restores the rocks after.</summary>
    static void NoColumnRock(Context c, Map map, TerrainGrid tg)
    {
        int slot = ABBands.CompOf(map).Slot;
        var removed = new List<(IntVec3 at, ThingDef def)>();
        foreach (int k in new[] { 1, 2 })
            for (IntVec3 x = Block(k).CenterCell; x.z >= 0; x = new IntVec3(x.x, 0, x.z - slot))
            {
                Building rock = x.GetEdifice(map);
                if (rock != null && rock.def.building != null && rock.def.building.isNaturalRock)
                {
                    removed.Add((x, rock.def));
                    rock.DeSpawn();
                }
            }
        map.roofCollapseBuffer.Clear();
        try
        {
            var cases = new List<object>();
            bool ok = removed.Count >= 2;
            foreach (int k in new[] { 1, 2 })
            {
                IntVec3 one = Up(map, Block(k).CenterCell), two = Up(map, Block(k).CenterCell, 2);
                var mats = BelowMatsIn(map, two, one);
                bool flat = mats.Any(n => n.StartsWith("AB_FlatRockField_"));
                bool own = mats.Any(n => n.Contains("AB_MountainTop") || n.Contains("AB_ThinRockRooftop"));
                bool terrain = tg.TerrainAt(one) == (k == 1 ? ABDefOf.AB_ThinRockRooftop : ABDefOf.AB_MountainTop);
                ok &= flat && !own && terrain;
                cases.Add(new { kind = Kinds[k], cell = one.ToString(), terrain = tg.TerrainAt(one)?.defName, mats, flat, own });
            }
            c.Event("no-column-rock", new { removed = removed.Select(r => r.def.defName + " " + r.at).ToArray(), cases });
            Check(c, "from two floors up, an interior mountain top or thin rock rooftop cell with no rock in its column draws the flat rock field",
                ok, cases);
        }
        finally
        {
            foreach (var r in removed)
                GenSpawn.Spawn(r.def, r.at, map);
            map.roofCollapseBuffer.Clear();
        }
    }

    /// <summary>A ground edit under a closed patch of floor +1's mountain top reaches the view from +2 through
    /// vanilla's dirty-section update. With no natural rock in the column or beside it, the ground cell under the
    /// block's centre is made a mined floor of one rock, then of another, which is the cap's rock there each time. The
    /// view from +2 must follow the second edit, though floor
    /// +1 has no opening near the cell. Restores the rocks and terrain after.</summary>
    static void GroundRockChangeFromAbove(Context c, Map map, TerrainGrid tg)
    {
        int slot = ABBands.CompOf(map).Slot;
        IntVec3 g = Block(2).CenterCell, one = Up(map, g), two = Up(map, g, 2);
        var capRock = AccessTools.Method(typeof(SectionLayer_ABMountainCap), "CapRockAt");
        ThingDef CapRock() => (ThingDef)capRock.Invoke(null, new object[] { map, one, slot });
        var removed = new List<(IntVec3 at, ThingDef def)>();
        foreach (IntVec3 col in GenAdj.CellsAdjacent8Way(new TargetInfo(g, map)).Concat(new[] { g }))
            for (IntVec3 x = col; x.z >= 0; x = new IntVec3(x.x, 0, x.z - slot))
            {
                Building rock = x.GetEdifice(map);
                if (rock != null && rock.def.building != null && rock.def.building.isNaturalRock)
                {
                    removed.Add((x, rock.def));
                    rock.DeSpawn();
                }
            }
        map.roofCollapseBuffer.Clear();
        TerrainDef was = tg.TerrainAt(g);
        try
        {
            ThingDef fallback = CapRock();
            var stones = new[] { "Limestone", "Marble", "Sandstone", "Slate", "Granite" }.Select(n => DefDatabase<ThingDef>.GetNamedSilentFail(n))
                .Where(d => d != null && d != fallback && d.building?.leaveTerrain != null).ToList();
            ThingDef mined = stones[0], next = stones[1];
            tg.SetTerrain(g, mined.building.leaveTerrain);
            Flush(map);
            Subs(map, two, typeof(SectionLayer_ABBelowV2), true).ToList();
            ThingDef before = CapRock();
            List<string> MatsNow() => Subs(map, two, typeof(SectionLayer_ABBelowV2), false)
                .Where(q => q.material != null && Enumerable.Range(0, q.tris.Count / 3).Any(i =>
                {
                    Vector3 m = (q.verts[q.tris[3 * i]] + q.verts[q.tris[3 * i + 1]] + q.verts[q.tris[3 * i + 2]]) / 3f;
                    return m.x > one.x && m.x < one.x + 1 && m.z > one.z && m.z < one.z + 1;
                })).Select(q => q.material.name).Distinct().OrderBy(n => n).ToList();
            var matsBefore = MatsNow();
            tg.SetTerrain(g, next.building.leaveTerrain);
            Flush(map);
            ThingDef after = CapRock();
            var matsAfter = MatsNow();
            bool closed = !GenAdj.CellsAdjacent8Way(new TargetInfo(one, map)).Concat(new[] { one }).Any(x => ABBands.ShowsBelow(tg.TerrainAt(x)));
            bool ok = closed && before == mined && after == next && matsBefore.Contains("AB_FlatRockField_" + mined.defName)
                && matsAfter.Contains("AB_FlatRockField_" + after.defName) && !matsAfter.Contains("AB_FlatRockField_" + mined.defName);
            c.Event("ground-rock-change-from-above", new { ground = g.ToString(), view = two.ToString(), mined = mined.defName,
                fallback = fallback?.defName, before = before?.defName, after = after?.defName, closed, matsBefore, matsAfter,
                groundAfter = tg.TerrainAt(g)?.defName, under = tg.UnderTerrainAt(g)?.defName,
                near = GenAdj.CellsAdjacent8Way(new TargetInfo(g, map)).Concat(new[] { g }).Select(x => x.GetEdifice(map)?.def.defName).Where(n => n != null).ToArray() });
            Check(c, "a mined floor of another rock under closed mountain top turns the view from +2 to the cap's new rock", ok,
                new { before = before?.defName, after = after?.defName, matsBefore, matsAfter });
        }
        finally
        {
            tg.SetTerrain(g, was);
            foreach (var r in removed)
                GenSpawn.Spawn(r.def, r.at, map);
            map.roofCollapseBuffer.Clear();
            Flush(map);
        }
    }

    /// <summary>From +2, a mountain top cell of floor +1 with laid floor to its south and west and mass to its north
    /// and east, and no rim tile beside it, draws as the cap draws it there: the flat rock field and no edge tile, as
    /// floors link with the mass (#19). Floor +1 around the mountain top block is made mountain top for this, so the
    /// block's centre has no rim tile beside it. Restores the terrain after.</summary>
    static void MassBesideFloors(Context c, Map map, TerrainGrid tg)
    {
        IntVec3 centre = Up(map, Block(2).CenterCell);
        var area = CellRect.CenteredOn(centre, 2).Cells.ToList();
        var was = area.ToDictionary(x => x, x => tg.TerrainAt(x));
        foreach (IntVec3 x in area)
            tg.SetTerrain(x, ABDefOf.AB_MountainTop);
        foreach (IntVec3 d in new[] { IntVec3.South, IntVec3.West, IntVec3.South + IntVec3.West, IntVec3.North + IntVec3.West, IntVec3.South + IntVec3.East })
            tg.SetTerrain(centre + d, TerrainDefOf.WoodPlankFloor);
        try
        {
            var mats = BelowMatsIn(map, Up(map, Block(2).CenterCell, 2), centre);
            bool flat = mats.Any(n => n.StartsWith("AB_FlatRockField_"));
            bool tile = mats.Any(n => n.Contains("Rock_Atlas"));
            c.Event("mass-beside-floors", new { cell = centre.ToString(), terrain = tg.TerrainAt(centre)?.defName, mats });
            Check(c, "from two floors up, a mountain top cell beside laid floor draws flat rock with no edge tile facing it, as the cap does",
                flat && !tile, new { mats });
        }
        finally
        {
            foreach (var kv in was)
                tg.SetTerrain(kv.Key, kv.Value);
        }
    }

    /// <summary>From +3, rebuilding the below layer over a ground wall (three levels down, past the deepest shadow
    /// level) keeps the same submeshes, its shadows on the deepest level's queue.</summary>
    static void ThreeFloors(Context c, Map map)
    {
        IntVec3 view = Up(map, GroundWallAt(), 3);
        SectionLayer layer = map.mapDrawer.SectionAt(view).GetLayer(typeof(SectionLayer_ABBelowV2));
        var counts = new List<int>();
        var shadowSubs = new List<int>();
        for (int i = 0; i < 5; i++)
        {
            layer.Regenerate();
            counts.Add(layer.subMeshes.Count);
            shadowSubs.Add(layer.subMeshes.Count(s => IsShadowShader(s.material)));
        }
        var drawn = layer.subMeshes.Where(s => IsShadowShader(s.material) && s.verts.Count > 0).ToList();
        var queues = drawn.Select(s => s.material.name + " q" + s.material.renderQueue).Distinct().OrderBy(n => n).ToArray();
        // Shadows three levels down share the two-level queue, 3179, and every mask draws before 3180.
        const int deepest = 3179;
        int maskMax = (int)AccessTools.Method(typeof(SectionLayer_ABBelowShadows), "MaskQueue").Invoke(null, new object[] { 99 });
        bool onDeepest = drawn.All(s => s.material.renderQueue == deepest) && maskMax < 3180;
        c.Event("three-floor-shadow-submeshes", new { view = view.ToString(), counts, shadowSubs, queues, deepest, maskMax });
        Check(c, "from three floors up, rebuilding the below layer over a ground wall keeps the same submeshes", drawn.Count > 0
            && counts.Distinct().Count() == 1 && shadowSubs.Distinct().Count() == 1 && onDeepest, new { counts, shadowSubs, queues, maskMax });
    }

    /// <summary>Shadow masks across section edges, through vanilla's dirty-section update: a cell 5 cells west of the
    /// section east of <paramref name="corner"/>, and the cell just before a partial last section on each axis (the
    /// map edge cuts the section short).</summary>
    static void MaskAcrossSectionEdge(Context c, Map map, ABBandMap bands, TerrainGrid tg, IntVec3 corner)
    {
        int zc = corner.z + 3, xc = corner.x + 3;
        MaskAcross(c, map, bands, tg, "5 cells across a section edge", new IntVec3(corner.x - 5, 0, zc), new IntVec3(corner.x + 3, 0, zc));
        int lastX = (map.Size.x - 1) / Section.Size * Section.Size, lastZ = (map.Size.z - 1) / Section.Size * Section.Size;
        bool Upper(IntVec3 x) => x.InBounds(map) && bands.BandOf(x) > bands.surfaceBand && !bands.InGutter(x);
        var edges = new[]
        {
            ("x", lastX + Section.Size > map.Size.x, new IntVec3(lastX - 2, 0, zc), new IntVec3(Mathf.Min(lastX + 2, map.Size.x - 1), 0, zc)),
            ("z", lastZ + Section.Size > map.Size.z, new IntVec3(xc, 0, lastZ - 2), new IntVec3(xc, 0, Mathf.Min(lastZ + 2, map.Size.z - 1))),
        };
        foreach (var (axis, partial, open, probe) in edges)
        {
            if (!partial || !Upper(open) || !Upper(probe))
            {
                c.Event("mask-partial-section-skipped", new { axis, partial, open = open.ToString(), probe = probe.ToString(),
                    openUpper = Upper(open), probeUpper = Upper(probe), size = map.Size.ToString() });
                continue;
            }
            MaskAcross(c, map, bands, tg, "next to a partial last section on " + axis, open, probe);
        }
    }

    /// <summary>The section holding <paramref name="probe"/>, with every see-through cell within 8 turned to mountain
    /// top, draws the level 0 mask over the probe, a solid cell. Opening <paramref name="open"/>, in another section,
    /// and closing it again must leave the mask in place. Restores the terrain after.</summary>
    static void MaskAcross(Context c, Map map, ABBandMap bands, TerrainGrid tg, string where, IntVec3 open, IntVec3 probe)
    {
        int sx = probe.x / Section.Size * Section.Size, sz = probe.z / Section.Size * Section.Size;
        CellRect sec = CellRect.FromLimits(sx, sz, Mathf.Min(sx + Section.Size - 1, map.Size.x - 1), Mathf.Min(sz + Section.Size - 1, map.Size.z - 1));
        bool SeeThrough(IntVec3 x) => bands.BandOf(x) > bands.surfaceBand && !bands.InGutter(x) && ABBands.ShowsBelow(tg.TerrainAt(x));
        var changed = new List<KeyValuePair<IntVec3, TerrainDef>>();
        foreach (IntVec3 x in sec.ExpandedBy(8).ClipInsideMap(map))
            if (SeeThrough(x))
            {
                changed.Add(new KeyValuePair<IntVec3, TerrainDef>(x, tg.TerrainAt(x)));
                tg.SetTerrain(x, ABDefOf.AB_MountainTop);
            }
        TerrainDef was = tg.TerrainAt(open);
        Flush(map);
        bool MaskOver() => map.mapDrawer.SectionAt(probe).GetLayer(typeof(SectionLayer_ABBelowShadows)).subMeshes
            .Any(s => s.material?.shader == MatBases.ShadowMask.shader && QuadCovers(s, probe));
        try
        {
            bool before = MaskOver();
            tg.SetTerrain(open, ABDefOf.AB_OpenAir);
            Flush(map);
            bool opened = MaskOver();
            tg.SetTerrain(open, was == ABDefOf.AB_OpenAir ? ABDefOf.AB_MountainTop : was);
            Flush(map);
            bool closed = MaskOver();
            c.Event("mask-across-section-edge", new { where, section = sec.ToString(), open = open.ToString(), probe = probe.ToString(),
                solidified = changed.Count, before, opened, closed });
            Check(c, "a solid section keeps its shadow mask while a see-through cell " + where + " opens and closes",
                before && opened && closed, new { before, opened, closed });
        }
        finally
        {
            tg.SetTerrain(open, was);
            foreach (var kv in changed)
                tg.SetTerrain(kv.Key, kv.Value);
            Flush(map);
        }
    }

    /// <summary>Snow (and with Odyssey sand) changing on the ground under a +1 cell at a section's east edge and at a
    /// section's north edge, 0 to 1 and back. The projected cover of the +1 section across the edge averages that
    /// cell, so it must update to what a fresh build draws, through vanilla's dirty-section update. The cap and depth
    /// shade there read no cover and must not be dirtied.</summary>
    static void CoverAcrossSectionEdge(Context c, Map map, ABBandMap bands, TerrainGrid tg, IntVec3 corner)
    {
        Type snowLayer = typeof(SectionLayer_ABBelowSnow), sandLayer = ModType("SectionLayer_ABBelowSand");
        bool sand = ModsConfig.OdysseyActive && map.sandGrid != null && sandLayer != null;
        // +1 cells: the last column of the section west of the corner, the top row of the section south of it.
        var edges = new[]
        {
            ("east", Enumerable.Range(2, 4).Select(d => new IntVec3(corner.x - 1, 0, corner.z + d)), IntVec3.East),
            ("north", Enumerable.Range(2, 4).Select(d => new IntVec3(corner.x + d, 0, corner.z - 1)), IntVec3.North),
        };
        foreach (var (edge, candidates, step) in edges)
        {
            IntVec3 cell = IntVec3.Invalid, ground = IntVec3.Invalid;
            foreach (IntVec3 x in candidates)
            {
                IntVec3 g = new IntVec3(x.x, 0, x.z - bands.Slot);
                if (g.InBounds(map) && bands.BandOf(g) == bands.surfaceBand && !bands.InGutter(g)
                    && CellRect.CenteredOn(g, 1).Cells.All(y => y.InBounds(map) && y.GetEdifice(map) == null && !tg.TerrainAt(y).IsWater))
                {
                    cell = x;
                    ground = g;
                    break;
                }
            }
            if (!cell.IsValid)
            {
                Check(c, "a +1 cell at a section's " + edge + " edge over clear ground exists", false, new { corner = corner.ToString() });
                continue;
            }
            IntVec3 across = cell + step;
            var terrainWas = CellRect.CenteredOn(ground, 1).Cells.Select(y => (y, tg.TerrainAt(y))).ToList();
            var snowWas = CellRect.CenteredOn(ground, 1).Cells.Select(y => (y, map.snowGrid.GetDepth(y))).ToList();
            var sandWas = sand ? CellRect.CenteredOn(ground, 1).Cells.Select(y => (y, map.sandGrid.GetDepth(y))).ToList() : null;
            try
            {
                foreach (IntVec3 y in CellRect.CenteredOn(ground, 1))
                {
                    if (!tg.TerrainAt(y).holdSnowOrSand)
                        tg.SetTerrain(y, TerrainDefOf.Soil);
                    map.fogGrid.Unfog(y);
                    map.snowGrid.SetDepth(y, 0f);
                    if (sand)
                        map.sandGrid.SetDepth(y, 0f);
                }
                Flush(map);
                var kinds = new List<(string, Type, Action<float>)> { ("snow", snowLayer, d => map.snowGrid.SetDepth(ground, d)) };
                if (sand)
                    kinds.Add(("sand", sandLayer, d => map.sandGrid.SetDepth(ground, d)));
                foreach (var (kind, layer, set) in kinds)
                {
                    var steps = new List<object>();
                    var others = new List<object>();
                    bool ok = true, quiet = true;
                    foreach (float d in new[] { 1f, 0f })
                    {
                        ok &= FreshStep(map, steps, kind + " " + (d > 0 ? "0 to 1" : "1 to 0"), () =>
                        {
                            set(d);
                            // The cap and depth shade on +1 beside the column read no cover.
                            foreach (IntVec3 x in new[] { cell, across })
                            {
                                Section s = map.mapDrawer.SectionAt(x);
                                foreach (Type t in new[] { typeof(SectionLayer_ABMountainCap), typeof(SectionLayer_ABDepthShade) })
                                {
                                    ulong hit = s.dirtyFlags & s.GetLayer(t).relevantChangeTypes;
                                    quiet &= hit == 0;
                                    others.Add(new { at = x.ToString(), layer = t.Name, hit });
                                }
                            }
                        }, layer, across);
                    }
                    c.Event("cover-across-section-edge", new { edge, kind, cell = cell.ToString(), ground = ground.ToString(), across = across.ToString(), steps, others });
                    Check(c, "projected " + kind + " across a section's " + edge + " edge updates as a fresh build draws it", ok, steps);
                    Check(c, kind + " under a +1 section edge leaves the cap and depth shade above undirtied", quiet, others);
                }
            }
            finally
            {
                foreach (var (y, d) in snowWas)
                    map.snowGrid.SetDepth(y, d);
                if (sandWas != null)
                    foreach (var (y, d) in sandWas)
                        map.sandGrid.SetDepth(y, d);
                foreach (var (y, t) in terrainWas)
                    if (tg.TerrainAt(y) != t)
                        tg.SetTerrain(y, t);
                Flush(map);
            }
        }
    }

    /// <summary>The dimming setting changed while another map is current: this map's sections must take the AB flags
    /// and rebuild to what a fresh build draws. Also checks that every section layer in the mod lists one of those
    /// flags, so none is left out.</summary>
    static void DimOnOtherMap(Context c, Map map, ABBandMap bands, IntVec3 corner)
    {
        ulong flags = Flag("AB_BelowThings") | Flag("AB_BelowStructure") | Flag("AB_DepthShade") | Flag("AB_ShadowMask");
        Section probe = map.mapDrawer.SectionAt(corner);
        var missing = new List<string>();
        var seen = new List<string>();
        foreach (Type t in typeof(ABMod).Assembly.GetTypes().Where(t => typeof(SectionLayer).IsAssignableFrom(t) && !t.IsAbstract))
        {
            SectionLayer l = probe.GetLayer(t);
            seen.Add(t.Name);
            if (l == null || (l.relevantChangeTypes & flags) == 0)
                missing.Add(t.Name + (l == null ? " (not in a section)" : ""));
        }
        c.Event("dim-layer-flags", new { seen, missing });
        Check(c, "every section layer in the mod lists one of the flags a setting change sends to other maps", seen.Count > 0 && missing.Count == 0, missing);

        Map other = Find.Maps.FirstOrDefault(m => m != map);
        if (other == null)
        {
            Check(c, "a second map exists for the dimming check", false);
            return;
        }
        SectionLayer shade = probe.GetLayer(typeof(SectionLayer_ABDepthShade));
        string Digest() => LayerDigest(shade, probe.CellRect);
        float was = DimField?.GetValue(ABMod.Settings) as float? ?? 0f;
        try
        {
            SetDim(0.12f);
            Flush(map);
            string before = Digest();
            Current.Game.CurrentMap = other;
            SetDim(0.4f);
            var secs = AllSections(map);
            int carrying = secs.Count(s => (s.dirtyFlags & flags) == flags);
            Current.Game.CurrentMap = map;
            Flush(map);
            string updated = Digest();
            shade.Regenerate();
            string fresh = Digest();
            c.Event("dim-other-map", new { map = map.uniqueID, other = other.uniqueID, sections = secs.Length, carrying, before, updated, fresh });
            Check(c, "a dimming change made on another map reaches this map's sections and rebuilds its depth shade",
                carrying == secs.Length && updated == fresh && before != fresh, new { carrying, sections = secs.Length, changed = before != fresh, matches = updated == fresh });
        }
        finally
        {
            if (Current.Game.CurrentMap != map)
                Current.Game.CurrentMap = map;
            SetDim(was);
            Flush(map);
        }
    }

    /// <summary>A +1 section S, solid with every see-through cell within 10 turned to mountain top, draws one mask
    /// quad. A cell opened 9 west of S leaves the mask over S's cells 9 and 15 east of it and sends no AB_ShadowMask;
    /// a cell opened 7 north of S's top row leaves it over that row. Restores the terrain after.</summary>
    static void MaskOnEverySolid(Context c, Map map, ABBandMap bands, TerrainGrid tg)
    {
        bool Upper(IntVec3 x) => x.InBounds(map) && bands.BandOf(x) == bands.surfaceBand + 1 && !bands.InGutter(x);
        CellRect band = bands.RectOfBand(bands.surfaceBand + 1);
        CellRect sec = CellRect.Empty;
        for (int sx = Section.Size; sx + Section.Size + 10 < map.Size.x && sec.IsEmpty; sx += Section.Size)
            for (int sz = (band.minZ / Section.Size + 1) * Section.Size; sz + Section.Size + 10 < band.maxZ && sec.IsEmpty; sz += Section.Size)
            {
                CellRect r = new CellRect(sx, sz, Section.Size, Section.Size);
                if (r.ExpandedBy(10).Cells.All(Upper))
                    sec = r;
            }
        if (sec.IsEmpty)
        {
            Check(c, "a +1 section with 10 cells of +1 around it exists for the mask checks", false);
            return;
        }
        ulong maskFlag = Flag("AB_ShadowMask");
        SectionLayer layer = map.mapDrawer.SectionAt(sec.CenterCell).GetLayer(typeof(SectionLayer_ABBelowShadows));
        List<LayerSubMesh> Masks() => layer.subMeshes.Where(s => s.material?.shader == MatBases.ShadowMask.shader && s.verts.Count > 0).ToList();
        bool MaskOver(IntVec3 x) => Masks().Any(s => QuadCovers(s, x));
        IntVec3 westOpen = new IntVec3(sec.minX - 9, 0, sec.minZ + 8), northOpen = new IntVec3(sec.minX + 8, 0, sec.maxZ + 7);
        // The probes' own terrain, whatever it is, so the finally puts it back.
        var probes = new[] { westOpen, northOpen }.Select(x => (at: x, def: tg.TerrainAt(x))).ToList();
        var changed = new List<(IntVec3 at, TerrainDef def)>();
        foreach (IntVec3 x in sec.ExpandedBy(10))
            if (ABBands.ShowsBelow(tg.TerrainAt(x)))
            {
                changed.Add((x, tg.TerrainAt(x)));
                tg.SetTerrain(x, ABDefOf.AB_MountainTop);
            }
        IntVec3 east9 = new IntVec3(sec.minX, 0, westOpen.z), east15 = new IntVec3(sec.minX + 6, 0, westOpen.z), south7 = new IntVec3(northOpen.x, 0, sec.maxZ);
        try
        {
            map.roofCollapseBuffer.Clear();
            Flush(map);
            int quads = Masks().Sum(s => s.verts.Count / 4);
            bool covers = MaskOver(sec.CenterCell) && MaskOver(new IntVec3(sec.minX, 0, sec.minZ)) && MaskOver(new IntVec3(sec.maxX, 0, sec.maxZ));
            c.Event("mask-solid-section", new { section = sec.ToString(), solidified = changed.Count, quads, covers });
            Check(c, "a fully solid +1 section draws exactly one shadow mask quad over it", quads == 1 && covers, new { quads, covers });

            tg.SetTerrain(westOpen, ABDefOf.AB_OpenAir);
            var sent = AllSections(map).Where(s => (s.dirtyFlags & maskFlag) != 0).Select(s => s.CellRect.ToString()).ToList();
            Flush(map);
            bool at9 = MaskOver(east9), at15 = MaskOver(east15);
            tg.SetTerrain(westOpen, ABDefOf.AB_MountainTop);
            tg.SetTerrain(northOpen, ABDefOf.AB_OpenAir);
            Flush(map);
            bool at7 = MaskOver(south7);
            tg.SetTerrain(northOpen, ABDefOf.AB_MountainTop);
            c.Event("mask-reach", new { westOpen = westOpen.ToString(), northOpen = northOpen.ToString(), east9 = east9.ToString(), east15 = east15.ToString(),
                south7 = south7.ToString(), at9, at15, at7, sent });
            Check(c, "a solid section 9 and 15 cells east of an opening, and 7 south of one, has the shadow mask over those cells",
                at9 && at15 && at7, new { at9, at15, at7 });
            Check(c, "opening a cell 9 from a solid section leaves its mask in place and sends no AB_ShadowMask", at9 && sent.Count == 0, new { at9, sent });
        }
        finally
        {
            foreach (var (at, def) in changed.Concat(probes))
                if (tg.TerrainAt(at) != def)
                    tg.SetTerrain(at, def);
            map.roofCollapseBuffer.Clear();
            Flush(map);
        }
    }

    /// <summary>A ground-floor cell turned see-through over a basement wall: the lower sun shadows draw only for upper
    /// floors, so the ground section emits no shadow there. Restores everything after.</summary>
    static void NoShadowsOnGround(Context c, Map map, ABBandMap bands, TerrainGrid tg)
    {
        if (bands.surfaceBand < 1)
        {
            c.Event("ground-shadow-skipped", new { reason = "no basement", bands.surfaceBand });
            return;
        }
        CellRect groundBand = bands.RectOfBand(bands.surfaceBand);
        IntVec3 g = IntVec3.Invalid, low = IntVec3.Invalid;
        foreach (IntVec3 x in groundBand.ContractedBy(3))
        {
            IntVec3 b = bands.Translate(x, bands.surfaceBand - 1);
            if (b.InBounds(map) && !bands.InGutter(b) && x.GetEdifice(map) == null && !tg.TerrainAt(x).IsWater
                && x.GetFirstPawn(map) == null && !map.fogGrid.IsFogged(x))
            {
                g = x;
                low = b;
                break;
            }
        }
        if (!g.IsValid)
        {
            Check(c, "a clear ground cell over a basement cell exists", false);
            return;
        }
        TerrainDef gWas = tg.TerrainAt(g), lowWas = tg.TerrainAt(low);
        Building lowEd = low.GetEdifice(map);
        ThingDef lowDef = lowEd?.def;
        bool lowFogged = map.fogGrid.IsFogged(low);
        Thing wall = null;
        SectionLayer layer = map.mapDrawer.SectionAt(g).GetLayer(typeof(SectionLayer_ABBelowShadows));
        try
        {
            lowEd?.DeSpawn();
            tg.SetTerrain(low, TerrainDefOf.Soil);
            wall = GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.Steel), low, map);
            map.fogGrid.Unfog(low);
            tg.SetTerrain(g, ABDefOf.AB_OpenAir);
            map.roofCollapseBuffer.Clear();
            Flush(map);
            layer.Regenerate();
            int verts = layer.subMeshes.Where(s => IsShadowShader(s.material)).Sum(s => s.verts.Count);
            bool resolves = ABBands.TryResolveVisibleBelow(map, bands, g, out IntVec3 shown, out int drop);
            c.Event("ground-shadow", new { ground = g.ToString(), basement = low.ToString(), verts, resolves, shown = shown.ToString(), drop });
            // The view must reach the basement wall, or the check proves nothing.
            Check(c, "a see-through ground cell over a basement wall shows the wall and draws no lower sun shadow",
                resolves && shown == low && drop == bands.Slot && verts == 0, new { verts, resolves, shown = shown.ToString(), drop });
        }
        finally
        {
            tg.SetTerrain(g, gWas);
            if (wall != null && wall.Spawned)
                wall.Destroy(DestroyMode.Vanish);
            tg.SetTerrain(low, lowWas);
            if (lowDef != null && low.GetEdifice(map) == null)
                GenSpawn.Spawn(lowDef, low, map, WipeMode.Vanish);
            if (lowFogged)
                map.fogGrid.Refog(CellRect.SingleCell(low));
            map.roofCollapseBuffer.Clear();
            Flush(map);
        }
    }

    /// <summary>A view 3 cells east of a +1 section, with the sun's shadow vector forced to 8 cells east: the
    /// section's lower sun shadows land in the view, so they must be drawn, as vanilla's own sun shadows are.</summary>
    static void ShadowsDrawnFromOffScreen(Context c, Map map, IntVec3 corner)
    {
        Section s = map.mapDrawer.SectionAt(corner);
        var layer = (SectionLayer_Dynamic)s.GetLayer(typeof(SectionLayer_ABBelowShadows));
        CellRect r = s.CellRect;
        CellRect view = CellRect.FromLimits(r.maxX + 4, r.minZ, r.maxX + 13, r.maxZ).ClipInsideMap(map);
        FieldInfo over = AccessTools.Field(typeof(SectionLayer_ABBelowShadows), "ShadowVectorOverride");
        if (view.IsEmpty || view.minX <= r.maxX + 3)
        {
            Check(c, "a section with room for a view east of it exists", false, new { section = r.ToString() });
            return;
        }
        bool still = false, moved = false;
        try
        {
            over?.SetValue(null, (Vector2?)Vector2.zero);
            still = layer.ShouldDrawDynamic(view);
            over?.SetValue(null, (Vector2?)new Vector2(8f, 0f));
            moved = layer.ShouldDrawDynamic(view);
        }
        finally
        {
            over?.SetValue(null, null);
        }
        c.Event("shadow-view", new { section = r.ToString(), view = view.ToString(), hook = over != null, still, moved });
        Check(c, "lower sun shadows of a section 3 cells off screen are drawn when the sun vector carries them 8 cells onto it",
            over != null && !still && moved, new { hook = over != null, still, moved });
    }

    /// <summary>A wall on the ground under open air on +1 casts a lower sun shadow from a +1 section. With the view
    /// east of that section and the sun vector carrying its shadows into the view, the wall is removed and the section
    /// updates and draws as in play: the drawn shadows must match a fresh rebuild. Only this layer is rebuilt, once,
    /// and nothing is dirtied.</summary>
    static void ShadowOfRemovedOffScreenCaster(Context c, Map map, ABBandMap bands)
    {
        int up = bands.surfaceBand + 1;
        CellRect ground = bands.RectOfBand(bands.surfaceBand);
        IntVec3 cell = ground.ContractedBy(12).Cells.Where(x => CellRect.CenteredOn(x, 1).Cells.All(y => y.GetEdifice(map) == null
                && !map.fogGrid.IsFogged(y) && !y.GetTerrain(map).IsWater && bands.Translate(y, up).GetTerrain(map) == ABDefOf.AB_OpenAir)
            && map.mapDrawer.SectionAt(bands.Translate(x, up)).CellRect.maxX + 9 < map.Size.x)
            .DefaultIfEmpty(IntVec3.Invalid).First();
        if (!cell.IsValid)
        {
            Check(c, "a ground cell under open air on +1, with room for a view east of its +1 section, exists", false);
            return;
        }
        IntVec3 above = bands.Translate(cell, up);
        Section sec = map.mapDrawer.SectionAt(above);
        var layer = (SectionLayer_Dynamic)sec.GetLayer(typeof(SectionLayer_ABBelowShadows));
        CellRect view = CellRect.FromLimits(sec.CellRect.maxX + 4, above.z - 2, sec.CellRect.maxX + 9, above.z + 2);
        FieldInfo over = AccessTools.Field(typeof(SectionLayer_ABBelowShadows), "ShadowVectorOverride");
        string Digest() => LayerDigest(layer, sec.CellRect);
        Thing wall = GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.Steel), cell, map);
        try
        {
            Flush(map);
            string before = Digest();
            over.SetValue(null, (Vector2?)new Vector2(8f, 0f));
            wall.Destroy(DestroyMode.Vanish);
            bool flagged = (sec.dirtyFlags & layer.relevantChangeTypes) != 0;
            sec.TryUpdate(view);
            bool offscreen = !sec.Bounds.Overlaps(view);
            var othersDirty = LayersOf(sec).Where(l => l != layer && l.Dirty).ToList();
            sec.DrawDynamicSections(view);
            string drawn = Digest();
            bool clean = !layer.Dirty;
            bool othersStill = othersDirty.All(l => l.Dirty);
            ulong flagsAfter = sec.dirtyFlags;
            layer.Regenerate();
            string fresh = Digest();
            c.Event("offscreen-caster-removed", new { cell = cell.ToString(), section = sec.CellRect.ToString(), view = view.ToString(), flagged, offscreen,
                changed = before != fresh, matches = drawn == fresh, clean, othersDirty = othersDirty.Select(l => l.GetType().Name).ToArray(), othersStill, flagsAfter });
            Check(c, "an off-screen section whose shadows reach the view draws them without a wall removed there, rebuilding only its shadow layer",
                flagged && offscreen && before != fresh && drawn == fresh && clean && othersStill && flagsAfter == 0,
                new { flagged, offscreen, changed = before != fresh, matches = drawn == fresh, clean, othersStill, flagsAfter });
        }
        finally
        {
            over.SetValue(null, null);
            if (wall.Spawned)
                wall.Destroy(DestroyMode.Vanish);
            sec.RegenerateAllLayers();
            foreach (SectionLayer l in LayersOf(sec))
                l.Dirty = false;
            Flush(map);
        }
    }

    /// <summary>A rock's graphic swapped to another rock's and back gives the same flat rock materials as before the
    /// swap, not a new set each time. The queued material differs while swapped, so one cached entry can't pass.</summary>
    static void FlatRockSwapBack(Context c)
    {
        ThingDef rock = ThingDefOf.Granite;
        ThingDef donor = DefDatabase<ThingDef>.GetNamedSilentFail("Marble") ?? DefDatabase<ThingDef>.GetNamedSilentFail("Limestone");
        GraphicData a = rock.graphicData;
        Material queue = MatBases.ShadowMask;
        MethodInfo plain = AccessTools.Method(typeof(SectionLayer_ABMountainCap), "FlatRockField", new[] { typeof(ThingDef), typeof(bool) });
        MethodInfo queued = AccessTools.Method(typeof(SectionLayer_ABMountainCap), "FlatRockField", new[] { typeof(ThingDef), typeof(Material), typeof(bool) });
        Material Field(ThingDef r) => (Material)plain.Invoke(null, new object[] { r, false });
        Material Queued(ThingDef r) => (Material)queued.Invoke(null, new object[] { r, queue, false });
        Material a1, b1, a2, qa1, qb1, qa2;
        try
        {
            a1 = Field(rock);
            qa1 = Queued(rock);
            rock.graphicData = donor.graphicData;
            b1 = Field(rock);
            qb1 = Queued(rock);
            rock.graphicData = a;
            a2 = Field(rock);
            qa2 = Queued(rock);
        }
        finally
        {
            rock.graphicData = a;
        }
        c.Event("flat-rock-swap", new { rock = rock.defName, donor = donor?.defName, a1 = a1?.GetInstanceID(), b1 = b1?.GetInstanceID(), a2 = a2?.GetInstanceID(),
            qa1 = qa1?.GetInstanceID(), qb1 = qb1?.GetInstanceID(), qa2 = qa2?.GetInstanceID() });
        Check(c, "a rock graphic swapped away and back reuses its flat rock materials", a1 != null && b1 != null && a1 != b1 && a1 == a2
            && qa1 != null && qb1 != null && qa1 != qb1 && qa1 == qa2,
            new { same = a1 == a2, sameQueued = qa1 == qa2, swapped = a1 != b1, swappedQueued = qa1 != qb1 });
    }

    // Drawn somewhere in the cell: a triangle holds one of five points in it (fields may be merged quads).
    static bool CoversCell(LayerSubMesh s, IntVec3 x) => new[] { (0.5f, 0.5f), (0.25f, 0.25f), (0.75f, 0.25f), (0.25f, 0.75f), (0.75f, 0.75f) }
        .Any(p => HoldsPoint(s, x.x + p.Item1, x.z + p.Item2));

    /// <summary>The cap draws its flat rock field in the cell.</summary>
    internal static bool CapFieldAt(Map map, IntVec3 x) => map.mapDrawer.SectionAt(x).GetLayer(typeof(SectionLayer_ABMountainCap)).subMeshes
        .Any(s => s.material != null && s.material.name.StartsWith("AB_FlatRockField_") && s.verts.Count > 0 && CoversCell(s, x));

    /// <summary>The root fill draws the ground past the rim in the cell. It prints that ground at its own cells and
    /// moves it up by its drop when drawn. False while the layer is not visible (broken).</summary>
    internal static bool RootDrawsAt(Map map, IntVec3 x)
    {
        SectionLayer l = map.mapDrawer.SectionAt(x).GetLayer(typeof(SectionLayer_ABRockRootFill));
        if (!l.Visible)
            return false;
        var drops = (AccessTools.Field(typeof(ABProjectedSectionLayer), "projectedInOrder")?.GetValue(l) as List<(LayerSubMesh mesh, int drop)>)
            ?.ToDictionary(e => e.mesh, e => e.drop);
        return l.subMeshes.Any(s => s.verts.Count > 0
            && CoversCell(s, new IntVec3(x.x, 0, x.z - (drops != null && drops.TryGetValue(s, out int d) ? d : 0))));
    }

    /// <summary>Visible +1 mass cells past which the root fill can pick ground (both builds have these tests).
    /// <paramref name="withTile"/>: only those that also have the ledge tile the root fill needs.</summary>
    internal static List<IntVec3> RimCells(Map map, ABBandMap bands, bool withTile)
    {
        Type rootT = typeof(SectionLayer_ABRockRootFill);
        MethodInfo pick = AccessTools.Method(rootT, "TryPickLedgeGround");
        MethodInfo interior = AccessTools.Method(typeof(SectionLayer_ABMountainCap), "LedgeInteriorTileFor");
        TerrainGrid tg = map.terrainGrid;
        var cells = new List<IntVec3>();
        foreach (IntVec3 x in bands.RectOfBand(bands.surfaceBand + 1).ContractedBy(2))
        {
            if (tg.TerrainAt(x) != ABDefOf.AB_MountainTop || bands.InGutter(x) || map.fogGrid.IsFogged(x) || x.GetEdifice(map) != null)
                continue;
            if (!(bool)pick.Invoke(null, new object[] { map, bands, tg, ABDefOf.AB_MountainTop, x, null, null, null }))
                continue;
            if (withTile && interior.Invoke(null, new object[] { map, bands, x }) == null)
                continue;
            cells.Add(x);
        }
        return cells;
    }

    /// <summary>Updates the map's sections as in play, then draws those holding the cells.</summary>
    internal static void UpdateAndDraw(Map map, IEnumerable<IntVec3> cells)
    {
        Flush(map);
        foreach (Section s in cells.Select(x => map.mapDrawer.SectionAt(x)).Distinct())
            s.DrawSection();
    }

    /// <summary>A +1 mass rim cell where the rock root fill draws the ground past the rim: the cap leaves its flat
    /// rock field out there. With its ledge tile switch off the root fill draws nothing, so the cap must draw its
    /// field. The root fill is then switched off and on with the dev action, from this map and from another one.
    /// After each switch this map updates and draws as in play: every rim cell must have the root fill or the cap's
    /// field, and the chosen cell has the field while the root fill is off, and the root fill and no field while
    /// it is on.</summary>
    static void CapFieldWithoutRootFill(Context c, Map map, ABBandMap bands)
    {
        Type rootT = typeof(SectionLayer_ABRockRootFill);
        var all = RimCells(map, bands, false);
        var holes = all.Where(x => !RootDrawsAt(map, x) && !CapFieldAt(map, x)).Select(x => x.ToString()).ToList();
        c.Event("cap-field-root-fill-holes", new { count = holes.Count, cells = holes.Take(20).ToArray() });
        Check(c, "no +1 mass cell past which the root fill could pick ground is left without both the cap's rock field and the root fill",
            holes.Count == 0, new { count = holes.Count, cells = holes.Take(20).ToArray() });
        var rims = RimCells(map, bands, true);
        IntVec3 cell = rims.Where(x => RootDrawsAt(map, x) && !CapFieldAt(map, x)).DefaultIfEmpty(IntVec3.Invalid).First();
        if (!cell.IsValid)
        {
            Check(c, "a +1 mass rim cell where the root fill draws the ground past the rim and the cap leaves its field out exists", false, new { picked = rims.Count });
            return;
        }
        FieldInfo broken = AccessTools.Field(rootT, "broken");
        FieldInfo enabled = AccessTools.Field(rootT, "Enabled");
        FieldInfo ledge = AccessTools.Field(typeof(SectionLayer_ABMountainCap), "LedgeRockTile");
        SectionLayer cap = map.mapDrawer.SectionAt(cell).GetLayer(typeof(SectionLayer_ABMountainCap));
        bool withLedgeOff;
        try
        {
            ledge.SetValue(null, false);
            cap.Regenerate();
            withLedgeOff = CapFieldAt(map, cell);
        }
        finally
        {
            ledge.SetValue(null, true);
            cap.Regenerate();
        }
        c.Event("cap-field-ledge-off", new { cell = cell.ToString(), withLedgeOff });
        Check(c, "the cap draws its rock field on a rim cell when its ledge tile is off", withLedgeOff, new { withLedgeOff });

        Map other = Find.Maps.FirstOrDefault(m => m != map);
        MethodInfo toggle = typeof(ABMod).Assembly.GetTypes().Select(t => AccessTools.Method(t, "V2ToggleRockRootFill")).FirstOrDefault(m => m != null);
        if (other == null || toggle == null)
        {
            Check(c, "a second map and the root fill toggle exist", false, new { other = other != null, toggle = toggle != null });
            return;
        }
        var steps = new List<object>();
        bool allGood = true;
        void Step(string name, Map from, bool wantOn)
        {
            Current.Game.CurrentMap = from;
            try { toggle.Invoke(null, null); }
            finally { Current.Game.CurrentMap = map; }
            UpdateAndDraw(map, rims);
            bool on = (bool)enabled.GetValue(null);
            var gaps = rims.Where(x => !RootDrawsAt(map, x) && !CapFieldAt(map, x)).Select(x => x.ToString()).ToList();
            bool root = RootDrawsAt(map, cell), field = CapFieldAt(map, cell);
            bool good = on == wantOn && gaps.Count == 0 && (wantOn ? root && !field : field);
            allGood &= good;
            steps.Add(new { name, on, gaps = gaps.Count, firstGaps = gaps.Take(5).ToArray(), root, field, good });
        }
        try
        {
            Step("off from this map", map, false);
            Step("on from the other map", other, true);
            Step("off from the other map", other, false);
            Step("on from this map", map, true);
        }
        finally
        {
            Current.Game.CurrentMap = map;
            broken.SetValue(null, false);
            enabled.SetValue(null, true);
            foreach (Map m in Find.Maps)
                if (m.mapDrawer != null && AccessTools.Field(typeof(MapDrawer), "sections").GetValue(m.mapDrawer) != null)
                    m.mapDrawer.RegenerateEverythingNow();
        }
        c.Event("cap-field-root-fill", new { cell = cell.ToString(), other = other.uniqueID, rims = rims.Count, steps });
        Check(c, "with the root fill switched off and on from this map and another, every rim cell keeps the root fill or the cap's field after a normal update, and the root fill draws where the cap drops its field",
            allGood, steps);
    }

    /// <summary>Every layer that reads the root fill's state (PR #135 audit): the root fill and the cap
    /// (TryLedgeGroundUnder) and the lower lighting (LitAsOpenEdge). The cap's snow and sand are kept as a control.</summary>
    internal static readonly Type[] RootFillReaders = { typeof(SectionLayer_ABBelowLighting), typeof(SectionLayer_ABRockRootFill),
        typeof(SectionLayer_ABMountainCap), typeof(SectionLayer_ABCapSnow), typeof(SectionLayer_ABCapSand) };

    /// <summary>The lower lighting's vertex alphas, or null when it has no mesh.</summary>
    internal static string LightAlphas(Section s)
    {
        SectionLayer l = s.GetLayer(typeof(SectionLayer_ABBelowLighting));
        var m = l == null ? null : AccessTools.Field(typeof(SectionLayer_ABBelowLighting), "mesh").GetValue(l) as LayerSubMesh;
        return m?.mesh == null || m.mesh.vertexCount == 0 ? null : string.Join(",", m.mesh.colors32.Select(x => x.a));
    }

    /// <summary>Hash of what a root fill reader draws; the lower lighting by its vertex alphas.</summary>
    internal static string ReaderDigest(Section s, SectionLayer l)
    {
        if (l is SectionLayer_ABBelowLighting)
            return "light:" + (LightAlphas(s) ?? "none");
        return LayerDigest(l, s.CellRect);
    }

    /// <summary>The root fill readers in the sections that draw differently once regenerated from scratch.</summary>
    internal static List<string> StaleReaders(IEnumerable<Section> sections)
    {
        var stale = new List<string>();
        foreach (Section s in sections)
            foreach (Type t in RootFillReaders)
            {
                SectionLayer l = s.GetLayer(t);
                if (l == null)
                    continue;
                string seen = ReaderDigest(s, l);
                l.Regenerate();
                if (ReaderDigest(s, l) != seen)
                    stale.Add(t.Name + "@" + s.CellRect);
            }
        return stale;
    }

    /// <summary>A +1 cell with open air in the 3x3 around it, for <see cref="StageRock"/>; cells in
    /// <paramref name="prefer"/> come first.</summary>
    internal static IntVec3 RockSpot(Map map, ABBandMap bands, Func<IntVec3, bool> prefer = null)
    {
        var spots = bands.RectOfBand(bands.surfaceBand + 1).ContractedBy(8).Cells
            .Where(x => CellRect.CenteredOn(x, 1).Cells.All(y => y.GetEdifice(map) == null && y.GetTerrain(map) == ABDefOf.AB_OpenAir));
        if (prefer != null)
            spots = spots.OrderBy(x => prefer(x) ? 0 : 1);
        return spots.DefaultIfEmpty(IntVec3.Invalid).First();
    }

    /// <summary>An exposed granite rock under a thick roof at pos, on mountain top with no roof or fog around it, so
    /// the lower lighting lights it as an open edge. Returns the undo, which rebuilds the map's meshes.</summary>
    internal static Action StageRock(Map map, IntVec3 pos)
    {
        TerrainGrid tg = map.terrainGrid;
        var area = CellRect.CenteredOn(pos, 1).Cells.ToList();
        var was = area.Select(y => (y, t: tg.TerrainAt(y), roof: map.roofGrid.RoofAt(y), fog: map.fogGrid.IsFogged(y))).ToList();
        foreach (IntVec3 y in area)
        {
            tg.SetTerrain(y, ABDefOf.AB_MountainTop);
            map.fogGrid.Unfog(y);
            map.roofGrid.SetRoof(y, null);
        }
        Thing rock = GenSpawn.Spawn(ThingDefOf.Granite, pos, map);
        map.roofGrid.SetRoof(pos, RoofDefOf.RoofRockThick);
        map.roofCollapseBuffer.Clear();
        return () =>
        {
            if (rock.Spawned)
                rock.Destroy(DestroyMode.Vanish);
            foreach (var (y, t, roof, fog) in was)
            {
                tg.SetTerrain(y, t);
                map.roofGrid.SetRoof(y, roof);
                if (fog)
                    map.fogGrid.Refog(CellRect.SingleCell(y));
            }
            map.roofCollapseBuffer.Clear();
            map.mapDrawer.RegenerateEverythingNow();
        };
    }

    /// <summary>An exposed granite rock under a thick roof on +1, and a rim cell where the root fill draws: the root
    /// fill is switched off and on from the other map, and after each switch this map updates and draws as in play.
    /// In the two sections holding the rock and the rim cell, each root fill reader must then match a fresh rebuild.
    /// The rock's lighting must also be a real mesh whose alphas change with the root fill off and come back with it
    /// on, so a LitAsOpenEdge that never lights anything, or two missing meshes, can't pass.</summary>
    static void RootFillToggleRebuildsReaders(Context c, Map map, ABBandMap bands)
    {
        Map other = Find.Maps.FirstOrDefault(m => m != map);
        MethodInfo toggle = typeof(ABMod).Assembly.GetTypes().Select(t => AccessTools.Method(t, "V2ToggleRockRootFill")).FirstOrDefault(m => m != null);
        var rims = RimCells(map, bands, true);
        IntVec3 rim = rims.Where(x => RootDrawsAt(map, x) && !CapFieldAt(map, x)).DefaultIfEmpty(IntVec3.Invalid).First();
        IntVec3 pos = RockSpot(map, bands);
        if (other == null || toggle == null || !rim.IsValid || !pos.IsValid)
        {
            Check(c, "a second map, the root fill toggle, a rim cell and room for a rock on +1 exist", false,
                new { other = other != null, toggle = toggle != null, rim = rim.ToString(), pos = pos.ToString() });
            return;
        }
        Action undo = StageRock(map, pos);
        Section rockSec = map.mapDrawer.SectionAt(pos);
        var sections = new[] { rockSec, map.mapDrawer.SectionAt(rim) }.Distinct().ToList();
        var steps = new List<object>();
        bool allGood = true;
        string baseline = null, off = null, on = null;
        try
        {
            Flush(map);
            foreach (Section s in sections)
                s.RegenerateAllLayers();
            baseline = LightAlphas(rockSec);
            foreach (string name in new[] { "off from the other map", "on from the other map" })
            {
                Current.Game.CurrentMap = other;
                try { toggle.Invoke(null, null); }
                finally { Current.Game.CurrentMap = map; }
                UpdateAndDraw(map, new[] { pos, rim });
                if (off == null)
                    off = LightAlphas(rockSec);
                else
                    on = LightAlphas(rockSec);
                var stale = StaleReaders(sections);
                allGood &= stale.Count == 0;
                steps.Add(new { name, stale });
            }
        }
        finally
        {
            Current.Game.CurrentMap = map;
            AccessTools.Field(typeof(SectionLayer_ABRockRootFill), "Enabled").SetValue(null, true);
            AccessTools.Method(typeof(SectionLayer_ABRockRootFill), "RootFillChanged").Invoke(null, new object[] { null });
            undo();
        }
        bool lit = baseline != null && off != null && off != baseline && on == baseline;
        c.Event("root-fill-readers", new { rock = pos.ToString(), rim = rim.ToString(), sections = sections.Select(x => x.CellRect.ToString()).ToArray(), steps,
            lightVerts = baseline?.Count(ch => ch == ',') + 1, offChanged = off != baseline, onBack = on == baseline });
        Check(c, "after the root fill is switched from another map and this map updates as in play, every root fill reader in the rock's and the rim cell's sections matches a fresh rebuild",
            allGood, steps);
        Check(c, "the staged rock's lower lighting is a real mesh that changes with the root fill off and comes back with it on",
            lit, new { hasMesh = baseline != null, offChanged = off != baseline, onBack = on == baseline });
    }

    /// <summary>True when one of the submesh's triangles holds the point (x, z).</summary>
    static bool HoldsPoint(LayerSubMesh s, float px, float pz)
    {
        for (int i = 0; i + 2 < s.tris.Count; i += 3)
            if (TriangleHolds(s.verts[s.tris[i]], s.verts[s.tris[i + 1]], s.verts[s.tris[i + 2]], px, pz))
                return true;
        return false;
    }

    /// <summary>True when the triangle (in x and z) holds the point, edges included.</summary>
    internal static bool TriangleHolds(Vector3 a, Vector3 b, Vector3 d, float px, float pz)
    {
        float d1 = (px - b.x) * (a.z - b.z) - (a.x - b.x) * (pz - b.z);
        float d2 = (px - d.x) * (b.z - d.z) - (b.x - d.x) * (pz - d.z);
        float d3 = (px - a.x) * (d.z - a.z) - (d.x - a.x) * (pz - a.z);
        bool neg = d1 < 0 || d2 < 0 || d3 < 0, pos = d1 > 0 || d2 > 0 || d3 > 0;
        return !(neg && pos);
    }

    /// <summary>The thin rock rooftop's label and description load from its def.</summary>
    static void ThinRooftopLabel(Context c)
    {
        TerrainDef t = ABDefOf.AB_ThinRockRooftop;
        c.Event("thin-rooftop-label", new { t.label, labelCap = t.LabelCap.ToString(), t.description });
        Check(c, "the thin rock rooftop keeps its label and description", t.label == "thin rock rooftop"
            && t.description != null && t.description.StartsWith("The bare stone top of a thin rock roof"), new { t.label, t.description });
    }

    /// <summary>A terrain change on floor +1 one cell in from a section's west edge dirties the depth shade of the
    /// section west of it on +1 (its dirty reach is 3 cells, and the cell is in the section's fourth row, so the
    /// sections south of it are out of reach). That private flag must not be mirrored up: the matching sections on +2 stay clean, while the
    /// cell's own section on +2 is dirtied as usual.</summary>
    static void NoMirrorOfReachFlags(Context c, Map map, ABBandMap bands, TerrainGrid tg, IntVec3 corner)
    {
        IntVec3 cell = new IntVec3(corner.x + 1, 0, corner.z + 3);
        IntVec3 above = Up(map, cell);
        if (!above.InBounds(map) || bands.BandOf(above) != bands.BandOf(cell) + 1 || bands.InGutter(above))
        {
            Check(c, "the cell two floors up from the mirror probe is on floor +2", false, new { cell = cell.ToString(), above = above.ToString() });
            return;
        }
        Flush(map);
        TerrainDef was = tg.TerrainAt(cell);
        ulong Flags(IntVec3 x) => x.InBounds(map) ? map.mapDrawer.SectionAt(x).dirtyFlags : 0UL;
        try
        {
            tg.SetTerrain(cell, ABDefOf.AB_MountainTop);
            var neighbours = new[] { IntVec3.West, IntVec3.South, IntVec3.West + IntVec3.South }
                .Select(d => above + new IntVec3(d.x * Section.Size, 0, d.z * Section.Size)).ToArray();
            ulong own = Flags(above);
            var dirty = neighbours.Select(x => Flags(x)).ToArray();
            var lowNeighbours = new[] { IntVec3.West, IntVec3.South, IntVec3.West + IntVec3.South }
                .Select(d => Flags(cell + new IntVec3(d.x * Section.Size, 0, d.z * Section.Size))).ToArray();
            c.Event("reach-flag-mirror", new { cell = cell.ToString(), above = above.ToString(), own, upNeighbours = dirty, lowNeighbours });
            // The +2 neighbours may take the mirror's own flags (a multi-cell thing's footprint, the cells beside the
            // column); only the reach flags must stay on +1.
            ulong reach = (ulong)ABDefOf.AB_DepthShade | (ulong)ABDefOf.AB_ShadowMask;
            Check(c, "a terrain change on +1 near a section corner sends none of its private reach flags to the +2 sections they reach on +1",
                own != 0 && dirty.All(f => (f & reach) == 0) && (lowNeighbours[0] & reach) != 0, new { own, upNeighbours = dirty, lowNeighbours });
        }
        finally
        {
            tg.SetTerrain(cell, was);
            Flush(map);
        }
    }

    /// <summary>The cap's fallback rock comes from this map's own tile and bands, not from the carve's palette cache,
    /// which is keyed on the biome alone: a palette another map of the same biome left there (a rock this map's tile
    /// cannot have) must not reach it, whether the cache is filled before or after this map first asks.</summary>
    static void FallbackRockOwnMap(Context c, Map map)
    {
        var bands = ABBands.CompOf(map);
        Type rocksT = AccessTools.TypeByName("AsAboveSoBelow.ABBandRocks");
        Type paletteT = AccessTools.Inner(rocksT, "Palette");
        var cache = (System.Collections.IDictionary)AccessTools.Field(rocksT, "cache").GetValue(null);
        FieldInfo cached = AccessTools.Field(typeof(ABBandMap), "fallbackRock");
        MethodInfo fallback = AccessTools.Method(typeof(SectionLayer_ABMountainCap), "FallbackRock");
        MethodInfo biomeOf = AccessTools.Method(rocksT, "BiomeOfBand");
        var biomes = Enumerable.Range(0, bands.bandCount).Select(b => (BiomeDef)biomeOf.Invoke(null, new object[] { map, bands, b }) ?? map.Biome)
            .Distinct().ToList();
        var saved = biomes.ToDictionary(b => b, b => cache.Contains(b) ? cache[b] : null);
        foreach (BiomeDef b in biomes) cache.Remove(b);
        var own = ((List<ThingDef>)AccessTools.Method(rocksT, "AllRocksOnMap").Invoke(null, new object[] { map })).ToList();
        ThingDef foreign = DefDatabase<ThingDef>.AllDefs.FirstOrDefault(d => d.IsNonResourceNaturalRock && d.building?.naturalTerrain != null
            && !own.Contains(d));
        object poison = Activator.CreateInstance(paletteT, true);
        AccessTools.Field(paletteT, "rocks").SetValue(poison, new List<ThingDef> { foreign });
        AccessTools.Field(paletteT, "noises").SetValue(poison, new List<Verse.Noise.Perlin>());
        AccessTools.Field(paletteT, "gravel").SetValue(poison, TerrainDefOf.Gravel);
        object keep = cached.GetValue(bands);
        try
        {
            void Poison() { foreach (BiomeDef b in biomes) cache[b] = poison; }
            void Clear() { foreach (BiomeDef b in biomes) cache.Remove(b); }
            // Another map filled the cache first, then this map asks.
            Poison();
            cached.SetValue(bands, null);
            var first = (ThingDef)fallback.Invoke(null, new object[] { map });
            // This map asked first, then another map filled the cache, and the comp's cache is gone (a reload).
            Clear();
            cached.SetValue(bands, null);
            var mineFirst = (ThingDef)fallback.Invoke(null, new object[] { map });
            Poison();
            cached.SetValue(bands, null);
            var second = (ThingDef)fallback.Invoke(null, new object[] { map });
            c.Event("fallback-rock-own-map", new { biomes = biomes.Select(b => b.defName).ToArray(), own = own.Select(d => d.defName).ToArray(), foreign = foreign?.defName,
                first = first?.defName, mineFirst = mineFirst?.defName, second = second?.defName });
            Check(c, "the cap's fallback rock is this map's own, whatever palette another map of the same biome left in the carve cache",
                foreign != null && own.Count > 0 && first == own[0] && mineFirst == own[0] && second == own[0],
                new { foreign = foreign?.defName, first = first?.defName, mineFirst = mineFirst?.defName, second = second?.defName });
        }
        finally
        {
            foreach (var kv in saved)
                if (kv.Value != null) cache[kv.Key] = kv.Value; else cache.Remove(kv.Key);
            cached.SetValue(bands, keep);
        }
    }

    /// <summary>Sections a box of cells falls in, one cell from each, clipped to the map.</summary>
    static List<IntVec3> SectionsOf(Map map, IntVec3 centre, int r)
    {
        var list = new List<IntVec3>();
        int minX = Mathf.Max(centre.x - r, 0), maxX = Mathf.Min(centre.x + r, map.Size.x - 1);
        int minZ = Mathf.Max(centre.z - r, 0), maxZ = Mathf.Min(centre.z + r, map.Size.z - 1);
        for (int sx = minX / Section.Size; sx <= maxX / Section.Size; sx++)
            for (int sz = minZ / Section.Size; sz <= maxZ / Section.Size; sz++)
                list.Add(new IntVec3(Mathf.Max(minX, sx * Section.Size), 0, Mathf.Max(minZ, sz * Section.Size)));
        return list;
    }

    /// <summary>A rock spawned on the ground under a closed patch of floor +1 (<paramref name="patch"/>, radius 3 around
    /// <paramref name="one"/>), with every floor above it opened over the patch. Read before vanilla's update runs:
    /// with mountain top, every section within two cells of the column is dirtied on +1 (for the cap, and its snow and
    /// sand) and on each floor above; with a built rooftop, which takes no rock from below, no floor above +1 is. Then,
    /// for mountain top, through vanilla's update, each floor above draws <paramref name="probe"/> (a +1 cell beside
    /// the column) in the cap's new rock. Restores everything after.</summary>
    static void CapRockEdit(Context c, Map map, ABBandMap bands, TerrainGrid tg, string name, IntVec3 one, IntVec3 probe, TerrainDef patch, string cover = null)
    {
        int slot = bands.Slot, upper = bands.bandCount - 1 - bands.surfaceBand;
        bool mass = patch == ABDefOf.AB_MountainTop;
        IntVec3 Lift(IntVec3 x, int k) => new IntVec3(x.x, 0, x.z + k * slot);
        bool Usable(IntVec3 x) => x.InBounds(map) && !bands.InGutter(x) && bands.BandOf(x) > bands.surfaceBand;
        IntVec3 g = Lift(one, -1);
        if (!Usable(one) || !g.InBounds(map) || Enumerable.Range(1, upper - 1).Any(k => !Usable(Lift(one, k))))
        {
            Check(c, "the cap rock edit cell " + name + " is on floor +1 with every floor above it in the band", false, new { one = one.ToString() });
            return;
        }
        var terrain = new List<(IntVec3 at, TerrainDef def)>();
        foreach (IntVec3 x in CellRect.CenteredOn(one, 3).ClipInsideMap(map))
        {
            if (Usable(x))
            {
                terrain.Add((x, tg.TerrainAt(x)));
                tg.SetTerrain(x, patch);
                map.fogGrid.Unfog(x);
            }
            for (int k = 1; k < upper; k++)
            {
                IntVec3 y = Lift(x, k);
                if (Usable(y))
                {
                    terrain.Add((y, tg.TerrainAt(y)));
                    tg.SetTerrain(y, ABDefOf.AB_OpenAir);
                    map.fogGrid.Unfog(y);
                }
            }
        }
        // No rock or mined floor within two of the ground cell, so the cap's rock around it is the edit's.
        var removed = new List<(IntVec3 at, ThingDef def)>();
        // A removed rock leaves its mined floor, so the floors are cleared after the rocks.
        foreach (IntVec3 col in CellRect.CenteredOn(g, 2).ClipInsideMap(map))
            terrain.Add((col, tg.TerrainAt(col)));
        foreach (IntVec3 col in CellRect.CenteredOn(g, 2).ClipInsideMap(map))
        {
            for (IntVec3 x = col; x.z >= 0; x = new IntVec3(x.x, 0, x.z - slot))
            {
                Building rock = x.InBounds(map) ? x.GetEdifice(map) : null;
                if (rock != null && rock.def.building != null && rock.def.building.isNaturalRock)
                {
                    removed.Add((x, rock.def));
                    rock.DeSpawn();
                }
            }
        }
        foreach (IntVec3 col in CellRect.CenteredOn(g, 2).ClipInsideMap(map))
            if (tg.TerrainAt(col).defName.EndsWith("_RoughHewn"))
                tg.SetTerrain(col, TerrainDefOf.Soil);
        map.roofCollapseBuffer.Clear();
        var capRockM = AccessTools.Method(typeof(SectionLayer_ABMountainCap), "CapRockAt");
        ThingDef CapRock(IntVec3 x) => (ThingDef)capRockM.Invoke(null, new object[] { map, x, slot });
        Thing spawned = null;
        var covers = new List<Thing>();
        var fogged = new List<IntVec3>();
        try
        {
            Flush(map);
            ThingDef before = CapRock(probe);
            var rocks = new[] { "Marble", "Limestone", "Sandstone", "Slate", "Granite" }.Select(n => DefDatabase<ThingDef>.GetNamedSilentFail(n)).ToList();
            ThingDef rock = rocks.First(d => d != null && d != before);
            // Every +1 cell within one of the column fogged, or holding natural rock (of a third kind, so its own field
            // from above is neither rock): none is a cap surface, and only its mass terrain opens the gate.
            foreach (IntVec3 x in CellRect.CenteredOn(one, 1).ClipInsideMap(map))
            {
                if (cover == "fog")
                {
                    map.fogGrid.Refog(CellRect.SingleCell(x));
                    fogged.Add(x);
                }
                else if (cover == "rock")
                    covers.Add(GenSpawn.Spawn(rocks.First(d => d != null && d != before && d != rock), x, map, WipeMode.Vanish));
            }
            if (cover != null)
                Flush(map);
            bool probed = CapRockBoxProbe.Patch();
            CapRockBoxProbe.boxes = 0;
            spawned = GenSpawn.Spawn(rock, g, map, WipeMode.Vanish);
            int boxes = CapRockBoxProbe.boxes;
            string oneAfter = tg.TerrainAt(one)?.defName;
            CapRockBoxProbe.Unpatch();
            map.roofCollapseBuffer.Clear();
            ulong below = (ulong)ABDefOf.AB_BelowThings, shade = (ulong)ABDefOf.AB_DepthShade;
            var floors = new List<object>();
            bool ok = true;
            for (int k = 0; k < upper; k++)
            {
                var secs = SectionsOf(map, Lift(one, k), 2);
                var flags = secs.Select(x => map.mapDrawer.SectionAt(x).dirtyFlags).ToList();
                bool all = k == 0 ? flags.All(f => (f & below) != 0 && (f & shade) != 0) : flags.All(f => (f & below) != 0);
                ok &= !mass || all;
                floors.Add(new { floor = k + 1, sections = flags.Count, flags });
            }
            // Under a rooftop the cap reads no rock from below, so no cap-rock box is sent. The mirror's own dirty may
            // still reach the sections beside the column where the cell above it shows the floor below.
            ok &= probed && (mass ? boxes > 0 : boxes == 0);
            Flush(map);
            ThingDef after = CapRock(probe);
            var views = new List<object>();
            if (mass)
            {
                ok &= after != before;
                // A fogged +1 cell is not drawn from above; its dirty is what counts.
                for (int k = 1; k < upper && cover != "fog"; k++)
                {
                    IntVec3 view = Lift(probe, k);
                    List<string> Mats() => Subs(map, view, typeof(SectionLayer_ABBelowV2), false).Where(q => q.material != null
                        && Enumerable.Range(0, q.tris.Count / 3).Any(i =>
                        {
                            Vector3 m = (q.verts[q.tris[3 * i]] + q.verts[q.tris[3 * i + 1]] + q.verts[q.tris[3 * i + 2]]) / 3f;
                            return m.x > probe.x && m.x < probe.x + 1 && m.z > probe.z && m.z < probe.z + 1;
                        })).Select(q => q.material.name).Distinct().OrderBy(n => n).ToList();
                    var mats = Mats();
                    // The old rock can still fade in from a neighbouring mass cell that keeps it, so the dirty's mesh is
                    // held to a fresh regeneration of the section rather than to the old rock's absence.
                    map.mapDrawer.SectionAt(view).GetLayer(typeof(SectionLayer_ABBelowV2)).Regenerate();
                    var fresh = Mats();
                    ok &= mats.Contains("AB_FlatRockField_" + after?.defName) && mats.SequenceEqual(fresh);
                    var massNear = GenAdj.AdjacentCells.Select(d => probe + d).Where(x => x.InBounds(map)
                        && (bool)AccessTools.Method(typeof(SectionLayer_ABMountainCap), "IsCapMassTerrain").Invoke(null, new object[] { tg.TerrainAt(x) })).Select(x => x.x + ":" + x.z + "=" + CapRock(x)?.defName).ToArray();
                    views.Add(new { floor = k + 1, mats, fresh, massNear });
                }
            }
            IntVec3 pg = Lift(probe, -1);
            var around = CellRect.CenteredOn(pg, 1).ClipInsideMap(map).Cells.Select(x => x.x + ":" + x.z + "=" + tg.TerrainAt(x)?.defName
                + "/" + (x.GetEdifice(map)?.def.defName ?? "-")).ToArray();
            c.Event("cap-rock-edit-ground", new { name, probeGround = pg.ToString(), around, band = bands.BandOf(pg), gBand = bands.BandOf(g) });
            c.Event("cap-rock-edit", new { name, cover, one = one.ToString(), probe = probe.ToString(), patch = patch.defName, rock = rock.defName,
                before = before?.defName, after = after?.defName, floors, views, boxes, oneAfter });
            string under = cover == "fog" ? "fogged mountain top " : cover == "rock" ? "mountain top holding natural rock " : "closed mountain top ";
            Check(c, mass ? "a ground rock edit under " + under + name + " dirties every section in reach on +1 and above"
                    + (cover == "fog" ? "" : ", and the views take the new rock")
                : "a ground rock edit under a built rooftop " + name + " sends no cap-rock box above", ok, new { floors, views, boxes });
        }
        finally
        {
            if (spawned != null && spawned.Spawned)
                spawned.DeSpawn();
            foreach (Thing t in covers)
                if (t.Spawned)
                    t.DeSpawn();
            foreach (IntVec3 x in fogged)
                map.fogGrid.Unfog(x);
            foreach (var r in removed)
                GenSpawn.Spawn(r.def, r.at, map);
            foreach (var t in Enumerable.Reverse(terrain))
                tg.SetTerrain(t.at, t.def);
            map.roofCollapseBuffer.Clear();
            Flush(map);
        }
    }

    /// <summary>Ground rock edits at a section edge, at the map's east edge across a section boundary in z, and under a
    /// built rooftop as a control.</summary>
    static void CapRockEdits(Context c, Map map, ABBandMap bands, TerrainGrid tg, IntVec3 corner)
    {
        CapRockEdit(c, map, bands, tg, "at a section corner", corner, corner + IntVec3.West, ABDefOf.AB_MountainTop);
        IntVec3 edge = new IntVec3(map.Size.x - 2, 0, corner.z);
        CapRockEdit(c, map, bands, tg, "at the map's east edge across a section boundary", edge, edge + IntVec3.South, ABDefOf.AB_MountainTop);
        CapRockEdit(c, map, bands, tg, "at a section corner", corner, corner + IntVec3.West, ABDefOf.AB_RoofSurface);
        CapRockEdit(c, map, bands, tg, "at a section corner", corner, corner + IntVec3.West, ABDefOf.AB_MountainTop, "fog");
        CapRockEdit(c, map, bands, tg, "at a section corner", corner, corner + IntVec3.West, ABDefOf.AB_MountainTop, "rock");
    }

    /// <summary>
    /// A ground edit that turns a +1 soil rim's rock from linked to variant, at a section boundary. Core has no
    /// variant natural rock, so a rock not on this map has its graphic swapped for a non-linked one (a tree's) for the
    /// test. On +1, just below the section boundary at <paramref name="corner"/>.z: a soil rim cell R with a drop to the
    /// south, laid floor on either side, and soil to the north, so R is the only cell within one of its column that
    /// takes its rock from below. R's ground is a mined granite floor (linked), so R is a rim tile and its rock fades
    /// onto N, the soil cell north of it across the boundary; snow lies on the patch. Making the ground a mined floor of
    /// the variant rock ends R's rim: through vanilla's update, the fade on N must go, and the cap snow on R with it.
    /// Restores everything after.
    /// </summary>
    static void RimRockTurnsVariant(Context c, Map map, ABBandMap bands, TerrainGrid tg, IntVec3 corner, TerrainDef rimTerrain)
    {
        bool mass = rimTerrain == ABDefOf.AB_MountainTop;
        int slot = bands.Slot;
        int cx = corner.x, cz = corner.z;
        IntVec3 r = new IntVec3(cx + 2, 0, cz - 1), n = new IntVec3(cx + 2, 0, cz), g = new IntVec3(r.x, 0, r.z - slot);
        var allRocks = (List<ThingDef>)AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABBandRocks"), "AllRocksOnMap").Invoke(null, new object[] { map });
        ThingDef variant = new[] { "Sandstone", "Marble", "Limestone", "Slate", "Granite" }.Select(x => DefDatabase<ThingDef>.GetNamedSilentFail(x))
            .FirstOrDefault(d => d != null && !allRocks.Contains(d) && d.building?.leaveTerrain != null);
        ThingDef linked = ThingDefOf.Granite;
        if (variant == null || variant == linked)
        {
            Check(c, "a rock not on this map exists for the variant rock test", false, new { rocks = allRocks.Select(d => d.defName).ToArray() });
            return;
        }
        FieldInfo cachedGraphic = AccessTools.Field(typeof(GraphicData), "cachedGraphic");
        object oldGraphic = cachedGraphic.GetValue(variant.graphicData);
        Graphic variantGraphic = VariantGraphic();
        var terrain = new List<(IntVec3 at, TerrainDef def)>();
        var snow = new List<(IntVec3 at, float depth)>();
        CellRect patch = CellRect.FromLimits(cx - 2, cz - 2, cx + 6, cz + 3);
        foreach (IntVec3 x in patch)
        {
            terrain.Add((x, tg.TerrainAt(x)));
            snow.Add((x, map.snowGrid.GetDepth(x)));
        }
        foreach (IntVec3 x in CellRect.CenteredOn(g, 2).ClipInsideMap(map))
            terrain.Add((x, tg.TerrainAt(x)));
        var removed = new List<(IntVec3 at, ThingDef def)>();
        foreach (IntVec3 col in CellRect.CenteredOn(g, 2).ClipInsideMap(map))
            for (IntVec3 x = col; x.z >= 0; x = new IntVec3(x.x, 0, x.z - slot))
            {
                Building rock = x.InBounds(map) ? x.GetEdifice(map) : null;
                if (rock != null && rock.def.building != null && rock.def.building.isNaturalRock)
                {
                    removed.Add((x, rock.def));
                    rock.DeSpawn();
                }
            }
        map.roofCollapseBuffer.Clear();
        try
        {
            foreach (IntVec3 x in CellRect.CenteredOn(g, 2).ClipInsideMap(map))
                if (tg.TerrainAt(x).defName.EndsWith("_RoughHewn"))
                    tg.SetTerrain(x, TerrainDefOf.Soil);
            tg.SetTerrain(g, linked.building.leaveTerrain);
            foreach (IntVec3 x in patch)
                tg.SetTerrain(x, ABDefOf.AB_OpenAir);
            foreach (IntVec3 x in CellRect.FromLimits(cx - 1, cz, cx + 5, cz + 2))
                tg.SetTerrain(x, TerrainDefOf.Soil);
            tg.SetTerrain(r, rimTerrain);
            foreach (IntVec3 x in new[] { r + IntVec3.West, r + IntVec3.East })
            {
                tg.SetTerrain(x, TerrainDefOf.Soil);
                tg.SetTerrain(x, TerrainDefOf.WoodPlankFloor);
            }
            foreach (IntVec3 x in patch)
            {
                map.fogGrid.Unfog(x);
                map.snowGrid.SetDepth(x, 0.8f);
            }
            cachedGraphic.SetValue(variant.graphicData, variantGraphic);
            Flush(map);
            var drawsOn = AccessTools.Method(typeof(SectionLayer_ABMountainCap), "CapDrawsOn");
            bool Rim() => (bool)drawsOn.Invoke(null, new object[] { map, bands, r });
            var coversM = AccessTools.Method(typeof(SectionLayer_ABMountainCap), "CapCovers");
            bool CoversN() => (bool)coversM.Invoke(null, new object[] { map, bands, n });
            Type capSnow = ModType("SectionLayer_ABCapSnow");
            bool IsRockFade(Material m) => m?.name != null && m.name.StartsWith("AB_FlatRockFade_");
            int[] Read() => new[] { TrisIn(map, typeof(SectionLayer_ABMountainCap), n, IsRockFade), TrisIn(map, capSnow, r, m => m != null) };
            bool rimBefore = Rim(), coverBefore = CoversN();
            int[] before = Read();
            tg.SetTerrain(g, variant.building.leaveTerrain);
            ulong shade = (ulong)ABDefOf.AB_DepthShade;
            var flags = SectionsOf(map, r, 2).Select(x => map.mapDrawer.SectionAt(x).dirtyFlags).ToList();
            Flush(map);
            bool rimAfter = Rim(), coverAfter = CoversN();
            int[] after = Read();
            bool linkedGraphic = variant.graphicData.Graphic is Graphic_Linked;
            c.Event("rim-rock-turns-variant", new { rim = rimTerrain.defName, r = r.ToString(), n = n.ToString(), g = g.ToString(), variant = variant.defName,
                linkedGraphic, rimBefore, rimAfter, coverOnN = new[] { coverBefore, coverAfter }, fadeOnN = new[] { before[0], after[0] },
                capSnowOnR = new[] { before[1], after[1] }, flags });
            bool common = !linkedGraphic && rimBefore && coverBefore && !coverAfter && before[0] > 0 && after[0] == 0 && before[1] > 0
                && flags.All(f => (f & shade) != 0);
            // A soil rim stops being drawn and loses its cap snow; a mass rim is still drawn (its variant sprite) and keeps it.
            bool ok = common && (mass ? rimAfter && after[1] > 0 : !rimAfter && after[1] == 0);
            Check(c, mass ? "a ground edit that turns a mass rim's rock to a variant rock removes its fade and cap cover across the section boundary, and keeps the rim's own cover"
                : "a ground edit that turns a soil rim's rock to a variant rock removes its fade across the section boundary and its cap snow", ok,
                new { rimBefore, rimAfter, coverOnN = new[] { coverBefore, coverAfter }, fadeOnN = new[] { before[0], after[0] }, capSnowOnR = new[] { before[1], after[1] }, flags });
        }
        finally
        {
            cachedGraphic.SetValue(variant.graphicData, oldGraphic);
            foreach (var s in snow)
                map.snowGrid.SetDepth(s.at, s.depth);
            foreach (var r2 in removed)
                GenSpawn.Spawn(r2.def, r2.at, map);
            foreach (var t in Enumerable.Reverse(terrain))
                tg.SetTerrain(t.at, t.def);
            map.roofCollapseBuffer.Clear();
            Flush(map);
        }
    }

    /// <summary>Triangles of <paramref name="pick"/>'s materials in the +2 view's below layer whose centroid falls in
    /// <paramref name="source"/> (the +1 cell, where projected geometry sits) or <paramref name="view"/>.</summary>
    static int ViewTris(Map map, IntVec3 view, IntVec3 source, Func<Material, bool> pick)
    {
        int n = 0;
        foreach (LayerSubMesh q in Subs(map, view, typeof(SectionLayer_ABBelowV2), false))
        {
            if (!q.finalized || q.material == null || !pick(q.material))
                continue;
            for (int i = 0; i + 2 < q.tris.Count; i += 3)
            {
                Vector3 m = (q.verts[q.tris[i]] + q.verts[q.tris[i + 1]] + q.verts[q.tris[i + 2]]) / 3f;
                bool In(IntVec3 x) => m.x > x.x && m.x < x.x + 1 && m.z > x.z && m.z < x.z + 1;
                if (In(source) || In(view))
                    n++;
            }
        }
        return n;
    }

    /// <summary>The highest vertex alpha at <paramref name="cell"/>'s north east corner, among triangles of
    /// <paramref name="pick"/>'s materials that lie in the cell (or in it shifted <paramref name="dz"/> north); -1 when
    /// no such triangle has a vertex there.</summary>
    static int CornerAlpha(IEnumerable<LayerSubMesh> subs, IntVec3 cell, bool east, float dz, Func<Material, bool> pick)
    {
        int best = -1;
        foreach (LayerSubMesh q in subs)
        {
            if (!q.finalized || q.material == null || !pick(q.material) || q.colors.Count < q.verts.Count)
                continue;
            for (int i = 0; i + 2 < q.tris.Count; i += 3)
            {
                Vector3 m = (q.verts[q.tris[i]] + q.verts[q.tris[i + 1]] + q.verts[q.tris[i + 2]]) / 3f;
                float shift = m.z > cell.z + dz - 1 ? dz : 0f;
                if (!(m.x > cell.x && m.x < cell.x + 1 && m.z - shift > cell.z && m.z - shift < cell.z + 1))
                    continue;
                for (int k = 0; k < 3; k++)
                {
                    Vector3 v = q.verts[q.tris[i + k]];
                    if (Mathf.Abs(v.x - (east ? cell.x + 1 : cell.x)) < 0.01f && Mathf.Abs(v.z - shift - (cell.z + 1)) < 0.01f)
                        best = Mathf.Max(best, q.colors[q.tris[i + k]].a);
                }
            }
        }
        return best;
    }

    /// <summary>Lays a closed mountain top patch (radius 3) on floor +1 around <paramref name="one"/>, unfogged, over
    /// a ground cleared of rock within 2 of its column, so the cap's rock there is the map's fallback. Returns the
    /// changes to undo with <see cref="UndoPatch"/>.</summary>
    static (List<(IntVec3 at, TerrainDef def)> terrain, List<(IntVec3 at, ThingDef def)> rocks) PatchOne(Map map, ABBandMap bands, TerrainGrid tg, IntVec3 one)
    {
        int slot = bands.Slot;
        IntVec3 g = new IntVec3(one.x, 0, one.z - slot);
        var terrain = new List<(IntVec3 at, TerrainDef def)>();
        foreach (IntVec3 x in CellRect.CenteredOn(one, 3).ClipInsideMap(map))
        {
            terrain.Add((x, tg.TerrainAt(x)));
            tg.SetTerrain(x, ABDefOf.AB_MountainTop);
            map.fogGrid.Unfog(x);
        }
        foreach (IntVec3 x in CellRect.CenteredOn(g, 3).ClipInsideMap(map))
            terrain.Add((x, tg.TerrainAt(x)));
        var removed = new List<(IntVec3 at, ThingDef def)>();
        foreach (IntVec3 col in CellRect.CenteredOn(g, 3).ClipInsideMap(map))
            for (IntVec3 x = col; x.z >= 0; x = new IntVec3(x.x, 0, x.z - slot))
            {
                Building rock = x.InBounds(map) ? x.GetEdifice(map) : null;
                if (rock != null && rock.def.building != null && rock.def.building.isNaturalRock)
                {
                    removed.Add((x, rock.def));
                    rock.DeSpawn();
                }
            }
        foreach (IntVec3 x in CellRect.CenteredOn(g, 3).ClipInsideMap(map))
            if (tg.TerrainAt(x).defName.EndsWith("_RoughHewn"))
                tg.SetTerrain(x, TerrainDefOf.Soil);
        map.roofCollapseBuffer.Clear();
        return (terrain, removed);
    }

    static void UndoPatch(Map map, TerrainGrid tg, (List<(IntVec3 at, TerrainDef def)> terrain, List<(IntVec3 at, ThingDef def)> rocks) undo)
    {
        foreach (var r in undo.rocks)
            GenSpawn.Spawn(r.def, r.at, map);
        foreach (var t in Enumerable.Reverse(undo.terrain))
            tg.SetTerrain(t.at, t.def);
        map.roofCollapseBuffer.Clear();
        Flush(map);
    }

    /// <summary>
    /// Biotech. On a closed +1 mountain top patch, a polluted interior cell beside a clean one: the clean cell gets
    /// the polluted flat rock fading in on +1 (the cap's field) and, seen from +2, the same fade once (as many
    /// triangles as on +1); the polluted cell gets none. Restores everything after.
    /// </summary>
    static void PollutionFadeFromAbove(Context c, Map map, ABBandMap bands, TerrainGrid tg)
    {
        IntVec3 g = Block(2).CenterCell, one = Up(map, g), two = Up(map, g, 2);
        IntVec3 dirty = one, clean = one + IntVec3.East;
        var undo = PatchOne(map, bands, tg, one);
        var pollution = new List<(IntVec3 at, bool was)>();
        var snow = new List<(IntVec3 at, float depth)>();
        try
        {
            foreach (IntVec3 x in CellRect.CenteredOn(one, 3))
            {
                pollution.Add((x, x.IsPolluted(map)));
                map.pollutionGrid.SetPolluted(x, x == dirty);
                snow.Add((x, map.snowGrid.GetDepth(x)));
                map.snowGrid.SetDepth(x, 0f);
            }
            Flush(map);
            Func<Material, bool> fade = m => m.name.StartsWith("AB_FlatRockPollutedFade_");
            var capType = typeof(SectionLayer_ABMountainCap);
            int onOne = TrisIn(map, capType, clean, fade), onOneDirty = TrisIn(map, capType, dirty, fade);
            int fromTwo = ViewTris(map, two + IntVec3.East, clean, fade);
            int fromTwoDirty = ViewTris(map, two, dirty, fade);
            var mats = BelowMatsIn(map, two + IntVec3.East, clean);
            c.Event("pollution-fade-from-above", new { clean = clean.ToString(), onOne, onOneDirty, fromTwo, fromTwoDirty, mats });
            Check(c, "from two floors up, a clean interior mass cell beside a polluted one shows the pollution fade once, as on +1",
                onOne > 0 && fromTwo == onOne && onOneDirty == 0 && fromTwoDirty == 0, new { onOne, fromTwo, onOneDirty, fromTwoDirty, mats });
            var bad = BadSubMeshes(new[] { one, clean }.SelectMany(x => Subs(map, x, typeof(SectionLayer_ABMountainCap), false))
                .Concat(new[] { two, two + IntVec3.East }.SelectMany(x => Subs(map, x, typeof(SectionLayer_ABBelowV2), false))).Distinct());
            Check(c, "the polluted cap on +1 and its view from +2 have no submesh with vertices but no triangles", bad.Count == 0, new { bad });
        }
        finally
        {
            foreach (var p in pollution)
                map.pollutionGrid.SetPolluted(p.at, p.was);
            foreach (var sn in snow)
                map.snowGrid.SetDepth(sn.at, sn.depth);
            UndoPatch(map, tg, undo);
        }
    }

    /// <summary>Seen from +2: a +1 rim tile on the south edge row of the +2 view's section, whose only polluted
    /// neighbour is the one to its south west, in the section below. That fade is clipped away, so the view's rim
    /// pollution must add nothing for it (vertices with no triangles fail to cook) to the view's counts with no
    /// pollution. The control pollutes the tile itself. Uses plain open air on +1 and +2, writes pollution silently
    /// (no pollution effect next tick), and restores everything after.</summary>
    static void ClippedFadeFromAbove(Context c, Map map, ABBandMap bands, TerrainGrid tg)
    {
        int slot = bands.Slot, one = bands.surfaceBand + 1;
        bool sand = ModsConfig.OdysseyActive;
        bool Free(IntVec3 x, int band) => x.InBounds(map) && bands.BandOf(x) == band && !bands.InGutter(x) && x.GetThingList(map).Count == 0
            && tg.TerrainAt(x) == ABDefOf.AB_OpenAir && tg.UnderTerrainAt(x) == null && tg.FoundationAt(x) == null
            && tg.TempTerrainAt(x) == null && tg.ColorAt(x) == null;
        IntVec3 at = IntVec3.Invalid;
        foreach (IntVec3 t in bands.RectOfBand(one + 1).Cells)
            if (t.z % Section.Size == 0 && t.x % Section.Size == 8 && CellRect.CenteredOn(t, 2).Cells.All(x => Free(x, one + 1))
                && CellRect.CenteredOn(t - new IntVec3(0, 0, slot), 2).Cells.All(x => Free(x, one)))
            {
                at = t - new IntVec3(0, 0, slot);
                break;
            }
        if (!at.IsValid)
        {
            Check(c, "a +1 cell under the south edge row of a +2 section, with open air 2 cells around it on both floors, exists for the clipped fade from above", false);
            return;
        }
        IntVec3 target = at + new IntVec3(0, 0, slot), sw = at + new IntVec3(-1, 0, -1);
        var cells = CellRect.CenteredOn(at, 2).Cells.Concat(CellRect.CenteredOn(target, 2).Cells).ToList();
        var was = cells.Select(x => (at: x, fog: map.fogGrid.IsFogged(x), pol: x.IsPolluted(map), snow: map.snowGrid.GetDepth(x),
            sand: sand ? map.sandGrid.GetDepth(x) : 0f)).ToList();
        SectionLayer view = map.mapDrawer.SectionAt(target).GetLayer(typeof(SectionLayer_ABBelowV2));
        List<LayerSubMesh> Rim() => view.subMeshes.Where(q => q.material != null && q.material.name.StartsWith("AB_FlatRockRimPolluted_")).ToList();
        try
        {
            foreach (var w in was)
            {
                map.fogGrid.Unfog(w.at);
                map.pollutionGrid.SetPolluted(w.at, false, silent: true);
                map.snowGrid.SetDepth(w.at, 0f);
                if (sand)
                    map.sandGrid.SetDepth(w.at, 0f);
            }
            tg.SetTerrain(at, ABDefOf.AB_MountainTop);
            tg.SetTerrain(sw, ABDefOf.AB_MountainTop);
            // Counts over the whole view section, so compare with the same section before any of this pollution.
            (int verts, int colors, int tris) Count()
            {
                Flush(map);
                view.Regenerate();
                var rim = Rim();
                return (rim.Sum(q => q.verts.Count), rim.Sum(q => q.colors.Count), rim.Sum(q => q.tris.Count));
            }
            var clean = Count();
            map.pollutionGrid.SetPolluted(at, true, silent: true);
            var control = Count();
            map.pollutionGrid.SetPolluted(at, false, silent: true);
            map.pollutionGrid.SetPolluted(sw, true, silent: true);
            bool swPolluted = sw.IsPolluted(map) && !at.IsPolluted(map);
            var clipped = Count();
            var bad = BadSubMeshes(view.subMeshes);
            var detail = new { clean = clean.ToString(), control = control.ToString(), clipped = clipped.ToString(), swPolluted, bad };
            c.Event("clipped-fade-from-above", new { at = at.ToString(), target = target.ToString(), detail });
            Check(c, "from +2, a rim tile on the view's south edge whose only polluted neighbour's fade is clipped away adds no rim pollution, and no view submesh has vertices without triangles",
                control.tris > clean.tris && swPolluted && clipped == clean && bad.Count == 0, detail);
        }
        finally
        {
            tg.SetTerrain(at, ABDefOf.AB_OpenAir);
            tg.SetTerrain(sw, ABDefOf.AB_OpenAir);
            foreach (var w in was)
            {
                map.pollutionGrid.SetPolluted(w.at, w.pol, silent: true);
                map.snowGrid.SetDepth(w.at, w.snow);
                if (sand)
                    map.sandGrid.SetDepth(w.at, w.sand);
                if (w.fog)
                    map.fogGrid.Refog(CellRect.SingleCell(w.at));
            }
            Flush(map);
        }
    }

    /// <summary>
    /// On a closed +1 mountain top patch, an interior cell X with soil to its north and open air to its north east (a
    /// diagonal drop): the cap's soil fade goes onto X, but not at X's north east corner, beside the drop. On +1 and
    /// seen from +2 alike, with as many triangles. Restores everything after.
    /// </summary>
    static void MeadowCornerFromAbove(Context c, Map map, ABBandMap bands, TerrainGrid tg)
    {
        IntVec3 g = Block(2).CenterCell, x = Up(map, g), two = Up(map, g, 2);
        var undo = PatchOne(map, bands, tg, x);
        try
        {
            tg.SetTerrain(x + IntVec3.North, TerrainDefOf.Soil);
            tg.SetTerrain(x + IntVec3.North + IntVec3.East, ABDefOf.AB_OpenAir);
            Flush(map);
            Texture soil = tg.GetMaterial(TerrainDefOf.Soil, false, null)?.mainTexture;
            Func<Material, bool> meadow = m => soil != null && m.mainTexture == soil;
            int slot = bands.Slot;
            var capSubs = Subs(map, x, typeof(SectionLayer_ABMountainCap), false).ToList();
            // The cap's own meadow fade, by its queue: from above, the view's terrain edge pass also fades the soil onto
            // the cell, on the level's terrain queue. A column that shows more than one level moves the cap's meadow
            // fades into the level's band, at 21-30 above its base.
            var capQueues = new HashSet<int>(capSubs.Where(q => q.finalized && q.material != null && meadow(q.material)).Select(q => q.material.renderQueue));
            Func<Material, bool> soilFade = meadow;
            meadow = m => soilFade(m) && capQueues.Contains(m.renderQueue);
            Func<Material, bool> viewMeadow = m => soilFade(m) && (capQueues.Contains(m.renderQueue)
                || m.renderQueue >= 2000 && m.renderQueue < 2256 && (m.renderQueue - 2000) % 32 >= 21 && (m.renderQueue - 2000) % 32 <= 30);
            var viewSubs = Subs(map, two, typeof(SectionLayer_ABBelowV2), false).ToList();
            int oneNE = CornerAlpha(capSubs, x, true, 0, meadow), oneNW = CornerAlpha(capSubs, x, false, 0, meadow);
            int twoNE = CornerAlpha(viewSubs, x, true, slot, viewMeadow), twoNW = CornerAlpha(viewSubs, x, false, slot, viewMeadow);
            int fromTwo = ViewTris(map, two, x, viewMeadow), onOne = TrisIn(map, typeof(SectionLayer_ABMountainCap), x, meadow);
            var viewMats = viewSubs.Where(q => q.finalized && q.material != null && soilFade(q.material)).Select(q => q.material.name + "/" + q.material.renderQueue
                + "/" + ViewTris(map, two, x, m => m == q.material)).ToList();
            c.Event("meadow-corner-from-above", new { x = x.ToString(), oneNE, oneNW, twoNE, twoNW, onOne, fromTwo, viewMats });
            Check(c, "the meadow fade on an interior mass cell clears the corner beside a diagonal drop, on +1 and from two floors up",
                oneNW > 0 && twoNW > 0 && oneNE == 0 && twoNE == 0 && fromTwo == onOne, new { oneNE, oneNW, twoNE, twoNW, fromTwo });
        }
        finally
        {
            UndoPatch(map, tg, undo);
        }
    }

    /// <summary>A variant rock's graphic for the tests: a Graphic_Random with drawable subgraphics (a stone chunk's),
    /// as Better Mountains gives rock. Core has no natural rock drawn that way.</summary>
    static Graphic VariantGraphic() => DefDatabase<ThingDef>.GetNamed("ChunkGranite").graphicData.Graphic;

    /// <summary>The textures of <see cref="VariantGraphic"/>'s subgraphics.</summary>
    static HashSet<Texture> VariantTextures() => new HashSet<Texture>(((Graphic[])AccessTools.Field(typeof(Graphic_Random), "subGraphics")
        .GetValue(VariantGraphic())).Select(g => g.MatSingle.mainTexture));

    /// <summary>
    /// From +2, a mountain top cell of floor +1 whose rock is a variant rock (a rock not on the map, its graphic
    /// swapped for <see cref="VariantGraphic"/>, under a mined floor of it in the column) draws only the field when it
    /// is interior, as the cap does on +1: mass on three sides and laid floor on the fourth. Opening the north side
    /// makes it an edge, and its variant sprite must come back. Restores everything after.
    /// </summary>
    static void VariantInteriorFromAbove(Context c, Map map, ABBandMap bands, TerrainGrid tg)
    {
        int slot = bands.Slot;
        IntVec3 g = Block(2).CenterCell, one = Up(map, g), two = Up(map, g, 2);
        var allRocks = (List<ThingDef>)AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABBandRocks"), "AllRocksOnMap").Invoke(null, new object[] { map });
        ThingDef variant = new[] { "Sandstone", "Marble", "Limestone", "Slate" }.Select(x => DefDatabase<ThingDef>.GetNamedSilentFail(x))
            .FirstOrDefault(d => d != null && !allRocks.Contains(d) && d.building?.leaveTerrain != null);
        if (variant == null)
        {
            Check(c, "a rock not on this map exists for the variant interior test", false);
            return;
        }
        FieldInfo cachedGraphic = AccessTools.Field(typeof(GraphicData), "cachedGraphic");
        object oldGraphic = cachedGraphic.GetValue(variant.graphicData);
        var textures = VariantTextures();
        var terrain = new List<(IntVec3 at, TerrainDef def)>();
        foreach (IntVec3 x in CellRect.CenteredOn(one, 2))
            terrain.Add((x, tg.TerrainAt(x)));
        foreach (IntVec3 x in CellRect.CenteredOn(g, 2).ClipInsideMap(map))
            terrain.Add((x, tg.TerrainAt(x)));
        var removed = new List<(IntVec3 at, ThingDef def)>();
        foreach (IntVec3 col in CellRect.CenteredOn(g, 2).ClipInsideMap(map))
            for (IntVec3 x = col; x.z >= 0; x = new IntVec3(x.x, 0, x.z - slot))
            {
                Building rock = x.InBounds(map) ? x.GetEdifice(map) : null;
                if (rock != null && rock.def.building != null && rock.def.building.isNaturalRock)
                {
                    removed.Add((x, rock.def));
                    rock.DeSpawn();
                }
            }
        map.roofCollapseBuffer.Clear();
        try
        {
            foreach (IntVec3 x in CellRect.CenteredOn(g, 2).ClipInsideMap(map))
                if (tg.TerrainAt(x).defName.EndsWith("_RoughHewn"))
                    tg.SetTerrain(x, TerrainDefOf.Soil);
            tg.SetTerrain(g, variant.building.leaveTerrain);
            foreach (IntVec3 x in CellRect.CenteredOn(one, 2))
            {
                tg.SetTerrain(x, ABDefOf.AB_MountainTop);
                map.fogGrid.Unfog(x);
            }
            tg.SetTerrain(one + IntVec3.South, TerrainDefOf.WoodPlankFloor);
            cachedGraphic.SetValue(variant.graphicData, VariantGraphic());
            var capRock = (ThingDef)AccessTools.Method(typeof(SectionLayer_ABMountainCap), "CapRockAt").Invoke(null, new object[] { map, one, slot });
            bool Sprite() => Subs(map, two, typeof(SectionLayer_ABBelowV2), true).Any(q => q.material != null && textures.Contains(q.material.mainTexture)
                && Enumerable.Range(0, q.tris.Count / 3).Any(i =>
                {
                    Vector3 m = (q.verts[q.tris[3 * i]] + q.verts[q.tris[3 * i + 1]] + q.verts[q.tris[3 * i + 2]]) / 3f;
                    bool In(IntVec3 x) => m.x > x.x && m.x < x.x + 1 && m.z > x.z && m.z < x.z + 1;
                    return In(one) || In(two);
                }));
            var matsInterior = BelowMatsIn(map, two, one);
            bool interior = Sprite();
            tg.SetTerrain(one + IntVec3.North, ABDefOf.AB_OpenAir);
            bool edge = Sprite();
            c.Event("variant-interior-from-above", new { cell = one.ToString(), variant = variant.defName, capRock = capRock?.defName,
                linked = variant.graphicData.Graphic is Graphic_Linked, textures = textures.Count, matsInterior, interior, edge });
            Check(c, "from two floors up, an interior mass cell of a variant rock draws no sprite, and an edge one does", capRock == variant
                && textures.Count > 0 && !interior && edge, new { capRock = capRock?.defName, matsInterior, interior, edge });
        }
        finally
        {
            cachedGraphic.SetValue(variant.graphicData, oldGraphic);
            foreach (var r in removed)
                GenSpawn.Spawn(r.def, r.at, map);
            foreach (var t in Enumerable.Reverse(terrain))
                tg.SetTerrain(t.at, t.def);
            map.roofCollapseBuffer.Clear();
            Flush(map);
        }
    }

    /// <summary>Submeshes with vertices but no triangles (they fail to cook), colours not matching vertices, or a
    /// triangle index past the vertices.</summary>
    internal static List<string> BadSubMeshes(IEnumerable<LayerSubMesh> subs) => subs
        .Where(q => q.verts.Count > 0 && q.tris.Count == 0 || q.colors.Count != 0 && q.colors.Count != q.verts.Count || q.tris.Any(i => i >= q.verts.Count))
        .Select(q => (q.material?.name ?? "null") + " v" + q.verts.Count + " t" + q.tris.Count + " c" + q.colors.Count).ToList();

    /// <summary>Regenerates every dirty section through vanilla's own update.</summary>
    internal static void Flush(Map map)
    {
        foreach (Section s in ((Section[,])AccessTools.Field(typeof(MapDrawer), "sections").GetValue(map.mapDrawer)))
            s.TryUpdate(CellRect.WholeMap(map));
    }

    /// <summary>A section corner (bx, bz) on floor +1 with open air from 4 cells before it to 6 cells past it on both
    /// axes, or Invalid.</summary>
    static IntVec3 OpenCorner(Map map, ABBandMap bands, TerrainGrid tg)
    {
        TerrainDef air = ABDefOf.AB_OpenAir;
        CellRect band = bands.RectOfBand(bands.surfaceBand + 1);
        for (int bx = Section.Size; bx + 6 < map.Size.x; bx += Section.Size)
            for (int bz = (band.minZ / Section.Size + 1) * Section.Size; bz + 6 <= band.maxZ; bz += Section.Size)
                if (bz - 4 >= band.minZ && CellRect.FromLimits(bx - 4, bz - 4, bx + 6, bz + 6).Cells.All(x => tg.TerrainAt(x) == air))
                    return new IntVec3(bx, 0, bz);
        return IntVec3.Invalid;
    }

    /// <summary>A floor laid 0-2 cells inside a section shades the neighbouring section's cell across the edge, and
    /// removing it clears that shade again. Vanilla only dirties the sections of the changed cell and its 8 neighbours,
    /// so the 1 and 2 cell cases need the depth shade's own dirty reach. Runs through vanilla's dirty-section update.</summary>
    static void SectionEdges(Context c, Map map, ABBandMap bands, TerrainGrid tg)
    {
        TerrainDef air = ABDefOf.AB_OpenAir;
        void Flush() => FloorAboveScenario.Flush(map);
        IntVec3 corner = OpenCorner(map, bands, tg);
        Check(c, "an open-air patch around a section corner exists on floor +1", corner.IsValid);
        if (!corner.IsValid)
            return;
        SetDim(0f);
        Flush();
        var cases = new List<object>();
        bool ok = true;
        foreach (bool alongX in new[] { true, false })
            foreach (int d in new[] { 0, 1, 2 })
            {
                // The floor cell d cells inside the section; the neighbour section's cell across the edge; the
                // vertex on that cell's edge, d cells from the floor.
                IntVec3 floorAt = alongX ? new IntVec3(corner.x + d, 0, corner.z + 3) : new IntVec3(corner.x + 3, 0, corner.z + d);
                IntVec3 across = alongX ? new IntVec3(corner.x - 1, 0, corner.z + 3) : new IntVec3(corner.x + 3, 0, corner.z - 1);
                float px = alongX ? corner.x : corner.x + 3.5f, pz = alongX ? corner.z + 3.5f : corner.z;
                int before = ShadeAt(map, across, px, pz, false);
                tg.SetTerrain(floorAt, TerrainDefOf.WoodPlankFloor);
                Flush();
                int laid = ShadeAt(map, across, px, pz, false);
                tg.SetTerrain(floorAt, air);
                Flush();
                int removed = ShadeAt(map, across, px, pz, false);
                bool caseOk = before == 255 && laid < 255 && removed == 255;
                ok &= caseOk;
                cases.Add(new { edge = alongX ? "west" : "south", d, floorAt = floorAt.ToString(), across = across.ToString(), before, laid, removed, caseOk });
            }
        c.Event("section-edge-shade", new { corner = corner.ToString(), cases });
        Check(c, "a floor laid near a section edge reshades the neighbouring section, and removing it clears the shade", ok, cases);
        RockAcrossSectionEdge(c, map, tg, corner);
        MaskAcrossSectionEdge(c, map, bands, tg, corner);
        CoverAcrossSectionEdge(c, map, bands, tg, corner);
        MaskOnEverySolid(c, map, bands, tg);
        NoShadowsOnGround(c, map, bands, tg);
        ShadowsDrawnFromOffScreen(c, map, corner);
        ShadowOfRemovedOffScreenCaster(c, map, bands);
        DimOnOtherMap(c, map, bands, corner);
        FlatRockSwapBack(c);
        CapFieldWithoutRootFill(c, map, bands);
        RootFillToggleRebuildsReaders(c, map, bands);
        ThinRooftopLabel(c);
        if (bands.bandCount - 1 - bands.surfaceBand >= 2)
            NoMirrorOfReachFlags(c, map, bands, tg, corner);
        if (bands.bandCount - 1 - bands.surfaceBand >= 2)
            CapRockEdits(c, map, bands, tg, corner);
        FallbackRockOwnMap(c, map);
        RimRockTurnsVariant(c, map, bands, tg, corner, TerrainDefOf.Soil);
        RimRockTurnsVariant(c, map, bands, tg, corner, ABDefOf.AB_MountainTop);
        RimShadeInSolidSection(c, map, bands, tg, corner);
        CapAcrossSectionEdge(c, map, tg, corner);
        GroundBelowAcrossEdge(c, map, bands, tg, corner);
        if (bands.bandCount - 1 - bands.surfaceBand >= 2)
            ViewThroughMass(c, map, bands, tg, corner);
        ReachKeysWithSwitchOff(c, map, bands, tg, corner);
        ReachKeyForgottenBeforeKeys(c, map, bands, tg, corner);
        DerivedLayerUnderFloor(c, map, bands, tg, corner);
        SkirtAcrossEdge(c, map, bands, tg, corner);
        if (bands.bandCount - 1 - bands.surfaceBand >= 3)
            CapRockThroughMass(c, map, bands, tg, corner);
    }

    /// <summary>A natural rock on a built rooftop 0-2 cells inside a section shades a wall top across the edge in the
    /// neighbouring section, and removing it clears that shade on the next update. The rooftop alone casts nothing onto
    /// the wall top; the rock does (CastsOntoWallTop reads its edifice), so only a Buildings dirty carries the change,
    /// and at 1 and 2 cells only the depth shade's dirty reach gets it across. The spawn must shade the neighbour; if
    /// it doesn't, the case fails, and the neighbour is regenerated by hand so removal is still tested from a shade.
    /// Steel is mined (DestroyMined), granite vanishes. A rock on mountain top, which casts either way, must send no
    /// reach flag. Restores everything after.</summary>
    static void RockAcrossSectionEdge(Context c, Map map, TerrainGrid tg, IntVec3 corner)
    {
        TerrainDef air = ABDefOf.AB_OpenAir;
        ulong reach = (ulong)ABDefOf.AB_DepthShade;
        SetDim(0f);
        var cases = new List<object>();
        bool ok = true;
        // Removes only what a case created: items and buildings that weren't on the map before it, anywhere (mined
        // drops can land outside the case's cells).
        HashSet<Thing> Snapshot() => new HashSet<Thing>(map.listerThings.AllThings);
        void ClearNew(HashSet<Thing> before)
        {
            foreach (Thing t in map.listerThings.AllThings.Where(t => !before.Contains(t)).ToList())
                if (!t.Destroyed && (t.def.category == ThingCategory.Item || t.def.category == ThingCategory.Building))
                    t.Destroy(DestroyMode.Vanish);
        }
        int ThingsNear(IntVec3 x) => CellRect.CenteredOn(x, 2).Cells.Where(y => y.InBounds(map)).Sum(y => y.GetThingList(map).Count);
        int alreadyThere = 0;
        foreach (bool alongX in new[] { true, false })
            foreach (int d in new[] { 0, 1, 2 })
                foreach (ThingDef rockDef in new[] { ThingDefOf.MineableSteel, ThingDefOf.Granite })
                {
                    IntVec3 at = alongX ? new IntVec3(corner.x + d, 0, corner.z + 3) : new IntVec3(corner.x + 3, 0, corner.z + d);
                    IntVec3 across = alongX ? new IntVec3(corner.x - 1, 0, corner.z + 3) : new IntVec3(corner.x + 3, 0, corner.z - 1);
                    float px = alongX ? corner.x : corner.x + 3.5f, pz = alongX ? corner.z + 3.5f : corner.z;
                    Section acrossSec = map.mapDrawer.SectionAt(across);
                    alreadyThere += ThingsNear(at);
                    var before = Snapshot();
                    try
                    {
                        tg.SetTerrain(across, ABDefOf.AB_WallTop);
                        tg.SetTerrain(at, ABDefOf.AB_RoofSurface);
                        Flush(map);
                        int baseline = ShadeAt(map, across, px, pz, false);
                        Thing rock = GenSpawn.Spawn(rockDef, at, map);
                        map.roofCollapseBuffer.Clear();
                        Flush(map);
                        int withRock = ShadeAt(map, across, px, pz, false);
                        // A build that doesn't reach across the edge leaves the neighbour unshaded. That fails the case,
                        // but the neighbour is shaded by hand so removal is still tested from the shaded state.
                        bool byHand = withRock == 255;
                        int shaded = byHand ? ShadeAt(map, across, px, pz, true) : withRock;
                        if (rock is Mineable mineable && rockDef == ThingDefOf.MineableSteel)
                            mineable.DestroyMined(null);
                        else
                        {
                            // Keep the rooftop: vanilla would lay the rock's rough terrain, which casts by itself.
                            if (rock is Building rb)
                                rb.canChangeTerrainOnDestroyed = false;
                            rock.Destroy(DestroyMode.Vanish);
                        }
                        string terrainAfter = tg.TerrainAt(at).defName;
                        bool sent = (acrossSec.dirtyFlags & reach) != 0;
                        Flush(map);
                        int removed = ShadeAt(map, across, px, pz, false);
                        int fresh = ShadeAt(map, across, px, pz, true);
                        // At 0 cells vanilla dirties the neighbour itself; at 1 and 2 only the depth shade's reach does.
                        bool caseOk = baseline == 255 && withRock < 255 && shaded < 255 && (d == 0 || sent) && removed == 255 && fresh == removed
                            && terrainAfter == ABDefOf.AB_RoofSurface.defName;
                        ok &= caseOk;
                        cases.Add(new { edge = alongX ? "west" : "south", d, rock = rockDef.defName, at = at.ToString(), across = across.ToString(),
                            baseline, withRock, byHand, shaded, sent, removed, fresh, terrainAfter, caseOk });
                    }
                    finally
                    {
                        ClearNew(before);
                        tg.SetTerrain(at, air);
                        tg.SetTerrain(across, air);
                        map.roofCollapseBuffer.Clear();
                        Flush(map);
                    }
                }
        c.Event("rock-across-section-edge", new { corner = corner.ToString(), alreadyThere, cases });
        Check(c, "a natural rock on a built rooftop near a section edge shades the wall top across it, and removing the rock clears that shade on the next update",
            ok, cases);

        // Cost guard: a rock on mountain top casts onto a wall top with or without its edifice, so the key doesn't change.
        IntVec3 m = new IntVec3(corner.x + 1, 0, corner.z + 3), mAcross = new IntVec3(corner.x - 1, 0, corner.z + 3);
        Section mSec = map.mapDrawer.SectionAt(mAcross);
        bool sentSpawn, sentRemove;
        int costAlreadyThere = ThingsNear(m);
        var costBefore = Snapshot();
        try
        {
            tg.SetTerrain(mAcross, ABDefOf.AB_WallTop);
            tg.SetTerrain(m, ABDefOf.AB_MountainTop);
            Flush(map);
            Thing rock = GenSpawn.Spawn(ThingDefOf.Granite, m, map);
            map.roofCollapseBuffer.Clear();
            sentSpawn = (mSec.dirtyFlags & reach) != 0;
            Flush(map);
            if (rock is Building rb)
                rb.canChangeTerrainOnDestroyed = false;
            rock.Destroy(DestroyMode.Vanish);
            sentRemove = (mSec.dirtyFlags & reach) != 0;
        }
        finally
        {
            ClearNew(costBefore);
            tg.SetTerrain(m, air);
            tg.SetTerrain(mAcross, air);
            Flush(map);
        }
        c.Event("rock-across-section-edge-cost", new { at = m.ToString(), alreadyThere = costAlreadyThere, sentSpawn, sentRemove });
        Check(c, "a rock placed and removed on mountain top 1 cell from a section edge sends no depth shade reach flag", !sentSpawn && !sentRemove,
            new { sentSpawn, sentRemove });
    }

    /// <summary>What a layer draws in a section, with its materials' identities (a painted or polluted material is a
    /// separate instance with the same name).</summary>
    static string DrawnIn(Map map, Type t, IntVec3 at)
    {
        SectionLayer layer = t != null ? map.mapDrawer.SectionAt(at).GetLayer(t) : null;
        return layer == null ? "-" : LayerDigest(layer, map.mapDrawer.SectionAt(at).CellRect) + "|" + string.Join(",", layer.subMeshes
            .Where(q => q != null && !q.disabled && q.verts.Count > 0 && q.material != null).Select(q => q.material.GetInstanceID()).OrderBy(i => i));
    }

    /// <summary>Runs <paramref name="change"/>, the update, and then a fresh regeneration of the layer's section;
    /// adds a step record and returns true when the update drew what the fresh regeneration draws and that differs
    /// from before.</summary>
    static bool FreshStep(Map map, List<object> steps, string name, Action change, Type layer, IntVec3 at)
    {
        string before = DrawnIn(map, layer, at);
        change();
        Flush(map);
        string updated = DrawnIn(map, layer, at);
        map.mapDrawer.SectionAt(at).GetLayer(layer)?.Regenerate();
        string fresh = DrawnIn(map, layer, at);
        steps.Add(new { name, layer = layer?.Name, at = at.ToString(), changed = fresh != before, matches = updated == fresh });
        return updated == fresh && fresh != before;
    }

    /// <summary>Upper=2 and more: a natural rock on mountain top on +1, beside plateau soil, with nothing see-through
    /// around it, and open air on +2 above. The view from +2 goes down through the +1 mass and prints the mined floor
    /// under it. A floor laid there and then painted must redraw that view. Restores everything after.</summary>
    static void ViewThroughMass(Context c, Map map, ABBandMap bands, TerrainGrid tg, IntVec3 corner)
    {
        int slot = bands.Slot;
        IntVec3 rockAt = new IntVec3(corner.x + 2, 0, corner.z + 3), ground = new IntVec3(rockAt.x, 0, rockAt.z - slot),
            view = new IntVec3(rockAt.x, 0, rockAt.z + slot);
        var terrain = new List<(IntVec3 at, TerrainDef def)>();
        void Set(IntVec3 x, TerrainDef def)
        {
            terrain.Add((x, tg.TerrainAt(x)));
            tg.SetTerrain(x, def);
            map.fogGrid.Unfog(x);
        }
        Building groundRock = ground.GetEdifice(map);
        ThingDef groundRockDef = groundRock?.def;
        Thing rock = null;
        var steps = new List<object>();
        bool ok = true;
        try
        {
            groundRock?.DeSpawn();
            foreach (IntVec3 x in CellRect.CenteredOn(rockAt, 1))
                Set(x, x == rockAt + IntVec3.East ? TerrainDefOf.Soil : ABDefOf.AB_MountainTop);
            foreach (IntVec3 x in CellRect.CenteredOn(view, 1))
                Set(x, ABDefOf.AB_OpenAir);
            Set(ground, ThingDefOf.Granite.building.leaveTerrain ?? TerrainDefOf.Soil);
            rock = GenSpawn.Spawn(ThingDefOf.Granite, rockAt, map, WipeMode.Vanish);
            map.roofCollapseBuffer.Clear();
            Flush(map);
            ColorDef paint = DefDatabase<ColorDef>.AllDefsListForReading.FirstOrDefault(d => d.colorType == ColorType.Structure)
                ?? DefDatabase<ColorDef>.AllDefsListForReading.FirstOrDefault();
            Type v = typeof(SectionLayer_ABBelowV2);
            ok &= FreshStep(map, steps, "floor laid under the +1 rock", () => tg.SetTerrain(ground, TerrainDefOf.WoodPlankFloor), v, view);
            ok &= FreshStep(map, steps, "floor painted under the +1 rock", () => tg.SetTerrainColor(ground, paint), v, view);
            c.Event("view-through-mass", new { rockAt = rockAt.ToString(), ground = ground.ToString(), view = view.ToString(), steps });
            Check(c, "a floor laid and painted under a +1 rock on mountain top redraws the +2 view down through the mass", ok, steps);
        }
        finally
        {
            tg.SetTerrainColor(ground, null);
            if (rock != null && rock.Spawned)
            {
                ((Building)rock).canChangeTerrainOnDestroyed = false;
                rock.Destroy(DestroyMode.Vanish);
            }
            for (int i = terrain.Count - 1; i >= 0; i--)
                tg.SetTerrain(terrain[i].at, terrain[i].def);
            if (groundRockDef != null && ground.GetEdifice(map) == null)
                GenSpawn.Spawn(groundRockDef, ground, map, WipeMode.Vanish);
            map.roofCollapseBuffer.Clear();
            Flush(map);
        }
    }

    /// <summary>Lower sun-shadow skirts across a section edge. On the ground, a 3x3 of casters straddles the edge: the
    /// face caster west of it, the caster behind it east of it. The solid cell over the face borrows its drop from a
    /// see-through cell beside it and draws the face's sun shadow, with a skirt where the face's neighbour is shorter.
    /// Removing the caster behind, in the next section, must give that shadow its skirt. Three setups: mountain top on
    /// +1 over rock (seen from +1); with two upper floors, a constructed rooftop on +1 over rock, open air two cells
    /// from the change, seen from +2; and laid floors on +1 over steel walls, with open air on +1 and +2, seen from
    /// +2.</summary>
    static void SkirtAcrossEdge(Context c, Map map, ABBandMap bands, TerrainGrid tg, IntVec3 corner)
    {
        SkirtCase(c, map, bands, tg, corner, "mountain top");
        if (bands.bandCount - 1 - bands.surfaceBand >= 2)
        {
            SkirtCase(c, map, bands, tg, corner, "rooftop");
            SkirtCase(c, map, bands, tg, corner, "laid floor");
        }
    }

    static void SkirtCase(Context c, Map map, ABBandMap bands, TerrainGrid tg, IntVec3 corner, string kind)
    {
        int slot = bands.Slot, bx = corner.x, z1 = corner.z + 3;
        IntVec3 face = new IntVec3(bx - 1, 0, z1 - slot), behind = new IntVec3(bx, 0, z1 - slot), over = new IntVec3(bx - 1, 0, z1);
        IntVec3 Up(IntVec3 x) => new IntVec3(x.x, 0, x.z + slot);
        var terrain = new List<(IntVec3 at, TerrainDef def)>();
        void Set(IntVec3 x, TerrainDef def)
        {
            terrain.Add((x, tg.TerrainAt(x)));
            tg.SetTerrain(x, def);
            map.fogGrid.Unfog(x);
        }
        CellRect groundRect = CellRect.FromLimits(bx - 3, z1 - slot - 2, bx + 2, z1 - slot + 2);
        var lifted = groundRect.Cells.Select(x => x.GetEdifice(map)).Where(b => b != null).Distinct()
            .Select(b => (at: b.Position, def: b.def, stuff: b.Stuff, rot: b.Rotation, thing: (Thing)b)).ToList();
        var roofs = groundRect.Cells.Select(x => (at: x, roof: map.roofGrid.RoofAt(x))).ToList();
        var spawned = new List<Thing>();
        var steps = new List<object>();
        bool ok = false;
        Type shadows = typeof(SectionLayer_ABBelowShadows);
        bool walls = kind == "laid floor";
        try
        {
            foreach (var l in lifted)
                l.thing.DeSpawn();
            foreach (IntVec3 x in groundRect)
                Set(x, TerrainDefOf.Soil);
            foreach (IntVec3 x in CellRect.FromLimits(bx - 1, z1 - slot - 1, bx + 1, z1 - slot + 1))
                spawned.Add(walls ? GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.Steel), x, map, WipeMode.Vanish)
                    : GenSpawn.Spawn(ThingDefOf.Granite, x, map, WipeMode.Vanish));
            if (kind == "mountain top")
            {
                foreach (IntVec3 x in CellRect.FromLimits(bx - 1, z1 - 2, bx + 2, z1 + 2))
                    Set(x, ABDefOf.AB_MountainTop);
                foreach (IntVec3 x in CellRect.FromLimits(bx - 3, z1 - 2, bx - 2, z1 + 2))
                    Set(x, ABDefOf.AB_OpenAir);
            }
            else
            {
                // Indoors from the face east; the +1 floor over it stays when the caster behind is removed.
                foreach (IntVec3 x in groundRect)
                {
                    bool indoors = x.x >= bx - 1;
                    map.roofGrid.SetRoof(x, indoors ? RoofDefOf.RoofConstructed : null);
                    Set(Up(x), indoors ? ABDefOf.AB_RoofSurface : ABDefOf.AB_OpenAir);
                    if (indoors && walls)
                        Set(Up(x), TerrainDefOf.WoodPlankFloor);
                    Set(Up(Up(x)), ABDefOf.AB_OpenAir);
                }
                over = Up(over);
            }
            map.roofCollapseBuffer.Clear();
            Flush(map);
            Thing behindThing = behind.GetEdifice(map);
            ok = behindThing != null && FreshStep(map, steps, "caster behind the face removed", () => behindThing.DeSpawn(), shadows, over);
            c.Event("skirt-across-edge", new { kind, face = face.ToString(), behind = behind.ToString(), over = over.ToString(),
                overTerrain = tg.TerrainAt(new IntVec3(over.x, 0, over.z - slot))?.defName, steps });
            Check(c, "removing the caster behind a face across a section edge redraws the face's lower sun shadow (" + kind
                + (kind == "mountain top" ? ", from +1)" : ", from +2)"), ok, steps);
        }
        finally
        {
            foreach (Thing t in spawned)
                if (t.Spawned)
                {
                    ((Building)t).canChangeTerrainOnDestroyed = false;
                    t.Destroy(DestroyMode.Vanish);
                }
            // Terrain before roofs: a roof removed under a laid floor would strip it and drop its leavings.
            for (int i = terrain.Count - 1; i >= 0; i--)
                tg.SetTerrain(terrain[i].at, terrain[i].def);
            foreach (var r in roofs)
                map.roofGrid.SetRoof(r.at, r.roof);
            foreach (var l in lifted)
                if (l.at.GetEdifice(map) == null)
                    GenSpawn.Spawn(ThingMaker.MakeThing(l.def, l.stuff), l.at, map, l.rot, WipeMode.Vanish);
            map.roofCollapseBuffer.Clear();
            Flush(map);
        }
    }

    /// <summary>Upper=3 and more. Mountain top on +1, soil on +2 with a sandstone rock (mass) two columns east of the
    /// ground rock, open air on +3. The +1 rim between them takes its rock from that ground rock. Mining it with
    /// vanilla's Mineable.DestroyMined turns the rim's rock to the fallback, so the rim fade drawn into the cell beside
    /// it changes. The +3 view over the +2 rock draws that cell through the mass, so it must match a fresh
    /// regeneration. Restores everything after.</summary>
    static void CapRockThroughMass(Context c, Map map, ABBandMap bands, TerrainGrid tg, IntVec3 corner)
    {
        int slot = bands.Slot;
        IntVec3 rise = new IntVec3(0, 0, slot);
        IntVec3 cap = new IntVec3(corner.x + 5, 0, corner.z + 3), cut = cap + IntVec3.West * 2, ground = cut - rise, rim = cap + IntVec3.West;
        IntVec3 view = cap + rise * 2;
        var terrain = new List<(IntVec3 at, TerrainDef def)>();
        void Set(IntVec3 x, TerrainDef def)
        {
            terrain.Add((x, tg.TerrainAt(x)));
            tg.SetTerrain(x, def);
            map.fogGrid.Unfog(x);
        }
        var area = CellRect.CenteredOn(cap, 6).Cells.SelectMany(w => new[] { w - rise, w, w + rise, w + rise * 2 }).Where(x => x.InBounds(map)).ToList();
        var lifted = area.Select(x => x.GetEdifice(map)).Where(b => b != null).Distinct()
            .Select(b => (at: b.Position, def: b.def, stuff: b.Stuff, rot: b.Rotation, thing: (Thing)b)).ToList();
        var roofs = new[] { cap, ground }.Select(x => (at: x, roof: map.roofGrid.RoofAt(x))).ToList();
        var spawned = new List<Thing>();
        Type layer = typeof(SectionLayer_ABBelowV2);
        Section sec = map.mapDrawer.SectionAt(view);
        string before = null, updated = null, fresh = null, rockBefore = null, rockAfter = null;
        ulong flags = 0;
        var capMethod = AccessTools.Method(typeof(SectionLayer_ABMountainCap), "CapRockAt");
        ThingDef RimRock() => (ThingDef)capMethod.Invoke(null, new object[] { map, rim, slot });
        // The view's triangles inside the +1 cell beside the rim, by material.
        string Drawn() => string.Join(",", sec.GetLayer(layer).subMeshes.Where(q => !q.disabled && q.material != null)
            .Select(q => new { q.material.name, n = Enumerable.Range(0, q.tris.Count / 3).Count(i =>
            {
                Vector3 m = (q.verts[q.tris[i * 3]] + q.verts[q.tris[i * 3 + 1]] + q.verts[q.tris[i * 3 + 2]]) / 3f;
                return m.x > cap.x && m.x < cap.x + 1 && m.z > cap.z && m.z < cap.z + 1;
            }) }).Where(a => a.n > 0).Select(a => a.name + "=" + a.n).OrderBy(a => a));
        try
        {
            foreach (var l in lifted)
                l.thing.DeSpawn();
            foreach (IntVec3 w in CellRect.CenteredOn(cap, 6))
            {
                Set(w - rise, w == cap ? ThingDefOf.Sandstone.building.leaveTerrain : TerrainDefOf.Soil);
                Set(w, ABDefOf.AB_MountainTop);
                Set(w + rise, TerrainDefOf.Soil);
                Set(w + rise * 2, ABDefOf.AB_OpenAir);
            }
            // A thin rock roof over the source makes the +2 cell carry mass without changing the +1 terrain.
            map.roofGrid.SetRoof(cap, RoofDefOf.RoofRockThin);
            foreach (IntVec3 x in new[] { cap, cap + IntVec3.East })
            {
                Set(x + rise, ABDefOf.AB_ThinRockRooftop);
                spawned.Add(GenSpawn.Spawn(ThingDefOf.Sandstone, x + rise, map, WipeMode.Vanish));
            }
            Set(rim + IntVec3.North, ABDefOf.AB_OpenAir);
            map.roofGrid.SetRoof(ground, RoofDefOf.RoofConstructed);
            Set(cut, ABDefOf.AB_RoofSurface);
            ThingDef fallback = RimRock();
            ThingDef editRock = fallback == ThingDefOf.Granite ? DefDatabase<ThingDef>.GetNamed("Marble") : ThingDefOf.Granite;
            var toMine = (Mineable)GenSpawn.Spawn(editRock, ground, map, WipeMode.Vanish);
            spawned.Add(toMine);
            map.roofCollapseBuffer.Clear();
            Flush(map);
            sec.GetLayer(layer).Regenerate();
            before = Drawn();
            rockBefore = RimRock()?.defName;
            toMine.DestroyMined(null);
            rockAfter = RimRock()?.defName;
            flags = sec.dirtyFlags;
            Flush(map);
            updated = Drawn();
            sec.GetLayer(layer).Regenerate();
            fresh = Drawn();
        }
        finally
        {
            foreach (Thing t in spawned)
                if (t.Spawned)
                {
                    ((Building)t).canChangeTerrainOnDestroyed = false;
                    t.Destroy(DestroyMode.Vanish);
                }
            foreach (Thing t in ground.GetThingList(map).Where(t => t.def.category == ThingCategory.Item).ToList())
                t.Destroy(DestroyMode.Vanish);
            for (int i = terrain.Count - 1; i >= 0; i--)
                tg.SetTerrain(terrain[i].at, terrain[i].def);
            foreach (var r in roofs)
                map.roofGrid.SetRoof(r.at, r.roof);
            foreach (var l in lifted)
                if (l.at.GetEdifice(map) == null)
                    GenSpawn.Spawn(ThingMaker.MakeThing(l.def, l.stuff), l.at, map, l.rot, WipeMode.Vanish);
            map.roofCollapseBuffer.Clear();
            Flush(map);
        }
        c.Event("cap-rock-through-mass", new { cap = cap.ToString(), ground = ground.ToString(), view = view.ToString(), rockBefore, rockAfter,
            flags, before, updated, fresh });
        Check(c, "mining a ground rock that turns a +1 rim's rock redraws the +3 view of it through +2 mass",
            rockBefore != rockAfter && before != fresh && updated == fresh, new { rockBefore, rockAfter, before, updated, fresh });
    }

    /// <summary>The depth shade's reach keys stay true while their dev switch is off: a floor laid with the switch off
    /// and removed with it on still clears its shade in the neighbouring section.</summary>
    static void ReachKeysWithSwitchOff(Context c, Map map, ABBandMap bands, TerrainGrid tg, IntVec3 corner)
    {
        FieldInfo sw = AccessTools.Field(ModType("Patch_MapDrawer_ABDepthShadeReach"), "OnlyOnReachChange");
        if (sw == null)
        {
            Check(c, "the build has the reach dev switch", false);
            return;
        }
        IntVec3 floorAt = new IntVec3(corner.x + 2, 0, corner.z + 3), across = new IntVec3(corner.x - 1, 0, corner.z + 3);
        float px = corner.x, pz = corner.z + 3.5f;
        TerrainDef was = tg.TerrainAt(floorAt);
        SetDim(0f);
        // The test only tells anything once the keys are built: a terrain dirty on the floor builds them.
        map.mapDrawer.MapMeshDirty(floorAt, (ulong)MapMeshFlagDefOf.Terrain);
        Flush(map);
        bool keysBuilt = AccessTools.Field(typeof(ABBandMap), "reachKeys")?.GetValue(bands) != null;
        int before = ShadeAt(map, across, px, pz, false), laid = -1, removed = -1;
        try
        {
            sw.SetValue(null, false);
            tg.SetTerrain(floorAt, TerrainDefOf.WoodPlankFloor);
            Flush(map);
            laid = ShadeAt(map, across, px, pz, false);
            sw.SetValue(null, true);
            tg.SetTerrain(floorAt, was);
            Flush(map);
            removed = ShadeAt(map, across, px, pz, false);
        }
        finally
        {
            sw.SetValue(null, true);
            tg.SetTerrain(floorAt, was);
            Flush(map);
        }
        c.Event("reach-switch-off", new { floorAt = floorAt.ToString(), across = across.ToString(), keysBuilt, before, laid, removed });
        Check(c, "the reach keys are built before the switch-off test", keysBuilt);
        Check(c, "a floor laid with the reach switch off and removed with it on clears its shade in the next section",
            before == 255 && laid < 255 && removed == 255, new { before, laid, removed });
    }

    /// <summary>The depth shade's reach key of a cell, or -1 when the build has none.</summary>
    static int ReachKeyOf(Map map, IntVec3 cell)
    {
        MethodInfo m = AccessTools.Method(ModType("Patch_MapDrawer_ABDepthShadeReach"), "ReachKey");
        return m == null ? -1 : (byte)m.Invoke(null, new object[] { map, cell });
    }

    /// <summary>An under-terrain write before the reach keys exist (as after a load) still sends the reach flags to
    /// the next section, at the write or on the cell's next dirty.</summary>
    static void ReachKeyForgottenBeforeKeys(Context c, Map map, ABBandMap bands, TerrainGrid tg, IntVec3 corner)
    {
        FieldInfo keysField = AccessTools.Field(typeof(ABBandMap), "reachKeys");
        if (keysField == null)
        {
            Check(c, "the build has reach keys", false);
            return;
        }
        IntVec3 cell = new IntVec3(corner.x + 2, 0, corner.z + 3), across = new IntVec3(corner.x - 1, 0, corner.z + 3);
        IntVec3 far = new IntVec3(corner.x + 2, 0, corner.z + 6);
        TerrainDef was = tg.TerrainAt(cell);
        ulong shade = (ulong)ABDefOf.AB_DepthShade;
        ulong flags = 0, atWrite = 0, heldFlags = 0;
        bool heldBuilt = false;
        int keyBefore = -1, keyAfter = -1;
        string under = null;
        try
        {
            tg.SetTerrain(cell, TerrainDefOf.WoodPlankFloor);
            Flush(map);
            keysField.SetValue(bands, null);
            keyBefore = ReachKeyOf(map, cell);
            tg.SetUnderTerrain(cell, ABDefOf.AB_WallTop);
            keyAfter = ReachKeyOf(map, cell);
            under = tg.UnderTerrainAt(cell)?.defName;
            atWrite = map.mapDrawer.SectionAt(across).dirtyFlags;
            // The next terrain dirty elsewhere on the floor builds the keys.
            map.mapDrawer.MapMeshDirty(far, (ulong)MapMeshFlagDefOf.Terrain);
            Flush(map);
            ColorDef paint = DefDatabase<ColorDef>.AllDefsListForReading.FirstOrDefault(d => d.colorType == ColorType.Structure)
                ?? DefDatabase<ColorDef>.AllDefsListForReading.FirstOrDefault();
            tg.SetTerrainColor(cell, paint);
            flags = map.mapDrawer.SectionAt(across).dirtyFlags;
            Flush(map);
            tg.SetTerrainColor(cell, null);
            Flush(map);

            // The held path: a cell forgotten while the keys are missing counts as changed on its next dirty.
            keysField.SetValue(bands, null);
            AccessTools.Method(ModType("Patch_MapDrawer_ABDepthShadeReach"), "ForgetReachKey")?.Invoke(null, new object[] { map, cell });
            map.mapDrawer.MapMeshDirty(far, (ulong)MapMeshFlagDefOf.Terrain);
            Flush(map);
            heldBuilt = keysField.GetValue(bands) != null;
            tg.SetTerrainColor(cell, paint);
            heldFlags = map.mapDrawer.SectionAt(across).dirtyFlags;
        }
        finally
        {
            tg.SetTerrainColor(cell, null);
            tg.SetTerrain(cell, was);
            Flush(map);
        }
        bool farUpper = bands.BandOf(far) > bands.surfaceBand && bands.BandOf(far) == bands.BandOf(cell);
        c.Event("reach-forgotten-before-keys", new { cell = cell.ToString(), across = across.ToString(), far = far.ToString(), farUpper,
            keyBefore, keyAfter, under, atWrite, flags });
        Check(c, "the cell that builds the reach keys is on the same upper floor, and the under-layer write changes the cell's reach key",
            farUpper && keyBefore > 0 && keyAfter > 0 && keyBefore != keyAfter, new { far = far.ToString(), keyBefore, keyAfter });
        Check(c, "an under-layer write before the reach keys exist sends the reach flags to the next section, at the write or on the cell's next dirty",
            ((atWrite | flags) & shade) != 0, new { under, atWrite, flags });
        c.Event("reach-forgotten-held", new { heldBuilt, heldFlags });
        Check(c, "a cell forgotten before the reach keys exist is held, and its next dirty sends the reach flags to the next section",
            heldBuilt && (heldFlags & shade) != 0, new { heldBuilt, heldFlags });
    }

    /// <summary>A floor laid over a thin rock roof held up by a steel wall, and across the section edge two cells
    /// west a wall top over an unroofed steel wall. A pawn removes the thin roof (vanilla's JobDriver_RemoveRoof
    /// effect): the sky sync swaps the layer under the floor to wall top (ABSkySync.WriteDerived), and the wall top
    /// across the edge loses the shade it took from the rooftop. The update must change that shade and match a fresh
    /// regeneration, and no cap-family layer, view or vanilla terrain in the sections around may be stale.</summary>
    static void DerivedLayerUnderFloor(Context c, Map map, ABBandMap bands, TerrainGrid tg, IntVec3 corner)
    {
        int slot = bands.Slot;
        IntVec3 top = new IntVec3(corner.x + 1, 0, corner.z + 3), below = new IntVec3(top.x, 0, top.z - slot);
        IntVec3 receiver = new IntVec3(corner.x - 1, 0, top.z), foot = new IntVec3(receiver.x, 0, receiver.z - slot);
        float px = corner.x, pz = top.z + 0.5f;
        var terrain = new List<(IntVec3 at, TerrainDef def)>();
        void Set(IntVec3 x, TerrainDef def)
        {
            terrain.Add((x, tg.TerrainAt(x)));
            tg.SetTerrain(x, def);
            map.fogGrid.Unfog(x);
        }
        var cells = new[] { below, foot };
        var lifted = cells.Select(x => x.GetEdifice(map)).Where(b => b != null).Distinct()
            .Select(b => (at: b.Position, def: b.def, stuff: b.Stuff, rot: b.Rotation, thing: (Thing)b)).ToList();
        var roofs = cells.Select(x => (at: x, roof: map.roofGrid.RoofAt(x))).ToList();
        var spawned = new List<Thing>();
        Pawn worker = null;
        bool ownWorker = false;
        string derivedBefore = null, derivedAfter = null, receiverTop = null;
        int shadeBefore = -1, shadeUpdated = -1, shadeFresh = -1;
        var stale = new List<string>();
        Type[] layers = { typeof(SectionLayer_ABMountainCap), typeof(SectionLayer_ABRockRootFill), typeof(SectionLayer_ABCapSnow),
            typeof(SectionLayer_ABDepthShade), typeof(SectionLayer_ABBelowShadows), typeof(SectionLayer_ABBelowV2), typeof(SectionLayer_Terrain) };
        SetDim(0f);
        try
        {
            foreach (var l in lifted)
                l.thing.DeSpawn();
            foreach (IntVec3 x in cells)
            {
                Set(x, TerrainDefOf.Soil);
                spawned.Add(GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.Steel), x, map, WipeMode.Vanish));
            }
            map.roofGrid.SetRoof(below, RoofDefOf.RoofRockThin);
            map.roofGrid.SetRoof(foot, null);
            map.roofCollapseBuffer.Clear();
            Flush(map);
            Set(top, tg.TerrainAt(top));
            tg.SetTerrain(top, TerrainDefOf.WoodPlankFloor);
            Set(receiver, tg.TerrainAt(receiver));
            Flush(map);
            // The worker is spawned before the shade is read, so nothing its spawn dirties counts.
            worker = map.mapPawns.FreeColonistsSpawned.FirstOrDefault();
            if (worker == null)
            {
                worker = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer,
                    forceGenerateNewPawn: true, canGeneratePawnRelations: false));
                GenSpawn.Spawn(worker, CellFinder.RandomClosewalkCellNear(below, map, 8), map);
                ownWorker = true;
            }
            Flush(map);
            derivedBefore = tg.UnderTerrainAt(top)?.defName;
            receiverTop = tg.TerrainAt(receiver)?.defName;
            shadeBefore = ShadeAt(map, receiver, px, pz, false);

            var driver = (JobDriver_RemoveRoof)JobMaker.MakeJob(JobDefOf.RemoveRoof, below).MakeDriver(worker);
            AccessTools.Method(typeof(JobDriver_RemoveRoof), "DoEffect").Invoke(driver, null);
            derivedAfter = tg.UnderTerrainAt(top)?.defName;
            Flush(map);
            shadeUpdated = ShadeAt(map, receiver, px, pz, false);
            // Every digest is taken before the first forced regeneration.
            var around = GenAdj.AdjacentCellsAndInside.Select(d => top + new IntVec3(d.x * Section.Size, 0, d.z * Section.Size))
                .Where(at => at.InBounds(map)).ToList();
            var updated = around.SelectMany(at => layers.Select(t => (at, t, drawn: DrawnIn(map, t, at)))).ToList();
            foreach (var u in updated)
            {
                map.mapDrawer.SectionAt(u.at).GetLayer(u.t)?.Regenerate();
                if (DrawnIn(map, u.t, u.at) != u.drawn)
                    stale.Add(u.t.Name + "@" + map.mapDrawer.SectionAt(u.at).CellRect);
            }
            shadeFresh = ShadeAt(map, receiver, px, pz, false);
        }
        finally
        {
            if (ownWorker && worker != null && worker.Spawned)
                worker.Destroy(DestroyMode.Vanish);
            for (int i = terrain.Count - 1; i >= 0; i--)
                tg.SetTerrain(terrain[i].at, terrain[i].def);
            foreach (Thing t in spawned)
                if (t.Spawned)
                    t.Destroy(DestroyMode.Vanish);
            foreach (var r in roofs)
                map.roofGrid.SetRoof(r.at, r.roof);
            foreach (var l in lifted)
                if (l.at.GetEdifice(map) == null)
                    GenSpawn.Spawn(ThingMaker.MakeThing(l.def, l.stuff), l.at, map, l.rot, WipeMode.Vanish);
            map.roofCollapseBuffer.Clear();
            Flush(map);
        }
        c.Event("derived-layer-under-floor", new { top = top.ToString(), receiver = receiver.ToString(), ownWorker, derivedBefore, derivedAfter,
            receiverTop, shadeBefore, shadeUpdated, shadeFresh, stale });
        Check(c, "removing a thin rock roof under a floor reshades the wall top across the section edge, and leaves no layer around stale",
            derivedBefore == "AB_ThinRockRooftop" && derivedAfter == "AB_WallTop" && receiverTop == "AB_WallTop"
            && shadeFresh != shadeBefore && shadeUpdated == shadeFresh && stale.Count == 0,
            new { derivedBefore, derivedAfter, receiverTop, shadeBefore, shadeUpdated, shadeFresh, stale });
    }

    /// <summary>A mountain-top ledge on floor +1 ends on the west side of a section edge, and the drop beside it is in
    /// the next section. Pollution, a floor and paint on the ground seen through that drop change the root fill under
    /// the ledge; with two upper floors the same ledge on +2 gets its rim shade from how far down the drop looks, so a
    /// floor laid on +1 under it changes that. After each change, what the update drew must match a fresh
    /// regeneration. Restores everything after.</summary>
    static void GroundBelowAcrossEdge(Context c, Map map, ABBandMap bands, TerrainGrid tg, IntVec3 corner)
    {
        TerrainDef air = ABDefOf.AB_OpenAir, top = ABDefOf.AB_MountainTop;
        int slot = bands.Slot, upper = bands.bandCount - 1 - bands.surfaceBand;
        int bx = corner.x, z0 = corner.z + 3;
        IntVec3 ledge = new IntVec3(bx - 1, 0, z0), drop = new IntVec3(bx, 0, z0), ground = new IntVec3(bx, 0, z0 - slot);
        IntVec3 underLedge = new IntVec3(bx - 1, 0, z0 - slot);
        IntVec3 Lift(IntVec3 x, int k) => new IntVec3(x.x, 0, x.z + k * slot);
        var terrain = new List<(IntVec3 at, TerrainDef def)>();
        void Set(IntVec3 x, TerrainDef def)
        {
            terrain.Add((x, tg.TerrainAt(x)));
            tg.SetTerrain(x, def);
            map.fogGrid.Unfog(x);
        }
        Type rootType = ModType("SectionLayer_ABRockRootFill"), shadeType = ModType("SectionLayer_ABDepthShade"), viewType = typeof(SectionLayer_ABBelowV2);
        string Drawn(Type t, IntVec3 at)
        {
            SectionLayer layer = map.mapDrawer.SectionAt(at).GetLayer(t);
            return layer == null ? "-" : LayerDigest(layer, map.mapDrawer.SectionAt(at).CellRect) + "|" + string.Join(",", layer.subMeshes
                .Where(q => q != null && !q.disabled && q.verts.Count > 0 && q.material != null).Select(q => q.material.GetInstanceID()).OrderBy(i => i));
        }
        // Natural rock on the ground around the drop and the ledge is lifted, so the ground shows and the cap's rock
        // there stays the fallback through every step.
        var rocks = CellRect.FromLimits(bx - 2, z0 - slot - 1, bx + 1, z0 - slot + 1).ClipInsideMap(map).Cells
            .Select(x => x.GetEdifice(map)).Where(b => b != null && b.def.building != null && b.def.building.isNaturalRock)
            .Select(b => (at: b.Position, def: b.def, thing: b)).ToList();
        // A natural terrain that fades over soil, for the ground under the ledge.
        TerrainDef fadesOverSoil = new[] { "Gravel", "Sand", "SoftSand", "MossyTerrain", "Mud" }
            .Select(n => DefDatabase<TerrainDef>.GetNamedSilentFail(n))
            .FirstOrDefault(t => t != null && t.renderPrecedence > TerrainDefOf.Soil.renderPrecedence && t.edgeType != TerrainDef.TerrainEdgeType.Hard);
        bool groundPolluted = ModsConfig.BiotechActive && map.pollutionGrid.IsPolluted(ground);
        var steps = new List<object>();
        bool ok = true;
        SetDim(0.12f);
        try
        {
            foreach (var r in rocks)
                r.thing.DeSpawn();
            for (int k = 1; k <= Math.Min(upper, 2); k++)
            {
                foreach (IntVec3 x in CellRect.FromLimits(bx - 4, z0 - 3, bx - 1, z0 + 3))
                    Set(Lift(x, k - 1), top);
                foreach (IntVec3 x in CellRect.FromLimits(bx, z0 - 3, bx + 2, z0 + 3))
                    Set(Lift(x, k - 1), air);
            }
            Set(ground, TerrainDefOf.Soil);
            Set(underLedge, TerrainDefOf.Soil);
            if (ModsConfig.BiotechActive)
                map.pollutionGrid.SetPolluted(ground, false);
            Flush(map);
            void Step(string name, Action change, Type layer, IntVec3 at)
            {
                string before = Drawn(layer, at);
                change();
                Flush(map);
                string updated = Drawn(layer, at);
                map.mapDrawer.SectionAt(at).GetLayer(layer)?.Regenerate();
                string fresh = Drawn(layer, at);
                bool stepOk = updated == fresh && fresh != before;
                ok &= stepOk;
                steps.Add(new { name, layer = layer?.Name, at = at.ToString(), changed = fresh != before, matches = updated == fresh });
            }
            if (ModsConfig.BiotechActive)
                Step("ground polluted", () => map.pollutionGrid.SetPolluted(ground, true), rootType, ledge);
            // The view through the drop draws the ground under it with the edge fades of the ground beside it, which is
            // under the solid ledge and in the other section.
            if (fadesOverSoil != null)
                Step("ground under the ledge changed (" + fadesOverSoil.defName + "), seen in the view through the drop",
                    () => tg.SetTerrain(underLedge, fadesOverSoil), viewType, drop);
            else
                ok = false;
            Step("floor laid on the ground", () => tg.SetTerrain(ground, TerrainDefOf.WoodPlankFloor), rootType, ledge);
            ColorDef paint = DefDatabase<ColorDef>.AllDefsListForReading.FirstOrDefault(d => d.colorType == ColorType.Structure)
                ?? DefDatabase<ColorDef>.AllDefsListForReading.FirstOrDefault();
            Step("floor painted", () => tg.SetTerrainColor(ground, paint), rootType, ledge);
            if (upper >= 2)
            {
                // The +2 ledge's root fill sees the ground through two open floors.
                Step("floor removed from the ground, seen from the +2 ledge", () => tg.SetTerrain(ground, TerrainDefOf.Soil), rootType, Lift(ledge, 1));
                // The +2 ledge's rim shade dims by how many floors its drop looks down; a floor on +1 under the +2 drop
                // makes it one floor instead of two.
                Step("floor laid on +1 under the +2 drop", () => tg.SetTerrain(drop, TerrainDefOf.WoodPlankFloor), shadeType, Lift(ledge, 1));
            }
            c.Event("ground-below-across-edge", new { ledge = ledge.ToString(), drop = drop.ToString(), ground = ground.ToString(),
                fadesOverSoil = fadesOverSoil?.defName, rocksLifted = rocks.Count, steps });
            Check(c, "ground changes beside a drop across a section edge redraw what reads them: the view's edge fade, the root fill under the ledge"
                + (upper >= 2 ? ", the +2 root fill through two open floors and the +2 rim shade" : "") + ", as a fresh regeneration draws them", ok, steps);
        }
        finally
        {
            tg.SetTerrainColor(ground, null);
            if (ModsConfig.BiotechActive)
                map.pollutionGrid.SetPolluted(ground, groundPolluted);
            for (int i = terrain.Count - 1; i >= 0; i--)
                tg.SetTerrain(terrain[i].at, terrain[i].def);
            foreach (var r in rocks)
                if (r.at.GetEdifice(map) == null)
                    GenSpawn.Spawn(r.def, r.at, map, WipeMode.Vanish);
            map.roofCollapseBuffer.Clear();
            SetDim(0f);
            Flush(map);
        }
    }

    static bool RimShadeOver(Map map, IntVec3 cell)
    {
        SectionLayer layer = map.mapDrawer.SectionAt(cell).GetLayer(ModType("SectionLayer_ABDepthShade"));
        return layer != null && layer.subMeshes.Any(s => s.material?.name == "AB_RimShade" && s.finalized && QuadOver(s, cell));
    }

    /// <summary>The section east of <paramref name="corner"/> made solid (every see-through cell of floor +1 in it
    /// turned to mountain top), so its depth shade has nothing to shade but the rim cells on its west edge. Checks the
    /// rim shade is finalized there, then that fog and a natural rock wall on a rim cell remove it and lifting the fog
    /// or mining the rock brings it back. Restores the terrain after.</summary>
    static void RimShadeInSolidSection(Context c, Map map, ABBandMap bands, TerrainGrid tg, IntVec3 corner)
    {
        if (ModType("SectionLayer_ABDepthShade") == null)
        {
            Check(c, "the build has a depth shade layer", false);
            return;
        }
        CellRect sec = CellRect.FromLimits(corner.x, corner.z, Mathf.Min(corner.x + Section.Size - 1, map.Size.x - 1),
            Mathf.Min(corner.z + Section.Size - 1, map.Size.z - 1));
        bool SeeThrough(IntVec3 x) => bands.BandOf(x) > bands.surfaceBand && !bands.InGutter(x) && ABBands.ShowsBelow(tg.TerrainAt(x));
        var changed = new List<KeyValuePair<IntVec3, TerrainDef>>();
        foreach (IntVec3 x in sec)
            if (SeeThrough(x))
            {
                changed.Add(new KeyValuePair<IntVec3, TerrainDef>(x, tg.TerrainAt(x)));
                tg.SetTerrain(x, ABDefOf.AB_MountainTop);
            }
        IntVec3 rim = new IntVec3(corner.x, 0, corner.z + 3), rim2 = new IntVec3(corner.x, 0, corner.z + 5);
        map.fogGrid.Unfog(rim);
        map.fogGrid.Unfog(rim2);
        Flush(map);
        try
        {
            LayerSubMesh rimSub = map.mapDrawer.SectionAt(rim).GetLayer(ModType("SectionLayer_ABDepthShade")).subMeshes
                .FirstOrDefault(s => s.material?.name == "AB_RimShade");
            bool solid = !sec.Cells.Any(SeeThrough);
            bool finalized = rimSub != null && rimSub.finalized;
            bool drawn = rimSub != null && QuadOver(rimSub, rim);
            c.Event("solid-section-rim-shade", new { section = sec.ToString(), rim = rim.ToString(), opened = changed.Count,
                solid, hasSub = rimSub != null, finalized, drawn, verts = rimSub?.verts.Count ?? 0 });
            Check(c, "a rim cell of a section with no see-through cell gets the finalized rim shade", solid && finalized && drawn,
                new { solid, finalized, drawn });

            map.fogGrid.Refog(CellRect.SingleCell(rim));
            Flush(map);
            bool fogged = RimShadeOver(map, rim);
            map.fogGrid.Unfog(rim);
            Flush(map);
            bool unfogged = RimShadeOver(map, rim);
            Check(c, "fog on a rim cell removes its rim shade and lifting the fog brings it back", !fogged && unfogged,
                new { fogged, unfogged });

            // Mining leaves rough-hewn floor; keep the terrain so only the rock's removal changes the cell. Natural
            // rock covers the floor, so vanilla dirties the Terrain flag for it as well: the fog case above is the
            // one that needs the depth shade's own FogOfWar flag.
            Building rock = (Building)GenSpawn.Spawn(ThingDefOf.Granite, rim2, map);
            Flush(map);
            bool withRock = RimShadeOver(map, rim2);
            TerrainDef before = tg.TerrainAt(rim2);
            rock.canChangeTerrainOnDestroyed = false;
            rock.Destroy(DestroyMode.KillFinalize);
            Flush(map);
            TerrainDef after = tg.TerrainAt(rim2);
            bool mined = RimShadeOver(map, rim2);
            c.Event("rim-shade-mined", new { cell = rim2.ToString(), withRock, mined, before = before?.defName, after = after?.defName,
                coversFloor = ThingDefOf.Granite.coversFloor });
            Check(c, "mining a rock wall on a rim cell brings its rim shade back, with the terrain kept", !withRock && mined && before == after,
                new { withRock, mined, before = before?.defName, after = after?.defName });
        }
        finally
        {
            foreach (Thing t in rim2.GetThingList(map).ToList())
                if (!(t is Pawn))
                    t.Destroy();
            foreach (var kv in changed)
                tg.SetTerrain(kv.Key, kv.Value);
            Flush(map);
        }
    }

    /// <summary>Triangles of the layer's finalized submeshes picked by <paramref name="pick"/> with their centroid in
    /// the cell, or -1 when the build has no such layer.</summary>
    static int TrisIn(Map map, Type layerType, IntVec3 cell, Func<Material, bool> pick)
    {
        SectionLayer layer = layerType == null ? null : map.mapDrawer.SectionAt(cell).GetLayer(layerType);
        if (layer == null)
            return -1;
        int n = 0;
        foreach (LayerSubMesh s in layer.subMeshes)
        {
            if (!s.finalized || !pick(s.material))
                continue;
            for (int i = 0; i + 2 < s.tris.Count; i += 3)
            {
                Vector3 m = (s.verts[s.tris[i]] + s.verts[s.tris[i + 1]] + s.verts[s.tris[i + 2]]) / 3f;
                if (m.x > cell.x && m.x < cell.x + 1 && m.z > cell.z && m.z < cell.z + 1)
                    n++;
            }
        }
        return n;
    }

    /// <summary>A mountain-top block across the section edge at <paramref name="corner"/>.x with a soil cell and a mass
    /// cell one in from the edge on the west. Opening the cell one in on the east (two from them) makes the edge cell a
    /// rim, which brings the rim's rock fade onto both and the cap's snow and sand onto the soil. Vanilla does not
    /// dirty the west section for that change, so this needs the depth shade's dirty reach. Restores open air after.</summary>
    static void CapAcrossSectionEdge(Context c, Map map, TerrainGrid tg, IntVec3 corner)
    {
        TerrainDef air = ABDefOf.AB_OpenAir, top = ABDefOf.AB_MountainTop;
        int bx = corner.x, z0 = corner.z + 3;
        CellRect block = CellRect.FromLimits(bx - 4, z0 - 3, bx + 2, z0 + 3);
        IntVec3 soil = new IntVec3(bx - 1, 0, z0), mass = new IntVec3(bx - 1, 0, z0 + 1), open = new IntVec3(bx + 1, 0, z0);
        foreach (IntVec3 x in block)
        {
            tg.SetTerrain(x, top);
            map.fogGrid.Unfog(x);
        }
        tg.SetTerrain(soil, TerrainDefOf.Soil);
        bool sand = ModsConfig.OdysseyActive;
        foreach (IntVec3 x in block)
        {
            map.snowGrid.SetDepth(x, 0.8f);
            if (sand)
                map.sandGrid.SetDepth(x, 0.8f);
        }
        Flush(map);
        try
        {
            Type capSnow = ModType("SectionLayer_ABCapSnow"), capSand = ModType("SectionLayer_ABCapSand");
            bool IsRockFade(Material m) => m?.name != null && m.name.StartsWith("AB_FlatRockFade_");
            int[] Read() => new[]
            {
                TrisIn(map, typeof(SectionLayer_ABMountainCap), soil, IsRockFade),
                TrisIn(map, typeof(SectionLayer_ABMountainCap), mass, IsRockFade),
                TrisIn(map, capSnow, soil, m => m != null),
                sand ? TrisIn(map, capSand, soil, m => m != null) : 0,
            };
            int[] before = Read();
            tg.SetTerrain(open, air);
            Flush(map);
            int[] opened = Read();
            tg.SetTerrain(open, top);
            Flush(map);
            int[] closed = Read();
            string[] what = { "rock fade on soil", "rock fade on mass", "cap snow on soil", "cap sand on soil" };
            var parts = Enumerable.Range(0, 4).Select(i => new
            {
                what = what[i], before = before[i], opened = opened[i], closed = closed[i],
                ok = i == 3 && !sand || before[i] == 0 && opened[i] > 0 && closed[i] == 0,
            }).ToArray();
            c.Event("cap-across-section-edge", new { soil = soil.ToString(), mass = mass.ToString(), open = open.ToString(), sand, parts });
            Check(c, "opening a cell two across a section edge brings the rock fade, cap snow and cap sand there, and closing it removes them",
                parts.All(p => p.ok), parts);
        }
        finally
        {
            foreach (IntVec3 x in block)
            {
                map.snowGrid.SetDepth(x, 0f);
                if (sand)
                    map.sandGrid.SetDepth(x, 0f);
                tg.SetTerrain(x, air);
            }
            Flush(map);
        }
    }

    /// <summary>Ground cell of the wall beside the floor block, in the gap east of it.</summary>
    static IntVec3 GroundWallAt() => new IntVec3(Block(3).maxX + 1, 0, Block(3).CenterCell.z);

    /// <summary>Odyssey sand on a mass rim cell: drawn by the cap's sand layer, cleared from vanilla's.</summary>
    // ---- Regeneration and redraw cost of the edge and cap layers -------------------------------------------------
    //
    // Everything below reads members that only some builds have through reflection, so the adapter compiles and runs
    // against an older build too: there the checks of the new behaviour fail, and the "perf-*" events give the
    // before numbers.

    static Section[] AllSections(Map map) =>
        ((Section[,])AccessTools.Field(typeof(MapDrawer), "sections").GetValue(map.mapDrawer)).Cast<Section>().ToArray();

    static List<SectionLayer> LayersOf(Section s) => (List<SectionLayer>)AccessTools.Field(typeof(Section), "layers").GetValue(s);

    /// <summary>A MapMeshDirty with no flags: dirties nothing, but drops any answers the build holds from earlier
    /// regenerations, as every real change does.</summary>
    static void Bump(Map map) => map.mapDrawer.MapMeshDirty(IntVec3.Zero, 0UL, false, false);

    static readonly string[][] PerfSwitches =
    {
        new[] { "ABCapMemo", "Enabled" },
        new[] { "SectionLayer_ABDepthShade", "MergeFlatQuads" },
        new[] { "Patch_MapDrawer_ABDepthShadeReach", "OnlyOnReachChange" },
        new[] { "Patch_MapDrawer_ABMirrorDirtyUp", "OnlyOnCapRockChange" },
        new[] { "SectionLayer_ABBelowShadows", "SkipSameLevel" },
        new[] { "SectionLayer_ABBelowV2", "CacheVertexTint" },
    };

    /// <summary>Sets the build's performance switches; false when it has none of them.</summary>
    static bool SetPerfSwitches(bool on)
    {
        bool any = false;
        foreach (string[] s in PerfSwitches)
        {
            FieldInfo f = AccessTools.Field(ModType(s[0]), s[1]);
            if (f != null)
            {
                f.SetValue(null, on);
                any = true;
            }
        }
        return any;
    }

    static ulong Flag(string defName)
    {
        MapMeshFlagDef d = DefDatabase<MapMeshFlagDef>.GetNamedSilentFail(defName);
        return d == null ? 0UL : (ulong)d;
    }

    /// <summary>Counts the mirror's cap-rock boxes (DirtyCapRockViews calls that dirtied a floor).</summary>
    public static class CapRockBoxProbe
    {
        public static int boxes;
        static Harmony harmony;

        public static void Count(int __result)
        {
            if (__result > 0)
                boxes++;
        }

        public static bool Patch()
        {
            if (harmony != null)
                return true;
            MethodInfo m = AccessTools.Method(ModType("Patch_MapDrawer_ABMirrorDirtyUp"), "DirtyCapRockViews");
            if (m == null)
                return false;
            harmony = new Harmony("aasb.test.cap-rock-box");
            harmony.Patch(m, postfix: new HarmonyMethod(typeof(CapRockBoxProbe), nameof(Count)));
            return true;
        }

        public static void Unpatch()
        {
            harmony?.UnpatchAll("aasb.test.cap-rock-box");
            harmony = null;
        }
    }

    public static class PerfProbe
    {
        public static int capCovers, vanillaSand, vanillaSnow;
        static Harmony harmony;

        public static void CountCapCovers() => capCovers++;

        public static void CountSand() => vanillaSand++;

        public static void CountSnow() => vanillaSnow++;

        public static void Patch()
        {
            if (harmony != null)
                return;
            harmony = new Harmony("aasb.test.perf-probe");
            harmony.Patch(AccessTools.Method(typeof(SectionLayer_ABMountainCap), "CapCovers"),
                postfix: new HarmonyMethod(typeof(PerfProbe), nameof(CountCapCovers)));
            harmony.Patch(AccessTools.Method(typeof(SectionLayer_Sand), nameof(SectionLayer_Sand.Regenerate)),
                prefix: new HarmonyMethod(typeof(PerfProbe), nameof(CountSand)));
            harmony.Patch(AccessTools.Method(typeof(SectionLayer_Snow), nameof(SectionLayer_Snow.Regenerate)),
                prefix: new HarmonyMethod(typeof(PerfProbe), nameof(CountSnow)));
        }

        public static void Unpatch()
        {
            harmony?.UnpatchAll("aasb.test.perf-probe");
            harmony = null;
        }
    }

    static readonly Type[] TimedLayers =
    {
        typeof(SectionLayer_ABMountainCap), typeof(SectionLayer_ABRockRootFill), typeof(SectionLayer_ABCapSnow),
        typeof(SectionLayer_ABCapSand), typeof(SectionLayer_ABDepthShade), typeof(SectionLayer_ABBelowShadows),
        typeof(SectionLayer_Snow), typeof(SectionLayer_ABBelowV2),
    };

    /// <summary>The layers that ask the cap's rim tests, in the order a section regenerates them.</summary>
    static readonly Type[] CapFamily =
    {
        typeof(SectionLayer_ABMountainCap), typeof(SectionLayer_ABRockRootFill), typeof(SectionLayer_ABCapSnow),
        typeof(SectionLayer_ABCapSand), typeof(SectionLayer_ABDepthShade), typeof(SectionLayer_Snow), typeof(SectionLayer_Sand),
    };

    /// <summary>Median of five full-map regenerations of one layer, each after a dirty, in ms.</summary>
    static double FullRegenMs(Map map, Type t, int runs = 5)
    {
        Section[] secs = AllSections(map);
        var times = new List<double>();
        for (int r = 0; r <= runs; r++)
        {
            Bump(map);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            foreach (Section s in secs)
                s.GetLayer(t)?.Regenerate();
            sw.Stop();
            if (r > 0)
                times.Add(sw.Elapsed.TotalMilliseconds);
        }
        times.Sort();
        return Math.Round(times[times.Count / 2], 2);
    }

    /// <summary>Median of five passes that regenerate every cap-family layer section by section, as a section's
    /// update does after a change, in ms.</summary>
    static double FamilyRegenMs(Map map, int runs = 5)
    {
        Section[] secs = AllSections(map);
        var times = new List<double>();
        for (int r = 0; r <= runs; r++)
        {
            Bump(map);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            foreach (Section s in secs)
                foreach (Type t in CapFamily)
                    s.GetLayer(t)?.Regenerate();
            sw.Stop();
            if (r > 0)
                times.Add(sw.Elapsed.TotalMilliseconds);
        }
        times.Sort();
        return Math.Round(times[times.Count / 2], 2);
    }

    static Dictionary<string, double> TimeLayers(Map map)
    {
        var d = new Dictionary<string, double>();
        foreach (Type t in TimedLayers)
            d[t.Name] = FullRegenMs(map, t);
        d["capFamilyBySection"] = FamilyRegenMs(map);
        return d;
    }

    // FNV-1a over a mesh's drawn content.
    static ulong Mix(ulong h, int v)
    {
        unchecked
        {
            for (int i = 0; i < 4; i++)
            {
                h ^= (byte)(v >> (8 * i));
                h *= 1099511628211UL;
            }
        }
        return h;
    }

    static ulong Mix(ulong h, float f) => Mix(h, BitConverter.ToInt32(BitConverter.GetBytes(f), 0));

    static ulong Mix(ulong h, string s)
    {
        foreach (char ch in s ?? "")
            h = Mix(h, ch);
        return h;
    }

    /// <summary>Hash of what a layer draws: its enabled, non-empty submeshes by material, with their vertices,
    /// colours, uvs and triangles. The depth shade's EdgeShadow submesh is hashed by the colour it draws at four
    /// points in every section cell instead, so merging its flat quads leaves the hash alone.</summary>
    static string LayerDigest(SectionLayer layer, CellRect rect)
    {
        ulong h = 14695981039346656037UL;
        var subs = layer.subMeshes.Where(s => s != null && !s.disabled && s.verts.Count > 0 && s.material != null)
            .OrderBy(s => s.material.name).ThenBy(s => s.material.renderQueue).ThenBy(s => s.verts.Count).ToList();
        foreach (LayerSubMesh s in subs)
        {
            h = Mix(h, s.material.name);
            h = Mix(h, s.material.renderQueue);
            if (layer is SectionLayer_ABDepthShade && s.material == MatBases.EdgeShadow)
            {
                h = Mix(h, RasterDigest(s, rect));
                continue;
            }
            foreach (Vector3 v in s.verts) { h = Mix(h, v.x); h = Mix(h, v.y); h = Mix(h, v.z); }
            foreach (Color32 col in s.colors) h = Mix(h, col.r | col.g << 8 | col.b << 16 | col.a << 24);
            foreach (Vector3 uv in s.uvs) { h = Mix(h, uv.x); h = Mix(h, uv.y); h = Mix(h, uv.z); }
            foreach (int t in s.tris) h = Mix(h, t);
        }
        return subs.Count == 0 ? "-" : h.ToString("x16");
    }

    static readonly Vector2[] RasterPoints = { new Vector2(0.25f, 0.25f), new Vector2(0.75f, 0.25f), new Vector2(0.25f, 0.75f), new Vector2(0.75f, 0.75f) };

    static string RasterDigest(LayerSubMesh s, CellRect rect)
    {
        var sb = new System.Text.StringBuilder();
        foreach (IntVec3 c in rect)
            foreach (Vector2 p in RasterPoints)
                sb.Append(ColourAt(s, c.x + p.x, c.z + p.y)).Append(',');
        return sb.ToString();
    }

    /// <summary>Red channel the submesh draws at (px, pz): the lowest over the triangles holding the point, colours
    /// interpolated as the GPU does, or 255 when none does.</summary>
    static int ColourAt(LayerSubMesh s, float px, float pz)
    {
        int best = 255;
        for (int i = 0; i + 2 < s.tris.Count; i += 3)
        {
            Vector3 a = s.verts[s.tris[i]], b = s.verts[s.tris[i + 1]], d = s.verts[s.tris[i + 2]];
            if (px < Mathf.Min(a.x, Mathf.Min(b.x, d.x)) - 0.001f || px > Mathf.Max(a.x, Mathf.Max(b.x, d.x)) + 0.001f
                || pz < Mathf.Min(a.z, Mathf.Min(b.z, d.z)) - 0.001f || pz > Mathf.Max(a.z, Mathf.Max(b.z, d.z)) + 0.001f)
                continue;
            float den = (b.z - d.z) * (a.x - d.x) + (d.x - b.x) * (a.z - d.z);
            if (Mathf.Abs(den) < 1e-6f)
                continue;
            float l1 = ((b.z - d.z) * (px - d.x) + (d.x - b.x) * (pz - d.z)) / den;
            float l2 = ((d.z - a.z) * (px - d.x) + (a.x - d.x) * (pz - d.z)) / den;
            float l3 = 1f - l1 - l2;
            if (l1 < -0.001f || l2 < -0.001f || l3 < -0.001f)
                continue;
            if (s.colors.Count != s.verts.Count)
                return 255;
            float r = l1 * s.colors[s.tris[i]].r + l2 * s.colors[s.tris[i + 1]].r + l3 * s.colors[s.tris[i + 2]].r;
            best = Mathf.Min(best, Mathf.RoundToInt(r));
        }
        return best;
    }

    static readonly Type[] DigestLayers =
    {
        typeof(SectionLayer_ABMountainCap), typeof(SectionLayer_ABRockRootFill), typeof(SectionLayer_ABCapSnow),
        typeof(SectionLayer_ABCapSand), typeof(SectionLayer_ABDepthShade), typeof(SectionLayer_ABBelowShadows),
        typeof(SectionLayer_ABBelowV2), typeof(SectionLayer_Snow), typeof(SectionLayer_Sand), typeof(SectionLayer_Terrain),
    };

    /// <summary>Regenerates every layer of <see cref="DigestLayers"/> on the whole map and hashes each section's.</summary>
    static Dictionary<string, string[]> MapDigest(Map map)
    {
        Bump(map);
        Section[] secs = AllSections(map);
        var d = new Dictionary<string, string[]>();
        foreach (Type t in DigestLayers)
        {
            var list = new string[secs.Length];
            for (int i = 0; i < secs.Length; i++)
            {
                SectionLayer layer = secs[i].GetLayer(t);
                if (layer == null)
                {
                    list[i] = "none";
                    continue;
                }
                layer.Regenerate();
                list[i] = LayerDigest(layer, secs[i].CellRect);
            }
            d[t.Name] = list;
        }
        return d;
    }

    static int Mismatches(Dictionary<string, string[]> a, Dictionary<string, string[]> b) =>
        a.Keys.Sum(k => a[k].Where((h, i) => !b.ContainsKey(k) || b[k][i] != h).Count());

    /// <summary>Dirtied sections, and per layer the sections where the layer will regenerate, after
    /// <paramref name="change"/>, read before vanilla's update.</summary>
    static object DirtyCount(Map map, Action change)
    {
        Flush(map);
        change();
        int sections = 0;
        var layers = new SortedDictionary<string, int>();
        int total = 0;
        foreach (Section s in AllSections(map))
        {
            if (s.dirtyFlags == 0)
                continue;
            sections++;
            foreach (SectionLayer l in LayersOf(s))
            {
                if ((l.relevantChangeTypes & s.dirtyFlags) == 0)
                    continue;
                total++;
                string n = l.GetType().Name;
                if (n.StartsWith("SectionLayer_AB"))
                    layers[n.Substring("SectionLayer_".Length)] = layers.TryGetValue(n.Substring("SectionLayer_".Length), out int k) ? k + 1 : 1;
            }
        }
        return new { sections, layerRegens = total, layers };
    }

    static int MaxDepthShadeVerts(Map map, Section s) =>
        s.GetLayer(typeof(SectionLayer_ABDepthShade)).subMeshes.Where(q => q.material == MatBases.EdgeShadow).Sum(q => q.verts.Count);

    static void PerfChecks(Context c, Map map, ABBandMap bands, TerrainGrid tg)
    {
        int upper = bands.bandCount - 1 - bands.surfaceBand;
        bool hasSwitches = SetPerfSwitches(true);
        var snowWas = map.AllCells.Select(x => map.snowGrid.GetDepth(x)).ToArray();
        void SetSnow(float d) { foreach (IntVec3 x in map.AllCells) map.snowGrid.SetDepth(x, d); }
        void RestoreSnow() { int i = 0; foreach (IntVec3 x in map.AllCells) map.snowGrid.SetDepth(x, snowWas[i++]); }
        try
        {
            // Timing: full-map regeneration per layer, dimming at its default, without and with snow.
            SetDim(0.12f);
            SetSnow(0f);
            Flush(map);
            var noSnow = TimeLayers(map);
            SetSnow(0.5f);
            Flush(map);
            var snow = TimeLayers(map);
            SetSnow(0f);
            SetDim(0f);
            Flush(map);
            double shadeNoDim = FullRegenMs(map, typeof(SectionLayer_ABDepthShade));
            SetDim(0.12f);
            Flush(map);
            c.Event("perf-regen-ms", new { upper, sections = AllSections(map).Length, noSnow, snow, depthShadeNoDim = shadeNoDim });
            if (hasSwitches)
            {
                // The same timing in this run with the cap memo off, and with every shortcut off, interleaved with
                // all on, so run-to-run noise does not enter the comparison. Medians of three rounds.
                FieldInfo memoOn = AccessTools.Field(ModType("ABCapMemo"), "Enabled");
                var ab = new Dictionary<string, List<Dictionary<string, double>>>();
                foreach (string snowMode in new[] { "noSnow", "snow" })
                {
                    SetSnow(snowMode == "snow" ? 0.5f : 0f);
                    Flush(map);
                    for (int round = 0; round < 3; round++)
                        foreach (string mode in new[] { "on", "memoOff", "allOff" })
                        {
                            SetPerfSwitches(mode != "allOff");
                            if (mode == "memoOff")
                                memoOn?.SetValue(null, false);
                            Flush(map);
                            string key = snowMode + "/" + mode;
                            if (!ab.TryGetValue(key, out var list))
                                ab[key] = list = new List<Dictionary<string, double>>();
                            list.Add(TimeLayers(map));
                        }
                }
                SetPerfSwitches(true);
                SetSnow(0f);
                Flush(map);
                c.Event("perf-regen-ms-ab", ab.ToDictionary(kv => kv.Key, kv => kv.Value[0].Keys.ToDictionary(l => l,
                    l => kv.Value.Select(d => d[l]).OrderBy(v => v).ElementAt(kv.Value.Count / 2))));
            }

            // The dimming overlay's vertices per open section: every cell an upper-floor see-through cell with no
            // solid within the drop shadow's reach, so every cell draws a flat dimming quad.
            Bump(map);
            var open = AllSections(map).Where(s => s.CellRect.ExpandedBy(3).ClipInsideMap(map).Cells
                .All(x => bands.BandOf(x) > bands.surfaceBand && !bands.InGutter(x) && tg.TerrainAt(x) == ABDefOf.AB_OpenAir)).ToList();
            foreach (Section s in open)
                s.GetLayer(typeof(SectionLayer_ABDepthShade)).Regenerate();
            var openVerts = open.Select(s => MaxDepthShadeVerts(map, s)).ToList();
            int allVerts = AllSections(map).Sum(s => { var l = s.GetLayer(typeof(SectionLayer_ABDepthShade)); l.Regenerate(); return l.subMeshes.Sum(q => q.verts.Count); });
            c.Event("perf-dim-verts", new { openSections = open.Count, perOpenSection = openVerts.Distinct().OrderBy(v => v).ToArray(),
                mean = openVerts.Count > 0 ? openVerts.Average() : -1, mapTotal = allVerts });
            // A quad per cell is 4 vertices per cell; merged, the flat quads of an open section take at most a quarter
            // of that, and a few rectangles on average.
            Check(c, "the dimming overlay of an open section is a few rectangles, not a quad per cell",
                open.Count > 0 && openVerts.All(v => v <= 17 * 17) && openVerts.Average() <= 64,
                new { openSections = open.Count, verts = openVerts.Distinct().ToArray() });

            // The look: what every cap-family layer draws, digested per section, with snow on every cell (snow on the
            // cap, the vanilla clear) and pollution on a patch of +1 (Biotech); then the same with the performance
            // switches off, which must draw the same.
            var polluted = new List<IntVec3>();
            if (ModsConfig.BiotechActive)
                foreach (IntVec3 x in Block(2).ExpandedBy(4))
                    if (!map.pollutionGrid.IsPolluted(Up(map, x)))
                    {
                        map.pollutionGrid.SetPolluted(Up(map, x), true);
                        polluted.Add(Up(map, x));
                    }
            SetSnow(0.5f);
            Flush(map);
            var digestSnow = MapDigest(map);
            SetSnow(0f);
            Flush(map);
            var digest = MapDigest(map);
            c.Event("perf-digest", new { state = "snow", layers = digestSnow });
            c.Event("perf-digest", new { state = "no-snow", layers = digest });
            if (hasSwitches)
            {
                SetPerfSwitches(false);
                SetSnow(0.5f);
                Flush(map);
                var offSnow = MapDigest(map);
                SetSnow(0f);
                Flush(map);
                var off = MapDigest(map);
                SetPerfSwitches(true);
                int bad = Mismatches(digestSnow, offSnow) + Mismatches(digest, off);
                c.Event("perf-digest-switches", new { mismatches = bad,
                    where = digest.Keys.SelectMany(k => digest[k].Select((h, i) => (k, i, h)).Where(e => off[k][e.i] != e.h).Select(e => e.k + "#" + e.i)).Take(20).ToArray() });
                Check(c, "every cap-family layer draws the same with the regeneration shortcuts off", bad == 0, new { bad });
            }
            else
                Check(c, "every cap-family layer draws the same with the regeneration shortcuts off", false, new { reason = "no switches in this build" });
            foreach (IntVec3 x in polluted)
                map.pollutionGrid.SetPolluted(x, false);
            Flush(map);

            NoCoverPasses(c, map, bands, tg);
            DirtyCounts(c, map, bands, tg);
            UpdateFirstCost(c, map);
        }
        finally
        {
            SetPerfSwitches(true);
            PerfProbe.Unpatch();
            RestoreSnow();
            Flush(map);
        }
    }

    /// <summary>The cap's snow and sand skip a section with no cover on it or beside it, and the sand does nothing
    /// without Odyssey; snow falling later still draws over the cap and clears vanilla's.</summary>
    static void NoCoverPasses(Context c, Map map, ABBandMap bands, TerrainGrid tg)
    {
        // A +1 section where the cap draws: the mass block's.
        IntVec3 mass = Up(map, Block(2).CenterCell);
        Section sec = map.mapDrawer.SectionAt(mass);
        PerfProbe.Patch();
        try
        {
            foreach (IntVec3 x in sec.CellRect.ExpandedBy(1).ClipInsideMap(map))
                map.snowGrid.SetDepth(x, 0f);
            Flush(map);
            // From a fresh per-cell record, as at load: a full pass records the cap's cells and rebuilds vanilla's
            // snow for them. With no snow there is nothing to draw or clear, so neither should happen. (The CapCovers
            // count is only reported: the JIT may inline it past the probe.)
            FieldInfo record = AccessTools.Field(typeof(SectionLayer_ABCapSnow).BaseType, "lastCapCells");
            SectionLayer snowLayer = sec.GetLayer(typeof(SectionLayer_ABCapSnow));
            record?.SetValue(snowLayer, new bool[17 * 17]);
            PerfProbe.capCovers = 0;
            PerfProbe.vanillaSnow = 0;
            snowLayer.Regenerate();
            int snowCalls = PerfProbe.capCovers, snowRegens = PerfProbe.vanillaSnow;
            int snowRecorded = (record?.GetValue(snowLayer) as bool[])?.Count(b => b) ?? -1;
            int sandCalls = -1, sandRegens = -1;
            if (!ModsConfig.OdysseyActive)
            {
                PerfProbe.capCovers = 0;
                PerfProbe.vanillaSand = 0;
                var sandLayer = sec.GetLayer(typeof(SectionLayer_ABCapSand));
                // A fresh record, as at load: the old build regenerated vanilla's sand on its first pass.
                AccessTools.Field(sandLayer.GetType().BaseType, "lastCapCells")?.SetValue(sandLayer, new bool[17 * 17]);
                sandLayer.Regenerate();
                sandCalls = PerfProbe.capCovers;
                sandRegens = PerfProbe.vanillaSand;
            }
            // A ground-floor section never draws the cap: its snow layer keeps no per-cell record.
            Section ground = map.mapDrawer.SectionAt(new IntVec3(1, 0, 1));
            SectionLayer groundSnow = ground.GetLayer(typeof(SectionLayer_ABCapSnow));
            groundSnow.Regenerate();
            object groundRecord = AccessTools.Field(typeof(SectionLayer_ABCapSnow).BaseType, "lastCapCells")?.GetValue(groundSnow);
            c.Event("perf-no-cover", new { section = sec.CellRect.ToString(), snowCapCoversCalls = snowCalls, vanillaSnowRegens = snowRegens,
                snowRecorded, odyssey = ModsConfig.OdysseyActive, sandCapCoversCalls = sandCalls, vanillaSandRegens = sandRegens,
                groundRecord = groundRecord != null });
            Check(c, "the cap snow skips a section with no snow: no cap pass, no vanilla snow rebuild", snowRegens == 0 && snowRecorded <= 0,
                new { snowRegens, snowRecorded });
            if (!ModsConfig.OdysseyActive)
                Check(c, "without Odyssey the cap sand runs no cap test and never builds vanilla's sand mesh", sandCalls == 0 && sandRegens == 0,
                    new { sandCalls, sandRegens });
            Check(c, "a section the cap never draws on keeps no cap snow record", groundRecord == null);

            // Snow falls on the mass block afterwards: the cap snow draws it, and vanilla's is cleared there.
            foreach (IntVec3 x in Block(2))
                map.snowGrid.SetDepth(Up(map, x), 0.8f);
            Flush(map);
            SectionLayer capSnow = sec.GetLayer(typeof(SectionLayer_ABCapSnow));
            bool drawn = capSnow.subMeshes.Any(q => q.verts.Any(v => Mathf.Abs(v.x - (mass.x + 0.5f)) < 0.01f && Mathf.Abs(v.z - (mass.z + 0.5f)) < 0.01f));
            SectionLayer vs = sec.GetLayer(typeof(SectionLayer_Snow));
            LayerSubMesh vsub = vs.subMeshes.FirstOrDefault(q => q.material == MatBases.Snow);
            CellRect sr = sec.CellRect;
            int idx = ((mass.x - sr.minX) * sr.Height + (mass.z - sr.minZ)) * 9 + 8;
            int vanillaAlpha = vsub != null && idx < vsub.colors.Count ? vsub.colors[idx].a : -1;
            c.Event("perf-snow-later", new { mass = mass.ToString(), drawn, vanillaAlpha });
            Check(c, "snow falling on a section the cap snow skipped draws over the cap and not twice", drawn && vanillaAlpha == 0,
                new { drawn, vanillaAlpha });
            foreach (IntVec3 x in Block(2))
                map.snowGrid.SetDepth(Up(map, x), 0f);
            Flush(map);
        }
        finally
        {
            PerfProbe.Unpatch();
        }
    }

    /// <summary>The per-frame cost of updating a clean map: MapMeshDrawerUpdate_First on every section with nothing
    /// dirty, timed in batches of 500 calls; the median batch, in microseconds per call (event only).</summary>
    static void UpdateFirstCost(Context c, Map map)
    {
        Flush(map);
        var sw = new System.Diagnostics.Stopwatch();
        var perCall = new List<double>();
        for (int b = 0; b < 7; b++)
        {
            sw.Restart();
            for (int i = 0; i < 500; i++)
                map.mapDrawer.MapMeshDrawerUpdate_First();
            sw.Stop();
            perCall.Add(sw.Elapsed.TotalMilliseconds * 1000.0 / 500);
        }
        perCall.Sort();
        int sections = ((Section[,])AccessTools.Field(typeof(MapDrawer), "sections").GetValue(map.mapDrawer)).Length;
        c.Event("perf-update-first-us", new { sections, median = Math.Round(perCall[perCall.Count / 2], 2), all = perCall.Select(x => Math.Round(x, 2)).ToArray() });
    }

    /// <summary>How many sections and layers a change dirties, and checks that changes nothing reads leave the
    /// layers alone while changes they read still reach them.</summary>
    static void DirtyCounts(Context c, Map map, ABBandMap bands, TerrainGrid tg)
    {
        ulong depthShade = Flag("AB_DepthShade"), shadowMask = Flag("AB_ShadowMask"), structure = Flag("AB_BelowStructure"),
            belowThings = Flag("AB_BelowThings");
        var results = new Dictionary<string, object>();

        // Floor changes on +1, one cell inside a section corner: the west and south sections are reached only by the
        // depth shade's reach flags.
        IntVec3 corner = OpenCorner(map, bands, tg);
        if (corner.IsValid)
        {
            IntVec3 cell = corner + new IntVec3(1, 0, 1);
            IntVec3 west = cell + new IntVec3(-Section.Size, 0, 0), south = cell + new IntVec3(0, 0, -Section.Size);
            TerrainDef was = tg.TerrainAt(cell);
            TerrainDef other = DefDatabase<TerrainDef>.GetNamedSilentFail("TileSandstone") ?? DefDatabase<TerrainDef>.GetNamedSilentFail("MetalTile");
            ColorDef paint = DefDatabase<ColorDef>.AllDefsListForReading.FirstOrDefault();
            bool Reached() => (map.mapDrawer.SectionAt(west).dirtyFlags & (depthShade | shadowMask)) != 0
                || (map.mapDrawer.SectionAt(south).dirtyFlags & (depthShade | shadowMask)) != 0;
            var reached = new Dictionary<string, bool>();
            try
            {
                results["soil on open air"] = DirtyCount(map, () => tg.SetTerrain(cell, TerrainDefOf.Soil));
                reached["soil on open air"] = Reached();
                results["floor laid on soil"] = DirtyCount(map, () => tg.SetTerrain(cell, TerrainDefOf.WoodPlankFloor));
                reached["floor laid on soil"] = Reached();
                if (other != null)
                {
                    results["floor swapped"] = DirtyCount(map, () => tg.SetTerrain(cell, other));
                    reached["floor swapped"] = Reached();
                }
                if (paint != null)
                {
                    results["floor painted"] = DirtyCount(map, () => tg.SetTerrainColor(cell, paint));
                    reached["floor painted"] = Reached();
                }
                if (ModsConfig.BiotechActive)
                {
                    results["floor polluted"] = DirtyCount(map, () => map.pollutionGrid.SetPolluted(cell, true));
                    reached["floor polluted"] = Reached();
                    map.pollutionGrid.SetPolluted(cell, false);
                }
                results["snow past 0.4 on the floor"] = DirtyCount(map, () => map.snowGrid.SetDepth(cell, 0.6f));
                reached["snow past 0.4 on the floor"] = Reached();
                map.snowGrid.SetDepth(cell, 0f);
                results["floor opened"] = DirtyCount(map, () => tg.SetTerrain(cell, was));
                reached["floor opened"] = Reached();
            }
            finally
            {
                tg.SetTerrain(cell, was);
                Flush(map);
            }
            c.Event("perf-reach", new { cell = cell.ToString(), reached });
            bool solidFlips = reached["soil on open air"] && reached["floor laid on soil"] && reached["floor opened"];
            bool quiet = reached.Where(kv => kv.Key != "soil on open air" && kv.Key != "floor laid on soil" && kv.Key != "floor opened").All(kv => !kv.Value);
            Check(c, "an upper-floor change the reach layers do not read (floor swap, paint, pollution, snow) sends no reach flags; opening, closing and laying a floor still do",
                solidFlips && quiet, reached);
        }
        else
            Check(c, "an open section corner on +1 exists for the reach checks", false);

        // A thing and a building on the ground under open air: the floor above's cap, depth shade, root fill and
        // lower sun shadows read only the building.
        IntVec3 g = new IntVec3(origin.x + 8, 0, origin.z + 9);
        IntVec3 above = Up(map, g);
        SectionLayer Layer(Type t) => map.mapDrawer.SectionAt(above).GetLayer(t);
        bool Hit(Type t) => (Layer(t).relevantChangeTypes & map.mapDrawer.SectionAt(above).dirtyFlags) != 0;
        Type[] reads = { typeof(SectionLayer_ABMountainCap), typeof(SectionLayer_ABDepthShade), typeof(SectionLayer_ABRockRootFill), typeof(SectionLayer_ABBelowShadows) };
        Thing item = null, wall = null;
        try
        {
            Thing steel = ThingMaker.MakeThing(ThingDefOf.Steel);
            steel.stackCount = 20;
            results["item spawned below"] = DirtyCount(map, () => item = GenSpawn.Spawn(steel, g, map));
            var itemHits = reads.ToDictionary(t => t.Name, Hit);
            bool belowView = Hit(typeof(SectionLayer_ABBelowV2));
            results["item removed below"] = DirtyCount(map, () => item.Destroy());
            item = null;
            results["wall built below"] = DirtyCount(map, () => wall = GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.Steel), g, map));
            var wallHits = reads.ToDictionary(t => t.Name, Hit);
            c.Event("perf-below-item", new { cell = g.ToString(), above = above.ToString(), itemHits, belowView, wallHits });
            Check(c, "an item below dirties the view of it but not the cap, depth shade, root fill or lower sun shadows above",
                belowView && itemHits.Values.All(v => !v), new { itemHits, belowView });
            Check(c, "a building below still dirties the cap, depth shade, root fill and lower sun shadows above", wallHits.Values.All(v => v), wallHits);
        }
        finally
        {
            if (item != null && item.Spawned) item.Destroy();
            if (wall != null && wall.Spawned) wall.Destroy();
            Flush(map);
        }

        // Mining one rock inside a mountain under +1 mass: the cap's rock there stays the same.
        IntVec3 rockAt = IntVec3.Invalid;
        CellRect groundBand = bands.RectOfBand(bands.surfaceBand);
        foreach (IntVec3 x in groundBand.ContractedBy(2))
        {
            Building ed = x.GetEdifice(map);
            if (ed == null || !ed.def.mineable || ed.def.building == null || ed.def.building.isResourceRock || ed.def.building.naturalTerrain == null)
                continue;
            IntVec3 up = Up(map, x);
            int lx = up.x % Section.Size, lz = up.z % Section.Size;
            if (!(lx <= 1 || lx >= Section.Size - 2 || lz <= 1 || lz >= Section.Size - 2) || bands.InGutter(up) || map.fogGrid.IsFogged(up))
                continue;
            if (GenAdj.AdjacentCells.All(d => (x + d).GetEdifice(map)?.def == ed.def)
                && CellRect.CenteredOn(up, 1).Cells.All(y => tg.TerrainAt(y) == ABDefOf.AB_MountainTop && y.GetEdifice(map) == null))
            {
                rockAt = x;
                break;
            }
        }
        // A map with no such rock (an unpinned DLC world) gets one built: a 3x3 of granite on open ground under a 3x3
        // of mass on +1, near a section edge. Removed after.
        var builtRocks = new List<Thing>();
        var builtTerrain = new List<(IntVec3 at, TerrainDef def)>();
        if (!rockAt.IsValid)
        {
            foreach (IntVec3 x in groundBand.ContractedBy(3))
            {
                IntVec3 up = Up(map, x);
                int lx = up.x % Section.Size, lz = up.z % Section.Size;
                if (!(lx <= 1 || lx >= Section.Size - 2 || lz <= 1 || lz >= Section.Size - 2) || !up.InBounds(map)
                    || CellRect.CenteredOn(up, 1).Cells.Any(y => !y.InBounds(map) || bands.InGutter(y) || y.GetEdifice(map) != null)
                    || CellRect.CenteredOn(x, 1).Cells.Any(y => y.GetEdifice(map) != null || map.fogGrid.IsFogged(y)))
                    continue;
                foreach (IntVec3 y in CellRect.CenteredOn(up, 1))
                {
                    builtTerrain.Add((y, tg.TerrainAt(y)));
                    tg.SetTerrain(y, ABDefOf.AB_MountainTop);
                    map.fogGrid.Unfog(y);
                }
                foreach (IntVec3 y in CellRect.CenteredOn(x, 1))
                    builtRocks.Add(GenSpawn.Spawn(ThingDefOf.Granite, y, map, WipeMode.Vanish));
                map.roofCollapseBuffer.Clear();
                Flush(map);
                rockAt = x;
                break;
            }
        }
        if (rockAt.IsValid)
        {
            Building rock = rockAt.GetEdifice(map);
            ThingDef def = rock.def;
            TerrainDef groundWas = tg.TerrainAt(rockAt);
            IntVec3 up = Up(map, rockAt);
            var capRock = AccessTools.Method(typeof(SectionLayer_ABMountainCap), "CapRockAt");
            ThingDef before = (ThingDef)capRock.Invoke(null, new object[] { map, up, bands.Slot });
            try
            {
                results["rock mined below mass"] = DirtyCount(map, () => rock.DeSpawn());
                var upSecs = SectionsOf(map, up, 2).Select(x => map.mapDrawer.SectionAt(x)).Distinct().ToList();
                ulong shadeFlags = upSecs.Aggregate(0UL, (a, s) => a | (s.dirtyFlags & depthShade));
                ThingDef after = (ThingDef)capRock.Invoke(null, new object[] { map, up, bands.Slot });
                c.Event("perf-mining", new { rock = rockAt.ToString(), built = builtRocks.Count > 0, def = def.defName, up = up.ToString(), before = before?.defName,
                    after = after?.defName, upSections = upSecs.Count, shadeFlags });
                Check(c, "mining a rock that leaves the cap's rock the same dirties no cap-rock box on the floor above",
                    before == after && shadeFlags == 0, new { before = before?.defName, after = after?.defName, shadeFlags });

                // The same under fogged mass whose rock the cap never drew (no rock recorded): no box either.
                GenSpawn.Spawn(def, rockAt, map, WipeMode.Vanish);
                tg.SetTerrain(rockAt, groundWas);
                map.roofCollapseBuffer.Clear();
                Flush(map);
                CellRect fogRect = CellRect.CenteredOn(up, 2).ClipInsideMap(map);
                var unfogged = fogRect.Cells.Where(x => !map.fogGrid.IsFogged(x)).ToList();
                map.fogGrid.Refog(fogRect);
                Building hidden = rockAt.GetEdifice(map);
                object memo = AccessTools.Field(bands.GetType(), "capMemo")?.GetValue(bands);
                ushort[] lastRock = memo == null ? null : AccessTools.Field(memo.GetType(), "lastRock")?.GetValue(memo) as ushort[];
                results["rock mined below fogged mass"] = DirtyCount(map, () =>
                {
                    if (lastRock != null)
                        foreach (IntVec3 y in CellRect.CenteredOn(up, 1))
                            lastRock[y.z * map.Size.x + y.x] = 0;
                    hidden.DeSpawn();
                });
                ulong fogFlags = upSecs.Aggregate(0UL, (a, s) => a | (s.dirtyFlags & depthShade));
                foreach (IntVec3 y in unfogged)
                    map.fogGrid.Unfog(y);
                Flush(map);
                // A real change: a different rock where the mined one stood.
                ThingDef otherRock = new[] { "Marble", "Limestone", "Slate", "Sandstone", "Granite" }
                    .Select(n => DefDatabase<ThingDef>.GetNamedSilentFail(n)).First(d => d != null && d != def);
                Thing swapped = null;
                results["other rock built below mass"] = DirtyCount(map, () => swapped = GenSpawn.Spawn(otherRock, rockAt, map, WipeMode.Vanish));
                ulong swapFlags = upSecs.Aggregate(0UL, (a, s) => a | (s.dirtyFlags & depthShade));
                if (swapped != null && swapped.Spawned)
                {
                    ((Building)swapped).canChangeTerrainOnDestroyed = false;
                    swapped.Destroy(DestroyMode.Vanish);
                }
                c.Event("perf-mining-unknown", new { memo = memo != null, lastRock = lastRock != null, fogFlags, otherRock = otherRock.defName, swapFlags });
                Check(c, "mining under fogged mass the cap never drew sends no cap-rock box, and a real rock change still does",
                    lastRock != null && fogFlags == 0 && swapFlags != 0, new { fogFlags, swapFlags, lastRock = lastRock != null });
            }
            finally
            {
                if (!rock.Spawned)
                    GenSpawn.Spawn(def, rockAt, map, WipeMode.Vanish);
                tg.SetTerrain(rockAt, groundWas);
                if (builtRocks.Count > 0)
                {
                    foreach (IntVec3 y in CellRect.CenteredOn(rockAt, 1))
                    {
                        Building b = y.GetEdifice(map);
                        if (b != null && b.def == ThingDefOf.Granite)
                        {
                            b.canChangeTerrainOnDestroyed = false;
                            b.Destroy(DestroyMode.Vanish);
                        }
                    }
                    foreach (var (at, was) in builtTerrain)
                        tg.SetTerrain(at, was);
                }
                map.roofCollapseBuffer.Clear();
                Flush(map);
            }
        }
        else
            Check(c, "a rock inside a mountain under +1 mass near a section edge exists", false);

        c.Event("perf-dirty-counts", results);
    }

    static void Sand(Context c, Map map, ABBandMap bands)
    {
        if (!ModsConfig.OdysseyActive)
        {
            c.Event("sand-skipped", new { reason = "Odyssey is not active" });
            return;
        }
        CellRect b = Block(2);
        IntVec3 rim = Up(map, new IntVec3(b.CenterCell.x, 0, b.maxZ));
        foreach (IntVec3 x in b.ExpandedBy(2))
            map.sandGrid.SetDepth(Up(map, x), 0.8f);
        float depth = map.sandGrid.GetDepth(rim);
        Type capSand = ModType("SectionLayer_ABCapSand");
        int capAlpha = -1;
        if (capSand != null)
            foreach (LayerSubMesh s in Subs(map, rim, capSand, true))
                for (int i = 0; i < s.verts.Count && i < s.colors.Count; i++)
                    if (Mathf.Abs(s.verts[i].x - (rim.x + 0.5f)) < 0.01f && Mathf.Abs(s.verts[i].z - (rim.z + 0.5f)) < 0.01f)
                        capAlpha = Mathf.Max(capAlpha, s.colors[i].a);
        // Vanilla's sand mesh: 9 vertices per cell, x outer, z inner over the clipped section rect.
        Section sec = map.mapDrawer.SectionAt(rim);
        SectionLayer vanilla = sec.GetLayer(typeof(SectionLayer_Sand));
        vanilla.Regenerate();
        LayerSubMesh vs = vanilla.subMeshes.FirstOrDefault(s => s.material == MatBases.Sand);
        CellRect sr = new CellRect(sec.botLeft.x, sec.botLeft.z, 17, 17);
        sr.ClipInsideMap(map);
        int idx = ((rim.x - sr.minX) * sr.Height + (rim.z - sr.minZ)) * 9 + 8;
        int vanillaAlpha = vs != null && idx < vs.colors.Count ? vs.colors[idx].a : -1;
        c.Event("sand", new { rim = rim.ToString(), depth, capAlpha, vanillaAlpha, terrain = map.terrainGrid.TerrainAt(rim)?.defName });
        Check(c, "sand on a mass rim cell is drawn over the cap and not twice", depth > 0.5f && capAlpha > 100 && vanillaAlpha == 0,
            new { depth, capAlpha, vanillaAlpha });
    }

    public override void AfterReload(Context c)
    {
        if (c.Parameter("media", "0") != "1" || !origin.IsValid)
            return;
        Map map = c.Map;
        string tag = c.Parameter("shotTag", "");
        int upper = ABBands.CompOf(map).bandCount - 1 - ABBands.CompOf(map).surfaceBand;
        var shots = new List<RimShots.Shot>();
        void Add(string name, IntVec3 centre, float size, Action pre = null) =>
            shots.Add(new RimShots.Shot { centre = centre, size = size, name = name + tag, pre = pre });
        IntVec3 gardenUp = Up(map, new IntVec3(origin.x + W / 2, 0, origin.z + H / 2));
        float? dim = DimField?.GetValue(ABMod.Settings) as float?;
        void Hour(int h)
        {
            int now = GenLocalDate.HourOfDay(map);
            Find.TickManager.gameStartAbsTick += ((h - now + 24) % 24) * GenDate.TicksPerHour;
        }
        string only = c.Parameter("shots", "");
        if (only == "" || only.Contains("garden"))
        {
            Add("garden-noon", gardenUp, 9f);
            Add("garden-night", gardenUp, 9f, () => Hour(0));
        }
        if (only == "" || only.Contains("dim"))
        {
            Add("dim-0", gardenUp, 9f, () => { Hour(12); SetDim(0f); });
            Add("dim-default", gardenUp, 9f, () => SetDim(0.12f));
            Add("dim-high", gardenUp, 9f, () => SetDim(0.4f));
        }
        if (only == "" || only.Contains("wide"))
            Add("repro-wide", new IntVec3(95, 0, 280), 20f, () => { Hour(12); if (dim.HasValue) SetDim(dim.Value); });
        if (upper >= 2 && (only == "" || only.Contains("two")))
            Add("two-floor", Up(map, new IntVec3(origin.x + W / 2, 0, origin.z + H / 2), 2), 9f, () => { Hour(12); if (dim.HasValue) SetDim(dim.Value); });
        if (upper >= 2 && (only == "" || only.Contains("pfcap")))
            Add("p2-over-cap", Up(map, Block(2).CenterCell, 2), 6f, () => { Hour(12); if (dim.HasValue) SetDim(dim.Value); });
        if (ModsConfig.BiotechActive && (only == "" || only.Contains("poll")))
        {
            // A polluted mountain-top rim on +1, drawn with the regeneration shortcuts off and on (the map is not pinned
            // with DLCs, so builds cannot be compared on it).
            void Redraw(bool on)
            {
                SetPerfSwitches(on);
                map.mapDrawer.RegenerateEverythingNow();
            }
            Add("poll-rim-off", Up(map, Block(2).CenterCell), 5f, () =>
            {
                Hour(12);
                if (dim.HasValue) SetDim(dim.Value);
                foreach (IntVec3 x in Block(2).ExpandedBy(3)) map.pollutionGrid.SetPolluted(Up(map, x), true);
                Redraw(false);
            });
            Add("poll-rim-on", Up(map, Block(2).CenterCell), 5f, () => Redraw(true));
            if (upper >= 2)
            {
                Add("poll-p2-off", Up(map, Block(2).CenterCell, 2), 5f, () => Redraw(false));
                Add("poll-p2-on", Up(map, Block(2).CenterCell, 2), 5f, () => Redraw(true));
            }
        }
        if (upper >= 2 && (only == "" || only.Contains("r2")))
        {
            // The ground wall's 09:00 shadow next to floor +1's floor block, from +2 and from +1.
            IntVec3 wallScene = Block(3).CenterCell + new IntVec3(1, 0, 0);
            Add("p2-wall-h9", Up(map, wallScene, 2), 5f, () => { Hour(9); if (dim.HasValue) SetDim(dim.Value); });
            Add("p1-wall-h9", Up(map, wallScene, 1), 5f, () => Hour(9));
            // Snow 1.0 everywhere: floor +1's mass block from +2, then wide from +2 at noon and at 07:00.
            Add("p2-snow-mass", Up(map, Block(2).CenterCell, 2), 4.5f, () =>
            {
                Hour(12);
                foreach (IntVec3 x in map.AllCells) map.snowGrid.SetDepth(x, 1f);
            });
            IntVec3 wide2 = new IntVec3(95, 0, 280 + ABBands.CompOf(map).Slot);
            Add("p2-wide-snow-noon", wide2, 20f, () =>
            {
                foreach (IntVec3 x in ABBands.CompOf(map).RectOfBand(ABBands.CompOf(map).surfaceBand + 2))
                    if (map.fogGrid.IsFogged(x)) map.fogGrid.Unfog(x);
            });
            Add("p2-wide-snow-h7", wide2, 20f, () => Hour(7));
        }
        if (ModsConfig.OdysseyActive && (only == "" || only.Contains("sand")))
            Add("sand", Up(map, Block(2).CenterCell), 4f, () =>
            {
                foreach (IntVec3 x in Block(2).ExpandedBy(2))
                    map.sandGrid.SetDepth(Up(map, x), 0.8f);
            });
        if (only == "" || only.Contains("snow"))
            Add("rim-north-snow10", new IntVec3(91, 0, 275), 4.5f, () =>
            {
                Hour(12);
                foreach (IntVec3 x in map.AllCells) map.snowGrid.SetDepth(x, 1f);
            });
        if (only.Contains("rockmine"))
        {
            // Bug 2 of the #131 review: rocks on a built rooftop 1-2 cells inside a section, a wall top strip across
            // the edge. The second shot mines the rocks; the wall top must lose their shade.
            TerrainGrid tg = map.terrainGrid;
            IntVec3 corner = OpenCorner(map, ABBands.CompOf(map), tg);
            var rocks = new List<Thing>();
            if (corner.IsValid)
            {
                IntVec3 view = new IntVec3(corner.x, 0, corner.z + 3);
                Add("rockmine-rock", view, 5f, () =>
                {
                    for (int z = corner.z + 1; z <= corner.z + 5; z++)
                    {
                        for (int x = corner.x - 2; x < corner.x; x++)
                            tg.SetTerrain(new IntVec3(x, 0, z), ABDefOf.AB_WallTop);
                        for (int x = corner.x; x <= corner.x + 3; x++)
                            tg.SetTerrain(new IntVec3(x, 0, z), ABDefOf.AB_RoofSurface);
                        for (int x = corner.x + 1; x <= corner.x + 2; x++)
                            rocks.Add(GenSpawn.Spawn(ThingDefOf.MineableSteel, new IntVec3(x, 0, z), map));
                    }
                    map.roofCollapseBuffer.Clear();
                });
                Add("rockmine-mined", view, 5f, () =>
                {
                    foreach (Thing r in rocks)
                        if (!r.Destroyed && r is Mineable m)
                            m.DestroyMined(null);
                    foreach (Thing t in CellRect.FromLimits(corner.x, corner.z, corner.x + 3, corner.z + 6).Cells
                        .SelectMany(x => x.GetThingList(map).ToList()).Where(t => t.def.category == ThingCategory.Item).ToList())
                        t.Destroy(DestroyMode.Vanish);
                });
            }
        }
        RimShots.Run(c, shots);
    }

    public override void Teardown(Context c) => RimShots.Stop();
}

// The #131 review (PR #135): the rock root fill failing for real. Uses MountainRimFixture (same host config and
// contract).
//
//   aasb.root-fill-break  A test hook makes the root fill's next regeneration throw. Steps 1a-1e stage an exposed rock
//                         under a thick roof on +1, so the section's lower lighting changes when the root fill breaks:
//                         1a. while the rock's section updates as in play, with only the root fill layer dirty;
//                         1b. in another section updated from inside the rock section's update;
//                         1c. in the rock section updated again from inside its own update (from another layer);
//                         1d. as 1b, with another mod's finalizer on Section.TryUpdate throwing as the inner update ends;
//                         1e. while the rock section, out of view, regenerates its dirty layers as it draws.
//                         After each, the map updates and draws once as in play: the rock's lighting must have changed,
//                         every root fill reader in its section must match a fresh rebuild, and every rim cell must have
//                         the cap's rock field. 1b-1d also check that Break ran inside both updates and that the outer
//                         section came out holding the root fill flags. Then the root fill throws:
//                         2. while the map's sections are built from scratch;
//                         3. on the other map;
//                         4. in a section of this map that holds no rim cell;
//                         and every rim cell must have the cap's field after the next update. Errors are captured
//                         across the whole case: exactly one per forced failure, each the original error with its
//                         details. rwtf counts every error, so it reports these as unexpected.
public sealed class RootFillBreakScenario : Rwtf.Scenario
{
    public override string Id => "aasb.root-fill-break";
    public override string Intent => "A real root fill failure leaves every rim cell with the cap's rock field, and logs only the original error";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override FixtureProvider Fixture => new MountainRimFixture();
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };

    static bool checks = true;

    static void Check(Context c, string name, bool ok, object detail = null)
    {
        if (checks)
            c.Check(name, ok, detail);
        else
            c.Event("check-skipped", new { name, ok, detail });
    }

    static readonly List<string> errors = new List<string>();

    static void OnLog(string text, string stack, LogType type)
    {
        if (type == LogType.Error || type == LogType.Exception || type == LogType.Assert)
            lock (errors)
                errors.Add(text ?? "");
    }

    static string Short(string e) => e.Length > 300 ? e.Substring(0, 300) : e;

    static Section nestInner, throwOn;
    static bool nestCaught;
    static string[] caughtTrace;
    static Section[] breakStack;
    static readonly Exception marker = new InvalidOperationException("test finalizer fault");

    /// <summary>The next root fill regeneration first updates nestInner, catching the test finalizer's fault.</summary>
    static void NestPrefix()
    {
        Section inner = nestInner;
        nestInner = null;
        try { inner?.TryUpdate(inner.CellRect); }
        catch (Exception e) when (e == marker)
        {
            nestCaught = true;
            caughtTrace = (e.StackTrace ?? "").Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0).Take(3).ToArray();
        }
    }

    static Harmony tryUpdateHarmony;

    public override void Teardown(Context c)
    {
        tryUpdateHarmony?.UnpatchAll(tryUpdateHarmony.Id);
        tryUpdateHarmony = null;
    }

    static FieldInfo stackDepth;
    static int depthInLayer;

    /// <summary>A prefix on the lower shadows' Regenerate: how many section updates are running.</summary>
    static void DepthInLayer() => depthInLayer = stackDepth != null ? (int)stackDepth.GetValue(null) : -1;

    /// <summary>Another mod's finalizer on Section.TryUpdate that throws when throwOn's update ends.</summary>
    static void ThrowFinalizer(Section __instance)
    {
        if (__instance == throwOn && !nestCaught)
            throw marker;
    }

    static Section boundsOuter;

    /// <summary>After boundsOuter's update has run its layers, while it still runs: dirties its root fill and updates the
    /// same section again, from its lower shadows' RefreshSubMeshBounds.</summary>
    static void BoundsPostfix(MapDrawLayer __instance)
    {
        Section s = boundsOuter;
        if (s == null || __instance != s.GetLayer(typeof(SectionLayer_ABBelowShadows)))
            return;
        boundsOuter = null;
        s.GetLayer(typeof(SectionLayer_ABRockRootFill)).Dirty = true;
        s.TryUpdate(s.CellRect);
    }

    /// <summary>Records the sections with an update running when Break first runs.</summary>
    static void BreakPrefix()
    {
        if (breakStack != null)
            return;
        Type t = typeof(SectionLayer_ABRockRootFill).Assembly.GetType("AsAboveSoBelow.ABSectionUpdate");
        var active = t == null ? null : AccessTools.Field(t, "active")?.GetValue(null) as Section[];
        object depth = t == null ? null : AccessTools.Field(t, "depth")?.GetValue(null);
        breakStack = active != null && depth is int d ? active.Take(d).ToArray() : new Section[0];
    }

    public override void Assert(Context c)
    {
        checks = c.Parameter("checks", "1") != "0";
        Map map = c.Map;
        var bands = ABBands.CompOf(map);
        Type rootT = typeof(SectionLayer_ABRockRootFill);
        FieldInfo hook = AccessTools.Field(rootT, "FailForTest");
        FieldInfo broken = AccessTools.Field(rootT, "broken");
        FieldInfo sectionsF = AccessTools.Field(typeof(MapDrawer), "sections");
        Map other = Find.Maps.FirstOrDefault(m => m != map);
        FloorAboveScenario.Flush(map);
        var rims = FloorAboveScenario.RimCells(map, bands, true);
        IntVec3 cell = rims.Where(x => FloorAboveScenario.RootDrawsAt(map, x) && !FloorAboveScenario.CapFieldAt(map, x))
            .DefaultIfEmpty(IntVec3.Invalid).First();
        var rimSections = new HashSet<Section>(rims.Select(x => map.mapDrawer.SectionAt(x)));
        Section quiet = ((Section[,])sectionsF.GetValue(map.mapDrawer)).Cast<Section>().FirstOrDefault(x => !rimSections.Contains(x));
        IntVec3 pos = cell.IsValid ? FloorAboveScenario.RockSpot(map, bands, x => map.mapDrawer.SectionAt(x) == map.mapDrawer.SectionAt(cell)) : IntVec3.Invalid;
        c.Event("root-fill-break-setup", new { hook = hook != null, rims = rims.Count, cell = cell.ToString(), rock = pos.ToString(), other = other?.uniqueID, quiet = quiet?.CellRect.ToString() });
        if (hook == null || !cell.IsValid || !pos.IsValid || other == null || quiet == null)
        {
            Check(c, "the root fill has a test fault hook, and a rim cell, room for a rock on +1, a second map and a section with no rim cell exist", false,
                new { hook = hook != null, cell = cell.ToString(), rock = pos.ToString(), other = other != null, quiet = quiet != null });
            return;
        }
        bool Original(string e) => e.Contains("Rock root fill failed") && e.Contains("test fault in the rock root fill");
        void Restore()
        {
            hook.SetValue(null, 0);
            broken.SetValue(null, false);
            AccessTools.Method(rootT, "RootFillChanged")?.Invoke(null, new object[] { null });
            map.mapDrawer.RegenerateEverythingNow();
            FloorAboveScenario.Flush(map);
            if (sectionsF.GetValue(other.mapDrawer) != null)
                FloorAboveScenario.Flush(other);
        }
        // Dirties only the root fill layer of a section, with a flag only the lower sun shadows also list, and updates it.
        void FailIn(Section s, CellRect view)
        {
            hook.SetValue(null, 1);
            s.GetLayer(rootT).Dirty = true;
            // TryUpdate returns at once on no flags. Only the lower shadows list AB_ShadowMask, so the cap stays clean.
            s.dirtyFlags |= (ulong)ABDefOf.AB_ShadowMask;
            s.TryUpdate(view);
        }
        List<string> Gaps() => rims.Where(x => !FloorAboveScenario.CapFieldAt(map, x)).Select(x => x.ToString()).ToList();
        int forced = 0;
        var results = new List<object>();
        FieldInfo nestHook = AccessTools.Field(rootT, "NestedUpdateForTest");
        Harmony harmony = null;
        // Stages the rock, fails the root fill with fail(section of the rock), then updates and draws the map once
        // as in play. The rock's lighting must have changed, and every root fill reader in its section must match a
        // fresh rebuild.
        void RockStep(string step, string name, Func<Section, (object detail, bool ok)> fail)
        {
            Action undo = FloorAboveScenario.StageRock(map, pos);
            Section sec = map.mapDrawer.SectionAt(pos);
            try
            {
                FloorAboveScenario.Flush(map);
                sec.RegenerateAllLayers();
                string litBefore = FloorAboveScenario.LightAlphas(sec);
                bool capDirtyBefore = sec.GetLayer(typeof(SectionLayer_ABMountainCap)).Dirty;
                bool lightDirtyBefore = sec.GetLayer(typeof(SectionLayer_ABBelowLighting)).Dirty;
                forced++;
                var (extra, extraOk) = fail(sec);
                FloorAboveScenario.UpdateAndDraw(map, new[] { pos, cell });
                string litAfter = FloorAboveScenario.LightAlphas(sec);
                var stale = FloorAboveScenario.StaleReaders(new[] { sec });
                var gaps = Gaps();
                bool field = FloorAboveScenario.CapFieldAt(map, cell);
                bool isBroken = (bool)broken.GetValue(null), litChanged = litAfter != litBefore;
                results.Add(new { step, section = sec.CellRect.ToString(), rock = pos.ToString(), hasRim = sec == map.mapDrawer.SectionAt(cell),
                    broken = isBroken, capDirtyBefore, lightDirtyBefore, lit = litBefore != null, litChanged, stale, gaps = gaps.Count, field, extra });
                Check(c, name, isBroken && !capDirtyBefore && !lightDirtyBefore && litBefore != null && litChanged && stale.Count == 0 && gaps.Count == 0 && field && extraOk,
                    new { capDirtyBefore, lightDirtyBefore, lit = litBefore != null, litChanged, stale, gaps = gaps.Count, field, extra });
            }
            finally { undo(); }
            Restore();
        }
        Section OtherSection(Section sec) => map.mapDrawer.SectionAt(IntVec3.Zero) != sec ? map.mapDrawer.SectionAt(IntVec3.Zero)
            : map.mapDrawer.SectionAt(new IntVec3(map.Size.x - 1, 0, 0));
        // Fails the root fill in inner's update, run from inside the root fill of sec's update: through the hook, or
        // through a Harmony prefix on a DLL without it or when a test finalizer must throw (its fault is caught
        // there). The outer section must come out holding the root fill flags, and Break must have run with sec's
        // update outermost and inner's innermost.
        (object, bool) Nested(Section sec, Section inner, bool throwing)
        {
            if (inner != sec)
            {
                inner.GetLayer(rootT).Dirty = true;
                inner.dirtyFlags |= (ulong)ABDefOf.AB_ShadowMask;
            }
            bool viaHook = nestHook != null && !throwing;
            breakStack = null;
            nestCaught = false;
            caughtTrace = null;
            throwOn = throwing ? inner : null;
            harmony = harmony ?? new Harmony("aasb.test.root-fill-nested");
            harmony.Patch(AccessTools.Method(rootT, "Break"), prefix: new HarmonyMethod(typeof(RootFillBreakScenario), nameof(BreakPrefix)));
            if (throwing && tryUpdateHarmony == null)
            {
                // Patched once and left on until Teardown (it does nothing while throwOn is null). A patch and unpatch
                // of Section.TryUpdate early in Assert has made later updates skip every patch on it, ours included,
                // until the next patch (#139); not unpatching keeps the case clear of that.
                tryUpdateHarmony = new Harmony("aasb.test.root-fill-tryupdate");
                tryUpdateHarmony.Patch(AccessTools.Method(typeof(Section), nameof(Section.TryUpdate)),
                    finalizer: new HarmonyMethod(typeof(RootFillBreakScenario), nameof(ThrowFinalizer)) { priority = Priority.Last });
            }
            bool same = inner == sec;
            string via;
            if (same)
            {
                // A layer's own Regenerate can't be re-entered, so the second update comes from another layer once
                // the first has run its layers, and the root fill fails only in the second.
                via = "bounds";
                boundsOuter = sec;
                harmony.Patch(AccessTools.DeclaredMethod(typeof(SectionLayer_ABBelowShadows), "RefreshSubMeshBounds"), postfix: new HarmonyMethod(typeof(RootFillBreakScenario), nameof(BoundsPostfix)));
            }
            else if (viaHook)
            {
                via = "hook";
                nestHook.SetValue(null, inner);
            }
            else
            {
                via = "harmony";
                nestInner = inner;
                harmony.Patch(AccessTools.Method(rootT, "RegenerateGeometry"), prefix: new HarmonyMethod(typeof(RootFillBreakScenario), nameof(NestPrefix)));
            }
            ulong outerAfter;
            try
            {
                if (same)
                {
                    hook.SetValue(null, 1);
                    sec.dirtyFlags |= (ulong)ABDefOf.AB_ShadowMask;
                    sec.TryUpdate(sec.CellRect);
                }
                else
                    FailIn(sec, sec.CellRect);
                outerAfter = sec.dirtyFlags;
            }
            finally
            {
                nestHook?.SetValue(null, null);
                nestInner = null;
                boundsOuter = null;
                throwOn = null;
                // Only this case's Break, RegenerateGeometry and RefreshSubMeshBounds patches; never TryUpdate.
                harmony.UnpatchAll(harmony.Id);
            }
            sec.DrawSection();
            ulong rootFlags = (ulong)ABDefOf.AB_BelowStructure | (ulong)ABDefOf.AB_BelowThings;
            bool outerKept = (outerAfter & rootFlags) == rootFlags;
            var stack = breakStack ?? new Section[0];
            bool nested = stack.Length >= 2 && stack[0] == sec && stack[stack.Length - 1] == inner;
            return (new { via, inner = inner.CellRect.ToString(), same, depthAtBreak = stack.Length, nested,
                outerFlags = outerAfter, outerKept, throwing, caught = nestCaught, trace = caughtTrace }, nested && outerKept && (!throwing || nestCaught));
        }
        // The update stack skips a clean section (TryUpdate runs no layer there): our prefix pushes no frame for it and
        // one for a dirty section, and the finalizer pops it. Called directly: a clean update runs no layer to watch
        // from, and a test patch and unpatch on TryUpdate here has dropped every patch on it for later steps (#139).
        Type updT = typeof(SectionLayer_ABRockRootFill).Assembly.GetType("AsAboveSoBelow.ABSectionUpdate");
        FieldInfo depthF = updT == null ? null : AccessTools.Field(updT, "depth");
        MethodInfo prefixM = updT == null ? null : AccessTools.Method(updT, "Prefix"), finalizerM = updT == null ? null : AccessTools.Method(updT, "Finalizer");
        int Depth() => depthF != null ? (int)depthF.GetValue(null) : -1;
        int cleanDepth = -2, dirtyDepth = -2, depthAfter = -2;
        if (prefixM != null && finalizerM != null && finalizerM.GetParameters().Select(q => q.ParameterType).SequenceEqual(new[] { typeof(Section), typeof(int).MakeByRefType() }))
        {
            FloorAboveScenario.Flush(map);
            ulong flagsWere = quiet.dirtyFlags;
            foreach (bool dirty in new[] { false, true })
            {
                quiet.dirtyFlags = dirty ? (ulong)ABDefOf.AB_ShadowMask : 0UL;
                var args = new object[] { quiet, null };
                prefixM.Invoke(null, args);
                if (dirty)
                    dirtyDepth = Depth();
                else
                    cleanDepth = Depth();
                finalizerM.Invoke(null, new object[] { quiet, args[1] });
            }
            quiet.dirtyFlags = flagsWere;
            depthAfter = Depth();
        }
        c.Event("update-depth", new { cleanDepth, dirtyDepth, depthAfter });
        Check(c, "updating a clean section pushes no update frame, a dirty one pushes one, and none is left after",
            cleanDepth == 0 && dirtyDepth == 1 && depthAfter == 0, new { cleanDepth, dirtyDepth, depthAfter });

        lock (errors)
            errors.Clear();
        Application.logMessageReceivedThreaded += OnLog;
        try
        {
            // 1a. A section while it updates, holding an exposed rock the lower lighting lights as an open edge, and
            // the rim cell when there is room for the rock there. Only the root fill is dirty, so the section's lighting
            // and cap don't run in this update; they must still match a fresh rebuild after the next one.
            RockStep("update", "a root fill failure while only its own layer updates leaves that section's lighting and cap matching a fresh rebuild after the next update, and every rim cell with the cap's field",
                sec =>
                {
                    FailIn(sec, sec.CellRect);
                    sec.DrawSection();
                    return (null, true);
                });

            // 1b. The same, but the failure comes in another section's update run from inside this one's, so the
            // flags for this section are set while two updates are running.
            RockStep("nested update", "a root fill failure in a section updated from inside another section's update leaves the outer section's flags held and its lighting and cap matching a fresh rebuild after the next update",
                sec => Nested(sec, OtherSection(sec), false));

            // 1c. The same section updated again from inside its own update.
            RockStep("nested same section", "a root fill failure in a section updated again from inside its own update leaves its flags held and its lighting and cap matching a fresh rebuild after the next update",
                sec => Nested(sec, sec, false));

            // 1d. As 1b, with another mod's finalizer on Section.TryUpdate throwing when the inner update ends, so
            // Harmony runs the finalizers again.
            RockStep("nested, throwing finalizer", "a root fill failure in a nested update whose later finalizer throws leaves the outer section's flags held and its lighting and cap matching a fresh rebuild after the next update",
                sec => Nested(sec, OtherSection(sec), true));

            // 1e. The root fill dirty in a section out of view, so the update leaves it, and the failure comes when
            // the section draws and regenerates its dirty layers, outside any update.
            RockStep("draw", "a root fill failure while a section out of view regenerates its dirty layers as it draws leaves its lighting and cap matching a fresh rebuild after the next update",
                sec =>
                {
                    FailIn(sec, new CellRect(-100, -100, 1, 1));
                    bool leftDirty = sec.GetLayer(rootT).Dirty;
                    bool brokenBefore = (bool)broken.GetValue(null);
                    sec.DrawSection();
                    bool brokenAfter = (bool)broken.GetValue(null);
                    return (new { leftDirty, brokenBefore, brokenAfter }, leftDirty && !brokenBefore && brokenAfter);
                });

            // 2. The map's sections built from scratch, as on a map's first draw.
            foreach (Section s in (Section[,])sectionsF.GetValue(map.mapDrawer))
                s?.Dispose();
            sectionsF.SetValue(map.mapDrawer, null);
            forced++;
            hook.SetValue(null, 1);
            Exception thrown = null;
            try { map.mapDrawer.RegenerateEverythingNow(); }
            catch (Exception e) { thrown = e; }
            FloorAboveScenario.UpdateAndDraw(map, rims);
            var gaps2 = Gaps();
            results.Add(new { step = "first build", thrown = thrown?.Message, gaps = gaps2.Count, firstGaps = gaps2.Take(10).ToArray() });
            Check(c, "a root fill failure while the map's sections are first built throws nothing out and every rim cell gets the cap's field",
                thrown == null && (bool)broken.GetValue(null) && gaps2.Count == 0, new { thrown = thrown?.Message, gaps = gaps2.Count });
            Restore();

            // 3. The other map. This map's rims were built before it; only the all-map notice can reach them.
            forced++;
            Current.Game.CurrentMap = other;
            try
            {
                Section[,] os = (Section[,])sectionsF.GetValue(other.mapDrawer);
                if (os == null)
                {
                    hook.SetValue(null, 1);
                    other.mapDrawer.RegenerateEverythingNow();
                }
                else
                    FailIn(os[0, 0], CellRect.WholeMap(other));
            }
            finally { Current.Game.CurrentMap = map; }
            FloorAboveScenario.UpdateAndDraw(map, rims);
            var gaps3 = Gaps();
            results.Add(new { step = "other map", broken = (bool)broken.GetValue(null), gaps = gaps3.Count, firstGaps = gaps3.Take(10).ToArray() });
            Check(c, "a root fill failure on another map leaves every rim cell on this map with the cap's field after a normal update",
                (bool)broken.GetValue(null) && gaps3.Count == 0, new { gaps = gaps3.Count });
            Restore();

            // 4. A section of this map with no rim cell: the rims are in its other, already built sections. Looked
            // up again, as step 2 replaced the sections.
            quiet = ((Section[,])sectionsF.GetValue(map.mapDrawer)).Cast<Section>().First(x => !rims.Any(r => map.mapDrawer.SectionAt(r) == x));
            forced++;
            FailIn(quiet, CellRect.WholeMap(map));
            FloorAboveScenario.UpdateAndDraw(map, rims);
            var gaps4 = Gaps();
            results.Add(new { step = "other section", section = quiet.CellRect.ToString(), broken = (bool)broken.GetValue(null), gaps = gaps4.Count, firstGaps = gaps4.Take(10).ToArray() });
            Check(c, "a root fill failure in a section with no rim cell leaves every rim cell in the map's other sections with the cap's field",
                (bool)broken.GetValue(null) && gaps4.Count == 0, new { gaps = gaps4.Count });
        }
        finally
        {
            Restore();
            Application.logMessageReceivedThreaded -= OnLog;
        }
        List<string> seen;
        lock (errors)
            seen = errors.ToList();
        // This case's own TryUpdate patch must not have dropped ours: a real update of a dirty section still runs the
        // update stack, seen from inside one of its layers.
        stackDepth = AccessTools.Field(typeof(SectionLayer_ABRockRootFill).Assembly.GetType("AsAboveSoBelow.ABSectionUpdate"), "depth");
        var layerHarmony = new Harmony("aasb.test.root-fill-depth-in-layer");
        int endDepth;
        try
        {
            layerHarmony.Patch(AccessTools.DeclaredMethod(typeof(SectionLayer_ABBelowShadows), "Regenerate"),
                prefix: new HarmonyMethod(typeof(RootFillBreakScenario), nameof(DepthInLayer)));
            Section probe = map.mapDrawer.SectionAt(cell);
            depthInLayer = -2;
            probe.dirtyFlags |= (ulong)ABDefOf.AB_ShadowMask;
            probe.TryUpdate(probe.CellRect);
            endDepth = depthInLayer;
        }
        finally { layerHarmony.UnpatchAll(layerHarmony.Id); }
        c.Event("update-depth-at-end", new { endDepth, testPatch = tryUpdateHarmony != null });
        Check(c, "at the end of the case, a section update still runs the update stack (one update running inside its layer)",
            endDepth == 1, new { endDepth, testPatch = tryUpdateHarmony != null });

        c.Event("root-fill-break", new { steps = results, forced, errors = seen.Select(Short).ToArray() });
        Check(c, "across the whole case, each forced root fill failure logs exactly one error, the original with its details, and nothing else is logged",
            seen.Count == forced && seen.All(Original), new { forced, errors = seen.Count, original = seen.Count(Original) });
    }
}

// Hidden changes must not show (#131 review 3). Uses MountainRimFixture; needs three upper floors (parameter upper=3),
// and Biotech for the pollution changes.
//
//   aasb.hidden-changes  At a 9x9 site on +1, +2 and +3 with no things, each change in Changes is made to the +1 cell
//                        under the site's centre while +2 above it is solid mountain top, and the view from +3 over
//                        the centre's 3x3 must draw exactly what it drew before: after the update, after a fresh
//                        build, and after the change is undone (incrementally and fresh). The same holds over the
//                        centre cell alone when the +2 cell east of it is eroded (+2 open two columns east), and a
//                        check confirms +1 shows through that eroded cell. The same change under a one-cell hole in
//                        +2 is the control: it must show, the update must match a fresh build, and the undo must
//                        restore the first drawing, incrementally and fresh. The drawing is every triangle of every
//                        visible layer, with material, tint, uvs and vertex colours, and the below lighting overlay.
//                        Order: under a +2 cell open on one side or diagonally, a lone rim's tile, and a plateau's
//                        meadow fades beside soil, must draw under the +2 field, by queue and altitude. Last, the cap
//                        and below clone caches are pushed past their old limits, and a section asking for the same
//                        pieces through the real submesh path must keep one submesh for each. To cover a new kind of
//                        change, add it to Changes. With "media" set to 1 on a --rendered run it photographs the
//                        layouts from +3.
public sealed class HiddenChangesScenario : Rwtf.Scenario
{
    public override string Id => "aasb.hidden-changes";
    public override string Intent => "A change under an opaque nearer floor doesn't change what a higher floor draws";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override FixtureProvider Fixture => new MountainRimFixture();
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };

    static bool checks = true;

    static void Check(Context c, string name, bool ok, object detail = null)
    {
        if (checks)
            c.Check(name, ok, detail);
        else
            c.Event("check-skipped", new { name, ok, detail });
    }

    static IntVec3 site = IntVec3.Invalid;
    static readonly FieldInfo layersF = AccessTools.Field(typeof(Section), "layers");
    static readonly FieldInfo projectedF = AccessTools.Field(typeof(ABProjectedSectionLayer), "projectedInOrder");

    static IntVec3 Step(Map map) => IntVec3.North * ABBands.CompOf(map).Slot;

    static void Flush(Map map)
    {
        map.roofCollapseBuffer.Clear();
        FloorAboveScenario.Flush(map);
    }

    /// <summary>One triangle a layer draws, in view coordinates.</summary>
    sealed class Tri
    {
        public string layer, mat, key, geo, plan;
        public int queue, drop;
        public float yMin, yMax;
    }

    static string F(float v) => v.ToString("F3", System.Globalization.CultureInfo.InvariantCulture);
    static string Rgba(Color v) => F(v.r) + "/" + F(v.g) + "/" + F(v.b) + "/" + F(v.a);

    /// <summary>What a material draws with: name, queue, shader, texture and its placement, and tints.</summary>
    static string Look(Material m)
    {
        string s = m.name + "|q" + m.renderQueue + "|" + m.shader?.name + "|" + m.mainTexture?.name
            + "|uv" + F(m.mainTextureOffset.x) + "," + F(m.mainTextureOffset.y) + "," + F(m.mainTextureScale.x) + "," + F(m.mainTextureScale.y);
        if (m.HasProperty("_Color"))
            s += "|c" + Rgba(m.color);
        if (m.HasProperty("_ColorTwo"))
            s += "|c2" + Rgba(m.GetColor("_ColorTwo"));
        return s;
    }

    static readonly FieldInfo lightMeshF = AccessTools.Field(typeof(SectionLayer_ABBelowLighting), "mesh");
    static readonly FieldInfo lightOffsetF = AccessTools.Field(typeof(SectionLayer_ABBelowLighting), "offset");

    /// <summary>Every triangle of every finalized submesh of every layer of the sections under
    /// <paramref name="area"/> that overlaps it, projected submeshes shifted by their drop, with vertex
    /// colours and uvs. It includes the below-lighting overlay's own mesh, which that layer draws
    /// translated and outside its submesh list. With <paramref name="fresh"/> each layer is regenerated first.</summary>
    static List<Tri> Drawn(Map map, CellRect area, bool fresh)
    {
        var res = new List<Tri>();
        const float eps = 0.002f;
        void Add(SectionLayer l, Material mat, int d, IList<Vector3> verts, IList<int> tris, IList<Color32> cols, IList<Vector3> uvs, Vector3 shift)
        {
            string name = l.GetType().Name;
            string key = name + "|" + Look(mat) + "|d" + d;
            bool colours = cols != null && cols.Count == verts.Count, uv = uvs != null && uvs.Count == verts.Count;
            for (int t = 0; t + 2 < tris.Count; t += 3)
            {
                Vector3 a = verts[tris[t]] + shift, b = verts[tris[t + 1]] + shift, cc = verts[tris[t + 2]] + shift;
                float minX = Mathf.Min(a.x, Mathf.Min(b.x, cc.x)), maxX = Mathf.Max(a.x, Mathf.Max(b.x, cc.x));
                float minZ = Mathf.Min(a.z, Mathf.Min(b.z, cc.z)) + d, maxZ = Mathf.Max(a.z, Mathf.Max(b.z, cc.z)) + d;
                if (maxX <= area.minX + eps || minX >= area.maxX + 1 - eps || maxZ <= area.minZ + eps || minZ >= area.maxZ + 1 - eps)
                    continue;
                var sb = new System.Text.StringBuilder();
                var plan = new System.Text.StringBuilder(name + "|" + mat.name + "|" + mat.shader?.name + "|d" + d + "|");
                for (int k = 0; k < 3; k++)
                {
                    int vi = tris[t + k];
                    Vector3 v = verts[vi] + shift;
                    sb.Append(F(v.x - area.minX)).Append(',').Append(F(v.y)).Append(',').Append(F(v.z + d - area.minZ));
                    plan.Append(F(v.x - area.minX)).Append(',').Append(F(v.z + d - area.minZ)).Append(';');
                    if (colours)
                    {
                        Color32 col = cols[vi];
                        sb.Append('#').Append(col.r).Append('.').Append(col.g).Append('.').Append(col.b).Append('.').Append(col.a);
                    }
                    if (uv)
                        sb.Append('@').Append(F(uvs[vi].x)).Append(',').Append(F(uvs[vi].y));
                    sb.Append(';');
                }
                res.Add(new Tri { layer = name, mat = mat.name, key = key, geo = sb.ToString(), plan = plan.ToString(), queue = mat.renderQueue, drop = d,
                    yMin = Mathf.Min(a.y, Mathf.Min(b.y, cc.y)), yMax = Mathf.Max(a.y, Mathf.Max(b.y, cc.y)) });
            }
        }
        foreach (Section sec in area.Cells.Select(x => map.mapDrawer.SectionAt(x)).Distinct().ToList())
            foreach (SectionLayer l in (List<SectionLayer>)layersF.GetValue(sec))
            {
                if (fresh)
                    l.Regenerate();
                if (!l.Visible)
                    continue;
                var drops = new Dictionary<LayerSubMesh, int>();
                if (l is ABProjectedSectionLayer)
                    foreach (var (mesh, drop) in (List<(LayerSubMesh mesh, int drop)>)projectedF.GetValue(l))
                        drops[mesh] = drop;
                foreach (LayerSubMesh sub in l.subMeshes)
                {
                    if (sub.material == null || sub.verts.Count == 0 || sub.disabled || !sub.finalized)
                        continue;
                    drops.TryGetValue(sub, out int d);
                    // Some layers, vanilla's lighting overlay among them, write colours to the mesh only.
                    IList<Color32> cols = sub.colors.Count == sub.verts.Count ? (IList<Color32>)sub.colors : sub.mesh != null ? sub.mesh.colors32 : null;
                    Add(l, sub.material, d, sub.verts, sub.tris, cols, sub.uvs, Vector3.zero);
                }
                if (l is SectionLayer_ABBelowLighting && lightMeshF.GetValue(l) is LayerSubMesh lit && lit.mesh != null && !lit.disabled)
                    Add(l, lit.material, 0, lit.mesh.vertices, lit.mesh.triangles, lit.mesh.colors32, null, (Vector3)lightOffsetF.GetValue(l));
            }
        return res;
    }

    /// <summary>The sorted triangle list: what an area draws.</summary>
    static List<string> Signature(List<Tri> tris) => tris.Select(t => t.key + "|" + t.geo).OrderBy(s => s, StringComparer.Ordinal).ToList();

    /// <summary>Per layer and material whose triangles differ between two drawings: the counts, and the plan
    /// bounds (x and z from the area's corner) of the triangles only one drawing has.</summary>
    static string[] Diff(List<Tri> a, List<Tri> b)
    {
        var sa = new HashSet<string>(Signature(a)); var sb = new HashSet<string>(Signature(b));
        var only = a.Where(t => !sb.Contains(t.key + "|" + t.geo)).Concat(b.Where(t => !sa.Contains(t.key + "|" + t.geo))).ToList();
        string Bounds(IEnumerable<Tri> ts)
        {
            var pts = ts.SelectMany(t => t.plan.Substring(t.plan.LastIndexOf('|') + 1).Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                .Select(p => p.Split(',')).Select(p => (x: float.Parse(p[0], System.Globalization.CultureInfo.InvariantCulture), z: float.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture))).ToList();
            return pts.Count == 0 ? "" : " x" + F(pts.Min(p => p.x)) + ".." + F(pts.Max(p => p.x)) + " z" + F(pts.Min(p => p.z)) + ".." + F(pts.Max(p => p.z));
        }
        var ga = a.GroupBy(t => t.key).ToDictionary(g => g.Key, g => g.Count());
        var gb = b.GroupBy(t => t.key).ToDictionary(g => g.Key, g => g.Count());
        return ga.Keys.Union(gb.Keys).Where(k => only.Any(t => t.key == k)).OrderBy(k => k)
            .Select(k => k + " " + (ga.TryGetValue(k, out int x) ? x : 0) + "->" + (gb.TryGetValue(k, out int y) ? y : 0) + Bounds(only.Where(t => t.key == k))).ToArray();
    }

    enum Lower { Open, LoneRim, Plateau, PlateauBesideSoil, RimPair, PaintedFloor }
    enum Upper { Solid, Hole, EastOpen, NorthEastOpen, Open, EastHalfOpen, EastFarOpen }

    /// <summary>Two structure paints far apart in colour, for the painted floor.</summary>
    static ColorDef[] Paints()
    {
        var all = DefDatabase<ColorDef>.AllDefs.Where(d => d.colorType == ColorType.Structure).OrderBy(d => d.color.r - d.color.b).ThenBy(d => d.defName).ToList();
        return all.Count >= 2 ? new[] { all.First(), all.Last() } : null;
    }

    /// <summary>Lays the 9x9 site: <paramref name="lower"/> on +1, <paramref name="upper"/> on +2, open air on +3.
    /// PlateauBesideSoil has soil west of the centre column; RimPair is mountain top at the centre and east of it;
    /// PaintedFloor is a plateau with a wood floor in the first paint at the centre. EastHalfOpen opens +2 east of the centre column and
    /// EastFarOpen two columns east of it, which erodes the +2 cell east of the centre but not the centre.</summary>
    static void Lay(Map map, Lower lower, Upper upper)
    {
        IntVec3 step = Step(map);
        TerrainDef top = ABDefOf.AB_MountainTop, air = ABDefOf.AB_OpenAir, soil = TerrainDefOf.Soil;
        foreach (IntVec3 p in CellRect.CenteredOn(site, 4))
        {
            IntVec3 o = p - site;
            TerrainDef l = lower == Lower.Open ? air : lower == Lower.LoneRim ? (p == site ? top : air) : lower == Lower.Plateau ? top
                : lower == Lower.RimPair ? (o == IntVec3.Zero || o == IntVec3.East ? top : air)
                : lower == Lower.PaintedFloor ? (p == site ? TerrainDefOf.WoodPlankFloor : top)
                : o.x <= -1 ? soil : top;
            TerrainDef u = upper == Upper.Solid ? top : upper == Upper.Hole ? (p == site ? air : top) : upper == Upper.EastOpen ? (o == IntVec3.East ? air : top)
                : upper == Upper.NorthEastOpen ? (o == IntVec3.North + IntVec3.East ? air : top)
                : upper == Upper.EastHalfOpen ? (o.x >= 1 ? air : top) : upper == Upper.EastFarOpen ? (o.x >= 2 ? air : top) : air;
            TerrainDef[] want = { l, u, air };
            for (int i = 0; i < 3; i++)
            {
                IntVec3 q = p + step * i;
                if (map.terrainGrid.TerrainAt(q) != want[i])
                    map.terrainGrid.SetTerrain(q, want[i]);
                map.fogGrid.Unfog(q);
            }
        }
        if (lower == Lower.PaintedFloor)
            map.terrainGrid.SetTerrainColor(site, Paints()[0]);
    }

    /// <summary>Clears what a case may leave on the site: things, pollution, snow and sand.</summary>
    static void Clean(Map map)
    {
        IntVec3 step = Step(map);
        foreach (IntVec3 p in CellRect.CenteredOn(site, 4))
            for (int i = 0; i < 3; i++)
            {
                IntVec3 q = p + step * i;
                foreach (Thing t in q.GetThingList(map).ToList())
                    if (!t.Destroyed)
                        t.Destroy(DestroyMode.Vanish);
                if (ModsConfig.BiotechActive && q.IsPolluted(map))
                    map.pollutionGrid.SetPolluted(q, false, silent: true);
                if (map.snowGrid.GetDepth(q) > 0f)
                    map.snowGrid.SetDepth(q, 0f);
                if (map.sandGrid != null && map.sandGrid.GetDepth(q) > 0f)
                    map.sandGrid.SetDepth(q, 0f);
            }
    }

    /// <summary>A change to the +1 cell under the site's centre (or beside it), on a lower layout.</summary>
    sealed class Change
    {
        public string name;
        public Lower lower;
        public Action<Map, IntVec3> apply, revert;
        public Func<Map, bool> supported = _ => true;
    }

    /// <summary>The changes covered. Natural rock or a mined floor within one cell of the hidden cell are left out:
    /// the cap above takes its rock from them, which is meant to show.</summary>
    static List<Change> Changes()
    {
        Thing made = null;
        Func<Map, bool> biotech = _ => ModsConfig.BiotechActive;
        return new List<Change>
        {
            new Change { name = "pollute a lone rim", lower = Lower.LoneRim, supported = biotech,
                apply = (m, at) => m.pollutionGrid.SetPolluted(at, true, silent: true), revert = (m, at) => m.pollutionGrid.SetPolluted(at, false, silent: true) },
            new Change { name = "remove a lone rim", lower = Lower.LoneRim,
                apply = (m, at) => m.terrainGrid.SetTerrain(at, ABDefOf.AB_OpenAir), revert = (m, at) => m.terrainGrid.SetTerrain(at, ABDefOf.AB_MountainTop) },
            new Change { name = "pollute a plateau cell", lower = Lower.Plateau, supported = biotech,
                apply = (m, at) => m.pollutionGrid.SetPolluted(at, true, silent: true), revert = (m, at) => m.pollutionGrid.SetPolluted(at, false, silent: true) },
            new Change { name = "open a hole in the plateau", lower = Lower.Plateau,
                apply = (m, at) => m.terrainGrid.SetTerrain(at, ABDefOf.AB_OpenAir), revert = (m, at) => m.terrainGrid.SetTerrain(at, ABDefOf.AB_MountainTop) },
            new Change { name = "turn a plateau cell to soil", lower = Lower.Plateau,
                apply = (m, at) => m.terrainGrid.SetTerrain(at, TerrainDefOf.Soil), revert = (m, at) => m.terrainGrid.SetTerrain(at, ABDefOf.AB_MountainTop) },
            new Change { name = "snow on a plateau cell", lower = Lower.Plateau,
                apply = (m, at) => m.snowGrid.SetDepth(at, 1f), revert = (m, at) => m.snowGrid.SetDepth(at, 0f) },
            new Change { name = "sand on a plateau cell", lower = Lower.Plateau, supported = m => m.sandGrid != null,
                apply = (m, at) => m.sandGrid.SetDepth(at, 1f), revert = (m, at) => m.sandGrid.SetDepth(at, 0f) },
            new Change { name = "a steel wall on a plateau cell", lower = Lower.Plateau,
                apply = (m, at) => made = GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.Steel), at, m),
                revert = (m, at) => made?.Destroy(DestroyMode.Vanish) },
            new Change { name = "an item on a plateau cell", lower = Lower.Plateau,
                apply = (m, at) => made = GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Steel), at, m),
                revert = (m, at) => made?.Destroy(DestroyMode.Vanish) },
            new Change { name = "pollute a plateau cell beside soil", lower = Lower.PlateauBesideSoil, supported = biotech,
                apply = (m, at) => m.pollutionGrid.SetPolluted(at, true, silent: true), revert = (m, at) => m.pollutionGrid.SetPolluted(at, false, silent: true) },
            new Change { name = "turn the neighbouring soil to gravel", lower = Lower.PlateauBesideSoil,
                apply = (m, at) => m.terrainGrid.SetTerrain(at + IntVec3.West, TerrainDefOf.Gravel), revert = (m, at) => m.terrainGrid.SetTerrain(at + IntVec3.West, TerrainDefOf.Soil) },
            new Change { name = "repaint a wood floor", lower = Lower.PaintedFloor, supported = _ => Paints() != null,
                apply = (m, at) => m.terrainGrid.SetTerrainColor(at, Paints()[1]), revert = (m, at) => m.terrainGrid.SetTerrainColor(at, Paints()[0]) },
        };
    }

    /// <summary>A site on +1 whose 9x9 holds no things on +1, +2 or +3, well inside the band.</summary>
    static IntVec3 FindSite(Map map, ABBandMap bands)
    {
        IntVec3 step = Step(map);
        int one = bands.surfaceBand + 1;
        foreach (IntVec3 x in bands.RectOfBand(one).ContractedBy(10).Cells)
            if (new[] { 0, 1, 2 }.All(i => CellRect.CenteredOn(x + step * i, 5).Cells.All(y => y.InBounds(map) && bands.BandOf(y) == one + i
                && !bands.InGutter(y) && y.GetThingList(map).Count == 0)))
                return x;
        return IntVec3.Invalid;
    }

    public override void Assert(Context c)
    {
        checks = c.Parameter("checks", "1") != "0";
        Map map = c.Map;
        ABBandMap bands = ABBands.CompOf(map);
        if (bands.bandCount - 1 - bands.surfaceBand < 3)
        {
            Check(c, "the map has three upper floors for the hidden change checks", false, new { bands.bandCount, bands.surfaceBand });
            return;
        }
        site = FindSite(map, bands);
        if (!site.IsValid)
        {
            Check(c, "a 9x9 site with no things on +1, +2 and +3 exists", false);
            return;
        }
        IntVec3 step = Step(map), view = site + step * 2;
        CellRect area = CellRect.CenteredOn(view, 1);
        var cells = CellRect.CenteredOn(site, 4).Cells.SelectMany(p => new[] { p, p + step, p + step * 2 }).ToList();
        bool sand = map.sandGrid != null;
        var was = cells.Select(q => (q, t: map.terrainGrid.TerrainAt(q), colour: map.terrainGrid.ColorAt(q), fog: map.fogGrid.IsFogged(q),
            pol: ModsConfig.BiotechActive && q.IsPolluted(map), snow: map.snowGrid.GetDepth(q), sand: sand ? map.sandGrid.GetDepth(q) : 0f)).ToList();
        c.Event("hidden-site", new { site = site.ToString(), view = view.ToString(), bands.Slot });
        try
        {
            // EastFarOpen erodes the +2 cell east of the centre, so +1 shows beside the solid centre. Check that it does.
            {
                IntVec3 east = view + IntVec3.East;
                CellRect eastCell = CellRect.SingleCell(east);
                Lay(map, Lower.Open, Upper.EastFarOpen);
                Clean(map);
                Flush(map);
                var open = Signature(Drawn(map, eastCell, true));
                Lay(map, Lower.Plateau, Upper.EastFarOpen);
                Flush(map);
                var plateau = Signature(Drawn(map, eastCell, true));
                Check(c, "with +2 open two cells east of the centre, +1 shows through the +2 cell east of the centre",
                    !open.SequenceEqual(plateau), new { east = east.ToString(), open = open.Count, plateau = plateau.Count });
            }

            foreach (Change ch in Changes())
            {
                if (!ch.supported(map))
                {
                    c.Event("hidden-change-skipped", new { ch.name });
                    continue;
                }
                foreach (Upper upper in new[] { Upper.Solid, Upper.EastFarOpen, Upper.Hole })
                {
                    Lay(map, ch.lower, upper);
                    Clean(map);
                    Flush(map);
                    // Beside the eroded cell, only the centre: the eroded cell draws +1 under it, whose pieces may follow the centre.
                    CellRect where = upper == Upper.EastFarOpen ? CellRect.SingleCell(view) : area;
                    var s0 = Drawn(map, where, true);
                    ch.apply(map, site);
                    Flush(map);
                    var si = Drawn(map, where, false);
                    var sf = Drawn(map, where, true);
                    ch.revert(map, site);
                    Clean(map);
                    Flush(map);
                    var sri = Drawn(map, where, false);
                    var srf = Drawn(map, where, true);
                    List<string> k0 = Signature(s0), ki = Signature(si), kf = Signature(sf), kri = Signature(sri), krf = Signature(srf);
                    bool incSame = ki.SequenceEqual(k0), freshSame = kf.SequenceEqual(k0), incFresh = ki.SequenceEqual(kf),
                        restoredInc = kri.SequenceEqual(k0), restoredFresh = krf.SequenceEqual(k0);
                    var detail = new { change = ch.name, upper = upper.ToString(), tris = s0.Count, after = sf.Count,
                        layers = s0.GroupBy(t => t.layer).Select(g => g.Key + " x" + g.Count()).ToArray(), incSame, freshSame, incFresh,
                        restoredInc, restoredFresh, diff = Diff(s0, sf), incDiff = Diff(sf, si), revertIncDiff = Diff(s0, sri), revertFreshDiff = Diff(s0, srf) };
                    c.Event("hidden-change", detail);
                    if (upper == Upper.Solid)
                        Check(c, "hidden: " + ch.name + " on +1 under solid +2 leaves the view from +3 unchanged, and so does undoing it",
                            incSame && freshSame && restoredInc && restoredFresh, detail);
                    else if (upper == Upper.EastFarOpen)
                        Check(c, "hidden: " + ch.name + " on +1 under solid +2 beside an eroded +2 cell leaves the view from +3 unchanged, and so does undoing it",
                            incSame && freshSame && restoredInc && restoredFresh, detail);
                    else
                        Check(c, "control: " + ch.name + " on +1 under a hole in +2 shows from +3, the update matches a fresh build, and undoing it restores the view",
                            !freshSame && incFresh && restoredInc && restoredFresh, detail);
                }
            }

            // Order: +1 under a +2 cell whose fill is eroded. The +1 pieces are what the view draws over the centre
            // with them and not without them, by material and plan position (queue and height move with the number of
            // levels), less +2's own projected pieces. They must draw under +2's flat rock field there, by queue and
            // height. For a lone rim (against open +1) they must include the rim's tile; for a plateau beside soil
            // (against the plain plateau) the cap's meadow fades, the highest pieces in a level's band (21-30 above
            // its base).
            foreach (var (with, without, upper) in new[] { (Lower.LoneRim, Lower.Open, Upper.NorthEastOpen), (Lower.LoneRim, Lower.Open, Upper.EastOpen),
                (Lower.PlateauBesideSoil, Lower.Plateau, Upper.NorthEastOpen), (Lower.PlateauBesideSoil, Lower.Plateau, Upper.EastOpen) })
            {
                CellRect centre = CellRect.SingleCell(view);
                Lay(map, without, upper);
                Clean(map);
                Flush(map);
                var shared = new HashSet<string>(Drawn(map, centre, true).Where(t => t.layer == nameof(SectionLayer_ABBelowV2)).Select(t => t.plan));
                Lay(map, with, upper);
                Flush(map);
                var drawn = Drawn(map, centre, true).Where(t => t.layer == nameof(SectionLayer_ABBelowV2)).ToList();
                var deeper = drawn.Where(t => !shared.Contains(t.plan) && t.drop != bands.Slot).ToList();
                var field = drawn.Where(t => t.drop == bands.Slot && t.mat.StartsWith("AB_FlatRockField_")).ToList();
                int tile = deeper.Count(t => t.mat.StartsWith("Cutout_Rock_Atlas"));
                bool soil = with == Lower.PlateauBesideSoil;
                int meadow = deeper.Count(t => t.mat.StartsWith("TerrainFadeRough_") && t.queue >= 2000 && (t.queue - 2000) % 32 >= 21 && (t.queue - 2000) % 32 <= 30);
                int fieldQueue = field.Count > 0 ? field.Min(t => t.queue) : -1;
                float fieldY = field.Count > 0 ? field.Min(t => t.yMin) : -1f;
                int deepQueue = deeper.Count > 0 ? deeper.Max(t => t.queue) : -1;
                float deepY = deeper.Count > 0 ? deeper.Max(t => t.yMax) : -1f;
                var detail = new { with = with.ToString(), upper = upper.ToString(), deeper = deeper.Count, tile, meadow, field = field.Count,
                    fieldQueue, fieldY, deepQueue, deepY,
                    fieldGroups = field.GroupBy(t => t.key).Select(g => g.Key + " x" + g.Count()).ToArray(),
                    deeperGroups = deeper.GroupBy(t => t.key).Select(g => g.Key + " x" + g.Count()).ToArray() };
                c.Event("hidden-order", detail);
                Check(c, (soil ? "a plateau on +1 beside soil" : "a lone rim on +1") + " under +2 with its " + (upper == Upper.EastOpen ? "east side" : "north east corner")
                    + " open draws its " + (soil ? "meadow fades" : "tile") + " under the +2 field from +3",
                    (soil ? meadow > 0 : tile > 0) && field.Count > 0 && deepQueue < fieldQueue && deepY <= fieldY, detail);
            }

            CloneCaches(c, map, view, bands.Slot);
        }
        finally
        {
            Clean(map);
            foreach (var w in was)
            {
                if (map.terrainGrid.TerrainAt(w.q) != w.t)
                    map.terrainGrid.SetTerrain(w.q, w.t);
                if (map.terrainGrid.ColorAt(w.q) != w.colour)
                    map.terrainGrid.SetTerrainColor(w.q, w.colour);
                if (ModsConfig.BiotechActive)
                    map.pollutionGrid.SetPolluted(w.q, w.pol, silent: true);
                map.snowGrid.SetDepth(w.q, w.snow);
                if (sand)
                    map.sandGrid.SetDepth(w.q, w.sand);
                if (w.fog)
                    map.fogGrid.Refog(CellRect.SingleCell(w.q));
            }
            Flush(map);
        }
    }

    /// <summary>The clone caches on the cap and below path give a section the same clone for the same piece however
    /// many other keys arrive. Each pass asks a below-view section, printing a level of a multi-level column, for a
    /// meadow fade, a rock field and an atlas tile through the cap's clone caches and the projected layer's submesh
    /// calls, and for a terrain through the level terrain cache. Then it sends more new sources through each cache than
    /// the limits at which they used to clear (512 for the cap's three, 2,048 for the cap level clones, 512 for the
    /// terrain).</summary>
    static void CloneCaches(Context c, Map map, IntVec3 at, int slot)
    {
        Type below = typeof(SectionLayer_ABBelowV2), cap = typeof(SectionLayer_ABMountainCap);
        if (AccessTools.Field(below, "capQueued") == null)
        {
            c.Event("hidden-clone-caches-skipped", new { reason = "this build has no cap clone cache" });
            return;
        }
        var capQueued = (Dictionary<(Material, int), Material>)AccessTools.Field(below, "capQueued").GetValue(null);
        var depthQueued = (Dictionary<Material, Material[]>)AccessTools.Field(below, "depthQueued").GetValue(null);
        var upstream = new[] { "fadeClones", "fieldFadeClones", "queueClones" }
            .Select(n => (Dictionary<Material, Material>)AccessTools.Field(cap, n).GetValue(null)).ToArray();
        Func<Material, Material> fade = m => (Material)AccessTools.Method(cap, "FadeClone").Invoke(null, new object[] { m });
        Func<Material, Material> field = m => (Material)AccessTools.Method(cap, "FieldFadeClone").Invoke(null, new object[] { m });
        Func<Material, Material> tile = m => (Material)AccessTools.Method(cap, "QueueClone").Invoke(null, new object[] { m });
        MethodInfo levelMaterial = AccessTools.Method(below, "LevelMaterial");
        MethodInfo depthQueue = AccessTools.Method(below, "DepthQueue");
        MethodInfo terrainSub = AccessTools.Method(typeof(ABProjectedSectionLayer), "TerrainSubMesh");
        MethodInfo tileSub = AccessTools.Method(typeof(ABProjectedSectionLayer), "TileSubMesh");
        var layer = new SectionLayer_ABBelowV2(map.mapDrawer.SectionAt(at));
        AccessTools.Field(below, "capDepth").SetValue(layer, 1);
        var projected = (System.Collections.IList)projectedF.GetValue(layer);
        Material soil = map.terrainGrid.GetMaterial(TerrainDefOf.Soil, false, null);
        var made = new HashSet<Material>();
        Material New()
        {
            var m = new Material(soil);
            made.Add(m);
            return m;
        }
        Material meadowSource = soil, fieldSource = New(), tileSource = New(), terrain = New();
        int[] before = upstream.Select(d => d.Count).ToArray();
        int capBefore = capQueued.Count, depthBefore = depthQueued.Count;
        var counts = new List<int>();
        try
        {
            for (int pass = 0; pass < 3; pass++)
            {
                terrainSub.Invoke(null, new object[] { layer, fade(meadowSource), slot });
                terrainSub.Invoke(null, new object[] { layer, field(fieldSource), slot });
                tileSub.Invoke(null, new object[] { layer, tile(tileSource) });
                layer.GetSubMesh((Material)depthQueue.Invoke(null, new object[] { terrain, 1, 2 }));
                counts.Add(layer.subMeshes.Count + projected.Count);
                for (int i = 0; i < 513; i++)
                {
                    fade(New());
                    field(New());
                    tile(New());
                    depthQueue.Invoke(null, new object[] { New(), 1, 2 });
                }
                for (int i = 0; i < 2049; i++)
                    levelMaterial.Invoke(layer, new object[] { New() });
            }
        }
        finally
        {
            layer.Dispose();
            var clones = new HashSet<Material>();
            foreach (var d in upstream)
                foreach (Material key in d.Keys.Where(made.Contains).ToList())
                {
                    clones.Add(d[key]);
                    d.Remove(key);
                }
            foreach (var key in capQueued.Keys.Where(k => made.Contains(k.Item1) || clones.Contains(k.Item1)).ToList())
            {
                UnityEngine.Object.Destroy(capQueued[key]);
                capQueued.Remove(key);
            }
            foreach (Material key in depthQueued.Keys.Where(made.Contains).ToList())
            {
                foreach (Material m in depthQueued[key])
                    if (m != null)
                        UnityEngine.Object.Destroy(m);
                depthQueued.Remove(key);
            }
            foreach (Material m in clones.Concat(made))
                UnityEngine.Object.Destroy(m);
        }
        var detail = new { counts, upstreamBefore = before, upstreamAfter = upstream.Select(d => d.Count).ToArray(), capBefore,
            capAfter = capQueued.Count, depthBefore, depthAfter = depthQueued.Count };
        c.Event("hidden-clone-caches", detail);
        Check(c, "a section asking for the same meadow fade, rock field, tile and terrain after thousands of other sources keeps one submesh for each",
            counts.Count == 3 && counts.All(n => n == 4), detail);
    }

    /// <summary>With "media" set to 1: from +3, a lone rim under solid +2 (clean and polluted), two rim cells under
    /// the edge of +2 and the opening beside it, and a lone rim under a hole; then an ordinary stretch of generated
    /// mountain on +1 and +2.</summary>
    public override void AfterReload(Context c)
    {
        if (c.Parameter("media", "0") != "1" || !site.IsValid)
            return;
        Map map = c.Map;
        ABBandMap bands = ABBands.CompOf(map);
        string tag = c.Parameter("shotTag", "");
        IntVec3 step = Step(map), view = site + step * 2;
        var shots = new List<RimShots.Shot>();
        void Add(string name, IntVec3 centre, float size, Action pre) =>
            shots.Add(new RimShots.Shot { centre = centre, size = size, name = name + tag, pre = pre });
        void State(Lower lower, Upper upper, bool polluted)
        {
            Lay(map, lower, upper);
            Clean(map);
            if (polluted && ModsConfig.BiotechActive)
                map.pollutionGrid.SetPolluted(site, true, silent: true);
            map.mapDrawer.RegenerateEverythingNow();
        }
        Add("hidden-solid-rim", view, 5f, () => State(Lower.LoneRim, Upper.Solid, false));
        Add("hidden-solid-none", view, 5f, () => State(Lower.Open, Upper.Solid, false));
        if (ModsConfig.BiotechActive)
            Add("hidden-solid-rim-polluted", view, 5f, () => State(Lower.LoneRim, Upper.Solid, true));
        Add("hidden-edge-rim", view, 5f, () => State(Lower.RimPair, Upper.EastHalfOpen, false));
        Add("hidden-edge-none", view, 5f, () => State(Lower.Open, Upper.EastHalfOpen, false));
        Add("hidden-hole-rim", view, 5f, () => State(Lower.LoneRim, Upper.Hole, false));
        // An ordinary mountain: the +3 cell over the +2 cell with the most even mix of mountain top and open air
        // around it, on +2 and on +1.
        int two = bands.surfaceBand + 2;
        IntVec3 best = IntVec3.Invalid;
        float bestScore = float.MaxValue;
        foreach (IntVec3 x in bands.RectOfBand(two).ContractedBy(8).Cells.Where(x => x.x % 4 == 0 && x.z % 4 == 0))
        {
            float Share(IntVec3 centre) => CellRect.CenteredOn(centre, 6).Cells.Count(y => y.InBounds(map) && map.terrainGrid.TerrainAt(y) == ABDefOf.AB_MountainTop) / 169f;
            float a = Share(x), b = Share(x - step);
            if (a < 0.2f || b < 0.2f)
                continue;
            float score = Mathf.Abs(a - 0.5f) + Mathf.Abs(b - 0.6f);
            if (score < bestScore)
            {
                bestScore = score;
                best = x;
            }
        }
        if (best.IsValid)
            Add("hidden-ordinary-mountain", best + step, 14f, () => map.mapDrawer.RegenerateEverythingNow());
        c.Event("hidden-media", new { ordinary = best.ToString() });
        RimShots.Run(c, shots);
    }

    public override void Teardown(Context c) => RimShots.Stop();
}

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
//                      - natural ground (any terrain other than AB_OpenAir, AB_WallTop, a mountain top and the
//                        rooftops) with a cardinal neighbour in the same floor that shows the floor below
//                        (AB_OpenAir or AB_WallTop). Classify keeps plateau ground behind a ledge of mountain top,
//                        so this is ground that dressing painted over the rim;
//                      - natural rock under a thick rock roof that does not stand on a mountain top.
//                      Mountain tops and thin rock rooftops are per-rock (AB_MountainTop_<rock>); the RT helpers below
//                      also accept the generic defs, so this file compiles and runs on builds without per-rock tops.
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

    internal static double GenerationMs;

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
            var watch = System.Diagnostics.Stopwatch.StartNew();
            map = MapGenerator.GenerateMap(new IntVec3(Width(c), 1, Width(c)), parent, parent.MapGeneratorDef);
            GenerationMs = watch.Elapsed.TotalMilliseconds;
        }
        finally
        {
            Find.World.info.seedString = prior;
        }
        DressingSummary = AccessTools.Field(AccessTools.TypeByName("AsAboveSoBelow.ABBandDressing"), "lastSummary")
            ?.GetValue(null) as string;
        c.Event("map-generated", new { worldSeed = prior, tile, seed, size = new[] { map.Size.x, map.Size.z },
            generationMs = GenerationMs, dressing = DressingSummary });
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
    public override string Intent => "Band dressing leaves the upper-floor mountain rim on mountain-top terrain";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override FixtureProvider Fixture => new MountainRimFixture();
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };

    static IntVec3 firstPainted = IntVec3.Invalid;

    public override void Assert(Context c)
    {
        Map map = c.Map;
        var bands = ABBands.CompOf(map);
        TerrainGrid tg = map.terrainGrid;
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
                if (RT.IsMountainTop(t))
                    capCells++;
                Building ed = cell.GetEdifice(map);
                RoofDef roof = map.roofGrid.RoofAt(cell);
                if (ed != null && ed.def.building?.isNaturalRock == true && roof != null && roof.isThickRoof)
                {
                    thickRock++;
                    if (!RT.IsMountainTop(t))
                    {
                        rockCells++;
                        rockOffCap.TryGetValue(t.defName, out int r);
                        rockOffCap[t.defName] = r + 1;
                        if (rockSamples.Count < 12)
                            rockSamples.Add(cell + " " + t.defName + " " + ed.def.defName);
                    }
                }
                if (ABBands.ShowsBelow(t) || RT.IsMountainTop(t) || RT.IsRooftop(t))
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
        c.Check("the upper floor has a mountain: mountain-top cells and thick-roofed rock", capCells > 0 && thickRock > 0,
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
        c.Check("all thick-roofed rock on the upper floor stands on a mountain top", rockCells == 0,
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

// Kind and rock helpers that work with and without per-rock tops (AsAboveSoBelow.ABRockTops), so the same adapter runs
// on a build from before #68 and per-rock tops and fails there on the checks instead of failing to compile.
public static class RT
{
    static readonly Type Tops = AccessTools.TypeByName("AsAboveSoBelow.ABRockTops");
    static readonly MethodInfo isMountainTop = Tops == null ? null : AccessTools.Method(Tops, "IsMountainTop");
    static readonly MethodInfo isThin = Tops == null ? null : AccessTools.Method(Tops, "IsThinRockRooftop");
    static readonly MethodInfo rockOf = Tops == null ? null : AccessTools.Method(Tops, "RockOf");
    static readonly MethodInfo rockBelow = Tops == null ? null : AccessTools.Method(Tops, "RockBelow");
    static readonly MethodInfo defaultRock = Tops == null ? null : AccessTools.Method(Tops, "DefaultRock");
    static readonly MethodInfo drawRock = Tops == null ? null : AccessTools.Method(Tops, "DrawRock");
    static readonly MethodInfo mountainTopOf = Tops == null ? null : AccessTools.Method(Tops, "MountainTopOf");
    static readonly MethodInfo thinOf = Tops == null ? null : AccessTools.Method(Tops, "ThinRockRooftopOf");

    public static bool PerRock => Tops != null;
    public static TerrainDef Named(string name) => DefDatabase<TerrainDef>.GetNamedSilentFail(name);
    public static bool IsMountainTop(TerrainDef t) =>
        isMountainTop != null ? (bool)isMountainTop.Invoke(null, new object[] { t }) : t != null && t.defName == "AB_MountainTop";
    public static bool IsThin(TerrainDef t) =>
        isThin != null ? (bool)isThin.Invoke(null, new object[] { t }) : t != null && t.defName == "AB_ThinRockRooftop";
    public static bool IsRooftop(TerrainDef t) => t != null && (t.defName == "AB_RoofSurface" || IsThin(t));
    public static bool IsGeneric(TerrainDef t) => t != null && (t.defName == "AB_MountainTop" || t.defName == "AB_ThinRockRooftop");
    public static ThingDef RockOf(TerrainDef t) => rockOf?.Invoke(null, new object[] { t }) as ThingDef;
    public static ThingDef RockBelow(Map m, IntVec3 c) => rockBelow?.Invoke(null, new object[] { m, c }) as ThingDef;
    public static ThingDef DefaultRock(Map m) => defaultRock?.Invoke(null, new object[] { m }) as ThingDef;
    public static ThingDef DrawRock(Map m, TerrainDef t) => drawRock?.Invoke(null, new object[] { m, t }) as ThingDef;
    public static TerrainDef MountainTopOf(ThingDef rock) =>
        mountainTopOf?.Invoke(null, new object[] { rock }) as TerrainDef ?? Named("AB_MountainTop");
    public static TerrainDef ThinOf(ThingDef rock) =>
        thinOf?.Invoke(null, new object[] { rock }) as TerrainDef ?? Named("AB_ThinRockRooftop");
    public static string Name(TerrainDef t) => t?.defName ?? "null";
}

// Issue #68: the three tops of the floor above. Uses MountainRimFixture (same host config and contract).
//
//   aasb.rooftop-kinds  On the generated map, every upper cell over a thin rock roof holds a thin rock rooftop (or open
//                       air where the floor below doesn't project upward), and no thin rock rooftop appears anywhere else.
//                       Then three 3x3 plots on open ground get a built, a thin rock and a thick rock roof over granite:
//                       the floor above must become AB_RoofSurface, the granite thin rock rooftop and the granite
//                       mountain top. On the thin rock rooftop a floor slides under and back, a wall can be built, a
//                       colonist walks across, the dressing guard refuses to paint it, and removing or collapsing the
//                       roof below opens the cell to open air. The tops survive a save and reload. With "media" set to 1
//                       on a --rendered run it photographs the three plots, then the thin rock rooftop's info card.
public sealed class RooftopKindsScenario : Rwtf.Scenario
{
    public override string Id => "aasb.rooftop-kinds";
    public override string Intent => "Built, thin rock and thick rock roofs give three different tops on the floor above";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override FixtureProvider Fixture => new MountainRimFixture();
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };

    static IntVec3 plotsOrigin = IntVec3.Invalid;
    static Dictionary<IntVec3, string> kept = new Dictionary<IntVec3, string>();

    public override void Assert(Context c)
    {
        Map map = c.Map;
        var bands = ABBands.CompOf(map);
        int slot = bands.Slot, up = bands.surfaceBand + 1;
        TerrainGrid tg = map.terrainGrid;
        TerrainDef generic = RT.Named("AB_ThinRockRooftop"), built = RT.Named("AB_RoofSurface"),
            air = RT.Named("AB_OpenAir");
        c.Check("the generic thin rock rooftop exists and is walkable like AB_RoofSurface",
            generic != null && generic.label == "thin rock rooftop" && generic.passability == built.passability
            && generic.pathCost == built.pathCost && generic.affordances.Count == built.affordances.Count
            && generic.affordances.All(built.affordances.Contains) && generic.layerable == built.layerable,
            new { label = generic?.label });
        if (generic == null)
            return;
        TerrainDef thinG = RT.ThinOf(ThingDefOf.Granite), capG = RT.MountainTopOf(ThingDefOf.Granite);
        c.Check("granite has its own thin rock rooftop and mountain top, labelled with the rock",
            RT.IsThin(thinG) && !RT.IsGeneric(thinG) && RT.IsMountainTop(capG) && !RT.IsGeneric(capG)
            && thinG.label.Contains("granite") && capG.label.Contains("granite")
            && thinG.passability == generic.passability && thinG.affordances.Count == generic.affordances.Count,
            new { thin = RT.Name(thinG), thinLabel = thinG?.label, cap = RT.Name(capG), capLabel = capG?.label });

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
                if (RT.IsThin(t))
                    thinElsewhere++;
                continue;
            }
            if (RT.IsThin(t)) thinOverThin++;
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
        c.Check("generation puts a thin rock rooftop over thin rock roofs", thinOverThin > 0 && builtOverThin == 0,
            new { thinOverThin, builtOverThin });
        c.Check("generation puts a thin rock rooftop nowhere else", thinElsewhere == 0, new { thinElsewhere });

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
        c.Check("a thin rock roof over granite gives the granite thin rock rooftop above",
            plotThin.Cells.All(x => tg.TerrainAt(Up(x)) == thinG), Kinds(plotThin));
        c.Check("a thick rock roof over granite gives the granite mountain top above",
            plotThick.Cells.All(x => tg.TerrainAt(Up(x)) == capG), Kinds(plotThick));

        IntVec3 tMinMin = new IntVec3(plotThin.minX, 0, plotThin.minZ);
        IntVec3 floorCell = Up(new IntVec3(plotThin.minX, 0, plotThin.maxZ));
        IntVec3 wallCell = Up(new IntVec3(plotThin.maxX, 0, plotThin.minZ));
        IntVec3 removeBelow = new IntVec3(plotThin.minX, 0, plotThin.minZ + 1);
        IntVec3 collapseBelow = new IntVec3(plotThin.minX, 0, plotThin.maxZ);

        // floor slides under and back
        tg.SetTerrain(floorCell, TerrainDefOf.WoodPlankFloor);
        bool under = tg.TerrainAt(floorCell) == TerrainDefOf.WoodPlankFloor && tg.UnderTerrainAt(floorCell) == thinG;
        tg.RemoveTopLayer(floorCell, doLeavings: false);
        c.Check("a floor laid on the thin rock rooftop slides it under, and removing the floor restores it",
            under && tg.TerrainAt(floorCell) == thinG && tg.UnderTerrainAt(floorCell) == null);

        // building
        bool canBuild = GenConstruct.CanBuildOnTerrain(ThingDefOf.Wall, wallCell, map, Rot4.North)
            && wallCell.SupportsStructureType(map, ThingDefOf.Wall.terrainAffordanceNeeded);
        Thing wall = GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.Steel), wallCell, map);
        wall.SetFaction(Faction.OfPlayer);
        c.Check("a wall can be built on the thin rock rooftop", canBuild && wall.Spawned && wallCell.GetEdifice(map) == wall
            && tg.TerrainAt(wallCell) == thinG);

        // dressing guard
        var scope = AccessTools.TypeByName("AsAboveSoBelow.ABBandScope");
        var counter = AccessTools.Field(scope, "terrainRefusedMountainTopOrRooftop");
        IntVec3 guardCell = Up(new IntVec3(plotThin.minX + 1, 0, plotThin.minZ));
        IntVec3 capGuardCell = Up(new IntVec3(plotThick.minX, 0, plotThick.minZ));
        int before = counter != null ? (int)counter.GetValue(null) : -1;
        AccessTools.Method(scope, "Push").Invoke(null, new object[] { map, sky, true, true, false });
        try
        {
            tg.SetTerrain(guardCell, TerrainDefOf.SoilRich);
            tg.SetTerrain(capGuardCell, TerrainDefOf.SoilRich);
        }
        finally
        {
            AccessTools.Method(scope, "Pop").Invoke(null, null);
        }
        c.Check("the sky dressing guard refuses to paint the per-rock thin rock rooftop and mountain top",
            counter != null && tg.TerrainAt(guardCell) == thinG && tg.TerrainAt(capGuardCell) == capG
            && (int)counter.GetValue(null) == before + 2,
            new { guard = RT.Name(tg.TerrainAt(guardCell)), cap = RT.Name(tg.TerrainAt(capGuardCell)) });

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

        kept.Clear();
        foreach (IntVec3 x in plotThin.Cells.Concat(plotThick.Cells).Concat(plotBuilt.Cells))
            kept[Up(x)] = tg.TerrainAt(Up(x)).defName;
    }

    static CellRect Plot(int i) => new CellRect(plotsOrigin.x + 1 + i * 5, plotsOrigin.z + 2, 3, 3);

    public override void AfterReload(Context c)
    {
        Map map = c.Map;
        var bands = ABBands.CompOf(map);
        int slot = bands.Slot;
        TerrainGrid tg = map.terrainGrid;
        var changed = kept.Where(kv => tg.TerrainAt(kv.Key).defName != kv.Value)
            .Select(kv => kv.Key + " " + kv.Value + "->" + tg.TerrainAt(kv.Key).defName).ToList();
        c.Check("the plots' tops survive a save and reload", kept.Count > 0 && changed.Count == 0,
            new { cells = kept.Count, changed });
        if (c.Parameter("media", "0") != "1")
            return;
        IntVec3 centre = new IntVec3(Plot(1).CenterCell.x, 0, Plot(1).CenterCell.z + slot);
        var shots = new List<RimShots.Shot>
        {
            new RimShots.Shot { centre = centre, size = 6f, name = "three-tops" },
            new RimShots.Shot { centre = centre, size = 6f, name = "three-tops-infocard", ui = true,
                pre = () => Find.WindowStack.Add(new Dialog_InfoCard(RT.ThinOf(ThingDefOf.Granite))) },
        };
        RimShots.Run(c, shots);
    }

    public override void Teardown(Context c) => RimShots.Stop();
}

// Per-rock mountain tops and thin rock rooftops (owner decision 2026-12-07). Uses MountainRimFixture.
//
//   aasb.rock-tops  Generation: every mountain top and thin rock rooftop on the upper floor is per-rock (none generic).
//                   A band wall cell's top is the wall's rock; any other top has the rock in the column below
//                   (ABRockTops.RockBelow) where there is one, else the band's own pick (counted, not checked). The map
//                   must have at least "minRocks" (default 2) rocks among its tops.
//                   Live: a thin rock roof over granite gives the granite rooftop; mining that granite, putting another
//                   rock there and building a wall below leave the rooftop's rock alone; removing and re-adding the roof
//                   writes the new rock's rooftop. A thin and a thick roof over soil with no rock near give the map's
//                   default rock (the tile's first rock), and a generic top draws with it. The tops survive a reload.
//                   With "media" set to 1 on a --rendered run it photographs the "shots" camera positions after the
//                   reload, or with no "shots" the census "samples": a ledge cell per rock and a cell where two rocks meet.
public sealed class RockTopsScenario : Rwtf.Scenario
{
    public override string Id => "aasb.rock-tops";
    public override string Intent => "Mountain tops and thin rock rooftops carry the rock chosen when they are written";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override FixtureProvider Fixture => new MountainRimFixture();
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };

    static readonly Dictionary<IntVec3, string> kept = new Dictionary<IntVec3, string>();
    static readonly List<RimShots.Shot> sampleCells = new List<RimShots.Shot>();

    public override void Assert(Context c)
    {
        Map map = c.Map;
        var bands = ABBands.CompOf(map);
        int slot = bands.Slot;
        TerrainGrid tg = map.terrainGrid;
        TerrainDef air = RT.Named("AB_OpenAir");
        c.Check("this build has per-rock tops (ABRockTops)", RT.PerRock);
        if (!RT.PerRock)
            return;

        // The per-rock defs carry the generic def's settings as patched, except their look, which is their rock's
        // rough stone (owner decision 2026-12-09). With patchProbe=1 the mod under test also holds
        // Tests/TestDefs/RockTopsPatch.xml in its Patches folder, which sets isPaintable and takeFootprints on both
        // generic defs (both false in our XML).
        bool probe = c.Parameter("patchProbe", "0") == "1";
        var mismatch = new List<string>();
        var lookMismatch = new List<string>();
        int perRock = 0;
        foreach (TerrainDef t in DefDatabase<TerrainDef>.AllDefs)
        {
            if (RT.IsGeneric(t) || !(RT.IsMountainTop(t) || RT.IsThin(t)))
                continue;
            perRock++;
            TerrainDef g = RT.Named(RT.IsThin(t) ? "AB_ThinRockRooftop" : "AB_MountainTop");
            if (t.takeFootprints != g.takeFootprints || t.passability != g.passability || t.pathCost != g.pathCost
                || !t.affordances.SequenceEqual(g.affordances) || t.affordances == g.affordances)
                mismatch.Add(t.defName);
            TerrainDef rough = RT.RockOf(t)?.building?.naturalTerrain;
            if (rough == null || t.texturePath != rough.texturePath || t.color != rough.color || t.edgeType != rough.edgeType
                || t.renderPrecedence != rough.renderPrecedence || t.scatterType != rough.scatterType || t.isPaintable != rough.isPaintable
                || t.pollutedTexturePath != rough.pollutedTexturePath || t.pollutionOverlayTexturePath != rough.pollutionOverlayTexturePath
                || t.pollutionShaderType != rough.pollutionShaderType || t.pollutionColor != rough.pollutionColor
                || t.colorDef != rough.colorDef || t.customShader != rough.customShader
                || (t.customShaderParameters?.Count ?? 0) != (rough.customShaderParameters?.Count ?? 0))
                lookMismatch.Add(t.defName + " vs " + RT.Name(rough));
        }
        c.Event("rock-tops-template", new { probe, perRock, mismatch, lookMismatch,
            genericPaintable = new[] { RT.Named("AB_MountainTop").isPaintable, RT.Named("AB_ThinRockRooftop").isPaintable },
            genericFootprints = new[] { RT.Named("AB_MountainTop").takeFootprints, RT.Named("AB_ThinRockRooftop").takeFootprints } });
        c.Check("every per-rock top carries its generic def's settings (own list copies)", perRock > 0 && mismatch.Count == 0,
            new { perRock, mismatch = mismatch.Take(12).ToArray() });
        c.Check("every per-rock top looks like its rock's rough stone (texture, colour, tint def, shader, edge, precedence, scatter, paint, pollution)",
            perRock > 0 && lookMismatch.Count == 0, new { perRock, lookMismatch = lookMismatch.Take(12).ToArray() });
        TerrainDef gTop = RT.Named("AB_MountainTop"), gThin = RT.Named("AB_ThinRockRooftop");
        c.Check("the generic tops are rough stone too (RoughStone texture, FadeRough edge)",
            gTop.texturePath == "Terrain/Surfaces/RoughStone" && gThin.texturePath == "Terrain/Surfaces/RoughStone"
            && gTop.edgeType == TerrainDef.TerrainEdgeType.FadeRough && gThin.edgeType == TerrainDef.TerrainEdgeType.FadeRough,
            new { top = gTop.texturePath + " " + gTop.edgeType, thin = gThin.texturePath + " " + gThin.edgeType });
        if (probe)
            c.Check("the test patch reached the generic defs and every per-rock top",
                RT.Named("AB_MountainTop").isPaintable && RT.Named("AB_ThinRockRooftop").isPaintable
                && RT.Named("AB_MountainTop").takeFootprints && RT.Named("AB_ThinRockRooftop").takeFootprints
                && DefDatabase<TerrainDef>.AllDefs.Where(t => !RT.IsGeneric(t) && (RT.IsMountainTop(t) || RT.IsThin(t)))
                    .All(t => t.takeFootprints));

        // ---- generation census ----
        int tops = 0, generic = 0, wallOk = 0, wallBad = 0, belowOk = 0, belowBad = 0, bandPick = 0, oreWall = 0;
        var rocks = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var bad = new List<string>();
        var samples = new SortedDictionary<string, string>(StringComparer.Ordinal);
        for (int band = bands.surfaceBand + 1; band < bands.bandCount; band++)
        {
            foreach (IntVec3 cell in bands.RectOfBand(band).Cells)
            {
                TerrainDef t = tg.TerrainAt(cell);
                if (tg.UnderTerrainAt(cell) != null)
                    t = tg.UnderTerrainAt(cell);
                if (!RT.IsMountainTop(t) && !RT.IsThin(t))
                    continue;
                tops++;
                if (RT.IsGeneric(t))
                {
                    generic++;
                    continue;
                }
                ThingDef rock = RT.RockOf(t);
                rocks.TryGetValue(rock.defName, out int n);
                rocks[rock.defName] = n + 1;
                if (!samples.ContainsKey(rock.defName) && RT.IsMountainTop(t)
                    && GenAdj.CardinalDirections.Any(d => (cell + d).InBounds(map) && tg.TerrainAt(cell + d) == air))
                    samples[rock.defName] = cell.x + ":" + cell.z;
                if (!samples.ContainsKey("boundary") && RT.IsMountainTop(t) && GenAdj.CardinalDirections.Any(d =>
                        (cell + d).InBounds(map) && RT.IsMountainTop(tg.TerrainAt(cell + d)) && !RT.IsGeneric(tg.TerrainAt(cell + d))
                        && RT.RockOf(tg.TerrainAt(cell + d)) != rock))
                    samples["boundary"] = cell.x + ":" + cell.z;
                ThingDef ed = cell.GetEdifice(map)?.def;
                if (ed != null && ed.mineable)
                {
                    if (ed.building?.isResourceRock == true)
                    {
                        oreWall++;
                        continue;
                    }
                    if (rock == ed) wallOk++;
                    else
                    {
                        wallBad++;
                        if (bad.Count < 12) bad.Add("wall " + cell + " " + t.defName + " on " + ed.defName);
                    }
                    continue;
                }
                ThingDef below = RT.RockBelow(map, new IntVec3(cell.x, 0, cell.z - slot));
                if (below == null)
                    bandPick++;
                else if (below == rock)
                    belowOk++;
                else
                {
                    belowBad++;
                    if (bad.Count < 12) bad.Add("column " + cell + " " + t.defName + " below " + below.defName);
                }
            }
        }
        int minRocks = int.Parse(c.Parameter("minRocks", "2"));
        c.Event("rock-top-census", new { tops, generic, wallOk, wallBad, belowOk, belowBad, bandPick, oreWall, rocks, bad, samples,
            defaultRock = RT.DefaultRock(map)?.defName,
            tileRocks = Find.World.NaturalRockTypesIn(map.Tile).Select(r => r.defName).ToArray() });
        c.Check("generation writes only per-rock tops", tops > 0 && generic == 0, new { tops, generic });
        c.Check("a band wall cell's top is the wall's own rock", wallOk > 0 && wallBad == 0, new { wallOk, wallBad, bad });
        c.Check("other tops have the rock in the column below", belowOk > 0 && belowBad == 0, new { belowOk, belowBad, bad });
        sampleCells.Clear();
        foreach (var kv in samples)
        {
            string[] f = kv.Value.Split(':');
            sampleCells.Add(new RimShots.Shot { centre = new IntVec3(int.Parse(f[0]), 0, int.Parse(f[1])), size = 12f, name = "tops-" + kv.Key });
        }
        c.Check("the upper floor's tops use at least " + minRocks + " rocks", rocks.Count >= minRocks, rocks);

        // ---- live writes ----
        CellRect ground = bands.RectOfBand(bands.surfaceBand);
        Func<IntVec3, IntVec3> Up = x => new IntVec3(x.x, 0, x.z + slot);
        IntVec3 origin = IntVec3.Invalid;
        foreach (IntVec3 o in ground.Cells)
        {
            CellRect r = new CellRect(o.x, o.z, 13, 5);
            if (r.minX < 2 || r.maxX > ground.maxX - 2 || r.minZ < ground.minZ + 2 || r.maxZ > ground.maxZ - 2)
                continue;
            if (r.ExpandedBy(1).Cells.All(x => x.GetEdifice(map) == null && map.roofGrid.RoofAt(x) == null
                    && !tg.TerrainAt(x).IsWater && !map.fogGrid.IsFogged(x) && tg.TerrainAt(Up(x)) == air
                    && Up(x).GetFirstThing<Thing>(map) == null))
            {
                origin = o;
                break;
            }
        }
        c.Check("an open 13x5 ground area with open air above exists", origin.IsValid);
        if (!origin.IsValid)
            return;
        foreach (IntVec3 x in new CellRect(origin.x, origin.z, 13, 5))
        {
            foreach (Thing t in x.GetThingList(map).ToList())
                if (!(t is Pawn)) t.Destroy();
            tg.SetTerrain(x, TerrainDefOf.Soil);
        }
        // The plot's rock differs from the map's default rock, so a rooftop that wrongly re-picked its rock
        // after the rock is mined (soil left, no rock near) would show the default rock instead.
        ThingDef dfltRock = RT.DefaultRock(map);
        var topRocks = DefDatabase<ThingDef>.AllDefs.Where(d => d.mineable && d.building != null && d.building.isNaturalRock
            && !d.building.isResourceRock && d.building.naturalTerrain != null && !RT.IsGeneric(RT.ThinOf(d)))
            .OrderBy(d => d.defName, StringComparer.Ordinal).ToList();
        ThingDef granite = topRocks.First(d => d != dfltRock);
        ThingDef other = topRocks.First(d => d != granite && d != dfltRock);
        c.Event("rock-tops-live-rocks", new { plot = granite.defName, other = other.defName, dflt = dfltRock?.defName });
        IntVec3 rockCell = new IntVec3(origin.x + 2, 0, origin.z + 2);
        CellRect thinPlot = CellRect.CenteredOn(rockCell, 1);
        GenSpawn.Spawn(granite, rockCell, map);
        foreach (IntVec3 x in thinPlot) map.roofGrid.SetRoof(x, RoofDefOf.RoofRockThin);
        TerrainDef thinG = RT.ThinOf(granite);
        c.Check("a thin rock roof over the plot rock writes that rock's thin rock rooftop",
            thinPlot.Cells.All(x => tg.TerrainAt(Up(x)) == thinG), thinPlot.Cells.Select(x => RT.Name(tg.TerrainAt(Up(x)))).Distinct().ToArray());

        // The column below changes; the rooftop keeps its rock.
        rockCell.GetEdifice(map).Destroy(DestroyMode.Vanish);
        string afterMine = RT.Name(tg.TerrainAt(Up(rockCell)));
        GenSpawn.Spawn(other, rockCell, map);
        string afterOther = RT.Name(tg.TerrainAt(Up(rockCell)));
        IntVec3 wallBelow = rockCell + IntVec3.East;
        GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.Steel), wallBelow, map).SetFaction(Faction.OfPlayer);
        tg.SetTerrain(rockCell + IntVec3.West, TerrainDefOf.WoodPlankFloor);
        ABSkySync.SyncAbove(map, rockCell + IntVec3.West);
        c.Check("mining the plot rock (soil left, default rock differs), putting another rock there, building and flooring below keep its rooftop",
            afterMine == thinG.defName && afterOther == thinG.defName && tg.TerrainAt(Up(wallBelow)) == thinG
            && tg.TerrainAt(Up(rockCell + IntVec3.West)) == thinG,
            new { afterMine, afterOther, other = other?.defName, wall = RT.Name(tg.TerrainAt(Up(wallBelow))),
                floor = RT.Name(tg.TerrainAt(Up(rockCell + IntVec3.West))) });

        // A new write picks the rock below again.
        map.roofGrid.SetRoof(rockCell, null);
        string removed = RT.Name(tg.TerrainAt(Up(rockCell)));
        map.roofGrid.SetRoof(rockCell, RoofDefOf.RoofRockThin);
        TerrainDef thinOther = RT.ThinOf(other);
        c.Check("removing and re-adding the thin rock roof writes the rooftop of the rock now below",
            removed != thinG.defName && tg.TerrainAt(Up(rockCell)) == thinOther,
            new { removed, readded = RT.Name(tg.TerrainAt(Up(rockCell))), want = RT.Name(thinOther) });

        // No rock in or around the column: the map's default rock.
        ThingDef dflt = RT.DefaultRock(map);
        ThingDef tileFirst = Find.World.NaturalRockTypesIn(map.Tile).FirstOrDefault();
        IntVec3 thinSoil = new IntVec3(origin.x + 8, 0, origin.z + 2), thickSoil = new IntVec3(origin.x + 11, 0, origin.z + 2);
        map.roofGrid.SetRoof(thinSoil, RoofDefOf.RoofRockThin);
        map.roofGrid.SetRoof(thickSoil, RoofDefOf.RoofRockThick);
        c.Check("with no rock below, live writes use the map's default rock (the tile's first rock)",
            dflt != null && dflt == tileFirst && RT.RockBelow(map, thinSoil) == null && RT.RockBelow(map, thickSoil) == null
            && tg.TerrainAt(Up(thinSoil)) == RT.ThinOf(dflt) && tg.TerrainAt(Up(thickSoil)) == RT.MountainTopOf(dflt),
            new { dflt = dflt?.defName, tileFirst = tileFirst?.defName, thin = RT.Name(tg.TerrainAt(Up(thinSoil))),
                thick = RT.Name(tg.TerrainAt(Up(thickSoil))) });
        c.Check("a generic top draws with the default rock, a per-rock top with its own",
            RT.DrawRock(map, RT.Named("AB_MountainTop")) == dflt && RT.DrawRock(map, RT.Named("AB_ThinRockRooftop")) == dflt
            && RT.DrawRock(map, thinG) == granite);

        FixedPlot(c, map, slot, Up, topRocks, dfltRock, origin);

        kept.Clear();
        foreach (IntVec3 x in thinPlot.Cells.Concat(new[] { thinSoil, thickSoil }))
            kept[Up(x)] = RT.Name(tg.TerrainAt(Up(x)));
    }

    // A fixed plot of known rocks, so the expected defs are named here rather than taken from the lookup under
    // test. Five columns on the floor below, 4 cells apart:
    //   smooth   floor of rock A smoothed, rock B next to it         -> A
    //   hewn     floor of rock A rough-hewn, rock B next to it       -> A
    //   soil     soil, rock B next to it                             -> B
    //   wall     rock C standing on smoothed A, rock B next to it    -> C
    //   none     soil, no rock within one cell                       -> generation: the band's pick (rock F);
    //                                                                   live: the map's default rock
    // Generation is checked through ABSkyBandGen.TopRock / TopRockIfThin (what the band generator writes for ledge,
    // natural-roof and thin cells, with a one-rock band pick of F); live writes through a thin and a thick roof.
    static void FixedPlot(Context c, Map map, int slot, Func<IntVec3, IntVec3> Up, List<ThingDef> topRocks, ThingDef dflt,
        IntVec3 avoid)
    {
        var bands = ABBands.CompOf(map);
        TerrainGrid tg = map.terrainGrid;
        TerrainDef air = RT.Named("AB_OpenAir");
        CellRect ground = bands.RectOfBand(bands.surfaceBand);
        var picks = topRocks.Where(r => r != dflt).ToList();
        c.Check("the fixed plot has four rocks other than the map's default", picks.Count >= 4,
            picks.Select(r => r.defName).ToArray());
        if (picks.Count < 4)
            return;
        ThingDef A = picks[0], B = picks[1], C = picks[2], F = picks[3];
        IntVec3 o = IntVec3.Invalid;
        foreach (IntVec3 q in ground.Cells)
        {
            CellRect r = new CellRect(q.x, q.z, 19, 3);
            if (r.minX < ground.minX + 2 || r.maxX > ground.maxX - 2 || r.minZ < ground.minZ + 2 || r.maxZ > ground.maxZ - 2)
                continue;
            if (r.ExpandedBy(2).Overlaps(new CellRect(avoid.x, avoid.z, 13, 5).ExpandedBy(2)))
                continue;
            if (r.ExpandedBy(2).Cells.All(x => x.GetFirstBuilding(map) == null && map.roofGrid.RoofAt(x) == null
                    && !tg.TerrainAt(x).IsWater && !map.fogGrid.IsFogged(x) && tg.TerrainAt(Up(x)) == air
                    && Up(x).GetFirstThing<Thing>(map) == null))
            {
                o = q;
                break;
            }
        }
        c.Check("an open 19x3 ground area with open air above exists for the fixed plot", o.IsValid);
        if (!o.IsValid)
            return;
        foreach (IntVec3 x in new CellRect(o.x, o.z, 19, 3).ExpandedBy(1))
        {
            foreach (Thing t in x.GetThingList(map).ToList())
                if (!(t is Pawn) && t.def.destroyable) t.Destroy();
            tg.SetTerrain(x, TerrainDefOf.Soil);
        }
        TerrainDef smoothA = A.building.naturalTerrain.smoothedTerrain, hewnA = A.building.leaveTerrain;
        int z = o.z + 1;
        var cols = new[]
        {
            (name: "smooth", cell: new IntVec3(o.x + 1, 0, z), want: A),
            (name: "hewn", cell: new IntVec3(o.x + 5, 0, z), want: A),
            (name: "soil", cell: new IntVec3(o.x + 9, 0, z), want: B),
            (name: "wall", cell: new IntVec3(o.x + 13, 0, z), want: C),
            (name: "none", cell: new IntVec3(o.x + 17, 0, z), want: (ThingDef)null),
        };
        tg.SetTerrain(cols[0].cell, smoothA);
        tg.SetTerrain(cols[1].cell, hewnA);
        tg.SetTerrain(cols[3].cell, smoothA);
        GenSpawn.Spawn(C, cols[3].cell, map);
        foreach (var col in cols.Take(4))
            GenSpawn.Spawn(B, col.cell + IntVec3.East, map);

        // Generation.
        Type gen = AccessTools.TypeByName("AsAboveSoBelow.ABSkyBandGen");
        MethodInfo topRock = AccessTools.Method(gen, "TopRock");
        MethodInfo topRockIfThin = AccessTools.Method(gen, "TopRockIfThin");
        var bandRocks = new List<ThingDef> { F };
        var noises = new List<Verse.Noise.Perlin> { new Verse.Noise.Perlin(0.005, 2.0, 0.5, 6, 1, Verse.Noise.QualityMode.Medium) };
        var genRows = new List<object>();
        bool haveGen = topRock != null && topRockIfThin != null, genOk = haveGen;
        foreach (var col in cols)
        {
            ThingDef rockWant = col.want ?? F;
            string wantTop = "AB_MountainTop_" + rockWant.defName, wantThin = "AB_ThinRockRooftop_" + rockWant.defName;
            string top = haveGen ? RT.Name(RT.MountainTopOf((ThingDef)topRock.Invoke(null, new object[] { map, Up(col.cell), slot, bandRocks, noises }))) : "missing";
            string thin = haveGen ? RT.Name(RT.ThinOf((ThingDef)topRockIfThin.Invoke(null, new object[] { map, Up(col.cell), slot, RoofDefOf.RoofRockThin, bandRocks, noises }))) : "missing";
            genRows.Add(new { col.name, top, thin, wantTop, wantThin });
            genOk &= top == wantTop && thin == wantThin;
        }
        c.Check("generation picks the named rock for each fixed column (floor over neighbour, wall over floor, band pick when none)",
            genOk, new { A = A.defName, B = B.defName, C = C.defName, F = F.defName, rows = genRows });

        // Live writes: a thin roof over each column, then a thick roof over the 'none' column's neighbour cell
        // (also no rock within one cell).
        foreach (var col in cols)
            map.roofGrid.SetRoof(col.cell, RoofDefOf.RoofRockThin);
        IntVec3 thick = cols[4].cell + IntVec3.North;
        map.roofGrid.SetRoof(thick, RoofDefOf.RoofRockThick);
        var liveRows = new List<object>();
        bool liveOk = true;
        foreach (var col in cols)
        {
            string want = "AB_ThinRockRooftop_" + (col.want ?? dflt).defName, got = RT.Name(tg.TerrainAt(Up(col.cell)));
            liveRows.Add(new { col.name, got, want });
            liveOk &= got == want;
        }
        string thickGot = RT.Name(tg.TerrainAt(Up(thick))), thickWant = "AB_MountainTop_" + dflt.defName;
        liveRows.Add(new { name = "none-thick", got = thickGot, want = thickWant });
        liveOk &= thickGot == thickWant;
        c.Check("live writes give the named rooftop for each fixed column (default rock when none)", liveOk,
            new { dflt = dflt.defName, rows = liveRows });
    }

    public override void AfterReload(Context c)
    {
        TerrainGrid tg = c.Map.terrainGrid;
        var changed = kept.Where(kv => RT.Name(tg.TerrainAt(kv.Key)) != kv.Value)
            .Select(kv => kv.Key + " " + kv.Value + "->" + RT.Name(tg.TerrainAt(kv.Key))).ToList();
        c.Check("per-rock tops survive a save and reload", kept.Count > 0 && changed.Count == 0, new { cells = kept.Count, changed });
        if (c.Parameter("media", "0") != "1")
            return;
        if (c.Parameter("shots", "") != "")
            RimShots.Start(c, IntVec3.Invalid);
        else
            RimShots.Run(c, sampleCells.ToList());
    }

    public override void Teardown(Context c) => RimShots.Stop();
}

// Review round 1 of PR #159: a thin rock roof that collapses and is rebuilt as a constructed roof.
//
//   aasb.thin-roof-rebuild  On the generated map, three thin rock rooftop cells in a row over a generated thin rock roof:
//                           an exposed control, one carrying a steel wall on the floor above, and one carrying a
//                           constructed roof and a wood floor on the floor above. The roof below collapses
//                           (RoofCollapserImmediate.DropRoofInCells): the control follows the column below (open air,
//                           or a wall top over rock), the two covered cells keep their thin rooftop. A constructed roof
//                           is then set below, as
//                           JobDriver_BuildRoof does (RoofGrid.SetRoof): all three become AB_RoofSurface (under the wood
//                           floor on the third), the wall and the upper roof stay. The state survives a save and reload.
public sealed class ThinRoofRebuildScenario : Rwtf.Scenario
{
    public override string Id => "aasb.thin-roof-rebuild";
    public override string Intent => "A collapsed thin rock roof rebuilt as a constructed roof gives the built rooftop above, also under structures";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override FixtureProvider Fixture => new MountainRimFixture();
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };

    static IntVec3 ctrl, wall, roofed;
    static int slot;

    static string Layers(Map map, IntVec3 c) => RT.Name(map.terrainGrid.TerrainAt(c))
        + (map.terrainGrid.UnderTerrainAt(c) != null ? "/" + RT.Name(map.terrainGrid.UnderTerrainAt(c)) : "")
        + (c.GetEdifice(map) != null ? "+" + c.GetEdifice(map).def.defName : "")
        + (map.roofGrid.RoofAt(c) != null ? "^" + map.roofGrid.RoofAt(c).defName : "");

    public override void Assert(Context c)
    {
        Map map = c.Map;
        var bands = ABBands.CompOf(map);
        slot = bands.Slot;
        TerrainGrid tg = map.terrainGrid;
        Func<IntVec3, IntVec3> Up = x => new IntVec3(x.x, 0, x.z + slot);
        CellRect ground = bands.RectOfBand(bands.surfaceBand);
        bool Usable(IntVec3 x) => x.InBounds(map) && ground.Contains(x) && map.roofGrid.RoofAt(x) == RoofDefOf.RoofRockThin
            && RT.IsThin(tg.TerrainAt(Up(x))) && Up(x).GetEdifice(map) == null && map.roofGrid.RoofAt(Up(x)) == null
            && Up(x).GetFirstThing<Thing>(map) == null && x.GetFirstPawn(map) == null;
        IntVec3 start = ground.Cells.FirstOrDefault(x => Usable(x) && Usable(x + IntVec3.East) && Usable(x + IntVec3.East * 2));
        c.Check("the generated map has three thin rock rooftop cells in a row over a thin rock roof",
            RT.PerRock && start.IsValid && Usable(start));
        if (!start.IsValid || !Usable(start))
            return;
        ctrl = start;
        wall = start + IntVec3.East;
        roofed = start + IntVec3.East * 2;
        IntVec3[] below = { ctrl, wall, roofed };
        string thinDef = RT.Name(tg.TerrainAt(Up(wall)));

        GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.Steel), Up(wall), map).SetFaction(Faction.OfPlayer);
        map.roofGrid.SetRoof(Up(roofed), RoofDefOf.RoofConstructed);
        tg.SetTerrain(Up(roofed), TerrainDefOf.WoodPlankFloor);
        var setup = below.Select(x => Layers(map, Up(x))).ToArray();

        RoofCollapserImmediate.DropRoofInCells(below.ToList(), map);
        var collapsed = below.Select(x => Layers(map, Up(x))).ToArray();
        // The control has no structure above, so it follows the column below: open air, or a wall top over
        // natural rock.
        c.Check("after the collapse the control leaves the rooftop and the covered cells keep their thin rooftop",
            !RT.IsRooftop(tg.TerrainAt(Up(ctrl))) && RT.Name(tg.TerrainAt(Up(wall))) == thinDef
            && RT.Name(tg.UnderTerrainAt(Up(roofed))) == thinDef && below.All(x => map.roofGrid.RoofAt(x) == null),
            new { thinDef, setup, collapsed });

        foreach (IntVec3 x in below)
            map.roofGrid.SetRoof(x, RoofDefOf.RoofConstructed);
        var rebuilt = below.Select(x => Layers(map, Up(x))).ToArray();
        c.Event("thin-roof-rebuild", new { ctrl = ctrl.ToString(), wall = wall.ToString(), roofed = roofed.ToString(), thinDef,
            setup, collapsed, rebuilt });
        c.Check("the exposed control becomes AB_RoofSurface", tg.TerrainAt(Up(ctrl)).defName == "AB_RoofSurface", rebuilt);
        c.Check("the cell under an upper wall becomes AB_RoofSurface and keeps its wall",
            tg.TerrainAt(Up(wall)).defName == "AB_RoofSurface" && Up(wall).GetEdifice(map)?.def == ThingDefOf.Wall, rebuilt);
        c.Check("the cell under an upper roof becomes AB_RoofSurface under its wood floor and keeps its roof",
            tg.TerrainAt(Up(roofed)) == TerrainDefOf.WoodPlankFloor && tg.UnderTerrainAt(Up(roofed))?.defName == "AB_RoofSurface"
            && map.roofGrid.RoofAt(Up(roofed)) == RoofDefOf.RoofConstructed, rebuilt);
    }

    public override void AfterReload(Context c)
    {
        Map map = c.Map;
        if (!ctrl.IsValid || slot == 0)
            return;
        TerrainGrid tg = map.terrainGrid;
        Func<IntVec3, IntVec3> Up = x => new IntVec3(x.x, 0, x.z + slot);
        var after = new[] { ctrl, wall, roofed }.Select(x => Layers(map, Up(x))).ToArray();
        c.Event("thin-roof-rebuild-reload", new { after });
        c.Check("after a save and reload all three stay AB_RoofSurface with the wall, roof and floor",
            tg.TerrainAt(Up(ctrl)).defName == "AB_RoofSurface" && tg.TerrainAt(Up(wall)).defName == "AB_RoofSurface"
            && Up(wall).GetEdifice(map)?.def == ThingDefOf.Wall && tg.TerrainAt(Up(roofed)) == TerrainDefOf.WoodPlankFloor
            && tg.UnderTerrainAt(Up(roofed))?.defName == "AB_RoofSurface" && map.roofGrid.RoofAt(Up(roofed)) == RoofDefOf.RoofConstructed,
            after);
    }
}

//   aasb.cap-lookup-fail  Makes the mountain cap's lookup of the vanilla rock graphic fields fail (a field name
//                         that doesn't exist), then rebuilds every section and builds one new section where the
//                         cap drew. Every section must build: the cap draws nothing, vanilla's terrain draws as
//                         before, the solid pass still draws, the rendering guard stays on, and exactly one error
//                         names the cap. The lookup is then made with the real names and the cap draws again (in a
//                         finally). The run is reported invalid by design: the harness fails any logged error and
//                         its expected-log rules only cover inactive-mod catalog errors, so that one error is the
//                         evidence. Same fixture and parameters as aasb.mountain-rim.
public sealed class CapLookupFailScenario : Rwtf.Scenario
{
    public override string Id => "aasb.cap-lookup-fail";
    public override string Intent => "A failed lookup of the cap's vanilla graphic fields turns only the cap off, with one error";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override FixtureProvider Fixture => new MountainRimFixture();
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };

    static int CountVerts(Map map, Type layerType) =>
        ((Section[,])AccessTools.Field(typeof(MapDrawer), "sections").GetValue(map.mapDrawer)).Cast<Section>()
            .Sum(s => s.GetLayer(layerType)?.subMeshes.Sum(m => m.verts.Count) ?? 0);

    public override void Assert(Context c)
    {
        Map map = c.Map;
        Type cap = typeof(SectionLayer_ABMountainCap);
        FieldInfo state = AccessTools.Field(cap, "fieldsState");
        MethodInfo resolve = AccessTools.Method(cap, "ResolveFields");
        Section[,] sections = (Section[,])AccessTools.Field(typeof(MapDrawer), "sections").GetValue(map.mapDrawer);
        map.mapDrawer.RegenerateEverythingNow();
        int capBefore = CountVerts(map, cap), terrainBefore = CountVerts(map, typeof(SectionLayer_Terrain)),
            solidBefore = CountVerts(map, typeof(SectionLayer_ABStackedSolid));
        Section rimSection = sections.Cast<Section>().FirstOrDefault(s => s.GetLayer(cap)?.subMeshes.Sum(m => m.verts.Count) > 0);
        c.Check("the cap draws on this map before the test", capBefore > 0 && rimSection != null && (int)state.GetValue(null) == 1,
            new { capBefore });
        if (rimSection == null)
            return;

        int errors0 = Log.Messages.Count(m => m.type == LogMessageType.Error);
        try
        {
            state.SetValue(null, 0);
            bool ok = (bool)resolve.Invoke(null, new object[] { "subGraphicRenamed", "subGraphics" });
            string threw = null;
            int freshCap = -1, freshTerrain = -1;
            try
            {
                map.mapDrawer.RegenerateEverythingNow();
                // A section built from scratch while the lookup has failed: every layer's constructor and first build.
                var fresh = new Section(new IntVec3(rimSection.botLeft.x / Section.Size, 0, rimSection.botLeft.z / Section.Size), map);
                fresh.RegenerateAllLayers();
                freshCap = fresh.GetLayer(cap).subMeshes.Sum(m => m.verts.Count);
                freshTerrain = fresh.GetLayer(typeof(SectionLayer_Terrain)).subMeshes.Sum(m => m.verts.Count);
            }
            catch (Exception e)
            {
                threw = e.ToString();
            }
            var errors = Log.Messages.Where(m => m.type == LogMessageType.Error).Skip(errors0).Select(m => m.text).ToList();
            int capOff = CountVerts(map, cap), terrainOff = CountVerts(map, typeof(SectionLayer_Terrain)),
                solidOff = CountVerts(map, typeof(SectionLayer_ABStackedSolid));
            c.Event("cap-lookup-fail", new { ok, threw, errors = errors.Select(t => t.Length > 300 ? t.Substring(0, 300) : t).ToArray(),
                capBefore, capOff, terrainBefore, terrainOff, solidBefore, solidOff, freshCap, freshTerrain,
                fresh = rimSection.botLeft.ToString(), rendering = ABGuard.On(ABGuard.Rendering) });
            c.Check("a failed field lookup reports the cap off", !ok && !(bool)AccessTools.Property(cap, "CapOn").GetValue(null));
            c.Check("every section still builds, a new one included: no exception, the rendering guard stays on",
                threw == null && ABGuard.On(ABGuard.Rendering), threw);
            c.Check("exactly one error, naming the mountain cap", errors.Count == 1 && errors[0].Contains("Mountain cap is off"), errors.Count);
            c.Check("the cap draws nothing; vanilla terrain draws as before; the solid pass still draws",
                capOff == 0 && terrainOff == terrainBefore && solidOff > 0, new { capOff, terrainOff, terrainBefore, solidOff, solidBefore });
            c.Check("the new section builds its layers with the cap empty", freshCap == 0 && freshTerrain > 0, new { freshCap, freshTerrain });
        }
        finally
        {
            state.SetValue(null, 0);
            resolve.Invoke(null, new object[] { "subGraphic", "subGraphics" });
            map.mapDrawer.RegenerateEverythingNow();
        }
        int capBack = CountVerts(map, cap);
        c.Check("with the real field names the cap draws again", (int)state.GetValue(null) == 1 && capBack == capBefore,
            new { capBack, capBefore });
    }
}

// Review round 2 of PR #159: the dev "Hot reload defs" action must keep the per-rock tops' identity.
//
//   aasb.rock-tops-hot-reload  In Setup, on the generated map, records every per-rock top's short hash and how many
//                              cells of each are on the map, then queues PlayDataLoader.HotReloadDefs() (the API
//                              behind the dev action). The hot reload runs a few frames into warm-up, long before
//                              Assert and the framework's save. Assert's marker check proves it has run; Assert
//                              also checks the hashes are unchanged, nonzero and unique among terrain defs, so the
//                              save that follows is written after a completed hot reload. After the reload the same
//                              hashes and the count of each per-rock top on the map must hold. Saves key terrain by
//                              short hash, so a reset hash breaks the save. Before the hot reload, Setup also gives
//                              one rock's rough stone a tint def, the Cutout shader and a _Cutoff parameter; Assert
//                              checks that rock's rebuilt tops carry them (own parameter list; material tint,
//                              shader and cutoff), then puts the defs back, rebuilds their graphics and icons, and
//                              checks they draw as before the test. Same fixture and parameters as
//                              aasb.mountain-rim.
public sealed class RockTopsHotReloadScenario : Rwtf.Scenario
{
    public override string Id => "aasb.rock-tops-hot-reload";
    public override string Intent => "Per-rock tops keep their short hashes across a dev hot reload of defs, and the next save loads";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override FixtureProvider Fixture => new MountainRimFixture();
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };

    static Dictionary<string, ushort> before;
    static Dictionary<string, int> countsBefore;
    static TerrainDef marked;
    const string Marker = "aasb hot reload probe";

    static List<TerrainDef> PerRockTops() => DefDatabase<TerrainDef>.AllDefsListForReading
        .Where(t => !RT.IsGeneric(t) && (RT.IsMountainTop(t) || RT.IsThin(t))).ToList();

    static Dictionary<string, ushort> Hashes() => PerRockTops().ToDictionary(t => t.defName, t => t.shortHash);

    static Dictionary<string, int> Counts(Map map)
    {
        var counts = PerRockTops().ToDictionary(t => t.defName, t => 0);
        TerrainGrid tg = map.terrainGrid;
        foreach (IntVec3 x in map.AllCells)
        {
            foreach (TerrainDef t in new[] { tg.TerrainAt(x), tg.UnderTerrainAt(x) })
            {
                if (t != null && counts.ContainsKey(t.defName))
                    counts[t.defName]++;
            }
        }
        return counts;
    }

    static object Identity(Dictionary<string, ushort> hashes)
    {
        var all = DefDatabase<TerrainDef>.AllDefsListForReading;
        var clashes = hashes.Where(kv => all.Count(t => t.shortHash == kv.Value) != 1).Select(kv => kv.Key).ToArray();
        var lookup = hashes.Where(kv => DefDatabase<TerrainDef>.GetByShortHash(kv.Value)?.defName != kv.Key)
            .Select(kv => kv.Key).ToArray();
        return new { zero = hashes.Where(kv => kv.Value == 0).Select(kv => kv.Key).ToArray(), clashes, lookup };
    }

    static bool Sound(Dictionary<string, ushort> hashes)
    {
        var all = DefDatabase<TerrainDef>.AllDefsListForReading;
        return hashes.All(kv => kv.Value != 0 && all.Count(t => t.shortHash == kv.Value) == 1
            && DefDatabase<TerrainDef>.GetByShortHash(kv.Value)?.defName == kv.Key);
    }

    public override void Setup(Context c)
    {
        before = Hashes();
        countsBefore = Counts(c.Map);
        c.Event("hot-reload-before", new { hashes = before, counts = countsBefore });
        c.Check("per-rock tops exist and some are on the map", RT.PerRock && before.Count >= 2 && countsBefore.Values.Sum() > 0,
            new { defs = before.Count, cells = countsBefore.Values.Sum() });
        c.Check("before hot reload, per-rock short hashes are nonzero, unique and look up their def", Sound(before),
            Identity(before));
        // Hot reload rebuilds each per-rock top from its generic def, so this marker is gone once it has run.
        marked = PerRockTops().FirstOrDefault();
        if (marked != null)
        {
            marked.description = Marker;
            marked.texturePath = Marker;
        }
        // A tint def, custom shader and shader parameter on the marked top's rough stone, which vanilla's rough stone
        // never has; the hot reload keeps the rough stone def and must copy them onto the rebuilt tops. Undone in Assert.
        lookRough = marked == null ? null : RT.RockOf(marked)?.building?.naturalTerrain;
        if (lookRough != null)
        {
            lookDefs = new List<TerrainDef> { lookRough, RT.MountainTopOf(RT.RockOf(marked)), RT.ThinOf(RT.RockOf(marked)) };
            lookBefore = lookDefs.ToDictionary(t => t.defName, Appearance);
            lookWas = (lookRough.colorDef, lookRough.customShader, lookRough.customShaderParameters);
            lookColor = DefDatabase<ColorDef>.AllDefs.Where(d => d.color != Color.white).OrderBy(d => d.defName).FirstOrDefault();
            var p = new ShaderParameter();
            var doc = new System.Xml.XmlDocument();
            doc.LoadXml("<_Cutoff>0.375</_Cutoff>");
            p.LoadDataFromXmlCustom(doc.DocumentElement);
            lookRough.colorDef = lookColor;
            lookRough.customShader = ShaderTypeDefOf.Cutout;
            lookRough.customShaderParameters = new List<ShaderParameter> { p };
        }
        PlayDataLoader.HotReloadDefs();
    }

    static TerrainDef lookRough;
    static ColorDef lookColor;
    static (ColorDef colorDef, ShaderTypeDef shader, List<ShaderParameter> parameters) lookWas;
    static List<TerrainDef> lookDefs;
    static Dictionary<string, string> lookBefore;

    /// <summary>What a terrain def draws with: its material's colour, shader and whether that shader takes a
    /// _Cutoff, its polluted material's colour and shader, and its icon colour.</summary>
    static string Appearance(TerrainDef t)
    {
        Material m = t.graphic == BaseContent.BadGraphic ? null : t.graphic?.MatSingle;
        Material p = t.graphicPolluted == BaseContent.BadGraphic ? null : t.graphicPolluted?.MatSingle;
        return "mat " + (m == null ? "none" : m.color + " " + m.shader?.name + " cutoff " + m.HasProperty("_Cutoff"))
            + "; polluted " + (p == null ? "none" : p.color + " " + p.shader?.name) + "; icon " + t.uiIconColor;
    }

    /// <summary>Puts the test's rough stone and its tops back as they were: the three look fields, then the graphics,
    /// polluted graphics and icons rebuilt from them as the hot reload builds them (TerrainDef.PostLoad).</summary>
    static void RestoreLook()
    {
        if (lookRough == null)
            return;
        lookRough.colorDef = lookWas.colorDef;
        lookRough.customShader = lookWas.shader;
        lookRough.customShaderParameters = lookWas.parameters;
        foreach (TerrainDef t in lookDefs)
        {
            if (t != lookRough)
            {
                t.colorDef = lookWas.colorDef;
                t.customShader = lookWas.shader;
                t.customShaderParameters = lookWas.parameters == null ? null : new List<ShaderParameter>(lookWas.parameters);
            }
            t.graphic = BaseContent.BadGraphic;
            t.graphicPolluted = BaseContent.BadGraphic;
            t.uiIcon = BaseContent.BadTex;
            t.uiIconMaterial = null;
            t.PostLoad();
        }
    }

    static void CheckSame(Context c, string when, Dictionary<string, int> counts)
    {
        var after = Hashes();
        var changed = before.Where(kv => !after.TryGetValue(kv.Key, out ushort h) || h != kv.Value)
            .ToDictionary(kv => kv.Key, kv => after.TryGetValue(kv.Key, out ushort h) ? (int)h : -1);
        var lost = countsBefore.Where(kv => !counts.TryGetValue(kv.Key, out int n) || n != kv.Value)
            .ToDictionary(kv => kv.Key, kv => new[] { kv.Value, counts.TryGetValue(kv.Key, out int n) ? n : -1 });
        c.Event("hot-reload-" + when, new { hashes = after, counts, changed, lost });
        c.Check(when + ": every per-rock top keeps its short hash", after.Count == before.Count && changed.Count == 0,
            changed);
        c.Check(when + ": per-rock short hashes are nonzero, unique and look up their def", Sound(after), Identity(after));
        c.Check(when + ": the map has the same count of each per-rock top", lost.Count == 0,
            new { lost, total = counts.Values.Sum(), totalBefore = countsBefore.Values.Sum() });
    }

    public override void Assert(Context c)
    {
        TerrainDef now = marked == null ? null : DefDatabase<TerrainDef>.GetNamedSilentFail(marked.defName);
        c.Check("before the save, the hot reload has run and rebuilt the per-rock tops in place", marked != null
            && now == marked && marked.description != Marker,
            new { def = marked?.defName, sameInstance = now == marked, marked?.description });
        TerrainDef rough = marked == null ? null : RT.RockOf(marked)?.building?.naturalTerrain;
        c.Check("after the hot reload, the rebuilt top has its rock's rough look again", rough != null
            && marked.texturePath == rough.texturePath && marked.color == rough.color && marked.renderPrecedence == rough.renderPrecedence,
            new { def = marked?.defName, marked?.texturePath, rough = rough?.texturePath });
        try
        {
            if (lookRough != null)
            {
                ThingDef rock = RT.RockOf(marked);
                var tops = new[] { RT.MountainTopOf(rock), RT.ThinOf(rock) };
                // Vanilla keeps the rough stone's old material through the hot reload, so the tops' materials are compared
                // with the tint, shader and parameter themselves.
                bool Near(Color a, Color b) => Mathf.Abs(a.r - b.r) < 0.01f && Mathf.Abs(a.g - b.g) < 0.01f && Mathf.Abs(a.b - b.b) < 0.01f;
                var looks = tops.Select(t =>
                {
                    Material mat = t.graphic?.MatSingle;
                    return new
                    {
                        top = t.defName, colorDef = t.colorDef?.defName, shader = t.customShader?.defName,
                        parameters = t.customShaderParameters?.Count ?? 0, ownList = t.customShaderParameters != lookRough.customShaderParameters,
                        sameParameter = t.customShaderParameters?.FirstOrDefault() == lookRough.customShaderParameters?.FirstOrDefault(),
                        matColor = mat?.color.ToString(), matShader = mat?.shader?.name, cutoff = mat != null ? mat.GetFloat("_Cutoff") : -1f,
                        ok = t.colorDef == lookColor && t.customShader == ShaderTypeDefOf.Cutout && t.customShaderParameters?.Count == 1
                            && t.customShaderParameters != lookRough.customShaderParameters
                            && t.customShaderParameters[0] == lookRough.customShaderParameters[0]
                            && mat != null && lookColor != null && Near(mat.color, lookColor.color) && mat.shader == ShaderTypeDefOf.Cutout.Shader
                            && Mathf.Approximately(mat.GetFloat("_Cutoff"), 0.375f),
                    };
                }).ToArray();
                c.Event("hot-reload-rough-look", new { rough = lookRough.defName, color = lookColor?.defName, tint = lookColor?.color.ToString(), looks });
                c.Check("after the hot reload, the rebuilt tops carry their rough stone's tint def, custom shader and shader parameter (own list)",
                    lookColor != null && looks.All(l => l.ok), looks);
            }
        }
        finally
        {
            RestoreLook();
        }
        if (lookRough != null)
        {
            var after = lookDefs.ToDictionary(t => t.defName, Appearance);
            var wrong = after.Where(kv => kv.Value != lookBefore[kv.Key] || kv.Value.Contains("Cutout") || kv.Value.Contains("cutoff True"))
                .ToDictionary(kv => kv.Key, kv => new[] { lookBefore[kv.Key], kv.Value });
            c.Event("hot-reload-look-restored", new { before = lookBefore, after });
            c.Check("after the test, the rough stone and its tops draw with their original material and icon again (no tint, Cutout or cutoff)",
                wrong.Count == 0, wrong);
        }
        CheckSame(c, "before-save", Counts(c.Map));
    }

    public override void AfterReload(Context c)
    {
        CheckSame(c, "after-reload", Counts(c.Map));
    }
}

// Issues #122, #124 and #19: how upper-floor edges render. Uses MountainRimFixture (same host config and contract).
//
//   aasb.edge-look  On the generated map, a garden on open ground gets roofs below so the floor above holds a built
//                   rooftop, a thin rock rooftop and mountain top side by side (thin rock touching mountain top), a
//                   mountain top block with a laid floor that reaches the drop (#19), and a mountain top block with
//                   plateau soil running to the drop on two sides. Checks:
//                   - the mountain top cell beside the laid floor links to it, so no lip or outline faces the floor;
//                   - every solid kind beside open air (built rooftop, thin rock rooftop, laid floor, plateau soil and
//                     mountain top) gets the stacked drop shadow in the open air cell beside it;
//                   - the cap draws no drop shadow of its own and no cliff shading;
//                   - vanilla's terrain layer draws nothing on the open air beside a mountain top, a thin rock rooftop
//                     and soil, rich soil and sand rims (no fade past the edge), nor on a wall top beside those rims
//                     (WallTopHaze);
//                   - the thin rock rooftop links to the mountain top beside it;
//                   - the painted laid floor at the drop is left to vanilla, a balcony: the cap and the rock root fill
//                     draw nothing on it;
//                   - every rim cell is rock: the cap draws the rock's edge tile on the mountain top and soil rim
//                     cells, and under it a clear square queued over the cell's own terrain, so the tile's corners
//                     show the floor below and not the cell's own terrain (ClearSquares);
//                   - clear squares: one under every atlas edge tile in the garden (mountain top, thin rock rooftop
//                     and ground rims) and nowhere else; the stacked solid pass leaves exactly those cells out and
//                     still covers every other solid cell; a rim added or removed by a live change (a rock wall
//                     mined, a roof removed and put back, a cell fogged and uncovered) moves the clear square and
//                     the solid pass's gap together through normal section updates (ClearRefresh);
//                   - on a mountain top rim cell the tile is queued over the cell's own terrain, all below the cutout
//                     family;
//                   - mountain tops and thin rock rooftops are drawn by vanilla's terrain layer in their rock's rough
//                     stone material (owner decision 2026-12-09); the cap draws nothing on a cell two or more cells
//                     from a drop, and on other cells with no drop beside them only the rim's rock fade;
//                   - two rocks' mountain tops blend at their border in vanilla's terrain layer (TwoRocks);
//                   - with Biotech, pollution on mountain tops as vanilla draws it on rough stone, and on rims (see
//                     Pollution);
//                   - a mined floor keeps vanilla's look; at a drop it gets the rock's edge tile and a clear square
//                     under it, and one row in the rim's rock fade;
//                   - a rock wall on mountain top shows the ledge beside it under its rounded corners, in the ledge's
//                     own rock and pollution;
//                   - on an interior mass cell beside soil and the rim: its own terrain < the rim's rock fade <
//                     vanilla's snow and sand < cutout, and vanilla's soil fade reaches onto it; the rock fade is
//                     vanilla's rough stone fade on vanilla's terrain edge fan, opaque on the rim's side;
//                   - a power conduit and a sleeping spot on rim cells sit above everything the cap draws there;
//                   - vanilla's own snow draws over the cap: its queue is over every cap material, the cap's depth
//                     writing geometry sits at or under the snow's altitude, it has snow at depth 0.5 on mass, a soil
//                     rim cell and one row in and none at depth 0, and it fades toward the drop;
//                   - a cell opened two cells away across a section edge brings the rim's rock fade and closing it
//                     removes it, and opening the cell across the section line from a mass cell clears that cell and
//                     takes it out of the stacked solid pass, and closing it puts it back.
//                   Also times a full-map regeneration of the cap, the rock root fill, the stacked solid pass, the
//                   stacked drop shadow and vanilla's terrain, snow and sand (event "cap-regen-ms").
//                   With "media" set to 1 on a --rendered run the checks are skipped (so an older build still takes
//                   its photos) and it photographs the garden, a natural rim facing each of N, S, E and W, plateau ground
//                   at the gutter, and any "shots" ("x:z:size" separated by ";"). Parameter "snow" adds snow before the
//                   photos: "garden" for the review's garden pattern, or a depth for every cell; "sand" (Odyssey) puts
//                   that sand depth on the garden. "rocks" set to 1 makes the thick block's north row and the thin block
//                   marble, "pollute" (Biotech) pollutes the thick block and the soil block's west half, and "snowcmp"
//                   photographs the soil block without and then with snow. "walls" set to 1 builds wooden walls
//                   under the open air south of the soil block and photographs the wall tops beside its rim.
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
            return t == air ? '.' : RT.IsMountainTop(t) ? 'M' : RT.IsThin(t) ? 't'
                : t == ABDefOf.AB_RoofSurface ? 'r' : t == TerrainDefOf.Soil ? 's' : t == TerrainDefOf.WoodPlankFloor ? 'f' : '?';
        }).ToArray());
        c.Event("garden", new { origin = origin.ToString(), above = Up(map, origin).ToString(),
            rows = Enumerable.Range(0, H).Reverse().Select(Row).ToArray() });

        // Link: the mountain top cell west of the laid floor (#19).
        var capType = typeof(SectionLayer_ABMountainCap);
        Func<IntVec3, bool> linkedAt = x => CapLinked(map, x);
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
        // Nothing of the terrain beside it draws on open air: vanilla's terrain layer emits no triangles in the open
        // air cell beside a top, a thin rooftop or a ground rim other than the cell's own ShadowMask quad.
        var hazeCells = new Dictionary<string, IntVec3>
        {
            { "mountain top", Up(map, new IntVec3(Thick.maxX + 1, 0, Thick.minZ + 1)) },
            { "thin rock rooftop", Up(map, new IntVec3(Thin.minX - 1, 0, Thin.minZ + 1)) },
            { "soil rim (east)", Up(map, new IntVec3(Soil.maxX + 1, 0, Soil.minZ + 2)) },
            { "rich soil rim (south)", Up(map, new IntVec3(Soil.minX + 1, 0, Soil.minZ - 1)) },
            { "sand rim (south)", Up(map, new IntVec3(Soil.minX + 3, 0, Soil.minZ - 1)) },
        };
        var haze = hazeCells.ToDictionary(kv => kv.Key, kv => new
        {
            cell = kv.Value.ToString(), air = tg.TerrainAt(kv.Value) == air,
            // The cell's own quad is vanilla's ShadowMask (dontRender); anything else is a neighbour's fan.
            tris = CellTriangles(map, typeof(SectionLayer_Terrain), kv.Value, m => m != MatBases.ShadowMask).Count,
            mats = LayerMaterialsIn(map, typeof(SectionLayer_Terrain), kv.Value).Select(m => m.name).ToArray(),
        });
        c.Event("open-air-haze", haze);
        c.Event("edge-links", new { floorWest = floorWest.ToString(), floorCell = floorCell.ToString(), linksFloor,
            thinLinksCap, capLinksThin, shadows });

        // The laid floor at the drop is a balcony: nothing from the cap or the root fill on it.
        Type rootType = AccessTools.TypeByName("AsAboveSoBelow.SectionLayer_ABRockRootFill");
        var balconyCap = CapMaterialsIn(map, paintedRim);
        var balconyRoot = LayerMaterialsIn(map, rootType, paintedRim);
        bool balcony = balconyCap.Count == 0 && balconyRoot.Count == 0;
        c.Event("rim-balcony", new { paint = paint?.defName, cell = paintedRim.ToString(), terrain = tg.TerrainAt(paintedRim)?.defName,
            cap = balconyCap.Select(m => m.name).ToArray(), rootFill = balconyRoot.Select(m => m.name).ToArray() });

        // Every rim cell is rock, cleared over its own terrain and under the tile: mountain top and ground rims.
        IntVec3 massRim = Up(map, new IntVec3(Soil.minX - 2, 0, Soil.minZ));
        var rims = new[] { massRim }.Concat(Enumerable.Range(0, Soil.Width).Select(i => Up(map, new IntVec3(Soil.minX + i, 0, Soil.minZ)))
            .Concat(Enumerable.Range(1, Soil.Height - 1).Select(i => Up(map, new IntVec3(Soil.maxX, 0, Soil.minZ + i))))).ToList();
        var rimCells = rims.Select(x =>
        {
            TerrainDef own = tg.TerrainAt(x);
            int ownQueue = own != null ? tg.GetMaterial(own, x.IsPolluted(map), tg.ColorAt(x)).renderQueue : -1;
            List<Material> cap = CapMaterialsIn(map, x);
            return new
            {
                cell = x.ToString(), terrain = own?.defName, ownQueue,
                tile = cap.Any(IsAtlasTile),
                tileQueue = cap.Where(IsAtlasTile).Select(m => m.renderQueue).DefaultIfEmpty(-1).Min(),
                clearQueue = cap.Where(IsClearSquare).Select(m => m.renderQueue).DefaultIfEmpty(-1).Max(),
            };
        }).ToList();
        bool massTile = CapMaterialsIn(map, massRim).Any(IsAtlasTile);
        c.Event("rim-rock", new { massRim = massRim.ToString(), massTile, rimCells });

        // Queue order on a mountain top rim cell: its own terrain (vanilla) < tile, all below cutout.
        int cutout = ShaderDatabase.Cutout.renderQueue;
        List<Material> massRimMats = CapMaterialsIn(map, massRim);
        int tileQueue = massRimMats.Where(IsAtlasTile).Select(m => m.renderQueue).DefaultIfEmpty(-1).Min();
        int capMaxQueue = massRimMats.Select(m => m.renderQueue).DefaultIfEmpty(-1).Max();
        int massRimOwnQueue = OwnTerrainMaterial(map, massRim)?.renderQueue ?? -1;

        // Mountain top and thin rock rooftop are drawn by vanilla's terrain layer, in the rock's rough stone material.
        IntVec3 massIn = Up(map, Thick.CenterCell);
        IntVec3 thinIn = Up(map, Thin.CenterCell);
        var vanillaTops = new[] { massIn, thinIn }.Select(x =>
        {
            TerrainDef def = tg.TerrainAt(x);
            TerrainDef rough = RT.RockOf(def)?.building?.naturalTerrain;
            Material own = OwnTerrainMaterial(map, x);
            Material roughMat = rough == null ? null : tg.GetMaterial(rough, false, null);
            List<Material> drawn = LayerMaterialsIn(map, typeof(SectionLayer_Terrain), x);
            return new
            {
                cell = x.ToString(), terrain = def?.defName, rough = rough?.defName,
                drawn = own != null && drawn.Contains(own),
                roughLook = own != null && roughMat != null && own.mainTexture == roughMat.mainTexture && own.color == roughMat.color
                    && own.shader == roughMat.shader,
                texture = own?.mainTexture?.name, shader = own?.shader?.name,
                cap = CapMaterialsIn(map, x).Select(m => m.name).ToArray(),
            };
        }).ToList();
        c.Event("vanilla-tops", vanillaTops);

        // What the cap draws on solid upper-floor cells with no drop beside them: nothing two or more cells from a
        // drop, and only the rim's rock fade elsewhere.
        var gardenAbove = new CellRect(origin.x, origin.z + bands.Slot, W, H);
        bool SolidAt(IntVec3 x) => !x.InBounds(map) || (!bands.InGutter(x) && !ABBands.ShowsBelow(tg.TerrainAt(x)));
        var deepCells = new List<string>();
        var deepDrawn = new List<string>();
        var innerOther = new List<string>();
        int innerCells = 0;
        foreach (IntVec3 x in gardenAbove)
        {
            TerrainDef t = tg.TerrainAt(x);
            if (!(RT.IsMountainTop(t) || RT.IsThin(t)) || x.GetEdifice(map) != null)
                continue;
            if (GenRadial.RadialCellsAround(x, 2.9f, true).All(SolidAt))
            {
                deepCells.Add(x.ToString());
                List<Material> mats = CapMaterialsIn(map, x);
                if (mats.Count > 0)
                    deepDrawn.Add(x + ": " + string.Join(",", mats.Select(m => m.name)));
            }
            else if (GenAdj.CardinalDirections.All(d => linkedAt(x + d)))
            {
                innerCells++;
                List<Material> mats = CapMaterialsIn(map, x).Where(m => !m.name.StartsWith("AB_FlatRockFade")).ToList();
                if (mats.Count > 0)
                    innerOther.Add(x + ": " + string.Join(",", mats.Select(m => m.name)));
            }
        }
        c.Event("cap-interior", new { deepCells, deepDrawn, innerCells, innerOther });

        // The cap's own drop shadow and cliff shading are gone: no EdgeShadow submesh and every vertex white (fades
        // carry only alpha) in the garden's sections.
        var gardenSections = new CellRect(origin.x, origin.z + ABBands.CompOf(map).Slot, W, H).Cells
            .Select(x => map.mapDrawer.SectionAt(x)).Distinct().ToList();
        int edgeShadowSubs = 0, shadedVerts = 0;
        var shadedMats = new HashSet<string>();
        foreach (Section s in gardenSections)
        {
            SectionLayer cap = s.GetLayer(capType);
            cap.Regenerate();
            foreach (LayerSubMesh sub in cap.subMeshes)
            {
                if (sub.material == MatBases.EdgeShadow)
                    edgeShadowSubs++;
                foreach (Color32 col in sub.colors)
                    if (col.r != 255 || col.g != 255 || col.b != 255)
                    {
                        shadedVerts++;
                        shadedMats.Add(sub.material?.name);
                    }
            }
        }
        c.Event("cap-shading", new { sections = gardenSections.Count, edgeShadowSubs, shadedVerts, shadedMats = shadedMats.ToArray() });

        // An interior mass cell beside soil and the west rim column: its own terrain and vanilla's soil fade, the rim's
        // rock fade, then vanilla's snow.
        IntVec3 massBeside = Up(map, new IntVec3(Soil.minX - 1, 0, Soil.minZ + 2));
        List<Material> besideMats = CapMaterialsIn(map, massBeside);
        int besideOwnQueue = OwnTerrainMaterial(map, massBeside)?.renderQueue ?? -1;
        Material soilMat = OwnTerrainMaterial(map, Up(map, new IntVec3(Soil.minX, 0, Soil.minZ + 2)));
        List<Material> besideTerrain = LayerMaterialsIn(map, typeof(SectionLayer_Terrain), massBeside);
        bool soilFadesOn = soilMat != null && besideTerrain.Contains(soilMat);
        int rockFadeQueue = besideMats.Where(m => m.name.StartsWith("AB_FlatRockFade_")).Select(m => m.renderQueue).DefaultIfEmpty(-1).Max();
        Material rockFadeMat = besideMats.FirstOrDefault(m => m.name.StartsWith("AB_FlatRockFade_"));
        var rockFadeTris = CellTriangles(map, typeof(SectionLayer_ABMountainCap), massBeside, m => m == rockFadeMat);
        int rockFadeVerts = rockFadeTris.SelectMany(t => t).Distinct().Count();
        Vector3 centre = new Vector3(massBeside.x + 0.5f, 0f, massBeside.z + 0.5f);
        bool rockFadePie = rockFadeTris.Count == 8 && rockFadeTris.All(t => t.Any(v => Mathf.Abs(v.x - centre.x) < 0.001f && Mathf.Abs(v.z - centre.z) < 0.001f));
        // The fan's opaque perimeter points face the rim: a cardinal rim neighbour claims its edge's three points, a
        // diagonal one its corner, and the centre stays clear (SectionLayer_Terrain's coverage).
        bool RimAt(int dx, int dz) => CapRimTile(map, massBeside + new IntVec3(dx, 0, dz));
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
        c.Event("rim-queues", new { massRim = massRim.ToString(), tileQueue, capMaxQueue, massRimOwnQueue, cutout,
            massBeside = massBeside.ToString(), besideOwnQueue, rockFadeQueue, soilFadesOn,
            besideMaterials = besideMats.Select(m => m.name + " q" + m.renderQueue).ToArray(),
            besideTerrain = besideTerrain.Select(m => m.name + " q" + m.renderQueue).ToArray(),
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

        // Vanilla's own snow over the cap. Queue: over every cap and root fill material in the garden.
        Type sandLayerType = AccessTools.TypeByName("Verse.SectionLayer_Sand") ?? AccessTools.TypeByName("RimWorld.SectionLayer_Sand");
        int snowQueue = MatBases.Snow.renderQueue, sandMatQueue = MatBases.Sand.renderQueue;
        var capQueues = new SortedDictionary<string, int>(StringComparer.Ordinal);
        float depthWriteTop = -1f;
        var depthWriters = new SortedDictionary<string, float>(StringComparer.Ordinal);
        foreach (Section s in gardenSections)
            foreach (Type lt in new[] { capType, rootType })
            {
                SectionLayer layer = s.GetLayer(lt);
                layer.Regenerate();
                foreach (LayerSubMesh sub in layer.subMeshes)
                {
                    if (sub.material == null || sub.verts.Count == 0)
                        continue;
                    capQueues[lt.Name + ":" + sub.material.name] = sub.material.renderQueue;
                    // Cutout writes depth; the fades and pollution overlays do not.
                    if (sub.material.shader == ShaderDatabase.Cutout || sub.material.shader == ShaderDatabase.CutoutComplex)
                    {
                        float top = sub.verts.Max(v => v.y);
                        depthWriteTop = Mathf.Max(depthWriteTop, top);
                        depthWriters[lt.Name + ":" + sub.material.name] = top;
                    }
                }
            }
        int capTopQueue = capQueues.Values.DefaultIfEmpty(-1).Max();
        IntVec3 snowMass = Up(map, Thick.CenterCell);
        IntVec3 snowSoilRim = Up(map, new IntVec3(Soil.maxX, 0, Soil.minZ + 4));
        IntVec3 snowSoilIn = Up(map, new IntVec3(Soil.maxX - 1, 0, Soil.minZ + 4));
        IntVec3 snowSoilIn2 = Up(map, new IntVec3(Soil.maxX - 2, 0, Soil.minZ + 4));
        IntVec3 snowFloorRim = Up(map, new IntVec3(Floor.minX + 1, 0, Floor.minZ));
        IntVec3 snowGround = new IntVec3(origin.x + W / 2, 0, origin.z + H - 2);
        IntVec3[] snowCells = { snowMass, snowSoilRim, snowSoilIn, snowSoilIn2, snowFloorRim, snowGround };
        // Snow over the whole garden above, so the only fade at the soil rim is the one toward the drop.
        var snowArea = new CellRect(origin.x, origin.z + ABBands.CompOf(map).Slot, W, H).ExpandedBy(3).ClipInsideMap(map).Cells
            .Concat(new[] { snowGround }).ToList();
        var snowSection = map.mapDrawer.SectionAt(snowSoilRim);
        foreach (IntVec3 x in snowArea)
            map.snowGrid.SetDepth(x, 0f);
        ulong snowFlag = (ulong)MapMeshFlagDefOf.Snow;
        ulong savedFlags = snowSection.dirtyFlags;
        snowSection.dirtyFlags &= ~snowFlag;
        map.snowGrid.SetDepth(snowSoilRim, 0.5f);
        bool snowDirties = (snowSection.dirtyFlags & snowFlag) != 0;
        snowSection.dirtyFlags |= savedFlags;
        foreach (IntVec3 x in snowArea)
            map.snowGrid.SetDepth(x, 0.5f);
        var snowOn = snowCells.ToDictionary(x => x.ToString(), x => VanillaSnowAlpha(map, x));
        float snowY = VanillaSnowMesh(map, snowSoilRim)?.verts.Select(v => v.y).DefaultIfEmpty(-1f).Max() ?? -1f;
        // Toward the drop (east of the soil rim) the snow thins; on the side facing in it does not.
        Vector3 rimC = new Vector3(snowSoilRim.x + 0.5f, 0, snowSoilRim.z + 0.5f);
        int fadeCentre = VanillaSnowAlphaAt(map, snowSoilRim, rimC);
        int fadeDrop = VanillaSnowAlphaAt(map, snowSoilRim, rimC + new Vector3(0.5f, 0, 0));
        int fadeIn = VanillaSnowAlphaAt(map, snowSoilRim, rimC - new Vector3(0.5f, 0, 0));
        foreach (IntVec3 x in snowArea)
            map.snowGrid.SetDepth(x, 0f);
        var snowOff = snowCells.ToDictionary(x => x.ToString(), x => VanillaSnowAlpha(map, x));
        c.Event("vanilla-snow", new { mass = snowMass.ToString(), soilRim = snowSoilRim.ToString(), soilIn = snowSoilIn.ToString(),
            soilIn2 = snowSoilIn2.ToString(), floorRim = snowFloorRim.ToString(), ground = snowGround.ToString(), snowOn, snowOff,
            fadeCentre, fadeDrop, fadeIn, snowDirties, snowQueue, sandMatQueue, capTopQueue, capQueues, snowY, depthWriteTop, depthWriters,
            terrainAltitude = AltitudeLayer.Terrain.AltitudeFor(), sandLayer = sandLayerType?.FullName });

        // Full-map regeneration, five passes after a warm-up: the cap, the rock root fill, then vanilla's snow and
        // sand with both everywhere.
        var sections = (Section[,])AccessTools.Field(typeof(MapDrawer), "sections").GetValue(map.mapDrawer);
        List<double> Time(Type layerType)
        {
            var times = new List<double>();
            if (layerType == null)
                return times;
            for (int pass = 0; pass < 6; pass++)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                foreach (Section s in sections)
                    s.GetLayer(layerType)?.Regenerate();
                sw.Stop();
                if (pass > 0)
                    times.Add(sw.Elapsed.TotalMilliseconds);
            }
            times.Sort();
            return times;
        }
        double Median(List<double> t) => t.Count == 0 ? -1 : t[t.Count / 2];
        var capTimes = Time(capType);
        var rootTimes = Time(rootType);
        var solidTimes = Time(typeof(SectionLayer_ABStackedSolid));
        var shadeTimes = Time(typeof(SectionLayer_ABStackedShade));
        var terrainTimes = Time(typeof(SectionLayer_Terrain));
        bool sandOn = ModsConfig.OdysseyActive && sandLayerType != null;
        foreach (IntVec3 x in map.AllCells)
        {
            map.snowGrid.SetDepth(x, 0.5f);
            if (sandOn)
                map.sandGrid.SetDepth(x, 0.5f);
        }
        var snowTimes = Time(typeof(SectionLayer_Snow));
        var sandTimes = sandOn ? Time(sandLayerType) : new List<double>();
        foreach (IntVec3 x in map.AllCells)
        {
            map.snowGrid.SetDepth(x, 0f);
            if (sandOn)
                map.sandGrid.SetDepth(x, 0f);
        }
        foreach (Section s in sections)
        {
            s.GetLayer(typeof(SectionLayer_Snow))?.Regenerate();
            if (sandOn)
                s.GetLayer(sandLayerType)?.Regenerate();
        }
        double CellTestMs(string name)
        {
            var m = AccessTools.Method(capType, name);
            if (m == null || m.GetParameters().Length != 3)
                return -1;
            var f = (Func<Map, ABBandMap, IntVec3, bool>)Delegate.CreateDelegate(typeof(Func<Map, ABBandMap, IntVec3, bool>), m);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            foreach (IntVec3 x in map.AllCells)
                f(map, bands, x);
            return sw.Elapsed.TotalMilliseconds;
        }
        CellTestMs("CapDrawsOn");
        double capDrawsOnMs = CellTestMs("CapDrawsOn");
        CellTestMs("IsAtlasRimCell");
        double atlasRimCellMs = CellTestMs("IsAtlasRimCell");
        c.Event("cap-regen-ms", new { sections = sections.Length, cells = map.cellIndices.NumGridCells, capDrawsOnMs, atlasRimCellMs,
            capMedian = Median(capTimes), cap = capTimes, rootFillMedian = Median(rootTimes), rootFill = rootTimes,
            solidMedian = Median(solidTimes), solid = solidTimes, shadeMedian = Median(shadeTimes), shade = shadeTimes,
            vanillaTerrainMedian = Median(terrainTimes), vanillaTerrain = terrainTimes,
            vanillaSnowMedian = Median(snowTimes), vanillaSnow = snowTimes, vanillaSandMedian = Median(sandTimes), vanillaSand = sandTimes });

        if (c.Parameter("media", "0") == "1")
            return;
        c.Check("the mountain top beside a laid floor links to it (#19): no lip or outline faces the floor", linksFloor,
            new { floorWest = floorWest.ToString(), floorCell = floorCell.ToString() });
        c.Check("the thin rock rooftop and mountain top link to each other", thinLinksCap && capLinksThin,
            new { thinLinksCap, capLinksThin });
        foreach (var kv in shadows)
            c.Check("a drop shadow falls into open air beside " + kv.Key, kv.Value);
        foreach (var kv in haze)
            c.Check("vanilla's terrain layer draws nothing on the open air beside the " + kv.Key, kv.Value.air && kv.Value.tris == 0, kv.Value);
        c.Check("the painted laid floor at the drop is a balcony: the cap and the rock root fill draw nothing on it", balcony,
            new { cell = paintedRim.ToString(), cap = balconyCap.Count, rootFill = balconyRoot.Count });
        c.Check("the cap draws the rock's edge tile on a mountain top rim cell", massTile, new { massRim = massRim.ToString() });
        foreach (var r in rimCells)
        {
            c.Check("rim cell " + r.cell + " (" + r.terrain + ") is rock: the cap draws the edge tile there", r.tile);
            c.Check("rim cell " + r.cell + " (" + r.terrain + ") is cleared over its own terrain and under its edge tile",
                r.ownQueue > 0 && r.clearQueue > r.ownQueue && r.tileQueue > r.clearQueue, new { r.ownQueue, r.clearQueue, r.tileQueue });
        }
        c.Check("on a mountain top rim cell the edge tile is queued over the cell's own terrain", tileQueue > 0 && massRimOwnQueue > 0
            && tileQueue > massRimOwnQueue, new { tileQueue, massRimOwnQueue, materials = massRimMats.Select(m => m.name + " q" + m.renderQueue).ToArray() });
        c.Check("every cap material on that rim cell is queued below the cutout family", capMaxQueue > 0 && capMaxQueue < cutout,
            new { capMaxQueue, cutout });
        foreach (var v in vanillaTops)
        {
            c.Check("vanilla's terrain layer draws " + v.terrain + " at " + v.cell + " in its rock's rough stone material",
                v.drawn && v.roughLook, v);
        }
        c.Check("the cap draws nothing on mountain top two or more cells from a drop", deepCells.Count > 0 && deepDrawn.Count == 0,
            new { deepCells = deepCells.Count, deepDrawn });
        c.Check("on other mountain top cells with no drop beside them the cap draws only the rim's rock fade",
            innerCells > 0 && innerOther.Count == 0, new { innerCells, innerOther });
        Pollution(c, map);
        ClippedPollutionFade(c, map);
        RimRockPerSource(c, map, Up(map, new IntVec3(Soil.minX - 1, 0, Soil.minZ + 5)));
        MinedFloors(c, map);
        RockWallCorners(c, map);
        ClearSquares(c, map);
        ClearRefresh(c, map);
        c.Check("beside soil and the rim: own terrain < the rim's rock fade < vanilla's snow and sand < cutout",
            besideOwnQueue > 0 && rockFadeQueue > besideOwnQueue && snowQueue > rockFadeQueue
            && sandMatQueue == snowQueue && snowQueue < cutout,
            new { besideOwnQueue, rockFadeQueue, snowQueue, sandMatQueue, cutout });
        c.Check("vanilla's soil fade reaches onto the mountain top beside the soil", soilFadesOn,
            new { cell = massBeside.ToString(), soil = soilMat?.name, besideTerrain = besideTerrain.Select(m => m.name).ToArray() });
        c.Check("the rim's rock fade is vanilla's rough stone fade: TerrainFadeRough with its alpha-add noise",
            rockFadeMat != null && rockFadeMat.shader == ShaderDatabase.TerrainFadeRough && rockFadeAdd != null && rockFadeAdd == TexGame.AlphaAddTex,
            new { rockFadeShader, rockFadeAdd = rockFadeAdd?.name });
        c.Check("the rim's rock fade is vanilla's terrain edge fan: 9 verts and 8 triangles meeting the centre per cell",
            rockFadeVerts == 9 && rockFadePie, new { cell = massBeside.ToString(), rockFadeTris = rockFadeTris.Count, rockFadeVerts });
        c.Check("the rim's rock fade is opaque on the rim's side of the cell and clear elsewhere", rockFadeSides,
            new { cell = massBeside.ToString(), rockFadeAlpha, rockFadeRim });
        c.Check("the sand cell one row in from the rim gets the rim's rock fade, over the sand", sandRockFade > sandQueue && sandQueue > 0,
            new { sandIn = sandIn.ToString(), sandInDef = sandInDef?.defName, sandQueue, sandRockFade });
        c.Check("the cap draws no drop shadow of its own (the stacked shade is the one drop shadow)", edgeShadowSubs == 0, new { edgeShadowSubs });
        c.Check("the cap draws no cliff shading: every cap vertex is white", shadedVerts == 0,
            new { shadedVerts, shadedMats = shadedMats.ToArray() });
        c.Check("vanilla's snow and sand are queued over every cap and root fill material", snowQueue > capTopQueue && sandMatQueue > capTopQueue,
            new { snowQueue, sandMatQueue, capTopQueue, capQueues });
        c.Check("the cap's depth-writing geometry sits at or under vanilla's snow, so the snow is not depth-rejected",
            snowY > 0f && depthWriteTop > 0f && depthWriteTop <= snowY + 0.0001f, new { snowY, depthWriteTop, depthWriters });
        foreach (IntVec3 x in snowCells)
            c.Check("vanilla's snow draws at " + x + " at depth 0.5 and not at depth 0", snowOn[x.ToString()] > 0 && snowOff[x.ToString()] == 0,
                new { on = snowOn[x.ToString()], off = snowOff[x.ToString()] });
        c.Check("vanilla's snow on a soil rim cell fades toward the drop and not toward the plateau",
            fadeCentre > 0 && fadeDrop >= 0 && fadeDrop < fadeCentre && fadeIn == fadeCentre, new { fadeCentre, fadeDrop, fadeIn });
        c.Check("a snow depth change dirties the section's snow", snowDirties);
        c.Check("vanilla's snow draws below conduits", snowY > 0f && snowY < AltitudeLayer.Conduits.AltitudeFor(), new { snowY });
        TwoRocks(c, map);
        WallTopHaze(c, map, air);
        CapAcrossSectionEdge(c, map);
        // The sleeping spot and the floor's conduit stand on the laid floor at the drop, a balcony where the cap draws
        // nothing; the soil and mountain top conduits stand on the cap.
        c.Check("two rim things stand on cap cells and two on the floor balcony", thingAltitudes.Count(t => t.onBalcony) == 2
            && thingAltitudes.Count(t => !t.onBalcony) == 2, thingAltitudes.Select(t => t.thing + " " + t.cell + " " + t.onBalcony).ToArray());
        foreach (var t in thingAltitudes)
            c.Check(t.onBalcony ? "the cap draws nothing below a " + t.thing + " on the floor balcony" : "the cap draws below a " + t.thing + " on a rim cell",
                t.onBalcony ? t.capTop == -1f : t.capTop > 0f && t.capTop < t.altitude, new { t.cell, t.capTop, t.altitude, t.onBalcony });
    }

    static readonly MethodInfo capLinkedM = AccessTools.Method(typeof(SectionLayer_ABMountainCap), "Linked");
    static readonly MethodInfo capRimTileM = AccessTools.Method(typeof(SectionLayer_ABMountainCap), "IsRimTileCell");

    /// <summary>The cap's link test: Linked(map, c) on this branch, Linked(map, grid, c) on stacked-render before it.</summary>
    static bool CapLinked(Map map, IntVec3 x) => (bool)capLinkedM.Invoke(null, capLinkedM.GetParameters().Length == 2
        ? new object[] { map, x } : new object[] { map, map.terrainGrid, x });

    /// <summary>A cell the cap draws an edge tile on: IsRimTileCell where the build has it; on stacked-render before
    /// it (no IsRimTileCell), a cell where the cap draws an atlas tile.</summary>
    static bool CapRimTile(Map map, IntVec3 x) => x.InBounds(map) && (capRimTileM != null
        ? (bool)capRimTileM.Invoke(null, new object[] { map, ABBands.CompOf(map), x })
        : CapMaterialsIn(map, x).Any(IsAtlasTile));

    /// <summary>The material vanilla's terrain layer draws the cell's own terrain with (SectionLayer_Terrain.GetMaterialFor).</summary>
    static Material OwnTerrainMaterial(Map map, IntVec3 x)
    {
        TerrainDef def = map.terrainGrid.TerrainAt(x);
        if (def == null)
            return null;
        bool polluted = ModsConfig.BiotechActive && x.IsPolluted(map) && map.snowGrid.GetDepth(x) < 0.4f && x.GetSandDepth(map) < 0.4f
            && def.graphicPolluted != BaseContent.BadGraphic;
        return map.terrainGrid.GetMaterial(def, polluted, map.terrainGrid.ColorAt(x));
    }

    static bool Near(Vector3 v, IntVec3 cell) => v.x >= cell.x && v.x <= cell.x + 1 && v.z >= cell.z && v.z <= cell.z + 1;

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
        TerrainDef capTop = RT.MountainTopOf(RT.DefaultRock(map));
        try
        {
            // A. The control first: the tile polluted itself draws its rim pollution.
            Clear();
            tg.SetTerrain(at, capTop);
            tg.SetTerrain(sw, capTop);
            map.pollutionGrid.SetPolluted(at, true, silent: true);
            Flush(map);
            int controlTris = RimPolluted().Sum(q => q.tris.Count);
            map.pollutionGrid.SetPolluted(at, false, silent: true);
            map.pollutionGrid.SetPolluted(sw, true, silent: true);
            Flush(map);
            var badA = BadSubMeshes(cap.subMeshes);
            int rimVertsA = RimPolluted().Sum(q => q.verts.Count);
            c.Event("clipped-pollution-a", new { section = sec.ToString(), at = at.ToString(), sw = sw.ToString(), controlTris, rimVerts = rimVertsA, bad = badA });
            c.Check("a rim tile whose only polluted neighbour's fade is clipped away leaves no rim pollution vertices, and no cap submesh has vertices without triangles",
                controlTris > 0 && rimVertsA == 0 && badA.Count == 0, new { controlTris, rimVerts = rimVertsA, bad = badA });

            // B. The same tile between two tiles three cells away that are polluted themselves.
            IntVec3 a = at + new IntVec3(-3, 0, 0), b = at, cc = at + new IntVec3(3, 0, 0);
            Clear();
            foreach (IntVec3 x in new[] { a, b, cc, sw })
                tg.SetTerrain(x, capTop);
            map.pollutionGrid.SetPolluted(a, true, silent: true);
            map.pollutionGrid.SetPolluted(cc, true, silent: true);
            Flush(map);
            int before = RimPolluted().Sum(q => q.verts.Count);
            map.pollutionGrid.SetPolluted(sw, true, silent: true);
            Flush(map);
            var subs = RimPolluted();
            int after = subs.Sum(q => q.verts.Count);
            int inB = subs.Sum(q => q.verts.Count(v => v.x > b.x + 0.001f && v.x < b.x + 0.999f && v.z > b.z + 0.001f && v.z < b.z + 0.999f));
            bool indices = subs.All(q => q.tris.All(i => i < q.verts.Count));
            var badB = BadSubMeshes(cap.subMeshes);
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
            Flush(map);
        }
    }

    /// <summary>Pollution on an interior mountain top cell, drawn by vanilla's terrain layer as on any rough stone: the
    /// rock's polluted rough material (TerrainFadeRoughLinearAdd with the rough stone pollution overlay), not under snow
    /// or sand of 0.4 or more or while the gravship controller hides pollution, fading onto the clean top beside it.
    /// Polluted soil beside it fades on in its polluted material, and in its clean one under snow. On a polluted
    /// plateau the rim tile and the rim's rock fade one row in draw the pollution too. Needs Biotech; the sand check
    /// needs Odyssey.</summary>
    static void Pollution(Context c, Map map)
    {
        if (!ModsConfig.BiotechActive)
        {
            c.Event("rim-pollution-skipped", new { reason = "Biotech is not active" });
            return;
        }
        IntVec3 cell = Up(map, new IntVec3(Soil.minX - 1, 0, Soil.minZ + 4));
        TerrainGrid tg = map.terrainGrid;
        TerrainDef top = tg.TerrainAt(cell);
        Material topClean = tg.GetMaterial(top, false, tg.ColorAt(cell)), topPolluted = tg.GetMaterial(top, true, tg.ColorAt(cell));
        List<Material> Terrain(IntVec3 x) => LayerMaterialsIn(map, typeof(SectionLayer_Terrain), x);
        bool Polluted(List<Material> mats) => mats.Contains(topPolluted);
        bool Clean(List<Material> mats) => mats.Contains(topClean);
        PropertyInfo hide = AccessTools.Property(typeof(WorldComponent_GravshipController), "DisableDrawingPollution");
        bool hideWas = WorldComponent_GravshipController.DisableDrawingPollution;
        IntVec3 soilCell = cell + IntVec3.East;
        IntVec3 plateauRim = Up(map, new IntVec3(Soil.minX - 2, 0, Soil.minZ + 3)), plateauIn = Up(map, new IntVec3(Soil.minX - 1, 0, Soil.minZ + 5));
        var plateau = GenAdj.CellsAdjacent8Way(new TargetInfo(plateauRim, map)).Concat(GenAdj.CellsAdjacent8Way(new TargetInfo(plateauIn, map)))
            .Concat(new[] { plateauRim, plateauIn }).Where(x => x.InBounds(map)).Distinct().ToList();
        List<Material> clean = Terrain(cell);
        try
        {
            // The soil beside it fades onto the mass in its vanilla material: polluted, but clean under snow of 0.4 or
            // more.
            TerrainDef soilDef = tg.TerrainAt(soilCell);
            Material soilClean = tg.GetMaterial(soilDef, false, null), soilPolluted = tg.GetMaterial(soilDef, true, null);
            map.pollutionGrid.SetPolluted(soilCell, true);
            List<Material> soilFadePolluted = Terrain(cell);
            map.snowGrid.SetDepth(soilCell, 0.5f);
            List<Material> soilFadeSnowy = Terrain(cell);
            map.snowGrid.SetDepth(soilCell, 0f);
            map.pollutionGrid.SetPolluted(soilCell, false);
            bool pollutedFade = soilFadePolluted.Contains(soilPolluted);
            bool snowyClean = soilFadeSnowy.Contains(soilClean) && !soilFadeSnowy.Contains(soilPolluted);
            c.Event("rim-pollution-soil-fade", new { soilCell = soilCell.ToString(), soil = soilDef?.defName,
                polluted = soilFadePolluted.Select(m => m.name).ToArray(), snowy = soilFadeSnowy.Select(m => m.name).ToArray() });
            c.Check("polluted soil fades onto the mountain top beside it in its polluted material", pollutedFade && soilPolluted != soilClean);
            c.Check("polluted soil under snow of 0.4 or more fades onto the mountain top in its clean material, as vanilla", snowyClean);

            map.pollutionGrid.SetPolluted(cell, true);
            List<Material> polluted = Terrain(cell);
            List<Material> pollutedCap = CapMaterialsIn(map, cell);
            IntVec3 beside = cell + IntVec3.South;
            List<Material> besideMats = Terrain(beside);
            bool besideFade = besideMats.Contains(topPolluted) && besideMats.Contains(topClean);
            Texture burn = topPolluted.HasProperty(ShaderPropertyIDs.BurnTex) ? topPolluted.GetTexture(ShaderPropertyIDs.BurnTex) : null;
            bool vanillaShader = topPolluted.shader == ShaderTypeDefOf.TerrainFadeRoughLinearAdd.Shader;
            map.snowGrid.SetDepth(cell, 0.5f);
            List<Material> snowy = Terrain(cell);
            map.snowGrid.SetDepth(cell, 0f);
            List<Material> sandy = null;
            float sandDepth = -1f;
            if (ModsConfig.OdysseyActive)
            {
                map.sandGrid.SetDepth(cell, 0.5f);
                sandDepth = cell.GetSandDepth(map);
                sandy = Terrain(cell);
                map.sandGrid.SetDepth(cell, 0f);
            }
            hide.SetValue(null, true);
            List<Material> hidden = Terrain(cell);
            hide.SetValue(null, hideWas);
            c.Event("rim-pollution", new { cell = cell.ToString(), terrain = top?.defName,
                clean = clean.Select(m => m.name).ToArray(), polluted = polluted.Select(m => m.name).ToArray(),
                pollutedCap = pollutedCap.Select(m => m.name).ToArray(),
                snowy = snowy.Select(m => m.name).ToArray(), sandy = sandy?.Select(m => m.name).ToArray(), sandDepth,
                hidden = hidden.Select(m => m.name).ToArray(), burn = burn?.name, shader = topPolluted.shader?.name });
            c.Check("an unpolluted mountain top cell is drawn by vanilla in its clean rough material", Clean(clean) && !Polluted(clean));
            c.Check("a polluted mountain top cell is drawn by vanilla with the rough stone pollution overlay",
                Polluted(polluted) && vanillaShader && burn != null && burn.name == "RoughStonePollutionOverlay" && topPolluted != topClean,
                new { burn = burn?.name, shader = topPolluted.shader?.name });
            c.Check("the cap draws no pollution of its own on an interior mountain top cell",
                !pollutedCap.Any(m => m.name.Contains("Polluted")), new { pollutedCap = pollutedCap.Select(m => m.name).ToArray() });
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
        bool Linked(IntVec3 x) => CapLinked(map, x);
        bool RimTile(IntVec3 x) => CapRimTile(map, x);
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
    /// the cell polluted, it is clean and not polluted. Fails when the cell has no cardinal rim tile. Pollution around the cell is restored after.</summary>
    static void RimInnerBoundaryChecks(Context c, Map map, IntVec3 inner, string kind)
    {
        bool RimTile(IntVec3 x) => CapRimTile(map, x);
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
            bool rimOk = true, innerOk = true;
            foreach (IntVec3 d in dirs)
            {
                foreach (IntVec3 x in area)
                    map.pollutionGrid.SetPolluted(x, false);
                map.pollutionGrid.SetPolluted(inner + d, true);
                int p1 = EdgeAlpha(d, "AB_FlatRockFadePolluted_"), c1 = EdgeAlpha(d, "AB_FlatRockFade_");
                rimOk &= p1 == 255 && c1 == 0;
                rimPolluted.Add(new { dir = d.ToString(), polluted = p1, clean = c1 });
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
        }
        finally
        {
            foreach (var kv in was)
                map.pollutionGrid.SetPolluted(kv.Key, kv.Value);
        }
    }

    /// <summary>The rim's rock fade onto an interior mountain top cell is in the rim tile's own rock, not the cell's:
    /// with a limestone top on a cardinal rim tile and a granite top on <paramref name="inner"/>, the fade's shared
    /// edge is limestone and not granite. Fails when the cell has no cardinal rim tile. Restores the terrain after.</summary>
    static void RimRockPerSource(Context c, Map map, IntVec3 inner)
    {
        bool RimTile(IntVec3 x) => CapRimTile(map, x);
        TerrainGrid tg = map.terrainGrid;
        IntVec3 d = GenAdj.CardinalDirections.FirstOrDefault(x => RimTile(inner + x));
        IntVec3 rim = inner + d;
        ThingDef limestone = DefDatabase<ThingDef>.GetNamed("Limestone"), granite = ThingDefOf.Granite;
        TerrainDef limeTop = RT.MountainTopOf(limestone), graniteTop = RT.MountainTopOf(granite);
        bool fixture = d != IntVec3.Zero && !RimTile(inner) && RT.IsMountainTop(tg.TerrainAt(rim)) && RT.IsMountainTop(tg.TerrainAt(inner))
            && RT.RockOf(limeTop) == limestone && RT.RockOf(graniteTop) == granite;
        c.Check("the fixture has a cardinal mountain top rim tile beside the interior mass cell " + inner + ", and per-rock tops", fixture,
            new { inner = inner.ToString(), dir = d.ToString(), rim = tg.TerrainAt(rim)?.defName, cell = tg.TerrainAt(inner)?.defName });
        if (!fixture)
            return;
        TerrainDef rimWas = tg.TerrainAt(rim), innerWas = tg.TerrainAt(inner);
        tg.SetTerrain(rim, limeTop);
        tg.SetTerrain(inner, graniteTop);
        try
        {
            Vector2 mid = new Vector2(0.5f + 0.5f * d.x, 0.5f + 0.5f * d.z);
            int EdgeAlpha(string name) => CellTriangleColours(map, typeof(SectionLayer_ABMountainCap), inner, m => m != null && m.name == name)
                .SelectMany(t => t).Where(v => (new Vector2(v.pos.x - inner.x, v.pos.z - inner.z) - mid).sqrMagnitude < 1e-4f)
                .Select(v => (int)v.col.a).DefaultIfEmpty(0).Max();
            int lime = EdgeAlpha("AB_FlatRockFade_Limestone"), gran = EdgeAlpha("AB_FlatRockFade_Granite");
            c.Event("rim-rock-per-source", new { inner = inner.ToString(), dir = d.ToString(), limestone = lime, granite = gran });
            c.Check("the rim's rock fade onto the mass cell is in the rim tile's own rock, not the cell's", lime == 255 && gran == 0,
                new { limestone = lime, granite = gran });
        }
        finally
        {
            tg.SetTerrain(rim, rimWas);
            tg.SetTerrain(inner, innerWas);
        }
    }

    /// <summary>Rough-hewn floor (a rock's mining leave-terrain) keeps vanilla's look: vanilla draws it. At a drop it is treated as ground: the rock's edge tile, with a clear square under it, and one
    /// row in it gets the rim's rock fade. Restores the terrain after.</summary>
    static void MinedFloors(Context c, Map map)
    {
        TerrainGrid tg = map.terrainGrid;
        TerrainDef hewn = ThingDefOf.Granite.building.leaveTerrain;
        IntVec3 rim = Up(map, new IntVec3(Soil.minX - 2, 0, Soil.minZ + 3));
        IntVec3 inner = Up(map, new IntVec3(Soil.minX - 1, 0, Soil.minZ + 5));
        TerrainDef rimWas = tg.TerrainAt(rim), innerWas = tg.TerrainAt(inner);
        tg.SetTerrain(rim, hewn);
        tg.SetTerrain(inner, hewn);
        try
        {
            List<Material> rimMats = CapMaterialsIn(map, rim), innerMats = CapMaterialsIn(map, inner);
            List<Material> innerTerrain = LayerMaterialsIn(map, typeof(SectionLayer_Terrain), inner);
            bool vanillaInner = innerTerrain.Contains(tg.GetMaterial(hewn, false, null))
                && innerMats.All(m => m.name.StartsWith("AB_FlatRockFade"));
            bool rimTile = rimMats.Any(IsAtlasTile);
            bool clearUnder = rimMats.Any(IsClearSquare);
            bool innerFade = innerMats.Any(m => m.name.StartsWith("AB_FlatRockFade_"));
            c.Event("rim-mined-floor", new { hewn = hewn?.defName, rim = rim.ToString(), inner = inner.ToString(),
                rimWas = rimWas?.defName, innerWas = innerWas?.defName,
                rimMats = rimMats.Select(m => m.name).ToArray(), innerMats = innerMats.Select(m => m.name).ToArray() });
            c.Check("a mined floor keeps vanilla's look: vanilla draws it, and the cap adds only the rim's rock fade one row in",
                vanillaInner, new { innerTerrain = innerTerrain.Select(m => m.name).ToArray(), innerMats = innerMats.Select(m => m.name).ToArray() });
            c.Check("a mined floor at a drop is a ground rim: the rock's edge tile with a clear square under it", rimTile && clearUnder,
                new { rimTile, clearUnder });
            c.Check("a mined floor one row in from the rim gets the rim's rock fade", innerFade);
        }
        finally
        {
            tg.SetTerrain(rim, rimWas);
            tg.SetTerrain(inner, innerWas);
        }
    }

    /// <summary>A rock wall standing on mountain top: its rounded atlas corners show the open ledge beside it as vanilla
    /// draws that ledge, in the ledge's own rock and pollution (Astra's review of #164). Cases: a granite wall on a
    /// granite ledge; a granite wall beside a marble ledge (a two-rock contact); an ore wall (MineableSteel, no
    /// natural floor) on an open ledge; a polluted ledge. Restores the walls, terrain and pollution after.</summary>
    static void RockWallCorners(Context c, Map map)
    {
        Type rootType = AccessTools.TypeByName("AsAboveSoBelow.SectionLayer_ABRockRootFill");
        TerrainGrid tg = map.terrainGrid;
        IntVec3 cell = Up(map, Thick.CenterCell);
        var around = GenAdj.CellsAdjacent8Way(new TargetInfo(cell, map)).ToList();
        var terrainWas = around.ToDictionary(x => x, x => tg.TerrainAt(x));
        ThingDef marble = DefDatabase<ThingDef>.GetNamed("Marble");
        bool SameLook(Material m, Material src) => m != null && src != null && m.mainTexture == src.mainTexture && m.color == src.color
            && m.shader == src.shader;
        Building wall = null;
        // The root fill under the wall, and whether one of its materials looks like the ledge south of the wall, as
        // vanilla draws it.
        (List<Material> mats, Material ledge, bool ok) Corners(ThingDef wallDef, bool polluted)
        {
            wall?.Destroy(DestroyMode.Vanish);
            wall = (Building)GenSpawn.Spawn(wallDef, cell, map);
            wall.canChangeTerrainOnDestroyed = false;
            IntVec3 l = cell + IntVec3.South;
            TerrainDef ledgeDef = tg.TerrainAt(l);
            Material ledgeMat = tg.GetMaterial(ledgeDef, polluted && ledgeDef.graphicPolluted != BaseContent.BadGraphic, tg.ColorAt(l));
            List<Material> mats = LayerMaterialsIn(map, rootType, cell);
            return (mats, ledgeMat, mats.Any(m => SameLook(m, ledgeMat)));
        }
        object Show((List<Material> mats, Material ledge, bool ok) r) => new
        {
            ledge = r.ledge?.name + " " + r.ledge?.mainTexture?.name,
            mats = r.mats.Select(m => m.name + " " + m.mainTexture?.name + " q" + m.renderQueue).ToArray(),
        };
        try
        {
            var granite = Corners(ThingDefOf.Granite, false);
            c.Event("rim-wall-corners", new { cell = cell.ToString(), granite = Show(granite) });
            c.Check("a granite wall on a granite ledge shows the ledge, as vanilla draws it, under its rounded corners", granite.ok,
                Show(granite));

            foreach (IntVec3 x in around)
                tg.SetTerrain(x, RT.MountainTopOf(marble));
            var contact = Corners(ThingDefOf.Granite, false);
            c.Event("rim-wall-corners-contact", Show(contact));
            c.Check("a granite wall beside a marble ledge shows the marble ledge under its rounded corners, not granite",
                RT.RockOf(tg.TerrainAt(cell + IntVec3.South)) == marble && contact.ok, Show(contact));
            foreach (var kv in terrainWas)
                tg.SetTerrain(kv.Key, kv.Value);

            var ore = Corners(ThingDefOf.MineableSteel, false);
            c.Event("rim-wall-corners-ore", Show(ore));
            c.Check("an ore wall (no natural floor) on an open ledge shows the ledge under its rounded corners", ore.ok, Show(ore));

            if (ModsConfig.BiotechActive)
            {
                // Under a floor-covering edifice the polluted cell does not fade onto its clean neighbours: vanilla
                // counts it Underwall.
                IntVec3 ledge = cell + IntVec3.South;
                Material ledgePolluted = tg.GetMaterial(tg.TerrainAt(cell), true, tg.ColorAt(cell));
                map.pollutionGrid.SetPolluted(cell, true);
                List<Material> ledgeMats = LayerMaterialsIn(map, typeof(SectionLayer_Terrain), ledge);
                map.pollutionGrid.SetPolluted(cell, false);
                c.Event("rim-wall-polluted-cell", new { ledge = ledge.ToString(), mats = ledgeMats.Select(m => m.name).ToArray() });
                c.Check("pollution under a rock wall does not fade onto the clean open ledge beside it", !ledgeMats.Contains(ledgePolluted),
                    new { ledge = ledge.ToString(), mats = ledgeMats.Select(m => m.name).ToArray() });
                foreach (IntVec3 x in around)
                    map.pollutionGrid.SetPolluted(x, true);
                var polluted = Corners(ThingDefOf.Granite, true);
                c.Event("rim-wall-corners-polluted", Show(polluted));
                c.Check("a rock wall on a polluted ledge shows the polluted ledge under its rounded corners", polluted.ok, Show(polluted));
            }
        }
        finally
        {
            if (ModsConfig.BiotechActive)
            {
                map.pollutionGrid.SetPolluted(cell, false);
                foreach (IntVec3 x in around)
                    map.pollutionGrid.SetPolluted(x, false);
            }
            foreach (var kv in terrainWas)
                if (tg.TerrainAt(kv.Key) != kv.Value)
                    tg.SetTerrain(kv.Key, kv.Value);
            wall?.Destroy(DestroyMode.Vanish);
        }
    }

    /// <summary>The cap's clear square under an atlas edge tile, by material name (ABStackedWaylith.ClearCornerMaterialName),
    /// so the adapter builds against stacked-render from before it.</summary>
    static bool IsClearSquare(Material m) => m?.name == "ABClearCorner";

    /// <summary>Area of the cap's triangles in the cell with a picked material: full-cell geometry only (a triangle
    /// with its centroid in the cell).</summary>
    static float CapAreaIn(Map map, IntVec3 cell, Func<Material, bool> pick, float minTriangle = 0f, bool regenerate = true) =>
        CellTriangles(map, typeof(SectionLayer_ABMountainCap), cell, pick, regenerate).Select(TriArea).Where(a => a >= minTriangle).Sum();

    static float TriArea(Vector3[] t) => Mathf.Abs((t[1].x - t[0].x) * (t[2].z - t[0].z) - (t[2].x - t[0].x) * (t[1].z - t[0].z)) / 2f;

    /// <summary>Whether a triangle of the layer's current meshes, as last built, covers the cell's centre.</summary>
    static bool CoversNow(Map map, Type layerType, IntVec3 cell, Func<Material, bool> pick)
    {
        SectionLayer layer = map.mapDrawer.SectionAt(cell).GetLayer(layerType);
        if (layer == null)
            return false;
        float px = cell.x + 0.5f, pz = cell.z + 0.5f;
        foreach (LayerSubMesh s in layer.subMeshes)
        {
            if (!s.finalized || !pick(s.material))
                continue;
            for (int i = 0; i + 2 < s.tris.Count; i += 3)
            {
                Vector3 a = s.verts[s.tris[i]], b = s.verts[s.tris[i + 1]], d = s.verts[s.tris[i + 2]];
                float d1 = (px - b.x) * (a.z - b.z) - (a.x - b.x) * (pz - b.z);
                float d2 = (px - d.x) * (b.z - d.z) - (b.x - d.x) * (pz - d.z);
                float d3 = (px - a.x) * (d.z - a.z) - (d.x - a.x) * (pz - a.z);
                bool neg = d1 < 0 || d2 < 0 || d3 < 0, pos = d1 > 0 || d2 > 0 || d3 > 0;
                if (!(neg && pos))
                    return true;
            }
        }
        return false;
    }

    /// <summary>Every cell of the garden above: a clear square exactly under each atlas edge tile (one full-cell quad,
    /// at the cap's lowest queue), and the stacked solid pass covering every solid cell but those.</summary>
    static void ClearSquares(Context c, Map map)
    {
        var bands = ABBands.CompOf(map);
        TerrainGrid tg = map.terrainGrid;
        Type capType = typeof(SectionLayer_ABMountainCap), solidType = typeof(SectionLayer_ABStackedSolid);
        var area = new CellRect(origin.x, origin.z + bands.Slot, W, H);
        foreach (Section s in area.Cells.Select(x => map.mapDrawer.SectionAt(x)).Distinct())
        {
            s.GetLayer(capType).Regenerate();
            s.GetLayer(solidType).Regenerate();
        }
        var kinds = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var misplaced = new List<string>();
        var badSolid = new List<string>();
        int cleared = 0, covered = 0, solidCells = 0;
        int lowQueue = (int)AccessTools.Property(capType, "LowQueue").GetValue(null);
        var clearQueues = new HashSet<int>();
        foreach (Section s in area.Cells.Select(x => map.mapDrawer.SectionAt(x)).Distinct())
            foreach (LayerSubMesh sub in s.GetLayer(capType).subMeshes)
                if (IsClearSquare(sub.material) && sub.verts.Count > 0)
                    clearQueues.Add(sub.material.renderQueue);
        // Read from the meshes built above.
        foreach (IntVec3 x in area)
        {
            TerrainDef t = tg.TerrainAt(x);
            // A full atlas tile: a triangle of a whole cell's quad (corner fillers are smaller).
            bool tile = CapAreaIn(map, x, IsAtlasTile, 0.4f, regenerate: false) > 0f;
            var clearTris = CellTriangles(map, capType, x, IsClearSquare, regenerate: false);
            float clearArea = clearTris.Sum(TriArea);
            bool clear = clearTris.Count > 0;
            if (clear)
                cleared++;
            if (tile)
            {
                string kind = RT.IsMountainTop(t) ? "mountain top" : RT.IsThin(t) ? "thin rock rooftop" : "ground";
                kinds[kind] = kinds.TryGetValue(kind, out int n) ? n + 1 : 1;
            }
            if (tile != clear || (clear && (clearTris.Count != 2 || Mathf.Abs(clearArea - 1f) > 0.001f)))
                misplaced.Add(x + " " + t?.defName + " tile=" + tile + " clearTris=" + clearTris.Count + " area=" + clearArea);
            bool solid = ABBands.IsSolid(bands, tg, x);
            bool cover = CoversNow(map, solidType, x, m => m != null);
            if (solid)
                solidCells++;
            if (cover)
                covered++;
            if (cover != (solid && !tile))
                badSolid.Add(x + " " + t?.defName + " solid=" + solid + " tile=" + tile + " covered=" + cover);
        }
        c.Event("clear-squares", new { area = area.ToString(), kinds, cleared, misplaced, lowQueue, clearQueues = clearQueues.ToArray(),
            solidCells, covered, badSolid });
        c.Check("a clear square sits under every atlas edge tile in the garden and nowhere else: mountain top, thin rock rooftop and ground rims",
            misplaced.Count == 0 && kinds.Count == 3 && cleared > 0, new { kinds, cleared, misplaced });
        c.Check("the clear squares draw at the cap's lowest queue, under its tiles", clearQueues.Count == 1 && clearQueues.Contains(lowQueue),
            new { lowQueue, clearQueues = clearQueues.ToArray() });
        c.Check("the stacked solid pass skips exactly the cleared cells and covers every other solid cell", badSolid.Count == 0 && covered > 0,
            new { solidCells, covered, cleared, badSolid });
    }

    /// <summary>Live changes that add or remove a rim, each followed by normal section updates only: a granite wall on a
    /// mountain top rim cell, then mined (removed); the thin rock roof beside the thick block removed, then put back; a soil rim cell
    /// fogged, then uncovered. After each step the cell shows a clear square exactly when it has an atlas edge tile,
    /// and the solid pass covers it exactly when it does not. Restores the cells after.</summary>
    static void ClearRefresh(Context c, Map map)
    {
        var bands = ABBands.CompOf(map);
        TerrainGrid tg = map.terrainGrid;
        Type capType = typeof(SectionLayer_ABMountainCap), solidType = typeof(SectionLayer_ABStackedSolid);
        Flush(map);
        var steps = new List<object>();
        bool allOk = true;
        void Read(string step, IntVec3 x, bool rimExpected)
        {
            Flush(map);
            bool tile = CoversNow(map, capType, x, IsAtlasTile);
            bool clear = CoversNow(map, capType, x, IsClearSquare);
            bool cover = CoversNow(map, solidType, x, m => m != null);
            bool ok = tile == rimExpected && clear == rimExpected && cover == !rimExpected;
            allOk &= ok;
            steps.Add(new { step, cell = x.ToString(), terrain = tg.TerrainAt(x)?.defName, rimExpected, tile, clear, solidCover = cover, ok });
        }
        // Mine: a natural rock wall on a mountain top rim cell, then removed as mining removes it.
        IntVec3 wallAt = Up(map, new IntVec3(Thick.maxX, 0, Thick.minZ + 1));
        Read("mine: before", wallAt, true);
        Thing wall = GenSpawn.Spawn(ThingDefOf.Granite, wallAt, map);
        Read("mine: rock wall stands", wallAt, false);
        wall.Destroy(DestroyMode.Vanish);
        Read("mine: wall mined", wallAt, true);
        // Roof: the thin rock roof over the ground cell east in the thin block, removed, opens that cell above, so the
        // mountain top cell east of it (the thick block's west column) gets a drop; putting the roof back closes it.
        IntVec3 groundCell = new IntVec3(Thin.maxX, 0, Thin.minZ + 1);
        IntVec3 opened = Up(map, groundCell), eastOf = opened + IntVec3.East;
        TerrainDef openedWas = tg.TerrainAt(opened);
        RoofDef roofWas = map.roofGrid.RoofAt(groundCell);
        try
        {
            Read("roof: before", eastOf, false);
            map.roofGrid.SetRoof(groundCell, null);
            map.roofCollapseBuffer.Clear();
            Read("roof: removed (" + tg.TerrainAt(opened)?.defName + " above)", eastOf, true);
            map.roofGrid.SetRoof(groundCell, roofWas);
            Read("roof: put back (" + tg.TerrainAt(opened)?.defName + " above)", eastOf, false);
        }
        finally
        {
            if (map.roofGrid.RoofAt(groundCell) != roofWas)
                map.roofGrid.SetRoof(groundCell, roofWas);
            if (tg.TerrainAt(opened) != openedWas)
                tg.SetTerrain(opened, openedWas);
        }
        // Fog: a soil rim cell fogged, then uncovered.
        IntVec3 fogAt = Up(map, new IntVec3(Soil.maxX, 0, Soil.minZ + 3));
        Read("fog: before", fogAt, true);
        map.fogGrid.Refog(CellRect.SingleCell(fogAt));
        Read("fog: fogged", fogAt, false);
        map.fogGrid.Unfog(fogAt);
        Read("fog: uncovered", fogAt, true);
        Flush(map);
        c.Event("clear-refresh", steps);
        c.Check("a rim added or removed by mining, a roof change or fog moves the clear square and the solid pass's gap together, through normal section updates",
            allOk, steps);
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
    static List<Vector3[]> CellTriangles(Map map, Type layerType, IntVec3 cell, Func<Material, bool> pick, bool regenerate = true) =>
        CellTriangleColours(map, layerType, cell, pick, regenerate).Select(t => t.Select(v => v.pos).ToArray()).ToList();

    /// <summary><see cref="CellTriangles"/> with each vertex's colour.</summary>
    static List<(Vector3 pos, Color32 col)[]> CellTriangleColours(Map map, Type layerType, IntVec3 cell, Func<Material, bool> pick, bool regenerate = true)
    {
        var tris = new List<(Vector3 pos, Color32 col)[]>();
        SectionLayer layer = layerType == null ? null : map.mapDrawer.SectionAt(cell).GetLayer(layerType);
        if (layer == null)
            return tris;
        if (regenerate)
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

    /// <summary>True when the stacked drop shadow darkens a vertex inside the cell or on its edge (not only at a
    /// corner).</summary>
    static bool ShadowIn(Map map, IntVec3 cell)
    {
        SectionLayer layer = map.mapDrawer.SectionAt(cell).GetLayer(typeof(SectionLayer_ABStackedShade));
        if (layer == null)
            return false;
        layer.Regenerate();
        foreach (LayerSubMesh sub in layer.subMeshes)
        {
            if (sub.material == null || sub.material.name != "ABStackedShade")
                continue;
            for (int i = 0; i < sub.verts.Count && i < sub.colors.Count; i++)
            {
                Vector3 v = sub.verts[i];
                if (v.x >= cell.x && v.x <= cell.x + 1 && v.z >= cell.z && v.z <= cell.z + 1 && sub.colors[i].a > 0
                    && (v.x > cell.x && v.x < cell.x + 1 || v.z > cell.z && v.z < cell.z + 1))
                    return true;
            }
        }
        return false;
    }

    /// <summary>Submeshes with vertices but no triangles (they fail to cook), colours not matching vertices, or a
    /// triangle index past the vertices.</summary>
    static List<string> BadSubMeshes(IEnumerable<LayerSubMesh> subs) => subs
        .Where(q => q.verts.Count > 0 && q.tris.Count == 0 || q.colors.Count != 0 && q.colors.Count != q.verts.Count || q.tris.Any(i => i >= q.verts.Count))
        .Select(q => (q.material?.name ?? "null") + " v" + q.verts.Count + " t" + q.tris.Count + " c" + q.colors.Count).ToList();

    /// <summary>Regenerates every dirty section through vanilla's own update.</summary>
    static void Flush(Map map)
    {
        foreach (Section s in ((Section[,])AccessTools.Field(typeof(MapDrawer), "sections").GetValue(map.mapDrawer)))
            s.TryUpdate(CellRect.WholeMap(map));
    }

    /// <summary>Two rocks on one mountain top, laid out the same way whatever the map's own rock: in the soil block's
    /// west mass, rows 1 to 4 become granite tops and row 5 marble tops (both columns). Vanilla draws each cell in its
    /// own rock's rough stone, and the higher precedence rock's own material fans onto the lower rock's cell beside it
    /// (row 4) and not onto a cell of the same lower rock out of the higher rock's reach (row 2). Restores the cells
    /// after.</summary>
    static void TwoRocks(Context c, Map map)
    {
        TerrainGrid tg = map.terrainGrid;
        ThingDef granite = ThingDefOf.Granite, marble = DefDatabase<ThingDef>.GetNamedSilentFail("Marble");
        TerrainDef graniteTop = RT.MountainTopOf(granite), marbleTop = marble != null ? RT.MountainTopOf(marble) : null;
        bool graniteHigher = marbleTop != null && graniteTop.renderPrecedence > marbleTop.renderPrecedence;
        TerrainDef highTop = graniteHigher ? graniteTop : marbleTop, lowTop = graniteHigher ? marbleTop : graniteTop;
        int[] cols = { Soil.minX - 2, Soil.minX - 1 };
        var lowCells = cols.SelectMany(x => Enumerable.Range(1, 4).Select(dz => Up(map, new IntVec3(x, 0, Soil.minZ + dz)))).ToList();
        var highCells = cols.Select(x => Up(map, new IntVec3(x, 0, Soil.minZ + 5))).ToList();
        IntVec3 high = highCells[1], into = high + IntVec3.South, control = into + IntVec3.South * 2;
        var all = lowCells.Concat(highCells).ToList();
        bool fixture = marbleTop != null && RT.RockOf(marbleTop) == marble && RT.RockOf(graniteTop) == granite
            && all.All(x => RT.IsMountainTop(tg.TerrainAt(x)));
        c.Check("the fixture has per-rock granite and marble mountain tops and a mass of mountain top to lay them on", fixture,
            new { graniteTop = graniteTop?.defName, marbleTop = marbleTop?.defName, cells = all.Select(x => tg.TerrainAt(x)?.defName).ToArray() });
        if (!fixture)
            return;
        var was = all.ToDictionary(x => x, x => tg.TerrainAt(x));
        try
        {
            foreach (IntVec3 x in lowCells) tg.SetTerrain(x, lowTop);
            foreach (IntVec3 x in highCells) tg.SetTerrain(x, highTop);
            ThingDef highRock = RT.RockOf(highTop), lowRock = RT.RockOf(lowTop);
            Material highMat = tg.GetMaterial(highTop, false, null), lowMat = tg.GetMaterial(lowTop, false, null);
            Material highRough = tg.GetMaterial(highRock.building.naturalTerrain, false, null);
            Material lowRough = tg.GetMaterial(lowRock.building.naturalTerrain, false, null);
            List<Material> Terrain(IntVec3 x) => LayerMaterialsIn(map, typeof(SectionLayer_Terrain), x);
            List<Material> h = Terrain(high), m = Terrain(into), k = Terrain(control);
            bool own = h.Contains(highMat) && highMat.mainTexture == highRough.mainTexture && highMat.color == highRough.color
                && k.Contains(lowMat) && !k.Contains(highMat) && lowMat.mainTexture == lowRough.mainTexture && lowMat.color == lowRough.color
                && highMat.color != lowMat.color;
            int fan = CellTriangles(map, typeof(SectionLayer_Terrain), into, x => x == highMat).Count;
            int controlFan = CellTriangles(map, typeof(SectionLayer_Terrain), control, x => x == highMat).Count;
            bool controlSame = tg.TerrainAt(control) == lowTop && tg.TerrainAt(into) == lowTop;
            bool higher = highTop.renderPrecedence > lowTop.renderPrecedence;
            bool blend = highMat != lowMat && higher && controlSame && fan > 0 && controlFan == 0;
            c.Event("two-rocks", new { mapRock = RT.DefaultRock(map)?.defName, high = highTop.defName, low = lowTop.defName,
                highCell = high.ToString(), into = into.ToString(), control = control.ToString(), distinct = highMat != lowMat,
                controlSame, fan, controlFan, highPrecedence = highTop.renderPrecedence, lowPrecedence = lowTop.renderPrecedence,
                highMats = h.Select(x => x.name).ToArray(), intoMats = m.Select(x => x.name).ToArray(), controlMats = k.Select(x => x.name).ToArray() });
            c.Check("a mountain top of two rocks is drawn by vanilla in each cell's own rock's rough stone", own,
                new { highMats = h.Select(x => x.name).ToArray(), controlMats = k.Select(x => x.name).ToArray() });
            c.Check("vanilla blends two rocks' mountain tops at their border: the higher precedence rock's own material fans onto the lower rock's cell beside it and not onto a cell of the lower rock out of its reach",
                blend, new { distinct = highMat != lowMat, higher, controlSame, fan, controlFan });
        }
        finally
        {
            foreach (var kv in was) tg.SetTerrain(kv.Key, kv.Value);
        }
    }

    /// <summary>Wooden walls on the ground under the open air south of the mixed ground rim (soil, rich soil, sand) put a
    /// wall top above each; vanilla's terrain layer draws nothing of the ground beside it on a wall top, so the wall
    /// below shows. Removes the walls after, which puts the open air back.</summary>
    static void WallTopHaze(Context c, Map map, TerrainDef air)
    {
        TerrainGrid tg = map.terrainGrid;
        TerrainDef wallTop = T("AB_WallTop");
        var ground = Enumerable.Range(0, Soil.Width).Select(i => new IntVec3(Soil.minX + i, 0, Soil.minZ - 1)).ToList();
        var walls = new List<Thing>();
        try
        {
            foreach (IntVec3 x in ground)
                walls.Add(GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.WoodLog), x, map));
            var cells = ground.Select(x => new
            {
                cell = Up(map, x).ToString(),
                beside = tg.TerrainAt(Up(map, x + IntVec3.North))?.defName,
                terrain = tg.TerrainAt(Up(map, x))?.defName,
                tris = CellTriangles(map, typeof(SectionLayer_Terrain), Up(map, x), m => m != MatBases.ShadowMask).Count,
                mats = LayerMaterialsIn(map, typeof(SectionLayer_Terrain), Up(map, x)).Select(m => m.name).ToArray(),
            }).ToList();
            c.Event("wall-top-haze", new { precedence = wallTop.renderPrecedence, cells });
            c.Check("a wall on the ground below open air puts a wall top above it", cells.All(x => x.terrain == wallTop.defName),
                cells.Select(x => x.cell + " " + x.terrain).ToArray());
            c.Check("vanilla's terrain layer draws nothing of the ground rim beside a wall top on it (soil, rich soil, sand)",
                cells.All(x => x.tris == 0), cells.Select(x => x.cell + " beside " + x.beside + ": " + x.tris).ToArray());
        }
        finally
        {
            foreach (Thing w in walls)
                if (w.Spawned) w.Destroy();
        }
        c.Check("removing the walls puts the open air back", ground.All(x => tg.TerrainAt(Up(map, x)) == air),
            ground.Select(x => Up(map, x) + " " + tg.TerrainAt(Up(map, x))?.defName).ToArray());
        Flush(map);
    }

    /// <summary>The cap triangles with a picked material whose centroid is in the cell, as last built (no
    /// regeneration), or -1 when the layer is missing.</summary>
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

    /// <summary>A mountain top block across a section edge on +1, with a soil cell and a mass cell one in from the edge
    /// on the west. Opening the cell one in on the east (two from them) makes the edge cell a rim, which brings the
    /// rim's rock fade onto both. Vanilla dirties only the cells beside a terrain change, so the west section needs the
    /// rim signal's reach. Runs through vanilla's own section update. Restores open air after.</summary>
    static void CapAcrossSectionEdge(Context c, Map map)
    {
        TerrainGrid tg = map.terrainGrid;
        ABBandMap bands = ABBands.CompOf(map);
        TerrainDef air = ABDefOf.AB_OpenAir;
        TerrainDef top = RT.MountainTopOf(RT.DefaultRock(map));
        CellRect band = bands.RectOfBand(bands.surfaceBand + 1);
        IntVec3 corner = IntVec3.Invalid;
        for (int bx = Section.Size; bx + 6 < map.Size.x && !corner.IsValid; bx += Section.Size)
            for (int bz = (band.minZ / Section.Size + 1) * Section.Size; bz + 6 <= band.maxZ && !corner.IsValid; bz += Section.Size)
                if (bz - 4 >= band.minZ && CellRect.FromLimits(bx - 4, bz - 4, bx + 6, bz + 6).Cells
                        .All(x => tg.TerrainAt(x) == air && x.GetThingList(map).Count == 0 && !bands.InGutter(x)))
                    corner = new IntVec3(bx, 0, bz);
        if (!corner.IsValid)
        {
            c.Check("a section corner on +1 with open air 4-6 cells around it exists for the cross-section check", false);
            return;
        }
        int bx0 = corner.x, z0 = corner.z + 3;
        CellRect block = CellRect.FromLimits(bx0 - 4, z0 - 3, bx0 + 2, z0 + 3);
        IntVec3 soil = new IntVec3(bx0 - 1, 0, z0), mass = new IntVec3(bx0 - 1, 0, z0 + 1), open = new IntVec3(bx0 + 1, 0, z0);
        var fogged = block.Cells.Where(x => map.fogGrid.IsFogged(x)).ToList();
        foreach (IntVec3 x in block)
        {
            tg.SetTerrain(x, top);
            map.fogGrid.Unfog(x);
        }
        tg.SetTerrain(soil, TerrainDefOf.Soil);
        Flush(map);
        try
        {
            bool IsRockFade(Material m) => m?.name != null && m.name.StartsWith("AB_FlatRockFade_");
            int[] Read() => new[] { TrisIn(map, typeof(SectionLayer_ABMountainCap), soil, IsRockFade), TrisIn(map, typeof(SectionLayer_ABMountainCap), mass, IsRockFade) };
            int[] before = Read();
            tg.SetTerrain(open, air);
            Flush(map);
            int[] opened = Read();
            tg.SetTerrain(open, top);
            Flush(map);
            int[] closed = Read();
            string[] what = { "rock fade on soil", "rock fade on mass" };
            var parts = Enumerable.Range(0, 2).Select(i => new
            {
                what = what[i], before = before[i], opened = opened[i], closed = closed[i],
                ok = before[i] == 0 && opened[i] > 0 && closed[i] == 0,
            }).ToArray();
            c.Event("cap-across-section-edge", new { soil = soil.ToString(), mass = mass.ToString(), open = open.ToString(), parts });
            c.Check("opening a cell two across a section edge brings the rim's rock fade there, and closing it removes it",
                parts.All(p => p.ok), parts);
            // The solid pass across the section line: opening the first cell of the east section makes the mass cell
            // beside it, in the west section, an atlas rim; closing it makes it interior again.
            IntVec3 edgeOpen = new IntVec3(bx0, 0, mass.z);
            Type solidType = typeof(SectionLayer_ABStackedSolid);
            (bool clear, bool cover) Solid() => (CoversNow(map, typeof(SectionLayer_ABMountainCap), mass, IsClearSquare), CoversNow(map, solidType, mass, m => m != null));
            var sBefore = Solid();
            tg.SetTerrain(edgeOpen, air);
            Flush(map);
            var sOpened = Solid();
            tg.SetTerrain(edgeOpen, top);
            Flush(map);
            var sClosed = Solid();
            bool solidOk = !sBefore.clear && sBefore.cover && sOpened.clear && !sOpened.cover && !sClosed.clear && sClosed.cover;
            var solidParts = new { mass = mass.ToString(), opened = edgeOpen.ToString(), sameSection = map.mapDrawer.SectionAt(mass) == map.mapDrawer.SectionAt(edgeOpen),
                before = sBefore.ToString(), afterOpen = sOpened.ToString(), afterClose = sClosed.ToString() };
            c.Event("solid-across-section-edge", solidParts);
            c.Check("the solid pass follows a change across a section line: opening the cell beside a mass cell in the next section takes it out of the solid pass (and the cap clears it), and closing it puts it back",
                solidOk && !solidParts.sameSection, solidParts);
        }
        finally
        {
            foreach (IntVec3 x in block)
                tg.SetTerrain(x, air);
            foreach (IntVec3 x in fogged)
                map.fogGrid.Refog(CellRect.SingleCell(x));
            Flush(map);
        }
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
        // "walls": wooden walls on the ground under the open air south of the mixed ground rim, so wall tops sit
        // beside it.
        if (c.Parameter("walls", "0") == "1")
        {
            for (int i = 0; i < Soil.Width; i++)
                GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.WoodLog), new IntVec3(Soil.minX + i, 0, Soil.minZ - 1), map);
            Add("wall-top", new IntVec3(Soil.minX + 2, 0, Soil.minZ - 1), 3f);
        }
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
        // "sand" (Odyssey): that sand depth on the garden's upper cells.
        string sandDepth = c.Parameter("sand", "");
        if (sandDepth != "" && ModsConfig.OdysseyActive)
        {
            float depth = float.Parse(sandDepth, System.Globalization.CultureInfo.InvariantCulture);
            foreach (IntVec3 x in new CellRect(origin.x, origin.z + bands.Slot, W, H).ExpandedBy(3).ClipInsideMap(map))
                map.sandGrid.SetDepth(x, depth);
        }
        c.Event("media-snow", new { snow, sand = sandDepth });
        Add("plateau-drop", Soil.CenterCell, 5.5f);
        // "rocks": the thick block's north row and the thin block in marble, for two rocks side by side.
        if (c.Parameter("rocks", "0") == "1" && DefDatabase<ThingDef>.GetNamedSilentFail("Marble") is ThingDef marble)
        {
            foreach (IntVec3 x in Enumerable.Range(0, Thick.Width).Select(i => new IntVec3(Thick.minX + i, 0, Thick.maxZ)))
                map.terrainGrid.SetTerrain(Up(map, x), RT.MountainTopOf(marble));
            foreach (IntVec3 x in Thin)
                map.terrainGrid.SetTerrain(Up(map, x), RT.ThinOf(marble));
        }
        // "pollute" (Biotech): the soil block's west half and the thick block.
        if (c.Parameter("pollute", "0") == "1" && ModsConfig.BiotechActive)
        {
            foreach (IntVec3 x in new CellRect(SoilBlock.minX, SoilBlock.minZ, 4, 8).Cells.Concat(Thick.Cells))
                map.pollutionGrid.SetPolluted(Up(map, x), true, silent: true);
        }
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
                    ok = RT.IsMountainTop(tg.TerrainAt(at)) && at.GetEdifice(map) == null && !map.fogGrid.IsFogged(at)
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
            if (ABBands.ShowsBelow(t) || RT.IsMountainTop(t) || ABBands.IsRooftop(t) || x.GetEdifice(map) != null)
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
        // "snowcmp": the soil block photographed without and then with snow over the whole garden, same framing.
        if (c.Parameter("snowcmp", "0") == "1")
        {
            var area = new CellRect(origin.x, origin.z + bands.Slot, W, H).ExpandedBy(3).ClipInsideMap(map).Cells.ToList();
            IntVec3 at = Up(map, new IntVec3(Soil.maxX - 1, 0, Soil.minZ + 2));
            shots.Add(new RimShots.Shot { centre = at, size = 4f, name = "snowcmp-off" + tag, pre = () => { foreach (IntVec3 x in area) map.snowGrid.SetDepth(x, 0f); } });
            shots.Add(new RimShots.Shot { centre = at, size = 4f, name = "snowcmp-on" + tag, pre = () => { foreach (IntVec3 x in area) map.snowGrid.SetDepth(x, 0.6f); } });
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
                    : t == ABDefOf.AB_OpenAir ? '.' : t == ABDefOf.AB_WallTop ? 'w' : RT.IsMountainTop(t) ? 'M'
                    : RT.IsThin(t) ? 't' : t == ABDefOf.AB_RoofSurface ? 'r'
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

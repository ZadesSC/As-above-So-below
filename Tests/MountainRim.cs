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

        // The per-rock defs carry the generic def's settings as patched. With patchProbe=1 the mod under test also
        // holds Tests/TestDefs/RockTopsPatch.xml in its Patches folder, which sets isPaintable and takeFootprints on
        // both generic defs (both false in our XML).
        bool probe = c.Parameter("patchProbe", "0") == "1";
        var mismatch = new List<string>();
        int perRock = 0;
        foreach (TerrainDef t in DefDatabase<TerrainDef>.AllDefs)
        {
            if (RT.IsGeneric(t) || !(RT.IsMountainTop(t) || RT.IsThin(t)))
                continue;
            perRock++;
            TerrainDef g = RT.Named(RT.IsThin(t) ? "AB_ThinRockRooftop" : "AB_MountainTop");
            if (t.isPaintable != g.isPaintable || t.takeFootprints != g.takeFootprints || t.passability != g.passability
                || t.pathCost != g.pathCost || t.renderPrecedence != g.renderPrecedence || t.texturePath != g.texturePath
                || !t.affordances.SequenceEqual(g.affordances) || t.affordances == g.affordances)
                mismatch.Add(t.defName);
        }
        c.Event("rock-tops-template", new { probe, perRock, mismatch,
            genericPaintable = new[] { RT.Named("AB_MountainTop").isPaintable, RT.Named("AB_ThinRockRooftop").isPaintable },
            genericFootprints = new[] { RT.Named("AB_MountainTop").takeFootprints, RT.Named("AB_ThinRockRooftop").takeFootprints } });
        c.Check("every per-rock top carries its generic def's settings (own list copies)", perRock > 0 && mismatch.Count == 0,
            new { perRock, mismatch = mismatch.Take(12).ToArray() });
        if (probe)
            c.Check("the test patch reached the generic defs and every per-rock top",
                RT.Named("AB_MountainTop").isPaintable && RT.Named("AB_ThinRockRooftop").isPaintable
                && RT.Named("AB_MountainTop").takeFootprints && RT.Named("AB_ThinRockRooftop").takeFootprints
                && DefDatabase<TerrainDef>.AllDefs.Where(t => !RT.IsGeneric(t) && (RT.IsMountainTop(t) || RT.IsThin(t)))
                    .All(t => t.isPaintable && t.takeFootprints));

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

// Review round 2 of PR #159: the dev "Hot reload defs" action must keep the per-rock tops' identity.
//
//   aasb.rock-tops-hot-reload  In Setup, on the generated map, records every per-rock top's short hash and how many
//                              cells of each are on the map, then queues PlayDataLoader.HotReloadDefs() (the API
//                              behind the dev action). The framework waits for queued long events before warm-up, so
//                              the hot reload finishes before Assert and before the framework writes its save. Assert
//                              checks the hot reload ran and the hashes are unchanged, nonzero and unique among
//                              terrain defs; the save then happens after the hot reload. After the reload the same
//                              hashes and the count of each per-rock top on the map must hold. Saves key terrain by
//                              short hash, so a reset hash breaks the save. Same fixture and parameters as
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
            marked.description = Marker;
        PlayDataLoader.HotReloadDefs();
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
        CheckSame(c, "before-save", Counts(c.Map));
    }

    public override void AfterReload(Context c)
    {
        CheckSame(c, "after-reload", Counts(c.Map));
    }
}

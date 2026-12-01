using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AsAboveSoBelow;
using RimWorld.Planet;
using HarmonyLib;
using RimWorld;
using Rwtf;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;

// Issue #44: every floor's edge is a map edge. Standalone rwtf adapter (Harmony + this mod). Build with
// `rwtf build --adapter Tests/FloorEdges.cs`. Host config: fixtureMode "scenario", progression "native-frames-v1",
// fixtureContract mirrors FloorEdgesFixture.Contract (or VanillaEdgesFixture.Contract for the control case).
// Set parameter "media" to "1" on a `--rendered` run to save screenshots and video frames.
//
//   aasb.floor-edges.exits    The #44 map: the ground floor's x sides and top rows are rock and only five cells
//                             of its bottom seam row are open. A best-exit group, a random-exit group and a pawn
//                             already standing on the seam all leave through the seam; a visitor in a sealed
//                             basement pocket takes the ladder up and leaves the same way.
//   aasb.floor-edges.dig      A raider walled into a rock ring on the ground floor digs out (vanilla's dig rule)
//                             and leaves; a raider in a fully sealed, rock-roofed basement pocket stays put without
//                             job spam; a raider's animal behind a ladder it cannot use is not sent to dig toward
//                             the floor above, while a wild animal that can use it walks up. An opened x side keeps
//                             vanilla's choice for a group standing beside it.
//   aasb.floor-edges.rooms    A roofed room touching a floor edge is outdoors, the same room one row in is a proper
//                             room; a basement pocket on the seam row is in an edge district. Flipping the edge mode
//                             in place matches a full region rebuild, and vanilla's own edge is never cleared.
//   aasb.floor-edges.vanilla  Control on an ordinary map: exits land on vanilla's map edge and region edge flags are
//                             vanilla's.
//
// Map: 192 x 192, three floors of 62 rows in 64-row slots. Floor 0 (z 0..61) is a solid rock basement with pockets,
// floor 1 (z 64..125) the ground floor, floor 2 (z 128..189) open sky.
public sealed class FloorEdgesFixture : FixtureProvider
{
    public const int GroundMinZ = 64;
    public const int GroundMaxZ = 125;
    public const int GapMinX = 100;
    public const int GapMaxX = 104;

    // Basement pockets (inclusive rects on floor 0).
    public static readonly CellRect LadderPocket = CellRect.FromLimits(20, 20, 28, 28);
    public static readonly CellRect SealedPocket = CellRect.FromLimits(40, 20, 46, 26);
    public static readonly CellRect AnimalPocket = CellRect.FromLimits(60, 20, 68, 28);
    public static readonly CellRect SeamRoom = CellRect.FromLimits(80, 55, 86, 61);
    public static readonly CellRect InnerRoom = CellRect.FromLimits(90, 48, 96, 54);
    public static readonly CellRect SideRoom = CellRect.FromLimits(0, 30, 5, 35);
    public static readonly IntVec3 VisitorLadder = new IntVec3(24, 0, 24);
    public static readonly IntVec3 AnimalLadder = new IntVec3(64, 0, 24);

    public override FixtureContract Contract => new FixtureContract
    {
        Id = "aasb-floor-edges",
        Version = "1",
        Intent = "3-floor AASB map whose ground floor is sealed except five seam cells (issue #44 shape)",
        HorizonTicks = 30000,
        Capabilities = new[] { "generated-map", "environment", "save-reload" },
        Interventions = new[]
        {
            "configured-three-bands", "normal-aasb-band-generation-after-layout", "storyteller-disabled",
            "random-diseases-disabled", "random-mental-states-disabled", "fixed-weather-temperature",
            "ambient-wildlife-disabled", "setup-pawn-world-retirement", "unused-generated-map-retirement",
            "ground-floor-cleared-and-sealed", "solid-basement-with-pockets", "player-ladders",
        },
        Invariants = new Dictionary<string, double> { { "mapWidth", 192 }, { "bands", 3 }, { "gapCells", 5 } },
    };

    public override void Setup(Context c)
    {
        var settings = AccessTools.Property(AccessTools.TypeByName("AsAboveSoBelow.ABMod"), "Settings").GetValue(null);
        var multiLevel = AccessTools.Field(settings.GetType(), "multiLevel");
        var old = multiLevel.GetValue(settings);
        multiLevel.SetValue(settings, false);
        try
        {
            new MapRecipe { Size = 192, Seed = 44044, Biome = "Desert", Weather = "Clear", Temperature = 21 }.Generate(c);
        }
        finally
        {
            multiLevel.SetValue(settings, old);
        }

        foreach (var extra in Find.Maps.Where(m => m != c.Map).ToList())
        {
            foreach (var pawn in extra.mapPawns.AllPawnsSpawned.ToList())
                Retire(pawn);
            Current.Game.DeinitAndRemoveMap(extra, false);
        }

        c.ConfigureEnvironment(new EnvironmentPolicy
        {
            Weather = "Clear", OutdoorC = 21, Storyteller = false, RandomDiseases = false,
            RandomMentalStates = false, SuppressWildlife = true,
        });
        foreach (var pawn in c.Map.mapPawns.AllPawnsSpawned.ToList())
            Retire(pawn);

        var bands = ABBands.CompOf(c.Map);
        bands.Setup(3, 62, 1);
        AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABBandedGeneration"), "Carve")
            .Invoke(null, new object[] { c.Map, bands });
        bands.FinalizeInit();
        bands.Open(0); // the basement view is refused until a level has been dug into

        var roofSync = AccessTools.Field(AccessTools.TypeByName("AsAboveSoBelow.ABSkySync"), "Suspended");
        var priorRoofSync = roofSync.GetValue(null);
        roofSync.SetValue(null, true);
        try
        {
            Layout(c);
        }
        finally
        {
            roofSync.SetValue(null, priorRoofSync);
        }

        c.Map.roofCollapseBuffer.Clear();
        c.Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
        Link(c, "AB2_LadderUp", VisitorLadder);
        Link(c, "AB2_LadderUp", AnimalLadder);
        c.Map.roofCollapseBuffer.Clear();
    }

    private static void Layout(Context c)
    {
        Map map = c.Map;
        var gravel = c.Def<TerrainDef>("Gravel");
        var granite = c.Def<ThingDef>("Granite");

        // Ground floor: open gravel, no roof, explored; then the #44 seal.
        foreach (var cell in CellRect.FromLimits(0, GroundMinZ, map.Size.x - 1, GroundMaxZ))
        {
            Clear(map, cell);
            map.terrainGrid.SetTerrain(cell, gravel);
            map.roofGrid.SetRoof(cell, null);
            map.fogGrid.Unfog(cell);
        }
        foreach (var cell in CellRect.FromLimits(0, GroundMinZ, map.Size.x - 1, GroundMaxZ))
        {
            bool side = cell.x <= 1 || cell.x >= map.Size.x - 2;
            bool top = cell.z >= GroundMaxZ - 1;
            bool seam = cell.z <= GroundMinZ + 1 && (cell.x < GapMinX || cell.x > GapMaxX);
            if (side || top || seam)
                GenSpawn.Spawn(granite, cell, map);
        }

        // Basement: solid granite under a thick rock roof, so no generated cavern reaches a pocket or an edge.
        foreach (var cell in CellRect.FromLimits(0, 0, map.Size.x - 1, 61))
        {
            map.roofGrid.SetRoof(cell, RoofDefOf.RoofRockThick);
            Building edifice = cell.GetEdifice(map);
            if (edifice != null && edifice.def.building != null && edifice.def.building.isNaturalRock)
                continue;
            Clear(map, cell);
            map.terrainGrid.SetTerrain(cell, gravel);
            GenSpawn.Spawn(granite, cell, map);
        }
        foreach (var pocket in new[] { LadderPocket, SealedPocket, AnimalPocket, SeamRoom, InnerRoom, SideRoom })
        {
            foreach (var cell in pocket)
            {
                Clear(map, cell);
                map.terrainGrid.SetTerrain(cell, gravel);
                map.roofGrid.SetRoof(cell, RoofDefOf.RoofRockThick);
                map.fogGrid.Unfog(cell);
            }
        }
    }

    internal static void Clear(Map map, IntVec3 cell)
    {
        foreach (var t in cell.GetThingList(map).ToList())
        {
            if (t is Pawn p)
                Retire(p);
            else if (t.def.destroyable)
                t.Destroy();
            else
                t.DeSpawn();
        }
    }

    private static void Link(Context c, string defName, IntVec3 at)
    {
        var def = c.Def<ThingDef>(defName);
        var thing = ThingMaker.MakeThing(def, GenStuff.DefaultStuffFor(def));
        thing.SetFactionDirect(Faction.OfPlayer);
        GenSpawn.Spawn(thing, at, c.Map);
    }

    public override void Validate(Context c, string stage)
    {
        var bands = ABBands.CompOf(c.Map);
        int gap = 0;
        for (int x = GapMinX; x <= GapMaxX; x++)
        {
            if (new IntVec3(x, 0, GroundMinZ).Standable(c.Map))
                gap++;
        }
        var pass = c.Map.Size.x == 192 && bands != null && bands.bandCount == 3 && bands.surfaceBand == 1 && gap == 5;
        c.Check("fixture " + stage, pass, new { gap });
        c.Event("fixture-validation", new { stage, supported = true, passed = pass, invariants = Contract.Invariants });
    }

    internal static void Retire(Pawn pawn)
    {
        pawn.GetLord()?.Notify_PawnLost(pawn, PawnLostCondition.ExitedMap);
        pawn.ownership?.UnclaimAll();
        pawn.jobs?.StopAll();
        pawn.DeSpawn();
        Find.WorldPawns.PassToWorld(pawn, PawnDiscardDecideMode.KeepForever);
    }
}

/// <summary>An ordinary (non-banded) map for the control case.</summary>
public sealed class VanillaEdgesFixture : FixtureProvider
{
    public override FixtureContract Contract => new FixtureContract
    {
        Id = "aasb-floor-edges-vanilla",
        Version = "1",
        Intent = "Ordinary single-floor desert map with the mod loaded",
        HorizonTicks = 30000,
        Capabilities = new[] { "generated-map", "environment", "save-reload" },
        Interventions = new[]
        {
            "multi-level-off-during-generation", "storyteller-disabled", "random-diseases-disabled",
            "random-mental-states-disabled", "fixed-weather-temperature", "ambient-wildlife-disabled",
            "setup-pawn-world-retirement", "unused-generated-map-retirement",
        },
        Invariants = new Dictionary<string, double> { { "mapWidth", 100 }, { "bands", 1 } },
    };

    public override void Setup(Context c)
    {
        var settings = AccessTools.Property(AccessTools.TypeByName("AsAboveSoBelow.ABMod"), "Settings").GetValue(null);
        var multiLevel = AccessTools.Field(settings.GetType(), "multiLevel");
        var old = multiLevel.GetValue(settings);
        multiLevel.SetValue(settings, false);
        try
        {
            new MapRecipe { Size = 100, Seed = 44045, Biome = "Desert", Weather = "Clear", Temperature = 21 }.Generate(c);
        }
        finally
        {
            multiLevel.SetValue(settings, old);
        }

        foreach (var extra in Find.Maps.Where(m => m != c.Map).ToList())
        {
            foreach (var pawn in extra.mapPawns.AllPawnsSpawned.ToList())
                FloorEdgesFixture.Retire(pawn);
            Current.Game.DeinitAndRemoveMap(extra, false);
        }

        c.ConfigureEnvironment(new EnvironmentPolicy
        {
            Weather = "Clear", OutdoorC = 21, Storyteller = false, RandomDiseases = false,
            RandomMentalStates = false, SuppressWildlife = true,
        });
        foreach (var pawn in c.Map.mapPawns.AllPawnsSpawned.ToList())
            FloorEdgesFixture.Retire(pawn);
    }

    public override void Validate(Context c, string stage)
    {
        var bands = ABBands.CompOf(c.Map);
        var pass = c.Map.Size.x == 100 && (bands == null || !bands.Banded);
        c.Check("fixture " + stage, pass);
        c.Event("fixture-validation", new { stage, supported = true, passed = pass, invariants = Contract.Invariants });
    }
}

/// <summary>Exits with the random-exit duty (vanilla's LordToil_ExitMapRandom has no vanilla LordJob).</summary>
public sealed class LordJob_TestExitRandom : LordJob
{
    public override StateGraph CreateGraph()
    {
        var graph = new StateGraph();
        graph.AddToil(new LordToil_ExitMapRandom());
        return graph;
    }
}

/// <summary>Shared frame loop, pawn helpers and an exit recorder.</summary>
public abstract class FloorEdgesCase : Rwtf.Scenario
{
    public struct ExitRecord
    {
        public IntVec3 Cell;
        public string Job;
        public bool ExitFlag;
        public int Tick;
    }

    public static readonly Dictionary<int, ExitRecord> Exits = new Dictionary<int, ExitRecord>();
    public static readonly Dictionary<int, int> JobStarts = new Dictionary<int, int>();

    private readonly List<(string label, Func<bool> step, int maxFrames)> steps =
        new List<(string, Func<bool>, int)>();
    private int step;
    private int frames;
    private int wait;
    private string pendingShot;
    private string writing;
    private string writingName;
    private int writeFrames;
    private string video;
    private int videoEvery;
    private int videoFrame;
    private int videoCount;
    private bool priorPause;
    private Harmony harmony;
    private static Vector2? fakeMouse;

    protected Context Ctx { get; private set; }
    protected Map Map => Ctx.Map;
    protected bool Media { get; private set; }
    protected List<string> Shots { get; } = new List<string>();
    protected List<string> MissingShots { get; } = new List<string>();
    protected List<string> TimedOut { get; } = new List<string>();

    public override string EvidenceLevel => "natural-gameplay";
    public override string ProgressionMode => "native-frames-v1";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };
    public override FixtureProvider Fixture => new FloorEdgesFixture();

    public override void Setup(Context c)
    {
        Ctx = c;
        Media = c.Parameter("media") == "1";
        Exits.Clear();
        JobStarts.Clear();
        priorPause = Prefs.PauseOnLoad;
        Prefs.PauseOnLoad = false;
        harmony = new Harmony("aasb.test.floor-edges." + Id);
        harmony.Patch(AccessTools.Method(typeof(Pawn), nameof(Pawn.ExitMap)),
            prefix: new HarmonyMethod(typeof(FloorEdgesCase), nameof(ExitPrefix)));
        harmony.Patch(AccessTools.Method(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.StartJob)),
            postfix: new HarmonyMethod(typeof(FloorEdgesCase), nameof(StartJobPostfix)));
        harmony.Patch(AccessTools.PropertyGetter(typeof(UI), nameof(UI.MousePositionOnUI)),
            prefix: new HarmonyMethod(typeof(FloorEdgesCase), nameof(MousePrefix)));
        // Noon, so the photographs are lit.
        Find.TickManager.gameStartAbsTick += ((12 - GenLocalDate.HourOfDay(c.Map) + 24) % 24) * GenDate.TicksPerHour;
        Arrange(c);
    }

    protected abstract void Arrange(Context c);

    private static void ExitPrefix(Pawn __instance)
    {
        if (__instance == null || !__instance.Spawned || Exits.ContainsKey(__instance.thingIDNumber))
            return;
        Exits[__instance.thingIDNumber] = new ExitRecord
        {
            Cell = __instance.Position,
            Job = __instance.CurJobDef?.defName,
            ExitFlag = __instance.CurJob?.exitMapOnArrival ?? false,
            Tick = Find.TickManager.TicksGame,
        };
    }

    private static void StartJobPostfix(Pawn ___pawn)
    {
        if (___pawn == null)
            return;
        JobStarts.TryGetValue(___pawn.thingIDNumber, out int n);
        JobStarts[___pawn.thingIDNumber] = n + 1;
    }

    private static bool MousePrefix(ref Vector2 __result)
    {
        if (fakeMouse == null)
            return true;
        __result = fakeMouse.Value;
        return false;
    }

    protected void Point(IntVec3 cell)
    {
        if (!Media)
            return;
        fakeMouse = null;
        var screen = Find.Camera.WorldToScreenPoint(cell.ToVector3Shifted());
        fakeMouse = new Vector2(screen.x, screen.y) / Prefs.UIScale;
    }

    protected static void ReleaseMouse() => fakeMouse = null;

    // ---- steps ----

    protected void Do(Action action) => steps.Add(("do", () => { action(); return true; }, 1));

    protected void Until(string label, Func<bool> done, int maxFrames) => steps.Add((label, done, maxFrames));

    protected void Hold(int frames)
    {
        var n = 0;
        Until("hold", () => ++n >= frames, frames + 5);
    }

    /// <summary>Queue a camera move (a step, so it happens in order with the others).</summary>
    protected void View(IntVec3 at, float size) => Do(() => ViewNow(at, size));

    /// <summary>Queue a screenshot (a step).</summary>
    protected void Shot(string name) => Do(() => ShotNow(name));

    private void ViewNow(IntVec3 at, float size)
    {
        if (!Media)
            return;
        Messages.Clear();
        Find.Selector.ClearSelection();
        ABBandView.SetBand(Map, ABBands.BandOf(Map, at), false);
        Find.CameraDriver.SetRootPosAndSize(new Vector3(at.x + .5f, 0f, at.z + .5f), size);
        wait = 20;
    }

    private void ShotNow(string name)
    {
        if (!Media)
            return;
        pendingShot = name;
        wait = 15;
    }

    /// <summary>Start saving every Nth frame (UI hidden). <paramref name="marks"/> are labelled cells whose screen
    /// positions are logged, for drawing captions on the frames afterwards.</summary>
    protected void StartVideo(string name, int every, params (string label, IntVec3 cell)[] marks)
    {
        if (!Media)
            return;
        video = name;
        videoEvery = every;
        videoFrame = 0;
        videoCount = 0;
        Find.UIRoot.screenshotMode.Active = true;
        Directory.CreateDirectory(Path.Combine(Ctx.Output, "video-" + name));
        var camera = Find.Camera;
        Ctx.Event("video-marks", new
        {
            name, screen = new[] { Screen.width, Screen.height },
            marks = marks.Select(m =>
            {
                Vector3 p = camera.WorldToScreenPoint(m.cell.ToVector3Shifted());
                return new { m.label, cell = m.cell.ToString(), x = p.x, y = Screen.height - p.y };
            }).ToArray(),
        });
    }

    protected void StopVideo()
    {
        if (video == null)
            return;
        Ctx.Event("video", new { name = video, frames = videoCount });
        video = null;
        Find.UIRoot.screenshotMode.Active = false;
    }

    public override bool AdvanceNative(Context c)
    {
        if (video != null && ++videoFrame % videoEvery == 0)
            ScreenCapture.CaptureScreenshot(Path.Combine(c.Output, "video-" + video, $"f{videoCount++:D5}.png"));

        if (writing != null)
        {
            if (File.Exists(writing))
            {
                Shots.Add(writingName);
                writing = null;
                wait = 5;
            }
            else if (++writeFrames > 120)
            {
                MissingShots.Add(writingName);
                writing = null;
            }
            return false;
        }

        if (pendingShot != null)
        {
            if (--wait <= 0)
            {
                var path = Path.Combine(c.Output, pendingShot + ".png");
                ScreenCapture.CaptureScreenshot(path);
                c.Event("screenshot", new { path, tick = c.Tick });
                writingName = pendingShot;
                writing = path;
                writeFrames = 0;
                pendingShot = null;
            }
            return false;
        }

        if (wait > 0)
        {
            wait--;
            return false;
        }

        if (step >= steps.Count)
            return true;

        var (label, run, max) = steps[step];
        if (run())
        {
            step++;
            frames = 0;
        }
        else if (++frames > max)
        {
            TimedOut.Add(label);
            c.Event("timeout", new { label, frames });
            step++;
            frames = 0;
        }
        return false;
    }

    public override void Assert(Context c)
    {
        foreach (var p in made)
            p.relations?.ClearAllRelations();
        c.Check("all steps ran", step >= steps.Count, new { step, of = steps.Count });
        c.Check("no step timed out", TimedOut.Count == 0, new { TimedOut });
        c.Check("every screenshot was written", MissingShots.Count == 0, new { missing = MissingShots });
        Verify(c);
    }

    protected abstract void Verify(Context c);

    public override void Teardown(Context c)
    {
        fakeMouse = null;
        if (Find.UIRoot != null)
            Find.UIRoot.screenshotMode.Active = false;
        harmony?.UnpatchAll(harmony.Id);
        Prefs.PauseOnLoad = priorPause;
        ABFloorEdges.Mode = ABEdgeMode.AllFloors;
    }

    // ---- pawns ----

    protected Pawn MakePawn(Faction faction, IntVec3 cell, PawnKindDef kind = null)
    {
        kind = kind ?? faction?.def.basicMemberKind ?? PawnKindDefOf.Villager;
        var pawn = PawnGenerator.GeneratePawn(new PawnGenerationRequest(kind, faction,
            forceGenerateNewPawn: true, canGeneratePawnRelations: false));
        // Random pawns can be frail or slow; this is a routing test, not a mobility one.
        if (pawn.health != null)
        {
            foreach (var hediff in pawn.health.hediffSet.hediffs.Where(h => h.def.isBad).ToList())
                pawn.health.RemoveHediff(hediff);
        }
        // Generated relatives are never saved; a relation to one is an unresolved reference after the runner's
        // reload (seen once as "Could not resolve reference ... DirectPawnRelation").
        pawn.relations?.ClearAllRelations();
        made.Add(pawn);
        GenSpawn.Spawn(pawn, cell, Map);
        return pawn;
    }

    private readonly List<Pawn> made = new List<Pawn>();

    private Faction friendly;
    private Faction hostile;

    // Cached: a generated hidden faction with no settlement counts as defeated once its last pawn leaves.
    protected Faction Friendly() => friendly ?? (friendly = EnsureFaction("OutlanderCivil", hostile: false));

    protected Faction Hostile() => hostile ?? (hostile = EnsureFaction("Pirate", hostile: true));

    /// <summary>A humanlike faction with the wanted stance toward the player. The test world may have none, so
    /// one is generated (hidden, so it needs no world settlement).</summary>
    private Faction EnsureFaction(string defName, bool hostile)
    {
        var f = Find.FactionManager.AllFactionsListForReading.FirstOrDefault(x => !x.IsPlayer && !x.defeated
            && x.def.humanlikeFaction && x.def.basicMemberKind != null && x.def.basicMemberKind.RaceProps.Humanlike
            && x.HostileTo(Faction.OfPlayer) == hostile);
        if (f != null)
            return f;
        f = FactionGenerator.NewGeneratedFaction(new FactionGeneratorParms(Ctx.Def<FactionDef>(defName), default, true));
        Find.FactionManager.Add(f);
        f.SetRelationDirect(Faction.OfPlayer, hostile ? FactionRelationKind.Hostile : FactionRelationKind.Neutral, false);
        Ctx.Event("faction-created", new { def = defName, hostile, isHostile = f.HostileTo(Faction.OfPlayer) });
        if (f.HostileTo(Faction.OfPlayer) != hostile)
            throw new Unsupported("Could not set up a " + (hostile ? "hostile" : "non-hostile") + " faction");
        return f;
    }

    protected List<Pawn> Group(Faction faction, LordJob job, params IntVec3[] cells)
    {
        var pawns = cells.Select(cell => MakePawn(faction, cell)).ToList();
        LordMaker.MakeNewLord(faction, job, Map, pawns);
        return pawns;
    }

    protected static bool Left(Pawn p) => !p.Spawned && !p.Dead && Exits.ContainsKey(p.thingIDNumber);

    protected static bool OnGap(IntVec3 c) =>
        c.z == FloorEdgesFixture.GroundMinZ && c.x >= FloorEdgesFixture.GapMinX && c.x <= FloorEdgesFixture.GapMaxX;

    protected object Describe(Pawn p)
    {
        Exits.TryGetValue(p.thingIDNumber, out var r);
        return new
        {
            pawn = p.LabelShort, spawned = p.Spawned, dead = p.Dead, position = p.Spawned ? p.Position.ToString() : null,
            exited = Exits.ContainsKey(p.thingIDNumber), cell = r.Cell.ToString(), job = r.Job, exitFlag = r.ExitFlag,
            tick = r.Tick, jobStarts = JobStarts.TryGetValue(p.thingIDNumber, out int n) ? n : 0,
        };
    }

    /// <summary>Remove a test lord with its pawns (so nothing unusual is in the runner's final save).</summary>
    protected void Dismiss(IEnumerable<Pawn> pawns)
    {
        foreach (var p in pawns.Where(p => p.Spawned).ToList())
            FloorEdgesFixture.Retire(p);
    }
}

public sealed class FloorEdgesExitsScenario : FloorEdgesCase
{
    private Pawn basement;
    private List<Pawn> best;
    private List<Pawn> random;
    private Pawn onEdge;
    private int onEdgeSpawnTick;

    public override string Id => "aasb.floor-edges.exits";
    public override string Intent =>
        "On the #44 map, best-exit and random-exit groups, a pawn on the seam and a basement visitor all leave via the ground floor's seam";
    public override string[] RequiredDefs => new[] { "AB2_LadderUp", "Granite" };

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            var bands = ABBands.CompOf(Map);
            IntVec3 gapCell = new IntVec3(102, 0, FloorEdgesFixture.GroundMinZ);
            IntVec3 middle = new IntVec3(60, 0, 100);
            Region gapRegion = gapCell.GetRegion(Map);
            Region midRegion = middle.GetRegion(Map);
            c.Check("seam cell is OnEdge through the patched method", gapCell.OnEdge(Map));
            c.Check("the exit grid is off on this home map, so only OnEdge can let a leaver go",
                !Map.exitMapGrid.MapUsesExitGrid && !Map.exitMapGrid.IsExitCell(gapCell));
            c.Check("mid-floor and gutter cells are not OnEdge",
                !middle.OnEdge(Map) && !new IntVec3(102, 0, 63).OnEdge(Map) && !new IntVec3(102, 0, 126).OnEdge(Map));
            c.Check("seam region touches the map edge; a mid-floor region does not; the floor's district does",
                gapRegion != null && gapRegion.touchesMapEdge && midRegion != null && !midRegion.touchesMapEdge
                && midRegion.District.TouchesMapEdge,
                new { gap = gapRegion?.ToString(), mid = midRegion?.ToString() });
            c.Check("only the five gap cells of the ground floor's perimeter are standable",
                bands.RectOfBand(1).EdgeCells.Count(x => x.Standable(Map)) == 5);

            basement = MakePawn(Friendly(), new IntVec3(22, 0, 22));
            LordMaker.MakeNewLord(basement.Faction, new LordJob_ExitMapBest(LocomotionUrgency.Jog), Map,
                new[] { basement });
            c.Check("the basement visitor can reach a map edge only via the ladder",
                Map.reachability.CanReachMapEdge(basement.Position,
                    TraverseParms.For(basement, Danger.Deadly, TraverseMode.ByPawn, false)));
            c.Check("no cell of the basement pocket is on a floor edge",
                !FloorEdgesFixture.LadderPocket.Cells.Any(x => x.OnEdge(Map)));
        });
        View(new IntVec3(24, 0, 24), 9f);
        Do(() => StartVideo("basement", 6, ("ladder", FloorEdgesFixture.VisitorLadder)));
        Until("basement visitor crossed to the ground floor",
            () => basement.Spawned && ABBands.BandOf(Map, basement.Position) == 1, 4000);
        Do(StopVideo);
        View(new IntVec3(63, 0, 80), 30f);
        Do(() => StartVideo("basement-up", 6, ("ladder", FloorEdgesFixture.VisitorLadder + new IntVec3(0, 0, 64)),
            ("seam gap", new IntVec3(102, 0, FloorEdgesFixture.GroundMinZ))));
        Until("basement visitor left", () => Left(basement), 6000);
        Do(StopVideo);

        Do(() =>
        {
            var friendly = Friendly();
            best = Group(friendly, new LordJob_ExitMapBest(LocomotionUrgency.Jog),
                new IntVec3(60, 0, 100), new IntVec3(61, 0, 100), new IntVec3(62, 0, 100));
            random = Group(friendly, new LordJob_TestExitRandom(),
                new IntVec3(150, 0, 110), new IntVec3(151, 0, 110), new IntVec3(152, 0, 110));
            onEdge = MakePawn(friendly, new IntVec3(102, 0, FloorEdgesFixture.GroundMinZ));
            LordMaker.MakeNewLord(friendly, new LordJob_ExitMapBest(LocomotionUrgency.Jog), Map, new[] { onEdge });
            onEdgeSpawnTick = Ctx.Tick;
        });
        View(new IntVec3(105, 0, 88), 34f);
        Do(() => StartVideo("groups", 6, ("seam gap", new IntVec3(102, 0, FloorEdgesFixture.GroundMinZ)),
            ("best-exit group", new IntVec3(61, 0, 100)), ("random-exit group", new IntVec3(151, 0, 110))));
        Until("all groups left", () => best.All(Left) && random.All(Left) && Left(onEdge), 9000);
        Do(StopVideo);
        Do(() =>
        {
            // Anyone who did not leave is retired so the runner's save holds no test lord.
            Dismiss(new[] { basement, onEdge }.Concat(best).Concat(random));
        });
    }

    protected override void Verify(Context c)
    {
        var all = new[] { basement }.Concat(best ?? new List<Pawn>()).Concat(random ?? new List<Pawn>())
            .Concat(new[] { onEdge }).Where(p => p != null).ToList();
        c.Check("the basement visitor took the ladder up and left through the seam",
            basement != null && Left(basement) && OnGap(Exits[basement.thingIDNumber].Cell), Describe(basement));
        c.Check("the best-exit group left through the seam",
            best != null && best.All(p => Left(p) && OnGap(Exits[p.thingIDNumber].Cell)), best?.Select(Describe).ToArray());
        c.Check("the random-exit group left through the seam",
            random != null && random.All(p => Left(p) && OnGap(Exits[p.thingIDNumber].Cell)), random?.Select(Describe).ToArray());
        c.Check("the pawn standing on the seam left from its own cell within 300 ticks",
            onEdge != null && Left(onEdge) && Exits[onEdge.thingIDNumber].Cell == new IntVec3(102, 0, 64)
            && Exits[onEdge.thingIDNumber].Tick - onEdgeSpawnTick <= 300, Describe(onEdge));
        c.Check("every exit went through vanilla's Goto arrival check on a seam cell, which is not vanilla's edge and the exit grid is off: the patched OnEdge reached JobDriver_Goto (not inlined)",
            all.All(p => Exits.TryGetValue(p.thingIDNumber, out var r) && r.Job == "Goto" && r.ExitFlag),
            all.Select(Describe).ToArray());
        c.Check("no leaver churned through jobs (fewer than 40 job starts each)",
            all.All(p => !JobStarts.TryGetValue(p.thingIDNumber, out int n) || n < 40), all.Select(Describe).ToArray());
    }
}

public sealed class FloorEdgesDigScenario : FloorEdgesCase
{
    private static readonly CellRect Ring = CellRect.FromLimits(150, 100, 156, 106);
    private Pawn digger;
    private Pawn sealedIn;
    private Pawn animal;
    private Pawn raidAnimal;
    private List<Pawn> sideGroup;
    private int ringRockBefore;
    private int sealedJobsAtStart;
    private int sealedWatchStart;

    public override string Id => "aasb.floor-edges.dig";
    public override string Intent =>
        "A walled-in raider digs out to an open floor edge; a fully sealed basement raider stays without job spam; an animal behind a ladder it cannot use gets no off-floor dig target; an open x-side keeps vanilla's exit";
    public override string[] RequiredDefs => new[] { "AB2_LadderUp", "Granite", "Muffalo" };

    private int RingRock() => Ring.EdgeCells.Count(x => x.GetEdifice(Map)?.def.defName == "Granite");

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            var granite = c.Def<ThingDef>("Granite");
            foreach (var cell in Ring.EdgeCells)
                GenSpawn.Spawn(granite, cell, Map);
            // Open the ground floor's west side beside the side group (a vanilla map edge).
            foreach (var cell in CellRect.FromLimits(0, 108, 1, 112))
                FloorEdgesFixture.Clear(Map, cell);
            ringRockBefore = RingRock();

            var hostile = Hostile();
            digger = MakePawn(hostile, new IntVec3(153, 0, 103));
            LordMaker.MakeNewLord(hostile, new LordJob_ExitMapBest(LocomotionUrgency.Jog, canDig: true), Map, new[] { digger });
            sealedIn = MakePawn(hostile, new IntVec3(43, 0, 23));
            LordMaker.MakeNewLord(hostile, new LordJob_ExitMapBest(LocomotionUrgency.Jog, canDig: true), Map, new[] { sealedIn });
            sideGroup = Group(Friendly(), new LordJob_ExitMapBest(LocomotionUrgency.Jog),
                new IntVec3(8, 0, 110), new IntVec3(8, 0, 111));
            animal = MakePawn(null, new IntVec3(62, 0, 22), c.Def<PawnKindDef>("Muffalo"));
            raidAnimal = MakePawn(hostile, new IntVec3(66, 0, 26), c.Def<PawnKindDef>("Muffalo"));

            c.Check("premise: the walled-in raider cannot walk to any edge",
                !Map.reachability.CanReachMapEdge(digger.Position, TraverseParms.For(digger, Danger.Deadly, TraverseMode.ByPawn, false)));
            c.Check("premise: the sealed basement raider cannot walk to any edge",
                !Map.reachability.CanReachMapEdge(sealedIn.Position, TraverseParms.For(sealedIn, Danger.Deadly, TraverseMode.ByPawn, false)));

            // The stair-trip check (plan item 5). Vanilla's dig reachability tries PassDoors first, which crosses
            // every ladder. A wild animal may use the player's ladder; a raider's animal may not (ABStairsPermission
            // strips the hostile-through-an-open-door clause for animals), and the native pather then has no link.
            IntVec3 gap = new IntVec3(102, 0, FloorEdgesFixture.GroundMinZ);
            foreach (var (who, label, canCross) in new[] { (animal, "wild animal", true), (raidAnimal, "raider's animal", false) })
            {
                bool walk = Map.reachability.CanReachMapEdge(who.Position, TraverseParms.For(who, Danger.Deadly, TraverseMode.ByPawn, false));
                bool digReach = who.CanReach(gap, PathEndMode.OnCell, Danger.Deadly, false, false, TraverseMode.PassAllDestroyableThings);
                bool pathFound;
                using (var path = Map.pathFinder.FindPathNow(who.Position, gap,
                    TraverseParms.For(who, Danger.Deadly, TraverseMode.PassAllDestroyableThings)))
                    pathFound = path != null && path.Found;
                bool vanillaPick = RCellFinder.TryFindRandomPawnEntryCell(out IntVec3 vanillaCell, Map, 0f, true,
                    x => who.CanReach(x, PathEndMode.OnCell, Danger.Deadly, false, false, TraverseMode.PassAllDestroyableThings));
                bool ours = RCellFinder.TryFindBestExitSpot(who, out IntVec3 ourSpot, TraverseMode.PassAllDestroyableThings, false);
                var detail = new { label, walk, digReach, pathFound, vanillaPick, vanillaCell = vanillaCell.ToString(), ours, ourSpot = ourSpot.ToString() };
                c.Event("stair-trip", detail);
                c.Check("stair trip, " + label + ": dig reachability reaches the ground floor's seam through the ladder", digReach, detail);
                if (canCross)
                {
                    c.Check("stair trip, " + label + ": it can use the ladder, the pather finds the path, and the finder sends it up by walking",
                        walk && pathFound && ours && ABBands.BandOf(Map, ourSpot) == 1, detail);
                }
                else
                {
                    c.Check("stair trip, " + label + ": it cannot use the ladder and the pather finds no path across it",
                        !walk && !pathFound, detail);
                    c.Check("stair trip, " + label + ": vanilla's dig rule alone would pick a ground-floor target for it",
                        vanillaPick && ABBands.BandOf(Map, vanillaCell) == 1, detail);
                    c.Check("stair trip, " + label + ": the patched finder gives it no off-floor dig target", !ours, detail);
                }
            }
            c.Check("the sealed raider gets no exit spot in either mode",
                !RCellFinder.TryFindBestExitSpot(sealedIn, out _, TraverseMode.PassAllDestroyableThings, false)
                && !RCellFinder.TryFindBestExitSpot(sealedIn, out _, TraverseMode.ByPawn, false)
                && !RCellFinder.TryFindRandomExitSpot(sealedIn, out _, TraverseMode.PassAllDestroyableThings));
            sealedWatchStart = c.Tick;
        });
        View(new IntVec3(128, 0, 88), 28f);
        Do(() => StartVideo("dig", 6, ("rock ring", new IntVec3(153, 0, 107)), ("seam gap", new IntVec3(102, 0, FloorEdgesFixture.GroundMinZ))));
        Until("the digger and the side group left", () => Left(digger) && sideGroup.All(Left), 12000);
        Do(StopVideo);
        Do(() => sealedJobsAtStart = JobStarts.TryGetValue(sealedIn.thingIDNumber, out int n) ? n : 0);
        Hold(1200);
        Do(() => Dismiss(new[] { digger, sealedIn, animal, raidAnimal }.Concat(sideGroup)));
    }

    protected override void Verify(Context c)
    {
        c.Check("the walled-in raider dug through the rock ring", RingRock() < ringRockBefore,
            new { before = ringRockBefore, after = RingRock() });
        var bands = ABBands.CompOf(Map);
        c.Check("the walled-in raider left from an open edge of its own floor",
            digger != null && Left(digger) && ABFloorEdges.IsFloorEdge(bands, Map, Exits[digger.thingIDNumber].Cell)
            && ABBands.BandOf(Map, Exits[digger.thingIDNumber].Cell) == 1, Describe(digger));
        c.Check("the side group left through the opened west side (vanilla edge, x = 0)",
            sideGroup != null && sideGroup.All(p => Left(p) && Exits[p.thingIDNumber].Cell.x == 0),
            sideGroup?.Select(Describe).ToArray());
        int watched = Math.Max(1, c.Tick - sealedWatchStart);
        int jobs = sealedIn != null && JobStarts.TryGetValue(sealedIn.thingIDNumber, out int n) ? n : 0;
        c.Check("the sealed basement raider never left", sealedIn != null && !Exits.ContainsKey(sealedIn.thingIDNumber),
            Describe(sealedIn));
        c.Check("the sealed basement raider did not spam jobs (under one start per 20 ticks)",
            jobs * 20 < watched, new { jobs, watched, sinceGroupsLeft = jobs - sealedJobsAtStart });
    }
}

public sealed class FloorEdgesRoomsScenario : FloorEdgesCase
{
    // Room A: interior x 141..145, z 64..69, open to the gutter below its seam row (a floor edge).
    // Room B: the same room shape one row in, walled on all four sides.
    private static readonly IntVec3 RoomA = new IntVec3(143, 0, 66);
    private static readonly IntVec3 RoomB = new IntVec3(153, 0, 69);
    // Basement pockets, sampled on their edge rows: the seam room's top row is floor 0's last row (z 61), the side
    // room's west column is x = 0. Regions are cut on a 12-cell grid, so the sample must be on the edge row itself.
    private static readonly IntVec3 SeamRoomCell = new IntVec3(83, 0, 61);
    private static readonly IntVec3 InnerRoomCell = new IntVec3(93, 0, 51);
    private static readonly IntVec3 SideRoomCell = new IntVec3(0, 0, 32);
    private static readonly IntVec3 GapCell = new IntVec3(102, 0, FloorEdgesFixture.GroundMinZ);

    public override string Id => "aasb.floor-edges.rooms";
    public override string Intent =>
        "Rooms and districts touching a floor edge count as at the map edge; the edge mode flips region flags in place exactly as a rebuild would and never clears vanilla's own edge";
    public override string[] RequiredDefs => new[] { "Granite", "Wall", "Bed" };

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            Build(c, CellRect.FromLimits(140, 64, 146, 70), openBottom: true);
            Build(c, CellRect.FromLimits(150, 66, 156, 72), openBottom: false);
        });
        Hold(30);
        Do(() =>
        {
            Room a = RoomA.GetRoom(Map);
            Room b = RoomB.GetRoom(Map);
            var roomA = RoomInfo(a);
            var roomB = RoomInfo(b);
            c.Event("rooms", new { roomA, roomB });
            c.Check("roofed room on the seam row: at the map edge, outdoor temperature, not a proper room, no role",
                a != null && a.TouchesMapEdge && a.UsesOutdoorTemperature && !a.ProperRoom && a.Role == RoomRoleDefOf.None,
                roomA);
            c.Check("the same room one row in: a proper bedroom",
                b != null && !b.TouchesMapEdge && b.ProperRoom && b.Role == RoomRoleDefOf.Bedroom, roomB);
            // Districts do not join across the free-air gutter the way rooms do, so they show the region flag alone.
            c.Check("basement pocket on the seam row: its district is at the map edge (not on the stack's boundary)",
                District(SeamRoomCell)?.TouchesMapEdge == true, Info(SeamRoomCell));
            c.Check("basement pocket inside the rock: its district is not", District(InnerRoomCell)?.TouchesMapEdge == false,
                Info(InnerRoomCell));
            c.Check("basement pocket on the x side: its district is at the map edge", District(SideRoomCell)?.TouchesMapEdge == true,
                Info(SideRoomCell));
            c.Check("the seam room's room uses outdoor temperature like a mountain room at the edge",
                SeamRoomCell.GetRoom(Map)?.UsesOutdoorTemperature == true);
            c.Check("vanilla's own edge is never cleared: every region on the stack's boundary is flagged",
                BoundaryRegionsFlagged(out object bad), bad);
        });
        View(new IntVec3(148, 0, 68), 8f);
        Do(() => Point(RoomA));
        Shot("room-edge-outdoors");
        Do(() => Point(RoomB));
        Shot("room-inside-bedroom");
        Do(ReleaseMouse);
        Do(() => ModeChecks(c));
    }

    private District District(IntVec3 cell) => cell.GetRegion(Map)?.District;

    private object Info(IntVec3 cell)
    {
        Region r = cell.GetRegion(Map);
        return new { cell = cell.ToString(), region = r?.ToString(), district = r?.District?.ID,
            districtEdge = r?.District?.TouchesMapEdge, room = r?.District?.Room?.ID, roomEdge = r?.District?.Room?.TouchesMapEdge };
    }

    private bool BoundaryRegionsFlagged(out object detail)
    {
        var bad = new List<string>();
        foreach (var r in Map.regionGrid.AllRegions_NoRebuild_InvalidAllowed)
        {
            if (r == null || !r.valid)
                continue;
            CellRect e = r.extentsClose;
            bool boundary = e.minX == 0 || e.minZ == 0 || e.maxX == Map.Size.x - 1 || e.maxZ == Map.Size.z - 1;
            if (boundary && !r.touchesMapEdge)
                bad.Add(r.ToString());
        }
        detail = bad.Take(10).ToArray();
        return bad.Count == 0;
    }

    private void Build(Context c, CellRect rect, bool openBottom)
    {
        foreach (var cell in rect)
            FloorEdgesFixture.Clear(Map, cell);
        foreach (var cell in rect.EdgeCells)
        {
            if (openBottom && cell.z == rect.minZ && cell.x != rect.minX && cell.x != rect.maxX)
                continue; // the seam row stays open: the gutter below closes the room
            var wall = ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.Steel);
            wall.SetFaction(Faction.OfPlayer);
            GenSpawn.Spawn(wall, cell, Map);
        }
        var inner = CellRect.FromLimits(rect.minX + 1, openBottom ? rect.minZ : rect.minZ + 1, rect.maxX - 1, rect.maxZ - 1);
        foreach (var cell in inner)
            Map.roofGrid.SetRoof(cell, RoofDefOf.RoofConstructed);
        var bed = ThingMaker.MakeThing(ThingDefOf.Bed, ThingDefOf.Steel);
        bed.SetFaction(Faction.OfPlayer);
        GenSpawn.Spawn(bed, new IntVec3(inner.minX + 1, 0, inner.maxZ - 1), Map, Rot4.South);
    }

    private static object RoomInfo(Room r) => r == null ? null : new
    {
        id = r.ID, touchesMapEdge = r.TouchesMapEdge, outdoorTemperature = r.UsesOutdoorTemperature,
        properRoom = r.ProperRoom, role = r.Role?.defName, psychologicallyOutdoors = r.PsychologicallyOutdoors,
        cells = r.CellCount, temperature = r.Temperature,
    };

    private static readonly AccessTools.FieldRef<District, int> EdgeCount =
        AccessTools.FieldRefAccess<District, int>("numRegionsTouchingMapEdge");

    private bool DistrictCountsConsistent(out object detail)
    {
        var bad = new List<string>();
        foreach (var d in Map.regionGrid.allDistricts)
        {
            int want = d.Regions.Count(r => r.touchesMapEdge);
            if (EdgeCount(d) != want)
                bad.Add(d.ID + ": " + EdgeCount(d) + " vs " + want);
        }
        detail = bad.Take(20).ToArray();
        return bad.Count == 0;
    }

    private Dictionary<string, bool> Snapshot()
    {
        var cells = new[] { RoomA, RoomB, SeamRoomCell, InnerRoomCell, SideRoomCell, GapCell,
            new IntVec3(60, 0, 100), new IntVec3(24, 0, 24), new IntVec3(0, 0, 100), new IntVec3(100, 0, 0) };
        var d = new Dictionary<string, bool>();
        foreach (var x in cells)
        {
            d["region " + x] = x.GetRegion(Map)?.touchesMapEdge ?? false;
            d["district " + x] = x.GetRegion(Map)?.District?.TouchesMapEdge ?? false;
        }
        return d;
    }

    private void ModeChecks(Context c)
    {
        var visitor = MakePawn(Friendly(), new IntVec3(22, 0, 22));
        var before = Snapshot();

        ABFloorEdges.Mode = ABEdgeMode.GroundFloorOnly;
        int flipped = ABFloorEdges.RefreshRegionFlags(Map);
        bool consistent = DistrictCountsConsistent(out object detail);
        var groundOnly = Snapshot();
        c.Event("mode-ground-only", new { flipped, detail, flags = Str(groundOnly) });
        c.Check("ground floor only: the basement seam pocket's region and district are no longer at the map edge",
            flipped > 0 && !groundOnly["region " + SeamRoomCell] && !groundOnly["district " + SeamRoomCell], Str(groundOnly));
        c.Check("ground floor only: the basement x side (the stack's own boundary) stays an edge",
            groundOnly["region " + SideRoomCell] && groundOnly["district " + SideRoomCell], Str(groundOnly));
        c.Check("ground floor only: the ground floor's seam room and gap are still at the map edge",
            groundOnly["region " + RoomA] && groundOnly["region " + GapCell], Str(groundOnly));
        c.Check("ground floor only: district edge counts match their regions", consistent, detail);
        c.Check("ground floor only: vanilla's own edge is never cleared", BoundaryRegionsFlagged(out object bad1), bad1);
        c.Check("ground floor only: the basement visitor still finds the ground floor's seam via the ladder (reachability cache cleared)",
            Map.reachability.CanReachMapEdge(visitor.Position, TraverseParms.For(visitor, Danger.Deadly, TraverseMode.ByPawn, false))
            && RCellFinder.TryFindBestExitSpot(visitor, out IntVec3 spot, TraverseMode.ByPawn, false)
            && ABBands.BandOf(Map, spot) == 1);

        ABFloorEdges.Mode = ABEdgeMode.AllFloors;
        int back = ABFloorEdges.RefreshRegionFlags(Map);
        var restored = Snapshot();
        bool consistent2 = DistrictCountsConsistent(out object detail2);
        Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
        var rebuilt = Snapshot();
        c.Event("mode-all-floors", new { back, before = Str(before), restored = Str(restored), rebuilt = Str(rebuilt) });
        c.Check("all floors again: the same regions flip back", back == flipped && before.All(kv => restored[kv.Key] == kv.Value),
            new { before = Str(before), restored = Str(restored) });
        c.Check("all floors again: district edge counts match their regions", consistent2, detail2);
        c.Check("in-place flags equal a full region rebuild's", rebuilt.All(kv => restored[kv.Key] == kv.Value),
            new { restored = Str(restored), rebuilt = Str(rebuilt) });
        FloorEdgesFixture.Retire(visitor);

        // A region build in ground-only mode reads the mode too, and must match the in-place flip.
        ABFloorEdges.Mode = ABEdgeMode.GroundFloorOnly;
        Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
        var groundBuild = Snapshot();
        bool groundBoundary = BoundaryRegionsFlagged(out object bad2);
        ABFloorEdges.Mode = ABEdgeMode.AllFloors;
        Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
        c.Check("a region build in ground-only mode matches the in-place flip",
            groundOnly.All(kv => groundBuild[kv.Key] == kv.Value), new { inPlace = Str(groundOnly), build = Str(groundBuild) });
        c.Check("a region build in ground-only mode keeps vanilla's own edge", groundBoundary, bad2);
    }

    private static string[] Str(Dictionary<string, bool> d) => d.Select(kv => kv.Key + "=" + kv.Value).ToArray();

    protected override void Verify(Context c)
    {
        c.Check("room photographs taken in media runs", !Media || Shots.Count == 2, new { Shots });
    }
}

public sealed class FloorEdgesVanillaScenario : FloorEdgesCase
{
    private List<Pawn> best;
    private List<Pawn> random;

    public override string Id => "aasb.floor-edges.vanilla";
    public override string Intent => "On an ordinary map exits land on vanilla's map edge and region edge flags are vanilla's";
    public override FixtureProvider Fixture => new VanillaEdgesFixture();

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            var bad = new List<string>();
            int max = Map.Size.x - 1;
            foreach (var r in Map.regionGrid.AllRegions)
            {
                bool want = r.Cells.Any(x => x.x == 0 || x.z == 0 || x.x == max || x.z == Map.Size.z - 1);
                if (r.touchesMapEdge != want)
                    bad.Add(r.ToString());
            }
            c.Check("every region's edge flag is vanilla's (on the map boundary)", bad.Count == 0, bad.Take(10).ToArray());
            c.Check("OnEdge is vanilla's", new IntVec3(0, 0, 50).OnEdge(Map) && !new IntVec3(50, 0, 50).OnEdge(Map));
            var friendly = Friendly();
            var cells = new List<IntVec3>();
            foreach (var cell in GenRadial.RadialCellsAround(Map.Center, 12f, true))
            {
                if (cell.Standable(Map) && Map.reachability.CanReachMapEdge(cell, TraverseParms.For(TraverseMode.PassDoors)))
                    cells.Add(cell);
                if (cells.Count == 6)
                    break;
            }
            if (cells.Count < 6)
                throw new Unsupported("No open ground near the map centre");
            best = Group(friendly, new LordJob_ExitMapBest(LocomotionUrgency.Jog), cells[0], cells[1], cells[2]);
            random = Group(friendly, new LordJob_TestExitRandom(), cells[3], cells[4], cells[5]);
        });
        Until("both groups left", () => best.All(Left) && random.All(Left), 8000);
        Do(() => Dismiss(best.Concat(random)));
    }

    protected override void Verify(Context c)
    {
        int max = Map.Size.x - 1;
        bool OnMapEdge(IntVec3 x) => x.x == 0 || x.z == 0 || x.x == max || x.z == Map.Size.z - 1;
        c.Check("the best-exit group left at vanilla's map edge",
            best != null && best.All(p => Left(p) && OnMapEdge(Exits[p.thingIDNumber].Cell)), best?.Select(Describe).ToArray());
        c.Check("the random-exit group left at vanilla's map edge",
            random != null && random.All(p => Left(p) && OnMapEdge(Exits[p.thingIDNumber].Cell)), random?.Select(Describe).ToArray());
    }
}

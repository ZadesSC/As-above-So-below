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
//                             and leaves; a raider in a rock-roofed basement pocket with no open edge on its floor
//                             digs through to the ladder in the next pocket, climbs and leaves; a raider's
//                             pack animal in a fully sealed basement pocket stays put without job spam;
//                             wild and raider animals next to an open ladder can find the floor above. An opened x side keeps
//                             vanilla's choice for a group standing beside it.
//   aasb.floor-edges.dig-floors  Four floors. A raider sealed on the top floor digs through one wall on each floor, takes
//                             two ladders down and leaves by the ground floor's gap, never going back up. Its dig
//                             search agrees with FindPathNow on sampled cells. A raider on two floors joined only to
//                             each other, and a visitor's pack animal beside an elevator whose next floor is blocked, stay put
//                             without errors or job spam.
//   aasb.floor-edges.rooms    Roofed edge rooms on opposite floors stay separate through construction, rebuild and
//                             reload. An enclosed bedroom stays indoors. Live edge switches refresh thermal samples
//                             and preserve the room and its temperature. Edge flags match a full rebuild.
//   aasb.floor-edges.vanilla  Control on an ordinary map: exits land on vanilla's map edge and region edge flags are
//                             vanilla's.
//   aasb.floor-edges.arrivals PR1b, "All floors". A thief steals silver and leaves through the seam. Then a dug-out
//                             basement mouth (with a ladder up), a sealed mouth (no route to the colony) and a sky
//                             ridge (with a ladder up) are opened on their floors' edges: entry cells land on the
//                             mouth, the ridge and the ground floor's gap, never on the sealed mouth; the Rot4
//                             pickers keep to that side of each floor; travellers, a raid aimed at a point and the
//                             walk-in facing use the floors; real visitor and raid incidents arrive on them. Dig
//                             carry-overs: a raider's animal finds a walkable exit with or without canBash, a pawn walled
//                             in on the sky ridge gets one, and a raider walled in next to the mouth digs out there.
//   aasb.floor-edges.ground-only  The same routes in "Ground floor only": switching the mode re-flags the live map,
//                             every entry is on the ground floor, a ridge visitor takes the ladder down to leave, a
//                             raider walled in beside the basement mouth digs out and climbs to the ground floor, and
//                             a basement pawn whose only edge is the stack's x side (no stairs) gets no exit, without
//                             errors or job spam.
//   aasb.floor-edges.settings A mod config that still carries the removed keys loads without a warning; the setting
//                             switches the live map in place; screenshots of the settings tab.
//   aasb.floor-edges.exit-grid  PR2, needs Just Leave Already (its exit grid on the home map): the exit grid rings every
//                             offered floor at JLA's width, the overlay equals the verdict, the mode re-rings the live map;
//                             drafted colonists ordered onto the basement mouth and the seam gap form a caravan, heading
//                             north from the mouth (the floor's side); with JLA's home switch off the same order is a
//                             plain move.
//   aasb.floor-edges.no-build PR2, stock: vanilla's 10/5-cell strips on every floor (cell, rect and blueprint tests and
//                             the probed line widths); a drafted move onto a seam with no exit grid never makes an exit
//                             order (the old colonist-deletion bug); a visitor leaving the basement mouth leaves north;
//                             a group with a leave-near-a-point duty leaves through the seam.
//   aasb.floor-edges.no-build-cmel  PR2, needs Change Map Edge Limit: its widths (4/2) apply per floor and its
//                             whole-stack lines are not drawn.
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

    private readonly int bandCount;
    private readonly int bandHeight;

    public FloorEdgesFixture() : this(3)
    {
    }

    internal FloorEdgesFixture(int bandCount, int bandHeight = 62)
    {
        this.bandCount = bandCount;
        this.bandHeight = bandHeight;
    }

    public override FixtureContract Contract => new FixtureContract
    {
        Id = bandHeight != 62 ? "aasb-legacy-gutters" : bandCount == 3 ? "aasb-floor-edges" : "aasb-sky-landing-relay",
        Version = "1",
        Intent = bandCount + "-floor AASB map whose ground floor is sealed except five seam cells (issue #44 shape)",
        HorizonTicks = 30000,
        Capabilities = new[] { "generated-map", "environment", "save-reload" },
        Interventions = new[]
        {
            bandCount == 3 ? "configured-three-bands" : "configured-four-bands",
            "normal-aasb-band-generation-after-layout", "storyteller-disabled",
            "random-diseases-disabled", "random-mental-states-disabled", "fixed-weather-temperature",
            "ambient-wildlife-disabled", "setup-pawn-world-retirement", "unused-generated-map-retirement",
            "ground-floor-cleared-and-sealed", "solid-basement-with-pockets", "player-ladders",
        },
        Invariants = new Dictionary<string, double> { { "mapWidth", bandCount * 64 }, { "bands", bandCount }, { "gapCells", 5 } },
    };

    public override void Setup(Context c)
    {
        var settings = AccessTools.Property(AccessTools.TypeByName("AsAboveSoBelow.ABMod"), "Settings").GetValue(null);
        var aboveField = AccessTools.Field(settings.GetType(), "upperLevels");
        var belowField = AccessTools.Field(settings.GetType(), "lowerLevels");
        var savedAbove = aboveField.GetValue(settings);
        var savedBelow = belowField.GetValue(settings);
        aboveField.SetValue(settings, 0);
        belowField.SetValue(settings, 0);
        try
        {
            new MapRecipe { Size = bandCount * 64, Seed = 44044, Biome = "Desert", Weather = "Clear", Temperature = 21 }.Generate(c);
        }
        finally
        {
            aboveField.SetValue(settings, savedAbove);
            belowField.SetValue(settings, savedBelow);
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
        bands.Setup(bandCount, bandHeight, 1);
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
        var bands = ABBands.CompOf(map);
        var ground = bands.RectOfBand(1);
        var basement = bands.RectOfBand(0);
        foreach (var cell in ground)
        {
            Clear(map, cell);
            map.terrainGrid.SetTerrain(cell, gravel);
            map.roofGrid.SetRoof(cell, null);
            map.fogGrid.Unfog(cell);
        }
        foreach (var cell in ground)
        {
            bool side = cell.x <= 1 || cell.x >= map.Size.x - 2;
            bool top = cell.z >= ground.maxZ - 1;
            bool seam = cell.z <= GroundMinZ + 1 && (cell.x < GapMinX || cell.x > GapMaxX);
            if (side || top || seam)
                GenSpawn.Spawn(granite, cell, map);
        }

        // Basement: solid granite under a thick rock roof, so no generated cavern reaches a pocket or an edge.
        foreach (var cell in basement)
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
                if (!basement.Contains(cell))
                    continue;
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

    internal static void Link(Context c, string defName, IntVec3 at)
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
        var pass = c.Map.Size.x == bandCount * 64 && bands != null && bands.bandCount == bandCount
            && bands.bandHeight == bandHeight && bands.GutterRows == 64 - bandHeight && bands.surfaceBand == 1 && gap == 5;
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
        var aboveField = AccessTools.Field(settings.GetType(), "upperLevels");
        var belowField = AccessTools.Field(settings.GetType(), "lowerLevels");
        var savedAbove = aboveField.GetValue(settings);
        var savedBelow = belowField.GetValue(settings);
        aboveField.SetValue(settings, 0);
        belowField.SetValue(settings, 0);
        try
        {
            new MapRecipe { Size = 100, Seed = 44045, Biome = "Desert", Weather = "Clear", Temperature = 21 }.Generate(c);
        }
        finally
        {
            aboveField.SetValue(settings, savedAbove);
            belowField.SetValue(settings, savedBelow);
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
        public string Carried;
        public Rot4 Dir;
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
        // Last, so the recorded direction is the one ExitMap goes on with (after the mod's floor rebase).
        harmony.Patch(AccessTools.Method(typeof(Pawn), nameof(Pawn.ExitMap)),
            prefix: new HarmonyMethod(typeof(FloorEdgesCase), nameof(ExitPrefix)) { priority = Priority.Last });
        harmony.Patch(AccessTools.Method(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.StartJob)),
            postfix: new HarmonyMethod(typeof(FloorEdgesCase), nameof(StartJobPostfix)));
        harmony.Patch(AccessTools.PropertyGetter(typeof(UI), nameof(UI.MousePositionOnUI)),
            prefix: new HarmonyMethod(typeof(FloorEdgesCase), nameof(MousePrefix)));
        // Noon, so the photographs are lit.
        Find.TickManager.gameStartAbsTick += ((12 - GenLocalDate.HourOfDay(c.Map) + 24) % 24) * GenDate.TicksPerHour;
        Arrange(c);
    }

    protected abstract void Arrange(Context c);

    private static void ExitPrefix(Pawn __instance, Rot4 exitDir)
    {
        if (__instance == null || !__instance.Spawned || Exits.ContainsKey(__instance.thingIDNumber))
            return;
        Exits[__instance.thingIDNumber] = new ExitRecord
        {
            Cell = __instance.Position,
            Job = __instance.CurJobDef?.defName,
            ExitFlag = __instance.CurJob?.exitMapOnArrival ?? false,
            Tick = Find.TickManager.TicksGame,
            Carried = __instance.carryTracker?.CarriedThing?.def.defName,
            Dir = exitDir,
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
        DropDanglingRelations(c);
        c.Check("all steps ran", step >= steps.Count, new { step, of = steps.Count });
        c.Check("no step timed out", TimedOut.Count == 0, new { TimedOut });
        c.Check("every screenshot was written", MissingShots.Count == 0, new { missing = MissingShots });
        Verify(c);
    }

    protected abstract void Verify(Context c);

    /// <summary>Runner hygiene before its save/reload: a world or map pawn can hold a relation to a generated relative
    /// that was never saved (faction or world generation), which the reload reports as a warning and the run as
    /// invalid (seen with no test pawn involved). Drop only those relations.
    /// UNPROVEN MITIGATION: it has never been seen to drop anything (every run so far logged 0), so a pass may only
    /// mean the warning didn't occur. Any drop is logged with both pawns' names, so a relation to a pawn that should
    /// have been saved (e.g. one that left the map) can't pass silently.</summary>
    private static void DropDanglingRelations(Context c)
    {
        var pawns = Find.WorldPawns.AllPawnsAliveOrDead.Concat(Find.Maps.SelectMany(m => m.mapPawns.AllPawns)).Distinct().ToList();
        int dropped = 0;
        var names = new List<string>();
        foreach (var p in pawns)
        {
            if (p.relations == null)
                continue;
            foreach (var rel in p.relations.DirectRelations.ToList())
            {
                Pawn other = rel.otherPawn;
                if (other == null || (!other.Spawned && !other.IsWorldPawn() && other.ParentHolder == null) || other.Discarded)
                {
                    p.relations.RemoveDirectRelation(rel);
                    dropped++;
                    names.Add(p.LabelShortCap + " -> " + (other == null ? "null" : other.LabelShortCap + " (" + other.ThingID + ")")
                        + " [" + rel.def?.defName + "]");
                }
            }
        }
        if (dropped > 0)
            Log.Message("[AASB test] dropped " + dropped + " dangling relation(s) before the reload: " + string.Join("; ", names));
        c.Event("dangling-relations-dropped", new { dropped, names });
    }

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

    /// <summary>Remember a pawn the game generated (an incident's), so its relations are cleared like ours.</summary>
    protected void Track(Pawn p)
    {
        if (p != null && !made.Contains(p))
            made.Add(p);
    }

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

    public static bool OnGapCell(IntVec3 c) => OnGap(c);

    protected static bool OnGap(IntVec3 c) =>
        c.z == FloorEdgesFixture.GroundMinZ && c.x >= FloorEdgesFixture.GapMinX && c.x <= FloorEdgesFixture.GapMaxX;

    protected object Describe(Pawn p)
    {
        Exits.TryGetValue(p.thingIDNumber, out var r);
        return new
        {
            pawn = p.LabelShort, spawned = p.Spawned, dead = p.Dead, position = p.Spawned ? p.Position.ToString() : null,
            exited = Exits.ContainsKey(p.thingIDNumber), cell = r.Cell.ToString(), job = r.Job, exitFlag = r.ExitFlag,
            dir = r.Dir.IsValid ? r.Dir.ToStringHuman() : null,
            tick = r.Tick, carried = r.Carried, jobStarts = JobStarts.TryGetValue(p.thingIDNumber, out int n) ? n : 0,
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
    private Pawn stairDigger;
    private int stairWallBefore;
    private static readonly CellRect StairPocket = CellRect.FromLimits(30, 22, 33, 25);
    private Pawn animal;
    private Pawn raidAnimal;
    private List<Pawn> sideGroup;
    private int ringRockBefore;
    private int sealedJobsAtStart;
    private int sealedWatchStart;

    public override string Id => "aasb.floor-edges.dig";
    public override string Intent =>
        "A walled-in raider digs out to an open floor edge; a basement raider with no edge on its floor digs to a ladder, climbs and leaves; a raider's pack animal sealed in the basement stays without job spam; animals can find exits via an open ladder; an open x-side keeps vanilla's exit";
    public override string[] RequiredDefs => new[] { "AB2_LadderUp", "Granite", "Muffalo" };

    private int StairWallRock() =>
        CellRect.FromLimits(29, 22, 29, 25).Cells.Count(x => x.GetEdifice(Map)?.def.building?.isNaturalRock == true);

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
            // The surrounding rock is diggable. Use impassable terrain to isolate this pocket from the ladders.
            var openAir = c.Def<TerrainDef>("AB_OpenAir");
            foreach (var cell in FloorEdgesFixture.SealedPocket.ExpandedBy(1).EdgeCells)
            {
                FloorEdgesFixture.Clear(Map, cell);
                Map.roofGrid.SetRoof(cell, null);
                Map.terrainGrid.SetTerrain(cell, openAir);
            }
            sealedIn = MakePawn(hostile, new IntVec3(43, 0, 23), c.Def<PawnKindDef>("Muffalo"));
            LordMaker.MakeNewLord(hostile, new LordJob_ExitMapBest(LocomotionUrgency.Jog, canDig: true), Map, new[] { sealedIn });
            sideGroup = Group(Friendly(), new LordJob_ExitMapBest(LocomotionUrgency.Jog),
                new IntVec3(8, 0, 110), new IntVec3(8, 0, 111));
            animal = MakePawn(null, new IntVec3(62, 0, 22), c.Def<PawnKindDef>("Muffalo"));
            raidAnimal = MakePawn(hostile, new IntVec3(66, 0, 26), c.Def<PawnKindDef>("Muffalo"));

            c.Check("premise: the walled-in raider cannot walk to any edge",
                !Map.reachability.CanReachMapEdge(digger.Position, TraverseParms.For(digger, Danger.Deadly, TraverseMode.ByPawn, false)));
            c.Check("premise: the sealed basement pack animal cannot walk to any edge",
                !Map.reachability.CanReachMapEdge(sealedIn.Position, TraverseParms.For(sealedIn, Danger.Deadly, TraverseMode.ByPawn, false)));

            IntVec3 gap = new IntVec3(102, 0, FloorEdgesFixture.GroundMinZ);
            foreach (var (who, label) in new[] { (animal, "wild animal"), (raidAnimal, "raider's animal") })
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
                c.Check("stair trip, " + label + ": reachable and offered the upper exit through the open ladder",
                    walk && digReach && pathFound && ours && ABBands.BandOf(Map, ourSpot) == 1, detail);
            }
            c.Check("the sealed pack animal gets no exit spot in either mode, and has no crossing to dig to",
                !RCellFinder.TryFindBestExitSpot(sealedIn, out _, TraverseMode.PassAllDestroyableThings, false)
                && !RCellFinder.TryFindBestExitSpot(sealedIn, out _, TraverseMode.ByPawn, false)
                && !RCellFinder.TryFindRandomExitSpot(sealedIn, out _, TraverseMode.PassAllDestroyableThings));
            sealedWatchStart = c.Tick;
        });
        Do(() =>
        {
            var order = JobMaker.MakeJob(JobDefOf.Goto,
                new IntVec3(FloorEdgesFixture.AnimalLadder.x + 2, 0, FloorEdgesFixture.AnimalLadder.z + 64));
            order.playerForced = true;
            raidAnimal.jobs.StartJob(order, JobCondition.InterruptForced);
        });
        Until("the raider's animal climbed the open ladder",
            () => raidAnimal.Spawned && ABBands.BandOf(Map, raidAnimal.Position) == 1, 2400);
        View(new IntVec3(128, 0, 88), 28f);
        Do(() => StartVideo("dig", 6, ("rock ring", new IntVec3(153, 0, 107)), ("seam gap", new IntVec3(102, 0, FloorEdgesFixture.GroundMinZ))));
        Until("the digger and the side group left", () => Left(digger) && sideGroup.All(Left), 12000);
        Do(StopVideo);

        // A raider in a roofed basement pocket one rock column east of the ladder pocket. The basement has no open
        // edge, so its dig target is on the ground floor. It digs through to the ladder, climbs and leaves.
        Do(() =>
        {
            foreach (var cell in StairPocket)
            {
                FloorEdgesFixture.Clear(Map, cell);
                Map.terrainGrid.SetTerrain(cell, c.Def<TerrainDef>("Gravel"));
                Map.roofGrid.SetRoof(cell, RoofDefOf.RoofRockThick);
                Map.fogGrid.Unfog(cell);
            }
            stairWallBefore = StairWallRock();
            var hostile = Hostile();
            stairDigger = MakePawn(hostile, new IntVec3(32, 0, 23));
            bool walk = Map.reachability.CanReachMapEdge(stairDigger.Position,
                TraverseParms.For(stairDigger, Danger.Deadly, TraverseMode.ByPawn, false));
            bool ownFloor = RCellFinder.TryFindRandomPawnEntryCell(out _, Map, 0f, true,
                x => ABBands.BandOf(Map, x) == 0 && stairDigger.CanReach(x, PathEndMode.OnCell, Danger.Deadly, false, false,
                    TraverseMode.PassAllDestroyableThings));
            bool found = RCellFinder.TryFindBestExitSpot(stairDigger, out IntVec3 spot, TraverseMode.PassAllDestroyableThings, false);
            // Like vanilla's, the random finder has no roof rule, so the open edge cells of the roofed seam and side
            // rooms count. Forty tries can miss them, so ask often.
            var randomSpots = new List<IntVec3>();
            for (int i = 0; i < 40; i++)
                if (RCellFinder.TryFindRandomExitSpot(stairDigger, out IntVec3 s, TraverseMode.PassAllDestroyableThings))
                    randomSpots.Add(s);
            bool randomOwnFloor = randomSpots.Count > 0
                && randomSpots.All(s => ABBands.BandOf(Map, s) == 0 && s.OnEdge(Map) && s.Standable(Map));
            var detail = new { walk, ownFloor, found, spot = spot.ToString(), randomFound = randomSpots.Count, randomOwnFloor,
                ground = ABBands.BandOf(Map, spot) == 1 && spot.OnEdge(Map) };
            c.Event("dig-to-stairs", detail);
            c.Check("dig to stairs, premise: the raider cannot walk out and has no dig target on its own floor", !walk && !ownFloor, detail);
            c.Check("dig to stairs: the best finder picks a ground-floor edge past the ladder; the random finder only picks basement edge cells",
                found && detail.ground && randomOwnFloor, detail);
            LordMaker.MakeNewLord(hostile, new LordJob_ExitMapBest(LocomotionUrgency.Jog, canDig: true), Map, new[] { stairDigger });
        });
        View(new IntVec3(28, 0, 24), 11f);
        Do(() => StartVideo("dig-to-stairs", 5, ("ladder", FloorEdgesFixture.VisitorLadder), ("raider's pocket", new IntVec3(32, 0, 23))));
        Until("stair digger climbed to the ground floor", () => stairDigger.Spawned && ABBands.BandOf(Map, stairDigger.Position) == 1, 8000);
        Do(StopVideo);
        View(new IntVec3(18, 0, 98), 20f);
        Do(() => StartVideo("stairs-up", 5, ("ladder top", FloorEdgesFixture.VisitorLadder + new IntVec3(0, 0, 64)),
            ("opened west side", new IntVec3(0, 0, 110))));
        Until("stair digger left", () => Left(stairDigger), 6000);
        Do(StopVideo);
        Do(() => sealedJobsAtStart = JobStarts.TryGetValue(sealedIn.thingIDNumber, out int n) ? n : 0);
        Hold(1200);
        Do(() => Dismiss(new[] { digger, sealedIn, animal, raidAnimal, stairDigger }.Concat(sideGroup)));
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
        c.Check("dig to stairs: the raider broke through the rock column to the ladder pocket", StairWallRock() < stairWallBefore,
            new { before = stairWallBefore, after = StairWallRock() });
        c.Check("dig to stairs: the raider climbed the ladder and left from a ground-floor edge (the gap or the opened west side)",
            stairDigger != null && Left(stairDigger) && ABBands.BandOf(Map, Exits[stairDigger.thingIDNumber].Cell) == 1
            && ABFloorEdges.IsFloorEdge(ABBands.CompOf(Map), Map, Exits[stairDigger.thingIDNumber].Cell), Describe(stairDigger));
        c.Check("dig to stairs: the raider did not churn through jobs (fewer than 40 job starts)",
            stairDigger != null && JobStarts.TryGetValue(stairDigger.thingIDNumber, out int stairJobs) && stairJobs < 40,
            Describe(stairDigger));
        c.Check("the sealed basement pack animal never left", sealedIn != null && !Exits.ContainsKey(sealedIn.thingIDNumber),
            Describe(sealedIn));
        c.Check("the sealed basement pack animal did not spam jobs (under one start per 20 ticks)",
            jobs * 20 < watched, new { jobs, watched, sinceGroupsLeft = jobs - sealedJobsAtStart });
    }
}

/// <summary>Digging out across floors, on four floors (basement, ground, two upper). A granite block stands on the
/// ground floor and every floor above it, hollowed into pockets one rock column apart, with ladders staggered so each
/// floor needs its own dig.</summary>
public sealed class FloorEdgesDigFloorsScenario : FloorEdgesCase
{
    private const int Top = 3;
    private static readonly CellRect Block = CellRect.FromLimits(157, 24, 175, 36);
    private static readonly CellRect LoneBlock = CellRect.FromLimits(220, 24, 232, 36);
    private const int LoneX = 226;
    private static readonly IntVec3 ElevatorAt = new IntVec3(43, 0, 23);

    private Pawn digger;
    private Pawn stuck;
    private Pawn packAnimal;
    private readonly List<int> floors = new List<int>();
    private readonly List<int> stuckFloors = new List<int>();
    private readonly int[] rockBefore = new int[Top + 1];
    private readonly int[] rockAfter = new int[Top + 1];
    private int watchStart;
    private int watchEnd;
    private int stuckJobs;
    private int animalJobs;

    public override string Id => "aasb.floor-edges.dig-floors";
    public override string Intent =>
        "A raider sealed on the top floor digs floor by floor down to the ground floor's gap; pawns with no route to an offered edge stay put";
    public override string[] RequiredDefs => new[] { "AB2_LadderUp", "AB2_Elevator", "Granite", "Muffalo" };
    public override FixtureProvider Fixture => new FloorEdgesFixture(4);

    private static int PocketX(int i) => 154 + 6 * i;

    private static IntVec3 At(int band, int x, int z = 30) => new IntVec3(x, 0, band * 64 + z);

    private static CellRect OnBand(CellRect r, int band) => CellRect.FromLimits(r.minX, r.minZ + band * 64, r.maxX, r.maxZ + band * 64);

    private int Rock(int band) => OnBand(Block, band).Cells.Count(x => x.GetEdifice(Map)?.def.building?.isNaturalRock == true);

    private static int Jobs(Pawn p) => JobStarts.TryGetValue(p.thingIDNumber, out int n) ? n : 0;

    private void Note(Pawn p, List<int> into)
    {
        if (!p.Spawned)
            return;
        int band = ABBands.BandOf(Map, p.Position);
        if (into.Count == 0 || into[into.Count - 1] != band)
            into.Add(band);
    }

    private static IEnumerable<int> DigFloors(int own, int ground, int count) =>
        (IEnumerable<int>)AccessTools.Method(typeof(ABFloorEdges), "DigFloors").Invoke(null, new object[] { own, ground, count });

    private void Watch()
    {
        Note(digger, floors);
        Note(stuck, stuckFloors);
    }

    private void Build(Context c)
    {
        var gravel = c.Def<TerrainDef>("Gravel");
        var granite = c.Def<ThingDef>("Granite");
        var openAir = c.Def<TerrainDef>("AB_OpenAir");
        // Pocket i on floor b: the ladder up to floor i + 1 stands in pocket i of floors i and i + 1.
        bool Hollow(int band, int x, int z)
        {
            if (z < 28 || z > 32)
                return false;
            if (Math.Abs(x - LoneX) <= 2)
                return band == 2 || band == 3;
            return (band > 1 && Math.Abs(x - PocketX(band - 1)) <= 2) || (Math.Abs(x - PocketX(band)) <= 2);
        }
        var roofSync = AccessTools.Field(AccessTools.TypeByName("AsAboveSoBelow.ABSkySync"), "Suspended");
        var prior = roofSync.GetValue(null);
        roofSync.SetValue(null, true);
        try
        {
            foreach (var cell in CellRect.FromLimits(0, 128, Map.Size.x - 1, 64 * 4 - 3))
            {
                if (ABBands.CompOf(Map).InGutter(cell))
                    continue;
                FloorEdgesFixture.Clear(Map, cell);
                Map.terrainGrid.SetTerrain(cell, openAir);
                Map.roofGrid.SetRoof(cell, null);
            }
            for (int band = 1; band <= Top; band++)
            {
                foreach (var cell in OnBand(Block, band).Cells.Concat(OnBand(LoneBlock, band).Cells))
                {
                    FloorEdgesFixture.Clear(Map, cell);
                    Map.terrainGrid.SetTerrain(cell, gravel);
                    Map.roofGrid.SetRoof(cell, RoofDefOf.RoofRockThick);
                    Map.fogGrid.Unfog(cell);
                    if (!Hollow(band, cell.x, cell.z - band * 64))
                        GenSpawn.Spawn(granite, cell, Map);
                }
            }
            // The basement pocket with the elevator: ringed by impassable terrain, so there is nothing to dig.
            foreach (var cell in FloorEdgesFixture.SealedPocket.ExpandedBy(1).EdgeCells)
            {
                FloorEdgesFixture.Clear(Map, cell);
                Map.roofGrid.SetRoof(cell, null);
                Map.terrainGrid.SetTerrain(cell, openAir);
            }
        }
        finally
        {
            roofSync.SetValue(null, prior);
        }
        Map.roofCollapseBuffer.Clear();
        for (int i = 1; i < Top; i++)
            FloorEdgesFixture.Link(c, "AB2_LadderUp", At(i, PocketX(i)));
        FloorEdgesFixture.Link(c, "AB2_LadderUp", At(2, LoneX));
        FloorEdgesFixture.Link(c, "AB2_Elevator", ElevatorAt);
        // The car on the next floor can't be stood on, so nothing rides out of the pocket.
        foreach (var cell in ElevatorAt.GetEdifice(Map).OccupiedRect())
            Map.terrainGrid.SetTerrain(cell + new IntVec3(0, 0, 64), c.Def<TerrainDef>("WaterDeep"));
        Map.roofCollapseBuffer.Clear();
    }

    private bool WalksOut(Pawn p) =>
        Map.reachability.CanReachMapEdge(p.Position, TraverseParms.For(p, Danger.Deadly, TraverseMode.ByPawn, false));

    private static readonly System.Reflection.FieldInfo SearchField =
        AccessTools.Field(AccessTools.TypeByName("AsAboveSoBelow.ABDigExitPath"), "Current");

    /// <summary>A dig-mode path request to <paramref name="cell"/>. With <paramref name="proved"/> it runs as the exit
    /// job giver's own request does, with the cell recorded as the pawn's proved dig exit.</summary>
    private PawnPath DigPath(Pawn pawn, IntVec3 cell, bool proved)
    {
        if (proved)
        {
            object search = Activator.CreateInstance(SearchField.FieldType, true);
            AccessTools.Field(SearchField.FieldType, "Pawn").SetValue(search, pawn);
            AccessTools.Field(SearchField.FieldType, "Spot").SetValue(search, cell);
            SearchField.SetValue(null, search);
        }
        try
        {
            return Map.pathFinder.FindPathNow(pawn.Position, cell,
                TraverseParms.For(pawn, Danger.Deadly, TraverseMode.PassAllDestroyableThings));
        }
        finally
        {
            if (proved)
                SearchField.SetValue(null, null);
        }
    }

    /// <summary>Compare one flood with the dig-mode path search on random walkable or diggable cells.</summary>
    private void CheckAgreement(Context c, Pawn pawn, string label)
    {
        var wrong = new List<string>();
        int inside = 0, outside = 0;
        var type = AccessTools.TypeByName("AsAboveSoBelow.ABDigReach");
        using (var reach = (IDisposable)AccessTools.Method(type, "From").Invoke(null,
            new object[] { pawn, TraverseMode.PassAllDestroyableThings, Danger.Deadly, true }))
        {
            var contains = (Func<IntVec3, bool>)Delegate.CreateDelegate(typeof(Func<IntVec3, bool>), reach, AccessTools.Method(type, "Contains"));
            for (int i = 0; i < 20000 && (inside < 40 || outside < 40); i++)
            {
                IntVec3 cell = CellFinder.RandomCell(Map);
                if (i % 2 == 0)
                    cell = OnBand(i % 4 == 0 ? Block : LoneBlock, Rand.RangeInclusive(1, Top)).RandomCell;
                bool reached = contains(cell);
                if (cell == pawn.Position || (!cell.Walkable(Map) && cell.GetEdifice(Map) == null) || (reached ? inside : outside) >= 40)
                    continue;
                if (reached)
                    inside++;
                else
                    outside++;
                using (var path = DigPath(pawn, cell, proved: true))
                    if (path.Found != reached)
                        wrong.Add(cell + (reached ? " flooded, no path" : " path, not flooded"));
            }
        }
        c.Check("the dig search agrees with FindPathNow for " + label, wrong.Count == 0 && inside > 0 && outside > 0,
            new { inside, outside, wrong });
    }

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            c.Check("dig floor order: own floor, toward the ground floor, then by distance from it",
                DigFloors(4, 1, 5).SequenceEqual(new[] { 4, 3, 2, 1, 0 })
                && DigFloors(2, 1, 5).SequenceEqual(new[] { 2, 1, 0, 3, 4 })
                && DigFloors(0, 2, 6).SequenceEqual(new[] { 0, 1, 2, 3, 4, 5 })
                && DigFloors(2, 2, 5).SequenceEqual(new[] { 2, 3, 1, 4, 0 }));
            Build(c);
            var hostile = Hostile();
            digger = MakePawn(hostile, At(Top, PocketX(Top)));
            // A pawn that cannot mine punches the rock for days. Vanilla allows both; the case needs a miner.
            for (int i = 0; i < 30 && StatDefOf.MiningSpeed.Worker.IsDisabledFor(digger); i++)
            {
                FloorEdgesFixture.Retire(digger);
                digger = MakePawn(hostile, At(Top, PocketX(Top)));
            }
            digger.skills.GetSkill(SkillDefOf.Mining).Level = 12;
            stuck = MakePawn(hostile, At(2, LoneX - 1, 29));
            packAnimal = MakePawn(Friendly(), ElevatorAt + new IntVec3(-2, 0, -2), c.Def<PawnKindDef>("Muffalo"));
        });
        Do(() =>
        {
            for (int band = 1; band <= Top; band++)
                rockBefore[band] = Rock(band);
            c.Check("premise: none of the three can walk to an edge", !WalksOut(digger) && !WalksOut(stuck) && !WalksOut(packAnimal),
                new { digger = WalksOut(digger), stuck = WalksOut(stuck), packAnimal = WalksOut(packAnimal) });

            IntVec3 gap = new IntVec3(102, 0, FloorEdgesFixture.GroundMinZ);
            using (var path = DigPath(digger, gap, proved: true))
            {
                var bands = path.Found ? path.NodesReversed.Select(x => ABBands.BandOf(Map, x)).Reverse().ToList() : new List<int>();
                var order = bands.Where((b, i) => i == 0 || bands[i - 1] != b).ToArray();
                Thing block = path.FirstBlockingBuilding(out IntVec3 before, digger);
                c.Check("a dig-mode path from the top floor crosses the ladders down to the gap",
                    order.SequenceEqual(new[] { 3, 2, 1 }) && block != null && ABBands.BandOf(Map, block.Position) == Top,
                    new { path.Found, order, block = block?.ToString(), before = before.ToString() });
            }
            foreach (var mode in new[] { ABEdgeMode.AllFloors, ABEdgeMode.GroundFloorOnly })
            {
                ABFloorEdges.ApplyMode(mode);
                bool best = RCellFinder.TryFindBestExitSpot(digger, out IntVec3 spot, TraverseMode.PassAllDestroyableThings, false);
                bool random = RCellFinder.TryFindRandomExitSpot(digger, out IntVec3 rs, TraverseMode.PassAllDestroyableThings);
                c.Check(mode + ": the sealed raider's best exit is the ground floor's gap; its own floor offers the random finder nothing",
                    best && OnGap(spot) && !random, new { best, spot = spot.ToString(), random, rs = rs.ToString() });
            }
            ABFloorEdges.ApplyMode(ABEdgeMode.AllFloors);

            var portals = AccessTools.TypeByName("AsAboveSoBelow.ABNativePortals");
            var car = ElevatorAt.GetEdifice(Map) as Building_ABStairs2;
            var others = car?.Counterparts.Where(x => x != null && x.Spawned && ABBands.BandOf(Map, x.Position) == 1).ToList() ?? new List<Building_ABStairs2>();
            c.Check("premise: the elevator links the pocket to the next floor, but its blocked car does not carry the visitor's pack animal",
                others.Count > 0 && others.All(x => (bool)AccessTools.Method(portals, "Crossable", new[] { typeof(Building_Door), typeof(Building_Door) })
                        .Invoke(null, new object[] { car, x })
                    && !(bool)AccessTools.Method(portals, "CanCarry").Invoke(null, new object[] { packAnimal, car, x })),
                new { others = others.Select(x => x.Position.ToString()) });
            foreach (var p in new[] { stuck, packAnimal })
                c.Check("no exit for " + p.kindDef.defName + " with no route to an offered edge",
                    !RCellFinder.TryFindBestExitSpot(p, out _, TraverseMode.PassAllDestroyableThings, false)
                    && !RCellFinder.TryFindRandomExitSpot(p, out _, TraverseMode.PassAllDestroyableThings));
            CheckAgreement(c, digger, "the sealed raider");
            CheckAgreement(c, stuck, "the raider on two joined floors");
            CheckAgreement(c, packAnimal, "the pack animal");

            // Only the exit job giver's own request to the exit it was given passes. Any other dig-mode request across
            // floors, such as a sapper's, is refused as before (#23).
            bool found = RCellFinder.TryFindBestExitSpot(digger, out IntVec3 exit, TraverseMode.PassAllDestroyableThings, false);
            using (var path = DigPath(digger, exit, proved: false))
                c.Check("a dig-mode path across floors outside the exit job giver is still refused, even right after the exit search",
                    found && !path.Found && SearchField.GetValue(null) == null, new { found, exit = exit.ToString(), path.Found });
            var giveJob = AccessTools.Method(typeof(JobGiver_ExitMap), "TryGiveJob");
            bool threw = false;
            try
            {
                giveJob.Invoke(new JobGiver_ExitMapBest(), new object[] { null });
            }
            catch (System.Reflection.TargetInvocationException)
            {
                threw = true;
            }
            c.Check("an exception in the exit job giver leaves no exit recorded", threw && SearchField.GetValue(null) == null, new { threw });
            digger.mindState.duty = new PawnDuty(DutyDefOf.ExitMapBest) { canDig = true };
            var dig = (Job)giveJob.Invoke(new JobGiver_ExitMapBest(), new object[] { digger });
            c.Check("the exit job giver mines the first wall on the raider's own floor and leaves no exit recorded",
                dig?.def == JobDefOf.Mine && ABBands.BandOf(Map, dig.targetA.Cell) == Top && SearchField.GetValue(null) == null,
                new { job = dig?.ToString() });

            foreach (var p in new[] { digger, stuck, packAnimal })
                LordMaker.MakeNewLord(p.Faction, new LordJob_ExitMapBest(LocomotionUrgency.Jog, canDig: true), Map, new[] { p });
            watchStart = c.Tick;
        });
        for (int band = Top; band >= 1; band--)
        {
            int b = band;
            // Ladder pocket and the pocket the raider starts this floor in.
            int centre = b == Top ? (PocketX(b) + PocketX(b - 1)) / 2 : b == 1 ? PocketX(1) - 3 : (PocketX(b) + PocketX(b - 1)) / 2;
            View(At(b, centre), 9f);
            Do(() => StartVideo("floor-" + (b - 1), 6));
            if (b > 1)
                Until("raider left floor +" + (b - 1), () => { Watch(); return digger.Spawned && ABBands.BandOf(Map, digger.Position) < b; }, 6000);
            else
                Until("raider broke out on the ground floor", () => { Watch(); return digger.Spawned && digger.Position.x < Block.minX; }, 6000);
            Do(StopVideo);
        }
        View(new IntVec3(118, 0, 78), 22f);
        Do(() => StartVideo("leaving", 6, ("seam gap", new IntVec3(102, 0, FloorEdgesFixture.GroundMinZ))));
        Until("raider left", () => { Watch(); return Left(digger); }, 6000);
        Do(StopVideo);
        Do(() =>
        {
            for (int band = 1; band <= Top; band++)
                rockAfter[band] = Rock(band);
            watchEnd = c.Tick;
            stuckJobs = Jobs(stuck);
            animalJobs = Jobs(packAnimal);
            c.Event("stuck", new { stuck = Describe(stuck), floors = stuckFloors, animal = Describe(packAnimal) });
            Dismiss(new[] { digger, stuck, packAnimal });
        });
    }

    protected override void Verify(Context c)
    {
        c.Check("the raider went down floor by floor and never back up", floors.SequenceEqual(new[] { 3, 2, 1 }), new { floors });
        c.Check("the raider dug through rock on every floor it passed",
            Enumerable.Range(1, Top).All(b => rockAfter[b] < rockBefore[b]), new { rockBefore, rockAfter });
        c.Check("the raider left through the ground floor's gap", digger != null && Left(digger) && OnGap(Exits[digger.thingIDNumber].Cell),
            Describe(digger));
        c.Check("the raider did not churn through jobs (fewer than 60 job starts)", digger != null && Jobs(digger) < 60, Describe(digger));
        int watched = Math.Max(1, watchEnd - watchStart);
        c.Check("the raider on two joined floors did not leave, dig for nothing or go back and forth",
            stuck != null && !Exits.ContainsKey(stuck.thingIDNumber) && stuckFloors.Count <= 1
            && OnBand(LoneBlock, 2).Cells.Concat(OnBand(LoneBlock, 3).Cells).Count(x => x.GetEdifice(Map)?.def.defName == "Granite") == 2 * (13 * 13 - 25),
            new { stuckFloors });
        c.Check("the raider on two joined floors and the pack animal did not spam jobs (under one start per 20 ticks)",
            stuckJobs * 20 < watched && animalJobs * 20 < watched, new { stuckJobs, animalJobs, watched });
        c.Check("the pack animal never left its floor or the map", packAnimal != null && !Exits.ContainsKey(packAnimal.thingIDNumber),
            Describe(packAnimal));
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
        Do(() => CheckIsolation(c, "after building"));
        View(new IntVec3(148, 0, 68), 8f);
        Do(() => Point(RoomA));
        Shot("room-edge-outdoors");
        Do(() => Point(RoomB));
        Shot("room-inside-bedroom");
        View(new IntVec3(83, 0, 58), 8f);
        Do(() => Point(SeamRoomCell));
        Shot("room-basement-edge");
        Do(ReleaseMouse);
        Do(() => ModeChecks(c));
        Do(() => CheckIsolation(c, "after rebuilding"));
    }

    public override void AfterReload(Context c)
    {
        CheckIsolation(c, "after reload");
    }

    private static void CheckIsolation(Context c, string stage)
    {
        Map map = c.Map;
        Room surface = RoomA.GetRoom(map);
        Room basement = SeamRoomCell.GetRoom(map);
        Room enclosed = RoomB.GetRoom(map);
        var bands = ABBands.CompOf(map);
        c.Check(stage + ": seam rooms have distinct identities and only their own playable floor cells",
            surface != null && basement != null && surface != basement
            && surface.Cells.All(bands.RectOfBand(1).Contains)
            && basement.Cells.All(bands.RectOfBand(0).Contains),
            new { surface = RoomInfo(surface), basement = RoomInfo(basement) });
        c.Check(stage + ": roofed seam rooms use outdoor temperature and the enclosed bedroom stays indoors",
            surface?.OpenRoofCount == 0 && surface.UsesOutdoorTemperature
            && basement?.OpenRoofCount == 0 && basement.UsesOutdoorTemperature
            && enclosed?.OpenRoofCount == 0 && enclosed.ProperRoom && !enclosed.UsesOutdoorTemperature);
        if (surface == null || basement == null || enclosed == null)
            return;

        float surfaceTemperature = surface.Temperature;
        float basementTemperature = basement.Temperature;
        try
        {
            surface.Temperature = 80f;
            basement.Temperature = -12f;
            surface.TempTracker.EqualizeTemperature();
            c.Check(stage + ": equalizing the surface room leaves the basement temperature intact",
                Mathf.Abs(surface.Temperature - map.mapTemperature.OutdoorTemp) < 0.01f
                && basement.Temperature == -12f,
                new { surface = surface.Temperature, basement = basement.Temperature });
        }
        finally
        {
            surface.Temperature = surfaceTemperature;
            basement.Temperature = basementTemperature;
        }

        bool inVacuum = map.Biome.inVacuum;
        try
        {
            map.Biome.inVacuum = true;
            c.Check(stage + ": vacuum getters expose the seam rooms and spare the enclosed bedroom",
                surface.ExposedToSpace && surface.Vacuum == 1f
                && basement.ExposedToSpace && basement.Vacuum == 1f && !enclosed.ExposedToSpace);
        }
        finally
        {
            map.Biome.inVacuum = inVacuum;
        }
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

    private static readonly AccessTools.FieldRef<Room, bool> StatsAndRoleDirty =
        AccessTools.FieldRefAccess<Room, bool>("statsAndRoleDirty");

    private static bool RoleDirty(Room r) => r != null && StatsAndRoleDirty(r);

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
        // Read every room's role, so each starts clean; the flip must dirty exactly the rooms it touched.
        foreach (var room in Map.regionGrid.AllRooms)
            _ = room.Role;
        Room seamRoom = SeamRoomCell.GetRoom(Map);
        Room innerRoom = InnerRoomCell.GetRoom(Map);
        Room roomB = RoomB.GetRoom(Map);
        bool cleanBefore = !RoleDirty(seamRoom) && !RoleDirty(innerRoom) && !RoleDirty(roomB);

        int seamId = seamRoom.ID;
        float originalTemperature = seamRoom.Temperature;
        const float seamTemperature = -12f;
        seamRoom.Temperature = seamTemperature;
        bool outdoorBefore = seamRoom.UsesOutdoorTemperature;
        int flipped = ABFloorEdges.ApplyMode(ABEdgeMode.GroundFloorOnly);
        var thermalCells = seamRoom.TempTracker.EqualizeCellsForReading;
        var basement = ABBands.RectOfBand(Map, 0);
        c.Check("ground floor only: same room and temperature with refreshed same-floor thermal samples",
            outdoorBefore && !seamRoom.UsesOutdoorTemperature
            && seamRoom == SeamRoomCell.GetRoom(Map) && seamRoom.ID == seamId
            && seamRoom.Temperature == seamTemperature
            && thermalCells.Any(basement.Contains)
            && thermalCells.All(cell => basement.Contains(cell) || ABBands.InGutter(Map, cell)),
            new { seamId, seamTemperature, samples = thermalCells.Count });
        var dirty = new { cleanBefore, seam = RoleDirty(seamRoom), inner = RoleDirty(innerRoom), roomB = RoleDirty(roomB),
            seamRoom = seamRoom?.ID, innerRoom = innerRoom?.ID, roomBId = roomB?.ID };
        c.Event("mode-rooms-dirty", dirty);
        c.Check("ground floor only: the room holding a flipped region (the basement seam pocket's) has its stats and role marked dirty; rooms with no flipped region (an inner basement pocket, the ground floor bedroom) do not",
            cleanBefore && RoleDirty(seamRoom) && !RoleDirty(innerRoom) && !RoleDirty(roomB), dirty);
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

        const float indoorTemperature = 37f;
        seamRoom.Temperature = indoorTemperature;
        int back = ABFloorEdges.ApplyMode(ABEdgeMode.AllFloors);
        c.Check("all floors again: same room and temperature with outdoor thermal samples cleared",
            seamRoom.UsesOutdoorTemperature && seamRoom == SeamRoomCell.GetRoom(Map)
            && seamRoom.ID == seamId && seamRoom.Temperature == indoorTemperature
            && seamRoom.TempTracker.EqualizeCellsForReading.Count == 0,
            new { seamId, stored = seamRoom.Temperature });
        seamRoom.Temperature = originalTemperature;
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
        c.Check("room photographs taken in media runs", !Media || Shots.Count == 3, new { Shots });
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
            c.Check("the no-build strip is vanilla's (10 cells from the map edge, cell and rect tests)",
                new IntVec3(9, 0, 50).InNoBuildEdgeArea(Map) && !new IntVec3(10, 0, 50).InNoBuildEdgeArea(Map)
                && new CellRect(9, 40, 3, 3).InNoBuildEdgeArea(Map) && !new CellRect(10, 40, 3, 3).InNoBuildEdgeArea(Map)
                && new CellRect(40, 88, 3, 3).InNoBuildEdgeArea(Map));
            c.Check("an edge cell near the map centre: none (vanilla's early-out); near the edge: one on the edge",
                !CellFinder.TryFindRandomEdgeCellNearWith(Map.Center, 12f, Map, x => true, out _)
                && CellFinder.TryFindRandomEdgeCellNearWith(new IntVec3(50, 0, 5), 12f, Map, x => true, out IntVec3 nearEdge)
                && nearEdge.OnEdge(Map));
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

/// <summary>PR1b routes onto other floors' edges, built on the #44 map at runtime (the exits and dig cases keep the
/// plain fixture). Basement: an open, unroofed mouth on the floor's top row with a ladder up, a sealed mouth beside it
/// with no route anywhere, and a small roofed pocket one rock column from the mouth. Sky: a ridge (a plateau over a
/// granite mountain on the ground floor) reaching the sky floor's bottom row, with a ladder up from an alcove in the
/// mountain.</summary>
public static class ArrivalRoutes
{
    public static readonly CellRect Mouth = CellRect.FromLimits(110, 50, 118, 61);
    public static readonly IntVec3 MouthLadder = new IntVec3(114, 0, 52);
    public static readonly CellRect SealedMouth = CellRect.FromLimits(130, 54, 136, 61);
    public static readonly CellRect DigPocket = CellRect.FromLimits(120, 50, 123, 53);
    public static readonly CellRect Mountain = CellRect.FromLimits(140, 64, 175, 95);
    public static readonly CellRect Alcove = CellRect.FromLimits(150, 93, 152, 95);
    public static readonly IntVec3 RidgeLadder = new IntVec3(151, 0, 94);
    public static readonly CellRect Ridge = CellRect.FromLimits(140, 128, 175, 159);
    public const int BasementTop = 61;
    public const int SkyBottom = 128;

    public static bool OnMouthEdge(IntVec3 c) => Mouth.Contains(c) && c.z == BasementTop;
    public static bool OnRidgeEdge(IntVec3 c) => Ridge.Contains(c) && c.z == SkyBottom;
    public static bool OnSealedMouth(IntVec3 c) => SealedMouth.Contains(c);

    public static void Build(Context c)
    {
        Map map = c.Map;
        var gravel = c.Def<TerrainDef>("Gravel");
        var granite = c.Def<ThingDef>("Granite");
        var roofSync = AccessTools.Field(AccessTools.TypeByName("AsAboveSoBelow.ABSkySync"), "Suspended");
        var prior = roofSync.GetValue(null);
        roofSync.SetValue(null, true);
        try
        {
            // The sky floor is generated from the map (a mountain below makes a plateau above), and the map differs
            // from run to run. Reset it to open air so the ridge is the only ground up there.
            var openAir = c.Def<TerrainDef>("AB_OpenAir");
            foreach (var cell in CellRect.FromLimits(0, 128, map.Size.x - 1, 189))
            {
                FloorEdgesFixture.Clear(map, cell);
                map.terrainGrid.SetTerrain(cell, openAir);
                map.roofGrid.SetRoof(cell, null);
            }
            foreach (var rect in new[] { Mouth, SealedMouth })
            {
                foreach (var cell in rect)
                {
                    FloorEdgesFixture.Clear(map, cell);
                    map.terrainGrid.SetTerrain(cell, gravel);
                    map.roofGrid.SetRoof(cell, null);
                    map.fogGrid.Unfog(cell);
                }
            }
            foreach (var cell in DigPocket)
            {
                FloorEdgesFixture.Clear(map, cell);
                map.terrainGrid.SetTerrain(cell, gravel);
                map.roofGrid.SetRoof(cell, RoofDefOf.RoofRockThick);
                map.fogGrid.Unfog(cell);
            }
            foreach (var cell in Mountain)
            {
                if (Alcove.Contains(cell))
                {
                    FloorEdgesFixture.Clear(map, cell);
                }
                else if (cell.GetEdifice(map) == null)
                {
                    FloorEdgesFixture.Clear(map, cell);
                    GenSpawn.Spawn(granite, cell, map);
                }
                map.roofGrid.SetRoof(cell, RoofDefOf.RoofRockThick);
            }
            foreach (var cell in Ridge)
            {
                FloorEdgesFixture.Clear(map, cell);
                map.terrainGrid.SetTerrain(cell, gravel);
                map.roofGrid.SetRoof(cell, null);
                map.fogGrid.Unfog(cell);
            }
        }
        finally
        {
            roofSync.SetValue(null, prior);
        }
        map.roofCollapseBuffer.Clear();
        foreach (var at in new[] { MouthLadder, RidgeLadder })
        {
            var def = c.Def<ThingDef>("AB2_LadderUp");
            var thing = ThingMaker.MakeThing(def, GenStuff.DefaultStuffFor(def));
            thing.SetFactionDirect(Faction.OfPlayer);
            GenSpawn.Spawn(thing, at, map);
        }
        map.roofCollapseBuffer.Clear();
    }

    public static string Where(IntVec3 c)
    {
        if (!c.IsValid)
            return "none";
        if (FloorEdgesCase.OnGapCell(c))
            return "gap";
        if (OnMouthEdge(c))
            return "mouth";
        if (OnRidgeEdge(c))
            return "ridge";
        if (OnSealedMouth(c))
            return "sealed";
        return "other " + c;
    }

    /// <summary>Entry cells the way every walk-in asks for them, tallied by place.</summary>
    public static Dictionary<string, int> SampleEntries(Map map, int n)
    {
        var tally = new Dictionary<string, int>();
        for (int i = 0; i < n; i++)
        {
            string key = RCellFinder.TryFindRandomPawnEntryCell(out IntVec3 c, map, CellFinder.EdgeRoadChance_Neutral)
                ? Where(c) : "failed";
            if (key.StartsWith("other"))
                key = "other";
            tally.TryGetValue(key, out int k);
            tally[key] = k + 1;
        }
        return tally;
    }

    public static int Get(Dictionary<string, int> d, string k) => d.TryGetValue(k, out int v) ? v : 0;
}

/// <summary>Shared pieces of the two PR1b arrival cases.</summary>
public abstract class FloorEdgesArrivalCase : FloorEdgesCase
{
    public override string[] RequiredDefs => new[] { "AB2_LadderUp", "Granite", "Muffalo", "Silver" };

    protected Pawn colonist;

    /// <summary>A drafted colonist standing on the ground floor: the visitor incident requires one.</summary>
    protected void AddColonist(Context c)
    {
        colonist = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer,
            forceGenerateNewPawn: true, canGeneratePawnRelations: false));
        colonist.relations?.ClearAllRelations();
        Track(colonist);
        GenSpawn.Spawn(colonist, new IntVec3(40, 0, 110), Map);
        colonist.drafter.Drafted = true;
    }

    protected List<Pawn> NewArrivals(Faction faction, HashSet<Pawn> before) =>
        Map.mapPawns.SpawnedPawnsInFaction(faction).Where(p => !before.Contains(p)).ToList();

    /// <summary>Run a real visitor-group incident (vanilla worker, our faction) and return who arrived. (Not the
    /// traveller incident: on this map every route between floors is a ladder, and travellers refuse routes through
    /// closed doors, so a traveller group could only ever cross the ground floor.)</summary>
    protected List<Pawn> Visitors(Context c, out IntVec3 spawn)
    {
        var faction = Friendly();
        var before = new HashSet<Pawn>(Map.mapPawns.SpawnedPawnsInFaction(faction));
        var parms = new IncidentParms { target = Map, faction = faction, points = -1f, forced = true };
        bool ok = IncidentDefOf.VisitorGroup.Worker.TryExecute(parms);
        spawn = parms.spawnCenter;
        var arrived = NewArrivals(faction, before);
        foreach (var p in arrived)
            Track(p);
        c.Event("visitors", new { ok, spawn = spawn.ToString(), where = ArrivalRoutes.Where(spawn),
            band = spawn.IsValid ? ABBands.BandOf(Map, spawn) : -1, pawns = arrived.Select(p => p.Position.ToString()).ToArray(),
            pawnBands = arrived.Select(p => ABBands.BandOf(Map, p.Position)).ToArray() });
        return arrived;
    }
}

public sealed class FloorEdgesArrivalsScenario : FloorEdgesArrivalCase
{
    private Pawn thief;
    private Thing silver;
    private string thiefJobSource;
    private List<Pawn> visitors;
    private IntVec3 visitorSpawn;
    private readonly List<string> visitorTries = new List<string>();
    private Pawn digger;
    private int pocketRockBefore;

    public override string Id => "aasb.floor-edges.arrivals";
    public override string Intent =>
        "All floors: a thief leaves via the seam; arrivals land on a connected basement mouth, a sky ridge and the ground gap but never a sealed mouth; walled-in pawns on other floors get own-floor dig targets";

    private int PocketWallRock() =>
        CellRect.FromLimits(119, 50, 119, 53).Cells.Count(x => x.GetEdifice(Map)?.def.building?.isNaturalRock == true);

    protected override void Arrange(Context c)
    {
        // ---- a thief on the #44 map ----
        Do(() =>
        {
            ABFloorEdges.ApplyMode(ABEdgeMode.AllFloors);
            var hostile = Hostile();
            silver = ThingMaker.MakeThing(c.Def<ThingDef>("Silver"));
            silver.stackCount = 150;
            GenSpawn.Spawn(silver, new IntVec3(66, 0, 100), Map);
            thief = MakePawn(hostile, new IntVec3(60, 0, 100));
            Job job = null;
            try
            {
                job = new JobGiver_Steal().TryIssueJobPackage(thief, default(JobIssueParams)).Job;
                thiefJobSource = job != null ? "JobGiver_Steal" : null;
            }
            catch (Exception e)
            {
                c.Event("steal-giver-threw", new { e = e.ToString() });
            }
            if (job == null)
            {
                // Same job JobGiver_Steal builds, for when its item search declines the silver.
                RCellFinder.TryFindBestExitSpot(thief, out IntVec3 spot);
                job = JobMaker.MakeJob(JobDefOf.Steal, silver, spot);
                job.count = silver.stackCount;
                thiefJobSource = "manual (JobGiver_Steal's shape)";
            }
            c.Event("thief-job", new { source = thiefJobSource, item = job.targetA.Thing?.LabelShort, spot = job.targetB.Cell.ToString() });
            c.Check("the thief's exit spot is on the seam gap (patched TryFindBestExitSpot)", OnGap(job.targetB.Cell),
                new { spot = job.targetB.Cell.ToString() });
            thief.jobs.StartJob(job, JobCondition.InterruptForced);
        });
        View(new IntVec3(82, 0, 84), 22f);
        Do(() => StartVideo("thief", 5, ("silver", new IntVec3(66, 0, 100)), ("seam gap", new IntVec3(102, 0, 64))));
        Until("thief left", () => Left(thief), 5000);
        Do(StopVideo);

        // ---- routes onto the other floors ----
        Do(() =>
        {
            ArrivalRoutes.Build(c);
            AddColonist(c);
            var bands = ABBands.CompOf(Map);
            IntVec3 mouthEdge = new IntVec3(114, 0, ArrivalRoutes.BasementTop);
            IntVec3 ridgeEdge = new IntVec3(158, 0, ArrivalRoutes.SkyBottom);
            IntVec3 sealedEdge = new IntVec3(133, 0, ArrivalRoutes.BasementTop);
            c.Check("routes: the mouth and ridge edge cells are standable, unroofed and colony-connected; the sealed mouth is not connected",
                mouthEdge.Standable(Map) && !mouthEdge.Roofed(Map) && Map.reachability.CanReachColony(mouthEdge)
                && ridgeEdge.Standable(Map) && !ridgeEdge.Roofed(Map) && Map.reachability.CanReachColony(ridgeEdge)
                && sealedEdge.Standable(Map) && !Map.reachability.CanReachColony(sealedEdge),
                new { mouth = Map.reachability.CanReachColony(mouthEdge), ridge = Map.reachability.CanReachColony(ridgeEdge),
                    sealedMouth = Map.reachability.CanReachColony(sealedEdge), ridgeStandable = ridgeEdge.Standable(Map) });
            c.Check("routes: the mouth's, ridge's and sealed mouth's districts are at the map edge",
                mouthEdge.GetDistrict(Map).TouchesMapEdge && ridgeEdge.GetDistrict(Map).TouchesMapEdge
                && sealedEdge.GetDistrict(Map).TouchesMapEdge);

            // Every walk-in asks this.
            var tally = ArrivalRoutes.SampleEntries(Map, 400);
            c.Event("entries-all-floors", tally);
            c.Check("all floors: entries land on the basement mouth, the sky ridge and the ground gap",
                ArrivalRoutes.Get(tally, "mouth") > 0 && ArrivalRoutes.Get(tally, "ridge") > 0 && ArrivalRoutes.Get(tally, "gap") > 0, tally);
            c.Check("all floors: never on the sealed mouth, nowhere else, never failed",
                ArrivalRoutes.Get(tally, "sealed") == 0 && ArrivalRoutes.Get(tally, "other") == 0 && ArrivalRoutes.Get(tally, "failed") == 0, tally);

            // The Rot4 overloads: that side of each offered floor.
            var sides = new Dictionary<string, object>();
            bool sidesOk = true;
            foreach (var dir in new[] { Rot4.North, Rot4.East, Rot4.South, Rot4.West })
            {
                var bandsSeen = new HashSet<int>();
                bool allOnSide = true;
                for (int i = 0; i < 60; i++)
                {
                    IntVec3 r = CellFinder.RandomEdgeCell(dir, Map);
                    allOnSide &= ABFloorEdgeCells.OnFloorSide(bands, Map, r, dir);
                    bandsSeen.Add(ABBands.BandOf(Map, r));
                }
                var found = new List<string>();
                bool withOk = true;
                for (int i = 0; i < 20; i++)
                {
                    if (CellFinder.TryFindRandomEdgeCellWith(x => x.Standable(Map), Map, dir, 0f, out IntVec3 w))
                    {
                        withOk &= ABFloorEdgeCells.OnFloorSide(bands, Map, w, dir) && w.Standable(Map);
                        found.Add(ArrivalRoutes.Where(w));
                    }
                }
                sides[dir.ToStringHuman()] = new { allOnSide, bands = bandsSeen.OrderBy(x => x).ToArray(), withOk,
                    found = found.GroupBy(x => x.StartsWith("other") ? "other" : x).ToDictionary(g => g.Key, g => g.Count()) };
                sidesOk &= allOnSide && bandsSeen.Count == 3 && withOk;
            }
            c.Event("sides", sides);
            c.Check("all floors: the Rot4 pickers stay on that side of a floor and use all three floors", sidesOk, sides);
            bool northMouth = CellFinder.TryFindRandomEdgeCellWith(x => x.Standable(Map), Map, Rot4.North, 0f, out IntVec3 north);
            bool southRow = CellFinder.TryFindRandomEdgeCellWith(x => x.Standable(Map), Map, Rot4.South, 0f, out IntVec3 south);
            c.Check("all floors: north means each floor's top row (standable only on the basement's, z 61), south each floor's bottom row (gap or ridge)",
                northMouth && north.z == ArrivalRoutes.BasementTop && southRow && (OnGap(south) || ArrivalRoutes.OnRidgeEdge(south)),
                new { north = north.ToString(), south = south.ToString() });

            // A raid aimed at a point: the edge behind it, own floor first.
            IntVec3 groundPoint = new IntVec3(114, 0, 110);
            IntVec3 mousePoint = new IntVec3(114, 0, 56);
            bool g = RCellFinder.TryFindEdgeCellFromPositionAvoidingColony(groundPoint, Map,
                x => x.Standable(Map) && Map.reachability.CanReach(x, groundPoint, PathEndMode.OnCell, TraverseMode.NoPassClosedDoors, Danger.Some), out IntVec3 gEdge);
            bool m = RCellFinder.TryFindEdgeCellFromPositionAvoidingColony(mousePoint, Map,
                x => x.Standable(Map) && Map.reachability.CanReach(x, mousePoint, PathEndMode.OnCell, TraverseMode.NoPassClosedDoors, Danger.Some), out IntVec3 mEdge);
            c.Check("all floors: the edge behind a ground-floor target is on the ground floor; behind a basement target, on the basement",
                g && ABBands.BandOf(Map, gEdge) == 1 && ABFloorEdges.IsOfferedEdge(bands, Map, gEdge)
                && m && ABBands.BandOf(Map, mEdge) == 0 && ABFloorEdges.IsOfferedEdge(bands, Map, mEdge),
                new { ground = gEdge.ToString(), basement = mEdge.ToString() });

            // Walk-in facing: toward the centre of the floor entered, not the stack's.
            var facing = new List<object>();
            bool facingOk = true;
            for (int i = 0; i < 12; i++)
            {
                var parms = new IncidentParms { target = Map, faction = Hostile() };
                if (!PawnsArrivalModeDefOf.EdgeWalkIn.Worker.TryResolveRaidSpawnCenter(parms))
                    continue;
                IntVec3 centre = bands.RectOfBand(ABBands.BandOf(Map, parms.spawnCenter)).CenterCell;
                Rot4 want = Rot4.FromAngleFlat((centre - parms.spawnCenter).AngleFlat);
                Rot4 vanilla = Rot4.FromAngleFlat((Map.Center - parms.spawnCenter).AngleFlat);
                facingOk &= parms.spawnRotation == want;
                facing.Add(new { at = parms.spawnCenter.ToString(), got = parms.spawnRotation.ToStringHuman(),
                    want = want.ToStringHuman(), stackCentre = vanilla.ToStringHuman() });
            }
            c.Check("all floors: walk-in raids face the centre of the floor they entered", facingOk && facing.Count > 0, facing);
        });

        // ---- dig carry-overs ----
        Do(() =>
        {
            var bands = ABBands.CompOf(Map);
            var hostile = Hostile();
            var raidAnimal = MakePawn(hostile, new IntVec3(66, 0, 26), c.Def<PawnKindDef>("Muffalo"));
            bool gate = Map.reachability.CanReachMapEdge(raidAnimal.Position, TraverseParms.For(raidAnimal, Danger.Deadly, TraverseMode.ByPawn, true));
            bool bash = RCellFinder.TryFindBestExitSpot(raidAnimal, out IntVec3 bashSpot, TraverseMode.PassAllDestroyableThings, true);
            bool noBash = RCellFinder.TryFindBestExitSpot(raidAnimal, out IntVec3 noBashSpot, TraverseMode.PassAllDestroyableThings, false);
            bool rnd = RCellFinder.TryFindRandomExitSpot(raidAnimal, out IntVec3 rndSpot, TraverseMode.PassAllDestroyableThings);
            var detail = new { gate, bash, bashSpot = bashSpot.ToString(), noBash, noBashSpot = noBashSpot.ToString(), rnd, rndSpot = rndSpot.ToString() };
            c.Event("dig-canbash", detail);
            bool WalkableExit(IntVec3 spot) => ABFloorEdges.IsFloorEdge(bands, Map, spot)
                && raidAnimal.CanReach(spot, PathEndMode.OnCell, Danger.Deadly);
            c.Check("an animal with an open ladder gets a walkable exit with or without bashing",
                gate && bash && WalkableExit(bashSpot) && noBash && WalkableExit(noBashSpot)
                && rnd && WalkableExit(rndSpot), detail);
            FloorEdgesFixture.Retire(raidAnimal);

            // A pawn walled in on the sky ridge gets a dig target on the ridge's own edge.
            var granite = c.Def<ThingDef>("Granite");
            var ring = CellRect.FromLimits(157, 140, 163, 146);
            foreach (var cell in ring.EdgeCells)
                GenSpawn.Spawn(granite, cell, Map);
            var skyRaider = MakePawn(hostile, new IntVec3(160, 0, 143));
            bool skyWalk = Map.reachability.CanReachMapEdge(skyRaider.Position, TraverseParms.For(skyRaider, Danger.Deadly, TraverseMode.ByPawn, false));
            bool sky = RCellFinder.TryFindBestExitSpot(skyRaider, out IntVec3 skySpot, TraverseMode.PassAllDestroyableThings, false);
            c.Check("dig, sky: a raider walled in on the ridge cannot walk out but gets a dig target on the ridge's edge",
                !skyWalk && sky && ArrivalRoutes.OnRidgeEdge(skySpot), new { skyWalk, sky, skySpot = skySpot.ToString() });
            FloorEdgesFixture.Retire(skyRaider);
            foreach (var cell in ring.EdgeCells)
                cell.GetEdifice(Map)?.Destroy();

            // Live: a raider walled into a roofed pocket one rock column from the mouth digs out and leaves there.
            pocketRockBefore = PocketWallRock();
            digger = MakePawn(hostile, new IntVec3(122, 0, 51));
            LordMaker.MakeNewLord(hostile, new LordJob_ExitMapBest(LocomotionUrgency.Jog, canDig: true), Map, new[] { digger });
            c.Check("dig, basement: premise, the pocket raider cannot walk to any edge",
                !Map.reachability.CanReachMapEdge(digger.Position, TraverseParms.For(digger, Danger.Deadly, TraverseMode.ByPawn, false)));
        });
        View(new IntVec3(118, 0, 54), 12f);
        Do(() => StartVideo("dig-basement", 5, ("mouth (floor edge)", new IntVec3(114, 0, 61)), ("pocket", new IntVec3(122, 0, 51))));
        Until("pocket raider left", () => Left(digger), 6000);
        Do(StopVideo);

        // ---- real incidents ----
        Do(() =>
        {
            // Visitors: retried until a group lands off the ground floor (the media shot); every try is logged.
            for (int i = 0; i < 8; i++)
            {
                var group = Visitors(c, out IntVec3 spawn);
                visitorTries.Add(ArrivalRoutes.Where(spawn));
                if (group.Count > 0 && ABBands.BandOf(Map, spawn) != 1)
                {
                    visitors = group;
                    visitorSpawn = spawn;
                    break;
                }
                Dismiss(group);
            }
        });
        View(new IntVec3(150, 0, 140), 20f);
        Do(() =>
        {
            if (visitors != null)
                ViewAt(visitorSpawn);
        });
        Hold(20);
        Do(() => StartVideo("visitors-arrive", 5,
            ("arrived on " + (visitors == null ? "?" : ArrivalRoutes.Where(visitorSpawn)), visitorSpawn)));
        Hold(900);
        Do(StopVideo);
        Do(() =>
        {
            c.Event("visitor-tries", visitorTries);
            c.Event("visitors-after", visitors?.Select(p => new { at = p.Position.ToString(), band = ABBands.BandOf(Map, p.Position) }).ToArray());
            Dismiss(visitors ?? new List<Pawn>());

            // A raid (vanilla RaidEnemy, walk-in, immediate attack).
            var hostile = Hostile();
            var before = new HashSet<Pawn>(Map.mapPawns.SpawnedPawnsInFaction(hostile));
            var parms = new IncidentParms
            {
                target = Map, faction = hostile, points = 300f, forced = true,
                raidStrategy = RaidStrategyDefOf.ImmediateAttack, raidArrivalMode = PawnsArrivalModeDefOf.EdgeWalkIn,
            };
            bool ok = IncidentDefOf.RaidEnemy.Worker.TryExecute(parms);
            var raiders = NewArrivals(hostile, before);
            if (!ok)
            {
                var gp = IncidentParmsUtility.GetDefaultPawnGroupMakerParms(PawnGroupKindDefOf.Combat, parms);
                c.Event("raid-debug", new { points = parms.points, generated = PawnGroupMakerUtility.GeneratePawns(gp, false).Count(),
                    hidden = hostile.Hidden, def = hostile.def.defName });
            }
            foreach (var p in raiders)
                Track(p);
            var at = raiders.Select(p => p.Position).ToList();
            c.Event("raid", new { ok, spawn = parms.spawnCenter.ToString(), where = ArrivalRoutes.Where(parms.spawnCenter),
                rotation = parms.spawnRotation.ToStringHuman(), pawns = at.Select(x => x.ToString()).ToArray() });
            c.Check("a real walk-in raid arrives at a colony-connected offered edge (gap, mouth or ridge) and every raider stands on that floor",
                ok && raiders.Count > 0 && new[] { "gap", "mouth", "ridge" }.Contains(ArrivalRoutes.Where(parms.spawnCenter))
                && at.All(x => ABBands.BandOf(Map, x) == ABBands.BandOf(Map, parms.spawnCenter)),
                new { spawn = parms.spawnCenter.ToString(), pawns = at.Select(x => x.ToString()).ToArray() });
            Dismiss(raiders);

            // The entry is on the ground floor's south side. Its north opening and the basement's north mouth
            // are both reachable through open connectors. The west opening is reachable but on the wrong side.
            foreach (var cell in CellRect.FromLimits(20, 124, 24, 125).Cells.Concat(CellRect.FromLimits(0, 108, 1, 112).Cells))
                FloorEdgesFixture.Clear(Map, cell);
            var bands = ABBands.CompOf(Map);
            var entry = new IntVec3(102, 0, 64);
            c.Check("the basement's north mouth is reachable from the gap through the open ladder",
                Map.reachability.CanReach(entry, new IntVec3(114, 0, ArrivalRoutes.BasementTop),
                    PathEndMode.OnCell, TraverseMode.NoPassClosedDoors, Danger.None));
            var dests = new List<string>();
            bool allNorth = true;
            for (int i = 0; i < 20; i++)
            {
                bool travel = RCellFinder.TryFindTravelDestFrom(entry, Map, out IntVec3 dest);
                allNorth &= travel && (dest.z == 125 || ArrivalRoutes.OnMouthEdge(dest))
                    && ABFloorEdgeCells.OnFloorSide(bands, Map, dest, Rot4.North)
                    && Map.reachability.CanReach(entry, dest, PathEndMode.OnCell, TraverseMode.NoPassClosedDoors, Danger.None);
                dests.Add(travel ? dest.ToString() : "none");
            }
            c.Check("all floors: a traveller entering on the south side heads for a reachable north edge",
                allNorth, dests.GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count()));
            FloorEdgesFixture.Retire(colonist);
        });
    }

    private void ViewAt(IntVec3 cell)
    {
        if (!Media)
            return;
        Messages.Clear();
        Find.Selector.ClearSelection();
        int band = ABBands.BandOf(Map, cell);
        ABBandView.SetBand(Map, band, false);
        // Shift toward the floor's middle so the edge sits near the frame's border, not mid-frame over the gap.
        CellRect floor = ABBands.CompOf(Map).RectOfBand(band);
        float z = cell.z + (cell.z >= floor.CenterCell.z ? -8f : 8f);
        Find.CameraDriver.SetRootPosAndSize(new Vector3(cell.x + .5f, 0f, z + .5f), 20f);
    }

    protected override void Verify(Context c)
    {
        c.Check("the thief left through the seam gap carrying the silver, from its steal job",
            thief != null && Left(thief) && OnGap(Exits[thief.thingIDNumber].Cell) && Exits[thief.thingIDNumber].Job == "Steal"
            && Exits[thief.thingIDNumber].Carried == "Silver", Describe(thief));
        c.Check("the thief did not churn through jobs", thief != null && (!JobStarts.TryGetValue(thief.thingIDNumber, out int n) || n < 10), Describe(thief));
        c.Check("the pocket raider dug through the rock column", PocketWallRock() < pocketRockBefore,
            new { before = pocketRockBefore, after = PocketWallRock() });
        c.Check("the pocket raider left from the basement mouth's edge (its own floor)",
            digger != null && Left(digger) && ArrivalRoutes.OnMouthEdge(Exits[digger.thingIDNumber].Cell), Describe(digger));
        c.Check("a real visitor group arrived off the ground floor (basement mouth or sky ridge)", visitors != null && visitors.Count > 0,
            new { tries = visitorTries, spawn = visitorSpawn.ToString() });
    }
}

public sealed class FloorEdgesGroundOnlyScenario : FloorEdgesArrivalCase
{
    private Pawn ridgeVisitor;
    private Pawn sideRoomPawn;
    private Pawn digger;
    private int sideWatchStart;
    private readonly List<string> visitorTries = new List<string>();
    private List<Pawn> lastVisitors;
    private IntVec3 lastSpawn;

    public override string Id => "aasb.floor-edges.ground-only";
    public override string Intent =>
        "Ground floor only: switching re-flags the live map; every entry and exit is on the ground floor; a basement pawn with only the stack's x side gets no exit and no job spam";

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            ABFloorEdges.ApplyMode(ABEdgeMode.AllFloors);
            ArrivalRoutes.Build(c);
            AddColonist(c);
            IntVec3 mouthEdge = new IntVec3(114, 0, ArrivalRoutes.BasementTop);
            bool before = mouthEdge.GetRegion(Map).touchesMapEdge;
            int flipped = ABFloorEdges.ApplyMode(ABEdgeMode.GroundFloorOnly);
            bool after = mouthEdge.GetRegion(Map).touchesMapEdge;
            c.Check("switching to ground floor only re-flags the live map in place (the mouth's region stops being an edge)",
                before && !after && flipped > 0 && ABMod.Settings.edgeMode == ABEdgeMode.GroundFloorOnly, new { before, after, flipped });

            var tally = ArrivalRoutes.SampleEntries(Map, 400);
            c.Event("entries-ground-only", tally);
            c.Check("ground floor only: every entry is the ground floor's gap", ArrivalRoutes.Get(tally, "gap") == 400, tally);
            var bandsSeen = new HashSet<int>();
            for (int i = 0; i < 200; i++)
                bandsSeen.Add(ABBands.BandOf(Map, CellFinder.RandomEdgeCell(Map)));
            foreach (var dir in new[] { Rot4.North, Rot4.East, Rot4.South, Rot4.West })
                for (int i = 0; i < 30; i++)
                    bandsSeen.Add(ABBands.BandOf(Map, CellFinder.RandomEdgeCell(dir, Map)));
            c.Check("ground floor only: the random edge pickers stay on the ground floor", bandsSeen.SetEquals(new[] { 1 }),
                bandsSeen.ToArray());
            bool north = CellFinder.TryFindRandomEdgeCellWith(x => x.Standable(Map), Map, Rot4.North, 0f, out IntVec3 n);
            c.Check("ground floor only: no north cell (the ground floor's top row is rock; the mouth is not offered)", !north, n.ToString());

            // Exits: finder checks for a pawn on each other floor.
            var ridgePawn = MakePawn(Friendly(), new IntVec3(158, 0, 135));
            var mouthPawn = MakePawn(Friendly(), new IntVec3(114, 0, 57));
            bool r = RCellFinder.TryFindBestExitSpot(ridgePawn, out IntVec3 rs);
            bool m = RCellFinder.TryFindBestExitSpot(mouthPawn, out IntVec3 ms);
            bool rr = RCellFinder.TryFindRandomExitSpot(ridgePawn, out IntVec3 rrs);
            c.Check("ground floor only: pawns on the ridge and in the mouth are sent to the ground floor's gap",
                r && OnGap(rs) && m && OnGap(ms) && rr && OnGap(rrs),
                new { ridge = rs.ToString(), mouth = ms.ToString(), ridgeRandom = rrs.ToString() });
            FloorEdgesFixture.Retire(ridgePawn);
            FloorEdgesFixture.Retire(mouthPawn);

            // The basement side room: x = 0 is the stack's boundary, so its district keeps vanilla's edge flag, but it
            // is not an offered floor. No stairs, so no exit at all.
            sideRoomPawn = MakePawn(Friendly(), new IntVec3(2, 0, 32));
            LordMaker.MakeNewLord(sideRoomPawn.Faction, new LordJob_ExitMapBest(LocomotionUrgency.Jog), Map, new[] { sideRoomPawn });
            bool reach = Map.reachability.CanReachMapEdge(sideRoomPawn.Position, TraverseParms.For(sideRoomPawn, Danger.Deadly, TraverseMode.ByPawn, false));
            bool best = RCellFinder.TryFindBestExitSpot(sideRoomPawn, out IntVec3 bs);
            bool rnd = RCellFinder.TryFindRandomExitSpot(sideRoomPawn, out IntVec3 rds);
            c.Event("side-room", new { reach, best, bs = bs.ToString(), rnd, rds = rds.ToString() });
            c.Check("ground floor only: the basement side-room pawn's district still reaches the map edge (vanilla's flag, so vanilla will not dig)",
                reach);
            c.Check("ground floor only: the basement side-room pawn gets no exit spot", !best && !rnd, new { bs = bs.ToString(), rds = rds.ToString() });
            sideWatchStart = c.Tick;

            ridgeVisitor = MakePawn(Friendly(), new IntVec3(158, 0, 135));
            LordMaker.MakeNewLord(ridgeVisitor.Faction, new LordJob_ExitMapBest(LocomotionUrgency.Jog), Map, new[] { ridgeVisitor });
        });
        View(new IntVec3(132, 0, 100), 32f);
        Do(() => StartVideo("ridge-visitor-ground-only", 6, ("ridge ladder", ArrivalRoutes.RidgeLadder), ("seam gap", new IntVec3(102, 0, 64))));
        Until("ridge visitor left", () => Left(ridgeVisitor), 6000);
        Do(StopVideo);
        Do(() =>
        {
            // One rock column from the basement mouth, whose edge is open but not offered in this mode.
            digger = MakePawn(Hostile(), new IntVec3(122, 0, 51));
            bool dig = RCellFinder.TryFindBestExitSpot(digger, out IntVec3 ds, TraverseMode.PassAllDestroyableThings, false);
            bool digRandom = RCellFinder.TryFindRandomExitSpot(digger, out IntVec3 dr, TraverseMode.PassAllDestroyableThings);
            c.Check("ground floor only: a raider walled in beside the basement mouth digs for the ground floor's gap; the random finder has no own-floor edge",
                dig && OnGap(ds) && !digRandom, new { dig, ds = ds.ToString(), digRandom, dr = dr.ToString() });
            LordMaker.MakeNewLord(digger.Faction, new LordJob_ExitMapBest(LocomotionUrgency.Jog, canDig: true), Map, new[] { digger });
        });
        Until("walled-in raider left", () => Left(digger), 9000);
        Do(() =>
        {
            for (int i = 0; i < 3; i++)
            {
                var group = Visitors(c, out IntVec3 spawn);
                visitorTries.Add(ArrivalRoutes.Where(spawn));
                if (i < 2)
                    Dismiss(group);
                else
                {
                    lastVisitors = group;
                    lastSpawn = spawn;
                }
            }
        });
        View(new IntVec3(102, 0, 76), 16f);
        Do(() => StartVideo("visitors-ground-only", 5, ("arrived on " + ArrivalRoutes.Where(lastSpawn), lastSpawn)));
        Hold(600);
        Do(StopVideo);
        Do(() => Dismiss(lastVisitors ?? new List<Pawn>()));
        Hold(1500);
        Do(() =>
        {
            Dismiss(new[] { sideRoomPawn, ridgeVisitor, colonist, digger });
            int back = ABFloorEdges.ApplyMode(ABEdgeMode.AllFloors);
            c.Check("switching back to all floors re-flags the mouth again",
                back > 0 && new IntVec3(114, 0, ArrivalRoutes.BasementTop).GetRegion(Map).touchesMapEdge, new { back });
        });
    }

    protected override void Verify(Context c)
    {
        c.Check("ground floor only: the ridge visitor took the ladder down and left through the ground floor's gap",
            ridgeVisitor != null && Left(ridgeVisitor) && OnGap(Exits[ridgeVisitor.thingIDNumber].Cell), Describe(ridgeVisitor));
        c.Check("ground floor only: the walled-in raider dug out and left through the ground floor's gap",
            digger != null && Left(digger) && OnGap(Exits[digger.thingIDNumber].Cell), Describe(digger));
        c.Check("ground floor only: real visitor groups all arrived on the ground floor's gap",
            visitorTries.Count == 3 && visitorTries.All(x => x == "gap"), visitorTries);
        int jobs = sideRoomPawn != null && JobStarts.TryGetValue(sideRoomPawn.thingIDNumber, out int n) ? n : 0;
        int watched = Math.Max(1, c.Tick - sideWatchStart);
        c.Check("ground floor only: the basement side-room pawn never left", sideRoomPawn != null && !Exits.ContainsKey(sideRoomPawn.thingIDNumber),
            Describe(sideRoomPawn));
        c.Check("ground floor only: the basement side-room pawn did not spam jobs (under one start per 20 ticks)",
            jobs * 20 < watched, new { jobs, watched });
    }
}

public sealed class FloorEdgesSettingsScenario : FloorEdgesCase
{
    private static int warnings;
    private static bool counting;
    private Harmony logHarmony;
    private Dialog_ModSettings dialog;
    private float priorUiScale = -1f;

    public override string[] RequiredDefs => new[] { "AB2_LadderUp", "Granite" };

    public override string Id => "aasb.floor-edges.settings";
    public override string Intent =>
        "A config with the removed arrival keys loads cleanly; the map-edge setting applies to the live map at once; settings tab screenshots";

    private static void CountPrefix()
    {
        if (counting)
            warnings++;
    }

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            logHarmony = new Harmony("aasb.test.floor-edges.settings-log");
            foreach (var name in new[] { nameof(Log.Error), nameof(Log.Warning), nameof(Log.ErrorOnce), nameof(Log.WarningOnce) })
                foreach (var m in typeof(Log).GetMethods().Where(x => x.Name == name))
                    logHarmony.Patch(m, prefix: new HarmonyMethod(typeof(FloorEdgesSettingsScenario), nameof(CountPrefix)));

            // A config written by the previous version: the master switch, all twelve toggles, plus the new key.
            string path = Path.Combine(c.Output, "Mod_old_ABSettings.xml");
            var old = new[] { "raider", "friendly", "animal" }
                .SelectMany(k => new[] { k + "ArriveUpper", k + "ArriveLower", k + "LeaveUpper", k + "LeaveLower" })
                .Select(k => "    <" + k + ">True</" + k + ">");
            File.WriteAllText(path, "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<SettingsBlock>\n"
                + "  <ModSettings Class=\"AsAboveSoBelow.ABSettings\">\n    <verboseLogging>False</verboseLogging>\n"
                + "    <crossLevelTravel>False</crossLevelTravel>\n" + string.Join("\n", old) + "\n"
                + "    <edgeMode>GroundFloorOnly</edgeMode>\n  </ModSettings>\n</SettingsBlock>\n");
            ABSettings loaded = null;
            string thrown = null;
            counting = true;
            try
            {
                Scribe.loader.InitLoading(path);
                try
                {
                    Scribe_Deep.Look(ref loaded, "ModSettings");
                }
                finally
                {
                    Scribe.loader.FinalizeLoading();
                }
            }
            catch (Exception e)
            {
                thrown = e.ToString();
            }
            finally
            {
                counting = false;
            }
            c.Check("an old config with crossLevelTravel and the twelve toggles loads without an exception, error or warning",
                loaded != null && thrown == null && warnings == 0, new { warnings, thrown });
            c.Check("the new edgeMode key is read from it", loaded?.edgeMode == ABEdgeMode.GroundFloorOnly);
            string fresh = Path.Combine(c.Output, "Mod_new_ABSettings.xml");
            File.WriteAllText(fresh, "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<SettingsBlock>\n  <ModSettings Class=\"AsAboveSoBelow.ABSettings\">\n    <crossLevelTravel>False</crossLevelTravel>\n  </ModSettings>\n</SettingsBlock>\n");
            ABSettings fromOld = null;
            Scribe.loader.InitLoading(fresh);
            try
            {
                Scribe_Deep.Look(ref fromOld, "ModSettings");
            }
            finally
            {
                Scribe.loader.FinalizeLoading();
            }
            c.Check("a config without edgeMode (an old one) defaults to all floors, whatever crossLevelTravel said",
                fromOld != null && fromOld.edgeMode == ABEdgeMode.AllFloors);
            c.Check("the game's own settings default to all floors", ABMod.Settings.edgeMode == ABEdgeMode.AllFloors);

            ArrivalRoutes.Build(c);
        });
        Do(() => OpenSettings(c, "settings-all-floors"));
        Shot("settings-all-floors");
        Do(() =>
        {
            CloseSettings();
            IntVec3 mouthEdge = new IntVec3(114, 0, ArrivalRoutes.BasementTop);
            var tp = TraverseParms.For(TraverseMode.PassDoors);
            bool before = mouthEdge.GetRegion(Map).touchesMapEdge && mouthEdge.GetDistrict(Map).TouchesMapEdge;
            var room = mouthEdge.GetRoom(Map);
            float tempBefore = room?.Temperature ?? 0f;
            int flipped = ABFloorEdges.ApplyMode(ABEdgeMode.GroundFloorOnly);
            bool after = mouthEdge.GetRegion(Map).touchesMapEdge || mouthEdge.GetDistrict(Map).TouchesMapEdge;
            bool entry = RCellFinder.TryFindRandomPawnEntryCell(out IntVec3 e, Map, 0f, true, x => ABBands.BandOf(Map, x) == 0);
            c.Check("the setting applies at once: the mouth's region and district leave the map edge, and no basement entry is offered",
                before && !after && flipped > 0 && !entry, new { before, after, flipped, entry, e = e.ToString() });
            c.Check("no region rebuild: the mouth's room object survives the switch",
                room != null && mouthEdge.GetRoom(Map) == room, new { tempBefore });
        });
        Do(() => OpenSettings(c, "settings-ground-only"));
        Shot("settings-ground-only");
        Do(() =>
        {
            // Back to the default BEFORE closing: closing the dialog writes the config.
            ABFloorEdges.ApplyMode(ABEdgeMode.AllFloors);
            CloseSettings();
            logHarmony?.UnpatchAll(logHarmony.Id);
        });
    }

    private void OpenSettings(Context c, string label)
    {
        if (!Media)
            return;
        var mod = LoadedModManager.GetMod<ABMod>();
        var tabField = AccessTools.Field(typeof(ABSettings), "tab");
        tabField.SetValue(ABMod.Settings, Enum.Parse(tabField.FieldType, "Arrivals"));
        // The test window is 1280 x 800; at the default UI scale the 900 x 700 dialog does not fit.
        if (priorUiScale < 0f)
            priorUiScale = Prefs.UIScale;
        Prefs.UIScale = 1f;
        dialog = new Dialog_ModSettings(mod);
        Find.WindowStack.Add(dialog);
        c.Event("settings-open", new { label, mode = ABMod.Settings.edgeMode.ToString() });
    }

    private void CloseSettings()
    {
        if (dialog != null)
        {
            // Dialog_ModSettings writes the config on close; callers make sure the mode is the default by then.
            Find.WindowStack.TryRemove(dialog, false);
            dialog = null;
        }
        if (priorUiScale >= 0f)
        {
            Prefs.UIScale = priorUiScale;
            priorUiScale = -1f;
        }
    }

    protected override void Verify(Context c)
    {
        c.Check("settings photographs taken in media runs", !Media || Shots.Count == 2, new { Shots });
    }
}

// ---- PR2: the exit grid, the no-build strip, exit direction, leaving near a point ----

/// <summary>Reflection access to Just Leave Already and Change Map Edge Limit, so this adapter builds without them.</summary>
public static class EdgeMods
{
    public const string Jla = "Timuttie.JustLeaveAlready.fork.mitasamodel";
    public const string Cmel = "kapitanoczywisty.changemapedge";

    public static object JlaSettings() =>
        AccessTools.Field(AccessTools.TypeByName("LeaveTheMap.LeaveTheMapMod"), "settings").GetValue(null);

    public static object GetJla(string field) => AccessTools.Field(JlaSettings().GetType(), field).GetValue(JlaSettings());

    public static void SetJla(string field, object value) =>
        AccessTools.Field(JlaSettings().GetType(), field).SetValue(JlaSettings(), value);

    public static object CmelSettings()
    {
        var t = AccessTools.TypeByName("ChangeMapEdge.ChangeMapEdge");
        var mod = AccessTools.Field(t, "Instance").GetValue(null);
        return AccessTools.Field(t, "settings").GetValue(mod);
    }

    public static int GetCmel(string field) => (int)AccessTools.Field(CmelSettings().GetType(), field).GetValue(CmelSettings());

    public static void SetCmel(string field, int value) =>
        AccessTools.Field(CmelSettings().GetType(), field).SetValue(CmelSettings(), value);
}

/// <summary>Shared pieces of the PR2 cases: colonists, drafted move orders, exit-grid and no-build census.</summary>
public abstract class FloorEdgesPr2Case : FloorEdgesArrivalCase
{
    public override string[] RequiredDefs => new[] { "AB2_LadderUp", "Granite", "Muffalo", "Silver", "Wall", "Steel" };

    protected Pawn Colonist(IntVec3 cell)
    {
        var p = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer,
            forceGenerateNewPawn: true, canGeneratePawnRelations: false));
        p.relations?.ClearAllRelations();
        if (p.health != null)
        {
            foreach (var hediff in p.health.hediffSet.hediffs.Where(h => h.def.isBad).ToList())
                p.health.RemoveHediff(hediff);
        }
        Track(p);
        GenSpawn.Spawn(p, cell, Map);
        p.drafter.Drafted = true;
        return p;
    }

    /// <summary>The player's drafted "Go here" on a cell, through vanilla's own float-menu action. Returns the job's
    /// exitMapOnArrival.</summary>
    protected bool Order(Pawn p, IntVec3 cell)
    {
        FloatMenuOptionProvider_DraftedMove.PawnGotoAction(cell, p, cell);
        return p.CurJob != null && p.CurJobDef == JobDefOf.Goto && p.CurJob.exitMapOnArrival;
    }

    protected bool Exit(IntVec3 c) => Map.exitMapGrid.IsExitCell(c);

    /// <summary>Log a cell rect's screen box for the next screenshot (drawn on it afterwards). A step: run it after the
    /// View it belongs to.</summary>
    protected void ShotBox(string shot, string label, CellRect rect) => Do(() =>
    {
        if (!Media)
            return;
        var cam = Find.Camera;
        Vector3 a = cam.WorldToScreenPoint(new Vector3(rect.minX, 0f, rect.minZ));
        Vector3 b = cam.WorldToScreenPoint(new Vector3(rect.maxX + 1, 0f, rect.maxZ + 1));
        Ctx.Event("shot-box", new { shot, label, x0 = a.x, y0 = Screen.height - a.y, x1 = b.x, y1 = Screen.height - b.y });
    });

    /// <summary>Wait for game ticks to pass (MapUsesExitGrid is cached per tick).</summary>
    protected void WaitTicks(int n)
    {
        int until = -1;
        Do(() => until = Find.TickManager.TicksGame + n);
        Until("ticks", () => Find.TickManager.TicksGame >= until, 600);
    }

    protected void RebuildExitGrid()
    {
        Map.exitMapGrid.Notify_LOSBlockerSpawned();
        _ = Map.exitMapGrid.Grid;
    }

    /// <summary>Exit cells per floor, in gutters, and deeper than <paramref name="width"/> from their floor's edge.</summary>
    protected Dictionary<string, int> ExitCensus(int width)
    {
        var bands = ABBands.CompOf(Map);
        var d = new Dictionary<string, int> { { "band0", 0 }, { "band1", 0 }, { "band2", 0 }, { "gutter", 0 }, { "interior", 0 } };
        BoolGrid grid = Map.exitMapGrid.Grid;
        if (grid == null)
        {
            d["noGrid"] = 1;
            return d;
        }
        foreach (var c in grid.ActiveCells)
        {
            if (bands.InGutter(c))
            {
                d["gutter"]++;
                continue;
            }
            int b = bands.BandOf(c);
            d["band" + b]++;
            CellRect r = bands.RectOfBand(b);
            int depth = Math.Min(Math.Min(c.x - r.minX, r.maxX - c.x), Math.Min(c.z - r.minZ, r.maxZ - c.z));
            if (depth >= width)
                d["interior"]++;
        }
        return d;
    }

    /// <summary>The overlay draws what the verdict says: GetCellBool equals IsExitCell (minus fog) on every cell.</summary>
    protected bool OverlayMatchesVerdict(out object detail)
    {
        var bad = new List<string>();
        int n = Map.cellIndices.NumGridCells;
        for (int i = 0; i < n; i++)
        {
            IntVec3 c = Map.cellIndices.IndexToCell(i);
            bool want = Exit(c) && !Map.fogGrid.IsFogged(i);
            if (Map.exitMapGrid.GetCellBool(i) != want)
                bad.Add(c.ToString());
        }
        detail = new { mismatches = bad.Count, sample = bad.Take(10).ToArray() };
        return bad.Count == 0;
    }

    /// <summary>Per-floor strip checks: the cell test at <paramref name="build"/> and <paramref name="zone"/> cells in from
    /// each floor's four sides, the rect test inside one floor and across a gutter, and the blueprint refusal.</summary>
    protected void StripChecks(Context c, int build, int zone, string label)
    {
        var bands = ABBands.CompOf(Map);
        var bad = new List<string>();
        for (int b = 0; b < bands.bandCount; b++)
        {
            CellRect r = bands.RectOfBand(b);
            int midX = (r.minX + r.maxX) / 2;
            int midZ = (r.minZ + r.maxZ) / 2;
            foreach (var (inside, outside) in new[]
            {
                (new IntVec3(midX, 0, r.minZ + build - 1), new IntVec3(midX, 0, r.minZ + build)),
                (new IntVec3(midX, 0, r.maxZ - build + 1), new IntVec3(midX, 0, r.maxZ - build)),
                (new IntVec3(r.minX + build - 1, 0, midZ), new IntVec3(r.minX + build, 0, midZ)),
                (new IntVec3(r.maxX - build + 1, 0, midZ), new IntVec3(r.maxX - build, 0, midZ)),
            })
            {
                if (!inside.InNoBuildEdgeArea(Map))
                    bad.Add("build: not in strip " + inside);
                if (outside.InNoBuildEdgeArea(Map))
                    bad.Add("build: in strip " + outside);
            }
            if (!new IntVec3(midX, 0, r.minZ + zone - 1).InNoZoneEdgeArea(Map) || new IntVec3(midX, 0, r.minZ + zone).InNoZoneEdgeArea(Map))
                bad.Add("zone: band " + b);
            // The rect test: a 3x3 just inside the strip line, the same just outside it.
            var inRect = new CellRect(midX, r.minZ + build - 1, 3, 3);
            var outRect = new CellRect(midX, r.minZ + build, 3, 3);
            if (!inRect.InNoBuildEdgeArea(Map))
                bad.Add("rect: not in strip " + inRect);
            if (outRect.InNoBuildEdgeArea(Map))
                bad.Add("rect: in strip " + outRect);
            // The blueprint: refused for the edge inside, not for the edge outside.
            string edge = "TooCloseToMapEdge".Translate();
            var inside2 = new IntVec3(midX + 10, 0, r.minZ + build - 1);
            var outside2 = new IntVec3(midX + 10, 0, r.minZ + build);
            string inReason = GenConstruct.CanPlaceBlueprintAt(ThingDefOf.Wall, inside2, Rot4.North, Map, stuffDef: ThingDefOf.Steel).Reason;
            string outReason = GenConstruct.CanPlaceBlueprintAt(ThingDefOf.Wall, outside2, Rot4.North, Map, stuffDef: ThingDefOf.Steel).Reason;
            if (inReason != edge)
                bad.Add("blueprint: not refused for the edge at " + inside2 + " (" + inReason + ")");
            if (outReason == edge)
                bad.Add("blueprint: refused for the edge at " + outside2);
        }
        // A rect across the gutter between the basement and the ground floor, well inside both x sides.
        var across = CellRect.FromLimits(90, 55, 92, 70);
        if (!across.InNoBuildEdgeArea(Map))
            bad.Add("rect across floors allowed");
        // A rect deep inside the ground floor.
        if (CellRect.FromLimits(90, 90, 94, 94).InNoBuildEdgeArea(Map))
            bad.Add("rect inside the ground floor refused");
        c.Check(label + ": every floor has its own strip, " + build + " cells for buildings and " + zone
            + " for zones, on all four sides; the rect test and blueprints agree; a rect across floors is refused",
            bad.Count == 0, bad.Take(20).ToArray());
        int probedBuild = ABFloorNoBuild.ProbeWidth(Map, bands, false);
        int probedZone = ABFloorNoBuild.ProbeWidth(Map, bands, true);
        c.Check(label + ": the dashed lines are drawn at the probed widths (" + build + ", " + zone + ")",
            probedBuild == build && probedZone == zone, new { probedBuild, probedZone });
    }

    /// <summary>Photograph the no-build lines on every floor, with a wall ghost refused inside the ground floor's strip
    /// and accepted outside it.</summary>
    protected void StripMedia(string prefix, int build)
    {
        Do(() =>
        {
            if (Media)
                Find.DesignatorManager.Select(BuildCopyCommandUtility.FindAllowedDesignator(ThingDefOf.Wall, false));
        });
        foreach (var (band, centre) in new[] { (1, new IntVec3(40, 0, 95)), (0, new IntVec3(40, 0, 31)), (2, new IntVec3(40, 0, 159)) })
        {
            View(centre, 36f);
            Do(() => Point(centre));
            Shot(prefix + "-lines-floor" + band);
        }
        View(new IntVec3(60, 0, 64 + build), 9f);
        Do(() => Point(new IntVec3(60, 0, 64 + build - 1)));
        Shot(prefix + "-blueprint-refused");
        Do(() => Point(new IntVec3(60, 0, 64 + build + 1)));
        Shot(prefix + "-blueprint-allowed");
        Do(() =>
        {
            ReleaseMouse();
            Find.DesignatorManager.Deselect();
        });
    }
}

/// <summary>Just Leave Already on: an exit grid on the home map. Rings on every floor, the width from JLA's setting,
/// the overlay matching the verdict, Ground-floor-only rings, drafted colonists forming caravans from the basement mouth
/// and the ground floor's seam (with the exit direction read on the floor), and no exit cells when JLA's home-map
/// switch is off.</summary>
public sealed class FloorEdgesExitGridScenario : FloorEdgesPr2Case
{
    private object priorHome;
    private object priorSize;
    private object priorEnabled;
    private Pawn mouthColonist;
    private Pawn gapColonist;
    private Pawn guardColonist;
    private bool mouthFlag;
    private bool gapFlag;
    private bool guardFlag;
    private IntVec3 guardTarget = new IntVec3(101, 0, FloorEdgesFixture.GroundMinZ);
    private Harmony dirHarmony;
    private static readonly List<(Rot4 dir, PlanetTile tile)> directionTiles = new List<(Rot4, PlanetTile)>();

    public override string Id => "aasb.floor-edges.exit-grid";
    public override string Intent =>
        "Just Leave Already: the exit grid rings every offered floor at JLA's width; drafted colonists form caravans from floor edges heading the floor's way; no exit cells when the grid is off";
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2", EdgeMods.Jla };

    private static void DirectionPostfix(Rot4 exitDir, PlanetTile __result) => directionTiles.Add((exitDir, __result));

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            directionTiles.Clear();
            dirHarmony = new Harmony("aasb.test.floor-edges.exit-grid-dir");
            dirHarmony.Patch(AccessTools.Method(typeof(CaravanExitMapUtility), "FindRandomStartingTileBasedOnExitDir",
                    new[] { typeof(PlanetTile), typeof(Rot4) }),
                postfix: new HarmonyMethod(typeof(FloorEdgesExitGridScenario), nameof(DirectionPostfix)));
            priorHome = EdgeMods.GetJla("AllowLeaveAtHome");
            priorSize = EdgeMods.GetJla("ExitGridSize");
            priorEnabled = EdgeMods.GetJla("ExitGridSizeEnabled");
            EdgeMods.SetJla("AllowLeaveAtHome", true);
            EdgeMods.SetJla("ExitGridSizeEnabled", true);
            EdgeMods.SetJla("ExitGridSize", 2);
            ABFloorEdges.ApplyMode(ABEdgeMode.AllFloors);
            ArrivalRoutes.Build(c);
        });
        WaitTicks(3);
        Do(() =>
        {
            RebuildExitGrid();
            var census = ExitCensus(2);
            c.Event("exit-grid-width-2", census);
            c.Check("JLA turns the exit grid on for the home map", Map.exitMapGrid.MapUsesExitGrid);
            c.Check("the ring width is JLA's ExitGridSize (2)", ABFloorExitGrid.RingWidth() == 2);
            c.Check("width 2: the ground floor's seam gap is an exit two rows deep",
                Exit(new IntVec3(102, 0, 64)) && Exit(new IntVec3(102, 0, 65)) && !Exit(new IntVec3(102, 0, 66)));
            c.Check("width 2: the basement mouth's seam row is an exit two rows deep",
                Exit(new IntVec3(114, 0, 61)) && Exit(new IntVec3(114, 0, 60)) && !Exit(new IntVec3(114, 0, 59)));
            c.Check("width 2: the sky ridge's seam row is an exit two rows deep",
                Exit(new IntVec3(150, 0, 128)) && Exit(new IntVec3(150, 0, 129)) && !Exit(new IntVec3(150, 0, 130)));
            c.Check("width 2: every floor has exit cells, no gutter cell and no cell deeper than the ring is one",
                census["band0"] > 0 && census["band1"] > 0 && census["band2"] > 0 && census["gutter"] == 0
                && census["interior"] == 0 && !census.ContainsKey("noGrid"), census);
            c.Check("rock is never an exit (the ground floor's granite x side)", !Exit(new IntVec3(0, 0, 100)) && !Exit(new IntVec3(1, 0, 100)));
            c.Check("the green overlay is exactly the exit cells", OverlayMatchesVerdict(out object overlay), overlay);

            EdgeMods.SetJla("ExitGridSize", 4);
            RebuildExitGrid();
            var census4 = ExitCensus(4);
            c.Event("exit-grid-width-4", census4);
            c.Check("width 4 (JLA's setting changed): the ring follows",
                ABFloorExitGrid.RingWidth() == 4 && Exit(new IntVec3(102, 0, 67)) && !Exit(new IntVec3(102, 0, 68))
                && Exit(new IntVec3(114, 0, 58)) && !Exit(new IntVec3(114, 0, 57)) && census4["interior"] == 0
                && census4["gutter"] == 0, census4);
            EdgeMods.SetJla("ExitGridSize", 2);

            ABFloorEdges.ApplyMode(ABEdgeMode.GroundFloorOnly);
            _ = Map.exitMapGrid.Grid;
            var ground = ExitCensus(2);
            c.Event("exit-grid-ground-only", ground);
            c.Check("ground floor only: the mode change rebuilds the grid; only the ground floor has a ring",
                ground["band0"] == 0 && ground["band2"] == 0 && ground["band1"] > 0 && Exit(new IntVec3(102, 0, 64))
                && !Exit(new IntVec3(114, 0, 61)) && !Exit(new IntVec3(150, 0, 128)), ground);
            ABFloorEdges.ApplyMode(ABEdgeMode.AllFloors);
            _ = Map.exitMapGrid.Grid;
            c.Check("all floors again: the rings come back", Exit(new IntVec3(114, 0, 61)) && Exit(new IntVec3(150, 0, 128)));
        });
        View(new IntVec3(102, 0, 67), 7f);
        ShotBox("exit-grid-ground", "ground floor: seam gap, exit ring 2 deep", CellRect.FromLimits(100, 64, 104, 65));
        Shot("exit-grid-ground");
        View(new IntVec3(114, 0, 58), 7f);
        ShotBox("exit-grid-basement", "basement: dug mouth, exit ring 2 deep", CellRect.FromLimits(110, 60, 118, 61));
        Shot("exit-grid-basement");
        View(new IntVec3(150, 0, 131), 8f);
        ShotBox("exit-grid-sky", "sky: ridge's edge, exit ring 2 deep", CellRect.FromLimits(140, 128, 175, 129));
        Shot("exit-grid-sky");

        // A drafted colonist in the basement mouth ordered onto its seam row: north on its floor, south on the stack.
        Do(() =>
        {
            mouthColonist = Colonist(new IntVec3(114, 0, 54));
            mouthFlag = Order(mouthColonist, new IntVec3(114, 0, ArrivalRoutes.BasementTop));
        });
        View(new IntVec3(114, 0, 57), 9f);
        Do(() => StartVideo("caravan-mouth", 4, ("basement's top edge", new IntVec3(114, 0, ArrivalRoutes.BasementTop))));
        Until("the mouth colonist left", () => Left(mouthColonist), 3000);
        Hold(30);
        Do(StopVideo);
        Do(() =>
        {
            if (!Media)
                return;
            var caravan = Find.WorldObjects.Caravans.FirstOrDefault(cv => cv.ContainsPawn(mouthColonist));
            if (caravan != null)
                CameraJumper.TryJumpAndSelect(caravan, CameraJumper.MovementMode.Cut);
            var driver = Find.WorldCameraDriver;
            driver.altitude = WorldCameraDriver.MinAltitude;
            AccessTools.Field(typeof(WorldCameraDriver), "desiredAltitude").SetValue(driver, WorldCameraDriver.MinAltitude);
            driver.JumpTo(Map.Tile);
        });
        Hold(30);
        Do(() =>
        {
            if (!Media || directionTiles.Count == 0)
                return;
            Vector2 home = GenWorldUI.WorldToUIPosition(Find.WorldGrid.GetTileCenter(Map.Tile)) * Prefs.UIScale;
            Vector2 dest = GenWorldUI.WorldToUIPosition(Find.WorldGrid.GetTileCenter(directionTiles[0].tile)) * Prefs.UIScale;
            c.Event("world-marks", new { screen = new[] { Screen.width, Screen.height }, home = new[] { home.x, home.y },
                dest = new[] { dest.x, dest.y }, dir = directionTiles[0].dir.ToStringHuman() });
        });
        Shot("caravan-world-direction");
        Do(() =>
        {
            CameraJumper.TryHideWorld();
            Find.Selector.ClearSelection();
        });
        Hold(10);

        // The same order onto the ground floor's seam gap: the colonist joins the caravan.
        Do(() =>
        {
            gapColonist = Colonist(new IntVec3(102, 0, 78));
            gapFlag = Order(gapColonist, new IntVec3(102, 0, FloorEdgesFixture.GroundMinZ));
        });
        View(new IntVec3(102, 0, 71), 12f);
        Do(() => StartVideo("caravan-gap", 4, ("ground floor's seam gap", new IntVec3(102, 0, FloorEdgesFixture.GroundMinZ))));
        Until("the gap colonist left", () => Left(gapColonist), 3000);
        Hold(30);
        Do(StopVideo);

        // JLA's home-map switch off: no grid, so a move onto the gap is a plain move.
        Do(() => EdgeMods.SetJla("AllowLeaveAtHome", false));
        WaitTicks(3);
        Do(() =>
        {
            c.Check("JLA's home switch off: the exit grid is off and the gap is no exit cell",
                !Map.exitMapGrid.MapUsesExitGrid && !Exit(guardTarget) && Map.exitMapGrid.Grid == null);
            guardColonist = Colonist(new IntVec3(101, 0, 78));
            guardFlag = Order(guardColonist, guardTarget);
        });
        Until("the guard colonist reached the gap", () => guardColonist.Spawned && guardColonist.Position == guardTarget, 2000);
        Hold(300);
        Do(() =>
        {
            c.Event("guard", Describe(guardColonist));
            Dismiss(new[] { guardColonist });
        });
    }

    protected override void Verify(Context c)
    {
        Caravan Of(Pawn p) => p == null ? null : Find.WorldObjects.Caravans.FirstOrDefault(cv => cv.ContainsPawn(p));
        c.Check("the drafted move onto the basement mouth's seam row is an exit order", mouthFlag);
        // Goto leaves on the first exit cell it steps on, so on the ring's inner row (width 2) as often as the edge.
        c.Check("the mouth colonist left from the mouth's exit ring and formed a caravan",
            mouthColonist != null && Left(mouthColonist) && ArrivalRoutes.Mouth.Contains(Exits[mouthColonist.thingIDNumber].Cell)
            && Exits[mouthColonist.thingIDNumber].Cell.z >= ArrivalRoutes.BasementTop - 1 && Of(mouthColonist) != null,
            Describe(mouthColonist));
        c.Check("its exit direction is its floor's: north (the stack's nearest edge is south)",
            mouthColonist != null && Exits.TryGetValue(mouthColonist.thingIDNumber, out var r) && r.Dir == Rot4.North
            && CellRect.WholeMap(Map).GetClosestEdge(r.Cell) == Rot4.South, Describe(mouthColonist));
        var tiles = directionTiles.Select(t => new { dir = t.dir.ToStringHuman(), tile = t.tile.ToString(),
            rot = Find.WorldGrid.GetRotFromTo(Map.Tile, t.tile).ToStringHuman() }).ToArray();
        c.Event("caravan-direction-tiles", tiles);
        c.Check("the new caravan sets off toward a world tile to the north",
            directionTiles.Count > 0 && directionTiles[0].dir == Rot4.North
            && Find.WorldGrid.GetRotFromTo(Map.Tile, directionTiles[0].tile) == Rot4.North, tiles);
        c.Check("the drafted move onto the ground floor's seam gap is an exit order", gapFlag);
        c.Check("the gap colonist left from the gap's exit ring into a caravan", gapColonist != null && Left(gapColonist)
            && OnGap(Exits[gapColonist.thingIDNumber].Cell - (Exits[gapColonist.thingIDNumber].Cell.z == FloorEdgesFixture.GroundMinZ + 1 ? IntVec3.North : IntVec3.Zero))
            && Of(gapColonist) != null, new { pawn = Describe(gapColonist), caravan = Of(gapColonist)?.Label,
                mouthCaravan = Of(mouthColonist)?.Label });
        c.Check("grid off: the same drafted move is a plain move; the colonist stood on the gap 300 ticks and stayed",
            !guardFlag && guardColonist != null && !Exits.ContainsKey(guardColonist.thingIDNumber), Describe(guardColonist));
        c.Check("exit-grid photographs taken in media runs", !Media || Shots.Count == 4, new { Shots });
    }

    public override void Teardown(Context c)
    {
        try
        {
            if (priorHome != null)
                EdgeMods.SetJla("AllowLeaveAtHome", priorHome);
            if (priorSize != null)
                EdgeMods.SetJla("ExitGridSize", priorSize);
            if (priorEnabled != null)
                EdgeMods.SetJla("ExitGridSizeEnabled", priorEnabled);
        }
        catch
        {
        }
        dirHarmony?.UnpatchAll(dirHarmony.Id);
        base.Teardown(c);
    }
}

/// <summary>Stock install (no exit-grid mod): the no-build strip on every floor at vanilla's width, the drafted-move
/// guard, the exit direction of a visitor leaving through the basement mouth, and leaving near a point.</summary>
public sealed class FloorEdgesNoBuildScenario : FloorEdgesPr2Case
{
    private Pawn guardColonist;
    private bool guardFlag;
    private IntVec3 guardTarget = new IntVec3(102, 0, FloorEdgesFixture.GroundMinZ);
    private Pawn mouthVisitor;
    private List<Pawn> nearGroup;
    private static readonly IntVec3 NearPoint = new IntVec3(102, 0, 72);

    public override string Id => "aasb.floor-edges.no-build";
    public override string Intent =>
        "No exit-grid mod: every floor has vanilla's no-build strip; a drafted move onto a seam never makes an exit order; a visitor leaving the basement mouth leaves northward; pawns leaving near a point use a seam";

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            ABFloorEdges.ApplyMode(ABEdgeMode.AllFloors);
            ArrivalRoutes.Build(c);
            StripChecks(c, 10, 5, "vanilla");
            c.Check("vanilla's own edge cells are in the strip too (nothing suppresses it any more)",
                new IntVec3(100, 0, 64).InNoBuildEdgeArea(Map) && new IntVec3(0, 0, 100).InNoBuildEdgeArea(Map));
        });
        StripMedia("vanilla", 10);

        // The guard: no exit grid on a home map, so a drafted move onto a seam never sets exitMapOnArrival.
        Do(() =>
        {
            c.Check("premise: the exit grid is off and the gap is not an exit cell",
                !Map.exitMapGrid.MapUsesExitGrid && !Exit(guardTarget) && guardTarget.OnEdge(Map));
            guardColonist = Colonist(new IntVec3(102, 0, 80));
            guardFlag = Order(guardColonist, guardTarget);
        });
        View(new IntVec3(102, 0, 72), 10f);
        Do(() => StartVideo("guard", 6, ("seam gap (a floor edge)", guardTarget)));
        Until("the guard colonist reached the gap", () => guardColonist.Spawned && guardColonist.Position == guardTarget, 2000);
        Hold(300);
        Do(StopVideo);
        Do(() =>
        {
            c.Event("guard", Describe(guardColonist));
            Dismiss(new[] { guardColonist });
        });

        // Leaving near a point and through the basement mouth.
        Do(() =>
        {
            bool near = CellFinder.TryFindRandomEdgeCellNearWith(NearPoint, 12f, Map, x => x.Standable(Map), out IntVec3 nearCell);
            bool far = CellFinder.TryFindRandomEdgeCellNearWith(new IntVec3(60, 0, 100), 12f, Map, x => x.Standable(Map), out _);
            bool mouth = CellFinder.TryFindRandomEdgeCellNearWith(new IntVec3(114, 0, 56), 8f, Map, x => x.Standable(Map), out IntVec3 mouthCell);
            var detail = new { near, nearCell = nearCell.ToString(), far, mouth, mouthCell = mouthCell.ToString() };
            c.Event("edge-near", detail);
            c.Check("an edge cell near a point: the seam gap within 12 of a point above it (vanilla gave up: the circle misses the stack's boundary)",
                near && OnGap(nearCell), detail);
            c.Check("an edge cell near a point: none 12 cells from no edge; the mouth's seam row near a point in the mouth",
                !far && mouth && ArrivalRoutes.OnMouthEdge(mouthCell), detail);
            ABFloorEdges.ApplyMode(ABEdgeMode.GroundFloorOnly);
            bool mouthGround = CellFinder.TryFindRandomEdgeCellNearWith(new IntVec3(114, 0, 56), 8f, Map, x => x.Standable(Map), out _);
            bool gapGround = CellFinder.TryFindRandomEdgeCellNearWith(NearPoint, 12f, Map, x => x.Standable(Map), out _);
            ABFloorEdges.ApplyMode(ABEdgeMode.AllFloors);
            c.Check("ground floor only: none near the basement mouth, the gap still", !mouthGround && gapGround,
                new { mouthGround, gapGround });

            var friendly = Friendly();
            nearGroup = Group(friendly, new LordJob_ExitMapNear(NearPoint, LocomotionUrgency.Jog, 12f),
                new IntVec3(80, 0, 100), new IntVec3(81, 0, 100));
            mouthVisitor = MakePawn(friendly, new IntVec3(114, 0, 55));
            LordMaker.MakeNewLord(friendly, new LordJob_ExitMapBest(LocomotionUrgency.Jog), Map, new[] { mouthVisitor });
        });
        View(new IntVec3(104, 0, 70), 22f);
        Do(() => StartVideo("leave-near", 6, ("seam gap", guardTarget), ("duty point", NearPoint)));
        Until("the near group and the mouth visitor left", () => nearGroup.All(Left) && Left(mouthVisitor), 5000);
        Do(StopVideo);
        Do(() => Dismiss(nearGroup.Concat(new[] { mouthVisitor })));
    }

    protected override void Verify(Context c)
    {
        c.Check("guard: a drafted move onto the seam gap with no exit grid is not an exit order", !guardFlag);
        c.Check("guard: the colonist stood on the seam gap for 300 ticks and is still on the map",
            guardColonist != null && !Exits.ContainsKey(guardColonist.thingIDNumber), Describe(guardColonist));
        c.Check("leaving near a point: the group left through the seam gap", nearGroup != null
            && nearGroup.All(p => Left(p) && OnGap(Exits[p.thingIDNumber].Cell)), nearGroup?.Select(Describe).ToArray());
        c.Check("a visitor leaving through the basement mouth's top row leaves north (its floor's side), not south (the stack's)",
            mouthVisitor != null && Left(mouthVisitor) && ArrivalRoutes.OnMouthEdge(Exits[mouthVisitor.thingIDNumber].Cell)
            && Exits[mouthVisitor.thingIDNumber].Dir == Rot4.North, Describe(mouthVisitor));
        c.Check("no-build photographs taken in media runs", !Media || Shots.Count == 5, new { Shots });
    }
}

/// <summary>Change Map Edge Limit: its widths apply per floor, its whole-stack lines are not drawn, and its rect test is
/// overridden per floor.</summary>
public sealed class FloorEdgesNoBuildCmelScenario : FloorEdgesPr2Case
{
    private int priorBuild = -1;
    private int priorZone = -1;
    private Harmony countHarmony;
    private static int cmelDraws;

    public override string Id => "aasb.floor-edges.no-build-cmel";
    public override string Intent =>
        "Change Map Edge Limit at 4 and 2: every floor's strip and dashed lines use its widths, and its whole-stack box is not drawn";
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2", EdgeMods.Cmel };

    private static void CountCmel() => cmelDraws++;

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            priorBuild = EdgeMods.GetCmel("noBuildEdge");
            priorZone = EdgeMods.GetCmel("noZoneEdge");
            EdgeMods.SetCmel("noBuildEdge", 4);
            EdgeMods.SetCmel("noZoneEdge", 2);
            ABFloorEdges.ApplyMode(ABEdgeMode.AllFloors);
            ArrivalRoutes.Build(c);
            StripChecks(c, 4, 2, "Change Map Edge Limit");
            countHarmony = new Harmony("aasb.test.floor-edges.cmel-count");
            foreach (var name in new[] { "DrawNoBuildEdgeLines_Prefix", "DrawNoZoneEdgeLines_Prefix" })
                countHarmony.Patch(AccessTools.Method(AccessTools.TypeByName("ChangeMapEdge.ChangeMapEdgeHarmony"), name),
                    prefix: new HarmonyMethod(typeof(FloorEdgesNoBuildCmelScenario), nameof(CountCmel)));
            cmelDraws = 0;
            GenDraw.DrawNoBuildEdgeLines();
            GenDraw.DrawNoZoneEdgeLines();
            c.Check("on a banded map Change Map Edge Limit's own line prefixes do not run (our per-floor lines go first)",
                cmelDraws == 0, new { cmelDraws });
        });
        StripMedia("cmel", 4);
    }

    protected override void Verify(Context c)
    {
        c.Check("CMEL photographs taken in media runs", !Media || Shots.Count == 5, new { Shots });
    }

    public override void Teardown(Context c)
    {
        try
        {
            if (priorBuild >= 0)
                EdgeMods.SetCmel("noBuildEdge", priorBuild);
            if (priorZone >= 0)
                EdgeMods.SetCmel("noZoneEdge", priorZone);
        }
        catch
        {
        }
        countHarmony?.UnpatchAll(countHarmony.Id);
        base.Teardown(c);
    }
}

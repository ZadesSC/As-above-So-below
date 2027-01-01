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

// Issues #28 and #31: what a vertical link does to the landing on the other floor. Standalone rwtf adapter (needs
// Harmony and this mod, plus Odyssey for landing.matrix and landing.roofs); build it with `rwtf build --adapter Tests/LinkLanding.cs` and run with `--rendered`,
// because the cases save screenshots for review. Host config: fixtureContract mirrors LandingFixture.Contract,
// fixtureMode "scenario", progression "native-frames-v1".
//
//   landing.roofs         Rooftop generation and live sync on terrestrial and simulated vacuum terrain.
//   landing.matrix        Placement refusals with the red ghost, the far end spawned onto clear ground, rock, ore,
//                         a ruin, a player wall/bench/blueprint, a steam geyser (far and near), the construction gate,
//                         Retry connection, ordinary teardown, the three-floor ladder (#31) and orphan adoption.
//   landing.construction  A colonist finishes three supplied frames: a first ladder into an unexplored basement
//                         (rock and ore carved, chunks and ore dropped), and two whose landing hides a casket holding
//                         a pawn or a steam geyser in fog (refused, materials kept, landing revealed, no retry loop).
//   landing.new-game-smoke  A power column and a ladder chain basement-surface-sky built on a new game: after the
//                         runner's save/reload, things, links and roofs are unchanged, the chain still reaches the
//                         sky and no error was logged.
//
// Map: 192 x 192, three bands of 62 rows in 64-row slots. Band 0 (z 0..61) is the generated basement, band 1
// (z 64..125) the surface, band 2 (z 128..189) the sky. Each case works on its own column of plots.
public class LandingFixture : FixtureProvider
{
    public override FixtureContract Contract => new FixtureContract
    {
        Id = "aasb-link-landing",
        Version = "1",
        Intent = "3-floor AASB map (basement, surface, sky) for link landings",
        HorizonTicks = 16000,
        Capabilities = new[] { "generated-map", "environment", "save-reload" },
        Interventions = new[]
        {
            "configured-three-bands", "normal-aasb-band-generation-after-layout", "storyteller-disabled",
            "random-diseases-disabled", "random-mental-states-disabled", "fixed-weather-temperature",
            "ambient-wildlife-disabled", "setup-pawn-world-retirement", "unused-generated-map-retirement",
            "controlled-test-plots", "camera-moves-for-screenshots",
        },
        Invariants = new Dictionary<string, double> { { "mapWidth", 192 }, { "bands", 3 }, { "outdoorC", 21 } },
    };

    public override void Setup(Context c)
    {
        var modType = AccessTools.TypeByName("AsAboveSoBelow.ABMod");
        var settings = AccessTools.Property(modType, "Settings")?.GetValue(null)
            ?? AccessTools.Field(modType, "Settings").GetValue(null);
        var aboveField = AccessTools.Field(settings.GetType(), "upperLevels");
        var belowField = AccessTools.Field(settings.GetType(), "lowerLevels");
        var savedAbove = aboveField.GetValue(settings);
        var savedBelow = belowField.GetValue(settings);
        aboveField.SetValue(settings, 0);
        belowField.SetValue(settings, 0);
        try
        {
            new MapRecipe { Size = 192, Seed = 28031, Biome = "Desert", Weather = "Clear", Temperature = 21 }.Generate(c);
        }
        finally
        {
            aboveField.SetValue(settings, savedAbove);
            belowField.SetValue(settings, savedBelow);
        }

        foreach (var extra in Find.Maps.Where(m => m != c.Map).ToList())
        {
            foreach (var pawn in extra.mapPawns.AllPawnsSpawned.ToList())
            {
                Retire(pawn);
            }

            Current.Game.DeinitAndRemoveMap(extra, false);
        }

        c.ConfigureEnvironment(new EnvironmentPolicy
        {
            Weather = "Clear", OutdoorC = 21, Storyteller = false, RandomDiseases = false,
            RandomMentalStates = false, SuppressWildlife = true,
        });
        foreach (var pawn in c.Map.mapPawns.AllPawnsSpawned.ToList())
        {
            Retire(pawn);
        }

        var bands = ABBands.CompOf(c.Map);
        AccessTools.Method(typeof(ABBandMap), "Setup").Invoke(bands, new object[] { 3, 62, 1 });
        Carve(c, bands);
        AccessTools.Method(typeof(ABBandMap), "FinalizeInit").Invoke(bands, null);
        c.Map.roofCollapseBuffer.Clear();
        c.Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
    }

    protected virtual void Carve(Context c, ABBandMap bands)
    {
        AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABBandedGeneration"), "Carve").Invoke(null,
            new object[] { c.Map, bands });
    }

    public override void Validate(Context c, string stage)
    {
        var bands = ABBands.CompOf(c.Map);
        var pass = c.Map.Size.x == 192 && bands != null && bands.bandCount == 3 && bands.surfaceBand == 1;
        c.Check("fixture " + stage, pass);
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

public sealed class RoofProjection : LandingCase
{
    public override string Id => "landing.roofs";
    public override string Intent => "Sky generation and roof changes agree independently of link placement";
    public override string EvidenceLevel => "direct-api";
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2", "ludeon.rimworld.odyssey" };
    public override FixtureProvider Fixture => new RoofFixture();

    private sealed class RoofFixture : LandingFixture
    {
        protected override void Carve(Context c, ABBandMap bands)
        {
            var map = c.Map;
            var grid = map.terrainGrid;
            var roof = map.roofGrid;
            // A built roof raises a rooftop whatever stands under it (D37, D38).
            var cases = new (TerrainDef ground, TerrainDef foundation, bool projects)[]
            {
                (TerrainDefOf.Soil, null, true),
                (TerrainDefOf.Vacstone_Rough, null, true),
                (TerrainDefOf.Vacstone_RoughHewn, null, true),
                (TerrainDefOf.Vacstone_Rough.smoothedTerrain, null, true),
                (TerrainDefOf.OrbitalPlatform, null, true),
                (TerrainDefOf.MechanoidPlatform, null, true),
                (TerrainDefOf.Space, null, true),
                (TerrainDefOf.Space, c.Def<TerrainDef>("Bridge"), true),
                (TerrainDefOf.Space, c.Def<TerrainDef>("HeavyBridge"), true),
                (TerrainDefOf.Space, TerrainDefOf.Substructure, true),
            };
            var cells = bands.RectOfBand(bands.surfaceBand).ContractedBy(8).Cells
                .Where(x => !x.Roofed(map) && !x.GetThingList(map).Any() && grid.FoundationAt(x) == null
                    && x.GetTerrain(map).natural && x.Standable(map)).Take(cases.Length).ToArray();
            var biome = map.Biome;
            var priorVacuum = biome.inVacuum;
            try
            {
                biome.inVacuum = true;
                for (int i = 0; i < cases.Length; i++)
                {
                    var cell = cells[i];
                    var (ground, foundation, _) = cases[i];
                    grid.SetTerrain(cell, ground);
                    if (foundation != null)
                        grid.SetFoundation(cell, foundation);
                    roof.SetRoof(cell, RoofDefOf.RoofConstructed);
                    // Generation must overwrite a third terrain, even if SetRoof already synced the column.
                    grid.SetTerrain(bands.Translate(cell, bands.surfaceBand + 1), TerrainDefOf.Soil);
                }
                base.Carve(c, bands);
                for (int i = 0; i < cases.Length; i++)
                {
                    var cell = cells[i];
                    var above = bands.Translate(cell, bands.surfaceBand + 1);
                    var (ground, foundation, projects) = cases[i];
                    var label = (foundation ?? ground).defName;
                    var expected = projects ? ABDefOf.AB_RoofSurface : ABDefOf.AB_OpenAir;
                    // Live sync in vacuum gives a floor above Space where nothing holds it up.
                    var synced = projects ? ABDefOf.AB_RoofSurface : TerrainDefOf.Space;
                    c.Check("generated roof " + label, grid.BaseTerrainAt(cell) == ground
                        && grid.FoundationAt(cell) == foundation && cell.Roofed(map) && above.GetTerrain(map) == expected);
                    roof.SetRoof(cell, null);
                    c.Check("removed roof " + label, above.GetTerrain(map) == TerrainDefOf.Space);
                    roof.SetRoof(cell, RoofDefOf.RoofConstructed);
                    c.Check("synced roof " + label, above.GetTerrain(map) == synced);
                    roof.SetRoof(cell, null);
                }
            }
            finally
            {
                biome.inVacuum = priorVacuum;
            }
        }
    }

    protected override void Arrange(Context c)
    {
        var below = At(96, Surface);
        var above = At(96, Sky);
        SurfacePlot(96, 96);
        ClearCell(above);
        Map.terrainGrid.SetTerrain(below, TerrainDefOf.Soil);
        Map.terrainGrid.SetTerrain(above, ABDefOf.AB_OpenAir);
        Map.roofGrid.SetRoof(below, RoofDefOf.RoofConstructed);
        c.Check("terrestrial soil projects", above.GetTerrain(Map) == ABDefOf.AB_RoofSurface);
        Map.roofGrid.SetRoof(below, null);
        c.Check("terrestrial roof removed", above.GetTerrain(Map) == ABDefOf.AB_OpenAir);
    }
}

/// <summary>Shared frame loop and plot helpers. Steps return true when done; a step may request a screenshot,
/// which is captured after a short settle and then waited on until the file exists.</summary>
public abstract class LandingCase : Rwtf.Scenario
{
    protected const int Basement = 0;
    protected const int Surface = 64;
    protected const int Sky = 128;
    protected const int Z = 25;

    private readonly List<(string label, Func<bool> step, int maxFrames)> _steps =
        new List<(string, Func<bool>, int)>();
    private int _step;
    private int _frames;
    private int _wait;
    private string _pendingShot;
    private string _writing;
    private string _writingName;
    private int _writeFrames;
    private bool _priorPause;
    private string _video;
    private int _videoEvery;
    private int _videoFrame;
    private int _videoCount;
    private static Vector2? s_fakeMouse;
    private Harmony _harmony;

    protected Context Ctx { get; private set; }

    protected List<string> Shots { get; } = new List<string>();

    protected List<string> MissingShots { get; } = new List<string>();

    protected List<string> TimedOut { get; } = new List<string>();

    public override string EvidenceLevel => "assigned-job";

    public override string ProgressionMode => "native-frames-v1";

    public override string[] SupportedGameVersions => new[] { "1.7" };

    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };

    public override FixtureProvider Fixture => new LandingFixture();

    protected Map Map => Ctx.Map;

    public override void Setup(Context c)
    {
        Ctx = c;
        _priorPause = Prefs.PauseOnLoad;
        Prefs.PauseOnLoad = false;
        _harmony = new Harmony("aasb.test.link-landing." + Id);
        _harmony.Patch(AccessTools.PropertyGetter(typeof(UI), nameof(UI.MousePositionOnUI)),
            prefix: new HarmonyMethod(typeof(LandingCase), nameof(MousePrefix)));
        // The game draws placement text beside the real GUI mouse, which a test cannot move; draw the place workers'
        // cursor text beside the faked cursor instead, through the same PlaceWorker method.
        _harmony.Patch(AccessTools.Method(typeof(DesignatorManager), nameof(DesignatorManager.DesignationManagerOnGUI)),
            postfix: new HarmonyMethod(typeof(LandingCase), nameof(AttachmentsPostfix)));
        // Keep the case's own camera for the runner's capture after reload (it otherwise jumps to the map centre).
        _harmony.Patch(AccessTools.Method(typeof(CameraDriver), nameof(CameraDriver.JumpToCurrentMapLoc),
            new[] { typeof(IntVec3) }), prefix: new HarmonyMethod(typeof(LandingCase), nameof(JumpPrefix)));
        Find.TickManager.gameStartAbsTick +=
            ((12 - GenLocalDate.HourOfDay(c.Map) + 24) % 24) * GenDate.TicksPerHour;
        Arrange(c);
    }

    protected abstract void Arrange(Context c);

    private static bool MousePrefix(ref Vector2 __result)
    {
        if (s_fakeMouse == null)
        {
            return true;
        }

        __result = s_fakeMouse.Value;
        return false;
    }

    protected static bool KeepCamera;

    // The matrix loads Odyssey. Simulate vacuum only during synchronous checks on this terrestrial map.
    protected bool Vacuum
    {
        get => _vacuum;
        set
        {
            if (value == _vacuum)
            {
                return;
            }

            var biome = Map.Biome;
            if (value)
            {
                _priorBiomeVacuum = biome.inVacuum;
                biome.inVacuum = true;
            }
            else
            {
                biome.inVacuum = _priorBiomeVacuum;
            }

            _vacuum = value;
        }
    }

    private bool _vacuum;
    private bool _priorBiomeVacuum;

    private static bool JumpPrefix() => !KeepCamera;

    private static void AttachmentsPostfix()
    {
        if (s_fakeMouse == null || !(Find.DesignatorManager.SelectedDesignator is Designator_Place place)
            || !(place.PlacingDef is ThingDef def) || def.PlaceWorkers == null)
        {
            return;
        }

        var rot = (Rot4)AccessTools.Field(typeof(Designator_Place), "placingRot").GetValue(place);
        var at = new Vector2(s_fakeMouse.Value.x, UI.screenHeight - s_fakeMouse.Value.y)
            + Designator_Place.PlaceMouseAttachmentDrawOffset;
        var y = at.y;
        foreach (var worker in def.PlaceWorkers)
        {
            worker.DrawPlaceMouseAttachments(at.x, ref y, def, UI.MouseCell(), rot);
        }
    }

    /// <summary>Point the game's mouse at a cell on the current view (screen space is recomputed after camera
    /// moves, so call this after View has settled).</summary>
    protected static void Point(IntVec3 cell)
    {
        s_fakeMouse = null;
        var screen = Find.Camera.WorldToScreenPoint(cell.ToVector3Shifted());
        s_fakeMouse = new Vector2(screen.x, screen.y) / Prefs.UIScale;
    }

    protected static void ReleaseMouse() => s_fakeMouse = null;

    protected void Do(Action action) => _steps.Add(("do", () => { action(); return true; }, 1));

    /// <summary>Wait (game running) until <paramref name="done"/>; a timeout is recorded and fails the case.</summary>
    protected void Until(string label, Func<bool> done, int maxFrames) => _steps.Add((label, done, maxFrames));

    /// <summary>Let the game run for a number of frames (for the video).</summary>
    protected void Hold(int frames)
    {
        var n = 0;
        Until("hold", () => ++n >= frames, frames + 5);
    }

    protected void View(IntVec3 at, float size = 10f, bool clearMessages = true)
    {
        if (clearMessages)
        {
            Messages.Clear();
        }

        Find.Selector.ClearSelection();

        ABBandView.SetBand(Map, ABBands.BandOf(Map, at), false);
        Find.CameraDriver.SetRootPosAndSize(new Vector3(at.x + .5f, 0f, at.z + .5f), size);
        _wait = 20;
    }

    protected void Shot(string name)
    {
        _pendingShot = name;
        _wait = 15;
    }

    protected void StartVideo(string name, int every)
    {
        _video = name;
        _videoEvery = every;
        _videoFrame = 0;
        Directory.CreateDirectory(Path.Combine(Ctx.Output, "video-" + name));
    }

    protected void StopVideo()
    {
        Ctx.Event("video", new { name = _video, frames = _videoCount });
        _video = null;
    }

    protected string ShotPath(string name) => Path.Combine(Ctx.Output, name + ".png");

    public override bool AdvanceNative(Context c)
    {
        if (_video != null && ++_videoFrame % _videoEvery == 0)
        {
            ScreenCapture.CaptureScreenshot(Path.Combine(c.Output, "video-" + _video, $"f{_videoCount++:D5}.png"));
        }

        if (_writing != null)
        {
            if (File.Exists(_writing))
            {
                Shots.Add(_writingName);
                _writing = null;
                _wait = 5;
            }
            else if (++_writeFrames > 120)
            {
                MissingShots.Add(_writingName);
                _writing = null;
            }

            return false;
        }

        if (_pendingShot != null)
        {
            if (--_wait <= 0)
            {
                var path = ShotPath(_pendingShot);
                ScreenCapture.CaptureScreenshot(path);
                c.Event("screenshot", new { path, tick = c.Tick });
                _writingName = _pendingShot;
                _writing = path;
                _writeFrames = 0;
                _pendingShot = null;
            }

            return false;
        }

        if (_wait > 0)
        {
            _wait--;
            return false;
        }

        if (_step >= _steps.Count)
        {
            return true;
        }

        var (label, step, max) = _steps[_step];
        if (step())
        {
            _step++;
            _frames = 0;
        }
        else if (++_frames > max)
        {
            TimedOut.Add(label);
            c.Event("timeout", new { label, frames = _frames });
            _step++;
            _frames = 0;
        }

        return false;
    }

    public override void Assert(Context c)
    {
        c.Check("all steps ran", _step >= _steps.Count, new { step = _step, of = _steps.Count });
        c.Check("no step timed out", TimedOut.Count == 0, new { TimedOut });
        c.Check("every screenshot was written", MissingShots.Count == 0, new { missing = MissingShots });
        Verify(c);
    }

    protected virtual void Verify(Context c)
    {
    }

    protected static void Select(Thing t)
    {
        Find.Selector.ClearSelection();
        if (t != null && t.Spawned)
        {
            Find.Selector.Select(t, false, false);
        }
    }

    public override void Teardown(Context c)
    {
        KeepCamera = false;
        Vacuum = false;
        s_fakeMouse = null;
        Find.DesignatorManager.Deselect();
        _harmony?.UnpatchAll(_harmony.Id);
        Prefs.PauseOnLoad = _priorPause;
    }

    // ---- plots ----

    protected static IntVec3 At(int x, int floorOffset, int z = Z) => new IntVec3(x, 0, z + floorOffset);

    protected void ClearCell(IntVec3 cell)
    {
        foreach (var t in cell.GetThingList(Map).ToList())
        {
            if (t is Pawn p)
            {
                LandingFixture.Retire(p);
            }
            else if (t.def.destroyable)
            {
                t.Destroy();
            }
            else
            {
                t.DeSpawn();
            }
        }
    }

    // ±5 rows: every cell of a dug-out basement room stays within 6.9 cells of the rock around it, so the
    // overhead mountain does not collapse.
    protected IEnumerable<IntVec3> Plot(int x0, int x1, int floorOffset, int z0 = Z - 5, int z1 = Z + 5) =>
        CellRect.FromLimits(x0, z0 + floorOffset, x1, z1 + floorOffset).Cells;

    /// <summary>Open surface ground: gravel, no roof, explored.</summary>
    protected void SurfacePlot(int x0, int x1)
    {
        foreach (var cell in Plot(x0, x1, Surface))
        {
            ClearCell(cell);
            Map.terrainGrid.SetTerrain(cell, Ctx.Def<TerrainDef>("Gravel"));
            Map.roofGrid.SetRoof(cell, null);
            Map.fogGrid.Unfog(cell);
        }
    }

    /// <summary>A dug-out basement room: gravel under a thick rock roof, explored, with granite pillars every 4
    /// cells along its north and south rows so the roof stands even where the generated basement is open cavern.
    /// </summary>
    protected void BasementRoom(int x0, int x1)
    {
        foreach (var cell in Plot(x0, x1, Basement))
        {
            ClearCell(cell);
            Map.terrainGrid.SetTerrain(cell, Ctx.Def<TerrainDef>("Gravel"));
            Map.roofGrid.SetRoof(cell, RoofDefOf.RoofRockThick);
            Map.fogGrid.Unfog(cell);
        }

        for (var x = x0; x <= x1 + 3; x += 4)
        {
            var px = Math.Min(x, x1);
            GenSpawn.Spawn(Ctx.Def<ThingDef>("Granite"), At(px, Basement, Z - 5), Map);
            GenSpawn.Spawn(Ctx.Def<ThingDef>("Granite"), At(px, Basement, Z + 5), Map);
        }

        Map.roofCollapseBuffer.Clear();
    }

    /// <summary>Solid unexplored basement rock.</summary>
    protected void BasementRock(int x0, int x1, string rock = "Granite")
    {
        foreach (var cell in Plot(x0, x1, Basement))
        {
            ClearCell(cell);
            Map.terrainGrid.SetTerrain(cell, Ctx.Def<TerrainDef>("Gravel"));
            Map.roofGrid.SetRoof(cell, RoofDefOf.RoofRockThick);
            GenSpawn.Spawn(Ctx.Def<ThingDef>(rock), cell, Map);
        }

        Map.fogGrid.Refog(CellRect.FromLimits(x0, Z - 5, x1, Z + 5));
    }

    /// <summary>A walkable sky floor (rows Z-3..Z+3): a constructed roof on the surface below makes rooftop above
    /// it, held up by steel columns on rows Z-3 and Z+3.</summary>
    protected void SkyPlot(int x0, int x1)
    {
        for (var x = x0; x <= x1; x += 5)
        {
            Build("Column", At(x, Surface, Z - 3), "Steel", Faction.OfPlayer);
            Build("Column", At(x, Surface, Z + 3), "Steel", Faction.OfPlayer);
        }

        foreach (var cell in Plot(x0, x1, Surface, Z - 3, Z + 3))
        {
            Map.roofGrid.SetRoof(cell, RoofDefOf.RoofConstructed);
        }

        foreach (var cell in Plot(x0, x1, Sky, Z - 3, Z + 3))
        {
            foreach (var t in cell.GetThingList(Map).ToList())
            {
                if (!(t is Pawn) && t.def.destroyable)
                {
                    t.Destroy();
                }
            }

            Map.fogGrid.Unfog(cell);
        }
    }

    protected Building_ABStairs2 Link(string defName, IntVec3 at, Rot4? rot = null)
    {
        var def = Ctx.Def<ThingDef>(defName);
        var thing = ThingMaker.MakeThing(def, GenStuff.DefaultStuffFor(def));
        thing.SetFactionDirect(Faction.OfPlayer);
        return (Building_ABStairs2)GenSpawn.Spawn(thing, at, Map, rot ?? Rot4.North);
    }

    /// <summary>A link end spawned on its own, as an orphan would be (no far end established).</summary>
    protected Building_ABStairs2 LoneEnd(string defName, IntVec3 at, Rot4? rot = null)
    {
        // Spawned as the mod spawns a far end: the mod skips establishing for that one instance.
        var def = Ctx.Def<ThingDef>(defName);
        var thing = ThingMaker.MakeThing(def, GenStuff.DefaultStuffFor(def));
        thing.SetFactionDirect(Faction.OfPlayer);
        var field = AccessTools.Field(typeof(Building_ABStairs2), "counterpartInSpawn");
        var outer = field.GetValue(null);
        field.SetValue(null, thing);
        try
        {
            return (Building_ABStairs2)GenSpawn.Spawn(thing, at, Map, rot ?? Rot4.North);
        }
        finally
        {
            field.SetValue(null, outer);
        }
    }

    protected Thing Build(string defName, IntVec3 at, string stuff = null, Faction faction = null, Rot4? rot = null)
    {
        var def = Ctx.Def<ThingDef>(defName);
        var thing = ThingMaker.MakeThing(def, stuff == null ? (def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null)
            : Ctx.Def<ThingDef>(stuff));
        if (faction != null)
        {
            thing.SetFactionDirect(faction);
        }

        return GenSpawn.Spawn(thing, at, Map, rot ?? Rot4.North);
    }

    /// <summary>A steel vein tagged as a quest target.</summary>
    protected Thing QuestVein(IntVec3 at)
    {
        var vein = GenSpawn.Spawn(Ctx.Def<ThingDef>("MineableSteel"), at, Map);
        vein.questTags = new List<string> { "aasb.test.quest" };
        return vein;
    }

    protected Thing PlayerWall(IntVec3 at) => Build("Wall", at, "BlocksGranite", Faction.OfPlayer);

    protected AcceptanceReport CanPlace(string defName, IntVec3 at, Rot4 rot)
    {
        // Tests change the map and re-check within one frame; the mod caches placement checks per frame.
        ABLinkLanding.InvalidatePlacementCache();
        var def = Ctx.Def<ThingDef>(defName);
        return GenConstruct.CanPlaceBlueprintAt(def, at, rot, Map, false, null, null, GenStuff.DefaultStuffFor(def));
    }

    protected static bool Linked(Building_ABStairs2 link) => link != null && link.Spawned && link.AnyLiveCounterpart;

    protected static Building_ABStairs2 Far(Building_ABStairs2 link) =>
        link?.Counterparts.FirstOrDefault(x => x != null && x.Spawned);

    protected Building_ABStairs2 LinkAt(IntVec3 cell) => cell.GetThingList(Map).OfType<Building_ABStairs2>().FirstOrDefault();

    protected int CountOf(string defName, IEnumerable<IntVec3> cells) =>
        cells.Sum(cell => cell.GetThingList(Map).Where(t => t.def.defName == defName).Sum(t => t.stackCount));

    protected bool CanReach(IntVec3 from, IntVec3 to) => Map.reachability.CanReach(from, to, PathEndMode.OnCell,
        TraverseParms.For(TraverseMode.PassDoors, Danger.Deadly));

    protected static string Things(Map map, IntVec3 cell) =>
        string.Join(",", cell.GetThingList(map).Select(t => t.def.defName));

    /// <summary>Show the build ghost for <paramref name="defName"/> at <paramref name="at"/>, and the message a
    /// click there would give, as vanilla's designator does on a rejected click.</summary>
    protected void Ghost(string defName, IntVec3 at, Rot4 rot)
    {
        var def = Ctx.Def<ThingDef>(defName);
        var designator = new Designator_Build(def);
        if (def.MadeFromStuff)
        {
            designator.SetStuffDef(GenStuff.DefaultStuffFor(def));
        }

        Select(null);
        Find.DesignatorManager.Select(designator);
        AccessTools.Field(typeof(Designator_Place), "placingRot").SetValue(designator, rot);
        Point(at);
        Messages.Clear();
        var report = designator.CanDesignateCell(at);
        if (!report.Accepted && !report.Reason.NullOrEmpty())
        {
            Messages.Message(report.Reason, MessageTypeDefOf.RejectInput, false);
        }
    }

    protected void EndGhost()
    {
        Find.DesignatorManager.Deselect();
        ReleaseMouse();
    }

    protected void Speed(TimeSpeed speed) => Find.TickManager.CurTimeSpeed = speed;

    protected static Pawn SpawnBuilder(Context c, IntVec3 at)
    {
        // Generated here rather than as a named rwtf subject, so candidates unable to build can be discarded.
        Pawn pawn = null;
        for (var i = 0; i < 20 && pawn == null; i++)
        {
            var candidate = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist,
                Faction.OfPlayer, forceGenerateNewPawn: true, canGeneratePawnRelations: false));
            if (!candidate.WorkTypeIsDisabled(WorkTypeDefOf.Construction))
            {
                pawn = candidate;
            }
            else
            {
                Find.WorldPawns.PassToWorld(candidate, PawnDiscardDecideMode.Discard);
            }
        }

        if (pawn == null)
        {
            throw new Unsupported("no colonist able to construct");
        }

        GenSpawn.Spawn(pawn, at, c.Map);
        c.Event("builder", new { pawn = pawn.LabelShort });

        pawn.workSettings.EnableAndInitialize();
        foreach (var w in DefDatabase<WorkTypeDef>.AllDefs)
        {
            if (!pawn.WorkTypeIsDisabled(w))
            {
                pawn.workSettings.SetPriority(w, w == WorkTypeDefOf.Construction ? 1 : 0);
            }
        }

        pawn.skills.GetSkill(SkillDefOf.Construction).Level = 12;
        return pawn;
    }


    /// <summary>A player frame of <paramref name="defName"/> with every material delivered and most of its work
    /// done, as a colonist would leave it just before finishing.</summary>
    protected Frame SuppliedFrame(IntVec3 at, string defName = "AB2_LadderDown", Rot4? rot = null)
    {
        var def = Ctx.Def<ThingDef>(defName);
        var frame = (Frame)ThingMaker.MakeThing(def.frameDef, GenStuff.DefaultStuffFor(def));
        frame.SetFactionDirect(Faction.OfPlayer);
        GenSpawn.Spawn(frame, at, Map, rot ?? Rot4.North);
        foreach (var cost in frame.TotalMaterialCost())
        {
            var t = ThingMaker.MakeThing(cost.thingDef);
            t.stackCount = cost.count;
            frame.resourceContainer.TryAdd(t);
        }

        frame.workDone = frame.WorkToBuild * 0.8f;
        return frame;
    }

}

public sealed class LandingMatrix : LandingCase
{
    public override string Id => "landing.matrix";

    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2", "ludeon.rimworld.odyssey" };

    public override string Intent =>
        "Issues #28/#31: link landings never destroy buildings; refusals at placement; one ladder per landing";

    private Pawn _walker;
    private Building_ABStairs2 _clear;
    private bool _crossedDown;

    protected override void Arrange(Context c)
    {
        var map = c.Map;

        // A x 8..16: ladder down onto a clear basement room; a colonist walks down and back.
        SurfacePlot(8, 16);
        BasementRoom(8, 16);
        _clear = Link("AB2_LadderDown", At(12, Surface));
        c.Check("clear: ladder linked to the room below", Linked(_clear) && Far(_clear).Position == At(12, Basement),
            new { far = Far(_clear)?.Position.ToString() });

        // B x 20..32: a ladder and 1x2 stairs (facing east) into solid unexplored rock.
        SurfacePlot(20, 32);
        BasementRock(20, 32);
        // Footprint-only (#37) digs just three granite cells here; at granite's own drop chance zero chunks is a
        // coin flip, so the drop chance is forced to 1 for this dig and every dug cell must yield exactly one chunk.
        var graniteRock = c.Def<ThingDef>("Granite").building;
        float graniteChance = graniteRock.mineableDropChance;
        graniteRock.mineableDropChance = 1f;
        // Counted by identity, not by area: vanilla's Near placement may put a yield up to 12.9 cells away.
        var chunkDef = c.Def<ThingDef>("ChunkGranite");
        var chunksBefore = map.listerThings.ThingsOfDef(chunkDef).Select(t => t.thingIDNumber).ToHashSet();
        int notPlaced0 = ABLinkLanding.YieldNotPlaced;
        Building_ABStairs2 ladderB, stairsB;
        Rand.PushState(2803);
        try
        {
            ladderB = Link("AB2_LadderDown", At(23, Surface));
            stairsB = Link("AB2_StairsDown", At(29, Surface), Rot4.East);
        }
        finally
        {
            Rand.PopState();
            graniteRock.mineableDropChance = graniteChance;
        }
        // #37: a far end carves only its own footprint; the rock around it stays for the player to dig.
        var ladderApron = Far(ladderB)?.OccupiedRect() ?? CellRect.SingleCell(At(23, Basement));
        var stairsFar = Far(stairsB);
        var stairsApron = stairsFar == null ? CellRect.Empty : stairsFar.OccupiedRect();
        c.Check("rock: ladder and east-facing stairs linked", Linked(ladderB) && Linked(stairsB),
            new { stairsFar = stairsFar?.OccupiedRect().ToString(), near = stairsB.OccupiedRect().ToString() });
        c.Check("rock: the far stairs footprint matches the near one, rotated east",
            stairsFar != null && stairsFar.Rotation == Rot4.East && stairsFar.OccupiedRect().Width == 2
            && stairsFar.OccupiedRect().minX == stairsB.OccupiedRect().minX);
        c.Check("rock: both landings are dug out, footprint only", ladderApron.Cells.Concat(stairsApron.Cells)
            .All(cell => cell.GetEdifice(map) == null || cell.GetEdifice(map) is Building_ABStairs2));
        c.Check("rock: the rock around the far ladder is left standing (no apron)",
            ladderApron.ExpandedBy(1).Cells.Where(x => !ladderApron.Contains(x)).All(x => x.GetEdifice(map) is Mineable));
        var newChunks = map.listerThings.ThingsOfDef(chunkDef).Where(t => !chunksBefore.Contains(t.thingIDNumber)).ToList();
        int chunks = newChunks.Count;
        int dug = (Far(ladderB)?.OccupiedRect().Area ?? 0) + (stairsFar?.OccupiedRect().Area ?? 0);
        c.Check("rock: carving drops one granite chunk per dug cell as mining would (drop chance forced to 1), all placed",
            dug > 0 && chunks == dug && ABLinkLanding.YieldNotPlaced == notPlaced0,
            new { chunks, dug, notPlaced = ABLinkLanding.YieldNotPlaced - notPlaced0 });
        var linkTiles = new[] { ladderB, Far(ladderB), stairsB, stairsFar }.Where(x => x != null).SelectMany(x => x.OccupiedRect().Cells).ToHashSet();
        c.Check("rock: every chunk is on one of the two link levels and off the link tiles",
            newChunks.All(t => !linkTiles.Contains(t.Position) && (ABBands.BandOf(map, t.Position) == ABBands.BandOf(map, At(23, Basement))
                || ABBands.BandOf(map, t.Position) == ABBands.BandOf(map, At(23, Surface)))),
            new { chunks = newChunks.Select(t => t.Position.ToString()).ToList() });
        c.Check("rock: no chunk lands on a link footprint",
            !Far(ladderB).OccupiedRect().Cells.Concat(stairsFar?.OccupiedRect().Cells ?? Enumerable.Empty<IntVec3>())
                .Any(cell => cell.GetThingList(map).Any(t => t.def.defName == "ChunkGranite")));
        c.Event("rock", new { chunks });

        // C x 36..44: a ladder into a steel vein.
        SurfacePlot(36, 44);
        BasementRock(36, 44, "MineableSteel");
        var steelBefore = map.listerThings.ThingsOfDef(ThingDefOf.Steel).Select(t => t.thingIDNumber).ToHashSet();
        int steelQty0 = map.listerThings.ThingsOfDef(ThingDefOf.Steel).Sum(t => t.stackCount);
        int oreNotPlaced0 = ABLinkLanding.YieldNotPlaced;
        var ladderC = Link("AB2_LadderDown", At(40, Surface));
        // #37: only the 1x1 footprint is carved; its steel is placed as vanilla mining places it.
        var newSteel = map.listerThings.ThingsOfDef(ThingDefOf.Steel).Where(t => !steelBefore.Contains(t.thingIDNumber)).ToList();
        // Quantity delta (review): a yield merged into an existing stack adds no new thing, but it adds steel.
        var steel = map.listerThings.ThingsOfDef(ThingDefOf.Steel).Sum(t => t.stackCount) - steelQty0;
        var perRock = c.Def<ThingDef>("MineableSteel").building.EffectiveMineableYield;
        c.Check("ore: linked into the vein", Linked(ladderC));
        c.Check("ore: carving the 1x1 landing yields full-yield steel for its vein cell",
            steel >= perRock * c.Def<ThingDef>("MineableSteel").building.mineableDropChance * 0.99f && steel > 0
            && ABLinkLanding.YieldNotPlaced == oreNotPlaced0, new { steel, perRock, notPlaced = ABLinkLanding.YieldNotPlaced - oreNotPlaced0 });
        c.Check("ore: the vein around the landing is left standing (no apron)",
            CellRect.CenteredOn(At(40, Basement), 1).Cells.Where(x => x != At(40, Basement)).All(x => x.GetEdifice(map) is Mineable));
        c.Check("ore: dropped steel is not forbidden, on a link level and off the link tiles", newSteel.All(t => !t.IsForbidden(Faction.OfPlayer)
            && !ladderC.OccupiedRect().Contains(t.Position) && !Far(ladderC).OccupiedRect().Contains(t.Position)
            && (ABBands.BandOf(map, t.Position) == ABBands.BandOf(map, At(40, Basement)) || ABBands.BandOf(map, t.Position) == ABBands.BandOf(map, At(40, Surface)))),
            new { steel = newSteel.Select(t => t.Position + " x" + t.stackCount).ToList() });

        // D x 48..56: an unowned granite ruin wall where the ladder lands.
        SurfacePlot(48, 56);
        BasementRoom(48, 56);
        var ruin = Build("Wall", At(52, Basement), "BlocksGranite");
        c.Check("ruin: the wall is unowned", ruin.Faction == null);

        // E x 58..72: 1x2 stairs with a player wall on one edge cell of the far footprint (centre clear); 3x3 grand
        // stairs with a player wall on one far corner; a granite boulder in each apron that must not be carved.
        SurfacePlot(58, 72);
        BasementRoom(58, 72);
        var stairsRect = GenAdj.OccupiedRect(At(60, Surface), Rot4.South, new IntVec2(1, 2));
        var edgeCell = new IntVec3(60, 0, stairsRect.minZ - Surface);
        var edgeWall = PlayerWall(edgeCell);
        var edgeRock = Build("Granite", new IntVec3(61, 0, Z - 3));
        var grandWall = PlayerWall(At(68, Basement, Z + 1));
        c.Check("edge: the wall sits on one cell of the far footprint", stairsRect.Contains(At(60, Surface,
            edgeCell.z)), new { stairs = stairsRect.ToString(), wall = edgeCell.ToString() });

        // F x 74..82: a player butcher table (3x1) under the ladder.
        SurfacePlot(74, 82);
        BasementRoom(74, 82);
        var bench = Build("TableButcher", At(78, Basement), null, Faction.OfPlayer);

        // G x 86..94: a blueprint placed first, then a wall built on its landing.
        SurfacePlot(86, 94);
        BasementRoom(86, 94);

        // H x 98..106: a player wall blueprint on the landing.
        SurfacePlot(98, 106);
        BasementRoom(98, 106);
        var wallPlan = GenConstruct.PlaceBlueprintForBuild(ThingDefOf.Wall, At(102, Basement), map, Rot4.North,
            Faction.OfPlayer, c.Def<ThingDef>("BlocksGranite"));

        // I x 108..122: a steam geyser under a ladder, and one on the surface itself.
        SurfacePlot(108, 122);
        BasementRoom(108, 122);
        var geyser = Build("SteamGeyser", At(112, Basement));
        var surfaceGeyser = Build("SteamGeyser", At(119, Surface));

        // J x 126..134: ordinary ladder pairs for teardown.
        SurfacePlot(126, 134);
        BasementRoom(126, 134);

        // K x 138..150: three floors at one spot (#31). L x 154..162: orphan adoption.
        SurfacePlot(138, 150);
        BasementRoom(138, 150);
        SkyPlot(138, 150);
        SurfacePlot(154, 162);
        BasementRoom(154, 162);

        // Q x 166..184 (review of #34): a quest-tagged steel vein on a ladder's footprint (x 168), one in another
        // ladder's apron (x 173, beside an ordinary granite boulder at x 171 that is dug out), and one hidden in fog
        // under a supplied frame (x 180).
        SurfacePlot(166, 184);
        BasementRoom(166, 176);
        BasementRock(178, 184);
        var questFoot = QuestVein(At(168, Basement));
        var questApron = QuestVein(At(173, Basement));
        var apronBoulder = Build("Granite", At(171, Basement));
        ClearCell(At(180, Basement));
        var questFogged = QuestVein(At(180, Basement));
        map.fogGrid.Refog(CellRect.SingleCell(At(180, Basement)));
        // R (review of #34): another faction's wall blueprint where a ladder at x 105 lands, beside plot H.
        var other = Find.FactionManager.AllFactionsListForReading.First(f => !f.IsPlayer && f.def.humanlikeFaction);
        var foreignPlan = GenConstruct.PlaceBlueprintForBuild(ThingDefOf.Wall, At(105, Basement), map, Rot4.North,
            other, c.Def<ThingDef>("BlocksGranite"));
        // S (review of #34): 1x2 stairs facing east at (110, Z-4) on the surface; a steam geyser under its EAST cell
        // (111, Z-4), with only that footprint cell fogged.
        var nearGeyser = Build("SteamGeyser", At(111, Surface, Z - 4));
        map.fogGrid.Refog(CellRect.SingleCell(At(111, Surface, Z - 4)));
        // T (re-review of #34): a quest-tagged PLAYER wall plan where a ladder at x 99 lands, beside plot H's
        // ordinary plan at x 102 (which must still be cancelled).
        var questPlan = GenConstruct.PlaceBlueprintForBuild(ThingDefOf.Wall, At(99, Basement), map, Rot4.North,
            Faction.OfPlayer, c.Def<ThingDef>("BlocksGranite"));
        questPlan.questTags = new List<string> { "aasb.test.quest" };
        // U (re-review of #34): a ladder spot at (116, Z+3) on the surface with three visibly blocked cardinal
        // neighbours (granite) and the fourth, (116, Z+2), unexplored.
        foreach (var rock in new[] { At(115, Surface, Z + 3), At(117, Surface, Z + 3), At(116, Surface, Z + 4) })
        {
            Build("Granite", rock);
        }

        // X (sixth review of #34): owned natural rock in plot J's basement. Player-owned granite on the footprint of
        // a ladder at (128, Z+3); granite owned by another faction in the apron of a ladder at (132, Z+3), with an
        // ordinary boulder on the other side of that apron.
        var ownedFoot = Build("Granite", At(128, Basement, Z + 3), null, Faction.OfPlayer);
        var ownedApron = Build("Granite", At(133, Basement, Z + 3), null, other);
        var plainApron = Build("Granite", At(131, Basement, Z + 3));
        c.Check("owned rock: the fixture's rocks are owned as intended", ownedFoot.Faction == Faction.OfPlayer
            && ownedApron.Faction == other && plainApron.Faction == null);
        // Y (seventh review of #34): another faction's lone ladder-up end, exactly where a player ladder down at
        // x 154 would land (same def, position and rotation).
        var foreignOrphan = LoneEnd("AB2_LadderUp", At(154, Basement));
        foreignOrphan.SetFaction(other);
        // Z (eighth review of #34): a factionless lone ladder-up end where a player ladder at x 162 would land, and
        // another factionless one at x 161 for a factionless ladder down to adopt.
        var factionlessOrphan = LoneEnd("AB2_LadderUp", At(162, Basement));
        factionlessOrphan.SetFaction(null);
        var factionlessPair = LoneEnd("AB2_LadderUp", At(161, Basement));
        factionlessPair.SetFaction(null);
        var hiddenNeighbour = At(116, Surface, Z + 2);
        map.fogGrid.Refog(CellRect.SingleCell(hiddenNeighbour));
        // V (third review of #34): a quest-tagged lone ladder end that would otherwise be adopted (x 156), and a
        // quest-tagged player conduit plan (x 175), each where a ladder lands.
        var taggedOrphan = LoneEnd("AB2_LadderUp", At(156, Basement));
        taggedOrphan.questTags = new List<string> { "aasb.test.quest" };
        var taggedConduit = GenConstruct.PlaceBlueprintForBuild(ThingDefOf.PowerConduit, At(175, Basement), map,
            Rot4.North, Faction.OfPlayer, null);
        taggedConduit.questTags = new List<string> { "aasb.test.quest" };
        // The second cell of these east-facing stairs starts unexplored.
        var soil = TerrainDefOf.Soil;
        var mud = c.Def<TerrainDef>("Mud");
        var riseAnchor = At(170, Surface, Z + 3);
        var riseHidden = At(171, Surface, Z + 3);
        map.terrainGrid.SetTerrain(riseAnchor, soil);
        map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();

        // ---- placement: refusals and ghosts ----
        var edgeReport = CanPlace("AB2_StairsDown", At(60, Surface), Rot4.South);
        c.Check("edge: placing the 1x2 stairs is refused, naming the level and the wall", !edgeReport.Accepted
            && edgeReport.Reason.Contains("level -1") && edgeReport.Reason.Contains(edgeWall.LabelShort),
            new { reason = edgeReport.Reason });
        var grandReport = CanPlace("AB2_GrandStairsDown", At(67, Surface), Rot4.South);
        c.Check("edge: placing grand stairs over a corner wall is refused", !grandReport.Accepted
            && grandReport.Reason.Contains(grandWall.LabelShort), new { reason = grandReport.Reason });
        var benchReport = CanPlace("AB2_LadderDown", At(78, Surface), Rot4.North);
        c.Check("bench: placing the ladder is refused", !benchReport.Accepted
            && benchReport.Reason.Contains(bench.LabelShort), new { reason = benchReport.Reason });
        var geyserReport = CanPlace("AB2_LadderDown", At(112, Surface), Rot4.North);
        c.Check("geyser: placing a ladder over a geyser below is refused", !geyserReport.Accepted
            && geyserReport.Reason.Contains("geyser"), new { reason = geyserReport.Reason });
        var nearGeyserReport = CanPlace("AB2_LadderDown", At(119, Surface), Rot4.North);
        c.Check("geyser: placing a ladder over a geyser on its own floor is refused", !nearGeyserReport.Accepted
            && nearGeyserReport.Reason.Contains("geyser"), new { reason = nearGeyserReport.Reason });
        c.Check("ruin: placing over an unowned ruin is allowed", CanPlace("AB2_LadderDown", At(52, Surface),
            Rot4.North).Accepted);
        var overPlan = CanPlace("AB2_LadderDown", At(102, Surface), Rot4.North);
        c.Check("blueprint: placing over the player's own planned wall is refused (no longer cancelled)",
            !overPlan.Accepted && overPlan.Reason.Contains("blueprint"), new { reason = overPlan.Reason });
        var unexplored = CanPlace("AB2_LadderDown", At(31, Surface, Z + 4), Rot4.North);
        c.Check("rock: placing into unexplored rock is allowed", unexplored.Accepted
            && At(31, Basement, Z + 4).Fogged(map), new { reason = unexplored.Reason });
        var landing = ABLinkLanding.Check(map, c.Def<ThingDef>("AB2_StairsDown"), At(60, Surface), Rot4.South, false,
            null, Faction.OfPlayer);
        c.Check("edge: the classifier marks exactly the wall cell", landing.BlockedCells.Count == 1
            && landing.BlockedCells[0] == edgeCell, new { cells = landing.BlockedCells.Select(x => x.ToString()) });

        Do(() => View(At(63, Surface), 7f));
        Do(() => Ghost("AB2_StairsDown", At(60, Surface), Rot4.South));
        Do(() => Shot("01-placement-edge-stairs"));
        Do(() => Ghost("AB2_GrandStairsDown", At(67, Surface), Rot4.South));
        Do(() => Shot("02-placement-grand-stairs-corner"));
        Do(() => { EndGhost(); View(At(64, Basement), 9f); });
        Do(() => Shot("03-basement-walls-under-the-ghosts"));
        Do(() => View(At(115, Surface), 7f));
        Do(() => Ghost("AB2_LadderDown", At(112, Surface), Rot4.North));
        Do(() => Shot("04-placement-geyser-below"));
        Do(() => Ghost("AB2_LadderDown", At(119, Surface), Rot4.North));
        Do(() => Shot("05-placement-geyser-here"));
        Do(() => { EndGhost(); View(At(31, Surface, Z + 3), 7f); });
        Do(() => Ghost("AB2_LadderDown", At(31, Surface, Z + 4), Rot4.North));
        Do(() => Shot("06-placement-unexplored-hint"));
        Do(EndGhost);

        // ---- review of #34: quest things, other factions' plans, fog on the near footprint ----
        Do(() =>
        {
            var questReport = CanPlace("AB2_LadderDown", At(168, Surface), Rot4.North);
            c.Check("quest: a visible quest-tagged vein on the landing refuses placement", !questReport.Accepted
                && questReport.Reason.Contains(questFoot.LabelShort), new { reason = questReport.Reason });
            c.Check("quest: a quest-tagged vein only in the apron does not",
                CanPlace("AB2_LadderDown", At(172, Surface), Rot4.North).Accepted);
            c.Check("quest: a quest-tagged vein hidden in fog does not (nothing visible)",
                CanPlace("AB2_LadderDown", At(180, Surface), Rot4.North).Accepted);
            var foreignReport = CanPlace("AB2_LadderDown", At(105, Surface), Rot4.North);
            c.Check("foreign plan: another faction's wall blueprint on the landing refuses placement",
                !foreignReport.Accepted && foreignReport.Reason.Contains(foreignPlan.LabelShort),
                new { reason = foreignReport.Reason });
            var fogged = CanPlace("AB2_StairsDown", At(110, Surface, Z - 4), Rot4.East);
            var ui = ABLinkLanding.Check(map, c.Def<ThingDef>("AB2_StairsDown"), At(110, Surface, Z - 4), Rot4.East,
                false, null, Faction.OfPlayer);
            c.Check("fogged near geyser: placement is allowed and no cell is marked",
                fogged.Accepted && ui.BlockedCells.Count == 0,
                new { reason = fogged.Reason, cells = ui.BlockedCells.Select(x => x.ToString()) });
            map.fogGrid.Unfog(At(111, Surface, Z - 4));
            var seen = CanPlace("AB2_StairsDown", At(110, Surface, Z - 4), Rot4.East);
            var uiSeen = ABLinkLanding.Check(map, c.Def<ThingDef>("AB2_StairsDown"), At(110, Surface, Z - 4), Rot4.East,
                false, null, Faction.OfPlayer);
            c.Check("explored near geyser: placement is refused and exactly that cell is marked", !seen.Accepted
                && seen.Reason.Contains("geyser") && uiSeen.BlockedCells.Count == 1
                && uiSeen.BlockedCells[0] == At(111, Surface, Z - 4),
                new { reason = seen.Reason, cells = uiSeen.BlockedCells.Select(x => x.ToString()) });
            map.fogGrid.Refog(CellRect.SingleCell(At(111, Surface, Z - 4)));

            var tagged = CanPlace("AB2_LadderDown", At(99, Surface), Rot4.North);
            c.Check("quest plan: a quest-tagged player wall plan on the landing refuses placement", !tagged.Accepted
                && tagged.Reason.Contains(questPlan.LabelShort), new { reason = tagged.Reason });

            var spot = At(116, Surface, Z + 3);
            var outline = new List<IntVec3>();
            PlaceWorker_ABLinkApproach.OutlineCells(CellRect.SingleCell(spot), map, null, outline);
            var emptyOutline = outline.Select(x => x.ToString()).ToList();
            var emptyReport = CanPlace("AB2_LadderDown", spot, Rot4.North);
            var hiddenRock = Build("Granite", hiddenNeighbour);
            map.fogGrid.Refog(CellRect.SingleCell(hiddenNeighbour));
            PlaceWorker_ABLinkApproach.OutlineCells(CellRect.SingleCell(spot), map, null, outline);
            var solidOutline = outline.Select(x => x.ToString()).ToList();
            var solidReport = CanPlace("AB2_LadderDown", spot, Rot4.North);
            c.Check("fogged approach: hidden rock or hidden floor give the same outline (the fogged cell is not outlined)",
                hiddenNeighbour.Fogged(map) && emptyOutline.SequenceEqual(solidOutline)
                && !emptyOutline.Contains(hiddenNeighbour.ToString()),
                new { emptyOutline, solidOutline });
            c.Check("fogged approach: and the same placement result (allowed)",
                emptyReport.Accepted && solidReport.Accepted && emptyReport.Reason == solidReport.Reason,
                new { empty = emptyReport.Reason, solid = solidReport.Reason });
            map.fogGrid.Unfog(hiddenNeighbour);
            var seenReport = CanPlace("AB2_LadderDown", spot, Rot4.North);
            c.Check("fogged approach: once the rock is explored, the spot is refused for having no approach",
                !seenReport.Accepted && seenReport.Reason == "AB_LinkNeedsApproach".Translate(),
                new { reason = seenReport.Reason });
            hiddenRock.Destroy();
            map.fogGrid.Refog(CellRect.SingleCell(hiddenNeighbour));

            var orphanReport = CanPlace("AB2_LadderDown", At(156, Surface), Rot4.North);
            c.Check("quest orphan: a quest-tagged lone end that matches is not adopted; placement is refused",
                !orphanReport.Accepted && orphanReport.Reason.Contains(taggedOrphan.LabelShort),
                new { reason = orphanReport.Reason });
            var conduitReport = CanPlace("AB2_LadderDown", At(175, Surface), Rot4.North);
            c.Check("quest conduit plan: a quest-tagged player conduit plan on the landing refuses placement",
                !conduitReport.Accepted && conduitReport.Reason.Contains(taggedConduit.LabelShort),
                new { reason = conduitReport.Reason });

            var worker = new PlaceWorker_ABLinkApproach();
            var stairsUp = c.Def<ThingDef>("AB2_StairsUp");
            AcceptanceReport Rise(TerrainDef hidden)
            {
                map.terrainGrid.SetTerrain(riseHidden, hidden);
                map.fogGrid.Refog(CellRect.SingleCell(riseHidden));
                Vacuum = true;
                ABLinkLanding.InvalidatePlacementCache();
                try
                {
                    return worker.AllowsPlacing(stairsUp, riseAnchor, Rot4.East, map);
                }
                finally
                {
                    Vacuum = false;
                }
            }

            var overSoil = Rise(soil);
            bool Supported() => GenConstruct.CanBuildOnTerrain(stairsUp, riseAnchor, map, Rot4.East, stuffDef: ThingDefOf.Steel);
            bool soilSupported = Supported();
            var overMud = Rise(mud);
            c.Check("vanilla supports stairs on soil but rejects a second cell of mud", soilSupported && !Supported());
            c.Check("vacuum: hidden soil and hidden mud give the same placement result while fogged",
                riseHidden.Fogged(map) && !riseAnchor.Fogged(map) && overSoil.Accepted == overMud.Accepted
                && overSoil.Reason == overMud.Reason && overSoil.Accepted,
                new { soil = overSoil.Reason, mud = overMud.Reason });
            map.fogGrid.Unfog(riseHidden);
            AcceptanceReport seenVacuum;
            Vacuum = true;
            try
            {
                ABLinkLanding.InvalidatePlacementCache();
                seenVacuum = worker.AllowsPlacing(stairsUp, riseAnchor, Rot4.East, map);
            }
            finally
            {
                Vacuum = false;
            }
            c.Check("vacuum: once the mud cell is explored, only vanilla's terrain check refuses it",
                seenVacuum.Accepted && !Supported(),
                new { reason = seenVacuum.Reason });
            map.fogGrid.Refog(CellRect.SingleCell(riseHidden));
        });
        Do(() => View(At(111, Surface, Z - 3), 6f));
        Do(() => Ghost("AB2_StairsDown", At(110, Surface, Z - 4), Rot4.East));
        Do(() => Shot("15-placement-fogged-geyser-edge-not-marked"));
        Do(EndGhost);

        // ---- the far end spawned directly (dev spawn, generation, other mods) ----
        Do(() =>
        {
            var ladderD = Link("AB2_LadderDown", At(52, Surface));
            c.Check("ruin: ladder linked", Linked(ladderD));
            c.Check("ruin: the ruin wall was cleared", ruin.Destroyed);
            var blocks = CountOf("BlocksGranite", CellRect.CenteredOn(At(52, Basement), 3).Cells);
            c.Check("ruin: it left its deconstruct yield", blocks > 0, new { blocks });
            c.Check("ruin: the yield is off the landing", !At(52, Basement).GetThingList(map)
                .Any(t => t.def.defName == "BlocksGranite"));

            var stairsE = Link("AB2_StairsDown", At(60, Surface), Rot4.South);
            c.Check("edge: spawned stairs stay unconnected", !Linked(stairsE));
            c.Check("edge: the player wall stands", edgeWall.Spawned && !edgeWall.Destroyed);
            c.Check("edge: nothing was carved", edgeRock.Spawned);
            c.Check("edge: the inspect string says why", stairsE.GetInspectString().Contains("Not connected")
                && stairsE.GetInspectString().Contains(edgeWall.LabelShort), new { inspect = stairsE.GetInspectString() });
            var grandE = Link("AB2_GrandStairsDown", At(67, Surface), Rot4.South);
            c.Check("edge: spawned grand stairs stay unconnected and the corner wall stands",
                !Linked(grandE) && grandWall.Spawned);

            var ladderF = Link("AB2_LadderDown", At(78, Surface));
            c.Check("bench: spawned ladder stays unconnected and the bench stands", !Linked(ladderF) && bench.Spawned
                && !bench.Destroyed);

            var ladderH = Link("AB2_LadderDown", At(102, Surface));
            c.Check("blueprint: a ladder spawned over the player's wall plan stays unconnected and the plan stands",
                !Linked(ladderH) && wallPlan.Spawned);

            var ladderI = Link("AB2_LadderDown", At(112, Surface));
            c.Check("geyser: spawned ladder stays unconnected and the geyser is untouched", !Linked(ladderI)
                && geyser.Spawned);
            c.Check("geyser: the surface geyser is untouched", surfaceGeyser.Spawned);

            // Retry: remove the edge wall, press the gizmo.
            edgeWall.Destroy(DestroyMode.Deconstruct);
            var retry = stairsE.GetGizmos().OfType<Command_Action>()
                .FirstOrDefault(g => g.defaultLabel == "AB_RetryConnection".Translate());
            c.Check("retry: an unconnected link offers Retry connection", retry != null);
            retry?.action();
            c.Check("retry: after clearing the wall, Retry connects it", Linked(stairsE));
            c.Check("retry: a connected link no longer offers it", !stairsE.GetGizmos().OfType<Command_Action>()
                .Any(g => g.defaultLabel == "AB_RetryConnection".Translate()));
        });
        Do(() => { View(At(63, Basement), 7f); Select(LinkAt(At(60, Basement))); });
        Do(() => Shot("07-basement-wall-kept-then-retried"));
        Do(() => View(At(78, Basement), 7f));
        Do(() => Shot("08-basement-bench-kept"));
        Do(() => View(At(52, Basement), 7f));
        Do(() => Shot("09-basement-ruin-cleared"));
        Do(() => View(At(28, Basement), 9f));
        Do(() => Shot("10-basement-rock-carved-chunks"));
        Do(() => View(At(40, Basement), 7f));
        Do(() => Shot("11-basement-ore-carved"));
        Do(() => View(At(110, Basement), 7f));
        Do(() => Shot("12-basement-geyser-kept"));

        // A colonist for the direct frame-completion checks below (the construction gate these cases used to test
        // was replaced by planned-landing markers; see landing.markers).
        Pawn builder = null;
        Do(() =>
        {
            builder = c.SpawnPawn("gate-builder", "Colonist", At(89, Surface), Faction.OfPlayer);
            builder.drafter.Drafted = true;
        });

        Do(() =>
        {
            var steel = ThingDefOf.Steel;
            var footLadder = Link("AB2_LadderDown", At(168, Surface));
            c.Check("quest: a spawned ladder over a quest vein stays unconnected and the vein stands",
                !Linked(footLadder) && questFoot.Spawned && !questFoot.questTags.NullOrEmpty()
                && CountOf("Steel", CellRect.CenteredOn(At(168, Basement), 2).Cells) == 0);
            var apronLadder = Link("AB2_LadderDown", At(172, Surface));
            c.Check("quest: with the vein only in the apron, the ladder links and the vein is left standing",
                Linked(apronLadder) && questApron.Spawned && At(173, Basement).GetEdifice(map) == questApron);
            c.Check("quest: the ordinary boulder beside it is left standing too (only the footprint is carved)",
                apronBoulder.Spawned);

            var before = ABLinkLanding.RefusedCompletions;
            var questFrame = SuppliedFrame(At(180, Surface));
            questFrame.CompleteConstruction(builder);
            c.Check("quest: a frame over a quest vein hidden in fog is refused and kept, the vein revealed",
                ABLinkLanding.RefusedCompletions == before + 1 && questFrame.Spawned && questFogged.Spawned
                && !At(180, Basement).Fogged(map) && LinkAt(At(180, Surface)) == null);
            questFrame.Destroy(DestroyMode.Cancel);

            var taggedLadder = Link("AB2_LadderDown", At(99, Surface));
            c.Check("quest plan: a spawned ladder stays unconnected and the tagged plan stands",
                !Linked(taggedLadder) && questPlan.Spawned);

            var orphanLadder = Link("AB2_LadderDown", At(156, Surface));
            c.Check("quest orphan: a spawned ladder stays unconnected and the tagged end is left alone",
                !Linked(orphanLadder) && taggedOrphan.Spawned && !Linked(taggedOrphan));
            orphanLadder.Destroy(DestroyMode.Deconstruct);
            c.Check("quest orphan: removing that ladder leaves the tagged end standing", taggedOrphan.Spawned);
            var conduitLadder = Link("AB2_LadderDown", At(175, Surface));
            c.Check("quest conduit plan: a spawned ladder stays unconnected and the plan stands",
                !Linked(conduitLadder) && taggedConduit.Spawned);

            // Fourth review: a ladder spawned straight onto a geyser, destination clear.
            var geyserLadder = Link("AB2_LadderDown", At(119, Surface));
            c.Check("near geyser: a ladder spawned directly onto a geyser stays unconnected", !Linked(geyserLadder)
                && surfaceGeyser.Spawned && geyserLadder.Counterparts.Count == 0);
            var geyserRetry = geyserLadder.GetGizmos().OfType<Command_Action>()
                .FirstOrDefault(g => g.defaultLabel == "AB_RetryConnection".Translate());
            geyserRetry?.action();
            c.Check("near geyser: Retry with the geyser still there stays unconnected", geyserRetry != null
                && !Linked(geyserLadder) && geyserLadder.Counterparts.Count == 0);
            geyserLadder.Destroy();

            // An elevator in vacuum builds its whole shaft at once, as on the ground.
            var elevatorDef = c.Def<ThingDef>("AB2_Elevator");
            var elevatorAt = At(182, Surface, Z + 3);
            Vacuum = true;
            try
            {
                Link("AB2_Elevator", elevatorAt);
            }
            finally
            {
                Vacuum = false;
            }

            var members = map.listerThings.ThingsOfDef(elevatorDef).OfType<Building_ABStairs2>().ToList();
            c.Check("elevator: in vacuum the whole shaft exists, every member linked to the other two",
                members.Count == 3 && members.All(m => m.Counterparts.Count(cp => cp != null && cp.Spawned) == 2)
                && members.Select(m => ABBands.BandOf(map, m.Position)).Distinct().Count() == 3,
                new { members = members.Select(m => m.Position.ToString()) });
            // Pawns cross between cars on adjacent floors only, so a three-stop shaft is two pairs. Every car still names
            // the two levels it reaches.
            var stitched = new List<KeyValuePair<Building_Door, Building_Door>>();
            ABWormhole.CollectPairs(map, stitched);
            int shaftPairs = stitched.Count(p => members.Contains(p.Key as Building_ABStairs2) && members.Contains(p.Value as Building_ABStairs2));
            c.Check("elevator: cars on adjacent floors are stitched and crossable, and each car names the levels it reaches",
                shaftPairs == 2
                && stitched.Where(p => members.Contains(p.Key as Building_ABStairs2)).All(p => (bool)AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABNativePortals"), "Crossable",
                    new[] { typeof(Building_Door), typeof(Building_Door) }).Invoke(null, new object[] { p.Key, p.Value }))
                && members.All(m => m.GetInspectString().Contains("Connects to levels")),
                new { shaftPairs, inspect = members.FirstOrDefault()?.GetInspectString() });

            // Fifth review: footprints that cross a level's edge. South-facing 1x2 stairs down and a south-facing
            // elevator anchored on the surface's first row (z 64): their own footprint dips into the gutter (z 63),
            // so the stairs' landing would start at z -1, off the map, and the elevator's landings would be off the
            // map below and in a gutter above. Nothing may connect, nothing may be cleared or carved.
            var edgeStairs = Link("AB2_StairsDown", new IntVec3(130, 0, 64), Rot4.South);
            c.Check("band edge: stairs whose landing would leave the map stay unconnected and say why",
                !Linked(edgeStairs) && edgeStairs.Counterparts.Count == 0
                && edgeStairs.GetInspectString().Contains("would not fit"), new { inspect = edgeStairs.GetInspectString() });
            var edgeRetry = edgeStairs.GetGizmos().OfType<Command_Action>()
                .FirstOrDefault(g => g.defaultLabel == "AB_RetryConnection".Translate());
            edgeRetry?.action();
            c.Check("band edge: Retry does not connect them either", edgeRetry != null && edgeStairs.Counterparts.Count == 0);
            var elevatorCount = map.listerThings.ThingsOfDef(elevatorDef).Count;
            var edgeElevator = Link("AB2_Elevator", new IntVec3(136, 0, 64), Rot4.South);
            c.Check("band edge: an elevator crossing the edge creates no shaft member", edgeElevator.Counterparts.Count == 0
                && map.listerThings.ThingsOfDef(elevatorDef).Count == elevatorCount + 1,
                new { rect = edgeElevator.OccupiedRect().ToString(), inspect = edgeElevator.GetInspectString() });
            ABLinkLanding.InvalidatePlacementCache();
            var edgePlace = new PlaceWorker_ABLinkApproach().AllowsPlacing(c.Def<ThingDef>("AB2_StairsDown"),
                new IntVec3(130, 0, 64), Rot4.South, map);
            c.Check("band edge: placement gives the same refusal (the shared preflight)", !edgePlace.Accepted
                && edgePlace.Reason.Contains("would not fit"), new { reason = edgePlace.Reason });
            edgeStairs.Destroy();
            edgeElevator.Destroy();

            // The same from the top level (the sky), where every destination is below.
            var topAt = At(168, Sky, Z - 3);
            foreach (var cell in GenAdj.OccupiedRect(topAt, Rot4.North, elevatorDef.Size))
            {
                ClearCell(cell);
                map.terrainGrid.SetTerrain(cell, soil);
                map.fogGrid.Unfog(cell);
            }

            Vacuum = true;
            try
            {
                Link("AB2_Elevator", topAt);
            }
            finally
            {
                Vacuum = false;
            }

            var topMembers = map.listerThings.ThingsOfDef(elevatorDef).OfType<Building_ABStairs2>()
                .Where(m => m.Position.x == topAt.x && m.Position.z % 64 == topAt.z % 64).ToList();
            c.Check("top-level elevator: in vacuum the whole shaft exists",
                topMembers.Count == 3 && topMembers.All(m => m.Counterparts.Count(cp => cp != null && cp.Spawned) == 2),
                new { members = topMembers.Select(m => m.Position.ToString()) });

            // Sixth review: owned natural rock is never dug out.
            var ownedReport = CanPlace("AB2_LadderDown", At(128, Surface, Z + 3), Rot4.North);
            c.Check("owned rock: player-owned rock on the landing refuses placement", !ownedReport.Accepted
                && ownedReport.Reason.Contains(ownedFoot.LabelShort), new { reason = ownedReport.Reason });
            var ownedLadder = Link("AB2_LadderDown", At(128, Surface, Z + 3));
            c.Check("owned rock: a spawned ladder over it stays unconnected and the rock stands",
                !Linked(ownedLadder) && ownedFoot.Spawned);
            var apronOwnedLadder = Link("AB2_LadderDown", At(132, Surface, Z + 3));
            c.Check("owned rock: with owned rock only beside the landing the ladder links, and the owned rock and the "
                + "ordinary boulder beside it both stand (only the footprint is carved)", Linked(apronOwnedLadder)
                && ownedApron.Spawned && plainApron.Spawned);

            // Seventh review: a foreign orphan is not adopted, so removing the player ladder cannot take it along.
            var foreignOrphanReport = CanPlace("AB2_LadderDown", At(154, Surface), Rot4.North);
            c.Check("foreign orphan: placement over another faction's matching lone end is refused",
                !foreignOrphanReport.Accepted && foreignOrphanReport.Reason.Contains(foreignOrphan.LabelShort),
                new { reason = foreignOrphanReport.Reason });
            var overForeign = Link("AB2_LadderDown", At(154, Surface));
            var foreignRetry = overForeign.GetGizmos().OfType<Command_Action>()
                .FirstOrDefault(g => g.defaultLabel == "AB_RetryConnection".Translate());
            foreignRetry?.action();
            c.Check("foreign orphan: a spawned player ladder and Retry stay unconnected; the foreign end is not adopted",
                !Linked(overForeign) && foreignRetry != null && foreignOrphan.Counterparts.Count == 0
                && foreignOrphan.Faction == other);
            overForeign.Destroy(DestroyMode.Deconstruct);
            c.Check("foreign orphan: removing the player ladder leaves the foreign end standing",
                foreignOrphan.Spawned && !foreignOrphan.Destroyed);

            // Eighth review: a player ladder does not adopt a factionless orphan; two factionless ends still connect.
            var factionlessReport = CanPlace("AB2_LadderDown", At(162, Surface), Rot4.North);
            c.Check("factionless orphan: placing a player ladder over it is refused", !factionlessReport.Accepted
                && factionlessReport.Reason.Contains(factionlessOrphan.LabelShort), new { reason = factionlessReport.Reason });
            var overFactionless = Link("AB2_LadderDown", At(162, Surface));
            var factionlessRetry = overFactionless.GetGizmos().OfType<Command_Action>()
                .FirstOrDefault(g => g.defaultLabel == "AB_RetryConnection".Translate());
            factionlessRetry?.action();
            c.Check("factionless orphan: a spawned player ladder and Retry stay unconnected; the end is not adopted",
                !Linked(overFactionless) && factionlessRetry != null && factionlessOrphan.Counterparts.Count == 0
                && factionlessOrphan.Faction == null);
            overFactionless.Destroy(DestroyMode.Deconstruct);
            c.Check("factionless orphan: removing the player ladder leaves it standing", factionlessOrphan.Spawned);
            var downDef = c.Def<ThingDef>("AB2_LadderDown");
            var factionlessDown = (Building_ABStairs2)GenSpawn.Spawn(ThingMaker.MakeThing(downDef,
                GenStuff.DefaultStuffFor(downDef)), At(161, Surface), map, Rot4.North);
            c.Check("factionless pair: a factionless ladder down adopts the factionless end and links",
                factionlessDown.Faction == null && Linked(factionlessDown) && Far(factionlessDown) == factionlessPair);

            var foreignLadder = Link("AB2_LadderDown", At(105, Surface));
            c.Check("foreign plan: a spawned ladder stays unconnected and the other faction's plan stands",
                !Linked(foreignLadder) && foreignPlan.Spawned);

            var stairsFrame = SuppliedFrame(At(110, Surface, Z - 4), "AB2_StairsDown", Rot4.East);
            var beforeGeyser = ABLinkLanding.RefusedCompletions;
            stairsFrame.CompleteConstruction(builder);
            c.Check("fogged near geyser: finishing the frame is refused and the geyser revealed",
                ABLinkLanding.RefusedCompletions == beforeGeyser + 1 && stairsFrame.Spawned && nearGeyser.Spawned
                && !At(111, Surface, Z - 4).Fogged(map));
            stairsFrame.Destroy(DestroyMode.Cancel);
        });

        // ---- teardown (ordinary pairs, unchanged) ----
        Do(() =>
        {
            var upper = Link("AB2_LadderDown", At(128, Surface));
            var lower = Far(upper);
            upper.Destroy(DestroyMode.Deconstruct);
            c.Check("teardown: removing the near end removes the far end", lower != null && lower.Destroyed);
            var upper2 = Link("AB2_LadderDown", At(132, Surface));
            var lower2 = Far(upper2);
            lower2?.Destroy(DestroyMode.Deconstruct);
            c.Check("teardown: removing the far end removes the near end", lower2 != null && upper2.Destroyed);
        });

        // ---- three floors at one spot (#31) ----
        Building_ABStairs2 bottom = null, middle = null, top = null, beside = null;
        Do(() =>
        {
            bottom = Link("AB2_LadderUp", At(142, Basement));
            middle = Far(bottom);
            c.Check("three floors: ladder up from the basement linked to the surface", Linked(bottom)
                && middle?.Position == At(142, Surface));
            var skyTerrain = map.terrainGrid.TerrainAt(At(142, Sky))?.defName;
            c.Event("sky", new { skyTerrain });
            var report = CanPlace("AB2_LadderDown", At(142, Sky), Rot4.North);
            c.Check("three floors: a ladder down from the sky onto the same spot is refused (place it one over)",
                !report.Accepted && report.Reason.Contains("one cell over"), new { reason = report.Reason, skyTerrain });
        });
        Do(() => View(At(142, Sky), 7f));
        Do(() => Ghost("AB2_LadderDown", At(142, Sky), Rot4.North));
        Do(() => Shot("13-three-floors-refused-from-the-sky"));
        Do(EndGhost);
        Do(() =>
        {
            top = Link("AB2_LadderDown", At(142, Sky));
            c.Check("three floors: spawned anyway, it stays unconnected", !Linked(top));
            c.Check("three floors: the first ladder keeps its own landing", Linked(bottom) && Far(bottom) == middle
                && middle.Counterparts.Count == 1);
            beside = Link("AB2_LadderDown", At(143, Sky));
            c.Check("three floors: one cell over, it links", Linked(beside));
        });
        Do(() => { View(At(142, Surface), 7f); Select(LinkAt(At(142, Surface))); });
        Do(() => Shot("14-three-floors-surface-both-landings"));
        Do(() => Select(null));
        Do(() =>
        {
            beside.Destroy(DestroyMode.Deconstruct);
            top.Destroy(DestroyMode.Deconstruct);
            c.Check("three floors: removing the sky ladders keeps the basement route", Linked(bottom)
                && CanReach(At(142, Basement, Z + 2), At(142, Surface, Z + 2)));
        });

        // ---- orphan adoption ----
        Do(() =>
        {
            var orphan = LoneEnd("AB2_LadderUp", At(158, Basement));
            c.Check("orphan: a lone ladder end starts unconnected", !Linked(orphan));
            var down = Link("AB2_LadderDown", At(158, Surface));
            c.Check("orphan: building the missing end adopts it", Linked(down) && Far(down) == orphan
                && At(158, Basement).GetThingList(map).OfType<Building_ABStairs2>().Count() == 1);
            var wrongRot = LoneEnd("AB2_LadderUp", At(160, Basement), Rot4.East);
            var report = CanPlace("AB2_LadderDown", At(160, Surface), Rot4.North);
            c.Check("orphan: a lone end facing another way is not adopted", !report.Accepted,
                new { reason = report.Reason });
            wrongRot.Destroy();
        });

        // ---- a colonist walks down the clear ladder and back ----
        Do(() =>
        {
            Speed(TimeSpeed.Superfast);
            _walker = c.SpawnPawn("walker", "Colonist", At(12, Surface, Z + 3), Faction.OfPlayer);
            _walker.drafter.Drafted = true;
            _walker.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Goto, At(12, Basement, Z - 3)));
        });
        Until("walker reaches the basement", () =>
        {
            if (_walker.Position == At(12, Basement, Z - 3))
            {
                _crossedDown = true;
                return true;
            }

            return false;
        }, 6000);
        Do(() => _walker.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Goto, At(12, Surface, Z + 3))));
        Until("walker returns to the surface", () => _walker.Position == At(12, Surface, Z + 3), 6000);
        Do(() => Speed(TimeSpeed.Normal));
    }

    protected override void Verify(Context c)
    {
        c.Check("clear: a colonist crossed down and back", _crossedDown && _walker.Position == At(12, Surface, Z + 3));
        c.Check("screenshots taken", Shots.Count == 15, new { shots = Shots });
    }
}

public sealed class LandingConstruction : LandingCase
{
    public override string Id => "landing.construction";

    public override string Intent =>
        "Issue #28: the first ladder into unexplored ground carves cleanly; a hidden protected thing pauses the frame";

    private Pawn _builder;
    private Frame _first;
    private Frame _casketFrame;
    private Frame _geyserFrame;
    private Thing _casket;
    private Thing _geyser;
    private int _refusedAt;
    private int _loops;
    private float _casketFrameMaterials;
    private int _steelBefore;

    protected override void Arrange(Context c)
    {
        var map = c.Map;
        SurfacePlot(20, 100);
        // Unexplored basement: granite with a steel vein through the first ladder's landing.
        BasementRock(24, 36);
        // The landing cell itself is vein: footprint-only landings (#37) dig only that cell.
        foreach (var cell in new[] { At(30, Basement, Z), At(31, Basement, Z), At(31, Basement, Z + 1), At(30, Basement, Z + 1) })
        {
            ClearCell(cell);
            GenSpawn.Spawn(c.Def<ThingDef>("MineableSteel"), cell, map);
        }

        map.fogGrid.Refog(CellRect.FromLimits(24, Z - 5, 36, Z + 5));
        // A casket holding a pawn, in an unexplored room under the second frame.
        BasementRoom(54, 66);
        _casket = Build("AncientCryptosleepCasket", At(60, Basement));
        var sleeper = PawnGenerator.GeneratePawn(new PawnGenerationRequest(c.Def<PawnKindDef>("Megascarab"), null,
            forceGenerateNewPawn: true));
        ((Building_Casket)_casket).TryAcceptThing(sleeper);
        map.fogGrid.Refog(CellRect.FromLimits(54, Z - 5, 66, Z + 5));
        // A steam geyser in an unexplored room under the third frame.
        BasementRoom(84, 96);
        _geyser = Build("SteamGeyser", At(90, Basement));
        map.fogGrid.Refog(CellRect.FromLimits(84, Z - 5, 96, Z + 5));
        map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();

        c.Check("the hidden things are unfogged-only from the player's view", At(60, Basement).Fogged(map)
            && At(90, Basement).Fogged(map) && At(30, Basement).Fogged(map));
        c.Check("placement allows all three: nothing visible is in the way",
            CanPlace("AB2_LadderDown", At(30, Surface), Rot4.North).Accepted
            && CanPlace("AB2_LadderDown", At(60, Surface), Rot4.North).Accepted
            && CanPlace("AB2_LadderDown", At(90, Surface), Rot4.North).Accepted);

        _first = SuppliedFrame(At(30, Surface));
        _casketFrame = SuppliedFrame(At(60, Surface));
        _geyserFrame = SuppliedFrame(At(90, Surface));
        _casketFrameMaterials = _casketFrame.resourceContainer.TotalStackCount;
        // Even at skill 12 some generated builders can botch a frame and leave an unsupplied blueprint.
        // Pin only the builder. All three jobs still run through vanilla construction.
        Rand.PushState(163);
        try { _builder = SpawnBuilder(c, At(45, Surface)); }
        finally { Rand.PopState(); }
        float chance = _builder.GetStatValue(StatDefOf.ConstructSuccessChance);
        c.Check("the builder can finish the supplied frames without a random failure", chance >= 1f,
            new { _builder.ThingID, chance });
        ABLinkLanding.RefusedCompletions = 0;

        // One frame at a time, so the video follows each event: all three stay forbidden through the runner's warm-up
        // and are released in turn.
        _first.SetForbidden(true, false);
        _casketFrame.SetForbidden(true, false);
        _geyserFrame.SetForbidden(true, false);
        Do(() =>
        {
            View(At(36, Surface), 6f);
            StartVideo("construction", 3);
            Teleport(At(32, Surface, Z + 1));
            // Steel baseline after all setup, just before the first frame is released (review).
            _steelBefore = map.listerThings.ThingsOfDef(ThingDefOf.Steel).Sum(t => t.stackCount);
            _first.SetForbidden(false, false);
            Speed(TimeSpeed.Fast);
        });
        bool worked = false;
        Until("the builder finishes the first frame", () =>
        {
            var job = _builder.CurJob;
            if (!worked && job?.def == JobDefOf.FinishFrame && job.targetA.Thing == _first
                && map.reservationManager.ReservedBy(_first, _builder, job))
            {
                worked = true;
                c.Event("first-frame-reserved", new { _builder.ThingID, _first.workDone, tick = Find.TickManager.TicksGame });
            }
            return _first.Destroyed;
        }, 6000);
        Do(() => c.Check("the builder finished the first frame as a ladder", worked && LinkAt(At(30, Surface)) != null,
            new { worked, _first.Destroyed, _first.workDone, job = _builder.CurJob?.def.defName,
                blueprint = At(30, Surface).GetThingList(map).Any(t => t is Blueprint) }));
        Do(() => Speed(TimeSpeed.Normal));
        Hold(30);
        Do(() => { View(At(30, Basement), 6f, false); Select(LinkAt(At(30, Basement))); });
        Do(() => Shot("20-first-ladder-into-unexplored-basement"));
        Hold(60);
        Do(() =>
        {
            Select(null);
            View(At(60, Surface), 6f);
            Teleport(At(62, Surface, Z + 1));
            _casketFrame.SetForbidden(false, false);
            Speed(TimeSpeed.Fast);
        });
        Until("the casket landing was refused", () => ABLinkLanding.RefusedCompletions >= 1, 6000);
        Do(() => Speed(TimeSpeed.Normal));
        Hold(30);
        Do(() => { View(At(60, Surface), 6f, false); Select(_casketFrame); });
        Do(() => Shot("21-refused-frame-kept-with-message"));
        Hold(40);
        Do(() => { View(At(60, Basement), 6f, false); Select(_casket); });
        Do(() => Shot("22-casket-revealed"));
        Hold(60);
        Do(() =>
        {
            Select(null);
            View(At(90, Surface), 6f, false);
            Teleport(At(92, Surface, Z + 1));
            _geyserFrame.SetForbidden(false, false);
            Speed(TimeSpeed.Fast);
        });
        Until("the geyser landing was refused", () => ABLinkLanding.RefusedCompletions >= 2, 6000);
        Do(() => Speed(TimeSpeed.Normal));
        Hold(30);
        Do(() => { View(At(90, Basement), 6f, false); Select(_geyser); });
        Do(() => Shot("23-geyser-revealed"));
        Hold(60);
        Do(() =>
        {
            StopVideo();
            Select(null);
            View(At(75, Surface), 9f);
            _refusedAt = Find.TickManager.TicksGame;
            Speed(TimeSpeed.Superfast);
        });
        Until("2500 ticks pass after the refusals", () =>
        {
            var job = _builder.CurJob;
            if (job != null && job.def == JobDefOf.FinishFrame
                && (job.targetA.Thing == _casketFrame || job.targetA.Thing == _geyserFrame))
            {
                _loops++;
            }

            return Find.TickManager.TicksGame - _refusedAt > 2500;
        }, 20000);
        Do(() => Speed(TimeSpeed.Normal));
    }

    /// <summary>Put the builder beside the next frame, so the video shows the work rather than the walk.</summary>
    private void Teleport(IntVec3 cell)
    {
        _builder.jobs.StopAll();
        _builder.Position = cell;
        _builder.Notify_Teleported();
    }

    protected override void Verify(Context c)
    {
        var map = c.Map;
        var first = LinkAt(At(30, Surface));
        c.Check("first ladder: built and linked into the unexplored basement", Linked(first));
        c.Check("first ladder: its landing was dug out (footprint only)", At(30, Basement).GetEdifice(map) is Building_ABStairs2);
        // The yield is placed as vanilla mining places it: within its Near reach (12.9) of the dig, else of the near ladder.
        var near = CellRect.CenteredOn(At(30, Basement), 13).Cells.Concat(CellRect.CenteredOn(At(30, Surface), 13).Cells).Distinct().ToList();
        // Quantity delta (review): pre-existing steel and a yield merged into an existing stack are both handled.
        var steel = map.listerThings.ThingsOfDef(ThingDefOf.Steel).Sum(t => t.stackCount) - _steelBefore;
        var chunks = CountOf("ChunkGranite", near);
        c.Check("first ladder: the steel vein dropped steel", steel > 0, new { steel, chunks });
        c.Event("first-ladder-yield", new { steel, chunks });
        c.Check("first ladder: the landing is explored", !At(30, Basement).Fogged(map));

        c.Check("hidden landings: both frames refused exactly once each", ABLinkLanding.RefusedCompletions == 2,
            new { refused = ABLinkLanding.RefusedCompletions });
        c.Check("hidden landings: both frames still stand", _casketFrame.Spawned && _geyserFrame.Spawned);
        c.Check("hidden landings: the frame kept every material",
            _casketFrame.resourceContainer.TotalStackCount == _casketFrameMaterials,
            new { now = _casketFrame.resourceContainer.TotalStackCount, before = _casketFrameMaterials });
        c.Check("hidden landings: casket and geyser untouched", _casket.Spawned && _geyser.Spawned
            && ABLinkLanding.HoldsPawn(_casket));
        c.Check("hidden landings: both landings are now explored", !At(60, Basement).Fogged(map)
            && !At(90, Basement).Fogged(map));
        c.Check("hidden landings: no link was spawned", LinkAt(At(60, Surface)) == null && LinkAt(At(90, Surface)) == null);
        c.Check("hidden landings: the builder did not go back to the refused frames", _loops == 0, new { _loops });
        var tracked = ABPlannedLandings.Of(map).Refused;
        c.Check("hidden landings: both refused frames are forbidden, and stay so while blocked",
            _casketFrame.IsForbidden(Faction.OfPlayer) && _geyserFrame.IsForbidden(Faction.OfPlayer)
            && tracked.Contains(_casketFrame) && tracked.Contains(_geyserFrame));
        c.Check("screenshots taken", Shots.Count == 4, new { shots = Shots });
    }
}

/// <summary>
/// A new game's column and ladder chain across three floors keep their state through a save and reload (#162: the
/// old-save code removed from them never runs on a new game).
/// </summary>
public sealed class NewGameSmoke : LandingCase
{
    public override string Id => "landing.new-game-smoke";

    public override string Intent =>
        "A power column and a ladder chain basement-surface-sky built on a new game load back unchanged";

    private static List<string> s_before;

    private static List<string> Snapshot(Map map, CellRect area)
    {
        var lines = new List<string>();
        foreach (var floor in new[] { Basement, Surface, Sky })
        {
            foreach (var c in area.Cells.Select(x => new IntVec3(x.x, 0, x.z + floor)))
            {
                foreach (var t in c.GetThingList(map).OfType<Building>())
                {
                    string line = t.def.defName + "@" + c + " " + t.Rotation.ToStringHuman() + " " + t.Faction?.def.defName;
                    if (t is Building_ABStairs2 link)
                    {
                        line += " -> " + string.Join(",", link.Counterparts.Where(cp => cp != null).Select(cp => cp.def.defName + "@" + cp.Position)
                            .OrderBy(x => x));
                    }
                    lines.Add(line);
                }
                if (map.roofGrid.RoofAt(c) != null)
                {
                    lines.Add("roof@" + c + " " + map.roofGrid.RoofAt(c).defName);
                }
            }
        }
        lines.Sort(StringComparer.Ordinal);
        return lines;
    }

    private static readonly CellRect Area = CellRect.FromLimits(82, Z - 3, 100, Z + 3);

    protected override void Arrange(Context c)
    {
        SurfacePlot(80, 102);
        BasementRoom(80, 102);
        SkyPlot(80, 102);
        c.Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
        var lower = Link("AB2_LadderUp", At(86, Basement));
        var upper = Link("AB2_LadderUp", At(90, Surface));
        var column = Build("AB_ColumnPower", At(96, Surface), faction: Faction.OfPlayer);
        c.Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
        c.Check("the chain is linked: basement to surface and surface to sky", Linked(lower) && Linked(upper)
            && Far(lower)?.Position == At(86, Surface) && Far(upper)?.Position == At(90, Sky));
        c.Check("the chain reaches the sky from the basement", CanReach(At(86, Basement, Z + 2), At(90, Sky, Z + 2)));
        c.Check("the column stands", column.Spawned);
        s_before = Snapshot(c.Map, Area);
        c.Event("new-game-smoke-before", new { things = s_before });
    }

    protected override void Verify(Context c)
    {
        c.Check("the state is recorded", s_before != null && s_before.Count >= 5, new { count = s_before?.Count });
    }

    public override void AfterReload(Context c)
    {
        var after = Snapshot(c.Map, Area);
        c.Event("new-game-smoke-after", new { things = after });
        c.Check("after reload the column, the ladders, their links and the roofs are as before", after.SequenceEqual(s_before),
            new { missing = s_before.Except(after).ToArray(), added = after.Except(s_before).ToArray() });
        c.Check("after reload the chain still reaches the sky from the basement", CanReach(At(86, Basement, Z + 2), At(90, Sky, Z + 2)));
        c.Check("no error was logged", !Log.Messages.Any(m => m.type == LogMessageType.Error),
            Log.Messages.Where(m => m.type == LogMessageType.Error).Select(m => m.text).Take(3).ToArray());
    }
}

/// <summary>
/// Planned landings (maintainer decision after the performance review of #34): a link blueprint puts a marker on
/// every cell of every far footprint; plans that would block it are refused there; the markers follow the plan
/// from blueprint to frame, go with it, survive save/reload, and are reconciled on load (lost markers put back, orphans removed, wrong ones replaced). Frame
/// completion is the only check left during construction: a refusal forbids the frame, and the frame is released
/// by itself once its landing is clear.
/// </summary>
public sealed class LandingMarkers : LandingCase
{
    public override string Id => "landing.markers";

    public override string Intent =>
        "Planned-landing markers reserve a link's landing; completion refusals forbid and self-release";

    private static ThingDef MarkerDef => ABPlannedLandings.MarkerDef;

    private Blueprint _grand;
    private Blueprint _elevator;
    private Blueprint _unmarked;
    private Thing _orphan;
    private Frame _blockedFrame;
    private Frame _manualFrame;
    private Frame _moveFrame;
    private Frame _dragFrame;
    private Frame _transitFrame;
    private int _transitId;
    private Thing _crate;
    private readonly List<string> _lostIds = new List<string>();

    private Thing _blockedWall;
    private Thing _manualWall;
    private Pawn _builder;
    private int _refusedBefore;
    private int _manualRefusals;
    private int _manualStart;

    private Blueprint Plan(string defName, IntVec3 at, Rot4? rot = null)
    {
        var def = Ctx.Def<ThingDef>(defName);
        return (Blueprint)GenConstruct.PlaceBlueprintForBuild(def, at, Map, rot ?? Rot4.North, Faction.OfPlayer,
            GenStuff.DefaultStuffFor(def));
    }

    private List<PlannedLanding> Markers(Thing source) =>
        Map.listerThings.AllThings.OfType<PlannedLanding>().Where(m => m.Source == source).ToList();

    private static string Cells(IEnumerable<PlannedLanding> markers) =>
        string.Join(" ", markers.Select(m => m.Position.ToString()).OrderBy(x => x));

    protected override void Arrange(Context c)
    {
        var map = c.Map;
        SurfacePlot(14, 110);
        BasementRoom(14, 60);
        BasementRock(62, 70);
        BasementRoom(72, 110);
        SkyPlot(50, 62);
        map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
        // No link has opened the basement or the sky yet; open them so they can be viewed for the screenshots.
        ABBands.CompOf(map).Open(0);
        ABBands.CompOf(map).Open(2);

        // ---- markers appear with the plan, one per far cell, on every floor the link reaches ----
        var ladder = Plan("AB2_LadderDown", At(20, Surface));
        var stairs = Plan("AB2_StairsDown", At(30, Surface), Rot4.East);
        _grand = Plan("AB2_GrandStairsDown", At(42, Surface));
        _elevator = Plan("AB2_Elevator", At(56, Surface));
        c.Check("markers: a ladder plan reserves its one landing cell", Markers(ladder).Count == 1
            && Markers(ladder)[0].Position == At(20, Basement));
        var stairsFar = GenAdj.OccupiedRect(At(30, Basement), Rot4.East, c.Def<ThingDef>("AB2_StairsUp").Size);
        c.Check("markers: east-facing stairs get one marker covering both landing cells", Markers(stairs).Count == 1
            && Markers(stairs)[0].OccupiedRect() == stairsFar, new { rect = Markers(stairs)[0].OccupiedRect().ToString() });
        c.Check("markers: grand stairs get one marker covering all nine landing cells", Markers(_grand).Count == 1
            && Markers(_grand)[0].OccupiedRect().Area == 9);
        var elevatorMarkers = Markers(_elevator);
        c.Check("markers: an elevator plan gets one 2x2 marker on every other floor",
            elevatorMarkers.Count == 2 && elevatorMarkers.Count(m => ABBands.BandOf(map, m.Position) == 0) == 1
            && elevatorMarkers.Count(m => ABBands.BandOf(map, m.Position) == 2) == 1
            && elevatorMarkers.All(m => m.OccupiedRect().Area == 4), new { cells = Cells(elevatorMarkers) });
        var rampDef = DefDatabase<ThingDef>.GetNamedSilentFail("AB2_VehicleRampDown");
        c.Event("ramp-def", new { loaded = rampDef != null });
        if (rampDef != null)
        {
            var ramp = Plan("AB2_VehicleRampDown", At(96, Surface));
            c.Check("markers: a vehicle ramp plan gets one marker covering all 25 landing cells", Markers(ramp).Count == 1
                && Markers(ramp)[0].OccupiedRect().Area == 25);
            ramp.Destroy(DestroyMode.Cancel);
        }

        // Review of the markers: a roof collapse on an anchor and a non-anchor cell of the elevator's planned
        // landing below. The markers survive the collapse's Kill; with the debris mined away the cells still
        // refuse a wall plan.
        var below = elevatorMarkers.First(m => ABBands.BandOf(map, m.Position) == 0);
        var collapseCells = new List<IntVec3> { below.Position, below.OccupiedRect().Cells.First(cell => cell != below.Position) };
        RoofCollapserImmediate.DropRoofInCells(collapseCells, map);
        var debris = collapseCells.SelectMany(cell => cell.GetThingList(map)).Where(t => t.def.defName == "CollapsedRocks")
            .ToList();
        c.Check("collapse: the elevator's planned landing survives a roof collapse on anchor and non-anchor cells",
            collapseCells.All(cell => cell.GetThingList(map).OfType<PlannedLanding>().Any(m => m.Source == _elevator))
            && Markers(_elevator).Count == 2 && below.Spawned, new { debris = debris.Count });
        foreach (var rock in debris)
        {
            rock.Destroy(DestroyMode.KillFinalize);
        }

        var afterCollapse = collapseCells.Select(cell => CanPlace("Wall", cell, Rot4.North)).ToList();
        c.Check("collapse: with the debris mined, a wall plan there is still refused", afterCollapse.All(r => !r.Accepted
            && r.Reason.Contains("Planned landing")), new { reasons = afterCollapse.Select(r => r.Reason) });

        var marker = Markers(ladder)[0];
        c.Check("markers: the marker names its link and level", marker.GetInspectString()
            .Contains("Planned landing for the") && marker.GetInspectString().Contains("from level 0"),
            new { inspect = marker.GetInspectString() });
        c.Check("markers: a marker is not a building, not haulable, and does not block pathing",
            marker.def.category == ThingCategory.Ethereal && !marker.def.EverHaulable && !marker.def.IsEdifice()
            && At(20, Basement).Standable(map));

        // ---- hidden in fog ----
        var fogged = Plan("AB2_LadderDown", At(66, Surface));
        var foggedMarker = Markers(fogged).FirstOrDefault();
        c.Check("fog: a plan into unexplored rock still gets its marker, sharing the cell with the rock",
            foggedMarker != null && At(66, Basement).GetEdifice(map)?.def.defName == "Granite");
        c.Check("fog: the marker is hidden there (not drawn, not selectable by clicking)",
            foggedMarker != null && At(66, Basement).Fogged(map) && !foggedMarker.VisibleToPlayer
            && !ThingSelectionUtility.SelectableByMapClick(foggedMarker));
        c.Check("fog: a visible marker is selectable", ThingSelectionUtility.SelectableByMapClick(marker));

        // ---- placement refused on a marker ----
        var wallPlan = CanPlace("Wall", At(20, Basement), Rot4.North);
        c.Check("refusal: a wall plan on the landing is refused, naming the link", !wallPlan.Accepted
            && wallPlan.Reason == marker.Describe(), new { reason = wallPlan.Reason });
        var benchDef = c.Def<ThingDef>("TableButcher");
        var benchPlan = CanPlace("TableButcher", At(42, Basement), Rot4.North);
        c.Check("refusal: a bench plan over the grand stairs' landing is refused", !benchPlan.Accepted
            && benchPlan.Reason.Contains("Planned landing"), new { reason = benchPlan.Reason });
        var minifiable = benchDef.Minifiable ? benchDef : c.Def<ThingDef>("Table2x2c");
        var minified = MinifyUtility.MakeMinified(ThingMaker.MakeThing(minifiable, GenStuff.DefaultStuffFor(minifiable)));
        var install = GenConstruct.CanPlaceBlueprintAt(minifiable, At(42, Basement), Rot4.North, map, false, null,
            minified, minified.GetInnerIfMinified().Stuff);
        c.Check("refusal: installing a minified table there is refused too", !install.Accepted
            && install.Reason.Contains("Planned landing"), new { reason = install.Reason, def = minifiable.defName });
        c.Check("refusal: a conduit plan on the landing is allowed (the link stands over it)",
            CanPlace("PowerConduit", At(20, Basement), Rot4.North).Accepted);
        var overLink = CanPlace("AB2_LadderUp", At(20, Basement), Rot4.North);
        c.Check("refusal: another link onto the landing is refused (by the planned landing, or by the plan on its own "
            + "far landing)", !overLink.Accepted && (overLink.Reason.Contains("Planned landing")
            || overLink.Reason.Contains("(blueprint)")), new { reason = overLink.Reason });

        // ---- cancel from either side ----
        ladder.Destroy(DestroyMode.Cancel);
        c.Check("cancel: cancelling the plan removes its marker", Markers(ladder).Count == 0
            && !At(20, Basement).GetThingList(map).Any(t => t is PlannedLanding));
        // The Cancel button on a selected marker is vanilla's Cancel designator acting on it.
        var cancelOne = new Designator_Cancel();
        var canCancel = cancelOne.CanDesignateThing(Markers(stairs)[0]).Accepted;
        cancelOne.DesignateThing(Markers(stairs)[0]);
        c.Check("cancel: cancelling from a marker cancels the plan and its marker", canCancel && stairs.Destroyed
            && Markers(stairs).Count == 0);

        // ---- 1x1 fallback markers on a 3x3 landing (as when no marker def of its size existed): nine of them ----
        var perCell = Plan("AB2_GrandStairsDown", At(37, Surface));
        ABPlannedLandings.Of(map).RemoveFor(perCell);
        var bind = AccessTools.Method(typeof(PlannedLanding), "Bind");
        foreach (var cell in GenAdj.OccupiedRect(At(37, Basement), Rot4.North, c.Def<ThingDef>("AB2_GrandStairsUp").Size))
        {
            var old = (PlannedLanding)ThingMaker.MakeThing(ABPlannedLandings.MarkerDef);
            bind.Invoke(old, new object[] { perCell });
            GenSpawn.Spawn(old, cell, map);
        }

        c.Check("per-cell: nine 1x1 fallback markers are set up", Markers(perCell).Count == 9
            && Markers(perCell).All(m => m.def.size == new IntVec2(1, 1)));

        // ---- a 2x2 marker in the wrong rotation (same Position and def): it reserves other cells ----
        var southElevator = Plan("AB2_Elevator", At(68, Surface, Z + 3), Rot4.South);
        var southBelow = Markers(southElevator).First(m => ABBands.BandOf(map, m.Position) == 0);
        var southExpected = southBelow.OccupiedRect();
        var southPos = southBelow.Position;
        AccessTools.Method(typeof(PlannedLanding), "Remove").Invoke(southBelow, null);
        var wrong = (PlannedLanding)ThingMaker.MakeThing(southBelow.def);
        bind.Invoke(wrong, new object[] { southElevator });
        GenSpawn.Spawn(wrong, southPos, map, Rot4.North);
        c.Check("rotation: a north-facing 2x2 marker at a south-facing elevator's landing covers other cells",
            wrong.OccupiedRect() != southExpected, new { wrong = wrong.OccupiedRect().ToString(), expected = southExpected.ToString() });

        // ---- lost markers: a plan with no markers, and an orphan marker ----
        _unmarked = Plan("AB2_LadderDown", At(80, Surface));
        ABPlannedLandings.Of(map).RemoveFor(_unmarked);
        _orphan = GenSpawn.Spawn(ThingMaker.MakeThing(MarkerDef), At(84, Basement), map);
        c.Check("unmarked: a plan without markers and an orphan marker are set up", Markers(_unmarked).Count == 0 && _orphan.Spawned);

        // ---- completion refusal forbids; released by itself once the landing is clear ----
        _builder = SpawnBuilder(c, At(96, Surface, Z + 3));
        _blockedFrame = SuppliedFrame(At(92, Surface));
        _manualFrame = SuppliedFrame(At(100, Surface));
        // Placed directly, as a raider, quest or another mod would: a marker cannot stop those.
        _blockedWall = PlayerWall(At(92, Basement));
        _manualWall = PlayerWall(At(100, Basement));
        // Both held back through the runner's warm-up, so the refusal (and its message) happens on camera.
        _blockedFrame.SetForbidden(true, false);
        _manualFrame.SetForbidden(true, false);
        // Review of the markers: a frame that will be refused and then moved, and a supplied grand-stairs frame to
        // drag-cancel across its planned landing.
        _moveFrame = SuppliedFrame(At(106, Surface));
        _moveFrame.SetForbidden(true, false);
        PlayerWall(At(106, Basement));
        _dragFrame = SuppliedFrame(At(24, Surface), "AB2_GrandStairsDown");
        _dragFrame.SetForbidden(true, false);
        // Re-review: a refused frame that is in transit (despawned, not destroyed) when the game is saved.
        _transitFrame = SuppliedFrame(At(110, Surface));
        _transitFrame.SetForbidden(true, false);
        PlayerWall(At(110, Basement));
        _refusedBefore = ABLinkLanding.RefusedCompletions;

        Do(() => { View(At(43, Basement), 6f); Select(Markers(_grand).First()); });
        Do(() => Shot("40-planned-landing-on-the-floor-below"));
        Do(() => Ghost("Wall", At(42, Basement), Rot4.North));
        Do(() => Shot("41-wall-plan-refused-on-a-planned-landing"));
        Do(EndGhost);

        // Blueprint to frame: vanilla's own replacement, by a colonist.
        Do(() =>
        {
            var before = Markers(_grand);
            _grand.TryReplaceWithSolidThing(_builder, out var created, out _);
            var frame = created as Frame;
            var after = Markers(frame);
            c.Check("relink: blueprint to frame keeps the same marker, now linked to the frame", frame != null
                && frame.Spawned && after.Count == 1 && after.All(before.Contains) && Markers(_grand).Count == 0,
                new { before = before.Count, after = after.Count });
            // Its marker lost before saving (as a reservation hole would be): the load must put it back.
            AccessTools.Method(typeof(PlannedLanding), "Remove").Invoke(after[0], null);
            c.Check("reconcile: the frame has no marker before saving", Markers(frame).Count == 0);
        });

        Do(() =>
        {
            View(At(92, Surface), 6f);
            _refusedBefore = ABLinkLanding.RefusedCompletions;
            _blockedFrame.SetForbidden(false, false);
            Speed(TimeSpeed.Fast);
        });
        Until("the blocked frame is refused", () => ABLinkLanding.RefusedCompletions > _refusedBefore, 6000);
        Do(() =>
        {
            Speed(TimeSpeed.Normal);
            c.Check("forbid: the refused frame is forbidden and tracked; its materials stay",
                _blockedFrame.Spawned && _blockedFrame.IsForbidden(Faction.OfPlayer)
                && ABPlannedLandings.Of(c.Map).Refused.Contains(_blockedFrame)
                && _blockedFrame.resourceContainer.TotalStackCount > 0);
            View(At(92, Surface), 6f, false);
            Select(_blockedFrame);
        });
        Do(() => Shot("42-refused-frame-forbidden-with-message"));
        Do(() => { Select(null); _blockedWall.Destroy(); Speed(TimeSpeed.Superfast); });
        Until("the frame is released by itself", () => !_blockedFrame.Spawned || !_blockedFrame.IsForbidden(Faction.OfPlayer),
            3000);
        Until("the released frame is finished and linked", () => Linked(LinkAt(At(92, Surface))), 6000);
        Do(() =>
        {
            c.Check("forbid: once the landing was clear the frame was released and finished",
                Linked(LinkAt(At(92, Surface))) && !ABPlannedLandings.Of(c.Map).Refused.Contains(_blockedFrame));
            // Manual un-forbid while still blocked.
            _manualFrame.SetForbidden(false, false);
            _manualStart = ABLinkLanding.RefusedCompletions;
        });
        Until("the blocked frame is refused once", () => ABLinkLanding.RefusedCompletions > _manualStart, 6000);
        Do(() => { _manualStart = Find.TickManager.TicksGame; _manualRefusals = ABLinkLanding.RefusedCompletions; });
        Do(() => _manualFrame.SetForbidden(false, false));
        Until("1500 ticks pass after un-forbidding it by hand", () => Find.TickManager.TicksGame - _manualStart > 1500,
            20000);
        Do(() =>
        {
            Speed(TimeSpeed.Normal);
            var extra = ABLinkLanding.RefusedCompletions - _manualRefusals;
            c.Check("no loop: un-forbidden by hand while blocked, it is refused at most once more and forbidden again",
                extra <= 1 && _manualFrame.Spawned && _manualFrame.IsForbidden(Faction.OfPlayer),
                new { extra });

            // A refused frame despawned and respawned elsewhere (as a gravship or another mod moves things).
            _moveFrame.SetForbidden(false, false); // held back through warm-up; released as a player would
            _moveFrame.CompleteConstruction(_builder);
            var comp = ABPlannedLandings.Of(c.Map);
            c.Check("move: the frame was refused, forbidden and tracked", _moveFrame.IsForbidden(Faction.OfPlayer)
                && comp.Refused.Contains(_moveFrame) && Markers(_moveFrame).Count == 1);
            _moveFrame.DeSpawn(DestroyMode.WillReplace);
            c.Check("move: despawning it frees its old landing at once", Markers(_moveFrame).Count == 0
                && !At(106, Basement).GetThingList(c.Map).Any(t => t is PlannedLanding));
            GenSpawn.Spawn(_moveFrame, At(108, Surface), c.Map, Rot4.North);
            var moved = Markers(_moveFrame);
            c.Check("move: respawned elsewhere it reserves its new landing, still forbidden and tracked",
                moved.Count == 1 && moved[0].Position == At(108, Basement) && _moveFrame.IsForbidden(Faction.OfPlayer)
                && comp.Refused.Contains(_moveFrame), new { cells = Cells(moved) });

            // In transit at save time: refused, then despawned and carried in a container that deep-saves it, as a
            // gravship carries what it lifts.
            _transitFrame.SetForbidden(false, false); // held back through warm-up; released as a player would
            _transitFrame.CompleteConstruction(_builder);
            var state = _transitFrame.TryGetComp<CompABLinkPlan>();
            c.Check("transit: the frame was refused, tracked, and carries the refusal itself", comp.Refused.Contains(_transitFrame)
                && state != null && state.RefusedByMod);
            _transitId = _transitFrame.thingIDNumber;
            _transitFrame.DeSpawn(DestroyMode.WillReplace);
            _crate = Build("AncientHermeticCrate", At(98, Surface, Z + 4));
            var carried = ((IThingHolder)_crate).GetDirectlyHeldThings().TryAdd(_transitFrame, false);
            c.Check("transit: in transit it is off the map's list and marked in transit on itself", carried
                && !comp.Refused.Contains(_transitFrame) && state.InTransit && state.RefusedByMod);

            // Plans that never come back: destroyed while off the map, discarded, or just dropped by their holder.
            foreach (var how in new[] { "destroyed", "discarded", "dropped" })
            {
                var lost = SuppliedFrame(At(how == "destroyed" ? 74 : how == "discarded" ? 76 : 78, Surface));
                PlayerWall(At(lost.Position.x, Basement));
                lost.CompleteConstruction(_builder);
                lost.DeSpawn(DestroyMode.WillReplace);
                _lostIds.Add(lost.ThingID);
                if (how == "destroyed")
                {
                    lost.Destroy();
                }
                else if (how == "discarded")
                {
                    lost.Discard();
                }
            }

            c.Check("lost plans: none is left on the map's refused list", comp.Refused.All(f => !_lostIds.Contains(f.ThingID)));
            // A frame the player had already forbidden, finished anyway over a blocked landing (a job that ignores
            // forbidding, a direct caller): refused, but not taken on, so never un-forbidden by the mod.
            var preForbidden = SuppliedFrame(At(94, Surface, Z + 3));
            var preBlocker = PlayerWall(At(94, Basement, Z + 3));
            preForbidden.SetForbidden(true, false);
            var refusedBefore = ABLinkLanding.RefusedCompletions;
            preForbidden.CompleteConstruction(_builder);
            var preState = preForbidden.TryGetComp<CompABLinkPlan>();
            var refusedIt = ABLinkLanding.RefusedCompletions == refusedBefore + 1 && preForbidden.Spawned;
            var untracked = !comp.Refused.Contains(preForbidden) && !preState.RefusedByMod;
            preBlocker.Destroy();
            comp.RecheckRefused();
            c.Check("player forbid first: refused, but not tracked, and still forbidden after its landing clears",
                refusedIt && untracked && preForbidden.IsForbidden(Faction.OfPlayer) && !comp.Refused.Contains(preForbidden),
                new { refusedIt, untracked });

            // A frame the player forbade (not refused) is never put on the release check, moved or not.
            var playerForbidden = SuppliedFrame(At(86, Surface));
            playerForbidden.SetForbidden(true, false);
            playerForbidden.DeSpawn(DestroyMode.WillReplace);
            GenSpawn.Spawn(playerForbidden, At(88, Surface), c.Map, Rot4.North);
            c.Check("player-forbidden: a frame the player forbade is not tracked after a move and stays forbidden",
                !comp.Refused.Contains(playerForbidden) && playerForbidden.IsForbidden(Faction.OfPlayer)
                && Markers(playerForbidden).Count == 1);

            // Allowing a refused frame hands it back to the player at once: forbidding it again before the next
            // re-check, then clearing its landing, must not get it un-forbidden by the mod - moved or not.
            foreach (var moveIt in new[] { false, true })
            {
                var x = moveIt ? 92 : 90;
                var handed = SuppliedFrame(At(x, Surface, Z + 3));
                var blocker = PlayerWall(At(x, Basement, Z + 3));
                handed.CompleteConstruction(_builder);
                var handedState = handed.TryGetComp<CompABLinkPlan>();
                var wasTracked = comp.Refused.Contains(handed) && handedState.RefusedByMod;
                handed.SetForbidden(false, false);
                var allowedClears = !comp.Refused.Contains(handed) && !handedState.RefusedByMod;
                handed.SetForbidden(true, false);
                if (moveIt)
                {
                    handed.DeSpawn(DestroyMode.WillReplace);
                    GenSpawn.Spawn(handed, At(x, Surface, Z + 2), c.Map, Rot4.North);
                }

                blocker.Destroy();
                comp.RecheckRefused();
                c.Check("player forbid: allowed then forbidden again" + (moveIt ? " and moved" : "")
                    + ", the frame stays forbidden after its landing clears", wasTracked && allowedClears
                    && handed.IsForbidden(Faction.OfPlayer) && !comp.Refused.Contains(handed) && !handedState.RefusedByMod,
                    new { wasTracked, allowedClears });
            }

            // Area Cancel dragged across every cell of a supplied frame's planned landing.
            var delivered = _dragFrame.resourceContainer.TotalStackCount;
            var dragCells = Markers(_dragFrame)[0].OccupiedRect().Cells.ToList();
            var itemsBefore = GenRadial.RadialCellsAround(At(24, Surface), 4f, true)
                .SelectMany(cell => cell.GetThingList(c.Map)).Where(t => t.def.category == ThingCategory.Item)
                .Sum(t => t.stackCount);
            var cancelTool = new Designator_Cancel();
            c.Check("area cancel: a fogged marker can't be cancelled", !cancelTool.CanDesignateThing(foggedMarker).Accepted);
            c.Check("area cancel: a visible marker of a player plan can", cancelTool.CanDesignateThing(Markers(_dragFrame)[0])
                .Accepted);
            // Designators only act on the level being viewed (AASB's designator clamp), as for a player.
            ABBandView.SetBand(c.Map, 0, false);
            cancelTool.DesignateMultiCell(dragCells);
            var itemsAfter = GenRadial.RadialCellsAround(At(24, Surface), 4f, true)
                .SelectMany(cell => cell.GetThingList(c.Map)).Where(t => t.def.category == ThingCategory.Item)
                .Sum(t => t.stackCount);
            var refund = itemsAfter - itemsBefore;
            c.Check("area cancel: dragging over all nine cells cancels the frame once: one refund, every marker gone",
                _dragFrame.Destroyed && dragCells.All(cell => !cell.GetThingList(c.Map).Any(t => t is PlannedLanding))
                && refund > 0 && refund <= delivered, new { delivered, refund, cells = dragCells.Count });
            c.Check("area cancel: the fogged plan's marker is untouched", foggedMarker.Spawned);
        });
    }

    protected override void Verify(Context c)
    {
        c.Check("screenshots taken", Shots.Count == 3, new { shots = Shots });
    }

    public override void AfterReload(Context c)
    {
        var map = c.Map;
        var grandFrame = At(42, Surface).GetThingList(map).OfType<Frame>().FirstOrDefault();
        c.Check("reload: the frame's lost marker is back, linked to it", grandFrame != null && Markers(grandFrame).Count == 1
            && Markers(grandFrame)[0].OccupiedRect().Area == 9);
        var elevator = At(56, Surface).GetThingList(map).OfType<Blueprint>().FirstOrDefault();
        c.Check("reload: the elevator plan's markers are still linked to it", elevator != null
            && Markers(elevator).Count == 2);
        var southPlan = At(68, Surface, Z + 3).GetThingList(map).OfType<Blueprint>().FirstOrDefault();
        var southMarkers = southPlan == null ? new List<PlannedLanding>() : Markers(southPlan);
        var southFar = GenAdj.OccupiedRect(At(68, Basement, Z + 3), Rot4.South, new IntVec2(2, 2));
        c.Check("reload: the wrongly rotated 2x2 marker is replaced by one covering the landing's real cells",
            southMarkers.Count == 2 && southMarkers.Any(m => m.OccupiedRect() == southFar),
            new { rects = southMarkers.Select(m => m.OccupiedRect().ToString()) });
        var perCellPlan = At(37, Surface).GetThingList(map).OfType<Blueprint>().FirstOrDefault();
        var perCellMarkers = perCellPlan == null ? new List<PlannedLanding>() : Markers(perCellPlan);
        c.Check("reload: nine per-cell markers are replaced by one 3x3 marker", perCellPlan != null
            && perCellMarkers.Count == 1 && perCellMarkers[0].OccupiedRect().Area == 9
            && perCellMarkers[0].Position == At(37, Basement), new { n = perCellMarkers.Count });
        var unmarked = At(80, Surface).GetThingList(map).OfType<Blueprint>().FirstOrDefault();
        c.Check("reload: a plan saved without markers gets them on load", unmarked != null && Markers(unmarked).Count == 1
            && Markers(unmarked)[0].Position == At(80, Basement));
        c.Check("reload: an orphan marker is removed on load", !At(84, Basement).GetThingList(map).Any(t => t is PlannedLanding));
        var manual = At(100, Surface).GetThingList(map).OfType<Frame>().FirstOrDefault();
        c.Check("reload: the refused frame is still forbidden and still tracked", manual != null
            && manual.IsForbidden(Faction.OfPlayer) && ABPlannedLandings.Of(map).Refused.Contains(manual));
        // The saved game: nothing of the lost plans was saved.
        var saveText = File.ReadAllText(GenFilePaths.FilePathForSavedGame("checkpoint"));
        c.Check("lost plans: no trace of a plan that never came back is saved",
            _lostIds.All(id => !saveText.Contains(id)), new { _lostIds });

        // The carried frame arrives, deep-loaded as a new instance with the same id, at a spot whose landing is
        // clear.
        var crate = map.listerThings.AllThings.FirstOrDefault(t => t.def.defName == "AncientHermeticCrate"
            && t.Position == At(98, Surface, Z + 4));
        var held = crate == null ? null : ((IThingHolder)crate).GetDirectlyHeldThings();
        var arrived = held?.OfType<Frame>().FirstOrDefault();
        var arrivedState = arrived?.TryGetComp<CompABLinkPlan>();
        c.Check("transit: after reload the carried frame is a new instance with the same id and its state",
            arrived != null && arrived.thingIDNumber == _transitId && arrivedState != null && arrivedState.InTransit
            && arrivedState.RefusedByMod && arrived.IsForbidden(Faction.OfPlayer));
        if (arrived != null)
        {
            held.Remove(arrived);
            GenSpawn.Spawn(arrived, At(104, Surface), map, Rot4.North);
            var landingComp = ABPlannedLandings.Of(map);
            c.Check("transit: on arrival it is tracked again and gets its markers; it is no longer in transit",
                landingComp.Refused.Contains(arrived) && Markers(arrived).Count == 1
                && Markers(arrived)[0].Position == At(104, Basement) && !arrivedState.InTransit);
            landingComp.RecheckRefused();
            c.Check("transit: with its landing clear, the next re-check releases it", !arrived.IsForbidden(Faction.OfPlayer)
                && !landingComp.Refused.Contains(arrived) && !arrivedState.RefusedByMod);
        }

        ABBandView.SetBand(map, 0, false);
        KeepCamera = true;
        Find.CameraDriver.SetRootPosAndSize(new Vector3(48.5f, 0f, Z + .5f), 9f);
    }
}

/// <summary>
/// Playtest of #34: a planned landing must select like a blueprint - clicking any cell of a far end selects the
/// whole landing as one thing, with the bracket around the full far footprint, and the selector holds one object
/// per far end (an elevator: one per floor). Uses only API that exists in both the build before and after the
/// change, so it also runs on the earlier build for "before" screenshots.
/// </summary>
public sealed class LandingMarkerSelect : LandingCase
{
    public override string Id => "landing.marker-select";

    public override string Intent => "A planned landing is selected, bracketed and listed as one thing per far end";

    private readonly Dictionary<string, string> _results = new Dictionary<string, string>();

    private List<PlannedLanding> Markers(Thing source) =>
        Map.listerThings.AllThings.OfType<PlannedLanding>().Where(m => m.Source == source).ToList();

    private void ClickAt(Context c, string name, IntVec3 cell, Thing source, CellRect far)
    {
        Point(cell);
        Find.Selector.ClearSelection();
        AccessTools.Method(typeof(Selector), "SelectUnderMouse").Invoke(Find.Selector, null);
        var selected = Find.Selector.SelectedObjects.ToList();
        var one = selected.Count == 1 ? selected[0] as PlannedLanding : null;
        _results[name] = one == null ? "selected " + selected.Count + " objects"
            : one.Position + " rect " + one.OccupiedRect() + " size " + one.RotatedSize;
        c.Check(name + ": clicking a non-anchor cell selects exactly one planned landing, of this link",
            one != null && one.Source == source, new { got = _results[name] });
        c.Check(name + ": one Cancel button - vanilla's Cancel designator accepts it; the marker adds none of its own",
            one != null && new Designator_Cancel().CanDesignateThing(one).Accepted
            && !one.GetGizmos().OfType<Command_Action>().Any(g => g.defaultLabel == "DesignatorCancel".Translate()));
        c.Check(name + ": its bracket (the thing's rotated size and footprint) is the whole far end",
            one != null && one.OccupiedRect() == far && one.RotatedSize.x == far.Width && one.RotatedSize.z == far.Height,
            new { got = _results[name], far = far.ToString() });
    }

    protected override void Arrange(Context c)
    {
        var map = c.Map;
        SurfacePlot(14, 64);
        BasementRoom(14, 64);
        ABBands.CompOf(map).Open(0);
        ABBands.CompOf(map).Open(2);
        map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();

        // A 1x2 landing below (stairs down), a 3x3 landing on the surface (grand stairs up from the basement)
        // and an elevator (one landing on each other floor).
        var stairsDef = c.Def<ThingDef>("AB2_StairsDown");
        var stairs = GenConstruct.PlaceBlueprintForBuild(stairsDef, At(30, Surface), map, Rot4.North, Faction.OfPlayer,
            GenStuff.DefaultStuffFor(stairsDef));
        var grandDef = c.Def<ThingDef>("AB2_GrandStairsUp");
        var grand = GenConstruct.PlaceBlueprintForBuild(grandDef, At(44, Basement), map, Rot4.North, Faction.OfPlayer,
            GenStuff.DefaultStuffFor(grandDef));
        var elevatorDef = c.Def<ThingDef>("AB2_Elevator");
        var elevator = GenConstruct.PlaceBlueprintForBuild(elevatorDef, At(56, Surface), map, Rot4.North,
            Faction.OfPlayer, GenStuff.DefaultStuffFor(elevatorDef));
        var stairsFar = GenAdj.OccupiedRect(At(30, Basement), Rot4.North, c.Def<ThingDef>("AB2_StairsUp").Size);
        var grandFar = GenAdj.OccupiedRect(At(44, Surface), Rot4.North, c.Def<ThingDef>("AB2_GrandStairsDown").Size);
        // Review: an east-facing (non-square, rotated) 1x2 end, and grand-stairs landings on the surface that are
        // partly fogged (Position cell fogged, one outer cell explored) and wholly fogged.
        var east = GenConstruct.PlaceBlueprintForBuild(stairsDef, At(20, Surface), map, Rot4.East, Faction.OfPlayer,
            GenStuff.DefaultStuffFor(stairsDef));
        var eastFar = GenAdj.OccupiedRect(At(20, Basement), Rot4.East, c.Def<ThingDef>("AB2_StairsUp").Size);
        var partly = GenConstruct.PlaceBlueprintForBuild(grandDef, At(36, Basement), map, Rot4.North, Faction.OfPlayer,
            GenStuff.DefaultStuffFor(grandDef));
        var partlyFar = GenAdj.OccupiedRect(At(36, Surface), Rot4.North, c.Def<ThingDef>("AB2_GrandStairsDown").Size);
        var explored = new IntVec3(partlyFar.minX, 0, partlyFar.minZ);
        foreach (var cell in partlyFar.Cells.Where(cell => cell != explored))
        {
            map.fogGrid.Refog(CellRect.SingleCell(cell));
        }

        var hidden = GenConstruct.PlaceBlueprintForBuild(grandDef, At(50, Basement), map, Rot4.North, Faction.OfPlayer,
            GenStuff.DefaultStuffFor(grandDef));
        map.fogGrid.Refog(GenAdj.OccupiedRect(At(50, Surface), Rot4.North, grandDef.Size));

        int Distinct(Thing source, CellRect rect) => rect.Cells.SelectMany(cell => cell.GetThingList(map))
            .OfType<PlannedLanding>().Where(m => m.Source == source).Distinct().Count();
        // Checked in a step, not here, so a failure still lets the screenshots be taken.
        Do(() =>
        {
            c.Check("one object per far end: the stairs' 1x2 landing", Distinct(stairs, stairsFar) == 1,
                new { n = Distinct(stairs, stairsFar) });
            c.Check("one object per far end: the grand stairs' 3x3 landing", Distinct(grand, grandFar) == 1,
                new { n = Distinct(grand, grandFar) });
            c.Check("one object per far end: an elevator has one landing per other floor", Markers(elevator).Count == 2,
                new { n = Markers(elevator).Count });
        });

        // The non-anchor cell: the far end's Position is its south cell here, so click the north one.
        Do(() => View(At(30, Basement, Z + 1), 4f));
        Do(() => ClickAt(c, "stairs 1x2", At(30, Basement, Z + 1), stairs, stairsFar));
        Do(() => Shot("50-select-1x2-landing"));
        Do(() => View(At(44, Surface), 5f));
        Do(() => ClickAt(c, "grand 3x3", At(45, Surface, Z + 1), grand, grandFar));
        Do(() => Shot("51-select-3x3-landing"));
        // Every cell of the east-facing 1x2 end selects the one landing.
        Do(() => View(At(20, Basement), 4f));
        foreach (var cell in eastFar.Cells.ToList())
        {
            Do(() => ClickAt(c, "east 1x2 cell " + cell, cell, east, eastFar));
        }

        // Drag-select and select-all through the real selector, over the north-facing 3x3 landing on the surface.
        Do(() => View(At(44, Surface), 5f));
        Do(() =>
        {
            Find.Selector.ClearSelection();
            Find.Selector.dragBox.start = new Vector3(grandFar.minX - 0.4f, 0f, grandFar.minZ - 0.4f);
            Point(new IntVec3(grandFar.maxX, 0, grandFar.maxZ));
            AccessTools.Method(typeof(Selector), "SelectInsideDragBox").Invoke(Find.Selector, null);
            var dragged = Find.Selector.SelectedObjects.OfType<PlannedLanding>().ToList();
            c.Check("drag-select over the whole 3x3 landing lists one planned landing", dragged.Count == 1
                && dragged[0].Source == grand, new { n = dragged.Count });
            Find.Selector.ClearSelection();
            Point(new IntVec3(grandFar.minX, 0, grandFar.maxZ));
            AccessTools.Method(typeof(Selector), "SelectAllMatchingObjectUnderMouseOnScreen").Invoke(Find.Selector, null);
            var all = Find.Selector.SelectedObjects.OfType<PlannedLanding>().ToList();
            c.Check("select-all from a 3x3 landing lists each 3x3 landing on screen once", all.Count >= 1
                && all.Count == all.Distinct().Count() && all.All(m => m.OccupiedRect().Area == 9)
                && all.Count(m => m.Source == grand) == 1, new { n = all.Count });
            Find.Selector.ClearSelection();
        });

        // Partly fogged: drawn though its Position cell is fogged; a wholly fogged landing is not drawn.
        Do(() => View(At(36, Surface), 6f));
        Hold(10);
        Do(() =>
        {
            var partlyMarker = Markers(partly).Single();
            var hiddenMarker = Markers(hidden).Single();
            c.Check("fog: a partly explored landing whose Position cell is fogged is drawn",
                partlyMarker.Position.Fogged(map) && Time.frameCount - partlyMarker.DrawnFrame < 10,
                new { drawn = partlyMarker.DrawnFrame, now = Time.frameCount });
            c.Check("fog: a wholly unexplored landing is not drawn", hiddenMarker.DrawnFrame < 0,
                new { drawn = hiddenMarker.DrawnFrame });
        });
        Do(() => Shot("56-partly-fogged-landing-drawn"));
        // Area Cancel over only a fogged cell of it does nothing; over its explored cell it cancels the plan once.
        Do(() =>
        {
            var tool = new Designator_Cancel();
            var fogged = partlyFar.Cells.First(cell => cell != explored);
            var hiddenCell = GenAdj.OccupiedRect(At(50, Surface), Rot4.North, grandDef.Size).CenterCell;
            tool.DesignateMultiCell(new List<IntVec3> { fogged, hiddenCell });
            c.Check("area cancel: a drag over only fogged cells (of the partly explored and the wholly fogged landing)"
                + " keeps both plans", partly.Spawned && Markers(partly).Count == 1 && hidden.Spawned);
            tool.DesignateMultiCell(new List<IntVec3> { explored, fogged });
            c.Check("area cancel: a drag that touches its explored cell cancels the plan", partly.Destroyed
                && Markers(partly).Count == 0);
            c.Check("area cancel: the wholly fogged plan is untouched", hidden.Spawned && Markers(hidden).Count == 1);
        });

        // No def for the far end's size (forced by the test hook): nine 1x1 reservations, and exactly one of them
        // - the one on the far end's own Position - draws the ghost.
        Thing fallbackPlan = null;
        Do(() =>
        {
            ABPlannedLandingDefs.ForceMissingSizeForTests = new IntVec2(3, 3);
            try
            {
                fallbackPlan = GenConstruct.PlaceBlueprintForBuild(grandDef, At(60, Basement), map, Rot4.North,
                    Faction.OfPlayer, GenStuff.DefaultStuffFor(grandDef));
            }
            finally
            {
                ABPlannedLandingDefs.ForceMissingSizeForTests = null;
            }

            var fallbackFar = GenAdj.OccupiedRect(At(60, Surface), Rot4.North, grandDef.Size);
            var fb = Markers(fallbackPlan);
            c.Check("fallback: with no def of the far end's size, every cell is reserved by a 1x1 marker",
                fb.Count == 9 && fb.All(m => m.def.size == new IntVec2(1, 1)) && fallbackFar.Cells.All(cell =>
                    cell.GetThingList(map).OfType<PlannedLanding>().Any(m => m.Source == fallbackPlan)),
                new { n = fb.Count });
            c.Check("fallback: exactly one of them, on the far end's Position, draws the ghost",
                fb.Count(m => m.DrawsGhost) == 1 && fb.Single(m => m.DrawsGhost).Position == At(60, Surface)
                && fb.All(m => m.FarEndRect == fallbackFar));
            c.Check("fallback: a wall plan on one of its cells is still refused", !CanPlace("Wall",
                new IntVec3(fallbackFar.maxX, 0, fallbackFar.maxZ), Rot4.North).Accepted);
        });
        Do(() => View(At(60, Surface), 5f));
        Hold(10);
        Do(() =>
        {
            var drawn = Markers(fallbackPlan).Count(m => Time.frameCount - m.DrawnFrame < 10);
            c.Check("fallback: only one ghost is drawn for the nine markers", drawn == 1, new { drawn });
            fallbackPlan.Destroy(DestroyMode.Cancel);
        });

        // The def lookup finds a size missing from its cache (as after a hot reload) by looking again.
        Do(() =>
        {
            var defs = AccessTools.TypeByName("AsAboveSoBelow.ABPlannedLandingDefs");
            var bySize = AccessTools.Field(defs, "bySize").GetValue(null) as System.Collections.IDictionary;
            bySize?.Remove(new IntVec2(3, 3));
            var found = AccessTools.Method(defs, "For").Invoke(null, new object[] { new IntVec2(3, 3) }) as ThingDef;
            c.Check("defs: a size missing from the cache is found by looking again", found != null
                && found.size == new IntVec2(3, 3), new { found = found?.defName });
        });
        Do(() => { Find.Selector.ClearSelection(); ReleaseMouse(); });
    }


    protected override void Verify(Context c)
    {
        c.Event("selection", _results);
        c.Check("screenshots taken", Shots.Count == 3, new { shots = Shots });
    }
}

/// <summary>
/// Playtest of #34: placing a link where a plan (blueprint or frame) already stands - on the far landing or under the
/// link's own footprint - must be refused, and a plan appearing on the landing later must be refused at frame
/// completion. Beside the far landing is allowed (no apron, #37). Conduit and floor plans, which the link stands over,
/// stay allowed.
/// </summary>
public sealed class LandingPlans : LandingCase
{
    public override string Id => "landing.plans";

    public override string Intent => "Existing plans on a link's landing or footprint refuse its placement; beside the landing they do not";

    private readonly Dictionary<string, string> _reasons = new Dictionary<string, string>();

    /// <summary>A seed that rolls East for the pinned far ends below when the pin is removed.</summary>
    private const int PinSeed = 17;

    private static System.Action _reentry;

    private static Building_ABStairs2 _nested;

    private static Rot4? _outerWipeRot;

    /// <summary>Test callback inside the far end's spawn (its FullRefund wipe): records the rotation the spawn is
    /// using and spawns the nested link once.</summary>
    public static void ReentryPrefix(Rot4 thingRot, BuildableDef thingDef)
    {
        var run = _reentry;
        if (run == null || thingDef?.defName != "AB2_StairsUp")
        {
            return;
        }
        _reentry = null;
        _outerWipeRot = thingRot;
        run();
    }

    private Thing WallPlan(IntVec3 at) => GenConstruct.PlaceBlueprintForBuild(ThingDefOf.Wall, at, Map, Rot4.North,
        Faction.OfPlayer, Ctx.Def<ThingDef>("BlocksGranite"));

    private Thing WallFrame(IntVec3 at)
    {
        var frame = ThingMaker.MakeThing(ThingDefOf.Wall.frameDef, Ctx.Def<ThingDef>("BlocksGranite"));
        frame.SetFactionDirect(Faction.OfPlayer);
        return GenSpawn.Spawn(frame, at, Map, Rot4.North);
    }

    private void Expect(Context c, string label, int x, bool allowed)
    {
        var report = CanPlace("AB2_StairsDown", At(x, Surface), Rot4.North);
        _reasons[label] = report.Accepted ? "accepted" : report.Reason;
        c.Check(label + (allowed ? ": placement allowed" : ": placement refused"), report.Accepted == allowed,
            new { reason = report.Reason });
    }

    protected override void Arrange(Context c)
    {
        var map = c.Map;
        SurfacePlot(14, 110);
        BasementRoom(14, 110);
        ABBands.CompOf(map).Open(0);
        map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();

        // 1x2 stairs down facing north at x occupy (x, Z..Z+1); the far landing is (x, Z..Z+1) below.
        WallPlan(At(20, Basement));
        GenConstruct.PlaceBlueprintForBuild(c.Def<ThingDef>("TableButcher"), At(26, Basement, Z + 1), map, Rot4.North,
            Faction.OfPlayer, GenStuff.DefaultStuffFor(c.Def<ThingDef>("TableButcher")));
        WallFrame(At(32, Basement));
        WallPlan(At(39, Basement));
        WallFrame(At(45, Basement, Z + 1));
        WallPlan(At(50, Surface, Z + 1));
        WallFrame(At(56, Surface, Z + 1));
        GenConstruct.PlaceBlueprintForBuild(ThingDefOf.PowerConduit, At(62, Basement), map, Rot4.North, Faction.OfPlayer, null);
        GenConstruct.PlaceBlueprintForBuild(c.Def<TerrainDef>("Concrete"), At(68, Basement), map, Rot4.North,
            Faction.OfPlayer, null);
        GenConstruct.PlaceBlueprintForBuild(ThingDefOf.PowerConduit, At(74, Surface), map, Rot4.North, Faction.OfPlayer, null);
        map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();

        Expect(c, "far landing: the player's wall blueprint", 20, false);
        Expect(c, "far landing: the player's bench blueprint", 26, false);
        Expect(c, "far landing: the player's wall frame", 32, false);
        // #37: no apron - a plan beside the far landing is the player's business, not the link's.
        Expect(c, "beside the far landing: the player's wall blueprint", 38, true);
        Expect(c, "beside the far landing: the player's wall frame", 44, true);
        Expect(c, "own footprint: the player's wall blueprint", 50, false);
        Expect(c, "own footprint: the player's wall frame", 56, false);
        Expect(c, "far landing: a conduit plan", 62, true);
        Expect(c, "far landing: a floor plan", 68, true);
        Expect(c, "own footprint: a conduit plan", 74, true);

        Do(() => View(At(20, Surface), 5f));
        Do(() => Ghost("AB2_StairsDown", At(20, Surface), Rot4.North));
        Do(() => Shot("60-placement-refused-over-a-wall-blueprint"));
        Do(EndGhost);

        // Spawned anyway (dev tools, other mods): not connected, the plan stands. A plan appearing after the link
        // was placed is refused at frame completion, which forbids the frame.
        Do(() =>
        {
            // Forced spawn directly onto a wall frame (holding its materials) on the link's own floor, far landing
            // clear: the frame is cancelled first, its materials refunded, and the link spawns and connects as usual,
            // the only edifice in its cells.
            var granite = Ctx.Def<ThingDef>("BlocksGranite");
            var keptFrame = (Frame)WallFrame(At(98, Surface));
            var stock = ThingMaker.MakeThing(granite);
            stock.stackCount = 5;
            keptFrame.resourceContainer.TryAdd(stock);
            var around = CellRect.CenteredOn(At(98, Surface), 3).ClipInsideMap(map).Cells.ToList();
            var graniteBefore = CountOf("BlocksGranite", around);
            var cancelledBefore = Patch_GenSpawn_ABLinkCancelsPlans.CancelledPlans;
            var onFrame = Link("AB2_StairsDown", At(98, Surface));
            c.Check("forced spawn onto a frame on its own floor: the frame is cancelled with its materials refunded, the "
                + "link is the edifice in both its cells, and it connects",
                keptFrame.Destroyed && Patch_GenSpawn_ABLinkCancelsPlans.CancelledPlans == cancelledBefore + 1
                && CountOf("BlocksGranite", around) == graniteBefore + 5
                && map.edificeGrid[At(98, Surface)] == onFrame && map.edificeGrid[At(98, Surface, Z + 1)] == onFrame
                && Linked(onFrame),
                new { destroyed = keptFrame.Destroyed, refunded = CountOf("BlocksGranite", around) - graniteBefore,
                    edifice = map.edificeGrid[At(98, Surface)]?.ToString(), inspect = onFrame.GetInspectString() });
            // The same for a wall blueprint in its own footprint (nothing to refund).
            var ownPlan = WallPlan(At(104, Surface, Z + 1));
            var onPlan = Link("AB2_StairsDown", At(104, Surface));
            c.Check("forced spawn onto a blueprint on its own floor: the blueprint is cancelled and the link connects",
                ownPlan.Destroyed && !At(104, Surface, Z + 1).GetThingList(map).Any(t => t is Blueprint) && Linked(onPlan)
                && map.edificeGrid[At(104, Surface, Z + 1)] == onPlan);
            // Construction blocking stays vanilla's: a wall frame blocks a link blueprint, as SpawningWipes says.
            var linkPlan = GenConstruct.PlaceBlueprintForBuild(Ctx.Def<ThingDef>("AB2_StairsDown"), At(108, Surface), map,
                Rot4.North, Faction.OfPlayer, null);
            var besideFrame = WallFrame(At(107, Surface));
            c.Check("a wall frame beside a link blueprint: vanilla BlocksConstruction (true) is unchanged",
                GenConstruct.BlocksConstruction(linkPlan, besideFrame)
                && GenSpawn.SpawningWipes(Ctx.Def<ThingDef>("AB2_StairsDown"), besideFrame.def));
            linkPlan.Destroy(DestroyMode.Cancel);
            besideFrame.Destroy(DestroyMode.Cancel);
            // A link def with randomizeRotationOnSpawn: plans are cancelled in the footprint vanilla actually rolled,
            // not the one the caller asked for. The roll is fixed with a seed found to give East.
            var stairsDef = Ctx.Def<ThingDef>("AB2_StairsDown");
            var rollAt = At(79, Surface);
            int seed = Enumerable.Range(1, 500).First(sd =>
            {
                Rand.PushState(sd);
                var r = Rot4.Random;
                Rand.PopState();
                return r == Rot4.East;
            });
            var northRect = GenAdj.OccupiedRect(rollAt, Rot4.North, stairsDef.Size);
            var eastRect = GenAdj.OccupiedRect(rollAt, Rot4.East, stairsDef.Size);
            var northOnly = northRect.Cells.First(x => !eastRect.Contains(x));
            var eastOnly = eastRect.Cells.First(x => !northRect.Contains(x));
            var outsidePlan = WallPlan(northOnly);
            var insideFrame = (Frame)WallFrame(eastOnly);
            var rolledStock = ThingMaker.MakeThing(granite);
            rolledStock.stackCount = 5;
            insideFrame.resourceContainer.TryAdd(rolledStock);
            var rollAround = eastRect.ExpandedBy(2).ClipInsideMap(map).Cells.ToList();
            var rollGraniteBefore = CountOf("BlocksGranite", rollAround);
            cancelledBefore = Patch_GenSpawn_ABLinkCancelsPlans.CancelledPlans;
            Building_ABStairs2 rolled;
            bool stairsRolled = stairsDef.randomizeRotationOnSpawn;
            stairsDef.randomizeRotationOnSpawn = true;
            Rand.PushState(seed);
            try
            {
                rolled = Link("AB2_StairsDown", rollAt, Rot4.North);
            }
            finally
            {
                Rand.PopState();
                stairsDef.randomizeRotationOnSpawn = stairsRolled;
            }
            c.Check("random rotation (rolled East, asked North): only the plan in the rolled footprint is cancelled, "
                + "with its materials refunded; the plan in the asked-for footprint stays",
                rolled != null && rolled.Rotation == Rot4.East && insideFrame.Destroyed
                && outsidePlan.Spawned && !outsidePlan.Destroyed
                && Patch_GenSpawn_ABLinkCancelsPlans.CancelledPlans == cancelledBefore + 1
                && CountOf("BlocksGranite", rollAround) == rollGraniteBefore + 5
                && eastRect.Cells.All(x => map.edificeGrid[x] == rolled),
                new { rotation = rolled?.Rotation.ToStringHuman(), frameDestroyed = insideFrame.Destroyed,
                    outsideKept = outsidePlan.Spawned, refunded = CountOf("BlocksGranite", rollAround) - rollGraniteBefore });
            // Out of bounds: vanilla rejects the spawn (and logs its own error, muted here), and nothing is cancelled.
            var edgeLoc = new[] { new IntVec3(0, 0, Z), new IntVec3(map.Size.x - 1, 0, Z) }
                .First(x => !GenAdj.OccupiedRect(x, Rot4.East, stairsDef.Size).InBounds(map));
            var edgePlan = WallPlan(edgeLoc);
            cancelledBefore = Patch_GenSpawn_ABLinkCancelsPlans.CancelledPlans;
            Thing edgeSpawn;
            var edgeThing = ThingMaker.MakeThing(stairsDef, GenStuff.DefaultStuffFor(stairsDef));
            edgeThing.SetFactionDirect(Faction.OfPlayer);
            using (new Verse.Log.LogLock())
            {
                edgeSpawn = GenSpawn.Spawn(edgeThing, edgeLoc, map, Rot4.East);
            }
            c.Check("out of bounds: the spawn is rejected and the plan in bounds under it is not cancelled",
                edgeSpawn == null && edgePlan.Spawned && !edgePlan.Destroyed
                && Patch_GenSpawn_ABLinkCancelsPlans.CancelledPlans == cancelledBefore,
                new { edge = edgeLoc.ToString(), spawned = edgeSpawn != null, planKept = edgePlan.Spawned });
            edgePlan.Destroy(DestroyMode.Cancel);
            // A frame whose def is not destroyable on the far landing: vanilla's spawn would not wipe it, but it is
            // a plan of a building, so the landing is refused - placement and a forced spawn alike - and the far
            // floor is never cleared.
            var frameDef = ThingDefOf.Wall.frameDef;
            bool frameDestroyable = frameDef.destroyable;
            frameDef.destroyable = false;
            Thing hardFrame = null;
            try
            {
                hardFrame = WallFrame(At(65, Basement));
                var hardReport = CanPlace("AB2_StairsDown", At(65, Surface), Rot4.North);
                cancelledBefore = Patch_GenSpawn_ABLinkCancelsPlans.CancelledPlans;
                var overHard = Link("AB2_StairsDown", At(65, Surface));
                c.Check("a non-destroyable building frame on the far landing: placement refused, a forced spawn stays "
                    + "unconnected, and the frame is untouched",
                    !hardReport.Accepted && !Linked(overHard) && hardFrame.Spawned && !hardFrame.Destroyed
                    && Patch_GenSpawn_ABLinkCancelsPlans.CancelledPlans == cancelledBefore
                    && map.edificeGrid[At(65, Basement)] == hardFrame,
                    new { reason = hardReport.Reason, linked = Linked(overHard), inspect = overHard.GetInspectString() });
            }
            finally
            {
                frameDef.destroyable = frameDestroyable;
            }
            hardFrame?.Destroy(DestroyMode.Cancel);
            c.Check("the spawn hook and the far-end rotation pin are in place",
                Patch_GenSpawn_ABLinkCancelsPlans.Hooked && Patch_GenSpawn_ABLinkCancelsPlans.RotationPinned);
            // The far end keeps the rotation its landing was validated for, even when its def rolls one on spawn:
            // a player's wall (left alone in the apron) in a cell only a rolled footprint would cover survives. The
            // seed is one that rolls East for the far end when the pin is removed (checked by hand).
            var upDef = Ctx.Def<ThingDef>("AB2_StairsUp");
            var farNorth = GenAdj.OccupiedRect(At(16, Basement), Rot4.North, upDef.Size);
            var farRolledOnly = new[] { Rot4.East, Rot4.West }.SelectMany(r => GenAdj.OccupiedRect(At(16, Basement), r,
                upDef.Size).Cells).Where(x => !farNorth.Contains(x)).Distinct().ToList();
            var apronWalls = farRolledOnly.Select(x => PlayerWall(x)).ToList();
            bool upRolled = upDef.randomizeRotationOnSpawn;
            upDef.randomizeRotationOnSpawn = true;
            Building_ABStairs2 pinned;
            bool flagAfter;
            Rand.PushState(PinSeed);
            try
            {
                pinned = Link("AB2_StairsDown", At(16, Surface));
                flagAfter = upDef.randomizeRotationOnSpawn;
            }
            finally
            {
                Rand.PopState();
                upDef.randomizeRotationOnSpawn = upRolled;
            }
            var pinnedFar = Far(pinned);
            c.Check("a far-end def that rolls its rotation: the far end lands North as validated, the player's walls "
                + "next to the landing are untouched, and the def's flag was never changed",
                Linked(pinned) && pinnedFar.Rotation == Rot4.North && pinnedFar.Position == At(16, Basement)
                && apronWalls.All(w => w.Spawned && !w.Destroyed) && flagAfter,
                new { rotation = pinnedFar?.Rotation.ToStringHuman(), walls = apronWalls.Count(w => w.Spawned),
                    rolledCells = farRolledOnly.Select(x => x.ToString()), inspect = pinned.GetInspectString() });

            // Re-entrant: while the far end of a link is being spawned (from a callback inside its spawn's wipe), another
            // link of the same, rolling def is spawned over a stocked wall frame. The nested link is treated as any
            // forced spawn - its rotation rolls (seeded to East) and the frame is cancelled with its materials
            // refunded - while the outer far end still keeps its validated rotation.
            var nestedAt = At(53, Basement);
            var nestedFrame = (Frame)WallFrame(nestedAt);
            var nestedStock = ThingMaker.MakeThing(granite);
            nestedStock.stackCount = 5;
            nestedFrame.resourceContainer.TryAdd(nestedStock);
            var nestedAround = CellRect.CenteredOn(nestedAt, 3).ClipInsideMap(map).Cells.ToList();
            var nestedGraniteBefore = CountOf("BlocksGranite", nestedAround);
            int eastSeed = Enumerable.Range(1, 500).First(sd =>
            {
                Rand.PushState(sd);
                var r = Rot4.Random;
                Rand.PopState();
                return r == Rot4.East;
            });
            cancelledBefore = Patch_GenSpawn_ABLinkCancelsPlans.CancelledPlans;
            _reentry = () =>
            {
                var nested = ThingMaker.MakeThing(upDef, GenStuff.DefaultStuffFor(upDef));
                nested.SetFactionDirect(Faction.OfPlayer);
                Rand.PushState(eastSeed);
                try
                {
                    _nested = (Building_ABStairs2)GenSpawn.Spawn(nested, nestedAt, map, Rot4.North);
                }
                finally
                {
                    Rand.PopState();
                }
            };
            _outerWipeRot = null;
            var harmony = new HarmonyLib.Harmony("aasb.test.reentrant-link");
            upRolled = upDef.randomizeRotationOnSpawn;
            upDef.randomizeRotationOnSpawn = true;
            Building_ABStairs2 outerLink;
            try
            {
                harmony.Patch(AccessTools.Method(typeof(GenSpawn), nameof(GenSpawn.WipeAndRefundExistingThings)),
                    prefix: new HarmonyLib.HarmonyMethod(typeof(LandingPlans), nameof(ReentryPrefix)));
                Rand.PushState(PinSeed);
                try
                {
                    outerLink = Link("AB2_StairsDown", At(29, Surface));
                }
                finally
                {
                    Rand.PopState();
                }
            }
            finally
            {
                harmony.UnpatchAll("aasb.test.reentrant-link");
                upDef.randomizeRotationOnSpawn = upRolled;
                _reentry = null;
            }
            var outerFar = Far(outerLink);
            c.Check("re-entrant: a link spawned during a far end's spawn rolls its own rotation and cancels its own plan "
                + "with a refund; the far end keeps its validated rotation",
                _nested != null && _nested.Rotation == Rot4.East && nestedFrame.Destroyed
                && CountOf("BlocksGranite", nestedAround) == nestedGraniteBefore + 5
                && Patch_GenSpawn_ABLinkCancelsPlans.CancelledPlans == cancelledBefore + 1
                && _outerWipeRot == Rot4.North && outerFar != null && outerFar.Rotation == Rot4.North
                && outerFar.Position == At(29, Basement),
                new { nested = _nested?.Rotation.ToStringHuman(), frameDestroyed = nestedFrame.Destroyed,
                    refunded = CountOf("BlocksGranite", nestedAround) - nestedGraniteBefore,
                    outerAtWipe = _outerWipeRot?.ToStringHuman(), outer = outerFar?.Rotation.ToStringHuman() });
            // Without the rotation pin (another mod's patch broke the match; forced off here), a far end whose def rolls
            // and whose footprint depends on rotation is refused before anything is cleared or carved: the link stays
            // Not connected with the reason, no far end is spawned, and the player's walls beside the landing stay.
            // With the pin still off and the def still rolling, a matching orphan on the far landing needs no spawn,
            // so Retry adopts it. A second link, refused the same way, connects North on Retry once only the pin is back.
            var unpinnedNorth = GenAdj.OccupiedRect(At(47, Basement), Rot4.North, upDef.Size);
            var unpinnedWalls = new[] { Rot4.East, Rot4.West }.SelectMany(r => GenAdj.OccupiedRect(At(47, Basement), r,
                upDef.Size).Cells).Where(x => !unpinnedNorth.Contains(x)).Distinct().Select(x => PlayerWall(x)).ToList();
            var retry = AccessTools.Method(typeof(Building_ABStairs2), "TryEstablish");
            bool wasPinned = Patch_GenSpawn_ABLinkCancelsPlans.RotationPinned;
            upRolled = upDef.randomizeRotationOnSpawn;
            Patch_GenSpawn_ABLinkCancelsPlans.RotationPinned = false;
            upDef.randomizeRotationOnSpawn = true;
            Building_ABStairs2 unpinned, orphan = null, second = null;
            bool refusedClean, adopted = false, secondRefused = false, secondRetried = false;
            Rand.PushState(PinSeed);
            try
            {
                unpinned = Link("AB2_StairsDown", At(47, Surface));
                refusedClean = unpinned != null && !Linked(unpinned)
                    && unpinned.GetInspectString().Contains("facing the wrong way")
                    && !unpinnedNorth.Cells.Any(x => x.GetThingList(map).Any(t => t is Building_ABStairs2))
                    && unpinnedWalls.All(w => w.Spawned && !w.Destroyed);
                c.Check("without the rotation pin: a rolling far end is refused before anything is touched - not "
                    + "connected with the reason, no far end, walls intact", refusedClean,
                    new { inspect = unpinned?.GetInspectString(), walls = unpinnedWalls.Count(w => w.Spawned) });

                orphan = LoneEnd("AB2_StairsUp", At(47, Basement));
                adopted = (bool)retry.Invoke(unpinned, new object[] { map }) && Linked(unpinned) && Far(unpinned) == orphan;
                c.Check("pin still off, def still rolling: Retry adopts a matching orphan on the far landing",
                    adopted && unpinnedWalls.All(w => w.Spawned && !w.Destroyed),
                    new { linked = Linked(unpinned), far = Far(unpinned)?.ToString(), inspect = unpinned.GetInspectString() });

                second = Link("AB2_StairsDown", At(59, Surface));
                secondRefused = second != null && !Linked(second);
                Patch_GenSpawn_ABLinkCancelsPlans.RotationPinned = wasPinned;
                secondRetried = (bool)retry.Invoke(second, new object[] { map }) && Linked(second)
                    && Far(second).Rotation == Rot4.North && upDef.randomizeRotationOnSpawn;
                c.Check("def still rolling: refused without the pin, then Retry with only the pin back connects North",
                    secondRefused && secondRetried, new { secondRefused, far = Far(second)?.Rotation.ToStringHuman() });
            }
            finally
            {
                Rand.PopState();
                upDef.randomizeRotationOnSpawn = upRolled;
                Patch_GenSpawn_ABLinkCancelsPlans.RotationPinned = wasPinned;
            }
            var spawned = Link("AB2_StairsDown", At(20, Surface));
            c.Check("spawned over the far wall blueprint: unconnected, and the plan is not cancelled",
                !Linked(spawned) && At(20, Basement).GetThingList(map).Any(t => t is Blueprint));
            var builder = SpawnBuilder(c, At(84, Surface, Z + 3));
            var frame = SuppliedFrame(At(86, Surface), "AB2_StairsDown");
            WallPlan(At(86, Basement, Z + 1));
            var before = ABLinkLanding.RefusedCompletions;
            frame.CompleteConstruction(builder);
            c.Check("a wall plan put on the landing after placement: completion is refused and the frame forbidden",
                ABLinkLanding.RefusedCompletions == before + 1 && frame.Spawned && frame.IsForbidden(Faction.OfPlayer));
            var nearFrame = SuppliedFrame(At(92, Surface), "AB2_StairsDown");
            WallPlan(At(91, Basement, Z));
            before = ABLinkLanding.RefusedCompletions;
            nearFrame.CompleteConstruction(builder);
            c.Check("a wall plan put beside the landing after placement: completion is not refused (no apron)",
                ABLinkLanding.RefusedCompletions == before && Linked(LinkAt(At(92, Surface))));
        });
    }

    protected override void Verify(Context c)
    {
        c.Event("reasons", _reasons);
        c.Check("screenshots taken", Shots.Count == 1, new { shots = Shots });
    }
}

/// <summary>
/// A sealed directional link still lands arrivals at the mouth. This lets a pawn dig
/// or deconstruct an adjacent obstruction and lets two arrivals use the footprint
/// even if the first pawn stays on the mouth.
/// </summary>
public sealed class LandingFallback : LandingCase
{
    public override string Id => "landing.fallback";

    public override string Intent => "No exit outside the far footprint: land on the footprint, never across a wall, no loop";

    private static LandingFallback s_active;
    private Harmony _jobs;
    private readonly Dictionary<Pawn, int> _band = new Dictionary<Pawn, int>();
    private readonly List<(Pawn pawn, IntVec3 at, string phase)> _landings = new List<(Pawn, IntVec3, string)>();
    private readonly Dictionary<string, int> _ends = new Dictionary<string, int>();
    private readonly List<Pawn> _pawns = new List<Pawn>();
    private string _phase = "";
    private int _t0;

    private Building_ABStairs2 _walled, _sealed, _pair;
    private CellRect _walledFoot, _sealedFoot, _pairFoot;
    private IntVec3 _sealedMouth, _sealedRock;
    private readonly List<IntVec3> _beyond = new List<IntVec3>();
    private Thing _frontWall;
    private Pawn _builder, _miner, _a, _b;
    private bool _shotMouth;

    public static void EndPrefix(Pawn_JobTracker __instance, JobCondition condition)
    {
        var self = s_active;
        var job = __instance.curJob;
        var pawn = AccessTools.Field(typeof(Pawn_JobTracker), "pawn").GetValue(__instance) as Pawn;
        if (self == null || job == null || pawn == null || !self._pawns.Contains(pawn))
        {
            return;
        }
        var key = self._phase + "|" + pawn.LabelShort + "|" + job.def.defName + "|" + condition;
        self._ends[key] = (self._ends.TryGetValue(key, out var n) ? n : 0) + 1;
    }

    private bool GotoSucceeded(string phase, Pawn pawn) =>
        _ends.TryGetValue(phase + "|" + pawn.LabelShort + "|" + JobDefOf.Goto.defName + "|" + JobCondition.Succeeded, out var n) && n > 0;

    private int Ends(string phase, string jobDef, JobCondition condition) =>
        _ends.Where(kv => kv.Key.StartsWith(phase + "|") && kv.Key.EndsWith("|" + jobDef + "|" + condition)).Sum(kv => kv.Value);

    private Pawn Colonist(Context c, IntVec3 at, WorkTypeDef work)
    {
        for (var i = 0; i < 40; i++)
        {
            var p = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer,
                forceGenerateNewPawn: true, canGeneratePawnRelations: false));
            if (work != null && p.WorkTypeIsDisabled(work))
            {
                Find.WorldPawns.PassToWorld(p, PawnDiscardDecideMode.Discard);
                continue;
            }
            GenSpawn.Spawn(p, at, c.Map);
            p.workSettings.EnableAndInitialize();
            foreach (var w in DefDatabase<WorkTypeDef>.AllDefs)
            {
                if (!p.WorkTypeIsDisabled(w))
                {
                    p.workSettings.SetPriority(w, 0);
                }
            }
            if (work != null)
            {
                p.skills.GetSkill(work == WorkTypeDefOf.Mining ? SkillDefOf.Mining : SkillDefOf.Construction).Level = 12;
            }
            _pawns.Add(p);
            return p;
        }
        throw new Unsupported("no colonist able to do " + work?.defName);
    }

    private static Building_ABStairs2 FarOf(Building_ABStairs2 near) =>
        near.Counterparts.FirstOrDefault(x => x != null && x.Spawned);

    /// <summary>Refill the carved apron around a far end with natural rock, as an apron-less landing would be.</summary>
    private void Seal(CellRect foot)
    {
        foreach (var cell in foot.ExpandedBy(1).ClipInsideMap(Map).Cells.Where(x => !foot.Contains(x)))
        {
            ClearCell(cell);
            GenSpawn.Spawn(Ctx.Def<ThingDef>("Granite"), cell, Map);
            Map.fogGrid.Unfog(cell);
        }
    }

    private void Track()
    {
        foreach (var p in _pawns)
        {
            int band = ABBands.BandOf(Map, p.Position);
            if (_band.TryGetValue(p, out var was) && was != band)
            {
                _landings.Add((p, p.Position, _phase));
                if (!_shotMouth && _phase == "sealed" && p == _miner && p.Position == _sealedMouth)
                {
                    _shotMouth = true;
                    Speed(TimeSpeed.Paused);
                    View(_sealedMouth, 4f, false);
                    Shot("fallback-03-pawn-landed-on-the-mouth");
                }
            }
            _band[p] = band;
        }
    }

    private List<string> LandingsOf(string phase) =>
        _landings.Where(l => l.phase == phase).Select(l => l.pawn.LabelShort + " at " + l.at).ToList();

    protected override void Arrange(Context c)
    {
        var map = c.Map;
        SurfacePlot(14, 90);
        BasementRock(14, 90);
        ABBands.CompOf(map).Open(0);

        // 1. Today's apron, then the player walls the far end in: walls on the carved ring, and open space beyond them
        // (near the anchor) that no path from the footprint reaches.
        _walled = Link("AB2_StairsDown", At(30, Surface));
        var wFar = FarOf(_walled);
        _walledFoot = wFar.OccupiedRect();
        ABLinkApproach.TryGet(wFar, out ABApproach wa);
        foreach (var cell in _walledFoot.ExpandedBy(1).Cells.Where(x => !_walledFoot.Contains(x)))
        {
            ClearCell(cell);
            var wall = Build("Wall", cell, "BlocksGranite", Faction.OfPlayer);
            if (cell == wa.outside)
            {
                _frontWall = wall;
            }
        }
        foreach (var cell in _walledFoot.ExpandedBy(3).Cells.Where(x => !_walledFoot.ExpandedBy(1).Contains(x)))
        {
            ClearCell(cell);
            map.fogGrid.Unfog(cell);
            _beyond.Add(cell);
        }

        // 2. A far end sealed in rock, as a forced spawn with no apron leaves it.
        _sealed = Link("AB2_LadderDown", At(50, Surface));
        var sFar = FarOf(_sealed);
        _sealedFoot = sFar.OccupiedRect();
        Seal(_sealedFoot);
        ABLinkApproach.TryGet(sFar, out ABApproach sa);
        _sealedMouth = sa.mouth;
        _sealedRock = sa.outside;

        // 3. Two pawns arriving at once on a sealed stairs far end.
        _pair = Link("AB2_StairsDown", At(70, Surface));
        _pairFoot = FarOf(_pair).OccupiedRect();
        Seal(_pairFoot);
        map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();

        _builder = Colonist(c, At(30, Surface, Z + 4), WorkTypeDefOf.Construction);
        _miner = Colonist(c, At(50, Surface, Z + 4), WorkTypeDefOf.Mining);
        _a = Colonist(c, At(69, Surface, Z + 4), null);
        _b = Colonist(c, At(71, Surface, Z + 4), null);
        c.Event("setup", new { walledFoot = _walledFoot.ToString(), frontWall = _frontWall?.Position.ToString(),
            beyond = _beyond.Count, sealedFoot = _sealedFoot.ToString(), mouth = _sealedMouth.ToString(),
            rock = _sealedRock.ToString(), pairFoot = _pairFoot.ToString() });
        c.Check("setup: the walled front has a wall in front of the opening and open space beyond the walls",
            _frontWall != null && _beyond.All(x => x.Standable(map)));
        c.Check("setup: the sealed far ends have no standable cell around them",
            _sealedFoot.ExpandedBy(1).Cells.Concat(_pairFoot.ExpandedBy(1).Cells)
                .Where(x => !_sealedFoot.Contains(x) && !_pairFoot.Contains(x)).All(x => !x.Standable(map)));

        s_active = this;
        _jobs = new Harmony("aasb.test.landing-fallback");
        _jobs.Patch(AccessTools.Method(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.EndCurrentJob)),
            prefix: new HarmonyMethod(typeof(LandingFallback), nameof(EndPrefix)));

        Do(() => View(_walledFoot.CenterCell, 5f));
        Do(() => Shot("fallback-01-walled-front-before"));

        // Phase 1: deconstruct the wall in front of the opening.
        Do(() =>
        {
            _phase = "walled";
            map.designationManager.AddDesignation(new Designation(_frontWall, DesignationDefOf.Deconstruct));
            _builder.workSettings.SetPriority(WorkTypeDefOf.Construction, 1);
            _t0 = Find.TickManager.TicksGame;
            Speed(TimeSpeed.Fast);
        });
        Until("walled", () => { Track(); return _frontWall.Destroyed || Find.TickManager.TicksGame - _t0 > 6000; }, 9000);
        Do(() =>
        {
            Speed(TimeSpeed.Paused);
            _builder.workSettings.SetPriority(WorkTypeDefOf.Construction, 0);
            View(_walledFoot.CenterCell, 5f);
        });
        Do(() => Shot("fallback-02-walled-front-after"));
        Do(() =>
        {
            var landed = _landings.Where(l => l.phase == "walled" && l.pawn == _builder).ToList();
            c.Check("walled front: the wall in front of the opening is deconstructed", _frontWall.Destroyed,
                new { landings = LandingsOf("walled"), ends = _ends });
            c.Check("walled front: the builder landed on the far footprint", landed.Count > 0
                && landed.All(l => _walledFoot.Contains(l.at)), new { landings = LandingsOf("walled") });
            c.Check("walled front: never set down beyond the wall (Landing Safety)",
                !_landings.Any(l => _beyond.Contains(l.at)), new { landings = LandingsOf("walled") });
            c.Check("walled front: no job ended Incompletable (the old loop)",
                _ends.Where(kv => kv.Key.StartsWith("walled|") && kv.Key.EndsWith("|Incompletable")).Sum(kv => kv.Value) == 0,
                new { ends = _ends });
        });

        // Phase 2: a pawn sent to mine the rock in front of a sealed ladder lands on the mouth and mines it from there.
        Do(() =>
        {
            _phase = "sealed";
            ABBandView.SetBand(map, 0, false);
            map.designationManager.AddDesignation(new Designation(_sealedRock, DesignationDefOf.Mine));
            _miner.workSettings.SetPriority(WorkTypeDefOf.Mining, 1);
            _t0 = Find.TickManager.TicksGame;
            Speed(TimeSpeed.Fast);
        });
        Until("sealed", () =>
        {
            Track();
            if (_shotMouth && Find.TickManager.Paused && Shots.Contains("fallback-03-pawn-landed-on-the-mouth"))
            {
                Speed(TimeSpeed.Fast);
            }
            return !(_sealedRock.GetEdifice(map) is Mineable) || Find.TickManager.TicksGame - _t0 > 6000;
        }, 12000);
        Do(() =>
        {
            Speed(TimeSpeed.Paused);
            _miner.workSettings.SetPriority(WorkTypeDefOf.Mining, 0);
            var landed = _landings.Where(l => l.phase == "sealed" && l.pawn == _miner).ToList();
            c.Check("sealed: the miner landed on the mouth", landed.Count > 0 && landed[0].at == _sealedMouth,
                new { landings = LandingsOf("sealed"), mouth = _sealedMouth.ToString() });
            c.Check("sealed: it mined the adjacent rock from there", !(_sealedRock.GetEdifice(map) is Mineable)
                && Ends("sealed", "Mine", JobCondition.Succeeded) >= 1, new { ends = _ends });
            c.Check("sealed: no job ended Incompletable",
                _ends.Where(kv => kv.Key.StartsWith("sealed|") && kv.Key.EndsWith("|Incompletable")).Sum(kv => kv.Value) == 0,
                new { ends = _ends });
        });

        // Phase 3: two arrivals at a sealed stairs far end with no free exit. A is sent to the mouth and held there
        // (drafted) once it lands; then B crosses to the same mouth and walks to another footprint cell.
        var pairFar = FarOf(_pair);
        ABLinkApproach.TryGet(pairFar, out ABApproach pa);
        var pairMouth = pa.mouth;
        var pairOther = _pairFoot.Cells.First(x => x != pairMouth);
        Do(() =>
        {
            _phase = "pair";
            _a.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Goto, pairMouth));
            _t0 = Find.TickManager.TicksGame;
            Speed(TimeSpeed.Fast);
        });
        Until("pair-a", () =>
        {
            Track();
            return (_a.Position == pairMouth && _a.CurJobDef != JobDefOf.Goto) || Find.TickManager.TicksGame - _t0 > 3000;
        }, 9000);
        Do(() =>
        {
            _a.drafter.Drafted = true;
            _b.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Goto, pairOther));
            _t0 = Find.TickManager.TicksGame;
        });
        // Both Goto orders must have finished (succeeded) before the return orders replace them (review).
        Until("pair-b", () =>
        {
            Track();
            return (GotoSucceeded("pair", _a) && GotoSucceeded("pair", _b)) || Find.TickManager.TicksGame - _t0 > 3000;
        }, 9000);
        Do(() => { Speed(TimeSpeed.Paused); View(pairFar.Position, 4f); });
        Do(() => Shot("fallback-04-two-arrivals"));
        Do(() =>
        {
            var firstA = _landings.FirstOrDefault(l => l.phase == "pair" && l.pawn == _a);
            var firstB = _landings.FirstOrDefault(l => l.phase == "pair" && l.pawn == _b);
            c.Check("two arrivals: A's first arrival was on the mouth", firstA.pawn == _a && firstA.at == pairMouth,
                new { a = firstA.pawn == null ? "none" : firstA.at.ToString(), mouth = pairMouth.ToString() });
            c.Check("two arrivals: A was held on the mouth while B crossed", _a.Position == pairMouth && _a.Drafted,
                new { a = _a.Position.ToString() });
            c.Check("two arrivals: B's first arrival was also on the mouth",
                firstB.pawn == _b && firstB.at == pairMouth,
                new { b = firstB.pawn == null ? "none" : firstB.at.ToString(), mouth = pairMouth.ToString() });
            c.Check("two arrivals: both Goto orders succeeded before the return orders",
                GotoSucceeded("pair", _a) && GotoSucceeded("pair", _b) && _b.Position == pairOther,
                new { b = _b.Position.ToString(), target = pairOther.ToString(), ends = _ends });
            c.Check("two arrivals: no job ended Incompletable",
                _ends.Where(kv => kv.Key.StartsWith("pair|") && kv.Key.EndsWith("|Incompletable")).Sum(kv => kv.Value) == 0,
                new { ends = _ends });
            _a.drafter.Drafted = false;
            _phase = "home";
            _a.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Goto, At(69, Surface, Z + 4)));
            _b.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Goto, At(71, Surface, Z + 4)));
            _builder.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Goto, At(30, Surface, Z + 4)));
            _miner.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Goto, At(50, Surface, Z + 4)));
            _t0 = Find.TickManager.TicksGame;
            Speed(TimeSpeed.Fast);
        });
        Until("home", () =>
        {
            Track();
            return _pawns.All(p => ABBands.BandOf(map, p.Position) == 1 && p.CurJobDef != JobDefOf.Goto)
                || Find.TickManager.TicksGame - _t0 > 4000;
        }, 9000);
        Do(() =>
        {
            Speed(TimeSpeed.Paused);
            c.Check("everyone came back up through the links", _pawns.All(p => ABBands.BandOf(map, p.Position) == 1),
                new { pawns = _pawns.Select(p => p.LabelShort + " at " + p.Position).ToList() });
        });
    }

    protected override void Verify(Context c)
    {
        c.Event("landings", _landings.Select(l => l.phase + ": " + l.pawn.LabelShort + " at " + l.at).ToList());
        c.Event("job-ends", _ends);
        _jobs?.UnpatchAll("aasb.test.landing-fallback");
        s_active = null;
        c.Check("screenshots taken", Shots.Count == 4, new { shots = Shots });
    }
}

/// <summary>Issue #69: the opening is the first far cell, even with a pawn on it and a wall to walk around.</summary>
public sealed class LandingDetour : LandingCase
{
    public override string Id => "landing.detour";
    public override string Intent => "Cross occupied mouths at the planned cell, then walk around a wall to the ordered goal.";

    private readonly Dictionary<Pawn, (IntVec3 position, int tick)> _firstArrival = new();
    private readonly Dictionary<Pawn, int> _crossingStarted = new();
    private static LandingDetour active;
    private bool? _priorAnimation;
    private Harmony _arrivalPatch;

    public static void ObserveCrossing(Pawn pawn)
    {
        if (active?._firstArrival.ContainsKey(pawn) == true)
            active._crossingStarted.TryAdd(pawn, Find.TickManager.TicksGame);
    }

    // Observe the physical landing before the pather resumes moving.
    public static void ObserveLanding(Pawn p)
    {
        if (active?._firstArrival.TryGetValue(p, out var first) != true || first.position.IsValid
            || ABBands.BandOf(p.Map, p.Position) != 0)
            return;

        active._firstArrival[p] = (p.Position, Find.TickManager.TicksGame);
    }

    private Pawn DraftedAt(Context c, string name, IntVec3 spawn, IntVec3 position)
    {
        Pawn pawn = c.SpawnPawn(name, "Colonist", spawn, Faction.OfPlayer);
        pawn.drafter.Drafted = true;
        pawn.Position = position;
        pawn.Notify_Teleported();
        return pawn;
    }

    protected override void Arrange(Context c)
    {
        _priorAnimation = ABMod.Settings.transitAnim;
        active = this;
        _arrivalPatch = new Harmony("aasb.test.landing-detour");
        _arrivalPatch.Patch(AccessTools.Method(typeof(ABWormholePather), "CarryNative"),
            prefix: new HarmonyMethod(typeof(LandingDetour), nameof(ObserveCrossing)));
        _arrivalPatch.Patch(AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABStairAnim"), "NotifyCarried"),
            prefix: new HarmonyMethod(typeof(LandingDetour), nameof(ObserveLanding)));

        SurfacePlot(20, 90);
        BasementRoom(20, 90);
        foreach (var (def, x, animated, expectedTicks, capture) in new[]
        {
            ("AB2_LadderDown", 34, true, 110, false),
            ("AB2_StairsDown", 57, true, 90, true),
            ("AB2_StairsDown", 80, false, 0, false)
        })
        {
            string label = def + (animated ? " (animated)" : " (instant)");
            var near = Link(def, At(x, Surface));
            var far = near.Counterparts.Single();
            ABLinkApproach.TryGet(near, out ABApproach entry);
            ABLinkApproach.TryGet(far, out ABApproach exit);
            IntVec3 mouth = exit.mouth;
            IntVec3 outside = exit.outside;
            IntVec3 outward = exit.outward;
            IntVec3 side = new IntVec3(outward.z, 0, outward.x);
            var wall = Enumerable.Range(-2, 5).Select(i => outside + side * i)
                .Select(cell => Build("Wall", cell, "BlocksGranite", Faction.OfPlayer)).ToArray();
            IntVec3 goal = outside + outward;
            var walker = DraftedAt(c, label + "-walker", entry.outside + entry.outward, entry.mouth);
            var blockers = far.OccupiedRect().Cells.Select(cell =>
                DraftedAt(c, label + "-blocker-" + cell, cell - outward * 3, cell)).ToArray();
            var job = JobMaker.MakeJob(JobDefOf.Goto, goal);
            bool tookDetour = false;

            Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
            Do(() =>
            {
                ABMod.Settings.transitAnim = animated;
                c.Check(label + " fixture: occupied mouth, intact wall and reachable detour",
                    blockers.All(p => far.OccupiedRect().Contains(p.Position))
                    && mouth.GetFirstPawn(Map) != null && !PawnUtility.ShouldCollideWithPawns(walker) && wall.All(t => !t.Position.Walkable(Map))
                    && goal.Standable(Map) && Map.reachability.CanReach(mouth, goal, PathEndMode.OnCell,
                        TraverseParms.For(walker, Danger.Deadly)));
                if (capture)
                {
                    View(mouth, 6f);
                    StartVideo("stairs-detour", 3);
                }
                _firstArrival[walker] = (IntVec3.Invalid, -1);
                c.Check(label + " Goto accepted", walker.jobs.TryTakeOrderedJob(job));
                Speed(TimeSpeed.Normal);
            });
            Until(label + " crosses", () => _firstArrival[walker].position.IsValid, 900);
            Do(() =>
            {
                var first = _firstArrival[walker];
                int elapsed = _crossingStarted.TryGetValue(walker, out int startTick) ? first.tick - startTick : -1;
                c.Check(label + " crossed on schedule with the mouth still occupied",
                    elapsed == expectedTicks && blockers.Any(p => p.Position == mouth) && walker.CurJob == job,
                    new { expectedTicks, elapsed, startTick, arrivalTick = first.tick, jobRetained = walker.CurJob == job });
                c.Check(label + " first far position is the planned mouth", first.position == mouth,
                    new { mouth = mouth.ToString(), arrival = first.position.ToString(), goal = goal.ToString() });
                if (capture)
                {
                    Speed(TimeSpeed.Paused);
                    Shot("stairs-arrival-at-occupied-mouth");
                }
            });
            Do(() => Speed(TimeSpeed.Normal));
            Until(label + " walks around the wall", () =>
            {
                IntVec3 offset = walker.Position - outside;
                tookDetour |= ABBands.BandOf(Map, walker.Position) == 0
                    && Math.Abs(offset.x * side.x + offset.z * side.z) > 2;
                return walker.Position == goal && walker.CurJob != job;
            }, 1800);
            Do(() =>
            {
                c.Check(label + " reached the original target via the detour while the wall stayed intact",
                    walker.Position == goal && tookDetour && wall.All(t => t.Spawned && !t.Position.Walkable(Map)));
                if (capture)
                {
                    StopVideo();
                    Speed(TimeSpeed.Paused);
                    Shot("stairs-detour-complete");
                }
            });
        }
    }

    public override void Teardown(Context c)
    {
        _arrivalPatch?.UnpatchAll(_arrivalPatch.Id);
        active = null;
        if (_priorAnimation.HasValue)
            ABMod.Settings.transitAnim = _priorAnimation.Value;
        base.Teardown(c);
    }
}

public sealed class LandingPawnBlocker : LandingCase
{
    public override string Id => "landing.pawn-blocker";
    public override string Intent => "A vanilla pawn collision holds the only stair crossing until the planned mouth clears.";

    private static LandingPawnBlocker active;
    private readonly HashSet<Pawn_MindState> _combatStates = new();
    private Harmony _harmony;
    private bool? _priorAnimation;
    private Pawn _walker;
    private IntVec3 _firstFar;
    private int _started, _arrived, _attempts;

    // Controlled combat state for two friendly pawns with colliding jobs. The game's
    // real movement predicate decides whether they block each other.
    public static void MaintainCombatState(Pawn_MindState __instance)
    {
        if (active?._combatStates.Contains(__instance) == true)
            __instance.anyCloseHostilesRecently = true;
    }

    public static void ObserveCrossing(Pawn pawn)
    {
        if (active == null || pawn != active._walker)
            return;
        if (active._attempts++ == 0)
            active._started = GenTicks.TicksGame;
    }

    public static void ObserveLanding(Pawn p)
    {
        if (active == null || p != active._walker || active._firstFar.IsValid
            || ABBands.BandOf(p.Map, p.Position) != Basement)
            return;

        active._firstFar = p.Position;
        active._arrived = GenTicks.TicksGame;
    }

    protected override void Arrange(Context c)
    {
        _priorAnimation = ABMod.Settings.transitAnim;
        active = this;
        _harmony = new Harmony("aasb.test.landing-pawn-blocker");
        _harmony.Patch(AccessTools.Method(typeof(Pawn_MindState), "MindStateTickInterval"),
            postfix: new HarmonyMethod(typeof(LandingPawnBlocker), nameof(MaintainCombatState)));
        _harmony.Patch(AccessTools.Method(typeof(ABWormholePather), "CarryNative"),
            prefix: new HarmonyMethod(typeof(LandingPawnBlocker), nameof(ObserveCrossing)));
        _harmony.Patch(AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABStairAnim"), "NotifyCarried"),
            prefix: new HarmonyMethod(typeof(LandingPawnBlocker), nameof(ObserveLanding)));
        var vanillaCollision = AccessTools.Method(typeof(Pawn_PathFollower), "WillCollideWithPawnAt");

        SurfacePlot(22, 65);
        BasementRoom(22, 65);
        var stairs = Link("AB2_StairsDown", At(42, Surface));
        ABLinkApproach.TryGet(stairs, out ABApproach near);
        ABLinkApproach.TryGet(stairs.Counterparts.Single(), out ABApproach far);
        IntVec3 entry = near.mouth;
        IntVec3 exit = far.mouth;
        IntVec3 start = near.outside + near.outward * 2;
        IntVec3 goal = far.outside + far.outward * 2;
        IntVec3 clear = exit + new IntVec3(4, 0, 0);
        var walker = c.SpawnPawn("collision-walker", "Colonist", start, Faction.OfPlayer);
        var blocker = c.SpawnPawn("collision-blocker", "Colonist", clear, Faction.OfPlayer);
        walker.drafter.Drafted = blocker.drafter.Drafted = true;
        Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();

        bool VanillaBlocks() => (bool)vanillaCollision.Invoke(walker.pather, new object[] { exit, false, false });
        void MoveBlocker(IntVec3 cell) => blocker.Position = cell;
        foreach (bool animated in new[] { true, false })
        {
            string label = animated ? "animated" : "instant";
            int readyTickOffset = animated ? 90 : 0;
            var job = JobMaker.MakeJob(JobDefOf.Goto, goal);
            job.collideWithPawns = true;
            int released = -1;
            bool heldThroughout = true;
            PawnPath route = null;
            int heldCursor = -1;
            Do(() =>
            {
                walker.Position = entry;
                walker.Notify_Teleported();
                MoveBlocker(animated ? clear : exit);
                var wait = JobMaker.MakeJob(JobDefOf.Wait);
                wait.collideWithPawns = true;
                blocker.jobs.StartJob(wait, JobCondition.InterruptForced);
                _combatStates.Add(walker.mindState);
                _combatStates.Add(blocker.mindState);
                MaintainCombatState(walker.mindState);
                MaintainCombatState(blocker.mindState);
                _walker = walker;
                _firstFar = IntVec3.Invalid;
                _started = _arrived = -1;
                _attempts = 0;
                ABMod.Settings.transitAnim = animated;
                c.Check(label + ": the goal is reachable through the only stair pair",
                    entry.WalkableBy(Map, walker) && exit.WalkableBy(Map, walker) && goal.Standable(Map)
                    && Map.reachability.CanReach(entry, goal, PathEndMode.OnCell, TraverseParms.For(walker, Danger.Deadly)),
                    new { entry = entry.ToString(), exit = exit.ToString(), goal = goal.ToString() });
                c.Check(label + ": order accepted at the entry", walker.jobs.TryTakeOrderedJob(job));
                c.Check(label + ": vanilla movement sees the expected initial exit",
                    VanillaBlocks() == !animated && exit.WalkableBy(Map, walker)
                    && !walker.HostileTo(blocker));
                Speed(TimeSpeed.Normal);
            });
            Until(label + ": crossing attempt started", () => _started >= 0, 900);
            Do(() =>
            {
                if (animated)
                {
                    c.Check("animated: blocker arrives after the hold began",
                        ABWormholePather.IsCrossing(walker) && c.Tick < _started + readyTickOffset && !VanillaBlocks());
                    MoveBlocker(exit);
                }
                route = walker.pather.curPath;
                heldCursor = route?.NodesConsumedCount ?? -1;
                c.Check(label + ": occupant is a genuine vanilla blocker", blocker.Position == exit && VanillaBlocks(),
                    new { walkerJob = walker.CurJobDef?.defName, blockerJob = blocker.CurJobDef?.defName,
                        walkerCombat = PawnUtility.ShouldCollideWithPawns(walker), blockerCombat = PawnUtility.ShouldCollideWithPawns(blocker) });
            });
            Until(label + ": blocker outlasts the old timeout", () =>
            {
                heldThroughout &= VanillaBlocks() && walker.CurJob == job && walker.Position == entry
                    && ABWormholePather.IsCrossing(walker) && walker.pather.Moving
                    && route != null && ReferenceEquals(route, walker.pather.curPath)
                    && route.NodesConsumedCount == heldCursor && walker.pather.nextCell == entry
                    && walker.pather.curPathRequest == null && !_firstFar.IsValid;
                return c.Tick >= _started + readyTickOffset + 60;
            }, 900);
            Do(() =>
            {
                c.Check(label + ": held past 30 ticks with one crossing attempt and the same order",
                    heldThroughout && _attempts == 1 && VanillaBlocks() && c.Tick >= _started + readyTickOffset + 60,
                    new { started = _started, readyTickOffset, waitedUntil = c.Tick, attempts = _attempts });
                MoveBlocker(clear);
                released = c.Tick;
                c.Check(label + ": moving the blocker clears vanilla collision", !VanillaBlocks());
            });
            Until(label + ": original Goto walks to the far goal", () => walker.Position == goal && walker.CurJob != job, 1500);
            Do(() =>
            {
                c.Check(label + ": first far position is the planned mouth at release",
                    _firstFar == exit && _arrived == released + 1 && _attempts == 1,
                    new { firstFar = _firstFar.ToString(), exit = exit.ToString(), released, arrived = _arrived, attempts = _attempts });
                c.Check(label + ": original Goto got to the far goal", walker.Position == goal && walker.CurJob != job);
                _combatStates.Clear();
                walker.mindState.anyCloseHostilesRecently = false;
                blocker.mindState.anyCloseHostilesRecently = false;
            });
        }

        // A moved target makes the blocked pawn look for another way, once per move.
        IntVec3 movedGoal = goal + IntVec3.East * 2;
        Thing target = null;
        Job chase = null;
        int movedAt = 0;
        Do(() =>
        {
            target = GenSpawn.Spawn(ThingDefOf.Steel, goal, Map);
            walker.Position = entry;
            walker.Notify_Teleported();
            MoveBlocker(exit);
            _combatStates.Add(walker.mindState);
            _combatStates.Add(blocker.mindState);
            MaintainCombatState(walker.mindState);
            MaintainCombatState(blocker.mindState);
            _firstFar = IntVec3.Invalid;
            _attempts = 0;
            chase = JobMaker.MakeJob(JobDefOf.Goto, target);
            chase.collideWithPawns = true;
            c.Check("moved target: order accepted at the entry", walker.jobs.TryTakeOrderedJob(chase));
        });
        Until("moved target: blocked crossing holds", () => ABWormholePather.IsCrossing(walker), 900);
        Do(() =>
        {
            c.Check("moved target: one attempt before the move", _attempts == 1 && VanillaBlocks());
            target.Position = movedGoal;
            movedAt = c.Tick;
        });
        Until("moved target: past two vanilla path checks", () => c.Tick >= movedAt + 90, 900);
        Do(() =>
        {
            c.Check("moved target: the blocked pawn replanned once and kept its order",
                _attempts == 2 && walker.CurJob == chase && walker.Position == entry && !_firstFar.IsValid,
                new { attempts = _attempts, position = walker.Position.ToString() });
            MoveBlocker(clear);
        });
        Until("moved target: order finishes", () => walker.CurJob != chase, 1500);
        Do(() =>
        {
            c.Check("moved target: reached where the target went", walker.Position == movedGoal && _attempts == 2,
                new { position = walker.Position.ToString(), attempts = _attempts });
        });

        // With a second stair close by, vanilla's path search goes around the blocker.
        Job order = null;
        IntVec3 secondExit = IntVec3.Invalid;
        Do(() =>
        {
            var second = Link("AB2_StairsDown", At(38, Surface));
            ABLinkApproach.TryGet(second.Counterparts.Single(), out ABApproach landing);
            secondExit = landing.mouth;
            Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
            walker.Position = entry;
            walker.Notify_Teleported();
            MoveBlocker(clear);
            ABMod.Settings.transitAnim = true;
            _firstFar = IntVec3.Invalid;
            _attempts = 0;
            order = JobMaker.MakeJob(JobDefOf.Goto, goal);
            order.collideWithPawns = true;
            c.Check("second stair: order accepted at the entry", walker.jobs.TryTakeOrderedJob(order));
        });
        Until("second stair: crossing attempt started", () => _attempts == 1, 900);
        Do(() =>
        {
            MoveBlocker(exit);
            c.Check("second stair: the pawn planned the first stair and its exit is blocked",
                walker.Position == entry && VanillaBlocks());
        });
        Until("second stair: order finishes", () => walker.CurJob != order, 1500);
        Do(() =>
        {
            c.Check("second stair: the pawn went around by it", walker.Position == goal && _firstFar == secondExit
                && _attempts == 2 && blocker.Position == exit,
                new { position = walker.Position.ToString(), firstFar = _firstFar.ToString(), secondExit = secondExit.ToString(), attempts = _attempts });
            _combatStates.Clear();
            walker.mindState.anyCloseHostilesRecently = false;
            blocker.mindState.anyCloseHostilesRecently = false;
        });
    }

    public override void Teardown(Context c)
    {
        _harmony?.UnpatchAll(_harmony.Id);
        active = null;
        if (_priorAnimation.HasValue)
            ABMod.Settings.transitAnim = _priorAnimation.Value;
        base.Teardown(c);
    }
}

public class LandingOpposedCollision : LandingCase
{
    public override string Id => "landing.opposed-collision";
    public override string Intent => "Two friendly pawns with mutually colliding Goto orders pass through the only connector.";

    protected virtual bool ExerciseHandoff => false;
    protected virtual bool ExerciseTouch => false;
    protected virtual bool ExerciseMovingTargets => false;

    private sealed class Traveler
    {
        public string Name;
        public Pawn Pawn;
        public IntVec3 Mouth, Exit, Goal, Step, Landing;
        public int JobId = -1, Walks, Carries, Holds;
        public JobCondition Result;
        public IntVec3 EndPosition;
    }

    private static LandingOpposedCollision _active;
    private static readonly MethodInfo VanillaCollision =
        AccessTools.Method(typeof(Pawn_PathFollower), "WillCollideWithPawnAt");

    private readonly Traveler[] _pair = { new() { Name = "opposed-collision-down" }, new() { Name = "opposed-collision-up" } };
    private Harmony _harmony;
    private bool _priorAnimation, _collision, _blockedLanding;
    private Traveler _preferred, _other;
    private int _reloadTick;

    private Traveler FindTraveler(Pawn pawn) => _pair.FirstOrDefault(t => t.Pawn == pawn);
    private static bool Blocks(Pawn pawn, IntVec3 cell) =>
        (bool)VanillaCollision.Invoke(pawn.pather, new object[] { cell, false, false });

    private static void CombatState(Pawn_MindState __instance)
    {
        if (_active?._pair.Any(t => t.Pawn?.mindState == __instance) == true)
            __instance.anyCloseHostilesRecently = true;
    }

    private static void BeforeWalk(Pawn ___pawn, out IntVec3 __state) => __state = ___pawn.Position;

    private static void AfterWalk(Pawn ___pawn, IntVec3 __state)
    {
        Traveler t = _active?.FindTraveler(___pawn);
        if (t == null || ___pawn.CurJob?.loadID != t.JobId || t.Carries != 0
            || __state != t.Mouth || ___pawn.Position == __state)
            return;

        t.Walks++;
        t.Step = ___pawn.Position;
        _active.Ctx.Event("opposed-yield-walk", new
        {
            pawn = t.Name, from = __state.ToString(), to = t.Step.ToString(), job = t.JobId,
            tick = GenTicks.TicksGame
        });
    }

    private static void OnCarryAttempt(Pawn pawn)
    {
        Traveler t = _active?.FindTraveler(pawn);
        if (t != null && pawn.CurJob?.loadID == t.JobId)
            t.Holds++;
    }

    private static void OnLanding(Pawn p)
    {
        Traveler t = _active?.FindTraveler(p);
        if (t == null || p.CurJob?.loadID != t.JobId)
            return;

        t.Carries++;
        t.Landing = p.Position;
        bool blocked = Blocks(p, t.Landing);
        _active._blockedLanding |= blocked;
        _active.Ctx.Event("opposed-landing", new
        {
            pawn = t.Name, cell = t.Landing.ToString(), job = t.JobId, blocked, tick = GenTicks.TicksGame
        });
    }

    private static void OnJobEnded(Pawn ___pawn, JobCondition condition)
    {
        Traveler t = _active?.FindTraveler(___pawn);
        if (t == null || ___pawn.CurJob?.loadID != t.JobId)
            return;

        t.Result = condition;
        t.EndPosition = ___pawn.Position;
    }

    protected override void Arrange(Context c)
    {
        _active = this;
        _priorAnimation = ABMod.Settings.transitAnim;
        _harmony = new Harmony("aasb.test." + Id);
        HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(LandingOpposedCollision), name);
        _harmony.Patch(AccessTools.Method(typeof(Pawn_MindState), "MindStateTickInterval"), postfix: Hook(nameof(CombatState)));
        _harmony.Patch(AccessTools.Method(typeof(Pawn_PathFollower), "TryEnterNextPathCell"),
            prefix: Hook(nameof(BeforeWalk)), postfix: Hook(nameof(AfterWalk)));
        _harmony.Patch(AccessTools.Method(typeof(ABWormholePather), "CarryNative"), prefix: Hook(nameof(OnCarryAttempt)));
        _harmony.Patch(AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABStairAnim"), "NotifyCarried"), prefix: Hook(nameof(OnLanding)));
        _harmony.Patch(AccessTools.Method(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.EndCurrentJob)),
            prefix: Hook(nameof(OnJobEnded)));

        SurfacePlot(22, 65);
        BasementRoom(22, 65);
        var stairs = Link("AB2_StairsDown", At(42, Surface));
        ABLinkApproach.TryGet(stairs, out ABApproach near);
        ABLinkApproach.TryGet(stairs.Counterparts.Single(), out ABApproach far);
        _pair[0].Mouth = _pair[1].Exit = near.mouth;
        _pair[1].Mouth = _pair[0].Exit = far.mouth;
        _pair[0].Goal = far.outside + far.outward * 2;
        _pair[1].Goal = near.outside + near.outward * 2;
        _pair[0].Pawn = c.SpawnPawn(_pair[0].Name, "Colonist", near.outside, Faction.OfPlayer);
        _pair[1].Pawn = c.SpawnPawn(_pair[1].Name, "Colonist", far.outside, Faction.OfPlayer);
        foreach (Traveler t in _pair)
            t.Pawn.drafter.Drafted = true;
        _preferred = _pair.OrderByDescending(t => t.Pawn.thingIDNumber).First();
        _other = _pair.Single(t => t != _preferred);
        Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();

        if (ExerciseHandoff)
        {
            IntVec3 delta = _other.Goal - _preferred.Mouth;
            IntVec3 replacement = _other.Goal + new IntVec3(Math.Sign(delta.z) * 3, 0, -Math.Sign(delta.x) * 3);
            Do(() => StartOrders(c, animated: false));
            Until("the preferred pawn starts its native local step before replacement", IsMovingAside, 450);
            Do(() =>
            {
                Pawn pawn = _preferred.Pawn;
                c.Check("replacement is issued during the temporary movement", IsMovingAside());
                c.Check("replacement order accepted", pawn.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Goto, replacement)));
            });
            Until("replacement finishes on its original floor and the other pawn crosses", () =>
                _preferred.Pawn.Position == replacement && _preferred.Pawn.CurJobDef != JobDefOf.Goto
                && _other.Result == JobCondition.Succeeded, 600);
            Do(() =>
            {
                c.Check("replacing a yield never resumes the discarded Goto",
                    _preferred.Carries == 0 && _preferred.Result == JobCondition.InterruptForced
                    && _preferred.Pawn.Position == replacement && !ABWormholePather.IsCrossing(_preferred.Pawn));
                StartOrders(c, animated: true);
            });
            Until("save with the local path moving and both pawns still at their mouths", IsMovingAside, 600);
            return;
        }

        if (ExerciseTouch)
        {
            ExerciseTouchArrival(c, far.outside);
            return;
        }

        if (ExerciseMovingTargets)
        {
            ExerciseMoving(c);
            return;
        }

        Do(() => View(_preferred.Mouth, 7f));
        foreach (bool animated in new[] { true, false })
        {
            string label = animated ? "animated" : "instant";
            Do(() =>
            {
                if (animated)
                    StartVideo("opposed-collision", 4);
                StartOrders(c, animated);
            });
            Until(label + " colliding orders finish", Finished, 600);
            Do(() =>
            {
                ConfirmFinished(c, label, _preferred);
                if (animated)
                    StopVideo();
            });
        }

        Do(() =>
        {
            RestrictEgress(c, _preferred, _other);
            StartOrders(c, animated: false);
        });
        Until("the other side yields when the preferred mouth has no safe bay", Finished, 600);
        Do(() => ConfirmFinished(c, "one-sided bay", _other));

        List<(IntVec3 cell, TerrainDef terrain)> reopened = null;
        int heldSince = 0;
        bool stayedHeld = true;
        Do(() =>
        {
            reopened = RestrictEgress(c, _other, _preferred);
            StartOrders(c, animated: false);
        });
        Until("both single-file mouths are held", () => _pair.All(t => ABWormholePather.IsCrossing(t.Pawn)), 300);
        Do(() => heldSince = c.Tick);
        Until("hard-blocked reciprocal holds wait", () =>
        {
            stayedHeld &= _pair.All(t => t.Pawn.Position == t.Mouth && t.Pawn.CurJob?.loadID == t.JobId
                && Blocks(t.Pawn, t.Exit) && t.Pawn.pather.Moving && t.Pawn.pather.curPath != null
                && t.Pawn.pather.nextCell == t.Mouth && t.Pawn.pather.curPathRequest == null);
            return c.Tick >= heldSince + 120;
        }, 300);
        Do(() =>
        {
            c.Check("two single-file mouths stay blocked with one path attempt each",
                stayedHeld && _pair.All(t => t.Holds == 1 && t.Walks == 0 && t.Carries == 0));
            foreach (var (cell, terrain) in reopened)
                Map.terrainGrid.SetTerrain(cell, terrain);
            Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
        });
        Until("the same blocked orders resume when a bay reopens", Finished, 600);
        Do(() => ConfirmFinished(c, "reopened bay", _other));
    }

    private void ExerciseMoving(Context c)
    {
        var targets = new Thing[2];
        int nextMove = 0, moves = 0;
        Do(() =>
        {
            for (int i = 0; i < 2; i++)
                targets[i] = GenSpawn.Spawn(ThingDefOf.Steel, _pair[i].Goal, Map);
            Speed(TimeSpeed.Normal);
        });
        // Put the waiting pawn's 30-tick path check just after both 90-tick holds end, during the step aside.
        Until("path check lines up with the step aside", () => (c.Tick + 96 + _other.Pawn.HashOffset()) % 30 == 0, 300);
        Do(() => StartOrders(c, animated: true, targets: targets));
        Until("opposed orders with moving targets finish", () =>
        {
            if (c.Tick >= nextMove && _pair.All(t => t.Carries == 0))
            {
                nextMove = c.Tick + 20;
                moves++;
                for (int i = 0; i < 2; i++)
                    targets[i].Position = _pair[i].Goal + IntVec3.East * (moves % 2 + 1);
            }
            else if (_pair.Any(t => t.Carries > 0))
            {
                for (int i = 0; i < 2; i++)
                    if (targets[i].Spawned && targets[i].Position != _pair[i].Goal)
                        targets[i].Position = _pair[i].Goal;
            }
            return Finished();
        }, 900);
        Do(() =>
        {
            c.Check("the waiting pawn kept its first hold while the other stepped aside", _other.Holds == 1 && moves > 3,
                new { moves, waiting = _other.Holds, yielding = _preferred.Holds });
            ConfirmFinished(c, "moving targets", _preferred);
        });
    }

    private void ExerciseTouchArrival(Context c, IntVec3 benchCell)
    {
        Traveler worker = _pair[0];
        Traveler yielder = _pair[1];
        IntVec3 bay = yielder.Mouth + IntVec3.East;
        Thing bench = null;
        Do(() =>
        {
            bench = Build("TableButcher", benchCell, null, Faction.OfPlayer, Rot4.North);
            Map.designationManager.AddDesignation(new Designation(bench, DesignationDefOf.Deconstruct));
            RestrictEgress(c, worker, yielder);
            RestrictEgress(c, yielder, worker, bay);
            c.Check("both the stair mouth and its only bay satisfy the workbench Touch end condition",
                ReachabilityImmediate.CanReachImmediate(worker.Exit, bench, Map, PathEndMode.Touch, worker.Pawn)
                && ReachabilityImmediate.CanReachImmediate(bay, bench, Map, PathEndMode.Touch, worker.Pawn));
            StartOrders(c, animated: false, touchTarget: bench);
        });
        Until("the worker starts deconstruction from the planned mouth", () => worker.Result != JobCondition.Ongoing
            || worker.Pawn.CurJob?.loadID == worker.JobId && worker.Pawn.jobs.curDriver.CurToilIndex == 1, 600);
        Do(() =>
        {
            c.Check("the original work order started deconstruction at the exact mouth without collision",
                worker.Carries == 1 && worker.Landing == worker.Exit && !_blockedLanding
                && worker.Pawn.Position == worker.Exit && worker.Pawn.CurJob?.loadID == worker.JobId
                && worker.Pawn.jobs.curDriver.CurToilIndex == 1);
            c.Check("the opposite traveler walked into the only bay under the original Goto",
                yielder.Walks == 1 && yielder.Step == bay && yielder.Pawn.Position == bay
                && yielder.Pawn.CurJob?.loadID == yielder.JobId);
        });
        Until("the original work order deconstructs the workbench", () =>
            worker.Carries == 0 || worker.Result != JobCondition.Ongoing, 4500);
        Do(() => c.Check("the workbench was deconstructed from the stair mouth",
            bench.Destroyed && worker.Result == JobCondition.Succeeded && worker.EndPosition == worker.Exit));
    }

    private List<(IntVec3 cell, TerrainDef terrain)> RestrictEgress(Context c, Traveler waiting, Traveler arriving,
        IntVec3? openCell = null)
    {
        // The only step from this mouth would plug the arriving traveler's exit.
        IntVec3 delta = arriving.Goal - waiting.Mouth;
        IntVec3 open = openCell ?? waiting.Mouth + new IntVec3(Math.Sign(delta.x), 0, Math.Sign(delta.z));
        var changed = new List<(IntVec3, TerrainDef)>();
        foreach (IntVec3 offset in GenAdj.AdjacentCells)
        {
            IntVec3 cell = waiting.Mouth + offset;
            if (cell == open || !cell.Walkable(Map))
                continue;

            changed.Add((cell, cell.GetTerrain(Map)));
            Map.terrainGrid.SetTerrain(cell, c.Def<TerrainDef>("WaterDeep"));
        }

        Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
        c.Check(waiting.Name + " mouth now has a single walkable way out",
            open.Walkable(Map) && GenAdj.AdjacentCells.Count(offset => (waiting.Mouth + offset).Walkable(Map)) == 1);
        return changed;
    }

    private void StartOrders(Context c, bool animated, Thing touchTarget = null, Thing[] targets = null)
    {
        _collision = _blockedLanding = false;
        ABMod.Settings.transitAnim = animated;
        foreach (Traveler t in _pair)
        {
            t.JobId = -1;
            t.Walks = t.Carries = t.Holds = 0;
            t.Step = t.Landing = t.EndPosition = IntVec3.Invalid;
            t.Result = JobCondition.Ongoing;
            t.Pawn.Position = t.Mouth;
            t.Pawn.Notify_Teleported();
            CombatState(t.Pawn.mindState);
        }

        foreach (Traveler t in _pair)
        {
            bool touch = touchTarget != null && t == _pair[0];
            LocalTargetInfo goal = touch ? new LocalTargetInfo(touchTarget)
                : targets != null ? new LocalTargetInfo(targets[Array.IndexOf(_pair, t)]) : new LocalTargetInfo(t.Goal);
            var endMode = touch ? PathEndMode.Touch : PathEndMode.OnCell;
            Job job = JobMaker.MakeJob(touch ? JobDefOf.Deconstruct : JobDefOf.Goto, goal);
            job.collideWithPawns = true;
            bool reachable = Map.reachability.CanReach(t.Mouth, goal, endMode, TraverseParms.For(t.Pawn, Danger.Deadly));
            bool accepted = reachable && t.Pawn.jobs.TryTakeOrderedJob(job);
            c.Check(t.Name + " original order is reachable and accepted from its mouth",
                reachable && accepted && t.Pawn.CurJob == job,
                new { mouth = t.Mouth.ToString(), goal = goal.ToString(), reachable, accepted });
            t.JobId = job.loadID;
        }

        _collision = _pair.All(t => t.Pawn.Position == t.Mouth && Blocks(t.Pawn, t.Exit))
            && !_pair[0].Pawn.HostileTo(_pair[1].Pawn);
        c.Check("both original orders start with genuine reciprocal vanilla collisions", _collision);
        Speed(TimeSpeed.Normal);
    }

    private bool IsMovingAside() => _pair.All(t => t.Pawn.Position == t.Mouth && ABWormholePather.IsCrossing(t.Pawn))
        && _preferred.Pawn.pather.Moving && _preferred.Pawn.pather.Destination.Cell != _preferred.Goal;

    private bool Finished() => _pair.All(t => t.Result != JobCondition.Ongoing);

    private void ConfirmFinished(Context c, string label, Traveler yielder)
    {
        c.Check(label + " original job IDs succeeded at their original destinations",
            _collision && _pair.All(t => t.Result == JobCondition.Succeeded && t.EndPosition == t.Goal),
            _pair.Select(t => new { t.Name, t.Result, end = t.EndPosition.ToString(), goal = t.Goal.ToString() }).ToArray());
        c.Check(label + " both original jobs used their exact planned mouths without a true blocked landing",
            !_blockedLanding && _pair.All(t => t.Carries == 1 && t.Landing == t.Exit),
            _pair.Select(t => new { t.Name, t.Carries, landing = t.Landing.ToString(), exit = t.Exit.ToString() }).ToArray());
        c.Check(label + " only the designated pawn took a native adjacent walking step to yield",
            yielder.Walks == 1 && yielder.Step.AdjacentTo8Way(yielder.Mouth)
            && ABBands.SameBand(c.Map, yielder.Step, yielder.Mouth)
            && _pair.Single(t => t != yielder).Walks == 0,
            _pair.Select(t => new { t.Name, t.Walks, step = t.Step.ToString() }).ToArray());
    }

    protected override void Verify(Context c)
    {
        if (ExerciseHandoff)
        {
            _reloadTick = c.Tick;
            c.Check("save checkpoint captures the temporary move under both original orders",
                IsMovingAside() && _pair.All(t => t.Pawn.CurJob?.loadID == t.JobId && t.Carries == 0));
        }
    }

    public override void AfterReload(Context c)
    {
        if (!ExerciseHandoff)
            return;

        foreach (Traveler t in _pair)
        {
            Pawn loaded = c.Subject<Pawn>(t.Name);
            c.Check(t.Name + " loaded at the mouth with its original Goto",
                !ReferenceEquals(t.Pawn, loaded) && loaded.Position == t.Mouth && loaded.CurJob?.loadID == t.JobId);
            t.Pawn = loaded;
            CombatState(loaded.mindState);
        }
        c.Wait(Finished, 600, 20, "original colliding orders never finished after the reload");
        ConfirmFinished(c, "reloaded", _preferred);
        c.Check("post-load exercise advanced game ticks", c.Tick > _reloadTick);
    }

    public override void Teardown(Context c)
    {
        _harmony?.UnpatchAll(_harmony.Id);
        foreach (Traveler t in _pair)
        {
            if (t.Pawn?.mindState != null)
                t.Pawn.mindState.anyCloseHostilesRecently = false;
        }
        _active = null;
        ABMod.Settings.transitAnim = _priorAnimation;
        base.Teardown(c);
    }
}

public sealed class LandingOpposedCollisionTouch : LandingOpposedCollision
{
    public override string Id => "landing.opposed-collision-touch";
    public override string Intent => "An opposed traveler yields into the only bay while the worker starts a Touch toil from the mouth.";
    protected override bool ExerciseTouch => true;
}

public sealed class LandingOpposedCollisionMovingTargets : LandingOpposedCollision
{
    public override string Id => "landing.opposed-collision-moving";
    public override string Intent => "Opposed travelers pass each other while both of their targets keep moving.";
    protected override bool ExerciseMovingTargets => true;
}

public sealed class LandingOpposedCollisionHandoff : LandingOpposedCollision
{
    public override string Id => "landing.opposed-collision-handoff";
    public override string Intent => "A replacement or reload during a native sidestep preserves only the active order.";
    protected override bool ExerciseHandoff => true;
}

/// <summary>Issue #69: opposed crossings make progress, and a stale route replans from the entry.</summary>
public sealed class LandingMouthTraffic : LandingCase
{
    public override string Id => "landing.mouth-traffic";
    public override string Intent => "Resolve opposed grand-stair orders and replan around a mouth blocked during a hold.";

    private Pawn AtMouth(Context c, string name, ABApproach approach)
    {
        var pawn = c.SpawnPawn(name, "Colonist", approach.outside + approach.outward, Faction.OfPlayer);
        pawn.drafter.Drafted = true;
        pawn.Position = approach.mouth;
        pawn.Notify_Teleported();
        return pawn;
    }

    protected override void Arrange(Context c)
    {
        SurfacePlot(22, 87);
        BasementRoom(22, 87);
        var stairs = Link("AB2_GrandStairsDown", At(35, Surface));
        var stairFar = stairs.Counterparts.Single();
        ABLinkApproach.TryGet(stairs, out ABApproach top);
        ABLinkApproach.TryGet(stairFar, out ABApproach bottom);
        var down = AtMouth(c, "opposed-down", top);
        var up = AtMouth(c, "opposed-up", bottom);
        IntVec3 downGoal = bottom.outside + bottom.outward * 2;
        IntVec3 upGoal = top.outside + top.outward * 2;
        Job downJob = JobMaker.MakeJob(JobDefOf.Goto, downGoal);
        Job upJob = JobMaker.MakeJob(JobDefOf.Goto, upGoal);
        bool heldTogether = false;

        var blocked = Link("AB2_LadderDown", At(61, Surface));
        var alternate = Link("AB2_LadderDown", At(77, Surface));
        ABLinkApproach.TryGet(blocked, out ABApproach entry);
        ABLinkApproach.TryGet(blocked.Counterparts.Single(), out ABApproach exit);
        ABLinkApproach.TryGet(alternate.Counterparts.Single(), out ABApproach alternateExit);
        var rerouted = AtMouth(c, "rerouted-walker", entry);
        IntVec3 rerouteGoal = exit.outside + exit.outward * 2;
        Job rerouteJob = JobMaker.MakeJob(JobDefOf.Goto, rerouteGoal);
        IntVec3 firstFar = IntVec3.Invalid;
        IntVec3 topMouth = top.mouth;
        IntVec3 bottomMouth = bottom.mouth;
        IntVec3 entryMouth = entry.mouth;
        IntVec3 exitMouth = exit.mouth;
        IntVec3 alternateMouth = alternateExit.mouth;
        Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();

        Do(() =>
        {
            bool orderedDown = down.jobs.TryTakeOrderedJob(downJob);
            bool orderedUp = up.jobs.TryTakeOrderedJob(upJob);
            c.Check("opposed orders accepted from occupied mouths",
                orderedDown && orderedUp && down.Position == topMouth && up.Position == bottomMouth);
            Speed(TimeSpeed.Normal);
        });
        Until("opposed orders finish", () =>
        {
            heldTogether |= ABWormholePather.IsCrossing(down) && ABWormholePather.IsCrossing(up);
            return down.Position == downGoal && down.CurJob != downJob && up.Position == upGoal && up.CurJob != upJob;
        }, 1800);
        Do(() =>
        {
            c.Check("both grand-stair travelers held simultaneously and finished their original orders",
                heldTogether && down.Position == downGoal && up.Position == upGoal);
            c.Check("reroute order accepted", rerouted.jobs.TryTakeOrderedJob(rerouteJob));
        });
        Until("selected mouth is held", () => ABWormholePather.IsCrossing(rerouted), 900);
        Do(() =>
        {
            c.Check("original ladder selected before changing the far mouth",
                rerouted.Position == entryMouth && exitMouth.WalkableBy(Map, rerouted));
            Map.terrainGrid.SetTerrain(exitMouth, c.Def<TerrainDef>("WaterDeep"));
            c.Check("only the old exit became impassable", !exitMouth.WalkableBy(Map, rerouted)
                && entryMouth.WalkableBy(Map, rerouted) && alternateMouth.WalkableBy(Map, rerouted));
        });
        Until("original order finishes using the alternate mouth", () =>
        {
            if (ABBands.BandOf(Map, rerouted.Position) == 0 && !firstFar.IsValid)
            {
                firstFar = rerouted.Position;
                c.Check("replan kept the original job", rerouted.CurJob == rerouteJob);
            }
            return rerouted.Position == rerouteGoal && rerouted.CurJob != rerouteJob;
        }, 1800);
        Do(() => c.Check("the same order entered at the alternate ladder and reached its original goal",
            firstFar == alternateMouth && rerouted.Position == rerouteGoal,
            new { first = firstFar.ToString(), alternate = alternateMouth.ToString(),
                actual = rerouted.Position.ToString(), goal = rerouteGoal.ToString() }));
    }
}

public sealed class LandingRetainedInvalidation : LandingCase
{
    public override string Id => "landing.retained-invalidation";
    public override string Intent => "Exercise retained holds through despawn, stale exit steps and a moving destination.";

    private static LandingRetainedInvalidation active;
    private Harmony observations;
    private bool originalAnimation;
    private Pawn walker;
    private int jobId;
    private readonly List<JobCondition> jobEnds = new();
    private readonly List<(IntVec3 position, IntVec3 start)> requests = new();
    private readonly List<IntVec3> landings = new();

    private bool Observes(Pawn pawn) => pawn == walker && pawn.CurJob?.loadID == jobId;

    private static void OnRequest(Pawn ___pawn, PathRequest __result)
    {
        if (active?.Observes(___pawn) == true)
            active.requests.Add((___pawn.Position, __result.Start));
    }

    private static void OnJobEnd(Pawn ___pawn, JobCondition condition)
    {
        if (active?.walker == ___pawn && (active.Observes(___pawn) || condition == JobCondition.Errored))
            active.jobEnds.Add(condition);
    }

    private static void OnLanding(Pawn p)
    {
        if (active?.Observes(p) == true)
            active.landings.Add(p.Position);
    }

    private Pawn PlaceWalker(Context c, string name, ABApproach approach)
    {
        var pawn = c.SpawnPawn(name, "Colonist", approach.outside + approach.outward, Faction.OfPlayer);
        pawn.drafter.Drafted = true;
        return pawn;
    }

    private void Order(Context c, Pawn pawn, LocalTargetInfo goal, string label)
    {
        walker = pawn;
        var order = JobMaker.MakeJob(JobDefOf.Goto, goal);
        jobId = order.loadID;
        jobEnds.Clear();
        requests.Clear();
        landings.Clear();
        c.Check(label + " order accepted", pawn.jobs.TryTakeOrderedJob(order));
    }

    protected override void Arrange(Context c)
    {
        originalAnimation = ABMod.Settings.transitAnim;
        active = this;
        observations = new Harmony("aasb.test." + Id);
        var type = typeof(LandingRetainedInvalidation);
        observations.Patch(AccessTools.Method(typeof(Pawn_PathFollower), "GenerateNewPathRequest"),
            postfix: new HarmonyMethod(type, nameof(OnRequest)));
        observations.Patch(AccessTools.Method(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.EndCurrentJob)),
            prefix: new HarmonyMethod(type, nameof(OnJobEnd)));
        observations.Patch(AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABStairAnim"), "NotifyCarried"),
            prefix: new HarmonyMethod(type, nameof(OnLanding)));
        var isAnimating = AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABStairAnim"), "IsAnimating");

        SurfacePlot(26, 80);
        BasementRoom(26, 80);
        var stairs = Link("AB2_StairsDown", At(34, Surface));
        ABLinkApproach.TryGet(stairs, out ABApproach entry);
        ABLinkApproach.TryGet(stairs.Counterparts.Single(), out ABApproach exit);
        var removed = PlaceWalker(c, "despawned-walker", entry);
        IntVec3 respawn = entry.outside + entry.outward;
        IntVec3 entryMouth = entry.mouth;
        IntVec3 exitMouth = exit.mouth;
        IntVec3 goal = exit.outside + exit.outward;
        int removedAt = 0;
        Do(() =>
        {
            ABMod.Settings.transitAnim = true;
            Order(c, removed, goal, "despawn");
            Speed(TimeSpeed.Normal);
        });
        Until("pawn holds its claimed path at the stair", () => ABWormholePather.IsCrossing(removed), 900);
        Do(() =>
        {
            var follower = removed.pather;
            var driver = removed.jobs.curDriver;
            c.Check("despawn starts in an animated retained hold", removed.Position == entryMouth
                && follower.curPath?.Peek(1) == exitMouth && follower.curPathRequest == null
                && (bool)isAnimating.Invoke(null, new object[] { removed }) && removed.CurJob?.loadID == jobId);
            removed.DeSpawn();
            removedAt = c.Tick;
            c.Check("vanilla interrupts the job and releases its follower and path", !removed.Spawned
                && removed.pather == null && removed.CurJob == null && follower.curPath == null
                && follower.curPathRequest == null && driver.ended && jobEnds.Count == 0,
                new { removed.Spawned, followerRemoved = removed.pather == null, currentJob = removed.CurJob?.ToString(),
                    pathReleased = follower.curPath == null, requestReleased = follower.curPathRequest == null, driver.ended,
                    jobEnds = jobEnds.Select(j => j.ToString()) });
            c.Check("despawn immediately drops the hold and animation", !ABWormholePather.IsCrossing(removed)
                && !(bool)isAnimating.Invoke(null, new object[] { removed }));
        });
        Until("despawn remains in force across game ticks", () => c.Tick >= removedAt + 5, 300);
        Do(() =>
        {
            c.Check("despawned pawn stayed at the entry and was never carried",
                !removed.Spawned && removed.Position == entryMouth && landings.Count == 0);
            GenSpawn.Spawn(removed, respawn, Map);
            removed.drafter.Drafted = true;
            c.Check("respawn creates an idle follower without reviving the original order", removed.Spawned
                && removed.Position == respawn && removed.CurJob?.loadID != jobId && !removed.pather.Moving
                && !ABWormholePather.IsCrossing(removed) && !(bool)isAnimating.Invoke(null, new object[] { removed }));
        });
        Until("past the former hold delay", () => c.Tick >= removedAt + 130, 400);
        Do(() => c.Check("respawned pawn has no stale crossing movement",
            removed.Position == respawn && landings.Count == 0 && jobEnds.Count == 0,
            new { position = removed.Position.ToString(), landings = landings.Select(p => p.ToString()),
                jobEnds = jobEnds.Select(j => j.ToString()) }));

        ArrangeBlockedStep(c, 49, diagonal: false);
        ArrangeBlockedStep(c, 69, diagonal: true);
        ArrangeMovingTarget(c, respawn, entryMouth, goal);
        ArrangeWalkingTarget(c, respawn, entryMouth, exitMouth, goal);
        Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
    }

    private void ArrangeBlockedStep(Context c, int x, bool diagonal)
    {
        var link = Link("AB2_LadderDown", At(x, Surface));
        ABLinkApproach.TryGet(link, out ABApproach from);
        ABLinkApproach.TryGet(link.Counterparts.Single(), out ABApproach to);
        IntVec3 entry = from.mouth;
        IntVec3 exit = to.mouth;
        IntVec3 outside = to.outside;
        var side = new IntVec3(to.outward.z, 0, to.outward.x);
        IntVec3 goal = diagonal ? to.outside + side : to.outside + to.outward * 2;
        string label = diagonal ? "diagonal flank" : "ordinary tile";
        Pawn pawn = PlaceWalker(c, label + "-walker", from);
        IntVec3 blocked = IntVec3.Invalid;
        bool steppedOnBlocked = false;
        Do(() => Order(c, pawn, goal, label));
        Until(label + " order holds its original path", () => ABWormholePather.IsCrossing(pawn), 900);
        Do(() =>
        {
            PawnPath path = pawn.pather.curPath;
            IntVec3 step = path?.NodesLeftCount > 2 ? path.Peek(2) : IntVec3.Invalid;
            bool matches = pawn.Position == entry && path?.Peek(1) == exit
                && pawn.pather.curPathRequest == null && step.IsValid && step.WalkableBy(Map, pawn)
                && exit.AdjacentToDiagonal(step) == diagonal && (!diagonal || step == goal);
            c.Check(label + " fixture has the expected walkable first step beyond the intact mouth", matches,
                new { step = step.ToString(), mouth = exit.ToString(), goal = goal.ToString() });
            if (!matches)
                return;

            blocked = diagonal ? outside : step;
            requests.Clear();
            Map.terrainGrid.SetTerrain(blocked, c.Def<TerrainDef>("WaterDeep"));
            c.Check(label + " invalidation preserves the mouth and a detour",
                !blocked.WalkableBy(Map, pawn) && exit.WalkableBy(Map, pawn)
                && (!diagonal || (step.WalkableBy(Map, pawn)
                    && PathUtility.BlocksDiagonalMovement(blocked.x, blocked.z, Map.pathing.For(pawn), false)))
                && Map.reachability.CanReach(exit, goal, PathEndMode.OnCell, TraverseParms.For(pawn, Danger.Deadly)));
        });
        Until(label + " order finishes", () =>
        {
            steppedOnBlocked |= pawn.Position == blocked;
            return pawn.CurJob?.loadID != jobId;
        }, 1300);
        Do(() =>
        {
            c.Check(label + " first replacement request starts at the physical far mouth",
                requests.Count > 0 && requests[0] == (exit, exit),
                new { mouth = exit.ToString(), requests = requests.Select(r => new
                    { position = r.position.ToString(), start = r.start.ToString() }) });
            c.Check(label + " same order landed once and reached its goal by detour", !steppedOnBlocked
                && landings.SequenceEqual(new[] { exit }) && jobEnds.SequenceEqual(new[] { JobCondition.Succeeded })
                && pawn.Position == goal, new { landings = landings.Select(p => p.ToString()),
                    jobEnds = jobEnds.Select(j => j.ToString()), position = pawn.Position.ToString() });
        });
    }

    private void ArrangeMovingTarget(Context c, IntVec3 resumeCell,
        IntVec3 entry, IntVec3 originalGoal)
    {
        var destination = GenSpawn.Spawn(ThingDefOf.Steel, originalGoal, Map);
        IntVec3 movedGoal = resumeCell + IntVec3.East * 3;
        Pawn pawn = c.SpawnPawn("moving-target-walker", "Colonist", resumeCell + IntVec3.West, Faction.OfPlayer);
        pawn.drafter.Drafted = true;
        Do(() => Order(c, pawn, destination, "moving target"));
        Until("moving target order holds at the stair", () => ABWormholePather.IsCrossing(pawn), 900);
        Do(() =>
        {
            c.Check("the order tracks the target thing across floors", pawn.Position == entry
                && pawn.pather.Destination.Thing == destination && pawn.pather.curPath?.LastNode == originalGoal,
                new { position = pawn.Position.ToString(), destination = pawn.pather.Destination.ToString() });
            requests.Clear();
            destination.Position = movedGoal;
        });
        Until("moving target order finishes", () => pawn.CurJob?.loadID != jobId, 1300);
        Do(() => c.Check("same order replans from the entry to the moved target",
            requests.Count > 0 && requests[0] == (entry, entry) && landings.Count == 0
            && jobEnds.SequenceEqual(new[] { JobCondition.Succeeded }) && pawn.Position == movedGoal,
            new { requests = requests.Select(r => r.start.ToString()), position = pawn.Position.ToString() }));
    }

    // The target changes cell on its own floor several times during one hold.
    private void ArrangeWalkingTarget(Context c, IntVec3 start, IntVec3 entry, IntVec3 exit, IntVec3 goal)
    {
        Pawn pawn = c.SpawnPawn("walking-target-walker", "Colonist", start + IntVec3.East, Faction.OfPlayer);
        pawn.drafter.Drafted = true;
        Thing destination = null;
        int nextMove = 0, moves = 0;
        Do(() =>
        {
            destination = GenSpawn.Spawn(ThingDefOf.Steel, goal, Map);
            Order(c, pawn, destination, "walking target");
        });
        Until("walking target order holds at the stair", () => ABWormholePather.IsCrossing(pawn), 900);
        Do(() =>
        {
            requests.Clear();
            nextMove = c.Tick;
        });
        Until("walking target order lands while the target keeps moving", () =>
        {
            if (landings.Count > 0)
                return true;
            if (c.Tick >= nextMove)
            {
                nextMove = c.Tick + 20;
                destination.Position = goal + IntVec3.East * (++moves % 2 + 1);
            }
            return false;
        }, 300);
        Do(() => c.Check("one hold carried the pawn without replanning from the entry",
            moves > 1 && landings.SequenceEqual(new[] { exit }) && !requests.Any(r => r.position == entry),
            new { moves, landings = landings.Select(p => p.ToString()), requests = requests.Select(r => r.position.ToString()) }));
        Until("walking target order finishes", () => pawn.CurJob?.loadID != jobId, 1300);
        Do(() => c.Check("same order reaches the target where it stopped",
            landings.Count == 1 && jobEnds.SequenceEqual(new[] { JobCondition.Succeeded })
            && pawn.Position == destination.Position,
            new { position = pawn.Position.ToString(), target = destination.Position.ToString() }));
    }

    public override void Teardown(Context c)
    {
        observations?.UnpatchAll(observations.Id);
        active = null;
        ABMod.Settings.transitAnim = originalAnimation;
        base.Teardown(c);
    }
}

public sealed class LandingRetainedRoute : LandingCase
{
    public override string Id => "landing.retained-route";
    public override string Intent => "Walk one claimed native path across three levels in either animation mode.";

    private static LandingRetainedRoute active;
    private Harmony observations;
    private Pawn walker;
    private bool originalAnimation, originalFollow;
    private int jobId = -1;
    private int arrivals, successfulEnds;
    private PawnPath route;
    private readonly List<(int tick, IntVec3 from, bool afterClaim)> requests = new();
    private readonly List<(IntVec3 entry, int cursor, bool retained)> entries = new();
    private readonly List<(IntVec3 exit, int cursor, bool retained, bool snapped)> exits = new();

    private bool Observes(Pawn pawn) => pawn == walker && pawn.CurJob?.loadID == jobId;

    private static void OnRequest(Pawn ___pawn)
    {
        if (active?.Observes(___pawn) == true)
            active.requests.Add((GenTicks.TicksGame, ___pawn.pather.nextCell, active.route != null));
    }

    private static void OnSetup(Pawn ___pawn, PawnPath ___curPath)
    {
        if (active?.Observes(___pawn) == true)
            active.route ??= ___curPath;
    }

    private static void OnEntry(Pawn pawn)
    {
        if (active?.Observes(pawn) == true)
        {
            PawnPath path = pawn.pather.curPath;
            active.entries.Add((pawn.Position, path.NodesConsumedCount, ReferenceEquals(path, active.route)));
        }
    }

    private static void OnExit(Pawn p)
    {
        if (active?.Observes(p) == true)
        {
            PawnPath path = p.pather.curPath;
            bool snapped = Vector3.Distance(p.Drawer.tweener.TweenedPos, p.Position.ToVector3Shifted()) < 1f;
            active.exits.Add((p.Position, path?.NodesConsumedCount ?? -1, ReferenceEquals(path, active.route)
                && path != null && path.Peek(0) == p.Position && p.pather.nextCell == p.Position, snapped));
        }
    }

    private static void OnArrival(Pawn ___pawn)
    {
        if (active?.Observes(___pawn) == true)
            active.arrivals++;
    }

    private static void OnEnd(Pawn ___pawn, JobCondition condition)
    {
        if (active?.Observes(___pawn) == true && condition == JobCondition.Succeeded)
            active.successfulEnds++;
    }

    protected override void Arrange(Context c)
    {
        originalAnimation = ABMod.Settings.transitAnim;
        originalFollow = Find.CameraDriver.config.followSelected;
        active = this;
        observations = new Harmony("aasb.test." + Id);
        void Observe(Type type, string method, string hook) => observations.Patch(AccessTools.Method(type, method),
            prefix: new HarmonyMethod(typeof(LandingRetainedRoute), hook));
        Observe(typeof(Pawn_PathFollower), "GenerateNewPathRequest", nameof(OnRequest));
        Observe(typeof(Pawn_PathFollower), "SetupMoveIntoNextCell", nameof(OnSetup));
        Observe(typeof(Pawn_PathFollower), "PatherArrived", nameof(OnArrival));
        Observe(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.EndCurrentJob), nameof(OnEnd));
        Observe(typeof(ABWormholePather), "CarryNative", nameof(OnEntry));
        Observe(AccessTools.TypeByName("AsAboveSoBelow.ABStairAnim"), "NotifyCarried", nameof(OnExit));

        SurfacePlot(30, 70);
        BasementRoom(30, 70);
        SkyPlot(30, 70);
        var lower = Link("AB2_StairsDown", At(40, Surface));
        var upper = Link("AB2_StairsUp", At(52, Surface));
        ABLinkApproach.TryGet(lower, out ABApproach lowerSurface);
        ABLinkApproach.TryGet(lower.Counterparts.Single(), out ABApproach lowerBasement);
        ABLinkApproach.TryGet(upper, out ABApproach upperSurface);
        ABLinkApproach.TryGet(upper.Counterparts.Single(), out ABApproach upperSky);
        IntVec3 home = lowerBasement.outside + lowerBasement.outward;
        IntVec3 skyGoal = upperSky.outside + upperSky.outward;
        walker = c.SpawnPawn("retained-route-walker", "Colonist", home, Faction.OfPlayer);
        walker.drafter.Drafted = true;
        Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();

        foreach (var (animated, start, goal, firstEntry, firstExit, secondEntry, secondExit) in new[]
        {
            (true, home, skyGoal, lowerBasement.mouth, lowerSurface.mouth, upperSurface.mouth, upperSky.mouth),
            (false, skyGoal, home, upperSky.mouth, upperSurface.mouth, lowerSurface.mouth, lowerBasement.mouth)
        })
        {
            string label = animated ? "animated" : "instant";
            Do(() => View(start, 10f));
            Do(() =>
            {
                ABMod.Settings.transitAnim = animated;
                Find.CameraDriver.config.followSelected = true;
                Select(walker);
                route = null;
                requests.Clear();
                arrivals = successfulEnds = 0;
                entries.Clear();
                exits.Clear();
                c.Check(label + " fixture has a reachable cross-level goal", walker.Position == start
                    && goal.Standable(Map) && walker.CanReach(goal, PathEndMode.OnCell, Danger.Deadly));
                Job order = JobMaker.MakeJob(JobDefOf.Goto, goal);
                // Observe from before the ordered job starts its first request.
                jobId = order.loadID;
                if (animated)
                    StartVideo("retained-route", 4);
                c.Check(label + " Goto accepted", walker.jobs.TryTakeOrderedJob(order));
                Speed(TimeSpeed.Normal);
            });
            Until(label + " Goto ends", () => successfulEnds > 0 || walker.CurJob?.loadID != jobId, 2200);
            Do(() =>
            {
                c.Check(label + " crossed both planned mouth pairs",
                    entries.Select(e => e.entry).SequenceEqual(new[] { firstEntry, secondEntry })
                    && exits.Select(e => e.exit).SequenceEqual(new[] { firstExit, secondExit }),
                    new { entries = entries.Select(e => e.entry.ToString()), exits = exits.Select(e => e.exit.ToString()) });
                c.Check(label + " both crossings keep the first claimed path and advance one node each",
                    entries.Count == 2 && exits.Count == 2 && entries.All(e => e.retained)
                    && exits.All(e => e.retained) && exits[0].cursor == entries[0].cursor + 1
                    && exits[1].cursor == entries[1].cursor + 1 && entries[1].cursor > exits[0].cursor,
                    new { entryCursors = entries.Select(e => e.cursor), exitCursors = exits.Select(e => e.cursor),
                        entryIdentity = entries.Select(e => e.retained), exitIdentity = exits.Select(e => e.retained) });
                // Vanilla can retry an outstanding initial search before claiming a path.
                // After the claim, neither crossing should send another path request.
                c.Check(label + " no requests after the claim and one successful vanilla arrival",
                    requests.Count > 0 && requests.All(r => !r.afterClaim) && arrivals == 1
                    && successfulEnds == 1 && walker.Position == goal,
                    new { requests = requests.Select(r => new { r.tick, from = r.from.ToString(), r.afterClaim }),
                        arrivals, successfulEnds, position = walker.Position.ToString(), goal = goal.ToString() });
                c.Check(label + " tween and selected camera reach the far floors",
                    exits.Count == 2 && exits.All(e => e.snapped)
                    && ABBandView.CurrentBand(Map) == ABBands.BandOf(Map, goal));
                if (animated)
                {
                    Shot("retained-route-sky-arrival");
                    StopVideo();
                }
            });
        }
    }

    public override void Teardown(Context c)
    {
        observations?.UnpatchAll(observations.Id);
        active = null;
        ABMod.Settings.transitAnim = originalAnimation;
        Find.CameraDriver.config.followSelected = originalFollow;
        base.Teardown(c);
    }
}

public sealed class LandingQueuedReload : LandingCase
{
    public override string Id => "landing.queued-reload";
    public override string Intent => "Save during an occupied crossing and resume the same Goto from the loaded near side.";

    private Pawn _walker;
    private int _jobId;
    private IntVec3 _entry, _exit, _goal;

    protected override void Arrange(Context c)
    {
        SurfacePlot(31, 49);
        BasementRoom(31, 49);
        var ladder = Link("AB2_LadderDown", At(39, Surface));
        ABLinkApproach.TryGet(ladder, out ABApproach entry);
        ABLinkApproach.TryGet(ladder.Counterparts.Single(), out ABApproach exit);
        _entry = entry.mouth;
        _exit = exit.mouth;
        _goal = exit.outside + exit.outward * 2;
        _walker = c.SpawnPawn("saved-walker", "Colonist", entry.outside, Faction.OfPlayer);
        _walker.drafter.Drafted = true;
        Pawn blocker = c.SpawnPawn("saved-blocker", "Colonist", exit.outside, Faction.OfPlayer);
        blocker.drafter.Drafted = true;
        blocker.Position = _exit;
        blocker.Notify_Teleported();
        Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();

        IntVec3 replacement = entry.outside + entry.outward * 2;
        bool leftNearSide = false;
        Do(() => OrderCrossing(c));
        Until("first Goto is held", () => ABWormholePather.IsCrossing(_walker), 900);
        Do(() => c.Check("replacement order accepted while the first Goto is held",
            _walker.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Goto, replacement))));
        Until("replacement reaches the near-side target", () =>
        {
            leftNearSide |= ABBands.BandOf(Map, _walker.Position) != 1;
            return _walker.Position == replacement && _walker.CurJobDef != JobDefOf.Goto;
        }, 900);
        Do(() =>
        {
            c.Check("the replaced order did not carry the walker", !leftNearSide
                && _walker.Position == replacement && !ABWormholePather.IsCrossing(_walker));
            OrderCrossing(c);
        });
        Until("a second order reaches its hold", () => ABWormholePather.IsCrossing(_walker), 900);
        int cancelledAt = -1;
        bool stayedAtEntry = true;
        Do(() =>
        {
            _walker.jobs.EndCurrentJob(JobCondition.InterruptForced);
            cancelledAt = c.Tick;
        });
        Until("cancelled order stays on the near side past its entry delay", () =>
        {
            stayedAtEntry &= _walker.Position == _entry && _walker.CurJob?.loadID != _jobId;
            return c.Tick >= cancelledAt + 120;
        }, 600);
        Do(() =>
        {
            c.Check("cancelling a held Goto clears the crossing without arriving",
                stayedAtEntry && !_walker.pather.Moving && !ABWormholePather.IsCrossing(_walker));
            OrderCrossing(c);
        });
        Until("new order is held before save", () => ABWormholePather.IsCrossing(_walker), 900);
    }

    private void OrderCrossing(Context c)
    {
        Job job = JobMaker.MakeJob(JobDefOf.Goto, _goal);
        c.Check("crossing order accepted", _walker.jobs.TryTakeOrderedJob(job));
        _jobId = job.loadID;
    }

    protected override void Verify(Context c) => c.Check("checkpoint is on the near side mid-crossing",
        ABWormholePather.IsCrossing(_walker) && _walker.Position == _entry && _walker.CurJob?.loadID == _jobId
        && _exit.GetFirstPawn(Map) == c.Subject<Pawn>("saved-blocker"));

    public override void AfterReload(Context c)
    {
        Pawn loaded = c.Subject<Pawn>("saved-walker");
        c.Check("reloaded walker retained the original Goto and near mouth",
            !ReferenceEquals(_walker, loaded) && loaded.Position == _entry && loaded.CurJob?.loadID == _jobId);
        c.Wait(() => ABBands.BandOf(c.Map, loaded.Position) == 0, 600, 15, "saved crossing never resumed");
        c.Check("resumed original Goto to the recorded mouth",
            loaded.Position == _exit && loaded.CurJob?.loadID == _jobId,
            new { position = loaded.Position.ToString(), mouth = _exit.ToString() });
        c.Wait(() => loaded.Position == _goal && loaded.CurJob?.loadID != _jobId,
            600, 15, "saved Goto never completed");
        c.Check("saved Goto finished at its destination", loaded.Position == _goal);
    }
}

/// <summary>
/// #37: a colonist in one sealed basement pocket, mining in another sealed pocket on the same floor, both pockets reached
/// by their own ladder from one surface room - with an elevator elsewhere on the map. While any elevator switched the
/// whole map to the segmented planner, its same-floor shortcut sent this to vanilla as a same-floor path between two
/// disconnected pockets: ErroredPather, the job offered again, forever. Native routing crosses up one ladder and down
/// the other in a single path search.
/// </summary>
public sealed class RoutingPockets : LandingCase
{
    public override string Id => "routing.pockets";

    public override string Intent => "Pocket to pocket on one floor through two links, with an elevator on the map";

    private static RoutingPockets s_active;
    private Harmony _h;
    private readonly Dictionary<string, int> _ends = new Dictionary<string, int>();
    private Pawn _pawn;
    private string _phase = "";
    private int _t0;

    public static void EndPrefix(Pawn_JobTracker __instance, JobCondition condition)
    {
        var self = s_active;
        var job = __instance.curJob;
        if (self == null || job == null || self._pawn == null || __instance != self._pawn.jobs) return;
        var key = self._phase + "|" + job.def.defName + "|" + condition;
        self._ends[key] = (self._ends.TryGetValue(key, out var n) ? n : 0) + 1;
    }

    private int Ends(string phase, string jobDef, JobCondition condition) =>
        _ends.TryGetValue(phase + "|" + jobDef + "|" + condition, out var n) ? n : 0;

    /// <summary>A small dug pocket around a far end: its footprint plus one ring, cleared to ground (the player dug it).</summary>
    private CellRect Pocket(Map map, Building_ABStairs2 far)
    {
        var pocket = far.OccupiedRect().ExpandedBy(1);
        foreach (var cell in pocket.Cells.Where(x => !far.OccupiedRect().Contains(x)))
        {
            ClearCell(cell);
            map.fogGrid.Unfog(cell);
        }
        return pocket;
    }

    protected override void Arrange(Context c)
    {
        var map = c.Map;
        SurfacePlot(14, 110);
        BasementRock(14, 110);
        ABBands.CompOf(map).Open(0);
        var l1 = Link("AB2_LadderDown", At(30, Surface));
        var l2 = Link("AB2_LadderDown", At(60, Surface));
        Link("AB2_Elevator", At(90, Surface));
        map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
        var far1 = l1.Counterparts.First(x => x != null && x.Spawned);
        var far2 = l2.Counterparts.First(x => x != null && x.Spawned);
        var pocket1 = Pocket(map, far1);
        var pocket2 = Pocket(map, far2);
        map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
        var start = pocket1.Cells.First(x => !far1.OccupiedRect().Contains(x) && x.Standable(map));
        var inside2 = pocket2.Cells.First(x => !far2.OccupiedRect().Contains(x) && x.Standable(map));
        var rock = new IntVec3(pocket2.maxX + 1, 0, pocket2.CenterCell.z);

        for (var i = 0; i < 40 && _pawn == null; i++)
        {
            var p = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer,
                forceGenerateNewPawn: true, canGeneratePawnRelations: false));
            if (p.WorkTypeIsDisabled(WorkTypeDefOf.Mining)) { Find.WorldPawns.PassToWorld(p, PawnDiscardDecideMode.Discard); continue; }
            GenSpawn.Spawn(p, start, map);
            p.workSettings.EnableAndInitialize();
            foreach (var w in DefDatabase<WorkTypeDef>.AllDefs) if (!p.WorkTypeIsDisabled(w)) p.workSettings.SetPriority(w, w == WorkTypeDefOf.Mining ? 1 : 0);
            p.skills.GetSkill(SkillDefOf.Mining).Level = 12;
            _pawn = p;
        }
        var native = (bool)AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABNativePortals"), "UsesNativeRouting").Invoke(null, new object[] { map });
        c.Check("setup: two sealed pockets on one floor, an elevator on the map, native routing on",
            native && rock.GetEdifice(map) is Mineable, new { start = start.ToString(), inside2 = inside2.ToString(), rock = rock.ToString() });

        s_active = this;
        _h = new Harmony("aasb.test.routing-pockets");
        _h.Patch(AccessTools.Method(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.EndCurrentJob)), prefix: new HarmonyMethod(typeof(RoutingPockets), nameof(EndPrefix)));

        Do(() =>
        {
            _phase = "mine";
            _t0 = Find.TickManager.TicksGame;
            map.designationManager.AddDesignation(new Designation(rock, DesignationDefOf.Mine));
            Speed(TimeSpeed.Fast);
        });
        Until("mine", () => !(rock.GetEdifice(map) is Mineable) || Find.TickManager.TicksGame - _t0 > 4000, 9000);
        Do(() =>
        {
            c.Check("pocket to pocket: the rock in the other pocket is mined", !(rock.GetEdifice(map) is Mineable),
                new { ends = _ends, pawn = _pawn.Position.ToString() });
            c.Check("pocket to pocket: no ErroredPather (the old loop)", Ends("mine", "Mine", JobCondition.ErroredPather) == 0,
                new { ends = _ends });
            _pawn.workSettings.SetPriority(WorkTypeDefOf.Mining, 0);
            _pawn.jobs.StopAll();
            _pawn.DeSpawn();
            GenSpawn.Spawn(_pawn, start, map);
            _phase = "goto";
            _t0 = Find.TickManager.TicksGame;
            _pawn.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Goto, inside2));
        });
        Until("goto", () => _pawn.Position == inside2 || Find.TickManager.TicksGame - _t0 > 3000, 9000);
        Do(() =>
        {
            Speed(TimeSpeed.Paused);
            c.Check("pocket to pocket: a walk order into the other pocket arrives", _pawn.Position == inside2,
                new { pawn = _pawn.Position.ToString() });
        });
    }

    protected override void Verify(Context c)
    {
        c.Event("job-ends", _ends);
        _h?.UnpatchAll("aasb.test.routing-pockets");
        s_active = null;
    }
}

/// <summary>
/// #37 benchmark: native routing's own overhead. The same three-level map with many link pairs (32, every level) or
/// few (2), and 20 drafted colonists sent to random cells on other levels for a fixed number of ticks. Measured per path
/// search: ABNativePortals.Prepare (time and managed allocation - it builds the portal edge table per request) and
/// PathFinderJob.Execute (time, nodes expanded = cells left Closed, path length), so portal edges that distorted the
/// heuristic would show as more nodes per path cell.
/// </summary>
public abstract class RoutingBenchmark : LandingCase
{
    protected abstract bool ManyLinks { get; }

    public override string Intent => "Native routing overhead with " + (ManyLinks ? "32" : "2") + " link pairs and 20 cross-level walkers";

    private const int Walkers = 20;
    private const int RunTicks = 5000;

    private static long s_prepareCalls, s_prepareTicks, s_prepareBytes;
    private static long s_searches, s_searchTicks, s_nodes, s_pathCells, s_crossSearches, s_crossNodes, s_crossCells, s_crossTicks;
    private static Map s_map;
    private Harmony _h;
    private readonly List<Pawn> _walkers = new List<Pawn>();
    private readonly List<IntVec3> _cells = new List<IntVec3>();
    private System.Random _rng;
    private int _t0, _orders, _arrivals;
    private readonly Dictionary<Pawn, IntVec3> _goal = new Dictionary<Pawn, IntVec3>();

    public static void PreparePrefix(out (long t, long b) __state) =>
        __state = (System.Diagnostics.Stopwatch.GetTimestamp(), GC.GetAllocatedBytesForCurrentThread());

    public static void PreparePostfix((long t, long b) __state)
    {
        System.Threading.Interlocked.Increment(ref s_prepareCalls);
        System.Threading.Interlocked.Add(ref s_prepareTicks, System.Diagnostics.Stopwatch.GetTimestamp() - __state.t);
        System.Threading.Interlocked.Add(ref s_prepareBytes, GC.GetAllocatedBytesForCurrentThread() - __state.b);
    }

    public static void ExecutePrefix(out long __state) => __state = System.Diagnostics.Stopwatch.GetTimestamp();

    public static void ExecutePostfix(ref PathFinderJob __instance, long __state)
    {
        long ticks = System.Diagnostics.Stopwatch.GetTimestamp() - __state;
        var grid = __instance.calcGrid;
        int closed = 0;
        for (int i = 0; i < grid.Length; i++)
        {
            if (grid[i].status == PathFinderJob.CalcNode.Status.Closed) closed++;
        }
        int cells = __instance.path.Length;
        var map = s_map;
        bool cross = map != null && ABBands.BandOf(map, __instance.start) != ABBands.BandOf(map, __instance.destCell);
        System.Threading.Interlocked.Increment(ref s_searches);
        System.Threading.Interlocked.Add(ref s_searchTicks, ticks);
        System.Threading.Interlocked.Add(ref s_nodes, closed);
        System.Threading.Interlocked.Add(ref s_pathCells, cells);
        if (cross)
        {
            System.Threading.Interlocked.Increment(ref s_crossSearches);
            System.Threading.Interlocked.Add(ref s_crossTicks, ticks);
            System.Threading.Interlocked.Add(ref s_crossNodes, closed);
            System.Threading.Interlocked.Add(ref s_crossCells, cells);
        }
    }

    private void Order(Pawn p)
    {
        int band = ABBands.BandOf(Map, p.Position);
        for (int tries = 0; tries < 20; tries++)
        {
            var cell = _cells[_rng.Next(_cells.Count)];
            if (ABBands.BandOf(Map, cell) != band && cell.Standable(Map) && cell.GetFirstPawn(Map) == null)
            {
                _goal[p] = cell;
                p.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Goto, cell));
                _orders++;
                return;
            }
        }
    }

    protected override void Arrange(Context c)
    {
        var map = c.Map;
        s_map = map;
        SurfacePlot(14, 178);
        BasementRoom(14, 178);
        SkyPlot(14, 178);
        ABBands.CompOf(map).Open(0);
        ABBands.CompOf(map).Open(2);
        int pairs = 0;
        for (int k = 0; k < (ManyLinks ? 16 : 1); k++)
        {
            Link("AB2_LadderDown", At(22 + 10 * k, Surface, Z + 1));
            Link("AB2_LadderUp", At(27 + 10 * k, Surface, Z - 1));
            pairs += 2;
        }
        map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
        _cells.AddRange(Plot(16, 176, Basement, Z - 4, Z + 4));
        _cells.AddRange(Plot(16, 176, Surface, Z - 4, Z + 4));
        _cells.AddRange(Plot(16, 176, Sky, Z - 2, Z + 2));
        _rng = new System.Random(3701);
        for (int i = 0; i < Walkers; i++)
        {
            var p = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer,
                forceGenerateNewPawn: true, canGeneratePawnRelations: false));
            GenSpawn.Spawn(p, At(20 + 8 * i, Surface, Z + 3), map);
            p.drafter.Drafted = true;
            _walkers.Add(p);
        }
        var stitched = new List<KeyValuePair<Building_Door, Building_Door>>();
        ABWormhole.CollectPairs(map, stitched);
        var graph = AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABNativePortals"), "GraphFor").Invoke(null, new object[] { map });
        int portalEdges = ((System.Collections.ICollection)AccessTools.Field(graph.GetType(), "Links").GetValue(graph)).Count;
        c.Event("benchmark-setup", new { linkPairs = pairs, stitched = stitched.Count, portalEdges, walkers = Walkers, runTicks = RunTicks });
        // Before timing anything: every link pair built is stitched and in the native graph (both directions), so a
        // run that lost pairs cannot pass as the "many links" measurement (review).
        c.Check("benchmark setup: every link pair is stitched and has both portal edges",
            stitched.Count == pairs && portalEdges == 2 * pairs, new { pairs, stitched = stitched.Count, portalEdges });

        _h = new Harmony("aasb.test.routing-benchmark");
        _h.Patch(AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABNativePortals"), "Prepare"),
            prefix: new HarmonyMethod(typeof(RoutingBenchmark), nameof(PreparePrefix)),
            postfix: new HarmonyMethod(typeof(RoutingBenchmark), nameof(PreparePostfix)));
        _h.Patch(AccessTools.Method(typeof(PathFinderJob), nameof(PathFinderJob.Execute)),
            prefix: new HarmonyMethod(typeof(RoutingBenchmark), nameof(ExecutePrefix)),
            postfix: new HarmonyMethod(typeof(RoutingBenchmark), nameof(ExecutePostfix)));

        Do(() =>
        {
            s_prepareCalls = s_prepareTicks = s_prepareBytes = 0;
            s_searches = s_searchTicks = s_nodes = s_pathCells = s_crossSearches = s_crossNodes = s_crossCells = s_crossTicks = 0;
            _t0 = Find.TickManager.TicksGame;
            foreach (var p in _walkers) Order(p);
            Speed(TimeSpeed.Ultrafast);
        });
        Until("walk", () =>
        {
            foreach (var p in _walkers)
            {
                if (p.CurJobDef != JobDefOf.Goto)
                {
                    if (_goal.TryGetValue(p, out var g) && p.Position == g) _arrivals++;
                    Order(p);
                }
            }
            return Find.TickManager.TicksGame - _t0 >= RunTicks;
        }, 90000);
        Do(() =>
        {
            Speed(TimeSpeed.Paused);
            double us(long t) => t * 1e6 / System.Diagnostics.Stopwatch.Frequency;
            c.Event("benchmark", new
            {
                linkPairs = pairs, walkers = Walkers, ticks = Find.TickManager.TicksGame - _t0, orders = _orders, arrivals = _arrivals,
                prepare = new { calls = s_prepareCalls, totalMs = us(s_prepareTicks) / 1000.0,
                    meanUs = s_prepareCalls == 0 ? 0 : us(s_prepareTicks) / s_prepareCalls,
                    bytesPerCall = s_prepareCalls == 0 ? 0 : s_prepareBytes / s_prepareCalls },
                search = new { count = s_searches, totalMs = us(s_searchTicks) / 1000.0,
                    meanUs = s_searches == 0 ? 0 : us(s_searchTicks) / s_searches,
                    nodesPerSearch = s_searches == 0 ? 0 : (double)s_nodes / s_searches,
                    nodesPerPathCell = s_pathCells == 0 ? 0 : (double)s_nodes / s_pathCells },
                crossLevel = new { count = s_crossSearches, meanUs = s_crossSearches == 0 ? 0 : us(s_crossTicks) / s_crossSearches,
                    nodesPerSearch = s_crossSearches == 0 ? 0 : (double)s_crossNodes / s_crossSearches,
                    nodesPerPathCell = s_crossCells == 0 ? 0 : (double)s_crossNodes / s_crossCells },
            });
            c.Check("benchmark: walkers kept crossing levels", _arrivals > Walkers, new { arrivals = _arrivals, orders = _orders });
        });
    }

    protected override void Verify(Context c)
    {
        _h?.UnpatchAll("aasb.test.routing-benchmark");
        s_map = null;
    }
}

public sealed class RoutingBenchmarkMany : RoutingBenchmark { public override string Id => "routing.benchmark.many"; protected override bool ManyLinks => true; }
public sealed class RoutingBenchmarkFew : RoutingBenchmark { public override string Id => "routing.benchmark.few"; protected override bool ManyLinks => false; }

/// <summary>
/// #38 review: the hold at a link is the same delay native routing prices the crossing with
/// (ABStairAnim.TryPortalDelay). Two third-party-style links, cloned from this mod's stairs: one overriding
/// <c>portalDelayTicks</c> to 10, one named "...ServiceLadder..." with no override (stairs default, though the
/// name reads as a ladder), plus this mod's own ladder as a control. A drafted colonist crosses each; the elapsed hold
/// (crossing begun -> carried) is measured and must equal the priced delay.
/// </summary>
public sealed class RoutingPortalDelay : LandingCase
{
    public override string Id => "routing.portal-delay";

    public override string Intent => "The hold at a link equals the delay native routing prices it with, for custom links";

    private static RoutingPortalDelay s_active;
    private Harmony _h;
    private Pawn _pawn;
    private int _begun = -1, _carried = -1;
    private bool? _anim;
    private readonly List<Building_ABStairs2> _custom = new List<Building_ABStairs2>();

    public static void BeginPrefix(Pawn pawn)
    {
        if (s_active != null && pawn == s_active._pawn && s_active._begun < 0)
            s_active._begun = Find.TickManager.TicksGame;
    }

    public static void ObserveArrival(Pawn p)
    {
        if (s_active != null && p == s_active._pawn && s_active._begun >= 0 && s_active._carried < 0
            && ABBands.BandOf(p.Map, p.Position) == 0)
            s_active._carried = Find.TickManager.TicksGame;
    }

    /// <summary>A link def as another mod would ship it: this mod's stairs, renamed, with its own extension. Not added
    /// to the DefDatabase (its far end is this mod's AB2_StairsUp); the things made from it are destroyed before the
    /// reload so nothing saves a reference to it.</summary>
    private static ThingDef CustomLink(ThingDef source, string defName, int portalDelayTicks)
    {
        var clone = AccessTools.Method(typeof(object), "MemberwiseClone");
        var def = (ThingDef)clone.Invoke(source, null);
        def.defName = defName;
        def.modExtensions = source.modExtensions.Select(e =>
        {
            if (!(e is ABBandStairsExt ext)) return e;
            var copy = (ABBandStairsExt)clone.Invoke(ext, null);
            copy.portalDelayTicks = portalDelayTicks;
            return (DefModExtension)copy;
        }).ToList();
        return def;
    }

    private static int PricedDelay(Building_Door link)
    {
        object[] args = { link, 0 };
        bool ok = (bool)AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABStairAnim"), "TryPortalDelay",
            new[] { typeof(Building_Door), typeof(int).MakeByRefType() }).Invoke(null, args);
        return ok ? (int)args[1] : -1;
    }

    /// <summary>The delay stored on the native graph's DIRECTED edge near -> far (-1 when there is no such edge).</summary>
    private static int EdgeDelay(Map map, Building_Door near, Building_Door far)
    {
        var portals = AccessTools.TypeByName("AsAboveSoBelow.ABNativePortals");
        var graph = AccessTools.Method(portals, "GraphFor").Invoke(null, new object[] { map });
        foreach (var link in (System.Collections.IEnumerable)AccessTools.Field(graph.GetType(), "Links").GetValue(graph))
        {
            var t = link.GetType();
            if (AccessTools.Field(t, "Near").GetValue(link) == near && AccessTools.Field(t, "Far").GetValue(link) == far)
                return (int)AccessTools.Field(t, "Delay").GetValue(link);
        }
        return -1;
    }

    private Building_ABStairs2 Spawn(ThingDef def, IntVec3 at)
    {
        var thing = ThingMaker.MakeThing(def, GenStuff.DefaultStuffFor(def));
        thing.SetFactionDirect(Faction.OfPlayer);
        return (Building_ABStairs2)GenSpawn.Spawn(thing, at, Map, Rot4.North);
    }

    private static void CheckTransitPose(Context c, Pawn pawn, string label, MethodInfo drawParms,
        ABStairAnim.ClipPose pose)
    {
        var root = pawn.Position.ToVector3Shifted();
        var facing = pawn.Rotation;
        PawnDrawParms Sample(PawnRenderFlags flags) => (PawnDrawParms)drawParms.Invoke(pawn.Drawer.renderer,
            new object[] { root, 13f, facing, RotDrawMode.Fresh, flags });
        bool Same(Matrix4x4 a, Matrix4x4 b) => Enumerable.Range(0, 4)
            .All(i => (a.GetColumn(i) - b.GetColumn(i)).sqrMagnitude < 0.000001f);
        var neutral = Matrix4x4.TRS(root + pawn.ageTracker.CurLifeStage.bodyDrawOffset,
            Quaternion.AngleAxis(13f, Vector3.up), Vector3.one);
        var expected = neutral * Matrix4x4.TRS(new Vector3(pose.offX, 0, pose.offZ),
            Quaternion.Euler(0, pose.rot, 0), new Vector3(pose.sx, 1, pose.sz));
        var live = Sample(PawnRenderFlags.None);
        var portrait = Sample(PawnRenderFlags.Portrait);
        var cache = Sample(PawnRenderFlags.Cache);
        c.Check(label + " live draw uses the clip pose and facing",
            !Same(neutral, expected) && Same(live.matrix, expected)
            && live.facing == (pose.facing == ABStairAnim.FaceNone ? facing : new Rot4(pose.facing)));
        c.Check(label + " portrait and cache-bake parameters are neutral",
            Same(portrait.matrix, neutral) && portrait.facing == facing
            && Same(cache.matrix, neutral) && cache.facing == facing);
    }

    protected override void Arrange(Context c)
    {
        var map = c.Map;
        SurfacePlot(14, 110);
        BasementRoom(14, 110);
        ABBands.CompOf(map).Open(0);
        var stairs = c.Def<ThingDef>("AB2_StairsDown");
        var quick = Spawn(CustomLink(stairs, "AB2Test_QuickStairsDown", 10), At(30, Surface));
        var service = Spawn(CustomLink(stairs, "AB2Test_ServiceLadderDown", 0), At(65, Surface));
        _custom.Add(quick);
        _custom.Add(service);
        var ladder = Link("AB2_LadderDown", At(100, Surface));
        map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
        _anim = ABMod.Settings.transitAnim;
        ABMod.Settings.transitAnim = true;

        var cases = new[] { ("override 10", (Building_ABStairs2)quick, 10), ("no override, named ServiceLadder", service, 90),
            ("this mod's ladder", ladder, 110) };
        c.Check("setup: every link linked, and each prices the delay expected for it",
            cases.All(x => Linked(x.Item2) && PricedDelay(x.Item2) == x.Item3),
            new { priced = cases.Select(x => x.Item1 + " " + PricedDelay(x.Item2) + " linked " + Linked(x.Item2)).ToList() });
        // The delay on each DIRECTED edge (review): near -> far carries the near end's delay. The 10-tick override's far
        // end is this mod's stairs (90), so a bug that stored the far end's delay on the near end's edge reads 90 here.
        c.Check("setup: the native graph's near -> far edge of each link stores that link's delay",
            cases.All(x => EdgeDelay(map, x.Item2, Far(x.Item2)) == x.Item3),
            new { edges = cases.Select(x => x.Item1 + " near->far " + EdgeDelay(map, x.Item2, Far(x.Item2))
                + " far->near " + EdgeDelay(map, Far(x.Item2), x.Item2)).ToList() });
        c.Check("setup: the override's reverse edge (far -> near) stores the far end's own delay, not the override",
            EdgeDelay(map, Far(quick), quick) == PricedDelay(Far(quick)) && PricedDelay(Far(quick)) != 10,
            new { reverse = EdgeDelay(map, Far(quick), quick), farPriced = PricedDelay(Far(quick)) });

        _pawn = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer,
            forceGenerateNewPawn: true, canGeneratePawnRelations: false));
        GenSpawn.Spawn(_pawn, At(20, Surface, Z + 4), map);
        _pawn.drafter.Drafted = true;

        s_active = this;
        _h = new Harmony("aasb.test.routing-portal-delay");
        var pather = AccessTools.TypeByName("AsAboveSoBelow.ABWormholePather");
        _h.Patch(AccessTools.Method(pather, "CarryNative"),
            prefix: new HarmonyMethod(typeof(RoutingPortalDelay), nameof(BeginPrefix)));
        _h.Patch(AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABStairAnim"), "NotifyCarried"),
            prefix: new HarmonyMethod(typeof(RoutingPortalDelay), nameof(ObserveArrival)));

        bool verifyPose = c.Parameter("transitDraw", "0") == "1";
        MethodInfo drawParms = verifyPose ? AccessTools.DeclaredMethod(typeof(PawnRenderer), "GetDrawParms") : null;
        foreach (var (name, link, expected) in cases)
        {
            var near = link;
            var far = Far(near);
            int t0 = 0;
            bool sampledEntry = false, sampledEmerge = false;
            IntVec3 start = near.Position + new IntVec3(-3, 0, 3);
            IntVec3 goal = far.Position + new IntVec3(3, 0, -3);
            Do(() =>
            {
                _pawn.jobs.StopAll();
                _pawn.Position = start;
                _pawn.Notify_Teleported(false, true);
                _begun = _carried = -1;
                t0 = Find.TickManager.TicksGame;
                _pawn.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Goto, goal));
                Speed(TimeSpeed.Normal);
            });
            Until("cross " + name, () =>
            {
                if (verifyPose && ABStairAnim.TryGetPose(_pawn, out var pose)
                    && (Mathf.Abs(pose.offX) + Mathf.Abs(pose.offZ) + Mathf.Abs(pose.rot)
                        + Mathf.Abs(pose.sx - 1) + Mathf.Abs(pose.sz - 1) > 0.02f))
                {
                    if (!sampledEntry && _begun >= 0 && _carried < 0)
                    {
                        sampledEntry = true;
                        CheckTransitPose(c, _pawn, name + " entry", drawParms, pose);
                    }
                    if (!sampledEmerge && _carried >= 0)
                    {
                        sampledEmerge = true;
                        CheckTransitPose(c, _pawn, name + " emerge", drawParms, pose);
                    }
                }
                return _pawn.Position == goal || Find.TickManager.TicksGame - t0 > 2500;
            }, 6000);
            Do(() =>
            {
                Speed(TimeSpeed.Paused);
                int held = _begun >= 0 && _carried >= 0 ? _carried - _begun : -1;
                c.Event("portal-delay", new { link = name, priced = PricedDelay(near), held, begun = _begun, carried = _carried });
                c.Check(name + ": the colonist crossed and arrived", _pawn.Position == goal, new { at = _pawn.Position.ToString(), goal = goal.ToString() });
                if (verifyPose)
                    c.Check(name + " sampled both real crossing phases", sampledEntry && sampledEmerge);
                int edge = EdgeDelay(map, near, far);
                c.Check(name + ": the elapsed hold equals the delay on the near -> far edge (" + expected + " ticks)",
                    edge == expected && held >= edge && held <= edge + 1, new { held, edge, priced = PricedDelay(near), expected });
            });
        }
        Do(() =>
        {
            // Nothing made from the unregistered defs may be saved.
            foreach (var l in _custom)
            {
                var far = Far(l);
                if (l.Spawned) l.Destroy();
                if (far != null && far.Spawned) far.Destroy();
            }
        });
    }

    public override void Teardown(Context c)
    {
        _h?.UnpatchAll("aasb.test.routing-portal-delay");
        s_active = null;
        if (_anim.HasValue) ABMod.Settings.transitAnim = _anim.Value;
        base.Teardown(c);
    }
}

/// <summary>
/// #39 review: a shambler's cross-level probe must ask native routing with the shambler in the TraverseParms, so a link
/// the shambler may not pass is not offered. The only route to a colonist on the surface is one ladder; a hostile pawn in
/// the basement stands in for the shambler (ABShamblerCrossLevel.TryAnswer only needs a non-player pawn), and the ladder
/// is made impassable to it. No AttackMelee may be issued; the failure is cached, so asking again runs no new search.
/// </summary>
public sealed class ShamblerForbiddenLink : LandingCase
{
    public override string Id => "routing.shambler-forbidden-link";

    public override string Intent => "A shambler's only route uses a link it may not pass: no attack, failure cached, no repeated search";

    private static Pawn s_denied;
    private static Building_Door s_link;
    private static int s_searches;
    private Harmony _h;

    public static void PassPostfix(Building_Door __instance, Pawn p, ref bool __result)
    {
        if (s_denied != null && p == s_denied && __instance == s_link) __result = false;
    }

    public static void SearchPrefix() => s_searches++;

    protected override void Arrange(Context c)
    {
        var map = c.Map;
        SurfacePlot(14, 110);
        BasementRoom(14, 110);
        ABBands.CompOf(map).Open(0);
        var ladder = Link("AB2_LadderDown", At(40, Surface));
        map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
        var target = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer,
            forceGenerateNewPawn: true, canGeneratePawnRelations: false));
        GenSpawn.Spawn(target, At(50, Surface, Z + 3), map);
        var enemy = Find.FactionManager.AllFactions.FirstOrDefault(f => f.HostileTo(Faction.OfPlayer) && f.def.humanlikeFaction && !f.Hidden)
            ?? throw new Unsupported("no hostile humanlike faction");
        var shamblerAt = At(46, Basement);
        Pawn shambler = null;

        _h = new Harmony("aasb.test.shambler-forbidden-link");
        _h.Patch(AccessTools.Method(typeof(Building_Door), nameof(Building_Door.CanPhysicallyPass)),
            postfix: new HarmonyMethod(typeof(ShamblerForbiddenLink), nameof(PassPostfix)));
        _h.Patch(AccessTools.Method(typeof(PathFinder), nameof(PathFinder.FindPathNow), new[]
            {
                typeof(IntVec3), typeof(LocalTargetInfo), typeof(TraverseParms), typeof(PathFinderCostTuning?),
                typeof(PathEndMode), typeof(PathRequest.IPathGridCustomizer)
            }), prefix: new HarmonyMethod(typeof(ShamblerForbiddenLink), nameof(SearchPrefix)));

        Do(() =>
        {
            // Spawned in the same step it is asked in, paused, so nothing has ticked it in between.
            Speed(TimeSpeed.Paused);
            shambler = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Villager, enemy,
                forceGenerateNewPawn: true, canGeneratePawnRelations: false));
            GenSpawn.Spawn(shambler, shamblerAt, map);
            ABShamblerCrossLevel.ResetForNewGame();
            ABShamblerCrossLevel.ResetCounters();
            var inputs = new
            {
                broken = ABShamblerCrossLevel.broken, spawned = shambler.Spawned, targetSpawned = target.Spawned,
                sameMap = shambler.Map == target.Map, shamblerBand = ABBands.BandOf(map, shambler.Position),
                targetBand = ABBands.BandOf(map, target.Position), at = shambler.Position.ToString(),
                faction = shambler.Faction?.Name
            };
            c.Event("shambler-inputs", inputs);
            bool answered = ABShamblerCrossLevel.TryAnswer(shambler, target, out Job job, out bool drop);
            c.Check("control: with the ladder passable, the shambler is sent to attack across levels",
                answered && job?.def == JobDefOf.AttackMelee && !drop, new { answered, job = job?.def?.defName, drop, inputs });

            s_link = ladder;
            s_denied = shambler;
            int dropped = ABShamblerCrossLevel.targetsDropped, sent = ABShamblerCrossLevel.sentAtTarget + ABShamblerCrossLevel.sentAtBlocker;
            answered = ABShamblerCrossLevel.TryAnswer(shambler, target, out job, out drop);
            c.Check("forbidden: with its only link impassable to it, no AttackMelee is issued and the target is dropped",
                answered && job == null && drop && ABShamblerCrossLevel.targetsDropped == dropped + 1
                && ABShamblerCrossLevel.sentAtTarget + ABShamblerCrossLevel.sentAtBlocker == sent,
                new { answered, job = job?.def?.defName, drop, dropped = ABShamblerCrossLevel.targetsDropped - dropped });

            int searches = s_searches, hits = ABShamblerCrossLevel.dropCacheHits;
            for (int i = 0; i < 5; i++)
                ABShamblerCrossLevel.TryAnswer(shambler, target, out job, out drop);
            c.Check("forbidden: asking again answers from the failure cache, with no new search",
                s_searches == searches && ABShamblerCrossLevel.dropCacheHits == hits + 5 && job == null && drop,
                new { newSearches = s_searches - searches, cacheHits = ABShamblerCrossLevel.dropCacheHits - hits });
            s_denied = null;
            s_link = null;
            shambler.Destroy();
        });
    }

    protected override void Verify(Context c)
    {
        _h?.UnpatchAll("aasb.test.shambler-forbidden-link");
        s_denied = null;
        s_link = null;
    }
}

/// <summary>
/// #37 footprint-only landings, in game: each far end lands sealed in solid rock (only its own footprint is carved),
/// the ring of rock around it is designated through the real Mine designator, and three unattended miners per far end dig it out
/// - landing on the link's own footprint (no exit yet), mining from there, then from the dug cells - and are finally
/// ordered back up. Several sealed pockets on the same floor and no elevator in the combined case.
/// </summary>
public abstract class DigOut : LandingCase
{
    protected abstract (string name, string def, int x)[] Sites { get; }

    public override string Intent => "Footprint-only far ends dug out by unattended miners: " + string.Join(", ", Sites.Select(s => s.name));

    private sealed class DigSite
    {
        public string Name;
        public Building_ABStairs2 Near, Far;
        public CellRect Foot;
        public List<IntVec3> Ring;
    }

    private static DigOut s_active;
    private Harmony _h;
    private readonly List<DigSite> _sites = new List<DigSite>();
    private readonly List<Pawn> _pawns = new List<Pawn>();
    private readonly Dictionary<string, int> _ends = new Dictionary<string, int>();
    private readonly Dictionary<Pawn, (IntVec3 pos, int since)> _still = new Dictionary<Pawn, (IntVec3, int)>();
    private readonly HashSet<string> _minedFromFoot = new HashSet<string>();
    /// <summary>The miners actually seen on the far (basement) level: only these crossed, so only these must come back.</summary>
    private readonly HashSet<Pawn> _crossed = new HashSet<Pawn>();
    private int _farBand = -1;
    private readonly HashSet<string> _shot = new HashSet<string>();
    private int _maxStill, _t0;
    private string _phase = "dig";

    public static void EndPrefix(Pawn_JobTracker __instance, JobCondition condition)
    {
        var self = s_active;
        var job = __instance.curJob;
        if (self == null || job == null) return;
        var pawn = self._pawns.FirstOrDefault(p => p.jobs == __instance);
        if (pawn == null) return;
        var key = self._phase + "|" + job.def.defName + "|" + condition;
        self._ends[key] = (self._ends.TryGetValue(key, out var n) ? n : 0) + 1;
    }

    private int Ends(string phase, string jobDef, JobCondition condition) =>
        _ends.TryGetValue(phase + "|" + jobDef + "|" + condition, out var n) ? n : 0;

    private Pawn Miner(Context c, IntVec3 at)
    {
        for (var i = 0; i < 40; i++)
        {
            var p = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer,
                forceGenerateNewPawn: true, canGeneratePawnRelations: false));
            if (p.WorkTypeIsDisabled(WorkTypeDefOf.Mining)) { Find.WorldPawns.PassToWorld(p, PawnDiscardDecideMode.Discard); continue; }
            GenSpawn.Spawn(p, at, c.Map);
            p.workSettings.EnableAndInitialize();
            foreach (var w in DefDatabase<WorkTypeDef>.AllDefs) if (!p.WorkTypeIsDisabled(w)) p.workSettings.SetPriority(w, w == WorkTypeDefOf.Mining ? 1 : 0);
            p.skills.GetSkill(SkillDefOf.Mining).Level = 12;
            return p;
        }
        throw new Unsupported("no colonist able to mine");
    }

    private IntVec3 Home(int i) => At(46 + 2 * i, Surface, Z + 4);

    private void Sample()
    {
        int now = Find.TickManager.TicksGame;
        foreach (var p in _pawns)
        {
            if (_phase == "dig" && p.Spawned && ABBands.BandOf(Map, p.Position) == _farBand) _crossed.Add(p);
            if (!_still.TryGetValue(p, out var st) || st.pos != p.Position) _still[p] = (p.Position, now);
            else if (p.CurJobDef == JobDefOf.Mine || p.CurJobDef == JobDefOf.Goto) _maxStill = Math.Max(_maxStill, now - st.since);
            if (p.CurJobDef == JobDefOf.Mine)
            {
                var on = _sites.FirstOrDefault(s => s.Foot.Contains(p.Position));
                if (on != null && _phase == "dig") _minedFromFoot.Add(on.Name);
                if (on != null && _shot.Add(on.Name))
                {
                    View(p.Position, 5f, false);
                    Shot("dig-out-" + on.Name.Replace(' ', '-') + "-miner-on-the-link");
                }
            }
        }
    }

    protected override void Arrange(Context c)
    {
        var map = c.Map;
        SurfacePlot(14, 110);
        BasementRock(14, 110);
        ABBands.CompOf(map).Open(0);
        foreach (var (name, def, x) in Sites)
        {
            var near = Link(def, At(x, Surface));
            var far = Far(near);
            var site = new DigSite { Name = name, Near = near, Far = far, Foot = far?.OccupiedRect() ?? CellRect.Empty };
            site.Ring = site.Foot.ExpandedBy(1).ClipInsideMap(map).Cells.Where(cell => !site.Foot.Contains(cell)).ToList();
            _sites.Add(site);
        }
        map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
        c.Check("every far end linked, footprint only, sealed in rock",
            _sites.All(s => s.Far != null && s.Ring.All(cell => cell.GetEdifice(map) is Mineable)),
            new { sites = _sites.Select(s => s.Name + " " + s.Foot + " rock " + s.Ring.Count(cell => cell.GetEdifice(map) is Mineable) + "/" + s.Ring.Count) });
        for (var i = 0; i < 3 * Sites.Length; i++) _pawns.Add(Miner(c, Home(i)));
        _farBand = ABBands.BandOf(map, _sites[0].Far.Position);

        var mine = new Designator_Mine();
        ABBandView.SetBand(map, 0, false);
        int designated = 0;
        foreach (var s in _sites)
        {
            foreach (var cell in s.Ring)
            {
                if (mine.CanDesignateCell(cell).Accepted)
                {
                    mine.DesignateSingleCell(cell);
                    designated++;
                }
            }
        }
        ABBandView.SetBand(map, 1, false);
        c.Check("the whole ring around every far end can be designated", designated == _sites.Sum(s => s.Ring.Count),
            new { designated, ring = _sites.Sum(s => s.Ring.Count) });

        s_active = this;
        _h = new Harmony("aasb.test.dig-out");
        _h.Patch(AccessTools.Method(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.EndCurrentJob)),
            prefix: new HarmonyMethod(typeof(DigOut), nameof(EndPrefix)));
        Do(() => { _t0 = Find.TickManager.TicksGame; Speed(TimeSpeed.Ultrafast); });
        Until("dig", () =>
        {
            Sample();
            bool done = map.designationManager.AllDesignations.All(d => d.def != DesignationDefOf.Mine);
            return done || Find.TickManager.TicksGame - _t0 > 9500;
        }, 90000);
        Do(() =>
        {
            Speed(TimeSpeed.Paused);
            int left = _sites.Sum(s => s.Ring.Count(cell => cell.GetEdifice(map) is Mineable));
            c.Event("dig", new { ticks = Find.TickManager.TicksGame - _t0, left, ends = _ends, maxStillTicks = _maxStill, minedFrom = _minedFromFoot.ToList() });
            c.Check("dig-out: every ring rock around every far end is mined", left == 0, new { left });
            c.Check("dig-out: no Mine job ended Incompletable or ErroredPather (no loop)",
                Ends("dig", "Mine", JobCondition.Incompletable) == 0 && Ends("dig", "Mine", JobCondition.ErroredPather) == 0,
                new { ends = _ends });
            // Sealed in rock, the footprint is the only cell a miner can stand on, so a Mine job worked from it means
            // the arrival landed there and dug its way out from it.
            c.Check("dig-out: a miner landed on each sealed far end's footprint and mined from it",
                _sites.All(s => _minedFromFoot.Contains(s.Name)), new { minedFrom = _minedFromFoot.ToList() });
            c.Check("dig-out: nobody stood still on a Mine or Goto job for more than 6000 ticks", _maxStill <= 6000,
                new { maxStill = _maxStill });
            _phase = "home";
            for (var i = 0; i < _pawns.Count; i++)
            {
                _pawns[i].workSettings.SetPriority(WorkTypeDefOf.Mining, 0);
                // Drafted, so a miner home first does not wander off while the others are still on their way.
                _pawns[i].drafter.Drafted = true;
                _pawns[i].jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Goto, Home(i)));
            }
            _t0 = Find.TickManager.TicksGame;
            Speed(TimeSpeed.Ultrafast);
        });
        Until("home", () => _pawns.Select((p, i) => p.Position == Home(i)).All(x => x) || Find.TickManager.TicksGame - _t0 > 3000, 40000);
        Do(() =>
        {
            Speed(TimeSpeed.Paused);
            // Explicitly per pawn that crossed (review): a miner that never left the surface proves nothing about the return.
            var crossed = _pawns.Select((p, i) => (p, i)).Where(x => _crossed.Contains(x.p)).ToList();
            c.Check("dig-out: miners reached the far level, at least one per sealed far end",
                crossed.Count >= _sites.Count, new { crossed = crossed.Select(x => x.p.LabelShort).ToList(), sites = _sites.Count });
            foreach (var (p, i) in crossed)
            {
                c.Check("dig-out: " + p.LabelShort + ", who crossed to the far level, came back up to their home cell",
                    p.Spawned && ABBands.BandOf(map, p.Position) != _farBand && p.Position == Home(i),
                    new { at = p.Position.ToString(), home = Home(i).ToString() });
            }
        });
        foreach (var s in _sites)
        {
            var site = s;
            Do(() => View(site.Far.Position, 5f));
            Do(() => Shot("dig-out-" + site.Name.Replace(' ', '-') + "-dug"));
        }
    }

    protected override void Verify(Context c)
    {
        _h?.UnpatchAll("aasb.test.dig-out");
        s_active = null;
        c.Check("screenshots taken", Shots.Count >= _sites.Count, new { shots = Shots });
    }
}

public sealed class DigOutLadder : DigOut { public override string Id => "landing.dig-out.ladder"; protected override (string, string, int)[] Sites => new[] { ("ladder", "AB2_LadderDown", 30) }; }
public sealed class DigOutStairs : DigOut { public override string Id => "landing.dig-out.stairs"; protected override (string, string, int)[] Sites => new[] { ("stairs", "AB2_StairsDown", 30) }; }
public sealed class DigOutRamp : DigOut { public override string Id => "landing.dig-out.ramp"; protected override (string, string, int)[] Sites => new[] { ("vehicle ramp", "AB2_VehicleRampDown", 30) }; }
public sealed class DigOutGrand : DigOut { public override string Id => "landing.dig-out.grand"; protected override (string, string, int)[] Sites => new[] { ("grand stairs", "AB2_GrandStairsDown", 30) }; }
public sealed class DigOutPockets : DigOut
{
    public override string Id => "landing.dig-out.pockets";
    protected override (string, string, int)[] Sites => new[] { ("ladder", "AB2_LadderDown", 30), ("stairs", "AB2_StairsDown", 55), ("grand stairs", "AB2_GrandStairsDown", 80) };
}

/// <summary>
/// #40 review: excavation places its yield as vanilla mining does - GenPlace Near the dug cell on the far floor, then
/// Near the near link on its floor, each kept to its own level, off the link tiles and planned landings - and what finds
/// no room is not spawned, with a message. Steel's yield is forced to four stacks under a 1x1 ladder in a solid vein.
/// Ample room: every unit placed, none on a link tile, all on the two link levels. Saturated (every cell either
/// placement could reach already holds an item): every existing item untouched, the excess not spawned, the message
/// shown, nothing on another level.
/// </summary>
public sealed class LandingYieldOverflow : LandingCase
{
    public override string Id => "landing.yield-overflow";

    public override string Intent => "Excavation yield placed as vanilla mining: on its levels with room, not spawned (with a message) without";

    private static List<Thing> Steel(Map map) => map.listerThings.ThingsOfDef(ThingDefOf.Steel).ToList();

    private static List<string> LiveMessages()
    {
        var field = AccessTools.Field(typeof(Messages), "liveMessages");
        var list = field?.GetValue(null) as System.Collections.IEnumerable;
        var texts = new List<string>();
        if (list == null) return texts;
        foreach (var m in list)
        {
            var text = AccessTools.Field(m.GetType(), "text")?.GetValue(m);
            texts.Add(text?.ToString() ?? "");
        }
        return texts;
    }

    /// <summary>Fills every cell vanilla's own Near placement would accept from <paramref name="centre"/> on its level:
    /// full stacks of wood logs (so nothing merges) placed through GenPlace until it refuses, never on
    /// <paramref name="skip"/>.</summary>
    private List<Thing> Saturate(Map map, IntVec3 centre, IEnumerable<IntVec3> skipCells)
    {
        var bands = ABBands.CompOf(map);
        var rect = bands.RectOfBand(bands.BandOf(centre));
        var skip = new HashSet<IntVec3>(skipCells);
        var logs = new List<Thing>();
        for (int k = 0; k < 4000; k++)
        {
            var log = ThingMaker.MakeThing(ThingDefOf.WoodLog);
            log.stackCount = ThingDefOf.WoodLog.stackLimit;
            if (!GenPlace.TryPlaceThing(log, centre, map, ThingPlaceMode.Near, out Thing placed, null,
                    cell => rect.Contains(cell) && !bands.InGutter(cell) && !skip.Contains(cell)))
                break;
            logs.Add(placed);
        }
        return logs;
    }

    protected override void Arrange(Context c)
    {
        var map = c.Map;
        SurfacePlot(14, 110);
        BasementRock(14, 110, "MineableSteel");
        ABBands.CompOf(map).Open(0);
        var vein = c.Def<ThingDef>("MineableSteel").building;
        int yield0 = vein.mineableYield;
        float chance0 = vein.mineableDropChance;
        try
        {
            vein.mineableYield = 4 * ThingDefOf.Steel.stackLimit - 10;
            vein.mineableDropChance = 1f;
            int expected = vein.EffectiveMineableYield;
            int stacks = (expected + ThingDefOf.Steel.stackLimit - 1) / ThingDefOf.Steel.stackLimit;
            int farBand = ABBands.BandOf(map, At(40, Basement)), nearBand = ABBands.BandOf(map, At(40, Surface));

            // ---- ample room: the near floor is open.
            var before = Steel(map).Select(t => t.thingIDNumber).ToHashSet();
            int lost0 = ABLinkLanding.YieldNotPlaced;
            var ladder = Link("AB2_LadderDown", At(40, Surface));
            var far = Far(ladder);
            var placed = Steel(map).Where(t => !before.Contains(t.thingIDNumber)).ToList();
            var links = ladder.OccupiedRect().Cells.Concat(far.OccupiedRect().Cells).ToList();
            c.Event("ample", new { expected, stacks, placed = placed.Select(t => t.Position + " band " + ABBands.BandOf(map, t.Position) + " x" + t.stackCount).ToList() });
            c.Check("ample: linked, the far end dug in the vein (footprint only)", Linked(ladder) && far != null
                && CellRect.CenteredOn(far.Position, 1).Cells.Where(x => x != far.Position).All(x => x.GetEdifice(map) is Mineable));
            c.Check("ample: every unit of the multi-stack yield is placed, none lost", stacks > 1
                && placed.Sum(t => t.stackCount) == expected && ABLinkLanding.YieldNotPlaced == lost0,
                new { expected, placed = placed.Sum(t => t.stackCount), notPlaced = ABLinkLanding.YieldNotPlaced - lost0 });
            c.Check("ample: no stack on a link tile, every stack on one of the two link levels",
                placed.All(t => !links.Contains(t.Position))
                && placed.All(t => ABBands.BandOf(map, t.Position) == farBand || ABBands.BandOf(map, t.Position) == nearBand),
                new { placed = placed.Select(t => t.Position + " band " + ABBands.BandOf(map, t.Position)).ToList() });

            // ---- wipe (review): a modded yield that is impassable with surfaceType None wipes the items under it when
            // spawned. A shelf beside the near link holds wood with a free slot - vanilla's checks accept that cell - and
            // every other cell either placement could reach holds an item. The shelf's wood must survive.
            var boulder = (ThingDef)AccessTools.Method(typeof(object), "MemberwiseClone").Invoke(c.Def<ThingDef>("ChunkGranite"), null);
            boulder.defName = "AB2Test_ImpassableYield";
            boulder.passability = Traversability.Impassable;
            boulder.surfaceType = SurfaceType.None;
            var shelfDef = DefDatabase<ThingDef>.GetNamedSilentFail("Shelf") ?? throw new Unsupported("no Shelf def");
            var thing0 = vein.mineableThing;
            int veinYield = vein.mineableYield;
            vein.mineableThing = boulder;
            vein.mineableYield = 1;
            try
            {
                var wipeAt = At(65, Surface);
                var shelf = ThingMaker.MakeThing(shelfDef, ThingDefOf.WoodLog);
                shelf.SetFactionDirect(Faction.OfPlayer);
                GenSpawn.Spawn(shelf, wipeAt + new IntVec3(2, 0, 0), map, Rot4.North);
                var store = (shelf as IStoreSettingsParent)?.GetStoreSettings();
                store?.filter.SetAllow(boulder, true);
                store?.filter.SetAllow(ThingDefOf.WoodLog, true);
                // Everything vanilla would accept around both placements is filled first, the shelf excluded; then the
                // shelf gets its wood, one stack per cell, leaving its other slots free.
                var keepOut = shelf.OccupiedRect().Cells.Concat(new[] { wipeAt }).ToList();
                var others = Saturate(map, wipeAt, keepOut).Concat(Saturate(map, At(65, Basement), new[] { At(65, Basement) })).ToList();
                var shelved = shelf.OccupiedRect().Cells.Select(cell =>
                {
                    var wood = ThingMaker.MakeThing(ThingDefOf.WoodLog);
                    wood.stackCount = 5;
                    return GenSpawn.Spawn(wood, cell, map);
                }).ToList();

                // What vanilla's own spot check says about the yield on each shelf cell (diagnostic).
                var probe = ThingMaker.MakeThing(boulder);
                var quality = AccessTools.Method(typeof(GenPlace), "PlaceSpotQualityAt");
                var shelfQuality = shelf.OccupiedRect().Cells.Select(cell =>
                {
                    try
                    {
                        var ps = quality.GetParameters();
                        var args = ps.Select(pi => pi.Name switch
                        {
                            "c" => (object)cell, "rot" => Rot4.North, "map" => map, "thing" => probe, "center" => cell,
                            "allowStacking" => true, _ => pi.HasDefaultValue ? pi.DefaultValue : null
                        }).ToArray();
                        return cell + " " + quality.Invoke(null, args);
                    }
                    catch (Exception ex) { return cell + " " + ex.GetType().Name; }
                }).ToList();
                c.Event("wipe-probe", new { shelfPassability = shelfDef.passability.ToString(), shelfQuality,
                    wipes = GenSpawn.SpawningWipes(boulder, ThingDefOf.WoodLog), walkable = shelf.Position.Walkable(map) });
                // The guard itself, directly: a storage cell whose own spot check accepted this yield would lose its wood
                // (vanilla 1.7's shelf rates it Unusable - see wipe-probe - but a modded storage need not).
                var spot = AccessTools.Method(typeof(ABLinkLanding), "YieldSpotAllowed");
                var bandsComp = ABBands.CompOf(map);
                var surfaceRect = bandsComp.RectOfBand(bandsComp.BandOf(wipeAt));
                bool Spot(ThingDef d, IntVec3 cell) => (bool)spot.Invoke(null, new object[]
                    { map, bandsComp, d, d.defaultPlacingRot, cell, surfaceRect, CellRect.SingleCell(At(65, Basement)), CellRect.SingleCell(wipeAt) });
                var emptyCell = At(65, Surface, Z + 6);
                foreach (var t in emptyCell.GetThingList(map).Where(t => t.def.category == ThingCategory.Item).ToList()) t.Destroy();
                c.Check("wipe guard: a shelf cell holding wood is refused for an impassable surfaceType-None yield (it would wipe the wood)",
                    GenSpawn.SpawningWipes(boulder, ThingDefOf.WoodLog) && !Spot(boulder, shelf.Position));
                c.Check("wipe guard: the same shelf cell is allowed for an ordinary chunk, and an empty cell for the impassable yield",
                    Spot(c.Def<ThingDef>("ChunkGranite"), shelf.Position) && Spot(boulder, emptyCell),
                    new { chunkOnShelf = Spot(c.Def<ThingDef>("ChunkGranite"), shelf.Position), boulderOnEmpty = Spot(boulder, emptyCell) });
                // Refill the emptied cell so the scenario stays saturated; the survival snapshot is taken after this, just
                // before the link is placed, so the refill cannot swap a snapshotted thing's identity (review).
                others.AddRange(Saturate(map, wipeAt, keepOut));
                var kept = shelved.Concat(others).Where(t => t.Spawned).Select(t => (t, t.Position, t.stackCount)).ToList();
                int wipeLost0 = ABLinkLanding.YieldNotPlaced;
                var wipeLink = Link("AB2_LadderDown", wipeAt);
                // By reference: the clone shares ChunkGranite's index, so a def-keyed lister would also return natural chunks.
                var boulders = map.listerThings.AllThings.Where(t => ReferenceEquals(t.def, boulder)).ToList();
                c.Event("wipe", new { shelf = shelf.OccupiedRect().ToString(), shelved = shelved.Select(t => t.Position + " x" + t.stackCount + " spawned " + t.Spawned).ToList(),
                    others = others.Count, boulders = boulders.Select(t => t.Position.ToString()).ToList(), notPlaced = ABLinkLanding.YieldNotPlaced - wipeLost0 });
                c.Check("wipe: linked, a shelf with wood and free slots beside the near ladder", Linked(wipeLink) && store != null
                    && shelved.All(t => t.Spawned) && shelf.OccupiedRect().Cells.Any(x => x.GetThingList(map).Count(t => t.def.category == ThingCategory.Item) < 3));
                c.Check("wipe: the shelf's wood and every other existing item survive (same thing, cell and count)",
                    kept.All(x => x.t.Spawned && !x.t.Destroyed && x.t.Position == x.Position && x.t.stackCount == x.stackCount),
                    new { lost = kept.Where(x => !x.t.Spawned || x.t.Destroyed).Select(x => x.t.def.defName + " at " + x.Position).ToList() });
                c.Check("wipe: the impassable yield was not placed over any item - with no other room it is not spawned",
                    boulders.All(t => t.Position.GetThingList(map).All(o => o == t || o.def.category != ThingCategory.Item))
                    && boulders.Count == 0 && ABLinkLanding.YieldNotPlaced - wipeLost0 == 1,
                    new { boulders = boulders.Select(t => t.Position.ToString()).ToList(), notPlaced = ABLinkLanding.YieldNotPlaced - wipeLost0 });
                foreach (var t in map.listerThings.AllThings.Where(t => ReferenceEquals(t.def, boulder)).ToList()) t.Destroy();
                store?.filter.SetAllow(boulder, false);
            }
            finally
            {
                vein.mineableThing = thing0;
                vein.mineableYield = veinYield;
            }

            // ---- rotated (review): a 2x1 impassable surfaceType-None yield whose defaultPlacingRot is East occupies, at
            // East, a cell that its North rect does not. The check must scan the rect vanilla really places.
            var longYield = (ThingDef)AccessTools.Method(typeof(object), "MemberwiseClone").Invoke(c.Def<ThingDef>("ChunkGranite"), null);
            longYield.defName = "AB2Test_LongYield";
            longYield.passability = Traversability.Impassable;
            longYield.surfaceType = SurfaceType.None;
            longYield.size = new IntVec2(2, 1);
            longYield.defaultPlacingRot = Rot4.East;
            // ChunkGranite spawns at a random rotation (randomizeRotationOnSpawn), which overrides the placing rotation;
            // off for the deterministic checks, on again for the last dig below.
            longYield.randomizeRotationOnSpawn = false;
            var thingBefore = vein.mineableThing;
            int yieldBefore = vein.mineableYield;
            vein.mineableThing = longYield;
            vein.mineableYield = 1;
            try
            {
                var bandsC = ABBands.CompOf(map);
                var spotM = AccessTools.Method(typeof(ABLinkLanding), "YieldSpotAllowed");
                bool SpotAt(Rot4 r, IntVec3 cell, CellRect rect, CellRect foot) => (bool)spotM.Invoke(null, new object[]
                    { map, bandsC, longYield, r, cell, rect, foot, CellRect.Empty });
                IntVec3 EastOnly(IntVec3 o) => GenAdj.OccupiedRect(o, Rot4.East, longYield.size).Cells
                    .First(x => !GenAdj.OccupiedRect(o, Rot4.North, longYield.size).Contains(x));
                var surfRect = bandsC.RectOfBand(bandsC.BandOf(At(25, Surface)));
                var origin = At(25, Surface, Z + 2);
                var eastOnly = EastOnly(origin);
                foreach (var cell in GenAdj.OccupiedRect(origin, Rot4.East, longYield.size).Cells.Concat(GenAdj.OccupiedRect(origin, Rot4.North, longYield.size).Cells))
                    foreach (var t in cell.GetThingList(map).Where(t => t.def.category == ThingCategory.Item).ToList()) t.Destroy();
                var log = GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.WoodLog), eastOnly, map);
                c.Check("rotated: an item in the East-only cell is caught at the real (East) rotation - a North-only scan misses it",
                    !SpotAt(Rot4.East, origin, surfRect, CellRect.Empty) && SpotAt(Rot4.North, origin, surfRect, CellRect.Empty),
                    new { origin = origin.ToString(), eastOnly = eastOnly.ToString() });
                log.Destroy();
                c.Check("rotated: a link tile in the East-only cell is refused, the same spot without it allowed",
                    !SpotAt(Rot4.East, origin, surfRect, CellRect.SingleCell(eastOnly)) && SpotAt(Rot4.East, origin, surfRect, CellRect.Empty));
                var edge = new[] { new IntVec3(25, 0, surfRect.maxZ), new IntVec3(25, 0, surfRect.minZ) }
                    .First(o => GenAdj.OccupiedRect(o, Rot4.East, longYield.size).Cells.Any(x => !surfRect.Contains(x)));
                // With randomizeRotationOnSpawn on, GenSpawn may spawn at any rotation, so a log in a cell that only a
                // non-East rotation covers must still be refused - even though the placing rotation is East (review).
                longYield.randomizeRotationOnSpawn = true;
                var nonEastOnly = new[] { Rot4.North, Rot4.South, Rot4.West }
                    .SelectMany(r => GenAdj.OccupiedRect(origin, r, longYield.size).Cells)
                    .First(x => !GenAdj.OccupiedRect(origin, Rot4.East, longYield.size).Contains(x));
                var otherLog = GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.WoodLog), nonEastOnly, map);
                c.Check("rotated: with random rotation on spawn, a log in a cell only a non-East rotation covers is refused (East-only scan would allow it)",
                    !SpotAt(Rot4.East, origin, surfRect, CellRect.Empty), new { cell = nonEastOnly.ToString() });
                longYield.randomizeRotationOnSpawn = false;
                c.Check("rotated: the same spot is allowed when the def does not randomize its rotation",
                    SpotAt(Rot4.East, origin, surfRect, CellRect.Empty));
                otherLog.Destroy();
                c.Check("rotated: at the band edge, an origin inside the band whose East rect reaches out of it is refused",
                    surfRect.Contains(edge) && !SpotAt(Rot4.East, edge, surfRect, CellRect.Empty), new { edge = edge.ToString() });

                // In game: Excavate with this yield beside wood logs (alternate columns, so free vertical spots remain),
                // at the band's edge. Every log survives and the placed yield's real rect stays on the far band, out of the
                // gutter, off the link tile and off every log - at East, and at whatever rotation a random-rotation def gets.
                var farRect = bandsC.RectOfBand(bandsC.BandOf(At(25, Basement)));
                void Dig(int x, bool randomize, string label)
                {
                    longYield.randomizeRotationOnSpawn = randomize;
                    var dig = new IntVec3(x, 0, farRect.maxZ - 1);
                    var area = CellRect.CenteredOn(dig, 3).ClipInsideMap(map);
                    foreach (var cell in area.Cells.Where(q => farRect.Contains(q)))
                    {
                        ClearCell(cell);
                        map.terrainGrid.SetTerrain(cell, c.Def<TerrainDef>("Gravel"));
                        map.fogGrid.Unfog(cell);
                    }
                    // The dig cell must be the vein carrying the test yield, not whatever rock the map put there.
                    GenSpawn.Spawn(c.Def<ThingDef>("MineableSteel"), dig, map);
                    map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
                    // A random-rotation yield needs a spot clear at all four rotations, which alternate log columns never
                    // leave; so in that case a 3x3 block beside the dig is left free.
                    var block = new CellRect(dig.x + 1, dig.z - 3, 3, 3);
                    var logs = area.Cells.Where(q => q != dig && farRect.Contains(q) && q.x % 2 == 0 && !(randomize && block.Contains(q)))
                        .Select(q => GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.WoodLog), q, map)).ToList();
                    var logSnap = logs.Select(t => (t, t.Position, t.stackCount)).ToList();
                    int lost0 = ABLinkLanding.YieldNotPlaced;
                    AccessTools.Method(typeof(ABLinkLanding), "Excavate").Invoke(null, new object[]
                        { dig.GetEdifice(map), map, bandsC, farRect, CellRect.SingleCell(dig), CellRect.Empty });
                    var placedLong = map.listerThings.AllThings.Where(t => ReferenceEquals(t.def, longYield)).ToList();
                    c.Event("rotated-" + label, new { dig = dig.ToString(), notPlaced = ABLinkLanding.YieldNotPlaced - lost0,
                        placed = placedLong.Select(t => t.Position + " rot " + t.Rotation + " rect " + t.OccupiedRect()).ToList() });
                    c.Check("rotated (" + label + "): every log beside the dig survives (same thing, cell and count)",
                        logSnap.All(q => q.t.Spawned && q.t.Position == q.Position && q.t.stackCount == q.stackCount),
                        new { lost = logSnap.Where(q => !q.t.Spawned).Select(q => q.Position.ToString()).ToList() });
                    c.Check("rotated (" + label + "): the yield is placed" + (randomize ? "" : " at East")
                        + ", its real rect on the far band, out of the gutter, off the link tile and off every log",
                        placedLong.Count == 1 && (randomize || placedLong[0].Rotation == Rot4.East)
                        && placedLong.All(t => t.OccupiedRect().Cells.All(q => farRect.Contains(q) && !bandsC.InGutter(q) && q != dig
                            && !logs.Any(l => l.Position == q))),
                        new { placed = placedLong.Select(t => t.Position + " rot " + t.Rotation + " rect " + t.OccupiedRect()).ToList() });
                    foreach (var t in placedLong) if (t.Spawned) t.Destroy();
                }
                Dig(25, false, "placing rotation East");
                Dig(33, true, "random rotation on spawn");
            }
            finally
            {
                vein.mineableThing = thingBefore;
                vein.mineableYield = yieldBefore;
            }

            // ---- saturated: every cell either placement could reach already holds an item.
            var nearAt = At(90, Surface);
            var farAt = At(90, Basement);
            var existing = Saturate(map, nearAt, new[] { nearAt }).Concat(Saturate(map, farAt, new[] { farAt })).ToList();
            var snapshot = existing.Select(t => (t, t.Position, t.stackCount)).ToList();
            before = Steel(map).Select(t => t.thingIDNumber).ToHashSet();
            lost0 = ABLinkLanding.YieldNotPlaced;
            Messages.Clear();
            var full = Link("AB2_LadderDown", nearAt);
            var spawned = Steel(map).Where(t => !before.Contains(t.thingIDNumber)).ToList();
            var messages = LiveMessages();
            c.Event("saturated", new { existing = existing.Count, spawned = spawned.Select(t => t.Position + " x" + t.stackCount).ToList(),
                notPlaced = ABLinkLanding.YieldNotPlaced - lost0, messages });
            c.Check("saturated: linked into the vein", Linked(full) && existing.Count > 0, new { existing = existing.Count });
            c.Check("saturated: every existing item untouched (same thing, same cell, same count)",
                snapshot.All(x => x.t.Spawned && !x.t.Destroyed && x.t.Position == x.Position && x.t.stackCount == x.stackCount),
                new { moved = snapshot.Count(x => !x.t.Spawned || x.t.Position != x.Position || x.t.stackCount != x.stackCount) });
            c.Check("saturated: the excess is not spawned - here, all of it",
                spawned.Sum(t => t.stackCount) == 0 && ABLinkLanding.YieldNotPlaced - lost0 == expected,
                new { spawned = spawned.Sum(t => t.stackCount), notPlaced = ABLinkLanding.YieldNotPlaced - lost0, expected });
            c.Check("saturated: a message names the amount that found no room",
                messages.Any(m => m.Contains("No room to drop " + expected)), new { messages });
            c.Check("saturated: nothing landed on another level", spawned.All(t => ABBands.BandOf(map, t.Position) == farBand
                || ABBands.BandOf(map, t.Position) == nearBand));
        }
        finally
        {
            vein.mineableYield = yield0;
            vein.mineableDropChance = chance0;
        }
        Do(() => View(At(40, Surface), 9f));
        Do(() => Shot("yield-overflow-near-floor"));
    }

    protected override void Verify(Context c) => c.Check("screenshot taken", Shots.Count == 1, new { shots = Shots });
}

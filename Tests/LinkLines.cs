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
using Verse.AI.Group;

// Issue #110, phase 1: selection link lines (reinstall/install blueprints, genepacks) between things on different
// floors. Standalone rwtf adapter (needs only Harmony and this mod); build it with
// `rwtf build-extension --adapter Tests/LinkLines.cs` and run with `--rendered`, because the cases save screenshots.
// Host config: fixtureContract mirrors LinkLinesFixture.Contract, fixtureMode "scenario",
// progression "native-frames-v1".
//
//   linklines.matrix  Each case selects one thing and records every line and level tag drawn over a few frames:
//                     reinstall blueprint on level -1 for a surface bed (blueprint selected, then the bed), a
//                     minified table on the surface with its blueprint on level 1, a same-floor reinstall, a
//                     blueprint directly below its bed, a genepack aimed at a gene bank on the floor above
//                     (when Biotech is active), the level -1 link viewed from level 1 (both ends tagged), a tag
//                     under the inspect pane, and the link with the rendering guard off (vanilla). The vertical
//                     line trap is on throughout, except for the guard-off case.
//   linklines.ordinary  A reinstall on an ordinary single-floor map (its own fixture, "aasb-link-lines-plain"):
//                     the vanilla white line, untouched.
//
// Map: 192 x 192, three bands of 62 rows in 64-row slots. Band 0 (z 0..61) is the basement, band 1 (z 64..125) the
// surface, band 2 (z 128..189) the sky.
public sealed class LinkLinesFixture : FixtureProvider
{
    public override FixtureContract Contract => new FixtureContract
    {
        Id = "aasb-link-lines",
        Version = "1",
        Intent = "3-floor AASB map (basement, surface, sky) for selection link lines",
        HorizonTicks = 4000,
        Capabilities = new[] { "generated-map", "environment" },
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
        var settings = ABMod.Settings;
        var old = settings.multiLevel;
        settings.multiLevel = false;
        try
        {
            new MapRecipe { Size = 192, Seed = 11010, Biome = "TemperateForest", Weather = "Clear", Temperature = 21 }
                .Generate(c);
        }
        finally
        {
            settings.multiLevel = old;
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
        AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABBandedGeneration"), "Carve").Invoke(null,
            new object[] { c.Map, bands });
        AccessTools.Method(typeof(ABBandMap), "FinalizeInit").Invoke(bands, null);
        c.Map.roofCollapseBuffer.Clear();
        c.Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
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
        // Relatives that are never saved otherwise warn on the runner's save/reload.
        pawn.relations?.ClearAllRelations();
        pawn.DeSpawn();
        Find.WorldPawns.PassToWorld(pawn, PawnDiscardDecideMode.KeepForever);
    }
}

/// <summary>Plain single-floor map for the ordinary-map case.</summary>
public sealed class LinkLinesPlainFixture : FixtureProvider
{
    public override FixtureContract Contract => new FixtureContract
    {
        Id = "aasb-link-lines-plain",
        Version = "1",
        Intent = "Ordinary single-floor map (no AASB levels) for selection link lines",
        HorizonTicks = 4000,
        Capabilities = new[] { "generated-map", "environment" },
        Interventions = new[]
        {
            "multi-level-off-during-generation", "storyteller-disabled", "random-diseases-disabled",
            "random-mental-states-disabled", "fixed-weather-temperature", "ambient-wildlife-disabled",
            "setup-pawn-world-retirement", "controlled-test-plots", "camera-moves-for-screenshots",
        },
        Invariants = new Dictionary<string, double> { { "mapWidth", 80 }, { "bands", 1 }, { "outdoorC", 21 } },
    };

    public override void Setup(Context c)
    {
        var settings = ABMod.Settings;
        var old = settings.multiLevel;
        settings.multiLevel = false;
        try
        {
            new MapRecipe { Size = 80, Seed = 11011, Biome = "TemperateForest", Weather = "Clear", Temperature = 21 }
                .Generate(c);
        }
        finally
        {
            settings.multiLevel = old;
        }

        c.ConfigureEnvironment(new EnvironmentPolicy
        {
            Weather = "Clear", OutdoorC = 21, Storyteller = false, RandomDiseases = false,
            RandomMentalStates = false, SuppressWildlife = true,
        });
        foreach (var pawn in c.Map.mapPawns.AllPawnsSpawned.ToList())
        {
            LinkLinesFixture.Retire(pawn);
        }
    }

    public override void Validate(Context c, string stage)
    {
        var bands = ABBands.CompOf(c.Map);
        var pass = c.Map.Size.x == 80 && (bands == null || !bands.Banded);
        c.Check("fixture " + stage, pass);
        c.Event("fixture-validation", new { stage, supported = true, passed = pass, invariants = Contract.Invariants });
    }
}

/// <summary>Shared frame loop, recorders and checks. Each case selects one thing and records every line and level
/// tag drawn over a few frames.</summary>
public abstract class LinkLinesCase : Rwtf.Scenario
{
    protected const int Basement = 0;
    protected const int Surface = 64;
    protected const int Sky = 128;
    protected const int Z = 25;

    public override string EvidenceLevel => "direct-api";

    public override string ProgressionMode => "native-frames-v1";

    public override string[] SupportedGameVersions => new[] { "1.7" };

    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };

    // ---- recorders ----

    protected struct Line
    {
        public Vector3 A, B;
        public bool Cyan, White;
    }

    private static readonly List<Line> s_lines = new List<Line>();
    private static readonly List<(Vector3 pos, int level)> s_tags = new List<(Vector3, int)>();
    private static Material s_cyan, s_white, s_linkMat;

    private static void LinePrefix(Vector3 A, Vector3 B, Material mat)
    {
        s_lines.Add(new Line { A = A, B = B, Cyan = mat == s_cyan || (s_linkMat != null && mat == s_linkMat), White = mat == s_white });
    }

    private static void TagPostfix(Vector3 pos, int level) => s_tags.Add((pos, level));

    protected sealed class Seen
    {
        public string Name;
        public List<Line> Lines;
        public List<(Vector3 pos, int level)> Tags;
    }

    protected readonly Dictionary<string, Seen> _seen = new Dictionary<string, Seen>();

    // ---- frame loop ----

    private readonly List<(string label, Func<bool> step, int maxFrames)> _steps =
        new List<(string, Func<bool>, int)>();
    private int _step, _frames, _writeFrames;
    protected int _wait;
    private string _pendingShot, _writing, _writingName;
    private readonly List<string> _shots = new List<string>();
    private readonly List<string> _missingShots = new List<string>();
    private readonly List<string> _timedOut = new List<string>();
    private bool _priorPause;
    private Harmony _harmony;
    protected Context _c;
    protected Map _map;
    private bool _labelsPatched;
    private readonly List<string> _viewRefused = new List<string>();

    public override void Setup(Context c)
    {
        _c = c;
        _map = c.Map;
        _priorPause = Prefs.PauseOnLoad;
        Prefs.PauseOnLoad = false;
        Find.TickManager.gameStartAbsTick +=
            ((12 - GenLocalDate.HourOfDay(_map) + 24) % 24) * GenDate.TicksPerHour;

        s_cyan = (Material)AccessTools.Field(typeof(GenDraw), "LineMatCyan").GetValue(null);
        s_white = (Material)AccessTools.Field(typeof(GenDraw), "LineMatWhite").GetValue(null);
        // The fix draws with its own solid cyan material; found by name so the pre-fix build still compiles.
        s_linkMat = AccessTools.Property(typeof(ABUIGeometry), "LinkLineMat")?.GetValue(null) as Material;
        _harmony = new Harmony("aasb.test.link-lines");
        _harmony.Patch(AccessTools.Method(typeof(GenDraw), nameof(GenDraw.DrawLineBetween),
                new[] { typeof(Vector3), typeof(Vector3), typeof(Material), typeof(float) }),
            prefix: new HarmonyMethod(typeof(LinkLinesCase), nameof(LinePrefix)));
        // Found by name so this test also runs against a build without the fix (the "before" repro).
        var add = AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABLinkLineLabels"), "Add");
        if (add != null)
        {
            _harmony.Patch(add, postfix: new HarmonyMethod(typeof(LinkLinesCase), nameof(TagPostfix)));
            _labelsPatched = true;
        }

        ABLineTrap.hits = 0;
        ABLineTrap.Enabled = true;

        Arrange();
    }

    protected abstract void Arrange();

    protected abstract void Verify(Context c);

    /// <summary>Select <paramref name="select"/> (resolved when the step runs), record what is drawn over ten
    /// frames, then take a screenshot named <paramref name="name"/>.</summary>
    protected void Record(string name, Func<Thing> select)
    {
        Do(() =>
        {
            Find.Selector.ClearSelection();
            Find.Selector.Select(select(), false, false);
            s_lines.Clear();
            s_tags.Clear();
        });
        Hold(10);
        Do(() =>
        {
            _seen[name] = new Seen { Name = name, Lines = s_lines.ToList(), Tags = s_tags.ToList() };
            _c.Event("seen", new
            {
                name,
                lines = s_lines.Select(l => new { a = l.A.ToString(), b = l.B.ToString(), l.Cyan, l.White }).Distinct()
                    .ToList(),
                tags = s_tags.Select(t => new { pos = t.pos.ToString(), t.level }).Distinct().ToList(),
                trapHits = ABLineTrap.hits,
            });
            Shot(name);
        });
    }

    // ---- assertions ----

    public override void Assert(Context c)
    {
        c.Check("all steps ran", _step >= _steps.Count, new { step = _step, of = _steps.Count });
        c.Check("no step timed out", _timedOut.Count == 0, new { _timedOut });
        c.Check("every screenshot was written", _missingShots.Count == 0, new { missing = _missingShots });
        c.Check("every floor change took", _viewRefused.Count == 0, new { refused = _viewRefused });
        c.Check("the level tag recorder is attached (the fix is loaded)", _labelsPatched);

        var swapped = AccessTools.Field(AccessTools.TypeByName("AsAboveSoBelow.Patch_LinkLines_ABLiftToView"),
            "Swapped")?.GetValue(null) as Dictionary<string, int>;
        c.Check("every phase-1 target had exactly one call swapped",
            swapped != null && swapped.Count == 10 && swapped.Values.All(n => n == 1),
            new { swapped = swapped?.Select(kv => kv.Key + "=" + kv.Value).ToList() });

        Verify(c);

        c.Check("the vertical line trap caught nothing", ABLineTrap.hits == 0, new { ABLineTrap.hits });
    }

    protected static Vector3 Flat(Vector3 v) => new Vector3(v.x, 0f, v.z);

    private static bool Joins(Line l, Vector3 a, Vector3 b) =>
        (Vector3.Distance(Flat(l.A), Flat(a)) < 0.1f && Vector3.Distance(Flat(l.B), Flat(b)) < 0.1f)
        || (Vector3.Distance(Flat(l.A), Flat(b)) < 0.1f && Vector3.Distance(Flat(l.B), Flat(a)) < 0.1f);

    protected void CrossFloor(Context c, string name, Vector3 near, Vector3 farLifted, int farLevel)
    {
        if (!_seen.TryGetValue(name, out var seen))
        {
            c.Check(name + ": recorded", false);
            return;
        }

        var detail = Detail(seen, near, farLifted);
        c.Check(name + ": a cyan line joins the two ends on the viewed floor",
            seen.Lines.Any(l => l.Cyan && Joins(l, near, farLifted)), detail);
        c.Check(name + ": no white line was drawn", !seen.Lines.Any(l => l.White), detail);
        c.Check(name + ": the far end is tagged with its level",
            seen.Tags.Any(t => t.level == farLevel && Vector3.Distance(Flat(t.pos), Flat(farLifted)) < 0.1f), detail);
        c.Check(name + ": only the far end is tagged", seen.Tags.Distinct().Count() == 1, detail);
    }

    protected void BothTagged(Context c, string name, Vector3 a, int levelA, Vector3 b, int levelB)
    {
        if (!_seen.TryGetValue(name, out var seen))
        {
            c.Check(name + ": recorded", false);
            return;
        }

        var detail = Detail(seen, a, b);
        c.Check(name + ": a cyan line joins the two lifted ends", seen.Lines.Any(l => l.Cyan && Joins(l, a, b)),
            detail);
        c.Check(name + ": both ends are tagged with their levels", seen.Tags.Distinct().Count() == 2
            && seen.Tags.Any(t => t.level == levelA && Vector3.Distance(Flat(t.pos), Flat(a)) < 0.1f)
            && seen.Tags.Any(t => t.level == levelB && Vector3.Distance(Flat(t.pos), Flat(b)) < 0.1f), detail);
    }

    protected void SameFloor(Context c, string name, Vector3 a, Vector3 b)
    {
        if (!_seen.TryGetValue(name, out var seen))
        {
            c.Check(name + ": recorded", false);
            return;
        }

        var detail = Detail(seen, a, b);
        c.Check(name + ": the vanilla white line joins the two things",
            seen.Lines.Any(l => l.White && Joins(l, a, b)), detail);
        c.Check(name + ": nothing cyan and no level tag", !seen.Lines.Any(l => l.Cyan) && seen.Tags.Count == 0,
            detail);
    }

    private static object Detail(Seen seen, Vector3 a, Vector3 b) => new
    {
        expectA = a.ToString(), expectB = b.ToString(),
        lines = seen.Lines.Select(l => l.A + "-" + l.B + (l.Cyan ? " cyan" : l.White ? " white" : "")).Distinct()
            .ToList(),
        tags = seen.Tags.Select(t => t.pos + " level " + t.level).Distinct().ToList(),
    };

    public override void Teardown(Context c)
    {
        ABLineTrap.Enabled = false;
        Find.Selector.ClearSelection();
        _harmony?.UnpatchAll(_harmony.Id);
        Prefs.PauseOnLoad = _priorPause;
    }

    // ---- steps ----

    protected void Do(Action action) => _steps.Add(("do", () => { action(); return true; }, 1));

    private void Hold(int frames)
    {
        var n = 0;
        _steps.Add(("hold", () => ++n >= frames, frames + 5));
    }

    protected void View(IntVec3 at, float size, float dz = 0f)
    {
        Messages.Clear();
        Find.Selector.ClearSelection();
        var bands = ABBands.CompOf(_map);
        if (bands != null && bands.Banded && !ABBandView.SetBand(_map, ABBands.BandOf(_map, at), false))
        {
            _viewRefused.Add(at.ToString());
        }

        Find.CameraDriver.SetRootPosAndSize(new Vector3(at.x + .5f, 0f, at.z + .5f + dz), size);
        _wait = 20;
    }

    private void Shot(string name)
    {
        _pendingShot = name;
        _wait = 15;
    }

    public override bool AdvanceNative(Context c)
    {
        if (_writing != null)
        {
            if (File.Exists(_writing))
            {
                _shots.Add(_writingName);
                _writing = null;
                _wait = 5;
            }
            else if (++_writeFrames > 120)
            {
                _missingShots.Add(_writingName);
                _writing = null;
            }

            return false;
        }

        if (_pendingShot != null)
        {
            if (--_wait <= 0)
            {
                var path = Path.Combine(c.Output, _pendingShot + ".png");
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
            _timedOut.Add(label);
            c.Event("timeout", new { label, frames = _frames });
            _step++;
            _frames = 0;
        }

        return false;
    }

    // ---- plots ----

    protected static IntVec3 At(int x, int floorOffset, int z = Z) => new IntVec3(x, 0, z + floorOffset);

    protected Thing Make(string defName, string stuff, Faction faction)
    {
        var def = _c.Def<ThingDef>(defName);
        var thing = ThingMaker.MakeThing(def, stuff != null ? _c.Def<ThingDef>(stuff)
            : def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null);
        if (faction != null)
        {
            thing.SetFactionDirect(faction);
        }

        return thing;
    }

    protected Building Bed(IntVec3 at) =>
        (Building)GenSpawn.Spawn(Make("Bed", "WoodLog", Faction.OfPlayer), at, _map);

    protected Blueprint_Install Reinstall(Building b, IntVec3 at) =>
        GenConstruct.PlaceBlueprintForReinstall(b, at, _map, Rot4.North, Faction.OfPlayer);

    private void ClearCell(IntVec3 cell)
    {
        foreach (var t in cell.GetThingList(_map).ToList())
        {
            if (t is Pawn p)
            {
                LinkLinesFixture.Retire(p);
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

    private IEnumerable<IntVec3> Plot(int x0, int x1, int floorOffset, int z0 = Z - 5, int z1 = Z + 5) =>
        CellRect.FromLimits(x0, z0 + floorOffset, x1, z1 + floorOffset).Cells;

    /// <summary>Open ground: gravel, no roof, explored. On a plain map, floorOffset 0 is the only floor.</summary>
    protected void SurfacePlot(int x0, int x1, int floorOffset = Surface)
    {
        foreach (var cell in Plot(x0, x1, floorOffset))
        {
            ClearCell(cell);
            _map.terrainGrid.SetTerrain(cell, _c.Def<TerrainDef>("Gravel"));
            _map.roofGrid.SetRoof(cell, null);
            _map.fogGrid.Unfog(cell);
        }
    }

    /// <summary>A dug-out basement room under thick rock roof, with granite pillars along its north and south rows
    /// so the roof stands.</summary>
    protected void BasementRoom(int x0, int x1)
    {
        foreach (var cell in Plot(x0, x1, Basement))
        {
            ClearCell(cell);
            _map.terrainGrid.SetTerrain(cell, _c.Def<TerrainDef>("Gravel"));
            _map.roofGrid.SetRoof(cell, RoofDefOf.RoofRockThick);
            _map.fogGrid.Unfog(cell);
        }

        for (var x = x0; x <= x1 + 3; x += 4)
        {
            var px = Math.Min(x, x1);
            GenSpawn.Spawn(_c.Def<ThingDef>("Granite"), At(px, Basement, Z - 5), _map);
            GenSpawn.Spawn(_c.Def<ThingDef>("Granite"), At(px, Basement, Z + 5), _map);
        }

        _map.roofCollapseBuffer.Clear();
    }

    /// <summary>A walkable sky floor (rows Z-3..Z+3): a constructed roof on the surface below, held up by steel
    /// columns.</summary>
    protected void SkyPlot(int x0, int x1)
    {
        for (var x = x0; x <= x1; x += 5)
        {
            GenSpawn.Spawn(Make("Column", "Steel", Faction.OfPlayer), At(x, Surface, Z - 3), _map);
            GenSpawn.Spawn(Make("Column", "Steel", Faction.OfPlayer), At(x, Surface, Z + 3), _map);
        }

        foreach (var cell in Plot(x0, x1, Surface, Z - 3, Z + 3))
        {
            _map.roofGrid.SetRoof(cell, RoofDefOf.RoofConstructed);
        }

        foreach (var cell in Plot(x0, x1, Sky, Z - 3, Z + 3))
        {
            foreach (var t in cell.GetThingList(_map).ToList())
            {
                if (!(t is Pawn) && t.def.destroyable)
                {
                    t.Destroy();
                }
            }

            _map.fogGrid.Unfog(cell);
        }
    }
}

public sealed class LinkLinesMatrix : LinkLinesCase
{
    public override string Id => "linklines.matrix";

    public override string Intent =>
        "Issue #110: selection link lines to another floor stay on the viewed floor, cyan, with a level tag";

    public override FixtureProvider Fixture => new LinkLinesFixture();

    private Building _bedA, _bedC, _bedD;
    private Blueprint_Install _bpA, _bpB, _bpC, _bpD;
    private MinifiedThing _tableB;
    private Thing _genepack, _geneBank;

    protected override void Arrange()
    {
        // Looking at level -1 needs it opened, as stairs down would.
        ABBands.CompOf(_map).Open(Basement);

        // A, x 8..30: bed on the surface, its reinstall blueprint on level -1.
        SurfacePlot(8, 30);
        BasementRoom(8, 30);
        _bedA = Bed(At(12, Surface));
        _bpA = Reinstall(_bedA, At(24, Basement));

        // B, x 36..60: minified table on the surface, its install blueprint on level 1.
        SurfacePlot(36, 60);
        SkyPlot(36, 60);
        var tableDef = _c.Def<ThingDef>("Table2x2c");
        _tableB = MinifyUtility.MakeMinified(ThingMaker.MakeThing(tableDef, _c.Def<ThingDef>("WoodLog")));
        GenSpawn.Spawn(_tableB, At(40, Surface), _map);
        _bpB = GenConstruct.PlaceBlueprintForInstall(_tableB, At(54, Sky), _map, Rot4.North, Faction.OfPlayer);

        // C, x 66..90: reinstall on the same floor.
        SurfacePlot(66, 90);
        _bedC = Bed(At(70, Surface));
        _bpC = Reinstall(_bedC, At(82, Surface));

        // D, x 96..110: reinstall blueprint directly below its bed.
        SurfacePlot(96, 110);
        BasementRoom(96, 110);
        _bedD = Bed(At(102, Surface));
        _bpD = Reinstall(_bedD, At(102, Basement));

        // E, x 116..140: genepack on level -1 aimed at a gene bank on the surface (Biotech only).
        if (ModsConfig.BiotechActive)
        {
            SurfacePlot(116, 140);
            BasementRoom(116, 140);
            _geneBank = GenSpawn.Spawn(Make("GeneBank", null, Faction.OfPlayer), At(134, Surface), _map);
            var pack = (Genepack)ThingMaker.MakeThing(ThingDefOf.Genepack);
            pack.Initialize(new List<GeneDef> { DefDatabase<GeneDef>.AllDefs.First(g => g.canGenerateInGeneSet) });
            _genepack = GenSpawn.Spawn(pack, At(120, Basement), _map);
            pack.targetContainer = _geneBank;
        }

        Do(() => View(At(18, Basement), 14f));
        Record("blueprint-other-floor", () => _bpA);
        Do(() => View(At(18, Surface), 14f));
        Record("building-other-floor", () => _bedA);
        Do(() => View(At(47, Surface), 14f));
        Record("minified-other-floor", () => _tableB);
        Do(() => View(At(76, Surface), 14f));
        Record("same-floor", () => _bpC);
        Do(() => View(At(102, Basement), 10f));
        Record("directly-below", () => _bpD);
        if (_genepack != null)
        {
            Do(() => View(At(127, Basement), 14f));
            Record("genepack-other-floor", () => _genepack);
        }

        // Viewing level 1 while the link joins level -1 and the surface: both ends tagged.
        Do(() => View(At(18, Sky), 14f));
        Record("third-floor", () => _bpA);

        // The bed's tag sits on the top edge of the inspect pane, which must draw over it.
        Do(() => View(At(20, Basement, Z + 3), 14f, 0.5f));
        Record("tag-under-hud", () => _bpA);

        // Rendering guard off: vanilla's line, untouched. The trap would rightly catch it, so it is off here.
        Do(() =>
        {
            ABLineTrap.Enabled = false;
            SetRendering(false);
            View(At(18, Basement), 14f);
        });
        Record("rendering-guard-off", () => _bpA);
        Do(() =>
        {
            SetRendering(true);
            ABLineTrap.Enabled = true;
        });
    }

    private static readonly System.Reflection.FieldInfo GuardOn = AccessTools.Field(typeof(ABGuardSwitch), "on");

    private static void SetRendering(bool on) => GuardOn.SetValue(ABGuard.Rendering, on);

    public override void Teardown(Context c)
    {
        SetRendering(true);
        base.Teardown(c);
    }

    protected override void Verify(Context c)
    {
        int slot = ABBands.CompOf(_map).Slot;
        Vector3 Up(Vector3 v, int floors) => new Vector3(v.x, v.y, v.z + floors * slot);

        // Blueprint on level -1 selected while viewing level -1: line to the bed lifted down a floor, tag 0.
        CrossFloor(c, "blueprint-other-floor", _bpA.TrueCenter(), Up(_bedA.TrueCenter(), -1), 0);
        // Bed on the surface selected while viewing the surface: line to the blueprint lifted up, tag -1.
        CrossFloor(c, "building-other-floor", _bedA.TrueCenter(), Up(_bpA.TrueCenter(), 1), -1);
        // Minified table on the surface: line to the level 1 blueprint lifted down, tag 1.
        CrossFloor(c, "minified-other-floor", _tableB.TrueCenter(), Up(_bpB.TrueCenter(), -1), 1);
        SameFloor(c, "same-floor", _bpC.TrueCenter(), _bedC.TrueCenter());
        // Directly below: both ends lift to the same point, so the line has no length and the tag is the cue.
        CrossFloor(c, "directly-below", _bpD.TrueCenter(), Up(_bedD.TrueCenter(), -1), 0);
        c.Check("directly-below: the two ends meet",
            Vector3.Distance(Flat(_bpD.TrueCenter()), Flat(Up(_bedD.TrueCenter(), -1))) < 0.05f);
        c.Check("genepack case ran (Biotech active)", _genepack != null);
        if (_genepack != null)
        {
            CrossFloor(c, "genepack-other-floor", _genepack.DrawPos, Up(_geneBank.DrawPos, -1), 0);
        }

        CrossFloor(c, "tag-under-hud", _bpA.TrueCenter(), Up(_bedA.TrueCenter(), -1), 0);
        BothTagged(c, "third-floor", Up(_bpA.TrueCenter(), 2), -1, Up(_bedA.TrueCenter(), 1), 0);
        SameFloor(c, "rendering-guard-off", _bpA.TrueCenter(), _bedA.TrueCenter());
    }
}

public sealed class LinkLinesOrdinary : LinkLinesCase
{
    public override string Id => "linklines.ordinary";

    public override string Intent => "Issue #110: on an ordinary single-floor map the reinstall line is vanilla's";

    public override FixtureProvider Fixture => new LinkLinesPlainFixture();

    private Building _bed;
    private Blueprint_Install _bp;

    protected override void Arrange()
    {
        SurfacePlot(15, 35, 0);
        _bed = Bed(At(19, 0));
        _bp = Reinstall(_bed, At(30, 0));
        Do(() => View(At(25, 0), 14f));
        Record("ordinary-map", () => _bp);
    }

    protected override void Verify(Context c)
    {
        SameFloor(c, "ordinary-map", _bed.TrueCenter(), _bp.TrueCenter());
    }
}

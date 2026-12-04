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

// Issue #110: selection link lines (reinstall/install blueprints, genepacks) between things on different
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
//   linklines.phase2  Lines drawn through other GenDraw overloads or from gizmo hovers: a Gauranlen tree and its
//                     colonist (Ideology), a control group's escort lines and a band node's tune hover (Biotech),
//                     and a mortar's forced target, each across floors. Also lines whose ends share a floor other than
//                     the viewed one: lifted with vanilla's colour when seen through open air, vanilla when hidden.
//   linklines.ordinary  A reinstall and a mortar forced target on an ordinary single-floor map (its own fixture,
//                     "aasb-link-lines-plain"): vanilla's lines, untouched.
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
[StaticConstructorOnStartup]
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
        public Material Mat;
        public float Width;
    }

    private static readonly List<Line> s_lines = new List<Line>();
    private static readonly List<(Vector3 pos, int level)> s_tags = new List<(Vector3, int)>();
    private static Material s_white, s_linkMat;
    protected static Material s_orange;

    private static void LinePrefix(Vector3 A, Vector3 B, Material mat, float lineWidth)
    {
        s_lines.Add(new Line
        {
            A = A, B = B, Cyan = s_linkMat != null && mat == s_linkMat, White = mat == s_white,
            Mat = mat, Width = lineWidth,
        });
    }

    // Gizmo hovers draw their lines each frame the gizmo is under the mouse; the cases call them from here instead.
    private static Action s_hover;

    private static void SelectionOverlaysPostfix() => s_hover?.Invoke();

    // Level tags must draw inside ThingOverlaysOnGUI: the colonist bar, main buttons and window stack (inspect
    // pane, gizmos) all draw after it in UIRoot_Play.UIRootOnGUI, so they cover the tags.
    private static bool s_inThingOverlays;
    private static readonly HashSet<string> s_tagTexts = new HashSet<string>();
    protected static int s_tagsInOverlays, s_tagsElsewhere;

    private static void ThingOverlaysPrefix() => s_inThingOverlays = true;

    private static void ThingOverlaysFinalizer() => s_inThingOverlays = false;

    private static void ThingLabelPrefix(string text)
    {
        if (text != null && s_tagTexts.Contains(text))
        {
            if (s_inThingOverlays)
            {
                s_tagsInOverlays++;
            }
            else
            {
                s_tagsElsewhere++;
            }
        }
    }

    private static void TagPostfix(Vector3 pos, int level) => s_tags.Add((pos, level));

    protected sealed class Seen
    {
        public string Name;
        public List<Line> Lines;
        public List<(Vector3 pos, int level)> Tags;
        public int TagsInOverlays, TagsElsewhere;
        /// <summary>Positions captured when recording ended, for things that can move.</summary>
        public Vector3[] Ends;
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

        s_white = (Material)AccessTools.Field(typeof(GenDraw), "LineMatWhite").GetValue(null);
        s_orange = (Material)AccessTools.Method(typeof(GenDraw), "GetLineMat").Invoke(null, new object[] { SimpleColor.Orange });
        s_hover = null;
        s_tagTexts.Clear();
        for (var level = -3; level <= 3; level++)
        {
            s_tagTexts.Add("AB_LinkLineLevel".Translate(level));
        }
        // The fix draws with its own cyan material (vanilla's line texture, tinted); found by name so the pre-fix build still compiles.
        s_linkMat = AccessTools.Property(typeof(ABUIGeometry), "LinkLineMat")?.GetValue(null) as Material;
        _harmony = new Harmony("aasb.test.link-lines");
        _harmony.Patch(AccessTools.Method(typeof(GenDraw), nameof(GenDraw.DrawLineBetween),
                new[] { typeof(Vector3), typeof(Vector3), typeof(Material), typeof(float) }),
            prefix: new HarmonyMethod(typeof(LinkLinesCase), nameof(LinePrefix)));
        _harmony.Patch(AccessTools.Method(typeof(SelectionDrawer), nameof(SelectionDrawer.DrawSelectionOverlays)),
            postfix: new HarmonyMethod(typeof(LinkLinesCase), nameof(SelectionOverlaysPostfix)));
        _harmony.Patch(AccessTools.Method(typeof(ThingOverlays), nameof(ThingOverlays.ThingOverlaysOnGUI)),
            prefix: new HarmonyMethod(typeof(LinkLinesCase), nameof(ThingOverlaysPrefix)),
            finalizer: new HarmonyMethod(typeof(LinkLinesCase), nameof(ThingOverlaysFinalizer)));
        _harmony.Patch(AccessTools.Method(typeof(GenMapUI), nameof(GenMapUI.DrawThingLabel),
                new[] { typeof(Vector2), typeof(string), typeof(Color) }),
            prefix: new HarmonyMethod(typeof(LinkLinesCase), nameof(ThingLabelPrefix)));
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
    protected void Record(string name, Func<Thing> select, Func<Action> hover = null,
        Func<Vector3[]> ends = null) => RecordAll(name, () => new[] { select() }, hover, ends);

    /// <summary><see cref="Record"/> with several things selected at once.</summary>
    protected void RecordAll(string name, Func<Thing[]> select, Func<Action> hover = null,
        Func<Vector3[]> ends = null)
    {
        Do(() =>
        {
            Find.Selector.ClearSelection();
            foreach (var thing in select())
            {
                Find.Selector.Select(thing, false, false);
            }
            s_hover = hover?.Invoke();
            s_lines.Clear();
            s_tags.Clear();
            s_tagsInOverlays = s_tagsElsewhere = 0;
        });
        Hold(10);
        Do(() =>
        {
            _seen[name] = new Seen
            {
                Name = name, Lines = s_lines.ToList(), Tags = s_tags.ToList(), TagsInOverlays = s_tagsInOverlays,
                TagsElsewhere = s_tagsElsewhere, Ends = ends?.Invoke(),
            };
            _c.Event("seen", new
            {
                name,
                lines = s_lines.Select(l => new
                {
                    a = l.A.ToString("F3"), b = l.B.ToString("F3"), l.Cyan, l.White,
                    mat = l.Mat != null ? l.Mat.name : null, width = l.Width,
                    // Screenshot pixels (origin top left) of the line's middle, for sampling its colour.
                    mid = ScreenPixel((l.A + l.B) / 2f),
                }).Distinct().ToList(),
                tags = s_tags.Select(t => new { pos = t.pos.ToString(), t.level }).Distinct().ToList(),
                trapHits = ABLineTrap.hits,
            });
            Shot(name);
        });
    }

    private static int[] ScreenPixel(Vector3 world)
    {
        var p = Find.Camera.WorldToScreenPoint(world);
        return new[] { Mathf.RoundToInt(p.x), Mathf.RoundToInt(Screen.height - p.y) };
    }

    /// <summary>Logs what the vanilla white line and the link line are made of, and the alpha of the line
    /// texture read back from the GPU.</summary>
    protected void LogLineMaterials()
    {
        Do(() =>
        {
            object Describe(Material m) => m == null ? null : new
            {
                m.name, shader = m.shader != null ? m.shader.name : null, color = m.color.ToString("F3"),
                texture = m.mainTexture != null ? m.mainTexture.name : null,
            };

            object alpha = null;
            var tex = s_white != null ? s_white.mainTexture as Texture2D : null;
            if (tex != null)
            {
                var rt = RenderTexture.GetTemporary(tex.width, tex.height, 0, RenderTextureFormat.ARGB32);
                var prev = RenderTexture.active;
                Graphics.Blit(tex, rt);
                RenderTexture.active = rt;
                var copy = new Texture2D(tex.width, tex.height, TextureFormat.RGBA32, false);
                copy.ReadPixels(new Rect(0, 0, tex.width, tex.height), 0, 0);
                copy.Apply();
                RenderTexture.active = prev;
                RenderTexture.ReleaseTemporary(rt);
                var px = copy.GetPixels();
                // Alpha across the line's width, along the middle row.
                var row = Enumerable.Range(0, tex.width).Select(x => px[(tex.height / 2) * tex.width + x].a).ToArray();
                alpha = new
                {
                    tex.width, tex.height, max = px.Max(p => p.a).ToString("F3"),
                    mean = px.Average(p => p.a).ToString("F3"),
                    middleRow = row.Select(a => a.ToString("F2")).ToList(),
                };
                UnityEngine.Object.Destroy(copy);
            }

            _c.Event("line-materials", new { white = Describe(s_white), link = Describe(s_linkMat), textureAlpha = alpha });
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
        c.Check("every target had exactly one call swapped",
            swapped != null && swapped.Count == ExpectedTargets && swapped.Values.All(n => n == 1),
            new { swapped = swapped?.Select(kv => kv.Key + "=" + kv.Value).ToList() });

        Verify(c);

        c.Check("the vertical line trap caught nothing", ABLineTrap.hits == 0, new { ABLineTrap.hits });
    }

    /// <summary>Ten phase 1 targets, three phase 2 methods and the band node's hover lambda.</summary>
    private const int ExpectedTargets = 14;

    protected static Vector3 Flat(Vector3 v) => new Vector3(v.x, 0f, v.z);

    /// <summary><see cref="Joins"/>, also matching each end's altitude.</summary>
    protected static bool JoinsAt(Line l, Vector3 a, Vector3 b) =>
        (Vector3.Distance(l.A, a) < 0.01f && Vector3.Distance(l.B, b) < 0.01f)
        || (Vector3.Distance(l.A, b) < 0.01f && Vector3.Distance(l.B, a) < 0.01f);

    protected static bool Joins(Line l, Vector3 a, Vector3 b) =>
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

    /// <summary>The caller's own line joins <paramref name="a"/> and <paramref name="b"/>. With
    /// <paramref name="width"/> set, the ends' altitudes and the width must match too.</summary>
    protected void SameFloor(Context c, string name, Vector3 a, Vector3 b, Material mat = null, string what = "white",
        float? width = null)
    {
        if (!_seen.TryGetValue(name, out var seen))
        {
            c.Check(name + ": recorded", false);
            return;
        }

        var detail = Detail(seen, a, b);
        c.Check(name + ": the vanilla " + what + " line joins the two things",
            seen.Lines.Any(l => (mat == null ? l.White : l.Mat == mat) && Joins(l, a, b)), detail);
        if (width != null)
        {
            c.Check(name + ": at vanilla's altitudes and width " + width,
                seen.Lines.Any(l => (mat == null ? l.White : l.Mat == mat) && JoinsAt(l, a, b)
                    && Mathf.Abs(l.Width - width.Value) < 0.001f), detail);
        }
        c.Check(name + ": nothing cyan and no level tag", !seen.Lines.Any(l => l.Cyan) && seen.Tags.Count == 0,
            detail);
    }

    protected static object Detail(Seen seen, Vector3 a, Vector3 b) => new
    {
        expectA = a.ToString(), expectB = b.ToString(),
        lines = seen.Lines.Select(l => l.A.ToString("F3") + "-" + l.B.ToString("F3") + " w" + l.Width
                + (l.Cyan ? " cyan" : l.White ? " white" : "")).Distinct()
            .ToList(),
        tags = seen.Tags.Select(t => t.pos + " level " + t.level).Distinct().ToList(),
    };

    public override void Teardown(Context c)
    {
        ABLineTrap.Enabled = false;
        Find.Selector.ClearSelection();
        s_hover = null;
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
        s_hover = null;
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
    protected void SurfacePlot(int x0, int x1, int floorOffset = Surface, int zc = Z)
    {
        foreach (var cell in Plot(x0, x1, floorOffset, zc - 5, zc + 5))
        {
            ClearCell(cell);
            _map.terrainGrid.SetTerrain(cell, _c.Def<TerrainDef>("Gravel"));
            _map.roofGrid.SetRoof(cell, null);
            _map.fogGrid.Unfog(cell);
        }
    }

    /// <summary>A dug-out basement room under thick rock roof, with granite pillars along its north and south rows
    /// so the roof stands.</summary>
    protected void BasementRoom(int x0, int x1, int zc = Z)
    {
        foreach (var cell in Plot(x0, x1, Basement, zc - 5, zc + 5))
        {
            ClearCell(cell);
            _map.terrainGrid.SetTerrain(cell, _c.Def<TerrainDef>("Gravel"));
            _map.roofGrid.SetRoof(cell, RoofDefOf.RoofRockThick);
            _map.fogGrid.Unfog(cell);
        }

        for (var x = x0; x <= x1 + 3; x += 4)
        {
            var px = Math.Min(x, x1);
            GenSpawn.Spawn(_c.Def<ThingDef>("Granite"), At(px, Basement, zc - 5), _map);
            GenSpawn.Spawn(_c.Def<ThingDef>("Granite"), At(px, Basement, zc + 5), _map);
        }

        _map.roofCollapseBuffer.Clear();
    }

    /// <summary>A walkable sky floor (rows Z-3..Z+3): a constructed roof on the surface below, held up by steel
    /// columns.</summary>
    protected void SkyPlot(int x0, int x1, int zc = Z)
    {
        for (var x = x0; x <= x1; x += 5)
        {
            GenSpawn.Spawn(Make("Column", "Steel", Faction.OfPlayer), At(x, Surface, zc - 3), _map);
            GenSpawn.Spawn(Make("Column", "Steel", Faction.OfPlayer), At(x, Surface, zc + 3), _map);
        }

        foreach (var cell in Plot(x0, x1, Surface, zc - 3, zc + 3))
        {
            _map.roofGrid.SetRoof(cell, RoofDefOf.RoofConstructed);
        }

        foreach (var cell in Plot(x0, x1, Sky, zc - 3, zc + 3))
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
        // The HUD covering the tag is screenshot evidence; this checks the order that makes it so.
        if (_seen.TryGetValue("tag-under-hud", out var hud))
        {
            c.Check("tag-under-hud: the tag drew inside ThingOverlaysOnGUI, before the HUD",
                hud.TagsInOverlays > 0 && hud.TagsElsewhere == 0, new { hud.TagsInOverlays, hud.TagsElsewhere });
        }
        BothTagged(c, "third-floor", Up(_bpA.TrueCenter(), 2), -1, Up(_bedA.TrueCenter(), 1), 0);
        SameFloor(c, "rendering-guard-off", _bpA.TrueCenter(), _bedA.TrueCenter());
    }
}

public sealed class LinkLinesPhase2 : LinkLinesCase
{
    public override string Id => "linklines.phase2";

    public override string Intent =>
        "Issue #110 phase 2: tree, control group, band node and mortar lines to another floor, and lines on a floor "
        + "seen through the viewed one";

    public override FixtureProvider Fixture => new LinkLinesFixture();

    // Second row of plots, clear of the first row's.
    private const int Z2 = 48;

    private Pawn _treePawn, _treePawnB, _mechanitor, _mechNear, _mechFar;
    private Thing _tree, _treeB, _bandNode;
    private Building_TurretGun _mortar;
    private IntVec3 _mortarTarget;
    private bool _orderAccepted;
    private MechanitorControlGroup _group;
    private Building _bedB, _bedHidden, _bedHalf, _bedDeep, _bedS, _bedXB, _bedB1, _bedXS;
    private Blueprint_Install _bpB, _bpHidden, _bpHalf, _bpDeep, _bpS, _bpXB, _bpB1, _bpXS;

    protected override void Arrange()
    {
        ABBands.CompOf(_map).Open(Basement);

        // F, row Z2, x 8..30: Gauranlen tree on the surface, its colonist on level -1 (Ideology only).
        SurfacePlot(8, 30, Surface, Z2);
        BasementRoom(8, 30, Z2);
        // F-B, row Z2, x 36..60: tree and colonist both on the surface, under open air.
        SurfacePlot(36, 60, Surface, Z2);
        if (ModsConfig.IdeologyActive)
        {
            _treePawn = Colonist(At(12, Basement, Z2));
            _tree = Tree(At(24, Surface, Z2), _treePawn);
            _treePawnB = Colonist(At(40, Surface, Z2));
            _treeB = Tree(At(54, Surface, Z2), _treePawnB);
        }

        // G, row Z2, x 66..90: mechanitor on the surface escorted by one mech there and one on level -1.
        // H, x 94..120: band node on level -1 tuned to that mechanitor.
        SurfacePlot(66, 90, Surface, Z2);
        BasementRoom(66, 120, Z2);
        if (ModsConfig.BiotechActive)
        {
            _mechanitor = Colonist(At(70, Surface, Z2));
            _mechanitor.health.AddHediff(HediffDefOf.MechlinkImplant,
                _mechanitor.health.hediffSet.GetBrain());
            PawnComponentsUtility.AddAndRemoveDynamicComponents(_mechanitor);
            _mechNear = Mech(At(77, Surface, Z2 - 3));
            _mechFar = Mech(At(84, Basement, Z2));
            _group = _mechanitor.mechanitor?.GetControlGroup(_mechNear);
            _group?.SetWorkMode(MechWorkModeDefOf.Escort);

            _bandNode = GenSpawn.Spawn(Make("BandNode", null, Faction.OfPlayer), At(100, Basement, Z2), _map);
            _bandNode.TryGetComp<CompBandNode>().tunedTo = _mechanitor;
        }

        // I, row Z2, x 124..170: mortar on a level 1 floor, forced onto open ground on the surface.
        SurfacePlot(124, 170, Surface, Z2);
        SkyPlot(124, 134, Z2);
        _mortar = (Building_TurretGun)GenSpawn.Spawn(Make("Turret_Mortar", null, Faction.OfPlayer),
            At(128, Sky, Z2), _map);
        _mortarTarget = At(166, Surface, Z2);

        // J, row Z, x 40..64: same-floor reinstall on the surface, seen from level 1 through open air.
        SurfacePlot(40, 64);
        _bedB = Bed(At(44, Surface));
        _bpB = Reinstall(_bedB, At(58, Surface));

        // K, row Z, x 8..30: same-floor reinstall on level -1, under the surface's solid ground.
        SurfacePlot(8, 30);
        BasementRoom(8, 30);
        _bedHidden = Bed(At(12, Basement));
        _bpHidden = Reinstall(_bedHidden, At(24, Basement));

        // L, row Z2: a surface reinstall with the bed under the level 1 floor of plot I and the blueprint in open air.
        _bedHalf = Bed(At(127, Surface, Z2));
        _bpHalf = Reinstall(_bedHalf, At(150, Surface, Z2));

        // M, row Z, x 116..140: a level -1 room under open air on the surface, seen from level 1 two floors up.
        BasementRoom(116, 140);
        foreach (var cell in CellRect.FromLimits(116, Surface + Z - 5, 140, Surface + Z + 5).Cells)
        {
            foreach (var t in cell.GetThingList(_map).ToList())
            {
                if (t is Pawn p)
                {
                    LinkLinesFixture.Retire(p);
                }
                else
                {
                    t.DeSpawn();
                }
            }

            _map.terrainGrid.SetTerrain(cell, _c.Def<TerrainDef>("AB_OpenAir"));
            _map.roofGrid.SetRoof(cell, null);
            _map.fogGrid.Unfog(cell);
        }

        _bedDeep = Bed(At(120, Basement));
        _bpDeep = Reinstall(_bedDeep, At(134, Basement));

        // N, row Z, x 70..110: vanilla and link lines side by side, over gravel and rock, on the surface and on
        // level -1. Rock fills x 84..94 on the surface and x 81..97 on level -1.
        SurfacePlot(70, 110);
        BasementRoom(70, 80);
        BasementRoom(98, 110);
        foreach (var cell in CellRect.FromLimits(84, Surface + Z - 5, 94, Surface + Z + 5).Cells)
        {
            GenSpawn.Spawn(_c.Def<ThingDef>("Granite"), cell, _map);
        }

        foreach (var cell in CellRect.FromLimits(81, Basement + Z - 5, 97, Basement + Z + 5).Cells)
        {
            foreach (var t in cell.GetThingList(_map).ToList())
            {
                t.DeSpawn();
            }

            GenSpawn.Spawn(_c.Def<ThingDef>("Granite"), cell, _map);
            _map.roofGrid.SetRoof(cell, RoofDefOf.RoofRockThick);
            _map.fogGrid.Unfog(cell);
        }

        _map.roofCollapseBuffer.Clear();
        _bedS = Bed(At(74, Surface, Z + 2));
        _bpS = Reinstall(_bedS, At(104, Surface, Z + 2));
        _bedXB = Bed(At(72, Basement, Z - 3));
        _bpXB = Reinstall(_bedXB, At(104, Surface, Z - 3));
        _bedB1 = Bed(At(74, Basement, Z + 2));
        _bpB1 = Reinstall(_bedB1, At(104, Basement, Z + 2));
        _bedXS = Bed(At(76, Surface, Z - 3));
        _bpXS = Reinstall(_bedXS, At(104, Basement, Z - 3));

        // Level 1 open over the plots seen through it. Last, because clearing a surface plot under a mountain
        // re-derives level 1 above it as mountain top (ABSkySync), and clearing the roof later does not undo that.
        OpenSky(36, 60, Z2);
        OpenSky(135, 170, Z2);
        OpenSky(40, 64, Z);
        OpenSky(116, 140, Z);

        if (_tree != null)
        {
            Do(() => View(At(18, Surface, Z2), 14f));
            Record("p2-tree-other-floor", () => _tree, ends: () => new[] { _tree.TrueCenter(), _treePawn.TrueCenter() });
            Do(() => View(At(47, Sky, Z2), 14f));
            Record("p2-tree-seen-through", () => _treeB,
                ends: () => new[] { _treeB.TrueCenter(), _treePawnB.TrueCenter() });
        }

        if (_group != null)
        {
            Do(() => View(At(77, Surface, Z2), 14f, -9f));
            Record("p2-control-group", () => _mechanitor,
                () => () => _group.WorkMode.Worker.DrawControlGroupMouseOverExtra(_group),
                () => new[]
                {
                    _mechanitor.Position.ToVector3ShiftedWithAltitude(AltitudeLayer.MoteOverhead), _mechNear.DrawPos,
                    _mechFar.DrawPos,
                });
        }

        if (_bandNode != null)
        {
            Do(() => View(At(85, Basement, Z2), 18f));
            Record("p2-band-node", () => _bandNode, () =>
                {
                    var tune = _bandNode.TryGetComp<CompBandNode>().CompGetGizmosExtra().OfType<Command_Action>()
                        .FirstOrDefault(g => g.onHover != null);
                    return tune?.onHover;
                },
                () => new[] { _bandNode.DrawPos, _mechanitor.DrawPos });
        }

        Do(() =>
        {
            _mortar.OrderAttack(new LocalTargetInfo(_mortarTarget));
            _orderAccepted = ForcedTarget(_mortar) == new LocalTargetInfo(_mortarTarget);
            if (!_orderAccepted)
            {
                ForcedTargetField.SetValue(_mortar, new LocalTargetInfo(_mortarTarget));
            }

            View(At(147, Sky, Z2), 26f, -16f);
        });
        Record("p2-mortar-forced-target", () => _mortar);

        Do(() => View(At(51, Sky), 14f));
        Record("p2-same-floor-seen-through", () => _bpB);
        Do(() => View(At(18, Surface), 14f));
        Record("p2-same-floor-hidden", () => _bpHidden);
        Do(() => View(At(139, Sky, Z2), 16f));
        Record("p2-same-floor-half-hidden", () => _bpHalf);
        Do(() => View(At(127, Sky), 14f));
        Do(() => LogColumn("p2-two-floors-down", _bpDeep.Position));
        Record("p2-two-floors-down", () => _bpDeep);

        LogLineMaterials();
        Do(() => View(At(89, Surface), 16f));
        RecordAll("p2r2-surface", () => new Thing[] { _bpS, _bpXB });
        Do(() => View(At(89, Basement), 16f));
        RecordAll("p2r2-level-minus1", () => new Thing[] { _bpB1, _bpXS });
    }

    /// <summary>Open air on level 1 over rows zc-5..zc+5, so the floor below shows through whatever the map
    /// generated there (a mountain under it gives level 1 an opaque cap).</summary>
    private void OpenSky(int x0, int x1, int zc)
    {
        foreach (var cell in CellRect.FromLimits(x0, Sky + zc - 5, x1, Sky + zc + 5).Cells)
        {
            foreach (var t in cell.GetThingList(_map).ToList())
            {
                if (!(t is Pawn))
                {
                    t.DeSpawn();
                }
            }

            _map.terrainGrid.SetTerrain(cell, _c.Def<TerrainDef>("AB_OpenAir"));
            _map.roofGrid.SetRoof(cell, null);
            _map.fogGrid.Unfog(cell);
        }
    }

    private readonly Dictionary<string, bool> _columnShows = new Dictionary<string, bool>();

    /// <summary>Logs what each level shows over <paramref name="cell"/>, for a see-through case that fails.</summary>
    private void LogColumn(string name, IntVec3 cell)
    {
        var bands = ABBands.CompOf(_map);
        var levels = Enumerable.Range(0, bands.bandCount).Select(band =>
        {
            var at = bands.Translate(cell, band);
            return new
            {
                band, cell = at.ToString(), terrain = _map.terrainGrid.TerrainAt(at)?.defName,
                roof = _map.roofGrid.RoofAt(at)?.defName, edifice = _map.edificeGrid[at]?.def.defName,
                fogged = _map.fogGrid.IsFogged(at), gutter = bands.InGutter(at),
            };
        }).ToList();
        var lifted = ABBelowOverlays.TryLocalizeToView(_map, cell.ToVector3Shifted(), out var local);
        _columnShows[name] = lifted;
        _c.Event("column", new { name, viewBand = ABBandView.CurrentBand(_map), lifted, local = local.ToString(), levels });
    }

    private static readonly FieldInfo ForcedTargetField = AccessTools.Field(typeof(Building_Turret), "forcedTarget");

    private static LocalTargetInfo ForcedTarget(Building_TurretGun t) => (LocalTargetInfo)ForcedTargetField.GetValue(t);

    private Pawn Colonist(IntVec3 at)
    {
        var pawn = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer,
            forceGenerateNewPawn: true, canGeneratePawnRelations: false));
        GenSpawn.Spawn(pawn, at, _map);
        pawn.drafter.Drafted = true; // stands still
        return pawn;
    }

    private Pawn Mech(IntVec3 at)
    {
        var mech = PawnGenerator.GeneratePawn(new PawnGenerationRequest(_c.Def<PawnKindDef>("Mech_Lifter"),
            Faction.OfPlayer, forceGenerateNewPawn: true));
        GenSpawn.Spawn(mech, at, _map);
        _mechanitor.relations.AddDirectRelation(PawnRelationDefOf.Overseer, mech);
        if (mech.drafter != null)
        {
            mech.drafter.Drafted = true;
        }

        return mech;
    }

    private Thing Tree(IntVec3 at, Pawn connectTo)
    {
        var tree = (Plant)GenSpawn.Spawn(_c.Def<ThingDef>("Plant_TreeGauranlen"), at, _map);
        tree.Growth = 1f;
        tree.TryGetComp<CompTreeConnection>().ConnectToPawn(connectTo, 0.5f);
        return tree;
    }

    protected override void Verify(Context c)
    {
        int slot = ABBands.CompOf(_map).Slot;
        Vector3 Up(Vector3 v, int floors) => new Vector3(v.x, v.y, v.z + floors * slot);
        Vector3[] Ends(string name) => _seen.TryGetValue(name, out var s) ? s.Ends : null;

        c.Check("tree cases ran (Ideology active)", _tree != null);
        if (_tree != null && Ends("p2-tree-other-floor") is Vector3[] t)
        {
            // Tree on the surface, colonist on level -1, viewing the surface.
            CrossFloor(c, "p2-tree-other-floor", t[0], Up(t[1], 1), -1);
        }

        if (_treeB != null && Ends("p2-tree-seen-through") is Vector3[] tb)
        {
            // Both on the surface, viewed from level 1: vanilla's orange line, lifted into view, no tag.
            SameFloor(c, "p2-tree-seen-through", Up(tb[0], 1), Up(tb[1], 1), s_orange, "orange", 0.2f);
        }

        c.Check("mech cases ran (Biotech active, control group found)", _group != null && _bandNode != null);
        if (_group != null && Ends("p2-control-group") is Vector3[] g && _seen.TryGetValue("p2-control-group",
                out var seen))
        {
            var name = "p2-control-group";
            var detail = Detail(seen, g[0], Up(g[2], 1));
            c.Check(name + ": both mechs are in the escort group",
                _group.MechsForReading.Contains(_mechNear) && _group.MechsForReading.Contains(_mechFar),
                new { mechs = _group.MechsForReading.Select(m => m.LabelShort).ToList() });
            c.Check(name + ": the same-floor mech keeps vanilla's thin white line",
                seen.Lines.Any(l => l.White && Mathf.Abs(l.Width - 0.1f) < 0.001f && JoinsAt(l, g[0], g[1])), detail);
            c.Check(name + ": a cyan line joins the mechanitor to the level -1 mech, lifted",
                seen.Lines.Any(l => l.Cyan && Joins(l, g[0], Up(g[2], 1))), detail);
            c.Check(name + ": only the level -1 mech is tagged",
                seen.Tags.Distinct().Count() == 1 && seen.Tags.All(x => x.level == -1
                    && Vector3.Distance(Flat(x.pos), Flat(Up(g[2], 1))) < 0.1f), detail);
        }

        if (_bandNode != null && Ends("p2-band-node") is Vector3[] b)
        {
            // Band node on level -1, its mechanitor on the surface, viewing level -1.
            CrossFloor(c, "p2-band-node", b[0], Up(b[1], -1), 0);
        }

        c.Check("p2-mortar-forced-target: the mod accepts a forced target on another floor", _orderAccepted,
            new { target = _mortarTarget.ToString(), now = ForcedTarget(_mortar).ToString() });
        CrossFloor(c, "p2-mortar-forced-target", _mortar.TrueCenter(), Up(_mortarTarget.ToVector3Shifted(), 1), 0);

        // Same floor seen through the viewed one: the vanilla line lifted into view, no tag.
        SameFloor(c, "p2-same-floor-seen-through", Up(_bpB.TrueCenter(), 1), Up(_bedB.TrueCenter(), 1));
        // Same floor hidden under the viewed one: vanilla's line where vanilla draws it.
        SameFloor(c, "p2-same-floor-hidden", _bpHidden.TrueCenter(), _bedHidden.TrueCenter());
        // Same floor, the blueprint seen through open air and the bed hidden under a level 1 floor. Current
        // behaviour: one visible end is enough, so the whole line is lifted (vanilla colour, no tag) and its bed end
        // lies on the level 1 floor over the hidden bed.
        SameFloor(c, "p2-same-floor-half-hidden", Up(_bpHalf.TrueCenter(), 1), Up(_bedHalf.TrueCenter(), 1));
        // Same floor two levels below the viewed one, through open air on both: lifted two floors. The first
        // check is the fixture's own, so a column that doesn't show through reads as a fixture failure.
        c.Check("p2-two-floors-down: the blueprint shows through both open floors (fixture)",
            _columnShows.TryGetValue("p2-two-floors-down", out var shows) && shows);
        SameFloor(c, "p2-two-floors-down", Up(_bpDeep.TrueCenter(), 2), Up(_bedDeep.TrueCenter(), 2));

        // Side by side: the vanilla white line and the link line on each floor.
        if (_seen.TryGetValue("p2r2-surface", out var surface))
        {
            c.Check("p2r2-surface: the vanilla white line joins the same-floor pair",
                surface.Lines.Any(l => l.White && Joins(l, _bpS.TrueCenter(), _bedS.TrueCenter())),
                Detail(surface, _bpS.TrueCenter(), _bedS.TrueCenter()));
            c.Check("p2r2-surface: the link line joins the blueprint to its level -1 bed",
                surface.Lines.Any(l => l.Cyan && Joins(l, _bpXB.TrueCenter(), Up(_bedXB.TrueCenter(), 1))),
                Detail(surface, _bpXB.TrueCenter(), Up(_bedXB.TrueCenter(), 1)));
        }

        if (_seen.TryGetValue("p2r2-level-minus1", out var minus1))
        {
            c.Check("p2r2-level-minus1: the vanilla white line joins the same-floor pair",
                minus1.Lines.Any(l => l.White && Joins(l, _bpB1.TrueCenter(), _bedB1.TrueCenter())),
                Detail(minus1, _bpB1.TrueCenter(), _bedB1.TrueCenter()));
            c.Check("p2r2-level-minus1: the link line joins the blueprint to its surface bed",
                minus1.Lines.Any(l => l.Cyan && Joins(l, _bpXS.TrueCenter(), Up(_bedXS.TrueCenter(), -1))),
                Detail(minus1, _bpXS.TrueCenter(), Up(_bedXS.TrueCenter(), -1)));
        }
    }
}

public sealed class LinkLinesOrdinary : LinkLinesCase
{
    public override string Id => "linklines.ordinary";

    public override string Intent => "Issue #110: on an ordinary single-floor map the reinstall line is vanilla's";

    public override FixtureProvider Fixture => new LinkLinesPlainFixture();

    private Building _bed;
    private Blueprint_Install _bp;
    private Building_TurretGun _mortar;
    private IntVec3 _target;

    protected override void Arrange()
    {
        SurfacePlot(15, 35, 0);
        _bed = Bed(At(19, 0));
        _bp = Reinstall(_bed, At(30, 0));
        Do(() => View(At(25, 0), 14f));
        Record("ordinary-map", () => _bp);

        SurfacePlot(5, 60, 0, 50);
        _mortar = (Building_TurretGun)GenSpawn.Spawn(Make("Turret_Mortar", null, Faction.OfPlayer), At(8, 0, 50),
            _map);
        _target = At(50, 0, 50);
        Do(() =>
        {
            _mortar.OrderAttack(new LocalTargetInfo(_target));
            View(At(29, 0, 50), 24f);
        });
        Record("ordinary-mortar", () => _mortar);
    }

    protected override void Verify(Context c)
    {
        SameFloor(c, "ordinary-map", _bed.TrueCenter(), _bp.TrueCenter());
        var a = _mortar.TrueCenter();
        var b = _target.ToVector3Shifted();
        a.y = b.y = AltitudeLayer.MetaOverlays.AltitudeFor();
        SameFloor(c, "ordinary-mortar", a, b, Building_TurretGun.ForcedTargetLineMat, "forced-target", 0.2f);
    }
}

using System;
using W = Waylith.Rendering;
using SW = AsAboveSoBelow.ABStackedWaylith;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using AsAboveSoBelow;
using Brutal.VulkanApi;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Rwtf;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;

// Stacked rendering (#145): each lower floor is drawn by the game into its own image and shown through the
// openings of the floor above. Standalone rwtf adapter (Harmony + this mod; Biotech and Odyssey for the cases
// that say so). Run with `--rendered`; the cases read their own screenshots. Host config: fixtureMode
// "scenario", fixtureContract mirrors StackedFixture.Contract, initialWorldRecipe "finite-no-pawn-v2",
// progression {"mode": "native-frames-v1", "frameLimit": 100000, "wallSeconds": 590}, and run with --ticks 99000.
//
// One scenario, aasb.stacked-render; parameter "set" picks the parts (comma separated).
//
//   camera    Run alone with Tests/TestDefs, width 126, upper 3 and a 16:10 window. Compare
//             direct and lower dynamic draws at the camera edge and inside a 7x7 opening.
//             Use keep=0 to force live sections, also supported for cull, atomic, scope and uilayers.
//   scope     Run alone at 1280x800 with Tests/TestDefs. Nested lower walks and real despawns,
//             planning recursion, capture ownership, partial setup, cleanup and next-frame recovery.
//   persist   Run separately for failure=sections, dynamic (postfix), init, nested, format or restore.
//             Each process logs one deliberate guard error. Vanilla also logs the caught nested
//             fault. Check the full log. Only init, nested and format should leave one TempJob array.
//   refusals  Run separately for refusal=target, short or omit. Exercise the atomic hooks for
//             long enough to warn once, with a healthy interval and an idle interval.
//   scenestorage Run alone with Tests/TestDefs, width 126, upper 3, tile 13 and a resizable window.
//             Check three lower floors with two scene-copy points, retained and live draws, and idle retirement.
//             Check the submitted scissors and a visible read from outside the final scissor.
//             sceneTied=1 adds a third point at the first queue and exercises direct instancing.
//   atomic    Run alone at 1280x800 with Tests/TestDefs. Check consecutive fault and recovery frames,
//             partial preparation and recording, grabs, backdrop, overlap, resize and map changes.
//             Optional atomicThrow=1 exercises the real ErrorOnce path. Run separately and expect
//             the harness to report the one injected target creation error even on the fixed build.
//   shade-stop Run alone at 1920x1200. Compare prebuilt shade before and after regeneration
//             following a managed terminal stop, or use shadeStop=guard to exercise re-arm.
//   view-setup-stop Run alone. Inject a managed depth provisioning fault. Run separately with
//             viewFormatter=reenter, null or throw. Refuse setup during cleanup and formatting.
//   check     Verify one lower and one viewed feature surround the host map feature.
//             For expectCheck=fail, also pass expectReason=<invariant identifier>, for example
//             AB_BandSunShadow. The missing list and one dialog must name it. If the harness
//             rejects a startup error before the case runs, use an early window observer.
//   hidden    A change under a solid upper floor gives no difference from above, with the floor below drawn
//             from kept items; the same change under an opening does. Terrain, paint, pollution (Biotech), building, wall, item, snow, water, plant, pawn,
//             seen from +1 and +3.
//   bugs      The spike's bug layouts: paint under stacked walls under a thin rooftop, water under an eroded
//             thin rooftop, a varied floor under solid ground with rocks, a hidden rim cell (clean, polluted,
//             opened). Every state of each layout must look the same from above.
//   edits     A change below an opening shows from +1, +2 and +3 on the second frame, and dirties nothing on
//             the floors above except with the signals sent up for changes below (UpFlags).
//   keep      With section items kept (warmed first), a change below an opening shows from +1, +2 and +3
//             on the second frame: terrain, wall, item, paint, pollution (Biotech), snow, water, plant.
//   soak      Many view moves and edits: kept entries, items and item sets stay bounded (counts reported).
//   inst      Draws issued one by one and as instanced batches show at every depth, including a batch with one
//             instance in the opening and another far away.
//   weather   Rain and snow are drawn once (by the viewed floor); no lower floor's image gets a sky overlay,
//             the band curtain or an image quad.
//   shadows   Sun shadows on a lower floor seen through an opening match its direct view at 07, 12 and 17 h,
//             with walls just outside the opening as casters.
//   sunseam   Run alone at width 192 and 1280x800. Compare both caster bands
//             across the seam at local 07 and 12 h. Run with keep=0 and wideGutter=1 as controls.
//   treeshadow Run alone with width=126 and upper=1. A tree's shadow through an opening that only the shadow
//             reaches, compared with the direct view. Run with keep=0 as well.
//   switch    (Odyssey) Torrential rain, then a settings save: the lower floor still shows.
//   life      Images are released with no opening in view, in planet view, on another map and when the
//             rendering kill switch is tripped; a resize replaces them. Kept section items are dropped on
//             the map change and the resize.
//   interact  Click-through, selection, overlays, lift-target highlight, fleck mirror up and not down.
//   brackets  The selection bracket and the targeting highlight of a thing below an opening draw over it (pixels).
//   uimarks   UI marks on the floor below an opening: a mine designation, a thing overlay (broken down), a
//             forbidden item, the home area and (Odyssey) a vacuum warning icon are not drawn through the
//             opening from +1, and show when that floor is viewed. A lit shell's burning wick shows from both.
//             A stockpile zone is reported only (uilayers checks it).
//             Runs with the UI on: vanilla draws no area overlay in screenshot mode.
//   uilayers  UI section layers on the floor below an opening: a stockpile zone, a plan, the power grid while
//             a conduit is being placed and each loaded mod pipe overlay while its pipe is being placed (DBH,
//             CCC, Rimefeller, VEF PipeSystem through Milk Pipe Network) are not drawn through the opening
//             from +1, and show when that floor is viewed; the placement line is not copied into the floor's
//             image. The UI gates (drawWorldOverlays, showZones, the overlay stamps, the selected designator)
//             read as off inside every lower pass and have their own values before and after it, also when the
//             pass throws. With the gates left alone (the old behaviour) and hidden, every other layer draws
//             the same into the floor's image, mod world-art layers included (the ground and floor 0's things
//             must be counted both times). A zone and a plan added on floor 0 while +1 is viewed show when
//             floor 0 is viewed, and are gone after the same for their removal. Odyssey's landing outline's draw
//             is patched (not drawn: it needs a launched gravship). At the end the set's hooks come off and the
//             lower floors are kept again.
//   uiseam    Designations on the floor below's top playable row (a hauled chunk, floor paint, building paint),
//             which vanilla's view rect grown by 3 cells reaches across the 2-row gutter: not drawn past +1's
//             south edge at close zoom, nor (when the whole band fits on screen, e.g. width=110)
//             through an opening over that row; shown when floor 0 is viewed.
//   offfloor  Run alone with width 80. Marks of another floor in the empty area past the viewed floor's south
//             and north edges: a forbidden X, a batched cell designation, a selection bracket and a question
//             mark. None is drawn there; each shows when its own floor is viewed. With the whole floor on
//             screen, a pawn below an opening has its dot and its name at the opening, also while it walks in
//             and out from under the floor, and neither past the edge.
//   glow      Campfires (day and night), sun lamps (day) and standing lamps (night) below an opening are as
//             bright through it as directly.
//   colour    Plain, drop shadow, depth dim (0.8 per floor) and a fog edge below an opening, against the direct
//             view: the drop shadow darkens only the edge cell, the dim follows the depth.
//   paint     Two cells painted the same RGB, one with alpha 0 and one with 1/255, look the same through an
//             opening as directly (the image's alpha must not drop pixels).
//   settings  A settings save on the same map drops kept section items. A settings save and a paint change
//             while another map is current leave this map as a fresh rebuild would.
//   oldsettings A settings file from before 1b (stackedRender, belowPawnCache) loads without errors, keeps
//             the dim settings and gives the cache settings their defaults.
//   cache     The "Cache lower floors" setting: off draws the floor below live, keeps nothing and gives the
//             same picture; back on keeps again; off while no lower floor is drawn lets go of everything.
//   rim       A ground change straight under a +2 rim cell, seen through +1's open air, shows in the rim
//             cell's cleared margin as a fresh rebuild shows it. Every section within reach on every floor
//             that can see a change gets the below-change signal and not the rim-art one, and of their
//             layers only the root fill listens to it.
//   outer     Another caller's capture during the frame keeps its draws and the frame's lower passes.
//   water     Deep, shallow and moving water and a shore below an opening, compared with the direct view at noon and night. Two wet lower floors share a view.
//   corners   A mountain top block on +1 over a painted wood floor: the transparent margin of its atlas edge
//             tiles shows the floor below exactly as the same view with the block taken away, on an edge cell
//             and a corner cell, and an interior cell of the block does not (SectionLayer_ABMountainCap's
//             clear squares). Depth dim on, so a copy of the ground at full brightness differs; drop shadow off.
//             With the drop shadow on, the margin is as dark as the shaded floor beside it. A rim on the band's
//             top row (its drop is the gutter), with the only opening in view four rows south: the floor
//             below's reach takes in the cell under it, so the floor below is drawn under its margin.
//   shadowfar Sun shadows from casters in sections only the lower pass's own shadow rect selects: the query
//             returns the pass's rect, and the opening matches the direct view. The pixels are also taken
//             with the fix out (reported; they don't differ, see the step). Parameter nosunpatch=1 removes
//             the fix for the whole run.
//   probe     With items kept, a change no section signal carries (a direct layer Regenerate, a material's texture
//             or colour, a disabled submesh, a swapped material, night, terrain or lighting drawing off, refog, a
//             global shader keyword, a roof) gives the same picture as the same state drawn live, from +2 and +3.
//             Section edges turn keeping off.
//   stale     A destroyed material: the kept picture matches the live one. Replaced materials leave no probes
//             behind. Submeshes removed from a kept layer, or from a layer drawn live because one of its
//             materials has two passes, are not held by the section's entry. The rotating refresh: with it
//             off, that layer stays live once the two-pass material is gone, and a render queue change no
//             check follows stays in the kept picture; with it on (1 s, and 0.25 s for the queue), each is put
//             right within one period, the picture taken at that deadline. The same holds over ten short
//             returns to the floor (0.25 s), panning off the marker across each of its due times (1 s), and
//             setting never back to 1 s just after a due time. A draw-path patch added while the map is
//             shown turns keeping off (and one on the seven-argument Graphics.DrawMesh) within about a second,
//             logs one warning, reports no section kept while it is on, and keeping comes back within about a
//             second of its removal.
//   away      Nothing is kept after 420 frames of surface view or planet view, nothing of the colony map is held
//             while another map is current (nor by the reach masks or the sun-shadow rect), and a game start
//             or load drops everything: on the main thread at
//             its next frame, including the harness's real save and load at the end of the run. Flipping
//             between views with and without lower floors, with saves and edits mixed in, fails nothing.
//   order     A kept see-through draw follows a mesh rebuilt at another height, a colour changed while the
//             floor is not drawn (after the material's probe left the table) and a destroyed mesh. Each kept
//             picture matches the live one. Run with the refresh off, as is probe, so they test the checks.
//   light     Each floor lit by its own lighting: stacked walls and overhangs at 23 h, lamps on one floor
//             only, every floor through openings against its direct view at 12 and 23 h.
//   review    A queue 3101 draw, opaque art with alpha 0.25 on a solid cell, the planet-backdrop frame.
//   bake      A pawn-cache bake while lower floors show.        postfx  Saturation 1, 0, 1 on both floors.
//   deep      A marker at the bottom of a shaft shows from every floor up to six above (lower=3).
//   grabs     0 to 9 scene grab points in one frame read the layered picture over an opening and solid ground.
//   overlap   A portrait bake while the render thread is held in the coverage scope keeps its blend and pixels.
//   resize    Each frame slot has its own viewed image at every window size, and every slot is composited.
//   lowergrabs Royalty. Prime red and blue, then check the same invisible pawn directly and through an opening. Run with keep=0 and keep=1.
//   invis     Real psychic invisibility at a ledge and on solid ground, at 23 h with a lamp on each floor.
//   frames    A captured lower-floor draw reaches the render thread with the texture, rectangle and tint it
//             was captured with, while panning and while switching between landings with different lowest
//             floors, with and without the render thread held while the next frame is captured.
//   media     Screenshots for review (no checks).
//   reference Frozen viewed-only, kept and live comparison. See Tests/StackedReference.md.
//   perf      Historical moving diagnostic. Callback windows mix frames and maps. Configs in "cfgs":
//             "kept"/"live" (ABStackedWaylith.Keep), "off" (cache setting off), "norefresh", "refresh" (1 s)
//             and "fast" (0.25 s). Each view starts with an unmeasured step and the configs take turns going
//             first. speed=ultrafast measures ticks per second. perfGrabs=N draws N scene grab effects.
//             stackTotal includes both feature captures. The historical ours measure omits view capture.
//             lowerBytes and viewBytes are main-thread allocations inside those two captures.
public sealed class StackedFixture : FixtureProvider
{
    public override FixtureContract Contract => new FixtureContract
    {
        Id = "aasb-stacked-render",
        Version = "1",
        Intent = "Generate a natural banded colony on a pinned world tile for stacked rendering checks",
        HorizonTicks = 100000,
        Capabilities = new[] { "generated-map", "environment", "save-reload" },
        Interventions = new[]
        {
            "placeholder-map-kept", "real-banded-generation", "natural-world-tile-unmodified", "map-seed-string",
            "start-time-noon", "storyteller-disabled", "random-diseases-disabled", "random-mental-states-disabled",
            "clear-weather", "ambient-wildlife-disabled", "setup-pawn-world-retirement",
        },
        Invariants = new Dictionary<string, double> { { "minimumBands", 2 } },
    };

    /// <summary>The small unbanded map the run starts on, kept for the map-change case.</summary>
    internal static Map Other;

    static int Width(Context c) => int.Parse(c.Parameter("width", "126"));

    internal static int Upper(Context c) => int.Parse(c.Parameter("upper", "3"));
    internal static int Lower(Context c) => int.Parse(c.Parameter("lower", "1"));

    public override void Setup(Context c)
    {
        var settings = ABMod.Settings;
        var old = (settings.upperLevels, settings.lowerLevels);
        settings.upperLevels = settings.lowerLevels = 0;
        try
        {
            new MapRecipe { Size = 75, Seed = 65000, Biome = "Desert", Weather = "Clear", Temperature = 21 }.Generate(c);
        }
        finally
        {
            (settings.upperLevels, settings.lowerLevels) = old;
        }
        Map placeholder = c.Map;
        settings.upperLevels = Upper(c);
        settings.lowerLevels = Lower(c);
        settings.allowMoreFloors = settings.upperLevels + settings.lowerLevels + 1 > 7;
        var biome = c.Def<BiomeDef>(c.Parameter("biome", "TemperateForest"));
        var wanted = (Hilliness)Enum.Parse(typeof(Hilliness), c.Parameter("hilliness", "Mountainous"));
        int tile = int.Parse(c.Parameter("tile", "-1"));
        if (tile < 0)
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
        if (Find.WorldObjects.AnyWorldObjectAt(tile))
            throw new Unsupported("Tile " + tile + " is taken");
        c.Event("world-tile", new
        {
            worldSeed = Find.World.info.seedString, tile, biome = st.PrimaryBiome.defName, hilliness = st.hilliness.ToString(),
            activeMods = LoadedModManager.RunningModsListForReading.Select(m => m.PackageId).ToArray(),
        });
        c.ReleaseEnvironment();
        var parent = (MapParent)WorldObjectMaker.MakeWorldObject(WorldObjectDefOf.Settlement);
        parent.Tile = tile;
        parent.SetFaction(Faction.OfPlayer);
        Find.WorldObjects.Add(parent);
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
        c.Event("map-generated", new { worldSeed = prior, tile, seed, size = new[] { map.Size.x, map.Size.z } });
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
        Other = placeholder;
        c.ConfigureEnvironment(new EnvironmentPolicy
        {
            Weather = "Clear", Storyteller = false, RandomDiseases = false, RandomMentalStates = false,
            SuppressWildlife = true,
        });
    }

    public override void Validate(Context c, string stage)
    {
        var bands = ABBands.CompOf(c.Map);
        bool pass = c.Map.Size.x == Width(c) && bands != null && bands.Banded && bands.bandCount == 1 + Lower(c) + Upper(c)
                    && bands.surfaceBand == Lower(c);
        c.Check("banded generation fixture " + stage, pass);
        c.Event("fixture-validation", new { stage, supported = true, passed = pass, invariants = Contract.Invariants });
    }
}

/// <summary>Screenshot pixels.</summary>
public static class StackedPixels
{
    static readonly byte[] pngEnd = { 0, 0, 0, 0, (byte)'I', (byte)'E', (byte)'N', (byte)'D', 0xAE, 0x42, 0x60, 0x82 };

    /// <summary>How long to wait for a screenshot. Real time: the uncapped sets run about 1000 frames a second.</summary>
    public const double WriteSeconds = 20;

    /// <summary>The whole PNG is on disk. The game writes screenshots on a background thread, straight
    /// to the final path, so the file can be there with only part of its data.</summary>
    public static bool Written(string path)
    {
        if (!File.Exists(path)) return false;
        try
        {
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (file.Length < pngEnd.Length) return false;
                file.Seek(-pngEnd.Length, SeekOrigin.End);
                foreach (byte want in pngEnd) if (file.ReadByte() != want) return false;
                return true;
            }
        }
        catch (IOException) { return false; } // still open for writing
    }

    public sealed class Image
    {
        public int w, h;
        public Color32[] px;
    }

    public static Image Load(string path)
    {
        if (!File.Exists(path))
            return null;
        var tex = new Texture2D(2, 2);
        try
        {
            if (!tex.LoadImage(File.ReadAllBytes(path)))
                return null;
            return new Image { w = tex.width, h = tex.height, px = tex.GetPixels32() };
        }
        finally
        {
            UnityEngine.Object.Destroy(tex);
        }
    }

    /// <summary>Screen pixels (origin bottom left) of a world x/z rectangle at the current camera.</summary>
    public static RectInt ScreenRect(float minX, float minZ, float maxX, float maxZ)
    {
        Camera cam = Find.Camera;
        Vector3 p = cam.transform.position;
        float halfH = cam.orthographicSize, halfW = halfH * Screen.width / Screen.height;
        int x0 = Mathf.FloorToInt((minX - (p.x - halfW)) / (2 * halfW) * Screen.width);
        int x1 = Mathf.CeilToInt((maxX - (p.x - halfW)) / (2 * halfW) * Screen.width);
        int y0 = Mathf.FloorToInt((minZ - (p.z - halfH)) / (2 * halfH) * Screen.height);
        int y1 = Mathf.CeilToInt((maxZ - (p.z - halfH)) / (2 * halfH) * Screen.height);
        x0 = Mathf.Clamp(x0, 0, Screen.width); x1 = Mathf.Clamp(x1, 0, Screen.width);
        y0 = Mathf.Clamp(y0, 0, Screen.height); y1 = Mathf.Clamp(y1, 0, Screen.height);
        return new RectInt(x0, y0, Math.Max(0, x1 - x0), Math.Max(0, y1 - y0));
    }

    /// <summary>The screen rectangle of a cell rectangle, inset by <paramref name="inset"/> cells.</summary>
    public static RectInt Cells(CellRect r, float inset = 0.2f) =>
        ScreenRect(r.minX + inset, r.minZ + inset, r.maxX + 1 - inset, r.maxZ + 1 - inset);

    /// <summary>Pixels in <paramref name="area"/> (scaled from screen to image size) whose largest channel
    /// difference is over <paramref name="tolerance"/>.</summary>
    public static int Diff(Image a, Image b, RectInt area, int tolerance, out int total, out int exact)
    {
        total = 0;
        exact = 0;
        if (a == null || b == null || a.w != b.w || a.h != b.h)
            return -1;
        float sx = a.w / (float)Screen.width, sy = a.h / (float)Screen.height;
        int x0 = (int)(area.xMin * sx), x1 = (int)(area.xMax * sx), y0 = (int)(area.yMin * sy), y1 = (int)(area.yMax * sy);
        int n = 0;
        for (int y = Math.Max(0, y0); y < Math.Min(a.h, y1); y++)
            for (int x = Math.Max(0, x0); x < Math.Min(a.w, x1); x++)
            {
                Color32 p = a.px[y * a.w + x], q = b.px[y * a.w + x];
                int d = Math.Max(Math.Abs(p.r - q.r), Math.Max(Math.Abs(p.g - q.g), Math.Abs(p.b - q.b)));
                total++;
                if (d > 0) exact++;
                if (d > tolerance) n++;
            }
        return n;
    }

    public static int Count(Image a, RectInt area, Func<Color32, bool> pred)
    {
        if (a == null)
            return -1;
        float sx = a.w / (float)Screen.width, sy = a.h / (float)Screen.height;
        int x0 = (int)(area.xMin * sx), x1 = (int)(area.xMax * sx), y0 = (int)(area.yMin * sy), y1 = (int)(area.yMax * sy);
        int n = 0;
        for (int y = Math.Max(0, y0); y < Math.Min(a.h, y1); y++)
            for (int x = Math.Max(0, x0); x < Math.Min(a.w, x1); x++)
                if (pred(a.px[y * a.w + x])) n++;
        return n;
    }

    /// <summary>Mean luminance in an area, 0..255.</summary>
    public static double LumaMean(Image a, RectInt area)
    {
        if (a == null)
            return -1;
        float sx = a.w / (float)Screen.width, sy = a.h / (float)Screen.height;
        int x0 = (int)(area.xMin * sx), x1 = (int)(area.xMax * sx), y0 = (int)(area.yMin * sy), y1 = (int)(area.yMax * sy);
        double s = 0; int n = 0;
        for (int y = Math.Max(0, y0); y < Math.Min(a.h, y1); y++)
            for (int x = Math.Max(0, x0); x < Math.Min(a.w, x1); x++)
            {
                Color32 p = a.px[y * a.w + x];
                s += 0.299 * p.r + 0.587 * p.g + 0.114 * p.b; n++;
            }
        return n == 0 ? -1 : s / n;
    }

    public static double LocalLumaContrast(Image image, RectInt area)
    {
        float sx = image.w / (float)Screen.width, sy = image.h / (float)Screen.height;
        int x0 = Math.Max(0, (int)(area.xMin * sx)), x1 = Math.Min(image.w, (int)(area.xMax * sx));
        int y0 = Math.Max(0, (int)(area.yMin * sy)), y1 = Math.Min(image.h, (int)(area.yMax * sy));
        static double Luma(Color32 p) => 0.299 * p.r + 0.587 * p.g + 0.114 * p.b;
        double sum = 0;
        int count = 0;
        for (int y = y0; y < y1 - 1; y++)
            for (int x = x0; x < x1 - 1; x++)
            {
                int i = y * image.w + x;
                double centre = Luma(image.px[i]);
                sum += Math.Abs(centre - Luma(image.px[i + 1]));
                sum += Math.Abs(centre - Luma(image.px[i + image.w]));
                count += 2;
            }
        return count == 0 ? 0 : sum / count;
    }

    /// <summary>Standard deviation of luminance in an area, 0..255.</summary>
    public static double LumaStd(Image a, RectInt area)
    {
        if (a == null)
            return -1;
        float sx = a.w / (float)Screen.width, sy = a.h / (float)Screen.height;
        int x0 = (int)(area.xMin * sx), x1 = (int)(area.xMax * sx), y0 = (int)(area.yMin * sy), y1 = (int)(area.yMax * sy);
        double s = 0, s2 = 0; int n = 0;
        for (int y = Math.Max(0, y0); y < Math.Min(a.h, y1); y++)
            for (int x = Math.Max(0, x0); x < Math.Min(a.w, x1); x++)
            {
                Color32 p = a.px[y * a.w + x];
                double l = 0.299 * p.r + 0.587 * p.g + 0.114 * p.b;
                s += l; s2 += l * l; n++;
            }
        if (n == 0) return 0;
        double m = s / n;
        return Math.Sqrt(Math.Max(0, s2 / n - m * m));
    }
}

/// <summary>Per-frame timing hooks for the perf part.</summary>
public static class StackedTiming
{
    public static long mapUpdate, frameCapture, hostCapture, lowerCapture, viewCapture, lowerBytes, viewBytes;
    static bool installed;

    /// <summary>The speed the perf steps want. The host's frame callback sets Normal after the
    /// scenario's own callback, so this is reapplied just before the game ticks.</summary>
    public static TimeSpeed speed = TimeSpeed.Normal;

    static void PreTick(TickManager __instance)
    {
        if (speed != TimeSpeed.Normal) __instance.CurTimeSpeed = speed;
    }
    public static string presentMode = "", notes = "";

    public static void Stop()
    {
        new Harmony("aasb.stacked-render.timing").UnpatchAll("aasb.stacked-render.timing");
        installed = false;
        notes = "";
    }

    public static void Install(Context c, bool uncap = true)
    {
        if (installed) return;
        installed = true;
        var h = new Harmony("aasb.stacked-render.timing");
        h.Patch(AccessTools.Method(typeof(Map), nameof(Map.MapUpdate)), prefix: new HarmonyMethod(typeof(StackedTiming), nameof(Pre)),
            postfix: new HarmonyMethod(typeof(StackedTiming), nameof(PostMap)));
        h.Patch(AccessTools.Method(typeof(TickManager), nameof(TickManager.TickManagerUpdate)), prefix: new HarmonyMethod(typeof(StackedTiming), nameof(PreTick)));
        try
        {
            Type fr = AccessTools.TypeByName("Waylith.Rendering.FrameRenderer");
            Type mf = AccessTools.TypeByName("RimWorldWaylith.Rendering.MapRenderFeature");
            h.Patch(AccessTools.Method(fr, "CaptureFrame"), prefix: new HarmonyMethod(typeof(StackedTiming), nameof(Pre)),
                postfix: new HarmonyMethod(typeof(StackedTiming), nameof(PostFrame)));
            h.Patch(AccessTools.Method(mf, "CaptureFrame"), prefix: new HarmonyMethod(typeof(StackedTiming), nameof(Pre)),
                postfix: new HarmonyMethod(typeof(StackedTiming), nameof(PostHost)));
            void TimeFeature(string name, string post)
            {
                Type feature = AccessTools.Inner(typeof(ABStackedWaylith), name);
                h.Patch(AccessTools.Method(feature, "CaptureFrame"), prefix: new HarmonyMethod(typeof(StackedTiming), nameof(PreFeature)),
                    postfix: new HarmonyMethod(typeof(StackedTiming), post));
            }
            TimeFeature("Feature", nameof(PostLower));
            TimeFeature("ViewFeature", nameof(PostView));
            // Legacy diagnostic only. The platform can still impose FIFO presentation.
            if (!uncap) { c.Event("timing-installed", new { notes, uncap }); return; }
            Type win = AccessTools.TypeByName("Waylith.EngineWindow");
            Type vs = AccessTools.TypeByName("Waylith.Graphics.VSyncMode");
            AccessTools.Method(win, "SetVSyncMode").Invoke(null, new object[] { Enum.ToObject(vs, 0) });
            Application.targetFrameRate = -1;
            AccessTools.Property(win, "TargetFrameRateOverride").SetValue(null, (int?)0);
        }
        catch (Exception e)
        {
            notes += e.GetType().Name + ": " + e.Message;
        }
        c.Event("timing-installed", new { notes });
    }

    public static string PresentMode()
    {
        try
        {
            Type app = AccessTools.TypeByName("Waylith.EngineApplication");
            object inst = AccessTools.Property(app, "Instance").GetValue(null);
            object rc = AccessTools.Property(app, "RenderContext").GetValue(inst);
            return AccessTools.Property(rc.GetType(), "PresentMode")?.GetValue(rc)?.ToString();
        }
        catch (Exception e)
        {
            return e.GetType().Name;
        }
    }

    public static void PreFeature(out (long time, long bytes) __state) =>
        __state = (Stopwatch.GetTimestamp(), GC.GetAllocatedBytesForCurrentThread());
    public static void PostLower((long time, long bytes) __state)
    {
        lowerCapture += Stopwatch.GetTimestamp() - __state.time;
        lowerBytes += GC.GetAllocatedBytesForCurrentThread() - __state.bytes;
    }
    public static void PostView((long time, long bytes) __state)
    {
        viewCapture += Stopwatch.GetTimestamp() - __state.time;
        viewBytes += GC.GetAllocatedBytesForCurrentThread() - __state.bytes;
    }

    public static void Pre(out long __state) { __state = Stopwatch.GetTimestamp(); }
    public static void PostMap(long __state) { mapUpdate += Stopwatch.GetTimestamp() - __state; }
    public static void PostFrame(long __state) { frameCapture += Stopwatch.GetTimestamp() - __state; }
    public static void PostHost(long __state) { hostCapture += Stopwatch.GetTimestamp() - __state; }
}

/// <summary>Draw hooks for the instanced test: one runs inside every DrawDynamicThings (so a
/// lower floor's pass captures it in that floor's list), one after the map's update (so only
/// the frame-list walk can hand it to a lower floor).</summary>
public static class StackedDraws
{
    public static Action inDynamic, afterMap;
    static bool installed;

    public static void Install()
    {
        if (installed) return;
        installed = true;
        var h = new Harmony("aasb.stacked-render.draws");
        h.Patch(AccessTools.Method(typeof(DynamicDrawManager), nameof(DynamicDrawManager.DrawDynamicThings)),
            postfix: new HarmonyMethod(typeof(StackedDraws), nameof(Dynamic)));
        h.Patch(AccessTools.Method(typeof(Map), nameof(Map.MapUpdate)), postfix: new HarmonyMethod(typeof(StackedDraws), nameof(AfterMap)));
    }

    public static void Stop()
    {
        inDynamic = null;
        afterMap = null;
        new Harmony("aasb.stacked-render.draws").UnpatchAll("aasb.stacked-render.draws");
        installed = false;
    }

    static void Dynamic() => inDynamic?.Invoke();
    static void AfterMap(Map __instance) { if (__instance == Find.CurrentMap) afterMap?.Invoke(); }
}

public static class StackedBake
{
    public static Action extra;
    static bool installed;

    public static void Install()
    {
        if (installed) return;
        installed = true;
        new Harmony("aasb.stacked-render.bake").Patch(AccessTools.Method(typeof(PawnCacheRenderer), nameof(PawnCacheRenderer.OnPostRender)),
            postfix: new HarmonyMethod(typeof(StackedBake), nameof(Post)));
    }

    static void Post() => extra?.Invoke();
}

public sealed class StackedStep
{
    public string name;
    public int band = -1;
    public IntVec3 centre;
    public float size = 11f;
    public Action pre, each, beforeShot, post;
    /// <summary>Ends the settle early once true (settle is then the most frames it waits).</summary>
    public Func<bool> until;
    /// <summary>The shot also waits for this after the settle. Fails the step if it takes too long.</summary>
    public Func<bool> ready;
    public Action<StackedPixels.Image> check;
    public int settle = 12;
    public bool shot = true, ui;
    public int sample;
    public Map map;
}

public sealed class StackedRender : Rwtf.Scenario
{
    public override string Id => "aasb.stacked-render";
    public override string Intent => "Stacked rendering: hidden changes, depth, instancing, weather, shadows, lifecycle and cost";
    public override string EvidenceLevel => "assigned-job";
    public override string ProgressionMode => "native-frames-v1";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };
    public override FixtureProvider Fixture => new StackedFixture();

    Context c;
    Map m;
    ABBandMap b;
    int s0, ups;
    IntVec3 step, at, bug;
    readonly List<StackedStep> steps = new List<StackedStep>();
    readonly List<(string label, bool pass, object data)> checks = new List<(string, bool, object)>();
    readonly List<string> missingShots = new List<string>();
    readonly List<Pawn> walkers = new List<Pawn>();
    const double ReadySeconds = 20;
    double stepStartedAt;
    int index, phase, frame, sampled;
    string writing;
    /// <summary>When the last screenshot was asked for: real time and frame.</summary>
    double shotAskedAt;
    int shotAskedFrame;
    long tickAbs;
    bool? previousKeep;

    IntVec3 Up(IntVec3 p, int k) => p + step * k;
    void Check(string label, bool pass, object data = null) { checks.Add((label, pass, data)); c.Event("stacked-check", new { label, pass, data }); }
    string Shot(string name) => Path.Combine(c.Output, name + ".png");
    void Add(StackedStep s) { steps.Add(s); }
    /// <summary>Sets the rendering kill switch without the error log and message a trip gives.</summary>
    internal static void Rendering(bool on) => AccessTools.Field(typeof(ABGuardSwitch), "on").SetValue(ABGuard.Rendering, on);
    static void Save() => LoadedModManager.GetMod<ABMod>().WriteSettings();
    /// <summary>Sections drawn from kept items this frame, counted only when kept items were submitted.</summary>
    static int KeptNow() => ABStackedWaylith.KeptUsed > 0 ? ABStackedWaylith.KeptSections : 0;
    void Hour(int hour)
    {
        Find.TickManager.gameStartAbsTick = 10 * GenDate.TicksPerDay + hour * GenDate.TicksPerHour - Find.TickManager.TicksGame;
        tickAbs = Find.TickManager.TicksAbs;
    }

    void LocalHour(int hour)
    {
        Hour(hour);
        Find.TickManager.gameStartAbsTick += hour * GenDate.TicksPerHour - GenLocalDate.DayTick(m);
        tickAbs = Find.TickManager.TicksAbs;
    }

    static Thing Spawn(Map m, string def, IntVec3 p, ThingDef stuff = null, Rot4? rot = null)
    {
        ThingDef d = DefDatabase<ThingDef>.GetNamedSilentFail(def);
        if (d == null) return null;
        foreach (IntVec3 q in GenAdj.OccupiedRect(p, rot ?? Rot4.North, d.size))
            foreach (Thing t in q.GetThingList(m).ToList())
                if (!(t is Pawn) && !t.Destroyed && t.def.destroyable) t.Destroy(DestroyMode.Vanish);
        Thing made = ThingMaker.MakeThing(d, d.MadeFromStuff ? (stuff ?? GenStuff.DefaultStuffFor(d)) : null);
        if (made.def.CanHaveFaction) made.SetFaction(Faction.OfPlayer);
        return GenSpawn.Spawn(made, p, m, rot ?? Rot4.North);
    }

    Pawn Colonist(IntVec3 p, bool still)
    {
        Pawn pawn = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer,
            canGeneratePawnRelations: false, forceGenerateNewPawn: true));
        GenSpawn.Spawn(pawn, p, m);
        if (still && pawn.drafter != null) pawn.drafter.Drafted = true;
        return pawn;
    }

    bool SiteOk(IntVec3 x)
    {
        TerrainGrid tg = m.terrainGrid;
        int top = 0, air = 0;
        foreach (IntVec3 p in CellRect.CenteredOn(x, 9))
        {
            if (p.GetEdifice(m) != null || m.fogGrid.IsFogged(p) || p.GetTerrain(m).IsWater) return false;
            TerrainDef t = tg.TerrainAt(Up(p, 1));
            if (t.defName.StartsWith("AB_MountainTop")) top++; // generic or per-rock
            if (t == ABDefOf.AB_OpenAir) air++;
        }
        return top >= 25 && air >= 150 && tg.TerrainAt(Up(x, 1)) == ABDefOf.AB_OpenAir;
    }

    void Bands()
    {
        m = c.Map; b = ABBands.CompOf(m); step = IntVec3.North * b.Slot;
        s0 = b.surfaceBand; ups = b.bandCount - 1 - s0;
    }

    void FindSites()
    {
        Bands();
        CellRect surf = b.RectOfBand(s0).ContractedBy(14);
        at = IntVec3.Invalid;
        foreach (IntVec3 x in surf.Cells) if ((x.x + x.z) % 3 == 0 && SiteOk(x)) { at = x; break; }
        if (!at.IsValid)
            at = surf.Cells.First(x => CellRect.CenteredOn(x, 9).Cells.All(p => p.GetEdifice(m) == null && !p.GetTerrain(m).IsWater));
        bug = b.RectOfBand(s0 + 1).ContractedBy(10).Cells.First(x => (x - Up(at, 1)).LengthHorizontalSquared > 30 * 30
            && Enumerable.Range(-1, ups + 1).All(i => CellRect.CenteredOn(x + step * i, 5).Cells.All(q => q.GetEdifice(m) == null)));
        c.Event("sites", new { at = at.ToString(), bug = bug.ToString(), slot = b.Slot, bands = b.bandCount, surface = s0, size = m.Size.ToString() });
    }

    /// <summary>The court: a room with a lamp, a campfire, items, trees, grass, a turbine, water, snow, fog,
    /// pawns; all floors above opened over it, a balcony on +1 and a deck on +2.</summary>
    void BuildCourt()
    {
        foreach (IntVec3 p in CellRect.CenteredOn(at, 12))
        {
            foreach (Thing t in p.GetThingList(m).ToList())
                if (t.def.category == ThingCategory.Plant && (p - at).LengthHorizontalSquared < 81) t.Destroy(DestroyMode.Vanish);
            for (int k = 2; k <= ups; k++)
            {
                IntVec3 q = Up(p, k);
                foreach (Thing t in q.GetThingList(m).ToList()) if (!t.Destroyed && t.def.destroyable) t.Destroy(DestroyMode.Vanish);
                if (m.terrainGrid.TerrainAt(q) != ABDefOf.AB_OpenAir) m.terrainGrid.SetTerrain(q, ABDefOf.AB_OpenAir);
            }
            for (int k = 0; k <= ups; k++) m.fogGrid.Unfog(Up(p, k));
        }
        foreach (IntVec3 p in new CellRect(at.x - 8, at.z - 2, 5, 5)) m.terrainGrid.SetTerrain(p, TerrainDefOf.WoodPlankFloor);
        foreach (IntVec3 p in new CellRect(at.x - 9, at.z - 3, 7, 7).EdgeCells)
            if (!(p.x == at.x - 3 && p.z == at.z)) Spawn(m, "Wall", p, ThingDefOf.Steel);
        Spawn(m, "TorchLamp", new IntVec3(at.x - 6, 0, at.z));
        Spawn(m, "Campfire", new IntVec3(at.x + 1, 0, at.z - 4));
        Thing steel = Spawn(m, "Steel", new IntVec3(at.x, 0, at.z + 2)); if (steel != null) steel.stackCount = 60;
        Spawn(m, "ChunkGranite", new IntVec3(at.x + 1, 0, at.z + 2));
        Spawn(m, "WoodLog", new IntVec3(at.x + 2, 0, at.z + 2));
        if (Spawn(m, "Plant_TreeOak", new IntVec3(at.x + 4, 0, at.z + 4)) is Plant pl) pl.Growth = 1f;
        if (Spawn(m, "Plant_TreePoplar", new IntVec3(at.x + 6, 0, at.z + 1)) is Plant pl2) pl2.Growth = 1f;
        for (int i = 0; i < 6; i++) if (Spawn(m, "Plant_Grass", new IntVec3(at.x + 3 + i % 3, 0, at.z - 1 - i / 3)) is Plant pg) pg.Growth = 1f;
        Spawn(m, "WindTurbine", new IntVec3(at.x + 6, 0, at.z - 6));
        foreach (IntVec3 p in new CellRect(at.x - 9, at.z - 9, 4, 5)) m.terrainGrid.SetTerrain(p, TerrainDefOf.WaterShallow);
        foreach (IntVec3 p in new CellRect(at.x - 3, at.z - 9, 4, 4)) m.snowGrid.SetDepth(p, 1f);
        m.fogGrid.Refog(new CellRect(at.x + 7, at.z + 6, 4, 4));
        if (ups >= 1)
            foreach (IntVec3 p in new CellRect(at.x - 1, at.z + 6, 4, 2)) m.terrainGrid.SetTerrain(Up(p, 1), TerrainDefOf.WoodPlankFloor);
        if (ups >= 2)
            foreach (IntVec3 p in new CellRect(at.x + 8, at.z - 2, 3, 3)) m.terrainGrid.SetTerrain(Up(p, 2), TerrainDefOf.WoodPlankFloor);
        for (int i = 0; i < 4; i++)
            walkers.Add(Colonist(i < 3 ? new IntVec3(at.x - 1 + i, 0, at.z - 1) : Up(new IntVec3(at.x, 0, at.z + 6), 1), false));
        c.Event("court-built", new { at = at.ToString(), pawns = m.mapPawns.AllPawnsSpawned.Count });
    }

    // Busy perf scene: the viewed floor (+3) mostly floored with four normal openings, the floors below
    // floored with openings under some of them, and each lower floor holding pawns, animals, items,
    // plants and animated buildings across the whole area (seen or not).
    void BuildBusy()
    {
        // Centred in the surface band, wider and taller than the s24 view (about 77 x 48 cells).
        CellRect sb = b.RectOfBand(s0);
        CellRect area = CellRect.CenteredOn(at, 92, 60).ClipInsideRect(sb.ContractedBy(3));
        var holes3 = new[] { new IntVec3(-26, 0, -12), new IntVec3(-8, 0, 10), new IntVec3(12, 0, -10), new IntVec3(28, 0, 12) };
        bool In(IntVec3 o, IntVec3[] hs, int r) => hs.Any(h => Math.Abs(o.x - h.x) <= r && Math.Abs(o.z - h.z) <= r);
        TerrainDef wood = TerrainDefOf.WoodPlankFloor, soil = TerrainDefOf.Soil;
        foreach (IntVec3 p in area)
        {
            IntVec3 o = p - at;
            for (int k = 0; k <= 3 && k <= ups; k++)
            {
                IntVec3 q = Up(p, k);
                m.roofGrid.SetRoof(q, null);
                foreach (Thing t in q.GetThingList(m).ToList()) if (!(t is Pawn) && !t.Destroyed && t.def.destroyable && (k > 0 || t.def.category == ThingCategory.Building)) t.Destroy(DestroyMode.Vanish);
                TerrainDef want = k == 3 ? (In(o, holes3, 3) ? ABDefOf.AB_OpenAir : wood)
                    : k == 2 ? (In(o, new[] { holes3[0], holes3[1], holes3[3] }, 4) ? ABDefOf.AB_OpenAir : wood)
                    : k == 1 ? (In(o, new[] { holes3[0], holes3[3] }, 4) ? ABDefOf.AB_OpenAir : wood)
                    : (q.GetTerrain(m).passability == Traversability.Standable && !q.GetTerrain(m).IsWater ? null : soil);
                if (want != null && m.terrainGrid.TerrainAt(q) != want) m.terrainGrid.SetTerrain(q, want);
                m.fogGrid.Unfog(q);
            }
        }
        var rnd = new System.Random(11);
        IntVec3 Free(int k)
        {
            for (int tries = 0; tries < 200; tries++)
            {
                IntVec3 q = Up(new IntVec3(area.minX + rnd.Next(area.Width), 0, area.minZ + rnd.Next(area.Height)), k);
                if (q.Standable(m) && q.GetFirstPawn(m) == null && q.GetThingList(m).All(t => t.def.category == ThingCategory.Plant && k == 0 || t.def.category == ThingCategory.Filth)) return q;
            }
            return IntVec3.Invalid;
        }
        string[] items = { "Steel", "WoodLog", "MealSimple", "MedicineIndustrial", "ComponentIndustrial", "Silver", "RawPotatoes", "Cloth" };
        string[] plants = { "Plant_Grass", "Plant_Bush", "Plant_TreeOak", "Plant_Dandelion", "Plant_Potato" };
        string[] animals = { "Muffalo", "Cow", "Chicken", "Cat", "Husky" };
        var counts = new Dictionary<string, int>();
        void Count(string k) { counts.TryGetValue(k, out int n); counts[k] = n + 1; }
        for (int k = 0; k <= 2 && k < ups; k++)
        {
            for (int i = 0; i < 24; i++) { IntVec3 q = Free(k); if (!q.IsValid) continue; Thing t = Spawn(m, items[i % items.Length], q); if (t != null) { t.stackCount = Math.Min(t.def.stackLimit, 10 + i); Count("item"); } }
            for (int i = 0; i < 16; i++)
            {
                IntVec3 q = Free(k); if (!q.IsValid) continue;
                if (k > 0) m.terrainGrid.SetTerrain(q, soil);
                if (Spawn(m, plants[i % plants.Length], q) is Plant pl) { pl.Growth = 0.5f + (i % 5) * 0.1f; Count("plant"); }
            }
            foreach (string bd in new[] { "Campfire", "TorchLamp", "TorchLamp", "WindTurbine", "Door", "Door", "Turret_MiniTurret", "StandingLamp" })
            {
                IntVec3 q = Free(k); if (!q.IsValid) continue;
                if (bd == "WindTurbine") { CellRect wr = GenAdj.OccupiedRect(q, Rot4.North, new IntVec2(5, 2)); if (!wr.InBounds(m) || !wr.Cells.All(x => x.Standable(m))) continue; }
                if (Spawn(m, bd, q) != null) Count("building");
            }
            for (int i = 0; i < 6; i++) { IntVec3 q = Free(k); if (q.IsValid) { walkers.Add(Colonist(q, false)); Count("colonist"); } }
            for (int i = 0; i < 6; i++)
            {
                IntVec3 q = Free(k); if (!q.IsValid) continue;
                Pawn a = PawnGenerator.GeneratePawn(PawnKindDef.Named(animals[i % animals.Length]), i % 2 == 0 ? Faction.OfPlayer : null);
                GenSpawn.Spawn(a, q, m); walkers.Add(a); Count("animal");
            }
        }
        c.Event("busy-built", new { at = at.ToString(), area = area.ToString(), counts, pawns = m.mapPawns.AllPawnsSpawned.Count, drawThings = m.dynamicDrawManager.DrawThings.Count });
    }

    // The room for the large-sprite checks (#171): on +3 a floor with one 7x7 opening whose west
    // edge is 4 cells past a section boundary; on +2 a floor under it, with sprites drawn well away
    // from their own cells reaching into what the opening shows.
    CellRect bigHole;
    readonly List<(string name, Thing thing)> bigThings = new List<(string, Thing)>();

    static CellRect BigHole(IntVec3 centre)
    {
        int hx0 = centre.x - 3;
        hx0 += ((4 - hx0) % Section.Size + Section.Size) % Section.Size;
        return new CellRect(hx0, centre.z - 3, 7, 7);
    }

    void BuildBig()
    {
        int hx0 = bigHole.minX;
        // Wider than the 12-size view, so no other opening is in sight.
        CellRect room = new CellRect(bigHole.minX - 25, bigHole.minZ - 14, bigHole.Width + 50, bigHole.Height + 28);
        foreach (IntVec3 p in room.ClipInsideRect(b.RectOfBand(s0).ContractedBy(2)))
            for (int k = 2; k <= 3 && k <= ups; k++)
            {
                IntVec3 q = Up(p, k);
                m.roofGrid.SetRoof(q, null);
                // Pawns too: the busy scene's crowd would stand over what the steps compare.
                foreach (Thing t in q.GetThingList(m).ToList()) if (!t.Destroyed && t.def.destroyable) t.Destroy(DestroyMode.Vanish);
                TerrainDef want = k == 3 && bigHole.Contains(p) ? ABDefOf.AB_OpenAir : TerrainDefOf.WoodPlankFloor;
                if (m.terrainGrid.TerrainAt(q) != want) m.terrainGrid.SetTerrain(q, want);
                m.fogGrid.Unfog(q);
            }
        int boundary = hx0 - 4, mid = bigHole.CenterCell.z;
        void Put(string name, Thing t) { if (t != null) bigThings.Add((name, t)); }
        // Printed, drawn 5 cells east of its cell: its section (west of the boundary) is 4 cells from
        // the nearest reached cell, the sprite reaches 2.5 cells into the opening.
        Put("printed", Spawn(m, "StackedBigPrinted", Up(new IntVec3(boundary - 1, 0, mid), 2)));
        // Drawn each frame, 6 cells north of its cell, which is 6 cells south of the opening: the
        // middle of the sprite (the mace's shaft) is drawn in the opening's first row.
        Put("dynamic", Spawn(m, "StackedBigDynamic", Up(new IntVec3(hx0 + 1, 0, bigHole.minZ - 6), 2)));
        // Vanilla things at the opening's edge, standing outside it and drawn into it.
        IntVec3 tree = Up(new IntVec3(hx0 + 5, 0, bigHole.minZ - 1), 2);
        m.terrainGrid.SetTerrain(tree, TerrainDefOf.Soil);
        if (Spawn(m, "Plant_TreePoplar", tree) is Plant poplar) { poplar.Growth = 1f; Put("poplar", poplar); }
        Pawn thrumbo = PawnGenerator.GeneratePawn(PawnKindDef.Named("Thrumbo"), null);
        GenSpawn.Spawn(thrumbo, Up(new IntVec3(bigHole.maxX + 1, 0, mid), 2), m);
        Put("thrumbo", thrumbo);
        Put("turret", Spawn(m, "Turret_Autocannon", Up(new IntVec3(hx0 + 2, 0, bigHole.maxZ + 1), 2)));
        // Printed two sections east of the opening's (hx0 + 30 starts one), drawn 24 cells west into
        // the opening: that section is past the lower pass's area, so it is drawn whole only for the sprite.
        Put("far", Spawn(m, "StackedBigFar", Up(new IntVec3(hx0 + 30, 0, mid), 2)));
        c.Event("big-built", new { hole = bigHole.ToString(), boundary, things = bigThings.Select(e => e.name + "@" + e.thing.Position).ToArray() });
    }

    CellRect Shift(CellRect r, int k) => new CellRect(r.minX, r.minZ + k * b.Slot, r.Width, r.Height);

    /// <summary>The scene the perf and cull sets draw: scene=busy (BuildBusy) or the court, with
    /// busy=N walking pawns spread over the floors.</summary>
    void BuildPerfScene()
    {
        if (c.Parameter("scene", "") == "busy") BuildBusy();
        else if (walkers.Count == 0) BuildCourt();
        int busy = int.Parse(c.Parameter("busy", "170"));
        var rnd = new System.Random(7);
        for (int i = 0; i < busy; i++)
        {
            int floor = i % 4 < 2 ? 0 : 1 + (i / 4) % ups;
            CellRect r = CellRect.CenteredOn(Up(at, floor), 40).ClipInsideRect(b.RectOfBand(s0 + floor).ContractedBy(4));
            for (int tries = 0; tries < 50; tries++)
            {
                IntVec3 q = new IntVec3(r.minX + rnd.Next(r.Width), 0, r.minZ + rnd.Next(r.Height));
                if (!q.Standable(m) || m.fogGrid.IsFogged(q)) continue;
                Pawn p = i % 5 == 0 ? PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer, canGeneratePawnRelations: false, forceGenerateNewPawn: true))
                    : PawnGenerator.GeneratePawn(PawnKindDef.Named("Muffalo"), null);
                GenSpawn.Spawn(p, q, m);
                break;
            }
        }
    }

    /// <summary>Which cells of the view show the floor below, for comparing only those pixels: the
    /// view rect and the camera, and one row of 0/1 per cell row, bottom first.</summary>
    void OpenCells(string id)
    {
        CellRect vr = Find.CameraDriver.CurrentViewRect.ClipInsideMap(m);
        Camera cam = Find.Camera;
        var rows = new List<string>();
        var sb = new System.Text.StringBuilder();
        for (int z = vr.minZ; z <= vr.maxZ; z++)
        {
            sb.Clear();
            for (int x = vr.minX; x <= vr.maxX; x++) sb.Append(ABBands.SeesThrough(m.terrainGrid.TerrainAt(new IntVec3(x, 0, z))) ? '1' : '0');
            rows.Add(sb.ToString());
        }
        Vector3 p = cam.transform.position;
        c.Event("cull-open", new { id, minX = vr.minX, minZ = vr.minZ, camX = p.x, camZ = p.z, halfH = cam.orthographicSize, w = Screen.width, h = Screen.height, rows });
    }

    void AddCamera()
    {
        int z = b.RectOfBand(s0 + 2).CenterCell.z;
        CellRect target = new CellRect(55, z - 3, 7, 7);
        Add(new StackedStep
        {
            name = "camera-build", band = s0 + 2, centre = target.CenterCell, size = 12f, settle = 60, shot = false,
            pre = () =>
            {
                StackedTiming.Install(c);
                StackedTiming.speed = TimeSpeed.Paused;
                StackedDraws.Install();
                foreach (IntVec3 q in new CellRect(29, z - 17, 69, 35))
                for (int k = 0; k <= 1; k++)
                {
                    IntVec3 p = Up(q, k);
                    m.roofGrid.SetRoof(p, null);
                    foreach (Thing t in p.GetThingList(m).ToList())
                        if (!(t is Pawn) && !t.Destroyed && t.def.destroyable) t.Destroy(DestroyMode.Vanish);
                    TerrainDef floor = k == 1 && target.Contains(q) ? ABDefOf.AB_OpenAir : TerrainDefOf.WoodPlankFloor;
                    if (p.GetTerrain(m) != floor) m.terrainGrid.SetTerrain(p, floor);
                    m.fogGrid.Unfog(p);
                    m.snowGrid.SetDepth(p, 0);
                }
                m.mapDrawer.RegenerateEverythingNow();
            },
        });

        void Pair(string name, string def, int x, int cameraX, bool visible, float scale = 1f, bool east = false)
        {
            IntVec3 root = new IntVec3(x, 0, z);
            // Spawn afresh for each view. The direct draw would otherwise update a linked
            // mote's midpoint before the lower renderer gets to decide whether to draw it.
            foreach (int k in new[] { 0, 1 })
            {
                string id = "camera-" + name + (k == 0 ? "-direct" : "-lower");
                Thing subject = null;
                StackedPixels.Image before = null;
                int passes = 0, admitted = 0;
                StackedStep ShotAt(string part) => new StackedStep
                {
                    name = id + "-" + part, band = s0 + 2 + k, centre = Up(new IntVec3(cameraX, 0, z), k), size = 12f,
                };
                int Changed(StackedPixels.Image img)
                {
                    int diff = StackedPixels.Diff(before, img, StackedPixels.Cells(Shift(target, k), 0f), 8, out int total, out _);
                    return total > 0 ? diff : -1;
                }
                var empty = ShotAt("before");
                empty.check = img => before = img;
                Add(empty);
                var on = ShotAt("on");
                on.pre = () =>
                {
                    ThingDef d = ThingDef.Named(def);
                    if (def == "Mote_Clean")
                        subject = MoteMaker.MakeInteractionOverlay(d, new TargetInfo(root, m), new TargetInfo(new IntVec3(67, 0, z), m));
                    else
                    {
                        subject = ThingMaker.MakeThing(d);
                        if (subject is Mote mote) { mote.exactPosition = root.ToVector3Shifted(); mote.Scale = scale; }
                        GenSpawn.Spawn(subject, root, m, east ? Rot4.East : Rot4.North);
                    }
                    if (subject is Mote effect)
                    {
                        effect.ForceSpawnTick(Find.TickManager.TicksGame - (effect is MoteDualAttached ? 15 : 7));
                        effect.Maintain();
                    }
                    StackedDraws.inDynamic = () =>
                    {
                        if (ABStacked.InPassNow != (k == 1)) return;
                        passes++;
                        if (m.dynamicDrawManager.DrawThings.Contains(subject)) admitted++;
                    };
                };
                on.check = img =>
                {
                    int changed = Changed(img);
                    CellRect padded = Shift(Find.CameraDriver.CurrentViewRect, -k).ExpandedBy(1);
                    bool inCamera = subject.def.drawOffscreen || padded.Overlaps(subject.OccupiedDrawRect());
                    Check(id + " setup", subject.Spawned && subject.Position == root && !root.Fogged(m) && inCamera == (visible || name == "tiny")
                        && Mathf.Abs(Find.Camera.transform.position.x - cameraX - 0.5f) < 0.01f
                        && (k == 0 || (ABStacked.On && ABStacked.LastFloors == 1 && (SW.KeptUsed > 0) == SW.Keep)),
                        new { SW.KeptUsed, ABStacked.LastFloors });
                    // The direct list holds every drawable. The lower list should already
                    // have rejected camera misses and the unit flash outside the opening.
                    Check(id + " admission", passes > 0 && admitted == (k == 0 || visible ? passes : 0),
                        new { passes, admitted, inCamera, padded = padded.ToString() });
                    Check(id + " pixels", visible ? changed >= 20 : changed == 0, new { changed, visible });
                };
                Add(on);
                var after = ShotAt("after");
                after.pre = () => { StackedDraws.inDynamic = null; subject.DeSpawn(); };
                after.check = img => Check(id + " restored", Changed(img) == 0);
                Add(after);
            }
        }

        // At x=72.5 the padded view starts at 51. One cell east it starts at 52.
        Pair("flash", "FlashShieldBreak", 51, 58, true, 14);
        Pair("padding", "FlashShieldBreak", 51, 72, true, 14);
        Pair("edge", "FlashShieldBreak", 51, 73, false, 14);
        Pair("tiny", "FlashShieldBreak", 51, 58, false);
        Pair("long", "StackedCameraLong", 47, 58, true);
        Pair("long-edge", "StackedCameraLong", 47, 73, false);
        Pair("always", "StackedCameraAlways", 47, 73, true);
        Pair("wide", "StackedCameraWide", 50, 73, true);
        Pair("rotated", "StackedCameraWide", 50, 73, false, east: true);
        Pair("mote-offset", "StackedCameraMote", 50, 58, true);
        Pair("mote-offset-edge", "StackedCameraMote", 50, 73, false);
        Pair("link", "Mote_Clean", 49, 58, true);
        Pair("link-edge", "Mote_Clean", 49, 73, false);
    }

    // cull: what the lower floors show with culling (#171). Paused from the start, so two runs of
    // the same build give the same pictures:
    // - cull-upK-hH: the scene from +K at hour H (compared between builds by the caller);
    // - cull-big-hH: the large-sprite room from +3; then each sprite is removed in turn and the
    //   opening must change (the sprite was drawn there);
    // - cull-chg-*: a pawn moving into the opening, an item dropped, a door opening; each must change
    //   what the opening shows;
    // - cull-stale-*: changes on +2 where no opening shows it, made while viewing +3, then +2 viewed.
    void AddCull()
    {
        if (c.Parameter("scene", "") == "busy")
        {
            CellRect sb = b.RectOfBand(s0);
            at = new IntVec3(sb.CenterCell.x, 0, sb.CenterCell.z);
        }
        // 40 cells south or north of the site, whichever is on the floor. The scene reaches 31 cells
        // east of the hole's west side (see BuildBig), so near the map's east edge it moves west.
        IntVec3 bigCentre = at + new IntVec3(0, 0, at.z - 40 >= b.RectOfBand(s0).minZ + 16 ? -40 : 40);
        while (BigHole(bigCentre).minX + 31 >= m.Size.x) bigCentre.x -= Section.Size;
        bigHole = BigHole(bigCentre);
        Add(new StackedStep { name = "cull-build", band = s0, centre = at, size = 13f, settle = 3, shot = false, pre = () =>
        {
            StackedTiming.Install(c);
            StackedTiming.speed = TimeSpeed.Paused;
            // The same pawns and plant sway in every run, whatever ran before.
            Rand.PushState(171);
            try { BuildPerfScene(); BuildBig(); }
            finally { Rand.PopState(); }
            foreach (Material mat in (List<Material>)AccessTools.Field(typeof(WindManager), "plantMaterials").GetValue(null))
                mat.SetFloat(ShaderPropertyIDs.SwayHead, 0f);
            // spike=1: the #171 spike build's switches (its fixed margins), for the fail-before.
            if (c.Parameter("spike", "0") == "1")
                foreach (string f in new[] { "BandLists", "CullHidden" }) AccessTools.Field(typeof(ABStacked), f)?.SetValue(null, true);
        } });
        foreach (int hour in new[] { 12, 17 })
            for (int vk = 3; vk >= 1; vk--)
            {
                int k = vk, h = hour;
                if (k > ups) continue;
                string id = "cull-up" + k + "-h" + h;
                Add(new StackedStep { name = id, band = s0 + k, centre = Up(at, k), size = 24f, settle = 60, pre = () => Hour(h), check = img => OpenCells(id) });
            }
        StackedPixels.Image last = null;
        RectInt Opening() => StackedPixels.Cells(Shift(bigHole.ExpandedBy(1), 3), 0f);
        IntVec3 HoleView() => Up(bigHole.CenterCell, 3);
        // A zone added in the far sprite's section while +3 is viewed: the lower pass draws that section
        // whole, so it must rebuild it with the real UI gates first, or +2 never shows the zone.
        IntVec3 edgeZone = Up(new IntVec3(bigHole.minX + 30, 0, bigHole.CenterCell.z - 3), 2);
        CellRect edgeRect = new CellRect(edgeZone.x, edgeZone.z, 2, 2);
        Add(new StackedStep
        {
            name = "cull-edge-before", band = s0 + 2, centre = edgeZone + new IntVec3(1, 0, 1), size = 12f, settle = 40, ui = true,
            check = img => last = img,
        });
        // The view is on +3 before the change, so vanilla doesn't rebuild that section for the view.
        Add(new StackedStep { name = "cull-edge-warm", band = s0 + 3, centre = HoleView(), size = 12f, settle = 20, ui = true, shot = false });
        Add(new StackedStep
        {
            name = "cull-edge-change", band = s0 + 3, centre = HoleView(), size = 12f, settle = 40, ui = true,
            pre = () =>
            {
                var pile = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, m.zoneManager);
                m.zoneManager.RegisterZone(pile);
                foreach (IntVec3 p in edgeRect) pile.AddCell(p);
            },
        });
        Add(new StackedStep
        {
            name = "cull-edge-after", band = s0 + 2, centre = edgeZone + new IntVec3(1, 0, 1), size = 12f, settle = 40, ui = true,
            check = img =>
            {
                int changed = StackedPixels.Diff(last, img, StackedPixels.Cells(edgeRect, 0f), 8, out int total, out _);
                c.Event("cull-edge", new { section = m.mapDrawer.SectionAt(edgeZone).CellRect.ToString(), changed, total });
                Check("cull-edge: a zone added on +2 in a section drawn whole for a far sprite shows when +2 is viewed", changed >= total / 4, new { changed, total });
            },
        });
        foreach (int hour in new[] { 17, 12 })
        {
            int h = hour;
            Add(new StackedStep { name = "cull-big-h" + h, band = s0 + 3, centre = HoleView(), size = 12f, settle = 60, pre = () => Hour(h), check = img => last = img });
        }
        foreach (string what in new[] { "printed", "dynamic", "poplar", "thrumbo", "turret", "far" })
        {
            string w = what;
            Add(new StackedStep
            {
                name = "cull-big-no-" + w, band = s0 + 3, centre = HoleView(), size = 12f, settle = 40,
                pre = () => { foreach (var e in bigThings) if (e.name == w && e.thing.Spawned) e.thing.DeSpawn(); },
                check = img =>
                {
                    int changed = StackedPixels.Diff(last, img, Opening(), 8, out int total, out _);
                    last = img;
                    c.Event("cull-big", new { what = w, changed, total });
                    Check("cull-big: the " + w + " sprite reaching into the opening is drawn (removing it changes the opening)", changed >= 20, new { changed, total });
                },
            });
        }
        // Changes under the opening.
        Pawn mover = null;
        Building_Door door = null;
        Add(new StackedStep
        {
            name = "cull-chg-before", band = s0 + 3, centre = HoleView(), size = 12f, settle = 40,
            pre = () =>
            {
                Rand.PushState(172);
                mover = Colonist(Up(new IntVec3(bigHole.minX - 6, 0, bigHole.minZ - 8), 2), true);
                Rand.PopState();
                door = Spawn(m, "Door", Up(new IntVec3(bigHole.minX + 1, 0, bigHole.CenterCell.z), 2), ThingDefOf.WoodLog) as Building_Door;
            },
            check = img => last = img,
        });
        // Only the changed thing's own cell counts, so one change can't pass for another.
        void Change(string what, IntVec3 cell, Action<IntVec3> apply, int ticks = 0)
        {
            int t0 = 0;
            Add(new StackedStep
            {
                name = "cull-chg-" + what, band = s0 + 3, centre = HoleView(), size = 12f, settle = 60,
                pre = () => { apply(Up(cell, 2)); t0 = Find.TickManager.TicksGame; if (ticks > 0) StackedTiming.speed = TimeSpeed.Normal; },
                each = () => { if (ticks > 0 && Find.TickManager.TicksGame >= t0 + ticks) StackedTiming.speed = TimeSpeed.Paused; },
                ready = () => Find.TickManager.TicksGame >= t0 + ticks,
                check = img =>
                {
                    int changed = StackedPixels.Diff(last, img, StackedPixels.Cells(CellRect.SingleCell(Up(cell, 3)), 0f), 8, out int total, out _);
                    last = img;
                    c.Event("cull-chg", new { what, changed, total, ticks = Find.TickManager.TicksGame - t0 });
                    Check("cull-chg: " + what + " under the opening shows", changed >= 20, new { changed, total });
                },
                post = () => StackedTiming.speed = TimeSpeed.Paused,
            });
        }
        Change("pawn", bigHole.CenterCell + new IntVec3(1, 0, 1), at => { mover.Position = at; mover.Notify_Teleported(); }, ticks: 30);
        Change("item", bigHole.CenterCell + new IntVec3(-1, 0, -1), at => { Thing t = Spawn(m, "Steel", at); if (t != null) t.stackCount = 50; });
        Change("door", new IntVec3(bigHole.minX + 1, 0, bigHole.CenterCell.z), at => { AccessTools.Field(typeof(Building_Door), "holdOpenInt").SetValue(door, true); door.StartManualOpenBy(null); }, ticks: 30);
        // A culled part of +2 changes while +3 is viewed; viewing +2 must show it.
        IntVec3 far = Up(new IntVec3(bigHole.minX - 7, 0, bigHole.minZ - 7), 2);
        CellRect farRect = new CellRect(far.x, far.z, 4, 4);
        Add(new StackedStep
        {
            name = "cull-stale-before", band = s0 + 2, centre = far + new IntVec3(2, 0, 2), size = 12f, settle = 40, ui = true,
            check = img => last = img,
        });
        Add(new StackedStep
        {
            name = "cull-stale-change", band = s0 + 3, centre = HoleView(), size = 12f, settle = 40, shot = false,
            pre = () =>
            {
                Thing t = Spawn(m, "Steel", far); if (t != null) t.stackCount = 50;
                Spawn(m, "Wall", far + new IntVec3(2, 0, 0), ThingDefOf.Steel);
                var pile = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, m.zoneManager);
                m.zoneManager.RegisterZone(pile);
                pile.AddCell(far + new IntVec3(0, 0, 2));
                pile.AddCell(far + new IntVec3(1, 0, 2));
            },
        });
        Add(new StackedStep
        {
            name = "cull-stale-after", band = s0 + 2, centre = far + new IntVec3(2, 0, 2), size = 12f, settle = 40, ui = true,
            check = img =>
            {
                int changed = StackedPixels.Diff(last, img, StackedPixels.Cells(farRect, 0f), 8, out int total, out _);
                c.Event("cull-stale", new { changed, total });
                Check("cull-stale: changes made on +2 while it was culled show when +2 is viewed", changed >= total / 4, new { changed, total });
            },
            post = () => StackedTiming.speed = TimeSpeed.Normal,
        });
        // A thing despawned inside a lower floor's DrawDynamicThings call gets no draw call after it.
        Harmony cullHarmony = null;
        Add(new StackedStep
        {
            name = "cull-despawn", band = s0 + 3, centre = HoleView(), size = 12f, settle = 20, shot = false,
            pre = () =>
            {
                cullVictim = Spawn(m, "StackedBigDynamic", Up(new IntVec3(bigHole.minX + 1, 0, bigHole.minZ - 6), 2));
                cullContext = c;
                cullHarmony = new Harmony("aasb.test.cull");
                cullHarmony.Patch(AccessTools.Method(typeof(DynamicDrawManager), nameof(DynamicDrawManager.DrawDynamicThings)), prefix: new HarmonyMethod(typeof(StackedRender), nameof(DespawnInPass)));
                cullHarmony.Patch(AccessTools.Method(typeof(Thing), nameof(Thing.DynamicDrawPhase)), prefix: new HarmonyMethod(typeof(StackedRender), nameof(DrawAfterDespawn)));
            },
            post = () =>
            {
                cullHarmony.UnpatchAll("aasb.test.cull");
                Check("cull-despawn: a thing despawned during a lower pass is not drawn after it", cullDespawned && cullDrawnDead == 0,
                    new { despawned = cullDespawned, drawnAfter = cullDrawnDead, inMapList = m.dynamicDrawManager.DrawThings.Contains(cullVictim) });
            },
        });
        // A wall built and removed in a section drawn for its shadows only, while +3 is viewed: its
        // shadow falls into the opening at 16 h, and goes again.
        var shadowWalls = new List<Thing>();
        StackedPixels.Image shadowBefore = null, shadowBuilt = null;
        Add(new StackedStep
        {
            name = "cull-shadow-before", band = s0 + 3, centre = HoleView(), size = 12f, settle = 60,
            pre = () => Hour(16),
            check = img => shadowBefore = img,
        });
        Add(new StackedStep
        {
            name = "cull-shadow-built", band = s0 + 3, centre = HoleView(), size = 12f, settle = 60,
            pre = () => { for (int dz = -2; dz <= 2; dz++) shadowWalls.Add(Spawn(m, "Wall", Up(new IntVec3(bigHole.minX - 5, 0, bigHole.CenterCell.z + dz), 2), ThingDefOf.Steel)); },
            check = img =>
            {
                shadowBuilt = img;
                int changed = StackedPixels.Diff(shadowBefore, img, Opening(), 8, out int total, out _);
                c.Event("cull-shadow", new { what = "built", section = m.mapDrawer.SectionAt(shadowWalls[0].Position).CellRect.ToString(), changed, total });
                Check("cull-shadow: walls built in a shadows-only section cast their shadow into the opening", changed >= 20, new { changed, total });
            },
        });
        Add(new StackedStep
        {
            name = "cull-shadow-removed", band = s0 + 3, centre = HoleView(), size = 12f, settle = 60,
            pre = () => { foreach (Thing w in shadowWalls) w.Destroy(DestroyMode.Vanish); },
            check = img =>
            {
                int changed = StackedPixels.Diff(shadowBuilt, img, Opening(), 8, out int total, out _);
                int left = StackedPixels.Diff(shadowBefore, img, Opening(), 8, out _, out _);
                c.Event("cull-shadow", new { what = "removed", changed, left, total });
                Check("cull-shadow: removing them takes the shadow away", changed >= 20, new { changed, left, total });
            },
        });
        // Despawns while vanilla walks a lower floor's list: in a thing's Draw (itself) and in its
        // EnsureInitialized (a neighbour after it). The surviving neighbours draw that frame and the
        // next, nothing logs an error and stacked rendering stays on.
        var mids = new List<Thing>();
        Add(new StackedStep
        {
            name = "cull-mid-warm", band = s0 + 3, centre = HoleView(), size = 12f, settle = 20, shot = false,
            pre = () =>
            {
                cullContext = c;
                for (int i = 0; i < 4; i++) mids.Add(Spawn(m, "StackedBigDynamic", Up(new IntVec3(bigHole.minX + 1 + i, 0, bigHole.minZ - 5), 2)));
                cullHarmony = new Harmony("aasb.test.cull");
                cullHarmony.Patch(AccessTools.Method(typeof(Thing), nameof(Thing.DynamicDrawPhase)), prefix: new HarmonyMethod(typeof(StackedRender), nameof(MidDrawPre)), postfix: new HarmonyMethod(typeof(StackedRender), nameof(MidDrawPost)));
                cullHarmony.Patch(AccessTools.Method(typeof(Log), nameof(Log.Error), new[] { typeof(string) }), prefix: new HarmonyMethod(typeof(StackedRender), nameof(MidError)));
            },
        });
        void Mid(string name, int trigger, int victim, DrawPhase phase)
        {
            Add(new StackedStep
            {
                name = "cull-mid-" + name, band = s0 + 3, centre = HoleView(), size = 12f, settle = 20, shot = false,
                pre = () =>
                {
                    midErrors = 0; midDraws.Clear(); midFired = -1;
                    midTrigger = mids[trigger]; midVictim = mids[victim]; midPhase = phase; midArmed = true;
                },
                post = () =>
                {
                    var survivors = mids.Where(t => t.Spawned).ToList();
                    bool Drew(int frame) => midDraws.TryGetValue(frame, out var l) && survivors.All(l.Contains);
                    bool ok = midFired >= 0 && Drew(midFired) && Drew(midFired + 1) && midErrors == 0 && ABStacked.On;
                    Check("cull-mid: a despawn in " + phase + " during a lower pass leaves its neighbours drawn, logs nothing and keeps rendering on", ok,
                        new { fired = midFired >= 0, sameFrame = Drew(midFired), nextFrame = Drew(midFired + 1), errors = midErrors, on = ABStacked.On, survivors = survivors.Count });
                },
            });
        }
        Mid("self-draw", 0, 0, DrawPhase.Draw);
        Mid("neighbour-init", 1, 2, DrawPhase.EnsureInitialized);
        Add(new StackedStep
        {
            name = "cull-mid-end", band = s0 + 3, centre = HoleView(), size = 12f, settle = 5, shot = false,
            post = () => { cullHarmony.UnpatchAll("aasb.test.cull"); foreach (Thing t in mids) if (t.Spawned) t.DeSpawn(); },
        });
        // Another map: the culling caches hold nothing of the colony.
        Add(new StackedStep
        {
            name = "cull-away", band = -1, settle = 30, shot = false,
            pre = () =>
            {
                if (StackedFixture.Other == null) return;
                c.ReleaseForNativeTransition();
                Current.Game.CurrentMap = StackedFixture.Other;
            },
            post = () =>
            {
                // By name: the build before culling has no such type.
                Type cull = AccessTools.TypeByName("AsAboveSoBelow.ABStackedCull");
                if (StackedFixture.Other != null && cull != null)
                {
                    var lists = (List<Thing>[])AccessTools.Field(cull, "floorThings").GetValue(null);
                    object extentMap = AccessTools.Field(cull, "extentMap").GetValue(null);
                    int held = lists.Where(l => l != null).Sum(l => l.Count);
                    Check("cull-away: nothing of the colony is held on another map", extentMap == null && held == 0, new { extentMapHeld = extentMap != null, held });
                }
                Current.Game.CurrentMap = m;
                c.AcquireNativeMap();
                c.ConfigureEnvironment(new EnvironmentPolicy { Weather = "Clear", Storyteller = false, RandomDiseases = false, RandomMentalStates = false, SuppressWildlife = true });
            },
        });
        // Mods with a DrawDynamicThings postfix, when loaded (reported; compared between builds):
        // Camera+ draws its pawn markers from the list each call reads, Photo Mode its scene dressing.
        if (ModsConfig.IsActive("brrainz.cameraplus"))
            foreach (float size in new[] { 12f, 30f, 60f })
                Add(new StackedStep { name = "cull-mod-camplus-" + size, band = s0 + 3, centre = HoleView(), size = size, settle = 60, ui = true });
        if (ModsConfig.IsActive("sk.photomode"))
        {
            object Manager() => AccessTools.Property(AccessTools.TypeByName("Photo_Mode.PhotoModeManager"), "Current").GetValue(null);
            Add(new StackedStep
            {
                name = "cull-mod-photo", band = s0 + 3, centre = HoleView(), size = 12f, settle = 60,
                pre = () => AccessTools.Method(Manager().GetType(), "Enter").Invoke(Manager(), null),
                check = img => c.Event("cull-mod-photo", new { active = (bool)AccessTools.Property(AccessTools.TypeByName("Photo_Mode.PhotoModeManager"), "IsRenderingThisCurrentMap").GetValue(null) }),
                post = () => AccessTools.Method(Manager().GetType(), "Exit").Invoke(Manager(), new object[] { "test" }),
            });
        }
    }

    static Thing midTrigger, midVictim;
    static DrawPhase midPhase;
    static bool midArmed;
    static int midFired = -1, midErrors;
    static readonly Dictionary<int, List<Thing>> midDraws = new Dictionary<int, List<Thing>>();

    static void MidDrawPre(Thing __instance, DrawPhase phase)
    {
        if (phase != DrawPhase.Draw || !ABStacked.InPassNow || !__instance.Spawned) return;
        if (!midDraws.TryGetValue(Time.frameCount, out var l)) midDraws[Time.frameCount] = l = new List<Thing>();
        l.Add(__instance);
    }

    static void MidDrawPost(Thing __instance, DrawPhase phase)
    {
        if (!midArmed || phase != midPhase || __instance != midTrigger || !ABStacked.InPassNow) return;
        midArmed = false;
        midFired = Time.frameCount;
        midVictim.DeSpawn();
    }

    static void MidError() => midErrors++;

    static Thing cullVictim;
    static Context cullContext;
    static bool cullDespawned;
    static int cullDrawnDead;

    static void DespawnInPass(DynamicDrawManager __instance)
    {
        if (!cullDespawned && ABStacked.InPassNow && cullVictim != null && __instance.DrawThings.Contains(cullVictim))
        {
            cullDespawned = true;
            cullVictim.DeSpawn();
        }
    }

    static void DrawAfterDespawn(Thing __instance, DrawPhase phase)
    {
        if (cullDespawned && __instance == cullVictim && phase == DrawPhase.Draw) cullDrawnDead++;
    }

    void Walk()
    {
        foreach (Pawn p in walkers)
        {
            if (!p.Spawned || p.Downed) continue;
            IntVec3 dest = p.Position + new IntVec3(Find.TickManager.TicksGame / 300 % 2 == 0 ? 4 : -4, 0, 0);
            if (dest.InBounds(m) && dest.Standable(m) && p.CurJobDef != JobDefOf.Goto)
                p.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Goto, dest), JobTag.Misc);
        }
    }

    /// <summary>A 9x9 column of terrain across the floors from the surface (level 0) up, cleared of things,
    /// snow, pollution and roofs.</summary>
    void Lay(Func<IntVec3, int, TerrainDef> terrain)
    {
        // Roofs go first: destroying a wall under a roof marks that roof to collapse, and the collapse would
        // take the roof the next layout sets on the same cell.
        foreach (IntVec3 p in CellRect.CenteredOn(bug, 4))
            for (int k = -1; k < ups; k++)
                m.roofGrid.SetRoof(Up(p, k), null);
        foreach (IntVec3 p in CellRect.CenteredOn(bug, 4))
            for (int k = -1; k < ups; k++)
            {
                IntVec3 q = Up(p, k);
                foreach (Thing t in q.GetThingList(m).ToList()) if (!t.Destroyed && (t.def.destroyable || t is Pawn)) t.Destroy(DestroyMode.Vanish);
                if (m.snowGrid.GetDepth(q) > 0f) m.snowGrid.SetDepth(q, 0);
                if (ModsConfig.BiotechActive && q.IsPolluted(m)) m.pollutionGrid.SetPolluted(q, false, silent: true);
            }
        foreach (IntVec3 p in CellRect.CenteredOn(bug, 4))
            for (int k = -1; k < ups; k++)
            {
                IntVec3 q = Up(p, k);
                TerrainDef want = terrain(p - bug, k + 1) ?? ABDefOf.AB_OpenAir;
                if (m.terrainGrid.TerrainAt(q) != want) m.terrainGrid.SetTerrain(q, want);
                m.terrainGrid.SetTerrainColor(q, null);
                m.fogGrid.Unfog(q);
            }
    }

    static Section[,] SectionsOf(Map m) => (Section[,])AccessTools.Field(typeof(MapDrawer), "sections").GetValue(m.mapDrawer);

    /// <summary>Moves every section's dirty flags out of the way without regenerating anything.</summary>
    void ZeroFlags() { foreach (Section sec in SectionsOf(m)) sec.TryUpdate(CellRect.Empty); }

    /// <summary>The signals a change sends to the floors above it: below-change, roof edge and overhang.</summary>
    static ulong UpFlags => BelowFlag | (ulong)ABDefOf.AB_StackedRoofEdge | (ulong)ABDefOf.AB_StackedOverhang;

    /// <summary>Sections per band above <paramref name="band"/> with dirty flags: any flag, and flags other
    /// than <see cref="UpFlags"/>.</summary>
    object UpperDirty(int band, out int other, out int beyond)
    {
        other = 0; beyond = 0;
        var per = new List<object>();
        ulong signal = UpFlags;
        foreach (Section sec in SectionsOf(m))
        {
            int sb = b.BandOf(sec.botLeft + new IntVec3(8, 0, 8));
            if (sb <= band || sec.dirtyFlags == 0) continue;
            if ((sec.dirtyFlags & ~signal) != 0) other++;
            if (sb > band + 1) beyond++;
            per.Add(new { band = sb, at = sec.botLeft.ToString(), flags = sec.dirtyFlags });
        }
        return per;
    }

    // Faults are injected by the adapter only. Track the actual payload across the thread
    // boundary, since the next main-thread step can start before this frame is recorded.
    static class Atomic
    {
        public sealed class Row
        {
            public string stage, fault, reason;
            public int frame, unity, refs, targets, partial, abortedItems, passes, draws, slices, water, injections, recorded, scene, redirects, composites, grabs;
            public int retired, viewRetired, slot, recordSkips, skipped, viewSkips, width;
            public bool view, original, restored, empty, overlap, backdrop, targetMatched;
            public System.Numerics.Vector4 background;
            public object Data => new
            {
                stage, fault, frame, unity, refs, slot, width, targets, targetMatched, partial, abortedItems, passes, draws, slices, water, injections,
                recorded, scene, redirects, composites, grabs, view, backdrop, original, restored, retired, viewRetired,
                empty, overlap, skipped, viewSkips, recordSkips, reason
            };
        }

        static readonly Type state = AccessTools.Inner(typeof(SW), "State");
        static readonly Type feature = AccessTools.Inner(typeof(SW), "Feature");
        static readonly Type mapFeature = typeof(RimWorldWaylith.Rendering.MapRenderFeature);
        static readonly Harmony hooks = new Harmony("aasb.stacked-render.atomic");
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, Row> tracked = new();
        static readonly FieldInfo recordSkips = typeof(SW).GetField("RecordSkips");
        public static readonly List<Row> rows = new();
        public static readonly HashSet<ABStacked.Image> images = new();
        public static readonly HashSet<object> sets = new();
        public static string stage, fault;
        public static bool clip;
        public static Action cleanup;
        static int index, commands, remake;
        static volatile int latest;
        [ThreadStatic] static Row capture;
        [ThreadStatic] static object lower;
        [ThreadStatic] static bool makingView;
        [ThreadStatic] static Row record;
        [ThreadStatic] static bool inFloors;
        [ThreadStatic] static W.MeshDrawFrame lastFloorFrame;

        static object Field(object o, string name) => AccessTools.Field(o.GetType(), name).GetValue(o);
        static System.Collections.IList List(object o, string name) => (System.Collections.IList)Field(o, name);
        public static int Held => sets.Count(s => (int)Field(s, "refs") != 0);

        public static void Install()
        {
            void Hook(Type type, string method, string pre, string post = null) =>
                hooks.Patch(AccessTools.DeclaredMethod(type, method) ?? throw new MissingMethodException(type.Name, method),
                    prefix: pre == null ? null : new HarmonyMethod(typeof(Atomic), pre),
                    postfix: post == null ? null : new HarmonyMethod(typeof(Atomic), post));

            Hook(typeof(ABStacked), "DrawComposite", nameof(Quads));
            Hook(feature, "Build", nameof(Build));
            Hook(feature, "CaptureFrame", null, nameof(Built));
            Hook(typeof(RimWorldWaylith.Rendering.CameraTextureBaker), "GetOrCreateTarget", nameof(Target));
            Hook(mapFeature, "CaptureFrame", nameof(MapCapture));
            Hook(AccessTools.Inner(typeof(SW), "ViewFeature"), "CaptureFrame", nameof(View), nameof(Viewed));
            Hook(state, "Remake", nameof(Remake));
            Hook(typeof(W.DrawItemFactory), "TryMake", nameof(Item));
            Hook(typeof(W.MeshDrawFrame), "Dispose", nameof(Returned));
            Hook(typeof(W.FrameRenderer), "RecordFrame", nameof(Record), nameof(End));
            Hook(AccessTools.Inner(typeof(SW), "Pass"), "Record", nameof(Pass));
            Hook(feature, "RecordFloors", nameof(Floors), nameof(Finished));
            Hook(feature, "RecordWater", nameof(Water), nameof(WaterDone));
            Hook(typeof(W.MeshBatchRenderer), "RecordPass", nameof(Mesh));
            Hook(AccessTools.Inner(mapFeature, "MapMainPass"), "RecordScene", nameof(Scene));
            Hook(AccessTools.Inner(typeof(SW), "Payload"), "Dispose", null, nameof(Retire));
            Hook(AccessTools.Inner(typeof(SW), "ViewPayload"), "Dispose", null, nameof(ViewRetire));
        }

        public static void Stop()
        {
            stage = null;
            StackedDraws.inDynamic = null;
            hooks.UnpatchAll(hooks.Id);
            hooks.UnpatchAll("aasb.stacked-render.draws");
            cleanup?.Invoke();
            cleanup = null;
        }

        // Clip at issue time so the shader receives the very same empty rectangle. Other
        // faults are armed at capture, after the map has issued this frame's draw calls.
        static void Quads()
        {
            if (!clip || SW.Requests.Count != 2) return;
            var q = SW.Requests[1];
            q.u1 = q.u0 = 0;
            q.image.drawn = new Vector4(0, q.v0, 0, q.v1);
        }

        static void Build(object p)
        {
            if (stage == null) return;
            lower = p;
            capture = new Row
            {
                stage = stage, fault = fault, width = Screen.width, unity = Time.frameCount, refs = List(p, "images").Count,
                skipped = -SW.Skipped, viewSkips = -SW.ViewSkips
            };
            tracked.Add(p, capture);
            rows.Add(capture);
            foreach (var q in SW.Requests) images.Add(q.image);
            if (fault == "camera")
            {
                AccessTools.Field(state, "haveSnapView").SetValue(null, false);
                capture.injections++;
            }
            if (fault == "clip" && SW.Requests[1].u1 == 0) capture.injections++;
        }

        static bool Target(RenderTexture target)
        {
            if (lower == null || ++capture.targets != 2) return true;
            capture.targetMatched = ReferenceEquals(SW.Requests[1].image.rt, target) && List(lower, "floors").Count == 1;
            if (capture.fault != "target" && capture.fault != "throw") return true;
            capture.injections++;
            if (capture.fault == "throw") throw new InvalidOperationException("atomic test target creation failure");
            return false;
        }

        static void Built()
        {
            if (lower == null) return;
            remake = 0;
            foreach (object set in List(lower, "kept")) sets.Add(set);
            capture.skipped += SW.Skipped;
            capture.passes = SW.PassCount;
            lower = null;
        }

        static bool MapCapture(ref bool ___isActive)
        {
            if (capture?.fault != "inactive") return true;
            capture.injections++;
            ___isActive = false;
            return false;
        }

        static void View()
        {
            if (capture == null) return;
            var map = (W.MeshDrawFrame)AccessTools.Field(state, "mapFrame").GetValue(null);
            if (map != null)
            {
                capture.frame = map.FrameNumber;
                capture.background = map.BackgroundColor;
                capture.backdrop = map.PreserveSceneColor;
            }
            var cmds = (System.Collections.IList)AccessTools.Field(state, "compositeCmds").GetValue(null);
            if (capture.fault == "control") cmds.Clear();
            if (capture.fault == "short") { cmds.RemoveAt(0); capture.injections++; }
            var fr = Waylith.EngineApplication.Instance.FrameRenderer;
            index = Enumerable.Range(0, fr.GetFeatureCount()).First(i => fr.GetFeatureAt(i).GetType() == feature);
            makingView = true;
            commands = 0;
        }

        static void Remake(object e)
        {
            if (capture?.fault == "kept" && List(e, "cmds").Count >= 2) remake = 2;
        }

        static bool Item()
        {
            if (remake > 0 && --remake == 0)
            {
                capture.injections++;
                throw new InvalidOperationException("atomic test kept item creation failure");
            }
            if (!makingView || ++commands != 2 || capture.fault != "item") return true;
            capture.injections++;
            return false;
        }

        static void Returned(W.MeshDrawFrame __instance)
        {
            if (lower != null) capture.partial++;
            if (makingView) capture.abortedItems += __instance.Draws.Count;
        }

        static void Viewed(object __result)
        {
            if (capture == null) return;
            makingView = false;
            capture.viewSkips += SW.ViewSkips;
            if (__result != null) { capture.view = true; tracked.Add(__result, capture); }
            latest = capture.frame;
            capture = null;
        }

        static void Record(W.RenderFrame frame, ref W.FrameContext frameContext)
        {
            object p = frame.GetFeaturePayload(index);
            if (p == null || !tracked.TryGetValue(p, out record)) return;
            record.recorded++;
            if (record.fault == "inactive") record.frame = frame.Timing.FrameNumber;
            record.slot = frameContext.SubmissionFrameIndex;
            record.redirects = -SW.RedirectedFrames;
            record.composites = -SW.SlotComposites.Sum();
            record.grabs = -SW.LayeredGrabCount;
            record.recordSkips = -(int)(recordSkips?.GetValue(null) ?? 0);
        }

        static bool Pass()
        {
            if (record?.fault != "omit") return true;
            record.injections++;
            return false;
        }

        static void Floors(object p, out Action __state)
        {
            __state = null;
            if (record == null) return;
            inFloors = true;
            lastFloorFrame = null;
            if (record.fault != "renderer" && record.fault != "area") return;
            object second = List(p, "floors")[1];
            FieldInfo field = AccessTools.Field(second.GetType(), record.fault);
            object old = field.GetValue(second);
            __state = () => field.SetValue(second, old);
            field.SetValue(second, null); // zero-initialize the value type for the area fault
            record.injections++;
        }

        static void Finished(Action __state)
        {
            __state?.Invoke();
            inFloors = false;
            lastFloorFrame = null;
            if (record?.stage == "held")
            {
                // Wait between the lower and map passes, outside an open GPU pass.
                System.Threading.Thread.Sleep(55);
                record.overlap = latest > record.frame;
            }
        }
        // A floor whose shaders read water draws its water depth first. That pass isn't a floor.
        static void Water()
        {
            if (!inFloors) return;
            record.water++;
            inFloors = false;
        }
        static void WaterDone() => inFloors = record != null;
        static void Mesh(W.MeshDrawFrame meshFrame)
        {
            if (!inFloors) return;
            record.slices++;
            // Scene readers split one floor frame across queue ranges.
            if (ReferenceEquals(lastFloorFrame, meshFrame)) return;
            lastFloorFrame = meshFrame;
            record.draws++;
        }
        static bool Original(W.MeshDrawFrame map) => map.BackgroundColor == record.background && map.PreserveSceneColor == record.backdrop;

        static void Scene(W.MeshDrawFrame meshFrame)
        {
            if (record == null) return;
            record.scene++;
            record.original = Original(meshFrame);
        }

        static void End(W.RenderFrame frame)
        {
            if (record == null) return;
            record.redirects += SW.RedirectedFrames;
            record.composites += SW.SlotComposites.Sum();
            record.grabs += SW.LayeredGrabCount;
            record.recordSkips += (int)(recordSkips?.GetValue(null) ?? 0);
            if (record.recordSkips > 0) record.reason = (string)typeof(SW).GetField("LastRecordSkip")?.GetValue(null);
            if (frame.GetFeaturePayload(index + 1) is W.MeshDrawFrame map) record.restored = Original(map);
            record = null;
        }

        static void Retire(object __instance)
        {
            if (!tracked.TryGetValue(__instance, out var row)) return;
            row.empty = List(__instance, "floors").Count + List(__instance, "images").Count + List(__instance, "kept").Count == 0;
            row.retired++;
        }

        static void ViewRetire(object __instance)
        {
            if (tracked.TryGetValue(__instance, out var row) && Field(__instance, "frame") == null) row.viewRetired++;
        }
    }

    // A test-only probe. Each row observes one actual lower pass and the feature captures
    // following it. Never run the destructive controls with a gameplay profile.
    static class ScopeProbe
    {
        static readonly Harmony h = new Harmony("aasb.stacked-render.scope");
        static readonly Type gates = typeof(ABStackedUiLayers);
        static readonly Type state = AccessTools.Inner(typeof(SW), "State");
        static readonly FieldInfo target = AccessTools.Field(typeof(W.MeshDrawSubmission), "captureTarget"),
            arena = AccessTools.Field(typeof(W.MeshDrawSubmission), "captureArena"),
            selected = AccessTools.Field(typeof(DesignatorManager), "selectedDesignator"),
            zone = AccessTools.Field(typeof(OverlayDrawHandler), "lastZoneDrawFrame"),
            power = AccessTools.Field(typeof(OverlayDrawHandler), "lastPowerGridDrawFrame"),
            drawing = AccessTools.Field(typeof(DynamicDrawManager), "drawingNow");
        static object Read(Type t, string key) => AccessTools.Field(t, key).GetValue(null);
        static bool Hidden => (bool)Read(gates, "Hidden");
        static readonly W.DrawPropertyArena sentinel = new W.DrawPropertyArena(16);
        static readonly List<W.MeshDrawCommand> caller = new();
        static Designator designator;
        static bool world, zones;
        static object oldTarget, oldArena, oldSelected, oldZone, oldPower;
        static CellRect view, rect;
        static IReadOnlyList<Thing> mapList;
        static DynamicDrawManager manager;
        static StackedRender test;
        static Row armed, active, capture;
        public static readonly List<Row> rows = new();
        static int warnings, leaks;
        static bool installed;
        public static (int count, long bytes) TempJob()
        {
            var snap = Waylith.Runtime.NativeAllocationRuntime.GetDiagnosticsSnapshot();
            foreach (var bucket in snap.Buckets)
                if (bucket.Kind == Waylith.Runtime.AllocationKind.TempJob) return (bucket.Count, bucket.Bytes);
            return (0, 0L);
        }

        public static int LeakWarnings => System.Threading.Volatile.Read(ref leaks);
        static void OnLog(string text, string stack, LogType type)
        {
            // The framework accepts these as warnings even if they recur every frame.
            if (type == LogType.Warning && text != null && text.Contains("TempJob allocation") && text.Contains("has not been disposed"))
                System.Threading.Interlocked.Increment(ref leaks);
        }

        public sealed class Row
        {
            public string mode;
            public bool latest, owned = true;
            public int nestedBegins, live, escaped, restoreAttempts, victimDraws;
            public long liveBytes;
            public string shutdown;
            public bool done, gatesOk, cameraOk, targetOk, arenaOk, listOk, flagOk, on, cleared, lower, composite, during = true, planLive = true, recursiveSafe, outerSafe;
            public int frame, fired, plans, floors, restores, requests, failures, before, after, captured, seen, warningCount;
            public int commandsBeforeSecond, marksBeforeSecond, commandsAfterFailure, marksAfterFailure;
            public IReadOnlyList<Thing> floor;
            public int recoveredDraw, recoveredLater;
            public bool single, other, nestedPrefix, repeated, dual;
            public long allocated;
            public int inner, outer, laterDraws, nestedCalls, caught, dead, vetoes, later;
            public bool registerReal, deregisterReal = true, registered, vetoKept, absent, same, pinned, preContained, laterClean, queued, resumed;
            public bool Restored => escaped == 0 && done && gatesOk && cameraOk && targetOk && arenaOk && listOk && flagOk && seen == 1 && during && planLive;
            public bool Complete => requests == 2 && floors == 2 && restores == 2 && plans == 2 && lower && captured == 2 && composite && failures == 0;
            public bool Failed => failures == 1 && latest && cleared && !lower && captured == 0 && !composite;
            public object Data => new
            {
                mode, frame, done, fired, plans, floors, restores, requests, failures, cleared, latest, on,
                live, liveBytes, escaped, restoreAttempts, shutdown, victimDraws,
                gatesOk, cameraOk, targetOk, arenaOk, listOk, flagOk, lower, composite, during, planLive,
                recursiveSafe, outerSafe, owned, nestedBegins, captured, seen, warningCount, dual, allocated,
                single, other, nestedPrefix, repeated, before, after, inner, outer, laterDraws, recoveredDraw,
                recoveredLater, nestedCalls, caught, dead, vetoes, later, registerReal, deregisterReal,
                registered, vetoKept, absent, same, pinned, preContained, laterClean, queued, resumed,
                commandsBeforeSecond, marksBeforeSecond, commandsAfterFailure, marksAfterFailure
            };
        }
        public static void Install(StackedRender t)
        {
            installed = true;
            Application.logMessageReceivedThreaded += OnLog;
            test = t;
            manager = t.m.dynamicDrawManager;
            designator = new Designator_Build(ThingDefOf.PowerConduit);
            void Hook(Type type, string name, string pre = null, string post = null, string final = null)
            {
                HarmonyMethod M(string method) => method == null ? null : new HarmonyMethod(typeof(ScopeProbe), method);
                h.Patch(AccessTools.DeclaredMethod(type, name) ?? throw new MissingMethodException(type.Name, name), prefix: M(pre), postfix: M(post), finalizer: M(final));
            }
            Hook(typeof(ABStacked), "DrawLowerFloors", nameof(Enter), null, nameof(Leave));
            Hook(typeof(ABStacked), "PlanSections", nameof(Plan));
            Hook(gates, "Hide", null, nameof(Hide));
            Hook(gates, "Restore", nameof(Restoring), nameof(Restore));
            Hook(typeof(SW), "BeginIssuedFloor", null, nameof(Began));
            Hook(typeof(SW), "BeginIssuedComposite", null, nameof(Composite));
            Hook(typeof(ABStacked), "DrawSections", nameof(Sections));
            Hook(typeof(W.MeshDrawSubmission), "UsePropertyArena", nameof(Use), nameof(Used));
            Hook(typeof(W.MeshDrawSubmission), "BeginCapture", nameof(Begin), nameof(Begun));
            Hook(AccessTools.Inner(typeof(SW), "Feature"), "CaptureFrame", null, nameof(Lower));
            Hook(AccessTools.Inner(typeof(SW), "ViewFeature"), "CaptureFrame", null, nameof(View));
            h.Patch(AccessTools.Method(typeof(Log), nameof(Log.Warning), new[] { typeof(string) }), prefix: new HarmonyMethod(typeof(ScopeProbe), nameof(Warn)));
            InstallWalk();
        }

        static void Warn(string text) { if (text != null && (text.Contains("SCOPE-INJECT") || text.Contains(nameof(BrokenFormatter)))) warnings++; }
        public static void Arm(string mode) { armed = new Row { mode = mode }; rows.Add(armed); PrepareWalk(armed); }
        static void Enter(Map map, out bool __state)
        {
            __state = false;
            if (armed == null || active != null || ABStacked.InPassNow || map != test.m) return;
            __state = true;
            active = armed; armed = null;
            var r = active; r.frame = Time.frameCount; r.failures = -ABStacked.PassFailures;
            r.warningCount = -warnings;
            oldArena = arena.GetValue(null); oldTarget = target.GetValue(null);
            oldSelected = selected.GetValue(Find.DesignatorManager);
            oldZone = zone.GetValue(null); oldPower = power.GetValue(null);
            world = DebugViewSettings.drawWorldOverlays; zones = Find.PlaySettings.showZones;
            view = Find.CameraDriver.CurrentViewRect; rect = ABStacked.PassRectNow;
            mapList = manager.DrawThings;
            arena.SetValue(null, sentinel);
            DebugViewSettings.drawWorldOverlays = true; Find.PlaySettings.showZones = true;
            selected.SetValue(Find.DesignatorManager, designator);
            power.SetValue(null, 54321); zone.SetValue(null, 12345);
            if (r.mode == "foreign")
            {
                target.SetValue(null, caller);
                r.before = ABStacked.OuterCaptureSkips;
            }
            if (r.mode == "public")
            {
                target.SetValue(null, caller);
                try
                {
                    SW.BeginFloor(test.s0);
                    var into = target.GetValue(null);
                    SW.EndComposite(); // unmatched
                    r.owned = !ReferenceEquals(into, caller) && ReferenceEquals(target.GetValue(null), into);
                    SW.EndFloor();
                    r.owned &= ReferenceEquals(target.GetValue(null), caller) && ReferenceEquals(arena.GetValue(null), sentinel);
                    try { SW.BeginFloor(test.s0); }
                    catch (InvalidOperationException e) when (e.Message == "SCOPE-INJECT public")
                    {
                        // No EndFloor after a failed Begin. Rollback must be complete already.
                        r.outerSafe = ReferenceEquals(target.GetValue(null), caller) && ReferenceEquals(arena.GetValue(null), sentinel);
                    }
                }
                finally { target.SetValue(null, oldTarget); }
            }
            StartWalk(r);
        }
        static int Pending(string name) => ((Array)Read(state, name)).Cast<System.Collections.IList>().Sum(list => list?.Count ?? 0);

        static bool Live() => !Hidden && DebugViewSettings.drawWorldOverlays && Find.PlaySettings.showZones &&
            ReferenceEquals(Find.DesignatorManager.SelectedDesignator, designator) && (int)zone.GetValue(null) == 12345 && (int)power.GetValue(null) == 54321;
        static Exception Leave(bool __state, Exception __exception)
        {
            if (!__state) return __exception;
            var r = active;
            try
            {
                (r.live, r.liveBytes) = TempJob();
                r.shutdown = ABGuard.Rendering.LastContext;
                if (__exception != null) r.escaped++;
                r.done = true; r.failures += ABStacked.PassFailures; r.warningCount += warnings;
                r.gatesOk = Live();
                r.cameraOk = !ABStacked.InPassNow && view.Equals(Find.CameraDriver.CurrentViewRect) && rect.Equals(ABStacked.PassRectNow);
                r.targetOk = ReferenceEquals(target.GetValue(null), r.mode == "foreign" ? caller : oldTarget);
                r.arenaOk = ReferenceEquals(arena.GetValue(null), sentinel);
                r.listOk = ReferenceEquals(mapList, manager.DrawThings) && Read(typeof(ABStackedCull), "swapped") == null && Read(typeof(ABStackedCull), "mapThings") == null;
                r.flagOk = !(bool)drawing.GetValue(manager);
                r.on = ABStacked.On; r.requests = SW.Requests.Count;
                r.cleared = r.requests == 0 && SW.RequestFrame != Time.frameCount && ABStacked.CompositeFrame != Time.frameCount && ((System.Collections.IList)Read(state, "compositeCmds")).Count == 0;
                if (r.mode == "second")
                {
                    r.commandsAfterFailure = Pending("lists");
                    r.marksAfterFailure = Pending("marks");
                }
                if (r.mode == "foreign") r.outerSafe = ABStacked.OuterCaptureSkips == r.before + 1 && r.plans == 0 && r.floors == 0;
                if (r.failures > 0)
                {
                    string label = r.mode == "format" || r.mode == "message" ? nameof(BrokenFormatter) : "SCOPE-INJECT " + r.mode;
                    r.latest = SW.LastError?.Contains(label) == true && ABStacked.Report().Contains(label);
                }
                if (r.mode == "dual")
                    r.dual = SW.LastError != null && SW.LastError.Contains("SCOPE-INJECT dual") && SW.LastError.Contains("SCOPE-INJECT cleanup");
                EndWalk(r);
                if (r.mode == "second" || r.mode == "healthy" || (r.mode == "recovered" && rows[rows.Count - 2].mode == "second"))
                    ScreenCapture.CaptureScreenshot(test.Shot("scope-" + r.frame + "-" + r.mode));
            }
            finally
            {
                // Record failed restoration before repairing the fixture on a broken build.
                if (r.mode == "restore" && Hidden) AccessTools.Method(gates, "Restore").Invoke(null, null);
                target.SetValue(null, oldTarget); arena.SetValue(null, oldArena);
                selected.SetValue(Find.DesignatorManager, oldSelected); zone.SetValue(null, oldZone); power.SetValue(null, oldPower);
                DebugViewSettings.drawWorldOverlays = world; Find.PlaySettings.showZones = zones;
                active = null; capture = r;
            }
            // Keep the negative control running if the formatter escaped the game-facing entry.
            return ReferenceEquals(__exception, formatterFailure) ? null : __exception;
        }
        static readonly Exception formatterFailure = new InvalidOperationException("SCOPE-FORMATTER");
        sealed class BrokenFormatter : Exception
        {
            public override string Message => throw formatterFailure;
            public override string ToString() => throw formatterFailure;
        }
        static void Fault(string name)
        {
            if (active == null || active.mode != name || active.fired != 0) return;
            active.fired++;
            if (name == "format" || name == "message") throw new BrokenFormatter();
            throw new InvalidOperationException("SCOPE-INJECT " + name);
        }
        static void Plan()
        {
            if (active == null) return;
            var r = active; r.plans++; r.planLive &= Live() && !ABStacked.InPassNow && view.Equals(Find.CameraDriver.CurrentViewRect);
            Fault("plan");
            Fault("message");
            if (r.mode == "remove-plan" && r.plans == 1) RemoveQueued(r);
            if (r.mode == "recursion" && r.fired == 0)
            {
                r.fired++;
                int count = SW.Requests.Count, plans = r.plans;
                manager.DrawDynamicThings();
                r.recursiveSafe = plans == r.plans && count == SW.Requests.Count && Live() && !ABStacked.InPassNow && ReferenceEquals(mapList, manager.DrawThings);
            }
        }
        static void Hide() { Fault("hide"); }
        static void Restoring()
        {
            if (active != null) active.restoreAttempts++;
            Fault("restore");
        }
        static void Restore() { if (active != null) active.restores++; Fault("restore-ui"); }
        static void Began(int band)
        {
            Fault("began");
            if (active?.mode == "owner") ChallengeOwner(band);
        }
        static void Composite()
        {
            Fault("composite");
            if (active?.mode == "owner") ChallengeOwner(test.s0);
        }

        // Both public APIs are called during the real issue, including End after a failed
        // Begin. Even a begin that clears its list before refusing must fail this check.
        static void ChallengeOwner(int band)
        {
            var r = active;
            var into = (List<W.MeshDrawCommand>)target.GetValue(null);
            var marks = (System.Collections.IList)((Array)Read(state, "marks")).GetValue(band);
            int count = into.Count, markCount = marks.Count;
            into.Add(default);
            try { SW.BeginFloor(band); }
            catch (InvalidOperationException) { r.nestedBegins++; }
            finally { SW.EndFloor(); }
            try { SW.BeginComposite(); }
            catch (InvalidOperationException) { r.nestedBegins++; }
            finally { SW.EndComposite(); }
            r.owned &= into.Count == count + 1 && marks.Count == markCount && ReferenceEquals(target.GetValue(null), into)
                && arena.GetValue(null) == null;
            if (into.Count == count + 1) into.RemoveAt(count);
        }
        static void Sections()
        {
            if (active == null) return;
            var r = active; r.floors++;
            r.during &= Hidden && !DebugViewSettings.drawWorldOverlays && !Find.PlaySettings.showZones && Find.DesignatorManager.SelectedDesignator == null
                && (int)zone.GetValue(null) == int.MinValue && (int)power.GetValue(null) == int.MinValue
                && ABStacked.InPassNow && Find.CameraDriver.CurrentViewRect.Equals(ABStacked.PassRectNow) && !view.Equals(ABStacked.PassRectNow)
                && W.MeshDrawSubmission.IsCapturing && arena.GetValue(null) == null;
            Fault("dual");
            Fault("sections");
            if (r.floors == 2)
            {
                if (r.mode == "second" && SW.Requests.Count == 1)
                {
                    int band = SW.Requests[0].band;
                    int Count(string name) => ((System.Collections.IList)((Array)Read(state, name)).GetValue(band)).Count;
                    r.commandsBeforeSecond = Count("lists");
                    r.marksBeforeSecond = Count("marks");
                }
                Fault("second");
                if (Removing(r) && r.fired == 0) RemoveQueued(r);
            }
        }
        static void Use(W.DrawPropertyArena arena) { if (ReferenceEquals(arena, sentinel)) Fault("restore-arena"); }
        static void Used(W.DrawPropertyArena arena)
        {
            if (arena == null && ABStacked.InPassNow) Fault("partial");
            if (arena == null && active?.mode == "public" && ++active.before == 2) Fault("public");
        }
        static void Begin(List<W.MeshDrawCommand> into)
        {
            if (into != null) return;
            if (active != null && active.mode == "dual" && active.fired == 1)
            {
                active.fired++;
                throw new InvalidOperationException("SCOPE-INJECT cleanup");
            }
            Fault("restore-target");
        }
        static void Begun(List<W.MeshDrawCommand> into) { if (into != null && ABStacked.InPassNow) Fault("target"); }
        static void Lower(object __result)
        {
            if (capture == null) return;
            capture.captured = SW.PassCount; capture.lower = __result != null && SW.PassCount > 0;
        }
        static void View(object __result)
        {
            if (capture == null) return;
            capture.composite = __result != null; capture.seen++; capture = null;
        }
        static ThingDef dyn;
        static Thing a, b, victim, temp;
        static bool offscreen, veto, interacting;
        static int nested;
        static readonly InvalidOperationException thrown = new InvalidOperationException("SCOPE-NESTED");
        static bool Walking(Row r) => r.mode.StartsWith("walk-");
        static bool Removing(Row r) => r.mode.StartsWith("remove-");
        static bool Initializing(Row r) => r.mode == "init" || r.mode == "format" || r.mode == "nested";
        static void InstallWalk()
        {
            void H(Type type, string name, string pre, string post = null) =>
                h.Patch(AccessTools.DeclaredMethod(type, name), prefix: pre == null ? null : new HarmonyMethod(typeof(ScopeProbe), pre) { priority = Priority.Last }, postfix: post == null ? null : new HarmonyMethod(typeof(ScopeProbe), post));
            H(typeof(DynamicDrawManager), "DrawDynamicThings", nameof(Drawing), nameof(Drawn));
            H(typeof(DynamicDrawManager), "RegisterDrawable", nameof(Registration));
            H(typeof(DynamicDrawManager), "DeRegisterDrawable", nameof(Deregistration), nameof(Deregistered));
            H(typeof(Thing), "DynamicDrawPhase", null, nameof(Phase));
            dyn = DefDatabase<ThingDef>.GetNamed("StackedBigDynamic");
            offscreen = dyn.drawOffscreen;
        }
        static void PrepareWalk(Row r)
        {
            // Put the victim on both floor lists. Its removal during a walk
            // must leave this list pinned while taking it out of the later one.
            if (!Walking(r) && !Removing(r) && !Initializing(r)) return;
            dyn.drawOffscreen = true;
            IntVec3 cell = test.Up(test.bug, -1);
            if (a == null) a = Spawn(test.m, dyn.defName, cell + IntVec3.West);
            if (r.mode == "init" || r.mode == "format") return;
            if (b == null) b = Spawn(test.m, dyn.defName, cell + IntVec3.East);
            if (r.mode == "nested") return;
            victim = Spawn(test.m, dyn.defName, cell);
            temp = ThingMaker.MakeThing(dyn);
        }
        static bool savedSingle;
        static void StartWalk(Row r)
        {
            savedSingle = DebugViewSettings.singleThreadedDrawing;
            if (Walking(r) || Removing(r) || Initializing(r)) DebugViewSettings.singleThreadedDrawing = r.mode == "walk-single";
            r.single = DebugViewSettings.singleThreadedDrawing;
        }
        static void EndWalk(Row r)
        {
            DebugViewSettings.singleThreadedDrawing = savedSingle;
            if (Removing(r)) victim.DeSpawn();
            if (!Walking(r)) return;
            r.absent = !mapList.Contains(victim) && !victim.Spawned && !mapList.Contains(temp);
            r.listOk &= mapList.Contains(a) && mapList.Contains(b) && !ReferenceEquals(r.floor, mapList);
        }
        static void Registration(DynamicDrawManager __instance, Thing t)
        {
            if (active == null || t != temp || !interacting) return;
            active.registerReal = ReferenceEquals(__instance.DrawThings, mapList);
        }
        static bool Deregistration(DynamicDrawManager __instance, Thing t)
        {
            if (active != null && interacting && (t == temp || t == victim))
            {
                if (__instance == manager) active.deregisterReal &= ReferenceEquals(__instance.DrawThings, mapList);
                if (veto && t == victim) { active.vetoes++; return false; }
            }
            return true;
        }
        static void Deregistered(DynamicDrawManager __instance, Thing t)
        {
            if (interacting && t == victim && __instance == manager && Removing(active) && active.mode != "remove-sections")
                throw thrown;
        }

        static void RemoveQueued(Row r)
        {
            r.fired++;
            var lists = (List<Thing>[])Read(typeof(ABStackedCull), "floorThings");
            var floor = manager.DrawThings;
            r.queued = lists[test.s0 + 1].Contains(victim);
            r.before = floor.Count;
            var owner = r.mode == "remove-other" ? StackedFixture.Other.dynamicDrawManager : manager;
            var original = owner.DrawThings;
            if (owner != manager) owner.RegisterDrawable(victim);
            interacting = true;
            veto = r.mode == "remove-veto";
            try { owner.DeRegisterDrawable(victim); }
            catch (Exception ex) when (ReferenceEquals(ex, thrown)) { r.caught++; }
            finally { veto = interacting = false; }
            r.after = floor.Count;
            r.same = ReferenceEquals(manager.DrawThings, floor) && ReferenceEquals(owner.DrawThings, original);
            r.absent = !mapList.Contains(victim);
            r.other = owner != manager && !owner.DrawThings.Contains(victim);
            r.pinned = floor.Contains(victim) && (bool)drawing.GetValue(manager);
            r.laterClean = !lists[test.s0 + 1].Contains(victim);
        }
        static void RegisterAndVeto(Row r)
        {
            var floor = manager.DrawThings;
            interacting = true;
            try
            {
                manager.RegisterDrawable(temp);
                r.registered = mapList.Contains(temp) && !floor.Contains(temp) && ReferenceEquals(manager.DrawThings, floor);
                manager.DeRegisterDrawable(temp);
                veto = true;
                manager.DeRegisterDrawable(victim);
                r.vetoKept = mapList.Contains(victim) && floor.Contains(victim) && ReferenceEquals(manager.DrawThings, floor);
            }
            finally { veto = interacting = false; }
        }
        static void Remove(Row r)
        {
            var floor = manager.DrawThings;
            r.before = floor.Count;
            r.preContained = floor.Contains(victim);
            interacting = true;
            try { victim.DeSpawn(); }
            finally { interacting = false; }
            r.after = floor.Count;
            r.pinned = floor.Contains(victim);
            r.same = ReferenceEquals(floor, r.floor) && ReferenceEquals(manager.DrawThings, floor);
        }
        // A real outer prefix removes only AFTER an inner call returns. We do not
        // simulate a despawn inside a nested walk started by a pre-walk prefix.
        static void Nested(Row r)
        {
            nested++;
            try { manager.DrawDynamicThings(); }
            catch (Exception ex) when (ReferenceEquals(ex, thrown)) { r.caught++; }
            finally { nested--; }
            r.resumed = (bool)drawing.GetValue(manager);
        }
        static void Drawing(DynamicDrawManager __instance)
        {
            if (active == null || !ABStacked.InPassNow || manager != __instance) return;
            var r = active;
            if (r.mode == "alloc" && r.floors == 1 && r.fired == 0)
            {
                r.fired++;
                bool old = DebugViewSettings.drawThingsDynamic;
                try
                {
                    DebugViewSettings.drawThingsDynamic = false;
                    for (int i = 0; i < 128; i++) manager.DrawDynamicThings();
                    long start = GC.GetAllocatedBytesForCurrentThread();
                    for (int i = 0; i < 1024; i++) manager.DrawDynamicThings();
                    r.allocated = GC.GetAllocatedBytesForCurrentThread() - start;
                }
                finally { DebugViewSettings.drawThingsDynamic = old; }
            }
            if (!Walking(r)) return;
            if (nested > 0)
            {
                r.nestedCalls++;
                if (r.mode == "walk-nested-prefix") { r.nestedPrefix = true; Remove(r); }
                return;
            }
            if (r.floors == 2) { r.later++; r.laterClean = !manager.DrawThings.Contains(victim) && manager.DrawThings.Contains(a) && manager.DrawThings.Contains(b); return; }
            if (r.floors != 1 || r.fired != 0) return;
            r.floor = manager.DrawThings;
            var lists = (List<Thing>[])Read(typeof(ABStackedCull), "floorThings");
            r.queued = lists[test.s0 + 1].Contains(victim);
            if (r.mode == "walk-prefix")
            {
                r.fired++;
                Nested(r);
                RegisterAndVeto(r);
                Remove(r);
            }
        }
        static void Drawn(DynamicDrawManager __instance)
        {
            if (active == null || !ABStacked.InPassNow || manager != __instance) return;
            var r = active;
            Fault("dynamic");
            if (nested == 0) return;
            if (r.mode == "walk-postfix") Remove(r);
            if (r.mode == "walk-throw") throw thrown;
        }
        static void Phase(Thing __instance, DrawPhase phase)
        {
            if (phase == DrawPhase.ParallelPreDraw || active == null || !ABStacked.InPassNow) return;
            var r = active;
            if (__instance == a && phase == DrawPhase.EnsureInitialized)
            {
                Fault("init");
                Fault("format");
                if (nested > 0) Fault("nested");
                if (r.mode == "remove-pinned" && r.floors == 1 && r.fired == 0) RemoveQueued(r);
            }
            if ((r.mode == "nested" || Removing(r)) && phase == DrawPhase.Draw)
            {
                if (__instance == victim) r.victimDraws++;
                int bit = __instance == a ? 1 : __instance == b ? 2 : 0;
                if (r.floors == 1) r.outer |= bit;
                if (r.floors == 2) r.laterDraws |= bit;
                if (r.mode == "nested" && __instance == a && r.floors == 1 && nested == 0)
                {
                    // Let vanilla catch the interrupted initialization in its outer Draw loop.
                    r.nestedCalls++;
                    nested++;
                    try { manager.DrawDynamicThings(); }
                    finally { nested--; r.resumed = (bool)drawing.GetValue(manager); }
                }
            }
            if (r.mode == "recovered" && phase == DrawPhase.Draw && a != null)
            {
                int bit = __instance == a ? 1 : __instance == b ? 2 : 0;
                if (r.floors == 1) r.recoveredDraw |= bit;
                if (r.floors == 2) r.recoveredLater |= bit;
            }
            if (!Walking(r)) return;
            if (phase == DrawPhase.Draw)
            {
                int bit = __instance == a ? 1 : __instance == b ? 2 : 0;
                if (nested > 0) r.inner |= bit;
                else if (r.floors == 1) r.outer |= bit;
                else if (r.floors == 2) { r.laterDraws |= bit; if (__instance == victim) r.dead++; }
            }
            if (__instance != a || phase != (r.mode == "walk-single" ? DrawPhase.Draw : DrawPhase.EnsureInitialized) || r.floors != 1) return;
            if (r.mode == "walk-deep" && nested == 1 && r.nestedCalls == 1) { Nested(r); return; }
            if (r.fired != 0 || nested != 0) return;
            r.fired++;
            RegisterAndVeto(r);
            Nested(r);
            if (r.mode == "walk-repeat") { Nested(r); r.repeated = true; }
            if (r.mode == "walk-other")
            {
                var other = StackedFixture.Other.dynamicDrawManager;
                var list = other.DrawThings;
                other.DrawDynamicThings();
                r.other = other != manager && ReferenceEquals(list, other.DrawThings) && ReferenceEquals(r.floor, manager.DrawThings) && (bool)drawing.GetValue(manager);
            }
            if (r.mode != "walk-postfix" && r.mode != "walk-nested-prefix") Remove(r);
        }
        static void ReleaseWalk()
        {
            if (dyn != null) dyn.drawOffscreen = offscreen;
            foreach (var t in new[] { a, b, victim }) if (t != null && t.Spawned) t.DeSpawn();
        }
        public static void Stop()
        {
            if (!installed) return;
            installed = false;
            Application.logMessageReceivedThreaded -= OnLog;
            armed = active = capture = null;
            h.UnpatchAll(h.Id);
            ReleaseWalk();
        }
    }

    void PrimeScope()
    {
        DimOff(true);
        Hour(12);
        LayWide(9, (o, k) => k == 0 ? TerrainDefOf.Concrete :
            k == 2 && o.z < -3 ? TerrainDefOf.WoodPlankFloor : ABDefOf.AB_OpenAir);
        m.mapDrawer.RegenerateEverythingNow();
    }

    void AddScope(bool persistent)
    {
        c.Event("scope-intent", new { level = "direct-api", injection = true, persistent });
        IntVec3 v = Up(bug, 1);
        (int count, long bytes) baseline = default;
        Add(new StackedStep
        {
            name = "scope-prime",
            band = s0 + 2,
            centre = v,
            settle = 26,
            shot = false,
            pre = () => { PrimeScope(); ScopeProbe.Install(this); },
            post = () => baseline = ScopeProbe.TempJob()
        });

        int seq = 0;
        void Arm(string name, bool rearm = false)
        {
            // One step per frame. No settling between the injection and the next draw.
            Add(new StackedStep
            {
                name = "scope-" + (++seq).ToString("D2") + "-" + name,
                band = s0 + 2,
                centre = v,
                settle = 0,
                shot = false,
                pre = () =>
                {
                    if (rearm) ABGuard.ReArm(ABGuard.Rendering);
                    ScopeProbe.Arm(name);
                }
            });
        }

        const int hold = 64;
        string fault = c.Parameter("failure", "sections");
        if (persistent)
        {
            if (!new[] { "sections", "dynamic", "init", "nested", "format", "restore" }.Contains(fault))
                throw new ArgumentException(fault);
            Arm("plan");
            Arm("recovered"); // Must reset the consecutive failure count.
            for (int i = 0; i < hold; i++) Arm(fault);
            // Re-arm only after observing the full disabled interval. The next
            // recoverable failure must get a fresh budget, even after a guard trip.
            Arm("second", rearm: true);
            Arm("recovered");
        }
        else
        {
            foreach (string name in new[]
            {
                "healthy", "foreign", "recursion", "public", "owner", "alloc",
                "message", "dual", "plan", "hide", "began", "partial", "target", "sections", "second",
                "composite", "restore-ui", "restore-target", "restore-arena",
                "walk-prefix", "walk-normal", "walk-postfix", "walk-throw", "walk-deep",
                "walk-repeat", "walk-nested-prefix", "walk-other", "walk-single",
                "remove-pinned", "remove-plan", "remove-sections", "remove-veto", "remove-throw", "remove-other"
            })
            {
                Arm(name);
                Arm("recovered");
            }
        }

        Add(new StackedStep
        {
            name = "scope-end",
            band = s0 + 2,
            centre = v,
            settle = 16,
            shot = false,
            post = () =>
            {
                var live = ScopeProbe.TempJob();
                int leaks = ScopeProbe.LeakWarnings;
                ScopeProbe.Stop();
                bool init = persistent && (fault == "init" || fault == "nested" || fault == "format");
                Check("scope native TempJob lifetime and four-frame warnings",
                    live.count - baseline.count == (init ? 1 : 0) && (init ? live.bytes > baseline.bytes : live.bytes == baseline.bytes)
                    && leaks == (init ? 1 : 0),
                    new { start = baseline.count, bytes = baseline.bytes, live = live.count, deltaBytes = live.bytes - baseline.bytes, leaks });
                var rows = ScopeProbe.rows;
                Check("scope consecutive frames", rows.Count == seq && rows.Select((r, i) => r.frame == rows[0].frame + i).All(x => x));
                int warningsBeforeRearm = rows.Take(persistent ? 2 + hold : rows.Count).Sum(r => r.warningCount);
                int warningsAfterRearm = persistent ? rows.Skip(2 + hold).Sum(r => r.warningCount) : 0;
                Check("scope warning cooldown", warningsBeforeRearm == 1 && warningsAfterRearm == (persistent ? 1 : 0),
                    new { warningsBeforeRearm, warningsAfterRearm });
                for (int i = 0; i < rows.Count; i++)
                {
                    var r = rows[i];
                    c.Event("scope-observed", r.Data);
                    bool ok;
                    if (persistent && i >= 2 && i < 2 + hold)
                    {
                        int attempt = i - 1, limit = fault == "sections" ? 3 : 1;
                        ok = r.on == (attempt < limit) && (attempt <= limit
                            ? r.fired == 1 && r.Failed
                            : r.fired == 0 && r.failures == 0 && r.floors == 0 && r.cleared && !r.lower && !r.composite);
                        string cause = fault == "restore" ? "restoring lower draw state" :
                            fault == "sections" ? "repeated lower draw failures" : "unsafe dynamic draw";
                        if (!r.on) ok &= r.shutdown == cause;
                        if (attempt == 1 && fault == "restore") ok &= r.restoreAttempts == 2 && r.restores == 1;
                        if (attempt == 1 && fault == "nested") ok &= r.nestedCalls == 1 && r.resumed && r.outer == 3 && r.laterDraws == 0;
                        ok &= r.live == live.count && r.liveBytes == live.bytes;
                    }
                    else
                    {
                        ok = r.on && (r.mode switch
                        {
                            "alloc" => r.Complete && r.fired == 1 && r.allocated == 0,
                            "dual" => r.dual && r.fired == 2 && r.Failed,
                            "healthy" => r.Complete,
                            "second" => r.fired == 1 && r.Failed && r.commandsBeforeSecond > 0
                                && r.marksBeforeSecond > 0 && r.commandsAfterFailure == 0 && r.marksAfterFailure == 0,
                            "recovered" => r.Complete && (!(rows[i - 1].mode.StartsWith("walk-") || rows[i - 1].mode.StartsWith("remove-")
                                || (persistent && fault == "nested" && i > 2)) || (r.recoveredDraw == 3 && r.recoveredLater == 3)),
                            "foreign" => r.outerSafe && !r.lower && !r.composite,
                            "recursion" => r.Complete && r.recursiveSafe && r.fired == 1,
                            "owner" => r.Complete && r.owned && r.nestedBegins == 6,
                            "public" => r.Complete && r.owned && r.outerSafe && r.fired == 1,
                            string mode when mode.StartsWith("walk-") => WalkPassed(r) && r.live == baseline.count && r.liveBytes == baseline.bytes,
                            string mode when mode.StartsWith("remove-") => RemovalPassed(r),
                            _ => r.fired == 1 && r.Failed
                        });
                    }
                    Check("scope " + r.frame + " " + r.mode, r.Restored && ok, r.Data);
                }
            }
        });
    }

    static bool RemovalPassed(ScopeProbe.Row r)
    {
        bool kept = r.mode == "remove-veto" || r.mode == "remove-other";
        bool pinned = r.mode == "remove-pinned";
        return r.Complete && r.fired == 1 && r.queued && r.same && r.deregisterReal && r.pinned == pinned
            && r.other == (r.mode == "remove-other") && r.vetoes == (r.mode == "remove-veto" ? 1 : 0)
            && r.caught == (r.mode == "remove-sections" || r.mode == "remove-other" ? 0 : 1)
            && r.absent == !kept && r.laterClean == !kept && r.after == r.before - (kept || pinned ? 0 : 1)
            && r.outer == 3 && r.laterDraws == 3 && r.victimDraws == (kept ? 2 : r.mode == "remove-plan" ? 0 : 1);
    }

    static bool WalkPassed(ScopeProbe.Row r)
    {
        // Bit 1 and bit 2 identify the two survivors. The inner draw must never
        // count as proof that vanilla also reached them on the interrupted walk.
        return r.Complete && r.fired == 1 && r.same && r.preContained && r.queued && r.later == 1
            && r.laterClean && r.dead == 0 && r.absent && r.registerReal && r.deregisterReal
            && r.registered && r.vetoKept && r.vetoes == 1 && r.inner == 3 && r.outer == 3 && r.laterDraws == 3
            && r.caught == (r.mode == "walk-throw" ? 1 : 0)
            && r.nestedCalls == (r.mode == "walk-deep" || r.mode == "walk-repeat" ? 2 : 1)
            && (r.mode != "walk-other" || r.other) && (r.mode != "walk-repeat" || r.repeated)
            && (r.mode != "walk-nested-prefix" || r.nestedPrefix) && r.single == (r.mode == "walk-single")
            && (r.mode == "walk-prefix" ? !r.resumed && !r.pinned && r.after + 1 == r.before : r.resumed && r.pinned && r.after == r.before);
    }

    // Keep the existing atomic fault hooks armed across many captures. Log on
    // the main thread only, even for a refusal decided by RecordPre.
    void AddRefusals()
    {
        string fault = c.Parameter("refusal", "target");
        string reason = fault switch
        {
            "target" => "lower target",
            "short" => "layer count",
            "omit" => "incomplete lower passes",
            _ => throw new ArgumentException(fault)
        };
        int warnings = 0, thread = Environment.CurrentManagedThreadId;
        string message = "";
        bool main = true;
        void Observe(string text, string stack, LogType type)
        {
            if (type != LogType.Warning || text == null || !text.Contains("Stacked rendering skipped for")) return;
            main &= thread == Environment.CurrentManagedThreadId;
            message = text;
            warnings++;
        }
        Atomic.Install();
        Atomic.cleanup = () => Application.logMessageReceivedThreaded -= Observe;
        Application.logMessageReceivedThreaded += Observe;
        void Phase(string stage, string injection, int frames, bool idle = false)
        {
            Add(new StackedStep
            {
                name = stage,
                band = idle ? s0 : s0 + 2,
                centre = idle ? Up(bug, -1) : Up(bug, 1),
                settle = frames,
                shot = false,
                pre = () => { Atomic.fault = injection; Atomic.stage = stage; },
                post = () =>
                {
                    if (stage == "idle" || stage == "reset")
                        Check(stage + " clears refusal streak", warnings == 0 && (int)AccessTools.Field(typeof(SW), "refusedFrames").GetValue(null) == 0);
                }
            });
        }
        Add(new StackedStep { name = "prime", band = s0 + 2, centre = Up(bug, 1), settle = 28, shot = false, pre = PrimeScope });
        Phase("brief", fault, 12);
        Phase("reset", null, 10);
        Phase("idle", null, 40, true);
        Phase("persistent", fault, 180);
        Phase("recovery", null, 12);
        Phase("cooldown", fault, 120);
        Phase("end", null, 20);
        Add(new StackedStep
        {
            name = "verify",
            band = s0 + 2,
            centre = Up(bug, 1),
            shot = false,
            pre = () => Atomic.stage = null,
            post = () =>
            {
                Atomic.Stop();
                var refused = Atomic.rows.Where(x => x.fault == fault).ToArray();
                string report = ABStacked.Report();
                Check("refused attempts reached the real stage", refused.Length >= 300 && refused.All(x => x.injections == 1
                    && x.redirects == 0 && x.composites == 0 && (fault == "target" ? x.skipped == 1 && x.targetMatched
                        : fault == "short" ? x.viewSkips == 1 : x.recordSkips == 1)), new { refused.Length, report });
                Check("one rate-limited main-thread warning", main && warnings == 1 && message.Contains(reason) && report.Contains(reason),
                    new { warnings, message, report });
                Check("healthy redirects resume without intervention", ABStacked.On && ABStacked.PassFailures == 0
                    && Atomic.rows.Count(x => x.stage == "end" && x.redirects == 1 && x.composites == 1) >= 15);
            }
        });
    }


    void AddAtomic()
    {
        c.Event("atomic-scope", new { evidenceLevel = "direct-api", faultInjection = true });
        Atomic.Install();
        StackedDraws.Install();
        IntVec3 v = Up(bug, 1);
        Material Marker(Color color) => MaterialPool.MatFrom(BaseContent.WhiteTex, ShaderDatabase.Transparent, color, 3000);
        var magenta = Marker(Color.magenta); var cyan = Marker(Color.cyan);
        var green = Marker(Color.green); var red = Marker(Color.red);
        var white = Marker(Color.white); var yellow = Marker(Color.yellow);
        var grab = new Material(DefDatabase<ShaderDef>.GetNamed("StackedGrab1").Shader);
        var def = m.generatorDef;
        bool oldWorld = def.renderWorld, oldDim = ABMod.Settings.depthFalloff, oldShadow = ABStacked.DropShadow;
        Atomic.cleanup = () =>
        {
            def.renderWorld = oldWorld;
            ABMod.Settings.depthFalloff = oldDim;
            ABStacked.DropShadow = oldShadow;
            UnityEngine.Object.Destroy(grab);
        };

        bool fresh = false, throwing = c.Parameter("atomicThrow", "0") == "1";
        Material flag = white;
        void Draw(IntVec3 p, Material mat, float size) => Graphics.DrawMesh(MeshPool.plane10, Matrix4x4.TRS(
            p.ToVector3ShiftedWithAltitude(AltitudeLayer.MoteOverhead), Quaternion.identity, Vector3.one * size), mat, 0);
        void Markers()
        {
            Draw(Up(v, -2) + IntVec3.West * 3, fresh ? green : magenta, 3);
            Draw(Up(v, -1) + IntVec3.East * 3, fresh ? red : cyan, 3);
            // Small swatches on the viewed floor show the submitted colours even on fallback.
            Draw(v + IntVec3.South * 6 + IntVec3.West * 3, fresh ? green : magenta, 1.5f);
            Draw(v + IntVec3.South * 6 + IntVec3.East * 3, fresh ? red : cyan, 1.5f);
            Draw(v + IntVec3.South * 6, flag, 2);
            Draw(v + IntVec3.East * 3 + IntVec3.North, grab, .6f);
        }
        void Prime()
        {
            DimOff(true);
            Hour(12);
            LayWide(9, (o, k) => k == 0 || (k == 1 && o.x > 0) ? TerrainDefOf.Concrete :
                k == 2 && o.z < -3 ? TerrainDefOf.WoodPlankFloor : ABDefOf.AB_OpenAir);
            m.mapDrawer.RegenerateEverythingNow();
            StackedDraws.inDynamic = Markers;
        }

        // AdvanceNative runs after MapUpdate but before feature capture. For consecutive PNGs
        // request the current screenshot now and set the swatches for the next draw.
        var expected = new HashSet<string> { "map-leave" };
        void Step(string id, string fault = null, bool next = false, int settle = 8, Action pre = null)
        {
            expected.Add(id);
            Add(new StackedStep
            {
                name = id, band = s0 + 2, centre = v, size = 11f, settle = settle, shot = settle > 0,
                pre = () =>
                {
                    pre?.Invoke();
                    Atomic.stage = id;
                    Atomic.fault = fault;
                    fresh = next;
                    flag = fault == null ? white : yellow;
                    if (id == "before") flag = yellow;
                    if (id == "fault") flag = white;
                    if (settle == 0) ScreenCapture.CaptureScreenshot(Shot(id));
                }
            });
        }
        Step("prime", settle: 40, pre: Prime);
        Step("control", "control");
        Step("warm");
        Step("before", next: true, settle: 0);
        Step("fault", "target", true, 0);
        Step("next", next: true, settle: 0);
        Step("fresh", next: true);
        Step("record", "renderer");
        Step("record-back");
        Step("omitted", "omit", true);
        Step("omit-back", next: true);
        Step("partial", "item");
        Step("item-back");
        Step("short", "short", true);
        Step("short-back", next: true);
        Step("camera", "camera");
        Step("camera-back");
        Step("empty", "area", true);
        Step("empty-back", next: true);
        Step("held", "renderer");
        Step("held-back");
        Step("world", settle: 30, pre: () => def.renderWorld = true);
        Step("world-target", "target", true, 20);
        Step("world-record", "renderer", true, 20);
        Step("world-control", "control", true, 20);
        Step("inactive", "inactive", true, 0);
        Step("world-back", next: true, settle: 15);

        // Read adjacent PNGs at the original camera and size, once the writes have drained.
        Add(new StackedStep
        {
            name = "pixels", band = s0 + 2, centre = v, size = 11f, settle = 6, shot = false,
            pre = () => { Atomic.stage = null; def.renderWorld = oldWorld; },
            post = () =>
            {
                double[] At(StackedPixels.Image img, int x, int z) => Rgb(img,
                    StackedPixels.ScreenRect(v.x + x + .15f, v.z + z + .15f, v.x + x + .85f, v.z + z + .85f));
                var plain = StackedPixels.Load(Shot("control"));
                var sky = StackedPixels.Load(Shot("world-control"));
                foreach (string id in new[] { "before", "fault", "next", "record", "omitted", "partial", "camera", "empty", "world-target", "world-record" })
                {
                    var img = StackedPixels.Load(Shot(id));
                    var control = id.StartsWith("world") ? sky : plain;
                    bool healthy = id == "before" || id == "next";
                    var a = At(img, -3, 0); var b = At(img, 3, 0); var flagRgb = At(img, 0, -6);
                    bool Same(double[] x, double[] y) => MaxDiff(x, y) <= 5;
                    bool correct = healthy
                        ? Same(a, At(img, -3, -6)) && Same(b, At(img, 3, -6))
                        : Same(a, At(control, -3, 0)) && Same(b, At(control, 3, 0));
                    if (id == "before" || id == "fault" || id == "next")
                    {
                        correct &= Same(At(img, -3, -6), id == "before" ? new double[] { 255, 0, 255 } : new double[] { 0, 255, 0 })
                            && Same(At(img, 3, -6), id == "before" ? new double[] { 0, 255, 255 } : new double[] { 255, 0, 0 })
                            && flagRgb[2] == (healthy ? 255 : 0);
                    }
                    Check("atomic pixels " + id, correct, new { a, b, flagRgb });
                }
                Atomic.clip = true;
            }
        });
        Step("clip", "clip", false, 0, () => Atomic.clip = false);
        Step("clip-back");
        if (throwing)
        {
            Step("exception", "throw", next: true, settle: 0);
            Step("exception-back", next: true);
            Step("refresh", next: true, settle: 0, pre: () => SW.DropKept("atomic-test-refresh"));
            Step("kept-throw", "kept", false, 0);
            Step("kept-back");
        }
        Step("resize", "target", true, 35, () => Screen.SetResolution(1600, 1000, FullScreenMode.Windowed));
        Step("resize-back", next: true);
        Add(new StackedStep
        {
            name = "other-map", band = -1, settle = 20, shot = false,
            pre = () =>
            {
                // The outgoing map has already issued this frame's quads.
                Atomic.stage = "map-leave";
                Atomic.fault = "target";
                StackedDraws.inDynamic = null;
                c.ReleaseForNativeTransition();
                Current.Game.CurrentMap = StackedFixture.Other;
            },
            post = () =>
            {
                Atomic.stage = null;
                Check("atomic other map released images", Find.CurrentMap == StackedFixture.Other && ABStacked.LiveImages == 0);
                Current.Game.CurrentMap = m;
                c.AcquireNativeMap();
                c.ConfigureEnvironment(new EnvironmentPolicy { Weather = "Clear", Storyteller = false, RandomDiseases = false, RandomMentalStates = false, SuppressWildlife = true });
                StackedDraws.inDynamic = Markers;
            }
        });
        Step("map-return", "target", false, 25);
        Step("map-back");
        Add(new StackedStep
        {
            name = "drain", band = s0, centre = Up(v, -2), size = 11f, settle = 30, shot = false,
            pre = () => { Atomic.stage = null; StackedDraws.inDynamic = null; SW.DropKept("atomic-test-drain"); },
            post = () =>
            {
                var rows = Atomic.rows;
                foreach (var row in rows) c.Event("atomic-frame", row.Data);
                Check("atomic captured every stage", expected.SetEquals(rows.Select(r => r.stage)),
                    new { missing = expected.Except(rows.Select(r => r.stage)).ToArray() });
                foreach (var group in rows.GroupBy(r => r.stage))
                {
                    var first = group.First();
                    string fault = first.fault;
                    bool missing = fault == "target" || fault == "throw", inactive = fault == "inactive";
                    bool reject = fault == "renderer" || fault == "area" || fault == "omit";
                    int commit = fault == null || fault == "clip" ? 1 : 0;
                    int passes = missing || fault == "kept" || fault == "camera" ? 0 : fault == "clip" ? 1 : 2;
                    int draws = fault == "omit" ? 0 : reject ? 1 : passes;
                    var seen = group.Where(r => r.recorded == 1).ToArray();
                    bool Valid(Atomic.Row r) => r.refs == 2 && r.injections == (fault == null || fault == "control" ? 0 : 1) &&
                        r.passes == passes && r.draws == draws && (!missing || (r.targetMatched && r.partial == 1)) &&
                        r.redirects == commit && r.composites == commit && r.grabs == commit &&
                        r.scene == (inactive ? 0 : 1) && (inactive ? !r.view : r.restored && (commit == 1 || r.original)) &&
                        r.skipped == (passes == 0 ? 1 : 0) && r.viewSkips == (fault == "control" || commit == 1 || reject ? 0 : 1) &&
                        r.recordSkips == (reject ? 1 : 0) && (!reject || !string.IsNullOrEmpty(r.reason)) &&
                        (fault != "item" || r.abortedItems == 1);
                    var bad = seen.FirstOrDefault(r => !Valid(r));
                    Check("atomic frame " + first.stage, seen.Length > 0 && bad == null,
                        new { sample = (bad ?? first).Data, count = seen.Length });
                }
                Atomic.Row Only(string id) => rows.Single(r => r.stage == id);
                Check("atomic adjacent PNGs", Only("before").frame + 1 == Only("fault").frame && Only("fault").frame + 1 == Only("next").frame &&
                    Only("before").unity + 1 == Only("fault").unity && Only("fault").unity + 1 == Only("next").unity);
                Check("atomic later capture during recording fault", rows.Any(r => r.stage == "held" && r.overlap));
                Check("atomic backdrop active", rows.Any(r => r.stage == "world-target" && r.backdrop) && rows.Any(r => r.stage == "world-record" && r.backdrop));
                Check("atomic fault on outgoing map", rows.Any(r => r.stage == "map-leave" && r.injections == 1));
                Check("atomic new targets during fault", rows.Any(r => r.stage == "resize" && r.width == 1600 && r.recorded == 1));
                foreach (string id in expected.Where(s => s == "next" || s.EndsWith("-back")))
                {
                    int i = rows.FindIndex(r => r.stage == id);
                    Check("atomic first healthy capture " + id, i > 0 && rows[i].composites == 1 && rows[i - 1].injections == 1 &&
                        rows[i - 1].frame + 1 == rows[i].frame);
                }
                bool expectKept = c.Parameter("keep", "1") != "0";
                Check("atomic retirement", rows.All(r => r.retired == 1 && r.empty && r.viewRetired == (r.view ? 1 : 0))
                    && Atomic.images.Count >= 4 && Atomic.images.All(im => im.refs == 0)
                    && (Atomic.sets.Count > 0) == expectKept && Atomic.Held == 0 && SW.KeptSetsAlive == 0,
                    new { images = Atomic.images.Count, sets = Atomic.sets.Count, expectKept, Atomic.Held, SW.KeptSetsAlive });
                int errors = rows.Count(r => r.fault == "throw" || r.fault == "kept");
                if (throwing)
                {
                    Check("atomic kept build exception", Only("kept-throw").partial == 2 && SW.LastError.Contains("atomic test kept item creation failure"));
                }
                Check("atomic exception accounting and guard", ABStacked.On && ABStacked.PassFailures == errors &&
                    (throwing ? errors > 1 && SW.LastError.Contains("atomic test") : string.IsNullOrEmpty(SW.LastError)),
                    new { ABStacked.On, errors, ABStacked.PassFailures, SW.LastError });
                Atomic.Stop();
            }
        });
    }

    static readonly HashSet<string> StandaloneSets = new HashSet<string>(StringComparer.Ordinal)
    {
        "reference", "perf", "scope", "persist", "refusals", "atomic", "camera", "sunseam", "scenestorage", "shade-stop", "view-setup-stop", "treeshadow", "offfloor"
    };

    static readonly HashSet<string> CombinedSets = new HashSet<string>(StringComparer.Ordinal)
    {
        "check", "hidden", "bugs", "edits", "keep", "soak", "inst", "weather",
        "shadows", "switch", "life", "interact", "glow", "paint", "colour", "settings",
        "oldsettings", "rim", "outer", "shadowfar", "brackets", "uimarks", "uiseam", "uilayers",
        "water", "corners", "media", "light", "review", "deep", "bake", "grabs",
        "overlap", "frames", "resize", "lowergrabs", "invis", "postfx", "probe", "stale", "away",
        "order", "cache", "cull",
    };

    static HashSet<string> ParseSets(string requested)
    {
        var selected = new HashSet<string>(StringComparer.Ordinal);
        foreach (string group in requested.Split(','))
        {
            if (!StandaloneSets.Contains(group) && !CombinedSets.Contains(group))
                throw new ArgumentException("Unknown stacked-render set: '" + group + "'");
            if (!selected.Add(group))
                throw new ArgumentException("Duplicate stacked-render set: " + group);
        }
        if (selected.Count > 1)
            foreach (string group in selected)
                if (StandaloneSets.Contains(group))
                    throw new ArgumentException("Run " + group + " alone");
        return selected;
    }

    HashSet<string> selectedSets;
    bool previousPauseOnLoad;
    Action restoreShadowFarPrefix;

    public override void Setup(Context c)
    {
        var selected = ParseSets(c.Parameter("set", "check"));
        this.c = c;
        selectedSets = selected;
        previousPauseOnLoad = Prefs.PauseOnLoad;
        Prefs.PauseOnLoad = false;
        // Seam fixtures choose their own sites.
        if (selected.Count == 1 && (selected.Contains("uiseam") || selected.Contains("sunseam") || selected.Contains("treeshadow") || selected.Contains("offfloor"))) Bands(); else FindSites();
        var manifest = new Dictionary<string, string[]>();
        void AddGroup(string group, Action add)
        {
            if (!selected.Contains(group)) return;
            int first = steps.Count;
            add();
            if (steps.Count == first)
                throw new InvalidOperationException("No stacked-render steps for " + group);
            manifest.Add(group, steps.Skip(first).Select(step => step.name).ToArray());
        }

        AddGroup("reference", AddReference);
        AddGroup("perf", AddPerf);
        if (!selected.Contains("reference") && !selected.Contains("perf")) Rendering(true);
        if (c.Parameter("keep", "1") == "0") { previousKeep = SW.Keep; SW.Keep = false; }
        if (c.Parameter("shade", "1") == "0") ABStacked.DropShadow = false;
        if (c.Parameter("nosunpatch", "0") == "1")
        {
            // Shows the shadow-rect checks fail without the fix.
            MethodInfo rect = AccessTools.Method(AccessTools.TypeByName("Verse.SectionLayer_SunShadows"), "GetSunShadowsViewRect");
            new Harmony("aasb.stacked-render.nosunpatch").Unpatch(rect, HarmonyPatchType.Prefix, "astryl.asabovesobelow");
            c.Event("nosunpatch", new { left = Harmony.GetPatchInfo(rect)?.Prefixes.Select(x => x.owner).ToArray() });
        }

        AddGroup("scope", () => AddScope(false));
        AddGroup("persist", () => AddScope(true));
        AddGroup("refusals", AddRefusals);
        AddGroup("atomic", AddAtomic);
        AddGroup("scenestorage", AddSceneStorage);
        AddGroup("camera", AddCamera);
        AddGroup("shade-stop", AddShadeStop);
        AddGroup("view-setup-stop", AddViewSetupStop);
        AddGroup("check", AddCheck);
        AddGroup("hidden", AddHidden);
        AddGroup("bugs", AddBugs);
        AddGroup("edits", AddEdits);
        AddGroup("keep", AddKeep);
        AddGroup("soak", AddSoak);
        AddGroup("inst", AddInstanced);
        AddGroup("weather", AddWeather);
        AddGroup("shadows", AddShadows);
        AddGroup("switch", AddSwitch);
        AddGroup("life", AddLife);
        AddGroup("interact", AddInteract);
        AddGroup("glow", AddGlow);
        AddGroup("paint", AddPaint);
        AddGroup("colour", AddColour);
        AddGroup("settings", AddSettingsSave);
        AddGroup("oldsettings", AddOldSettings);
        AddGroup("rim", AddRim);
        AddGroup("outer", AddOuter);
        AddGroup("shadowfar", AddShadowFar);
        AddGroup("sunseam", AddSunSeam);
        AddGroup("treeshadow", AddTreeShadow);
        AddGroup("brackets", AddBrackets);
        AddGroup("uimarks", AddUiMarks);
        AddGroup("uiseam", AddUiSeam);
        AddGroup("offfloor", AddOffFloor);
        AddGroup("uilayers", AddUiLayers);
        AddGroup("water", AddWater);
        AddGroup("corners", AddCorners);
        AddGroup("media", AddMedia);
        AddGroup("light", AddLight);
        AddGroup("review", AddReview);
        AddGroup("deep", AddDeepReview);
        AddGroup("bake", AddBake);
        AddGroup("grabs", AddGrabs);
        AddGroup("overlap", AddOverlap);
        AddGroup("frames", AddFrames);
        AddGroup("resize", AddResize);
        AddGroup("lowergrabs", AddLowerGrabs);
        AddGroup("invis", AddRealInvisible);
        AddGroup("postfx", AddPostFx);
        AddGroup("probe", AddProbe);
        AddGroup("stale", AddStale);
        AddGroup("away", AddAway);
        AddGroup("order", AddOrder);
        AddGroup("cache", AddCache);
        AddGroup("cull", AddCull);
        if (manifest.Count != selected.Count)
            throw new InvalidOperationException("Incomplete stacked-render step manifest");
        c.Event("step-groups", manifest);
        c.Event("steps", steps.Select(s => s.name).ToArray());
        Screen.SetResolution(int.Parse(c.Parameter("screenW", "1920")), int.Parse(c.Parameter("screenH", "1200")), FullScreenMode.Windowed);
        Hour(12);
        if (!selected.Contains("weather") && !selected.Contains("switch"))
        {
            // Rain or fog would move between screenshots.
            m.weatherManager.curWeather = WeatherDefOf.Clear;
            m.weatherManager.lastWeather = WeatherDefOf.Clear;
        }
    }

    public override bool AdvanceNative(Context c)
    {
        try { Reference.Callback(); }
        catch (Reference.Abort)
        {
            verifyAbort = Reference.BeforeAbort(this);
            Teardown(c);
            Check("mid-block abort restored", Reference.Clean && SW.Keep && Reference.SpeedRestored);
            index++; phase = 0;
            return false;
        }
        // Keep the time of day still: lighting and sun shadows must not move between screenshots.
        if (tickAbs != 0) Find.TickManager.gameStartAbsTick += (int)(tickAbs - Find.TickManager.TicksAbs);
        if (index >= steps.Count) return true;
        StackedStep s = steps[index];
        if (phase == 0)
        {
            ((UIRoot_Play)Find.UIRoot).screenshotMode.Active = !s.ui;
            s.pre?.Invoke();
            if (s.band >= 0 && Find.CurrentMap == m) ABBandView.SetBand(m, s.band, false);
            frame = 0; sampled = 0; phase = 1;
        }
        if (Find.CurrentMap == m && s.band >= 0) Find.CameraDriver.SetRootPosAndSize(s.centre.ToVector3Shifted(), s.size);
        s.each?.Invoke();
        if (phase == 1)
        {
            frame++;
            if (frame == 1) stepStartedAt = Time.realtimeSinceStartupAsDouble;
            if (frame <= s.settle && (s.until == null || !s.until())) return false;
            if (s.ready != null && !s.ready())
            {
                if (Time.realtimeSinceStartupAsDouble - stepStartedAt < ReadySeconds) return false;
                Check("step " + s.name + " was ready for its shot", false, new { tick = Find.TickManager.TicksGame });
            }
            if (s.sample > 0 && sampled < s.sample) { sampled++; return false; }
            if (s.shot)
            {
                s.beforeShot?.Invoke();
                writing = Shot(s.name);
                if (File.Exists(writing)) File.Delete(writing);
                ScreenCapture.CaptureScreenshot(writing);
                shotAskedAt = Time.realtimeSinceStartupAsDouble;
                shotAskedFrame = Time.frameCount;
                c.Event("shot", new { s.name, band = s.band, centre = s.centre.ToString(), s.size, stacked = ABStacked.On, report = ABStacked.Report() });
                phase = 2;
                return false;
            }
            phase = 3;
        }
        if (phase == 2)
        {
            if (!StackedPixels.Written(writing))
            {
                if (Time.realtimeSinceStartupAsDouble - shotAskedAt < StackedPixels.WriteSeconds) return false;
                missingShots.Add(s.name);
            }
            phase = 3;
        }
        if (phase == 3)
        {
            try
            {
                if (s.check != null) s.check(s.shot ? StackedPixels.Load(Shot(s.name)) : null);
                s.post?.Invoke();
            }
            catch (Exception e)
            {
                Check("step " + s.name + " ran", false, e.ToString());
            }
            index++; phase = 0;
        }
        return false;
    }

    public override void Assert(Context c)
    {
        c.Check("all steps ran", steps.Count > 0 && index >= steps.Count, new { index, of = steps.Count });
        c.Check("every screenshot was written", missingShots.Count == 0, new { missing = missingShots });
        foreach (var k in checks) c.Check(k.label, k.pass, k.data);
        resetsBefore = KeptResets();
        mainThread = Environment.CurrentManagedThreadId;
    }

    bool reloadAsked;
    long resetsBefore;
    int mainThread;
    // Read by name, so the same tests build against the assembly before these counters existed.
    static long KeptResets() => AccessTools.Field(typeof(ABStackedWaylith), "KeptResets")?.GetValue(null) is long n ? n : -1;
    static int ResetAsk() => AccessTools.Field(typeof(ABStackedWaylith), "ResetAskThread")?.GetValue(null) is int n ? n : -1;
    static int ResetTake() => AccessTools.Field(typeof(ABStackedWaylith), "ResetTakeThread")?.GetValue(null) is int n ? n : -1;

    /// <summary>After the harness's real save and load: the load's reset reached the kept items, asked
    /// from wherever FinalizeInit ran and taken on the main thread.</summary>
    public override void AfterReload(Context c)
    {
        if (selectedSets?.Contains("atomic") == true)
            c.Check("atomic payloads retired before reload", Atomic.rows.Count > 0 && Atomic.rows.All(x => x.retired == 1 && x.empty));
        if (!reloadAsked) return;
        c.Event("reload-reset", new { resets = KeptResets() - resetsBefore, ask = ResetAsk(), take = ResetTake(), main = mainThread });
        c.Check("away: the real save load reaches the kept-item reset, taken on the main thread",
            KeptResets() > resetsBefore && ResetTake() == mainThread,
            new { resets = KeptResets() - resetsBefore, ask = ResetAsk(), take = ResetTake(), main = mainThread });
    }

    public override void Teardown(Context c)
    {
        if (selectedSets == null) return;
        restoreShadowFarPrefix?.Invoke();
        if (selectedSets.Contains("scenestorage")) SceneStorageProbe.Stop();
        if (selectedSets.Contains("shade-stop")) ShadeStopObserver.UnpatchAll(ShadeStopObserver.Id);
        if (selectedSets.Contains("view-setup-stop")) ViewSetupFault.Hooks.UnpatchAll(ViewSetupFault.Hooks.Id);
        if (selectedSets.Contains("reference")) Reference.Stop();
        restorePerf?.Invoke();
        if (selectedSets.Contains("scope") || selectedSets.Contains("persist")) ScopeProbe.Stop();
        if (selectedSets.Contains("uilayers"))
        {
            StackedUiGates.Uninstall();
            StackedLayerDraws.Uninstall();
        }
        StackedDraws.Stop();
        StackedTiming.Stop();
        if (previousKeep.HasValue) SW.Keep = previousKeep.Value;
        if (selectedSets.Contains("atomic") || selectedSets.Contains("refusals")) Atomic.Stop();
        Prefs.PauseOnLoad = previousPauseOnLoad;
        if (Find.UIRoot is UIRoot_Play play) play.screenshotMode.Active = false;
        var isolatedOwners = new HashSet<string>(StringComparer.Ordinal)
        {
            "aasb.stacked-render.scope", "aasb.stacked-render.atomic", "aasb.stacked-render.draws",
            "aasb.stacked-render.timing", StackedUiGates.HarmonyId, StackedLayerDraws.HarmonyId, SceneStorageProbe.HarmonyId
        };
        var remaining = Harmony.GetAllPatchedMethods()
            .SelectMany(method => Harmony.GetPatchInfo(method).Owners)
            .Where(isolatedOwners.Contains).Distinct().OrderBy(owner => owner).ToArray();
        c.Event("dispatch-teardown", new { remaining });
        c.Check("dispatch capture and UI hooks removed", remaining.Length == 0);
    }

    // ---- check -------------------------------------------------------------------------------------------

    void AddCheck()
    {
        bool expectFail = c.Parameter("expectCheck", "pass") == "fail";
        Dialog_MessageBox notice = null;
        Add(new StackedStep
        {
            name = "check-up" + ups, band = s0 + ups, centre = Up(at, ups), size = 13f, settle = 40, ui = true,
            check = img =>
            {
                bool ok = ABStackedWaylith.Missing != null && ABStackedWaylith.Missing.Count == 0;
                var fr = Waylith.EngineApplication.Instance?.FrameRenderer;
                var features = fr == null ? new string[0] : Enumerable.Range(0, fr.GetFeatureCount()).Select(i => fr.GetFeatureAt(i).GetType().FullName).ToArray();
                int ours = Array.FindIndex(features, f => f.Contains("ABStackedWaylith"));
                int host = Array.FindIndex(features, f => f.EndsWith("MapRenderFeature"));
                var windows = Find.WindowStack.Windows.Select(w => w.GetType().Name).ToArray();
                c.Event("waylith-check", new { ok, build = ABStackedWaylith.CheckedBuild, game = VersionControl.CurrentVersionStringWithRev,
                    missing = ABStackedWaylith.Missing, error = ABStackedWaylith.LastError, features, windows, report = ABStacked.Report() });
                if (!expectFail)
                {
                    Check("the renderer check passes", ok, ABStackedWaylith.Missing);
                    string owner = typeof(ABStackedWaylith).FullName + "+";
                    Check("exactly one lower and one view feature surround the host map",
                        SW.Installed && host > 0 && host + 1 < features.Length &&
                        features[host - 1] == owner + "Feature" && features[host + 1] == owner + "ViewFeature" &&
                        features.Count(f => f.StartsWith(owner, StringComparison.Ordinal)) == 2, features);
                    Check("lower floors were drawn", ABStacked.LastFloors > 0 && ABStackedWaylith.Items > 0, ABStacked.Report());
                }
                else
                {
                    Check("the renderer check fails on this build", !ok && ABStackedWaylith.Missing != null && ABStackedWaylith.Missing.Count > 0, ABStackedWaylith.Missing);
                    string reason = c.Parameter("expectReason");
                    Type noticeType = AccessTools.Inner(typeof(SW), "RendererNotice");
                    var found = Find.WindowStack.Windows.OfType<Dialog_MessageBox>()
                        .Where(w => w.GetType() == noticeType && !string.IsNullOrWhiteSpace(reason) &&
                            w.text.ToString().IndexOf(reason, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                    if (found.Count == 1 && SW.Missing?.Any(x =>
                        x.IndexOf(reason, StringComparison.OrdinalIgnoreCase) >= 0) == true) notice = found[0];
                    Check("the player is told why setup failed", notice != null, new { reason, windows });
                    Check("no feature was installed and nothing below was drawn", ours < 0 && !SW.Installed && SW.ViewSlots == 0 && ABStacked.LastFloors == 0, ABStacked.Report());
                }
            },
        });
        Add(new StackedStep
        {
            name = "check-closed", band = s0 + ups, centre = Up(at, ups), size = 13f, settle = 20,
            pre = () => notice?.Close(),
        });
    }

    const string ShadeStopCause = "stacked test stopped with prebuilt shade";
    static readonly Harmony ShadeStopObserver = new("aasb.stacked-render.shade-stop");
    static int shadeStopErrors;

    static bool ObserveShadeStop(string __0)
    {
        if (!__0.Contains(ShadeStopCause, StringComparison.Ordinal)) return true;
        shadeStopErrors++;
        Console.WriteLine(__0);
        return false; // The case checks this injected error explicitly.
    }

    void AddShadeStop()
    {
        bool guard = c.Parameter("shadeStop", "terminal") == "guard";
        var focus = Up(Up(bug, -1), 1);
        RectInt edge = default, far = default, solid = default;
        StackedPixels.Image healthy = null, fallback = null;
        int redirects = 0;
        int noticeClosedAt = -3;
        var noticeType = AccessTools.Inner(typeof(SW), "RendererNotice")
            ?? throw new InvalidOperationException("RendererNotice type missing");
        void CheckClear(string stage)
        {
            float sx = UI.screenWidth / (float)Screen.width, sy = UI.screenHeight / (float)Screen.height;
            bool IntersectsSample(Window window, IntVec3 cell)
            {
                RectInt area = StackedPixels.Cells(CellRect.SingleCell(cell), .28f);
                var guiRect = new Rect(area.xMin * sx, UI.screenHeight - area.yMax * sy,
                    area.width * sx, area.height * sy);
                return window.windowRect.Overlaps(guiRect);
            }
            var blockers = Find.WindowStack.Windows.Where(w => w.GetType() == noticeType ||
                w.layer == WindowLayer.Dialog || w.absorbInputAroundWindow ||
                (w.drawInScreenshotMode && (IntersectsSample(w, focus) ||
                    IntersectsSample(w, focus + new IntVec3(3, 0, 0)) ||
                    IntersectsSample(w, focus - new IntVec3(2, 0, 0)))))
                .Select(w => w.GetType().Name).ToArray();
            int clearFrames = Time.frameCount - noticeClosedAt;
            Check("unobstructed shade " + stage, blockers.Length == 0 && clearFrames > 1, new { blockers, clearFrames });
        }
        foreach (string phase in guard ? new[] { "healthy", "fallback", "rebuilt", "rearmed" }
                                       : new[] { "healthy", "fallback", "rebuilt" })
        {
            Add(new StackedStep
            {
                name = "shade-stop-" + phase, band = s0 + 1, centre = focus, size = 11f, settle = 25,
                pre = () =>
                {
                    switch (phase)
                    {
                        case "healthy":
                            Hour(12);
                            ABMod.Settings.depthFalloff = false;
                            ABStacked.DropShadow = true;
                            Lay((offset, level) => level == 0 || (level == 1 && offset.x < 0)
                                ? TerrainDefOf.Concrete : ABDefOf.AB_OpenAir);
                            m.mapDrawer.RegenerateEverythingNow();
                            break;
                        case "fallback":
                            shadeStopErrors = 0;
                            ShadeStopObserver.Patch(AccessTools.DeclaredMethod(typeof(Log), nameof(Log.Error), new[] { typeof(string) }),
                                prefix: new HarmonyMethod(typeof(StackedRender), nameof(ObserveShadeStop)));
                            if (guard)
                                ABGuard.Disable(ABGuard.Rendering, new InvalidOperationException(ShadeStopCause), "shade test");
                            else
                            {
                                var view = ViewState() ?? throw new InvalidOperationException("Expected a live viewed feature");
                                AccessTools.Field(view.GetType(), "stopped").SetValue(view, ShadeStopCause);
                            }
                            break;
                        case "rebuilt":
                            m.mapDrawer.RegenerateEverythingNow();
                            break;
                        case "rearmed":
                            ABGuard.ReArm(ABGuard.Rendering);
                            break;
                    }
                },
                each = () =>
                {
                    var notice = Find.WindowStack.Windows.FirstOrDefault(w => w.GetType() == noticeType);
                    if (notice == null) return;
                    notice.Close();
                    noticeClosedAt = Time.frameCount;
                },
                beforeShot = () => CheckClear(phase + " capture"),
                check = image =>
                {
                    CheckClear(phase + " comparison");
                    if (phase == "healthy")
                    {
                        healthy = image;
                        redirects = SW.RedirectedFrames;
                        edge = StackedPixels.Cells(CellRect.SingleCell(focus), .28f);
                        far = StackedPixels.Cells(CellRect.SingleCell(focus + new IntVec3(3, 0, 0)), .28f);
                        solid = StackedPixels.Cells(CellRect.SingleCell(focus - new IntVec3(2, 0, 0)), .28f);
                        double edgeLuma = StackedPixels.LumaMean(image, edge), farLuma = StackedPixels.LumaMean(image, far);
                        Check("healthy view draws a shadow at the edge",
                            redirects > 0 && ABStacked.LastFloors > 0 && edgeLuma + 5 < farLuma, new { redirects, edgeLuma, farLuma });
                        return;
                    }
                    if (phase == "rearmed")
                    {
                        Check("re-arm restores lower floors and shade", ABStacked.On && ABStacked.LastFloors > 0 &&
                            SW.RedirectedFrames > redirects + 2 && StackedPixels.Diff(healthy, image, edge, 0, out int count, out _) == 0 &&
                            count > 0);
                        return;
                    }
                    Check("ordinary drawing " + phase, ABStacked.On != guard && SW.Check() == guard &&
                        ABStacked.LastFloors == 0 && SW.RedirectedFrames <= redirects + 2,
                        new { ABStacked.On, ABStacked.LastFloors, SW.RedirectedFrames, redirects });
                    double solidReference = StackedPixels.LumaMean(healthy, solid);
                    double currentSolid = StackedPixels.LumaMean(image, solid);
                    double ordinaryOpen = StackedPixels.LumaMean(image, far);
                    Check("ordinary fallback retains the exposed solid control " + phase,
                        solidReference > 0 && currentSolid > ordinaryOpen + 25 &&
                        Math.Abs(currentSolid - solidReference) <= 2,
                        new { solidReference, currentSolid, ordinaryOpen });
                    double unshadedEdge = StackedPixels.LumaMean(image, edge), unshadedFar = StackedPixels.LumaMean(image, far);
                    Check("ordinary edge is unshaded " + phase,
                        unshadedEdge >= 0 && unshadedFar >= 0 && Math.Abs(unshadedEdge - unshadedFar) <= 2,
                        new { unshadedEdge, unshadedFar });
                    if (phase == "fallback")
                    {
                        fallback = image;
                        Check("one injected stop diagnostic", shadeStopErrors == 1, shadeStopErrors);
                        return;
                    }
                    int dEdge = StackedPixels.Diff(fallback, image, edge, 0, out int nEdge, out _);
                    int dFar = StackedPixels.Diff(fallback, image, far, 0, out int nFar, out _);
                    int dSolid = StackedPixels.Diff(fallback, image, solid, 0, out int nSolid, out _);
                    Check("ordinary shade is identical before and after regeneration",
                        nEdge > 0 && nFar > 0 && nSolid > 0 && dEdge == 0 && dFar == 0 && dSolid == 0,
                        new { dEdge, nEdge, dFar, nFar, dSolid, nSolid, beforeEdge = StackedPixels.LumaMean(fallback, edge),
                            afterEdge = StackedPixels.LumaMean(image, edge) });
                },
            });
        }
    }

    sealed class ViewSetupFault : Exception
    {
        public static readonly Harmony Hooks = new("aasb.stacked-render.view-setup-stop");
        const string Cause = "view setup test stopped before depth allocation";
        public static string Formatter;
        public static int Entries, Faults, Formats, Logs;
        public static bool FormatRefused, CleanupRefused;
        public static W.RenderTexture[] Targets;
        public static readonly Dictionary<W.RenderTexture, int> Releases = new();

        public override string ToString()
        {
            Formats++;
            if (Formatter == "null") return null;
            if (Formatter == "throw") throw new InvalidOperationException("view setup test formatter threw");
            FormatRefused = Refused();
            return Cause;
        }

        public static bool Refused()
        {
            if (!SW.BeginComposite()) return true;
            SW.EndComposite();
            return false;
        }

        public static void Provision(object __instance)
        {
            if (!Equals(AccessTools.Field(__instance.GetType(), "name").GetValue(__instance), "ABStackedViewed")) return;
            if (++Entries > 1) throw new InvalidOperationException(Cause);
        }

        public static W.RenderTexture[] Slots()
        {
            object view = ViewState();
            object group = AccessTools.Field(view.GetType(), "mine").GetValue(view);
            return group == null ? Array.Empty<W.RenderTexture>() :
                (W.RenderTexture[])AccessTools.Field(group.GetType(), "targets").GetValue(group);
        }

        public static void Allocate(W.RenderTexture __instance, string __0)
        {
            if (__0 != "ABStackedViewed0.Depth") return;
            if (AccessTools.Field(typeof(W.RenderTexture), "color").GetValue(__instance) == null)
                throw new InvalidOperationException("Expected the viewed color wrapper before the depth allocation");
            Faults++;
            Targets = Slots().Where(t => t != null).ToArray();
            throw new ViewSetupFault();
        }

        public static void Dispose(W.RenderTexture __instance)
        {
            if (Targets == null || !Targets.Contains(__instance)) return;
            Releases.TryGetValue(__instance, out int count);
            Releases[__instance] = count + 1;
            if (ReferenceEquals(Targets[0], __instance) && count == 0) CleanupRefused = Refused();
        }

        public static bool LogStop(string __0)
        {
            if (!__0.Contains(Cause, StringComparison.Ordinal) &&
                !__0.Contains(typeof(ViewSetupFault).FullName, StringComparison.Ordinal)) return true;
            Logs++;
            Console.WriteLine(__0);
            return false;
        }

        public static bool HasReason => SW.LastError?.Contains(Formatter == "reenter" ? Cause : typeof(ViewSetupFault).FullName,
            StringComparison.Ordinal) == true;
        public static int SetupCharges => (int)AccessTools.Field(typeof(ABStacked), "failedSetups").GetValue(null);
    }

    void AddViewSetupStop()
    {
        ViewSetupFault.Formatter = c.Parameter("viewFormatter", "reenter");
        if (ViewSetupFault.Formatter is not ("reenter" or "null" or "throw"))
            throw new ArgumentException("Unknown viewFormatter");
        var probe = typeof(ViewSetupFault);
        var hooks = ViewSetupFault.Hooks;
        var noticeType = AccessTools.Inner(typeof(SW), "RendererNotice");
        Add(new StackedStep
        {
            name = "view-setup-stop", shot = false,
            pre = () =>
            {
                if (!SW.Ensure() || ViewSetupFault.Slots().Length != 0)
                    throw new InvalidOperationException("Expected an installed viewed feature with unused slots");
                hooks.Patch(AccessTools.DeclaredMethod(typeof(RimWorldWaylith.Rendering.SceneColorTargets), "EnsureSized"),
                    prefix: new HarmonyMethod(probe, nameof(ViewSetupFault.Provision)));
                hooks.Patch(AccessTools.Method(typeof(W.RenderTexture), "Allocate"),
                    prefix: new HarmonyMethod(probe, nameof(ViewSetupFault.Allocate)));
                hooks.Patch(AccessTools.Method(typeof(W.RenderTexture), nameof(W.RenderTexture.Dispose)),
                    postfix: new HarmonyMethod(probe, nameof(ViewSetupFault.Dispose)));
                hooks.Patch(AccessTools.DeclaredMethod(typeof(Log), nameof(Log.Error), new[] { typeof(string) }),
                    prefix: new HarmonyMethod(probe, nameof(ViewSetupFault.LogStop)));
                Check("view request failed closed before re-arm", ViewSetupFault.Refused() && !SW.Ensure() && ViewSetupFault.SetupCharges == 0);
                AccessTools.Field(typeof(ABGuardSwitch), "on").SetValue(ABGuard.Rendering, false);
                ABGuard.ReArm(ABGuard.Rendering);
                Check("re-armed guard cannot reopen viewed setup", ABStacked.On && ViewSetupFault.Refused() && !SW.Ensure());
            },
            each = () => Find.WindowStack.Windows.FirstOrDefault(w => w.GetType() == noticeType)?.Close(),
            check = _ =>
            {
                int charges = ViewSetupFault.SetupCharges;
                Check("one provision and one diagnostic without charging retries",
                    ViewSetupFault.Entries == 1 && ViewSetupFault.Faults == 1 && ViewSetupFault.Formats == 1 &&
                    ViewSetupFault.Logs == 1 && ViewSetupFault.HasReason && charges == 0,
                    new { ViewSetupFault.Entries, ViewSetupFault.Faults, ViewSetupFault.Formats, ViewSetupFault.Logs, SW.LastError, charges });
                Check("cleanup and formatting cannot enter viewed setup",
                    ViewSetupFault.CleanupRefused && (ViewSetupFault.Formatter != "reenter" || ViewSetupFault.FormatRefused),
                    new { ViewSetupFault.CleanupRefused, ViewSetupFault.FormatRefused });
                Check("each reachable viewed slot released once", ViewSetupFault.Slots().Length == 0 &&
                    ViewSetupFault.Targets?.Length > 0 && ViewSetupFault.Targets.All(t =>
                        ViewSetupFault.Releases.TryGetValue(t, out int calls) && calls == 1 &&
                        (bool)AccessTools.Field(typeof(W.RenderTexture), "disposed").GetValue(t)));
            },
        });
    }

    // ---- hidden ------------------------------------------------------------------------------------------

    /// <summary>A change at the surface cell <paramref name="o"/> cells from the column centre.</summary>
    sealed class Change
    {
        public string name;
        public bool soil, needsBiotech;
        public Action<IntVec3> apply;
    }

    List<Change> Changes()
    {
        var paint = DefDatabase<ColorDef>.AllDefs.Where(d => d.colorType == ColorType.Structure).OrderBy(d => d.color.r - d.color.b).Last();
        return new List<Change>
        {
            new Change { name = "terrain", apply = x => m.terrainGrid.SetTerrain(x, TerrainDefOf.Concrete) },
            new Change { name = "paint", apply = x => m.terrainGrid.SetTerrainColor(x, paint) },
            new Change { name = "pollution", soil = true, needsBiotech = true, apply = x => m.pollutionGrid.SetPolluted(x, true, silent: true) },
            new Change { name = "building", apply = x => Spawn(m, DefDatabase<ThingDef>.GetNamedSilentFail("Stool") != null ? "Stool" : "PlantPot", x) },
            new Change { name = "wall", apply = x => Spawn(m, "Wall", x, ThingDefOf.Steel) },
            new Change { name = "item", apply = x => { Thing t = Spawn(m, "Steel", x); if (t != null) t.stackCount = 50; } },
            new Change { name = "snow", apply = x => m.snowGrid.SetDepth(x, 1f) },
            new Change { name = "water", apply = x => m.terrainGrid.SetTerrain(x, TerrainDefOf.WaterShallow) },
            new Change { name = "plant", soil = true, apply = x => { if (Spawn(m, "Plant_Grass", x) is Plant p) p.Growth = 1f; } },
            new Change { name = "pawn", apply = x => Colonist(x, true) },
        };
    }

    void AddHidden()
    {
        IntVec3 g = Up(bug, -1);
        IntVec3 hiddenCell = g + new IntVec3(-2, 0, 0), openCell = g + new IntVec3(2, 0, 0);
        // The solid half of +1 (column x offsets -4..0) and the cell under the opening.
        CellRect solidHalf(int k) => CellRect.FromLimits(bug.x - 4, bug.z - 4, bug.x, bug.z + 4).MovedBy(step.ToIntVec2 * (k - 1));
        CellRect openSpot(int k) => CellRect.CenteredOn(openCell, 1).MovedBy(step.ToIntVec2 * k);
        string kinds = c.Parameter("kinds", "");
        float hsize = float.Parse(c.Parameter("hsize", "11"), System.Globalization.CultureInfo.InvariantCulture);
        foreach (Change ch in Changes())
        {
            if (ch.needsBiotech && !ModsConfig.BiotechActive) continue;
            if (kinds.Length > 0 && !kinds.Split(',').Contains(ch.name)) continue;
            foreach (int k in new[] { 1, 3 })
            {
                if (k > ups) continue;
                Change cc = ch; int kk = k;
                string id = "hidden-" + ch.name + "-up" + k;
                StackedPixels.Image before = null, hiddenShot = null;
                Add(new StackedStep
                {
                    name = id + "-a", band = s0 + kk, centre = Up(bug, kk - 1), size = hsize, settle = 12,
                    pre = () =>
                    {
                        Lay((o, lvl) => lvl == 0 ? (cc.soil ? TerrainDefOf.Soil : TerrainDefOf.WoodPlankFloor)
                            : lvl == 1 ? (o.x <= 0 ? TerrainDefOf.WoodPlankFloor : ABDefOf.AB_OpenAir) : ABDefOf.AB_OpenAir);
                    },
                    check = img => before = img,
                });
                Add(new StackedStep
                {
                    name = id + "-b", band = s0 + kk, centre = Up(bug, kk - 1), size = hsize, settle = 12,
                    pre = () => cc.apply(hiddenCell),
                    check = img =>
                    {
                        hiddenShot = img;
                        int n = StackedPixels.Diff(before, img, StackedPixels.Cells(solidHalf(kk)), 2, out int total, out int exact);
                        c.Event("hidden-diff", new { id, under = "solid", changed = n, exact, total, kept = ABStackedWaylith.KeptSections });
                        Check(id + ": a change under the solid floor does not show", n == 0 && total > 0, new { changed = n, exact, total });
                        Check(id + ": the floor below was drawn from kept items", ABStackedWaylith.KeptSections > 0 && ABStackedWaylith.KeptUsed > 0 && ABStackedWaylith.KeepOff.Length == 0,
                            new { kept = ABStackedWaylith.KeptSections, used = ABStackedWaylith.KeptUsed, off = ABStackedWaylith.KeepOff });
                    },
                });
                Add(new StackedStep
                {
                    name = id + "-c", band = s0 + kk, centre = Up(bug, kk - 1), size = hsize, settle = 12,
                    pre = () => cc.apply(openCell),
                    check = img =>
                    {
                        int n = StackedPixels.Diff(hiddenShot, img, StackedPixels.Cells(openSpot(kk)), 2, out int total, out int exact);
                        c.Event("hidden-diff", new { id, under = "opening", changed = n, exact, total, kept = ABStackedWaylith.KeptSections });
                        if (c.Parameter("readback", "0") == "1")
                        {
                            RenderTexture rt = ABStacked.ImageOf(s0 + kk - 1);
                            var baker = UnityStubs.Rendering.CameraTextureRenderer.Current as RimWorldWaylith.Rendering.CameraTextureBaker;
                            if (rt != null && baker != null && baker.TryReadPixels(rt, out byte[] px))
                            {
                                var grey = new List<int>();
                                int minX = int.MaxValue, maxX = -1, minY = int.MaxValue, maxY = -1;
                                for (int y = 0; y < rt.height; y++)
                                    for (int x = 0; x < rt.width; x++)
                                    {
                                        int i = (y * rt.width + x) * 4;
                                        if (Math.Abs(px[i] - px[i + 2]) < 12 && px[i] > 70) { minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); minY = Math.Min(minY, y); maxY = Math.Max(maxY, y); }
                                    }
                                c.Event("readback", new { id, w = rt.width, h = rt.height, minX, maxX, minY, maxY });
                                using (var fs = File.Create(Shot(id + "-image").Replace(".png", ".ppm")))
                                {
                                    byte[] head = System.Text.Encoding.ASCII.GetBytes("P6\n" + rt.width + " " + rt.height + "\n255\n");
                                    fs.Write(head, 0, head.Length);
                                    byte[] rgb = new byte[rt.width * rt.height * 3];
                                    for (int i = 0, j = 0; i < px.Length; i += 4, j += 3) { rgb[j] = px[i]; rgb[j + 1] = px[i + 1]; rgb[j + 2] = px[i + 2]; }
                                    fs.Write(rgb, 0, rgb.Length);
                                }
                            }
                            else c.Event("readback", new { id, failed = true, rt = rt != null, baker = baker != null });
                        }
                        Check(id + ": the same change under the opening shows", n > 0, new { changed = n, total });
                    },
                });
            }
        }
    }

    // ---- bugs --------------------------------------------------------------------------------------------

    /// <summary>Writes the floor images of <paramref name="bands"/> next to the screenshots
    /// (diagnostics only; readback=1).</summary>
    void DumpImages(string id, IEnumerable<int> bands)
    {
        if (c.Parameter("readback", "0") != "1") return;
        var baker = UnityStubs.Rendering.CameraTextureRenderer.Current as RimWorldWaylith.Rendering.CameraTextureBaker;
        foreach (int band in bands)
        {
            RenderTexture rt = ABStacked.ImageOf(band);
            if (rt == null || baker == null || !baker.TryReadPixels(rt, out byte[] px)) continue;
            using (var fs = File.Create(Path.Combine(c.Output, id + "-img" + band + ".ppm")))
            {
                byte[] head = System.Text.Encoding.ASCII.GetBytes("P6\n" + rt.width + " " + rt.height + "\n255\n");
                fs.Write(head, 0, head.Length);
                byte[] rgb = new byte[rt.width * rt.height * 3];
                for (int i = 0, j = 0; i < px.Length; i += 4, j += 3) { rgb[j] = px[i]; rgb[j + 1] = px[i + 1]; rgb[j + 2] = px[i + 2]; }
                fs.Write(rgb, 0, rgb.Length);
            }
        }
    }

    /// <summary>One layout drawn in several states; every state must give the same image in
    /// <paramref name="area"/> as the first (or, with <paramref name="shows"/>, a different one).</summary>
    void Same(string id, int k, IntVec3 centre, float size, CellRect area, List<Action> states, bool shows = false)
    {
        StackedPixels.Image first = null;
        for (int i = 0; i < states.Count; i++)
        {
            int ii = i; Action st = states[i];
            Add(new StackedStep
            {
                name = id + "-" + i, band = s0 + k, centre = centre, size = size, settle = 240,
                pre = () => { st(); m.mapDrawer.RegenerateEverythingNow(); },
                check = img =>
                {
                    DumpImages(id + "-" + ii, Enumerable.Range(s0, k));
                    c.Event("bug-column", new { id, state = ii, column = Enumerable.Range(-1, ups + 1).Select(l => m.terrainGrid.TerrainAt(Up(bug, l)).defName
                        + (Up(bug, l).GetEdifice(m) is Building ed ? "+" + ed.def.defName : "") + (m.roofGrid.RoofAt(Up(bug, l)) is RoofDef rf ? "^" + rf.defName : "")).ToArray() });
                    if (ii == 0) { first = img; return; }
                    int n = StackedPixels.Diff(first, img, StackedPixels.Cells(area), 2, out int total, out int exact);
                    c.Event("bug-diff", new { id, state = ii, changed = n, exact, total, stacked = ABStacked.On });
                    if (shows) Check(id + ": state " + ii + " differs from state 0 from +" + k, n > total / 4 && total > 0, new { changed = n, exact, total });
                    else Check(id + ": state " + ii + " looks the same as state 0 from +" + k, n == 0 && total > 0, new { changed = n, exact, total });
                },
            });
        }
    }

    void AddBugs()
    {
        if (ups < 3) return;
        // Before #68 there is no thin rock rooftop terrain and the rock top is AB_MountainTop.
        TerrainDef thin = DefDatabase<TerrainDef>.GetNamedSilentFail("AB_ThinRockRooftop") ?? ABDefOf.AB_MountainTop, top = ABDefOf.AB_MountainTop, air = ABDefOf.AB_OpenAir, soil = TerrainDefOf.Soil;
        var paints = DefDatabase<ColorDef>.AllDefs.Where(d => d.colorType == ColorType.Structure).OrderBy(d => d.color.r - d.color.b).ToList();
        IntVec3 g = Up(bug, -1), one = bug, two = Up(bug, 1), three = Up(bug, 2);
        CellRect centreCell(int k) => CellRect.SingleCell(bug).MovedBy(step.ToIntVec2 * (k - 1));
        // (a) Paint under two stacked steel walls, the upper one under a thin rock roof, seen from +3.
        Action walls(int s) => () =>
        {
            Lay((o, lvl) => lvl == 0 ? soil : lvl == 2 ? (o.x <= 0 ? thin : air) : air);
            m.terrainGrid.SetTerrain(g, TerrainDefOf.WoodPlankFloor);
            GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.Steel), g, m);
            m.terrainGrid.SetTerrain(one, ABDefOf.AB_WallTop);
            GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.Steel), one, m);
            // A roof over +1 is +2's floor here: only the roofed states have one.
            if (s < 2) m.roofGrid.SetRoof(one, RoofDefOf.RoofRockThin);
            m.terrainGrid.SetTerrain(two, s >= 2 ? air : thin);
            m.terrainGrid.SetTerrainColor(g, s % 2 == 1 ? paints.Last() : paints.First());
            // Settle the wall tops now: left to the sync, +2 over the +1 wall comes out open air or
            // a wall top depending on the previous state, and the drop shadow differs with it.
            ABSkySync.SyncAbove(m, one);
            c.Event("walls-layout", new { s, two = m.terrainGrid.TerrainAt(two).defName, one = m.terrainGrid.TerrainAt(one).defName });
        };
        Same("bug-walls-roofed", 3, three, 11f, centreCell(3), new List<Action> { walls(0), walls(1) });
        // Opened above, the wall tops show the walls below; the paint stays under the bottom wall.
        Same("bug-walls-open", 3, three, 11f, centreCell(3), new List<Action> { walls(2), walls(3) });
        if (c.Parameter("bugviews", "0") == "1")
            for (int lv = 0; lv <= 2; lv++)
                Same("diag-walls-open-" + lv, lv, Up(bug, lv - 1), 11f, centreCell(lv), new List<Action> { walls(2), walls(3) });
        // (b) Water under a thin rock rooftop with an eroded edge, seen from +2: hidden while the rooftop is whole.
        Action water(int s) => () => Lay((o, lvl) => lvl == 0 ? (o == IntVec3.Zero && s != 1 ? TerrainDefOf.WaterDeep : soil)
            : lvl == 1 ? (o.x > 0 || (s == 2 && o == IntVec3.Zero) ? air : thin) : air);
        Same("bug-water", 2, two, 11f, centreCell(2), new List<Action> { water(1), water(0) });
        if (c.Parameter("bugviews", "0") == "1")
            Same("diag-water-1", 1, one, 11f, centreCell(1), new List<Action> { water(1), water(0) });
        // (c) Rocks on solid ground on +2, over a varied +1, seen from +3: +1 never shows. Concrete, not
        // soil: wild plants grew on soil during the settle and changed the picture.
        var lowers = new Func<IntVec3, TerrainDef>[] { o => top, o => soil, o => TerrainDefOf.WoodPlankFloor, o => air,
            o => (((o.x + o.z) % 2) + 2) % 2 == 0 ? top : soil };
        Same("bug-rocks", 3, three, 11f, CellRect.CenteredOn(bug, 3).MovedBy(step.ToIntVec2 * 2), lowers.Select(lo => (Action)(() =>
        {
            Lay((o, lvl) => lvl == 0 ? soil : lvl == 1 ? lo(o) : lvl == 2 ? TerrainDefOf.Concrete : air);
            GenSpawn.Spawn(ThingDefOf.Granite, two, m); GenSpawn.Spawn(ThingDefOf.Granite, two + IntVec3.East, m);
            foreach (IntVec3 p in CellRect.CenteredOn(bug, 4)) for (int k = -1; k < ups; k++) m.fogGrid.Unfog(Up(p, k));
        })).ToList());
        // (d) A +1 rim cell under solid mountain top on +2, seen from +3: clean, polluted, opened.
        Action rim(int s) => () =>
        {
            Lay((o, lvl) => lvl == 0 ? soil : lvl == 1 ? (o == IntVec3.Zero && s != 2 ? top : air) : lvl == 2 ? top : air);
            if (ModsConfig.BiotechActive) m.pollutionGrid.SetPolluted(one, s == 1, true);
        };
        Same("bug-hidden-rim", 3, three, 11f, CellRect.CenteredOn(bug, 2).MovedBy(step.ToIntVec2 * 2), new List<Action> { rim(0), rim(1), rim(2) });
    }

    // ---- edits -------------------------------------------------------------------------------------------

    void AddEdits()
    {
        IntVec3 g = Up(bug, -1);
        for (int k = 1; k <= ups; k++)
        {
            int kk = k;
            IntVec3 x = g + new IntVec3(2, 0, 1 + kk - 2);
            StackedPixels.Image before = null;
            int other = -1, beyond = -1; object dirty = null;
            Add(new StackedStep
            {
                name = "edit-up" + k + "-before", band = s0 + kk, centre = Up(bug, kk - 1), size = 11f, settle = 14,
                pre = () => Lay((o, lvl) => lvl == 0 ? TerrainDefOf.WoodPlankFloor : lvl == 1 ? (o.x <= 0 ? TerrainDefOf.WoodPlankFloor : ABDefOf.AB_OpenAir) : ABDefOf.AB_OpenAir),
                check = img => before = img,
            });
            Add(new StackedStep
            {
                // settle 1: the screenshot is of the second frame after the change.
                name = "edit-up" + k + "-frame2", band = s0 + kk, centre = Up(bug, kk - 1), size = 11f, settle = 1,
                pre = () =>
                {
                    ZeroFlags();
                    m.terrainGrid.SetTerrain(x, TerrainDefOf.Concrete);
                    // Not a wall: a roof-holding edifice gets a wall top written on the floor
                    // above (ABSkySync), which is a real change up there, not render dirtying.
                    Spawn(m, DefDatabase<ThingDef>.GetNamedSilentFail("Stool") != null ? "Stool" : "PlantPot", x + IntVec3.East);
                    dirty = UpperDirty(s0, out other, out beyond);
                },
                check = img =>
                {
                    CellRect spot = CellRect.FromLimits(x.x, x.z, x.x + 1, x.z).MovedBy(step.ToIntVec2 * kk);
                    int n = StackedPixels.Diff(before, img, StackedPixels.Cells(spot), 2, out int total, out _);
                    Check("edit-up" + kk + ": a change below an opening shows on the second frame", n > total / 4 && total > 0, new { changed = n, total });
                    Check("edit-up" + kk + ": nothing above is dirtied but by the signals sent up", other == 0, new { other, beyond, dirty });
                },
            });
        }
    }

    // ---- keep --------------------------------------------------------------------------------------------

    // keep: each kind of change below an opening, with the floor's section items kept from earlier frames.
    void AddKeep()
    {
        IntVec3 g = Up(bug, -1);
        IntVec3 openCell = g + new IntVec3(2, 0, 0);
        foreach (Change ch in Changes())
        {
            if (ch.needsBiotech && !ModsConfig.BiotechActive) continue;
            if (ch.name == "building" || ch.name == "pawn") continue;
            for (int k = 1; k <= ups; k++)
            {
                Change cc = ch; int kk = k;
                string id = "keep-" + ch.name + "-up" + k;
                StackedPixels.Image before = null;
                int keptBefore = 0;
                Add(new StackedStep
                {
                    name = id + "-warm", band = s0 + kk, centre = Up(bug, kk - 1), size = 11f, settle = 20,
                    pre = () => Lay((o, lvl) => lvl == 0 ? (cc.soil ? TerrainDefOf.Soil : TerrainDefOf.WoodPlankFloor)
                        : lvl == 1 ? (o.x <= 0 ? TerrainDefOf.WoodPlankFloor : ABDefOf.AB_OpenAir) : ABDefOf.AB_OpenAir),
                    check = img => { before = img; keptBefore = KeptNow(); },
                });
                Add(new StackedStep
                {
                    // settle 1: the screenshot is of the second frame after the change.
                    name = id + "-frame2", band = s0 + kk, centre = Up(bug, kk - 1), size = 11f, settle = 1,
                    pre = () => cc.apply(openCell),
                    check = img =>
                    {
                        CellRect spot = CellRect.SingleCell(openCell).MovedBy(step.ToIntVec2 * kk);
                        int n = StackedPixels.Diff(before, img, StackedPixels.Cells(spot), 2, out int total, out int exact);
                        c.Event("keep-edit", new { id, changed = n, exact, total, keptBefore, report = ABStacked.Report() });
                        Check(id + ": the floor below was drawn from kept items before the change", keptBefore > 0, new { keptBefore });
                        Check(id + ": the change shows on the second frame", total > 0 && n > total / 4, new { changed = n, total });
                    },
                });
            }
        }
    }

    // soak: the camera moves between floors and positions while things are edited below; the kept counts
    // are sampled throughout and must not grow.
    void AddSoak()
    {
        int cycles = int.Parse(c.Parameter("soakCycles", "60"));
        IntVec3 g = Up(bug, -1);
        var samples = new List<(int entries, int items, int sets, long returned, int probes)>();
        Type st = AccessTools.Inner(typeof(ABStackedWaylith), "State");
        int Probes() => ((System.Collections.IDictionary)AccessTools.Field(st, "probes").GetValue(null)).Count;
        var rnd = new System.Random(5);
        for (int i = 0; i < cycles; i++)
        {
            int ii = i, k = 1 + i % ups, dx = (i * 7) % 21 - 10;
            Add(new StackedStep
            {
                name = "soak-" + i, band = s0 + k, centre = Up(at, k) + new IntVec3(dx, 0, 0), size = i % 3 == 0 ? 30f : 13f, settle = 8, shot = false,
                pre = () =>
                {
                    if (ii % 2 == 0)
                    {
                        IntVec3 q = Up(at, rnd.Next(0, Math.Max(1, ups))) + new IntVec3(rnd.Next(-8, 9), 0, rnd.Next(-8, 9));
                        if (q.InBounds(m) && m.terrainGrid.TerrainAt(q) != ABDefOf.AB_OpenAir)
                            m.terrainGrid.SetTerrain(q, ii % 4 == 0 ? TerrainDefOf.Concrete : TerrainDefOf.WoodPlankFloor);
                    }
                },
                post = () =>
                {
                    samples.Add((ABStackedWaylith.KeptEntries, ABStackedWaylith.KeptItems, System.Threading.Volatile.Read(ref ABStackedWaylith.KeptSetsAlive), ABStackedWaylith.KeptReturned, Probes()));
                    if (ii % 10 == 9)
                        c.Event("soak", new { cycle = ii, entries = ABStackedWaylith.KeptEntries, items = ABStackedWaylith.KeptItems, probes = Probes(),
                            sets = System.Threading.Volatile.Read(ref ABStackedWaylith.KeptSetsAlive), returned = ABStackedWaylith.KeptReturned, records = ABStackedWaylith.KeptRecords,
                            remakes = ABStackedWaylith.KeptRemakes, report = ABStacked.Report() });
                    if (ii == cycles - 1)
                    {
                        int third = Math.Max(1, samples.Count / 3);
                        int firstMax = samples.Take(third).Max(x => x.sets), lastMax = samples.Skip(samples.Count - third).Max(x => x.sets);
                        int firstItems = samples.Take(third).Max(x => x.items), lastItems = samples.Skip(samples.Count - third).Max(x => x.items);
                        bool tracked = samples.All(x => x.sets <= x.entries + 8);
                        c.Event("soak-summary", new { firstMax, lastMax, firstItems, lastItems, tracked, returned = ABStackedWaylith.KeptReturned });
                        Check("soak: kept item sets do not outgrow the entries that own them", tracked, samples.Select(x => x.sets - x.entries).Max());
                        Check("soak: kept item sets and items do not grow over the run", lastMax <= firstMax * 1.25 + 4 && lastItems <= firstItems * 1.25 + 200,
                            new { firstMax, lastMax, firstItems, lastItems });
                        Check("soak: items of replaced sets are returned to the engine's pool", ABStackedWaylith.KeptReturned > 0, ABStackedWaylith.KeptReturned);
                        int firstProbes = samples.Take(third).Max(x => x.probes), lastProbes = samples.Skip(samples.Count - third).Max(x => x.probes);
                        Check("soak: material probes do not grow over the run", lastProbes <= firstProbes * 1.25 + 8, new { firstProbes, lastProbes });
                    }
                },
            });
        }
    }

    // ---- inst --------------------------------------------------------------------------------------------

    void AddInstanced()
    {
        Material mark = new Material(MaterialPool.MatFrom(BaseContent.WhiteTex, ShaderDatabase.Transparent, Color.magenta, 3490));
        mark.enableInstancing = true;
        float y = AltitudeLayer.MoteOverhead.AltitudeFor();
        IntVec3 g = Up(bug, -1);
        Vector3 Cell(int dx, int dz) => new Vector3(g.x + dx + 0.5f, y, g.z + dz + 0.5f);
        var three = new Matrix4x4[3];
        var split = new Matrix4x4[2];
        StackedDraws.Install();
        // The batch of three is issued inside DrawDynamicThings, so a lower floor's pass captures
        // it. The single draw and the split batch are issued after the map update, so only the
        // frame-list walk reaches them; one instance of the split batch is in the opening, the
        // other 40 cells west, off screen.
        Action inDynamic = () =>
        {
            for (int i = 0; i < 3; i++) three[i] = Matrix4x4.TRS(Cell(1 + i, 0), Quaternion.identity, Vector3.one * 0.8f);
            Graphics.DrawMeshInstanced(MeshPool.plane10, 0, mark, three, 3);
        };
        Action afterMap = () =>
        {
            Graphics.DrawMesh(MeshPool.plane10, Matrix4x4.TRS(Cell(1, 3), Quaternion.identity, Vector3.one * 0.8f), mark, 0);
            split[0] = Matrix4x4.TRS(Cell(3, -3), Quaternion.identity, Vector3.one * 0.8f);
            split[1] = Matrix4x4.TRS(Cell(-40, -3), Quaternion.identity, Vector3.one * 0.8f);
            Graphics.DrawMeshInstanced(MeshPool.plane10, 0, mark, split, 2);
        };
        bool Magenta(Color32 p) => p.r > 70 && p.b > 70 && p.g < 40 && Math.Abs(p.r - p.b) < 40;
        for (int k = 0; k <= ups; k++)
        {
            int kk = k;
            Add(new StackedStep
            {
                name = "inst-" + (k == 0 ? "direct" : "up" + k), band = s0 + kk, centre = Up(bug, kk - 1), size = 11f, settle = 14,
                pre = () =>
                {
                    Lay((o, lvl) => lvl == 0 ? TerrainDefOf.WoodPlankFloor : ABDefOf.AB_OpenAir);
                    StackedDraws.inDynamic = inDynamic; StackedDraws.afterMap = afterMap;
                },
                post = () => { StackedDraws.inDynamic = null; StackedDraws.afterMap = null; },
                check = img =>
                {
                    var spots = new (string, int, int)[] { ("single", 1, 3), ("batch", 2, 0), ("split", 3, -3) };
                    var counts = new Dictionary<string, int>();
                    foreach (var (n, dx, dz) in spots)
                    {
                        Vector3 p = Cell(dx, dz) + new Vector3(0, 0, kk * b.Slot);
                        counts[n] = StackedPixels.Count(img, StackedPixels.ScreenRect(p.x - 0.3f, p.z - 0.3f, p.x + 0.3f, p.z + 0.3f), Magenta);
                    }
                    c.Event("inst", new { up = kk, counts, instanced = ABStackedWaylith.Instanced, items = ABStackedWaylith.Items, strays = ABStackedWaylith.Strays });
                    foreach (var kv in counts)
                        Check("inst-" + (kk == 0 ? "direct" : "up" + kk) + ": the " + kv.Key + " draw shows", kv.Value > 20, kv.Value);
                },
            });
        }
    }

    // ---- weather -----------------------------------------------------------------------------------------

    void AddWeather()
    {
        int k = Math.Min(2, ups);
        foreach (string wd in new[] { "Rain", "SnowHard" })
        {
            string wn = wd;
            Add(new StackedStep
            {
                name = "weather-" + wd + "-warm", band = s0, centre = at, size = 13f, settle = 200, shot = false,
                pre = () =>
                {
                    c.ReleaseEnvironment();
                    m.weatherManager.TransitionTo(DefDatabase<WeatherDef>.GetNamed(wn));
                    m.weatherManager.curWeatherAge = 4000;
                },
            });
            int directDraws = 0, directFrames = 0;
            Add(new StackedStep
            {
                name = "weather-" + wd + "-direct", band = s0, centre = at, size = 13f, settle = 20, sample = 60,
                pre = () => { ABStacked.SkyOverlayDraws = 0; },
                each = () => directFrames++,
                post = () => { directDraws = ABStacked.SkyOverlayDraws; },
            });
            HashSet<string> names = null;
            int stackedDraws = 0, frames = 0;
            Add(new StackedStep
            {
                name = "weather-" + wd + "-up" + k, band = s0 + k, centre = Up(at, k), size = 13f, settle = 20, sample = 60,
                pre = () => { ABStacked.SkyOverlayDraws = 0; directFrames = 0; ABStackedWaylith.LogStrayNames = true; ABStackedWaylith.StrayNames.Clear(); ABStackedWaylith.ViewOnlyNames.Clear(); },
                each = () => frames++,
                post = () =>
                {
                    stackedDraws = ABStacked.SkyOverlayDraws;
                    ABStackedWaylith.LogStrayNames = false;
                    names = new HashSet<string>(ABStackedWaylith.StrayNames);
                    var overlayNames = new HashSet<string>(ABStackedWaylith.ViewOnlyNames);
                    var leaked = names.Where(n => overlayNames.Contains(n) || n.StartsWith("ABStackedImage")).ToList();
                    c.Event("weather", new { wd = wn, directDraws, stackedDraws, frames, overlayNames, strayNames = names.ToArray(), dropped = ABStackedWaylith.ViewOnlyDropped, leaked });
                    Check("weather-" + wn + ": drawn by the viewed floor only, as often as in direct view", stackedDraws > 0 && Math.Abs(stackedDraws - directDraws) <= Math.Max(2, directDraws / 10), new { stackedDraws, directDraws });
                    Check("weather-" + wn + ": no lower floor's image gets a sky overlay, the curtain or an image", leaked.Count == 0 && overlayNames.Count > 0 && ABStackedWaylith.ViewOnlyDropped > 0, new { leaked, overlayNames, dropped = ABStackedWaylith.ViewOnlyDropped });
                },
            });
        }
        Add(new StackedStep
        {
            name = "weather-clear", band = s0, centre = at, size = 13f, settle = 5, shot = false,
            pre = () => c.ConfigureEnvironment(new EnvironmentPolicy { Weather = "Clear", Storyteller = false, RandomDiseases = false, RandomMentalStates = false, SuppressWildlife = true }),
        });
    }

    // ---- shadows -----------------------------------------------------------------------------------------

    void AddShadows()
    {
        // A 3x3 opening in a plank floor on the top floor; on the floor below, planks with steel walls one
        // cell outside the opening west and east, hidden under the planks: only their shadows reach in.
        IntVec3 hole = new IntVec3(at.x + 26, 0, at.z + 20);
        if (!hole.InBounds(m) || !b.RectOfBand(s0).ExpandedBy(-8).Contains(hole)) hole = new IntVec3(at.x - 26, 0, at.z + 20);
        int top = ups, low = ups - 1;
        bool built = false;
        Action build = () =>
        {
            foreach (int k in new[] { low, top })
                foreach (IntVec3 q in CellRect.CenteredOn(Up(hole, k), 8))
                {
                    foreach (Thing t in q.GetThingList(m).ToList()) if (!(t is Pawn) && !t.Destroyed && t.def.destroyable) t.Destroy(DestroyMode.Vanish);
                    IntVec3 gq = q - step * k;
                    TerrainDef want = k == top && (gq - hole).LengthHorizontalSquared <= 2 ? ABDefOf.AB_OpenAir : TerrainDefOf.WoodPlankFloor;
                    if (m.terrainGrid.TerrainAt(q) != want) m.terrainGrid.SetTerrain(q, want);
                    m.roofGrid.SetRoof(q, null);
                    m.fogGrid.Unfog(q);
                }
            IntVec3 l = Up(hole, low);
            for (int dz = -1; dz <= 1; dz++)
            {
                Spawn(m, "Wall", new IntVec3(l.x + 2, 0, l.z + dz), ThingDefOf.Steel);
                Spawn(m, "Wall", new IntVec3(l.x - 2, 0, l.z + dz), ThingDefOf.Steel);
            }
            m.mapDrawer.RegenerateEverythingNow();
        };
        CellRect holeAt(int k) => CellRect.CenteredOn(Up(hole, k), 1);
        bool dimWas = true, shadeWas = true;
        foreach (int hour in new[] { 7, 12, 17 })
        {
            int h = hour;
            StackedPixels.Image direct = null;
            Add(new StackedStep
            {
                name = "shadow-h" + h + "-direct", band = s0 + low, centre = Up(hole, low), size = 11f, settle = 16,
                pre = () =>
                {
                    if (!built) { built = true; build(); dimWas = ABMod.Settings.depthFalloff; shadeWas = ABStacked.DropShadow; }
                    // Untinted and without the drop shadow, so the opening shows the floor below exactly.
                    ABMod.Settings.depthFalloff = false; ABStacked.DropShadow = false;
                    Hour(h);
                },
                check = img => direct = img,
            });
            Add(new StackedStep
            {
                name = "shadow-h" + h + "-up", band = s0 + top, centre = Up(hole, top), size = 11f, settle = 16,
                check = img =>
                {
                    // The same screen area: the camera is moved by exactly one slot.
                    RectInt area = StackedPixels.Cells(holeAt(top), 0.15f);
                    int n = StackedPixels.Diff(direct, img, area, 8, out int total, out int exact);
                    Vector2 v = GenCelestial.GetLightSourceInfo(m, GenCelestial.LightType.Shadow).vector;
                    c.Event("shadow", new { hour = h, changed = n, exact, total, vector = v.ToString() });
                    Check("shadow-h" + h + ": the opening shows the floor below as its direct view does", total > 0 && n <= total / 100, new { changed = n, exact, total });
                },
                post = () => { if (h == 17) { ABMod.Settings.depthFalloff = dimWas; ABStacked.DropShadow = shadeWas; Hour(12); } },
            });
        }
    }

    // ---- switch ------------------------------------------------------------------------------------------

    void AddSwitch()
    {
        WeatherDef torrent = DefDatabase<WeatherDef>.GetNamedSilentFail("TorrentialRain") ?? DefDatabase<WeatherDef>.GetNamedSilentFail("RainyThunderstorm");
        int k = Math.Min(2, ups);
        RectInt area = default;
        double std0 = 0;
        Add(new StackedStep
        {
            name = "switch-warm", band = s0 + k, centre = Up(at, k), size = 11f, settle = 200, shot = false,
            pre = () => { c.ReleaseEnvironment(); m.weatherManager.TransitionTo(torrent); m.weatherManager.curWeatherAge = 4000; },
        });
        foreach (string tag in new[] { "stacked", "saved" })
        {
            string tg = tag;
            Add(new StackedStep
            {
                name = "switch-" + tag, band = s0 + k, centre = Up(at, k), size = 11f, settle = 40,
                pre = () => { if (tg == "saved") Save(); },
                check = img =>
                {
                    area = StackedPixels.Cells(CellRect.CenteredOn(Up(at, k), 3), 0.3f);
                    double std = StackedPixels.LumaStd(img, area);
                    if (tg == "stacked") std0 = std;
                    c.Event("switch", new { tag = tg, weather = m.weatherManager.curWeather.defName, std, report = ABStacked.Report(), items = ABStackedWaylith.Items });
                    if (tg == "saved")
                        Check("switch: the floor below still shows after a settings save under " + torrent?.defName,
                            ABStacked.LastFloors > 0 && ABStackedWaylith.Items > 0 && std > Math.Max(4, std0 * 0.5), new { std, std0, ABStacked.LastFloors, ABStackedWaylith.Items });
                },
            });
        }
        Add(new StackedStep
        {
            name = "switch-clear", band = s0, centre = at, size = 13f, settle = 5, shot = false,
            pre = () => c.ConfigureEnvironment(new EnvironmentPolicy { Weather = "Clear", Storyteller = false, RandomDiseases = false, RandomMentalStates = false, SuppressWildlife = true }),
        });
    }

    // ---- life --------------------------------------------------------------------------------------------

    void AddLife()
    {
        int made0 = 0, released0 = 0;
        long dropsBefore = 0;
        Add(new StackedStep
        {
            name = "life-open", band = s0 + 2, centre = Up(at, 2), size = 13f, settle = 20, shot = false,
            post = () =>
            {
                made0 = ABStacked.ImagesMade; released0 = ABStacked.ImagesReleased;
                Check("life: images exist while openings are in view", ABStacked.LiveImages >= 2, ABStacked.Report());
            },
        });
        Add(new StackedStep
        {
            name = "life-surface", band = s0, centre = at, size = 13f, settle = 12, shot = false,
            post = () => Check("life: no images with nothing below in view", ABStacked.LiveImages == 0, ABStacked.Report()),
        });
        Add(new StackedStep { name = "life-back1", band = s0 + 2, centre = Up(at, 2), size = 13f, settle = 12, shot = false });
        Add(new StackedStep
        {
            name = "life-planet", band = -1, settle = 30, shot = false,
            pre = () => CameraJumper.TryShowWorld(),
            post = () =>
            {
                Check("life: no images in planet view", ABStacked.LiveImages == 0, ABStacked.Report());
                CameraJumper.TryHideWorld();
            },
        });
        Add(new StackedStep { name = "life-back2", band = s0 + 2, centre = Up(at, 2), size = 13f, settle = 12, shot = false });
        Add(new StackedStep
        {
            name = "life-other-map", band = -1, settle = 20, shot = false,
            pre = () =>
            {
                dropsBefore = ABStackedWaylith.KeptDrops;
                if (StackedFixture.Other == null) return;
                c.ReleaseForNativeTransition();
                Current.Game.CurrentMap = StackedFixture.Other;
            },
            post = () =>
            {
                if (StackedFixture.Other != null)
                    Check("life: images released on another map", ABStacked.LiveImages == 0, ABStacked.Report());
                Current.Game.CurrentMap = m;
                c.AcquireNativeMap();
                c.ConfigureEnvironment(new EnvironmentPolicy { Weather = "Clear", Storyteller = false, RandomDiseases = false, RandomMentalStates = false, SuppressWildlife = true });
            },
        });
        Add(new StackedStep
        {
            name = "life-back3", band = s0 + 2, centre = Up(at, 2), size = 13f, settle = 12, shot = false,
            post = () => Check("life: kept section items dropped on the map change", ABStackedWaylith.KeptDrops > dropsBefore && KeptNow() > 0,
                new { before = dropsBefore, after = ABStackedWaylith.KeptDrops, report = ABStacked.Report() }),
        });
        int beforeResize = 0;
        Add(new StackedStep
        {
            name = "life-resize", band = s0 + 2, centre = Up(at, 2), size = 13f, settle = 30, shot = true,
            pre = () => { beforeResize = ABStacked.ImagesMade; dropsBefore = ABStackedWaylith.KeptDrops; Screen.SetResolution(1600, 1000, FullScreenMode.Windowed); },
            check = img =>
            {
                Check("life: a resize replaces the images and draws on", ABStacked.ImagesMade > beforeResize && ABStacked.LastFloors > 0 && ABStackedWaylith.LastError == null,
                    new { report = ABStacked.Report(), screen = Screen.width + "x" + Screen.height, error = ABStackedWaylith.LastError });
                Check("life: kept section items dropped on the resize", ABStackedWaylith.KeptDrops > dropsBefore, new { before = dropsBefore, after = ABStackedWaylith.KeptDrops });
            },
            post = () => Screen.SetResolution(int.Parse(c.Parameter("screenW", "1920")), int.Parse(c.Parameter("screenH", "1200")), FullScreenMode.Windowed),
        });
        Add(new StackedStep
        {
            name = "life-off", band = s0 + 2, centre = Up(at, 2), size = 13f, settle = 12, shot = false,
            pre = () => Rendering(false),
            post = () => { Check("life: images released with rendering off", ABStacked.LiveImages == 0, ABStacked.Report()); Rendering(true); },
        });
        Add(new StackedStep
        {
            name = "life-on", band = s0 + 2, centre = Up(at, 2), size = 13f, settle = 20, shot = true,
            check = img => Check("life: drawing again after rendering is back on, every image released once unused",
                ABStacked.LastFloors > 0 && ABStacked.ImagesReleased > released0 && ABStackedWaylith.LastError == null,
                new { report = ABStacked.Report(), made0, released0 }),
        });
    }

    // ---- interact ----------------------------------------------------------------------------------------

    void AddInteract()
    {
        Pawn low = null;
        Add(new StackedStep
        {
            name = "interact-select-up1", band = s0 + 1, centre = Up(at, 1), size = 11f, settle = 30, ui = true,
            pre = () =>
            {
                if (walkers.Count == 0) BuildCourt();
                low = walkers[0];
                if (low.drafter != null) low.drafter.Drafted = true;
                Find.Selector.ClearSelection();
                foreach (Pawn p in walkers.Take(2)) Find.Selector.Select(p, false, false);
            },
            each = () =>
            {
                MethodInfo hl = AccessTools.Method(typeof(GenDraw), "DrawTargetingHighlight_Thing");
                if (low != null && hl != null) hl.Invoke(null, new object[] { low });
            },
            check = img =>
            {
                Vector3 click = Up(low.Position, 1).ToVector3Shifted();
                bool ok = ABBelowClickThrough.TryTranslate(m, click, out Vector3 tr);
                Check("interact: a click over a lower pawn goes through to it", ok && IntVec3.FromVector3(tr) == low.Position, new { click = click.ToString(), translated = tr.ToString(), at = low.Position.ToString() });
                bool lifted = ABBelowOverlays.TryLocalizeToView(m, low.DrawPos, out Vector3 local);
                Check("interact: overlays lift a lower pawn into the view", lifted && Math.Abs(local.z - low.DrawPos.z - b.Slot) < 0.01f, new { lifted, local = local.ToString() });
            },
            post = () => Find.Selector.ClearSelection(),
        });
        int mirroredBefore = 0;
        Add(new StackedStep
        {
            name = "interact-flecks-up1", band = s0 + 1, centre = Up(at, 1), size = 11f, settle = 6, ui = false,
            pre = () =>
            {
                mirroredBefore = ABFleckMirror.mirrored;
                // A fleck on the floor below the view: drawn in its own floor's image, not mirrored.
                FleckMaker.ThrowSmoke(at.ToVector3Shifted(), m, 2f);
            },
            post = () =>
            {
                int down = ABFleckMirror.mirrored - mirroredBefore;
                Check("interact: a fleck below the view is not mirrored up", down == 0, down);
            },
        });
        Add(new StackedStep
        {
            name = "interact-flecks-from-above", band = s0 + 1, centre = Up(at, 1), size = 11f, settle = 6,
            pre = () =>
            {
                mirroredBefore = ABFleckMirror.mirrored;
                // A fleck on +2 over open air, seen from +1 through an open ceiling: mirrored down to the view.
                IntVec3 above = Up(at + new IntVec3(3, 0, 0), 2);
                FleckMaker.ThrowSmoke(above.ToVector3Shifted(), m, 2f);
            },
            post = () =>
            {
                int up = ABFleckMirror.mirrored - mirroredBefore;
                Check("interact: a fleck above an open ceiling is mirrored into the view", up > 0, up);
            },
        });
    }

    // ---- fix round 1 (#146) ------------------------------------------------------------------------------

    static ulong RimFlag => (ulong)ABDefOf.AB_StackedRim;

    // By name, so the test also builds against a mod without the flag (it is 0 there).
    static ulong BelowFlag => DefDatabase<MapMeshFlagDef>.GetNamedSilentFail("AB_StackedBelow") is MapMeshFlagDef d ? (ulong)d : 0;

    static readonly FieldInfo SectionLayers = AccessTools.Field(typeof(Section), "layers");
    static readonly FieldInfo ChangeTypes = AccessTools.Field(typeof(SectionLayer), "relevantChangeTypes");

    /// <summary>The ground truth for staleness checks: every section of every map rebuilt, hidden lighting
    /// overlays included.</summary>
    static void FullRebuild()
    {
        foreach (Map map in Find.Maps)
        {
            map.mapDrawer.RegenerateEverythingNow();
            foreach (Section sec in SectionsOf(map))
                sec?.GetLayer(typeof(SectionLayer_LightingOverlay))?.Regenerate();
        }
    }

    void DimOff(bool off)
    {
        if (off) { ABMod.Settings.depthFalloff = false; ABStacked.DropShadow = false; }
        else { ABMod.Settings.depthFalloff = true; ABStacked.DropShadow = true; }
    }

    // colour: plain, drop shadow, depth dim and a fog edge below an opening, sampled along a row of four
    // cells from the opening's edge. Plain matches the direct view, the drop shadow darkens the edge cell,
    // dimming darkens more with depth, and fogged cells read the same through the opening as directly.
    void AddColour()
    {
        IntVec3 g = Up(bug, -1);
        var direct = new List<double>();
        var plain = new Dictionary<int, List<double>>();
        float perLevel = ABMod.Settings.depthFalloffPerLevel;
        foreach (var (id, depth) in new[] { ("direct", 0), ("plain", 1), ("plain", 3), ("shade", 1), ("shade", 3), ("dim", 1), ("dim", 3), ("fog", 0), ("fog", 1), ("fog", 3) })
        {
            int k = depth; string label = id;
            Add(new StackedStep
            {
                name = "colour-" + label + "-k" + k, band = s0 + k, centre = Up(g, k), size = 11f, settle = 24,
                pre = () =>
                {
                    Hour(12);
                    if (label == "direct")
                    {
                        Lay((o, lvl) => lvl == 0 || (lvl == 1 && o.x < 0) ? TerrainDefOf.Concrete : ABDefOf.AB_OpenAir);
                        m.mapDrawer.RegenerateEverythingNow();
                    }
                    if (label == "fog" && k == 0) m.fogGrid.Refog(CellRect.FromLimits(g.x + 2, g.z - 2, g.x + 4, g.z + 2));
                    ABMod.Settings.depthFalloff = label == "dim";
                    ABMod.Settings.depthFalloffPerLevel = 0.8f;
                    ABStacked.DropShadow = label == "shade";
                },
                check = img =>
                {
                    var samples = new List<double>();
                    for (int dx = 0; dx <= 3; dx++)
                        samples.Add(StackedPixels.LumaMean(img, StackedPixels.Cells(CellRect.SingleCell(Up(g, k) + new IntVec3(dx, 0, 0)), 0.28f)));
                    c.Event("colour", new { label, up = k, samples });
                    bool Near(double a, double b) => Math.Abs(a - b) <= 3 + 0.04 * b;
                    if (label == "direct") { direct.AddRange(samples); return; }
                    if (label == "plain")
                    {
                        plain[k] = samples;
                        Check("colour-plain-up" + k + ": matches the direct view", direct.Count == 4 && samples.Zip(direct, Near).All(x => x), new { samples, direct });
                    }
                    if (label == "shade" && plain.ContainsKey(k))
                        Check("colour-shade-up" + k + ": the drop shadow darkens the edge cell only", samples[0] < plain[k][0] - 5 && Near(samples[3], plain[k][3]), new { samples, plain = plain[k] });
                    if (label == "dim" && plain.ContainsKey(k))
                    {
                        double want = plain[k][3] * Math.Pow(0.8, k);
                        Check("colour-dim-up" + k + ": dimmed by 0.8 per floor", Math.Abs(samples[3] - want) <= 3 + 0.06 * want, new { samples, want });
                    }
                    if (label == "fog")
                    {
                        if (k == 0) { direct.Clear(); direct.AddRange(samples); return; }
                        Check("colour-fog-up" + k + ": the fog edge matches the direct view", direct.Count == 4 && samples.Zip(direct, Near).All(x => x), new { samples, direct });
                    }
                },
                post = () => { ABMod.Settings.depthFalloffPerLevel = perLevel; DimOff(false); },
            });
        }
        Add(new StackedStep { name = "colour-end", band = -1, settle = 2, shot = false, pre = () => { foreach (IntVec3 q in CellRect.CenteredOn(g, 4)) m.fogGrid.Unfog(q); } });
    }

    // glow: sun lamps and campfires below an opening are as bright through it as in the direct view.
    void AddGlow()
    {
        IntVec3 g = Up(bug, -1);
        // Sun lamps keep a daytime schedule, so the night scene uses standing lamps.
        foreach (var (scene, hour) in new[] { ("fires", 12), ("fires", 23), ("sunlamp", 12), ("lamp", 23) })
            {
                string sc = scene; int h = hour;
                double direct = -1;
                foreach (int k in new[] { 0, 1, 3 })
                {
                    int kk = k;
                    if (kk > ups) continue;
                    bool first = kk == 0 && (h == 12 || sc == "lamp");
                    Add(new StackedStep
                    {
                        name = "glow-" + sc + "-h" + h + "-k" + k, band = s0 + kk, centre = Up(bug, kk - 1), size = 11f, settle = first ? 400 : 40,
                        pre = () =>
                        {
                            DimOff(true);
                            if (first)
                            {
                                Lay((o, lvl) => lvl == 0 ? TerrainDefOf.Concrete : ABDefOf.AB_OpenAir);
                                if (sc == "fires")
                                {
                                    foreach (IntVec3 q in CellRect.CenteredOn(g, 2))
                                    { IntVec3 o = q - g; if ((o.x + 10) % 2 == 0 && (o.z + 10) % 2 == 0) Spawn(m, "Campfire", q); }
                                }
                                else
                                {
                                    Thing bat = Spawn(m, "Battery", g + new IntVec3(-3, 0, 0));
                                    bat?.TryGetComp<CompPowerBattery>()?.SetStoredEnergyPct(1f);
                                    Spawn(m, "PowerConduit", g + new IntVec3(-2, 0, 0)); Spawn(m, "PowerConduit", g + new IntVec3(-1, 0, 0));
                                    string lamp = sc == "lamp" ? "StandingLamp" : "SunLamp";
                                    Spawn(m, lamp, g); Spawn(m, lamp, g + new IntVec3(2, 0, 2)); Spawn(m, lamp, g + new IntVec3(2, 0, -2));
                                }
                                m.mapDrawer.RegenerateEverythingNow();
                            }
                            Hour(h);
                        },
                        check = img =>
                        {
                            RectInt area = StackedPixels.Cells(CellRect.CenteredOn(Up(bug, kk - 1), 3), 0.2f);
                            double mean = StackedPixels.LumaMean(img, area);
                            if (kk == 0) { direct = mean; c.Event("glow", new { scene = sc, hour = h, up = 0, mean }); return; }
                            c.Event("glow", new { scene = sc, hour = h, up = kk, mean, direct });
                            Check("glow-" + sc + "-h" + h + "-up" + kk + ": as bright through the opening as in the direct view",
                                direct > 0 && Math.Abs(mean - direct) <= 3 + 0.04 * direct, new { mean, direct });
                        },
                        post = () => DimOff(false),
                    });
                }
            }
    }

    // paint: two concrete cells painted the same RGB, one with alpha 0 and one with alpha 1/255, look the
    // same through an opening as directly. The image's alpha is not coverage and must not drop pixels.
    void AddPaint()
    {
        IntVec3 g = Up(bug, -1);
        IntVec3 p0 = g + IntVec3.West, p1 = g + IntVec3.East;
        var paints = new[]
        {
            new ColorDef { defName = "AB_TestPaintAlpha0", color = new Color(1f, 0.15f, 0.8f, 0f) },
            new ColorDef { defName = "AB_TestPaintAlpha1", color = new Color(1f, 0.15f, 0.8f, 1f / 255f) },
        };
        double d0 = -1, d1 = -1;
        foreach (int k in new[] { 0, 1, 3 })
        {
            int kk = k;
            if (kk > ups) continue;
            Add(new StackedStep
            {
                name = "paint-alpha-k" + kk, band = s0 + kk, centre = Up(g, kk), size = 11f, settle = 30,
                pre = () =>
                {
                    DimOff(true);
                    Hour(12);
                    if (kk == 0)
                    {
                        Lay((o, lvl) => lvl == 0 ? TerrainDefOf.Concrete : ABDefOf.AB_OpenAir);
                        m.terrainGrid.SetTerrainColor(p0, paints[0]);
                        m.terrainGrid.SetTerrainColor(p1, paints[1]);
                        m.mapDrawer.RegenerateEverythingNow();
                    }
                },
                check = img =>
                {
                    double Mean(IntVec3 q) => StackedPixels.LumaMean(img, StackedPixels.Cells(CellRect.SingleCell(Up(q, kk)), 0.3f));
                    double zero = Mean(p0), one = Mean(p1);
                    c.Event("paint-alpha", new { up = kk, zero, one, directZero = d0, directOne = d1 });
                    if (kk == 0)
                    {
                        d0 = zero; d1 = one;
                        Check("paint-alpha: both painted cells show directly", Math.Abs(zero - one) <= 3, new { zero, one });
                        return;
                    }
                    Check("paint-alpha-up" + kk + ": the alpha-0 cell is as directly", d0 > 0 && Math.Abs(zero - d0) <= 3 + 0.04 * d0, new { zero, direct = d0 });
                    Check("paint-alpha-up" + kk + ": the alpha-1/255 cell is as directly", d1 > 0 && Math.Abs(one - d1) <= 3 + 0.04 * d1, new { one, direct = d1 });
                },
                post = () => DimOff(false),
            });
        }
    }

    // settings: a settings save and a paint change while another map is current leave this map as a fresh
    // rebuild would: kept section items are dropped on the save, and the paint's section regenerates when
    // the map is back in view.
    void AddSettingsSave()
    {
        IntVec3 g = Up(bug, -1);
        RectInt area = default;
        StackedPixels.Image seen = null;
        long dropsBefore = 0;
        var red = new ColorDef { defName = "AB_TestPaintRed", color = new Color(0.85f, 0.1f, 0.1f, 1f) };
        Add(new StackedStep
        {
            name = "settings-build", band = s0 + 1, centre = bug, size = 11f, settle = 20, shot = false,
            pre = () =>
            {
                DimOff(true);
                Lay((o, lvl) => lvl == 0 ? TerrainDefOf.WoodPlankFloor : lvl == 1 ? (o.x <= 0 ? TerrainDefOf.WoodPlankFloor : ABDefOf.AB_OpenAir) : ABDefOf.AB_OpenAir);
                Spawn(m, "Stool", g + new IntVec3(2, 0, 0));
                Spawn(m, "TorchLamp", g + new IntVec3(3, 0, 2));
                Hour(21);
                FullRebuild();
            },
        });
        long sameBefore = 0;
        Add(new StackedStep
        {
            name = "settings-same-map", band = s0 + 1, centre = bug, size = 11f, settle = 30, shot = false,
            pre = () => { sameBefore = ABStackedWaylith.KeptDrops; Save(); },
            post = () => Check("settings: a save on the same map drops kept section items, and they are kept again",
                ABStackedWaylith.KeptDrops > sameBefore && KeptNow() > 0, new { before = sameBefore, after = ABStackedWaylith.KeptDrops, ABStackedWaylith.KeptSections, ABStackedWaylith.KeptUsed }),
        });
        Add(new StackedStep
        {
            name = "settings-away", band = -1, settle = 20, shot = false,
            pre = () =>
            {
                if (StackedFixture.Other == null) return;
                c.ReleaseForNativeTransition();
                Current.Game.CurrentMap = StackedFixture.Other;
                foreach (IntVec3 q in CellRect.CenteredOn(g, 2)) m.terrainGrid.SetTerrainColor(q, red);
                dropsBefore = ABStackedWaylith.KeptDrops;
                Save();
            },
            post = () =>
            {
                Current.Game.CurrentMap = m;
                c.AcquireNativeMap();
                c.ConfigureEnvironment(new EnvironmentPolicy { Weather = "Clear", Storyteller = false, RandomDiseases = false, RandomMentalStates = false, SuppressWildlife = true });
            },
        });
        Add(new StackedStep
        {
            name = "settings-back", band = s0 + 1, centre = bug, size = 11f, settle = 30,
            check = img =>
            {
                seen = img;
                area = StackedPixels.Cells(CellRect.CenteredOn(bug, 4), 0.2f);
                Check("settings: the save dropped kept section items, and they are kept again", ABStackedWaylith.KeptDrops > dropsBefore && KeptNow() > 0,
                    new { before = dropsBefore, after = ABStackedWaylith.KeptDrops, report = ABStacked.Report() });
            },
        });
        Add(new StackedStep
        {
            name = "settings-fresh", band = s0 + 1, centre = bug, size = 11f, settle = 30,
            pre = FullRebuild,
            check = img =>
            {
                int n = StackedPixels.Diff(seen, img, area, 4, out int total, out int exact);
                c.Event("settings", new { changed = n, exact, total, other = StackedFixture.Other != null });
                Check("settings: after a save and a paint change on another map, this map looks as a fresh rebuild does",
                    StackedFixture.Other != null && seen != null && total > 0 && n <= total / 200, new { changed = n, exact, total });
            },
            post = () => { DimOff(false); Hour(12); },
        });
    }

    // oldsettings: the keys 1b removed are ignored on load.
    void AddOldSettings()
    {
        Add(new StackedStep
        {
            name = "oldsettings", band = s0 + 1, centre = bug, size = 11f, settle = 2, shot = false,
            pre = () =>
            {
                string path = Path.Combine(c.Output, "old-settings.xml");
                File.WriteAllText(path, "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<SettingsBlock>\n  <ModSettings Class=\"AsAboveSoBelow.ABSettings\">\n"
                    + "    <stackedRender>False</stackedRender>\n    <belowPawnCache>True</belowPawnCache>\n"
                    + "    <depthFalloff>True</depthFalloff>\n    <depthFalloffPerLevel>0.7</depthFalloffPerLevel>\n  </ModSettings>\n</SettingsBlock>\n");
                int errors0 = Log.Messages.Count(x => x.type == LogMessageType.Error);
                ABSettings loaded = null;
                string threw = null;
                try
                {
                    Scribe.loader.InitLoading(path);
                    try { Scribe_Deep.Look(ref loaded, "ModSettings"); }
                    finally { Scribe.loader.FinalizeLoading(); }
                }
                catch (Exception e) { threw = e.ToString(); }
                int errors = Log.Messages.Count(x => x.type == LogMessageType.Error) - errors0;
                c.Event("oldsettings", new { loaded = loaded != null, errors, threw, perLevel = loaded?.depthFalloffPerLevel, dim = loaded?.depthFalloff,
                    cache = loaded?.cacheLowerFloors, refresh = loaded?.lowerFloorRefreshSeconds });
                Check("oldsettings: a settings file with stackedRender and belowPawnCache loads without errors",
                    loaded != null && threw == null && errors == 0 && Math.Abs(loaded.depthFalloffPerLevel - 0.7f) < 0.001f && loaded.depthFalloff,
                    new { errors, threw, perLevel = loaded?.depthFalloffPerLevel });
                Check("oldsettings: a file without the cache keys loads them at their defaults (on, 1 s)",
                    loaded != null && loaded.cacheLowerFloors && loaded.lowerFloorRefreshSeconds == ABSettings.DefaultRefreshSeconds,
                    new { cache = loaded?.cacheLowerFloors, refresh = loaded?.lowerFloorRefreshSeconds });
            },
        });
    }

    // rim: see the header.
    void AddRim()
    {
        IntVec3 rim = Up(bug, 1), ground = Up(bug, -1);
        IntVec3 centre = Up(rim, 1);
        StackedPixels.Image baseImg = null, changed = null;
        RectInt area = default;
        Add(new StackedStep
        {
            name = "rim-base", band = s0 + 3, centre = centre, size = 11f, settle = 24,
            pre = () =>
            {
                DimOff(true);
                Lay((o, lvl) => lvl == 0 ? TerrainDefOf.WoodPlankFloor : (lvl == 2 && o == IntVec3.Zero ? ABDefOf.AB_MountainTop : ABDefOf.AB_OpenAir));
                FullRebuild();
            },
            check = img => baseImg = img,
        });
        Add(new StackedStep
        {
            name = "rim-changed", band = s0 + 3, centre = centre, size = 11f, settle = 24,
            pre = () => m.terrainGrid.SetTerrain(ground, TerrainDefOf.Concrete),
            check = img =>
            {
                changed = img;
                area = StackedPixels.Cells(CellRect.SingleCell(centre), 0f);
                int n = StackedPixels.Diff(baseImg, img, area, 6, out int total, out _);
                c.Event("rim-under", new { changed = n, total });
                Check("rim: a ground change straight under a +2 rim cell shows in the cell's cleared margin", total > 0 && n > total / 100, new { changed = n, total });
            },
        });
        Add(new StackedStep
        {
            name = "rim-fresh", band = s0 + 3, centre = centre, size = 11f, settle = 24,
            pre = FullRebuild,
            check = img =>
            {
                int n = StackedPixels.Diff(changed, img, area, 4, out int total, out int exact);
                c.Event("rim", new { changed = n, exact, total });
                Check("rim: the rim cell after the change looks as a fresh rebuild draws it", total > 0 && n == 0, new { changed = n, exact, total });
            },
        });
        Add(new StackedStep
        {
            name = "rim-signal", band = s0 + 3, centre = centre, size = 11f, settle = 2, shot = false,
            pre = () =>
            {
                // A cell whose reach crosses a section line where there is one nearby.
                IntVec3 g2 = CellRect.CenteredOn(Up(bug, -1), 3).Cells.OrderBy(q => Math.Min(q.x % 17, 16 - q.x % 17) + Math.Min(q.z % 17, 16 - q.z % 17)).First();
                ZeroFlags();
                m.terrainGrid.SetTerrain(g2, m.terrainGrid.TerrainAt(g2) == TerrainDefOf.Concrete ? TerrainDefOf.WoodPlankFloor : TerrainDefOf.Concrete);
                var dirty = new List<string>();
                int sectionsChecked = 0;
                for (int k = 1; k <= ups; k++)
                {
                    CellRect r = CellRect.CenteredOn(Up(g2, k), 2).ClipInsideMap(m);
                    var seen = new HashSet<Section>();
                    foreach (IntVec3 q in r)
                    {
                        Section sec = m.mapDrawer.SectionAt(q);
                        if (!seen.Add(sec)) continue;
                        sectionsChecked++;
                        if ((sec.dirtyFlags & (BelowFlag | RimFlag)) != 0) dirty.Add("+" + k + " " + sec.botLeft);
                    }
                }
                Check("rim: lower terrain changes do not dirty art on the upper floors under stacked rendering",
                    sectionsChecked > 0 && dirty.Count == 0, new { cell = g2.ToString(), sectionsChecked, dirty });
            },
            post = () => DimOff(false),
        });
    }

    // outer: another caller's capture during the frame keeps its own target and the frame's lower passes.
    void AddOuter()
    {
        IntVec3 g = Up(bug, -1);
        Material mark = new Material(MaterialPool.MatFrom(BaseContent.WhiteTex, ShaderDatabase.Transparent, Color.magenta, 3490));
        float y = AltitudeLayer.MoteOverhead.AltitudeFor();
        Vector3 at0 = new Vector3(g.x + 1.5f, y, g.z + 0.5f);
        bool Magenta(Color32 p) => p.r > 70 && p.b > 70 && p.g < 40 && Math.Abs(p.r - p.b) < 40;
        StackedDraws.Install();
        // Drawn only in the ground floor's own pass.
        // The marker moves one cell east while the other caller captures: a lower pass that did not run
        // leaves it in the old place.
        Vector3 offset = Vector3.zero;
        Action marker = () =>
        {
            if (ABStacked.InPassNow && ABStacked.PassRectNow.Contains(g))
                Graphics.DrawMesh(MeshPool.plane10, Matrix4x4.TRS(at0 + offset, Quaternion.identity, Vector3.one * 0.8f), mark, 0);
        };
        int baseCount = -1, minKept = int.MaxValue, outerItems = 0, frames = 0;
        Action secondary = () =>
        {
            int before = ABStackedWaylith.Requests.Count;
            var list = new List<Waylith.Rendering.MeshDrawCommand>();
            using (Waylith.Rendering.MeshDrawSubmission.BeginCapture(list))
            {
                m.dynamicDrawManager.DrawDynamicThings();
                // Issued after the drawing: the capture must still be the caller's own.
                Graphics.DrawMesh(MeshPool.plane10, Matrix4x4.TRS(at0 + new Vector3(0, 0, 3), Quaternion.identity, Vector3.one), mark, 0);
            }
            int after = ABStackedWaylith.Requests.Count;
            if (before > 0) minKept = Math.Min(minKept, after - before);
            outerItems = Math.Max(outerItems, list.Count);
            frames++;
        };
        RectInt Spot() { Vector3 p = at0 + offset + new Vector3(0, 0, ups * b.Slot); return StackedPixels.ScreenRect(p.x - 0.3f, p.z - 0.3f, p.x + 0.3f, p.z + 0.3f); }
        Add(new StackedStep
        {
            name = "outer-normal", band = s0 + ups, centre = Up(bug, ups - 1), size = 11f, settle = 14,
            pre = () => { Lay((o, lvl) => lvl == 0 ? TerrainDefOf.WoodPlankFloor : ABDefOf.AB_OpenAir); StackedDraws.inDynamic = marker; },
            check = img => { baseCount = StackedPixels.Count(img, Spot(), Magenta); c.Event("outer", new { phase = "normal", count = baseCount }); },
        });
        Add(new StackedStep
        {
            name = "outer-capture", band = s0 + ups, centre = Up(bug, ups - 1), size = 11f, settle = 14,
            pre = () => { StackedDraws.afterMap = secondary; offset = new Vector3(1, 0, 0); },
            check = img =>
            {
                int n = StackedPixels.Count(img, Spot(), Magenta);
                c.Event("outer", new { phase = "capture", count = n, baseCount, minKept, outerItems, frames });
                Check("outer: the frame's lower passes survive another caller's capture", baseCount > 20 && n >= baseCount * 0.9, new { count = n, baseCount });
                Check("outer: the frame's requests are kept", frames > 0 && minKept == 0, new { minKept, frames });
                Check("outer: the other caller's capture still receives its own draw after the frame's drawing", outerItems > 0, outerItems);
            },
            post = () => StackedDraws.afterMap = null,
        });
        Add(new StackedStep
        {
            name = "outer-resume", band = s0 + ups, centre = Up(bug, ups - 1), size = 11f, settle = 14,
            check = img =>
            {
                int n = StackedPixels.Count(img, Spot(), Magenta);
                Check("outer: lower passes after the capture stops", n >= baseCount * 0.9 && baseCount > 20, new { count = n, baseCount });
            },
            post = () => StackedDraws.inDynamic = null,
        });
    }

    void AddSunSeam()
    {
        bool wide = c.Parameter("wideGutter", "0") == "1";
        int originalHeight = b.bandHeight;
        int originalSurface = b.surfaceBand;
        if (wide)
            b.Setup(b.bandCount, originalHeight - 2, originalSurface);
        CellRect surface = b.RectOfBand(s0);
        IntVec3 seam = new IntVec3(surface.CenterCell.x, 0, surface.maxZ);
        IntVec3 upper = Up(seam, 1);
        IntVec3 caster = new IntVec3(seam.x, 0, b.RectOfBand(s0 + 1).minZ);
        IntVec3 sameCaster = seam + IntVec3.East * 6;
        Thing crossWall = null, sameWall = null;

        foreach (int hour in new[] { 7, 12 })
        foreach (bool stacked in new[] { false, true })
        {
            IntVec3 view = stacked ? upper : seam;
            string key = hour + (stacked ? "-stacked" : "-direct");
            StackedPixels.Image off = null, same = null;
            foreach (string kind in new[] { "off", "cross", "same", "both" })
                Add(new StackedStep
                {
                    name = "sunseam-" + key + "-" + kind, band = s0 + (stacked ? 1 : 0),
                    centre = view, size = 11f, settle = 50,
                    pre = () =>
                    {
                        if (hour == 7 && !stacked && kind == "off")
                        {
                            foreach (IntVec3 center in new[] { seam, upper, caster })
                            foreach (IntVec3 cell in CellRect.CenteredOn(center, 8).ClipInsideMap(m))
                            {
                                if (ABBands.BandOf(m, cell) != ABBands.BandOf(m, center)) continue;
                                foreach (Thing thing in cell.GetThingList(m).ToList())
                                    if (thing.def.destroyable) thing.Destroy();
                                m.roofGrid.SetRoof(cell, null);
                                m.fogGrid.Unfog(cell);
                                m.terrainGrid.SetTerrain(cell, center == upper ? ABDefOf.AB_OpenAir : TerrainDefOf.WoodPlankFloor);
                            }
                            DimOff(true);
                        }

                        crossWall?.Destroy();
                        sameWall?.Destroy();
                        crossWall = kind == "cross" || kind == "both" ? Spawn(m, "Wall", caster, ThingDefOf.Steel) : null;
                        sameWall = kind == "same" || kind == "both" ? Spawn(m, "Wall", sameCaster, ThingDefOf.Steel) : null;
                        LocalHour(hour);
                        m.mapDrawer.RegenerateEverythingNow();
                    },
                    check = image =>
                    {
                        RectInt area = StackedPixels.ScreenRect(view.x - 5, view.z - 6, view.x + 6, view.z + .95f);
                        if (kind == "off") off = image;
                        if (kind == "same") same = image;
                        int changed = StackedPixels.Diff(kind == "both" ? same : off, image, area, 5, out int total, out _);
                        var shadow = GenCelestial.GetLightSourceInfo(m, GenCelestial.LightType.Shadow).vector;
                        Check(key + " has its local sky and floor", GenLocalDate.HourOfDay(m) == hour &&
                            (!stacked || ABStacked.LastFloors > 0));
                        if (hour == 7 && !wide)
                            Check(key + " exercises a shadow across the gutter", -shadow.y > b.GutterRows);
                        Check(key + " " + kind, total > 0 && (kind == "same" ? changed > 100 : changed == 0),
                            new { changed, total, gutter = b.GutterRows, shadow = shadow.ToString(), kept = SW.KeptUsed });
                    },
                    post = () =>
                    {
                        if (hour != 12 || !stacked || kind != "both") return;
                        crossWall?.Destroy();
                        sameWall?.Destroy();
                        if (wide)
                        {
                            b.Setup(b.bandCount, originalHeight, originalSurface);
                            m.mapDrawer.RegenerateEverythingNow();
                        }
                        DimOff(false);
                    }
                });
        }
    }

    // treeshadow: the tree stands in the section east of the opening's, so the opening reaches only its shadow.
    void AddTreeShadow()
    {
        CellRect surface = b.RectOfBand(s0);
        int sx = surface.CenterCell.x / Section.Size * Section.Size, sz = surface.CenterCell.z / Section.Size * Section.Size;
        IntVec3 at = new IntVec3(sx + Section.Size + 2, 0, sz + 9);
        CellRect slit = CellRect.FromLimits(sx + 13, at.z - 3, sx + 15, at.z);
        void Lay(int k, Func<IntVec3, bool> open)
        {
            foreach (IntVec3 p in CellRect.CenteredOn(slit.CenterCell, 26))
            {
                IntVec3 cell = Up(p, k);
                if (!b.RectOfBand(s0 + k).Contains(cell)) continue;
                foreach (Thing t in cell.GetThingList(m).ToList()) if (!t.Destroyed && t.def.destroyable) t.Destroy();
                m.roofGrid.SetRoof(cell, null);
                m.fogGrid.Unfog(cell);
                m.terrainGrid.SetTerrain(cell, open(p) ? ABDefOf.AB_OpenAir : TerrainDefOf.WoodPlankFloor);
            }
        }

        int direct = 0;
        foreach (string view in new[] { "direct", "slit" })
        {
            StackedPixels.Image bare = null;
            int k = view == "direct" ? 0 : 1;
            foreach (bool grown in new[] { false, true })
                Add(new StackedStep
                {
                    name = "treeshadow-" + view + (grown ? "-tree" : "-bare"),
                    band = s0 + k, centre = Up(slit.CenterCell, k), size = 11f, settle = 40,
                    pre = () =>
                    {
                        if (!grown)
                        {
                            DimOff(true);
                            Lay(0, p => false);
                            Lay(1, slit.Contains);
                        }
                        else ((Plant)Spawn(m, "Plant_TreePine", at)).Growth = 1f;
                        LocalHour(7);
                        m.mapDrawer.RegenerateEverythingNow();
                        ABStackedCull.ShadowOnlySections = 0;
                    },
                    check = img =>
                    {
                        if (!grown) { bare = img; return; }
                        int changed = StackedPixels.Diff(bare, img, StackedPixels.Cells(slit.MovedBy(0, k * b.Slot), 0.05f), 2, out _, out _);
                        if (view == "direct") direct = changed;
                        else Check("only the shadow reaches the opening", ABStackedCull.ShadowOnlySections > 0);
                        Check(view + ": the tree's shadow shows as in the direct view", direct > 200 && Math.Abs(changed - direct) <= direct / 50, new { changed, direct, kept = SW.KeptUsed });
                    },
                    post = () => { if (grown) DimOff(false); },
                });
        }
    }

    // shadowfar: casters in a section that only the lower pass's own sun-shadow rect selects, and the rect
    // itself. Walls cast at most about 7.5 cells, so their shade only just reaches the opening; the rect
    // check is the one that fails without the fix.
    void AddShadowFar()
    {
        IntVec3 hole = new IntVec3(at.x + 26, 0, at.z + 45);
        if (!b.RectOfBand(s0).ContractedBy(14).Contains(hole)) hole = new IntVec3(at.x - 26, 0, at.z + 45);
        // A one-cell opening six cells short of a section's east edge: the pass draws whole sections out
        // to six cells from it, so the walls seven cells east are in a section only its sun-shadow rect selects.
        hole = new IntVec3(hole.x - ((hole.x % 17) - 10), 0, hole.z);
        int top = ups, low = ups - 1;
        Action build = () =>
        {
            foreach (int k in new[] { low, top })
                foreach (IntVec3 q in CellRect.CenteredOn(Up(hole, k), 13).ClipInsideMap(m))
                {
                    foreach (Thing t in q.GetThingList(m).ToList()) if (!t.Destroyed && (t.def.destroyable || t is Pawn)) t.Destroy(DestroyMode.Vanish);
                    IntVec3 gq = q - step * k;
                    TerrainDef want = k == top && gq == hole ? ABDefOf.AB_OpenAir : TerrainDefOf.WoodPlankFloor;
                    if (m.terrainGrid.TerrainAt(q) != want) m.terrainGrid.SetTerrain(q, want);
                    m.roofGrid.SetRoof(q, null);
                    m.fogGrid.Unfog(q);
                }
            IntVec3 l = Up(hole, low);
            for (int dz = -4; dz <= 4; dz++)
                foreach (int dx in new[] { 7, 8 })
                    Spawn(m, "Wall", new IntVec3(l.x + dx, 0, l.z + dz), ThingDefOf.Steel);
            m.mapDrawer.RegenerateEverythingNow();
        };
        RectInt Area(int k) => StackedPixels.Cells(CellRect.SingleCell(Up(hole, k)), 0.15f);
        bool reaches = false;
        MethodInfo sunRect = AccessTools.Method(AccessTools.TypeByName("Verse.SectionLayer_SunShadows"), "GetSunShadowsViewRect");
        int rectQueries = 0, rectWrong = 0; string lastWrong = null;
        void ObserveShadowRect()
        {
            if (!ABStacked.InPassNow) return;
            CellRect asked = ABStacked.PassRectNow.ExpandedBy(1).ClipInsideMap(m);
            CellRect got = (CellRect)sunRect.Invoke(null, new object[] { m, asked });
            rectQueries++;
            if (!got.Contains(asked.CenterCell)) { rectWrong++; lastWrong = asked + " -> " + got; }
        }

        // Pixels at the hour where the walls' shade reaches the opening most, through it with the rect fix and
        // with the fix taken out for one step.
        int bestHour = -1; double bestShade = 0, shadeHole = 0, shadeClear = 0, fixedHole = 0;
        MethodInfo fixPrefix = AccessTools.Method(typeof(Patch_SunShadows_ABStackedRect), "Prefix");
        bool expectPrefix = c.Parameter("nosunpatch", "0") != "1";
        foreach (int hour in new[] { 12, 5, 6, 18, 19 })
        {
            int h = hour;
            StackedPixels.Image direct = null;
            double holeDirect = 0, clearDirect = 0;
            Add(new StackedStep
            {
                name = "shadowfar-h" + h + "-direct", band = s0 + low, centre = Up(hole, low), size = 11f, settle = 16,
                pre = () => { if (h == 12) { StackedDraws.Install(); build(); } DimOff(true); Hour(h); },
                check = img =>
                {
                    direct = img;
                    // Shade in the opening: darker than the same floor 8 cells north, out of the walls' reach.
                    double inHole = StackedPixels.LumaMean(img, Area(low));
                    double clear = StackedPixels.LumaMean(img, StackedPixels.Cells(CellRect.SingleCell(Up(hole, low) + new IntVec3(0, 0, 8)), 0.15f));
                    if (inHole < clear - 5) reaches = true;
                    holeDirect = inHole; clearDirect = clear;
                    c.Event("shadowfar-direct", new { hour = h, inHole, clear, hole = hole.ToString(), vector = GenCelestial.GetLightSourceInfo(m, GenCelestial.LightType.Shadow).vector.ToString() });
                },
            });
            Add(new StackedStep
            {
                name = "shadowfar-h" + h + "-up", band = s0 + top, centre = Up(hole, top), size = 11f, settle = 16,
                check = img =>
                {
                    int n = StackedPixels.Diff(direct, img, Area(top), 8, out int total, out int exact);
                    double upHole = StackedPixels.LumaMean(img, Area(top));
                    if (clearDirect - holeDirect > bestShade)
                    {
                        bestHour = h; bestShade = clearDirect - holeDirect; shadeHole = holeDirect; shadeClear = clearDirect; fixedHole = upHole;
                    }
                    c.Event("shadowfar", new { hour = h, changed = n, exact, total, upHole, holeDirect, clearDirect, pass = ABStacked.PassRectNow.ToString() });
                    Check("shadowfar-h" + h + ": the opening shows the floor below as its direct view does", total > 0 && n <= total / 50, new { changed = n, exact, total });
                },
                pre = () => StackedDraws.inDynamic = ObserveShadowRect,
                post = () =>
                {
                    StackedDraws.inDynamic = null;
                    DimOff(false);
                    if (h == 19)
                    {
                        Hour(12);
                        c.Event("shadowfar-rect", new { rectQueries, rectWrong, lastWrong, reaches });
                        Check("shadowfar: inside a lower pass the sun-shadow view rect is the pass's own, not the frame's first",
                            rectQueries > 0 && rectWrong == 0, new { rectQueries, rectWrong, lastWrong });
                    }
                },
            });
        }
        Add(new StackedStep
        {
            name = "shadowfar-nofix", band = s0 + top, centre = Up(hole, top), size = 11f, settle = 16,
            pre = () =>
            {
                Hour(bestHour < 0 ? 6 : bestHour);
                DimOff(true);
                rectQueries = rectWrong = 0;
                lastWrong = null;
                StackedDraws.inDynamic = ObserveShadowRect;
                var prefix = Harmony.GetPatchInfo(sunRect)?.Prefixes.FirstOrDefault(p =>
                    p.owner == HarmonyBoot.Harmony.Id && p.PatchMethod == fixPrefix);
                if (expectPrefix)
                    Check("shadowfar: the prefix is installed before the negative control", prefix != null);
                if (prefix == null) return;
                restoreShadowFarPrefix = () =>
                {
                    HarmonyBoot.Harmony.Patch(sunRect, prefix: new HarmonyMethod(fixPrefix, prefix.priority, prefix.before, prefix.after));
                    restoreShadowFarPrefix = null;
                };
                HarmonyBoot.Harmony.Unpatch(sunRect, fixPrefix);
            },
            check = img =>
            {
                double noFix = StackedPixels.LumaMean(img, Area(top));
                c.Event("shadowfar-pixels", new { bestHour, bestShade, shadeHole, shadeClear, fixedHole, noFix });
                Check("shadowfar: through the opening the shade is as in the direct view", Math.Abs(fixedHole - shadeHole) <= 0.5,
                    new { fixedHole, shadeHole, bestShade });
                Check("shadowfar: without the prefix a lower pass gets the wrong shadow rect",
                    rectQueries > 0 && rectWrong > 0, new { rectQueries, rectWrong, lastWrong });
                c.Event("shadowfar-nofix", new { noFix, fixedHole, same = Math.Abs(noFix - fixedHole) < 0.01 });
            },
        });
        Add(new StackedStep
        {
            name = "shadowfar-restored", band = s0 + top, centre = Up(hole, top), size = 11f, shot = false,
            pre = () =>
            {
                restoreShadowFarPrefix?.Invoke();
                DimOff(false);
                Hour(12);
                rectQueries = rectWrong = 0;
                lastWrong = null;
                StackedDraws.inDynamic = expectPrefix ? ObserveShadowRect : null;
            },
            post = () =>
            {
                StackedDraws.inDynamic = null;
                if (expectPrefix)
                    Check("shadowfar: the restored prefix uses the lower pass's shadow rect",
                        rectQueries > 0 && rectWrong == 0, new { rectQueries, rectWrong, lastWrong });
            },
        });
    }

    // brackets: the selection bracket and the targeting highlight of a thing below an opening draw over it.
    void AddBrackets()
    {
        IntVec3 g = Up(bug, -1), spot = g + new IntVec3(2, 0, 0);
        // Keep the full comparison ring above the inspect pane at smaller window sizes.
        IntVec3 centreCell = bug + IntVec3.South * 3;
        Thing item = null;
        StackedPixels.Image none = null;
        RectInt Near(float pad) { IntVec3 v = Up(spot, 1); return StackedPixels.ScreenRect(v.x - pad, v.z - pad, v.x + 1 + pad, v.z + 1 + pad); }
        Add(new StackedStep
        {
            name = "bracket-none", band = s0 + 1, centre = centreCell, size = 11f, settle = 20, ui = true,
            pre = () =>
            {
                ClearView(); // swaying plants and steam would count as changed pixels
                Lay((o, lvl) => lvl == 0 ? TerrainDefOf.WoodPlankFloor : lvl == 1 ? (o.x <= 0 ? TerrainDefOf.WoodPlankFloor : ABDefOf.AB_OpenAir) : ABDefOf.AB_OpenAir);
                item = GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Steel), spot, m);
                Find.Selector.ClearSelection();
            },
            check = img => none = img,
        });
        foreach (string what in new[] { "selected", "highlight" })
        {
            string w = what;
            Add(new StackedStep
            {
                name = "bracket-" + w, band = s0 + 1, centre = centreCell, size = 11f, settle = 20, ui = true,
                pre = () => { if (w == "selected") Find.Selector.Select(item, false, false); },
                each = () =>
                {
                    if (w != "highlight" || item == null) return;
                    MethodInfo hl = AccessTools.Method(typeof(GenDraw), "DrawTargetingHighlight_Thing");
                    hl?.Invoke(null, new object[] { item });
                },
                check = img =>
                {
                    int near = StackedPixels.Diff(none, img, Near(0.6f), 16, out int tNear, out _);
                    int ring = StackedPixels.Diff(none, img, Near(3f), 16, out int tRing, out _) - near;
                    c.Event("bracket", new { what = w, near, tNear, ring, tRing });
                    Check("bracket-" + w + ": drawn over the thing through the opening", near > 20 && ring <= near / 4, new { near, ring });
                },
                post = () => Find.Selector.ClearSelection(),
            });
        }
    }

    sealed class DrawnElsewhere : Thing
    {
        public Vector3 at;
        public override Vector3 DrawPos => at;
    }

    // offfloor: see the header.
    void AddOffFloor()
    {
        CellRect ground = b.RectOfBand(s0), upper = b.RectOfBand(s0 + 1);
        int cx = ground.CenterCell.x;
        string[] kinds = { "forbidden", "designation", "selected", "question" };
        int X(int i) => cx - 8 + 5 * i; // the last column, i = 4, stays empty
        void Floor(CellRect area, Func<IntVec3, bool> open)
        {
            foreach (IntVec3 p in area)
            {
                m.roofGrid.SetRoof(p, null);
                foreach (Thing t in p.GetThingList(m).ToList()) if (t.def.destroyable) t.Destroy(DestroyMode.Vanish);
                m.terrainGrid.SetTerrain(p, open(p) ? ABDefOf.AB_OpenAir : TerrainDefOf.WoodPlankFloor);
                m.fogGrid.Unfog(p);
            }
        }

        // Marks five rows inside one floor, seen from the floor next to it and from their own.
        foreach (string side in new[] { "south", "north" })
        {
            bool south = side == "south";
            int row = south ? ground.maxZ - 5 : upper.minZ + 5;
            int viewed = south ? s0 + 1 : s0, own = south ? s0 : s0 + 1;
            var centre = new IntVec3(cx, 0, south ? upper.minZ + 2 : ground.maxZ - 2);
            Thing forbidden = null, picked = null;
            Pawn asker = null;
            Designation mark = null;
            StackedPixels.Image offOwn = null, offOther = null;
            bool on = false;
            foreach (string view in new[] { "own-off", "other-off", "own-on", "other-on", "own-again" })
            {
                string v = view;
                bool other = v.StartsWith("other");
                Add(new StackedStep
                {
                    name = "offfloor-" + side + "-" + v, band = other ? viewed : own, centre = centre, size = 22f, ui = true,
                    settle = v.EndsWith("off") ? 40 : 200, // designations and pawns throw flecks
                    pre = () =>
                    {
                        if (v == "own-off")
                        {
                            Floor(new CellRect(cx - 14, ground.maxZ - 13, 30, 14), _ => false);
                            Floor(new CellRect(cx - 14, upper.minZ, 30, 14), _ => false);
                            forbidden = Spawn(m, "Steel", new IntVec3(X(0), 0, row));
                            picked = Spawn(m, "Steel", new IntVec3(X(2), 0, row));
                            asker = Colonist(new IntVec3(X(3), 0, row), true);
                            mark = new Designation(new IntVec3(X(1), 0, row), DesignationDefOf.Mine);
                        }
                        if (v != "own-on") return;
                        on = true;
                        forbidden.SetForbidden(true, false);
                        m.designationManager.AddDesignation(mark);
                        Find.Selector.Select(picked, false, false);
                    },
                    each = () => { if (on) m.overlayDrawer.DrawOverlay(asker, OverlayTypes.QuestionMark); },
                    check = img =>
                    {
                        if (v == "own-off") { offOwn = img; return; }
                        if (v == "other-off") { offOther = img; return; }
                        for (int i = 0; i <= kinds.Length; i++)
                        {
                            string kind = i < kinds.Length ? kinds[i] : "empty";
                            int changed = StackedPixels.Diff(other ? offOther : offOwn, img,
                                StackedPixels.ScreenRect(X(i) - 0.5f, row - 0.5f, X(i) + 1.9f, row + 1.9f), 8, out int total, out _);
                            c.Event("offfloor", new { side, view = v, kind, changed, total });
                            bool shown = !other && i < kinds.Length;
                            Check("offfloor-" + side + "-" + v + ": " + kind + (shown ? " shows on its own floor" : " is not drawn"),
                                total > 0 && (shown ? changed > 20 : changed == 0), new { changed, total });
                        }
                    },
                    post = () =>
                    {
                        if (v != "own-again") return;
                        on = false;
                        Find.Selector.ClearSelection();
                        m.designationManager.RemoveDesignation(mark);
                        forbidden.Destroy(); picked.Destroy(); asker.Destroy();
                    },
                });
            }
        }

        // Another map drawn during this one's frame, as Vehicle Map Framework does, keeps its marks.
        Add(new StackedStep
        {
            name = "offfloor-othermap", band = s0 + 1, centre = upper.CenterCell, size = 22f, shot = false,
            check = _ =>
            {
                Map other = StackedFixture.Other;
                IntVec3 cell = other.Center;
                Thing item = GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Steel), cell, other);
                other.overlayDrawer.DrawOverlay(item, OverlayTypes.BrokenDown);
                var queued = (Dictionary<Thing, OverlayTypes>)AccessTools.Field(typeof(OverlayDrawer), "overlaysToDraw").GetValue(other.overlayDrawer);
                queued.TryGetValue(item, out OverlayTypes flags);
                queued.Remove(item);
                var mark = new Designation(cell, DesignationDefOf.Mine);
                other.designationManager.AddDesignation(mark);
                AccessTools.Method(typeof(DesignationManager), "CalculateCellDesignationDrawMatricies").Invoke(other.designationManager, new object[] { mark.def });
                var batch = (DefMap<DesignationDef, List<Matrix4x4[]>>)AccessTools.Field(typeof(DesignationManager), "cellDesignationDrawMatricies").GetValue(other.designationManager);
                Vector3 at = batch[mark.def][0][0].GetColumn(3);
                other.designationManager.RemoveDesignation(mark);
                item.Destroy();
                c.Event("offfloor-othermap", new { flags = flags.ToString(), at = at.ToString(), cell = cell.ToString(), viewedFrom = upper.minZ });
                Check("offfloor: another map's icons and designations are not filtered by this map's floor",
                    cell.z < upper.minZ && (flags & OverlayTypes.BrokenDown) != 0 && at.ToIntVec3() == cell, new { flags = flags.ToString(), at = at.ToString() });
            },
        });

        // The whole floor on screen: the opening and the pawn's real place are both in view.
        int path = ground.maxZ - 4;
        var all = new IntVec3(cx, 0, upper.CenterCell.z);
        HighlightStyleMode style = Prefs.HighlightStyleMode;
        StackedPixels.Image plain = null;
        Pawn walker = null;
        int drawn = 0, hidden = 0, trailing = 0, wrong = 0;
        string firstWrong = null;
        int lastFrame = -1;
        DotHighlightDisplayMode dots = Prefs.DotHighlightDisplayMode;
        StackedPixels.Image undotted = null;
        foreach (string step in new[] { "plain", "pawn", "dot", "walk" })
        {
            string k = step;
            Add(new StackedStep
            {
                name = "offfloor-" + k, band = s0 + 1, centre = all, size = 60f, ui = true, settle = k == "walk" ? 400 : 30,
                pre = () =>
                {
                    if (k == "plain")
                    {
                        Floor(new CellRect(cx - 14, ground.maxZ - 13, 30, 14), _ => false);
                        // Every other cell of the pawn's path is under an opening.
                        Floor(new CellRect(cx - 14, upper.maxZ - 13, 30, 14), p => p.z == path + b.Slot && ((p.x - cx) & 1) == 0);
                    }
                    Prefs.HighlightStyleMode = HighlightStyleMode.Dots;
                    Prefs.DotHighlightDisplayMode = k == "dot" ? DotHighlightDisplayMode.HighlightAll : DotHighlightDisplayMode.None;
                    if (k == "pawn") walker = Colonist(new IntVec3(cx, 0, path), true);
                    if (k != "walk") return;
                    walker.jobs.StartJob(JobMaker.MakeJob(JobDefOf.Goto, new IntVec3(cx + 12, 0, path)), JobCondition.InterruptForced);
                    Find.TickManager.CurTimeSpeed = TimeSpeed.Normal;
                },
                each = () =>
                {
                    if (k != "walk" || lastFrame == Time.frameCount) return;
                    lastFrame = Time.frameCount;
                    Vector2 label = GenMapUI.LabelDrawPosFor(walker, -0.6f);
                    Vector3 draw = walker.DrawPos;
                    bool open = ((walker.Position.x - cx) & 1) == 0;
                    Vector2 want = Find.Camera.WorldToScreenPoint(draw + new Vector3(0f, 0f, b.Slot - 0.6f)) / Prefs.UIScale;
                    want.y = UI.screenHeight - want.y;
                    bool ok = open ? (label - want).magnitude < 1f : !new Rect(0f, 0f, UI.screenWidth, UI.screenHeight).Contains(label);
                    if (open) drawn++; else hidden++;
                    if (open && draw.ToIntVec3() != walker.Position) trailing++;
                    if (ok) return;
                    wrong++;
                    firstWrong = firstWrong ?? new { walker.Position, draw, label, want }.ToString();
                },
                check = img =>
                {
                    if (k == "plain") { plain = img; return; }
                    if (k == "pawn")
                    {
                        undotted = img;
                        // A thing aboard a drawn vehicle is on another map: only its drawn position says where it is.
                        var aboard = new DrawnElsewhere { def = ThingDefOf.Steel, at = new IntVec3(cx, 0, path).ToVector3Shifted() };
                        bool open = ABBelowOverlays.ShownInView(aboard, out int lift);
                        aboard.at.x += 1f;
                        bool covered = ABBelowOverlays.ShownInView(aboard, out _);
                        Check("offfloor: marks of a thing aboard a vehicle follow its drawn position",
                            aboard.Map != m && open && lift == b.Slot && !covered, new { open, lift, covered });
                        return;
                    }
                    if (k == "dot")
                    {
                        int At(int z) => StackedPixels.Diff(z == path ? plain : undotted, img, StackedPixels.ScreenRect(cx - 1, z - 1, cx + 2, z + 2), 8, out _, out _);
                        int below = At(path), opening = At(path + b.Slot);
                        c.Event("offfloor-dot", new { below, opening });
                        Check("offfloor: a pawn's dot shows at the opening, and neither it nor the name past the edge", below == 0 && opening > 20, new { below, opening });
                        return;
                    }
                    c.Event("offfloor-walk", new { drawn, hidden, trailing, wrong, firstWrong });
                    Check("offfloor: a walking pawn's name stays at the opening it is seen through",
                        trailing > 0 && hidden > 0 && wrong == 0, new { drawn, hidden, trailing, wrong, firstWrong });
                },
                post = () =>
                {
                    Prefs.HighlightStyleMode = style;
                    Prefs.DotHighlightDisplayMode = dots;
                    if (k == "walk") walker.Destroy();
                },
            });
        }
    }

    // uiseam: see the header.
    void AddUiSeam()
    {
        CellRect lower = b.RectOfBand(s0), upper = b.RectOfBand(s0 + 1);
        IntVec3 g = new IntVec3(lower.CenterCell.x, 0, lower.maxZ);
        var cells = new[] { g, g + IntVec3.East * 4, g + IntVec3.East * 8, g + IntVec3.East * 12 };
        string[] names = { "haul", "paint-floor", "paint-building", "control" };
        ColorDef paint = DefDatabase<ColorDef>.AllDefsListForReading.OrderByDescending(cd => cd.color.r - cd.color.g - cd.color.b).First();
        var marks = new List<Designation>();
        // The whole band on screen (vanilla's zoom reaches about 120 rows) puts the opening over that row in view.
        bool wide = b.bandHeight <= 110;
        var views = new List<(string name, int band, IntVec3 centre, float size, int shift, bool shown)>
        {
            ("south", s0 + 1, new IntVec3(g.x, 0, upper.minZ), 11f, 0, false),
            ("direct", s0, g, 11f, 0, true),
        };
        if (wide) views.Insert(0, ("opening", s0 + 1, new IntVec3(g.x, 0, upper.minZ + b.bandHeight / 2), b.bandHeight / 2f, 1, false));
        c.Event("uiseam-views", new { bandHeight = b.bandHeight, wide, row = g.z });
        bool first = true;
        foreach (var (view, band, centre, size, shift, shown) in views)
        {
            string v = view;
            int sh = shift;
            bool sw = shown;
            StackedPixels.Image off = null;
            Add(new StackedStep
            {
                name = "uiseam-" + v + "-off", band = band, centre = centre, size = size, settle = 70,
                pre = () =>
                {
                    if (!first) return;
                    first = false;
                    // Floor 0's top three rows: wood, under open air on +1.
                    foreach (IntVec3 p in new CellRect(g.x - 3, g.z - 2, 20, 3))
                        foreach (IntVec3 q in new[] { p, Up(p, 1) })
                        {
                            m.roofGrid.SetRoof(q, null);
                            foreach (Thing t in q.GetThingList(m).ToList()) if (t.def.destroyable) t.Destroy(DestroyMode.Vanish);
                            m.terrainGrid.SetTerrain(q, q == p ? TerrainDefOf.WoodPlankFloor : ABDefOf.AB_OpenAir);
                            m.fogGrid.Unfog(q);
                        }
                    Thing chunk = Spawn(m, "ChunkGranite", cells[0]);
                    Thing wall = Spawn(m, "Wall", cells[2], ThingDefOf.WoodLog);
                    marks.Add(new Designation(chunk, DesignationDefOf.Haul));
                    marks.Add(new Designation(cells[1], DefDatabase<DesignationDef>.GetNamed("PaintFloor"), paint));
                    marks.Add(new Designation(wall, DefDatabase<DesignationDef>.GetNamed("PaintBuilding"), paint));
                },
                check = img => off = img,
            });
            Add(new StackedStep
            {
                // The designations throw meta puffs (flecks); they are gone after about two seconds.
                name = "uiseam-" + v + "-on", band = band, centre = centre, size = size, settle = 230,
                pre = () => { foreach (Designation d in marks) m.designationManager.AddDesignation(d); },
                check = img =>
                {
                    for (int i = 0; i < cells.Length; i++)
                    {
                        int changed = StackedPixels.Diff(off, img, StackedPixels.Cells(CellRect.SingleCell(Up(cells[i], sh)), 0f), 3, out int total, out _);
                        c.Event("uiseam", new { view = v, mark = names[i], changed, total, rect = Find.CameraDriver.CurrentViewRect.ToString() });
                        bool compared = total > 0 && changed >= 0;
                        if (i == 3) Check("uiseam-" + v + ": the unmarked cell does not change", compared && changed == 0, new { changed, total });
                        else if (sw) Check("uiseam-" + names[i] + ": shows when its own floor is viewed", compared && changed > total / 10, new { changed, total });
                        else Check("uiseam-" + names[i] + ": a mark on the floor below's top row is not drawn " + (v == "south" ? "past the viewed floor's south edge" : "through the opening"),
                            compared && changed <= total / 50, new { changed, total });
                    }
                },
                post = () => { foreach (Designation d in marks) m.designationManager.RemoveDesignation(d); },
            });
        }
    }

    // uimarks: see the header.
    void AddUiMarks()
    {
        IntVec3 g = Up(bug, -1);
        IntVec3 rock = g + new IntVec3(1, 0, 1), item = g + new IntVec3(1, 0, -2), zone = g + new IntVec3(3, 0, 2);
        IntVec3 forbidAt = g + new IntVec3(0, 0, -3), shellAt = g + new IntVec3(0, 0, 3), warnAt = g + new IntVec3(2, 0, -1);
        CellRect home = CellRect.FromLimits(g.x + 3, g.z - 2, g.x + 3, g.z);
        Thing steel = null, forbidden = null, shell = null;
        Zone_Stockpile pile = null;
        bool marks = false, area = false;
        bool odyssey = ModsConfig.OdysseyActive;
        // Odyssey's warning icon needs a vacuum map; this draws it the way VacuumComponent.MapComponentDraw does.
        Material warningMat = (Material)AccessTools.Field(typeof(VacuumComponent), "IntWarningMat").GetValue(null);
        var warnRows = new List<Matrix4x4> { Matrix4x4.Translate(warnAt.ToVector3ShiftedWithAltitude(AltitudeLayer.MapDataOverlay)) };
        // Which picture each mark is in, the pixel tolerance, the region's inset, the share of the region a
        // shown mark must change (1/shown) and what is expected: "viewed" marks show only for their own
        // floor, "both" show from above too, "report" is not checked. The mine icon over rock is faint: it
        // changes pixels by 3 to 8 levels. The forbidden X covers about 7% of its cell.
        var regions = new List<(string name, CellRect r, bool areaStep, int tolerance, float inset, int shown, string expect)>
        {
            ("designation", CellRect.SingleCell(rock), false, 2, 0.2f, 10, "viewed"),
            ("overlay", CellRect.SingleCell(item), false, 16, 0.2f, 10, "viewed"),
            ("forbidden", CellRect.SingleCell(forbidAt), false, 16, 0f, 20, "viewed"),
            ("wick", CellRect.SingleCell(shellAt), false, 16, 0.2f, 10, "both"),
            ("zone", CellRect.SingleCell(zone), false, 2, 0.2f, 10, "report"),
            ("area", home, true, 16, 0.2f, 10, "viewed"),
        };
        if (odyssey) regions.Add(("vacuum-warning", CellRect.SingleCell(warnAt), false, 16, 0.2f, 10, "viewed"));
        void Marks(bool on)
        {
            marks = on;
            forbidden.SetForbidden(on, false);
            if (on)
            {
                m.designationManager.AddDesignation(new Designation(rock, DesignationDefOf.Mine));
                pile = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, m.zoneManager);
                m.zoneManager.RegisterZone(pile);
                pile.AddCell(zone);
                shell.TryGetComp<CompExplosive>().StartWick();
            }
            else
            {
                m.designationManager.TryRemoveDesignation(rock, DesignationDefOf.Mine);
                pile?.Delete();
                pile = null;
                shell.TryGetComp<CompExplosive>().StopWick();
            }
        }
        void Each()
        {
            if (marks)
            {
                m.overlayDrawer.DrawOverlay(steel, OverlayTypes.BrokenDown);
                // Keep the shell's wick lit without letting it go off.
                shell.TryGetComp<CompExplosive>().wickTicksLeft = 100000;
            }
            if (area) m.areaManager.Home.MarkForDraw();
        }
        foreach (var (view, band, centre, k) in new[] { ("up1", s0 + 1, bug, 1), ("direct", s0, g, 0) })
        {
            StackedPixels.Image off = null;
            string v = view;
            int kk = k;
            Add(new StackedStep
            {
                name = "uimarks-" + v + "-off", band = band, centre = centre, size = 11f, settle = kk == 1 ? 40 : 20, ui = true,
                pre = () =>
                {
                    if (kk == 1)
                    {
                        Lay((o, lvl) => lvl == 0 ? TerrainDefOf.WoodPlankFloor : lvl == 1 ? (o.x <= -2 ? TerrainDefOf.WoodPlankFloor : ABDefOf.AB_OpenAir) : ABDefOf.AB_OpenAir);
                        GenSpawn.Spawn(ThingDefOf.Granite, rock, m);
                        steel = GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Steel), item, m);
                        steel.SetForbidden(false, false);
                        forbidden = GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Steel), forbidAt, m);
                        forbidden.SetForbidden(false, false);
                        shell = GenSpawn.Spawn(ThingMaker.MakeThing(DefDatabase<ThingDef>.GetNamed("Shell_HighExplosive")), shellAt, m);
                        shell.SetForbidden(false, false);
                        foreach (IntVec3 h in home) m.areaManager.Home[h] = true;
                        if (odyssey)
                        {
                            StackedDraws.Install();
                            StackedDraws.afterMap = () => { if (marks) Graphics.DrawMeshInstanced(MeshPool.plane08, 0, warningMat, warnRows); };
                        }
                    }
                },
                check = img => off = img,
            });
            foreach (bool areaStep in new[] { false, true })
            {
                bool a = areaStep;
                Add(new StackedStep
                {
                    // The designation throws meta puffs (flecks); they are gone after about two seconds.
                    name = "uimarks-" + v + (a ? "-area" : "-on"), band = band, centre = centre, size = 11f, settle = a ? 20 : 240, ui = true,
                    pre = () =>
                    {
                        if (a) area = true; else Marks(true);
                        ABStackedWaylith.LogStrayNames = true; ABStackedWaylith.StrayNames.Clear(); ABStackedWaylith.ViewOnlyNames.Clear();
                    },
                    each = Each,
                    check = img =>
                    {
                        ABStackedWaylith.LogStrayNames = false;
                        c.Event("uimarks-names", new { view = v, area = a, odyssey, strays = ABStackedWaylith.StrayNames.ToArray(), viewOnly = ABStackedWaylith.ViewOnlyNames.ToArray() });
                        foreach (var (name, r, inArea, tolerance, inset, shown, expect) in regions)
                        {
                            if (inArea != a) continue;
                            int changed = StackedPixels.Diff(off, img, StackedPixels.Cells(r.MovedBy(step.ToIntVec2 * kk), inset), tolerance, out int total, out _);
                            c.Event("uimarks", new { view = v, mark = name, changed, total, expect });
                            if (expect == "report") continue;
                            // A comparison that could not be made (no image, empty region) passes nothing.
                            bool compared = total > 0 && changed >= 0;
                            if (kk == 0 || expect == "both") Check("uimarks-" + name + ": shows " + (kk == 0 ? "when its own floor is viewed" : "through the opening from +1"), compared && changed > total / shown, new { changed, total });
                            else Check("uimarks-" + name + ": a mark on the floor below is not drawn through the opening", compared && changed <= total / 50, new { changed, total });
                        }
                    },
                    post = () => { if (a) area = false; else Marks(false); },
                });
            }
        }
        Add(new StackedStep
        {
            name = "uimarks-end", band = s0, centre = g, settle = 2, shot = false,
            pre = () => { if (odyssey) StackedDraws.afterMap = null; shell?.Destroy(DestroyMode.Vanish); },
        });
    }

    // uilayers: see the header.
    void AddUiLayers()
    {
        IntVec3 g = Up(bug, -1);
        IntVec3 O(int x, int z) => g + new IntVec3(x, 0, z);
        IntVec3 zoneAt = O(3, 2), planAt = O(2, 3), conduitAt = O(4, 0);
        Zone_Stockpile pile = null;
        Plan plan = null;
        // Mod pipes, one per pipe kind and mod, at the opening's west column, a row in from the laid
        // area's edge: grass swaying in from outside it would change the pipe's cell.
        string Kind(ThingDef d) => d.comps.Select(cp => cp.GetType().Name).FirstOrDefault(n => n.Contains("Pipe") || n.Contains("AirFlow") || n.Contains("Resource"));
        List<ThingDef> pipes = DefDatabase<ThingDef>.AllDefs
            .Where(d => d.designationCategory != null && d.modContentPack != null && !d.modContentPack.IsOfficialMod && d.size.x == 1 && d.size.z == 1
                && d.modContentPack.PackageId.ToLowerInvariant() != "astryl.asabovesobelow2" && Kind(d) != null)
            .GroupBy(d => Kind(d) + "/" + d.modContentPack.PackageId).Select(gr => gr.First()).Take(6).ToList();
        var tools = new List<(string name, CellRect r, Func<Designator> make)> { ("power", CellRect.SingleCell(conduitAt), () => new Designator_Build(ThingDefOf.PowerConduit)) };
        for (int i = 0; i < pipes.Count; i++)
        {
            ThingDef d = pipes[i];
            tools.Add(("pipe-" + d.defName, CellRect.SingleCell(O(-1, -3 + i)), () => new Designator_Build(d)));
        }
        Type gatesType = AccessTools.TypeByName("AsAboveSoBelow.ABStackedUiLayers");
        // Picks a designator without its Selected hooks, which would also play a sound and open tutorials.
        void Select(Designator des) => AccessTools.Field(typeof(DesignatorManager), "selectedDesignator").SetValue(Find.DesignatorManager, des);
        Add(new StackedStep
        {
            name = "uilayers-setup", band = s0 + 1, centre = bug, size = 11f, settle = 20, ui = true, shot = false,
            pre = () =>
            {
                Lay((o, lvl) => lvl == 0 ? TerrainDefOf.WoodPlankFloor : lvl == 1 ? (o.x <= -2 ? TerrainDefOf.WoodPlankFloor : ABDefOf.AB_OpenAir) : ABDefOf.AB_OpenAir);
                for (int z = -1; z <= 1; z++) GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.PowerConduit), O(4, z), m).SetFaction(Faction.OfPlayer);
                for (int i = 0; i < pipes.Count; i++)
                {
                    Thing t = ThingMaker.MakeThing(pipes[i], pipes[i].MadeFromStuff ? GenStuff.DefaultStuffFor(pipes[i]) : null);
                    GenSpawn.Spawn(t, O(-1, -3 + i), m);
                    t.SetFaction(Faction.OfPlayer);
                }
                // World art for the layer comparison: water (shore layers), substructure (Odyssey and mod hull layers).
                foreach (IntVec3 p in CellRect.FromLimits(g.x + 1, g.z - 4, g.x + 2, g.z - 4)) m.terrainGrid.SetTerrain(p, TerrainDefOf.WaterShallow);
                foreach (string f in new[] { "Substructure", "TransparentFoundation_Substructure" })
                {
                    TerrainDef fd = DefDatabase<TerrainDef>.GetNamedSilentFail(f);
                    if (fd == null) continue;
                    foreach (IntVec3 p in CellRect.FromLimits(g.x + (f == "Substructure" ? 3 : 0), g.z + 3, g.x + (f == "Substructure" ? 4 : 1), g.z + 4))
                        if (p != planAt)
                        {
                            // A foundation goes on a cell with no under terrain.
                            m.terrainGrid.SetTerrain(p, TerrainDefOf.Soil);
                            m.terrainGrid.SetFoundation(p, fd);
                        }
                }
                c.Event("uilayers-pipes", pipes.Select(d => d.defName + " (" + d.modContentPack.PackageId + ")").ToArray());
            },
        });
        void Marks(bool on)
        {
            if (on)
            {
                pile = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, m.zoneManager);
                m.zoneManager.RegisterZone(pile);
                pile.AddCell(zoneAt);
                plan = new Plan(DefDatabase<ColorDef>.AllDefs.First(), m.planManager);
                plan.AddCell(planAt);
            }
            else
            {
                pile?.Delete();
                plan?.Delete(false);
                pile = null; plan = null;
            }
        }
        foreach (var (view, band, centre, k) in new[] { ("up1", s0 + 1, bug, 1), ("direct", s0, g, 0) })
        {
            StackedPixels.Image off = null;
            string v = view;
            int kk = k;
            // The zone tint is faint (alpha 0.09): through the opening it changes pixels by a few levels.
            void Compare(StackedPixels.Image img, string mark, CellRect r, int tolerance = 16)
            {
                int changed = StackedPixels.Diff(off, img, StackedPixels.Cells(r.MovedBy(step.ToIntVec2 * kk)), tolerance, out int total, out _);
                c.Event("uilayers", new { view = v, mark, changed, total });
                bool compared = total > 0 && changed >= 0;
                if (kk == 0) Check("uilayers-" + mark + ": shows when its own floor is viewed", compared && changed > total / 10, new { changed, total });
                else Check("uilayers-" + mark + ": not drawn through the opening from +1", compared && changed <= total / 50, new { changed, total });
            }
            Add(new StackedStep { name = "uilayers-" + v + "-off", band = band, centre = centre, size = 11f, settle = 30, ui = true, check = img => off = img });
            Add(new StackedStep
            {
                name = "uilayers-" + v + "-marks", band = band, centre = centre, size = 11f, settle = 30, ui = true,
                pre = () => Marks(true),
                check = img => { Compare(img, "zone", CellRect.SingleCell(zoneAt), 2); Compare(img, "plan", CellRect.SingleCell(planAt)); },
                post = () => Marks(false),
            });
            foreach (var (name, r, make) in tools)
            {
                string n = name;
                CellRect rr = r;
                Func<Designator> mk = make;
                Add(new StackedStep
                {
                    name = "uilayers-" + v + "-" + n, band = band, centre = centre, size = 11f, settle = 30, ui = true,
                    pre = () =>
                    {
                        Select(mk());
                        ABStackedWaylith.LogStrayNames = true; ABStackedWaylith.StrayNames.Clear();
                    },
                    check = img =>
                    {
                        ABStackedWaylith.LogStrayNames = false;
                        Compare(img, n, rr);
                        if (kk == 1)
                            Check("uilayers-" + n + ": the placement line is not copied into the floor below's image", !ABStackedWaylith.StrayNames.Contains("MetaOverlay_ThingLine"), ABStackedWaylith.StrayNames.ToArray());
                    },
                    post = () => Select(null),
                });
            }
        }
        // The gates inside and around the lower passes, with every gate on.
        void GatesOn()
        {
            Select(new Designator_Build(ThingDefOf.PowerConduit));
            Find.PlaySettings.showZones = true;
            DebugViewSettings.drawWorldOverlays = true;
        }
        Add(new StackedStep
        {
            name = "uilayers-gates", band = s0 + 1, centre = bug, size = 11f, settle = 60, ui = true, shot = false,
            pre = () => { GatesOn(); StackedUiGates.Install(); StackedUiGates.Reset(); },
            each = () => { OverlayDrawHandler.DrawPowerGridOverlayThisFrame(); OverlayDrawHandler.DrawZonesThisFrame(); },
            check = _ =>
            {
                c.Event("uilayers-gates", StackedUiGates.Report());
                Check("uilayers-gates: every lower pass sees the UI gates off", StackedUiGates.passes > 0 && StackedUiGates.openInPass == 0, StackedUiGates.Report());
                Check("uilayers-gates: the gates have their own values after each pass", StackedUiGates.calls > 0 && StackedUiGates.changed == 0, StackedUiGates.Report());
            },
        });
        Add(new StackedStep
        {
            name = "uilayers-gates-throw", band = s0 + 1, centre = bug, size = 11f, settle = 20, ui = true, shot = false,
            pre = () => { StackedUiGates.Reset(); StackedUiGates.throwOnce = true; },
            each = () => { OverlayDrawHandler.DrawPowerGridOverlayThisFrame(); OverlayDrawHandler.DrawZonesThisFrame(); },
            check = _ =>
            {
                c.Event("uilayers-gates-throw", StackedUiGates.Report());
                Check("uilayers-gates: after a pass that throws, the gates have their own values", StackedUiGates.thrown == 1 && StackedUiGates.calls > 0 && StackedUiGates.changed == 0, StackedUiGates.Report());
            },
            post = () => { Rendering(true); Select(null); },
        });
        // Each layer's draws into the floor below's image, old behaviour (gates left alone) against new.
        Dictionary<string, double> before = null;
        int framesBefore = 0;
        Add(new StackedStep
        {
            name = "uilayers-layers-old", band = s0 + 1, centre = bug, size = 11f, settle = 60, ui = true, shot = false,
            pre = () =>
            {
                Marks(true); GatesOn(); ABStackedWaylith.Keep = false;
                StackedUiGates.Install(); StackedUiGates.keepGates = true; StackedLayerDraws.Install(); StackedLayerDraws.Reset();
            },
            each = () => OverlayDrawHandler.DrawPowerGridOverlayThisFrame(),
            check = _ =>
            {
                before = StackedLayerDraws.PerFrame(); framesBefore = StackedLayerDraws.Frames;
                c.Event("uilayers-layers-area", new { pass = ABStacked.PassRectNow.ToString(), view = Find.CameraDriver.CurrentViewRect.ToString(), zoneAt = zoneAt.ToString(), planAt = planAt.ToString() });
            },
        });
        Add(new StackedStep
        {
            name = "uilayers-layers-new", band = s0 + 1, centre = bug, size = 11f, settle = 60, ui = true, shot = false,
            pre = () => { StackedUiGates.keepGates = false; StackedLayerDraws.Reset(); },
            each = () => OverlayDrawHandler.DrawPowerGridOverlayThisFrame(),
            check = _ =>
            {
                Dictionary<string, double> after = StackedLayerDraws.PerFrame();
                var ui = new HashSet<string> { "Verse.SectionLayer_Zones", "Verse.SectionLayer_Plans", "RimWorld.SectionLayer_ThingsPowerGrid" };
                var rows = before.Keys.Union(after.Keys).OrderBy(x => x).Select(t => new { type = t, old = before.TryGetValue(t, out double o) ? o : 0, now = after.TryGetValue(t, out double a) ? a : 0 }).ToList();
                c.Event("uilayers-layers", new { gates = gatesType != null, rows });
                var changedWorld = rows.Where(x => !ui.Contains(x.type) && Math.Abs(x.old - x.now) > 0.5).ToList();
                // Floor 0's ground and its conduits and pipes: drawn both times, or nothing was recorded.
                var world = new[] { "Verse.SectionLayer_Terrain", "Verse.SectionLayer_ThingsGeneral" };
                var missingWorld = world.Where(t => !rows.Any(x => x.type == t && x.old > 0.5 && x.now > 0.5)).ToList();
                var shownUi = ui.Where(t => !rows.Any(x => x.type == t && x.old > 0.5 && x.now < 0.5)).ToList();
                var counted = new { oldFrames = framesBefore, newFrames = StackedLayerDraws.Frames, oldDraws = before.Values.Sum(), newDraws = after.Values.Sum() };
                c.Event("uilayers-layers-counted", counted);
                bool recorded = framesBefore > 0 && StackedLayerDraws.Frames > 0 && counted.oldDraws > 0 && counted.newDraws > 0;
                Check("uilayers-layers: every other layer draws the same into the floor below", gatesType != null && recorded && missingWorld.Count == 0 && changedWorld.Count == 0,
                    new { counted, missingWorld, changedWorld });
                Check("uilayers-layers: zones, plans and the power grid draw before and not after", gatesType != null && recorded && shownUi.Count == 0, new { counted, shownUi });
            },
            post = () => { Marks(false); Select(null); ABStackedWaylith.Keep = true; StackedLayerDraws.Reset(); },
        });
        // A zone and a plan added on floor 0 while it is seen from +1, then floor 0 viewed; then the
        // same for their removal. The lower pass must not leave their layers stale.
        StackedPixels.Image bare = null;
        void Stale(string what, bool add)
        {
            int n = 0;
            var passMs = new List<double>();
            Add(new StackedStep
            {
                name = "uilayers-stale-up1-" + what, band = s0 + 1, centre = bug, size = 11f, settle = 60, ui = true, shot = false,
                pre = () => { n = 0; passMs.Clear(); },
                // Mid-settle, so lower passes run both before and after the change. Each frame's
                // last pass time is kept: the frames after the change rebuild the dirty section.
                each = () =>
                {
                    passMs.Add(ABStacked.LastPassTicks * 1000.0 / Stopwatch.Frequency);
                    if (++n == 15) Marks(add);
                },
                check = _ =>
                {
                    var rest = passMs.Skip(5).OrderBy(x => x).ToList();
                    c.Event("uilayers-stale-cost", new { what, median = rest.Count > 0 ? rest[rest.Count / 2] : 0, around = passMs.Skip(13).Take(6).Select(x => Math.Round(x, 3)).ToArray() });
                },
            });
            Add(new StackedStep
            {
                name = "uilayers-stale-direct-" + what, band = s0, centre = g, size = 11f, settle = 60, ui = true,
                check = img =>
                {
                    foreach (var (mark, at, tol) in new[] { ("zone", zoneAt, 2), ("plan", planAt, 16) })
                    {
                        int changed = StackedPixels.Diff(bare, img, StackedPixels.Cells(CellRect.SingleCell(at)), tol, out int total, out _);
                        c.Event("uilayers-stale", new { what, mark, changed, total });
                        Check("uilayers-stale: a " + mark + " " + what + " from +1 " + (add ? "shows" : "is gone") + " when its floor is viewed",
                            total > 0 && changed >= 0 && (changed > total / 10) == add, new { changed, total });
                    }
                },
            });
        }
        // Another mesh change in those cells rebuilds every layer still marked dirty, so each case
        // starts from what the cells really hold, whichever build runs.
        void Refresh()
        {
            m.mapDrawer.MapMeshDirty(zoneAt, (ulong)MapMeshFlagDefOf.Things);
            m.mapDrawer.MapMeshDirty(planAt, (ulong)MapMeshFlagDefOf.Things);
        }
        Add(new StackedStep { name = "uilayers-stale-direct-bare", band = s0, centre = g, size = 11f, settle = 30, ui = true, pre = Refresh, check = img => bare = img });
        Stale("added", true);
        Add(new StackedStep { name = "uilayers-stale-direct-refresh", band = s0, centre = g, size = 11f, settle = 30, ui = true, shot = false, pre = Refresh });
        Stale("removed", false);
        Add(new StackedStep
        {
            name = "uilayers-gravship-marker", band = s0, centre = g, settle = 2, shot = false,
            check = _ =>
            {
                // Odyssey's landing outline needs a launched gravship to draw, so only the patch is checked.
                MethodInfo drawAt = AccessTools.DeclaredMethod(typeof(GravshipLandingMarker), "DrawAt");
                var owners = drawAt == null ? new string[0] : Harmony.GetPatchInfo(drawAt)?.Prefixes.Select(x => x.owner).ToArray() ?? new string[0];
                Check("uilayers-gravship-marker: the landing outline's draw is skipped in lower passes", owners.Contains(HarmonyBoot.Harmony.Id), owners);
            },
        });
        // The set's hooks come off, so later sets keep section items again (a patch on the draw path turns keeping off).
        Add(new StackedStep
        {
            name = "uilayers-end", band = s0 + 1, centre = bug, size = 11f, settle = 150, ui = true, shot = false,
            pre = () => { StackedUiGates.Uninstall(); StackedLayerDraws.Uninstall(); },
            check = _ => Check("uilayers-end: the set's hooks are gone and lower floors are kept again",
                !Harmony.GetAllPatchedMethods().Any(mb => Harmony.GetPatchInfo(mb).Owners.Any(o => o == StackedUiGates.HarmonyId || o == StackedLayerDraws.HarmonyId))
                && ABStackedWaylith.KeepOff.Length == 0 && KeptNow() > 0,
                new { ABStackedWaylith.KeepOff, kept = KeptNow() }),
        });
    }

    // Water ripple contrast through openings compared with the directly viewed floor.
    void AddWater()
    {
        IntVec3 g = Up(bug, -1);
        TerrainDef moving = c.Def<TerrainDef>("WaterMovingShallow");
        TerrainDef Band(IntVec3 o) => o.x <= -3 ? TerrainDefOf.WaterDeep : o.x <= -1 ? TerrainDefOf.WaterShallow : o.x <= 1 ? moving : TerrainDefOf.Soil;
        var regions = new (string name, CellRect r)[]
        {
            ("deep", CellRect.FromLimits(g.x - 4, g.z - 3, g.x - 3, g.z + 3)),
            ("shallow", CellRect.FromLimits(g.x - 2, g.z - 3, g.x - 1, g.z + 3)),
            ("moving", CellRect.FromLimits(g.x, g.z - 3, g.x + 1, g.z + 3)),
            ("shore", CellRect.FromLimits(g.x + 1, g.z - 3, g.x + 2, g.z + 3)),
        };
        double Contrast(StackedPixels.Image image, CellRect region, int up) =>
            StackedPixels.LocalLumaContrast(image, StackedPixels.Cells(region.MovedBy(step.ToIntVec2 * up)));

        void Match(string label, double actual, double direct)
        {
            // Adjacent pixels measure ripples within one terrain, with room for a different
            // animation frame. A flat height field leaves only the fine terrain noise.
            Check(label, direct > 0.2 && actual >= direct * 0.70 && actual <= direct * 1.40,
                new { actual, direct });
        }

        double noonDeep = 0;
        foreach (int h in new[] { 12, 22 })
        {
            var direct = new Dictionary<string, double>();
            foreach (int k in new[] { 0, 1, 3 })
            {
                if (k > ups) continue;
                Add(new StackedStep
                {
                    name = "water-h" + h + "-k" + k, band = s0 + k, centre = Up(bug, k - 1), size = 11f, settle = k == 0 && h == 12 ? 60 : 30,
                    pre = () =>
                    {
                        DimOff(true);
                        if (k == 0 && h == 12)
                        {
                            Lay((o, lvl) => lvl == 0 ? Band(o) : ABDefOf.AB_OpenAir);
                            m.mapDrawer.RegenerateEverythingNow();
                            Check("water fixture has moving terrain with a depth material",
                                moving.IsRiver && moving.waterDepthMaterial != null && g.GetTerrain(m) == moving);
                        }
                        Hour(h);
                    },
                    check = img =>
                    {
                        var contrast = regions.ToDictionary(region => region.name, region => Contrast(img, region.r, k));
                        c.Event("water", new { hour = h, up = k, contrast, flowMap = m.waterInfo.riverFlowMap?.Count ?? 0 });
                        foreach (string name in new[] { "deep", "shallow", "moving" })
                        {
                            if (k == 0)
                                direct[name] = contrast[name];
                            else
                                Match($"water h{h} k{k} {name} ripple contrast", contrast[name], direct[name]);
                        }
                        if (k == 0 && h == 12) noonDeep = direct["deep"];
                    },
                    post = () => DimOff(false),
                });
            }
        }

        if (ups < 3) return;
        CellRect deep = regions[0].r, right = regions[2].r;
        double nearDirect = 0;
        Add(new StackedStep
        {
            name = "water-mixed-viewed", band = s0 + 1, centre = bug, size = 11f, settle = 45,
            pre = () =>
            {
                DimOff(true);
                Hour(12);
                // The water patches occupy different floors and screen positions.
                Lay((o, lvl) => lvl == 0 ? (o.x < 0 ? Band(o) : TerrainDefOf.Soil)
                    : lvl == 1 && o.x >= 0 ? Band(o) : ABDefOf.AB_OpenAir);
                m.mapDrawer.RegenerateEverythingNow();
                Check("mixed water fixture has dry ground beneath near moving water",
                    g.GetTerrain(m) == TerrainDefOf.Soil && Up(g, 1).GetTerrain(m) == moving);
            },
            check = img =>
            {
                nearDirect = Contrast(img, right, 1);
                Check("viewed water retains its ripples with lower water onscreen", nearDirect > 0.8, nearDirect);
                Match("deep water beside viewed moving water", Contrast(img, deep, 1), noonDeep);
            },
            post = () => DimOff(false),
        });
        Add(new StackedStep
        {
            name = "water-mixed-stacked", band = s0 + 3, centre = Up(bug, 2), size = 11f, settle = 45,
            pre = () => DimOff(true),
            check = img =>
            {
                Match("mixed stack deepest water", Contrast(img, deep, 3), noonDeep);
                Match("mixed stack nearer moving water", Contrast(img, right, 3), nearDirect);
            },
            post = () => DimOff(false),
        });
    }

    // corners: see the header.
    void AddCorners()
    {
        TerrainDef top = ABRockTops.MountainTopOf(ThingDefOf.Granite);
        ColorDef paint = DefDatabase<ColorDef>.AllDefs.Where(d => d.colorType == ColorType.Structure)
            .OrderByDescending(d => d.color.r - d.color.g - d.color.b).FirstOrDefault();
        bool Block(IntVec3 o) => o.x >= -4 && o.x <= -1 && o.z >= -2 && o.z <= 2;
        void Layout(bool block)
        {
            Lay((o, lvl) => lvl == 0 ? TerrainDefOf.WoodPlankFloor : lvl == 1 && block && Block(o) ? top : ABDefOf.AB_OpenAir);
            foreach (IntVec3 p in CellRect.CenteredOn(bug, 4))
            {
                if (paint != null) m.terrainGrid.SetTerrainColor(Up(p, -1), paint);
                m.fogGrid.Unfog(p);
                m.fogGrid.Unfog(Up(p, -1));
            }
            m.mapDrawer.RegenerateEverythingNow();
        }
        // Rim cells of the block: one with the drop east, the north-east corner; and one inside it.
        var cells = new (string name, IntVec3 cell)[]
        {
            ("edge", bug + new IntVec3(-1, 0, 0)), ("corner", bug + new IntVec3(-1, 0, 2)), ("inside", bug + new IntVec3(-3, 0, 0)),
        };
        IntVec3 centre = bug + new IntVec3(-1, 0, 1);
        StackedPixels.Image open = null, rimImg = null;
        Add(new StackedStep
        {
            name = "corners-open", band = s0 + 1, centre = centre, size = 2.5f, settle = 30,
            pre = () => { Hour(12); ABStacked.DropShadow = false; Layout(false); },
            check = img => open = img,
        });
        Add(new StackedStep
        {
            name = "corners-rim", band = s0 + 1, centre = centre, size = 2.5f, settle = 30,
            pre = () => Layout(true),
            check = img =>
            {
                var share = new Dictionary<string, double>();
                foreach (var (name, cell) in cells)
                {
                    int differ = StackedPixels.Diff(open, img, StackedPixels.Cells(CellRect.SingleCell(cell), 0f), 6, out int total, out _);
                    share[name] = total > 0 && differ >= 0 ? Math.Round((total - differ) / (double)total, 4) : -1;
                }
                c.Event("corners", new { paint = paint?.defName, top = top?.defName, share,
                    cells = cells.Select(x => x.name + " " + x.cell + " " + m.terrainGrid.TerrainAt(x.cell)?.defName).ToArray() });
                Check("corners: the transparent margin of an edge cell's tile shows the floor below as it shows with the block away",
                    share["edge"] >= 0.005 && share["edge"] < 0.9, share);
                Check("corners: the transparent corner of a corner cell's tile shows the floor below as it shows with the block away",
                    share["corner"] >= 0.005 && share["corner"] < 0.9, share);
                Check("corners: a cell inside the block does not (the comparison tells the floor below from the rock)",
                    share["inside"] >= 0 && share["inside"] < 0.01, share);
                rimImg = img;
            },
        });
        Add(new StackedStep
        {
            name = "corners-shade", band = s0 + 1, centre = centre, size = 2.5f, settle = 30,
            pre = () => ABStacked.DropShadow = true,
            check = img =>
            {
                // The edge cell's margin: its pixels that show the floor below in corners-rim. The foot: the first
                // tenth of the open cell east of it. Each as a share of the same pixels unshaded (corners-open).
                IntVec3 edge = cells[0].cell;
                double margin = LumaShare(img, open, StackedPixels.Cells(CellRect.SingleCell(edge), 0f), (o, r) => Close(o, r, 6), rimImg);
                double foot = LumaShare(img, open, StackedPixels.ScreenRect(edge.x + 1.02f, edge.z + 0.2f, edge.x + 1.1f, edge.z + 0.8f), null, null);
                c.Event("corners-shade", new { margin = Math.Round(margin, 3), foot = Math.Round(foot, 3) });
                Check("corners: with the drop shadow on, an edge cell's margin is as dark as the shaded floor beside it",
                    margin > 0 && foot > 0 && foot < 0.9 && Math.Abs(margin - foot) < 0.08, new { margin, foot });
            },
            post = () => ABStacked.DropShadow = false,
        });
        // The seam: rock across the band's top row, its north drop the gutter, and one opening four rows south.
        CellRect band1 = b.RectOfBand(s0 + 1);
        IntVec3 seam = new IntVec3(bug.x, 0, band1.maxZ);
        IntVec3 hole = seam + new IntVec3(2, 0, -4);
        CellRect seamArea = CellRect.FromLimits(seam.x - 6, seam.z - 7, seam.x + 6, seam.z);
        void Seam()
        {
            foreach (IntVec3 p in seamArea)
                foreach (IntVec3 q in new[] { p, Up(p, -1) })
                {
                    m.roofGrid.SetRoof(q, null);
                    foreach (Thing t in q.GetThingList(m).ToList()) if (!t.Destroyed && (t.def.destroyable || t is Pawn)) t.Destroy(DestroyMode.Vanish);
                    if (m.snowGrid.GetDepth(q) > 0f) m.snowGrid.SetDepth(q, 0);
                }
            foreach (IntVec3 p in seamArea)
            {
                IntVec3 g = Up(p, -1);
                if (m.terrainGrid.TerrainAt(g) != TerrainDefOf.WoodPlankFloor) m.terrainGrid.SetTerrain(g, TerrainDefOf.WoodPlankFloor);
                m.terrainGrid.SetTerrainColor(g, paint);
                TerrainDef want = p != hole ? top : ABDefOf.AB_OpenAir;
                if (m.terrainGrid.TerrainAt(p) != want) m.terrainGrid.SetTerrain(p, want);
            }
            // After the terrain: covering a cell can fog the one below.
            foreach (IntVec3 p in seamArea)
            {
                m.fogGrid.Unfog(p);
                m.fogGrid.Unfog(Up(p, -1));
            }
            m.mapDrawer.RegenerateEverythingNow();
        }
        IntVec3 seamCentre = seam + new IntVec3(0, 0, -2);
        Add(new StackedStep
        {
            name = "corners-seam", band = s0 + 1, centre = seamCentre, size = 3f, settle = 30,
            pre = Seam,
            check = img =>
            {
                // The cause, not pixels: the straight edge tile's margin on the gutter side is too thin to sample
                // inside the cell. The band below's reach must take in the cell under the rim.
                IntVec3 under = Up(seam, -1);
                CellRect reach = ABStackedReach.Rect[s0];
                c.Event("corners-seam", new { seam = seam.ToString(), hole = hole.ToString(), under = under.ToString(),
                    terrain = m.terrainGrid.TerrainAt(seam)?.defName, north = m.terrainGrid.TerrainAt(seam + IntVec3.North)?.defName,
                    reach = reach.ToString(), rimSeeds = AccessTools.Field(typeof(ABStackedReach), "RimSeeds")?.GetValue(null) });
                Check("corners: with the only opening in view away from it, the floor below is drawn under a rim on the band's top row (its reach takes in the cell under the rim)",
                    reach.Contains(under), new { reach = reach.ToString(), under = under.ToString() });
            },
            post = () => ABStacked.DropShadow = true,
        });
    }

    static bool Close(Color32 a, Color32 b, int tolerance) =>
        Math.Max(Math.Abs(a.r - b.r), Math.Max(Math.Abs(a.g - b.g), Math.Abs(a.b - b.b))) <= tolerance;

    /// <summary>Mean luma of <paramref name="img"/> over that of <paramref name="baseline"/> in an area, over
    /// the pixels where <paramref name="keep"/> holds for (baseline, mask) when a mask is given.</summary>
    static double LumaShare(StackedPixels.Image img, StackedPixels.Image baseline, RectInt area, Func<Color32, Color32, bool> keep, StackedPixels.Image mask)
    {
        if (img == null || baseline == null || img.w != baseline.w || (mask != null && mask.w != img.w))
            return -1;
        float sx = img.w / (float)Screen.width, sy = img.h / (float)Screen.height;
        int x0 = (int)(area.xMin * sx), x1 = (int)(area.xMax * sx), y0 = (int)(area.yMin * sy), y1 = (int)(area.yMax * sy);
        double a = 0, b = 0;
        for (int y = Math.Max(0, y0); y < Math.Min(img.h, y1); y++)
            for (int x = Math.Max(0, x0); x < Math.Min(img.w, x1); x++)
            {
                int i = y * img.w + x;
                if (keep != null && !keep(baseline.px[i], mask.px[i])) continue;
                Color32 p = img.px[i], q = baseline.px[i];
                a += 0.299 * p.r + 0.587 * p.g + 0.114 * p.b;
                b += 0.299 * q.r + 0.587 * q.g + 0.114 * q.b;
            }
        return b <= 0 ? -1 : a / b;
    }

    // ---- light (1c spike) --------------------------------------------------------------------------------

    // ---- review probes (after Astra's review of the B spike) --------------------------

    static object Counter(string name) => AccessTools.Field(typeof(ABStackedWaylith), name)?.GetValue(null);

    // deep: a shaft through every floor; the bottom marker must show from every floor above.
    void AddDeepReview()
    {
        var bottom = Up(bug, -s0 - 1);
        Material marker = MaterialPool.MatFrom(BaseContent.WhiteTex, ShaderDatabase.Transparent, Color.magenta, 3000);
        StackedDraws.Install();
        foreach (int k in Enumerable.Range(0, b.bandCount))
        {
            int floor = k;
            Add(new StackedStep { name = "deep-" + k, band = k, centre = Up(bottom, k), size = 11f, settle = 30,
                pre = () => {
                    if (floor == 0) {
                        Hour(12); DimOff(true);
                        for (int n = 0; n < b.bandCount; n++) foreach (var p in CellRect.CenteredOn(Up(bottom, n), 7)) {
                            foreach (var t in p.GetThingList(m).ToList()) if (!t.Destroyed && t.def.destroyable) t.Destroy(DestroyMode.Vanish);
                            m.terrainGrid.SetTerrain(p, n == 0 ? TerrainDefOf.Concrete : ABDefOf.AB_OpenAir);
                            m.fogGrid.Unfog(p); m.roofGrid.SetRoof(p, null);
                        }
                        m.mapDrawer.RegenerateEverythingNow();
                        StackedDraws.inDynamic = () => Graphics.DrawMesh(MeshPool.plane10, Matrix4x4.TRS(bottom.ToVector3ShiftedWithAltitude(AltitudeLayer.MoteOverhead), Quaternion.identity, Vector3.one * 2), marker, 0);
                    }
                },
                check = img => {
                    var v = Up(bottom, floor);
                    var rgb = Rgb(img, StackedPixels.ScreenRect(v.x + 0.2f, v.z + 0.2f, v.x + 0.8f, v.z + 0.8f));
                    c.Event("deep-review", new { floor, bands = b.bandCount, lowest = ABStacked.LastLowest, count = ABStacked.LastFloors, rgb });
                    if (floor >= s0) Check("deep: the bottom marker shows from " + floor + " floors up", rgb[0] > 200 && rgb[1] < 60 && rgb[2] > 200, new { rgb, count = ABStacked.LastFloors });
                },
                post = () => { if (floor == b.bandCount - 1) { StackedDraws.inDynamic = null; DimOff(false); } }
            });
        }
    }

    // review: markers at queues 3100/3101/3102, opaque quads with alpha 1 and 0.25 over the opening and
    // over solid ground, the game's invisibility material over both, mining designations on both floors,
    // and the planet backdrop.
    void AddReview()
    {
        IntVec3 upper = bug;
        Material Opaque(float a) => MaterialPool.MatFrom(BaseContent.WhiteTex, DefDatabase<ShaderDef>.GetNamed("ReviewOpaque").Shader, new Color(0.6f, 0.12f, 0.08f, a));
        var invis = InvisibilityMatPool.GetInvisibleMat(MaterialPool.MatFrom(BaseContent.BlackTex, ShaderDatabase.Cutout, Color.white));
        var full = Opaque(1); var quarter = Opaque(0.25f);
        Material Mark(int queue) => MaterialPool.MatFrom(BaseContent.WhiteTex, ShaderDatabase.Transparent, Color.magenta, queue);
        var q0 = Mark(3100); var q1 = Mark(3101); var q2 = Mark(3102);
        StackedDraws.Install();
        void Draw(Material mat, int dx, int dz, float scale = 1.4f)
        {
            var pos = (upper + new IntVec3(dx, 0, dz)).ToVector3ShiftedWithAltitude(AltitudeLayer.MoteOverhead);
            Graphics.DrawMesh(MeshPool.plane10, Matrix4x4.TRS(pos, Quaternion.identity, Vector3.one * scale), mat, 0);
        }
        RectInt Spot(int x, int z) => StackedPixels.ScreenRect(upper.x + x + 0.2f, upper.z + z + 0.2f, upper.x + x + 0.8f, upper.z + z + 0.8f);
        Action draw = () => { Draw(full, -3, 2); Draw(quarter, 0, 2); Draw(full, -3, -2); Draw(quarter, 0, -2); Draw(q0, -3, 0); Draw(q1, 0, 0); Draw(q2, 3, 0); Draw(invis, -5, 3); Draw(invis, -5, -3); };
        Designation du = null, dl = null;
        bool oldworld = m.generatorDef.renderWorld;
        Pawn ghost = null;
        double[] plain = null;
        foreach (string variant in new[] { "normal", "marks", "designation", "backdrop", "recovered", "pawn-seen", "pawn-invisible" })
        {
            string v = variant;
            Add(new StackedStep { name = "review-" + v, band = s0 + 1, centre = bug, size = v.StartsWith("pawn") ? 11f : 11f, settle = v == "designation" ? 220 : 50, ui = !v.StartsWith("pawn"),
                pre = () => {
                    if (v == "normal") {
                        Hour(12); DimOff(true);
                        LayWide(7, (o, k) => k == 0 || (k == 1 && o.z <= -1) ? TerrainDefOf.Concrete : ABDefOf.AB_OpenAir);
                        // A lamp-free pattern below, so refraction over the opening has something to bend.
                        for (int x = -7; x <= 7; x++) for (int z = 0; z <= 7; z++) if ((x + z) % 2 == 0) m.terrainGrid.SetTerrain(Up(upper, -1) + new IntVec3(x, 0, z), TerrainDefOf.WoodPlankFloor);
                        for (int x = -7; x <= 7; x++) for (int z = -7; z <= -4; z++) if ((x + z) % 2 == 0) m.terrainGrid.SetTerrain(upper + new IntVec3(x, 0, z), TerrainDefOf.WoodPlankFloor);
                        Spawn(m, "MineableSteel", upper + new IntVec3(3, 0, -2)); Spawn(m, "MineableSteel", Up(upper, -1) + new IntVec3(3, 0, 2));
                        m.mapDrawer.RegenerateEverythingNow();
                    }
                    if (v == "marks") StackedDraws.inDynamic = draw;
                    if (v == "designation") {
                        du = new Designation(upper + new IntVec3(3, 0, -2), DesignationDefOf.Mine);
                        dl = new Designation(Up(upper, -1) + new IntVec3(3, 0, 2), DesignationDefOf.Mine);
                        m.designationManager.AddDesignation(du); m.designationManager.AddDesignation(dl);
                    }
                    if (v == "backdrop") { m.generatorDef.renderWorld = true; }
                    if (v == "recovered") { m.generatorDef.renderWorld = oldworld; du.Delete(); dl.Delete(); }
                    if (v == "pawn-seen") {
                        StackedDraws.inDynamic = null;
                        // Two pawns standing still: one over the opening's edge strip is not possible (no
                        // floor), so the invisible material is drawn as the pawn renderer draws it, as big
                        // quads with a body texture, over the opening and over solid ground.
                        ghost = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer, canGeneratePawnRelations: false, forceGenerateNewPawn: true));
                        GenSpawn.Spawn(ghost, upper + new IntVec3(5, 0, -5), m);
                        ghost.drafter.Drafted = true;
                    }
                    if (v == "pawn-invisible") {
                        Material body = MaterialPool.MatFrom("Things/Pawn/Humanlike/Bodies/Naked_Male_south", ShaderDatabase.Cutout, Color.white);
                        Material ib = InvisibilityMatPool.GetInvisibleMat(body);
                        StackedDraws.inDynamic = () => { Draw(ib, -5, 3, 3f); Draw(ib, -5, -5, 3f); Draw(ib, 4, 3, 3f); };
                    }
                },
                check = img => {
                    var d = new { v, invisAir = Rgb(img, Spot(-5, 3)), invisSolid = Rgb(img, Spot(-5, -3)), fullAir = Rgb(img, Spot(-3, 2)), quarterAir = Rgb(img, Spot(0, 2)), fullSolid = Rgb(img, Spot(-3, -2)), quarterSolid = Rgb(img, Spot(0, -2)), queue3100 = Rgb(img, Spot(-3, 0)), queue3101 = Rgb(img, Spot(0, 0)), queue3102 = Rgb(img, Spot(3, 0)), aboveDes = Rgb(img, Spot(3, -2)), belowDes = Rgb(img, Spot(3, 2)),
                        backdropFrames = Counter("BackdropFrames"), redirected = Counter("RedirectedFrames"), scoped = Counter("ScopedPipelines") };
                    c.Event("review-probe", d);
                    bool Magenta(double[] a) => a[0] > 240 && a[1] < 15 && a[2] > 240;
                    if (v == "normal") plain = d.queue3101;
                    if (v == "marks") {
                        Check("review: a draw at queue 3101 survives, like 3100 and 3102", Magenta(d.queue3100) && Magenta(d.queue3101) && Magenta(d.queue3102), new { d.queue3100, d.queue3101, d.queue3102 });
                        Check("review: an opaque draw with alpha 0.25 on a solid cell hides what is under it", MaxDiff(d.quarterSolid, d.fullSolid) < 2, new { d.quarterSolid, d.fullSolid });
                        c.Event("review-opaque-air", new { d.quarterAir, d.fullAir, diff = MaxDiff(d.quarterAir, d.fullAir) });
                        c.Event("review-invisible", new { d.invisAir, d.invisSolid });
                    }
                    if (v == "backdrop") Check("review: the lower floor shows on a planet-backdrop frame", plain != null && MaxDiff(d.queue3101, new double[] { 255, 0, 255 }) < 15 && Luma(d.belowDes) > 60, new { d.belowDes, d.queue3101, d.backdropFrames });
                },
                post = () => { if (v == "pawn-invisible") { StackedDraws.inDynamic = null; if (ghost != null && !ghost.Destroyed) ghost.Destroy(); DimOff(false); } }
            });
        }
    }

    // bake: an off-screen camera render (the pawn cache camera) with an alpha, an additive and a multiply
    // quad, read back with its alpha while the stacked view is on. The mod must not change it.
    void AddBake()
    {
        RenderTexture rt = null;
        Pawn model = null;
        Material alpha = new Material(MaterialPool.MatFrom(BaseContent.WhiteTex, ShaderDatabase.Transparent, new Color(1f, 0f, 0f, 0.5f)));
        Material glow = new Material(MaterialPool.MatFrom(BaseContent.WhiteTex, ShaderDatabase.MoteGlow, new Color(0f, 1f, 0f, 0.5f)));
        Material mult = new Material(MatBases.EdgeShadow) { color = new Color(0.5f, 0.5f, 0.5f, 0.5f) };
        Material lightOverlay = new Material(MatBases.LightOverlay);
        StackedBake.extra = () =>
        {
            // The pawn is drawn at the origin with DrawMeshNow; so are these.
            Vector3 p = new Vector3(0f, 0.5f, 0f);
            void Q(Material mat, float dx, float dz, float sc = 0.5f) { mat.SetPass(0); Graphics.DrawMeshNow(MeshPool.plane10, Matrix4x4.TRS(p + new Vector3(dx, 0, dz), Quaternion.identity, Vector3.one * sc)); }
            Q(alpha, -0.5f, 0.5f); Q(glow, 0.5f, 0.5f); Q(alpha, -0.5f, -0.5f); Q(mult, -0.5f, -0.5f, 0.3f); Q(alpha, 0.5f, -0.5f); Q(lightOverlay, 0.5f, -0.5f, 0.3f);
        };
        Add(new StackedStep { name = "bake", band = s0 + 1, centre = Up(at, 0), size = 11f, settle = 40,
            pre = () => {
                StackedBake.Install();
                Lay((o, lvl) => lvl == 0 ? TerrainDefOf.WoodPlankFloor : ABDefOf.AB_OpenAir);
                model = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer, canGeneratePawnRelations: false, forceGenerateNewPawn: true));
                GenSpawn.Spawn(model, Up(at, -1) + new IntVec3(3, 0, 0), m);
                rt = new RenderTexture(128, 128, 24, RenderTextureFormat.ARGB32);
                rt.Create();
            },
            each = () => { if (rt != null && model != null) Find.PawnCacheRenderer.RenderPawn(model, rt, Vector3.zero, 1f, 0f, Rot4.South); },
            check = img => {
                var baker = UnityStubs.Rendering.CameraTextureRenderer.Current as RimWorldWaylith.Rendering.CameraTextureBaker;
                bool ok = baker != null && baker.TryReadPixels(rt, out byte[] px);
                if (!ok) { Check("bake: the off-screen image can be read", false); return; }
                baker.TryReadPixels(rt, out byte[] data);
                int[] At(float u, float v) { int x = (int)(u * rt.width), y = (int)(v * rt.height); int i = (y * rt.width + x) * 4; return new[] { (int)data[i], data[i + 1], data[i + 2], data[i + 3] }; }
                long sum = 0; foreach (byte q in data) sum += q;
                var quads = new { alphaQuad = At(0.25f, 0.25f), glowQuad = At(0.75f, 0.25f), multQuad = At(0.25f, 0.75f), overlayQuad = At(0.75f, 0.75f), alphaQuadB = At(0.25f, 0.75f - 0.2f), centre = At(0.5f, 0.5f), corner = At(0.02f, 0.02f),
                    flipped = new { a = At(0.25f, 0.75f), g = At(0.75f, 0.75f), m = At(0.25f, 0.25f), o = At(0.75f, 0.25f) } };
                c.Event("bake", new { sum, bytes = data.Length, quads, stacked = ABStacked.LastFloors, redirected = Counter("RedirectedFrames"), scoped = Counter("ScopedPipelines") });
                File.WriteAllBytes(Path.Combine(c.Output, "bake.rgba"), data);
                Check("bake: drawn while lower floors show", ABStacked.LastFloors > 0, ABStacked.LastFloors);
            },
            post = () => { StackedBake.extra = null; if (model != null && !model.Destroyed) model.Destroy(); },
        });
    }

    // ---- 1c production checks ------------------------------------------------------------------------------

    // Read by name, so these tests also build against the integration head and the spikes.
    static int CounterInt(string name) => Counter(name) is int n ? n : -1;
    static int[] SlotComposites() => (int[])AccessTools.Field(typeof(ABStackedWaylith), "SlotComposites")?.GetValue(null) ?? new int[0];
    static int ViewSlots() => AccessTools.Property(typeof(ABStackedWaylith), "ViewSlots")?.GetValue(null) is int n ? n : 0;

    static object ViewState() => AccessTools.Field(AccessTools.Inner(typeof(ABStackedWaylith), "State"), "view")?.GetValue(null);

    /// <summary>Renderer buffers: the engine's dynamic-draw, uniform and storage totals, the live
    /// renderers, and the mod's own renderers with their per-frame rings (1c, the B and A spikes and the
    /// integration head name them differently).</summary>
    static object Memory()
    {
        var cats = Waylith.Graphics.GpuMemoryTracker.Snapshot()
            .Where(x => x.Category.ToString() == "DynamicDraw" || x.Category.ToString() == "UniformBuffer" || x.Category.ToString() == "ComputeBuffer" || x.Category.ToString() == "RenderTarget")
            .ToDictionary(x => x.Category.ToString(), x => new { mib = Math.Round(x.Bytes / 1048576.0, 3), x.Count });
        var live = (System.Collections.IList)AccessTools.Field(typeof(Waylith.Rendering.MeshBatchRenderer), "LiveRenderers").GetValue(null);
        int Rings(object r)
        {
            if (r == null) return 0;
            object e = AccessTools.Field(r.GetType(), "vkDrawEncoder").GetValue(r);
            return ((Array)AccessTools.Field(e.GetType(), "frameStates").GetValue(e)).Length;
        }
        var ours = new List<object>();
        object view = ViewState();
        if (view != null)
        {
            foreach (string f in new[] { "compositor", "renderer" })
                if (AccessTools.Field(view.GetType(), f)?.GetValue(view) is object r) ours.Add(r);
            if (AccessTools.Field(view.GetType(), "grabRenderers")?.GetValue(view) is Array g) foreach (object r in g) if (r != null) ours.Add(r);
        }
        int viewRenderers = ours.Count;
        object feature = AccessTools.Field(AccessTools.Inner(typeof(ABStackedWaylith), "State"), "feature")?.GetValue(null);
        if (feature != null && AccessTools.Field(feature.GetType(), "renderers")?.GetValue(feature) is Array fr) foreach (object r in fr) if (r != null) ours.Add(r);
        return new { cats, liveRenderers = live?.Count ?? -1, viewRenderers, floorRenderers = ours.Count - viewRenderers, rings = ours.Select(Rings).ToArray(), ringSum = ours.Sum(Rings) };
    }

    // grabs: 0, 1, 2, 6, 8 and 9 distinct scene grab points on the viewed floor in one frame. The last
    // one's effect (the grab at half brightness) covers a magenta marker on the floor below, seen through an
    // opening, and the same marker on the viewed floor's solid ground; the others are small quads elsewhere.
    // At every count both must read the same, and darker than the bare marker.
    void AddGrabs()
    {
        var effects = Enumerable.Range(1, 9).Select(i => DefDatabase<ShaderDef>.GetNamedSilentFail("StackedGrab" + i)).ToArray();
        if (effects.Any(e => e == null)) { Add(new StackedStep { name = "grabs-defs", shot = false, post = () => Check("grabs: the test grab shaders are loaded (Tests/TestDefs)", false) }); return; }
        var mats = effects.Select(e => new Material(e.Shader)).ToArray();
        Material pink = MaterialPool.MatFrom(BaseContent.WhiteTex, ShaderDatabase.Transparent, Color.magenta, 3000);
        StackedDraws.Install();
        void Q(IntVec3 p, Material mat, float size) => Graphics.DrawMesh(MeshPool.plane10, Matrix4x4.TRS(p.ToVector3ShiftedWithAltitude(AltitudeLayer.MoteOverhead), Quaternion.identity, Vector3.one * size), mat, 0);
        double[] R(StackedPixels.Image img, int z) => Rgb(img, StackedPixels.ScreenRect(bug.x + .2f, bug.z + z + .2f, bug.x + .8f, bug.z + z + .8f));
        int grabs0 = 0;
        foreach (int number in new[] { 0, 1, 2, 6, 8, 9 })
        {
            int count = number;
            Add(new StackedStep
            {
                name = "grabs-" + count, band = s0 + 1, centre = bug, size = 11f, settle = 60,
                pre = () =>
                {
                    if (count == 0)
                    {
                        DimOff(true); Hour(12);
                        LayWide(7, (o, k) => k == 0 || (k == 1 && o.z < 0) ? TerrainDefOf.Concrete : ABDefOf.AB_OpenAir);
                        m.mapDrawer.RegenerateEverythingNow();
                    }
                    StackedDraws.inDynamic = () =>
                    {
                        Q(Up(bug, -1) + IntVec3.North * 3, pink, 2);
                        Q(bug + IntVec3.South * 3, pink, 2);
                        for (int j = 0; j < count - 1; j++) Q(bug + IntVec3.East * 4 + IntVec3.South * (4 - j % 3) + IntVec3.West * (j / 3), mats[j], .3f);
                        if (count > 0) { Q(bug + IntVec3.North * 3, mats[count - 1], 2); Q(bug + IntVec3.South * 3, mats[count - 1], 2); }
                    };
                    grabs0 = CounterInt("LayeredGrabCount");
                },
                check = img =>
                {
                    double[] air = R(img, 3), solid = R(img, -3);
                    int frames = Math.Max(1, frame);
                    c.Event("grabs", new { count, air, solid, grabsPerFrame = Math.Round((CounterInt("LayeredGrabCount") - grabs0) / (double)frames, 2), memory = Memory(), report = ABStacked.Report() });
                    double[] full = { 255, 0, 255 };
                    if (count == 0)
                    {
                        Check("grabs-0: the lower marker shows through the opening", MaxDiff(air, full) <= 6, new { air });
                        Check("grabs-0: the marker on solid ground shows", MaxDiff(solid, full) <= 6, new { solid });
                    }
                    else
                    {
                        Check("grabs-" + count + ": the effect over the opening reads the lower floor as the effect on solid ground reads the viewed floor",
                            MaxDiff(air, solid) <= 4 && air[0] < 220 && air[0] > 60 && air[1] < 20, new { air, solid });
                    }
                },
                post = () => { if (count == 9) { StackedDraws.inDynamic = null; DimOff(false); } },
            });
        }
    }

    // Every refresh the cache's scheduler makes (State.Refresh marking an entry for a new recording):
    // the entry, the frame and the time.
    static class RefreshLog
    {
        static readonly List<(object entry, int frame, double at)> log = new List<(object, int, double)>();
        static bool installed;
        [ThreadStatic] static long before;
        public static int Count => log.Count;
        public static void Install(Type state)
        {
            if (installed) return;
            installed = true;
            new Harmony("aasb.test.refreshlog").Patch(AccessTools.Method(state, "Refresh"),
                prefix: new HarmonyMethod(typeof(RefreshLog), nameof(Pre)), postfix: new HarmonyMethod(typeof(RefreshLog), nameof(Post)));
        }
        static void Pre() => before = ABStackedWaylith.KeptRefreshes;
        static void Post(object e)
        {
            if (ABStackedWaylith.KeptRefreshes != before) log.Add((e, Time.frameCount, Time.realtimeSinceStartupAsDouble));
        }
        public static bool Find(object e, int from, out int frame, out double at)
        {
            for (int i = from; i < log.Count; i++)
                if (ReferenceEquals(log[i].entry, e)) { frame = log[i].frame; at = log[i].at; return true; }
            frame = -1; at = 0; return false;
        }
        public static List<(int frame, double at)> Of(object e) => log.Where(x => ReferenceEquals(x.entry, e)).Select(x => (x.frame, x.at)).ToList();
    }

    // overlap: a pawn-cache bake on the main thread while the render thread is held inside the map pass's
    // coverage scope (Astra's repro of the spike's process-wide scope). The bake's pipelines and pixels must
    // be the host's.
    static class OverlapProbe
    {
        [ThreadStatic] public static bool baking;
        public static int mainTid, lookups, inWindow, changed, waits, meets, timedOut, completed;
        public static volatile bool armed;
        public static readonly System.Threading.ManualResetEventSlim inside = new System.Threading.ManualResetEventSlim(false);
        public static readonly System.Threading.ManualResetEventSlim done = new System.Threading.ManualResetEventSlim(false);
        static bool installed;
        static Func<bool> inScope;
        /// <summary>The render thread is inside a coverage scope: 1c's per-thread scope, or the A
        /// spike's process-wide count.</summary>
        static bool InScope() => inScope();

        public static void Install()
        {
            if (installed) return;
            installed = true;
            var prop = AccessTools.Property(typeof(ABStackedWaylith), "InCoverageScope");
            var field = AccessTools.Field(AccessTools.Inner(typeof(ABStackedWaylith), "State"), "scope");
            inScope = prop != null ? (Func<bool>)(() => (bool)prop.GetValue(null)) : field != null && !field.IsDefined(typeof(ThreadStaticAttribute), false) ? () => (int)field.GetValue(null) > 0 : (Func<bool>)(() => false);
            mainTid = Environment.CurrentManagedThreadId;
            var h = new Harmony("aasb.stacked-render.overlap");
            Type self = typeof(OverlapProbe);
            h.Patch(AccessTools.Method(typeof(Waylith.Rendering.MeshBatchRenderer), "RecordBatch"), prefix: new HarmonyMethod(self, nameof(BeginBake)), postfix: new HarmonyMethod(self, nameof(EndBake)));
            h.Patch(AccessTools.Method(typeof(Waylith.Rendering.MeshPipelineCache), "GetOrCreatePipeline"), prefix: new HarmonyMethod(self, nameof(Pause)) { priority = Priority.First });
            h.Patch(AccessTools.Method(typeof(Waylith.Rendering.MeshPipelineCache), "GetOrCreatePipeline"), prefix: new HarmonyMethod(self, nameof(Look)) { priority = Priority.Last, after = new[] { "astryl.asabovesobelow.stackedview" } });
        }

        /// <summary>Render thread, inside the scope: wait (bounded) for one bake to run.</summary>
        static void Pause()
        {
            if (!armed || baking || Environment.CurrentManagedThreadId == mainTid || !InScope()) return;
            if (System.Threading.Interlocked.CompareExchange(ref waits, 1, 0) != 0) return;
            inside.Set();
            if (done.Wait(150)) completed++; else timedOut++;
        }

        static void BeginBake() { baking = true; }
        static void EndBake() { baking = false; if (inside.IsSet && !done.IsSet) { meets++; done.Set(); } }

        static void Look(Waylith.Rendering.MaterialBinding mat, ref Waylith.Rendering.PipelineState pipelineState, byte passId)
        {
            if (!baking) return;
            lookups++;
            if (inside.IsSet && !done.IsSet) inWindow++;
            if (passId == RimWorldWaylith.Rendering.RenderPassIds.MapMain && !pipelineState.Blend.Equals(mat.PipelineState.Blend)) changed++;
        }
    }

    void AddOverlap()
    {
        RenderTexture rt = null;
        Pawn model = null;
        byte[] plain = null;
        Material alpha = new Material(MaterialPool.MatFrom(BaseContent.WhiteTex, ShaderDatabase.Transparent, new Color(1f, 0f, 0f, 0.5f)));
        Material glow = new Material(MaterialPool.MatFrom(BaseContent.WhiteTex, ShaderDatabase.MoteGlow, new Color(0f, 1f, 0f, 0.5f)));
        Material mult = new Material(MatBases.EdgeShadow) { color = new Color(0.5f, 0.5f, 0.5f, 0.5f) };
        int calls = 0, heldCall = -1;
        byte[] held = null;
        byte[] Read()
        {
            var baker = UnityStubs.Rendering.CameraTextureRenderer.Current as RimWorldWaylith.Rendering.CameraTextureBaker;
            return baker != null && baker.TryReadPixels(rt, out byte[] data) ? data : null;
        }
        int[] At(byte[] data, float u, float v) { int x = (int)(u * rt.width), y = (int)(v * rt.height); int i = (y * rt.width + x) * 4; return new[] { (int)data[i], data[i + 1], data[i + 2], data[i + 3] }; }
        object Quads(byte[] d) => d == null ? null : new { alpha = At(d, 0.25f, 0.25f), glow = At(d, 0.75f, 0.25f), mult = At(d, 0.25f, 0.75f) };
        foreach (string variant in new[] { "plain", "held" })
        {
            string v = variant;
            Add(new StackedStep
            {
                name = "overlap-" + v, band = s0 + 1, centre = Up(at, 0), size = 11f, settle = v == "held" ? 360 : 40, shot = false,
                pre = () =>
                {
                    StackedBake.Install();
                    OverlapProbe.Install();
                    if (v == "plain")
                    {
                        StackedBake.extra = () =>
                        {
                            Vector3 p = new Vector3(0f, 0.5f, 0f);
                            void Q(Material mat, float dx, float dz) { mat.SetPass(0); Graphics.DrawMeshNow(MeshPool.plane10, Matrix4x4.TRS(p + new Vector3(dx, 0, dz), Quaternion.identity, Vector3.one * 0.5f)); }
                            Q(alpha, -0.5f, 0.5f); Q(glow, 0.5f, 0.5f); Q(mult, -0.5f, -0.5f);
                        };
                        Lay((o, lvl) => lvl == 0 ? TerrainDefOf.WoodPlankFloor : ABDefOf.AB_OpenAir);
                        Rand.PushState(891);
                        try { model = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer, canGeneratePawnRelations: false, forceGenerateNewPawn: true)); }
                        finally { Rand.PopState(); }
                        GenSpawn.Spawn(model, Up(at, -1) + new IntVec3(3, 0, 0), m);
                        rt = new RenderTexture(128, 128, 24, RenderTextureFormat.ARGB32);
                        rt.Create();
                    }
                    calls = 0; heldCall = -1; held = null;
                },
                each = () =>
                {
                    if (rt == null || model == null) return;
                    calls++;
                    if (v == "held" && calls >= 5 && OverlapProbe.waits == 0)
                    {
                        OverlapProbe.armed = true;
                        OverlapProbe.inside.Wait(22);
                    }
                    int meets0 = OverlapProbe.meets;
                    Find.PawnCacheRenderer.RenderPawn(model, rt, Vector3.zero, 1f, 0f, Rot4.South);
                    // The bake that released the held render thread: read it before the next one.
                    if (v == "held" && held == null && OverlapProbe.meets > meets0) { held = Read(); heldCall = calls; }
                },
                until = v == "held" ? () => held != null || calls > 200 : (Func<bool>)null,
                post = () =>
                {
                    byte[] data = Read();
                    if (v == "plain") { plain = data; c.Event("overlap-plain", new { quads = Quads(data), stacked = ABStacked.LastFloors }); return; }
                    OverlapProbe.armed = false;
                    c.Event("overlap", new { OverlapProbe.waits, OverlapProbe.meets, OverlapProbe.completed, OverlapProbe.timedOut, OverlapProbe.lookups, OverlapProbe.inWindow, OverlapProbe.changed, heldCall, quads = Quads(held), plainQuads = Quads(plain), later = Quads(data), stacked = ABStacked.LastFloors });
                    Check("overlap: a bake ran while the render thread was held inside the coverage scope, and released it in time",
                        OverlapProbe.meets == 1 && OverlapProbe.completed == 1 && OverlapProbe.timedOut == 0 && OverlapProbe.inWindow > 0 && held != null && ABStacked.LastFloors > 0,
                        new { OverlapProbe.meets, OverlapProbe.completed, OverlapProbe.timedOut, OverlapProbe.inWindow, heldCall, ABStacked.LastFloors });
                    Check("overlap: the bake's map pipelines keep the host's blend", OverlapProbe.changed == 0, new { OverlapProbe.changed, OverlapProbe.lookups, OverlapProbe.inWindow });
                    bool same = held != null && plain != null && new[] { (0.25f, 0.25f), (0.75f, 0.25f), (0.25f, 0.75f) }.All(q => At(held, q.Item1, q.Item2).SequenceEqual(At(plain, q.Item1, q.Item2)));
                    Check("overlap: the overlapping bake's glow, alpha and multiply pixels match a bake without the overlap", same, new { held = Quads(held), plain = Quads(plain) });
                    StackedBake.extra = null;
                    if (model != null && !model.Destroyed) model.Destroy();
                },
            });
        }
    }

    // frames: the payload of the first lower-floor draw (queue 3000, ABStackedWaylith.LayerQueue) when captured and when the render
    // thread draws it. Holding the render thread 55 ms (ten times) lets the next frame be captured first.
    static class FrameProbe
    {
        sealed class Snap { public int number; public Waylith.Rendering.MaterialUniformBytes uniforms; public Waylith.Rendering.Texture texture; }
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Waylith.Rendering.MeshDrawFrame, Snap> captured = new System.Runtime.CompilerServices.ConditionalWeakTable<Waylith.Rendering.MeshDrawFrame, Snap>();
        public static readonly System.Collections.Concurrent.ConcurrentQueue<object> samples = new System.Collections.Concurrent.ConcurrentQueue<object>();
        public static readonly HashSet<string> capturedTextures = new HashSet<string>();
        public static volatile bool watch, hold;
        public static int observations, mismatches, textureMismatches, delayed;
        static bool installed;
        public static void Install()
        {
            if (installed) return;
            installed = true;
            Type v = AccessTools.Inner(typeof(ABStackedWaylith), "ViewFeature");
            var h = new Harmony("aasb.stacked-render.frames");
            h.Patch(AccessTools.Method(v, "CaptureFrame"), postfix: new HarmonyMethod(typeof(FrameProbe), nameof(Captured)));
            h.Patch(AccessTools.Method(v, "DrawLayers"), prefix: new HarmonyMethod(typeof(FrameProbe), nameof(Drawn)));
        }
        public static void Reset(bool held)
        {
            // A pooled frame can be reused while the probe is off between steps.
            captured.Clear();
            observations = mismatches = textureMismatches = delayed = 0;
            while (samples.TryDequeue(out _)) { }
            lock (capturedTextures) capturedTextures.Clear();
            hold = held; watch = true;
        }
        static Waylith.Rendering.FinalDrawItem First(Waylith.Rendering.MeshDrawFrame f) => f.Draws.FirstOrDefault(i => i.RenderQueue == 3000);
        static void Captured(object __result)
        {
            if (!watch || __result == null) return;
            var f = (Waylith.Rendering.MeshDrawFrame)AccessTools.Field(__result.GetType(), "frame").GetValue(__result);
            var i = f == null ? null : First(f);
            if (i == null) return;
            captured.AddOrUpdate(f, new Snap { number = f.FrameNumber, uniforms = i.Uniforms, texture = i.Resources[0] });
            lock (capturedTextures) capturedTextures.Add(i.Resources[0]?.Name ?? "null");
        }
        static void Drawn(Waylith.Rendering.MeshDrawFrame frame)
        {
            if (!watch || !captured.TryGetValue(frame, out Snap before) || before.number != frame.FrameNumber) return;
            if (hold && delayed < 10) { delayed++; System.Threading.Thread.Sleep(55); }
            var i = First(frame);
            if (i == null) return;
            observations++;
            bool texture = !ReferenceEquals(before.texture, i.Resources[0]);
            if (texture) textureMismatches++;
            if (texture || !before.uniforms.Equals(i.Uniforms))
            {
                mismatches++;
                if (samples.Count < 20) samples.Enqueue(new { frame = frame.FrameNumber, hasOverride = i.HasOverride, rectBefore = before.uniforms.ReadVector4(0).ToString(), rectDraw = i.Uniforms.ReadVector4(0).ToString(),
                    textureBefore = before.texture?.Name, textureDraw = i.Resources[0]?.Name });
            }
        }
    }

    void AddFrames()
    {
        // Patched before any stacked frame is drawn: once the render thread's caller is compiled,
        // DrawLayers may be inlined into it and a later patch would never run.
        FrameProbe.Install();
        IntVec3 centre = IntVec3.Invalid;
        foreach (string mode in new[] { "pan", "switch" })
            foreach (bool held in new[] { false, true })
            {
                string md = mode; bool hd = held; string name = "frames-" + md + (hd ? "-held" : "-free");
                Add(new StackedStep
                {
                    name = name, band = s0 + 1, centre = bug, size = 9f, settle = 150, shot = false,
                    pre = () =>
                    {
                        if (!centre.IsValid)
                        {
                            // From +1 west of the middle, a hole down to the ground floor; from +2 east of it,
                            // open air down to +1 only: the two views' lowest floors differ.
                            Hour(12);
                            centre = b.RectOfBand(s0 + 1).CenterCell;
                            for (int dx = -34; dx <= 34; dx++)
                                for (int dz = -20; dz <= 20; dz++)
                                    for (int j = -1; j <= 1; j++)
                                    {
                                        IntVec3 q = Up(centre, j) + new IntVec3(dx, 0, dz);
                                        foreach (Thing t in q.GetThingList(m).ToList()) if (!t.Destroyed && (t.def.destroyable || t is Pawn)) t.Destroy(DestroyMode.Vanish);
                                        m.terrainGrid.SetTerrain(q, j < 0 || (j == 0 && (dx > -13 || dx < -17 || Math.Abs(dz) > 3)) ? TerrainDefOf.Concrete : ABDefOf.AB_OpenAir);
                                        m.fogGrid.Unfog(q); m.roofGrid.SetRoof(q, null);
                                    }
                            m.mapDrawer.RegenerateEverythingNow();
                        }
                        FrameProbe.Reset(hd);
                    },
                    each = () =>
                    {
                        if (md == "pan")
                        {
                            ABBandView.SetBand(m, s0 + 1, false);
                            IntVec3 p = centre + IntVec3.West * 15 + IntVec3.East * (frame % 4 * 2);
                            Find.CameraDriver.SetRootPosAndSize(p.ToVector3Shifted(), 9f);
                        }
                        else
                        {
                            bool west = frame % 8 < 4;
                            ABBandView.SetBand(m, west ? s0 + 1 : s0 + 2, false);
                            IntVec3 p = west ? centre + IntVec3.West * 15 : Up(centre, 1) + IntVec3.East * 15;
                            Find.CameraDriver.SetRootPosAndSize(p.ToVector3Shifted(), 7f);
                        }
                    },
                    post = () =>
                    {
                        FrameProbe.watch = false;
                        int textures; lock (FrameProbe.capturedTextures) textures = FrameProbe.capturedTextures.Count;
                        c.Event("frame-integrity", new { mode = md, held = hd, FrameProbe.observations, FrameProbe.mismatches, FrameProbe.textureMismatches, FrameProbe.delayed, capturedTextures = textures, samples = FrameProbe.samples.ToArray() });
                        if (hd) Check(name + ": the render thread was held ten times", FrameProbe.delayed == 10, new { FrameProbe.delayed });
                        if (md == "switch") Check(name + ": the lowest floor's image changes between the two views", textures >= 2, new { textures });
                        Check(name + ": every lower-floor draw is drawn with the texture, rectangle and tint it was captured with",
                            FrameProbe.observations >= 20 && FrameProbe.mismatches == 0, new { FrameProbe.observations, FrameProbe.mismatches, FrameProbe.textureMismatches, samples = FrameProbe.samples.ToArray() });
                    },
                });
            }
    }

    // resize: the window at three sizes and back. Each frame slot has its own viewed image at the window's
    // size, every slot is composited, and the lower marker shows through the opening at every size.
    void AddResize()
    {
        Material marker = MaterialPool.MatFrom(BaseContent.WhiteTex, ShaderDatabase.Transparent, Color.magenta, 3000);
        StackedDraws.Install();
        int[] before = null;
        int[] widths = { 1920, 1280, 1600, 2400, 1920 };
        for (int k = 0; k < widths.Length; k++)
        {
            int w = widths[k];
            bool first = k == 0, last = k == widths.Length - 1;
            Add(new StackedStep
            {
                name = "resize-" + k + "-" + w, band = s0 + 1, centre = bug, size = 11f, settle = 120,
                pre = () =>
                {
                    if (first)
                    {
                        Hour(12); DimOff(true);
                        LayWide(7, (o, k) => k == 0 ? TerrainDefOf.Concrete : ABDefOf.AB_OpenAir);
                        m.mapDrawer.RegenerateEverythingNow();
                        StackedDraws.inDynamic = () => Graphics.DrawMesh(MeshPool.plane10, Matrix4x4.TRS(Up(bug, -1).ToVector3ShiftedWithAltitude(AltitudeLayer.MoteOverhead), Quaternion.identity, Vector3.one * 2), marker, 0);
                    }
                    Screen.SetResolution(w, w * 5 / 8, FullScreenMode.Windowed);
                    before = (int[])SlotComposites().Clone();
                },
                check = img =>
                {
                    var rgb = Rgb(img, StackedPixels.ScreenRect(bug.x + .2f, bug.z + .2f, bug.x + .8f, bug.z + .8f));
                    object view = ViewState();
                    var mine = (RimWorldWaylith.Rendering.SceneColorTargets)AccessTools.Field(view.GetType(), "mine").GetValue(view);
                    var textures = (Waylith.Rendering.Texture2D[])AccessTools.Field(view.GetType(), "textures").GetValue(view);
                    int slots = ViewSlots();
                    var images = Enumerable.Range(0, slots).Select(i => mine.Current(i)).ToArray();
                    var handles = images.Select(t => t.Color).ToArray();
                    bool bound = Enumerable.Range(0, slots).All(i => ReferenceEquals(textures[i].GpuResource, images[i].Color));
                    var used = Enumerable.Range(0, slots).Select(i => SlotComposites()[i] - before[i]).ToArray();
                    c.Event("resize", new { requested = w, shot = new[] { img?.w ?? 0, img?.h ?? 0 }, screen = new[] { Screen.width, Screen.height }, rgb, slots, distinct = handles.Distinct().Count(),
                        sizes = images.Select(t => t.Width + "x" + t.Height).ToArray(), bound, used });
                    Check("resize " + w + ": the lower marker shows through the opening", rgb[0] > 200 && rgb[1] < 70 && rgb[2] > 200, new { rgb });
                    Check("resize " + w + ": each frame slot has its own viewed image at the window's size", slots >= 1 && handles.Distinct().Count() == slots && bound
                        && images.All(t => t.Width == img.w && t.Height == img.h), new { distinct = handles.Distinct().Count(), bound, sizes = images.Select(t => t.Width + "x" + t.Height).ToArray(), shot = new[] { img.w, img.h } });
                    Check("resize " + w + ": every frame slot was composited", used.All(x => x > 0), new { used });
                },
                post = () => { if (last) { StackedDraws.inDynamic = null; DimOff(false); } },
            });
        }
    }

    // Observe the engine calls that allocate, copy and bind the images. These patches belong
    // to the rendered test adapter and work with both the original and shared scene storage.
    static class SceneStorageProbe
    {
        public const string HarmonyId = "aasb.stacked-render.scene-storage";
        static readonly Harmony harmony = new Harmony(HarmonyId);
        static readonly object gate = new object();
        static readonly PropertyInfo allocatedBytes = AccessTools.Property(typeof(W.GpuTextureAllocation), "AllocatedBytes");
        static readonly HashSet<W.GpuTextureAllocation> allocations = new();
        static readonly HashSet<int> slots = new();
        static readonly Dictionary<object, Packet> pending = new();
        static readonly List<string> errors = new();
        static readonly HashSet<Brutal.VulkanApi.VkImage> sources = new();
        static readonly Dictionary<string, W.Texture> copied = new();
        static readonly Dictionary<string, int> pointCopies = new();
        static readonly HashSet<W.Texture> resolved = new();
        static readonly ConditionalWeakTable<object, SliceCheck> scissors = new();
        static SliceCheck floorScissors;
        static Brutal.VulkanApi.VkImage floorColor;
        static int width, height, expectedCopies, expectedReaders, reads, packetSlot;
        static int copies, descriptors, instanced, packets, crossPacket, crossFloor, refused, rolledBack, retired, retainedReads;
        static int fullSlices, croppedSlices, scissorErrors;
        static long peakBytes;
        static bool refuseNext;
        static object refusedPayload;
        [ThreadStatic] static Packet recording;

        sealed class Packet
        {
            public readonly HashSet<W.GpuTextureAllocation> allocations = new();
            public readonly HashSet<Brutal.VulkanApi.VkDescriptorSet> sets = new();
            public readonly List<W.FinalDrawItem> retainedReaders = new();
        }

        sealed class SliceCheck
        {
            public VkRect2D composite;
            public int beforeCopy, afterCopy, grabQueues;
        }

        static object Field(object value, string name) => AccessTools.Field(value.GetType(), name).GetValue(value);
        static int Count(object value, string name) => ((System.Collections.IList)Field(value, name)).Count;
        static long Bytes(W.GpuTextureAllocation allocation) => (long)allocatedBytes.GetValue(allocation);
        static void Require(bool pass, string error)
        {
            if (!pass && errors.Count < 20) errors.Add(error);
        }

        public static void Install()
        {
            void Patch(Type type, string method, string prefix = null, string postfix = null)
            {
                harmony.Patch(AccessTools.DeclaredMethod(type, method),
                    prefix == null ? null : new HarmonyMethod(typeof(SceneStorageProbe), prefix),
                    postfix == null ? null : new HarmonyMethod(typeof(SceneStorageProbe), postfix));
            }
            Type feature = AccessTools.Inner(typeof(SW), "Feature");
            Type payload = AccessTools.Inner(typeof(SW), "Payload");
            Type scene = AccessTools.Inner(typeof(SW), "FloorScene");
            Patch(feature, "Build", postfix: nameof(Built));
            Patch(feature, "RecordFloors", nameof(BeginPacket), nameof(EndPacket));
            harmony.Patch(AccessTools.DeclaredMethod(feature, "RecordSlice"),
                transpiler: new HarmonyMethod(typeof(SceneStorageProbe), nameof(ObserveScissor)));
            Patch(payload, "DisposeFloors", postfix: nameof(Cleared));
            Patch(payload, "Dispose", nameof(Release));
            Patch(scene, "Dispose", nameof(Retire));
            Patch(scene, "Bind", nameof(BeginFloor));
            Patch(typeof(W.SceneGrabTargets), "RecordGrab", postfix: nameof(Copied));
            Patch(typeof(W.MeshBatchRenderer), "ResolveTextureBinding", postfix: nameof(Resolve));
            Patch(typeof(W.MeshBatchRenderer), "CreateOverrideMaterialDescriptorSet", postfix: nameof(Read));
            Patch(typeof(W.MeshBatchRenderer), "GetOrCreateInstancedMaterialSet", postfix: nameof(Read));
        }

        public static void Stop() => harmony.UnpatchAll(HarmonyId);
        public static void RefuseNext() { lock (gate) refuseNext = true; }

        static void Built(object p, ref string __result)
        {
            if (__result != null) return;
            lock (gate)
            {
                var floors = (System.Collections.IList)Field(p, "floors");
                for (int i = 0; i < floors.Count; i++)
                {
                    var floor = floors[i];
                    if (Field(floor, "scene") == null) continue;
                    var req = SW.Requests[i];
                    int w = (int)Field(floor, "width"), h = (int)Field(floor, "height");
                    int x = Math.Max(0, (int)Math.Floor(req.u0 * w) - 2);
                    int y = Math.Max(0, (int)Math.Floor((1f - req.v1) * h) - 2);
                    int right = Math.Min(w, (int)Math.Ceiling(req.u1 * w) + 2);
                    int bottom = Math.Min(h, (int)Math.Ceiling((1f - req.v0) * h) + 2);
                    var grabs = (List<W.SceneGrabPoint>)Field(floor, "grabs");
                    scissors.Add(floor, new SliceCheck
                    {
                        composite = new VkRect2D
                        {
                            Offset = new VkOffset2D { X = x, Y = y },
                            Extent = new VkExtent2D { Width = right - x, Height = bottom - y },
                        },
                        grabQueues = grabs.Select(g => g.Queue).Distinct().Count(),
                    });
                }
                if (!refuseNext) return;
                refuseNext = false;
                Require(floors.Cast<object>().Count(floor => Field(floor, "scene") != null) == 3,
                    "refusal must reach all three acquired reader floors");
                refusedPayload = p;
                refused++;
                __result = "test refusal after lower scene acquisition";
            }
        }

        static void Cleared(object __instance)
        {
            lock (gate)
            {
                if (!ReferenceEquals(refusedPayload, __instance)) return;
                Require(Count(__instance, "floors") == 0, "refused floors survived rollback");
                rolledBack++;
                refusedPayload = null;
            }
        }

        static IEnumerable<CodeInstruction> ObserveScissor(IEnumerable<CodeInstruction> instructions)
        {
            int matches = 0;
            var patched = new List<CodeInstruction>();
            foreach (var instruction in instructions)
            {
                if (instruction.operand is MethodInfo method && method.Name == "SetScissor")
                {
                    patched.Add(new CodeInstruction(OpCodes.Dup).MoveLabelsFrom(instruction));
                    patched.Add(new CodeInstruction(OpCodes.Ldarg_1));
                    patched.Add(new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(SceneStorageProbe), nameof(Scissor))));
                    matches++;
                }
                patched.Add(instruction);
            }
            if (matches != 1) throw new InvalidOperationException("Expected one submission of a lower-floor scissor");
            return patched;
        }

        static void Scissor(ReadOnlySpan<VkRect2D> rects, object floor)
        {
            if (recording == null || !scissors.TryGetValue(floor, out var check)) return;
            lock (gate)
            {
                var full = new VkRect2D { Extent = new VkExtent2D { Width = width, Height = height } };
                bool afterCopy = copied.Count == expectedCopies;
                var expected = afterCopy ? check.composite : full;
                if (rects.Length != 1 || !rects[0].Equals(expected)) scissorErrors++;
                if (afterCopy)
                {
                    check.afterCopy++;
                    if (rects.Length == 1 && !rects[0].Equals(full)) croppedSlices++;
                }
                else
                {
                    check.beforeCopy++;
                    fullSlices++;
                }
            }
        }

        static void BeginPacket(object __instance, object p)
        {
            lock (gate)
            {
                recording = new Packet();
                foreach (object kept in (System.Collections.IList)Field(p, "kept"))
                    recording.retainedReaders.AddRange(((W.FinalDrawItem[])Field(kept, "items"))
                        .Where(item => item?.Binding.Shader.SceneGrab != null));
                pending.Add(p, recording);
                packetSlot = ((Waylith.Graphics.IRenderContext)Field(__instance, "rc")).SubmissionFrameIndex;
                sources.Clear();
                expectedCopies = 0;
            }
        }

        static void EndPacket(object p)
        {
            lock (gate)
            {
                FinishFloor();
                if (sources.Count == 0) pending.Remove(p);
                else
                {
                    Require(sources.Count == 3, "reader packet did not draw three different floor colors");
                    Require(recording.retainedReaders.Count == 0, "kept scene readers were not replayed");
                    packets++;
                }
                recording = null;
            }
        }

        static void BeginFloor(object floor)
        {
            lock (gate)
            {
                FinishFloor();
                copied.Clear();
                resolved.Clear();
                reads = 0;
                expectedCopies = Count(floor, "grabs");
                expectedReaders = Count(floor, "readers");
                scissors.TryGetValue(floor, out floorScissors);
                floorColor = (Brutal.VulkanApi.VkImage)Field(floor, "color");
                width = (int)Field(floor, "width");
                height = (int)Field(floor, "height");
                var area = (Brutal.VulkanApi.VkRect2D)Field(floor, "area");
                Require(sources.Add(floorColor), "same source image used for different floors");
                Require(area.Offset.X == 0 && area.Offset.Y == 0 && area.Extent.Width == width && area.Extent.Height == height,
                    "reader did not render the full floor");
            }
        }

        static void FinishFloor()
        {
            if (expectedCopies == 0) return;
            Require(copied.Count == expectedCopies && resolved.Count == expectedCopies && reads == expectedReaders,
                $"floor copied {copied.Count}/{expectedCopies}, resolved {resolved.Count}/{expectedCopies}, bound {reads}/{expectedReaders}");
            if (floorScissors == null || floorScissors.beforeCopy != floorScissors.grabQueues || floorScissors.afterCopy != 1)
                scissorErrors++;
        }

        static void Copied(W.SceneGrabPoint point, Brutal.VulkanApi.VkImage sceneImage)
        {
            if (recording == null) return;
            lock (gate)
            {
                var allocation = point.Texture.GpuResource;
                Require(floorColor.Equals(sceneImage), "copy used the wrong floor");
                Require(!copied.ContainsValue(point.Texture) &&
                    !copied.Values.Any(texture => ReferenceEquals(texture.GpuResource, allocation)) &&
                    copied.TryAdd(point.Name, point.Texture), "different points must have distinct textures and images");
                W.SceneGrabRegistry.TryResolve(point.Name, out var host);
                Require(host != null && host.Texture != point.Texture && host.Texture.GpuResource != allocation,
                    "lower point replaced the registered host texture");
                Require(point.Texture.width == width && point.Texture.height == height, "copy extent differs from floor extent");
                Require(allocation != null && !allocation.IsDisposed && Bytes(allocation) > 0, "copy has no attached allocation");
                if (allocation == null) return;
                if (pending.Any(pair => pair.Value != recording && pair.Value.allocations.Contains(allocation))) crossPacket++;
                if (!recording.allocations.Add(allocation)) crossFloor++;
                if (allocations.Add(allocation)) peakBytes = Math.Max(peakBytes, allocations.Sum(Bytes));
                slots.Add(packetSlot);
                copies++;
                pointCopies[point.Name] = pointCopies.GetValueOrDefault(point.Name) + 1;
            }
        }

        static void Resolve(W.Texture texture, Brutal.VulkanApi.VkDescriptorImageInfo __result)
        {
            if (recording == null || texture == null) return;
            lock (gate)
            {
                if (!copied.ContainsValue(texture)) return;
                resolved.Add(texture);
                Require(__result.ImageView.Equals(texture.GpuResource.ImageView)
                    && __result.ImageLayout == Brutal.VulkanApi.VkImageLayout.ShaderReadOnlyOptimal,
                    "resolved descriptor has the wrong native view or layout");
            }
        }

        static void Read(W.FinalDrawItem draw, Brutal.VulkanApi.VkDescriptorSet __result)
        {
            if (recording == null) return;
            var host = draw.Binding.Shader.SceneGrab;
            if (host == null) return;
            lock (gate)
            {
                foreach (var slot in draw.Binding.Shader.MaterialLayout.TextureSlots)
                {
                    if (slot.PropertyId != host.TexturePropertyId) continue;
                    Require(draw.HasOverride && copied.TryGetValue(host.Name, out var current)
                        && ReferenceEquals(draw.Resources[slot.ResourceSlot], current),
                        "reader did not bind its named copy from the current floor");
                    Require(!__result.IsNull() &&
                        !pending.Any(pair => pair.Value != recording && pair.Value.sets.Contains(__result)),
                        "reader descriptor missing or owned by a pending packet");
                    recording.sets.Add(__result);
                    reads++;
                    descriptors++;
                    if (draw.Instancing != null) instanced++;
                    int keptIndex = recording.retainedReaders.FindIndex(item => item.Mesh.Equals(draw.Mesh)
                        && item.Matrix == draw.Matrix && item.Binding.Shader == draw.Binding.Shader);
                    if (keptIndex >= 0)
                    {
                        var kept = recording.retainedReaders[keptIndex];
                        Require(!ReferenceEquals(kept, draw) && !kept.HasOverride,
                            "kept reader was mutated instead of making a frame-owned override");
                        recording.retainedReaders.RemoveAt(keptIndex);
                        retainedReads++;
                    }
                }
            }
        }

        static void Release(object __instance)
        {
            lock (gate)
            {
                if (pending.Remove(__instance, out var packet))
                    Require(packet.allocations.All(a => !a.IsDisposed && Bytes(a) > 0), "pending packet lost its allocation");
            }
        }

        static void Retire(object __instance)
        {
            lock (gate)
            {
                if (AccessTools.Field(__instance.GetType(), "users") is FieldInfo users)
                    Require((int)users.GetValue(__instance) == 0, "scene retired while a floor still used its render passes");
                retired++;
            }
        }

        public sealed record Snapshot(int Active, long Bytes, int Created, int Copies, int Descriptors, int SecondPointCopies);

        public static Snapshot Sample(Context c, string phase)
        {
            lock (gate)
            {
                int active = allocations.Count(a => !a.IsDisposed);
                long bytes = allocations.Sum(Bytes);
                var sample = new Snapshot(active, bytes, allocations.Count, copies, descriptors, pointCopies.GetValueOrDefault("StackedGrab2"));
                c.Event("lower-scene-storage", new { phase, sample,
                    instanced, slots = slots.OrderBy(i => i).ToArray(), packets, crossPacket, crossFloor, peakBytes,
                    retainedReads, fullSlices, croppedSlices, scissorErrors,
                    refused, rolledBack, retired, pending = pending.Count, errors = errors.ToArray() });
                return sample;
            }
        }

        public static void VerifyRetirement(Action<string, bool, object> check, bool tied)
        {
            lock (gate)
            {
                check("current-floor copies and native bindings", errors.Count == 0 && packets > 0
                    && copies > 0 && descriptors > copies && retainedReads > 0
                    && (instanced > 0) == tied, errors.ToArray());
                check("submitted reader scissors stay full before copies and match the padded compositor afterward",
                    scissorErrors == 0 && fullSlices > 0 && croppedSlices > 0,
                    new { scissorErrors, fullSlices, croppedSlices });
                check("reuse across floors and both pending submission slots", slots.Count == 2 && crossPacket > 0 && crossFloor > 0,
                    new { slots = slots.ToArray(), crossPacket, crossFloor });
                check("scene rollback and retirement", refused == 1 && rolledBack == 1 && retired > 0
                    && pending.Count == 0 && allocations.All(a => a.IsDisposed && Bytes(a) == 0),
                    new { refused, rolledBack, retired, pending = pending.Count });
            }
        }
    }

    void AddSceneStorage()
    {
        bool tied = c.Parameter("sceneTied", "0") == "1";
        bool originalKeep = SW.Keep;
        previousKeep ??= originalKeep;
        var centre = Up(bug, 2);
        var palette = new[] { Color.red, Color.green, Color.blue };
        var planes = new List<(LayerSubMesh mesh, int floor)>();
        var readers = new List<(LayerSubMesh mesh, Material material)>();
        var layers = new HashSet<SectionLayer>();
        string[] names = { "StackedGrab1", "StackedGrab2", "StackedGrabTied" };
        var materials = names.Take(tied ? 3 : 2)
            .Select(name => new Material(DefDatabase<ShaderDef>.GetNamed(name).Shader)).ToArray();
        var instanced = tied ? new Material(materials[2]) { enableInstancing = true } : null;
        var remote = tied ? null : new Material(materials[1]);
        const int remoteDistance = 16;
        const float zoom = 9f;
        if (remote != null) remote.SetFloat("_ShiftLeft", remoteDistance / (2f * zoom));
        var matrices = new Matrix4x4[2];
        var idleMaterial = MaterialPool.MatFrom(BaseContent.WhiteTex, ShaderDatabase.Cutout, Color.green, 3400);
        int steadyCount = tied ? 3 : 2;
        int initialWidth = 0, initialHeight = 0, initialCreated = 0;

        SceneStorageProbe.Install();
        StackedDraws.Install();
        IntVec3 At(int floor, int dz) => Up(bug, floor - 1) + new IntVec3(4 * (floor - 1), 0, dz);
        Material Marker(Color color) => MaterialPool.MatFrom(BaseContent.WhiteTex, ShaderDatabase.Cutout, color, 2400);
        LayerSubMesh Plane(IntVec3 pos, Material material, float altitude, IntVec3? sectionAt = null,
            float halfWidth = .7f, float halfHeight = .7f)
        {
            var layer = m.mapDrawer.SectionAt(sectionAt ?? pos).GetLayer(typeof(StackedProbeLayer));
            layers.Add(layer);
            var mesh = new LayerSubMesh(new Mesh(), material);
            layer.subMeshes.Add(mesh);
            Vector3 origin = pos.ToVector3Shifted();
            foreach (var offset in new[] { new Vector3(-1, 0, -1), new Vector3(-1, 0, 1),
                new Vector3(1, 0, 1), new Vector3(1, 0, -1) })
                mesh.verts.Add(new Vector3(origin.x + offset.x * halfWidth, altitude, origin.z + offset.z * halfHeight));
            mesh.tris.AddRange(new[] { 0, 1, 2, 0, 2, 3 });
            mesh.uvs.AddRange(new[] { new Vector3(0, 0, 0), new Vector3(0, 1, 0), new Vector3(1, 1, 0), new Vector3(1, 0, 0) });
            mesh.FinalizeMesh(MeshParts.All);
            return mesh;
        }

        void AddReader(int floor, int dz, Material material) => readers.Add((Plane(At(floor, dz), material, 7f), material));

        void DrawInstances()
        {
            if (!ABStacked.InPassNow) return;
            for (int floor = 0; floor < 3; floor++)
            {
                var pos = At(floor, -5);
                if (!ABStacked.PassRectNow.Contains(pos)) continue;
                for (int instance = 0; instance < matrices.Length; instance++)
                    matrices[instance] = Matrix4x4.TRS(new Vector3(pos.x + .5f + instance, 7f, pos.z + .5f),
                        Quaternion.identity, Vector3.one * .9f);
                Graphics.DrawMeshInstanced(MeshPool.plane10, 0, instanced, matrices, matrices.Length);
            }
        }

        void SetReaders(bool enabled, bool secondOnly = false)
        {
            foreach (var reader in readers)
                if (!secondOnly || reader.material.shader == materials[1].shader)
                    reader.mesh.material = enabled ? reader.material : idleMaterial;
            if (tied) StackedDraws.inDynamic = enabled ? DrawInstances : null;
        }

        Add(new StackedStep
        {
            name = "scene-no-readers", band = s0 + 3, centre = centre, size = zoom, settle = 35,
            pre = () =>
            {
                DimOff(true);
                ClearView();
                LayWide(7, (offset, floor) => floor == 0 || (floor == 1 && offset.x >= -1) || (floor == 2 && offset.x >= 2)
                    ? TerrainDefOf.Concrete : ABDefOf.AB_OpenAir);
                m.mapDrawer.RegenerateEverythingNow();
                for (int floor = 0; floor < 3; floor++)
                {
                    foreach (int dz in tied ? new[] { -5, 5 } : Array.Empty<int>())
                        planes.Add((Plane(At(floor, dz), Marker(palette[floor]), 6f), floor));
                    foreach (int dz in new[] { -3, 0, 3 })
                    {
                        planes.Add((Plane(At(floor, dz), Marker(palette[floor]), 6f), floor));
                        Plane(At(floor, dz), idleMaterial, 4f);
                    }
                }
            },
            check = img =>
            {
                initialWidth = img.w;
                initialHeight = img.h;
                var sample = SceneStorageProbe.Sample(c, "before");
                Check("three ordinary floors need no temporary scene colors", ABStacked.LastFloors == 3
                    && sample.Created == 0 && sample.Bytes == 0 && sample.Copies == 0 && sample.Descriptors == 0, sample);
            }
        });

        void AddColorSwap(int cycle, Action before = null)
        {
            Add(new StackedStep
            {
                name = "scene-color-swap-" + cycle, band = s0 + 3, centre = centre, size = zoom,
                settle = before == null ? 45 : 90,
                pre = () =>
                {
                    SW.Keep = cycle < 2;
                    before?.Invoke();
                    foreach (var plane in planes)
                        plane.mesh.material = Marker(palette[(plane.floor + cycle) % palette.Length]);
                    if (cycle == 1) SceneStorageProbe.RefuseNext();
                    if (cycle != 0) return;
                    if (tied) StackedDraws.inDynamic = DrawInstances;
                    else
                    {
                        var visible = At(2, -1);
                        var source = visible + IntVec3.West * (remoteDistance + 1);
                        // Put the distant geometry in the visible section so the test isolates the GPU scissors.
                        Plane(source, Marker(Color.cyan), 6f, visible, 1.9f, 3f);
                        readers.Add((Plane(source, materials[0], 7f, visible, 1.9f, 3f), materials[0]));
                        AddReader(2, -1, remote);
                    }
                    for (int floor = 0; floor < 3; floor++)
                    {
                        if (tied) AddReader(floor, 5, materials[2]);
                        AddReader(floor, 0, materials[0]);
                        AddReader(floor, 3, materials[0]);
                        AddReader(floor, 3, materials[1]);
                    }
                },
                check = img =>
                {
                    for (int floor = 0; floor < 3; floor++)
                    {
                        int channel = (floor + cycle) % palette.Length;
                        double[] Pixel(int dz)
                        {
                            int x = centre.x + 4 * (floor - 1), z = centre.z + dz;
                            return Rgb(img, StackedPixels.ScreenRect(x + .3f, z + .3f, x + .7f, z + .7f));
                        }
                        bool IsColor(double[] rgb) => rgb[(channel + 1) % 3] < 10 && rgb[(channel + 2) % 3] < 10;
                        bool SingleStep(double[] rgb) => IsColor(rgb) && rgb[channel] > 115 && rgb[channel] < 200;
                        var full = Pixel(-3);
                        var half = Pixel(0);
                        var twice = Pixel(3);
                        Check("current floor color at both queue boundaries", IsColor(full) && full[channel] > 245
                            && SingleStep(half) && IsColor(twice) && twice[channel] > 35 && twice[channel] < half[channel] - 20,
                            new { cycle, floor, channel, full, half, twice });
                        if (tied)
                        {
                            var regular = Pixel(5);
                            var instance = Pixel(-5);
                            Check("distinct point at the first queue works for regular and instanced readers",
                                SingleStep(regular) && SingleStep(instance), new { cycle, floor, channel, regular, instance });
                        }
                    }
                    if (!tied)
                    {
                        int x = centre.x + 4, z = centre.z - 1;
                        var target = StackedPixels.ScreenRect(x + .3f, z + .3f, x + .7f, z + .7f);
                        var source = StackedPixels.ScreenRect(x - remoteDistance + .3f, z + .3f,
                            x - remoteDistance + .7f, z + .7f);
                        var request = SW.Requests.Single(q => q.band == s0 + 2);
                        var rgb = Rgb(img, target);
                        Check("final reader shows the distant color from both full copies",
                            source.width > 0 && source.xMax + 2 < request.u0 * Screen.width
                            && rgb[0] < 10 && Math.Abs(rgb[1] - 64) < 8 && Math.Abs(rgb[2] - 64) < 8,
                            new { rgb, target = target.ToString(), source = source.ToString(), request.u0, request.u1 });
                    }
                    var sample = SceneStorageProbe.Sample(c, "swap-" + cycle);
                    Check("one temporary scene color per named point", sample.Active == steadyCount
                        && sample.Bytes >= (long)steadyCount * img.w * img.h * 4, new { sample, img.w, img.h });
                    if (cycle == 0) initialCreated = sample.Created;
                    if (cycle == 1 || cycle == 2)
                        Check("retained and live replay reuse the initial colors", sample.Created == initialCreated, sample);
                    if (cycle == 3)
                        Check("resize creates an immutable-extent group", (img.w != initialWidth || img.h != initialHeight)
                            && sample.Created == initialCreated + steadyCount, new { sample, img.w, img.h, initialWidth, initialHeight });
                    Check("requested retained or live floor path", SW.Keep ? SW.KeptUsed > 0 : SW.KeptUsed == 0);
                }
            });
        }

        for (int cycle = 0; cycle < 3; cycle++) AddColorSwap(cycle);
        if (!tied)
        {
            SceneStorageProbe.Snapshot partialStart = null;
            Add(new StackedStep
            {
                name = "scene-partial-idle", band = s0 + 3, centre = centre, size = 9f, settle = 45, shot = false,
                pre = () => SetReaders(false, secondOnly: true),
                each = () =>
                {
                    // Leave any previously captured two-point packets time to record.
                    if (frame == 10) partialStart = SceneStorageProbe.Sample(c, "partial-idle-settled");
                },
                post = () =>
                {
                    var sample = SceneStorageProbe.Sample(c, "partial-idle");
                    Check("a busy group preserves its idle point without copying it", sample.Active == steadyCount
                        && sample.Created == initialCreated && sample.Copies > partialStart.Copies
                        && sample.SecondPointCopies == partialStart.SecondPointCopies, new { partialStart, sample });
                    SetReaders(true, secondOnly: true);
                }
            });
            AddColorSwap(3, () => Screen.SetResolution(initialWidth == 1600 ? 1280 : 1600,
                initialWidth == 1600 ? 800 : 1000, FullScreenMode.Windowed));
        }
        Add(new StackedStep
        {
            name = "scene-all-readers-idle", band = s0 + 3, centre = centre, size = 9f, settle = 45, shot = false,
            pre = () => SetReaders(false),
            post = () =>
            {
                var sample = SceneStorageProbe.Sample(c, "idle");
                Check("scene allocation retires while all three lower floors remain visible", ABStacked.LastFloors == 3
                    && sample.Active == 0 && sample.Bytes == 0, sample);
                SetReaders(true);
            }
        });
        AddColorSwap(4);
        if (!tied)
        {
            void CheckAway(string phase, bool arrived)
            {
                var sample = SceneStorageProbe.Sample(c, phase);
                Check("lower colors and scene storage drain on " + phase, arrived && ABStacked.LiveImages == 0
                    && sample.Active == 0 && sample.Bytes == 0, sample);
            }

            Add(new StackedStep
            {
                name = "scene-world-view", band = -1, settle = 40, shot = false,
                pre = () => CameraJumper.TryShowWorld(),
                post = () =>
                {
                    CheckAway("world view", !WorldRendererUtility.DrawingMap);
                    CameraJumper.TryHideWorld();
                }
            });
            AddColorSwap(5);
            Add(new StackedStep
            {
                name = "scene-second-map", band = -1, settle = 40, shot = false,
                pre = () =>
                {
                    c.ReleaseForNativeTransition();
                    Current.Game.CurrentMap = StackedFixture.Other;
                },
                post = () =>
                {
                    CheckAway("second map", StackedFixture.Other != null && Find.CurrentMap == StackedFixture.Other);
                    Current.Game.CurrentMap = m;
                    c.AcquireNativeMap();
                    c.ConfigureEnvironment(new EnvironmentPolicy { Weather = "Clear", Storyteller = false,
                        RandomDiseases = false, RandomMentalStates = false, SuppressWildlife = true });
                }
            });
            AddColorSwap(6);
        }
        Add(new StackedStep
        {
            name = "scene-drain", band = s0, centre = Up(bug, -1), settle = 45, shot = false,
            pre = () =>
            {
                StackedDraws.inDynamic = null;
                Rendering(false);
                foreach (var layer in layers) layer.subMeshes.Clear();
            },
            post = () =>
            {
                SceneStorageProbe.Sample(c, "drain");
                SceneStorageProbe.VerifyRetirement(Check, tied);
                Check("finished lower colors also released during final drain", ABStacked.LiveImages == 0);
                SW.Keep = originalKeep;
                Rendering(true);
                DimOff(false);
                SceneStorageProbe.Stop();
            }
        });
    }

    void AddLowerGrabs()
    {
        IntVec3 lower = Up(bug, -1);
        Pawn reader = null, primer = null;
        var images = new Dictionary<string, StackedPixels.Image>();
        var colors = new[] { Color.red, Color.blue };
        var materials = colors.Select(color => MaterialPool.MatFrom(BaseContent.WhiteTex, ShaderDatabase.Cutout, color, 2400)).ToArray();
        var white = MaterialPool.MatFrom(BaseContent.WhiteTex, ShaderDatabase.Cutout, Color.white, 2400);
        var invis = DefDatabase<HediffDef>.GetNamed("PsychicInvisibility");
        int prime = 0;
        StackedDraws.Install();
        Rendering(true);
        bool priming = false;
        Add(new StackedStep
        {
            name = "lower-grab-prepare", band = s0, centre = lower, settle = 35, shot = false,
            pre = () =>
            {
                DimOff(true); Hour(12);
                LayWide(8, (o, k) => k == 0 ? ((o.x + o.z) % 2 == 0 ? TerrainDefOf.WoodPlankFloor : TerrainDefOf.Concrete)
                    : (k == 1 && o.x > 3 ? TerrainDefOf.Concrete : ABDefOf.AB_OpenAir));
                m.mapDrawer.RegenerateEverythingNow();
                StackedDraws.inDynamic = () =>
                {
                    int band = ABBandView.CurrentBand(m);
                    void Quad(IntVec3 pos, Material mat, float scale) => Graphics.DrawMesh(MeshPool.plane10,
                        Matrix4x4.TRS(pos.ToVector3ShiftedWithAltitude(AltitudeLayer.TerrainScatter), Quaternion.identity, Vector3.one * scale), mat, 0);
                    // Fixed white stripe on the reader's floor, priming color on the viewed floor only.
                    Quad(lower + IntVec3.East, white, 1.5f);
                    if (priming)
                        Quad((band == s0 + 1 ? bug : lower) + IntVec3.East * 7, materials[prime], 12f);
                };
            }
        });
        foreach (int layer in new[] { 0, 1 })
        foreach (int hue in new[] { 0, 1 })
        {
            bool stacked = layer == 1;
            var view = stacked ? bug : lower;
            Add(new StackedStep
            {
                name = "lower-grab-prime-" + (stacked ? "stacked" : "direct") + "-" + hue,
                band = s0 + layer, centre = view + IntVec3.East * 7, size = 7f, settle = 35,
                pre = () =>
                {
                    priming = true;
                    prime = hue;
                    primer = Colonist(view + IntVec3.East * 7, true);
                    primer.Rotation = Rot4.North;
                    primer.health.AddHediff(invis).TryGetComp<HediffComp_Disappears>().ticksToDisappear = 60000;
                },
                check = img =>
                {
                    var centre = view + IntVec3.East * 7;
                    var sample = StackedPixels.ScreenRect(centre.x - 3, centre.z - 3, centre.x - 1, centre.z - 1);
                    int colored = StackedPixels.Count(img, sample, q => hue == 0 ? q.r > q.b + 40 : q.b > q.r + 40);
                    c.Event("qualification-grab-prime", new { stacked, hue, colored, primer = primer.Position.ToString(),
                        invisible = primer.IsPsychologicallyInvisible() });
                    Check("contrasting background under a real invisible pawn", colored > 100 && primer.IsPsychologicallyInvisible(), new { stacked, hue, colored });
                },
                post = () => { priming = false; primer.Destroy(); primer = null; },
            });
            foreach (string state in new[] { "bare", "visible", "invisible", "recovered" })
            {
                string key = (stacked ? "stacked" : "direct") + "-" + hue + "-" + state;
                Add(new StackedStep
                {
                    name = "lower-grab-" + key, band = s0 + layer, centre = view, size = 7f, settle = 38,
                    pre = () =>
                    {
                        if (state == "visible")
                        {
                            if (reader == null)
                            {
                                Rand.PushState(62218);
                                try { reader = Colonist(lower, true); }
                                finally { Rand.PopState(); }
                            }
                            else GenSpawn.Spawn(reader, lower, m);
                            reader.drafter.Drafted = true;
                            reader.Rotation = Rot4.North;
                        }
                        if (state == "invisible")
                            reader.health.AddHediff(invis).TryGetComp<HediffComp_Disappears>().ticksToDisappear = 60000;
                        if (state == "recovered") reader.health.RemoveHediff(reader.health.hediffSet.GetFirstHediffOfDef(invis));
                    },
                    check = img =>
                    {
                        images[key] = img;
                        var rect = StackedPixels.ScreenRect(view.x - .5f, view.z - .4f, view.x + 1.6f, view.z + 2f);
                        int Compare(string other) => images.TryGetValue(other, out var reference) ? StackedPixels.Diff(reference, img, rect, 5, out _, out _) : -1;
                        string prefix = (stacked ? "stacked" : "direct") + "-" + hue + "-";
                        int red = StackedPixels.Count(img, rect, q => q.r > q.b + 40 && q.r > q.g + 40);
                        int blue = StackedPixels.Count(img, rect, q => q.b > q.r + 40 && q.b > q.g + 40);
                        c.Event("qualification-grab", new { key, reader = reader?.Position.ToString(), subject = reader?.thingIDNumber, invisible = reader?.IsPsychologicallyInvisible(),
                            bare = Compare(prefix + "bare"), visible = Compare(prefix + "visible"), direct = Compare("direct-" + hue + "-" + state),
                            priming = hue == 1 ? Compare(key.Replace("-1-", "-0-")) : -1,
                            rgb = Rgb(img, rect), red, blue, grabCount = CounterInt("LayeredGrabCount"), floors = ABStacked.LastFloors, kept = SW.KeptUsed, keep = SW.Keep });
                        if (state == "visible" || state == "recovered")
                            Check(key + " pawn visible", !reader.IsPsychologicallyInvisible() && Compare(prefix + "bare") > 500);
                        if (state == "invisible")
                        {
                            Check(key + " no previous scene color", red + blue < 50, new { red, blue });
                            Check(key + " shimmer differs from bare and visible controls", Compare(prefix + "bare") > 500 && Compare(prefix + "visible") > 500);
                            Check(key + " intended rendering path", stacked ? ABStacked.LastFloors > 0 && (SW.Keep ? SW.KeptUsed > 0 : SW.KeptUsed == 0) : ABStacked.LastFloors == 0);
                            Check(key + " actual invisible pawn on its original floor", reader.IsPsychologicallyInvisible() && ABBands.BandOf(m, reader.Position) == s0);
                        }
                    },
                    post = () =>
                    {
                        if (state == "recovered") reader.DeSpawn();
                        if (layer == 1 && hue == 1 && state == "recovered") { reader.Destroy(); reader = null; StackedDraws.inDynamic = null; DimOff(false); }
                    }
                });
            }
        }
    }

    // invis: a real drafted colonist given psychic invisibility, standing on the edge of a ledge at 23 h (a
    // lamp on each floor) so its upper half is over the opening, and a second one in the middle of solid ground. Bare, seen,
    // invisible and recovered pictures for media; the shimmer must change the pawn's pixels on both.
    void AddRealInvisible()
    {
        Pawn edge = null, ground = null;
        IntVec3 ledge = bug, solid = bug + IntVec3.South * 4;
        StackedPixels.Image bare = null, seen = null;
        foreach (string label in new[] { "bare", "seen", "invisible", "recovered" })
        {
            string v = label;
            Add(new StackedStep
            {
                name = "invis-" + v, band = s0 + 1, centre = bug + IntVec3.South * 2, size = float.Parse(c.Parameter("invSize", "7")), settle = v == "bare" ? 300 : 60,
                pre = () =>
                {
                    if (v == "bare")
                    {
                        DimOff(true); Hour(int.Parse(c.Parameter("invHour", "23")));
                        LayWide(7, (o, k) => k == 0 ? ((o.x + o.z) % 2 == 0 ? TerrainDefOf.WoodPlankFloor : TerrainDefOf.Concrete) : (k == 1 && o.z <= 0 ? TerrainDefOf.Concrete : ABDefOf.AB_OpenAir));
                        // A lamp on each floor, so the night picture has something for the shimmer to bend.
                        Lamp(Up(bug, -1) + new IntVec3(4, 0, 3));
                        Lamp(bug + new IntVec3(4, 0, -3));
                        m.mapDrawer.RegenerateEverythingNow();
                    }
                    if (v == "seen")
                    {
                        Pawn Make(IntVec3 p, int seed)
                        {
                            Rand.PushState(seed);
                            try
                            {
                                Pawn pawn = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer, canGeneratePawnRelations: false, forceGenerateNewPawn: true));
                                GenSpawn.Spawn(pawn, p, m);
                                pawn.drafter.Drafted = true;
                                pawn.Rotation = Rot4.North;
                                return pawn;
                            }
                            finally { Rand.PopState(); }
                        }
                        edge = Make(ledge, 62218);
                        ground = Make(solid, 62218);
                    }
                    if (v == "invisible")
                        foreach (Pawn p in new[] { edge, ground })
                            p.health.AddHediff(DefDatabase<HediffDef>.GetNamed("PsychicInvisibility")).TryGetComp<HediffComp_Disappears>().ticksToDisappear = 60000;
                    if (v == "recovered")
                        foreach (Pawn p in new[] { edge, ground })
                            p.health.RemoveHediff(p.health.hediffSet.GetFirstHediffOfDef(DefDatabase<HediffDef>.GetNamed("PsychicInvisibility")));
                },
                check = img =>
                {
                    if (v == "bare") bare = img;
                    if (v == "seen") seen = img;
                    RectInt Around(IntVec3 p, float z0, float z1) => StackedPixels.ScreenRect(p.x - .6f, p.z + z0, p.x + 1.6f, p.z + z1);
                    int D(StackedPixels.Image other, RectInt r) => other == null ? -1 : StackedPixels.Diff(other, img, r, 3, out _, out _);
                    var d = new
                    {
                        v,
                        invisible = edge?.IsPsychologicallyInvisible(),
                        edgeAirVsBare = D(bare, Around(ledge, 1, 2)), edgeSolidVsBare = D(bare, Around(ledge, -.4f, 1)), groundVsBare = D(bare, Around(solid, -.4f, 2)),
                        edgeAirVsSeen = D(seen, Around(ledge, 1, 2)), edgeSolidVsSeen = D(seen, Around(ledge, -.4f, 1)), groundVsSeen = D(seen, Around(solid, -.4f, 2)),
                        grabs = CounterInt("LayeredGrabCount"),
                    };
                    c.Event("invis", d);
                    c.Event("invis-state", new { redirected = CounterInt("RedirectedFrames"), skips = CounterInt("ViewSkips"), report = ABStacked.Report(), cam = Find.CameraDriver.RootSize, frame = Time.frameCount });
                    if (v == "invisible")
                    {
                        Check("invis: the pawns are invisible", edge.IsPsychologicallyInvisible() && ground.IsPsychologicallyInvisible());
                        Check("invis: the shimmer changes the pawn's pixels over the opening and on solid ground", d.edgeAirVsSeen > 20 && d.groundVsSeen > 20, d);
                        Check("invis: the shimmer is drawn (the pawn differs from the bare floor over the opening)", d.edgeAirVsBare > 20, d);
                    }
                },
                post = () => { if (v == "recovered") { edge.Destroy(); ground.Destroy(); DimOff(false); } },
            });
        }
    }

    // postfx: the colour grade runs on the whole composed picture. Saturation 1, 0, 1 turns a magenta marker
    // on the floor below (through an opening) and a cyan one on the viewed floor grey, then back.
    static class SaturationProbe
    {
        public static float value = -1f;
        static bool installed;
        public static void Install()
        {
            if (installed) return;
            installed = true;
            new Harmony("aasb.stacked-render.postfx").Patch(AccessTools.Method(typeof(SkyManager), "SkyManagerUpdate"), postfix: new HarmonyMethod(typeof(SaturationProbe), nameof(Post)));
        }
        static void Post() { if (value >= 0f && Find.CameraColor != null) Find.CameraColor.saturation = value; }
    }

    void AddPostFx()
    {
        Material pink = MaterialPool.MatFrom(BaseContent.WhiteTex, ShaderDatabase.Transparent, Color.magenta, 2999);
        Material cyan = MaterialPool.MatFrom(BaseContent.WhiteTex, ShaderDatabase.Transparent, Color.cyan, 2999);
        StackedDraws.Install();
        SaturationProbe.Install();
        double[] R(StackedPixels.Image img, int z) => Rgb(img, StackedPixels.ScreenRect(bug.x + .2f, bug.z + z + .2f, bug.x + .8f, bug.z + z + .8f));
        int[] values = { 1, 0, 1 };
        for (int k = 0; k < values.Length; k++)
        {
            int value = values[k], kk = k;
            Add(new StackedStep
            {
                name = "postfx-" + k + "-" + value, band = s0 + 1, centre = bug, size = 11f, settle = 35,
                pre = () =>
                {
                    if (kk == 0)
                    {
                        Hour(12); DimOff(true);
                        LayWide(7, (o, lvl) => lvl == 0 || (lvl == 1 && o.z < 0) ? TerrainDefOf.Concrete : ABDefOf.AB_OpenAir);
                        m.mapDrawer.RegenerateEverythingNow();
                        void Draw(IntVec3 pos, Material mat) => Graphics.DrawMesh(MeshPool.plane10, Matrix4x4.TRS(pos.ToVector3ShiftedWithAltitude(AltitudeLayer.MoteOverhead), Quaternion.identity, Vector3.one * 2), mat, 0);
                        StackedDraws.inDynamic = () => { Draw(Up(bug, -1) + IntVec3.North * 3, pink); Draw(bug + IntVec3.South * 3, cyan); };
                    }
                    SaturationProbe.value = value;
                },
                check = img =>
                {
                    double[] air = R(img, 3), solid = R(img, -3);
                    c.Event("postfx", new { value, air, solid });
                    bool grey(double[] a) => a.Max() - a.Min() < 3;
                    Check("postfx " + k + ": saturation " + value + (value == 0 ? " turns both markers grey" : " shows both markers in colour"),
                        value == 0 ? grey(air) && grey(solid) : air[0] > 210 && air[1] < 25 && solid[0] < 25 && solid[1] > 210, new { air, solid });
                },
                post = () => { if (kk == values.Length - 1) { StackedDraws.inDynamic = null; SaturationProbe.value = -1f; DimOff(false); } },
            });
        }
    }

    static double[] Rgb(StackedPixels.Image a, RectInt area)
    {
        if (a == null) return new double[] { -1, -1, -1 };
        float sx = a.w / (float)Screen.width, sy = a.h / (float)Screen.height;
        int x0 = (int)(area.xMin * sx), x1 = (int)(area.xMax * sx), y0 = (int)(area.yMin * sy), y1 = (int)(area.yMax * sy);
        double r = 0, g = 0, b = 0; int n = 0;
        for (int y = Math.Max(0, y0); y < Math.Min(a.h, y1); y++)
            for (int x = Math.Max(0, x0); x < Math.Min(a.w, x1); x++)
            {
                Color32 p = a.px[y * a.w + x];
                r += p.r; g += p.g; b += p.b; n++;
            }
        if (n == 0) return new double[] { -1, -1, -1 };
        return new[] { Math.Round(r / n, 2), Math.Round(g / n, 2), Math.Round(b / n, 2) };
    }

    static double MaxDiff(double[] a, double[] b) => Math.Max(Math.Abs(a[0] - b[0]), Math.Max(Math.Abs(a[1] - b[1]), Math.Abs(a[2] - b[2])));
    static double Luma(double[] a) => 0.299 * a[0] + 0.587 * a[1] + 0.114 * a[2];

    /// <summary>Bare concrete on the ground and every floor above, over more than a zoomed-in view of
    /// <see cref="bug"/> shows. What the map generated there (ponds, plants, geysers, openings) otherwise
    /// draws, moves and opens the view differently from site to site. Lay the scene on top of it.</summary>
    void ClearView()
    {
        CellRect Area(int k) => CellRect.CenteredOn(Up(bug, k), 61, 41).ClipInsideRect(b.RectOfBand(s0 + 1 + k));
        for (int k = -1; k < ups; k++)
        {
            CellRect r = Area(k);
            // Roofs go first, as in Lay.
            foreach (IntVec3 q in r) m.roofGrid.SetRoof(q, null);
            foreach (IntVec3 q in r)
            {
                foreach (Thing t in q.GetThingList(m).ToList())
                    if (!t.Spawned) continue;
                    else if (t.def.destroyable || t is Pawn) t.Destroy(DestroyMode.Vanish);
                    else t.DeSpawn(); // a geyser
                m.snowGrid.SetDepth(q, 0f);
                if (ModsConfig.BiotechActive && q.IsPolluted(m)) m.pollutionGrid.SetPolluted(q, false, silent: true);
            }
        }
        for (int k = -1; k < ups; k++)
            foreach (IntVec3 q in Area(k))
            {
                m.terrainGrid.SetTerrain(q, TerrainDefOf.Concrete);
                m.terrainGrid.SetTerrainColor(q, null);
                m.fogGrid.Unfog(q);
            }
        m.roofCollapseBuffer.Clear();
    }

    /// <summary>Lay with a radius: floors 0 (the surface) to the top around the bug site.</summary>
    void LayWide(int rad, Func<IntVec3, int, TerrainDef> terrain)
    {
        foreach (IntVec3 p in CellRect.CenteredOn(bug, rad))
            for (int k = -1; k < ups; k++)
            {
                IntVec3 q = Up(p, k);
                foreach (Thing t in q.GetThingList(m).ToList()) if (!t.Destroyed && (t.def.destroyable || t is Pawn)) t.Destroy(DestroyMode.Vanish);
                if (m.snowGrid.GetDepth(q) > 0f) m.snowGrid.SetDepth(q, 0);
                m.roofGrid.SetRoof(q, null);
            }
        foreach (IntVec3 p in CellRect.CenteredOn(bug, rad))
            for (int k = -1; k < ups; k++)
            {
                IntVec3 q = Up(p, k);
                TerrainDef want = terrain(p - bug, k + 1) ?? ABDefOf.AB_OpenAir;
                if (m.terrainGrid.TerrainAt(q) != want) m.terrainGrid.SetTerrain(q, want);
                m.terrainGrid.SetTerrainColor(q, null);
                m.fogGrid.Unfog(q);
            }
    }

    /// <summary>A standing lamp with its own charged battery.</summary>
    Thing Lamp(IntVec3 p)
    {
        Thing bat = Spawn(m, "Battery", p + new IntVec3(-3, 0, 0));
        bat?.TryGetComp<CompPowerBattery>()?.SetStoredEnergyPct(1f);
        Spawn(m, "PowerConduit", p + new IntVec3(-2, 0, 0)); Spawn(m, "PowerConduit", p + new IntVec3(-1, 0, 0));
        return Spawn(m, "StandingLamp", p);
    }

    // light: each floor is lit by its own lighting only.
    //   floors   A lamp, a campfire and a dark corner on floor t, seen directly and through the openings of
    //            every floor above, at 12 h and 23 h: mean RGB per region against the direct view.
    //   wall     A wall on a wall top against the same wall on the same floor's ground.
    //   over     A tree canopy and a soft soil edge over an opening, against the same floor's solid part,
    //            with the floors below hidden (night/noon ratio) and in the normal picture.
    //   lamps    A lamp only below and a lamp only above, each on and off.
    void AddLight()
    {
        IntVec3 g = Up(bug, -1);
        const int rad = 9;
        string parts = c.Parameter("light", "floors,wall,over,lamps,cov");
        RectInt Reg(int x0, int z0, int x1, int z1, int v) => StackedPixels.Cells(CellRect.FromLimits(g.x + x0, g.z + z0, g.x + x1, g.z + z1).MovedBy(step.ToIntVec2 * v), 0.15f);
        bool Near(double[] a, double[] d) => MaxDiff(a, d) <= 3 + 0.04 * Math.Max(d[0], Math.Max(d[1], d[2]));

        if (parts.Contains("floors"))
            for (int t = 0; t < ups; t++)
                foreach (int hour in new[] { 12, 23 })
                {
                    int tt = t, h = hour;
                    var direct = new Dictionary<string, double[]>();
                    for (int v = t; v <= ups; v++)
                    {
                        int vv = v;
                        bool first = vv == tt && h == 12;
                        Add(new StackedStep
                        {
                            name = "light-floor" + tt + "-h" + h + "-v" + vv, band = s0 + vv, centre = Up(g, vv), size = 11f, settle = first ? 300 : 40,
                            pre = () =>
                            {
                                DimOff(true);
                                if (first)
                                {
                                    LayWide(rad, (o, lvl) => lvl <= tt ? TerrainDefOf.Concrete : ABDefOf.AB_OpenAir);
                                    Lamp(Up(g, tt) + new IntVec3(-6, 0, -6));
                                    Spawn(m, "Campfire", Up(g, tt) + new IntVec3(6, 0, -6));
                                    m.mapDrawer.RegenerateEverythingNow();
                                }
                                Hour(h);
                            },
                            check = img =>
                            {
                                var now = new Dictionary<string, double[]>
                                {
                                    { "lamp", Rgb(img, Reg(-7, -4, -5, -3, vv)) },
                                    { "fire", Rgb(img, Reg(5, -4, 7, -3, vv)) },
                                    { "dark", Rgb(img, Reg(-1, 7, 1, 8, vv)) },
                                };
                                if (vv == tt) { foreach (var kv in now) direct[kv.Key] = kv.Value; c.Event("light-floors", new { floor = tt, hour = h, view = vv, now }); return; }
                                c.Event("light-floors", new { floor = tt, hour = h, view = vv, now, direct, diff = now.ToDictionary(x => x.Key, x => Math.Round(MaxDiff(x.Value, direct[x.Key]), 2)) });
                                foreach (var kv in now)
                                    Check("light-floors: floor " + tt + " from +" + vv + " at " + h + " h: " + kv.Key + " area as in the direct view",
                                        direct.ContainsKey(kv.Key) && Near(kv.Value, direct[kv.Key]), new { now = kv.Value, direct = direct[kv.Key] });
                            },
                            post = () => DimOff(false),
                        });
                    }
                }

        if (parts.Contains("wall"))
            foreach (int hour in new[] { 12, 23 })
                for (int v = 1; v <= ups; v++)
                {
                    int vv = v, h = hour;
                    bool first = vv == 1 && h == 12;
                    Add(new StackedStep
                    {
                        name = "light-wall-h" + h + "-v" + vv, band = s0 + vv, centre = Up(g, vv), size = 11f, settle = first ? 300 : 40,
                        pre = () =>
                        {
                            DimOff(true);
                            if (first)
                            {
                                LayWide(rad, (o, lvl) => lvl == 0 || (lvl == 1 && o.x >= 0) ? TerrainDefOf.Concrete : ABDefOf.AB_OpenAir);
                                for (int dz = -1; dz <= 1; dz++) Spawn(m, "Wall", g + new IntVec3(-4, 0, dz), ThingDefOf.Steel);
                                Lamp(g + new IntVec3(-4, 0, 4));
                                var tops = Enumerable.Range(-1, 3).Select(dz => m.terrainGrid.TerrainAt(Up(g, 1) + new IntVec3(-4, 0, dz))?.defName).ToArray();
                                for (int dz = -1; dz <= 1; dz++)
                                {
                                    GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.Steel), Up(g, 1) + new IntVec3(-4, 0, dz), m).SetFaction(Faction.OfPlayer);
                                    Spawn(m, "Wall", Up(g, 1) + new IntVec3(4, 0, dz), ThingDefOf.Steel);
                                }
                                c.Event("light-wall-layout", new { tops, after = Enumerable.Range(-1, 3).Select(dz => m.terrainGrid.TerrainAt(Up(g, 1) + new IntVec3(-4, 0, dz))?.defName).ToArray(),
                                    stacked = Enumerable.Range(-1, 3).Select(dz => (Up(g, 1) + new IntVec3(-4, 0, dz)).GetEdifice(m)?.def.defName).ToArray() });
                                m.mapDrawer.RegenerateEverythingNow();
                            }
                            Hour(h);
                        },
                        check = img =>
                        {
                            // Views above +1 see the +1 walls through their own open air, one floor further up the screen.
                            RectInt W(int x) => StackedPixels.Cells(CellRect.FromLimits(g.x + x, g.z - 1, g.x + x, g.z + 1).MovedBy(step.ToIntVec2 * vv), 0.3f);
                            double[] stacked = Rgb(img, W(-4)), ground = Rgb(img, W(4)), lampFloor = Rgb(img, Reg(-6, 3, -5, 3, vv));
                            c.Event("light-wall", new { hour = h, view = vv, stacked, ground, lampFloor, diff = Math.Round(MaxDiff(stacked, ground), 2) });
                            Check("light-wall: from +" + vv + " at " + h + " h the wall on the wall top is lit as the wall on the ground", Near(stacked, ground), new { stacked, ground });
                        },
                        post = () => DimOff(false),
                    });
                }

        if (parts.Contains("over"))
        {
            var seen = new Dictionary<string, double[]>();
            foreach (int hour in new[] { 12, 23 })
                    foreach (int v in new[] { 1, 2 })
                    {
                        int vv = v, h = hour;
                        if (vv > ups) continue;
                        bool first = vv == 1 && h == 12;
                        Add(new StackedStep
                        {
                            name = "light-over-h" + h + "-v" + vv, band = s0 + vv, centre = Up(g, vv), size = 11f, settle = first ? 300 : 40,
                            pre = () =>
                            {
                                DimOff(true);
                                if (first)
                                {
                                    LayWide(rad, (o, lvl) => lvl == 0 ? TerrainDefOf.Concrete : lvl == 1 && o.x <= 0 ? TerrainDefOf.Soil : ABDefOf.AB_OpenAir);
                                    if (Spawn(m, "Plant_TreeOak", Up(g, 1)) is Plant pl) pl.Growth = 1f;
                                    m.mapDrawer.RegenerateEverythingNow();
                                }
                                Hour(h);
                            },
                            check = img =>
                            {
                                if (vv != 1) return;
                                RectInt Strip(float x0, float x1, int z0, int z1) => StackedPixels.ScreenRect(g.x + x0, g.z + z0 + b.Slot, g.x + x1, g.z + z1 + 1 + b.Slot);
                                var now = new Dictionary<string, double[]>
                                {
                                    // The oak's sprite stands over its root cell and the cells around it.
                                    { "canopyOver", Rgb(img, Strip(1.05f, 1.6f, 0, 1)) },
                                    { "canopyOwn", Rgb(img, Strip(-0.6f, -0.05f, 0, 1)) },
                                    { "edgeOver", Rgb(img, Strip(1.02f, 1.2f, -7, -4)) },
                                    { "edgeOwn", Rgb(img, Strip(0.5f, 0.9f, -7, -4)) },
                                    { "below", Rgb(img, Strip(3f, 6f, -7, -5)) },
                                };
                                foreach (var kv in now) seen[h + "/" + kv.Key] = kv.Value;
                                c.Event("light-over", new { hour = h, now });
                                if (h != 23) return;
                                // The floor below has no lamp: its own overlay darkens it by the same
                                // ratio, so what shows through the art's soft edges keeps the ratio.
                                foreach (string what in new[] { "canopy", "edge" })
                                {
                                    double over = Luma(seen["23/" + what + "Over"]) / Math.Max(1, Luma(seen["12/" + what + "Over"]));
                                    double own = Luma(seen["23/" + what + "Own"]) / Math.Max(1, Luma(seen["12/" + what + "Own"]));
                                    c.Event("light-over-ratio", new { what, over, own });
                                    Check("light-over: the " + what + " over the opening darkens at night as on its own floor", Math.Abs(over - own) <= 0.08, new { over, own });
                                }
                            },
                            post = () => DimOff(false),
                        });
                    }
        }

        if (parts.Contains("lamps"))
        {
            Thing below = null, above = null;
            var states = new[] { (false, false), (true, false), (false, true), (true, true) };
            var seen = new Dictionary<string, double[]>();
            foreach (var (lo, hi) in states)
                foreach (int v in new[] { 1, 2 })
                {
                    bool on0 = lo, on1 = hi; int vv = v;
                    if (vv > ups) continue;
                    bool first = !on0 && !on1 && vv == 1;
                    Add(new StackedStep
                    {
                        name = "light-lamps-" + (on0 ? "b1" : "b0") + (on1 ? "a1" : "a0") + "-v" + vv, band = s0 + vv, centre = Up(g, vv), size = 11f, settle = first ? 300 : 90,
                        pre = () =>
                        {
                            DimOff(true);
                            if (first)
                            {
                                LayWide(rad, (o, lvl) => lvl == 0 || (lvl == 1 && o.x < 0) ? TerrainDefOf.Concrete : ABDefOf.AB_OpenAir);
                                below = Lamp(g + new IntVec3(5, 0, 0));
                                above = Lamp(Up(g, 1) + new IntVec3(-4, 0, 0));
                                m.mapDrawer.RegenerateEverythingNow();
                            }
                            Hour(23);
                            // The switch, and the power state the net would only set some ticks later.
                            if (below?.TryGetComp<CompFlickable>() is CompFlickable f0) f0.SwitchIsOn = on0;
                            if (above?.TryGetComp<CompFlickable>() is CompFlickable f1) f1.SwitchIsOn = on1;
                            if (below?.TryGetComp<CompPowerTrader>() is CompPowerTrader p0) p0.PowerOn = on0;
                            if (above?.TryGetComp<CompPowerTrader>() is CompPowerTrader p1) p1.PowerOn = on1;
                        },
                        check = img =>
                        {
                            var now = new Dictionary<string, double[]>
                            {
                                { "belowNearItsLamp", Rgb(img, Reg(4, 2, 6, 3, vv)) },
                                { "belowAtEdge", Rgb(img, Reg(0, 2, 1, 3, vv)) },
                                { "aboveNearItsLamp", Rgb(img, Reg(-5, 2, -3, 3, vv)) },
                                { "aboveAtEdge", Rgb(img, Reg(-2, 2, -1, 3, vv)) },
                            };
                            string key = (on0 ? "1" : "0") + (on1 ? "1" : "0") + "/" + vv + "/";
                            foreach (var kv in now) seen[key + kv.Key] = kv.Value;
                            c.Event("light-lamps", new { below = on0, above = on1, view = vv, now });
                            if (!on0 || !on1) return;
                            double L(string st, string r) => Luma(seen[st + "/" + vv + "/" + r]);
                            Check("light-lamps: from +" + vv + " the lamp below lights the floor below", L("10", "belowNearItsLamp") > L("00", "belowNearItsLamp") + 20, new { on = L("10", "belowNearItsLamp"), off = L("00", "belowNearItsLamp") });
                            Check("light-lamps: from +" + vv + " the lamp below leaves the floor above alone", Math.Abs(L("10", "aboveNearItsLamp") - L("00", "aboveNearItsLamp")) <= 3 && Math.Abs(L("10", "aboveAtEdge") - L("00", "aboveAtEdge")) <= 3,
                                new { near = new[] { L("10", "aboveNearItsLamp"), L("00", "aboveNearItsLamp") }, edge = new[] { L("10", "aboveAtEdge"), L("00", "aboveAtEdge") } });
                            Check("light-lamps: from +" + vv + " the lamp above lights the floor above", L("01", "aboveNearItsLamp") > L("00", "aboveNearItsLamp") + 20, new { on = L("01", "aboveNearItsLamp"), off = L("00", "aboveNearItsLamp") });
                            Check("light-lamps: from +" + vv + " the lamp above leaves the floor below alone", Math.Abs(L("01", "belowNearItsLamp") - L("00", "belowNearItsLamp")) <= 3 && Math.Abs(L("01", "belowAtEdge") - L("00", "belowAtEdge")) <= 3,
                                new { near = new[] { L("01", "belowNearItsLamp"), L("00", "belowNearItsLamp") }, edge = new[] { L("01", "belowAtEdge"), L("00", "belowAtEdge") } });
                        },
                        post = () => DimOff(false),
                    });
                }
        }

        if (parts.Contains("cov"))
        {
            Add(new StackedStep { name = "light-cov-build", band = s0, centre = at, size = 13f, settle = 3, shot = false, pre = () => { if (walkers.Count == 0) BuildCourt(); } });
            foreach (int hour in new[] { 12, 23 })
                for (int k = 1; k <= ups; k++)
                {
                    int h = hour, kk = k;
                    Add(new StackedStep { name = "light-cov-h" + h + "-up" + kk, band = s0 + kk, centre = Up(at, kk), size = 13f, settle = 40, pre = () => Hour(h) });
                }
        }
    }

    // ---- media -------------------------------------------------------------------------------------------

    void AddMedia()
    {
        Add(new StackedStep { name = "media-build", band = s0, centre = at, size = 13f, settle = 3, shot = false, pre = () => { if (walkers.Count == 0) BuildCourt(); } });
        foreach (int hour in new[] { 12, 23 })
            for (int k = 1; k <= ups; k++)
                foreach (float size in new[] { 13f, 30f })
                {
                    int h = hour, kk = k;
                    Add(new StackedStep { name = "media-h" + h + "-up" + k + "-s" + (int)size, band = s0 + kk, centre = Up(at, kk), size = size, settle = 40,
                        pre = () => Hour(h), each = Walk });
                }
        for (int i = 0; i < 24; i++)
        {
            int ii = i;
            Add(new StackedStep { name = "media-move-up2-" + i.ToString("00"), band = s0 + 2, centre = Up(at, 2), size = 11f, settle = ii == 0 ? 20 : 4, each = Walk,
                pre = () => { if (ii == 0) Hour(12); } });
        }
    }

    // ---- probe (from review 151) --------------------------------------------------------------------------

    // probe: with items kept, apply a change, take the picture, then take the same state with keeping off.
    // The two pictures must match. Covers invalidations no regenerate signal carries.
    void AddProbe()
    {
        IntVec3 g = Up(bug, -1);
        IntVec3 openCell = g + new IntVec3(2, 0, 0);
        Section Sec(IntVec3 x) => SectionsOf(m)[x.x / Section.Size, x.z / Section.Size];
        List<LayerSubMesh> TerrainSubs() => Sec(openCell).GetLayer(typeof(SectionLayer_Terrain)).subMeshes;
        var saved = new List<(LayerSubMesh s, Material mat, Texture tex, Color col)>();
        string only = c.Parameter("probes", "");
        var probes = new List<(string name, Action apply, Action undo, int settle)>
        {
            ("directregen", () => { m.terrainGrid.topGrid[m.cellIndices.CellToIndex(openCell)] = TerrainDefOf.Concrete; Sec(openCell).GetLayer(typeof(SectionLayer_Terrain)).Regenerate(); }, null, 4),
            ("mattexture", () => { saved.Clear(); foreach (var s in TerrainSubs()) { saved.Add((s, s.material, s.material.mainTexture, s.material.color)); s.material.mainTexture = BaseContent.BadTex; } },
                () => { foreach (var x in saved) x.mat.mainTexture = x.tex; }, 4),
            ("matcolor", () => { saved.Clear(); foreach (var s in TerrainSubs()) { saved.Add((s, s.material, s.material.mainTexture, s.material.color)); s.material.color = Color.red; } },
                () => { foreach (var x in saved) x.mat.color = x.col; }, 4),
            ("subdisabled", () => { foreach (var s in TerrainSubs()) s.disabled = true; }, () => { foreach (var s in TerrainSubs()) s.disabled = false; }, 4),
            ("matswap", () => { saved.Clear(); foreach (var s in TerrainSubs()) { saved.Add((s, s.material, null, Color.white)); s.material = BaseContent.BadMat; } },
                () => { foreach (var x in saved) x.s.material = x.mat; }, 4),
            ("night", () => Hour(23), () => Hour(12), 120),
            ("noterrain", () => DebugViewSettings.drawTerrain = false, () => DebugViewSettings.drawTerrain = true, 4),
            ("nolighting", () => DebugViewSettings.drawLightingOverlay = false, () => DebugViewSettings.drawLightingOverlay = true, 4),
            ("refog", () => m.fogGrid.Refog(CellRect.CenteredOn(openCell, 1)), () => { foreach (IntVec3 q in CellRect.CenteredOn(openCell, 1)) m.fogGrid.Unfog(q); }, 4),
            ("keyword", () => Shader.EnableKeyword("AB_REVIEW_PROBE"), () => Shader.DisableKeyword("AB_REVIEW_PROBE"), 4),
            ("roof", () => m.roofGrid.SetRoof(openCell, RoofDefOf.RoofConstructed), () => m.roofGrid.SetRoof(openCell, null), 4),
        };
        foreach (var pr in probes)
        {
            if (only.Length > 0 && !only.Split(',').Contains(pr.name)) continue;
            foreach (int k in new[] { 2, 3 })
            {
                if (k > ups) continue;
                var p = pr; int kk = k;
                string id = "probe-" + p.name + "-up" + k;
                StackedPixels.Image kept = null;
                int keptBefore = 0, keptAt = 0; string off = "";
                // One cell inside the laid square: plants just outside it sway into its edge cells.
                CellRect area = CellRect.FromLimits(bug.x + 1, bug.z - 3, bug.x + 3, bug.z + 3).MovedBy(step.ToIntVec2 * (kk - 1));
                Add(new StackedStep
                {
                    name = id + "-warm", band = s0 + kk, centre = Up(bug, kk - 1), size = 11f, settle = Math.Max(20, p.settle), shot = false,
                    // The refresh off: these test the checks, not the refresh.
                    pre = () =>
                    {
                        ABStackedWaylith.Keep = true; ABMod.Settings.lowerFloorRefreshSeconds = 0f;
                        Lay((o, lvl) => lvl == 0 ? TerrainDefOf.WoodPlankFloor : lvl == 1 ? (o.x <= 0 ? TerrainDefOf.WoodPlankFloor : ABDefOf.AB_OpenAir) : ABDefOf.AB_OpenAir);
                        // Wild animals would wander through the sampled cells between the two pictures.
                        foreach (Pawn a in m.mapPawns.AllPawnsSpawned.Where(a => a.Faction == null && a.RaceProps.Animal).ToList()) a.Destroy(DestroyMode.Vanish);
                    },
                    post = () => keptBefore = KeptNow(),
                });
                Add(new StackedStep
                {
                    name = id + "-kept", band = s0 + kk, centre = Up(bug, kk - 1), size = 11f, settle = p.settle,
                    pre = () => p.apply(),
                    check = img => { kept = img; keptAt = ABStackedWaylith.KeptUsed > 0 ? ABStackedWaylith.KeptSections : 0; off = ABStackedWaylith.KeepOff; },
                });
                Add(new StackedStep
                {
                    name = id + "-live", band = s0 + kk, centre = Up(bug, kk - 1), size = 11f, settle = p.settle,
                    pre = () => ABStackedWaylith.Keep = false,
                    check = img =>
                    {
                        int stale = StackedPixels.Diff(kept, img, StackedPixels.Cells(area), 2, out int total, out int exact);
                        c.Event("probe", new { id, stale, total, exact, keptBefore, keptAt, off });
                        Check(id + ": the floor below was drawn from kept items", keptBefore > 0 && keptAt > 0, new { keptBefore, keptAt, off });
                        Check(id + ": kept and live pictures match after the change", total > 0 && stale == 0, new { stale, total });
                    },
                    post = () => { ABStackedWaylith.Keep = true; p.undo?.Invoke(); },
                });
            }
        }
        // Keeping turns itself off while the section edges are drawn.
        Add(new StackedStep
        {
            name = "probe-edges", band = s0 + 2, centre = Up(bug, 1), size = 11f, settle = 10, shot = false,
            pre = () => DebugViewSettings.drawSectionEdges = true,
            post = () =>
            {
                Check("probe-edges: section edges turn keeping off", ABStackedWaylith.KeepOff.Length > 0 && ABStackedWaylith.KeptSections == 0,
                    new { ABStackedWaylith.KeepOff, ABStackedWaylith.KeptSections });
                DebugViewSettings.drawSectionEdges = false;
                ABMod.Settings.lowerFloorRefreshSeconds = ABSettings.DefaultRefreshSeconds;
            },
        });
    }

    // ---- stale (review 151) --------------------------------------------------------------------------------

    // stale: a destroyed kept material, replaced materials' probes, removed submeshes, the rotating refresh,
    // and a draw-path patch added while the map is shown.
    void AddStale()
    {
        IntVec3 marker = Up(bug, -1) + new IntVec3(2, 0, 0);
        Type st = AccessTools.Inner(typeof(ABStackedWaylith), "State");
        // Patched before any frame of the set: once compiled, a caller may inline Refresh.
        RefreshLog.Install(st);
        int Probes() => ((System.Collections.IDictionary)AccessTools.Field(st, "probes").GetValue(null)).Count;
        LayerSubMesh top = null;
        Material front = null;
        RectInt Spot() => StackedPixels.Cells(CellRect.SingleCell(Up(marker, 1)));
        LayerSubMesh Plane(Section sec, Color color, float y, int queue)
        {
            var mat = new Material(MaterialPool.MatFrom(BaseContent.WhiteTex, ShaderDatabase.Transparent, color, queue));
            mat.renderQueue = queue;
            LayerSubMesh mesh = sec.GetLayer(typeof(StackedProbeLayer)).GetSubMesh(mat);
            Vector3 centre = marker.ToVector3Shifted();
            foreach (Vector3 o in new[] { new Vector3(-1, 0, -1), new Vector3(-1, 0, 1), new Vector3(1, 0, 1), new Vector3(1, 0, -1) })
                mesh.verts.Add(new Vector3(centre.x + o.x * 0.45f, y, centre.z + o.z * 0.45f));
            mesh.tris.AddRange(new[] { 0, 1, 2, 0, 2, 3 });
            mesh.uvs.AddRange(new[] { new Vector3(0, 0, 0), new Vector3(0, 1, 0), new Vector3(1, 1, 0), new Vector3(1, 0, 0) });
            mesh.FinalizeMesh(MeshParts.All);
            return mesh;
        }
        void Pair(string id, Action change, int settle = 12)
        {
            StackedPixels.Image kept = null, before = null;
            int keptAt = 0;
            Add(new StackedStep { name = "stale-" + id + "-warm", band = s0 + 1, centre = bug, size = 11f, settle = 30, pre = () => ABStackedWaylith.Keep = true, check = img => before = img });
            Add(new StackedStep
            {
                name = "stale-" + id + "-kept", band = s0 + 1, centre = bug, size = 11f, settle = settle,
                pre = change,
                check = img => { kept = img; keptAt = ABStackedWaylith.KeptUsed > 0 ? ABStackedWaylith.KeptSections : 0; },
            });
            Add(new StackedStep
            {
                name = "stale-" + id + "-live", band = s0 + 1, centre = bug, size = 11f, settle = settle,
                pre = () => ABStackedWaylith.Keep = false,
                check = img =>
                {
                    int stale = StackedPixels.Diff(kept, img, Spot(), 2, out int total, out int exact);
                    int visible = StackedPixels.Diff(before, img, Spot(), 2, out _, out _);
                    c.Event("stale", new { id, stale, visible, total, exact, keptAt, report = ABStacked.Report() });
                    Check("stale-" + id + ": the floor below was drawn from kept items", keptAt > 0, new { keptAt });
                    Check("stale-" + id + ": the change shows in the live picture", visible > 0, new { visible, total });
                    Check("stale-" + id + ": the kept picture matches the live one", total > 0 && stale == 0, new { stale, total });
                },
                post = () => ABStackedWaylith.Keep = true,
            });
        }
        Add(new StackedStep
        {
            name = "stale-build", band = s0 + 1, centre = bug, size = 11f, settle = 30, shot = false,
            pre = () =>
            {
                ABStackedWaylith.Keep = true;
                Lay((o, lvl) => lvl == 0 ? TerrainDefOf.WoodPlankFloor : ABDefOf.AB_OpenAir);
                Section sec = SectionsOf(m)[marker.x / Section.Size, marker.z / Section.Size];
                top = Plane(sec, Color.magenta, 6f, 2400);
                front = top.material;
                Plane(sec, Color.green, 5f, 3480);
            },
        });
        Add(new StackedStep
        {
            name = "stale-newmat", band = s0 + 1, centre = bug, size = 11f, settle = 30, shot = false,
            pre = () =>
            {
                // Magenta in green's see-through queue, over it by height, so its loss shows.
                front = new Material(MaterialPool.MatFrom(BaseContent.WhiteTex, ShaderDatabase.Transparent, Color.magenta, 3480));
                front.renderQueue = 3480;
                top.material = front;
            },
        });
        Pair("destroy", () => UnityEngine.Object.DestroyImmediate(front));
        // Replaced materials: their probes leave the table once unused.
        int before = 0, peak = 0;
        Add(new StackedStep
        {
            name = "stale-probes-base", band = s0 + 1, centre = bug, size = 11f, settle = 30, shot = false,
            pre = () =>
            {
                front = new Material(MaterialPool.MatFrom(BaseContent.WhiteTex, ShaderDatabase.Transparent, Color.magenta, 3480));
                top.material = front;
            },
            post = () => before = Probes(),
        });
        for (int i = 0; i < 32; i++)
        {
            Add(new StackedStep
            {
                name = "stale-probes-" + i, band = s0 + 1, centre = bug, size = 11f, settle = 2, shot = false,
                pre = () => top.material = new Material(front),
                post = () => peak = Math.Max(peak, Probes()),
            });
        }
        Add(new StackedStep
        {
            name = "stale-probes-after", band = s0 + 1, centre = bug, size = 11f, settle = 240, shot = false,
            pre = () => top.material = front,
            post = () =>
            {
                int after = Probes();
                c.Event("stale-probes", new { before, peak, after, report = ABStacked.Report() });
                Check("stale-probes: probes of replaced materials leave the table", after <= before + 2, new { before, peak, after });
            },
        });
        // Submeshes removed from a kept layer: the entry's signature must not hold them.
        var removed = new HashSet<LayerSubMesh>();
        Section Sec() => SectionsOf(m)[marker.x / Section.Size, marker.z / Section.Size];
        Add(new StackedStep
        {
            name = "stale-tail-add", band = s0 + 1, centre = bug, size = 11f, settle = 24, shot = false,
            pre = () =>
            {
                SectionLayer layer = Sec().GetLayer(typeof(StackedProbeLayer));
                for (int j = 0; j < 128; j++)
                {
                    var s = new LayerSubMesh(top.mesh, new Material(front)) { finalized = true };
                    layer.subMeshes.Add(s);
                    removed.Add(s);
                }
            },
        });
        Add(new StackedStep
        {
            name = "stale-tail-removed", band = s0 + 1, centre = bug, size = 11f, settle = 30, shot = false,
            pre = () => Sec().GetLayer(typeof(StackedProbeLayer)).subMeshes.RemoveAll(s => removed.Contains(s)),
            post = () =>
            {
                int held = 0, slots = 0, used = 0;
                var arr = (Array)((System.Collections.IDictionary)AccessTools.Field(st, "entries").GetValue(null))[Sec()];
                foreach (object e in arr ?? Array.Empty<object>())
                {
                    if (e == null) continue;
                    var subs = (Array)AccessTools.Field(e.GetType(), "subs").GetValue(e);
                    used = (int)AccessTools.Field(e.GetType(), "subCount").GetValue(e);
                    slots = subs.Length;
                    foreach (object q in subs)
                        if (q != null && removed.Contains((LayerSubMesh)AccessTools.Field(q.GetType(), "sub").GetValue(q))) held++;
                }
                c.Event("stale-tail", new { held, slots, used, removed = removed.Count, probes = Probes() });
                Check("stale-tail: removed submeshes are not held by the section's entry", arr != null && used > 0 && held == 0, new { held, slots, used });
                removed.Clear();
            },
        });
        // The same for a layer drawn live because its last submesh's material has two passes.
        int Held()
        {
            int held = 0;
            var arr = (Array)((System.Collections.IDictionary)AccessTools.Field(st, "entries").GetValue(null))[Sec()];
            foreach (object e in arr ?? Array.Empty<object>())
            {
                if (e == null) continue;
                foreach (object q in (Array)AccessTools.Field(e.GetType(), "subs").GetValue(e))
                    if (q != null && removed.Contains((LayerSubMesh)AccessTools.Field(q.GetType(), "sub").GetValue(q))) held++;
            }
            return held;
        }
        int heldLive = 0;
        Add(new StackedStep
        {
            name = "stale-tail-live-add", band = s0 + 1, centre = bug, size = 11f, settle = 30, shot = false,
            pre = () =>
            {
                SectionLayer layer = Sec().GetLayer(typeof(StackedProbeLayer));
                for (int j = 0; j < 32; j++)
                {
                    var s = new LayerSubMesh(top.mesh, new Material(front)) { finalized = true };
                    layer.subMeshes.Add(s);
                    removed.Add(s);
                }
                var multi = new Material(front);
                var sh = multi.engineMaterial.Shader;
                MethodInfo wrap = typeof(Shader).GetMethods(BindingFlags.Static | BindingFlags.NonPublic).Single(mi => mi.Name == "FromEngineShader" && mi.GetParameters().Length == 3);
                multi.shader = (Shader)wrap.Invoke(null, new object[] { "StackedTwoPassTail", sh, new[] { sh } });
                var last = new LayerSubMesh(top.mesh, multi) { finalized = true };
                layer.subMeshes.Add(last);
                removed.Add(last);
            },
            post = () => heldLive = Held(),
        });
        Add(new StackedStep
        {
            name = "stale-tail-live-removed", band = s0 + 1, centre = bug, size = 11f, settle = 60, shot = false,
            pre = () =>
            {
                ABMod.Settings.lowerFloorRefreshSeconds = 0f;
                Sec().GetLayer(typeof(StackedProbeLayer)).subMeshes.RemoveAll(s => removed.Contains(s));
            },
            post = () =>
            {
                int held = Held();
                c.Event("stale-tail-live", new { heldWhileThere = heldLive, held, removed = removed.Count, sections = ABStackedWaylith.KeptSections });
                Check("stale-tail: submeshes removed from a layer drawn live are not held by the section's entry", held == 0, new { held, heldWhileThere = heldLive });
                removed.Clear();
            },
        });
        // The rotating refresh. Refresh off: the test layer the two-pass submesh made live stays live, and
        // a render queue change no check follows stays in the kept picture (magenta moves from the opaque
        // queue into green's see-through queue, where it sorts over green by height). Refresh on: each is
        // put right within one period of the change, however the view moves and after the period is set
        // again. The picture is taken by that deadline.
        object[] Entries()
        {
            var arr = (Array)((System.Collections.IDictionary)AccessTools.Field(st, "entries").GetValue(null))[Sec()];
            return arr == null ? new object[0] : arr.Cast<object>().Where(x => x != null).ToArray();
        }
        // Whether a kept section draws the test layer live.
        bool LayerLive() => Entries().Any(e =>
        {
            if (!(bool)AccessTools.Field(e.GetType(), "ready").GetValue(e)) return false;
            var names = (string[])AccessTools.Field(e.GetType(), "layerNames").GetValue(e);
            var kept = (bool[])AccessTools.Field(e.GetType(), "kept").GetValue(e);
            int i = Array.IndexOf(names, nameof(StackedProbeLayer));
            return i >= 0 && !kept[i];
        });
        double Now() => Time.realtimeSinceStartupAsDouble;
        // The marker section's entry for the floor drawn last, and the next time after t at which its
        // phase falls (when it comes due on both the old and the new rule).
        object Target() => Entries().OrderByDescending(e => (int)AccessTools.Field(e.GetType(), "lastFrame").GetValue(e)).FirstOrDefault();
        int TargetFrame() => Target() is object e ? (int)AccessTools.Field(e.GetType(), "lastFrame").GetValue(e) : -1;
        double NextB(double t)
        {
            object e = Target();
            double ph = e == null ? 0 : (float)AccessTools.Field(e.GetType(), "phase").GetValue(e);
            double P = ABSettings.RefreshSeconds(ABMod.Settings.lowerFloorRefreshSeconds);
            return (Math.Floor(t / P + ph) + 1 - ph) * P;
        }
        Material Fresh()
        {
            var mat = new Material(MaterialPool.MatFrom(BaseContent.WhiteTex, ShaderDatabase.Transparent, Color.magenta, 2400));
            mat.renderQueue = 2400;
            return mat;
        }
        // The same state drawn live, at the marker: the reference for the cases below.
        void Live(string id, Action<StackedPixels.Image> check) => Add(new StackedStep
        {
            name = "stale-refresh-" + id + "-live", band = s0 + 1, centre = bug, size = 11f, settle = 12,
            pre = () => ABStackedWaylith.Keep = false, check = check, post = () => ABStackedWaylith.Keep = true,
        });
        Add(new StackedStep
        {
            name = "stale-refresh-layer-off", band = s0 + 1, centre = bug, size = 11f, settle = 120, shot = false,
            post = () =>
            {
                bool live = LayerLive();
                c.Event("stale-refresh", new { id = "layer-off", live, kept = KeptNow(), refreshes = ABStackedWaylith.KeptRefreshes });
                Check("refresh: with the refresh off, a layer drawn live for a two-pass material stays live after it is removed", live, null);
            },
        });
        float liveOnAt = 0f, fixedAt = -1f;
        Add(new StackedStep
        {
            name = "stale-refresh-layer-on", band = s0 + 1, centre = bug, size = 11f, settle = 200, shot = false,
            pre = () => { ABMod.Settings.lowerFloorRefreshSeconds = 1f; liveOnAt = Time.realtimeSinceStartup; fixedAt = -1f; },
            each = () => { if (fixedAt < 0f && !LayerLive()) fixedAt = Time.realtimeSinceStartup - liveOnAt; },
            post = () =>
            {
                float elapsed = Time.realtimeSinceStartup - liveOnAt;
                c.Event("stale-refresh", new { id = "layer-on", fixedAt, elapsed, kept = KeptNow(), refreshes = ABStackedWaylith.KeptRefreshes });
                Check("refresh: with a 1 s refresh, the layer is kept again within about 1 s",
                    fixedAt >= 0f && fixedAt <= 1.1f && !LayerLive() && KeptNow() > 0, new { fixedAt, elapsed });
            },
        });
        void Refreshed(string id, float seconds)
        {
            StackedPixels.Image kept = null, before = null;
            int keptAt = 0, changedFrame = 0;
            double changedAt = 0, shotAt = 0;
            long refreshes0 = 0, refreshes1 = 0;
            Add(new StackedStep
            {
                name = "stale-refresh-" + id + "-warm", band = s0 + 1, centre = bug, size = 11f, settle = 30,
                pre = () =>
                {
                    ABStackedWaylith.Keep = true;
                    ABMod.Settings.lowerFloorRefreshSeconds = seconds;
                    top.material = front = Fresh();
                },
                check = img => before = img,
            });
            object entryAtChange = null;
            int syncFrom = 0, syncRefreshFrame = -1, keptShotFrame = 0;
            if (seconds > 0f)
            {
                // The change lands two frames after a refresh of the marker's entry (so after the
                // recording that refresh asked for), and a refresh of that entry must come by the
                // deadline one period later: a refresh one period late misses it.
                Add(new StackedStep
                {
                    name = "stale-refresh-" + id + "-sync", band = s0 + 1, centre = bug, size = 11f, settle = 600, shot = false,
                    pre = () => { syncFrom = RefreshLog.Count; syncRefreshFrame = -1; },
                    until = () =>
                    {
                        if (syncRefreshFrame < 0 && Target() is object t && RefreshLog.Find(t, syncFrom, out int f, out _)) syncRefreshFrame = f;
                        return syncRefreshFrame >= 0 && Time.frameCount >= syncRefreshFrame + 2;
                    },
                    post = () => { entryAtChange = Target(); front.renderQueue = 3480; changedAt = Now(); changedFrame = Time.frameCount; },
                });
            }
            Add(new StackedStep
            {
                // With the refresh on, the picture is asked for at the deadline: one period after the change.
                name = "stale-refresh-" + id + "-kept", band = s0 + 1, centre = bug, size = 11f, settle = seconds > 0f ? 600 : 150,
                pre = () =>
                {
                    if (seconds <= 0f) { front.renderQueue = 3480; changedAt = Now(); changedFrame = Time.frameCount; }
                    refreshes0 = ABStackedWaylith.KeptRefreshes;
                },
                until = seconds > 0f ? () => Now() - changedAt >= seconds + 0.02 : (Func<bool>)null,
                check = img => { kept = img; keptAt = KeptNow(); shotAt = shotAskedAt - changedAt; keptShotFrame = shotAskedFrame; refreshes1 = ABStackedWaylith.KeptRefreshes; },
            });
            Live(id, img =>
            {
                int stale = StackedPixels.Diff(kept, img, Spot(), 2, out int total, out int exact);
                int visible = StackedPixels.Diff(before, img, Spot(), 2, out _, out _);
                long refreshed = refreshes1 - refreshes0;
                // The marker entry's refreshes after the change and before the kept picture was asked for.
                var after = seconds > 0f && entryAtChange != null ? RefreshLog.Of(entryAtChange).Where(r => r.frame > changedFrame && r.frame <= keptShotFrame).ToList() : new List<(int frame, double at)>();
                double firstAfter = after.Count > 0 ? after[0].at - changedAt : -1;
                c.Event("stale-refresh", new { id, seconds, stale, visible, total, exact, keptAt, shotAt, shotFrames = keptShotFrame - changedFrame, refreshed,
                    syncRefreshFrame, changedFrame, entryRefreshesAfter = after.Count, firstAfter, refreshes = ABStackedWaylith.KeptRefreshes });
                Check("refresh-" + id + ": the floor below was drawn from kept items", keptAt > 0, new { keptAt });
                Check("refresh-" + id + ": the change shows in the live picture", visible > 0, new { visible, total });
                if (seconds > 0f)
                {
                    Check("refresh-" + id + ": the marker's entry was refreshed after the change and by the deadline",
                        syncRefreshFrame >= 0 && after.Count > 0 && firstAfter <= seconds + 0.02, new { syncRefreshFrame, changedFrame, firstAfter, entryRefreshesAfter = after.Count, shotFrames = keptShotFrame - changedFrame });
                    Check("refresh-" + id + ": one period after the change, the kept picture matches the live one", total > 0 && stale == 0 && shotAt <= seconds + 0.1, new { stale, total, shotAt });
                }
                else
                    // Other recordings (an ordinary regeneration) may also catch the change; the
                    // refresh itself must not have run.
                    Check("refresh-" + id + ": with the refresh off, no refresh runs", refreshed == 0, new { refreshed, stale, total, shotAt });
            });
        }
        Refreshed("off", 0f);
        Refreshed("on", 1f);
        Refreshed("fast", 0.25f);
        // Repeated short returns: at 0.25 s, the queue changes on the surface, then ten 3-frame visits to the
        // floor with 20 frames (more than a period) on the surface between them. Every visit must show it.
        var peeks = new List<StackedPixels.Image>();
        var peekKept = new List<int>();
        Add(new StackedStep
        {
            name = "stale-refresh-returns-warm", band = s0 + 1, centre = bug, size = 11f, settle = 30, shot = false,
            pre = () => { ABMod.Settings.lowerFloorRefreshSeconds = 0.25f; top.material = front = Fresh(); peeks.Clear(); peekKept.Clear(); },
        });
        Add(new StackedStep { name = "stale-refresh-returns-change", band = s0, centre = at, size = 11f, settle = 20, shot = false, pre = () => front.renderQueue = 3480 });
        for (int i = 0; i < 10; i++)
        {
            Add(new StackedStep { name = "stale-refresh-returns-peek-" + i, band = s0 + 1, centre = bug, size = 11f, settle = 3,
                check = img => { peeks.Add(img); peekKept.Add(KeptNow()); } });
            Add(new StackedStep { name = "stale-refresh-returns-away-" + i, band = s0, centre = at, size = 11f, settle = 20, shot = false });
        }
        Live("returns", img =>
        {
            var stale = peeks.Select(x => StackedPixels.Diff(x, img, Spot(), 2, out _, out _)).ToList();
            c.Event("stale-refresh", new { id = "returns", stale, kept = peekKept });
            Check("refresh-returns: every short return to the floor shows the change", stale.Count == 10 && stale.All(x => x == 0), new { stale });
            Check("refresh-returns: the returns were drawn from kept items", peekKept.Count(x => x > 0) >= 5, new { kept = peekKept });
        });
        // Panning in stretches shorter than the period: at 1 s, the view leaves the marker across each of
        // its section's due times and comes back between them (about 0.75 s on, 0.25 s away), three times.
        // Away: 45 cells across on the same floor, so neither the view nor its one-cell margin reaches
        // the marker's section (the sites differ from run to run).
        IntVec3 away = new IntVec3(bug.x < m.Size.x / 2 ? bug.x + 45 : bug.x - 45, 0, bug.z);
        var visits = new List<StackedPixels.Image>();
        var visitAt = new List<double>();
        var awayDrawn = new List<bool>();
        double panStart = 0, nb = 0;
        int awayFrame = 0;
        Add(new StackedStep
        {
            name = "stale-refresh-pan-warm", band = s0 + 1, centre = bug, size = 11f, settle = 30, shot = false,
            pre = () => { ABMod.Settings.lowerFloorRefreshSeconds = 1f; top.material = front = Fresh(); visits.Clear(); visitAt.Clear(); awayDrawn.Clear(); },
        });
        Add(new StackedStep
        {
            name = "stale-refresh-pan-change", band = s0 + 1, centre = bug, size = 11f, settle = 120, shot = false,
            pre = () => { front.renderQueue = 3480; panStart = Now(); nb = NextB(panStart); },
            until = () => Now() >= nb - 0.15,
        });
        for (int i = 0; i < 3; i++)
        {
            Add(new StackedStep
            {
                name = "stale-refresh-pan-away-" + i, band = s0 + 1, centre = away, size = 11f, settle = 120, shot = false,
                pre = () => awayFrame = TargetFrame(),
                until = () => Now() >= nb + 0.1,
                post = () => awayDrawn.Add(TargetFrame() > awayFrame + 2),
            });
            Add(new StackedStep
            {
                name = "stale-refresh-pan-visit-" + i, band = s0 + 1, centre = bug, size = 11f, settle = 120,
                pre = () => nb = NextB(Now()),
                until = () => Now() >= nb - 0.15,
                check = img => { visits.Add(img); visitAt.Add(Now() - panStart); },
            });
        }
        Live("pan", img =>
        {
            var stale = visits.Select(x => StackedPixels.Diff(x, img, Spot(), 2, out _, out _)).ToList();
            c.Event("stale-refresh", new { id = "pan", stale, visitAt, awayDrawn });
            Check("refresh-pan: the marker's section was out of view while away", awayDrawn.Count == 3 && awayDrawn.All(x => !x), new { awayDrawn });
            Check("refresh-pan: each visit after a due time passed away shows the change", stale.Count == 3 && stale.All(x => x == 0), new { stale, visitAt });
        });
        // Never, then 1 s again, just after a due time: the change made while it was never shows within
        // 1 s of setting it back.
        StackedPixels.Image reKept = null;
        double reOn = 0, reShot = 0;
        Add(new StackedStep
        {
            name = "stale-refresh-reenable-warm", band = s0 + 1, centre = bug, size = 11f, settle = 30, shot = false,
            pre = () => { ABMod.Settings.lowerFloorRefreshSeconds = 1f; top.material = front = Fresh(); },
        });
        Add(new StackedStep
        {
            name = "stale-refresh-reenable-wait", band = s0 + 1, centre = bug, size = 11f, settle = 120, shot = false,
            pre = () => nb = NextB(Now()),
            until = () => Now() >= nb + 0.02,
        });
        Add(new StackedStep { name = "stale-refresh-reenable-never", band = s0 + 1, centre = bug, size = 11f, settle = 1, shot = false, pre = () => ABMod.Settings.lowerFloorRefreshSeconds = 0f });
        Add(new StackedStep { name = "stale-refresh-reenable-change", band = s0 + 1, centre = bug, size = 11f, settle = 1, shot = false, pre = () => front.renderQueue = 3480 });
        Add(new StackedStep
        {
            name = "stale-refresh-reenable-on", band = s0 + 1, centre = bug, size = 11f, settle = 600,
            pre = () => { ABMod.Settings.lowerFloorRefreshSeconds = 1f; reOn = Now(); },
            until = () => Now() - reOn >= 1.02,
            check = img => { reKept = img; reShot = shotAskedAt - reOn; },
        });
        Live("reenable", img =>
        {
            int stale = StackedPixels.Diff(reKept, img, Spot(), 2, out int total, out _);
            c.Event("stale-refresh", new { id = "reenable", stale, total, shotAt = reShot });
            Check("refresh-reenable: 1 s after setting never back to 1 s, the kept picture matches the live one", total > 0 && stale == 0, new { stale, total, reShot });
        });
        Add(new StackedStep
        {
            name = "stale-refresh-done", band = s0 + 1, centre = bug, size = 11f, settle = 2, shot = false,
            pre = () =>
            {
                ABMod.Settings.lowerFloorRefreshSeconds = ABSettings.DefaultRefreshSeconds;
                front = new Material(MaterialPool.MatFrom(BaseContent.WhiteTex, ShaderDatabase.Transparent, Color.magenta, 3480));
                top.material = front;
            },
        });
        // A draw-path patch added while the map is shown.
        var h = new Harmony("aasb.stacked-render.foreign");
        MethodInfo drawSection = AccessTools.Method(typeof(Section), nameof(Section.DrawSection));
        MethodInfo sevenArg = AccessTools.Method(typeof(Graphics), nameof(Graphics.DrawMesh),
            new[] { typeof(Mesh), typeof(Matrix4x4), typeof(Material), typeof(int), typeof(Camera), typeof(int), typeof(MaterialPropertyBlock) });
        var count = new HarmonyMethod(AccessTools.Method(typeof(StackedForeign), nameof(StackedForeign.Count)));
        Add(new StackedStep { name = "stale-late-warm", band = s0 + 1, centre = bug, size = 11f, settle = 30, shot = false, pre = () => ABStackedWaylith.Keep = true });
        int offAt = -1, onAt = -1;
        int Warnings(string what) => Log.Messages.Count(x => x.text != null && x.text.Contains("is patched, so lower floors") && x.text.Contains(what));
        Add(new StackedStep
        {
            name = "stale-late-patched", band = s0 + 1, centre = bug, size = 11f, settle = 90, shot = false,
            pre = () => { h.Patch(drawSection, prefix: count); StackedForeign.calls = 0; offAt = -1; },
            each = () =>
            {
                if (offAt < 0 && ABStackedWaylith.KeepOff.StartsWith("patched")) offAt = frame;
                if (frame == 80) StackedForeign.calls = 0;
            },
            post = () =>
            {
                int warnings = Warnings("Section.DrawSection");
                c.Event("stale-late", new { off = ABStackedWaylith.KeepOff, offAt, calls = StackedForeign.calls, kept = ABStackedWaylith.KeptSections, used = ABStackedWaylith.KeptUsed,
                    entries = ABStackedWaylith.KeptEntries, warnings });
                Check("stale-late: a Section.DrawSection patch added while the map is shown turns keeping off, and the patch runs",
                    ABStackedWaylith.KeepOff.StartsWith("patched") && StackedForeign.calls > 0, new { ABStackedWaylith.KeepOff, StackedForeign.calls });
                Check("stale-late: the patch is seen within 61 frames", offAt >= 0 && offAt <= 62, new { offAt });
                Check("stale-late: no section is reported kept while the patch is on",
                    ABStackedWaylith.KeptSections == 0 && ABStackedWaylith.KeptUsed == 0 && ABStackedWaylith.KeptEntries == 0,
                    new { ABStackedWaylith.KeptSections, ABStackedWaylith.KeptUsed, ABStackedWaylith.KeptEntries });
                Check("stale-late: one warning names the patch", warnings == 1, new { warnings });
                h.Unpatch(drawSection, HarmonyPatchType.All, h.Id);
            },
        });
        Add(new StackedStep
        {
            name = "stale-late-removed", band = s0 + 1, centre = bug, size = 11f, settle = 90, shot = false,
            pre = () => onAt = -1,
            each = () => { if (onAt < 0 && ABStackedWaylith.KeepOff.Length == 0 && KeptNow() > 0) onAt = frame; },
            post = () =>
            {
                Check("stale-late: keeping comes back once the patch is removed", ABStackedWaylith.KeepOff.Length == 0 && KeptNow() > 0,
                    new { ABStackedWaylith.KeepOff, ABStackedWaylith.KeptSections, ABStackedWaylith.KeptUsed });
                Check("stale-late: keeping comes back within 61 frames", onAt >= 0 && onAt <= 62, new { onAt });
            },
        });
        Add(new StackedStep
        {
            name = "stale-late-again", band = s0 + 1, centre = bug, size = 11f, settle = 70, shot = false,
            pre = () => h.Patch(drawSection, prefix: count),
            post = () =>
            {
                Check("stale-late: the same patch again logs no second warning", ABStackedWaylith.KeepOff.StartsWith("patched") && Warnings("Section.DrawSection") == 1,
                    new { ABStackedWaylith.KeepOff, warnings = Warnings("Section.DrawSection") });
                h.Unpatch(drawSection, HarmonyPatchType.All, h.Id);
            },
        });
        Add(new StackedStep { name = "stale-late-back", band = s0 + 1, centre = bug, size = 11f, settle = 70, shot = false });
        Add(new StackedStep
        {
            name = "stale-late-overload", band = s0 + 1, centre = bug, size = 11f, settle = 90, shot = false,
            pre = () => h.Patch(sevenArg, prefix: count),
            post = () =>
            {
                Check("stale-late: a patch on the seven-argument Graphics.DrawMesh turns keeping off", ABStackedWaylith.KeepOff.StartsWith("patched"), new { ABStackedWaylith.KeepOff });
                h.Unpatch(sevenArg, HarmonyPatchType.All, h.Id);
            },
        });
    }

    // ---- order (review 151, round 2) -----------------------------------------------------------------------

    // order: changes to a kept see-through draw with no section signal; the kept picture must match the live one.
    void AddOrder()
    {
        IntVec3 marker = Up(bug, -1) + new IntVec3(2, 0, 0);
        Type st = AccessTools.Inner(typeof(ABStackedWaylith), "State");
        System.Collections.IDictionary ProbeTable() => (System.Collections.IDictionary)AccessTools.Field(st, "probes").GetValue(null);
        int Entries() => ((System.Collections.IDictionary)AccessTools.Field(st, "entries").GetValue(null)).Count;
        LayerSubMesh top = null, low = null;
        Material front = null;
        RectInt Spot() => StackedPixels.Cells(CellRect.SingleCell(Up(marker, 1)));
        // A quad over the marker cell at height y.
        void Quad(LayerSubMesh mesh, float y)
        {
            mesh.Clear(MeshParts.All);
            Vector3 centre = marker.ToVector3Shifted();
            foreach (Vector3 o in new[] { new Vector3(-1, 0, -1), new Vector3(-1, 0, 1), new Vector3(1, 0, 1), new Vector3(1, 0, -1) })
                mesh.verts.Add(new Vector3(centre.x + o.x * 0.45f, y, centre.z + o.z * 0.45f));
            mesh.tris.AddRange(new[] { 0, 1, 2, 0, 2, 3 });
            mesh.uvs.AddRange(new[] { new Vector3(0, 0, 0), new Vector3(0, 1, 0), new Vector3(1, 1, 0), new Vector3(1, 0, 0) });
            mesh.FinalizeMesh(MeshParts.All);
        }
        Material Mat(Color color, int queue)
        {
            var mat = new Material(MaterialPool.MatFrom(BaseContent.WhiteTex, ShaderDatabase.Transparent, color, queue));
            mat.renderQueue = queue;
            return mat;
        }
        // Magenta (front) over or under a green see-through quad at height 5, both in a test layer of the
        // marker's section.
        void Setup(int queueTop, float yTop)
        {
            ABStackedWaylith.Keep = true;
            // The refresh off: these test the checks, not the refresh.
            ABMod.Settings.lowerFloorRefreshSeconds = 0f;
            Section sec = SectionsOf(m)[marker.x / Section.Size, marker.z / Section.Size];
            SectionLayer layer = sec.GetLayer(typeof(StackedProbeLayer));
            if (low == null)
            {
                Lay((o, lvl) => lvl == 0 ? TerrainDefOf.WoodPlankFloor : ABDefOf.AB_OpenAir);
                // Without what stale left in the layer.
                layer.subMeshes.Clear();
                top = layer.GetSubMesh(Mat(Color.magenta, queueTop));
                low = layer.GetSubMesh(Mat(Color.green, 3480));
                Quad(low, 5f);
            }
            front = Mat(Color.magenta, queueTop);
            top.material = front;
            Quad(top, yTop);
        }
        void Compare(string id, StackedPixels.Image before, StackedPixels.Image kept, StackedPixels.Image live, int keptAt, int usedAt, object extra)
        {
            int stale = StackedPixels.Diff(kept, live, Spot(), 2, out int total, out int exact);
            int visible = StackedPixels.Diff(before, live, Spot(), 2, out _, out _);
            c.Event("order", new { id, stale, visible, total, exact, keptAt, usedAt, extra, err = ABStackedWaylith.LastError, report = ABStacked.Report() });
            Check("order-" + id + ": the floor below was drawn from kept items", keptAt > 0 && usedAt > 0, new { keptAt, usedAt });
            Check("order-" + id + ": the change shows in the live picture", visible > 0, new { visible, total });
            Check("order-" + id + ": the kept picture matches the live one", total > 0 && stale == 0, new { stale, total });
        }
        void Pair(string id, Action setup, Action change, Action after = null)
        {
            StackedPixels.Image kept = null, before = null;
            int keptAt = 0, usedAt = 0;
            Add(new StackedStep { name = "order-" + id + "-warm", band = s0 + 1, centre = bug, size = 11f, settle = 30, pre = setup, check = img => before = img });
            Add(new StackedStep { name = "order-" + id + "-kept", band = s0 + 1, centre = bug, size = 11f, settle = 12, pre = change,
                check = img => { kept = img; keptAt = ABStackedWaylith.KeptSections; usedAt = ABStackedWaylith.KeptUsed; } });
            Add(new StackedStep { name = "order-" + id + "-live", band = s0 + 1, centre = bug, size = 11f, settle = 12, pre = () => ABStackedWaylith.Keep = false,
                check = img => Compare(id, before, kept, img, keptAt, usedAt, null),
                post = () => { ABStackedWaylith.Keep = true; after?.Invoke(); } });
        }
        // The quad's mesh is rebuilt at another height: new buffers, no section signal.
        Pair("geom", () => Setup(3480, 6f), () => Quad(top, 4f));
        // Away from the floor: the material changes while no lower floor is drawn (190 frames, under the
        // entry's 300), then the floor is seen again.
        void Away(string id, int queue, Action change)
        {
            StackedPixels.Image kept = null, before = null;
            int keptAt = 0, usedAt = 0, entriesAway = 0;
            bool hadProbe = false, hasProbeAway = true;
            Add(new StackedStep { name = "order-" + id + "-warm", band = s0 + 1, centre = bug, size = 11f, settle = 30, pre = () => Setup(queue, 6f), check = img => before = img,
                post = () => hadProbe = ProbeTable().Contains(front.engineMaterial) });
            Add(new StackedStep
            {
                name = "order-" + id + "-away", band = s0, centre = at, size = 11f, settle = 190, shot = false,
                each = () => { if (frame == 150) change(); },
                post = () => { entriesAway = Entries(); hasProbeAway = ProbeTable().Contains(front.engineMaterial); },
            });
            Add(new StackedStep { name = "order-" + id + "-kept", band = s0 + 1, centre = bug, size = 11f, settle = 12,
                check = img => { kept = img; keptAt = ABStackedWaylith.KeptSections; usedAt = ABStackedWaylith.KeptUsed; } });
            Add(new StackedStep
            {
                name = "order-" + id + "-live", band = s0 + 1, centre = bug, size = 11f, settle = 12, pre = () => ABStackedWaylith.Keep = false,
                check = img =>
                {
                    Compare(id, before, kept, img, keptAt, usedAt, new { hadProbe, hasProbeAway, entriesAway });
                    Check("order-" + id + ": the entry was still held while away", entriesAway > 0, new { entriesAway });
                    Check("order-" + id + ": the material's probe left the table while away", hadProbe && !hasProbeAway, new { hadProbe, hasProbeAway });
                },
                post = () => ABStackedWaylith.Keep = true,
            });
        }
        Away("sweep-colour", 3480, () => front.color = Color.cyan);
        // A destroyed mesh (stale destroys a material).
        Pair("meshdestroy", () => Setup(3480, 6f), () => UnityEngine.Object.DestroyImmediate(top.mesh),
            () => { top.mesh = new Mesh(); Quad(top, 6f); });
        Add(new StackedStep { name = "order-done", band = s0 + 1, centre = bug, size = 11f, settle = 2, shot = false,
            pre = () => ABMod.Settings.lowerFloorRefreshSeconds = ABSettings.DefaultRefreshSeconds });
    }

    // ---- cache ---------------------------------------------------------------------------------------------

    // cache: the "Cache lower floors" setting. Off draws the floor below live and keeps nothing, with the same
    // picture as kept; back on keeps again.
    void AddCache()
    {
        RectInt Area() => StackedPixels.Cells(CellRect.CenteredOn(bug, 3));
        StackedPixels.Image on = null;
        int keptOn = 0;
        Add(new StackedStep
        {
            // 70 frames: a set run before this one may have just removed a draw-path patch, which is
            // looked for once a second.
            name = "cache-on", band = s0 + 1, centre = bug, size = 11f, settle = 70,
            pre = () =>
            {
                ABStackedWaylith.Keep = true;
                ABMod.Settings.cacheLowerFloors = true;
                Lay((o, lvl) => lvl == 0 ? TerrainDefOf.WoodPlankFloor : ABDefOf.AB_OpenAir);
                SectionsOf(m)[bug.x / Section.Size, bug.z / Section.Size].GetLayer(typeof(StackedProbeLayer)).subMeshes.Clear();
            },
            check = img => { on = img; keptOn = KeptNow(); },
        });
        Add(new StackedStep
        {
            name = "cache-off", band = s0 + 1, centre = bug, size = 11f, settle = 30,
            pre = () => ABMod.Settings.cacheLowerFloors = false,
            check = img =>
            {
                int diff = StackedPixels.Diff(on, img, Area(), 2, out int total, out _);
                c.Event("cache", new { stage = "off", diff, total, keptOn, off = ABStackedWaylith.KeepOff, entries = ABStackedWaylith.KeptEntries, used = ABStackedWaylith.KeptUsed, sets = ABStackedWaylith.KeptSetsAlive });
                Check("cache: the floor below was kept with the setting on", keptOn > 0, new { keptOn });
                Check("cache: with the setting off nothing is kept", ABStackedWaylith.KeepOff == "off in settings" && ABStackedWaylith.KeptEntries == 0 && KeptNow() == 0,
                    new { ABStackedWaylith.KeepOff, ABStackedWaylith.KeptEntries, ABStackedWaylith.KeptUsed });
                Check("cache: the live picture matches the kept one", total > 0 && diff == 0, new { diff, total });
            },
        });
        Add(new StackedStep
        {
            name = "cache-back", band = s0 + 1, centre = bug, size = 11f, settle = 30,
            pre = () => ABMod.Settings.cacheLowerFloors = true,
            check = img =>
            {
                int diff = StackedPixels.Diff(on, img, Area(), 2, out int total, out _);
                c.Event("cache", new { stage = "back", diff, total, kept = KeptNow(), off = ABStackedWaylith.KeepOff });
                Check("cache: turned back on, the floor below is kept again", ABStackedWaylith.KeepOff.Length == 0 && KeptNow() > 0, new { ABStackedWaylith.KeepOff, kept = KeptNow() });
                Check("cache: turned back on, the picture is the same", total > 0 && diff == 0, new { diff, total });
            },
        });
        // Turned off while no lower floor is drawn (the surface view): everything is let go at once.
        Type st = AccessTools.Inner(typeof(ABStackedWaylith), "State");
        int Probes() => ((System.Collections.IDictionary)AccessTools.Field(st, "probes").GetValue(null)).Count;
        int entriesBefore = 0;
        Add(new StackedStep { name = "cache-away-warm", band = s0 + 1, centre = bug, size = 11f, settle = 30, shot = false,
            post = () => entriesBefore = ABStackedWaylith.KeptEntries });
        Add(new StackedStep { name = "cache-away-surface", band = s0, centre = at, size = 11f, settle = 10, shot = false });
        Add(new StackedStep
        {
            name = "cache-away-off", band = s0, centre = at, size = 11f, settle = 30, shot = false,
            pre = () => ABMod.Settings.cacheLowerFloors = false,
            post = () =>
            {
                int sets = System.Threading.Volatile.Read(ref ABStackedWaylith.KeptSetsAlive), probes = Probes();
                c.Event("cache", new { stage = "off-away", entriesBefore, entries = ABStackedWaylith.KeptEntries, sets, probes, items = ABStackedWaylith.KeptItems });
                Check("cache: turned off with no lower floor in view, entries, item sets and probes are let go",
                    entriesBefore > 0 && ABStackedWaylith.KeptEntries == 0 && sets == 0 && probes == 0 && ABStackedWaylith.KeptItems == 0,
                    new { entriesBefore, ABStackedWaylith.KeptEntries, sets, probes });
                ABMod.Settings.cacheLowerFloors = true;
            },
        });
        // The settings for review: the Visuals tab with the cache settings.
        Dialog_ModSettings dialog = null;
        Add(new StackedStep
        {
            name = "cache-dialog", band = s0 + 1, centre = bug, size = 11f, settle = 10, ui = true,
            pre = () =>
            {
                FieldInfo tab = AccessTools.Field(typeof(ABSettings), "tab");
                tab.SetValue(ABMod.Settings, Enum.Parse(tab.FieldType, "Visuals"));
                dialog = new Dialog_ModSettings(LoadedModManager.GetMod<ABMod>());
                Find.WindowStack.Add(dialog);
            },
            post = () => dialog?.Close(false),
        });
    }

    // ---- away (review 151) ---------------------------------------------------------------------------------

    // away: nothing is kept once no lower floor has been drawn for a while (surface view, planet view), and
    // nothing of a map is held once another map is current or a game starts.
    void AddAway()
    {
        Type st = AccessTools.Inner(typeof(ABStackedWaylith), "State");
        int Entries() => ((System.Collections.IDictionary)AccessTools.Field(st, "entries").GetValue(null)).Count;
        int Probes() => ((System.Collections.IDictionary)AccessTools.Field(st, "probes").GetValue(null)).Count;
        Map KeepMap() => (Map)AccessTools.Field(st, "keepMap").GetValue(null);
        bool MarksHoldEntries()
        {
            var lists = (Array)AccessTools.Field(st, "marks").GetValue(null);
            foreach (object l in lists)
                if (l is System.Collections.IList list)
                    foreach (object mk in list)
                        if (AccessTools.Field(mk.GetType(), "entry").GetValue(mk) != null) return true;
            return false;
        }
        int frames = int.Parse(c.Parameter("awayFrames", "420"));
        int n0 = 0;
        long resetDrops = 0;
        // 90 frames: a patch an earlier set removed is noticed within a second.
        void Open(string name) => Add(new StackedStep
        {
            name = name, band = s0 + 2, centre = Up(at, 2), size = 13f, settle = 90, shot = false,
            post = () => n0 = Entries(),
        });
        void Report(string stage, bool mapGone)
        {
            int n = Entries(), sets = System.Threading.Volatile.Read(ref ABStackedWaylith.KeptSetsAlive);
            bool holdsMap = KeepMap() == m || MarksHoldEntries();
            c.Event("away", new { stage, entriesBefore = n0, entries = n, sets, items = ABStackedWaylith.KeptItems, probes = Probes(), holdsMap, drops = ABStackedWaylith.KeptDrops,
                images = ABStacked.LiveImages, frames, report = ABStacked.Report() });
            Check("away: " + stage + ": nothing is kept after " + frames + " frames", n0 > 0 && n == 0 && sets == 0 && ABStackedWaylith.KeptItems == 0,
                new { entriesBefore = n0, entries = n, sets, ABStackedWaylith.KeptItems });
            if (mapGone) Check("away: " + stage + ": the colony map is no longer referenced", !holdsMap, new { holdsMap });
        }
        Open("away-open1");
        Add(new StackedStep { name = "away-surface", band = s0, centre = at, size = 13f, settle = frames, shot = false, post = () => Report("surface view", false) });
        Open("away-open2");
        Add(new StackedStep { name = "away-planet", band = -1, settle = frames, shot = false, pre = () => CameraJumper.TryShowWorld(), post = () => { Report("planet view", false); CameraJumper.TryHideWorld(); } });
        Open("away-open3");
        Add(new StackedStep
        {
            name = "away-other-map", band = -1, settle = 30, shot = false,
            pre = () => { if (StackedFixture.Other == null) return; c.ReleaseForNativeTransition(); Current.Game.CurrentMap = StackedFixture.Other; },
            post = () =>
            {
                Check("away: another map is current", StackedFixture.Other != null && Find.CurrentMap == StackedFixture.Other, null);
                Report("another map (30 frames)", true);
                object reach = AccessTools.Field(typeof(ABStackedReach), "map").GetValue(null), sun = AccessTools.Field(typeof(Patch_SunShadows_ABStackedRect), "lastMap").GetValue(null);
                c.Event("away", new { stage = "renderer statics", reachIsColony = reach == m, sunIsColony = sun == m });
                Check("away: another map (30 frames): the reach masks and the sun-shadow rect don't hold the colony map", reach != m && sun != m,
                    new { reachIsColony = reach == m, sunIsColony = sun == m });
                Current.Game.CurrentMap = m;
                c.AcquireNativeMap();
                c.ConfigureEnvironment(new EnvironmentPolicy { Weather = "Clear", Storyteller = false, RandomDiseases = false, RandomMentalStates = false, SuppressWildlife = true });
            },
        });
        Open("away-open4");
        Add(new StackedStep
        {
            name = "away-reset", band = s0 + 2, centre = Up(at, 2), size = 13f, settle = 2, shot = false,
            pre = () =>
            {
                resetDrops = ABStackedWaylith.KeptDrops;
                // From another thread, as an asynchronous load's FinalizeInit would.
                var t = new System.Threading.Thread(() => AccessTools.Method(typeof(ABStackedWaylith), "ResetKept")?.Invoke(null, null));
                t.Start();
                t.Join();
            },
            post = () =>
            {
                bool found = AccessTools.Method(typeof(ABStackedWaylith), "ResetKept") != null;
                int main = Environment.CurrentManagedThreadId;
                c.Event("away", new { stage = "game reset", found, drops = ABStackedWaylith.KeptDrops - resetDrops, ask = ResetAsk(), take = ResetTake(), main });
                Check("away: a game start or load drops everything kept", found && ABStackedWaylith.KeptDrops > resetDrops, new { found, drops = ABStackedWaylith.KeptDrops - resetDrops });
                Check("away: a reset asked from another thread is taken on the main thread", ResetAsk() != main && ResetTake() == main,
                    new { ask = ResetAsk(), take = ResetTake(), main });
            },
        });
        Open("away-open5");
        // Views with and without lower floors every few frames, with settings saves and edits mixed in: the
        // idle drops and mark clearing against frames in flight.
        int fails0 = 0, maxSets = 0;
        long drops0 = 0;
        Add(new StackedStep
        {
            name = "away-flip", band = s0 + 2, centre = Up(at, 2), size = 13f, settle = 600, shot = false,
            pre = () => { fails0 = ABStacked.PassFailures; drops0 = ABStackedWaylith.KeptDrops; ABStackedWaylith.LastError = null; },
            each = () =>
            {
                int ph = frame % 7;
                ABBandView.SetBand(m, ph < 3 ? s0 + 2 : ph < 5 ? s0 : s0 + 1, false);
                if (frame % 31 == 5) ABStacked.Invalidate();
                if (frame % 53 == 9) m.mapDrawer.MapMeshDirty(Up(at, 1), MapMeshFlagDefOf.Terrain);
                maxSets = Math.Max(maxSets, System.Threading.Volatile.Read(ref ABStackedWaylith.KeptSetsAlive));
            },
            post = () =>
            {
                c.Event("away-flip", new { passFailures = ABStacked.PassFailures - fails0, drops = ABStackedWaylith.KeptDrops - drops0, maxSets, entries = Entries(),
                    sets = System.Threading.Volatile.Read(ref ABStackedWaylith.KeptSetsAlive), err = ABStackedWaylith.LastError });
                Check("away-flip: no pass failure or error while flipping views", ABStacked.PassFailures == fails0 && ABStackedWaylith.LastError == null, new { ABStackedWaylith.LastError });
            },
        });
        Add(new StackedStep
        {
            name = "away-flip-settle", band = s0 + 2, centre = Up(at, 2), size = 13f, settle = 400, shot = false,
            // A refresh in flight holds a set or two over the entry count for a frame or so: the
            // check waits for a frame without one (a leak never gets there).
            until = () => frame >= 60 && System.Threading.Volatile.Read(ref ABStackedWaylith.KeptSetsAlive) <= ABStackedWaylith.KeptEntries,
            post = () =>
            {
                int sets = System.Threading.Volatile.Read(ref ABStackedWaylith.KeptSetsAlive);
                c.Event("away-flip-settle", new { entries = Entries(), keptEntries = ABStackedWaylith.KeptEntries, sets, items = ABStackedWaylith.KeptItems });
                Check("away-flip: item sets match entries once settled", sets <= ABStackedWaylith.KeptEntries && ABStackedWaylith.KeptEntries > 0, new { sets, ABStackedWaylith.KeptEntries });
            },
        });
        // Cost of the every-frame and once-a-second work (reported).
        Add(new StackedStep
        {
            name = "away-cost-open", band = s0 + 2, centre = Up(at, 2), size = 13f, settle = 60, shot = false,
            post = () =>
            {
                var foreign = AccessTools.MethodDelegate<Func<string>>(AccessTools.Method(st, "ForeignPatches"));
                var sweep = AccessTools.MethodDelegate<Action<int>>(AccessTools.Method(st, "Sweep"));
                foreign();
                long a0 = GC.GetAllocatedBytesForCurrentThread();
                long t0 = Stopwatch.GetTimestamp();
                for (int i = 0; i < 200; i++) foreign();
                long t1 = Stopwatch.GetTimestamp();
                long a1 = GC.GetAllocatedBytesForCurrentThread();
                int f = Time.frameCount;
                for (int i = 0; i < 2000; i++) sweep(f);
                long t2 = Stopwatch.GetTimestamp();
                double us = 1e6 / Stopwatch.Frequency;
                c.Event("away-cost", new { what = "open view", entries = Entries(), probes = Probes(), foreignUs = (t1 - t0) * us / 200, foreignBytes = (a1 - a0) / 200, sweepUs = (t2 - t1) * us / 2000 });
            },
        });
        // For the harness's own save and load at the end of the run (AfterReload).
        reloadAsked = true;
    }

    // ---- perf --------------------------------------------------------------------------------------------

    // Both measurements run alone. Context.Parameter reads RWTF_PARAMETER_* directly.
    // A misspelling or a switch belonging to another experiment must not label a run.
    void Options(params string[] extra)
    {
        const string prefix = "RWTF_PARAMETER_";
        var allowed = new HashSet<string>("set scene screenW screenH seed biome hilliness tile width lower upper".Split(' '));
        allowed.UnionWith(extra);
        foreach (string key in Environment.GetEnvironmentVariables().Keys)
            if (key.StartsWith(prefix, StringComparison.Ordinal) && !allowed.Contains(key.Substring(prefix.Length)))
                throw new ArgumentException("Unused parameter for " + c.Parameter("set") + ": " + key.Substring(prefix.Length));
    }

    int Number(string key, int fallback, int min, int max)
    {
        string value = c.Parameter(key, fallback.ToString());
        if (!int.TryParse(value, out int n) || value != n.ToString() || n < min || n > max)
            throw new ArgumentException("Invalid " + key + "=" + value);
        return n;
    }

    Action verifyAbort;

    // AdvanceNative runs after MapUpdate but before capture. Queue changes for the next
    // target MapUpdate and retain the old owner until its packet has been captured.
    void AddReference()
    {
        string scene = c.Parameter("scene", "busy"), proof = c.Parameter("proof", "0");
        bool diagnostic = proof != "0", dynamicOnly = proof == "dynamic", sealedView = scene == "sealed";
        if (diagnostic) Options("proof");
        else Options("proof", "cycles", "perfFrames", "rotation", "calibrate");
        int cycles = diagnostic ? 0 : Number("cycles", 6, 6, 6);
        int rotation = diagnostic ? 0 : Number("rotation", 0, 0, 2);
        bool calibrate = !diagnostic && Number("calibrate", 0, 0, 1) == 1;
        int take = diagnostic ? 8 : Number("perfFrames", 60, 30, 240);
        int warm = diagnostic ? 10 : 45;
        if (!ABStacked.On || !SW.Keep || !ABMod.Settings.cacheLowerFloors || ups < 3 ||
            !(scene is "busy" or "court" or "sealed") || !(proof is "0" or "1" or "kept" or "dynamic") ||
            ((dynamicOnly || calibrate || proof == "kept") && scene != "busy"))
            throw new ArgumentException("Unsupported reference scene, proof, cycles, bands or cache state");
        if (scene != "court") at = b.RectOfBand(s0).CenterCell;
        int[] floors = diagnostic || sealedView || calibrate ? new[] { 3 } : new[] { 1, 2, 3 };
        Add(new StackedStep { name = "reference-build", band = s0 + floors[0], centre = Up(at, floors[0]), size = 24,
            settle = 150, shot = false, pre = () =>
            {
                if (scene == "court") BuildCourt(); else BuildBusy();
                if (sealedView)
                {
                    int filled = 0;
                    foreach (var p in CellRect.CenteredOn(Up(at, 3), 92, 60))
                        if (ABBands.SeesThrough(p.GetTerrain(m))) { m.terrainGrid.SetTerrain(p, TerrainDefOf.WoodPlankFloor); filled++; }
                    Check("sealed fixture", filled == 196, new { filled });
                }
                Hour(12);
                Reference.Install(this, proof, scene, floors, cycles, warm, take, rotation, calibrate);
            } });
        foreach (int floor in floors)
        {
            int expected = sealedView ? 0 : floor;
            void Step(string name, int frames, Action pre, Action post = null, bool shot = false) =>
                Add(new StackedStep { name = name, band = s0 + floor, centre = Up(at, floor), size = 24,
                    settle = frames - 1, shot = shot, pre = pre, post = post });
            Step("idle-" + floor, 30, () => Reference.Idle(Up(at, floor), s0 + floor),
                () => Check("idle preflight", ABStacked.On && SW.PassCount == 0 && SW.Requests.Count == 0 &&
                    SW.KeptEntries == 0 && SW.KeptSetsAlive == 0 &&
                    (!sealedView || !Find.CameraDriver.CurrentViewRect.Cells.Any(p => ABBands.SeesThrough(p.GetTerrain(m))))));
            int order = 0;
            void Block(string mode, int cycle = 0, string fault = "", bool shot = false, bool hold = false)
            {
                string name = $"up{floor}-{++order}-{mode}" + (fault == "" ? "" : "-" + fault);
                var block = new Reference.Block(name, mode, cycle, warm, take, fault == "positive" ? floor : expected, fault, hold);
                Step(name, warm + take, () => Reference.Next(block), shot: shot);
            }
            if (dynamicOnly)
            {
                foreach (string mode in new[] { "kept", "dynamic", "kept" }) Block(mode, shot: true);
            }
            else if (diagnostic)
            {
                foreach (string mode in new[] { "kept", "view", "live", "kept" })
                {
                    if (mode == "view" && !sealedView) Block("kept", hold: true);
                    Block(mode, shot: true);
                }
                foreach (string fault in sealedView ? new[] { "shift", "positive" } : new[] { "shift", "silent", "camera", "reuse", "stale" })
                    Block(fault == "stale" ? "view" : "kept", fault: fault);
                Block("kept", shot: true);
            }
            else
            {
                // Rotate the labels across launches and reverse the second square.
                string[] modes = calibrate ? new[] { "a", "aa", "dose" } : new[] { "kept", "view", "live" };
                for (int cycle = 0; cycle < cycles; cycle++)
                    for (int i = 0; i < modes.Length; i++)
                        Block(modes[(rotation + cycle + (cycle < 3 ? i : 2 - i)) % 3], cycle + 1);
            }
            Step("drain-" + floor, 20, () => Reference.Next(null), () => Reference.Report(this));
        }
        if (proof is "1" or "kept")
        {
            // Teardown runs with the current map's capture still pending.
            var abort = new Reference.Block("abort", proof == "kept" ? "kept" : "live", 0, warm, take, sealedView ? 0 : 3, "abort", false);
            Add(new StackedStep { name = "abort", band = s0 + 3, centre = Up(at, 3), size = 24, settle = warm + take,
                shot = false, pre = () => Reference.Next(abort), post = () => Check("abort was injected", false) });
        }
        Add(new StackedStep { name = "restored", band = s0 + 3, centre = Up(at, 3), size = 24, settle = 25,
            shot = diagnostic, pre = () =>
            {
                Reference.Stop();
                Check("reference restored", Reference.Clean && SW.Keep && ABStacked.On && ABMod.Settings.cacheLowerFloors);
            },
            post = () =>
            {
                verifyAbort?.Invoke();
                verifyAbort = null;
                Check("unpatched default draws", ABStacked.On && SW.PassCount == (sealedView ? 0 : 3)
                    && (sealedView || KeptNow() > 0), new { SW.PassCount, SW.KeptUsed, SW.KeptSections });
            } });
    }

    static class Reference
    {
        public sealed class Abort : Exception { }
        public sealed record Block(string Name, string Mode, int Cycle, int Warm, int Take, int Expected, string Fault, bool Hold);
        static readonly Harmony h = new Harmony("test.stacked.reference");
        static readonly Type feature = AccessTools.Inner(typeof(SW), "Feature"), view = AccessTools.Inner(typeof(SW), "ViewFeature");
        static readonly Type host = typeof(RimWorldWaylith.Rendering.MapRenderFeature);
        static readonly Type state = AccessTools.Inner(typeof(SW), "State");
        static readonly List<Block> blocks = new();
        static readonly List<Row> rows = new();
        static StackedRender test;
        static Block desired, active;
        static int thread, ordinal, band, tick, abs, width, height, previous = -1, orphan, redirects, composites, recordSkips, idleMaps;
        static bool diagnostic, savedKeep, draining;
        static TimeSpeed savedSpeed;
        static float refresh;
        static IntVec3 center;
        static string fingerprint;
        static Row current;
        static class Clock
        {
            public static long Time => Stopwatch.GetTimestamp();
            public static long Bytes => GC.GetAllocatedBytesForCurrentThread();
        }
        sealed class Row
        {
            public Block b;
            public int mapPacket, gc0, gc1, gc2, nextGc0, nextGc1, nextGc2;
            public long entered, nextEntry, doseTicks;
            public int n, unity, callback, preceding, end, issueAt, cap, lowerId, hostId, viewId, packet, hostPacket, threadId;
            public int maps, issues, frames, lowers, hosts, views, requests, requestAt, compositeAt, passes, floors, failed, skipped, viewSkip, reach, drawn, culled, sections, kept, entries, live;
            public int pawnCount, game, absolute, mapId, bandId;
            public float x, z, size;
            public int snapshots, bypassed;
            public long snapshot, snapshotB;
            public bool snapshotInLower;
            public long map, frame, issue, pass, sect, dyn, lower, mapList, viewed, mapB, frameB, issueB, lowerB, hostB, viewB, records, refreshes;
            public bool same = true, run, lowerPayload, viewPayload, hostPayload, clean, keep, on, camera, marker;
            public string reason;
            public int redirect, composite, recordSkips, recorded, scene, retired, disposed, disposedView, floorDraws, reused;
            public bool overlap, cleared, packetOk;
            public bool Window => n > b.Warm && n <= b.Warm + b.Take;
            public bool Inject(string which) => b.Fault == which && n == b.Warm + 1;
            public void Stamp() => same &= Time.frameCount == unity && Environment.CurrentManagedThreadId == thread;
            public object Data => new {
                mapPacket, entered, nextEntry, gc0, gc1, gc2, nextGc0, nextGc1, nextGc2, doseTicks,
                name = b.Name, mode = b.Mode, cycle = b.Cycle, snapshots, snapshot, snapshotB, snapshotInLower, bypassed, expected = b.Expected, fault = b.Fault, n, Window, unity, callback, preceding, end, issueAt, cap, lowerId, hostId, viewId, packet, hostPacket, threadId,
                maps, issues, frames, lowers, hosts, views, requests, requestAt, compositeAt, passes, floors, failed, skipped, viewSkip, reach, drawn, culled, sections, kept, entries, live,
                pawnCount, game, absolute, mapId, bandId, x, z, size, map, frame, issue, pass, sect, dyn, lower, mapList, viewed, mapB, frameB, issueB, lowerB, hostB, viewB, records, refreshes,
                same, run, lowerPayload, viewPayload, hostPayload, clean, keep, on, camera, marker, reason,
                redirect, composite, recordSkips, recorded, scene, retired, disposed, disposedView, floorDraws, reused, overlap, cleared, packetOk
            };
        }

        static void Hook(Type type, string method, string pre, string post = null, bool proof = false)
        {
            HarmonyMethod M(string s) => s == null ? null : new HarmonyMethod(typeof(Reference), s);
            (proof ? proofHarmony : h).Patch(AccessTools.DeclaredMethod(type, method) ?? throw new MissingMethodException(type.Name, method), M(pre), M(post));
        }
        static string Pawns() => string.Join("|", test.m.mapPawns.AllPawnsSpawned.OrderBy(p => p.thingIDNumber)
            .Select(p => p.thingIDNumber + "@" + p.Position + "/" + p.Rotation.AsInt + "/" + p.CurJobDef?.defName));
        public static void Install(StackedRender t, string proof, string scene, int[] floors, int cycles, int warm, int take, int rotation, bool calibrate)
        {
            test = t;
            diagnostic = proof != "0";
            draining = false;
            fingerprint = null;
            savedSpeed = Find.TickManager.CurTimeSpeed;
            savedKeep = SW.Keep;
            refresh = ABMod.Settings.lowerFloorRefreshSeconds;
            thread = Environment.CurrentManagedThreadId;
            Hook(typeof(TickManager), "TickManagerUpdate", nameof(Pause));
            Hook(typeof(Map), "MapUpdate", nameof(Open), nameof(MapDone));
            Hook(typeof(ABStacked), "IssueFloors", nameof(Gate), nameof(Issued));
            Hook(typeof(W.FrameRenderer), "CaptureFrame", nameof(Begin), nameof(Finish));
            Hook(feature, "CaptureFrame", nameof(Start), nameof(Lower));
            Hook(host, "CaptureFrame", nameof(Start), nameof(Host));
            Hook(view, "CaptureFrame", nameof(Start), nameof(View));
            Hook(typeof(W.MeshDrawSubmission), "CaptureSnapshot", nameof(Start), nameof(Snapshot));
            if (diagnostic) InstallProof(proof == "dynamic");
            int proofHooks = proofHarmony.GetPatchedMethods().Count();
            t.Check("reference hook isolation", h.GetPatchedMethods().Count() == 8 &&
                proofHooks == (diagnostic ? (proof == "dynamic" ? 8 : 7) : 0));
            t.c.Event("reference-install", new {
                proof, proofHooks, scene, floors, cycles, warm, take, thread, rotation, calibrate,
                frequency = Stopwatch.Frequency, refresh, presentation = StackedTiming.PresentMode(), guard = ABStacked.On
            });
        }
        public static bool Clean => test == null && active == null && desired == null && current == null && !h.GetPatchedMethods().Any() && !proofHarmony.GetPatchedMethods().Any();
        public static bool SpeedRestored => Find.TickManager.CurTimeSpeed == savedSpeed;
        public static Action BeforeAbort(StackedRender t)
        {
            var prior = rows[rows.Count - 2];
            var mode = current.b.Mode;
            int Refs(object s) => (int)Get(s, "refs");
            var held = sets.Where(s => Refs(s) > 0).ToArray();
            long drops = SW.KeptDrops;
            t.Check("abort workload", prior.b == current.b && prior.Window && prior.packetOk && prior.passes == current.b.Expected &&
                (mode == "kept" ? SW.Keep && prior.sections > 0 && prior.reused > 0 && held.Length > 0 && SW.KeptEntries > 0 && SW.KeptSetsAlive > 0
                    : !SW.Keep && prior.reused == 0 && held.Length == 0 && SW.KeptEntries == 0 && SW.KeptSetsAlive == 0),
                new { mode, prior.packet, prior.sections, prior.reused, held = held.Length, SW.KeptEntries, SW.KeptSetsAlive });
            // DropKept is deferred. Check these exact sets after normal rendering resumes.
            return () =>
            {
                int remaining = held.Count(s => Refs(s) != 0);
                t.Check("abort retirement", remaining == 0 && (mode != "kept" || SW.KeptDrops > drops) &&
                    SW.Keep && SW.Requests.Count == prior.passes && !SW.OuterCaptureOpen && Reference.Clean,
                    new { remaining, drops = SW.KeptDrops - drops });
            };
        }
        public static void Stop()
        {
            if (test == null) return;
            desired = active = null; current = null; SW.Keep = savedKeep;
            Find.TickManager.CurTimeSpeed = savedSpeed;
            SW.DropKept("reference done");
            try { proofHarmony.UnpatchAll(proofHarmony.Id); }
            finally { h.UnpatchAll(h.Id); }
            test = null;
            rows.Clear(); blocks.Clear(); packets.Clear(); tracked.Clear(); images.Clear(); sets.Clear();
        }
        static void Pause(TickManager __instance) { __instance.CurTimeSpeed = TimeSpeed.Paused; }
        public static void Idle(IntVec3 target, int targetBand)
        {
            center = target;
            band = targetBand;
            previous = latestView = -1;
            orphan = idleMaps = 0;
            blocks.Clear();
            rows.Clear();
            Next(null);
        }
        public static void Next(Block b)
        {
            if (fingerprint != null)
                test.Check("frozen at " + (b?.Name ?? "idle"), fingerprint == Pawns() &&
                    tick == Find.TickManager.TicksGame && abs == Find.TickManager.TicksAbs);
            if (b != null && blocks.Count == 0)
            {
                tick = Find.TickManager.TicksGame; abs = Find.TickManager.TicksAbs; width = Screen.width; height = Screen.height;
                fingerprint ??= Pawns();
                redirects = SW.RedirectedFrames; composites = SW.SlotComposites.Sum(); recordSkips = SW.RecordSkips;
                test.Check("preflight map and gate installed", idleMaps >= 20 && ABStacked.On && SW.PassCount == 0, new { idleMaps, redirects, composites, recordSkips });
                test.c.Event("reference-lock", new { tick, abs, width, height, fingerprint, map = test.m.uniqueID, x = center.x, z = center.z, size = 24, band, pawns = test.m.mapPawns.AllPawnsSpawned.Count });
            }
            if (b != null) blocks.Add(b);
            desired = b; draining = b == null;
            if (draining) SW.DropKept("reference idle");
        }
        public static void Callback()
        {
            if (current == null) return;
            if (current.b.Fault == "abort" && current.n == current.b.Warm + current.b.Take / 2) throw new Abort();
            current.callback = Time.frameCount; current.preceding = previous; current.Stamp();
        }
        static void Open(Map __instance)
        {
            if (__instance != test.m) return;
            long entered = Clock.Time;
            int gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2);
            // Close the last interval even when the next map belongs to the drain.
            if (rows.Count > 0 && rows[rows.Count - 1].nextEntry == 0)
            {
                var last = rows[rows.Count - 1];
                last.nextEntry = entered;
                last.nextGc0 = gc0; last.nextGc1 = gc1; last.nextGc2 = gc2;
            }
            if (current != null) { current.maps++; orphan++; }
            if (active != desired)
            {
                active = desired; ordinal = 0; SW.Keep = active?.Mode != "live";
                SW.DropKept("reference change");
            }
            if (active == null) { if (draining) idleMaps++; return; }
            var cam = Find.Camera;
            var r = current = new Row {
                mapPacket = Waylith.Time.FrameCount, entered = entered, gc0 = gc0, gc1 = gc1, gc2 = gc2,
                b = active, n = ++ordinal, unity = Time.frameCount, maps = 1, threadId = Environment.CurrentManagedThreadId,
                game = Find.TickManager.TicksGame, absolute = Find.TickManager.TicksAbs, pawnCount = __instance.mapPawns.AllPawnsSpawned.Count,
                mapId = __instance.uniqueID, bandId = ABBandView.RenderBand(__instance), x = cam.transform.position.x, z = cam.transform.position.z, size = cam.orthographicSize,
                pass = -ABStacked.TotalPassTicks, sect = -ABStacked.SectionTicks, dyn = -ABStacked.DynamicTicks, failed = -ABStacked.PassFailures,
                skipped = -SW.Skipped, viewSkip = -SW.ViewSkips, reach = -ABStackedReach.Calls, drawn = -ABStackedCull.DrawnThings,
                culled = -ABStackedCull.CulledThings, records = -SW.KeptRecords, refreshes = -SW.KeptRefreshes
            };
            rows.Add(r);
            if (r.b.Fault == "stale" && r.n == r.b.Warm + 2) SW.DropKept("after negative");
            if (r.Inject("reuse")) SW.Keep = false;
            else SW.Keep = active.Mode != "live";
            r.keep = SW.Keep;
            r.camera = Find.CurrentMap == test.m && r.bandId == band && Screen.width == width && Screen.height == height
                && Mathf.Abs(r.x - center.x - 0.5f) < 0.01f && Mathf.Abs(r.z - center.z - 0.5f) < 0.01f && Mathf.Abs(r.size - 24) < 0.01f;
            r.mapB = -Clock.Bytes; r.map = -Clock.Time;
        }
        static void MapDone(Map __instance)
        {
            var r = current;
            if (__instance != test.m || r == null) return;
            r.map += Clock.Time; r.mapB += Clock.Bytes; r.Stamp();
            r.pass += ABStacked.TotalPassTicks; r.sect += ABStacked.SectionTicks; r.dyn += ABStacked.DynamicTicks;
            r.reach += ABStackedReach.Calls; r.drawn += ABStackedCull.DrawnThings; r.culled += ABStackedCull.CulledThings;
            r.requests = SW.Requests.Count; r.floors = ABStacked.LastFloors; r.requestAt = SW.RequestFrame; r.compositeAt = ABStacked.CompositeFrame;
            r.marker = SW.Requests.All(q => q.u1 > q.u0 && q.v1 > q.v0 && q.image.lastUsed == r.unity);
        }
        static bool Gate(Map map)
        {
            var r = current;
            if (r == null || map != test.m) return !draining || map != test.m;
            r.Stamp(); r.issueAt = Time.frameCount; r.issues++;
            r.run = (r.b.Mode != "view" && !r.Inject("silent")) || r.Inject("stale");
            r.issueB = -Clock.Bytes; r.issue = -Clock.Time;
            if (r.b.Mode == "dose")
            {
                long start = Clock.Time, target = Stopwatch.Frequency / 2000;
                while (Clock.Time - start < target) { }
                r.doseTicks = Clock.Time - start;
            }
            return r.run;
        }
        static void Issued()
        {
            var r = current;
            if (r == null) return;
            r.issue += Clock.Time; r.issueB += Clock.Bytes; r.Stamp();
        }
        static void Begin(in W.FrameTiming timing)
        {
            var r = current;
            if (r == null) return;
            r.frames++; r.Stamp(); r.cap = timing.FrameNumber;
            r.frameB = -Clock.Bytes; r.frame = -Clock.Time;
        }
        static void Start(out (long t, long a) __state) => __state = (Clock.Time, Clock.Bytes);
        // The first submission snapshot/sort belongs to the lower feature when present and otherwise
        // to the host. Time it once and retain both inclusive feature spans.
        static void Snapshot((long t, long a) __state)
        {
            var r = current;
            if (r == null) return;
            if (++r.snapshots == 1)
            {
                r.snapshot = Clock.Time - __state.t;
                r.snapshotB = Clock.Bytes - __state.a;
                r.snapshotInLower = r.lowers == 0;
            }
            r.Stamp();
            // One call from the host, plus a call per active stacked feature.
            r.same &= r.frames == 1 && r.views == 0 && r.snapshots == r.hosts + 1 + (r.lowers > 0 && r.requests > 0 ? 1 : 0);
        }
        static void Lower(in W.FrameTiming timing, object __result, (long t, long a) __state)
        {
            var r = current;
            if (r == null) return;
            r.lower = Clock.Time - __state.t; r.lowerB = Clock.Bytes - __state.a; r.lowers++; r.lowerId = timing.FrameNumber; r.Stamp();
            r.lowerPayload = __result != null; r.passes = SW.PassCount; r.kept = SW.KeptUsed; r.sections = SW.KeptSections; r.entries = SW.KeptEntries; r.live = SW.LiveSections;
        }
        static void Host(in W.FrameTiming timing, object __result, (long t, long a) __state)
        {
            var r = current;
            if (r == null) return;
            r.mapList = Clock.Time - __state.t; r.hostB = Clock.Bytes - __state.a; r.hosts++; r.hostId = timing.FrameNumber; r.Stamp();
            r.hostPayload = __result is W.MeshDrawFrame; r.hostPacket = (__result as W.MeshDrawFrame)?.FrameNumber ?? -1;
        }
        static void View(in W.FrameTiming timing, object __result, (long t, long a) __state)
        {
            var r = current;
            if (r == null) return;
            r.viewed = Clock.Time - __state.t; r.viewB = Clock.Bytes - __state.a; r.views++; r.viewId = timing.FrameNumber; r.Stamp();
            r.viewPayload = __result != null;
        }
        static void Finish(W.RenderFrame __result)
        {
            var r = current;
            if (r == null) return;
            r.frame += Clock.Time; r.frameB += Clock.Bytes;
            r.Stamp(); r.end = previous = Time.frameCount; r.packet = __result.Timing.FrameNumber;
            r.failed += ABStacked.PassFailures; r.skipped += SW.Skipped; r.viewSkip += SW.ViewSkips; r.records += SW.KeptRecords; r.refreshes += SW.KeptRefreshes;
            r.clean = SW.Requests.Count == 0 && !ABStacked.InPassNow && !SW.OuterCaptureOpen;
            r.on = ABStacked.On && ABMod.Settings.cacheLowerFloors && ABMod.Settings.lowerFloorRefreshSeconds == refresh;
            if (r.Inject("shift")) r.lowerId--;
            if (diagnostic) Track(__result, r);
            current = null;
        }

        // Separate proof run. Render-thread counters belong to the actual packet, including
        // viewed-only frames with no lower payload. Never poll or synchronize the GPU.
        static readonly System.Collections.Concurrent.ConcurrentDictionary<int, Row> packets = new();
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, Row> tracked = new();
        static readonly HashSet<ABStacked.Image> images = new();
        static readonly HashSet<object> sets = new();
        static volatile int latestView = -1;
        static readonly Harmony proofHarmony = new Harmony("test.stacked.reference.proof");
        static int lowerIndex, hostIndex, viewIndex;
        static object Get(object o, string name) => AccessTools.Field(o.GetType(), name).GetValue(o);
        static System.Collections.IList ListOf(object o, string name) => (System.Collections.IList)Get(o, name);
        static bool Bypass(ref bool __result)
        {
            if (current?.b.Mode != "dynamic") return true;
            current.bypassed++;
            __result = true;
            return false;
        }
        static void InstallProof(bool dynamicOnly)
        {
            var fr = Waylith.EngineApplication.Instance.FrameRenderer;
            int Index(Type type) => Enumerable.Range(0, fr.GetFeatureCount()).Single(i => fr.GetFeatureAt(i).GetType() == type);
            lowerIndex = Index(feature);
            hostIndex = Index(host);
            viewIndex = Index(view);
            if (lowerIndex >= hostIndex || hostIndex >= viewIndex) throw new InvalidOperationException("Unexpected feature order");
            if (dynamicOnly) Hook(typeof(ABStackedCull), "ReachesOpening", nameof(Bypass), proof: true);
            Hook(feature, "Build", nameof(Deny), proof: true);
            Hook(feature, "RecordFloors", null, nameof(Held), proof: true);
            Hook(typeof(W.FrameRenderer), "RecordFrame", nameof(Record), nameof(Recorded), proof: true);
            Hook(AccessTools.Inner(host, "MapMainPass"), "RecordScene", nameof(Scene), proof: true);
            Hook(typeof(W.RenderFrame), "Dispose", nameof(Disposing), nameof(Retired), proof: true);
            Hook(AccessTools.Inner(typeof(SW), "Payload"), "Dispose", null, nameof(Released), proof: true);
            Hook(AccessTools.Inner(typeof(SW), "ViewPayload"), "Dispose", null, nameof(ReleasedView), proof: true);
        }
        static void Deny()
        {
            if (current?.Inject("camera") == true) AccessTools.Field(state, "haveSnapView").SetValue(null, false);
        }
        static void Track(W.RenderFrame f, Row r)
        {
            object lo = f.GetFeaturePayload(lowerIndex), hi = f.GetFeaturePayload(viewIndex);
            r.packetOk = f.GetFeaturePayload(hostIndex) is W.MeshDrawFrame m && m.FrameNumber == r.packet && f.GetFeatureActive(hostIndex)
                && (lo != null) == r.lowerPayload && (hi != null) == r.viewPayload && f.GetFeatureActive(lowerIndex) == (r.passes > 0)
                && f.GetFeatureActive(viewIndex) == r.viewPayload && ListPending() == 0
                && AccessTools.Field(state, "prepared").GetValue(null) == null && AccessTools.Field(state, "mapFrame").GetValue(null) == null;
            if (lo != null)
            {
                tracked.Add(lo, r);
                foreach (ABStacked.Image im in ListOf(lo, "images")) images.Add(im);
                foreach (object set in ListOf(lo, "kept")) sets.Add(set);
                r.reused = ListOf(lo, "kept").Count;
                r.packetOk &= (int)Get(lo, "captureNumber") == r.packet;
            }
            if (hi != null) { tracked.Add(hi, r); r.packetOk &= ReferenceEquals(Get(hi, "lower"), lo); }
            if (!packets.TryAdd(r.packet, r)) orphan++;
            if (r.b.Mode == "view") latestView = r.packet;
        }
        static int ListPending() => ((System.Collections.IList)AccessTools.Field(state, "compositeCmds").GetValue(null)).Count;
        [ThreadStatic] static Row recording;
        static void Record(W.RenderFrame frame)
        {
            if (!packets.TryGetValue(frame.Timing.FrameNumber, out recording)) return;
            var r = recording;
            r.recorded++; r.redirect = -SW.RedirectedFrames; r.composite = -SW.SlotComposites.Sum(); r.recordSkips = -SW.RecordSkips;
        }
        static void Scene() { if (recording != null) recording.scene++; }
        static void Held(object p)
        {
            if (!tracked.TryGetValue(p, out var r)) return;
            r.floorDraws = (int)Get(p, "recorded");
            if (!r.b.Hold || r.n != r.b.Warm + r.b.Take) return;
            r.overlap = System.Threading.SpinWait.SpinUntil(() => latestView > r.packet, 250);
        }
        static void Recorded()
        {
            var r = recording; recording = null;
            if (r == null) return;
            r.redirect += SW.RedirectedFrames; r.composite += SW.SlotComposites.Sum(); r.recordSkips += SW.RecordSkips;
        }
        static void Released(object __instance)
        {
            if (!tracked.TryGetValue(__instance, out var r)) return;
            r.cleared = ListOf(__instance, "images").Count + ListOf(__instance, "floors").Count + ListOf(__instance, "kept").Count == 0;
            r.disposed++;
        }
        static void ReleasedView(object __instance)
        {
            if (tracked.TryGetValue(__instance, out var r)) r.disposedView++;
        }
        static void Disposing(W.RenderFrame __instance, out Row __state) => packets.TryRemove(__instance.Timing.FrameNumber, out __state);
        static void Retired(Row __state) { if (__state != null) System.Threading.Interlocked.Increment(ref __state.retired); }

        static string Reject(Row r, Row prev)
        {
            if (!r.same || r.threadId != thread || r.unity != r.callback || r.unity != r.issueAt || r.unity != r.end ||
                r.mapPacket != r.cap || r.packet != r.cap || r.lowerId != r.cap || r.viewId != r.cap || r.hostId != r.cap || r.hostPacket != r.cap ||
                r.nextEntry <= r.entered || r.nextGc0 < r.gc0 || r.nextGc1 < r.gc1 || r.nextGc2 < r.gc2 ||
                r.maps != 1 || r.issues != 1 || r.frames != 1 || r.lowers != 1 || r.hosts != 1 || r.views != 1 ||
                (prev != null && (prev.unity + 1 != r.unity || prev.packet + 1 != r.packet || r.preceding != prev.end))) return "identity";
            if (!r.on || !r.clean || !r.hostPayload || !r.camera || r.game != tick || r.absolute != abs || r.mapId != test.m.uniqueID ||
                r.pawnCount != test.m.mapPawns.AllPawnsSpawned.Count || r.map <= 0 || r.frame <= 0 || r.issue < 0 || (r.run && r.issue == 0) || r.lower <= 0 ||
                r.mapList <= 0 || r.viewed < 0 || (r.viewPayload && r.viewed == 0) || r.sect + r.dyn > r.pass || r.pass > r.issue || r.issue > r.map ||
                r.lower + r.mapList + r.viewed > r.frame || r.mapB < r.issueB || r.frameB < r.lowerB + r.hostB + r.viewB) return "scope";
            if (r.snapshots != (r.requests > 0 ? 2 : 1) + (r.viewPayload ? 1 : 0) || r.snapshotInLower != (r.requests > 0) ||
                r.snapshot <= 0 || r.snapshot > (r.snapshotInLower ? r.lower : r.mapList) ||
                r.snapshotB < 0 || r.snapshotB > (r.snapshotInLower ? r.lowerB : r.hostB)) return "snapshot";
            if (r.failed != 0 || r.skipped != 0 || r.viewSkip != 0 || r.recordSkips != 0) return "skip";
            bool control = r.b.Mode == "view", positive = !control && r.b.Expected > 0;
            if (control == r.run || r.reach != (control ? 0 : 1)) return "gate";
            if (r.keep != (r.b.Mode != "live")) return "reuse";
            if (positive)
            {
                if (r.floors != r.b.Expected || r.requests != r.floors || r.passes != r.floors || r.requestAt != r.unity ||
                    r.compositeAt != r.unity || !r.marker || !r.lowerPayload || !r.viewPayload || r.pass <= 0 || r.sect <= 0 || r.dyn <= 0) return "missing";
                if (r.keep && r.Window && (r.sections <= 0 || r.kept <= 0 || r.entries <= 0 || diagnostic && r.reused <= 0)) return "reuse";
                if (!r.keep && (r.sections != 0 || r.kept != 0 || r.entries != 0 || r.records != 0 || r.reused != 0)) return "live";
            }
            else if (r.requests != 0 || r.passes != 0 || r.floors != 0 || r.requestAt != -1 || r.compositeAt != -1 || r.lowerPayload || r.viewPayload ||
                r.sections != 0 || r.kept != 0 || r.entries != 0 || r.records != 0 || r.sect != 0 || r.dyn != 0 || r.drawn != 0 || r.culled != 0 ||
                (control && r.pass != 0)) return "residue";
            int wanted = positive ? 1 : 0;
            if (diagnostic && (!r.packetOk || r.recorded != 1 || r.scene != 1 || r.retired != 1 || r.redirect != wanted || r.composite != wanted ||
                r.disposed != wanted || r.disposedView != wanted || r.floorDraws != r.passes || (positive && !r.cleared))) return "packet";
            return "";
        }
        public static void Report(StackedRender t)
        {
            var c = t.c;
            t.Check("frozen and complete", fingerprint == Pawns() && orphan == 0 && current == null && active == null && tick == Find.TickManager.TicksGame &&
                abs == Find.TickManager.TicksAbs && width == Screen.width && height == Screen.height, new { orphan, tick, abs, width, height, total = rows.Count });
            int wanted = rows.Count(r => r.viewPayload);
            t.Check("render totals between idle intervals", SW.RedirectedFrames - redirects == wanted && SW.SlotComposites.Sum() - composites == wanted &&
                SW.RecordSkips == recordSkips && SW.PassCount == 0 && SW.KeptEntries == 0 && SW.Requests.Count == 0 && SW.KeptSetsAlive == 0, new {
                    wanted, redirects = SW.RedirectedFrames - redirects,
                    composites = SW.SlotComposites.Sum() - composites, skips = SW.RecordSkips - recordSkips, SW.KeptSetsAlive
                });
            if (blocks.Any(b => b.Mode == "dynamic"))
            {
                var normal = rows.First(r => r.Window);
                t.Check("isolated dynamic opening predicate", rows.All(r =>
                    r.drawn + r.culled == normal.drawn + normal.culled &&
                    (r.b.Mode == "dynamic" ? r.bypassed > 0 && r.drawn > normal.drawn : r.bypassed == 0 && r.drawn == normal.drawn)),
                    new { original = normal.drawn, trial = rows.Max(r => r.drawn), bypassed = rows.Sum(r => r.bypassed) });
            }
            Row prev = null;
            foreach (var r in rows) { r.reason = Reject(r, prev); prev = r; }
            for (int j = 0; j < rows.Count; j += 24) c.Event("reference-rows", rows.Skip(j).Take(24).Select(r => r.Data).ToArray());
            foreach (var b in blocks)
            {
                var all = rows.Where(r => r.b == b).ToArray();
                var selected = all.Where(r => r.Window).ToArray();
                string expected = b.Fault switch { "shift" => "identity", "silent" or "stale" => "gate", "positive" => "missing", "camera" => "skip", "reuse" => "reuse", _ => "" };
                bool Accept(Row r)
                {
                    // The first frame after forced live must repopulate the cache before reuse.
                    if (b.Fault == "reuse" && r.n == b.Warm + 2)
                        return r.reason == "reuse" && r.keep && r.records > 0 && r.sections == 0 && r.kept > 0;
                    return r.reason == (b.Fault == "positive" || r.n == b.Warm + 1 ? expected : "");
                }
                var bad = all.Where(r => !Accept(r)).ToArray();
                t.Check("reference " + b.Name, selected.Length == b.Take && bad.Length == 0 && (all.Length == b.Warm + b.Take || diagnostic && all.Length > b.Warm + b.Take)
                    && (!b.Hold || all.Any(r => r.overlap)), new {
                        expected, count = all.Length, took = selected.Length, rejected = all.Count(r => r.reason != ""),
                        bad = bad.Length, first = bad.FirstOrDefault()?.Data, overlap = all.Count(r => r.overlap)
                    });
            }
            if (diagnostic)
            {
                int held = sets.Count(s => (int)Get(s, "refs") != 0);
                t.Check("retired packets and released references", packets.IsEmpty && held == 0 && SW.KeptSetsAlive == 0 &&
                    images.All(im => im.refs == 0) && ListPending() == 0 && (blocks[0].Expected == 0 || images.Count > 0 && sets.Count > 0),
                    new { pending = packets.Count, held, images = images.Count, sets = sets.Count, SW.KeptSetsAlive });
            }
        }
    }

    Action restorePerf;
    static void RequireConfig(string cfg)
    {
        if (!(cfg is "kept" or "live" or "off" or "refresh" or "norefresh" or "fast"))
            throw new ArgumentException("Unknown or obsolete perf config '" + cfg + "'");
    }

    void AddPerf()
    {
        Options("busy", "cfgs", "views", "cycles", "perfFrames", "speed", "perfGrabs", "uncap");
        if (!(c.Parameter("scene", "court") is "busy" or "court") || !(c.Parameter("speed", "normal") is "normal" or "ultrafast"))
            throw new ArgumentException("Unsupported perf scene or speed");
        int perfGrabs = Number("perfGrabs", 0, 0, 9);
        Number("busy", 170, 0, 10000);
        bool uncap = Number("uncap", 0, 0, 1) == 1;
        if (c.Parameter("scene", "") == "busy")
        {
            // The busy scene is centred in the surface band (BuildBusy); the views are set up from it.
            CellRect sb = b.RectOfBand(s0);
            at = new IntVec3(sb.CenterCell.x, 0, sb.CenterCell.z);
        }
        int frames = Number("perfFrames", 90, 1, 100000);
        int cycles = Number("cycles", 3, 1, 1000);
        string[] cfgs = c.Parameter("cfgs", "kept,live").Split(',');
        string[] views = c.Parameter("views", "s24-up1,s24-up2,s24-up3,s60-up1,s60-up2,s60-up3").Split(',');
        // speed=ultrafast measures ticks per second under load; normal measures main-thread time.
        TimeSpeed speed = c.Parameter("speed", "normal") == "ultrafast" ? TimeSpeed.Ultrafast : TimeSpeed.Normal;
        var acc = new Dictionary<string, Dictionary<string, List<double>>>();
        long ml = 0, fc = 0, hc = 0, ours = 0, pass = 0, sw = 0, sec = 0, dyn = 0, fl = 0, wk = 0, kc = 0, kl = 0, kv = 0, rec = 0, rfr = 0, rch = 0;
        long lower = 0, view = 0, lowerBytes = 0, viewBytes = 0;
        int ticks0 = 0;
        // #171's culling counters, on builds that have them.
        Type cullType = AccessTools.TypeByName("AsAboveSoBelow.ABStackedCull");
        int CullCount(string name) => cullType != null && AccessTools.Field(cullType, name)?.GetValue(null) is int v ? v : 0;
        int culled0 = 0, shadowOnly0 = 0, drawn0 = 0, thingsCulled0 = 0;
        // Counters a build may not have read as zero.
        long Counter(Type t, string name) => AccessTools.Field(t, name)?.GetValue(null) is long v ? v : 0;
        foreach (string cfg in cfgs) RequireConfig(cfg);
        if (cfgs.Distinct().Count() != cfgs.Length || views.Distinct().Count() != views.Length || !ABStacked.On || ups < 1)
            throw new ArgumentException("Duplicate config/view, no upper floor or disabled renderer");
        foreach (string v in views)
            if (!System.Text.RegularExpressions.Regex.IsMatch(v, @"\As[1-9][0-9]*(?:\.[0-9]+)?-up(?:0|[1-9][0-9]*)(?:-seam)?\z"))
                throw new ArgumentException("Malformed perf view " + v);
        var settings = ABMod.Settings;
        bool savedCache = settings.cacheLowerFloors, savedKeep = SW.Keep;
        float savedRefresh = settings.lowerFloorRefreshSeconds;
        var speedBefore = StackedTiming.speed;
        int frameRate = Application.targetFrameRate;
        var frameOverride = Waylith.EngineWindow.TargetFrameRateOverride;
        var presentation = StackedTiming.PresentMode();
        if (uncap && !(presentation is "FifoKHR" or "MailboxKHR" or "ImmediateKHR"))
            throw new InvalidOperationException("Cannot restore " + presentation);
        restorePerf = () =>
        {
            restorePerf = null;
            settings.cacheLowerFloors = savedCache;
            settings.lowerFloorRefreshSeconds = savedRefresh;
            SW.Keep = savedKeep;
            StackedTiming.speed = speedBefore;
            SW.DropKept("perf complete");
            if (uncap)
            {
                Waylith.EngineWindow.SetVSyncMode(presentation == "FifoKHR" ? Waylith.Graphics.VSyncMode.VSync :
                    presentation == "MailboxKHR" ? Waylith.Graphics.VSyncMode.TripleBuffer : Waylith.Graphics.VSyncMode.Off);
                Application.targetFrameRate = frameRate;
                Waylith.EngineWindow.TargetFrameRateOverride = frameOverride;
            }
            if (perfGrabs > 0) StackedDraws.Stop();
            StackedTiming.Stop();
        };
        void Apply(string cf)
        {
            SW.Keep = cf != "live";
            settings.cacheLowerFloors = cf != "off";
            settings.lowerFloorRefreshSeconds = cf == "fast" ? 0.25f : cf == "norefresh" ? 0f :
                cf == "kept" || cf == "live" ? savedRefresh : 1f;
        }
        Action<string> start = key =>
        {
            ml = StackedTiming.mapUpdate; fc = StackedTiming.frameCapture; hc = StackedTiming.hostCapture;
            lower = StackedTiming.lowerCapture; view = StackedTiming.viewCapture;
            lowerBytes = StackedTiming.lowerBytes; viewBytes = StackedTiming.viewBytes;
            ours = ABStackedWaylith.CaptureTicks; pass = ABStacked.TotalPassTicks; sw = Stopwatch.GetTimestamp();
            ticks0 = Find.TickManager.TicksGame;
            sec = ABStacked.SectionTicks; dyn = ABStacked.DynamicTicks;
            fl = Counter(typeof(ABStackedWaylith), "FloorListTicks"); wk = Counter(typeof(ABStackedWaylith), "WalkTicks");
            rch = ABStackedReach.TotalTicks;
            kc = Counter(typeof(ABStackedWaylith), "KeepCheckTicks"); kl = Counter(typeof(ABStackedWaylith), "KeptLiveLayerTicks");
            kv = Counter(typeof(ABStackedWaylith), "KeepValidateTicks");
            rec = Counter(typeof(ABStackedWaylith), "KeptRecords"); rfr = Counter(typeof(ABStackedWaylith), "KeptRefreshes");
            culled0 = CullCount("CulledSections"); shadowOnly0 = CullCount("ShadowOnlySections");
            drawn0 = CullCount("DrawnThings"); thingsCulled0 = CullCount("CulledThings");
        };
        Action<string> sample = key =>
        {
            double f = 1000.0 / Stopwatch.Frequency;
            long now = Stopwatch.GetTimestamp();
            if (!acc.TryGetValue(key, out var d)) acc[key] = d = new Dictionary<string, List<double>>();
            void Put(string n, double v) { if (!d.TryGetValue(n, out var l)) d[n] = l = new List<double>(); l.Add(v); }
            double mu = (StackedTiming.mapUpdate - ml) * f, fcap = (StackedTiming.frameCapture - fc) * f;
            Put("frame", (now - sw) * f);
            Put("mapUpdate", mu);
            Put("frameCapture", fcap);
            Put("hostList", (StackedTiming.hostCapture - hc) * f);
            Put("ourList", (ABStackedWaylith.CaptureTicks - ours) * f);
            Put("ourPass", (ABStacked.TotalPassTicks - pass) * f);
            Put("ours", (ABStacked.TotalPassTicks - pass + ABStackedWaylith.CaptureTicks - ours) * f);
            double lowerMs = (StackedTiming.lowerCapture - lower) * f, viewMs = (StackedTiming.viewCapture - view) * f;
            Put("lowerCapture", lowerMs);
            Put("viewCapture", viewMs);
            Put("lowerBytes", StackedTiming.lowerBytes - lowerBytes);
            Put("viewBytes", StackedTiming.viewBytes - viewBytes);
            Put("stackTotal", (ABStacked.TotalPassTicks - pass) * f + lowerMs + viewMs);
            Put("floors", ABStacked.LastFloors);
            Put("mainThread", mu + fcap);
            Put("ticks", Find.TickManager.TicksGame - ticks0);
            Put("passSections", (ABStacked.SectionTicks - sec) * f);
            Put("passDynamic", (ABStacked.DynamicTicks - dyn) * f);
            Put("listFloors", (Counter(typeof(ABStackedWaylith), "FloorListTicks") - fl) * f);
            // The reach masks: inside "ours" since #172, outside it before.
            Put("reach", (ABStackedReach.TotalTicks - rch) * f);
            Put("listWalk", (Counter(typeof(ABStackedWaylith), "WalkTicks") - wk) * f);
            Put("keepCheck", (Counter(typeof(ABStackedWaylith), "KeepCheckTicks") - kc) * f);
            Put("keptLiveLayers", (Counter(typeof(ABStackedWaylith), "KeptLiveLayerTicks") - kl) * f);
            Put("keepValidate", (Counter(typeof(ABStackedWaylith), "KeepValidateTicks") - kv) * f);
            Put("records", Counter(typeof(ABStackedWaylith), "KeptRecords") - rec);
            Put("refreshes", Counter(typeof(ABStackedWaylith), "KeptRefreshes") - rfr);
            Put("culledSections", CullCount("CulledSections") - culled0);
            Put("shadowOnlySections", CullCount("ShadowOnlySections") - shadowOnly0);
            Put("drawnThings", CullCount("DrawnThings") - drawn0);
            Put("culledThings", CullCount("CulledThings") - thingsCulled0);
            start(key);
        };
        Add(new StackedStep { name = "perf-build", band = s0, centre = at, size = 13f, settle = 3, shot = false, pre = () =>
        {
            BuildPerfScene();
            StackedTiming.Install(c, uncap);
            if (StackedTiming.notes.Length != 0) throw new InvalidOperationException(StackedTiming.notes);
            // perfGrabs=N: N distinct scene grab effects (Tests/TestDefs) drawn around the camera every frame.
            if (perfGrabs > 0)
            {
                var gm = Enumerable.Range(1, perfGrabs).Select(i => DefDatabase<ShaderDef>.GetNamedSilentFail("StackedGrab" + i)).Where(e => e != null).Select(e => new Material(e.Shader)).ToArray();
                if (gm.Length != perfGrabs) throw new ArgumentException("Missing perfGrabs test shaders");
                StackedDraws.Install();
                StackedDraws.inDynamic = () =>
                {
                    IntVec3 cam = Find.CameraDriver.MapPosition;
                    for (int j = 0; j < gm.Length; j++)
                        Graphics.DrawMesh(MeshPool.plane10, Matrix4x4.TRS((cam + new IntVec3(j * 3 - 8, 0, 2)).ToVector3ShiftedWithAltitude(AltitudeLayer.MoteOverhead), Quaternion.identity, Vector3.one * 2f), gm[j], 0);
                };
                c.Event("perf-grabs", new { asked = perfGrabs, made = gm.Length });
            }
            if (uncap) Application.targetFrameRate = 0;
        } });
        if (c.Parameter("scene", "") == "busy")
            for (int lk = Math.Min(3, ups); lk >= 0; lk--)
            {
                int kk = lk;
                Add(new StackedStep { name = "perf-look-up" + kk, band = s0 + kk, centre = Up(at, kk), size = 24f, settle = 60, each = () => Walk() });
            }
        // Each view starts with an unmeasured step, and the configs take turns going first: the first
        // step after a camera move pays for things coming into view.
        // A view name ending "-seam" centres on the band's top row where it has the most solid cells with an
        // opening a few rows south, so rims along the gutter are on screen.
        IntVec3 Centre(string v, int k)
        {
            if (!v.EndsWith("-seam")) return Up(at, k);
            CellRect band = b.RectOfBand(s0 + k);
            IntVec3 best = Up(at, k); int bestScore = -1;
            for (int x = band.minX + 16; x <= band.maxX - 16; x += 2)
            {
                int solid = 0, open = 0;
                for (int dx = -15; dx <= 15; dx++)
                {
                    if (ABBands.IsSolid(b, m.terrainGrid, new IntVec3(x + dx, 0, band.maxZ))) solid++;
                    for (int dz = 2; dz <= 8; dz++)
                        if (m.terrainGrid.TerrainAt(new IntVec3(x + dx, 0, band.maxZ - dz)) == ABDefOf.AB_OpenAir) open++;
                }
                if (open > 0 && solid > bestScore) { bestScore = solid; best = new IntVec3(x, 0, band.maxZ - 6); }
            }
            if (bestScore < 0) throw new ArgumentException("Unavailable seam view " + v);
            c.Event("perf-seam-view", new { view = v, centre = best.ToString(), solidOnTopRow = bestScore });
            return best;
        }
        for (int cy = 0; cy < cycles; cy++)
            foreach (string v in views)
            {
                string vn = v.EndsWith("-seam") ? v.Substring(0, v.Length - 5) : v;
                float vsize = float.Parse(vn.Substring(1, vn.IndexOf('-') - 1), System.Globalization.CultureInfo.InvariantCulture);
                int vk = int.Parse(vn.Substring(vn.IndexOf("up") + 2));
                if (vk < 0 || vk > ups || vsize < 1 || vsize > 60) throw new ArgumentException("Unavailable perf view " + v);
                IntVec3 vc = Centre(v, vk);
                string first = cfgs[(cy + Array.IndexOf(views, v)) % cfgs.Length];
                Add(new StackedStep
                {
                    name = "perf-" + v + "-warm-" + cy, band = s0 + vk, centre = vc, size = vsize, settle = 60, shot = false,
                    pre = () => { Hour(12); Apply(first); StackedTiming.speed = speed; },
                    each = () => Walk(),
                    post = () => StackedTiming.speed = TimeSpeed.Normal,
                });
                foreach (string cf in (cy + Array.IndexOf(views, v)) % 2 == 0 ? cfgs : Enumerable.Reverse(cfgs).ToArray())
                {
                    float size = vsize;
                    int k = vk;
                    string key = v + "|" + cf, cc = cf;
                    Add(new StackedStep
                    {
                        name = "perf-" + v + "-" + cf + "-" + cy, band = s0 + k, centre = vc, size = size, settle = 30, sample = frames, shot = false,
                        pre = () => { Hour(12); Apply(cc); StackedTiming.speed = speed; },
                        each = () => { if (phase == 1 && frame == 30) start(key); else if (phase == 1 && frame > 30) sample(key); Walk(); },
                        post = () =>
                        {
                            Check("historical perf " + key, ABStacked.On && Find.CurrentMap == m && ABBandView.RenderBand(m) == s0 + k &&
                                Mathf.Abs(Find.Camera.orthographicSize - size) < 0.01f && SW.Keep == (cc != "live") &&
                                settings.cacheLowerFloors == (cc != "off"));
                            StackedTiming.speed = TimeSpeed.Normal;
                        },
                    });
                }
            }
        Add(new StackedStep
        {
            name = "perf-report", band = s0, centre = at, size = 13f, settle = 2, shot = false,
            post = () =>
            {
                double Med(List<double> l) { var s = l.OrderBy(x => x).ToList(); return s.Count == 0 ? 0 : s[s.Count / 2]; }
                double P95(List<double> l) { var s = l.OrderBy(x => x).ToList(); return s.Count == 0 ? 0 : s[Math.Min(s.Count - 1, (int)(s.Count * 0.95))]; }
                double P99(List<double> l) { var s = l.OrderBy(x => x).ToList(); return s.Count == 0 ? 0 : s[Math.Min(s.Count - 1, (int)(s.Count * 0.99))]; }
                Check("historical perf complete", acc.Count == views.Length * cfgs.Length &&
                    acc.Values.All(samples => samples["frame"].Count == cycles * frames));
                foreach (var kv in acc)
                    c.Event("perf", new { scope = "historical moving callback windows", view = kv.Key.Split('|')[0], cfg = kv.Key.Split('|')[1], frames = kv.Value["frame"].Count, speed = speed.ToString(),
                        tps = Math.Round(kv.Value["ticks"].Sum() / (kv.Value["frame"].Sum() / 1000.0), 1),
                        fps = Math.Round(kv.Value["frame"].Count / (kv.Value["frame"].Sum() / 1000.0), 1),
                        median = kv.Value.ToDictionary(x => x.Key, x => Math.Round(Med(x.Value), 3)),
                        mean = kv.Value.ToDictionary(x => x.Key, x => Math.Round(x.Value.Average(), 3)),
                        p95 = kv.Value.ToDictionary(x => x.Key, x => Math.Round(P95(x.Value), 3)),
                        p99 = kv.Value.ToDictionary(x => x.Key, x => Math.Round(P99(x.Value), 3)),
                        max = kv.Value.ToDictionary(x => x.Key, x => Math.Round(x.Value.Max(), 3)),
                        presentMode = StackedTiming.PresentMode(), screen = Screen.width + "x" + Screen.height, pawns = m.mapPawns.AllPawnsSpawned.Count });
                c.Event("perf-memory", Memory());
                c.Event("perf-live-layers", AccessTools.Field(typeof(ABStackedWaylith), "LiveLayerDraws")?.GetValue(null));
                restorePerf();
                Check("historical perf restored", settings.cacheLowerFloors == savedCache && SW.Keep == savedKeep &&
                    settings.lowerFloorRefreshSeconds == savedRefresh && StackedTiming.speed == speedBefore &&
                    Application.targetFrameRate == frameRate && Waylith.EngineWindow.TargetFrameRateOverride == frameOverride);
            },
        });
    }
}

/// <summary>An empty section layer the stale set fills with its own submeshes.</summary>
public sealed class StackedProbeLayer : SectionLayer
{
    public StackedProbeLayer(Section s) : base(s) { }
    public override void Regenerate() { }
}

/// <summary>A foreign patch's body for the stale set: counts calls made inside a lower floor's pass.</summary>
public static class StackedForeign
{
    public static long calls;
    public static void Count() { if (ABStacked.InPassNow) calls++; }
}

/// <summary>uilayers: the UI gates seen around and inside each lower-floor pass.</summary>
public static class StackedUiGates
{
    public static int calls, changed, passes, openInPass, thrown;
    public static bool throwOnce, keepGates;
    static bool installed;
    static object before;
    static readonly FieldInfo selected = AccessTools.Field(typeof(DesignatorManager), "selectedDesignator");
    static readonly FieldInfo powerStamp = AccessTools.Field(typeof(OverlayDrawHandler), "lastPowerGridDrawFrame");
    static readonly FieldInfo zoneStamp = AccessTools.Field(typeof(OverlayDrawHandler), "lastZoneDrawFrame");
    public static void Reset() { calls = changed = passes = openInPass = thrown = 0; throwOnce = false; }
    static string Now() => DebugViewSettings.drawWorldOverlays + "/" + Find.PlaySettings.showZones + "/" + powerStamp.GetValue(null) + "/" + zoneStamp.GetValue(null) + "/" + Id(selected.GetValue(Find.DesignatorManager));
    static string Id(object o) => o == null ? "none" : o.GetType().Name + "#" + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o);
    public static object Report() => new { calls, changed, passes, openInPass, thrown, now = Now() };
    internal const string HarmonyId = "aasb.stacked-render.uigates";
    public static void Uninstall()
    {
        new Harmony(HarmonyId).UnpatchAll(HarmonyId);
        installed = false;
        keepGates = false;
        Reset();
    }
    public static void Install()
    {
        if (installed) return;
        installed = true;
        var h = new Harmony(HarmonyId);
        h.Patch(AccessTools.Method(typeof(ABStacked), "DrawLowerFloors"), prefix: new HarmonyMethod(typeof(StackedUiGates), nameof(Before)), finalizer: new HarmonyMethod(typeof(StackedUiGates), nameof(After)));
        h.Patch(AccessTools.Method(typeof(DynamicDrawManager), nameof(DynamicDrawManager.DrawDynamicThings)), prefix: new HarmonyMethod(typeof(StackedUiGates), nameof(InPass)));
        Type gates = AccessTools.TypeByName("AsAboveSoBelow.ABStackedUiLayers");
        if (gates != null) h.Patch(AccessTools.Method(gates, "Hide"), prefix: new HarmonyMethod(typeof(StackedUiGates), nameof(HidePrefix)));
    }
    static bool HidePrefix() => !keepGates;
    static void Before() => before = Now();
    static void After()
    {
        calls++;
        if (Now() != (string)before) changed++;
    }
    static void InPass()
    {
        if (!ABStacked.InPassNow) return;
        passes++;
        if (keepGates) return;
        if (DebugViewSettings.drawWorldOverlays || Find.PlaySettings.showZones || OverlayDrawHandler.ShouldDrawPowerGrid || OverlayDrawHandler.ShouldDrawZones || Find.DesignatorManager.SelectedDesignator != null) openInPass++;
        if (throwOnce)
        {
            throwOnce = false;
            thrown++;
            // Off first, so the catch in DrawLowerFloors takes the switch down without logging an error.
            AccessTools.Field(typeof(ABGuardSwitch), "on").SetValue(ABGuard.Rendering, false);
            throw new InvalidOperationException("uilayers: a lower pass throws");
        }
    }
}

/// <summary>uilayers: draws each section layer type adds to the lower floors' captures, per frame.</summary>
public static class StackedLayerDraws
{
    static bool installed;
    static int frames, lastFrame;
    static readonly Dictionary<string, int> counts = new Dictionary<string, int>();
    static readonly FieldInfo target = AccessTools.Field(typeof(Waylith.Rendering.MeshDrawSubmission), "captureTarget");
    static readonly Stack<object> open = new Stack<object>();
    public static void Reset() { counts.Clear(); frames = 0; open.Clear(); }
    public static int Frames => frames;
    public static Dictionary<string, double> PerFrame() => counts.ToDictionary(k => k.Key, k => (double)k.Value / Math.Max(1, frames));
    internal const string HarmonyId = "aasb.stacked-render.layerdraws";
    public static void Uninstall()
    {
        new Harmony(HarmonyId).UnpatchAll(HarmonyId);
        installed = false;
        Reset();
    }
    public static void Install()
    {
        if (installed) return;
        installed = true;
        var h = new Harmony(HarmonyId);
        var seen = new HashSet<MethodBase>();
        foreach (Type t in typeof(SectionLayer).AllSubclasses())
        {
            MethodInfo mi = t.GetMethod("DrawLayer", BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
            if (mi != null && !mi.IsAbstract && seen.Add(mi)) h.Patch(mi, new HarmonyMethod(typeof(StackedLayerDraws), nameof(Pre)), new HarmonyMethod(typeof(StackedLayerDraws), nameof(Post)));
        }
        // Layers that keep the base DrawLayer.
        h.Patch(AccessTools.Method(typeof(MapDrawLayer), nameof(MapDrawLayer.DrawLayer)), new HarmonyMethod(typeof(StackedLayerDraws), nameof(Pre)), new HarmonyMethod(typeof(StackedLayerDraws), nameof(Post)));
    }
    static int Count() => target.GetValue(null) is System.Collections.IList l ? l.Count : -1;
    static void Pre(object __instance, out int __state)
    {
        __state = -1;
        if (!ABStacked.InPassNow || (open.Count > 0 && ReferenceEquals(open.Peek(), __instance))) return;
        if (Time.frameCount != lastFrame) { lastFrame = Time.frameCount; frames++; }
        open.Push(__instance);
        __state = Count();
    }
    static void Post(object __instance, int __state)
    {
        if (__state < 0) return;
        open.Pop();
        string k = __instance.GetType().FullName;
        counts.TryGetValue(k, out int n);
        counts[k] = n + Math.Max(0, Count() - __state);
    }
}

// --case aasb.selection-visibility --rendered, in separate profiles with keep=0 and keep=1.
// The click path starts empty. Only an own-floor click seeds the retained selection series.
public sealed class SelectionVisibility : Rwtf.Scenario
{
    public override string Id => "aasb.selection-visibility";
    public override string Intent => "Selection through openings, occlusion and cell edit isolation";
    public override string EvidenceLevel => "direct-api";
    public override string ProgressionMode => "native-frames-v1";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };
    public override string[] RequiredDefs => new[] { "Steel", "Stool" };
    public override FixtureProvider Fixture => new StackedFixture();

    // Keep pawn position, lighting and terrain fixed across asynchronously saved frames.
    sealed class Hold : Window
    {
        public Hold()
        {
            forcePause = true;
            preventCameraMotion = focusWhenOpened = doWindowBackground = drawShadow = false;
            layer = WindowLayer.GameUI;
            closeOnAccept = closeOnCancel = false;
        }
        protected override float Margin => 0;
        protected override void SetInitialSizeAndPosition() => windowRect = new Rect(2, 2, 4, 4);
        public override void DoWindowContents(Rect r) { }
    }

    Context c;
    Map map;
    IntVec3 mid, step;
    Hold hold;
    int tick, level, samples, clicks, edits, comparisons;
    int[] slotStart;
    bool saved, keep, oldKeep, oldZones, oldShot, oldWorld, oldPause;
    string kind, view, identity;
    Zone zone;
    Plan plan;
    Thing thing;
    object Subject => (object)zone ?? (object)plan ?? thing;
    string LoadId => zone?.GetUniqueLoadID() ?? plan?.GetUniqueLoadID() ?? thing?.GetUniqueLoadID();
    CellRect cells;
    IEnumerator<bool> sequence;
    readonly List<(string name, bool pass, object data)> results = new();
    readonly Dictionary<string, RectInt> boxes = new();
    readonly HashSet<string> removed = new();
    static readonly string[] MarkViews = { "own", "open", "half", "solid" };
    static readonly string[] ThingViews = { "own", "open", "exposed", "half", "solid" };

    void Require(bool pass, string message)
    {
        if (!pass) throw new InvalidOperationException($"{kind}/{view} at {Time.frameCount}: {message}");
    }

    void Result(string name, bool pass, object data)
    {
        results.Add((name, pass, data));
        c.Event("selection-result", new { name, pass, data });
    }

    public override void Setup(Context ctx)
    {
        c = ctx;
        map = c.Map;
        var bands = ABBands.CompOf(map);
        step = IntVec3.North * bands.Slot;
        var region = bands.RectOfBand(bands.surfaceBand).ContractedBy(26);
        mid = region.Cells.OrderBy(p => (p - region.CenterCell).LengthHorizontalSquared).First(p =>
            CellRect.CenteredOn(p, 6).Cells.All(q => q.GetEdifice(map) == null && !q.GetTerrain(map).IsWater &&
                !q.Roofed(map) && (q + step).GetTerrain(map) == ABDefOf.AB_OpenAir));
        Require(c.Parameter("keep") is "0" or "1" && ABMod.Settings.cacheLowerFloors, "specify keep=0 or 1 with caching available");
        oldKeep = SW.Keep;
        oldShot = Find.ScreenshotModeHandler.Active;
        oldZones = Find.PlaySettings.showZones;
        oldWorld = DebugViewSettings.drawWorldOverlays;
        oldPause = Prefs.PauseOnLoad;
        saved = true;
        Prefs.PauseOnLoad = false;
        keep = SW.Keep = c.Parameter("keep") == "1";
        slotStart = SW.SlotComposites.ToArray();
        map.weatherManager.curWeather = map.weatherManager.lastWeather = WeatherDefOf.Clear;
        foreach (var q in CellRect.CenteredOn(mid, 6))
        {
            foreach (var p in new[] { q, q + step })
            {
                foreach (var t in p.GetThingList(map).ToArray())
                    if (t is not Pawn && !t.Destroyed && t.def.destroyable) t.Destroy(DestroyMode.Vanish);
                map.roofGrid.SetRoof(p, null);
                map.fogGrid.Unfog(p);
                map.snowGrid.SetDepth(p, 0f);
            }
            map.terrainGrid.SetTerrain(q, TerrainDefOf.Soil);
        }
        Screen.SetResolution(1920, 1200, FullScreenMode.Windowed);
        c.Event("selection-site", new { keep, mid = mid.ToString(), slot = bands.Slot,
            assembly = typeof(ABBandView).Module.ModuleVersionId.ToString() });
        sequence = Exercise().GetEnumerator();
    }

    public override bool AdvanceNative(Context ctx) => !sequence.MoveNext();

    IEnumerable<bool> Exercise()
    {
        Find.Selector.ClearSelection();
        Find.DesignatorManager.Deselect();
        Find.ScreenshotModeHandler.Active = false;
        Find.PlaySettings.showZones = DebugViewSettings.drawWorldOverlays = true;
        Require(ABBandView.SetBand(map, ABBands.CompOf(map).surfaceBand, false), "surface");
        Find.TickManager.gameStartAbsTick = 10 * GenDate.TicksPerDay + 12 * GenDate.TicksPerHour - Find.TickManager.TicksGame;
        tick = c.Tick;
        hold = new Hold();
        Find.WindowStack.Add(hold);
        cells = CellRect.CenteredOn(mid, 2);
        kind = "control";
        // The same lower swap must be visible to the west and masked to the east in a split view.
        foreach (string v in new[] { "open", "half", "solid" })
        {
            foreach (string state in new[] { "concrete", "wood", "restored" })
            {
                var terrain = state == "wood" ? TerrainDefOf.WoodPlankFloor : TerrainDefOf.Concrete;
                Require(terrain.scatterType == null, "scatter in terrain control");
                foreach (var p in cells) map.terrainGrid.SetTerrain(p, terrain);
                foreach (var wait in Capture(v, state, false)) yield return wait;
            }
            CompareTerrain(v);
        }
        foreach (var p in cells) map.terrainGrid.SetTerrain(p, TerrainDefOf.Soil);
        foreach (string v in ThingViews)
            foreach (var wait in Capture(v, "empty", false)) yield return wait;

        foreach (string subject in new[] { "stockpile", "expanded", "growing", "plan", "item", "building", "pawn" })
        {
            kind = subject;
            foreach (var wait in Settle("own", false)) yield return wait;
            PrepareSubject();
            var views = thing == null ? MarkViews : ThingViews;
            foreach (string v in views)
            {
                foreach (var wait in Capture(v, "before", false)) yield return wait;
                if (thing == null) CheckGroupSelection();
                if (v != "own")
                {
                    Click(mid, !Covered(mid));
                    if (thing == null && v == "half")
                    {
                        Find.Selector.ClearSelection();
                        Click(mid + IntVec3.West, true);
                    }
                    Find.Selector.ClearSelection();
                    Verify(false);
                }
            }
            foreach (var wait in Settle("own", false)) yield return wait;
            Click(mid, true);
            foreach (string v in views)
            {
                foreach (var wait in Capture(v, "selected", true)) yield return wait;
                if (thing == null) EditControl();
            }
            foreach (var wait in Capture("open", "reopened", true)) yield return wait;
            foreach (var wait in Settle("own", true)) yield return wait;
            foreach (var wait in Settle("open", true)) yield return wait;
            // Deselect from above. No selection is recreated on the return trip.
            Find.Selector.ClearSelection();
            foreach (string v in views.Skip(1).Append("own"))
            {
                foreach (var wait in Capture(v, "after", false)) yield return wait;
                Compare(v);
            }
            if (subject != "stockpile") Remove();
        }
        Restore();
    }

    void PrepareSubject()
    {
        cells = CellRect.CenteredOn(mid, 2);
        if (kind == "expanded")
        {
            Require(zone is Zone_Stockpile && LoadId == identity, "lost original stockpile");
            Find.Selector.Select(zone, false);
            var add = new Designator_ZoneAddStockpile_Expand();
            var strip = new CellRect(cells.maxX + 1, cells.minZ, 2, cells.Height);
            Require(strip.Cells.All(p => add.CanDesignateCell(p).Accepted), "own-floor expansion refused");
            add.DesignateMultiCell(strip.Cells);
            cells = new CellRect(cells.minX, cells.minZ, cells.Width + 2, cells.Height);
            Verify(true);
            Find.Selector.ClearSelection();
        }
        else
        {
            Require(Subject == null, "stale subject");
            switch (kind)
            {
                case "stockpile": zone = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, map.zoneManager); break;
                case "growing": zone = new Zone_Growing(map.zoneManager); break;
                case "plan": plan = new Plan(Designator_Plan_Add.Colors.First(), map.planManager); break;
                case "item": thing = ThingMaker.MakeThing(ThingDefOf.Steel); break;
                case "building": thing = ThingMaker.MakeThing(c.Def<ThingDef>("Stool"), ThingDefOf.WoodLog); break;
                case "pawn": thing = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist,
                    Faction.OfPlayer, canGeneratePawnRelations: false, forceGenerateNewPawn: true)); break;
            }
            if (thing != null)
            {
                cells = CellRect.SingleCell(mid);
                GenSpawn.Spawn(thing, mid, map);
                if (thing is Building) thing.SetFaction(Faction.OfPlayer);
            }
            else
            {
                if (zone != null) map.zoneManager.RegisterZone(zone);
                foreach (var p in cells)
                    if (zone != null) zone.AddCell(p); else plan.AddCell(p);
            }
            identity = LoadId;
        }
        Verify(false);
        c.Event("selection-subject", new { kind, identity, cells = cells.Area, type = Subject.GetType().Name });
    }

    bool Covered(IntVec3 p) => view == "solid" || (view == "half" && p.x >= mid.x) ||
        (view == "exposed" && p.x >= mid.x + 2);

    void Verify(bool selected)
    {
        Require(Find.CurrentMap == map && ABBandView.CurrentLevel(map) == level, "map or level changed");
        Require(c.Tick == tick && Find.TickManager.ForcePaused, "clock advanced");
        Require(!Find.ScreenshotModeHandler.Active && DebugViewSettings.drawWorldOverlays && Find.PlaySettings.showZones &&
            Find.DesignatorManager.SelectedDesignator == null, "UI changed");
        Require(SW.Keep == keep && ABStacked.On, "renderer or retention changed");
        Require(selected ? Subject != null && Find.Selector.NumSelected == 1 &&
            ReferenceEquals(Find.Selector.SingleSelectedObject, Subject) && Find.Selector.IsSelected(Subject)
            : Find.Selector.NumSelected == 0, "unexpected selector state");
        if (Subject == null) return;
        Require(LoadId == identity, "changed ID");
        if (thing != null)
            Require(thing.Spawned && thing.Map == map && thing.Position == mid && thing.def.selectable &&
                mid.GetThingList(map).Contains(thing), "lost selectable thing");
        else
            Require((zone?.CellCount ?? plan.CellCount) == cells.Area && cells.Cells.All(p =>
                zone != null ? map.zoneManager.ZoneAt(p) == zone : map.planManager.PlanAt(p) == plan), "changed footprint");
    }

    // The 1.7 input shim stores the pointer in a Vector2Control. Restore it before returning to the game.
    void Click(IntVec3 target, bool expect)
    {
        Verify(false);
        Require(!Selector.ShiftIsHeld, "shift held");
        var mouse = UnityEngine.InputSystem.Mouse.current.position;
        var set = AccessTools.Method(mouse.GetType(), "SetValue", new[] { typeof(Vector2) });
        var select = AccessTools.Method(typeof(Selector), "SelectUnderMouse", Type.EmptyTypes);
        Require(set != null && select != null, "click API missing");
        var original = mouse.ReadValue();
        var cell = target + step * level;
        Vector2 screen = Find.Camera.WorldToScreenPoint(cell.ToVector3Shifted());
        try
        {
            set.Invoke(mouse, new object[] { screen });
            var raw = ABMouseDescend.RawMouseMapPosition();
            Require(raw.ToIntVec3() == cell && Find.ColonistBar.ColonistOrCorpseAt(UI.MousePositionOnUIInverted) == null,
                "pointer missed map cell");
            bool through = ABBelowClickThrough.TryTranslate(map, raw, out var translated);
            bool lifted = false;
            if (thing != null)
            {
                lifted = ABBelowOverlays.TryLocalizeToView(map, thing.DrawPos, out var local);
                Require(lifted == (level == 1 && !Covered(mid)) &&
                    (!lifted || Math.Abs(local.z - thing.DrawPos.z - step.z) < .01f), "incorrect bracket projection");
            }
            select.Invoke(Find.Selector, null);
            var picked = Find.Selector.SingleSelectedObject;
            bool hit = ReferenceEquals(picked, Subject) && Find.Selector.NumSelected == 1;
            bool route = level == 0 || (Covered(target) ? !through : through && translated.ToIntVec3() == target);
            Result($"{kind}/{view} click", route && (expect ? hit : Find.Selector.NumSelected == 0),
                new { kind, view, identity, cell = cell.ToString(), through, translated = translated.ToString(),
                    expect, hit, lifted, count = Find.Selector.NumSelected, picked = picked?.GetType().Name });
            clicks++;
            if (kind == "stockpile" && view == "open")
            {
                Find.Selector.ClearSelection();
                var item = GenSpawn.Spawn(ThingDefOf.Steel, mid, map);
                try
                {
                    select.Invoke(Find.Selector, null);
                    bool itemFirst = ReferenceEquals(Find.Selector.SingleSelectedObject, item);
                    select.Invoke(Find.Selector, null);
                    bool zoneNext = ReferenceEquals(Find.Selector.SingleSelectedObject, zone);
                    Result("stockpile/open click cycle", itemFirst && zoneNext, new { itemFirst, zoneNext });
                    clicks += 2;
                }
                finally
                {
                    Find.Selector.ClearSelection();
                    item.Destroy();
                }
            }
        }
        finally
        {
            set.Invoke(mouse, new object[] { original });
            Require(mouse.ReadValue() == original, "pointer restoration");
        }
        if (level == 0) Verify(true);
    }

    // End outside both marks so vanilla's single-click fallback cannot mask a missed drag.
    void CheckGroupSelection()
    {
        Verify(false);
        var west = mid + IntVec3.West * 4;
        Zone secondZone = null;
        Plan secondPlan = null;
        var mouse = UnityEngine.InputSystem.Mouse.current.position;
        var set = AccessTools.Method(mouse.GetType(), "SetValue", new[] { typeof(Vector2) });
        var drag = AccessTools.Method(typeof(Selector), "SelectInsideDragBox");
        var doubleClick = AccessTools.Method(typeof(Selector), "SelectAllMatchingObjectUnderMouseOnScreen");
        var selector = Find.Selector;
        var start = selector.dragBox.start;
        var original = mouse.ReadValue();
        void Point(IntVec3 cell)
        {
            var target = cell + step * level;
            Vector2 screen = Find.Camera.WorldToScreenPoint(target.ToVector3Shifted());
            set.Invoke(mouse, new object[] { screen });
            Require(ABMouseDescend.RawMouseMapPosition().ToIntVec3() == target, "group pointer missed");
        }
        try
        {
            if (plan != null)
            {
                secondPlan = new Plan(Designator_Plan_Add.Colors.First(color => color != plan.Color), map.planManager);
                secondPlan.AddCell(west);
            }
            else
            {
                secondZone = new Zone_Growing(map.zoneManager);
                map.zoneManager.RegisterZone(secondZone);
                secondZone.AddCell(west);
            }
            object second = (object)secondZone ?? secondPlan;
            bool open = view != "solid";
            bool includeFirst = open && zone is not Zone_Stockpile;
            selector.dragBox.start = (west + IntVec3.South + step * level).ToVector3Shifted();
            Point(mid + IntVec3.East * 5 + IntVec3.North);
            var rect = selector.dragBox.ScreenRect;
            Require(selector.dragBox.IsValid && !Selector.ShiftIsHeld, "invalid drag");
            drag.Invoke(selector, null);
            bool Matches() => selector.NumSelected == (includeFirst ? 2 : open ? 1 : 0) &&
                selector.IsSelected(Subject) == includeFirst && selector.IsSelected(second) == open;
            if (plan == null)
                Require(Matches(), "drag selected wrong zones");
            else
            {
                // Vanilla scans multiple plans but SelectInternal retains only the last one.
                var plans = ThingSelectionUtility.MultiSelectablePlansInScreenRectDistinct(rect).ToList();
                Require(plans.Count == (open ? 2 : 0) && plans.Contains(plan) == open &&
                    plans.Contains(secondPlan) == open && selector.NumSelected == (open ? 1 : 0) &&
                    ReferenceEquals(selector.SingleSelectedObject, plans.LastOrDefault()), "plan drag mismatch");
                var matches = ThingSelectionUtility.MultiSelectablePlansInScreenRectDistinct(rect, plan.Color).ToList();
                Require(matches.Count == (open ? 1 : 0) && matches.Contains(plan) == open, "plan color filter");
                if (view == "half")
                {
                    // The last row of the drag reaches this upper plan after both lower plans.
                    var upper = new Plan(plan.Color, map.planManager);
                    try
                    {
                        upper.AddCell(mid + step + IntVec3.East * 4 + IntVec3.North);
                        var mixed = ThingSelectionUtility.MultiSelectablePlansInScreenRectDistinct(rect).ToList();
                        drag.Invoke(selector, null);
                        Require(mixed.SequenceEqual(new[] { plan, secondPlan, upper }) &&
                            ReferenceEquals(selector.SingleSelectedObject, upper), "mixed-floor plan order");
                    }
                    finally
                    {
                        selector.ClearSelection();
                        upper.Delete(false);
                    }
                }
            }
            selector.ClearSelection();
            if (view == "open" && zone is Zone_Growing)
            {
                map.fogGrid.Refog(CellRect.SingleCell(west));
                try
                {
                    Require(west.Fogged(map) &&
                        ThingSelectionUtility.MultiSelectableZonesInScreenRectDistinct(rect).SequenceEqual(new[] { zone }),
                        "fogged lower zone or duplicate");
                }
                finally { map.fogGrid.Unfog(west); }
                var item = GenSpawn.Spawn(ThingDefOf.Steel, mid, map);
                try
                {
                    drag.Invoke(selector, null);
                    Require(ReferenceEquals(selector.SingleSelectedObject, item), "drag priority over zones");
                }
                finally
                {
                    selector.ClearSelection();
                    item.Destroy();
                }
            }
            if (zone is Zone_Growing && open)
            {
                Point(west);
                doubleClick.Invoke(selector, null);
                Require(Matches(), "double-click selected wrong growing zones");
            }
            c.Event("selection-group", new { kind, view, open, includeFirst });
        }
        finally
        {
            selector.ClearSelection();
            selector.dragBox.start = start;
            set.Invoke(mouse, new object[] { original });
            secondZone?.Delete(false);
            secondPlan?.Delete(false);
        }
        Verify(false);
    }

    void EditControl()
    {
        Verify(true);
        Designator shrink = plan != null ? new Designator_Plan_Shrink() : new Designator_ZoneDelete_Shrink();
        Designator add;
        if (plan != null)
        {
            var expand = new Designator_Plan_Expand();
            expand.Initialize(plan.Color);
            add = expand;
        }
        else add = zone is Zone_Growing ? new Designator_ZoneAdd_Growing_Expand() : new Designator_ZoneAddStockpile_Expand();
        var edge = new IntVec3(cells.minX, 0, mid.z);
        var adjacent = edge + IntVec3.West;
        bool canShrink = shrink.CanDesignateCell(edge).Accepted;
        bool canAdd = add.CanDesignateCell(adjacent).Accepted;
        bool projected = level == 1 && shrink.CanDesignateCell(edge + step).Accepted;
        bool ok = canShrink == (level == 0) && canAdd == (level == 0) && !projected;
        if (level == 1)
        {
            // The shrink implementation checks each supplied cell. Expansion relies on the dragger's
            // prefilter, so never pass a refused cell directly to its mutation method.
            shrink.DesignateMultiCell(new[] { edge + step, edge });
            Verify(true);
            if (view == "solid")
            {
                // An edit at the same local coordinate must still work on the actual viewed floor.
                var upper = edge + step;
                Zone upperZone = null;
                Plan upperPlan = null;
                try
                {
                    if (plan != null) upperPlan = new Plan(plan.Color, map.planManager);
                    else
                    {
                        upperZone = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, map.zoneManager);
                        map.zoneManager.RegisterZone(upperZone);
                    }
                    foreach (var p in new[] { upper, upper + IntVec3.North })
                        if (upperZone != null) upperZone.AddCell(p); else upperPlan.AddCell(p);
                    Require(shrink.CanDesignateCell(upper).Accepted, "viewed removal refused");
                    shrink.DesignateMultiCell(new[] { upper });
                    ok &= map.zoneManager.ZoneAt(upper) == null && map.planManager.PlanAt(upper) == null &&
                        (upperZone?.CellCount ?? upperPlan.CellCount) == 1;
                    Verify(true);
                }
                finally
                {
                    upperZone?.Delete(false);
                    upperPlan?.Delete(false);
                }
            }
        }
        Result($"{kind}/{view} cell edits", ok, new { identity, canShrink, canAdd, projected, cells = cells.Area });
        edits++;
    }

    IEnumerable<bool> Settle(string v, bool selected)
    {
        Verify(selected);
        view = v;
        int next = v == "own" ? 0 : 1;
        if (next != level)
        {
            Require(ABBandView.TryStep(map, next - level), "step refused");
            level = next;
            Verify(selected);
        }
        foreach (var p in CellRect.CenteredOn(mid, 6))
        {
            var terrain = Covered(p) ? TerrainDefOf.WoodPlankFloor : ABDefOf.AB_OpenAir;
            if ((p + step).GetTerrain(map) != terrain) map.terrainGrid.SetTerrain(p + step, terrain);
            map.fogGrid.Unfog(p);
            map.fogGrid.Unfog(p + step);
        }
        int start = SW.RedirectedFrames, used = 0;
        for (int i = 0; i < 192; i++)
        {
            Find.CameraDriver.SetRootPosAndSize((mid + step * level).ToVector3Shifted(), 14f);
            yield return false;
            Verify(selected);
            if (level == 1 && i >= 6 && SW.KeptUsed > 0 && SW.KeptSections > 0) used++;
            if (i < 23) continue;
            int redirects = SW.RedirectedFrames - start;
            bool ready = level == 0 || (redirects >= 4 && ABStacked.LastFloors > 0 &&
                (keep ? SW.KeepOff == "" && used >= 3 : SW.KeepOff == "switched off" && used == 0));
            if (ready || i == 191)
            {
                c.Event("selection-ready", new { kind, view, selected, redirects, used, keep, SW.KeepOff,
                    SW.KeptSections, SW.KeptUsed, ABStacked.LastFloors, ABStacked.PassFailures, SW.RecordSkips, frames = i + 1 });
                Require(ready, "lower composition or retention not ready");
                yield break;
            }
        }
    }

    static int[] Bounds(RectInt r) => new[] { r.xMin, r.yMin, r.xMax, r.yMax };
    RectInt Box(CellRect r, float inset = 0f) => StackedPixels.Cells(r.MovedBy((step * level).ToIntVec2), inset);
    string PathOf(string name) => Path.Combine(c.Output, name + ".png");

    IEnumerable<bool> Capture(string v, string state, bool selected)
    {
        foreach (var wait in Settle(v, selected)) yield return wait;
        Require(CellRect.CenteredOn(mid, 6).Cells.All(p =>
            (p + step).GetTerrain(map) == (Covered(p) ? TerrainDefOf.WoodPlankFloor : ABDefOf.AB_OpenAir) &&
            !p.Fogged(map) && !(p + step).Fogged(map) && (p + step).GetEdifice(map) == null &&
            (p + step).GetFirstPawn(map) == null && (p.GetFirstPawn(map) == null || p.GetFirstPawn(map) == thing)),
            "cover, fog or pawn changed");
        string name = $"{kind}-{v}-{state}";
        var r = Box(cells, thing == null ? 0 : -0.8f);
        Require(Screen.width == 1920 && Screen.height == 1200 && r.xMin > Screen.width * .34 && r.xMax < Screen.width * .72 &&
            r.yMin > Screen.height * .39 && r.yMax < Screen.height * .68, "unexpected capture geometry");
        boxes.Add(name, r);
        c.Event("selection-shot", new { name, kind, view, state, level, selected, identity, count = Find.Selector.NumSelected,
            keep, area = Bounds(r), camera = Find.Camera.transform.position.ToString(), zoom = Find.Camera.orthographicSize,
            frame = Time.frameCount, screen = new[] { Screen.width, Screen.height } });
        string path = PathOf(name);
        Require(!File.Exists(path), "duplicate image");
        ScreenCapture.CaptureScreenshot(path);
        double asked = Time.realtimeSinceStartupAsDouble;
        while (Time.realtimeSinceStartupAsDouble - asked < StackedPixels.WriteSeconds)
        {
            yield return false;
            Verify(selected);
            if (StackedPixels.Written(path))
            {
                samples++;
                yield break;
            }
        }
        throw new TimeoutException(name);
    }

    StackedPixels.Image Image(string name, RectInt? expected = null)
    {
        if (expected.HasValue) Require(Bounds(boxes[name]).SequenceEqual(Bounds(expected.Value)), "camera drift " + name);
        var image = StackedPixels.Load(PathOf(name));
        Require(image != null && image.w == Screen.width && image.h == Screen.height, "invalid image " + name);
        return image;
    }

    void CompareTerrain(string v)
    {
        string prefix = $"control-{v}-";
        var rect = boxes[prefix + "concrete"];
        var a = Image(prefix + "concrete");
        var b = Image(prefix + "wood", rect);
        var d = Image(prefix + "restored", rect);
        foreach (int side in new[] { -1, 1 })
        {
            var p = mid + IntVec3.East * side;
            var area = Box(new CellRect(p.x, p.z - 1, 1, 3), .20f);
            int change = StackedPixels.Diff(a, b, area, 8, out int n, out _);
            int noise = StackedPixels.Diff(a, d, area, 8, out _, out _);
            bool visible = !Covered(p);
            Result($"terrain/{v}/{side}", n > 1000 && noise <= n / 100 &&
                (visible ? change > n / 4 : change <= n / 100), new { visible, change, noise, n, area = Bounds(area) });
        }
    }

    void Compare(string v)
    {
        comparisons++;
        string prefix = $"{kind}-{v}-";
        var r = boxes[prefix + "before"];
        var before = Image(prefix + "before");
        var on = Image(prefix + "selected", r);
        var after = Image(prefix + "after", r);
        var reopened = v == "open" ? Image(prefix + "reopened", r) : null;
        int Diff(StackedPixels.Image a, StackedPixels.Image b, RectInt rect, int tol = 8)
        {
            int changed = StackedPixels.Diff(a, b, rect, tol, out int sampled, out _);
            Require(changed >= 0 && sampled > 0, "invalid selection comparison " + prefix);
            return changed;
        }
        if (reopened != null)
        {
            // A stale covered floor also differs from the deselected open view.
            int reopenDifference = Diff(on, reopened, r);
            Result($"{kind}/{v}/reopened", reopenDifference <= 4,
                new { reopenDifference, area = Bounds(r) });
        }
        void CheckArea(string part, RectInt area, bool visible)
        {
            int n = area.width * area.height;
            int first = Diff(before, on, area), second = Diff(after, on, area), noise = Diff(before, after, area);
            int again = reopened == null ? -1 : Math.Min(Diff(before, reopened, area), Diff(after, reopened, area));
            int limit = n / 2;
            bool pass = n >= 500 && noise <= n / 200 && (visible ?
                Math.Min(first, second) > limit && (reopened == null || again > limit) :
                Math.Max(first, second) <= n / 100);
            Result($"{kind}/{v}/{part}", pass, new { visible, first, second, again, noise, n, limit, area = Bounds(area) });
        }
        if (thing != null)
        {
            // Corner boxes include the bracket tips inside the cell. Check the center separately.
            int cw = r.width * 9 / 20, ch = r.height * 9 / 20;
            var core = new RectInt(r.x + (r.width - r.width / 5) / 2, r.y + (r.height - r.height / 5) / 2,
                r.width / 5, r.height / 5);
            int[] Corners(StackedPixels.Image a, StackedPixels.Image b) =>
                new[] { Diff(a, b, new RectInt(r.xMin, r.yMin, cw, ch)),
                    Diff(a, b, new RectInt(r.xMax - cw, r.yMin, cw, ch)),
                    Diff(a, b, new RectInt(r.xMin, r.yMax - ch, cw, ch)),
                    Diff(a, b, new RectInt(r.xMax - cw, r.yMax - ch, cw, ch)) };
            var fromBefore = Corners(before, on);
            var fromAfter = Corners(after, on);
            var fromReopen = reopened == null ? null : Corners(before, reopened).Zip(Corners(after, reopened), Math.Min).ToArray();
            int first = Diff(before, on, r), second = Diff(after, on, r), noise = Diff(before, after, r);
            int CoreDelta(StackedPixels.Image target) =>
                Math.Max(Diff(before, target, core), Diff(after, target, core));
            int coreChange = Math.Max(CoreDelta(on), reopened == null ? 0 : CoreDelta(reopened));
            bool visible = !Covered(mid);
            bool brackets = visible ? fromBefore.Min() >= 40 && fromAfter.Min() >= 40 &&
                (fromReopen == null || fromReopen.Min() >= 40) : Math.Max(first, second) <= 4;
            Result($"{kind}/{v}/brackets", brackets && noise <= 4 && coreChange <= 4,
                new { visible, first, second, noise, coreChange, fromBefore, fromAfter, fromReopen, area = Bounds(r) });
            // An unselected thing should itself be visible at its cell when the column is open.
            var bare = Image($"control-{v}-empty", Box(CellRect.CenteredOn(mid, 2)));
            var center = Box(cells, .15f);
            int changed = Diff(bare, before, center), restored = Diff(bare, after, center);
            int pixels = center.width * center.height;
            Result($"{kind}/{v}/object", Covered(mid) ? Math.Max(changed, restored) <= pixels / 100 :
                Math.Min(changed, restored) > 20, new { changed, restored, pixels, center = Bounds(center) });
            var outside = Box(cells, -2.3f);
            int guard = Diff(before, on, outside) - Diff(before, on, r);
            int n = outside.width * outside.height - r.width * r.height;
            Result($"{kind}/{v}/surround", guard <= n / 200, new { guard, n, outside = Bounds(outside) });
            return;
        }
        int w = Mathf.CeilToInt(.42f * r.width / cells.Width), h = Mathf.CeilToInt(.42f * r.height / cells.Height);
        var inner = new RectInt(r.x + w, r.y + h, r.width - w * 2, r.height - h * 2);
        var strip = new RectInt(r.xMin - 3 * w, r.yMin, 2 * w, r.height);
        int middle = Diff(before, on, inner), guardChange = Diff(before, on, strip);
        Result($"{kind}/{v}/controls", middle <= inner.width * inner.height / 100 &&
            guardChange <= strip.width * strip.height / 200, new { middle, guardChange, inner = Bounds(inner), strip = Bounds(strip) });
        CheckArea("west", new RectInt(r.x, inner.y, w, inner.height), v != "solid");
        CheckArea("east", new RectInt(inner.xMax, inner.y, w, inner.height), v == "own" || v == "open");
        foreach (int y in new[] { r.y, inner.yMax })
        {
            string side = y == r.y ? "south" : "north";
            if (v == "half")
            {
                int split = Box(CellRect.SingleCell(mid)).xMin;
                CheckArea(side + "-open", new RectInt(r.x, y, split - 3 - r.x, h), true);
                CheckArea(side + "-covered", new RectInt(split + 3, y, r.xMax - split - 3, h), false);
            }
            else CheckArea(side, new RectInt(r.x, y, r.width, h), v != "solid");
        }
        var empty = Image($"control-{v}-empty", Box(CellRect.CenteredOn(mid, 2)));
        int tolerance = plan == null ? 2 : 16;
        int fill = Diff(empty, before, r, tolerance), remaining = Diff(empty, after, r, tolerance);
        int total = r.width * r.height;
        Result($"{kind}/{v}/unselected", v == "own" ? Math.Min(fill, remaining) > total / 10 :
            Math.Max(fill, remaining) <= total / 50, new { fill, remaining, tolerance, total, area = Bounds(r) });
    }

    void Remove()
    {
        if (Subject == null) return;
        Find.Selector.ClearSelection();
        zone?.Delete(false);
        plan?.Delete(false);
        if (thing != null && !thing.Destroyed)
        {
            removed.Add(thing.GetUniqueLoadID());
            thing.Destroy(DestroyMode.Vanish);
        }
        zone = null;
        plan = null;
        thing = null;
        identity = null;
    }

    void Restore()
    {
        if (!saved) return;
        if (hold != null) { hold.Close(false); hold = null; }
        if (Find.CurrentMap == map)
        {
            Remove();
            Find.PlaySettings.showZones = oldZones;
        }
        if (Find.UIRoot is UIRoot_Play play) play.screenshotMode.Active = oldShot;
        DebugViewSettings.drawWorldOverlays = oldWorld;
        Prefs.PauseOnLoad = oldPause;
        SW.Keep = oldKeep;
        saved = false;
    }

    public override void Assert(Context ctx)
    {
        var slots = SW.SlotComposites.Take(SW.ViewSlots).Select((n, i) => n - slotStart[i]).ToArray();
        ctx.Check("all selection views completed", !saved && hold == null && !Find.TickManager.ForcePaused &&
            samples == 114 && comparisons == 31 && clicks == 37 && edits == 16 && results.Count == 214 &&
            removed.Count == 3 && Find.Selector.NumSelected == 0,
            new { samples, comparisons, clicks, edits, removed = removed.Count, results = results.Count });
        ctx.Check("selection composition on every slot", slots.Length > 0 && slots.All(n => n > 0) &&
            ABStacked.PassFailures == 0, new { slots, ABStacked.PassFailures, SW.RecordSkips });
    }

    public override void AfterReload(Context ctx)
    {
        ctx.Check("probe subjects absent after native reload", ctx.Map != map &&
            CellRect.CenteredOn(mid, 6).Cells.SelectMany(p => new[] { p, p + step }).All(p =>
                ctx.Map.zoneManager.ZoneAt(p) == null && ctx.Map.planManager.PlanAt(p) == null &&
                p.GetThingList(ctx.Map).All(t => !removed.Contains(t.GetUniqueLoadID()))));
        // Report visual failures after the replacement-game gate so reload is exercised on a mismatch.
        foreach (var r in results) ctx.Check(r.name, r.pass, r.data);
    }

    public override void Teardown(Context ctx)
    {
        sequence?.Dispose();
        Restore();
    }
}

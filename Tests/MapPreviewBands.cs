using System;
using System.Collections.Generic;
using System.Diagnostics;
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

// Issues #12 and #113: Map Preview (m00nl1ght.MapPreview) on stacked and ordinary maps.
// Standalone rwtf adapter: build with WorkshopParity.cs. Needs Harmony, this mod and Map Preview.
// Host config: fixtureMode "scenario", progression "native-frames-v1", fixtureContract mirrors
// WorkshopParityFixture.Contract. Run with `--ticks 3000`. Set parameter "media" to "1" on a `--rendered` run to
// save screenshots.
//
// The scenario opens the world view in play and selects tiles, so Map Preview opens its own window:
//   seven-floor-stack     3 up + 3 down at the standard floor limit: an empty tile previews as 126x896, cropped to rows 384-509.
//   regular-settlement   Another faction's settlement previews as an ordinary 250x250 map, uncropped. Hover cells
//                    must stay on the map and the tooltip must not throw (#113).
//   tall-stack       254 per level with the standard floor limit: 254x1792, cropped to rows 768-1021 (#12).
//   tall-regular     The settlement again at 254x254.
//   asymmetric-opt-in  Seven floors below the surface at vanilla size 200. The preview is 200x1616,
//                     cropped to the top floor at rows 1414–1613.
//   tall-stack-100, tall-stack-800, tall-regular-800
//                    The same previews at both ends of Map Preview's window size slider.
//   floor-swap-game-config, floor-swap-settings
//                    2 up + 1 down becomes 1 up + 2 down in one GUI pass, through the real step buttons of the
//                    advanced game config and of the mod settings. The stack stays 126x512, and the preview must
//                    still be drawn again with the new ground floor (#115).
//   premise-plain    Levels off, 126 wide: the same empty tile previews as an ordinary 126x126 map.
//   nonsquare-tall, nonsquare-wide
//                    Three levels and a test MapSizeTransform asking for 160x220, then 220x160. The
//                    preview must be 160x666 (220x486), cropped to the middle level at its true width, in a 181x250
//                    (250x181) window with the level's proportions. The real colony is then generated at the same size and must be
//                    the same size as the preview, with the same surface terrain.
//   failsafe-stack, failsafe-regular
//                    The smaller previews again with the window patch's size lookup made to throw. Nothing throws,
//                    the stack is still cropped, and the window is still squared from the queued request's size.
//   fresh-unarmed, fresh-growth-fails
//                    The cap is put back to its startup value and Map Preview builds a new window with a 1,024-row
//                    texture. The 254x1792 stack is then previewed with the texture growth path missing, and then
//                    with growing the texture failing. Map Preview must clamp the preview to 254x1024, as it does
//                    without this bridge, and must not throw "Map size exceeds max preview size".
// Every preview must be opened by world selection, not by the scenario's direct-call fallback.
// The hover is driven through the widget's MapPosFromScreenPos and MakeTooltip, which is what its tooltip
// delegate calls. The mouse itself is not moved.
//
// Premise check: the preview generates the whole stack and crops it because terrain noise depends on the cell's
// position in the map. After the seven-floor preview, the scenario settles the empty tile and generates two real colony
// maps there with MapGenerator: an ordinary 126x126 one (levels off) and the 126x896 stack. It compares terrain cell
// by cell: the cropped stacked preview against the real stack's surface rows, the plain preview against the real
// plain map, and the real plain map against the real stack's surface rows.
public sealed class MapPreviewBandsScenario : Rwtf.Scenario
{
    private static readonly Type WindowType = AccessTools.TypeByName("MapPreview.MapPreviewWindow");
    private static readonly Type WidgetType = AccessTools.TypeByName("MapPreview.MapPreviewWidget");
    private static readonly Type InterfaceType = AccessTools.TypeByName("MapPreview.WorldInterfaceManager");
    private static readonly Type SizeType = AccessTools.TypeByName("MapPreview.MapSizeUtility");
    private static readonly Type ModType = AccessTools.TypeByName("MapPreview.MapPreviewMod");

    public override string Id => "aasb.map-preview-bands";
    public override string Intent => "Map Preview shows the surface level of a stacked colony map and leaves ordinary maps alone";
    public override string ProgressionMode => "native-frames-v1";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2", "m00nl1ght.MapPreview" };
    public override string[] RequiredTypes => new[] { "MapPreview.MapPreviewWindow" };
    public override FixtureProvider Fixture => new WorkshopParityFixture();

    private IEnumerator<object> script;
    private bool finished;
    private bool media;
    private string failure;
    private Action restore;
    private readonly List<string> missingShots = new List<string>();
    private readonly List<string> previewed = new List<string>();
    private readonly List<string> directCalls = new List<string>();
    private readonly List<string> exceedErrors = new List<string>();
    private TerrainDef[] previewStackSurface, previewPlain, lastSurface;
    private IntVec3 lastPreviewSize;

    public override void Setup(Context c)
    {
        media = c.Parameter("media") == "1";
    }

    public override bool AdvanceNative(Context c)
    {
        if (finished)
            return true;
        script ??= Script(c);
        try
        {
            if (script.MoveNext())
                return false;
        }
        catch (Exception e)
        {
            failure = e.ToString();
        }
        finished = true;
        restore?.Invoke();
        restore = null;
        return true;
    }

    public override void Assert(Context c)
    {
        c.Check("the preview script ran to the end", failure == null, new { failure });
        c.Check("every preview was shown", previewed.Count == 19, new { previewed });
        c.Check("every preview was opened by world selection", directCalls.Count == 0, new { directCalls });
        c.Check("every screenshot was written", missingShots.Count == 0, new { missingShots });
    }

    public override void Teardown(Context c)
    {
        restore?.Invoke();
        restore = null;
    }

    private IEnumerator<object> Script(Context c)
    {
        ABSettings settings = ABMod.Settings;
        World world = Find.World;
        object previewSettings = AccessTools.Field(ModType, "Settings").GetValue(null);
        Traverse windowSize = Traverse.Create(previewSettings).Field("PreviewWindowSize").Field("Value");

        int upper = settings.upperLevels, lower = settings.lowerLevels;
        bool allowMore = settings.allowMoreFloors;
        IntVec3 initialMapSize = world.info.initialMapSize;
        float previousWindowSize = windowSize.GetValue<float>();

        PlanetTile emptyTile, settlementTile;
        Rand.PushState(11312);
        try
        {
            emptyTile = TileFinder.RandomSettlementTileFor(Faction.OfPlayer);
            settlementTile = TileFinder.RandomSettlementTileFor(Faction.OfPlayer);
        }
        finally
        {
            Rand.PopState();
        }
        Faction other = Find.FactionManager.AllFactionsListForReading
            .First(f => !f.IsPlayer && !f.Hidden && f.def.humanlikeFaction);
        var settlement = (Settlement)WorldObjectMaker.MakeWorldObject(WorldObjectDefOf.Settlement);
        settlement.SetFaction(other);
        settlement.Tile = settlementTile;
        settlement.Name = "Preview control";
        Find.WorldObjects.Add(settlement);
        c.Check("the two preview tiles differ and the first is empty",
            emptyTile != settlementTile && world.worldObjects.MapParentAt(emptyTile) == null,
            new { emptyTile = emptyTile.ToString(), settlementTile = settlementTile.ToString() });

        restore = () =>
        {
            settings.upperLevels = upper;
            settings.lowerLevels = lower;
            settings.allowMoreFloors = allowMore;
            world.info.initialMapSize = initialMapSize;
            windowSize.SetValue(previousWindowSize);
            Find.WorldSelector.ClearSelection();
            if (settlement.Spawned) settlement.Destroy();
            CameraJumper.TryHideWorld();
        };

        settings.upperLevels = 3;
        settings.lowerLevels = 3;
        settings.allowMoreFloors = false;
        world.info.initialMapSize = new IntVec3(126, 1, 126);
        windowSize.SetValue(250f);
        CameraJumper.TryShowWorld();
        for (int i = 0; i < 30; i++) yield return null;

        foreach (var _ in Preview(c, "seven-floor-stack", emptyTile, 126, 896, 384, 126, 250f)) yield return null;
        world.info.initialMapSize = new IntVec3(250, 1, 250);
        foreach (var _ in Preview(c, "regular-settlement", settlementTile, 250, 250, 0, 250, 250f)) yield return null;

        world.info.initialMapSize = new IntVec3(126, 1, 126);
        Current.Game.InitData = new GameInitData { mapSize = 126 };
        try
        {
            foreach (var _ in FloorSwap(c, "floor-swap-game-config", emptyTile, new Dialog_AdvancedGameConfig()))
                yield return null;
        }
        finally
        {
            Current.Game.InitData = null;
        }
        var modSettings = new Dialog_ModSettings(LoadedModManager.GetMod<ABMod>());
        AccessTools.Field(typeof(ABSettings), "tab").SetValue(settings,
            Enum.Parse(AccessTools.Inner(typeof(ABSettings), "Tab"), "Floors"));
        foreach (var _ in FloorSwap(c, "floor-swap-settings", emptyTile, modSettings)) yield return null;
        AccessTools.Field(typeof(ABGameComp), "floors").SetValue(Current.Game.GetComponent<ABGameComp>(), null);

        settings.upperLevels = settings.lowerLevels = 0;
        foreach (var _ in Preview(c, "premise-plain", emptyTile, 126, 126, 0, 126, 250f)) yield return null;
        settings.upperLevels = settings.lowerLevels = 3;
        foreach (var _ in Premise(c, emptyTile)) yield return null;

        // Another mod's transform requests rectangular floors on the empty tile.
        settings.upperLevels = 1;
        settings.lowerLevels = 1;
        var transforms = (System.Collections.IList)AccessTools.Field(SizeType, "MapSizeTransforms").GetValue(null);
        Delegate force = Delegate.CreateDelegate(SizeType.GetNestedType("MapSizeTransform"),
            AccessTools.Method(typeof(MapPreviewBandsScenario), nameof(ForceSize)));
        transforms.Insert(0, force);
        forcedTile = emptyTile;
        try
        {
            foreach (var _ in NonSquare(c, "nonsquare-tall", emptyTile, 160, 220)) yield return null;
            foreach (var _ in NonSquare(c, "nonsquare-wide", emptyTile, 220, 160)) yield return null;
        }
        finally
        {
            transforms.Remove(force);
            forcedSize = default;
            settings.upperLevels = 3;
            settings.lowerLevels = 3;
        }

        world.info.initialMapSize = new IntVec3(254, 1, 254);
        foreach (var _ in Preview(c, "tall-stack", emptyTile, 254, 1792, 768, 254, 250f)) yield return null;
        foreach (var _ in Preview(c, "tall-regular", settlementTile, 254, 254, 0, 254, 250f)) yield return null;

        windowSize.SetValue(100f);
        foreach (var _ in Preview(c, "tall-stack-100", emptyTile, 254, 1792, 768, 254, 100f)) yield return null;
        windowSize.SetValue(800f);
        foreach (var _ in Preview(c, "tall-stack-800", emptyTile, 254, 1792, 768, 254, 800f)) yield return null;
        foreach (var _ in Preview(c, "tall-regular-800", settlementTile, 254, 254, 0, 254, 800f)) yield return null;

        windowSize.SetValue(250f);
        settings.upperLevels = 0;
        settings.lowerLevels = 7;
        settings.allowMoreFloors = true;
        world.info.initialMapSize = new IntVec3(200, 1, 200);
        foreach (var _ in Preview(c, "asymmetric-opt-in", emptyTile, 200, 1616, 1414, 200, 250f)) yield return null;
        settings.upperLevels = settings.lowerLevels = 3;
        settings.allowMoreFloors = false;

        // Fail-safe: make the window patch's size lookup throw. The preview must still work, the window is still
        // squared from the queued request's size, and the failure is logged once (see game.log with verbose logging
        // on).
        FieldInfo lookup = AccessTools.Field(typeof(MapPreviewCompat), "sizeForTile");
        FieldInfo logged = AccessTools.Field(typeof(MapPreviewCompat), "sizeLookupFailureLogged");
        object realLookup = lookup.GetValue(null);
        bool verbose = settings.verboseLogging;
        lookup.SetValue(null, (Func<World, PlanetTile, MapParent, IntVec2>)((w, t, p) =>
            throw new InvalidOperationException("size lookup disabled by the test")));
        logged.SetValue(null, false);
        settings.verboseLogging = true;
        try
        {
            world.info.initialMapSize = new IntVec3(126, 1, 126);
            foreach (var _ in Preview(c, "failsafe-stack", emptyTile, 126, 896, 384, 126, 250f)) yield return null;
            world.info.initialMapSize = new IntVec3(250, 1, 250);
            foreach (var _ in Preview(c, "failsafe-regular", settlementTile, 250, 250, 0, 250, 250f)) yield return null;
            c.Check("failsafe: the lookup failure was recorded", (bool)logged.GetValue(null));
        }
        finally
        {
            lookup.SetValue(null, realLookup);
            logged.SetValue(null, false);
            settings.verboseLogging = verbose;
        }

        // Fresh windows at the startup cap, with the 254x1792 stack and texture growth unavailable.
        world.info.initialMapSize = new IntVec3(254, 1, 254);
        FieldInfo widgetTexture = AccessTools.Field(typeof(MapPreviewCompat), "widgetTexture");
        object realWidgetTexture = widgetTexture.GetValue(null);
        FieldInfo growthFailed = AccessTools.Field(typeof(MapPreviewCompat), "textureGrowthFailed");
        FieldInfo capField = AccessTools.Field(SizeType, "MaxMapSize");
        var startupCap = (IntVec2)AccessTools.Field(typeof(MapPreviewCompat), "startupCap").GetValue(null);
        object raisedCap = capField.GetValue(null);
        Application.LogCallback watch = (message, trace, type) =>
        {
            if (message != null && message.Contains("exceeds max preview size")) exceedErrors.Add(message);
        };
        Application.logMessageReceived += watch;
        MethodInfo selectTile = AccessTools.Method(WindowType, "OnWorldTileSelected");
        MethodInfo windowPrefix = AccessTools.Method(typeof(Patch_MapPreview_ABWindowAspect), "Prefix");
        FieldInfo installed = AccessTools.Field(typeof(MapPreviewCompat), "textureGrowthInstalled");
        var harmony = new Harmony("aasb.test.map-preview-bands");
        bool unpatched = false;
        try
        {
            // Unarmed: take the window prefix off, so the transform's Harmony.GetPatchInfo check finds it missing.
            growthFailed.SetValue(null, false);
            installed.SetValue(null, false);
            harmony.Unpatch(selectTile, windowPrefix);
            unpatched = true;
            c.Check("fresh-unarmed: the window prefix is off",
                Harmony.GetPatchInfo(selectTile)?.Prefixes.All(p => p.PatchMethod != windowPrefix) ?? true);
            foreach (var _ in FreshWindow(capField, startupCap)) yield return null;
            foreach (var _ in Preview(c, "fresh-unarmed", emptyTile, 254, 1024, 0, 1024, 250f, 62f)) yield return null;
            c.Check("fresh-unarmed: the cap stayed at its startup value",
                capField.GetValue(null).Equals(startupCap), new { cap = capField.GetValue(null).ToString() });
            harmony.Patch(selectTile, prefix: new HarmonyMethod(windowPrefix));
            unpatched = false;
            installed.SetValue(null, false);

            widgetTexture.SetValue(null, AccessTools.Method(typeof(MapPreviewBandsScenario), nameof(NoTexture)));
            growthFailed.SetValue(null, false);
            foreach (var _ in FreshWindow(capField, startupCap)) yield return null;
            foreach (var _ in Preview(c, "fresh-growth-fails", emptyTile, 254, 1024, 0, 1024, 250f, 62f)) yield return null;
            c.Check("fresh-growth-fails: the failure was recorded and the cap put back",
                (bool)growthFailed.GetValue(null) && capField.GetValue(null).Equals(startupCap),
                new { cap = capField.GetValue(null).ToString() });
            c.Check("fresh windows: Map Preview never refused a request as too large", exceedErrors.Count == 0,
                new { exceedErrors });
        }
        finally
        {
            Application.logMessageReceived -= watch;
            if (unpatched) harmony.Patch(selectTile, prefix: new HarmonyMethod(windowPrefix));
            installed.SetValue(null, false);
            lookup.SetValue(null, realLookup);
            widgetTexture.SetValue(null, realWidgetTexture);
            growthFailed.SetValue(null, false);
            capField.SetValue(null, raisedCap);
        }
    }

    private static Texture2D NoTexture() => null;

    private static int stepCalls = -1;

    /// <summary>Presses "levels above −" and "levels below +", the first and fourth step buttons drawn.</summary>
    private static void PressSwap(ref bool __result)
    {
        if (stepCalls < 0) return;
        __result = stepCalls == 0 || stepCalls == 3;
        stepCalls = stepCalls == 3 ? -1 : stepCalls + 1;
    }

    private IEnumerable<object> FloorSwap(Context c, string name, PlanetTile tile, Window dialog)
    {
        ABMod.Settings.upperLevels = 2;
        ABMod.Settings.lowerLevels = 1;
        foreach (var _ in Preview(c, name + "-before", tile, 126, 512, 128, 126, 250f)) yield return null;
        TerrainDef[] before = lastSurface;

        var harmony = new Harmony("aasb.test.floor-swap");
        MethodInfo step = AccessTools.Method("AsAboveSoBelow.ABFloorChooser:StepButton");
        harmony.Patch(step, postfix: new HarmonyMethod(typeof(MapPreviewBandsScenario), nameof(PressSwap)));
        try
        {
            stepCalls = 0;
            Find.WindowStack.Add(dialog);
            for (int i = 0; i < 10; i++) yield return null;
            // Nothing is selected or refreshed here: the floor change alone must replace the preview.
            foreach (var _ in Shown(c, name + "-after", tile, 126, 512, 256, 126, 250f)) yield return null;
        }
        finally
        {
            stepCalls = -1;
            harmony.Unpatch(step, HarmonyPatchType.Postfix, harmony.Id);
            dialog.Close(false);
        }
        c.Check(name + ": the new ground floor has other terrain", Match(before, lastSurface) < 0.9f,
            new { match = Match(before, lastSurface) });
    }

    private static PlanetTile forcedTile;
    private static IntVec2 forcedSize;

    /// <summary>A size transform standing in for a mod that makes non-square maps.</summary>
    private static IntVec2 ForceSize(World world, PlanetTile tile, IntVec2 size)
    {
        return forcedSize.x > 0 && tile == forcedTile ? forcedSize : size;
    }

    /// <summary>Preview a non-square colony on the tile, then generate the real colony at the same size and compare
    /// sizes and surface terrain.</summary>
    private IEnumerable<object> NonSquare(Context c, string name, PlanetTile tile, int x, int z)
    {
        forcedSize = new IntVec2(x, z);
        int slot = ABBandMap.SlotFor(z);
        int bands = ABV2.BandCount, surface = ABV2.SurfaceBand;
        // GenUI.Rounded truncates, as it does for Map Preview's own window.
        float scale = 250f / Math.Max(x, z);
        foreach (var _ in Preview(c, name, tile, x, bands * slot, surface * slot, z,
            Mathf.Floor(z * scale), Mathf.Floor(x * scale))) yield return null;
        TerrainDef[] preview = lastSurface;
        forcedSize = default;

        IntVec3 realSize = default;
        TerrainDef[] real = null;
        Settlement home = SettleUtility.AddNewHome(tile, Faction.OfPlayer);
        Map map = null;
        try
        {
            map = MapGenerator.GenerateMap(new IntVec3(x, 1, z), home, home.MapGeneratorDef);
            realSize = map.Size;
            if (realSize.x == x && realSize.z == bands * slot)
                real = Terrain(map, surface * slot, z);
        }
        finally
        {
            if (map != null) Current.Game.DeinitAndRemoveMap(map, false);
            if (home.Spawned) home.Destroy();
        }
        c.Check(name + ": the preview is the size the real colony map generates at",
            lastPreviewSize.x == realSize.x && lastPreviewSize.z == realSize.z,
            new { preview = lastPreviewSize.ToString(), real = realSize.ToString() });
        float match = preview != null && real != null ? Match(preview, real) : 0f;
        c.Event("premise-nonsquare", new { name, match, preview = lastPreviewSize.ToString(), real = realSize.ToString() });
        c.Check(name + ": the cropped preview matches the real colony surface cell by cell", match >= 0.9f,
            new { match, surfaceMix = real == null ? null : Mix(real) });
        if (media && preview != null && real != null)
        {
            WriteTerrain(c, name + "-preview-surface.png", preview, x);
            WriteTerrain(c, name + "-real-surface.png", real, x);
            WriteDiff(c, name + "-diff.png", preview, real, x);
        }
        for (int i = 0; i < 10; i++) yield return null;
    }

    /// <summary>Put the cap back to its startup value and close the window, so the next selection builds a new
    /// window whose texture is the startup size.</summary>
    private IEnumerable<object> FreshWindow(FieldInfo capField, IntVec2 startupCap)
    {
        capField.SetValue(null, startupCap);
        (AccessTools.Property(WindowType, "Instance").GetValue(null) as Window)?.Close(false);
        for (int i = 0; i < 5; i++) yield return null;
    }

    /// <summary>Generate real colony maps on the previewed tile and compare their terrain with the previews.</summary>
    private IEnumerable<object> Premise(Context c, PlanetTile tile)
    {
        c.Check("premise: both previews were captured", previewStackSurface != null && previewPlain != null);
        if (previewStackSurface == null || previewPlain == null)
            yield break;
        ABSettings settings = ABMod.Settings;
        Settlement home = SettleUtility.AddNewHome(tile, Faction.OfPlayer);
        Map plain = null, stack = null;
        TerrainDef[] realPlain = null, realSurface = null;
        int stackZ = 0;
        try
        {
            settings.upperLevels = settings.lowerLevels = 0;
            plain = MapGenerator.GenerateMap(new IntVec3(126, 1, 126), home, home.MapGeneratorDef);
            realPlain = Terrain(plain, 0, 126);
            Current.Game.DeinitAndRemoveMap(plain, false);
            plain = null;
        }
        finally
        {
            settings.upperLevels = settings.lowerLevels = 3;
        }
        yield return null;

        stack = MapGenerator.GenerateMap(new IntVec3(126, 1, 126), home, home.MapGeneratorDef);
        stackZ = stack.Size.z;
        realSurface = Terrain(stack, 384, 126);
        c.Check("premise: the real colony map is a 126x896 stack", stack.Size.x == 126 && stackZ == 896,
            new { size = stack.Size.ToString() });

        float stackMatch = Match(previewStackSurface, realSurface);
        float plainMatch = Match(previewPlain, realPlain);
        float squareMatch = Match(realPlain, realSurface);
        float previewSquareMatch = Match(previewPlain, realSurface);
        var detail = new
        {
            stackMatch, plainMatch, squareMatch, previewSquareMatch,
            surfaceMix = Mix(realSurface), plainMix = Mix(realPlain),
        };
        c.Event("premise", detail);
        // Two things differ. Structures add floors after the terrain pass. And Map Preview skips the rock step, so
        // pond, marsh and soil stay in its terrain under solid rock, where vanilla lays rough stone. It draws
        // nearly all of those cells as stone, so the picture still matches.
        c.Check("premise: the cropped preview matches the real colony surface cell by cell", stackMatch >= 0.9f, detail);
        c.Check("premise: an ordinary preview matches an ordinary real map of the same tile", plainMatch >= 0.9f, detail);
        c.Check("premise: an ordinary square map of the same tile differs from the colony surface",
            squareMatch <= stackMatch - 0.2f && previewSquareMatch <= stackMatch - 0.2f, detail);

        if (media)
        {
            WriteTerrain(c, "premise-preview-surface.png", previewStackSurface);
            WriteTerrain(c, "premise-real-surface.png", realSurface);
            WriteTerrain(c, "premise-plain-map.png", realPlain);
            WriteDiff(c, "premise-diff-preview-vs-real.png", previewStackSurface, realSurface);
            WriteDiff(c, "premise-diff-plain-vs-real.png", realPlain, realSurface);
        }

        // Switching the current map to photograph the colony would break the rwtf context binding, so the colony is
        // pictured by the terrain images above.
        Current.Game.DeinitAndRemoveMap(stack, false);
        if (home.Spawned) home.Destroy();
        for (int i = 0; i < 10; i++) yield return null;
    }

    private static TerrainDef[] Terrain(Map map, int firstRow, int rows)
    {
        int w = map.Size.x;
        var cells = new TerrainDef[w * rows];
        for (int z = 0; z < rows; z++)
            for (int x = 0; x < w; x++)
                cells[z * w + x] = map.terrainGrid.TerrainAt(new IntVec3(x, 0, firstRow + z));
        return cells;
    }

    private static float Match(TerrainDef[] a, TerrainDef[] b)
    {
        if (a.Length != b.Length) return 0f;
        int same = 0;
        for (int i = 0; i < a.Length; i++)
            if (a[i] == b[i]) same++;
        return same / (float)a.Length;
    }

    private static Dictionary<string, float> Mix(TerrainDef[] cells)
    {
        return cells.GroupBy(t => t?.defName ?? "null").OrderByDescending(g => g.Count()).Take(6)
            .ToDictionary(g => g.Key, g => (float)Math.Round(g.Count() / (float)cells.Length, 3));
    }

    private static Color ColorOf(TerrainDef t)
    {
        if (t == null) return Color.magenta;
        if (t.IsWater) return new Color(0.2f, 0.4f, 0.8f);
        if (t.defName.Contains("Rough") || t.defName.Contains("Smooth")) return new Color(0.45f, 0.45f, 0.45f);
        Rand.PushState(t.defName.GetHashCode());
        Color color = Color.HSVToRGB(Rand.Value, 0.35f + 0.4f * Rand.Value, 0.55f + 0.4f * Rand.Value);
        Rand.PopState();
        return color;
    }

    private void WriteTerrain(Context c, string file, TerrainDef[] cells, int width = 0)
    {
        WritePng(c, file, cells.Select(ColorOf).ToArray(), width);
    }

    private void WriteDiff(Context c, string file, TerrainDef[] a, TerrainDef[] b, int width = 0)
    {
        WritePng(c, file, a.Select((t, i) => t == b[i] ? new Color(0.92f, 0.92f, 0.92f) : new Color(0.85f, 0.1f, 0.1f)).ToArray(), width);
    }

    private void WritePng(Context c, string file, Color[] pixels, int width = 0)
    {
        int w = width > 0 ? width : (int)Math.Round(Math.Sqrt(pixels.Length));
        int h = pixels.Length / w;
        const int scale = 4;
        var tex = new Texture2D(w * scale, h * scale, TextureFormat.RGB24, false);
        var scaled = new Color[w * scale * h * scale];
        for (int z = 0; z < h * scale; z++)
            for (int x = 0; x < w * scale; x++)
                scaled[z * w * scale + x] = pixels[(z / scale) * w + x / scale];
        tex.SetPixels(scaled);
        tex.Apply();
        string path = Path.Combine(c.Output, file);
        File.WriteAllBytes(path, tex.EncodeToPNG());
        UnityEngine.Object.Destroy(tex);
        c.Event("screenshot", new { path });
    }

    /// <summary>Select a world tile, wait for Map Preview to show it, then check what it shows.
    /// A stacked map is <paramref name="rows"/> rows drawn from <paramref name="firstRow"/>.</summary>
    private IEnumerable<object> Preview(Context c, string name, PlanetTile tile, int sizeX, int sizeZ,
        int firstRow, int rows, float windowSide, float windowWidth = 0f)
    {
        // Map Preview keeps one window open and previews again when the selected tile changes.
        Find.WorldSelector.ClearSelection();
        AccessTools.Method(InterfaceType, "RefreshPreview").Invoke(null, null);
        for (int i = 0; i < 5; i++) yield return null;
        Find.WorldCameraDriver.JumpTo(tile);
        Find.WorldSelector.SelectedTile = tile;
        foreach (var _ in Shown(c, name, tile, sizeX, sizeZ, firstRow, rows, windowSide, windowWidth)) yield return null;
    }

    /// <summary>Wait for Map Preview to show the selected tile, then check what it shows.</summary>
    private IEnumerable<object> Shown(Context c, string name, PlanetTile tile, int sizeX, int sizeZ,
        int firstRow, int rows, float windowSide, float windowWidth = 0f)
    {
        var clock = Stopwatch.StartNew();
        Window window = null;
        Map map = null;
        string route = "world selection";
        bool pushed = false;
        while (clock.Elapsed.TotalSeconds < 240)
        {
            yield return null;
            window = AccessTools.Property(WindowType, "Instance").GetValue(null) as Window;
            if (window == null && !pushed && clock.Elapsed.TotalSeconds > 5)
            {
                // Map Preview did not react to the selection (no world interface on this run): call it directly.
                pushed = true;
                route = "direct call";
                directCalls.Add(name);
                window = (Window)Activator.CreateInstance(WindowType);
                Find.WindowStack.Add(window);
                AccessTools.Method(WindowType, "OnWorldTileSelected").Invoke(window,
                    new object[] { Find.World, tile, Find.WorldObjects.MapParentAt(tile) });
            }
            map = window == null ? null : AccessTools.Property(WindowType, "CurrentPreviewMap").GetValue(window) as Map;
            if (map != null)
                break;
        }
        c.Check(name + ": the preview was generated", map != null, new { route, seconds = clock.Elapsed.TotalSeconds });
        if (map == null)
            yield break;

        // Let the widget's spawn animation finish before reading or capturing it.
        clock.Restart();
        while (clock.Elapsed.TotalSeconds < 1.0)
            yield return null;

        object widget = AccessTools.Field(WindowType, "_previewWidget").GetValue(window);
        var texture = (Texture2D)AccessTools.Property(WidgetType, "Texture").GetValue(widget);
        var drawn = (Rect)AccessTools.Field(WidgetType, "TexCoords").GetValue(widget);
        var cap = (IntVec2)AccessTools.Field(SizeType, "MaxMapSize").GetValue(null);
        Rect box = window.windowRect;

        c.Check(name + ": the preview map is " + sizeX + "x" + sizeZ, map.Size.x == sizeX && map.Size.z == sizeZ,
            new { map = map.Size.ToString(), cap = cap.ToString(), texture = texture.width + "x" + texture.height });
        if (name.StartsWith("fresh"))
            c.Check(name + ": the window's texture is the startup 1,024 rows", texture.height == 1024,
                new { texture = texture.width + "x" + texture.height });
        // The widget disposes this map on the next preview, so copy the drawn rows now.
        lastPreviewSize = map.Size;
        lastSurface = map.Size.z >= firstRow + rows ? Terrain(map, firstRow, rows) : null;
        if (name == "seven-floor-stack" && map.Size.z == sizeZ)
            previewStackSurface = Terrain(map, firstRow, rows);
        if (name == "premise-plain" && map.Size.z == sizeZ)
            previewPlain = Terrain(map, firstRow, rows);

        float drawnFirst = drawn.y * texture.height, drawnRows = drawn.height * texture.height;
        float drawnColumns = drawn.width * texture.width;
        c.Check(name + ": rows " + firstRow + " to " + (firstRow + rows - 1) + " are drawn",
            Mathf.Abs(drawnFirst - firstRow) < 0.01f && Mathf.Abs(drawnRows - rows) < 0.01f
                && Mathf.Abs(drawnColumns - sizeX) < 0.01f && drawn.x == 0f,
            new { drawnFirst, drawnRows, drawnColumns });
        if (windowWidth <= 0f) windowWidth = windowSide;
        c.Check(name + ": the window is " + windowWidth + " wide and " + windowSide + " tall",
            Mathf.Abs(box.width - windowWidth) < 1f && Mathf.Abs(box.height - windowSide) < 1f,
            new { box.width, box.height });

        // Hover the top, middle and bottom of the drawn rect, as the widget's tooltip delegate does.
        Rect inner = new Rect(0f, 0f, box.width - 10f, box.height - 10f);
        MethodInfo toCell = AccessTools.Method(WidgetType, "MapPosFromScreenPos");
        MethodInfo tooltip = AccessTools.Method(WidgetType, "MakeTooltip");
        var hovers = new List<object>();
        bool inRows = true, noThrow = true;
        foreach (float fraction in new[] { 0f, 0.5f, 1f })
        {
            var cell = (IntVec3)toCell.Invoke(widget, new object[] { inner, new Vector2(inner.width / 2f, inner.height * fraction) });
            string text;
            try
            {
                text = (string)tooltip.Invoke(widget, new object[] { map, cell });
            }
            catch (TargetInvocationException e)
            {
                noThrow = false;
                text = e.InnerException.GetType().Name + ": " + e.InnerException.Message;
            }
            inRows &= cell.z >= firstRow && cell.z < firstRow + rows && cell.x >= 0 && cell.x < sizeX;
            hovers.Add(new { fraction, cell = cell.ToString(), text });
        }
        c.Check(name + ": hovered cells are inside the drawn rows", inRows, new { hovers });
        c.Check(name + ": the tooltip text is built without an exception", noThrow, new { hovers });
        c.Event("map-preview", new { name, route, map = map.Size.ToString(), cap = cap.ToString(),
            texture = texture.width + "x" + texture.height, drawnFirst, drawnRows, drawnColumns,
            window = box.width + "x" + box.height, hovers });
        previewed.Add(name);

        if (!media)
            yield break;
        string path = Path.Combine(c.Output, name + ".png");
        ScreenCapture.CaptureScreenshot(path);
        c.Event("screenshot", new { path });
        clock.Restart();
        while (!File.Exists(path) && clock.Elapsed.TotalSeconds < 10)
            yield return null;
        if (!File.Exists(path))
            missingShots.Add(path);
        for (int i = 0; i < 5; i++) yield return null;
    }
}

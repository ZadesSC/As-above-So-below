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
//   capped-stack     3 up + 3 down inside the cell budget: an empty tile previews as 126x896, cropped to rows 384-509.
//   capped-regular   Another faction's settlement previews as an ordinary 250x250 map, uncropped. Hover cells
//                    must stay on the map and the tooltip must not throw (#113).
//   tall-stack       Budget lifted, 254 per level: 254x1792, cropped to rows 768-1021 (#12).
//   tall-regular     The settlement again at 254x254.
//   tall-stack-100, tall-stack-800, tall-regular-800
//                    The same previews at both ends of Map Preview's window size slider.
// The hover is driven through the widget's MapPosFromScreenPos and MakeTooltip, which is what its tooltip
// delegate calls. The mouse itself is not moved.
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
        c.Check("every preview was shown", previewed.Count == 7, new { previewed });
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
        bool multi = settings.multiLevel, unclamp = settings.unclampMapSize;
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
            settings.multiLevel = multi;
            settings.unclampMapSize = unclamp;
            world.info.initialMapSize = initialMapSize;
            windowSize.SetValue(previousWindowSize);
            Find.WorldSelector.ClearSelection();
            if (settlement.Spawned) settlement.Destroy();
            CameraJumper.TryHideWorld();
        };

        settings.upperLevels = 3;
        settings.lowerLevels = 3;
        settings.multiLevel = true;
        settings.unclampMapSize = false;
        world.info.initialMapSize = new IntVec3(250, 1, 250);
        windowSize.SetValue(250f);
        CameraJumper.TryShowWorld();
        for (int i = 0; i < 30; i++) yield return null;

        foreach (var _ in Preview(c, "capped-stack", emptyTile, 126, 896, 384, 126, 250f)) yield return null;
        foreach (var _ in Preview(c, "capped-regular", settlementTile, 250, 250, 0, 250, 250f)) yield return null;

        settings.unclampMapSize = true;
        world.info.initialMapSize = new IntVec3(254, 1, 254);
        foreach (var _ in Preview(c, "tall-stack", emptyTile, 254, 1792, 768, 254, 250f)) yield return null;
        foreach (var _ in Preview(c, "tall-regular", settlementTile, 254, 254, 0, 254, 250f)) yield return null;

        windowSize.SetValue(100f);
        foreach (var _ in Preview(c, "tall-stack-100", emptyTile, 254, 1792, 768, 254, 100f)) yield return null;
        windowSize.SetValue(800f);
        foreach (var _ in Preview(c, "tall-stack-800", emptyTile, 254, 1792, 768, 254, 800f)) yield return null;
        foreach (var _ in Preview(c, "tall-regular-800", settlementTile, 254, 254, 0, 254, 800f)) yield return null;
    }

    /// <summary>Select a world tile, wait for Map Preview to show it, then check what it shows.
    /// A stacked map is <paramref name="rows"/> rows drawn from <paramref name="firstRow"/>.</summary>
    private IEnumerable<object> Preview(Context c, string name, PlanetTile tile, int sizeX, int sizeZ,
        int firstRow, int rows, float windowSide)
    {
        // Map Preview keeps one window open and previews again when the selected tile changes.
        Find.WorldSelector.ClearSelection();
        AccessTools.Method(InterfaceType, "RefreshPreview").Invoke(null, null);
        for (int i = 0; i < 5; i++) yield return null;
        Find.WorldCameraDriver.JumpTo(tile);
        Find.WorldSelector.SelectedTile = tile;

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

        float drawnFirst = drawn.y * texture.height, drawnRows = drawn.height * texture.height;
        float drawnColumns = drawn.width * texture.width;
        c.Check(name + ": rows " + firstRow + " to " + (firstRow + rows - 1) + " are drawn",
            Mathf.Abs(drawnFirst - firstRow) < 0.01f && Mathf.Abs(drawnRows - rows) < 0.01f
                && Mathf.Abs(drawnColumns - sizeX) < 0.01f && drawn.x == 0f,
            new { drawnFirst, drawnRows, drawnColumns });
        c.Check(name + ": the window is a " + windowSide + " square",
            Mathf.Abs(box.width - windowSide) < 1f && Mathf.Abs(box.height - windowSide) < 1f,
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

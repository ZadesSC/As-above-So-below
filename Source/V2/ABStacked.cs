using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using HarmonyLib;
using LudeonTK;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// Stacked rendering of the floors below the viewed one.
    ///
    /// Each lower floor the view can see is drawn by vanilla itself (its section meshes and
    /// its per-frame drawing) at its own place on the map, into an off-screen image, by the
    /// mod's own render pass (<see cref="ABStackedWaylith"/>). The image
    /// holds that floor alone, lit by its own lighting overlay, on a clear of (0,0,0,0), so its
    /// alpha is the floor's coverage. On such a frame the game's own map pass draws the viewed
    /// floor the same way, into an image of the mod's, and the layers are then drawn onto the
    /// screen: the lower images, deepest first, and the viewed floor's on top
    /// (ABStackedView.cs). No floor's overlay touches another floor's pixels.
    /// </summary>
    [StaticConstructorOnStartup]
    public static partial class ABStacked
    {
        // A settings click can arrive between issuing the composite and capturing it.
        // Finish that frame before retiring its images and cached draws.
        public static bool On => ABGuard.On(ABGuard.Rendering) &&
            (ABMod.Settings?.RenderLowerFloors != false || (CompositeFrame >= 0 && CompositeFrame == Time.frameCount));

        internal static bool UseStackedTerrain => ABMod.Settings?.RenderLowerFloors != false && ABStackedWaylith.Check();

        /// <summary>Limits and default of the per-level dim (settings depthFalloffPerLevel).</summary>
        public const float MinFalloff = 0.60f, MaxFalloff = 1f, DefaultFalloff = 0.85f;

        /// <summary>Most haze per level (settings hazeBelow): past this a floor one level down
        /// is more fog than floor.</summary>
        public const float MaxHaze = 0.6f;

        /// <summary>The haze colour, a pale sky blue, premultiplied by the floor's coverage in
        /// AB_StackedLayer.</summary>
        private static readonly Vector4 HazeColour = new Vector4(0.72f, 0.78f, 0.86f, 1f);

        /// <summary>A per-level amount, <paramref name="perLevel"/>, compounded over
        /// <paramref name="levels"/> levels down the way the dim is: 1 - (1 - a)^k.</summary>
        private static float Compound(float perLevel, int levels)
        {
            return perLevel <= 0f ? 0f : 1f - Mathf.Pow(1f - Mathf.Clamp01(perLevel), levels);
        }

        /// <summary>The frame the layers were issued for, and what is behind them.</summary>
        public static int CompositeFrame = -1;
        public static Color CompositeBackground;

        /// <summary>Draw the drop shadow at upper-floor edges (SectionLayer_ABStackedShade).</summary>
        public static bool DropShadow = true;

        /// <summary>Set while a lower floor's draw calls are issued. The view rect patch
        /// returns <see cref="PassRect"/> meanwhile.</summary>
        internal static bool InBandPass;
        internal static CellRect PassRect;

        public static bool InPassNow => InBandPass;
        public static CellRect PassRectNow => PassRect;

        // Counters for tests and measurements.
        public static long LastPassTicks, TotalPassTicks, PassFrames, SectionTicks, DynamicTicks;
        public static int LastFloors, LastLowest = -1, OuterCaptureSkips, PassFailures;
        public static int SkyOverlayDraws;
        public static int ImagesMade, ImagesReleased;

        /// <summary>Frames an image may go unused before it is released.</summary>
        private const int KeepFrames = 2;

        public const string LayerShaderName = "AB_StackedLayer";
        public const string ViewShaderName = "AB_StackedView";
        public const string ShadeShaderName = "AB_StackedShade";
        public const string SolidShaderName = "AB_StackedSolid";
        public const string ClearCornerShaderName = "AB_ClearCorner";
        public const string OverhangMaskShaderName = "AB_OverhangMask";

        private static readonly Material[] layerMats = new Material[ABStackedWaylith.MaxFloors];
        private static readonly Material[] viewMats = new Material[ABStackedWaylith.MaxSlots];
        /// <summary>Each layer draw's texture, rectangle and tint, copied into the frame with the
        /// draw. Set on the shared material instead, a draw still waiting for the render thread
        /// would pick up the next frame's values.</summary>
        private static readonly MaterialPropertyBlock layerProps = new MaterialPropertyBlock();
        private static Material shadeMat;

        private static Material solidMat;

        /// <summary>The solid cells' coverage material (SectionLayer_ABStackedSolid).</summary>
        internal static Material SolidMat
        {
            get
            {
                if (solidMat == null)
                {
                    // The name tells the pipeline patch to give it the alpha-setting blend.
                    solidMat = new Material(DefDatabase<ShaderDef>.GetNamed(SolidShaderName).Shader) { name = ABStackedWaylith.SolidMaterialName };
                }
                return solidMat;
            }
        }

        /// <summary>The drop shadow's material (SectionLayer_ABStackedShade).</summary>
        internal static Material ShadeMat => shadeMat ?? (shadeMat =
            new Material(DefDatabase<ShaderDef>.GetNamed(ShadeShaderName).Shader) { name = "ABStackedShade" });

        /// <summary>One floor's image.</summary>
        public sealed class Image
        {
            public int band;
            public RenderTexture rt;
            /// <summary>The part drawn this frame, in 0..1 from the bottom left.</summary>
            public Vector4 drawn;
            public int width, height;
            public int lastUsed = -100;
            /// <summary>Frames in flight that use the image. Taken on the main thread when a
            /// frame is captured, dropped on the render thread when the frame retires.</summary>
            public int refs;
            internal bool usedSinceCapture;
            internal bool retired;
            /// <summary>The renderer's target and pass context for <see cref="rt"/>; set and
            /// read by <see cref="ABStackedWaylith"/> only.</summary>
            internal object target, offscreen;
        }

        private static readonly Image[] images = new Image[ABStackedWaylith.MaxFloors];
        private static readonly List<Image> retired = new List<Image>();
        private static readonly List<Image> usedSinceCapture = new List<Image>();
        private static Mesh quadMesh;
        private static Map lastMap;

        private static readonly AccessTools.FieldRef<MapDrawer, Section[,]> SectionsRef =
            AccessTools.FieldRefAccess<MapDrawer, Section[,]>("sections");

        private static Mesh Quad
        {
            get
            {
                if (quadMesh == null)
                {
                    Mesh m = new Mesh { name = "ABStackedQuad" };
                    m.vertices = new[]
                    {
                        new Vector3(-0.5f, 0f, -0.5f), new Vector3(-0.5f, 0f, 0.5f),
                        new Vector3(0.5f, 0f, 0.5f), new Vector3(0.5f, 0f, -0.5f),
                    };
                    m.uv = new[] { new Vector2(0f, 0f), new Vector2(0f, 1f), new Vector2(1f, 1f), new Vector2(1f, 0f) };
                    m.triangles = new[] { 0, 1, 2, 0, 2, 3 };
                    m.RecalculateBounds();
                    quadMesh = m;
                }
                return quadMesh;
            }
        }

        /// <summary>Brightness per level down: a floor k levels below the viewed one is drawn
        /// at this to the power k.</summary>
        public static float TintPerLevel
        {
            get
            {
                ABSettings s = ABMod.Settings;
                if (s == null || !s.depthFalloff)
                {
                    return 1f;
                }
                return Mathf.Clamp(s.depthFalloffPerLevel, MinFalloff, MaxFalloff);
            }
        }

        /// <summary>The image for <paramref name="band"/> at the current screen size. An
        /// image of another size is retired and a new one made.</summary>
        private static Image ImageFor(int band)
        {
            int w = Mathf.Max(16, Screen.width);
            int h = Mathf.Max(16, Screen.height);
            Image img = images[band];
            if (img != null && !img.retired && img.width == w && img.height == h)
            {
                return img;
            }
            if (img != null && !img.retired)
            {
                Retire(img);
            }
            img = new Image { band = band, width = w, height = h };
            img.rt = new RenderTexture(w, h, 24, RenderTextureFormat.ARGB32)
            {
                name = "ABStacked" + band,
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
            };
            img.rt.Create();
            images[band] = img;
            ImagesMade++;
            return img;
        }

        private static void Retire(Image img)
        {
            img.retired = true;
            retired.Add(img);
            if (images[img.band] == img)
            {
                images[img.band] = null;
            }
        }

        private static void MarkUsed(Image img)
        {
            img.lastUsed = Time.frameCount;
            if (!img.usedSinceCapture)
            {
                img.usedSinceCapture = true;
                usedSinceCapture.Add(img);
            }
        }

        /// <summary>Main thread, when a frame is captured: every image drawn or drawn into
        /// since the last capture gets a reference the frame holds until it retires.</summary>
        internal static void TakeRefs(List<Image> into)
        {
            for (int i = 0; i < usedSinceCapture.Count; i++)
            {
                Image img = usedSinceCapture[i];
                Interlocked.Increment(ref img.refs);
                img.usedSinceCapture = false;
                into.Add(img);
            }
            usedSinceCapture.Clear();
        }

        /// <summary>Render thread, when a frame that used the image retires.</summary>
        internal static void ReleaseRef(Image img)
        {
            Interlocked.Decrement(ref img.refs);
        }

        internal static void NotePassFailure()
        {
            PassFailures++;
        }

        internal static void NoteCaptureException(Exception failure, bool view)
        {
            PassFailures++;
            ref int streak = ref (view ? ref failedViewCaptures : ref failedLowerCaptures);
            string context = view ? "building stacked view layers" : "building lower floor passes";
            ABStackedWaylith.LastError = ABGuard.ExceptionText(failure);
            if (++streak >= MaxFailedIssues)
            {
                ABGuard.Disable(ABGuard.Rendering, failure, context);
                return;
            }
            Log.ErrorOnce(ABLog.Tag + " stacked rendering: " + context + " failed: "
                + ABStackedWaylith.LastError, view ? 0x5ab57ad : 0x5ab57ac);
        }

        internal static void NoteCaptureSuccess(bool view)
        {
            if (view) failedViewCaptures = 0;
            else failedLowerCaptures = 0;
        }

        [ABGameReset]
        private static void ResetFailures()
        {
            failedIssues = failedSetups = failedLowerCaptures = failedViewCaptures = 0;
            nextFailureLog = 0;
            suppressedFailures = 0;
        }

        internal static void RenderingRearmed()
        {
            ResetFailures();
            RefreshLayers();
        }

        internal static void RefreshLayers()
        {
            ABStackedWaylith.DropKept("stacked rendering changed");
            if (Find.Maps == null)
                return;

            // Dirties every section, including the shade apron across each section edge.
            foreach (Map map in Find.Maps)
                if (!map.Disposed && ABBands.CompOf(map)?.Banded == true)
                    map.mapDrawer.WholeMapChanged((ulong)MapMeshFlagDefOf.Terrain);
        }

        /// <summary>Main thread, once a frame before it is captured: retires images that are
        /// no longer drawn (planet view, nothing open in view, another map, rendering off) and
        /// releases retired ones once no frame in flight uses them.</summary>
        internal static void Maintain()
        {
            Map map = Find.CurrentMap;
            bool drop = !On || map != lastMap;
            ABStackedWaylith.ObserveSkips(!drop && map != null && !map.Disposed && WorldRendererUtility.DrawingMap);
            if (map != lastMap)
            {
                ABStackedWaylith.DropKept("map");
                // The reach masks, the sun-shadow rect and the section extents name the map they were made for; let go
                // of it (a game start or load, the main menu, another map).
                ABStackedReach.Forget(null);
                Patch_SunShadows_ABStackedRect.Forget();
                ABStackedCull.Forget();
            }
            lastMap = map;
            if (!On)
            {
                // Nothing was drawn this frame, so nothing recorded is waiting for the capture.
                ABStackedWaylith.DropKeptNow("rendering off");
            }
            int frame = Time.frameCount;
            for (int i = 0; i < images.Length; i++)
            {
                Image img = images[i];
                if (img != null && (drop || frame - img.lastUsed > KeepFrames))
                {
                    Retire(img);
                }
            }
            for (int i = retired.Count - 1; i >= 0; i--)
            {
                Image img = retired[i];
                if (img.usedSinceCapture || Volatile.Read(ref img.refs) > 0)
                {
                    continue;
                }
                retired.RemoveAt(i);
                ABStackedWaylith.Forget(img);
                if (img.rt != null)
                {
                    img.rt.Release();
                    UnityEngine.Object.Destroy(img.rt);
                    img.rt = null;
                }
                ImagesReleased++;
            }
            ABStackedWaylith.Idle(map);
        }

        /// <summary>Settings were saved: anything kept from earlier frames is dropped.</summary>
        public static void Invalidate()
        {
            ABStackedWaylith.DropKept("settings");
        }

        /// <summary>For tests: the image of <paramref name="band"/>, or null.</summary>
        public static RenderTexture ImageOf(int band) => band >= 0 && band < images.Length ? images[band]?.rt : null;

        /// <summary>Images alive now, for tests.</summary>
        public static int LiveImages
        {
            get
            {
                int n = retired.Count;
                for (int i = 0; i < images.Length; i++)
                {
                    if (images[i] != null)
                    {
                        n++;
                    }
                }
                return n;
            }
        }

        private static void ResetStats()
        {
            LastFloors = 0;
            LastLowest = -1;
            LastPassTicks = 0;
        }

        internal static bool DrawingLower { get; private set; }
        private static int failedIssues, failedSetups, failedLowerCaptures, failedViewCaptures;
        private const int MaxFailedIssues = 3;
        private static double nextFailureLog;
        private static int suppressedFailures;

        /// <summary>Issues the lower floors' draw calls and draws the image of the floor right
        /// below the view. Called once a frame after the viewed floor's own dynamic drawing.</summary>
        internal static void DrawLowerFloors(Map map)
        {
            // Calls that are not the frame's own drawing (another map, a pass in progress)
            // return before touching this frame's requests or stats.
            if (DrawingLower || InBandPass || map == null || map != Find.CurrentMap || !WorldRendererUtility.DrawingMap)
            {
                return;
            }
            ABBandMap bands = ABBands.CompOf(map);
            Camera main = Find.Camera;
            CameraDriver driver = Find.CameraDriver;
            if (!On || bands == null || !bands.Banded || main == null || driver == null)
            {
                ResetStats();
                return;
            }
            try
            {
                if (!ABStackedWaylith.Ensure())
                {
                    // No other way to draw them is tried: the floors below stay blank.
                    ResetStats();
                    ABStackedWaylith.TellPlayer();
                    return;
                }
                if (ABStackedWaylith.OuterCaptureOpen)
                {
                    // Another caller (Progress Renderer's export) is capturing this drawing for
                    // its own image. Its capture and this frame's requests and stats are left
                    // alone. Progress Renderer can compose after its collection closes.
                    OuterCaptureSkips++;
                    return;
                }
            }
            catch (Exception e)
            {
                // The renderer side could not even load: the floors below stay blank.
                ResetStats();
                Log.ErrorOnce(ABLog.Tag + " Stacked rendering cannot run on this game build's renderer. Lower floors will not be drawn. " + ABGuard.ExceptionText(e), 762195991);
                return;
            }
            // Planning, section regeneration and the composite can all call mod code.
            // Only the actual floor draw changes what CurrentViewRect returns.
            bool wasHidden = ABStackedUiLayers.Hidden;
            DrawingLower = true;
            try
            {
                ABStackedWaylith.ClearIssuedCommands();
                ResetIssue();
                ABStackedCull.DynamicFaulted = false;
                IssueFloors(map, bands, main, driver);
                failedIssues = 0;
            }
            catch (Exception e)
            {
                ResetIssue();
                bool restored = ABStackedWaylith.AbortIssue() && ABStackedUiLayers.Hidden == wasHidden;
                if (!wasHidden && ABStackedUiLayers.Hidden)
                {
                    // The first restore was interrupted. Try the saved snapshot once
                    // more for the player's UI, but still stop lower draws.
                    try { ABStackedUiLayers.Restore(); }
                    catch (Exception retry) { e = new AggregateException(e, retry); }
                }
                NoteIssueFailure(e, restored, e is ViewSetupException);
            }
            finally
            {
                DrawingLower = false;
            }
        }

        private sealed class ViewSetupException : Exception
        {
            public ViewSetupException() : base(ABStackedWaylith.LastError ?? "Viewed targets unavailable") { }
        }

        // A frame without a composite says nothing about setup recovery.
        internal static void ViewReady() => failedSetups = 0;
        internal static void PublicViewFailed() => NoteIssueFailure(new ViewSetupException(), true, true);

        private static void NoteIssueFailure(Exception e, bool restored, bool setup)
        {
            NotePassFailure();
            if (restored && setup && ABStackedWaylith.RestartRequired) return;
            // Keep the latest cause even during the warning cooldown. An exception
            // object may reference a map through a mod's fields or Exception.Data.
            ABStackedWaylith.LastError = ABGuard.ExceptionText(e);
            ref int streak = ref (setup ? ref failedSetups : ref failedIssues);
            if (!restored || (!setup && ABStackedCull.DynamicFaulted) || ++streak >= MaxFailedIssues)
            {
                streak = 0;
                ABGuard.Disable(ABGuard.Rendering, e, !restored ? "restoring lower draw state"
                    : setup ? "preparing viewed floor images" : ABStackedCull.DynamicFaulted ? "unsafe dynamic draw" : "repeated lower draw failures");
                return;
            }
            double now = Time.realtimeSinceStartupAsDouble;
            if (now >= nextFailureLog)
            {
                nextFailureLog = now + 30;
                try
                {
                    Log.Warning(ABLog.Tag + " Skipped lower floors on frame " + Time.frameCount
                        + " (" + suppressedFailures + " earlier warnings suppressed). " + ABGuard.ExceptionText(e, messageOnly: true));
                }
                catch
                {
                    // A warning hook must not turn a skipped frame into another failure.
                }
                suppressedFailures = 0;
            }
            else
            {
                suppressedFailures++;
            }
        }

        private static void ResetIssue()
        {
            ResetStats();
            ABStackedWaylith.Requests.Clear();
            ABStackedWaylith.RequestFrame = CompositeFrame = -1;
        }

        internal static float ClearCornerShade =>
            DropShadow && DebugViewSettings.drawShadows ? SectionLayer_ABStackedShade.ShadowStrength : 0f;

        private static void IssueFloors(Map map, ABBandMap bands, Camera main, CameraDriver driver)
        {
            int viewBand = ABBandView.RenderBand(map);
            if (viewBand <= 0 || viewBand >= ABStackedWaylith.MaxFloors || !bands.AnyUnfoggedBelow(viewBand))
            {
                return;
            }
            CellRect view = driver.CurrentViewRect;
            long start = Stopwatch.GetTimestamp();
            int lowest = ABStackedReach.Compute(map, bands, viewBand, view);
            if (lowest >= viewBand)
            {
                LastPassTicks = Stopwatch.GetTimestamp() - start;
                TotalPassTicks += LastPassTicks;
                return;
            }
            SectionLayer_ABMountainCap.SetClearShade(ClearCornerShade);
            int slot = bands.Slot;
            Vector3 camPos = main.transform.position;
            float halfH = main.orthographicSize;
            float halfW = halfH * main.aspect;
            ABStackedWaylith.SnapView(main);
            Color background = map.skyManager.CurSky.colors.sky * new Color(0.13f, 0.13f, 0.13f, 1f);
            background.a = 1f;
            float tint = TintPerLevel;
            // The whole-map plane carries map-wide overlays that belong to the view.
            ABStackedWaylith.ViewOnly(MeshPool.wholeMapPlane);
            // The composite draws the backdrop once, behind every floor image.
            var debris = ABOrbitalDebrisBands.VisibleLayer(map);
            if (debris != null)
            {
                foreach (var subMesh in debris.subMeshes)
                {
                    ABStackedWaylith.ViewOnly(subMesh.mesh);
                }
            }
            ABStackedWaylith.BeginFrame(map);
            try
            {
                // Placement tools' link lines (GenDraw's meta overlay line).
                ABStackedWaylith.ViewOnly(ABFloorNoBuildMats.Line);
                ABStackedCull.BeginFrame(map, bands, lowest, viewBand, view);
                for (int b = lowest; b < viewBand; b++)
                {
                    int dz = (b - viewBand) * slot;
                    Image img = ImageFor(b);
                    // The reached cells and one more, for edge fades. Things are drawn from
                    // further out, so large sprites don't pop at the crop's edge.
                    CellRect reach = ABStackedReach.Rect[b].ExpandedBy(1);
                    float u0 = Mathf.Clamp01((reach.minX - (camPos.x - halfW)) / (2f * halfW));
                    float u1 = Mathf.Clamp01((reach.maxX + 1 - (camPos.x - halfW)) / (2f * halfW));
                    float v0 = Mathf.Clamp01((reach.minZ - (camPos.z + dz - halfH)) / (2f * halfH));
                    float v1 = Mathf.Clamp01((reach.maxZ + 1 - (camPos.z + dz - halfH)) / (2f * halfH));
                    CellRect r = reach.ExpandedBy(4).ClipInsideRect(ABStackedCull.CameraRect(b));
                    CellRect drawn = PlanSections(map, bands, b, r);
                    DrawFloor(map, b, r, drawn);
                    MarkUsed(img);
                    img.drawn = new Vector4(u0, v0, u1, v1);
                    ABStackedWaylith.Requests.Add(new ABStackedRequest
                    {
                        band = b,
                        dz = dz,
                        image = img,
                        // Transparent black: what the floor draws is premultiplied by its coverage.
                        clear = Color.clear,
                        minX = r.minX - 2f, maxX = r.maxX + 3f, minZ = r.minZ - 2f, maxZ = r.maxZ + 3f,
                        u0 = u0, v0 = v0, u1 = u1, v1 = v1,
                    });
                    LastFloors++;
                }
                ABStackedWaylith.RequestFrame = Time.frameCount;
                LastLowest = lowest;
                if (!DrawComposite(viewBand, lowest, tint, background, camPos, halfW, halfH))
                {
                    ResetIssue();
                    if (!ABStackedWaylith.AbortIssue())
                        throw new InvalidOperationException("cancelled lower draw still owns a capture");
                    return;
                }
            }
            finally
            {
                // Nothing of this frame's sections and things is held past it.
                plan.Clear();
                ABStackedCull.EndFrame();
            }
            LastPassTicks = Stopwatch.GetTimestamp() - start;
            TotalPassTicks += LastPassTicks;
            PassFrames++;
        }

        private static void DrawFloor(Map map, int band, CellRect area, CellRect drawn)
        {
            CellRect previous = PassRect;
            bool hidden = ABStackedUiLayers.Hidden;
            Exception failure = null;
            PassRect = area;
            InBandPass = true;
            try
            {
                ABStackedUiLayers.Hide();
                ABStackedWaylith.BeginIssuedFloor(band);
                long t1 = Stopwatch.GetTimestamp();
                DrawSections(band, drawn);
                long t2 = Stopwatch.GetTimestamp();
                SectionTicks += t2 - t1;
                ABStackedWaylith.BeginDynamic(band);
                // Vanilla rechecks the nominal bounds. An offset sprite can reach the
                // opening even when its root lies outside the section crop.
                PassRect = ABStackedCull.CameraRect(band);
                ABStackedCull.DrawThings(map, band);
                DynamicTicks += Stopwatch.GetTimestamp() - t2;
            }
            catch (Exception e)
            {
                failure = e;
            }
            finally
            {
                InBandPass = false;
                PassRect = previous;
                FinishCapture(failure, restoreUi: !hidden);
            }
        }

        // Run each cleanup even after an earlier failure. Keep the cause if cleanup also fails.
        private static void FinishCapture(Exception failure, bool restoreUi)
        {
            try
            {
                ABStackedWaylith.EndIssuedCapture();
            }
            catch (Exception e)
            {
                failure = failure == null ? e : new AggregateException(failure, e);
            }
            if (restoreUi)
            {
                try
                {
                    ABStackedUiLayers.Restore();
                }
                catch (Exception e)
                {
                    failure = failure == null ? e : new AggregateException(failure, e);
                }
            }
            if (failure != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
            }
        }

        private struct PlannedSection
        {
            public Section section;
            public int index;
            public bool whole;
        }

        private static readonly List<PlannedSection> plan = new List<PlannedSection>(64);
        private static int planCount;

        /// <summary>MapDrawer.DrawMapMesh's section loop for one floor's area, decided before the
        /// UI gates are hidden: which sections are drawn and how (<see cref="ABStackedCull.Decide"/>).
        /// A dirty section that is drawn, whole or for its shadows, is rebuilt here with the real
        /// gates (<see cref="ABStackedUiLayers.RegenerateIfDirty"/>), so the drawing can't rebuild
        /// it behind hidden ones. Each section is numbered by its place in the band, which fixes its
        /// draws' order (ABStackedKeep). Returns the rect the sections are drawn for.</summary>
        private static CellRect PlanSections(Map map, ABBandMap bands, int band, CellRect area)
        {
            plan.Clear();
            Section[,] sections = SectionsRef(map.mapDrawer);
            CellRect view = area.ExpandedBy(1).ClipInsideMap(map);
            if (sections == null)
            {
                return view;
            }
            bool regenerate = ABStackedUiLayers.On;
            int nx = sections.GetLength(0), nz = sections.GetLength(1);
            // Sections a row outside the area for their dynamic layers: sun shadows reach in.
            int z0 = Mathf.Max(0, view.minZ / Section.Size - 1), z1 = Mathf.Min(nz - 1, view.maxZ / Section.Size + 1);
            int x0 = Mathf.Max(0, view.minX / Section.Size - 1), x1 = Mathf.Min(nx - 1, view.maxX / Section.Size + 1);
            CellRect bandRect = bands.RectOfBand(band);
            int zBase = Mathf.Max(0, (bandRect.minZ - 1) / Section.Size - 1);
            int rows = Mathf.Min(nz - 1, (bandRect.maxZ + 1) / Section.Size + 1) - zBase + 1;
            planCount = nx * Mathf.Max(1, rows);
            for (int x = x0; x <= x1; x++)
            {
                for (int z = z0; z <= z1; z++)
                {
                    Section section = sections[x, z];
                    if (section == null)
                    {
                        continue;
                    }
                    ABStackedCull.SectionDraw how = ABStackedCull.Decide(section, band, view);
                    if (how == ABStackedCull.SectionDraw.None)
                    {
                        continue;
                    }
                    // Drawn for its shadows only, a section isn't rebuilt by the drawing either.
                    if (regenerate)
                    {
                        ABStackedUiLayers.RegenerateIfDirty(section);
                    }
                    plan.Add(new PlannedSection { section = section, index = x * rows + (z - zBase), whole = how == ABStackedCull.SectionDraw.Whole });
                }
            }
            return view;
        }

        /// <summary>Draws the sections <see cref="PlanSections"/> chose. The map-wide layers are
        /// drawn once, by the viewed floor's own call.</summary>
        private static void DrawSections(int band, CellRect view)
        {
            for (int i = 0; i < plan.Count; i++)
            {
                PlannedSection p = plan[i];
                ABStackedWaylith.DrawSection(p.section, band, p.index, planCount, p.whole, view);
            }
        }

        private static void DrawLayer(int n, Matrix4x4 m, RenderTexture image, Vector4 rect, float tint, int levels)
        {
            ABSettings s = ABMod.Settings;
            Material mat = layerMats[n];
            if (mat == null)
            {
                mat = layerMats[n] = new Material(DefDatabase<ShaderDef>.GetNamed(LayerShaderName).Shader) { name = "ABStackedLayer" + n };
                mat.renderQueue = ABStackedWaylith.LayerQueue + n;
                // Only a default: each draw brings its own (layerProps).
                mat.SetTexture("_MainTex", BaseContent.ClearTex);
            }
            layerProps.Clear();
            layerProps.SetTexture("_MainTex", image);
            layerProps.SetVector("_Rect", rect);
            layerProps.SetFloat("_Tint", tint);
            layerProps.SetVector("_HazeColor", HazeColour);
            layerProps.SetFloat("_Haze", Compound(Mathf.Min(s?.hazeBelow ?? 0f, MaxHaze), levels));
            layerProps.SetFloat("_Drain", Compound(s?.drainBelow ?? 0f, levels));
            Graphics.DrawMesh(Quad, m, mat, 0, null, 0, layerProps);
        }

        /// <summary>The layers, for the view feature: one quad per lower floor, deepest first,
        /// then one per frame slot for the viewed floor's image (the view feature draws the one
        /// for the slot the frame is recorded in). The lower quads cover the view the images
        /// were drawn from; the viewed floor's quads are three views wide and read their image
        /// by screen position.</summary>
        private static bool DrawComposite(int viewBand, int lowest, float tint, Color background, Vector3 camPos, float halfW, float halfH)
        {
            Exception failure = null;
            try
            {
                if (!ABStackedWaylith.BeginIssuedComposite(out bool setupFailed))
                {
                    if (setupFailed) throw new ViewSetupException();
                    return false;
                }
                // Below everything, so a camera zoomed in closer than vanilla allows (its height drops
                // with the zoom) never clips the quads. They draw in queue order with no depth test.
                const float y = -0.05f;
                Matrix4x4 m = Matrix4x4.TRS(new Vector3(camPos.x, y, camPos.z), Quaternion.identity, new Vector3(halfW * 2f, 1f, halfH * 2f));
                int n = 0;
                for (int band = Mathf.Max(0, lowest); band < viewBand; band++)
                {
                    Image img = images[band];
                    if (img?.rt == null || n >= layerMats.Length)
                    {
                        continue;
                    }
                    DrawLayer(n++, m, img.rt, img.drawn, Mathf.Pow(tint, viewBand - band), viewBand - band);
                    MarkUsed(img);
                }
                Matrix4x4 wide = Matrix4x4.TRS(new Vector3(camPos.x, y, camPos.z), Quaternion.identity, new Vector3(halfW * 6f, 1f, halfH * 6f));
                for (int slot = 0; slot < ABStackedWaylith.ViewSlots; slot++)
                {
                    Material mat = viewMats[slot];
                    if (mat == null)
                    {
                        mat = viewMats[slot] = new Material(DefDatabase<ShaderDef>.GetNamed(ViewShaderName).Shader) { name = "ABStackedView" + slot };
                        mat.renderQueue = ABStackedWaylith.ViewQueue + slot;
                        mat.SetFloat("_Slot", slot);
                    }
                    Graphics.DrawMesh(Quad, wide, mat, 0);
                }
            }
            catch (Exception e)
            {
                failure = e;
            }
            finally
            {
                FinishCapture(failure, restoreUi: false);
            }
            CompositeBackground = background;
            CompositeFrame = Time.frameCount;
            return true;
        }

        public static string Report()
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("stacked on=").Append(On).Append(" installed=").Append(ABStackedWaylith.Installed)
                .Append(" restartRequired=").Append(ABStackedWaylith.RestartRequired)
                .Append(" setupFailures=").Append(failedSetups).Append(" failures=").Append(PassFailures).Append(" consecutive=").Append(failedIssues)
                .Append(" lowerSkips=").Append(ABStackedWaylith.Skipped).Append(" lastLower=").Append(ABStackedWaylith.LastSkip)
                .Append(" viewSkips=").Append(ABStackedWaylith.ViewSkips).Append(" lastView=").Append(ABStackedWaylith.LastViewSkip)
                .Append(" recordSkips=").Append(Volatile.Read(ref ABStackedWaylith.RecordSkips)).Append(" lastRecord=").Append(ABStackedWaylith.LastRecordSkip)
                .Append(" floors=").Append(LastFloors).Append(" lowest=").Append(LastLowest)
                .Append(" passMs=").Append((LastPassTicks * 1000.0 / Stopwatch.Frequency).ToString("F3"))
                .Append(" images=").Append(LiveImages).Append(" made=").Append(ImagesMade).Append(" released=").Append(ImagesReleased)
                .Append(" keep=").Append(ABStackedWaylith.Keep).Append(ABStackedWaylith.KeepOff.Length > 0 ? " (" + ABStackedWaylith.KeepOff + ")" : "")
                .Append(" keptSections=").Append(ABStackedWaylith.KeptSections).Append(" liveSections=").Append(ABStackedWaylith.LiveSections)
                .Append(" entries=").Append(ABStackedWaylith.KeptEntries).Append(" keptItems=").Append(ABStackedWaylith.KeptItems)
                .Append(" keptUsed=").Append(ABStackedWaylith.KeptUsed).Append(" sets=").Append(Volatile.Read(ref ABStackedWaylith.KeptSetsAlive))
                .Append(" records=").Append(ABStackedWaylith.KeptRecords).Append(" remakes=").Append(ABStackedWaylith.KeptRemakes)
                .Append(" overflows=").Append(ABStackedWaylith.KeptOverflows).Append(" drops=").Append(ABStackedWaylith.KeptDrops);
            for (int i = 0; i < images.Length; i++)
            {
                Image img = images[i];
                if (img?.rt != null)
                {
                    sb.Append(" [").Append(i).Append(": ").Append(img.width).Append('x').Append(img.height)
                        .Append(" refs=").Append(Volatile.Read(ref img.refs)).Append(']');
                }
            }
            if (!string.IsNullOrEmpty(ABStackedWaylith.LastError))
            {
                sb.Append(" lastError=").Append(ABStackedWaylith.LastError);
            }
            return sb.ToString();
        }
    }

    /// <summary>Draws the lower floors after the viewed floor's dynamic things.</summary>
    [HarmonyPatch(typeof(DynamicDrawManager), nameof(DynamicDrawManager.DrawDynamicThings))]
    public static class Patch_DynamicDrawManager_ABStacked
    {
        private static AccessTools.FieldRef<DynamicDrawManager, Map> MapRef;

        private static void Prepare() => MapRef = AccessTools.FieldRefAccess<DynamicDrawManager, Map>("map");

        [HarmonyPriority(Priority.Last)]
        private static void Postfix(DynamicDrawManager __instance)
        {
            if (!ABStacked.InBandPass)
            {
                ABStacked.DrawLowerFloors(MapRef(__instance));
            }
        }
    }

    /// <summary>Vanilla keeps one sun-shadow view rect per frame, for whichever rect asked
    /// first. Each lower floor's pass asks with its own rect, so the kept one is dropped
    /// whenever the map or the rect asked with changes.</summary>
    [HarmonyPatch]
    public static class Patch_SunShadows_ABStackedRect
    {
        private static readonly Type Layer = AccessTools.TypeByName("Verse.SectionLayer_SunShadows");
        private static AccessTools.FieldRef<int> FrameRef;

        // Keep the teardown path usable even if Harmony cannot prepare this patch.
        private static void Prepare() => FrameRef = AccessTools.StaticFieldRefAccess<int>(AccessTools.Field(Layer, "frame"));

        private static Map lastMap;
        private static CellRect lastRect;

        private static System.Reflection.MethodBase TargetMethod()
        {
            return AccessTools.Method(Layer, "GetSunShadowsViewRect");
        }

        /// <summary>Lets go of the map; the next pass asks again.</summary>
        internal static void Forget(Map removed = null)
        {
            if (removed != null && !ReferenceEquals(removed, lastMap))
                return;
            lastMap = null;
            lastRect = default;
        }

        private static void Prefix(Map map, CellRect rect)
        {
            if (map != lastMap || rect != lastRect)
            {
                lastMap = map;
                lastRect = rect;
                FrameRef() = -1;
            }
        }
    }

    /// <summary>Keeps the reach masks in step with terrain, one cell at a time, and dirties
    /// the drop shadow and overhangs of other sections a changed cell can reach.</summary>
    [HarmonyPatch(typeof(TerrainGrid), "DoTerrainChangedEffects")]
    public static class Patch_TerrainGrid_ABStackedCell
    {
        private static void Postfix(Map ___map, IntVec3 c)
        {
            ABStackedReach.CellChanged(___map, c);
            if (ABStacked.On && Current.ProgramState == ProgramState.Playing)
            {
                SectionLayer_ABStackedShade.DirtyAround(___map, c);
                SectionLayer_ABOverhang.TerrainChanged(___map, c);
            }
        }
    }

    /// <summary>Gravship landings rewrite terrain without the per-cell funnel.</summary>
    [HarmonyPatch(typeof(TerrainGrid), nameof(TerrainGrid.RemoveGravshipTerrainUnsafe))]
    public static class Patch_TerrainGrid_ABStackedGravship
    {
        private static void Postfix(Map ___map)
        {
            ABStackedReach.Forget(___map);
        }
    }
}

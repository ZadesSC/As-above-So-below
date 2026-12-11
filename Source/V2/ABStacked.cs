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
    public static class ABStacked
    {
        /// <summary>False once a rendering failure has switched the mod's rendering off
        /// (ABGuard.Rendering).</summary>
        public static bool On => ABGuard.On(ABGuard.Rendering);

        /// <summary>Limits and default of the per-level dim (settings depthFalloffPerLevel).</summary>
        public const float MinFalloff = 0.60f, MaxFalloff = 1f, DefaultFalloff = 0.85f;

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

        /// <summary>Spike switches. CullHidden: sections and dynamic things no opening shows are
        /// skipped (option 1). BandLists: each lower pass hands DrawDynamicThings only its own
        /// floor's things instead of the whole map's.</summary>
        public static bool CullHidden, BandLists;

        /// <summary>Spike switch (option 3): a lower floor whose view, sections and drawn things
        /// are unchanged since last frame is not drawn again; last frame's list is built again.</summary>
        public static bool Reuse;

        public static int ReusedFloors, RedrawnFloors;

        /// <summary>Spike: bands reused and redrawn in the last pass (bit per band).</summary>
        public static int FrameReused, FrameRedrawn, FrameOf;
        public static readonly int[] RedrawWhy = new int[9];

        private struct FloorState
        {
            public bool valid;
            public CellRect rect;
            public int dz, viewBand, changes, generation, ticks, things, thingHash;
            public Vector3 cam;
            public float size;
        }

        private static readonly FloorState[] floorStates = new FloorState[32];

        /// <summary>Spike margins, in cells, around reached cells: a section within SectionNear is
        /// drawn whole, within SectionShadow only its dynamic layers (sun shadows reach in); a
        /// thing is drawn if its draw rect is within ThingNear.</summary>
        public static int SectionNear = 2, SectionShadow = 6, ThingNear = 2;

        public static int CulledSections, ShadowOnlySections, CulledThings;

        private static readonly List<Thing>[] bandThings = new List<Thing>[32];
        private static readonly CellRect[] passRects = new CellRect[32];
        private static AccessTools.FieldRef<DynamicDrawManager, List<Thing>> drawThingsRef;

        /// <summary>Spike counters: section and dynamic ticks per depth below the view (1 = the
        /// floor right below).</summary>
        public static readonly long[] FloorSectionTicks = new long[32], FloorDynamicTicks = new long[32];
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

        /// <summary>Main thread, once a frame before it is captured: retires images that are
        /// no longer drawn (planet view, nothing open in view, another map, rendering off) and
        /// releases retired ones once no frame in flight uses them.</summary>
        internal static void Maintain()
        {
            Map map = Find.CurrentMap;
            bool drop = !On || map != lastMap;
            if (map != lastMap)
            {
                ABStackedWaylith.DropKept("map");
                // The reach masks and the sun-shadow rect name the map they were made for; let go
                // of it (a game start or load, the main menu, another map).
                ABStackedReach.Forget(null);
                Patch_SunShadows_ABStackedRect.Forget();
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

        /// <summary>Issues the lower floors' draw calls and draws the image of the floor right
        /// below the view. Called once a frame after the viewed floor's own dynamic drawing.</summary>
        internal static void DrawLowerFloors(Map map)
        {
            // Calls that are not the frame's own drawing (another map, a pass in progress)
            // return before touching this frame's requests or stats.
            if (InBandPass || map == null || map != Find.CurrentMap || !WorldRendererUtility.DrawingMap)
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
                    // alone; the export shows the viewed floor.
                    OuterCaptureSkips++;
                    return;
                }
            }
            catch (Exception e)
            {
                // The renderer side could not even load: the floors below stay blank.
                ResetStats();
                Log.ErrorOnce(ABLog.Tag + " Stacked rendering cannot run on this game build's renderer. Lower floors will not be drawn. " + e, 762195991);
                return;
            }
            ResetStats();
            ABStackedWaylith.Requests.Clear();
            int viewBand = ABBandView.RenderBand(map);
            if (viewBand <= 0 || viewBand >= ABStackedWaylith.MaxFloors || !bands.AnyUnfoggedBelow(viewBand))
            {
                return;
            }
            CellRect view = driver.CurrentViewRect;
            int lowest = ABStackedReach.Compute(map, bands, viewBand, view);
            if (lowest >= viewBand)
            {
                return;
            }
            long start = Stopwatch.GetTimestamp();
            SectionLayer_ABMountainCap.SetClearShade(DropShadow && DebugViewSettings.drawShadows ? SectionLayer_ABStackedShade.ShadowStrength : 0f);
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
            ABStackedWaylith.BeginFrame(map);
            try
            {
                // Placement tools' link lines (GenDraw's meta overlay line).
                ABStackedWaylith.ViewOnly(ABFloorNoBuildMats.Line);
                for (int b = lowest; b < viewBand; b++)
                {
                    int dz = (b - viewBand) * slot;
                    Image img = ImageFor(b);
                    CellRect r = new CellRect(view.minX, view.minZ + dz, view.Width, view.Height);
                    r.ClipInsideRect(bands.RectOfBand(b));
                    // The reached cells and one more, for edge fades. Things are drawn from
                    // further out, so large sprites don't pop at the crop's edge.
                    CellRect reach = ABStackedReach.Rect[b].ExpandedBy(1);
                    float u0 = Mathf.Clamp01((reach.minX - (camPos.x - halfW)) / (2f * halfW));
                    float u1 = Mathf.Clamp01((reach.maxX + 1 - (camPos.x - halfW)) / (2f * halfW));
                    float v0 = Mathf.Clamp01((reach.minZ - (camPos.z + dz - halfH)) / (2f * halfH));
                    float v1 = Mathf.Clamp01((reach.maxZ + 1 - (camPos.z + dz - halfH)) / (2f * halfH));
                    CellRect wide = reach.ExpandedBy(4);
                    wide.ClipInsideRect(r);
                    r = wide;
                    PassRect = r;
                    passRects[b] = r;
                    if (b == lowest)
                    {
                        FrameReused = FrameRedrawn = 0;
                        FrameOf = Time.frameCount;
                    }
                    if ((BandLists || Reuse) && b == lowest)
                    {
                        BucketThings(map, bands, lowest, viewBand, view);
                    }
                    if (Reuse && TryReuse(map, b, r, dz, viewBand, camPos, halfH))
                    {
                        MarkUsed(img);
                        img.drawn = new Vector4(u0, v0, u1, v1);
                        ABStackedWaylith.Requests.Add(new ABStackedRequest
                        {
                            band = b,
                            dz = dz,
                            image = img,
                            clear = Color.clear,
                            minX = r.minX - 2f, maxX = r.maxX + 3f, minZ = r.minZ - 2f, maxZ = r.maxZ + 3f,
                            u0 = u0, v0 = v0, u1 = u1, v1 = v1,
                        });
                        LastFloors++;
                        continue;
                    }
                    RegenerateDirty(map, r);
                    InBandPass = true;
                    // UI section layers stay out of the lower floors' images (#169).
                    ABStackedUiLayers.Hide();
                    ABStackedWaylith.BeginFloor(b);
                    try
                    {
                        long t1 = Stopwatch.GetTimestamp();
                        DrawSections(map, bands, b, r);
                        long t2 = Stopwatch.GetTimestamp();
                        SectionTicks += t2 - t1;
                        FloorSectionTicks[viewBand - b] += t2 - t1;
                        ABStackedWaylith.BeginDynamic(b);
                        if (BandLists && drawThingsRef != null)
                        {
                            List<Thing> all = drawThingsRef(map.dynamicDrawManager);
                            drawThingsRef(map.dynamicDrawManager) = bandThings[b];
                            try
                            {
                                if (bandThings[b].Count > 0)
                                {
                                    map.dynamicDrawManager.DrawDynamicThings();
                                }
                            }
                            finally
                            {
                                drawThingsRef(map.dynamicDrawManager) = all;
                            }
                        }
                        else
                        {
                            map.dynamicDrawManager.DrawDynamicThings();
                        }
                        long t3 = Stopwatch.GetTimestamp();
                        DynamicTicks += t3 - t2;
                        FloorDynamicTicks[viewBand - b] += t3 - t2;
                    }
                    finally
                    {
                        InBandPass = false;
                        ABStackedUiLayers.Restore();
                        ABStackedWaylith.EndFloor();
                    }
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
                DrawComposite(viewBand, lowest, tint, background, camPos, halfW, halfH);
            }
            catch (Exception e)
            {
                InBandPass = false;
                ABStackedWaylith.Requests.Clear();
                ABGuard.Disable(ABGuard.Rendering, e, "stacked rendering");
                try
                {
                    ABStackedUiLayers.Restore();
                    ABStackedWaylith.EndFloor();
                }
                catch (Exception e2)
                {
                    Log.ErrorOnce(ABLog.Tag + " Stacked rendering could not clean up after its error: " + e2, 762195999);
                }
            }
            LastPassTicks = Stopwatch.GetTimestamp() - start;
            TotalPassTicks += LastPassTicks;
            PassFrames++;
        }

        /// <summary>Spike: splits the map's dynamic things by floor, once a frame, keeping each lower
        /// floor's things whose draw rect meets that floor's pass area (and, with CullHidden, comes
        /// within ThingNear of a reached cell). Things drawn off screen go to every floor, as
        /// vanilla's cull lets them through every pass. Order is kept.</summary>
        private static void BucketThings(Map map, ABBandMap bands, int lowest, int viewBand, CellRect view)
        {
            if (drawThingsRef == null)
            {
                drawThingsRef = AccessTools.FieldRefAccess<DynamicDrawManager, List<Thing>>("drawThings");
            }
            int slot = bands.Slot;
            for (int b = lowest; b < viewBand; b++)
            {
                (bandThings[b] ??= new List<Thing>(64)).Clear();
                if (b != lowest)
                {
                    // Not yet computed for the floors above the lowest: the same formula.
                    passRects[b] = PassRectFor(bands, b, viewBand, view);
                }
            }
            List<Thing> all = drawThingsRef(map.dynamicDrawManager);
            for (int i = 0; i < all.Count; i++)
            {
                Thing t = all[i];
                if (t.def.drawOffscreen)
                {
                    for (int b = lowest; b < viewBand; b++)
                    {
                        bandThings[b].Add(t);
                    }
                    continue;
                }
                IntVec3 cell = t is Pawn ? t.DrawPos.ToIntVec3() : t.Position;
                int band = cell.z / slot;
                if (band < lowest || band >= viewBand)
                {
                    continue;
                }
                CellRect occ = t.OccupiedDrawRect();
                if (!passRects[band].ExpandedBy(1).Overlaps(occ))
                {
                    continue;
                }
                if (CullHidden && !ABStackedReach.AnyReached(band, occ.ExpandedBy(ThingNear)))
                {
                    CulledThings++;
                    continue;
                }
                bandThings[band].Add(t);
            }
        }

        /// <summary>Spike (option 3): whether floor b can skip its pass this frame and have last
        /// frame's list built again. Otherwise notes what this frame's pass will draw from, so
        /// the next frame can compare. A floor is redrawn when the camera or its area moved,
        /// a section on it changed or is dirty, the keep cache dropped entries, its last list
        /// made a kept entry, or it draws a dynamic thing while the game ticks (things animate
        /// and move with ticks) or a different set of them.</summary>
        private static bool TryReuse(Map map, int b, CellRect r, int dz, int viewBand, Vector3 cam, float size)
        {
            ref FloorState st = ref floorStates[b];
            int changes = ABStackedWaylith.BandSectionChanges[b], gen = ABStackedWaylith.KeepGeneration;
            // TicksAbs too: the time of day can move without a game tick (dev tools, tests).
            int ticks = Find.TickManager.TicksGame * 31 + Find.TickManager.TicksAbs;
            List<Thing> things = bandThings[b];
            int count = things?.Count ?? 0, hash = 17;
            bool tweening = false;
            for (int i = 0; i < count; i++)
            {
                Thing t = things[i];
                // A pawn's tween moves each drawn frame, paused or not, and only a draw moves it on.
                // Skipping the draw would freeze it part way: redraw until it has settled.
                if (t is Pawn pawn && pawn.Drawer?.tweener != null && pawn.Drawer.tweener.LastTickTweenedVelocity.sqrMagnitude > 1e-8f)
                {
                    tweening = true;
                }
                Vector3 p = t.DrawPos;
                hash = ((hash * 31 + t.thingIDNumber) * 31 + (int)(p.x * 64f)) * 31 + (int)(p.z * 64f);
                hash = hash * 31 + t.Rotation.AsInt;
            }
            int why = !st.valid ? 1
                : st.rect != r || st.dz != dz || st.viewBand != viewBand || st.cam != cam || st.size != size ? 2
                : st.changes != changes ? 3 : AnyDirty(map, r) ? 7
                : st.generation != gen || !ABStackedWaylith.FloorListReusable(b) ? 4
                : count != st.things || hash != st.thingHash ? 5
                : count > 0 && ticks != st.ticks ? 6
                : tweening ? 8
                : 0;
            if (why == 0)
            {
                ReusedFloors++;
                FrameReused |= 1 << b;
                return true;
            }
            RedrawWhy[why]++;
            RedrawnFloors++;
            FrameRedrawn |= 1 << b;
            st = new FloorState
            {
                valid = true, rect = r, dz = dz, viewBand = viewBand, cam = cam, size = size,
                changes = changes, generation = gen, ticks = ticks, things = count, thingHash = hash,
            };
            return false;
        }

        /// <summary>Spike: any section in the pass area with a change not yet turned into layers.</summary>
        private static bool AnyDirty(Map map, CellRect area)
        {
            Section[,] sections = SectionsRef(map.mapDrawer);
            if (sections == null)
            {
                return false;
            }
            // The sections RegenerateDirty would rebuild. The ring outside it is drawn but never
            // rebuilt here, so its dirty flags stay set and must not block reuse.
            CellRect v = area.ExpandedBy(1).ClipInsideMap(map);
            int x1 = Mathf.Min(sections.GetLength(0) - 1, v.maxX / Section.Size);
            int z1 = Mathf.Min(sections.GetLength(1) - 1, v.maxZ / Section.Size);
            for (int x = v.minX / Section.Size; x <= x1; x++)
            {
                for (int z = v.minZ / Section.Size; z <= z1; z++)
                {
                    Section s = sections[x, z];
                    if (s != null && (s.dirtyFlags != 0 || ABStackedUiLayers.IsDirty(s)))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static CellRect PassRectFor(ABBandMap bands, int b, int viewBand, CellRect view)
        {
            int dz = (b - viewBand) * bands.Slot;
            CellRect r = new CellRect(view.minX, view.minZ + dz, view.Width, view.Height);
            r.ClipInsideRect(bands.RectOfBand(b));
            CellRect wide = ABStackedReach.Rect[b].ExpandedBy(1).ExpandedBy(4);
            wide.ClipInsideRect(r);
            return wide;
        }

        /// <summary>Rebuilds the dirty sections <see cref="DrawSections"/> will draw whole, before
        /// the UI gates are hidden (<see cref="ABStackedUiLayers.RegenerateIfDirty"/>).</summary>
        private static void RegenerateDirty(Map map, CellRect area)
        {
            Section[,] sections = SectionsRef(map.mapDrawer);
            if (sections == null || !ABStackedUiLayers.On)
            {
                return;
            }
            CellRect view = area.ExpandedBy(1).ClipInsideMap(map);
            int x1 = Mathf.Min(sections.GetLength(0) - 1, view.maxX / Section.Size);
            int z1 = Mathf.Min(sections.GetLength(1) - 1, view.maxZ / Section.Size);
            for (int x = view.minX / Section.Size; x <= x1; x++)
            {
                for (int z = view.minZ / Section.Size; z <= z1; z++)
                {
                    Section section = sections[x, z];
                    if (section != null)
                    {
                        ABStackedUiLayers.RegenerateIfDirty(section);
                    }
                }
            }
        }

        /// <summary>MapDrawer.DrawMapMesh's section loop for one floor's area. The map-wide
        /// layers are drawn once, by the viewed floor's own call. Each section is numbered by
        /// its place in the band, which fixes its draws' order (ABStackedKeep).</summary>
        private static void DrawSections(Map map, ABBandMap bands, int band, CellRect view)
        {
            Section[,] sections = SectionsRef(map.mapDrawer);
            if (sections == null)
            {
                return;
            }
            view = view.ExpandedBy(1).ClipInsideMap(map);
            int nx = sections.GetLength(0), nz = sections.GetLength(1);
            // Sections a row outside the area for their dynamic layers: sun shadows reach in.
            int z0 = Mathf.Max(0, view.minZ / Section.Size - 1), z1 = Mathf.Min(nz - 1, view.maxZ / Section.Size + 1);
            int x0 = Mathf.Max(0, view.minX / Section.Size - 1), x1 = Mathf.Min(nx - 1, view.maxX / Section.Size + 1);
            CellRect bandRect = bands.RectOfBand(band);
            int zBase = Mathf.Max(0, (bandRect.minZ - 1) / Section.Size - 1);
            int rows = Mathf.Min(nz - 1, (bandRect.maxZ + 1) / Section.Size + 1) - zBase + 1;
            int count = nx * Mathf.Max(1, rows);
            for (int x = x0; x <= x1; x++)
            {
                for (int z = z0; z <= z1; z++)
                {
                    Section section = sections[x, z];
                    if (section == null)
                    {
                        continue;
                    }
                    bool whole = view.Overlaps(section.Bounds);
                    if (CullHidden)
                    {
                        CellRect cells = section.CellRect;
                        if (!ABStackedReach.AnyReached(band, cells.ExpandedBy(SectionNear)))
                        {
                            if (!ABStackedReach.AnyReached(band, cells.ExpandedBy(SectionShadow)))
                            {
                                CulledSections++;
                                continue;
                            }
                            ShadowOnlySections++;
                            whole = false;
                        }
                    }
                    ABStackedWaylith.DrawSection(section, band, x * rows + (z - zBase), count, whole, view);
                }
            }
        }

        /// <summary>The layers, for the view feature: one quad per lower floor, deepest first,
        /// then one per frame slot for the viewed floor's image (the view feature draws the one
        /// for the slot the frame is recorded in). The lower quads cover the view the images
        /// were drawn from; the viewed floor's quads are three views wide and read their image
        /// by screen position.</summary>
        private static void DrawComposite(int viewBand, int lowest, float tint, Color background, Vector3 camPos, float halfW, float halfH)
        {
            if (!ABStackedWaylith.BeginComposite())
            {
                return;
            }
            try
            {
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
                    Material mat = layerMats[n];
                    if (mat == null)
                    {
                        mat = layerMats[n] = new Material(DefDatabase<ShaderDef>.GetNamed(LayerShaderName).Shader) { name = "ABStackedLayer" + n };
                        mat.renderQueue = ABStackedWaylith.LayerQueue + n;
                        // Only a default: each draw brings its own (layerProps).
                        mat.SetTexture("_MainTex", BaseContent.ClearTex);
                    }
                    n++;
                    layerProps.Clear();
                    layerProps.SetTexture("_MainTex", img.rt);
                    layerProps.SetVector("_Rect", img.drawn);
                    layerProps.SetFloat("_Tint", Mathf.Pow(tint, viewBand - band));
                    Graphics.DrawMesh(Quad, m, mat, 0, null, 0, layerProps);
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
            finally
            {
                ABStackedWaylith.EndComposite();
            }
            CompositeBackground = background;
            CompositeFrame = Time.frameCount;
        }

        public static string Report()
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("stacked on=").Append(On).Append(" installed=").Append(ABStackedWaylith.Installed)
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
            return sb.ToString();
        }
    }

    /// <summary>Draws the lower floors after the viewed floor's dynamic things.</summary>
    [HarmonyPatch(typeof(DynamicDrawManager), nameof(DynamicDrawManager.DrawDynamicThings))]
    public static class Patch_DynamicDrawManager_ABStacked
    {
        private static readonly AccessTools.FieldRef<DynamicDrawManager, Map> MapRef =
            AccessTools.FieldRefAccess<DynamicDrawManager, Map>("map");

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
        private static readonly AccessTools.FieldRef<int> FrameRef =
            AccessTools.StaticFieldRefAccess<int>(AccessTools.Field(Layer, "frame"));

        private static Map lastMap;
        private static CellRect lastRect;

        private static System.Reflection.MethodBase TargetMethod()
        {
            return AccessTools.Method(Layer, "GetSunShadowsViewRect");
        }

        /// <summary>Lets go of the map; the next pass asks again.</summary>
        internal static void Forget()
        {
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
    /// the drop shadow of neighbouring sections a changed cell can reach.</summary>
    [HarmonyPatch(typeof(TerrainGrid), "DoTerrainChangedEffects")]
    public static class Patch_TerrainGrid_ABStackedCell
    {
        private static void Postfix(Map ___map, IntVec3 c)
        {
            ABStackedReach.CellChanged(___map, c);
            if (ABStacked.On && Current.ProgramState == ProgramState.Playing)
            {
                SectionLayer_ABStackedShade.DirtyAround(___map, c);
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

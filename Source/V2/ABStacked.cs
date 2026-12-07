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
    /// mod's own render pass (<see cref="ABStackedWaylith"/>). The image is drawn as one quad
    /// under the terrain of the floor above it, so it shows through that floor's open-air
    /// cells. Floors nest, deepest first: floor b's pass draws floor b-1's image.
    ///
    /// While this is on, the copy layers and the below-things pass are off (see the
    /// <see cref="On"/> checks in those files).
    /// </summary>
    [StaticConstructorOnStartup]
    public static class ABStacked
    {
        /// <summary>True while stacked rendering replaces the copy system.</summary>
        public static bool On => ABMod.Settings != null && ABMod.Settings.stackedRender
            && ABGuard.On(ABGuard.Rendering);

        /// <summary>Leave the floor above's lighting overlay out over its open-air cells.</summary>
        public static bool LightingHoles = true;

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
        public static int Rebuilds;

        /// <summary>Frames an image may go unused before it is released.</summary>
        private const int KeepFrames = 2;

        private const float QuadY = -0.05f;

        public const string ImageShaderName = "AB_StackedImage";

        /// <summary>One floor's image and the material that draws it.</summary>
        public sealed class Image
        {
            public int band;
            public RenderTexture rt;
            public Material mat;
            public int width, height;
            /// <summary>The world rectangle the image shows: the view moved to its floor.</summary>
            public float centreX, centreZ, halfW, halfH;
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

        /// <summary>Brightness of a floor's image as drawn into the floor above it. Images
        /// nest, so a floor k levels down ends up at this to the power k.</summary>
        public static float TintPerLevel
        {
            get
            {
                ABSettings s = ABMod.Settings;
                if (s == null || !s.depthFalloff)
                {
                    return 1f;
                }
                return Mathf.Clamp(s.depthFalloffPerLevel, ABDepthView.MinFalloff, ABDepthView.MaxFalloff);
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
            // The image's alpha is not coverage (glow, the lighting overlay and some terrain
            // leave it below 1, even 0), so the shader writes its RGB opaque with no discard.
            img.mat = new Material(DefDatabase<ShaderDef>.GetNamed(ImageShaderName).Shader)
            {
                name = "ABStackedImage" + band,
                mainTexture = img.rt,
                // Before every terrain mesh, so the floor above draws over it.
                renderQueue = 1000,
            };
            ABStackedWaylith.Composition(img.mat, true);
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
        /// no longer drawn (planet view, nothing open in view, another map, stacked off) and
        /// releases retired ones once no frame in flight uses them.</summary>
        internal static void Maintain()
        {
            Map map = Find.CurrentMap;
            bool drop = !On || map != lastMap;
            lastMap = map;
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
                ABStackedWaylith.Composition(img.mat, false);
                ABStackedWaylith.Forget(img);
                if (img.rt != null)
                {
                    img.rt.Release();
                    UnityEngine.Object.Destroy(img.rt);
                    img.rt = null;
                }
                if (img.mat != null)
                {
                    UnityEngine.Object.Destroy(img.mat);
                    img.mat = null;
                }
                ImagesReleased++;
            }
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
            int slot = bands.Slot;
            Vector3 camPos = main.transform.position;
            float halfH = main.orthographicSize;
            float halfW = halfH * main.aspect;
            ABStackedWaylith.SnapView(main);
            Color clear = map.skyManager.CurSky.colors.sky * new Color(0.13f, 0.13f, 0.13f, 1f);
            clear.a = 1f;
            float tint = TintPerLevel;
            // The whole-map plane carries map-wide overlays that belong to the view.
            ABStackedWaylith.ViewOnly(MeshPool.wholeMapPlane);
            try
            {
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
                    img.centreX = camPos.x;
                    img.centreZ = camPos.z + dz;
                    img.halfW = halfW;
                    img.halfH = halfH;
                    PassRect = r;
                    InBandPass = true;
                    ABStackedWaylith.BeginFloor(b);
                    try
                    {
                        // The floor under this one first, so this floor's pass shows it
                        // through this floor's open-air cells.
                        if (b > lowest)
                        {
                            DrawImage(images[b - 1], tint, slot);
                        }
                        long t1 = Stopwatch.GetTimestamp();
                        DrawSections(map, r);
                        long t2 = Stopwatch.GetTimestamp();
                        SectionTicks += t2 - t1;
                        map.dynamicDrawManager.DrawDynamicThings();
                        DynamicTicks += Stopwatch.GetTimestamp() - t2;
                    }
                    finally
                    {
                        InBandPass = false;
                        ABStackedWaylith.EndFloor();
                    }
                    MarkUsed(img);
                    ABStackedWaylith.Requests.Add(new ABStackedRequest
                    {
                        band = b,
                        dz = dz,
                        image = img,
                        clear = clear,
                        minX = r.minX - 2f, maxX = r.maxX + 3f, minZ = r.minZ - 2f, maxZ = r.maxZ + 3f,
                        u0 = u0, v0 = v0, u1 = u1, v1 = v1,
                    });
                    LastFloors++;
                }
                ABStackedWaylith.RequestFrame = Time.frameCount;
                LastLowest = lowest;
                // The floor right below the view, under the viewed floor's terrain.
                DrawImage(images[viewBand - 1], tint, slot);
            }
            catch (Exception e)
            {
                InBandPass = false;
                ABStackedWaylith.EndFloor();
                ABStackedWaylith.Requests.Clear();
                ABGuard.Disable(ABGuard.Rendering, e, "stacked rendering");
            }
            LastPassTicks = Stopwatch.GetTimestamp() - start;
            TotalPassTicks += LastPassTicks;
            PassFrames++;
        }

        /// <summary>MapDrawer.DrawMapMesh's section loop for one floor's area. The map-wide
        /// layers are drawn once, by the viewed floor's own call.</summary>
        private static void DrawSections(Map map, CellRect view)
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
            for (int x = x0; x <= x1; x++)
            {
                for (int z = z0; z <= z1; z++)
                {
                    Section section = sections[x, z];
                    if (section == null)
                    {
                        continue;
                    }
                    if (view.Overlaps(section.Bounds))
                    {
                        section.DrawSection();
                    }
                    else
                    {
                        section.DrawDynamicSections(view);
                    }
                }
            }
        }

        /// <summary>Draws a floor's image one floor up from where it was drawn.</summary>
        private static void DrawImage(Image img, float tint, int slot)
        {
            if (img?.rt == null || img.mat == null)
            {
                return;
            }
            img.mat.color = new Color(tint, tint, tint, 1f);
            Matrix4x4 m = Matrix4x4.TRS(new Vector3(img.centreX, QuadY, img.centreZ + slot), Quaternion.identity,
                new Vector3(img.halfW * 2f, 1f, img.halfH * 2f));
            Graphics.DrawMesh(Quad, m, img.mat, 0);
            MarkUsed(img);
        }

        public static string Report()
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("stacked on=").Append(On).Append(" installed=").Append(ABStackedWaylith.Installed)
                .Append(" floors=").Append(LastFloors).Append(" lowest=").Append(LastLowest)
                .Append(" passMs=").Append((LastPassTicks * 1000.0 / Stopwatch.Frequency).ToString("F3"))
                .Append(" images=").Append(LiveImages).Append(" made=").Append(ImagesMade).Append(" released=").Append(ImagesReleased);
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

        /// <summary>Switches between stacked rendering and the copy layers, rebuilding every
        /// section so the layers that read the switch come back or go away.</summary>
        public static void Set(bool on)
        {
            if (ABMod.Settings == null || ABMod.Settings.stackedRender == on)
            {
                return;
            }
            ABMod.Settings.SetStackedRender(on);
            if (ABSettings.CommitStackedMode())
            {
                Rebuild();
            }
        }

        /// <summary>Rebuilds every map's sections after a mode change. Vanilla's rebuild
        /// skips hidden layers, and the lighting overlay is hidden in copies mode but carries
        /// stacked mode's holes, so it is rebuilt directly as well.</summary>
        public static void Rebuild()
        {
            if (Current.ProgramState != ProgramState.Playing)
            {
                return;
            }
            Rebuilds++;
            foreach (Map map in Find.Maps)
            {
                // Only banded maps have layers that read the mode.
                MapDrawer drawer = map.mapDrawer;
                ABBandMap bands = ABBands.CompOf(map);
                if (drawer == null || bands == null || !bands.Banded)
                {
                    continue;
                }
                try
                {
                    drawer.RegenerateEverythingNow();
                    Section[,] sections = SectionsRef(drawer);
                    if (sections == null)
                    {
                        continue;
                    }
                    foreach (Section section in sections)
                    {
                        SectionLayer layer = section?.GetLayer(typeof(SectionLayer_LightingOverlay));
                        if (layer != null && !layer.Visible)
                        {
                            layer.Regenerate();
                        }
                    }
                }
                catch (Exception e)
                {
                    Log.Warning(ABLog.Tag + " could not rebuild " + map + " after the rendering mode changed"
                        + " (it will refresh as sections dirty): " + e.Message);
                }
            }
        }

        [DebugAction("As above", "AB2: toggle stacked rendering", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        private static void Toggle()
        {
            Set(!ABMod.Settings.stackedRender);
            Messages.Message("AB2: stacked rendering " + (On ? "on" : "off"), MessageTypeDefOf.TaskCompletion, false);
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

    /// <summary>Each floor is lit by its own lighting overlay, in its own image. The floor
    /// above's overlay leaves out its open-air cells, so the floor below is not darkened
    /// again by the floor above's light.
    ///
    /// Rewrites the triangle list of vanilla's overlay mesh after vanilla builds it: one
    /// cell's four triangles are dropped. Vanilla's vertex layout is checked first (corner
    /// grid, then one centre per cell); a mesh of any other shape is left alone.</summary>
    [HarmonyPatch(typeof(SectionLayer_LightingOverlay), nameof(SectionLayer_LightingOverlay.Regenerate))]
    public static class Patch_LightingOverlay_ABStackedHoles
    {
        private static readonly AccessTools.FieldRef<SectionLayer, Section> SectionRef =
            AccessTools.FieldRefAccess<SectionLayer, Section>("section");

        private static readonly List<int> tris = new List<int>();
        public static int Holes, Skipped;

        private static void Postfix(SectionLayer_LightingOverlay __instance)
        {
            try
            {
                Section section = SectionRef(__instance);
                Map map = section?.map;
                ABBandMap bands = map != null ? ABBands.CompOf(map) : null;
                if (bands == null || !bands.Banded)
                {
                    return;
                }
                LayerSubMesh sm = __instance.GetSubMesh(MatBases.LightOverlay);
                if (sm == null || sm.mesh == null)
                {
                    return;
                }
                CellRect rect = section.CellRect;
                int w = rect.Width, h = rect.Height;
                int firstCentre = (w + 1) * (h + 1);
                if (sm.verts.Count != firstCentre + w * h)
                {
                    Skipped++;
                    return;
                }
                TerrainGrid grid = map.terrainGrid;
                bool on = ABStacked.On && ABStacked.LightingHoles;
                tris.Clear();
                int holes = 0;
                for (int z = rect.minZ; z <= rect.maxZ; z++)
                {
                    for (int x = rect.minX; x <= rect.maxX; x++)
                    {
                        IntVec3 c = new IntVec3(x, 0, z);
                        if (on && bands.BandOf(c) > 0 && !bands.InGutter(c) && ABBands.ShowsBelow(grid.TerrainAt(c)))
                        {
                            holes++;
                            continue;
                        }
                        int nx = x - rect.minX, nz = z - rect.minZ;
                        int bl = nz * (w + 1) + nx, tl = (nz + 1) * (w + 1) + nx;
                        int tr = tl + 1, br = bl + 1, ce = firstCentre + nz * w + nx;
                        tris.Add(bl); tris.Add(ce); tris.Add(br);
                        tris.Add(bl); tris.Add(tl); tris.Add(ce);
                        tris.Add(tl); tris.Add(tr); tris.Add(ce);
                        tris.Add(tr); tris.Add(br); tris.Add(ce);
                    }
                }
                // Vanilla builds the triangle list once and later only recolours, so the list
                // is uploaded only when the holes changed. This also puts the full list back
                // after stacked is switched off.
                if (!Same(tris, sm.tris))
                {
                    sm.tris.Clear();
                    sm.tris.AddRange(tris);
                    sm.mesh.SetTriangles(sm.tris, 0);
                    Holes += holes;
                }
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " stacked lighting holes threw: " + e, 762195990);
            }
        }

        private static bool Same(List<int> a, List<int> b)
        {
            if (a.Count != b.Count)
            {
                return false;
            }
            for (int i = 0; i < a.Count; i++)
            {
                if (a[i] != b[i])
                {
                    return false;
                }
            }
            return true;
        }
    }

    /// <summary>Keeps the reach masks in step with terrain, one cell at a time, and dirties
    /// the drop shadow of neighbouring sections a changed cell can reach and the cell's
    /// lighting overlay.</summary>
    [HarmonyPatch(typeof(TerrainGrid), "DoTerrainChangedEffects")]
    public static class Patch_TerrainGrid_ABStackedCell
    {
        private static void Postfix(Map ___map, IntVec3 c)
        {
            ABStackedReach.CellChanged(___map, c);
            if (ABStacked.On && Current.ProgramState == ProgramState.Playing)
            {
                SectionLayer_ABStackedShade.DirtyAround(___map, c);
                // The lighting overlay's holes follow terrain (Patch_LightingOverlay_ABStackedHoles),
                // but vanilla's overlay does not listen for terrain changes.
                if (ABBands.CompOf(___map)?.Banded == true && c.InBounds(___map))
                {
                    SectionLayer layer = ___map.mapDrawer.SectionAt(c)?.GetLayer(typeof(SectionLayer_LightingOverlay));
                    if (layer != null)
                    {
                        layer.Dirty = true;
                    }
                }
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

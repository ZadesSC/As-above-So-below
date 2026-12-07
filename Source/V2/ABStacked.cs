using System;
using System.Collections.Generic;
using System.Diagnostics;
using HarmonyLib;
using LudeonTK;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// SPIKE: stacked rendering of the floors below the viewed one.
    ///
    /// Each lower floor that can be seen is drawn by vanilla itself (its section meshes and its
    /// per-frame drawing) at its own place on the map, and a camera aimed at the area under the
    /// current view renders it into a render texture. The texture is then drawn as one quad
    /// under the terrain of the floor above it, so it shows through that floor's open-air
    /// cells. Floors nest: the image of floor L-1 is drawn under floor L before floor L's own
    /// camera renders, deepest first.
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

        /// <summary>0: enabled cameras with a target texture, rendered by the engine each frame.
        /// 1: Camera.Render() called right after each floor's draw calls.
        /// 2: the mod's own Waylith render feature, recorded into the main frame's command
        /// buffer. 3: the mod's own recording on the main thread, one submit, no wait.</summary>
        public static int Mechanism = 0;

        /// <summary>Render texture size as a fraction of the screen, for the floor right below
        /// the view and for deeper floors.</summary>
        public static float Scale = 1f;
        public static float DeepScale = 1f;

        /// <summary>Deeper floors (two or more below the view) redraw every this many frames.</summary>
        public static int DeepEvery = 1;

        /// <summary>Dimming as a tint on each floor's image. Off leaves the image untinted.</summary>
        public static bool TintImage = true;

        /// <summary>Keep the depth shade layer's drop shadow at this floor's edges.</summary>
        public static bool DropShadow = true;

        /// <summary>0 Cutout, 1 Transparent, 2 TransparentPostLight.</summary>
        public static int QuadShader = 0;

        public static bool FlipV = false;

        // Bisect switches for the spike.
        public static bool WeatherOwnLayer = true;

        /// <summary>Dev bisect: 1 skips the lower floors' draw calls, 2 leaves their cameras
        /// off, 3 leaves out the image quads.</summary>
        public static int Bisect;

        /// <summary>0: every floor with a see-through cell in view above it, drawn whole.
        /// 1: only floors the view really reaches (ABStackedReach). 2: also draw only the
        /// reached rectangle of each.</summary>
        public static int Crop = 2;

        /// <summary>With Crop 2, draw only the reached part of each image quad.</summary>
        public static bool CropQuad = false;

        /// <summary>World sky overlay draws since the last reset (probe counter).</summary>
        public static int WeatherDraws;

        /// <summary>Mask of the layers map-wide sky overlays have been drawn on.</summary>
        public static int SkyLayers;
        public static bool LightingHoles = true;

        /// <summary>Set while a lower floor's draw calls are issued. The view rect patch
        /// returns <see cref="PassRect"/> meanwhile.</summary>
        internal static bool InBandPass;
        internal static CellRect PassRect;

        // Timing of the last frame's lower-floor passes, in ticks, for the perf probe.
        public static long LastPassTicks;
        public static int LastFloors;
        public static long TotalPassTicks;
        public static long PassFrames;
        public static long MirrorDirties;

        private sealed class Floor
        {
            public GameObject go;
            public Camera cam;
            public RenderTexture rt;
            public Material mat;
            public int shaderKind = -1;
            // The world rectangle the texture currently shows.
            public Vector3 centre;
            public float halfW, halfH;
            public int lastFrame = -100;
            // The part of the image in use (0..1 from the left and from the bottom), and its mesh.
            public float u0, v0, u1 = 1f, v1 = 1f;
            public Mesh quad;
            public float qu0 = -1f, qv0, qu1, qv1;
        }

        private static readonly List<Floor> floors = new List<Floor>();
        private static readonly MaterialPropertyBlock block = new MaterialPropertyBlock();
        private static Mesh quadMesh, quadMeshFlipped;

        // Which lower bands the view reaches, cached on the view rect and the terrain version.
        private static CellRect seenRect;
        private static int seenVersion = -1, seenBand = -1, seenLowest;
        private static Map seenMap;

        private static float TopY => AltitudeLayer.WorldClipper.AltitudeFor() - 0.05f;
        private const float QuadY = -0.05f;

        private static Floor FloorFor(int band)
        {
            while (floors.Count <= band)
            {
                floors.Add(null);
            }
            Floor f = floors[band];
            if (f == null || f.go == null)
            {
                f = new Floor();
                f.go = new GameObject("ABStackedCamera" + band);
                UnityEngine.Object.DontDestroyOnLoad(f.go);
                f.cam = f.go.AddComponent<Camera>();
                f.cam.orthographic = true;
                f.cam.clearFlags = CameraClearFlags.Color;
                f.cam.enabled = false;
                f.go.transform.rotation = Quaternion.Euler(90f, 0f, 0f);
                floors[band] = f;
            }
            return f;
        }

        private static void EnsureTexture(Floor f, float scale)
        {
            int w = Mathf.Max(16, Mathf.RoundToInt(Screen.width * scale));
            int h = Mathf.Max(16, Mathf.RoundToInt(Screen.height * scale));
            if (f.rt != null && f.rt.width == w && f.rt.height == h)
            {
                return;
            }
            if (f.rt != null)
            {
                f.cam.targetTexture = null;
                f.rt.Release();
                UnityEngine.Object.Destroy(f.rt);
            }
            f.rt = new RenderTexture(w, h, 24, RenderTextureFormat.ARGB32);
            f.rt.name = "ABStacked" + floors.IndexOf(f);
            f.rt.filterMode = FilterMode.Bilinear;
            f.rt.wrapMode = TextureWrapMode.Clamp;
            f.rt.Create();
            f.cam.targetTexture = f.rt;
            if (f.mat != null)
            {
                f.mat.mainTexture = f.rt;
            }
            f.lastFrame = -100;
        }

        private static void EnsureMaterial(Floor f)
        {
            if (f.mat != null && f.shaderKind == QuadShader)
            {
                return;
            }
            Shader s = QuadShader == 1 ? ShaderDatabase.Transparent
                : QuadShader == 2 ? ShaderDatabase.TransparentPostLight : ShaderDatabase.Cutout;
            f.mat = new Material(s);
            f.mat.mainTexture = f.rt;
            // Before every terrain mesh, so the floor above draws over it.
            f.mat.renderQueue = 1000;
            f.shaderKind = QuadShader;
        }

        private static Mesh Quad(bool flip)
        {
            if (quadMesh == null)
            {
                quadMesh = MakeQuad(false);
                quadMeshFlipped = MakeQuad(true);
            }
            return flip ? quadMeshFlipped : quadMesh;
        }

        private static Mesh MakeQuad(bool flip)
        {
            Mesh m = new Mesh();
            m.vertices = new[]
            {
                new Vector3(-0.5f, 0f, -0.5f), new Vector3(-0.5f, 0f, 0.5f),
                new Vector3(0.5f, 0f, 0.5f), new Vector3(0.5f, 0f, -0.5f),
            };
            float v0 = flip ? 1f : 0f, v1 = flip ? 0f : 1f;
            m.uv = new[] { new Vector2(0f, v0), new Vector2(0f, v1), new Vector2(1f, v1), new Vector2(1f, v0) };
            m.triangles = new[] { 0, 1, 2, 0, 2, 3 };
            m.RecalculateBounds();
            return m;
        }

        /// <summary>The deepest band the view on <paramref name="viewBand"/> reaches through
        /// see-through cells, or <paramref name="viewBand"/> when it sees none below.</summary>
        private static int LowestSeen(Map map, ABBandMap bands, int viewBand, CellRect view)
        {
            int version = bands.SeeBelowVersion;
            if (seenMap == map && seenVersion == version && seenBand == viewBand && seenRect == view)
            {
                return seenLowest;
            }
            TerrainGrid grid = map.terrainGrid;
            int lowest = viewBand;
            int slot = bands.Slot;
            for (int b = viewBand; b > 0 && lowest == b; b--)
            {
                int dz = (b - viewBand) * slot;
                CellRect r = new CellRect(view.minX, view.minZ + dz, view.Width, view.Height);
                r.ClipInsideRect(bands.RectOfBand(b));
                bool any = false;
                for (int z = r.minZ; z <= r.maxZ && !any; z++)
                {
                    for (int x = r.minX; x <= r.maxX; x++)
                    {
                        if (ABBands.ShowsBelow(grid.TerrainAt(new IntVec3(x, 0, z))))
                        {
                            any = true;
                            break;
                        }
                    }
                }
                if (any)
                {
                    lowest = b - 1;
                }
            }
            seenMap = map;
            seenVersion = version;
            seenBand = viewBand;
            seenRect = view;
            seenLowest = lowest;
            return lowest;
        }

        /// <summary>Issues the lower floors' draw calls and places their cameras and image
        /// quads. Called once a frame after the viewed floor's own drawing.</summary>
        internal static void DrawLowerFloors(Map map)
        {
            LastFloors = 0;
            LastPassTicks = 0;
            ABStackedWaylith.Requests.Clear();
            if (!On || InBandPass || map == null || map != Find.CurrentMap || !WorldRendererUtility.DrawingMap)
            {
                DisableCameras(0);
                return;
            }
            ABBandMap bands = ABBands.CompOf(map);
            Camera main = Find.Camera;
            CameraDriver driver = Find.CameraDriver;
            if (bands == null || !bands.Banded || main == null || driver == null)
            {
                DisableCameras(0);
                return;
            }
            int viewBand = ABBandView.RenderBand(map);
            CellRect view = driver.CurrentViewRect;
            int lowest = viewBand;
            if (viewBand > 0 && bands.AnyUnfoggedBelow(viewBand))
            {
                lowest = Crop >= 1 ? ABStackedReach.Compute(map, bands, viewBand, view) : LowestSeen(map, bands, viewBand, view);
            }
            if (lowest >= viewBand)
            {
                DisableCameras(0);
                return;
            }
            long start = Stopwatch.GetTimestamp();
            int slot = bands.Slot;
            Vector3 camPos = main.transform.position;
            float halfH = main.orthographicSize;
            float halfW = halfH * ((float)Screen.width / Screen.height);
            Color sky = map.skyManager.CurSky.colors.sky * new Color(0.13f, 0.13f, 0.13f, 1f);
            sky.a = 1f;
            float dim = TintImage ? SectionLayer_ABDepthShade.DimFor(1) : 1f;
            try
            {
                for (int b = lowest; b < viewBand; b++)
                {
                    int dz = (b - viewBand) * slot;
                    Floor f = FloorFor(b);
                    bool deep = b < viewBand - 1;
                    EnsureTexture(f, deep ? DeepScale : Scale);
                    EnsureMaterial(f);
                    bool refresh = !deep || DeepEvery <= 1 || Time.frameCount - f.lastFrame >= DeepEvery;
                    if (refresh)
                    {
                        // The floor under this one first, so this floor's camera sees it
                        // through this floor's open-air cells.
                        if (b > lowest)
                        {
                            DrawImage(floors[b - 1], dim, slot);
                        }
                        CellRect r = new CellRect(view.minX, view.minZ + dz, view.Width, view.Height);
                        r.ClipInsideRect(bands.RectOfBand(b));
                        f.u0 = 0f; f.v0 = 0f; f.u1 = 1f; f.v1 = 1f;
                        if (Crop >= 2)
                        {
                            // The reached cells and one more, for edge fades. Things are drawn
                            // from further out, so large sprites don't pop at the crop's edge.
                            CellRect reach = ABStackedReach.Rect[b].ExpandedBy(1);
                            f.u0 = Mathf.Clamp01((reach.minX - (camPos.x - halfW)) / (2f * halfW));
                            f.u1 = Mathf.Clamp01((reach.maxX + 1 - (camPos.x - halfW)) / (2f * halfW));
                            f.v0 = Mathf.Clamp01((reach.minZ - (camPos.z + dz - halfH)) / (2f * halfH));
                            f.v1 = Mathf.Clamp01((reach.maxZ + 1 - (camPos.z + dz - halfH)) / (2f * halfH));
                            CellRect wide = reach.ExpandedBy(4);
                            wide.ClipInsideRect(r);
                            r = wide;
                        }
                        PassRect = r;
                        InBandPass = true;
                        try
                        {
                            if (Bisect != 1)
                            {
                                DrawSections(map, r);
                                map.dynamicDrawManager.DrawDynamicThings();
                            }
                        }
                        finally
                        {
                            InBandPass = false;
                        }
                        f.centre = new Vector3(camPos.x, 0f, camPos.z + dz);
                        f.halfW = halfW;
                        f.halfH = halfH;
                        f.lastFrame = Time.frameCount;
                        f.cam.orthographicSize = halfH;
                        f.cam.aspect = halfW / halfH;
                        f.cam.nearClipPlane = 0.01f;
                        f.cam.farClipPlane = TopY + 1f;
                        f.cam.backgroundColor = sky;
                        f.cam.depth = -100 + b;
                        f.cam.cullingMask = ~((1 << WeatherLayer) | SkyLayers);
                        f.go.transform.position = new Vector3(camPos.x, TopY, camPos.z + dz);
                        if (Mechanism >= 2 && ABStackedWaylith.Ensure())
                        {
                            f.cam.enabled = false;
                            ABStackedWaylith.Requests.Add(new ABStackedWaylith.Request
                            {
                                cam = f.cam, rt = f.rt, clear = sky,
                                minX = r.minX - 2f, maxX = r.maxX + 3f, minZ = r.minZ - 2f, maxZ = r.maxZ + 3f,
                                u0 = f.u0, v0 = f.v0, u1 = f.u1, v1 = f.v1,
                            });
                            ABStackedWaylith.RequestFrame = Time.frameCount;
                        }
                        else if (Mechanism == 1)
                        {
                            f.cam.enabled = false;
                            f.cam.Render();
                        }
                        else
                        {
                            f.cam.enabled = Bisect != 2;
                        }
                    }
                    else
                    {
                        f.cam.enabled = false;
                    }
                    LastFloors++;
                }
                // The floor right below the view, under the viewed floor's terrain.
                DrawImage(floors[viewBand - 1], dim, slot);
                DisableCameras(viewBand, lowest);
            }
            catch (Exception e)
            {
                InBandPass = false;
                ABGuard.Disable(ABGuard.Rendering, e, "stacked rendering");
            }
            LastPassTicks = Stopwatch.GetTimestamp() - start;
            TotalPassTicks += LastPassTicks;
            PassFrames++;
        }

        /// <summary>MapDrawer.DrawMapMesh for one floor's area, without the map-wide layers
        /// (they are drawn once, by the viewed floor's own call).</summary>
        private static void DrawSections(Map map, CellRect view)
        {
            Section[,] sections = Patch_MapDrawer_ABMirrorDirtyUp.SectionsOf(map.mapDrawer);
            if (sections == null)
            {
                return;
            }
            view = view.ExpandedBy(1).ClipInsideMap(map);
            int nx = sections.GetLength(0), nz = sections.GetLength(1);
            // Sun shadows reach a few cells; a section row either side covers them.
            int z0 = Mathf.Max(0, view.minZ / 17 - 1), z1 = Mathf.Min(nz - 1, view.maxZ / 17 + 1);
            int x0 = Mathf.Max(0, view.minX / 17 - 1), x1 = Mathf.Min(nx - 1, view.maxX / 17 + 1);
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

        private static int weatherLayer = -1;

        /// <summary>A render layer the lower floors' cameras leave out. Weather and other
        /// map-wide sky overlays are drawn on it, so they show once, over the viewed floor.</summary>
        internal static int WeatherLayer
        {
            get
            {
                if (weatherLayer < 0)
                {
                    weatherLayer = 29;
                    for (int i = 31; i >= 8; i--)
                    {
                        if (string.IsNullOrEmpty(LayerMask.LayerToName(i)))
                        {
                            weatherLayer = i;
                            break;
                        }
                    }
                }
                return weatherLayer;
            }
        }

        /// <summary>Draws a floor's image one floor up from where it was rendered.</summary>
        private static void DrawImage(Floor f, float dim, int slot)
        {
            if (f == null || f.rt == null || f.mat == null || Bisect == 3)
            {
                return;
            }
            f.mat.color = new Color(dim, dim, dim, 1f);
            if (Crop >= 2 && CropQuad && (f.u0 > 0f || f.v0 > 0f || f.u1 < 1f || f.v1 < 1f))
            {
                if (f.u1 <= f.u0 || f.v1 <= f.v0)
                {
                    return;
                }
                if (f.quad == null)
                {
                    f.quad = MakeQuad(false);
                }
                if (f.qu0 != f.u0 || f.qv0 != f.v0 || f.qu1 != f.u1 || f.qv1 != f.v1)
                {
                    f.quad.uv = new[] { new Vector2(f.u0, f.v0), new Vector2(f.u0, f.v1), new Vector2(f.u1, f.v1), new Vector2(f.u1, f.v0) };
                    f.qu0 = f.u0; f.qv0 = f.v0; f.qu1 = f.u1; f.qv1 = f.v1;
                }
                float w = f.halfW * 2f, h = f.halfH * 2f;
                float x0 = f.centre.x - f.halfW + f.u0 * w, x1 = f.centre.x - f.halfW + f.u1 * w;
                float z0 = f.centre.z - f.halfH + f.v0 * h, z1 = f.centre.z - f.halfH + f.v1 * h;
                Matrix4x4 part = Matrix4x4.TRS(new Vector3((x0 + x1) * 0.5f, QuadY, (z0 + z1) * 0.5f + slot), Quaternion.identity,
                    new Vector3(x1 - x0, 1f, z1 - z0));
                Graphics.DrawMesh(f.quad, part, f.mat, 0);
                return;
            }
            Matrix4x4 m = Matrix4x4.TRS(new Vector3(f.centre.x, QuadY, f.centre.z + slot), Quaternion.identity,
                new Vector3(f.halfW * 2f, 1f, f.halfH * 2f));
            Graphics.DrawMesh(Quad(FlipV), m, f.mat, 0);
        }

        private static void DisableCameras(int from, int lowest = int.MaxValue)
        {
            for (int i = 0; i < floors.Count; i++)
            {
                Floor f = floors[i];
                if (f?.cam != null && (i >= from || i < lowest) && f.cam.enabled)
                {
                    f.cam.enabled = false;
                }
            }
        }

        /// <summary>Bytes held by the render textures (colour and depth).</summary>
        public static long TextureBytes()
        {
            long n = 0;
            foreach (Floor f in floors)
            {
                if (f?.rt != null)
                {
                    n += (long)f.rt.width * f.rt.height * (4 + 5);
                }
            }
            return n;
        }

        public static string Report()
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("stacked on=").Append(On).Append(" mech=").Append(Mechanism).Append(" floors=").Append(LastFloors)
                .Append(" passMs=").Append((LastPassTicks * 1000.0 / Stopwatch.Frequency).ToString("F3"));
            for (int i = 0; i < floors.Count; i++)
            {
                Floor f = floors[i];
                if (f?.rt != null)
                {
                    sb.Append(" [").Append(i).Append(": ").Append(f.rt.width).Append('x').Append(f.rt.height)
                        .Append(" cam=").Append(f.cam.enabled).Append(" at ").Append(f.go.transform.position).Append(']');
                }
            }
            return sb.ToString();
        }

        /// <summary>Rebuilds every section after the switch changes, so the copy layers and the
        /// layers that read the switch come back or go away.</summary>
        public static void Set(bool on)
        {
            if (ABMod.Settings == null || ABMod.Settings.stackedRender == on)
            {
                return;
            }
            ABMod.Settings.stackedRender = on;
            if (!on)
            {
                DisableCameras(0);
            }
            if (Current.ProgramState == ProgramState.Playing)
            {
                foreach (Map map in Find.Maps)
                {
                    map.mapDrawer?.RegenerateEverythingNow();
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

    /// <summary>Runs the lower floors after the viewed floor's dynamic things.</summary>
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

    /// <summary>With stacked rendering the floor below is lit by its own overlay, in its own
    /// image. This floor's overlay leaves its see-through cells out, so they are not darkened a
    /// second time.</summary>
    [HarmonyPatch(typeof(SectionLayer_LightingOverlay), nameof(SectionLayer_LightingOverlay.Regenerate))]
    public static class Patch_LightingOverlay_ABStackedHoles
    {
        private static readonly AccessTools.FieldRef<SectionLayer, Section> SectionRef =
            AccessTools.FieldRefAccess<SectionLayer, Section>("section");

        private static readonly List<int> tris = new List<int>();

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
                int w = rect.Width;
                int firstCentre = (rect.Width + 1) * (rect.Height + 1);
                TerrainGrid grid = map.terrainGrid;
                bool on = ABStacked.On && ABStacked.LightingHoles;
                tris.Clear();
                for (int z = rect.minZ; z <= rect.maxZ; z++)
                {
                    for (int x = rect.minX; x <= rect.maxX; x++)
                    {
                        IntVec3 c = new IntVec3(x, 0, z);
                        if (on && bands.BandOf(c) > 0 && !bands.InGutter(c) && ABBands.ShowsBelow(grid.TerrainAt(c)))
                        {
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
                if (tris.Count != sm.tris.Count || on)
                {
                    sm.tris.Clear();
                    sm.tris.AddRange(tris);
                    sm.mesh.SetTriangles(sm.tris, 0);
                }
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " stacked lighting holes threw: " + e, 762195990);
            }
        }
    }

    /// <summary>The overlay's holes follow this floor's terrain, so a terrain change rebuilds it.</summary>
    [HarmonyPatch(typeof(SectionLayer_LightingOverlay), MethodType.Constructor, new Type[] { typeof(Section) })]
    public static class Patch_LightingOverlay_ABStackedFlags
    {
        private static void Postfix(SectionLayer_LightingOverlay __instance)
        {
            __instance.relevantChangeTypes |= (ulong)MapMeshFlagDefOf.Terrain;
        }
    }

    /// <summary>Map-wide sky overlays (rain, snow, ash) go on a layer the lower floors' cameras
    /// skip: they cover every floor's area on the map, and belong to the view only.</summary>
    [HarmonyPatch(typeof(SkyOverlay), nameof(SkyOverlay.DrawWorldOverlay), new Type[] { typeof(Map), typeof(Material), typeof(float), typeof(int) })]
    public static class Patch_SkyOverlay_ABStackedLayer
    {
        private static void Prefix(ref int layer)
        {
            ABStacked.WeatherDraws++;
            if (layer == 0 && ABStacked.On && ABStacked.WeatherOwnLayer)
            {
                layer = ABStacked.WeatherLayer;
            }
            // Vanilla weather overlays pick their own layer; the lower cameras skip whichever
            // layers the sky overlays were drawn on.
            if (ABStacked.WeatherOwnLayer)
            {
                ABStacked.SkyLayers |= 1 << layer;
            }
        }
    }
}

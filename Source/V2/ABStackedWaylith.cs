using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Brutal.Numerics;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using HarmonyLib;
using RimWorldWaylith.Rendering;
using UnityStubs.Rendering;
using Verse;
using Waylith;
using Waylith.Graphics;
using Waylith.Graphics.Meshes;
using Waylith.Rendering;
using Matrix4x4 = System.Numerics.Matrix4x4;
using Vector3 = System.Numerics.Vector3;

namespace AsAboveSoBelow
{
    /// <summary>Spike: the lower floors' passes, recorded by the mod's own Waylith render
    /// feature on the render thread into the main frame's command buffer, ahead of the map
    /// pass. Each floor's draw list is built on the main thread from the draws captured while
    /// that floor's vanilla drawing ran, plus the frame's other draws that fall in its area.
    ///
    /// Nothing here may run before <see cref="Check"/> has passed: the methods below are
    /// compiled against one Waylith build and fail at their first call on another.</summary>
    public static class ABStackedWaylith
    {
        /// <summary>One lower floor to draw this frame.</summary>
        public sealed class Request
        {
            public UnityEngine.Camera cam;
            public UnityEngine.RenderTexture rt;
            public UnityEngine.Color clear;
            // The floor's slot in the capture lists.
            public int floor;
            // World x and z limits of what the floor needs drawn.
            public float minX, maxX, minZ, maxZ;
            // The part of the target to draw, in 0..1 from the left and from the bottom.
            public float u0, v0, u1, v1;
        }

        public static readonly List<Request> Requests = new List<Request>();
        public static int RequestFrame = -1;

        public const int MaxFloors = 16;

        /// <summary>Leave draws out of a floor's list when their bounds miss its area.</summary>
        public static bool BandFilter = true;

        /// <summary>Each floor's draws go to its own list as they are issued, and never enter
        /// the frame's list. Off: they go to the frame's list and are picked out by bounds.</summary>
        public static bool Capture = true;

        /// <summary>1: also pick out of the frame's list the draws that fall in a lower
        /// floor's area (draws issued once for the whole map, like flecks). 0: leave them out.</summary>
        public static int Strays = 1;

        /// <summary>Record with MeshBatchRenderer.RecordPass, which dispatches instanced draws
        /// and sorts on the render thread. Off: RecordBatch after a main-thread sort.</summary>
        public static bool UsePass = true;

        /// <summary>Depth order from the draw's height. Off: Waylith's TransparentDepthOrder by
        /// reflection (only without capture).</summary>
        public static bool OwnRanks = true;

        /// <summary>Keep section layers' draw items across frames.</summary>
        public static bool Retain = false;

        /// <summary>Probe: walk and filter the frame's list but make no items from it.</summary>
        public static bool WalkOnly = false;

        // Probe counters (ticks).
        public static long CaptureTicks, RecordTicks, FlushTicks, TargetTicks, RankTicks, WalkTicks, MakeTicks, SortTicks, RetainTicks;
        public static int Commands, Captured, Made, Items, PassCount, Instanced, RetainedItems, RetainRebuilds;
        public static string LastError;

        /// <summary>Null until the check has run; empty when every member was found.</summary>
        public static List<string> Missing;
        public static string CheckedBuild = "";

        private static bool installed, failed, told;

        // ---- startup check -------------------------------------------------------------

        private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        private static Type FindType(List<string> missing, string name)
        {
            Type t = AccessTools.TypeByName(name);
            if (t == null)
            {
                missing.Add("type " + name);
            }
            return t;
        }

        private static bool SameParams(ParameterInfo[] ps, string[] names)
        {
            if (ps.Length != names.Length)
            {
                return false;
            }
            for (int i = 0; i < ps.Length; i++)
            {
                Type pt = ps[i].ParameterType;
                string n = pt.IsByRef ? pt.GetElementType().Name : pt.Name;
                if (n != names[i])
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>One line of the list: "Type" alone, "Type f:Member" or "Type p:Member" (a field or a property),
        /// "Type e:Event", "Type m:Method(ParamType,...)" or "Type c:(ParamType,...)".
        /// Parameter types are matched by short name.</summary>
        private static void Need(List<string> missing, string line)
        {
            string[] parts = line.Split(' ');
            Type t = FindType(missing, parts[0]);
            if (t == null || parts.Length < 2)
            {
                return;
            }
            string what = parts[1];
            char kind = what[0];
            string rest = what.Substring(2);
            bool found = false;
            if (kind == 'f' || kind == 'p')
            {
                found = t.GetField(rest, Any) != null || t.GetProperty(rest, Any) != null;
            }
            else if (kind == 'e')
            {
                found = t.GetEvent(rest, Any) != null;
            }
            else
            {
                int open = rest.IndexOf('(');
                string name = rest.Substring(0, open);
                string inner = rest.Substring(open + 1, rest.Length - open - 2);
                string[] names = inner.Length == 0 ? new string[0] : inner.Split(',');
                if (kind == 'c')
                {
                    foreach (ConstructorInfo c in t.GetConstructors(Any))
                    {
                        found |= SameParams(c.GetParameters(), names);
                    }
                }
                else
                {
                    foreach (MethodInfo m in t.GetMethods(Any))
                    {
                        found |= m.Name == name && SameParams(m.GetParameters(), names);
                    }
                }
            }
            if (!found)
            {
                missing.Add(parts[0] + "." + rest);
            }
        }

        // Every Waylith and host member the feature uses, reflected privates included.
        private static readonly string[] Needed =
        {
            "Waylith.EngineApplication p:Instance",
            "Waylith.EngineApplication p:FrameRenderer",
            "Waylith.EngineApplication p:GraphicsDevice",
            "Waylith.EngineApplication p:RenderContext",
            "Waylith.EngineApplication e:BeforeGraphicsShutdown",
            "Waylith.Rendering.FrameRenderer m:GetFeatureCount()",
            "Waylith.Rendering.FrameRenderer m:GetFeatureAt(Int32)",
            "Waylith.Rendering.FrameRenderer m:InsertFeature(Int32,IRenderFeature)",
            "Waylith.Rendering.IRenderFeature p:IsActive",
            "Waylith.Rendering.IRenderFeature p:Passes",
            "Waylith.Rendering.IRenderFeature m:CaptureFrame(FrameTiming)",
            "Waylith.Rendering.IRenderFeature m:OnRenderTargetRebuilt(IRenderTarget)",
            "Waylith.Rendering.IRenderPass p:PassId",
            "Waylith.Rendering.IRenderPass p:Attachment",
            "Waylith.Rendering.IRenderPass p:PreBackbuffer",
            "Waylith.Rendering.IRenderPass m:Record(FrameContext,Object)",
            "Waylith.Rendering.IRenderPass m:OnRenderTargetRebuilt(IRenderTarget)",
            "Waylith.Rendering.FrameContext c:(IRenderContext,FrameResources,CommandBuffer)",
            "Waylith.Rendering.FrameContext p:CommandBuffer",
            "Waylith.Rendering.FrameContext p:Resources",
            "Waylith.Rendering.MeshBatchRenderer c:(GraphicsDevice,IRenderContext,Boolean)",
            "Waylith.Rendering.MeshBatchRenderer m:BeginFrame(FrameContext,Int32)",
            "Waylith.Rendering.MeshBatchRenderer m:RecordBatch(FrameContext,IReadOnlyList`1,CameraView,Nullable`1)",
            "Waylith.Rendering.MeshBatchRenderer m:RecordPass(FrameContext,MeshDrawFrame,Byte,Nullable`1,String,Int32,Int32,Int32,Boolean)",
            "Waylith.Rendering.MeshBatchRenderer m:OnRenderContextRebuilt(IRenderContext)",
            "Waylith.Rendering.MeshBatchRenderer m:Dispose()",
            "Waylith.Rendering.MeshDrawFrame m:Rent(Int32,CameraView,List`1,List`1,Vector3)",
            "Waylith.Rendering.MeshDrawFrame m:RentList()",
            "Waylith.Rendering.MeshDrawFrame m:Dispose()",
            "Waylith.Rendering.MeshDrawSubmission m:CaptureFlushedSnapshot(GraphicsDevice)",
            "Waylith.Rendering.MeshDrawSubmission m:BeginCapture(List`1)",
            "Waylith.Rendering.MeshDrawSubmission p:DrawItemMaker",
            "Waylith.Rendering.MeshDrawSubmissionSnapshot p:Commands",
            "Waylith.Rendering.MeshDrawSubmissionSnapshot p:CommandCount",
            "Waylith.Rendering.MeshDrawSubmissionSnapshot p:PropertyArena",
            "Waylith.Rendering.MeshDrawSubmissionSnapshot p:PersistentSources",
            "Waylith.Rendering.PersistentDrawCallSource p:DrawItemsReadOnly",
            "Waylith.Rendering.DrawItemFactory m:TryMake(MeshDrawCommand,DrawPropertyArena,String,Int32,String,UInt16)",
            "Waylith.Rendering.FinalDrawItem m:Return(FinalDrawItem)",
            "Waylith.Rendering.FinalDrawItem p:PassId",
            "Waylith.Rendering.FinalDrawItem p:Layer",
            "Waylith.Rendering.FinalDrawItem p:Mesh",
            "Waylith.Rendering.FinalDrawItem p:Instancing",
            "Waylith.Rendering.MeshDrawGeometry p:IndexStream",
            "Waylith.Rendering.MeshDrawCommand p:Mesh",
            "Waylith.Rendering.MeshDrawCommand p:Material",
            "Waylith.Rendering.MeshDrawCommand p:Matrix",
            "Waylith.Rendering.MeshDrawCommand p:SubmeshIndex",
            "Waylith.Rendering.MeshDrawCommand p:PassId",
            "Waylith.Rendering.MeshDrawCommand p:Layer",
            "Waylith.Rendering.MeshDrawCommand p:Instancing",
            "Waylith.Rendering.MeshDrawCommand p:RenderQueueOverride",
            "Waylith.Rendering.MeshDrawCommand p:PropertyRange",
            "Waylith.Rendering.DrawPropertyRange p:IsEmpty",
            "Waylith.Rendering.InstancedDrawInfo p:SortCentre",
            "Waylith.Rendering.Material p:RenderQueue",
            "Waylith.Rendering.DrawSortKeyComparer f:Instance",
            "Waylith.Rendering.CameraView p:View",
            "Waylith.Graphics.Meshes.Mesh p:Bounds",
            "Waylith.Graphics.Meshes.Mesh p:CpuStorage",
            "Waylith.Graphics.Meshes.Mesh p:GpuResource",
            "Waylith.Graphics.Meshes.GpuMeshResource p:IndexBuffer",
            "Waylith.Graphics.Meshes.SubMesh p:Bounds",
            "Waylith.Graphics.Meshes.MeshBounds p:IsEmpty",
            "Waylith.Graphics.GraphicsDevice m:WaitIdleAndRun(Action)",
            "UnityStubs.Rendering.CameraViewFactory m:GetView(Camera)",
            "UnityStubs.Rendering.CameraTextureRenderer p:Current",
            "RimWorldWaylith.Rendering.MapRenderFeature",
            "RimWorldWaylith.Rendering.RenderPassIds f:MapMain",
            "RimWorldWaylith.Rendering.RenderPassIds f:WaterDepth",
            "RimWorldWaylith.Rendering.CameraTextureBaker m:GetOrCreateTarget(RenderTexture)",
            "RimWorldWaylith.Rendering.CameraTextureBaker+TargetResources f:ClearRenderPass",
            "RimWorldWaylith.Rendering.CameraTextureBaker+TargetResources f:Framebuffer",
            "RimWorldWaylith.Rendering.CameraTextureBaker+TargetResources f:Width",
            "RimWorldWaylith.Rendering.CameraTextureBaker+TargetResources f:Height",
            "RimWorldWaylith.Rendering.OffscreenRenderContext c:(IRenderContext,VkRenderPass,VkExtent2D)",
            "RimWorldWaylith.Rendering.TransparentDepthOrder m:Compute(MeshDrawCommand[],Int32,Matrix4x4)",
            "RimWorldWaylith.Rendering.TransparentDepthOrder f:ranks",
        };

        /// <summary>Looks up every engine member the feature uses, once, by name. True when
        /// all are there. Uses reflection only, so it is safe on any build.</summary>
        public static bool Check()
        {
            if (Missing != null)
            {
                return Missing.Count == 0;
            }
            var missing = new List<string>();
            try
            {
                foreach (string line in Needed)
                {
                    Need(missing, line);
                }
                Type app = AccessTools.TypeByName("Waylith.EngineApplication");
                if (app != null)
                {
                    CheckedBuild = app.Assembly.GetName().Name + " " + app.Assembly.ManifestModule.ModuleVersionId.ToString("N").Substring(0, 8);
                }
            }
            catch (Exception e)
            {
                missing.Add("check threw: " + e.GetType().Name + ": " + e.Message);
            }
            Missing = missing;
            if (missing.Count > 0)
            {
                Log.Error("[AASB] Stacked rendering is off: this game build's renderer (" + CheckedBuild + ", RimWorld "
                    + RimWorld.VersionControl.CurrentVersionStringWithRev + ") lacks " + missing.Count
                    + " member(s) the mod needs. Lower floors will not be drawn. Missing: " + string.Join("; ", missing));
            }
            return missing.Count == 0;
        }

        /// <summary>Tells the player, once per session, why the floors below are blank.</summary>
        public static void TellPlayer()
        {
            if (told || Missing == null || Missing.Count == 0 || Find.WindowStack == null)
            {
                return;
            }
            told = true;
            string text = "As Above, So Below cannot draw the floors below on this game build.\n\n"
                + "RimWorld " + RimWorld.VersionControl.CurrentVersionStringWithRev + " is missing " + Missing.Count
                + " renderer member(s) the mod needs, for example:\n" + string.Join("\n", Missing.GetRange(0, Math.Min(6, Missing.Count)))
                + "\n\nOpen-air cells will show nothing below them. Update the game or the mod. The full list is in the log.";
            Find.WindowStack.Add(new Dialog_MessageBox(text));
        }

        public static bool Ensure()
        {
            if (installed)
            {
                return true;
            }
            if (failed)
            {
                return false;
            }
            if (!Check())
            {
                failed = true;
                return false;
            }
            try
            {
                Install();
                installed = true;
                return true;
            }
            catch (Exception e)
            {
                failed = true;
                LastError = e.ToString();
                Missing.Add("install threw: " + e.GetType().Name + ": " + e.Message);
                Log.Error("[AASB] Stacked rendering is off: its render feature could not be installed. Lower floors will not be drawn. " + e);
                return false;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Install()
        {
            State.Install();
        }

        // ---- calls from the floor loop (main thread) -----------------------------------

        /// <summary>Clears the floors' lists at the start of a frame's lower-floor drawing.</summary>
        public static void BeginFrame()
        {
            if (installed)
            {
                State.BeginFrame();
            }
        }

        /// <summary>Sends the draws issued from now on to floor <paramref name="floor"/>'s list.</summary>
        public static void BeginFloor(int floor)
        {
            if (installed && Capture)
            {
                State.BeginFloor(floor);
            }
        }

        public static void EndFloor()
        {
            if (installed && Capture)
            {
                State.EndFloor();
            }
        }

        /// <summary>Draws a section for a floor, keeping what its plain layers draw across
        /// frames. False when the caller should draw it the vanilla way.</summary>
        public static bool DrawSectionRetained(Section section, int floor)
        {
            if (!installed || !Capture || !Retain)
            {
                return false;
            }
            return State.DrawSectionRetained(section, floor);
        }

        public static void SectionChanged(Section section)
        {
            if (installed)
            {
                State.SectionChanged(section);
            }
        }

        // ---- everything below touches engine types ---------------------------------------

        private static class State
        {
            public static Feature feature;
            public static readonly List<MeshDrawCommand>[] lists = new List<MeshDrawCommand>[MaxFloors];
            public static readonly List<Entry>[] used = new List<Entry>[MaxFloors];
            public static readonly Dictionary<Section, Entry> entries = new Dictionary<Section, Entry>();
            public static readonly Dictionary<Type, bool> plain = new Dictionary<Type, bool>();
            public static readonly List<(int frame, FinalDrawItem[] items)> retired = new List<(int, FinalDrawItem[])>();
            public static int current = -1;

            public static readonly AccessTools.FieldRef<Section, List<SectionLayer>> LayersOf =
                AccessTools.FieldRefAccess<Section, List<SectionLayer>>("layers");
            public static readonly AccessTools.FieldRef<Section, bool> AnyDirty =
                AccessTools.FieldRefAccess<Section, bool>("anyLayerDirty");
            public static readonly Action<Section> RegenerateDirty =
                AccessTools.MethodDelegate<Action<Section>>(AccessTools.Method(typeof(Section), "RegenerateDirtyLayers"));

            public static void Install()
            {
                EngineApplication app = EngineApplication.Instance;
                CameraTextureBaker baker = CameraTextureRenderer.Current as CameraTextureBaker;
                if (app == null || baker == null)
                {
                    throw new InvalidOperationException("no engine application or texture baker");
                }
                FrameRenderer fr = app.FrameRenderer;
                int at = -1;
                for (int i = 0; i < fr.GetFeatureCount(); i++)
                {
                    if (fr.GetFeatureAt(i) is MapRenderFeature)
                    {
                        at = i;
                        break;
                    }
                }
                if (at < 0)
                {
                    throw new InvalidOperationException("no map render feature");
                }
                for (int i = 0; i < MaxFloors; i++)
                {
                    lists[i] = new List<MeshDrawCommand>(1024);
                    used[i] = new List<Entry>(128);
                }
                feature = new Feature(app.GraphicsDevice, app.RenderContext, baker);
                // Ahead of the map feature, so the images exist before the map pass samples them.
                fr.InsertFeature(at, feature);
                Feature made = feature;
                app.BeforeGraphicsShutdown += _ => made.Shutdown();
            }

            public static void BeginFrame()
            {
                for (int i = 0; i < MaxFloors; i++)
                {
                    lists[i].Clear();
                    used[i].Clear();
                }
                current = -1;
            }

            public static void BeginFloor(int floor)
            {
                current = floor;
                MeshDrawSubmission.BeginCapture(lists[floor]);
            }

            public static void EndFloor()
            {
                current = -1;
                MeshDrawSubmission.BeginCapture(null);
            }

            public static void SectionChanged(Section section)
            {
                if (entries.TryGetValue(section, out Entry e))
                {
                    e.dirty = true;
                }
            }

            /// <summary>A layer whose DrawLayer only submits its sub-meshes as they are.</summary>
            private static bool Plain(SectionLayer layer)
            {
                Type t = layer.GetType();
                if (!plain.TryGetValue(t, out bool yes))
                {
                    Type declared = t.GetMethod("DrawLayer", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null)?.DeclaringType;
                    // SectionLayer_Things only adds debug and cutscene conditions, checked below.
                    yes = declared == typeof(MapDrawLayer) || declared == typeof(SectionLayer_Things);
                    plain[t] = yes;
                }
                if (yes && layer is SectionLayer_Things)
                {
                    return DebugViewSettings.drawThingsPrinted && !Verse.WorldComponent_GravshipController.CutsceneInProgress;
                }
                return yes;
            }

            public static bool DrawSectionRetained(Section section, int floor)
            {
                if (AnyDirty(section))
                {
                    RegenerateDirty(section);
                }
                List<SectionLayer> layers = LayersOf(section);
                int n = layers.Count;
                if (n > 64)
                {
                    return false;
                }
                ulong sig = 0;
                for (int i = 0; i < n; i++)
                {
                    SectionLayer layer = layers[i];
                    if (Plain(layer) && layer.Visible)
                    {
                        sig |= 1UL << i;
                    }
                }
                if (!entries.TryGetValue(section, out Entry e))
                {
                    e = new Entry();
                    entries[section] = e;
                }
                if (e.dirty || e.sig != sig)
                {
                    Retire(e);
                    e.cmds.Clear();
                    MeshDrawSubmission.BeginCapture(e.cmds);
                    try
                    {
                        for (int i = 0; i < n; i++)
                        {
                            if ((sig & (1UL << i)) != 0)
                            {
                                layers[i].DrawLayer();
                            }
                        }
                    }
                    finally
                    {
                        MeshDrawSubmission.BeginCapture(lists[floor]);
                    }
                    e.live = false;
                    for (int i = 0; i < e.cmds.Count; i++)
                    {
                        // Per-draw properties live in the frame's arena, so they can't be kept.
                        if (!e.cmds[i].PropertyRange.IsEmpty || e.cmds[i].Instancing != null)
                        {
                            e.live = true;
                            break;
                        }
                    }
                    e.dirty = false;
                    e.sig = sig;
                    RetainRebuilds++;
                }
                if (e.live)
                {
                    return false;
                }
                for (int i = 0; i < n; i++)
                {
                    if ((sig & (1UL << i)) == 0)
                    {
                        layers[i].DrawLayer();
                    }
                }
                e.lastFrame = UnityEngine.Time.frameCount;
                used[floor].Add(e);
                return true;
            }

            public static void Retire(Entry e)
            {
                if (e.items != null)
                {
                    // Frames in flight may still draw them.
                    retired.Add((UnityEngine.Time.frameCount, e.items));
                    e.items = null;
                }
            }
        }

        /// <summary>What a section's plain layers draw, kept until the section regenerates.</summary>
        private sealed class Entry
        {
            public readonly List<MeshDrawCommand> cmds = new List<MeshDrawCommand>();
            public FinalDrawItem[] items;
            public string keywords;
            public bool dirty = true, live;
            public ulong sig;
            public int lastFrame;
        }

        private sealed class FloorPass
        {
            public List<FinalDrawItem> items, kept;
            public MeshDrawFrame frame;
            public CameraView view;
            public VkRenderPass clearPass;
            public VkFramebuffer framebuffer;
            public IRenderContext offscreen;
            public MeshBatchRenderer renderer;
            public int width, height;
            public VkRect2D area;
            public UnityEngine.Color clear;
        }

        private sealed class Payload : IDisposable
        {
            public readonly List<FloorPass> floors = new List<FloorPass>();
            public Vector3 sun;
            public int frameNumber;
            private int disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) != 0)
                {
                    return;
                }
                for (int i = 0; i < floors.Count; i++)
                {
                    // Returns the frame's own items; kept ones stay with their sections.
                    floors[i].frame?.Dispose();
                }
                floors.Clear();
            }
        }

        private sealed class Pass : IRenderPass
        {
            private readonly Feature owner;

            public Pass(Feature owner)
            {
                this.owner = owner;
            }

            public byte PassId => RenderPassIds.MapMain;

            public PassAttachment Attachment => null;

            public bool PreBackbuffer => true;

            public void Record(in FrameContext ctx, object featurePayload)
            {
                if (featurePayload is Payload p)
                {
                    long start = Stopwatch.GetTimestamp();
                    owner.RecordFloors(ctx.CommandBuffer, ctx.Resources, p);
                    Interlocked.Add(ref RecordTicks, Stopwatch.GetTimestamp() - start);
                }
            }

            public void OnRenderTargetRebuilt(IRenderTarget target)
            {
            }

            public void Dispose()
            {
            }
        }

        private sealed class Feature : IRenderFeature
        {
            private readonly GraphicsDevice gd;
            private readonly IRenderContext rc;
            private readonly CameraTextureBaker baker;
            private readonly IRenderPass[] passes;
            private bool active;

            // One renderer per floor: a renderer's per-frame buffers belong to one pass a
            // frame. A slot is filled on the main thread before the first payload that uses it
            // is handed over, and the array never moves.
            private readonly MeshBatchRenderer[] renderers = new MeshBatchRenderer[MaxFloors];
            private int frameCounter;

            private static readonly Type offscreenType = AccessTools.TypeByName("RimWorldWaylith.Rendering.OffscreenRenderContext");
            private static readonly Type orderType = AccessTools.TypeByName("RimWorldWaylith.Rendering.TransparentDepthOrder");
            private static readonly MethodInfo orderCompute = AccessTools.Method(orderType, "Compute");
            private static readonly FieldInfo orderRanks = AccessTools.Field(orderType, "ranks");
            private static readonly MethodInfo getTarget = AccessTools.Method(typeof(CameraTextureBaker), "GetOrCreateTarget");
            private static readonly Type targetType = AccessTools.Inner(typeof(CameraTextureBaker), "TargetResources");
            private static readonly FieldInfo tClearPass = AccessTools.Field(targetType, "ClearRenderPass");
            private static readonly FieldInfo tFramebuffer = AccessTools.Field(targetType, "Framebuffer");
            private static readonly FieldInfo tWidth = AccessTools.Field(targetType, "Width");
            private static readonly FieldInfo tHeight = AccessTools.Field(targetType, "Height");

            private readonly object order = Activator.CreateInstance(orderType, true);
            private readonly object[] orderArgs = new object[3];
            private readonly object[] targetArgs = new object[1];
            private readonly Dictionary<object, IRenderContext> offscreen = new Dictionary<object, IRenderContext>();
            private readonly Dictionary<Material, int> touched = new Dictionary<Material, int>();

            // Draws from the frame's list sort after a floor's own.
            private const int StrayOrder = 1 << 17;
            private const int LiveOrder = 1 << 12;

            public Feature(GraphicsDevice gd, IRenderContext rc, CameraTextureBaker baker)
            {
                this.gd = gd;
                this.rc = rc;
                this.baker = baker;
                passes = new IRenderPass[] { new Pass(this) };
            }

            public bool IsActive => active;

            public IReadOnlyList<IRenderPass> Passes => passes;

            public void OnRenderTargetRebuilt(IRenderTarget renderTarget)
            {
                if (renderTarget is IRenderContext context)
                {
                    for (int i = 0; i < renderers.Length; i++)
                    {
                        Volatile.Read(ref renderers[i])?.OnRenderContextRebuilt(context);
                    }
                }
            }

            /// <summary>Frees the renderers before the engine tears the graphics device down.</summary>
            public void Shutdown()
            {
                gd.WaitIdleAndRun(() =>
                {
                    for (int i = 0; i < renderers.Length; i++)
                    {
                        renderers[i]?.Dispose();
                        renderers[i] = null;
                    }
                });
            }

            public object CaptureFrame(in FrameTiming timing)
            {
                active = false;
                if (ABStacked.Mechanism != 2 || Requests.Count == 0 || RequestFrame != UnityEngine.Time.frameCount)
                {
                    return null;
                }
                long start = Stopwatch.GetTimestamp();
                Payload p = null;
                try
                {
                    p = Build();
                    if (p == null || p.floors.Count == 0)
                    {
                        p?.Dispose();
                        return null;
                    }
                    active = true;
                    CaptureTicks += Stopwatch.GetTimestamp() - start;
                    return p;
                }
                catch (Exception e)
                {
                    p?.Dispose();
                    LastError = e.ToString();
                    Log.ErrorOnce("[AASB] stacked rendering capture failed: " + e, 0x5ab57ac);
                    return null;
                }
            }

            /// <summary>Order among see-through draws, from the height of the draw's sort
            /// point: the floors' cameras look straight down, so height is depth. Follows the
            /// host's TransparentDepthOrder (same sort point, same 1/4096 step), but as an
            /// absolute value, so items made in different frames compare.</summary>
            private static ushort Rank(in MeshDrawCommand c)
            {
                int queue = c.RenderQueueOverride > 0 ? c.RenderQueueOverride : c.Material.RenderQueue;
                if (queue <= 2500)
                {
                    return 0;
                }
                float y;
                Vector3? centre = c.Instancing?.SortCentre;
                if (centre.HasValue)
                {
                    y = centre.GetValueOrDefault().Y;
                }
                else
                {
                    MeshBounds whole = c.Mesh.Bounds;
                    MeshBounds b = whole;
                    bool sectionSubmesh = false;
                    SubMesh[] subs = c.Mesh.CpuStorage.SubMeshes;
                    if ((uint)c.SubmeshIndex < (uint)subs.Length)
                    {
                        MeshBounds sb = subs[c.SubmeshIndex].Bounds;
                        if (!sb.IsEmpty && (sb.MinX != 0f || sb.MinY != 0f || sb.MinZ != 0f || sb.MaxX != 0f || sb.MaxY != 0f || sb.MaxZ != 0f))
                        {
                            sectionSubmesh = whole.MinY != sb.MinY || whole.MaxY != sb.MaxY;
                            b = sb;
                        }
                    }
                    float ly = sectionSubmesh ? b.MinY : (b.MinY + b.MaxY) * 0.5f;
                    Matrix4x4 m = c.Matrix;
                    y = m.M21 * ((b.MinX + b.MaxX) * 0.5f) + m.M22 * ly + m.M23 * ((b.MinZ + b.MaxZ) * 0.5f) + m.M24;
                }
                float r = (y + 0.25f) * 4096f;
                if (!(r > 0f))
                {
                    return 0;
                }
                return r >= 65535f ? (ushort)65535 : (ushort)(r + 0.5f);
            }

            private Payload Build()
            {
                long t0 = Stopwatch.GetTimestamp();
                MeshDrawSubmissionSnapshot snap = MeshDrawSubmission.CaptureFlushedSnapshot(gd);
                DrawItemFactory maker = MeshDrawSubmission.DrawItemMaker;
                if (maker == null)
                {
                    return null;
                }
                // The first feature to ask pays for the frame's texture and mesh uploads; the
                // map feature would otherwise.
                long tf = Stopwatch.GetTimestamp();
                FlushTicks += tf - t0;
                t0 = tf;
                var p = new Payload { frameNumber = ++frameCounter };
                p.sun = Vector3.UnitY;
                if (UnityEngine.Shader.TryGetGlobalVector(ShaderPropertyIDs.MapSunLightDirection, out UnityEngine.Vector4 s))
                {
                    p.sun = new Vector3(s.x, s.y, s.z);
                }
                int n = Math.Min(Requests.Count, MaxFloors);
                for (int i = 0; i < n; i++)
                {
                    Request q = Requests[i];
                    targetArgs[0] = q.rt;
                    object res = getTarget.Invoke(baker, targetArgs);
                    if (res == null)
                    {
                        break;
                    }
                    var f = new FloorPass
                    {
                        items = MeshDrawFrame.RentList(),
                        kept = MeshDrawFrame.RentList(),
                        view = CameraViewFactory.GetView(q.cam),
                        clearPass = (VkRenderPass)tClearPass.GetValue(res),
                        framebuffer = (VkFramebuffer)tFramebuffer.GetValue(res),
                        width = (int)tWidth.GetValue(res),
                        height = (int)tHeight.GetValue(res),
                        clear = q.clear,
                    };
                    f.frame = MeshDrawFrame.Rent(p.frameNumber, f.view, f.items, f.kept, p.sun);
                    if (!offscreen.TryGetValue(res, out f.offscreen))
                    {
                        f.offscreen = (IRenderContext)Activator.CreateInstance(offscreenType, rc, f.clearPass,
                            new VkExtent2D { Width = f.width, Height = f.height });
                        offscreen[res] = f.offscreen;
                    }
                    if (renderers[i] == null)
                    {
                        Volatile.Write(ref renderers[i], new MeshBatchRenderer(gd, rc, false));
                    }
                    f.renderer = renderers[i];
                    int x = Math.Clamp((int)MathF.Floor(q.u0 * f.width), 0, f.width);
                    int x1 = Math.Clamp((int)MathF.Ceiling(q.u1 * f.width), 0, f.width);
                    int y = Math.Clamp((int)MathF.Floor((1f - q.v1) * f.height), 0, f.height);
                    int y1 = Math.Clamp((int)MathF.Ceiling((1f - q.v0) * f.height), 0, f.height);
                    f.area = new VkRect2D
                    {
                        Offset = new VkOffset2D { X = x, Y = y },
                        Extent = new VkExtent2D { Width = Math.Max(0, x1 - x), Height = Math.Max(0, y1 - y) },
                    };
                    p.floors.Add(f);
                }
                n = p.floors.Count;
                long t1 = Stopwatch.GetTimestamp();
                TargetTicks += t1 - t0;
                if (n == 0)
                {
                    return p;
                }

                string keywords = UnityEngine.Shader.GlobalKeywordKey;
                int mask = ~((1 << ABStacked.WeatherLayer) | ABStacked.SkyLayers);
                byte water = RenderPassIds.WaterDepth;
                DrawPropertyArena arena = snap.PropertyArena;
                int made = 0, captured = 0, instanced = 0, keptCount = 0;

                // The floors' own draws, in the order they were issued.
                if (Capture)
                {
                    for (int k = 0; k < n; k++)
                    {
                        List<MeshDrawCommand> list = State.lists[Requests[k].floor];
                        List<FinalDrawItem> items = p.floors[k].items;
                        int count = list.Count;
                        captured += count;
                        for (int i = 0; i < count; i++)
                        {
                            MeshDrawCommand c = list[i];
                            if (c.PassId == water || ((1 << c.Layer) & mask) == 0)
                            {
                                continue;
                            }
                            FinalDrawItem item = maker.TryMake(in c, arena, keywords, LiveOrder + i, null, Rank(in c));
                            if (item != null)
                            {
                                made++;
                                if (c.Instancing != null) instanced++;
                                items.Add(item);
                            }
                        }
                    }
                }
                long t2 = Stopwatch.GetTimestamp();
                MakeTicks += t2 - t1;

                // Section layers kept from earlier frames.
                if (Capture && Retain)
                {
                    int frame = UnityEngine.Time.frameCount;
                    for (int k = 0; k < n; k++)
                    {
                        List<Entry> used = State.used[Requests[k].floor];
                        List<FinalDrawItem> kept = p.floors[k].kept;
                        for (int j = 0; j < used.Count; j++)
                        {
                            Entry e = used[j];
                            List<MeshDrawCommand> cmds = e.cmds;
                            int count = cmds.Count;
                            FinalDrawItem[] items = e.items;
                            bool remake = items == null || items.Length != count || e.keywords != keywords;
                            for (int i = 0; i < count && !remake; i++)
                            {
                                // A mesh uploaded again has new buffers; so has one that had none.
                                FinalDrawItem it = items[i];
                                GpuMeshBuffer now = cmds[i].Mesh.GpuResource.IndexBuffer;
                                remake = it == null ? now != null : it.Mesh.IndexStream != now;
                            }
                            if (remake)
                            {
                                State.Retire(e);
                                items = new FinalDrawItem[count];
                                for (int i = 0; i < count; i++)
                                {
                                    MeshDrawCommand c = cmds[i];
                                    if (c.PassId != water && ((1 << c.Layer) & mask) != 0)
                                    {
                                        items[i] = maker.TryMake(in c, arena, keywords, i, null, Rank(in c));
                                    }
                                }
                                e.items = items;
                                e.keywords = keywords;
                            }
                            for (int i = 0; i < count; i++)
                            {
                                FinalDrawItem it = items[i];
                                if (it != null)
                                {
                                    kept.Add(it);
                                    // A kept item reads its material through the shared binding, which
                                    // the factory refreshes only when asked for that material.
                                    Material mat = cmds[i].Material;
                                    if (!touched.TryGetValue(mat, out int at) || at != frame)
                                    {
                                        touched[mat] = frame;
                                        MeshDrawCommand c = cmds[i];
                                        FinalDrawItem probe = maker.TryMake(in c, arena, keywords, 0, null, 0);
                                        if (probe != null)
                                        {
                                            FinalDrawItem.Return(probe);
                                        }
                                    }
                                }
                            }
                            keptCount += count;
                        }
                    }
                    // Items no frame in flight can still be drawing.
                    for (int i = State.retired.Count - 1; i >= 0; i--)
                    {
                        if (frame - State.retired[i].frame > 4)
                        {
                            foreach (FinalDrawItem it in State.retired[i].items)
                            {
                                if (it != null) FinalDrawItem.Return(it);
                            }
                            State.retired.RemoveAt(i);
                        }
                    }
                    if (frame % 600 == 0)
                    {
                        List<Section> drop = null;
                        foreach (KeyValuePair<Section, Entry> kv in State.entries)
                        {
                            if (frame - kv.Value.lastFrame > 600)
                            {
                                (drop ?? (drop = new List<Section>())).Add(kv.Key);
                            }
                        }
                        if (drop != null)
                        {
                            foreach (Section sec in drop)
                            {
                                State.Retire(State.entries[sec]);
                                State.entries.Remove(sec);
                            }
                        }
                    }
                }
                long t3 = Stopwatch.GetTimestamp();
                RetainTicks += t3 - t2;

                // Draws issued for the whole map, picked out by where they are.
                MeshDrawCommand[] commands = snap.Commands;
                int total = snap.CommandCount;
                ushort[] ranks = null;
                if (!OwnRanks && !Capture)
                {
                    // The floors' cameras all look straight down from one height, so one depth
                    // order serves every floor.
                    orderArgs[0] = commands;
                    orderArgs[1] = total;
                    orderArgs[2] = p.floors[0].view.View;
                    orderCompute.Invoke(order, orderArgs);
                    ranks = (ushort[])orderRanks.GetValue(order);
                }
                long t4 = Stopwatch.GetTimestamp();
                RankTicks += t4 - t3;
                if (Strays == 1 || !Capture)
                {
                    bool filter = BandFilter;
                    bool walkOnly = WalkOnly;
                    for (int i = 0; i < total; i++)
                    {
                        ref MeshDrawCommand c = ref commands[i];
                        if (c.PassId == water || ((1 << c.Layer) & mask) == 0)
                        {
                            continue;
                        }
                        bool bounded = false;
                        float minX = 0f, maxX = 0f, minZ = 0f, maxZ = 0f;
                        if (filter)
                        {
                            if (c.Instancing == null)
                            {
                                bounded = WorldXZ(in c, out minX, out maxX, out minZ, out maxZ);
                            }
                            else if (c.Instancing.SortCentre.HasValue)
                            {
                                Vector3 at = c.Instancing.SortCentre.GetValueOrDefault();
                                minX = maxX = at.X;
                                minZ = maxZ = at.Z;
                                bounded = true;
                            }
                        }
                        for (int k = 0; k < n; k++)
                        {
                            Request q = Requests[k];
                            if (bounded && (maxZ < q.minZ || minZ > q.maxZ || maxX < q.minX || minX > q.maxX))
                            {
                                continue;
                            }
                            if (walkOnly)
                            {
                                continue;
                            }
                            FinalDrawItem item = maker.TryMake(in c, arena, keywords, StrayOrder + i, null, ranks != null ? ranks[i] : Rank(in c));
                            if (item != null)
                            {
                                made++;
                                if (c.Instancing != null) instanced++;
                                p.floors[k].items.Add(item);
                            }
                        }
                    }
                    for (int j = 0; j < snap.PersistentSources.Count; j++)
                    {
                        IReadOnlyList<FinalDrawItem> persistent = snap.PersistentSources[j].DrawItemsReadOnly;
                        for (int k = 0; k < persistent.Count; k++)
                        {
                            FinalDrawItem d = persistent[k];
                            if (d.PassId != water && ((1 << d.Layer) & mask) != 0)
                            {
                                for (int f = 0; f < n; f++)
                                {
                                    p.floors[f].kept.Add(d);
                                }
                            }
                        }
                    }
                }
                long t5 = Stopwatch.GetTimestamp();
                WalkTicks += t5 - t4;
                int count2 = 0;
                for (int k = 0; k < n; k++)
                {
                    if (!UsePass)
                    {
                        // RecordBatch draws the list as it is.
                        p.floors[k].items.AddRange(p.floors[k].kept);
                        p.floors[k].kept.Clear();
                        p.floors[k].items.Sort(DrawSortKeyComparer.Instance);
                    }
                    count2 += p.floors[k].items.Count + p.floors[k].kept.Count;
                }
                SortTicks += Stopwatch.GetTimestamp() - t5;
                Commands = total;
                Captured = captured;
                Made = made;
                Items = count2;
                Instanced = instanced;
                RetainedItems = keptCount;
                PassCount = n;
                return p;
            }

            /// <summary>The world x and z limits of a draw, from its mesh bounds and matrix.
            /// False when the mesh has no usable bounds.</summary>
            private static bool WorldXZ(in MeshDrawCommand c, out float minX, out float maxX, out float minZ, out float maxZ)
            {
                minX = minZ = float.MaxValue;
                maxX = maxZ = float.MinValue;
                MeshBounds b = c.Mesh.Bounds;
                SubMesh[] subs = c.Mesh.CpuStorage.SubMeshes;
                if ((uint)c.SubmeshIndex < (uint)subs.Length)
                {
                    MeshBounds sb = subs[c.SubmeshIndex].Bounds;
                    if (!sb.IsEmpty && (sb.MinX != 0f || sb.MinZ != 0f || sb.MaxX != 0f || sb.MaxZ != 0f))
                    {
                        b = sb;
                    }
                }
                if (b.IsEmpty || !(b.MaxX >= b.MinX) || !(b.MaxZ >= b.MinZ) || float.IsInfinity(b.MaxX) || float.IsInfinity(b.MinX))
                {
                    return false;
                }
                Matrix4x4 m = c.Matrix;
                for (int i = 0; i < 8; i++)
                {
                    float x = (i & 1) == 0 ? b.MinX : b.MaxX;
                    float y = (i & 2) == 0 ? b.MinY : b.MaxY;
                    float z = (i & 4) == 0 ? b.MinZ : b.MaxZ;
                    float wx = m.M11 * x + m.M12 * y + m.M13 * z + m.M14;
                    float wz = m.M31 * x + m.M32 * y + m.M33 * z + m.M34;
                    if (wx < minX) minX = wx;
                    if (wx > maxX) maxX = wx;
                    if (wz < minZ) minZ = wz;
                    if (wz > maxZ) maxZ = wz;
                }
                return !float.IsNaN(minX) && !float.IsNaN(minZ);
            }

            /// <summary>Records every floor's pass, deepest first, on the render thread. Each
            /// pass leaves its image ready to sample, so the next pass, and the map pass, can
            /// read it.</summary>
            public unsafe void RecordFloors(CommandBuffer cb, FrameResources resources, Payload p)
            {
                for (int i = 0; i < p.floors.Count; i++)
                {
                    FloorPass f = p.floors[i];
                    if (f.area.Extent.Width == 0 || f.area.Extent.Height == 0 || f.renderer == null)
                    {
                        continue;
                    }
                    FrameContext fc = new FrameContext(f.offscreen, resources, cb);
                    MeshBatchRenderer r = f.renderer;
                    if (UsePass)
                    {
                        // RecordPass merges the kept list by sort key, so it has to be in order.
                        f.kept.Sort(DrawSortKeyComparer.Instance);
                    }
                    else
                    {
                        r.BeginFrame(in fc, p.frameNumber);
                    }
                    VkClearValue* clear = stackalloc VkClearValue[2];
                    clear[0] = new VkClearValue
                    {
                        Color = new VkClearColorValue { Float32 = new float4(f.clear.r, f.clear.g, f.clear.b, f.clear.a) },
                    };
                    clear[1] = new VkClearValue
                    {
                        DepthStencil = new VkClearDepthStencilValue { Depth = 0f, Stencil = 0 },
                    };
                    cb.BeginRenderPass(new VkRenderPassBeginInfo
                    {
                        RenderPass = f.clearPass,
                        Framebuffer = f.framebuffer,
                        RenderArea = f.area,
                        ClearValueCount = 2,
                        ClearValues = clear,
                    }, VkSubpassContents.Inline);
                    // The whole target as the viewport, so the image lines up with the view;
                    // only the needed part is drawn.
                    cb.SetViewport(0, new ReadOnlySpan<VkViewport>(new VkViewport
                    {
                        X = 0f,
                        Y = 0f,
                        Width = f.width,
                        Height = f.height,
                        MinDepth = 0f,
                        MaxDepth = 1f,
                    }));
                    cb.SetScissor(0, new ReadOnlySpan<VkRect2D>(f.area));
                    if (UsePass)
                    {
                        r.RecordPass(in fc, f.frame, RenderPassIds.MapMain, null, null, int.MinValue, int.MaxValue, -1, true);
                    }
                    else
                    {
                        r.RecordBatch(in fc, f.items, f.view, p.sun);
                    }
                    cb.EndRenderPass();
                }
            }
        }
    }

    /// <summary>Kept section items go stale when their section's layers regenerate.</summary>
    [HarmonyPatch]
    public static class Patch_Section_ABStackedRetain
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(Section), "RegenerateAllLayers");
            yield return AccessTools.Method(typeof(Section), "RegenerateDirtyLayers");
            yield return AccessTools.Method(typeof(Section), "RegenerateSingleLayer");
        }

        private static void Postfix(Section __instance)
        {
            ABStackedWaylith.SectionChanged(__instance);
        }
    }
}

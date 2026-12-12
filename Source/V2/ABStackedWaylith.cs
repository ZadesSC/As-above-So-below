using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
    /// <summary>One lower floor to draw this frame, built on the main thread by
    /// <see cref="ABStacked"/>. Holds no engine types.</summary>
    public sealed class ABStackedRequest
    {
        public int band;
        /// <summary>World z offset of this floor from the viewed floor (negative).</summary>
        public float dz;
        public ABStacked.Image image;
        public UnityEngine.Color clear;
        /// <summary>World x and z limits of what the floor needs drawn.</summary>
        public float minX, maxX, minZ, maxZ;
        /// <summary>The part of the target to draw, in 0..1 from the left and from the bottom.</summary>
        public float u0, v0, u1, v1;
    }

    /// <summary>
    /// The Waylith side of stacked rendering: the mod's own render feature, inserted ahead of
    /// the host's map feature, records one off-screen pass per visible lower region into the frame's
    /// command buffer on the render thread, deepest first.
    ///
    /// Each floor's list is the draws captured while that floor's vanilla drawing ran, plus
    /// the frame's other draws (flecks, designations and other whole-map draws) whose bounds
    /// fall in its area. Draws that belong to the view only (sky overlays, the band curtain,
    /// the image quads) are left out of the second part.
    ///
    /// This class (here and in ABStackedView.cs) is the only code that names Waylith or host
    /// types. <see cref="Check"/> resolves every member it uses, by scanning its IL, before
    /// anything else runs; on a build where one is missing nothing here runs, and the floors
    /// below stay blank.
    /// </summary>
    public static partial class ABStackedWaylith
    {
        public const int MaxFloors = 16;

        public static readonly List<ABStackedRequest> Requests = new List<ABStackedRequest>();
        public static int RequestFrame = -1;

        /// <summary>Null until the check has run; empty when every member was found.</summary>
        public static List<string> Missing;
        public static string CheckedBuild = "";
        public static string LastError;

        // Counters for tests and measurements.
        public static long CaptureTicks, RecordTicks, FloorListTicks, WalkTicks;
        public static int Commands, Captured, Made, Items, PassCount, Instanced, Strays, Skipped;
        public static string LastSkip;
        public static int LiveRenderers, ViewOnlyDropped;

        /// <summary>For tests: the debug names of the materials each frame's walk adds to a lower floor.</summary>
        public static bool LogStrayNames;
        public static readonly HashSet<string> StrayNames = new HashSet<string>();
        public static readonly HashSet<string> ViewOnlyNames = new HashSet<string>();

        private static bool installed, failed, told;

        public static bool Installed => installed;

        // ---- startup check (reflection only; safe on any build) ----------------------

        /// <summary>Resolves every engine member the boundary uses, once. True when all are
        /// there. The IL scan covers direct calls, field accesses, types and interface
        /// implementations; the list below covers the private members read by reflection.</summary>
        public static bool Check()
        {
            if (Missing != null)
            {
                return Missing.Count == 0;
            }
            var missing = new List<string>();
            try
            {
                Type app = AccessTools.TypeByName("Waylith.EngineApplication");
                if (app != null)
                {
                    CheckedBuild = app.Assembly.GetName().Name + " " + app.Assembly.ManifestModule.ModuleVersionId.ToString("N").Substring(0, 8);
                }
                ScanBoundary(missing);
                CheckReflected(missing);
                CheckShaders(missing);
                CheckView(missing);
            }
            catch (Exception e)
            {
                missing.Add("check threw: " + e.GetType().Name + ": " + e.Message);
            }
            Missing = missing;
            if (missing.Count > 0)
            {
                Log.Error(ABLog.Tag + " Stacked rendering cannot run on this game build's renderer (" + CheckedBuild + ", RimWorld "
                    + RimWorld.VersionControl.CurrentVersionStringWithRev + "): " + missing.Count
                    + " engine member(s) the mod uses are missing or changed. Lower floors will not be drawn. Missing: "
                    + string.Join("; ", missing));
            }
            return missing.Count == 0;
        }

        /// <summary>The shaders ship with the mod (1.7/Shaders, Defs/Misc/AB_Shaders.xml).</summary>
        private static void CheckShaders(List<string> missing)
        {
            MethodInfo resolve = AccessTools.Method("Waylith.Rendering.ShaderRegistry:TryResolve");
            foreach (string name in new[] { ABStacked.LayerShaderName, ABStacked.ViewShaderName, ABStacked.ShadeShaderName, ABStacked.SolidShaderName, ABStacked.ClearCornerShaderName })
            {
                if (DefDatabase<ShaderDef>.GetNamedSilentFail(name) == null)
                {
                    missing.Add("shader def " + name);
                    continue;
                }
                object[] args = { name, null };
                if (resolve == null || !(bool)resolve.Invoke(null, args))
                {
                    missing.Add("shader " + name + " not registered");
                }
            }
        }

        private static readonly Dictionary<short, OpCode> OpCodesByValue = BuildOpCodes();

        private static Dictionary<short, OpCode> BuildOpCodes()
        {
            var d = new Dictionary<short, OpCode>();
            foreach (FieldInfo f in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                if (f.GetValue(null) is OpCode op)
                {
                    d[op.Value] = op;
                }
            }
            return d;
        }

        /// <summary>The boundary: this class and every type nested in it, including the
        /// compiler's closure classes.</summary>
        private static void CollectBoundary(Type t, List<Type> into)
        {
            into.Add(t);
            foreach (Type n in t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
            {
                CollectBoundary(n, into);
            }
        }

        private static void ScanBoundary(List<string> missing)
        {
            var types = new List<Type>();
            var seen = new HashSet<string>();
            try
            {
                CollectBoundary(typeof(ABStackedWaylith), types);
                types.Add(typeof(Patch_SkyOverlay_ABStackedTag));
            }
            catch (Exception e)
            {
                Add(missing, seen, Describe(e));
                return;
            }
            const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
                | BindingFlags.Static | BindingFlags.DeclaredOnly;
            foreach (Type t in types)
            {
                try
                {
                    // Loads the type: its base, its interfaces and whether it implements them,
                    // its fields' types and its methods' signatures.
                    foreach (Type i in t.GetInterfaces())
                    {
                        if (!t.IsInterface)
                        {
                            t.GetInterfaceMap(i);
                        }
                    }
                    foreach (FieldInfo f in t.GetFields(all))
                    {
                        _ = f.FieldType;
                    }
                }
                catch (Exception e)
                {
                    Add(missing, seen, Describe(e));
                    continue;
                }
                var methods = new List<MethodBase>();
                try
                {
                    methods.AddRange(t.GetMethods(all));
                    methods.AddRange(t.GetConstructors(all));
                }
                catch (Exception e)
                {
                    Add(missing, seen, Describe(e));
                    continue;
                }
                foreach (MethodBase m in methods)
                {
                    ScanMethod(t, m, missing, seen);
                }
            }
        }

        private static void ScanMethod(Type t, MethodBase m, List<string> missing, HashSet<string> seen)
        {
            MethodBody body;
            byte[] il;
            try
            {
                foreach (ParameterInfo p in m.GetParameters())
                {
                    _ = p.ParameterType;
                }
                if (m is MethodInfo mi)
                {
                    _ = mi.ReturnType;
                }
                body = m.GetMethodBody();
                if (body == null)
                {
                    return;
                }
                foreach (LocalVariableInfo l in body.LocalVariables)
                {
                    _ = l.LocalType;
                }
                il = body.GetILAsByteArray();
            }
            catch (Exception e)
            {
                Add(missing, seen, Describe(e));
                return;
            }
            Type[] typeArgs = t.IsGenericType ? t.GetGenericArguments() : null;
            Type[] methodArgs = m.IsGenericMethod ? m.GetGenericArguments() : null;
            int pos = 0;
            while (pos < il.Length)
            {
                short value = il[pos++];
                if (value == 0xFE && pos < il.Length)
                {
                    value = (short)(0xFE00 | il[pos++]);
                }
                if (!OpCodesByValue.TryGetValue(value, out OpCode op))
                {
                    Add(missing, seen, "IL scan: unknown opcode 0x" + value.ToString("X") + " in " + t.Name + "." + m.Name);
                    return;
                }
                switch (op.OperandType)
                {
                    case OperandType.InlineNone:
                        break;
                    case OperandType.ShortInlineBrTarget:
                    case OperandType.ShortInlineI:
                    case OperandType.ShortInlineVar:
                        pos += 1;
                        break;
                    case OperandType.InlineVar:
                        pos += 2;
                        break;
                    case OperandType.InlineI8:
                    case OperandType.InlineR:
                        pos += 8;
                        break;
                    case OperandType.InlineSwitch:
                        int n = BitConverter.ToInt32(il, pos);
                        pos += 4 + 4 * n;
                        break;
                    case OperandType.InlineField:
                    case OperandType.InlineMethod:
                    case OperandType.InlineType:
                    case OperandType.InlineTok:
                        int token = BitConverter.ToInt32(il, pos);
                        pos += 4;
                        try
                        {
                            t.Module.ResolveMember(token, typeArgs, methodArgs);
                        }
                        catch (Exception e)
                        {
                            Add(missing, seen, Describe(e));
                        }
                        break;
                    default:
                        pos += 4;
                        break;
                }
            }
        }

        private static string Describe(Exception e)
        {
            if (e is TargetInvocationException && e.InnerException != null)
            {
                e = e.InnerException;
            }
            if (e is ReflectionTypeLoadException r && r.LoaderExceptions != null && r.LoaderExceptions.Length > 0)
            {
                e = r.LoaderExceptions[0];
            }
            return e.GetType().Name + ": " + e.Message;
        }

        private static void Add(List<string> missing, HashSet<string> seen, string what)
        {
            if (seen.Add(what))
            {
                missing.Add(what);
            }
        }

        private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
            | BindingFlags.Static | BindingFlags.DeclaredOnly;

        /// <summary>A field with this exact type and staticness.</summary>
        private static FieldInfo NeedField(List<string> missing, Type t, string name, Type type, bool isStatic, string label)
        {
            FieldInfo f = t?.GetField(name, Any);
            if (f == null || f.FieldType != type || f.IsStatic != isStatic)
            {
                missing.Add(label + " (field " + type?.Name + (isStatic ? ", static" : "") + ")");
                return null;
            }
            return f;
        }

        private static void CheckReflected(List<string> missing)
        {
            Type baker = typeof(CameraTextureBaker);
            Type target = AccessTools.Inner(baker, "TargetResources");
            if (target == null)
            {
                missing.Add("RimWorldWaylith.Rendering.CameraTextureBaker+TargetResources (type)");
            }
            MethodInfo get = baker.GetMethod("GetOrCreateTarget", Any, null, new[] { typeof(UnityEngine.RenderTexture) }, null);
            if (get == null || get.IsStatic || target == null || get.ReturnType != target)
            {
                missing.Add("CameraTextureBaker.GetOrCreateTarget(RenderTexture) returning TargetResources");
            }
            if (target != null)
            {
                NeedField(missing, target, "ClearRenderPass", typeof(VkRenderPass), false, "CameraTextureBaker.TargetResources.ClearRenderPass");
                NeedField(missing, target, "Framebuffer", typeof(VkFramebuffer), false, "CameraTextureBaker.TargetResources.Framebuffer");
                NeedField(missing, target, "Width", typeof(int), false, "CameraTextureBaker.TargetResources.Width");
                NeedField(missing, target, "Height", typeof(int), false, "CameraTextureBaker.TargetResources.Height");
            }
            Type offscreen = AccessTools.TypeByName("RimWorldWaylith.Rendering.OffscreenRenderContext");
            if (offscreen == null || !typeof(IRenderContext).IsAssignableFrom(offscreen)
                || offscreen.GetConstructor(Any, null, new[] { typeof(IRenderContext), typeof(VkRenderPass), typeof(VkExtent2D) }, null) == null)
            {
                missing.Add("RimWorldWaylith.Rendering.OffscreenRenderContext(IRenderContext, VkRenderPass, VkExtent2D)");
            }
            NeedField(missing, typeof(MeshDrawSubmission), "captureTarget", typeof(List<MeshDrawCommand>), true, "MeshDrawSubmission.captureTarget");
            NeedField(missing, typeof(MeshDrawSubmission), "captureArena", typeof(DrawPropertyArena), true, "MeshDrawSubmission.captureArena");
        }

        /// <summary>Tells the player, once per session, why the floors below are blank.</summary>
        public static void TellPlayer()
        {
            if (told || Missing == null || Missing.Count == 0 || Find.WindowStack == null)
            {
                return;
            }
            told = true;
            string text = "AB_StackedCheckFailed".Translate(RimWorld.VersionControl.CurrentVersionStringWithRev, CheckedBuild,
                Missing.Count, string.Join("\n", Missing.GetRange(0, Math.Min(6, Missing.Count))));
            Find.WindowStack.Add(new Dialog_MessageBox(text));
        }

        /// <summary>Checks the build and inserts the feature, once. False when either failed.</summary>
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
                Log.Error(ABLog.Tag + " Stacked rendering cannot run: its render feature could not be installed. Lower floors will not be drawn. " + e);
                return false;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Install()
        {
            State.Install();
        }

        // ---- main-thread calls from the floor loop -----------------------------------

        /// <summary>Takes the camera's view as the floor images' quads are sized. The images are
        /// drawn from this view, not the camera's view at capture, so they still fill their quads
        /// if something moves the camera in between.</summary>
        public static void SnapView(UnityEngine.Camera cam)
        {
            if (installed)
            {
                State.SnapView(cam);
            }
        }


        /// <summary>True when another caller has a capture open on this thread (Progress
        /// Renderer's export, for one). Its drawing is not the viewed frame.</summary>
        public static bool OuterCaptureOpen => installed && State.OuterOpen();

        /// <summary>Captures draws for <paramref name="band"/> on the main thread.
        /// Call <see cref="EndFloor"/> after a successful begin to restore the previous target.</summary>
        /// <exception cref="InvalidOperationException">Another stacked capture is open
        /// or the renderer is issuing lower floors.</exception>
        public static void BeginFloor(int band)
        {
            if (installed)
            {
                State.BeginFloor(band, CaptureOwner.Floor);
            }
        }

        // The public pairs cannot clear or end a capture owned by DrawLowerFloors.
        // This also covers a nested caller running its End in a finally after a rejected Begin.
        private enum CaptureOwner { None, Issue, Floor, Composite }

        internal static void BeginIssuedFloor(int band) => State.BeginFloor(band, CaptureOwner.Issue);
        internal static bool BeginIssuedComposite() => State.BeginComposite(CaptureOwner.Issue);
        internal static void EndIssuedCapture() => State.EndCapture(CaptureOwner.Issue);

        internal static bool AbortIssue()
        {
            State.compositeCmds.Clear();
            State.haveSnapView = false;
            DropKept("interrupted lower draw");
            return State.owner == CaptureOwner.None;
        }

        public static void EndFloor()
        {
            if (installed)
            {
                State.EndCapture(CaptureOwner.Floor);
            }
        }

        /// <summary>Leaves draws with this material out of the lower floors' share of the
        /// frame's draws this frame.</summary>
        public static void ViewOnly(UnityEngine.Material mat)
        {
            if (installed && mat != null)
            {
                State.ViewOnlyMaterial(mat);
            }
        }

        /// <summary>Leaves draws of this mesh out of the lower floors' share of the frame's
        /// draws this frame.</summary>
        public static void ViewOnly(UnityEngine.Mesh mesh)
        {
            if (installed && mesh != null)
            {
                State.ViewOnlyMesh(mesh);
            }
        }

        /// <summary>Forgets an image's engine-side state. Main thread, once no frame in
        /// flight uses the image.</summary>
        public static void Forget(ABStacked.Image image)
        {
            image.target = null;
            image.offscreen = null;
        }

        // ---- everything below names engine types -------------------------------------

        private static partial class State
        {
            public static Feature feature;
            public static readonly List<MeshDrawCommand>[] lists = new List<MeshDrawCommand>[MaxFloors];
            public static readonly HashSet<Material> viewOnlyMaterials = new HashSet<Material>();
            public static readonly HashSet<Mesh> viewOnlyMeshes = new HashSet<Mesh>();

            private static readonly AccessTools.FieldRef<List<MeshDrawCommand>> captureTarget =
                AccessTools.StaticFieldRefAccess<List<MeshDrawCommand>>(AccessTools.Field(typeof(MeshDrawSubmission), "captureTarget"));
            private static readonly AccessTools.FieldRef<DrawPropertyArena> captureArena =
                AccessTools.StaticFieldRefAccess<DrawPropertyArena>(AccessTools.Field(typeof(MeshDrawSubmission), "captureArena"));

            // Engine-typed statics live here, not in the outer class, so a build missing
            // the type still lets the outer class load and Check() report it.
            public static CameraView snapView;
            public static bool haveSnapView;

            public static void SnapView(UnityEngine.Camera cam)
            {
                snapView = CameraViewFactory.GetView(cam);
                haveSnapView = true;
            }

            private static List<MeshDrawCommand> outerTarget;
            private static DrawPropertyArena outerArena;
            public static CaptureOwner owner;

            public static void Install()
            {
                EngineApplication app = EngineApplication.Instance;
                CameraTextureBaker baker = CameraTextureRenderer.Current as CameraTextureBaker;
                if (app == null || baker == null || app.GraphicsDevice == null || app.RenderContext == null)
                {
                    throw new InvalidOperationException("no engine application, device or texture baker");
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
                    marks[i] = new List<Mark>(256);
                }
                Feature made = new Feature(app.GraphicsDevice, app.RenderContext, baker);
                // Ahead of the map feature, so the images are drawn before the map pass samples them.
                fr.InsertFeature(at, made);
                feature = made;
                InstallView(app, fr, at + 1);
                app.BeforeGraphicsShutdown += _ => made.Shutdown();
            }

            public static bool OuterOpen()
            {
                return owner != CaptureOwner.None || MeshDrawSubmission.IsCapturing;
            }

            // One main-thread owner. Refuse before touching an existing list or its marks.
            private static void CheckOwner(CaptureOwner requested)
            {
                if (owner != CaptureOwner.None || (requested != CaptureOwner.Issue && ABStacked.DrawingLower))
                {
                    throw new InvalidOperationException("A stacked capture is already in progress");
                }
            }

            public static void BeginFloor(int band, CaptureOwner requested)
            {
                CheckOwner(requested);
                lists[band].Clear();
                marks[band].Clear();
                Mark(band, MarkKind.Pre, null, 0, 0, PreCap);
                Capture(lists[band], requested);
            }

            private static void Capture(List<MeshDrawCommand> into, CaptureOwner requested)
            {
                var target = captureTarget();
                outerArena = captureArena();
                outerTarget = target;
                owner = requested;
                try
                {
                    // Properties go to the frame's arena, which the snapshot hands to Build.
                    MeshDrawSubmission.UsePropertyArena(null);
                    MeshDrawSubmission.BeginCapture(into);
                }
                catch (Exception failure)
                {
                    // Even a public caller that never reached its try/finally gets rollback.
                    try
                    {
                        EndCapture(requested);
                    }
                    catch (Exception cleanup)
                    {
                        throw new AggregateException(failure, cleanup);
                    }
                    throw;
                }
            }

            public static void EndCapture(CaptureOwner requested)
            {
                if (owner != requested)
                {
                    return;
                }
                // Resolve both refs while we still own the capture. Patched setters can
                // fail before or after a write. Always put both thread-static fields back.
                ref var target = ref captureTarget();
                ref var arena = ref captureArena();
                try
                {
                    MeshDrawSubmission.BeginCapture(outerTarget);
                    MeshDrawSubmission.UsePropertyArena(outerArena);
                }
                finally
                {
                    target = outerTarget;
                    arena = outerArena;
                    outerTarget = null;
                    outerArena = null;
                    owner = CaptureOwner.None;
                }
            }

            public static void ViewOnlyMaterial(UnityEngine.Material mat)
            {
                Material m = mat.engineMaterial;
                if (m != null)
                {
                    viewOnlyMaterials.Add(m);
                    if (LogStrayNames)
                    {
                        ViewOnlyNames.Add(m.DebugName ?? "?");
                    }
                }
            }

            public static void ViewOnlyMesh(UnityEngine.Mesh mesh)
            {
                Mesh m = mesh.EngineMesh;
                if (m != null)
                {
                    viewOnlyMeshes.Add(m);
                }
            }
        }

        /// <summary>One floor's pass, built on the main thread and recorded on the render
        /// thread.</summary>
        private sealed class FloorPass
        {
            public List<FinalDrawItem> items, persistent;
            public MeshDrawFrame frame;
            public VkRenderPass clearPass;
            public VkFramebuffer framebuffer;
            public IRenderContext offscreen;
            public MeshBatchRenderer renderer;
            public int width, height;
            public VkRect2D area;
            public bool empty;
            public UnityEngine.Color clear;
        }

        /// <summary>What a frame hands the render thread. Disposed by the engine once the
        /// frame's GPU work is done (or when the frame is dropped); that is when the images it
        /// holds may be released.</summary>
        private sealed class Payload : IDisposable
        {
            public readonly List<FloorPass> floors = new List<FloorPass>();
            public readonly List<ABStacked.Image> images = new List<ABStacked.Image>();
            /// <summary>Kept item sets this frame draws.</summary>
            public readonly List<KeptSet> kept = new List<KeptSet>();
            // Capture and recording share this payload, including when a later capture
            // overtakes this one. Only EndRenderPass advances recorded.
            public int captureNumber, required, recorded;
            private int disposed;

            public void DisposeFloors()
            {
                for (int i = 0; i < floors.Count; i++)
                {
                    floors[i].frame?.Dispose();
                }
                floors.Clear();
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) != 0)
                {
                    return;
                }
                DisposeFloors();
                for (int i = 0; i < kept.Count; i++)
                {
                    kept[i].Release();
                }
                kept.Clear();
                for (int i = 0; i < images.Count; i++)
                {
                    ABStacked.ReleaseRef(images[i]);
                }
                images.Clear();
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
                owner.OnRenderTargetRebuilt(target);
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
            private int frameCounter;
            private bool shutDown;

            // One renderer per band: a renderer's per-frame buffers belong to one pass a frame.
            // A slot is filled on the main thread before the first payload that uses it is
            // handed over; the array never grows or moves, and the render thread only reads
            // the renderer a payload names.
            private readonly MeshBatchRenderer[] renderers = new MeshBatchRenderer[MaxFloors];

            private static readonly Type offscreenType = AccessTools.TypeByName("RimWorldWaylith.Rendering.OffscreenRenderContext");
            private static readonly MethodInfo getTarget = AccessTools.Method(typeof(CameraTextureBaker), "GetOrCreateTarget");
            private static readonly Type targetType = AccessTools.Inner(typeof(CameraTextureBaker), "TargetResources");
            private static readonly FieldInfo tClearPass = AccessTools.Field(targetType, "ClearRenderPass");
            private static readonly FieldInfo tFramebuffer = AccessTools.Field(targetType, "Framebuffer");
            private static readonly FieldInfo tWidth = AccessTools.Field(targetType, "Width");
            private static readonly FieldInfo tHeight = AccessTools.Field(targetType, "Height");
            private static readonly int InstanceTransformsId = ShaderPropertyId.GetOrCreate("_InstanceTransforms");

            private readonly object[] targetArgs = new object[1];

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
                Interlocked.Exchange(ref State.rebuildRequested, 1);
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
                if (shutDown)
                {
                    return;
                }
                shutDown = true;
                // The cache lets go of its sets now; a frame still in flight holds its own refs.
                State.Forget("shutdown");
                gd.WaitIdleAndRun(() =>
                {
                    for (int i = 0; i < renderers.Length; i++)
                    {
                        renderers[i]?.Dispose();
                        renderers[i] = null;
                    }
                });
                LiveRenderers = 0;
            }

            public object CaptureFrame(in FrameTiming timing)
            {
                active = false;
                State.prepared = null;
                State.mapFrame = null;
                PassCount = 0;
                Payload p = null;
                try
                {
                    ABStacked.Maintain();
                    if (shutDown)
                    {
                        return null;
                    }
                    p = new Payload();
                    // Every image a quad or a pass used since the last frame stays alive until
                    // this frame retires, whether or not its pass is built below.
                    ABStacked.TakeRefs(p.images);
                    if (Requests.Count == 0 || RequestFrame != UnityEngine.Time.frameCount)
                    {
                        return Finish(p);
                    }
                    long start = Stopwatch.GetTimestamp();
                    p.captureNumber = timing.FrameNumber;
                    string failure = Build(p);
                    if (failure == null)
                    {
                        State.prepared = p;
                        PassCount = p.required;
                        active = p.required > 0;
                    }
                    else
                    {
                        LastSkip = failure;
                        Skipped++;
                        p.DisposeFloors();
                    }
                    CaptureTicks += Stopwatch.GetTimestamp() - start;
                    return Finish(p);
                }
                catch (Exception e)
                {
                    active = false;
                    State.prepared = null;
                    p?.DisposeFloors();
                    LastSkip = "lower build exception";
                    Skipped++;
                    LastError = e.ToString();
                    Log.ErrorOnce(ABLog.Tag + " stacked rendering: building the lower floors' passes failed: " + e, 0x5ab57ac);
                    ABStacked.NotePassFailure();
                    return p;
                }
                finally
                {
                    ClearFrame();
                }
            }

            private static object Finish(Payload p)
            {
                if (p.floors.Count == 0 && p.images.Count == 0)
                {
                    p.Dispose();
                    return null;
                }
                return p;
            }

            private static void ClearFrame()
            {
                State.haveSnapView = false;
                State.viewOnlyMaterials.Clear();
                State.viewOnlyMeshes.Clear();
                Requests.Clear();
            }

            /// <summary>Depth order among see-through draws, from the height of the draw's sort
            /// point: the passes look straight down, so height is depth. Same sort point and
            /// 1/4096 step as the host's TransparentDepthOrder, as an absolute value.</summary>
            internal static ushort Rank(in MeshDrawCommand c)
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
                float r = MathF.Round((y + 0.25f) * 4096f);
                if (!(r > 0f))
                {
                    return 0;
                }
                return r >= 65535f ? (ushort)65535 : (ushort)r;
            }

            private static bool ViewOnlyDraw(in MeshDrawCommand c)
            {
                return State.viewOnlyMaterials.Contains(c.Material) || State.viewOnlyMeshes.Contains(c.Mesh);
            }

            /// <summary>Null on success, otherwise the reason to leave this capture to the host.
            /// The caller returns partial draw frames, retaining image and kept-set references
            /// on the payload until Waylith retires it.</summary>
            private string Build(Payload p)
            {
                MeshDrawSubmissionSnapshot snap = MeshDrawSubmission.CaptureFlushedSnapshot(gd);
                DrawItemFactory maker = MeshDrawSubmission.DrawItemMaker;
                UnityEngine.Camera cam = Find.Camera;
                if (maker == null || cam == null)
                {
                    return maker == null ? "lower draw factory" : "camera";
                }
                int frameNumber = ++frameCounter;
                Vector3 sun = Vector3.UnitY;
                if (UnityEngine.Shader.TryGetGlobalVector(ShaderPropertyIDs.MapSunLightDirection, out UnityEngine.Vector4 s))
                {
                    sun = new Vector3(s.x, s.y, s.z);
                }
                if (!State.haveSnapView)
                {
                    return "camera snapshot";
                }
                CameraView main = State.snapView;
                int n = Requests.Count;
                if (n > MaxFloors)
                {
                    return "floor count";
                }
                for (int i = 0; i < n; i++)
                {
                    ABStackedRequest q = Requests[i];
                    ABStacked.Image img = q.image;
                    if (img?.rt == null)
                    {
                        return "lower image";
                    }
                    targetArgs[0] = img.rt;
                    object res = getTarget.Invoke(baker, targetArgs);
                    if (res == null)
                    {
                        return "lower target";
                    }
                    if (!ReferenceEquals(img.target, res) || img.offscreen == null)
                    {
                        img.target = res;
                        img.offscreen = Activator.CreateInstance(offscreenType, rc, (VkRenderPass)tClearPass.GetValue(res),
                            new VkExtent2D { Width = (int)tWidth.GetValue(res), Height = (int)tHeight.GetValue(res) });
                    }
                    // The lower floor's view: the main camera moved dz along z.
                    Matrix4x4 shift = Matrix4x4.Identity;
                    shift.M34 = -q.dz;
                    Matrix4x4 view = Matrix4x4.Multiply(main.View, shift);
                    var cv = new CameraView(view, main.Projection, Matrix4x4.Multiply(main.Projection, view), -1);
                    var f = new FloorPass
                    {
                        clearPass = (VkRenderPass)tClearPass.GetValue(res),
                        framebuffer = (VkFramebuffer)tFramebuffer.GetValue(res),
                        width = (int)tWidth.GetValue(res),
                        height = (int)tHeight.GetValue(res),
                        offscreen = (IRenderContext)img.offscreen,
                        clear = q.clear,
                    };
                    if (f.width != img.width || f.height != img.height || f.clearPass.IsNull() || f.framebuffer.IsNull())
                    {
                        return "incompatible lower target";
                    }
                    p.floors.Add(f);
                    f.items = MeshDrawFrame.RentList();
                    f.persistent = MeshDrawFrame.RentList();
                    f.frame = MeshDrawFrame.Rent(frameNumber, cv, f.items, f.persistent, sun);
                    MeshBatchRenderer r = renderers[q.band];
                    if (r == null)
                    {
                        r = new MeshBatchRenderer(gd, rc, false);
                        Volatile.Write(ref renderers[q.band], r);
                        LiveRenderers++;
                    }
                    f.renderer = r;
                    // A clipped-out _Rect discards the entire quad. It still has a command
                    // and an image, but contributes no pixels and needs no recorded pass.
                    f.empty = q.u0 >= q.u1 || q.v0 >= q.v1;
                    if (f.empty)
                    {
                        continue;
                    }
                    p.required++;
                    int x0 = Math.Clamp((int)MathF.Floor(q.u0 * f.width), 0, f.width);
                    int x1 = Math.Clamp((int)MathF.Ceiling(q.u1 * f.width), 0, f.width);
                    int y0 = Math.Clamp((int)MathF.Floor((1f - q.v1) * f.height), 0, f.height);
                    int y1 = Math.Clamp((int)MathF.Ceiling((1f - q.v0) * f.height), 0, f.height);
                    f.area = new VkRect2D
                    {
                        Offset = new VkOffset2D { X = x0, Y = y0 },
                        Extent = new VkExtent2D { Width = Math.Max(0, x1 - x0), Height = Math.Max(0, y1 - y0) },
                    };
                }

                string keywords = UnityEngine.Shader.GlobalKeywordKey;
                byte water = RenderPassIds.WaterDepth;
                DrawPropertyArena arena = snap.PropertyArena;
                int made = 0, captured = 0, instanced = 0, strays = 0, dropped = 0, kept = 0;
                long tFloors = Stopwatch.GetTimestamp();
                int frame = UnityEngine.Time.frameCount;
                int[] order = new int[n];

                // Each floor's own draws, in the order the marks give them (see ABStackedKeep).
                for (int k = 0; k < n; k++)
                {
                    int band = Requests[k].band;
                    List<MeshDrawCommand> list = State.lists[band];
                    List<Mark> ms = State.marks[band];
                    FloorPass fp = p.floors[k];
                    int count = list.Count;
                    captured += count;
                    int dyn = DynamicStart;

                    void Add(int at, int queueOrder)
                    {
                        MeshDrawCommand c = list[at];
                        if (c.PassId == water)
                        {
                            return;
                        }
                        FinalDrawItem item = maker.TryMake(in c, arena, keywords, queueOrder, null, Rank(in c));
                        if (item != null)
                        {
                            made++;
                            if (c.Instancing != null)
                            {
                                instanced++;
                            }
                            fp.items.Add(item);
                        }
                    }

                    void AddKept(KeptSet set)
                    {
                        set.AddRef();
                        p.kept.Add(set);
                        FinalDrawItem[] its = set.items;
                        for (int i = 0; i < its.Length; i++)
                        {
                            if (its[i] != null)
                            {
                                fp.persistent.Add(its[i]);
                                kept++;
                            }
                        }
                    }

                    int End(int at) => at + 1 < ms.Count ? ms[at + 1].start : count;

                    int mi = 0;
                    while (mi < ms.Count)
                    {
                        Mark m = ms[mi];
                        int end = End(mi);
                        switch (m.kind)
                        {
                            case MarkKind.Pre:
                                for (int i = m.start; i < end; i++)
                                {
                                    Add(i, Math.Min(i - m.start, PreCap - 1));
                                }
                                mi++;
                                break;
                            case MarkKind.Dynamic:
                                for (int i = m.start; i < end; i++)
                                {
                                    Add(i, Math.Min(dyn++, MaxOrder));
                                }
                                mi++;
                                break;
                            case MarkKind.Record:
                            {
                                Entry e = m.entry;
                                bool orphan = e.generation != State.generation;
                                int first = mi + 1, last = first;
                                while (last < ms.Count && ms[last].kind == MarkKind.RecordLayer && ms[last].entry == e)
                                {
                                    last++;
                                }
                                int reserved = 0;
                                bool any = false;
                                for (int t = first; t < last; t++)
                                {
                                    int li = ms[t].layer, s0 = ms[t].start, s1 = End(t), c = s1 - s0;
                                    bool keep = e.candidate[li];
                                    for (int q = s0; q < s1 && keep; q++)
                                    {
                                        MeshDrawCommand cmd = list[q];
                                        keep = cmd.PropertyRange.IsEmpty && cmd.Instancing == null && cmd.Storage == null;
                                    }
                                    e.kept[li] = keep;
                                    any |= keep;
                                    if (!keep)
                                    {
                                        State.ForgetSignature(e, li);
                                        string name = e.layerNames[li];
                                        LiveLayerDraws.TryGetValue(name, out int had);
                                        LiveLayerDraws[name] = Math.Max(had, c);
                                    }
                                    e.offset[li] = reserved;
                                    e.slot[li] = keep ? c : c + Math.Max(8, c);
                                    reserved += e.slot[li];
                                }
                                int recEnd = last > first ? End(last - 1) : end;
                                if (orphan || !any || reserved > m.cap)
                                {
                                    // Nothing to keep, or no room for a range per layer: drawn live.
                                    e.liveOnly = !orphan;
                                    State.ForgetSignatures(e);
                                    for (int i = m.start; i < recEnd; i++)
                                    {
                                        Add(i, m.baseOrder + Math.Min(i - m.start, m.cap - 1));
                                    }
                                    mi = last;
                                    break;
                                }
                                e.cmds.Clear();
                                e.orders.Clear();
                                for (int t = first; t < last; t++)
                                {
                                    int li = ms[t].layer, s0 = ms[t].start, s1 = End(t);
                                    int o = m.baseOrder + e.offset[li];
                                    for (int q = s0; q < s1; q++)
                                    {
                                        if (e.kept[li])
                                        {
                                            MeshDrawCommand cmd = list[q];
                                            if (cmd.PassId != water)
                                            {
                                                e.cmds.Add(cmd);
                                                e.orders.Add(o + (q - s0));
                                            }
                                        }
                                        else
                                        {
                                            Add(q, o + Math.Min(q - s0, e.slot[li] - 1));
                                        }
                                    }
                                }
                                State.Remake(e, maker, arena, keywords);
                                e.ready = true;
                                AddKept(e.set);
                                mi = last;
                                break;
                            }
                            case MarkKind.Kept:
                            {
                                Entry e = m.entry;
                                if (e.generation != State.generation || e.set == null)
                                {
                                    // Dropped after this frame's floors were drawn: this frame's items
                                    // are made from the kept commands and go with the frame.
                                    for (int i = 0; i < e.cmds.Count; i++)
                                    {
                                        MeshDrawCommand c = e.cmds[i];
                                        FinalDrawItem item = maker.TryMake(in c, arena, keywords, e.orders[i], null, Rank(in c));
                                        if (item != null)
                                        {
                                            made++;
                                            fp.items.Add(item);
                                        }
                                    }
                                }
                                else
                                {
                                    long tv = Stopwatch.GetTimestamp();
                                    if (!State.StillGood(e, maker, arena, keywords, frame))
                                    {
                                        State.Remake(e, maker, arena, keywords);
                                        KeptRemakes++;
                                    }
                                    AddKept(e.set);
                                    KeepValidateTicks += Stopwatch.GetTimestamp() - tv;
                                }
                                int t = mi + 1;
                                while (t < ms.Count && ms[t].kind == MarkKind.KeptLayer && ms[t].entry == e)
                                {
                                    int li = ms[t].layer, s0 = ms[t].start, s1 = End(t), slot = e.slot[li];
                                    if (s1 - s0 > slot)
                                    {
                                        // More draws than the range holds: the extra ones share its
                                        // last order this frame, and the section is recorded again.
                                        e.dirty = true;
                                        KeptOverflows++;
                                    }
                                    int o = m.baseOrder + e.offset[li];
                                    for (int q = s0; q < s1; q++)
                                    {
                                        Add(q, o + Math.Min(q - s0, Math.Max(1, slot) - 1));
                                    }
                                    t++;
                                }
                                mi = t;
                                break;
                            }
                            default:
                                // Live, and any layer mark without its section's mark.
                                for (int i = m.start; i < end; i++)
                                {
                                    Add(i, m.baseOrder + Math.Min(i - m.start, Math.Max(1, m.cap) - 1));
                                }
                                mi++;
                                break;
                        }
                    }
                    order[k] = dyn;
                    list.Clear();
                    ms.Clear();
                }

                long tWalk = Stopwatch.GetTimestamp();
                FloorListTicks += tWalk - tFloors;
                // The frame's other draws (issued once for the whole map), picked out by where
                // they are. Persistent sources are left out: their items are shared with the
                // map pass and carry state from its renderer.
                MeshDrawCommand[] commands = snap.Commands;
                int total = snap.CommandCount;
                for (int i = 0; i < total; i++)
                {
                    ref MeshDrawCommand c = ref commands[i];
                    if (c.PassId == water)
                    {
                        continue;
                    }
                    if (ViewOnlyDraw(in c))
                    {
                        dropped++;
                        continue;
                    }
                    float minX, maxX, minZ, maxZ;
                    bool bounded = c.Instancing == null
                        ? WorldXZ(in c, out minX, out maxX, out minZ, out maxZ)
                        : InstancedXZ(in c, out minX, out maxX, out minZ, out maxZ);
                    for (int k = 0; k < n; k++)
                    {
                        ABStackedRequest q = Requests[k];
                        if (bounded && (maxZ < q.minZ || minZ > q.maxZ || maxX < q.minX || minX > q.maxX))
                        {
                            continue;
                        }
                        FinalDrawItem item = maker.TryMake(in c, arena, keywords, Math.Min(order[k]++, 0x7FFFF), null, Rank(in c));
                        if (item != null)
                        {
                            made++;
                            strays++;
                            if (LogStrayNames)
                            {
                                StrayNames.Add(c.Material.DebugName ?? "?");
                            }
                            if (c.Instancing != null)
                            {
                                instanced++;
                            }
                            p.floors[k].items.Add(item);
                        }
                    }
                }
                WalkTicks += Stopwatch.GetTimestamp() - tWalk;
                int count2 = 0;
                for (int k = 0; k < n; k++)
                {
                    count2 += p.floors[k].items.Count + p.floors[k].persistent.Count;
                }
                KeptUsed = kept;
                Commands = total;
                Captured = captured;
                Made = made;
                Items = count2;
                Instanced = instanced;
                Strays = strays;
                ViewOnlyDropped = dropped;
                return null;
            }

            /// <summary>The world x and z limits of a draw, from its mesh bounds and matrix.
            /// False when the mesh has no usable bounds (the draw then goes to every floor).</summary>
            private static bool WorldXZ(in MeshDrawCommand c, out float minX, out float maxX, out float minZ, out float maxZ)
            {
                minX = minZ = float.MaxValue;
                maxX = maxZ = float.MinValue;
                if (!LocalBounds(in c, out MeshBounds b))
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
                return !float.IsNaN(minX) && !float.IsNaN(minZ) && !float.IsInfinity(minX) && !float.IsInfinity(maxX)
                    && !float.IsInfinity(minZ) && !float.IsInfinity(maxZ);
            }

            private static bool LocalBounds(in MeshDrawCommand c, out MeshBounds b)
            {
                b = c.Mesh.Bounds;
                SubMesh[] subs = c.Mesh.CpuStorage.SubMeshes;
                if ((uint)c.SubmeshIndex < (uint)subs.Length)
                {
                    MeshBounds sb = subs[c.SubmeshIndex].Bounds;
                    if (!sb.IsEmpty && (sb.MinX != 0f || sb.MinZ != 0f || sb.MaxX != 0f || sb.MaxZ != 0f))
                    {
                        b = sb;
                    }
                }
                return !b.IsEmpty && b.MaxX >= b.MinX && b.MaxZ >= b.MinZ && !float.IsInfinity(b.MaxX) && !float.IsInfinity(b.MinX)
                    && !float.IsInfinity(b.MaxZ) && !float.IsInfinity(b.MinZ);
            }

            /// <summary>The world x and z limits of every instance in an instanced batch, from
            /// its transforms. False (the batch goes to every floor) when the transforms are not
            /// readable on the CPU: indirect draws, ranges, or persistent buffers.</summary>
            private static bool InstancedXZ(in MeshDrawCommand c, out float minX, out float maxX, out float minZ, out float maxZ)
            {
                minX = minZ = float.MaxValue;
                maxX = maxZ = float.MinValue;
                InstancedDrawInfo inst = c.Instancing;
                if (inst.Mode != InstanceDrawMode.Direct || inst.Ranges != null || inst.InstanceCount <= 0
                    || !LocalBounds(in c, out MeshBounds b))
                {
                    return false;
                }
                InstanceDataBuffer data = null;
                int generation = -1;
                InstanceStorageBinding[] bindings = inst.StorageBindings;
                for (int i = 0; i < bindings.Length; i++)
                {
                    if (bindings[i].PropertyId == InstanceTransformsId && bindings[i].Dynamic != null)
                    {
                        data = bindings[i].Dynamic;
                        generation = bindings[i].Generation;
                        break;
                    }
                }
                if (data == null || data.Stride != 64)
                {
                    return false;
                }
                ReadOnlySpan<byte> bytes = data.GetBytes(generation);
                int count = inst.InstanceCount;
                if (bytes.Length < count * 64)
                {
                    return false;
                }
                ReadOnlySpan<float> f = MemoryMarshal.Cast<byte, float>(bytes);
                float cx = (b.MinX + b.MaxX) * 0.5f, cy = (b.MinY + b.MaxY) * 0.5f, cz = (b.MinZ + b.MaxZ) * 0.5f;
                float ex = (b.MaxX - b.MinX) * 0.5f, ey = (b.MaxY - b.MinY) * 0.5f, ez = (b.MaxZ - b.MinZ) * 0.5f;
                Matrix4x4 outer = c.Matrix;
                bool identity = outer.IsIdentity;
                for (int i = 0; i < count; i++)
                {
                    // UnityEngine.Matrix4x4 field order: m00 m01 m02 m03 m10 ... m33.
                    int o = i * 16;
                    float wx = f[o] * cx + f[o + 1] * cy + f[o + 2] * cz + f[o + 3];
                    float wz = f[o + 8] * cx + f[o + 9] * cy + f[o + 10] * cz + f[o + 11];
                    float rx = MathF.Abs(f[o]) * ex + MathF.Abs(f[o + 1]) * ey + MathF.Abs(f[o + 2]) * ez;
                    float rz = MathF.Abs(f[o + 8]) * ex + MathF.Abs(f[o + 9]) * ey + MathF.Abs(f[o + 10]) * ez;
                    if (wx - rx < minX) minX = wx - rx;
                    if (wx + rx > maxX) maxX = wx + rx;
                    if (wz - rz < minZ) minZ = wz - rz;
                    if (wz + rz > maxZ) maxZ = wz + rz;
                }
                if (!identity)
                {
                    // An outer matrix on an instanced draw is not something the host makes; go wide.
                    return false;
                }
                return !float.IsNaN(minX) && !float.IsNaN(minZ) && !float.IsInfinity(minX) && !float.IsInfinity(maxX)
                    && !float.IsInfinity(minZ) && !float.IsInfinity(maxZ);
            }

            /// <summary>Record nonempty floors deepest first. Stop before beginning an
            /// unusable pass. A short count prevents the map from sampling any of this stack.
            /// Failures inside a command buffer still propagate to the host.</summary>
            public unsafe void RecordFloors(CommandBuffer cb, FrameResources resources, Payload p)
            {
                VkExtent2D extent = rc.GetExtent();
                VkClearValue* clear = stackalloc VkClearValue[2];
                for (int i = 0; i < p.floors.Count; i++)
                {
                    FloorPass f = p.floors[i];
                    if (f.empty)
                    {
                        continue;
                    }
                    if (f.width != extent.Width || f.height != extent.Height || f.renderer == null
                        || f.area.Extent.Width == 0 || f.area.Extent.Height == 0)
                    {
                        return;
                    }
                    FrameContext fc = new FrameContext(f.offscreen, resources, cb);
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
                    // only the reached part is drawn.
                    var viewport = new VkViewport
                    {
                        X = 0f,
                        Y = 0f,
                        Width = f.width,
                        Height = f.height,
                        MinDepth = 0f,
                        MaxDepth = 1f,
                    };
                    VkRect2D scissor = f.area;
                    cb.SetViewport(0, new ReadOnlySpan<VkViewport>(in viewport));
                    cb.SetScissor(0, new ReadOnlySpan<VkRect2D>(in scissor));
                    // Kept items come in the order the floor drew them; the merge wants them sorted.
                    if (f.persistent.Count > 1)
                    {
                        f.persistent.Sort(DrawSortKeyComparer.Instance);
                    }
                    // The floor's pipelines keep alpha as coverage (ABStackedView.cs).
                    MeshPipelineCache outer = State.EnterScope(f.renderer);
                    try
                    {
                        f.renderer.RecordPass(in fc, f.frame, RenderPassIds.MapMain, null, null, int.MinValue, int.MaxValue, -1, mergeBySortKey: true);
                    }
                    finally
                    {
                        State.ExitScope(outer);
                    }
                    cb.EndRenderPass();
                    p.recorded++;
                }
            }
        }
    }

    /// <summary>Map-wide sky overlays (rain, snow, ash, fog) belong to the viewed floor only:
    /// their whole-map plane would otherwise land in every lower floor's image as well. Their
    /// materials are left out of the lower floors' share of this frame's draws.</summary>
    [HarmonyPatch]
    public static class Patch_SkyOverlay_ABStackedTag
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(SkyOverlay), nameof(SkyOverlay.DrawWorldOverlay),
                new[] { typeof(Map), typeof(UnityEngine.Material), typeof(float), typeof(int) });
            yield return AccessTools.Method(typeof(SkyOverlay), nameof(SkyOverlay.DrawScreenOverlay),
                new[] { typeof(UnityEngine.Material), typeof(float), typeof(int), typeof(UnityEngine.Camera) });
        }

        private static void Prefix(UnityEngine.Material mat)
        {
            ABStacked.SkyOverlayDraws++;
            if (ABStacked.On)
            {
                ABStackedWaylith.ViewOnly(mat);
            }
        }
    }
}

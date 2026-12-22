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
    /// the host's map feature, draws visible lower regions into off-screen images on the render
    /// thread, deepest first.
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

        private static volatile bool installed;
        private static bool failed, told, telling, installing;
        private static int noticeFailures;
        private const int MaxNoticeFailures = 2;

        public static bool Installed => installed;
        internal static bool RestartRequired => failed;

        // ---- startup check after the class patches ----------------------

        /// <summary>Checks the gameplay renderer once. The IL scan covers the stacked boundary
        /// and the checks here cover required hooks, private members and shader registrations.
        /// Progress Renderer checks its optional API during its own installation.</summary>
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
                CheckDrawHook(missing);
                NeedField(missing, typeof(DynamicDrawManager), "map", typeof(Map), false, "DynamicDrawManager.map");
                NeedField(missing, typeof(DynamicDrawManager), "drawThings", typeof(List<Thing>), false, "DynamicDrawManager.drawThings");
                var drawing = NeedField(missing, typeof(DynamicDrawManager), "drawingNow", typeof(bool), false, "DynamicDrawManager.drawingNow");
                if (drawing?.IsInitOnly == true) missing.Add("writable DynamicDrawManager.drawingNow");
                var frame = NeedField(missing, AccessTools.TypeByName("Verse.SectionLayer_SunShadows"), "frame", typeof(int), true, "SectionLayer_SunShadows.frame");
                if (frame?.IsInitOnly == true) missing.Add("writable shadow frame");
                ScanBoundary(missing);
                CheckReflected(missing);
                CheckView(missing);
            }
            catch (Exception e)
            {
                missing.Add("check threw: " + e.GetType().Name + ": " + ABGuard.ExceptionText(e, messageOnly: true));
            }
            // Section regeneration can still use band sun shadows when stacking is unavailable.
            try { CheckShaders(missing); }
            catch (Exception e)
            {
                missing.Add("shader check threw: " + ABGuard.ExceptionText(e, messageOnly: true));
            }
            Missing = missing;
            if (missing.Count > 0)
            {
                ReportError("Stacked rendering unavailable (" + CheckedBuild + "). " + string.Join("; ", missing));
            }
            return missing.Count == 0;
        }

        private static void CheckDrawHook(List<string> missing)
        {
            // Startup constructor order is unspecified. Finish the class patches before inspecting them.
            string owner = HarmonyBoot.Harmony.Id;
            MethodInfo draw = AccessTools.DeclaredMethod(typeof(DynamicDrawManager), nameof(DynamicDrawManager.DrawDynamicThings), Type.EmptyTypes);
            MethodInfo expected = AccessTools.DeclaredMethod(typeof(Patch_DynamicDrawManager_ABStacked), "Postfix");
            var info = draw == null ? null : Harmony.GetPatchInfo(draw);
            if (info == null || expected == null || !HasHook(info.Postfixes, owner, expected))
                missing.Add("DynamicDrawManager.DrawDynamicThings stacked drawing postfix");
        }

        private static bool HasHook(IEnumerable<HarmonyLib.Patch> patches, string owner, MethodInfo expected)
        {
            foreach (var patch in patches)
                if (patch.owner == owner && patch.PatchMethod == expected)
                    return true;
            return false;
        }

        /// <summary>The shaders ship with the mod (1.7/Shaders, Defs/Misc/AB_Shaders.xml).</summary>
        private static void CheckShaders(List<string> missing)
        {
            MethodInfo resolve = AccessTools.Method("Waylith.Rendering.ShaderRegistry:TryResolve");
            ABBandSunShadows.Available = CheckShader(missing, resolve, ABBandSunShadows.ShaderName);
            foreach (string name in new[] { ABStacked.LayerShaderName, ABStacked.ViewShaderName, ABStacked.ShadeShaderName, ABStacked.SolidShaderName, ABStacked.ClearCornerShaderName })
                CheckShader(missing, resolve, name);
        }

        private static bool CheckShader(List<string> missing, MethodInfo resolve, string name)
        {
            try
            {
                if (DefDatabase<ShaderDef>.GetNamedSilentFail(name) == null)
                {
                    missing.Add("shader def " + name);
                    return false;
                }
                object[] args = { name, null };
                if (resolve != null && (bool)resolve.Invoke(null, args)) return true;
                missing.Add("shader " + name + " not registered");
            }
            catch (Exception e)
            {
                missing.Add("shader " + name + ": " + ABGuard.ExceptionText(e, messageOnly: true));
            }
            return false;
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
            return e.GetType().Name + ": " + ABGuard.ExceptionText(e, messageOnly: true);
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
                NeedField(missing, target, "Color", typeof(GpuTextureAllocation), false, "CameraTextureBaker.TargetResources.Color");
                NeedField(missing, target, "ClearRenderPass", typeof(VkRenderPass), false, "CameraTextureBaker.TargetResources.ClearRenderPass");
                NeedField(missing, target, "Framebuffer", typeof(VkFramebuffer), false, "CameraTextureBaker.TargetResources.Framebuffer");
                NeedField(missing, target, "Width", typeof(int), false, "CameraTextureBaker.TargetResources.Width");
                NeedField(missing, target, "Height", typeof(int), false, "CameraTextureBaker.TargetResources.Height");
            }
            if (typeof(SceneGrabPoint).GetConstructor(Any, null, new[] { typeof(string), typeof(int) }, null) == null)
                missing.Add("SceneGrabPoint(string, int)");
            NeedField(missing, typeof(FinalDrawItem), "overrideResources", typeof(MaterialTextureResourceSet<Texture>), false, "FinalDrawItem.overrideResources");
            NeedField(missing, typeof(FinalDrawItem), "overrideUniforms", typeof(MaterialUniformBytes), false, "FinalDrawItem.overrideUniforms");
            NeedField(missing, typeof(FinalDrawItem), "hasOverride", typeof(bool), false, "FinalDrawItem.hasOverride");
            Type offscreen = AccessTools.TypeByName("RimWorldWaylith.Rendering.OffscreenRenderContext");
            if (offscreen == null || !typeof(IRenderContext).IsAssignableFrom(offscreen)
                || offscreen.GetConstructor(Any, null, new[] { typeof(IRenderContext), typeof(VkRenderPass), typeof(VkExtent2D) }, null) == null)
            {
                missing.Add("RimWorldWaylith.Rendering.OffscreenRenderContext(IRenderContext, VkRenderPass, VkExtent2D)");
            }
            NeedField(missing, typeof(MeshDrawSubmission), "captureTarget", typeof(List<MeshDrawCommand>), true, "MeshDrawSubmission.captureTarget");
            NeedField(missing, typeof(MeshDrawSubmission), "captureArena", typeof(DrawPropertyArena), true, "MeshDrawSubmission.captureArena");
        }

        // WindowStack can remove existing singleton windows of the incoming window's exact type.
        private sealed class RendererNotice : Dialog_MessageBox
        {
            public RendererNotice(string text) : base(text) { }
        }

        /// <summary>Tells the player, once per session, why the floors below are blank.</summary>
        public static void TellPlayer()
        {
            if (told || telling || noticeFailures >= MaxNoticeFailures || Missing == null || Missing.Count == 0)
                return;
            telling = true;
            WindowStack windows = null;
            RendererNotice notice = null;
            try
            {
                // QuickStarter replaces the entry window stack when it loads Play.
                if (GenScene.InEntryScene && GenCommandLine.CommandLineArgPassed("quicktest")) return;
                windows = Find.WindowStack;
                if (windows == null) return;
                string text = "AB_StackedCheckFailed".Translate(RimWorld.VersionControl.CurrentVersionStringWithRev, CheckedBuild,
                    Missing.Count, string.Join("\n", Missing.GetRange(0, Math.Min(6, Missing.Count))));
                notice = new RendererNotice(text);
                windows.Add(notice);
                told = true;
            }
            catch (Exception e)
            {
                // PostOpen or another mod's postfix can throw after Add has inserted it.
                if (notice != null)
                    foreach (Window window in windows.Windows)
                        if (ReferenceEquals(window, notice))
                        {
                            told = true;
                            break;
                        }
                if (++noticeFailures == 1)
                    ReportError("Could not show renderer notice. " + ABGuard.ExceptionText(e));
            }
            finally
            {
                telling = false;
            }
        }

        internal static void ReportError(string reason)
        {
            try { Log.Error(ABLog.Tag + " " + reason); }
            catch { } // A log hook can fail during recovery.
        }

        private static void Stop(string reason, string detail)
        {
            if (failed) return;
            failed = true;
            Missing.Add(reason + ". Restart required.");
            LastError = detail;
            ReportError(reason + ". Stacked rendering disabled until restart. " + detail);
            TellPlayer();
        }

        private static void Cleanup(ref Exception failure, Action action)
        {
            try { action(); }
            catch (Exception e) { failure = failure == null ? e : new AggregateException(failure, e); }
        }

        /// <summary>Checks the build and inserts the feature, once. False when either failed.</summary>
        public static bool Ensure()
        {
            if (failed || installing || !UnityData.IsInMainThread)
                return false;
            if (installed)
                return State.view.CheckStatus();
            if (!Check())
            {
                failed = true;
                return false;
            }
            try
            {
                installing = true;
                Install();
                installed = true;
                return true;
            }
            catch (Exception e)
            {
                Stop("install threw: " + ABGuard.ExceptionText(e, messageOnly: true), ABGuard.ExceptionText(e));
                return false;
            }
            finally { installing = false; }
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
        internal static bool BeginIssuedComposite(out bool setupFailed) => State.BeginComposite(CaptureOwner.Issue, out setupFailed);
        internal static void EndIssuedCapture() => State.EndCapture(CaptureOwner.Issue);

        internal static void ClearIssuedCommands()
        {
            State.ClearIssuedFloors();
            State.ClearIssuedComposite();
        }

        internal static bool AbortIssue()
        {
            State.ClearIssuedFloors();
            State.ClearIssuedComposite();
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
            private static int issuedFloors;

            public static bool HasIssuedFloor(int band) => (issuedFloors & (1 << band)) != 0;

            public static void ClearIssuedFloors()
            {
                if (owner != CaptureOwner.None)
                    return;

                for (int pending = issuedFloors; pending != 0; pending &= pending - 1)
                {
                    int band = System.Numerics.BitOperations.TrailingZeroCount(pending);
                    lists[band].Clear();
                    marks[band].Clear();
                }
                issuedFloors = 0;
            }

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
                    var item = fr.GetFeatureAt(i);
                    if (item is Feature || item is ViewFeature)
                        throw new InvalidOperationException("stacked feature already registered");
                    if (item is MapRenderFeature)
                    {
                        if (at >= 0) throw new InvalidOperationException("multiple map render features");
                        at = i;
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
                var host = fr.GetFeatureAt(at);
                Feature made = new Feature(app.GraphicsDevice, app.RenderContext, baker);
                ViewFeature upper = PrepareView(app, fr, at);
                var harmony = new Harmony("astryl.asabovesobelow.stackedview");
                if (Harmony.HasAnyPatches(harmony.Id))
                    throw new InvalidOperationException("stacked view patch owner already in use");

                void Shutdown(EngineApplication _)
                {
                    if (!installed) return;
                    Exception error = null;
                    Cleanup(ref error, upper.Shutdown);
                    Cleanup(ref error, made.Shutdown);
                    if (error != null) ReportError("Stacked shutdown failed. " + ABGuard.ExceptionText(error));
                }
                try
                {
                    PatchView(harmony);
                    app.BeforeGraphicsShutdown += Shutdown;
                    fr.InsertFeature(at, made);
                    fr.InsertFeature(at + 2, upper);
                    if (!ReferenceEquals(fr.GetFeatureAt(at), made) || !ReferenceEquals(fr.GetFeatureAt(at + 1), host)
                        || !ReferenceEquals(fr.GetFeatureAt(at + 2), upper))
                        throw new InvalidOperationException("stacked feature order changed during installation");
                    feature = made;
                    view = upper;
                    ViewSlots = upper.SlotCount;
                }
                catch (Exception cause)
                {
                    Exception rollback = null;
                    Cleanup(ref rollback, () => fr.RemoveFeature(upper, dispose: false));
                    Cleanup(ref rollback, () => fr.RemoveFeature(made, dispose: false));
                    Cleanup(ref rollback, () => app.BeforeGraphicsShutdown -= Shutdown);
                    Cleanup(ref rollback, () => harmony.UnpatchAll(harmony.Id));
                    Cleanup(ref rollback, () =>
                    {
                        if (Harmony.HasAnyPatches(harmony.Id))
                            throw new InvalidOperationException("stacked view hooks remain");
                        for (int i = 0; i < fr.GetFeatureCount(); i++)
                            if (ReferenceEquals(fr.GetFeatureAt(i), made) || ReferenceEquals(fr.GetFeatureAt(i), upper))
                                throw new InvalidOperationException("inert stacked feature remains");
                    });
                    if (rollback != null)
                        throw new InvalidOperationException(ABGuard.ExceptionText(cause, true) + ". Rollback failed: "
                            + ABGuard.ExceptionText(rollback), cause);
                    throw;
                }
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
                // A public capture can take over a slot after issue. Its contents
                // cannot become part of an issue payload or its cleanup.
                if (requested == CaptureOwner.Issue)
                    issuedFloors |= 1 << band;
                else
                    issuedFloors &= ~(1 << band);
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
            public int band, traceId, capture;
            public List<FinalDrawItem> items, persistent;
            public FloorScene scene;
            public VkImage color;
            public List<FinalDrawItem> readers;
            public List<SceneGrabPoint> grabs;

            public List<FinalDrawItem> waterReaders;
            public MeshDrawFrame frame, waterFrame;
            public MeshBatchRenderer waterRenderer;

            private MeshDrawFrame WaterFrame()
            {
                return waterFrame ??= MeshDrawFrame.Rent(frame.FrameNumber, frame.View,
                    MeshDrawFrame.RentList(), MeshDrawFrame.RentList(), frame.SunDirection);
            }

            public void AddKept(FinalDrawItem item)
            {
                if (SkipLight(item)) return;
                if (item.PassId == RenderPassIds.WaterDepth)
                    WaterFrame().PersistentDraws.Add(item);
                else
                    persistent.Add(item);
            }

            private static bool SkipLight(FinalDrawItem item) =>
                ABGpuTrace.NoLight && item.Binding.Shader.Name == ABGpuTrace.LightShader;

            public void Add(FinalDrawItem item)
            {
                if (SkipLight(item)) return;
                // Water and scene-copy readers get a per-draw texture when they are recorded.
                if ((ABGpuTrace.NoSettingsDraws || ABGpuTrace.NoSettings) &&
                    (item.HasOverride || ReadsWater(item) || item.Binding.Shader.SceneGrab != null)) return;
                if (item.PassId == RenderPassIds.WaterDepth)
                {
                    WaterFrame().Draws.Add(item);
                    return;
                }

                if ((ABGpuTrace.NoWater && ReadsWater(item)) ||
                    (ABGpuTrace.NoGrabs && item.Binding.Shader.SceneGrab != null)) return;
                items.Add(item);
                if (empty || (item.PassId != 0 && item.PassId != RenderPassIds.MapMain))
                    return;
                if (ReadsWater(item))
                    (waterReaders ??= new()).Add(item);
                SceneGrabPoint grab = item.Binding.Shader.SceneGrab;
                if (grab == null)
                    return;
                (readers ??= new()).Add(item);
                grabs ??= new();
                if (!grabs.Contains(grab)) grabs.Add(grab);
            }

            public VkRenderPass clearPass;
            public VkFramebuffer framebuffer;
            public IRenderContext offscreen;
            public MeshBatchRenderer renderer;
            public int width, height;
            public VkRect2D area, compositeArea;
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
                    var floor = floors[i];
                    floor.frame?.Dispose();
                    floor.waterFrame?.Dispose();
                    if (floor.scene != null) Interlocked.Decrement(ref floor.scene.users);
                }
                floors.Clear();
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) != 0)
                {
                    return;
                }
                if (floors.Count > 0) ABGpuTrace.Event($"dispose capture={captureNumber} recorded={recorded}/{required}");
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

        /// <summary>For tests: lower-floor submissions of their own.</summary>
        public static int SeparateSubmits;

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
                    owner.RecordFloors(in ctx, p);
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
            // The water pass needs its own frame setup and draw scratch for each active band.
            private readonly MeshBatchRenderer[] waterRenderers = new MeshBatchRenderer[MaxFloors];
            // These belong to the render thread until the device is idle at shutdown.
            private WaterDepthTargets waterDepth;
            private GpuTextureAllocation waterPlaceholder;

            private static readonly Type offscreenType = AccessTools.TypeByName("RimWorldWaylith.Rendering.OffscreenRenderContext");
            private static readonly MethodInfo getTarget = AccessTools.Method(typeof(CameraTextureBaker), "GetOrCreateTarget");
            private static readonly Type targetType = AccessTools.Inner(typeof(CameraTextureBaker), "TargetResources");
            // A feature belongs to one graphics device. Never resize a target still used by a payload.
            private readonly Dictionary<(VkFormat, int, int), FloorScene> scenes = new();
            private const int SceneCaptureGrace = 4;
            private int sceneCapture;
            private static readonly FieldInfo tColor = AccessTools.Field(targetType, "Color");

            private void RetireScenes()
            {
                sceneCapture++;
                foreach (var pair in scenes)
                {
                    var scene = pair.Value;
                    // Trim before admission: four missed captures can evict on the reader's return.
                    // The grace period only controls reuse. The payload count protects pending work.
                    if (unchecked(sceneCapture - scene.lastCapture) <= SceneCaptureGrace || Volatile.Read(ref scene.users) != 0)
                        continue;
                    scenes.Remove(pair.Key);
                    scene.Dispose();
                }
            }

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
                if (!installed) return;
                Interlocked.Exchange(ref State.rebuildRequested, 1);
                if (renderTarget is IRenderContext context)
                {
                    VkExtent2D extent = context.GetExtent();
                    waterDepth?.EnsureSized(context.FramesInFlight, extent.Width, extent.Height);
                    for (int i = 0; i < renderers.Length; i++)
                    {
                        Volatile.Read(ref renderers[i])?.OnRenderContextRebuilt(context);
                        Volatile.Read(ref waterRenderers[i])?.OnRenderContextRebuilt(context);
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
                Exception error = null;
                Cleanup(ref error, ClearIssuedCommands);
                Cleanup(ref error, () => State.Forget("shutdown"));
                gd.WaitIdleAndRun(() =>
                {
                    if (!ownPool.IsNull())
                    {
                        gd.Device.DestroyFence(ownFence, gd.Device.VkAllocator);
                        gd.Device.DestroyCommandPool(ownPool, gd.Device.VkAllocator);
                        ownPool = default;
                    }
                    foreach (var scene in scenes.Values) Cleanup(ref error, scene.Dispose);
                    scenes.Clear();
                    if (waterDepth != null)
                    {
                        Cleanup(ref error, waterDepth.Dispose);
                        Cleanup(ref error, waterDepth.Output.Dispose);
                        waterDepth = null;
                    }
                    if (waterPlaceholder != null) Cleanup(ref error, waterPlaceholder.Dispose);
                    waterPlaceholder = null;
                    for (int i = 0; i < renderers.Length; i++)
                    {
                        if (waterRenderers[i] != null) Cleanup(ref error, waterRenderers[i].Dispose);
                        waterRenderers[i] = null;
                        if (renderers[i] != null) Cleanup(ref error, renderers[i].Dispose);
                        renderers[i] = null;
                    }
                });
                LiveRenderers = 0;
                if (error != null) ReportError("Lower shutdown failed. " + ABGuard.ExceptionText(error));
            }

            public object CaptureFrame(in FrameTiming timing)
            {
                if (!installed) return null;
                active = false;
                State.prepared = null;
                State.mapFrame = null;
                PassCount = 0;
                Payload p = null;
                try
                {
                    ABStacked.Maintain();
                    if (Find.CurrentMap != null && !Find.CurrentMap.Disposed)
                        ABGpuTrace.Capture(timing.FrameNumber, Requests.Count);
                    if (shutDown)
                    {
                        return null;
                    }
                    if (scenes.Count != 0) RetireScenes();
                    p = new Payload();
                    // Every image a quad or a pass used since the last frame stays alive until
                    // this frame retires, whether or not its pass is built below.
                    ABStacked.TakeRefs(p.images);
                    if (!State.view.CheckStatus() || !ABStacked.On || State.owner != CaptureOwner.None
                        || Requests.Count == 0 || RequestFrame != UnityEngine.Time.frameCount)
                    {
                        return Finish(p);
                    }
                    long start = Stopwatch.GetTimestamp();
                    if (ABGpuTrace.Sync) gd.WaitIdleAndRun(static () => { });
                    p.captureNumber = timing.FrameNumber;
                    string failure = Build(p);
                    if (failure == null)
                    {
                        State.prepared = p;
                        PassCount = p.required;
                        active = p.required > 0;
                        if (active)
                            ABStacked.NoteCaptureSuccess(view: false);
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
                    ABStacked.NoteCaptureException(e, view: false);
                    return p;
                }
                finally
                {
                    targetArgs[0] = null;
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
                State.ClearIssuedFloors();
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

            private static FinalDrawItem Make(DrawItemFactory maker, in MeshDrawCommand c, DrawPropertyArena arena, string keywords, int queueOrder)
            {
                ushort rank = Rank(in c);
                if (!ABGpuTrace.NoSettings || c.PropertyRange.IsEmpty)
                    return maker.TryMake(in c, arena, keywords, queueOrder, null, rank);
                var plain = new MeshDrawCommand(c.Mesh, c.Material, default, c.Matrix, c.SubmeshIndex, c.PassId, c.Instancing, c.RenderQueueOverride, c.Layer, c.Storage);
                return maker.TryMake(in plain, arena, keywords, queueOrder, null, rank);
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
                    if (!State.HasIssuedFloor(q.band))
                        return "lower capture ownership";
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
                        band = q.band, traceId = img.traceId, capture = p.captureNumber,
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
                    var allocation = (GpuTextureAllocation)tColor.GetValue(res);
                    ABGpuTrace.Event($"capture={f.capture} lower={img.traceId} band={q.band} image={allocation.Image.VkHandle:x} view={allocation.ImageView.VkHandle:x} fb={f.framebuffer.VkHandle:x} layout={allocation.CurrentLayout} refs={img.refs}");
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
                        FinalDrawItem item = Make(maker, in c, arena, keywords, queueOrder);
                        if (item != null)
                        {
                            made++;
                            if (c.Instancing != null)
                            {
                                instanced++;
                            }
                            fp.Add(item);
                        }
                    }

                    void AddKept(Entry entry)
                    {
                        KeptSet set = entry.set;
                        set.AddRef();
                        p.kept.Add(set);
                        FinalDrawItem[] its = set.items;
                        for (int i = 0; i < its.Length; i++)
                        {
                            if (its[i] != null)
                            {
                                // Readers need a frame-owned descriptor override. Never
                                // mutate a kept item shared with other payloads.
                                if (its[i].Binding.Shader.SceneGrab != null || ReadsWater(its[i]))
                                {
                                    MeshDrawCommand cmd = entry.cmds[i];
                                    var reader = Make(maker, in cmd, arena, keywords, entry.orders[i]);
                                    if (reader != null)
                                    {
                                        made++;
                                        fp.Add(reader);
                                    }
                                    continue;
                                }
                                fp.AddKept(its[i]);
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
                                            e.cmds.Add(cmd);
                                            e.orders.Add(o + (q - s0));
                                        }
                                        else
                                        {
                                            Add(q, o + Math.Min(q - s0, e.slot[li] - 1));
                                        }
                                    }
                                }
                                State.Remake(e, maker, arena, keywords);
                                e.ready = true;
                                AddKept(e);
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
                                            fp.Add(item);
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
                                    AddKept(e);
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
                }

                long tWalk = Stopwatch.GetTimestamp();
                FloorListTicks += tWalk - tFloors;
                // The frame's other draws (issued once for the whole map), picked out by where
                // they are. Persistent sources are left out: their items are shared with the
                // map pass and carry state from its renderer.
                MeshDrawCommand[] commands = snap.Commands;
                int total = ABGpuTrace.NoEffects ? 0 : snap.CommandCount;
                for (int i = 0; i < total; i++)
                {
                    ref MeshDrawCommand c = ref commands[i];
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
                        FinalDrawItem item = Make(maker, in c, arena, keywords, Math.Min(order[k]++, 0x7FFFF));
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
                            p.floors[k].Add(item);
                        }
                    }
                }
                WalkTicks += Stopwatch.GetTimestamp() - tWalk;
                int count2 = 0;
                for (int k = 0; k < n; k++)
                {
                    FloorPass f = p.floors[k];
                    count2 += f.items.Count + f.persistent.Count;
                    if (f.waterFrame != null)
                    {
                        count2 += f.waterFrame.Draws.Count + f.waterFrame.PersistentDraws.Count;
                        if (f.waterReaders != null)
                        {
                            int band = Requests[k].band;
                            var renderer = waterRenderers[band];
                            if (renderer == null)
                            {
                                renderer = new MeshBatchRenderer(gd, rc);
                                Volatile.Write(ref waterRenderers[band], renderer);
                            }
                            f.waterRenderer = renderer;
                        }
                    }
                    if (f.readers == null) continue;
                    var image = Requests[k].image;
                    var color = (GpuTextureAllocation)tColor.GetValue(image.target);
                    f.color = color.Image;
                    var key = (color.Format, f.width, f.height);
                    if (!scenes.TryGetValue(key, out var scene))
                    {
                        scene = new FloorScene(gd.Device, color.Format, f.width, f.height);
                        scenes.Add(key, scene);
                    }
                    scene.lastCapture = sceneCapture;
                    Interlocked.Increment(ref scene.users);
                    f.scene = scene;
                    // Every copy needs the full scene. Only the last slice feeds just the compositor.
                    int x = Math.Max(0, f.area.Offset.X - 2);
                    int y = Math.Max(0, f.area.Offset.Y - 2);
                    int right = Math.Min(f.width, f.area.Offset.X + f.area.Extent.Width + 2);
                    int bottom = Math.Min(f.height, f.area.Offset.Y + f.area.Extent.Height + 2);
                    f.compositeArea = new VkRect2D
                    {
                        Offset = new VkOffset2D { X = x, Y = y },
                        Extent = new VkExtent2D { Width = right - x, Height = bottom - y },
                    };
                    f.area = new VkRect2D { Extent = new VkExtent2D { Width = f.width, Height = f.height } };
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
            public void RecordFloors(in FrameContext ctx, Payload p)
            {
                if (normalBlend != ABGpuTrace.NormalBlend)
                {
                    normalBlend = !normalBlend;
                    // Kept draws remember the pipeline they were first drawn with.
                    for (int i = 0; i < renderers.Length; i++) Volatile.Read(ref renderers[i])?.BumpPipelineVersion();
                }
                if (ABGpuTrace.Separate && p.required > 0) RecordSeparately(in ctx, p);
                else RecordInto(in ctx, p);
            }

            // Diagnostic switches, used on the render thread.
            private static bool normalBlend;
            private VkCommandPool ownPool;
            private CommandBuffer ownCommands;
            private VkFence ownFence;

            /// <summary>Submits the lower floors alone and waits for them, as CameraTextureBaker does.
            /// Earlier frames finish first, so nothing else is on the GPU.</summary>
            private void RecordSeparately(in FrameContext ctx, Payload p)
            {
                DeviceEx device = gd.Device;
                if (ownPool.IsNull())
                {
                    ownPool = device.CreateCommandPool(new VkCommandPoolCreateInfo
                    {
                        QueueFamilyIndex = gd.GraphicsFamilyIndex,
                        Flags = VkCommandPoolCreateFlags.ResetCommandBufferBit,
                    }, device.VkAllocator);
                    ownCommands = device.AllocateCommandBuffer(new VkCommandBufferAllocateInfo
                    {
                        CommandPool = ownPool,
                        Level = VkCommandBufferLevel.Primary,
                    });
                    ownFence = device.CreateFence(new VkFenceCreateInfo(), device.VkAllocator);
                }
                gd.WaitIdle();
                ownCommands.Begin(VkCommandBufferUsageFlags.OneTimeSubmitBit);
                RecordInto(new FrameContext(ctx.RenderContext, ctx.Resources, ownCommands), p);
                ownCommands.End();
                device.ResetFences(new ReadOnlySpan<VkFence>(in ownFence));
                gd.SubmitGraphics(default, default, new Span<CommandBuffer>(ref ownCommands), default, ownFence, "ABStackedWaylith.cs", "RecordSeparately");
                device.WaitForFence(ownFence, -1);
                SeparateSubmits++;
            }

            private unsafe void RecordInto(in FrameContext ctx, Payload p)
            {
                CommandBuffer cb = ctx.CommandBuffer;
                int draws = 0;
                foreach (FloorPass floor in p.floors)
                    if (!floor.empty) draws += floor.items.Count + floor.persistent.Count;
                ABGpuTrace.StartFrame(draws, p.captureNumber);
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
                    string label = $"capture={p.captureNumber} slot={ctx.SubmissionFrameIndex} lower={f.traceId} band={f.band}";
                    using var floorScope = new ABGpuTrace.Scope(cb, $"{label} draws={f.items.Count} kept={f.persistent.Count} grabs={f.grabs?.Count ?? 0}");
                    if (f.waterReaders != null)
                    {
                        using var waterScope = new ABGpuTrace.Scope(cb, $"{label} water");
                        RecordWater(in ctx, f);
                    }
                    // Keep the real context: its frame slot picks the buffers the renderer reuses. Since
                    // 1.7.5041 the offscreen one always says slot 0 of 1, because the host waits for each bake.
                    IRenderContext target = f.offscreen;
                    FrameContext fc = new FrameContext(ctx.RenderContext, ctx.Resources, cb, target.GetRenderPass(), f.framebuffer,
                        target.GetExtent(), target.SampleCount, target.ColorFormat, target.DepthFormat);
                    clear[0] = new VkClearValue
                    {
                        Color = new VkClearColorValue { Float32 = new float4(f.clear.r, f.clear.g, f.clear.b, f.clear.a) },
                    };
                    clear[1] = new VkClearValue
                    {
                        DepthStencil = new VkClearDepthStencilValue { Depth = 0f, Stencil = 0 },
                    };
                    // Kept items come in the order the floor drew them; the merge wants them sorted.
                    if (f.persistent.Count > 1)
                    {
                        f.persistent.Sort(DrawSortKeyComparer.Instance);
                    }
                    if (f.scene == null)
                    {
                        RecordSlice(cb, f, in fc, clear, f.clearPass, int.MinValue, int.MaxValue);
                    }
                    else
                    {
                        f.scene.Bind(f);
                        int start = int.MinValue, index = 0;
                        VkRenderPass pass = f.scene.first;
                        while (index < f.grabs.Count)
                        {
                            int end = f.grabs[index].Queue;
                            RecordSlice(cb, f, in fc, clear, pass, start, end);
                            do
                            {
                                using var grabScope = new ABGpuTrace.Scope(cb, $"{label} scene copy queue={end}");
                                f.scene.Grab(cb, f.grabs[index++], f.color);
                            }
                            while (index < f.grabs.Count && f.grabs[index].Queue == end);

                            const VkPipelineStageFlags tests = VkPipelineStageFlags.EarlyFragmentTestsBit | VkPipelineStageFlags.LateFragmentTestsBit;
                            var barrier = new VkMemoryBarrier
                            {
                                SrcAccessMask = VkAccessFlags.DepthStencilAttachmentWriteBit,
                                DstAccessMask = VkAccessFlags.DepthStencilAttachmentReadBit | VkAccessFlags.DepthStencilAttachmentWriteBit,
                            };
                            cb.PipelineBarrier(tests, tests, VkDependencyFlags.None, new ReadOnlySpan<VkMemoryBarrier>(in barrier), default, default);
                            pass = f.scene.resume;
                            start = end;
                        }
                        RecordSlice(cb, f, in fc, clear, pass, start, int.MaxValue, afterLastGrab: true);
                    }
                    p.recorded++;
                }
            }

            private unsafe void RecordWater(in FrameContext ctx, FloorPass floor)
            {
                if (waterDepth == null)
                {
                    waterDepth = new WaterDepthTargets(gd);
                    // EnsureSized replaces the constructor's 1x1 texture allocation.
                    waterPlaceholder = waterDepth.Output.GpuResource;
                    waterDepth.EnsureSized(ctx.RenderContext.FramesInFlight, floor.width, floor.height);
                }
                PassAttachment attachment = waterDepth.Attachment;
                FrameContext fc = attachment.MakeFrameContext(in ctx);
                CommandBuffer cb = fc.CommandBuffer;

                // Order reuse after earlier sampling and writes on the same graphics queue.
                // Vanilla's clear pass makes the new height field visible to fragment readers.
                const VkPipelineStageFlags stages = VkPipelineStageFlags.FragmentShaderBit | VkPipelineStageFlags.ColorAttachmentOutputBit;
                var barrier = new VkMemoryBarrier
                {
                    SrcAccessMask = VkAccessFlags.ShaderReadBit | VkAccessFlags.ColorAttachmentWriteBit,
                    DstAccessMask = VkAccessFlags.ColorAttachmentWriteBit,
                };
                cb.PipelineBarrier(stages, stages, VkDependencyFlags.None,
                    new ReadOnlySpan<VkMemoryBarrier>(in barrier), default, default);

                VkRect2D area = new VkRect2D(fc.Extent);
                var viewport = new VkViewport
                {
                    Width = floor.width,
                    Height = floor.height,
                    MaxDepth = 1f,
                };
                fixed (VkClearValue* clear = attachment.ClearValues)
                {
                    cb.BeginRenderPass(new VkRenderPassBeginInfo
                    {
                        RenderPass = fc.RenderPass,
                        Framebuffer = fc.Framebuffer,
                        RenderArea = area,
                        ClearValueCount = attachment.ClearValues.Length,
                        ClearValues = clear,
                    }, VkSubpassContents.Inline);
                }
                cb.SetViewport(0, new ReadOnlySpan<VkViewport>(in viewport));
                cb.SetScissor(0, new ReadOnlySpan<VkRect2D>(in area));
                if (floor.waterFrame != null)
                {
                    if (floor.waterFrame.PersistentDraws.Count > 1)
                        floor.waterFrame.PersistentDraws.Sort(DrawSortKeyComparer.Instance);
                    floor.waterRenderer.RecordPass(in fc, floor.waterFrame, RenderPassIds.WaterDepth,
                        colorAttachmentCount: 1, mergeBySortKey: true);
                }
                cb.EndRenderPass();
                waterDepth.MarkSampleable();

                foreach (FinalDrawItem draw in floor.waterReaders)
                    BindTexture(draw, WaterOutputId, waterDepth.Output);
            }

            private static unsafe void RecordSlice(CommandBuffer cb, FloorPass f, in FrameContext fc,
                VkClearValue* clear, VkRenderPass pass, int start, int end, bool afterLastGrab = false)
            {
                using var slice = new ABGpuTrace.Scope(cb, $"capture={f.capture} band={f.band} lower={f.traceId} queues=[{start},{end})");
                cb.BeginRenderPass(new VkRenderPassBeginInfo
                {
                    RenderPass = pass,
                    Framebuffer = f.framebuffer,
                    RenderArea = f.area,
                    ClearValueCount = 2,
                    ClearValues = clear,
                }, VkSubpassContents.Inline);
                // The viewport covers the target to align it with the view.
                var viewport = new VkViewport
                {
                    X = 0f,
                    Y = 0f,
                    Width = f.width,
                    Height = f.height,
                    MinDepth = 0f,
                    MaxDepth = 1f,
                };
                VkRect2D scissor = afterLastGrab ? f.compositeArea : f.area;
                cb.SetViewport(0, new ReadOnlySpan<VkViewport>(in viewport));
                cb.SetScissor(0, new ReadOnlySpan<VkRect2D>(in scissor));
                // The floor's pipelines keep alpha as coverage (ABStackedView.cs).
                bool scoped = !normalBlend;
                MeshPipelineCache outer = scoped ? State.EnterScope(f.renderer) : null;
                try
                {
                    f.renderer.RecordPass(in fc, f.frame, RenderPassIds.MapMain, null, null, start, end, -1, mergeBySortKey: true);
                }
                finally
                {
                    if (scoped) State.ExitScope(outer);
                }
                cb.EndRenderPass();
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

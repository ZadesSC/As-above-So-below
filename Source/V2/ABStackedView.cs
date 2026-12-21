using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Brutal.Numerics;
using Brutal.VulkanApi;
using HarmonyLib;
using RimWorldWaylith.Rendering;
using Verse;
using Waylith;
using Waylith.Graphics;
using Waylith.Rendering;

namespace AsAboveSoBelow
{
    /// <summary>Runs the renderer check once the game has loaded, so a build the mod cannot
    /// draw on is reported at startup.</summary>
    [StaticConstructorOnStartup]
    public static class ABStackedViewBoot
    {
        static ABStackedViewBoot()
        {
            try
            {
                if (!ABStackedWaylith.Check())
                    LongEventHandler.QueueLongEvent(ABStackedWaylith.TellPlayer, null, false, null);
            }
            catch (Exception e)
            {
                ABStackedWaylith.ReportError("Renderer check failed. " + ABGuard.ExceptionText(e));
            }
        }
    }

    [HarmonyPatch]
    internal static class Patch_StackedEntryNotice
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(UIRoot_Entry), nameof(UIRoot_Entry.Init));
            yield return AccessTools.DeclaredMethod(typeof(RimWorld.UIRoot_Play), nameof(RimWorld.UIRoot_Play.Init));
        }

        private static void Postfix() => ABStackedWaylith.TellPlayer();
    }

    /// <summary>
    /// The viewed floor in its own image.
    ///
    /// On a frame that shows lower floors, the game's map pass draws into an image the mod
    /// owns, cleared to (0,0,0,0), in place of the scene image. Each frame slot (submission in
    /// flight) has its own image. A feature right after the map feature then draws the layers
    /// onto the scene image: the lower floors' images, deepest first, and the viewed floor's
    /// image on top. A scene grab inside the redirected pass gets the same layers, as drawn so
    /// far. On other frames nothing is changed.
    ///
    /// Alpha has to mean coverage in those images. The host blends alpha with the colour's
    /// factors for every blend but plain alpha blending, so the lighting overlay, shadows and
    /// glows would change the alpha already there. While the redirected map pass and the lower
    /// floors' passes are recorded, the pipelines their own renderers ask for get alpha factors
    /// that add coverage (alpha blends), replace it (replacing blends) or leave it (every other
    /// blend). The scope is per thread and names the renderer it is for, so other renderers
    /// (camera bakes, the water prepass, the compositor) keep the host's pipelines.
    ///
    /// Known limit: the composite clears the scene image's depth; nothing in the host reads it
    /// after the map pass.
    /// </summary>
    public static partial class ABStackedWaylith
    {
        // Capture skips are written on the main thread. Record skips count prepared views
        // refused on the render thread. Keep the last reason without logging every frame.
        public static int ViewSkips, RecordSkips;
        public static string LastViewSkip, LastRecordSkip;
        public static int RedirectedFrames, BackdropFrames, ScopedPipelines, LayeredGrabCount;
        private static int previousLower, previousView, previousRecord, previousFrame = -1;
        private static int previousWidth, previousHeight, refusedFrames;
        private static double firstRefusal, nextSkipWarning;

        // Main thread, before the next capture. Record can lag capture, so these deltas
        // indicate persistent trouble, never which payload should be redirected.
        internal static void ObserveSkips(bool drawingMap)
        {
            int frame = UnityEngine.Time.frameCount;
            int record = Volatile.Read(ref RecordSkips);
            int width = UnityEngine.Screen.width, height = UnityEngine.Screen.height;
            bool issued = drawingMap && Requests.Count > 0 && RequestFrame == frame;
            string stage = Skipped != previousLower ? "lower" : ViewSkips != previousView ? "view"
                : record != previousRecord ? "record" : null;
            bool continuous = issued && previousFrame == frame - 1 && width == previousWidth && height == previousHeight;
            previousFrame = issued ? frame : -1;
            previousWidth = width;
            previousHeight = height;
            previousLower = Skipped;
            previousView = ViewSkips;
            previousRecord = record;
            if (!continuous || stage == null)
            {
                refusedFrames = 0;
                return;
            }
            double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
            if (++refusedFrames == 1)
            {
                firstRefusal = now;
            }
            if (refusedFrames >= 30 && now - firstRefusal >= 1 && now >= nextSkipWarning)
            {
                nextSkipWarning = now + 30;
                string reason = stage == "lower" ? LastSkip : stage == "view" ? LastViewSkip : LastRecordSkip;
                Log.Warning(ABLog.Tag + " Stacked rendering skipped for " + refusedFrames + " consecutive frames. Latest "
                    + stage + " refusal: " + reason + " (frame " + frame + ", " + CheckedBuild
                    + ", lower/view/record skips " + Skipped + "/" + ViewSkips + "/" + record + ").");
            }
        }

        /// <summary>For tests: compositor renderers made (one at most), and composites recorded
        /// per frame slot.</summary>
        public static int CompositorsMade;
        public static readonly int[] SlotComposites = new int[MaxSlots];

        /// <summary>Frame slots the viewed images support; one view material each.</summary>
        public const int MaxSlots = 4;

        /// <summary>Render queues of the composite quads: one per lower floor from
        /// <see cref="LayerQueue"/>, one per frame slot from <see cref="ViewQueue"/>.</summary>
        public const int LayerQueue = 3000, ViewQueue = 3900;

        public const string SolidMaterialName = "ABStackedSolid";

        /// <summary>The cap's clear square under atlas rim tiles (SectionLayer_ABMountainCap).</summary>
        public const string ClearCornerMaterialName = "ABClearCorner";

        private static bool TryCoverageBlend(MaterialBinding material, BlendState blend, out BlendState coverage)
        {
            if (material?.DebugName == SolidMaterialName)
            {
                // Keep colour and replace alpha with the draw's own.
                coverage = new BlendState(true, BlendFactor.Zero, BlendFactor.One, BlendOp.Add,
                    BlendFactor.One, BlendFactor.Zero, BlendOp.Add);
                return true;
            }
            if (material?.DebugName == ClearCornerMaterialName)
            {
                coverage = new BlendState(true, BlendFactor.One, BlendFactor.Zero, BlendOp.Add,
                    BlendFactor.One, BlendFactor.Zero, BlendOp.Add);
                return true;
            }
            coverage = blend;
            if (!blend.Enabled) return false;

            bool source = blend.ColorOp == BlendOp.Add &&
                (blend.SrcColor == BlendFactor.SrcAlpha || blend.SrcColor == BlendFactor.One);
            BlendFactor sa = BlendFactor.Zero, da = BlendFactor.One;
            if (source && blend.DstColor == BlendFactor.OneMinusSrcAlpha)
            {
                sa = BlendFactor.One;
                da = BlendFactor.OneMinusSrcAlpha;
            }
            else if (source && blend.DstColor == BlendFactor.Zero)
            {
                sa = BlendFactor.One;
                da = BlendFactor.Zero;
            }
            coverage = blend with { SrcAlpha = sa, DstAlpha = da, AlphaOp = BlendOp.Add };
            return true;
        }

        private const BindingFlags AnyMember = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        /// <summary>The frame slots of this session's renderer (frames in flight); 0 before
        /// the feature is installed.</summary>
        public static int ViewSlots { get; private set; }

        /// <summary>The global texture name of a frame slot's viewed image.</summary>
        public static string ViewTextureName(int slot) => "_ABStackedViewed" + slot;

        /// <summary>For tests: true while the calling thread records a pass whose pipelines
        /// keep alpha as coverage.</summary>
        public static bool InCoverageScope => installed && State.InScope;

        /// <summary>The members the redirect reaches by name.</summary>
        private static void CheckView(List<string> missing)
        {
            Type feature = typeof(MapRenderFeature);
            Type pass = feature.GetNestedType("MapMainPass", AnyMember);
            if (pass == null)
            {
                missing.Add("MapRenderFeature.MapMainPass");
                return;
            }
            var owned = NeedField(missing, typeof(SceneColorTargets), "targets", typeof(Waylith.Rendering.RenderTexture[]), false, "SceneColorTargets.targets");
            if (owned?.IsInitOnly == true) missing.Add("writable SceneColorTargets.targets");
            NeedField(missing, feature, "sceneTargets", typeof(SceneColorTargets), false, "MapRenderFeature.sceneTargets");
            NeedField(missing, pass, "sceneTargets", typeof(SceneColorTargets), false, "MapMainPass.sceneTargets");
            NeedField(missing, pass, "sceneGrabTargets", typeof(SceneGrabTargets), false, "MapMainPass.sceneGrabTargets");
            NeedField(missing, pass, "renderer", typeof(MeshBatchRenderer), false, "MapMainPass.renderer");
            NeedField(missing, typeof(MeshBatchRenderer), "pipelines", typeof(MeshPipelineCache), false, "MeshBatchRenderer.pipelines");
            if (RecordMethod(pass) == null)
            {
                missing.Add("MapMainPass's IRenderPass.Record(in FrameContext, object)");
            }
            MethodInfo capture = AccessTools.DeclaredMethod(feature, "CaptureFrame");
            if (capture == null || capture.ReturnType != typeof(object))
            {
                missing.Add("MapRenderFeature.CaptureFrame returning object");
            }
            MethodInfo grab = GrabMethod();
            if (grab == null || grab.ReturnType != typeof(void))
            {
                missing.Add("SceneGrabTargets.RecordGrab(CommandBuffer, SceneGrabPoint, VkImage)");
            }
            MethodInfo target = AccessTools.DeclaredMethod(typeof(SceneGrabTargets), "GetOrCreateTarget", new[] { typeof(SceneGrabPoint) });
            if (target == null || target.ReturnType != typeof(Waylith.Rendering.RenderTexture))
            {
                missing.Add("SceneGrabTargets.GetOrCreateTarget(SceneGrabPoint) returning RenderTexture");
            }
            MethodInfo attach = AccessTools.DeclaredMethod(typeof(SceneGrabTargets), "AttachToPoint", new[] { typeof(SceneGrabPoint), typeof(Waylith.Rendering.RenderTexture) });
            if (attach == null || !attach.IsStatic)
            {
                missing.Add("SceneGrabTargets.AttachToPoint(SceneGrabPoint, RenderTexture)");
            }
            MethodInfo pipeline = PipelineMethod();
            if (pipeline == null || pipeline.IsStatic)
            {
                missing.Add("MeshPipelineCache.GetOrCreatePipeline with (in PipelineState pipelineState, byte passId, MaterialBinding mat)");
            }
        }

        private static MethodInfo RecordMethod(Type pass)
        {
            // The interface's own entry: the renderer calls that one, and the public method it
            // forwards to is small enough to be compiled into it.
            Type[] args = { typeof(FrameContext).MakeByRefType(), typeof(object) };
            return pass.GetMethod("Waylith.Rendering.IRenderPass.Record", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, args, null);
        }

        private static MethodInfo GrabMethod()
        {
            return AccessTools.DeclaredMethod(typeof(SceneGrabTargets), "RecordGrab", new[] { typeof(CommandBuffer), typeof(SceneGrabPoint), typeof(VkImage) });
        }

        private static MethodInfo PipelineMethod()
        {
            MethodInfo m = AccessTools.DeclaredMethod(typeof(MeshPipelineCache), "GetOrCreatePipeline");
            if (m == null)
            {
                return null;
            }
            bool state = false, pass = false, mat = false;
            foreach (ParameterInfo p in m.GetParameters())
            {
                state |= p.Name == "pipelineState" && p.ParameterType == typeof(PipelineState).MakeByRefType();
                pass |= p.Name == "passId" && p.ParameterType == typeof(byte);
                mat |= p.Name == "mat" && p.ParameterType == typeof(MaterialBinding);
            }
            return state && pass && mat ? m : null;
        }

        /// <summary>Captures composite quads on the main thread. Returns false if the
        /// view is unavailable. Call <see cref="EndComposite"/> only after a successful begin.</summary>
        /// <exception cref="InvalidOperationException">Another stacked capture is open
        /// or the renderer is issuing lower floors.</exception>
        public static bool BeginComposite()
        {
            return installed && State.BeginComposite(CaptureOwner.Composite, out _);
        }

        public static void EndComposite()
        {
            if (installed)
            {
                State.EndCapture(CaptureOwner.Composite);
            }
        }

        private static partial class State
        {
            public static ViewFeature view;
            public static readonly List<MeshDrawCommand> compositeCmds = new List<MeshDrawCommand>(32);
            public static bool IssuedComposite { get; private set; }

            public static void ClearIssuedComposite()
            {
                if (owner == CaptureOwner.None && IssuedComposite)
                {
                    compositeCmds.Clear();
                    IssuedComposite = false;
                }
            }
            /// <summary>The map feature's frame of the capture in progress.</summary>
            public static MeshDrawFrame mapFrame;
            // Main-thread handoff to ViewFeature. Waylith owns both payloads until retirement.
            public static Payload prepared;
            /// <summary>Prepared views. A pooled map frame may still have a retired entry.</summary>
            public static readonly ConditionalWeakTable<MeshDrawFrame, ViewPayload> redirect = new ConditionalWeakTable<MeshDrawFrame, ViewPayload>();

            // Per recording thread: the renderer whose pipelines keep alpha as coverage, and the
            // map pass being redirected (for its scene grabs).
            [ThreadStatic] private static int scope;
            [ThreadStatic] private static MeshPipelineCache scopeCache;
            [ThreadStatic] private static ViewPayload current;
            [ThreadStatic] private static FrameContext currentCtx;
            [ThreadStatic] private static MeshBatchRenderer currentMain;
            [ThreadStatic] private static SceneGrabTargets currentGrabs;
            [ThreadStatic] private static bool plainGrab;

            /// <summary>Render thread: whether the map pass's renderer last recorded into the
            /// mod's image. Its draw items keep one pipeline per renderer version, so the
            /// version moves on at each switch.</summary>
            private static bool mainRedirected;

            private static AccessTools.FieldRef<object, SceneColorTargets> passTargets;
            private static AccessTools.FieldRef<object, MeshBatchRenderer> passRenderer;
            private static AccessTools.FieldRef<object, SceneGrabTargets> passGrabs;
            private static readonly AccessTools.FieldRef<MeshBatchRenderer, MeshPipelineCache> pipelinesOf =
                AccessTools.FieldRefAccess<MeshBatchRenderer, MeshPipelineCache>("pipelines");

            public static bool InScope => scope > 0;

            /// <summary>Pipelines <paramref name="r"/> asks for on this thread keep alpha as
            /// coverage until <see cref="ExitScope"/>. Returns the scope it replaces.</summary>
            public static MeshPipelineCache EnterScope(MeshBatchRenderer r)
            {
                MeshPipelineCache prev = scopeCache;
                scopeCache = pipelinesOf(r);
                scope++;
                return prev;
            }

            public static void ExitScope(MeshPipelineCache prev)
            {
                scope--;
                scopeCache = scope > 0 ? prev : null;
            }

            public static bool BeginComposite(CaptureOwner requested, out bool setupFailed)
            {
                setupFailed = false;
                CheckOwner(requested);
                ViewFeature v = view;
                if (v == null || !ABStacked.On || !UnityData.IsInMainThread || !v.CheckStatus())
                    return false;
                if (!v.EnsureImages())
                {
                    setupFailed = v.CheckStatus();
                    if (setupFailed && requested != CaptureOwner.Issue)
                        ABStacked.PublicViewFailed();
                    return false;
                }
                ABStacked.ViewReady();
                compositeCmds.Clear();
                IssuedComposite = requested == CaptureOwner.Issue;
                Capture(compositeCmds, requested);
                return true;
            }

            private static ViewFeature PrepareView(EngineApplication app, FrameRenderer fr, int mapAt)
            {
                int slots = app.RenderContext.FramesInFlight;
                if (slots < 1 || slots > MaxSlots)
                {
                    throw new InvalidOperationException("the renderer has " + slots + " frames in flight; stacked rendering supports 1 to " + MaxSlots);
                }
                MapRenderFeature map = (MapRenderFeature)fr.GetFeatureAt(mapAt);
                Type pass = typeof(MapRenderFeature).GetNestedType("MapMainPass", AnyMember);
                passTargets = AccessTools.FieldRefAccess<object, SceneColorTargets>(AccessTools.Field(pass, "sceneTargets"));
                passRenderer = AccessTools.FieldRefAccess<object, MeshBatchRenderer>(AccessTools.Field(pass, "renderer"));
                passGrabs = AccessTools.FieldRefAccess<object, SceneGrabTargets>(AccessTools.Field(pass, "sceneGrabTargets"));
                SceneColorTargets real = (SceneColorTargets)AccessTools.Field(typeof(MapRenderFeature), "sceneTargets").GetValue(map);
                if (real == null)
                    throw new InvalidOperationException("map feature has no scene targets");
                return new ViewFeature(app.GraphicsDevice, app.RenderContext, real, slots);
            }

            private static void PatchView(Harmony harmony)
            {
                Type pass = typeof(MapRenderFeature).GetNestedType("MapMainPass", AnyMember);
                void Attach(MethodInfo method, HarmonyMethod prefix = null, HarmonyMethod postfix = null, HarmonyMethod finalizer = null)
                {
                    harmony.Patch(method, prefix: prefix, postfix: postfix, finalizer: finalizer);
                    var info = Harmony.GetPatchInfo(method);
                    if (info == null || (prefix != null && !HasHook(info.Prefixes, harmony.Id, prefix.method))
                        || (postfix != null && !HasHook(info.Postfixes, harmony.Id, postfix.method))
                        || (finalizer != null && !HasHook(info.Finalizers, harmony.Id, finalizer.method)))
                        throw new InvalidOperationException("missing stacked hook on " + method.Name);
                }
                Attach(AccessTools.DeclaredMethod(typeof(MapRenderFeature), "CaptureFrame"),
                    postfix: new HarmonyMethod(typeof(State), nameof(CapturePost)));
                Attach(RecordMethod(pass),
                    prefix: new HarmonyMethod(typeof(State), nameof(RecordPre)),
                    finalizer: new HarmonyMethod(typeof(State), nameof(RecordFinal)));
                Attach(GrabMethod(), prefix: new HarmonyMethod(typeof(State), nameof(GrabPre)));
                Attach(PipelineMethod(),
                    prefix: new HarmonyMethod(typeof(State), nameof(PipelinePre)),
                    finalizer: new HarmonyMethod(typeof(State), nameof(PipelineFinal)));
            }

            private static void CapturePost(object __result)
            {
                if (installed) mapFrame = __result as MeshDrawFrame;
            }

            private struct MapState
            {
                public MeshDrawFrame map;
                public SceneColorTargets targets;
                public System.Numerics.Vector4 background;
                public bool preserve;
                public MeshPipelineCache outer;
                public ABGpuTrace.Scope trace;
            }

            /// <summary>Decide before changing the host's targets, clear or scene grabs. The
            /// lower pass has now run on this command buffer, even if capture has moved on.</summary>
            private static void RecordPre(object __instance, ref FrameContext ctx, object featurePayload, out MapState __state)
            {
                __state = default;
                if (!installed) return;
                ViewFeature v = view;
                MeshDrawFrame map = featurePayload as MeshDrawFrame;
                ViewPayload p = null;
                bool marked = v != null && map != null && redirect.TryGetValue(map, out p)
                    && p.frame != null && p.lower.captureNumber == map.FrameNumber;
                if (marked)
                {
                    string failure = v.CheckRedirect(p, map, passTargets(__instance), ctx.SubmissionFrameIndex);
                    if (failure != null)
                    {
                        LastRecordSkip = failure;
                        RecordSkips++;
                        marked = false;
                    }
                }
                MeshBatchRenderer main = passRenderer(__instance);
                if (marked != mainRedirected)
                {
                    // Another version makes the draw items ask for their pipeline again: inside
                    // the scope while redirected, and as the host made it after.
                    main.BumpPipelineVersion();
                    mainRedirected = marked;
                }
                if (!marked)
                {
                    return;
                }
                // The viewed image is drawn over the lower decks. Move the debris to the
                // composite only after committing the redirect, so the native fallback still has it.
                if (p.debrisMeshIds != null)
                {
                    for (int i = map.Draws.Count - 1; i >= 0; i--)
                    {
                        FinalDrawItem draw = map.Draws[i];
                        if (Array.IndexOf(p.debrisMeshIds, draw.Mesh.MeshId) >= 0)
                        {
                            map.Draws.RemoveAt(i);
                            p.frame.Draws.Add(draw);
                        }
                    }
                }
                __state = new MapState
                {
                    map = map,
                    targets = passTargets(__instance),
                    background = map.BackgroundColor,
                    preserve = map.PreserveSceneColor,
                    trace = new ABGpuTrace.Scope(ctx.CommandBuffer, $"capture={map.FrameNumber} redirected main slot={ctx.SubmissionFrameIndex} draws={map.Draws.Count}"),
                    outer = EnterScope(main),
                };
                passTargets(__instance) = v.Targets;
                map.PreserveSceneColor = false;
                map.BackgroundColor = System.Numerics.Vector4.Zero;
                current = p;
                currentCtx = ctx;
                currentMain = main;
                currentGrabs = passGrabs(__instance);
                RedirectedFrames++;
            }

            private static Exception RecordFinal(object __instance, MapState __state, Exception __exception)
            {
                if (__state.map != null)
                {
                    passTargets(__instance) = __state.targets;
                    __state.map.PreserveSceneColor = __state.preserve;
                    __state.map.BackgroundColor = __state.background;
                    current = null;
                    currentMain = null;
                    currentGrabs = null;
                    currentCtx = default;
                    ExitScope(__state.outer);
                    __state.trace.Dispose();
                }
                return __exception;
            }

            /// <summary>A scene grab in the redirected map pass. The host would copy the mod's
            /// image, which holds the viewed floor alone; an effect that reads the grab
            /// (refraction, darkness, another mod's own) would find nothing where a lower
            /// floor shows. The grab gets the layers instead: the lower floors, and the
            /// viewed floor as drawn so far.</summary>
            private static bool GrabPre(SceneGrabTargets __instance, CommandBuffer cmd, SceneGrabPoint point)
            {
                ViewPayload p = current;
                ViewFeature v = view;
                if (p == null || v == null || plainGrab || !ReferenceEquals(__instance, currentGrabs))
                {
                    return true;
                }
                plainGrab = true;
                try
                {
                    bool done = v.RecordGrab(__instance, cmd, point, p, in currentCtx);
                    // The grab recorded draws through another renderer on the same command
                    // buffer: the map pass's renderer must bind everything again.
                    currentMain?.InvalidateCommandBufferBindings();
                    return !done;
                }
                finally
                {
                    plainGrab = false;
                }
            }

            /// <summary>Alpha as coverage for pipelines asked for inside the scope, by the
            /// scope's own renderer.</summary>
            private static void PipelinePre(MeshPipelineCache __instance, MaterialBinding mat, ref PipelineState pipelineState, byte passId, out PipelineState __state)
            {
                __state = pipelineState;
                if (scope == 0 || passId != RenderPassIds.MapMain || !ReferenceEquals(__instance, scopeCache))
                {
                    return;
                }
                if (TryCoverageBlend(mat, pipelineState.Blend, out var coverage))
                {
                    pipelineState = pipelineState with { Blend = coverage };
                    ScopedPipelines++;
                }
            }

            private static Exception PipelineFinal(ref PipelineState pipelineState, PipelineState __state, Exception __exception)
            {
                pipelineState = __state;
                return __exception;
            }
        }

        private sealed class ViewPayload : IDisposable
        {
            public MeshDrawFrame frame;
            public int[] debrisMeshIds;
            // Borrowed until retirement. Only Waylith disposes the lower feature's payload.
            public Payload lower;
            public bool backdrop;
            public UnityEngine.Color clear;
            /// <summary>The exact scene attachment selected when committing the redirect.</summary>
            public PassAttachment destination;
            private int disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) == 0)
                {
                    frame?.Dispose();
                    frame = null;
                    lower = null;
                    destination = null;
                }
            }
        }

        private sealed class ViewPass : IRenderPass
        {
            private readonly ViewFeature owner;

            public ViewPass(ViewFeature owner)
            {
                this.owner = owner;
            }

            public byte PassId => RenderPassIds.MapMain;

            public PassAttachment Attachment => null;

            public bool PreBackbuffer => true;

            public void Record(in FrameContext ctx, object featurePayload)
            {
                if (featurePayload is ViewPayload p)
                {
                    owner.RecordLayers(in ctx, p);
                }
            }

            public void OnRenderTargetRebuilt(IRenderTarget target)
            {
            }

            public void Dispose()
            {
            }
        }

        /// <summary>Owns the viewed floor's images and draws the layers onto the scene image
        /// and into scene grabs. Its renderer, images and grab passes are made on the first
        /// frame that shows a lower floor. A resize replaces the image slots.</summary>
        private sealed class ViewFeature : IRenderFeature
        {
            private readonly GraphicsDevice gd;
            private readonly IRenderContext rc;
            private readonly SceneColorTargets real;
            private SceneColorTargets mine;
            private readonly AccessTools.FieldRef<SceneColorTargets, Waylith.Rendering.RenderTexture[]> slotsOf =
                AccessTools.FieldRefAccess<SceneColorTargets, Waylith.Rendering.RenderTexture[]>("targets");
            private volatile string stopped;
            private volatile bool stopPending;
            private string extentFailure;
            public int SlotCount => slots;
            private readonly IRenderPass[] passes;
            private readonly int slots;
            /// <summary>One texture per frame slot, each the global its view material reads.</summary>
            private readonly Waylith.Rendering.Texture2D[] textures;
            private readonly object sizeLock = new object();
            private static readonly MethodInfo grabTarget = AccessTools.DeclaredMethod(typeof(SceneGrabTargets), "GetOrCreateTarget", new[] { typeof(SceneGrabPoint) });
            private static readonly MethodInfo grabAttach = AccessTools.DeclaredMethod(typeof(SceneGrabTargets), "AttachToPoint", new[] { typeof(SceneGrabPoint), typeof(Waylith.Rendering.RenderTexture) });
            private readonly object[] grabArgs = new object[1];
            private readonly object[] attachArgs = new object[2];

            // Made on first use. The compositor draws the composite frame into the scene image
            // and into every grab of a frame: one renderer, one frame, several passes.
            private MeshBatchRenderer compositor;
            private VkRenderPass grabClearPass, grabLoadPass;
            private VkRenderPass compositorPass;
            private int width, height;
            private volatile bool imagesReady;
            private bool active, shutDown, settingUpImages;

            public ViewFeature(GraphicsDevice gd, IRenderContext rc, SceneColorTargets real, int slots)
            {
                this.gd = gd;
                this.rc = rc;
                this.real = real;
                this.slots = slots;
                textures = new Waylith.Rendering.Texture2D[slots];
                for (int i = 0; i < slots; i++)
                {
                    var texture = Waylith.Rendering.Texture2D.CreateUnbacked(1, 1);
                    texture.Name = "ABStackedViewed" + i;
                    texture.filterMode = Waylith.Rendering.FilterMode.Point;
                    texture.wrapMode = Waylith.Rendering.TextureWrapMode.Clamp;
                    textures[i] = texture;
                }
                passes = new IRenderPass[] { new ViewPass(this) };
            }

            public SceneColorTargets Targets => mine;

            public bool IsActive => active;

            public IReadOnlyList<IRenderPass> Passes => passes;

            // Main thread only. Rebuild callbacks leave value-only diagnostics.
            public bool CheckStatus()
            {
                // Slow setup can call third-party hooks through allocation, cleanup and diagnostics.
                if (settingUpImages) return false;
                string reason = stopped;
                if (reason != null && !stopPending) Stop("Viewed targets unavailable", stopped);
                return reason == null && !shutDown;
            }

            public bool EnsureImages()
            {
                if (settingUpImages || shutDown || stopped != null) return false;
                if (imagesReady) return true;
                settingUpImages = true;
                try { return SetUpImages(); }
                finally { settingUpImages = false; }
            }

            private bool SetUpImages()
            {
                try
                {
                    bool drain;
                    lock (sizeLock)
                    {
                        if (extentFailure != null)
                        {
                            LastError = extentFailure;
                            extentFailure = null;
                            return false;
                        }
                        drain = mine != null && slotsOf(mine).Length != 0;
                    }

                    // Never wait for render-thread catch-up while holding the callback lock.
                    var app = EngineApplication.Instance;
                    if (!ReferenceEquals(app.RenderContext, rc) || rc.FramesInFlight != slots)
                        throw new InvalidOperationException("render context or slot count changed");
                    if (drain) app.WaitForRenderThreadIdle();
                    lock (sizeLock)
                    {
                        if (shutDown || stopped != null) return false;
                        VkExtent2D e;
                        try
                        {
                            e = rc.GetExtent();
                            if (e.Width <= 0 || e.Height <= 0)
                                throw new InvalidOperationException("invalid viewed extent");
                        }
                        catch (Exception ex)
                        {
                            LastError = ABGuard.ExceptionText(ex);
                            return false;
                        }
                        if (drain)
                        {
                            if (e.Width == width && e.Height == height)
                                return imagesReady = true;
                            Exception release = null;
                            Cleanup(ref release, () => gd.WaitIdleAndRun(() => DiscardImages(ref release)));
                            if (release != null)
                            {
                                if (LatchStop(release)) DescribeStop(release);
                                return false;
                            }
                        }
                        mine ??= new SceneColorTargets(gd, rc.ColorFormat, rc.DepthFormat, "ABStackedViewed");
                        bool provisioned = false;
                        try
                        {
                            mine.EnsureSized(slots, e.Width, e.Height);
                            provisioned = true;
                            BindImages(e.Width, e.Height);
                            for (int i = 0; i < MaxSlots; i++)
                            {
                                int id = ShaderPropertyId.GetOrCreate(ViewTextureName(i));
                                var texture = textures[i < slots ? i : 0];
                                GlobalShaderState.SetTexture(id, texture);
                                if (!GlobalShaderState.TryGetTexture(id, out var bound) || !ReferenceEquals(bound, texture))
                                    throw new InvalidOperationException("missing viewed texture binding " + i);
                            }
                            return imagesReady = true;
                        }
                        catch (Exception ex)
                        {
                            // The engine can allocate native storage before publishing its wrapper.
                            bool firstStop = !provisioned && LatchStop(ex);
                            Exception release = null;
                            Cleanup(ref release, () => DiscardImages(ref release));
                            if (provisioned && release != null) firstStop = LatchStop(ex);
                            if (firstStop) DescribeStop(ex, release);
                            else if (stopped == null) LastError = ABGuard.ExceptionText(ex);
                            return false;
                        }
                    }
                }
                catch (Exception ex)
                {
                    // No safe retry after an idle, ownership or constructor failure.
                    if (LatchStop(ex)) DescribeStop(ex);
                    return false;
                }
            }

            private bool LatchStop(Exception cause)
            {
                lock (sizeLock)
                {
                    if (stopped != null) return false;
                    stopPending = true;
                    stopped = cause.GetType().FullName ?? "Viewed target failure";
                    imagesReady = false;
                    return true;
                }
            }

            private void DescribeStop(Exception cause, Exception cleanup = null)
            {
                try
                {
                    string reason = ABGuard.ExceptionText(cause);
                    if (cleanup != null) reason += ". Cleanup failed: " + ABGuard.ExceptionText(cleanup);
                    stopped = reason;
                }
                finally { stopPending = false; }
            }

            // rev893 can publish a sparse array and can throw inside Resize before
            // forgetting destroyed framebuffers. Never resize a populated group.
            private void DiscardImages(ref Exception error)
            {
                imagesReady = false;
                foreach (var texture in textures) texture.GpuResource = null;
                if (mine == null) return;
                ref var owned = ref slotsOf(mine);
                var detached = owned;
                ABGpuTrace.Event($"discard viewed slots={detached.Length} {width}x{height}");
                owned = Array.Empty<Waylith.Rendering.RenderTexture>();
                foreach (var target in detached)
                    if (target != null) Cleanup(ref error, target.Dispose);
            }

            private void BindImages(int w, int h)
            {
                var depth = mine.Attachment?.DepthViews;
                if (slotsOf(mine).Length != slots || depth?.Length != slots
                    || !ReferenceEquals(depth, mine.LoadAttachment?.DepthViews)
                    || !ReferenceEquals(depth, mine.BackdropAttachment?.DepthViews))
                    throw new InvalidOperationException("incomplete viewed attachments");
                width = w;
                height = h;
                for (int i = 0; i < slots; i++)
                {
                    var target = mine.Current(i);
                    if (target == null || target.Width != w || target.Height != h
                        || !Usable(mine.Attachment, i) || !Usable(mine.LoadAttachment, i)
                        || !Usable(mine.BackdropAttachment, i) || target.ColorView.IsNull()
                        || depth[i].IsNull())
                        throw new InvalidOperationException("incomplete viewed target slot " + i);
                }
                // The shader binds every slot before some have had their first map pass.
                gd.ExecuteOneShot(cmd =>
                {
                    using var setup = new ABGpuTrace.Scope(cmd, $"viewed layout transition slots={slots} {w}x{h}");
                    Span<VkImageMemoryBarrier> barriers = stackalloc VkImageMemoryBarrier[slots];
                    for (int i = 0; i < slots; i++)
                    {
                        barriers[i] = new VkImageMemoryBarrier
                        {
                            OldLayout = VkImageLayout.Undefined,
                            NewLayout = VkImageLayout.ShaderReadOnlyOptimal,
                            SrcQueueFamilyIndex = -1,
                            DstQueueFamilyIndex = -1,
                            DstAccessMask = VkAccessFlags.ShaderReadBit,
                            Image = mine.Current(i).Color.Image,
                            SubresourceRange = new VkImageSubresourceRange
                            {
                                AspectMask = VkImageAspectFlags.ColorBit,
                                LevelCount = 1,
                                LayerCount = 1,
                            },
                        };
                    }
                    cmd.PipelineBarrier(VkPipelineStageFlags.TopOfPipeBit, VkPipelineStageFlags.FragmentShaderBit,
                        VkDependencyFlags.None, default, default, barriers);
                });
                for (int i = 0; i < slots; i++)
                {
                    Waylith.Rendering.RenderTexture t = mine.Current(i);
                    textures[i].width = t.Width;
                    textures[i].height = t.Height;
                    ABGpuTrace.Event($"bind viewed slot={i} image={t.Color.Image.VkHandle:x} view={t.ColorView.VkHandle:x} {w}x{h} shader-read");
                    textures[i].GpuResource = t.Color;
                    t.Color.CurrentLayout = VkImageLayout.ShaderReadOnlyOptimal;
                }
            }

            public void OnRenderTargetRebuilt(IRenderTarget renderTarget)
            {
                if (!installed) return;
                lock (sizeLock)
                {
                    if (shutDown || stopped != null) return;
                    try
                    {
                        if (!ReferenceEquals(renderTarget, rc) || rc.FramesInFlight != slots)
                            throw new InvalidOperationException("unexpected viewed render context");
                        if (imagesReady)
                        {
                            try
                            {
                                VkExtent2D e = rc.GetExtent();
                                if (e.Width != width || e.Height != height) imagesReady = false;
                            }
                            catch (Exception ex)
                            {
                                imagesReady = false;
                                extentFailure = ABGuard.ExceptionText(ex);
                            }
                        }
                        Volatile.Read(ref compositor)?.OnRenderContextRebuilt(rc);
                    }
                    catch (Exception ex)
                    {
                        if (LatchStop(ex)) DescribeStop(ex);
                    }
                }
            }

            public void Shutdown()
            {
                lock (sizeLock)
                {
                    if (shutDown) return;
                    shutDown = true;
                    imagesReady = false;
                }
                Exception error = null;
                gd.WaitIdleAndRun(() =>
                {
                    if (compositor != null) Cleanup(ref error, compositor.Dispose);
                    compositor = null;
                    if (!grabClearPass.IsNull())
                        Cleanup(ref error, () => gd.Device.DestroyRenderPass(grabClearPass, gd.Device.VkAllocator));
                    if (!grabLoadPass.IsNull())
                        Cleanup(ref error, () => gd.Device.DestroyRenderPass(grabLoadPass, gd.Device.VkAllocator));
                    DiscardImages(ref error);
                    if (mine != null) Cleanup(ref error, mine.Dispose);
                });
                if (error != null) ReportError("Viewed shutdown failed. " + ABGuard.ExceptionText(error));
                if (stopped != null && !failed) ReportError("Viewed targets stopped. " + stopped);
            }

            /// <summary>Main thread: the compositor and the grabs' render passes, once.</summary>
            private void EnsureCompositor()
            {
                if (compositor != null)
                {
                    return;
                }
                VkRenderPass clear = default;
                VkRenderPass load = default;
                MeshBatchRenderer renderer;
                try
                {
                    clear = Waylith.Rendering.PostFx.PostFxPassHelpers.CreateColorRenderPass(gd.Device, rc.ColorFormat, VkFormat.Undefined, VkAttachmentLoadOp.Clear);
                    load = Waylith.Rendering.PostFx.PostFxPassHelpers.CreateColorRenderPass(gd.Device, rc.ColorFormat, VkFormat.Undefined, VkAttachmentLoadOp.Load);
                    renderer = new MeshBatchRenderer(gd, rc, false);
                }
                catch (Exception cause)
                {
                    bool firstStop = LatchStop(cause);
                    Exception cleanup = null;
                    if (!load.IsNull())
                        Cleanup(ref cleanup, () => gd.Device.DestroyRenderPass(load, gd.Device.VkAllocator));
                    if (!clear.IsNull())
                        Cleanup(ref cleanup, () => gd.Device.DestroyRenderPass(clear, gd.Device.VkAllocator));
                    if (firstStop) DescribeStop(cause, cleanup);
                    throw;
                }
                grabClearPass = clear;
                grabLoadPass = load;
                Volatile.Write(ref compositor, renderer);
                CompositorsMade++;
            }

            private static object SkipView(string reason)
            {
                LastViewSkip = reason;
                ViewSkips++;
                return null;
            }

            private static int[] OrbitalDebrisMeshIds()
            {
                var debris = ABOrbitalDebrisBands.VisibleLayer(Find.CurrentMap);
                if (debris == null)
                {
                    return null;
                }
                var ids = new List<int>(debris.subMeshes.Count);
                foreach (var subMesh in debris.subMeshes)
                {
                    if (subMesh.finalized && !subMesh.disabled && subMesh.mesh.EngineMesh is { } mesh)
                    {
                        ids.Add(mesh.Id);
                    }
                }
                return ids.ToArray();
            }

            public object CaptureFrame(in FrameTiming timing)
            {
                if (!installed) return null;
                active = false;
                MeshDrawFrame map = State.mapFrame;
                State.mapFrame = null;
                Payload lower = State.prepared;
                State.prepared = null;
                MeshDrawFrame pending = null;
                List<MeshDrawCommand> cmds = State.compositeCmds;
                try
                {
                    if (ABGpuTrace.NoRedirect || !ABStacked.On || State.owner != CaptureOwner.None || !State.IssuedComposite || cmds.Count == 0)
                    {
                        return null;
                    }
                    if (shutDown || !imagesReady)
                    {
                        return SkipView("view targets");
                    }
                    if (map == null || map.FrameNumber != timing.FrameNumber || ABStacked.CompositeFrame != UnityEngine.Time.frameCount)
                    {
                        return SkipView("map capture");
                    }
                    if (lower == null || lower.captureNumber != timing.FrameNumber)
                    {
                        return SkipView("lower capture");
                    }
                    // One quad per request (including clipped-out regions) and one per slot.
                    if (cmds.Count != lower.floors.Count + slots)
                    {
                        return SkipView("layer count");
                    }
                    MeshDrawSubmissionSnapshot snap = MeshDrawSubmission.CaptureFlushedSnapshot(gd);
                    DrawItemFactory maker = MeshDrawSubmission.DrawItemMaker;
                    if (maker == null)
                    {
                        return SkipView("view draw factory");
                    }
                    EnsureCompositor();
                    string keywords = UnityEngine.Shader.GlobalKeywordKey;
                    pending = MeshDrawFrame.Rent(map.FrameNumber, map.View, MeshDrawFrame.RentList(), MeshDrawFrame.RentList(), map.SunDirection);
                    for (int i = 0; i < cmds.Count; i++)
                    {
                        MeshDrawCommand c = cmds[i];
                        FinalDrawItem item = maker.TryMake(in c, snap.PropertyArena, keywords, i, null, (ushort)i);
                        if (item == null)
                        {
                            // A layer short would show a wrong picture: leave the frame alone.
                            return SkipView("layer draw item");
                        }
                        pending.Draws.Add(item);
                    }
                    var p = new ViewPayload
                    {
                        frame = pending,
                        debrisMeshIds = OrbitalDebrisMeshIds(),
                        lower = lower,
                        clear = ABStacked.CompositeBackground,
                    };
                    State.redirect.AddOrUpdate(map, p);
                    pending = null;
                    active = true;
                    ABStacked.NoteCaptureSuccess(view: true);
                    return p;
                }
                catch (Exception e)
                {
                    active = false;
                    ABStacked.NoteCaptureException(e, view: true);
                    return SkipView("view build exception");
                }
                finally
                {
                    pending?.Dispose();
                    State.ClearIssuedComposite();
                }
            }

            /// <summary>The pre-backbuffer passes run in order on one render thread. Commit
            /// only when both the redirected pass and the final composite can be recorded.</summary>
            public string CheckRedirect(ViewPayload p, MeshDrawFrame map, SceneColorTargets targets, int slot)
            {
                if (p.lower.recorded != p.lower.required)
                {
                    return "incomplete lower passes";
                }
                if (!imagesReady || compositor == null || !ReferenceEquals(targets, real))
                {
                    return "compositor or targets";
                }
                if ((uint)slot >= (uint)slots)
                {
                    return "submission slot";
                }
                bool backdrop = map.PreserveSceneColor;
                PassAttachment scene = backdrop ? real.BackdropAttachment : real.Attachment;
                if (!Usable(scene, slot) || !Usable(mine.Attachment, slot)
                    || (map.SceneGrabs?.Count > 0 && !Usable(mine.LoadAttachment, slot)))
                {
                    return "scene attachment";
                }
                p.backdrop = backdrop;
                p.destination = scene;
                return null;
            }

            private bool Usable(PassAttachment attachment, int slot)
            {
                return attachment != null && attachment.Extent.Width == width && attachment.Extent.Height == height
                    && slot < attachment.Framebuffers.Length && !attachment.Framebuffers[slot].IsNull()
                    && !attachment.RenderPass.IsNull();
            }

            /// <summary>Render thread: the composite frame's layers through the compositor
            /// into the pass already begun: the lower floors, then this frame slot's viewed
            /// image.</summary>
            private void DrawLayers(in FrameContext fc, MeshDrawFrame frame, int slot)
            {
                MeshBatchRenderer r = compositor;
                if (!fc.RenderPass.Equals(compositorPass))
                {
                    // The items keep one pipeline per renderer version, made for one pass.
                    r.BumpPipelineVersion();
                    compositorPass = fc.RenderPass;
                }
                // Another renderer may have drawn on this command buffer since the last use.
                r.InvalidateCommandBufferBindings();
                r.RecordPass(in fc, frame, RenderPassIds.MapMain, null, null, int.MinValue, ViewQueue, -1, mergeBySortKey: true);
                r.RecordPass(in fc, frame, RenderPassIds.MapMain, null, null, ViewQueue + slot, ViewQueue + slot + 1, -1, mergeBySortKey: true);
            }

            /// <summary>Render thread, between two parts of the redirected map pass: the
            /// layers into a grab's image. Over the planet picture, copied as the host copies
            /// a scene, when the frame has one. False leaves the grab to the host.</summary>
            public unsafe bool RecordGrab(SceneGrabTargets targets, CommandBuffer cmd, SceneGrabPoint point, ViewPayload p, in FrameContext ctx)
            {
                MeshDrawFrame frame = p.frame;
                int slot = ctx.SubmissionFrameIndex;
                if (frame == null || shutDown || compositor == null || (uint)slot >= (uint)slots)
                {
                    return false;
                }
                grabArgs[0] = point;
                var target = (Waylith.Rendering.RenderTexture)grabTarget.Invoke(targets, grabArgs);
                if (target == null)
                {
                    return false;
                }
                using var grab = new ABGpuTrace.Scope(cmd, $"capture={frame.FrameNumber} viewed grab slot={slot} queue={point.Queue}");
                bool backdrop = p.backdrop;
                if (backdrop)
                {
                    // Also leaves the grab's image attached to its texture and ready to load.
                    targets.RecordGrab(cmd, point, real.Current(slot).Color.Image);
                }
                else if (point.Texture.GpuResource != target.Color)
                {
                    attachArgs[0] = point;
                    attachArgs[1] = target;
                    grabAttach.Invoke(null, attachArgs);
                }
                VkRenderPass pass = backdrop ? grabLoadPass : grabClearPass;
                VkExtent2D extent = target.Extent;
                FrameContext fc = new FrameContext(ctx.RenderContext, ctx.Resources, cmd, pass, target.GetFramebuffer(pass), extent,
                    VkSampleCountFlags._1Bit, target.ColorFormat, VkFormat.Undefined);
                VkClearValue* clear = stackalloc VkClearValue[1];
                clear[0] = new VkClearColorValue { Float32 = new float4(p.clear.r, p.clear.g, p.clear.b, 1f) };
                cmd.BeginRenderPass(new VkRenderPassBeginInfo
                {
                    RenderPass = pass,
                    Framebuffer = fc.Framebuffer,
                    RenderArea = new VkRect2D(extent),
                    ClearValueCount = 1,
                    ClearValues = clear,
                }, VkSubpassContents.Inline);
                var viewport = new VkViewport { X = 0f, Y = 0f, Width = extent.Width, Height = extent.Height, MinDepth = 0f, MaxDepth = 1f };
                VkRect2D scissor = new VkRect2D(extent);
                cmd.SetViewport(0, new ReadOnlySpan<VkViewport>(in viewport));
                cmd.SetScissor(0, new ReadOnlySpan<VkRect2D>(in scissor));
                DrawLayers(in fc, frame, slot);
                cmd.EndRenderPass();
                target.Color.CurrentLayout = VkImageLayout.ShaderReadOnlyOptimal;
                LayeredGrabCount++;
                return true;
            }

            /// <summary>Render thread: the layers onto the scene image. Over the planet
            /// picture when the frame had one, else over the background colour.</summary>
            public unsafe void RecordLayers(in FrameContext ctx, ViewPayload p)
            {
                MeshDrawFrame frame = p.frame;
                int slot = ctx.SubmissionFrameIndex;
                PassAttachment att = p.destination;
                if (att == null)
                {
                    // The map pass drew into the scene image itself: nothing to layer.
                    return;
                }
                if (p.backdrop)
                {
                    BackdropFrames++;
                }
                using var composite = new ABGpuTrace.Scope(ctx.CommandBuffer, $"capture={frame.FrameNumber} composite slot={slot}");
                SlotComposites[slot]++;
                FrameContext fc = att.MakeFrameContext(in ctx);
                CommandBuffer cb = fc.CommandBuffer;
                VkClearValue* clear = stackalloc VkClearValue[2];
                clear[0] = new VkClearColorValue { Float32 = new float4(p.clear.r, p.clear.g, p.clear.b, 1f) };
                clear[1] = new VkClearDepthStencilValue { Depth = 0f, Stencil = 0 };
                cb.BeginRenderPass(new VkRenderPassBeginInfo
                {
                    RenderPass = fc.RenderPass,
                    Framebuffer = fc.Framebuffer,
                    RenderArea = new VkRect2D(fc.Extent),
                    ClearValueCount = 2,
                    ClearValues = clear,
                }, VkSubpassContents.Inline);
                var viewport = new VkViewport { X = 0f, Y = 0f, Width = fc.Extent.Width, Height = fc.Extent.Height, MinDepth = 0f, MaxDepth = 1f };
                VkRect2D scissor = new VkRect2D(fc.Extent);
                cb.SetViewport(0, new ReadOnlySpan<VkViewport>(in viewport));
                cb.SetScissor(0, new ReadOnlySpan<VkRect2D>(in scissor));
                DrawLayers(in fc, frame, slot);
                cb.EndRenderPass();
                real.RecordSampleBarrier(ctx.CommandBuffer, slot);
            }
        }
    }
}

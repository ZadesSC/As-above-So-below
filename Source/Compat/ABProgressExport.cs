using System.Collections;
using System.Linq;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Waylith.Graphics;
using Waylith.Rendering.PostFx;
using Sun = System.Numerics.Vector3;
using CoreImage = Waylith.Rendering.Texture2D;
using System.Threading.Tasks;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;
using UnityStubs.Rendering;
using RimWorldWaylith.Rendering;
using Verse;
using Waylith;
using Waylith.Rendering;
using RenderTexture = UnityEngine.RenderTexture;

namespace AsAboveSoBelow;

public static partial class ABStackedWaylith
{
    private static partial class State
    {
        internal static bool HasArena => captureArena() != null;
    }

    internal static void BindExportGrab(FinalDrawItem draw, CoreImage image)
    {
        var point = draw.Binding.Shader.SceneGrab;
        var values = draw.Resources;
        bool bound = false;
        foreach (var field in draw.Binding.MaterialLayout.TextureSlots)
            if (field.PropertyId == point.TexturePropertyId)
            {
                values.Set(field.ResourceSlot,image);
                bound = true;
            }
        if (!bound) throw new NotSupportedException("Unrecognized scene reader");
        Uniforms(draw) = draw.Uniforms;
        Overrides(draw) = values;
        HasOverride(draw) = true;
    }

    internal static void ApplyExportCoverage(List<FinalDrawItem> draws, float shade)
    {
        // CollectTile already cloned these bindings for the export. Split the MapMain
        // variants in case a conversion also uses the same binding in another pass.
        Dictionary<MaterialBinding, MaterialBinding> covered = null;
        foreach (var draw in draws)
        {
            var source = draw.Binding;
            if (draw.PassId != RenderPassIds.MapMain ||
                !TryCoverageBlend(source, source.PipelineState.Blend, out var blend)) continue;
            covered ??= new();
            if (!covered.TryGetValue(source, out var binding))
            {
                binding = ABProgressExport.CoveredBinding(source, blend);
                covered.Add(source, binding);
            }
            ExportBinding(draw) = binding;
            if (binding.DebugName == ClearCornerMaterialName)
            {
                var color = binding.MaterialLayout.UniformSlots.Single(s => s.PropertyName == "_Color");
                var uniforms = draw.Uniforms;
                uniforms.Write(color.Offset, MaterialUniformValue.FromVector(MaterialUniformType.Vector4,
                    new System.Numerics.Vector4(0, 0, 0, shade)));
                Uniforms(draw) = uniforms;
                Overrides(draw) = draw.Resources;
                HasOverride(draw) = true;
            }
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "binding")]
    private static extern ref MaterialBinding ExportBinding(FinalDrawItem draw);

    internal static bool ExportBusy => State.OuterOpen() || State.HasArena;
}

public static partial class ABStacked
{
    internal static void ExportQuad(int index, Camera cam, RenderTexture image, float dim, int levels = 0)
    {
        Vector3 pos = cam.transform.position;
        float height = cam.orthographicSize * 2;
        var matrix = Matrix4x4.TRS(new Vector3(pos.x, -.05f, pos.z), Quaternion.identity, new Vector3(height * cam.aspect, 1, height));
        DrawLayer(index, matrix, image, new Vector4(0, 0, 1, 1), dim, levels);
    }

    internal static void ExportFloors(Map map, ABBandMap bands, int band, CellRect view, ABProgressExport job)
    {
        int lowest = ABStackedReach.Compute(map, bands, band, view);
        if (lowest >= band) return;
        DrawingLower = true;
        CellRect old = PassRect;
        try
        {
            ABStackedCull.BeginFrame(map, bands, lowest, band, view);
            for (int b = lowest; b < band; ++b)
            {
                var area = ABStackedReach.Rect[b].ExpandedBy(5).ClipInsideRect(ABStackedCull.CameraRect(b));
                var drawn = PlanSections(map, bands, b, area);
                try
                {
                    PassRect = area;
                    InBandPass = true;
                    ABStackedUiLayers.Hide();
                    job.Floors.Add(ABProgressExport.Capture(() =>
                    {
                        foreach (var p in plan) ABStackedWaylith.DrawLive(p.section, b, p.whole, drawn);
                        PassRect = ABStackedCull.CameraRect(b);
                        ABStackedCull.DrawThings(map, b);
                    }));
                }
                finally
                {
                    InBandPass = false;
                    PassRect = old;
                    ABStackedUiLayers.Restore();
                }
            }
        }
        finally
        {
            DrawingLower = false;
            plan.Clear();
            ABStackedCull.EndFrame();
        }
    }
}

internal sealed class ABProgressExport
{
    internal static MaterialBinding CoveredBinding(MaterialBinding source, BlendState blend)
    {
        var binding = new MaterialBinding(source.Id, source.MaterialId, source.MaterialVersion, source.DebugName,
            source.Shader, source.MaterialLayout, source.Uniforms, source.Resources, source.RenderQueue,
            source.ShaderVariant, source.PipelineState with { Blend = blend }, source.WrapModeOverride, source.UsesGlobals);
        binding.UpdateStorageArrays(source.StorageArrays);
        return binding;
    }

    internal readonly List<MeshDrawSubmissionSnapshot> Floors = new();
    private readonly List<TilePlan> plans = new();
    private readonly List<List<FinalDrawItem>> owned = new();
    private HashSet<List<FinalDrawItem>> originalLists;
    private List<FinalDrawItem> originalItems;
    private string workerRefusal;
    private static readonly ConditionalWeakTable<object, TilePlan> tiles = new();
    private CoreImage scratch;
    private Task pending;
    private static VkRenderPass load;
    private static bool subscribed;
    private static ABProgressExport active;
    private static FieldInfo Depth, iteratorLocals, iteratorMapDraw, iteratorManager, iteratorStreaming;
    private static FieldInfo[] targetEdges;
    private static FieldInfo oldStartZ, oldEndZ, smoothingProgress;
    private static FieldInfo frameHomeArea;
    private static FieldInfo encoder, transientSets, uniformCapacity, instanceCapacity, storageCapacity,
        uniformAlignment, storageAlignment;
    [ThreadStatic] private static ExportStep step;

    // One synchronous MoveNext owns collection, all tile conversions and Submit.
    private struct ExportStep
    {
        internal object Iterator;
        internal bool Manual, FullMap;
        internal ABProgressExport Job;
    }
    private static PropertyInfo Target, Background, TileDraws, DrawItems, DrawMap, Bounds;
    private static MethodInfo CollectTile;
    private static Func<IRenderContext, int> UniformAlignment, StorageAlignment;
    private Map map, playerMap;
    private ABBandMap bands;
    private int slot, band;
    private object mapDraw;
    private CellRect bounds;
    private float clearShade;
    private readonly List<(object Tile, Vector3 Position, float Height)> queued = new();
    private Camera camera;
    private MeshDrawSubmissionSnapshot selected;
    private bool exclude;

    private static bool enabled, stackingDisabled;
    private sealed record CaptureBand(int Band);
    private static readonly ConditionalWeakTable<object, CaptureBand> markerBands = new();
    private static FieldInfo persistentLists, arenaSlot;
    private const string Owner = "astryl.asabovesobelow.export.rev893";
    internal static void Install()
    {
        if (enabled) return;
        Harmony harmony = null;
        try
        {
            Type manager = ProgressRendererCompat.ManualRenderTarget?.DeclaringType ??
                throw new MissingMethodException("Progress Renderer manual export");
            Type Progress(string name) => manager.Assembly.GetType("ProgressRenderer." + name, true);
            Type pass = Progress("CaptureRenderPass"), offscreen = Progress("OffscreenMapDraw"), capture = Progress("MapCapture");
            Type tile = AccessTools.Inner(pass, "Tile"), draws = AccessTools.Inner(capture, "TileDraws");
            Type list = typeof(List<>).MakeGenericType(tile);
            Depth = AccessTools.Field(tile, "depthView");
            Target = tile.GetProperty("Texture");
            Background = tile.GetProperty("Background");
            TileDraws = tile.GetProperty("Draws");
            DrawItems = draws.GetProperty("Items");
            DrawMap = AccessTools.Property(offscreen, "Map");
            Bounds = AccessTools.Property(offscreen, "Bounds");
            if (Depth?.FieldType != typeof(VkImageView) || Target?.PropertyType != typeof(RenderTexture) ||
                Background?.PropertyType != typeof(Brutal.Numerics.float4) || TileDraws?.PropertyType != draws || DrawItems?.PropertyType != typeof(List<FinalDrawItem>) ||
                DrawMap?.PropertyType != typeof(Map) || Bounds?.PropertyType != typeof(CellRect) ||
                AccessTools.Field(pass,"renderPass")?.FieldType != typeof(VkRenderPass) ||
                AccessTools.Field(pass,"pending")?.FieldType != typeof(Task))
                throw new MissingMemberException("Unexpected exporter members");
            MethodInfo Check(Type owner, string name, Type result, params Type[] args)
            {
                var m = AccessTools.DeclaredMethod(owner, name, args);
                if (m == null || m.ReturnType != result) throw new MissingMethodException(owner.FullName,name);
                return m;
            }
            FieldInfo RequireField(Type type, string name, Type fieldType = null)
            {
                var field = AccessTools.DeclaredField(type, name);
                if (field == null || fieldType != null && field.FieldType != fieldType)
                    throw new MissingFieldException(type.FullName, name);
                return field;
            }

            var updateArrays = typeof(MaterialBinding).GetMethod("UpdateStorageArrays",
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly | BindingFlags.ExactBinding,
                null, new[] { typeof(MaterialStorageArray[]) }, null);
            if (updateArrays == null || updateArrays.ReturnType != typeof(void) || updateArrays.ContainsGenericParameters)
                throw new MissingMethodException(typeof(MaterialBinding).FullName, "UpdateStorageArrays(MaterialStorageArray[])");
            var moveNext = AccessTools.EnumeratorMoveNext(Check(manager, "DoRendering", typeof(IEnumerator), typeof(bool), typeof(bool)));
            Type iterator = moveNext.DeclaringType;
            RequireField(iterator, "manual", typeof(bool));
            RequireField(iterator, "forceRenderFullMap", typeof(bool));
            iteratorManager = RequireField(iterator, "<>4__this", manager);
            iteratorStreaming = RequireField(iterator, "<streamJpegXl>5__10", typeof(bool));
            iteratorLocals = RequireField(iterator, "<>8__1");
            iteratorMapDraw = RequireField(iteratorLocals.FieldType, "mapDraw", offscreen);
            targetEdges = new[] { "rsTargetStartX", "rsTargetStartZ", "rsTargetEndX", "rsTargetEndZ" }
                .Select(name => RequireField(manager, name, typeof(float))).ToArray();
            oldStartZ = RequireField(manager, "rsOldStartZ", typeof(float));
            oldEndZ = RequireField(manager, "rsOldEndZ", typeof(float));
            smoothingProgress = RequireField(manager, "rsCurrentPosition", typeof(float));
            frameHomeArea = RequireField(Progress("PrModSettings"), "FrameHomeArea", typeof(bool));

            Type renderer = typeof(MeshBatchRenderer);
            encoder = RequireField(renderer, "vkDrawEncoder");
            transientSets = RequireField(renderer, "transientMaterialSets", typeof(bool));
            var encoderType = encoder.FieldType;
            uniformCapacity = RequireField(encoderType, "uniformBufferCapacity", typeof(int));
            instanceCapacity = RequireField(encoderType, "instanceBufferCapacity", typeof(int));
            storageCapacity = RequireField(encoderType, "storageBufferCapacity", typeof(int));
            uniformAlignment = RequireField(encoderType, "topologyUniformAlignment", typeof(int));
            storageAlignment = RequireField(encoderType, "storageBufferAlignment", typeof(int));
            RequireField(typeof(FinalDrawItem), "<Instancing>k__BackingField", typeof(InstancedDrawInfo));
            RequireField(typeof(FinalDrawItem), "<Storage>k__BackingField", typeof(InstanceStorageBinding[]));
            RequireField(typeof(FinalDrawItem), "binding", typeof(MaterialBinding));

            var meshRetirementPatch = AccessTools.Inner(pass, "RetainMeshBuffers");
            var viewRectPatch = AccessTools.Inner(offscreen, "ViewRect");
            var flush = (MethodBase)AccessTools.DeclaredMethod(meshRetirementPatch, "TargetMethod", Type.EmptyTypes).Invoke(null, null);
            var view = AccessTools.PropertyGetter(typeof(CameraDriver), nameof(CameraDriver.CurrentViewRect));
            RequirePatch(flush, meshRetirementPatch, "Prefix", HarmonyPatchType.Prefix);
            RequirePatch(view, viewRectPatch, "Prefix", HarmonyPatchType.Prefix);
            RequirePatch(view, typeof(Patch_CameraDriver_ABClipViewToBand), "Postfix", HarmonyPatchType.Postfix);
            RequirePatch(ProgressRendererCompat.RenderingSetterTarget, typeof(Patch_ProgressRenderer_ABPinCaptureBand), "Postfix", HarmonyPatchType.Postfix);
            RequirePatch(AccessTools.PropertyGetter(typeof(DesignationManager), nameof(DesignationManager.AllDesignations)),
                typeof(Patch_DesignationManager_ABCaptureArea), "Postfix", HarmonyPatchType.Postfix);

            persistentLists = AccessTools.Field(typeof(MeshDrawSubmission),"submittedPersistentSources");
            arenaSlot = AccessTools.Field(typeof(MeshDrawSubmission),"currentArenaIndex");
            if (persistentLists?.FieldType!=typeof(List<PersistentDrawCallSource>[]) || arenaSlot?.FieldType!=typeof(int))
                throw new MissingMemberException("Persistent draw sources");
            var submit = Check(pass,"Submit",typeof(Task),list,typeof(Sun?));
            var queue = Check(manager,"QueueRenderTile",typeof(void),typeof(Camera),typeof(Vector3),typeof(float),typeof(RectInt),typeof(MeshDrawSubmissionSnapshot),list,typeof(bool));
            var collect = Check(offscreen,"Collect",typeof(MeshDrawSubmissionSnapshot));
            CollectTile = Check(capture,"CollectTile",draws,typeof(Camera),typeof(CameraView),typeof(MeshDrawSubmissionSnapshot),typeof(bool),draws);
            var record = Check(pass,"RecordTile",typeof(void),typeof(FrameContext).MakeByRefType(),typeof(MeshBatchRenderer),tile,typeof(Sun?));
            var dispose = Check(tile,"Dispose",typeof(void));
            var defaults = typeof(MeshBatchRenderer).Assembly.GetType("Waylith.Rendering.OptionalVertexInputDefaults", true);
            Func<IRenderContext,int> Alignment(string name) =>
                Check(typeof(MeshBatchRenderer), name, typeof(int), typeof(IRenderContext)).CreateDelegate<Func<IRenderContext,int>>();
            UniformAlignment = Alignment("ResolveUniformBufferAlignment");
            StorageAlignment = Alignment("ResolveStorageBufferAlignment");
            InstanceStride = Check(defaults,"GetStrideBytes",typeof(int),typeof(ShaderVertexInputLayout)).CreateDelegate<Func<ShaderVertexInputLayout,int>>();
            FrameSet = AccessTools.Method(typeof(MeshBatchRenderer),"CreateFrameDescriptorSet").CreateDelegate<FrameDelegate>();
            InstanceDraw = AccessTools.Method(typeof(MeshBatchRenderer),"DrawBatchInstanced").CreateDelegate<InstanceDelegate>();
            harmony = new Harmony(Owner);
            void Apply(MethodInfo target, Type hooks, string prefix = null, string postfix = null, string finalizer = null)
            {
                HarmonyMethod Hook(string name) => name == null ? null : new HarmonyMethod(hooks, name);
                harmony.Patch(target, prefix: Hook(prefix), postfix: Hook(postfix), finalizer: Hook(finalizer));
                if (prefix != null) RequirePatch(target, hooks, prefix, HarmonyPatchType.Prefix, Owner);
                if (postfix != null) RequirePatch(target, hooks, postfix, HarmonyPatchType.Postfix, Owner);
                if (finalizer != null) RequirePatch(target, hooks, finalizer, HarmonyPatchType.Finalizer, Owner);
            }

            Apply(dispose, typeof(DisposeTile), prefix: "Prefix");
            Apply(record, typeof(Record), prefix: "Prefix", postfix: "Postfix");
            Apply(submit, typeof(Submit), prefix: "Prefix", finalizer: "Finalizer");
            Apply(queue, typeof(QueueTile), postfix: "Postfix");
            Apply(collect, typeof(Collect), prefix: "Prefix", postfix: "Postfix", finalizer: "Finalizer");
            Apply(moveNext, typeof(Schedule), prefix: "Prefix", finalizer: "Finalizer");
            ProgressRendererCompat.ResolveCaptureBand = ResolveCaptureBand;
            enabled = true;
        }
        catch (Exception e)
        {
            enabled = false;
            ProgressRendererCompat.ResolveCaptureBand = null;
            try { harmony?.UnpatchAll(Owner); }
            catch (Exception rollback) { e = new AggregateException(e,rollback); }
            ProgressRendererCompat.WarnStackedExport("The stacked export hooks could not be installed. Check the mod versions and report this with your game log. " + e.Message);
        }
    }

    internal static void RequirePatch(MethodBase target, Type type, string name, HarmonyPatchType kind, string owner = null)
    {
        var expected = AccessTools.DeclaredMethod(type, name);
        var info = target == null ? null : Harmony.GetPatchInfo(target);
        IEnumerable<Patch> patches = kind switch
        {
            HarmonyPatchType.Prefix => info?.Prefixes,
            HarmonyPatchType.Postfix => info?.Postfixes,
            _ => info?.Finalizers
        };
        if (patches?.Any(p => p.PatchMethod == expected && (owner == null || p.owner == owner)) != true)
            throw new MissingMethodException(type.FullName, name);
    }

    private static class Schedule
    {
        static void Prefix(object __instance, bool ___manual, bool ___forceRenderFullMap, out ExportStep __state)
        {
            __state = step;
            step = new ExportStep { Iterator = __instance, Manual = ___manual, FullMap = ___forceRenderFullMap };
        }

        static void Finalizer(ExportStep __state)
        {
            var job = step.Job;
            step = __state;
            job?.Release();
        }
    }

    private static object CurrentMapDraw()
    {
        if (step.Iterator == null) return null;
        var locals = iteratorLocals.GetValue(step.Iterator);
        return locals == null ? null : iteratorMapDraw.GetValue(locals);
    }

    internal static MeshDrawSubmissionSnapshot Capture(Action draw, int capacity = 4096)
    {
        if (ABStackedWaylith.ExportBusy) throw new InvalidOperationException("Foreign capture");
        var commands = new List<MeshDrawCommand>();
        var arena = new DrawPropertyArena(capacity);
        // On this build persistent sources bypass both thread-local capture slots.
        // Only the main-thread producer appends during the synchronous capture.
        var lists = (List<PersistentDrawCallSource>[])persistentLists.GetValue(null);
        int index = (int)arenaSlot.GetValue(null);
        var before = lists[index];
        var own = new List<PersistentDrawCallSource>();
        int first = before.Count;
        try
        {
            using (MeshDrawSubmission.BeginCapture(commands))
            using (MeshDrawSubmission.UsePropertyArena(arena)) draw();
        }
        finally
        {
            if (before.Count < first || !ReferenceEquals(lists[index],before) || (int)arenaSlot.GetValue(null)!=index)
                throw new InvalidOperationException("Persistent submission arena changed");
            if (before.Count > first)
            {
                own.AddRange(before.GetRange(first,before.Count-first));
                before.RemoveRange(first,before.Count-first);
            }
        }
        return new MeshDrawSubmissionSnapshot(commands.ToArray(),commands.Count,arena,own);
    }

    private sealed class Unsupported(string reason) : Exception(reason) { }
    private static readonly HashSet<string> notices = new();
    private static void Fallback(string reason, string detail = null) =>
        ExportNotice("Progress Renderer is using its ordinary export. " + reason, detail);

    private static void ExportNotice(string reason, string detail = null)
    {
        if (!notices.Add(reason)) return;
        string message = "[AASB] " + reason;
        Safe(() => Log.Warning(detail == null ? message : $"{message} ({detail})"));
        Safe(() => Messages.Message(message, RimWorld.MessageTypeDefOf.CautionInput, historical: false));
    }

    private static bool WithinBand(CellRect band, CellRect bounds) =>
        bounds.Width > 0 && bounds.Height > 0 && bounds.minX <= band.maxX && bounds.maxX >= band.minX &&
        bounds.minZ >= band.minZ && bounds.maxZ <= band.maxZ;

    private static bool Loaded(Map map) => map != null && !map.Disposed && Find.Maps.Contains(map);

    // Resolve from this iterator's rectangle, never the last preparer used by a different job.
    private static int ResolveCaptureBand(MapComponent manager, ABBandMap bands, int requested)
    {
        if (!enabled || !UnityData.IsInMainThread || step.Iterator == null ||
            !ReferenceEquals(iteratorManager.GetValue(step.Iterator), manager) || !Loaded(manager.map))
            return requested;
        var owner = CurrentMapDraw();
        if (owner == null)
        {
            markerBands.AddOrUpdate(step.Iterator, new CaptureBand(requested));
            if (!step.Manual && !step.FullMap && bands.BandExists(requested))
                ResetSmoothingAcrossBands(manager, bands.RectOfBand(requested));
            return requested;
        }

        if (!ReferenceEquals(DrawMap.GetValue(owner), manager.map)) return requested;
        var bounds = (CellRect)Bounds.GetValue(owner);
        int band = bands.BandOf(new IntVec3(bounds.minX, 0, bounds.minZ));
        if (bands.BandExists(band) && WithinBand(bands.RectOfBand(band), bounds)) return band;
        return markerBands.TryGetValue(step.Iterator, out var choice) ? choice.Band : requested;
    }

    private static void ResetSmoothingAcrossBands(MapComponent manager, CellRect band)
    {
        // Home framing can intentionally span multiple levels. Leave those bounds and
        // interpolation to the exporter.
        if ((bool)frameHomeArea.GetValue(null) && manager.map.areaManager.Home.ActiveCells.Any(cell => !band.Contains(cell))) return;

        float start = (float)targetEdges[1].GetValue(manager);
        float end = (float)targetEdges[3].GetValue(manager);
        if (start < 0) return;
        bool WithinBand(float lo, float hi) => lo >= band.minZ && hi <= band.maxZ + 1 && hi > lo;
        bool interpolating = (float)smoothingProgress.GetValue(manager) < 1;
        if (WithinBand(start, end) &&
            (!interpolating || WithinBand((float)oldStartZ.GetValue(manager), (float)oldEndZ.GetValue(manager)))) return;
        foreach (var edge in targetEdges) edge.SetValue(manager, -1f);
    }

    private static class Collect
    {
        private readonly record struct ClipScope(bool Applied, bool PreviousPhysicalRows);

        static void Prefix(object __instance, out ClipScope __state)
        {
            __state = default;
            if (!enabled || ProgressRendererCompat.ResolveCaptureBand == null || !UnityData.IsInMainThread) return;
            try
            {
                if (!ReferenceEquals(CurrentMapDraw(), __instance)) return;
                var map = (Map)DrawMap.GetValue(__instance);
                if (!Loaded(map) || !ProgressRendererCompat.TryPinnedBand(map, out int band)) return;
                var bands = ABBands.CompOf(map);
                if (bands == null || !bands.BandExists(band)) return;
                var crop = (CellRect)Bounds.GetValue(__instance);
                var bandRect = bands.RectOfBand(band);
                bool mixed = !WithinBand(bandRect, crop);
                // ViewRect already supplies the prepared crop. Keep the gameplay clip from
                // substituting a foreground band. A mixed crop also needs the band curtain
                // out of the way so it can show every floor at its native coordinates.
                Patch_CameraDriver_ABClipViewToBand.PinExport(mixed ? crop : bandRect);
                __state = new ClipScope(true, ProgressRendererCompat.PhysicalExportRows);
                ProgressRendererCompat.PhysicalExportRows = mixed;
            }
            catch (Exception e) { Fallback("The export camera clip could not be set.", e.Message); }
        }

        static void Finalizer(ClipScope __state)
        {
            if (!__state.Applied) return;
            ProgressRendererCompat.PhysicalExportRows = __state.PreviousPhysicalRows;
            Patch_CameraDriver_ABClipViewToBand.Invalidate();
        }

        static void Postfix(object __instance, MeshDrawSubmissionSnapshot __result, ClipScope __state)
        {
            if (!__state.Applied || __result.PropertyArena == null) return;
            try
            {
                var map = (Map)DrawMap.GetValue(__instance);
                if (!Loaded(map) || !ProgressRendererCompat.TryPinnedBand(map, out int band)) return;
                var bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded || !bands.BandExists(band)) return;
                var bounds = (CellRect)Bounds.GetValue(__instance);
                var bandRect = bands.RectOfBand(band);
                if (!WithinBand(bandRect, bounds))
                {
                    Fallback("The requested area spans multiple levels. Each level is shown at its physical map rows.");
                    return;
                }
                active?.Release();
                if (band == 0 || stackingDisabled || !ABStacked.On) return;
                if ((bool)iteratorStreaming.GetValue(step.Iterator))
                {
                    Fallback("Streaming JPEG XL uses the ordinary capture.");
                    return;
                }
                if (band >= ABStackedWaylith.MaxFloors)
                {
                    Fallback("The selected level exceeds the stacked export limit. Choose a lower level.");
                    return;
                }
                if (ABStacked.DrawingLower || ABStacked.InPassNow || ABStackedUiLayers.Hidden || ABStackedWaylith.ExportBusy)
                {
                    Fallback("Another draw pass is active. Try the stacked export again.");
                    return;
                }
                if (!ABStackedWaylith.Check()) return;
                if (active != null)
                {
                    Fallback("A stacked capture is still running. Try again after it completes.");
                    return;
                }

                var job = new ABProgressExport
                {
                    map = map, playerMap = Find.CurrentMap, mapDraw = __instance, bands = bands, band = band,
                    bounds = bounds, slot = bands.Slot, selected = __result,
                    clearShade = ABStacked.ClearCornerShade
                };
                try { ABStacked.ExportFloors(map, bands, band, bounds.ClipInsideRect(bandRect), job); }
                catch (Exception e)
                {
                    if (ABStackedUiLayers.Hidden) Safe(ABStackedUiLayers.Restore);
                    if (ABStackedCull.DynamicFaulted || ABStackedUiLayers.Hidden)
                        ABGuard.Disable(ABGuard.Rendering, e, "unsafe export draw state");
                    throw;
                }
                if (job.Floors.Count == 0) return;
                // Queue the shared mesh before the exporter's upload drain.
                Capture(() => ABStacked.ExportQuad(0, Find.Camera, null, 1f), 3);
                step.Job = job;
            }
            catch (Unsupported e) { Fallback(e.Message); }
            catch (Exception e) { Fallback("Lower floors could not be collected.", e.Message); }
        }
    }

    // Keep the original conversions intact until the whole stacked request can be submitted.
    private static class QueueTile
    {
        static void Postfix(Camera camera, Vector3 position, float worldHeight, MeshDrawSubmissionSnapshot draws,
            IList renderTiles, bool excludeFullscreenShaders)
        {
            var job = step.Job;
            if (job == null || !ReferenceEquals(job.selected.PropertyArena, draws.PropertyArena)) return;
            if (job.queued.Count == 0)
            {
                job.camera = camera;
                job.exclude = excludeFullscreenShaders;
            }
            if (job.camera == camera && job.exclude == excludeFullscreenShaders &&
                renderTiles.Count == job.queued.Count + 1 && renderTiles.Count <= MaxTiles)
                job.queued.Add((renderTiles[renderTiles.Count - 1], position, worldHeight));
        }
    }

    private static List<FinalDrawItem> Items(object draws) => (List<FinalDrawItem>)DrawItems.GetValue(draws);

    private delegate VkDescriptorSet FrameDelegate(MeshBatchRenderer renderer, in CameraView view, Sun sun);
    private delegate void InstanceDelegate(MeshBatchRenderer renderer, in FrameContext context, VkDescriptorSet frame, VkDescriptorSet globals, FinalDrawItem draw, string diagnostic);
    private static Func<ShaderVertexInputLayout,int> InstanceStride;
    private static FrameDelegate FrameSet;
    private static InstanceDelegate InstanceDraw;
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Instancing>k__BackingField")]
    private static extern ref InstancedDrawInfo Instance(FinalDrawItem draw);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Storage>k__BackingField")]
    private static extern ref InstanceStorageBinding[] Storage(FinalDrawItem draw);

    private const int MaxTiles = 256, MaxDrawCandidates = 131072;
    private const int UniformCapacity = 4 << 20, InstanceCapacity = 8 << 20, StorageCapacity = 16 << 20;
    private void ChargeStorage(int length)
    {
        storageDemand = checked(storageDemand + length + 255);
        if (storageDemand > StorageCapacity) throw new Unsupported("Stacked export exceeds the storage buffer. Reduce the crop.");
    }

    private long storageDemand;
    private long pixels, privatePixels;
    private int uploadAlignment, uniformDemand, instanceDemand, framesRecorded;
    private readonly List<CoreImage> grabs = new();
    private InstanceStorageBinding[] CopyStorage(InstanceStorageBinding[] source)
    {
        if (source == null) return null;
        var result = new InstanceStorageBinding[source.Length];
        for (int i=0; i<source.Length; i++)
        {
            var entry = source[i];
            if (entry.IsPersistent || entry.Dynamic == null) throw new Unsupported("A draw uses a compute buffer that cannot be retained.");
            var data = entry.Dynamic.GetBytes(entry.Generation);
            if (data.IsEmpty) throw new Unsupported("Instance data has expired.");
            ChargeStorage(data.Length);
            var buffer = new InstanceDataBuffer();
            int generation = buffer.Write(data,entry.Dynamic.Stride,entry.Dynamic.Count);
            result[i] = new InstanceStorageBinding(entry.PropertyId,buffer,generation);
        }
        return result;
    }

    // The exporter clones bindings but keeps references to the host's rotating draw data.
    private void Freeze(List<FinalDrawItem> draws)
    {
        HashSet<MaterialBinding> copies = null;
        foreach (var item in draws)
        {
            if (item.Binding.StorageArrays.Length > 0)
            {
                // Copy once per clone, budget for a possible transient upload per draw.
                foreach (var a in item.Binding.StorageArrays) ChargeStorage(a.Bytes.Length);
                if ((copies ??= new()).Add(item.Binding))
                    item.Binding.UpdateStorageArrays(item.Binding.StorageArrays.Select(a =>
                        new MaterialStorageArray(a.PropertyId,a.Generation,a.Bytes.ToArray())).ToArray());
            }
            if (item.Storage != null) Storage(item) = CopyStorage(item.Storage);
            if (item.Instancing is { } inst)
            {
                if (inst.Mode != InstanceDrawMode.Direct || inst.Ranges != null || inst.InstanceCount <= 0 || item.Storage != null)
                    throw new Unsupported("A draw uses unsupported indirect or ranged instances.");
                var storage = CopyStorage(inst.StorageBindings);
                if (storage.Length == 0 || storage.Any(b => item.Binding.MaterialLayout.StorageBufferSlots.Count(s=>s.PropertyId==b.PropertyId)!=1))
                    throw new Unsupported("An instance buffer has no matching shader slot.");
                Instance(item) = InstancedDrawInfo.Direct(inst.InstanceCount,storage,inst.SortCentre);
            }
        }
    }

    // RecordBatch is single-matrix only. Keep the sort order across direct instances.
    internal static void RecordDraws(in FrameContext fc, MeshBatchRenderer renderer, List<FinalDrawItem> draws, CameraView view, Sun? sun)
    {
        int start = 0;
        VkDescriptorSet frame = default;
        for (int i=0; i<draws.Count; i++)
        {
            if (draws[i].Instancing == null) continue;
            if (i>start) renderer.RecordBatch(in fc,draws.GetRange(start,i-start),view,sun);
            if (frame.IsNull()) frame = FrameSet(renderer,in view,sun ?? Sun.UnitY);
            if (frame.IsNull()) throw new InvalidOperationException("Instance frame allocation failed");
            InstanceDraw(renderer,in fc,frame,default,draws[i],"Stacked export");
            start=i+1;
        }
        if (start<draws.Count) renderer.RecordBatch(in fc,start==0 ? draws : draws.GetRange(start,draws.Count-start),view,sun);
    }

    private sealed record Layer(CameraView View, List<FinalDrawItem> Draws, List<FinalDrawItem> Quad,
        List<FinalDrawItem> Prefix, CoreImage Grab);

    private sealed class TilePlan(ABProgressExport job, CameraView view, object tile, RenderTexture target)
    {
        public readonly ABProgressExport Job = job;
        public readonly object Tile = tile;
        public readonly Waylith.Rendering.Texture Target = target.CoreTexture;
        public readonly CameraView View = view;
        public readonly List<Layer> Layers = new();
        public VkFramebuffer Floor, Output, Scene, SceneClear, Composite;
        public bool FramebufferRetirementAttempted;
        public CoreImage SceneImage, SelectedGrab;
        public Brutal.Numerics.float4 ClearColor;
        public DeviceEx Device;
    }

    private void Composite(object tile, Vector3 position, float height)
    {
        var target = (RenderTexture)Target.GetValue(tile);
        // Reconvert the selected snapshot too. The original can be shared across tiles.
        camera.aspect = (float)target.width / target.height;
        camera.orthographicSize = height / 2f;
        position.y = Mathf.Max(position.y, AltitudeLayer.LightingOverlay.AltitudeFor() + camera.nearClipPlane + 4f);
        camera.farClipPlane = Mathf.Max(camera.farClipPlane, position.y + 6.5f);
        camera.transform.position = position;
        camera.targetTexture = target;
        var plan = new TilePlan(this, CameraViewFactory.GetView(camera), tile, target);
        var pos = camera.transform.position;
        List<FinalDrawItem> Convert(MeshDrawSubmissionSnapshot snapshot, CameraView view)
        {
            var items = Items(CollectTile.Invoke(null, new object[] { camera, view, snapshot, exclude, null }));
            owned.Add(items);
            return items;
        }
        try
        {
            for (int i = 0; i <= Floors.Count; ++i)
            {
                camera.transform.position = pos + Vector3.forward * ((i - Floors.Count) * slot);
                var view = CameraViewFactory.GetView(camera);
                var draws = Convert(i == Floors.Count ? selected : Floors[i], view);
                ABStackedWaylith.ApplyExportCoverage(draws, clearShade);
                camera.transform.position = pos;
                var quad = Capture(() => ABStacked.ExportQuad(i, camera, null, Mathf.Pow(ABStacked.TintPerLevel, Floors.Count - i), Floors.Count - i), 3);
                // A RenderTexture property would call TryEnsureGpuReady on the producer.
                if (quad.CommandCount != 1) throw new Unsupported("Expected one layer quad");
                var cmd = quad.Commands[0];
                var props = quad.PropertyArena.GetProperties(cmd.PropertyRange).ToArray();
                int index = Array.FindIndex(props, p => p.PropertyId == UnityEngine.Shader.PropertyToID("_MainTex"));
                if (index < 0) throw new Unsupported("Missing layer texture property");
                props[index] = DrawProperty.Texture(props[index].PropertyId, scratch);
                quad.Commands[0] = new MeshDrawCommand(cmd.Mesh, cmd.Material, quad.PropertyArena.Copy(props), cmd.Matrix,
                    cmd.SubmeshIndex, cmd.PassId, cmd.Instancing, cmd.RenderQueueOverride, cmd.Layer, cmd.Storage);
                var overlay = Convert(quad, plan.View);
                if (overlay.Count != 1 || !Array.Exists(overlay[0].Binding.MaterialLayout.TextureSlots,
                    t => t.PropertyName == "_MainTex" && ReferenceEquals(overlay[0].Resources[t.ResourceSlot], scratch)))
                    throw new Unsupported("Missing layer image");
                Freeze(overlay);
                Freeze(draws);
                draws.Sort(DrawSortKeyComparer.Instance);
                var readers = draws.Where(d=>d.Binding.Shader.SceneGrab!=null).ToList();
                List<FinalDrawItem> prefix = null;
                CoreImage grab = null;
                if (readers.Count != 0)
                {
                    // Re-render the ordered prefix with the same camera and freshly cleared depth.
                    // Never read a gameplay grab or sample a live color attachment.
                    int queue = ReaderQueue(readers);
                    prefix = draws.Where(d=>d.RenderQueue<queue).ToList();
                    bool selectedReader = i == Floors.Count;
                    // A lower reader can overwrite its own grab while the selected grab accumulates.
                    grab = grabs.FirstOrDefault(t => t.width == target.width && t.height == target.height &&
                        (!selectedReader || t != plan.SceneImage));
                    if (grab==null)
                    {
                        privatePixels = checked(privatePixels + (long)target.width * target.height);
                        CheckImages(privatePixels, pixels);
                        grab = CoreImage.CreateUnbacked(target.width, target.height);
                        grab.wrapMode = Waylith.Rendering.TextureWrapMode.Clamp;
                        grabs.Add(grab);
                    }
                    if (selectedReader)
                    {
                        plan.SelectedGrab = grab;
                        plan.ClearColor = (Brutal.Numerics.float4)Background.GetValue(tile);
                    }
                    else plan.SceneImage = grab;
                    foreach (var reader in readers) ABStackedWaylith.BindExportGrab(reader,grab);
                }
                plan.Layers.Add(new Layer(view, draws, overlay, prefix, grab));
            }
            plans.Add(plan);
        }
        finally { camera.targetTexture = null; }
    }

    private static int ReaderQueue(List<FinalDrawItem> readers)
    {
        int queue = readers[0].Binding.Shader.SceneGrab.Queue;
        if (readers.Any(d => d.Binding.Shader.SceneGrab.Queue != queue))
            throw new Unsupported("A floor requests multiple scene snapshots.");
        if (readers.Any(d => d.RenderQueue < queue))
            throw new Unsupported("A scene reader precedes its snapshot.");
        return queue;
    }

    // Count distinct ordinary sets across all passes. Direct draws get their own sets.
    private void CheckCapacity(int align, int storageAlignment)
    {
        if (align < 16 || align > 256 || storageAlignment < 16 || storageAlignment > 256)
            throw new Unsupported("The device requires unsupported buffer alignment.");
        long Round(long n) => checked((n + align - 1) / align * align);
        var keys = new HashSet<(Waylith.Rendering.Shader, MaterialUniformBytes, MaterialTextureResourceSet<Waylith.Rendering.Texture>, Waylith.Rendering.TextureWrapMode?)>();
        long bytes = 0, instanceBytes = 0;
        void Charge(List<FinalDrawItem> items)
        {
            if (items.Count == 0) return;
            int runs=0;
            bool plain=false, instanced=false;
            foreach (var item in items)
            {
                var binding = item.Binding;
                if (item.Instancing is { } inst)
                {
                    instanced=true;
                    plain=false;
                    // Direct instances use both storage arrays and optional vertex streams.
                    long size = checked((long)InstanceStride(binding.Shader.VertexInputLayout)*inst.InstanceCount);
                    instanceBytes = checked(((instanceBytes + 15) & ~15L) + size);
                    if (size<=0 || instanceBytes > InstanceCapacity)
                        throw new Unsupported("Stacked export exceeds the instance buffer. Reduce the crop.");
                }
                else if (!plain) { runs++; plain=true; }
                if (item.Instancing != null || item.Storage != null || binding.StorageArrays.Length!=0 ||
                    keys.Add((binding.Shader,item.Uniforms,item.Resources,binding.WrapModeOverride)))
                    bytes += Round(MaterialUniformBytes.MaxBytes);
            }
            bytes += (runs + (instanced ? 1 : 0)) * (Round(64) + Round(144));
        }
        foreach (var p in plans)
            foreach (var layer in p.Layers)
            {
                if (layer.Prefix != null) Charge(layer.Prefix);
                Charge(layer.Draws);
                Charge(layer.Quad);
                if (p.SelectedGrab != null) Charge(layer.Quad);
            }
        if (bytes > UniformCapacity)
            throw new Unsupported("Stacked export exceeds the uniform buffer. Reduce the crop.");
        storageDemand = checked(storageDemand * (grabs.Count > 0 ? 2 : 1));
        if (storageDemand > StorageCapacity)
            throw new Unsupported("Stacked export exceeds the storage buffer. Reduce the crop.");
        uploadAlignment = align;
        uniformDemand = (int)bytes;
        instanceDemand = (int)instanceBytes;
    }

    private void Preflight(IList source)
    {
        if (queued.Count != source.Count || queued.Count == 0 || queued.Count > MaxTiles ||
            !Loaded(map) || playerMap != Find.CurrentMap || !ReferenceEquals(ABBands.CompOf(map), bands) ||
            bands.Slot != slot || !bands.BandExists(band) || !WithinBand(bands.RectOfBand(band), bounds) ||
            !ReferenceEquals(CurrentMapDraw(), mapDraw) || !bounds.Equals(Bounds.GetValue(mapDraw)) ||
            camera == null || camera == Find.Camera || !camera.orthographic || camera.targetTexture != null ||
            ABStackedWaylith.ExportBusy || ABStacked.DrawingLower || active != null)
            throw new Unsupported("The capture changed before submission.");

        // Check the complete extent and repeated conversion work before allocating private draw lists.
        long Candidates(MeshDrawSubmissionSnapshot snapshot)
        {
            long count = snapshot.CommandCount;
            foreach (var source in snapshot.PersistentSources) count += source.DrawItemsReadOnly.Count;
            return count;
        }
        long conversions = checked((Candidates(selected) + Floors.Sum(Candidates) + Floors.Count + 1) * source.Count);
        if (conversions > MaxDrawCandidates)
            throw new Unsupported("Stacked export exceeds the draw budget. Reduce the crop.");
        var first = (RenderTexture)Target.GetValue(source[0]);
        for (int i = 0; i < source.Count; i++)
        {
            if (!ReferenceEquals(source[i], queued[i].Tile)) throw new Unsupported("The tile order changed.");
            var target = (RenderTexture)Target.GetValue(source[i]);
            if (target.width <= 0 || target.height <= 0 || target.width > first.width || target.height > first.height)
                throw new Unsupported("The tile dimensions changed.");
            pixels = checked(pixels + (long)target.width * target.height);
        }
        privatePixels = (long)first.width * first.height;
        CheckImages(privatePixels, pixels);
        scratch = CoreImage.CreateUnbacked(first.width, first.height);
        scratch.filterMode = Waylith.Rendering.FilterMode.Point;
        scratch.wrapMode = Waylith.Rendering.TextureWrapMode.Clamp;

        var pos = camera.transform.position;
        float aspect = camera.aspect, size = camera.orthographicSize, far = camera.farClipPlane;
        try
        {
            foreach (var entry in queued) Composite(entry.Tile, entry.Position, entry.Height);
        }
        finally
        {
            camera.targetTexture = null;
            camera.transform.position = pos;
            camera.farClipPlane = far;
            camera.aspect = aspect;
            camera.orthographicSize = size;
        }
        if (scratch.GpuResource != null || grabs.Any(t => t.GpuResource != null))
            throw new Unsupported("An export image already has a GPU allocation.");
        var context = EngineApplication.Instance.RenderContext;
        CheckCapacity(UniformAlignment(context), StorageAlignment(context));
    }

    private void VerifyRenderer(MeshBatchRenderer batch)
    {
        object buffers = encoder.GetValue(batch);
        if (!(bool)transientSets.GetValue(batch) ||
            (int)uniformAlignment.GetValue(buffers) != uploadAlignment ||
            (int)storageAlignment.GetValue(buffers) > 256 ||
            (int)uniformCapacity.GetValue(buffers) < uniformDemand ||
            (int)instanceCapacity.GetValue(buffers) < instanceDemand ||
            (int)storageCapacity.GetValue(buffers) < storageDemand)
            throw new InvalidOperationException("Unexpected upload limits in the Progress Renderer worker.");
    }

    private static void CheckImages(long extra, long pixels)
    {
        if (pixels > 256000000 || extra > 134217728L || checked(extra*4 + pixels*12) > 3L*1024*1024*1024)
            throw new Unsupported("Stacked export exceeds the image budget. Reduce the crop or resolution.");
    }

    private void Commit(IList source)
    {
        var originals = new HashSet<List<FinalDrawItem>>();
        if (source.Count != plans.Count || plans.Count == 0) throw new Unsupported("The tile list is incomplete.");
        for (int i = 0; i < plans.Count; i++)
        {
            var plan = plans[i];
            if (!ReferenceEquals(source[i], plan.Tile) || plan.Layers.Count != Floors.Count + 1)
                throw new Unsupported("A tile has an incomplete layer list.");
            var original = Items(TileDraws.GetValue(plan.Tile));
            if (plan.Layers[^1].Draws.Count != original.Count)
                throw new Unsupported("The selected floor changed during tile preparation.");
            originals.Add(original);
        }
        // Publish only complete plans. The ordinary lists stay with the exporter until
        // the worker accepts the job before recording the first tile.
        var retired = originals.SelectMany(items => items).ToList();
        owned.EnsureCapacity(owned.Count + 1);
        foreach (var plan in plans) tiles.Add(plan.Tile, plan);
        originalLists = originals;
        originalItems = retired;
    }

    private static void Shutdown(EngineApplication app)
    {
        // The exporter registered first and waits for its worker before we retire.
        active?.Release();
        if (active != null) return;
        var d = app.GraphicsDevice.Device;
        if (!load.IsNull()) Safe(()=>d.DestroyRenderPass(load,d.VkAllocator));
        load = default;
        subscribed = false;
    }

    private static class Submit
    {
        static void Prefix(IList tiles, Task ___pending, out ABProgressExport __state)
        {
            __state = null;
            var job = step.Job;
            if (job == null || !___pending.IsCompleted) return;
            try
            {
                job.Preflight(tiles);
                if (!subscribed)
                {
                    EngineApplication.Instance.BeforeGraphicsShutdown += Shutdown;
                    subscribed = true;
                }
                job.dispatch = EngineApplication.Instance.FrameRenderer.RenderToMainThread;
                job.Commit(tiles);
                active = __state = job;
                step.Job = null;
            }
            catch (Unsupported e) { Fallback(e.Message); }
            catch (Exception e) { Fallback("Stacked tile preparation failed.", e.Message); }
            finally
            {
                if (__state == null)
                {
                    // A partial publication must disappear before the ordinary worker can start.
                    step.Job = null;
                    job.Release();
                }
                else
                {
                    job.DropProducerState();
                }
            }
        }

        // Read the real pending task even when another postfix throws.
        static void Finalizer(ABProgressExport __state, Task ___pending)
        {
            if (__state != null) __state.Track(___pending);
        }
    }

    private void DropProducerState()
    {
        queued.Clear();
        camera = null;
        selected = default;
        Floors.Clear();
        map = playerMap = null;
        bands = null;
        mapDraw = null;
    }

    private RenderToMainThreadDispatcher dispatch;
    private void Track(Task task)
    {
        pending = task;
        if (task.IsCompleted) Release();
        else _ = task.ContinueWith(_ => dispatch.Enqueue(Release), TaskScheduler.Default);
    }

    private const VkFormat ColorFormat = VkFormat.R8G8B8A8UNorm;
    private const VkFormat DepthFormat = VkFormat.D32SFloatS8UInt;
    private static unsafe void Allocate(GraphicsDevice g, CoreImage scratch, string label)
    {
        var d = g.Device;
        var image = GpuTextureService.AllocateTextureImage(g.Allocator, label, GpuMemoryCategory.RenderTarget, new VkImageCreateInfo {
            ImageType = VkImageType._2D, Format = ColorFormat, Extent = new VkExtent3D(scratch.width, scratch.height, 1),
            MipLevels = 1, ArrayLayers = 1, Samples = VkSampleCountFlags._1Bit, Tiling = VkImageTiling.Optimal,
            Usage = VkImageUsageFlags.ColorAttachmentBit | VkImageUsageFlags.SampledBit, SharingMode = VkSharingMode.Exclusive });
        VkImageView view;
        try
        {
            view = d.CreateImageView(new VkImageViewCreateInfo { Image = image.Image, ViewType = VkImageViewType._2D, Format = ColorFormat,
                SubresourceRange = new VkImageSubresourceRange { AspectMask = VkImageAspectFlags.ColorBit, LevelCount = 1, LayerCount = 1 } }, d.VkAllocator);
        }
        catch
        {
            try { GpuMemoryTracker.Remove(GpuMemoryCategory.RenderTarget, in image); }
            finally { g.Allocator.FreeAllocation(in image); }
            throw;
        }

        // The finalizable constructor takes the handles before its fallible bookkeeping.
        // Once construction starts, raw cleanup could release the same handles twice.
        var gpu = new GpuTextureAllocation(d, g.Allocator, image, view, 0, 1, ColorFormat, label, GpuMemoryCategory.RenderTarget);
        try
        {
            gpu.PinInPlace();
            scratch.GpuResource = gpu;
        }
        catch
        {
            gpu.Dispose();
            throw;
        }
    }

    private static class Record
    {
        static void Prefix(in FrameContext context, MeshBatchRenderer batchRenderer, object tile)
        {
            if (!tiles.TryGetValue(tile, out var plan) || plan.Job.originalLists == null) return;
            var job = plan.Job;
            try
            {
                job.VerifyRenderer(batchRenderer);
                if (load.IsNull())
                    load = PostFxPassHelpers.CreateColorRenderPass(context.Device, ColorFormat, VkFormat.Undefined, VkAttachmentLoadOp.Load);
                Allocate(context.GraphicsDevice, job.scratch, "AB export floor");
                foreach (var grab in job.grabs) Allocate(context.GraphicsDevice, grab, "AB export scene");
            }
            catch (Exception e)
            {
                // No stacked command has been recorded. The exporter still owns its original lists.
                job.workerRefusal = e.Message;
            }
            if (job.workerRefusal == null)
            {
                job.owned.Add(job.originalItems);
                foreach (var items in job.originalLists) items.Clear();
            }
            job.originalLists = null;
            job.originalItems = null;
        }

        static void Postfix(in FrameContext context, MeshBatchRenderer batchRenderer, object tile, Sun? sun, VkRenderPass ___renderPass)
        {
            if (tiles.TryGetValue(tile, out var plan) && plan.Job.workerRefusal == null)
                RecordStackedTile(in context, batchRenderer, plan, sun, ___renderPass);
        }

        private static unsafe void RecordStackedTile(in FrameContext context, MeshBatchRenderer batchRenderer, TilePlan p, Sun? sun, VkRenderPass renderPass)
        {
            var tile = p.Tile;
            var target = p.Target;
            var scratch = p.Job.scratch;
            var d = p.Device = context.Device;
            var size = new VkExtent2D(target.width, target.height);
            VkImageView* views = stackalloc VkImageView[2] { scratch.GpuResource.ImageView, (VkImageView)Depth.GetValue(tile) };
            var info = new VkFramebufferCreateInfo { RenderPass = renderPass, AttachmentCount = 2, Attachments = views,
                Width = size.Width, Height = size.Height, Layers = 1 };
            p.Floor = d.CreateFramebuffer(in info, d.VkAllocator);
            if (p.SceneImage!=null)
            {
                views[0] = p.SceneImage.GpuResource.ImageView;
                p.Scene = d.CreateFramebuffer(in info,d.VkAllocator);
            }
            var fc = context;
            if (p.SelectedGrab != null)
            {
                views[0] = p.SelectedGrab.GpuResource.ImageView;
                p.SceneClear = d.CreateFramebuffer(in info, d.VkAllocator);
                Draw(renderPass, p.SceneClear, null, p.View, true);
            }
            info.RenderPass = load;
            info.AttachmentCount = 1;
            if (p.SelectedGrab != null) p.Composite = d.CreateFramebuffer(in info, d.VkAllocator);
            views[0] = target.GpuResource.ImageView;
            p.Output = d.CreateFramebuffer(in info, d.VkAllocator);
            foreach (var layer in p.Layers)
            {
                bool selectedReader = layer.Grab != null && layer.Grab == p.SelectedGrab;
                if (layer.Grab != null)
                {
                    if (selectedReader)
                    {
                        // Add the selected prefix over the same lower quads as the output.
                        DrawFloor(layer, layer.Prefix);
                        Draw(load, p.Composite, layer.Quad, p.View, false);
                    }
                    else Draw(renderPass, p.Scene, layer.Prefix, layer.View, true);
                    layer.Grab.GpuResource.SetMipLayout(0, VkImageLayout.ShaderReadOnlyOptimal);
                    layer.Grab.GpuResource.MarkWritten();
                }
                DrawFloor(layer, layer.Draws);
                Draw(load, p.Output, layer.Quad, p.View, false);
                if (p.SelectedGrab != null && !selectedReader)
                    Draw(load, p.Composite, layer.Quad, p.View, false);
            }

            void DrawFloor(Layer layer, List<FinalDrawItem> items)
            {
                Draw(renderPass, p.Floor, items, layer.View, true);
                scratch.GpuResource.SetMipLayout(0, VkImageLayout.ShaderReadOnlyOptimal);
                scratch.GpuResource.MarkWritten();
            }
            target.GpuResource.MarkWritten();
            p.Job.framesRecorded++;

            void Draw(VkRenderPass pass, VkFramebuffer fb, List<FinalDrawItem> draws, CameraView view, bool floor)
            {
                var frame = new FrameContext(fc.RenderContext, fc.Resources, fc.CommandBuffer, pass, fb, size,
                    VkSampleCountFlags._1Bit, ColorFormat, floor ? DepthFormat : VkFormat.Undefined);
                var area = new VkRect2D(size);
                // Crop the full-size composite viewport at the tile edge. Shader UVs then read only the written prefix.
                var vp = new VkViewport { Width = floor ? target.width : scratch.width, Height = floor ? target.height : scratch.height, MaxDepth = 1 };
                VkClearValue* clear = stackalloc VkClearValue[2] { default, default };
                if (draws == null) clear[0] = new VkClearColorValue { Float32 = p.ClearColor };
                var cb = fc.CommandBuffer;
                cb.BeginRenderPass(new VkRenderPassBeginInfo { RenderPass = pass, Framebuffer = fb, RenderArea = area,
                    ClearValueCount = floor ? 2 : 0, ClearValues = clear }, VkSubpassContents.Inline);
                try
                {
                    if (draws == null) return;
                    cb.SetViewport(0, new ReadOnlySpan<VkViewport>(in vp));
                    cb.SetScissor(0, new ReadOnlySpan<VkRect2D>(in area));
                    batchRenderer.InvalidateCommandBufferBindings();
                    if (floor) RecordDraws(in frame, batchRenderer, draws, view, sun);
                    else batchRenderer.RecordBatch(in frame, draws, view, sun);
                }
                finally { cb.EndRenderPass(); }
            }
        }
    }

    private static class DisposeTile
    {
        static void Prefix(object __instance)
        {
            if (tiles.TryGetValue(__instance, out var p) && !p.Job.MayHaveSubmitted)
                DestroyFramebuffers(p);
        }
    }

    // The pinned exporter records every tile inside one callback before queue submission.
    // After the last tile, keep our attachments until the task confirms completion.
    private bool MayHaveSubmitted => framesRecorded != 0 && framesRecorded == plans.Count;

    private static void DestroyFramebuffers(TilePlan p)
    {
        // A managed destroy can throw after consuming the handle. Keep any
        // uncertain handles rooted, but never retry this tile's cleanup.
        if (p.FramebufferRetirementAttempted) return;
        p.FramebufferRetirementAttempted = true;
        void Destroy(ref VkFramebuffer fb)
        {
            if (fb.IsNull()) return;
            try
            {
                p.Device.DestroyFramebuffer(fb, p.Device.VkAllocator);
                fb = default;
            }
            catch (Exception e) { p.Job.cleanupError ??= e; }
        }
        Destroy(ref p.Output);
        Destroy(ref p.Composite);
        Destroy(ref p.SceneClear);
        Destroy(ref p.Scene);
        Destroy(ref p.Floor);
    }

    private Exception cleanupError;
    private static void Safe(Action action)
    {
        try { action(); }
        catch (Exception e) { try { Log.Warning("[AASB] Failed stacked export cleanup: " + e); } catch { } }
    }

    private bool released;
    private void Release()
    {
        if (released || pending is { IsCompleted: false }) return;
        // After all tiles were recorded, a fault may mean the queue wait failed. Keep this
        // job's GPU allocations rooted and decline future stacked jobs in this session.
        if (MayHaveSubmitted && pending?.IsCompletedSuccessfully != true)
        {
            stackingDisabled = true;
            ExportNotice("The export request failed before saving. GPU completion could not be confirmed. Stacked exports are off for this session. Restart the game before trying stacked export again.");
            return;
        }
        if (pending is { IsCompletedSuccessfully: false })
        {
            stackingDisabled = true;
            ExportNotice("The export request failed before saving. Stacked exports are off for this session. Later requests use ordinary export.",
                pending.Exception?.GetBaseException().Message);
        }
        else if (workerRefusal != null)
        {
            stackingDisabled = true;
            Fallback("The worker declined stacked recording. Stacked exports are off for this session. Report this with your game log.", workerRefusal);
        }
        foreach (var plan in plans) DestroyFramebuffers(plan);
        if (cleanupError != null)
        {
            stackingDisabled = true;
            ExportNotice("Stacked export resources could not be released. Restart the game before trying stacked export again.", cleanupError.Message);
            return; // A surviving framebuffer may still use these images.
        }
        released = true;
        foreach (var plan in plans)
            if (tiles.TryGetValue(plan.Tile, out var p) && p == plan) tiles.Remove(plan.Tile);
        if (active == this) active = null;
        foreach (var items in owned)
        {
            foreach (var item in items)
            {
                try { FinalDrawItem.Return(item); }
                catch (Exception e) { Safe(()=>Log.Warning("[AASB] Item return: " + e)); }
            }
            items.Clear();
        }
        void Detach(CoreImage image)
        {
            if (image?.GpuResource is not { } gpu) return;
            image.GpuResource = null;
            if (pending?.IsCompletedSuccessfully == true) gpu.DisposeNow();
            else gpu.Dispose();
        }
        foreach (var image in grabs) Safe(()=>Detach(image));
        Safe(()=>Detach(scratch));
        owned.Clear();
        originalLists = null;
        originalItems = null;
        plans.Clear();
        Floors.Clear();
        DropProducerState();
    }
}

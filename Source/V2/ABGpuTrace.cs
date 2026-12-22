using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using System.Threading;
using HarmonyLib;
using Verse;
using Waylith.Graphics;
using Waylith.Rendering;

namespace AsAboveSoBelow;

// Diagnostic build only. Keep immutable snapshots, never pooled draw objects or live GPU resources.
// Crash reporting must not wait for a lock held by a faulted thread.
[StaticConstructorOnStartup]
internal static class ABGpuTrace
{
    internal const string Build = "3.0.2-alpha.1 diag3";
    static readonly string[] frames = new string[120], events = new string[4096];
    static int frameIndex, eventIndex;
    internal static bool NoWater, NoGrabs, NoDynamic, NoFlecks, NoEffects, NoLight, NoRedirect, Sync;
    internal static bool DrawMarkers = true;
    [ThreadStatic] static string stage;

    static ABGpuTrace()
    {
        Log.Message($"[AASB GPU] {Build} module={typeof(ABGpuTrace).Module.ModuleVersionId} render={ABMod.Settings?.RenderLowerFloors} detailed={GpuCrashDiagnostics.DetailedBreadcrumbs}");
    }

    static void Add(string[] ring, ref int index, string value)
    {
        int n = Interlocked.Increment(ref index);
        Volatile.Write(ref ring[(uint)n % ring.Length], $"{n} {Environment.TickCount64}ms {value}");
    }

    internal static void Event(string line) => Add(events, ref eventIndex, line);

    internal static void Switch(int map, int from, int to)
    {
        string line = $"frame={UnityEngine.Time.frameCount} map={map} floor={from}->{to} {Options()}";
        Event(line);
        Log.Message("[AASB GPU] " + line);
    }

    static string Options() => $"render={ABMod.Settings?.RenderLowerFloors} cache={ABMod.Settings?.cacheLowerFloors} draws={DrawMarkers} skipWater={NoWater} skipCopies={NoGrabs} skipDynamic={NoDynamic} skipFlecks={NoFlecks} skipEffects={NoEffects} skipLight={NoLight} skipRedirect={NoRedirect} wait={Sync}";

    internal static void Capture(int frame, int count)
    {
        var camera = Find.CameraDriver;
        var map = Find.CurrentMap;
        string line = $"capture={frame} unity={UnityEngine.Time.frameCount} map={map?.uniqueID} band={(map == null ? -1 : ABBandView.CurrentBand(map))} camera={camera?.CurrentViewRect} zoom={camera?.ZoomRootSize} lower={count} kept={ABStackedWaylith.KeptUsed} live={ABStacked.LiveImages} {Options()}";
        Add(frames, ref frameIndex, line);
        if (frame % 300 == 0 && count > 0) Log.Message("[AASB GPU] " + line);
    }

    static void Append(StringBuilder report, string[] ring, int end)
    {
        for (int i = Math.Max(1, end - ring.Length + 1); i <= end; i++)
            report.AppendLine(Volatile.Read(ref ring[i % ring.Length]));
    }

    [HarmonyPatch]
    static class CrashHistory
    {
        static MethodBase TargetMethod() => AccessTools.DeclaredMethod(
            typeof(GpuCrashDiagnostics).Assembly.GetType("Waylith.Diagnostics.CrashReporter"), "AppendGpuCrashDiagnostics");

        static void Postfix(StringBuilder __0)
        {
            try
            {
                __0.AppendLine($"== AASB GPU {Build} {typeof(ABGpuTrace).Module.ModuleVersionId} ==");
                __0.AppendLine("Recent frames (band numbers are internal indices)");
                Append(__0, frames, Volatile.Read(ref frameIndex));
                __0.AppendLine("Resource and command history (CPU recording order, not GPU completion)");
                Append(__0, events, Volatile.Read(ref eventIndex));
            }
            catch (Exception) { /* Preserve the original engine report even if diagnostics fail. */ }
        }
    }

    internal static int Draws;

    [HarmonyPatch]
    static class Submission
    {
        static MethodBase TargetMethod() => AccessTools.DeclaredMethod(
            typeof(GpuCrashDiagnostics).Assembly.GetType("Waylith.Rendering.RenderThread"), "RetainSubmittedFrame");

        static void Postfix(int __0, RenderFrame __1)
        {
            if (ABStackedWaylith.Installed) Event($"submitted capture={__1.Timing.FrameNumber} slot={__0}");
        }
    }

    internal readonly struct Scope : IDisposable
    {
        readonly CommandBuffer command;
        readonly uint marker;
        readonly string previous;

        internal Scope(CommandBuffer cb, string label)
        {
            CloseGroup();
            command = cb;
            previous = stage;
            stage = label;
            marker = GpuCrashDiagnostics.BeginBreadcrumb(cb, "AASB " + label);
            Event($"record marker={marker} cb={cb.Handle.VkHandle:x} {label}");
        }

        public void Dispose()
        {
            CloseGroup();
            stage = previous;
            GpuCrashDiagnostics.EndBreadcrumb(command, marker);
        }
    }

    // Waylith keeps 4096 markers for all frames in flight. On dense frames, consecutive draws
    // with the same shader share a marker. Mote and light draws always get their own.
    // The -GpuBreadcrumbsDetailed launch option gives a 65536-entry ring, enough to mark every draw.
    const int MaxSuspects = 400, GroupSize = 16, FullGroupSize = 64;
    // Fields so tests can force sharing in a small scene.
    static int MaxMarkers = 1200, SingleDrawLimit = 900;
    [ThreadStatic] static int remaining, suspects, each, drawIndex;
    [ThreadStatic] static DrawGroup open;
    static int badDraws;

    internal static void StartFrame(int draws)
    {
        remaining = GpuCrashDiagnostics.DetailedBreadcrumbs ? int.MaxValue : MaxMarkers;
        suspects = GpuCrashDiagnostics.DetailedBreadcrumbs ? int.MaxValue : MaxSuspects;
        each = GpuCrashDiagnostics.DetailedBreadcrumbs || draws <= SingleDrawLimit ? 1 : GroupSize;
        drawIndex = 0;
    }

    internal const string LightShader = "LightOverlay";

    static bool Suspect(string shader) => shader == LightShader || shader == "Mote" || shader == "MoteGlow";

    /// <summary>Values copied when the draw is recorded, formatted only for a crash report.</summary>
    sealed class DrawInfo
    {
        internal int index, meshId, indexCount, firstIndex, baseVertex;
        internal string material, shader, mesh;
        internal DrawSortKey key;
        internal ulong pipeline, indexBuffer;
        internal uint indexBytes;
        internal VkIndexType indexType;
        internal ulong[] vertexBuffers;
        internal uint[] vertexBytes;
        internal bool instanced, overrides;

        internal DrawInfo(FinalDrawItem draw, int index)
        {
            this.index = index;
            var geometry = draw.Mesh;
            material = draw.Binding.DebugName;
            shader = draw.Binding.Shader.Name;
            mesh = geometry.DebugName;
            meshId = geometry.MeshId;
            indexCount = geometry.IndexCount;
            firstIndex = geometry.FirstIndex;
            baseVertex = geometry.BaseVertex;
            indexType = geometry.IndexType;
            key = draw.SortKey;
            instanced = draw.Instancing != null;
            overrides = draw.HasOverride;
            indexBuffer = Handle(geometry.IndexBuffer);
            indexBytes = geometry.IndexStream?.SizeBytes ?? 0;
            var streams = geometry.VertexStreams;
            vertexBuffers = new ulong[streams.Length];
            vertexBytes = new uint[streams.Length];
            for (int i = 0; i < streams.Length; i++)
            {
                vertexBuffers[i] = Handle(streams[i].Buffer);
                vertexBytes[i] = streams[i].SizeBytes;
            }
        }

        /// <summary>Null when every buffer exists and the index range fits.</summary>
        internal string Problem()
        {
            if (indexCount <= 0) return null; // Waylith skips it.
            if (indexBuffer == 0) return "no index buffer";
            long size = indexType == VkIndexType.UInt32 ? 4 : 2;
            if (firstIndex < 0 || (firstIndex + (long)indexCount) * size > indexBytes) return "index range past buffer";
            foreach (ulong buffer in vertexBuffers)
                if (buffer == 0) return "no vertex buffer";
            return null;
        }

        public override string ToString()
        {
            var text = new StringBuilder($"draw={index} mat={material} shader={shader} mesh={mesh}#{meshId} key={key} pipe={pipeline:x} ib={indexBuffer:x}/{indexBytes}B {indexType} first={firstIndex} count={indexCount} base={baseVertex} vb=");
            for (int i = 0; i < vertexBuffers.Length; i++)
                text.Append(i == 0 ? "" : ",").Append($"{vertexBuffers[i]:x}/{vertexBytes[i]}B");
            if (instanced) text.Append(" instanced");
            if (overrides) text.Append(" overrides");
            return text.ToString();
        }
    }

    static ulong Handle(VkBuffer buffer) => (ulong)buffer.VkHandle;

    sealed class DrawGroup
    {
        internal string stage;
        internal CommandBuffer command;
        internal uint marker;
        internal DrawInfo first, last;
        internal int count;
        internal bool suspect;
    }

    static readonly Func<object, object, string> describe = (value, _) =>
    {
        var group = (DrawGroup)value;
        var first = group.first;
        var last = group.last;
        return group.count <= 1 ? $"AASB {group.stage} {first}"
            : $"AASB {group.stage} draws={first.index}-{last.index} FIRST {first} LAST {last}";
    };

    static void CloseGroup()
    {
        var group = open;
        open = null;
        if (group != null) GpuCrashDiagnostics.EndBreadcrumb(group.command, group.marker);
    }

    [HarmonyPatch]
    static class Draw
    {
        // Private in Waylith. If a game update renames it, labels show pipe=0.
        static readonly AccessTools.FieldRef<FinalDrawItem, VkPipeline> pipeline =
            AccessTools.Field(typeof(FinalDrawItem), "cachedPipeline")?.FieldType == typeof(VkPipeline)
                ? AccessTools.FieldRefAccess<FinalDrawItem, VkPipeline>("cachedPipeline") : null;

        static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var m in AccessTools.GetDeclaredMethods(typeof(MeshBatchRenderer)))
                if ((m.Name == "DrawBatch" || m.Name == "DrawBatchInstanced") &&
                    m.GetParameters() is [_, _, _, { ParameterType: var draw }, { ParameterType: var last }] &&
                    draw == typeof(FinalDrawItem) && last == typeof(string))
                    yield return m;
        }

        static void Prefix(in FrameContext __0, FinalDrawItem __3, out DrawInfo __state)
        {
            __state = null;
            if (stage == null || !DrawMarkers) return;
            var info = __state = new DrawInfo(__3, ++drawIndex);
            Draws++;

            string problem = info.Problem();
            if (problem != null && Interlocked.Increment(ref badDraws) <= 200)
                Event($"BAD DRAW {problem}: {stage} {info}");

            bool suspect = Suspect(info.shader) && suspects > 0;
            var group = open;
            bool share = group != null && !suspect && !group.suspect &&
                (remaining > 0 ? group.count < each && group.last.shader == info.shader : group.count < FullGroupSize);
            if (share)
            {
                group.last = info;
                group.count++;
                return;
            }
            CloseGroup();
            if (suspect) suspects--;
            else if (remaining > 0) remaining--;
            group = new DrawGroup { stage = stage, command = __0.CommandBuffer, first = info, last = info, count = 1, suspect = suspect };
            group.marker = GpuCrashDiagnostics.BeginBreadcrumb(__0.CommandBuffer, group, null, describe);
            open = group;
        }

        // Waylith resolves the pipeline inside the call.
        static void Postfix(FinalDrawItem __3, DrawInfo __state)
        {
            if (__state == null) return;
            if (pipeline != null) __state.pipeline = (ulong)pipeline(__3).VkHandle;
            if (open != null && (open.suspect || (each == 1 && remaining > 0))) CloseGroup();
        }
    }

    /// <summary>Drops flecks standing on floors below the viewed one, before they join a batch.</summary>
    [HarmonyPatch]
    static class LowerFlecks
    {
        static volatile Map drawing;
        static int viewed;

        [HarmonyPatch(typeof(FleckManager), nameof(FleckManager.FleckManagerDraw))]
        [HarmonyPrefix]
        static void Begin(FleckManager __instance)
        {
            Map map = __instance.parent;
            if (!NoFlecks || map == null || ABBands.BandCount(map) < 2) return;
            viewed = ABBandView.CurrentBand(map);
            drawing = map;
        }

        [HarmonyPatch(typeof(FleckManager), nameof(FleckManager.FleckManagerDraw))]
        [HarmonyFinalizer]
        static void End() => drawing = null;

        static bool Keep(UnityEngine.Matrix4x4 matrix)
        {
            Map map = drawing;
            if (map == null) return true;
            var cell = new IntVec3(UnityEngine.Mathf.FloorToInt(matrix.m03), 0, UnityEngine.Mathf.FloorToInt(matrix.m23));
            if (ABBands.BandOf(map, cell) >= viewed) return true;
            Interlocked.Increment(ref FlecksSkipped);
            return false;
        }

        [HarmonyPatch(typeof(DrawBatch), nameof(DrawBatch.DrawMesh), typeof(UnityEngine.Mesh), typeof(UnityEngine.Matrix4x4),
            typeof(UnityEngine.Material), typeof(int), typeof(UnityEngine.Color?), typeof(bool), typeof(DrawBatchPropertyBlock))]
        [HarmonyPrefix]
        static bool Coloured(DrawBatch __instance, UnityEngine.Matrix4x4 matrix, DrawBatchPropertyBlock propertyBlock)
        {
            if (Keep(matrix)) return true;
            if (propertyBlock != null)
            {
                // Flush would otherwise report the block as leaked.
                propertyBlock.Clear();
                __instance.ReturnPropertyBlock(propertyBlock);
            }
            return false;
        }

        [HarmonyPatch(typeof(DrawBatch), nameof(DrawBatch.DrawMesh), typeof(UnityEngine.Mesh), typeof(UnityEngine.Matrix4x4),
            typeof(UnityEngine.Material), typeof(int), typeof(bool))]
        [HarmonyPrefix]
        static bool Plain(UnityEngine.Matrix4x4 matrix) => Keep(matrix);
    }

    internal static int FlecksSkipped;
}

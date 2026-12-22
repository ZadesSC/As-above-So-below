using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
    internal const string Build = "3.0.2-alpha.1 diag5";
    static readonly string[] frames = new string[120], events = new string[4096], frees = new string[1024];
    static int frameIndex, eventIndex, freeIndex;
    internal static bool NoWater, NoGrabs, NoDynamic, NoFlecks, NoEffects, NoLight, NoRedirect, Sync;
    /// <summary>Strip per-draw settings, skip draws that have them, submit lower floors on their own,
    /// and keep the host's blend states.</summary>
    internal static bool NoSettings, NoSettingsDraws, Separate, NormalBlend;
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

    static string Options() => $"render={ABMod.Settings?.RenderLowerFloors} cache={ABMod.Settings?.cacheLowerFloors} draws={DrawMarkers} skipWater={NoWater} skipCopies={NoGrabs} skipDynamic={NoDynamic} skipFlecks={NoFlecks} skipEffects={NoEffects} skipLight={NoLight} skipRedirect={NoRedirect} wait={Sync} stripSettings={NoSettings} skipSettings={NoSettingsDraws} separate={Separate} normalBlend={NormalBlend}";

    internal static void Capture(int frame, int count)
    {
        ReadAddresses();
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
                __0.AppendLine("Recently destroyed textures and mesh buffers");
                Append(__0, frees, Volatile.Read(ref freeIndex));
                AppendSettings(__0);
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

    static int capture;
    // The last frames' draws with their own settings. A list is complete once its frame is recorded.
    static readonly List<DrawInfo>[] settings = new List<DrawInfo>[4];

    internal static void StartFrame(int draws, int number)
    {
        capture = number;
        Volatile.Write(ref settings[(uint)number % settings.Length], new List<DrawInfo>());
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
        internal int capture, pipelineSince;
        internal ulong set;
        internal string source;
        internal SetWrite write;
        internal string[] textures;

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
            capture = ABGpuTrace.capture;
            if (overrides) textures = TextureNames(draw);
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
            text.Append($" pipeSince={pipelineSince}");
            if (pipelineSince == capture) text.Append("(first frame)");
            if (overrides || instanced)
            {
                text.Append($" set={set:x}/{source} {write?.ToString() ?? "contents unknown"}");
                if (textures != null) text.Append(" textures=").Append(string.Join(",", textures));
            }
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

            if (info.overrides) Volatile.Read(ref settings[(uint)capture % settings.Length])?.Add(info);
            current = info;
            bool suspect = (info.overrides || Suspect(info.shader)) && suspects > 0;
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
            current = null;
            if (__state == null) return;
            if (pipeline != null)
            {
                ulong handle = __state.pipeline = (ulong)pipeline(__3).VkHandle;
                if (!pipelines.TryGetValue(handle, out __state.pipelineSince))
                {
                    pipelines[handle] = __state.pipelineSince = capture;
                    Event($"new pipeline {__state}");
                }
            }
            if (open != null && (open.suspect || (each == 1 && remaining > 0))) CloseGroup();
        }
    }

    // Render thread only: the lower-floor draw being recorded, and what its sets were given.
    [ThreadStatic] static DrawInfo current;
    static readonly Dictionary<ulong, int> pipelines = new();
    static readonly Dictionary<ulong, SetWrite> writes = new();

    /// <summary>What Waylith wrote into a material descriptor set.</summary>
    sealed class SetWrite
    {
        internal int capture;
        internal ulong buffer;
        internal long offset, range;
        internal ulong[] views, samplers;
        internal VkImageLayout[] layouts;

        public override string ToString()
        {
            var text = new StringBuilder($"written={capture} ubo={buffer:x}+{offset}/{range}B views=");
            for (int i = 0; i < views.Length; i++)
                text.Append(i == 0 ? "" : ",").Append($"{views[i]:x}:{layouts[i]}:s{samplers[i]:x}");
            return text.ToString();
        }
    }

    static string[] TextureNames(FinalDrawItem draw)
    {
        var names = new List<string>();
        var resources = draw.Resources;
        foreach (var slot in draw.Binding.MaterialLayout.TextureSlots)
        {
            if (slot.Kind == MaterialTextureKind.Sampler) continue;
            var texture = resources[slot.ResourceSlot];
            var gpu = texture?.GpuResource;
            names.Add(texture == null ? "default" : $"{texture.Name}#{(ulong)(gpu?.Image.VkHandle ?? 0):x}:gen{texture.ResidencyGeneration}{(gpu?.IsDisposed == true ? ":DISPOSED" : "")}");
        }
        return names.ToArray();
    }

    [HarmonyPatch]
    static class SetWrites
    {
        static MethodBase TargetMethod() => AccessTools.DeclaredMethod(
            typeof(GpuCrashDiagnostics).Assembly.GetType("Waylith.Rendering.DescriptorSetWriter"), "WriteMaterialDescriptorSet");

        static void Prefix(VkDescriptorSet __1, in VkDescriptorBufferInfo __3, ReadOnlySpan<VkDescriptorImageInfo> __4)
        {
            if (current == null) return;
            var write = new SetWrite
            {
                capture = capture, buffer = Handle(__3.Buffer), offset = (long)__3.Offset, range = (long)__3.Range,
                views = new ulong[__4.Length], samplers = new ulong[__4.Length], layouts = new VkImageLayout[__4.Length],
            };
            for (int i = 0; i < __4.Length; i++)
            {
                write.views[i] = (ulong)__4[i].ImageView.VkHandle;
                write.samplers[i] = (ulong)__4[i].Sampler.VkHandle;
                write.layouts[i] = __4[i].ImageLayout;
            }
            if (writes.Count > 50000) writes.Clear();
            writes[(ulong)__1.VkHandle] = write;
        }
    }

    [HarmonyPatch]
    static class SetChoices
    {
        static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (string name in new[] { "GetOrCreatePerFrameMaterialSet", "GetOrCreateCachedMaterialSet", "GetOrCreateInstancedMaterialSet" })
                yield return AccessTools.DeclaredMethod(typeof(MeshBatchRenderer), name);
        }

        static void Postfix(MethodBase __originalMethod, VkDescriptorSet __result)
        {
            var draw = current;
            if (draw == null) return;
            draw.set = (ulong)__result.VkHandle;
            // A cached set can fall back to a per-frame one; keep the inner answer.
            draw.source ??= __originalMethod.Name switch
            {
                "GetOrCreatePerFrameMaterialSet" => "frame",
                "GetOrCreateCachedMaterialSet" => "cached",
                _ => "instanced",
            };
            writes.TryGetValue(draw.set, out draw.write);
        }
    }

    [HarmonyPatch(typeof(GpuTextureAllocation), nameof(GpuTextureAllocation.TryDetachForDisposal))]
    static class TextureFrees
    {
        static void Prefix(GpuTextureAllocation __instance)
        {
            // The shutdown after a crash frees everything and would push out the useful entries.
            if (!__instance.Image.IsNull() && GpuCrashDiagnostics.Report == null)
                Add(frees, ref freeIndex, $"texture {__instance.DebugLabel} image={(ulong)__instance.Image.VkHandle:x} view={(ulong)__instance.ImageView.VkHandle:x} capture={capture}");
        }
    }

    [HarmonyPatch(typeof(Waylith.Graphics.Meshes.GpuMeshBuffer), nameof(Waylith.Graphics.Meshes.GpuMeshBuffer.Release))]
    static class BufferFrees
    {
        static void Prefix(Waylith.Graphics.Meshes.GpuMeshBuffer __instance)
        {
            if (__instance.IsAllocated && GpuCrashDiagnostics.Report == null)
                Add(frees, ref freeIndex, $"mesh buffer {Handle(__instance.Buffer):x} {__instance.SizeBytes}B capture={capture}");
        }
    }

    /// <summary>The recent draws with their own settings, and the GPU addresses the driver
    /// reported for the buffers and images they use.</summary>
    static void AppendSettings(StringBuilder report)
    {
        var used = new HashSet<ulong>();
        report.AppendLine("Stacked draws with their own settings, last recorded frames");
        int last = capture;
        for (int number = Math.Max(0, last - settings.Length + 1); number <= last; number++)
        {
            var draws = Volatile.Read(ref settings[(uint)number % settings.Length])?.ToArray() ?? Array.Empty<DrawInfo>();
            report.AppendLine($"capture={number} draws={draws.Length}");
            for (int i = 0; i < draws.Length; i++)
            {
                if (i < 400) report.AppendLine("  " + draws[i]);
                if (draws[i].write == null) continue;
                used.Add(draws[i].write.buffer);
                foreach (string texture in draws[i].textures ?? Array.Empty<string>())
                    if (texture.Split('#')[^1].Split(':') is [var hex, _, ..] &&
                        ulong.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out ulong image)) used.Add(image);
            }
        }
        report.AppendLine("GPU addresses of the buffers and images they use (driver address reports)");
        ReadAddresses();
        lock (addresses)
        {
            int found = 0;
            foreach (ulong handle in used)
            {
                if (!addresses.TryGetValue(handle, out var a)) continue;
                found++;
                report.AppendLine($"  {(a.Unbind != 0 ? "UNBOUND" : "bound")} {Age(a):0.000}s ago {a.Type} {handle:x} [{a.Base:x} +{a.Size:x}]");
            }
            report.AppendLine($"  found {found} of {used.Count} handles; {addresses.Count} known, {addressesMissed} reports missed");
            report.AppendLine("Latest unbinds");
            foreach (var a in unbinds) report.AppendLine($"  {Age(a):0.000}s ago {a.Type} {(ulong)a.Handle:x} [{a.Base:x} +{a.Size:x}]");
        }
    }

    static double Age(in Address a) => System.Diagnostics.Stopwatch.GetElapsedTime(a.Ticks).TotalSeconds;

    /// <summary>Same layout as Waylith's private GpuCrashDiagnostics.BindingEvent.</summary>
    struct Address
    {
        public ulong Base, Size;
        public nint Handle;
        public VkObjectType Type;
        public byte Unbind;
        public long Ticks;
    }

    // Waylith keeps the last 32768 address reports, and a busy map uses those up in seconds.
    // Copy new ones each frame so long-lived buffers stay known.
    static readonly Dictionary<ulong, Address> addresses = new();
    static readonly Queue<Address> unbinds = new();
    static readonly Array bindings = AccessTools.Field(typeof(GpuCrashDiagnostics), "Bindings")?.GetValue(null) as Array;
    static readonly AccessTools.FieldRef<long> nextBinding = AccessTools.Field(typeof(GpuCrashDiagnostics), "_nextBinding")?.FieldType == typeof(long)
        ? AccessTools.StaticFieldRefAccess<long>(AccessTools.Field(typeof(GpuCrashDiagnostics), "_nextBinding")) : null;
    static readonly bool addressesReadable = bindings != null && nextBinding != null &&
        (int)typeof(Unsafe).GetMethod("SizeOf").MakeGenericMethod(bindings.GetType().GetElementType()).Invoke(null, null) == Unsafe.SizeOf<Address>();
    static long addressesRead, addressesMissed;

    static void ReadAddresses()
    {
        if (!addressesReadable) return;
        lock (addresses)
        {
            long end = Volatile.Read(ref nextBinding());
            long start = Math.Max(addressesRead, end - bindings.Length);
            addressesMissed += start - addressesRead;
            ref Address first = ref Unsafe.As<byte, Address>(ref MemoryMarshal.GetArrayDataReference(bindings));
            for (long n = start + 1; n <= end; n++)
            {
                Address a = Unsafe.Add(ref first, (int)(n % bindings.Length));
                if (a.Type != VkObjectType.Buffer && a.Type != VkObjectType.Image) continue;
                addresses[(ulong)a.Handle] = a;
                if (a.Unbind == 0) continue;
                if (unbinds.Count == 200) unbinds.Dequeue();
                unbinds.Enqueue(a);
            }
            addressesRead = end;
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

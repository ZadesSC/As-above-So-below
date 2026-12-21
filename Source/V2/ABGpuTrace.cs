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
    internal const string Build = "3.0.2-alpha.1";
    static readonly string[] frames = new string[120], events = new string[4096];
    static int frameIndex, eventIndex;
    internal static bool NoWater, NoGrabs, NoDynamic, NoRedirect, Sync;
    internal static bool DrawMarkers = true;
    [ThreadStatic] static int remaining;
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

    static string Options() => $"render={ABMod.Settings?.RenderLowerFloors} cache={ABMod.Settings?.cacheLowerFloors} draws={DrawMarkers} skipWater={NoWater} skipCopies={NoGrabs} skipDynamic={NoDynamic} skipRedirect={NoRedirect} wait={Sync}";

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

    internal static void StartFrame() => remaining = 900;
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
            command = cb;
            previous = stage;
            stage = label;
            marker = GpuCrashDiagnostics.BeginBreadcrumb(cb, "AASB " + label);
            Event($"record marker={marker} cb={cb.Handle.VkHandle:x} {label}");
        }

        public void Dispose()
        {
            stage = previous;
            GpuCrashDiagnostics.EndBreadcrumb(command, marker);
        }
    }

    // Limit draws so one dense map cannot evict all pass markers in Waylith's 4096-entry ring.
    [HarmonyPatch]
    static class Draw
    {
        static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var m in AccessTools.GetDeclaredMethods(typeof(MeshBatchRenderer)))
                if ((m.Name == "DrawBatch" || m.Name == "DrawBatchInstanced") &&
                    m.GetParameters() is [_, _, _, { ParameterType: var draw }, { ParameterType: var last }] &&
                    draw == typeof(FinalDrawItem) && last == typeof(string))
                    yield return m;
        }

        static void Prefix(in FrameContext __0, FinalDrawItem __3, out uint __state)
        {
            __state = 0;
            if (stage == null || !DrawMarkers || GpuCrashDiagnostics.DetailedBreadcrumbs || remaining <= 0) return;
            remaining--;
            Draws++;
            __state = GpuCrashDiagnostics.BeginBreadcrumb(__0.CommandBuffer,
                $"AASB {stage} draw={900-remaining} mat={__3.Binding.DebugName} shader={__3.Binding.Shader.Name} mesh={__3.Mesh.DebugName} key={__3.SortKey}");
        }

        static void Postfix(in FrameContext __0, uint __state)
        {
            if (__state != 0) GpuCrashDiagnostics.EndBreadcrumb(__0.CommandBuffer, __state);
        }
    }
}

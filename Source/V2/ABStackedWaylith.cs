using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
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
    /// <summary>Spike: the lower floors' passes recorded by the mod instead of Waylith's
    /// per-camera capture. Mechanism 2 records them on the render thread into the main frame's
    /// command buffer, ahead of the map pass, with no extra submit. Mechanism 3 records them on
    /// the main thread into one command buffer with one submit, and waits for it only before
    /// the next frame's recording. Both build each floor's draw list in one walk of the frame's
    /// draw commands.</summary>
    public static class ABStackedWaylith
    {
        /// <summary>One lower floor to draw this frame.</summary>
        public sealed class Request
        {
            public UnityEngine.Camera cam;
            public UnityEngine.RenderTexture rt;
            public UnityEngine.Color clear;
            // World x and z limits of what the floor needs drawn.
            public float minX, maxX, minZ, maxZ;
            // The part of the target to draw, in 0..1 from the left and from the bottom.
            public float u0, v0, u1, v1;
        }

        public static readonly List<Request> Requests = new List<Request>();
        public static int RequestFrame = -1;

        /// <summary>Leave draws out of a floor's list when their bounds miss its area.</summary>
        public static bool BandFilter = true;

        // Probe counters (ticks).
        public static long CaptureTicks, RecordTicks, SubmitTicks, WaitTicks;
        public static int Commands, Made, Items, PassCount;
        public static string LastError;

        private static Feature feature;
        private static bool failed;

        public static bool Ensure()
        {
            if (feature != null)
            {
                return true;
            }
            if (failed)
            {
                return false;
            }
            try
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
                feature = new Feature(app.GraphicsDevice, app.RenderContext, baker);
                // Ahead of the map feature, so the images exist before the map pass samples them.
                fr.InsertFeature(at, feature);
                Feature made = feature;
                app.BeforeGraphicsShutdown += _ => made.Shutdown();
                return true;
            }
            catch (Exception e)
            {
                failed = true;
                LastError = e.ToString();
                Log.Error("[AASB] stacked rendering: no Waylith feature: " + e);
                return false;
            }
        }

        private sealed class FloorPass
        {
            public List<FinalDrawItem> items;
            public CameraView view;
            public VkRenderPass clearPass;
            public VkFramebuffer framebuffer;
            public IRenderContext offscreen;
            public int width, height;
            public VkRect2D area;
            public UnityEngine.Color clear;
        }

        private sealed class Payload : IDisposable
        {
            public readonly List<FloorPass> floors = new List<FloorPass>();
            public readonly List<FinalDrawItem> rented = new List<FinalDrawItem>();
            public Vector3 sun;
            public int frameNumber;
            private int disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) != 0)
                {
                    return;
                }
                for (int i = 0; i < rented.Count; i++)
                {
                    FinalDrawItem.Return(rented[i]);
                }
                rented.Clear();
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
                    owner.RecordFloors(ctx.CommandBuffer, ctx.Resources, p, owner.threadRenderers);
                    Interlocked.Add(ref RecordTicks, Stopwatch.GetTimestamp() - start);
                }
            }

            public void OnRenderTargetRebuilt(IRenderTarget target)
            {
                owner.Rebuilt(target);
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

            // One renderer per floor and per recording thread: a renderer's per-frame buffers
            // belong to one pass a frame.
            public readonly List<MeshBatchRenderer> threadRenderers = new List<MeshBatchRenderer>();
            private readonly List<MeshBatchRenderer> mainRenderers = new List<MeshBatchRenderer>();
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
            private readonly Dictionary<object, IRenderContext> offscreen = new Dictionary<object, IRenderContext>();

            // Mechanism 3: the mod's own command buffer and fence.
            private VkCommandPool pool;
            private CommandBuffer cmd;
            private VkFence fence;
            private bool haveCmd, pending;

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
            }

            /// <summary>Frees the renderers and the command pool before the engine tears the
            /// graphics device down.</summary>
            public void Shutdown()
            {
                gd.WaitIdleAndRun(() =>
                {
                    foreach (MeshBatchRenderer r in threadRenderers) r.Dispose();
                    foreach (MeshBatchRenderer r in mainRenderers) r.Dispose();
                    threadRenderers.Clear();
                    mainRenderers.Clear();
                    DeviceEx device = gd.Device;
                    if (haveCmd)
                    {
                        device.DestroyFence(fence, device.VkAllocator);
                        device.DestroyCommandPool(pool, device.VkAllocator);
                        haveCmd = false;
                    }
                });
            }

            public void Rebuilt(IRenderTarget target)
            {
                if (target is IRenderContext context)
                {
                    foreach (MeshBatchRenderer r in threadRenderers) r.OnRenderContextRebuilt(context);
                    foreach (MeshBatchRenderer r in mainRenderers) r.OnRenderContextRebuilt(context);
                }
            }

            public object CaptureFrame(in FrameTiming timing)
            {
                active = false;
                int mech = ABStacked.Mechanism;
                if ((mech != 2 && mech != 3) || Requests.Count == 0 || RequestFrame != UnityEngine.Time.frameCount)
                {
                    return null;
                }
                long start = Stopwatch.GetTimestamp();
                Payload p = null;
                try
                {
                    p = Build(timing.FrameNumber);
                    if (p == null || p.floors.Count == 0)
                    {
                        p?.Dispose();
                        return null;
                    }
                    // Enough renderers before either thread records.
                    List<MeshBatchRenderer> list = mech == 2 ? threadRenderers : mainRenderers;
                    while (list.Count < p.floors.Count)
                    {
                        list.Add(new MeshBatchRenderer(gd, rc));
                    }
                    if (mech == 3)
                    {
                        CaptureTicks += Stopwatch.GetTimestamp() - start;
                        SubmitOnMainThread(p);
                        p.Dispose();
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

            private Payload Build(int frameNumber)
            {
                MeshDrawSubmissionSnapshot snap = MeshDrawSubmission.CaptureFlushedSnapshot(gd);
                DrawItemFactory maker = MeshDrawSubmission.DrawItemMaker;
                if (maker == null)
                {
                    return null;
                }
                var p = new Payload { frameNumber = ++frameCounter };
                p.sun = Vector3.UnitY;
                if (UnityEngine.Shader.TryGetGlobalVector(ShaderPropertyIDs.MapSunLightDirection, out UnityEngine.Vector4 s))
                {
                    p.sun = new Vector3(s.x, s.y, s.z);
                }
                int n = Requests.Count;
                for (int i = 0; i < n; i++)
                {
                    Request q = Requests[i];
                    object res = getTarget.Invoke(baker, new object[] { q.rt });
                    if (res == null)
                    {
                        return p;
                    }
                    var f = new FloorPass
                    {
                        items = new List<FinalDrawItem>(256),
                        view = CameraViewFactory.GetView(q.cam),
                        clearPass = (VkRenderPass)tClearPass.GetValue(res),
                        framebuffer = (VkFramebuffer)tFramebuffer.GetValue(res),
                        width = (int)tWidth.GetValue(res),
                        height = (int)tHeight.GetValue(res),
                        clear = q.clear,
                    };
                    if (!offscreen.TryGetValue(res, out f.offscreen))
                    {
                        f.offscreen = (IRenderContext)Activator.CreateInstance(offscreenType, rc, f.clearPass,
                            new VkExtent2D { Width = f.width, Height = f.height });
                        offscreen[res] = f.offscreen;
                    }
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

                MeshDrawCommand[] commands = snap.Commands;
                int count = snap.CommandCount;
                // The floors' cameras all look straight down from one height, so one depth
                // order serves every floor.
                orderArgs[0] = commands;
                orderArgs[1] = count;
                orderArgs[2] = p.floors[0].view.View;
                orderCompute.Invoke(order, orderArgs);
                ushort[] ranks = (ushort[])orderRanks.GetValue(order);
                string keywords = UnityEngine.Shader.GlobalKeywordKey;
                int mask = ~((1 << ABStacked.WeatherLayer) | ABStacked.SkyLayers);
                byte water = RenderPassIds.WaterDepth;
                bool filter = BandFilter;
                int made = 0;
                for (int i = 0; i < count; i++)
                {
                    ref MeshDrawCommand c = ref commands[i];
                    if (c.PassId == water || ((1 << c.Layer) & mask) == 0)
                    {
                        continue;
                    }
                    bool bounded = false;
                    float minX = 0f, maxX = 0f, minZ = 0f, maxZ = 0f;
                    if (filter && c.Instancing == null)
                    {
                        bounded = WorldXZ(in c, out minX, out maxX, out minZ, out maxZ);
                    }
                    for (int k = 0; k < n; k++)
                    {
                        Request q = Requests[k];
                        if (bounded && (maxZ < q.minZ || minZ > q.maxZ || maxX < q.minX || minX > q.maxX))
                        {
                            continue;
                        }
                        FinalDrawItem item = maker.TryMake(in c, snap.PropertyArena, keywords, i, null, ranks[i]);
                        if (item != null)
                        {
                            made++;
                            p.floors[k].items.Add(item);
                            p.rented.Add(item);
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
                                p.floors[f].items.Add(d);
                            }
                        }
                    }
                }
                int items = 0;
                for (int k = 0; k < n; k++)
                {
                    p.floors[k].items.Sort(DrawSortKeyComparer.Instance);
                    items += p.floors[k].items.Count;
                }
                Commands = count;
                Made = made;
                Items = items;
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

            /// <summary>Records every floor's pass, deepest first. Each pass leaves its image
            /// ready to sample, so the next pass, and the map pass, can read it.</summary>
            public unsafe void RecordFloors(CommandBuffer cb, FrameResources resources, Payload p, List<MeshBatchRenderer> renderers)
            {
                for (int i = 0; i < p.floors.Count && i < renderers.Count; i++)
                {
                    FloorPass f = p.floors[i];
                    if (f.area.Extent.Width == 0 || f.area.Extent.Height == 0)
                    {
                        continue;
                    }
                    FrameContext fc = new FrameContext(f.offscreen, resources, cb);
                    MeshBatchRenderer r = renderers[i];
                    r.BeginFrame(in fc, p.frameNumber);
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
                    r.RecordBatch(in fc, f.items, f.view, p.sun);
                    cb.EndRenderPass();
                }
            }

            private void SubmitOnMainThread(Payload p)
            {
                DeviceEx device = gd.Device;
                if (!haveCmd)
                {
                    VkCommandPoolCreateInfo info = new VkCommandPoolCreateInfo
                    {
                        QueueFamilyIndex = gd.GraphicsFamilyIndex,
                        Flags = VkCommandPoolCreateFlags.ResetCommandBufferBit,
                    };
                    pool = device.CreateCommandPool(in info, device.VkAllocator);
                    cmd = device.AllocateCommandBuffer(new VkCommandBufferAllocateInfo
                    {
                        CommandPool = pool,
                        Level = VkCommandBufferLevel.Primary,
                    });
                    fence = device.CreateFence(new VkFenceCreateInfo(), device.VkAllocator);
                    haveCmd = true;
                }
                long t0 = Stopwatch.GetTimestamp();
                if (pending)
                {
                    // Last frame's passes: normally long finished.
                    device.WaitForFence(fence, -1);
                    pending = false;
                }
                long t1 = Stopwatch.GetTimestamp();
                WaitTicks += t1 - t0;
                GpuTextureService.FlushPendingTextureCommands();
                gd.MeshUploads.DrainPendingUploads();
                cmd.Begin(VkCommandBufferUsageFlags.OneTimeSubmitBit);
                FrameResources[] all = rc.FrameResources;
                int index = rc.FrameIndex;
                FrameResources resources = (uint)index < (uint)all.Length ? all[index] : all[0];
                RecordFloors(cmd, resources, p, mainRenderers);
                cmd.End();
                long t2 = Stopwatch.GetTimestamp();
                Interlocked.Add(ref RecordTicks, t2 - t1);
                device.ResetFences(new ReadOnlySpan<VkFence>(fence));
                CommandBuffer reference = cmd;
                gd.SubmitGraphics(default, default, new Span<CommandBuffer>(ref reference), default, fence);
                pending = true;
                SubmitTicks += Stopwatch.GetTimestamp() - t2;
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using UnityStubs.Rendering;
using Verse;
using Waylith.Graphics.Meshes;
using Waylith.Rendering;

namespace AsAboveSoBelow
{
    /// <summary>
    /// Kept section items: a lower floor's section layers that draw only their own finished
    /// submeshes (MapDrawLayer.DrawLayer, SectionLayer_Things' with its debug and cutscene
    /// conditions off, or SectionLayer_ABOverhang's) are not drawn again while nothing about
    /// them changes. Their draw items are made once and handed to each frame's pass as persistent draws. Every other layer is
    /// drawn live, as are sections that don't fit the ordering below.
    ///
    /// A section's kept items are remade when the section regenerates (any of Section's
    /// regenerate paths, including TryUpdate), when a kept layer's visibility, submesh list,
    /// submesh mesh, material, render layer or drawn state changes, when a mesh's GPU buffers
    /// change, and when a material's binding changes. A material's own changes (a colour, a
    /// texture) reach kept items through its shared binding, which is refreshed once a frame
    /// as a draw would. All of them are dropped on a map change, a screen resize, a render
    /// target rebuild, a settings save, rendering going off, a game start or load, and graphics
    /// shutdown. Those checks and the sweep of unused entries also run on frames that draw no
    /// lower floor, so nothing from a map is held once it is no longer current.
    ///
    /// Anything else a kept item was made from (its queue, its depth rank, its pass) is not
    /// checked. Instead no kept or live-only section is drawn from a recording older than the
    /// refresh period (the lowerFloorRefreshSeconds setting): sections in view come due spread
    /// over the period, and one coming back into view after longer is recorded again as it
    /// comes back. After the period changes, each section comes due within the new period.
    ///
    /// Order: every draw of a floor gets a queue order that puts it where 1a's per-frame
    /// order put it. Sections get a fixed slice of the order space by their place in the
    /// band, and inside a slice every layer has its own range, so a kept item keeps its place
    /// between live items without being remade.
    /// </summary>
    public static partial class ABStackedWaylith
    {
        /// <summary>Keep section items across frames. Off draws every layer every frame, as 1a
        /// did (measurements compare the two).</summary>
        public static bool Keep = true;

        // Counters for tests and measurements.
        public static int KeptEntries, KeptItems, KeptUsed, KeptSetsAlive, KeptSections, LiveSections;
        public static long KeptRecords, KeptRemakes, KeptDrops, KeptOverflows, KeptReturned;

        /// <summary>Records started by the rotating refresh (State.Refresh).</summary>
        public static long KeptRefreshes;
        public static string KeepOff = "";
        public static long KeepCheckTicks, KeptLiveLayerTicks, KeepValidateTicks;

        /// <summary>Materials with a shared binding probe (see State.probes).</summary>
        public static int KeptProbes;

        /// <summary>Game start or load drops taken on the main thread, and the threads that asked
        /// for the last one and took it (for tests).</summary>
        public static long KeptResets;
        public static int ResetAskThread, ResetTakeThread;

        /// <summary>For tests: the layer types a kept section still draws live, with how many
        /// draws each gave when the section was recorded.</summary>
        public static readonly Dictionary<string, int> LiveLayerDraws = new Dictionary<string, int>();

        /// <summary>Whether this frame keeps items. Set once per frame before the floors draw.</summary>
        internal static bool KeepNow;

        /// <summary>Main thread, before the floors draw: decides whether this frame keeps
        /// items, and drops what is kept when something everything depends on changed.</summary>
        internal static void BeginFrame(Map map)
        {
            KeepNow = false;
            if (installed)
            {
                KeepNow = State.BeginKeepFrame(map);
            }
        }

        /// <summary>Draws one section for a lower floor's pass: kept, recorded, or live.
        /// <paramref name="index"/> is the section's place among <paramref name="count"/>
        /// section places of the band.</summary>
        internal static void DrawSection(Section section, int band, int index, int count, bool whole, CellRect view)
        {
            if (!installed)
            {
                DrawLive(section, band, whole, view);
                return;
            }
            State.DrawSection(section, band, index, count, whole, view);
        }

        /// <summary>The floor's dynamic things follow.</summary>
        internal static void BeginDynamic(int band)
        {
            if (installed)
            {
                State.Mark(band, MarkKind.Dynamic, null, 0, 0, 0);
            }
        }

        internal static void DrawLive(Section section, int band, bool whole, CellRect view)
        {
            if (whole)
            {
                section.DrawSection();
            }
            else
            {
                section.DrawDynamicSections(view);
                DrawPrintedShadows(section, band);
            }
        }

        private static class SectionFields
        {
            internal static readonly AccessTools.FieldRef<Section, List<SectionLayer>> Layers =
                AccessTools.FieldRefAccess<Section, List<SectionLayer>>("layers");
        }

        /// <summary>The sun shadows of printed things, such as trees. They are part of the things'
        /// layer, not of a dynamic one. Vanilla draws that layer only for sections on camera.</summary>
        private static void DrawPrintedShadows(Section section, int band)
        {
            if (!DebugViewSettings.drawThingsPrinted || !ABStackedCull.CameraRect(band).ExpandedBy(1).Overlaps(section.Bounds))
            {
                return;
            }
            List<SectionLayer> layers = SectionFields.Layers(section);
            for (int i = 0; i < layers.Count; i++)
            {
                if (!(layers[i] is SectionLayer_Things things) || !things.Visible)
                {
                    continue;
                }
                List<LayerSubMesh> subs = things.subMeshes;
                for (int k = 0; k < subs.Count; k++)
                {
                    LayerSubMesh sub = subs[k];
                    if (sub.finalized && !sub.disabled && sub.material == MatBases.SunShadowFade)
                    {
                        UnityEngine.Graphics.DrawMesh(sub.mesh, UnityEngine.Matrix4x4.identity, sub.material, sub.renderLayer);
                    }
                }
            }
        }

        /// <summary>Drops every kept item before the next frame's floors are drawn. Main
        /// thread. Deferred, so a frame already drawn keeps what it recorded.</summary>
        public static void DropKept(string why)
        {
            if (installed)
            {
                State.dropPending = why;
            }
        }

        /// <summary>Drops every kept item now. Only between a frame's capture and the next
        /// frame's floors, or with no floors drawn this frame.</summary>
        internal static void DropKeptNow(string why)
        {
            if (installed)
            {
                State.DropKept(why);
            }
        }

        /// <summary>Main thread, at the frame's capture: the drops and the sweep a frame that
        /// drew no lower floor would otherwise skip.</summary>
        internal static void Idle(Map map)
        {
            if (installed)
            {
                State.Idle(map);
            }
        }

        /// <summary>Game start or load. This runs in FinalizeInit, which is on the loading thread
        /// for an asynchronous load, so it only asks; the main thread drops at its next frame.</summary>
        [ABGameReset(0)]
        private static void ResetKept()
        {
            if (installed)
            {
                ResetAskThread = Environment.CurrentManagedThreadId;
                Interlocked.Exchange(ref State.resetRequested, 1);
            }
        }

        internal static void SectionChanged(Section section)
        {
            if (installed)
            {
                State.SectionChanged(section);
            }
        }

        // Queue order space (19 bits): what a pass draws before its sections (the floor
        // below's image), then the sections' slices, then dynamic things and the frame's
        // other draws.
        private const int PreCap = 16;
        private const int SectionStart = PreCap;
        private const int SectionSpace = 0x60000;
        private const int DynamicStart = SectionStart + SectionSpace;
        private const int MaxOrder = 0x7FFFF;

        /// <summary>Frames an entry may go unused before it is dropped.</summary>
        private const int UnusedFrames = 300;

        /// <summary>Frames a material's probe may go unused before it leaves the table. A kept
        /// set still holding it keeps using it; a new set makes a new one.</summary>
        private const int ProbeFrames = 120;

        /// <summary>Frames between looks for other mods' patches on the skipped draw path.</summary>
        private const int ForeignCheckFrames = 60;

        private enum MarkKind : byte
        {
            Pre,
            Live,
            Record,
            RecordLayer,
            Kept,
            KeptLayer,
            Dynamic,
        }

        /// <summary>Where a run of a floor's captured commands starts and what it is.</summary>
        private struct Mark
        {
            public int start;
            public MarkKind kind;
            public Entry entry;
            public int layer;
            public int baseOrder;
            public int cap;
        }

        /// <summary>What a kept layer looked like when its items were made. Its submeshes are
        /// <see cref="Entry.subs"/>[first, first + count).</summary>
        private sealed class LayerSig
        {
            public SectionLayer layer;
            public bool visible, things;
            public int first, count;
        }

        /// <summary>One submesh as the layer's draw call would read it.</summary>
        private struct SubSig
        {
            public LayerSubMesh sub;
            public UnityEngine.Mesh umesh;
            public UnityEngine.Material umat;
            public Mesh emesh;
            public Material emat;
            public int renderLayer;
            public bool drawn;
        }

        /// <summary>One section's kept state for one band.</summary>
        private sealed class Entry
        {
            public Section section;
            public int band, generation;
            public bool ready, dirty = true, liveOnly;
            public int lastFrame;
            /// <summary>Where in the refresh period this entry comes due, in [0, 1); the period
            /// its due time was set for; and the time it is next due (State.Refresh).</summary>
            public float phase, duePeriod;
            public double nextDue;
            public int layerCount;
            public bool[] candidate, kept;
            public string[] layerNames;
            public int[] offset, slot;
            public LayerSig[] sigs;
            public SubSig[] subs = new SubSig[64];
            public int subCount;
            public readonly List<MeshDrawCommand> cmds = new List<MeshDrawCommand>();
            public readonly List<int> orders = new List<int>();
            public KeptSet set;
        }

        /// <summary>A section's kept items. The entry holds one reference and each frame that
        /// draws them another, released when the frame retires; the items go back to the
        /// engine's pool when the last is released.</summary>
        private sealed class KeptSet
        {
            public FinalDrawItem[] items;
            public GpuMeshBuffer[] seenIndex;
            public Probe[] probes;
            private int refs = 1;

            public KeptSet(int n)
            {
                items = new FinalDrawItem[n];
                seenIndex = new GpuMeshBuffer[n];
                probes = new Probe[n];
                Interlocked.Increment(ref KeptSetsAlive);
            }

            public void AddRef()
            {
                Interlocked.Increment(ref refs);
            }

            public void Release()
            {
                if (Interlocked.Decrement(ref refs) != 0)
                {
                    return;
                }
                for (int i = 0; i < items.Length; i++)
                {
                    if (items[i] != null)
                    {
                        FinalDrawItem.Return(items[i]);
                        items[i] = null;
                        Interlocked.Increment(ref KeptReturned);
                    }
                }
                Interlocked.Decrement(ref KeptSetsAlive);
            }
        }

        /// <summary>A material's binding as the factory gave it this frame. The binding is shared
        /// and updated in place by any draw of the material.</summary>
        private sealed class Probe
        {
            public int frame = -1, lastUsed;
            public string keywords;
            public MaterialBinding binding;
        }

        private static partial class State
        {
            public static readonly List<Mark>[] marks = new List<Mark>[MaxFloors];
            private static readonly Dictionary<Section, Entry[]> entries = new Dictionary<Section, Entry[]>();
            private static readonly Dictionary<Material, Probe> probes = new Dictionary<Material, Probe>();
            private static readonly Dictionary<Type, bool> plainTypes = new Dictionary<Type, bool>();

            private static AccessTools.FieldRef<Section, List<SectionLayer>> layersRef;
            private static AccessTools.FieldRef<Section, bool> anyDirtyRef;
            private static Action<Section> regenerateDirty;
            private static bool reflectionTried, reflectionOk;

            private static Map keepMap;
            private static int screenW, screenH;
            private static string foreign;
            public static int rebuildRequested, resetRequested;
            public static string dropPending;
            private static readonly HashSet<string> warnedOff = new HashSet<string>();
            private static List<MethodBase> foreignTargets;
            /// <summary>Bumped by every drop; an entry from an older generation is no longer kept.</summary>
            public static int generation;
            private static int lastSweep, lastForeignCheck = -ForeignCheckFrames, lastKeepFrame = -1;

            private static bool Reflect()
            {
                if (!reflectionTried)
                {
                    reflectionTried = true;
                    try
                    {
                        layersRef = AccessTools.FieldRefAccess<Section, List<SectionLayer>>("layers");
                        anyDirtyRef = AccessTools.FieldRefAccess<Section, bool>("anyLayerDirty");
                        regenerateDirty = AccessTools.MethodDelegate<Action<Section>>(AccessTools.Method(typeof(Section), "RegenerateDirtyLayers"));
                        reflectionOk = layersRef != null && anyDirtyRef != null && regenerateDirty != null;
                    }
                    catch (Exception e)
                    {
                        Log.Warning(ABLog.Tag + " stacked rendering: section items can't be kept on this build, every layer is drawn each frame: " + e.Message);
                        reflectionOk = false;
                    }
                }
                return reflectionOk;
            }

            /// <summary>Another mod's patch on the draw path a kept layer skips.</summary>
            private static string ForeignPatches()
            {
                List<MethodBase> methods = foreignTargets ??= ForeignTargets();
                string ours = HarmonyBoot.Harmony.Id;
                for (int i = 0; i < methods.Count; i++)
                {
                    MethodBase m = methods[i];
                    Patches info = Harmony.GetPatchInfo(m);
                    if (info == null)
                    {
                        continue;
                    }
                    foreach (string owner in info.Owners)
                    {
                        if (owner != ours)
                        {
                            return owner + " on " + m.DeclaringType?.Name + "." + m.Name;
                        }
                    }
                }
                return null;
            }

            private static List<MethodBase> ForeignTargets()
            {
                var methods = new List<MethodBase>
                {
                    AccessTools.Method(typeof(Section), nameof(Section.DrawSection)),
                    AccessTools.Method(typeof(MapDrawLayer), nameof(MapDrawLayer.DrawLayer)),
                    AccessTools.Method(typeof(SectionLayer_Things), nameof(SectionLayer_Things.DrawLayer)),
                    AccessTools.Method(typeof(UnityEngine.Graphics), "Internal_DrawMesh"),
                    AccessTools.Method(typeof(UnityEngine.Graphics), "DrawMeshCore"),
                };
                // The four-argument DrawMesh a layer calls goes through the longer overloads.
                foreach (MethodInfo m in typeof(UnityEngine.Graphics).GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                {
                    if (m.Name == nameof(UnityEngine.Graphics.DrawMesh))
                    {
                        methods.Add(m);
                    }
                }
                foreach (MethodInfo m in typeof(MeshDrawSubmission).GetMethods(BindingFlags.Public | BindingFlags.Static))
                {
                    if (m.Name == nameof(MeshDrawSubmission.Enqueue))
                    {
                        methods.Add(m);
                    }
                }
                methods.RemoveAll(m => m == null);
                return methods;
            }

            /// <summary>The drops and the sweep, before any floor is drawn this frame (or with
            /// none drawn this frame).</summary>
            private static void Housekeep(Map map, int frame)
            {
                int w = UnityEngine.Screen.width, h = UnityEngine.Screen.height;
                if (Interlocked.Exchange(ref resetRequested, 0) != 0)
                {
                    Forget("game reset");
                    KeptResets++;
                    ResetTakeThread = Environment.CurrentManagedThreadId;
                }
                if (map != keepMap)
                {
                    DropKept("map");
                    keepMap = map;
                    lastForeignCheck = -ForeignCheckFrames;
                }
                if (frame - lastForeignCheck >= ForeignCheckFrames)
                {
                    // Another mod can patch at any time (a profiler, a setting); about once a
                    // second is soon enough.
                    lastForeignCheck = frame;
                    foreign = map == null ? null : ForeignPatches();
                }
                if (w != screenW || h != screenH)
                {
                    DropKept("resize");
                    screenW = w;
                    screenH = h;
                }
                if (Interlocked.Exchange(ref rebuildRequested, 0) != 0)
                {
                    DropKept("render target");
                }
                if (dropPending != null)
                {
                    DropKept(dropPending);
                    dropPending = null;
                }
                // Also on frames that draw no lower floor, so turning the setting off while none
                // is in view lets go of everything at once.
                ABSettings s = ABMod.Settings;
                if (s != null && !s.cacheLowerFloors)
                {
                    DropKept("off in settings");
                }
                if (frame - lastSweep >= 60)
                {
                    lastSweep = frame;
                    Sweep(frame);
                }
            }

            /// <summary>A frame that drew no lower floor can drop unused kept entries now.</summary>
            public static void Idle(Map map)
            {
                int frame = UnityEngine.Time.frameCount;
                if (lastKeepFrame == frame)
                {
                    return;
                }
                Housekeep(map, frame);
                KeptSections = 0;
                LiveSections = 0;
                KeptUsed = 0;
            }

            /// <summary>Drops everything and forgets the map (game start or load, shutdown). Main
            /// thread, with no frame's floors waiting for capture.</summary>
            public static void Forget(string why)
            {
                DropKept(why);
                dropPending = null;
                keepMap = null;
                foreign = null;
                lastForeignCheck = -ForeignCheckFrames;
            }

            public static bool BeginKeepFrame(Map map)
            {
                int frame = UnityEngine.Time.frameCount;
                lastKeepFrame = frame;
                Housekeep(map, frame);
                ABSettings s = ABMod.Settings;
                refreshPeriod = s == null ? ABSettings.DefaultRefreshSeconds : ABSettings.RefreshSeconds(s.lowerFloorRefreshSeconds);
                string off = !Keep ? "switched off"
                    : s != null && !s.cacheLowerFloors ? "off in settings"
                    : !Reflect() ? "section members missing"
                    : DebugViewSettings.drawSectionEdges ? "section edges shown"
                    : foreign != null ? "patched: " + foreign
                    : "";
                KeepOff = off;
                KeptSections = 0;
                LiveSections = 0;
                if (off.Length != 0)
                {
                    if (entries.Count > 0)
                    {
                        DropKept(off);
                    }
                    if (off.StartsWith("patched: ", StringComparison.Ordinal) && warnedOff.Add(foreign))
                    {
                        Log.Warning(ABLog.Tag + " stacked rendering: " + foreign + " is patched, so lower floors' section items are drawn again every frame instead of kept.");
                    }
                    return false;
                }
                return true;
            }

            /// <summary>Seconds in which every kept or live-only section is recorded again; 0 is
            /// never. Read from the settings each frame.</summary>
            private static float refreshPeriod;

            /// <summary>The first time after <paramref name="t"/> at which the entry's phase
            /// falls, at most one period later. Entries are spread over the period by their phase,
            /// so about the same number come due each frame.</summary>
            private static double NextDue(Entry e, double t)
            {
                return (Math.Floor(t / refreshPeriod + e.phase) + 1 - e.phase) * refreshPeriod;
            }

            /// <summary>An even spread of phases over a map's sections (golden-ratio steps on the
            /// section's index), different for each floor.</summary>
            private static float Phase(Section section, int band)
            {
                long index = (long)(section.botLeft.z / Section.Size) * 4096 + section.botLeft.x / Section.Size + band * 7919;
                double p = index * 0.6180339887498949;
                return (float)(p - Math.Floor(p));
            }

            /// <summary>Marks a kept or live-only entry for a fresh recording once it is due.
            /// Each refresh sets the next due time at most one period later, so a section is
            /// never drawn from a recording older than about one period, however the view moves;
            /// one that was out of view past its due time is recorded again as it comes back. This catches changes
            /// the checks don't follow (a material's queue, a mesh's bounds, a layer that can be
            /// kept again), at the cost of one recording per section per period.</summary>
            private static void Refresh(Entry e, double now)
            {
                if (refreshPeriod <= 0f)
                {
                    e.duePeriod = 0f;
                    return;
                }
                if (e.duePeriod != refreshPeriod)
                {
                    // The setting changed (or was never): due within the new period, spread by
                    // phase, instead of all at once.
                    e.duePeriod = refreshPeriod;
                    e.nextDue = NextDue(e, now);
                    return;
                }
                if (now < e.nextDue)
                {
                    return;
                }
                e.nextDue = NextDue(e, now);
                if ((e.ready || e.liveOnly) && !e.dirty)
                {
                    e.dirty = true;
                    KeptRefreshes++;
                }
            }

            private static readonly List<Section> sweepScratch = new List<Section>();

            private static void Sweep(int frame)
            {
                sweepScratch.Clear();
                foreach (KeyValuePair<Section, Entry[]> kv in entries)
                {
                    Entry[] arr = kv.Value;
                    bool any = false;
                    for (int i = 0; i < arr.Length; i++)
                    {
                        Entry e = arr[i];
                        if (e == null)
                        {
                            continue;
                        }
                        if (frame - e.lastFrame > UnusedFrames)
                        {
                            Release(e);
                            arr[i] = null;
                            KeptEntries--;
                        }
                        else
                        {
                            any = true;
                        }
                    }
                    if (!any)
                    {
                        sweepScratch.Add(kv.Key);
                    }
                }
                for (int i = 0; i < sweepScratch.Count; i++)
                {
                    entries.Remove(sweepScratch[i]);
                }
                sweepScratch.Clear();
                probeScratch.Clear();
                foreach (KeyValuePair<Material, Probe> kv in probes)
                {
                    if (frame - kv.Value.lastUsed > ProbeFrames)
                    {
                        probeScratch.Add(kv.Key);
                    }
                }
                for (int i = 0; i < probeScratch.Count; i++)
                {
                    probes.Remove(probeScratch[i]);
                }
                probeScratch.Clear();
                KeptProbes = probes.Count;
            }

            private static readonly List<Material> probeScratch = new List<Material>();

            private static void Release(Entry e)
            {
                if (e.set != null)
                {
                    KeptItems -= e.set.items.Length;
                    e.set.Release();
                    e.set = null;
                }
                e.ready = false;
            }

            public static void DropKept(string why)
            {
                if (entries.Count == 0 && probes.Count == 0)
                {
                    return;
                }
                foreach (KeyValuePair<Section, Entry[]> kv in entries)
                {
                    Entry[] arr = kv.Value;
                    for (int i = 0; i < arr.Length; i++)
                    {
                        if (arr[i] != null)
                        {
                            Release(arr[i]);
                        }
                    }
                }
                entries.Clear();
                probes.Clear();
                generation++;
                KeptEntries = 0;
                KeptItems = 0;
                KeptProbes = 0;
                KeptDrops++;
            }

            public static void SectionChanged(Section section)
            {
                if (entries.TryGetValue(section, out Entry[] arr))
                {
                    for (int i = 0; i < arr.Length; i++)
                    {
                        if (arr[i] != null)
                        {
                            arr[i].dirty = true;
                        }
                    }
                }
            }

            public static void Mark(int band, MarkKind kind, Entry entry, int layer, int baseOrder, int cap)
            {
                marks[band].Add(new Mark
                {
                    start = lists[band].Count,
                    kind = kind,
                    entry = entry,
                    layer = layer,
                    baseOrder = baseOrder,
                    cap = cap,
                });
            }

            /// <summary>Whether a layer draws only its own finished submeshes this frame.</summary>
            private static bool Plain(SectionLayer layer)
            {
                Type t = layer.GetType();
                if (!plainTypes.TryGetValue(t, out bool yes))
                {
                    Type declared = t.GetMethod(nameof(MapDrawLayer.DrawLayer), BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null)?.DeclaringType;
                    yes = declared == typeof(MapDrawLayer) || declared == typeof(SectionLayer_Things)
                        || declared == typeof(SectionLayer_ABOverhang);
                    plainTypes[t] = yes;
                }
                if (yes && layer is SectionLayer_Things)
                {
                    // SectionLayer_Things.DrawLayer draws nothing with printed things hidden
                    // and hides some submeshes during a gravship cutscene.
                    return DebugViewSettings.drawThingsPrinted && !WorldComponent_GravshipController.CutsceneInProgress;
                }
                return yes;
            }

            public static void DrawSection(Section section, int band, int index, int count, bool whole, CellRect view)
            {
                int stride = Math.Max(1, SectionSpace / Math.Max(1, count));
                int baseOrder = SectionStart + Math.Clamp(index, 0, Math.Max(0, count - 1)) * stride;
                if (!KeepNow || !whole)
                {
                    Mark(band, MarkKind.Live, null, 0, baseOrder, stride);
                    DrawLive(section, band, whole, view);
                    return;
                }
                if (!entries.TryGetValue(section, out Entry[] arr))
                {
                    arr = new Entry[MaxFloors];
                    entries[section] = arr;
                }
                Entry e = arr[band];
                if (e == null)
                {
                    e = new Entry { section = section, band = band, generation = generation, phase = Phase(section, band) };
                    arr[band] = e;
                    KeptEntries++;
                }
                e.lastFrame = UnityEngine.Time.frameCount;
                double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
                Refresh(e, now);
                List<SectionLayer> layers = layersRef(section);
                if (e.liveOnly && !e.dirty && !anyDirtyRef(section))
                {
                    Mark(band, MarkKind.Live, null, 0, baseOrder, stride);
                    section.DrawSection();
                    LiveSections++;
                    return;
                }
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                bool holds = e.ready && !e.dirty && !anyDirtyRef(section) && SignatureHolds(e, layers);
                long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
                KeepCheckTicks += t1 - t0;
                if (holds)
                {
                    Mark(band, MarkKind.Kept, e, 0, baseOrder, stride);
                    for (int i = 0; i < layers.Count; i++)
                    {
                        if (!e.kept[i])
                        {
                            Mark(band, MarkKind.KeptLayer, e, i, baseOrder, stride);
                            layers[i].DrawLayer();
                        }
                    }
                    KeptLiveLayerTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t1;
                    KeptSections++;
                    return;
                }
                // Record: regenerate as DrawSection would, then draw every layer, marking where
                // each starts. The pass decides what is kept.
                if (anyDirtyRef(section))
                {
                    regenerateDirty(section);
                }
                Release(e);
                e.dirty = false;
                e.liveOnly = false;
                int n = layers.Count;
                e.layerCount = n;
                if (e.candidate == null || e.candidate.Length != n)
                {
                    e.candidate = new bool[n];
                    e.kept = new bool[n];
                    e.offset = new int[n];
                    e.slot = new int[n];
                    e.sigs = new LayerSig[n];
                    e.layerNames = new string[n];
                }
                int hadSubs = e.subCount;
                e.subCount = 0;
                Mark(band, MarkKind.Record, e, 0, baseOrder, stride);
                for (int i = 0; i < n; i++)
                {
                    SectionLayer layer = layers[i];
                    e.layerNames[i] = layer.GetType().Name;
                    e.kept[i] = false;
                    bool plain = Plain(layer);
                    if (!plain && e.sigs[i] != null)
                    {
                        // Its range from the last recording now belongs to later layers;
                        // ForgetSignature must not clear it.
                        e.sigs[i].count = 0;
                        e.sigs[i].layer = null;
                    }
                    e.candidate[i] = plain && TakeSignature(e, layer, ref e.sigs[i]);
                    Mark(band, MarkKind.RecordLayer, e, i, baseOrder, stride);
                    layer.DrawLayer();
                }
                if (hadSubs > e.subCount)
                {
                    // Slots past the new signature would keep removed submeshes and their
                    // materials alive.
                    Array.Clear(e.subs, e.subCount, hadSubs - e.subCount);
                }
                KeptRecords++;
            }

            /// <summary>Snapshots what the layer would draw. False when a submesh can't be kept
            /// (a material with extra passes).</summary>
            private static bool TakeSignature(Entry e, SectionLayer layer, ref LayerSig sig)
            {
                List<LayerSubMesh> subs = layer.subMeshes;
                int n = subs.Count;
                if (sig == null)
                {
                    sig = new LayerSig();
                }
                sig.layer = layer;
                sig.things = layer is SectionLayer_Things;
                sig.visible = layer.Visible;
                sig.first = e.subCount;
                sig.count = n;
                if (e.subs.Length < e.subCount + n)
                {
                    Array.Resize(ref e.subs, Math.Max(e.subs.Length * 2, e.subCount + n));
                }
                for (int j = 0; j < n; j++)
                {
                    LayerSubMesh s = subs[j];
                    ref SubSig q = ref e.subs[e.subCount++];
                    // Unity's null: the draw call skips a destroyed mesh or material too.
                    bool drawn = s.finalized && !s.disabled && s.mesh != null && s.material != null;
                    q.sub = s;
                    q.umesh = s.mesh;
                    q.umat = s.material;
                    q.renderLayer = s.renderLayer;
                    q.drawn = drawn;
                    q.emesh = null;
                    q.emat = null;
                    if (drawn && sig.visible)
                    {
                        if (s.material.passCount != 1)
                        {
                            // Not kept: take back the slots written for this layer.
                            Array.Clear(e.subs, sig.first, e.subCount - sig.first);
                            e.subCount = sig.first;
                            sig.count = 0;
                            return false;
                        }
                        q.emesh = s.mesh.EngineMesh;
                        q.emat = s.material.engineMaterial;
                    }
                }
                return true;
            }

            /// <summary>A recorded layer that is drawn live after all: its signature slots are
            /// never checked, so they let go of its submeshes.</summary>
            public static void ForgetSignature(Entry e, int layer)
            {
                LayerSig sig = e.sigs[layer];
                if (sig == null)
                {
                    return;
                }
                int end = Math.Min(sig.first + sig.count, e.subCount);
                if (end > sig.first)
                {
                    Array.Clear(e.subs, sig.first, end - sig.first);
                }
                sig.count = 0;
                sig.layer = null;
            }

            /// <summary>A section drawn live from now on lets go of everything it recorded.</summary>
            public static void ForgetSignatures(Entry e)
            {
                Array.Clear(e.subs, 0, e.subCount);
                e.subCount = 0;
                e.cmds.Clear();
                e.orders.Clear();
                if (e.sigs != null)
                {
                    for (int i = 0; i < e.sigs.Length; i++)
                    {
                        if (e.sigs[i] != null)
                        {
                            e.sigs[i].count = 0;
                            e.sigs[i].layer = null;
                        }
                    }
                }
            }

            /// <summary>Whether every kept layer would draw what it drew when kept. Reads each
            /// drawn submesh's engine mesh and material as the draw call would, which also
            /// flushes pending mesh edits and resolves deferred materials.</summary>
            private static bool SignatureHolds(Entry e, List<SectionLayer> layers)
            {
                if (layers.Count != e.layerCount)
                {
                    return false;
                }
                SubSig[] all = e.subs;
                for (int i = 0; i < e.layerCount; i++)
                {
                    if (!e.kept[i])
                    {
                        continue;
                    }
                    LayerSig sig = e.sigs[i];
                    SectionLayer layer = layers[i];
                    // A layer's type doesn't change; only SectionLayer_Things' conditions do.
                    if (!ReferenceEquals(layer, sig.layer) || (sig.things && !Plain(layer)) || layer.Visible != sig.visible)
                    {
                        return false;
                    }
                    List<LayerSubMesh> subs = layer.subMeshes;
                    int n = sig.count;
                    if (subs.Count != n)
                    {
                        return false;
                    }
                    bool visible = sig.visible;
                    for (int j = 0; j < n; j++)
                    {
                        LayerSubMesh s = subs[j];
                        ref SubSig q = ref all[sig.first + j];
                        if (!ReferenceEquals(s, q.sub) || !ReferenceEquals(s.mesh, q.umesh) || !ReferenceEquals(s.material, q.umat)
                            || s.renderLayer != q.renderLayer)
                        {
                            return false;
                        }
                        bool drawn = s.finalized && !s.disabled && q.umesh != null && q.umat != null;
                        if (drawn != q.drawn)
                        {
                            return false;
                        }
                        if (drawn && visible
                            && (!ReferenceEquals(q.umesh.EngineMesh, q.emesh) || !ReferenceEquals(q.umat.engineMaterial, q.emat)))
                        {
                            return false;
                        }
                    }
                }
                return true;
            }

            private static bool SameBuffers(MeshDrawGeometry geometry, GpuMeshResource gpu)
            {
                if (geometry.IndexStream != gpu.IndexBuffer)
                {
                    return false;
                }
                GpuMeshBuffer[] had = geometry.VertexStreams;
                ReadOnlySpan<GpuMeshBuffer> now = gpu.VertexStreams;
                if (had.Length != now.Length)
                {
                    return false;
                }
                for (int i = 0; i < had.Length; i++)
                {
                    if (had[i] != now[i])
                    {
                        return false;
                    }
                }
                return true;
            }

            /// <summary>Makes a fresh set of the entry's items; the old set goes once no frame
            /// in flight draws it.</summary>
            public static void Remake(Entry e, DrawItemFactory maker, DrawPropertyArena arena, string keywords)
            {
                int n = e.cmds.Count;
                var set = new KeptSet(n);
                try
                {
                    int frame = UnityEngine.Time.frameCount;
                    for (int i = 0; i < n; i++)
                    {
                        MeshDrawCommand c = e.cmds[i];
                        set.seenIndex[i] = c.Mesh.GpuResource.IndexBuffer;
                        FinalDrawItem item = maker.TryMake(in c, arena, keywords, e.orders[i], null, Feature.Rank(in c));
                        set.items[i] = item;
                        if (!probes.TryGetValue(c.Material, out Probe p))
                        {
                            p = new Probe();
                            probes[c.Material] = p;
                        }
                        p.lastUsed = frame;
                        set.probes[i] = p;
                    }
                }
                catch
                {
                    // The frame cannot retire this unpublished set. Return its partial items
                    // and invalidate the entry so the next capture records it again.
                    set.Release();
                    Release(e);
                    throw;
                }
                if (e.set != null)
                {
                    KeptItems -= e.set.items.Length;
                    e.set.Release();
                }
                KeptProbes = probes.Count;
                e.set = set;
                KeptItems += n;
            }

            /// <summary>Whether the kept items still match what the factory would make now:
            /// same mesh buffers and the same material binding. The probe also refreshes each
            /// material's shared binding for this frame, as a draw would.</summary>
            public static bool StillGood(Entry e, DrawItemFactory maker, DrawPropertyArena arena, string keywords, int frame)
            {
                KeptSet set = e.set;
                if (set == null || set.items.Length != e.cmds.Count)
                {
                    return false;
                }
                for (int i = 0; i < set.items.Length; i++)
                {
                    MeshDrawCommand c = e.cmds[i];
                    FinalDrawItem it = set.items[i];
                    GpuMeshResource gpu = c.Mesh.GpuResource;
                    if (it == null)
                    {
                        // Not made last time (no buffers yet, say): try again once the buffers change.
                        if (gpu.IndexBuffer != set.seenIndex[i])
                        {
                            return false;
                        }
                        continue;
                    }
                    if (!SameBuffers(it.Mesh, gpu))
                    {
                        return false;
                    }
                    Probe p = set.probes[i];
                    if (p.frame != frame)
                    {
                        p.frame = frame;
                        p.lastUsed = frame;
                        MaterialBinding b = p.binding;
                        Material mat = c.Material;
                        // The factory would hand back this binding unchanged: same material
                        // version (keywords bump it too), no globals or storage arrays to
                        // refresh, same layout, same global keyword set.
                        bool current = b != null && b.MaterialVersion == mat.Version && !b.UsesGlobals && b.StorageArrays.Length == 0
                            && b.GlobalRegistrationVersion == GlobalShaderState.RegistrationVersion
                            && b.MaterialLayout == mat.Shader.MaterialLayout && string.Equals(p.keywords, keywords);
                        if (!current)
                        {
                            p.keywords = keywords;
                            FinalDrawItem made = maker.TryMake(in c, arena, keywords, 0, null, 0);
                            p.binding = made?.Binding;
                            if (made != null)
                            {
                                FinalDrawItem.Return(made);
                            }
                        }
                    }
                    if (!ReferenceEquals(p.binding, it.Binding))
                    {
                        return false;
                    }
                }
                return true;
            }
        }
    }

    /// <summary>Kept section items go stale when their section regenerates. TryUpdate
    /// regenerates in-view dirty layers without the other three.</summary>
    [HarmonyPatch]
    public static class Patch_Section_ABStackedKeep
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(Section), nameof(Section.RegenerateAllLayers));
            yield return AccessTools.Method(typeof(Section), "RegenerateDirtyLayers");
            yield return AccessTools.Method(typeof(Section), nameof(Section.RegenerateSingleLayer));
        }

        private static void Postfix(Section __instance)
        {
            ABStackedWaylith.SectionChanged(__instance);
        }
    }

    // Concurrent Maps skips TryUpdate for sections without marks and counts on this doing nothing when __result is false.
    // It recognises this class by name: keep the name.
    [HarmonyPatch(typeof(Section), nameof(Section.TryUpdate))]
    public static class Patch_Section_ABStackedKeepUpdate
    {
        private static void Postfix(Section __instance, bool __result)
        {
            if (__result)
            {
                ABStackedWaylith.SectionChanged(__instance);
            }
        }
    }
}

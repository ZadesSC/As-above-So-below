using System;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// Per-cell answers of the cap's rim tests (SectionLayer_ABMountainCap.CapDrawsOn,
    /// IsRimTileCell, CapCovers and CapRockAt). The cap, its snow and sand, the vanilla
    /// snow and sand clears, the depth shade and the rock root fill ask the same cells
    /// several times per regeneration; this answers repeats from an array.
    ///
    /// An answer holds until any MapMeshDirty call (on any map), a write that makes none
    /// (gravship terrain removal, under-terrain writes; see ABSeeBelowDirty.cs), or the next
    /// frame. An input changed by some other path without a dirty would be missed until the
    /// next frame. Main thread only; other threads get null and compute live.
    /// </summary>
    internal sealed class ABCapMemo
    {
        /// <summary>Dev switch: off answers every test live.</summary>
        internal static bool Enabled = true;

        private static int version = 1;

        internal const byte DrawsKnown = 1, Draws = 2, RimKnown = 4, Rim = 8, CoversKnown = 16, Covers = 32;

        private readonly Map map;

        private readonly int sizeX;

        private readonly int[] stamp;

        private readonly byte[] flags;

        /// <summary>CapRockAt per cell this epoch: def index + 1, 0 = not yet worked out.</summary>
        private readonly ushort[] rock;

        /// <summary>The last CapRockAt worked out for each cell, kept across epochs: def index
        /// + 1, 0 = never. See <see cref="RockChanged"/>.</summary>
        private readonly ushort[] lastRock;

        private int epoch = 1;

        private int lastVersion;

        private int lastFrame = -1;

        private ABCapMemo(Map map)
        {
            this.map = map;
            sizeX = map.Size.x;
            int n = map.cellIndices.NumGridCells;
            stamp = new int[n];
            flags = new byte[n];
            rock = new ushort[n];
            lastRock = new ushort[n];
        }

        /// <summary>Drops every held answer. Called on every MapMeshDirty.</summary>
        internal static void Bump()
        {
            version++;
        }

        /// <summary>The memo for a banded map, current for this frame, or null off the main
        /// thread, when switched off, or for a band map of another map.</summary>
        internal static ABCapMemo For(Map map, ABBandMap bands)
        {
            return Enabled ? Store(map, bands) : null;
        }

        /// <summary>The map's memo whether or not <see cref="Enabled"/> is on, for the last-rock
        /// record (<see cref="RockChanged"/>), which must see every change to stay true; null off
        /// the main thread or for a band map of another map.</summary>
        internal static ABCapMemo Store(Map map, ABBandMap bands)
        {
            if (map == null || bands == null || !bands.Banded || bands.map != map || !UnityData.IsInMainThread)
            {
                return null;
            }
            ABCapMemo memo = bands.capMemo;
            if (memo == null || memo.map != map)
            {
                memo = bands.capMemo = new ABCapMemo(map);
            }
            int frame = Time.frameCount;
            if (frame != memo.lastFrame || version != memo.lastVersion)
            {
                memo.lastFrame = frame;
                memo.lastVersion = version;
                memo.epoch++;
            }
            return memo;
        }

        /// <summary>The cell's index, with its entry reset if it is from an older epoch. The cell
        /// must be in bounds.</summary>
        internal int Index(IntVec3 c)
        {
            int i = c.z * sizeX + c.x;
            if (stamp[i] != epoch)
            {
                stamp[i] = epoch;
                flags[i] = 0;
                rock[i] = 0;
            }
            return i;
        }

        internal bool TryGet(int i, byte known, byte value, out bool result)
        {
            byte f = flags[i];
            result = (f & value) != 0;
            return (f & known) != 0;
        }

        internal bool Set(int i, byte known, byte value, bool result)
        {
            flags[i] = (byte)((flags[i] & ~value) | known | (result ? value : 0));
            return result;
        }

        internal ThingDef GetRock(int i)
        {
            ushort r = rock[i];
            return r == 0 ? null : DefDatabase<ThingDef>.AllDefsListForReading[r - 1];
        }

        internal ThingDef SetRock(int i, ThingDef def)
        {
            ushort r = Encode(def);
            rock[i] = r;
            lastRock[i] = r;
            return def;
        }

        /// <summary>True when <paramref name="def"/>, the rock just worked out for the cell,
        /// differs from the last one worked out for it, and records it. <paramref name="unknown"/>
        /// is set when none was worked out for it yet; the caller decides whether that counts.</summary>
        internal bool RockChanged(IntVec3 c, ThingDef def, out bool unknown)
        {
            int i = c.z * sizeX + c.x;
            ushort r = Encode(def);
            unknown = lastRock[i] == 0;
            bool changed = r == 0 || (!unknown && lastRock[i] != r);
            lastRock[i] = r;
            return changed;
        }

        private static ushort Encode(ThingDef def)
        {
            return def == null || def.index >= ushort.MaxValue ? (ushort)0 : (ushort)(def.index + 1);
        }
    }

    /// <summary>Every MapMeshDirty call drops the cap memo's answers. A prefix, so the
    /// mirror's own postfix (DirtyCapRockViews) never reads an answer from before the change.</summary>
    [HarmonyPatch(typeof(MapDrawer), nameof(MapDrawer.MapMeshDirty),
        new Type[] { typeof(IntVec3), typeof(ulong), typeof(bool), typeof(bool) })]
    public static class Patch_MapDrawer_ABCapMemoVersion
    {
        private static void Prefix(MapDrawer __instance)
        {
            if (Patch_MapDrawer_ABMirrorDirtyUp.HasSections(__instance))
            {
                ABCapMemo.Bump();
            }
        }
    }
}

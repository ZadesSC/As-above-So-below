using System;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// THE NO-BUILD STRIP, PER FLOOR (issue #44).
    ///
    /// Every floor's edge is a map edge, so every floor gets vanilla's reserved strip along
    /// it: 10 cells for buildings, 5 for zones, or whatever Change Map Edge Limit sets.
    ///
    ///   * The CELL test (`GenGrid.InNoBuildEdgeArea`, `InNoZoneEdgeArea`) needs nothing
    ///     here: both end in `CloseToEdge`, which ABBandSafety measures on the cell's own
    ///     floor. Change Map Edge Limit replaces both with `CloseToEdge(c, map, its width)`,
    ///     so its width is per floor too.
    ///   * The RECT test (`CellRect.InNoBuildEdgeArea`) does its own arithmetic against the
    ///     map size (and so does Change Map Edge Limit's version), so it is reassigned: a rect
    ///     within one floor is in the strip when one of its corners is (the cell test, which
    ///     already knows the width); a rect that spans floors is always refused.
    ///   * The dashed LINES are drawn from the map size, one box around the whole stack. They
    ///     are drawn here as one box per floor, at the width the cell test reports, probed
    ///     inward from a floor's west side and re-probed about once a second.
    /// </summary>
    public static class ABFloorNoBuild
    {
        private const int ProbeEveryFrames = 60;

        private struct Probe
        {
            public int mapId;
            public int frame;
            public int width;
        }

        private static Probe buildProbe = new Probe { mapId = -1 };
        private static Probe zoneProbe = new Probe { mapId = -1 };

        /// <summary>How many cells in from a floor's edge the strip reaches: walk east from the
        /// surface floor's west side, at mid height, while the cell test says "in the strip".
        /// 0 means no strip.</summary>
        public static int ProbeWidth(Map map, ABBandMap bands, bool zone)
        {
            CellRect r = bands.RectOfBand(bands.surfaceBand);
            int z = (r.minZ + r.maxZ) / 2;
            int half = r.Width / 2;
            int w = 0;
            while (w < half)
            {
                IntVec3 c = new IntVec3(r.minX + w, 0, z);
                if (!(zone ? c.InNoZoneEdgeArea(map) : c.InNoBuildEdgeArea(map)))
                {
                    break;
                }
                w++;
            }
            return w;
        }

        private static int CachedWidth(Map map, ABBandMap bands, bool zone)
        {
            ref Probe p = ref zone ? ref zoneProbe : ref buildProbe;
            int frame = Time.frameCount;
            if (p.mapId != map.uniqueID || frame - p.frame >= ProbeEveryFrames || frame < p.frame)
            {
                p.mapId = map.uniqueID;
                p.frame = frame;
                p.width = ProbeWidth(map, bands, zone);
            }
            return p.width;
        }

        /// <summary>Draw the strip's inner boundary on every floor. False when the map is not
        /// banded (the caller lets vanilla, or another mod, draw).</summary>
        internal static bool TryDraw(bool zone)
        {
            Map map = Find.CurrentMap;
            ABBandMap bands = map != null ? ABBands.CompOf(map) : null;
            if (bands == null || !bands.Banded)
            {
                return false;
            }
            int d = CachedWidth(map, bands, zone);
            if (d <= 0)
            {
                return true; // no strip, no lines (what Change Map Edge Limit does at 0)
            }
            float y = AltitudeLayer.MetaOverlays.AltitudeFor();
            for (int band = 0; band < bands.bandCount; band++)
            {
                CellRect r = bands.RectOfBand(band);
                float minX = r.minX + d;
                float maxX = r.maxX + 1 - d;
                float minZ = r.minZ + d;
                float maxZ = r.maxZ + 1 - d;
                if (maxX <= minX || maxZ <= minZ)
                {
                    continue;
                }
                Vector3 a = new Vector3(minX, y, minZ);
                Vector3 b = new Vector3(minX, y, maxZ);
                Vector3 c = new Vector3(maxX, y, maxZ);
                Vector3 e = new Vector3(maxX, y, minZ);
                Material mat = ABFloorNoBuildMats.Line;
                GenDraw.DrawLineBetween(a, b, mat);
                GenDraw.DrawLineBetween(b, c, mat);
                GenDraw.DrawLineBetween(c, e, mat);
                GenDraw.DrawLineBetween(e, a, mat);
            }
            return true;
        }
    }

    /// <summary>Vanilla's dashed meta-overlay line (GenDraw.LineMatMetaOverlay is private;
    /// MaterialPool returns the same material for the same texture and shader). Loaded on
    /// the main thread at startup, as every material must be.</summary>
    [StaticConstructorOnStartup]
    internal static class ABFloorNoBuildMats
    {
        public static readonly Material Line = MaterialPool.MatFrom(GenDraw.LineTexPath, ShaderDatabase.MetaOverlay);
    }

    /// <summary>The rect test, per floor (see ABFloorNoBuild). After Change Map Edge Limit's
    /// postfix, whose answer measures the whole stack.</summary>
    [HarmonyPatch(typeof(CellRect), nameof(CellRect.InNoBuildEdgeArea))]
    [HarmonyAfter("rimworld.kapitanoczywisty.changemapedge")]
    public static class Patch_CellRect_ABFloorNoBuild
    {
        private static void Postfix(CellRect __instance, Map map, ref bool __result)
        {
            if (map == null || __instance.IsEmpty)
            {
                return;
            }
            try
            {
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded)
                {
                    return;
                }
                IntVec3 min = new IntVec3(__instance.minX, 0, __instance.minZ);
                IntVec3 max = new IntVec3(__instance.maxX, 0, __instance.maxZ);
                if (bands.BandOf(min) != bands.BandOf(max))
                {
                    __result = true;
                    return;
                }
                __result = min.InNoBuildEdgeArea(map) || max.InNoBuildEdgeArea(map)
                    || new IntVec3(__instance.minX, 0, __instance.maxZ).InNoBuildEdgeArea(map)
                    || new IntVec3(__instance.maxX, 0, __instance.minZ).InNoBuildEdgeArea(map);
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: per-floor no-build rect test threw (vanilla's kept): " + e, 447120956);
            }
        }
    }

    /// <summary>The no-build lines, one box per floor. First, so on a banded map neither
    /// vanilla's whole-stack box nor Change Map Edge Limit's is drawn.</summary>
    [HarmonyPatch(typeof(GenDraw), nameof(GenDraw.DrawNoBuildEdgeLines))]
    public static class Patch_GenDraw_ABFloorNoBuildLines
    {
        [HarmonyPriority(Priority.First)]
        private static bool Prefix()
        {
            try
            {
                return !ABFloorNoBuild.TryDraw(zone: false);
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: per-floor no-build lines threw (vanilla drawn): " + e, 447120957);
                return true;
            }
        }
    }

    /// <summary>The no-zone lines, the same way.</summary>
    [HarmonyPatch(typeof(GenDraw), nameof(GenDraw.DrawNoZoneEdgeLines))]
    public static class Patch_GenDraw_ABFloorNoZoneLines
    {
        [HarmonyPriority(Priority.First)]
        private static bool Prefix()
        {
            try
            {
                return !ABFloorNoBuild.TryDraw(zone: true);
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: per-floor no-zone lines threw (vanilla drawn): " + e, 447120958);
                return true;
            }
        }
    }
}

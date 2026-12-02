using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>Which floors a random cell on a banded map comes from.</summary>
    public enum ABRandomFloorMode
    {
        /// <summary>A random floor, then a random cell on it (the default).</summary>
        AllFloors,

        /// <summary>Always the ground floor.</summary>
        GroundFloorOnly
    }

    /// <summary>
    /// Random cells on a banded map (issue #65).
    ///
    /// `CellFinder.RandomCell` and `CellFinder.RandomNotEdgeCell` pick a floor, then a cell
    /// on it. In "All floors" mode the floor is uniform; in "Ground floor only" mode, and
    /// while the map is being generated, it is the ground floor. Neither ever returns a cell
    /// in the gap between floors. In play an "All floors" pick that lands on open air is
    /// redrawn on the same floor a few times, then taken from the ground floor instead, so
    /// a caller that uses the cell unchecked does not get an impassable one.
    ///
    /// The ground-floor branch makes no extra Rand call, so generation and "Ground floor
    /// only" consume the same random numbers as before this change.
    /// </summary>
    public static class ABRandomFloors
    {
        /// <summary>Open-air redraws on the picked floor before falling back to the ground
        /// floor.</summary>
        public const int OpenAirRedraws = 8;

        /// <summary>Used only when the mod settings are not loaded yet.</summary>
        private static ABRandomFloorMode fallbackMode = ABRandomFloorMode.AllFloors;

        /// <summary>The "Random events and sky arrivals" setting.</summary>
        public static ABRandomFloorMode Mode
        {
            get
            {
                ABSettings s = ABMod.Settings;
                return s != null ? s.randomFloorMode : fallbackMode;
            }
            set
            {
                ABSettings s = ABMod.Settings;
                if (s != null)
                {
                    s.randomFloorMode = value;
                }
                else
                {
                    fallbackMode = value;
                }
            }
        }

        /// <summary>Set the mode. Nothing is cached, so the next pick uses it.</summary>
        public static void ApplyMode(ABRandomFloorMode mode)
        {
            Mode = mode;
            ABLog.Dev("Random floor mode set to " + mode + ".");
        }

        /// <summary>True while the map is being generated: the gensteps, the carve and band
        /// dressing, and the tick-0 decoration window. Random cells stay on the ground floor
        /// then, as they always have.</summary>
        internal static bool Generating(Map map)
        {
            return ABBandedGeneration.RealGenerationInFlight(map)
                || ABBandedGeneration.CarveInProgress
                || ABAirSpawnGuard.DecorationWindowOpenFor(map);
        }

        /// <summary>True when a random cell on this map may come from any floor.</summary>
        internal static bool AnyFloor(Map map)
        {
            return Mode == ABRandomFloorMode.AllFloors && !Generating(map);
        }

        /// <summary>The floor a random pick comes from. Calls Rand only when
        /// <paramref name="anyFloor"/> is true.</summary>
        internal static CellRect PickRect(ABBandMap bands, bool anyFloor)
        {
            return bands.RectOfBand(anyFloor ? Rand.Range(0, bands.bandCount) : bands.surfaceBand);
        }

        /// <summary>A uniform cell in <paramref name="r"/>.</summary>
        internal static IntVec3 CellIn(CellRect r)
        {
            return new IntVec3(Rand.RangeInclusive(r.minX, r.maxX), 0, Rand.RangeInclusive(r.minZ, r.maxZ));
        }

        /// <summary>A uniform cell at least <paramref name="margin"/> from <paramref name="r"/>'s
        /// edge, with vanilla's arithmetic (`CellFinder.RandomNotEdgeCell`): a margin of exactly
        /// half the size gives the centre. The caller checks the margin fits.</summary>
        internal static IntVec3 NotEdgeCellIn(CellRect r, int margin)
        {
            int x = r.minX + Rand.Range(margin, r.Width - margin);
            int z = r.minZ + Rand.Range(margin, r.Height - margin);
            return new IntVec3(x, 0, z);
        }

        /// <summary>Vanilla's rule: a margin over half the size has no cell.</summary>
        internal static bool MarginFits(CellRect r, int margin)
        {
            return margin <= r.Width / 2 && margin <= r.Height / 2;
        }

        /// <summary>`CellFinder.RandomCell` on a banded map.</summary>
        internal static IntVec3 RandomCell(Map map, ABBandMap bands)
        {
            bool any = AnyFloor(map);
            CellRect r = PickRect(bands, any);
            IntVec3 c = CellIn(r);
            if (!any)
            {
                return c;
            }
            TerrainGrid terrain = map.terrainGrid;
            TerrainDef air = ABDefOf.AB_OpenAir;
            for (int i = 0; i < OpenAirRedraws && terrain.TerrainAt(c) == air; i++)
            {
                c = CellIn(r);
            }
            if (terrain.TerrainAt(c) == air)
            {
                c = CellIn(bands.RectOfBand(bands.surfaceBand));
            }
            return c;
        }

        /// <summary>Set by the skyfaller cell search (`ABSkyLanding`) while it picks a random
        /// cell for something falling from the sky: the pick is then a uniform column, landed
        /// by the ray cast, so each floor gets drops in proportion to the area it covers
        /// rather than a third each.</summary>
        internal static bool ColumnPick;

        /// <summary>`CellFinder.RandomNotEdgeCell` on a banded map, the margin measured from
        /// the picked floor's edge. Invalid when the margin does not fit.</summary>
        internal static IntVec3 RandomNotEdgeCell(Map map, ABBandMap bands, int margin)
        {
            bool any = AnyFloor(map);
            if (ColumnPick && any)
            {
                CellRect ground = bands.RectOfBand(bands.surfaceBand);
                return MarginFits(ground, margin)
                    ? ABSkyLanding.Resolve(map, bands, NotEdgeCellIn(ground, margin))
                    : IntVec3.Invalid;
            }
            CellRect r = PickRect(bands, any);
            if (!MarginFits(r, margin))
            {
                return IntVec3.Invalid;
            }
            IntVec3 c = NotEdgeCellIn(r, margin);
            if (!any)
            {
                return c;
            }
            TerrainGrid terrain = map.terrainGrid;
            TerrainDef air = ABDefOf.AB_OpenAir;
            for (int i = 0; i < OpenAirRedraws && terrain.TerrainAt(c) == air; i++)
            {
                c = NotEdgeCellIn(r, margin);
            }
            if (terrain.TerrainAt(c) == air)
            {
                c = NotEdgeCellIn(bands.RectOfBand(bands.surfaceBand), margin);
            }
            return c;
        }
    }

    [HarmonyPatch(typeof(CellFinder), nameof(CellFinder.RandomCell))]
    internal static class Patch_CellFinder_ABRandomCell
    {
        private static bool Prefix(Map map, ref IntVec3 __result)
        {
            try
            {
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded)
                {
                    return true;
                }
                __result = ABRandomFloors.RandomCell(map, bands);
                return false;
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: random cell pick threw; using vanilla's: " + e, 651120401);
                return true;
            }
        }
    }

    [HarmonyPatch(typeof(CellFinder), nameof(CellFinder.RandomNotEdgeCell))]
    internal static class Patch_CellFinder_ABRandomNotEdgeCell
    {
        private static bool Prefix(int minEdgeDistance, Map map, ref IntVec3 __result)
        {
            try
            {
                int margin = Math.Max(0, minEdgeDistance);
                ABBandMap bands = ABBands.CompOf(map);
                if (bands != null && bands.Banded)
                {
                    __result = ABRandomFloors.RandomNotEdgeCell(map, bands, margin);
                    return false;
                }
                // Not banded yet: a banded map being generated, a Map Preview of one, or an
                // ordinary map. Outside a real generation, a map no taller than it is wide
                // skips the layout lookup: a stack of square floors is always taller. A wide
                // map from a map-size mod can be a stack too, so the shortcut is off while a
                // real generation is running.
                if (map == null
                    || (!ABBandedGeneration.RealGenerationInFlight(map) && map.Size.z <= map.Size.x)
                    || !ABBandedGeneration.TryPendingSurfaceRect(map, out CellRect surface, out _))
                {
                    return true;
                }
                __result = ABRandomFloors.MarginFits(surface, margin)
                    ? ABRandomFloors.NotEdgeCellIn(surface, margin)
                    : IntVec3.Invalid;
                return false;
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: random not-edge cell pick threw; using vanilla's: " + e,
                    651120402);
                return true;
            }
        }
    }

    /// <summary>`map.Center` is the centre of the whole stack. "Near the centre of the map"
    /// (caravan centre arrivals, infestations, some drop-pod fallbacks) means near the ground
    /// floor's centre, with vanilla's starting radius for a map that size. Not during
    /// generation, which is left as it was.</summary>
    [HarmonyPatch(typeof(RCellFinder), nameof(RCellFinder.TryFindRandomCellNearTheCenterOfTheMapWith))]
    internal static class Patch_RCellFinder_ABNearGroundCentre
    {
        private static bool Prefix(Predicate<IntVec3> validator, Map map, ref IntVec3 result, ref bool __result)
        {
            try
            {
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded || ABRandomFloors.Generating(map))
                {
                    return true;
                }
                CellRect ground = bands.RectOfBand(bands.surfaceBand);
                int radius = Mathf.Clamp(Mathf.Max(ground.Width, ground.Height) / 20, 3, 25);
                __result = RCellFinder.TryFindRandomCellNearWith(ground.CenterCell, validator, map, out result, radius);
                return false;
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: ground-centre cell search threw; using vanilla's: " + e, 651120403);
                return true;
            }
        }
    }

    /// <summary>Deep-scanner finds go on the ground floor and the basement only. Rooftops,
    /// wall tops and plateaus have the Heavy affordance the scanner asks for, so without this
    /// a lump could appear on a sky floor. Also applies to each cell of the lump.</summary>
    [HarmonyPatch(typeof(CompDeepScanner), "CanScatterAt")]
    internal static class Patch_CompDeepScanner_ABNoSkyLumps
    {
        private static void Postfix(IntVec3 pos, Map map, ref bool __result)
        {
            if (!__result)
            {
                return;
            }
            try
            {
                ABBandMap bands = ABBands.CompOf(map);
                if (bands != null && bands.Banded && (bands.InGutter(pos) || bands.BandOf(pos) > bands.surfaceBand))
                {
                    __result = false;
                }
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: deep-scanner floor check threw: " + e, 651120404);
            }
        }
    }

    /// <summary>Ambrosia and boomshroom sprouts never grow in the basement. Their own check
    /// asks only for an outdoor room, and a basement room on the floor's top row joins the
    /// gap's free-air room and, through it, the ground floor's outdoor room (issue #57), so
    /// without this a sprout could appear under the rock roof. Also covers the sprouts'
    /// spread around the root cell, which uses the same check.</summary>
    [HarmonyPatch]
    internal static class Patch_Sprouts_ABNoBasement
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(IncidentWorker_AmbrosiaSprout), "CanSpawnAt");
            yield return AccessTools.Method(typeof(IncidentWorker_BoomshroomSprout), "CanSpawnAt");
        }

        private static void Postfix(IntVec3 c, Map map, ref bool __result)
        {
            if (!__result)
            {
                return;
            }
            try
            {
                ABBandMap bands = ABBands.CompOf(map);
                if (bands != null && bands.Banded && bands.BandOf(c) < bands.surfaceBand)
                {
                    __result = false;
                }
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: sprout basement check threw: " + e, 651120405);
            }
        }
    }
}

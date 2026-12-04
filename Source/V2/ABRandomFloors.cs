using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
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
    /// Random cells on a banded map. Generation picks from the ground floor, or the
    /// active floor during decoration replay. In play the setting controls floor choice.
    /// "All floors" picks redraw open air on the chosen floor before falling back to ground.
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

        /// <summary>During generation and tick-0 decoration, live-map pickers default to ground.</summary>
        internal static bool Generating(Map map)
        {
            return map != null && (ReferenceEquals(map, ABBandedGeneration.CarvingMap)
                || (ReferenceEquals(map, MapGenerator.mapBeingGenerated)
                    && ABBandedGeneration.RealGenerationInFlight(map))
                || ABAirSpawnGuard.DecorationWindowOpenFor(map));
        }

        /// <summary>Placement bounds for the original generation pass and floor replay.</summary>
        internal static bool TryGenerationRect(Map map, out CellRect rect)
        {
            if (ABBandScope.AppliesTo(map))
            {
                rect = ABBandScope.Rect;
                return true;
            }
            if (map != null)
            {
                if (ReferenceEquals(map, ABBandedGeneration.CarvingMap))
                {
                    ABBandMap bands = ABBands.CompOf(map);
                    rect = bands.RectOfBand(bands.surfaceBand);
                    return true;
                }
                if (ReferenceEquals(map, MapGenerator.mapBeingGenerated))
                {
                    // Preview sets mapBeingGenerated too, but builds its own stacked map.
                    if (MapPreviewCompat.IsGeneratingMap(map))
                    {
                        return ABBandedGeneration.TryInferredSurfaceRect(map, out rect, out _);
                    }
                    if (ABBandedGeneration.RealGenerationInFlight(map))
                    {
                        return ABBandedGeneration.TryPendingSurfaceRect(map, out rect, out _);
                    }
                }
            }
            rect = default;
            return false;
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
                if (ABRandomFloors.TryGenerationRect(map, out CellRect rect))
                {
                    __result = ABRandomFloors.CellIn(rect);
                    return false;
                }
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
                if (ABRandomFloors.TryGenerationRect(map, out CellRect rect))
                {
                    __result = ABRandomFloors.MarginFits(rect, margin)
                        ? ABRandomFloors.NotEdgeCellIn(rect, margin)
                        : IntVec3.Invalid;
                    return false;
                }
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded)
                {
                    return true;
                }
                __result = ABRandomFloors.RandomNotEdgeCell(map, bands, margin);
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

    [HarmonyPatch(typeof(CellFinder), nameof(CellFinder.TryFindRandomCell))]
    internal static class Patch_CellFinder_ABTryFindRandomCell
    {
        private static readonly Func<Map, IntVec3> RandomCell = CellFinder.RandomCell;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static IntVec3 PickInRect(Map map, CellRect rect)
        {
            // Call indirectly so the JIT cannot inline past the Harmony patches on RandomCell.
            IntVec3 cell = RandomCell(map);
            return cell.IsValid && rect.Contains(cell) ? cell : ABRandomFloors.CellIn(rect);
        }

        private static bool Prefix(Map map, Predicate<IntVec3> validator, ref IntVec3 result, ref bool __result)
        {
            if (!ABRandomFloors.TryGenerationRect(map, out CellRect rect))
            {
                return true;
            }

            // Match vanilla's attempts, uniform exhaustive choice and random result on failure.
            for (int i = 0; i < 1000; i++)
            {
                result = PickInRect(map, rect);
                if (validator == null || validator(result))
                {
                    __result = true;
                    return false;
                }
            }

            var matches = new List<IntVec3>();
            for (int x = rect.minX; x <= rect.maxX; x++)
            {
                for (int z = rect.minZ; z <= rect.maxZ; z++)
                {
                    var cell = new IntVec3(x, 0, z);
                    if (validator(cell))
                    {
                        matches.Add(cell);
                    }
                }
            }

            __result = matches.Count > 0;
            result = __result ? matches.RandomElement() : PickInRect(map, rect);
            return false;
        }
    }

    /// <summary>In play, centre searches use the ground floor's centre and vanilla's
    /// starting radius for a map that size. ABStructureFit handles Map.Center during generation.</summary>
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

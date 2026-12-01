using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// THE EXIT GRID ON A BANDED MAP: a ring inside every offered floor's edge (issue #44).
    ///
    /// Vanilla's exit grid (the green border on caravan and quest maps) is a two-cell ring
    /// around the whole map. On a banded map that ring falls on the bottom floor's bottom rows,
    /// the top gutter and every floor's x sides, and misses every seam. Here it is rebuilt as
    /// one ring per offered floor (see ABFloorEdges), the same width as vanilla's, cell for
    /// cell through vanilla's own `IsGoodExitCell` (seen over, and within the ring width of an
    /// edge cell it can see, which `OnEdge` now answers for floor edges too).
    ///
    /// ⚠ THE GRID EXISTS ONLY WHERE VANILLA'S DOES. Vanilla builds it only while
    /// `MapUsesExitGrid` is true, and that is false on the player's home map, i.e. on every
    /// banded map, unless a mod such as Just Leave Already turns it on. The drafted-move
    /// order reads `IsExitCell` to decide `exitMapOnArrival`, and a colonist arriving on an
    /// exit cell of a home map with no caravan to join is passed to the world: gone. So this
    /// patch never adds a cell when the grid is off, and a stock install keeps vanilla's
    /// answer (no exit cells, no green border).
    ///
    /// With Just Leave Already the ring width is its `ExitGridSize` setting (it transpiles
    /// vanilla's 2 in `Rebuild` and `IsGoodExitCell`), read from it on every rebuild.
    /// </summary>
    public static class ABFloorExitGrid
    {
        /// <summary>Vanilla's ring width (`ExitMapGrid.MaxDistToEdge`).</summary>
        public const int VanillaWidth = 2;

        private delegate bool GoodExitCell(ExitMapGrid grid, IntVec3 c);

        private static GoodExitCell isGoodExitCell;
        private static FieldInfo jlaSettings;
        private static FieldInfo jlaWidth;
        private static bool resolved;

        private static void Resolve()
        {
            if (resolved)
            {
                return;
            }
            resolved = true;
            try
            {
                MethodInfo m = AccessTools.Method(typeof(ExitMapGrid), "IsGoodExitCell");
                if (m != null)
                {
                    isGoodExitCell = AccessTools.MethodDelegate<GoodExitCell>(m);
                }
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: could not bind ExitMapGrid.IsGoodExitCell (exit grid stays vanilla's): "
                    + e, 447120952);
            }
            try
            {
                Type mod = AccessTools.TypeByName("LeaveTheMap.LeaveTheMapMod");
                if (mod != null)
                {
                    jlaSettings = AccessTools.Field(mod, "settings");
                    jlaWidth = jlaSettings != null ? AccessTools.Field(jlaSettings.FieldType, "ExitGridSize") : null;
                }
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: could not read Just Leave Already's exit grid size (using "
                    + VanillaWidth + "): " + e, 447120953);
            }
        }

        internal static bool Ready
        {
            get
            {
                Resolve();
                return isGoodExitCell != null;
            }
        }

        /// <summary>The ring width: Just Leave Already's `ExitGridSize` when it is loaded,
        /// else vanilla's 2.</summary>
        public static int RingWidth()
        {
            Resolve();
            if (jlaWidth != null)
            {
                try
                {
                    object settings = jlaSettings.GetValue(null);
                    if (settings != null && jlaWidth.GetValue(settings) is int w)
                    {
                        return Math.Max(1, w);
                    }
                }
                catch (Exception e)
                {
                    Log.ErrorOnce(ABLog.Tag + " V2: reading Just Leave Already's exit grid size threw (using "
                        + VanillaWidth + "): " + e, 447120954);
                }
            }
            return VanillaWidth;
        }

        /// <summary>Every cell of each offered floor's ring that vanilla's `IsGoodExitCell`
        /// accepts, into <paramref name="into"/>.</summary>
        internal static void CollectRingCells(ExitMapGrid grid, ABBandMap bands, int width, List<IntVec3> into)
        {
            for (int band = 0; band < bands.bandCount; band++)
            {
                if (!ABFloorEdges.FloorOffered(bands, band))
                {
                    continue;
                }
                CellRect r = bands.RectOfBand(band);
                for (int z = r.minZ; z <= r.maxZ; z++)
                {
                    bool rowInRing = z - r.minZ < width || r.maxZ - z < width;
                    for (int x = r.minX; x <= r.maxX; x++)
                    {
                        if (!rowInRing && x - r.minX >= width && r.maxX - x >= width)
                        {
                            x = r.maxX - width; // jump over the interior; the loop's ++ lands on the east ring
                            continue;
                        }
                        IntVec3 c = new IntVec3(x, 0, z);
                        if (isGoodExitCell(grid, c))
                        {
                            into.Add(c);
                        }
                    }
                }
            }
        }
    }

    /// <summary>Replace vanilla's (or Just Leave Already's) whole-map ring with one ring per
    /// offered floor. Runs after vanilla's rebuild, which only runs while the grid is in use;
    /// the `MapUsesExitGrid` test here is a second lock on the same door. The cells are
    /// collected before the grid is touched, so a failure leaves vanilla's grid as it was.
    /// The overlay reads the same grid, so what is drawn is what the game will do.</summary>
    [HarmonyPatch(typeof(ExitMapGrid), "Rebuild")]
    public static class Patch_ExitMapGrid_ABFloorRings
    {
        private static void Postfix(ExitMapGrid __instance, Map ___map, BoolGrid ___exitMapGrid)
        {
            if (___map == null || ___exitMapGrid == null)
            {
                return;
            }
            List<IntVec3> cells = null;
            try
            {
                ABBandMap bands = ABBands.CompOf(___map);
                if (bands == null || !bands.Banded || !__instance.MapUsesExitGrid || !ABFloorExitGrid.Ready)
                {
                    return;
                }
                cells = SimplePool<List<IntVec3>>.Get();
                cells.Clear();
                ABFloorExitGrid.CollectRingCells(__instance, bands, ABFloorExitGrid.RingWidth(), cells);
                ___exitMapGrid.Clear();
                for (int i = 0; i < cells.Count; i++)
                {
                    ___exitMapGrid[cells[i]] = true;
                }
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: per-floor exit grid threw (vanilla's ring kept): " + e, 447120955);
            }
            finally
            {
                if (cells != null)
                {
                    cells.Clear();
                    SimplePool<List<IntVec3>>.Return(cells);
                }
            }
        }
    }
}

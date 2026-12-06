using System;
using HarmonyLib;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// Invalidation for the see-below resolve cache (ABBandMap.seeBelowVersion).
    ///
    /// The cached quantity is the GEOMETRIC descent answer of
    /// <c>ABBands.TryResolveVisibleBelow</c>, whose only mutable input is
    /// <c>TerrainGrid.TerrainAt</c> (ShowsBelow tests the terrain def and nothing else;
    /// band geometry is fixed for the life of the map). So the cache is valid exactly as
    /// long as no terrain answer changes.
    ///
    /// ⚠ RULE 16: COUNT THE WRITE PATHS. 1.6's TerrainAt consults THREE grids
    /// (tempGrid, then foundationGrid, then topGrid), written by seven public methods -
    /// SetTerrain, RemoveTopLayer, SetFoundation, RemoveFoundation, SetTempTerrain,
    /// RemoveTempTerrain, SetTerrainColor. Every one of them funnels through the private
    /// <c>DoTerrainChangedEffects</c>, so ONE postfix there covers all seven, present and
    /// future - patching the writers individually would be seven chances to miss the
    /// eighth. The single exception is <c>RemoveGravshipTerrainUnsafe</c>, which writes
    /// grids directly without the funnel; it gets its own postfix below.
    ///
    /// The bump is a per-map version increment (O(1)); nothing is cleared. Cells
    /// re-resolve lazily on next touch. On an unbanded map CompOf returns null and the
    /// postfix is a null test.
    /// </summary>
    [HarmonyPatch(typeof(TerrainGrid), "DoTerrainChangedEffects")]
    public static class Patch_TerrainGrid_ABSeeBelowDirty
    {
        private static void Postfix(Map ___map)
        {
            ABBands.CompOf(___map)?.DirtySeeBelowCache();
        }
    }

    /// <summary>
    /// TryResolveVisibleBelow stops on a level whose see-through cell holds a covering
    /// building (ABBands.CoveredAt, #21), so its per-terrain-version cache must also turn
    /// over when such a building appears or goes. Only covering buildings on see-through
    /// terrain matter, which in play is a wall built on, or removed from, a wall top.
    /// </summary>
    [HarmonyPatch(typeof(EdificeGrid), nameof(EdificeGrid.Register))]
    public static class Patch_EdificeGrid_ABSeeBelowDirty
    {
        internal static void Dirty(Map map, Building ed)
        {
            if (map == null || ed == null || ed.def == null || !ed.def.coversFloor)
            {
                return;
            }
            ABBandMap bands = ABBands.CompOf(map);
            foreach (IntVec3 c in ed.OccupiedRect())
            {
                if (!c.InBounds(map) || !ABBands.ShowsBelow(map.terrainGrid.TerrainAt(c)))
                {
                    continue;
                }
                // Mesh invalidation for lower multi-cell things whose print anchor this
                // moves is the upward mirror's job (DirtyMultiCellFootprints): spawning or
                // removing the building dirties this cell, and the mirror sees the column.
                bands?.DirtySeeBelowCache();
                return;
            }
        }

        private static void Postfix(Map ___map, Building ed)
        {
            Dirty(___map, ed);
        }
    }

    [HarmonyPatch(typeof(EdificeGrid), nameof(EdificeGrid.DeRegister))]
    public static class Patch_EdificeGrid_ABSeeBelowDirtyRemove
    {
        private static void Postfix(Map ___map, Building ed)
        {
            Patch_EdificeGrid_ABSeeBelowDirty.Dirty(___map, ed);
        }
    }

    /// <summary>See above: the one TerrainGrid writer that bypasses
    /// DoTerrainChangedEffects. Gravship moves rewrite terrain wholesale.</summary>
    [HarmonyPatch(typeof(TerrainGrid), nameof(TerrainGrid.RemoveGravshipTerrainUnsafe))]
    public static class Patch_TerrainGrid_ABSeeBelowDirtyGravship
    {
        private static void Postfix(Map ___map, IntVec3 cell)
        {
            ABBands.CompOf(___map)?.DirtySeeBelowCache();
            ABPollutionCount.Invalidate(___map);
            ABCapMemo.Bump();
            // Written without a MapMeshDirty: the cell's reach key can no longer be trusted.
            Patch_MapDrawer_ABDepthShadeReach.ForgetReachKey(___map, cell);
        }
    }

    /// <summary>Under-terrain writes make no MapMeshDirty (ABSkySync.WriteDerived, the wall-top
    /// under-layer preserve after SetTerrain's dirty), so the cap memo's answers are dropped
    /// and a change to the cell's reach key dirties the reach layers.</summary>
    [HarmonyPatch(typeof(TerrainGrid), nameof(TerrainGrid.SetUnderTerrain))]
    public static class Patch_TerrainGrid_ABReachKeyUnder
    {
        private static void Prefix(Map ___map, IntVec3 c, out byte __state)
        {
            __state = 0;
            try
            {
                __state = Patch_MapDrawer_ABDepthShadeReach.ReachKeyBeforeUnderWrite(___map, c);
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: under-terrain reach key threw: " + e, 762195996);
            }
        }

        private static void Postfix(Map ___map, IntVec3 c, byte __state)
        {
            ABCapMemo.Bump();
            try
            {
                Patch_MapDrawer_ABDepthShadeReach.UnderTerrainWritten(___map, c, __state);
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: under-terrain reach key threw: " + e, 762195996);
            }
        }
    }
}

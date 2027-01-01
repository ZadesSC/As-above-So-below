using HarmonyLib;
using Unity.Collections;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// Makes a floor's edge act like the map's edge for fog (#87). Vanilla's flood stops at cells
    /// that are not fogged, so the gutters between floors are never fogged and a reveal cannot
    /// cross or run along them.
    /// </summary>
    [HarmonyPatch(typeof(FogGrid), "SetAllFogged")]
    public static class Patch_FogGrid_ABClearGutters
    {
        private static void Postfix(Map ___map, NativeBitArray ___fogGrid)
        {
            int slot, height;
            ABBandMap bands = ABBands.CompOf(___map);
            if (bands != null && bands.Banded)
            {
                slot = bands.Slot;
                height = bands.bandHeight;
            }
            // GenStep_Fog runs before the carve sets the component up.
            else if (ABBandedGeneration.TryPendingSurfaceRect(___map, out CellRect surface, out slot))
            {
                height = surface.Height;
            }
            else
            {
                return;
            }
            int width = ___map.Size.x;
            for (int z = height; z < ___map.Size.z; z++)
            {
                if (z % slot < height)
                {
                    continue;
                }
                for (int x = 0; x < width; x++)
                {
                    ___fogGrid.Set(___map.cellIndices.CellToIndex(x, z), false);
                }
            }
        }
    }

    /// <summary>Vanilla reveals what is around a removed rock when an open cell beside it is already
    /// visible. A gutter cell is not a place anyone can see from, so it does not count.</summary>
    [HarmonyPatch(typeof(FogGrid), nameof(FogGrid.Notify_FogBlockerRemoved))]
    public static class Patch_FogGrid_ABGutterSeesNothing
    {
        private static bool Prefix(FogGrid __instance, Map ___map, Thing thing)
        {
            if (Current.ProgramState != ProgramState.Playing)
            {
                return true;
            }
            ABBandMap bands = ABBands.CompOf(___map);
            if (bands == null || !bands.Banded)
            {
                return true;
            }
            bool gutter = false;
            foreach (IntVec3 c in GenAdj.CellsAdjacent8Way(thing))
            {
                if (!c.InBounds(___map))
                {
                    continue;
                }
                if (bands.InGutter(c))
                {
                    gutter = true;
                    continue;
                }
                // Vanilla's own test.
                Building edifice = c.GetEdifice(___map);
                if (!__instance.IsFogged(c) && (edifice == null || edifice.def.IsDoor || !edifice.def.MakeFog))
                {
                    return true;
                }
            }
            return !gutter;
        }
    }
}

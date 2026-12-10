using System;
using HarmonyLib;
using RimWorld;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// Vanilla dirties only the sections of a changed cell and its neighbours. Two kinds of art
    /// read further, so a terrain, building, fog or roof change is also sent:
    ///  - on its own floor, to every section within <see cref="RimReach"/> of the cell, with
    ///    AB_StackedRim (SectionLayer_ABMountainCap, SectionLayer_ABStackedSolid and
    ///    SectionLayer_ABRockRootFill listen);
    ///  - on every floor above that can see it, to the sections within reach of its column,
    ///    with AB_StackedBelow. Only SectionLayer_ABRockRootFill reads a floor below: the ground
    ///    under a rock wall's corners, seen through an open neighbour.
    /// </summary>
    [HarmonyPatch(typeof(MapDrawer), nameof(MapDrawer.MapMeshDirty),
        new Type[] { typeof(IntVec3), typeof(ulong), typeof(bool), typeof(bool) })]
    public static class Patch_MapDrawer_ABStackedRimSignal
    {
        private static readonly AccessTools.FieldRef<MapDrawer, Map> MapRef =
            AccessTools.FieldRefAccess<MapDrawer, Map>("map");

        private static bool sending;

        /// <summary>How far from a cell the rim art reads: the rim's fades ask whether a neighbour
        /// is a rim tile, which reads that neighbour's neighbours, and a rock wall's corners read
        /// its eight neighbours' columns.</summary>
        private const int RimReach = 2;

        public static int StackedMirrors;

        private static void Postfix(MapDrawer __instance, IntVec3 loc, ulong dirtyFlags)
        {
            // MapMeshDirty itself does nothing outside play (map generation writes every cell).
            if (sending || Current.ProgramState != ProgramState.Playing)
            {
                return;
            }
            try
            {
                Map map = MapRef(__instance);
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded)
                {
                    return;
                }
                int fromBand = bands.BandOf(loc);
                if (fromBand < 0)
                {
                    return;
                }
                Send(map, bands, loc, fromBand, dirtyFlags);
            }
            catch (Exception e)
            {
                sending = false;
                Log.ErrorOnce(ABLog.Tag + " V2: rim signal threw: " + e, 762195871);
            }
        }

        private static void Send(Map map, ABBandMap bands, IntVec3 loc, int fromBand, ulong dirtyFlags)
        {
            ulong seen = (ulong)MapMeshFlagDefOf.Terrain | (ulong)MapMeshFlagDefOf.Buildings
                | (ulong)MapMeshFlagDefOf.FogOfWar | (ulong)MapMeshFlagDefOf.Roofs;
            if ((dirtyFlags & seen) == 0 || bands.InGutter(loc))
            {
                return;
            }
            sending = true;
            try
            {
                if (fromBand > bands.surfaceBand)
                {
                    DirtyAround(map, bands, loc, fromBand, (ulong)ABDefOf.AB_StackedRim);
                }
                for (int b = fromBand + 1; b < bands.bandCount; b++)
                {
                    IntVec3 above = bands.Translate(loc, b);
                    if (!above.InBounds(map) || bands.InGutter(above))
                    {
                        break;
                    }
                    DirtyAround(map, bands, above, b, (ulong)ABDefOf.AB_StackedBelow);
                    StackedMirrors++;
                    // Floors further up see this cell only through open air here.
                    if (!AnyOpenAround(map, bands, above))
                    {
                        break;
                    }
                }
            }
            finally
            {
                sending = false;
            }
        }

        /// <summary>Every section within <see cref="RimReach"/> of <paramref name="c"/> on its
        /// floor. A custom flag dirties only the cell's own section, so each section the reach
        /// touches is named: the rect's corners cover them all.</summary>
        private static void DirtyAround(Map map, ABBandMap bands, IntVec3 c, int band, ulong flag)
        {
            CellRect r = CellRect.CenteredOn(c, RimReach).ClipInsideMap(map).ClipInsideRect(bands.RectOfBand(band));
            map.mapDrawer.MapMeshDirty(new IntVec3(r.minX, 0, r.minZ), flag);
            map.mapDrawer.MapMeshDirty(new IntVec3(r.minX, 0, r.maxZ), flag);
            map.mapDrawer.MapMeshDirty(new IntVec3(r.maxX, 0, r.minZ), flag);
            map.mapDrawer.MapMeshDirty(new IntVec3(r.maxX, 0, r.maxZ), flag);
        }

        /// <summary>Whether any cell of the 3x3 around <paramref name="c"/> shows the floor
        /// below. The root fill samples neighbours, so an opaque cell next to an open one still
        /// passes the change up.</summary>
        private static bool AnyOpenAround(Map map, ABBandMap bands, IntVec3 c)
        {
            TerrainGrid terrain = map.terrainGrid;
            for (int i = 0; i < 9; i++)
            {
                IntVec3 n = i == 8 ? c : c + GenAdj.AdjacentCells[i];
                if (!n.InBounds(map) || bands.InGutter(n))
                {
                    continue;
                }
                if (ABBands.ShowsBelow(terrain.TerrainAt(n)))
                {
                    return true;
                }
            }
            return false;
        }
    }
}

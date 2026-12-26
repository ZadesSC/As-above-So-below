using System;
using HarmonyLib;
using RimWorld;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// Terrain, building, fog and roof changes also dirty the same-floor rim and wall-corner
    /// layers within <see cref="RimReach"/>. The legacy projected rock root fill additionally
    /// needs AB_StackedBelow when its terrain sample changes on a lower floor.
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

        /// <summary>How far above a changed wall the rooftop is rebuilt: a rooftop's colour is
        /// read from its whole room below, and auto roofed rooms are at most about 18 cells
        /// across (AutoBuildRoofAreaSetter's 320 cell limit).</summary>
        private const int RoofReach = 12;

        /// <summary>
        /// Upper floors draw from this one in two places that stacked rendering does not
        /// otherwise rebuild: roof edges and rooftop colour (walls, roofs and paint below) and
        /// what overhangs their edges (SectionLayer_ABOverhang). Paint arrives as Things.
        /// </summary>
        private static void SendUp(Map map, ABBandMap bands, IntVec3 loc, int fromBand, ulong dirtyFlags)
        {
            ulong wallFlags = (ulong)MapMeshFlagDefOf.Buildings | (ulong)MapMeshFlagDefOf.Roofs;
            ulong things = (ulong)MapMeshFlagDefOf.Things;
            if ((dirtyFlags & (wallFlags | things)) == 0 || !bands.BandExists(fromBand + 1) || bands.InGutter(loc))
            {
                return;
            }
            IntVec3 above = bands.Translate(loc, fromBand + 1);
            if (!above.InBounds(map) || bands.InGutter(above))
            {
                return;
            }
            CellRect band = bands.RectOfBand(fromBand + 1);
            sending = true;
            try
            {
                bool wallChange = (dirtyFlags & wallFlags) != 0
                    || ((dirtyFlags & things) != 0 && (map.edificeGrid[loc]?.def.holdsRoof ?? false));
                if (wallChange)
                {
                    SectionLayer_ABRoofEdge.DirtySections(map, CellRect.CenteredOn(above, RoofReach).ClipInsideRect(band),
                        (ulong)ABDefOf.AB_StackedRoofEdge);
                }
                if ((dirtyFlags & things) != 0)
                {
                    SectionLayer_ABOverhang.ThingsChanged(map, bands, loc, fromBand);
                }
            }
            finally
            {
                sending = false;
            }
        }

        private static void Send(Map map, ABBandMap bands, IntVec3 loc, int fromBand, ulong dirtyFlags)
        {
            SendUp(map, bands, loc, fromBand, dirtyFlags);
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
                if (ABStacked.UseStackedTerrain)
                {
                    return;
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
                if (ABBands.SeesThrough(terrain.TerrainAt(n)))
                {
                    return true;
                }
            }
            return false;
        }
    }
}

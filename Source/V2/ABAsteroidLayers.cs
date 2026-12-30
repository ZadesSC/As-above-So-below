using System.Collections.Generic;
using RimWorld;
using Verse;

namespace AsAboveSoBelow;

internal static class ABAsteroidLayers
{
    internal static void Generate(Map map, ABBandMap bands)
    {
        if (!ABOrbitRules.IsAsteroid(map.Parent))
            return;

        // Odyssey lays natural terrain under caves, ore and ruins. The walls
        // alone would omit the shore and cut tunnels through every level.
        var footprint = new List<IntVec3>();
        TerrainDef terrain = ThingDefOf.Vacstone.building.naturalTerrain;
        foreach (IntVec3 cell in bands.RectOfBand(bands.surfaceBand))
            if (map.terrainGrid.BaseTerrainAt(cell) == terrain)
                footprint.Add(cell);

        using (map.pathing.DisableIncrementalScope())
        {
            Grow(map, bands, new List<IntVec3>(footprint), 1);
            Grow(map, bands, footprint, -1);
        }
    }

    private static void Grow(Map map, ABBandMap bands, List<IntVec3> cells, int direction)
    {
        for (int band = bands.surfaceBand + direction; bands.BandExists(band); band += direction)
        {
            // Erode only the previous outline. Vary the setback independently
            // on each slope while retaining the irregular vanilla coastline.
            GenMorphology.Erode(cells, Rand.RangeInclusive(8, 11), map);
            if (cells.Count == 0)
                return;

            foreach (IntVec3 cell in cells)
            {
                IntVec3 target = bands.Translate(cell, band);
                map.terrainGrid.SetTerrain(target, ThingDefOf.Vacstone.building.naturalTerrain);
                GenSpawn.Spawn(ThingDefOf.Vacstone, target, map);
                // Vanilla roofs all of an asteroid's rock with thin rock.
                map.roofGrid.SetRoof(target, RoofDefOf.RoofRockThin);
            }
        }
    }
}

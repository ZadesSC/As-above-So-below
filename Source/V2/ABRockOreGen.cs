using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Noise;

namespace AsAboveSoBelow
{
    /// <summary>Gives an upper floor's rock the same share of ore as the ground floor's rock.</summary>
    internal static class ABUpperOre
    {
        internal static void Scatter(Map map, ABBandMap bands, CellRect floor, List<IntVec3> walls)
        {
            // Other mods patch the lump step. Vanilla logs a failing step and goes on; without this the
            // whole carve would stop. LevelGen is not tripped, since that would leave later basements solid.
            try
            {
                int target = Mathf.RoundToInt(walls.Count * OreShare(map, bands.RectOfBand(bands.surfaceBand)));
                if (target <= 0)
                {
                    return;
                }
                var rock = new HashSet<IntVec3>(walls);
                using (new ABFloorGenScope(map, floor))
                {
                    ABBandScope.LumpCells = rock;
                    try
                    {
                        new Lumps { count = target, oreCells = target }.Generate(map, default);
                    }
                    finally
                    {
                        // Pop does not clear it when this scope was refused as a nested one.
                        ABBandScope.LumpCells = null;
                    }
                }
            }
            catch (Exception e)
            {
                Log.Error(ABLog.Tag + " V2: ore scatter failed on floor "
                    + (bands.BandOf(floor.CenterCell) - bands.surfaceBand) + ": " + e);
            }
        }

        private static float OreShare(Map map, CellRect floor)
        {
            int rock = 0;
            int ore = 0;
            foreach (IntVec3 c in floor)
            {
                BuildingProperties building = c.GetEdifice(map)?.def.building;
                if (building != null && building.isNaturalRock)
                {
                    rock++;
                    if (building.isResourceRock)
                    {
                        ore++;
                    }
                }
            }
            return rock == 0 ? 0f : (float)ore / rock;
        }

        /// <summary>Vanilla's lump step, stopped once enough cells hold ore.</summary>
        private sealed class Lumps : GenStep_ScatterLumpsMineable
        {
            internal int oreCells;

            private readonly HashSet<IntVec3> placed = new HashSet<IntVec3>();

            // Vanilla's check, but the wall cells are still empty when the ore goes in.
            protected override bool CanScatterAt(IntVec3 c, Map map) =>
                ABBandScope.LumpCells != null && ABBandScope.LumpCells.Contains(c)
                && c.GetEdifice(map)?.def.building.isNaturalRock != false
                && !NearUsedSpot(c, CalculateFinalMinSpacing(map));

            protected override bool TryFindScatterCell(Map map, out IntVec3 result)
            {
                result = IntVec3.Invalid;
                return placed.Count < oreCells && base.TryFindScatterCell(map, out result);
            }

            protected override void ScatterAt(IntVec3 c, Map map, GenStepParams parms, int stackCount = 1)
            {
                base.ScatterAt(c, map, parms, stackCount);
                placed.UnionWith(recentLumpCells);
            }
        }
    }

    /// <summary>Shared rock-type blending, used by the band palettes and the sky
    /// level's mountain stone.</summary>
    internal static class ABRockGen
    {
        internal static List<Perlin> MakeNoises(int count)
        {
            List<Perlin> noises = new List<Perlin>(count);
            for (int i = 0; i < count; i++)
            {
                noises.Add(new Perlin(0.005, 2.0, 0.5, 6, Rand.Range(0, int.MaxValue), QualityMode.Medium));
            }
            return noises;
        }

        internal static int PickIndex(List<Perlin> noises, IntVec3 c)
        {
            int best = 0;
            double bestVal = double.MinValue;
            for (int i = 0; i < noises.Count; i++)
            {
                double v = noises[i].GetValue(c.x, 0.0, c.z);
                if (v > bestVal)
                {
                    bestVal = v;
                    best = i;
                }
            }
            return best;
        }
    }
}

using System;
using HarmonyLib;
using RimWorld;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// §60 THE WILD ANIMAL ECOSYSTEM IS SIZED FROM ONE LEVEL, NOT FROM THE WHOLE STACK.
    ///
    /// ⚠⚠ THE BUG: `WildAnimalSpawner.DesiredTotalAnimalWeight` is literally
    /// `map.Area / (10000f / DesiredAnimalDensity)` - LINEAR IN RAW MAP AREA, with no
    /// weighting for whether a cell is habitable. A banded map IS one Map whose `Size.z` is
    /// `bandCount * Slot`, so a 4-level column asks vanilla for FOUR TIMES the wild animal
    /// population of the same colony unbanded. Each of those is a full `Pawn` with jobs,
    /// needs and pathfinding.
    ///
    /// ⚠ AND IT IS A GAMEPLAY BUG BEFORE IT IS A PERFORMANCE BUG. Ambient wildlife enters
    /// through `RCellFinder.TryFindRandomPawnEntryCell`, which needs open, unroofed ground
    /// at a floor edge with a route to the colony; most basement and sky floors have little
    /// or none. So the 4x herd mostly competes for 1x of usable land.
    ///
    /// ⚠ WHY THE PLANT SPAWNER NEEDS NO EQUIVALENT, which is the instructive contrast.
    /// `WildPlantSpawner` accumulates `GetDesiredPlantsCountAt`, which is FERTILITY WEIGHTED:
    /// solid rock and open air contribute ~0, so its target barely moves however many dead
    /// bands you stack. The animal target uses raw `map.Area` and has no such weighting.
    /// When auditing a vanilla system for band inflation, the question is not "does it read
    /// map.Area" but "does what it reads discount uninhabitable cells".
    ///
    /// The cap applies in play only. `DesiredTotalAnimalWeight` is read by
    /// `AnimalEcosystemFull`, which gates `WildAnimalSpawnerTick` (ongoing repopulation) and
    /// is the loop condition of `GenStep_Animals`. During `GenStep_Animals` the map is not
    /// banded yet (`ABBandMap.Setup` runs after the gensteps), so this postfix returns early
    /// and the starting herd is sized for the whole stack. The gensteps place it across the
    /// whole stack, and the carve then clears every floor but the ground floor, so about one
    /// floor's share survives (measured on a 126-wide three-floor temperate forest: a starting
    /// weight of 2.5 to 4.4 against a one-floor target of 5.9).
    ///
    /// ⚠ THE SPAWN RATE IS DELIBERATELY LEFT ALONE. `WildAnimalSpawnerTick` fires on
    /// `TicksGame % 1213 == 0` and spawns ONE animal against `Rand.Chance(0.0269f *
    /// DesiredAnimalDensity)` - a DENSITY term, not a weight term. So animals still trickle
    /// in at exactly the vanilla cadence; they simply stop sooner. Scaling the rate as well
    /// would double-apply the fix.
    /// </summary>
    [HarmonyPatch(typeof(WildAnimalSpawner), "DesiredTotalAnimalWeight", MethodType.Getter)]
    public static class Patch_WildAnimalSpawner_ABSliceEcosystem
    {
        private static readonly AccessTools.FieldRef<WildAnimalSpawner, Map> MapRef =
            AccessTools.FieldRefAccess<WildAnimalSpawner, Map>("map");

        /// <summary>Observe-only, surfaced in `AB2: pathing report`. A guard that silently
        /// early-returns is indistinguishable from an unimplemented feature (§14).</summary>
        public static int capsApplied;

        public static float lastScale = 1f;

        private static void Postfix(WildAnimalSpawner __instance, ref float __result)
        {
            try
            {
                if (__result <= 0f)
                {
                    return; // density is zero: nothing to scale, and no divide to risk
                }
                Map map = MapRef(__instance);
                if (map == null)
                {
                    return;
                }
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded)
                {
                    return;
                }
                // A slice is one band's rect: `map.Size.x * bandHeight`. Every band is the
                // same height by construction (RectOfBand is `(0, band * Slot, Size.x,
                // bandHeight)`), so "the surface band" here means "any band" - it is named
                // for readability, not because the surface is special.
                int slice = bands.RectOfBand(bands.surfaceBand).Area;
                int area = map.Area;
                // `slice >= area` means a single-band map (or a gutterless degenerate one):
                // the scale would be >= 1 and this would INFLATE the population. Never let
                // that happen - the cap may only ever reduce.
                if (slice <= 0 || area <= 0 || slice >= area)
                {
                    return;
                }
                lastScale = (float)slice / area;
                __result *= lastScale;
                capsApplied++;
            }
            catch (Exception e)
            {
                // ErrorOnce: this getter is read in loops (GenStep_Animals runs it up to
                // 10,000 times), so a bare Log.Error could flood the log.
                Log.ErrorOnce(ABLog.Tag + " V2: animal ecosystem cap threw: " + e,
                    762195938);
            }
        }
    }
}

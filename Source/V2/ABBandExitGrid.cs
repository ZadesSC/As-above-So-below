using System;
using HarmonyLib;
using RimWorld;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// THE RING: "the edge of the world", as a banded map means it - the SURFACE band's own
    /// perimeter, all four sides, not the outer ring of the whole stack.
    ///
    /// Vanilla's ExitMapGrid marks a two-cell ring around CellRect.WholeMap, which on a
    /// banded map lands on the deepest basement's floor rows, the sky band's top rows and
    /// the x-edges of every level - while the surface band's north and south boundaries
    /// (the seams) get nothing. (Vanilla's edge-CELL pickers now use every offered floor's
    /// perimeter, see ABFloorEdgeCells; this exit GRID is still the surface's alone.)
    ///
    /// One definition, two consumers: the IsExitCell verdict and the green overlay. They
    /// MUST agree - a ring the player can see but not use, or use but not see, is worse
    /// than no ring at all.
    /// </summary>
    internal static class ABBandExitRing
    {
        /// <summary>Within the two-cell ring of the surface band's rect - vanilla's own
        /// ring width, applied to the level instead of the stack.</summary>
        internal static bool OnSurfaceRing(Map map, ABBandMap bands, IntVec3 c)
        {
            if (map == null || bands == null || !c.InBounds(map) || bands.InGutter(c)
                || bands.BandOf(c) != bands.surfaceBand)
            {
                return false;
            }
            CellRect r = bands.RectOfBand(bands.surfaceBand);
            return c.x - r.minX <= 1 || r.maxX - c.x <= 1
                || c.z - r.minZ <= 1 || r.maxZ - c.z <= 1;
        }
    }

    /// <summary>
    /// Narrow vanilla's exit ring to the surface band's perimeter - and NOTHING MORE.
    ///
    /// ⚠⚠ THE `MapUsesExitGrid` GUARD IS THE WHOLE PATCH, NOT A FORMALITY. `ShouldBand`
    /// bands only the player's own colony Settlement maps, and `MapUsesExitGridNow` opens
    /// with `if (map.IsPlayerHome) return false` - so on a stock install vanilla's grid is
    /// OFF on 100% of banded maps. An earlier version of this postfix also ADDED cells when
    /// "the grid was off for this map", which did not narrow anything: it MANUFACTURED an
    /// exit grid on the player's colony, where vanilla deliberately has none. The cost was
    /// not theoretical. `FloatMenuOptionProvider_DraftedMove.PawnGotoAction` reads exactly
    /// this method to decide `job.exitMapOnArrival`, so an ordinary move order onto a cell
    /// within two of the surface perimeter - which includes the SEAM ROWS, i.e. mid-screen -
    /// made the colonist walk there and hit `Pawn.ExitMap`. On a home map
    /// `CanExitMapAndJoinOrCreateCaravanNow` is false (it reads `MapUsesExitGrid` itself),
    /// so ExitMap skipped the caravan branch and ran straight to `PassToWorld`: the colonist
    /// left the colony permanently, with no caravan, no letter and no confirmation. And the
    /// ring was INVISIBLE, because `Drawer` early-outs on the same property we were
    /// ignoring. `MultiPawnGotoController` reads it too, so one drag order could do it to a
    /// whole squad.
    ///
    /// So: when vanilla's grid is off, we are off. On a stock install this patch is a no-op
    /// and exit semantics are exactly vanilla's. It comes alive only where another mod turns
    /// the grid on for a colony map - Walk The World does precisely that (§46), which is the
    /// case this was written for - and there it fixes the reported "works in some places,
    /// silent in others": with the ring corrected the surface band's whole perimeter answers
    /// true, and the underground/sky rings answer false, because walking to a basement's
    /// x-edge is not standing at the edge of the world.
    ///
    /// The despawn side of §46 does NOT ride on this: a leaver on any floor's edge leaves
    /// through vanilla's own `OnEdge` arrival check, which ABFloorEdges extends to every
    /// floor's perimeter.
    ///
    /// COMPOSITION RULES:
    ///   * __runOriginal: when another mod's prefix vetoed the call (WTW skips its own
    ///     special walk-in maps), the verdict is theirs and this patch stands down.
    ///   * A cell vanilla already accepted is only ever POSITION-filtered, never
    ///     re-validated - walkability was the grid builder's call to make.
    ///   * A cell this patch ADDS gets the walkable + unfogged test the grid builder
    ///     would have applied.
    /// </summary>
    [HarmonyPatch(typeof(ExitMapGrid), nameof(ExitMapGrid.IsExitCell))]
    public static class Patch_ExitMapGrid_ABSurfaceRing
    {
        internal static readonly AccessTools.FieldRef<ExitMapGrid, Map> MapRef =
            AccessTools.FieldRefAccess<ExitMapGrid, Map>("map");

        private static void Postfix(ExitMapGrid __instance, IntVec3 c, ref bool __result,
            bool __runOriginal)
        {
            try
            {
                if (!__runOriginal)
                {
                    return; // a foreign prefix decided; respect it
                }
                // ⚠ See the class note. No exit grid means no exit cells, ours included.
                // The original already read this (it is tick-cached), so it cannot throw
                // here without having thrown there first.
                if (!__instance.MapUsesExitGrid)
                {
                    return;
                }
                Map map = MapRef(__instance);
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded)
                {
                    return;
                }
                bool onRing = ABBandExitRing.OnSurfaceRing(map, bands, c);
                if (__result)
                {
                    // Vanilla marked it (a stack-edge cell): keep only the surface band's.
                    if (!onRing)
                    {
                        __result = false;
                    }
                    return;
                }
                // Vanilla missed it (a seam-side perimeter cell): add it with the checks
                // the grid builder applies to its own.
                if (onRing && c.Walkable(map) && !c.Fogged(map))
                {
                    __result = true;
                }
            }
            catch
            {
                // Exit semantics must fail open to vanilla's answer.
            }
        }
    }

    /// <summary>
    /// The same correction for the GREEN OVERLAY, so what the player sees is what the game
    /// will do.
    ///
    /// `ExitMapGrid` is its own `ICellBoolGiver`: the drawer asks `GetCellBool`, which reads
    /// the raw `Grid` bitmap and never goes near `IsExitCell`. Correcting only the verdict
    /// therefore left the overlay lying in BOTH directions on a banded map - painted green
    /// over basement floor rows and sky rooftops that are not exits, and silent along the
    /// surface seams that are. This postfix mirrors the verdict patch cell for cell.
    ///
    /// No dirty-tracking is added: our added cells depend on `Walkable`, and vanilla already
    /// re-runs the drawer on `Notify_LOSBlockerSpawned/Despawned`, which is the same
    /// granularity its own `IsGoodExitCell` result has.
    /// </summary>
    [HarmonyPatch(typeof(ExitMapGrid), nameof(ExitMapGrid.GetCellBool))]
    public static class Patch_ExitMapGrid_ABSurfaceRingDraw
    {
        private static void Postfix(ExitMapGrid __instance, int index, ref bool __result,
            bool __runOriginal)
        {
            try
            {
                if (!__runOriginal || !__instance.MapUsesExitGrid)
                {
                    return;
                }
                Map map = Patch_ExitMapGrid_ABSurfaceRing.MapRef(__instance);
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded)
                {
                    return;
                }
                IntVec3 c = map.cellIndices.IndexToCell(index);
                bool onRing = ABBandExitRing.OnSurfaceRing(map, bands, c);
                if (__result)
                {
                    if (!onRing)
                    {
                        __result = false;
                    }
                    return;
                }
                // Vanilla's GetCellBool already excludes fogged cells from its own answer,
                // so an added cell owes the same two tests as in the verdict patch.
                if (onRing && c.Walkable(map) && !map.fogGrid.IsFogged(index))
                {
                    __result = true;
                }
            }
            catch
            {
                // A wrong overlay is cosmetic; an exception during map draw is not.
            }
        }
    }
}

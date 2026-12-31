using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;

namespace AsAboveSoBelow;

/// <summary>
/// The exit spot the Form Caravan dialog picks on a banded map (issue #433).
///
/// Vanilla looks for the map edge nearest the pawns' average position, then for one every
/// colonist can reach on the sides toward the destination, then for the one most of them can
/// reach. Each step runs here on the floors the "Map edges" setting offers:
///   * the average is taken with every pawn on one floor;
///   * the nearest-edge search passes edge regions that offer no exit;
///   * the last step scans the sides of the offered floors, not of the whole stack.
/// </summary>
internal static class ABCaravanExit
{
    private static readonly AccessTools.FieldRef<Dialog_FormCaravan, Map> DialogMap =
        AccessTools.FieldRefAccess<Dialog_FormCaravan, Map>("map");

    /// <summary>Vanilla's average of the chosen pawns' positions, taken on the floor most of
    /// them are on. A tie goes to the floor nearest the ground, the upper one first.</summary>
    private static IntVec3 AverageOnOneFloor(ABBandMap bands, List<Pawn> pawns)
    {
        int floor = pawns.GroupBy(p => bands.BandOf(p.Position))
            .OrderByDescending(g => g.Count())
            .ThenBy(g => Math.Abs(g.Key - bands.surfaceBand))
            .ThenByDescending(g => g.Key)
            .First().Key;
        return pawns.Aggregate(IntVec3.Zero, (sum, p) => sum + bands.Translate(p.Position, floor)) / pawns.Count;
    }

    private static bool TryFindClosestEdgeCellTo(IntVec3 root, Map map, out IntVec3 result, Dialog_FormCaravan dialog)
    {
        ABBandMap bands = ABBands.CompOf(map);
        if (bands != null && bands.Banded)
        {
            root = AverageOnOneFloor(bands, TransferableUtility.GetPawnsFromTransferables(dialog.transferables));
        }
        return RCellFinder.TryFindClosestEdgeCellTo(root, map, out result);
    }

    private static IEnumerable<IntVec3> EdgeCells(ref CellRect wholeMap, Rot4 side, Dialog_FormCaravan dialog)
    {
        ABBandMap bands = ABBands.CompOf(DialogMap(dialog));
        if (bands == null || !bands.Banded)
        {
            return wholeMap.GetEdgeCells(side);
        }
        return Enumerable.Range(0, ABFloorEdgeCells.OfferedFloorCount(bands))
            .SelectMany(i => bands.RectOfBand(ABFloorEdgeCells.OfferedFloor(bands, i)).GetEdgeCells(side));
    }

    /// <summary>Replaces the method's one call to <paramref name="target"/> with
    /// <paramref name="replacement"/>, which also takes the dialog.</summary>
    private static IEnumerable<CodeInstruction> Redirect(IEnumerable<CodeInstruction> instructions,
        MethodInfo target, string replacement)
    {
        return new CodeMatcher(instructions)
            .MatchStartForward(new CodeMatch(i => i.Calls(target)))
            .ThrowIfInvalid("Missing call to " + target.Name + " in the caravan dialog")
            .InsertAndAdvance(new CodeInstruction(OpCodes.Ldarg_0))
            .SetInstruction(CodeInstruction.Call(typeof(ABCaravanExit), replacement))
            .InstructionEnumeration();
    }

    [HarmonyPatch(typeof(Dialog_FormCaravan), "TryFormAndSendCaravan")]
    private static class Patch_Start
    {
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
            Redirect(instructions, AccessTools.Method(typeof(RCellFinder), nameof(RCellFinder.TryFindClosestEdgeCellTo)),
                nameof(TryFindClosestEdgeCellTo));
    }

    [HarmonyPatch(typeof(Dialog_FormCaravan), "TryFindExitSpot",
        new[] { typeof(List<Pawn>), typeof(bool), typeof(Rot4), typeof(IntVec3) },
        new[] { ArgumentType.Normal, ArgumentType.Normal, ArgumentType.Normal, ArgumentType.Out })]
    private static class Patch_LastResort
    {
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
            Redirect(instructions, AccessTools.Method(typeof(CellRect), nameof(CellRect.GetEdgeCells)), nameof(EdgeCells));
    }

    /// <summary>Vanilla's search, except that it passes a region with no offered edge cell.
    /// Regions on the stack's own boundary are flagged as map edge in every mode (see
    /// ABFloorEdges.RegionEdgeFlag); vanilla stopped at one and then found no cell in it.</summary>
    [HarmonyPatch(typeof(RCellFinder), nameof(RCellFinder.TryFindClosestEdgeCellTo))]
    private static class Patch_ClosestEdge
    {
        private static bool Prefix(IntVec3 root, Map map, ref IntVec3 result, ref bool __result)
        {
            ABBandMap bands = ABBands.CompOf(map);
            if (bands == null || !bands.Banded)
            {
                return true;
            }
            result = IntVec3.Invalid;
            __result = false;
            Region start = root.GetRegion(map);
            if (start == null)
            {
                return false;
            }
            TraverseParms parms = TraverseParms.For(TraverseMode.PassDoors);
            Region exit = null;
            RegionTraverser.BreadthFirstTraverse(start, (Region from, Region r) => r.Allows(parms, false), (Region r) =>
            {
                if (!r.touchesMapEdge || !ABFloorEdges.RegionTouchesOfferedEdge(bands, map, r))
                {
                    return false;
                }
                exit = r;
                return true;
            });
            if (exit != null)
            {
                __result = CellFinder.TryFindRandomEdgeCellWith(c => c.GetRegion(map) == exit, map, 0f, out result);
            }
            return false;
        }
    }
}

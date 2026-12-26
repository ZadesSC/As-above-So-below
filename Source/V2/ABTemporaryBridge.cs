using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;

namespace AsAboveSoBelow;

/// <summary>Lets a bridge be planned over a temporary bridge (#395). Vanilla refuses any foundation where
/// there is one already. Its other checks still apply, so the new bridge must hold the link on it.</summary>
[HarmonyPatch(typeof(GenConstruct), nameof(GenConstruct.CanPlaceBlueprintAt_NewTemp))]
internal static class ABTemporaryBridgePlacement
{
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var original = AccessTools.Method(typeof(TerrainGrid), nameof(TerrainGrid.FoundationAt), new[] { typeof(IntVec3) });
        int replaced = 0;
        foreach (var code in instructions)
        {
            if (code.Calls(original))
            {
                yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(code);
                yield return CodeInstruction.Call(typeof(ABTemporaryBridgePlacement), nameof(FoundationAt));
                replaced++;
            }
            else yield return code;
        }
        if (replaced == 0) Log.Error("[As above, So below] Bridges can't be built over temporary bridges: vanilla's check was not found.");
    }

    private static TerrainDef FoundationAt(TerrainGrid grid, IntVec3 cell, BuildableDef def)
    {
        TerrainDef foundation = grid.FoundationAt(cell);
        return foundation != null && foundation == ABDefOf.AB_TemporaryBridge && def is TerrainDef { bridge: true } ? null : foundation;
    }
}

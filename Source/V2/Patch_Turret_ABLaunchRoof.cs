using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;

namespace AsAboveSoBelow;

/// <summary>
/// Mortars refuse to fire under an upper floor, as vanilla refuses under a roof. Extends the
/// turret's own roof tests: starting a shot, the attack command and the inspect text. Combat
/// Extended's turret has the same three.
/// </summary>
[HarmonyPatch]
internal static class Patch_Turret_ABLaunchRoof
{
    private static readonly MethodInfo gridRoofed =
        AccessTools.Method(typeof(RoofGrid), nameof(RoofGrid.Roofed), new[] { typeof(IntVec3) });
    private static readonly MethodInfo cellRoofed =
        AccessTools.Method(typeof(GridsUtility), nameof(GridsUtility.Roofed));
    private static readonly AccessTools.FieldRef<RoofGrid, Map> mapOf =
        AccessTools.FieldRefAccess<RoofGrid, Map>("map");

    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach (Type turret in new[]
                 { typeof(Building_TurretGun), AccessTools.TypeByName("CombatExtended.Building_TurretGunCE") })
        {
            if (turret == null)
            {
                continue;
            }
            yield return AccessTools.DeclaredMethod(turret, "TryStartShootSomething");
            yield return AccessTools.DeclaredMethod(turret, "GetInspectString");
            yield return AccessTools.EnumeratorMoveNext(AccessTools.DeclaredMethod(turret, "GetGizmos"));
        }
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,
        MethodBase original)
    {
        bool found = false;
        foreach (CodeInstruction code in instructions)
        {
            bool grid = code.Calls(gridRoofed);
            if (grid || code.Calls(cellRoofed))
            {
                found = true;
                code.opcode = OpCodes.Call;
                code.operand = grid ? AccessTools.Method(typeof(Patch_Turret_ABLaunchRoof), nameof(GridCovered))
                    : AccessTools.Method(typeof(Patch_Turret_ABLaunchRoof), nameof(CellCovered));
            }
            yield return code;
        }
        if (!found)
        {
            Log.Warning(ABLog.Tag + " could not find the mortar roof check in " + original.FullDescription());
        }
    }

    private static bool GridCovered(RoofGrid grid, IntVec3 cell) => ABMortarFlight.Covered(mapOf(grid), cell);

    private static bool CellCovered(IntVec3 cell, Map map) => ABMortarFlight.Covered(map, cell);
}

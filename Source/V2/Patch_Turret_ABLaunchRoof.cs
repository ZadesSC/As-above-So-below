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

    internal static IEnumerable<Type> Turrets => new[]
    {
        typeof(Building_TurretGun), AccessTools.TypeByName("CombatExtended.Building_TurretGunCE")
    }.Where(type => type != null);

    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach (Type turret in Turrets)
        {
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

/// <summary>Mortars choosing their own targets skip any under an upper floor that stops shells,
/// as vanilla skips targets under a thick roof.</summary>
[HarmonyPatch]
internal static class Patch_Turret_ABShelteredTarget
{
    private static IEnumerable<MethodBase> TargetMethods() =>
        Patch_Turret_ABLaunchRoof.Turrets.Select(turret => AccessTools.DeclaredMethod(turret, "IsValidTarget"));

    private static void Postfix(Building_Turret __instance, Thing t, ref bool __result)
    {
        if (__result && __instance.def.building.IsMortar && ABMortarFlight.StoppedAbove(t.Map, t.Position))
        {
            __result = false;
        }
    }
}

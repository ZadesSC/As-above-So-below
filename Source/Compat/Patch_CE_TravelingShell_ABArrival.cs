using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow;

/// <summary>A shell arriving from the world map starts within its target's floor and above every
/// floor over it. CE starts it three quarters of the way to the map's edge, which from the north
/// or south is on another floor.</summary>
[HarmonyPatch]
internal static class Patch_CE_TravelingShell_ABArrival
{
    /// <summary>Rows per floor while CE launches an arriving shell, otherwise 0.</summary>
    [ThreadStatic] private static int arrivingSlot;

    private static MethodBase TargetMethod()
    {
        Type shell = AccessTools.TypeByName("CombatExtended.TravelingShell");
        return shell == null ? null : AccessTools.DeclaredMethod(shell, "LaunchProjectile",
            new[] { typeof(IntVec3), typeof(LocalTargetInfo), typeof(Map) });
    }

    private static bool Prepare() => TargetMethod() != null;

    private static void Prefix(ref IntVec3 __0, LocalTargetInfo __1, Map __2)
    {
        IntVec3 target = __1.Cell;
        if (!ABCombatV2.Enabled || ABBands.CompOf(__2) is not { Banded: true } bands || bands.InGutter(target))
            return;

        arrivingSlot = bands.Slot;
        int south = bands.BandOf(target) * bands.Slot;
        float mapEdge = __0.z + (__0.z - target.z) / 3f;
        float floorEdge = Mathf.Clamp(mapEdge, south, south + bands.bandHeight);
        if (floorEdge == mapEdge)
            return;
        float scale = (floorEdge - target.z) / (mapEdge - target.z);
        __0 = (target.ToVector3() + (__0 - target).ToVector3() * scale).ToIntVec3();
    }

    private static void Finalizer() => arrivingSlot = 0;

    [HarmonyPatch]
    private static class Launched
    {
        private static MethodBase TargetMethod() => ABCECompat.ProjectileCE == null ? null
            : AccessTools.DeclaredMethod(ABCECompat.ProjectileCE, "Launch",
                new[] { typeof(Thing), typeof(Vector2), typeof(Thing) });

        private static bool Prepare() => TargetMethod() != null;

        private static void Postfix(Thing __instance)
        {
            if (arrivingSlot == 0)
                return;
            arrivingSlot = 0;
            ABCEFlight.BeginArrival(__instance);
        }
    }

    /// <summary>CE looks up the arriving shell's cell on its launcher's map. The row within the floor
    /// is the one it would look up without floors. The full row can be past the end of that map.</summary>
    [HarmonyPatch]
    private static class LauncherRoof
    {
        private static MethodBase TargetMethod() => ABCECompat.ProjectileCE == null ? null
            : AccessTools.DeclaredMethod(ABCECompat.ProjectileCE, "Launch", new[] { typeof(Thing), typeof(Vector2),
                typeof(float), typeof(float), typeof(float), typeof(float), typeof(Thing), typeof(float) });

        private static bool Prepare() => TargetMethod() != null;

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
            instructions.MethodReplacer(AccessTools.Method(typeof(GridsUtility), nameof(GridsUtility.Roofed)),
                AccessTools.Method(typeof(LauncherRoof), nameof(Roofed)));

        private static bool Roofed(IntVec3 cell, Map map)
        {
            if (arrivingSlot > 0)
                cell.z %= arrivingSlot;
            return cell.Roofed(map);
        }
    }
}

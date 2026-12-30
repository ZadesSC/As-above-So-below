using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld.Planet;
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

    private static void Prefix(LocalTargetInfo __1, Map __2)
    {
        if (ABCombatV2.Enabled && ABBands.CompOf(__2) is { Banded: true } bands && !bands.InGutter(__1.Cell))
            arrivingSlot = bands.Slot;
    }

    private static void Finalizer() => arrivingSlot = 0;

    /// <summary>CE measures the shell's start against the bounds of the map. This gives it the bounds
    /// of the target's floor. Instant shots keep the map's bounds.</summary>
    [HarmonyPatch]
    private static class StartBounds
    {
        private static MethodBase TargetMethod()
        {
            Type shell = AccessTools.TypeByName("CombatExtended.TravelingShell");
            return shell == null ? null : AccessTools.DeclaredMethod(shell, "TryShell", new[] { typeof(WorldObject) });
        }

        private static bool Prepare() => TargetMethod() != null;

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            MethodInfo instant = AccessTools.PropertyGetter(original.DeclaringType, "IsInstant");
            MethodInfo intersect = AccessTools.Method(typeof(Bounds), nameof(Bounds.IntersectRay),
                new[] { typeof(Ray), typeof(float).MakeByRefType() });
            bool found = false;
            foreach (CodeInstruction code in instructions)
            {
                if (instant == null || !code.Calls(intersect))
                {
                    yield return code;
                    continue;
                }
                found = true;
                yield return new CodeInstruction(OpCodes.Ldarg_1).MoveLabelsFrom(code).MoveBlocksFrom(code);
                yield return new CodeInstruction(OpCodes.Ldarg_0);
                yield return new CodeInstruction(OpCodes.Call, instant);
                yield return CodeInstruction.Call(typeof(StartBounds), nameof(IntersectFloor));
            }
            if (!found)
                Log.Warning(ABLog.Tag + " CE arriving shell could not locate the map bounds.");
        }

        private static bool IntersectFloor(ref Bounds bounds, Ray ray, out float distance, WorldObject target, bool instant)
        {
            IntVec3 cell = ray.origin.ToIntVec3();
            if (!instant && ABCombatV2.Enabled && ABBands.CompOf(((MapParent)target).Map) is { Banded: true } bands && !bands.InGutter(cell))
            {
                float width = bounds.size.x;
                bounds = new Bounds(new Vector3(width / 2f, 0f, bands.BandOf(cell) * bands.Slot + bands.bandHeight / 2f),
                    new Vector3(width, Mathf.Max(width, bands.bandHeight), bands.bandHeight));
            }
            return bounds.IntersectRay(ray, out distance);
        }
    }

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

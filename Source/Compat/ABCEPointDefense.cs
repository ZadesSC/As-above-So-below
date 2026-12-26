using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow;

internal static class ABCEPointDefense
{
    private static readonly Type projectileVerb = AccessTools.TypeByName("CombatExtended.VerbCIWSProjectile");
    private static readonly Type interceptor = AccessTools.TypeByName("CombatExtended.ProjectileCE_CIWS");
    private static readonly Type turret = AccessTools.TypeByName("CombatExtended.Building_CIWS_CE");
    private static readonly MethodInfo predict = projectileVerb == null ? null : AccessTools.DeclaredMethod(projectileVerb, "PredictPositions");
    private static readonly MethodInfo collide = interceptor == null ? null : AccessTools.DeclaredMethod(interceptor, "CanCollideWith");
    private static readonly MethodInfo turretTick = turret == null ? null : AccessTools.DeclaredMethod(turret, "Tick");

    private static bool OnAimFloor(Thing observer, Thing shell, out Vector3 offset)
    {
        offset = default;
        if (observer == null || shell == null || !shell.Spawned || observer.Map != shell.Map
            || !ABCEFlight.IsPhysicalMortar(shell) || ABBands.CompOf(shell.Map) is not { } bands
            || !ABCEFlight.TryGetMortarAimBand(shell, bands, out int aimBand)
            || bands.BandOf(observer.Position) != aimBand)
            return false;

        int floors = bands.BandOf(shell.Position) - aimBand;
        if (floors < 0)
            return false;
        offset = new Vector3(0f, floors * ABShaft.StoreyHeight, -floors * bands.Slot);
        return true;
    }

    internal static bool KeepNativeFlight(Thing round, Thing shooter, Thing target) =>
        interceptSeams && interceptor.IsInstanceOfType(round) && OnAimFloor(shooter, target, out _);

    internal static bool UsesProjectedAim(Verb verb, Thing shell) =>
        projectileVerb?.IsInstanceOfType(verb) == true && TryGetProjection(verb.Caster, shell, out _);

    private static bool TryGetProjection(Thing observer, Thing shell, out Vector3 offset)
    {
        offset = default;
        return interceptSeams && OnAimFloor(observer, shell, out offset) && offset != Vector3.zero;
    }

    private static bool interceptSeams;

    [HarmonyPatch]
    private static class Prediction
    {
        private static bool Prepare() => predict != null && collide != null && ABCEFlight.HasMortarDrawPosition;
        private static MethodBase TargetMethod() => predict;

        private static void Postfix(Verb __instance, Thing __0, int __1, ref IEnumerable<Vector3> __result)
        {
            if (TryGetProjection(__instance.Caster, __0, out Vector3 offset))
                __result = ABCEFlight.ProjectMortarPredictions(__0, __result, __1, offset);
        }
    }

    [HarmonyPatch]
    private static class TargetDrawPosition
    {
        private static bool Prepare() => predict != null && collide != null && ABCEFlight.HasMortarDrawPosition;
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return collide;
            if (turretTick != null)
                yield return turretTick;
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var code = instructions.ToList();
            MethodInfo drawPos = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.DrawPos));
            var reads = code.Where(instruction => instruction.Calls(drawPos)).ToList();
            // CE reads the target first and the defending turret or round second.
            if (reads.Count != 2)
            {
                if (original == collide)
                    interceptSeams = false;
                Log.Warning(ABLog.Tag + " could not locate CE point-defense target position in " + original.Name);
                return code;
            }

            var targetRead = reads[0];
            int index = code.IndexOf(targetRead);
            code.Insert(index, new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(targetRead).MoveBlocksFrom(targetRead));
            targetRead.opcode = OpCodes.Call;
            targetRead.operand = AccessTools.Method(typeof(TargetDrawPosition), nameof(DrawInAimFloor));
            if (original == collide)
                interceptSeams = true;
            return code;
        }

        private static Vector3 DrawInAimFloor(Thing target, Thing observer) =>
            TryGetProjection(observer, target, out Vector3 offset)
                ? ABCEFlight.MortarDrawPosition(target, offset)
                : target.DrawPos;
    }
}

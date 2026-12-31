using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow;

/// <summary>
/// Combat Extended adds aim time for distance (WarmupComplete) and removes some when the next
/// shot is close in direction to the last one (RecalculateWarmupTicks). Both subtract map
/// positions, so a target on another floor would count as a whole floor's rows further away.
/// These patches replace only that subtraction; CE's formulas stay as they are.
/// </summary>
[HarmonyPatch]
internal static class Patch_CE_AimTime_ABCrossBand
{
    private static Type VerbShootCE => AccessTools.TypeByName("CombatExtended.Verb_ShootCE");

    private static IEnumerable<MethodBase> TargetMethods()
    {
        Type type = VerbShootCE;
        if (type == null)
        {
            yield break;
        }
        foreach (string name in new[] { "WarmupComplete", "RecalculateWarmupTicks" })
        {
            MethodInfo method = AccessTools.DeclaredMethod(type, name, Type.EmptyTypes);
            if (method != null)
            {
                yield return method;
            }
        }
    }

    private static bool Prepare() => TargetMethods().Any();

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> input, MethodBase original)
    {
        bool distance = original.Name == "WarmupComplete";
        Type operand = distance ? typeof(IntVec3) : typeof(Vector3);
        MethodInfo subtract = AccessTools.Method(operand, "op_Subtraction", new[] { operand, operand });
        MethodInfo local = AccessTools.Method(typeof(Patch_CE_AimTime_ABCrossBand),
            distance ? nameof(CellDelta) : nameof(AimDelta));
        var code = new List<CodeInstruction>(input);
        if (code.Count(i => i.Calls(subtract)) != 1)
        {
            Log.Warning(ABLog.Tag + " could not correct Combat Extended's cross-floor aim time in " + original.Name + ".");
            return code;
        }
        int at = code.FindIndex(i => i.Calls(subtract));
        code[at].opcode = OpCodes.Call;
        code[at].operand = local;
        code.Insert(at, new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(code[at]).MoveBlocksFrom(code[at]));
        return code;
    }

    /// <summary>Target cell minus caster cell, with the target on the caster's floor.</summary>
    private static IntVec3 CellDelta(IntVec3 target, IntVec3 caster, Verb verb)
    {
        if (!ABCombatV2.OwnsPair(verb, caster, verb.CurrentTarget))
        {
            return target - caster;
        }
        ABBandMap bands = ABBands.CompOf(verb.caster.Map);
        return bands.Translate(target, bands.BandOf(caster)) - caster;
    }

    /// <summary>
    /// The direction to the target as the shot itself will take it, so it can be compared with
    /// CE's lastShotRotation: from the solved muzzle to the solved aim point, on one floor.
    /// </summary>
    private static Vector3 AimDelta(Vector3 target, Vector3 source, Verb verb)
    {
        IntVec3 root = verb.caster.Position;
        LocalTargetInfo current = verb.CurrentTarget;
        if (!ABCombatV2.OwnsPair(verb, root, current))
        {
            return target - source;
        }
        if (ABCombatV2.TrySolve(verb, root, current, out ABShotSolution sol) && !sol.overhead)
        {
            // CE has already added the target's lean to its centre. Keep that part.
            Vector3 centre = current.Thing?.TrueCenter() ?? current.Cell.ToVector3Shifted();
            target += new Vector3(sol.aim.x - centre.x, 0f, sol.aim.y - centre.z);
            source = new Vector3(sol.muzzle.x, source.y, sol.muzzle.y);
        }
        ABBandMap bands = ABBands.CompOf(verb.caster.Map);
        target.z += (bands.BandOf(root) - bands.BandOf(current.Cell)) * bands.Slot;
        return target - source;
    }
}

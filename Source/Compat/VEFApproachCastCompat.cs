using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace AsAboveSoBelow
{
    [HarmonyPatch]
    internal static class Patch_VEFApproach_ABRequireArrival
    {
        private static readonly MethodInfo NativeAdvance =
            AccessTools.Method(typeof(JobDriver), nameof(JobDriver.ReadyForNextToil), Type.EmptyTypes);

        private static MethodInfo TargetMethod()
        {
            Type driver = AccessTools.TypeByName("VEF.Abilities.JobDriver_GotoTargetAndCastAbilityOnce");
            return driver == null ? null : AccessTools.DeclaredMethod(driver, "<GotoToils>b__1_1", Type.EmptyTypes);
        }

        private static bool Prepare() => TargetMethod()?.ReturnType == typeof(void) && NativeAdvance != null;

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> code = instructions.ToList();
            if (code.Count(instruction => instruction.Calls(NativeAdvance)) == 2)
            {
                MethodInfo advance = AccessTools.Method(typeof(Patch_VEFApproach_ABRequireArrival), nameof(Advance));
                foreach (CodeInstruction instruction in code.Where(instruction => instruction.Calls(NativeAdvance)))
                {
                    instruction.operand = advance;
                }
            }
            return code;
        }

        private static void Advance(JobDriver driver)
        {
            Pawn pawn = driver.pawn;
            Map map = pawn.Map;
            LocalTargetInfo target = driver.job.targetA;
            // VEF can advance into warmup when it finds no reachable interaction
            // cell. An approach across storeys must actually arrive first.
            if (target.IsValid && (!target.HasThing || target.Thing.MapHeld == map)
                && ABCombatAbilities.DifferentBands(map, pawn.Position, target.Cell, out _))
            {
                Messages.Message("AbilityCannotReachTarget".Translate(), target.ToTargetInfo(map),
                    MessageTypeDefOf.RejectInput, historical: false);
                driver.EndJobWith(JobCondition.Incompletable);
                return;
            }
            driver.ReadyForNextToil();
        }
    }
}

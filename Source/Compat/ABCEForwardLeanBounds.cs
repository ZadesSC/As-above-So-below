using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    // CE normally centers the pawn's bounds on DrawPos. A return shot needs the same
    // gameplay position on both sides of the solver and collision test, even off camera.
    [HarmonyPatch]
    internal static class ABCEForwardLeanBounds
    {
        private static Func<Thing, Bounds> nativeBounds;

        private static MethodInfo BoundsMethod()
        {
            Type utility = AccessTools.TypeByName("CombatExtended.CE_Utility");
            return utility == null ? null : AccessTools.Method(utility, "GetBoundsFor", new[] { typeof(Thing) });
        }

        private static MethodBase TargetMethod()
        {
            Type projectile = ABCECompat.ProjectileCE;
            return projectile == null ? null : AccessTools.DeclaredMethod(projectile, "CanCollideWith",
                new[] { typeof(Thing), typeof(float).MakeByRefType() });
        }

        private static bool Prepare()
            => TargetMethod() != null && BoundsMethod()?.ReturnType == typeof(Bounds);

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            => ReplaceBoundsReads(code);

        internal static IEnumerable<CodeInstruction> ReplaceBoundsReads(IEnumerable<CodeInstruction> code)
        {
            MethodInfo original = BoundsMethod();
            if (original?.ReturnType != typeof(Bounds))
            {
                return code;
            }
            nativeBounds ??= AccessTools.MethodDelegate<Func<Thing, Bounds>>(original);
            MethodInfo replacement = AccessTools.Method(typeof(ABCEForwardLeanBounds), nameof(BoundsFor));
            var result = new List<CodeInstruction>();
            foreach (CodeInstruction instruction in code)
            {
                if (instruction.Calls(original))
                {
                    result.Add(new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(instruction).MoveBlocksFrom(instruction));
                    result.Add(new CodeInstruction(OpCodes.Call, replacement));
                }
                else
                {
                    result.Add(instruction);
                }
            }
            return result;
        }

        private static Bounds BoundsFor(Thing target, Thing projectile)
        {
            Bounds bounds = nativeBounds(target);
            if (target is Pawn pawn && ABCEFlight.HasExposedTarget(projectile, pawn))
            {
                Vector2 aim = ABForwardLean.TryGetAim(pawn, out Vector2 exposed) ? exposed : ABShaft.Center(pawn.Position);
                bounds.center = new Vector3(aim.x, bounds.center.y, aim.y);
            }
            return bounds;
        }
    }
}

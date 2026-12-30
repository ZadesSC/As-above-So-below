using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;

namespace AsAboveSoBelow;

[HarmonyPatch]
internal static class Patch_CE_HeightFuse_ABMortar
{
    private static readonly Type fuse = AccessTools.TypeByName("CombatExtended.ProjectileCE_HeightFuse");
    private static readonly string[] methods = { "Tick", "Impact", "HeightFuseAirBurst" };

    private static MethodInfo Resolve(string name) =>
        AccessTools.DeclaredMethod(fuse, name, name == "Impact" ? new[] { typeof(Thing) } : Type.EmptyTypes);

    private static bool Prepare() => fuse != null && methods.All(name => Resolve(name) != null)
        && AccessTools.DeclaredPropertyGetter(fuse, "detonationHeight") != null;

    private static IEnumerable<MethodBase> TargetMethods() => methods.Select(Resolve);

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,
        MethodBase original, ILGenerator il)
    {
        MethodInfo height = AccessTools.DeclaredPropertyGetter(fuse, "detonationHeight");
        MethodInfo tick = AccessTools.DeclaredMethod(ABCECompat.ProjectileCE, "Tick", Type.EmptyTypes);
        bool found = false;
        foreach (CodeInstruction instruction in instructions)
        {
            if (original.Name == "HeightFuseAirBurst" && instruction.opcode == OpCodes.Div)
            {
                yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(instruction).MoveBlocksFrom(instruction);
                yield return CodeInstruction.Call(typeof(Patch_CE_HeightFuse_ABMortar), nameof(BurstFraction));
                continue;
            }

            yield return instruction;
            if (instruction.Calls(height))
            {
                found = true;
                yield return new CodeInstruction(OpCodes.Ldarg_0);
                yield return CodeInstruction.Call(typeof(Patch_CE_HeightFuse_ABMortar), nameof(LocalHeight));
            }
            else if (original.Name == "Tick" && instruction.Calls(tick))
            {
                Label checkFuse = il.DefineLabel();
                yield return new CodeInstruction(OpCodes.Ldarg_0);
                yield return CodeInstruction.Call(typeof(Patch_CE_HeightFuse_ABMortar), nameof(Stopped));
                yield return new CodeInstruction(OpCodes.Brfalse, checkFuse);
                yield return new CodeInstruction(OpCodes.Ret);
                yield return new CodeInstruction(OpCodes.Nop).WithLabels(checkFuse);
            }
        }
        if (!found)
        {
            Log.Warning(ABLog.Tag + " CE height fuse could not locate the detonation height in " + original.Name);
        }
    }

    // A physical mortar step can begin and end at the contact after clipping to a plane.
    private static float BurstFraction(float riseToFuse, float stepHeight, Thing shell) =>
        stepHeight == 0f && ABCEFlight.IsPhysicalMortar(shell) ? 0f : riseToFuse / stepHeight;

    private static bool Stopped(Thing shell) => !shell.Spawned && ABCEFlight.IsPhysicalMortar(shell);

    private static float LocalHeight(float height, Thing shell)
    {
        if (ABCEFlight.IsPhysicalMortar(shell) && ABBands.CompOf(shell.Map) is { } bands
            && ABCEFlight.TryGetMortarAimBand(shell, out int aimBand))
        {
            return height + (aimBand - bands.BandOf(shell.Position)) * ABShaft.StoreyHeight;
        }
        return height;
    }
}

using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;

namespace AsAboveSoBelow;

[HarmonyPatch]
internal static class Patch_CE_MortarRoof
{
    private static MethodBase TargetMethod() => ABCECompat.ProjectileCE == null ? null
        : AccessTools.DeclaredMethod(ABCECompat.ProjectileCE, "ImpactSomething", System.Type.EmptyTypes);

    private static bool Prepare() => TargetMethod() != null;

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var overhead = AccessTools.Field(typeof(ProjectileProperties), nameof(ProjectileProperties.flyOverhead));
        int test = code.FindIndex(i => i.LoadsField(overhead));
        ABCEFlight.MortarRoofPatched = test >= 0 && test == code.FindLastIndex(i => i.LoadsField(overhead));
        if (!ABCEFlight.MortarRoofPatched)
        {
            Log.Warning(ABLog.Tag + " CE mortar could not locate the terminal roof check.");
            return code;
        }

        // Preserve the blocker callback and the landing-cell collision checks.
        code.InsertRange(test + 1, new[]
        {
            new CodeInstruction(OpCodes.Ldarg_0),
            CodeInstruction.Call(typeof(ABCEFlight), nameof(ABCEFlight.CheckNativeRoof))
        });
        return code;
    }
}

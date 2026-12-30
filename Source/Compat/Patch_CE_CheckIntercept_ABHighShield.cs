using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow;

[HarmonyPatch]
internal static class Patch_CE_CheckIntercept_ABHighShield
{
    private static MethodBase TargetMethod() => ABCECompat.ProjectileCE == null ? null
        : AccessTools.DeclaredMethod(ABCECompat.ProjectileCE, "CheckIntercept",
            new[] { typeof(Thing), typeof(CompProjectileInterceptor), typeof(bool) });

    private static bool Prepare() => TargetMethod() != null;

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        MethodInfo center = AccessTools.Method(typeof(IntVec3), nameof(IntVec3.ToVector3ShiftedWithAltitude), new[] { typeof(float) });
        MethodInfo trueCenter = AccessTools.Method(typeof(GenThing), nameof(GenThing.TrueCenter), new[] { typeof(Thing) });
        int collision = code.FindIndex(i => i.Calls(center));
        int effect = code.FindIndex(i => i.Calls(trueCenter));
        if (collision < 0 || effect <= collision)
        {
            Log.Warning(ABLog.Tag + " CE high shield could not locate the native geometry checks.");
            return code;
        }

        AddOffset(effect);
        AddOffset(collision);
        return code;

        void AddOffset(int index) => code.InsertRange(index + 1, new[]
        {
            new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Ldarg_1),
            CodeInstruction.Call(typeof(Patch_CE_CheckIntercept_ABHighShield), nameof(OnShellFloor))
        });
    }

    /// <summary>The shield's center in the coordinates of the shell's floor. CE already treats a
    /// shield that stops shells as a sphere.</summary>
    internal static Vector3 OnShellFloor(Vector3 center, Thing shell, Thing shield)
    {
        bool overhead = shell.def.projectile.flyOverhead;
        if (overhead && !ABCEFlight.IsPhysicalMortar(shell) || ABBands.CompOf(shell.Map) is not { Banded: true } bands)
            return center;
        int floors = bands.BandOf(shield.Position) - bands.BandOf(shell.Position);
        // A bullet meets shields on its own floor only. Off the map, the shield is out of its reach.
        if (!overhead)
            return floors == 0 ? center : new Vector3(-10000f, center.y, -10000f);
        return center + new Vector3(0f, floors * ABShaft.StoreyHeight, -floors * bands.Slot);
    }
}

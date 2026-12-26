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

[HarmonyPatch]
internal static class Patch_CE_CheckIntercept_ABHighShield
{
    private static Func<Vector3, Vector3, Vector3, float, bool, bool, Map, Vector3?> nativeIntersection;

    private static MethodBase TargetMethod() => ABCECompat.ProjectileCE == null ? null
        : AccessTools.DeclaredMethod(ABCECompat.ProjectileCE, "CheckIntercept",
            new[] { typeof(Thing), typeof(CompProjectileInterceptor), typeof(bool) });

    private static bool Prepare() => TargetMethod() != null;

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        MethodInfo center = AccessTools.Method(typeof(IntVec3), nameof(IntVec3.ToVector3ShiftedWithAltitude), new[] { typeof(float) });
        MethodInfo intersection = AccessTools.Method(AccessTools.TypeByName("CombatExtended.CE_Utility"), "IntersectionPoint",
            new[] { typeof(Vector3), typeof(Vector3), typeof(Vector3), typeof(float), typeof(bool), typeof(bool), typeof(Map) });
        MethodInfo trueCenter = AccessTools.Method(typeof(GenThing), nameof(GenThing.TrueCenter), new[] { typeof(Thing) });
        int a = code.FindIndex(i => i.Calls(center));
        int b = code.FindIndex(i => i.Calls(intersection));
        int c = code.FindIndex(i => i.Calls(trueCenter));
        if (a < 0 || b <= a || c <= b)
        {
            Log.Warning(ABLog.Tag + " CE high shield could not locate the native geometry checks.");
            return code;
        }

        nativeIntersection = (Func<Vector3, Vector3, Vector3, float, bool, bool, Map, Vector3?>)intersection.CreateDelegate(
            typeof(Func<Vector3, Vector3, Vector3, float, bool, bool, Map, Vector3?>));
        Replace(c, nameof(EffectCenter));
        Replace(b, nameof(Intersection));
        Replace(a, nameof(CollisionCenter));
        return code;

        void Replace(int index, string method)
        {
            var original = code[index];
            code[index] = new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(original).MoveBlocksFrom(original);
            code.InsertRange(index + 1, new[]
            {
                new CodeInstruction(OpCodes.Ldarg_1),
                CodeInstruction.Call(typeof(Patch_CE_CheckIntercept_ABHighShield), method)
            });
        }
    }

    private static bool UsesHemisphere(Thing shell, Thing shield) =>
        shell.def.projectile.flyOverhead && ABHighShield.IsHigh(shield) && ABCEFlight.IsPhysicalMortar(shell);

    private static Vector3 Offset(Thing shell, Thing shield)
    {
        ABBandMap bands = ABBands.CompOf(shell.Map);
        int floors = bands.BandOf(shell.Position) - bands.BandOf(shield.Position);
        return new Vector3(0f, -floors * ABShaft.StoreyHeight, floors * bands.Slot);
    }

    private static Vector3 CollisionCenter(ref IntVec3 cell, float altitude, Thing shell, Thing shield) =>
        UsesHemisphere(shell, shield) ? cell.ToVector3ShiftedWithAltitude(0f) + Offset(shell, shield)
            : cell.ToVector3ShiftedWithAltitude(altitude);

    private static Vector3 EffectCenter(Thing thing, Thing shell, Thing shield) =>
        UsesHemisphere(shell, shield) ? thing.TrueCenter() + Offset(shell, shield) : thing.TrueCenter();

    private static Vector3? Intersection(Vector3 start, Vector3 end, Vector3 center, float radius,
        bool outgoing, bool spherical, Map map, Thing shell, Thing shield)
    {
        if (!UsesHemisphere(shell, shield))
            return nativeIntersection(start, end, center, radius, outgoing, spherical, map);

        // Clip the segment at the hemisphere's equator, then let CE pick the
        // spherical contact and apply its own incoming/outgoing policy.
        if (start.y < center.y)
        {
            if (end.y < center.y)
                return null;
            start = Vector3.LerpUnclamped(start, end, (center.y - start.y) / (end.y - start.y));
        }
        else if (end.y < center.y)
        {
            end = Vector3.LerpUnclamped(end, start, (center.y - end.y) / (start.y - end.y));
        }
        return nativeIntersection(start, end, center, radius, outgoing, true, map);
    }
}

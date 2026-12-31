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

internal static class ABCEPointDefense
{
    private static readonly Type projectileVerb = AccessTools.TypeByName("CombatExtended.VerbCIWSProjectile");
    private static readonly Type interceptor = AccessTools.TypeByName("CombatExtended.ProjectileCE_CIWS");
    private static readonly Type turret = AccessTools.TypeByName("CombatExtended.Building_CIWS_CE");
    private static readonly MethodInfo predict = projectileVerb == null ? null : AccessTools.DeclaredMethod(projectileVerb, "PredictPositions");
    private static readonly MethodInfo collide = interceptor == null ? null : AccessTools.DeclaredMethod(interceptor, "CanCollideWith");
    private static readonly MethodInfo turretTick = turret == null ? null : AccessTools.DeclaredMethod(turret, "Tick");

    private static readonly PropertyInfo shotHeight = ABCECompat.VerbCE == null ? null : AccessTools.Property(ABCECompat.VerbCE, "ShotHeight");

    // Beyond any turret's range, so CE skips the sample. Its square still fits an int.
    private static readonly Vector3 OutOfReach = new(10000f, 0f, 10000f);

    /// <summary>Finds what to add to a mortar shell's map position to get its real position as seen
    /// from the observer's floor: columns line up and each floor up is one storey higher.</summary>
    private static bool TryProject(Thing observer, Thing shell, out ABBandMap bands, out Vector3 offset)
    {
        offset = default;
        bands = null;
        if (!interceptSeams || observer == null || shell == null || !shell.Spawned || observer.Map != shell.Map
            || !ABCEFlight.IsPhysicalMortar(shell))
            return false;
        bands = ABBands.CompOf(shell.Map);
        if (bands?.Banded != true)
            return false;

        int floors = bands.BandOf(shell.Position) - bands.BandOf(observer.Position);
        offset = new Vector3(0f, floors * ABShaft.StoreyHeight, -floors * bands.Slot);
        return true;
    }

    internal static bool IsInterceptor(Thing round) => interceptor?.IsInstanceOfType(round) == true;

    internal static bool TargetsMortar(Thing round, Thing shooter, Thing target) =>
        IsInterceptor(round) && TryProject(shooter, target, out _, out _);

    internal static bool UsesProjectedAim(Verb verb, Thing shell) =>
        projectileVerb?.IsInstanceOfType(verb) == true && TryProject(verb.Caster, shell, out _, out _);

    /// <summary>Is the straight line between two points clear of floors, roofs and full-height
    /// buildings? Both are positions as seen from <paramref name="band"/>'s floor.</summary>
    private static bool HasSight(Map map, ABBandMap bands, int band, Vector3 a, Vector3 b)
    {
        Vector3 low = a.y <= b.y ? a : b;
        Vector3 high = a.y <= b.y ? b : a;
        Vector3 entry = low;
        for (int level = Mathf.FloorToInt(low.y / ABShaft.StoreyHeight); band + level < bands.bandCount; level++)
        {
            float ceiling = (level + 1) * ABShaft.StoreyHeight;
            bool ends = high.y <= ceiling;
            Vector3 exit = ends ? high : ABCEFlight.MeetPlane(high, low, ceiling);
            var shift = new IntVec3(0, 0, level * bands.Slot);
            IntVec3 from = entry.ToIntVec3() + shift;
            IntVec3 to = exit.ToIntVec3() + shift;
            if (!OnFloor(map, bands, from, band + level) || !OnFloor(map, bands, to, band + level)
                || !ABShaft.ClearSegment(map, from, to) || (from != to && !to.CanBeSeenOver(map)))
                return false;
            if (ends)
                return true;
            if (to.Roofed(map) || (bands.BandExists(band + level + 1)
                    && !ABShaft.FloorOpen(map, bands, bands.Translate(to, band + level + 1), band + level + 1)))
                return false;
            entry = exit;
        }
        return true;
    }

    private static bool OnFloor(Map map, ABBandMap bands, IntVec3 cell, int band) =>
        cell.InBounds(map) && !bands.InGutter(cell) && bands.BandOf(cell) == band;

    private static bool interceptSeams;

    [HarmonyPatch]
    private static class Prediction
    {
        private static bool Prepare() => predict != null && collide != null && shotHeight != null && ABCEFlight.HasMortarDrawPosition;
        private static MethodBase TargetMethod() => predict;

        private static void Postfix(Verb __instance, Thing __0, int __1, ref IEnumerable<Vector3> __result)
        {
            if (TryProject(__instance.Caster, __0, out ABBandMap bands, out Vector3 offset))
                __result = Visible(__instance, bands, ABCEFlight.MortarPath(__0, __result, __1), offset);
        }

        // CE reads a sample's place in the list as its time, so a hidden one is replaced, not dropped.
        private static IEnumerable<Vector3> Visible(Verb verb, ABBandMap bands, IEnumerable<Vector3> path, Vector3 offset)
        {
            Thing caster = verb.Caster;
            int band = bands.BandOf(caster.Position);
            float range = verb.verbProps.range;
            // CE gives a full-height turret a muzzle level with the ceiling. It is still under it.
            Vector3 muzzle = caster.TrueCenter();
            muzzle.y = Mathf.Min((float)shotHeight.GetValue(verb), ABShaft.StoreyHeight - 0.01f);
            foreach (Vector3 position in path)
            {
                Vector3 sample = position + offset;
                yield return (sample - muzzle).sqrMagnitude <= range * range
                    && HasSight(caster.Map, bands, band, muzzle, sample) ? sample : OutOfReach;
            }
        }
    }

    [HarmonyPatch]
    private static class HitSight
    {
        private static bool Prepare() => collide != null;
        private static MethodBase TargetMethod() => collide;

        // CE measures the hit on the drawn map, where a floor between the two doesn't show.
        private static bool Prefix(Thing __instance, Thing __0, ref bool __result)
        {
            if (!TryProject(__instance, __0, out ABBandMap bands, out Vector3 offset)
                || HasSight(__instance.Map, bands, bands.BandOf(__instance.Position),
                    ABCEFlight.ReadExact(__instance), ABCEFlight.ReadExact(__0) + offset))
                return true;
            __result = false;
            return false;
        }
    }

    [HarmonyPatch]
    private static class TargetDrawPosition
    {
        private static bool Prepare() => predict != null && collide != null && shotHeight != null && ABCEFlight.HasMortarDrawPosition;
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
            targetRead.operand = AccessTools.Method(typeof(TargetDrawPosition), nameof(DrawFromFloor));
            if (original == collide)
                interceptSeams = true;
            return code;
        }

        private static Vector3 DrawFromFloor(Thing target, Thing observer) =>
            TryProject(observer, target, out _, out Vector3 offset) && offset != Vector3.zero
                ? ABCEFlight.MortarDrawPosition(target, offset)
                : target.DrawPos;
    }
}

using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow;
[HarmonyPatch]
public static class Patch_CE_ProjectileRayCast_ABCrossBand
{
    private static MethodBase TargetMethod()
    {
        Type projectileCE = ABCECompat.ProjectileCE;
        if (projectileCE == null)
        {
            return null;
        }

        foreach (MethodInfo declaredMethod in AccessTools.GetDeclaredMethods(projectileCE))
        {
            ParameterInfo[] parameters = declaredMethod.GetParameters();
            if (declaredMethod.Name == "RayCast" && parameters.Length >= 10 && parameters[0].ParameterType == typeof(Thing) && parameters[1].ParameterType == typeof(VerbProperties) && parameters[2].ParameterType == typeof(Vector2) && parameters[3].ParameterType == typeof(float) && parameters[4].ParameterType == typeof(float) && parameters[5].ParameterType == typeof(float) && parameters[9].ParameterType == typeof(Thing))
            {
                return declaredMethod;
            }
        }

        return null;
    }

    private static bool Prepare()
    {
        return TargetMethod() != null && ABCECompat.fIntendedTarget != null;
    }

    private static readonly MethodInfo CloneProperties =
        AccessTools.Method(typeof(object), "MemberwiseClone");

    private static bool Prefix(Thing __instance, Thing __0, ref VerbProperties __1,
        ref Vector2 __2, ref float __3, ref float __4, ref float __5, Thing __9)
    {
        if (__instance == null || __0 == null || !__0.Spawned || !ABCombatV2.Enabled)
        {
            return true;
        }
        Map map = __0.Map;
        ABBandMap bands = ABBands.CompOf(map);
        if (bands == null || !bands.Banded)
        {
            return true;
        }
        LocalTargetInfo target = (LocalTargetInfo)ABCECompat.fIntendedTarget.GetValue(__instance);
        IntVec3 source = ABShaft.FloorCellAt(__2);
        if (!target.IsValid || !target.Cell.InBounds(map) || !source.InBounds(map)
            || bands.InGutter(target.Cell) || bands.InGutter(source))
        {
            return true;
        }
        int fromBand = bands.BandOf(source);
        int toBand = bands.BandOf(target.Cell);
        if (fromBand == toBand)
        {
            return true;
        }

        try
        {
            Verb verb = ABCombatV2.LaunchVerb(__0, __9);
            if (ABCombatV2.LaunchIsOverhead(__instance.def, verb, __1))
            {
                if (ABCECompat.TryRemap(__instance, map, bands, ref __2, ref __3, ref __4, ref __5,
                        0f, instant: true, verb, __1, out _))
                {
                    ABCECompat.ceRayCastsRemapped++;
                }
                return true;
            }

            int step = toBand > fromBand ? 1 : -1;
            double rise = Mathf.Sin(__3);
            double run = Mathf.Cos(__3);
            // Match CE's RayCast angle conversion, including its definition of zero bearing.
            float rotation = Mathf.Deg2Rad * __4 + (float)(3.14159 / 2.0);
            Vector2 bearing = new Vector2(Mathf.Cos(rotation), Mathf.Sin(rotation));
            float remainingRange = __1.range;
            Vector2 entry = __2;
            double travelled = 0d;
            IntVec3 previous = source;
            for (int band = fromBand; band != toBand; band += step)
            {
                float plane = (band - fromBand + (step > 0 ? 1 : 0)) * ABShaft.StoreyHeight;
                if (rise * step <= 0d)
                {
                    return Stop(__instance);
                }
                travelled = (plane - __5) / rise;
                if (travelled < 0d || travelled >= remainingRange)
                {
                    return Stop(__instance);
                }

                double horizontal = travelled * run;
                Vector2 meet = new Vector2((float)(__2.x + bearing.x * horizontal),
                    (float)(__2.y + bearing.y * horizontal + (band - fromBand) * bands.Slot));
                IntVec3 cell = ABShaft.FloorCellAt(meet);
                int floorBand = step > 0 ? band + 1 : band;
                IntVec3 floor = bands.Translate(cell, floorBand);
                if (!cell.InBounds(map) || bands.BandOf(cell) != band || bands.InGutter(cell)
                    || !ABShaft.FloorOpen(map, bands, floor, floorBand)
                    || !ABShaft.ClearSegment(map, previous, cell))
                {
                    return Stop(__instance);
                }
                entry = new Vector2(meet.x, meet.y + step * bands.Slot);
                previous = bands.Translate(cell, band + step);
            }

            // CE scans the rest of the ray in the receiving band.
            var properties = (VerbProperties)CloneProperties.Invoke(__1, null);
            properties.range = (float)Math.Min(remainingRange - travelled, ABShaft.StoreyHeight / Math.Abs(rise));
            __1 = properties;
            __2 = entry;
            __5 = step < 0 ? ABShaft.StoreyHeight : 0f;
            __instance.Position = previous;
            ABCECompat.fIgnoreRoof?.SetValue(__instance, true);
            ABCECompat.ceOpeningEmergences++;
            ABCECompat.ceRayCastsRemapped++;
            return true;
        }
        catch (Exception e)
        {
            Log.ErrorOnce(ABLog.Tag + " could not trace a cross-floor CE ray: " + e, 0x2D8CBC);
            return Stop(__instance);
        }
    }

    private static bool Stop(Thing beam)
    {
        if (!beam.Destroyed)
        {
            beam.Destroy(DestroyMode.Vanish);
        }
        return false;
    }
}

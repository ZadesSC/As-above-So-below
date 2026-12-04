using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow;

[HarmonyPatch]
public static class Patch_CE_ProjectileRayCast_ABCrossBand
{
    private static MethodBase TargetMethod()
    {
        Type projectile = ABCECompat.ProjectileCE;
        if (projectile == null)
            return null;
        foreach (MethodInfo method in AccessTools.GetDeclaredMethods(projectile))
        {
            if (method.Name != "RayCast")
                continue;
            ParameterInfo[] args = method.GetParameters();
            if (args.Length >= 10 && args[0].ParameterType == typeof(Thing)
                && args[1].ParameterType == typeof(VerbProperties) && args[2].ParameterType == typeof(Vector2)
                && args[3].ParameterType == typeof(float) && args[4].ParameterType == typeof(float)
                && args[5].ParameterType == typeof(float) && args[9].ParameterType == typeof(Thing))
                return method;
        }
        return null;
    }

    private static readonly MethodInfo CloneProperties = AccessTools.Method(typeof(object), "MemberwiseClone");
    private static MethodInfo spawnBeam, impact;
    private static FieldInfo destination, lastPosition, landed;
    private static PropertyInfo exactPosition;
    private static bool terminalSeam;

    internal struct FloorImpact
    {
        public Thing beam;
        public Vector3 start;
        public Vector3 end;
        public Vector3 muzzle;
        public IntVec3 cell;
    }

    [ThreadStatic]
    private static FloorImpact terminal;

    private static bool Prepare()
    {
        Type projectile = ABCECompat.ProjectileCE;
        if (projectile == null || ABCECompat.fIntendedTarget == null || TargetMethod() == null)
            return false;
        Type laser = AccessTools.TypeByName("CombatExtended.Lasers.LaserBeamCE");
        if (laser != null)
        {
            spawnBeam = AccessTools.Method(laser, "SpawnBeam", new[] { typeof(Vector3), typeof(Vector3) });
            impact = AccessTools.Method(laser, "Impact", new[] { typeof(Thing), typeof(Vector3) });
        }
        destination = AccessTools.Field(projectile, "Destination");
        lastPosition = AccessTools.Field(projectile, "LastPos");
        landed = AccessTools.Field(projectile, "landed");
        exactPosition = AccessTools.Property(projectile, "ExactPosition");
        return true;
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> input)
    {
        var code = new List<CodeInstruction>(ABCEForwardLeanBounds.ReplaceBoundsReads(input));
        if (spawnBeam == null || impact == null || destination?.FieldType != typeof(Vector2)
            || lastPosition?.FieldType != typeof(Vector3) || landed?.FieldType != typeof(bool)
            || exactPosition?.PropertyType != typeof(Vector3) || !exactPosition.CanWrite)
            return code;

        MethodInfo destroy = AccessTools.Method(typeof(Thing), nameof(Thing.Destroy), new[] { typeof(DestroyMode) });
        int draw = code.FindLastIndex(i => i.Calls(spawnBeam));
        int finish = code.FindLastIndex(i => i.Calls(destroy));
        terminalSeam = draw >= 0 && finish > draw && code.FindAll(i => i.Calls(destroy)).Count == 1;
        if (terminalSeam)
        {
            code[draw].opcode = OpCodes.Call;
            code[draw].operand = AccessTools.Method(typeof(Patch_CE_ProjectileRayCast_ABCrossBand), nameof(DrawMiss));
            code[finish].opcode = OpCodes.Call;
            code[finish].operand = AccessTools.Method(typeof(Patch_CE_ProjectileRayCast_ABCrossBand), nameof(FinishMiss));
        }
        return code;
    }

    private static void DrawMiss(Thing beam, Vector3 muzzle, Vector3 end)
    {
        if (terminal.beam == beam)
        {
            // The barrel offset can run past a floor on a close, steep shot.
            if ((muzzle - terminal.start).sqrMagnitude >= (terminal.end - terminal.start).sqrMagnitude)
                muzzle = terminal.start;
            terminal.muzzle = muzzle;
            end = terminal.end;
        }
        spawnBeam.Invoke(beam, new object[] { muzzle, end });
    }

    private static void FinishMiss(Thing beam, DestroyMode mode)
    {
        if (terminal.beam != beam)
        {
            beam.Destroy(mode);
            return;
        }
        exactPosition.SetValue(beam, terminal.end);
        beam.Position = terminal.cell;
        lastPosition.SetValue(beam, terminal.end);
        destination.SetValue(beam, new Vector2(terminal.end.x, terminal.end.z));
        landed.SetValue(beam, true);
        impact.Invoke(beam, new object[] { null, terminal.muzzle });
    }

    private static bool Prefix(Thing __instance, Thing __0, ref VerbProperties __1,
        ref Vector2 __2, ref float __3, ref float __4, ref float __5, Thing __9,
        out FloorImpact __state)
    {
        __state = terminal;
        terminal = default;
        if (__instance == null || __0 == null || !__0.Spawned || !ABCombatV2.Enabled)
            return true;

        ABCEFlight.MarkReturnRound(__instance, false);
        Map map = __0.Map;
        ABBandMap bands = ABBands.CompOf(map);
        if (bands == null || !bands.Banded)
            return true;

        LocalTargetInfo target = (LocalTargetInfo)ABCECompat.fIntendedTarget.GetValue(__instance);
        IntVec3 source = ABShaft.FloorCellAt(__2);
        if (!target.IsValid || !target.Cell.InBounds(map) || !source.InBounds(map)
            || bands.InGutter(target.Cell) || bands.InGutter(source))
            return true;
        int fromBand = bands.BandOf(source);
        int toBand = bands.BandOf(target.Cell);
        if (fromBand == toBand)
            return true;

        try
        {
            Verb verb = ABCombatV2.LaunchVerb(__0, __9);
            if (ABCombatV2.LaunchIsOverhead(__instance.def, verb, __1))
            {
                if (ABCECompat.TryRemap(__instance, map, bands, ref __2, ref __3, ref __4, ref __5,
                        0f, instant: true, verb, __1, out _))
                    ABCECompat.ceRayCastsRemapped++;
                return true;
            }

            int step = toBand > fromBand ? 1 : -1;
            double rise = Mathf.Sin(__3);
            double run = Mathf.Cos(__3);
            // Match CE's RayCast bearing, then keep its native raycast on the terminal leg.
            float rotation = Mathf.Deg2Rad * __4 + (float)(3.14159 / 2.0);
            Vector2 bearing = new Vector2(Mathf.Cos(rotation), Mathf.Sin(rotation));
            float remainingRange = __1.range;
            Vector2 entry = __2;
            double travelled = 0d;
            double entryDistance = 0d;
            float entryHeight = __5;
            IntVec3 previous = source;
            for (int band = fromBand; band != toBand; band += step)
            {
                float plane = (band - fromBand + (step > 0 ? 1 : 0)) * ABShaft.StoreyHeight;
                if (rise * step <= 0d)
                    return Stop(__instance);
                travelled = (plane - __5) / rise;
                if (travelled < 0d || travelled >= remainingRange)
                    return Stop(__instance);

                double horizontal = travelled * run;
                Vector2 meet = new Vector2((float)(__2.x + bearing.x * horizontal),
                    (float)(__2.y + bearing.y * horizontal + (band - fromBand) * bands.Slot));
                IntVec3 cell = ABShaft.FloorCellAt(meet);
                int floorBand = step > 0 ? band + 1 : band;
                if (!ABBeamRay.InBand(map, bands, cell, band))
                    return Stop(__instance);
                if (ABBeamRay.TryWall(map, bands, band, previous, cell, out IntVec3 wall) && wall != cell)
                {
                    // Let CE's collision routine resolve the wall before this floor.
                    Clip(ref __1, ref __2, ref __5, entry, entryHeight, travelled - entryDistance);
                    __instance.Position = previous;
                    return true;
                }
                if (!ABShaft.FloorOpen(map, bands, bands.Translate(cell, floorBand), floorBand))
                {
                    if (!terminalSeam || !spawnBeam.DeclaringType.IsInstanceOfType(__instance))
                        return Stop(__instance);
                    terminal = new FloorImpact
                    {
                        beam = __instance,
                        start = new Vector3(entry.x, entryHeight, entry.y),
                        end = new Vector3(meet.x, step < 0 ? 0f : ABShaft.StoreyHeight, meet.y),
                        cell = cell
                    };
                    Clip(ref __1, ref __2, ref __5, entry, entryHeight, travelled - entryDistance);
                    __instance.Position = previous;
                    return true;
                }
                if (wall == cell)
                {
                    Clip(ref __1, ref __2, ref __5, entry, entryHeight, travelled - entryDistance);
                    __instance.Position = previous;
                    return true;
                }
                entry = new Vector2(meet.x, meet.y + step * bands.Slot);
                entryDistance = travelled;
                entryHeight = step < 0 ? ABShaft.StoreyHeight : 0f;
                previous = bands.Translate(cell, band + step);
            }

            Clip(ref __1, ref __2, ref __5, entry, entryHeight,
                Math.Min(remainingRange - travelled, ABShaft.StoreyHeight / Math.Abs(rise)));
            __instance.Position = previous;
            if (ABCombatV2.TryCastingLine(verb, out _, out ABShotSolution shot)
                && shot.exposedTarget && target == verb.CurrentTarget)
                ABCEFlight.MarkReturnRound(__instance, true);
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

    private static void Clip(ref VerbProperties props, ref Vector2 origin, ref float height,
        Vector2 entry, float entryHeight, double distance)
    {
        props = (VerbProperties)CloneProperties.Invoke(props, null);
        props.range = (float)distance;
        origin = entry;
        height = entryHeight;
    }

    private static void Finalizer(FloorImpact __state) => terminal = __state;

    private static bool Stop(Thing beam)
    {
        if (!beam.Destroyed)
            beam.Destroy(DestroyMode.Vanish);
        return false;
    }
}

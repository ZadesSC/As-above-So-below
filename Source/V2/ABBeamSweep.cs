using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace AsAboveSoBelow
{
    internal static class ABBeamSweep
    {
        private static readonly AccessTools.FieldRef<Verb_ShootBeam, int> PathTicks =
            AccessTools.FieldRefAccess<Verb_ShootBeam, int>("ticksToNextPathStep");
        private static readonly AccessTools.FieldRef<Verb_ShootBeam, MoteDualAttached> Mote =
            AccessTools.FieldRefAccess<Verb_ShootBeam, MoteDualAttached>("mote");
        private static readonly AccessTools.FieldRef<Verb_ShootBeam, Effecter> EndEffecter =
            AccessTools.FieldRefAccess<Verb_ShootBeam, Effecter>("endEffecter");
        private static readonly AccessTools.FieldRef<Verb_ShootBeam, Sustainer> Sustainer =
            AccessTools.FieldRefAccess<Verb_ShootBeam, Sustainer>("sustainer");

        internal static bool CrossesBands(Verb_ShootBeam verb, LocalTargetInfo target)
        {
            return verb.caster != null && ABCombatV2.OwnsPair(verb, verb.caster.Position, target)
                && !ABShaft.IsOverheadFire(verb);
        }

        private static Vector2 Horizontal(Vector3 point) => new Vector2(point.x, point.z);

        internal static ABBeamRay Trace(Verb_ShootBeam verb, LocalTargetInfo target, Vector3 sweepPoint,
            int viewedBand = -1, bool checkWalls = true, bool offsetAim = true)
        {
            Map map = verb.caster.Map;
            ABBandMap bands = ABBands.CompOf(map);
            IntVec3 root = verb.caster.Position;
            Vector2 muzzle = ABShaft.Center(root);
            Vector2 aim = Horizontal(sweepPoint);
            if (ABCombatV2.TryCastingLine(verb, out _, out ABShotSolution solution)
                || ABCombatV2.TrySolve(verb, root, target, out solution))
            {
                muzzle = solution.muzzle;
                if (offsetAim)
                    aim += solution.aim - Horizontal(target.CenterVector3);
            }
            return ABBeamRay.Trace(map, bands, root, muzzle, aim, bands.BandOf(target.Cell),
                viewedBand, checkWalls);
        }

        internal static Vector3 ShiftCenter(Vector3 center, Verb_ShootBeam verb, Vector3 target)
        {
            Map map = verb.caster.Map;
            ABBandMap bands = ABBands.CompOf(map);
            IntVec3 cell = target.ToIntVec3();
            if (bands != null && bands.Banded && ABCombatV2.Enabled && !ABShaft.IsOverheadFire(verb)
                && cell.InBounds(map) && !bands.InGutter(cell))
            {
                center.z += (bands.BandOf(cell) - bands.BandOf(verb.caster.Position)) * bands.Slot;
            }
            return center;
        }

        internal static void Draw(Verb_ShootBeam verb, bool ticking)
        {
            if (ticking)
                PathTicks(verb)--;
            Map map = verb.caster.Map;
            VerbProperties props = verb.verbProps;
            ABBandMap bands = ABBands.CompOf(map);
            ABBeamRay ray = Trace(verb, verb.CurrentTarget, verb.InterpolatedPosition, ABBandView.CurrentBand(map));
            ref MoteDualAttached mote = ref Mote(verb);
            if (ray.viewed is ABBeamRay.Segment segment && props.beamMoteDef != null)
            {
                Vector3 from = ABBeamRay.ToWorld(segment.Start);
                Vector3 to = ABBeamRay.ToWorld(segment.End);
                Vector3 direction = (to - from).normalized;
                if (segment.Band == bands.BandOf(verb.caster.Position))
                    from += direction * Mathf.Min(props.beamStartOffset, (to - from).magnitude);
                IntVec3 fromCell = from.ToIntVec3();
                IntVec3 toCell = segment.Band == ray.terminal.Band ? ray.hitCell : to.ToIntVec3();
                var a = new TargetInfo(fromCell, map);
                var b = new TargetInfo(toCell, map);
                Vector3 offsetA = from - fromCell.ToVector3Shifted();
                Vector3 offsetB = to - toCell.ToVector3Shifted();
                if (mote == null || !mote.Spawned)
                    mote = MoteMaker.MakeInteractionOverlay(props.beamMoteDef, a, b, offsetA, offsetB);
                else
                {
                    mote.Position = fromCell;
                    mote.UpdateTargets(a, b, offsetA, offsetB);
                }
                mote.Maintain();

                if (ticking && props.beamLineFleckDef != null && props.beamLineFleckChanceCurve != null)
                {
                    float length = (to - from).magnitude;
                    for (int i = 0; i < length; i++)
                    {
                        if (Rand.Chance(props.beamLineFleckChanceCurve.Evaluate(i / length)))
                            FleckMaker.Static(from + direction * (i - Rand.Value + 0.5f), map, props.beamLineFleckDef);
                    }
                }
            }
            else if (mote != null && mote.Spawned)
            {
                mote.Destroy();
                mote = null;
            }

            if (!ticking)
                return;
            Vector3 end = ABBeamRay.ToWorld(ray.terminal.End);
            if (props.beamGroundFleckDef != null && Rand.Chance(props.beamFleckChancePerTick))
                FleckMaker.Static(end, map, props.beamGroundFleckDef);
            ref Effecter effect = ref EndEffecter(verb);
            Vector3 offset = end - ray.hitCell.ToVector3Shifted();
            if (effect == null && props.beamEndEffecterDef != null)
                effect = props.beamEndEffecterDef.Spawn(ray.hitCell, map, offset);
            if (effect != null)
            {
                effect.offset = offset;
                effect.EffectTick(new TargetInfo(ray.hitCell, map), TargetInfo.Invalid);
                effect.ticksLeft--;
            }
            Sustainer(verb)?.Maintain();
        }

        internal struct Use
        {
            public Verb_ShootBeam verb;
            public LocalTargetInfo target;
            public IntVec3 hitCell;
        }

        [ThreadStatic]
        internal static Use Preview;

        [ThreadStatic]
        internal static Use Impact;

        internal static LocalTargetInfo Target(Verb_ShootBeam verb)
        {
            return Preview.verb == verb ? Preview.target : verb.CurrentTarget;
        }
    }

    [HarmonyPatch(typeof(Verb_ShootBeam), "CalculatePath")]
    internal static class Patch_BeamSweep_ABPath
    {
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            MethodInfo center = AccessTools.Method(typeof(IntVec3), nameof(IntVec3.ToVector3Shifted));
            foreach (CodeInstruction item in code)
            {
                yield return item;
                if (item.Calls(center))
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    yield return new CodeInstruction(OpCodes.Ldarg_1);
                    yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(
                        typeof(ABBeamSweep), nameof(ABBeamSweep.ShiftCenter)));
                }
            }
        }
    }

    [HarmonyPatch(typeof(Verb_ShootBeam), nameof(Verb_ShootBeam.DrawHighlight))]
    internal static class Patch_BeamSweep_ABPreview
    {
        private static void Prefix(Verb_ShootBeam __instance, LocalTargetInfo target, out ABBeamSweep.Use __state)
        {
            __state = ABBeamSweep.Preview;
            ABBeamSweep.Preview = new ABBeamSweep.Use { verb = __instance, target = target };
        }

        private static void Finalizer(ABBeamSweep.Use __state) => ABBeamSweep.Preview = __state;
    }

    [HarmonyPatch(typeof(Verb_ShootBeam), "TryGetHitCell")]
    internal static class Patch_BeamSweep_ABHitCell
    {
        private static bool Prefix(Verb_ShootBeam __instance, IntVec3 targetCell, ref IntVec3 hitCell, ref bool __result)
        {
            LocalTargetInfo target = ABBeamSweep.Target(__instance);
            if (!ABBeamSweep.CrossesBands(__instance, target))
                return true;

            Vector3 point = ABBeamSweep.Preview.verb != __instance
                && __instance.state == VerbState.Bursting ? __instance.InterpolatedPosition : targetCell.ToVector3Shifted();
            ABBeamRay ray = ABBeamSweep.Trace(__instance, target, point);
            hitCell = ray.hitCell;
            __result = !__instance.verbProps.beamCantHitWithinMinRange
                || ABShaft.CrossBandDistance(ABBands.CompOf(__instance.caster.Map), __instance.caster.Position,
                    hitCell) >= __instance.verbProps.minRange;
            return false;
        }
    }

    [HarmonyPatch(typeof(Verb_ShootBeam), "GetBeamHitNeighbourCells")]
    internal static class Patch_BeamSweep_ABNeighbors
    {
        private static bool Prefix(Verb_ShootBeam __instance, IntVec3 pos, ref IEnumerable<IntVec3> __result)
        {
            LocalTargetInfo target = ABBeamSweep.Target(__instance);
            if (!ABBeamSweep.CrossesBands(__instance, target))
                return true;
            __result = Neighbors(__instance, pos, target);
            return false;
        }

        private static IEnumerable<IntVec3> Neighbors(Verb_ShootBeam verb, IntVec3 hit, LocalTargetInfo target)
        {
            if (!verb.verbProps.beamHitsNeighborCells)
                yield break;
            Map map = verb.caster.Map;
            ABBandMap bands = ABBands.CompOf(map);
            // Secondary hits belong to the floor of the primary impact.
            int band = bands.BandOf(hit);
            if (band != bands.BandOf(target.Cell))
                yield break;
            foreach (IntVec3 offset in GenAdj.CardinalDirections)
            {
                IntVec3 next = hit + offset;
                if (!ABBeamRay.InBand(map, bands, next, band))
                    continue;
                ABBeamRay ray = ABBeamSweep.Trace(verb, target, next.ToVector3Shifted(),
                    checkWalls: verb.verbProps.beamHitsNeighborCellsRequiresLOS, offsetAim: false);
                if (ray.hitCell == next)
                    yield return next;
            }
        }
    }

    [HarmonyPatch(typeof(Verb_ShootBeam), "HitCell")]
    internal static class Patch_BeamSweep_ABImpact
    {
        private static void Prefix(Verb_ShootBeam __instance, IntVec3 cell, out ABBeamSweep.Use __state)
        {
            __state = ABBeamSweep.Impact;
            if (ABBeamSweep.CrossesBands(__instance, __instance.CurrentTarget))
                ABBeamSweep.Impact = new ABBeamSweep.Use { verb = __instance, hitCell = cell };
        }

        private static void Finalizer(ABBeamSweep.Use __state) => ABBeamSweep.Impact = __state;
    }

    [HarmonyPatch(typeof(Verb_ShootBeam), "ApplyDamage")]
    internal static class Patch_BeamSweep_ABDamagePoint
    {
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            MethodInfo sight = AccessTools.Method(typeof(GenSight), nameof(GenSight.LastPointOnLineOfSight));
            MethodInfo position = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.Position));
            foreach (CodeInstruction item in code)
            {
                if (item.Calls(sight))
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(item).MoveBlocksFrom(item);
                    yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(
                        typeof(Patch_BeamSweep_ABDamagePoint), nameof(DamageCell)));
                }
                else
                {
                    yield return item;
                    if (item.Calls(position))
                    {
                        yield return new CodeInstruction(OpCodes.Ldarg_0);
                        yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(
                            typeof(Patch_BeamSweep_ABDamagePoint), nameof(BearingRoot)));
                    }
                }
            }
        }

        private static IntVec3 DamageCell(IntVec3 start, IntVec3 end, Func<IntVec3, bool> validator,
            bool skipFirstCell, Verb_ShootBeam verb)
        {
            return ABBeamSweep.Impact.verb == verb
                ? ABBeamSweep.Impact.hitCell
                : GenSight.LastPointOnLineOfSight(start, end, validator, skipFirstCell);
        }

        private static IntVec3 BearingRoot(IntVec3 root, Verb_ShootBeam verb)
        {
            if (ABBeamSweep.Impact.verb != verb)
                return root;
            ABBandMap bands = ABBands.CompOf(verb.caster.Map);
            return bands.Translate(root, bands.BandOf(verb.CurrentTarget.Cell));
        }
    }

    [HarmonyPatch(typeof(Verb_ShootBeam), nameof(Verb_ShootBeam.WarmupComplete))]
    internal static class Patch_BeamSweep_ABWarmup
    {
        private static void Postfix(Verb_ShootBeam __instance)
        {
            if (__instance.state == VerbState.Bursting && ABBeamSweep.CrossesBands(__instance, __instance.CurrentTarget))
                ABBeamSweep.Draw(__instance, ticking: false);
        }
    }

    [HarmonyPatch(typeof(Verb_ShootBeam), nameof(Verb_ShootBeam.BurstingTick))]
    internal static class Patch_BeamSweep_ABVisuals
    {
        private static bool Prefix(Verb_ShootBeam __instance)
        {
            if (!ABBeamSweep.CrossesBands(__instance, __instance.CurrentTarget))
                return true;
            ABBeamSweep.Draw(__instance, ticking: true);
            return false;
        }
    }

    [HarmonyPatch(typeof(Verb_ShootBeam), nameof(Verb_ShootBeam.AimAngleOverride), MethodType.Getter)]
    internal static class Patch_BeamSweep_ABAim
    {
        private static bool Prefix(Verb_ShootBeam __instance, ref float? __result)
        {
            if (__instance.state != VerbState.Bursting || !ABBeamSweep.CrossesBands(__instance, __instance.CurrentTarget))
                return true;
            Vector3 point = __instance.InterpolatedPosition;
            __result = (point - ABBeamSweep.ShiftCenter(__instance.caster.DrawPos, __instance, point)).AngleFlat();
            return false;
        }
    }
}

using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    internal static class ABForwardLean
    {
        private sealed class Commitment
        {
            public int mapId;
            public IntVec3 root;
            public IntVec3 edge;
            public LocalTargetInfo focus;
            public IntVec3 focusCell;
            public FocusLocation focusLocation;
        }

        private sealed class FocusLocation
        {
            public bool moved;
        }

        private static readonly ConditionalWeakTable<Stance_Busy, Commitment> commitments =
            new ConditionalWeakTable<Stance_Busy, Commitment>();
        private static readonly ConditionalWeakTable<Thing, FocusLocation> focusLocations =
            new ConditionalWeakTable<Thing, FocusLocation>();

        private static FocusLocation TrackFocus(LocalTargetInfo focus)
            => focus.HasThing ? focusLocations.GetOrCreateValue(focus.Thing) : null;

        private static void InvalidateFocusLocation(Thing thing)
        {
            if (focusLocations.TryGetValue(thing, out FocusLocation location))
            {
                location.moved = true;
                focusLocations.Remove(thing);
            }
        }

        internal static void Commit(Verb verb, Stance previous)
        {
            if (verb.caster is not Pawn pawn || !pawn.Spawned || pawn.Downed
                || pawn.stances.curStance is not Stance_Busy stance || stance == previous
                || stance.verb != verb || !ABCombatV2.TryCastingLine(verb, out ShootLine line, out ABShotSolution sol)
                || !sol.forwardLean)
            {
                return;
            }

            LocalTargetInfo focus = Patch_PawnRenderUtility_ABAimAngle.GameplayFocus(stance);
            if (focus != verb.CurrentTarget)
            {
                return;
            }

            commitments.Add(stance, new Commitment
            {
                mapId = pawn.Map.uniqueID,
                root = pawn.Position,
                edge = line.Source,
                focus = focus,
                focusCell = focus.Cell,
                focusLocation = TrackFocus(focus)
            });
        }

        internal static bool TryGetAim(Pawn pawn, out Vector2 aim)
        {
            aim = default;
            if (pawn.stances?.curStance is not Stance_Busy stance
                || !commitments.TryGetValue(stance, out Commitment commitment))
            {
                return false;
            }

            Verb verb = stance.verb;
            LocalTargetInfo focus = Patch_PawnRenderUtility_ABAimAngle.GameplayFocus(stance);
            Map map = pawn.Map;
            if (map != null && map.uniqueID == commitment.mapId && !pawn.Downed
                && !pawn.stances.stunner.Stunned && stance.ticksLeft > 0 && pawn.Position == commitment.root
                && verb?.caster == pawn && focus == commitment.focus && focus == verb.CurrentTarget
                && commitment.focusLocation?.moved != true && focus.Cell == commitment.focusCell
                && ABCombatV2.TrySolve(verb, commitment.root, focus, out ABShotSolution shot,
                    out IntVec3 source, out _) && shot.forwardLean && source == commitment.edge)
            {
                aim = shot.muzzle;
                return true;
            }

            commitments.Remove(stance);
            return false;
        }

        [HarmonyPatch]
        private static class InvalidateMovedFocus
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                yield return AccessTools.PropertySetter(typeof(Thing), nameof(Thing.Position));
                yield return AccessTools.DeclaredMethod(typeof(Thing), nameof(Thing.SetPositionDirect));
            }

            private static void Prefix(Thing __instance, IntVec3 __0)
            {
                if (__instance.Position != __0)
                {
                    InvalidateFocusLocation(__instance);
                }
            }
        }

        [HarmonyPatch(typeof(Thing), nameof(Thing.DeSpawn))]
        private static class InvalidateDespawnedFocus
        {
            private static void Prefix(Thing __instance) => InvalidateFocusLocation(__instance);
        }

        [HarmonyPatch]
        private static class EndOnRelocation
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                yield return AccessTools.DeclaredMethod(typeof(Pawn), nameof(Pawn.DeSpawn));
                yield return AccessTools.DeclaredMethod(typeof(Pawn), nameof(Pawn.Notify_Teleported));
            }

            private static void Prefix(Pawn __instance)
            {
                if (__instance.stances?.curStance is Stance_Busy stance)
                {
                    commitments.Remove(stance);
                }
            }
        }

        [HarmonyPatch(typeof(Stance_Busy), nameof(Stance_Busy.ExposeData))]
        private static class ScribeCommitment
        {
            private static void Postfix(Stance_Busy __instance)
            {
                if (Scribe.mode == LoadSaveMode.LoadingVars)
                {
                    IntVec3 edge = IntVec3.Invalid;
                    Scribe_Values.Look(ref edge, "abForwardLeanEdge", IntVec3.Invalid);
                    if (edge.IsValid)
                    {
                        commitments.Add(__instance, new Commitment { edge = edge });
                    }
                }
                if (!commitments.TryGetValue(__instance, out Commitment commitment))
                {
                    return;
                }
                if (Scribe.mode == LoadSaveMode.Saving)
                {
                    if (commitment.focusLocation?.moved == true)
                    {
                        return;
                    }
                    Scribe_Values.Look(ref commitment.edge, "abForwardLeanEdge", IntVec3.Invalid);
                }
                Scribe_Values.Look(ref commitment.mapId, "abForwardLeanMap");
                Scribe_Values.Look(ref commitment.root, "abForwardLeanRoot", IntVec3.Invalid);
                Scribe_Values.Look(ref commitment.focusCell, "abForwardLeanFocusCell", IntVec3.Invalid);
                Scribe_TargetInfo.Look(ref commitment.focus, "abForwardLeanFocus");
                if (Scribe.mode == LoadSaveMode.PostLoadInit)
                {
                    commitment.focusLocation = TrackFocus(commitment.focus);
                }
            }
        }

        // Casting scopes collect the selected line. A targeting query outside an accepted
        // cast cannot associate a line with a stance.
        [HarmonyPatch(typeof(Verb), nameof(Verb.TryStartCastOn), typeof(LocalTargetInfo),
            typeof(LocalTargetInfo), typeof(bool), typeof(bool), typeof(bool), typeof(bool))]
        private static class Warmup
        {
            private static void Prefix(Verb __instance, LocalTargetInfo castTarg, out Stance __state)
            {
                __state = null;
                if (ABCombatV2.Enabled && __instance.caster is Pawn pawn
                    && pawn.stances?.curStance is Stance previous
                    && ABCombatV2.OwnsPair(__instance, pawn.Position, castTarg))
                {
                    __state = previous;
                    ABCombatV2.PushCastingVerb(__instance);
                }
            }

            private static void Postfix(Verb __instance, bool __result, Stance __state)
            {
                if (__state != null && __result && __instance.CasterPawn?.stances.curStance is Stance_Warmup)
                {
                    Commit(__instance, __state);
                }
            }

            private static void Finalizer(Verb __instance, Stance __state)
            {
                if (__state != null)
                {
                    ABCombatV2.PopCastingVerb(__instance);
                }
            }
        }

        [HarmonyPatch(typeof(Verb), "TryCastNextBurstShot")]
        private static class Cooldown
        {
            private static void Prefix(Verb __instance, out Stance __state)
            {
                __state = null;
                if (ABCombatV2.Enabled && __instance.caster is Pawn pawn
                    && pawn.stances?.curStance is Stance previous
                    && ABCombatV2.OwnsPair(__instance, pawn.Position, __instance.CurrentTarget))
                {
                    __state = previous;
                    ABCombatV2.PushCastingVerb(__instance, recordStance: true);
                }
            }

            private static void Postfix(Verb __instance, Stance __state)
            {
                if (__state != null && __instance.CasterPawn?.stances.curStance is Stance_Cooldown)
                {
                    Commit(__instance, __state);
                }
            }

            private static void Finalizer(Verb __instance, Stance __state)
            {
                if (__state != null)
                {
                    ABCombatV2.PopCastingVerb(__instance);
                }
            }
        }
    }
}

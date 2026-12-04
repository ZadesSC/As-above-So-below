using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// VANILLA ROUNDS FLY ACROSS FLOORS (cross-floor ballistics, phase 3).
    ///
    /// A vanilla <see cref="Projectile"/> has no height: it is a lerp from <c>origin</c> to
    /// <c>destination</c> over <c>ticksToImpact</c>, with free-intercept checks along each
    /// step and a hit that was rolled at the cast. So a cross-floor round is flown like this:
    ///   * LAUNCH (<see cref="Plan"/>): it keeps the real muzzle as its origin, its destination
    ///     is the target's point brought into the shooter's band, and the points where its
    ///     line crosses each floor are recorded as fractions of the flight. Both participants
    ///     are taken as one cell above their floor (ABShaft.BodyHeight), so with floors two
    ///     cells apart the line crosses floor k of L at fraction (2k+1)/(2L), whichever way
    ///     it flies. The flight time uses the 3D length: the destination carries one storey
    ///     per level as its y, which vanilla's StartingTicksToImpact measures and everything
    ///     else (ExactPosition, rotation, arcs) ignores.
    ///   * FLIGHT (<see cref="Patch_Projectile_ABFlyAcrossFloors"/>): when a step's covered
    ///     fraction passes a planned crossing, origin and destination both move one Slot, so
    ///     ExactPosition stays continuous and ticksToImpact is untouched. The free-intercept
    ///     check is split at the crossing: the part of the step before it is checked in the
    ///     band the round leaves, the part after it in the band it enters (phase 2 finding 1).
    ///     Off-camera rounds step up to 15 ticks at a time; every crossing inside a step is
    ///     handled in order.
    ///   * If the round's actual crossing intersects solid floor, its flight ends there.
    /// </summary>
    public static class ABVanillaFlight
    {
        public sealed class FlightPlan
        {
            public List<float> fractions = new List<float>();
            public int dir;
            public int next;
        }

        private static readonly ConditionalWeakTable<Projectile, FlightPlan> plans =
            new ConditionalWeakTable<Projectile, FlightPlan>();

        internal static readonly AccessTools.FieldRef<Projectile, Vector3> OriginRef =
            AccessTools.FieldRefAccess<Projectile, Vector3>("origin");

        internal static readonly AccessTools.FieldRef<Projectile, Vector3> DestinationRef =
            AccessTools.FieldRefAccess<Projectile, Vector3>("destination");

        internal static readonly AccessTools.FieldRef<Projectile, int> TicksRef =
            AccessTools.FieldRefAccess<Projectile, int>("ticksToImpact");

        internal static readonly AccessTools.FieldRef<Projectile, int> LifetimeRef =
            AccessTools.FieldRefAccess<Projectile, int>("lifetime");

        internal static readonly AccessTools.FieldRef<Projectile, bool> LandedRef =
            AccessTools.FieldRefAccess<Projectile, bool>("landed");

        internal static readonly AccessTools.FieldRef<Projectile, Thing> LauncherRef =
            AccessTools.FieldRefAccess<Projectile, Thing>("launcher");

        internal static readonly AccessTools.FieldRef<ThingWithComps, List<ThingComp>> CompsRef =
            AccessTools.FieldRefAccess<ThingWithComps, List<ThingComp>>("comps");

        internal static readonly MethodInfo mInterceptBetween =
            AccessTools.Method(typeof(Projectile), "CheckForFreeInterceptBetween");

        internal static readonly MethodInfo mImpactSomething =
            AccessTools.Method(typeof(Projectile), "ImpactSomething");

        private static readonly Func<Projectile, Vector3, Vector3, bool> InterceptBetween =
            mInterceptBetween == null ? null
                : AccessTools.MethodDelegate<Func<Projectile, Vector3, Vector3, bool>>(mInterceptBetween);

        private static readonly Action<Projectile> ImpactSomething =
            mImpactSomething == null ? null
                : AccessTools.MethodDelegate<Action<Projectile>>(mImpactSomething, virtualCall: true);

        // Observe-only counters for `AB2: combat report`.
        public static int planned;
        public static int crossed;
        public static int landedOnFloor;
        public static int stepErrors;

        public static void ResetCounters()
        {
            stepErrors = 0;
            planned = 0;
            crossed = 0;
            landedOnFloor = 0;
        }

        public static string CounterReport()
        {
            return "vanilla flight: planned=" + planned + " crossed=" + crossed
                + " landedOnFloor=" + landedOnFloor + " stepErrors=" + stepErrors;
        }

        public static bool TryGetPlan(Projectile p, out FlightPlan plan)
        {
            return plans.TryGetValue(p, out plan);
        }

        internal static void ClearPlan(Projectile p)
        {
            if (p != null)
            {
                plans.Remove(p);
            }
        }

        internal static void SetPlan(Projectile p, FlightPlan plan)
        {
            plans.Remove(p);
            if (plan != null)
            {
                plans.Add(p, plan);
            }
        }

        /// <summary>Vanilla's StartingTicksToImpact, from the round's current fields.</summary>
        internal static float StartingTicks(Projectile p)
        {
            float t = (OriginRef(p) - DestinationRef(p)).magnitude / p.def.projectile.SpeedTilesPerTick;
            return t <= 0f ? 0.001f : t;
        }

        /// <summary>The round's position at a covered fraction of its flight (vanilla's
        /// ExactPosition formula).</summary>
        internal static Vector3 PositionAt(Projectile p, float fraction)
        {
            Vector3 o = OriginRef(p);
            Vector3 d = DestinationRef(p);
            return o.Yto0() + (d - o).Yto0() * fraction + Vector3.up * p.def.Altitude;
        }

        /// <summary>
        /// Plans the flight of a cross-band round the launch prefix kept at its real origin.
        /// Returns a description for the log.
        /// </summary>
        internal static string Plan(Projectile p, Patch_Projectile_ABCrossBandOrigin.LaunchState st)
        {
            Map map = p.Map;
            ABBandMap bands = ABBands.CompOf(map);
            if (bands == null || !bands.Banded)
            {
                return null;
            }
            int levels = Mathf.Abs(st.bandTo - st.bandFrom);
            int dir = st.bandTo > st.bandFrom ? 1 : -1;
            float slot = bands.Slot;
            Vector3 origin = OriginRef(p);
            Vector3 dest = DestinationRef(p);
            if (st.useAim)
            {
                dest.x = st.sol.aim.x;
                dest.z = st.sol.aim.y;
            }
            // The target's point, seen from the shooter's band. Its y is one storey per level
            // BELOW the ground, whichever way the round flies: origin keeps vanilla's muzzle
            // altitude (~8.45), so the flight takes vanilla's time for the same horizontal shot
            // plus one storey per level, never less.
            Vector3 destHere = new Vector3(dest.x, -ABShaft.StoreyHeight * levels, dest.z - dir * levels * slot);
            DestinationRef(p) = destHere;
            var plan = new FlightPlan { dir = dir };
            string text = "flies " + levels + " level(s) " + (dir < 0 ? "down" : "up");
            for (int k = 0; k < levels; k++)
            {
                float f = (2f * k + 1f) / (2f * levels);
                Vector2 from = new Vector2(origin.x, origin.z);
                Vector2 to = new Vector2(destHere.x, destHere.z);
                Vector2 meet = dir < 0
                    ? ABShaft.AlongRay(from, to, (2d * k + 1d) / (2d * levels))
                    : ABShaft.AlongRay(to, from, (2d * (levels - 1 - k) + 1d) / (2d * levels));
                IntVec3 cellHere = ABShaft.FloorCellAt(meet);
                int floorBand = dir < 0 ? st.bandFrom - k : st.bandFrom + k + 1;
                IntVec3 floor = bands.Translate(cellHere, floorBand);
                bool open = ABShaft.FloorOpen(map, bands, floor, floorBand);
                if (!open)
                {
                    // FLOOR IN THE WAY: land where the line meets it.
                    Vector3 landing = new Vector3(meet.x, -ABShaft.StoreyHeight * k, meet.y);
                    DestinationRef(p) = landing;
                    for (int j = 0; j < plan.fractions.Count; j++)
                    {
                        plan.fractions[j] = plan.fractions[j] / f;
                    }
                    int landBand = st.bandFrom + dir * k;
                    IntVec3 landCell = bands.Translate(cellHere, landBand);
                    p.usedTarget = new LocalTargetInfo(landCell);
                    landedOnFloor++;
                    text += "; the line meets solid floor at " + landCell + " (band " + landBand
                        + ") and lands there";
                    break;
                }
                plan.fractions.Add(f);
            }
            int ticks = Mathf.Max(1, Mathf.CeilToInt(StartingTicks(p)));
            TicksRef(p) = ticks;
            LifetimeRef(p) = ticks;
            SetPlan(p, plan.fractions.Count > 0 ? plan : null);
            planned++;
            int finalBand = st.bandFrom + dir * plan.fractions.Count;
            ABCombatRelay.Register(p, st.launcher, st.bandFrom, finalBand, st.solved ? st.sol : default(ABShotSolution));
            return text + ", " + plan.fractions.Count + " crossing(s), " + ticks + " ticks";
        }

        /// <summary>
        /// Projectile.TickInterval for a round with a crossing inside this step. Returns false
        /// to skip the original (this method did the whole step), true to let vanilla run.
        /// </summary>
        internal static bool Step(Projectile p, int delta)
        {
            if (!plans.TryGetValue(p, out FlightPlan plan) || LandedRef(p))
            {
                return true;
            }
            Map map = p.Map;
            ABBandMap bands = map == null ? null : ABBands.CompOf(map);
            if (bands == null || !bands.Banded)
            {
                return true;
            }
            if (!ABCombatRelay.Handles(p))
            {
                // The relay does not survive a reload; register again from the plan.
                IntVec3 now = OriginRef(p).ToIntVec3();
                if (now.InBounds(map) && !bands.InGutter(now))
                {
                    int bandNow = bands.BandOf(now);
                    int from = bandNow - plan.dir * plan.next;
                    ABCombatRelay.Register(p, LauncherRef(p), from,
                        from + plan.dir * plan.fractions.Count, default(ABShotSolution));
                }
            }
            if (plan.next >= plan.fractions.Count)
            {
                return true;
            }
            float start = StartingTicks(p);
            int ticks = TicksRef(p);
            float fEnd = Mathf.Clamp01(1f - (float)(ticks - delta) / start);
            if (fEnd < plan.fractions[plan.next])
            {
                return true;
            }

            // The whole step, as vanilla's TickInterval does it, split at each crossing.
            // ⚠ FROM HERE ON THE ROUND'S STATE HAS CHANGED, so vanilla must not run this step
            // again whatever happens: the method returns false on every path.
            try
            {
                List<ThingComp> comps = CompsRef(p);
                if (comps != null)
                {
                    for (int i = 0; i < comps.Count; i++)
                    {
                        comps[i].CompTickInterval(delta);
                    }
                }
                LifetimeRef(p) -= delta;
                Vector3 from3 = p.ExactPosition;
                TicksRef(p) = ticks - delta;
                float dz = plan.dir * bands.Slot;
                while (plan.next < plan.fractions.Count && fEnd >= plan.fractions[plan.next])
                {
                    Vector3 meet = PositionAt(p, plan.fractions[plan.next]);
                    if (InterceptBetween(p, from3, meet))
                    {
                        return false; // stopped before the floor
                    }
                    OriginRef(p) += new Vector3(0f, 0f, dz);
                    DestinationRef(p) += new Vector3(0f, 0f, dz);
                    plan.next++;
                    crossed++;
                    from3 = meet + new Vector3(0f, 0f, dz);
                    // ⚠ POSITION FOLLOWS THE CROSSING before anything can hit the round: an
                    // intercept on the next leg impacts at Position, and an explosive explodes
                    // there - on the floor it is now flying over, not the one it left.
                    IntVec3 at = from3.ToIntVec3();
                    if (at.InBounds(map))
                    {
                        p.Position = at;
                    }
                    if (ABV2Debug.LogCombat)
                    {
                        ABV2Debug.Combat("projectile " + p.def.defName + " crosses "
                            + (plan.dir < 0 ? "down" : "up") + " at " + meet.ToIntVec3() + " -> " + at);
                    }
                }
                Vector3 to3 = p.ExactPosition;
                if (!to3.InBounds(map))
                {
                    TicksRef(p) += delta;
                    p.Position = p.ExactPosition.ToIntVec3();
                    p.Destroy();
                    return false;
                }
                if (InterceptBetween(p, from3, to3))
                {
                    return false;
                }
                p.Position = to3.ToIntVec3();
                if (TicksRef(p) <= 0)
                {
                    IntVec3 destCell = new IntVec3(DestinationRef(p));
                    if (destCell.InBounds(map))
                    {
                        p.Position = destCell;
                    }
                    ImpactSomething(p);
                }
            }
            catch (Exception e)
            {
                // An exception from vanilla's own intercept or impact (or another mod's patch on
                // them) is not the crossing's fault: log it, and do not switch combat off.
                stepErrors++;
                Log.ErrorOnce(ABLog.Tag + " exception in a projectile's crossing tick ("
                    + p.def?.defName + "): " + e, 762195935 ^ (p.def?.shortHash ?? 0));
            }
            return false;
        }

        internal static void Scribe(Projectile p)
        {
            plans.TryGetValue(p, out FlightPlan plan);
            if (Verse.Scribe.mode == LoadSaveMode.Saving && plan == null)
            {
                return; // nothing written for a round without a crossing plan
            }
            List<float> fractions = plan?.fractions;
            int dir = plan?.dir ?? 0;
            int next = plan?.next ?? 0;
            Scribe_Collections.Look(ref fractions, "ab_crossFractions", LookMode.Value);
            Scribe_Values.Look(ref dir, "ab_crossDir", 0);
            Scribe_Values.Look(ref next, "ab_crossNext", 0);
            if (Verse.Scribe.mode == LoadSaveMode.LoadingVars && fractions != null && fractions.Count > 0)
            {
                SetPlan(p, new FlightPlan { fractions = fractions, dir = dir, next = next });
            }
        }
    }

    /// <summary>Crossings inside a step: see <see cref="ABVanillaFlight"/>.</summary>
    [HarmonyPatch(typeof(Projectile), "TickInterval")]
    public static class Patch_Projectile_ABFlyAcrossFloors
    {
        private static bool Prepare()
        {
            return ABVanillaFlight.mInterceptBetween != null && ABVanillaFlight.mImpactSomething != null;
        }

        private static bool Prefix(Projectile __instance, int delta)
        {
            try
            {
                return ABVanillaFlight.Step(__instance, delta);
            }
            catch (Exception e)
            {
                ABGuard.Disable(ABGuard.Combat, e, "vanilla floor crossing");
                return true;
            }
        }
    }

    /// <summary>
    /// A relayed round on screen ticks every tick: its starting or final band is the viewed one
    /// and its position, seen in that band, is in the camera's view (ABCombatRelay.WatchedFrom).
    /// Vanilla steps a projectile the camera does not see up to 15 ticks at a time and tests
    /// only its map cell, so a round on the other floor would otherwise jump along its leg
    /// there while the relay draws it.
    /// </summary>
    [HarmonyPatch(typeof(Projectile), nameof(Projectile.UpdateRateTicks), MethodType.Getter)]
    public static class Patch_Projectile_ABRelayedTickRate
    {
        private static void Postfix(Projectile __instance, ref int __result)
        {
            if (__result > 1 && ABCombatV2.Enabled && ABCombatRelay.WatchedFrom(__instance))
            {
                __result = 1;
            }
        }
    }

    /// <summary>Saves the pending crossings with the round.</summary>
    [HarmonyPatch(typeof(Projectile), nameof(Projectile.ExposeData))]
    public static class Patch_Projectile_ABSaveFlightPlan
    {
        private static void Postfix(Projectile __instance)
        {
            try
            {
                ABVanillaFlight.Scribe(__instance);
            }
            catch (Exception e)
            {
                Log.WarningOnce(ABLog.Tag + " vanilla flight plan scribe threw: " + e.Message, 762195934);
            }
        }
    }
}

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
    /// COMBAT EXTENDED ROUNDS FLY ACROSS FLOORS (cross-floor ballistics, phase 2).
    ///
    /// A CE round is launched from the real shooter, in the shooter's band, with CE's own
    /// aim, drag, gravity and collisions. Floors are <see cref="ABShaft.StoreyHeight"/>
    /// apart - CE's own wall height and roof plane - so level k below the shooter's floor
    /// sits at height -k * StoreyHeight. The round is aimed at that real height
    /// (<see cref="Patch_CE_ShotAngle_ABStoreyHeight"/>), and where its path crosses a
    /// floor plane over open air it moves one Slot to the next band and keeps flying:
    ///   * DOWN: <c>ProjectileCE.Tick</c> calls <c>ImpactSomething()</c> - its only caller -
    ///     once the round reaches height 0 (or a lerped round's flight time runs out). Over
    ///     an <c>AB_OpenAir</c> cell with a band below, the round moves down instead of
    ///     impacting; over anything else it impacts that floor, as CE would.
    ///   * UP: after each tick, a round at or above StoreyHeight is under the next band's
    ///     floor. Under open air it moves up; under anything else it stops at that ceiling.
    ///
    /// ⚠ CE KEEPS A ROUND'S STATE IN TWO FORMS AND BOTH MOVE. Position is explicit 3D
    /// (<c>exactPosition</c>: x, height, z) for every trajectory worker, but the default
    /// LERPED worker recomputes it each tick from (origin, Destination, startingTicksToImpact)
    /// for x/z and (shotHeight, shotSpeed, shotAngle) for height. So a crossing moves
    /// exactPosition, LastPos, origin, OriginIV3 and Destination by one Slot in z, moves
    /// shotHeight by one storey, and re-derives the flight time and Destination from the new
    /// shotHeight with CE's own formulas - horizontal speed is v·cos(angle) either way, so the
    /// path is continuous. The BALLISTIC worker integrates velocity and only needs the
    /// position moved and ticksToImpact extended (CheckForCollisionBetween skips collisions
    /// once it goes negative). Every one of these fields is saved by ProjectileCE.ExposeData,
    /// so a round saved mid-flight reloads on whichever side of the floor it was.
    ///
    /// Shot LEGALITY is still decided up front by ABShaft (targeter, AI, range); only the
    /// flight is physical now. A legal shot can therefore still meet the floor if dispersion
    /// carries it off the opening, and a burst that keeps firing without a shoot line just
    /// flies and hits whatever its path meets.
    /// </summary>
    public static class ABCEFlight
    {
        private static bool resolved;

        private static FieldInfo fExact;
        private static FieldInfo fLastPos;
        private static FieldInfo fOrigin;
        private static FieldInfo fOriginIV3;
        private static FieldInfo fDestination;
        private static FieldInfo fShotHeight;
        private static FieldInfo fShotSpeed;
        private static FieldInfo fShotAngle;
        private static FieldInfo fShotRotation;
        private static FieldInfo fGravityPerWidth;
        private static FieldInfo fGravityPerHeight;
        private static FieldInfo fStartingTicks;
        private static FieldInfo fTicksToImpact;
        private static FieldInfo fFlightTicks;
        private static FieldInfo fPredicted;
        private static FieldInfo fVelocity;
        private static FieldInfo fLanded;
        private static FieldInfo fGlobalTarget;
        private static FieldInfo fLauncher;
        private static FieldInfo fLastShotLine;
        private static PropertyInfo pExactPosition;
        private static PropertyInfo pTrajectoryWorker;
        private static MethodInfo mImpact;
        private static Type tLerped;

        /// <summary>True when every field and method the crossing touches was found with the
        /// expected type. If CE renames one, rounds fall back to impacting at the floor.</summary>
        public static bool Armed { get; private set; }

        // Observe-only counters for `AB2: combat report`.
        public static int crossedDown;
        public static int crossedUp;
        public static int ceilingHits;
        public static int launched;
        public static int destinationsRepaired;

        public static void ResetCounters()
        {
            destinationsRepaired = 0;
            crossedDown = 0;
            crossedUp = 0;
            ceilingHits = 0;
            launched = 0;
        }

        public static string CounterReport()
        {
            return "CE flight: launched=" + launched + " crossedDown=" + crossedDown
                + " crossedUp=" + crossedUp + " ceilingHits=" + ceilingHits
                + " destinationsRepaired=" + destinationsRepaired
                + (Armed ? "" : " | ⚠ flight seams NOT ARMED (rounds stop at the floor)");
        }

        /// <summary>Rounds launched as overhead fire by a verb whose projectile does not fly
        /// overhead itself: they were placed by map coordinates and must not cross.</summary>
        private static readonly ConditionalWeakTable<Thing, object> mapCoordinateRounds =
            new ConditionalWeakTable<Thing, object>();

        internal static void MarkMapCoordinates(Thing proj)
        {
            if (proj != null)
            {
                mapCoordinateRounds.Remove(proj);
                mapCoordinateRounds.Add(proj, null);
            }
        }

        internal static void Resolve()
        {
            if (resolved)
            {
                return;
            }
            resolved = true;
            Type p = ABCECompat.ProjectileCE;
            if (p == null)
            {
                return;
            }
            fExact = Field(p, "exactPosition", typeof(Vector3));
            fLastPos = Field(p, "LastPos", typeof(Vector3));
            fOrigin = Field(p, "origin", typeof(Vector2));
            fOriginIV3 = Field(p, "OriginIV3", typeof(IntVec3));
            fDestination = Field(p, "Destination", typeof(Vector2));
            fShotHeight = Field(p, "shotHeight", typeof(float));
            fShotSpeed = Field(p, "shotSpeed", typeof(float));
            fShotAngle = Field(p, "shotAngle", typeof(float));
            fShotRotation = Field(p, "shotRotation", typeof(float));
            fGravityPerWidth = Field(p, "GravityPerWidth", typeof(float));
            fGravityPerHeight = Field(p, "GravityPerHeight", typeof(float));
            fStartingTicks = Field(p, "startingTicksToImpact", typeof(float));
            fTicksToImpact = Field(p, "intTicksToImpact", typeof(int));
            fFlightTicks = Field(p, "FlightTicks", typeof(int));
            fPredicted = Field(p, "cachedPredictedPositions", typeof(List<Vector3>));
            fVelocity = Field(p, "velocity", typeof(Vector3));
            fLanded = Field(p, "landed", typeof(bool));
            fGlobalTarget = Field(p, "globalTargetInfo", typeof(RimWorld.Planet.GlobalTargetInfo));
            fLauncher = Field(p, "launcher", typeof(Thing));
            fLastShotLine = Field(p, "lastShotLine", typeof(int));
            pExactPosition = AccessTools.Property(p, "ExactPosition");
            pTrajectoryWorker = AccessTools.Property(p, "TrajectoryWorker");
            mImpact = AccessTools.Method(p, "Impact", new[] { typeof(Thing) });
            tLerped = AccessTools.TypeByName("CombatExtended.LerpedTrajectoryWorker");
            Armed = fExact != null && fLastPos != null && fOrigin != null && fOriginIV3 != null
                && fDestination != null && fShotHeight != null && fShotSpeed != null
                && fShotAngle != null && fShotRotation != null && fGravityPerWidth != null
                && fGravityPerHeight != null && fStartingTicks != null && fTicksToImpact != null
                && fFlightTicks != null && fPredicted != null && fVelocity != null
                && fLanded != null && fGlobalTarget != null && pExactPosition != null
                && pExactPosition.PropertyType == typeof(Vector3) && pExactPosition.CanWrite
                && pTrajectoryWorker != null && mImpact != null && tLerped != null;
        }

        private static FieldInfo Field(Type t, string name, Type expected)
        {
            FieldInfo f = AccessTools.Field(t, name);
            return f != null && f.FieldType == expected ? f : null;
        }

        private static bool Eligible(Thing proj, out Map map, out ABBandMap bands)
        {
            map = null;
            bands = null;
            Resolve();
            if (!Armed || !ABCombatV2.Enabled || proj == null || !proj.Spawned
                || proj.def?.projectile == null || proj.def.projectile.flyOverhead)
            {
                return false;
            }
            map = proj.Map;
            bands = ABBands.CompOf(map);
            if (bands == null || !bands.Banded)
            {
                return false;
            }
            if ((bool)fLanded.GetValue(proj)
                || ((RimWorld.Planet.GlobalTargetInfo)fGlobalTarget.GetValue(proj)).IsValid
                || mapCoordinateRounds.TryGetValue(proj, out _))
            {
                return false;
            }
            return true;
        }

        /// <summary>The ImpactSomething prefix: true = the round moved down a band instead of
        /// impacting. Only over open air with a band below.</summary>
        internal static bool TryCrossDown(Thing proj)
        {
            if (!Eligible(proj, out Map map, out ABBandMap bands))
            {
                return false;
            }
            Vector3 exact = (Vector3)fExact.GetValue(proj);
            Vector3 last = (Vector3)fLastPos.GetValue(proj);
            // ⚠ WHERE THE PATH MET THE FLOOR, NOT WHERE THE TICK ENDED. A rifle round covers
            // about three cells a tick, so the end-of-tick position can be two cells past the
            // floor plane: over the roof when the round actually went down a one-cell hole,
            // or over open air when it actually struck the edge of the roof.
            Vector3 meet = exact;
            if (last.y > 0f && exact.y <= 0f)
            {
                meet = Vector3.Lerp(last, exact, last.y / (last.y - exact.y));
            }
            IntVec3 cell = meet.ToIntVec3();
            IntVec3 end = exact.ToIntVec3();
            if (!cell.InBounds(map) || bands.InGutter(cell) || !end.InBounds(map) || bands.InGutter(end))
            {
                return false;
            }
            int band = bands.BandOf(cell);
            bool open = map.terrainGrid.TerrainAt(cell) == ABDefOf.AB_OpenAir;
            IntVec3 below = band > 0 ? bands.Translate(end, band - 1) : IntVec3.Invalid;
            if (!open || !bands.BandExists(band - 1) || bands.BandOf(end) != band
                || !below.InBounds(map) || bands.InGutter(below))
            {
                if (!open && map.terrainGrid.TerrainAt(end) == ABDefOf.AB_OpenAir)
                {
                    // The tick ended over open air but the path met solid floor first: impact
                    // there, not in mid-air over the hole.
                    pExactPosition.SetValue(proj, meet);
                }
                return false;
            }
            Shift(proj, map, bands, -1, cell);
            crossedDown++;
            return true;
        }

        /// <summary>The Tick postfix: a round at or above one storey is under the next band's
        /// floor. Open air there: it moves up. Anything else: it stops at that ceiling.</summary>
        internal static void TryCrossUp(Thing proj)
        {
            if (proj == null || proj.Destroyed || !Eligible(proj, out Map map, out ABBandMap bands))
            {
                return;
            }
            Vector3 exact = (Vector3)fExact.GetValue(proj);
            float storey = ABShaft.StoreyHeight;
            if (exact.y < storey)
            {
                return;
            }
            // Where the path passed the ceiling plane this tick (see TryCrossDown).
            Vector3 last = (Vector3)fLastPos.GetValue(proj);
            Vector3 meet = exact;
            if (last.y < storey)
            {
                meet = Vector3.Lerp(last, exact, (storey - last.y) / (exact.y - last.y));
            }
            IntVec3 cell = meet.ToIntVec3();
            IntVec3 end = exact.ToIntVec3();
            if (!cell.InBounds(map) || bands.InGutter(cell) || !end.InBounds(map) || bands.InGutter(end))
            {
                return;
            }
            int band = bands.BandOf(cell);
            if (!bands.BandExists(band + 1) || bands.BandOf(end) != band)
            {
                return; // the top band has open sky above it
            }
            IntVec3 above = bands.Translate(cell, band + 1);
            IntVec3 endAbove = bands.Translate(end, band + 1);
            if (!above.InBounds(map) || bands.InGutter(above) || !endAbove.InBounds(map)
                || bands.InGutter(endAbove))
            {
                return;
            }
            if (map.terrainGrid.TerrainAt(above) == ABDefOf.AB_OpenAir)
            {
                Shift(proj, map, bands, +1, above);
                crossedUp++;
                return;
            }
            exact = meet;
            // ⚠ A SOLID FLOOR ABOVE IS A CEILING. CE's own roof test only fires for cells
            // with a roof DEF, which the band above does not always leave behind; the floor
            // of the next level is the ceiling either way.
            pExactPosition.SetValue(proj, new Vector3(exact.x, ABShaft.StoreyHeight, exact.z));
            fLanded.SetValue(proj, true);
            ceilingHits++;
            if (ABV2Debug.LogCombat)
            {
                ABV2Debug.Combat("CE " + proj.def.defName + " hits the ceiling at " + cell
                    + " (band " + band + "): " + map.terrainGrid.TerrainAt(above).defName
                    + " above");
            }
            mImpact.Invoke(proj, new object[] { null });
        }

        /// <summary>CE's lerped flight from the round's current launch fields: seconds until it
        /// returns to height 0, and the Destination that goes with it. Written out because
        /// CE_Utility.MaxProjectileRange treats a launch height under 0.001 as zero, and a
        /// round that has moved UP a band has a negative one.</summary>
        private static bool TryLerpedFlight(Thing proj, Vector2 origin, float shotHeight, out float seconds, out Vector2 destination)
        {
            float v = (float)fShotSpeed.GetValue(proj);
            float a = (float)fShotAngle.GetValue(proj);
            float g = (float)fGravityPerWidth.GetValue(proj);
            float vs = v * Mathf.Sin(a);
            seconds = g > 0.0001f ? (vs + Mathf.Sqrt(Mathf.Max(0f, vs * vs + 2f * g * shotHeight))) / g : 0f;
            float rotation = (float)fShotRotation.GetValue(proj);
            destination = origin + Vector2.up.RotatedBy(rotation) * (v * Mathf.Cos(a) * seconds);
            return seconds > 0f && !float.IsNaN(destination.x) && !float.IsInfinity(destination.x)
                && !float.IsNaN(destination.y) && !float.IsInfinity(destination.y);
        }

        /// <summary>
        /// ⚠ COMBAT EXTENDED LOSES EVERY ROUND IN FLIGHT ON RELOAD, crossed or not, and this
        /// repairs it. ProjectileCE.ExposeData leaves Destination out of the save when it
        /// equals its default, and on load computes that default during LoadingVars - before
        /// PostLoadInit restores GravityPerWidth, which is not saved. CE's range formula then
        /// divides by zero, the lerped position goes to infinity on the first tick, and the
        /// round destroys itself as out of bounds. Measured in game (CE 16.7.4): a same-floor
        /// round saved mid-flight was destroyed on the first tick after the load. The saved
        /// startingTicksToImpact is correct, so the Destination is rebuilt from the same fields
        /// CE used at launch (or after a crossing).
        /// </summary>
        internal static void RepairAfterLoad(Thing proj)
        {
            Resolve();
            if (!Armed || proj == null || Scribe.mode != LoadSaveMode.PostLoadInit)
            {
                return;
            }
            Vector2 dest = (Vector2)fDestination.GetValue(proj);
            if (!float.IsNaN(dest.x) && !float.IsInfinity(dest.x) && !float.IsNaN(dest.y) && !float.IsInfinity(dest.y))
            {
                return;
            }
            Vector2 origin = (Vector2)fOrigin.GetValue(proj);
            if (TryLerpedFlight(proj, origin, (float)fShotHeight.GetValue(proj), out _, out Vector2 rebuilt))
            {
                fDestination.SetValue(proj, rebuilt);
                destinationsRepaired++;
            }
        }

        /// <summary>Move a round one band: <paramref name="dir"/> -1 = down, +1 = up.
        /// <paramref name="upperCell"/> is the open cell it passes, in the upper band.</summary>
        private static void Shift(Thing proj, Map map, ABBandMap bands, int dir, IntVec3 upperCell)
        {
            float dz = dir * bands.Slot;
            float dy = -dir * ABShaft.StoreyHeight;
            Vector3 exact = (Vector3)fExact.GetValue(proj);
            Vector3 moved = new Vector3(exact.x, exact.y + dy, exact.z + dz);
            Vector2 origin = (Vector2)fOrigin.GetValue(proj) + new Vector2(0f, dz);
            fOrigin.SetValue(proj, origin);
            fOriginIV3.SetValue(proj, (IntVec3)fOriginIV3.GetValue(proj) + new IntVec3(0, 0, (int)dz));
            fDestination.SetValue(proj, (Vector2)fDestination.GetValue(proj) + new Vector2(0f, dz));
            float shotHeight = (float)fShotHeight.GetValue(proj) + dy;
            fShotHeight.SetValue(proj, shotHeight);
            fPredicted.SetValue(proj, null);
            // The next tick's collision segment starts here, at the crossing, in the new band.
            // Starting it at the previous tick's position would sweep the new band's cells
            // under the floor the round has only just passed through.
            fLastPos.SetValue(proj, moved);
            fLastShotLine?.SetValue(proj, -1);
            pExactPosition.SetValue(proj, moved); // also moves Position (and the thing grid)

            int flightTicks = (int)fFlightTicks.GetValue(proj);
            object worker = pTrajectoryWorker.GetValue(proj);
            if (tLerped.IsInstanceOfType(worker))
            {
                // CE's own flight formulas (BaseTrajectoryWorker.GetFlightTime and
                // CE_Utility.MaxProjectileRange), from the new launch height. Written out
                // here because MaxProjectileRange treats a height under 0.001 as zero, and a
                // round that has just moved UP has a negative launch height.
                if (TryLerpedFlight(proj, origin, shotHeight, out float seconds, out Vector2 destination))
                {
                    float starting = seconds * 60f;
                    fStartingTicks.SetValue(proj, starting);
                    fDestination.SetValue(proj, destination);
                    fTicksToImpact.SetValue(proj, Mathf.Max(1, Mathf.CeilToInt(starting) - flightTicks));
                }
            }
            else
            {
                // Velocity-integrated: keep velocity, extend the fuse that gates collisions.
                Vector3 vel = (Vector3)fVelocity.GetValue(proj);
                float g = (float)fGravityPerHeight.GetValue(proj) / 3600f;
                int left = (int)fTicksToImpact.GetValue(proj);
                if (g > 0f && moved.y > 0f)
                {
                    float t = (vel.y + Mathf.Sqrt(Mathf.Max(0f, vel.y * vel.y + 2f * g * moved.y))) / g;
                    left = Mathf.Max(left, Mathf.CeilToInt(t) + 2);
                }
                fTicksToImpact.SetValue(proj, Mathf.Max(left, 1));
            }

            int upperBand = bands.BandOf(upperCell);
            Thing launcher = fLauncher?.GetValue(proj) as Thing;
            ABCombatRelay.MarkCrossing(map, upperCell, upperBand, upperBand - 1, launcher);
            if (ABV2Debug.LogCombat)
            {
                ABV2Debug.Combat("CE " + proj.def.defName + " crosses " + (dir < 0 ? "down" : "up")
                    + " at " + upperCell + " (band " + upperBand + "): " + exact.ToString("F2")
                    + " -> " + moved.ToString("F2") + ", shotHeight " + shotHeight.ToString("F2")
                    + ", ticksToImpact " + fTicksToImpact.GetValue(proj));
            }
        }
    }

    /// <summary>Rebuilds a reloaded round's Destination: see
    /// <see cref="ABCEFlight.RepairAfterLoad"/>.</summary>
    [HarmonyPatch]
    public static class Patch_CE_ExposeData_ABRepairDestination
    {
        private static MethodBase TargetMethod()
        {
            Type p = ABCECompat.ProjectileCE;
            return p == null ? null : AccessTools.DeclaredMethod(p, "ExposeData", Type.EmptyTypes);
        }

        private static bool Prepare()
        {
            ABCEFlight.Resolve();
            return TargetMethod() != null && ABCEFlight.Armed;
        }

        private static void Postfix(Thing __instance)
        {
            try
            {
                ABCEFlight.RepairAfterLoad(__instance);
            }
            catch (Exception e)
            {
                Log.WarningOnce(ABLog.Tag + " CE reload repair threw: " + e.Message, 762195933);
            }
        }
    }

    /// <summary>The downward crossing: see <see cref="ABCEFlight"/>.</summary>
    [HarmonyPatch]
    public static class Patch_CE_ImpactSomething_ABCrossFloor
    {
        private static MethodBase TargetMethod()
        {
            Type p = ABCECompat.ProjectileCE;
            return p == null ? null : AccessTools.DeclaredMethod(p, "ImpactSomething", Type.EmptyTypes);
        }

        private static bool Prepare()
        {
            ABCEFlight.Resolve();
            return TargetMethod() != null && ABCEFlight.Armed;
        }

        private static bool Prefix(Thing __instance)
        {
            try
            {
                return !ABCEFlight.TryCrossDown(__instance);
            }
            catch (Exception e)
            {
                ABGuard.Disable(ABGuard.Combat, e, "CE floor crossing (down)");
                return true;
            }
        }
    }

    /// <summary>The upward crossing and the ceiling: see <see cref="ABCEFlight"/>.</summary>
    [HarmonyPatch]
    public static class Patch_CE_Tick_ABCrossFloor
    {
        private static MethodBase TargetMethod()
        {
            Type p = ABCECompat.ProjectileCE;
            return p == null ? null : AccessTools.DeclaredMethod(p, "Tick", Type.EmptyTypes);
        }

        private static bool Prepare()
        {
            ABCEFlight.Resolve();
            return TargetMethod() != null && ABCEFlight.Armed;
        }

        private static void Postfix(Thing __instance)
        {
            try
            {
                ABCEFlight.TryCrossUp(__instance);
            }
            catch (Exception e)
            {
                ABGuard.Disable(ABGuard.Combat, e, "CE floor crossing (up)");
            }
        }
    }

    /// <summary>
    /// THE AIM SOLVES A REAL HEIGHT DIFFERENCE. CE derives a round's elevation from
    /// <c>ShotAngle(source, targetPos)</c>, after the band-local bearing seam has moved the
    /// target into the shooter's band. Lowering (or raising) the target by one storey per
    /// band makes <c>TryFindShotAngle</c> aim at where the target really is, so the round's
    /// own arc crosses the floor between them. Overhead fire (map coordinates) and instant
    /// rounds (remapped at the ray cast) are left alone.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_CE_ShotAngle_ABStoreyHeight
    {
        private static PropertyInfo pProjectile;

        private static FieldInfo fIsInstant;

        private static MethodBase TargetMethod()
        {
            Type t = ABCECompat.VerbCE;
            if (t == null)
            {
                return null;
            }
            foreach (MethodInfo m in AccessTools.GetDeclaredMethods(t))
            {
                ParameterInfo[] p = m.GetParameters();
                if (m.Name == "ShotAngle" && m.ReturnType == typeof(float) && p.Length == 2
                    && p[0].ParameterType == typeof(Vector3) && p[1].ParameterType == typeof(Vector3))
                {
                    return m;
                }
            }
            return null;
        }

        private static bool Prepare()
        {
            ABCEFlight.Resolve();
            pProjectile = ABCECompat.VerbCE == null ? null : AccessTools.Property(ABCECompat.VerbCE, "Projectile");
            Type props = AccessTools.TypeByName("CombatExtended.ProjectilePropertiesCE");
            fIsInstant = props == null ? null : AccessTools.Field(props, "isInstant");
            return TargetMethod() != null && ABCEFlight.Armed && pProjectile != null
                && fIsInstant != null && fIsInstant.FieldType == typeof(bool);
        }

        private static void Prefix(Verb __instance, ref Vector3 __1)
        {
            try
            {
                Thing caster = __instance?.caster;
                if (caster == null || !caster.Spawned || !ABCombatV2.Enabled)
                {
                    return;
                }
                LocalTargetInfo targ = __instance.CurrentTarget;
                if (!targ.IsValid)
                {
                    return;
                }
                ABBandMap bands = ABBands.CompOf(caster.Map);
                if (bands == null || !bands.Banded || !targ.Cell.InBounds(caster.Map)
                    || bands.InGutter(targ.Cell))
                {
                    return;
                }
                int casterBand = bands.BandOf(caster.Position);
                int targBand = bands.BandOf(targ.Cell);
                if (casterBand == targBand)
                {
                    return;
                }
                ThingDef proj = pProjectile.GetValue(__instance) as ThingDef;
                if (proj?.projectile == null || (bool)fIsInstant.GetValue(proj.projectile)
                    || ABCombatV2.LaunchIsOverhead(proj, __instance, __instance.verbProps))
                {
                    return;
                }
                __1 = new Vector3(__1.x, __1.y + (targBand - casterBand) * ABShaft.StoreyHeight, __1.z);
            }
            catch (Exception e)
            {
                ABGuard.Disable(ABGuard.Combat, e, "CE cross-floor aim height");
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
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
    ///     an open cell (ABBands.PassesThrough) with a band below, the round moves down instead of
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
    /// ONE CROSSING PER TICK, AND WHY THAT IS ENOUGH. Each tick is tested once for a downward
    /// crossing (ImpactSomething) and once for an upward one (the Tick postfix), against
    /// where the path met the plane that tick. To pass two floor planes in one tick a round
    /// must move two cells vertically per tick: a rifle round at about 2.8 cells a tick would
    /// have to fly steeper than about 35 degrees. Should it happen, the second plane is
    /// caught on the next tick, at that tick's crossing point.
    ///
    /// The drawn sprite of a lerped round sits 0.84 x height north of its true cell (CE's
    /// ExactPosToDrawPos), so it shifts by about 1.7 cells at a crossing. Cosmetic; left as is.
    ///
    /// Shot LEGALITY is still decided up front by ABShaft (targeter, AI, range), now from the
    /// same heights the round flies between (ABCombatV2.ShotHeights); only the flight is
    /// physical. A legal shot can therefore still meet the floor if dispersion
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
        private static MethodInfo mCheckForCollisionBetween;
        private static MethodInfo mImpactSomething;
        internal static bool MortarSweepPatched { get; set; }
        private static readonly Type mortarVerb = AccessTools.TypeByName("CombatExtended.Verb_ShootMortarCE");
        private static readonly FieldInfo mortarWorldTarget = mortarVerb == null ? null : AccessTools.Field(mortarVerb, "globalTargetInfo");
        private sealed class MortarRound
        {
            public int AimBand = -1;
        }

        private static readonly ConditionalWeakTable<Thing, MortarRound> mortarRounds = new();
        [ThreadStatic] private static Thing strikingRoof;

        internal static bool MortarRoofPatched { get; set; }

        internal static bool IsLocalMortar(Verb verb, ThingDef shell) =>
            MortarSweepPatched && MortarRoofPatched && mImpactSomething != null && shell?.projectile?.flyOverhead == true
            && mortarVerb?.IsInstanceOfType(verb) == true && verb.caster?.def.building?.IsMortar == true
            && mortarWorldTarget?.GetValue(verb) is RimWorld.Planet.GlobalTargetInfo target && !target.IsValid;

        internal static void MarkMortar(Thing shell, int aimBand) =>
            mortarRounds.GetOrCreateValue(shell).AimBand = aimBand;

        internal static bool TryGetMortarAimBand(Thing shell, out int aimBand)
        {
            aimBand = -1;
            if (!IsPhysicalMortar(shell) || !mortarRounds.TryGetValue(shell, out MortarRound mortar))
                return false;
            aimBand = mortar.AimBand;
            return true;
        }

        internal static bool IsStrikingRoof(Thing shell) => strikingRoof == shell;

        internal static bool CheckNativeRoof(bool overhead, Thing shell) =>
            overhead && (!IsPhysicalMortar(shell) || IsStrikingRoof(shell));

        internal static bool IsPhysicalMortar(Thing shell) =>
            MortarSweepPatched && MortarRoofPatched && ABCombatV2.Enabled && mortarRounds.TryGetValue(shell, out _);

        internal static bool HasWorldTarget(Thing shell) =>
            ((RimWorld.Planet.GlobalTargetInfo)fGlobalTarget.GetValue(shell)).IsValid;
        private static AccessTools.FieldRef<Thing, Vector3> refExact;

        /// <summary>True when every field and method the crossing touches was found with the
        /// expected type. If CE renames one, rounds fall back to impacting at the floor.</summary>
        public static bool Armed { get; private set; }

        // Observe-only counters for `AB2: combat report`.
        public static int crossedDown;
        public static int crossedUp;
        public static int ceilingHits;
        public static int launched;
        public static int destinationsRepaired;
        public static int destinationRepairsFailed;
        public static int swept;
        public static int sweepErrors;

        public static void ResetCounters()
        {
            destinationsRepaired = 0;
            destinationRepairsFailed = 0;
            sweepErrors = 0;
            cellsPastUpCrossing = 0;
            interceptsClipped = 0;
            swept = 0;
            crossedDown = 0;
            crossedUp = 0;
            ceilingHits = 0;
            launched = 0;
        }

        public static string CounterReport()
        {
            return "CE flight: launched=" + launched + " crossedDown=" + crossedDown
                + " crossedUp=" + crossedUp + " ceilingHits=" + ceilingHits
                + " destinationsRepaired=" + destinationsRepaired + " destinationRepairsFailed=" + destinationRepairsFailed
                + " sweptAfterCrossing=" + swept + " sweepErrors=" + sweepErrors + " cellsPastUpCrossing=" + cellsPastUpCrossing + " interceptsClipped=" + interceptsClipped
                + (Armed ? "" : " | ⚠ flight seams NOT ARMED (rounds stop at the floor)");
        }

        /// <summary>Guided rounds placed by map coordinates: they must not cross.</summary>
        private static readonly ConditionalWeakTable<Thing, object> mapCoordinateRounds =
            new ConditionalWeakTable<Thing, object>();

        private static readonly ConditionalWeakTable<Thing, object> returnRounds =
            new ConditionalWeakTable<Thing, object>();

        internal static void MarkReturnRound(Thing projectile, bool exposed)
        {
            returnRounds.Remove(projectile);
            if (exposed)
            {
                returnRounds.Add(projectile, null);
            }
        }

        internal static bool HasExposedTarget(Thing projectile, Thing target)
            => ABCombatV2.Enabled && returnRounds.TryGetValue(projectile, out _)
                && ABCECompat.fIntendedTarget?.GetValue(projectile) is LocalTargetInfo intended
                && intended.Thing == target;

        internal static void MarkMapCoordinates(Thing proj)
        {
            if (proj != null)
            {
                mapCoordinateRounds.Remove(proj);
                mapCoordinateRounds.Add(proj, null);
            }
        }

        /// <summary>Saves and restores the map-coordinate mark with the round, so a reloaded
        /// overhead-fire or guided round does not start crossing floors in the band it was
        /// placed in.</summary>
        internal static void ScribeMark(Thing proj)
        {
            bool marked = proj != null && mapCoordinateRounds.TryGetValue(proj, out _);
            Scribe_Values.Look(ref marked, "ab_mapCoordinates", false);
            if (Scribe.mode == LoadSaveMode.LoadingVars && marked)
            {
                MarkMapCoordinates(proj);
            }

            if (proj.def.projectile.flyOverhead)
            {
                bool mortar = mortarRounds.TryGetValue(proj, out MortarRound flight);
                Scribe_Values.Look(ref mortar, "ab_physicalMortar");
                if (mortar)
                {
                    int aimBand = flight?.AimBand ?? -1;
                    Scribe_Values.Look(ref aimBand, "ab_mortarAimBand", -1);
                    if (Scribe.mode == LoadSaveMode.LoadingVars)
                        MarkMortar(proj, aimBand);
                }
            }

            bool exposed = returnRounds.TryGetValue(proj, out _);
            Scribe_Values.Look(ref exposed, "ab_forwardLeanTarget");
            if (Scribe.mode == LoadSaveMode.LoadingVars && exposed)
            {
                MarkReturnRound(proj, true);
            }
        }

        private static PropertyInfo pGuided;
        private static FieldInfo fHoming;

        /// <summary>
        /// ⚠ GUIDED AND HOMING ROUNDS STEER AT MAP COORDINATES. CE's homing and smart-rocket
        /// workers turn toward intendedTarget's DrawPos (or cell) every tick; flown in the
        /// shooter's band that point is a whole Slot away in z and the round would turn toward
        /// the gutter. They keep phase 1's launch-time remap into the target's band, where
        /// their steering is right.
        /// </summary>
        internal static bool IsGuided(Thing proj)
        {
            Resolve();
            if (proj == null || ABCECompat.ProjectileCE == null)
            {
                return false;
            }
            if (fHoming == null)
            {
                fHoming = AccessTools.Field(ABCECompat.ProjectileCE, "homingAcceleration");
                Type worker = AccessTools.TypeByName("CombatExtended.BaseTrajectoryWorker");
                pGuided = worker == null ? null : AccessTools.Property(worker, "GuidedProjectile");
            }
            if (fHoming != null && fHoming.FieldType == typeof(float) && (float)fHoming.GetValue(proj) > 0f)
            {
                return true;
            }
            object w = pTrajectoryWorker?.GetValue(proj);
            return w != null && pGuided != null && (bool)pGuided.GetValue(w);
        }

        /// <summary>
        /// A homing weapon trait (Fable #42 re-review M3): Verb_LaunchProjectileCE gives the
        /// round homingAcceleration and the homing worker from the weapon's unique-weapon
        /// traits just before Launch, so the def says nothing. Such a round is guided, takes
        /// the map-coordinate remap, and must not be aimed one storey off.
        /// </summary>
        private static readonly Dictionary<Type, PropertyInfo> traitsProps = new Dictionary<Type, PropertyInfo>();

        private static readonly Dictionary<Type, FieldInfo> homingFields = new Dictionary<Type, FieldInfo>();

        internal static bool HasHomingTrait(Verb verb)
        {
            ThingWithComps eq = verb?.EquipmentSource;
            if (eq == null)
            {
                return false;
            }
            List<ThingComp> comps = eq.AllComps;
            for (int i = 0; i < comps.Count; i++)
            {
                ThingComp comp = comps[i];
                if (comp == null || comp.GetType().Name != "CompUniqueWeapon")
                {
                    continue;
                }
                if (!traitsProps.TryGetValue(comp.GetType(), out PropertyInfo pTraits))
                {
                    pTraits = AccessTools.Property(comp.GetType(), "TraitsListForReading");
                    traitsProps[comp.GetType()] = pTraits;
                }
                if (!(pTraits?.GetValue(comp) is System.Collections.IEnumerable traits))
                {
                    return false;
                }
                foreach (object trait in traits)
                {
                    if (trait == null)
                    {
                        continue;
                    }
                    if (!homingFields.TryGetValue(trait.GetType(), out FieldInfo f))
                    {
                        f = AccessTools.Field(trait.GetType(), "homingAcceleration");
                        if (f != null && f.FieldType != typeof(float))
                        {
                            f = null;
                        }
                        homingFields[trait.GetType()] = f;
                    }
                    if (f != null && (float)f.GetValue(trait) > 0f)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static readonly Dictionary<Type, FieldInfo> instantFields = new Dictionary<Type, FieldInfo>();

        /// <summary>
        /// Does this CE round fly by map coordinates instead of crossing floors? A shell
        /// (flyOverhead) does outside the local mortar verb, as does an instant round from a verb that needs no line of
        /// sight. requireLineOfSight=false otherwise decides only targeting: an ordinary round
        /// from such a verb (Local's Javelin) leaves from the shooter and crosses floors where
        /// its arc does, so solid floors and ceilings stop it. Guided rounds are checked
        /// separately.
        /// </summary>
        internal static bool FliesByMapCoordinates(ThingDef proj, Verb verb, VerbProperties props)
        {
            if (IsLocalMortar(verb, proj))
                return false;
            object projectile = proj?.projectile;
            if (projectile == null || proj.projectile.flyOverhead)
            {
                return ABCombatV2.LaunchIsOverhead(proj, verb, props);
            }
            Type t = projectile.GetType();
            if (!instantFields.TryGetValue(t, out FieldInfo f))
            {
                f = AccessTools.Field(t, "isInstant");
                if (f != null && f.FieldType != typeof(bool))
                {
                    f = null;
                }
                instantFields[t] = f;
            }
            if (f == null)
            {
                return ABCombatV2.LaunchIsOverhead(proj, verb, props);
            }
            return (bool)f.GetValue(projectile) && ABCombatV2.LaunchIsOverhead(proj, verb, props);
        }

        /// <summary>Same, from a projectile def, for the aim (before the round exists).</summary>
        internal static bool IsGuidedDef(ThingDef def)
        {
            object props = def?.projectile;
            if (props == null)
            {
                return false;
            }
            PropertyInfo pw = AccessTools.Property(props.GetType(), "TrajectoryWorker");
            object w = pw?.GetValue(props);
            PropertyInfo pg = w == null ? null : AccessTools.Property(w.GetType(), "GuidedProjectile");
            return pg != null && (bool)pg.GetValue(w);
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
            mCheckForCollisionBetween = AccessTools.Method(p, "CheckForCollisionBetween", Type.EmptyTypes);
            if (mCheckForCollisionBetween != null && mCheckForCollisionBetween.ReturnType != typeof(bool))
            {
                mCheckForCollisionBetween = null;
            }
            try
            {
                refExact = fExact == null ? null : AccessTools.FieldRefAccess<Thing, Vector3>(fExact);
            }
            catch (Exception)
            {
                refExact = null;
            }
            mImpactSomething = AccessTools.DeclaredMethod(p, "ImpactSomething", Type.EmptyTypes);
            Armed = fExact != null && fLastPos != null && fOrigin != null && fOriginIV3 != null
                && fDestination != null && fShotHeight != null && fShotSpeed != null
                && fShotAngle != null && fShotRotation != null && fGravityPerWidth != null
                && fGravityPerHeight != null && fStartingTicks != null && fTicksToImpact != null
                && fFlightTicks != null && fPredicted != null && fVelocity != null
                && fLanded != null && fGlobalTarget != null && pExactPosition != null
                && pExactPosition.PropertyType == typeof(Vector3) && pExactPosition.CanWrite
                && pTrajectoryWorker != null && mImpact != null && lerpedWorker != null
                && mCheckForCollisionBetween != null;
        }

        /// <summary>Moves a shell that has just arrived on its target's floor up to the top floor, to
        /// fly from there as a local mortar shell does. One that arrives too low to clear the top
        /// floor keeps CE's own flight.</summary>
        internal static void BeginArrival(Thing shell)
        {
            if (!Armed || !MortarSweepPatched || !MortarRoofPatched || !shell.Spawned || !shell.def.projectile.flyOverhead)
                return;

            Map map = shell.Map;
            ABBandMap bands = ABBands.CompOf(map);
            int aimBand = bands.BandOf(shell.Position);
            int above = bands.bandCount - 1 - aimBand;
            if (ReadExact(shell).y <= above * ABShaft.StoreyHeight)
                return;

            MarkMortar(shell, aimBand);
            for (int i = 0; i < above; i++)
                Shift(shell, map, bands, 1, shell.Position, ReadExact(shell), sweepRemainder: false);
        }

        // Called at CE's normal sweep seam, after movement and before it commits the tick endpoint.
        // Sweep to each plane first, then hand the remaining segment back to CE in the next band.
        internal static bool CrossMortarPlanes(Thing shell, ref Vector3 end)
        {
            if (!shell.def.projectile.flyOverhead || !IsPhysicalMortar(shell))
                return false;

            Map map = shell.Map;
            ABBandMap bands = ABBands.CompOf(map);
            Vector3 start = (Vector3)fLastPos.GetValue(shell);
            bool rising = end.y > start.y;
            float storey = ABShaft.StoreyHeight;
            int band = bands.BandOf(shell.Position);

            if (rising)
            {
                while (start.y <= storey && end.y > storey)
                {
                    if (!bands.BandExists(band + 1))
                        break;

                    Vector3 meet = MeetPlane(end, start, storey);
                    IntVec3 above = bands.Translate(meet.ToIntVec3(), band + 1);
                    TerrainDef terrain = above.GetTerrain(map);
                    // CE overhead flight ignores ordinary walls and roofs. A solid upper floor
                    // or an occupied rooftop still forms a ceiling between bands.
                    bool blocked = !ABBands.SeesThrough(terrain)
                        && (!ABBands.IsRooftop(terrain) || ABSkySync.RooftopOccupant(map, above) != null);
                    pExactPosition.SetValue(shell, meet);
                    if ((bool)mCheckForCollisionBetween.Invoke(shell, null))
                        return true;
                    if (blocked)
                    {
                        ceilingHits++;
                        fLanded.SetValue(shell, true);
                        mImpact.Invoke(shell, new object[] { null });
                        return true;
                    }

                    pExactPosition.SetValue(shell, end);
                    band++;
                    crossedUp++;
                    Shift(shell, map, bands, 1, above, meet, sweepRemainder: false);
                    start = (Vector3)fLastPos.GetValue(shell);
                    end = ReadExact(shell);
                }
            }
            else
            {
                // Only the highest roof lacks a band above it to supply the crossing plane.
                if (band == bands.bandCount - 1 && start.y > storey && end.y <= storey)
                {
                    Vector3 meet = MeetPlane(start, end, storey);
                    IntVec3 cell = meet.ToIntVec3();
                    if (cell.Roofed(map))
                    {
                        pExactPosition.SetValue(shell, meet);
                        if ((bool)mCheckForCollisionBetween.Invoke(shell, null) || StrikeRoof(shell, map, cell, meet, end))
                            return true;
                        start = meet;
                    }
                }

                while (band > 0 && start.y >= 0f && end.y <= 0f && end.y < start.y)
                {
                    Vector3 meet = MeetPlane(start, end, 0f);
                    IntVec3 cell = meet.ToIntVec3();
                    pExactPosition.SetValue(shell, meet);
                    if ((bool)mCheckForCollisionBetween.Invoke(shell, null))
                        return true;
                    if (ABMortarFlight.StopsOnFloor(map, bands, cell, band))
                    {
                        mImpactSomething.Invoke(shell, null);
                        return true;
                    }

                    pExactPosition.SetValue(shell, end);
                    crossedDown++;
                    Shift(shell, map, bands, -1, cell, meet, sweepRemainder: false);
                    start = (Vector3)fLastPos.GetValue(shell);
                    end = ReadExact(shell);
                    band--;
                    IntVec3 below = start.ToIntVec3();
                    if (StrikeRoof(shell, map, below, start, end))
                        return true;
                }
            }
            return false;
        }

        private static bool StrikeRoof(Thing shell, Map map, IntVec3 cell, Vector3 meet, Vector3 end)
        {
            RoofDef roof = cell.GetRoof(map);
            bool full = cell.GetEdifice(map)?.def.Fillage == FillCategory.Full;
            if (roof?.isThickRoof == true || full)
            {
                pExactPosition.SetValue(shell, meet);
                fLastPos.SetValue(shell, meet);
                Thing previousRoofStrike = strikingRoof;
                strikingRoof = shell;
                try
                {
                    mImpactSomething.Invoke(shell, null);
                }
                finally
                {
                    strikingRoof = previousRoofStrike;
                }
                return true;
            }
            if (roof != null)
                RoofCollapserImmediate.DropRoofInCells(cell, map);
            pExactPosition.SetValue(shell, end);
            fLastPos.SetValue(shell, meet);
            return false;
        }

        /// <summary>exactPosition without boxing where the runtime allows a field ref.</summary>
        internal static Vector3 ReadExact(Thing proj)
        {
            return refExact != null ? refExact(proj) : (Vector3)fExact.GetValue(proj);
        }

        private static FieldInfo Field(Type t, string name, Type expected)
        {
            FieldInfo f = AccessTools.Field(t, name);
            return f != null && f.FieldType == expected ? f : null;
        }

        private static bool Eligible(Thing proj, out Map map, out ABBandMap bands, bool falling = false)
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
                || (mapCoordinateRounds.TryGetValue(proj, out _)
                    && !(falling && ABCEPointDefense.IsInterceptor(proj)))
                || IsGuided(proj))
            {
                // A guided round steers at map coordinates (the phase 1 remap): it never
                // crosses a floor, whether it was remapped or not. A point-defense round keeps its
                // turret's coordinates on the way up, but falls through open air like any other.
                return false;
            }
            return true;
        }

        /// <summary>The ImpactSomething prefix: true = the round moved down a band instead of
        /// impacting. Only over open air with a band below.</summary>
        internal static bool TryCrossDown(Thing proj)
        {
            if (!Eligible(proj, out Map map, out ABBandMap bands, falling: true))
            {
                return false;
            }
            Vector3 exact = ReadExact(proj);
            if (exact.y > 0f)
            {
                // A lerped round whose flight time ran out a hair above the floor: CE impacts it
                // where it is, as it always has. Only a round at or under the plane crosses.
                return false;
            }
            Vector3 last = (Vector3)fLastPos.GetValue(proj);
            // ⚠ WHERE THE PATH MET THE FLOOR, NOT WHERE THE TICK ENDED. A rifle round covers
            // about three cells a tick, so the end-of-tick position can be two cells past the
            // floor plane: over the roof when the round actually went down a one-cell hole,
            // or over open air when it actually struck the edge of the roof.
            Vector3 meet = exact;
            if (last.y > 0f && exact.y <= 0f)
            {
                meet = MeetPlane(last, exact, 0f);
            }
            IntVec3 cell = ABShaft.FloorCellAt(new Vector2(meet.x, meet.z));
            IntVec3 end = exact.ToIntVec3();
            if (!cell.InBounds(map) || bands.InGutter(cell) || !end.InBounds(map) || bands.InGutter(end))
            {
                return false;
            }
            int band = bands.BandOf(cell);
            bool open = ABBands.PassesThrough(map.terrainGrid.TerrainAt(cell));
            IntVec3 below = band > 0 ? bands.Translate(end, band - 1) : IntVec3.Invalid;
            if (!open || !bands.BandExists(band - 1) || bands.BandOf(end) != band
                || !below.InBounds(map) || bands.InGutter(below))
            {
                if (!open && band > 0)
                {
                    pExactPosition.SetValue(proj, meet);
                    proj.Position = cell;
                }
                return false;
            }
            crossedDown++;
            Shift(proj, map, bands, -1, cell, meet);
            return true;
        }

        /// <summary>The Tick postfix: a round at or above one storey is under the next band's
        /// floor. Open air there: it moves up. Anything else: it stops at that ceiling.</summary>
        internal static void TryCrossUp(Thing proj)
        {
            // Cheapest test first: this runs after every tick of every CE round on the map.
            if (proj == null || ReadExact(proj).y < ABShaft.StoreyHeight || proj.Destroyed
                || !UpCrossingThisTick(proj, out Map map, out ABBandMap bands, out Vector3 meet,
                    out IntVec3 cell, out IntVec3 above))
            {
                return;
            }
            Vector3 exact;
            int band = bands.BandOf(cell);
            if (ABBands.PassesThrough(map.terrainGrid.TerrainAt(above)))
            {
                crossedUp++;
                Shift(proj, map, bands, +1, above, meet);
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

        /// <summary>
        /// THE ONE ANSWER TO "DOES THIS TICK CROSS UP, AND WHERE" (Fable #45 review L1), shared
        /// by <see cref="TryCrossUp"/>, the cell skip and the shield clip, so that they can
        /// never disagree about a tick. True when the round rose to the ceiling plane this tick
        /// and the band above can take it: the meet point (or, for a round already above the
        /// plane, the end of the tick) and the end of the tick are in the same band, in bounds
        /// and out of the gutter, with a band above. <paramref name="above"/> is the meet
        /// cell in that band; it is open air for a crossing and anything else for a ceiling.
        /// </summary>
        internal static bool UpCrossingThisTick(Thing proj, out Map map, out ABBandMap bands,
            out Vector3 meet, out IntVec3 cell, out IntVec3 above)
        {
            meet = Vector3.zero;
            cell = above = IntVec3.Invalid;
            bands = null;
            map = null;
            float storey = ABShaft.StoreyHeight;
            Vector3 exact = ReadExact(proj);
            if (exact.y < storey || !Eligible(proj, out map, out bands))
            {
                return false;
            }
            Vector3 last = (Vector3)fLastPos.GetValue(proj);
            if (exact.y <= last.y)
            {
                // ⚠ ONLY A RISING ROUND MEETS A CEILING. A round that has just crossed DOWN sits
                // at exactly one storey (CE rounds heights to 3 decimals, so 0.000 + 2 = 2.000)
                // with its LastPos on the plane; without this it would bounce straight back up
                // through an open cell, or be stopped as a false ceiling hit under a solid one.
                return false;
            }
            meet = last.y < storey ? MeetPlane(exact, last, storey) : exact;
            cell = ABShaft.FloorCellAt(new Vector2(meet.x, meet.z));
            IntVec3 end = exact.ToIntVec3();
            if (!cell.InBounds(map) || bands.InGutter(cell) || !end.InBounds(map) || bands.InGutter(end))
            {
                return false;
            }
            int band = bands.BandOf(cell);
            if (!bands.BandExists(band + 1) || bands.BandOf(end) != band)
            {
                return false; // the top band has open sky above it
            }
            above = bands.Translate(cell, band + 1);
            IntVec3 endAbove = bands.Translate(end, band + 1);
            return above.InBounds(map) && !bands.InGutter(above) && endAbove.InBounds(map) && !bands.InGutter(endAbove);
        }

        /// <summary>The same for a downward crossing: the round fell to the floor plane this
        /// tick over open air with a band below, as <see cref="TryCrossDown"/> will cross it.</summary>
        internal static bool DownCrossingThisTick(Thing proj, out Vector3 meet)
        {
            meet = Vector3.zero;
            Vector3 exact = ReadExact(proj);
            if (exact.y > 0f || !Eligible(proj, out Map map, out ABBandMap bands))
            {
                return false;
            }
            Vector3 last = (Vector3)fLastPos.GetValue(proj);
            if (last.y <= 0f)
            {
                return false;
            }
            meet = MeetPlane(last, exact, 0f);
            IntVec3 cell = ABShaft.FloorCellAt(new Vector2(meet.x, meet.z));
            IntVec3 end = exact.ToIntVec3();
            if (!cell.InBounds(map) || bands.InGutter(cell) || !end.InBounds(map) || bands.InGutter(end))
            {
                return false;
            }
            int band = bands.BandOf(cell);
            IntVec3 below = band > 0 ? bands.Translate(end, band - 1) : IntVec3.Invalid;
            return ABBands.PassesThrough(map.terrainGrid.TerrainAt(cell)) && bands.BandExists(band - 1)
                && bands.BandOf(end) == band && below.InBounds(map) && !bands.InGutter(below);
        }

        internal static Vector3 MeetPlane(Vector3 upper, Vector3 lower, float height)
        {
            double fraction = ((double)upper.y - height) / ((double)upper.y - lower.y);
            Vector2 point = ABShaft.AlongRay(new Vector2(upper.x, upper.z),
                new Vector2(lower.x, lower.z), fraction);
            return new Vector3(point.x, height, point.y);
        }

        public static int cellsPastUpCrossing;

        public static int interceptsClipped;

        /// <summary>
        /// ⚠ THE PART OF AN UP-CROSSING TICK PAST THE CEILING PLANE BELONGS TO THE BAND ABOVE.
        /// CE sweeps the whole tick (LastPos to ExactPosition) in the band the round is still
        /// in before <see cref="TryCrossUp"/> moves it. ProjectileCE.CheckCellForCollision only
        /// looks into a cell whose cover reaches the lower of the two heights (a wall or rock,
        /// about 2 high), and above 2 nothing in that cell's box can be hit but its ROOF, whose
        /// box starts at 2: so a round that has passed the plane over open air and runs on over
        /// a lower-band cell holding both a wall and a roof is impacted at that roof's face,
        /// though it is already above that floor. Seen once in game (p4c3-F1: an upward round
        /// impacted with no hit thing at height 2.27 entering band 1's (70, 86), under band 2's
        /// floor); what stood there was not recorded. Reproduced deterministically by the
        /// three-level CE test, which sets the tick by hand. True for a cell CE is about to
        /// check that the tick's path ENTERS past the meet point of an open-air up-crossing;
        /// the crossing's own sweep checks that stretch in the band above (<see cref="Shift"/>).
        /// </summary>
        internal static bool CellPastUpCrossing(Thing proj, IntVec3 cell)
        {
            if (!UpCrossingThisTick(proj, out Map map, out ABBandMap bands, out Vector3 meet,
                    out IntVec3 meetCell, out IntVec3 above))
            {
                return false;
            }
            Vector3 last = (Vector3)fLastPos.GetValue(proj);
            Vector3 exact = ReadExact(proj);
            if (last.y >= ABShaft.StoreyHeight || meetCell == cell || !cell.InBounds(map)
                || bands.InGutter(cell) || bands.BandOf(cell) != bands.BandOf(meetCell)
                || !ABBands.PassesThrough(map.terrainGrid.TerrainAt(above)))
            {
                return false; // no open-air crossing (a ceiling: TryCrossUp stops it, as CE would)
            }
            float tMeet = (ABShaft.StoreyHeight - last.y) / (exact.y - last.y);
            // ⚠ WHERE THE PATH ENTERS THE CELL, not where its corners lie (Fable #45 review F2):
            // on an oblique path the next cell is entered through a side edge while one of its
            // corners is still behind the meet point. Slab test on the cell's square.
            Vector2 a = new Vector2(last.x, last.z);
            Vector2 d = new Vector2(exact.x - last.x, exact.z - last.z);
            if (SegmentEntry(a, d, cell, out float tEnter))
            {
                if (tEnter + 0.0001f < tMeet)
                {
                    return false;
                }
            }
            else
            {
                // Never entered (CE also checks the cells next to the line): past the meet only
                // if the whole cell lies ahead of it along the path.
                Vector2 dn = d.normalized;
                Vector2 m2 = new Vector2(meet.x, meet.z);
                float near = float.MaxValue;
                foreach (Vector2 corner in new[] { new Vector2(cell.x, cell.z), new Vector2(cell.x + 1, cell.z), new Vector2(cell.x, cell.z + 1), new Vector2(cell.x + 1, cell.z + 1) })
                {
                    near = Mathf.Min(near, Vector2.Dot(corner - m2, dn));
                }
                if (near < 0f)
                {
                    return false;
                }
            }
            cellsPastUpCrossing++;
            return true;
        }

        /// <summary>Where the segment a + t*d (t in 0..1) first enters the unit square of
        /// <paramref name="cell"/>; false if it never does.</summary>
        internal static bool SegmentEntry(Vector2 a, Vector2 d, IntVec3 cell, out float tEnter)
        {
            float t0 = 0f, t1 = 1f;
            tEnter = 0f;
            if (!Slab(a.x, d.x, cell.x, cell.x + 1, ref t0, ref t1) || !Slab(a.y, d.y, cell.z, cell.z + 1, ref t0, ref t1))
            {
                return false;
            }
            tEnter = t0;
            return true;
        }

        private static bool Slab(float p, float dp, float lo, float hi, ref float t0, ref float t1)
        {
            if (Mathf.Abs(dp) < 1e-6f)
            {
                return p >= lo && p <= hi;
            }
            float ta = (lo - p) / dp, tb = (hi - p) / dp;
            if (ta > tb)
            {
                float x = ta; ta = tb; tb = x;
            }
            t0 = Mathf.Max(t0, ta);
            t1 = Mathf.Min(t1, tb);
            return t0 <= t1;
        }

        /// <summary>
        /// THE SHIELD CHECK OF A CROSSING TICK STOPS AT THE PLANE (Fable #45 review L2). CE's
        /// CheckIntercept runs first in CheckForCollisionBetween, in 2D, from LastPos to
        /// ExactPosition, in the band the round is leaving. On a crossing tick the stretch
        /// past the meet point is in the other band: a shield there in the band being left
        /// would stop a round already on the other side of the floor. So for a crossing tick
        /// the check is made against the meet point; the crossing's own sweep then checks the
        /// rest of the tick in the band entered (<see cref="Shift"/>). Returns the end of tick
        /// to restore, or null when the tick does not cross.
        /// </summary>
        internal static Vector3? ClipInterceptToCrossing(Thing proj)
        {
            Vector3 meet;
            if (UpCrossingThisTick(proj, out Map map, out ABBandMap bands, out meet, out IntVec3 cell, out IntVec3 above))
            {
                Vector3 last = (Vector3)fLastPos.GetValue(proj);
                if (last.y >= ABShaft.StoreyHeight || !ABBands.PassesThrough(map.terrainGrid.TerrainAt(above)))
                {
                    return null;
                }
            }
            else if (!DownCrossingThisTick(proj, out meet))
            {
                return null;
            }
            Vector3 exact = ReadExact(proj);
            fExact.SetValue(proj, meet);
            return exact;
        }

        internal static void RestoreIntercept(Thing proj, Vector3 exact, bool intercepted)
        {
            if (intercepted)
            {
                interceptsClipped++; // stopped before the plane; CE has set the intercept point
            }
            else
            {
                fExact.SetValue(proj, exact);
            }
        }

        private static readonly Type lerpedWorker = AccessTools.TypeByName("CombatExtended.LerpedTrajectoryWorker");
        private static readonly Type baseWorker = AccessTools.TypeByName("CombatExtended.BaseTrajectoryWorker");
        private static readonly MethodInfo lerpedPositionAtTick = lerpedWorker == null ? null
            : AccessTools.DeclaredMethod(lerpedWorker, "GetPositionAtTick");
        private static readonly MethodInfo exactToDraw = baseWorker == null ? null
            : AccessTools.Method(baseWorker, "ExactPosToDrawPos");
        private static readonly FieldInfo ticksToTruePosition = ABCECompat.ProjectileCE == null ? null
            : AccessTools.Field(ABCECompat.ProjectileCE, "ticksToTruePosition");

        internal static bool HasMortarDrawPosition => exactToDraw != null && ticksToTruePosition != null;

        internal static Vector3 MortarDrawPosition(Thing shell, Vector3 offset)
        {
            return (Vector3)exactToDraw.Invoke(pTrajectoryWorker.GetValue(shell), new object[]
            {
                ReadExact(shell) + offset, fFlightTicks.GetValue(shell), ticksToTruePosition.GetValue(shell),
                shell.def.Altitude
            });
        }

        /// <summary>A mortar shell's coming positions, one per tick, in its current floor's map
        /// coordinates. They end where a floor or roof stops the shell.</summary>
        internal static IEnumerable<Vector3> MortarPath(Thing shell, IEnumerable<Vector3> samples, int requestedTicks)
        {
            Map map = shell.Map;
            ABBandMap bands = ABBands.CompOf(map);
            int shellBand = bands.BandOf(shell.Position);
            int band = shellBand;
            Vector3 last = ReadExact(shell);
            foreach (Vector3 sample in FullPath(shell, samples, requestedTicks, shellBand * ABShaft.StoreyHeight))
            {
                if (band == bands.bandCount - 1 && last.y > ABShaft.StoreyHeight && sample.y <= ABShaft.StoreyHeight
                    && StopsUnderRoof(map, MeetPlane(last, sample, ABShaft.StoreyHeight).ToIntVec3()))
                    yield break;
                for (; band > 0; band--)
                {
                    float floor = (band - shellBand) * ABShaft.StoreyHeight;
                    if (sample.y > floor || sample.y >= last.y)
                        break;
                    IntVec3 cell = MeetPlane(last, sample, floor).ToIntVec3() + new IntVec3(0, 0, (band - shellBand) * bands.Slot);
                    if (!cell.InBounds(map) || ABMortarFlight.StopsOnFloor(map, bands, cell, band)
                        || StopsUnderRoof(map, bands.Translate(cell, band - 1)))
                        yield break;
                }
                yield return sample;
                last = sample;
            }
        }

        private static bool StopsUnderRoof(Map map, IntVec3 cell) =>
            cell.InBounds(map) && (cell.GetRoof(map)?.isThickRoof == true
                || cell.GetEdifice(map)?.def.Fillage == FillCategory.Full);

        private static IEnumerable<Vector3> FullPath(Thing shell, IEnumerable<Vector3> samples, int requestedTicks, float drop)
        {
            int count = 0;
            foreach (Vector3 sample in samples)
            {
                count++;
                yield return sample;
            }

            // CE ends lerped samples at the current floor. Carry the same path on to the lowest one.
            object worker = pTrajectoryWorker.GetValue(shell);
            if (count >= requestedTicks || drop <= 0f || lerpedPositionAtTick == null
                || worker.GetType() != lerpedWorker
                || !TryLerpedFlight(shell, (Vector2)fOrigin.GetValue(shell),
                    (float)fShotHeight.GetValue(shell) + drop, out float seconds, out _))
                yield break;

            int flightTicks = (int)fFlightTicks.GetValue(shell);
            int remaining = Mathf.Min(requestedTicks, Mathf.CeilToInt(seconds * 60f) - flightTicks);
            for (int i = count; i < remaining; i++)
                yield return (Vector3)lerpedPositionAtTick.Invoke(worker, new object[] { shell, flightTicks + i });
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
            else
            {
                // The round keeps a non-finite Destination and CE destroys it as out of bounds
                // on its next tick, with no impact: say so (the reload-loss investigation).
                destinationRepairsFailed++;
                Log.Warning(ABLog.Tag + " CE reload: could not rebuild the Destination of "
                    + proj.def?.defName + " " + proj.ThingID + " (origin " + origin
                    + ", shotHeight " + fShotHeight.GetValue(proj) + ", speed " + fShotSpeed.GetValue(proj)
                    + ", angle " + fShotAngle.GetValue(proj) + ", gravity " + fGravityPerWidth.GetValue(proj)
                    + "); it will be lost on its next tick");
            }
        }

        /// <summary>
        /// Move a round one band: <paramref name="dir"/> -1 = down, +1 = up.
        /// <paramref name="upperCell"/> is the open cell it passes, in the upper band;
        /// <paramref name="meet"/> is the point where its path met the floor plane this tick,
        /// in the band it is leaving.
        /// </summary>
        private static void Shift(Thing proj, Map map, ABBandMap bands, int dir, IntVec3 upperCell,
            Vector3 meet, bool sweepRemainder = true)
        {
            float dz = dir * bands.Slot;
            float dy = -dir * ABShaft.StoreyHeight;
            Vector3 exact = ReadExact(proj);
            Vector3 moved = new Vector3(exact.x, exact.y + dy, exact.z + dz);
            Vector3 entered = new Vector3(meet.x, meet.y + dy, meet.z + dz);
            Vector2 origin = (Vector2)fOrigin.GetValue(proj) + new Vector2(0f, dz);
            fOrigin.SetValue(proj, origin);
            fOriginIV3.SetValue(proj, (IntVec3)fOriginIV3.GetValue(proj) + new IntVec3(0, 0, (int)dz));
            fDestination.SetValue(proj, (Vector2)fDestination.GetValue(proj) + new Vector2(0f, dz));
            float shotHeight = (float)fShotHeight.GetValue(proj) + dy;
            fShotHeight.SetValue(proj, shotHeight);
            fPredicted.SetValue(proj, null);
            fLastShotLine?.SetValue(proj, -1);
            pExactPosition.SetValue(proj, moved); // also moves Position (and the thing grid)
            // ⚠ THE REST OF THIS TICK IS SWEPT IN THE NEW BAND. CheckForCollisionBetween already
            // ran this tick from LastPos to the end-of-tick point - in the band the round left.
            // The stretch from the floor plane to the end of the tick lies in the band it
            // entered and has not been checked there: a target, a wall or a shield inside it
            // would otherwise be flown through. So the segment restarts at the crossing point,
            // one band over, and CE's own sweep runs on the remainder now.
            fLastPos.SetValue(proj, entered);
            int flightTicks = (int)fFlightTicks.GetValue(proj);
            object worker = pTrajectoryWorker.GetValue(proj);
            if (lerpedWorker.IsInstanceOfType(worker))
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
                    if (!sweepRemainder || (int)fTicksToImpact.GetValue(proj) >= 0)
                    {
                        fTicksToImpact.SetValue(proj, Mathf.Max(1, Mathf.CeilToInt(starting) - flightTicks));
                    }
                }
            }
            else
            {
                // Velocity-integrated: keep velocity, extend the fuse that gates collisions.
                Vector3 vel = (Vector3)fVelocity.GetValue(proj);
                float g = (float)fGravityPerHeight.GetValue(proj) / 3600f;
                int left = (int)fTicksToImpact.GetValue(proj);
                // ⚠ ONLY A LIVE FUSE IS EXTENDED. A thrown round (ProjectileCE.Throw) never sets
                // ticksToImpact; it goes negative on the first tick and CE never sweeps it for
                // collisions. Raising it here would switch collisions on in mid-air.
                if (left >= 0 && g > 0f && moved.y > 0f)
                {
                    float t = (vel.y + Mathf.Sqrt(Mathf.Max(0f, vel.y * vel.y + 2f * g * moved.y))) / g;
                    left = Mathf.Max(left, Mathf.CeilToInt(t) + 2);
                    fTicksToImpact.SetValue(proj, Mathf.Max(left, 1));
                }
            }

            int upperBand = bands.BandOf(upperCell);
            Thing launcher = fLauncher?.GetValue(proj) as Thing;
            if (ABCombatRelay.Handles(proj))
            {
                // Chevrons for shots aimed across floors only; a same-floor lob or a fragment
                // that pops through the sky is drawn, not announced.
                ABCombatRelay.MarkCrossing(map, upperCell, upperBand, upperBand - 1, launcher);
            }
            if (ABV2Debug.LogCombat)
            {
                ABV2Debug.Combat("CE " + proj.def.defName + " crosses " + (dir < 0 ? "down" : "up")
                    + " at " + upperCell + " (band " + upperBand + "): " + exact.ToString("F2")
                    + " -> " + moved.ToString("F2") + ", shotHeight " + shotHeight.ToString("F2")
                    + ", ticksToImpact " + fTicksToImpact.GetValue(proj));
            }
            if (sweepRemainder && mCheckForCollisionBetween != null && (entered - moved).sqrMagnitude > 0.0001f)
            {
                swept++;
                try
                {
                    mCheckForCollisionBetween.Invoke(proj, null);
                }
                catch (Exception e)
                {
                    // CE's own collision code (or a mod's patch on it) threw: not the
                    // crossing's fault, so combat stays on.
                    sweepErrors++;
                    Exception inner = e is TargetInvocationException && e.InnerException != null ? e.InnerException : e;
                    Log.ErrorOnce(ABLog.Tag + " CE collision sweep after a crossing threw for "
                        + proj.def?.defName + ": " + inner, 0x5EE9 ^ (proj.def?.shortHash ?? 0));
                }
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
                ABCEFlight.ScribeMark(__instance);
                ABCEFlight.RepairAfterLoad(__instance);
            }
            catch (Exception e)
            {
                Log.WarningOnce(ABLog.Tag + " CE reload repair threw: " + e.Message, 762195933);
            }
        }
    }

    /// <summary>The rest of an up-crossing tick is swept in the band above: see
    /// <see cref="ABCEFlight.CellPastUpCrossing"/>.</summary>
    [HarmonyPatch]
    public static class Patch_CE_CheckCellForCollision_ABPastUpCrossing
    {
        private static MethodBase TargetMethod()
        {
            Type p = ABCECompat.ProjectileCE;
            return p == null ? null : AccessTools.DeclaredMethod(p, "CheckCellForCollision", new[] { typeof(IntVec3) });
        }

        private static bool Prepare()
        {
            ABCEFlight.Resolve();
            return TargetMethod() != null && ABCEFlight.Armed;
        }

        private static bool Prefix(Thing __instance, IntVec3 cell, ref bool __result)
        {
            try
            {
                if (ABCEFlight.CellPastUpCrossing(__instance, cell))
                {
                    __result = false;
                    return false;
                }
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " CE up-crossing cell check threw: " + e, 0x1F7A3);
            }
            return true;
        }
    }

    /// <summary>The shield check of a crossing tick stops at the plane: see
    /// <see cref="ABCEFlight.ClipInterceptToCrossing"/>.</summary>
    [HarmonyPatch]
    public static class Patch_CE_CheckIntercept_ABCrossingTick
    {
        private static MethodBase TargetMethod()
        {
            Type p = ABCECompat.ProjectileCE;
            return p == null ? null : AccessTools.GetDeclaredMethods(p).FirstOrDefault(m => m.Name == "CheckIntercept"
                && m.ReturnType == typeof(bool) && m.GetParameters().Length >= 2
                && m.GetParameters()[1].ParameterType == typeof(CompProjectileInterceptor));
        }

        private static bool Prepare()
        {
            ABCEFlight.Resolve();
            return TargetMethod() != null && ABCEFlight.Armed;
        }

        private static void Prefix(Thing __instance, out Vector3? __state)
        {
            __state = null;
            try
            {
                __state = ABCEFlight.ClipInterceptToCrossing(__instance);
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " CE crossing-tick shield clip threw: " + e, 0x1F7A4);
            }
        }

        private static void Postfix(Thing __instance, bool __result, Vector3? __state)
        {
            if (__state.HasValue)
            {
                ABCEFlight.RestoreIntercept(__instance, __state.Value, __result);
            }
        }

        private static Exception Finalizer(Exception __exception, Thing __instance, Vector3? __state)
        {
            if (__exception != null && __state.HasValue)
            {
                ABCEFlight.RestoreIntercept(__instance, __state.Value, false);
            }
            return __exception;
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
    /// own arc crosses the floor between them. Instant shots use a straight ray at the same
    /// height difference. Other overhead shots, instant no-line-of-sight shots and guided shots keep their
    /// map-coordinate aim (<see cref="ABCEFlight.FliesByMapCoordinates"/>).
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

        private static bool Prefix(Verb __instance, Vector3 __0, ref Vector3 __1, ref float __result)
        {
            try
            {
                Thing caster = __instance?.caster;
                if (caster == null || !caster.Spawned || !ABCombatV2.Enabled)
                {
                    return true;
                }
                LocalTargetInfo targ = __instance.CurrentTarget;
                // CE takes the height of the projected intercept sample directly.
                if (!targ.IsValid || ABCEPointDefense.UsesProjectedAim(__instance, targ.Thing))
                {
                    return true;
                }
                ABBandMap bands = ABBands.CompOf(caster.Map);
                if (bands == null || !bands.Banded || !targ.Cell.InBounds(caster.Map)
                    || bands.InGutter(targ.Cell))
                {
                    return true;
                }
                int casterBand = bands.BandOf(caster.Position);
                int targBand = bands.BandOf(targ.Cell);
                if (casterBand == targBand)
                {
                    return true;
                }
                ThingDef proj = pProjectile.GetValue(__instance) as ThingDef;
                if (proj?.projectile == null
                    || ABCEFlight.FliesByMapCoordinates(proj, __instance, __instance.verbProps)
                    || ABCEFlight.IsGuidedDef(proj) || ABCEFlight.HasHomingTrait(__instance))
                {
                    return true;
                }
                __1.y += (targBand - casterBand) * ABShaft.StoreyHeight;
                if ((bool)fIsInstant.GetValue(proj.projectile))
                {
                    __result = Mathf.Atan2(__1.y - __0.y, (__1 - __0).Yto0().magnitude);
                    return false;
                }
            }
            catch (Exception e)
            {
                ABGuard.Disable(ABGuard.Combat, e, "CE cross-floor aim height");
            }
            return true;
        }
    }
}

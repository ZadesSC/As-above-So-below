using System.Reflection.Emit;
using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// COMBAT EXTENDED, CROSS-LEVEL: firing through openings under CE's ballistics, plus the
    /// HIGH-GROUND MODEL the user specified - shooters above their target get suppression
    /// resistance and tighter aim; pawns below fire from above get suppressed harder.
    ///
    /// ⚠ WHY THE VANILLA BRIDGE DOES NOTHING UNDER CE. CE replaces the whole layer: verbs
    /// derive from Verb_LaunchProjectileCE with their OWN shot-line method
    /// (TryFindCEShootLineFromTo - virtual, never calls Verb.TryFindShootLineFromTo), their
    /// own accuracy model (ShiftVecReport, not ShotReport), and their own projectile
    /// (ProjectileCE : ThingWithComps - NOT Verse.Projectile - flying a simulated ballistic
    /// arc with real collision checks along its 2D path). Every §41 patch keys on the vanilla
    /// types, so under CE cross-level combat was simply inert: raw distance made every
    /// cross-band pair "out of range" and nobody ever fired.
    ///
    /// ⚠⚠ AND CE'S PROJECTILE MUST NEVER FLY THE RAW PATH. A vanilla projectile is a visual
    /// that impacts at a precomputed destination; a CE round COLLIDES with what it crosses.
    /// Launched raw across bands it would fly a Slot of gutter and foreign terrain,
    /// suppressing and hitting things on levels the shot never touched in fiction. So the
    /// same three-step shape as §41, at CE's seams:
    ///   1. LEGALITY at TryFindCEShootLineFromTo (permit via ABShaft, DENY the rest - the
    ///      §41c rule; CE's own code would otherwise decide on raw range),
    ///   2. AIM SPACE localized (ShiftVecReportFor's distance cell + ShiftTarget's aim
    ///      vector - CE's bearing and ballistic angle both come from these),
    ///   3. FLIGHT across floors (ABCEFlight): the round leaves from the real shooter on
    ///      CE's own arc, aimed at the target's real height, and moves one band where that
    ///      arc crosses a floor over open air - collisions, suppression and impact happen on
    ///      whichever level the round is on at the time. Shells and guided rounds keep the
    ///      map-coordinate remap at ProjectileCE.Launch, and instant ray casts keep the
    ///      launch-time remap to the solved crossing. The relay draws every cross-band round
    ///      from whichever band is viewed.
    ///
    /// ⚠ EVERY PATCH HERE IS REFLECTION-ONLY AND SHAPE-VALIDATED. No CE type appears in any
    /// signature (project law; also what lets this compile and load without CE installed).
    /// Each Prepare() checks the member exists AND its parameter shape matches before
    /// patching; a future CE rename degrades that one seam to vanilla behaviour and the
    /// combat report says which seam is missing, instead of a red error at startup.
    ///
    /// ⚠ THE HIGH-GROUND NUMBERS (user's spec, constants for now):
    ///   * Suppression is ONE SIGNED RULE: amount x1.5 when the shooter is ABOVE the victim,
    ///     x0.5 when BELOW. That yields both halves of the spec at once - upper pawns resist
    ///     fire from below, lower pawns crumble under plunging fire.
    ///   * Accuracy: shooting DOWN tightens sway and spread to 80%. No bonus shooting up.
    /// </summary>
    public static class ABCECompat
    {
        public const float SuppressionFromAboveMult = 1.5f;

        public const float SuppressionFromBelowMult = 0.5f;

        public const float HighGroundSwayMult = 0.8f;

        public const float HighGroundSpreadMult = 0.8f;

        private static bool resolved;

        private static Type tVerbCE;

        private static Type tProjectileCE;

        private static Type tShiftVecReport;

        internal static FieldInfo fCover;

        internal static FieldInfo fSmoke;

        internal static FieldInfo fSway;

        internal static FieldInfo fSpread;

        internal static FieldInfo fLauncher;

        internal static bool suppressionSeamFound;

        // Observe-only counters for `AB2: combat report`.
        public static int ceShotsSolved;

        public static int ceShotsDenied;

        public static int ceOriginsRemapped;

        public static int ceSuppressionScaled;

        public static int ceHighGroundShots;

        public static void ResetCounters()
        {
            ceShotsSolved = 0;
            ceShotsDenied = 0;
            ceOriginsRemapped = 0;
            ceSuppressionScaled = 0;
            ceHighGroundShots = 0;
            ceTurretOrdersLocalized = 0;
            ceFireArcsLocalized = 0;
            ceLeanSolves = 0;
            ceCoverEyeReads = 0;
            ceOpeningEmergences = 0;
            ceLaunchUnsolved = 0;
            ceRayCastsRemapped = 0;
            ceCeilingEntries = 0;
            ceCeilingPullbacks = 0;
            firingStanceAdjusted = 0;
            shotHeightFailures = 0;
        }

        public static string CounterReport()
        {
            if (!Active)
            {
                return "CE: not loaded";
            }

            return "CE: solved=" + ceShotsSolved + " denied=" + ceShotsDenied + " originsRemapped=" + ceOriginsRemapped + " suppressionScaled=" + ceSuppressionScaled + " highGroundShots=" + ceHighGroundShots + " turretOrders=" + ceTurretOrdersLocalized + " fireArcs=" + ceFireArcsLocalized + " leanSolves=" + ceLeanSolves + " coverEyeReads=" + ceCoverEyeReads + " openingEmergences=" + ceOpeningEmergences + " unsolvedLaunches=" + ceLaunchUnsolved + " rayCasts=" + ceRayCastsRemapped + " ceilingEntries=" + ceCeilingEntries + " ceilingPullbacks=" + ceCeilingPullbacks + " firingStanceAdjusted=" + firingStanceAdjusted + " shotHeightFailures=" + shotHeightFailures + (suppressionSeamFound ? "" : " | ⚠ suppression seam MISSING (CE renamed it)") + (coverSeamArmed ? "" : " | ⚠ cover walk NOT ARMED (cross-level cover stripped instead)") + (heightSeamArmed ? "" : " | ⚠ instant-shot height seam NOT ARMED") + ((tProjectilePropsCE == null || pGravityPerWidth != null) ? "" : " | ⚠ GravityPerWidth NOT FOUND (every remapped round treated as straight)") + ((mBoundsFor != null) ? "" : (boundsThrew ? " | ⚠ GetBoundsFor switched off after throwing (ceiling entries ignore the target's box)" : " | ⚠ GetBoundsFor NOT FOUND (ceiling entries ignore the target's box)")) + (launchSeamFound ? "" : " | ⚠ launch seam MISSING (rounds fly on the shooter's level)") + " | " + ABCEFlight.CounterReport();
        }

        public static bool Active
        {
            get
            {
                Resolve();
                return tVerbCE != null;
            }
        }

        internal static Type VerbCE { get { Resolve(); return tVerbCE; } }

        internal static Type ProjectileCE { get { Resolve(); return tProjectileCE; } }

        private static void Resolve()
        {
            if (resolved)
            {
                return;
            }

            resolved = true;
            tVerbCE = AccessTools.TypeByName("CombatExtended.Verb_LaunchProjectileCE");
            tProjectileCE = AccessTools.TypeByName("CombatExtended.ProjectileCE");
            tShiftVecReport = AccessTools.TypeByName("CombatExtended.ShiftVecReport");
            tTurretCE = AccessTools.TypeByName("CombatExtended.Building_TurretGunCE");
            tFireArcCE = AccessTools.TypeByName("CombatExtended.CompFireArc");
            tProjectilePropsCE = AccessTools.TypeByName("CombatExtended.ProjectilePropertiesCE");
            Type type = AccessTools.TypeByName("CombatExtended.CE_Utility");
            if (type != null)
            {
                mBoundsFor = AccessTools.Method(type, "GetBoundsFor", new Type[1] { typeof(Thing) });
                if (mBoundsFor != null && (!mBoundsFor.IsStatic || mBoundsFor.ReturnType != typeof(Bounds)))
                {
                    mBoundsFor = null;
                }
            }

            if (tShiftVecReport != null)
            {
                fCover = AccessTools.Field(tShiftVecReport, "cover");
                fSmoke = AccessTools.Field(tShiftVecReport, "smokeDensity");
                fSway = AccessTools.Field(tShiftVecReport, "swayDegrees");
                fSpread = AccessTools.Field(tShiftVecReport, "spreadDegrees");
                fShotDist = Typed(AccessTools.Field(tShiftVecReport, "shotDist"), typeof(float));
            }

            if (tProjectileCE != null)
            {
                fLauncher = AccessTools.Field(tProjectileCE, "launcher");
                fIntendedTarget = Typed(AccessTools.Field(tProjectileCE, "intendedTarget"), typeof(LocalTargetInfo));
                fIntendedTargetHeight = Typed(AccessTools.Field(tProjectileCE, "intendedTargetHeight"), typeof(float));
                fMinCollision = Typed(AccessTools.Field(tProjectileCE, "minCollisionDistance"), typeof(float));
                fIgnoreRoof = Typed(AccessTools.Field(tProjectileCE, "ignoreRoof"), typeof(bool));
                fShotAngle = Typed(AccessTools.Field(tProjectileCE, "shotAngle"), typeof(float));
                fShotRotation = Typed(AccessTools.Field(tProjectileCE, "shotRotation"), typeof(float));
                fShotHeight = Typed(AccessTools.Field(tProjectileCE, "shotHeight"), typeof(float));
                fShotSpeed = Typed(AccessTools.Field(tProjectileCE, "shotSpeed"), typeof(float));
                fRoundGravity = Typed(AccessTools.Field(tProjectileCE, "GravityPerWidth"), typeof(float));
            }

            if (tProjectilePropsCE != null)
            {
                pGravityPerWidth = AccessTools.Property(tProjectilePropsCE, "GravityPerWidth");
                if (pGravityPerWidth != null && pGravityPerWidth.PropertyType != typeof(float))
                {
                    pGravityPerWidth = null;
                }
            }
        }

        /// <summary>Signed suppression scale for a victim at <paramref name="victimBand"/>
        /// taking fire whose true shooter stands at <paramref name="shooterBand"/>.</summary>
        internal static float SuppressionScale(int shooterBand, int victimBand)
        {
            if (shooterBand > victimBand)
            {
                return SuppressionFromAboveMult;
            }
            if (shooterBand < victimBand)
            {
                return SuppressionFromBelowMult;
            }
            return 1f;
        }
        private static bool TryCeilingEntry(LocalTargetInfo intended, Map map, bool straight, float g, float shotSpeed, float angleIn, Vector2 dir, float targetHeight, ref Remap r, ref Vector2 aimThere, ref Vector2 newOrigin, out float angle)
        {
            angle = 0f;
            Vector2 vector = aimThere;
            Vector2 vector2 = newOrigin;
            bool pulledBack = false;
            float num = Mathf.Max(2f, targetHeight + 0.25f);
            float num2 = num - targetHeight;
            if ((vector - vector2).magnitude < 0.5f)
            {
                vector2 = vector - dir * 0.5f;
                pulledBack = true;
            }

            Vector2 normalized = (vector - vector2).normalized;
            bool flag = TryTargetBounds(intended, map, out var box);
            if (flag)
            {
                Bounds bounds = box;
                bounds.Expand(0.1f);
                for (int i = 0; i < 40; i++)
                {
                    if (!bounds.Contains(new Vector3(vector2.x, num, vector2.y)))
                    {
                        break;
                    }

                    vector2 -= normalized * 0.25f;
                    pulledBack = true;
                }
            }

            float num3 = (flag ? (Mathf.Abs(normalized.x) * box.extents.x + Mathf.Abs(normalized.y) * box.extents.z) : 0f);
            if (flag && (vector - vector2).magnitude < num3 + 0.1f)
            {
                vector2 = vector - normalized * (num3 + 0.1f);
                pulledBack = true;
            }

            float magnitude = (vector - vector2).magnitude;
            float num4 = HeightAt(straight, g, shotSpeed, r.oldHeight, angleIn, r.oldDist) - targetHeight;
            float num5 = 6f * Mathf.Max(1f, magnitude);
            if (flag)
            {
                float num6 = box.max.y - targetHeight;
                if (num6 > 0f && num6 < num2 * 0.95f)
                {
                    num5 = Mathf.Max(num5, (magnitude * num6 + num2 * num3) / (num2 - num6) + 0.25f);
                }
            }

            float value;
            if (num4 >= num2 * 0.95f)
            {
                value = num5;
            }
            else
            {
                value = ((!(num4 >= 0f)) ? ((magnitude * num4 - num2 * num3) / (num2 - num4)) : ((magnitude * num4 + num2 * num3) / (num2 - num4)));
            }

            value = Mathf.Clamp(value, 0f - (magnitude - 0.1f), num5);
            if (float.IsNaN(value) || float.IsInfinity(value))
            {
                return false;
            }

            vector += normalized * value;
            if (!TryBallisticAngle(straight, g, shotSpeed, (vector - vector2).magnitude, 0f - num2, out angle))
            {
                return false;
            }

            aimThere = vector;
            newOrigin = vector2;
            r.newHeight = num;
            r.alongBearing = value;
            r.pulledBack = pulledBack;
            r.runToTarget = magnitude;
            return true;
        }

        internal static bool TryRemap(Thing proj, Map map, ABBandMap bands, ref Vector2 origin, ref float shotAngle, ref float shotRotation, ref float shotHeight, float shotSpeed, bool instant, Verb verb, VerbProperties props, out Remap r)
        {
            r = default;
            if (fIntendedTarget == null)
            {
                return false;
            }

            // The round's spawn cell is the cell the cast solved from (CE spawns at
            // resultingLine.Source before Launch/RayCast); the origin vector is the caster's
            // centre plus barrel offset, which for a 2x2 turret is another cell.
            IntVec3 originCell = new IntVec3(Mathf.FloorToInt(origin.x), 0, Mathf.FloorToInt(origin.y));
            IntVec3 c = ABCombatV2.LaunchRoot(map, bands, proj.Spawned ? proj.Position : IntVec3.Invalid, originCell);
            if (!c.IsValid)
            {
                return false;
            }

            LocalTargetInfo intended = (LocalTargetInfo)fIntendedTarget.GetValue(proj);
            if (!intended.IsValid || !intended.Cell.InBounds(map))
            {
                return false;
            }

            int num = bands.BandOf(c);
            int num2 = bands.BandOf(intended.Cell);
            if (num == num2 || bands.InGutter(intended.Cell))
            {
                return false;
            }

            r.bandFrom = num;
            r.bandTo = num2;
            float num3 = (num2 - num) * bands.Slot;
            // ⚠ SOLVED HERE, FOR THIS ROUND (issue #11). The crossing used to be read from
            // a shared slot that any same-tick probe could overwrite.
            ABShotSolution sol;
            if (ABCombatV2.LaunchIsOverhead(proj.def, verb, props))
            {
                // Shells, and any verb the cast judged overhead fire, use map coordinates:
                // their own column on the target's level.
                sol = default(ABShotSolution);
                sol.valid = true;
                sol.overhead = true;
                sol.opening = IntVec3.Invalid;
                sol.entry = IntVec3.Invalid;
                sol.rootBand = num;
                sol.targetBand = num2;
                sol.bandDelta = num2 - num;
                r.solved = true;
            }
            else
            {
                r.solved = ABCombatV2.TryCastingLine(verb, out ShootLine line, out sol)
                    && line.Source == c && intended == verb.CurrentTarget;
                if (!r.solved)
                {
                    ABCombatV2.ShotHeights(verb, intended, out float rootHeight, out float targetHeight);
                    r.solved = ABCombatV2.TrySolveForLaunch(map, bands, c, originCell, intended,
                        props != null && props.mustCastOnOpenGround,
                        (verb?.caster ?? fLauncher?.GetValue(proj) as Thing) is Pawn,
                        rootHeight, targetHeight, out sol);
                }
            }
            if (!r.solved)
            {
                // ⚠ AN UNSOLVED ROUND IS NOT REMAPPED. Only overhead fire and instant ray
                // casts come through here now; everything else flies for real (ABCEFlight). It
                // used to be moved into the target's band at the shooter's column, through
                // whatever floor was there. It now flies on its own level.
                ceLaunchUnsolved++;
                if (ABV2Debug.LogCombat)
                {
                    ABV2Debug.Combat("CE " + proj.def?.defName + " from " + c + " (band " + num
                        + ") has no crossing to " + intended.Cell + " (band " + num2
                        + "); flies on its own level");
                }
                return false;
            }
            r.sol = sol;
            Vector3 vector = ((intended.HasThing && intended.Thing.Spawned && intended.Thing.Map == map) ? intended.Thing.TrueCenter() : intended.Cell.ToVector3Shifted());
            Vector2 vector2 = new Vector2(vector.x, vector.z - num3);
            r.oldDist = Mathf.Max(0.5f, (vector2 - origin).magnitude);
            Vector2 aimThere = origin + FlightDir(shotRotation) * r.oldDist + new Vector2(0f, num3);
            r.viaOpening = r.solved && !sol.overhead && sol.opening.IsValid;
            Vector2 newOrigin;
            if (r.viaOpening)
            {
                newOrigin = sol.entryPoint;
            }
            else
            {
                newOrigin = new Vector2(origin.x, origin.y + num3);
            }

            r.oldHeight = shotHeight;
            r.newHeight = shotHeight;
            float num4 = ((fRoundGravity != null) ? ((float)fRoundGravity.GetValue(proj)) : 0f);
            if (num4 <= 0f && pGravityPerWidth != null && proj.def?.projectile != null && tProjectilePropsCE != null && tProjectilePropsCE.IsInstanceOfType(proj.def.projectile))
            {
                num4 = (float)pGravityPerWidth.GetValue(proj.def.projectile, null);
            }

            bool flag = instant || num4 <= 0f;
            float num5 = ((fIntendedTargetHeight != null) ? ((float)fIntendedTargetHeight.GetValue(proj)) : 0f);
            float angle = 0f;
            if (r.viaOpening && num2 < num)
            {
                r.fromCeiling = TryCeilingEntry(intended, map, flag, num4, shotSpeed, shotAngle, FlightDir(shotRotation), num5, ref r, ref aimThere, ref newOrigin, out angle);
            }

            r.newDist = (aimThere - newOrigin).magnitude;
            if (r.viaOpening && r.newDist > 0.05f)
            {
                shotRotation = RotationOf(aimThere - newOrigin);
                float dh = num5 - r.oldHeight;
                float angle2;
                float angle3;
                if (r.fromCeiling)
                {
                    shotAngle = angle;
                }
                else if (TryBallisticAngle(flag, num4, shotSpeed, r.oldDist, dh, out angle2) && TryBallisticAngle(flag, num4, shotSpeed, r.newDist, dh, out angle3))
                {
                    shotAngle += angle3 - angle2;
                }
            }

            if (r.fromCeiling)
            {
                shotHeight = r.newHeight;
                ceCeilingEntries++;
                if (r.pulledBack)
                {
                    ceCeilingPullbacks++;
                }
            }

            origin = newOrigin;
            return true;
        }

        internal static float HeightAt(bool straight, float g, float speed, float h0, float angle, float x)
        {
            float num = h0 + x * Mathf.Tan(angle);
            if (!straight)
            {
                float num2 = speed * Mathf.Cos(angle);
                if (num2 > 0.001f)
                {
                    num -= g * x * x / (2f * num2 * num2);
                }
            }

            return num;
        }

        internal static bool TryTargetBounds(LocalTargetInfo t, Map map, out Bounds box)
        {
            box = default;
            if (mBoundsFor == null || !t.HasThing || t.Thing == null || !t.Thing.Spawned || t.Thing.Map != map)
            {
                return false;
            }

            try
            {
                box = (Bounds)mBoundsFor.Invoke(null, new object[1] { t.Thing });
            }
            catch (Exception ex)
            {
                mBoundsFor = null;
                boundsThrew = true;
                ABLog.Dev("CE bridge: GetBoundsFor threw (" + (ex.InnerException ?? ex).GetType().Name + "), ceiling entries continue without the target's collision box.");
                return false;
            }

            return box.size.sqrMagnitude > 0f;
        }

        private static PropertyInfo pShotHeight;

        private static ConstructorInfo cCollisionVertical;

        private static PropertyInfo pCvMax;

        private static FieldInfo fCvHeightRange;

        private static bool heightsResolved;

        /// <summary>
        /// The heights a CE verb's round really flies between: the verb's ShotHeight (CE's
        /// CollisionVertical(caster).shotHeight - 0.46 for a drafted, crouching human) and the
        /// height CE's GetTargetHeight aims at on the target: for a pawn the average of its
        /// bottom (0.45) and middle (0.85) body regions, i.e. 0.65 of its height; for any other
        /// thing the middle of its height range; for a bare cell, the ground.
        /// CE can adjust the actual point for cover and body-region selection at cast time.
        /// </summary>
        internal static bool TryShotHeights(Verb verb, LocalTargetInfo targ, ref float rootHeight, ref float targetHeight,
            bool nominalStandingTarget = false, IntVec3? rootCell = null)
        {
            if (!heightsResolved)
            {
                heightsResolved = true;
                Type cv = AccessTools.TypeByName("CombatExtended.CollisionVertical");
                Type util = AccessTools.TypeByName("CombatExtended.CE_Utility");
                pShotHeight = VerbCE == null ? null : AccessTools.Property(VerbCE, "ShotHeight");
                cCollisionVertical = cv == null ? null : AccessTools.Constructor(cv, new[] { typeof(Thing) });
                pCvMax = cv == null ? null : AccessTools.Property(cv, "Max");
                fCvHeightRange = cv == null ? null : AccessTools.Field(cv, "heightRange");
                mIsCrouching = util == null ? null : AccessTools.Method(util, "IsCrouching", new[] { typeof(Pawn) });
                mBodyFactors = util == null ? null : AccessTools.Method(util, "GetCollisionBodyFactors", new[] { typeof(Pawn) });
                if (pShotHeight != null && pShotHeight.PropertyType != typeof(float)) pShotHeight = null;
                if (fCvHeightRange != null && fCvHeightRange.FieldType != typeof(FloatRange)) fCvHeightRange = null;
                if (mIsCrouching != null && mIsCrouching.ReturnType != typeof(bool)) mIsCrouching = null;
                if (mBodyFactors != null && mBodyFactors.ReturnType != typeof(Vector2)) mBodyFactors = null;
            }
            if (pShotHeight == null || cCollisionVertical == null || pCvMax == null || verb?.caster == null)
            {
                return false;
            }
            try
            {
                // ⚠ Locals first: a throw part-way must not leave a CE root height paired
                // with the default target height.
                float root = FiringShotHeight(verb, rootCell ?? IntVec3.Invalid);
                float target;
                Thing t = targ.Thing;
                if (t == null)
                {
                    // A real ground-target cast aims at the ground. The range ring asks
                    // for a nominal standing pawn in the cell, so that the ring and a click
                    // on a pawn standing there agree.
                    target = nominalStandingTarget ? NominalStandingAim : 0f;
                }
                else
                {
                    object cv = cCollisionVertical.Invoke(new object[] { t });
                    if (t is Pawn)
                    {
                        target = (float)pCvMax.GetValue(cv) * 0.65f;
                    }
                    else
                    {
                        target = fCvHeightRange != null ? ((FloatRange)fCvHeightRange.GetValue(cv)).Average : (float)pCvMax.GetValue(cv) * 0.5f;
                    }
                }
                rootHeight = root;
                targetHeight = target;
                return true;
            }
            catch (Exception e)
            {
                shotHeightFailures++;
                Exception inner = e is TargetInvocationException && e.InnerException != null ? e.InnerException : e;
                Log.WarningOnce(ABLog.Tag + " CE shot heights failed for " + verb.caster + " -> " + targ
                    + "; legality falls back to body height: " + inner.Message, 0x5A07E1);
                return false;
            }
        }

        /// <summary>Where a standing humanlike's CE aim point is: 0.65 of its height (the
        /// average of its bottom and middle body regions), for a 1.0-high Humanoid.</summary>
        internal const float NominalStandingAim = 0.65f;

        private static MethodInfo mIsCrouching;

        private static MethodInfo mBodyFactors;

        public static int shotHeightFailures;

        public static int firingStanceAdjusted;

        /// <summary>
        /// THE HEIGHT THE CASTER WILL FIRE FROM, not the one it has now (Fable #42 re-review
        /// M1). CE's ShotHeight is CollisionVertical(caster).shotHeight, and CE crouches a
        /// humanlike only while its current job is a crouch job (AttackStatic, Wait_Combat,
        /// ManTurret, ...). A pawn asked while walking or between jobs reports its standing
        /// height (0.85 for a human) but fires from AttackStatic, crouched (0.46). So a
        /// humanlike that is not crouching now gets CE's own crouched formula: its height
        /// lowered to max(0.45 of it, the tallest partial cover beside it) + 0.01 + 0.15 of
        /// it (CollisionVertical.CalculateHeightRange); everything else in that formula is the
        /// same both ways and cancels. A hunter fires from its hunt job, standing, so it keeps
        /// what it has.
        /// </summary>
        private static float FiringShotHeight(Verb verb, IntVec3 root)
        {
            float now = (float)pShotHeight.GetValue(verb);
            if (!(verb.caster is Pawn pawn) || mIsCrouching == null || mBodyFactors == null
                || !pawn.RaceProps.Humanlike || pawn.Downed || !pawn.Spawned
                || pawn.CurJobDef == JobDefOf.Hunt)
            {
                return now;
            }
            bool crouching = (bool)mIsCrouching.Invoke(null, new object[] { pawn });
            // ⚠ THE COVER BESIDE THE CELL BEING ASKED ABOUT (Fable #45 review L4): the cast
            // position finder asks about cells the pawn is not standing on, and sandbags beside
            // that cell, not beside this one, decide how low it crouches there.
            IntVec3 at = root.IsValid && root.InBounds(pawn.Map) ? root : pawn.Position;
            if (crouching && at == pawn.Position)
            {
                return now;
            }
            float h = ((Vector2)mBodyFactors.Invoke(null, new object[] { pawn })).y;
            float flying = pawn.Flying ? 1f : 0f;
            float standing = crouching ? now + (h - Crouched(pawn, pawn.Position, h, flying)) : now;
            float result = standing - (h - Crouched(pawn, at, h, flying));
            if (Mathf.Abs(result - now) > 0.0001f)
            {
                firingStanceAdjusted++;
            }
            return result;
        }

        /// <summary>CE's crouched height for a pawn of height <paramref name="h"/> at
        /// <paramref name="cell"/> (CollisionVertical.CalculateHeightRange): max(0.45 of it, the
        /// tallest partial cover beside the cell) + 0.01 + 0.15 of it, at most its height.</summary>
        private static float Crouched(Pawn pawn, IntVec3 cell, float h, float flying)
        {
            float crouch = 0.45f * h;
            Map map = pawn.Map;
            foreach (IntVec3 c in GenAdjFast.AdjacentCells8Way(cell))
            {
                if (!c.InBounds(map))
                {
                    continue;
                }
                Thing cover = c.GetCover(map);
                if (cover != null && cover != pawn && cover.def.Fillage == FillCategory.Partial && cover.def.category != ThingCategory.Plant)
                {
                    float top = (float)pCvMax.GetValue(cCollisionVertical.Invoke(new object[] { cover })) - flying;
                    if (top > crouch)
                    {
                        crouch = top;
                    }
                }
            }
            return Mathf.Min(h, crouch + 0.01f + h * 0.14999998f);
        }

        internal static float MinCollisionFor(float targetDistance)
        {
            return (targetDistance <= 7.5f) ? Mathf.Min(1.5f, targetDistance * 0.75f) : (targetDistance * 0.2f);
        }

        internal static bool TryBallisticAngle(bool instant, float gravityPerWidth, float speed, float dist, float dh, out float angle)
        {
            angle = 0f;
            if (dist < 0.01f)
            {
                return false;
            }

            if (instant)
            {
                angle = Mathf.Atan2(dh, dist);
                return true;
            }

            if (gravityPerWidth <= 0f || speed <= 0f)
            {
                return false;
            }

            float num = speed * speed;
            float num2 = num * num - gravityPerWidth * (gravityPerWidth * dist * dist + 2f * dh * num);
            if (num2 < 0f || float.IsNaN(num2))
            {
                return false;
            }

            angle = Mathf.Atan((num - Mathf.Sqrt(num2)) / (gravityPerWidth * dist));
            return !float.IsNaN(angle);
        }

        internal static float RotationOf(Vector2 d)
        {
            return (-90f + 57.29578f * Mathf.Atan2(d.y, d.x)) % 360f;
        }

        internal static Vector2 FlightDir(float rotationDeg)
        {
            float f = (rotationDeg + 90f) * (Mathf.PI / 180f);
            return new Vector2(Mathf.Cos(f), Mathf.Sin(f));
        }

        internal static List<CodeInstruction> RewritePositionReads(IEnumerable<CodeInstruction> input, string where, int expected, string eyeName, int warnKey, out int swapped)
        {
            MethodInfo methodInfo = AccessTools.PropertyGetter(typeof(Thing), "Position");
            MethodInfo methodInfo2 = AccessTools.Method(typeof(ABCECompat), eyeName);
            List<CodeInstruction> list = new List<CodeInstruction>(input);
            swapped = 0;
            if (methodInfo == null || methodInfo2 == null)
            {
                return list;
            }

            for (int i = 0; i < list.Count; i++)
            {
                if ((list[i].opcode == OpCodes.Callvirt || list[i].opcode == OpCodes.Call) && list[i].operand as MethodInfo == methodInfo)
                {
                    list[i].opcode = OpCodes.Call;
                    list[i].operand = methodInfo2;
                    swapped++;
                }
            }

            if (swapped != expected)
            {
                Log.WarningOnce("[As above, So below] Combat Extended bridge redirected " + swapped + " of " + expected + " position reads in " + where + ((swapped == 0) ? "; cover across levels falls back to none." : "; CE's method changed shape, so check cover across levels."), warnKey);
            }
            else
            {
                ABLog.Dev("CE bridge redirected " + swapped + " of " + expected + " expected position reads in " + where + ".");
            }

            return list;
        }

        public static IntVec3 HeightEye(Thing t)
        {
            if (eyeCaster != null && t == eyeCaster)
            {
                ceCoverEyeReads++;
                return eyeColumn;
            }

            return t.Position;
        }

        public static IntVec3 CoverEye(Thing t)
        {
            if (eyeCaster != null && t == eyeCaster)
            {
                ceCoverEyeReads++;
                return eyeCell;
            }

            return t.Position;
        }

        internal static void CloseEye(EyeScope scope)
        {
            eyeCaster = scope.prevCaster;
            eyeCell = scope.prevCell;
            eyeColumn = scope.prevColumn;
        }

        internal static EyeScope OpenEye(Verb verb, LocalTargetInfo target)
        {
            EyeScope result = new EyeScope
            {
                prevCaster = eyeCaster,
                prevCell = eyeCell,
                prevColumn = eyeColumn
            };
            eyeCaster = null;
            try
            {
                Thing thing = verb?.caster;
                if (thing == null || !thing.Spawned || !target.IsValid || !ABCombatV2.Enabled)
                {
                    return result;
                }

                Map map = thing.Map;
                ABBandMap aBBandMap = ABBands.CompOf(map);
                if (aBBandMap == null || !aBBandMap.Banded || !target.Cell.InBounds(map))
                {
                    return result;
                }

                int num = aBBandMap.BandOf(thing.Position);
                int num2 = aBBandMap.BandOf(target.Cell);
                if (num == num2)
                {
                    return result;
                }

                result.relation = ((num > num2) ? 1 : (-1));
                if (!coverSeamArmed && !heightSeamArmed)
                {
                    return result;
                }

                if (!ABCombatV2.TrySolve(verb, thing.Position, target, out var sol, out var source, out var _))
                {
                    return result;
                }

                IntVec3 intVec = ((sol.overhead || !sol.entry.IsValid) ? aBBandMap.Translate(source, num2) : sol.entry);
                if (!intVec.InBounds(map))
                {
                    return result;
                }

                IntVec3 intVec2 = aBBandMap.Translate(thing.Position, num2);
                eyeCaster = thing;
                eyeCell = intVec;
                eyeColumn = (intVec2.InBounds(map) ? intVec2 : intVec);
                result.armed = true;
            }
            catch (Exception e)
            {
                eyeCaster = null;
                ABGuard.Disable(ABGuard.Combat, e, "CE cross-level cover eye");
            }

            return result;
        }

        internal static List<CodeInstruction> RewriteCellSubtraction(IEnumerable<CodeInstruction> input, string where, int expected)
        {
            MethodInfo methodInfo = AccessTools.Method(typeof(IntVec3), "op_Subtraction", new Type[2] { typeof(IntVec3), typeof(IntVec3) });
            MethodInfo methodInfo2 = AccessTools.Method(typeof(ABCECompat), "BandLocalDelta");
            List<CodeInstruction> list = new List<CodeInstruction>(input);
            if (methodInfo == null || methodInfo2 == null)
            {
                return list;
            }

            int num = 0;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].opcode == OpCodes.Call && list[i].operand as MethodInfo == methodInfo)
                {
                    list[i].operand = methodInfo2;
                    num++;
                }
            }

            if (num == 0)
            {
                Log.WarningOnce("[As above, So below] Combat Extended bridge found no cell subtraction to correct in " + where + "; cross-level turret orders may be refused as out of range.", 2822352);
            }
            else
            {
                ABLog.Dev("CE bridge rewrote " + num + " of " + expected + " expected cell subtractions in " + where + ".");
            }

            return list;
        }

        public static IntVec3 BandLocalDelta(IntVec3 a, IntVec3 b)
        {
            Map map = orderScopeMap;
            if (map == null)
            {
                return a - b;
            }

            try
            {
                ABBandMap aBBandMap = ABBands.CompOf(map);
                if (aBBandMap == null || !aBBandMap.Banded)
                {
                    return a - b;
                }

                int num = aBBandMap.BandOf(b);
                if (aBBandMap.BandOf(a) == num)
                {
                    return a - b;
                }

                ceTurretOrdersLocalized++;
                return aBBandMap.Translate(a, num) - b;
            }
            catch (Exception e)
            {
                orderScopeMap = null;
                ABGuard.Disable(ABGuard.Combat, e, "CE turret band-local range");
                return a - b;
            }
        }

        internal static void PopOrderScope()
        {
            if (orderDepth != 0 && --orderDepth == 0)
            {
                orderScopeMap = null;
            }
        }

        internal static void PushOrderScope(Map map)
        {
            if (orderDepth++ <= 0)
            {
                orderScopeMap = (ABBands.Banded(map) ? map : null);
            }
        }

        private static FieldInfo Typed(FieldInfo f, Type expected)
        {
            return (f != null && f.FieldType == expected) ? f : null;
        }

        internal static Type FireArcCE
        {
            get
            {
                Resolve();
                return tFireArcCE;
            }
        }

        internal static Type TurretCE
        {
            get
            {
                Resolve();
                return tTurretCE;
            }
        }


        internal const float MinCeilingRun = 0.5f;

        internal const float CeilingHeight = 2f;

        internal static FieldInfo fRoundGravity;

        internal static bool boundsThrew;

        internal static MethodInfo mBoundsFor;

        internal const float MaxCeilingMiss = 6f;

        private static IntVec3 eyeColumn;

        private static IntVec3 eyeCell;

        private static Thing eyeCaster;

        private static int orderDepth;

        private static Map orderScopeMap;

        private static Type tFireArcCE;

        private static Type tTurretCE;

        public static int ceCeilingPullbacks;

        public static int ceCeilingEntries;


        public static int ceRayCastsRemapped;

        public static int ceLaunchUnsolved;

        public static int ceOpeningEmergences;

        public static int ceCoverEyeReads;

        public static int ceLeanSolves;

        public static int ceFireArcsLocalized;

        public static int ceTurretOrdersLocalized;

        internal static bool launchSeamFound;

        internal static bool heightSeamArmed;

        internal static bool coverSeamArmed;

        private static Type tProjectilePropsCE;


        internal static PropertyInfo pGravityPerWidth;

        internal static FieldInfo fShotSpeed;

        internal static FieldInfo fShotHeight;

        internal static FieldInfo fShotRotation;

        internal static FieldInfo fShotAngle;

        internal static FieldInfo fIgnoreRoof;

        internal static FieldInfo fMinCollision;

        internal static FieldInfo fIntendedTargetHeight;

        internal static FieldInfo fIntendedTarget;

        internal static FieldInfo fShotDist;

        public struct Remap
        {
            public bool viaOpening;
            public bool solved;
            public float oldDist;
            public float newDist;
            public int bandFrom;
            public int bandTo;
            public ABShotSolution sol;
            public bool fromCeiling;
            public bool pulledBack;
            public float oldHeight;
            public float newHeight;
            public float alongBearing;
            public float runToTarget;
        }

        public struct EyeScope
        {
            public Thing prevCaster;
            public IntVec3 prevCell;
            public IntVec3 prevColumn;
            public int relation;
            public bool armed;
        }

    }

    /// <summary>
    /// SEAM 1: shot legality. Same permit/deny logic as the vanilla bridge, at CE's own
    /// chokepoint. CE's CanHitTargetFrom (player targeting + AI) and TryCastShot both call
    /// this, so one prefix gates everything - and the DENY branch matters just as much as
    /// under vanilla, because CE's fallthrough also decides on raw distance (§41c).
    /// </summary>
    [HarmonyPatch]
    public static class Patch_CE_ShootLine_ABCrossBand
    {
        private static MethodBase TargetMethod()
        {
            Type t = ABCECompat.VerbCE;
            if (t == null)
            {
                return null;
            }
            // The 4-arg overload (root, targ, out line, out targetPos) is the real body;
            // the 3-arg one forwards to it.
            foreach (MethodInfo m in t.GetMethods(AccessTools.all))
            {
                if (m.Name == "TryFindCEShootLineFromTo" && m.GetParameters().Length == 4)
                {
                    return m;
                }
            }
            return null;
        }

        private static bool Prepare()
        {
            return TargetMethod() != null;
        }

        private static bool Prefix(Verb __instance, IntVec3 root, LocalTargetInfo targ, ref ShootLine resultingLine, ref Vector3 targetPos, ref bool __result)
        {
            try
            {
                if (!ABBands.Banded(__instance?.caster?.Map))
                {
                    return true;
                }

                if (ABCombatV2.TrySolve(__instance, root, targ, out var sol, out var source, out var dest))
                {
                    targetPos = sol.overhead
                        ? (targ.HasThing ? targ.Thing.TrueCenter() : targ.Cell.ToVector3Shifted())
                        : new Vector3(sol.aim.x, 0f, sol.aim.y);
                    resultingLine = new ShootLine(source, dest);
                    ABCombatV2.CaptureCastingLine(__instance, root, targ, resultingLine, sol);
                    ABCECompat.ceShotsSolved++;
                    if ((source != root && __instance.caster is Pawn) || (dest != targ.Cell && targ.Thing is Pawn))
                    {
                        ABCECompat.ceLeanSolves++;
                    }

                    if (ABV2Debug.LogCombat)
                    {
                        string[] array = new string[9]
                        {
                            "CE shootline OK ",
                            __instance.caster.LabelShortCap,
                            " ",
                            null,
                            null,
                            null,
                            null,
                            null,
                            null
                        };
                        IntVec3 intVec = root;
                        array[3] = intVec.ToString();
                        array[4] = " -> ";
                        array[5] = targ.Cell.ToString();
                        array[6] = " from ";
                        intVec = source;
                        array[7] = intVec.ToString();
                        string text;
                        if (!sol.overhead)
                        {
                            intVec = sol.opening;
                            text = " via " + intVec.ToString();
                        }
                        else
                        {
                            text = " (overhead)";
                        }

                        array[8] = text;
                        ABV2Debug.Combat(string.Concat(array));
                    }

                    __result = true;
                    return false;
                }

                if (ABCombatV2.OwnsPair(__instance, root, targ))
                {
                    resultingLine = new ShootLine(root, targ.Cell);
                    targetPos = targ.Cell.ToVector3Shifted();
                    __result = false;
                    ABCECompat.ceShotsDenied++;
                    return false;
                }
            }
            catch (Exception e)
            {
                ABGuard.Disable(ABGuard.Combat, e, "CE cross-band shoot line");
            }

            return true;
        }
    }

    /// <summary>
    /// SEAM 2a: the accuracy report. CE computes shotDist from the raw cell (a Slot across
    /// bands - every accuracy factor then reads a 128-cell shot) and walks cover/smoke along
    /// the raw line through the gutter. Localize the cell going in; going out, strip the
    /// fabricated cover and smoke (§41k's lesson verbatim: the localized walk samples the
    /// SHOOTER's band, and those covers are not decoration - CE aims around them) and apply
    /// the HIGH-GROUND accuracy bonus when the shooter stands above the target.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_CE_ShiftVecReport_ABCrossBand
    {
        private static MethodBase TargetMethod()
        {
            Type t = ABCECompat.VerbCE;
            if (t == null)
            {
                return null;
            }
            foreach (MethodInfo m in t.GetMethods(AccessTools.all))
            {
                ParameterInfo[] p = m.GetParameters();
                if (m.Name == "ShiftVecReportFor" && p.Length == 2
                    && p[0].ParameterType == typeof(LocalTargetInfo)
                    && p[1].ParameterType == typeof(IntVec3))
                {
                    return m;
                }
            }
            return null;
        }

        private static bool Prepare()
        {
            return TargetMethod() != null && ABCECompat.fCover != null && ABCECompat.fSmoke != null && ABCECompat.fSway != null && ABCECompat.fSpread != null && ABCECompat.fShotDist != null;
        }
        private static void Finalizer(ABCECompat.EyeScope __state)
        {
            ABCECompat.CloseEye(__state);
        }

        private static void Postfix(Verb __instance, IntVec3 __1, object __result, ABCECompat.EyeScope __state)
        {
            if (__state.relation == 0 || __result == null)
            {
                return;
            }

            try
            {
                Thing caster = __instance.caster;
                ABBandMap aBBandMap = ABBands.CompOf(caster.Map);
                int toBand = aBBandMap.BandOf(caster.Position);
                ABCECompat.fShotDist.SetValue(__result, (aBBandMap.Translate(__1, toBand) - caster.Position).LengthHorizontal);
                if (!__state.armed || !ABCECompat.coverSeamArmed)
                {
                    ABCECompat.fCover.SetValue(__result, null);
                    ABCECompat.fSmoke.SetValue(__result, 0f);
                }

                if (__state.relation > 0)
                {
                    ABCECompat.fSway.SetValue(__result, (float)ABCECompat.fSway.GetValue(__result) * 0.8f);
                    ABCECompat.fSpread.SetValue(__result, (float)ABCECompat.fSpread.GetValue(__result) * 0.8f);
                    ABCECompat.ceHighGroundShots++;
                }
            }
            catch (Exception e)
            {
                ABGuard.Disable(ABGuard.Combat, e, "CE cross-band report repair");
            }
        }

        private static void Prefix(Verb __instance, LocalTargetInfo __0, out ABCECompat.EyeScope __state)
        {
            __state = ABCECompat.OpenEye(__instance, __0);
        }

    }

    /// <summary>
    /// SEAM 2b: the aim vector. ShiftTarget receives the target's REAL centre and derives
    /// bearing, ballistic angle and lead from `v - sourceLoc` - across bands that vector is
    /// dominated by ±Slot, so the pawn would aim due north at a 60-degree lob. Localizing v
    /// into the caster's band makes every derived quantity band-local. Self-contained (no
    /// latch): the band comparison IS the trigger.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_CE_ShiftTarget_ABCrossBand
    {
        private static MethodBase TargetMethod()
        {
            Type t = ABCECompat.VerbCE;
            if (t == null)
            {
                return null;
            }
            foreach (MethodInfo m in t.GetMethods(AccessTools.all))
            {
                ParameterInfo[] p = m.GetParameters();
                if (m.Name == "ShiftTarget" && p.Length == 5
                    && p[1].ParameterType == typeof(Vector3))
                {
                    return m;
                }
            }
            return null;
        }

        private static bool Prepare()
        {
            return TargetMethod() != null;
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> input)
        {
            var code = new List<CodeInstruction>(input);
            MethodInfo center = AccessTools.Method(typeof(GenThing), nameof(GenThing.TrueCenter), new[] { typeof(Thing) });
            FieldInfo estimate = AccessTools.Field(ABCECompat.VerbCE, "estimatedTargDist");
            int sourceReads = code.FindAll(i => i.Calls(center)).Count;
            int distanceReads = code.FindAll(i => i.opcode == OpCodes.Ldfld && Equals(i.operand, estimate)).Count;
            if (sourceReads != 1 || distanceReads != 1)
            {
                Log.Warning(ABLog.Tag + " could not locate the CE cross-floor aim source and distance.");
                return code;
            }
            var rewritten = new List<CodeInstruction>(code.Count + 4);
            foreach (CodeInstruction item in code)
            {
                if (item.Calls(center))
                {
                    rewritten.Add(new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(item).MoveBlocksFrom(item));
                    rewritten.Add(new CodeInstruction(OpCodes.Call, AccessTools.Method(
                        typeof(Patch_CE_ShiftTarget_ABCrossBand), nameof(Muzzle))));
                }
                else
                {
                    rewritten.Add(item);
                    if (item.opcode == OpCodes.Ldfld && Equals(item.operand, estimate))
                    {
                        rewritten.Add(new CodeInstruction(OpCodes.Ldarg_0));
                        rewritten.Add(new CodeInstruction(OpCodes.Ldarg_2));
                        rewritten.Add(new CodeInstruction(OpCodes.Call, AccessTools.Method(
                            typeof(Patch_CE_ShiftTarget_ABCrossBand), nameof(AdjustDistance))));
                    }
                }
            }
            return rewritten;
        }

        private static Vector3 Muzzle(Thing caster, Verb verb)
        {
            if (ABCombatV2.TryCastingLine(verb, out _, out ABShotSolution sol))
            {
                return new Vector3(sol.muzzle.x, 0f, sol.muzzle.y);
            }
            return caster.TrueCenter();
        }

        private static float AdjustDistance(float estimatedDistance, Verb verb, Vector3 targetHere)
        {
            if (!ABCombatV2.TryCastingLine(verb, out _, out ABShotSolution sol))
            {
                return estimatedDistance;
            }
            // Keep CE's range-estimation error and correct the geometric distance it is applied to.
            Vector2 target = new Vector2(targetHere.x, targetHere.z);
            float nominal = (targetHere.ToIntVec3() - verb.caster.Position).LengthHorizontal;
            return Mathf.Max(0f, estimatedDistance + (target - sol.muzzle).magnitude - nominal);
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
                ABBandMap bands = ABBands.CompOf(caster.Map);
                if (bands == null || !bands.Banded)
                {
                    return;
                }
                int casterBand = bands.BandOf(caster.Position);
                int vBand = bands.BandOf(__1.ToIntVec3());
                if (vBand == casterBand)
                {
                    return;
                }
                __1 = new Vector3(__1.x, __1.y,
                    __1.z + (casterBand - vBand) * bands.Slot);
            }
            catch (Exception e)
            {
                ABGuard.Disable(ABGuard.Combat, e, "CE cross-band aim vector");
            }
        }
    }

    [HarmonyPatch]
    internal static class Patch_CE_ShotRotation_ABCrossBand
    {
        private static MethodBase TargetMethod()
        {
            return ABCECompat.VerbCE == null ? null : AccessTools.DeclaredMethod(
                ABCECompat.VerbCE, "ShotRotation", new[] { typeof(Vector3), typeof(Vector3) });
        }

        private static bool Prepare() => TargetMethod() != null;

        private static void Prefix(Verb __instance, ref Vector3 __0)
        {
            if (ABCombatV2.TryCastingLine(__instance, out _, out ABShotSolution sol))
            {
                __0.x = sol.muzzle.x;
                __0.z = sol.muzzle.y;
            }
        }
    }

    /// <summary>
    /// SEAM 3: the launch. A cross-band CE round is NOT moved: it leaves from the real
    /// shooter, in the shooter's band, on CE's own arc, and ABCEFlight moves it a band at a
    /// time where that arc crosses a floor over open air (phase 2 of cross-floor
    /// ballistics; phase 1 remapped the origin to the solved crossing instead). Two things
    /// are still fixed here:
    ///   * minCollisionDistance - CE computed it from the raw cell distance, which across
    ///     bands includes a whole Slot, so nearby bystanders could never be hit; it is
    ///     recomputed from the band-local distance;
    ///   * the relay registration, which draws the round from whichever band is viewed.
    /// Local CE mortars use their real muzzle and cross floors along the arc. Ordinary
    /// projectiles from no-line-of-sight verbs cross floors along their own trajectories too.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_CE_ProjectileLaunch_ABCrossBand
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
                if (declaredMethod.Name == "Launch" && parameters.Length == 3 && parameters[0].ParameterType == typeof(Thing) && parameters[1].ParameterType == typeof(Vector2) && parameters[2].ParameterType == typeof(Thing))
                {
                    return declaredMethod;
                }
            }

            return null;
        }

        private static bool Prepare()
        {
            ABCECompat.launchSeamFound = TargetMethod() != null && ABCECompat.fIntendedTarget != null && ABCECompat.fShotAngle != null && ABCECompat.fShotRotation != null && ABCECompat.fShotHeight != null && ABCECompat.fShotSpeed != null && ABCECompat.fMinCollision != null;
            return ABCECompat.launchSeamFound;
        }

        private static void Prefix(Thing __instance, Thing __0, ref Vector2 __1, Thing __2)
        {
            try
            {
                if (__instance == null || __0 == null || !__0.Spawned || !ABCombatV2.Enabled
                    || ABCECompat.fIntendedTarget == null)
                {
                    return;
                }

                ABCEFlight.MarkReturnRound(__instance, false);
                Map map = __0.Map;
                // CE relaunches a shell arriving from another map with its original launcher.
                if (__instance.Spawned && __instance.Map != map)
                {
                    return;
                }
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded)
                {
                    return;
                }

                LocalTargetInfo intended = (LocalTargetInfo)ABCECompat.fIntendedTarget.GetValue(__instance);
                if (!intended.IsValid || !intended.Cell.InBounds(map) || bands.InGutter(intended.Cell))
                {
                    return;
                }
                IntVec3 originCell = new IntVec3(Mathf.FloorToInt(__1.x), 0, Mathf.FloorToInt(__1.y));
                IntVec3 root = ABCombatV2.LaunchRoot(map, bands,
                    __instance.Spawned ? __instance.Position : IntVec3.Invalid, originCell);
                if (!root.IsValid)
                {
                    return;
                }
                int bandFrom = bands.BandOf(root);
                int bandTo = bands.BandOf(intended.Cell);
                if (ABCEPointDefense.KeepNativeFlight(__instance, __0, intended.Thing))
                {
                    ABCEFlight.MarkMapCoordinates(__instance);
                    return;
                }
                bool overhead = __instance.def.projectile.flyOverhead;
                if ((!overhead && bandFrom == bandTo) || (overhead && ABCEFlight.Armed && ABCEFlight.HasWorldTarget(__instance)))
                    return;
                Verb verb = ABCombatV2.LaunchVerb(__0, __2);
                bool guided = ABCEFlight.IsGuided(__instance);
                bool physicalMortar = ABCEFlight.Armed && !guided && ABCEFlight.IsLocalMortar(verb, __instance.def);
                if (physicalMortar)
                    ABCEFlight.MarkMortar(__instance, bandTo);
                if (bandFrom == bandTo)
                    return;
                if (!ABCEFlight.Armed || guided || (!physicalMortar
                    && ABCEFlight.FliesByMapCoordinates(__instance.def, verb, verb?.verbProps)))
                {
                    LaunchByMapCoordinates(__instance, __0, map, bands, ref __1, verb);
                    return;
                }

                // THE REAL FLIGHT. Nothing about the round moves; only the collision gate is
                // made band-local, measured to where the target stands as seen from the
                // shooter's band.
                Vector3 aim = (intended.HasThing && intended.Thing.Spawned && intended.Thing.Map == map)
                    ? intended.Thing.TrueCenter() : intended.Cell.ToVector3Shifted();
                if (ABCombatV2.TryCastingLine(verb, out _, out ABShotSolution shot)
                    && shot.exposedTarget && intended == verb.CurrentTarget)
                {
                    ABCEFlight.MarkReturnRound(__instance, true);
                }
                Vector2 aimHere = new Vector2(aim.x, aim.z + (bandFrom - bandTo) * bands.Slot);
                float dist = Mathf.Max(0.5f, (aimHere - __1).magnitude);
                ABCECompat.fMinCollision.SetValue(__instance, ABCECompat.MinCollisionFor(dist));
                ABCEFlight.launched++;
                ABCombatRelay.Register(__instance, __0, bandFrom, bandTo, default(ABShotSolution));
                if (ABV2Debug.LogCombat)
                {
                    ABV2Debug.Combat("CE projectile " + __instance.def.defName + " flies from "
                        + __1.ToString("F2") + " (band " + bandFrom + ") at " + intended.Cell
                        + " (band " + bandTo + "), band-local distance " + dist.ToString("0.0")
                        + ", angle " + ((float)ABCECompat.fShotAngle.GetValue(__instance) * 57.29578f).ToString("0.0")
                        + " deg");
                }
            }
            catch (Exception e)
            {
                ABGuard.Disable(ABGuard.Combat, e, "CE cross-band projectile origin");
            }
        }

        /// <summary>Shells, guided rounds and rounds whose flight seams are not armed: the
        /// phase 1 remap, which for a shell is its own column on the target's level.</summary>
        private static void LaunchByMapCoordinates(Thing proj, Thing launcher, Map map, ABBandMap bands,
            ref Vector2 origin, Verb verb)
        {
            Vector2 before = origin;
            float shotAngle = (float)ABCECompat.fShotAngle.GetValue(proj);
            float shotRotation = (float)ABCECompat.fShotRotation.GetValue(proj);
            float shotHeight = (float)ABCECompat.fShotHeight.GetValue(proj);
            float shotSpeed = (float)ABCECompat.fShotSpeed.GetValue(proj);
            if (!(proj.def?.projectile?.flyOverhead ?? false))
            {
                // Guided rounds: placed by map coordinates, never crossing - marked BEFORE the
                // remap, so that an unsolved one (no remap) does not fly from the shooter's
                // band and cross floors on its own.
                ABCEFlight.MarkMapCoordinates(proj);
            }
            if (!ABCECompat.TryRemap(proj, map, bands, ref origin, ref shotAngle, ref shotRotation, ref shotHeight, shotSpeed, instant: false, verb, verb?.verbProps, out var r))
            {
                return;
            }
            ABCECompat.fShotAngle.SetValue(proj, shotAngle);
            ABCECompat.fShotRotation.SetValue(proj, shotRotation);
            ABCECompat.fShotHeight.SetValue(proj, shotHeight);
            ABCECompat.fMinCollision.SetValue(proj, ABCECompat.MinCollisionFor(r.newDist));
            ABCECompat.ceOriginsRemapped++;
            ABCombatRelay.Register(proj, launcher, r.bandFrom, r.bandTo, r.sol);
            if (ABV2Debug.LogCombat)
            {
                ABV2Debug.Combat("CE projectile " + proj.def.defName + " origin " + before.ToString()
                    + " (band " + r.bandFrom + ") -> " + origin.ToString() + " (band " + r.bandTo
                    + ") by map coordinates" + (r.viaOpening ? " out of opening " + r.sol.opening : " (shell)"));
            }
        }
    }

    /// <summary>
    /// SEAM 4: SUPPRESSION - the half of the high-ground model the user led with.
    ///
    /// CE applies flyover and impact suppression from the projectile, and by the time
    /// CompSuppressable.AddSuppression runs, the origin it receives is OUR REMAPPED cell -
    /// same band as the victim, band delta zero, a naive hook would never fire (our own
    /// remap would have neutralized it). The projectile's `launcher` still stands on the
    /// TRUE band, so the scale reads the launcher.
    ///
    /// Patched at ApplySuppression on the projectile (shape-validated: Pawn first, float
    /// multiplier second) so the multiplier scales BEFORE Suppressability stats - if CE
    /// renames it, Prepare() skips and the combat report flags the missing seam.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_CE_ApplySuppression_ABHighGround
    {
        private static MethodBase target;

        private static MethodBase TargetMethod()
        {
            if (target != null)
            {
                return target;
            }
            Type t = ABCECompat.ProjectileCE;
            if (t == null)
            {
                return null;
            }
            foreach (MethodInfo m in AccessTools.GetDeclaredMethods(t))
            {
                ParameterInfo[] p = m.GetParameters();
                if (m.Name == "ApplySuppression" && p.Length >= 1
                    && p[0].ParameterType == typeof(Pawn)
                    && (p.Length == 1 || p[1].ParameterType == typeof(float)))
                {
                    ABCECompat.suppressionSeamFound = p.Length >= 2;
                    target = ABCECompat.suppressionSeamFound ? m : null;
                    return target;
                }
            }
            return null;
        }

        private static bool Prepare()
        {
            return TargetMethod() != null;
        }

        private static void Prefix(Thing __instance, Pawn __0, ref float __1)
        {
            try
            {
                if (__0 == null || !__0.Spawned || !ABCombatV2.Enabled)
                {
                    return;
                }
                ABBandMap bands = ABBands.CompOf(__0.Map);
                if (bands == null || !bands.Banded)
                {
                    return;
                }
                Thing launcher = ABCECompat.fLauncher != null
                    ? ABCECompat.fLauncher.GetValue(__instance) as Thing
                    : null;
                if (launcher == null || !launcher.Spawned || launcher.Map != __0.Map)
                {
                    return;
                }
                int shooterBand = bands.BandOf(launcher.Position);
                int victimBand = bands.BandOf(__0.Position);
                float scale = ABCECompat.SuppressionScale(shooterBand, victimBand);
                if (scale != 1f)
                {
                    __1 *= scale;
                    ABCECompat.ceSuppressionScaled++;
                }
            }
            catch (Exception e)
            {
                ABGuard.Disable(ABGuard.Combat, e, "CE high-ground suppression");
            }
        }
    }
}

using System.Collections.Generic;
using System;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// V2 cross-level combat, verb side.
    ///
    /// This is the ONE system that does not come free from the banded design, and it is
    /// worth being clear about why. Hauling, needs, work, prisoners and trade are GRAPH
    /// problems: the wormhole RegionLink makes connectivity correct and vanilla's
    /// reachability does the rest. Combat is a GEOMETRY problem - GenSight and weapon range
    /// are computed in flat 2D cell space, and the band layout fakes vertical adjacency
    /// using DISTANCE. To vanilla, a pawn one level up is literally one Slot north, behind
    /// an impassable gutter: out of range, no line of sight.
    ///
    /// The geometry itself now lives in <see cref="ABShaft"/> - one solver, one set of
    /// rules, one cache. This file is the VERB BRIDGE: it decides which rule a given verb
    /// plays by (balcony or map coordinates), feeds the solver a verb's real range and
    /// minimum range, and then repairs the four things vanilla derives from the target's
    /// real cell: the shot line, the accuracy roll, which way the pawn faces, and where the
    /// projectile starts.
    ///
    /// ⚠ EVERY ONE OF THOSE FOUR IS THE SAME BUG WEARING A DIFFERENT HAT. A cross-band
    /// target's real cell is a whole Slot away, so anything that measures or aims at it
    /// produces a number that is off by exactly one band. There is no fifth symptom class;
    /// if a new one appears, it is a fifth consumer of the raw cell that has not been found
    /// yet. Look for a raw subtraction, not for a new mechanism.
    /// </summary>
    public static class ABCombatV2
    {
        public static bool Enabled => ABGuard.On(ABGuard.Combat);

        /// <summary>Translate a cell from its own band into <paramref name="toBand"/>,
        /// preserving the in-band position. Bands are aligned 1:1, so this is what makes
        /// "directly above" meaningful.</summary>
        public static IntVec3 ToBand(ABBandMap bands, IntVec3 c, int toBand)
        {
            return bands.Translate(c, toBand);
        }

        /// <summary>
        /// Force a cell onto <paramref name="band"/>'s playable rows.
        ///
        /// ONE copy, used by both scatter paths, because they are the same transform and
        /// §14 has the receipt for what happens otherwise (THREE COPIES OF ONE TRANSFORM, TWO
        /// RIGHT). Translate first so the in-band offset is preserved when the scatter merely
        /// crossed the seam; clamp second for a scatter big enough to overshoot the band.
        /// </summary>
        public static IntVec3 ClampIntoBand(Map map, ABBandMap bands, IntVec3 cell, int band)
        {
            IntVec3 moved = bands.Translate(cell, band);
            CellRect rect = bands.RectOfBand(band);
            moved = new IntVec3(Mathf.Clamp(moved.x, rect.minX, rect.maxX), 0,
                Mathf.Clamp(moved.z, rect.minZ, rect.maxZ));
            return moved.InBounds(map) ? moved : cell;
        }

        /// <summary>
        /// THE verb-aware entry point. Everything that wants to know whether a verb can
        /// reach across bands calls this and nothing else - the patch below, target
        /// acquisition, the player's float menu, the targeter, and the renderer.
        ///
        /// Returning the whole <see cref="ABShotSolution"/> rather than a bool is what lets
        /// the renderer draw the tracer through the right opening instead of guessing.
        /// </summary>
        public static bool TrySolve(Verb verb, IntVec3 root, LocalTargetInfo targ, out ABShotSolution sol, bool ignoreRange = false)
        {
            IntVec3 source;
            IntVec3 dest;
            return TrySolve(verb, root, targ, out sol, out source, out dest, ignoreRange);
        }

        /// <summary>
        /// The range ring's question (Fable #42 re-review M2): could this verb hit a pawn
        /// standing in <paramref name="cell"/>? A bare cell is a ground target, which under
        /// Combat Extended is aimed at height 0 and crosses elsewhere than a shot at a pawn
        /// there; the ring must agree with clicking the pawn, so it asks for a nominal standing
        /// target. A real ground-target cast keeps the ground.
        /// </summary>
        internal static bool TrySolveForStandingTarget(Verb verb, IntVec3 root, IntVec3 cell)
        {
            return TrySolve(verb, root, cell, out ABShotSolution _, out IntVec3 _, out IntVec3 _, false, nominalStandingTarget: true);
        }

        /// <summary>
        /// Is this (verb, root, target) triple a cross-band shot that THIS MOD is responsible
        /// for adjudicating? True means vanilla's answer must not be consulted at all -
        /// neither to permit nor to deny.
        ///
        /// ⚠⚠ THIS EXISTS BECAUSE "DECLINE TO HELP" IS NOT "DENY", AND THE DIFFERENCE WAS A
        /// SHIPPED BUG. §32d already records the rule for the pathing scope - EVERY EARLY
        /// RETURN IS "PERMIT" - and combat has exactly the same shape. When the solver said no
        /// the old prefix returned true and let vanilla decide, and vanilla decides on RAW
        /// distance: TryFindShootLineFromTo returns a shoot line for any verb with
        /// requireLineOfSight=false purely on range, and one Slot is comfortably inside mortar
        /// range. So a mortar could shell the basement through solid rock at 256 cells, with
        /// no opening, forever, and the log was clean because nothing threw.
        ///
        /// It cuts the other way too: two bands apart on a 254-cell layout is 512 cells, which
        /// is BEYOND mortar range, so vanilla would also have refused shots the map-coordinate
        /// rule should allow. One raw distance, two opposite errors - §1's anisotropy warning
        /// in its purest form.
        /// </summary>
        public static bool OwnsPair(Verb verb, IntVec3 root, LocalTargetInfo targ)
        {
            if (!Enabled || verb == null || verb.verbProps == null)
            {
                return false;
            }
            Thing caster = verb.caster;
            if (caster == null || !caster.Spawned)
            {
                return false;
            }
            // No reaching between levels with a knife. Also catches point-blank verbs, whose
            // shoot line vanilla resolves with CanReachImmediate - a question about walking,
            // which across bands is the router's business and not ours.
            if (verb.verbProps.IsMeleeAttack || verb.EffectiveRange <= 1.42f)
            {
                return false;
            }
            if (!targ.IsValid)
            {
                return false;
            }
            if (targ.HasThing && targ.Thing.Map != caster.Map)
            {
                return false; // genuinely another map; not our problem
            }
            ABBandMap bands = ABBands.CompOf(caster.Map);
            if (bands == null || !bands.Banded)
            {
                return false;
            }
            return bands.BandOf(root) != bands.BandOf(targ.Cell);
        }
        internal static void LeanCells(IntVec3 at, IntVec3 toward, Map map, List<IntVec3> outCells)
        {
            if (toward != at)
            {
                ShootLeanUtility.LeanShootingSourcesFromTo(at, toward, map, outCells);
                return;
            }

            outCells.Clear();
            if (tmpLeanQuadrant == null)
            {
                tmpLeanQuadrant = new List<IntVec3>();
            }

            for (int i = 0; i < Quadrants.Length; i++)
            {
                ShootLeanUtility.LeanShootingSourcesFromTo(at, at + Quadrants[i], map, tmpLeanQuadrant);
                for (int j = 0; j < tmpLeanQuadrant.Count; j++)
                {
                    if (!outCells.Contains(tmpLeanQuadrant[j]))
                    {
                        outCells.Add(tmpLeanQuadrant[j]);
                    }
                }
            }
        }

        private static bool OnBand(Map map, ABBandMap bands, IntVec3 c, int band)
        {
            return c.InBounds(map) && bands.BandOf(c) == band && !bands.InGutter(c);
        }

        private static void FillShootableCells(Map map, ABBandMap bands, LocalTargetInfo targ, IntVec3 shooterHere, int targBand, List<IntVec3> outCells)
        {
            outCells.Clear();
            Thing thing = targ.Thing;
            if (thing == null)
            {
                outCells.Add(targ.Cell);
                return;
            }

            if (thing is Pawn)
            {
                LeanCells(thing.Position, shooterHere, map, tmpLean);
                int num = tmpLean.IndexOf(thing.Position);
                if (num > 0)
                {
                    outCells.Add(thing.Position);
                }

                for (int i = 0; i < tmpLean.Count; i++)
                {
                    IntVec3 intVec = tmpLean[i];
                    if ((num <= 0 || i != num) && OnBand(map, bands, intVec, targBand))
                    {
                        outCells.Add(intVec);
                    }
                }

                return;
            }

            outCells.Add(thing.Position);
            if (thing.def.size.x == 1 && thing.def.size.z == 1)
            {
                return;
            }

            foreach (IntVec3 item in thing.OccupiedRect())
            {
                if (item != thing.Position && OnBand(map, bands, item, targBand))
                {
                    outCells.Add(item);
                }
            }
        }

        private static bool SolveWithLeaning(Verb verb, IntVec3 root, LocalTargetInfo targ, float range, float minRange, out ABShotSolution sol, out IntVec3 source, out IntVec3 dest,
            bool nominalStandingTarget = false)
        {
            sol = default;
            source = root;
            dest = targ.Cell;
            Thing caster = verb.caster;
            Map map = caster.Map;
            ABBandMap bands = ABBands.CompOf(map);
            if (ABShaft.IsOverheadFire(verb))
            {
                return ABShaft.TrySolve(map, root, targ.Cell, range, minRange, overheadFire: true, out sol);
            }

            if (!root.InBounds(map) || !targ.Cell.InBounds(map) || bands.InGutter(root) || bands.InGutter(targ.Cell))
            {
                return false;
            }

            int rootBand = bands.BandOf(root);
            int targetBand = bands.BandOf(targ.Cell);
            IntVec3 closest = (targ.HasThing ? targ.Thing.OccupiedRect() : CellRect.SingleCell(targ.Cell)).ClosestCellTo(bands.Translate(root, targetBand));
            float distance = ABShaft.CrossBandDistance(bands, root, closest);
            if (distance > range || distance < minRange)
            {
                return false;
            }

            // Resolve the target's commitment before borrowing the solver's scratch lists.
            Vector2 leanAim = default;
            bool exposed = rootBand < targetBand && verb is not Verb_ShootBeam
                && !verb.verbProps.mustCastOnOpenGround && targ.Thing is Pawn targetPawn
                && ABForwardLean.TryGetAim(targetPawn, out leanAim);

            if (tmpSources == null)
            {
                tmpSources = new List<IntVec3>();
                tmpLean = new List<IntVec3>();
                tmpDests = new List<IntVec3>();
            }

            List<IntVec3> sources = tmpSources;
            sources.Clear();
            if (caster is Pawn)
            {
                sources.Add(root);
                LeanCells(root, bands.Translate(closest, rootBand), map, tmpLean);
                for (int i = 0; i < tmpLean.Count; i++)
                {
                    IntVec3 leanCell = tmpLean[i];
                    if (leanCell != root && OnBand(map, bands, leanCell, rootBand) && !sources.Contains(leanCell))
                    {
                        sources.Add(leanCell);
                    }
                }
            }
            else
            {
                foreach (IntVec3 item in caster.OccupiedRect())
                {
                    if (OnBand(map, bands, item, rootBand))
                    {
                        sources.Add(item);
                    }
                }

                if (sources.Count == 0)
                {
                    sources.Add(root);
                }
            }

            bool mustCastOnOpenGround = verb.verbProps.mustCastOnOpenGround;
            ShotHeights(verb, targ, root, out float rootHeight, out float targetHeight, nominalStandingTarget);
            foreach (IntVec3 candidate in sources)
            {
                if (TryShotFrom(map, bands, candidate, ABShaft.Center(candidate), targ, targetBand,
                        mustCastOnOpenGround, rootHeight, targetHeight, false, out sol, out dest))
                {
                    sol.distance = distance;
                    source = candidate;
                    return true;
                }
            }

            if (exposed)
            {
                foreach (IntVec3 candidate in sources)
                {
                    if (ABShaft.TrySolveRay(map, bands, candidate, targ.Cell, ABShaft.Center(candidate),
                            leanAim, rootHeight, targetHeight, out sol))
                    {
                        sol.distance = distance;
                        sol.exposedTarget = true;
                        source = candidate;
                        dest = targ.Cell;
                        return true;
                    }
                }
            }

            if (caster is Pawn && rootBand > targetBand && root.Standable(map)
                && map.terrainGrid.TerrainAt(root) != ABDefOf.AB_OpenAir)
            {
                IntVec3 bearing = bands.Translate(closest, rootBand) - root;
                foreach (IntVec3 offset in ForwardLeanOrder)
                {
                    IntVec3 edge = root + offset;
                    if (offset.x * bearing.x + offset.z * bearing.z <= 0
                        || !ABShaft.FloorOpen(map, bands, edge, rootBand) || !edge.CanBeSeenOver(map))
                    {
                        continue;
                    }
                    Vector2 muzzle = ABShaft.Center(root) + new Vector2(offset.x, offset.z) * ForwardLeanReach;
                    if (TryShotFrom(map, bands, root, muzzle, targ, targetBand,
                            mustCastOnOpenGround, rootHeight, targetHeight, true, out sol, out dest))
                    {
                        sol.distance = distance;
                        sol.forwardLean = true;
                        source = edge;
                        return true;
                    }
                }
            }

            dest = targ.Cell;
            return false;
        }

        // Match the first four directions considered by vanilla's ShootLeanUtility.
        private static readonly IntVec3[] ForwardLeanOrder =
            { IntVec3.East, IntVec3.West, IntVec3.South, IntVec3.North };

        private const float ForwardLeanReach = 0.499f;

        private static bool TryShotFrom(Map map, ABBandMap bands, IntVec3 source, Vector2 muzzle,
            LocalTargetInfo targ, int targetBand, bool mustCastOnOpenGround, float sourceHeight,
            float targetHeight, bool forward, out ABShotSolution sol, out IntVec3 dest)
        {
            FillShootableCells(map, bands, targ, bands.Translate(source, targetBand), targetBand, tmpDests);
            foreach (IntVec3 cell in tmpDests)
            {
                // A forward lean does not combine with a target's side lean.
                if (forward && targ.Thing is Pawn && cell != targ.Cell)
                {
                    continue;
                }
                if (mustCastOnOpenGround && (!cell.Standable(map) || map.thingGrid.CellContains(cell, ThingCategory.Pawn)))
                {
                    continue;
                }
                bool solved = forward
                    ? ABShaft.TrySolveRay(map, bands, source, cell, muzzle, ABShaft.Center(cell),
                        sourceHeight, targetHeight, out sol)
                    : ABShaft.TrySolve(map, source, cell, float.MaxValue, 0f, false,
                        sourceHeight, targetHeight, out sol);
                if (solved)
                {
                    dest = cell;
                    return true;
                }
            }
            sol = default;
            dest = targ.Cell;
            return false;
        }

        public static bool TrySolveWithin(Verb verb, IntVec3 root, LocalTargetInfo targ, float range, float minRange, out ABShotSolution sol, out IntVec3 source, out IntVec3 dest)
        {
            sol = default;
            source = root;
            dest = targ.Cell;
            if (!OwnsPair(verb, root, targ))
            {
                return false;
            }

            return SolveWithLeaning(verb, root, targ, range, minRange, out sol, out source, out dest);
        }

        public static bool TrySolveWithin(Verb verb, IntVec3 root, LocalTargetInfo targ, float range, float minRange, out ABShotSolution sol)
        {
            IntVec3 source;
            IntVec3 dest;
            return TrySolveWithin(verb, root, targ, range, minRange, out sol, out source, out dest);
        }

        public static bool TrySolve(Verb verb, IntVec3 root, LocalTargetInfo targ, out ABShotSolution sol, out IntVec3 source, out IntVec3 dest, bool ignoreRange = false)
        {
            return TrySolve(verb, root, targ, out sol, out source, out dest, ignoreRange, nominalStandingTarget: false);
        }

        private static bool TrySolve(Verb verb, IntVec3 root, LocalTargetInfo targ, out ABShotSolution sol, out IntVec3 source, out IntVec3 dest, bool ignoreRange,
            bool nominalStandingTarget)
        {
            sol = default;
            source = root;
            dest = targ.Cell;
            if (!OwnsPair(verb, root, targ))
            {
                return false;
            }

            Thing caster = verb.caster;
            float range = (ignoreRange ? float.MaxValue : verb.EffectiveRange);
            float minRange = (ignoreRange ? 0f : verb.verbProps.EffectiveMinRange(targ, caster));
            return SolveWithLeaning(verb, root, targ, range, minRange, out sol, out source, out dest, nominalStandingTarget);
        }

        private static readonly IntVec3[] Quadrants = new IntVec3[4]
        {
            new IntVec3(5, 0, 5),
            new IntVec3(5, 0, -5),
            new IntVec3(-5, 0, -5),
            new IntVec3(-5, 0, 5)
        };

        [ThreadStatic]
        private static List<IntVec3> tmpLeanQuadrant;

        public static int leanSolves;

        /// <summary>Cross-band launches with no crossing of their own, kept in the
        /// shooter's band. Observe-only.</summary>
        public static int unsolvedLaunches;

        [ThreadStatic]
        private static List<IntVec3> tmpDests;

        [ThreadStatic]
        private static List<IntVec3> tmpLean;

        [ThreadStatic]
        private static List<IntVec3> tmpSources;

        [ThreadStatic]
        private static List<IntVec3> tmpLaunchSources;

        [ThreadStatic]
        private static List<IntVec3> tmpLaunchLean;

        [ThreadStatic]
        private static List<IntVec3> tmpLaunchDests;

        /// <summary>
        /// Looks up nominal geometry for a launch outside a captured cast. The projectile's
        /// spawn cell takes priority over its origin cell for this lookup. Flight still uses
        /// the origin and destination supplied by the caller.
        /// </summary>
        internal static bool TrySolveForLaunch(Map map, ABBandMap bands, IntVec3 spawn,
            IntVec3 originCell, LocalTargetInfo aim, bool mustCastOnOpenGround, bool lean,
            float rootHeight, float targetHeight, out ABShotSolution sol)
        {
            sol = default;
            if (map == null || bands == null || !aim.IsValid || !aim.Cell.InBounds(map)
                || bands.InGutter(aim.Cell))
            {
                return false;
            }
            IntVec3 root = LaunchRoot(map, bands, spawn, originCell);
            if (!root.IsValid)
            {
                return false;
            }
            int rootBand = bands.BandOf(root);
            int targBand = bands.BandOf(aim.Cell);
            if (rootBand == targBand)
            {
                return false;
            }
            if (tmpLaunchSources == null)
            {
                tmpLaunchSources = new List<IntVec3>();
                tmpLaunchLean = new List<IntVec3>();
                tmpLaunchDests = new List<IntVec3>();
            }
            if (tmpLean == null)
            {
                tmpLean = new List<IntVec3>(); // FillShootableCells borrows it
            }
            List<IntVec3> sources = tmpLaunchSources;
            sources.Clear();
            sources.Add(root);
            if (originCell != root && OnBand(map, bands, originCell, rootBand))
            {
                sources.Add(originCell);
            }
            // Lean cells only for a pawn: a building never leans, so a turret's fallback is its
            // spawn and origin cells alone.
            if (lean)
            {
                IntVec3 leanFrom = sources[sources.Count - 1];
                IntVec3 closest = (aim.HasThing ? aim.Thing.OccupiedRect() : CellRect.SingleCell(aim.Cell))
                    .ClosestCellTo(bands.Translate(leanFrom, targBand));
                LeanCells(leanFrom, bands.Translate(closest, rootBand), map, tmpLaunchLean);
                for (int i = 0; i < tmpLaunchLean.Count; i++)
                {
                    IntVec3 c = tmpLaunchLean[i];
                    if (OnBand(map, bands, c, rootBand) && !sources.Contains(c))
                    {
                        sources.Add(c);
                    }
                }
            }
            for (int j = 0; j < sources.Count; j++)
            {
                IntVec3 source = sources[j];
                FillShootableCells(map, bands, aim, bands.Translate(source, targBand), targBand,
                    tmpLaunchDests);
                for (int k = 0; k < tmpLaunchDests.Count; k++)
                {
                    IntVec3 dest = tmpLaunchDests[k];
                    if (mustCastOnOpenGround && (!dest.Standable(map)
                            || map.thingGrid.CellContains(dest, ThingCategory.Pawn)))
                    {
                        continue;
                    }
                    if (ABShaft.TrySolve(map, source, dest, float.MaxValue, 0f,
                            overheadFire: false, rootHeight, targetHeight, out sol))
                    {
                        return true;
                    }
                }
            }
            sol = default;
            return false;
        }

        /// <summary>
        /// The heights above their own floors that a shot leaves from and is aimed at, for the
        /// ballistic legality solve. Combat Extended verbs fly the real line between the
        /// shooter's muzzle and the point CE aims at on the target (ABCECompat.TryShotHeights),
        /// so legality must put the crossing where that line does. Everything else keeps
        /// ABShaft.BodyHeight for both ends (vanilla is phase 3).
        /// </summary>
        internal static void ShotHeights(Verb verb, LocalTargetInfo targ, out float rootHeight,
            out float targetHeight, bool nominalStandingTarget = false)
        {
            ShotHeights(verb, targ, IntVec3.Invalid, out rootHeight, out targetHeight, nominalStandingTarget);
        }

        /// <summary>The same, for a shot from <paramref name="root"/> (CE reads the cover
        /// beside that cell for the crouched muzzle height).</summary>
        internal static void ShotHeights(Verb verb, LocalTargetInfo targ, IntVec3 root, out float rootHeight,
            out float targetHeight, bool nominalStandingTarget = false)
        {
            rootHeight = ABShaft.BodyHeight;
            targetHeight = ABShaft.BodyHeight;
            if (verb != null && ABCECompat.Active && ABCECompat.VerbCE.IsInstanceOfType(verb))
            {
                ABCECompat.TryShotHeights(verb, targ, ref rootHeight, ref targetHeight, nominalStandingTarget,
                    root.IsValid ? root : IntVec3.Invalid);
            }
        }

        /// <summary>The cell a launch is solved from: the round's spawn cell when it has one,
        /// else the cell under its origin vector. Invalid when neither is a real place.</summary>
        internal static IntVec3 LaunchRoot(Map map, ABBandMap bands, IntVec3 spawn, IntVec3 originCell)
        {
            bool originOk = originCell.InBounds(map) && !bands.InGutter(originCell);
            // The spawn cell is trusted only in the origin's band: a mod that spawns the
            // round somewhere else entirely gets the origin's band, not a same-band verdict.
            if (spawn.IsValid && spawn.InBounds(map) && !bands.InGutter(spawn)
                && (!originOk || bands.BandOf(spawn) == bands.BandOf(originCell)))
            {
                return spawn;
            }
            if (originCell.InBounds(map) && !bands.InGutter(originCell))
            {
                return originCell;
            }
            return IntVec3.Invalid;
        }

        private struct CastingShot
        {
            public Verb verb;
            public LocalTargetInfo target;
            public ShootLine line;
            public ABShotSolution solution;
            public bool recordStance;
        }

        [ThreadStatic]
        private static List<CastingShot> castingShots;

        internal static void PushCastingVerb(Verb verb, bool recordStance = false)
        {
            (castingShots ??= new List<CastingShot>()).Add(new CastingShot { verb = verb, recordStance = recordStance });
        }

        internal static void RecordSuccessfulShot(Verb verb)
        {
            int parent = (castingShots?.Count ?? 0) - 2;
            if (parent < 0 || !TryCastingLine(verb, out ShootLine line, out ABShotSolution solution))
            {
                return;
            }
            CastingShot cast = castingShots[parent];
            if (cast.verb == verb && cast.recordStance)
            {
                cast.target = verb.CurrentTarget;
                cast.line = line;
                cast.solution = solution;
                castingShots[parent] = cast;
            }
        }

        internal static void PopCastingVerb(Verb verb)
        {
            int index = (castingShots?.Count ?? 0) - 1;
            if (index >= 0 && castingShots[index].verb == verb)
            {
                castingShots.RemoveAt(index);
            }
        }

        internal static void CaptureCastingLine(Verb verb, IntVec3 root, LocalTargetInfo target,
            ShootLine line, ABShotSolution solution)
        {
            int index = (castingShots?.Count ?? 0) - 1;
            if (index < 0 || solution.overhead || root != verb.caster.Position || target != verb.CurrentTarget)
            {
                return;
            }
            CastingShot shot = castingShots[index];
            if (shot.verb == verb && !shot.recordStance && !shot.solution.valid)
            {
                shot.target = target;
                shot.line = line;
                shot.solution = solution;
                castingShots[index] = shot;
            }
        }

        internal static bool TryCastingLine(Verb verb, out ShootLine line, out ABShotSolution solution)
        {
            int index = (castingShots?.Count ?? 0) - 1;
            if (index >= 0 && verb != null)
            {
                CastingShot shot = castingShots[index];
                if (shot.verb == verb && shot.target == verb.CurrentTarget && shot.solution.valid)
                {
                    line = shot.line;
                    solution = shot.solution;
                    return true;
                }
            }
            line = default;
            solution = default;
            return false;
        }

        /// <summary>
        /// The verb that fired a round. The verb whose TryCastShot is running wins: that is
        /// the cast that is launching it, abilities and secondary verbs included. Otherwise,
        /// from what Launch is handed: the equipment's primary verb (an unmanned turret's gun),
        /// a turret passed as equipment or launcher (vanilla passes the turret BUILDING as
        /// equipment when it is manned), else the launcher's own current verb, which for a
        /// manning pawn is the turret's. Null when none is known (a mod calling Launch with
        /// nothing).
        /// </summary>
        internal static Verb LaunchVerb(Thing launcher, Thing equipment)
        {
            if (castingShots != null && castingShots.Count > 0)
            {
                return castingShots[castingShots.Count - 1].verb;
            }
            if (equipment is Building_Turret mannedTurret)
            {
                return mannedTurret.AttackVerb;
            }
            Verb verb = equipment?.TryGetComp<CompEquippable>()?.PrimaryVerb;
            if (verb != null)
            {
                return verb;
            }
            if (launcher is Building_Turret turret)
            {
                return turret.AttackVerb;
            }
            return (launcher as Pawn)?.CurrentEffectiveVerb;
        }

        /// <summary>
        /// ⚠ OVERHEAD IS DECIDED THE WAY THE CAST DECIDED IT. The cast uses
        /// <see cref="ABShaft.IsOverheadFire"/> on the verb (<c>!requireLineOfSight ||
        /// ProjectileFliesOverhead</c>); deciding at launch from the projectile's
        /// <c>flyOverhead</c> alone sent a direct-fire round from a no-line-of-sight verb (modded
        /// artillery) through the ballistic solve, which the cast never asked for, and dropped
        /// it on its own floor. The projectile's own flag still counts, for launches whose
        /// verb is unknown.
        /// </summary>
        internal static bool LaunchIsOverhead(ThingDef projectile, Verb verb, VerbProperties props)
        {
            if (projectile?.projectile != null && projectile.projectile.flyOverhead)
            {
                return true;
            }
            if (verb != null)
            {
                return ABShaft.IsOverheadFire(verb);
            }
            return props != null && !props.requireLineOfSight;
        }

    }

    /// <summary>
    /// Range and line of sight, at the single choke point both flow through.
    /// <c>Verb.CanHitTargetFrom</c> is four guard clauses and then a call to this, so one
    /// prefix covers targeting validation, AI target selection and the actual cast.
    ///
    /// ⚠ AND IT MUST BE A PREFIX THAT RETURNS TRUE, NOT A POSTFIX. Vanilla's body reaches
    /// <c>OutOfRange</c> before it ever considers line of sight, and one Slot is outside
    /// every weapon's range, so by postfix time the answer is already a hard false with no
    /// shoot line to repair.
    /// </summary>
    [HarmonyPatch(typeof(Verb), nameof(Verb.TryFindShootLineFromTo))]
    public static class Patch_Verb_ABCrossBandShootLine
    {
        private static bool Prefix(Verb __instance, IntVec3 root, LocalTargetInfo targ, ref ShootLine resultingLine, ref bool __result, bool ignoreRange)
        {
            try
            {
                if (!ABBands.Banded(__instance?.caster?.Map))
                {
                    return true;
                }

                if (ABCombatV2.TrySolve(__instance, root, targ, out var sol, out var source, out var dest, ignoreRange))
                {
                    if (ABV2Debug.LogCombat)
                    {
                        string[] array = new string[10]
                        {
                            "shootline OK ",
                            __instance.caster.LabelShortCap,
                            " ",
                            null,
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
                        array[6] = " via ";
                        string text;
                        if (!sol.overhead)
                        {
                            intVec = sol.opening;
                            text = "opening " + intVec.ToString();
                        }
                        else
                        {
                            text = "overhead fire";
                        }

                        array[7] = text;
                        array[8] = " dist ";
                        array[9] = sol.distance.ToString("0.0");
                        ABV2Debug.Combat(string.Concat(array));
                    }

                    resultingLine = new ShootLine(source, dest);
                    ABCombatV2.CaptureCastingLine(__instance, root, targ, resultingLine, sol);
                    if ((source != root && __instance.caster is Pawn) || (dest != targ.Cell && targ.Thing is Pawn))
                    {
                        ABCombatV2.leanSolves++;
                    }

                    __result = true;
                    return false;
                }

                if (ABCombatV2.OwnsPair(__instance, root, targ))
                {
                    if (ABV2Debug.LogCombat)
                    {
                        string[] array2 = new string[7]
                        {
                            "shootline DENIED ",
                            __instance.caster.LabelShortCap,
                            " ",
                            null,
                            null,
                            null,
                            null
                        };
                        IntVec3 intVec = root;
                        array2[3] = intVec.ToString();
                        array2[4] = " -> ";
                        array2[5] = targ.Cell.ToString();
                        array2[6] = " (no opening in range)";
                        ABV2Debug.Combat(string.Concat(array2));
                    }

                    resultingLine = new ShootLine(root, targ.Cell);
                    __result = false;
                    return false;
                }
            }
            catch (Exception e)
            {
                ABGuard.Disable(ABGuard.Combat, e, "V2 cross-band shoot line");
            }

            return true;
        }
    }

    /// <summary>
    /// Where the shooter LOOKS.
    ///
    /// Facing is derived from the target's real cell, which for a cross-band target is a
    /// whole Slot away in +z or -z. The pawn therefore snaps to face straight north or
    /// south regardless of where the target actually is relative to the opening - the
    /// "shoots straight down" report. Facing the target TRANSLATED into the shooter's own
    /// band gives the true horizontal bearing, so the pawn turns toward the hole it is
    /// firing through.
    /// </summary>
    [HarmonyPatch(typeof(Pawn_RotationTracker), nameof(Pawn_RotationTracker.Face))]
    public static class Patch_RotationTracker_ABCrossBandFacing
    {
        /// <summary>Patches Face(Vector3), NOT FaceTarget.
        ///
        /// FaceTarget was the wrong hook: while a pawn is AIMING, UpdateRotation reads
        /// stance_Busy.focusTarg directly and calls Face(thing.DrawPos) - FaceTarget is
        /// never involved. That is why the body still snapped due south when shooting across
        /// bands. Face is the common bottleneck for every rotation path, so localizing here
        /// covers aiming, jobs and drafted orders alike.</summary>
        private static readonly AccessTools.FieldRef<Pawn_RotationTracker, Pawn> PawnRef =
            AccessTools.FieldRefAccess<Pawn_RotationTracker, Pawn>("pawn");

        private static void Prefix(Pawn_RotationTracker __instance, ref Vector3 p)
        {
            try
            {
                Pawn pawn = PawnRef(__instance);
                if (pawn == null || !pawn.Spawned)
                {
                    return;
                }
                if (ABCombatGeometry.TryLocalize(pawn, p, out Vector3 local))
                {
                    p = local;
                }
            }
            catch
            {
                // Facing is cosmetic; never let it break the rotation tracker.
            }
        }
    }

    /// <summary>Cell-based facing takes the same treatment: UpdateRotation calls FaceCell
    /// when the focus target is a bare cell rather than a thing.</summary>
    [HarmonyPatch(typeof(Pawn_RotationTracker), nameof(Pawn_RotationTracker.FaceCell))]
    public static class Patch_RotationTracker_ABCrossBandFaceCell
    {
        private static readonly AccessTools.FieldRef<Pawn_RotationTracker, Pawn> PawnRef =
            AccessTools.FieldRefAccess<Pawn_RotationTracker, Pawn>("pawn");

        private static void Prefix(Pawn_RotationTracker __instance, ref IntVec3 c)
        {
            try
            {
                Pawn pawn = PawnRef(__instance);
                if (pawn == null || !pawn.Spawned)
                {
                    return;
                }
                if (ABCombatGeometry.TryLocalize(pawn, c, out IntVec3 local))
                {
                    c = local;
                }
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// The vanilla launch seam for cross-band rounds.
    ///   * OVERHEAD FIRE (mortars and verbs that need no line of sight) keeps the map-coordinate
    ///     rule: the origin moves to the shell's own column on the target's level.
    ///   * EVERYTHING ELSE flies for real (cross-floor ballistics phase 3): the round keeps
    ///     its real muzzle, and the postfix plans its flight - the destination brought into
    ///     the shooter's band, and the crossings where its line meets each floor - which
    ///     ABVanillaFlight then flies. Phases 1 and 2 launched these rounds at the solved
    ///     crossing on the target's level instead.
    /// The crossing is still solved here for THIS round (issue #11).
    /// </summary>
    [HarmonyPatch(typeof(Projectile), nameof(Projectile.Launch), new Type[]
    {
        typeof(Thing), typeof(Vector3), typeof(LocalTargetInfo), typeof(LocalTargetInfo),
        typeof(ProjectileHitFlags), typeof(bool), typeof(Thing), typeof(ThingDef)
    })]
    public static class Patch_Projectile_ABCrossBandOrigin
    {
        private static readonly AccessTools.FieldRef<Projectile, Vector3> OriginRef =
            AccessTools.FieldRefAccess<Projectile, Vector3>("origin");

        private static readonly AccessTools.FieldRef<Projectile, Vector3> DestinationRef =
            AccessTools.FieldRefAccess<Projectile, Vector3>("destination");

        private static readonly AccessTools.FieldRef<Projectile, int> TicksToImpactRef =
            AccessTools.FieldRefAccess<Projectile, int>("ticksToImpact");

        /// <summary>Prefix-to-postfix carry for one launch.</summary>
        public sealed class LaunchState
        {
            public string text = "vanilla";
            public bool flight;
            public int bandFrom;
            public int bandTo;
            public bool solved;
            public bool useAim;
            public bool beam;
            public Vector2 beamAim;
            public IntVec3 beamCell;
            public ABShotSolution sol;
            public Thing launcher;
        }

        private static void Prefix(Projectile __instance, Thing launcher, ref Vector3 origin,
            ref LocalTargetInfo usedTarget, ref LocalTargetInfo intendedTarget,
            ref ProjectileHitFlags hitFlags, Thing equipment, out LaunchState __state)
        {
            __state = new LaunchState();
            try
            {
                // A second Launch of the same round (a mod re-launching it) starts a new
                // flight: the old plan's crossings must not apply to it.
                ABVanillaFlight.ClearPlan(__instance);
                if (launcher == null || !launcher.Spawned || !usedTarget.IsValid)
                {
                    return;
                }
                Map map = launcher.Map;
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded || !ABCombatV2.Enabled)
                {
                    return;
                }
                IntVec3 originCell = origin.ToIntVec3();
                // The round's spawn cell is the cast's own source (see TrySolveForLaunch);
                // its band is the band the shot leaves from.
                IntVec3 root = ABCombatV2.LaunchRoot(map, bands,
                    __instance.Spawned ? __instance.Position : IntVec3.Invalid, originCell);
                if (!root.IsValid)
                {
                    return;
                }
                int bandFrom = bands.BandOf(root);
                int bandTo = bands.BandOf(usedTarget.Cell);
                if (bandFrom == bandTo)
                {
                    __state.text = "same-band";
                    return;
                }
                Vector3 before = origin;
                ABShotSolution sol = default;
                Verb verb = ABCombatV2.LaunchVerb(launcher, equipment);
                bool overhead = ABCombatV2.LaunchIsOverhead(__instance.def, verb, verb?.verbProps);
                // ⚠ origin.y. StartingTicksToImpact divides the FULL 3D magnitude of (origin -
                // destination) by the def speed, and a caster's DrawPos.y is ~8.45 (its
                // altitude layer) while the destination's y is 0, so vanilla's own flights
                // carry that dead height. §41l zeroed it here because phase 1 started the
                // round AT THE CROSSING, where 0.9 horizontal cells took 13 ticks (a hovering
                // round). The overhead branch still starts away from its caster and keeps the
                // zero. A flown round leaves from the real muzzle (phase 3), so it now keeps
                // vanilla's y and gets vanilla's time for the same shot, plus one storey per
                // level (ABVanillaFlight.Plan puts the storeys in the destination's y).
                if (overhead)
                {
                    // MAP COORDINATES: a shell goes up and comes down wherever it was aimed,
                    // so its own column on the target's level is the honest origin.
                    float within = origin.z - bandFrom * bands.Slot;
                    origin = new Vector3(origin.x, 0f, bandTo * bands.Slot + within);
                    __state.text = "overhead (shooter's column)";
                }
                else
                {
                    LocalTargetInfo aim = intendedTarget.IsValid
                        && bands.BandOf(intendedTarget.Cell) == bandTo
                        ? intendedTarget : usedTarget;
                    if (ABCombatV2.TryCastingLine(verb, out ShootLine line, out sol)
                        && line.Source == root && aim == verb.CurrentTarget)
                    {
                        origin.x = sol.muzzle.x;
                        origin.z = sol.muzzle.y;
                        __state.useAim = usedTarget == aim;
                        __state.solved = true;
                    }
                    else
                    {
                        __state.solved = ABCombatV2.TrySolveForLaunch(map, bands, root, originCell, aim,
                            verb?.verbProps != null && verb.verbProps.mustCastOnOpenGround,
                            (verb?.caster ?? launcher) is Pawn, ABShaft.BodyHeight, ABShaft.BodyHeight,
                            out sol);
                    }
                    __state.sol = sol;
                    if (__instance is Beam)
                    {
                        Vector2 muzzle = new Vector2(origin.x, origin.z);
                        Vector3 destination = usedTarget.CenterVector3;
                        Vector2 beamAim = __state.useAim ? sol.aim : new Vector2(destination.x, destination.z);
                        ABBeamRay ray = ABBeamRay.Trace(map, bands, root, muzzle, beamAim, bandTo, markFor: launcher);
                        origin = ABBeamRay.ToWorld(ray.terminal.Start);
                        __state.beam = true;
                        __state.beamAim = ray.terminal.End;
                        __state.beamCell = ray.hitCell;
                        __state.text = "beam ends at " + ray.hitCell;
                        if (!ray.reachedAim)
                        {
                            usedTarget = new LocalTargetInfo(ray.hitCell);
                            hitFlags = (hitFlags & ~ProjectileHitFlags.IntendedTarget) | ProjectileHitFlags.NonTargetWorld;
                        }
                        return;
                    }
                    __state.flight = true;
                    __state.bandFrom = bandFrom;
                    __state.bandTo = bandTo;
                    __state.launcher = launcher;
                    __state.text = __state.solved ? "flight via " + sol.opening : "flight, no crossing solved";
                    if (!__state.solved)
                    {
                        ABCombatV2.unsolvedLaunches++;
                    }
                    return;
                }
                // Hand the round to the relay, which owns every cross-band projectile's draw.
                ABCombatRelay.Register(__instance, launcher, bandFrom, bandTo, sol);
                ABV2Debug.Combat("projectile origin " + before + " (band " + bandFrom + ") -> "
                    + origin + " (band " + bandTo + ") target " + usedTarget.Cell + " | "
                    + __state.text);
            }
            catch (Exception e)
            {
                ABGuard.Disable(ABGuard.Combat, e, "V2 cross-band projectile origin");
            }
        }

        /// <summary>
        /// THE SPANNING-FLIGHT DETECTOR. A projectile whose origin and destination sit in
        /// different bands is flying through the gutter and every level between - the exact
        /// thing this whole file exists to prevent, and the visible form of "fires straight
        /// down instead of at the target". By the time Launch returns, both private fields
        /// are final, so ANY mechanism that produces a spanning flight - a path we missed, a
        /// mod calling Launch directly, a future vanilla change - names itself here with the
        /// branch the prefix took, instead of costing another run of theorising. §10's rule:
        /// a diagnostic must print the intermediate values, not the verdict.
        /// </summary>
        private static void Postfix(Projectile __instance, LaunchState __state)
        {
            try
            {
                if (__instance == null || !__instance.Spawned)
                {
                    return;
                }
                if (__state != null && __state.beam)
                {
                    Vector2 aim = __state.beamAim;
                    DestinationRef(__instance) = new Vector3(aim.x, 0f, aim.y);
                    __instance.Position = __state.beamCell;
                }
                if (__state != null && __state.flight)
                {
                    try
                    {
                        __state.text = ABVanillaFlight.Plan(__instance, __state) ?? __state.text;
                    }
                    catch (Exception e)
                    {
                        // A throw part-way can leave a moved destination and no plan; say so.
                        ABVanillaFlight.ClearPlan(__instance);
                        Log.ErrorOnce(ABLog.Tag + " planning a cross-floor flight for "
                            + __instance.def?.defName + " threw: " + e,
                            (__instance.def?.shortHash ?? 0) ^ 0x3A11F);
                    }
                }
                Map map = __instance.Map;
                ABBandMap bands = map != null ? ABBands.CompOf(map) : null;
                if (bands == null || !bands.Banded)
                {
                    return;
                }
                Vector3 o = OriginRef(__instance);
                Vector3 d = DestinationRef(__instance);
                int bandO = bands.BandOf(o.ToIntVec3());
                int bandD = bands.BandOf(d.ToIntVec3());
                // THE KINEMATICS PROBE, for "cross-band projectiles look slower". The flight
                // arithmetic is provably band-local and speed-preserving ON PAPER (Launch
                // computes ticksToImpact AFTER the origin remap, from the remapped pair), so
                // if rounds are genuinely slow in play, some branch is escaping the paper.
                // One line per cross-band launch, gated on the combat log toggle: the
                // measured tiles/tick against the def's own speed convicts or acquits in a
                // single reading. §10: print the intermediate values, not the verdict.
                if (ABV2Debug.LogCombat && __state != null && __state.text != "vanilla"
                    && __state.text != "same-band")
                {
                    // ⚠ HORIZONTAL distance, not 3D magnitude. The first version printed the
                    // 3D value and thereby HID the very bug it was built to find: the dead
                    // vertical component inflated dist and tti in the same proportion, so the
                    // ratio looked ~fine while the round crossed 0.9 cells in 13 ticks. The
                    // eye measures horizontal speed; the probe must too.
                    float dist = (o - d).Yto0().magnitude;
                    int tti = TicksToImpactRef(__instance);
                    float actual = tti > 0 ? dist / tti : dist;
                    ABV2Debug.Combat("kinematics " + __instance.def.defName
                        + " horiz " + dist.ToString("0.0") + " tti " + tti
                        + " => " + actual.ToString("0.000") + " tiles/tick vs def "
                        + __instance.def.projectile.SpeedTilesPerTick.ToString("0.000")
                        + " | " + __state.text);
                }
                if (bandO == bandD)
                {
                    return;
                }
                Log.WarningOnce(ABLog.Tag + " SPANNING PROJECTILE: " + __instance.def.defName
                    + " origin " + o + " (band " + bandO + ") -> destination " + d + " (band "
                    + bandD + "), originPath=" + (__state?.text ?? "unknown")
                    + ". A projectile should never fly between bands; report this line.",
                    __instance.def.shortHash ^ 0x2AB41);
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// A MISS MUST STAY ON ITS OWN LEVEL.
    ///
    /// <c>Verb_LaunchProjectile.TryCastShot</c> resolves a failed accuracy roll by calling
    /// <c>ShootLine.ChangeDestToMissWild</c>, which scatters the destination around the
    /// intended cell. On a banded map the scatter is applied to a cell that may be within a
    /// few rows of the band edge, so a wild miss can walk off the top of the level and land
    /// in the GUTTER - the impassable seam that by construction contains nothing and belongs
    /// to no level. The shell then detonates in a strip of dead air the player cannot see.
    ///
    /// Clamping the scattered destination back into the band it started in is the smaller
    /// half of the fix. Recorded band in a prefix rather than recomputed in the postfix
    /// because by then the original destination is gone.
    ///
    /// ⚠⚠ THE BIGGER HALF IS THE SOURCE TRANSLATION IN THE PREFIX, AND IT IS THE ANSWER TO
    /// "projectiles fire straight down/into the ground, especially on rapid-fire weapons".
    /// Vanilla's body does three things with the line: a scatter around Dest, a
    /// CellCanSeeCell(source, dest) check, and - when that fails - a walk along Points()
    /// FROM THE SOURCE that reassigns `dest = item` every step until the first Filled cell.
    /// Our cross-band shoot line spans bands, so:
    ///   * CellCanSeeCell always fails (the sight line crosses the gutter), so the walk
    ///     ALWAYS runs for a cross-band wild miss, and
    ///   * the walk marches through the SHOOTER'S OWN BAND first, so on any map with
    ///     terrain (a Mountainous tile above all) it parks the miss at the first rock or
    ///     wall a few cells from the shooter - which the launch then resolves at the
    ///     shooter's own column. Every wild pellet of a burst appeared to fire into the
    ///     ground at the shooter's feet; rapid-fire weapons wild-miss constantly, which is
    ///     exactly the reported shape.
    /// Moving the SOURCE into the destination's band makes all three steps band-local:
    /// the scatter's Dot rejection regains its intent (it was degenerate against a ±Slot
    /// vector), CellCanSeeCell answers within the target's band, and the blocker walk runs
    /// toward the wild point through the terrain the pellet actually flies over. The source
    /// used is the cell where the shot line ENTERS the target's band (ABShotSolution.entry,
    /// the same cell the launch will emerge from), falling back to the shooter's column only
    /// when there is no crossing. The Source is never read again after this method -
    /// TryCastShot spawned the projectile from it before the wild branch - so the mutation is
    /// contained.
    /// </summary>
    /// <summary>
    /// Records the verb whose TryCastShot is running, so a launch inside it judges overhead
    /// fire and mustCastOnOpenGround by the verb that actually fired (an ability or a
    /// secondary verb included) instead of guessing the equipment's primary verb.
    /// Projectile casts launch inside TryCastShot. Sweeping beams resolve their hit cell there.
    /// A finalizer clears the scope if a cast throws.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_Verb_ABRecordCastingVerb
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(Verb_LaunchProjectile), "TryCastShot");
            yield return AccessTools.DeclaredMethod(typeof(Verb_ShootBeam), "TryCastShot");
            Type ce = ABCECompat.VerbCE;
            MethodInfo m = ce == null ? null : AccessTools.DeclaredMethod(ce, "TryCastShot", Type.EmptyTypes);
            if (m != null)
            {
                yield return m;
            }
        }

        private static void Prefix(Verb __instance)
        {
            ABCombatV2.PushCastingVerb(__instance);
        }

        private static void Postfix(Verb __instance, bool __result)
        {
            if (__result)
            {
                ABCombatV2.RecordSuccessfulShot(__instance);
            }
        }

        private static void Finalizer(Verb __instance)
        {
            ABCombatV2.PopCastingVerb(__instance);
        }
    }

    [HarmonyPatch(typeof(Beam), nameof(Beam.Launch))]
    internal static class Patch_Beam_ABCrossBandMote
    {
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> input)
        {
            MethodInfo makeMote = AccessTools.Method(typeof(MoteMaker), nameof(MoteMaker.MakeInteractionOverlay),
                new[] { typeof(ThingDef), typeof(TargetInfo), typeof(TargetInfo), typeof(Vector3), typeof(Vector3) });
            foreach (CodeInstruction item in input)
            {
                if (item.Calls(makeMote))
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(item).MoveBlocksFrom(item);
                    yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(
                        typeof(Patch_Beam_ABCrossBandMote), nameof(DrawBeam)));
                }
                else
                {
                    yield return item;
                }
            }
        }

        private static MoteDualAttached DrawBeam(ThingDef def, TargetInfo source, TargetInfo target,
            Vector3 offsetA, Vector3 offsetB, Beam beam)
        {
            ABBandMap bands = source.Map == null ? null : ABBands.CompOf(source.Map);
            if (!ABCombatV2.Enabled || bands == null || !bands.Banded
                || bands.BandOf(source.Cell) == bands.BandOf(target.Cell))
            {
                return MoteMaker.MakeInteractionOverlay(def, source, target, offsetA, offsetB);
            }
            Vector3 entry = ABVanillaFlight.OriginRef(beam);
            Vector3 aim = ABVanillaFlight.DestinationRef(beam);
            var entryCell = entry.ToIntVec3();
            if (bands.BandOf(entryCell) != bands.BandOf(beam.Position))
            {
                return null;
            }
            return MoteMaker.MakeInteractionOverlay(def, new TargetInfo(entryCell, source.Map),
                new TargetInfo(beam.Position, source.Map), entry - entryCell.ToVector3Shifted(),
                aim - beam.Position.ToVector3Shifted());
        }
    }

    [HarmonyPatch(typeof(ShootLine), nameof(ShootLine.ChangeDestToMissWild))]
    public static class Patch_ShootLine_ABMissStaysInBand
    {
        /// <summary>Prefix-to-postfix carry: the destination's band (-1 = not banded, do
        /// nothing).</summary>
        public struct MissState
        {
            public int band;
        }

        private static void Prefix(ref ShootLine __instance, Map map, out MissState __state)
        {
            __state.band = -1;
            try
            {
                if (map == null)
                {
                    return; // debug-tool callers pass null; vanilla skips its walk too
                }
                ABBandMap bands = ABBands.CompOf(map);
                if (bands != null && bands.Banded)
                {
                    __state.band = bands.BandOf(__instance.Dest);
                    IntVec3 src = __instance.Source;
                    if (bands.BandOf(src) != __state.band)
                    {
                        Verb verb = ABCombatV2.LaunchVerb(null, null);
                        bool solved = ABCombatV2.TryCastingLine(verb, out ShootLine line, out ABShotSolution sol)
                            && line.Source == src && line.Dest == __instance.Dest;
                        if (!solved)
                        {
                            solved = ABShaft.TrySolve(map, src, __instance.Dest,
                                float.MaxValue, 0f, overheadFire: false, out sol);
                        }
                        IntVec3 from = solved ? sol.entry : bands.Translate(src, __state.band);
                        __instance = new ShootLine(from, __instance.Dest);
                    }
                }
            }
            catch
            {
            }
        }

        private static void Postfix(ref ShootLine __instance, Map map, MissState __state)
        {
            try
            {
                if (__state.band < 0)
                {
                    return;
                }
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded)
                {
                    return;
                }
                IntVec3 dest = __instance.Dest;
                if (bands.BandOf(dest) != __state.band || bands.InGutter(dest))
                {
                    __instance = new ShootLine(__instance.Source,
                        ABCombatV2.ClampIntoBand(map, bands, dest, __state.band));
                }
            }
            catch (Exception e)
            {
                ABGuard.Disable(ABGuard.Combat, e, "V2 wild-miss band clamp");
            }
        }
    }

    /// <summary>
    /// THE SECOND SCATTER PATH, and it is a different method from the first.
    ///
    /// A wild miss (accuracy roll failed) goes through ShootLine.ChangeDestToMissWild; a
    /// FORCED miss - the inherent inaccuracy of a mortar or a rocket - goes through
    /// Verb_LaunchProjectile.GetForcedMissTarget, which offsets currentTarget.Cell by a
    /// RadialPattern entry. Mortar forced-miss radii reach ten cells or more, so a shell aimed
    /// near the top of a band scatters straight over the seam and detonates in the gutter:
    /// impassable dead air that belongs to no level and that the player cannot see.
    ///
    /// ⚠ TWO METHODS, ONE RULE, ONE HELPER. Patching only the wild-miss path (which is what
    /// "a miss" means to a reader) would have left mortars - the weapon class this window is
    /// about - scattering into the seam, and the two paths do not share a line of code.
    /// COUNT THE EMITTERS.
    ///
    /// ⚠ A KNOWN, BOUNDED DEVIATION LIVES NEXT DOOR AND IS DELIBERATELY NOT FIXED.
    /// TryCastShot sizes the forced miss with
    /// <c>VerbUtility.CalculateAdjustedForcedMiss(radius, currentTarget.Cell - caster.Position)</c>,
    /// a RAW offset that measures a Slot across bands - §1's anisotropy trap again. It is left
    /// alone because the function only ever REDUCES the radius, and only below 7 cells: every
    /// mortar has a 29-cell minimum range, which the map-coordinate rule now enforces
    /// horizontally, so no accepted mortar shot can ever be in the reduced band and the patch
    /// would be a no-op. It would bite only a close cross-band shot from a non-overhead
    /// forced-miss weapon (a doomsday rocket through a hole), which scatters slightly wider
    /// than it should. Fixing it needs a latch keyed on nothing reliable, which is a worse
    /// trade than a documented rounding error. Recorded so the next window does not rediscover
    /// it as a bug.
    /// </summary>
    [HarmonyPatch(typeof(Verb_LaunchProjectile), "GetForcedMissTarget")]
    public static class Patch_VerbLaunchProjectile_ABForcedMissStaysInBand
    {
        private static bool Prepare()
        {
            return AccessTools.Method(typeof(Verb_LaunchProjectile), "GetForcedMissTarget")
                != null;
        }

        private static void Postfix(Verb_LaunchProjectile __instance, ref IntVec3 __result)
        {
            try
            {
                Thing caster = __instance?.caster;
                if (caster == null || !caster.Spawned || !__instance.CurrentTarget.IsValid)
                {
                    return;
                }
                Map map = caster.Map;
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded || !ABCombatV2.Enabled)
                {
                    return;
                }
                // The band the shell was AIMED at, which is the one it must land in - not the
                // caster's, because the whole point of the map-coordinate rule is that a
                // mortar can shell another level.
                int band = bands.BandOf(__instance.CurrentTarget.Cell);
                if (bands.BandOf(__result) == band && !bands.InGutter(__result))
                {
                    return;
                }
                IntVec3 before = __result;
                __result = ABCombatV2.ClampIntoBand(map, bands, __result, band);
                ABV2Debug.Combat("forced-miss target " + before + " left band " + band
                    + ", clamped to " + __result);
            }
            catch (Exception e)
            {
                ABGuard.Disable(ABGuard.Combat, e, "V2 forced-miss band clamp");
            }
        }
    }
}

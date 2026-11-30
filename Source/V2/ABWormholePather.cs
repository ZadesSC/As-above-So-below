using System.Reflection;
using System.Text;
using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace AsAboveSoBelow
{
    /// <summary>
    /// Executes crossings selected by native pathfinding (ABNativePortals): the entry hold and
    /// animation, the landing cell on the far side, and resuming the original destination.
    /// </summary>
    public static class ABWormholePather
    {
        private struct Transit
        {
            public LocalTargetInfo realDest;
            public PathEndMode realPeMode;
            public Building_Door near;
            public Building_Door far;
            public bool nativePortal;
        }

        /// <summary>How far from the far anchor a transiting pawn may be set down.</summary>
        internal const int LandingRadius = 2;

        /// <summary>
        /// ⚠⚠ EVERY STATIC HERE IS KEYED BY thingIDNumber, AND THOSE IDS ARE STABLE ACROSS A
        /// SAVE LINEAGE - so without this hook a loaded game inherits the PREVIOUS session's
        /// transit records and they bind straight onto the live pawns that share those ids.
        ///
        /// Reported as "sometimes pawns refuse to move when you load a prior save, until they
        /// complete an action on the level they're on". The record survives the load holding
        /// doors from the discarded map; dropping a Game does not despawn its things, so
        /// `near.Spawned` can still read true and the sweep happily acts on it - hijacking a
        /// pawn toward a destination that belonged to a different session, or overwriting the
        /// transit it is legitimately trying to make. Finishing a local job clears it because
        /// the next segmentation overwrites the entry.
        ///
        /// ⚠ AND "PRIOR SAVE" IS THE TELL, NOT A DETAIL. Loading an EARLIER save rewinds
        /// TicksGame, so `now > expiresAtTick` is false for as long as the rewind lasts and
        /// the 4000-tick self-cleanup - the thing that would otherwise have hidden this bug -
        /// cannot fire at all.
        /// </summary>
        [ABGameReset(0)]
        public static void ResetForNewGame()
        {
            holding.Clear();
            tmpHoldDone.Clear();
            tmpHoldFire.Clear();
            List<Map> list = Current.Game?.Maps;
            for (int num = restoreQueue.Count - 1; num >= 0; num--)
            {
                if (list == null || !list.Contains(restoreQueue[num].Key))
                {
                    restoreQueue.RemoveAt(num);
                }
            }
        }

        // ================================================== §78 the held crossing

        /// <summary>
        /// A transit that has been DECIDED and is now waiting out its entry clip before the
        /// position write. See the banner on BeginCrossing for why this is not the thing
        /// that broke in run #297.
        /// </summary>
        private struct Crossing
        {
            public Pawn pawn;
            public Building_Door near;
            public Building_Door far;
            public LocalTargetInfo realDest;
            public PathEndMode realPeMode;
            public int fireAtTick;
            public IntVec3 holdCell;
            public bool nativePortal;

            /// <summary>The job that owned the pather when the hold started. If it changes,
            /// something else has taken command and this teleport must not happen.</summary>
            public Job job;
        }

        private static readonly Dictionary<int, Crossing> holding =
            new Dictionary<int, Crossing>();

        /// <summary>Held crossings and the animation counters, for the "transit health" dev action.</summary>
        public static string HealthReport(Map map) =>
            "held crossings: " + holding.Count + "\n" + ABStairAnim.CountersLine();

        /// <summary>Whether the pawn is being held at a link for its crossing right now.</summary>
        public static bool IsCrossing(Pawn p) => p != null && holding.ContainsKey(p.thingIDNumber);

        private static readonly List<int> tmpHoldDone = new List<int>();

        private static readonly List<Crossing> tmpHoldFire = new List<Crossing>();

        /// <summary>Hard ceiling on a hold. Longer than any clip; if this ever fires,
        /// something stopped ticking and finishing late beats never finishing.</summary>
        private const int MaxHoldTicks = 300;


        /// <summary>
        /// Per-tick sweep: finish held crossings, restore crossings from a save, and free pawns
        /// that were saved mid-crossing.
        /// </summary>
        [ABGameTick(70)]
        public static void TickTransits()
        {
            ABStairAnim.Sweep();
            TickCrossings();
            DrainRestoreQueue();
            ReconcileAfterLoad();
        }

        /// <summary>
        /// Where a transiting pawn should land on the far side.
        ///
        /// NOT simply the far anchor's own cell. Every transit used to teleport onto that one
        /// cell, so whenever two or more pawns crossed at around the same time they stacked on
        /// top of each other and read as a "clump" at the stairs - and because the anchor is a
        /// Building_Door subclass, a pawn parked on it is standing in a doorway, blocking the
        /// next arrival and any normal traffic through the stairwell. A single drafted pawn
        /// never showed it, which is exactly why it survived this long.
        ///
        /// PREFER THE ANCHOR ITSELF whenever it is free, and only step aside when it is not.
        ///
        /// The first version of this did the opposite - it excluded the anchor outright to
        /// stop pawns stacking - and that made things worse. The anchor is a Building_Door,
        /// which can only be entered from its four CARDINAL neighbours, so landing pawns
        /// beside it drops them straight into the approach lane. Two or three arrivals
        /// standing there wall the stairwell off, and following pawns jam on a corner and
        /// re-path the same failing route indefinitely.
        ///
        /// Landing ON the door is what vanilla door traffic does: a pawn occupies the cell
        /// for a moment and immediately walks on, because Carry re-issues its path. Stacking
        /// is only a risk while the cell is genuinely occupied, which is exactly the case the
        /// fallback handles.
        ///
        /// ⚠⚠ §85 SUPERSEDES THE PARAGRAPHS ABOVE FOR STAIRS, GRAND STAIRS AND LADDERS, and
        /// they are kept because they are still the reasoning for the elevator and for every
        /// fallback below. Both of the earlier answers - "the anchor" and "a cell near it" -
        /// were arguing about WHERE AROUND the building to stand, and the real answer was in
        /// the art all along: come out of the opening. `far.Position` is a cell INSIDE a
        /// multi-cell Building_Door, so an arrival parked there pays a door's path cost and
        /// reads as standing in the middle of the staircase; the random-near fallback put
        /// pawns at the SIDES, across a handrail. Field report, with a picture: land on the
        /// tile in front of whichever way the stairs open.
        ///
        /// The ordered candidates are all IN FRONT OF, or ON, the open edge - never beside
        /// it. Only when every one of them is taken does this fall through to the old
        /// anchor-then-anywhere behaviour, which is the crowd case and wants a body-shaped
        /// answer more than a pretty one.
        /// </summary>
        private static IntVec3 PickLandingCell(Building_Door far)
        {
            IntVec3 anchor = far.Position;
            Map map = far.Map;
            if (map == null)
            {
                return anchor;
            }
            if (ABLinkApproach.TryGet(far, out ABApproach a))
            {
                IntVec3 front = ApproachLanding(map, far, a);
                if (front.IsValid)
                {
                    return front;
                }
            }
            if (anchor.GetFirstPawn(map) == null)
            {
                return anchor;
            }
            // Occupied: step aside, but stay in the same band so a landing can never be
            // placed into the gutter or through a seam.
            if (CellFinder.TryFindRandomCellNear(anchor, map, LandingRadius,
                    c => c.InBounds(map)
                         && c != anchor
                         && c.Standable(map)
                         && c.GetFirstPawn(map) == null
                         && ABBands.SameBand(map, c, anchor),
                    out IntVec3 spot))
            {
                return spot;
            }
            return anchor;
        }

        private static IntVec3 LandingCell(Pawn pawn, Building_Door far)
        {
            IntVec3 landing = PickLandingCell(far);
            Map map = far.Map;
            if (map == null || !ABStairAnim.TryPortalDelay(far, out _)
                || !ABLinkApproach.TryGet(far, out ABApproach approach))
            {
                return landing;
            }

            CellRect footprint = far.OccupiedRect();
            TraverseParms traverse = TraverseParms.For(pawn, Danger.Deadly, TraverseMode.ByPawn);
            bool forbidAware = ABBandComponents.RespectsForbiddenDoors(pawn);
            int Component(IntVec3 cell) => ABBandComponents.ComponentOf(map, cell, forbidAware);

            bool Reachable(IntVec3 from, IntVec3 to)
            {
                // Synthetic stair links and diagonal corners can make region reachability
                // optimistic. Landing must be connected by walkable cells on this floor.
                int component = Component(from);
                return component >= 0 && component == Component(to)
                    && map.reachability.CanReach(from, to, PathEndMode.OnCell, traverse);
            }

            bool CanStandOutside(IntVec3 cell) => cell.Standable(map)
                && cell.GetEdifice(map) is not Building_Door;

            bool UsableExit(IntVec3 cell) => !footprint.Contains(cell)
                && Reachable(approach.mouth, cell) && CanStandOutside(cell);

            IntVec3 exit = UsableExit(approach.outside) ? approach.outside : IntVec3.Invalid;
            if (!exit.IsValid)
            {
                // A corner ladder may open into the room along another edge of its footprint.
                IntVec3 side = new IntVec3(approach.outward.z, 0, approach.outward.x);
                for (int distance = 1; distance <= LandingRadius && !exit.IsValid; distance++)
                {
                    IntVec3 right = approach.outside + side * distance;
                    IntVec3 left = approach.outside - side * distance;
                    if (UsableExit(right))
                        exit = right;
                    else if (UsableExit(left))
                        exit = left;
                }
            }

            if (!exit.IsValid)
            {
                // A doorway or sandbags can be the only way out. Follow reachable
                // pass-through cells until there is room to stand clear of the footprint.
                Queue<IntVec3> boundary = new Queue<IntVec3>();
                HashSet<IntVec3> visited = new HashSet<IntVec3>();
                foreach (IntVec3 cell in footprint)
                    foreach (IntVec3 direction in GenAdj.CardinalDirections)
                        boundary.Enqueue(cell + direction);

                while (boundary.Count > 0)
                {
                    IntVec3 cell = boundary.Dequeue();
                    if (footprint.Contains(cell) || !visited.Add(cell) || !Reachable(approach.mouth, cell))
                        continue;
                    if (CanStandOutside(cell))
                    {
                        exit = cell;
                        break;
                    }

                    if (cell.GetEdifice(map) is Building_Door door
                        && (door.IsForbiddenToPass(pawn) || !(door.Open || door.PawnCanOpen(pawn))))
                        continue;
                    foreach (IntVec3 direction in GenAdj.CardinalDirections)
                        boundary.Enqueue(cell + direction);
                }
            }

            if (!exit.IsValid)
            {
                // No usable exit outside the footprint: a far end sealed in rock, or a front the player walled off.
                // Refusing here (as the AASB Landing Safety rule this came from did) made the transit cancel the job
                // as Incompletable, and region reachability, which counts the link's own cells, offered the same job
                // again at once - a loop. Land ON this far link's own footprint instead: the mouth if free, then any
                // free footprint cell, else the mouth. Never a cell outside the footprint, so an arrival is still
                // never set down across a wall. Vanilla lets a pawn work adjacent tiles from a door cell, so it can
                // dig or deconstruct its way out from here.
                FootprintLandings++;
                if (approach.mouth.GetFirstPawn(map) == null)
                    return approach.mouth;
                foreach (IntVec3 cell in footprint)
                {
                    if (cell != approach.mouth && cell.InBounds(map) && cell.Walkable(map)
                        && cell.GetFirstPawn(map) == null)
                        return cell;
                }
                return approach.mouth;
            }
            bool CanLand(IntVec3 cell) => Reachable(exit, cell)
                && (footprint.Contains(cell) || CanStandOutside(cell));
            if (CanLand(landing))
                return landing;

            bool FreeReachable(IntVec3 cell) => CanLand(cell) && cell.GetFirstPawn(map) == null;

            if (FreeReachable(exit))
                return exit;
            if (FreeReachable(approach.mouth))
                return approach.mouth;
            if (FreeReachable(far.Position))
                return far.Position;

            for (int distance = 1; distance <= LandingRadius; distance++)
            {
                for (int x = -distance; x <= distance; x++)
                {
                    for (int z = -distance; z <= distance; z++)
                    {
                        IntVec3 cell = far.Position + new IntVec3(x, 0, z);
                        if (Math.Max(Math.Abs(x), Math.Abs(z)) == distance && FreeReachable(cell))
                            return cell;
                    }
                }
            }

            // A crowded exit may temporarily share the mouth.
            return Reachable(exit, approach.mouth) ? approach.mouth : exit;
        }

        /// <summary>Arrivals set down on the far footprint because it had no usable exit (runtime only, not
        /// saved; counted only when a crossing lands, never per tick). Read by the scenario tests.</summary>
        public static int FootprintLandings;

        private static void CancelBlockedLanding(Pawn pawn)
        {
            ABStairAnim.Clear(pawn);
            pawn.pather?.StopDead();
            pawn.jobs?.EndCurrentJob(JobCondition.Incompletable, false);
        }

        /// <summary>Scratch for ApproachLanding. Never held across a call.</summary>
        private static readonly List<IntVec3> tmpLanding = new List<IntVec3>();

        /// <summary>
        /// The best free cell at the far link's opening, or Invalid when the whole mouth is
        /// blocked or occupied.
        ///
        /// Order: the tagged tile in front of the opening, then the rest of that outside
        /// edge working outwards from it, then the mouth cell itself, then the rest of the
        /// open edge ON the footprint. A pawn set down on the footprint is no worse than what
        /// shipped for eight windows, and it is still at the opening rather than beside it.
        ///
        /// ⚠ STANDABLE OUTSIDE, WALKABLE ON THE FOOTPRINT. The link is a Building_Door and
        /// its passability is PassThroughOnly, so GenGrid.Standable is FALSE for every cell
        /// of its own footprint - testing Standable there would reject the mouth of every
        /// link in the game (the same trap EntryCellFor documents). Outside the footprint the
        /// test must be Standable, because a Walkable-but-not-Standable cell out there is
        /// somebody ELSE's doorway, and parking an arrival in it is the jam this is trying to
        /// stop.
        /// </summary>
        private static IntVec3 ApproachLanding(Map map, Building_Door far, ABApproach a)
        {
            CellRect r = far.OccupiedRect();
            // 90 degrees from outward: the run of the open edge.
            IntVec3 lateral = new IntVec3(a.outward.z, 0, a.outward.x);
            tmpLanding.Clear();
            tmpLanding.Add(a.outside);
            for (int i = 1; i <= 2; i++)
            {
                IntVec3 p = a.outside + lateral * i;
                if (r.Contains(p - a.outward))
                {
                    tmpLanding.Add(p);
                }
                IntVec3 q = a.outside - lateral * i;
                if (r.Contains(q - a.outward))
                {
                    tmpLanding.Add(q);
                }
            }
            int outsideCount = tmpLanding.Count;
            tmpLanding.Add(a.mouth);
            for (int i = 1; i <= 2; i++)
            {
                IntVec3 p = a.mouth + lateral * i;
                if (r.Contains(p))
                {
                    tmpLanding.Add(p);
                }
                IntVec3 q = a.mouth - lateral * i;
                if (r.Contains(q))
                {
                    tmpLanding.Add(q);
                }
            }
            IntVec3 found = IntVec3.Invalid;
            for (int i = 0; i < tmpLanding.Count; i++)
            {
                IntVec3 c = tmpLanding[i];
                if (!c.InBounds(map)
                    || c.GetFirstPawn(map) != null
                    || !(i < outsideCount ? c.Standable(map) : c.Walkable(map))
                    // A landing may never cross a seam: the cell in front of a link built
                    // flush against a band edge is another level entirely.
                    || !ABBands.SameBand(map, c, far.Position))
                {
                    continue;
                }
                found = c;
                break;
            }
            tmpLanding.Clear();
            return found;
        }

        internal static void CancelSupersededNativeCrossing(Pawn pawn, LocalTargetInfo destination, PathEndMode endMode)
        {
            if (pawn == null || !holding.TryGetValue(pawn.thingIDNumber, out Crossing crossing)
                || !crossing.nativePortal)
                return;

            if (crossing.job == pawn.CurJob && crossing.realDest == destination && crossing.realPeMode == endMode)
                return;

            holding.Remove(pawn.thingIDNumber);
            ABStairAnim.Clear(pawn);
                    }

        internal static void CarryNative(Pawn pawn, Building_Door near, Building_Door far,
            LocalTargetInfo destination, PathEndMode endMode)
        {
            Carry(pawn, new Transit
            {
                near = near,
                far = far,
                realDest = destination,
                realPeMode = endMode,
                nativePortal = true
            });
        }


        /// <summary>
        /// Either start the §78 hold - the pawn stays where it is and plays the entry clip -
        /// or carry instantly, which is precisely what this method did before §78 and is
        /// still what happens whenever there is no clip to play.
        /// </summary>
        private static void Carry(Pawn pawn, Transit t)
        {
            // Stop tracking: the pawn's NEXT arrival (at the real destination, just after
            // this) would otherwise trip the ARRIVED-NO-PENDING diagnostic and read as a
            // failure when it is simply the journey finishing normally. Done here rather
            // than in CarryNow so it happens once, whichever route the crossing takes.
                        if (BeginCrossing(pawn, t))
            {
                return;
            }
            CarryNow(pawn, t);
        }

        /// <summary>
        /// Hold the pawn at the stairwell for the length of its entry clip, then teleport.
        /// Returns false when no hold was started, in which case the caller must carry now.
        ///
        /// The crossing decision is already final when this runs (native routing chose the link inside
        /// the path), so the hold only defers the MOVE: StopDead ends the path, and what remains is a
        /// plain timer that owns one thing, the position write. That timer cannot decline to fire:
        /// every exit from TickCrossings either teleports or abandons, and MaxHoldTicks backstops both.
        ///
        /// ⚠ STOPDEAD, NOT A SUPPRESSED ARRIVAL. StopDead releases the path and clears
        /// `moving` WITHOUT notifying the JobDriver, so the toil that completes on
        /// ToilCompleteMode.PatherArrival simply waits - no arrival is fired at the
        /// stairwell, so no toil completes in the wrong place, and because `moving` is false
        /// PatherTick never re-tests AtDestinationPosition and there is no per-tick loop.
        /// That IS the difference: #297 deferred the DECISION, this defers the MOVE.
        ///
        /// ⚠ THE STAGGER IS BELT TO STOPDEAD'S BRACES, and it is aspirational per pawn
        /// (StaggerDurationFactor, Anomaly awoken corpses). If a pawn steps away,
        /// TickCrossings replans a native route and advances a legacy crossing early.
        /// </summary>
        private static bool BeginCrossing(Pawn pawn, Transit t)
        {
            if (pawn == null || !pawn.Spawned || t.near == null || t.far == null)
            {
                return false;
            }

            ABBandMap aBBandMap = ABBands.CompOf(pawn.Map);
            if (aBBandMap == null || !aBBandMap.Banded)
            {
                return false;
            }

            if (holding.TryGetValue(pawn.thingIDNumber, out var value) && value.near == t.near && value.far == t.far)
            {
                value.job = pawn.CurJob;
                value.realDest = t.realDest;
                value.realPeMode = t.realPeMode;
                value.nativePortal = t.nativePortal;
                if (t.nativePortal)
                    pawn.pather?.StopDead();
                holding[pawn.thingIDNumber] = value;
                return true;
            }

            if (!ABStairAnim.Begin(pawn, t.near, t.far, aBBandMap.BandOf(t.near.Position), aBBandMap.BandOf(t.far.Position), out var entryTicks) || entryTicks <= 0)
            {
                return false;
            }

            pawn.pather?.StopDead();
            pawn.stances?.stagger?.StaggerFor(entryTicks, 0f);
            holding[pawn.thingIDNumber] = new Crossing
            {
                pawn = pawn,
                near = t.near,
                far = t.far,
                realDest = t.realDest,
                realPeMode = t.realPeMode,
                fireAtTick = Find.TickManager.TicksGame + entryTicks,
                holdCell = pawn.Position,
                nativePortal = t.nativePortal,
                job = pawn.CurJob
            };
            ABV2Debug.Transit("HOLDING " + pawn.LabelShort + " at " + pawn.Position.ToString() + " for " + entryTicks + "t (entry clip) before " + t.far.Position.ToString());
            return true;
        }

        /// <summary>
        /// Age every held crossing. Collect-then-act: CarryNow calls StartPath, which can start
        /// another crossing and so write `holding` during the enumeration.
        /// </summary>
        private static void TickCrossings()
        {
            if (holding.Count == 0 || Find.TickManager == null)
            {
                return;
            }

            int ticksGame = Find.TickManager.TicksGame;
            tmpHoldDone.Clear();
            tmpHoldFire.Clear();
            foreach (KeyValuePair<int, Crossing> item in holding)
            {
                Crossing value = item.Value;
                Pawn pawn = value.pawn;
                if (pawn == null || !pawn.Spawned || pawn.Dead || value.near == null || value.far == null || !value.near.Spawned || !value.far.Spawned)
                {
                    tmpHoldDone.Add(item.Key);
                    ABStairAnim.Clear(pawn);
                    if (pawn != null && pawn.Spawned && !pawn.Dead && pawn.CurJob == value.job)
                    {
                        ABV2Debug.Transit("HOLD ABANDONED for " + pawn.LabelShort + " (anchor lost mid-clip); ending job");
                        pawn.jobs?.EndCurrentJob(JobCondition.Incompletable);
                    }

                    continue;
                }

                // BeginCrossing updates a hold only when the new job has actually
                // requested the same connector pair. A cancelled or unrelated job has
                // no authority to move the pawn or reuse the old final destination.
                if (pawn.CurJob != value.job)
                {
                    tmpHoldDone.Add(item.Key);
                    ABStairAnim.Clear(pawn);
                    ABV2Debug.Transit("HOLD CANCELLED for " + pawn.LabelShort + " (job changed mid-clip); no teleport");
                    continue;
                }

                int ticksRemaining = value.fireAtTick - ticksGame;
                if (ticksRemaining <= 0 || ticksRemaining > MaxHoldTicks || pawn.Position != value.holdCell)
                {
                    tmpHoldDone.Add(item.Key);
                    tmpHoldFire.Add(value);
                }
            }

            foreach (int pawnId in tmpHoldDone)
            {
                holding.Remove(pawnId);
            }

            foreach (Crossing crossing in tmpHoldFire)
            {
                try
                {
                    Pawn pawn = crossing.pawn;
                    if (crossing.nativePortal)
                    {
                        if (!pawn.Spawned || pawn.Dead || pawn.CurJob != crossing.job)
                            continue;

                        if (pawn.Position != crossing.holdCell)
                        {
                            ABStairAnim.Clear(pawn);
                                                        ABNativePortals.Replan(pawn, crossing.realDest, crossing.realPeMode);
                            continue;
                        }
                    }
                    CarryNow(crossing.pawn, new Transit
                    {
                        near = crossing.near,
                        far = crossing.far,
                        realDest = crossing.realDest,
                        realPeMode = crossing.realPeMode,
                        nativePortal = crossing.nativePortal,
                    });
                }
                catch (Exception error)
                {
                    Log.ErrorOnce(ABLog.Tag + " V2: held carry threw for " + crossing.pawn.LabelShortCap
                        + ": " + error, crossing.pawn.thingIDNumber ^ 0x2D6E2FE0);
                    crossing.pawn.jobs?.EndCurrentJob(JobCondition.Errored);
                }
            }

            tmpHoldDone.Clear();
            tmpHoldFire.Clear();
        }

        /// <summary>The position write and everything downstream of it. Reached either
        /// straight from Carry (no clip) or from TickCrossings when the hold expires.</summary>
        private static void CarryNow(Pawn pawn, Transit t)
        {
            if (t.nativePortal && !ABNativePortals.CanCarry(pawn, t.near, t.far))
            {
                ABStairAnim.Clear(pawn);
                                ABNativePortals.Replan(pawn, t.realDest, t.realPeMode);
                return;
            }
            IntVec3 landing = LandingCell(pawn, t.far);
            if (!landing.IsValid)
            {
                CancelBlockedLanding(pawn);
                return;
            }
            ABV2Debug.Transit("TRANSITED " + pawn.LabelShort + " " + t.near.Position
                + " -> " + landing + " (anchor " + t.far.Position + ")"
                + "; resuming to " + t.realDest.Cell);
            pawn.Position = landing;
            pawn.Notify_Teleported(false, true);
            // Walking through a door reveals what is on the other side of it. The transit is
            // a teleport, so neither vanilla's door hook nor anything else fires here - see
            // ABFogReveal.RevealArrival for why both halves of the vanilla path miss.
            ABFogReveal.RevealArrival(pawn, landing);
            CarryRopees(pawn, t.near, landing);
            // Cosmetic only, and deliberately AFTER the move: flips the §78 clip to its
            // emerge half, anchored on the FAR link's own axis and art offset. Never a gate
            // on the carry itself. See the banner on ABStairAnim.
            ABStairAnim.NotifyCarried(pawn, t.far, landing);
            // A camera locked to this pawn (Perspective Shift avatar, follow-selected)
            // treats its transit as the player's own level change. No-op for everyone else.
            ABBandView.FollowTransit(pawn);
                        // The real destination was captured when the trip STARTED, and the walk to the
            // stairwell takes time - the target can die, be hauled away or be deconstructed
            // in the meantime. Resuming onto a destroyed thing makes vanilla log
            // "pathing to destroyed thing" and fail the pather.
            bool destGone = t.realDest.HasThing
                && (t.realDest.ThingDestroyed || !t.realDest.Thing.Spawned);
            if (destGone)
            {
                // Land at the far anchor and let the job re-evaluate from there.
                ABV2Debug.Transit("  destination gone mid-transit; stopping at " + t.far.Position);
                pawn.jobs?.EndCurrentJob(JobCondition.Incompletable);
            }
            else if (t.realDest.IsValid)
            {
                // ⚠⚠ NO "ALREADY THERE" SHORTCUT HERE. EVERY EXIT FROM THIS METHOD MUST
                // EITHER RE-DISPATCH THE PATHER OR END THE JOB.
                //
                // This used to be guarded with `&& !pawn.Position.Equals(t.realDest.Cell)`,
                // on the reasonable-sounding grounds that a pawn standing on its destination
                // has nothing left to walk. It does not - but its JOB has not been told.
                // Notify_Teleported above runs Pawn_PathFollower.Notify_Teleported_Int ->
                // StopDead(), which releases the path and sets moving=false WITHOUT
                // notifying the JobDriver. A toil with ToilCompleteMode.PatherArrival is
                // completed only by a pushed Notify_PatherArrived, so skipping the dispatch
                // left a live job on a dead pather: the pawn stood at the stairwell forever
                // and only a draft/undraft (jobs.StopAll) freed it.
                //
                // It fired exactly when realDest IS the far anchor, because LandingCell then
                // preferred the anchor's own cell whenever it was free - i.e. every "go down
                // the stairs" order, which is how it was reported. Reported for mechs, but
                // nothing here is mech-specific; any pawn ordered onto a stairwell could hang.
                //
                // ⚠ §85 MADE THAT CASE RARER, NOT GONE, AND THE GUARD MUST STAY. Arrivals now
                // land in FRONT of the opening, so a pawn ordered onto the stairs usually has
                // one real step left to walk - but the fallback chain can still return the
                // anchor when the whole mouth is blocked, and that is the exact shape that
                // wedged. A landing that happens to equal the destination must keep going
                // through StartPath.
                //
                // Handing the case to vanilla is both shorter and more correct: StartPath
                // opens with `if (AtDestinationPosition()) { PatherArrived(); return; }`, so
                // an already-arrived pawn gets a REAL arrival - through our own PatherArrived
                // prefix, which no-ops because the record was already removed in phase 2 -
                // and the toil completes. An unreachable destination becomes PatherFailed,
                // which ends the job honestly instead of wedging it.
                pawn.pather?.StartPath(t.realDest, t.realPeMode);
            }
            else
            {
                // Unreachable in practice (a crossing only records a valid destination) but
                // it must not become a third silent exit if that ever changes.
                ABV2Debug.Transit("  destination no longer valid; ending job at " + landing);
                pawn.jobs?.EndCurrentJob(JobCondition.Incompletable);
            }
        }

        private static void CarryRopees(Pawn pawn, Building_Door near, IntVec3 landing)
        {
            List<Pawn> list = pawn?.roping?.Ropees;
            if (list == null || list.Count == 0 || near == null || !near.Spawned)
            {
                return;
            }

            Map map = pawn.Map;
            for (int i = 0; i < list.Count; i++)
            {
                Pawn pawn2 = list[i];
                if (pawn2 != null && pawn2 != pawn && pawn2.Spawned && pawn2.Map == map && pawn2.Position.InHorDistOf(near.Position, 4f) && CellFinder.TryFindRandomCellNear(landing, map, 2, (IntVec3 c) => c.InBounds(map) && c.Standable(map) && c.GetFirstPawn(map) == null && ABBands.SameBand(map, c, landing), out var result))
                {
                    ABV2Debug.Transit($"  ropee {pawn2.LabelShort} carried with {pawn.LabelShort} -> {result}");
                    pawn2.Position = result;
                    pawn2.Notify_Teleported(endCurrentJob: false);
                    ABFogReveal.RevealArrival(pawn2, result);
                }
            }
        }

        private static void ReconcileAfterLoad()
        {
            if (reconcileQueue.Count == 0)
            {
                return;
            }

            int num = 0;
            try
            {
                for (int i = 0; i < reconcileQueue.Count; i++)
                {
                    Map map = reconcileQueue[i];
                    if (map == null || !ABBands.Banded(map))
                    {
                        continue;
                    }

                    IReadOnlyList<Pawn> allPawnsSpawned = map.mapPawns.AllPawnsSpawned;
                    for (int j = 0; j < allPawnsSpawned.Count; j++)
                    {
                        try
                        {
                            Pawn pawn = allPawnsSpawned[j];
                            if (pawn != null && pawn.Spawned && pawn.health != null && !pawn.Dead && !pawn.Downed && pawn.pather != null && !pawn.pather.Moving && pawn.jobs != null && pawn.CurJob != null && pawn.jobs.curDriver != null && ABStuckWatchdog.CurToilMode(pawn) == ToilCompleteMode.PatherArrival && (pawn.stances == null || !pawn.stances.FullBodyBusy) && !WantsNextToil(pawn.jobs.curDriver))
                            {
                                ABV2Debug.Transit("LOAD-RECONCILE " + pawn.LabelShort + " at " + pawn.Position.ToString() + ": stopped pather under a PatherArrival toil (" + (pawn.CurJob.def?.defName ?? "job") + "); ending the job so it re-plans");
                                pawn.jobs.EndCurrentJob(JobCondition.InterruptForced);
                                num++;
                            }
                        }
                        catch (Exception ex)
                        {
                            Log.WarningOnce("[As above, So below] load reconcile skipped a pawn: " + ex.Message, 11218507);
                        }
                    }
                }
            }
            finally
            {
                reconcileQueue.Clear();
            }

            if (num > 0)
            {
                Log.Message("[As above, So below] freed " + num + " pawn(s) saved mid-crossing.");
            }
        }

        private static bool WantsNextToil(JobDriver driver)
        {
            if (driver == null || WantBeginNextToilField == null)
            {
                return false;
            }

            try
            {
                object value = WantBeginNextToilField.GetValue(driver);
                bool flag = default;
                int num;
                if (value is bool)
                {
                    flag = (bool)value;
                    num = 1;
                }
                else
                {
                    num = 0;
                }

                return (byte)((uint)num & (flag ? 1u : 0u)) != 0;
            }
            catch
            {
                return false;
            }
        }

        private static void DrainRestoreQueue()
        {
            if (restoreQueue.Count == 0)
            {
                return;
            }

            int num = 0;
            for (int i = 0; i < restoreQueue.Count; i++)
            {
                Map key = restoreQueue[i].Key;
                List<TransitRecord> value = restoreQueue[i].Value;
                for (int j = 0; j < value.Count; j++)
                {
                    TransitRecord transitRecord = value[j];
                    if (transitRecord?.pawn == null || !transitRecord.pawn.Spawned
                        || transitRecord.pawn.Map != key || !transitRecord.realDest.IsValid)
                        continue;

                    Pawn_PathFollower pather = transitRecord.pawn.pather;
                    Job curJob = transitRecord.pawn.CurJob;
                    if (transitRecord.resumeJobId >= 0)
                    {
                        // An animated native crossing stops its pather. Resume the saved
                        // order through vanilla so the loaded grid and permissions decide.
                        if (pather != null && !pather.Moving && curJob?.loadID == transitRecord.resumeJobId)
                        {
                            ABNativePortals.Replan(transitRecord.pawn, transitRecord.realDest, transitRecord.realPeMode);
                            num++;
                        }
                        continue;
                    }
                }
            }

            restoreQueue.Clear();
            if (num > 0)
            {
                ABV2Debug.Transit("RESTORED " + num + " transit record(s) from the save");
            }
        }

        public static void QueueRestore(Map map, List<TransitRecord> records)
        {
            if (map == null)
            {
                return;
            }

            for (int num = restoreQueue.Count - 1; num >= 0; num--)
            {
                if (restoreQueue[num].Key == map)
                {
                    restoreQueue.RemoveAt(num);
                }
            }

            if (records != null && records.Count > 0)
            {
                restoreQueue.Add(new KeyValuePair<Map, List<TransitRecord>>(map, records));
            }

            if (!reconcileQueue.Contains(map))
            {
                reconcileQueue.Add(map);
            }
        }

        public static List<TransitRecord> CollectForSave(Map map)
        {
            List<TransitRecord> list = new List<TransitRecord>();
            if (map == null)
                return list;

            foreach (Crossing crossing in holding.Values)
            {
                Pawn pawn = crossing.pawn;
                if (!crossing.nativePortal || pawn == null || !pawn.Spawned || pawn.Map != map
                    || pawn.CurJob != crossing.job || crossing.job == null || crossing.job.loadID < 0
                    || pawn.pather.Moving || !crossing.realDest.IsValid)
                    continue;

                list.Add(new TransitRecord
                {
                    pawn = pawn,
                    realDest = crossing.realDest,
                    realPeMode = crossing.realPeMode,
                    resumeJobId = crossing.job.loadID
                });
            }
            return list;
        }


        private static readonly FieldInfo WantBeginNextToilField = AccessTools.Field(typeof(JobDriver), "wantBeginNextToil");

        private static readonly List<Map> reconcileQueue = new List<Map>();

        private static readonly List<KeyValuePair<Map, List<TransitRecord>>> restoreQueue = new List<KeyValuePair<Map, List<TransitRecord>>>();

        public sealed class TransitRecord : IExposable
        {
            public Pawn pawn;
            public LocalTargetInfo realDest = LocalTargetInfo.Invalid;
            public PathEndMode realPeMode = PathEndMode.OnCell;
            public int resumeJobId = -1;
            public void ExposeData()
            {
                Scribe_References.Look(ref pawn, "pawn");
                Scribe_TargetInfo.Look(ref realDest, "realDest");
                Scribe_Values.Look(ref realPeMode, "realPeMode", PathEndMode.OnCell);
                Scribe_Values.Look(ref resumeJobId, "resumeJobId", -1);
            }
        }

    }

    [HarmonyPatch(typeof(Pawn_PathFollower), nameof(Pawn_PathFollower.StartPath))]
    public static class Patch_PathFollower_ABStartPath
    {
        private static void Prefix(Pawn ___pawn, ref LocalTargetInfo dest, ref PathEndMode peMode)
        {
            try
            {
                ABWormholePather.CancelSupersededNativeCrossing(___pawn, dest, peMode);
            }
            catch (Exception ex)
            {
                Log.Error("[As above, So below] V2: StartPath crossing check threw: " + ex);
            }
        }

    }

}

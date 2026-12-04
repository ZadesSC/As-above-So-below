using System.Reflection;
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
        /// <summary>
        /// Clear held crossings when replacing the game. Pawn IDs survive a reload,
        /// but a hold belongs to its original pawn, job, and map instances.
        /// </summary>
        [ABGameReset(0)]
        public static void ResetForNewGame()
        {
            holding.Clear();
            crossingsToTick.Clear();
            List<Map> list = Current.Game?.Maps;
            for (int num = restoreQueue.Count - 1; num >= 0; num--)
            {
                if (list == null || !list.Contains(restoreQueue[num].Key))
                {
                    restoreQueue.RemoveAt(num);
                }
            }
        }

        private sealed class Crossing
        {
            public Pawn pawn;
            public ABNativePortals.Link link;
            public LocalTargetInfo realDest;
            public PathEndMode realPeMode;
            public int nodesLeft;
            public bool wasDowned;
            public int fireAtTick;
            public int retryYieldAtTick;
            public IntVec3 yieldCell = IntVec3.Invalid;
            public Crossing yieldTo;

            // Job instances are pooled. A held edge belongs to one order.
            public int? jobId;

            public bool HasCurrentJob => pawn.CurJob?.loadID == jobId;
        }

        private const int YieldRetryTicks = 30;

        private static readonly Dictionary<int, Crossing> holding = new Dictionary<int, Crossing>();
        private static readonly List<Crossing> crossingsToTick = new List<Crossing>();

        public static string HealthReport(Map map) =>
            "held crossings: " + holding.Count + "\n" + ABStairAnim.CountersLine();

        public static bool IsCrossing(Pawn p) => p != null && holding.ContainsKey(p.thingIDNumber);

        [ABGameTick(70)]
        public static void TickTransits()
        {
            ABStairAnim.Sweep();
            TickCrossings();
            DrainRestoreQueue();
            ReconcileAfterLoad();
        }

        internal static bool AllowStartPath(Pawn pawn, LocalTargetInfo destination, PathEndMode endMode)
        {
            if (pawn == null || !holding.TryGetValue(pawn.thingIDNumber, out Crossing crossing))
                return true;

            if (!pawn.Spawned || pawn.Dead || pawn.pather == null)
            {
                Discard(crossing);
                return true;
            }

            if (crossing.HasCurrentJob)
            {
                if (endMode == PathEndMode.ClosestTouch || endMode == PathEndMode.InteractionCell)
                    destination = (LocalTargetInfo)GenPath.ResolvePathMode(pawn, destination.ToTargetInfo(pawn.Map), ref endMode);
                if (crossing.realDest == destination && crossing.realPeMode == endMode
                    && (crossing.yieldCell.IsValid || RetainsRoute(crossing)))
                    return !crossing.yieldCell.IsValid;
                if (crossing.yieldCell.IsValid && destination == (LocalTargetInfo)crossing.yieldCell
                    && endMode == PathEndMode.OnCell)
                    return true;
            }

            if (crossing.yieldCell.IsValid || RetainsRoute(crossing))
                pawn.pather.StopDead();
            Discard(crossing);
            return true;
        }

        private static bool RetainsRoute(Crossing crossing)
        {
            Pawn pawn = crossing.pawn;
            if (!pawn.Spawned || pawn.Dead || pawn.pather is not Pawn_PathFollower pather)
                return false;

            PawnPath path = pather.curPath;
            return pather.Moving && pather.Destination == crossing.realDest && pather.curPathRequest == null
                && pather.nextCell == crossing.link.Entry && path != null && path.NodesLeftCount == crossing.nodesLeft
                && path.Peek(0) == crossing.link.Entry && path.Peek(1) == crossing.link.Exit;
        }

        internal static bool PausesNativePath(Pawn pawn) =>
            holding.TryGetValue(pawn.thingIDNumber, out Crossing crossing)
            && !crossing.yieldCell.IsValid && RetainsRoute(crossing);

        private static bool SavesOriginalOrder(Crossing crossing) =>
            crossing.HasCurrentJob && crossing.jobId is >= 0 && crossing.realDest.IsValid
            && (crossing.yieldCell.IsValid || RetainsRoute(crossing));

        internal static bool DefersPathOnLoad(Pawn pawn) =>
            holding.TryGetValue(pawn.thingIDNumber, out Crossing crossing) && SavesOriginalOrder(crossing);

        private static void Discard(Crossing crossing)
        {
            holding.Remove(crossing.pawn.thingIDNumber);
            ABStairAnim.Clear(crossing.pawn);
        }

        internal static void NotifyDespawned(Pawn pawn)
        {
            // Vanilla stops the job and disposes the path before removing the follower.
            // Clear the crossing even if the pawn respawns before the next world tick.
            holding.Remove(pawn.thingIDNumber);
            ABStairAnim.Clear(pawn);
        }

        internal static void CarryNative(Pawn pawn, ABNativePortals.Link link,
            LocalTargetInfo destination, PathEndMode endMode)
        {
            if (holding.TryGetValue(pawn.thingIDNumber, out Crossing previous))
                Discard(previous);

            ABNativePortals.ParkAtMouth(pawn);
            var crossing = new Crossing
            {
                pawn = pawn,
                nodesLeft = pawn.pather.curPath.NodesLeftCount,
                wasDowned = pawn.Downed,
                link = link,
                realDest = destination,
                realPeMode = endMode,
                fireAtTick = Find.TickManager.TicksGame,
                jobId = pawn.CurJob?.loadID
            };
            holding[pawn.thingIDNumber] = crossing;
            ABBandMap bands = ABBands.CompOf(pawn.Map);
            if (ABStairAnim.Begin(pawn, link.Near, link.Far, bands.BandOf(link.Entry), bands.BandOf(link.Exit),
                    out int entryTicks) && entryTicks > 0)
            {
                crossing.fireAtTick += entryTicks;
            }
            else
            {
                TryFinishCrossing(crossing, crossing.fireAtTick);
            }
        }

        private static void TickCrossings()
        {
            if (holding.Count == 0 || Find.TickManager == null)
                return;

            int now = Find.TickManager.TicksGame;
            crossingsToTick.AddRange(holding.Values);

            // StartPath can change holds. Leave each hold in the dictionary until it is
            // ready to commit, so arrivals in this tick see one another's actual positions.
            foreach (Crossing crossing in crossingsToTick)
            {
                Pawn pawn = crossing.pawn;
                if (!holding.TryGetValue(pawn.thingIDNumber, out Crossing current) || current != crossing)
                    continue;

                try
                {
                    if (!pawn.Spawned || pawn.Dead || pawn.pather == null)
                    {
                        Discard(crossing);
                    }
                    else if ((pawn.Downed && !crossing.wasDowned) || !crossing.HasCurrentJob)
                    {
                        if (RetainsRoute(crossing)
                            || (crossing.yieldCell.IsValid && pawn.pather.Destination == (LocalTargetInfo)crossing.yieldCell))
                            pawn.pather.StopDead();
                        Discard(crossing);
                    }
                    else
                    {
                        if (crossing.yieldCell.IsValid)
                            TickYield(crossing, now);
                        else if (!TryFinishCrossing(crossing, now) && now >= crossing.fireAtTick)
                            TryResolveOpposedCrossings(crossing, now);
                    }
                }
                catch (Exception error)
                {
                    holding.Remove(pawn.thingIDNumber);
                    ABStairAnim.Clear(pawn);
                    Log.ErrorOnce(ABLog.Tag + " V2: held carry threw for " + pawn.LabelShortCap
                        + ": " + error, pawn.thingIDNumber ^ 0x2D6E2FE0);
                    pawn.jobs?.EndCurrentJob(JobCondition.Errored);
                }
            }

            crossingsToTick.Clear();
        }

        private static void TryResolveOpposedCrossings(Crossing crossing, int now)
        {
            Pawn pawn = crossing.pawn;
            if (crossing.jobId == null || now < crossing.retryYieldAtTick || pawn.stances.FullBodyBusy)
                return;

            Pawn blocker = BlockingPawnAt(pawn, crossing.link.Exit);
            if (blocker == null || pawn.HostileTo(blocker) || blocker.HostileTo(pawn)
                || !holding.TryGetValue(blocker.thingIDNumber, out Crossing opposite)
                || opposite.jobId == null || !opposite.HasCurrentJob || opposite.yieldCell.IsValid
                || opposite.link.Near != crossing.link.Far || opposite.link.Far != crossing.link.Near
                || now < opposite.fireAtTick || now < opposite.retryYieldAtTick
                || blocker.Downed || blocker.stances.FullBodyBusy || !RetainsRoute(opposite)
                || !ABNativePortals.CanCommit(blocker, opposite.link)
                || BlockingPawnAt(blocker, opposite.link.Exit) != pawn)
                return;

            // Give both attempts the same order, regardless of which hold was visited first.
            Crossing first = pawn.thingIDNumber > blocker.thingIDNumber ? crossing : opposite;
            Crossing second = first == crossing ? opposite : crossing;
            if (!TryStepAside(first, second) && !TryStepAside(second, first))
                first.retryYieldAtTick = second.retryYieldAtTick = now + YieldRetryTicks;
        }

        private static bool TryStepAside(Crossing crossing, Crossing opposite)
        {
            Pawn pawn = crossing.pawn;
            if (pawn.Downed || pawn.RaceProps.doesntMove || pawn.stances.FullBodyBusy)
                return false;

            Map map = pawn.Map;
            IntVec3 mouth = crossing.link.Entry;
            ABLinkApproach.TryGet(crossing.link.Near, out ABApproach approach);
            IntVec3 yieldCell = IntVec3.Invalid;
            foreach (IntVec3 offset in GenAdj.AdjacentCells)
            {
                IntVec3 cell = mouth + offset;
                if (!CanStepTo(pawn, mouth, cell) || !cell.StandableBy(map, pawn)
                    || cell.GetFirstPawn(map) != null || !pawn.CanReserve(cell)
                    || !map.pawnDestinationReservationManager.CanReserve(cell, pawn))
                    continue;

                // A side step that plugs the only way out would just move the deadlock.
                if (!CanLeaveMouth(opposite, mouth, cell))
                    continue;

                yieldCell = cell;
                if (cell != approach.outside)
                    break;
            }

            if (!yieldCell.IsValid)
                return false;

            crossing.yieldCell = yieldCell;
            crossing.yieldTo = opposite;
            ABStairAnim.Clear(pawn);
            pawn.pather.StopDead();
            pawn.pather.StartPath(yieldCell, PathEndMode.OnCell);
            return true;
        }

        private static bool CanLeaveMouth(Crossing traveler, IntVec3 mouth, IntVec3 occupied)
        {
            Pawn pawn = traveler.pawn;
            if (ReachabilityImmediate.CanReachImmediate(mouth, traveler.realDest, pawn.Map, traveler.realPeMode, pawn))
                return true;

            // Only reserve a different end cell when the traveler needs to leave the mouth.
            if (ReachabilityImmediate.CanReachImmediate(occupied, traveler.realDest, pawn.Map, traveler.realPeMode, pawn))
                return false;

            foreach (IntVec3 offset in GenAdj.AdjacentCells)
            {
                IntVec3 cell = mouth + offset;
                if (cell != occupied && CanStepTo(pawn, mouth, cell))
                    return true;
            }

            return false;
        }

        private static bool CanStepTo(Pawn pawn, IntVec3 from, IntVec3 to)
        {
            Map map = pawn.Map;
            if (!to.InBounds(map) || !ABBands.SameBand(map, from, to)
                || !to.WalkableBy(map, pawn) || to.IsForbidden(pawn) || WillCollideAt(pawn, to))
                return false;

            Building_Door door = to.GetDoor(map);
            if (door != null && (door.IsForbiddenToPass(pawn) || !door.CanPhysicallyPass(pawn)))
                return false;

            if (from.x == to.x || from.z == to.z)
                return true;

            PathingContext context = map.pathing.For(pawn);
            return !PathUtility.BlocksDiagonalMovement(from.x, to.z, context, canBashFences: false)
                && !PathUtility.BlocksDiagonalMovement(to.x, from.z, context, canBashFences: false);
        }

        private static void TickYield(Crossing crossing, int now)
        {
            Pawn pawn = crossing.pawn;
            Crossing opposite = crossing.yieldTo;
            bool stillWaiting = holding.TryGetValue(opposite.pawn.thingIDNumber, out Crossing current)
                && current == opposite && opposite.pawn.Spawned && !opposite.pawn.Dead
                && opposite.HasCurrentJob;

            if (stillWaiting && pawn.Position == crossing.yieldCell)
                return;

            if (stillWaiting && pawn.Position == crossing.link.Entry)
            {
                if (pawn.pather.Moving && CanStepTo(pawn, crossing.link.Entry, crossing.yieldCell))
                    return;

                // A local obstruction or path failure can invalidate the step before it is taken.
                opposite.retryYieldAtTick = now + YieldRetryTicks;
            }

            holding.Remove(pawn.thingIDNumber);
            ABNativePortals.Replan(pawn, crossing.realDest, crossing.realPeMode);
        }

        private static Crossing ActiveYield(Pawn pawn) =>
            pawn != null && holding.TryGetValue(pawn.thingIDNumber, out Crossing crossing)
            && pawn.Spawned && !pawn.Dead && crossing.HasCurrentJob && crossing.yieldCell.IsValid ? crossing : null;

        internal static bool IsYielding(Pawn pawn) => ActiveYield(pawn) != null;

        internal static bool IsYieldPath(Pawn pawn, LocalTargetInfo destination) =>
            ActiveYield(pawn) is Crossing crossing && destination == (LocalTargetInfo)crossing.yieldCell;

        private static void Replan(Crossing crossing)
        {
            Discard(crossing);
            ABNativePortals.Invalidate(crossing.pawn.Map);
            ABNativePortals.Replan(crossing.pawn, crossing.realDest, crossing.realPeMode);
        }

        private static bool TryFinishCrossing(Crossing crossing, int now)
        {
            Pawn pawn = crossing.pawn;
            ABNativePortals.Link link = crossing.link;
            if (!crossing.HasCurrentJob || !RetainsRoute(crossing))
            {
                // A stop or a replacement request owns the follower now.
                Discard(crossing);
                return true;
            }

            Pawn_PathFollower pather = pawn.pather;
            LocalTargetInfo destination = crossing.realDest;
            if (!ABNativePortals.ValidDestination(pawn, destination)
                || (pather.lastPathedTargetPosition != destination.Cell
                    && !ReachabilityImmediate.CanReachImmediate(pather.curPath.LastNode, destination,
                        pawn.Map, crossing.realPeMode, pawn))
                || !ABNativePortals.CanCommit(pawn, link))
            {
                Replan(crossing);
                return true;
            }

            // A vanilla search can still choose a cell with pawn collision. Keep the
            // current order at the mouth and recheck live movement collision on each tick.
            if (now < crossing.fireAtTick || pawn.stances.FullBodyBusy || LandingBlocked(pawn, link))
                return false;

            holding.Remove(pawn.thingIDNumber);
            IntVec3 landing = link.Exit;
            ABV2Debug.Transit("TRANSITED " + pawn.LabelShort + " " + link.Entry
                + " -> " + landing + "; resuming to " + crossing.realDest.Cell);
            ABNativePortals.LandAtMouth(pawn);
            ABFogReveal.RevealArrival(pawn, landing);
            CarryRopees(pawn, link);
            ABStairAnim.NotifyCarried(pawn, link.Far, landing);
            ABBandView.FollowTransit(pawn);

            if (pawn.Spawned && !pawn.Dead && pawn.pather == pather && crossing.HasCurrentJob
                && pawn.Position == landing && pather.Moving && pather.Destination == destination && pather.curPathRequest == null
                && pather.curPath?.NodesLeftCount == crossing.nodesLeft - 1)
                ABNativePortals.ResumeAtMouth(pawn, destination, crossing.realPeMode);
            return true;
        }

        private static bool LandingBlocked(Pawn pawn, ABNativePortals.Link link)
        {
            if (WillCollideAt(pawn, link.Exit))
                return true;

            // Check the nearby ropees before moving their roper so they can cross together.
            List<Pawn> ropees = pawn.roping?.Ropees;
            if (ropees != null)
            {
                for (int i = 0; i < ropees.Count; i++)
                {
                    Pawn ropee = ropees[i];
                    if (CanCarryRopee(pawn, ropee, link) && WillCollideAt(ropee, link.Exit))
                        return true;
                }
            }

            return false;
        }

        // Match Pawn_PathFollower.WillCollideWithPawnAt for ordinary forward movement.
        private static bool WillCollideAt(Pawn pawn, IntVec3 cell) => BlockingPawnAt(pawn, cell) != null;

        private static Pawn BlockingPawnAt(Pawn pawn, IntVec3 cell) =>
            PawnUtility.ShouldCollideWithPawns(pawn)
                ? PawnUtility.PawnBlockingPathAt(cell, pawn,
                    collideOnlyWithStandingPawns: pawn.IsShambler && !pawn.mindState.anyCloseHostilesRecently)
                : null;

        private static bool CanCarryRopee(Pawn pawn, Pawn ropee, ABNativePortals.Link link) =>
            ropee != null && ropee != pawn && ropee.Spawned && ropee.Map == pawn.Map
            && ropee.Position.InHorDistOf(link.Near.Position, 4f)
            && ABBands.SameBand(pawn.Map, ropee.Position, link.Entry)
            && ABNativePortals.CanUseMouths(pawn.Map, ropee, link);

        private static void CarryRopees(Pawn pawn, ABNativePortals.Link link)
        {
            List<Pawn> ropees = pawn.roping?.Ropees;
            if (ropees == null)
                return;

            for (int i = 0; i < ropees.Count; i++)
            {
                Pawn ropee = ropees[i];
                if (!CanCarryRopee(pawn, ropee, link))
                    continue;

                // Keep the group at the same opening. The animals follow their roper
                // using normal movement from this cell.
                ropee.Position = link.Exit;
                ropee.Notify_Teleported(endCurrentJob: false);
                ABFogReveal.RevealArrival(ropee, link.Exit);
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
                        // Restart from the saved physical position after the banded map
                        // is initialized and vanilla can reach across the loaded links.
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
                if (pawn == null || !pawn.Spawned || pawn.Map != map
                    || !SavesOriginalOrder(crossing))
                    continue;

                list.Add(new TransitRecord
                {
                    pawn = pawn,
                    realDest = crossing.realDest,
                    realPeMode = crossing.realPeMode,
                    resumeJobId = crossing.jobId.Value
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

    [HarmonyPatch(typeof(Pawn), nameof(Pawn.DeSpawn))]
    internal static class Patch_Pawn_ABDespawnCrossing
    {
        private static void Postfix(Pawn __instance) => ABWormholePather.NotifyDespawned(__instance);
    }

    [HarmonyPatch(typeof(Pawn_PathFollower), nameof(Pawn_PathFollower.StartPath))]
    public static class Patch_PathFollower_ABStartPath
    {
        private static bool Prefix(Pawn ___pawn, LocalTargetInfo dest, PathEndMode peMode) =>
            ABWormholePather.AllowStartPath(___pawn, dest, peMode);
    }

    [HarmonyPatch]
    internal static class Patch_PathFollower_ABYieldEnd
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(Pawn_PathFollower), "PatherArrived");
            yield return AccessTools.Method(typeof(Pawn_PathFollower), "PatherFailed");
        }

        private static bool Prefix(Pawn_PathFollower __instance, Pawn ___pawn)
        {
            if (!ABWormholePather.IsYielding(___pawn))
                return true;

            // The original toil only receives arrival/failure for its own destination.
            __instance.StopDead();
            return false;
        }
    }

    [HarmonyPatch(typeof(Pawn_PathFollower), nameof(Pawn_PathFollower.ExposeData))]
    internal static class Patch_PathFollower_ABSaveCrossing
    {
        private static void Prefix(Pawn ___pawn, ref bool ___moving, out bool __state)
        {
            // PawnPath is transient. Save the original order via TransitRecord so a
            // crossing waits for band initialization before requesting its loaded route.
            __state = Scribe.mode == LoadSaveMode.Saving && ___moving
                && ABWormholePather.DefersPathOnLoad(___pawn);
            if (__state)
                ___moving = false;
        }

        private static void Finalizer(ref bool ___moving, bool __state)
        {
            if (__state)
                ___moving = true;
        }
    }
}

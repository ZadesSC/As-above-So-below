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

        private sealed class Crossing
        {
            public Pawn pawn;
            public ABNativePortals.Link link;
            public LocalTargetInfo realDest;
            public PathEndMode realPeMode;
            public int fireAtTick;

            // Only the job that requested this crossing can move the pawn.
            public Job job;
        }

        private static readonly Dictionary<int, Crossing> holding = new Dictionary<int, Crossing>();
        private static readonly List<Crossing> tmpHoldFire = new List<Crossing>();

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

        internal static void CancelSupersededNativeCrossing(Pawn pawn, LocalTargetInfo destination, PathEndMode endMode)
        {
            if (pawn == null || !holding.TryGetValue(pawn.thingIDNumber, out Crossing crossing))
                return;

            if (crossing.job == pawn.CurJob && crossing.realDest == destination && crossing.realPeMode == endMode)
                return;

            holding.Remove(pawn.thingIDNumber);
            ABStairAnim.Clear(pawn);
        }

        internal static void CarryNative(Pawn pawn, ABNativePortals.Link link,
            LocalTargetInfo destination, PathEndMode endMode)
        {
            var crossing = new Crossing
            {
                pawn = pawn,
                link = link,
                realDest = destination,
                realPeMode = endMode,
                fireAtTick = Find.TickManager.TicksGame,
                job = pawn.CurJob
            };
            ABBandMap bands = ABBands.CompOf(pawn.Map);
            if (ABStairAnim.Begin(pawn, link.Near, link.Far, bands.BandOf(link.Entry), bands.BandOf(link.Exit),
                    out int entryTicks) && entryTicks > 0)
            {
                crossing.fireAtTick += entryTicks;
                pawn.stances?.stagger?.StaggerFor(entryTicks, 0f);
            }
            else if (TryFinishCrossing(crossing, crossing.fireAtTick))
            {
                return;
            }

            // The PatherArrival toil waits while the path is stopped without an arrival.
            pawn.pather.StopDead();
            holding[pawn.thingIDNumber] = crossing;
        }

        private static void TickCrossings()
        {
            if (holding.Count == 0 || Find.TickManager == null)
                return;

            int now = Find.TickManager.TicksGame;
            foreach (Crossing crossing in holding.Values)
            {
                Pawn pawn = crossing.pawn;
                if (!pawn.Spawned || pawn.Dead || pawn.CurJob != crossing.job || pawn.Position != crossing.link.Entry
                    || !crossing.link.Near.Spawned || !crossing.link.Far.Spawned || now >= crossing.fireAtTick)
                    tmpHoldFire.Add(crossing);
            }

            // StartPath can change holds. Leave each hold in the dictionary until it is
            // ready to commit, so arrivals in this tick see one another's actual positions.
            foreach (Crossing crossing in tmpHoldFire)
            {
                Pawn pawn = crossing.pawn;
                if (!holding.TryGetValue(pawn.thingIDNumber, out Crossing current) || current != crossing)
                    continue;

                try
                {
                    if (!pawn.Spawned || pawn.Dead || pawn.CurJob != crossing.job)
                    {
                        holding.Remove(pawn.thingIDNumber);
                        ABStairAnim.Clear(pawn);
                    }
                    else
                    {
                        TryFinishCrossing(crossing, now);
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

            tmpHoldFire.Clear();
        }

        private static void Replan(Crossing crossing)
        {
            ABStairAnim.Clear(crossing.pawn);
            ABNativePortals.Invalidate(crossing.pawn.Map);
            ABNativePortals.Replan(crossing.pawn, crossing.realDest, crossing.realPeMode);
        }

        private static bool TryFinishCrossing(Crossing crossing, int now)
        {
            Pawn pawn = crossing.pawn;
            ABNativePortals.Link link = crossing.link;
            if (!ABNativePortals.CanCommit(pawn, link))
            {
                holding.Remove(pawn.thingIDNumber);
                Replan(crossing);
                return true;
            }

            // A vanilla search can still choose a cell with pawn collision. Keep the
            // current order at the mouth and recheck live movement collision on each tick.
            if (now < crossing.fireAtTick || LandingBlocked(pawn, link))
                return false;

            holding.Remove(pawn.thingIDNumber);
            IntVec3 landing = link.Exit;
            ABV2Debug.Transit("TRANSITED " + pawn.LabelShort + " " + link.Entry
                + " -> " + landing + "; resuming to " + crossing.realDest.Cell);
            pawn.Position = landing;
            pawn.Notify_Teleported(false, true);
            ABFogReveal.RevealArrival(pawn, landing);
            CarryRopees(pawn, link);
            ABStairAnim.NotifyCarried(pawn, link.Far, landing);
            ABBandView.FollowTransit(pawn);

            // Dispatch even if the mouth is the destination: StartPath delivers the
            // PatherArrival notification that completes the job's toil.
            ABNativePortals.Replan(pawn, crossing.realDest, crossing.realPeMode);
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
        private static bool WillCollideAt(Pawn pawn, IntVec3 cell) =>
            PawnUtility.ShouldCollideWithPawns(pawn)
            && PawnUtility.AnyPawnBlockingPathAt(cell, pawn,
                collideOnlyWithStandingPawns: pawn.IsShambler && !pawn.mindState.anyCloseHostilesRecently);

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
                if (pawn == null || !pawn.Spawned || pawn.Map != map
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

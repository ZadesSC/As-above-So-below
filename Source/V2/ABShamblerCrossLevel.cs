using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace AsAboveSoBelow;
public static class ABShamblerCrossLevel
{
    private struct DropVerdict
    {
        public int targetId;
        public int untilTick;
    }

    public static bool broken;
    public static int sentAtTarget;
    public static int sentAtBlocker;
    public static int targetsDropped;
    private static readonly FieldInfo TuningField = AccessTools.Field(typeof(JobGiver_ShamblerFight), "tuning");
    private static readonly IntRange MeleeExpiry = new IntRange(240, 540);
    private const int DropCacheTicks = 600;
    private static readonly Dictionary<int, DropVerdict> dropCache = new Dictionary<int, DropVerdict>();
    public static int dropCacheHits;
    [ABGameReset(0)]
    public static void ResetForNewGame()
    {
        dropCache.Clear();
    }

    public static void ResetCounters()
    {
        sentAtTarget = 0;
        sentAtBlocker = 0;
        targetsDropped = 0;
        dropCacheHits = 0;
    }

    public static string CounterReport()
    {
        return "shamblers across levels: sentAtTarget=" + sentAtTarget + " sentAtBlocker=" + sentAtBlocker + " noCrossing=" + targetsDropped + " (cached " + dropCacheHits + ")" + (broken ? " [BROKEN, standing down]" : string.Empty);
    }

    private static bool IsLinkEnd(Thing t)
    {
        return t is Building_ABStairs2 || t is Building_ABAnchor;
    }

    private static bool Drop(Pawn pawn, Thing target, int now, out bool drop)
    {
        drop = true;
        targetsDropped++;
        dropCache[pawn.thingIDNumber] = new DropVerdict
        {
            targetId = target.thingIDNumber,
            untilTick = now + 600
        };
        if (dropCache.Count > 256)
        {
            dropCache.Clear();
        }

        if (ABLog.DevEnabled)
        {
            ABLog.Dev("shambler " + pawn.LabelShort + " at " + pawn.Position.ToString() + " has no crossing to " + target.LabelShort + " at " + target.Position.ToString() + "; wandering instead of waiting (target kept)");
        }

        return true;
    }

    private static Job MeleeJob(Thing target)
    {
        Job job = JobMaker.MakeJob(JobDefOf.AttackMelee, target);
        job.expiryInterval = MeleeExpiry.RandomInRange;
        job.checkOverrideOnExpire = true;
        job.expireRequiresEnemiesNearby = true;
        return job;
    }

    public static bool TryAnswer(Pawn pawn, Thing enemyTarget, out Job job, out bool drop)
    {
        job = null;
        drop = false;
        if (broken || pawn == null || enemyTarget == null || !pawn.Spawned || !enemyTarget.Spawned || pawn.Faction == Faction.OfPlayer)
        {
            return false;
        }

        Map map = pawn.Map;
        if (map == null || enemyTarget.Map != map || !ABBands.Banded(map))
        {
            return false;
        }

        // Same level: vanilla's own logic (native routing also covers a target in another pocket of this level).
        if (ABBands.SameBand(map, pawn.Position, enemyTarget.Position))
        {
            return false;
        }

        int ticksGame = Find.TickManager.TicksGame;
        if (dropCache.TryGetValue(pawn.thingIDNumber, out var value) && value.targetId == enemyTarget.thingIDNumber && ticksGame < value.untilTick)
        {
            dropCacheHits++;
            drop = true;
            return true;
        }

        // Another level: native routing crosses the links inside the path itself, so path to the target the way
        // vanilla's shambler does (bashing through the player's things) and attack the first blocker on the way -
        // never a link end, which is a crossing, not a wall.
        // ⚠ THE PROBE CARRIES THE PAWN (#39 review). Native routing only checks a link's permission for the pawn in
        // the TraverseParms; without it, a link this shambler may not pass would pass the probe, AttackMelee would
        // be issued and fail in the pather, and - the probe having "succeeded" - the drop cache below would never
        // engage, so every re-acquire ran another full synchronous search.
        PathFinderCostTuning? tuning = null;
        if (TuningField != null && TuningField.GetValue(null)is PathFinderCostTuning value2)
        {
            tuning = value2;
        }

        using (PawnPath pawnPath = map.pathFinder.FindPathNow(pawn.Position, enemyTarget, TraverseParms.For(pawn, Danger.Deadly, TraverseMode.PassAllDestroyablePlayerOwnedThings), tuning, PathEndMode.Touch))
        {
            if (!pawnPath.Found)
            {
                return Drop(pawn, enemyTarget, ticksGame, out drop);
            }

            Thing thing = pawnPath.FirstBlockingBuilding(out var _, pawn);
            if (thing != null && !IsLinkEnd(thing))
            {
                job = MeleeJob(thing);
                sentAtBlocker++;
                return true;
            }
        }

        job = MeleeJob(enemyTarget);
        sentAtTarget++;
        return true;
    }
}

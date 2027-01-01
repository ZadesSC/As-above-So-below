using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Rwtf;
using Verse;
using Verse.AI;

public abstract class NativePortalRoutingScenario : Rwtf.Scenario
{
    protected static readonly IntVec3 Start = new IntVec3(57, 0, 25);
    protected static readonly IntVec3 UpperGoal = new IntVec3(73, 0, 89);
    private static readonly Type PortalCore = AccessTools.TypeByName("AsAboveSoBelow.ABNativePortals");
    private static readonly Type Transit = AccessTools.TypeByName("AsAboveSoBelow.ABWormholePather");
    private object settings;
    private FieldInfo animation;
    private bool savedAnimation;
    protected Pawn Walker;

    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };
    public override string ProgressionMode => "native-frames-v1";
    public override string EvidenceLevel => "assigned-job";

    public override void Setup(Context c)
    {
        Walker = c.SpawnPawn("portal-walker", "Colonist", Start, Faction.OfPlayer);
        Walker.drafter.Drafted = true;
        settings = AccessTools.Property(AccessTools.TypeByName("AsAboveSoBelow.ABMod"), "Settings").GetValue(null);
        animation = AccessTools.Field(settings.GetType(), "transitAnim");
        savedAnimation = (bool)animation.GetValue(settings);
    }

    protected void Animation(bool enabled) => animation.SetValue(settings, enabled);

    protected static bool HasHold(Pawn pawn) =>
        (bool)AccessTools.Method(Transit, "IsCrossing").Invoke(null, new object[] { pawn });

    protected static void Go(Pawn pawn, IntVec3 goal)
    {
        Job job = JobMaker.MakeJob(JobDefOf.Goto, goal);
        job.playerForced = true;
        pawn.jobs.StartJob(job, JobCondition.InterruptForced);
    }

    protected static PawnPath Path(Pawn pawn, IntVec3 from, IntVec3 to) =>
        pawn.Map.pathFinder.FindPathNow(from, to, pawn);

    protected static bool Uses(PawnPath path, IntVec3 entry, IntVec3 exit)
    {
        var nodes = path.NodesReversed;
        for (int i = 1; i < nodes.Count; i++)
            if (nodes[i] == entry && nodes[i - 1] == exit)
                return true;
        return false;
    }

    protected static (IntVec3 entry, IntVec3 exit, int delay) BuiltInStep(Map map, PawnPath path)
    {
        var links = (System.Collections.IEnumerable)AccessTools.Method(PortalCore, "LinksFor").Invoke(null, new object[] { map });
        foreach (object link in links)
        {
            var type = link.GetType();
            var entry = (IntVec3)AccessTools.Field(type, "Entry").GetValue(link);
            var exit = (IntVec3)AccessTools.Field(type, "Exit").GetValue(link);
            if (Uses(path, entry, exit))
                return (entry, exit, (int)AccessTools.Field(type, "Delay").GetValue(link));
        }
        return default;
    }

    public override void Teardown(Context c)
    {
        if (settings != null)
            Animation(savedAnimation);
    }
}

public abstract class BuiltInPortalRoutingScenario : NativePortalRoutingScenario
{
    protected abstract string Connector { get; }
    /// <summary>Getting on and off, which only an elevator adds to its crossing.</summary>
    protected virtual int Boarding => 0;
    public override string Intent => "Price a built-in connector with animation on and off, then complete vanilla Goto through it.";
    public override string[] RequiredDefs => new[] { Connector };
    public override FixtureProvider Fixture => new WorkshopParityFixture(Connector);
    private bool ordered;
    private bool held;

    public override bool AdvanceNative(Context c)
    {
        if (!ordered)
        {
            Animation(false);
            using var instant = Path(Walker, Start, UpperGoal);
            Animation(true);
            using var animated = Path(Walker, Start, UpperGoal);
            var plainStep = BuiltInStep(c.Map, instant);
            var animatedStep = BuiltInStep(c.Map, animated);
            c.Check("both routes use a matching built-in lane and animation adds its hold cost",
                instant.Found && animated.Found && plainStep.delay > 0 && plainStep == animatedStep
                && animated.TotalCost - instant.TotalCost == animatedStep.delay + Boarding,
                new { Connector, instant = instant.TotalCost, animated = animated.TotalCost, animatedStep.delay,
                    entry = animatedStep.entry.ToString(), exit = animatedStep.exit.ToString() });
            Go(Walker, UpperGoal);
            ordered = true;
        }

        held |= HasHold(Walker);
        return Walker.Position == UpperGoal;
    }

    public override void Assert(Context c) =>
        c.Check("completed the order through an animated built-in hold", held && Walker.Position == UpperGoal);

    public override void AfterReload(Context c) =>
        c.Check("arrival persisted on reload", c.Subject<Pawn>("portal-walker").Position == UpperGoal);
}

public sealed class NativeStairRoutingScenario : BuiltInPortalRoutingScenario
{
    public override string Id => "aasb.native-stair-cost";
    protected override string Connector => "AB2_StairsUp";
}

public sealed class NativeElevatorRoutingScenario : BuiltInPortalRoutingScenario
{
    public override string Id => "aasb.native-elevator-cost";
    protected override string Connector => "AB2_Elevator";
    protected override int Boarding => 90;
}

public sealed class RegisteredNativePortalScenario : NativePortalRoutingScenario
{
    public override string Id => "aasb.registered-native-portals";
    public override string Intent => "Walk, choose a cheap horizontal jump, reject a removed held edge, and complete a directed portal-only route.";
    public override FixtureProvider Fixture => new WorkshopParityFixture(null);
    private static readonly Type Registry = AccessTools.TypeByName("AsAboveSoBelow.ABRegisteredPortals");
    private static readonly IntVec3 Entry = new IntVec3(54, 0, 25);
    private static readonly IntVec3 Exit = new IntVec3(72, 0, 25);
    private static readonly IntVec3 GroundGoal = new IntVec3(73, 0, 25);
    private static readonly IntVec3 UpperExit = new IntVec3(72, 0, 89);
    private static readonly IntVec3 UpperEntry = new IntVec3(72, 0, 90);
    private static readonly IntVec3 IsolatedGoal = new IntVec3(72, 0, 94);
    private readonly List<IDisposable> registrations = new();
    private IDisposable heldEdge;
    private Pawn denied;
    private bool available = true;
    private int stage;
    private int horizontalLandings, staleLandings, highCostLandings, adjacentLandings, crossLandings, isolatedLandings;
    private int previousStageTick;

    private IDisposable Register(IntVec3 from, IntVec3 to, int ticks, Action<Pawn> landed)
    {
        Func<Pawn, int> delay = pawn => available && pawn == Walker ? ticks : -1;
        var registration = (IDisposable)AccessTools.Method(Registry, "Register").Invoke(null,
            new object[] { Walker.Map, from, to, delay, landed });
        registrations.Add(registration);
        return registration;
    }

    public override void Setup(Context c)
    {
        base.Setup(c);
        denied = c.SpawnPawn("portal-denied", "Colonist", new IntVec3(58, 0, 26), Faction.OfPlayer);
        denied.drafter.Drafted = true;
        var wall = c.Def<ThingDef>("Wall");
        foreach (var cell in new CellRect(69, 91, 7, 7).EdgeCells)
        {
            if (cell.GetEdifice(c.Map) is { } existing)
                existing.Destroy();
            GenSpawn.Spawn(ThingMaker.MakeThing(wall, ThingDefOf.Steel), cell, c.Map).SetFaction(Faction.OfPlayer);
        }
        c.Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
    }

    public override bool AdvanceNative(Context c)
    {
        switch (stage)
        {
            case 0:
                TestPathSelection(c);
                Go(Walker, GroundGoal);
                break;
            case 1 when Walker.Position == GroundGoal:
                c.Check("cheap horizontal jump landed once during the real job", horizontalLandings == 1);
                StartStaleTest(c);
                break;
            case 2 when HasHold(Walker):
                c.Check("pawn reached the held portal before removal", Walker.Position == Entry && staleLandings == 0);
                heldEdge.Dispose();
                Register(Entry, Exit, 2000, _ => highCostLandings++);
                break;
            case 3 when Walker.Position == GroundGoal:
                c.Check("stale path replanned to ordinary walking without taking the replacement",
                    staleLandings == 0 && highCostLandings == 0 && horizontalLandings == 1);
                ClearRegistrations();
                PlaceWalker(Entry);
                Register(Entry, Entry + IntVec3.East, 0, _ => adjacentLandings++);
                Go(Walker, Entry + IntVec3.East);
                break;
            case 4 when Walker.Position == Entry + IntVec3.East:
                c.Check("a selected adjacent portal is distinct from a walking step", adjacentLandings == 1);
                ClearRegistrations();
                StartCrossFloorTest(c);
                break;
            case 5 when Walker.Position == IsolatedGoal:
                return true;
            default:
                return c.Tick - previousStageTick > 650;
        }
        stage++;
        previousStageTick = c.Tick;
        return false;
    }

    private void TestPathSelection(Context c)
    {
        CheckHeuristic(c, Entry, Exit, GroundGoal, Start, 0,
            "same-floor inverse pair uses zero when projected distance overestimates");
        using var walking = Path(Walker, Start, GroundGoal);
        c.Check("without registered portals vanilla walks to the open ground goal",
            walking.Found && walking.NodesReversed.Count > 10 && !Uses(walking, Entry, Exit));
        using (Register(Entry, Exit, 2000, _ => highCostLandings++))
        using (var costly = Path(Walker, Start, GroundGoal))
            c.Check("walking still wins against a costly jump",
                costly.Found && costly.TotalCost == walking.TotalCost && !Uses(costly, Entry, Exit));

        Register(Entry, Exit, 0, _ => horizontalLandings++);
        Register(Exit, Entry, 0, null);
        Animation(false);
        using var instant = Path(Walker, Start, GroundGoal);
        Animation(true);
        using var animated = Path(Walker, Start, GroundGoal);
        c.Check("cheap horizontal pair beats walking even with an entry behind the pawn",
            instant.Found && animated.Found && Uses(instant, Entry, Exit) && Uses(animated, Entry, Exit)
            && instant.TotalCost < walking.TotalCost && instant.TotalCost == animated.TotalCost
            && animated.NodesReversed.All(cell => cell.y == 0),
            new { walking = walking.TotalCost, instant = instant.TotalCost, animated = animated.TotalCost });
    }

    private void StartStaleTest(Context c)
    {
        ClearRegistrations();
        PlaceWalker(Entry);
        heldEdge = Register(Entry, Exit, 60, _ => staleLandings++);
        using var path = Path(Walker, Entry, GroundGoal);
        c.Check("the test's delayed portal still wins from its entry",
            path.Found && Uses(path, Entry, Exit), new { path.TotalCost, nodes = path.NodesReversed.Count });
        Go(Walker, GroundGoal);
    }

    private void StartCrossFloorTest(Context c)
    {
        PlaceWalker(Start);
        CheckHeuristic(c, Entry, UpperExit, UpperGoal, Start, 40,
            "two-floor heuristic uses the approach and landing tail for ascent");
        CheckHeuristic(c, Entry, UpperExit, Start, UpperGoal, 47,
            "two-floor heuristic uses the reverse edge cost for descent");
        c.Check("no route before registration and no vanilla entrance into the walled room",
            !Walker.CanReach(IsolatedGoal, PathEndMode.OnCell, Danger.Deadly)
            && !c.Map.reachability.CanReach(UpperExit, IsolatedGoal, PathEndMode.OnCell, TraverseMode.PassDoors, Danger.Deadly));

        Register(Entry, UpperExit, 0, _ => crossLandings++);
        using (Register(UpperExit, Entry, 7, null))
        using (var up = Path(Walker, Start, UpperGoal))
        using (var down = Path(Walker, UpperGoal, Start))
            c.Check("cheap long two-floor inverse pair is found in both directions",
                up.Found && down.Found && Uses(up, Entry, UpperExit) && Uses(down, UpperExit, Entry),
                new { up = up.TotalCost, down = down.TotalCost });

        Register(UpperEntry, IsolatedGoal, 5, _ => isolatedLandings++);
        c.Check("directed reachability accepts the eligible pawn and rejects reverse and denied queries",
            Walker.CanReach(IsolatedGoal, PathEndMode.OnCell, Danger.Deadly)
            && !denied.CanReach(IsolatedGoal, PathEndMode.OnCell, Danger.Deadly)
            && !c.Map.reachability.CanReach(IsolatedGoal, Start, PathEndMode.OnCell, TraverseParms.For(Walker)));
        available = false;
        c.Check("volatility is live even after a positive reachability query",
            !Walker.CanReach(IsolatedGoal, PathEndMode.OnCell, Danger.Deadly));
        available = true;
        c.Check("re-enabling restores reachability without editing vanilla caches",
            Walker.CanReach(IsolatedGoal, PathEndMode.OnCell, Danger.Deadly));
        Go(Walker, IsolatedGoal);
    }

    private void PlaceWalker(IntVec3 cell)
    {
        Walker.pather.StopDead();
        Walker.Position = cell;
        Walker.pather.ResetToCurrentPosition();
    }

    private static void CheckHeuristic(Context c, IntVec3 entry, IntVec3 exit, IntVec3 goal, IntVec3 sample,
        float expected, string check)
    {
        Type kernel = AccessTools.TypeByName("AsAboveSoBelow.ABNativePortalKernel");
        Type core = AccessTools.TypeByName("AsAboveSoBelow.ABNativePortals");
        Type frameType = AccessTools.Inner(kernel, "Frame");
        Type contextType = AccessTools.Inner(core, "SearchContext");
        Type edgeType = AccessTools.Inner(core, "Edge");
        object frame = Activator.CreateInstance(frameType);
        object context = Activator.CreateInstance(contextType, true);
        var edgeConstructor = AccessTools.Constructor(edgeType, new[] { typeof(int), typeof(int), typeof(int), typeof(bool), typeof(int) });
        var edgesField = AccessTools.Field(contextType, "Edges");
        var edges = (System.Collections.IDictionary)Activator.CreateInstance(edgesField.FieldType);
        int from = c.Map.cellIndices.CellToIndex(entry);
        int to = c.Map.cellIndices.CellToIndex(exit);
        AddEdge(from, to, 0);
        AddEdge(to, from, 7);
        edgesField.SetValue(context, edges);
        foreach (var field in new (string name, object value)[] {
            ("Context", context), ("Slot", 64), ("MinX", goal.x), ("MaxX", goal.x),
            ("MinZ", goal.z % 64), ("MaxZ", goal.z % 64), ("GoalFloor", goal.z / 64),
            ("Cardinal", 10), ("Diagonal", 14), ("Strength", 1f) })
            AccessTools.Field(frameType, field.name).SetValue(frame, field.value);

        var setup = new[] { (object)new PathFinderJob { indices = c.Map.cellIndices }, frame };
        AccessTools.Method(kernel, "PrepareSinglePair").Invoke(null, setup);
        var query = new[] { (object)sample, setup[1], 0f };
        bool supplied = (bool)AccessTools.Method(kernel, "TryProjected").Invoke(null, query);
        float actual = (float)query[2];
        c.Check(check, supplied && actual == expected, new { actual, expected });

        void AddEdge(int start, int end, int ticks)
        {
            Array lane = Array.CreateInstance(edgeType, 1);
            lane.SetValue(edgeConstructor.Invoke(new object[] { end, ticks, 1, false, 0 }), 0);
            edges.Add(start, lane);
        }
    }

    public override void Assert(Context c) =>
        c.Check("the portal-only order used both directed edges exactly once",
            stage == 5 && Walker.Position == IsolatedGoal && crossLandings == 1 && isolatedLandings == 1,
            new { stage, position = Walker.Position.ToString(), horizontalLandings, staleLandings, highCostLandings,
                adjacentLandings, crossLandings, isolatedLandings });

    public override void AfterReload(Context c) =>
        c.Check("the pawn's landing in the isolated room persisted",
            c.Subject<Pawn>("portal-walker").Position == IsolatedGoal);

    private void ClearRegistrations()
    {
        foreach (var registration in registrations)
            registration.Dispose();
        registrations.Clear();
    }

    public override void Teardown(Context c)
    {
        ClearRegistrations();
        base.Teardown(c);
    }
}

public sealed class OpposedRegisteredPortals : NativePortalRoutingScenario
{
    public override string Id => "aasb.registered-opposed";
    public override string Intent => "Two colliding pawns pass each other through reciprocal delayed portals.";
    public override FixtureProvider Fixture => new WorkshopParityFixture(null);
    private static readonly IntVec3 Upper = new IntVec3(72, 0, 89);
    private Pawn other;
    private IDisposable up, down;
    private int upCount, downCount, orderedAt;
    private bool opposed;
    private static OpposedRegisteredPortals active;
    private Harmony harmony;

    private static void KeepCollisionEnabled(Pawn_MindState __instance)
    {
        if (__instance == active?.Walker.mindState || __instance == active?.other.mindState)
            __instance.anyCloseHostilesRecently = true;
    }

    public override void Setup(Context c)
    {
        base.Setup(c);
        other = c.SpawnPawn("returning", "Colonist", Upper, Faction.OfPlayer);
        other.drafter.Drafted = true;
        active = this;
        harmony = new Harmony("aasb.test." + Id);
        harmony.Patch(AccessTools.Method(typeof(Pawn_MindState), "MindStateTickInterval"),
            postfix: new HarmonyMethod(typeof(OpposedRegisteredPortals), nameof(KeepCollisionEnabled)));
    }

    public override bool AdvanceNative(Context c)
    {
        Walker.mindState.anyCloseHostilesRecently = other.mindState.anyCloseHostilesRecently = true;
        if (up == null)
        {
            var register = AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABRegisteredPortals"), "Register");
            IDisposable Connect(IntVec3 from, IntVec3 to, Action<Pawn> landed) =>
                (IDisposable)register.Invoke(null, new object[] { c.Map, from, to, new Func<Pawn, int>(_ => 60), landed });
            up = Connect(Start, Upper, pawn => upCount++);
            down = Connect(Upper, Start, pawn => downCount++);
            orderedAt = c.Tick;
            Go(Walker, UpperGoal);
            Go(other, Start + IntVec3.West);
            Walker.CurJob.collideWithPawns = other.CurJob.collideWithPawns = true;
        }
        opposed |= HasHold(Walker) && HasHold(other) && Walker.Position == Start && other.Position == Upper
            && PawnUtility.PawnBlockingPathAt(Upper, Walker) == other
            && PawnUtility.PawnBlockingPathAt(Start, other) == Walker;
        return Arrived || c.Tick - orderedAt > 600;
    }

    private bool Arrived => Walker.Position == UpperGoal && other.Position == Start + IntVec3.West;

    public override void Assert(Context c) =>
        c.Check("both colliding orders finish and each portal fires once",
            opposed && Arrived && upCount == 1 && downCount == 1 && !HasHold(Walker) && !HasHold(other),
            new { opposed, upCount, downCount, first = Walker.Position.ToString(), second = other.Position.ToString() });

    public override void AfterReload(Context c) =>
        c.Check("both travellers remained at their goals", c.Subject<Pawn>("portal-walker").Position == UpperGoal
            && c.Subject<Pawn>("returning").Position == Start + IntVec3.West);

    public override void Teardown(Context c)
    {
        harmony?.UnpatchAll(harmony.Id);
        active = null;
        up?.Dispose();
        down?.Dispose();
        base.Teardown(c);
    }
}

public sealed class ChargingPortalTargetArrives : NativePortalRoutingScenario
{
    public override string Id => "aasb.registered-target-arrives";
    public override string Intent => "A pawn charging a portal stops there when its moving target comes within reach.";
    public override FixtureProvider Fixture => new WorkshopParityFixture(null);
    private static readonly IntVec3 Entry = new IntVec3(54, 0, 25);
    private static readonly IntVec3 Exit = new IntVec3(72, 0, 25);
    private const int ChargeTicks = 60;
    private IDisposable portal;
    private Thing target;
    private int jobId, landings, orderedAt, chargingFrom = -1, movedAt = -1;
    private bool chargingWhenMoved;

    public override bool AdvanceNative(Context c)
    {
        if (portal == null)
        {
            Type registry = AccessTools.TypeByName("AsAboveSoBelow.ABRegisteredPortals");
            portal = (IDisposable)AccessTools.Method(registry, "Register").Invoke(null,
                new object[] { c.Map, Entry, Exit, new Func<Pawn, int>(_ => 0), new Action<Pawn>(_ => landings++) });
            // Skipdoors charge through these callbacks, which Register doesn't expose.
            AccessTools.Field(portal.GetType(), "Arrived").SetValue(portal,
                new Action<Pawn>(_ => chargingFrom = Find.TickManager.TicksGame));
            AccessTools.Field(portal.GetType(), "WaitTicks").SetValue(portal,
                new Func<Pawn, int>(_ => Math.Max(0, chargingFrom + ChargeTicks - Find.TickManager.TicksGame)));

            target = GenSpawn.Spawn(ThingDefOf.Steel, Exit + IntVec3.East, c.Map);
            Job job = JobMaker.MakeJob(JobDefOf.Goto, target);
            job.playerForced = true;
            Walker.jobs.StartJob(job, JobCondition.InterruptForced);
            jobId = job.loadID;
            orderedAt = c.Tick;
        }
        if (movedAt < 0 && chargingFrom >= 0 && c.Tick >= chargingFrom + 10)
        {
            movedAt = c.Tick;
            chargingWhenMoved = HasHold(Walker) && Walker.stances.FullBodyBusy && Walker.Position == Entry;
            target.Position = Entry;
        }
        // Run past the end of the charge to catch a late jump.
        return movedAt >= 0 && c.Tick > movedAt + ChargeTicks * 2 || c.Tick - orderedAt > 900;
    }

    public override void Assert(Context c) =>
        c.Check("the order finishes at the entrance without a jump",
            chargingWhenMoved && landings == 0 && !HasHold(Walker) && Walker.CurJob?.loadID != jobId && Walker.Position == Entry,
            new { chargingWhenMoved, landings, position = Walker.Position.ToString() });

    public override void AfterReload(Context c) =>
        c.Check("the pawn remained at the entrance", c.Subject<Pawn>("portal-walker").Position == Entry);

    public override void Teardown(Context c)
    {
        portal?.Dispose();
        base.Teardown(c);
    }
}

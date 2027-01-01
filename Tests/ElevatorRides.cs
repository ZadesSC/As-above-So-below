using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using AsAboveSoBelow;
using HarmonyLib;
using RimWorld;
using Rwtf;
using UnityEngine;
using Verse;
using Verse.AI;

// Issue #324: an elevator ride goes floor by floor. Compile with Issue101Generation.cs (its fixture generates the map).
// Parameters: biome=TemperateForest hilliness=Flat tile=4 seed=71004 width=126 upper=4 lower=2 (seven floors).
//
//   aasb.elevator-rides  One shaft on seven floors. A ride holds the pawn 45 ticks to get on, 20 per floor and 45 to get
//                        off, and the path search and the trip estimate price it the same. Who may ride, forbidding,
//                        stairs or elevator, both in one trip, a chair three floors up, a roped animal, a blocked floor,
//                        a pawn standing where the rider gets off, an enemy on the only way up, a replan mid-ride, a pawn
//                        following a rider, a crowd both ways, hauling, the animation setting, a car destroyed mid-ride, and
//                        a save halfway up.
public sealed class ElevatorRidesFixture : Issue101Fixture
{
    public override void Setup(Context c)
    {
        ABMod.Settings.allowMoreFloors = true;
        base.Setup(c);
        Map map = c.Map;
        ABBandMap bands = ABBands.CompOf(map);
        var suspended = AccessTools.Field(AccessTools.TypeByName("AsAboveSoBelow.ABSkySync"), "Suspended");
        suspended.SetValue(null, true);
        try
        {
            for (int b = 0; b < bands.bandCount; b++)
            {
                var plot = bands.RectOfBand(b).ContractedBy(8);
                bool roofed = b >= bands.surfaceBand && b < bands.bandCount - 1;
                foreach (var x in plot)
                {
                    map.roofGrid.SetRoof(x, null);
                    foreach (var t in x.GetThingList(map).Where(t => !(t is Pawn)).ToArray())
                    {
                        if (t.def.destroyable) t.Destroy();
                        else t.DeSpawn();
                    }
                    map.terrainGrid.SetTerrain(x, c.Def<TerrainDef>(b > bands.surfaceBand ? "AB_RoofSurface" : "Concrete"));
                    if (roofed) map.roofGrid.SetRoof(x, RoofDefOf.RoofConstructed);
                    map.fogGrid.Unfog(x);
                }
                if (roofed)
                    foreach (var x in plot.Where(x => x.x % 8 == 0 && (x.z - b * bands.Slot) % 8 == 0))
                        GenSpawn.Spawn(ThingMaker.MakeThing(c.Def<ThingDef>("Column"), ThingDefOf.Steel), x, map).SetFaction(Faction.OfPlayer);
                bands.Open(b);
            }
        }
        finally
        {
            suspended.SetValue(null, false);
        }
        map.roofCollapseBuffer.Clear();
        map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
    }
}

// One shaft through every floor of the fixture's map, and the steps of a case as an iterator.
public abstract class ElevatorCase : Rwtf.Scenario
{
    public override string EvidenceLevel => "assigned-job";
    public override string ProgressionMode => "native-frames-v1";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };
    public override FixtureProvider Fixture => new ElevatorRidesFixture();

    protected Context c;
    protected Map map;
    protected ABBandMap bands;
    protected int ground, top;
    protected List<Building_ABStairs2> cars;
    private IEnumerator steps;
    private bool finished;

    protected abstract IEnumerator Run();

    public override void Setup(Context ctx)
    {
        c = ctx;
        map = c.Map;
        bands = ABBands.CompOf(map);
        ground = bands.surfaceBand;
        top = bands.bandCount - 1;
        cars = Shaft(Link("AB2_Elevator", At(ground, -20, 0)));
    }

    public override bool AdvanceNative(Context ctx)
    {
        steps ??= Run();
        finished = !steps.MoveNext();
        return finished;
    }

    public override void Assert(Context ctx) => c.Check("every step ran", finished);

    protected IntVec3 At(int band, int dx, int dz) => bands.RectOfBand(band).CenterCell + new IntVec3(dx, 0, dz);

    protected Building_ABStairs2 Link(string def, IntVec3 at)
    {
        for (int b = 0; b < bands.bandCount; b++)
            foreach (var x in CellRect.CenteredOn(bands.Translate(at, b), 3))
                foreach (var t in x.GetThingList(map).Where(t => t.def.defName == "Column").ToArray()) t.DeSpawn();
        map.roofCollapseBuffer.Clear();
        var link = ThingMaker.MakeThing(c.Def<ThingDef>(def), ThingDefOf.Steel);
        link.SetFactionDirect(Faction.OfPlayer);
        return (Building_ABStairs2)GenSpawn.Spawn(link, at, map, Rot4.North);
    }

    protected static List<Building_ABStairs2> Shaft(Building_ABStairs2 car) =>
        car.Counterparts.Append(car).OrderBy(x => ABBands.BandOf(x.Map, x.Position)).ToList();

    protected static void Heal(Pawn p)
    {
        foreach (var h in p.health.hediffSet.hediffs.Where(h => h.def.isBad).ToList()) p.health.RemoveHediff(h);
    }

    protected void Place(Pawn p, IntVec3 at)
    {
        if (!p.Spawned) GenSpawn.Spawn(p, at, map);
        p.jobs.StopAll();
        p.Position = at;
        p.Notify_Teleported();
    }

    protected IEnumerable Until(Func<bool> done, int ticks)
    {
        int end = Find.TickManager.TicksGame + ticks;
        while (!done() && Find.TickManager.TicksGame < end) yield return null;
    }

    protected void Water(int band, bool on)
    {
        foreach (var x in cars[band].OccupiedRect())
            map.terrainGrid.SetTerrain(x, c.Def<TerrainDef>(on ? "WaterDeep" : band > ground ? "AB_RoofSurface" : "Concrete"));
        map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
    }
}

public sealed class ElevatorRides : ElevatorCase
{
    private static readonly Harmony Hooks = new Harmony("aasb.test.elevator-rides");
    private static ElevatorRides active;

    public override string Id => "aasb.elevator-rides";
    public override string Intent => "Ride an elevator floor by floor";
    public override string[] RequiredDefs => new[] { "AB2_Elevator", "AB2_StairsUp", "CaravanPackingSpot", "DiningChair", "Table1x2c" };

    private bool animation;
    private Pawn rider, hauler, cow, sheep, warg, prisoner, raider;
    private readonly List<Pawn> crowd = new List<Pawn>();
    private IntVec3 lastGoal, startedAt;

    // What the watched pawn did since its last order.
    private Pawn watched, follower;
    private int began, holdStart, held, jobs, compared, holds, requests;
    // Pawns that vanilla keeps in the state where pawns block each other.
    private readonly HashSet<Pawn_MindState> fighting = new HashSet<Pawn_MindState>();
    private readonly List<int> floors = new List<int>();
    // Ticks from the first hold to each landing.
    private readonly List<int> landings = new List<int>();
    private readonly List<string> jumps = new List<string>();
    private readonly List<string> stuck = new List<string>();
    private Action onHold;
    private bool together;
    private readonly List<string> pair = new List<string>();
    // Offsets, scale and facing at the end of the last floor's clip, and +1 going up, -1 going down.
    private (float x, float z, float scale, int facing, int up)? lastPose;

    private static void OnCarry(Pawn pawn)
    {
        if (active == null || pawn != active.watched) return;
        active.holdStart = Find.TickManager.TicksGame;
        active.holds++;
        var then = active.onHold;
        active.onHold = null;
        then?.Invoke();
        if (active.began < 0) active.began = active.holdStart;
    }

    private static void AfterCarry(Pawn pawn)
    {
        // A ride on to the next floor starts where the last floor's clip ended. The rider leaves a floor 0.3 cells past
        // the middle of the car and comes onto the next one 0.3 cells short of it.
        if (active == null || pawn != active.watched || active.lastPose == null || !ABStairAnim.TryGetPose(pawn, out var pose)) return;
        var last = active.lastPose.Value;
        active.compared++;
        if (Mathf.Abs(pose.offX - last.x) > 0.05f || Mathf.Abs(pose.offZ + 0.6f * last.up - last.z) > 0.01f
            || Mathf.Abs(pose.sx - last.scale) > 0.01f || pose.facing != last.facing)
            active.jumps.Add($"{pose.offX:F2},{pose.offZ:F2}/{pose.sx:F2} after {last.x:F2},{last.z:F2}/{last.scale:F2}");
        active.lastPose = null;
    }

    private static void OnLanding(Pawn p)
    {
        if (active == null || p != active.watched) return;
        int now = Find.TickManager.TicksGame, band = ABBands.BandOf(p.Map, p.Position);
        active.held += now - active.holdStart;
        active.landings.Add(now - active.began);
        active.floors.Add(band);
        active.lastPose = ABStairAnim.TryGetPose(p, out var pose)
            ? (pose.offX, pose.offZ, pose.sx, pose.facing, band > ABBands.BandOf(p.Map, active.startedAt) ? 1 : -1) : null;
        if (active.follower == null) return;
        active.together &= active.follower.Position == p.Position;
        active.pair.Add(p.Position + " " + active.follower.Position);
    }

    private static void OnStuck(Pawn p) => active?.stuck.Add(p.LabelShort + " at " + p.Position);

    private static void OnRequest(PathRequest request)
    {
        if (active != null && request.pawn == active.watched) active.requests++;
    }

    private static void KeepFighting(Pawn_MindState __instance)
    {
        if (active != null && active.fighting.Contains(__instance)) __instance.anyCloseHostilesRecently = true;
    }

    private static void OnJob(Pawn ___pawn)
    {
        if (active != null && ___pawn == active.watched) active.jobs++;
    }

    private Pawn Generate(string kind, Faction faction)
    {
        var p = PawnGenerator.GeneratePawn(new PawnGenerationRequest(c.Def<PawnKindDef>(kind), faction, forceGenerateNewPawn: true,
            canGeneratePawnRelations: false, allowDowned: false, validatorPostGear: x => !x.RaceProps.Humanlike
                || (x.DevelopmentalStage == DevelopmentalStage.Adult && !x.WorkTypeIsDisabled(WorkTypeDefOf.Hauling)
                    && !x.WorkTypeIsDisabled(WorkTypeDefOf.Handling))));
        Heal(p);
        return p;
    }

    private void Watch(Pawn p)
    {
        watched = p;
        startedAt = p.Position;
        follower = null;
        began = -1;
        held = jobs = compared = holds = requests = 0;
        lastPose = null;
        floors.Clear();
        landings.Clear();
        jumps.Clear();
        stuck.Clear();
    }

    // When a ride of n floors should land on each of them.
    private static IEnumerable<int> Schedule(int n) => Enumerable.Range(1, n).Select(i => 45 + 20 * i + (i == n ? 45 : 0));

    private bool Order(Pawn p, IntVec3 goal)
    {
        Watch(p);
        lastGoal = goal;
        var job = JobMaker.MakeJob(JobDefOf.Goto, goal);
        job.collideWithPawns = fighting.Contains(p.mindState);
        if (p.drafter != null && p.IsColonist) return p.jobs.TryTakeOrderedJob(job);
        job.playerForced = true;
        p.jobs.StartJob(job, JobCondition.InterruptForced);
        return true;
    }

    private (float cost, string via) Route(IntVec3 from, IntVec3 to, Pawn pawn)
    {
        using var path = map.pathFinder.FindPathNow(from, to, TraverseParms.For(pawn), null, PathEndMode.OnCell);
        if (!path.Found) return (-1, "none");
        var n = path.NodesReversed;
        var via = Enumerable.Range(1, n.Count - 1).Where(i => !ABBands.SameBand(map, n[i], n[i - 1]))
            .Select(i => ((Building_ABStairs2)n[i].GetEdifice(map)).LinksAllLevels ? "elevator" : "stairs").Distinct();
        return (path.TotalCost, string.Join("+", via));
    }

    private bool Passes(Pawn p, IntVec3 to)
    {
        map.reachability.ClearCache();
        bool reach = map.reachability.CanReach(p.Position, to, PathEndMode.OnCell, TraverseParms.For(p));
        bool route = Route(p.Position, to, p).cost >= 0;
        if (reach != route) c.Check(p.KindLabel + ": reachability and the path search agree", false, new { reach, route });
        return route;
    }

    private void Unlink(IEnumerable<Building_ABStairs2> links)
    {
        foreach (var x in links) ABWormhole.Unlink(x, map);
    }

    private void Relink(IEnumerable<Building_ABStairs2> links)
    {
        foreach (var x in links)
            foreach (var far in x.Counterparts) ABWormhole.Link(x, far);
        map.reachability.ClearCache();
    }

    public override void Setup(Context ctx)
    {
        base.Setup(ctx);
        active = this;
        animation = ABMod.Settings.transitAnim;
        ABMod.Settings.transitAnim = true;
        rider = c.SpawnPawn("rider", "Colonist", At(0, -16, 5), Faction.OfPlayer);
        Heal(rider);
        rider.drafter.Drafted = true;
        for (int i = 0; i < 12; i++) crowd.Add(Generate("Colonist", Faction.OfPlayer));
        // The rider may not be able to haul.
        hauler = Generate("Colonist", Faction.OfPlayer);
        cow = Generate("Cow", Faction.OfPlayer);
        sheep = Generate("Sheep", Faction.OfPlayer);
        warg = Generate("Warg", null);
        var foes = Find.FactionManager.AllFactions.FirstOrDefault(f => f.HostileTo(Faction.OfPlayer) && f.def.humanlikeFaction);
        if (foes == null)
        {
            foes = FactionGenerator.NewGeneratedFaction(new FactionGeneratorParms(FactionDefOf.Pirate, default, true));
            Find.FactionManager.Add(foes);
            foes.SetRelationDirect(Faction.OfPlayer, FactionRelationKind.Hostile, false);
        }
        raider = Generate("Pirate", foes);
        prisoner = Generate("Colonist", foes);
        var pather = AccessTools.TypeByName("AsAboveSoBelow.ABWormholePather");
        HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(ElevatorRides), name);
        Hooks.Patch(AccessTools.Method(pather, "CarryNative"), Hook(nameof(OnCarry)), Hook(nameof(AfterCarry)));
        Hooks.Patch(AccessTools.Method(typeof(ABStairAnim), "NotifyCarried"), Hook(nameof(OnLanding)));
        Hooks.Patch(AccessTools.Method(typeof(ABStuckWatchdog), "Report"), Hook(nameof(OnStuck)));
        Hooks.Patch(AccessTools.Method(typeof(Pawn_JobTracker), "StartJob"), Hook(nameof(OnJob)));
        Hooks.Patch(AccessTools.Method(typeof(PathFinder), "PushRequest"), Hook(nameof(OnRequest)));
        Hooks.Patch(AccessTools.Method(typeof(Pawn_MindState), "MindStateTickInterval"), postfix: Hook(nameof(KeepFighting)));
        c.RemoveRejectedPawnRelations();
    }

    protected override IEnumerator Run()
    {
        Links();
        Prices();
        WhoMayRide();
        StairsOrElevator();
        ChairAbove();
        foreach (var x in Rides()) yield return x;
        foreach (var x in OthersRide()) yield return x;
        foreach (var x in Roped(false)) yield return x;
        foreach (var x in Roped(true)) yield return x;
        foreach (var x in BlockedFloor()) yield return x;
        foreach (var x in BlockedExit()) yield return x;
        foreach (var x in Replanned()) yield return x;
        foreach (var x in StairsThenElevator()) yield return x;
        foreach (var x in Chase()) yield return x;
        foreach (var x in Crowd()) yield return x;
        foreach (var x in Haul()) yield return x;
        foreach (var x in NoAnimation()) yield return x;
        foreach (var x in Destroyed()) yield return x;
        // The final save catches the rider partway up, asking for a way past blocked exits.
        Place(rider, At(0, -16, 5));
        rider.drafter.Drafted = true;
        Order(rider, At(top, -16, 5));
        foreach (var x in Until(() => floors.Count == 2, 900)) yield return x;
        rider.CurJob.collideWithPawns = true;
        BlockAll(bands.Translate(rider.Position, 3));
        requests = 0;
        foreach (var x in Until(() => requests > 0, 100)) yield return x;
        c.Check("the save catches the rider between floors", requests > 0 && ABWormholePather.IsCrossing(rider)
            && ABBands.BandOf(map, rider.Position) == 2, new { floors, at = rider.Position.ToString() });
    }

    private void Links()
    {
        var pairs = new List<KeyValuePair<Building_Door, Building_Door>>();
        ABWormhole.CollectPairs(map, pairs);
        c.Check("a shaft of n floors has n - 1 links, each between adjacent floors", bands.bandCount == 7 && cars.Count == 7
            && pairs.Count == 6 && pairs.All(p => Math.Abs(ABBands.BandOf(map, p.Key.Position) - ABBands.BandOf(map, p.Value.Position)) == 1),
            new { bands = bands.bandCount, cars = cars.Count, pairs = pairs.Count });
        c.Check("every car still lists all the others", cars.All(x => x.Counterparts.Count == 6));
    }

    private void Prices()
    {
        IntVec3 from = At(0, -16, 5);
        var extra = new List<float>();
        var estimates = new List<float>();
        for (int n = 1; n <= top; n++)
        {
            IntVec3 to = At(n, -16, 5);
            float held = Route(from, to, rider).cost;
            ABMod.Settings.transitAnim = false;
            float free = Route(from, to, rider).cost;
            ABMod.Settings.transitAnim = true;
            extra.Add(held - free);
            c.Check("trip estimate for " + n + " floors", ABWormhole.TryEstimateTrip(map, from, to, rider, out float length));
            estimates.Add(length);
        }
        c.Check("the path search adds 90 ticks per ride and 20 per floor", extra.Select((x, i) => x == 110 + 20 * i).All(x => x), extra);
        c.Check("the trip estimate grows in the same proportion",
            estimates.Select((x, i) => Mathf.Abs(x - estimates[0] - 7f * 20 * i / 90) < 0.01f).All(x => x), estimates);
        float walk = 2 * (cars[0].Position - from).LengthHorizontal;
        c.Check("the trip estimate charges getting on and off once", Mathf.Abs(estimates[0] - walk - 7f * 110 / 90) < 0.01f,
            new { estimate = estimates[0], walk });
    }

    private void WhoMayRide()
    {
        var who = new List<(string name, Pawn pawn)> { ("prisoner", prisoner), ("unroped cow", cow), ("wild warg", warg), ("raider", raider), ("colonist", rider) };
        for (int i = 0; i < who.Count; i++) Place(who[i].pawn, At(ground, -16 + i, 6));
        prisoner.guest.SetGuestStatus(Faction.OfPlayer, GuestStatus.Prisoner);
        IntVec3 to = At(ground + 1, -12, 6);
        var open = who.Where(x => Passes(x.pawn, to) && Passes(x.pawn, At(top, -12, 6))).Select(x => x.name).ToList();
        c.Check("everyone may ride one floor or to the top", open.Count == who.Count, open);

        cars[3].SetForbidden(true, false);
        c.Check("forbidding one car forbids them all", cars.All(x => x.IsForbidden(Faction.OfPlayer)));
        var elevator = who.Where(x => Passes(x.pawn, to)).Select(x => x.name).ToList();
        cars[0].SetForbidden(false, false);
        Unlink(cars);
        var stair = Link("AB2_StairsUp", At(ground, 10, 0));
        var stairsOpen = who.Where(x => Passes(x.pawn, to)).Select(x => x.name).ToList();
        stair.SetForbidden(true, false);
        var stairs = who.Where(x => Passes(x.pawn, to)).Select(x => x.name).ToList();
        stair.Destroy();
        Relink(cars);
        c.Check("a forbidden elevator stops exactly the pawns forbidden stairs stop, colonists and their animals among them",
            stairsOpen.Count == who.Count && elevator.SequenceEqual(stairs) && !elevator.Contains("colonist")
            && !elevator.Contains("unroped cow"), new { elevator, stairs, stairsOpen });
        foreach (var x in who.Where(x => x.pawn != rider)) x.pawn.DeSpawn();
    }

    private void StairsOrElevator()
    {
        var stairs = Enumerable.Range(ground, 3).SelectMany(b => Shaft(Link("AB2_StairsUp", At(b, -8 + (b % 2) * 4, 0)))).ToList();
        bool cheapest = true;
        var seen = new List<object>();
        foreach (int n in new[] { 1, 2, 3 })
        {
            IntVec3 from = At(ground, -13, 2), to = At(ground + n, -13, 2);
            Unlink(stairs);
            float byElevator = Route(from, to, rider).cost;
            Relink(stairs);
            Unlink(cars);
            float byStairs = Route(from, to, rider).cost;
            Relink(cars);
            var both = Route(from, to, rider);
            cheapest &= byElevator > 0 && byStairs > 0 && both.cost <= Math.Min(byElevator, byStairs)
                && (both.cost < Math.Min(byElevator, byStairs) || both.via == (byElevator < byStairs ? "elevator" : "stairs"));
            seen.Add(new { floors = n, byElevator, byStairs, both.cost, both.via });
            if (n == 3) c.Check("three floors are quicker by elevator", both.via == "elevator", seen);
        }
        foreach (var x in stairs) if (x.Spawned) x.Destroy();
        c.Check("the colonist takes the cheaper way", cheapest, seen);
    }

    private void ChairAbove()
    {
        var chair = GenSpawn.Spawn(ThingMaker.MakeThing(c.Def<ThingDef>("DiningChair"), ThingDefOf.Steel), At(ground + 3, -16, 0), map, Rot4.East);
        var table = GenSpawn.Spawn(ThingMaker.MakeThing(c.Def<ThingDef>("Table1x2c"), ThingDefOf.Steel), chair.Position + IntVec3.East, map, Rot4.North);
        chair.SetFaction(Faction.OfPlayer);
        table.SetFaction(Faction.OfPlayer);
        Place(rider, At(ground, -16, 0));
        float cost = 7f * 150 / 90 + 2 * (chair.Position - cars[ground + 3].Position).LengthHorizontal;
        var search = AccessTools.Method(typeof(Patch_ToilsIngest_ABCrossLevelChair), "TryFindCrossLevelChair");
        IntVec3? Seat(float radius)
        {
            object[] args = { rider, map, radius, IntVec3.Invalid };
            return (bool)search.Invoke(null, args) ? (IntVec3)args[3] : null;
        }
        IntVec3? within = Seat(cost + 0.01f), beyond = Seat(cost - 0.01f);
        c.Check("a chair three floors up costs one three-floor ride", within == chair.Position && beyond == null,
            new { cost, within = within?.ToString(), beyond = beyond?.ToString() });

        // A second shaft still gets there when a middle floor of the near one is blocked.
        var second = Shaft(Link("AB2_Elevator", At(ground, 6, 0)));
        Water(ground + 2, true);
        map.reachability.ClearCache();
        float detour = 7f * 150 / 90 + (rider.Position - second[ground].Position).LengthHorizontal
            + (chair.Position - second[ground + 3].Position).LengthHorizontal;
        within = Seat(detour + 0.01f);
        beyond = Seat(detour - 0.01f);
        c.Check("a shaft blocked below the chair doesn't count, the way round by another shaft does", within == chair.Position
            && beyond == null && rider.CanReach(chair, PathEndMode.OnCell, Danger.Deadly),
            new { cost, detour, within = within?.ToString(), beyond = beyond?.ToString() });
        Water(ground + 2, false);
        second[0].Destroy();
        chair.Destroy();
        table.Destroy();
    }

    private IEnumerable Rides()
    {
        Place(rider, At(0, -16, 5));
        foreach (var (from, to) in new[] { (0, 1), (1, 4), (4, top), (top, 0), (0, top) })
        {
            int n = Math.Abs(to - from), up = Math.Sign(to - from);
            Order(rider, At(to, -16, 5));
            foreach (var x in Until(() => rider.Position == lastGoal, 1200)) yield return x;
            c.Check($"ride {from} to {to}: held {90 + 20 * n} ticks, landing on each floor in time", held == 90 + 20 * n
                && landings.SequenceEqual(Schedule(n)), new { held, landings });
            c.Check($"ride {from} to {to}: seen on every floor in order, then arrives", rider.Position == lastGoal
                && floors.SequenceEqual(Enumerable.Range(1, n).Select(i => from + up * i)), new { floors, at = rider.Position.ToString() });
            c.Check($"ride {from} to {to}: one movement, no stuck report", compared == n - 1 && jumps.Count == 0 && stuck.Count == 0,
                new { compared, jumps, stuck });
        }
    }

    private IEnumerable OthersRide()
    {
        foreach (var (name, p) in new[] { ("prisoner", prisoner), ("unroped cow", cow), ("wild warg", warg) })
        {
            Place(p, At(ground, -16, 5));
            Order(p, At(ground + 2, -16, 5));
            foreach (var x in Until(() => p.Position == lastGoal, 1500)) yield return x;
            c.Check(name + " rides two floors", floors.SequenceEqual(new[] { ground + 1, ground + 2 }) && landings.SequenceEqual(Schedule(2)),
                new { floors, landings, at = p.Position.ToString(), job = p.CurJobDef?.defName });
            p.DeSpawn();
        }
    }

    private IEnumerable Roped(bool blocked)
    {
        var spot = (Building)GenSpawn.Spawn(c.Def<ThingDef>("CaravanPackingSpot"), At(ground + 3, -14, 4), map);
        spot.SetFaction(Faction.OfPlayer);
        rider.drafter.Drafted = false;
        Place(rider, At(ground, -16, 4));
        Place(sheep, At(ground, -15, 4));
        Order(rider, rider.Position);
        var job = JobMaker.MakeJob(c.Def<JobDef>("RopeRoamerToHitchingPost"), sheep, spot);
        job.playerForced = true;
        job.collideWithPawns = blocked;
        rider.jobs.StartJob(job, JobCondition.InterruptForced);
        follower = sheep;
        together = true;
        pair.Clear();
        // Keep the animal on the far side of the car's entry cell until the first floor.
        foreach (var x in Until(() => ABWormholePather.IsCrossing(rider), 900)) yield return x;
        IntVec3 entry = rider.Position, behind = entry + (blocked ? new IntVec3(2, 0, 2) : new IntVec3(3, 0, 2));
        sheep.Position = behind;
        sheep.Notify_Teleported();
        sheep.jobs.StartJob(JobMaker.MakeJob(JobDefOf.Wait, 80), JobCondition.InterruptForced);
        c.Check("the animal is near the entry cell but not near the car's own position", behind.InHorDistOf(entry, 4f)
            && (blocked || !behind.InHorDistOf(cars[ground].Position, 4f)) && sheep.roping.RopedByPawn == rider, new { entry = entry.ToString(), behind = behind.ToString() });
        IntVec3 exit = bands.Translate(entry, ground + 1);
        if (blocked) Block(0, exit);
        foreach (var x in Until(() => sheep.roping.RopedToHitchingSpot == spot, 2500)) yield return x;
        c.Check("a roped animal and its handler ride three floors together" + (blocked ? " past a blocked exit" : ""), together
            && (!blocked || (crowd[0].Position == exit && holds == 4)) && sheep.roping.RopedToHitchingSpot == spot
            && floors.SequenceEqual(new[] { ground + 1, ground + 2, ground + 3 }),
            new { pair, floors, sheep = sheep.Position.ToString(), handler = rider.Position.ToString() });
        Unblock();
        sheep.roping.BreakAllRopes();
        sheep.DeSpawn();
        spot.Destroy();
        rider.drafter.Drafted = true;
    }

    private IEnumerable BlockedFloor()
    {
        IntVec3 goal = At(ground + 3, -16, 5);
        Place(rider, At(ground, -16, 5));
        Water(ground + 2, true);
        c.Check("a blocked floor cuts the shaft there", !Passes(rider, goal) && Passes(rider, At(ground + 1, -16, 5)));
        Order(rider, goal);
        foreach (var x in Until(() => false, 300)) yield return x;
        c.Check("an order past the blocked floor ends without a job loop", jobs < 5 && floors.Count == 0
            && ABBands.BandOf(map, rider.Position) == ground, new { jobs, floors, job = rider.CurJobDef?.defName });
        Water(ground + 2, false);
        c.Check("unblocking restores the way", Passes(rider, goal));

        // Blocked while the rider is already on its way: it gets off where it is.
        Order(rider, goal);
        foreach (var x in Until(() => floors.Count == 1, 900)) yield return x;
        Water(ground + 2, true);
        foreach (var x in Until(() => false, 300)) yield return x;
        c.Check("a floor blocked mid-ride ends the order without a job loop", jobs < 5 && !ABWormholePather.IsCrossing(rider)
            && ABBands.BandOf(map, rider.Position) == ground + 1, new { jobs, floors, at = rider.Position.ToString() });
        Water(ground + 2, false);
        Order(rider, goal);
        foreach (var x in Until(() => rider.Position == goal, 900)) yield return x;
        c.Check("after unblocking the rider gets there", rider.Position == goal);
    }

    // Vanilla's collision rule needs close hostiles and jobs that collide. Keep both for the rider and a standing pawn.
    private void Block(int i, IntVec3 at) => Block(crowd[i], at);

    private void Block(Pawn p, IntVec3 at)
    {
        Place(p, at);
        if (p.drafter != null) p.drafter.Drafted = true;
        var wait = JobMaker.MakeJob(JobDefOf.Wait);
        wait.collideWithPawns = true;
        p.jobs.StartJob(wait, JobCondition.InterruptForced);
        foreach (var x in new[] { p, rider })
        {
            fighting.Add(x.mindState);
            x.mindState.anyCloseHostilesRecently = true;
        }
    }

    private void BlockAll(IntVec3 exit)
    {
        var exits = exit.GetEdifice(map).OccupiedRect().Cells.OrderBy(x => x == exit ? 0 : 1).ToList();
        for (int i = 0; i < 4; i++) Block(i, exits[i]);
    }

    private void Unblock()
    {
        foreach (var x in fighting) x.anyCloseHostilesRecently = false;
        fighting.Clear();
        foreach (var x in crowd.Where(x => x.Spawned).ToList()) x.DeSpawn();
    }

    private bool Blocked(IntVec3 exit) => PawnUtility.PawnBlockingPathAt(exit, rider) != null;

    private static IntVec3 Mouth(Building_Door link) => ABLinkApproach.TryGet(link, out var approach) ? approach.mouth : IntVec3.Invalid;

    // A pawn stands on the cell the rider is about to get off on.
    private IEnumerable BlockedExit()
    {
        IntVec3 exit = IntVec3.Invalid, goal = At(ground + 3, -16, 5);
        IEnumerable Begin(IntVec3 to, int landed)
        {
            Place(rider, At(ground, -16, 5));
            fighting.Add(rider.mindState);
            Order(rider, to);
            foreach (var x in Until(() => floors.Count == landed && ABWormholePather.IsCrossing(rider), 900)) yield return x;
        }

        foreach (bool animated in new[] { true, false })
        {
            ABMod.Settings.transitAnim = animated;
            bool blocked = false;
            // Without the animation there is no hold to wait for, so block the exit as the crossing starts.
            onHold = () =>
            {
                Block(0, exit = bands.Translate(rider.Position, ground + 1));
                blocked = Blocked(exit);
            };
            foreach (var x in Begin(At(ground + 1, -16, 5), 0)) yield return x;
            foreach (var x in Until(() => rider.Position == lastGoal, 900)) yield return x;
            c.Check("one exit blocked, animation " + (animated ? "on" : "off") + ": the rider gets off by another cell of the car",
                blocked && crowd[0].Position == exit && rider.Position == lastGoal && holds == 2 && jobs <= 2 && requests <= 4
                && (!animated || landings[0] < 110 + 110 + 30), new { blocked, holds, jobs, requests, landings, at = rider.Position.ToString() });
            Unblock();
        }
        ABMod.Settings.transitAnim = true;

        foreach (bool planned in new[] { true, false })
        {
            foreach (var x in Begin(At(ground + 1, -16, 5), 0)) yield return x;
            IntVec3 entry = rider.Position;
            exit = bands.Translate(entry, ground + 1);
            BlockAll(exit);
            foreach (var x in Until(() => false, 410)) yield return x;
            c.Check("every exit blocked: the rider waits with its hold done, asking for a way at vanilla's pace", rider.Position == entry
                && ABWormholePather.IsCrossing(rider) && Blocked(exit) && holds == 1 && jobs == 1 && requests >= 10 && requests <= 22,
                new { holds, jobs, requests, at = rider.Position.ToString() });
            int opened = Find.TickManager.TicksGame - began;
            crowd[planned ? 0 : 1].DeSpawn();
            foreach (var x in Until(() => rider.Position == lastGoal, 600)) yield return x;
            c.Check(planned ? "its own exit clears: the rider gets off at once" : "another exit clears: the rider gets off there",
                rider.Position == lastGoal && jobs <= 2 && (planned ? holds == 1 && landings[0] <= opened + 1 : holds == 2 && crowd[0].Position == exit),
                new { opened, landings, holds, jobs, at = rider.Position.ToString() });
            Unblock();
        }

        // The blocker is a whole floor away from both the rider and its goal.
        foreach (var x in Begin(goal, 1)) yield return x;
        exit = bands.Translate(rider.Position, ground + 2);
        Block(0, exit);
        foreach (var x in Until(() => rider.Position == goal, 900)) yield return x;
        c.Check("an exit blocked halfway up a longer ride: the rider goes on by another cell of the car", rider.Position == goal
            && crowd[0].Position == exit && floors.SequenceEqual(new[] { ground + 1, ground + 2, ground + 3 }) && holds == 4 && jobs <= 2,
            new { floors, landings, holds, jobs, requests, at = rider.Position.ToString() });
        Unblock();

        // An enemy or a colonist on the only way up.
        Unlink(cars);
        var stairs = Link("AB2_StairsUp", At(ground, -10, 0));
        IntVec3 landing = Mouth(stairs.Counterparts.Single());
        foreach (var blocker in new[] { raider, crowd[0] })
        {
            foreach (var x in Begin(At(ground + 1, -13, 5), 0)) yield return x;
            IntVec3 entry = rider.Position;
            var order = rider.CurJob;
            Block(blocker, exit = landing);
            foreach (var x in Until(() => rider.CurJob != order, 600)) yield return x;
            int waited = Find.TickManager.TicksGame - began - 90;
            bool enemy = blocker == raider;
            c.Check(enemy ? "an enemy on the only way up: the rider gives up after 180 ticks" : "a colonist on the only way up: the rider keeps waiting",
                rider.Position == entry && Blocked(exit) && (enemy ? waited >= 180 && waited <= 185 && !ABWormholePather.IsCrossing(rider)
                    : rider.CurJob == order && ABWormholePather.IsCrossing(rider)),
                new { waited, jobs, requests, job = rider.CurJobDef?.defName, at = rider.Position.ToString() });
            Unblock();
            if (enemy) raider.DeSpawn();
        }
        stairs.Destroy();
        Relink(cars);
    }

    // The cell the rider is about to step out on is blocked, so it takes another cell of the same car.
    private IEnumerable Replanned()
    {
        Place(rider, At(0, -16, 5));
        Order(rider, At(top, -16, 5));
        foreach (var x in Until(() => floors.Count == 2, 900)) yield return x;
        int band = ABBands.BandOf(map, rider.Position);
        IntVec3 exit = bands.Translate(rider.Position, band + 1);
        var terrain = exit.GetTerrain(map);
        map.terrainGrid.SetTerrain(exit, c.Def<TerrainDef>("WaterDeep"));
        map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
        Watch(rider);
        foreach (var x in Until(() => rider.Position == lastGoal, 1200)) yield return x;
        c.Check("a rider that replans mid-ride gets on again", rider.Position == lastGoal && band == 2 && jobs <= 1
            && landings.SequenceEqual(Schedule(top - band)), new { band, jobs, landings, floors });
        map.terrainGrid.SetTerrain(exit, terrain);
        map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
    }

    private IEnumerable StairsThenElevator()
    {
        var stairs = Link("AB2_StairsUp", At(ground, -10, 0));
        Water(ground, true);
        Place(rider, At(ground, -13, 5));
        IntVec3 goal = At(top, -16, 5);
        var priced = Route(rider.Position, goal, rider);
        ABMod.Settings.transitAnim = false;
        float free = Route(rider.Position, goal, rider).cost;
        ABMod.Settings.transitAnim = true;
        Order(rider, goal);
        foreach (var x in Until(() => rider.Position == goal, 1500)) yield return x;
        int expected = 90 + 90 + 20 * (top - ground - 1);
        c.Check("stairs and then an elevator hold the pawn as long as the path search says", rider.Position == goal
            && priced.via.Contains("stairs") && priced.via.Contains("elevator") && held == expected && priced.cost - free == expected
            && floors.SequenceEqual(Enumerable.Range(ground + 1, top - ground)), new { priced.via, price = priced.cost - free, held, expected, floors });
        Water(ground, false);
        stairs.Destroy();
    }

    private IEnumerable Chase()
    {
        var chaser = crowd[0];
        Place(rider, At(0, -16, 5));
        Place(chaser, At(0, -6, 5));
        chaser.drafter.Drafted = true;
        Order(rider, At(top, -16, 5));
        foreach (var x in Until(() => floors.Count == 1, 900)) yield return x;
        Watch(chaser);
        var job = JobMaker.MakeJob(JobDefOf.FollowClose, rider);
        job.followRadius = 3f;
        chaser.jobs.StartJob(job, JobCondition.InterruptForced);
        bool Reached() => ABBands.SameBand(map, chaser.Position, rider.Position) && chaser.Position.InHorDistOf(rider.Position, 3f);
        foreach (var x in Until(() => rider.Position == lastGoal && Reached(), 2500)) yield return x;
        c.Check("a pawn following a rider several floors up reaches it without a job loop", rider.Position == lastGoal && Reached()
            && jobs <= 2 && stuck.Count == 0, new { jobs, stuck, floors, at = chaser.Position.ToString(), rider = rider.Position.ToString() });
    }

    private IEnumerable Crowd()
    {
        Place(rider, At(ground, 20, 20));
        IntVec3 Start(int i) => At(i % 2 == 0 ? 0 : top, -24 + i, 6);
        IntVec3 Goal(int i) => At(i % 2 == 0 ? top : 0, -24 + i, 6);
        for (int i = 0; i < crowd.Count; i++)
        {
            Place(crowd[i], Start(i));
            crowd[i].drafter.Drafted = true;
            Order(crowd[i], Goal(i));
        }
        int start = Find.TickManager.TicksGame;
        foreach (var x in Until(() => crowd.Select((p, i) => p.Position == Goal(i)).All(x => x), 2000)) yield return x;
        c.Check("a crowd riding both ways all arrive", crowd.Select((p, i) => p.Position == Goal(i)).All(x => x),
            new { ticks = Find.TickManager.TicksGame - start, stuck });
        foreach (var p in crowd.Skip(4)) p.Destroy();
        foreach (var p in crowd.Take(4)) p.DeSpawn();
    }

    private IEnumerable Haul()
    {
        var steel = ThingMaker.MakeThing(ThingDefOf.Steel);
        steel.stackCount = 17;
        GenSpawn.Spawn(steel, At(top, -24, 3), map).SetForbidden(false, false);
        var zone = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, map.zoneManager);
        map.zoneManager.RegisterZone(zone);
        zone.settings.Priority = StoragePriority.Critical;
        foreach (var x in CellRect.CenteredOn(At(ground, -26, 4), 1)) zone.AddCell(x);
        Place(hauler, At(ground, -16, 5));
        hauler.workSettings.EnableAndInitialize();
        foreach (var w in DefDatabase<WorkTypeDef>.AllDefs.Where(w => !hauler.WorkTypeIsDisabled(w)))
            hauler.workSettings.SetPriority(w, w == WorkTypeDefOf.Hauling ? 1 : 0);
        int Delivered() => zone.AllContainedThings.Where(t => t.def == ThingDefOf.Steel).Sum(t => t.stackCount);
        foreach (var x in Until(() =>
        {
            foreach (var n in hauler.needs.AllNeeds) n.CurLevel = n.MaxLevel;
            return Delivered() == 17;
        }, 2500)) yield return x;
        c.Check("a colonist hauls from the top floor to the ground", Delivered() == 17,
            new { delivered = Delivered(), job = hauler.CurJobDef?.defName, at = hauler.Position.ToString() });
        hauler.Destroy();
        zone.Delete();
    }

    private IEnumerable NoAnimation()
    {
        ABMod.Settings.transitAnim = false;
        Place(rider, At(0, -16, 5));
        Order(rider, At(top, -16, 5));
        foreach (var x in Until(() => rider.Position == lastGoal, 900)) yield return x;
        c.Check("with the animation off the ride has no hold but still visits every floor", rider.Position == lastGoal
            && held == 0 && floors.SequenceEqual(Enumerable.Range(1, top)), new { held, floors });
        ABMod.Settings.transitAnim = true;
    }

    private IEnumerable Destroyed()
    {
        var second = Shaft(Link("AB2_Elevator", At(ground, 20, 2)));
        c.Check("a second shaft has its own links", ABWormhole.PairCount(map) == 12, ABWormhole.PairCount(map));
        Place(rider, At(0, 24, 5));
        Order(rider, At(top, 24, 5));
        foreach (var x in Until(() => floors.Count == 3, 900)) yield return x;
        bool riding = second[3].OccupiedRect().Contains(rider.Position);
        second[5].Destroy();
        c.Check("destroying one car mid-ride removes the whole shaft and its links", riding && second.All(x => !x.Spawned)
            && ABWormhole.PairCount(map) == 6, new { riding, pairs = ABWormhole.PairCount(map) });
        foreach (var x in Until(() => rider.Position == lastGoal, 2500)) yield return x;
        c.Check("the rider goes on by the other shaft", rider.Position == lastGoal && !ABWormholePather.IsCrossing(rider),
            new { at = rider.Position.ToString(), floors });
    }

    public override void AfterReload(Context ctx)
    {
        var loaded = ctx.Subject<Pawn>("rider");
        int band = ABBands.BandOf(ctx.Map, loaded.Position);
        active = this;
        foreach (var p in ctx.Map.mapPawns.AllPawnsSpawned) p.mindState.anyCloseHostilesRecently = false;
        Watch(loaded);
        ctx.Check("the reloaded rider still has its order and the shaft its links", loaded.CurJobDef == JobDefOf.Goto
            && loaded.CurJob.targetA.Cell == lastGoal && ABWormhole.PairCount(ctx.Map) == 6,
            new { job = loaded.CurJobDef?.defName, pairs = ABWormhole.PairCount(ctx.Map) });
        ctx.Wait(() => loaded.Position == lastGoal, 1200, 30, "saved ride never finished");
        active = null;
        ctx.Check("the saved ride finishes, getting on again where it was saved", loaded.Position == lastGoal && band == 2
            && landings.SequenceEqual(Schedule(top - band)), new { band, landings, floors });
    }

    public override void Teardown(Context ctx)
    {
        Hooks.UnpatchAll(Hooks.Id);
        ABMod.Settings.transitAnim = animation;
        active = null;
    }
}

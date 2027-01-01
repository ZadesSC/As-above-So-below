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
//                        stairs or elevator, a chair three floors up, a roped animal, a blocked floor, a crowd both ways,
//                        hauling, the animation setting, a car destroyed mid-ride, and a save halfway up.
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

public sealed class ElevatorRides : Rwtf.Scenario
{
    private static readonly Harmony Hooks = new Harmony("aasb.test.elevator-rides");
    private static ElevatorRides active;

    public override string Id => "aasb.elevator-rides";
    public override string Intent => "Ride an elevator floor by floor";
    public override string EvidenceLevel => "assigned-job";
    public override string ProgressionMode => "native-frames-v1";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };
    public override string[] RequiredDefs => new[] { "AB2_Elevator", "AB2_StairsUp", "CaravanPackingSpot", "DiningChair", "Table1x2c" };
    public override FixtureProvider Fixture => new ElevatorRidesFixture();

    private Context c;
    private Map map;
    private ABBandMap bands;
    private int ground, top;
    private IEnumerator steps;
    private bool finished, animation;
    private Pawn rider, hauler, cow, sheep, warg, prisoner, raider;
    private readonly List<Pawn> crowd = new List<Pawn>();
    private List<Building_ABStairs2> cars;
    private IntVec3 lastGoal;

    // What the watched pawn did since its last order.
    private Pawn watched, follower;
    private int began, carried, jobs;
    private readonly List<int> floors = new List<int>();
    private readonly List<string> jumps = new List<string>();
    private readonly List<string> stuck = new List<string>();
    private bool together;
    private readonly List<string> pair = new List<string>();
    // Side offset, scale and facing at the end of the last floor's clip.
    private (float x, float scale, int facing)? lastPose;

    private static void OnCarry(Pawn pawn)
    {
        if (active == null || pawn != active.watched) return;
        if (active.began < 0) active.began = Find.TickManager.TicksGame;
    }

    private static void AfterCarry(Pawn pawn)
    {
        // A ride on to the next floor starts where the last floor's clip ended.
        if (active == null || pawn != active.watched || active.lastPose == null || !ABStairAnim.TryGetPose(pawn, out var pose)) return;
        var last = active.lastPose.Value;
        if (Mathf.Abs(pose.offX - last.x) > 0.05f || Mathf.Abs(pose.sx - last.scale) > 0.01f || pose.facing != last.facing)
            active.jumps.Add($"{pose.offX:F2}/{pose.sx:F2} after {last.x:F2}/{last.scale:F2}");
        active.lastPose = null;
    }

    private static void OnLanding(Pawn p)
    {
        if (active == null || p != active.watched) return;
        active.carried = Find.TickManager.TicksGame;
        active.floors.Add(ABBands.BandOf(p.Map, p.Position));
        active.lastPose = ABStairAnim.TryGetPose(p, out var pose) ? (pose.offX, pose.sx, pose.facing) : null;
        if (active.follower == null) return;
        active.together &= active.follower.Position == p.Position;
        active.pair.Add(p.Position + " " + active.follower.Position);
    }

    private static void OnStuck(Pawn p) => active?.stuck.Add(p.LabelShort + " at " + p.Position);

    private static void OnJob(Pawn ___pawn)
    {
        if (active != null && ___pawn == active.watched) active.jobs++;
    }

    private IntVec3 At(int band, int dx, int dz)
    {
        var r = bands.RectOfBand(band);
        return new IntVec3(r.minX + r.Width / 2 + dx, 0, r.minZ + r.Height / 2 + dz);
    }

    private Building_ABStairs2 Link(string def, IntVec3 at)
    {
        for (int b = 0; b < bands.bandCount; b++)
            foreach (var x in CellRect.CenteredOn(bands.Translate(at, b), 3))
                foreach (var t in x.GetThingList(map).Where(t => t.def.defName == "Column").ToArray()) t.DeSpawn();
        map.roofCollapseBuffer.Clear();
        var link = ThingMaker.MakeThing(c.Def<ThingDef>(def), ThingDefOf.Steel);
        link.SetFactionDirect(Faction.OfPlayer);
        return (Building_ABStairs2)GenSpawn.Spawn(link, at, map, Rot4.North);
    }

    private static List<Building_ABStairs2> Shaft(Building_ABStairs2 car) =>
        car.Counterparts.Append(car).OrderBy(x => ABBands.BandOf(x.Map, x.Position)).ToList();

    private Pawn Generate(string kind, Faction faction)
    {
        var p = PawnGenerator.GeneratePawn(new PawnGenerationRequest(c.Def<PawnKindDef>(kind), faction, forceGenerateNewPawn: true,
            canGeneratePawnRelations: false, allowDowned: false, validatorPostGear: x => !x.RaceProps.Humanlike
                || (x.DevelopmentalStage == DevelopmentalStage.Adult && !x.WorkTypeIsDisabled(WorkTypeDefOf.Hauling)
                    && !x.WorkTypeIsDisabled(WorkTypeDefOf.Handling))));
        foreach (var h in p.health.hediffSet.hediffs.Where(h => h.def.isBad).ToList()) p.health.RemoveHediff(h);
        return p;
    }

    private void Place(Pawn p, IntVec3 at)
    {
        if (!p.Spawned) GenSpawn.Spawn(p, at, map);
        p.jobs.StopAll();
        p.Position = at;
        p.Notify_Teleported();
    }

    private bool Order(Pawn p, IntVec3 goal)
    {
        watched = p;
        follower = null;
        began = carried = -1;
        jobs = 0;
        lastPose = null;
        floors.Clear();
        jumps.Clear();
        stuck.Clear();
        lastGoal = goal;
        var job = JobMaker.MakeJob(JobDefOf.Goto, goal);
        if (p.drafter != null && p.IsColonist) return p.jobs.TryTakeOrderedJob(job);
        job.playerForced = true;
        p.jobs.StartJob(job, JobCondition.InterruptForced);
        return true;
    }

    private IEnumerable Until(Func<bool> done, int ticks)
    {
        int end = Find.TickManager.TicksGame + ticks;
        while (!done() && Find.TickManager.TicksGame < end) yield return null;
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

    private void Water(int band, bool on)
    {
        foreach (var x in cars[band].OccupiedRect())
            map.terrainGrid.SetTerrain(x, c.Def<TerrainDef>(on ? "WaterDeep" : band > ground ? "AB_RoofSurface" : "Concrete"));
        map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
    }

    public override void Setup(Context ctx)
    {
        active = this;
        c = ctx;
        map = c.Map;
        bands = ABBands.CompOf(map);
        ground = bands.surfaceBand;
        top = bands.bandCount - 1;
        animation = ABMod.Settings.transitAnim;
        ABMod.Settings.transitAnim = true;
        cars = Shaft(Link("AB2_Elevator", At(ground, -20, 0)));
        rider = c.SpawnPawn("rider", "Colonist", At(0, -16, 5), Faction.OfPlayer);
        foreach (var h in rider.health.hediffSet.hediffs.Where(h => h.def.isBad).ToList()) rider.health.RemoveHediff(h);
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
        c.RemoveRejectedPawnRelations();
    }

    public override bool AdvanceNative(Context ctx)
    {
        steps ??= Run();
        finished = !steps.MoveNext();
        return finished;
    }

    private IEnumerator Run()
    {
        Links();
        Prices();
        WhoMayRide();
        StairsOrElevator();
        ChairAbove();
        foreach (var x in Rides()) yield return x;
        foreach (var x in OthersRide()) yield return x;
        foreach (var x in Roped()) yield return x;
        foreach (var x in BlockedFloor()) yield return x;
        foreach (var x in Crowd()) yield return x;
        foreach (var x in Haul()) yield return x;
        foreach (var x in NoAnimation()) yield return x;
        foreach (var x in Destroyed()) yield return x;
        // The final save catches the rider partway up.
        Place(rider, At(0, -16, 5));
        rider.drafter.Drafted = true;
        Order(rider, At(top, -16, 5));
        foreach (var x in Until(() => floors.Count == 2, 900)) yield return x;
        c.Check("the save catches the rider between floors", ABWormholePather.IsCrossing(rider)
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
        var chosen = new List<string>();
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
            chosen.Add(both.via);
            seen.Add(new { floors = n, byElevator, byStairs, both.cost, both.via });
        }
        foreach (var x in stairs.Where(x => x.Spawned).ToList()) if (x.Spawned) x.Destroy();
        c.Check("the colonist takes the cheaper way", cheapest, seen);
        c.Check("three floors are quicker by elevator", chosen[2] == "elevator", seen);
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
        c.Check("a chair three floors up costs one three-floor ride", Seat(cost + 0.01f) == chair.Position && Seat(cost - 0.01f) == null,
            new { cost, near = Seat(cost + 0.01f)?.ToString(), far = Seat(cost - 0.01f)?.ToString() });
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
            c.Check($"ride {from} to {to}: held {90 + 20 * n} ticks", carried - began == 90 + 20 * n, new { held = carried - began });
            c.Check($"ride {from} to {to}: seen on every floor in order, then arrives", rider.Position == lastGoal
                && floors.SequenceEqual(Enumerable.Range(1, n).Select(i => from + up * i)), new { floors, at = rider.Position.ToString() });
            c.Check($"ride {from} to {to}: one movement, no stuck report", jumps.Count == 0 && stuck.Count == 0, new { jumps, stuck });
        }
    }

    private IEnumerable OthersRide()
    {
        foreach (var (name, p) in new[] { ("prisoner", prisoner), ("unroped cow", cow), ("wild warg", warg) })
        {
            Place(p, At(ground, -16, 5));
            Order(p, At(ground + 2, -16, 5));
            foreach (var x in Until(() => p.Position == lastGoal, 1500)) yield return x;
            c.Check(name + " rides two floors", floors.SequenceEqual(new[] { ground + 1, ground + 2 }) && carried - began == 130,
                new { floors, held = carried - began, at = p.Position.ToString(), job = p.CurJobDef?.defName });
            p.DeSpawn();
        }
    }

    private IEnumerable Roped()
    {
        var spot = (Building)GenSpawn.Spawn(c.Def<ThingDef>("CaravanPackingSpot"), At(ground + 3, -14, 4), map);
        spot.SetFaction(Faction.OfPlayer);
        rider.drafter.Drafted = false;
        Place(rider, At(ground, -16, 4));
        Place(sheep, At(ground, -15, 4));
        Order(rider, rider.Position);
        var job = JobMaker.MakeJob(c.Def<JobDef>("RopeRoamerToHitchingPost"), sheep, spot);
        job.playerForced = true;
        rider.jobs.StartJob(job, JobCondition.InterruptForced);
        follower = sheep;
        together = true;
        pair.Clear();
        foreach (var x in Until(() => sheep.roping.RopedToHitchingSpot == spot, 2500)) yield return x;
        c.Check("a roped animal and its handler ride three floors together", together && sheep.roping.RopedToHitchingSpot == spot
            && floors.SequenceEqual(new[] { ground + 1, ground + 2, ground + 3 }),
            new { pair, floors, sheep = sheep.Position.ToString(), handler = rider.Position.ToString() });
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
        c.Event("crowd", new { ticks = Find.TickManager.TicksGame - start, stuck });
        foreach (var p in crowd) p.Destroy();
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
            && carried == began && floors.SequenceEqual(Enumerable.Range(1, top)), new { held = carried - began, floors });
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

    public override void Assert(Context ctx) => c.Check("every step ran", finished);

    public override void AfterReload(Context ctx)
    {
        active = null;
        var loaded = ctx.Subject<Pawn>("rider");
        ctx.Check("the reloaded rider still has its order and the shaft its links", loaded.CurJobDef == JobDefOf.Goto
            && loaded.CurJob.targetA.Cell == lastGoal && ABWormhole.PairCount(ctx.Map) == 6,
            new { job = loaded.CurJobDef?.defName, pairs = ABWormhole.PairCount(ctx.Map) });
        ctx.Wait(() => loaded.Position == lastGoal, 1200, 30, "saved ride never finished");
        ctx.Check("the saved ride finishes", loaded.Position == lastGoal);
    }

    public override void Teardown(Context ctx)
    {
        Hooks.UnpatchAll(Hooks.Id);
        ABMod.Settings.transitAnim = animation;
        active = null;
    }
}

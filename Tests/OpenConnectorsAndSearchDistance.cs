using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Rwtf;
using Verse;
using Verse.AI;

// Build this adapter together with Tests/WorkshopParity.cs for the two-floor fixture.
public sealed class FloorDistanceSearchScenario : Rwtf.Scenario
{
    private static readonly IntVec3 Start = new(60, 0, 32);
    private Pawn searcher;
    private Thing alignedUpper;
    private Thing offsetUpper;
    private Thing localNear;
    private Thing localFar;
    private Thing apparel;
    private Building_OutfitStand stand;

    public override string Id => "aasb.global-reachable-floor-distance";
    public override string Intent => "Global reachable searches use floor-local distance and preserve vanilla filtering and priority";
    public override string ProgressionMode => "native-frames-v1";
    public override string EvidenceLevel => "direct-api";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2", "ludeon.rimworld.odyssey" };
    public override string[] RequiredDefs => new[] { "AB2_StairsUp", "Steel", "Building_OutfitStand", "Apparel_BasicShirt" };
    public override FixtureProvider Fixture => new WorkshopParityFixture("AB2_StairsUp");

    public override void Setup(Context c)
    {
        searcher = c.SpawnPawn("floor-distance-searcher", "Colonist", Start, Faction.OfPlayer);
        searcher.drafter.Drafted = true;
        alignedUpper = c.Spawn("directly-upstairs", "Steel", new IntVec3(60, 0, 96));
        offsetUpper = c.Spawn("offset-upstairs", "Steel", new IntVec3(61, 0, 96));
        localNear = c.Spawn("nearby-item", "Steel", new IntVec3(57, 0, 32));
        localFar = c.Spawn("farther-item", "Steel", new IntVec3(70, 0, 32));
        stand = (Building_OutfitStand)c.Spawn("upstairs-outfit-stand", "Building_OutfitStand", new IntVec3(66, 0, 98), "Steel");
        stand.SetFaction(Faction.OfPlayer);
        apparel = ThingMaker.MakeThing(c.Def<ThingDef>("Apparel_BasicShirt"), ThingDefOf.Cloth);
        c.Check("outfit stand accepted the shirt", ((IHaulSource)stand).GetDirectlyHeldThings().TryAdd(apparel));
    }

    public override bool AdvanceNative(Context c)
    {
        Thing Find(float radius, IEnumerable<Thing> items, Predicate<Thing> validator = null,
            Func<Thing, float> priority = null, bool haulSources = false, IntVec3? center = null)
        {
            return GenClosest.ClosestThing_Global_Reachable(center ?? Start, c.Map, items, PathEndMode.Touch,
                TraverseParms.For(searcher, Danger.Deadly), radius, validator, priority, haulSources);
        }

        c.Check("the directly upstairs item is reachable", searcher.CanReach(alignedUpper, PathEndMode.Touch, Danger.Deadly));
        c.Check("same-floor radius and nearest ordering match vanilla",
            Find(2.99f, new[] { localFar, localNear }) == null
            && Find(3f, new[] { localFar, localNear }) == localNear);
        c.Check("aligned upstairs item enters at exactly seven cells",
            Find(6.99f, new[] { alignedUpper }) == null && Find(7f, new[] { alignedUpper }) == alignedUpper);
        c.Check("an offset upstairs item includes horizontal distance",
            Find(7f, new[] { offsetUpper }) == null && Find(7.1f, new[] { offsetUpper }) == offsetUpper);
        c.Check("the same vertical weight applies downward",
            Find(6.99f, new[] { localNear }, center: new IntVec3(57, 0, 96)) == null
            && Find(7f, new[] { localNear }, center: new IntVec3(57, 0, 96)) == localNear);
        c.Check("cross-floor ranking compares items with same-floor ones",
            Find(20f, new[] { localFar, alignedUpper }) == alignedUpper
            && Find(20f, new[] { alignedUpper, localNear }) == localNear);
        c.Check("higher priority takes precedence over distance, and distance breaks priority ties",
            Find(20f, new[] { alignedUpper, localNear }, priority: t => t == alignedUpper ? 2 : 1) == alignedUpper
            && Find(20f, new[] { alignedUpper, localNear }, priority: _ => 1) == localNear);
        c.Check("caller validator can reject the closer item", Find(20f, new[] { alignedUpper, localNear }, t => t != localNear) == alignedUpper);

        var up = c.Map.listerThings.ThingsOfDef(c.Def<ThingDef>("AB2_StairsUp")).Single();
        up.SetForbidden(true);
        try
        {
            c.Check("a forbidden link disqualifies an otherwise close upstairs item",
                !searcher.CanReach(alignedUpper, PathEndMode.Touch, Danger.Deadly)
                && Find(7f, new[] { alignedUpper }) == null);
        }
        finally
        {
            up.SetForbidden(false);
        }

        var setAllowHauling = AccessTools.Method(typeof(Building_OutfitStand), "SetAllowHauling");
        setAllowHauling.Invoke(stand, new object[] { true });
        try
        {
            c.Check("an enabled haul source offers its contents only when requested",
                Find(30f, new Thing[] { stand }, t => t == apparel, haulSources: true) == apparel
                && Find(30f, new Thing[] { stand }, t => t == apparel) == null);
        }
        finally
        {
            setAllowHauling.Invoke(stand, new object[] { false });
        }
        c.Check("a colonist cannot haul contents from a disabled source",
            Find(30f, new Thing[] { stand }, t => t == apparel, haulSources: true) == null);
        return true;
    }

    public override void Assert(Context c) => c.Check("searcher remained on the starting floor", searcher.Position == Start);
}

public sealed class OpenConnectorPassageScenario : Rwtf.Scenario
{
    private static readonly IntVec3 Home = new(58, 0, 34);
    private static readonly IntVec3 Upper = new(61, 0, 98);
    private Pawn animal;
    private Building_Door door;
    private int tripStarted;

    public override string Id => "aasb.open-connector-passage";
    public override string Intent => "A manhunter can use an open staircase after its approach is opened";
    public override string ProgressionMode => "native-frames-v1";
    public override string EvidenceLevel => "assigned-job";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };
    public override string[] RequiredDefs => new[] { "AB2_StairsUp", "Door", "Wall" };
    public override FixtureProvider Fixture => new WorkshopParityFixture("AB2_StairsUp");

    public override void Setup(Context c)
    {
        animal = c.SpawnPawn("stair-manhunter", "Muffalo", Home);
        IntVec3 threshold = Home + IntVec3.East;
        foreach (IntVec3 cell in CellRect.CenteredOn(Home, 1).EdgeCells)
        {
            Thing building = ThingMaker.MakeThing(c.Def<ThingDef>(cell == threshold ? "Door" : "Wall"), ThingDefOf.Steel);
            GenSpawn.Spawn(building, cell, c.Map).SetFaction(Faction.OfPlayer);
        }
        door = (Building_Door)threshold.GetEdifice(c.Map);
        c.Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
    }

    public override bool AdvanceNative(Context c)
    {
        if (tripStarted == 0)
        {
            var up = (Building_Door)c.Map.listerThings.ThingsOfDef(c.Def<ThingDef>("AB2_StairsUp")).Single();
            bool startedManhunter = animal.mindState.mentalStateHandler.TryStartMentalState(MentalStateDefOf.Manhunter, forced: true);
            c.Check("the test animal is manhunting and hostile to the player staircase", startedManhunter && animal.HostileTo(up));
            c.Check("an open stair grants physical passage to the manhunter", up.Open && up.FreePassage && up.CanPhysicallyPass(animal));
            c.Check("the closed ordinary door blocks automatic passage", !door.Open && !door.CanPhysicallyPass(animal));
            c.Check("the closed approach prevents reachability and route finding",
                !animal.CanReach(Upper, PathEndMode.OnCell, Danger.Deadly) && !FindRoute(c.Map));
            door.Destroy();
            c.Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
            c.Check("opening the approach enables reachability and route finding",
                animal.CanReach(Upper, PathEndMode.OnCell, Danger.Deadly) && FindRoute(c.Map));

            var order = JobMaker.MakeJob(JobDefOf.Goto, Upper);
            order.playerForced = true;
            animal.jobs.StartJob(order, JobCondition.InterruptForced);
            tripStarted = c.Tick;
        }

        return animal.Position == Upper || c.Tick - tripStarted >= 1200;
    }

    private bool FindRoute(Map map)
    {
        using var path = map.pathFinder.FindPathNow(animal.Position, Upper, TraverseParms.For(animal, Danger.Deadly));
        return path?.Found == true;
    }

    public override void Assert(Context c)
    {
        c.Check("the manhunter actually reached the upper floor", animal.Position == Upper && animal.InMentalState,
            new { position = animal.Position.ToString(), job = animal.CurJobDef?.defName, mental = animal.MentalStateDef?.defName });
    }

    public override void AfterReload(Context c)
    {
        c.Check("the reloaded animal remains upstairs", c.Subject<Pawn>("stair-manhunter").Position == Upper);
    }
}

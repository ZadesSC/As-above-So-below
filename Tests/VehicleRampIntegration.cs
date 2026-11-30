using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using AsAboveSoBelow;
using HarmonyLib;
using RimWorld;
using Rwtf;
using Verse;
using Verse.AI;

public sealed class VehicleRampIntegrationFixture : RampFixture, IFixturePersistence
{
    public string StateVersion => "1";

    public List<FixtureStateField> CaptureState(Context c) => new();

    public void RestoreState(Context c, List<FixtureStateField> state)
    {
        c.Check("fixture has no additional state to restore", state.Count == 0);
    }
}

public sealed class VehicleRampIntegrationScenario : Rwtf.Scenario, IFixturePersistence
{
    private const string Aasb = "astryl.AsAboveSoBelow2";
    private const string VehicleFramework = "SmashPhil.VehicleFramework";
    private const string Standalone = "zades.aasb.vehicleramps";
    private const string RampUp = "AB2_VehicleRampUp";
    private const string RampDown = "AB2_VehicleRampDown";
    private const string GrandUp = "AB2_GrandStairsUp";
    private const string GrandDown = "AB2_GrandStairsDown";
    private const string WalkerName = "ramp-integration-walker";
    private static readonly IntVec3 Home = new(35, 0, 43);
    private static readonly IntVec3 Upper = new(39, 0, 101);
    private static readonly IntVec3 RampCenter = new(34, 0, 34);
    private static readonly IntVec3 GrandCenter = new(61, 0, 33);

    private Building_ABStairs2 ramp;
    private Building_ABStairs2 grand;
    private Pawn walker;
    private bool previousAnimation;
    private bool animationSet;
    private int leg;
    private int orderedAt;
    private bool sawCrossing;

    public override string Id => "ramps.fork-integration";
    public override string Intent => "Construct an up-ramp into a closed floor, use native pawn routing and reload the pair";
    public override string EvidenceLevel => "assigned-job";
    public override string ProgressionMode => "native-frames-v1";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { Aasb };
    public override string[] RequiredDefs => new[] { RampUp, RampDown, GrandUp, GrandDown };
    public override FixtureProvider Fixture => new VehicleRampIntegrationFixture();
    public string StateVersion => "1";

    public override void Setup(Context c)
    {
        CheckContentOwner(c);
        var bands = ABBands.CompOf(c.Map);
        c.Check("upper floor is closed before the ramp is built", !bands.IsOpen(1));

        var rampDef = c.Def<ThingDef>(RampUp);
        Find.ResearchManager.FinishProject(c.Def<ResearchProjectDef>("AB2_Stairs"));
        var rotation = Rot4.North;
        var placement = GenConstruct.CanPlaceBlueprintAt(rampDef, RampCenter, rotation, c.Map,
            false, null, null, ThingDefOf.Steel);
        c.Check("vehicle ramp blueprint placement accepted", placement.Accepted, new { reason = placement.Reason });
        var blueprint = (Blueprint_Build)GenConstruct.PlaceBlueprintForBuild(rampDef, RampCenter, c.Map, rotation,
            Faction.OfPlayer, ThingDefOf.Steel);
        walker = c.SpawnPawn(WalkerName, "Colonist", Home, Faction.OfPlayer);
        walker.drafter.Drafted = true;
        blueprint.TryReplaceWithSolidThing(walker, out var frame, out _);
        ((Frame)frame).CompleteConstruction(walker);

        ramp = c.Map.listerThings.ThingsOfDef(rampDef).Cast<Building_ABStairs2>().Single();
        c.Check("construction opened the upper floor and created its reciprocal ramp", bands.IsOpen(1)
            && IsPair(ramp, RampDown));
        grand = (Building_ABStairs2)GenSpawn.Spawn(ThingMaker.MakeThing(c.Def<ThingDef>(GrandUp), ThingDefOf.Steel),
            GrandCenter, c.Map, rotation);
        grand.SetFaction(Faction.OfPlayer);
        SetForbidden(grand, true);
        c.Check("mixed ramp and grand stairs keep native routing active", UsesNativeRouting(c.Map));

        EnableAnimation();
    }

    public override bool AdvanceNative(Context c)
    {
        if (leg == 2)
            return true;

        var goal = leg == 0 ? Upper : Home;
        var expectedLink = leg == 0 ? RampUp : GrandDown;
        if (orderedAt == 0)
        {
            c.Check("ordered pawn trip through " + expectedLink,
                walker.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Goto, goal)));
            orderedAt = c.Tick;
        }

        var holds = (IDictionary)AccessTools.Field(typeof(ABWormholePather), "holding").GetValue(null);
        if (!sawCrossing && holds[walker.thingIDNumber] is object hold)
        {
            var near = (Building_Door)AccessTools.Field(hold.GetType(), "near").GetValue(hold);
            var native = (bool)AccessTools.Field(hold.GetType(), "nativePortal").GetValue(hold);
            c.Check("crossing through " + expectedLink + " used the native pawn path",
                near.def.defName == expectedLink && native);
            sawCrossing = true;
        }

        if (walker.Position != goal || walker.pather.Moving)
        {
            if (c.Tick - orderedAt <= 1800)
                return false;
            c.Check("pawn trip met its tick limit", false, new
            {
                link = expectedLink, position = walker.Position.ToString(), sawCrossing, walker.pather.Moving
            });
            return true;
        }

        c.Check("reached original goal through " + expectedLink, sawCrossing);
        if (leg == 0)
        {
            SetForbidden(ramp, true);
            SetForbidden(grand, false);
        }
        leg++;
        orderedAt = 0;
        sawCrossing = false;
        return leg == 2;
    }

    public override void Assert(Context c) => c.Check("both native pawn trips completed", leg == 2);

    public List<FixtureStateField> CaptureState(Context c) => new()
    {
        new() { Name = "ramp", Value = ramp.GetUniqueLoadID() },
        new() { Name = "counterpart", Value = ramp.Counterparts.Single().GetUniqueLoadID() },
        new() { Name = "grand", Value = grand.GetUniqueLoadID() }
    };

    public void RestoreState(Context c, List<FixtureStateField> state)
    {
        CheckContentOwner(c);
        ramp = FindLink(c, RampUp, state.Single(field => field.Name == "ramp").Value);
        grand = FindLink(c, GrandUp, state.Single(field => field.Name == "grand").Value);
        walker = c.Subject<Pawn>(WalkerName);
        c.Check("the original saved ramp pair is still linked",
            IsPair(ramp, RampDown) && ramp.Counterparts[0].GetUniqueLoadID() ==
            state.Single(field => field.Name == "counterpart").Value);
        c.Check("native routing is active on the restored map", UsesNativeRouting(c.Map));
        EnableAnimation();
    }

    public override void AfterReload(Context c)
    {
        var loadedRamp = c.Map.listerThings.ThingsOfDef(c.Def<ThingDef>(RampUp)).OfType<Building_ABStairs2>().Single();
        c.Check("saved ramp pair and native routing survived reload",
            !ReferenceEquals(loadedRamp, ramp) && IsPair(loadedRamp, RampDown) && UsesNativeRouting(c.Map));
        c.Check("walker kept final destination", c.Subject<Pawn>(WalkerName).Position == Home);
    }

    public override void Teardown(Context c)
    {
        if (animationSet)
            ABMod.Settings.transitAnim = previousAnimation;
    }

    private void EnableAnimation()
    {
        previousAnimation = ABMod.Settings.transitAnim;
        animationSet = true;
        ABMod.Settings.transitAnim = true;
    }

    private static Building_ABStairs2 FindLink(Context c, string defName, string stableId) =>
        c.Map.listerThings.ThingsOfDef(c.Def<ThingDef>(defName)).OfType<Building_ABStairs2>()
            .Single(link => link.GetUniqueLoadID() == stableId);

    private static void CheckContentOwner(Context c)
    {
        bool hasStandalone = ModsConfig.IsActive(Standalone);
        bool hasVehicleFramework = ModsConfig.IsActive(VehicleFramework);
        string expectedDefOwner = hasStandalone ? Standalone : Aasb;
        c.Check("exactly one owner supplied both ramp defs",
            new[] { RampUp, RampDown }.All(name => DefDatabase<ThingDef>.AllDefsListForReading.Count(
                def => def.defName == name) == 1
                && string.Equals(c.Def<ThingDef>(name).modContentPack.PackageId, expectedDefOwner,
                    StringComparison.OrdinalIgnoreCase)));

        var backends = LoadedModManager.RunningModsListForReading
            .SelectMany(mod => mod.assemblies.loadedAssemblies
                .Where(assembly => assembly.GetName().Name == "AASBVehicleRamps")
                .Select(assembly => (mod.PackageId, Assembly: assembly)))
            .ToArray();
        var active = backends.Length == 1 && backends[0].Assembly
            .GetType("AASBVehicleRamps.VehicleRampsMod")?.GetProperty("Active")?.GetValue(null) is true;
        c.Check("one active vehicle backend with VF, zero without VF", hasVehicleFramework
            ? active && string.Equals(backends[0].PackageId, expectedDefOwner, StringComparison.OrdinalIgnoreCase)
            : backends.Length == 0, new { active, owners = backends.Select(backend => backend.PackageId).ToArray() });
    }

    private static bool UsesNativeRouting(Map map) => AccessTools.Method(
        AccessTools.TypeByName("AsAboveSoBelow.ABNativePortals"), "UsesNativeRouting")
        .Invoke(null, new object[] { map }) is true;

    private static bool IsPair(Building_ABStairs2 near, string expectedFarDef) =>
        near.Counterparts.Count == 1 && near.Counterparts[0] is { Spawned: true } far
        && far.def.defName == expectedFarDef && far.Counterparts.Contains(near);

    private static void SetForbidden(Building_ABStairs2 near, bool forbidden)
    {
        near.SetForbidden(forbidden);
        foreach (var far in near.Counterparts)
            far.SetForbidden(forbidden);
    }
}

/// <summary>
/// #37 footprint-only vehicle ramps. The floor below is solid rock around the ramp's lower end before the ramp is built,
/// so its far end is carved footprint-only, sealed in rock. A vehicle upstairs is ordered down to the parking area:
/// it must fail cleanly (no path, no crossing, no job or movement churn). Then the case measures what clearance Vehicle
/// Framework needs: it digs, in turn, A) just the exit lane VehicleRamps computes for this vehicle (2x7 for the 2x6
/// Navistar), B) that lane plus a 4-wide passage to the open floor, B2) the lane extended sideways to the open floor at
/// its full depth, C) the lane with 3 cells of turning room beside it and past its far end, out to the open floor -
/// recording VF's reachability after each. A and B do not reach; B2 reaches down but not back up (no room to turn into
/// the lane); C reaches both ways. Through C, the vehicle drives down through the ramp and back up.
/// </summary>
public sealed class RampEnclosedFarEnd : RampCase
{
    public override string Id => "ramps.enclosed-far-end";

    public override string Intent => "A ramp whose far end is sealed in rock: the vehicle fails cleanly, then crosses and returns once an exit is dug";

    protected override int StepTimeoutTicks => 6000;

    private VehiclePawn _vehicle;
    private Building_ABStairs2 _far;
    private CellRect _block, _lane;
    private IntVec3 _outward;
    private long _crossings0;
    private int _jobChanges, _moves, _stillSince;
    private JobDef _lastJob;
    private IntVec3 _lastPos;

    private void Dig(CellRect rect)
    {
        var map = Ctx.Map;
        foreach (var cell in rect.ClipInsideMap(map).Cells)
        {
            foreach (var t in cell.GetThingList(map).ToList())
            {
                if (t is Mineable || (t.def.category == ThingCategory.Building && !(t is Building_ABStairs2)))
                {
                    t.Destroy();
                }
            }
        }
        map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
    }

    protected override void Arrange(Context c)
    {
        var map = c.Map;
        // Floor 0 around the ramp's lower end (LowerA) is solid granite; the parking area (x 58) stays open.
        _block = new CellRect(20, 10, 30, 43);
        foreach (var cell in _block.Cells)
        {
            if (cell.GetEdifice(map) == null)
            {
                foreach (var t in cell.GetThingList(map).Where(t => t.def.category == ThingCategory.Item).ToList()) t.Destroy();
                GenSpawn.Spawn(ThingDefOf.Granite, cell, map);
            }
        }
        map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
        var down = SpawnRamp("AB2_VehicleRampDown", UpperA, Rot4.North);
        _far = CounterpartOf(down);
        var foot = _far?.OccupiedRect() ?? CellRect.Empty;
        c.Check("the far end landed in the rock, footprint only", _far != null && _far.Position == LowerA
            && foot.Cells.All(x => !(x.GetEdifice(map) is Mineable))
            && foot.ExpandedBy(1).Cells.Where(x => !foot.Contains(x)).All(x => x.GetEdifice(map) != null),
            new { far = foot.ToString() });

        _vehicle = SpawnVehicle(MainVehicle, UpperGoal, Rot4.North);
        var lowerFloor = FloorOf(LowerA);
        var edges = Table.EdgesFor(_vehicle.VehicleDef.size).Where(e => e.Group.ToFloor == lowerFloor).ToList();
        bool found = edges.Count > 0;
        var edge = found ? edges[0] : default;
        _lane = found ? edge.ExitLane : CellRect.Empty;
        _outward = found ? edge.Group.ExitOutward : IntVec3.Invalid;
        c.Event("exit-lane", new { vehicle = _vehicle.VehicleDef.defName, size = _vehicle.VehicleDef.size.ToString(),
            lane = _lane.ToString(), laneSize = _lane.Width + "x" + _lane.Height, mouth = found ? edge.Group.ExitMouth.ToString() : "-",
            outward = _outward.ToString(), entryLane = found ? edge.EntryLane.ToString() : "-" });
        c.Check("VehicleRamps has a descending crossing for this vehicle", found && _lane.Area > 0);

        // ---- enclosed: the order must fail cleanly.
        Step(Wait(60));
        Step(ctx =>
        {
            var path = SyncPath(_vehicle, Parking);
            var reach = Reach(_vehicle, _vehicle.Position, Parking);
            _crossings0 = RampDiagnostics.Crossings;
            bool ordered = Order(_vehicle, Parking);
            ctx.Event("enclosed-order", new { path, reach, ordered, state = State(_vehicle) });
            ctx.Check("enclosed: no vehicle path and no reachability down to the parking area", path.StartsWith("valid=False") && !reach,
                new { path, reach });
            _lastJob = _vehicle.CurJobDef;
            _lastPos = _vehicle.Position;
            _stillSince = ctx.Tick;
            return true;
        });
        var watchStart = -1;
        Step(ctx =>
        {
            if (watchStart < 0) watchStart = ctx.Tick;
            if (_vehicle.CurJobDef != _lastJob) { _jobChanges++; _lastJob = _vehicle.CurJobDef; }
            if (_vehicle.Position != _lastPos) { _moves++; _lastPos = _vehicle.Position; _stillSince = ctx.Tick; }
            return ctx.Tick - watchStart >= 900;
        });
        Step(ctx =>
        {
            ctx.Event("enclosed-watch", new { jobChanges = _jobChanges, moves = _moves, stillFor = ctx.Tick - _stillSince,
                crossings = RampDiagnostics.Crossings - _crossings0, state = State(_vehicle) });
            ctx.Check("enclosed: the vehicle fails cleanly - no crossing, not moving, no repeating job or movement loop",
                RampDiagnostics.Crossings == _crossings0 && !_vehicle.vehiclePather.Moving && _jobChanges <= 2
                && ctx.Tick - _stillSince >= 300 && FloorOf(_vehicle.Position) != FloorOf(LowerA),
                new { jobChanges = _jobChanges, moves = _moves, stillFor = ctx.Tick - _stillSince, state = State(_vehicle) });
            return true;
        });

        // ---- measure: A) the exit lane only, B) plus a 4-wide passage east to the open floor, B2) full lane depth.
        // Vehicle Framework's path grid updates on a delay, so each dig is measured after the grid has caught up.
        var exitCell = LowerA + _outward * (3 + 6 / 2);
        Step(ctx => { Dig(_lane); return true; });
        Step(Wait(250));
        Step(ctx =>
        {
            ctx.Event("dig-A", new { dug = _lane.ToString(), exitCell = exitCell.ToString(), pathToExitCell = SyncPath(_vehicle, exitCell),
                pathToParking = SyncPath(_vehicle, Parking), reach = Reach(_vehicle, _vehicle.Position, Parking) });
            var far = _outward.z > 0 ? _lane.maxZ : _lane.minZ;
            Dig(new CellRect(_lane.minX, _outward.z > 0 ? far - 3 : far, _block.maxX + 1 - _lane.minX, 4));
            return true;
        });
        Step(Wait(250));
        Step(ctx =>
        {
            ctx.Event("dig-B", new { pathToParking = SyncPath(_vehicle, Parking), reach = Reach(_vehicle, _vehicle.Position, Parking) });
            // B2: the passage as tall as the whole lane - turning room of the vehicle's length.
            var tall = CellRect.FromLimits(_lane.minX, _lane.minZ, _block.maxX, _lane.maxZ);
            Dig(tall);
            ctx.Event("dig-B2-area", new { dug = tall.ToString() });
            return true;
        });
        Step(Wait(250));
        Step(ctx =>
        {
            // VF's own reachability through the ramp crossing is the verdict (its synchronous path search, recorded for
            // diagnosis, did not see the dug cells in this fixture); the drive below proves it.
            // B2 is one-way: the vehicle can leave the lane and turn east, but coming back it cannot turn from the strip
            // into the lane towards the mouth - the strip ends at the lane's edge and nothing lies beyond the lane's end.
            ctx.Event("dig-B2", new { pathToParking = SyncPath(_vehicle, Parking), reachDown = Reach(_vehicle, _vehicle.Position, Parking),
                reachBackUp = Reach(_vehicle, Parking, UpperGoal) });
            // C: the lane with turning room on every side the vehicle turns toward - 3 cells beside it away from the
            // passage and 3 past its far end, out to the open floor.
            var clearing = _outward.z > 0
                ? CellRect.FromLimits(_lane.minX - 3, _lane.minZ, _block.maxX, _lane.maxZ + 3)
                : CellRect.FromLimits(_lane.minX - 3, _lane.minZ - 3, _block.maxX, _lane.maxZ);
            Dig(clearing);
            ctx.Event("dig-C-area", new { dug = clearing.ToString(), size = clearing.Width + "x" + clearing.Height });
            return true;
        });
        Step(Wait(250));
        Step(ctx =>
        {
            // VF's own reachability through the ramp crossing is the verdict (its synchronous path search, recorded for
            // diagnosis, did not see the dug cells in this fixture); the drives below prove it.
            var path = SyncPath(_vehicle, Parking);
            bool down = Reach(_vehicle, _vehicle.Position, Parking), up = Reach(_vehicle, Parking, UpperGoal);
            ctx.Event("dig-C", new { pathToParking = path, reachDown = down, reachBackUp = up });
            ctx.Check("dug: with the clearing in front of the mouth the parking area is reachable through the ramp, and back up",
                down && up, new { path, down, up });
            Shot("enclosed-far-end-dug.png", LowerA + new IntVec3(0, 0, 4));
            return true;
        });
        Step(Wait(30));
        Step(Drive(() => _vehicle, Parking, "down through the dug far end"));
        Step(Drive(() => _vehicle, UpperGoal, "back up"));
        Step(ctx =>
        {
            ctx.Check("dug: the vehicle crossed down and came back up", RampDiagnostics.Crossings - _crossings0 >= 2
                && _vehicle.Position == UpperGoal, new { crossings = RampDiagnostics.Crossings - _crossings0, state = State(_vehicle) });
            return true;
        });
    }
}

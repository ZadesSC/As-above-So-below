using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Rwtf;
using UnityEngine;
using Verse;

// Cross-level fire (issue #11 and the "infinite range from above" report). Uses the two-level
// WorkshopParityFixture and the shot helper, so build it together with Tests/WorkshopParity.cs
// and Tests/CrossLevelFireShow.cs. Run with --rendered to keep frames of the real rifle shots.
//
// Layout (x = 58, the lower level is band 0, the upper level band 1, Slot 64):
//   band 0: a roofed room spans z 22..41; open desert south of it.
//   band 1: the room's roof surface spans z 86..105 (band-local 22..41); open air elsewhere.
// A shooter on the roof's south edge (z 86) fires at a target 10 cells out on the ground
// (z 12). One level is 2 cells high, so the straight line crosses the roof plane halfway,
// 5 cells out, over open air. A shooter 6 cells back from the edge (z 92) firing at someone
// 2 cells from the wall's foot (z 20) would cross the roof plane 4 cells out, over the roof
// itself, so that shot is refused.
public sealed class CrossLevelFireScenario : Rwtf.Scenario
{
    private const int Slot = 64;

    private static readonly IntVec3 EdgeShooterCell = new IntVec3(58, 0, 86);
    private static readonly IntVec3 FarTargetCell = new IntVec3(58, 0, 12);
    private static readonly IntVec3 BackShooterCell = new IntVec3(58, 0, 92);
    private static readonly IntVec3 WallFootTargetCell = new IntVec3(58, 0, 20);
    private static readonly IntVec3 DecoyShooterCell = new IntVec3(68, 0, 86);
    private static readonly IntVec3 DecoyTargetCell = new IntVec3(68, 0, 6);

    private static Type Shaft => AccessTools.TypeByName("AsAboveSoBelow.ABShaft");
    private static readonly FieldInfo OriginField = AccessTools.Field(typeof(Projectile), "origin");
    private static readonly FieldInfo DestinationField = AccessTools.Field(typeof(Projectile), "destination");

    private Pawn edgeShooter;
    private Pawn farTarget;
    private Pawn backShooter;
    private Pawn wallFootTarget;
    private Pawn decoyShooter;
    private Pawn decoyTarget;
    private bool done;
    private int phase;
    private Sol edgeSolution;
    private CrossLevelShot[] shots;
    private int shotIndex;
    private readonly CrossLevelFireRig rig = new CrossLevelFireRig();
    private bool rigChecked, finalSave;
    private readonly List<Func<Context, bool>> steps = new List<Func<Context, bool>>();
    private int stepIndex;
    private Pawn controlShooter, controlTarget, coverShooter, coverTarget, upShooter, upTarget;
    private Pawn ceilingShooter, ceilingTarget, rocketShooter, rocketTarget, longShooter, longTarget, parapetShooter, parapetTarget;
    private Thing mortar, parapet;

    public override string Id => "aasb.cross-level-fire";
    public override string Intent => "A shot between levels crosses the floor where its line does, is range-limited in 3D, and each round uses its own crossing";
    public override string ProgressionMode => "native-frames-v1";
    public override string EvidenceLevel => "direct-api";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };
    public override string[] RequiredDefs => new[] { "AB2_LadderUp", "Bullet_AssaultRifle", "Gun_AssaultRifle" };
    public override FixtureProvider Fixture => new WorkshopParityFixture();

    public override void Setup(Context c)
    {
        VRec.Install();
        // Clear the open ground south of the room on the lower level, so desert rock does not
        // decide the sight lines.
        foreach (var cell in new CellRect(52, 2, 24, 19))
        {
            foreach (var thing in cell.GetThingList(c.Map).ToArray())
            {
                if (thing is Pawn) continue;
                if (thing.def.destroyable) thing.Destroy();
                else thing.DeSpawn();
            }
            c.Map.roofGrid.SetRoof(cell, null);
            c.Map.fogGrid.Unfog(cell);
        }
        // The upper level over that ground is open air. Generation usually leaves it so, but
        // not always (rock in the band below can give it a mountain top), so set it.
        var openAir = c.Def<TerrainDef>("AB_OpenAir");
        var before = new System.Collections.Generic.Dictionary<string, int>();
        foreach (var cell in new CellRect(52, 64 + 2, 24, 20))
        {
            string was = c.Map.terrainGrid.TerrainAt(cell).defName;
            before[was] = before.TryGetValue(was, out int n) ? n + 1 : 1;
            foreach (var thing in cell.GetThingList(c.Map).ToArray())
            {
                if (thing is Pawn) continue;
                if (thing.def.destroyable) thing.Destroy();
                else thing.DeSpawn();
            }
            c.Map.roofGrid.SetRoof(cell, null);
            c.Map.terrainGrid.SetTerrain(cell, openAir);
            c.Map.fogGrid.Unfog(cell);
        }
        c.Event("upper-strip-terrain-before", before);
        c.Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();

        edgeShooter = c.SpawnPawn("edge-shooter", "Colonist", EdgeShooterCell, Faction.OfPlayer);
        farTarget = c.SpawnPawn("far-target", "Colonist", FarTargetCell, Faction.OfPlayer);
        backShooter = c.SpawnPawn("back-shooter", "Colonist", BackShooterCell, Faction.OfPlayer);
        wallFootTarget = c.SpawnPawn("wall-foot-target", "Colonist", WallFootTargetCell, Faction.OfPlayer);
        decoyShooter = c.SpawnPawn("decoy-shooter", "Colonist", DecoyShooterCell, Faction.OfPlayer);
        decoyTarget = c.SpawnPawn("decoy-target", "Colonist", DecoyTargetCell, Faction.OfPlayer);
        foreach (var p in new[] { edgeShooter, farTarget, backShooter, wallFootTarget, decoyShooter, decoyTarget })
            p.drafter.Drafted = true;
        foreach (var shooter in new[] { decoyShooter, edgeShooter, backShooter })
        {
            CrossLevelFireShow.MakeAbleToShoot(shooter);
            shooter.equipment.AddEquipment((ThingWithComps)ThingMaker.MakeThing(c.Def<ThingDef>("Gun_AssaultRifle")));
        }
        c.Check("every shooter is capable of violence",
            new[] { decoyShooter, edgeShooter, backShooter }.All(p => !p.WorkTagIsDisabled(WorkTags.Violent)));

        c.Check("the edge shooter stands on the roof surface",
            c.Map.terrainGrid.TerrainAt(EdgeShooterCell).defName == "AB_RoofSurface",
            new { terrain = c.Map.terrainGrid.TerrainAt(EdgeShooterCell).defName });
        c.Check("the upper level south of the roof is open air",
            Enumerable.Range(66, 20).All(z => c.Map.terrainGrid.TerrainAt(new IntVec3(58, 0, z)).defName == "AB_OpenAir"
                && c.Map.terrainGrid.TerrainAt(new IntVec3(68, 0, z)).defName == "AB_OpenAir"));

        // The review round's turret, cover and slack cases (Tests/CrossLevelFireShow.cs).
        rig.Setup(c, p => p.equipment.AddEquipment((ThingWithComps)ThingMaker.MakeThing(c.Def<ThingDef>("Gun_AssaultRifle"))));

        // Phase 3 (real flight). Open ground in band 0 out to x 2..125, open air above it,
        // and the rows beside the roof, so the long and off-column shots see clearly.
        foreach (var cell in new CellRect(2, 2, 124, 20))
        {
            foreach (var thing in cell.GetThingList(c.Map).ToArray())
            {
                if (thing is Pawn || thing == rig.Sandbag || thing == rig.Wall) continue;
                if (thing.def.destroyable) thing.Destroy(); else thing.DeSpawn();
            }
            c.Map.roofGrid.SetRoof(cell, null);
            c.Map.fogGrid.Unfog(cell);
        }
        foreach (var cell in new CellRect(2, 64 + 2, 124, 20).Cells.Concat(new CellRect(2, 86, 124, 2).Cells.Where(cc => cc.x < 52 || cc.x > 75)))
        {
            foreach (var thing in cell.GetThingList(c.Map).ToArray())
            {
                if (thing is Pawn) continue;
                if (thing.def.destroyable) thing.Destroy(); else thing.DeSpawn();
            }
            c.Map.roofGrid.SetRoof(cell, null);
            c.Map.terrainGrid.SetTerrain(cell, openAir);
            c.Map.fogGrid.Unfog(cell);
        }
        Pawn Armed(string name, IntVec3 at, string gun = "Gun_AssaultRifle")
        {
            var p = c.SpawnPawn(name, "Colonist", at, Faction.OfPlayer);
            CrossLevelFireShow.MakeAbleToShoot(p);
            p.equipment.AddEquipment((ThingWithComps)ThingMaker.MakeThing(c.Def<ThingDef>(gun)));
            p.drafter.Drafted = true;
            return p;
        }
        Pawn Plain(string name, IntVec3 at)
        {
            var p = c.SpawnPawn(name, "Colonist", at, Faction.OfPlayer);
            p.drafter.Drafted = true;
            return p;
        }
        controlShooter = Armed("control-shooter", new IntVec3(66, 0, 2));
        controlTarget = Plain("control-target", new IntVec3(66, 0, 12));
        coverShooter = Armed("cover-shooter", new IntVec3(71, 0, 86));
        coverTarget = Plain("cover-target", new IntVec3(71, 0, 12));
        upShooter = Armed("up-shooter", new IntVec3(60, 0, 12));
        upTarget = Plain("up-target", new IntVec3(60, 0, 86));
        ceilingShooter = Armed("ceiling-shooter", new IntVec3(72, 0, 32));
        ceilingTarget = Plain("ceiling-target", new IntVec3(72, 0, 100));
        rocketShooter = Armed("rocket-shooter", new IntVec3(62, 0, 92), "Gun_TripleRocket");
        rocketTarget = Plain("rocket-target", new IntVec3(62, 0, 4));
        rocketTarget2 = Plain("rocket-target-2", new IntVec3(62, 0, 20));
        longShooter = Armed("long-shooter", new IntVec3(74, 0, 86));
        longTarget = Plain("long-target", new IntVec3(120, 0, 10));
        parapetShooter = Armed("parapet-shooter", new IntVec3(65, 0, 89));
        parapetTarget = Plain("parapet-target", new IntVec3(65, 0, 8));
        interleaveTarget = Plain("offcam-target", new IntVec3(57, 0, 12));
        watchTarget = Plain("watch-target", new IntVec3(48, 0, 6)); // clear of the rig's sandbags at (55, 14) and the rockets' blasts at x 62
        downTarget = Plain("down-target", new IntVec3(59, 0, 12));
        // Sandbags on the roof 2 cells in front of the parapet shooter: inside vanilla's
        // 5-cell no-intercept zone, as on one floor.
        var sandbagDef = c.Def<ThingDef>("Sandbags");
        parapet = GenSpawn.Spawn(ThingMaker.MakeThing(sandbagDef, sandbagDef.MadeFromStuff ? GenStuff.DefaultStuffFor(sandbagDef) : null), new IntVec3(65, 0, 87), c.Map);
        // The upward 2x2 turret: on the open ground at (116, 4), under a patch of solid floor
        // in the band above (x 110..124, z 66..82) with one hole at (116, 72). The target is
        // picked on that floor so that legality, solved from the turret's placed cell, uses
        // the hole, while the line from its draw position crosses a cell beside it.
        var floorDef = c.Def<TerrainDef>("AB_RoofSurface");
        IntVec3 upHole = new IntVec3(116, 0, 72);
        foreach (var cell in new CellRect(110, 66, 15, 17))
            c.Map.terrainGrid.SetTerrain(cell, cell == upHole ? openAir : floorDef);
        upTurret = GenSpawn.Spawn(ThingMaker.MakeThing(c.Def<ThingDef>("Turret_Autocannon")), new IntVec3(116, 0, 4), c.Map, Rot4.North);
        upTurret.SetFaction(Faction.OfPlayer);
        c.Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
        Vector3 draw = upTurret.DrawPos;
        foreach (var cand in new CellRect(110, 74, 15, 9).Cells.OrderBy(cc => (cc - upHole).LengthHorizontalSquared))
        {
            var sol = CrossLevelSol.Solve(c.Map, upTurret.Position, cand, 100f);
            if (!sol.valid || sol.opening != upHole)
                continue;
            // Vanilla puts the destination up to 0.3 cells off the cell centre, so the case
            // must hold for every such offset (the corners of that square bound the circle).
            bool everyOffset = true;
            IntVec3 midCell = IntVec3.Invalid;
            foreach (var off in new[] { Vector2.zero, new Vector2(-0.3f, -0.3f), new Vector2(-0.3f, 0.3f), new Vector2(0.3f, -0.3f), new Vector2(0.3f, 0.3f) })
            {
                Vector3 tgt = cand.ToVector3Shifted() - new Vector3(-off.x, 0f, Slot - off.y);
                Vector3 mid = (new Vector3(draw.x, 0f, draw.z) + tgt) / 2f;
                Vector3 dirv = (tgt - new Vector3(draw.x, 0f, draw.z)).Yto0().normalized;
                var near = new[] { 0f, -1f, 1f }.Select(s => (mid + dirv * s).ToIntVec3() + new IntVec3(0, 0, Slot)).ToList();
                if (!midCell.IsValid)
                    midCell = near[0];
                if (near.Contains(upHole) || Math.Max(Math.Abs(near[0].x - upHole.x), Math.Abs(near[0].z - upHole.z)) > 1)
                    everyOffset = false;
            }
            if (!everyOffset)
                continue;
            upTurretTarget = Plain("up-turret-target", cand);
            upTurretInfo = "target " + cand + ", hole " + upHole + ", draw-line crossing " + midCell;
            break;
        }
        c.Check("the upward turret case found a target whose draw-position line misses the hole by one cell, for every destination offset",
            upTurretTarget != null, new { upTurretInfo });
        var mortarDef = c.Def<ThingDef>("Turret_Mortar");
        mortar = GenSpawn.Spawn(ThingMaker.MakeThing(mortarDef, mortarDef.MadeFromStuff ? GenStuff.DefaultStuffFor(mortarDef) : null), new IntVec3(73, 0, 104), c.Map, Rot4.North);
        mortar.SetFaction(Faction.OfPlayer);
        c.Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
    }

    public override bool AdvanceNative(Context c)
    {
        if (done)
            return true;
        if (phase == 0)
        {
            LogCombat(true);
            Checks(c);
            rig.SolverChecks(c, slack: true);
            shots = Shots();
            rig.BuildShots((verb, target) => CrossLevelFireShow.CastShot(verb, target), "vanilla");
            phase = 1;
            return false;
        }
        if (shotIndex < shots.Length)
        {
            if (shots[shotIndex].Advance(c))
                shotIndex++;
            return false;
        }
        if (!rig.Advance(c))
            return false;
        if (!rigChecked)
        {
            rigChecked = true;
            ShotChecks(c);
            rig.ShotChecks(c, r => VRec.Samples(r), r => CrossingOf(r));
            BuildSteps(c);
        }
        while (stepIndex < steps.Count)
        {
            if (!steps[stepIndex](c))
                return false;
            stepIndex++;
            if (finalSave)
            {
                LogCombat(false);
                done = true;
                return true;
            }
        }
        LogCombat(false);
        done = true;
        return true;
    }

    private void Checks(Context c)
    {
        Map map = c.Map;

        // 1. The roof-edge shot is solved, crosses the roof plane halfway out, and enters the
        //    lower level well short of the target.
        var edge = Solve(map, EdgeShooterCell, FarTargetCell, 100f);
        c.Check("roof edge -> ground 10 cells out is solved", edge.valid, edge);
        c.Check("the crossing is halfway out (5 cells), not over the target",
            edge.valid && Math.Abs(edge.opening.z - (EdgeShooterCell.z - 5)) <= 1 && edge.opening.x == 58, edge);
        c.Check("the round enters the lower level about 5 cells from the target",
            edge.valid && edge.entry.z < Slot && Math.Abs((edge.entry - FarTargetCell).LengthHorizontal - 5f) <= 1.01f, edge);
        c.Check("range is the 3D distance (sqrt(10^2 + 2^2))",
            edge.valid && Math.Abs(edge.distance - Mathf.Sqrt(104f)) < 0.01f, edge);

        // 2. Range is enforced on that distance, from above and from below.
        c.Check("10 cells horizontal is out of range for a 10-range weapon one level down",
            !Solve(map, EdgeShooterCell, FarTargetCell, 10f).valid);
        c.Check("and in range for 10.3", Solve(map, EdgeShooterCell, FarTargetCell, 10.3f).valid);
        c.Check("the same holds firing up", !Solve(map, FarTargetCell, EdgeShooterCell, 10f).valid
            && Solve(map, FarTargetCell, EdgeShooterCell, 10.3f).valid);

        // 3. Standing back from the edge no longer covers the foot of the wall. The old
        //    balcony rule (kept for jumps) still finds the open air over the target.
        var back = Solve(map, BackShooterCell, WallFootTargetCell, 100f);
        c.Check("6 cells back from the edge cannot hit 2 cells from the wall's foot", !back.valid, back);
        c.Check("the jump rule still finds a hole for the same pair",
            SolveArc(map, BackShooterCell, WallFootTargetCell, 100f).valid);
        c.Check("6 cells back can still hit a target far enough out (line clears the roof)",
            Solve(map, BackShooterCell, new IntVec3(58, 0, 4), 100f).valid);

        // 4. Issue #11: a probe for a different shot between solve and launch does not change
        //    which crossing this round uses.
        var decoy = Solve(map, DecoyShooterCell, DecoyTargetCell, 100f);
        c.Check("the decoy shot has its own, different crossing", decoy.valid && decoy.entry != edge.entry, decoy);
        var decoyVerb = decoyShooter.equipment.PrimaryEq.PrimaryVerb;
        bool probed = decoyVerb.TryFindShootLineFromTo(decoyShooter.Position, decoyTarget, out _);
        c.Check("the decoy's shoot-line probe ran and succeeded", probed);
        var round = Launch(c, edgeShooter, farTarget);
        Vector3 origin = (Vector3)OriginField.GetValue(round);
        Vector3 destination = (Vector3)DestinationField.GetValue(round);
        IntVec3 planned = PlannedCrossing(round, 0);
        c.Check("the round leaves from its own shooter, on the roof, aimed at the target as seen from the roof",
            origin.z >= Slot && Mathf.Abs(origin.x - (EdgeShooterCell.x + 0.5f)) < 1f && Mathf.Abs(origin.z - (EdgeShooterCell.z + 0.5f)) < 1f
            && destination.z >= Slot && Mathf.Abs(destination.z - (FarTargetCell.z + Slot + 0.5f)) < 0.5f,
            new { origin = origin.ToString(), destination = destination.ToString() });
        c.Check("it is planned to cross at its own crossing, not the decoy's (issue #11)",
            Cheb(planned, edge.opening) <= 1 && Cheb(planned, decoy.opening) > 3,
            new { planned = planned.ToString(), opening = edge.opening.ToString(), decoy = decoy.opening.ToString() });
        round.Destroy();

        // 5. A round with no crossing (a mod's direct Launch, or a burst that kept firing)
        //    stays on the shooter's level and lands where its line meets the roof.
        var blocked = Launch(c, backShooter, wallFootTarget);
        Vector3 bOrigin = (Vector3)OriginField.GetValue(blocked);
        Vector3 bDestination = (Vector3)DestinationField.GetValue(blocked);
        c.Check("an unsolved round flies on the shooter's level",
            bOrigin.z >= Slot && bDestination.z >= Slot,
            new { origin = bOrigin.ToString(), destination = bDestination.ToString() });
        c.Check("and lands where its line meets the roof (halfway), not over the target",
            Mathf.Abs(bDestination.z - 88.5f) < 0.6f && Mathf.Abs(bDestination.x - 58.5f) < 0.6f
            && blocked.usedTarget.Cell == new IntVec3(58, 0, 88),
            new { destination = bDestination.ToString(), usedTarget = blocked.usedTarget.Cell.ToString() });
        blocked.Destroy();
        edgeSolution = edge;
    }

    // 6. The same shots through the rifle's real TryCastShot, followed over native frames
    //    (and photographed under --rendered): the roof-edge shot and the refused one from
    //    further back, each seen from the upper level and from the lower one.
    private CrossLevelShot[] Shots()
    {
        var edge = edgeSolution;
        Vector3 Cell(IntVec3 cell) => cell.ToVector3Shifted();
        Func<object[]> edgeMarks = () => new object[]
        {
            "shooter (upper floor)", edgeShooter.DrawPos,
            "target (lower floor)", farTarget.DrawPos,
            "line crosses the floor", Cell(edge.opening),
            "entry (lower floor)", Cell(edge.entry),
            "target seen from above", farTarget.DrawPos + new Vector3(0f, 0f, Slot)
        };
        Func<object[]> backMarks = () => new object[]
        {
            "shooter (upper floor)", backShooter.DrawPos,
            "target (lower floor)", wallFootTarget.DrawPos,
            "line meets the roof", new Vector3(58.5f, 0f, 88.5f),
            "target seen from above", wallFootTarget.DrawPos + new Vector3(0f, 0f, Slot)
        };
        Func<bool> edgeFire = () => CrossLevelFireShow.CastShot(edgeShooter.equipment.PrimaryEq.PrimaryVerb, farTarget);
        Func<bool> backFire = () => CrossLevelFireShow.CastShot(backShooter.equipment.PrimaryEq.PrimaryVerb, wallFootTarget);
        return new[]
        {
            new CrossLevelShot("vanilla-edge-upper", 1, new Vector3(58f, 0f, 84f), 16f, edgeFire, edgeMarks),
            new CrossLevelShot("vanilla-edge-lower", 0, new Vector3(58f, 0f, 18f), 12f, edgeFire, edgeMarks),
            new CrossLevelShot("vanilla-back-upper", 1, new Vector3(58f, 0f, 86f), 16f, backFire, backMarks),
            new CrossLevelShot("vanilla-back-lower", 0, new Vector3(58f, 0f, 20f), 12f, backFire, backMarks),
        };
    }

    private void ShotChecks(Context c)
    {
        for (int i = 0; i < 2; i++)
        {
            var shot = shots[i];
            var path = VRec.Samples(shot.Round);
            IntVec3 cross = CrossingOf(shot.Round);
            c.Check("real cast " + shot.Name + ": the rifle fired a round",
                shot.Fired && shot.Round != null, new { fired = shot.Fired });
            c.Check("real cast " + shot.Name + ": the round left the shooter on the roof and crossed the floor once, at the solved crossing",
                path.Count > 0 && path[0].z >= Slot && Mathf.Abs(path[0].x - (EdgeShooterCell.x + 0.5f)) < 1f
                && VRec.Jumps(shot.Round) == 1 && Cheb(cross, edgeSolution.opening) <= 1,
                new { crossing = cross.ToString(), opening = edgeSolution.opening.ToString(), path = VRec.Path(shot.Round) });
        }
        for (int i = 2; i < 4; i++)
        {
            var shot = shots[i];
            c.Check("real cast " + shot.Name + ": refused, no round", !shot.Fired && shot.Round == null, new { fired = shot.Fired });
        }
    }

    private static int Cheb(IntVec3 a, IntVec3 b) => a.IsValid && b.IsValid ? Math.Max(Math.Abs(a.x - b.x), Math.Abs(a.z - b.z)) : 99;

    /// <summary>The planned crossing cell k of a just-launched round (upper band), from the
    /// mod's flight plan.</summary>
    private static IntVec3 PlannedCrossing(Projectile p, int k)
    {
        var flight = AccessTools.TypeByName("AsAboveSoBelow.ABVanillaFlight");
        var args = new object[] { p, null };
        if (!(bool)AccessTools.Method(flight, "TryGetPlan").Invoke(null, args))
            return IntVec3.Invalid;
        var plan = args[1];
        var fractions = (List<float>)AccessTools.Field(plan.GetType(), "fractions").GetValue(plan);
        if (k >= fractions.Count)
            return IntVec3.Invalid;
        var pos = (Vector3)AccessTools.Method(flight, "PositionAt").Invoke(null, new object[] { p, fractions[k] });
        return pos.ToIntVec3();
    }

    /// <summary>Where a flown round crossed the floor going down, in the upper band: halfway
    /// along its line, which runs from where it left (first sample, upper band) to its final
    /// destination (lower band, brought up one Slot).</summary>
    private static IntVec3 CrossingOf(Thing r)
    {
        var path = VRec.Samples(r);
        if (path.Count == 0 || VRec.Jumps(r) != 1 || !(r is Projectile p))
            return IntVec3.Invalid;
        Vector3 d = (Vector3)DestinationField.GetValue(p);
        Vector3 start = path[0];
        if (d.z < Slot) d.z += Slot;
        if (start.z < Slot) start.z += Slot;
        return ((start + d) / 2f).ToIntVec3();
    }

    private static Projectile Fire(Context c, Pawn shooter, LocalTargetInfo target, string def = "Bullet_AssaultRifle", IntVec3? from = null)
    {
        var proj = (Projectile)GenSpawn.Spawn(c.Def<ThingDef>(def), from ?? shooter.Position, c.Map);
        Vector3 o = from.HasValue ? from.Value.ToVector3Shifted() : shooter.DrawPos;
        proj.Launch(shooter, o, target, target, ProjectileHitFlags.All);
        VRec.Track(proj);
        return proj;
    }

    /// <summary>Step: fire, then wait (native frames) for the round to land.</summary>
    private Func<Context, bool> Shot(string name, Func<Context, Thing> fire, Action<Context, Thing> check, int maxFrames = 600)
    {
        Thing round = null;
        bool fired = false;
        int frames = 0;
        return c =>
        {
            if (!fired)
            {
                fired = true;
                round = fire(c);
                if (round == null)
                {
                    check(c, null);
                    return true;
                }
                return false;
            }
            if (round.Spawned && ++frames < maxFrames)
                return false;
            check(c, round);
            return true;
        };
    }

    private void BuildSteps(Context c)
    {
        // 1 + 2. A round fired down one floor, sampled every step: it leaves the shooter, flies
        //    on the roof, moves down one Slot at the solved crossing and hits; the flight time
        //    is the 3D length. Control: the same on one floor.
        int launchTicks = 0;
        Vector3 launchO = Vector3.zero, launchD = Vector3.zero;
        steps.Add(Shot("down", cc =>
        {
            var p = Fire(cc, edgeShooter, downTarget);
            launchTicks = (int)AccessTools.Field(typeof(Projectile), "ticksToImpact").GetValue(p);
            launchO = (Vector3)OriginField.GetValue(p);
            launchD = (Vector3)DestinationField.GetValue(p);
            return p;
        }, (cc, r) =>
        {
            var path = VRec.Samples(r);
            var imp = VRec.ImpactOf(r);
            IntVec3 cross = CrossingOf(r);
            float length = 0f;
            Vector3 Local(Vector3 v) => v.z < Slot ? v + new Vector3(0f, 0f, Slot) : v;
            for (int i = 1; i < path.Count; i++)
                length += (Local(path[i]) - Local(path[i - 1])).Yto0().magnitude;
            float horizontal = (Local(path[path.Count - 1]) - Local(path[0])).Yto0().magnitude;
            // Vanilla's 3D length: the muzzle keeps its altitude (origin.y, ~8.45) and the
            // destination is one storey (2) below the ground.
            float dy = launchO.y - launchD.y;
            float expectTicks = Mathf.Sqrt(horizontal * horizontal + dy * dy) / c.Def<ThingDef>("Bullet_AssaultRifle").projectile.SpeedTilesPerTick;
            cc.Check("flight: the round starts at the real shooter on the roof, flies there, moves down exactly one Slot at the solved crossing and hits the target",
                path.Count > 2 && path[0].z >= Slot && Mathf.Abs(path[0].z - (EdgeShooterCell.z + 0.5f)) < 1f
                && VRec.Jumps(r) == 1 && Cheb(cross, new IntVec3(58, 0, 81)) <= 1 && imp.hit == downTarget,
                new { crossing = cross.ToString(), opening = edgeSolution.opening.ToString(), hit = imp.hit?.LabelShort, path = VRec.Path(r) });
            cc.Check("flight: the path is the straight line (no detour) and the flight time is the 3D length over the round's speed",
                Mathf.Abs(length - horizontal) < 0.3f && Mathf.Abs(launchTicks - expectTicks) <= 1.01f
                && launchO.y > 5f && Mathf.Abs(launchD.y + 2f) < 0.01f,
                new { length, horizontal, launchTicks, expectTicks, originY = launchO.y, destinationY = launchD.y });
        }));
        steps.Add(Shot("control", cc => Fire(cc, controlShooter, controlTarget), (cc, r) =>
        {
            var imp = VRec.ImpactOf(r);
            cc.Check("control: the same round on one floor hits", imp.hit == controlTarget && VRec.Jumps(r) == 0,
                new { hit = imp.hit?.LabelShort, path = VRec.Path(r) });
        }));

        // 3. Cover. A wall on the lower leg, 2 cells past the crossing but 7 from the shooter:
        //    under phase 1 the round started at the crossing and the wall sat inside vanilla's
        //    5-cell no-intercept zone; now the zone counts from the real shooter.
        Thing coverWall = null;
        steps.Add(Shot("cover-wall", cc =>
        {
            coverWall = GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.Steel), new IntVec3(71, 0, 15), cc.Map);
            return Fire(cc, coverShooter, coverTarget);
        }, (cc, r) =>
        {
            var imp = VRec.ImpactOf(r);
            float fromShooter = (new Vector3(71.5f, 0f, 15.5f) - new Vector3(71.5f, 0f, 86.5f - Slot)).magnitude;
            float fromCrossing = (new Vector3(71.5f, 0f, 15.5f) - new Vector3(71.5f, 0f, 17.5f)).magnitude;
            cc.Check("cover: a wall on the lower leg, 7 cells from the shooter but 2 from where phase 1 started the round, stops it",
                imp.hit == coverWall && fromShooter > 5f && fromCrossing < 5f,
                new { hit = imp.hit?.LabelShort ?? imp.hit?.def.defName, fromShooter, fromCrossing, path = VRec.Path(r) });
            coverWall?.Destroy();
        }));
        steps.Add(Shot("parapet", cc => Fire(cc, parapetShooter, parapetTarget), (cc, r) =>
        {
            var imp = VRec.ImpactOf(r);
            cc.Check("cover: sandbags on the roof 2 cells in front of the shooter do not stop its own round (vanilla's 5-cell rule, from the muzzle)",
                imp.hit != parapet && VRec.Jumps(r) == 1 && imp.hit == parapetTarget,
                new { hit = imp.hit?.LabelShort ?? imp.hit?.def.defName, path = VRec.Path(r) });
        }));

        // 4. Firing up through the open air, and under the room's roof.
        steps.Add(Shot("up", cc => Fire(cc, upShooter, upTarget), (cc, r) =>
        {
            var imp = VRec.ImpactOf(r);
            var jumps = VRec.JumpList(r);
            cc.Check("up: a round fired up through open air moves up one Slot and hits the target on the roof",
                imp.hit == upTarget && jumps.Count == 1 && jumps[0] > 0, new { hit = imp.hit?.LabelShort, jumps, path = VRec.Path(r) });
        }));
        steps.Add(Shot("ceiling", cc => Fire(cc, ceilingShooter, ceilingTarget), (cc, r) =>
        {
            var imp = VRec.ImpactOf(r);
            var path = VRec.Samples(r);
            Vector3 end = path.Count > 0 ? path[path.Count - 1] : Vector3.zero;
            cc.Check("up: a round fired up under the room's roof stays on its own floor and lands where its line meets the ceiling",
                imp.recorded && imp.hit != ceilingTarget && VRec.Jumps(r) == 0 && end.z < Slot && Mathf.Abs(end.z - 34.5f) < 1.2f,
                new { hit = imp.hit?.LabelShort, end = end.ToString("F2"), path = VRec.Path(r) });
        }));

        // 5. A burst that keeps firing after its target moved behind the roof edge.
        steps.Add(Shot("burst-solved", cc => CastRound(cc, rocketShooter, rocketTarget), (cc, r) =>
        {
            cc.Check("burst: the triple rocket launcher's first rocket, solved, crosses the floor",
                r != null && VRec.Jumps(r) == 1, new { path = VRec.Path(r) });
        }));
        steps.Add(Shot("burst-unsolved", cc =>
        {
            // The launcher is single-use (consumed by the first cast here); a fresh one, and a
            // target 2 cells from the foot of the wall, where the line meets the roof. The cast
            // still fires: the triple rocket launcher has stopBurstWithoutLos off, exactly the
            // path a burst takes after its target steps out of the crossing.
            if (rocketShooter.equipment.Primary == null)
                rocketShooter.equipment.AddEquipment((ThingWithComps)ThingMaker.MakeThing(cc.Def<ThingDef>("Gun_TripleRocket")));
            var verb = rocketShooter.equipment.PrimaryEq.PrimaryVerb;
            bool line = verb.TryFindShootLineFromTo(rocketShooter.Position, rocketTarget2, out _);
            cc.Event("burst-target-moved", new { shootLine = line, stopBurstWithoutLos = verb.verbProps.stopBurstWithoutLos });
            return CastRound(cc, rocketShooter, rocketTarget2);
        }, (cc, r) =>
        {
            var path = VRec.Samples(r);
            var imp = VRec.ImpactOf(r);
            Vector3 end = path.Count > 0 ? path[path.Count - 1] : Vector3.zero;
            cc.Check("burst: with stopBurstWithoutLos off, a rocket fired after the target moved behind the roof edge lands on the roof where its line meets it",
                r != null && VRec.Jumps(r) == 0 && end.z >= Slot && end.z > 86f && end.z < 92.5f,
                new { end = end.ToString("F2"), hit = imp.hit?.LabelShort, path = VRec.Path(r) });
        }));

        // 7. The mortar keeps map coordinates.
        steps.Add(Shot("mortar", cc =>
        {
            var gun = ((Building_TurretGun)mortar).gun;
            var shells = gun.TryGetComp<CompChangeableProjectile>();
            shells?.LoadShell(cc.Def<ThingDef>("Shell_HighExplosive"), 1);
            return CastRound(cc, null, new LocalTargetInfo(new IntVec3(30, 0, 10)), ((Building_TurretGun)mortar).AttackVerb);
        }, (cc, r) =>
        {
            var path = VRec.Samples(r);
            var imp = VRec.ImpactOf(r);
            Vector3 end = path.Count > 0 ? path[path.Count - 1] : Vector3.zero;
            float miss = new Vector2(end.x - 30.5f, end.z - 10.5f).magnitude;
            cc.Check("mortar: the shell starts on the aimed level at the mortar's column (map coordinates), never crosses, and comes down by the aimed cell (within its forced-miss radius)",
                r != null && path.Count > 0 && path[0].z < Slot && Mathf.Abs(path[0].x - 73.5f) < 1.5f
                && !r.Spawned && VRec.Jumps(r) == 0 && path.All(v => v.z < Slot) && miss < 12f,
                new { start = path.Count > 0 ? path[0].ToString("F2") : "-", end = end.ToString("F2"), miss, path = VRec.Path(r) });
        }, 1500));

        // 9. Wild misses scatter in the target's band and stay out of the gutter.
        steps.Add(Shot("wild", cc =>
        {
            var line = new ShootLine(EdgeShooterCell, FarTargetCell);
            line.ChangeDestToMissWild(0f, false, cc.Map);
            cc.Event("wild-dest", new { dest = line.Dest.ToString() });
            var p = (Projectile)GenSpawn.Spawn(cc.Def<ThingDef>("Bullet_AssaultRifle"), EdgeShooterCell, cc.Map);
            p.Launch(edgeShooter, edgeShooter.DrawPos, line.Dest, farTarget, ProjectileHitFlags.NonTargetWorld);
            VRec.Track(p);
            return p;
        }, (cc, r) =>
        {
            var path = VRec.Samples(r);
            Vector3 end = path.Count > 0 ? path[path.Count - 1] : Vector3.zero;
            var bands = cc.Map.components.Single(AccessTools.TypeByName("AsAboveSoBelow.ABBandMap").IsInstanceOfType);
            bool gutter = (bool)AccessTools.Method(bands.GetType(), "InGutter").Invoke(bands, new object[] { end.ToIntVec3() });
            // Either it crosses at an opening and lands on the target's floor, or its line meets
            // the roof and it lands there; never the gutter, never both.
            int jumpsW = VRec.Jumps(r);
            bool crossedDown = jumpsW == 1 && end.z < Slot;
            bool stoppedOnRoof = jumpsW == 0 && end.z >= Slot;
            cc.Event("wild-outcome", new { crossedDown, stoppedOnRoof });
            cc.Check("wild: a wild miss scattered around the target either crosses and lands on the target's floor or lands on the roof where its line meets it, never in the gutter",
                !gutter && (crossedDown || stoppedOnRoof), new { end = end.ToString("F2"), gutter, jumps = jumpsW, path = VRec.Path(r) });
        }));

        // 10. Off camera, vanilla steps a projectile up to 15 ticks at a time.
        steps.Add(Shot("off-camera", cc =>
        {
            CrossLevelFireShow.ViewLevel(cc.Map, 0);
            Find.CameraDriver.SetRootPosAndSize(new Vector3(110f, 0f, 40f), 10f);
            return Fire(cc, edgeShooter, interleaveTarget ?? farTarget);
        }, (cc, r) =>
        {
            var imp = VRec.ImpactOf(r);
            int maxDelta = VRec.MaxDelta(r);
            cc.Check("off camera: a round stepped several ticks at a time still crosses once and hits",
                maxDelta > 1 && VRec.Jumps(r) == 1 && imp.hit == (interleaveTarget ?? farTarget),
                new { maxDelta, hit = imp.hit?.LabelShort, path = VRec.Path(r) });
        }));

        // 10b. On screen from the other floor: the lower floor is viewed with the camera on
        //      the shot, so the whole flight is drawn (the upper leg by the relay). Vanilla
        //      tests only the round's map cell, which is in the band above, and would step it
        //      15 ticks at a time; the tick-rate patch makes it tick every tick.
        steps.Add(Shot("watched-from-below", cc =>
        {
            CrossLevelFireShow.ViewLevel(cc.Map, 0);
            Find.CameraDriver.SetRootPosAndSize(new Vector3(53f, 0f, 15f), 14f);
            return Fire(cc, edgeShooter, watchTarget);
        }, (cc, r) =>
        {
            var imp = VRec.ImpactOf(r);
            int maxDelta = VRec.MaxDelta(r);
            cc.Check("on screen: a round watched from the lower floor ticks every tick on both legs, crosses once and hits",
                maxDelta == 1 && VRec.Jumps(r) == 1 && imp.hit == watchTarget && VRec.Samples(r).Count > 8,
                new { maxDelta, hit = imp.hit?.LabelShort, path = VRec.Path(r) });
        }));

        // 11. A crossing taken inside one multi-tick step (off camera, vanilla steps up to 15
        //     ticks at once): the intercept check is split at the crossing. A wall just past
        //     the crossing (lower floor) and one just before it (upper floor) are each hit in
        //     that step, at a Position on the right floor; a rocket explodes on the right floor.
        steps.Add(Shot("step-wall-after", cc => SteppedIntoWall(cc, 67, 16, "Bullet_AssaultRifle", after: true, out stepWall), (cc, r) =>
        {
            var imp = VRec.ImpactOf(r);
            cc.Check("split intercept: in one 15-tick step across the crossing, a wall just past it on the lower floor stops the round, at a Position on the lower floor",
                imp.hit == stepWall && imp.position.z < Slot, new { hit = imp.hit?.LabelShort ?? imp.hit?.def.defName, position = imp.position.ToString(), wall = stepWall?.Position.ToString(), path = VRec.Path(r) });
            stepWall?.Destroy();
        }));
        steps.Add(Shot("step-wall-before", cc => SteppedIntoWall(cc, 70, 16, "Bullet_AssaultRifle", after: false, out stepWall), (cc, r) =>
        {
            var imp = VRec.ImpactOf(r);
            cc.Check("split intercept: in the same kind of step, a wall just before the crossing on the upper floor stops the round there, at a Position on the upper floor",
                imp.hit == stepWall && imp.position.z >= Slot && VRec.Jumps(r) == 0, new { hit = imp.hit?.LabelShort ?? imp.hit?.def.defName, position = imp.position.ToString(), wall = stepWall?.Position.ToString(), path = VRec.Path(r) });
            stepWall?.Destroy();
        }));
        int explosionsBefore = 0;
        steps.Add(Shot("step-rocket", cc =>
        {
            explosionsBefore = VRec.Explosions.Count;
            return SteppedIntoWall(cc, 69, 20, "Bullet_Rocket", after: true, out stepWall);
        }, (cc, r) =>
        {
            var blasts = VRec.Explosions.Skip(explosionsBefore).ToList();
            cc.Check("split intercept: a rocket stopped by a wall just past the crossing, in a 15-tick step, explodes at that wall on the lower floor",
                blasts.Count > 0 && blasts[0].z < Slot && stepWall != null
                && Math.Max(Math.Abs(blasts[0].x - stepWallCell.x), Math.Abs(blasts[0].z - stepWallCell.z)) <= 1,
                new { blasts = blasts.Select(b => b.ToString()).ToArray(), wall = stepWallCell.ToString(), path = VRec.Path(r) });
            if (stepWall != null && !stepWall.Destroyed) stepWall.Destroy();
        }));

        // 12. The 2x2 turret, firing down through its one-cell hole and up through another,
        //     launched exactly as its cast launches (spawned on its placed cell, origin at its
        //     draw position), at a target it hits.
        Pawn turretDownTarget = null;
        steps.Add(Shot("turret-down", cc =>
        {
            // The rig's real cast may have downed its target, and vanilla lets a round miss a
            // pawn that is not standing half the time: use a fresh standing one in its place.
            turretDownTarget = rig.TurretTarget;
            if (turretDownTarget.Dead || turretDownTarget.Downed || turretDownTarget.GetPosture() != PawnPosture.Standing)
            {
                IntVec3 at = turretDownTarget.Position;
                if (turretDownTarget.Spawned)
                    turretDownTarget.DeSpawn();
                turretDownTarget = cc.SpawnPawn("turret-target-fresh", "Colonist", at, Faction.OfPlayer);
                turretDownTarget.drafter.Drafted = true;
            }
            return TurretLaunch(cc, rig.Turret, turretDownTarget);
        }, (cc, r) =>
        {
            var imp = VRec.ImpactOf(r);
            var jumps = VRec.JumpList(r);
            cc.Check("turret: firing down from its draw position, it crosses through the one-cell hole and hits",
                jumps.Count == 1 && jumps[0] < 0 && imp.hit == turretDownTarget, new { jumps, hit = imp.hit?.LabelShort, fresh = turretDownTarget != rig.TurretTarget, path = VRec.Path(r) });
        }));
        int slackBefore = 0;
        steps.Add(Shot("turret-up", cc =>
        {
            slackBefore = SlackUsed();
            return upTurretTarget == null ? null : TurretLaunch(cc, upTurret, upTurretTarget);
        }, (cc, r) =>
        {
            var imp = VRec.ImpactOf(r);
            var jumps = VRec.JumpList(r);
            cc.Check("turret: firing UP through a one-cell hole that its draw-position line misses by a cell, it is let through by the slack (counted) and hits",
                r != null && jumps.Count == 1 && jumps[0] > 0 && imp.hit == upTurretTarget && SlackUsed() > slackBefore,
                new { upTurretInfo, jumps, hit = imp.hit?.LabelShort, slackUsed = SlackUsed() - slackBefore, path = VRec.Path(r) });
        }));

        // 13. Flight time against the same shot on one floor, at 10 cells and at 2: vanilla's
        //     time (the muzzle keeps its altitude) plus one storey, never less. Under the old
        //     zeroed origin.y the cross-floor shot was faster: about 16 against 20 ticks at 10
        //     cells and about 5 against 13 at 2.
        steps.Add(cc =>
        {
            var tti = AccessTools.Field(typeof(Projectile), "ticksToImpact");
            foreach (int dist in new[] { 10, 2 })
            {
                // From the shooter's own draw position, as a cast does: the muzzle altitude
                // (origin.y) is part of vanilla's flight time.
                IntVec3 e = EdgeShooterCell;
                var cross = Fire(cc, edgeShooter, new LocalTargetInfo(new IntVec3(e.x, 0, e.z - Slot - dist)));
                var same = Fire(cc, edgeShooter, new LocalTargetInfo(new IntVec3(e.x, 0, e.z - dist)));
                int tc = (int)tti.GetValue(cross), ts = (int)tti.GetValue(same);
                Vector3 oc = (Vector3)OriginField.GetValue(cross), dc = (Vector3)DestinationField.GetValue(cross);
                Vector3 os = (Vector3)OriginField.GetValue(same), ds = (Vector3)DestinationField.GetValue(same);
                float speed = cross.def.projectile.SpeedTilesPerTick;
                int expect = Mathf.CeilToInt((oc - dc).magnitude / speed);
                int storey = Mathf.CeilToInt(2f / speed) + 1;
                cc.Event("timing", new { dist, cross = tc, same = ts, crossOriginY = oc.y, sameOriginY = os.y, crossDestY = dc.y, sameDestY = ds.y,
                    horizCross = (dc - oc).Yto0().magnitude, horizSame = (ds - os).Yto0().magnitude });
                cc.Check("flight time at " + dist + " cells: one floor down takes the same shot's time on one floor plus at most a storey, never less",
                    Math.Abs(tc - expect) <= 1 && tc >= ts - 1 && tc <= ts + storey + 1 && Mathf.Abs(oc.y - os.y) < 0.01f && oc.y > 5f,
                    new { dist, crossTicks = tc, sameFloorTicks = ts, expect, storeyTicks = storey, originY = oc.y, destinationY = dc.y });
                cross.Destroy();
                same.Destroy();
            }
            return true;
        });

        // 8. Save/reload: round A has crossed, B and C (C on one floor) were launched on the
        //    very tick of the save. Last step.
        Projectile roundA = null;
        int waited = 0;
        steps.Add(cc =>
        {
            if (roundA == null)
            {
                roundA = Fire(cc, longShooter, longTarget);
                return false;
            }
            if (VRec.Jumps(roundA) == 0 && roundA.Spawned && ++waited < 400)
                return false;
            var roundB = Fire(cc, longShooter, longTarget);
            var roundC = Fire(cc, controlShooter, controlTarget);
            cc.Check("save: round A has crossed and is in flight; B and C were just launched",
                roundA.Spawned && VRec.Jumps(roundA) == 1 && roundB.Spawned && roundC.Spawned, new { a = VRec.Path(roundA) });
            finalSave = true;
            return true;
        });
    }

    private Pawn interleaveTarget, downTarget, rocketTarget2, upTurretTarget, watchTarget;
    private Thing stepWall, upTurret;
    private IntVec3 stepWallCell;
    private string upTurretInfo = "";

    private static int SlackUsed() => (int)AccessTools.Field(AccessTools.TypeByName("AsAboveSoBelow.ABVanillaFlight"), "slackUsed").GetValue(null);

    /// <summary>Launch a round from the roof edge at a cell <paramref name="dist"/> cells out
    /// on the lower floor, put a wall one cell past (or before) its planned crossing, and step
    /// it once by 15 ticks - one step that contains the crossing - as vanilla does off camera.</summary>
    private Projectile SteppedIntoWall(Context c, int x, int dist, string def, bool after, out Thing wall)
    {
        var p = Fire(c, coverShooter, new LocalTargetInfo(new IntVec3(x, 0, 22 - dist)), def, new IntVec3(x, 0, 86));
        var flight = AccessTools.TypeByName("AsAboveSoBelow.ABVanillaFlight");
        var args = new object[] { p, null };
        AccessTools.Method(flight, "TryGetPlan").Invoke(null, args);
        float f = ((List<float>)AccessTools.Field(args[1].GetType(), "fractions").GetValue(args[1]))[0];
        var meet = (Vector3)AccessTools.Method(flight, "PositionAt").Invoke(null, new object[] { p, f });
        Vector3 dirv = (((Vector3)DestinationField.GetValue(p)) - ((Vector3)OriginField.GetValue(p))).Yto0().normalized;
        Vector3 at = meet + dirv * (after ? 1.0f : -1.0f);
        IntVec3 cell = at.ToIntVec3();
        if (after)
            cell = new IntVec3(cell.x, 0, cell.z - Slot);
        else
            c.Map.terrainGrid.SetTerrain(cell, c.Def<TerrainDef>("AB_RoofSurface")); // a floor to stand on
        wall = GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.Steel), cell, c.Map);
        stepWallCell = cell;
        // Walk it up to about 7 ticks before the crossing one tick at a time (the walls are
        // more than 5 cells out, beyond vanilla's no-intercept radius), then one 15-tick step.
        var tick = AccessTools.Method(typeof(Projectile), "TickInterval");
        var ttiField = AccessTools.Field(typeof(Projectile), "ticksToImpact");
        int start = (int)ttiField.GetValue(p);
        int crossTick = Mathf.FloorToInt(f * start);
        while (p.Spawned && start - (int)ttiField.GetValue(p) < crossTick - 7)
            tick.Invoke(p, new object[] { 1 });
        int before = (int)ttiField.GetValue(p);
        if (p.Spawned)
            tick.Invoke(p, new object[] { 15 });
        c.Event("stepped-wall", new { def, after, meet = meet.ToString("F2"), wall = cell.ToString(), startTicks = start, crossTick, stepFrom = start - before });
        return p;
    }

    /// <summary>A turret's round launched as its cast launches it: spawned on its placed cell,
    /// leaving from its draw position.</summary>
    private static Projectile TurretLaunch(Context c, Thing turret, Pawn target)
    {
        var verb = (Verb)AccessTools.Property(turret.GetType(), "AttackVerb").GetValue(turret);
        var def = (ThingDef)AccessTools.Property(typeof(Verb), "Projectile")?.GetValue(verb) ?? verb.verbProps.defaultProjectile;
        var p = (Projectile)GenSpawn.Spawn(def, turret.Position, c.Map);
        p.Launch(turret, turret.DrawPos, target, target, ProjectileHitFlags.IntendedTarget, false, ((Building_TurretGun)turret).gun);
        VRec.Track(p);
        return p;
    }

    /// <summary>A real TryCastShot; returns the round it launched.</summary>
    private static Thing CastRound(Context c, Pawn shooter, LocalTargetInfo target, Verb verb = null)
    {
        verb = verb ?? shooter.equipment.PrimaryEq.PrimaryVerb;
        var before = CrossLevelFireShow.Projectiles(c.Map);
        CrossLevelFireShow.CastShot(verb, target);
        var r = CrossLevelFireShow.Projectiles(c.Map).FirstOrDefault(t => !before.Contains(t));
        if (r != null)
            VRec.Track(r);
        return r;
    }

    // The mod's combat trace (origin, opening and entry of each round) for the log, and
    // daylight for the photographs.
    private static void LogCombat(bool on)
    {
        AccessTools.Field(AccessTools.TypeByName("AsAboveSoBelow.ABV2Debug"), "LogCombat")?.SetValue(null, on);
        var settings = AccessTools.Property(AccessTools.TypeByName("AsAboveSoBelow.ABMod"), "Settings")?.GetValue(null);
        if (settings != null)
            AccessTools.Field(settings.GetType(), "verboseLogging")?.SetValue(settings, on);
        CrossLevelFireShow.Daylight(on);
    }

    public override void Assert(Context c) => c.Check("the cross-level checks ran", done && finalSave);

    public override void AfterReload(Context c)
    {
        var edge = Solve(c.Map, EdgeShooterCell, FarTargetCell, 100f);
        c.Check("after reload the roof-edge shot still solves at the same crossing",
            edge.valid && Math.Abs(edge.opening.z - (EdgeShooterCell.z - 5)) <= 1, edge);

        // 8. The three rounds in flight at the save.
        var rounds = c.Map.listerThings.ThingsInGroup(ThingRequestGroup.Projectile).OfType<Projectile>().Where(p => p.Spawned).ToList();
        var flight = AccessTools.TypeByName("AsAboveSoBelow.ABVanillaFlight");
        int Next(Projectile p)
        {
            var args = new object[] { p, null };
            if (!(bool)AccessTools.Method(flight, "TryGetPlan").Invoke(null, args)) return -1;
            return (int)AccessTools.Field(args[1].GetType(), "next").GetValue(args[1]);
        }
        var a = rounds.FirstOrDefault(p => p.Position.z < Slot && p.Position.x > 74 && Next(p) == 1);
        var b = rounds.FirstOrDefault(p => p.Position.z >= Slot && Next(p) == 0);
        var ctl = rounds.FirstOrDefault(p => p.Position.x == 66 && p.Position.z < 12);
        c.Event("reloaded-rounds", new { rounds = rounds.Select(p => p.ThingID + "@" + p.Position + " next " + Next(p)).ToArray() });
        c.Check("save: all three rounds survive the reload with their flight plans (A crossed, B pending, C on one floor)",
            a != null && b != null && ctl != null, new { rounds = rounds.Select(p => p.Position.ToString()).ToArray() });
        if (a == null || b == null || ctl == null)
            return;
        var tick = AccessTools.Method(typeof(Projectile), "TickInterval");
        foreach (var r in new[] { a, b, ctl })
        {
            // Things compare by ID, so the reloaded round is the same key as the saved one:
            // start its record afresh.
            VRec.Retrack(r);
            for (int i = 0; i < 400 && r.Spawned; i++)
                tick.Invoke(r, new object[] { 1 });
        }
        Vector3 End(Projectile p) { var l = VRec.Samples(p); return l.Count > 0 ? l[l.Count - 1] : Vector3.zero; }
        float Near(Projectile p, IntVec3 cell) => new Vector2(End(p).x - cell.x - 0.5f, End(p).z - cell.z - 0.5f).magnitude;
        c.Check("save: after the reload A flies on without crossing again, B crosses once, and both reach the target in the lower band; C reaches its own",
            !a.Spawned && !b.Spawned && !ctl.Spawned && VRec.Jumps(a) == 0 && VRec.Jumps(b) == 1
            && Near(a, LongTargetCell) < 1.5f && Near(b, LongTargetCell) < 1.5f && Near(ctl, new IntVec3(66, 0, 12)) < 1.5f,
            new { a = VRec.Path(a), b = VRec.Path(b), c = VRec.Path(ctl) });
    }

    private static readonly IntVec3 LongTargetCell = new IntVec3(120, 0, 10);

    private static Projectile Launch(Context c, Pawn shooter, Pawn target)
    {
        var proj = (Projectile)GenSpawn.Spawn(c.Def<ThingDef>("Bullet_AssaultRifle"), shooter.Position, c.Map);
        proj.Launch(shooter, shooter.DrawPos, target, target, ProjectileHitFlags.None);
        return proj;
    }

    public struct Sol
    {
        public bool valid;
        public IntVec3 opening;
        public IntVec3 entry;
        public float distance;

        public override string ToString() => "valid=" + valid + " opening=" + opening + " entry=" + entry + " distance=" + distance;
    }

    private static Sol Solve(Map map, IntVec3 root, IntVec3 target, float range)
    {
        var args = new object[] { map, root, target, range, 0f, false, null };
        AccessTools.GetDeclaredMethods(Shaft).First(m => m.Name == "TrySolve" && m.GetParameters().Length == 7).Invoke(null, args);
        return Read(args[6]);
    }

    private static Sol SolveArc(Map map, IntVec3 root, IntVec3 target, float range)
    {
        var args = new object[] { map, root, target, range, 0f, null };
        AccessTools.Method(Shaft, "TrySolveArc").Invoke(null, args);
        return Read(args[5]);
    }

    private static Sol Read(object boxed)
    {
        var t = boxed.GetType();
        return new Sol
        {
            valid = (bool)t.GetField("valid").GetValue(boxed),
            opening = (IntVec3)t.GetField("opening").GetValue(boxed),
            entry = (IntVec3)t.GetField("entry").GetValue(boxed),
            distance = (float)t.GetField("distance").GetValue(boxed)
        };
    }
}

/// <summary>Test-side instrument on vanilla projectiles: position after every step (with the
/// step's delta), and what Impact hit.</summary>
public static class VRec
{
    private static bool installed;
    private static readonly Dictionary<Thing, List<Vector3>> samples = new Dictionary<Thing, List<Vector3>>();
    private static readonly Dictionary<Thing, int> maxDelta = new Dictionary<Thing, int>();
    private static readonly Dictionary<Thing, Impact> impacts = new Dictionary<Thing, Impact>();

    public struct Impact
    {
        public bool recorded;
        public Thing hit;
        public Vector3 at;
        public IntVec3 position;
    }

    /// <summary>Centres of every explosion, in order.</summary>
    public static readonly List<IntVec3> Explosions = new List<IntVec3>();

    private static void ExplosionPrefix(IntVec3 center) => Explosions.Add(center);

    public static void Install()
    {
        if (installed)
            return;
        installed = true;
        var h = new Harmony("aasb.test.vanilla-recorder");
        h.Patch(AccessTools.Method(typeof(Projectile), "TickInterval"), postfix: new HarmonyMethod(typeof(VRec), nameof(StepPostfix)) { priority = Priority.Last });
        h.Patch(AccessTools.Method(typeof(Projectile), "Impact"), prefix: new HarmonyMethod(typeof(VRec), nameof(ImpactPrefix)) { priority = Priority.First });
        h.Patch(AccessTools.Method(typeof(GenExplosion), nameof(GenExplosion.DoExplosion)), prefix: new HarmonyMethod(typeof(VRec), nameof(ExplosionPrefix)));
        h.Patch(AccessTools.Method(typeof(Projectile), nameof(Projectile.Launch), new[] { typeof(Thing), typeof(Vector3), typeof(LocalTargetInfo), typeof(LocalTargetInfo), typeof(ProjectileHitFlags), typeof(bool), typeof(Thing), typeof(ThingDef) }),
            postfix: new HarmonyMethod(typeof(VRec), nameof(LaunchPostfix)) { priority = Priority.Last });
    }

    /// <summary>Every vanilla round is tracked from its launch (after the mod has planned
    /// it), so casts made by the shared shot helpers are sampled too.</summary>
    private static void LaunchPostfix(Projectile __instance)
    {
        if (!samples.ContainsKey(__instance))
            Track(__instance);
    }

    public static void Track(Thing r)
    {
        if (r is Projectile p && !samples.ContainsKey(p))
        {
            samples[p] = new List<Vector3> { p.ExactPosition };
            maxDelta[p] = 0;
        }
    }

    public static void Retrack(Thing r)
    {
        samples.Remove(r);
        maxDelta.Remove(r);
        impacts.Remove(r);
        Track(r);
    }

    private static void StepPostfix(Projectile __instance, int delta)
    {
        if (samples.TryGetValue(__instance, out var l))
        {
            // Also after a step that destroyed it: an explosive's Impact override does not
            // reach Projectile.Impact, so this is where its last position is caught.
            l.Add(__instance.ExactPosition);
            maxDelta[__instance] = Math.Max(maxDelta[__instance], delta);
        }
    }

    private static void ImpactPrefix(Projectile __instance, Thing hitThing)
    {
        if (samples.TryGetValue(__instance, out var l) && !impacts.ContainsKey(__instance))
        {
            impacts[__instance] = new Impact { recorded = true, hit = hitThing, at = __instance.ExactPosition, position = __instance.Position };
            l.Add(__instance.ExactPosition);
        }
    }

    public static List<Vector3> Samples(Thing r) => r != null && samples.TryGetValue(r, out var l) ? l : new List<Vector3>();

    public static Impact ImpactOf(Thing r) => r != null && impacts.TryGetValue(r, out var i) ? i : default(Impact);

    public static int MaxDelta(Thing r) => r != null && maxDelta.TryGetValue(r, out var d) ? d : 0;

    public static List<float> JumpList(Thing r)
    {
        var l = Samples(r);
        var j = new List<float>();
        for (int i = 1; i < l.Count; i++)
            if (Mathf.Abs(l[i].z - l[i - 1].z) > 32f)
                j.Add(l[i].z - l[i - 1].z);
        return j;
    }

    public static int Jumps(Thing r) => JumpList(r).Count;

    public static string[] Path(Thing r) => Samples(r).Select(v => v.ToString("F2")).ToArray();
}

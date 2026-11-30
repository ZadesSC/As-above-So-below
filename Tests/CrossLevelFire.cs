using System;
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
        LogCombat(false);
        ShotChecks(c);
        rig.ShotChecks(c, r =>
        {
            var v = (Vector3)OriginField.GetValue(r);
            return new Vector2(v.x, v.z);
        });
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
        c.Check("the round starts at its own crossing, not the decoy's",
            origin.ToIntVec3() == edge.entry, new { origin = origin.ToString(), expected = edge.entry.ToString(), decoy = decoy.entry.ToString() });
        c.Check("the round flies on the target's level, about 5 cells",
            destination.z < Slot && Math.Abs((destination - origin).Yto0().magnitude - 5f) <= 1.5f,
            new { origin = origin.ToString(), destination = destination.ToString() });
        round.Destroy();

        // 5. A round with no crossing stays on the shooter's level and never reaches the
        //    target through the roof.
        var blocked = Launch(c, backShooter, wallFootTarget);
        Vector3 bOrigin = (Vector3)OriginField.GetValue(blocked);
        Vector3 bDestination = (Vector3)DestinationField.GetValue(blocked);
        c.Check("an unsolved round is launched on the shooter's level",
            bOrigin.z >= Slot && bDestination.z >= Slot,
            new { origin = bOrigin.ToString(), destination = bDestination.ToString() });
        c.Check("it lands over the target, not on it",
            bDestination.ToIntVec3() == WallFootTargetCell + new IntVec3(0, 0, Slot),
            new { destination = bDestination.ToString() });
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
            Vector3 origin = shot.Round != null ? (Vector3)OriginField.GetValue(shot.Round) : Vector3.zero;
            c.Check("real cast " + shot.Name + ": the rifle fired a round",
                shot.Fired && shot.Round != null, new { fired = shot.Fired });
            c.Check("real cast " + shot.Name + ": the round started at the solved entry, about 5 cells short of the target",
                shot.Round != null && origin.ToIntVec3() == edgeSolution.entry,
                new { origin = origin.ToString(), entry = edgeSolution.entry.ToString(), flight = shot.Flight.ToArray() });
        }
        for (int i = 2; i < 4; i++)
        {
            var shot = shots[i];
            bool stayed = true;
            object detail = new { fired = shot.Fired };
            if (shot.Round != null)
            {
                Vector3 origin = (Vector3)OriginField.GetValue(shot.Round);
                Vector3 destination = (Vector3)DestinationField.GetValue(shot.Round);
                stayed = origin.z >= Slot && destination.z >= Slot;
                detail = new { fired = shot.Fired, origin = origin.ToString(), destination = destination.ToString() };
            }
            c.Check("real cast " + shot.Name + ": no round reaches the lower floor through the roof", stayed, detail);
        }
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

    public override void Assert(Context c) => c.Check("the cross-level checks ran", done);

    public override void AfterReload(Context c)
    {
        var edge = Solve(c.Map, EdgeShooterCell, FarTargetCell, 100f);
        c.Check("after reload the roof-edge shot still solves at the same crossing",
            edge.valid && Math.Abs(edge.opening.z - (EdgeShooterCell.z - 5)) <= 1, edge);
    }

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

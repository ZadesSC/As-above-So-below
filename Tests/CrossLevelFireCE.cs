using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Rwtf;
using UnityEngine;
using Verse;

// Cross-level fire under Combat Extended. Same two-level fixture and geometry as
// Tests/CrossLevelFire.cs (build it with Tests/WorkshopParity.cs and Tests/CrossLevelFireShow.cs),
// but every shot goes through CE: Verb_ShootCE.TryCastShot, TryFindCEShootLineFromTo and
// ProjectileCE.Launch. CE is touched by reflection only, so this file compiles without it.
//
// Layout (x = 58 unless noted, band 0 below, band 1 above, Slot 64):
//   band 0: a roofed room spans z 22..41; open ground z 2..20 across x 2..125.
//   band 1: the room's roof surface spans z 86..105; open air z 66..85 across x 2..125.
public sealed class CrossLevelFireCEScenario : Rwtf.Scenario
{
    private const int Slot = 64;

    private static readonly IntVec3 EdgeShooterCell = new IntVec3(58, 0, 86);
    private static readonly IntVec3 FarTargetCell = new IntVec3(58, 0, 12);
    private static readonly IntVec3 BackShooterCell = new IntVec3(58, 0, 92);
    private static readonly IntVec3 WallFootTargetCell = new IntVec3(58, 0, 20);
    private static readonly IntVec3 DecoyShooterCell = new IntVec3(68, 0, 86);
    private static readonly IntVec3 DecoyTargetCell = new IntVec3(68, 0, 6);
    private static readonly IntVec3 PistolShooterCell = new IntVec3(64, 0, 86);

    private static Type Shaft => AccessTools.TypeByName("AsAboveSoBelow.ABShaft");
    private static Type Compat => AccessTools.TypeByName("AsAboveSoBelow.ABCECompat");
    private static Type VerbCE => AccessTools.TypeByName("CombatExtended.Verb_LaunchProjectileCE");
    private static Type ProjectileCE => AccessTools.TypeByName("CombatExtended.ProjectileCE");

    private Pawn edgeShooter, farTarget, backShooter, wallFootTarget, decoyShooter, decoyTarget;
    private Pawn pistolShooter, pistolNear, pistolFar;
    private int nearH, farH;
    private float pistolRange;
    private bool done;
    private int phase;
    private Sol edgeSolution;
    private CrossLevelShot[] shots;
    private int shotIndex;
    private readonly CrossLevelFireRig rig = new CrossLevelFireRig();

    // The issue #11 interleave: run another shooter's shoot-line probe INSIDE a real
    // TryCastShot, after the cast has solved its shot and before the round is launched.
    private static Func<bool> interleave;
    private static bool interleaveRan;
    private static bool interleaveResult;

    public override string Id => "aasb.cross-level-fire-ce";
    public override string Intent => "Under Combat Extended, a shot between levels enters the target's level where its line crosses the floor, is range-limited in 3D, and each round uses its own crossing";
    public override string ProgressionMode => "native-frames-v1";
    public override string EvidenceLevel => "direct-api";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2", "CETeam.CombatExtended" };
    public override string[] RequiredDefs => new[] { "AB2_LadderUp", "Gun_AssaultRifle", "Gun_Autopistol" };
    public override FixtureProvider Fixture => new WorkshopParityFixture();

    public override void Setup(Context c)
    {
        foreach (var cell in new CellRect(2, 2, 124, 19))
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
        var openAir = c.Def<TerrainDef>("AB_OpenAir");
        foreach (var cell in new CellRect(2, 64 + 2, 124, 20))
        {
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
        c.Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();

        edgeShooter = c.SpawnPawn("edge-shooter", "Colonist", EdgeShooterCell, Faction.OfPlayer);
        farTarget = c.SpawnPawn("far-target", "Colonist", FarTargetCell, Faction.OfPlayer);
        backShooter = c.SpawnPawn("back-shooter", "Colonist", BackShooterCell, Faction.OfPlayer);
        wallFootTarget = c.SpawnPawn("wall-foot-target", "Colonist", WallFootTargetCell, Faction.OfPlayer);
        decoyShooter = c.SpawnPawn("decoy-shooter", "Colonist", DecoyShooterCell, Faction.OfPlayer);
        decoyTarget = c.SpawnPawn("decoy-target", "Colonist", DecoyTargetCell, Faction.OfPlayer);
        pistolShooter = c.SpawnPawn("pistol-shooter", "Colonist", PistolShooterCell, Faction.OfPlayer);
        foreach (var shooter in new[] { edgeShooter, backShooter, decoyShooter })
            Arm(c, shooter, "Gun_AssaultRifle");
        Arm(c, pistolShooter, "Gun_Autopistol");

        // Range targets: the furthest horizontal distance whose 3D distance (one level, 2 cells
        // high) is still in range, and the next cell out. With CE's 12-cell pistol that next
        // cell is exactly 12 out: in range on one level, out of range from the roof.
        pistolRange = pistolShooter.equipment.PrimaryEq.PrimaryVerb.EffectiveRange;
        nearH = Mathf.FloorToInt(Mathf.Sqrt(pistolRange * pistolRange - 4f));
        farH = nearH + 1;
        c.Event("pistol-range", new { range = pistolRange, nearH, farH });
        int localZ = PistolShooterCell.z - Slot;
        if (localZ - farH >= 2)
        {
            pistolNear = c.SpawnPawn("pistol-near", "Colonist", new IntVec3(PistolShooterCell.x, 0, localZ - nearH), Faction.OfPlayer);
            pistolFar = c.SpawnPawn("pistol-far", "Colonist", new IntVec3(PistolShooterCell.x, 0, localZ - farH), Faction.OfPlayer);
        }
        foreach (var p in c.Map.mapPawns.AllPawnsSpawned.Where(p => p.drafter != null))
            p.drafter.Drafted = true;

        c.Check("every shooter is capable of violence",
            new[] { edgeShooter, backShooter, decoyShooter, pistolShooter }.All(p => !p.WorkTagIsDisabled(WorkTags.Violent)));
        c.Check("Combat Extended is loaded", VerbCE != null && ProjectileCE != null);
        c.Check("the rifle and pistol use CE verbs",
            VerbCE != null && VerbCE.IsInstanceOfType(edgeShooter.equipment.PrimaryEq.PrimaryVerb)
            && VerbCE.IsInstanceOfType(pistolShooter.equipment.PrimaryEq.PrimaryVerb),
            new { rifle = edgeShooter.equipment.PrimaryEq.PrimaryVerb.GetType().FullName });
        c.Check("the mod armed its CE launch seam", (bool)AccessTools.Field(Compat, "launchSeamFound").GetValue(null));
        c.Check("the edge shooter stands on the roof surface",
            c.Map.terrainGrid.TerrainAt(EdgeShooterCell).defName == "AB_RoofSurface");

        // The review round's turret and cover cases (Tests/CrossLevelFireShow.cs); the slack
        // cases are solver-only and run in the vanilla scenario.
        rig.Setup(c, p => Arm(c, p, "Gun_AssaultRifle"));
        Reload(rig.TurretVerb.EquipmentSource);
        c.Check("rig: the turret uses a CE verb", VerbCE != null && VerbCE.IsInstanceOfType(rig.TurretVerb),
            new { verb = rig.TurretVerb?.GetType().FullName, turret = rig.Turret.GetType().FullName });
    }

    private static void Arm(Context c, Pawn pawn, string gun)
    {
        CrossLevelFireShow.MakeAbleToShoot(pawn);
        var weapon = (ThingWithComps)ThingMaker.MakeThing(c.Def<ThingDef>(gun));
        pawn.equipment.AddEquipment(weapon);
        Reload(pawn);
    }

    private static void Reload(Pawn pawn) => Reload(pawn.equipment.PrimaryEq.parent);

    private static void Reload(ThingWithComps weapon)
    {
        if (weapon == null)
            return;
        var ammo = weapon.AllComps.FirstOrDefault(x => x.GetType().FullName == "CombatExtended.CompAmmoUser");
        if (ammo != null)
            AccessTools.Method(ammo.GetType(), "ResetAmmoCount").Invoke(ammo, new object[] { null });
    }

    public override bool AdvanceNative(Context c)
    {
        if (done)
            return true;
        if (phase == 0)
        {
            SetLogCombat(true);
            Checks(c);
            rig.SolverChecks(c, slack: false);
            shots = Shots();
            rig.BuildShots((verb, target) =>
            {
                Reload(verb.EquipmentSource);
                return CrossLevelFireShow.CastShot(verb, target);
            }, "ce");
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
        SetLogCombat(false);
        ShotChecks(c);
        var originField = AccessTools.Field(ProjectileCE, "origin");
        rig.ShotChecks(c, r => (Vector2)originField.GetValue(r));
        done = true;
        return true;
    }

    private void Checks(Context c)
    {
        Map map = c.Map;
        var edge = Solve(map, EdgeShooterCell, FarTargetCell, 100f);
        edgeSolution = edge;
        var decoy = Solve(map, DecoyShooterCell, DecoyTargetCell, 100f);
        c.Check("roof edge -> ground 10 cells out is solved, entering about 5 cells from the target",
            edge.valid && edge.entry.z < Slot && Math.Abs((edge.entry - FarTargetCell).LengthHorizontal - 5f) <= 1.01f, edge);
        c.Check("the decoy shot has its own, different crossing", decoy.valid && decoy.entry != edge.entry, decoy);

        // 1 + 2. A real CE cast from the roof edge, with another CE shooter's shoot-line probe
        //    run in the middle of it (issue #11). The round must start at ITS OWN entry.
        var harmony = new Harmony("aasb.test.cross-level-fire-ce");
        var shiftTarget = AccessTools.GetDeclaredMethods(VerbCE)
            .FirstOrDefault(m => m.Name == "ShiftTarget" && m.GetParameters().Length == 5);
        c.Check("CE's ShiftTarget (between shoot line and launch) was found", shiftTarget != null);
        harmony.Patch(shiftTarget, prefix: new HarmonyMethod(typeof(CrossLevelFireCEScenario), nameof(ShiftTargetPrefix)));
        var decoyVerb = decoyShooter.equipment.PrimaryEq.PrimaryVerb;
        var probe = AccessTools.GetDeclaredMethods(VerbCE)
            .First(m => m.Name == "TryFindCEShootLineFromTo" && m.GetParameters().Length == 3);
        interleave = () => (bool)probe.Invoke(decoyVerb, new object[] { decoyShooter.Position, new LocalTargetInfo(decoyTarget), null });
        interleaveRan = false;
        Thing round;
        bool fired;
        try
        {
            var before = CrossLevelFireShow.Projectiles(map);
            Reload(edgeShooter);
            fired = CrossLevelFireShow.CastShot(edgeShooter.equipment.PrimaryEq.PrimaryVerb, farTarget);
            round = CrossLevelFireShow.Projectiles(map).FirstOrDefault(t => !before.Contains(t));
        }
        finally
        {
            interleave = null;
            harmony.Unpatch(shiftTarget, HarmonyPatchType.Prefix, harmony.Id);
        }
        c.Check("the CE rifle's real TryCastShot fired a ProjectileCE", fired && round != null && ProjectileCE.IsInstanceOfType(round),
            new { fired, round = round?.GetType().FullName });
        c.Check("the decoy's CE shoot-line probe ran inside that cast and succeeded", interleaveRan && interleaveResult);
        Vector2 origin = round != null ? (Vector2)AccessTools.Field(ProjectileCE, "origin").GetValue(round) : Vector2.zero;
        var info = new { origin = origin.ToString("F2"), entry = edge.entry.ToString(), decoyEntry = decoy.entry.ToString(), target = FarTargetCell.ToString() };
        c.Check("the ProjectileCE starts at its own solved entry on the target's level",
            round != null && Mathf.FloorToInt(origin.x) == edge.entry.x && Mathf.FloorToInt(origin.y) == edge.entry.z, info);
        c.Check("not at the decoy's entry, and not beside the target (about 5 cells out)",
            round != null && origin.y < Slot && Math.Abs((origin - new Vector2(FarTargetCell.x + 0.5f, FarTargetCell.z + 0.5f)).magnitude - 5f) <= 1.01f
            && !(Mathf.FloorToInt(origin.x) == decoy.entry.x && Mathf.FloorToInt(origin.y) == decoy.entry.z), info);
        round?.Destroy();

        // 3. Six cells back from the edge: CE's own shoot line is refused, and a round launched
        //    anyway (a burst kept alive without a line) is not remapped.
        int deniedBefore = (int)AccessTools.Field(Compat, "ceShotsDenied").GetValue(null);
        var beforeBack = CrossLevelFireShow.Projectiles(map);
        Reload(backShooter);
        bool backFired = CrossLevelFireShow.CastShot(backShooter.equipment.PrimaryEq.PrimaryVerb, wallFootTarget);
        bool backRound = CrossLevelFireShow.Projectiles(map).Any(t => !beforeBack.Contains(t));
        c.Check("6 cells back from the edge, CE's TryCastShot at the wall's foot is refused",
            !backFired && !backRound && (int)AccessTools.Field(Compat, "ceShotsDenied").GetValue(null) > deniedBefore,
            new { backFired, backRound });

        int unsolvedBefore = (int)AccessTools.Field(Compat, "ceLaunchUnsolved").GetValue(null);
        var backVerb = backShooter.equipment.PrimaryEq.PrimaryVerb;
        var projDef = (ThingDef)AccessTools.Property(backVerb.GetType(), "Projectile").GetValue(backVerb);
        var stray = (Thing)ThingMaker.MakeThing(projDef);
        GenSpawn.Spawn(stray, BackShooterCell, map);
        AccessTools.Field(ProjectileCE, "intendedTarget").SetValue(stray, new LocalTargetInfo(wallFootTarget));
        Vector2 from = new Vector2(BackShooterCell.x + 0.5f, BackShooterCell.z + 0.5f);
        Vector2 over = new Vector2(WallFootTargetCell.x + 0.5f, WallFootTargetCell.z + Slot + 0.5f);
        Vector2 d = over - from;
        float rotation = (-90f + Mathf.Rad2Deg * Mathf.Atan2(d.y, d.x)) % 360f;
        var launch = AccessTools.GetDeclaredMethods(ProjectileCE).First(m => m.Name == "Launch" && m.GetParameters().Length == 8);
        launch.Invoke(stray, new object[] { backShooter, from, 0.02f, rotation, 1.2f, projDef.projectile.speed, backShooter.equipment.Primary, -1f });
        Vector2 strayOrigin = (Vector2)AccessTools.Field(ProjectileCE, "origin").GetValue(stray);
        var exact = (MemberInfo)AccessTools.Property(ProjectileCE, "ExactPosition") ?? AccessTools.Field(ProjectileCE, "ExactPosition");
        Vector3 strayAt = exact is PropertyInfo prop ? (Vector3)prop.GetValue(stray) : (Vector3)((FieldInfo)exact).GetValue(stray);
        c.Check("an unsolved ProjectileCE is not remapped: it starts where it was launched, on the shooter's level",
            strayOrigin == from && strayOrigin.y >= Slot && strayAt.z >= Slot
            && (int)AccessTools.Field(Compat, "ceLaunchUnsolved").GetValue(null) == unsolvedBefore + 1,
            new { origin = strayOrigin.ToString("F2"), launched = from.ToString("F2"), exact = strayAt.ToString("F2") });
        stray.Destroy();

        // 4. Range from above is the 3D distance, through CE's own shoot-line method.
        c.Check("the pistol range targets fit the fixture", pistolNear != null && pistolFar != null,
            new { pistolRange, nearH, farH });
        if (pistolNear != null)
        {
            var pistolVerb = pistolShooter.equipment.PrimaryEq.PrimaryVerb;
            bool near = (bool)probe.Invoke(pistolVerb, new object[] { PistolShooterCell, new LocalTargetInfo(pistolNear), null });
            bool far = (bool)probe.Invoke(pistolVerb, new object[] { PistolShooterCell, new LocalTargetInfo(pistolFar), null });
            float farHorizontal = (pistolFar.Position + new IntVec3(0, 0, Slot) - PistolShooterCell).LengthHorizontal;
            float far3D = Mathf.Sqrt(farHorizontal * farHorizontal + 4f);
            var rangeInfo = new { pistolRange, nearH, farHorizontal, far3D };
            c.Check("from above, the CE pistol reaches a target whose 3D distance is in range", near, rangeInfo);
            c.Check("and not the next one out, which is beyond range in 3D", !far && far3D > pistolRange, rangeInfo);
            c.Check("the solver agrees with CE on that range",
                Solve(map, PistolShooterCell, pistolNear.Position, pistolRange).valid
                && !Solve(map, PistolShooterCell, pistolFar.Position, pistolRange).valid);
        }
    }

    private static void ShiftTargetPrefix(Verb __instance)
    {
        var run = interleave;
        if (run == null)
            return;
        interleave = null;
        interleaveRan = true;
        interleaveResult = run();
    }

    // 5. The same shots for the camera, through CE's real TryCastShot.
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
        Func<bool> edgeFire = () => { Reload(edgeShooter); return CrossLevelFireShow.CastShot(edgeShooter.equipment.PrimaryEq.PrimaryVerb, farTarget); };
        Func<bool> backFire = () => { Reload(backShooter); return CrossLevelFireShow.CastShot(backShooter.equipment.PrimaryEq.PrimaryVerb, wallFootTarget); };
        return new[]
        {
            new CrossLevelShot("ce-edge-upper", 1, new Vector3(58f, 0f, 84f), 16f, edgeFire, edgeMarks),
            new CrossLevelShot("ce-edge-lower", 0, new Vector3(58f, 0f, 18f), 12f, edgeFire, edgeMarks),
            new CrossLevelShot("ce-back-upper", 1, new Vector3(58f, 0f, 86f), 16f, backFire, backMarks),
            new CrossLevelShot("ce-back-lower", 0, new Vector3(58f, 0f, 20f), 12f, backFire, backMarks),
        };
    }

    private void ShotChecks(Context c)
    {
        var originField = AccessTools.Field(ProjectileCE, "origin");
        for (int i = 0; i < 2; i++)
        {
            var shot = shots[i];
            Vector2 origin = shot.Round != null ? (Vector2)originField.GetValue(shot.Round) : Vector2.zero;
            c.Check("CE cast " + shot.Name + ": the round started at the solved entry",
                shot.Fired && shot.Round != null && Mathf.FloorToInt(origin.x) == edgeSolution.entry.x
                && Mathf.FloorToInt(origin.y) == edgeSolution.entry.z,
                new { fired = shot.Fired, origin = origin.ToString("F2"), entry = edgeSolution.entry.ToString(), flight = shot.Flight.ToArray() });
        }
        for (int i = 2; i < 4; i++)
            c.Check("CE cast " + shots[i].Name + ": refused, no round", !shots[i].Fired && shots[i].Round == null,
                new { fired = shots[i].Fired });
    }

    public override void Assert(Context c) => c.Check("the CE cross-level checks ran", done);

    public override void AfterReload(Context c)
    {
        var edge = Solve(c.Map, EdgeShooterCell, FarTargetCell, 100f);
        c.Check("after reload the roof-edge shot still solves at the same entry",
            edge.valid && edge.entry == edgeSolution.entry, edge);
    }

    private static void SetLogCombat(bool on)
    {
        AccessTools.Field(AccessTools.TypeByName("AsAboveSoBelow.ABV2Debug"), "LogCombat")?.SetValue(null, on);
        var settings = AccessTools.Property(AccessTools.TypeByName("AsAboveSoBelow.ABMod"), "Settings")?.GetValue(null);
        if (settings != null)
            AccessTools.Field(settings.GetType(), "verboseLogging")?.SetValue(settings, on);
        CrossLevelFireShow.Daylight(on);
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
        AccessTools.Method(Shaft, "TrySolve").Invoke(null, args);
        var boxed = args[6];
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

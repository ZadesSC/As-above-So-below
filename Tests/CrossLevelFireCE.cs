using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Rwtf;
using UnityEngine;
using Verse;

// Cross-level fire under Combat Extended (cross-floor ballistics phase 2: CE rounds fly for
// real and move one band where their path crosses a floor over open air). Same two-level
// fixture as Tests/CrossLevelFire.cs; build it with Tests/WorkshopParity.cs and
// Tests/CrossLevelFireShow.cs. Every shot goes through CE (Verb_ShootCE.TryCastShot or
// ProjectileCE.Launch), touched by reflection only, so this file compiles without CE.
//
// Layout (band 0 below, band 1 above, Slot 64):
//   band 0: a roofed room spans x 52..75, z 22..41; open ground z 2..20 across x 2..125.
//   band 1: the room's roof surface spans z 86..105; open air z 66..85 across x 2..125.
//
// "Zeroed" shots run with CE's dispersion switched off for that one cast (random miss
// circle, lead, spread, sway and recoil), so where the round goes is decided by the
// ballistics alone.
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
    private static readonly IntVec3 ControlShooterCell = new IntVec3(66, 0, 2);
    private static readonly IntVec3 ControlTargetCell = new IntVec3(66, 0, 12);
    private static readonly IntVec3 BlockShooterCell = new IntVec3(62, 0, 86);
    private static readonly IntVec3 BlockTargetCell = new IntVec3(62, 0, 12);
    private static readonly IntVec3 BlockerCell = new IntVec3(62, 0, 14);
    private static readonly IntVec3 UpShooterCell = new IntVec3(60, 0, 12);
    private static readonly IntVec3 UpTargetCell = new IntVec3(60, 0, 86);
    private static readonly IntVec3 CeilingShooterCell = new IntVec3(72, 0, 32);
    private static readonly IntVec3 CeilingTargetCell = new IntVec3(72, 0, 100);
    private static readonly IntVec3 LongShooterCell = new IntVec3(74, 0, 86);
    private static readonly IntVec3 LongTargetCell = new IntVec3(120, 0, 10);
    private static readonly IntVec3 MortarCell = new IntVec3(73, 0, 104);
    private static readonly IntVec3 MortarAimCell = new IntVec3(30, 0, 10);

    private static Type Compat => AccessTools.TypeByName("AsAboveSoBelow.ABCECompat");
    private static Type Flight => AccessTools.TypeByName("AsAboveSoBelow.ABCEFlight");
    private static Type VerbCE => AccessTools.TypeByName("CombatExtended.Verb_LaunchProjectileCE");
    private static Type ProjectileCE => AccessTools.TypeByName("CombatExtended.ProjectileCE");

    private Pawn edgeShooter, farTarget, backShooter, wallFootTarget, decoyShooter, decoyTarget;
    private Pawn pistolShooter, pistolNear, pistolFar;
    private Pawn controlShooter, controlTarget, blockShooter, blockTarget, blocker;
    private Pawn upShooter, upTarget, ceilingShooter, ceilingTarget, longShooter, longTarget;
    private Pawn blockControlShooter, blockControlTarget, blockControlBlocker;
    private Thing mortar;
    private int nearH, farH;
    private float pistolRange;
    private bool done;
    private CrossLevelSol edgeSolution, decoySolution;
    private readonly CrossLevelFireRig rig = new CrossLevelFireRig();
    private readonly List<Func<Context, bool>> steps = new List<Func<Context, bool>>();
    private int stepIndex;
    private bool started;

    // The issue #11 interleave: run another shooter's shoot-line probe INSIDE a real
    // TryCastShot, after the cast has solved its shot and before the round is launched.
    private static Func<bool> interleave;
    private static bool interleaveRan;
    private static bool interleaveResult;

    public override string Id => "aasb.cross-level-fire-ce";
    public override string Intent => "Under Combat Extended, a round fired between levels flies from the real shooter on CE's own ballistics and moves one band where its path crosses a floor over open air";
    public override string ProgressionMode => "native-frames-v1";
    public override string EvidenceLevel => "direct-api";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2", "CETeam.CombatExtended" };
    public override string[] RequiredDefs => new[] { "AB2_LadderUp", "Gun_AssaultRifle", "Gun_Autopistol", "Turret_Mortar" };
    public override FixtureProvider Fixture => new WorkshopParityFixture();

    // ---------------------------------------------------------------- setup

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
        controlShooter = c.SpawnPawn("control-shooter", "Colonist", ControlShooterCell, Faction.OfPlayer);
        controlTarget = c.SpawnPawn("control-target", "Colonist", ControlTargetCell, Faction.OfPlayer);
        blockShooter = c.SpawnPawn("block-shooter", "Colonist", BlockShooterCell, Faction.OfPlayer);
        blockTarget = c.SpawnPawn("block-target", "Colonist", BlockTargetCell, Faction.OfPlayer);
        blocker = c.SpawnPawn("blocker", "Colonist", BlockerCell, Faction.OfPlayer);
        blockControlShooter = c.SpawnPawn("block-control-shooter", "Colonist", new IntVec3(70, 0, 2), Faction.OfPlayer);
        blockControlTarget = c.SpawnPawn("block-control-target", "Colonist", new IntVec3(70, 0, 12), Faction.OfPlayer);
        blockControlBlocker = c.SpawnPawn("block-control-blocker", "Colonist", new IntVec3(70, 0, 10), Faction.OfPlayer);
        upShooter = c.SpawnPawn("up-shooter", "Colonist", UpShooterCell, Faction.OfPlayer);
        upTarget = c.SpawnPawn("up-target", "Colonist", UpTargetCell, Faction.OfPlayer);
        ceilingShooter = c.SpawnPawn("ceiling-shooter", "Colonist", CeilingShooterCell, Faction.OfPlayer);
        ceilingTarget = c.SpawnPawn("ceiling-target", "Colonist", CeilingTargetCell, Faction.OfPlayer);
        longShooter = c.SpawnPawn("long-shooter", "Colonist", LongShooterCell, Faction.OfPlayer);
        longTarget = c.SpawnPawn("long-target", "Colonist", LongTargetCell, Faction.OfPlayer);
        foreach (var shooter in new[] { edgeShooter, backShooter, decoyShooter, controlShooter, blockShooter, blockControlShooter, upShooter, ceilingShooter, longShooter })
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

        var mortarDef = c.Def<ThingDef>("Turret_Mortar");
        mortar = GenSpawn.Spawn(ThingMaker.MakeThing(mortarDef, mortarDef.MadeFromStuff ? GenStuff.DefaultStuffFor(mortarDef) : null), MortarCell, c.Map, Rot4.North);
        mortar.SetFaction(Faction.OfPlayer);

        rig.Setup(c, p => Arm(c, p, "Gun_AssaultRifle"));
        Reload(rig.TurretVerb.EquipmentSource);
        Reload(MortarVerb?.EquipmentSource);

        foreach (var p in c.Map.mapPawns.AllPawnsSpawned.Where(p => p.drafter != null))
            p.drafter.Drafted = true;

        c.Check("every shooter is capable of violence",
            new[] { edgeShooter, backShooter, decoyShooter, pistolShooter, controlShooter, blockShooter, upShooter, ceilingShooter, longShooter }
                .All(p => !p.WorkTagIsDisabled(WorkTags.Violent)));
        c.Check("Combat Extended is loaded", VerbCE != null && ProjectileCE != null);
        c.Check("the rifle, pistol, turret and mortar use CE verbs",
            new[] { edgeShooter.equipment.PrimaryEq.PrimaryVerb, pistolShooter.equipment.PrimaryEq.PrimaryVerb, rig.TurretVerb, MortarVerb }
                .All(v => v != null && VerbCE.IsInstanceOfType(v)),
            new { rifle = edgeShooter.equipment.PrimaryEq.PrimaryVerb.GetType().FullName, mortar = MortarVerb?.GetType().FullName });
        c.Check("the edge shooter stands on the roof surface",
            c.Map.terrainGrid.TerrainAt(EdgeShooterCell).defName == "AB_RoofSurface");
        c.Check("the ceiling shooter stands under the room's roof",
            CeilingShooterCell.Roofed(c.Map) && c.Map.terrainGrid.TerrainAt(CeilingTargetCell).defName == "AB_RoofSurface");
        CeRecorder.Install();
    }

    private Verb MortarVerb => mortar == null ? null : (Verb)AccessTools.Property(mortar.GetType(), "AttackVerb").GetValue(mortar);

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

    // ---------------------------------------------------------------- firing helpers

    /// <summary>A real TryCastShot. Returns the new round (null if none was fired).</summary>
    private static Thing Cast(Map map, Verb verb, LocalTargetInfo target, bool zeroed)
    {
        Reload(verb.EquipmentSource);
        AccessTools.Field(VerbCE, "numShotsFired")?.SetValue(verb, 0);
        var before = CrossLevelFireShow.Projectiles(map);
        CeRecorder.ZeroDispersion = zeroed;
        try
        {
            CrossLevelFireShow.CastShot(verb, target);
        }
        finally
        {
            CeRecorder.ZeroDispersion = false;
        }
        var round = CrossLevelFireShow.Projectiles(map).FirstOrDefault(t => !before.Contains(t));
        if (round != null)
            CeRecorder.Track(round);
        return round;
    }

    /// <summary>
    /// ProjectileCE.Launch straight from the API, aimed by CE's own trajectory worker at the
    /// target's real height (one storey per band below or above), with no dispersion. Used
    /// where the mod refuses the cast (no line), to see what the round itself would do.
    /// </summary>
    private static Thing DirectLaunch(Map map, Pawn launcher, Pawn target)
    {
        var bands = Bands(map);
        int fromBand = BandOf(bands, launcher.Position);
        int toBand = BandOf(bands, target.Position);
        var verb = launcher.equipment.PrimaryEq.PrimaryVerb;
        var projDef = (ThingDef)AccessTools.Property(verb.GetType(), "Projectile").GetValue(verb);
        object props = projDef.projectile;
        object worker = AccessTools.Property(props.GetType(), "TrajectoryWorker").GetValue(props);
        Vector3 src = launcher.TrueCenter();
        Vector3 tgt = target.TrueCenter() + new Vector3(0f, 0f, (fromBand - toBand) * Slot);
        // CE's own heights: the verb's shot height, and the middle of the target's body (a
        // drafted CE pawn crouches, so a fixed height flies over it).
        float shotHeight = (float)AccessTools.Property(verb.GetType(), "ShotHeight").GetValue(verb);
        object vertical = Activator.CreateInstance(AccessTools.TypeByName("CombatExtended.CollisionVertical"), new object[] { target });
        float targetHeight = (float)AccessTools.Property(vertical.GetType(), "MiddleHeight").GetValue(vertical);
        var source = new Vector3(src.x, shotHeight, src.z);
        var aim = new Vector3(tgt.x, targetHeight + (toBand - fromBand) * 2f, tgt.z);
        var shotAngleMethod = AccessTools.Method(worker.GetType(), "ShotAngle");
        float angle = (float)shotAngleMethod.Invoke(worker, new object[] { props, source, aim, null });
        Vector2 d = new Vector2(aim.x - source.x, aim.z - source.z);
        float rotation = (-90f + Mathf.Rad2Deg * Mathf.Atan2(d.y, d.x)) % 360f;
        var round = (Thing)ThingMaker.MakeThing(projDef);
        GenSpawn.Spawn(round, launcher.Position, map);
        AccessTools.Field(ProjectileCE, "intendedTarget").SetValue(round, new LocalTargetInfo(target));
        var launch = AccessTools.GetDeclaredMethods(ProjectileCE).First(m => m.Name == "Launch" && m.GetParameters().Length == 8);
        launch.Invoke(round, new object[] { launcher, new Vector2(source.x, source.z), angle, rotation, shotHeight, projDef.projectile.speed, launcher.equipment.Primary, -1f });
        CeRecorder.Track(round);
        return round;
    }

    private static MapComponent Bands(Map map) => map.components.Single(AccessTools.TypeByName("AsAboveSoBelow.ABBandMap").IsInstanceOfType);

    private static int BandOf(MapComponent bands, IntVec3 c) => (int)AccessTools.Method(bands.GetType(), "BandOf").Invoke(bands, new object[] { c });

    /// <summary>Step: fire, then wait (native frames) for the round to land.</summary>
    private Func<Context, bool> Shot(string name, Func<Context, Thing> fire, Action<Context, string, Thing> check, int maxFrames = 400)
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
                    check(c, name, null);
                    return true;
                }
                return false;
            }
            if (round.Spawned && ++frames < maxFrames)
                return false;
            check(c, name, round);
            return true;
        };
    }

    // ---------------------------------------------------------------- the run

    public override bool AdvanceNative(Context c)
    {
        if (done)
            return true;
        if (!started)
        {
            started = true;
            // ⚠ CE opens a force-pausing dialog at startup; with it open the clock never
            // advances and every CE round hangs at its muzzle. Close it, as a player would.
            var closed = CrossLevelFireShow.CloseDialogs(always: true);
            c.Event("closed-dialogs", new { closed });
            c.Check("no force-pausing dialog is left open", !Find.WindowStack.Windows.Any(w => w.forcePause), new { closed });
            SetLogCombat(true);
            Checks(c);
            rig.SolverChecks(c, slack: false);
            BuildSteps(c);
            return false;
        }
        while (stepIndex < steps.Count)
        {
            if (!steps[stepIndex](c))
                return false;
            stepIndex++;
            if (finalSave)
            {
                // The save/reload step ends the exercise on the same frame its second round
                // is launched, so both rounds are in flight in the runner's checkpoint save.
                SetLogCombat(false);
                done = true;
                return true;
            }
        }
        SetLogCombat(false);
        done = true;
        return true;
    }

    private bool finalSave;

    private void Checks(Context c)
    {
        Map map = c.Map;
        c.Check("the mod armed its CE launch and flight seams",
            (bool)AccessTools.Field(Compat, "launchSeamFound").GetValue(null)
            && Flight != null && (bool)AccessTools.Property(Flight, "Armed").GetValue(null));
        edgeSolution = CrossLevelSol.Solve(map, EdgeShooterCell, FarTargetCell, 100f);
        decoySolution = CrossLevelSol.Solve(map, DecoyShooterCell, DecoyTargetCell, 100f);
        c.Check("legality: roof edge -> ground 10 cells out is solved through the open air", edgeSolution.valid, edgeSolution);
        c.Check("legality: the decoy shot has its own, different crossing", decoySolution.valid && decoySolution.opening != edgeSolution.opening, decoySolution);

        // 6 cells back from the edge: CE's own shoot line is refused.
        int deniedBefore = (int)AccessTools.Field(Compat, "ceShotsDenied").GetValue(null);
        bool backRound = Cast(map, backShooter.equipment.PrimaryEq.PrimaryVerb, wallFootTarget, false) != null;
        c.Check("legality: 6 cells back from the edge, CE's TryCastShot at the wall's foot is refused",
            !backRound && (int)AccessTools.Field(Compat, "ceShotsDenied").GetValue(null) > deniedBefore);

        // Range from above is the 3D distance, through CE's own shoot-line method.
        c.Check("the pistol range targets fit the fixture", pistolNear != null && pistolFar != null, new { pistolRange, nearH, farH });
        if (pistolNear != null)
        {
            var probe = AccessTools.GetDeclaredMethods(VerbCE).First(m => m.Name == "TryFindCEShootLineFromTo" && m.GetParameters().Length == 3);
            var pistolVerb = pistolShooter.equipment.PrimaryEq.PrimaryVerb;
            bool near = (bool)probe.Invoke(pistolVerb, new object[] { PistolShooterCell, new LocalTargetInfo(pistolNear), null });
            bool far = (bool)probe.Invoke(pistolVerb, new object[] { PistolShooterCell, new LocalTargetInfo(pistolFar), null });
            float farHorizontal = (pistolFar.Position + new IntVec3(0, 0, Slot) - PistolShooterCell).LengthHorizontal;
            float far3D = Mathf.Sqrt(farHorizontal * farHorizontal + 4f);
            var rangeInfo = new { pistolRange, nearH, farHorizontal, far3D };
            c.Check("range: from above, the CE pistol reaches a target whose 3D distance is in range", near, rangeInfo);
            c.Check("range: and not the next one out, which is beyond range in 3D", !far && far3D > pistolRange, rangeInfo);
        }
    }

    private void BuildSteps(Context c)
    {
        Map map = c.Map;

        // 1 + 2. Zeroed rounds down one floor, and the same-floor control. Every one must hit.
        for (int i = 0; i < 3; i++)
        {
            int n = i;
            steps.Add(Shot("down-" + n, cc => Cast(cc.Map, edgeShooter.equipment.PrimaryEq.PrimaryVerb, farTarget, true),
                (cc, name, round) => CheckHit(cc, name, round, farTarget, "a zeroed CE round fired down one floor hits the target", n == 0)));
        }
        for (int i = 0; i < 3; i++)
        {
            steps.Add(Shot("control-" + i, cc => Cast(cc.Map, controlShooter.equipment.PrimaryEq.PrimaryVerb, controlTarget, true),
                (cc, name, round) => CheckHit(cc, name, round, controlTarget, "control: a zeroed CE round on the same floor at 10 cells hits the target", false)));
        }

        // 3. No open air where the path meets the floor: it stops at the floor.
        steps.Add(Shot("floor", cc => DirectLaunch(cc.Map, backShooter, wallFootTarget), (cc, name, round) =>
        {
            var imp = CeRecorder.ImpactOf(round);
            int crossings = CeRecorder.Jumps(round);
            cc.Check("floor: a round whose path meets solid roof impacts there, on the shooter's floor, and never reaches the target",
                round != null && imp.recorded && imp.at.z >= Slot && crossings == 0 && imp.hit != wallFootTarget
                && Mathf.Abs(imp.at.x - 58.5f) < 1.5f && imp.at.z > 86f,
                new { impact = imp.at.ToString("F2"), hit = imp.hit?.LabelShort, crossings, samples = CeRecorder.Path(round) });
        }));

        // 4. Cover on the lower leg: a pawn in the way, a wall, sandbags below the path.
        Thing blockRound = null;
        // Both launched straight from CE's API with the same aim rule: a real cast refuses the
        // same-floor one, because CE will not fire through a friendly pawn on its own floor.
        steps.Add(Shot("blocker", cc => blockRound = DirectLaunch(cc.Map, blockShooter, blockTarget), (cc, name, round) => { }));
        steps.Add(Shot("blocker-control", cc => DirectLaunch(cc.Map, blockControlShooter, blockControlTarget), (cc, name, round) =>
        {
            var imp = CeRecorder.ImpactOf(blockRound);
            var ctl = CeRecorder.ImpactOf(round);
            cc.Event("blocker-outcome", new
            {
                crossFloor = imp.hit?.LabelShort, crossFloorAt = imp.at.ToString("F2"), crossFloorPath = CeRecorder.Path(blockRound),
                sameFloor = ctl.hit?.LabelShort, sameFloorAt = ctl.at.ToString("F2"), sameFloorPath = CeRecorder.Path(round)
            });
            // A pawn in the way stops the round exactly when the round's path passes the pawn's
            // cell below the top of its body - from the floor above as on the same floor.
            float crossHeight = HeightAt(blockRound, BlockerCell.z + 0.5f);
            float sameHeight = HeightAt(round, 10.5f);
            float crossTop = TopOf(blocker), sameTop = TopOf(blockControlBlocker);
            var detail = new { crossFloorHit = imp.hit?.LabelShort, crossHeight, crossTop, blocker = blocker.LabelShort, sameFloorHit = ctl.hit?.LabelShort, sameHeight, sameTop, sameFloorBlocker = blockControlBlocker.LabelShort };
            cc.Check("cover: on the same floor, a pawn in the path below the top of its body stops the round",
                round != null && (ctl.hit == blockControlBlocker) == (sameHeight < sameTop), detail);
            cc.Check("cover: from the floor above, a pawn on the lower leg stops the round exactly when the round passes it below the top of its body",
                blockRound != null && (imp.hit == blocker) == (crossHeight < crossTop), detail);
        }));
        steps.Add(Shot("wall", cc => DirectLaunch(cc.Map, rig.WallShooter, rig.WallTarget), (cc, name, round) =>
        {
            var imp = CeRecorder.ImpactOf(round);
            cc.Check("cover: a wall on the lower leg stops the round",
                round != null && imp.hit == rig.Wall && CeRecorder.Jumps(round) == 1,
                new { hit = imp.hit?.LabelShort ?? imp.hit?.def.defName, at = imp.at.ToString("F2"), samples = CeRecorder.Path(round) });
        }));
        steps.Add(Shot("sandbag", cc => Cast(cc.Map, rig.SandbagShooter.equipment.PrimaryEq.PrimaryVerb, rig.SandbagTarget, true), (cc, name, round) =>
        {
            var imp = CeRecorder.ImpactOf(round);
            var path = CeRecorder.Samples(round);
            // Height over the sandbags' cell, from the sampled path (lower band).
            float heightOverSandbags = path.Where(p => p.z < Slot).OrderBy(p => Mathf.Abs(p.z - (CrossLevelFireRig.SandbagCell.z + 0.5f))).Select(p => p.y).DefaultIfEmpty(-1f).First();
            cc.Check("cover: sandbags 0.55 high under a round passing at about 1.2 do not stop it; the target is hit",
                round != null && imp.hit == rig.SandbagTarget && rig.Sandbag.HitPoints == rig.Sandbag.MaxHitPoints,
                new { hit = imp.hit?.LabelShort ?? imp.hit?.def.defName, heightNearSandbags = heightOverSandbags, sandbagHp = rig.Sandbag.HitPoints, samples = CeRecorder.Path(round) });
        }));

        // 5. Firing up: through open air into the upper band; under a roof, into the ceiling.
        steps.Add(Shot("up", cc => Cast(cc.Map, upShooter.equipment.PrimaryEq.PrimaryVerb, upTarget, true), (cc, name, round) =>
        {
            var imp = CeRecorder.ImpactOf(round);
            var jumps = CeRecorder.JumpList(round);
            var through = CeRecorder.UpCrossingCell(round);
            cc.Check("up: a zeroed round fired up through open air moves up one band where its path meets the ceiling plane, and hits the target",
                round != null && imp.hit == upTarget && jumps.Count == 1 && Mathf.Abs(jumps[0] - Slot) < 4f
                && through.IsValid && cc.Map.terrainGrid.TerrainAt(through).defName == "AB_OpenAir",
                new { hit = imp.hit?.LabelShort, jumps, through = through.ToString(), samples = CeRecorder.Path(round) });
        }));
        steps.Add(Shot("ceiling", cc => DirectLaunch(cc.Map, ceilingShooter, ceilingTarget), (cc, name, round) =>
        {
            var imp = CeRecorder.ImpactOf(round);
            cc.Check("up: a round fired up under a solid ceiling stops at the ceiling, on its own floor",
                round != null && imp.recorded && imp.at.z < Slot && imp.at.y >= 1.5f && imp.hit != ceilingTarget && CeRecorder.Jumps(round) == 0,
                new { impact = imp.at.ToString("F2"), hit = imp.hit?.LabelShort, samples = CeRecorder.Path(round) });
        }));

        // 6. Issue #11 inside a real cast, and the 2x2 turret.
        steps.Add(Shot("interleave", cc => InterleavedCast(cc), (cc, name, round) =>
        {
            var path = CeRecorder.Samples(round);
            var cross = CeRecorder.CrossingCell(round);
            cc.Check("#11: the decoy's CE shoot-line probe ran inside the cast and succeeded", interleaveRan && interleaveResult);
            cc.Check("#11: the round starts at its own shooter, in the shooter's band, and crosses on its own line (not the decoy's)",
                round != null && path.Count > 0 && path[0].z >= Slot && Mathf.Abs(path[0].x - (EdgeShooterCell.x + 0.5f)) < 1f
                && cross.IsValid && Mathf.Abs(cross.x - EdgeShooterCell.x) <= 1 && Mathf.Abs(cross.x - DecoyShooterCell.x) > 5,
                new { start = path.Count > 0 ? path[0].ToString("F2") : "-", crossing = cross.ToString(), decoyOpening = decoySolution.opening.ToString(), samples = CeRecorder.Path(round) });
        }));
        steps.Add(Shot("turret", cc => Cast(cc.Map, rig.TurretVerb, rig.TurretTarget, true), (cc, name, round) =>
        {
            var path = CeRecorder.Samples(round);
            var imp = CeRecorder.ImpactOf(round);
            Vector3 center = rig.Turret.TrueCenter();
            cc.Check("turret: the 2x2 turret's round starts at the turret, in its own band (not remapped)",
                round != null && path.Count > 0 && path[0].z >= Slot && new Vector2(path[0].x - center.x, path[0].z - center.z).magnitude < 1.5f,
                new { start = path.Count > 0 ? path[0].ToString("F2") : "-", turret = center.ToString("F2") });
            var cross = CeRecorder.CrossingCell(round);
            cc.Check("turret: its zeroed round goes down through the one-cell hole and hits the target",
                cross == CrossLevelFireRig.TurretHole && imp.hit == rig.TurretTarget,
                new { crossing = cross.ToString(), hole = CrossLevelFireRig.TurretHole.ToString(), hit = imp.hit?.LabelShort ?? imp.hit?.def.defName, at = imp.at.ToString("F2"), samples = CeRecorder.Path(round) });
        }));

        // 7. A mortar shell keeps map coordinates and lands on the aimed level.
        steps.Add(Shot("mortar", cc => Cast(cc.Map, MortarVerb, new LocalTargetInfo(MortarAimCell), false), (cc, name, round) =>
        {
            var path = CeRecorder.Samples(round);
            var imp = CeRecorder.ImpactOf(round);
            Vector2 origin = round != null ? (Vector2)AccessTools.Field(ProjectileCE, "origin").GetValue(round) : Vector2.zero;
            float miss = imp.recorded ? new Vector2(imp.at.x - MortarAimCell.x - 0.5f, imp.at.z - MortarAimCell.z - 0.5f).magnitude : -1f;
            cc.Check("mortar: the CE shell starts on the aimed level at the mortar's own column (map coordinates) and lands there",
                round != null && origin.y < Slot && Mathf.Abs(origin.x - (MortarCell.x + 0.5f)) < 1.5f
                && imp.recorded && imp.at.z < Slot && miss < 20f && CeRecorder.Jumps(round) == 0,
                new { origin = origin.ToString("F2"), impact = imp.at.ToString("F2"), miss, flyOverhead = round?.def.projectile.flyOverhead });
        }, 1200));

        // Media: a long shot along the roof edge, the round followed frame by frame from the
        // upper level (the relay draws it through the open air once it has dropped).
        steps.Add(ShowStep(new CrossLevelShot("ce-flight-upper", 1, new Vector3(97f, 0f, 80f), 22f,
            () => DirectLaunch(map, longShooter, longTarget) != null,
            () => new object[]
            {
                "shooter (upper floor)", longShooter.DrawPos,
                "target seen from above", longTarget.DrawPos + new Vector3(0f, 0f, Slot),
            })));
        steps.Add(ShowStep(new CrossLevelShot("ce-edge-upper", 1, new Vector3(58f, 0f, 82f), 12f,
            () => Cast(map, edgeShooter.equipment.PrimaryEq.PrimaryVerb, farTarget, true) != null,
            () => new object[]
            {
                "shooter (upper floor)", edgeShooter.DrawPos,
                "line crosses the floor", edgeSolution.opening.ToVector3Shifted(),
                "target seen from above", farTarget.DrawPos + new Vector3(0f, 0f, Slot),
            })));

        // Checks that need the runs above.
        steps.Add(cc => { SummaryChecks(cc); return true; });

        // 8. Save/reload mid-flight: round A has crossed, round B has not, when the runner
        //    saves (this is the last step; see AdvanceNative).
        //    B and C are saved one tick into their flight, not on the tick they were launched:
        //    one run lost a round saved at FlightTicks 0, standing in its shooter's cell, on
        //    reload (not investigated; see the PR's known limits).
        Thing roundA = null, roundB = null, roundC = null;
        int waited = 0;
        steps.Add(cc =>
        {
            if (roundA == null)
            {
                roundA = DirectLaunch(cc.Map, longShooter, longTarget);
                return false;
            }
            if (roundB == null)
            {
                if (CeRecorder.Jumps(roundA) == 0 && roundA.Spawned && ++waited < 200)
                    return false;
                roundB = DirectLaunch(cc.Map, longShooter, longTarget);
                roundC = DirectLaunch(cc.Map, controlShooter, controlTarget);
                return false;
            }
            if (CeRecorder.Samples(roundB).Count < 2 && roundB.Spawned && ++waited < 400)
                return false;
            cc.Event("save-rounds", new { aCrossed = CeRecorder.Jumps(roundA), aSpawned = roundA.Spawned, a = CeRecorder.Path(roundA), bSpawned = roundB.Spawned, cSpawned = roundC.Spawned });
            // What ProjectileCE.ExposeData writes for the crossed round, and whether the
            // flight those saved values describe puts the round where it is.
            string xml = Scribe.saver.DebugOutputFor((IExposable)roundA);
            var saved = CeState.FromXml(xml, CeState.Of(roundA));
            cc.Check("save: the crossed round's saved fields describe its lower-band flight (origin, height and fuse moved; position on its own lerped path)",
                saved.exact.z < Slot && saved.origin.y < Slot && saved.shotHeight > 2f && saved.Consistent(out string savedWhy),
                new { savedWhy = saved.Consistent(out string w2) ? w2 : w2, state = saved.ToString(), xml = xml.Length > 4000 ? xml.Substring(0, 4000) : xml });
            cc.Check("save: round A has crossed and is still in flight, round B is in flight before crossing",
                roundA.Spawned && CeRecorder.Jumps(roundA) == 1 && roundB.Spawned && roundB.Position.z >= Slot);
            finalSave = true;
            CeRecorder.WatchVanish = true;
            return true;
        });
    }

    private Func<Context, bool> ShowStep(CrossLevelShot shot) => cc => shot.Advance(cc);

    private void CheckHit(Context c, string name, Thing round, Pawn target, string label, bool flightChecks)
    {
        var imp = CeRecorder.ImpactOf(round);
        c.Check(label + " (" + name + ")", round != null && imp.hit == target,
            new { hit = imp.hit?.LabelShort ?? imp.hit?.def.defName, at = imp.at.ToString("F2"), crossings = CeRecorder.Jumps(round), samples = CeRecorder.Path(round) });
        if (!flightChecks || round == null)
            return;
        // 2. The flight itself, sampled every tick.
        var path = CeRecorder.Samples(round);
        var jumps = CeRecorder.JumpList(round);
        var cross = CeRecorder.CrossingCell(round);
        Vector3 start = path[0];
        bool startsAtShooter = start.z >= Slot && new Vector2(start.x - (EdgeShooterCell.x + 0.5f), start.z - (EdgeShooterCell.z + 0.5f)).magnitude < 1f;
        bool upperUntilJump = true;
        int jumpAt = -1;
        for (int i = 1; i < path.Count; i++)
        {
            if (path[i].z < Slot && path[i - 1].z >= Slot) { jumpAt = i; break; }
        }
        for (int i = 0; i < (jumpAt < 0 ? path.Count : jumpAt); i++)
            upperUntilJump &= path[i].z >= Slot;
        // Path length band-locally, with the lower band's heights one storey down.
        float length = 0f;
        Vector3 Local(Vector3 p) => p.z < Slot ? new Vector3(p.x, p.y - 2f, p.z + Slot) : p;
        for (int i = 1; i < path.Count; i++)
            length += (Local(path[i]) - Local(path[i - 1])).magnitude;
        Vector3 end = Local(imp.recorded ? imp.at : path[path.Count - 1]);
        length += (end - Local(path[path.Count - 1])).magnitude;
        float direct = (end - Local(start)).magnitude;
        bool openAtCrossing = cross.IsValid && c.Map.terrainGrid.TerrainAt(cross).defName == "AB_OpenAir";
        c.Check("flight: starts at the real shooter, flies in the shooter's band, moves down exactly one Slot where its own path meets the floor over open air, then reaches the target",
            startsAtShooter && upperUntilJump && jumps.Count == 1 && Mathf.Abs(jumps[0] + Slot) < 4f && openAtCrossing
            && cross.x == EdgeShooterCell.x && cross.z < EdgeShooterCell.z && cross.z > FarTargetCell.z + Slot,
            new { start = start.ToString("F2"), jumps, crossing = cross.ToString(), solverOpening = edgeSolution.opening.ToString(), samples = CeRecorder.Path(round) });
        c.Check("flight: the path is about as long as the straight 3D line from muzzle to impact",
            Mathf.Abs(length - direct) < 0.5f && direct > 9f && direct < 12f,
            new { length, direct });
    }

    /// <summary>The round's height (in its own band at that point) where it passed z, from the
    /// tick samples; lower-band samples are compared at their own z.</summary>
    private static float HeightAt(Thing round, float z)
    {
        var l = CeRecorder.Samples(round).Where(p => p.z < Slot).ToList();
        for (int i = 1; i < l.Count; i++)
        {
            if ((l[i - 1].z - z) * (l[i].z - z) <= 0f && l[i - 1].z != l[i].z)
                return Mathf.Lerp(l[i - 1].y, l[i].y, (z - l[i - 1].z) / (l[i].z - l[i - 1].z));
        }
        var imp = CeRecorder.ImpactOf(round);
        if (l.Count > 0 && imp.recorded && (l[l.Count - 1].z - z) * (imp.at.z - z) <= 0f && l[l.Count - 1].z != imp.at.z)
            return Mathf.Lerp(l[l.Count - 1].y, imp.at.y, (z - l[l.Count - 1].z) / (imp.at.z - l[l.Count - 1].z));
        // Stopped within a cell short of z (it struck the body's front): its height there.
        if (imp.recorded && Mathf.Abs(imp.at.z - z) < 1f)
            return imp.at.y;
        return -1f;
    }

    private static float TopOf(Pawn pawn)
    {
        object vertical = Activator.CreateInstance(AccessTools.TypeByName("CombatExtended.CollisionVertical"), new object[] { pawn });
        return (float)AccessTools.Property(vertical.GetType(), "Max").GetValue(vertical);
    }

    private Thing InterleavedCast(Context c)
    {
        var harmony = new Harmony("aasb.test.cross-level-fire-ce");
        var shiftTarget = AccessTools.GetDeclaredMethods(VerbCE).FirstOrDefault(m => m.Name == "ShiftTarget" && m.GetParameters().Length == 5);
        harmony.Patch(shiftTarget, prefix: new HarmonyMethod(typeof(CrossLevelFireCEScenario), nameof(ShiftTargetPrefix)));
        var decoyVerb = decoyShooter.equipment.PrimaryEq.PrimaryVerb;
        var probe = AccessTools.GetDeclaredMethods(VerbCE).First(m => m.Name == "TryFindCEShootLineFromTo" && m.GetParameters().Length == 3);
        interleave = () => (bool)probe.Invoke(decoyVerb, new object[] { decoyShooter.Position, new LocalTargetInfo(decoyTarget), null });
        interleaveRan = false;
        try
        {
            return Cast(c.Map, edgeShooter.equipment.PrimaryEq.PrimaryVerb, farTarget, true);
        }
        finally
        {
            interleave = null;
            harmony.Unpatch(shiftTarget, HarmonyPatchType.Prefix, harmony.Id);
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

    private void SummaryChecks(Context c)
    {
        var flight = Flight;
        c.Event("flight-counters", new
        {
            down = AccessTools.Field(flight, "crossedDown").GetValue(null),
            up = AccessTools.Field(flight, "crossedUp").GetValue(null),
            ceiling = AccessTools.Field(flight, "ceilingHits").GetValue(null),
            launched = AccessTools.Field(flight, "launched").GetValue(null),
            report = (string)AccessTools.Method(Compat, "CounterReport").Invoke(null, null)
        });
    }

    public override void Assert(Context c) => c.Check("the CE cross-level checks ran", done && finalSave);

    // ---------------------------------------------------------------- after reload

    public override void AfterReload(Context c)
    {
        var edge = CrossLevelSol.Solve(c.Map, EdgeShooterCell, FarTargetCell, 100f);
        c.Check("after reload the roof-edge shot still solves at the same crossing",
            edge.valid && edge.opening == edgeSolution.opening, edge);

        // 8. The two rounds saved mid-flight.
        var rounds = c.Map.listerThings.AllThings.Where(t => ProjectileCE.IsInstanceOfType(t) && t.Spawned).ToList();
        c.Event("vanished-rounds", new { CeRecorder.Vanished });
        c.Event("reloaded-rounds", new
        {
            tick = Find.TickManager.TicksGame,
            ce = rounds.Select(r => r.ThingID + "@" + r.Position).ToArray(),
            anyProjectile = c.Map.listerThings.AllThings.Where(t => t.def.projectile != null).Select(t => t.ThingID + "@" + t.Position + " spawned=" + t.Spawned).ToArray()
        });
        var control = rounds.Where(r => r.Position.x >= 64 && r.Position.x <= 68 && r.Position.z < 22).ToList();
        rounds = rounds.Except(control).ToList();
        c.Check("save: the same-floor control round survives the reload too (CE drops every round in flight on reload unless the mod rebuilds its Destination)",
            control.Count == 1, new { control = control.Select(r => r.Position.ToString()).ToArray() });
        var lower = rounds.Where(r => r.Position.z < Slot).ToList();
        var upper = rounds.Where(r => r.Position.z >= Slot).ToList();
        c.Check("save: both rounds survive the reload, one already in the lower band, one still in the upper",
            lower.Count == 1 && upper.Count == 1, new { rounds = rounds.Select(r => r.Position.ToString()).ToArray() });
        if (lower.Count != 1 || upper.Count != 1)
            return;
        foreach (var r in new[] { lower[0], upper[0] })
        {
            var s = CeState.Of(r);
            c.Check("save: the " + (r == lower[0] ? "crossed" : "uncrossed") + " round's reloaded flight state is self-consistent",
                s.Consistent(out string why), new { why, state = s.ToString() });
        }
        foreach (var r in new[] { lower[0], upper[0] })
        {
            bool crossed = r == lower[0];
            CeRecorder.Track(r);
            var tick = AccessTools.Method(r.GetType(), "Tick");
            for (int i = 0; i < 400 && r.Spawned; i++)
                tick.Invoke(r, null);
            var imp = CeRecorder.ImpactOf(r);
            int jumps = CeRecorder.Jumps(r);
            // It reaches the target's cell in the lower band (hits the target, or passes over
            // it if an earlier round has already put the target down).
            var reach = CeRecorder.Samples(r).Concat(imp.recorded ? new[] { imp.at } : new Vector3[0])
                .Where(p => p.z < Slot).Select(p => new Vector2(p.x - (LongTargetCell.x + 0.5f), p.z - (LongTargetCell.z + 0.5f)).magnitude)
                .DefaultIfEmpty(99f).Min();
            c.Check("save: the " + (crossed ? "crossed" : "uncrossed") + " round flies on after the reload"
                + (crossed ? " without crossing again" : ", crosses once") + " and reaches the target in the lower band",
                !r.Spawned && reach < 1.5f && jumps == (crossed ? 0 : 1),
                new { impact = imp.at.ToString("F2"), hit = imp.hit?.LabelShort, reach, jumps, samples = CeRecorder.Path(r) });
        }
    }

    private static void SetLogCombat(bool on)
    {
        AccessTools.Field(AccessTools.TypeByName("AsAboveSoBelow.ABV2Debug"), "LogCombat")?.SetValue(null, on);
        var settings = AccessTools.Property(AccessTools.TypeByName("AsAboveSoBelow.ABMod"), "Settings")?.GetValue(null);
        if (settings != null)
            AccessTools.Field(settings.GetType(), "verboseLogging")?.SetValue(settings, on);
        CrossLevelFireShow.Daylight(on);
    }
}

/// <summary>A ProjectileCE's saved flight fields, and whether the lerped trajectory they
/// describe puts the round where its exact position says it is.</summary>
public struct CeState
{
    public Vector3 exact;
    public Vector2 origin, destination;
    public float shotHeight, shotSpeed, shotAngle, gravity, starting;
    public int flightTicks, ticksToImpact;
    public bool lerped;

    public static CeState Of(Thing r)
    {
        Type t = r.GetType();
        object F(string n) => AccessTools.Field(t, n).GetValue(r);
        object worker = AccessTools.Property(t, "TrajectoryWorker").GetValue(r);
        return new CeState
        {
            exact = (Vector3)F("exactPosition"),
            origin = (Vector2)F("origin"),
            destination = (Vector2)F("Destination"),
            shotHeight = (float)F("shotHeight"),
            shotSpeed = (float)F("shotSpeed"),
            shotAngle = (float)F("shotAngle"),
            gravity = (float)F("GravityPerWidth"),
            starting = (float)F("startingTicksToImpact"),
            flightTicks = (int)F("FlightTicks"),
            ticksToImpact = (int)F("intTicksToImpact"),
            lerped = worker.GetType().Name == "LerpedTrajectoryWorker"
        };
    }

    /// <summary>The flight fields as ProjectileCE.ExposeData wrote them. Fields it leaves out
    /// because they equal their defaults are filled the way its loader fills them: OriginIV3
    /// from origin, Destination from CE's own range formula at the saved shotHeight.</summary>
    public static CeState FromXml(string xml, CeState live)
    {
        var doc = new System.Xml.XmlDocument();
        doc.LoadXml("<root>" + xml + "</root>");
        string V(string n) => doc.SelectSingleNode("//" + n)?.InnerText;
        float Fl(string n, float d) => V(n) == null ? d : float.Parse(V(n), System.Globalization.CultureInfo.InvariantCulture);
        int In(string n, int d) => V(n) == null ? d : int.Parse(V(n), System.Globalization.CultureInfo.InvariantCulture);
        var s = live;
        s.origin = V("origin") == null ? live.origin : ParseHelper.FromString<Vector2>(V("origin"));
        s.exact = V("exactPosition") == null ? live.exact : ParseHelper.FromString<Vector3>(V("exactPosition"));
        s.shotHeight = Fl("shotHeight", 0f);
        s.shotSpeed = Fl("shotSpeed", 0f);
        s.shotAngle = Fl("shotAngle", 0f);
        s.starting = Fl("startingTicksToImpact", 0f);
        s.flightTicks = In("flightTicks", 0);
        s.ticksToImpact = In("ticksToImpact", 0);
        if (V("destination") != null)
            s.destination = ParseHelper.FromString<Vector2>(V("destination"));
        else
        {
            float v = s.shotSpeed, a = s.shotAngle, g = s.gravity, h = s.shotHeight;
            float range = h < 0.001f
                ? v * v / g * Mathf.Sin(2f * a)
                : v * Mathf.Cos(a) / g * (v * Mathf.Sin(a) + Mathf.Sqrt(Mathf.Pow(v * Mathf.Sin(a), 2f) + 2f * g * h));
            float rot = Fl("shotRotation", 0f);
            s.destination = s.origin + Vector2.up.RotatedBy(rot) * range;
        }
        return s;
    }

    public bool Consistent(out string why)
    {
        why = "";
        if (!lerped)
        {
            why = "not lerped";
            return true;
        }
        Vector2 xz = Vector2.LerpUnclamped(origin, destination, flightTicks / starting);
        float s = flightTicks / 60f;
        float y = (float)Math.Round(shotHeight + shotSpeed * Mathf.Sin(shotAngle) * s - gravity * s * s / 2f, 3);
        bool sameBand = (origin.y < 64f) == (exact.z < 64f) && (destination.y < 64f) == (exact.z < 64f);
        why = "lerp " + xz.ToString("F2") + " h " + y.ToString("F3") + " vs exact " + exact.ToString("F2") + " sameBand " + sameBand;
        return sameBand && Mathf.Abs(xz.x - exact.x) < 0.05f && Mathf.Abs(xz.y - exact.z) < 0.05f
            && Mathf.Abs(y - exact.y) < 0.05f && ticksToImpact > 0;
    }

    public override string ToString() => "exact=" + exact.ToString("F2") + " origin=" + origin.ToString("F2") + " dest=" + destination.ToString("F2")
        + " shotHeight=" + shotHeight + " flightTicks=" + flightTicks + " starting=" + starting + " ticksToImpact=" + ticksToImpact;
}

/// <summary>
/// Test-side instruments on ProjectileCE: every tracked round's exact position after each
/// tick (after the mod's crossing), what its Impact hit and where, and a switch that turns
/// CE's dispersion off for one cast.
/// </summary>
public static class CeRecorder
{
    public static bool ZeroDispersion;
    private static bool installed;
    private static readonly Dictionary<Thing, List<Vector3>> samples = new Dictionary<Thing, List<Vector3>>();
    private static readonly Dictionary<Thing, Impact> impacts = new Dictionary<Thing, Impact>();
    private static PropertyInfo pExact;

    public struct Impact
    {
        public bool recorded;
        public Thing hit;
        public Vector3 at;
    }

    public static void Install()
    {
        if (installed)
            return;
        installed = true;
        var harmony = new Harmony("aasb.test.ce-recorder");
        Type p = AccessTools.TypeByName("CombatExtended.ProjectileCE");
        pExact = AccessTools.Property(p, "ExactPosition");
        harmony.Patch(AccessTools.DeclaredMethod(p, "Tick", Type.EmptyTypes),
            postfix: new HarmonyMethod(typeof(CeRecorder), nameof(TickPostfix)) { priority = Priority.Last });
        harmony.Patch(AccessTools.DeclaredMethod(p, "Impact", new[] { typeof(Thing) }),
            prefix: new HarmonyMethod(typeof(CeRecorder), nameof(ImpactPrefix)) { priority = Priority.First });
        Type report = AccessTools.TypeByName("CombatExtended.ShiftVecReport");
        foreach (var name in new[] { "GetRandCircularVec", "GetRandLeadVec", "GetRandSpreadVec" })
            harmony.Patch(AccessTools.DeclaredMethod(report, name), prefix: new HarmonyMethod(typeof(CeRecorder), nameof(ZeroVec)));
        harmony.Patch(AccessTools.DeclaredMethod(report, "GetRandDist"), prefix: new HarmonyMethod(typeof(CeRecorder), nameof(ExactDist)));
        harmony.Patch(AccessTools.Method(typeof(Thing), nameof(Thing.DeSpawn)), prefix: new HarmonyMethod(typeof(CeRecorder), nameof(DespawnPrefix)));
        Type verb = AccessTools.TypeByName("CombatExtended.Verb_LaunchProjectileCE");
        foreach (var name in new[] { "GetSwayVec", "GetRecoilVec" })
            harmony.Patch(AccessTools.DeclaredMethod(verb, name), prefix: new HarmonyMethod(typeof(CeRecorder), nameof(Skip)));
    }

    private static bool ZeroVec(ref Vector2 __result)
    {
        if (!ZeroDispersion)
            return true;
        __result = Vector2.zero;
        return false;
    }

    private static bool ExactDist(object __instance, ref float __result)
    {
        if (!ZeroDispersion)
            return true;
        __result = (float)AccessTools.Field(__instance.GetType(), "shotDist").GetValue(__instance);
        return false;
    }

    private static bool Skip() => !ZeroDispersion;

    /// <summary>Where every ProjectileCE that left the map without an Impact went (stack),
    /// for diagnosing rounds that vanish.</summary>
    public static readonly List<string> Vanished = new List<string>();

    public static bool WatchVanish;

    private static void DespawnPrefix(Thing __instance)
    {
        if (WatchVanish && __instance != null && __instance.GetType().FullName.StartsWith("CombatExtended.") && __instance.def.projectile != null
            && !impacts.ContainsKey(__instance) && Vanished.Count < 20)
            Vanished.Add(__instance.ThingID + "@" + __instance.Position + " tick " + Find.TickManager.TicksGame + ": " + Environment.StackTrace);
    }

    public static void Track(Thing round)
    {
        if (round == null)
            return;
        samples[round] = new List<Vector3> { (Vector3)pExact.GetValue(round) };
    }

    private static void TickPostfix(Thing __instance)
    {
        if (samples.TryGetValue(__instance, out var list) && !__instance.Destroyed)
            list.Add((Vector3)pExact.GetValue(__instance));
    }

    private static void ImpactPrefix(Thing __instance, Thing hitThing)
    {
        if (samples.ContainsKey(__instance) && !impacts.ContainsKey(__instance))
            impacts[__instance] = new Impact { recorded = true, hit = hitThing, at = (Vector3)pExact.GetValue(__instance) };
    }

    public static List<Vector3> Samples(Thing round) =>
        round != null && samples.TryGetValue(round, out var l) ? l : new List<Vector3>();

    public static Impact ImpactOf(Thing round) =>
        round != null && impacts.TryGetValue(round, out var i) ? i : default(Impact);

    /// <summary>The z jumps of more than half a Slot between consecutive samples (one Slot
    /// plus whatever the round travelled that tick).</summary>
    public static List<float> JumpList(Thing round)
    {
        var l = Samples(round);
        var jumps = new List<float>();
        for (int i = 1; i < l.Count; i++)
        {
            float dz = l[i].z - l[i - 1].z;
            if (Mathf.Abs(dz) > 32f)
                jumps.Add(dz);
        }
        return jumps;
    }

    public static int Jumps(Thing round) => JumpList(round).Count;

    /// <summary>The upper-band cell where a round's path met the floor plane on its way
    /// down: between the last upper-band sample and the first lower-band one (seen from the
    /// upper band: one Slot north and one storey higher), at height 0. Invalid if it never
    /// went down.</summary>
    public static IntVec3 CrossingCell(Thing round)
    {
        var l = Samples(round);
        for (int i = 1; i < l.Count; i++)
        {
            if (l[i - 1].z >= 64f && l[i].z < 64f)
            {
                Vector3 a = l[i - 1];
                Vector3 b = new Vector3(l[i].x, l[i].y - 2f, l[i].z + 64f);
                Vector3 p = a.y > b.y ? Vector3.Lerp(a, b, a.y / (a.y - b.y)) : b;
                return new IntVec3(Mathf.FloorToInt(p.x), 0, Mathf.FloorToInt(p.z));
            }
        }
        return IntVec3.Invalid;
    }

    /// <summary>The lower-band cell where a round's path met the ceiling plane on its way
    /// up, translated into the upper band (the open cell it went through). Invalid if none.</summary>
    public static IntVec3 UpCrossingCell(Thing round)
    {
        var l = Samples(round);
        for (int i = 1; i < l.Count; i++)
        {
            if (l[i - 1].z < 64f && l[i].z >= 64f)
            {
                Vector3 a = l[i - 1];
                Vector3 b = new Vector3(l[i].x, l[i].y + 2f, l[i].z - 64f);
                Vector3 p = b.y > a.y ? Vector3.Lerp(a, b, (2f - a.y) / (b.y - a.y)) : b;
                return new IntVec3(Mathf.FloorToInt(p.x), 0, Mathf.FloorToInt(p.z) + 64);
            }
        }
        return IntVec3.Invalid;
    }

    public static string[] Path(Thing round) => Samples(round).Select(p => p.ToString("F2")).ToArray();
}

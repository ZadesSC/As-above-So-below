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
    // Issue #202: rifles whose verb needs no line of sight (as Local's Javelin). Targeting
    // ignores floors; the round still flies from the shooter.
    private static readonly IntVec3 IndirectFloorShooterCell = new IntVec3(53, 0, 102);
    private static readonly IntVec3 IndirectFloorTargetCell = new IntVec3(53, 0, 16);
    private static readonly IntVec3 IndirectEdgeShooterCell = new IntVec3(71, 0, 86);
    private static readonly IntVec3 IndirectEdgeTargetCell = new IntVec3(71, 0, 8);
    private static readonly IntVec3 IndirectUpShooterCell = new IntVec3(56, 0, 24);
    private static readonly IntVec3 IndirectUpTargetCell = new IntVec3(56, 0, 104);

    private static Type Compat => AccessTools.TypeByName("AsAboveSoBelow.ABCECompat");
    private static Type Flight => AccessTools.TypeByName("AsAboveSoBelow.ABCEFlight");
    private static Type VerbCE => AccessTools.TypeByName("CombatExtended.Verb_LaunchProjectileCE");
    private static Type ProjectileCE => AccessTools.TypeByName("CombatExtended.ProjectileCE");

    private Pawn edgeShooter, farTarget, backShooter, wallFootTarget, decoyShooter, decoyTarget;
    private Pawn pistolShooter, pistolNear, pistolFar;
    private Pawn controlShooter, controlTarget, blockShooter, blockTarget, blocker;
    private Pawn upShooter, upTarget, ceilingShooter, ceilingTarget, longShooter, longTarget;
    private Pawn blockControlShooter, blockControlTarget, blockControlBlocker;
    private Pawn refuseShooter, refuseTarget, acceptShooter, acceptTarget, upTarget2, upTarget3, interleaveTarget;
    private readonly List<Pawn> agreeTargets = new List<Pawn>();
    private Thing mortar;
    private Pawn stanceShooter, stanceTarget, ringProbe, homingShooter, homingTarget;
    private Pawn indirectFloorShooter, indirectFloorTarget, indirectEdgeShooter, indirectEdgeTarget, indirectUpShooter, indirectUpTarget;
    private readonly Pawn[] lipTargets = new Pawn[4];
    private const int StanceX = 55, RingX = 63;
    private static readonly IntVec3 RingProbePark = new IntVec3(100, 0, 20);
    private static readonly int[] LipColumns = { 22, 24, 26, 28 };
    private static readonly int[] LipShooterZ = { 1, 2, 3, 4 };
    private static readonly int[] LipTargetZ = { 82, 82, 81, 81 };

    private static bool IsCrouching(Pawn p) => (bool)AccessTools.Method(AccessTools.TypeByName("CombatExtended.CE_Utility"), "IsCrouching").Invoke(null, new object[] { p });

    private static float ShotHeightOf(Verb verb) => (float)AccessTools.Property(VerbCE, "ShotHeight").GetValue(verb);

    /// <summary>Move a pawn to a cell, standing (a non-crouch wait) or drafted (crouched).</summary>
    private static void Teleport(Pawn p, IntVec3 cell, bool drafted)
    {
        Map map = p.MapHeld ?? Find.CurrentMap;
        if (p.Spawned)
        {
            map = p.Map;
            p.DeSpawn();
        }
        GenSpawn.Spawn(p, cell, map);
        p.drafter.Drafted = drafted;
        p.jobs.StartJob(JobMaker.MakeJob(drafted ? JobDefOf.Wait_Combat : JobDefOf.Wait, 60000), Verse.AI.JobCondition.InterruptForced);
    }

    /// <summary>Give a weapon CE's homing weapon trait (as Odyssey's Vector Compensator has
    /// under CE): a CustomWeaponTraitDef with homingAcceleration, on a CompUniqueWeapon.</summary>
    private static void GiveHomingTrait(ThingWithComps weapon)
    {
        var traitType = AccessTools.TypeByName("CombatExtended.CustomWeaponTraitDef");
        var trait = (Def)Activator.CreateInstance(traitType);
        trait.defName = "AB_TestHomingTrait";
        trait.label = "test homing";
        AccessTools.Field(traitType, "homingAcceleration").SetValue(trait, 0.15f);
        var comp = new CompUniqueWeapon { parent = weapon, props = new CompProperties_UniqueWeapon() };
        ((List<WeaponTraitDef>)AccessTools.Field(typeof(CompUniqueWeapon), "traits").GetValue(comp)).Add((WeaponTraitDef)trait);
        ((List<ThingComp>)AccessTools.Field(typeof(ThingWithComps), "comps").GetValue(weapon)).Add(comp);
    }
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
    private Harmony interleaveObserver;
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
        // Suppressing wildlife stops new spawns, but animals from map generation can intercept test shots.
        var wildlife = c.Map.mapPawns.AllPawnsSpawned.Where(p => p.Faction == null && p.RaceProps.Animal).ToList();
        foreach (var animal in wildlife)
            animal.Destroy(DestroyMode.Vanish);
        c.Event("ce-range-cleared", new { wildlife = wildlife.Count });

        // Band 0: open ground up to the room's south wall line (z 21), which generation can
        // leave as rock at some columns.
        foreach (var cell in new CellRect(2, 2, 124, 20))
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
        // Band 1: open air south of the roof, plus the two rows beside the roof (outside
        // x 52..75), where generated rock would block sight along the long diagonal shots.
        var openRect = new CellRect(2, 64 + 2, 124, 20).Cells
            .Concat(new CellRect(2, 86, 124, 2).Cells.Where(cc => cc.x < 52 || cc.x > 75));
        foreach (var cell in openRect)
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

        edgeShooter = CrossLevelFireShow.SpawnClean(c, "edge-shooter", EdgeShooterCell);
        farTarget = CrossLevelFireShow.SpawnClean(c, "far-target", FarTargetCell);
        backShooter = CrossLevelFireShow.SpawnClean(c, "back-shooter", BackShooterCell);
        wallFootTarget = CrossLevelFireShow.SpawnClean(c, "wall-foot-target", WallFootTargetCell);
        decoyShooter = CrossLevelFireShow.SpawnClean(c, "decoy-shooter", DecoyShooterCell);
        decoyTarget = CrossLevelFireShow.SpawnClean(c, "decoy-target", DecoyTargetCell);
        pistolShooter = CrossLevelFireShow.SpawnClean(c, "pistol-shooter", PistolShooterCell);
        controlShooter = CrossLevelFireShow.SpawnClean(c, "control-shooter", ControlShooterCell);
        controlTarget = CrossLevelFireShow.SpawnClean(c, "control-target", ControlTargetCell);
        blockShooter = CrossLevelFireShow.SpawnClean(c, "block-shooter", BlockShooterCell);
        blockTarget = CrossLevelFireShow.SpawnClean(c, "block-target", BlockTargetCell);
        blocker = CrossLevelFireShow.SpawnClean(c, "blocker", BlockerCell);
        blockControlShooter = CrossLevelFireShow.SpawnClean(c, "block-control-shooter", new IntVec3(70, 0, 2));
        blockControlTarget = CrossLevelFireShow.SpawnClean(c, "block-control-target", new IntVec3(70, 0, 12));
        blockControlBlocker = CrossLevelFireShow.SpawnClean(c, "block-control-blocker", new IntVec3(70, 0, 10));
        refuseShooter = CrossLevelFireShow.SpawnClean(c, "refuse-shooter", new IntVec3(63, 0, 89));
        refuseTarget = CrossLevelFireShow.SpawnClean(c, "refuse-target", new IntVec3(63, 0, 15));
        acceptShooter = CrossLevelFireShow.SpawnClean(c, "accept-shooter", new IntVec3(61, 0, 86));
        acceptTarget = CrossLevelFireShow.SpawnClean(c, "accept-target", new IntVec3(61, 0, 12));
        upTarget2 = CrossLevelFireShow.SpawnClean(c, "up-target-2", new IntVec3(65, 0, 86));
        upTarget3 = CrossLevelFireShow.SpawnClean(c, "up-target-3", new IntVec3(69, 0, 86));
        // Its own target: the far target has taken three rounds by then and may be dead.
        interleaveTarget = CrossLevelFireShow.SpawnClean(c, "interleave-target", new IntVec3(57, 0, 12));
        foreach (var at in new[] { new IntVec3(74, 0, 12), new IntVec3(84, 0, 10), new IntVec3(96, 0, 10), new IntVec3(108, 0, 10) })
            agreeTargets.Add(CrossLevelFireShow.SpawnClean(c, "agree-target-" + at.x, at));
        upShooter = CrossLevelFireShow.SpawnClean(c, "up-shooter", UpShooterCell);
        upTarget = CrossLevelFireShow.SpawnClean(c, "up-target", UpTargetCell);
        ceilingShooter = CrossLevelFireShow.SpawnClean(c, "ceiling-shooter", CeilingShooterCell);
        ceilingTarget = CrossLevelFireShow.SpawnClean(c, "ceiling-target", CeilingTargetCell);
        longShooter = CrossLevelFireShow.SpawnClean(c, "long-shooter", LongShooterCell);
        longTarget = CrossLevelFireShow.SpawnClean(c, "long-target", LongTargetCell);
        stanceShooter = CrossLevelFireShow.SpawnClean(c, "stance-shooter", new IntVec3(StanceX, 0, 86));
        stanceTarget = CrossLevelFireShow.SpawnClean(c, "stance-target", new IntVec3(StanceX, 0, 4));
        ringProbe = CrossLevelFireShow.SpawnClean(c, "ring-probe", RingProbePark);
        homingShooter = CrossLevelFireShow.SpawnClean(c, "homing-shooter", new IntVec3(54, 0, 86));
        homingTarget = CrossLevelFireShow.SpawnClean(c, "homing-target", new IntVec3(54, 0, 10));
        indirectFloorShooter = CrossLevelFireShow.SpawnClean(c, "indirect-floor-shooter", IndirectFloorShooterCell);
        indirectFloorTarget = CrossLevelFireShow.SpawnClean(c, "indirect-floor-target", IndirectFloorTargetCell);
        indirectEdgeShooter = CrossLevelFireShow.SpawnClean(c, "indirect-edge-shooter", IndirectEdgeShooterCell);
        indirectEdgeTarget = CrossLevelFireShow.SpawnClean(c, "indirect-edge-target", IndirectEdgeTargetCell);
        indirectUpShooter = CrossLevelFireShow.SpawnClean(c, "indirect-up-shooter", IndirectUpShooterCell);
        indirectUpTarget = CrossLevelFireShow.SpawnClean(c, "indirect-up-target", IndirectUpTargetCell);
        // The roof lip: a ledge of floor in the band above (x 21..29, z 78..85) over a natural
        // thin rock roof in the band below, open air before it; one standing target 3 to 4
        // cells onto it per column, placed so that the round meets the ceiling plane within
        // the last cell before the lip.
        var ledgeFloor = c.Def<TerrainDef>("AB_RoofSurface");
        foreach (var cell in new CellRect(21, 78, 9, 8))
        {
            c.Map.terrainGrid.SetTerrain(cell, ledgeFloor);
            c.Map.roofGrid.SetRoof(new IntVec3(cell.x, 0, cell.z - Slot), RoofDefOf.RoofRockThin);
        }
        for (int i = 0; i < LipColumns.Length; i++)
            lipTargets[i] = CrossLevelFireShow.SpawnClean(c, "lip-target-" + i, new IntVec3(LipColumns[i], 0, LipTargetZ[i]));
        c.Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
        foreach (var shooter in new[] { edgeShooter, backShooter, decoyShooter, controlShooter, blockShooter, blockControlShooter, upShooter, ceilingShooter, longShooter, refuseShooter, acceptShooter, stanceShooter, homingShooter,
                     indirectFloorShooter, indirectEdgeShooter, indirectUpShooter })
            Arm(c, shooter, "Gun_AssaultRifle");
        foreach (var shooter in new[] { indirectFloorShooter, indirectEdgeShooter, indirectUpShooter })
            NeedNoLineOfSight(shooter.equipment.PrimaryEq.PrimaryVerb);
        GiveHomingTrait(homingShooter.equipment.Primary);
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
            pistolNear = CrossLevelFireShow.SpawnClean(c, "pistol-near", new IntVec3(PistolShooterCell.x, 0, localZ - nearH));
            pistolFar = CrossLevelFireShow.SpawnClean(c, "pistol-far", new IntVec3(PistolShooterCell.x, 0, localZ - farH));
        }

        var mortarDef = c.Def<ThingDef>("Turret_Mortar");
        mortar = GenSpawn.Spawn(ThingMaker.MakeThing(mortarDef, mortarDef.MadeFromStuff ? GenStuff.DefaultStuffFor(mortarDef) : null), MortarCell, c.Map, Rot4.North);
        mortar.SetFaction(Faction.OfPlayer);

        rig.Setup(c, p => Arm(c, p, "Gun_AssaultRifle"), combatExtended: true);
        Reload(rig.TurretVerb.EquipmentSource);
        Reload(MortarVerb?.EquipmentSource);

        foreach (var p in c.Map.mapPawns.AllPawnsSpawned.Where(p => p.drafter != null))
            p.drafter.Drafted = true;
        // The two blockers STAND: a drafted CE pawn crouches (its combat wait is a crouch job,
        // 0.61 high), and a round from the floor above passes over a crouching pawn.
        // The stance shooter and the ring probe STAND too (see M1, M2 below).
        foreach (var p in new[] { blocker, blockControlBlocker, stanceShooter, ringProbe }.Concat(lipTargets))
        {
            p.drafter.Drafted = false;
            var wait = JobMaker.MakeJob(JobDefOf.Wait, 60000);
            p.jobs.StartJob(wait, Verse.AI.JobCondition.InterruptForced);
        }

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

        var shiftTarget = AccessTools.GetDeclaredMethods(VerbCE)
            .First(m => m.Name == "ShiftTarget" && m.GetParameters().Length == 5);
        interleaveObserver = new Harmony("aasb.test.cross-level-fire-ce");
        interleaveObserver.Patch(shiftTarget, prefix: new HarmonyMethod(typeof(CrossLevelFireCEScenario), nameof(ShiftTargetPrefix)));
    }

    public override void Teardown(Context c)
    {
        interleave = null;
        interleaveObserver?.UnpatchAll(interleaveObserver.Id);
    }

    /// <summary>This one rifle's verb targets without line of sight, as a launcher like Local's
    /// Javelin does; its ordinary rifle round is unchanged.</summary>
    private static void NeedNoLineOfSight(Verb verb)
    {
        var props = (VerbProperties)AccessTools.Method(typeof(object), "MemberwiseClone").Invoke(verb.verbProps, null);
        props.requireLineOfSight = false;
        verb.verbProps = props;
    }

    private Verb MortarVerb => mortar == null ? null : (Verb)AccessTools.Property(mortar.GetType(), "AttackVerb").GetValue(mortar);

    internal static void Arm(Context c, Pawn pawn, string gun)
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
    internal static Thing Cast(Map map, Verb verb, LocalTargetInfo target, bool zeroed)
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
    internal static Thing DirectLaunch(Map map, Pawn launcher, Pawn target) =>
        DirectLaunchFrom(map, launcher, launcher.Position, new LocalTargetInfo(target), null, null);

    /// <summary>
    /// ProjectileCE.Launch from any cell, at a pawn or a cell, aimed the way CE aims: from the
    /// verb's ShotHeight at the point CE's GetTargetHeight picks on the target (0.65 of a
    /// pawn's height; the ground for a cell), one storey lower or higher per band. Optional
    /// projectile def and elevation override for lobs.
    /// </summary>
    internal static Thing DirectLaunchFrom(Map map, Pawn launcher, IntVec3 from, LocalTargetInfo target, ThingDef projOverride, float? angleOverride)
    {
        var bands = Bands(map);
        int fromBand = BandOf(bands, from);
        int toBand = BandOf(bands, target.Cell);
        // The launcher's own rifle; if it has lost it (one run's back shooter had no primary
        // by then), any armed rifleman's verb stands in for the projectile and heights.
        var eq = launcher.equipment?.PrimaryEq ?? map.mapPawns.AllPawnsSpawned
            .Select(x => x.equipment?.PrimaryEq).First(x => x != null && x.parent.def.defName == "Gun_AssaultRifle");
        var verb = eq.PrimaryVerb;
        var projDef = projOverride ?? (ThingDef)AccessTools.Property(verb.GetType(), "Projectile").GetValue(verb);
        object props = projDef.projectile;
        object worker = AccessTools.Property(props.GetType(), "TrajectoryWorker").GetValue(props);
        Vector3 src = from.ToVector3Shifted();
        Vector3 tgt = (target.HasThing ? target.Thing.TrueCenter() : target.Cell.ToVector3Shifted()) + new Vector3(0f, 0f, (fromBand - toBand) * Slot);
        float shotHeight = (float)AccessTools.Property(verb.GetType(), "ShotHeight").GetValue(verb);
        var source = new Vector3(src.x, shotHeight, src.z);
        var aim = new Vector3(tgt.x, AimHeight(target) + (toBand - fromBand) * 2f, tgt.z);
        float angle = angleOverride ?? (float)AccessTools.Method(worker.GetType(), "ShotAngle").Invoke(worker, new object[] { props, source, aim, null });
        Vector2 d = new Vector2(aim.x - source.x, aim.z - source.z);
        float rotation = (-90f + Mathf.Rad2Deg * Mathf.Atan2(d.y, d.x)) % 360f;
        var round = (Thing)ThingMaker.MakeThing(projDef);
        GenSpawn.Spawn(round, from, map);
        AccessTools.Field(ProjectileCE, "intendedTarget").SetValue(round, target);
        var launch = AccessTools.GetDeclaredMethods(ProjectileCE).First(m => m.Name == "Launch" && m.GetParameters().Length == 8);
        launch.Invoke(round, new object[] { launcher, new Vector2(source.x, source.z), angle, rotation, shotHeight, projDef.projectile.speed, eq.parent, -1f });
        CeRecorder.Track(round);
        return round;
    }

    /// <summary>Where CE aims on a target: 0.65 of a pawn's collision height (the average of
    /// its bottom and middle regions), the middle of a thing's height range, the ground for
    /// a cell.</summary>
    internal static float AimHeight(LocalTargetInfo target)
    {
        if (!target.HasThing)
            return 0f;
        object vertical = Activator.CreateInstance(AccessTools.TypeByName("CombatExtended.CollisionVertical"), new object[] { target.Thing });
        float max = (float)AccessTools.Property(vertical.GetType(), "Max").GetValue(vertical);
        return target.Thing is Pawn ? max * 0.65f : max * 0.5f;
    }

    /// <summary>The lerped flight a launched round will fly, tick by tick, from its own
    /// fields (CE's LerpedTrajectoryWorker.GetPositionAtTick).</summary>
    private static Vector3 Predict(Thing round, int tick)
    {
        var st = CeState.Of(round);
        Vector2 xz = Vector2.LerpUnclamped(st.origin, st.destination, tick / st.starting);
        float sec = tick / 60f;
        float y = (float)Math.Round(st.shotHeight + st.shotSpeed * Mathf.Sin(st.shotAngle) * sec - st.gravity * sec * sec / 2f, 3);
        return new Vector3(xz.x, y, xz.y);
    }

    /// <summary>The first plane crossing of a just-launched round (down through height 0, or
    /// up through one storey), as the point P where its path meets the plane and the
    /// end-of-tick point E, both in the band it leaves. False if none in 200 ticks.</summary>
    private static bool PredictCrossing(Thing round, bool up, out Vector3 meet, out Vector3 end)
    {
        meet = end = Vector3.zero;
        Vector3 prev = Predict(round, 0);
        for (int n = 1; n < 200; n++)
        {
            Vector3 cur = Predict(round, n);
            float plane = up ? 2f : 0f;
            if (up ? (prev.y < plane && cur.y >= plane) : (prev.y > plane && cur.y <= plane))
            {
                meet = Vector3.Lerp(prev, cur, (plane - prev.y) / (cur.y - prev.y));
                end = cur;
                return true;
            }
            prev = cur;
        }
        return false;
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
            rig.SolverChecks(c, edgeCases: false);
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
        var flies = AccessTools.Method(Flight, "FliesByMapCoordinates");
        var overheadFire = AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABShaft"), "IsOverheadFire");
        var indirectVerb = indirectFloorShooter.equipment.PrimaryEq.PrimaryVerb;
        var rifleRound = (ThingDef)AccessTools.Property(VerbCE, "Projectile").GetValue(indirectVerb);
        var shell = MortarVerb == null ? null : (ThingDef)AccessTools.Property(VerbCE, "Projectile").GetValue(MortarVerb);
        bool indirectTargeting = (bool)overheadFire.Invoke(null, new object[] { indirectVerb });
        bool rifleByMap = flies == null || (bool)flies.Invoke(null, new object[] { rifleRound, indirectVerb, indirectVerb.verbProps });
        bool shellByMap = flies != null && shell != null && (bool)flies.Invoke(null, new object[] { shell, MortarVerb, MortarVerb.verbProps });
        c.Check("the no-line-of-sight rifle and the local mortar both use physical flight",
            indirectTargeting && !rifleByMap && shell != null && !shellByMap,
            new { found = flies != null, indirectTargeting, rifleByMap, shellByMap, rifleRound = rifleRound?.defName, shell = shell?.defName });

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
        // ⚠ A FRESH STANDING TARGET PER SHOT: a pawn downed by an earlier round lies down, CE
        // aims lower at it, and its line meets the floor nearer the shooter - so the same cell
        // can be refused (correctly; see the downed-target check below).
        for (int i = 0; i < 3; i++)
        {
            int n = i;
            steps.Add(Shot("down-" + n, cc =>
            {
                if (farTarget.Dead || farTarget.Downed || farTarget.GetPosture() != PawnPosture.Standing)
                {
                    IntVec3 at = farTarget.PositionHeld;
                    CrossLevelFireShow.Park(farTarget, new IntVec3(100 + n * 2, 0, 20)); // a test subject stays spawned
                    farTarget = CrossLevelFireShow.SpawnClean(cc, "far-target-" + n, at);
                    farTarget.drafter.Drafted = true;
                }
                return Cast(cc.Map, edgeShooter.equipment.PrimaryEq.PrimaryVerb, farTarget, true);
            },
                (cc, name, round) => CheckHit(cc, name, round, farTarget, "a zeroed CE round fired down one floor hits the target", n == 0)));
        }
        // A downed target: legality is asked for the pawn lying there. Where it refuses, a
        // round launched anyway meets the floor on the shooter's level; where it accepts, the
        // real cast hits.
        CrossLevelSol downedLegal = default;
        bool downedAccepted = false, downedAtFire = false;
        steps.Add(Shot("downed", cc =>
        {
            // A fresh pawn, downed here (one already hurt by the shots above could die of it).
            IntVec3 at = farTarget.PositionHeld;
            CrossLevelFireShow.Park(farTarget, new IntVec3(108, 0, 20));
            farTarget = CrossLevelFireShow.SpawnClean(cc, "far-target-downed", at);
            HealthUtility.DamageUntilDowned(farTarget, allowBleedingWounds: false);
            downedAtFire = farTarget.Downed && !farTarget.Dead;
            downedLegal = LegalSolve(edgeShooter.equipment.PrimaryEq.PrimaryVerb, EdgeShooterCell, farTarget);
            downedAccepted = downedLegal.valid;
            return downedAccepted ? Cast(cc.Map, edgeShooter.equipment.PrimaryEq.PrimaryVerb, farTarget, true) : DirectLaunch(cc.Map, edgeShooter, farTarget);
        }, (cc, name, round) =>
        {
            var imp = CeRecorder.ImpactOf(round);
            int jumps = CeRecorder.Jumps(round);
            cc.Event("downed-target", new { downedAtFire, accepted = downedAccepted, legal = downedLegal.ToString() });
            cc.Check("downed target: legality agrees with the round - refused and a launched round stops at the floor above, or accepted and the cast hits",
                downedAtFire && (downedAccepted ? imp.hit == farTarget : (jumps == 0 && imp.hit != farTarget)),
                new { accepted = downedAccepted, legal = downedLegal.ToString(), hit = imp.hit?.LabelShort, jumps, samples = CeRecorder.Path(round) });
        }));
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
            cc.Check("cover: on the same floor, a standing pawn 2 cells in front of the target stops the round",
                round != null && ctl.hit == blockControlBlocker, detail);
            cc.Check("cover: from the floor above, a standing pawn on the lower leg, 2 cells in front of the target, stops the round",
                blockRound != null && imp.hit == blocker, detail);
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
            cc.Check("cover: sandbags (0.55 high) do not stop a round passing over them higher than that; the target is hit",
                round != null && imp.hit == rig.SandbagTarget && rig.Sandbag.HitPoints == rig.Sandbag.MaxHitPoints && heightOverSandbags > 0.55f,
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

        // 5b. Issue #202: a verb that needs no line of sight is still permitted without an
        //     opening, but its ordinary round leaves from the shooter and meets real floors.
        steps.Add(Shot("indirect-floor", cc => Cast(cc.Map, indirectFloorShooter.equipment.PrimaryEq.PrimaryVerb, indirectFloorTarget, true), (cc, name, round) =>
        {
            var imp = CeRecorder.ImpactOf(round);
            var path = CeRecorder.Samples(round);
            cc.Check("#202: a no-line-of-sight cast down at a target under the solid roof is fired, leaves from the shooter's floor and stops on that floor",
                round != null && path.Count > 0 && path[0].z >= Slot && Mathf.Abs(path[0].x - (IndirectFloorShooterCell.x + 0.5f)) < 1f
                && imp.recorded && imp.at.z >= 86f && CeRecorder.Jumps(round) == 0 && imp.hit != indirectFloorTarget,
                new { fired = round != null, impact = imp.at.ToString("F2"), hit = imp.hit?.LabelShort ?? imp.hit?.def.defName, samples = CeRecorder.Path(round) });
        }));
        steps.Add(Shot("indirect-edge", cc => Cast(cc.Map, indirectEdgeShooter.equipment.PrimaryEq.PrimaryVerb, indirectEdgeTarget, true), (cc, name, round) =>
        {
            var imp = CeRecorder.ImpactOf(round);
            var path = CeRecorder.Samples(round);
            var jumps = CeRecorder.JumpList(round);
            cc.Check("#202: from the roof edge, the no-line-of-sight round leaves from the shooter, moves down one band through the open air and hits the target",
                round != null && path.Count > 0 && path[0].z >= Slot && jumps.Count == 1 && jumps[0] < 0 && imp.hit == indirectEdgeTarget,
                new { jumps, hit = imp.hit?.LabelShort ?? imp.hit?.def.defName, impact = imp.at.ToString("F2"), samples = CeRecorder.Path(round) });
        }));
        steps.Add(Shot("indirect-ceiling", cc => Cast(cc.Map, indirectUpShooter.equipment.PrimaryEq.PrimaryVerb, indirectUpTarget, true), (cc, name, round) =>
        {
            var imp = CeRecorder.ImpactOf(round);
            var path = CeRecorder.Samples(round);
            cc.Check("#202: a no-line-of-sight cast up from under the room's roof is fired, leaves from the shooter's floor and stops at the ceiling",
                round != null && path.Count > 0 && path[0].z < Slot && imp.recorded && imp.at.z < Slot && imp.at.y >= 1.5f
                && CeRecorder.Jumps(round) == 0 && imp.hit != indirectUpTarget,
                new { fired = round != null, impact = imp.at.ToString("F2"), hit = imp.hit?.LabelShort ?? imp.hit?.def.defName, samples = CeRecorder.Path(round) });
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
                cross == rig.TurretHole && imp.hit == rig.TurretTarget,
                new { crossing = cross.ToString(), hole = rig.TurretHole.ToString(), hit = imp.hit?.LabelShort ?? imp.hit?.def.defName, at = imp.at.ToString("F2"), samples = CeRecorder.Path(round) });
        }));

        // 9. Legality agrees with the real CE line.
        steps.Add(cc =>
        {
            var refuseVerb = refuseShooter.equipment.PrimaryEq.PrimaryVerb;
            var legal = LegalSolve(refuseVerb, refuseShooter.Position, refuseTarget);
            var old = CrossLevelSol.Solve(cc.Map, refuseShooter.Position, refuseTarget.Position, 100f);
            bool refused = Cast(cc.Map, refuseVerb, refuseTarget, true) == null;
            cc.Check("legality: 3 cells back from the edge at a target 10 out, the real CE line meets the roof, so the shot is refused (the old halfway rule accepted it)",
                !legal.valid && old.valid && refused, new { legal = legal.ToString(), oldHalfway = old.ToString(), refused });
            return true;
        });
        // Legality is asked BEFORE the shot: once hit, the target lies down and CE aims lower.
        CrossLevelSol acceptLegal = default;
        steps.Add(Shot("accept", cc =>
        {
            acceptLegal = LegalSolve(acceptShooter.equipment.PrimaryEq.PrimaryVerb, acceptShooter.Position, acceptTarget);
            return Cast(cc.Map, acceptShooter.equipment.PrimaryEq.PrimaryVerb, acceptTarget, true);
        }, (cc, name, round) =>
        {
            var legal = acceptLegal;
            var imp = CeRecorder.ImpactOf(round);
            var cross = CeRecorder.CrossingCell(round);
            cc.Check("legality: from the roof edge the same shot is accepted, and the round crosses where legality said and hits",
                legal.valid && round != null && imp.hit == acceptTarget && Cheb(cross, legal.opening) <= 1,
                new { legal = legal.ToString(), crossing = cross.ToString(), hit = imp.hit?.LabelShort, samples = CeRecorder.Path(round) });
        }));
        foreach (var at in agreeTargets.Concat(new[] { longTarget }))
        {
            Pawn target = at;
            CrossLevelSol agreeLegal = default;
            steps.Add(Shot("agree-" + target.Position.x, cc =>
            {
                agreeLegal = LegalSolve(longShooter.equipment.PrimaryEq.PrimaryVerb, longShooter.Position, target, ignoreRange: true);
                var r = Cast(cc.Map, longShooter.equipment.PrimaryEq.PrimaryVerb, target, true);
                return r ?? DirectLaunch(cc.Map, longShooter, target);
            }, (cc, name, round) =>
            {
                var legal = agreeLegal;
                var cross = CeRecorder.CrossingCell(round);
                float range = (target.Position + new IntVec3(0, 0, Slot) - longShooter.Position).LengthHorizontal;
                cc.Check("legality: at " + range.ToString("0") + " cells the solved crossing is where the CE round actually crossed (within a cell)",
                    legal.valid && cross.IsValid && Cheb(cross, legal.opening) <= 1,
                    new { range, legal = legal.ToString(), crossing = cross.ToString(), samples = CeRecorder.Path(round) });
            }));
        }

        // 13. M1 (#42 re-review): legality uses the height the shooter FIRES from. On each
        //     cell of a column on the roof, legality asked while the pawn stands there
        //     undrafted (not in a crouch job) equals legality asked once it is drafted and
        //     crouched on that cell; CE's crouched height depends on the cover beside the cell,
        //     so the pawn is really moved to each one, one cell per tick (a job each). Its
        //     standing height would have answered differently somewhere: the target is 18 to
        //     28 cells out, one floor down.
        int stanceZ = -1, stanceStep = 0;
        var stanceRows = new List<object>();
        bool stanceAgree = true, stanceCrouchOk = true;
        int stanceTick = -1;
        steps.Add(cc =>
        {
            if (Find.TickManager.TicksGame == stanceTick)
                return false; // one move (one job) per tick
            stanceTick = Find.TickManager.TicksGame;
            var verb = stanceShooter.equipment.PrimaryEq.PrimaryVerb;
            int z = 86 + stanceStep / 2;
            var cell = new IntVec3(StanceX, 0, z);
            if (z <= 96)
            {
                if (stanceStep % 2 == 0)
                {
                    Teleport(stanceShooter, cell, drafted: false);
                    float standH = ShotHeightOf(verb);
                    bool undrafted = LegalSolve(verb, cell, stanceTarget, ignoreRange: true).valid;
                    var shaftSolve = AccessTools.GetDeclaredMethods(AccessTools.TypeByName("AsAboveSoBelow.ABShaft"))
                        .First(m => m.Name == "TrySolve" && m.GetParameters().Length == 9);
                    var args = new object[] { cc.Map, cell, stanceTarget.Position, 1000f, 0f, false, standH, AimHeight(stanceTarget), null };
                    bool standing = (bool)shaftSolve.Invoke(null, args);
                    stanceCrouchOk &= !IsCrouching(stanceShooter);
                    stanceRows.Add(new object[] { z, standH, undrafted, standing });
                }
                else
                {
                    Teleport(stanceShooter, cell, drafted: true);
                    float crouchH = ShotHeightOf(verb);
                    bool drafted = LegalSolve(verb, cell, stanceTarget, ignoreRange: true).valid;
                    stanceCrouchOk &= IsCrouching(stanceShooter);
                    var row = (object[])stanceRows[stanceRows.Count - 1];
                    bool undrafted = (bool)row[2], standing = (bool)row[3];
                    stanceAgree &= drafted == undrafted;
                    if (stanceZ < 0 && standing && !drafted)
                        stanceZ = z;
                    stanceRows[stanceRows.Count - 1] = new { z, standH = row[1], crouchH, undrafted, drafted, standingHeight = standing };
                }
                stanceStep++;
                return false;
            }
            Teleport(stanceShooter, new IntVec3(StanceX, 0, 86), drafted: false);
            cc.Check("stance: on every cell of the column, legality asked while undrafted and standing equals legality asked drafted and crouched (the height it fires from)",
                stanceCrouchOk && stanceAgree, stanceRows);
            cc.Check("stance: the standing height gives a different answer somewhere on the column (a cell judged legal standing is refused when firing)",
                stanceZ > 0, new { stanceZ });
            return true;
        });
        // The AI's choice: CastPositionFinder, asked by the undrafted pawn standing on the cell
        // its standing height judged legal, picks a cell from which the real cast is fired
        // (with the standing height it would keep that cell, and the cast would be refused).
        IntVec3 aiCell = IntVec3.Invalid;
        int deniedBeforeAi = 0, aiPhase = 0;
        steps.Add(cc =>
        {
            if (aiPhase == 0 && Find.TickManager.TicksGame == stanceTick)
                return false;
            if (aiPhase == 0)
            {
                if (stanceZ > 0)
                    Teleport(stanceShooter, new IntVec3(StanceX, 0, stanceZ), drafted: false);
                aiPhase = 1;
                stanceTick = Find.TickManager.TicksGame;
                return false;
            }
            return Find.TickManager.TicksGame != stanceTick;
        });
        steps.Add(Shot("stance-ai", cc =>
        {
            if (stanceZ < 0)
                return null;
            var verb = stanceShooter.equipment.PrimaryEq.PrimaryVerb;
            var req = new CastPositionRequest { caster = stanceShooter, target = stanceTarget, verb = verb, maxRangeFromTarget = verb.EffectiveRange, wantCoverFromTarget = false };
            if (!CastPositionFinder.TryFindCastPosition(req, out aiCell))
                return null;
            Teleport(stanceShooter, aiCell, drafted: true);
            deniedBeforeAi = (int)AccessTools.Field(Compat, "ceShotsDenied").GetValue(null);
            return Cast(cc.Map, verb, stanceTarget, true);
        }, (cc, name, round) =>
        {
            int denied = (int)AccessTools.Field(Compat, "ceShotsDenied").GetValue(null) - deniedBeforeAi;
            cc.Check("stance: the cell the AI picks while undrafted, standing on a cell only its standing height accepts, is one the real (crouched) cast fires from",
                stanceZ > 0 && aiCell.IsValid && round != null && denied == 0 && aiCell != new IntVec3(StanceX, 0, stanceZ),
                new { stanceZ, aiCell = aiCell.ToString(), fired = round != null, denied, samples = CeRecorder.Path(round) });
        }));

        // 14. M2: the range ring asks for a nominal standing pawn in the cell, so it agrees with
        //     clicking a pawn standing there; the bare-ground answer does not everywhere. From
        //     roof cells 0 to 7 back from the edge, firing down at cells 4 to 23 cells out (a
        //     standing probe pawn is moved to each target cell, one per tick). A real
        //     ground-target cast still aims at 0.
        int ringZ = 2;
        var ringRows = new List<object>();
        bool ringAgree = true;
        int groundDiffers = 0;
        int ringTick = -1;
        steps.Add(cc =>
        {
            if (Find.TickManager.TicksGame == ringTick)
                return false; // one move (one job) per tick
            ringTick = Find.TickManager.TicksGame;
            var verb = refuseShooter.equipment.PrimaryEq.PrimaryVerb;
            var combat = AccessTools.TypeByName("AsAboveSoBelow.ABCombatV2");
            if (ringZ <= 21)
            {
                var cell = new IntVec3(RingX, 0, ringZ);
                Teleport(ringProbe, cell, drafted: false);
                var ring = AccessTools.Method(combat, "TrySolveForStandingTarget");
                var bare = AccessTools.GetDeclaredMethods(combat).First(x => x.Name == "TrySolve" && x.GetParameters().Length == 5);
                for (int rz = 86; rz <= 93; rz++)
                {
                    var root = new IntVec3(RingX, 0, rz);
                    bool click = LegalSolve(verb, root, ringProbe, ignoreRange: true).valid;
                    bool ringSays = (bool)ring.Invoke(null, new object[] { verb, root, cell });
                    bool ground = (bool)bare.Invoke(null, new object[] { verb, root, new LocalTargetInfo(cell), null, true });
                    ringAgree &= ringSays == click;
                    if (ground != click)
                    {
                        groundDiffers++;
                        ringRows.Add(new { root = rz, target = ringZ, range = rz - Slot - ringZ, click, ring = ringSays, ground });
                    }
                    else if (ringSays != click)
                        ringRows.Add(new { root = rz, target = ringZ, range = rz - Slot - ringZ, click, ring = ringSays, ground });
                }
                ringZ++;
                return false;
            }
            Teleport(ringProbe, RingProbePark, drafted: false);
            var heights = AccessTools.GetDeclaredMethods(combat).First(m => m.Name == "ShotHeights" && m.GetParameters().Length == 5);
            var hargs = new object[] { verb, new LocalTargetInfo(new IntVec3(RingX, 0, 6)), 0f, 0f, false };
            heights.Invoke(null, hargs);
            cc.Check("ring: the range ring agrees with clicking a standing pawn for every roof cell and target cell tried, firing down",
                ringAgree, ringRows);
            cc.Check("ring: the bare-ground answer disagrees with the click somewhere (the old ring), and a real ground-target cast still aims at the ground",
                groundDiffers > 0 && Mathf.Abs((float)hargs[3]) < 0.001f, new { groundDiffers, groundAim = hargs[3] });
            return true;
        });

        // 15. M3: a homing weapon trait (CE's CustomWeaponTraitDef.homingAcceleration, set on
        //     the round's instance at the cast, not on its def) is not aimed one storey off.
        steps.Add(Shot("homing", cc => Cast(cc.Map, homingShooter.equipment.PrimaryEq.PrimaryVerb, homingTarget, true), (cc, name, round) =>
        {
            var imp = CeRecorder.ImpactOf(round);
            var path = CeRecorder.Samples(round);
            Vector3 end = path.Count > 0 ? path[path.Count - 1] : Vector3.zero;
            float miss = (new Vector3(end.x, 0f, end.z) - homingTarget.DrawPos.Yto0()).MagnitudeHorizontal();
            bool guided = (bool)AccessTools.Method(Flight, "IsGuided").Invoke(null, new object[] { round });
            bool trait = (bool)AccessTools.Method(Flight, "HasHomingTrait").Invoke(null, new object[] { homingShooter.equipment.PrimaryEq.PrimaryVerb });
            cc.Check("homing: a rifle with a homing trait fires a guided round at a target one floor down, which reaches the target",
                round != null && guided && trait && (imp.hit == homingTarget || miss < 1.5f),
                new { guided, trait, hit = imp.hit?.LabelShort, end = end.ToString("F2"), miss, samples = CeRecorder.Path(round) });
        }));

        // 16. The rock-roof lip on an upward crossing (#42 re-review, low): a round that passes
        //     the ceiling plane over open air in the last cell before a ledge, and ends the tick
        //     over the natural thin rock roof under it (CE's box for that roof is 2 to 4 high),
        //     is not stopped by that roof; it crosses up and reaches the target on the ledge.
        //     Four shooters at different distances, so the crossing falls at four tick phases.
        //     (Checked with a guard on CE's TryCollideWithRoof: CE never asked about those
        //     roof cells in the crossing tick, so the guard was not kept.)
        for (int i = 0; i < LipColumns.Length; i++)
        {
            int k = i;
            steps.Add(Shot("lip-" + k, cc =>
            {
                return DirectLaunchFrom(cc.Map, upShooter, new IntVec3(LipColumns[k], 0, LipShooterZ[k]), new LocalTargetInfo(lipTargets[k]), null, null);
            }, (cc, name, round) =>
            {
                var imp = CeRecorder.ImpactOf(round);
                var jumps = CeRecorder.JumpList(round);
                var path = CeRecorder.Samples(round);
                Vector3 end = path.Count > 0 ? path[path.Count - 1] : Vector3.zero;
                cc.Check("roof lip: firing up past a thin rock roof's lip (shooter " + LipShooterZ[k] + " cells out), the round crosses up and reaches the ledge target, not the roof",
                    round != null && jumps.Count == 1 && jumps[0] > 0 && (imp.hit == lipTargets[k] || (end.z >= Slot && (new Vector3(end.x, 0f, end.z) - lipTargets[k].DrawPos.Yto0()).MagnitudeHorizontal() < 1.5f)),
                    new { jumps, hit = imp.hit?.LabelShort ?? imp.hit?.def.defName, end = end.ToString("F2"), samples = CeRecorder.Path(round) });
                if (k == LipColumns.Length - 1)
                {
                    var roofMethod = AccessTools.DeclaredMethod(ProjectileCE, "TryCollideWithRoof", new[] { typeof(IntVec3) });
                    var info = roofMethod == null ? null : Harmony.GetPatchInfo(roofMethod);
                    cc.Event("roof-lip", new
                    {
                        roofs = Enumerable.Range(12, 6).Select(z => z + ":" + (new IntVec3(LipColumns[0], 0, z).GetRoof(cc.Map)?.defName ?? "none")).ToArray()
                    });
                }
            }));
        }

        // 10. The rest of the crossing tick is swept in the new band.
        foreach (int x in new[] { 52, 75 })
        {
            int column = x;
            Thing gapWall = null;
            string gapInfo = "";
            steps.Add(Shot("gap-wall-" + column, cc =>
            {
                // Find a range at which the stretch from the floor plane to the end of the
                // crossing tick is at least a cell long, and put a wall in the middle of it.
                for (int d = 6; d <= 19; d++)
                {
                    var target = new LocalTargetInfo(new IntVec3(column, 0, 22 - d));
                    var r = DirectLaunchFrom(cc.Map, backShooter, new IntVec3(column, 0, 86), target, null, null);
                    if (PredictCrossing(r, false, out Vector3 p, out Vector3 e) && new Vector2(e.x - p.x, e.z - p.z).magnitude >= 1.2f
                        && cc.Map.terrainGrid.TerrainAt(p.ToIntVec3()).defName == "AB_OpenAir")
                    {
                        Vector3 mid = (p + e) / 2f;
                        var cell = new IntVec3(Mathf.FloorToInt(mid.x), 0, Mathf.FloorToInt(mid.z) - Slot);
                        if (cell.InBounds(cc.Map) && cell.z >= 2 && cell.GetEdifice(cc.Map) == null)
                        {
                            gapWall = GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.Steel), cell, cc.Map);
                            gapInfo = "range " + d + ", meets the plane at " + p.ToString("F2") + ", tick ends at " + e.ToString("F2") + ", wall at " + cell;
                            return r;
                        }
                    }
                    r.Destroy();
                }
                return null;
            }, (cc, name, round) =>
            {
                var imp = CeRecorder.ImpactOf(round);
                cc.Check("sweep: a wall between the floor plane and the end of the crossing tick stops the round (x " + column + ")",
                    round != null && gapWall != null && imp.hit == gapWall,
                    new { gapInfo, hit = imp.hit?.LabelShort ?? imp.hit?.def.defName, at = imp.at.ToString("F2"), samples = CeRecorder.Path(round) });
            }));
        }
        foreach (var t in new[] { upTarget2, upTarget3 })
        {
            Pawn target = t;
            string gapInfo = "";
            steps.Add(Shot("gap-up-" + target.Position.x, cc =>
            {
                // Firing up: a range at which the target stands between where the path meets
                // the ceiling plane and the end of that tick.
                var order = target == upTarget2 ? Enumerable.Range(6, 15).Reverse() : Enumerable.Range(6, 15);
                foreach (int z0 in order)
                {
                    var r = DirectLaunchFrom(cc.Map, upShooter, new IntVec3(target.Position.x, 0, z0), new LocalTargetInfo(target), null, null);
                    if (PredictCrossing(r, true, out Vector3 p, out Vector3 e))
                    {
                        float tz = target.Position.z - Slot + 0.5f;
                        bool clear = Enumerable.Range(z0, Mathf.CeilToInt(p.z) - z0 + 1)
                            .All(z => new IntVec3(target.Position.x, 0, z).GetEdifice(cc.Map) == null);
                        if (clear && p.z < tz - 0.3f && e.z > tz + 0.3f)
                        {
                            gapInfo = "shooter z " + z0 + ", meets the ceiling plane at " + p.ToString("F2") + ", tick ends at " + e.ToString("F2") + ", target at local z " + tz;
                            return r;
                        }
                    }
                    r.Destroy();
                }
                return null;
            }, (cc, name, round) =>
            {
                var imp = CeRecorder.ImpactOf(round);
                cc.Check("sweep: firing up, a target standing inside the first tick after the crossing is hit (" + target.LabelShort + ")",
                    round != null && imp.hit == target, new { gapInfo, hit = imp.hit?.LabelShort, at = imp.at.ToString("F2"), samples = CeRecorder.Path(round) });
            }));
        }

        // 11. Exactly one storey after a downward crossing: no bounce back up, no false ceiling.
        steps.Add(cc =>
        {
            var up = AccessTools.Method(Flight, "TryCrossUp");
            var exact = AccessTools.Property(ProjectileCE, "ExactPosition");
            var last = AccessTools.Field(ProjectileCE, "LastPos");
            var results = new List<string>();
            bool ok = true;
            var specs = new[]
            {
                new { cell = new IntVec3(57, 0, 20), lastY = 2f, y = 2f, expectUp = false },
                new { cell = new IntVec3(72, 0, 30), lastY = 2f, y = 2f, expectUp = false },
                new { cell = new IntVec3(57, 0, 20), lastY = 1.9f, y = 2.1f, expectUp = true },
            };
            foreach (var spec in specs)
            {
                var r = DirectLaunchFrom(cc.Map, upShooter, spec.cell, new LocalTargetInfo(upTarget2), null, null);
                var at = new Vector3(spec.cell.x + 0.5f, spec.y, spec.cell.z + 0.5f);
                exact.SetValue(r, at);
                last.SetValue(r, new Vector3(at.x, spec.lastY, at.z));
                up.Invoke(null, new object[] { r });
                bool alive = r.Spawned;
                bool movedUp = alive && r.Position.z >= Slot;
                results.Add(spec.cell + " last " + spec.lastY + " now " + spec.y + ": alive " + alive + ", up " + movedUp);
                ok &= alive && movedUp == spec.expectUp;
                if (r.Spawned) r.Destroy();
            }
            cc.Check("boundary: a round sitting at exactly one storey after crossing down is neither sent back up (open air) nor stopped as a ceiling hit (roof); a rising one still crosses up",
                ok, new { results });
            return true;
        });

        // 12. A same-floor lob that rises past one storey under open sky is still drawn while
        //     it is in the band above (the relay finds it; nothing registered it).
        {
            Thing lob = null;
            int relayBefore = 0, relayWhileAbove = 0, frames = 0;
            steps.Add(cc =>
            {
                if (lob == null)
                {
                    CrossLevelFireShow.ViewLevel(cc.Map, 0);
                    var def = DefDatabase<ThingDef>.GetNamedSilentFail("Bullet_40x46mmGrenade_HE");
                    if (def == null)
                    {
                        cc.Check("lob: CE's 40mm HE grenade is available", false);
                        return true;
                    }
                    object props = def.projectile;
                    float g = (float)AccessTools.Property(props.GetType(), "GravityPerWidth").GetValue(props);
                    float v = def.projectile.speed;
                    float angle = Mathf.Asin(Mathf.Sqrt(2f * g * 2.6f) / v);
                    float range = v * v * Mathf.Sin(2f * angle) / g;
                    var aimCell = new IntVec3(Mathf.Min(122, 20 + Mathf.RoundToInt(range)), 0, 4);
                    lob = DirectLaunchFrom(cc.Map, controlShooter, new IntVec3(20, 0, 4), new LocalTargetInfo(aimCell), def, angle);
                    relayBefore = RelayDraws();
                    return false;
                }
                if (lob.Spawned && lob.Position.z >= Slot)
                    relayWhileAbove = RelayDraws() - relayBefore;
                if (lob.Spawned && ++frames < 600)
                    return false;
                var jumps = CeRecorder.JumpList(lob);
                var imp = CeRecorder.ImpactOf(lob);
                cc.Check("lob: a same-floor 40mm grenade rising past one storey goes up into the band above and back down, and lands on its own floor",
                    jumps.Count == 2 && jumps[0] > 0 && jumps[1] < 0 && imp.recorded && imp.at.z < Slot,
                    new { jumps, impact = imp.at.ToString("F2"), samples = CeRecorder.Path(lob).Take(40).ToArray() });
                cc.Check("lob: while it is in the band above, the relay draws it for the viewed floor below",
                    relayWhileAbove > 0, new { relayWhileAbove });
                return true;
            });
        }

        // 7. A mortar shell launches at its muzzle and descends to the aimed level.
        steps.Add(Shot("mortar", cc => Cast(cc.Map, MortarVerb, new LocalTargetInfo(MortarAimCell), false), (cc, name, round) =>
        {
            var path = CeRecorder.Samples(round);
            var imp = CeRecorder.ImpactOf(round);
            Vector3 muzzle = mortar.TrueCenter();
            float miss = imp.recorded ? new Vector2(imp.at.x - MortarAimCell.x - 0.5f, imp.at.z - MortarAimCell.z - 0.5f).magnitude : -1f;
            Vector3 first = path.FirstOrDefault();
            cc.Check("mortar: first launch comes from the upper muzzle and the shell descends to the target floor",
                round?.def.projectile.flyOverhead == true && first.z >= Slot
                && (first - muzzle).Yto0().magnitude < 1f
                && imp.recorded && imp.at.z < Slot && miss < 20f && CeRecorder.Jumps(round) == 1,
                new { first = first.ToString("F2"), impact = imp.at.ToString("F2"), miss });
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
        //    B (cross-floor) and C (same floor) are saved on the tick they were launched.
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
            }
            // Saved on the very tick B and C were launched (FlightTicks 0), C on the same floor
            // as a control: finding 6 of the review.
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

    private static int Cheb(IntVec3 a, IntVec3 b) => a.IsValid && b.IsValid ? Math.Max(Math.Abs(a.x - b.x), Math.Abs(a.z - b.z)) : 99;

    private static int RelayDraws() => (int)AccessTools.Field(AccessTools.TypeByName("AsAboveSoBelow.ABCombatRelay"), "relayDraws").GetValue(null);

    /// <summary>The mod's verb-aware legality solve (ABCombatV2.TrySolve), as the targeter,
    /// AI, turrets and the shoot line ask it.</summary>
    private static CrossLevelSol LegalSolve(Verb verb, IntVec3 root, Pawn target, bool ignoreRange = false)
    {
        var m = AccessTools.GetDeclaredMethods(AccessTools.TypeByName("AsAboveSoBelow.ABCombatV2"))
            .First(x => x.Name == "TrySolve" && x.GetParameters().Length == 5);
        var args = new object[] { verb, root, new LocalTargetInfo(target), null, ignoreRange };
        bool ok = (bool)m.Invoke(null, args);
        var boxed = args[3];
        var t = boxed.GetType();
        return new CrossLevelSol
        {
            valid = ok && (bool)t.GetField("valid").GetValue(boxed),
            opening = (IntVec3)t.GetField("opening").GetValue(boxed),
            entry = (IntVec3)t.GetField("entry").GetValue(boxed),
            distance = (float)t.GetField("distance").GetValue(boxed)
        };
    }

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
        var decoyVerb = decoyShooter.equipment.PrimaryEq.PrimaryVerb;
        var probe = AccessTools.GetDeclaredMethods(VerbCE).First(m => m.Name == "TryFindCEShootLineFromTo" && m.GetParameters().Length == 3);
        interleave = () => (bool)probe.Invoke(decoyVerb, new object[] { decoyShooter.Position, new LocalTargetInfo(decoyTarget), null });
        interleaveRan = false;
        interleaveResult = false;
        try
        {
            return Cast(c.Map, edgeShooter.equipment.PrimaryEq.PrimaryVerb, interleaveTarget, true);
        }
        finally
        {
            interleave = null;
        }
    }

    private static void ShiftTargetPrefix()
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
        c.Event("vanished-rounds", new { CeRecorder.Vanished, CeRecorder.LoadTrace });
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
        harmony.Patch(AccessTools.Method(typeof(Thing), nameof(Thing.Destroy)), prefix: new HarmonyMethod(typeof(CeRecorder), nameof(DestroyPrefix)));
        harmony.Patch(AccessTools.DeclaredMethod(p, "ExposeData", Type.EmptyTypes), postfix: new HarmonyMethod(typeof(CeRecorder), nameof(ExposePostfix)));
        harmony.Patch(AccessTools.Method(typeof(ThingWithComps), nameof(ThingWithComps.SpawnSetup)), postfix: new HarmonyMethod(typeof(CeRecorder), nameof(SpawnPostfix)));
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

    /// <summary>Load-time trace of CE rounds: which were read from the save, which were
    /// spawned, which were destroyed while unspawned.</summary>
    public static readonly List<string> LoadTrace = new List<string>();

    private static void ExposePostfix(Thing __instance)
    {
        if (WatchVanish && Scribe.mode != LoadSaveMode.Saving && LoadTrace.Count < 60)
            LoadTrace.Add(Scribe.mode + " " + __instance.ThingID + " pos " + __instance.Position);
    }

    private static void SpawnPostfix(ThingWithComps __instance)
    {
        if (WatchVanish && __instance.def.projectile != null && __instance.GetType().FullName.StartsWith("CombatExtended.") && LoadTrace.Count < 60)
            LoadTrace.Add("Spawned " + __instance.ThingID + " pos " + __instance.Position + " tick " + Find.TickManager.TicksGame);
    }

    private static void DestroyPrefix(Thing __instance)
    {
        if (WatchVanish && __instance.def.projectile != null && __instance.GetType().FullName.StartsWith("CombatExtended.") && !__instance.Spawned && Vanished.Count < 20)
            Vanished.Add("DESTROYED-UNSPAWNED " + __instance.ThingID + ": " + Environment.StackTrace);
    }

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
        else if (WatchVanish && Vanished.Count < 20)
            Vanished.Add("IMPACT " + __instance.ThingID + "@" + __instance.Position + " tick " + Find.TickManager.TicksGame + " hit " + (hitThing?.ThingID ?? "nothing")
                + " exact " + ((Vector3)pExact.GetValue(__instance)).ToString("F2") + ": " + Environment.StackTrace);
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

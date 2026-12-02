using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Rwtf;
using UnityEngine;
using Verse;
using Verse.AI;

public abstract class CrossLevelFireLeanScenario : Rwtf.Scenario
{
    private const int Slot = 64;
    private const float Reach = 0.499f;
    private static readonly IntVec3 Lip = new IntVec3(58, 0, 86);
    private static readonly IntVec3 Edge = Lip + IntVec3.South;
    private static readonly IntVec3 Back = Lip + IntVec3.North;
    private static readonly IntVec3 Target = new IntVec3(58, 0, 21);

    protected abstract bool CombatExtended { get; }
    public override string Intent => "A supported pawn warms up at the lip and fires from the selected physical muzzle";
    public override string ProgressionMode => "native-frames-v1";
    public override string EvidenceLevel => "direct-api";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => CombatExtended
        ? new[] { "astryl.AsAboveSoBelow2", "CETeam.CombatExtended" }
        : new[] { "astryl.AsAboveSoBelow2" };
    public override string[] RequiredDefs => new[] { "Gun_AssaultRifle", "Gun_BeamRepeater", "AB2_LadderUp" };
    public override FixtureProvider Fixture => new WorkshopParityFixture();

    private Pawn shooter;
    private Pawn target;
    private Pawn cornerShooter;
    private Pawn cornerTarget;
    private Pawn beamShooter;
    private Pawn beamTarget;
    private Pawn airSideTarget;
    private bool scatterBeam;
    private IntVec3 beamImpactCell;
    private Vector3 beamVisualEnd;
    private bool beamVisualSeen;
    private Verb verb;
    private PawnLeaner leaner;
    private int stage, frames, startedAt;
    private int injuriesBefore;
    private Thing cornerRound, sideRound;
    private float largestLean;
    private bool oldCanGoWild;
    private readonly List<Thing> rounds = new List<Thing>();
    private static CrossLevelFireLeanScenario active;
    private Harmony observer;

    public override void Setup(Context c)
    {
        foreach (var cell in new CellRect(55, 16, 7, 6))
        {
            foreach (var thing in cell.GetThingList(c.Map).ToArray())
            {
                if (thing.def.destroyable && !(thing is Pawn))
                    thing.Destroy();
            }
            c.Map.terrainGrid.SetTerrain(cell, TerrainDefOf.Concrete);
            c.Map.fogGrid.Unfog(cell);
            c.Map.roofGrid.SetRoof(cell, null);
        }

        shooter = CrossLevelFireShow.SpawnClean(c, "lip-shooter", Back);
        target = CrossLevelFireShow.SpawnClean(c, "lip-target", Target);
        cornerShooter = CrossLevelFireShow.SpawnClean(c, "corner-shooter", new IntVec3(68, 0, 100));
        cornerShooter.drafter.Drafted = true;
        cornerShooter.jobs.StartJob(JobMaker.MakeJob(JobDefOf.Wait_Combat, 60000), JobCondition.InterruptForced);
        cornerTarget = CrossLevelFireShow.SpawnClean(c, "corner-target", new IntVec3(70, 0, 30));
        airSideTarget = CrossLevelFireShow.SpawnClean(c, "air-side-target", new IntVec3(71, 0, 32));
        shooter.skills.GetSkill(SkillDefOf.Shooting).Level = 20;
        shooter.drafter.Drafted = true;
        shooter.jobs.StartJob(JobMaker.MakeJob(JobDefOf.Wait_Combat, 60000), JobCondition.InterruptForced);
        beamShooter = CrossLevelFireShow.SpawnClean(c, "beam-shooter", Back + IntVec3.East * 3);
        beamTarget = CrossLevelFireShow.SpawnClean(c, "beam-target", Target + IntVec3.East * 3);
        beamShooter.drafter.Drafted = true;
        beamShooter.jobs.StartJob(JobMaker.MakeJob(JobDefOf.Wait_Combat, 60000), JobCondition.InterruptForced);
        foreach (var pawn in new[] { target, cornerTarget, beamTarget, airSideTarget })
            pawn.jobs.StartJob(JobMaker.MakeJob(JobDefOf.Wait, 60000), JobCondition.InterruptForced);

        if (CombatExtended)
        {
            CrossLevelFireCEScenario.Arm(c, shooter, "Gun_AssaultRifle");
            CrossLevelFireCEScenario.Arm(c, beamShooter, "Gun_BeamRepeater");
            CrossLevelFireCEScenario.Arm(c, cornerShooter, "Gun_AssaultRifle");
            CeRecorder.Install();
        }
        else
        {
            CrossLevelFireShow.MakeAbleToShoot(shooter);
            shooter.equipment.AddEquipment((ThingWithComps)ThingMaker.MakeThing(c.Def<ThingDef>("Gun_AssaultRifle")));
            CrossLevelFireShow.MakeAbleToShoot(cornerShooter);
            cornerShooter.equipment.AddEquipment((ThingWithComps)ThingMaker.MakeThing(c.Def<ThingDef>("Gun_AssaultRifle")));
            CrossLevelFireShow.MakeAbleToShoot(beamShooter);
            beamShooter.equipment.AddEquipment((ThingWithComps)ThingMaker.MakeThing(c.Def<ThingDef>("Gun_BeamRepeater")));
            VRec.Install();
        }

        verb = shooter.equipment.PrimaryEq.PrimaryVerb;
        oldCanGoWild = verb.verbProps.canGoWild;
        verb.verbProps.canGoWild = false;
        leaner = (PawnLeaner)AccessTools.Field(typeof(Pawn_DrawTracker), "leaner").GetValue(shooter.Drawer);
        observer = new Harmony("aasb.test.cross-level-forward-lean");
        MethodInfo launch = CombatExtended
            ? AccessTools.GetDeclaredMethods(AccessTools.TypeByName("CombatExtended.ProjectileCE"))
                .Single(m => m.Name == "Launch" && m.GetParameters().Length == 8 && m.GetParameters()[1].ParameterType == typeof(Vector2))
            : AccessTools.Method(typeof(Projectile), nameof(Projectile.Launch), new[] { typeof(Thing), typeof(Vector3),
                typeof(LocalTargetInfo), typeof(LocalTargetInfo), typeof(ProjectileHitFlags), typeof(bool), typeof(Thing), typeof(ThingDef) });
        active = this;
        observer.Patch(launch, postfix: new HarmonyMethod(typeof(CrossLevelFireLeanScenario), nameof(Launched))
            { priority = Priority.Last });
        InstallBeamObservers();
        CrossLevelFireShow.Daylight(true);
    }

    private void InstallBeamObservers()
    {
        if (CombatExtended)
        {
            Type projectile = AccessTools.TypeByName("CombatExtended.ProjectileCE");
            Type laser = AccessTools.TypeByName("CombatExtended.Lasers.LaserBeamCE");
            observer.Patch(AccessTools.DeclaredMethod(projectile, "RayCast"),
                prefix: new HarmonyMethod(typeof(CrossLevelFireLeanScenario), nameof(ScatterCE)) { priority = Priority.First });
            observer.Patch(AccessTools.DeclaredMethod(laser, "SpawnBeam"),
                prefix: new HarmonyMethod(typeof(CrossLevelFireLeanScenario), nameof(CEVisual)));
            observer.Patch(AccessTools.DeclaredMethod(laser, "Impact", new[] { typeof(Thing), typeof(Vector3) }),
                prefix: new HarmonyMethod(typeof(CrossLevelFireLeanScenario), nameof(BeamImpact)));
        }
        else
        {
            observer.Patch(AccessTools.DeclaredMethod(typeof(Projectile), nameof(Projectile.Launch), new[]
            {
                typeof(Thing), typeof(Vector3), typeof(LocalTargetInfo), typeof(LocalTargetInfo),
                typeof(ProjectileHitFlags), typeof(bool), typeof(Thing), typeof(ThingDef)
            }), prefix: new HarmonyMethod(typeof(CrossLevelFireLeanScenario), nameof(ScatterVanilla))
                { priority = Priority.First });
            observer.Patch(AccessTools.Method(typeof(MoteMaker), nameof(MoteMaker.MakeInteractionOverlay),
                new[] { typeof(ThingDef), typeof(TargetInfo), typeof(TargetInfo), typeof(Vector3), typeof(Vector3) }),
                prefix: new HarmonyMethod(typeof(CrossLevelFireLeanScenario), nameof(VanillaVisual)));
            observer.Patch(AccessTools.DeclaredMethod(typeof(Projectile), "Impact"),
                prefix: new HarmonyMethod(typeof(CrossLevelFireLeanScenario), nameof(BeamImpact)));
        }
    }

    private static void ScatterVanilla(Projectile __instance, Thing launcher,
        ref LocalTargetInfo usedTarget, ref ProjectileHitFlags hitFlags)
    {
        if (active?.scatterBeam == true && launcher == active.beamShooter && __instance is Beam)
        {
            usedTarget = new IntVec3(61, 0, 24);
            hitFlags = ProjectileHitFlags.NonTargetWorld;
        }
    }

    private static void ScatterCE(Thing __0, Vector2 __2, ref float __3, ref float __4, float __5)
    {
        if (active?.scatterBeam != true || __0 != active.beamShooter)
            return;
        // Point the actual ray north into the deck while the nominal shot still aims south.
        __4 = 0f;
        __3 = Mathf.Atan2(-__5, 1.249f);
    }

    private static void CEVisual(Vector3 b)
    {
        if (active?.scatterBeam == true)
        {
            active.beamVisualEnd = b;
            active.beamVisualSeen = true;
        }
    }

    private static void VanillaVisual(TargetInfo B, Vector3 offsetB)
    {
        if (active?.scatterBeam == true)
        {
            active.beamVisualEnd = B.Cell.ToVector3Shifted() + offsetB;
            active.beamVisualSeen = true;
        }
    }

    private static void BeamImpact(Thing __instance)
    {
        if (active?.scatterBeam == true)
            active.beamImpactCell = __instance.Position;
    }

    private static void Launched(Thing __instance, Thing __0)
    {
        if (active == null || __0 != active.shooter)
            return;
        active.rounds.Add(__instance);
        if (active.CombatExtended)
            CeRecorder.Track(__instance);
    }

    public override bool AdvanceNative(Context c)
    {
        frames++;
        switch (stage)
        {
            case 0:
                CrossLevelFireShow.CloseDialogs(always: true);
                CrossLevelFireShow.ViewLevel(c.Map, 1);
                Find.CameraDriver.SetRootPosAndSize(new Vector3(58.5f, 0f, 87f), 7f);
                c.Check("lip is supported and its cardinal neighbor is open air",
                    Lip.Standable(c.Map) && c.Map.terrainGrid.TerrainAt(Edge).defName == "AB_OpenAir");
                c.Check("the nominal center ray is refused in both directions",
                    !CrossLevelSol.Solve(c.Map, Lip, Target, 40f).valid
                    && !CrossLevelSol.Solve(c.Map, Target, Lip, 40f).valid);
                c.Check("one tile back cannot start the shot", !verb.TryStartCastOn(target));
                stage++;
                frames = 0;
                return false;
            case 1:
                if (frames < 30)
                    return false;
                Capture(c, "00-back-control");
                CrossLevelFireShow.Park(shooter, Lip);
                shooter.jobs.StartJob(JobMaker.MakeJob(JobDefOf.Wait_Combat, 60000), JobCondition.InterruptForced);
                stage++;
                frames = 0;
                return false;
            case 2:
                if (frames < 20)
                    return false;
                Capture(c, "01-lip-standing");
                bool line = verb.TryFindShootLineFromTo(Lip, target, out ShootLine shootLine);
                c.Check("the lip uses the adjacent air cell for the shoot line", line && shootLine.Source == Edge,
                    new { source = shootLine.Source.ToString(), destination = shootLine.Dest.ToString() });
                CheckRange(c);
                if (CombatExtended)
                    CeRecorder.ZeroDispersion = true;
                injuriesBefore = target.health.hediffSet.hediffs.Count;
                c.Check("actual cast enters pawn warmup", verb.TryStartCastOn(target)
                    && shooter.stances.curStance is Stance_Warmup);
                startedAt = Find.TickManager.TicksGame;
                stage++;
                frames = 0;
                return false;
            case 3:
                largestLean = Mathf.Max(largestLean, -leaner.LeanOffset.z);
                if (frames % 3 == 0 || rounds.Any(r => r.Spawned))
                    Capture(c, "02-shot-" + frames.ToString("000"));
                if (rounds.Count >= 2 && rounds.All(r => !r.Spawned) || frames >= 260)
                {
                    CheckShots(c);
                    CrossLevelFireShow.ViewLevel(c.Map, 0);
                    Find.CameraDriver.SetRootPosAndSize(Target.ToVector3Shifted(), 7f);
                    stage++;
                    frames = 0;
                }
                return false;
            case 4:
                if (frames < 20)
                    return false;
                Capture(c, "03-lower-impact");
                CheckCorner(c);
                frames = 0;
                stage++;
                return false;
            case 5:
                if (cornerRound?.Spawned == true && frames < 100)
                    return false;
                c.Check("the second corner ray launches south and crosses to the target band",
                    CrossedDown(cornerRound),
                    new { path = CombatExtended ? CeRecorder.Path(cornerRound) : VRec.Path(cornerRound) });
                CheckSideLean(c, airSide: false);
                frames = 0;
                stage++;
                return false;
            case 6:
                if (sideRound?.Spawned == true && frames < 100)
                    return false;
                c.Check("the ordinary side-lean shot still crosses into the target band", CrossedDown(sideRound),
                    new { path = CombatExtended ? CeRecorder.Path(sideRound) : VRec.Path(sideRound) });
                CheckSideLean(c, airSide: true);
                frames = 0;
                stage++;
                return false;
            case 7:
                if (sideRound?.Spawned == true && frames < 100)
                    return false;
                c.Check("the ordinary east air-side shot still crosses while aiming due south", CrossedDown(sideRound),
                    new { path = CombatExtended ? CeRecorder.Path(sideRound) : VRec.Path(sideRound) });
                CrossLevelFireShow.ViewLevel(c.Map, 1);
                Find.CameraDriver.SetRootPosAndSize(new Vector3(61.5f, 0f, 85.7f), 7f);
                frames = 0;
                stage++;
                return false;
            case 8:
                if (frames < 20)
                    return false;
                CheckBeam(c);
                CrossLevelFireShow.Capture(c, "beam-floor-miss", "blocked beam endpoint", beamVisualEnd,
                    "beam shooter", beamShooter.DrawPos);
                stage++;
                return true;
            default:
                return true;
        }
    }

    private void Capture(Context c, string frame)
    {
        CrossLevelFireShow.Capture(c, frame, "shooter", shooter.DrawPos, "supported lip",
            Lip.ToVector3Shifted(), "air neighbor", Edge.ToVector3Shifted(), "target",
            target.DrawPos + (stage < 4 ? Vector3.forward * Slot : Vector3.zero));
    }

    private void CheckRange(Context c)
    {
        var type = AccessTools.TypeByName("AsAboveSoBelow.ABCombatV2");
        var solve = AccessTools.GetDeclaredMethods(type).Single(m => m.Name == "TrySolveWithin" && m.GetParameters().Length == 6);
        bool At(float range) => (bool)solve.Invoke(null, new object[] { verb, Lip, new LocalTargetInfo(target), range, 0f, null });
        c.Check("the physical root sets effective range even with a shorter lean ray", !At(2.1f) && At(2.24f));
    }

    private void CheckShots(Context c)
    {
        float muzzleZ = Lip.z + 0.5f - Reach;
        var origins = rounds.Select(r => (CombatExtended ? CeRecorder.Samples(r) : VRec.Samples(r)).First()).ToArray();
        c.Check("the pawn visibly leans half a tile during warmup", largestLean > 0.45f,
            new { largestLean, startedAt });
        c.Check("a live burst uses the 0.499-tile muzzle with no added draw lean",
            rounds.Count >= 2 && origins.All(p => Mathf.Abs(p.z - muzzleZ) < 0.02f),
            new { count = rounds.Count, origins = origins.Select(p => p.ToString("F3")).ToArray() });
        bool hit = rounds.Any(r => CombatExtended ? CeRecorder.ImpactOf(r).hit == target : VRec.ImpactOf(r).hit == target);
        c.Check("a live round crosses the lip the warmup selected and hits below",
            hit && rounds.Any(CrossedDown),
            new { hit, injuryDelta = target.health.hediffSet.hediffs.Count - injuriesBefore,
                trails = rounds.Select(r => CombatExtended ? CeRecorder.Path(r) : VRec.Path(r)).ToArray() });
        if (CombatExtended)
        {
            float height = (float)AccessTools.Property(verb.GetType(), "ShotHeight").GetValue(verb);
            c.Check("CE launches at the supported crouched muzzle height",
                origins.Length > 0 && height < 0.8f && origins.All(p => Mathf.Abs(p.y - height) < 0.01f),
                new { height, origins = origins.Select(p => p.ToString("F3")).ToArray() });
        }
    }

    private bool CrossedDown(Thing round)
    {
        if (round == null)
            return false;
        if (!CombatExtended)
            return VRec.JumpList(round).Any(z => z < -32f);
        var impact = CeRecorder.ImpactOf(round);
        return CeRecorder.JumpList(round).Any(z => z < -32f)
            || (CeRecorder.Samples(round).First().z >= Slot && impact.recorded && impact.at.z < Slot);
    }

    private void CheckCorner(Context c)
    {
        var root = cornerShooter.Position;
        Verb cornerVerb = cornerShooter.equipment.PrimaryEq.PrimaryVerb;
        var west = root + IntVec3.West;
        var south = root + IntVec3.South;
        float fraction = ShotFraction(cornerVerb, root, cornerTarget);
        TerrainDef air = c.Def<TerrainDef>("AB_OpenAir");

        IntVec3 Floor(IntVec3 aim, IntVec3 direction)
        {
            Vector3 muzzle = root.ToVector3Shifted() + direction.ToVector3() * Reach;
            return Vector3.Lerp(muzzle, (aim + IntVec3.North * Slot).ToVector3Shifted(), fraction).ToIntVec3();
        }

        for (int distance = 3; distance <= 12; distance++)
        {
            IntVec3 aim = root - IntVec3.North * Slot + (IntVec3.West + IntVec3.South) * distance;
            var centerFloor = Floor(aim, IntVec3.Zero);
            var westFloor = Floor(aim, IntVec3.West);
            var southFloor = Floor(aim, IntVec3.South);
            if (new[] { centerFloor, westFloor, southFloor }.Distinct().Count() != 3
                || centerFloor == west || centerFloor == south || westFloor == west || westFloor == south)
                continue;

            foreach (var cell in new CellRect(54, 23, 17, 17))
            {
                foreach (var thing in cell.GetThingList(c.Map).ToArray())
                    if (thing.def.Fillage == FillCategory.Full && thing.def.destroyable)
                        thing.Destroy();
                if (c.Map.terrainGrid.TerrainAt(cell).passability == Traversability.Impassable)
                    c.Map.terrainGrid.SetTerrain(cell, TerrainDefOf.Concrete);
            }
            CrossLevelFireShow.Park(cornerTarget, aim);
            foreach (var cell in new[] { west, south, southFloor })
                c.Map.terrainGrid.SetTerrain(cell, air);
            c.Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
            bool hit = cornerVerb.TryFindShootLineFromTo(root, cornerTarget, out ShootLine line);
            c.Check("the corner tries West then uses South when only South crosses an open floor",
                hit && line.Source == south && c.Map.terrainGrid.TerrainAt(centerFloor) != air
                && c.Map.terrainGrid.TerrainAt(westFloor) != air,
                new { fraction, aim = aim.ToString(), source = line.Source.ToString(),
                    center = centerFloor.ToString(), west = westFloor.ToString(), south = southFloor.ToString() });
            cornerRound = CastRound(c.Map, cornerVerb, cornerTarget);
            return;
        }
        c.Check("corner geometry contains two distinct qualifying rays", false, new { fraction });
    }

    private void CheckSideLean(Context c, bool airSide)
    {
        var root = new IntVec3(62, 0, 100);
        var aim = new IntVec3(62, 0, 27);
        var side = root + IntVec3.East;
        Pawn selectedTarget = airSide ? airSideTarget : cornerTarget;
        TerrainDef air = c.Def<TerrainDef>("AB_OpenAir");
        if (airSide)
        {
            CrossLevelFireShow.Park(cornerTarget, new IntVec3(70, 0, 30));
            c.Map.terrainGrid.SetTerrain(side, air);
        }
        else
        {
            CrossLevelFireShow.Park(cornerShooter, root);
            cornerShooter.jobs.StartJob(JobMaker.MakeJob(JobDefOf.Wait_Combat, 60000), JobCondition.InterruptForced);
            GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.Steel), root + IntVec3.South, c.Map);
        }
        CrossLevelFireShow.Park(selectedTarget, aim);
        Verb shotVerb = cornerShooter.equipment.PrimaryEq.PrimaryVerb;
        float fraction = ShotFraction(shotVerb, root, selectedTarget);
        IntVec3 floor = Vector3.Lerp(side.ToVector3Shifted(),
            (aim + IntVec3.North * Slot).ToVector3Shifted(), fraction).ToIntVec3();
        c.Map.terrainGrid.SetTerrain(floor, air);
        c.Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
        bool found = shotVerb.TryFindShootLineFromTo(root, selectedTarget, out ShootLine line);
        c.Check(airSide ? "vanilla's east air-side candidate survives a due-south aim"
                : "an ordinary side lean around a wall still wins from a supported side",
            found && line.Source == side && (c.Map.terrainGrid.TerrainAt(side) == air) == airSide,
            new { source = line.Source.ToString(), floor = floor.ToString(), fraction });
        sideRound = CastRound(c.Map, shotVerb, selectedTarget);
    }

    private float ShotFraction(Verb shotVerb, IntVec3 root, Pawn aim)
    {
        float a = 1f, b = 1f;
        if (CombatExtended)
        {
            var heights = AccessTools.GetDeclaredMethods(AccessTools.TypeByName("AsAboveSoBelow.ABCombatV2"))
                .Single(m => m.Name == "ShotHeights" && m.GetParameters().Length == 6);
            var args = new object[] { shotVerb, new LocalTargetInfo(aim), root, a, b, false };
            heights.Invoke(null, args);
            a = (float)args[3];
            b = (float)args[4];
        }
        return a / (a + 2f - b);
    }

    private Thing CastRound(Map map, Verb shotVerb, Pawn aim)
    {
        if (CombatExtended)
            return CrossLevelFireCEScenario.Cast(map, shotVerb, aim, zeroed: true);
        var before = CrossLevelFireShow.Projectiles(map);
        CrossLevelFireShow.CastShot(shotVerb, aim);
        return CrossLevelFireShow.Projectiles(map).FirstOrDefault(r => !before.Contains(r));
    }

    private void CheckBeam(Context c)
    {
        Verb beam = beamShooter.equipment.PrimaryEq.PrimaryVerb;
        c.Check("the beam repeater refuses the blocked shot from one tile back",
            !beam.TryFindShootLineFromTo(beamShooter.Position, beamTarget, out _));
        CrossLevelFireShow.Park(beamShooter, Lip + IntVec3.East * 3);
        beamShooter.jobs.StartJob(JobMaker.MakeJob(JobDefOf.Wait_Combat, 60000), JobCondition.InterruptForced);
        int before = beamTarget.health.hediffSet.hediffs.Count;
        bool canGoWild = beam.verbProps.canGoWild;
        beam.verbProps.canGoWild = false;
        if (CombatExtended)
            CeRecorder.ZeroDispersion = true;
        try
        {
            scatterBeam = true;
            bool scattered = CrossLevelFireShow.CastShot(beam, beamTarget);
            scatterBeam = false;
            float expectedZ = CombatExtended ? 87.25f : 87.2505f;
            c.Check("a deterministic scattered beam impacts and renders at the first solid tile",
                scattered && beamImpactCell == new IntVec3(61, 0, 87) && beamVisualSeen
                && Mathf.Abs(beamVisualEnd.x - 61.5f) < 0.01f && Mathf.Abs(beamVisualEnd.z - expectedZ) < 0.02f,
                new { scattered, impact = beamImpactCell.ToString(), visual = beamVisualEnd.ToString("F4"), beamVisualSeen });
            c.Check("the target stays unharmed when the scattered beam hits the upper floor",
                beamTarget.health.hediffSet.hediffs.Count == before);
            bool fired = CrossLevelFireShow.CastShot(beam, beamTarget);
            int after = beamTarget.health.hediffSet.hediffs.Count;
            c.Check("the actual beam repeater ray passes the lean opening and hits immediately",
                fired && after > before, new { fired, before, after });
        }
        finally
        {
            scatterBeam = false;
            CeRecorder.ZeroDispersion = false;
            beam.verbProps.canGoWild = canGoWild;
        }
    }

    public override void Assert(Context c) => c.Check("lean exercise completed", stage == 9);

    public override void Teardown(Context c)
    {
        CeRecorder.ZeroDispersion = false;
        CrossLevelFireShow.Daylight(false);
        if (verb != null)
            verb.verbProps.canGoWild = oldCanGoWild;
        observer?.UnpatchAll(observer.Id);
        active = null;
    }
}

public sealed class VanillaCrossLevelFireLeanScenario : CrossLevelFireLeanScenario
{
    protected override bool CombatExtended => false;
    public override string Id => "aasb.cross-level-lean";
}

public sealed class CECrossLevelFireLeanScenario : CrossLevelFireLeanScenario
{
    protected override bool CombatExtended => true;
    public override string Id => "aasb.cross-level-lean-ce";
}

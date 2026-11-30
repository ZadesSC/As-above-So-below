using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Rwtf;
using UnityEngine;
using Verse;

// Cross-floor fire across three levels under Combat Extended (cross-floor ballistics phase 4).
// Build with Tests/CrossLevelFireShow.cs, Tests/CrossLevelFire.cs, Tests/CrossLevelFire3.cs
// (fixture and layout) and Tests/CrossLevelFireCE.cs (CE firing helpers and CeRecorder).
// Same layout as aasb.cross-level-fire-3; CE rounds fly CE's own ballistics, so the floors are
// crossed where CE's line meets them rather than at the vanilla quarter points.
public sealed class CrossLevelFire3CEScenario : Rwtf.Scenario
{
    private const int Slot = ThreeLevel.Slot;
    private static readonly IntVec3 DownShooterCell = new IntVec3(60, 0, 2 * Slot + 22);
    private static readonly IntVec3 DownTargetCell = new IntVec3(60, 0, 6);
    private static readonly IntVec3 UpShooterCell = new IntVec3(70, 0, 6);
    private static readonly IntVec3 UpTargetCell = new IntVec3(70, 0, 2 * Slot + 22);
    private static readonly IntVec3 SolidShooterCell = new IntVec3(105, 0, 2 * Slot + 22);
    private static readonly IntVec3 SolidTargetCell = new IntVec3(105, 0, 6);
    private static readonly IntVec3 FragmentCell = new IntVec3(40, 0, 2 * Slot + 22);
    private static readonly IntVec3 BeltShooterCell = new IntVec3(90, 0, 2 * Slot + 22);
    private static readonly IntVec3 BeltTargetCell = new IntVec3(90, 0, 6);
    private static readonly IntVec3 BroadShooterCell = new IntVec3(120, 0, 2 * Slot + 22);
    private static readonly IntVec3 BroadTargetCell = new IntVec3(120, 0, 4);
    private static readonly IntVec3 BroadshieldCell = new IntVec3(120, 0, 4);

    private Pawn downShooter, downTarget, upShooter, upTarget, solidShooter, solidTarget;
    private Pawn beltShooter, beltTarget, broadShooter, broadTarget;
    private Thing broadshield;
    private readonly List<Func<Context, bool>> steps = new List<Func<Context, bool>>();
    private int stepIndex;
    private bool done, built;

    public override string Id => "aasb.cross-level-fire-3-ce";
    public override string Intent => "Under Combat Extended, a round fired across two levels shifts band twice, a fragment crosses a floor, shields stop rounds after a crossing, and a solid middle floor refuses the shot";
    public override string ProgressionMode => "native-frames-v1";
    public override string EvidenceLevel => "direct-api";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2", "CETeam.CombatExtended", "ludeon.rimworld.royalty" };
    public override string[] RequiredDefs => new[] { "Gun_AssaultRifle", "Fragment_Small", "Apparel_ShieldBelt", "BroadshieldProjector" };
    public override FixtureProvider Fixture => new ThreeLevelFixture();

    public override void Setup(Context c)
    {
        ThreeLevel.Layout(c);
        Pawn Shooter(string name, IntVec3 at) { var p = c.SpawnPawn(name, "Colonist", at, Faction.OfPlayer); CrossLevelFireCEScenario.Arm(c, p, "Gun_AssaultRifle"); p.drafter.Drafted = true; return p; }
        Pawn Target(string name, IntVec3 at) { var p = c.SpawnPawn(name, "Colonist", at, Faction.OfPlayer); p.drafter.Drafted = true; return p; }
        downShooter = Shooter("down-shooter", DownShooterCell);
        downTarget = Target("down-target", DownTargetCell);
        upShooter = Shooter("up-shooter", UpShooterCell);
        upTarget = Target("up-target", UpTargetCell);
        solidShooter = Shooter("solid-shooter", SolidShooterCell);
        solidTarget = Target("solid-target", SolidTargetCell);
        beltShooter = Shooter("belt-shooter", BeltShooterCell);
        beltTarget = Target("belt-target", BeltTargetCell);
        ThreeLevel.WearChargedShieldBelt(c, beltTarget);
        broadShooter = Shooter("broad-shooter", BroadShooterCell);
        broadTarget = Target("broad-target", BroadTargetCell + new IntVec3(0, 0, 2));
        broadshield = ThreeLevel.SpawnBroadshield(c, BroadshieldCell);
        CeRecorder.Install();
    }

    public override bool AdvanceNative(Context c)
    {
        if (done)
            return true;
        if (!built)
        {
            built = true;
            // CE (and some mods) open a force-pausing dialog at startup; the clock would not run.
            var closed = CrossLevelFireShow.CloseDialogs(always: true);
            c.Check("no force-pausing dialog is left open", !Find.WindowStack.Windows.Any(w => w.forcePause), new { closed });
            BuildSteps(c);
            return false;
        }
        while (stepIndex < steps.Count)
        {
            if (!steps[stepIndex](c))
                return false;
            stepIndex++;
        }
        done = true;
        return true;
    }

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

    private static Vector3 End(Thing r)
    {
        var path = CeRecorder.Samples(r);
        return path.Count > 0 ? path[path.Count - 1] : Vector3.zero;
    }

    private static int BandOfZ(float z) => Mathf.FloorToInt(z / Slot);

    private void BuildSteps(Context c)
    {
        // 1. Legality across two levels under CE's real heights: solved down and up, with a
        //    crossing on each floor, in that floor's band; refused through a solid middle floor.
        steps.Add(cc =>
        {
            var down = ThreeLevel.Solve(downShooter.equipment.PrimaryEq.PrimaryVerb, DownShooterCell, downTarget, out _);
            var up = ThreeLevel.Solve(upShooter.equipment.PrimaryEq.PrimaryVerb, UpShooterCell, upTarget, out _);
            var solid = ThreeLevel.Solve(solidShooter.equipment.PrimaryEq.PrimaryVerb, SolidShooterCell, solidTarget, out _);
            bool FloorsOk(object sol)
            {
                var f = ThreeLevel.Floors(sol);
                return ThreeLevel.Valid(sol) && f != null && f.Length == 2 && BandOfZ(f[0].z) == 2 && BandOfZ(f[1].z) == 1;
            }
            cc.Check("CE legality: two levels down is solved, one crossing per floor", FloorsOk(down), ThreeLevel.Describe(down));
            cc.Check("CE legality: two levels up is solved, one crossing per floor", FloorsOk(up), ThreeLevel.Describe(up));
            cc.Check("CE legality: through a solid middle floor it is refused", !ThreeLevel.Valid(solid), ThreeLevel.Describe(solid));
            return true;
        });

        // 2 + 3. Real CE casts (zeroed dispersion): two shifts each, hits.
        steps.Add(Shot("down", cc => CrossLevelFireCEScenario.Cast(cc.Map, downShooter.equipment.PrimaryEq.PrimaryVerb, downTarget, true), (cc, r) =>
        {
            var jumps = CeRecorder.JumpList(r);
            cc.Check("CE down two levels: the real cast's round shifts down twice and hits",
                r != null && jumps.Count == 2 && jumps.All(j => j < 0) && CeRecorder.ImpactOf(r).hit == downTarget,
                new { jumps, hit = CeRecorder.ImpactOf(r).hit?.LabelShort, samples = CeRecorder.Path(r) });
        }));
        steps.Add(Shot("up", cc => CrossLevelFireCEScenario.Cast(cc.Map, upShooter.equipment.PrimaryEq.PrimaryVerb, upTarget, true), (cc, r) =>
        {
            var jumps = CeRecorder.JumpList(r);
            var imp = CeRecorder.ImpactOf(r);
            // The last crossing and the hit can fall in the same tick (the sweep after the
            // crossing finds the target), leaving no sample in band 2: the impact point is.
            bool twice = jumps.Count == 2 || (jumps.Count == 1 && BandOfZ(imp.at.z) == 2);
            cc.Check("CE up two levels: the real cast's round shifts up twice and hits",
                r != null && twice && jumps.All(j => j > 0) && imp.hit == upTarget,
                new { jumps, hit = imp.hit?.LabelShort, impactAt = imp.at.ToString("F2"), samples = CeRecorder.Path(r) });
        }));

        // 4. Through the solid middle floor: refused; a direct launch shifts once and stops at
        //    the middle floor.
        steps.Add(cc =>
        {
            cc.Check("CE solid middle floor: the real cast is refused",
                CrossLevelFireCEScenario.Cast(cc.Map, solidShooter.equipment.PrimaryEq.PrimaryVerb, solidTarget, true) == null);
            return true;
        });
        steps.Add(Shot("solid-direct", cc => CrossLevelFireCEScenario.DirectLaunch(cc.Map, solidShooter, solidTarget), (cc, r) =>
        {
            Vector3 end = End(r);
            cc.Check("CE solid middle floor: a direct launch shifts down once and stops at band 1's floor",
                CeRecorder.Jumps(r) == 1 && BandOfZ(end.z) == 1 && CeRecorder.ImpactOf(r).hit != solidTarget,
                new { end = end.ToString("F2"), hit = CeRecorder.ImpactOf(r).hit?.LabelShort, samples = CeRecorder.Path(r) });
        }));

        // 5. A fragment: CE's small fragment (lerped, as every fragment CE ships), launched as a
        //    blast at the edge of band 2's floor throws it: outward over the open air and 10
        //    degrees down (CE throws a blast's fragments as low as -30 degrees per unit of
        //    height). It falls through band 2's floor plane and crosses down.
        steps.Add(Shot("fragment", cc =>
        {
            var def = cc.Def<ThingDef>("Fragment_Small");
            var frag = (Thing)ThingMaker.MakeThing(def);
            GenSpawn.Spawn(frag, FragmentCell, cc.Map);
            var launch = AccessTools.Method(AccessTools.TypeByName("CombatExtended.ProjectileCE"), "Launch",
                new[] { typeof(Thing), typeof(Vector2), typeof(float), typeof(float), typeof(float), typeof(float), typeof(Thing), typeof(float) });
            float speed = def.projectile.speed * 0.5f;
            launch.Invoke(frag, new object[] { downShooter, new Vector2(FragmentCell.x + 0.5f, FragmentCell.z + 0.1f), -10f * Mathf.Deg2Rad, 180f, 0.3f, speed, frag, -1f });
            CeRecorder.Track(frag);
            return frag;
        }, (cc, r) =>
        {
            var jumps = CeRecorder.JumpList(r);
            Vector3 end = End(r);
            cc.Check("CE fragment: a fragment thrown out over the open air from band 2's floor crosses down through it",
                jumps.Count >= 1 && jumps.All(j => j < 0) && BandOfZ(end.z) < 2,
                new { jumps, end = end.ToString("F2"), samples = CeRecorder.Path(r) });
        }));

        // 6. A shield belt two levels down absorbs the CE round that reaches it.
        float energyBefore = 0f;
        int injuriesBefore = 0;
        steps.Add(Shot("belt", cc =>
        {
            energyBefore = ThreeLevel.ShieldEnergy(beltTarget);
            injuriesBefore = beltTarget.health.hediffSet.hediffs.Count(h => h is Hediff_Injury);
            return CrossLevelFireCEScenario.DirectLaunch(cc.Map, beltShooter, beltTarget);
        }, (cc, r) =>
        {
            float after = ThreeLevel.ShieldEnergy(beltTarget);
            int injuries = beltTarget.health.hediffSet.hediffs.Count(h => h is Hediff_Injury);
            cc.Check("CE shield belt: a round that crossed two floors reaches the target and its shield belt absorbs it (energy spent, no injury)",
                CeRecorder.Jumps(r) == 2 && after < energyBefore && injuries == injuriesBefore,
                new { energyBefore, after, injuriesBefore, injuries, hit = CeRecorder.ImpactOf(r).hit?.LabelShort, samples = CeRecorder.Path(r) });
        }));

        // 7. A broadshield on the ground band, its edge just past where the round enters that
        //    band: the round is stopped at the shield, not at the target inside it.
        int launchTick = 0, broadInjuries = 0;
        steps.Add(Shot("broadshield", cc =>
        {
            launchTick = Find.TickManager.TicksGame;
            broadInjuries = broadTarget.health.hediffSet.hediffs.Count(h => h is Hediff_Injury);
            return CrossLevelFireCEScenario.DirectLaunch(cc.Map, broadShooter, broadTarget);
        }, (cc, r) =>
        {
            int intercepted = ThreeLevel.LastInterceptTick(broadshield);
            Vector3 end = End(r);
            cc.Check("CE broadshield: after crossing into the ground band the round is intercepted by the shield there, and the target is not hit",
                CeRecorder.Jumps(r) == 2 && intercepted >= launchTick && CeRecorder.ImpactOf(r).hit != broadTarget
                && broadTarget.health.hediffSet.hediffs.Count(h => h is Hediff_Injury) == broadInjuries,
                new { launchTick, intercepted, end = end.ToString("F2"), hit = CeRecorder.ImpactOf(r).hit?.LabelShort, samples = CeRecorder.Path(r) });
        }));
    }

    public override void Assert(Context c) => c.Check("the CE three-level checks ran", done);

    public override void AfterReload(Context c)
    {
        var sol = ThreeLevel.Solve(downShooter.equipment.PrimaryEq.PrimaryVerb, DownShooterCell, downTarget, out _);
        c.Check("after reload the CE two-level shot still solves", ThreeLevel.Valid(sol), ThreeLevel.Describe(sol));
    }
}

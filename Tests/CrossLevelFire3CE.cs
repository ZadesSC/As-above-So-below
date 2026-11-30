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
    // Up past a wall: band 1 has a wall at band-local 22, under the edge of band 2's floor
    // strip; the targets stand one cell further on. The up-crossing tick ends past the plane
    // over that wall's cell.
    private static readonly int[] WallColumns = { 150, 153, 156, 159 };
    private static readonly int[] WallShooterZ = { 1, 2, 3, 4 }; // the line meets the plane at band-local 21.3..21.6, short of the wall
    private readonly Pawn[] wallTargets = new Pawn[4];
    // Hand-set ticks for the cell skip and the shield clip (band 1 = z 64..127).
    private sealed class SkipProbe
    {
        public string name; public IntVec3 meetCell, wallCell; public Vector3 last, exact;
        public static readonly SkipProbe Straight = new SkipProbe { name = "straight", meetCell = new IntVec3(165, 0, 85), wallCell = new IntVec3(165, 0, 86), last = new Vector3(165.5f, 1.9f, 85.2f), exact = new Vector3(165.5f, 2.4f, 87.5f) };
        // Direction (0.96, 0.29): the meet point (170.94, 85.33) is in (170, 85); the path enters
        // (171, 85) through its west side at t 0.226 > 0.2, while that cell's corner (171, 85)
        // projects behind the meet point.
        public static readonly SkipProbe Diagonal = new SkipProbe { name = "diagonal", meetCell = new IntVec3(170, 0, 85), wallCell = new IntVec3(171, 0, 85), last = new Vector3(170.5f, 1.9f, 85.2f), exact = new Vector3(172.708f, 2.4f, 85.867f) };
    }

    private sealed class ShieldProbe
    {
        public string name; public IntVec3 shieldCell; public Vector3 last, exact;
        // Up: rises through 2 at z 10.76 over (175, 10); the ground shield (centre z 17.5,
        // radius 4.9) has its edge at z 12.6, which the tick reaches at 13.0.
        public static readonly ShieldProbe Up = new ShieldProbe { name = "up", shieldCell = new IntVec3(175, 0, 17), last = new Vector3(175.5f, 1.9f, 10.2f), exact = new Vector3(175.5f, 2.4f, 13.0f) };
        // Down: falls through 0 at z 77.71 over band 1's open (113, 77); the shield stands on
        // band 1's solid patch at (110, 72), its edge crossed at z 76.2.
        public static readonly ShieldProbe Down = new ShieldProbe { name = "down", shieldCell = new IntVec3(110, 0, 72), last = new Vector3(113.5f, 0.3f, 79.0f), exact = new Vector3(113.5f, -0.4f, 76.0f) };
    }

    private static readonly IntVec3 ShieldShotShooterCell = new IntVec3(180, 0, 2);
    private static readonly IntVec3 ShieldShotTargetCell = new IntVec3(180, 0, 2 * Slot + 23);
    // Edge at z 11.6: past both the meet point (about 10.6) and the end of the crossing tick
    // (about 10.75), so this real shot is a sanity case; the hand-set probe above is the
    // discriminating one (a real tick phase cannot be relied on to end between the two).
    private static readonly IntVec3 GroundShieldCell = new IntVec3(180, 0, 16);
    private static readonly IntVec3 DiagonalShooterCell = new IntVec3(140, 0, 3);
    private static readonly IntVec3 DiagonalTargetCell = new IntVec3(152, 0, 2 * Slot + 23);
    private Pawn shieldShotTarget, diagonalTarget;
    private Thing groundShield;

    private const string ModHarmonyId = "astryl.asabovesobelow";

    private static Thing ProbeRound(Context c, Vector3 last, Vector3 exact)
    {
        var round = CrossLevelFireCEScenario.DirectLaunchFrom(c.Map, Find.CurrentMap.mapPawns.FreeColonistsSpawned.First(p => p.equipment?.Primary != null), new IntVec3((int)last.x, 0, 2), new LocalTargetInfo(new IntVec3((int)exact.x, 0, 20)), null, null);
        var pce = AccessTools.TypeByName("CombatExtended.ProjectileCE");
        AccessTools.Field(pce, "LastPos").SetValue(round, last);
        AccessTools.Field(pce, "exactPosition").SetValue(round, exact);
        AccessTools.Field(pce, "lastShotLine")?.SetValue(round, -1);
        return round;
    }

    /// <summary>Call CE's CheckCellForCollision on the probe's wall cell for a hand-set
    /// up-crossing tick, with or without the mod's prefix. True = CE collided.</summary>
    private static bool ProbeCellSkip(Context c, SkipProbe probe, bool unpatched, out string info)
    {
        var map = c.Map;
        var sync = AccessTools.Field(AccessTools.TypeByName("AsAboveSoBelow.ABSkySync"), "Suspended");
        var wasSync = sync.GetValue(null);
        sync.SetValue(null, true);
        var pce = AccessTools.TypeByName("CombatExtended.ProjectileCE");
        var original = AccessTools.DeclaredMethod(pce, "CheckCellForCollision", new[] { typeof(IntVec3) });
        var prefix = AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.Patch_CE_CheckCellForCollision_ABPastUpCrossing"), "Prefix");
        Thing wall = null;
        TerrainDef floorBefore = null;
        try
        {
            foreach (var t in probe.wallCell.GetThingList(map).ToArray())
                if (!(t is Pawn)) t.Destroy();
            // A floor under the wall (a building on open air drops to the band below).
            floorBefore = map.terrainGrid.TerrainAt(probe.wallCell);
            map.terrainGrid.SetTerrain(probe.wallCell, c.Def<TerrainDef>("AB_RoofSurface"));
            wall = GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.Steel), probe.wallCell, map);
            map.roofGrid.SetRoof(probe.wallCell, RoofDefOf.RoofRockThin);
            var round = ProbeRound(c, probe.last, probe.exact);
            string premise = "roofed=" + probe.wallCell.Roofed(map) + " roof=" + probe.wallCell.GetRoof(map)?.defName + " cover=" + probe.wallCell.GetCover(map)?.def.defName
                + " meetAbove=" + map.terrainGrid.TerrainAt(probe.meetCell + new IntVec3(0, 0, Slot)).defName;
            if (unpatched)
                new Harmony("aasb.test.unpatch").Unpatch(original, HarmonyPatchType.Prefix, ModHarmonyId);
            bool hit;
            try
            {
                hit = (bool)original.Invoke(round, new object[] { probe.wallCell });
            }
            finally
            {
                if (unpatched)
                    new Harmony(ModHarmonyId).Patch(original, prefix: new HarmonyMethod(prefix));
            }
            var exactAfter = (Vector3)AccessTools.Field(pce, "exactPosition").GetValue(round);
            info = premise + " collided=" + hit + " exactAfter=" + exactAfter.ToString("F2") + " destroyed=" + round.Destroyed;
            if (!round.Destroyed)
                round.Destroy();
            return hit;
        }
        finally
        {
            if (wall != null && !wall.Destroyed)
                wall.Destroy();
            map.roofGrid.SetRoof(probe.wallCell, null);
            if (floorBefore != null)
                map.terrainGrid.SetTerrain(probe.wallCell, floorBefore);
            sync.SetValue(null, wasSync);
        }
    }

    /// <summary>Call CE's CheckIntercept for a broadshield and a hand-set crossing tick, with
    /// or without the mod's patch. True = intercepted.</summary>
    private static bool ProbeShield(Context c, ShieldProbe probe, bool unpatched, out string info)
    {
        var map = c.Map;
        var pce = AccessTools.TypeByName("CombatExtended.ProjectileCE");
        var original = AccessTools.GetDeclaredMethods(pce).First(m => m.Name == "CheckIntercept" && m.GetParameters().Length >= 2 && m.GetParameters()[1].ParameterType == typeof(CompProjectileInterceptor));
        var patch = AccessTools.TypeByName("AsAboveSoBelow.Patch_CE_CheckIntercept_ABCrossingTick");
        var shield = ThreeLevel.SpawnBroadshield(c, probe.shieldCell);
        try
        {
            var comp = shield.TryGetComp<CompProjectileInterceptor>();
            var round = ProbeRound(c, probe.last, probe.exact);
            if (unpatched)
                new Harmony("aasb.test.unpatch").Unpatch(original, HarmonyPatchType.All, ModHarmonyId);
            bool hit;
            try
            {
                var args = original.GetParameters().Length == 3 ? new object[] { shield, comp, false } : new object[] { shield, comp };
                hit = (bool)original.Invoke(round, args);
            }
            finally
            {
                if (unpatched)
                    new Harmony(ModHarmonyId).Patch(original, prefix: new HarmonyMethod(AccessTools.Method(patch, "Prefix")),
                        postfix: new HarmonyMethod(AccessTools.Method(patch, "Postfix")), finalizer: new HarmonyMethod(AccessTools.Method(patch, "Finalizer")));
            }
            var exactAfter = (Vector3)AccessTools.Field(pce, "exactPosition").GetValue(round);
            info = "active=" + comp.Active + " intercepted=" + hit + " exactAfter=" + exactAfter.ToString("F2");
            if (!round.Destroyed)
                round.Destroy();
            return hit;
        }
        finally
        {
            if (!shield.Destroyed)
                shield.Destroy();
        }
    }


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
        Pawn Shooter(string name, IntVec3 at) { var p = CrossLevelFireShow.SpawnClean(c, name, at); CrossLevelFireCEScenario.Arm(c, p, "Gun_AssaultRifle"); p.drafter.Drafted = true; return p; }
        Pawn Target(string name, IntVec3 at) { var p = CrossLevelFireShow.SpawnClean(c, name, at); p.drafter.Drafted = true; return p; }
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
        for (int i = 0; i < WallColumns.Length; i++)
        {
            foreach (int z in new[] { Slot + 22, Slot + 23, Slot + 24 })
            {
                // Rock under the strip, as generation leaves it: a natural thin rock roof over
                // band 1's cell (CE's box for it is 2 to 4 high), plus the rock itself at the
                // strip's edge.
                var cell = new IntVec3(WallColumns[i], 0, z);
                foreach (var t in cell.GetThingList(c.Map).ToArray())
                    if (!(t is Pawn)) t.Destroy();
                c.Map.roofGrid.SetRoof(cell, RoofDefOf.RoofRockThin);
                if (z == Slot + 22)
                    GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.Steel), cell, c.Map);
            }
            // One cell further onto the strip than the wall below its edge.
            wallTargets[i] = Target("wall-target-" + i, new IntVec3(WallColumns[i], 0, 2 * Slot + 23));
        }
        shieldShotTarget = Target("shield-shot-target", ShieldShotTargetCell);
        groundShield = ThreeLevel.SpawnBroadshield(c, GroundShieldCell);
        diagonalTarget = Target("diagonal-target", DiagonalTargetCell);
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
            ShowSteps(c);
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
            var unarmed = new[] { downShooter, upShooter, solidShooter, beltShooter, broadShooter }
                .Where(p => p.equipment?.PrimaryEq == null).Select(p => p.LabelShort + " dead=" + p.Dead + " downed=" + p.Downed + " at " + p.PositionHeld).ToArray();
            cc.Check("every shooter still holds its rifle", unarmed.Length == 0, unarmed);
            if (unarmed.Length > 0)
                return true;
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
            // What stands under band 2's floor at the strip's edge (generated): the run that
            // found the past-the-plane sweep bug was stopped there, at (70, 86) in band 1.
            cc.Event("up-under-strip", Enumerable.Range(Slot + 20, 5).Select(z => new IntVec3(UpTargetCell.x, 0, z))
                .Select(cell => cell.z + ": roof " + (cell.GetRoof(cc.Map)?.defName ?? "none") + ", " + string.Join("/", cell.GetThingList(cc.Map).Select(t => t.def.defName))).ToArray());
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

        // 5b. Firing up past a wall that stands in the band below, beyond the crossing: the part
        //     of the crossing tick past the ceiling plane is swept in the band above, so the
        //     wall under the next floor does not stop the round; it hits the target standing on
        //     that floor. Four shooter distances, four tick phases.
        int pastBefore = 0;
        for (int i = 0; i < WallColumns.Length; i++)
        {
            int k = i;
            steps.Add(Shot("past-wall-" + k, cc =>
            {
                if (k == 0)
                    pastBefore = (int)AccessTools.Field(AccessTools.TypeByName("AsAboveSoBelow.ABCEFlight"), "cellsPastUpCrossing").GetValue(null);
                // The premises, at fire time (Fable #45 F1): the wall cell under the strip's
                // edge still has its roof and its wall.
                var wallCell = new IntVec3(WallColumns[k], 0, Slot + 22);
                cc.Check("premise (column " + WallColumns[k] + "): at fire time the cell under the strip's edge is roofed and holds the wall",
                    wallCell.Roofed(cc.Map) && wallCell.GetCover(cc.Map)?.def == ThingDefOf.Wall,
                    new { roof = wallCell.GetRoof(cc.Map)?.defName, cover = wallCell.GetCover(cc.Map)?.def.defName });
                return CrossLevelFireCEScenario.DirectLaunchFrom(cc.Map, upShooter, new IntVec3(WallColumns[k], 0, WallShooterZ[k]), new LocalTargetInfo(wallTargets[k]), null, null);
            }, (cc, r) =>
            {
                var jumps = CeRecorder.JumpList(r);
                var imp = CeRecorder.ImpactOf(r);
                cc.Check("CE up past a wall in the band below (shooter " + WallShooterZ[k] + " out): the round crosses both floors and hits the target, not the wall under its floor",
                    jumps.All(j => j > 0) && imp.hit == wallTargets[k],
                    new { jumps, hit = imp.hit?.LabelShort ?? imp.hit?.def.defName, impactAt = imp.at.ToString("F2"), samples = CeRecorder.Path(r) });
                if (k == WallColumns.Length - 1)
                    cc.Event("past-up-crossing", new { cells = (int)AccessTools.Field(AccessTools.TypeByName("AsAboveSoBelow.ABCEFlight"), "cellsPastUpCrossing").GetValue(null) - pastBefore });
            }));
        }

        // 5c. The up-crossing cell skip, independent of tick phase (Fable #45 F1 and F2). A
        //     round's tick is set by hand: it rises through the ceiling plane over open air
        //     and runs on over a lower-band cell holding a wall (cover about 2 high, so CE
        //     looks into the cell) and a thin rock roof (CE's box from 2 to 4). CE's own
        //     CheckCellForCollision is called on that cell: with the mod's prefix it is skipped
        //     (false); with the prefix unpatched CE impacts the roof (true). Straight along z,
        //     and diagonal, where the cell is entered through its side past the meet point
        //     while one of its corners is behind it.
        steps.Add(cc =>
        {
            foreach (var probe in new[] { SkipProbe.Straight, SkipProbe.Diagonal })
            {
                bool with = ProbeCellSkip(cc, probe, unpatched: false, out string withInfo);
                bool without = ProbeCellSkip(cc, probe, unpatched: true, out string withoutInfo);
                cc.Check("cell skip (" + probe.name + "): a lower-band wall-and-roof cell the tick enters past the up-crossing meet point is skipped by the mod and impacted by CE without it",
                    !with && without && withInfo.Contains("cover=Wall") && withInfo.Contains("roofed=True"), new { withPrefix = withInfo, withoutPrefix = withoutInfo });
            }
            return true;
        });

        // 5d. The shield check of a crossing tick stops at the plane (Fable #45 L2), set by
        //     hand the same way: a broadshield in the band being left whose edge the tick's
        //     path crosses only past the meet point. CE's own CheckIntercept is called: with
        //     the mod's patch it does not intercept; unpatched it does. Up (shield on the
        //     ground band, round already above its floor) and down (shield on a floor of the
        //     band above, round already below it).
        steps.Add(cc =>
        {
            foreach (var probe in new[] { ShieldProbe.Up, ShieldProbe.Down })
            {
                bool with = ProbeShield(cc, probe, unpatched: false, out string withInfo);
                bool without = ProbeShield(cc, probe, unpatched: true, out string withoutInfo);
                cc.Check("shield clip (" + probe.name + "): a shield in the band being left, met only past the crossing's meet point, does not stop the round with the mod and does without it",
                    !with && without, new { withPatch = withInfo, withoutPatch = withoutInfo });
            }
            return true;
        });

        // 5e. A real shot: up from the ground past a broadshield on the ground whose edge is
        //     just beyond where the round rises through the floor above. The round is on the
        //     other side of that floor by then; it reaches its target two floors up.
        int shieldShotLaunch = 0;
        steps.Add(Shot("shield-past-crossing", cc =>
        {
            shieldShotLaunch = Find.TickManager.TicksGame;
            return CrossLevelFireCEScenario.DirectLaunchFrom(cc.Map, upShooter, ShieldShotShooterCell, new LocalTargetInfo(shieldShotTarget), null, null);
        }, (cc, r) =>
        {
            var jumps = CeRecorder.JumpList(r);
            var imp = CeRecorder.ImpactOf(r);
            int intercepted = ThreeLevel.LastInterceptTick(groundShield);
            cc.Check("shield during the crossing: a ground-band broadshield beyond the meet point does not stop a round that has already risen through the floor above; it reaches its target two floors up",
                jumps.All(j => j > 0) && imp.hit == shieldShotTarget && intercepted < shieldShotLaunch,
                new { jumps, hit = imp.hit?.LabelShort ?? imp.hit?.def.defName, intercepted, shieldShotLaunch, samples = CeRecorder.Path(r) });
        }));

        // 5f. A real diagonal up-shot across two floors (photographed under --rendered).
        steps.Add(Shot("diagonal-up", cc => CrossLevelFireCEScenario.DirectLaunchFrom(cc.Map, upShooter, DiagonalShooterCell, new LocalTargetInfo(diagonalTarget), null, null), (cc, r) =>
        {
            var jumps = CeRecorder.JumpList(r);
            var imp = CeRecorder.ImpactOf(r);
            bool twice = jumps.Count == 2 || (jumps.Count == 1 && BandOfZ(imp.at.z) == 2);
            cc.Check("CE diagonal up two levels: the round shifts up twice and hits",
                twice && jumps.All(j => j > 0) && imp.hit == diagonalTarget,
                new { jumps, hit = imp.hit?.LabelShort, impactAt = imp.at.ToString("F2"), samples = CeRecorder.Path(r) });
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

    private void ShowSteps(Context c)
    {
        Func<object[]> marks(IntVec3 shooter, Pawn target) => () => new object[]
        {
            "shooter", shooter.ToVector3Shifted(),
            "target", target.DrawPos
        };
        var diag = new CrossLevelShot("ce3-diagonal-up", 0, new Vector3(146f, 0f, 13f), 11f,
            () => CrossLevelFireCEScenario.DirectLaunchFrom(c.Map, upShooter, DiagonalShooterCell, new LocalTargetInfo(diagonalTarget), null, null) != null,
            marks(DiagonalShooterCell, diagonalTarget), maxFrames: 60);
        var shield = new CrossLevelShot("ce3-shield-crossing", 0, new Vector3(180.5f, 0f, 13f), 11f,
            () => CrossLevelFireCEScenario.DirectLaunchFrom(c.Map, upShooter, ShieldShotShooterCell, new LocalTargetInfo(shieldShotTarget), null, null) != null,
            marks(ShieldShotShooterCell, shieldShotTarget), maxFrames: 60);
        steps.Add(cc => diag.Advance(cc));
        steps.Add(cc => shield.Advance(cc));
    }

    public override void Assert(Context c) => c.Check("the CE three-level checks ran", done);

    public override void AfterReload(Context c)
    {
        var sol = ThreeLevel.Solve(downShooter.equipment.PrimaryEq.PrimaryVerb, DownShooterCell, downTarget, out _);
        c.Check("after reload the CE two-level shot still solves", ThreeLevel.Valid(sol), ThreeLevel.Describe(sol));
    }
}

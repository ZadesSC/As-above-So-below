using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Rwtf;
using UnityEngine;
using Verse;

// Cross-floor fire across THREE levels (cross-floor ballistics phase 4). Build with
// Tests/CrossLevelFireShow.cs and Tests/CrossLevelFire.cs (for VRec); the Combat Extended
// variant is Tests/CrossLevelFire3CE.cs.
//
// Layout (Slot 64, map 192 x 192; band 0 is the ground, band 2 the top):
//   band 2: a floor strip at band-local z 22..25 (z 150..153), open air at local 2..21.
//   band 1: open air at local 2..21 (z 66..85), except a solid floor patch at x 100..110.
//   band 0: open ground at z 2..21.
// A shooter on band 2's strip fires at a target 16 cells out on the ground: the line crosses
// band 2's floor a quarter of the way out and band 1's three quarters of the way out, both
// over open air, so the round shifts down twice. The same shot through the solid patch on
// band 1 is refused. Up is the mirror.
public sealed class ThreeLevelFixture : FixtureProvider
{
    public const int Size = 192;

    public override FixtureContract Contract => new FixtureContract
    {
        Id = "aasb-three-level",
        Version = "1",
        Intent = "Three stacked levels with open air between them for cross-floor fire",
        HorizonTicks = 4000,
        Capabilities = new[] { "generated-map", "environment", "save-reload" },
        Interventions = new[] { "manual-three-band-layout", "controlled-floor-and-roof", "storyteller-disabled", "fixed-weather-temperature", "ambient-wildlife-disabled" },
        Invariants = new Dictionary<string, double> { { "bands", 3 }, { "width", Size } }
    };

    private static Type BandType => AccessTools.TypeByName("AsAboveSoBelow.ABBandMap");
    internal static MapComponent Bands(Map map) => map.components.Single(BandType.IsInstanceOfType);

    public override void Setup(Context c)
    {
        var mod = AccessTools.TypeByName("AsAboveSoBelow.ABMod");
        var settings = AccessTools.Property(mod, "Settings").GetValue(null);
        var multiLevel = AccessTools.Field(settings.GetType(), "multiLevel");
        var previous = multiLevel.GetValue(settings);
        multiLevel.SetValue(settings, false);
        try
        {
            new MapRecipe { Size = Size, Biome = "Desert", Weather = "Clear", Temperature = 21 }.Generate(c);
        }
        finally
        {
            multiLevel.SetValue(settings, previous);
        }
        c.ConfigureEnvironment(new EnvironmentPolicy
        {
            Weather = "Clear", OutdoorC = 21, Storyteller = false,
            RandomDiseases = false, RandomMentalStates = false, SuppressWildlife = true
        });
        AccessTools.Method(BandType, "Setup").Invoke(Bands(c.Map), new object[] { 3, 62, 0 });
        AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABBandedGeneration"), "Carve")
            .Invoke(null, new object[] { c.Map, Bands(c.Map) });
        Bands(c.Map).FinalizeInit();
        c.Map.roofCollapseBuffer.Clear();
        c.Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
    }

    public override void Validate(Context c, string stage)
    {
        bool passed = c.Map.Size.x == Size && (int)AccessTools.Field(BandType, "bandCount").GetValue(Bands(c.Map)) == 3;
        c.Check("three-level fixture " + stage, passed);
        c.Event("fixture-validation", new { stage, supported = true, passed, invariants = Contract.Invariants });
    }
}

/// <summary>The three-level layout and the questions both scenarios ask of the mod.</summary>
public static class ThreeLevel
{
    public const int Slot = 64;
    public const int SolidX0 = 100, SolidX1 = 110;

    /// <summary>Lay out the bands (see the file banner).</summary>
    public static void Layout(Context c)
    {
        var openAir = c.Def<TerrainDef>("AB_OpenAir");
        var floor = c.Def<TerrainDef>("AB_RoofSurface");
        var sync = AccessTools.Field(AccessTools.TypeByName("AsAboveSoBelow.ABSkySync"), "Suspended");
        var previous = sync.GetValue(null);
        sync.SetValue(null, true);
        try
        {
            void Clear(IntVec3 cell, TerrainDef terrain)
            {
                foreach (var thing in cell.GetThingList(c.Map).ToArray())
                {
                    if (thing is Pawn) continue;
                    if (thing.def.destroyable) thing.Destroy();
                    else thing.DeSpawn();
                }
                c.Map.roofGrid.SetRoof(cell, null);
                if (terrain != null)
                    c.Map.terrainGrid.SetTerrain(cell, terrain);
                c.Map.fogGrid.Unfog(cell);
            }
            // Ground everyone can stand on: generation can leave water or other impassable
            // terrain in the strip.
            var ground = c.Def<TerrainDef>("Gravel");
            foreach (var cell in new CellRect(2, 2, 188, 20))
                Clear(cell, ground);
            foreach (var cell in new CellRect(2, Slot + 2, 188, 20))
                Clear(cell, cell.x >= SolidX0 && cell.x <= SolidX1 ? floor : openAir);
            foreach (var cell in new CellRect(2, 2 * Slot + 2, 188, 20))
                Clear(cell, openAir);
            // Band 1 under band 2's strip (band-local 22..25): cleared to plain floor, so what
            // stands beneath the strip's edge is the same every run (Fable #45 F1).
            foreach (var cell in new CellRect(2, Slot + 22, 188, 4))
                Clear(cell, floor);
            foreach (var cell in new CellRect(2, 2 * Slot + 22, 188, 4))
                Clear(cell, floor);
        }
        finally
        {
            sync.SetValue(null, previous);
        }
        c.Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
    }

    /// <summary>The mod's verb-aware legality (ABCombatV2.TrySolve) as a boxed solution.</summary>
    public static object Solve(Verb verb, IntVec3 root, LocalTargetInfo target, out bool ok)
    {
        var m = AccessTools.GetDeclaredMethods(AccessTools.TypeByName("AsAboveSoBelow.ABCombatV2"))
            .First(x => x.Name == "TrySolve" && x.GetParameters().Length == 5);
        var args = new object[] { verb, root, target, null, true };
        ok = (bool)m.Invoke(null, args);
        return args[3];
    }

    public static bool Valid(object sol) => sol != null && (bool)sol.GetType().GetField("valid").GetValue(sol);

    public static IntVec3[] Floors(object sol) => sol == null ? null : (IntVec3[])sol.GetType().GetField("floors").GetValue(sol);

    public static string Describe(object sol)
    {
        if (sol == null) return "null";
        var t = sol.GetType();
        var floors = Floors(sol);
        return "valid=" + Valid(sol) + " opening=" + t.GetField("opening").GetValue(sol) + " entry=" + t.GetField("entry").GetValue(sol)
            + " floors=" + (floors == null ? "null" : string.Join(",", floors.Select(f => f.ToString())));
    }

    public static int Cheb(IntVec3 a, IntVec3 b) => a.IsValid && b.IsValid ? Math.Max(Math.Abs(a.x - b.x), Math.Abs(a.z - b.z)) : 99;

    /// <summary>The smoke walk of the shot report (Patch_ShotReport_ABBandLocalDistance).</summary>
    public static bool SmokeOnLine(Map map, object sol, IntVec3 source, IntVec3 dest)
    {
        var bandsType = AccessTools.TypeByName("AsAboveSoBelow.ABBandMap");
        var bands = ThreeLevelFixture.Bands(map);
        var m = AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.Patch_ShotReport_ABBandLocalDistance"), "SolvedLineHasSmoke");
        return (bool)m.Invoke(null, new object[] { map, bands, sol, source, dest });
    }

    /// <summary>The opening markers the relay holds for <paramref name="map"/>, as
    /// (cell, upper band, lower band).</summary>
    public static List<(IntVec3 cell, int upper, int lower)> Markers(Map map)
    {
        var relay = AccessTools.TypeByName("AsAboveSoBelow.ABCombatRelay");
        var table = AccessTools.Field(relay, "markers").GetValue(null);
        var args = new object[] { map, null };
        var result = new List<(IntVec3, int, int)>();
        if (!(bool)AccessTools.Method(table.GetType(), "TryGetValue").Invoke(table, args) || !(args[1] is IList list))
            return result;
        foreach (var m in list)
        {
            var t = m.GetType();
            result.Add(((IntVec3)AccessTools.Field(t, "opening").GetValue(m), (int)AccessTools.Field(t, "upperBand").GetValue(m), (int)AccessTools.Field(t, "lowerBand").GetValue(m)));
        }
        return result;
    }

    public static void ClearMarkers(Map map)
    {
        var relay = AccessTools.TypeByName("AsAboveSoBelow.ABCombatRelay");
        var table = AccessTools.Field(relay, "markers").GetValue(null);
        var args = new object[] { map, null };
        if ((bool)AccessTools.Method(table.GetType(), "TryGetValue").Invoke(table, args) && args[1] is IList list)
            list.Clear();
    }

    /// <summary>Put a fully charged shield belt on a pawn.</summary>
    public static void WearChargedShieldBelt(Context c, Pawn p)
    {
        var belt = (Apparel)ThingMaker.MakeThing(c.Def<ThingDef>("Apparel_ShieldBelt"));
        p.apparel.Wear(belt, dropReplacedApparel: false);
        var shield = belt.GetComp<CompShield>();
        AccessTools.Field(typeof(CompShield), "energy").SetValue(shield, shield.parent.GetStatValue(StatDefOf.EnergyShieldEnergyMax));
        AccessTools.Field(typeof(CompShield), "ticksToReset").SetValue(shield, -1);
    }

    public static float ShieldEnergy(Pawn p)
    {
        var belt = p.apparel.WornApparel.FirstOrDefault(a => a.def.defName == "Apparel_ShieldBelt");
        return belt == null ? -1f : belt.GetComp<CompShield>().Energy;
    }

    /// <summary>A broadshield projector (Royalty) with no faction: a faction's shield lets
    /// through rounds from launchers not hostile to it, and every shooter here is a colonist.</summary>
    public static Thing SpawnBroadshield(Context c, IntVec3 cell)
    {
        return GenSpawn.Spawn(ThingMaker.MakeThing(c.Def<ThingDef>("BroadshieldProjector")), cell, c.Map);
    }

    public static int LastInterceptTick(Thing t)
    {
        var comp = t?.TryGetComp<CompProjectileInterceptor>();
        return comp == null ? -1 : (int)AccessTools.Field(typeof(CompProjectileInterceptor), "lastInterceptTicks").GetValue(comp);
    }

    public static bool InterceptorActive(Thing t) => t?.TryGetComp<CompProjectileInterceptor>()?.Active ?? false;

    public static void MakeShooter(Context c, Pawn p, string gun)
    {
        CrossLevelFireShow.MakeAbleToShoot(p);
        p.equipment.AddEquipment((ThingWithComps)ThingMaker.MakeThing(c.Def<ThingDef>(gun)));
        p.drafter.Drafted = true;
    }
}

public sealed class CrossLevelFire3Scenario : Rwtf.Scenario
{
    private const int Slot = ThreeLevel.Slot;
    // Down: band 2 (local 22) to the ground (local 6), 16 cells: floors at local 18 and 10.
    private static readonly IntVec3 DownShooterCell = new IntVec3(60, 0, 2 * Slot + 22);
    private static readonly IntVec3 DownTargetCell = new IntVec3(60, 0, 6);
    // Up: the mirror.
    private static readonly IntVec3 UpShooterCell = new IntVec3(70, 0, 6);
    private static readonly IntVec3 UpTargetCell = new IntVec3(70, 0, 2 * Slot + 22);
    // Through band 1's solid patch: refused.
    private static readonly IntVec3 SolidShooterCell = new IntVec3(105, 0, 2 * Slot + 22);
    private static readonly IntVec3 SolidTargetCell = new IntVec3(105, 0, 6);
    // Smoke on band 1's leg of a second down shot.
    private static readonly IntVec3 SmokeShooterCell = new IntVec3(80, 0, 2 * Slot + 22);
    private static readonly IntVec3 SmokeTargetCell = new IntVec3(80, 0, 6);

    // Shields (Royalty loaded): a shield belt on a target two levels down, and a broadshield on
    // the ground whose edge is 2 cells past where a round enters the ground band.
    private static readonly IntVec3 BeltShooterCell = new IntVec3(90, 0, 2 * Slot + 22);
    private static readonly IntVec3 BeltTargetCell = new IntVec3(90, 0, 6);
    private static readonly IntVec3 BroadShooterCell = new IntVec3(120, 0, 2 * Slot + 22);
    private static readonly IntVec3 BroadTargetCell = new IntVec3(120, 0, 6);
    private static readonly IntVec3 BroadshieldCell = new IntVec3(120, 0, 3);

    private Pawn downShooter, downTarget, upShooter, upTarget, solidShooter, solidTarget, smokeShooter, smokeTarget;
    private Pawn beltShooter, beltTarget, broadShooter, broadTarget, showShooter, showTarget, showShieldShooter, showShieldTarget;
    // Photographed under --rendered: a two-level shot seen from the ground, and one stopped by
    // a broadshield on the ground right after its last crossing.
    private static readonly IntVec3 ShowShooterCell = new IntVec3(50, 0, 2 * Slot + 22);
    private static readonly IntVec3 ShowTargetCell = new IntVec3(50, 0, 6);
    private static readonly IntVec3 ShowShieldShooterCell = new IntVec3(140, 0, 2 * Slot + 22);
    private static readonly IntVec3 ShowShieldTargetCell = new IntVec3(140, 0, 5);
    private static readonly IntVec3 ShowShieldCell = new IntVec3(140, 0, 4);
    private Thing broadshield;
    private readonly List<Func<Context, bool>> steps = new List<Func<Context, bool>>();
    private int stepIndex;
    private bool done, built;

    public override string Id => "aasb.cross-level-fire-3";
    public override string Intent => "A vanilla round fired across two levels shifts band twice, at each floor's own crossing, and is refused through a solid middle floor";
    public override string ProgressionMode => "native-frames-v1";
    public override string EvidenceLevel => "direct-api";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2", "ludeon.rimworld.royalty" };
    public override string[] RequiredDefs => new[] { "Bullet_AssaultRifle", "Gun_AssaultRifle", "Apparel_ShieldBelt", "BroadshieldProjector" };
    public override FixtureProvider Fixture => new ThreeLevelFixture();

    public override void Setup(Context c)
    {
        VRec.Install();
        ThreeLevel.Layout(c);
        Pawn Shooter(string name, IntVec3 at) { var p = CrossLevelFireShow.SpawnClean(c, name, at); ThreeLevel.MakeShooter(c, p, "Gun_AssaultRifle"); return p; }
        Pawn Target(string name, IntVec3 at) { var p = CrossLevelFireShow.SpawnClean(c, name, at); p.drafter.Drafted = true; return p; }
        downShooter = Shooter("down-shooter", DownShooterCell);
        downTarget = Target("down-target", DownTargetCell);
        upShooter = Shooter("up-shooter", UpShooterCell);
        upTarget = Target("up-target", UpTargetCell);
        solidShooter = Shooter("solid-shooter", SolidShooterCell);
        solidTarget = Target("solid-target", SolidTargetCell);
        smokeShooter = Shooter("smoke-shooter", SmokeShooterCell);
        smokeTarget = Target("smoke-target", SmokeTargetCell);
        beltShooter = Shooter("belt-shooter", BeltShooterCell);
        beltTarget = Target("belt-target", BeltTargetCell);
        ThreeLevel.WearChargedShieldBelt(c, beltTarget);
        broadShooter = Shooter("broad-shooter", BroadShooterCell);
        broadTarget = Target("broad-target", BroadTargetCell);
        broadshield = ThreeLevel.SpawnBroadshield(c, BroadshieldCell);
        showShooter = Shooter("show-shooter", ShowShooterCell);
        showTarget = Target("show-target", ShowTargetCell);
        showShieldShooter = Shooter("show-shield-shooter", ShowShieldShooterCell);
        showShieldTarget = Target("show-shield-target", ShowShieldTargetCell);
        ThreeLevel.SpawnBroadshield(c, ShowShieldCell);
        c.Check("the fixture has three bands and the layout's floors", (int)AccessTools.Field(AccessTools.TypeByName("AsAboveSoBelow.ABBandMap"), "bandCount").GetValue(ThreeLevelFixture.Bands(c.Map)) == 3
            && c.Map.terrainGrid.TerrainAt(DownShooterCell).defName == "AB_RoofSurface"
            && c.Map.terrainGrid.TerrainAt(new IntVec3(105, 0, Slot + 10)).defName == "AB_RoofSurface"
            && c.Map.terrainGrid.TerrainAt(new IntVec3(60, 0, Slot + 10)).defName == "AB_OpenAir");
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

    private static Thing Cast(Map map, Verb verb, LocalTargetInfo target)
    {
        var before = CrossLevelFireShow.Projectiles(map);
        CrossLevelFireShow.CastShot(verb, target);
        return CrossLevelFireShow.Projectiles(map).FirstOrDefault(t => !before.Contains(t));
    }

    private static Projectile DirectLaunch(Context c, Pawn shooter, Pawn target)
    {
        var p = (Projectile)GenSpawn.Spawn(c.Def<ThingDef>("Bullet_AssaultRifle"), shooter.Position, c.Map);
        p.Launch(shooter, shooter.DrawPos, target, target, ProjectileHitFlags.All);
        VRec.Track(p);
        return p;
    }

    private void BuildSteps(Context c)
    {
        Map map = c.Map;
        object downSol = null, upSol = null;

        // 1. Legality across two levels, down and up: valid, with each floor's own crossing.
        steps.Add(cc =>
        {
            downSol = ThreeLevel.Solve(downShooter.equipment.PrimaryEq.PrimaryVerb, DownShooterCell, downTarget, out _);
            upSol = ThreeLevel.Solve(upShooter.equipment.PrimaryEq.PrimaryVerb, UpShooterCell, upTarget, out _);
            var df = ThreeLevel.Floors(downSol);
            var uf = ThreeLevel.Floors(upSol);
            cc.Check("legality: two levels down through open air is solved, with band 2's floor crossed about a quarter of the way out and band 1's three quarters",
                ThreeLevel.Valid(downSol) && df != null && df.Length == 2
                && ThreeLevel.Cheb(df[0], new IntVec3(60, 0, 2 * Slot + 18)) <= 1 && ThreeLevel.Cheb(df[1], new IntVec3(60, 0, Slot + 10)) <= 1,
                ThreeLevel.Describe(downSol));
            cc.Check("legality: two levels up is solved too, mirrored (floors listed from the upper participant: band 2's a quarter of the way from the target)",
                ThreeLevel.Valid(upSol) && uf != null && uf.Length == 2
                && ThreeLevel.Cheb(uf[0], new IntVec3(70, 0, 2 * Slot + 18)) <= 1 && ThreeLevel.Cheb(uf[1], new IntVec3(70, 0, Slot + 10)) <= 1,
                ThreeLevel.Describe(upSol));
            var solid = ThreeLevel.Solve(solidShooter.equipment.PrimaryEq.PrimaryVerb, SolidShooterCell, solidTarget, out _);
            cc.Check("legality: the same shot through a solid middle floor is refused", !ThreeLevel.Valid(solid), ThreeLevel.Describe(solid));
            return true;
        });

        // 2. The real cast down: one round, shifted down twice, at the two floors' crossings,
        //    hits. The opening markers sit at each floor's own crossing.
        steps.Add(cc => { ThreeLevel.ClearMarkers(cc.Map); return true; });
        steps.Add(Shot("down", cc => Cast(cc.Map, downShooter.equipment.PrimaryEq.PrimaryVerb, downTarget), (cc, r) =>
        {
            var imp = VRec.ImpactOf(r);
            var jumps = VRec.JumpList(r);
            var path = VRec.Samples(r);
            var df = ThreeLevel.Floors(downSol);
            Vector3 end = path.Count > 0 ? path[path.Count - 1] : Vector3.zero;
            // The cast rolls its hit; a missed roll flies a line scattered around the target and
            // still lands on the target's level, beside it (the hit is tested by direct launch).
            cc.Check("down two levels: the real cast's round leaves the shooter on band 2, shifts down twice and reaches the target on the ground",
                r != null && path.Count > 0 && path[0].z >= 2 * Slot && jumps.Count == 2 && jumps.All(j => j < 0)
                && (imp.hit == downTarget || (end.z < Slot && new Vector2(end.x - DownTargetCell.x - 0.5f, end.z - DownTargetCell.z - 0.5f).magnitude < 6f)),
                new { jumps, hit = imp.hit?.LabelShort, end = end.ToString("F2"), path = VRec.Path(r) });
            var marks = ThreeLevel.Markers(cc.Map);
            cc.Check("markers: one per floor, each at that floor's own crossing and seen from the bands on either side of it",
                df != null && marks.Count == 2
                && marks.Any(m => m.cell == df[0] && m.upper == 2 && m.lower == 1) && marks.Any(m => m.cell == df[1] && m.upper == 1 && m.lower == 0),
                new { marks = marks.Select(m => m.cell + " " + m.upper + "/" + m.lower).ToArray(), floors = ThreeLevel.Describe(downSol) });
        }));

        // 3. The real cast up: shifted up twice, hits.
        steps.Add(Shot("up", cc => Cast(cc.Map, upShooter.equipment.PrimaryEq.PrimaryVerb, upTarget), (cc, r) =>
        {
            var imp = VRec.ImpactOf(r);
            var jumps = VRec.JumpList(r);
            var path = VRec.Samples(r);
            Vector3 end = path.Count > 0 ? path[path.Count - 1] : Vector3.zero;
            cc.Check("up two levels: the real cast's round shifts up twice and reaches the target on band 2",
                r != null && jumps.Count == 2 && jumps.All(j => j > 0)
                && (imp.hit == upTarget || (end.z >= 2 * Slot && new Vector2(end.x - UpTargetCell.x - 0.5f, end.z - UpTargetCell.z - 0.5f).magnitude < 6f)),
                new { jumps, hit = imp.hit?.LabelShort, end = end.ToString("F2"), path = VRec.Path(r) });
        }));
        // The hit itself, without the cast's roll: a direct launch at each target hits it.
        steps.Add(Shot("down-direct", cc => DirectLaunch(cc, downShooter, downTarget), (cc, r) =>
        {
            cc.Check("down two levels: a launch that hits its intended target hits it after shifting twice",
                VRec.Jumps(r) == 2 && VRec.ImpactOf(r).hit == downTarget, new { hit = VRec.ImpactOf(r).hit?.LabelShort, path = VRec.Path(r) });
        }));
        steps.Add(Shot("up-direct", cc => DirectLaunch(cc, upShooter, upTarget), (cc, r) =>
        {
            cc.Check("up two levels: a launch that hits its intended target hits it after shifting twice",
                VRec.Jumps(r) == 2 && VRec.ImpactOf(r).hit == upTarget, new { hit = VRec.ImpactOf(r).hit?.LabelShort, path = VRec.Path(r) });
        }));

        // 4. Through the solid middle floor: the cast is refused, and a direct Launch (no
        //    crossing of its own) shifts once and lands on band 1's floor, where its line meets it.
        steps.Add(cc =>
        {
            cc.Check("solid middle floor: the real cast is refused", Cast(cc.Map, solidShooter.equipment.PrimaryEq.PrimaryVerb, solidTarget) == null);
            return true;
        });
        steps.Add(Shot("solid-direct", cc => DirectLaunch(cc, solidShooter, solidTarget), (cc, r) =>
        {
            var path = VRec.Samples(r);
            Vector3 end = path.Count > 0 ? path[path.Count - 1] : Vector3.zero;
            var imp = VRec.ImpactOf(r);
            cc.Check("solid middle floor: a direct launch shifts down once and lands on band 1's floor where its line meets it, not on the ground",
                VRec.Jumps(r) == 1 && end.z >= Slot && end.z < 2 * Slot && Mathf.Abs(end.z - (Slot + 10.5f)) < 1.6f && imp.hit != solidTarget,
                new { end = end.ToString("F2"), hit = imp.hit?.LabelShort, path = VRec.Path(r) });
        }));

        // 5. Smoke: the shot report walks every leg in its own band. Smoke on band 1's leg
        //    (between the two crossings) is found; with none there, nothing is.
        steps.Add(cc =>
        {
            var sol = ThreeLevel.Solve(smokeShooter.equipment.PrimaryEq.PrimaryVerb, SmokeShooterCell, smokeTarget, out _);
            bool clear = ThreeLevel.SmokeOnLine(cc.Map, sol, SmokeShooterCell, SmokeTargetCell);
            var smokeCell = new IntVec3(80, 0, Slot + 14);
            GasUtility.AddGas(smokeCell, cc.Map, GasType.BlindSmoke, 255);
            bool smoky = ThreeLevel.SmokeOnLine(cc.Map, sol, SmokeShooterCell, SmokeTargetCell);
            cc.Check("smoke: smoke on the middle band's leg of a two-level shot is found by the shot report's walk (and none is found without it)",
                ThreeLevel.Valid(sol) && !clear && smoky, new { sol = ThreeLevel.Describe(sol), smokeCell = smokeCell.ToString(), clear, smoky });
            return true;
        });
        ShieldSteps(c);
        ShowSteps(c);
    }


    private void ShieldSteps(Context c)
    {
        // 6. A shield belt on a target two levels down absorbs the round that reaches it.
        float energyBefore = 0f;
        int injuriesBefore = 0;
        steps.Add(Shot("belt", cc =>
        {
            energyBefore = ThreeLevel.ShieldEnergy(beltTarget);
            injuriesBefore = beltTarget.health.hediffSet.hediffs.Count(h => h is Hediff_Injury);
            return DirectLaunch(cc, beltShooter, beltTarget);
        }, (cc, r) =>
        {
            float after = ThreeLevel.ShieldEnergy(beltTarget);
            int injuries = beltTarget.health.hediffSet.hediffs.Count(h => h is Hediff_Injury);
            cc.Check("shield belt: a round that crossed two floors reaches the target and its shield belt absorbs it (energy spent, no injury)",
                VRec.Jumps(r) == 2 && VRec.ImpactOf(r).hit == beltTarget && after < energyBefore && injuries == injuriesBefore,
                new { energyBefore, after, injuriesBefore, injuries, hit = VRec.ImpactOf(r).hit?.LabelShort, path = VRec.Path(r) });
        }));

        // 7. A broadshield on the ground whose edge the round meets 2 cells after it enters the
        //    ground band, in the same 15-tick step as that crossing (as off camera): the
        //    split intercept check meets the shield in the band entered, and the target is
        //    not hit.
        Projectile broadRound = null;
        int launchTick = 0, interceptTickAfterStep = -1, broadInjuries = 0;
        steps.Add(Shot("broadshield", cc =>
        {
            launchTick = Find.TickManager.TicksGame;
            broadInjuries = broadTarget.health.hediffSet.hediffs.Count(h => h is Hediff_Injury);
            broadRound = DirectLaunch(cc, broadShooter, broadTarget);
            var flight = AccessTools.TypeByName("AsAboveSoBelow.ABVanillaFlight");
            var args = new object[] { broadRound, null };
            AccessTools.Method(flight, "TryGetPlan").Invoke(null, args);
            float f = ((List<float>)AccessTools.Field(args[1].GetType(), "fractions").GetValue(args[1]))[1];
            var tick = AccessTools.Method(typeof(Projectile), "TickInterval");
            var tti = AccessTools.Field(typeof(Projectile), "ticksToImpact");
            int start = (int)tti.GetValue(broadRound);
            int crossTick = Mathf.FloorToInt(f * start);
            while (broadRound.Spawned && start - (int)tti.GetValue(broadRound) < crossTick - 5)
                tick.Invoke(broadRound, new object[] { 1 });
            if (broadRound.Spawned)
                tick.Invoke(broadRound, new object[] { 15 });
            interceptTickAfterStep = ThreeLevel.LastInterceptTick(broadshield);
            cc.Event("broadshield-step", new { start, crossTick, shieldActive = ThreeLevel.InterceptorActive(broadshield) });
            return broadRound;
        }, (cc, r) =>
        {
            var path = VRec.Samples(r);
            Vector3 end = path.Count > 0 ? path[path.Count - 1] : Vector3.zero;
            var imp = VRec.ImpactOf(r);
            cc.Check("broadshield: in the 15-tick step that takes a round across the last floor, the shield on the ground band intercepts it (in that step), and the target is not hit",
                VRec.Jumps(r) == 2 && imp.recorded && imp.hit == null && interceptTickAfterStep >= launchTick && broadTarget.health.hediffSet.hediffs.Count(h => h is Hediff_Injury) == broadInjuries,
                new { end = end.ToString("F2"), launchTick, interceptTickAfterStep, hit = imp.hit?.LabelShort, path = VRec.Path(r) });
        }));
    }

    private void ShowSteps(Context c)
    {
        Func<object[]> marks(Pawn shooter, Pawn target) => () => new object[]
        {
            "shooter (top floor)", shooter.DrawPos,
            "shooter seen from the ground", shooter.DrawPos - new Vector3(0f, 0f, 2 * Slot),
            "target (ground)", target.DrawPos
        };
        var two = new CrossLevelShot("three-level-down", 0, new Vector3(50.5f, 0f, 14f), 11f,
            () => { var r = DirectLaunch(c, showShooter, showTarget); return r != null; }, marks(showShooter, showTarget), maxFrames: 60);
        var shield = new CrossLevelShot("three-level-shield", 0, new Vector3(140.5f, 0f, 12f), 11f,
            () => { var r = DirectLaunch(c, showShieldShooter, showShieldTarget); return r != null; }, marks(showShieldShooter, showShieldTarget), maxFrames: 60);
        steps.Add(cc => two.Advance(cc));
        steps.Add(cc => shield.Advance(cc));
    }

    public override void Assert(Context c) => c.Check("the three-level checks ran", done);

    public override void AfterReload(Context c)
    {
        var sol = ThreeLevel.Solve(downShooter.equipment.PrimaryEq.PrimaryVerb, DownShooterCell, downTarget, out _);
        c.Check("after reload the two-level shot still solves", ThreeLevel.Valid(sol), ThreeLevel.Describe(sol));
    }
}

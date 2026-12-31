using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Rwtf;
using UnityEngine;
using Verse;

public sealed class PointDefenseFixture : MortarFlightFixture
{
    public PointDefenseFixture() : base(256) { }

    public override FixtureContract Contract => new FixtureContract
    {
        Id = "aasb-point-defense",
        Version = "1",
        Intent = "Four aligned bands with room for several mortar flights in a row",
        HorizonTicks = 12600,
        Capabilities = new[] { "generated-map", "environment", "save-reload" },
        Interventions = new[] { "manual-four-band-layout", "controlled-flight-columns", "storyteller-disabled",
            "fixed-weather-temperature", "ambient-wildlife-disabled" },
        Invariants = new Dictionary<string, double> { { "bands", 4 }, { "width", 256 } }
    };
}

// Build with MortarFlight.cs and CrossLevelFireShow.cs. Each case lands or loses one stock mortar shell.
public abstract class CePointDefenseCases : Rwtf.Scenario
{
    protected sealed class Case
    {
        public string Name;
        public int TurretBand, AimBand;
        public float Range = 112f;
        // How high the shell is when the turret is switched on. At 20 every shot is steep.
        public float ReadyAt = 20f;
        public Action<Context, IntVec3> Block;
        public bool Miss, HitCheck;
        // Shot spread can miss with every round, so a case that needs a hit may launch more shells.
        public int Shells = 1;
        public Action<Context, Result> Check;
    }

    protected sealed class Result
    {
        public int Rounds, Hits, Fell = -1;
        public bool Landed;
        // The aim points the turret fired at, from its muzzle column: across and up.
        public readonly List<Vector2> Aims = new();
        public object Report => new { Rounds, Hits, Fell, Landed, aims = Aims.Select(a => a.ToString("F1")).ToArray() };
    }

    protected const int Slot = 64;
    private static readonly IntVec3 Aim = new(32, 0, 22);
    private static readonly IntVec3 Muzzle = new(77, 0, 14);
    private static readonly IntVec3 Post = new(42, 0, 22);
    private static readonly Type Projectile = AccessTools.TypeByName("CombatExtended.ProjectileCE");
    private static readonly PropertyInfo Exact = Projectile == null ? null : AccessTools.Property(Projectile, "ExactPosition");
    private static readonly Type Interceptor = AccessTools.TypeByName("CombatExtended.ProjectileCE_CIWS");

    private static CePointDefenseCases observing;
    private Harmony probe;
    private object settings;
    private FieldInfo enableCiws;
    private bool originalSetting, armed, risen;
    private int index, ended, shells;
    private Building mortar, turret;
    private Verb ciws;
    private float originalRange;
    private Thing shell, stray;
    private Result result;
    private readonly HashSet<int> seen = new();

    protected abstract Case[] Cases { get; }

    public override string Intent => "Fire stock CE point defense at mortar shells across floors, with and without a clear line";
    public override string EvidenceLevel => "direct-api";
    public override string ProgressionMode => "native-frames-v1";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2", "CETeam.CombatExtended", "ludeon.rimworld.royalty" };
    public override string[] RequiredDefs => new[] { "Turret_Mortar", "Turret_AutoChargeBlaster", "Shell_HighExplosive" };
    public override FixtureProvider Fixture => new PointDefenseFixture();

    protected static IntVec3 On(IntVec3 cell, int band) => cell + IntVec3.North * (band * Slot);

    protected static void Floor(Context c, IntVec3 center, int radius, string terrain)
    {
        foreach (IntVec3 cell in CellRect.CenteredOn(center, radius))
            c.Map.terrainGrid.SetTerrain(cell, c.Def<TerrainDef>(terrain));
    }

    private static Building Place(Context c, string name, IntVec3 cell, Faction faction)
    {
        ThingDef def = c.Def<ThingDef>(name);
        var building = (Building)GenSpawn.Spawn(ThingMaker.MakeThing(def,
            def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null), cell, c.Map);
        building.SetFaction(faction);
        return building;
    }

    /// <summary>Walls right around the turret.</summary>
    protected static void WallIn(Context c, IntVec3 post)
    {
        CellRect turretCells = GenAdj.OccupiedRect(post, Rot4.North, c.Def<ThingDef>("Turret_AutoChargeBlaster").size);
        foreach (IntVec3 cell in turretCells.ExpandedBy(1).EdgeCells)
            Place(c, "Wall", cell, null);
    }

    private static void Load(Verb verb, ThingDef ammunition)
    {
        ThingComp ammo = verb.EquipmentSource.AllComps.Single(comp => comp.GetType().Name == "CompAmmoUser");
        AccessTools.Method(ammo.GetType(), "ResetAmmoCount").Invoke(ammo, new object[] { ammunition });
    }

    private static void Clear(Context c)
    {
        // The turret's ordinary gun would take a pawn as its target and ignore shells.
        foreach (Pawn pawn in c.Map.mapPawns.AllPawnsSpawned.ToArray())
            pawn.Destroy();
        TerrainDef sand = c.Def<TerrainDef>("Sand");
        TerrainDef air = c.Def<TerrainDef>("AB_OpenAir");
        for (int band = 0; band < 4; band++)
        foreach (IntVec3 column in new CellRect(3, 2, 90, 28))
        {
            IntVec3 cell = On(column, band);
            c.Map.roofGrid.SetRoof(cell, null);
            foreach (Thing thing in cell.GetThingList(c.Map).ToArray())
            {
                if (thing.def.destroyable)
                    thing.Destroy();
                else
                    thing.DeSpawn();
            }
            c.Map.terrainGrid.SetTerrain(cell, band == 0 ? sand : air);
        }
    }

    public override void Setup(Context c)
    {
        settings = AccessTools.Field(AccessTools.TypeByName("CombatExtended.Controller"), "settings").GetValue(null);
        enableCiws = AccessTools.Field(settings.GetType(), "enableCIWS");
        originalSetting = (bool)enableCiws.GetValue(settings);

        Type report = AccessTools.TypeByName("CombatExtended.ShiftVecReport");
        probe = new Harmony("aasb.test." + Id);
        probe.Patch(AccessTools.DeclaredMethod(AccessTools.TypeByName("CombatExtended.Verb_LaunchProjectileCE"), "ShiftTarget",
                new[] { report, typeof(Vector3), typeof(float).MakeByRefType(), typeof(bool), typeof(bool) }),
            prefix: new HarmonyMethod(typeof(CePointDefenseCases), nameof(CaptureAim)));
        probe.Patch(AccessTools.DeclaredMethod(Interceptor, "Impact"),
            prefix: new HarmonyMethod(typeof(CePointDefenseCases), nameof(CaptureHit)));
        observing = this;
        Begin(c);
    }

    private void Begin(Context c)
    {
        Case now = Cases[index];
        Clear(c);
        IntVec3 post = On(Post, now.TurretBand);
        IntVec3 aim = On(Aim, now.AimBand);
        if (now.TurretBand > 0)
            Floor(c, post, 2, "Concrete");
        if (now.AimBand > 0)
            Floor(c, aim, 4, "Concrete");
        now.Block?.Invoke(c, post);

        enableCiws.SetValue(settings, false);
        armed = risen = false;
        shell = stray = null;
        seen.Clear();
        shells = 0;
        result = new Result();
        mortar = Place(c, "Turret_Mortar", Muzzle, Faction.OfPlayer);
        turret = Place(c, "Turret_AutoChargeBlaster", post, Faction.OfMechanoids);
        turret.TryGetComp<CompCanBeDormant>()?.WakeUp();
        c.Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
        ciws = ((CompEquippable)AccessTools.Property(turret.GetType(), "GunCompEq").GetValue(turret)).AllVerbs
            .Single(v => v.GetType().Name == "VerbCIWSProjectile");
        AccessTools.Property(ciws.GetType(), "HoldFire").SetValue(ciws, false);
        Load(ciws, null);
        originalRange = ciws.verbProps.range;
        ciws.verbProps.range = now.Range;
    }

    private void Launch(Context c)
    {
        var verb = (Verb)AccessTools.Property(mortar.GetType(), "AttackVerb").GetValue(mortar);
        Load(verb, c.Def<ThingDef>("Shell_HighExplosive"));
        var before = CrossLevelFireShow.Projectiles(c.Map);
        Rand.PushState(412);
        try
        {
            if (!CrossLevelFireShow.CastShot(verb, On(Aim, Cases[index].AimBand)))
                throw new InvalidOperationException("CE mortar cast refused");
        }
        finally { Rand.PopState(); }
        shell = CrossLevelFireShow.Projectiles(c.Map).Except(before).Single(t => Projectile.IsInstanceOfType(t));
    }

    private static void CaptureAim(Verb __instance, Vector3 __1)
    {
        if (observing is not { } test || __instance != test.ciws)
            return;
        Vector3 muzzle = test.turret.TrueCenter();
        test.result.Aims.Add(new Vector2((__1 - muzzle).MagnitudeHorizontal(), __1.y));
    }

    private static void CaptureHit(Thing __instance, Thing hitThing)
    {
        if (observing is not { } test)
            return;
        if (hitThing != null && hitThing == test.shell)
            test.result.Hits++;
        if (__instance == test.stray)
            test.result.Fell = __instance.Position.z / Slot;
    }

    // A round aimed down past the edge of the turret's floor, with the shell still high above.
    private void LaunchMiss(Context c)
    {
        stray = (Thing)AccessTools.Method(ciws.GetType(), "SpawnProjectile").Invoke(ciws, null);
        GenSpawn.Spawn(stray, turret.Position, c.Map);
        AccessTools.Field(Projectile, "intendedTarget").SetValue(stray, new LocalTargetInfo(shell));
        Vector3 from = turret.TrueCenter();
        AccessTools.Method(Projectile, "Launch", new[] { typeof(Thing), typeof(Vector2), typeof(float), typeof(float),
            typeof(float), typeof(float), typeof(Thing), typeof(float) }).Invoke(stray, new object[]
            { turret, new Vector2(from.x, from.z), -0.1f, 90f, 1f, 165f, ciws.EquipmentSource, 20f });
    }

    // Puts a round and the shell just either side of a storey line, then asks CE whether they meet.
    private void CheckHits(Context c)
    {
        IntVec3 column = new(60, 0, 10);
        MethodInfo collide = AccessTools.DeclaredMethod(Interceptor, "CanCollideWith");
        var shellAt = (Vector3)Exact.GetValue(shell);
        LaunchMiss(c);
        // CE draws a round at its real height only after its first few ticks.
        AccessTools.Field(Projectile, "FlightTicks").SetValue(stray, 60);
        foreach (bool roundAbove in new[] { true, false })
        foreach (bool floor in new[] { false, true })
        {
            c.Map.terrainGrid.SetTerrain(On(column, 2), c.Def<TerrainDef>(floor ? "Concrete" : "AB_OpenAir"));
            Vector3 above = On(column, 2).ToVector3Shifted() + Vector3.up * 0.2f;
            Vector3 below = On(column, 1).ToVector3Shifted() + Vector3.up * 1.8f;
            Exact.SetValue(stray, roundAbove ? above : below);
            Exact.SetValue(shell, roundAbove ? below : above);
            bool hit = (bool)collide.Invoke(stray, new object[] { shell, 0f });
            c.Check($"round {(roundAbove ? "above" : "below")} the shell, {(floor ? "floor" : "open air")} between", hit != floor, new { hit });
        }
        Exact.SetValue(shell, shellAt);
        stray.Destroy();
    }

    public override bool AdvanceNative(Context c)
    {
        CrossLevelFireShow.CloseDialogs(always: true);
        if (ended > 0)
        {
            // Let explosions and spent rounds finish before the floors change.
            if (++ended < 10 || c.Map.listerThings.AllThings.Any(t => t is Explosion || t is Verse.Projectile || Projectile.IsInstanceOfType(t)))
                return false;
            ended = 0;
            if (++index == Cases.Length)
                return true;
            Begin(c);
            return false;
        }

        if (shell == null)
        {
            Launch(c);
            return false;
        }
        if (shell.Spawned)
        {
            float height = ((Vector3)Exact.GetValue(shell)).y + shell.Position.z / Slot * 2f;
            if (!armed && height >= Cases[index].ReadyAt)
            {
                armed = true;
                if (Cases[index].Miss)
                    LaunchMiss(c);
                else if (Cases[index].HitCheck)
                    CheckHits(c);
                else
                    enableCiws.SetValue(settings, true);
            }
            foreach (Thing round in CrossLevelFireShow.Projectiles(c.Map).Where(Interceptor.IsInstanceOfType))
                if (seen.Add(round.thingIDNumber))
                    result.Rounds++;
            risen |= height >= 20f;
            // Under the end of a roof or floor the turret may rightly see the shell land.
            if (!risen || height >= 10f)
                return false;
            result.Landed = true;
        }

        if (result.Hits == 0 && ++shells < Cases[index].Shells)
        {
            enableCiws.SetValue(settings, false);
            armed = risen = result.Landed = false;
            foreach (Thing thing in CrossLevelFireShow.Projectiles(c.Map).ToArray())
                thing.Destroy();
            shell = null;
            return false;
        }

        c.Event("point-defense-case", new { Cases[index].Name, result = result.Report });
        c.Check(Cases[index].Name + ": shell was in the air with the turret ready", armed);
        Cases[index].Check(c, result);
        enableCiws.SetValue(settings, false);
        ciws.verbProps.range = originalRange;
        foreach (Thing thing in CrossLevelFireShow.Projectiles(c.Map).ToArray())
            thing.Destroy();
        // The turret's ordinary gun can destroy the mortar first.
        foreach (Building building in new[] { turret, mortar })
            if (!building.Destroyed)
                building.Destroy();
        ended = 1;
        return false;
    }

    public override void Assert(Context c) => c.Check("every case ran", index == Cases.Length);

    public override void Teardown(Context c)
    {
        observing = null;
        probe?.UnpatchAll(probe.Id);
        if (enableCiws != null)
            enableCiws.SetValue(settings, originalSetting);
        if (ciws != null)
            ciws.verbProps.range = originalRange;
    }

    protected static void Destroyed(Context c, Result r, string what) => c.Check(what, r.Hits > 0 && !r.Landed, r.Report);
    protected static void NotFiredAt(Context c, Result r, string what) => c.Check(what, r.Rounds == 0 && r.Landed, r.Report);
}

public sealed class CePointDefenseReach : CePointDefenseCases
{
    public override string Id => "aasb.ce-point-defense-reach";

    protected override Case[] Cases { get; } =
    {
        new() { Name = "ground turret, ground aim", Shells = 8, Check = (c, r) => Destroyed(c, r, "same floor still works") },
        new() { Name = "floor 1 turret, ground aim", TurretBand = 1, Shells = 8, Check = (c, r) => Destroyed(c, r, "an upper turret stops a shell aimed below it") },
        new() { Name = "ground turret, floor 1 aim", AimBand = 1, Shells = 8, Check = (c, r) => Destroyed(c, r, "a ground turret stops a shell aimed above it") },
        new() { Name = "top turret, ground aim", TurretBand = 3, Shells = 8, Check = (c, r) => Destroyed(c, r, "a top floor turret still works") },
        new() { Name = "missed round", TurretBand = 1, Miss = true,
            Check = (c, r) => c.Check("a missed round falls through open air to the ground", r.Fell == 0, r.Report) },
    };
}

public sealed class CePointDefenseBlocked : CePointDefenseCases
{
    private const float ShortRange = 40f;

    // The walls start one cell from the muzzle, which is about one cell up: a line this low meets them.
    private static bool Low(Vector2 aim) => aim.y < aim.x * 0.9f;

    public override string Id => "aasb.ce-point-defense-blocked";

    protected override Case[] Cases { get; } =
    {
        new() { Name = "floor above", Block = (c, post) => Floor(c, On(post, 1), 6, "Concrete"),
            Check = (c, r) => NotFiredAt(c, r, "a solid floor blocks the shot") },
        new() { Name = "floor two up", Block = (c, post) => Floor(c, On(post, 2), 14, "Concrete"),
            Check = (c, r) => NotFiredAt(c, r, "a solid floor two levels up blocks the shot") },
        new() { Name = "own roof", Block = (c, post) =>
            {
                foreach (IntVec3 cell in CellRect.CenteredOn(post, 6))
                    c.Map.roofGrid.SetRoof(cell, RoofDefOf.RoofConstructed);
            }, Check = (c, r) => NotFiredAt(c, r, "a roof blocks the shot") },
        new() { Name = "top floor roof", TurretBand = 3, Block = (c, post) =>
            {
                foreach (IntVec3 cell in CellRect.CenteredOn(post, 6))
                    c.Map.roofGrid.SetRoof(cell, RoofDefOf.RoofConstructed);
            }, Check = (c, r) => NotFiredAt(c, r, "a roof blocks the shot on the top floor") },
        new() { Name = "low shell, no walls", ReadyAt = 0f,
            Check = (c, r) => c.Check("an open turret takes low shots", r.Aims.Any(Low), r.Report) },
        new() { Name = "low shell, walled in", ReadyAt = 0f, Block = (c, post) => WallIn(c, post),
            Check = (c, r) => c.Check("walls allow only steep shots", r.Aims.Count > 0 && !r.Aims.Any(Low), r.Report) },
        new() { Name = "hit check", HitCheck = true, Check = (c, r) => c.Check("the shell flew on", r.Landed, r.Report) },
        new() { Name = "short range", Range = ShortRange,
            Check = (c, r) => c.Check("range counts height", r.Aims.Count > 0 && r.Aims.All(a => a.magnitude <= ShortRange + 1f), r.Report) },
    };
}

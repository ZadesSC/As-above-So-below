using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Rwtf;
using UnityEngine;
using Verse;

public sealed class MortarFlightFixture : FixtureProvider
{
    public override FixtureContract Contract => new FixtureContract
    {
        Id = "aasb-mortar-flight",
        Version = "1",
        Intent = "Four aligned bands with controlled mortar columns",
        HorizonTicks = 1200,
        Capabilities = new[] { "generated-map", "environment", "save-reload" },
        Interventions = new[] { "manual-four-band-layout", "controlled-flight-columns", "storyteller-disabled",
            "fixed-weather-temperature", "ambient-wildlife-disabled" },
        Invariants = new Dictionary<string, double> { { "bands", 4 }, { "width", 128 } }
    };

    private static Type BandType => AccessTools.TypeByName("AsAboveSoBelow.ABBandMap");
    private static MapComponent Bands(Map map) => map.components.Single(BandType.IsInstanceOfType);

    public override void Setup(Context c)
    {
        var settings = AccessTools.Property(AccessTools.TypeByName("AsAboveSoBelow.ABMod"), "Settings").GetValue(null);
        var above = AccessTools.Field(settings.GetType(), "upperLevels");
        var below = AccessTools.Field(settings.GetType(), "lowerLevels");
        var savedAbove = above.GetValue(settings);
        var savedBelow = below.GetValue(settings);
        try
        {
            above.SetValue(settings, 0);
            below.SetValue(settings, 0);
            new MapRecipe { Size = 128, Biome = "Desert", Weather = "Clear", Temperature = 21 }.Generate(c);
        }
        finally
        {
            above.SetValue(settings, savedAbove);
            below.SetValue(settings, savedBelow);
        }

        c.ConfigureEnvironment(new EnvironmentPolicy
        {
            Weather = "Clear", OutdoorC = 21, Storyteller = false,
            RandomDiseases = false, RandomMentalStates = false, SuppressWildlife = true
        });
        AccessTools.Method(BandType, "Setup").Invoke(Bands(c.Map), new object[] { 4, 30, 0 });
        AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABBandedGeneration"), "Carve")
            .Invoke(null, new object[] { c.Map, Bands(c.Map) });
        Bands(c.Map).FinalizeInit();
        c.RemoveRejectedPawnRelations();
    }

    public override void Validate(Context c, string stage)
    {
        bool passed = c.Map.Size.x == 128 && (int)AccessTools.Field(BandType, "bandCount").GetValue(Bands(c.Map)) == 4;
        c.Check("four-band map at " + stage, passed);
        c.Event("fixture-validation", new { stage, supported = true, passed, invariants = Contract.Invariants });
    }
}

// Build with CrossLevelFireShow.cs.
public sealed class MortarFlightScenario : Rwtf.Scenario
{
    private const int Slot = 32;
    private static IntVec3 At(int x, int z, int band) => new IntVec3(x, 0, z + band * Slot);
    private static readonly System.Reflection.MethodInfo Step = AccessTools.Method(typeof(Projectile), "TickInterval");
    private static readonly System.Reflection.FieldInfo Destination = AccessTools.Field(typeof(Projectile), "destination");
    private static readonly System.Reflection.FieldInfo Countdown = AccessTools.Field(typeof(Projectile), "ticksToImpact");
    private Building_TurretGun lower;
    private Building_TurretGun upper;
    private bool done;

    public override string Id => "aasb.mortar-flight";
    public override string Intent => "Cast mortar shells and exercise native launch, flight and impact across four bands";
    public override string EvidenceLevel => "direct-api";
    public override string ProgressionMode => "native-frames-v1";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };
    public override string[] RequiredDefs => new[] { "Turret_Mortar", "Shell_HighExplosive" };
    public override FixtureProvider Fixture => new MortarFlightFixture();

    public override bool AdvanceNative(Context c)
    {
        lower = PlaceMortar(c, 80, 0);
        upper = PlaceMortar(c, 97, 3);
        lower.gun.TryGetComp<CompChangeableProjectile>().LoadShell(c.Def<ThingDef>("Shell_HighExplosive"), 1);
        IntVec3 aimUp = At(24, 14, 2);
        IntVec3 aimDown = At(24, 14, 0);
        c.Check("minimum range uses the in-band distance",
            !lower.AttackVerb.TryFindShootLineFromTo(lower.Position, At(81, 14, 2), out _));
        IntVec3 muzzleCell = lower.DrawPos.ToIntVec3();
        IntVec3 aboveMuzzle = muzzleCell + IntVec3.North * Slot;
        c.Map.terrainGrid.SetTerrain(aboveMuzzle, c.Def<TerrainDef>("Concrete"));
        c.Check("a floor in the launch column blocks ascent",
            !lower.AttackVerb.TryFindShootLineFromTo(lower.Position, aimUp, out _),
            new { muzzle = muzzleCell.ToString(), terrain = aboveMuzzle.GetTerrain(c.Map).defName,
                overhead = lower.AttackVerb.ProjectileFliesOverhead() });
        c.Map.terrainGrid.SetTerrain(aboveMuzzle, c.Def<TerrainDef>("AB_OpenAir"));

        RunShot(c, "up to solid floor", lower, aimUp, floorBand: 2);
        RunShot(c, "down through two rooftops", upper, aimDown, floorBand: 0);
        RunShot(c, "down stopped by intermediate floor", upper, aimDown, floorBand: 1);
        RunShot(c, "down stopped by thick rock", upper, aimDown, floorBand: 0, thick: true);
        done = true;
        return true;
    }

    private static Building_TurretGun PlaceMortar(Context c, int x, int band)
    {
        for (int b = 0; b < 4; b++)
        {
            foreach (IntVec3 cell in new CellRect(x - 1, 13 + b * Slot, 3, 3))
            {
                Clear(c, cell, c.Def<TerrainDef>(b == band || b == 0 ? "Concrete" : "AB_OpenAir"));
            }
        }
        var def = c.Def<ThingDef>("Turret_Mortar");
        var mortar = (Building_TurretGun)GenSpawn.Spawn(
            ThingMaker.MakeThing(def, def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null),
            At(x, 14, band), c.Map, Rot4.North);
        mortar.SetFaction(Faction.OfPlayer);
        return mortar;
    }

    private static void Clear(Context c, IntVec3 cell, TerrainDef terrain)
    {
        foreach (Thing thing in cell.GetThingList(c.Map).Where(t => t is not Pawn).ToArray())
        {
            if (thing.def.destroyable) thing.Destroy();
            else thing.DeSpawn();
        }
        c.Map.roofGrid.SetRoof(cell, null);
        c.Map.terrainGrid.SetTerrain(cell, terrain);
    }

    private static void RunShot(Context c, string name, Building_TurretGun mortar, IntVec3 aim, int floorBand,
        bool thick = false)
    {
        var ammo = mortar.gun.TryGetComp<CompChangeableProjectile>();
        if (!ammo.Loaded)
            ammo.LoadShell(c.Def<ThingDef>("Shell_HighExplosive"), 1);
        c.Check(name + " has a valid shoot line",
            mortar.AttackVerb.TryFindShootLineFromTo(mortar.Position, aim, out _));
        var before = CrossLevelFireShow.Projectiles(c.Map);
        Vector3 muzzle = mortar.DrawPos;
        bool fired = CrossLevelFireShow.CastShot(mortar.AttackVerb, aim);
        Projectile shell = CrossLevelFireShow.Projectiles(c.Map).Except(before).OfType<Projectile>().Single();
        c.Check(name + " starts at the muzzle and consumes its shell",
            fired && !ammo.Loaded && shell.def.projectile.flyOverhead
            && shell.Position == muzzle.ToIntVec3() && (shell.DrawPos - muzzle).Yto0().sqrMagnitude < 0.0001f);

        Vector3 destination = (Vector3)Destination.GetValue(shell);
        IntVec3 scatter = destination.ToIntVec3();
        int z = scatter.z % Slot;
        int ticks = (int)Countdown.GetValue(shell);
        int expectedTicks = Mathf.CeilToInt((muzzle - destination).magnitude / shell.def.projectile.SpeedTilesPerTick);
        c.Check(name + " uses native flight time and in-band scatter", ticks == expectedTicks
            && z < Slot - 2 && shell.usedTarget.Cell.z / Slot == aim.z / Slot,
            new { ticks, expectedTicks, scatter = shell.usedTarget.Cell.ToString(), aim = aim.ToString() });

        // Build the stack at the scattered cell. A merely aimed-at column must never be breached.
        for (int band = 0; band < 4; band++)
        {
            string terrain = band == 0 || band == floorBand ? "Concrete" : band == 3 ? "AB_OpenAir" : "AB_RoofSurface";
            Clear(c, At(scatter.x, z, band), c.Def<TerrainDef>(terrain));
        }
        bool down = mortar.Position.z / Slot == 3;
        if (down)
        {
            c.Map.roofGrid.SetRoof(At(scatter.x, z, 0), RoofDefOf.RoofConstructed);
            c.Map.roofGrid.SetRoof(At(scatter.x, z, 1), thick ? RoofDefOf.RoofRockThick : RoofDefOf.RoofConstructed);
        }

        try
        {
            int elapsed = 0;
            while (shell.Spawned && elapsed < 240)
            {
                Step.Invoke(shell, new object[] { 1 });
                elapsed++;
                if (elapsed == 1)
                    c.Check(name + " uses the top band for native flight", shell.Spawned && shell.Position.z / Slot == 3);
            }
            IntVec3 landing = At(scatter.x, z, thick ? 1 : floorBand);
            c.Check(name + " resolves at the scattered landing cell on time",
                !shell.Spawned && shell.Position == landing && elapsed == ticks,
                new { actual = shell.Position.ToString(), expected = landing.ToString(), elapsed, ticks });
            if (down)
            {
                c.Check(name + " preserves or breaches the correct roofs",
                    At(scatter.x, z, 0).Roofed(c.Map) == (thick || floorBand > 0)
                    && At(scatter.x, z, 1).Roofed(c.Map) == thick);
            }
        }
        finally
        {
            if (shell.Spawned) shell.Destroy();
        }
    }

    public override void Assert(Context c) => c.Check("all four mortar flights exercised", done);
}

using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Rwtf;
using UnityEngine;
using Verse;

// Build with MortarFlight.cs, MortarTargeting.cs and CrossLevelFireShow.cs. Run with and without Combat Extended.
public sealed class VefShieldScenario : Rwtf.Scenario
{
    private const int Slot = 32;
    private static readonly IntVec3 Center = new(24, 0, 14);
    private static readonly Type Shield = AccessTools.TypeByName("VEF.Apparels.CompShieldField");
    private static readonly Type CeProjectile = AccessTools.TypeByName("CombatExtended.ProjectileCE");
    private static readonly System.Reflection.PropertyInfo Energy = AccessTools.Property(Shield, "Energy");

    public override string Id => "aasb.vef-shield";
    public override string Intent => "Fly mortar shells at Vanilla Expanded shield generators on other floors";
    public override string EvidenceLevel => "direct-api";
    public override string ProgressionMode => "native-frames-v1";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2", "OskarPotocki.VanillaFactionsExpanded.Core", "VanillaExpanded.VFESecurity" };
    public override string[] RequiredDefs => new[] { "VFES_LargeRepulsor", "VFES_SmallRepulsor", "Turret_Mortar" };
    public override FixtureProvider Fixture => new MortarFlightFixture();

    private static IntVec3 At(IntVec3 column, int band) => column + IntVec3.North * (band * Slot);

    public override void Setup(Context c)
    {
        foreach (IntVec3 cell in new CellRect(4, 2, 118, 26))
            for (int band = 0; band < 4; band++)
                MortarFlightScenario.Clear(c, At(cell, band), c.Def<TerrainDef>(band == 0 ? "Concrete" : "AB_OpenAir"));
    }

    private bool done;

    public override bool AdvanceNative(Context c)
    {
        CrossLevelFireShow.CloseDialogs(always: true);
        if (done)
            return !c.Map.listerThings.AllThings.Any(thing => thing is Explosion);
        done = true;
        // Off camera, projectiles advance up to 15 ticks per step. On its own floor the framework
        // scans only a narrow rim, which such a step can jump.
        foreach (string def in CeProjectile == null ? new[] { "VFES_LargeRepulsor", "VFES_SmallRepulsor" } : new[] { "VFES_LargeRepulsor" })
        {
            for (int band = 0; band < 4; band++)
                Incoming(c, def, band, 1);
            for (int band = 0; CeProjectile == null && band < 3; band++)
                Incoming(c, def, band, 15);
        }
        if (CeProjectile == null)
        {
            Outgoing(c);
            CrewInside(c);
        }
        Bullets(c);
        return false;
    }

    private static ThingComp MakeShield(Context c, string def, int band, int north = 0)
    {
        foreach (IntVec3 cell in CellRect.CenteredOn(At(Center, band) + IntVec3.North * north, 2))
            c.Map.terrainGrid.SetTerrain(cell, c.Def<TerrainDef>("Concrete"));
        var generator = (ThingWithComps)GenSpawn.Spawn(c.Def<ThingDef>(def), At(Center, band) + IntVec3.North * north, c.Map);
        generator.SetFaction(Faction.OfMechanoids);
        generator.GetComp<CompPowerTrader>().PowerOn = true;
        ThingComp shield = generator.AllComps.Single(Shield.IsInstanceOfType);
        Energy.SetValue(shield, AccessTools.Property(Shield, "MaxEnergy").GetValue(shield));
        AccessTools.Field(Shield, "active").SetValue(shield, true);
        return shield;
    }

    private static void Remove(Context c, ThingComp shield)
    {
        IntVec3 at = shield.parent.Position;
        shield.parent.Destroy();
        foreach (IntVec3 cell in CellRect.CenteredOn(at, 2))
            c.Map.terrainGrid.SetTerrain(cell, c.Def<TerrainDef>(at.z < Slot ? "Concrete" : "AB_OpenAir"));
    }

    private static Thing Fire(Context c, IntVec3 from, IntVec3 aim, out Building_Turret mortar)
    {
        var def = c.Def<ThingDef>("Turret_Mortar");
        mortar = (Building_Turret)GenSpawn.Spawn(
            ThingMaker.MakeThing(def, def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null), from, c.Map, Rot4.North);
        mortar.SetFaction(Faction.OfPlayer);
        if (CeProjectile == null)
        {
            var shot = (Projectile)GenSpawn.Spawn(c.Def<ThingDef>("Shell_HighExplosive").projectileWhenLoaded, mortar.Position, c.Map);
            shot.Launch(mortar, mortar.DrawPos, aim, aim, ProjectileHitFlags.IntendedTarget);
            return shot;
        }
        MortarTargetingScenario.Load(c, mortar);
        var before = CrossLevelFireShow.Projectiles(c.Map);
        Rand.PushState(412);
        try { CrossLevelFireShow.CastShot(mortar.AttackVerb, aim); }
        finally { Rand.PopState(); }
        return CrossLevelFireShow.Projectiles(c.Map).Except(before).Single();
    }

    /// <summary>Flies the shell with the shield ticking beside it. True when the shield took the hit.</summary>
    private static bool Fly(Thing shell, ThingComp shield, int step, out Vector3 last)
    {
        float before = (float)Energy.GetValue(shield);
        var tick = AccessTools.Method(shell.GetType(), CeProjectile == null ? "TickInterval" : "Tick");
        var exact = AccessTools.Property(shell.GetType(), "ExactPosition");
        last = default;
        for (int i = 0; shell.Spawned && i < 2000; i++)
        {
            tick.Invoke(shell, CeProjectile == null ? new object[] { step } : null);
            last = (Vector3)exact.GetValue(shell);
            // Combat Extended's shells check these shields themselves.
            for (int n = 0; CeProjectile == null && n < step && shell.Spawned; n++)
                shield.CompTick();
        }
        bool hit = (float)Energy.GetValue(shield) < before - 0.2f;
        if (shell.Spawned)
            shell.Destroy();
        return hit;
    }

    private static void Incoming(Context c, string def, int band, int step)
    {
        ThingComp shield = MakeShield(c, def, band);
        Thing shell = Fire(c, new IntVec3(96, 0, 14), Center + IntVec3.East * 2, out var mortar);
        bool hit = Fly(shell, shield, step, out Vector3 last);
        int at = shell.Position.z / Slot;
        float radius = (float)AccessTools.Property(Shield, "ShieldRadius").GetValue(shield);
        var gap = last - At(Center, at).ToVector3Shifted();
        // Combat Extended treats the shield as a sphere. The framework itself ignores height.
        gap.y = CeProjectile == null ? 0f : last.y - 0.5f + (at - band) * 2f;
        c.Check($"{def} on floor {band} stops a shell aimed at the ground, step {step}",
            hit && (CeProjectile != null || at == 3) && Mathf.Abs(gap.magnitude - radius) < (CeProjectile == null ? 1f + step * 0.6f : 0.05f),
            new { hit, cell = shell.Position.ToString(), last = last.ToString("F2"), distance = gap.magnitude, radius });
        mortar.Destroy();
        Remove(c, shield);
    }

    private static void Outgoing(Context c)
    {
        ThingComp shield = MakeShield(c, "VFES_LargeRepulsor", 0);
        // The shell is still inside the circle when its second half, the part these shields stop, begins.
        Thing shell = Fire(c, Center + IntVec3.East * 5, Center + IntVec3.East * 26, out var mortar);
        c.Check("a shell fired from inside the shield leaves it", !Fly(shell, shield, 1, out _) && shell.Position.z < Slot,
            new { cell = shell.Position.ToString() });
        mortar.Destroy();
        Remove(c, shield);
    }

    /// <summary>The muzzle is outside the shield and its operator inside. VEF lets that shell out.</summary>
    private static void CrewInside(Context c)
    {
        var mortar = MortarFlightScenario.PlaceMortar(c, 96, 0);
        foreach (int band in new[] { 0, 3 })
        {
            ThingComp shield = MakeShield(c, "VFES_LargeRepulsor", band);
            IntVec3 stand = At(Center + IntVec3.East * 16, band);
            c.Map.terrainGrid.SetTerrain(stand, c.Def<TerrainDef>("Concrete"));
            Thing crew = MortarFlightScenario.SpawnStructure(c, "Column", stand);
            var shell = (Projectile)GenSpawn.Spawn(c.Def<ThingDef>("Shell_HighExplosive").projectileWhenLoaded, crew.Position, c.Map);
            IntVec3 aim = Center + IntVec3.West * 14;
            shell.Launch(crew, (crew.Position + IntVec3.East * 2).ToVector3Shifted(), aim, aim, ProjectileHitFlags.IntendedTarget,
                equipment: mortar.gun);
            c.Check("a shell whose operator is inside the shield on floor " + band + " passes through it",
                crew.Spawned && !Fly(shell, shield, 1, out _) && shell.Position.z < Slot, new { cell = shell.Position.ToString() });
            crew.Destroy();
            Remove(c, shield);
        }
        mortar.Destroy();
    }

    private static void Bullets(Context c)
    {
        Thing gun = MortarFlightScenario.SpawnStructure(c, "Column", new IntVec3(96, 0, 14));
        // The shield switches itself off when it sees no hostile fire.
        gun.SetFaction(Faction.OfPlayer);
        foreach (Vector3 way in new[] { Vector3.right, Vector3.forward, Vector3.back })
        {
            // From these rows the circle just reaches the next floor's rows on the map.
            ThingComp shield = MakeShield(c, "VFES_LargeRepulsor", 1, north: way == Vector3.back ? 1 : 2);
            Vector3 rim = shield.parent.Position.ToVector3Shifted() + way * 16.4f;
            int band = rim.ToIntVec3().z / Slot;
            bool hit;
            float before = (float)Energy.GetValue(shield);
            Thing bullet;
            if (CeProjectile == null)
            {
                bullet = GenSpawn.Spawn(c.Def<ThingDef>("Bullet_Autopistol"), rim.ToIntVec3(), c.Map);
                ((Projectile)bullet).Launch(gun, rim, rim.ToIntVec3(), rim.ToIntVec3(), ProjectileHitFlags.All);
                shield.CompTick();
                hit = (float)Energy.GetValue(shield) < before;
            }
            else
            {
                bullet = GenSpawn.Spawn(c.Def<ThingDef>("Bullet_556x45mmNATO_FMJ"), rim.ToIntVec3(), c.Map);
                AccessTools.Field(CeProjectile, "launcher").SetValue(bullet, gun);
                AccessTools.Field(CeProjectile, "LastPos").SetValue(bullet, rim + way + Vector3.up);
                AccessTools.Property(CeProjectile, "ExactPosition").SetValue(bullet, rim - way * 0.3f + Vector3.up);
                hit = (bool)AccessTools.Method("CombatExtended.Compatibility.VanillaExpandedFramework:CheckIntercept")
                    .Invoke(null, new object[] { bullet });
            }
            c.Check($"large repulsor on floor 1 {(band == 1 ? "stops" : "ignores")} a bullet on floor {band}, {way}",
                hit == (way == Vector3.right) && (band == 1) == (way == Vector3.right), new { hit, rim = rim.ToString("F1") });
            if (bullet.Spawned)
                bullet.Destroy();
            Remove(c, shield);
        }
        gun.Destroy();
    }

    public override void Assert(Context c) {}
}

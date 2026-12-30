using System;
using HarmonyLib;
using RimWorld;
using Rwtf;
using UnityEngine;
using Verse;

// Build with MortarFlight.cs and CrossLevelFireShow.cs.
public sealed class HighShieldHemisphereScenario : Rwtf.Scenario
{
    private const int Slot = 32;
    private static readonly IntVec3 Center = new(24, 0, 14);
    private static readonly System.Reflection.MethodInfo Step = AccessTools.Method(typeof(Projectile), "TickInterval");
    private static readonly System.Reflection.FieldInfo Destination = AccessTools.Field(typeof(Projectile), "destination");
    private static readonly System.Reflection.FieldInfo Countdown = AccessTools.Field(typeof(Projectile), "ticksToImpact");
    private static readonly System.Reflection.FieldInfo LastHit = AccessTools.Field(typeof(CompProjectileInterceptor), "lastInterceptTicks");

    public override string Id => "aasb.high-shield-hemisphere";
    public override string Intent => "Exercise native high-shield eligibility and banded mortar flight against the shield sphere";
    public override string EvidenceLevel => "direct-api";
    public override string ProgressionMode => "native-frames-v1";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2", "ludeon.rimworld.royalty", "ludeon.rimworld.odyssey" };
    public override string[] RequiredDefs => new[] { "ShieldGeneratorMortar", "ShieldGeneratorBullets", "GravshipShieldGenerator", "Turret_Mortar" };
    public override FixtureProvider Fixture => new MortarFlightFixture();

    private static IntVec3 At(IntVec3 column, int band) => column + IntVec3.North * (band * Slot);

    public override bool AdvanceNative(Context c)
    {
        var mortar = MortarFlightScenario.PlaceMortar(c, 96, 3);
        TestSections(c, mortar);
        RunSameFloor(c, mortar);
        var ground = MortarFlightScenario.PlaceMortar(c, 88, 0);
        // Off camera, projectiles advance up to 15 ticks per step.
        foreach (int step in new[] { 1, 15 })
        {
            RunGroundShield(c, ground, ThingDefOf.ShieldGeneratorMortar, step);
            RunGroundShield(c, ground, c.Def<ThingDef>("GravshipShieldGenerator"), step);
        }
        foreach (int shieldBand in new[] { 2, 3 })
        {
            RunUpperShield(c, ground, shieldBand, targetBand: 0);
            RunUpperShield(c, ground, shieldBand, targetBand: 1);
            RunUpperShield(c, ground, shieldBand, targetBand: shieldBand);
        }

        TestGravshipBullets(c, mortar);

        RunDescent(c, mortar, "intermediate shield intercepts descent in the scattered column",
            ThingDefOf.ShieldGeneratorMortar, 0, blocked: true);
        RunDescent(c, mortar, "lower shield aligns exact and grid impact on the intercepted band",
            ThingDefOf.ShieldGeneratorMortar, 2, blocked: true, shieldBand: 0);
        RunDescent(c, mortar, "low shield leaves overhead descent alone",
            ThingDefOf.ShieldGeneratorBullets, 0, blocked: false);
        RunDescent(c, mortar, "thick roof stops descent above an intermediate high shield",
            ThingDefOf.ShieldGeneratorMortar, 3, blocked: false, thickRoof: true);
        RunDescent(c, mortar, "occupied rooftop stops descent above an intermediate high shield",
            ThingDefOf.ShieldGeneratorMortar, 3, blocked: false, occupiedRooftop: true);
        return true;
    }

    private static CompProjectileInterceptor MakeShield(Context c, ThingDef def, int band)
    {
        var cell = At(Center, band);
        MortarFlightScenario.Clear(c, cell, c.Def<TerrainDef>("Concrete"));
        var thing = GenSpawn.Spawn(def, cell, c.Map);
        thing.SetFaction(Faction.OfMechanoids);
        thing.TryGetComp<CompCanBeDormant>()?.WakeUp();
        var shield = thing.TryGetComp<CompProjectileInterceptor>();
        c.Check("shield begins active", shield.Active);
        return shield;
    }

    private static Projectile Launch(Context c, Building_TurretGun mortar, IntVec3 used, IntVec3 intended,
        string ammo = "Shell_HighExplosive")
    {
        var shellDef = c.Def<ThingDef>(ammo).projectileWhenLoaded;
        var shell = (Projectile)GenSpawn.Spawn(shellDef, mortar.DrawPos.ToIntVec3(), c.Map);
        shell.Launch(mortar, mortar.DrawPos, used, intended, ProjectileHitFlags.IntendedTarget, equipment: mortar.gun);
        return shell;
    }

    private static void TestSections(Context c, Building_TurretGun mortar)
    {
        var high = MakeShield(c, ThingDefOf.ShieldGeneratorMortar, 1);
        var low = MakeShield(c, ThingDefOf.ShieldGeneratorBullets, 2);
        var shell = Launch(c, mortar, At(Center, 3), At(Center, 3));
        try
        {
            float radius = high.Props.radius;
            Vector3 center = high.parent.Position.ToVector3Shifted();
            Vector3 upper = center + Vector3.forward * (2 * Slot);
            float section = Mathf.Sqrt(radius * radius - 16f);
            Vector3 inner = upper + Vector3.right * (section - 0.05f);
            Vector3 outer = upper + Vector3.right * (section + 0.05f);
            Vector3 baseInner = center + Vector3.right * (radius - 0.05f);
            Vector3 baseOuter = center + Vector3.right * (radius + 0.05f);
            c.Check("same-floor high shield intercepts incoming fire", high.CheckIntercept(shell, baseOuter, baseInner));
            c.Check("same-floor high shield leaves outgoing fire alone", !high.CheckIntercept(shell, baseInner, baseOuter));
            c.Check("upper section excludes points inside the base circle", !high.CheckIntercept(shell,
                upper + Vector3.right * (radius + 0.05f), outer));
            c.Check("upper section intercepts incoming fire", high.CheckIntercept(shell, outer, inner));
            c.Check("upper section leaves shots starting inside and going out alone", !high.CheckIntercept(shell, inner, outer));
            c.Check("upper section leaves shots travelling wholly inside alone", !high.CheckIntercept(shell, inner, upper));
            Vector3 lower = center - Vector3.forward * Slot;
            float lowerSection = Mathf.Sqrt(radius * radius - 4f);
            c.Check("lower section excludes points inside the base circle",
                !high.CheckIntercept(shell, lower + Vector3.right * (radius + 0.05f), lower + Vector3.right * (lowerSection + 0.01f)));
            c.Check("lower section intercepts incoming fire", high.CheckIntercept(shell,
                lower + Vector3.right * (lowerSection + 0.05f), lower + Vector3.right * (lowerSection - 0.05f)));
            c.Check("raw seam crossing leaves the high shield alone",
                !high.CheckIntercept(shell, center + new Vector3(20f, 0f, 16f), center + Vector3.forward * 15f));
            high.parent.SetFaction(Faction.OfPlayer);
            c.Check("friendly shot passes through the upper section", !high.CheckIntercept(shell, outer, inner));
            high.parent.SetFaction(Faction.OfMechanoids);
            var empShell = Launch(c, mortar, At(Center, 3), At(Center, 3), "Shell_EMP");
            try
            {
                c.Check("intercepted EMP shell disables the high shield and lets subsequent fire through",
                    high.CheckIntercept(empShell, outer, inner) && !high.Active
                    && !high.CheckIntercept(shell, outer, inner));
            }
            finally
            {
                empShell.Destroy();
            }

            Vector3 lowCenter = low.parent.Position.ToVector3Shifted();
            Vector3 lowOuter = lowCenter + Vector3.right * (low.Props.radius + 0.05f);
            Vector3 lowInner = lowCenter + Vector3.right * (low.Props.radius - 0.05f);
            c.Check("low shield leaves same-floor overhead fire alone", !low.CheckIntercept(shell, lowOuter, lowInner));
            var bullet = (Projectile)GenSpawn.Spawn(c.Def<ThingDef>("Bullet_Autopistol"), mortar.Position, c.Map);
            try
            {
                bullet.Launch(mortar, mortar.DrawPos, mortar.Position, mortar.Position, ProjectileHitFlags.All);
                c.Check("low shield still stops same-floor bullets and high shield leaves bullets alone",
                    low.CheckIntercept(bullet, lowOuter, lowInner) && !high.CheckIntercept(bullet, baseOuter, baseInner));
            }
            finally
            {
                bullet.Destroy();
            }
        }
        finally
        {
            shell.Destroy();
            high.parent.Destroy();
            low.parent.Destroy();
        }
    }

    private static void TestGravshipBullets(Context c, Building_TurretGun mortar)
    {
        var shield = MakeAirShield(c, c.Def<ThingDef>("GravshipShieldGenerator"), 1);
        var bullet = (Projectile)GenSpawn.Spawn(c.Def<ThingDef>("Bullet_Autopistol"), mortar.Position, c.Map);
        bullet.Launch(mortar, mortar.DrawPos, mortar.Position, mortar.Position, ProjectileHitFlags.All);
        Vector3 edge = At(Center, 1).ToVector3Shifted() + Vector3.right * shield.Props.radius;
        Vector3 nudge = Vector3.right * 0.05f, floor = Vector3.forward * Slot;
        c.Check("gravship shield stops bullets on its own floor only", shield.CheckIntercept(bullet, edge + nudge, edge - nudge)
            && !shield.CheckIntercept(bullet, edge + nudge + floor, edge - nudge + floor)
            && !shield.CheckIntercept(bullet, edge + nudge - floor, edge - nudge - floor));
        // The circle reaches into the next floors' rows on the map.
        foreach (Vector3 way in new[] { Vector3.forward, Vector3.back })
        {
            Vector3 rim = At(Center, 1).ToVector3Shifted() + way * shield.Props.radius;
            c.Check("gravship shield ignores a bullet beside it on the map but on floor " + rim.ToIntVec3().z / Slot,
                rim.ToIntVec3().z / Slot != 1 && !shield.CheckIntercept(bullet, rim + way * 0.05f, rim - way * 0.05f));
        }
        bullet.Destroy();
        shield.parent.Destroy();
    }

    private static void RunSameFloor(Context c, Building_TurretGun mortar)
    {
        var shield = MakeShield(c, ThingDefOf.ShieldGeneratorMortar, 3);
        var target = At(Center + IntVec3.East * 3, 3);
        var shell = Launch(c, mortar, target, target);
        int previous = (int)LastHit.GetValue(shield);
        int clock = (int)Countdown.GetValue(shell);
        int elapsed = 0;
        while (shell.Spawned && elapsed < 250)
        {
            Step.Invoke(shell, new object[] { 1 });
            elapsed++;
        }
        c.Check("same-floor mortar ends at the native shield boundary",
            shell.Destroyed && elapsed < clock && (int)LastHit.GetValue(shield) != previous);
        if (shell.Spawned)
            shell.Destroy();
        shield.parent.Destroy();
    }

    /// <summary>A ground shot at a ground shield with floors above is stopped at its flight height.</summary>
    private static void RunGroundShield(Context c, Building_TurretGun mortar, ThingDef def, int step)
    {
        const int impactBand = 3;
        var shield = MakeAirShield(c, def, 0);

        IntVec3 target = Center + IntVec3.East * 3;
        var shell = Launch(c, mortar, target, target);
        int previous = (int)LastHit.GetValue(shield);
        int clock = (int)Countdown.GetValue(shell);
        int elapsed = 0;
        IntVec3 before = shell.Position;
        while (shell.Spawned && elapsed < 250)
        {
            before = shell.Position;
            Step.Invoke(shell, new object[] { step });
            elapsed += step;
        }
        Vector3 contact = shell.ExactPosition;
        float distance = (contact - At(Center, contact.ToIntVec3().z / Slot).ToVector3Shifted()).Yto0().magnitude;
        c.Check(def.defName + " stops a same-floor ground shell at its edge on band " + impactBand + ", step " + step,
            !shell.Spawned && elapsed < clock && (int)LastHit.GetValue(shield) != previous
            && shell.Position.z / Slot == impactBand && contact.ToIntVec3().z / Slot == impactBand
            && Mathf.Abs(distance - shield.Props.radius) < 2f + step * 0.5f,
            new { cell = shell.Position.ToString(), contact = contact.ToString("F3"), distance, elapsed, clock });
        c.Check(def.defName + " impacts in the cell held before the step, step " + step,
            shell.Position.x == before.x && shell.Position.z % Slot == before.z % Slot,
            new { cell = shell.Position.ToString(), before = before.ToString() });
        if (shell.Spawned)
            shell.Destroy();
        shield.parent.Destroy();
    }

    /// <summary>A gravship shield on an upper floor stops shells aimed at its own floor and those below.</summary>
    private static void RunUpperShield(Context c, Building_TurretGun mortar, int shieldBand, int targetBand)
    {
        var shield = MakeAirShield(c, c.Def<ThingDef>("GravshipShieldGenerator"), shieldBand);
        IntVec3 target = At(Center + IntVec3.East * 3, targetBand);
        for (int band = targetBand; band < 4; band++)
            MortarFlightScenario.Clear(c, At(target, band - targetBand), c.Def<TerrainDef>(band == targetBand ? "Concrete" : "AB_OpenAir"));
        var shell = Launch(c, mortar, target, target);
        int previous = (int)LastHit.GetValue(shield);
        for (int elapsed = 0; shell.Spawned && elapsed < 250; elapsed++)
            Step.Invoke(shell, new object[] { 1 });
        bool stopped = (int)LastHit.GetValue(shield) != previous;
        c.Check($"gravship shield on floor {shieldBand} stops a shell aimed at floor {targetBand}",
            !shell.Spawned && stopped && shell.Position.z / Slot == 3,
            new { stopped, cell = shell.Position.ToString() });
        if (shell.Spawned)
            shell.Destroy();
        shield.parent.Destroy();
    }

    private static CompProjectileInterceptor MakeAirShield(Context c, ThingDef def, int band)
    {
        foreach (IntVec3 cell in CellRect.CenteredOn(At(Center, band), 2))
            MortarFlightScenario.Clear(c, cell, c.Def<TerrainDef>("Concrete"));
        var generator = GenSpawn.Spawn(ThingMaker.MakeThing(def, def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null),
            At(Center, band), c.Map);
        generator.SetFaction(Faction.OfMechanoids);
        generator.TryGetComp<CompCanBeDormant>()?.WakeUp();
        var shield = generator.TryGetComp<CompProjectileInterceptor>();
        if (shield.HitPointsMax > 0)
        {
            shield.currentHitPoints = shield.HitPointsMax;
            shield.Activate();
        }
        c.Check($"{def.defName} on floor {band} is active", shield.Active && shield.Props.interceptAirProjectiles
            && generator.Position == At(Center, band));
        return shield;
    }

    private static void RunDescent(Context c, Building_TurretGun mortar, string name,
        ThingDef shieldDef, int terminalBand, bool blocked, bool thickRoof = false, bool occupiedRooftop = false,
        int shieldBand = 1)
    {
        var shield = MakeShield(c, shieldDef, shieldBand);
        Vector3 landing = (Center + new IntVec3(24, 0, 6)).ToVector3Shifted();
        if (shieldBand == 0)
        {
            float radiusSquared = shield.Props.radius * shield.Props.radius;
            float annulus = (Mathf.Sqrt(radiusSquared - 16f) + Mathf.Sqrt(radiusSquared - 4f)) / 2f;
            landing = Center.ToVector3Shifted() + Vector3.right * annulus;
        }
        IntVec3 scatter = landing.ToIntVec3();
        IntVec3 aim = Center + new IntVec3(42, 0, 0);
        for (int band = 0; band < 4; band++)
        {
            string terrain = band == 0 ? "Concrete" : "AB_OpenAir";
            MortarFlightScenario.Clear(c, At(scatter, band), c.Def<TerrainDef>(terrain));
        }
        var topCell = At(scatter, 3);
        if (thickRoof)
            c.Map.roofGrid.SetRoof(topCell, RoofDefOf.RoofRockThick);
        if (occupiedRooftop)
        {
            MortarFlightScenario.SpawnStructure(c, "Column", At(scatter, 2));
            c.Map.terrainGrid.SetTerrain(topCell, c.Def<TerrainDef>("AB_RoofSurface"));
            var occupant = MortarFlightScenario.SpawnStructure(c, "Column", topCell);
            c.Check("roof surface has an occupant", occupant.Spawned && topCell.GetTerrain(c.Map).defName == "AB_RoofSurface");
        }

        var shell = Launch(c, mortar, scatter, aim);
        // Choose a point in the narrow annulus between the top and next cross-sections.
        // Launch applies a fractional offset even to a supplied scattered target cell.
        Destination.SetValue(shell, landing + Vector3.forward * (3 * Slot));
        int clock = (int)Countdown.GetValue(shell);
        int previous = (int)LastHit.GetValue(shield);
        int elapsed = 0;
        while (shell.Spawned && elapsed < 250)
        {
            Step.Invoke(shell, new object[] { 1 });
            elapsed++;
        }

        IntVec3 expected = At(scatter, blocked && shieldBand == 1 ? 3 : terminalBand);
        bool hit = (int)LastHit.GetValue(shield) != previous;
        c.Check(name, shell.Destroyed && hit == blocked && elapsed == clock
            && shell.Position == expected && shell.ExactPosition.ToIntVec3() == expected,
            new { hit, elapsed, clock, finalCell = shell.Position.ToString(), exact = shell.ExactPosition.ToString(), expected = expected.ToString() });
        if (shell.Spawned)
            shell.Destroy();
        if (shield.parent.Spawned)
            shield.parent.Destroy();
    }

    public override void Assert(Context c) {}
}

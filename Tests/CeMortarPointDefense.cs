using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Rwtf;
using UnityEngine;
using Verse;

// Build with MortarFlight.cs and CrossLevelFireShow.cs.
public sealed class CeMortarPointDefense : Rwtf.Scenario
{
    private const int Slot = 64;
    private static readonly IntVec3 Aim = new(32, 0, 22);
    private static readonly IntVec3 Muzzle = new(77, 0, 14);
    private static readonly Type Projectile = AccessTools.TypeByName("CombatExtended.ProjectileCE");
    private static readonly PropertyInfo Exact = Projectile == null ? null : AccessTools.Property(Projectile, "ExactPosition");
    private static readonly Type Interceptor = AccessTools.TypeByName("CombatExtended.ProjectileCE_CIWS");

    private Building mortar, turret;
    private Verb ciws;
    private Thing shell;
    private object settings;
    private FieldInfo enableCiws;
    private bool originalSetting;
    private bool enabled, acquired, firedAloft;

    public override string Id => "aasb.ce-mortar-point-defense";
    public override string Intent => "Exercise the stock CE turret against an already airborne ground-aimed shell";
    public override string EvidenceLevel => "direct-api";
    public override string ProgressionMode => "native-frames-v1";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2", "CETeam.CombatExtended", "ludeon.rimworld.royalty" };
    public override string[] RequiredDefs => new[] { "Turret_Mortar", "Turret_AutoChargeBlaster", "Shell_HighExplosive" };
    public override FixtureProvider Fixture => new MortarFlightFixture(4 * Slot);

    private static Building Place(Context c, string name, IntVec3 cell, Faction faction)
    {
        ThingDef def = c.Def<ThingDef>(name);
        var building = (Building)GenSpawn.Spawn(ThingMaker.MakeThing(def,
            def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null), cell, c.Map);
        building.SetFaction(faction);
        return building;
    }

    private static void Load(Verb verb, ThingDef ammunition)
    {
        ThingComp ammo = verb.EquipmentSource.AllComps.Single(comp => comp.GetType().Name == "CompAmmoUser");
        AccessTools.Method(ammo.GetType(), "ResetAmmoCount").Invoke(ammo, new object[] { ammunition });
    }

    public override void Setup(Context c)
    {
        TerrainDef sand = c.Def<TerrainDef>("Sand");
        TerrainDef air = c.Def<TerrainDef>("AB_OpenAir");
        for (int band = 0; band < 4; band++)
        foreach (IntVec3 column in new CellRect(3, 2, 90, 28))
        {
            IntVec3 cell = column + IntVec3.North * (band * Slot);
            foreach (Thing thing in cell.GetThingList(c.Map).ToArray())
            {
                if (thing is Pawn)
                    continue;
                if (thing.def.destroyable)
                    thing.Destroy();
                else
                    thing.DeSpawn();
            }
            c.Map.roofGrid.SetRoof(cell, null);
            c.Map.terrainGrid.SetTerrain(cell, band == 0 ? sand : air);
        }

        mortar = Place(c, "Turret_Mortar", Muzzle, Faction.OfPlayer);
        turret = Place(c, "Turret_AutoChargeBlaster", Aim + IntVec3.East * 10, Faction.OfMechanoids);
        turret.TryGetComp<CompCanBeDormant>()?.WakeUp();
        c.Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
        c.Check("hostile turret with the top band outside its raw range",
            mortar.Faction.HostileTo(turret.Faction) && (Aim + IntVec3.North * Slot).GetTerrain(c.Map) == air);

        var equipment = (CompEquippable)AccessTools.Property(turret.GetType(), "GunCompEq").GetValue(turret);
        ciws = equipment.AllVerbs.Single(v => v.GetType().Name == "VerbCIWSProjectile");
        c.Check("stock turret cannot reach the top band by raw map distance", 3 * Slot > ciws.verbProps.range);
        Type controller = AccessTools.TypeByName("CombatExtended.Controller");
        settings = AccessTools.Field(controller, "settings").GetValue(null);
        enableCiws = AccessTools.Field(settings.GetType(), "enableCIWS");
        originalSetting = (bool)enableCiws.GetValue(settings);
        enableCiws.SetValue(settings, false);
        AccessTools.Property(ciws.GetType(), "HoldFire").SetValue(ciws, false);
        Load(ciws, null);
    }

    private void Launch(Context c)
    {
        var verb = (Verb)AccessTools.Property(mortar.GetType(), "AttackVerb").GetValue(mortar);
        Load(verb, c.Def<ThingDef>("Shell_HighExplosive"));
        var before = CrossLevelFireShow.Projectiles(c.Map);
        Rand.PushState(412);
        try
        {
            if (!CrossLevelFireShow.CastShot(verb, Aim))
                throw new InvalidOperationException("CE mortar cast refused");
        }
        finally { Rand.PopState(); }
        shell = CrossLevelFireShow.Projectiles(c.Map).Except(before)
            .Single(t => Projectile.IsInstanceOfType(t) && t.def.defName == "Bullet_81mmMortarShell_HE");
    }

    public override bool AdvanceNative(Context c)
    {
        CrossLevelFireShow.CloseDialogs(always: true);
        if (shell == null)
            Launch(c);
        if (!shell.Spawned)
            return !c.Map.listerThings.AllThings.Any(t => t is Explosion);

        int shellBand = shell.Position.z / Slot;
        Vector3 exact = (Vector3)Exact.GetValue(shell);
        if (!enabled && exact.y + shellBand * 2f >= 20f)
        {
            object[] args = { LocalTargetInfo.Invalid };
            MethodInfo select = AccessTools.Method(ciws.GetType(), "TryFindNewTarget");
            c.Check("setting off prevents native CIWS acquisition", !(bool)select.Invoke(ciws, args));
            enableCiws.SetValue(settings, true);
            enabled = true;
            c.Event("ce-ciws-enabled", new { shellBand, height = exact.y + shellBand * 2f });
        }

        if (enabled && shellBand == 3)
        {
            acquired |= ((Building_Turret)turret).CurrentTarget.Thing == shell;
            var defensiveRounds = CrossLevelFireShow.Projectiles(c.Map).Where(projectile =>
                Interceptor.IsInstanceOfType(projectile)
                && ((LocalTargetInfo)AccessTools.Field(Projectile, "intendedTarget").GetValue(projectile)).Thing == shell)
                .ToArray();
            firedAloft |= defensiveRounds.Any(projectile => projectile.Position.z / Slot == 0);
            if (acquired && firedAloft)
            {
                c.Event("ce-ciws-fired", new { shellBand, shell = exact.ToString("F3"), rounds = defensiveRounds.Length });
                foreach (Thing projectile in defensiveRounds)
                    projectile.Destroy();
                shell.Destroy();
                return true;
            }
        }
        return false;
    }

    public override void Assert(Context c) =>
        c.Check("stock turret acquired and fired from the aimed floor while the shell was in band 3",
            enabled && acquired && firedAloft, new { enabled, acquired, firedAloft });

    public override void Teardown(Context c)
    {
        if (enableCiws != null)
            enableCiws.SetValue(settings, originalSetting);
    }
}

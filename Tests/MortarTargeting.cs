using System.Linq;
using HarmonyLib;
using RimWorld;
using Rwtf;
using Verse;

// Build with MortarFlight.cs and CrossLevelFireShow.cs. Run with and without Combat Extended.
public sealed class MortarTargetingScenario : Rwtf.Scenario
{
    private const int Slot = 32;
    private static readonly IntVec3 Site = new(40, 0, 14);

    public override string Id => "aasb.mortar-targeting";
    public override string Intent => "Mortars choosing their own targets skip those under a floor that stops shells";
    public override string EvidenceLevel => "direct-api";
    public override string ProgressionMode => "native-frames-v1";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };
    public override string[] RequiredDefs => new[] { "Turret_Mortar", "Turret_MiniTurret", "Shell_HighExplosive" };
    public override FixtureProvider Fixture => new MortarFlightFixture();

    public override bool AdvanceNative(Context c)
    {
        CrossLevelFireShow.CloseDialogs(always: true);
        for (int band = 0; band < 4; band++)
            foreach (IntVec3 cell in new CellRect(30, 4 + band * Slot, 80, 22))
                MortarFlightScenario.Clear(c, cell, c.Def<TerrainDef>(band == 0 ? "Sand" : "AB_OpenAir"));
        c.Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
        c.Map.fogGrid.ClearAllFog();

        var mortar = Spawn("Turret_Mortar", new IntVec3(90, 0, 14));
        Load(mortar);
        var enemy = PawnGenerator.GeneratePawn(PawnKindDefOf.Pirate,
            Find.FactionManager.AllFactions.First(f => f.HostileTo(Faction.OfPlayer) && f.def.humanlikeFaction));
        GenSpawn.Spawn(enemy, Site, c.Map);

        Check("a target in the open", true);
        Cover("a floor above the target", 1, "Concrete", false);
        Cover("a floor three levels above the target", 3, "Concrete", false);
        Set(Up(1), "Concrete");
        AccessTools.Method(mortar.GetType(), "OrderAttack").Invoke(mortar, new object[] { new LocalTargetInfo(enemy) });
        c.Check("a player can still order fire at a target under a floor", mortar.ForcedTarget.Thing == enemy);
        AccessTools.Method(mortar.GetType(), "ResetForcedTarget").Invoke(mortar, null);
        var gun = Spawn("Turret_MiniTurret", new IntVec3(50, 0, 14));
        c.Check("other turrets still accept a target under a floor", Accepts(gun));
        Set(Up(1), "AB_OpenAir");

        c.Map.roofGrid.SetRoof(Site, RoofDefOf.RoofConstructed);
        Cover("an empty rooftop above the target", 1, "AB_RoofSurface", true);
        Set(Up(1), "AB_RoofSurface");
        var column = MortarFlightScenario.SpawnStructure(c, "Column", Up(1));
        Check("an occupied rooftop above the target", false);
        column.Destroy();
        Set(Up(1), "AB_OpenAir");
        c.Map.roofGrid.SetRoof(Site, RoofDefOf.RoofRockThick);
        Check("a thick roof", false);
        c.Map.roofGrid.SetRoof(Site, null);

        Set(Up(1), "Concrete");
        enemy.Position = Up(1);
        Check("a target on an upper floor", true);
        Cover("a floor above a target on an upper floor", 2, "Concrete", false);
        return true;

        IntVec3 Up(int band) => Site + IntVec3.North * (Slot * band);

        void Set(IntVec3 cell, string terrain) => c.Map.terrainGrid.SetTerrain(cell, c.Def<TerrainDef>(terrain));

        void Cover(string label, int band, string terrain, bool found)
        {
            Set(Up(band), terrain);
            Check(label, found);
            Set(Up(band), "AB_OpenAir");
        }

        void Check(string label, bool found)
        {
            var target = (LocalTargetInfo)AccessTools.Method(mortar.GetType(), "TryFindNewTarget").Invoke(mortar, null);
            c.Check(label + (found ? " is chosen" : " is skipped"), found ? target.Thing == enemy : !target.IsValid,
                new { target = target.ToString() });
        }

        bool Accepts(Building_Turret turret) =>
            (bool)AccessTools.Method(turret.GetType(), "IsValidTarget").Invoke(turret, new object[] { enemy });

        Building_Turret Spawn(string name, IntVec3 cell)
        {
            var def = c.Def<ThingDef>(name);
            var turret = (Building_Turret)GenSpawn.Spawn(ThingMaker.MakeThing(def,
                def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null), cell, c.Map, Rot4.North);
            turret.SetFaction(Faction.OfPlayer);
            return turret;
        }

        void Load(Building_Turret turret)
        {
            var comps = turret.AttackVerb.EquipmentSource.AllComps;
            if (comps.OfType<CompChangeableProjectile>().SingleOrDefault() is { } native)
            {
                native.LoadShell(c.Def<ThingDef>("Shell_HighExplosive"), 1);
                return;
            }
            var ammo = comps.Single(comp => comp.GetType().FullName == "CombatExtended.CompAmmoUser");
            AccessTools.Method(ammo.GetType(), "ResetAmmoCount").Invoke(ammo,
                new object[] { c.Def<ThingDef>("Shell_HighExplosive") });
        }
    }

    public override void Assert(Context c) { }
}

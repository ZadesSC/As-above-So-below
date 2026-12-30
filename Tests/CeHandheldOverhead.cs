using System.Linq;
using HarmonyLib;
using RimWorld;
using Rwtf;
using Verse;

// Build with MortarFlight.cs, WorkshopParity.cs, CrossLevelFireShow.cs, CrossLevelFire.cs and CrossLevelFireCE.cs.
public sealed class CeHandheldOverheadScenario : Rwtf.Scenario
{
    private const int Slot = 32;
    private static readonly IntVec3 From = new(80, 0, 14);
    private static readonly IntVec3 Aim = new(45, 0, 14);

    public override string Id => "aasb.ce-handheld-overhead";
    public override string Intent => "CE weapons carried by pawns keep CE's own overhead flight under an upper floor";
    public override string EvidenceLevel => "direct-api";
    public override string ProgressionMode => "native-frames-v1";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2", "CETeam.CombatExtended" };
    public override string[] RequiredDefs => new[] { "CE_ThermalBoltProjector", "CE_FlareGun" };
    public override FixtureProvider Fixture => new MortarFlightFixture();

    private bool fired;

    public override bool AdvanceNative(Context c)
    {
        CrossLevelFireShow.CloseDialogs(always: true);
        // CE can't reload its own explosions, and the run ends with a save.
        if (fired)
            return !c.Map.listerThings.AllThings.Any(thing => thing is Explosion);
        for (int band = 0; band < 4; band++)
            foreach (IntVec3 cell in new CellRect(20, 3 + band * Slot, 75, 24))
                MortarFlightScenario.Clear(c, cell, c.Def<TerrainDef>(band < 2 ? "Concrete" : "AB_OpenAir"));
        c.Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
        Shoot("CE_ThermalBoltProjector");
        Shoot("CE_FlareGun");
        fired = true;
        return false;

        void Shoot(string gun)
        {
            var pawn = CrossLevelFireShow.SpawnClean(c, gun, From);
            CrossLevelFireCEScenario.Arm(c, pawn, gun);
            var before = CrossLevelFireShow.Projectiles(c.Map);
            CrossLevelFireShow.CastShot(pawn.equipment.PrimaryEq.PrimaryVerb, Aim);
            Thing round = CrossLevelFireShow.Projectiles(c.Map).Except(before).Single();
            c.Check(gun + " fires an overhead round", round.def.projectile.flyOverhead);
            var tick = AccessTools.Method(round.GetType(), "Tick");
            bool stayed = true;
            for (int i = 0; i < 1500 && round.Spawned; i++)
            {
                tick.Invoke(round, null);
                stayed &= round.Position.z / Slot == 0;
            }
            c.Check(gun + " flies past the floor above and comes down by its target",
                !round.Spawned && stayed && round.Position.DistanceTo(Aim) < 15f,
                new { stayed, cell = round.Position.ToString() });
            if (round.Spawned)
                round.Destroy();
            pawn.equipment.DestroyAllEquipment();
            CrossLevelFireShow.Park(pawn, new IntVec3(115, 0, 14));
        }
    }

    public override void Assert(Context c) { }
}

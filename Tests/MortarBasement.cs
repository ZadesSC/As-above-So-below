using System;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Rwtf;
using Verse;

// Build with MortarFlight.cs, MortarTargeting.cs and CrossLevelFireShow.cs. Run with and without Combat Extended.
public sealed class MortarBasementScenario : Rwtf.Scenario
{
    private const int Slot = 32;
    private const int Ground = 1;
    private static readonly IntVec3 Aim = At(25, Ground);

    public override string Id => "aasb.mortar-basement";
    public override string Intent => "Fire mortars on a map with a basement under the ground";
    public override string EvidenceLevel => "direct-api";
    public override string ProgressionMode => "native-frames-v1";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };
    public override string[] RequiredDefs => new[] { "Turret_Mortar", "Shell_HighExplosive" };
    public override FixtureProvider Fixture => new MortarFlightFixture(128, surface: Ground);

    private static IntVec3 At(int x, int band) => new(x, 0, 14 + band * Slot);

    private bool fired;

    public override bool AdvanceNative(Context c)
    {
        CrossLevelFireShow.CloseDialogs(always: true);
        // CE can't reload its own explosions, and the run ends with a save.
        if (fired)
            return !c.Map.listerThings.AllThings.Any(thing => thing is Explosion);
        for (int band = 0; band < 4; band++)
            Fill(new CellRect(3, 3 + band * Slot, 118, 24), band <= Ground ? "Concrete" : "AB_OpenAir");
        c.Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();

        // One mortar per shot: a CE mortar that has fired has an empty magazine.
        Shoot("a ground shot over a basement", Place(100, Ground), Ground);
        Fill(new CellRect(3, 3 + 2 * Slot, 60, 24), "Concrete");
        Shoot("a ground shot under an upper floor", Place(90, Ground), 2);
        Fill(new CellRect(3, 3 + 2 * Slot, 60, 24), "AB_OpenAir");
        Fill(new CellRect(109, 3 + 3 * Slot, 12, 24), "Concrete");
        Shoot("a shot from the top floor", Place(115, 3), Ground);

        var basement = Place(100, 0);
        c.Check("a basement mortar refuses to fire", basement.GetInspectString().Contains("Roofed".Translate().CapitalizeFirst())
            && basement.GetGizmos().OfType<Command_VerbTarget>().Single().Disabled);
        fired = true;
        return false;

        void Fill(CellRect rect, string terrain)
        {
            foreach (IntVec3 cell in rect)
                MortarFlightScenario.Clear(c, cell, c.Def<TerrainDef>(terrain));
        }

        Building_Turret Place(int x, int band)
        {
            var def = c.Def<ThingDef>("Turret_Mortar");
            var turret = (Building_Turret)GenSpawn.Spawn(ThingMaker.MakeThing(def, GenStuff.DefaultStuffFor(def)),
                At(x, band), c.Map, Rot4.North);
            turret.SetFaction(Faction.OfPlayer);
            return turret;
        }

        void Shoot(string label, Building_Turret turret, int landingBand)
        {
            MortarTargetingScenario.Load(c, turret);
            var before = CrossLevelFireShow.Projectiles(c.Map);
            Rand.PushState(412);
            try { CrossLevelFireShow.CastShot(turret.AttackVerb, Aim); }
            finally { Rand.PopState(); }
            Thing shell = CrossLevelFireShow.Projectiles(c.Map).Except(before).Single();
            var step = AccessTools.Method(shell.GetType(), shell is Projectile ? "TickInterval" : "Tick");
            object[] args = shell is Projectile ? new object[] { 1 } : null;
            for (int i = 0; i < 1500 && shell.Spawned; i++)
                step.Invoke(shell, args);
            c.Check(label + " lands on floor " + landingBand, !shell.Spawned && shell.Position.z / Slot == landingBand
                && Math.Abs(shell.Position.x - Aim.x) < 15, new { cell = shell.Position.ToString() });
            if (shell.Spawned)
                shell.Destroy();
        }
    }

    public override void Assert(Context c) { }
}

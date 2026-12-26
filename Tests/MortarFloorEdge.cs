using System.Linq;
using HarmonyLib;
using RimWorld;
using Rwtf;
using UnityEngine;
using Verse;

// Build with MortarFlight.cs and CrossLevelFireShow.cs.
public sealed class MortarFloorEdgeScenario : Rwtf.Scenario
{
    private const int Slot = 32;
    private static readonly System.Reflection.MethodInfo Step = AccessTools.Method(typeof(Projectile), "TickInterval");

    public override string Id => "aasb.mortar-floor-edge";
    public override string Intent => "Vanilla mortar shells that scatter past a floor's edge vanish, as at vanilla's map edge";
    public override string EvidenceLevel => "direct-api";
    public override string ProgressionMode => "native-frames-v1";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };
    public override string[] RequiredDefs => new[] { "Turret_Mortar", "Shell_HighExplosive" };
    public override FixtureProvider Fixture => new MortarFlightFixture();

    public override bool AdvanceNative(Context c)
    {
        CrossLevelFireShow.CloseDialogs(always: true);
        var type = AccessTools.TypeByName("AsAboveSoBelow.ABBandMap");
        int height = (int)AccessTools.Field(type, "bandHeight").GetValue(c.Map.components.Single(type.IsInstanceOfType));
        foreach (IntVec3 cell in new CellRect(40, 0, 60, height))
            for (int band = 0; band < 4; band++)
                MortarFlightScenario.Clear(c, cell + IntVec3.North * (band * Slot),
                    c.Def<TerrainDef>(band == 0 ? "Sand" : "AB_OpenAir"));
        foreach (int aimBand in new[] { 0, 2 })
            foreach (IntVec3 cell in new CellRect(Column(aimBand) - 6, 0, 13, height))
                c.Map.terrainGrid.SetTerrain(cell + IntVec3.North * (aimBand * Slot), c.Def<TerrainDef>("Concrete"));
        var mortar = MortarFlightScenario.PlaceMortar(c, 90, 0);

        foreach (int band in new[] { 0, 2 })
        {
            var north = new IntVec3(Column(band), 0, height - 1 + band * Slot);
            var south = new IntVec3(Column(band), 0, band * Slot);
            foreach (int step in new[] { 1, 15 })
            {
                Fire(north, 0, step);
                Fire(south, 0, step);
                foreach (int past in new[] { 1, 4 })
                {
                    Fire(north, past, step);
                    Fire(south, -past, step);
                }
            }
            CheckScatter(north, 1);
            CheckScatter(south, -1);
        }
        return true;

        // Apart, so the upper floor doesn't cover the ground target.
        static int Column(int band) => band == 0 ? 50 : 70;

        void Fire(IntVec3 aim, int past, int step)
        {
            int band = aim.z / Slot;
            IntVec3 used = aim + IntVec3.North * past;
            var shell = (Projectile)GenSpawn.Spawn(c.Def<ThingDef>("Shell_HighExplosive").projectileWhenLoaded,
                mortar.DrawPos.ToIntVec3(), c.Map);
            shell.Launch(mortar, mortar.DrawPos, used, aim, ProjectileHitFlags.IntendedTarget, equipment: mortar.gun);
            int elapsed = 0;
            for (; shell.Spawned && elapsed < 400; elapsed += step)
                Step.Invoke(shell, new object[] { step });
            var blasts = c.Map.listerThings.AllThings.OfType<Explosion>().ToArray();
            string cells = string.Join(" ", blasts.Select(blast => blast.Position.ToString()));
            c.Check($"band {band}, {past} rows past row {aim.z % Slot}, step {step}: " + (past == 0 ? "explodes there" : "vanishes"),
                shell.Destroyed && (past == 0 ? blasts.Length == 1 && blasts[0].Position == aim : blasts.Length == 0),
                new { aim = aim.ToString(), used = used.ToString(), last = shell.Position.ToString(), cells, elapsed });
            foreach (Explosion blast in blasts)
                blast.Destroy();
            if (shell.Spawned)
                shell.Destroy();
        }

        void CheckScatter(IntVec3 aim, int side)
        {
            var verb = mortar.AttackVerb;
            AccessTools.Field(typeof(Verb), "currentTarget").SetValue(verb, new LocalTargetInfo(aim));
            var miss = AccessTools.Method(typeof(Verb_LaunchProjectile), "GetForcedMissTarget", new[] { typeof(float) });
            int past = 0;
            Rand.PushState(412);
            try
            {
                for (int i = 0; i < 200; i++)
                    if ((((IntVec3)miss.Invoke(verb, new object[] { 9f })).z - aim.z) * side > 0)
                        past++;
            }
            finally { Rand.PopState(); }
            c.Check($"mortar scatter from {aim} can pass the floor's edge", past > 50, new { past });
        }
    }

    public override void Assert(Context c) { }
}

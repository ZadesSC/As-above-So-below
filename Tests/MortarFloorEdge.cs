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
    private static readonly System.Reflection.FieldInfo Countdown = AccessTools.Field(typeof(Projectile), "ticksToImpact");
    private string strayId, hitId;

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
            foreach (IntVec3 cell in new CellRect(Column(aimBand) - 11, 0, 23, height))
                c.Map.terrainGrid.SetTerrain(cell + IntVec3.North * (aimBand * Slot), c.Def<TerrainDef>("Concrete"));
        var mortar = MortarFlightScenario.PlaceMortar(c, 110, 0);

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
            Cast(north, 1);
            Cast(south, -1);
        }
        c.Check("no shell is reported as flying between floors",
            !Log.Messages.Any(message => message.text.Contains("SPANNING PROJECTILE")));
        var edge = new IntVec3(Column(0), 0, height - 1);
        strayId = Airborne(edge, 4);
        hitId = Airborne(edge + IntVec3.South * 8, 0);
        return true;

        // Left in flight for the save and reload that end the run.
        string Airborne(IntVec3 aim, int past)
        {
            var shell = (Projectile)GenSpawn.Spawn(c.Def<ThingDef>("Shell_HighExplosive").projectileWhenLoaded,
                mortar.DrawPos.ToIntVec3(), c.Map);
            shell.Launch(mortar, mortar.DrawPos, aim + IntVec3.North * past, aim, ProjectileHitFlags.IntendedTarget, equipment: mortar.gun);
            while (shell.Spawned && (int)Countdown.GetValue(shell) > 40)
                Step.Invoke(shell, new object[] { 1 });
            c.Check((past > 0 ? "stray" : "good") + " shell is in flight before the save", shell.Spawned);
            return shell.GetUniqueLoadID();
        }

        // Apart, so the upper floor doesn't cover the ground target.
        static int Column(int band) => band == 0 ? 50 : 76;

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

        // Whole shots, with the gun's own scatter.
        void Cast(IntVec3 aim, int side)
        {
            int past = 0, wrong = 0;
            string misses = "";
            for (int seed = 0; seed < 12; seed++)
            {
                mortar.gun.TryGetComp<CompChangeableProjectile>().LoadShell(c.Def<ThingDef>("Shell_HighExplosive"), 1);
                var before = CrossLevelFireShow.Projectiles(c.Map);
                Rand.PushState(seed);
                try { CrossLevelFireShow.CastShot(mortar.AttackVerb, aim); }
                finally { Rand.PopState(); }
                var shell = CrossLevelFireShow.Projectiles(c.Map).Except(before).OfType<Projectile>().Single();
                bool leaves = (shell.usedTarget.Cell.z - aim.z) * side > 0;
                if (leaves)
                    past++;
                for (int i = 0; i < 400 && shell.Spawned; i++)
                    Step.Invoke(shell, new object[] { 1 });
                var blasts = c.Map.listerThings.AllThings.OfType<Explosion>().ToArray();
                if (shell.Spawned || (leaves ? blasts.Length != 0
                        : blasts.Length != 1 || blasts[0].Position != shell.usedTarget.Cell))
                {
                    wrong++;
                    misses += $" {shell.usedTarget.Cell}->{string.Join(",", blasts.Select(blast => blast.Position))}";
                }
                foreach (Explosion blast in blasts)
                    blast.Destroy();
            }
            c.Check($"shots at {aim} vanish past the edge and explode on the floor", past > 0 && past < 12 && wrong == 0,
                new { past, wrong, misses });
        }

        void CheckScatter(IntVec3 aim, int side)
        {
            var verb = mortar.AttackVerb;
            AccessTools.Field(typeof(Verb), "currentTarget").SetValue(verb, new LocalTargetInfo(aim));
            var miss = AccessTools.Method(typeof(Verb_LaunchProjectile), "GetForcedMissTarget", new[] { typeof(float) });
            var combat = AccessTools.TypeByName("AsAboveSoBelow.ABCombatV2");
            int past = 0, wild = 0;
            AccessTools.Method(combat, "PushCastingVerb").Invoke(null, new object[] { verb, false });
            Rand.PushState(412);
            try
            {
                for (int i = 0; i < 200; i++)
                {
                    if ((((IntVec3)miss.Invoke(verb, new object[] { 9f })).z - aim.z) * side > 0)
                        past++;
                    var line = new ShootLine(mortar.Position, aim);
                    line.ChangeDestToMissWild(0.02f, true, c.Map);
                    if ((line.Dest.z - aim.z) * side > 0)
                        wild++;
                }
            }
            finally
            {
                Rand.PopState();
                AccessTools.Method(combat, "PopCastingVerb").Invoke(null, new object[] { verb });
            }
            c.Check($"mortar scatter from {aim} can pass the floor's edge", past > 50, new { past });
            c.Check($"a mortar's wild miss from {aim} can pass the floor's edge", wild > 50, new { wild });
        }
    }

    public override void Assert(Context c) { }

    public override void AfterReload(Context c)
    {
        Check(strayId, "stray shell still vanishes past the floor's edge after a reload", 0);
        Check(hitId, "good shell still explodes after a reload", 1);

        void Check(string id, string label, int expected)
        {
            var shell = CrossLevelFireShow.Projectiles(c.Map).OfType<Projectile>().SingleOrDefault(p => p.GetUniqueLoadID() == id);
            var before = c.Map.listerThings.AllThings.OfType<Explosion>().ToArray();
            for (int i = 0; shell?.Spawned == true && i < 100; i++)
                Step.Invoke(shell, new object[] { 1 });
            int blasts = c.Map.listerThings.AllThings.OfType<Explosion>().Except(before).Count();
            c.Check(label, shell != null && !shell.Spawned && blasts == expected, new { found = shell != null, blasts });
        }
    }
}

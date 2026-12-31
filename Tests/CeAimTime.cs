using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Rwtf;
using UnityEngine;
using Verse;

// Issue #437: under Combat Extended, aiming at a target on another floor takes as long as
// aiming at one the same distance away on the shooter's floor. Build with
// Tests/WorkshopParity.cs, Tests/CrossLevelFireShow.cs and Tests/CrossLevelFireCE.cs.
//
// Each shooter has one target on its own floor and one on the other floor, both 4 columns and
// 10 rows away (11 for the turret). Pawns run the real path (Verb.TryStartCastOn, then native ticks until the
// round leaves). The turret's aim time is read from burstWarmupTicksLeft.
public sealed class CeAimTimeScenario : Rwtf.Scenario
{
    private const int Slot = 64;

    private sealed class Trial
    {
        public string name;
        public int first, repeat;
        public float xp;
    }

    private static Type ShootCE => AccessTools.TypeByName("CombatExtended.Verb_ShootCE");
    private static Type Bridge => AccessTools.TypeByName("AsAboveSoBelow.Patch_CE_AimTime_ABCrossBand");

    private static Pawn xpPawn;
    private static float xpLearned;
    private Harmony observer;
    private Pawn upper, lower, upperSame, upperBelow, lowerSame, lowerAbove, turretSame, turretBelow, close;
    private Thing turret;
    private bool started, done;
    private IEnumerator<bool> run;
    private readonly Dictionary<string, Trial> trials = new Dictionary<string, Trial>();

    public override string Id => "aasb.ce-aim-time";
    public override string Intent => "Combat Extended aim time and shooting XP depend on horizontal distance, not on which floor the target is on";
    public override string ProgressionMode => "native-frames-v1";
    public override string EvidenceLevel => "direct-api";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2", "CETeam.CombatExtended" };
    public override string[] RequiredDefs => new[] { "Gun_AssaultRifle", "Turret_Autocannon" };
    public override FixtureProvider Fixture => new WorkshopParityFixture();

    public override void Setup(Context c)
    {
        foreach (var animal in c.Map.mapPawns.AllPawnsSpawned.Where(p => p.Faction == null && p.RaceProps.Animal).ToList())
            animal.Destroy(DestroyMode.Vanish);
        // Open ground on band 0, open air above it on band 1. The roof surface starts at z 86.
        foreach (int z in new[] { 2, Slot + 2 })
        {
            foreach (var cell in new CellRect(40, z, 50, 20))
            {
                foreach (var thing in cell.GetThingList(c.Map).ToArray())
                {
                    if (thing is Pawn) continue;
                    if (thing.def.destroyable) thing.Destroy();
                    else thing.DeSpawn();
                }
                c.Map.roofGrid.SetRoof(cell, null);
                c.Map.terrainGrid.SetTerrain(cell, c.Def<TerrainDef>(z == 2 ? "Concrete" : "AB_OpenAir"));
                c.Map.fogGrid.Unfog(cell);
            }
        }
        Pawn Spawn(string name, int x, int z)
        {
            var p = CrossLevelFireShow.SpawnClean(c, name, new IntVec3(x, 0, z));
            p.drafter.Drafted = true;
            return p;
        }
        upper = Spawn("upper-shooter", 58, 86);
        upperSame = Spawn("upper-same-floor", 62, 96);
        upperBelow = Spawn("upper-floor-below", 62, 12);
        lower = Spawn("lower-shooter", 66, 12);
        lowerSame = Spawn("lower-same-floor", 70, 2);
        lowerAbove = Spawn("lower-floor-above", 70, 86);
        turretSame = Spawn("turret-same-floor", 58, 98);
        turretBelow = Spawn("turret-floor-below", 58, 12);
        close = Spawn("close-target", 59, 20);
        CrossLevelFireCEScenario.Arm(c, upper, "Gun_AssaultRifle");
        CrossLevelFireCEScenario.Arm(c, lower, "Gun_AssaultRifle");
        turret = GenSpawn.Spawn(ThingMaker.MakeThing(c.Def<ThingDef>("Turret_Autocannon")), new IntVec3(54, 0, 87), c.Map, Rot4.North);
        turret.SetFaction(Faction.OfPlayer);
        c.Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();

        // Rounds go where they are aimed and hurt nobody, so every trial sees the same pawns.
        CeRecorder.Install();
        CeRecorder.ZeroDispersion = true;
        observer = new Harmony("aasb.test.ce-aim-time");
        observer.Patch(AccessTools.DeclaredMethod(typeof(Pawn), nameof(Pawn.PreApplyDamage)),
            prefix: new HarmonyMethod(typeof(CeAimTimeScenario), nameof(Absorb)));
        observer.Patch(AccessTools.Method(AccessTools.TypeByName("CombatExtended.CompSuppressable"), "AddSuppression"),
            prefix: new HarmonyMethod(typeof(CeAimTimeScenario), nameof(Skip)));
        observer.Patch(AccessTools.GetDeclaredMethods(typeof(Pawn_SkillTracker)).Single(m => m.Name == "Learn"),
            prefix: new HarmonyMethod(typeof(CeAimTimeScenario), nameof(RecordXp)));
        observer.Patch(AccessTools.DeclaredMethod(ShootCE, "TryCastShot"),
            postfix: new HarmonyMethod(typeof(CeAimTimeScenario), nameof(RecordShot)));
        AccessTools.Field(Settings.GetType(), "fasterRepeatShots").SetValue(Settings, true);
    }

    private static object Settings => AccessTools.Field(AccessTools.TypeByName("CombatExtended.Controller"), "settings").GetValue(null);

    private static bool Absorb(out bool absorbed)
    {
        absorbed = true;
        return false;
    }

    private static bool Skip() => false;

    private static void RecordXp(Pawn ___pawn, SkillDef __0, float __1)
    {
        if (___pawn == xpPawn && __0 == SkillDefOf.Shooting)
            xpLearned += __1;
    }

    private static void RecordShot(Verb __instance, bool __result)
    {
        if (__result && !firstShot.ContainsKey(__instance))
            firstShot[__instance] = Find.TickManager.TicksGame;
    }

    public override void Teardown(Context c)
    {
        CeRecorder.ZeroDispersion = false;
        observer?.UnpatchAll(observer.Id);
    }

    public override bool AdvanceNative(Context c)
    {
        if (done)
            return true;
        if (!started)
        {
            started = true;
            CrossLevelFireShow.CloseDialogs(always: true);
            run = Run(c).GetEnumerator();
            return false;
        }
        if (run.MoveNext())
            return false;
        done = true;
        return true;
    }

    private static T Get<T>(object o, string field) => (T)AccessTools.Field(o.GetType(), field).GetValue(o);

    private static void Set(object o, string field, object value) => AccessTools.Field(o.GetType(), field).SetValue(o, value);

    private static void SetMode(Verb verb, string mode)
    {
        var modes = verb.EquipmentSource.AllComps.First(x => x.GetType().Name == "CompFireModes");
        var property = AccessTools.Property(modes.GetType(), "CurrentAimMode");
        property.SetValue(modes, Enum.Parse(property.PropertyType, mode));
    }

    /// <summary>As after a long pause: nothing to be faster than.</summary>
    private static void Forget(Verb verb)
    {
        Set(verb, "repeating", false);
        Set(verb, "storedShotReduction", null);
        Set(verb, "_isAiming", false);
        Set(verb, "lastShotRotation", 90f); // over 45 degrees from every shot here
    }

    private static void Reload(Verb verb)
    {
        var ammo = verb.EquipmentSource.AllComps.First(x => x.GetType().FullName == "CombatExtended.CompAmmoUser");
        AccessTools.Method(ammo.GetType(), "ResetAmmoCount").Invoke(ammo, new object[] { null });
    }

    private IEnumerable<bool> Run(Context c)
    {
        foreach (string mode in new[] { "AimedShot", "Snapshot" })
        {
            foreach (var (shooter, target, name) in new[]
                     {
                         (upper, upperSame, "upper same"), (upper, upperBelow, "upper below"),
                         (lower, lowerSame, "lower same"), (lower, lowerAbove, "lower above")
                     })
            {
                foreach (bool wait in PawnTrial(c, shooter, target, mode + " " + name, mode))
                    yield return wait;
            }
            Compare(c, mode + " upper same", mode + " upper below");
            Compare(c, mode + " lower same", mode + " lower above");
        }
        Verb gun = (Verb)AccessTools.Property(turret.GetType(), "AttackVerb").GetValue(turret);
        SetMode(gun, "AimedShot");
        TurretTrial(c, gun, turretSame, "turret same");
        TurretTrial(c, gun, turretBelow, "turret below");
        Compare(c, "turret same", "turret below");

        // CE compares the next shot with the last one's direction. Ours must agree over an edge,
        // where a shooter leaning out fires from a corrected muzzle.
        bool leaned = false;
        Verb rifle = upper.equipment.PrimaryEq.PrimaryVerb;
        for (int dz = 1; dz <= 4; dz++)
        {
            CrossLevelFireShow.Park(close, new IntVec3(59, 0, 86 - Slot - dz));
            leaned |= Direction(c, rifle, close, "down " + dz + " rows");
        }
        c.Check("one of the close shots leans over the edge", leaned);
        Direction(c, lower.equipment.PrimaryEq.PrimaryVerb, lowerAbove, "up");
        Direction(c, gun, turretBelow, "turret down");
    }

    private IEnumerable<bool> PawnTrial(Context c, Pawn shooter, Pawn target, string name, string mode)
    {
        Verb verb = shooter.equipment.PrimaryEq.PrimaryVerb;
        var trial = trials[name] = new Trial { name = name };
        SetMode(verb, mode);
        // The drafted wait expires on its own and drops the aim with it.
        shooter.jobs.StartJob(JobMaker.MakeJob(JobDefOf.Wait_Combat, 60000), Verse.AI.JobCondition.InterruptForced);
        for (int shot = 0; shot < 2; shot++)
        {
            shooter.stances.SetStance(new Stance_Mobile());
            Reload(verb);
            if (shot == 0)
                Forget(verb);
            Set(verb, "lastRecoilDeg", 0f);
            xpPawn = shooter;
            xpLearned = 0f;
            firstShot.Remove(verb);
            int start = Find.TickManager.TicksGame;
            bool cast = verb.TryStartCastOn(target);
            c.Check(name + ": shot " + (shot + 1) + " starts", cast, new { shooter = shooter.Position.ToString(), target = target.Position.ToString() });
            if (!cast)
                yield break;
            int frames = 0;
            // Until the burst is over, or the shot was given up.
            while ((verb.state != VerbState.Idle || (!firstShot.ContainsKey(verb) && shooter.stances.curStance is Stance_Warmup)) && ++frames < 600)
                yield return true;
            int fired = firstShot.TryGetValue(verb, out int tick) ? tick : -1;
            c.Check(name + ": shot " + (shot + 1) + " fires", fired >= start, new { start, fired, frames, now = Find.TickManager.TicksGame, state = verb.state.ToString(), stance = shooter.stances.curStance.ToString(), job = shooter.CurJob?.ToString(), shooter = shooter.Position.ToString(), target = target.Position.ToString(), targetJob = target.CurJob?.ToString(), canHit = verb.CanHitTarget(target), available = verb.Available() });
            if (shot == 0)
            {
                trial.first = fired - start;
                trial.xp = xpLearned;
            }
            else
            {
                trial.repeat = fired - start;
            }
        }
        xpPawn = null;
    }

    private static readonly Dictionary<Verb, int> firstShot = new Dictionary<Verb, int>();

    private void TurretTrial(Context c, Verb gun, Pawn target, string name)
    {
        var trial = trials[name] = new Trial { name = name };
        for (int shot = 0; shot < 2; shot++)
        {
            Reload(gun);
            if (shot == 0)
                Forget(gun);
            Set(gun, "lastRecoilDeg", 0f);
            Set(gun, "_isAiming", false);
            gun.state = VerbState.Idle;
            Set(turret, "burstWarmupTicksLeft", 0);
            bool cast = gun.TryStartCastOn(target);
            int ticks = Get<int>(turret, "burstWarmupTicksLeft");
            if (shot == 0)
                trial.first = ticks;
            else
                trial.repeat = ticks;
            c.Check(name + ": shot " + (shot + 1) + " aims", cast && ticks > 0, new { cast, ticks });
            int before = Get<int>(gun, "numShotsFired");
            gun.WarmupComplete(); // the aim is over: fire
            c.Check(name + ": shot " + (shot + 1) + " fires", Get<int>(gun, "numShotsFired") > 0, new { before });
        }
        gun.state = VerbState.Idle;
    }

    private void Compare(Context c, string same, string across)
    {
        Trial a = trials[same], b = trials[across];
        var info = new { same = new { a.first, a.repeat, a.xp }, across = new { b.first, b.repeat, b.xp } };
        c.Event("aim-time", new { trial = across, info });
        c.Check(across + ": the first shot takes as long as on one floor", b.first == a.first && a.first > 0, info);
        c.Check(across + ": a repeat shot takes as long as on one floor", b.repeat == a.repeat && a.repeat > 0, info);
        c.Check(across + ": the control's repeat shot is faster", a.repeat < a.first, info);
        if (turret == null || !across.StartsWith("turret"))
            c.Check(across + ": the shot teaches as much as on one floor", Mathf.Abs(b.xp - a.xp) < 0.01f && a.xp > 0f, info);
    }

    /// <summary>Fire once, then compare CE's saved direction with the one the next shot's aim
    /// time is worked out from. Returns whether the muzzle was corrected.</summary>
    private static bool Direction(Context c, Verb verb, Pawn target, string name)
    {
        verb.state = VerbState.Idle;
        bool fired = CrossLevelFireCEScenario.Cast(target.Map, verb, target, zeroed: true) != null;
        CeRecorder.ZeroDispersion = true;
        var solve = AccessTools.GetDeclaredMethods(AccessTools.TypeByName("AsAboveSoBelow.ABCombatV2"))
            .First(m => m.Name == "TrySolve" && m.GetParameters().Length == 5);
        var args = new object[] { verb, verb.caster.Position, new LocalTargetInfo(target), null, false };
        bool leaned = (bool)solve.Invoke(null, args) && Get<bool>(args[3], "forwardLean");
        float saved = Get<float>(verb, "lastShotRotation");
        float next = 999f; // no such patch
        var delta = Bridge == null ? null : AccessTools.Method(Bridge, "AimDelta");
        if (delta != null)
        {
            var v = (Vector3)delta.Invoke(null, new object[] { target.TrueCenter(), verb.caster.TrueCenter(), verb });
            next = (-90f + Mathf.Rad2Deg * Mathf.Atan2(v.z, v.x)) % 360f;
        }
        c.Check("direction, " + name + ": the next shot is compared in the last shot's terms",
            fired && Mathf.Abs(next - saved) < 0.05f, new { fired, saved, next, leaned });
        return leaned;
    }

    public override void Assert(Context c) => c.Check("the CE aim time checks ran", done);
}

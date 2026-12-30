using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Rwtf;
using UnityEngine;
using Verse;

// Build with MortarFlight.cs and CrossLevelFireShow.cs.
public class CeMortarExactFuse : Rwtf.Scenario
{
    private const int Slot = 32;
    private const float Angle = 1.33725333f;
    private static readonly Type Projectile = AccessTools.TypeByName("CombatExtended.ProjectileCE");
    private static readonly Type Fuse = AccessTools.TypeByName("CombatExtended.ProjectileCE_HeightFuse");
    private static readonly PropertyInfo Exact = AccessTools.Property(Projectile, "ExactPosition");
    private static readonly FieldInfo Last = AccessTools.Field(Projectile, "LastPos");
    private static readonly FieldInfo FlightTicks = AccessTools.Field(Projectile, "FlightTicks");
    private static readonly MethodInfo StrikingRoof = AccessTools.Method(
        AccessTools.TypeByName("AsAboveSoBelow.ABCEFlight"), "IsStrikingRoof");
    private static CeMortarExactFuse active;

    private Harmony probe;
    private Map map;
    private Building mortar;
    private Thing shell;
    private int launchTick;
    private int burstCalls;
    private int impactCalls;
    private int burstAge;
    private Vector3 beforeStep;
    private Vector3 burstStart;
    private Vector3 burstEnd;
    private Vector3 contact;
    private bool roofStrike;
    private bool roofAtBurst;
    private bool fullAtBurst;
    private int contactTick = -1;
    private CellRect roofCells;
    private ThingDef wallDef;
    private TerrainDef concrete;
    private bool roofLayoutReady;

    protected virtual string Surface => "open";
    private int BandCount => Surface == "thin" ? 4 : 5;
    public override string Id => "aasb.ce-mortar-exact-fuse-" + Surface;
    public override string Intent => "Observe a stock 81mm height fuse ending its native step at the band-3 plane";
    public override string EvidenceLevel => "direct-api";
    public override string ProgressionMode => "native-frames-v1";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2", "CETeam.CombatExtended" };
    public override string[] RequiredDefs => new[] { "Turret_Mortar", "Shell_HighExplosive_HFuzed" };
    public override FixtureProvider Fixture => new ExactFuseFixture(Surface, BandCount);

    private sealed class ExactFuseFixture(string surface, int bands) : MortarFlightFixture(Slot * bands, bands)
    {
        public override FixtureContract Contract => new FixtureContract
        {
            Id = "aasb-mortar-exact-fuse-" + surface,
            Version = "1",
            Intent = "Aligned bands with a controlled 81mm fuse contact",
            HorizonTicks = 1200,
            Capabilities = new[] { "generated-map", "environment", "save-reload" },
            Interventions = new[] { "manual-band-layout", "controlled-flight-columns", "fixed-launch-angle",
                "storyteller-disabled", "fixed-weather-temperature", "ambient-wildlife-disabled" },
            Invariants = new Dictionary<string, double> { { "bands", bands }, { "width", Slot * bands } }
        };
    }

    private static Vector3 Position(Thing projectile) => (Vector3)Exact.GetValue(projectile);

    public override void Setup(Context c)
    {
        map = c.Map;
        if (Surface == "solid")
        {
            wallDef = c.Def<ThingDef>("Wall");
            concrete = c.Def<TerrainDef>("Concrete");
        }
        var sand = c.Def<TerrainDef>("Sand");
        var air = c.Def<TerrainDef>("AB_OpenAir");
        for (int band = 0; band < BandCount; band++)
        {
            foreach (IntVec3 cell in new CellRect(7, 3 + band * Slot, 83, 23))
            {
                foreach (Thing thing in cell.GetThingList(map).ToArray())
                {
                    if (thing is Pawn)
                        continue;
                    if (thing.def.destroyable)
                        thing.Destroy();
                    else
                        thing.DeSpawn();
                }
                map.roofGrid.SetRoof(cell, null);
                map.terrainGrid.SetTerrain(cell, band == 0 ? sand : air);
            }
        }

        ThingDef def = c.Def<ThingDef>("Turret_Mortar");
        mortar = (Building)GenSpawn.Spawn(ThingMaker.MakeThing(def, GenStuff.DefaultStuffFor(def)),
            new IntVec3(77, 0, 14), map);
        mortar.SetFaction(Faction.OfPlayer);
        map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
    }

    private void Cast(Context c)
    {
        active = this;
        probe = new Harmony("aasb.test.ce-mortar-exact-fuse");
        MethodInfo launch = AccessTools.DeclaredMethod(Projectile, "Launch", new[] {
            typeof(Thing), typeof(Vector2), typeof(float), typeof(float), typeof(float),
            typeof(float), typeof(Thing), typeof(float)
        });
        probe.Patch(launch, prefix: Hook(nameof(SetLaunchAngle)));
        probe.Patch(AccessTools.DeclaredMethod(Fuse, "Tick"), prefix: Hook(nameof(PrepareContact)));
        probe.Patch(AccessTools.DeclaredMethod(Fuse, "HeightFuseAirBurst"), prefix: Hook(nameof(ObserveBurst)));
        probe.Patch(AccessTools.DeclaredMethod(Projectile, "Impact", new[] { typeof(Thing) }),
            prefix: Hook(nameof(ObserveImpact)));

        var verb = (Verb)AccessTools.Property(mortar.GetType(), "AttackVerb").GetValue(mortar);
        var ammo = verb.EquipmentSource.AllComps.Single(comp => comp.GetType().FullName == "CombatExtended.CompAmmoUser");
        AccessTools.Method(ammo.GetType(), "ResetAmmoCount").Invoke(ammo,
            new object[] { c.Def<ThingDef>("Shell_HighExplosive_HFuzed") });
        var before = CrossLevelFireShow.Projectiles(map);
        Rand.PushState(419);
        bool fired;
        try
        {
            fired = CrossLevelFireShow.CastShot(verb, new IntVec3(38, 0, 14));
        }
        finally
        {
            Rand.PopState();
        }
        shell = CrossLevelFireShow.Projectiles(map).Except(before).SingleOrDefault();
        c.Check("stock height-fused mortar cast", fired && Fuse.IsInstanceOfType(shell)
            && ((ThingWithComps)shell).AllComps.Any(comp => comp.GetType().Name == "CompFragments"));
        if (shell == null)
            throw new InvalidOperationException("No mortar shell was cast");
        float Read(string name) => (float)AccessTools.Field(Projectile, name).GetValue(shell);
        float height = Read("shotHeight"), speed = Read("shotSpeed"), gravity = Read("GravityPerWidth");
        c.Check("native launch uses the exact-plane trajectory", Read("shotAngle") == Angle
            && height == 0.4f && speed == 30f && gravity == 9.8f, new { height, speed, gravity, angle = Read("shotAngle") });
        launchTick = Find.TickManager.TicksGame;
    }

    public override bool AdvanceNative(Context c)
    {
        CrossLevelFireShow.CloseDialogs(always: true);
        if (shell == null)
        {
            Cast(c);
            return false;
        }

        int tick = Find.TickManager.TicksGame;
        if (shell.Spawned)
            return tick - launchTick > 400;

        if (contactTick < 0)
        {
            contactTick = tick;
            if (Surface != "open")
                c.Check("fixture has the requested roof and occupancy before contact", roofLayoutReady);
            c.Check("descending fuse sees the exact band-3 plane",
                burstAge == 341 && beforeStep.y == (BandCount == 5 ? 0.440f : 2.440f)
                && burstCalls == 1 && burstStart == burstEnd && burstEnd.y == 2f
                && burstEnd.ToIntVec3().z / Slot == 3
                && (Surface == "open" || roofCells.Contains(burstEnd.ToIntVec3()))
                && roofStrike == (Surface == "solid") && roofAtBurst == (Surface == "solid")
                && fullAtBurst == (Surface == "solid"),
                new { age = burstAge, previous = beforeStep.ToString("F4"), burstCalls,
                    start = burstStart.ToString("F4"), end = burstEnd.ToString("F4"), roofStrike, roofAtBurst, fullAtBurst });
            c.Check("one finite CE base impact at the fuse contact", impactCalls == 1
                && float.IsFinite(contact.x) && float.IsFinite(contact.y) && float.IsFinite(contact.z)
                && contact == burstEnd, new { impactCalls, contact = contact.ToString("F4") });
        }

        return tick - contactTick >= 180 && !CrossLevelFireShow.Projectiles(map).Any(Projectile.IsInstanceOfType);
    }

    private static HarmonyMethod Hook(string name) => new(typeof(CeMortarExactFuse), name);

    private static void SetLaunchAngle(Thing __instance, Thing __0, ref float __2)
    {
        if (__0 == active.mortar && Fuse.IsInstanceOfType(__instance))
            __2 = Angle;
    }

    private static void PrepareContact(Thing __instance)
    {
        if (__instance != active.shell || (int)FlightTicks.GetValue(__instance) != 340)
            return;

        active.beforeStep = Position(__instance);
        if (active.Surface == "open")
            return;

        IntVec3 column = active.beforeStep.ToIntVec3();
        column.z = column.z % Slot + 3 * Slot;
        active.roofCells = CellRect.CenteredOn(column, 1);
        foreach (IntVec3 cell in active.roofCells)
        {
            if (active.Surface == "solid")
            {
                active.map.terrainGrid.SetTerrain(cell, active.concrete);
                Thing wall = ThingMaker.MakeThing(active.wallDef, GenStuff.DefaultStuffFor(active.wallDef));
                GenSpawn.Spawn(wall, cell, active.map);
            }
            active.map.roofGrid.SetRoof(cell, RoofDefOf.RoofConstructed);
        }
        active.roofLayoutReady = column.GetRoof(active.map) == RoofDefOf.RoofConstructed
            && (column.GetEdifice(active.map)?.def.Fillage == FillCategory.Full) == (active.Surface == "solid");
    }

    private static void ObserveBurst(Thing __instance)
    {
        if (__instance != active.shell)
            return;
        active.burstCalls++;
        active.burstAge = (int)FlightTicks.GetValue(__instance);
        active.burstStart = (Vector3)Last.GetValue(__instance);
        active.burstEnd = Position(__instance);
        active.roofStrike = (bool)StrikingRoof.Invoke(null, new object[] { __instance });
        IntVec3 cell = active.burstEnd.ToIntVec3();
        active.roofAtBurst = cell.Roofed(active.map);
        active.fullAtBurst = cell.GetEdifice(active.map)?.def.Fillage == FillCategory.Full;
    }

    private static void ObserveImpact(Thing __instance)
    {
        if (__instance != active.shell)
            return;
        active.impactCalls++;
        active.contact = Position(__instance);
    }

    public override void Assert(Context c) => c.Check("shell impacted once and finished the settling interval",
        contactTick >= 0 && Find.TickManager.TicksGame - contactTick >= 180 && impactCalls == 1);

    public override void Teardown(Context c)
    {
        probe?.UnpatchAll(probe.Id);
        active = null;
    }
}

public sealed class CeMortarExactThinRoofFuse : CeMortarExactFuse
{
    protected override string Surface => "thin";
}

public sealed class CeMortarExactSolidRoofFuse : CeMortarExactFuse
{
    protected override string Surface => "solid";
}

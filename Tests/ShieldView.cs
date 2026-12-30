using System.Linq;
using HarmonyLib;
using RimWorld;
using Rwtf;
using UnityEngine;
using Verse;

// Build with MortarFlight.cs and CrossLevelFireShow.cs. Run with --rendered.
public sealed class ShieldViewScenario : Rwtf.Scenario
{
    private const int Slot = 64;
    private const int Home = 1;
    private static readonly IntVec3 Center = new(100, 0, 31);
    private static float drawnRadius;
    private static Vector3 drawnCenter;
    private Harmony probe;
    private CompProjectileInterceptor shield;
    private int step, wait;

    public override string Id => "aasb.shield-view";
    public override string Intent => "Watch a gravship shield from its own floor and the floors above and below";
    public override string EvidenceLevel => "direct-api";
    public override string ProgressionMode => "native-frames-v1";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2", "ludeon.rimworld.odyssey" };
    public override string[] RequiredDefs => new[] { "GravshipShieldGenerator" };
    public override FixtureProvider Fixture => new MortarFlightFixture(4 * Slot);

    public override void Setup(Context c)
    {
        foreach (IntVec3 cell in CellRect.CenteredOn(Center, 45).ClipInsideRect(new CellRect(2, 2, 200, 58)))
            for (int band = 0; band < 4; band++)
                MortarFlightScenario.Clear(c, cell + IntVec3.North * (band * Slot), c.Def<TerrainDef>("Concrete"));
        c.Map.fogGrid.ClearAllFog();
        ThingDef def = c.Def<ThingDef>("GravshipShieldGenerator");
        var generator = GenSpawn.Spawn(ThingMaker.MakeThing(def, def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null),
            Center + IntVec3.North * (Home * Slot), c.Map);
        generator.SetFaction(Faction.OfPlayer);
        shield = generator.TryGetComp<CompProjectileInterceptor>();
        shield.currentHitPoints = shield.HitPointsMax;
        shield.Activate();
        CrossLevelFireShow.Daylight(true);
        probe = new Harmony("aasb.test.shield-view");
        probe.Patch(AccessTools.Method("AsAboveSoBelow.ABHighShieldDraw:DrawRadius"),
            postfix: new HarmonyMethod(typeof(ShieldViewScenario), nameof(Record)));
        probe.Patch(AccessTools.Method("AsAboveSoBelow.ABHighShieldDraw:DrawPosition"),
            postfix: new HarmonyMethod(typeof(ShieldViewScenario), nameof(RecordCenter)));
    }

    private static void RecordCenter(Vector3 __result) => drawnCenter = __result;

    private static void Record(float __result) => drawnRadius = __result;

    public override bool AdvanceNative(Context c)
    {
        if (step == 4)
            return true;
        if (wait == 0)
        {
            CrossLevelFireShow.CloseDialogs();
            CrossLevelFireShow.ViewLevel(c.Map, step);
            Find.CameraDriver.SetRootPosAndSize((Center + IntVec3.North * (step * Slot)).ToVector3Shifted(), 28f);
        }
        if (wait == 15)
            drawnRadius = 0f;
        if (wait++ < 20)
            return false;
        float height = (step - Home) * 2f;
        float expected = Mathf.Sqrt(shield.Props.radius * shield.Props.radius - height * height);
        CrossLevelFireShow.Capture(c, "gravship-shield-from-floor-" + step, "shield",
            (Center + IntVec3.North * (step * Slot)).ToVector3Shifted());
        c.Check("shield shows on floor " + step, shield.Active && Mathf.Abs(drawnRadius - expected) < 0.01f
            && (drawnCenter - shield.parent.DrawPos - Vector3.forward * ((step - Home) * Slot)).Yto0().magnitude < 0.01f,
            new { drawnRadius, expected, drawnCenter = drawnCenter.ToString("F2") });
        wait = 0;
        step++;
        return false;
    }

    public override void Assert(Context c) => c.Check("viewed every floor", step == 4);

    public override void Teardown(Context c)
    {
        CrossLevelFireShow.Daylight(false);
        probe?.UnpatchAll(probe.Id);
    }
}

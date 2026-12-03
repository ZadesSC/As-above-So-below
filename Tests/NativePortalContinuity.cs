using System;
using System.Collections;
using System.IO;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Rwtf;
using Verse;
using Verse.AI;

public sealed class PortalContinuityFixture : FixtureProvider
{
    private readonly WorkshopParityFixture layout = new WorkshopParityFixture();

    public override FixtureContract Contract
    {
        get
        {
            var contract = layout.Contract;
            contract.Id = "aasb-portal-continuity";
            contract.Intent = "Displace a pawn during a native hold";
            contract.Interventions = contract.Interventions.Concat(new[] {
                "assigned-goto", "forced-crossing-animation", "same-job-position-displacement", "camera-focus"
            }).ToArray();
            return contract;
        }
    }

    public override void Setup(Context c) => layout.Setup(c);
    public override void Validate(Context c, string stage) => layout.Validate(c, stage);
}

public abstract class PortalContinuityScenario : Rwtf.Scenario
{
    protected static readonly IntVec3 Start = new IntVec3(53, 0, 25);
    protected static readonly IntVec3 Goal = new IntVec3(73, 0, 96);
    protected static readonly Type Transit = AccessTools.TypeByName("AsAboveSoBelow.ABWormholePather");
    public override string ProgressionMode => "native-frames-v1";
    public override string EvidenceLevel => "assigned-job";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };
    public override FixtureProvider Fixture => new PortalContinuityFixture();

    private string capture;
    private int frames;

    protected static Job Order(Pawn pawn, IntVec3 goal)
    {
        var order = JobMaker.MakeJob(JobDefOf.Goto, goal);
        order.playerForced = true;
        pawn.jobs.StartJob(order, JobCondition.InterruptForced);
        return order;
    }

    protected static T Field<T>(object record, string name) =>
        (T)AccessTools.Field(record.GetType(), name).GetValue(record);

    protected void Capture(Context c, Pawn pawn, string filename)
    {
        if (Environment.GetEnvironmentVariable("RWTF_RENDERED") != "1")
            return;

        AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABBandView"), "SetBand")
            .Invoke(null, new object[] { c.Map, pawn.Position.z / 64, false });
        Find.CameraDriver.SetRootPosAndSize(pawn.Position.ToVector3Shifted(), 13f);
        Find.Selector.ClearSelection();
        Find.Selector.Select(pawn);
        c.Map.debugDrawer.FlashCell(pawn.Position, 0.35f, "Pawn", 30);
        capture = Path.Combine(c.Output, filename);
        frames = 0;
        c.Event("portal-capture", new { filename, tick = c.Tick, position = pawn.Position.ToString() });
    }

    protected bool FinishCapture()
    {
        if (capture == null)
            return true;
        if (++frames == 2)
            UnityEngine.ScreenCapture.CaptureScreenshot(capture);
        if (!File.Exists(capture) || new FileInfo(capture).Length <= 8)
            return false;
        capture = null;
        return true;
    }
}

public sealed class NativeHoldDisplacementScenario : PortalContinuityScenario
{
    public override string Id => "aasb.pr7-hold-displacement";
    public override string Intent => "Displace a held pawn on the same job with unchanged permissions, then observe a fresh approach and crossing.";
    private static readonly IntVec3 Displaced = new IntVec3(55, 0, 33);
    private Pawn walker;
    private Job job;
    private int startTick;
    private int displacementTick;
    private int stage;
    private IntVec3 mouth;
    private object settings;
    private object previousAnimation;
    private System.Reflection.FieldInfo animation;
    private Building_Door near;
    private Building_Door far;
    private bool freshApproach;
    private bool observedReplan;
    private IDictionary Holds => (IDictionary)AccessTools.Field(Transit, "holding").GetValue(null);
    private bool Allowed => (bool)AccessTools.Method(
        AccessTools.TypeByName("AsAboveSoBelow.ABNativePortals"), "CanCarry")
        .Invoke(null, new object[] { walker, near, far });

    public override void Setup(Context c)
    {
        walker = c.SpawnPawn("displaced-walker", "Colonist", Start, Faction.OfPlayer);
        walker.drafter.Drafted = true;
        settings = AccessTools.Property(AccessTools.TypeByName("AsAboveSoBelow.ABMod"), "Settings").GetValue(null);
        animation = AccessTools.Field(settings.GetType(), "transitAnim");
        previousAnimation = animation.GetValue(settings);
        animation.SetValue(settings, true);
    }

    public override bool AdvanceNative(Context c)
    {
        if (!FinishCapture())
            return false;

        object hold = Holds[walker.thingIDNumber];
        switch (stage)
        {
            case 0:
                job = Order(walker, Goal);
                startTick = c.Tick;
                stage = 1;
                break;
            case 1 when hold != null:
                mouth = walker.Position;
                var edge = Field<object>(hold, "link");
                near = Field<Building_Door>(edge, "Near");
                far = Field<Building_Door>(edge, "Far");
                c.Check("owned native hold at an allowed ground-floor mouth",
                    Field<IntVec3>(edge, "Entry") == mouth && mouth.z < 64
                    && walker.CurJob == job && walker.pather.Moving && walker.pather.curPath != null
                    && walker.pather.nextCell == mouth && walker.pather.curPathRequest == null && Allowed
                    && Displaced.Standable(c.Map) && Displaced.DistanceTo(mouth) > 4);
                walker.Position = Displaced;
                displacementTick = c.Tick;
                c.Check("the displacement changed only the pawn position, with the hold and order still active",
                    walker.Position == Displaced && walker.CurJob == job && job.targetA.Cell == Goal
                    && Equals(Holds[walker.thingIDNumber], hold) && Allowed);
                stage = 2;
                break;
            case 2 when c.Tick > displacementTick:
                observedReplan = walker.Position == Displaced && walker.CurJob == job && Allowed && hold == null
                    && walker.pather.Moving && walker.pather.Destination.Cell == Goal;
                c.Check("the old hold cancelled at the displaced cell and replanned the same order without carrying",
                    observedReplan, new { position = walker.Position.ToString(), jobSame = walker.CurJob == job,
                        allowed = Allowed, hold = hold != null, moving = walker.pather.Moving,
                        destination = walker.pather.Destination.Cell.ToString() });
                if (observedReplan)
                    Capture(c, walker, "native-after-displacement.png");
                stage = 3;
                break;
            case 3 when walker.CurJob == job && hold != null && walker.Position == mouth:
                freshApproach = true;
                stage = 4;
                break;
            case 4 when walker.Position == Goal:
                stage = 5;
                Capture(c, walker, "native-after-fresh-crossing.png");
                break;
            case 5:
                return true;
        }
        return c.Tick - startTick > 1600;
    }

    public override void Assert(Context c) => c.Check(
        "same job returned to the mouth before crossing and reaching its original goal",
        observedReplan && freshApproach && walker.Position == Goal,
        new { observedReplan, freshApproach, position = walker.Position.ToString() });

    public override void AfterReload(Context c) => c.Check(
        "displaced pawn retained its achieved upper-floor position on final reload",
        c.Subject<Pawn>("displaced-walker").Position == Goal);

    public override void Teardown(Context c)
    {
        if (settings != null)
            animation.SetValue(settings, previousAnimation);
    }
}

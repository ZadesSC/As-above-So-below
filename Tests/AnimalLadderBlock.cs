using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using AsAboveSoBelow;
using HarmonyLib;
using RimWorld;
using Rwtf;
using Verse;
using Verse.AI;
using Verse.AI.Group;

// Issue #77: the optional "animals can't use ladders" setting. Build together with Tests/WorkshopParity.cs.
//
//   aasb.animal-ladders       Parameter "ladders" picks the startup state:
//       off            (default) setting off: nothing patched, animals climb
//       on             setting on: animals are refused, colonists climb, stairs still work, handlers lead animals
//                      by the stairs and don't pick a pen, hitching post or caravan spot behind a ladder
//       fail           setting on, our transpiler throws: one error, same behaviour as off
//       removed        setting on, another mod removes our patch before the game starts: the same
//   aasb.animal-ladders.vfe-architect   Parameter "ladders" = "on", with Vanilla Expanded Framework and VFE Architect:
//       both Region.Allows transpilers, patched in both orders.

/// <summary>Sets the startup state. Parameter "ladders", see above.</summary>
public sealed class LadderStartup : Mod
{
    internal const string OurId = "astryl.asabovesobelow.ladders";
    private const string OtherId = "aasb.test.other";

    internal static readonly string Mode = Environment.GetEnvironmentVariable("RWTF_PARAMETER_ladders") ?? "off";
    internal static readonly MethodInfo Allows = AccessTools.Method(typeof(Region), nameof(Region.Allows));
    internal static readonly Type Rule = AccessTools.TypeByName("AsAboveSoBelow.ABLadderAccess");
    internal static readonly List<string> Errors = new();
    internal static readonly List<string> VfeErrors = new();

    public LadderStartup(ModContentPack content) : base(content)
    {
        if (Mode == "off")
            return;
        new Harmony(OtherId).Patch(AccessTools.Method(typeof(Log), nameof(Log.Error), new[] { typeof(string) }),
            prefix: new HarmonyMethod(typeof(LadderStartup), nameof(CatchError)));
        // This mod loads before the one under test, so its settings don't exist yet. They do once the startup
        // queue runs, which is still before the static constructors that install the rule.
        LongEventHandler.ExecuteWhenFinished(Prepare);
    }

    private static void Prepare()
    {
        ABMod.Settings.blockAnimalLadders = true;
        if (Mode == "on")
            return;
        var harmony = new Harmony(OtherId);
        // Another mod with its own patch on the method, so the error has an owner to name.
        harmony.Patch(Allows, transpiler: new HarmonyMethod(typeof(LadderStartup), nameof(Unchanged)));
        if (Mode == "fail")
            harmony.Patch(AccessTools.Method(Rule, "CheckLadderFirst"),
                prefix: new HarmonyMethod(typeof(LadderStartup), nameof(Throw)));
        // Queued from here, this runs after the static constructors that install the rule.
        else if (Mode == "removed")
            LongEventHandler.ExecuteWhenFinished(Remove);
    }

    internal static bool WasInstalled, ErrorsAtRemoval;

    private static void Remove()
    {
        WasInstalled = Installed;
        ErrorsAtRemoval = Errors.Count > 0;
        new Harmony(OtherId).Unpatch(Allows, HarmonyPatchType.Transpiler, OurId);
    }

    internal static bool Installed =>
        Harmony.GetPatchInfo(Allows)?.Transpilers.Any(patch => patch.owner == OurId) == true;

    private static IEnumerable<CodeInstruction> Unchanged(IEnumerable<CodeInstruction> instructions) => instructions;

    private static void Throw() => throw new InvalidOperationException("forced install failure");

    private static bool CatchError(string text)
    {
        if (text.Contains("Animals can still use ladders"))
        {
            Errors.Add(text);
            return false;
        }
        if (text.Contains("PrisonerProof"))
            VfeErrors.Add(text);
        return true;
    }
}

public sealed class AnimalLadderFixture : FixtureProvider
{
    private readonly WorkshopParityFixture layout = new WorkshopParityFixture();

    public override FixtureContract Contract
    {
        get
        {
            var contract = layout.Contract;
            contract.Id = "aasb-animal-ladders";
            contract.Intent = "Two levels joined by a ladder, and later by stairs";
            contract.HorizonTicks = 30000;
            return contract;
        }
    }

    public override void Setup(Context c) => layout.Setup(c);
    public override void Validate(Context c, string stage) => layout.Validate(c, stage);
}

public abstract class LadderScenario : Rwtf.Scenario
{
    protected static readonly IntVec3 Home = new(60, 0, 33);
    protected static readonly IntVec3 Upper = new(60, 0, 97);
    protected static readonly IntVec3 LadderCell = new(64, 0, 30);

    public override string ProgressionMode => "native-frames-v1";
    public override string EvidenceLevel => "assigned-job";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override FixtureProvider Fixture => new AnimalLadderFixture();

    protected static Pawn Make(Context c, string kind, Faction faction, IntVec3 at)
    {
        Pawn pawn = PawnGenerator.GeneratePawn(new PawnGenerationRequest(c.Def<PawnKindDef>(kind), faction,
            forceGenerateNewPawn: true, canGeneratePawnRelations: false));
        return (Pawn)GenSpawn.Spawn(pawn, at, c.Map);
    }

    protected static bool Reach(Pawn pawn, IntVec3 cell, TraverseMode mode, bool bash = false) =>
        pawn.CanReach(cell, PathEndMode.OnCell, Danger.Deadly, bash, false, mode);

    protected static bool Route(Pawn pawn, IntVec3 cell, TraverseMode mode)
    {
        using var path = pawn.Map.pathFinder.FindPathNow(pawn.Position, cell, TraverseParms.For(pawn, Danger.Deadly, mode));
        return path?.Found == true;
    }

    protected static void Put(Pawn pawn, IntVec3 cell)
    {
        pawn.jobs.StopAll();
        pawn.roping?.BreakAllRopes();
        pawn.Position = cell;
        pawn.Notify_Teleported();
    }

    protected static void Go(Pawn pawn, IntVec3 cell)
    {
        var order = JobMaker.MakeJob(JobDefOf.Goto, cell);
        order.playerForced = true;
        pawn.jobs.StartJob(order, JobCondition.InterruptForced);
    }

    protected static bool Upstairs(Pawn pawn) => pawn.Position.z >= 64;

    protected static Building Place(Context c, string def, IntVec3 at, ThingDef stuff = null)
    {
        var thing = (Building)GenSpawn.Spawn(ThingMaker.MakeThing(c.Def<ThingDef>(def), stuff), at, c.Map);
        thing.SetFaction(Faction.OfPlayer);
        return thing;
    }
}

public sealed class AnimalLadderScenario : LadderScenario
{
    private static readonly IntVec3 StairCell = new(72, 0, 34);
    private static readonly TraverseMode[] Modes =
        { TraverseMode.ByPawn, TraverseMode.PassDoors, TraverseMode.PassAllDestroyableThings };

    private readonly List<(string name, Action start, Func<bool> done, int ticks)> steps = new();
    private int step = -1, startedAt;
    private Pawn handler, tame, wild, climber;
    private Building pen, hitch, stairs;
    private bool handlerClimbedLadder, animalClimbedLadder, releasedEarly;
    private Dictionary<int, int> floors = new();

    private static bool Blocked => LadderStartup.Mode == "on";

    public override string Id => "aasb.animal-ladders";
    public override string Intent => "Animals use ladders only while the optional block is off or unavailable";
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };
    public override string[] RequiredDefs => new[] { "AB2_LadderUp", "AB2_StairsUp", "PenMarker", "CaravanPackingSpot" };

    public override void Setup(Context c)
    {
        handler = c.SpawnPawn("handler", "Colonist", Home, Faction.OfPlayer);
        climber = c.SpawnPawn("climber", "Colonist", Home + IntVec3.North, Faction.OfPlayer);
        tame = c.SpawnPawn("tame", "Muffalo", Home + IntVec3.East, Faction.OfPlayer);
        wild = c.SpawnPawn("wild", "Muffalo", Home + IntVec3.South);
        foreach (Pawn pawn in new[] { handler, climber })
        {
            foreach (var bad in pawn.health.hediffSet.hediffs.Where(h => h.def.isBad).ToList())
                pawn.health.RemoveHediff(bad);
            pawn.drafter.Drafted = true;
        }

        steps.Add(("install", () => Install(c), () => true, 1));
        steps.Add(("ladder only", () => LadderOnly(c), () => true, 1));
        steps.Add(("climb", () =>
        {
            Put(climber, Home + IntVec3.North);
            Put(tame, LadderCell + IntVec3.West);
            Put(wild, LadderCell + new IntVec3(2, 0, 1));
            Go(climber, Upper);
            Go(tame, Upper);
            Go(wild, Upper);
        }, () => Upstairs(climber) && (Blocked || (Upstairs(tame) && Upstairs(wild))), 1500));
        steps.Add(("settle", () => { }, () => false, 200));
        steps.Add(("after climb", () =>
        {
            c.Check("the colonist climbed the ladder", Upstairs(climber));
            c.Check("tame and wild animals " + (Blocked ? "stayed down" : "climbed"),
                Upstairs(tame) == !Blocked && Upstairs(wild) == !Blocked,
                new { tame = tame.Position.ToString(), wild = wild.Position.ToString() });
            handler.drafter.Drafted = false;
            Put(tame, Home + IntVec3.East);
            Put(handler, Home);
            if (!Blocked)
                StartRoping();
        }, () => Blocked || Released(), 2500));
        steps.Add(("stairs", () =>
        {
            if (!Blocked)
            {
                c.Check("without the block the handler takes the animal up the ladder",
                    Upstairs(handler) && Upstairs(tame) && animalClimbedLadder && handlerClimbedLadder
                    && !tame.roping.IsRoped, Where());
                return;
            }
            stairs = Place(c, "AB2_StairsUp", StairCell, ThingDefOf.Steel);
            c.Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
            WithStairs(c);
            Put(wild, Home + IntVec3.South);
            Go(wild, Upper);
        }, () => !Blocked || Upstairs(wild), 2500));
        steps.Add(("rope by stairs", () =>
        {
            if (!Blocked)
                return;
            c.Check("a wild animal walks up the stairs", Upstairs(wild) && !animalClimbedLadder, Where());
            Put(handler, Home);
            Put(tame, Home + IntVec3.East);
            StartRoping();
        }, () => !Blocked || Released(), 4000));
        steps.Add(("end", () =>
        {
            if (Blocked)
                c.Check("the handler leads the animal up the stairs and lets go of it at the pen",
                    Upstairs(handler) && Upstairs(tame) && !handlerClimbedLadder && !animalClimbedLadder && !releasedEarly
                    && !tame.roping.IsRoped, Where());
            c.Check("startup problems were reported " + ExpectedErrors + " time(s) in all",
                LadderStartup.Errors.Count == ExpectedErrors, new { LadderStartup.Errors });
        }, () => true, 1));
    }

    private object Where() => new
    {
        handler = handler.Position.ToString(), tame = tame.Position.ToString(), wild = wild.Position.ToString(),
        handlerClimbedLadder, animalClimbedLadder, releasedEarly, job = handler.CurJobDef?.defName,
    };

    private static int ExpectedErrors => LadderStartup.Mode is "off" or "on" ? 0 : 1;

    private void StartRoping()
    {
        handlerClimbedLadder = animalClimbedLadder = releasedEarly = false;
        var job = JobMaker.MakeJob(JobDefOf.RopeRoamerToUnenclosedPen, tame, pen.Position + IntVec3.West, pen);
        job.ropeToUnenclosedPens = true;
        job.playerForced = true;
        handler.jobs.StartJob(job, JobCondition.InterruptForced);
    }

    private bool Released()
    {
        bool over = handler.CurJobDef != JobDefOf.RopeRoamerToUnenclosedPen;
        if (over && !Upstairs(tame))
            releasedEarly = true;
        return over;
    }

    private static void Install(Context c)
    {
        c.Check("our ladder patch is " + (Blocked ? "installed" : "not installed"), LadderStartup.Installed == Blocked);
        c.Check("the rule is " + (Blocked ? "on" : "off"),
            (bool)AccessTools.Field(LadderStartup.Rule, "active").GetValue(null) == Blocked);
        c.Check("startup problems were reported " + ExpectedErrors + " time(s)",
            LadderStartup.Errors.Count == ExpectedErrors
            && LadderStartup.Errors.All(text => text.Contains("aasb.test.other")), new { LadderStartup.Errors });
        if (LadderStartup.Mode == "removed")
            c.Check("our patch was in place until the other mod removed it", LadderStartup.WasInstalled
                && !LadderStartup.ErrorsAtRemoval);
        c.Check("routing between floors is active",
            (bool)AccessTools.Property(AccessTools.TypeByName("AsAboveSoBelow.ABNativePortals"), "Active").GetValue(null));
    }

    private void LadderOnly(Context c)
    {
        Put(tame, Home + IntVec3.East);
        Put(wild, Home + IntVec3.South);
        Put(handler, Home);
        Put(climber, Home + IntVec3.North);
        Faction raiders = Find.FactionManager.AllFactions.FirstOrDefault(f => !f.IsPlayer && f.def.humanlikeFaction
            && f.HostileTo(Faction.OfPlayer)) ?? throw new Unsupported("No hostile faction");
        var manhunter = Make(c, "Warg", null, Home + new IntVec3(2, 0, 2));
        manhunter.mindState.mentalStateHandler.TryStartMentalState(MentalStateDefOf.Manhunter, forced: true);
        var extra = new List<(string name, Pawn pawn)>
        {
            ("wild predator", Make(c, "Wolf_Timber", null, Home + new IntVec3(1, 0, 2))),
            ("manhunter", manhunter),
            ("raiders' animal", Make(c, "Muffalo", raiders, Home + new IntVec3(3, 0, 2))),
            ("insect", Make(c, "Megascarab", Faction.OfInsects, Home + new IntVec3(3, 0, 1))),
        };
        var raider = Make(c, "Pirate", raiders, Home + new IntVec3(2, 0, 1));
        c.Check("the hostile subjects are hostile", manhunter.InMentalState && raider.HostileTo(Faction.OfPlayer)
            && extra[2].pawn.HostileTo(Faction.OfPlayer));

        foreach (var (name, pawn) in extra.Concat(new[] { ("tame animal", tame), ("wild animal", wild) }))
        {
            var found = Modes.Select(mode => new[] { Reach(pawn, Upper, mode), Reach(pawn, Upper, mode, bash: true),
                Route(pawn, Upper, mode) }).ToList();
            c.Check(name + (Blocked ? " can't" : " can") + " get upstairs by ladder in any mode",
                found.All(row => row.All(x => x == !Blocked)), new { found });
            c.Check(name + " still gets around its own floor", Reach(pawn, new IntVec3(70, 0, 36), TraverseMode.ByPawn)
                && Route(pawn, new IntVec3(70, 0, 36), TraverseMode.ByPawn));
        }
        foreach (var (name, pawn) in new[] { ("colonist", climber), ("raider", raider) })
            c.Check(name + " can use the ladder in every mode",
                Modes.All(mode => Reach(pawn, Upper, mode) && Route(pawn, Upper, mode)));
        c.Check("a search without a pawn still uses the ladder",
            c.Map.reachability.CanReach(Home, Upper, PathEndMode.OnCell, TraverseParms.For(TraverseMode.PassDoors)));
        foreach (Pawn pawn in extra.Select(x => x.pawn).Append(raider))
            pawn.Destroy();

        pen = Place(c, "PenMarker", new IntVec3(58, 0, 98), ThingDefOf.WoodLog);
        hitch = Place(c, "CaravanPackingSpot", new IntVec3(66, 0, 98));
        c.Check("the animal is one that handlers rope", AnimalPenUtility.NeedsToBeManagedByRope(tame));
        CheckPicks(c, "a place behind a ladder is " + (Blocked ? "not picked" : "picked"), !Blocked);
    }

    private void CheckPicks(Context c, string name, bool expected)
    {
        // A handler who is not leading anything can climb, before and after the question.
        bool before = Reach(handler, Upper, TraverseMode.ByPawn);
        bool[] picks = Picks();
        c.Check(name, before && Reach(handler, Upper, TraverseMode.ByPawn) && picks.All(x => x == expected), picks);
    }

    private bool[] Picks() => new[]
    {
        AnimalPenUtility.AnySuitablePens(tame, true),
        AnimalPenUtility.ClosestSuitablePen(tame, true)?.parent == pen,
        AnimalPenUtility.GetPenAnimalShouldBeTakenTo(handler, tame, out _, forced: true, allowUnenclosedPens: true)?.parent == pen,
        AnimalPenUtility.GetHitchingPostAnimalShouldBeTakenTo(handler, tame, out _, forced: true) == hitch,
        GatherAnimalsAndSlavesForCaravanUtility.CanRoperTakeAnimalToDest(handler, tame, hitch.Position),
    };

    private void WithStairs(Context c)
    {
        Put(tame, Home + IntVec3.East);
        Put(wild, Home + IntVec3.South);
        Put(handler, Home);
        c.Check("with stairs, animals get upstairs in every mode",
            new[] { tame, wild }.All(pawn => Modes.All(mode => Reach(pawn, Upper, mode) && Route(pawn, Upper, mode))));
        CheckPicks(c, "with stairs, a place upstairs is picked", true);
        // The handler may not use the stairs, so the only way left for both of them is the ladder.
        stairs.SetForbidden(true);
        bool[] picks = Picks();
        c.Check("with the stairs forbidden, the handler picks nothing upstairs",
            !picks[2] && !picks[3] && !picks[4] && Reach(handler, Upper, TraverseMode.ByPawn), picks);
        stairs.SetForbidden(false);
    }

    public override bool AdvanceNative(Context c)
    {
        foreach (Pawn pawn in new[] { handler, tame, wild })
        {
            int floor = Upstairs(pawn) ? 1 : 0;
            if (floors.TryGetValue(pawn.thingIDNumber, out int was) && was == 0 && floor == 1
                && pawn.Position.InHorDistOf(LadderCell + new IntVec3(0, 0, 64), 2.9f))
            {
                if (pawn == handler) handlerClimbedLadder = true;
                else animalClimbedLadder = true;
            }
            floors[pawn.thingIDNumber] = floor;
        }
        if (step >= 0 && !steps[step].done() && c.Tick - startedAt < steps[step].ticks)
            return false;
        if (++step == steps.Count)
            return true;
        c.Event("step", new { steps[step].name, tick = c.Tick });
        startedAt = c.Tick;
        steps[step].start();
        return false;
    }

    public override void Assert(Context c) => c.Check("every step ran", step == steps.Count, new { step });

    public override void AfterReload(Context c)
    {
        Install(c);
        var loaded = c.Subject<Pawn>("tame");
        c.Check("the animal is still upstairs after a reload", Upstairs(loaded));
        // Without the stairs, the ladder is the only way down. Removing one end may remove the other.
        foreach (Thing stair in c.Map.listerThings.AllThings.Where(t => t.def.defName.StartsWith("AB2_Stairs")).ToList())
            if (!stair.Destroyed)
                stair.Destroy();
        c.Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
        c.Check("the rule holds after a reload", Reach(loaded, Home, TraverseMode.ByPawn) == !Blocked
            && Reach(c.Subject<Pawn>("climber"), Home, TraverseMode.ByPawn));
    }
}

public sealed class LadderVfeScenario : LadderScenario
{
    private const string VfeId = "vanillaexpanded.furniture.architect";

    public override string Id => "aasb.animal-ladders.vfe-architect";
    public override string Intent => "Our Region.Allows transpiler and VFE Architect's work in either order";
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2", "VanillaExpanded.VFEArchitect" };
    public override string EvidenceLevel => "direct-api";

    private Pawn colonist, prisoner, escapee, raider, tame, wild;
    private Building_Door proof, plain;
    private bool done;

    public override void Setup(Context c)
    {
        colonist = c.SpawnPawn("colonist", "Colonist", Home, Faction.OfPlayer);
        prisoner = c.SpawnPawn("prisoner", "Colonist", Home + IntVec3.North, Faction.OfPlayer);
        tame = c.SpawnPawn("tame", "Muffalo", Home + IntVec3.East, Faction.OfPlayer);
        wild = c.SpawnPawn("wild", "Muffalo", Home + IntVec3.South);
        ThingDef proofDef = DefDatabase<ThingDef>.AllDefs.First(def => typeof(Building_Door).IsAssignableFrom(def.thingClass)
            && def.modExtensions?.Any(x => x.GetType().Name == "BuildingExtension_PrisonerProof") == true);
        proof = (Building_Door)Place(c, proofDef.defName, new IntVec3(68, 0, 36), GenStuff.DefaultStuffFor(proofDef));
        plain = (Building_Door)Place(c, "Door", new IntVec3(72, 0, 36), ThingDefOf.Steel);
    }

    public override bool AdvanceNative(Context c)
    {
        if (done)
            return true;
        done = true;
        foreach (Pawn pawn in new[] { colonist, prisoner, tame, wild })
            Put(pawn, pawn == tame ? Home + IntVec3.East : pawn == wild ? Home + IntVec3.South
                : pawn == prisoner ? Home + IntVec3.North : Home);
        prisoner.guest.SetGuestStatus(Faction.OfPlayer, GuestStatus.Prisoner);
        Faction raiders = Find.FactionManager.AllFactions.First(f => !f.IsPlayer && f.def.humanlikeFaction
            && f.HostileTo(Faction.OfPlayer));
        raider = Make(c, "Pirate", raiders, Home + new IntVec3(2, 0, 2));
        escapee = Make(c, "Pirate", raiders, Home + new IntVec3(3, 0, 2));
        escapee.guest.SetGuestStatus(Faction.OfPlayer, GuestStatus.Prisoner);
        c.Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();

        var ours = Single(LadderStartup.OurId);
        var vfe = Single(VfeId);
        c.Check("both transpilers are installed after a normal startup", ours != null && vfe != null, Order());
        if (ours == null || vfe == null)
            return true;
        Judge("startup order (" + string.Join(", ", Order()) + ")");

        // What VFE's transpiler does when ours is absent.
        Unpatch(LadderStartup.OurId);
        // VFE means to refuse a prisoner who can bash at its own doors, and nobody else.
        var breakout = new LordJob_PrisonBreak(Home, Home, -1);
        LordMaker.MakeNewLord(escapee.Faction, breakout, c.Map, new[] { escapee });
        c.Check("the escaping prisoner and the raider are hostile to the doors",
            escapee.IsPrisoner && escapee.HostileTo(proof) && raider.HostileTo(proof));
        string vfeAlone = Doors();
        foreach (var order in new[] { new[] { (LadderStartup.OurId, ours), (VfeId, vfe) },
            new[] { (VfeId, vfe), (LadderStartup.OurId, ours) } })
        {
            Unpatch(LadderStartup.OurId);
            Unpatch(VfeId);
            foreach (var (id, method) in order)
                new Harmony(id).Patch(LadderStartup.Allows, transpiler: new HarmonyMethod(method));
            string name = string.Join(" then ", order.Select(x => x.Item1));
            c.Check("patched in the order asked for: " + name, Order().SequenceEqual(order.Select(x => x.Item1)), Order());
            Judge(name);
            string both = Doors();
            c.Check("VFE's doors behave as with VFE's patch alone: " + name, both == vfeAlone, new { both, vfeAlone });
        }
        raider.Destroy();
        escapee.Destroy();
        return true;

        void Judge(string order)
        {
            c.Map.reachability.ClearCache();
            c.Check("VFE reported no transpiler failure: " + order, LadderStartup.VfeErrors.Count == 0, LadderStartup.VfeErrors);
            c.Check("animals are refused at the ladder: " + order, new[] { tame, wild }.All(pawn =>
                !Reach(pawn, Upper, TraverseMode.ByPawn) && !Reach(pawn, Upper, TraverseMode.PassDoors)
                && !Reach(pawn, Upper, TraverseMode.PassAllDestroyableThings) && !Route(pawn, Upper, TraverseMode.ByPawn)));
            c.Check("the colonist climbs: " + order, Reach(colonist, Upper, TraverseMode.ByPawn)
                && Route(colonist, Upper, TraverseMode.ByPawn));
        }
    }

    private static MethodInfo Single(string owner) =>
        Harmony.GetPatchInfo(LadderStartup.Allows)?.Transpilers.SingleOrDefault(p => p.owner == owner)?.PatchMethod;

    private static string[] Order() => Harmony.GetPatchInfo(LadderStartup.Allows).Transpilers
        .OrderBy(p => p.index).Select(p => p.owner).ToArray();

    private static void Unpatch(string owner) =>
        new Harmony(owner).Unpatch(LadderStartup.Allows, HarmonyPatchType.Transpiler, owner);

    /// <summary>Region.Allows for each door and basher, as text so two states can be compared.</summary>
    private string Doors()
    {
        var rows = new List<string>();
        foreach (Building_Door door in new[] { proof, plain })
            foreach (var (name, pawn) in new[] { ("prisoner", prisoner),
                ("escaping prisoner", escapee), ("raider", raider), ("colonist", colonist), ("wild animal", wild), ("no pawn", null) })
                foreach (bool bash in new[] { true, false })
                {
                    var parms = new TraverseParms { pawn = pawn, mode = TraverseMode.ByPawn, maxDanger = Danger.Deadly, canBashDoors = bash };
                    string answer;
                    try { answer = door.GetRegion(RegionType.Set_All).Allows(parms, false).ToString(); }
                    catch (Exception e) { answer = e.GetType().Name; }
                    rows.Add($"{(door == proof ? "proof" : "plain")}/{name}/{(bash ? "bash" : "no bash")}"
                        + $"{(pawn != null && pawn.HostileTo(door) ? "/hostile" : "")}={answer}");
                }
        return string.Join("; ", rows);
    }

    public override void Assert(Context c) => c.Check("ran", done);
}

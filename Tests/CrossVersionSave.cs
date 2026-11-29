using System;
using System.Collections.Generic;
using System.Linq;
using AsAboveSoBelow;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Rwtf;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;

// Cross-version check for PR #34: build a save on dev (eefeaa8) holding a ladder blueprint, a stairs frame with
// materials delivered, a finished ladder pair and a legacy shared middle ladder; then load that save with this build.
// Compiles against both builds (nothing added by the PR is named). Run it twice with two host configs whose
// fixtureContract mirrors CrossFixture.Contract and whose AASB mod path / extension reference point at a dev checkout
// and at this checkout:
//   rwtf --config dev.json run --version 1.7 --case aasb.cross-version --rendered --ticks 2000 --tag dev
//   rwtf --config pr.json  run --version 1.7 --case aasb.cross-version --rendered --ticks 2000 //        --fixture <dev run>/candidate.rws
public sealed class CrossFixture : FixtureProvider, IFixturePersistence
{
    public override FixtureContract Contract => new FixtureContract
    {
        Id = "aasb-cross-version", Version = "1", Intent = "3-floor AASB map saved on dev, loaded on the PR build",
        HorizonTicks = 16000, Capabilities = new[] { "generated-map", "environment", "save-reload" },
        Interventions = new[] { "configured-three-bands", "storyteller-disabled", "fixed-weather-temperature",
            "ambient-wildlife-disabled", "setup-pawn-world-retirement", "controlled-test-plots" },
        Invariants = new Dictionary<string, double> { { "mapWidth", 192 }, { "bands", 3 } },
    };

    public string StateVersion => "1";
    public List<FixtureStateField> CaptureState(Context c) => new List<FixtureStateField>();
    public void RestoreState(Context c, List<FixtureStateField> state) =>
        c.Check("fixture has no extra state", state.Count == 0);

    public override void Setup(Context c)
    {
        var modType = AccessTools.TypeByName("AsAboveSoBelow.ABMod");
        var settings = AccessTools.Property(modType, "Settings")?.GetValue(null) ?? AccessTools.Field(modType, "Settings").GetValue(null);
        var multi = AccessTools.Field(settings.GetType(), "multiLevel");
        var old = multi.GetValue(settings);
        multi.SetValue(settings, false);
        try { new MapRecipe { Size = 192, Seed = 34034, Biome = "Desert", Weather = "Clear", Temperature = 21 }.Generate(c); }
        finally { multi.SetValue(settings, old); }
        foreach (var extra in Find.Maps.Where(m => m != c.Map).ToList())
        {
            foreach (var p in extra.mapPawns.AllPawnsSpawned.ToList()) Retire(p);
            Current.Game.DeinitAndRemoveMap(extra, false);
        }
        c.ConfigureEnvironment(new EnvironmentPolicy { Weather = "Clear", OutdoorC = 21, Storyteller = false,
            RandomDiseases = false, RandomMentalStates = false, SuppressWildlife = true });
        foreach (var p in c.Map.mapPawns.AllPawnsSpawned.ToList()) Retire(p);
        var bands = ABBands.CompOf(c.Map);
        AccessTools.Method(typeof(ABBandMap), "Setup").Invoke(bands, new object[] { 3, 62, 1 });
        AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABBandedGeneration"), "Carve").Invoke(null, new object[] { c.Map, bands });
        AccessTools.Method(typeof(ABBandMap), "FinalizeInit").Invoke(bands, null);
        c.Map.roofCollapseBuffer.Clear();
        c.Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
    }

    public override void Validate(Context c, string stage)
    {
        var pass = c.Map.Size.x == 192 && ABBands.CompOf(c.Map).bandCount == 3;
        c.Check("fixture " + stage, pass);
        c.Event("fixture-validation", new { stage, supported = true, passed = pass, invariants = Contract.Invariants });
    }

    internal static void Retire(Pawn p)
    {
        p.GetLord()?.Notify_PawnLost(p, PawnLostCondition.ExitedMap);
        p.ownership?.UnclaimAll(); p.jobs?.StopAll(); p.DeSpawn();
        Find.WorldPawns.PassToWorld(p, PawnDiscardDecideMode.KeepForever);
    }
}

public sealed class CrossVersionCase : Rwtf.Scenario, IFixturePersistence
{
    private const int Basement = 0, Surface = 64, Sky = 128, Z = 25;
    private static IntVec3 At(int x, int floor, int z = Z) => new IntVec3(x, 0, z + floor);
    private bool _loaded;
    private static bool s_keepCamera;
    private Harmony _harmony;

    public override string Id => "aasb.cross-version";
    public override string Intent => "A save made on dev loads on the PR build: markers, construction, routes, legacy hub";
    public override string EvidenceLevel => "direct-api";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };
    public override FixtureProvider Fixture => new CrossFixture();
    public string StateVersion => "1";
    public List<FixtureStateField> CaptureState(Context c) => new List<FixtureStateField>();

    private static bool JumpPrefix() => !s_keepCamera;

    public override void Setup(Context c)
    {
        var map = c.Map;
        foreach (var cell in CellRect.FromLimits(14, Z - 5 + Surface, 60, Z + 5 + Surface).Cells)
        {
            Clear(map, cell);
            map.terrainGrid.SetTerrain(cell, c.Def<TerrainDef>("Gravel"));
            map.roofGrid.SetRoof(cell, null);
            map.fogGrid.Unfog(cell);
        }
        foreach (var cell in CellRect.FromLimits(14, Z - 5, 60, Z + 5).Cells)
        {
            Clear(map, cell);
            map.terrainGrid.SetTerrain(cell, c.Def<TerrainDef>("Gravel"));
            map.roofGrid.SetRoof(cell, RoofDefOf.RoofRockThick);
            map.fogGrid.Unfog(cell);
        }
        for (var x = 14; x <= 63; x += 4)
        {
            GenSpawn.Spawn(c.Def<ThingDef>("Granite"), At(Math.Min(x, 60), Basement, Z - 5), map);
            GenSpawn.Spawn(c.Def<ThingDef>("Granite"), At(Math.Min(x, 60), Basement, Z + 5), map);
        }
        for (var x = 46; x <= 56; x += 5)
        {
            Build(c, "Column", At(x, Surface, Z - 3), "Steel");
            Build(c, "Column", At(x, Surface, Z + 3), "Steel");
        }
        foreach (var cell in CellRect.FromLimits(46, Z - 3 + Surface, 56, Z + 3 + Surface).Cells)
            map.roofGrid.SetRoof(cell, RoofDefOf.RoofConstructed);
        // The sky plot is cleared too: the sky band can generate rock, which would block the top ladder's approach.
        foreach (var cell in CellRect.FromLimits(46, Z - 3 + Sky, 56, Z + 3 + Sky).Cells)
        {
            Clear(map, cell);
            map.fogGrid.Unfog(cell);
        }
        map.roofCollapseBuffer.Clear();
        ABBands.CompOf(map).Open(0);
        ABBands.CompOf(map).Open(2);
        map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();

        var ladderDef = c.Def<ThingDef>("AB2_LadderDown");
        GenConstruct.PlaceBlueprintForBuild(ladderDef, At(20, Surface), map, Rot4.North, Faction.OfPlayer,
            GenStuff.DefaultStuffFor(ladderDef));
        var stairsDef = c.Def<ThingDef>("AB2_StairsDown");
        var frame = (Frame)ThingMaker.MakeThing(stairsDef.frameDef, GenStuff.DefaultStuffFor(stairsDef));
        frame.SetFactionDirect(Faction.OfPlayer);
        GenSpawn.Spawn(frame, At(30, Surface), map, Rot4.North);
        foreach (var cost in frame.TotalMaterialCost())
        {
            var t = ThingMaker.MakeThing(cost.thingDef);
            t.stackCount = cost.count;
            frame.resourceContainer.TryAdd(t);
        }
        frame.workDone = frame.WorkToBuild * 0.8f;
        var pair = Link(c, "AB2_LadderDown", At(40, Surface));
        var bottom = Link(c, "AB2_LadderUp", At(50, Basement));
        var middle = bottom.Counterparts.FirstOrDefault(x => x != null && x.Spawned);
        var flag = AccessTools.Field(typeof(Building_ABStairs2), "spawningCounterpart");
        flag.SetValue(null, true);
        Building_ABStairs2 top;
        try { top = Link(c, "AB2_LadderDown", At(50, Sky)); }
        finally { flag.SetValue(null, false); }
        var add = AccessTools.Method(typeof(Building_ABStairs2), "AddCounterpart");
        add.Invoke(top, new object[] { middle });
        add.Invoke(middle, new object[] { top });
        ABWormhole.Link(top, middle);
        c.Check("dev save: blueprint, supplied frame, a ladder pair and a shared middle ladder are set up",
            pair.Counterparts.Count == 1 && middle != null && middle.Counterparts.Count == 2
            && frame.resourceContainer.TotalStackCount > 0);
        c.Event("build", new { markerDef = DefDatabase<ThingDef>.GetNamedSilentFail("AB_PlannedLanding") != null });
    }

    public void RestoreState(Context c, List<FixtureStateField> state)
    {
        _loaded = true;
        var map = c.Map;
        var markerDef = DefDatabase<ThingDef>.GetNamedSilentFail("AB_PlannedLanding");
        c.Check("PR build: the planned-landing def is loaded", markerDef != null);
        if (markerDef == null) return;
        // Every planned-landing def (one per landing size), not only the 1x1 one.
        var markers = map.listerThings.AllThings.Where(t => t.def.thingClass == markerDef.thingClass).ToList();
        var source = markerDef.thingClass.GetProperty("Source");
        List<Thing> Of(Thing src) => markers.Where(m => source.GetValue(m) == src).ToList();
        List<IntVec3> CellsOf(Thing src) => Of(src).SelectMany(m => m.OccupiedRect().Cells).ToList();
        var blueprint = At(20, Surface).GetThingList(map).OfType<Blueprint>().FirstOrDefault();
        var frame = At(30, Surface).GetThingList(map).OfType<Frame>().FirstOrDefault();
        var bpCells = CellsOf(blueprint);
        var frameCells = CellsOf(frame);
        var frameFar = GenAdj.OccupiedRect(At(30, Basement), Rot4.North, c.Def<ThingDef>("AB2_StairsUp").Size);
        c.Check("load: the dev blueprint got its marker on the right cell", blueprint != null && bpCells.Count == 1
            && bpCells[0] == At(20, Basement), new { cells = bpCells.Select(x => x.ToString()) });
        c.Check("load: the dev frame got one marker covering both landing cells", frame != null && Of(frame).Count == 1
            && frameCells.Count == 2 && frameCells.All(frameFar.Contains), new { cells = frameCells.Select(x => x.ToString()) });
        c.Check("load: the frame kept its materials", frame != null && frame.resourceContainer.TotalStackCount > 0);
        c.Event("markers", new { total = markers.Count });
    }

    public override void Assert(Context c)
    {
        if (!_loaded)
        {
            c.Check("dev run: nothing to assert beyond setup", true);
            return;
        }
        var map = c.Map;
        var frame = At(30, Surface).GetThingList(map).OfType<Frame>().FirstOrDefault();
        var pawn = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer,
            forceGenerateNewPawn: true, canGeneratePawnRelations: false));
        GenSpawn.Spawn(pawn, At(34, Surface), map);
        frame?.CompleteConstruction(pawn);
        var stairs = At(30, Surface).GetThingList(map).OfType<Building_ABStairs2>().FirstOrDefault();
        c.Check("construction: the dev frame completes normally and links", stairs != null
            && stairs.Counterparts.Any(x => x != null && x.Spawned));
        var markerDef = DefDatabase<ThingDef>.GetNamedSilentFail("AB_PlannedLanding");
        c.Check("construction: its markers are gone", !At(30, Basement).GetThingList(map).Any(t => t.def == markerDef)
            && !At(30, Basement, Z + 1).GetThingList(map).Any(t => t.def == markerDef));
        bool Reach(IntVec3 a, IntVec3 b) => map.reachability.CanReach(a, b, PathEndMode.OnCell,
            TraverseParms.For(TraverseMode.PassDoors, Danger.Deadly));
        c.Check("routes: the dev ladder pair still routes", Reach(At(40, Surface, Z + 2), At(40, Basement, Z + 2)));
        bool lower = Reach(At(50, Basement, Z + 2), At(50, Surface, Z + 2));
        bool upper = Reach(At(50, Sky, Z + 2), At(50, Surface, Z + 2));
        string Things(IntVec3 x) => string.Join(",", x.GetThingList(map).Select(t => t.def.defName));
        c.Check("routes: both routes of the dev shared ladder still work", lower && upper, new
        {
            lower, upper,
            links = new[] { Basement, Surface, Sky }.Select(b => At(50, b).GetThingList(map).OfType<Building_ABStairs2>()
                .Select(l => l.def.defName + "@" + l.Position + " -> " + string.Join(",", l.Counterparts.Where(x => x != null)
                .Select(x => x.Position + (x.Spawned ? "" : "(despawned)"))) + " inspect: " + l.GetInspectString())).SelectMany(x => x),
            cells = new[] { Basement, Surface, Sky }.SelectMany(b => new[] { 0, 1, 2 }.Select(dz => At(50, b, Z + dz)))
                .Select(x => x + ": " + Things(x) + " walk=" + x.Walkable(map)),
        });
        var top = At(50, Sky).GetThingList(map).OfType<Building_ABStairs2>().FirstOrDefault();
        top?.Destroy(DestroyMode.Deconstruct);
        var middle = At(50, Surface).GetThingList(map).OfType<Building_ABStairs2>().FirstOrDefault();
        var bottom = At(50, Basement).GetThingList(map).OfType<Building_ABStairs2>().FirstOrDefault();
        c.Check("legacy hub: removing the top ladder keeps the middle and the basement route", top != null && middle != null
            && bottom != null && bottom.Counterparts.Any(x => x == middle) && Reach(At(50, Basement, Z + 2), At(50, Surface, Z + 2)));
        pawn.DeSpawn();
        Find.WorldPawns.PassToWorld(pawn, PawnDiscardDecideMode.Discard);
    }

    public override void AfterReload(Context c)
    {
        if (!_loaded) return;
        _harmony = new Harmony("aasb.test.cross-version");
        _harmony.Patch(AccessTools.Method(typeof(CameraDriver), nameof(CameraDriver.JumpToCurrentMapLoc), new[] { typeof(IntVec3) }),
            prefix: new HarmonyMethod(typeof(CrossVersionCase), nameof(JumpPrefix)));
        s_keepCamera = true;
        ABBandView.SetBand(c.Map, 0, false);
        Find.CameraDriver.SetRootPosAndSize(new Vector3(26.5f, 0f, Z + .5f), 7f);
        Messages.Clear();
    }

    public override void Teardown(Context c)
    {
        s_keepCamera = false;
        _harmony?.UnpatchAll(_harmony.Id);
    }

    private static void Clear(Map map, IntVec3 cell)
    {
        foreach (var t in cell.GetThingList(map).ToList())
        {
            if (t is Pawn p) CrossFixture.Retire(p);
            else if (t.def.destroyable) t.Destroy();
            else t.DeSpawn();
        }
    }

    private static void Build(Context c, string def, IntVec3 at, string stuff)
    {
        var t = ThingMaker.MakeThing(c.Def<ThingDef>(def), c.Def<ThingDef>(stuff));
        t.SetFactionDirect(Faction.OfPlayer);
        GenSpawn.Spawn(t, at, c.Map);
    }

    private static Building_ABStairs2 Link(Context c, string def, IntVec3 at)
    {
        var d = c.Def<ThingDef>(def);
        var t = ThingMaker.MakeThing(d, GenStuff.DefaultStuffFor(d));
        t.SetFactionDirect(Faction.OfPlayer);
        return (Building_ABStairs2)GenSpawn.Spawn(t, at, c.Map, Rot4.North);
    }
}

using System;
using System.Linq;
using AsAboveSoBelow;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Rwtf;
using Verse;

// Build with RandomFloors.cs and FloorEdges.cs in the same adapter.
public sealed class GenerationPlacementFixture : RandomFloorsGenFixture
{
    protected override string ContractId => "aasb-generation-placement";
    protected override string Biome => "TemperateForest";
    protected override string Mutator => "AncientHeatVent";
    protected override int Seed => 65002;

    private static Context context;
    private static Map ordinaryMap;
    private static bool replayChecked;
    private static int[] generatedVents;

    protected override Map GenerateColony(MapParent parent, Map placeholder, Context c)
    {
        context = c;
        ordinaryMap = placeholder;
        replayChecked = false;
        generatedVents = Array.Empty<int>();
        var probe = new Harmony("aasb.test.generation-placement");
        var scope = AccessTools.TypeByName("AsAboveSoBelow.ABBandScope");
        var generation = AccessTools.TypeByName("AsAboveSoBelow.ABBandedGeneration");
        try
        {
            probe.Patch(AccessTools.Method(typeof(GenStep_Animals), nameof(GenStep_Animals.Generate)),
                prefix: new HarmonyMethod(typeof(GenerationPlacementFixture), nameof(BeforeAnimals)));
            probe.Patch(AccessTools.Method(scope, "Push"),
                postfix: new HarmonyMethod(typeof(GenerationPlacementFixture), nameof(AfterScopePush)));
            probe.Patch(AccessTools.Method(generation, "Carve"),
                prefix: new HarmonyMethod(typeof(GenerationPlacementFixture), nameof(BeforeCarve)));
            Map map = base.GenerateColony(parent, placeholder, c);
            c.Check("decoration replay reached the picker assertions", replayChecked);
            var bands = ABBands.CompOf(map);
            CellRect ground = bands.RectOfBand(bands.surfaceBand);
            var vents = map.listerThings.ThingsOfDef(DefDatabase<ThingDef>.GetNamed("AncientHeatVent"));
            c.Check("generated vent identities survive the carve and their footprints stay on ground",
                generatedVents.Length > 0 && generatedVents.SequenceEqual(vents.Select(vent => vent.thingIDNumber).OrderBy(id => id))
                    && vents.All(vent => vent.OccupiedRect().Cells.All(ground.Contains)));
            return map;
        }
        finally
        {
            probe.UnpatchAll(probe.Id);
            ordinaryMap = null;
            context = null;
            generatedVents = null;
        }
    }

    private static void BeforeAnimals(Map map)
    {
        var pending = AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABBandedGeneration"), "TryPendingSurfaceRect");
        object[] args = { map, default(CellRect), 0 };
        if (!(bool)pending.Invoke(null, args))
            return;

        var ground = (CellRect)args[1];
        context.Check("Map.Center is the ground centre during colony generation", map.Center == ground.CenterCell);
        float target = (float)AccessTools.PropertyGetter(typeof(WildAnimalSpawner), "DesiredTotalAnimalWeight")
            .Invoke(map.wildAnimalSpawner, null);
        float expected = ground.Area / (10000f / map.Biome.animalDensity);
        context.Check("starting animal weight target uses the ground area", Math.Abs(target - expected) < 0.001f,
            new { target, expected });
        CheckPickers(map, ground, "generation");
        CheckOrdinaryMap("generation");
    }

    private static void AfterScopePush(Map map, CellRect rect)
    {
        ABBandMap bands = ABBands.CompOf(map);
        if (replayChecked || bands?.Banded != true || rect == bands.RectOfBand(bands.surfaceBand))
            return;

        replayChecked = true;
        CheckPickers(map, rect, "replay");
        CheckOrdinaryMap("replay");
    }

    private static void BeforeCarve(Map map)
    {
        generatedVents = map.listerThings.ThingsOfDef(DefDatabase<ThingDef>.GetNamed("AncientHeatVent"))
            .Select(vent => vent.thingIDNumber).OrderBy(id => id).ToArray();
    }

    private static void CheckPickers(Map map, CellRect rect, string stage)
    {
        Rand.PushState(6799);
        try
        {
            CellRect interior = rect.ContractedBy(4);
            bool picks = Enumerable.Range(0, 64).All(_ =>
                rect.Contains(CellFinder.RandomCell(map)) &&
                CellFinderLoose.TryFindRandomNotEdgeCellWith(4, _ => true, map, out IntVec3 inset) &&
                interior.Contains(inset));
            context.Check(stage + " both pickers use the selected floor and respect the margin", picks);

            int calls = 0;
            bool offFloor = CellFinder.TryFindRandomCell(map, cell =>
            {
                calls++;
                return !rect.Contains(cell);
            }, out IntVec3 failedPick);
            context.Check(stage + " exhaustive fallback visits only the floor and rejects an off-floor validator",
                !offFloor && calls == 1000 + rect.Area && rect.Contains(failedPick), new { calls, rect.Area, offFloor });

            calls = 0;
            bool found = CellFinder.TryFindRandomCell(map, cell => ++calls > 1000 && cell == rect.CenterCell, out IntVec3 result);
            context.Check(stage + " exhaustive fallback returns an accepted cell",
                found && calls == 1000 + rect.Area && result == rect.CenterCell);
        }
        finally
        {
            Rand.PopState();
        }
    }

    private static void CheckOrdinaryMap(string stage)
    {
        Rand.PushState(6700);
        try
        {
            IntVec3 farEdge = new IntVec3(ordinaryMap.Size.x - 1, 0, ordinaryMap.Size.z - 1);
            int calls = 0;
            bool found = CellFinder.TryFindRandomCell(ordinaryMap,
                cell => ++calls > 1000 && cell == farEdge, out IntVec3 result);
            context.Check(stage + " unrelated ordinary map retains the full-map fallback",
                found && calls == 1000 + ordinaryMap.Area && result == farEdge);
        }
        finally
        {
            Rand.PopState();
        }
    }
}

public sealed class GenerationPlacementScenario : Rwtf.Scenario
{
    public override string Id => "aasb.generation-placement";
    public override string Intent => "Keep placement searches and wild animal targets on a single floor during colony generation";
    public override string ProgressionMode => "native-frames-v1";
    public override bool AdvanceNative(Context c) => true;
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "ludeon.rimworld.odyssey", "astryl.AsAboveSoBelow2" };
    public override FixtureProvider Fixture => new GenerationPlacementFixture();

    public override void Assert(Context c)
    {
        Map map = c.Map;
        var bands = ABBands.CompOf(map);
        CellRect ground = bands.RectOfBand(bands.surfaceBand);
        float target = (float)AccessTools.PropertyGetter(typeof(WildAnimalSpawner), "DesiredTotalAnimalWeight")
            .Invoke(map.wildAnimalSpawner, null);
        float expected = ground.Area / (10000f / map.Biome.animalDensity);
        c.Check("the live wild animal cap still uses one floor", Math.Abs(target - expected) < 0.001f);
    }
}

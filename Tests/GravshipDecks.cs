using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using AsAboveSoBelow;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Rwtf;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;

public sealed class GravshipDecksPassengers : GravshipDecks
{
    public override string Id => "gravship.decks.passengers";
    protected override bool CheckPassengers => true;
    protected override string StopAt => "flight";
}

public sealed class GravshipDecksSurfacePassengers : GravshipDecks
{
    public override string Id => "gravship.decks.surface-passengers";
    protected override bool CheckPassengers => true;
    protected override bool SingleDeck => true;
}

public sealed class GravshipDecksLeftBehind : GravshipDecks
{
    public override string Id => "gravship.decks.left";
    protected override bool LeftBehind => true;
}

public sealed class GravshipDecksLeftFlight : GravshipDecks
{
    public override string Id => "gravship.decks.left-flight";
    protected override bool LeftBehind => true;
    protected override string StopAt => "flight";
}

public sealed class GravshipDecksLeftUnanchored : GravshipDecks
{
    public override string Id => "gravship.decks.left-away";
    protected override bool LeftBehind => true;
    protected override bool Anchored => false;
}

public sealed class DeckTestZone : Zone
{
    public DeckTestZone() { }
    public DeckTestZone(ZoneManager manager) : base("Deck test", manager) { }
    protected override Color NextZoneColor => Color.blue;
}

public sealed class GravshipDecksEquipment : GravshipDecks
{
    public override string Id => "gravship.decks.equipment";
    protected override bool Equipment => true;
}

public sealed class GravshipDecksUnlinked : GravshipDecks
{
    public override string Id => "gravship.decks.unlinked";
    protected override bool Equipment => true;
    protected override bool UnlinkedExtender => true;
    protected override Rot4 LandingRotation => Rot4.South;
}

public sealed class GravshipDecksEquipmentFlight : GravshipDecks
{
    public override string Id => "gravship.decks.equipment-flight";
    protected override bool Equipment => true;
    protected override string StopAt => "flight";
    protected override Rot4 LandingRotation => Rot4.West;
}

public sealed class GravshipDecksOrdinary : GravshipDecks
{
    public override string Id => "gravship.decks.ordinary";
    protected override bool OrdinaryCargo => true;
}

public sealed class GravshipDecksSameTick : GravshipDecks
{
    public override string Id => "gravship.decks.same-tick";
    protected override string StopAt => "direct";
}

public sealed class GravshipDecksFlight : GravshipDecks
{
    public override string Id => "gravship.decks.flight";
    protected override string StopAt => "flight";
}

public sealed class GravshipDecksPending : GravshipDecks
{
    public override string Id => "gravship.decks.pending";
    protected override string StopAt => "pending";
}

public sealed class GravshipDecksExisting : GravshipDecks
{
    public override string Id => "gravship.decks.existing";
    protected override bool Existing => true;
}

public sealed class GravshipDecksSingle : GravshipDecks
{
    public override string Id => "gravship.decks.single";
    protected override bool SingleDeck => true;
}

public sealed class GravshipDecksUnanchored : GravshipDecks
{
    public override string Id => "gravship.decks.unanchored";
    protected override bool Anchored => false;
}

public sealed class GravshipDecksRitual : GravshipDecks
{
    public override string Id => "gravship.decks.ritual";
    protected override bool Ritual => true;
    protected override bool Anchored => false;
}

public sealed class GravshipDecksReturn : GravshipDecks
{
    public override string Id => "gravship.decks.return";
    protected override bool Return => true;
    protected override bool CaptureMedia => false;
}

// Stage Tests/TestDefs/GravshipAttachments.xml in the disposable mod's Defs.
public sealed class GravshipDecksMounts : GravshipDecksTerrace
{
    public override string Id => "gravship.decks.mounts";
    protected override bool TestMounts => true;
}

public class GravshipDecksTerrace : GravshipDecks
{
    public override string Id => "gravship.decks.terrace";
    protected override int UpperDecks => 2;
    protected override bool TerraceLamp => true;
}

public sealed class GravshipDecksThree : GravshipDecks
{
    public override string Id => "gravship.decks.three";
    protected override int UpperDecks => 2;
    protected override int SourceBasements => 1;
    protected override bool Return => true;
}

public sealed class GravshipDecksStandardMax : GravshipDecks
{
    public override string Id => "gravship.decks.standard-max";
    protected override int UpperDecks => 6;
    protected override Rot4 LandingRotation => Rot4.South;
}

public sealed class GravshipDecksExtraMax : GravshipDecks
{
    public override string Id => "gravship.decks.extra-max";
    protected override int UpperDecks => 15;
    protected override Rot4 LandingRotation => Rot4.West;
    protected override string StopAt => "pending";
}

public sealed class GravshipDecksExtraMaxLanded : GravshipDecks
{
    public override string Id => "gravship.decks.extra-max-landed";
    protected override int UpperDecks => 15;
    protected override Rot4 LandingRotation => Rot4.West;
    protected override bool CaptureMedia => false;
}

public sealed class GravshipDecksAbortTooTall : GravshipDecks
{
    public override string Id => "gravship.decks.abort-too-tall";
    protected override bool Existing => true;
    protected override bool CheckAbort => true;
    protected override int UpperDecks => 15;
}

public sealed class GravshipDecksAbortStandard : GravshipDecks
{
    public override string Id => "gravship.decks.abort-standard";
    protected override bool Existing => true;
    protected override bool CheckAbort => true;
    protected override int UpperDecks => 6;
}

public sealed class GravshipDecksAbortSingle : GravshipDecks
{
    public override string Id => "gravship.decks.abort-single";
    protected override bool Existing => true;
    protected override bool CheckAbort => true;
    protected override bool SingleDeck => true;
}

public sealed class GravshipDecksOrbitReturn : GravshipDecks
{
    public override string Id => "gravship.decks.orbit-return";
    protected override bool Orbital => true;
    protected override bool Return => true;
    protected override int UpperDecks => 2;
    protected override int SourceBasements => 1;
}

public sealed class GravshipDecksOrbitReload : GravshipDecks
{
    public override string Id => "gravship.decks.orbit-reload";
    protected override bool Orbital => true;
    protected override int UpperDecks => 2;
}

public sealed class GravshipDecksOrbitExisting : GravshipDecks
{
    public override string Id => "gravship.decks.orbit-existing";
    protected override bool Orbital => true;
    protected override bool Existing => true;
    protected override int UpperDecks => 2;
}

public sealed class GravshipDecksOrbitPending : GravshipDecks
{
    public override string Id => "gravship.decks.orbit-pending";
    protected override bool Orbital => true;
    protected override string StopAt => "pending";
    protected override int UpperDecks => 2;
}

public sealed class GravshipDecksOrbitFlight : GravshipDecks
{
    public override string Id => "gravship.decks.orbit-flight";
    protected override bool Orbital => true;
    protected override string StopAt => "flight";
    protected override int UpperDecks => 2;
}

public class GravshipDecksCargoFlight : GravshipDecks
{
    public override string Id => "gravship.decks.cargo-flight";
    protected override bool Orbital => true;
    protected override bool Anchored => false;
    protected override bool CheckCargo => true;
    protected override string StopAt => "flight";
    protected override int UpperDecks => 2;
}

public sealed class GravshipDecksPackedBenchFlight : GravshipDecksCargoFlight
{
    public override string Id => "gravship.decks.packed-bench-flight";
    protected override bool CheckPackedBench => true;
    protected override bool CaptureMedia => false;
}

public sealed class GravshipDecksCargoLanded : GravshipDecks
{
    public override string Id => "gravship.decks.cargo-landed";
    protected override bool Orbital => true;
    protected override bool CheckCargo => true;
    protected override int UpperDecks => 2;
}

public sealed class GravshipDecksOrbitAbort : GravshipDecks
{
    public override string Id => "gravship.decks.orbit-abort";
    protected override bool Orbital => true;
    protected override bool Existing => true;
    protected override bool CheckAbort => true;
    protected override int UpperDecks => 2;
}

public sealed class GravshipDecksOrbitAbortTooTall : GravshipDecks
{
    public override string Id => "gravship.decks.orbit-abort-too-tall";
    protected override bool Orbital => true;
    protected override bool Existing => true;
    protected override bool CheckAbort => true;
    protected override bool CaptureMedia => false;
    protected override int UpperDecks => 15;
}

public sealed class GravshipDecksOrbitAsteroid : GravshipDecks
{
    public override string Id => "gravship.decks.orbit-asteroid";
    protected override bool Orbital => true;
    protected override string OrbitalDestinationDef => "AsteroidBasic";
    protected override bool CaptureMedia => false;
    protected override int UpperDecks => 2;
}

public sealed class GravshipDeckPerformance2 : GravshipDecks
{
    public override string Id => "gravship.decks.perf-2";
    protected override int PerformanceFloors => 2;
}

public sealed class GravshipDeckPerformance3 : GravshipDecks
{
    public override string Id => "gravship.decks.perf-3";
    protected override int PerformanceFloors => 3;
}

public sealed class GravshipDeckPerformance7 : GravshipDecks
{
    public override string Id => "gravship.decks.perf-7";
    protected override int PerformanceFloors => 7;
}

public sealed class GravshipDeckPerformance16 : GravshipDecks
{
    public override string Id => "gravship.decks.perf-16";
    protected override int PerformanceFloors => 16;
}

public class GravshipDecks : Rwtf.Scenario
{
    private sealed class DeckFixture(bool flight, bool cargo, int upperDecks, int basements, bool standardWidth) : FixtureProvider
    {
        public override FixtureContract Contract => new()
        {
            Id = "foundation-0", Intent = "generated desert functional fixture", HorizonTicks = 10000,
            Capabilities = new[] { "generated-map", "named-subjects", "environment", "save-reload" },
            Interventions = new[] { "storyteller-disabled", "random-diseases-disabled", "random-mental-states-disabled",
                "fixed-weather-temperature", "setup-pawn-world-retirement", "ambient-wildlife-disabled" },
            Invariants = new Dictionary<string, double> { ["mapSize"] = standardWidth ? StackWidth : 256, ["outdoorC"] = 21 }
        };

        public override void Setup(Context c)
        {
            WatchRoofs(c);
            roofStage = "fixture generation";
            ABMod.Settings.upperLevels = 0;
            ABMod.Settings.lowerLevels = 0;
            ABMod.Settings.experimentalGravshipDecks = true;
            if (standardWidth)
            {
                ABMod.Settings.allowMoreFloors = upperDecks + basements + 1 > 7;
                ABMod.Settings.upperLevels = upperDecks;
                ABMod.Settings.lowerLevels = basements;
                PlanetTile tile = Enumerable.Range(0, Find.WorldGrid.TilesCount).Select(i => new PlanetTile(i))
                    .First(t => t.Tile.PrimaryBiome == BiomeDefOf.Desert && t.Tile.hilliness == Hilliness.Flat
                        && !Find.WorldObjects.AnyMapParentAt(t));
                var parent = SettleUtility.AddNewHome(tile, Faction.OfPlayer);
                Current.Game.CurrentMap = GetOrGenerateMapUtility.GetOrGenerateMap(tile,
                    new IntVec3(StackWidth, 1, StackWidth), parent.def);
                c.Rebind(false);
                foreach (var placeholder in Find.Maps.Where(map => map != c.Map).ToList())
                    Current.Game.DeinitAndRemoveMap(placeholder, false);
                ABMod.Settings.upperLevels = ABMod.Settings.lowerLevels = 0;
            }
            else
                new MapRecipe { Seed = 43210, Size = 256, Biome = "Desert", Weather = "Clear", Temperature = 21 }.Generate(c);
            Configure(c);
            foreach (Pawn pawn in c.Map.mapPawns.AllPawnsSpawned.ToList())
            {
                pawn.GetLord()?.Notify_PawnLost(pawn, PawnLostCondition.ExitedMap);
                pawn.ownership?.UnclaimAll();
                pawn.jobs?.StopAll();
                pawn.DeSpawn();
                Find.WorldPawns.PassToWorld(pawn, PawnDiscardDecideMode.KeepForever);
            }

            if (standardWidth)
            {
                // The new-map decoration window expires before player construction starts.
                c.Step();
                return;
            }
            // MapRecipe checks its unstacked dimensions. Carve the supported fixture
            // layout before adding the ship. Destination maps use normal generation.
            roofStage = "fixture carve";
            var bands = c.Map.GetComponent<ABBandMap>();
            bands.Setup(2, 126, 0);
            AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABBandedGeneration"), "Carve")
                .Invoke(null, new object[] { c.Map, bands });
            bands.FinalizeInit();
        }

        public override void Validate(Context c, string stage)
        {
            var bands = c.Map.GetComponent<ABBandMap>();
            bool shipMap = (standardWidth ? c.Map.Size.x == StackWidth : c.Map.Size.x is 256 or 150)
                && bands.Banded && bands.BandExists(bands.BandForLevel(upperDecks));
            bool flightCheckpoint = flight && !bands.Banded && c.Map.Size.x == (cargo ? StackWidth : 150);
            bool passed = (shipMap || flightCheckpoint) && Math.Abs(c.Map.mapTemperature.OutdoorTemp - 21) < .01;
            c.Check("fixture invariants " + stage, passed, new { size = c.Map.Size.ToString(), bands.bandCount });
            c.Event("fixture-validation", new { stage, supported = true, passed, invariants = Contract.Invariants });
        }
    }

    public override string Id => "gravship.decks.ground";
    protected virtual string StopAt => "landed";
    protected virtual bool Existing => false;
    protected virtual bool SingleDeck => false;
    protected virtual bool Anchored => true;
    protected virtual bool Ritual => false;
    protected virtual bool Return => false;
    protected virtual bool CaptureMedia => true;
    protected virtual bool CheckAbort => false;
    protected virtual bool TestMounts => false;
    protected virtual bool TerraceLamp => false;
    protected virtual bool LeftBehind => false;
    private int excludedId, partialId, stockId, growId, otherId;
    private readonly IntVec3 growCell = new(4, 0, -6);
    private readonly IntVec3 otherCell = new(5, 0, -2);
    protected virtual bool Equipment => false;
    protected virtual bool UnlinkedExtender => false;
    protected virtual bool OrdinaryCargo => false;
    protected virtual bool CheckCargo => false;
    protected virtual bool CheckPackedBench => false;
    protected virtual bool Orbital => false;
    protected virtual string OrbitalDestinationDef => null;
    private const int StackWidth = 100;
    protected virtual int UpperDecks => MeasurePerformance ? PerformanceFloors - 1 : 1;
    protected virtual Rot4 LandingRotation => Rot4.East;
    protected virtual int SourceBasements => 0;
    protected virtual int PerformanceFloors => 0;
    private bool MeasurePerformance => PerformanceFloors > 0;
    private bool Tall => UpperDecks > 1;
    protected virtual bool CheckPassengers => false;
    private bool CheckAssignments => !CheckPassengers && (LeftBehind || StopAt is "flight" or "pending" || Existing || Tall);
    public override FixtureProvider Fixture => new DeckFixture(StopAt == "flight", CheckCargo, UpperDecks, SourceBasements, Tall || MeasurePerformance);
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string ProgressionMode => MeasurePerformance ? "manual-v1" : "native-frames-v1";
    private readonly Harmony hooks = new("aasb.tests.gravship.decks");
    private static string press;
    private static string roofStage;
    private static Context roofContext;
    private static GravshipDecks cargoScenario;
    private static readonly Harmony roofHooks = new("aasb.tests.gravship.roofs");
    private int frame, phase, reached;
    private int landedTick;
    private Map source, flightCheckpointMap, orbitSource;
    private PlanetTile sourceTile, destination;
    private Building_GravEngine engine;
    private CompPilotConsole console;
    private Pawn pilot, passenger;
    private Building_ABStairs2 ladder, upperLadder;
    private IntVec3 origin, landedRoot, returnPad;
    private readonly Dictionary<int, (int level, IntVec3 local)> identities = new();
    private readonly List<(int level, IntVec3 local)> roofCells = new();
    private readonly List<(int lower, int upper)> stairIdentities = new();
    private readonly List<(int level, string label, IntVec3 local)> zoneIdentities = new();
    private readonly IntVec3 highLadderA = new(-2, 0, -1);
    private readonly IntVec3 highLadderB = new(2, 0, -1);
    private readonly IntVec3 testRoof = new(0, 0, 1);
    private readonly IntVec3 zoneCell = new(3, 0, -3);
    private readonly IntVec3 decoyCell = new(4, 0, -3);
    private readonly IntVec3 areaCell = new(3, 0, 2);
    private readonly Dictionary<int, string> areaAssignments = new();
    private readonly List<(int bench, int stockLevel, IntVec3 stockLocal, string destinationBill, string controlBill)> billAssignments = new();
    private readonly List<(ThingDef filter, int[] ship, int[] shore)> shelfGroups = new();
    private readonly List<(int bench, string bill, string store, string include, string label)> shelfBills = new();
    private int packedBenchId, workbenchId;
    private Pawn cargoHauler;
    private Thing haulStack;
    private IntVec3 haulDestination;
    private int hauledId, nearbyStackId;
    private int haulOrderFrame;
    private int shoreBench;
    private string shoreBill;
    private Rot4 landedRotation;
    private float beforeFuel, expectedFuel;
    private int engineId, passengerId, ladderId, upperId, unrelatedId;
    private int clipFrame, promptFrames;
    private bool returning, revalidated;
    private int stairOrderTick;
    private int traversalFrame, nextTraversalCapture, traversalBand = -1;

    private static void Configure(Context c) => c.ConfigureEnvironment(new EnvironmentPolicy
    {
        Weather = "Clear", OutdoorC = 21, Storyteller = false, RandomDiseases = false,
        RandomMentalStates = false, SuppressWildlife = true
    });

    public override void Setup(Context c)
    {
        roofStage = "fixture ship setup";
        source = c.Map;
        sourceTile = source.Tile;
        int width = Tall || MeasurePerformance ? StackWidth : 150;
        Find.World.info.initialMapSize = new IntVec3(width, 1, width);
        Prefs.MaxNumberOfPlayerSettlements = 5;
        if (Return || Orbital)
            Prefs.GravshipCutscenes = false;
        var bands = source.GetComponent<ABBandMap>();
        origin = bands.RectOfBand(bands.surfaceBand).CenterCell;
        IntVec3 DeckOrigin(int level) => bands.Translate(origin, bands.BandForLevel(level));
        var upper = DeckOrigin(1);
        TerrainDef air = TerrainDef.Named("AB_OpenAir");
        ClearPad(CellRect.CenteredOn(origin, 16));
        if (Tall && Return)
        {
            returnPad = origin + new IntVec3(24, 0, 23);
            ClearPad(CellRect.CenteredOn(returnPad, 15));
        }

        void ClearPad(CellRect pad)
        {
            for (int level = 0; level <= UpperDecks; level++)
            {
                var cells = pad.Cells.Select(cell => bands.Translate(cell, bands.BandForLevel(level))).ToList();
                foreach (var cell in cells)
                    source.roofGrid.SetRoof(cell, null);
                foreach (var cell in cells)
                {
                    foreach (var thing in cell.GetThingList(source).ToList())
                        if (thing.def.destroyable)
                            thing.Destroy();
                    source.terrainGrid.RemoveGravshipTerrainUnsafe(cell, source.cellIndices.CellToIndex(cell));
                    source.terrainGrid.SetTerrain(cell, level == 0 ? TerrainDefOf.Sand : air);
                    source.fogGrid.Unfog(cell);
                }
            }
        }

        // Resolve debris from clearing the fixture before building roofs in those cells.
        roofStage = "fixture pad clearing";
        new RoofCollapseBufferResolver(source).CollapseRoofsMarkedToCollapse();

        var floor = new CellRect(origin.x - 7, origin.z - 6, 15, 13);
        foreach (var cell in floor)
        {
            source.terrainGrid.SetFoundation(cell, TerrainDefOf.Substructure);
            source.terrainGrid.SetTerrain(cell, TerrainDefOf.MetalTile);
        }

        Thing At(ThingDef def, IntVec3 cell, bool owned = true)
        {
            var thing = ThingMaker.MakeThing(def, def.MadeFromStuff ? ThingDefOf.Steel : null);
            if (owned)
                thing.SetFaction(Faction.OfPlayer);
            return GenSpawn.Spawn(thing, cell, source, Rot4.North);
        }
        Thing Lower(string def, int x, int z) => At(ThingDef.Named(def), origin + new IntVec3(x, 0, z));
        engine = (Building_GravEngine)Lower("GravEngine", 0, 0);
        console = Lower("PilotConsole", 0, 4).TryGetComp<CompPilotConsole>();
        if (Anchored)
            Lower("GravAnchor", 12, -10);
        foreach (int x in new[] { -5, 5 })
            Lower("LargeChemfuelTank", x, 1).TryGetComp<CompRefuelable>().Refuel(750);
        for (int x = -6; x <= 4; x += 2)
            Lower("LargeThruster", x, -6);

        pilot = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer,
            forceGenerateNewPawn: Orbital, canGeneratePawnRelations: false));
        GenSpawn.Spawn(pilot, origin + new IntVec3(-1, 0, 3), source);
        pilot.drafter.Drafted = true;

        var separateRoof = origin + new IntVec3(13, 0, 0);
        At(ThingDef.Named("Column"), separateRoof + IntVec3.North * 2);
        foreach (var cell in GenAdj.OccupiedRect(separateRoof, Rot4.North, ThingDefOf.Bed.Size))
            source.roofGrid.SetRoof(cell, RoofDefOf.RoofConstructed);
        unrelatedId = At(ThingDefOf.Bed, bands.Translate(separateRoof, bands.surfaceBand + 1)).thingIDNumber;
        if (!SingleDeck)
        {
            foreach (var cell in floor)
                if (cell.x == floor.minX || cell.x == floor.maxX || cell.z == floor.maxZ)
                    At(ThingDefOf.Wall, cell);
            foreach (var offset in new[] { new IntVec3(-3, 0, -1), new IntVec3(3, 0, -1) })
                At(ThingDef.Named("Column"), origin + offset);
            foreach (var cell in floor)
                source.roofGrid.SetRoof(cell, RoofDefOf.RoofConstructed);
            ladder = (Building_ABStairs2)Lower("AB2_LadderUp", 5, 4);
            upperLadder = ladder.Counterparts.Single();
            ladderId = ladder.thingIDNumber;
            upperId = upperLadder.thingIDNumber;
            stairIdentities.Add((ladderId, upperId));

            var cabin = new CellRect(upper.x, upper.z + 2, 4, 4);
            foreach (var cell in cabin.EdgeCells)
                At(cell == upper + new IntVec3(3, 0, 4) ? ThingDefOf.Door : ThingDefOf.Wall, cell);
            foreach (var cell in cabin)
                source.roofGrid.SetRoof(cell, RoofDefOf.RoofConstructed);
            source.roofGrid.SetRoof(upper + testRoof, RoofDefOf.RoofConstructed);
            source.terrainGrid.SetFoundation(upper + testRoof, TerrainDefOf.Substructure);
            var ownedBed = At(ThingDefOf.Bed, upper + new IntVec3(-3, 0, 2));
            var unownedBed = At(ThingDefOf.Bed, upper + new IntVec3(-4, 0, -2), owned: false);
            var weapon = At(ThingDef.Named("Gun_Autopistol"), upper + zoneCell, owned: false);
            passenger = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer,
                forceGenerateNewPawn: Orbital, canGeneratePawnRelations: false));
            IntVec3 seat = new(1, 0, 3);
            GenSpawn.Spawn(passenger, upper + seat, source);
            passenger.drafter.Drafted = true;
            passengerId = passenger.thingIDNumber;
            foreach (Thing thing in new[] { ownedBed, unownedBed, weapon, passenger, upperLadder })
                identities.Add(thing.thingIDNumber, (1, thing.Position - upper));
            identities.Add(ladderId, (0, ladder.Position - origin));

            var stock = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, source.zoneManager) { label = "Deck Stores" };
            source.zoneManager.RegisterZone(stock);
            stock.AddCell(upper + zoneCell);
            source.areaManager.TryMakeNewAllowed(out var area);
            area.SetLabel("Deck Watch");
            area[upper + areaCell] = true;

            if (Tall)
            {
                for (int level = 1; level < UpperDecks; level++)
                {
                    var here = DeckOrigin(level);
                    var next = DeckOrigin(level + 1);
                    // The upper footprint is asymmetric and smaller than its supporting deck.
                    var terrace = new CellRect(here.x - 5, here.z - 4, 10, 10);
                    foreach (int x in new[] { -4, 3 })
                        At(ThingDef.Named("Column"), here + new IntVec3(x, 0, 0));
                    foreach (var cell in terrace)
                        source.roofGrid.SetRoof(cell, RoofDefOf.RoofConstructed);
                    roofCells.AddRange(terrace.Cells.Select(cell => (level, cell - here)));
                    if (TerraceLamp)
                    {
                        var isolated = At(ThingDef.Named("Gun_Autopistol"), next, owned: false);
                        engine.ForceSubstructureDirty();
                        var inspect = AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABGravshipDeckLayout"), "Inspect");
                        var reason = (string)inspect.Invoke(null, new object[] { engine, null });
                        c.Check("cargo without any stair to level 2 is disconnected",
                            reason == "AB_GravshipDecksDisconnected".Translate(2).ToString(), new { reason });
                        isolated.Destroy();
                    }
                    IntVec3 linkCell = level % 2 == 1 ? highLadderA : highLadderB;
                    var link = (Building_ABStairs2)At(ThingDef.Named("AB2_LadderUp"), here + linkCell);
                    var far = link.Counterparts.Single();
                    stairIdentities.Add((link.thingIDNumber, far.thingIDNumber));
                    identities.Add(link.thingIDNumber, (level, link.Position - here));
                    identities.Add(far.thingIDNumber, (level + 1, far.Position - next));
                    var cargo = At(ThingDef.Named("Gun_Autopistol"), next + zoneCell, owned: false);
                    identities.Add(cargo.thingIDNumber, (level + 1, cargo.Position - next));
                    var deckZone = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, source.zoneManager) { label = stock.label };
                    source.zoneManager.RegisterZone(deckZone);
                    deckZone.AddCell(next + zoneCell);
                    zoneIdentities.Add((level + 1, deckZone.label, zoneCell));
                    area[next + areaCell] = true;
                    var other = AddPassenger(next + new IntVec3(-3, 0, 3),
                        CheckCargo && level + 1 == UpperDecks ? null : area);
                    c.Check("fixture passenger on level " + (level + 1), other.Position == next + new IntVec3(-3, 0, 3));
                    if (level + 1 == UpperDecks)
                    {
                        if (CheckCargo)
                            cargoHauler = other;
                        passenger.Position = next + seat;
                        identities[passengerId] = (UpperDecks, seat);
                        var topBed = At(ThingDefOf.Bed, next + new IntVec3(-1, 0, 3), owned: false);
                        identities.Add(topBed.thingIDNumber, (UpperDecks, topBed.Position - next));
                        AddBills(At(ThingDef.Named("CraftingSpot"), next + new IntVec3(1, 0, -3)), stock, level + 1, next);
                    }
                    else
                        AddBills(At(ThingDef.Named("CraftingSpot"), next + new IntVec3(1, 0, -3)), deckZone, level + 1, next);
                }
            }

            if (CheckAssignments)
            {
                source.areaManager.TryMakeNewAllowed(out var surfaceArea);
                surfaceArea.SetLabel("Surface Watch");
                surfaceArea[origin + areaCell] = true;
                Assign(pilot, area);
                Assign(passenger, surfaceArea);
                AddPassenger(upper + new IntVec3(2, 0, 3), source.areaManager.Home);
                AddPassenger(upper + new IntVec3(1, 0, 4), area);

                var decoy = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, source.zoneManager) { label = stock.label };
                source.zoneManager.RegisterZone(decoy);
                decoy.AddCell(origin + decoyCell);
                var destinationStock = Tall ? (Zone_Stockpile)source.zoneManager.ZoneAt(DeckOrigin(UpperDecks) + zoneCell) : stock;
                AddBills(Lower("CraftingSpot", 1, -3), destinationStock, 0, origin);
                AddBills(At(ThingDef.Named("CraftingSpot"), upper + new IntVec3(1, 0, -3)), stock, 1, upper);
                if (Tall)
                {
                    var top = DeckOrigin(UpperDecks);
                    AddBills(At(ThingDef.Named("CraftingSpot"), top + new IntVec3(-1, 0, -3)), decoy, UpperDecks, top);
                }
            }

            roofCells.AddRange(floor.Cells.Select(cell => (0, cell - origin)));
            roofCells.Add((1, testRoof));
            roofCells.AddRange(cabin.Cells.Select(cell => (1, cell - upper)));

            if (Equipment)
            {
                var battery = At(ThingDef.Named("Battery"), upper + new IntVec3(-2, 0, 4));
                battery.TryGetComp<CompPowerBattery>().SetStoredEnergyPct(0.5f);
                batteryId = battery.thingIDNumber;
                identities.Add(batteryId, (1, battery.Position - upper));
                var lamp = ThingMaker.MakeThing(ThingDef.Named("WallLamp"));
                lamp.SetFaction(Faction.OfPlayer);
                GenSpawn.Spawn(lamp, upper + new IntVec3(-1, 0, 4), source, Rot4.East);
                lampId = lamp.thingIDNumber;
                identities.Add(lampId, (1, lamp.Position - upper));
            }
            if (CheckCargo)
                SetUpCargo();
        }
        engine.ForceSubstructureDirty();
        if (Orbital)
        {
            foreach (var pawn in source.mapPawns.FreeColonistsSpawned)
            {
                pawn.apparel.DestroyAll();
                foreach (string def in new[] { "Apparel_Vacsuit", "Apparel_VacsuitHelmet" })
                    pawn.apparel.Wear((Apparel)ThingMaker.MakeThing(ThingDef.Named(def)));
            }
        }
        engineId = engine.thingIDNumber;
        identities.Add(engineId, (0, IntVec3.Zero));
        identities.Add(pilot.thingIDNumber, (0, pilot.Position - origin));

        hooks.Patch(AccessTools.Method(typeof(Widgets), "ButtonText", new[] { typeof(Rect), typeof(string),
            typeof(bool), typeof(bool), typeof(bool), typeof(TextAnchor?) }),
            postfix: new HarmonyMethod(typeof(GravshipDecks), nameof(Press)));
        if (CheckAssignments && !MeasurePerformance)
        {
            hooks.Patch(AccessTools.Method(typeof(GravshipUtility), nameof(GravshipUtility.UpdateBillDestinations)),
                prefix: new HarmonyMethod(typeof(GravshipDecks), nameof(ObserveBillUpdate)));
        }
        if (TestMounts || LeftBehind || Orbital && Return)
        {
            cargoScenario = this;
            hooks.Patch(AccessTools.Method(typeof(GravshipUtility), nameof(GravshipUtility.GenerateGravship)),
                postfix: new HarmonyMethod(typeof(GravshipDecks), nameof(CheckDeparture)) { priority = Priority.Last });
        }
        if (CheckCargo || OrdinaryCargo || CheckPassengers)
        {
            cargoScenario = this;
            hooks.Patch(AccessTools.Method(typeof(GravshipUtility), nameof(GravshipUtility.GenerateGravship)),
                prefix: new HarmonyMethod(typeof(GravshipDecks), nameof(CheckCargoAtCapture)) { priority = Priority.First });
        }
        roofStage = "warmup";
        if (MeasurePerformance)
            RunPerformance(c);

        void SetUpCargo()
        {
            Building_Storage Shelf(int level, int x, int z) =>
                (Building_Storage)At(ThingDef.Named("ShelfSmall"), DeckOrigin(level) + new IntVec3(x, 0, z));

            StorageGroup Group(ThingDef filter, Building_Storage[] ship, params Building_Storage[] shore)
            {
                var group = source.storageGroups.NewGroup("Flight Shelves");
                group.GetStoreSettings().Priority = StoragePriority.Important;
                group.GetStoreSettings().filter.SetDisallowAll();
                group.GetStoreSettings().filter.SetAllow(filter, true);
                foreach (var shelf in ship.Concat(shore))
                    shelf.SetStorageGroup(group);
                shelfGroups.Add((filter, ship.Select(shelf => shelf.thingIDNumber).ToArray(),
                    shore.Select(shelf => shelf.thingIDNumber).ToArray()));
                return group;
            }

            Bill_Production Bill(Thing bench, StorageGroup store, StorageGroup include)
            {
                var bill = new Bill_Production(bench.def.AllRecipes.First()) { suspended = true };
                ((IBillGiver)bench).BillStack.AddBill(bill);
                bill.SetStoreMode(BillStoreModeDefOf.SpecificStockpile, store);
                bill.SetIncludeGroup(include);
                shelfBills.Add((bench.thingIDNumber, bill.GetUniqueLoadID(), store.GetUniqueLoadID(), include.GetUniqueLoadID(), store.RenamableLabel));
                return bill;
            }

            var haulShelf = Shelf(2, 4, -3);
            var upperOnly = Group(ThingDefOf.Steel, new[] { haulShelf, Shelf(1, -5, -3) });
            var mixed = Group(ThingDefOf.WoodLog, new[] { Shelf(0, 5, -3), Shelf(2, -4, -2) });
            var split = Group(ThingDefOf.Silver, new[] { Shelf(1, 5, -3), Shelf(2, 3, -2) },
                Shelf(0, 12, 1), Shelf(0, 13, 1));
            var shoreOnly = source.storageGroups.NewGroup("Shore Shelves");
            Shelf(0, 12, 3).SetStorageGroup(shoreOnly);
            Shelf(0, 13, 3).SetStorageGroup(shoreOnly);
            Bill(Lower("CraftingSpot", -1, -3), upperOnly, mixed);
            Bill(At(ThingDef.Named("CraftingSpot"), DeckOrigin(1) + new IntVec3(-1, 0, -3)), mixed, split);
            Bill(At(ThingDef.Named("CraftingSpot"), DeckOrigin(2) + new IntVec3(2, 0, -3)), split, upperOnly);
            Bill(At(ThingDef.Named("CraftingSpot"), DeckOrigin(2) + new IntVec3(2, 0, -2)), shoreOnly, shoreOnly);
            var shore = Lower("CraftingSpot", 12, 2);
            var bill = new Bill_Production(shore.def.AllRecipes.First()) { suspended = true };
            ((IBillGiver)shore).BillStack.AddBill(bill);
            bill.SetStoreMode(BillStoreModeDefOf.SpecificStockpile, split);
            bill.SetIncludeGroup(split);
            shoreBench = shore.thingIDNumber;
            shoreBill = bill.GetUniqueLoadID();

            if (CheckPackedBench)
            {
                var deck = DeckOrigin(1);
                var bench = At(ThingDef.Named("TableStonecutter"), deck + new IntVec3(-3, 0, 4));
                workbenchId = bench.thingIDNumber;
                var wholeBill = Bill(bench, upperOnly, upperOnly);
                var splitBill = Bill(bench, split, split);
                foreach (var cell in new[] { deck + zoneCell, origin + decoyCell })
                    AddBills(bench, (Zone_Stockpile)source.zoneManager.ZoneAt(cell), 1, deck, trackPosition: false);
                var stack = ((IBillGiver)bench).BillStack;
                foreach (var packedBill in stack.Bills)
                    packedBill.suspended = true;

                var packed = bench.Uninstall();
                packedBenchId = packed.thingIDNumber;
                identities.Add(packedBenchId, (1, packed.Position - deck));
                c.Check("vanilla uninstall packs the original bench and retains its bill associations",
                    packed.Map == source && bands.LevelOf(packed.Position) == 1 && packed.InnerThing == bench
                    && !bench.Spawned && wholeBill.Map == source && !wholeBill.DeletedOrDereferenced
                    && BillUtility.MapBills(source).Contains(wholeBill)
                    && ReferenceEquals(wholeBill.GetSlotGroup(), upperOnly)
                    && ReferenceEquals(wholeBill.GetIncludeSlotGroup(), upperOnly)
                    && ReferenceEquals(splitBill.GetSlotGroup(), split)
                    && ReferenceEquals(splitBill.GetIncludeSlotGroup(), split));
            }

            haulDestination = haulShelf.Position;
            haulStack = ThingMaker.MakeThing(ThingDefOf.Steel);
            haulStack.stackCount = 17;
            GenSpawn.Spawn(haulStack, cargoHauler.Position, source);
            hauledId = haulStack.thingIDNumber;
            var nearby = ThingMaker.MakeThing(ThingDefOf.Steel);
            nearby.stackCount = 11;
            GenSpawn.Spawn(nearby, cargoHauler.Position + IntVec3.East, source);
            nearbyStackId = nearby.thingIDNumber;
        }
    }

    private readonly List<(Pawn visitor, Pawn worker, Thing stack, Thing nearby, IntVec3 target)> riders = new();
    private int goodwill, expectedChange;
    private readonly List<int> penalties = new();

    private static void CheckNativePassengers(Gravship __instance)
    {
        var test = cargoScenario;
        if (__instance.Engine != test.engine)
            return;
        foreach (var (visitor, worker, _, _, _) in test.riders)
            roofContext.Check("native passengers before goodwill " + visitor, __instance.ContainsPawn(visitor)
                && __instance.ContainsPawn(worker) && worker.carryTracker.CarriedThing == null);
    }

    private static void RecordKidnapping(Faction __instance, int goodwillChange, HistoryEventDef reason)
    {
        if (reason == HistoryEventDefOf.PawnKidnappedOnGravShip && __instance == cargoScenario.riders[0].visitor.Faction)
            cargoScenario.penalties.Add(goodwillChange);
    }

    private void PreparePassengers(Context c)
    {
        hooks.Patch(AccessTools.Method(typeof(Gravship), "CheckAffectedGoodwill"),
            prefix: new HarmonyMethod(typeof(GravshipDecks), nameof(CheckNativePassengers)));
        hooks.Patch(AccessTools.Method(typeof(Faction), nameof(Faction.TryAffectGoodwillWith)),
            prefix: new HarmonyMethod(typeof(GravshipDecks), nameof(RecordKidnapping)));
        var faction = Find.FactionManager.AllFactionsVisible.First(f => !f.IsPlayer && f.def.humanlikeFaction
            && f.PlayerRelationKind == FactionRelationKind.Neutral && !f.def.permanentEnemy);
        var bands = source.GetComponent<ABBandMap>();
        for (int level = 0; level <= (SingleDeck ? 0 : 1); level++)
        {
            var deck = bands.Translate(origin, bands.BandForLevel(level));
            var visitor = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, faction,
                forceGenerateNewPawn: true, canGeneratePawnRelations: false));
            GenSpawn.Spawn(visitor, deck + new IntVec3(-2, 0, -3), source);
            visitor.jobs.StartJob(JobMaker.MakeJob(JobDefOf.Wait, 5000), JobCondition.InterruptForced);
            var worker = AddPassenger(deck + new IntVec3(-3, 0, -3), null);
            var stack = ThingMaker.MakeThing(ThingDefOf.Steel);
            stack.stackCount = 17;
            GenSpawn.Spawn(stack, worker.Position, source);
            var nearby = ThingMaker.MakeThing(ThingDefOf.Steel);
            nearby.stackCount = 11;
            GenSpawn.Spawn(nearby, worker.Position + IntVec3.South, source);
            var target = deck + new IntVec3(4, 0, -3);
            var zone = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, source.zoneManager);
            source.zoneManager.RegisterZone(zone);
            zone.AddCell(target);
            riders.Add((visitor, worker, stack, nearby, target));
            c.Check("neutral kidnapping candidate on level " + level, GravshipUtility.ConsideredKidnapped(engine, visitor));
        }
        Messages.Clear();
        GravshipUtility.PreLaunchConfirmation(engine, () => { });
        warningDialog = Find.WindowStack.Windows.OfType<Dialog_MessageBox>().Last();
        string warning = warningDialog.text.ToString();
        c.Check("one kidnapping warning per visitor", warning.Contains("PawnsKidnappedOnGravship".Translate())
            && riders.All(r => warning.Split(new[] { r.visitor.NameFullColored.Resolve() }, StringSplitOptions.None).Length == 2),
            new { warning });
        Find.CameraDriver.SetRootPosAndSize(origin.ToVector3Shifted(), 12f);
    }

    private void CheckAtLaunch(Context c)
    {
        var faction = riders[0].visitor.Faction;
        goodwill = faction.BaseGoodwillWith(Faction.OfPlayer);
        expectedChange = faction.CalculateAdjustedGoodwillChange(Faction.OfPlayer, -10 * riders.Count);
        var bands = source.GetComponent<ABBandMap>();
        for (int level = 0; level < riders.Count; level++)
        {
            var (visitor, worker, stack, nearby, _) = riders[level];
            var deck = bands.Translate(origin, bands.BandForLevel(level));
            c.Check("active haul and neutral visitor at departure " + level,
                visitor.Faction.PlayerRelationKind == FactionRelationKind.Neutral && GravshipUtility.ConsideredKidnapped(engine, visitor)
                && bands.LevelOf(visitor.Position) == level && bands.LevelOf(worker.Position) == level
                && worker.CurJobDef == JobDefOf.HaulToCell && worker.carryTracker.CarriedThing == stack
                && stack.ParentHolder == worker.carryTracker && !stack.Spawned && stack.stackCount == 17 && nearby.Spawned && nearby.stackCount == 11,
                new { cell = worker.Position.ToString(), carried = worker.carryTracker.CarriedThing?.ThingID,
                    stack.stackCount, nearbyCount = nearby.stackCount, job = worker.CurJobDef?.defName });
            foreach (var thing in new Thing[] { visitor, worker, stack, nearby })
                identities[thing.thingIDNumber] = (level, thing.PositionHeld - deck);
        }
    }

    private void CheckRiders(Context c, string stage, Gravship ship, List<Thing> things)
    {
        foreach (var (visitor, worker, stack, nearby, _) in riders)
        {
            var guest = things.OfType<Pawn>().Single(p => p.thingIDNumber == visitor.thingIDNumber);
            var hauler = things.OfType<Pawn>().Single(p => p.thingIDNumber == worker.thingIDNumber);
            if (ship != null)
                c.Check(stage + " passenger membership " + guest, ship.ContainsPawn(guest) && ship.ContainsPawn(hauler));
            int delta = guest.Faction.BaseGoodwillWith(Faction.OfPlayer) - goodwill;
            c.Check(stage + " one goodwill penalty per visitor " + guest, delta == expectedChange
                && penalties.SequenceEqual(new[] { -10 * riders.Count }), new { goodwill, delta, expectedChange, penalties });
            c.Check(stage + " empty hands " + hauler, hauler.carryTracker.CarriedThing == null,
                new { held = hauler.carryTracker.CarriedThing?.ThingID });
            foreach (var original in new[] { stack, nearby })
            {
                var matches = things.Where(t => t.thingIDNumber == original.thingIDNumber).ToList();
                c.Check(stage + " independent stack " + original.ThingID, matches.Count == 1
                    && matches[0].stackCount == (original == stack ? 17 : 11)
                    && matches[0].ParentHolder == (ship == null ? hauler.Map : null)
                    && (ship == null ? matches[0].Spawned : !matches[0].Spawned && ship.ContainsThing(matches[0])),
                    matches.Select(t => new { t.stackCount, cell = t.Position.ToString(), holder = t.ParentHolder?.GetType().Name, t.Spawned }).ToArray());
            }
        }
    }

    private static void CheckCargoAtCapture(Building_GravEngine engine)
    {
        var test = cargoScenario;
        if (test == null || test.engine != engine)
            return;
        var bands = engine.Map.GetComponent<ABBandMap>();
        if (test.CheckPassengers)
        {
            test.CheckAtLaunch(roofContext);
            return;
        }
        if (test.OrdinaryCargo)
        {
            var cell = bands.Translate(engine.Position, bands.BandForLevel(1)) + IntVec3.South;
            test.spark = (Mote)ThingMaker.MakeThing(ThingDef.Named("Mote_SparkThrown"));
            test.spark.exactPosition = cell.ToVector3Shifted();
            GenSpawn.Spawn(test.spark, cell, engine.Map);
            roofContext.Check("spark present on upper deck at departure", cell.GetThingList(engine.Map).Contains(test.spark));
            return;
        }
        var pawn = test.cargoHauler;
        int level = bands.LevelOf(pawn.Position);
        test.identities[pawn.thingIDNumber] = (level,
            pawn.Position - bands.Translate(test.origin, bands.BandForLevel(level)));
        roofContext.Check("capture interrupts active upstairs hauling with the exact stack", level == 2
            && pawn.CurJobDef == JobDefOf.HaulToCell && pawn.carryTracker.CarriedThing == test.haulStack
            && !test.haulStack.Spawned && test.haulStack.stackCount == 17);
    }

    private readonly Dictionary<int, ThingDef> ordinary = new();
    private Mote spark;

    private readonly List<(Thing mount, IntVec3 position)> fixedMounts = new();

    private void AddMounts(Context c, IntVec3 top)
    {
        Thing Mount(string def, IntVec3 cell)
        {
            var terrain = cell.GetTerrain(source);
            if (terrain == TerrainDef.Named("AB_OpenAir"))
                source.terrainGrid.SetTerrain(cell, TerrainDef.Named("AB_RoofSurface"));
            var mount = ThingMaker.MakeThing(ThingDef.Named(def));
            mount.SetFaction(Faction.OfPlayer);
            GenSpawn.Spawn(mount, cell, source, Rot4.West);
            if (terrain == TerrainDef.Named("AB_OpenAir"))
                source.terrainGrid.SetTerrain(cell, terrain);
            var wall = GenConstruct.GetWallAttachedTo(mount);
            c.Check("exterior mount on its wall " + mount, mount.Position == cell && wall != null
                && GenConstruct.GetAttachedBuildings(wall).Contains(mount));
            return mount;
        }

        foreach (int z in new[] { 2, 3 })
            GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.Steel), top + new IntVec3(4, 0, z), source);
        var lower = Mount("ABTestMountedBench", origin + new IntVec3(8, 0, 2));
        var upper = Mount("ABTestMountedBench", top + new IntVec3(5, 0, 2));
        AddBills(lower, (Zone_Stockpile)source.zoneManager.ZoneAt(top + zoneCell), 0, origin);
        AddBills(upper, (Zone_Stockpile)source.zoneManager.ZoneAt(origin + decoyCell), 2, top);
        c.Check("traveling benches alone allow launch", engine.CanLaunch(console).Accepted);
        var fixedSurface = Mount("ABTestFixedMount", origin + new IntVec3(8, 0, 3));
        c.Check("excluded surface mount allows launch", engine.CanLaunch(console).Accepted);
        var fixedTerrace = Mount("ABTestFixedMount", top + new IntVec3(5, 0, 3));
        fixedMounts.Add((fixedSurface, fixedSurface.Position));
        fixedMounts.Add((fixedTerrace, fixedTerrace.Position));
        var edge = fixedTerrace.Position;
        var air = edge.GetTerrain(source);
        source.terrainGrid.SetTerrain(edge, TerrainDef.Named("AB_RoofSurface"));
        var loose = GenSpawn.Spawn(ThingMaker.MakeThing(ThingDef.Named("Gun_Autopistol")), edge, source);
        source.terrainGrid.SetTerrain(edge, air);
        var blocked = engine.CanLaunch(console);
        c.Check("excluded mount does not exempt a loose pistol", loose.Position == fixedTerrace.Position
            && !blocked.Accepted && blocked.Reason == "AB_GravshipDecksDisconnected".Translate(2).ToString());
        loose.Destroy();
        var report = engine.CanLaunch(console);
        c.Check("excluded mounts allow launch", report.Accepted, new { report.Reason, engine.TotalFuel });
    }

    private int terraceWallId, terraceLampId;

    private void AddTerraceLamp(Context c)
    {
        var bands = source.GetComponent<ABBandMap>();
        var top = bands.Translate(origin, bands.BandForLevel(2));
        var wall = ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.Steel);
        wall.SetFaction(Faction.OfPlayer);
        GenSpawn.Spawn(wall, top + new IntVec3(4, 0, 1), source);
        var edge = top + new IntVec3(5, 0, 1);
        var air = edge.GetTerrain(source);
        // Temporarily provide footing for installation, then inspect both objects over air.
        source.terrainGrid.SetTerrain(edge, TerrainDef.Named("AB_RoofSurface"));
        var lamp = ThingMaker.MakeThing(ThingDef.Named("WallLamp"));
        lamp.SetFaction(Faction.OfPlayer);
        GenSpawn.Spawn(lamp, edge, source, Rot4.West);
        var loose = GenSpawn.Spawn(ThingMaker.MakeThing(ThingDef.Named("Gun_Autopistol")), edge, source);
        source.terrainGrid.SetTerrain(edge, air);
        terraceWallId = wall.thingIDNumber;
        terraceLampId = lamp.thingIDNumber;
        identities.Add(terraceWallId, (2, wall.Position - top));
        identities.Add(terraceLampId, (2, edge - top));
        c.Check("terrace lamp and loose item share the air cell", lamp.Position == edge && loose.Position == edge
            && edge.GetThingList(source).Contains(loose) && GenConstruct.GetWallAttachedTo(lamp) == wall
            && edge.GetTerrain(source) == TerrainDef.Named("AB_OpenAir"));
        var blocked = engine.CanLaunch(console);
        c.Check("traveling lamp does not exempt loose cargo on the same cell", !blocked.Accepted
            && blocked.Reason == "AB_GravshipDecksDisconnected".Translate(2).ToString());
        loose.Destroy();

        if (TestMounts)
            AddMounts(c, top);

        var outside = top + new IntVec3(-2, 0, 6);
        source.terrainGrid.SetTerrain(outside, TerrainDef.Named("AB_RoofSurface"));
        var bed = GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Bed, ThingDefOf.Steel),
            outside + IntVec3.South, source, Rot4.North);
        source.terrainGrid.SetTerrain(outside, air);
        partialId = bed.thingIDNumber;
        var zone = source.zoneManager.ZoneAt(top + zoneCell);
        zone.AddCell(top + zoneCell + IntVec3.South);
        zone.AddCell(top + zoneCell + IntVec3.South * 2);
        c.Check("terrace overlap is distinct from disconnected cargo", bed.OccupiedRect().Contains(outside)
            && (top + zoneCell + IntVec3.South * 2).GetTerrain(source) == air && engine.CanLaunch(console).Accepted);
    }

    private int tankId, extraEngineId, extenderId, lampId, edgeId, batteryId, surfaceEdgeId, range;
    private readonly HashSet<int> facilities = new();

    private void AddEquipment(Context c)
    {
        var bands = source.GetComponent<ABBandMap>();
        var upper = bands.Translate(origin, bands.BandForLevel(1));
        Thing Place(string name, int x, int z, Rot4 rotation)
        {
            var def = ThingDef.Named(name);
            var thing = ThingMaker.MakeThing(def, def.MadeFromStuff ? ThingDefOf.Steel : null);
            thing.SetFaction(Faction.OfPlayer);
            var local = new IntVec3(x, 0, z);
            GenSpawn.Spawn(thing, upper + local, source, rotation);
            if (thing.TryGetComp<CompGravshipFacility>() != null)
                facilities.Add(thing.thingIDNumber);
            c.Check("installed " + name + " at " + local, thing.Spawned && thing.Position == upper + local);
            identities.Add(thing.thingIDNumber, (1, local));
            return thing;
        }

        range = engine.MaxLaunchDistance;
        float fuel = engine.TotalFuel;
        var tank = Place("LargeChemfuelTank", -1, -3, Rot4.North);
        tank.TryGetComp<CompRefuelable>().Refuel(317);
        tankId = tank.thingIDNumber;
        if (UnlinkedExtender)
            extenderId = Place("GravFieldExtender", 5, -2, Rot4.North).thingIDNumber;
        else
        {
            var extra = (Building_GravEngine)Place("GravEngine", 5, -2, Rot4.North);
            extra.RenamableLabel = "Spare engine";
            extraEngineId = extra.thingIDNumber;
        }
        Place("SmallThruster", -5, -5, Rot4.North);
        Place("PilotConsole", -5, 4, Rot4.North);
        var surfaceLamp = ThingMaker.MakeThing(ThingDef.Named("WallLamp"));
        surfaceLamp.SetFaction(Faction.OfPlayer);
        GenSpawn.Spawn(surfaceLamp, origin + new IntVec3(8, 0, 1), source, Rot4.West);
        surfaceEdgeId = surfaceLamp.thingIDNumber;
        identities.Add(surfaceEdgeId, (0, surfaceLamp.Position - origin));
        Place("Wall", 7, 1, Rot4.North);
        // Normal air-spawn protection redirects new buildings. Remove the setup footing before inspection.
        var edge = upper + new IntVec3(8, 0, 1);
        var air = edge.GetTerrain(source);
        source.terrainGrid.SetTerrain(edge, TerrainDef.Named("AB_RoofSurface"));
        edgeId = Place("WallLamp", 8, 1, Rot4.West).thingIDNumber;
        source.terrainGrid.SetTerrain(edge, air);
        c.Check("upper equipment adds no fuel or range", engine.TotalFuel == fuel && engine.MaxLaunchDistance == range);
        CheckEquipment(c, "source", engine, source.listerThings.AllThings, Rot4.North);
    }

    private void CheckEquipment(Context c, string stage, Building_GravEngine active, List<Thing> things, Rot4 rotation)
    {
        Thing ById(int id) => things.Single(t => t.thingIDNumber == id);
        if (!UnlinkedExtender)
            c.Check(stage + " spare retains its name", ById(extraEngineId) is Building_GravEngine { RenamableLabel: "Spare engine" });
        c.Check(stage + " reserve fuel unchanged", ById(tankId).TryGetComp<CompRefuelable>().Fuel == 317f);
        c.Check(stage + " battery retains charge", ById(batteryId).TryGetComp<CompPowerBattery>().StoredEnergy is > 290f and <= 300f);
        if (!active.Spawned)
            return;
        c.Check(stage + " surface engine remains active", active.thingIDNumber == engineId
            && GravshipUtility.GetPlayerGravEngine_NewTemp(active.Map) == active && active.MaxLaunchDistance == range);
        var components = facilities.Select(id => ById(id).TryGetComp<CompGravshipFacility>()).ToList();
        c.Check(stage + " upper equipment inactive", components.Count == (UnlinkedExtender ? 4 : 3)
            && components.All(comp => !comp.CanBeActive),
            components.Select(comp => new { comp.parent.ThingID, engine = comp.engine?.ThingID, comp.CanBeActive }).ToArray());
        if (UnlinkedExtender)
            c.Check(stage + " extender has no link", ById(extenderId).TryGetComp<CompGravshipFacility>().LinkedBuildings.Count == 0);
        var power = ById(lampId).TryGetComp<CompPowerTrader>();
        c.Check(stage + " powered wall lamp connected to same battery", power.PowerOn && power.connectParent?.parent == ById(batteryId),
            new { power.PowerOn, parent = power.connectParent?.parent.ThingID, batteryId });
        foreach (int id in new[] { lampId, edgeId, surfaceEdgeId })
        {
            var lamp = ById(id);
            var wall = GenConstruct.GetWallAttachedTo(lamp);
            c.Check(stage + " rotated wall mount " + id, wall != null && GenConstruct.GetAttachedBuildings(wall).Contains(lamp)
                && lamp.Rotation == rotation.Rotated(id == lampId ? RotationDirection.Clockwise : RotationDirection.Counterclockwise));
        }
        c.Check(stage + " edge lamp over open air", ById(edgeId).Position.GetTerrain(active.Map) == TerrainDef.Named("AB_OpenAir"));
    }

    private void AddOrdinaryCargo(Context c, bool spill)
    {
        var bands = source.GetComponent<ABBandMap>();
        for (int level = 0; level <= 1; level++)
        {
            var deck = bands.Translate(origin, bands.BandForLevel(level));
            Thing Place(string name, int x, int z)
            {
                var def = ThingDef.Named(name);
                var thing = ThingMaker.MakeThing(def, def.MadeFromStuff ? ThingDefOf.Steel : null);
                if (thing is Building)
                    thing.SetFaction(Faction.OfPlayer);
                var local = new IntVec3(x, 0, z);
                GenSpawn.Spawn(thing, deck + local, source, Rot4.North);
                c.Check("placed " + name + " on level " + level, thing.Spawned && thing.Position == deck + local);
                identities.Add(thing.thingIDNumber, (level, local));
                ordinary.Add(thing.thingIDNumber, def);
                return thing;
            }

            if (spill)
            {
                ((Filth)Place("Filth_Blood", 1, -3)).ThickenFilth();
                continue;
            }

            Place("Filth_Dirt", -1, -3);
            Place("Filth_RubbleBuilding", 0, -3);
            Place("PlantPot", 2, -2);
            ((Plant)Place("Plant_Rose", 2, -2)).Growth = 0.7f;
            Place("HydroponicsBasin", -2, -2);
            var rice = (Plant)Place("Plant_Rice", -2, -2);
            rice.Growth = 0.4f;
            rice.sown = true;
        }
        if (spill)
            c.Check("spill before fuel consumption", engine.TotalFuel == beforeFuel && engine.Spawned);
    }

    private void CheckOrdinaryCargo(Context c, string stage, Thing thing)
    {
        if (!ordinary.TryGetValue(thing.thingIDNumber, out var def))
            return;
        bool intact = thing switch
        {
            Plant plant => plant.sown ? plant.Growth >= 0.4f && def == ThingDef.Named("Plant_Rice")
                : plant.Growth >= 0.7f && def == ThingDef.Named("Plant_Rose"),
            Filth filth => filth.thickness == (def == ThingDef.Named("Filth_Blood") ? 2 : 1),
            _ => true
        };
        c.Check(stage + " " + def.defName + " state " + thing.thingIDNumber,
            thing.def == def && intact && thing.Spawned != thing.BeingTransportedOnGravship);
    }

    private void RunPerformance(Context c)
    {
        Step(c, 120);
        AccessTools.Field(typeof(CompPilotConsole), "engine").SetValue(console, engine);
        engine.launchInfo = new LaunchInfo { pilot = pilot, quality = 1 };
        var ready = engine.CanLaunch(console);
        c.Check("performance fixture has a launchable ship", ready.Accepted, new { ready.Reason });
        if (!ready.Accepted)
            throw new InvalidOperationException(ready.Reason);

        destination = Targets().First(tile => tile.Tile.PrimaryBiome == BiomeDefOf.Desert);
        ABMod.Settings.allowMoreFloors = PerformanceFloors > 7;
        c.ReleaseForNativeTransition();
        double initialRss = ReadRssMiB();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var target = Generate(destination, PerformanceFloors - 1);
        double generation = timer.Elapsed.TotalMilliseconds;
        Current.Game.CurrentMap = target;
        c.AcquireNativeMap();
        Configure(c);
        var bands = target.GetComponent<ABBandMap>();
        c.Check("performance fixed floor dimensions", target.Size.x == StackWidth
            && bands.RectOfBand(bands.surfaceBand).Height == StackWidth && bands.bandCount == PerformanceFloors);
        Step(c, 120);
        double controlRss = ReadRssMiB();
        double controlTicks = MeasureTicks(c);
        timer.Restart();
        var ship = GravshipUtility.GenerateGravship(engine);
        double capture = timer.Elapsed.TotalMilliseconds;
        InTransit(c, ship, "measured capture");
        landedRotation = ship.Rotation = Rot4.East;
        var landing = AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABGravshipDeckTransfer"), "LandingProblem");
        landedRoot = LandingRoot(ship, target, landedRotation, landing);
        timer.Restart();
        GravshipPlacementUtility.PlaceGravshipInMap(ship, landedRoot, target, out var spawned);
        AccessTools.Method(typeof(GravshipPlacementUtility), "PostSwapMap").Invoke(null, new object[] { ship, spawned });
        Current.Game.Gravship = null;
        double placement = timer.Elapsed.TotalMilliseconds;
        Step(c, 120);
        double placedRss = ReadRssMiB();
        double placedTicks = MeasureTicks(c);
        c.Event("gravship-performance", new
        {
            floors = PerformanceFloors, width = StackWidth, bandHeight = StackWidth, surfaceCells = ship.Foundations.Count,
            generationMs = generation, captureMs = capture, placementMs = placement, initialRssMiB = initialRss,
            controlRssMiB = controlRss, landedRssMiB = placedRss, controlTicksPerSec = controlTicks,
            landedTicksPerSec = placedTicks, tickWindow = 300, stabilizationTicks = 120, targetTile = destination.ToString()
        });
        VerifyLanded(c, "performance placement");
    }

    private static void Step(Context c, int count)
    {
        for (int i = 0; i < count; i++)
            c.Step();
    }

    private static double MeasureTicks(Context c)
    {
        const int ticks = 300;
        var timer = System.Diagnostics.Stopwatch.StartNew();
        Step(c, ticks);
        return ticks / timer.Elapsed.TotalSeconds;
    }

    private static double ReadRssMiB()
    {
        string row = System.IO.File.ReadLines("/proc/self/status").First(line => line.StartsWith("VmRSS:", StringComparison.Ordinal));
        return double.Parse(row.Split((char[])null, StringSplitOptions.RemoveEmptyEntries)[1],
            System.Globalization.CultureInfo.InvariantCulture) / 1024;
    }

    private void Assign(Pawn pawn, Area area)
    {
        pawn.playerSettings.AreaRestrictionInPawnCurrentMap = area;
        areaAssignments.Add(pawn.thingIDNumber, area is Area_Home ? null : area.Label);
    }

    private Pawn AddPassenger(IntVec3 cell, Area area)
    {
        var pawn = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer,
            forceGenerateNewPawn: Orbital, canGeneratePawnRelations: false));
        GenSpawn.Spawn(pawn, cell, source);
        pawn.drafter.Drafted = true;
        var bands = source.GetComponent<ABBandMap>();
        int level = bands.LevelOf(cell);
        identities.Add(pawn.thingIDNumber, (level, cell - bands.Translate(origin, bands.BandForLevel(level))));
        if (area != null)
            Assign(pawn, area);
        return pawn;
    }

    private static void CheckDeparture(Gravship __result)
    {
        var test = cargoScenario;
        if (__result.Engine != test.engine)
            return;
        if (test.TestMounts)
        {
            foreach (var (mount, position) in test.fixedMounts)
                roofContext.Check("excluded mount after departure " + mount.thingIDNumber,
                    !__result.ContainsThing(mount) && mount.Spawned && mount.Map == test.source
                    && mount.Position == position && GenConstruct.GetWallAttachedTo(mount) == null,
                    new { mount.Spawned, mount.Destroyed, cell = mount.Position.ToString(), aboard = __result.ContainsThing(mount) });
        }
        if (test.LeftBehind)
            test.CheckSource(roofContext, "after source removal", test.source);
        if (test.orbitSource is { } map)
        {
            var cell = test.At(map, 1, test.otherCell);
            roofContext.Check("vacated orbital deck returns to space", cell.GetTerrain(map) == TerrainDefOf.Space,
                new { terrain = cell.GetTerrain(map).defName });
        }
    }

    private void CheckSource(Context c, string stage, Map old)
    {
        var bands = old.GetComponent<ABBandMap>();
        var upper = bands.Translate(origin, bands.BandForLevel(1));
        foreach (var (id, offset) in new[] { (excludedId, new IntVec3(-3, 0, -4)), (partialId, new IntVec3(-2, 0, 6)) })
        {
            var cell = upper + offset;
            c.Check(stage + " left behind " + id, cell.GetThingList(old).Any(t => t.thingIDNumber == id && t.Position == cell)
                && cell.GetTerrain(old) == ABDefOf.AB_RoofSurface && !(origin + offset).Roofed(old),
                new { id, terrain = cell.GetTerrain(old).defName });
        }
        c.Check(stage + " vacant source floor becomes air", (upper + otherCell).GetTerrain(old) == ABDefOf.AB_OpenAir);
        c.Check(stage + " source zone ownership", old.zoneManager.ZoneAt(upper + otherCell)?.ID == otherId
            && !old.zoneManager.AllZones.Any(z => z.ID == stockId || z.ID == growId));
    }

    private void AddLeftBehind(Context c)
    {
        var bands = source.GetComponent<ABBandMap>();
        var upper = bands.Translate(origin, bands.BandForLevel(1));
        var stock = (Zone_Stockpile)source.zoneManager.ZoneAt(upper + zoneCell);
        stockId = stock.ID;
        stock.Hidden = true;
        stock.settings.Priority = StoragePriority.Critical;
        for (int z = -4; z >= -7; z--)
            stock.AddCell(upper + new IntVec3(3, 0, z));
        // This build of Odyssey cannot deserialize MoveableGrowZone in flight.
        if (StopAt != "flight")
        {
            var grow = new Zone_Growing(source.zoneManager) { label = "Deck crops", allowSow = false, allowCut = false };
            grow.SetPlantDefToGrow(ThingDef.Named("Plant_Corn"));
            source.zoneManager.RegisterZone(grow);
            grow.AddCell(upper + growCell);
            grow.AddCell(upper + growCell + IntVec3.South);
            growId = grow.ID;
        }
        var other = new DeckTestZone(source.zoneManager);
        source.zoneManager.RegisterZone(other);
        other.AddCell(upper + otherCell);
        otherId = other.ID;
        c.Check("zones allow launch", engine.CanLaunch(console).Accepted);
        var edge = upper + new IntVec3(-2, 0, 7);
        source.terrainGrid.SetTerrain(edge, TerrainDef.Named("AB_RoofSurface"));
        var partial = GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Bed, ThingDefOf.Steel),
            edge + IntVec3.South, source, Rot4.North);
        source.terrainGrid.SetTerrain(edge, TerrainDef.Named("AB_OpenAir"));
        partialId = partial.thingIDNumber;
        c.Check("partial building allows launch", engine.CanLaunch(console).Accepted);
        var excluded = GenSpawn.Spawn(ThingDef.Named("Shuttle"), upper + new IntVec3(-3, 0, -4), source);
        excludedId = excluded.thingIDNumber;
        c.Check("excluded and partial fixture", !excluded.def.bringAlongOnGravship
            && partial.OccupiedRect().Cells.Count(cell => cell.GetTerrain(source) == TerrainDef.Named("AB_OpenAir")) == 1);
        Messages.Clear();
        GravshipUtility.PreLaunchConfirmation(engine, () => { });
        var dialog = Find.WindowStack.Windows.OfType<Dialog_MessageBox>().Last();
        string warning = dialog.text.ToString();
        c.Check("partial building warning", warning.Contains("BuildingsWillBeLeftBehind".Translate())
            && warning.Contains(partial.LabelShort.CapitalizeFirst()) && !warning.Contains(excluded.LabelShort.CapitalizeFirst())
            && !warning.Contains("SubstructureOutsideFootprint".Translate()), new { warning });
        warningDialog = dialog;
        ABBandView.SetBand(source, bands.BandForLevel(1), false);
        Find.CameraDriver.SetRootPosAndSize(upper.ToVector3Shifted(), 12f);
    }

    private Dialog_MessageBox warningDialog;
    private int warningFrames;

    private void AddBills(Thing bench, Zone_Stockpile stockpile, int level, IntVec3 deckOrigin, bool trackPosition = true)
    {
        var stack = ((IBillGiver)bench).BillStack;
        var recipe = bench.def.AllRecipes.First();
        var destinationBill = new Bill_Production(recipe);
        var controlBill = new Bill_Production(recipe);
        stack.AddBill(destinationBill);
        stack.AddBill(controlBill);
        destinationBill.SetStoreMode(BillStoreModeDefOf.SpecificStockpile, stockpile.GetSlotGroup());
        var bands = source.GetComponent<ABBandMap>();
        IntVec3 stockCell = stockpile.Cells.Single();
        int stockLevel = bands.LevelOf(stockCell);
        IntVec3 stockLocal = stockCell - bands.Translate(origin, bands.BandForLevel(stockLevel));
        billAssignments.Add((bench.thingIDNumber, stockLevel, stockLocal,
            destinationBill.GetUniqueLoadID(), controlBill.GetUniqueLoadID()));
        if (trackPosition)
            identities.Add(bench.thingIDNumber, (level, bench.Position - deckOrigin));
    }

    private static void WatchRoofs(Context c)
    {
        roofContext = c;
        roofHooks.Patch(AccessTools.Method(typeof(RoofCollapseBufferResolver),
            nameof(RoofCollapseBufferResolver.CollapseRoofsMarkedToCollapse)),
            prefix: new HarmonyMethod(typeof(GravshipDecks), nameof(RecordRoofCollapse)));
    }

    private static void RecordRoofCollapse(Map ___map)
    {
        var cells = ___map.roofCollapseBuffer.CellsMarkedToCollapse;
        if (cells.Count == 0)
            return;
        roofContext.Event("roof-collapse", new
        {
            stage = roofStage,
            tile = ___map.Tile.ToString(),
            count = cells.Count,
            roofs = cells.GroupBy(cell => ___map.roofGrid.RoofAt(cell)?.defName ?? "removed")
                .ToDictionary(group => group.Key, group => group.Count()),
            sample = cells.Take(8).Select(cell => cell.ToString()).ToArray()
        });
    }

    private static void Press(string label, bool active, ref bool __result)
    {
        if (press != null && active && label == press && Event.current.type == EventType.Repaint)
        {
            press = null;
            __result = true;
        }
    }

    private IEnumerable<PlanetTile> Targets() =>
        Enumerable.Range(0, Find.WorldGrid.TilesCount).Select(i => new PlanetTile(i))
            .Where(t => t != source.Tile && !Find.WorldObjects.AnyWorldObjectAt(t) && t.Tile.hilliness == Hilliness.Flat)
            .OrderBy(t => (Find.WorldGrid.GetTileCenter(t) - Find.WorldGrid.GetTileCenter(source.Tile)).sqrMagnitude)
            .Where(t => TileFinder.IsValidTileForNewSettlement(t, forGravship: true)
                && GravshipUtility.TryGetPathFuelCost(source.Tile, t, out float cost, out int distance, fuelFactor: engine.FuelUseageFactor)
                && cost <= engine.TotalFuel && distance <= engine.MaxLaunchDistance);

    private Map Generate(PlanetTile tile, int above, int below = 0)
    {
        ABMod.Settings.upperLevels = above;
        ABMod.Settings.lowerLevels = below;
        var parent = SettleUtility.AddNewHome(tile, Faction.OfPlayer);
        Map map = GetOrGenerateMapUtility.GetOrGenerateMap(tile, Find.World.info.initialMapSize, parent.def);
        ABMod.Settings.upperLevels = ABMod.Settings.lowerLevels = 0;
        return map;
    }

    private IEnumerable<PlanetTile> OrbitTargets()
    {
        var orbit = Find.WorldGrid.Orbit;
        return Enumerable.Range(0, orbit.TilesCount).Select(i => new PlanetTile(i, orbit))
            .Where(tile => !Find.WorldObjects.AnyWorldObjectAt(tile))
            .OrderBy(tile => (Find.WorldGrid.GetTileCenter(tile) - Find.WorldGrid.GetTileCenter(sourceTile)).sqrMagnitude);
    }

    private Map GenerateOrbit(PlanetTile tile, int above)
    {
        // A prior flight is represented by a real Odyssey space map generated with
        // a confirmed AASB floor plan. The test flight then uses the existing-map route.
        var floors = AccessTools.TypeByName("AsAboveSoBelow.ABGravshipFloors");
        var choice = Activator.CreateInstance(AccessTools.Inner(floors, "Choice"), nonPublic: true);
        Traverse.Create(choice).Field("tile").SetValue(tile);
        Traverse.Create(choice).Field("above").SetValue(above);
        var arriving = AccessTools.Field(floors, "arriving");
        var parent = (MapParent)WorldObjectMaker.MakeWorldObject(tile.LayerDef.DefaultWorldObject);
        parent.Tile = tile;
        parent.SetFaction(Faction.OfPlayer);
        Find.WorldObjects.Add(parent);
        arriving.SetValue(null, choice);
        try
        {
            return GetOrGenerateMapUtility.GetOrGenerateMap(tile, Find.World.info.initialMapSize, parent.def);
        }
        finally
        {
            arriving.SetValue(null, null);
        }
    }

    private static object Payload(Gravship ship)
    {
        var transfer = AccessTools.TypeByName("AsAboveSoBelow.ABGravshipDeckTransfer");
        return AccessTools.Method(transfer, "Payload").Invoke(null, new object[] { ship });
    }

    private void InTransit(Context c, Gravship ship, string stage)
    {
        var payload = Payload(ship);
        if (CheckPassengers)
        {
            CheckRiders(c, stage, ship, ship.Pawns.Cast<Thing>().Concat(ship.Things).ToList());
            if (SingleDeck)
                return;
        }
        c.Check(stage + " deck payload present", payload != null && ship.Engine.thingIDNumber == engineId);
        c.Check(stage + " highest signed payload offset", Traverse.Create(payload).Property("Above").GetValue<int>() == UpperDecks
            && Traverse.Create(payload).Property("Below").GetValue<int>() == 0);
        var held = ship.Pawns.Cast<Thing>().Concat(ship.Things).ToList();
        if (LeftBehind)
            c.Check(stage + " excluded and partial absent from cargo",
                !held.Any(t => t.thingIDNumber == partialId || t.thingIDNumber == excludedId));
        if (Equipment)
        {
            CheckEquipment(c, stage, ship.Engine, held, Rot4.North);
            c.Check(stage + " no upper thrust", !ship.Thrusters.Any(t => facilities.Contains(t.thingIDNumber)));
            if (UnlinkedExtender)
                c.Check(stage + " no upper field extension", !ship.GravFieldExtenderPositions.Any());
        }
        if (OrdinaryCargo)
        {
            c.Check(stage + " transient effect excluded", spark != null && !held.Contains(spark));
            foreach (var thing in held)
                CheckOrdinaryCargo(c, stage, thing);
        }
        if (CheckCargo)
        {
            if (!Anchored)
                c.Check(stage + " source map removed", Current.Game.FindMap(sourceTile) == null);
            VerifyCargo(c, stage, held);
            foreach (var (filter, members, _) in shelfGroups)
                c.Check(stage + " saved shelf members " + filter.defName, ship.areas.storageGroups.Any(group =>
                    group.members.OfType<Thing>().Select(thing => thing.thingIDNumber).ToHashSet().SetEquals(members)));
            foreach (var (bench, id, store, include, _) in shelfBills)
            {
                var bill = (Bill_Production)BillStackFor(held, bench).Bills
                    .Single(b => b.GetUniqueLoadID() == id);
                c.Check(stage + " vanilla in-flight shelf references " + id,
                    bill.GetStoreMode() == BillStoreModeDefOf.SpecificStockpile && (reloaded
                        ? bill.GetSlotGroup() == null && bill.GetIncludeSlotGroup() == null
                        : (bill.GetSlotGroup() as StorageGroup)?.GetUniqueLoadID() == store
                            && (bill.GetIncludeSlotGroup() as StorageGroup)?.GetUniqueLoadID() == include));
            }
        }
        foreach (var (id, expected) in identities)
        {
            var found = held.Where(thing => thing.thingIDNumber == id).ToList();
            c.Check(stage + " unspawned identity " + id, found.Count == 1 && !found[0].Spawned);
            if (expected.level > 0)
                c.Check(stage + " upper object absent from vanilla placements " + id,
                    !ship.PawnPlacements.Keys.Any(thing => thing.thingIDNumber == id)
                    && !ship.ThingPlacements.Keys.Any(thing => thing.thingIDNumber == id));
        }

        foreach (var deck in (System.Collections.IEnumerable)Traverse.Create(payload).Field("Decks").GetValue())
        {
            var data = Traverse.Create(deck);
            foreach (var saved in (System.Collections.IEnumerable)data.Field("Objects").GetValue())
            {
                var item = Traverse.Create(saved);
                var thing = item.Field("Thing").GetValue<Thing>();
                var pos = item.Field("Position").GetValue<PositionData>();
                c.Event("payload", new { stage, id = thing.thingIDNumber, faction = thing.Faction?.Name,
                    offset = pos.position.ToString(), deck = data.Field("Offset").GetValue<int>() });
                if (identities.TryGetValue(thing.thingIDNumber, out var expected))
                    c.Check(stage + " payload offset " + thing.thingIDNumber,
                        data.Field("Offset").GetValue<int>() == expected.level
                        && (returning ? PrefabUtility.GetAdjustedLocalPosition(expected.local, Rot4.East) : expected.local) == pos.position);
            }
        }
    }

    private void VerifyLanded(Context c, string stage, bool moved = false)
    {
        var map = Current.Game.FindMap(destination);
        var bands = map.GetComponent<ABBandMap>();
        var engines = map.listerThings.AllThings.OfType<Building_GravEngine>().ToList();
        c.Check(stage + " engine count", engines.Count == (Equipment && !UnlinkedExtender ? 2 : 1));
        var shipEngine = engines.Single(t => t.thingIDNumber == engineId);
        c.Check(stage + " engine root", shipEngine.Position == landedRoot && shipEngine.thingIDNumber == engineId);
        var surviving = Find.Maps.SelectMany(m => m.listerThings.AllThings).ToList();
        if (CheckPassengers)
            CheckRiders(c, stage, null, surviving);
        if (LeftBehind)
        {
            var stock = map.zoneManager.ZoneAt(At(map, 1, zoneCell)) as Zone_Stockpile;
            var grow = map.zoneManager.ZoneAt(At(map, 1, growCell)) as Zone_Growing;
            c.Check(stage + " clipped stockpile and settings", stock?.ID == stockId && stock.Hidden
                && stock.settings.Priority == StoragePriority.Critical && stock.Cells.Count == 4
                && Enumerable.Range(0, 4).All(i => stock.Cells.Contains(At(map, 1, zoneCell + IntVec3.South * i))));
            if (StopAt != "flight")
                c.Check(stage + " clipped growing zone and crop", grow?.ID == growId && grow.Cells.Count == 1
                    && grow.PlantDefToGrow.defName == "Plant_Corn" && !grow.allowSow && !grow.allowCut);
            c.Check(stage + " other zone stays off ship", map.zoneManager.ZoneAt(At(map, 1, otherCell)) == null);
            if (Anchored)
                CheckSource(c, stage, Current.Game.FindMap(sourceTile));
            else
                c.Check(stage + " neither left-behind object landed", !surviving.Any(t =>
                    t.thingIDNumber == partialId || t.thingIDNumber == excludedId));
        }
        if (Equipment)
            CheckEquipment(c, stage, shipEngine, surviving, landedRotation);
        if (TerraceLamp)
        {
            c.Check(stage + " terrace bed stays and stockpile clips to two cells",
                surviving.Single(t => t.thingIDNumber == partialId).Map.Tile == sourceTile
                && map.zoneManager.ZoneAt(At(map, 2, zoneCell))?.Cells.Count == 2);
            var lamp = surviving.Single(t => t.thingIDNumber == terraceLampId);
            var wall = surviving.Single(t => t.thingIDNumber == terraceWallId);
            c.Check(stage + " rotated terrace lamp remains on its original wall over air",
                GenConstruct.GetWallAttachedTo(lamp) == wall && GenConstruct.GetAttachedBuildings(wall).Contains(lamp)
                && lamp.Rotation == landedRotation.Rotated(RotationDirection.Counterclockwise)
                && lamp.Position.GetTerrain(map) == TerrainDef.Named("AB_OpenAir"));
        }
        foreach (var (id, expected) in identities)
        {
            var matches = surviving.Where(t => t.thingIDNumber == id).ToList();
            if (matches.Count == 1)
                CheckOrdinaryCargo(c, stage, matches[0]);
            var at = At(map, expected.level, expected.local);
            c.Event("landed-identity", new { stage, id, level = expected.level, requested = at.ToString(),
                positions = matches.Select(t => t.Position.ToString()).ToArray() });
            c.Check(stage + " identity " + id, matches.Count == 1 && matches[0].Map == map
                && (moved && id == passengerId ? bands.LevelOf(matches[0].Position) == 0 : matches[0].Position == at));
        }
        foreach (var group in roofCells.GroupBy(cell => cell.level))
            c.Check(stage + " exact roofs " + group.Key, group.All(cell => map.roofGrid.RoofAt(At(map, cell.level, cell.local)) == RoofDefOf.RoofConstructed));
        if (SingleDeck)
            return;
        c.Check(stage + " upper foundation", map.terrainGrid.FoundationAt(At(map, 1, testRoof)) == TerrainDefOf.Substructure);
        foreach (var (lower, upper) in stairIdentities)
        {
            var near = surviving.OfType<Building_ABStairs2>().Single(thing => thing.thingIDNumber == lower);
            var far = surviving.OfType<Building_ABStairs2>().Single(thing => thing.thingIDNumber == upper);
            c.Check(stage + " original reciprocal stairs " + lower, near.Counterparts.SequenceEqual(new[] { far })
                && far.Counterparts.SequenceEqual(new[] { near }));
        }
        foreach (var (level, label, local) in zoneIdentities)
        {
            c.Check(stage + " stockpile on level " + level,
                map.zoneManager.ZoneAt(At(map, level, local)) is Zone_Stockpile zone && zone.label == label);
            c.Check(stage + " allowed area on level " + level,
                map.areaManager.GetLabeled("Deck Watch") is Area_Allowed allowed && allowed[At(map, level, areaCell)]);
        }
        c.Check(stage + " upper stockpile", map.zoneManager.ZoneAt(At(map, 1, zoneCell)) is Zone_Stockpile { label: "Deck Stores" });
        c.Check(stage + " upper allowed area", map.areaManager.GetLabeled("Deck Watch") is Area_Allowed area && area[At(map, 1, areaCell)]);
        if (CheckAssignments)
            VerifyAssignments(c, stage, map, landed: true);
        if (CheckCargo)
            VerifyLandedCargo(c, stage, map);
        if (Anchored)
            c.Check(stage + " unrelated bed stays at source",
                surviving.Any(thing => thing.thingIDNumber == unrelatedId && thing.Map.Tile == sourceTile));
        else
            c.Check(stage + " unanchored source abandoned", Current.Game.FindMap(sourceTile) == null);
    }

    private void VerifyCargo(Context c, string stage, List<Thing> things)
    {
        var steel = things.Concat(things.OfType<Pawn>().Select(pawn => pawn.carryTracker?.CarriedThing))
            .Where(thing => thing?.def == ThingDefOf.Steel).ToList();
        foreach (var (id, count) in new[] { (hauledId, 17), (nearbyStackId, 11) })
        {
            var matches = steel.Where(thing => thing.thingIDNumber == id).ToList();
            c.Check(stage + " steel stack " + count + " retains identity and count",
                matches.Count == 1 && matches[0].stackCount == count,
                steel.Select(thing => new { thing.thingIDNumber, thing.stackCount }).ToArray());
        }
        c.Check(stage + " exactly 28 steel in two stacks", steel.Count == 2 && steel.Sum(thing => thing.stackCount) == 28);
    }

    private void VerifyLandedCargo(Context c, string stage, Map map)
    {
        VerifyCargo(c, stage, map.listerThings.AllThings);
        StorageGroup FindGroup(Map where, ThingDef filter, int[] members)
        {
            var group = where.storageGroups.StorageGroupsForReading.FirstOrDefault(g =>
                g.members.OfType<Thing>().Select(t => t.thingIDNumber).ToHashSet().SetEquals(members)
                && g.members.All(member => member.Map == where && member.Group == g));
            c.Check(stage + " " + filter.defName + " shelf membership and settings on " + where.Tile, group != null
                && group.RenamableLabel == "Flight Shelves" && group.GetStoreSettings().Priority == StoragePriority.Important
                && group.GetStoreSettings().filter.AllowedThingDefs.SequenceEqual(new[] { filter }));
            return group;
        }

        foreach (var (filter, members, _) in shelfGroups)
            FindGroup(map, filter, members);
        if (Anchored)
        {
            var shoreMap = Current.Game.FindMap(sourceTile);
            foreach (var (filter, _, shore) in shelfGroups.Where(group => group.shore.Length > 0))
            {
                var group = FindGroup(shoreMap, filter, shore);
                var bench = (IBillGiver)shoreMap.listerThings.AllThings.Single(t => t.thingIDNumber == shoreBench);
                var bill = (Bill_Production)bench.BillStack.Bills.Single(b => b.GetUniqueLoadID() == shoreBill);
                c.Check(stage + " shore bill keeps the shore half of the group",
                    group != null && ReferenceEquals(bill.GetSlotGroup(), group)
                        && ReferenceEquals(bill.GetIncludeSlotGroup(), group));
            }
        }

        foreach (var (bench, id, _, include, label) in shelfBills)
        {
            var bill = (Bill_Production)BillStackFor(map.listerThings.AllThings, bench).Bills
                .Single(b => b.GetUniqueLoadID() == id);
            var first = map.storageGroups.StorageGroupsForReading.FirstOrDefault(group => group.RenamableLabel == label);
            c.Check(stage + " vanilla shelf destination " + id, StopAt == "flight" || first == null
                ? bill.GetStoreMode() == BillStoreModeDefOf.DropOnFloor && bill.GetSlotGroup() == null
                : bill.GetStoreMode() == BillStoreModeDefOf.SpecificStockpile && ReferenceEquals(bill.GetSlotGroup(), first));

            // Spawned benches lose off-map include groups on reload. The packed flight leaves no source map.
            c.Check(stage + " vanilla shelf include group " + id, reloaded
                ? bill.GetIncludeSlotGroup() == null
                : (bill.GetIncludeSlotGroup() as StorageGroup)?.GetUniqueLoadID() == include);
        }
    }

    private static BillStack BillStackFor(IEnumerable<Thing> things, int bench) =>
        things.Select(thing => thing.GetInnerIfMinified()).OfType<Thing>()
            .OfType<IBillGiver>().Single(giver => ((Thing)giver).thingIDNumber == bench).BillStack;

    private static readonly List<HashSet<string>> billUpdates = new();

    private static void ObserveBillUpdate(Map map)
    {
        // TakeoffEnded also updates bills on the anchored source map.
        if (GravshipPlacementUtility.placingGravship)
            billUpdates.Add(BillUtility.MapBills(map).Select(bill => bill.GetUniqueLoadID()).ToHashSet());
    }

    private void VerifyAssignments(Context c, string stage, Map map, bool landed)
    {
        if (landed && !MeasurePerformance)
            c.Check(stage + " one vanilla destination update per landing with bills from all decks",
                billUpdates.Count == (returning ? 2 : 1)
                && billAssignments.All(item => billUpdates.Last().Contains(item.destinationBill))
                && shelfBills.All(item => billUpdates.Last().Contains(item.bill)),
                new { updates = billUpdates.Count });
        IntVec3 Cell(int level, IntVec3 local) => landed ? At(map, level, local)
            : map.GetComponent<ABBandMap>().Translate(origin, map.GetComponent<ABBandMap>().BandForLevel(level)) + local;
        var stock = map.zoneManager.ZoneAt(Cell(1, zoneCell)) as Zone_Stockpile;
        var decoy = map.zoneManager.ZoneAt(Cell(0, decoyCell)) as Zone_Stockpile;
        c.Check(stage + " distinct same-name stockpiles on both decks", stock != null && decoy != null
            && stock != decoy && stock.label == decoy.label);
        foreach (var (bench, stockLevel, stockLocal, destinationBill, controlBill) in billAssignments)
        {
            var stack = BillStackFor(map.listerThings.AllThings, bench);
            var bill = stack.Bills.Single(item => item.GetUniqueLoadID() == destinationBill);
            if (!landed)
            {
                var expectedStock = (Zone_Stockpile)map.zoneManager.ZoneAt(Cell(stockLevel, stockLocal));
                c.Check(stage + " original bill targets selected stockpile " + bench,
                    expectedStock != null && bill.GetStoreMode() == BillStoreModeDefOf.SpecificStockpile
                        && ReferenceEquals(bill.GetSlotGroup(), expectedStock.GetSlotGroup()));
            }
            else if (StopAt is "flight" or "pending")
                c.Check(stage + " deleted zone reference lost on reload " + bench,
                    bill.GetStoreMode() == BillStoreModeDefOf.DropOnFloor && bill.GetSlotGroup() == null);
            else
            {
                var first = map.zoneManager.AllZones.OfType<Zone_Stockpile>()
                    .First(zone => zone.RenamableLabel == stock.RenamableLabel);
                c.Check(stage + " first matching stockpile label " + bench,
                    bill.GetStoreMode() == BillStoreModeDefOf.SpecificStockpile
                        && ReferenceEquals(bill.GetSlotGroup(), first.GetSlotGroup()));
            }
            var control = stack.Bills.Single(item => item.GetUniqueLoadID() == controlBill);
            c.Check(stage + " best stockpile bill remains unchanged " + bench,
                control.GetStoreMode() == BillStoreModeDefOf.BestStockpile && control.GetSlotGroup() == null);
        }
        foreach (var (id, label) in areaAssignments)
        {
            var pawn = map.mapPawns.AllPawnsSpawned.Single(item => item.thingIDNumber == id);
            var area = label == null ? map.areaManager.Home : map.areaManager.GetLabeled(label);
            c.Check(stage + " original pawn restriction " + id, area != null && pawn.playerSettings.AreaRestrictionInPawnCurrentMap == area);
        }
        c.Check(stage + " surface allowed area stays on the surface",
            map.areaManager.GetLabeled("Surface Watch") is Area_Allowed surfaceArea
                && surfaceArea[Cell(0, areaCell)] && !surfaceArea[Cell(1, areaCell)]);
    }

    private IntVec3 At(Map map, int level, IntVec3 local)
    {
        var bands = map.GetComponent<ABBandMap>();
        return bands.Translate(landedRoot, bands.BandForLevel(level)) + PrefabUtility.GetAdjustedLocalPosition(local, landedRotation);
    }

    private void Finish(Context c)
    {
        Current.Game.CurrentMap = StopAt == "flight" && (!Orbital || CheckCargo) ? flightCheckpointMap
            : Anchored ? source : Current.Game.FindMap(destination);
        c.AcquireNativeMap();
        Configure(c);
    }

    private void Choose(Context c, PlanetTile tile)
    {
        c.Check("flight has a vanilla fuel quote", GravshipUtility.TryGetPathFuelCost(engine.Map.Tile, tile, out var quote, out _));
        expectedFuel = beforeFuel - quote;
        var picker = Find.TilePicker;
        var validator = Traverse.Create(picker).Field("validator").GetValue<Func<PlanetTile, bool>>();
        c.Check("vanilla tile range and fuel validator", validator(tile));
        var choose = Traverse.Create(picker).Field("tileChosen").GetValue<Action<PlanetTile>>();
        Traverse.Create(picker).Method("StopTargetingInt").GetValue();
        choose(tile);
    }

    private static bool CanDepartAgain(Designator_MoveGravship designator, GravshipLandingMarker marker,
        Map target, ABBandMap bands, IntVec3 cursor)
    {
        var adjusted = Traverse.Create(designator).Method("GetSizeRotAdjustedCell", cursor).GetValue<IntVec3>();
        var root = PrefabUtility.GetRoot(adjusted, marker.gravship.Bounds.Size, marker.GravshipRotation);
        if (!marker.ThrusterCells.Select(local => root + local).All(cell =>
            cell.InBounds(target) && cell.GetEdifice(target) == null && !cell.Roofed(target)))
            return false;
        var air = TerrainDef.Named("AB_OpenAir");
        bool orbital = target.Biome.inVacuum;
        var upper = marker.GravshipCells.Select(local => bands.Translate(root + local, bands.surfaceBand + 1)).ToHashSet();
        return upper.All(cell => GenAdj.CardinalDirections.All(delta => upper.Contains(cell + delta)
            || (cell + delta).InBounds(target) && ((cell + delta).GetTerrain(target) == air
                || orbital && (cell + delta).GetTerrain(target) == TerrainDefOf.Space)));
    }

    public override bool AdvanceNative(Context c)
    {
        ++frame;
        roofStage = phase switch
        {
            0 => "launch validation",
            5 => "flight or destination generation",
            6 or 7 => "landing or retry",
            >= 8 and <= 11 => "after landing",
            14 or 15 => "orbital cabin breach",
            _ => "destination chooser"
        };
        if (phase == 0)
        {
            if (warningDialog == null)
            {
                AccessTools.Field(typeof(CompPilotConsole), "engine").SetValue(console, engine);
                engine.launchInfo = new LaunchInfo { pilot = pilot, quality = 1 };
                if (OrdinaryCargo)
                    AddOrdinaryCargo(c, spill: false);
                if (Equipment)
                    AddEquipment(c);
                if (TerraceLamp)
                    AddTerraceLamp(c);
                if (CheckPassengers)
                {
                    PreparePassengers(c);
                    return false;
                }
                if (LeftBehind)
                {
                    AddLeftBehind(c);
                    return false;
                }
            }
            else
            {
                if (CheckPassengers && warningFrames % 2 == 0)
                    ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(c.Output, $"launch-{warningFrames:D3}.png"));
                if (++warningFrames == 10)
                    ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(c.Output, "partial-warning.png"));
                if (warningFrames < 15)
                    return false;
                if (warningFrames == 15)
                    warningDialog.Close();
                if (CheckPassengers && !SingleDeck && warningFrames == 21)
                {
                    var bands = source.GetComponent<ABBandMap>();
                    ABBandView.SetBand(source, bands.BandForLevel(1), false);
                    Find.CameraDriver.SetRootPosAndSize(bands.Translate(origin, bands.BandForLevel(1)).ToVector3Shifted(), 12f);
                }
                if (warningFrames == 24)
                    ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(c.Output, "before-launch.png"));
                if (warningFrames < 28)
                    return false;
                warningDialog = null;
            }
            var ready = engine.CanLaunch(console);
            c.Check("ready to launch", ready.Accepted, new { ready.Reason, fuel = engine.TotalFuel, engine.MaxLaunchDistance });
            c.Check("fixture anchor policy", source.listerThings.AnyThingWithDef(ThingDefOf.GravAnchor) == Anchored);
            var sourceBands = source.GetComponent<ABBandMap>();
            foreach (var group in roofCells.Distinct().GroupBy(cell => cell.level))
            {
                var deckOrigin = sourceBands.Translate(origin, sourceBands.BandForLevel(group.Key));
                c.Check("fixture source roofs intact on level " + group.Key, group.All(cell =>
                    source.roofGrid.RoofAt(deckOrigin + cell.local) == RoofDefOf.RoofConstructed));
            }
            c.Check("fixture unrelated rooftop bed has its own support",
                source.listerThings.AllThings.Any(thing => thing.thingIDNumber == unrelatedId
                    && sourceBands.LevelOf(thing.Position) == 1
                    && sourceBands.Translate(thing.Position, sourceBands.surfaceBand).Roofed(source)));
            foreach (var (id, expected) in identities)
            {
                var thing = source.listerThings.AllThings.Single(t => t.thingIDNumber == id);
                c.Check("fixture source level " + id, sourceBands.LevelOf(thing.Position) == expected.level);
                c.Event("source-identity", new { id, faction = thing.Faction?.Name, cell = thing.Position.ToString(),
                    level = sourceBands.LevelOf(thing.Position), offset = expected.local.ToString(),
                    roof = source.roofGrid.RoofAt(thing.Position)?.defName,
                    foundation = source.terrainGrid.FoundationAt(thing.Position)?.defName });
            }
            if (!ready.Accepted)
            {
                var surface = engine.ValidSubstructure;
                var upper = sourceBands.Translate(origin, sourceBands.surfaceBand + 1);
                var mismatch = CellRect.CenteredOn(upper, 9).Cells.Where(cell =>
                {
                    var below = sourceBands.Translate(cell, sourceBands.surfaceBand);
                    return cell.GetTerrain(source) != TerrainDef.Named("AB_OpenAir")
                        && (!surface.Contains(below) || source.terrainGrid.BaseTerrainAt(cell).defName != "AB_RoofSurface"
                            || source.roofGrid.RoofAt(below) != RoofDefOf.RoofConstructed);
                }).Take(20).Select(cell => new
                {
                    sky = cell.ToString(), terrain = cell.GetTerrain(source).defName,
                    baseTerrain = source.terrainGrid.BaseTerrainAt(cell).defName,
                    ship = surface.Contains(sourceBands.Translate(cell, sourceBands.surfaceBand)),
                    roofBelow = source.roofGrid.RoofAt(sourceBands.Translate(cell, sourceBands.surfaceBand))?.defName
                }).ToArray();
                c.Event("fixture-layout", new { size = surface.Count, mismatch });
                throw new InvalidOperationException(ready.Reason);
            }
            beforeFuel = engine.TotalFuel;
            if (Orbital)
            {
                var overhead = Find.WorldGrid.Orbit.GetClosestTile_NewTemp(sourceTile);
                destination = OrbitTargets().First(tile => (StopAt != "flight" || tile != overhead)
                    && GravshipUtility.TryGetPathFuelCost(sourceTile, tile, out var cost, out var distance,
                        fuelFactor: engine.FuelUseageFactor) && cost <= engine.TotalFuel
                    && distance <= Mathf.FloorToInt(engine.MaxLaunchDistance / tile.LayerDef.rangeDistanceFactor));
            }
            else
                destination = Targets().ElementAt(StopAt == "flight" ? 18 : 0);
            if (!SingleDeck)
            {
                if (CheckAssignments)
                    VerifyAssignments(c, "source", source, landed: false);
                c.Check("vanilla footprint stays planar", !engine.ValidSubstructure.Contains(passenger.Position));
                c.Check("upstairs passenger counted", GravshipUtility.IsOnboardGravship_NewTemp(passenger.Position,
                    engine, passenger, desperate: Tall, respectAllowedAreas: false));
                if (Tall)
                    c.Check("boarding still respects the upstairs pawn's allowed area",
                        !GravshipUtility.IsOnboardGravship_NewTemp(passenger.Position, engine, passenger,
                            desperate: true, respectAllowedAreas: true));
                ABMod.Settings.experimentalGravshipDecks = false;
                c.Check("switch off refuses linked launch", !engine.CanLaunch(console).Accepted);
                ABMod.Settings.experimentalGravshipDecks = true;
                PlanetTile failed = Orbital ? OrbitTargets().First(t => t != destination) : Targets().First(t => t != destination);
                int above = UpperDecks - 1;
                int below = Tall ? 1 : 0;
                flightCheckpointMap = Orbital ? GenerateOrbit(failed, above) : Generate(failed, above, below);
                if (Orbital)
                    below = 0;
                bool departed = false;
                bool backed = false;
                SettlementProximityGoodwillUtility.CheckConfirmSettle(failed, () => departed = true, () => backed = true, engine);
                var shortBands = flightCheckpointMap.GetComponent<ABBandMap>();
                string shortage = "AB_GravshipDecksShortage".Translate(UpperDecks, 0, above, below, 1, 0);
                c.Check("short existing destination refused before launch", backed && !departed && engine.TotalFuel == beforeFuel
                    && passenger.Spawned && ladder.Spawned && shortBands.bandCount == above + below + 1
                    && shortBands.surfaceBand == below && HasMessage(shortage), new { shortage });
                if (Orbital)
                {
                    var unsupported = (MapParent)WorldObjectMaker.MakeWorldObject(c.Def<WorldObjectDef>("OrbitalItemStash"));
                    unsupported.Tile = OrbitTargets().First(tile => tile != destination);
                    Find.WorldObjects.Add(unsupported);
                    backed = departed = false;
                    SettlementProximityGoodwillUtility.CheckConfirmSettle(unsupported.Tile,
                        () => departed = true, () => backed = true, engine);
                    c.Check("unsupported orbital site refused before fuel", backed && !departed && engine.TotalFuel == beforeFuel
                        && passenger.Spawned && HasMessage("AB_GravshipDecksDestinationUnsupported".Translate()));
                    Find.WorldObjects.Remove(unsupported);

                    var support = sourceBands.Translate(origin, sourceBands.BandForLevel(1)) + testRoof;
                    var foundation = source.terrainGrid.FoundationAt(support);
                    source.terrainGrid.SetFoundation(support, TerrainDef.Named("Bridge"));
                    backed = departed = false;
                    SettlementProximityGoodwillUtility.CheckConfirmSettle(destination,
                        () => departed = true, () => backed = true, engine);
                    c.Check("light bridge under carried upper deck refused before fuel", backed && !departed
                        && engine.TotalFuel == beforeFuel && passenger.Spawned
                        && HasMessage("AB_GravshipDecksOrbitalFooting".Translate(1)));
                    source.terrainGrid.SetFoundation(support, foundation);
                }
                if (Tall)
                {
                    var capacity = AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABGravshipDeckTransfer"), "CheckCapacity");
                    c.Check("capacity compares lower and upper slots separately",
                        (string)capacity.Invoke(null, new object[] { above, below + 1, flightCheckpointMap })
                            == "AB_GravshipDecksShortage".Translate(above, below + 1, above, below, 0, 1).ToString());
                    CheckLayoutRejections(c);
                }
                if (UpperDecks > 6)
                {
                    ABMod.Settings.allowMoreFloors = false;
                    departed = backed = false;
                    SettlementProximityGoodwillUtility.CheckConfirmSettle(destination,
                        () => departed = true, () => backed = true, engine);
                    string optIn = "AB_GravshipDecksOptIn".Translate(UpperDecks, UpperDecks + 1, 7);
                    c.Check("extra floors require explicit opt-in before fuel", backed && !departed
                        && !ABMod.Settings.allowMoreFloors && Current.Game.FindMap(destination) == null
                        && engine.TotalFuel == beforeFuel && HasMessage(optIn));
                    ABMod.Settings.allowMoreFloors = true;
                    ABMod.Settings.lowerLevels = 1;
                }
                if (CheckCargo && StopAt == "flight")
                    flightCheckpointMap = Generate(Targets().First(), 0);
            }
            if (StopAt == "direct")
            {
                c.ReleaseForNativeTransition();
                roofStage = "direct source capture";
                var ship = GravshipUtility.GenerateGravship(engine);
                InTransit(c, ship, "capture");
                var target = Generate(destination, 1);
                var bands = target.GetComponent<ABBandMap>();
                var landing = AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABGravshipDeckTransfer"), "LandingProblem");
                c.Check("destination generation and placement share the tick", (bool)AccessTools.Method(typeof(ABAirSpawnGuard),
                    "DecorationWindowOpenFor").Invoke(null, new object[] { target }));
                landedRotation = ship.Rotation = Rot4.East;
                landedRoot = LandingRoot(ship, target, landedRotation, landing);
                int before = ABAirSpawnGuard.decorMoved;
                roofStage = "direct placement";
                GravshipPlacementUtility.PlaceGravshipInMap(ship, landedRoot, target, out var spawned);
                AccessTools.Method(typeof(GravshipPlacementUtility), "PostSwapMap").Invoke(null, new object[] { ship, spawned });
                Current.Game.Gravship = null;
                c.Check("same-tick ship restoration bypasses decoration redirect", ABAirSpawnGuard.decorMoved == before);
                VerifyLanded(c, "direct");

                var upperOrigin = bands.Translate(landedRoot, bands.surfaceBand + 1);
                var weapon = ThingMaker.MakeThing(ThingDef.Named("Gun_Autopistol"));
                GenSpawn.Spawn(weapon, upperOrigin + IntVec3.East, target);
                c.Check("unrelated decoration still redirects in the same tick",
                    ABAirSpawnGuard.decorMoved == before + 1 && bands.LevelOf(weapon.Position) == 0);
                weapon.Destroy();

                var floating = ThingMaker.MakeThing(ThingDefOf.Bed, ThingDefOf.Steel);
                floating.SetFaction(Faction.OfPlayer);
                var emptyUpper = bands.RectOfBand(bands.surfaceBand + 1).ContractedBy(3).Cells
                    .First(cell => GenAdj.OccupiedRect(cell, Rot4.North, floating.def.Size).Cells.All(pos =>
                        pos.GetTerrain(target) == TerrainDef.Named("AB_OpenAir")));
                int intercepted = ABAirSpawnGuard.intercepted;
                GenSpawn.Spawn(floating, emptyUpper, target, Rot4.North);
                c.Check("ordinary unsupported spawn still checks footing",
                    floating.Position != emptyUpper && ABAirSpawnGuard.intercepted == intercepted + 1);
                floating.Destroy();
                Finish(c);
                return true;
            }

            if (OrbitalDestinationDef != null)
            {
                var asteroid = (SpaceMapParent)WorldObjectMaker.MakeWorldObject(c.Def<WorldObjectDef>(OrbitalDestinationDef));
                asteroid.Tile = destination;
                asteroid.Name = "Kestrel";
                asteroid.preciousResource = c.Def<ThingDef>("MineableGold");
                Find.WorldObjects.Add(asteroid);
            }
            if (Existing)
            {
                if (Orbital)
                {
                    var existing = GenerateOrbit(destination, UpperDecks);
                    var bands = existing.GetComponent<ABBandMap>();
                    var pad = CellRect.CenteredOn(bands.RectOfBand(bands.surfaceBand).CenterCell, 2);
                    foreach (var cell in pad)
                        existing.terrainGrid.SetTerrain(cell, TerrainDefOf.Vacstone_Rough);
                }
                else
                    Generate(destination, UpperDecks);
            }
            if (CheckAbort)
                ABMod.Settings.allowMoreFloors = false;
            ABMod.Settings.upperLevels = 0;
            if (UpperDecks <= 6)
                ABMod.Settings.lowerLevels = 0;
            if (Ritual)
            {
                engine.launchInfo = null;
                pilot.skills.GetSkill(SkillDefOf.Intellectual).Level = 20;
                pilot.drafter.Drafted = false;
                passenger.drafter.Drafted = false;
                var ritual = (Precept_GravshipLaunch)pilot.Ideo.GetPrecept(DefDatabase<PreceptDef>.GetNamed("GravshipLaunch"));
                var ritualDialog = ritual.GetRitualBeginWindow(console.parent,
                    forcedForRole: new Dictionary<string, Pawn> { ["pilot"] = pilot }, selectedPawn: pilot);
                Find.WindowStack.Add(ritualDialog);
                var assignments = Traverse.Create(ritualDialog).Field("assignments").GetValue<RitualRoleAssignments>();
                if (!assignments.SpectatorsForReading.Contains(passenger))
                    assignments.TryAssignSpectate(passenger);
                c.Check("player assigns the upstairs pawn to crew", assignments.RoleForPawn(passenger) == null
                    && assignments.SpectatorsForReading.Contains(passenger));
                press = "Begin".Translate();
                phase = 20;
            }
            else
            {
                console.StartChoosingDestination_NewTemp();
                phase = 1;
            }
            return false;
        }
        if (phase == 20)
        {
            if (engine.launchInfo?.pilot != pilot)
                return false;
            if (!Find.TilePicker.Active)
            {
                var confirm = Find.WindowStack.Windows.OfType<Dialog_MessageBox>().FirstOrDefault();
                if (confirm != null)
                {
                    c.Check("departure confirmation includes the upstairs crew",
                        !confirm.text.ToString().Contains(passenger.Name.ToStringShort));
                    confirm.buttonAAction();
                    confirm.Close();
                }
                return false;
            }
            var bands = source.GetComponent<ABBandMap>();
            c.Check("ritual finished with the upstairs spectator", bands.LevelOf(passenger.Position) == 1
                && engine.launchInfo.pilot == pilot, new { engine.launchInfo.quality, engine.launchInfo.doNegativeOutcome });
            identities[pilot.thingIDNumber] = (0, pilot.Position - origin);
            identities[passengerId] = (1, passenger.Position - bands.Translate(origin, bands.surfaceBand + 1));
            pilot.drafter.Drafted = true;
            passenger.drafter.Drafted = true;
            phase = 1;
            return false;
        }
        if (phase == 1 && frame >= 20)
        {
            if (Existing)
            {
                c.ReleaseForNativeTransition();
            }
            Choose(c, destination);
            if (Existing || returning)
            {
                var warning = Find.WindowStack.Windows.OfType<Dialog_MessageBox>().FirstOrDefault(dialog =>
                    dialog.GetType() == typeof(Dialog_MessageBox) && dialog.text.ToString().Contains("ConfirmLand".Translate()));
                if (warning != null)
                {
                    c.Event("settlement-warning", new { destination = destination.ToString(), text = warning.text.ToString() });
                    warning.buttonAAction();
                    warning.Close();
                }
                var rejections = Traverse.Create(typeof(Messages)).Field("liveMessages")
                    .GetValue<List<Message>>().Select(message => message.text).ToList();
                c.Check("existing destination leaves the tile picker", !Find.TilePicker.Active, rejections);
                if (Find.TilePicker.Active)
                    throw new InvalidOperationException("The destination was rejected: " + string.Join(" | ", rejections));
                phase = 5;
            }
            else
                phase = 2;
            return false;
        }
        if (phase is 2 or 4)
        {
            var dialog = Find.WindowStack.Windows.OfType<Dialog_MessageBox>().Single(w => w.GetType().Name == "DestinationDialog");
            c.Check("destination chooser minimum", Traverse.Create(dialog).Field("above").GetValue<int>() == (SingleDeck ? 0 : UpperDecks));
            if (phase == 2)
            {
                ++promptFrames;
                if (promptFrames == 1)
                    Messages.Clear();
                if (promptFrames == 5)
                    ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(c.Output, "floor-chooser.png"));
                if (promptFrames <= 5)
                    return false;
                dialog.buttonBAction();
                dialog.Close();
                c.Check("back from chooser preserves source and fuel", Find.TilePicker.Active && engine.Spawned
                    && beforeFuel == engine.TotalFuel && Current.Game.FindMap(destination) == null);
                phase = 3;
            }
            else if (!SingleDeck && !revalidated)
            {
                ABMod.Settings.experimentalGravshipDecks = false;
                dialog.buttonAAction();
                dialog.Close();
                ABMod.Settings.experimentalGravshipDecks = true;
                c.Check("final confirmation revalidates source before departure", Find.TilePicker.Active
                    && engine.Spawned && passenger.Spawned && engine.TotalFuel == beforeFuel
                    && Current.Game.FindMap(destination) == null);
                revalidated = true;
                phase = 3;
            }
            else
            {
                if (CheckPassengers)
                {
                    if (haulOrderFrame == 0)
                    {
                        dialog.forcePause = false;
                        foreach (var (_, worker, stack, _, target) in riders)
                        {
                            worker.drafter.Drafted = false;
                            var job = HaulAIUtility.HaulToCellStorageJob(worker, stack, target, fitInStoreCell: false);
                            job.haulOpportunisticDuplicates = false;
                            job.count = stack.stackCount;
                            if (!worker.jobs.TryTakeOrderedJob(job))
                                throw new InvalidOperationException("Haul refused by " + worker);
                        }
                        haulOrderFrame = frame;
                    }
                    if (riders.Any(r => r.worker.carryTracker.CarriedThing != r.stack))
                    {
                        if (frame - haulOrderFrame > 600)
                            throw new InvalidOperationException("Haulers never picked up both stacks");
                        return false;
                    }
                }
                if (CheckCargo)
                {
                    if (haulOrderFrame == 0)
                    {
                        dialog.forcePause = false;
                        cargoHauler.drafter.Drafted = false;
                        var haul = HaulAIUtility.HaulToCellStorageJob(cargoHauler, haulStack, haulDestination, fitInStoreCell: false);
                        haul.haulOpportunisticDuplicates = false;
                        if (haul.count < haulStack.stackCount || !cargoHauler.jobs.TryTakeOrderedJob(haul))
                            throw new InvalidOperationException("The upstairs pawn refused the haul order");
                        haulOrderFrame = frame;
                    }
                    if (cargoHauler.CurJobDef != JobDefOf.HaulToCell || cargoHauler.carryTracker.CarriedThing != haulStack)
                    {
                        if (frame - haulOrderFrame > 600)
                            throw new InvalidOperationException("The upstairs pawn never picked up the haul stack");
                        return false;
                    }
                }
                if (OrdinaryCargo)
                    AddOrdinaryCargo(c, spill: true);
                c.ReleaseForNativeTransition();
                dialog.buttonAAction();
                dialog.Close();
                phase = 5;
            }
            return false;
        }
        if (phase == 3)
        {
            Choose(c, destination);
            phase = 4;
            return false;
        }
        if (phase == 5)
        {
            if (StopAt == "flight")
            {
                var flight = Find.CurrentGravship;
                if (flight?.Spawned != true)
                    return false;
                InTransit(c, flight, "flight");
                Finish(c);
                return true;
            }
            var target = Current.Game.FindMap(destination);
            var marker = Find.GravshipController.LandingAreaConfirmationInProgress
                ? Traverse.Create(Find.GravshipController).Field("landingMarker").GetValue<GravshipLandingMarker>() : null;
            if (target == null || marker == null || Find.CurrentMap != target)
                return false;

            if (CheckAbort && UpperDecks <= 6 && Find.GravshipController.landingMap == target)
            {
                var ship = marker.gravship;
                c.Check("abort control pending ship and payload", Find.CurrentGravship == ship
                    && (Payload(ship) == null) == SingleDeck && !ABMod.Settings.allowMoreFloors);
                if (!SingleDeck)
                    InTransit(c, ship, "before allowed abort");
                Messages.Clear();
                InvokeAbort();
                c.Check("allowed abort replaces the destination and destroys the marker", marker.Destroyed
                    && Find.GravshipController.landingMap == null && ship.destinationTile.Valid
                    && ship.destinationTile != destination && Find.CurrentGravship == ship
                    && !Find.GravshipController.LandingAreaConfirmationInProgress);
                if (ship.destinationTile == destination)
                    throw new InvalidOperationException("Allowed abort did not redirect the ship");
                destination = ship.destinationTile;
                return false;
            }

            if (!SingleDeck || CheckPassengers)
                InTransit(c, marker.gravship, "pending");
            var bands = target.GetComponent<ABBandMap>();
            int destinationBasements = returning ? SourceBasements : 0;
            c.Check("selected destination floors", SingleDeck ? !bands.Banded : bands.Banded
                && bands.bandCount == UpperDecks + destinationBasements + 1 && bands.surfaceBand == destinationBasements);
            float actualFuel = marker.gravship.ThingPlacements.Keys
                .Where(thing => thing.TryGetComp<CompGravshipFacility>()?.Props.providesFuel == true)
                .Sum(thing => thing.TryGetComp<CompRefuelable>()?.Fuel ?? 0f);
            c.Check("fuel spent once at launch", Math.Abs(actualFuel - expectedFuel) < 0.1f,
                new { beforeFuel, expectedFuel, actualFuel });
            if (Tall || Equipment)
                CheckLandingRotations(c, marker, target);
            if (StopAt == "pending")
            {
                Finish(c);
                return true;
            }

            var designator = Find.GravshipController.MoveDesignator();
            landedRotation = LandingRotation;
            IntVec3 selected = IntVec3.Invalid;
            if (Orbital && !returning && OrbitalDestinationDef == null && Find.GravshipController.landingMap == null)
            {
                // Odyssey reserves a landing for a new space map. Manual relocation
                // still needs solid ground, so confirm the reserved marker in place.
                Find.DesignatorManager.Deselect();
                c.Check("Odyssey reserved the landing over empty space", marker.Spawned
                    && marker.Position.GetTerrain(target) == TerrainDefOf.Space);
                marker.GravshipRotation = LandingRotation;
            }
            else
            {
                Find.DesignatorManager.Select(designator);
                if (Tall)
                    c.Check("landing designator opens on the destination surface", ABBandView.CurrentBand(target) == bands.surfaceBand);
                marker.GravshipRotation = returning ? Rot4.North : LandingRotation;
                var rect = bands.RectOfBand(bands.surfaceBand).ContractedBy(10);
                var center = returning && Tall ? returnPad : rect.CenterCell;
                var rejections = new Dictionary<string, int>();
                foreach (var cell in rect.Cells.OrderBy(cell => cell.DistanceToSquared(center)))
                {
                    AcceptanceReport report = designator.CanDesignateCell(cell);
                    if (report.Accepted && (!Return || returning || CanDepartAgain(designator, marker, target, bands, cell)))
                    {
                        selected = cell;
                        break;
                    }
                    string reason = report.Accepted ? "Fixture return exhaust clearance" : report.Reason ?? "Native designator rejected cell";
                    rejections[reason] = rejections.GetValueOrDefault(reason) + 1;
                }
                if (!selected.IsValid)
                {
                    c.Event("landing-search-rejections", new { returning, center = center.ToString(), rejections });
                    throw new InvalidOperationException("No legal native landing cell on the fixture map");
                }
                designator.DesignateSingleCell(selected);
            }
            landedRoot = marker.Position;

            if (!SingleDeck)
            {
                var upperCell = At(target, 1, testRoof);
                if (Orbital && !returning)
                {
                    var empty = upperCell.GetTerrain(target);
                    target.terrainGrid.SetTerrain(upperCell, TerrainDef.Named("AB_OrbitalLanding"));
                    c.Check("rotated landing protects orbital link footing", selected.IsValid
                        ? !designator.CanDesignateCell(selected).Accepted
                        : LandingProblem(marker, target) == "AB_GravshipDecksLandingBlocked".Translate(1).ToString());
                    target.terrainGrid.SetTerrain(upperCell, empty);
                }
                target.roofGrid.SetRoof(upperCell, RoofDefOf.RoofConstructed);
                c.Check("rotated landing rejects upper obstruction", selected.IsValid
                    ? !designator.CanDesignateCell(selected).Accepted
                    : LandingProblem(marker, target) == "AB_GravshipDecksLandingBlocked".Translate(1).ToString());
                press = "ConfirmLandGravship".Translate();
                phase = 6;
            }
            else
            {
                press = "ConfirmLandGravship".Translate();
                phase = 7;
            }
            return false;
        }
        if (phase == 6 && press == null)
        {
            c.Check("invalid confirm preserves marker and ship", Find.GravshipController.LandingAreaConfirmationInProgress
                && !engine.Spawned && Find.CurrentGravship != null);
            Current.Game.FindMap(destination).roofGrid.SetRoof(At(Current.Game.FindMap(destination), 1, testRoof), null);
            if (CheckAbort && UpperDecks > 6)
            {
                CheckRejectedAbort(c);
                phase = 12;
                return false;
            }
            press = "ConfirmLandGravship".Translate();
            phase = 7;
            return false;
        }
        if (phase == 12)
        {
            ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(c.Output, "abort-rejected.png"));
            press = "ConfirmLandGravship".Translate();
            phase = 7;
            return false;
        }
        if (phase == 7 && Current.Game.Gravship == null && engine.Spawned && engine.Map.Tile == destination)
        {
            VerifyLanded(c, "placement");
            if (Orbital && !returning)
                VerifyOrbitalCabin(c, engine.Map, "placement");
            if (CheckCargo || CheckPassengers)
            {
                Finish(c);
                return true;
            }
            Messages.Clear();
            landedTick = Find.TickManager.TicksGame;
            reached = 0;
            ABBandView.SetBand(engine.Map, engine.Map.GetComponent<ABBandMap>().surfaceBand, false);
            Find.CameraDriver.SetRootPosAndSize(landedRoot.ToVector3Shifted(), OrdinaryCargo || Equipment || LeftBehind ? 11f : 18f);
            phase = 8;
        }
        if (phase is 8 or 9 && CaptureMedia && ++clipFrame <= 90 && clipFrame % 3 == 0)
        {
            string name = "clip-" + (clipFrame / 3).ToString("D3") + ".png";
            ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(c.Output, name));
        }
        if (phase == 8)
        {
            reached++;
            if (reached == 8)
                ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(c.Output, "landed-surface.png"));
            if (!SingleDeck && reached == 16)
            {
                var bands = engine.Map.GetComponent<ABBandMap>();
                ABBandView.SetBand(engine.Map, bands.surfaceBand + 1, false);
                Find.CameraDriver.SetRootPosAndSize(bands.Translate(landedRoot, bands.surfaceBand + 1).ToVector3Shifted(), OrdinaryCargo || Equipment || LeftBehind ? 11f : 18f);
            }
            if (!SingleDeck && reached == 24)
                ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(c.Output, "landed-upper.png"));
            if (Tall && reached == 36)
            {
                var bands = engine.Map.GetComponent<ABBandMap>();
                int band = bands.BandForLevel(UpperDecks);
                ABBandView.SetBand(engine.Map, band, false);
                Find.CameraDriver.SetRootPosAndSize(bands.Translate(landedRoot, band).ToVector3Shifted(), TerraceLamp ? 9f : 18f);
            }
            if (Tall && reached == 46)
                ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(c.Output, "landed-top.png"));
            if (reached < (Tall ? 54 : 30) || Find.TickManager.TicksGame < landedTick + 20)
                return false;
            if (Orbital && !returning)
            {
                VerifyOrbitalCabin(c, engine.Map, "simulation");
                CheckOrbitalLinkRules(c, engine.Map);
                if (Return)
                {
                    engine.Map.roofGrid.SetRoof(At(engine.Map, 1, new IntVec3(2, 0, 4)), null);
                    landedTick = Find.TickManager.TicksGame;
                    Find.PlaySettings.showVacuumOverlay = true;
                    var breach = At(engine.Map, 1, new IntVec3(2, 0, 4));
                    ABBandView.SetBand(engine.Map, engine.Map.GetComponent<ABBandMap>().BandForLevel(1), false);
                    Find.CameraDriver.SetRootPosAndSize(breach.ToVector3Shifted(), 15f);
                    phase = 14;
                    return false;
                }
            }
            if (SingleDeck)
            {
                Finish(c);
                return true;
            }
            if (returning)
            {
                var map = engine.Map;
                bool reachable = map.reachability.CanReach(upperLadder.Position, ladder.Position,
                    PathEndMode.OnCell, TraverseParms.For(TraverseMode.PassDoors, Danger.Deadly));
                c.Check("original ladder remains reachable across floors after the return", reachable,
                    reachable ? null : ABWormhole.DebugDump(map));
                if (!reachable)
                    throw new InvalidOperationException("Return ladder did not enter the reachability graph");
            }
            var target = At(engine.Map, 0, new IntVec3(4, 0, 4));
            passenger.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Goto, target), JobTag.Misc);
            phase = 9;
        }
        if (phase == 14)
        {
            if (Find.TickManager.TicksGame < landedTick + 20)
                return false;
            var map = engine.Map;
            var breach = At(map, 1, new IntVec3(2, 0, 4));
            var cabin = At(map, 1, new IntVec3(1, 0, 3));
            c.Check("breached upper cabin decompresses in orbit", cabin.GetRoom(map).ExposedToSpace && cabin.GetVacuum(map) >= 0.99f);
            c.Check("unsupported tile above the breach returns to space",
                At(map, 2, new IntVec3(2, 0, 4)).GetTerrain(map) == TerrainDefOf.Space);
            ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(c.Output, "orbital-decompression.png"));
            phase = 15;
            return false;
        }
        if (phase == 15)
        {
            var map = engine.Map;
            map.roofGrid.SetRoof(At(map, 1, new IntVec3(2, 0, 4)), RoofDefOf.RoofConstructed);
            var cabin = At(map, 1, new IntVec3(1, 0, 3));
            c.Check("repaired hull is sealed and still evacuated", !cabin.GetRoom(map).ExposedToSpace && cabin.GetVacuum(map) >= 0.99f);
            c.Check("repair restores the roof surface above the breach",
                At(map, 2, new IntVec3(2, 0, 4)).GetTerrain(map) == ABDefOf.AB_RoofSurface);
            Find.PlaySettings.showVacuumOverlay = false;
            passenger.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Goto, At(map, 0, new IntVec3(4, 0, 4))), JobTag.Misc);
            phase = 9;
        }
        if (phase == 9 && Orbital && !returning && CaptureMedia)
            CaptureOrbitalTraversal(c);
        if (phase == 9 && engine.Map.GetComponent<ABBandMap>().LevelOf(passenger.Position) == 0)
        {
            if (Orbital && Return && !returning && passenger.Position != At(engine.Map, 0, new IntVec3(4, 0, 4)))
                return false;
            c.Check("same passenger traversed restored ladder", passenger.Map == engine.Map && passenger.thingIDNumber == passengerId);
            if (Return && !returning)
            {
                var upperSeat = At(engine.Map, UpperDecks, identities[passengerId].local);
                stairOrderTick = Find.TickManager.TicksGame;
                var ordered = passenger.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Goto, upperSeat), JobTag.Misc);
                if (Orbital)
                    c.Check("same passenger accepts the staircase return order", ordered,
                        new { position = passenger.Position.ToString(), seat = upperSeat.ToString(),
                            resistance = passenger.GetStatValue(StatDefOf.VacuumResistance) });
                phase = 11;
                return false;
            }
            ABBandView.SetBand(engine.Map, engine.Map.GetComponent<ABBandMap>().surfaceBand, false);
            Find.CameraDriver.SetRootPosAndSize(landedRoot.ToVector3Shifted(), 18f);
            phase = 10;
        }
        if (phase == 11)
        {
            if (passenger.Position != At(engine.Map, UpperDecks, identities[passengerId].local))
            {
                if (Orbital && Find.TickManager.TicksGame >= stairOrderTick + 1800)
                {
                    c.Event("orbital-stair-order-stalled", new
                    {
                        position = passenger.Position.ToString(), job = passenger.CurJob?.ToString(),
                        drafted = passenger.Drafted, dead = passenger.Dead, downed = passenger.Downed,
                        route = ABWormhole.DebugDump(engine.Map)
                    });
                    throw new InvalidOperationException("Upstairs return order exceeded its tick bound");
                }
                return false;
            }
            if (Orbital)
            {
                orbitSource = engine.Map;
                c.Check("orbital departure starts with derived footing",
                    At(orbitSource, 1, otherCell).GetTerrain(orbitSource) == ABDefOf.AB_RoofSurface);
            }
            returning = true;
            destination = sourceTile;
            engine.cooldownCompleteTick = -1;
            engine.launchInfo = new LaunchInfo { pilot = pilot, quality = 1 };
            beforeFuel = engine.TotalFuel;
            var ready = engine.CanLaunch(console);
            c.Check("returned passenger upstairs and ship ready again", ready.Accepted,
                new { ready.Reason, fuel = engine.TotalFuel, engine.MaxLaunchDistance });
            if (!ready.Accepted)
                throw new InvalidOperationException(ready.Reason);
            console.StartChoosingDestination_NewTemp();
            phase = 1;
            return false;
        }
        if (phase == 10)
        {
            if (CaptureMedia && ++clipFrame <= 90)
            {
                if (clipFrame % 3 == 0)
                    ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(c.Output, "clip-" + (clipFrame / 3).ToString("D3") + ".png"));
                return false;
            }
            Finish(c);
            return true;
        }
        return false;
    }

    public override void Assert(Context c)
    {
        if (StopAt is "flight" or "pending")
            InTransit(c, Find.CurrentGravship, StopAt);
        else
            VerifyLanded(c, "simulation", moved: StopAt != "direct" && !MeasurePerformance && !CheckCargo);
    }

    private bool reloaded;

    public override void AfterReload(Context c)
    {
        reloaded = true;
        if (StopAt is "flight" or "pending")
        {
            var ship = Find.CurrentGravship;
            InTransit(c, ship, "reload " + StopAt);
            c.Check("reload keeps destination", ship.destinationTile == destination);
            if (StopAt == "flight")
                GravshipUtility.ArriveNewMap(ship);
            PlaceReloadedShip(c, ship);
        }
        else
        {
            VerifyLanded(c, "reload", moved: StopAt != "direct" && !MeasurePerformance && !CheckCargo);
            if (Orbital && !returning)
                VerifyOrbitalCabin(c, Current.Game.FindMap(destination), "reload");
        }
    }

    private void VerifyOrbitalCabin(Context c, Map map, string stage)
    {
        var cabin = At(map, 1, new IntVec3(1, 0, 3));
        var open = At(map, 1, new IntVec3(-2, 0, 4));
        var sealedRoom = cabin.GetRoom(map);
        c.Check(stage + " Odyssey orbital map", map.Tile.LayerDef == PlanetLayerDefOf.Orbit && map.Biome.inVacuum);
        c.Check(stage + " sealed upper cabin keeps pressure", sealedRoom != null && !sealedRoom.ExposedToSpace
            && sealedRoom.Vacuum < 0.05f, new { exposed = sealedRoom?.ExposedToSpace, vacuum = sealedRoom?.Vacuum });
        c.Check(stage + " uncovered upper deck exposed to vacuum", open.GetRoom(map)?.Vacuum >= 0.99f);
        c.Check(stage + " upper deck retains derived footing", map.terrainGrid.BaseTerrainAt(open).defName == "AB_RoofSurface");
        c.Check(stage + " surface substructure retained", map.terrainGrid.FoundationAt(landedRoot)?.IsSubstructure == true);
    }

    private void CaptureOrbitalTraversal(Context c)
    {
        var map = engine.Map;
        var bands = map.GetComponent<ABBandMap>();
        int band = bands.BandOf(passenger.Position);
        int tick = Find.TickManager.TicksGame;
        if (band != traversalBand)
        {
            traversalBand = band;
            ABBandView.SetBand(map, band, false);
            Find.CameraDriver.SetRootPosAndSize(bands.Translate(landedRoot, band).ToVector3Shifted(), 18f);
            nextTraversalCapture = tick + 1;
        }
        if (tick >= nextTraversalCapture)
        {
            nextTraversalCapture = tick + 24;
            ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(c.Output, $"traversal-{++traversalFrame:D3}.png"));
        }
    }

    private void CheckOrbitalLinkRules(Context c, Map map)
    {
        var up = ThingDef.Named("AB2_LadderUp");
        var cell = At(map, 0, new IntVec3(4, 0, 4));
        var denied = ABLinkLanding.Check(map, up, cell, Rot4.North, true, null, Faction.OfPlayer);
        c.Check("new orbital links still reject bare substructure", denied.Reason == LandingBlock.NeedsPlatform);

        var bands = map.GetComponent<ABBandMap>();
        var rect = bands.RectOfBand(bands.surfaceBand).ContractedBy(4);
        var site = rect.Cells.First(cell => cell.GetTerrain(map) == TerrainDefOf.Space && !cell.Roofed(map)
            && cell.GetThingList(map).Count == 0
            && bands.Translate(cell, bands.BandForLevel(1)).GetTerrain(map) == TerrainDefOf.Space);
        var far = bands.Translate(site, bands.BandForLevel(1));
        map.terrainGrid.SetTerrain(site, TerrainDefOf.Vacstone_Rough);
        var stair = (Building_ABStairs2)ThingMaker.MakeThing(up, ThingDefOf.Steel);
        stair.SetFaction(Faction.OfPlayer);
        GenSpawn.Spawn(stair, site, map, Rot4.North);
        var other = stair.Counterparts.Single();
        c.Check("ordinary orbital link creates temporary footing", other.Position == far
            && far.GetTerrain(map) == ABDefOf.AB_OrbitalLanding && !site.Roofed(map));
        stair.Destroy();
        c.Check("ordinary orbital link removes its vacant footing", other.Destroyed && far.GetTerrain(map) == TerrainDefOf.Space);
        map.terrainGrid.SetTerrain(site, TerrainDefOf.Space);
    }

    private void PlaceReloadedShip(Context c, Gravship ship)
    {
        var target = Current.Game.FindMap(destination);
        var bands = target.GetComponent<ABBandMap>();
        var marker = Traverse.Create(Find.GravshipController).Field("landingMarker").GetValue<GravshipLandingMarker>();
        c.Check("reload reaches the intended pending landing", marker?.gravship == ship && bands.bandCount == UpperDecks + 1);
        // Exercise native placement synchronously after the framework's final reload.
        var landing = AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABGravshipDeckTransfer"), "LandingProblem");
        landedRotation = ship.Rotation = LandingRotation;
        landedRoot = LandingRoot(ship, target, landedRotation, landing);
        c.Event("fixture-landing-root", new { root = landedRoot.ToString(), rotation = landedRotation.AsInt });
        if (marker?.Spawned == true)
            marker.Destroy();
        Traverse.Create(Find.GravshipController).Field("landingMarker").SetValue(null);
        var placedEngine = AccessTools.Method(typeof(WorldComponent_GravshipController), "PlaceGravship")
            .Invoke(Find.GravshipController, new object[] { ship, landedRoot, target });
        c.Check("controller returned the launching engine", placedEngine == ship.Engine);
        Current.Game.Gravship = null;
        VerifyLanded(c, "landing after " + StopAt + " reload");
        if (CheckPackedBench)
        {
            var packed = target.listerThings.AllThings.OfType<MinifiedThing>()
                .Single(thing => thing.thingIDNumber == packedBenchId);
            var bench = packed.InnerThing;
            var worker = target.mapPawns.FreeColonistsSpawned.Single(pawn => pawn.thingIDNumber == passengerId);
            var blueprint = GenConstruct.PlaceBlueprintForInstall(packed, packed.Position, target, landedRotation, Faction.OfPlayer);
            bool installed = blueprint.TryReplaceWithSolidThing(worker, out var placed, out _);
            c.Check("vanilla installation places the original bench from the reloaded package",
                installed && packed.Destroyed && placed == bench && bench.thingIDNumber == workbenchId && bench.Map == target);
            VerifyLandedCargo(c, "reinstalled bench", target);
            VerifyAssignments(c, "reinstalled bench", target, landed: true);
        }
        if (Orbital)
            VerifyOrbitalCabin(c, target, "landing after " + StopAt + " reload");
    }

    private static bool HasMessage(string text) => Traverse.Create(typeof(Messages)).Field("liveMessages")
        .GetValue<List<Message>>().Any(message => message.text == text);

    private static void InvokeAbort() =>
        AccessTools.Method(typeof(WorldComponent_GravshipController), "AbortLanding").Invoke(Find.GravshipController, null);

    private void CheckRejectedAbort(Context c)
    {
        var controller = Find.GravshipController;
        var markerField = Traverse.Create(controller).Field("landingMarker");
        var marker = markerField.GetValue<GravshipLandingMarker>();
        var ship = marker.gravship;
        var payload = Payload(ship);
        var map = Current.Game.FindMap(destination);
        var position = marker.Position;
        var rotation = marker.GravshipRotation;
        bool negativeOutcome = ship.Engine.launchInfo.doNegativeOutcome;
        int mapCount = Find.Maps.Count;
        c.Check("abort starts with a placed marker on an existing tall map", marker.Spawned
            && marker.Map == map && controller.landingMap == map && Find.CurrentGravship == ship
            && payload != null && !ABMod.Settings.allowMoreFloors);

        Messages.Clear();
        InvokeAbort();

        string optIn = "AB_GravshipDecksOptIn".Translate(UpperDecks, UpperDecks + 1, 7);
        c.Check("abort explains the new map opt-in requirement", HasMessage(optIn), optIn);
        bool preserved = markerField.GetValue<GravshipLandingMarker>() == marker && marker.Spawned
            && marker.Map == map && marker.Position == position && marker.GravshipRotation == rotation
            && controller.landingMap == map && Find.CurrentGravship == ship && ship.destinationTile == destination
            && ReferenceEquals(Payload(ship), payload) && ship.Engine.launchInfo.doNegativeOutcome == negativeOutcome
            && Find.Maps.Count == mapCount;
        c.Check("rejected abort preserves the pending landing", preserved);
        if (!preserved)
            throw new InvalidOperationException("Rejected abort changed the pending landing");
        InTransit(c, ship, "after rejected abort");
    }

    private void CheckLayoutRejections(Context c)
    {
        var bands = source.GetComponent<ABBandMap>();
        var top = bands.Translate(origin, bands.BandForLevel(UpperDecks));
        var shipEndId = stairIdentities.Last().upper;
        var end = source.listerThings.AllThings.OfType<Building_ABStairs2>().Single(link => link.thingIDNumber == shipEndId);
        var lower = end.Counterparts.Single();
        var shaft = (Building_ABStairs2)ThingMaker.MakeThing(ThingDef.Named("AB2_LadderUp"), ThingDefOf.Steel);
        shaft.SetFaction(Faction.OfPlayer);
        GenSpawn.Spawn(shaft, origin + new IntVec3(15, 0, -4), source);
        var foreign = shaft.Counterparts.Single();
        var links = Traverse.Create(lower).Field("counterparts").GetValue<List<Building_ABStairs2>>();
        links[0] = foreign;
        var offship = engine.CanLaunch(console);
        c.Check("refuses a link leaving the upper ship boundary", !offship.Accepted
            && offship.Reason == "AB_GravshipDecksExternalLink".Translate(lower.LabelCap).ToString());
        links[0] = end;
        shaft.Destroy();

        var isolatedBelow = bands.Translate(top + new IntVec3(6, 0, -2), bands.BandForLevel(1));
        var support = ThingMaker.MakeThing(ThingDef.Named("Column"), ThingDefOf.Steel);
        support.SetFaction(Faction.OfPlayer);
        GenSpawn.Spawn(support, isolatedBelow, source);
        source.roofGrid.SetRoof(isolatedBelow, RoofDefOf.RoofConstructed);
        var isolated = ThingMaker.MakeThing(ThingDef.Named("Gun_Autopistol"));
        GenSpawn.Spawn(isolated, bands.Translate(isolatedBelow, bands.BandForLevel(2)), source);
        var disconnected = engine.CanLaunch(console);
        c.Check("refuses disconnected construction above a carried deck", !disconnected.Accepted
            && disconnected.Reason == "AB_GravshipDecksDisconnected".Translate(2).ToString());
        isolated.Destroy();
        source.roofGrid.SetRoof(isolatedBelow, null);
        support.Destroy();

        if (SourceBasements > 0)
        {
            var below = (Building_ABStairs2)ThingMaker.MakeThing(ThingDef.Named("AB2_LadderDown"), ThingDefOf.Steel);
            below.SetFaction(Faction.OfPlayer);
            GenSpawn.Spawn(below, origin + new IntVec3(-4, 0, 4), source);
            c.Check("refuses a basement link with no lower landing rule", below.Counterparts.Count == 1
                && engine.CanLaunch(console).Reason == "AB_GravshipDecksBelowSurface".Translate().ToString());
            below.Destroy();
        }
        c.Check("layout valid again after non-destructive refusal", engine.CanLaunch(console).Accepted);
    }

    private static IntVec3 LandingRoot(Gravship ship, Map target, Rot4 rotation, System.Reflection.MethodInfo landing)
    {
        var surface = target.GetComponent<ABBandMap>().RectOfBand(target.GetComponent<ABBandMap>().surfaceBand);
        var roots = surface.ContractedBy(12).Cells.OrderBy(cell => cell.DistanceToSquared(surface.CenterCell));
        IntVec3 fallback = IntVec3.Invalid;
        var rejections = new Dictionary<string, int>();
        foreach (var root in roots)
        {
            if (landing.Invoke(null, new object[] { ship, target, root, rotation }) is string reason)
            {
                rejections[reason] = rejections.GetValueOrDefault(reason) + 1;
                continue;
            }
            if (!fallback.IsValid)
                fallback = root;
            if (ship.Foundations.Keys.All(local => (root + local).GetThingList(target).Count == 0 && !(root + local).Roofed(target)))
                return root;
        }
        if (fallback.IsValid)
            return fallback;
        var bands = target.GetComponent<ABBandMap>();
        var samples = Enumerable.Range(0, bands.bandCount).Select(band =>
            string.Join(", ", bands.RectOfBand(band).Cells.GroupBy(cell =>
                target.terrainGrid.TopTerrainAt(cell).defName + "/" + target.terrainGrid.UnderTerrainAt(cell)?.defName
                + "/" + target.terrainGrid.FoundationAt(cell)?.defName)
                .OrderByDescending(group => group.Count()).Take(6).Select(group => $"{group.Key}={group.Count()}")));
        throw new InvalidOperationException($"No suitable landing root on {target.Parent.def.defName} ({target.Biome.defName}, "
            + $"{target.Size}, {bands.bandCount} floors): {string.Join(", ", rejections)}. " + string.Join(" | ", samples));
    }

    private static string LandingProblem(GravshipLandingMarker marker, Map map)
    {
        var transfer = AccessTools.TypeByName("AsAboveSoBelow.ABGravshipDeckTransfer");
        return (string)AccessTools.Method(transfer, "LandingProblem").Invoke(null,
            new object[] { marker.gravship, map, marker.Position, marker.GravshipRotation });
    }

    private void CheckLandingRotations(Context c, GravshipLandingMarker marker, Map target)
    {
        var ship = marker.gravship;
        Rot4 prior = ship.Rotation;
        var bands = target.GetComponent<ABBandMap>();
        var landing = AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABGravshipDeckTransfer"), "LandingProblem");
        foreach (var rotation in new[] { Rot4.North, Rot4.East, Rot4.South, Rot4.West })
        {
            ship.Rotation = rotation;
            var root = LandingRoot(ship, target, rotation, landing);
            var local = Equipment ? identities[edgeId].local : new IntVec3(-4, 0, -2);
            if (returning)
                local = PrefabUtility.GetAdjustedLocalPosition(local, Rot4.East);
            int blockedLevel = Math.Max(1, UpperDecks / 2);
            var cell = bands.Translate(root, bands.BandForLevel(blockedLevel))
                + PrefabUtility.GetAdjustedLocalPosition(local, rotation);
            target.roofGrid.SetRoof(cell, RoofDefOf.RoofConstructed);
            string blocked = (string)landing.Invoke(null, new object[] { ship, target, root, rotation });
            target.roofGrid.SetRoof(cell, null);
            c.Check("intermediate obstruction refused at rotation " + rotation.AsInt,
                blocked == "AB_GravshipDecksLandingBlocked".Translate(blockedLevel).ToString(),
                new { cell = cell.ToString(), blocked });
            c.Check("same rotated landing legal once clear " + rotation.AsInt,
                landing.Invoke(null, new object[] { ship, target, root, rotation }) == null);
        }
        ship.Rotation = prior;
    }

    public override void Teardown(Context c)
    {
        press = null;
        hooks.UnpatchAll(hooks.Id);
        billUpdates.Clear();
        roofHooks.UnpatchAll(roofHooks.Id);
        roofContext = null;
        cargoScenario = null;
    }
}

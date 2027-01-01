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
using Verse.AI.Group;
using Verse.AI;

// RWTF 1.7, rendered native frames, foundation-0. Start at the pilot console
// after the ritual. Exercise the picker callbacks and let Odyssey fly and land.
// Set TO to ground (default), basic, asteroid, station, or open. The station
// case uses the actual opportunity quest, which can prevent auto-settlement.
public sealed class GravshipTravelSave : GravshipFloors
{
    public override string Id => "floors.gravship.travel";
    protected override bool SaveInFlight => true;
}

public sealed class GravshipLanding : GravshipFloors
{
    public override string Id => "floors.gravship.landing";
    protected override bool LandDecks => true;
}

public sealed class GravshipSurface : GravshipFloors
{
    public override string Id => "floors.gravship.surface";
    protected override bool SurfaceOnly => true;
}

public sealed class GravshipStairs : GravshipFloors
{
    public override string Id => "floors.gravship.stairs";
    protected override bool ShipStairs => true;
}

public class GravshipFloors : Rwtf.Scenario
{
    public override string Id => "floors.gravship";
    protected virtual bool SaveInFlight => false;
    protected virtual bool LandDecks => false;
    private bool existing;
    protected virtual bool SurfaceOnly => false;
    private CompPilotConsole console;
    private Building_GravEngine engine;
    private float fuel;
    private int pilotId;
    private int engineId;
    private bool landing;
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string ProgressionMode => "native-frames-v1";
    public override FixtureProvider Fixture => new HomeFixture(this);
    public override KnownGameError[] KnownGameErrors => Unanchored(Flag) ? new KnownGameError[0] : Issue273.Rules;
    protected virtual bool ShipStairs => false;
    private bool pairedStairs, basementStairs;
    private bool BlockedStairs => ShipStairs && !basementStairs;
    private int stairId, oldEndId, newEndId;

    private string target;
    private bool renderOrbit;
    private bool renderDebris;
    private int orbitRenderFrame, orbitReachRebuilds, orbitTerrainUpdates;
    private float orbitOpenEdgeLight, orbitCoveredEdgeLight;
    private bool Layers => !SaveInFlight && !SurfaceOnly && !LandDecks && target is ("asteroid" or "basic");
    private bool OrbitWithoutBasement => target is "open" or "station";
    private int DestinationBelow => OrbitWithoutBasement ? 0 : InitialBelow;
    private int InitialAbove => construction && target == "station" ? 4
        : ShipStairs || transport || construction || (OrbitWithoutBasement && !SurfaceOnly) ? 2 : Layers ? 3 : 1;
    private int InitialBelow => !construction && Layers && target == "asteroid" ? 2 : 1;
    private readonly Dictionary<int, int> counts = new();
    private readonly HashSet<IntVec3> mined = new();
    private int questId;
    private int clearedThreats;
    private int siteId;
    private PlanetTile destination;
    private Map home;
    private int frame;
    private static string press;
    private readonly Harmony buttons = new("aasb.tests.gravship");

    // Simulate a single enabled button press. All handlers, including validation,
    // marker cleanup and the two long events, run on the normal GUI path.
    private static void Press(string label, bool active, ref bool __result)
    {
        if (press != null && active && label == press && Event.current.type == EventType.Repaint)
        {
            press = null;
            __result = true;
        }
    }

    public override void Teardown(Context c)
    {
        if (debrisProbe != null) debrisProbe.disabled = false;
        if (debrisStrayLogging is bool previousLogging) ABStackedWaylith.LogStrayNames = previousLogging;
        passengers = null;
        outpost = null;
        press = null;
        hover = null;
        buttons.UnpatchAll(buttons.Id);
    }

    private static void Configure(Context c) => c.ConfigureEnvironment(new EnvironmentPolicy
    {
        Weather = "Clear", OutdoorC = 21, Storyteller = false, RandomDiseases = false,
        RandomMentalStates = false, SuppressWildlife = true
    });

    private sealed class HomeFixture(GravshipFloors scenario) : FixtureProvider
    {
        private bool banded => scenario.ShipStairs || scenario.transport;
        public override FixtureContract Contract => new()
        {
            Id = "foundation-0", Intent = "generated desert functional fixture", HorizonTicks = 10000,
            Capabilities = new[] { "generated-map", "named-subjects", "environment", "save-reload" },
            Interventions = new[] { "storyteller-disabled", "random-diseases-disabled", "random-mental-states-disabled",
                "fixed-weather-temperature", "setup-pawn-world-retirement", "ambient-wildlife-disabled" },
            Invariants = new Dictionary<string, double> { { "population", 0 }, { "mapSize", 100 }, { "outdoorC", 21 } }
        };

        public override void Setup(Context c)
        {
            ABMod.Settings.upperLevels = ABMod.Settings.lowerLevels = 0;
            scenario.transport = scenario.LandDecks || scenario.SaveInFlight && c.Parameter("rotation", "") != "";
            if (banded)
            {
                scenario.basementStairs = scenario.ShipStairs && c.Parameter("basementStairs", "false") == "true";
                if (scenario.basementStairs) ABMod.Settings.lowerLevels = 1;
                else ABMod.Settings.upperLevels = 1;
                PlanetTile tile = Enumerable.Range(0, Find.WorldGrid.TilesCount).Select(i => new PlanetTile(i))
                    .First(t => t.Tile.PrimaryBiome == BiomeDefOf.Desert && t.Tile.hilliness == Hilliness.Flat
                        && !Find.WorldObjects.AnyMapParentAt(t));
                var parent = SettleUtility.AddNewHome(tile, Faction.OfPlayer);
                Current.Game.CurrentMap = GetOrGenerateMapUtility.GetOrGenerateMap(tile, new IntVec3(100, 1, 100), parent.def);
                c.Rebind(false);
            }
            else
                new MapRecipe { Seed = 43210, Size = 100, Biome = "Desert", Weather = "Clear", Temperature = 21 }.Generate(c);
            // A retained bootstrap map becomes CurrentMap on abandonment.
            if (banded || scenario.SurfaceOnly && c.Parameter("flightView", "") != "")
                foreach (var placeholder in Find.Maps.Where(map => map != c.Map).ToList())
                    Current.Game.DeinitAndRemoveMap(placeholder, false);
            Configure(c);
            foreach (var pawn in c.Map.mapPawns.AllPawnsSpawned.ToList())
            {
                pawn.GetLord()?.Notify_PawnLost(pawn, PawnLostCondition.ExitedMap);
                pawn.ownership?.UnclaimAll();
                pawn.jobs?.StopAll();
                pawn.DeSpawn();
                Find.WorldPawns.PassToWorld(pawn, PawnDiscardDecideMode.KeepForever);
            }
            // World and map generation can leave relations to pawns vanilla rejected and never saves.
            c.RemoveRejectedPawnRelations();
        }

        public override void Validate(Context c, string stage)
        {
            var bands = c.Map.GetComponent<ABBandMap>();
            bool pass = c.Map.Size.x == 100 && c.Map.Biome.defName == "Desert"
                && (banded ? bands.bandCount == 2 && bands.surfaceBand == (scenario.basementStairs ? 1 : 0) && bands.bandHeight == 100
                    : !bands.Banded && c.Map.Size.z == 100)
                && c.Map.mapPawns.AllPawnsSpawned.Count == 0
                && Math.Abs(c.Map.mapTemperature.OutdoorTemp - 21) < .01;
            if (scenario.abandon && c.Map.Tile == scenario.destination)
            {
                // Odyssey sizes open space to this ship. Ground uses the configured settlement size.
                int expectedWidth = scenario.target == "open" ? 100 : outpost != null ? 200 : 150;
                pass = c.Map.Size.x == expectedWidth && bands.Banded == scenario.LandDecks
                    && !Find.Maps.Contains(scenario.home)
                    && c.Map.mapPawns.FreeColonistsSpawned.Select(p => p.thingIDNumber).ToHashSet().SetEquals(
                        passengers?.Colonists ?? (scenario.LandDecks ? scenario.crew : new[] { scenario.pilotId }))
                    && Math.Abs(c.Map.mapTemperature.OutdoorTemp - 21) < .01;
            }
            c.Check("colony " + stage, pass);
            c.Event("fixture-validation", new { stage, supported = true, passed = pass, invariants = Contract.Invariants });
        }
    }

    public override void Setup(Context c)
    {
        buttons.Patch(AccessTools.Method(typeof(Widgets), "ButtonText", new[] { typeof(Rect), typeof(string),
            typeof(bool), typeof(bool), typeof(bool), typeof(TextAnchor?) }),
            postfix: new HarmonyMethod(typeof(GravshipFloors), nameof(Press)));
        home = c.Map;
        Prefs.MaxNumberOfPlayerSettlements = 5;
        flightView = c.Parameter("flightView", "");
        Prefs.GravshipCutscenes = FilmFlight;
        if (FilmFlight && LandDecks)
            buttons.Patch(AccessTools.Method(typeof(GravshipCapturer), nameof(GravshipCapturer.Update)),
                prefix: new HarmonyMethod(typeof(GravshipFloors), nameof(RecordDeck)) { priority = Priority.First });
        Find.World.info.initialMapSize = new IntVec3(150, 1, 150);
        construction = c.Parameter("LINK", "") != "";
        target = c.Parameter("TO", "ground");
        renderOrbit = LandDecks && target == "open" && c.Parameter("renderOrbit", "false") == "true";
        renderDebris = target == "station" && c.Parameter("renderDebris", "false") == "true";
        occupied = construction && target == "station" && c.Parameter("OCCUPIED", "") == "true";
        environment = construction && !occupied && target == "station" && c.Parameter("ENV", "") == "true";
        if (environment)
        {
            buttons.Patch(AccessTools.Method(typeof(UI), nameof(UI.MouseCell)),
                postfix: new HarmonyMethod(typeof(GravshipFloors), nameof(HoverCell)));
            buttons.Patch(AccessTools.Method(typeof(GlobalControls), "TemperatureString"),
                postfix: new HarmonyMethod(typeof(GravshipFloors), nameof(ObserveTemperature)));
        }
        ABMod.Settings.upperLevels = InitialAbove;
        ABMod.Settings.lowerLevels = InitialBelow;
        ABMod.Settings.allowMoreFloors = false;
        c.Check("new settings ask for floors", ABMod.Settings.askFloors);
        ask = c.Parameter("ask", "true") == "true";

        IntVec3 center = ShipStairs || transport ? home.GetComponent<ABBandMap>().RectOfBand(basementStairs ? 1 : 0).CenterCell : home.Center;
        foreach (var cell in CellRect.CenteredOn(center, 15).Cells)
        {
            foreach (var thing in cell.GetThingList(home).ToList())
                if (thing.def.destroyable)
                    thing.Destroy();
                else
                    thing.DeSpawn(); // a geyser
            home.roofGrid.SetRoof(cell, null);
            home.terrainGrid.SetTerrain(cell, TerrainDefOf.Sand);
            home.fogGrid.Unfog(cell);
        }
        foreach (var cell in CellRect.CenteredOn(center, 6).Cells)
        {
            home.terrainGrid.SetFoundation(cell, TerrainDefOf.Substructure);
            home.terrainGrid.SetTerrain(cell, TerrainDefOf.MetalTile);
        }

        Thing Spawn(string def, int x, int z)
        {
            var thing = GenSpawn.Spawn(c.Def<ThingDef>(def), center + new IntVec3(x, 0, z), home);
            thing.SetFaction(Faction.OfPlayer);
            return thing;
        }

        capacity = SurfaceOnly && c.Parameter("capacity", "false") == "true";
        abandon = Unanchored(name => c.Parameter(name, "false") == "true");
        thick = capacity && c.Parameter("thick", "false") == "true";
        journey = LandDecks && c.Parameter("journey", "false") == "true";
        if (!abandon) Spawn("GravAnchor", capacity ? 15 : 10, 0);
        engine = (Building_GravEngine)Spawn("GravEngine", 0, 0);
        engineId = engine.thingIDNumber;
        propulsion = journey || LandDecks && c.Parameter("propulsion", "false") == "true";
        if (!propulsion)
        {
            console = Spawn("PilotConsole", 0, 4).TryGetComp<CompPilotConsole>();
            foreach (int x in new[] { -4, 4 })
                Spawn("LargeChemfuelTank", x, 0).TryGetComp<CompRefuelable>().Refuel(750);
            for (int x = -6; x <= 4; x += 2)
                Spawn("LargeThruster", x, -6);
        }
        engine.ForceSubstructureDirty();
        destination = NearbySettlement(home);
    }

    private PlanetTile NearbySettlement(Map origin) =>
        Enumerable.Range(0, Find.WorldGrid.TilesCount).Select(i => new PlanetTile(i))
            .OrderBy(t => (Find.WorldGrid.GetTileCenter(t) - Find.WorldGrid.GetTileCenter(origin.Tile)).sqrMagnitude)
            .Where(t => t != origin.Tile && t != home.Tile && !Find.WorldObjects.AnyWorldObjectAt(t)
                && t.Tile.hilliness == Hilliness.Flat && TileFinder.IsValidTileForNewSettlement(t, forGravship: true))
            .Skip(FilmFlight ? 100 : 0).First();

    // Parameter "ask=false" makes the trip without floor prompts. The game's default floors then differ from the
    // starting choice in the settings, which must not be used.
    private bool ask = true;
    private bool Direct => existing || !ask;
    private static Traverse<(int above, int below)> GameFloors =>
        Traverse.Create(Current.Game.GetComponent<ABGameComp>()).Property<(int above, int below)>("Floors");

    // Probe the confirmation boundary without committing any of these trips.
    private void CheckSelector(Context c, PlanetTile tile, string name, bool expected)
    {
        bool called = false, warned = false;
        SettlementProximityGoodwillUtility.CheckConfirmSettle(tile, () => called = true, () => { }, engine);
        for (int i = 0; i < 2 && !called; i++)
        {
            var warning = Find.WindowStack.Windows.OfType<Dialog_MessageBox>().LastOrDefault();
            if (warning == null || warning.GetType().Name == "DestinationDialog") break;
            warned = true;
            warning.buttonBAction();
            warning.Close();
        }
        var selector = Find.WindowStack.Windows.OfType<Dialog_MessageBox>().SingleOrDefault(w => w.GetType().Name == "DestinationDialog");
        c.Check(name + " selector", selector != null == expected && called == (!expected && !warned) && Choice(engine) == null
            && (!expected || Traverse.Create(selector).Field("minimum").GetValue<int>() == (transport ? 1 : 0)));
        selector?.Close();
    }

    private void Destinations(Context c)
    {
        CheckSelector(c, home.Tile, "existing map", false);
        var stash = (MapParent)WorldObjectMaker.MakeWorldObject(c.Def<WorldObjectDef>("OrbitalItemStash"));
        stash.Tile = EmptyOrbitTile();
        Find.WorldObjects.Add(stash);
        try
        {
            CheckSelector(c, stash.Tile, "orbital item stash", true);
        }
        finally
        {
            Find.WorldObjects.Remove(stash);
        }
        foreach (var parent in new MapParent[]
        {
            (Camp)WorldObjectMaker.MakeWorldObject(WorldObjectDefOf.Camp),
            SiteMaker.MakeSite(c.Def<SitePartDef>("ItemStash"), destination, Faction.OfAncients, threatPoints: 150)
        })
        {
            parent.Tile = destination;
            Find.WorldObjects.Add(parent);
            try
            {
                CheckSelector(c, destination, parent.def.defName, true);
            }
            finally
            {
                Find.WorldObjects.Remove(parent);
            }
        }
    }

    private PlanetTile EmptyOrbitTile()
    {
        var orbit = Find.WorldGrid.Orbit;
        // The tile directly overhead arrives in one tick, during reload.
        var launchTile = orbit.GetClosestTile_NewTemp(home.Tile);
        return Enumerable.Range(0, orbit.TilesCount).Select(i => new PlanetTile(i, orbit))
            .Where(t => (!SaveInFlight || t != launchTile) && !Find.WorldObjects.AnyWorldObjectAt(t))
            .OrderBy(t => (Find.WorldGrid.GetTileCenter(t) - Find.WorldGrid.GetTileCenter(home.Tile)).sqrMagnitude)
            .First();
    }

    private void PrepareTarget(Context c)
    {
        if (target == "ground")
        {
            if (c.Parameter("outpost", "false") != "true") return;
            outpost = SiteMaker.MakeSite(c.Def<SitePartDef>("Outpost"), destination,
                Find.FactionManager.RandomEnemyFaction(allowNonHumanlike: false), threatPoints: 300);
            Find.WorldObjects.Add(outpost);
            siteId = outpost.ID;
            buttons.Patch(AccessTools.Method(typeof(GenStep_Fog), nameof(GenStep_Fog.Generate)),
                prefix: new HarmonyMethod(typeof(GravshipFloors), nameof(SeedPocket)));
            return;
        }
        if (target == "station")
        {
            var slate = new RimWorld.QuestGen.Slate();
            slate.Set("map", home);
            slate.Set("points", 150f);
            var quest = QuestUtility.GenerateQuestAndMakeAvailable(c.Def<QuestScriptDef>("OpportunitySite_AbandonedPlatform"), slate);
            var site = quest.PartsListForReading.OfType<QuestPart_SpawnWorldObject>().Select(p => p.worldObject).OfType<Site>().Single();
            c.Check("active platform quest", site.Spawned && quest.State == QuestState.Ongoing && !site.CanBeSettled);
            questId = quest.id;
            siteId = site.ID;
            destination = site.Tile;
            return;
        }
        destination = EmptyOrbitTile();
        if (target == "open")
            return;
        string def = target switch
        {
            "basic" => "AsteroidBasic",
            "asteroid" => "AsteroidMiningSite",
            _ => throw new ArgumentException(target)
        };
        var asteroid = (SpaceMapParent)WorldObjectMaker.MakeWorldObject(c.Def<WorldObjectDef>(def));
        asteroid.Tile = destination;
        asteroid.Name = "Kestrel";
        asteroid.preciousResource = c.Def<ThingDef>("MineableGold");
        Find.WorldObjects.Add(asteroid);
        siteId = asteroid.ID;
    }

    private static Site outpost;
    private static IntVec3 pocket;

    // Wall off one cell that opens only onto the edge of the ground floor.
    private static void SeedPocket(Map map)
    {
        var ground = (CellRect)AccessTools.PropertyGetter("AsAboveSoBelow.ABBandScope:Rect").Invoke(null, null);
        pocket = new IntVec3(ground.minX + 6, 0, ground.maxZ);
        foreach (var cell in CellRect.CenteredOn(pocket, 3).ClipInsideRect(ground))
        {
            foreach (var thing in cell.GetThingList(map).ToList()) if (thing.def.destroyable) thing.Destroy();
            map.roofGrid.SetRoof(cell, null);
            if (cell != pocket && cell.AdjacentTo8Way(pocket)) GenSpawn.Spawn(ThingDefOf.Sandstone, cell, map);
        }
    }

    private static void CheckOutpost(Context c, Map map, ABBandMap bands)
    {
        var ground = bands.RectOfBand(bands.surfaceBand);
        var theirs = map.listerThings.AllThings.Where(t => t.Faction == outpost.Faction).ToList();
        c.Check("outpost stands on the ground floor", theirs.OfType<Pawn>().Any() && theirs.OfType<Building>().Any()
            && theirs.All(t => ground.Contains(t.Position)), new { theirs.Count, off = theirs.Count(t => !ground.Contains(t.Position)) });
        c.Check("fog stops at the ground's edge", pocket.Fogged(map) && !(pocket + IntVec3.East * 3).Fogged(map),
            new { cell = pocket.ToString(), pocket = pocket.Fogged(map), beside = (pocket + IntVec3.East * 3).Fogged(map) });
        c.Check("upper floor starts in view", !bands.RectOfBand(2).Cells.Any(x => x.GetEdifice(map) == null && x.Fogged(map)));
        // The landing is under test, not the fight.
        foreach (var thing in theirs) if (!thing.Destroyed) thing.Destroy();
    }

    private void CheckFailure(Context c)
    {
        var expected = new InvalidOperationException();
        SettlementProximityGoodwillUtility.CheckConfirmSettle(destination, () => throw expected, () => { }, engine);
        var dialog = Find.WindowStack.Windows.OfType<Dialog_MessageBox>().Single(w => w.GetType().Name == "DestinationDialog");
        try
        {
            dialog.buttonAAction();
            throw new Exception("Launch failure was swallowed");
        }
        catch (InvalidOperationException e) when (e == expected)
        {
            c.Check("failed launch cleared", Choice(engine) == null);
        }
        finally
        {
            dialog.Close();
        }
    }

    private string flightView;
    private bool FilmFlight => flightView != "";
    private int departures, arrivals, samples;
    private Gravship observed;
    private float progress;
    private Vector3 previous;

    private static void FloorKey(Context c, KeyCode key, string phase, bool expected)
    {
        var original = Event.current;
        try
        {
            Event.current = new Event { type = EventType.KeyDown, keyCode = key };
            Current.Game.GetComponent<ABBandInput>().GameComponentOnGUI();
            bool consumed = Event.current.type == EventType.Used;
            c.Check(phase + " floor key", consumed == expected, new { key = key.ToString(), consumed });
        }
        finally { Event.current = original; }
    }

    private void SelectView(Context c, Map map, string phase)
    {
        if (!FilmFlight) return;
        int level = flightView == "upper" ? 1 : 0;
        var bands = ABBands.CompOf(map);
        if (bands.Banded && map == home && level == 1)
            FloorKey(c, KeyCode.PageUp, phase, true);
        else if (bands.Banded)
            ABBandView.SetBand(map, bands.surfaceBand + level);
        c.Check(phase + " initial view", ABBandView.CurrentLevel(map) == level, new { level });
    }

    // Observe Odyssey's masked images before the compositor consumes them.
    private static readonly List<Color32[]> deckPixels = new();
    private static void RecordDeck(int ___framesToWait, Capture ___captureInProgress)
    {
        if (___framesToWait == 0 && ___captureInProgress?.engine != null)
            deckPixels.Add(___captureInProgress.capture.Texture.GetPixels32());
    }

    private int shipImages, wingGold;
    private Capture lastImage;

    private void CheckShipImage(Context c)
    {
        var ship = Traverse.Create(Find.GravshipController).Field("gravship").GetValue<Gravship>();
        var image = ship?.capture;
        if (image == null || image == lastImage) return;
        lastImage = image;
        shipImages++;
        string phase = landing ? "arrival" : "departure";
        var texture = image.capture.Texture;
        System.IO.File.WriteAllBytes(System.IO.Path.Combine(c.Output, phase + ".png"), texture.EncodeToPNG());
        var bounds = image.captureBounds;
        var rotation = landing ? new Rot4(int.Parse(c.Parameter("rotation", "0"))) : Rot4.North;
        Color Sample(int x, int z)
        {
            var offset = PrefabUtility.GetAdjustedLocalPosition(new IntVec3(x, 0, z), rotation);
            var cell = (landing ? engine.Position : sourceRoot) + offset;
            return texture.GetPixelBilinear((cell.x - bounds.minX + .5f) / bounds.Width,
                (cell.z - bounds.minZ + .5f) / bounds.Height);
        }
        var output = texture.GetPixels32();
        if (deckPixels.Count != 2 || deckPixels.Any(d => d.Length != output.Length))
            throw new InvalidOperationException("Expected two same-size native deck captures");
        int mismatch = 0, outsideBoth = 0;
        for (int i = 0; i < output.Length; i++)
            if (output[i].a != 0 && deckPixels[0][i].a == 0 && deckPixels[1][i].a == 0)
                outsideBoth++;
        // Check the centers of all occupied columns against the known fixture geometry.
        for (int z = -6; z <= 6; z++)
        for (int x = -6; x <= 7; x++)
        {
            bool upper = x >= -1 && z >= -4 && z <= 4;
            if (!upper && x > 6) continue;
            var offset = PrefabUtility.GetAdjustedLocalPosition(new IntVec3(x, 0, z), rotation);
            var cell = (landing ? engine.Position : sourceRoot) + offset;
            int col = (int)((cell.x - bounds.minX + .5f) * texture.width / bounds.Width);
            int row = (int)((cell.z - bounds.minZ + .5f) * texture.height / bounds.Height);
            int i = row * texture.width + col;
            if (output[i].a == 0 || !output[i].Equals(deckPixels[upper ? 1 : 0][i])) mismatch++;
        }
        deckPixels.Clear();
        var gold = Sample(Wing.x, Wing.z);
        c.Check(phase + " correct native deck at every occupied center and no added opaque pixels",
            mismatch == 0 && outsideBoth == 0 && Sample(7, 6).a < .1f,
            new { mismatch, outsideBoth, bounds = bounds.ToString() });
        c.Check(phase + " gold on wing", gold.r > gold.b && gold.g > gold.b, new { gold = gold.ToString() });
    }

    private void ObserveFlight(Context c)
    {
        bool capture = false;
        if (WorldComponent_GravshipController.CutsceneInProgress)
        {
            if (LandDecks) CheckShipImage(c);
            int count = landing ? ++arrivals : ++departures;
            if (count == 1)
                c.Check(landing ? "landing camera" : "takeoff camera", Find.CurrentMap != null
                    && ABBandView.CurrentLevel(Find.CurrentMap) == 0 && Prefs.GravshipCutscenes);
            if (LandDecks && count == 40)
                FloorKey(c, landing ? KeyCode.PageDown : KeyCode.PageUp, landing ? "landing" : "takeoff", false);
            capture = count % 10 == 0;
        }
        else if (Find.CurrentGravship is { Spawned: true } ship)
        {
            float pct = Traverse.Create(ship).Field("traveledPct").GetValue<float>();
            if (samples > 0 && pct == progress) return;
            if (observed == null)
            {
                observed = ship;
                c.Check("one world ship", Find.WorldObjects.AllWorldObjects.OfType<Gravship>().Single() == ship
                    && ship.Pawns.Any(p => p.thingIDNumber == pilotId) && (!abandon || Find.CurrentMap == null));
            }
            var pos = ship.DrawPos;
            if (ship != observed || ship.Engine != engine || ship.destinationTile != destination || ship.Tile == destination
                || !WorldRendererUtility.WorldSelected || (samples > 0 && (pct < progress || pos == previous)))
                throw new InvalidOperationException("World flight lost its ship, view or forward motion");
            c.Event("flight", new { frame, tick = Find.TickManager.TicksGame, ship.ID, origin = ship.Tile.ToString(),
                target = destination.ToString(), pct, pos.x, pos.y, pos.z });
            progress = pct;
            previous = pos;
            capture = samples++ % 5 == 0;
        }
        if (capture)
            ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(c.Output, $"flight-{frame:D4}.png"));
    }

    private void StartDeparture(Context c)
    {
        if (transport && c.Parameter("passengers", "false") == "true")
        {
            passengers = new Passengers(c, this);
            passengers.Prepare();
        }
        else console.StartChoosingDestination_NewTemp();
    }

    // journey=true on the ground landing case. Keep the first landing's heading
    // and let the upstairs passenger pilot the same ship to another new tile.
    private bool journey, secondLeg;
    private IEnumerator<bool> relaunch;
    private IntVec3[] boarding;

    private IEnumerable<bool> PilotAgain(Context c, Map map)
    {
        Verify(c, "stopover");
        var people = crew.Select(id => map.mapPawns.FreeColonistsSpawned.Single(p => p.thingIDNumber == id)).ToArray();
        var pilot = people[1];
        var previous = engine.launchInfo;
        c.Check("cooldown blocks immediate relaunch", !console.CanUseNow().Accepted && engine.cooldownCompleteTick > GenTicks.TicksGame);
        engine.cooldownCompleteTick = GenTicks.TicksGame;
        pilot.skills.GetSkill(SkillDefOf.Intellectual).Level = 20;
        pilot.drafter.Drafted = false;
        var option = console.CompFloatMenuOptions(pilot).Single();
        if (option.Disabled) throw new Exception(option.Label);
        option.action();
        c.Check("ordered upper console job", pilot.CurJobDef == JobDefOf.PilotConsole && pilot.CurJob.targetA.Thing == console.parent);
        Dialog_BeginGravshipLaunch dialog;
        while ((dialog = Find.WindowStack.Windows.OfType<Dialog_BeginGravshipLaunch>().SingleOrDefault()) == null)
            yield return true;
        people[0].drafter.Drafted = false;
        var roles = Traverse.Create(dialog).Field("assignments").GetValue<RitualRoleAssignments>();
        if (!roles.SpectatorsForReading.Contains(people[0])) roles.TryAssignSpectate(people[0]);
        c.Check("upper pilot and surface crew", pilot.Position == console.parent.InteractionCell
            && roles.RoleForPawn(pilot) == roles.GetRole("pilot") && roles.SpectatorsForReading.Contains(people[0]));
        for (int i = 0; i < 5; i++) yield return true;
        ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(c.Output, "ritual.png"));
        yield return true;
        press = "Begin".Translate();
        while (engine.launchInfo == previous || engine.launchInfo == null) yield return true;
        var warning = Find.WindowStack.Windows.OfType<Dialog_MessageBox>().Single();
        c.Check("ritual launches both decks", engine.launchInfo.pilot == pilot
            && people.All(p => engine.ValidSubstructureAt(p.Position) && !warning.text.ToString().Contains(p.Name.ToStringShort)),
            new { crew, engine.launchInfo.quality, engine.launchInfo.doNegativeOutcome });
        // Keep the ritual roll in the evidence, then isolate the equipment checks
        // from Odyssey's random landing damage to the only thruster.
        engine.launchInfo.doNegativeOutcome = false;
        foreach (var person in people) person.drafter.Drafted = true;
        boarding = people.Select(p => p.Position - engine.Position).ToArray();
        warning.buttonAAction();
        warning.Close();
        c.Check("ritual opens picker", Find.TilePicker.Active && Choice(engine) == null);
        destination = NearbySettlement(map);
        fuel = engine.TotalFuel;
        if (!GravshipUtility.TryGetPathFuelCost(map.Tile, destination, out float cost, out _, 10f, engine.FuelUseageFactor))
            throw new Exception("Unreachable second destination");
        remainingFuel = fuel - cost;
        secondLeg = true;
        landing = false;
        work = null;
        frame = 2;
        pictureFrames = 0;
    }

    public override bool AdvanceNative(Context c)
    {
        if (relaunch != null)
        {
            if (relaunch.MoveNext()) return false;
            relaunch = null;
        }
        if (frame == 1 && propulsion && passengers == null)
        {
            if (shield.currentHitPoints <= 0 && ++chargeFrames < 360) return false;
            c.Check("upper shield charged before departure", shield.currentHitPoints > 0
                && shield.parent.TryGetComp<CompGravshipFacility>().CanBeActive, new { chargeFrames, shield.currentHitPoints });
            StartDeparture(c);
        }
        if (passengers != null && (passengers.WaitForWarning() || frame == 104 && passengers.Loading())) return false;
        frame++;
        if (FilmFlight) ObserveFlight(c);
        if (LandDecks && !FilmFlight && frame > 1100) throw new Exception("Landing timed out with "
            + string.Join(", ", Find.WindowStack.Windows.Select(w => w.GetType().Name + ((w as Dialog_MessageBox)?.text.ToString() ?? ""))));
        if (frame == 1)
        {
            var pilot = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer,
                forceGenerateNewPawn: true, canGeneratePawnRelations: false,
                validatorPostGear: p => (!Layers || !StatDefOf.MiningYield.Worker.IsDisabledFor(p))
                    && (!construction || (!p.WorkTypeIsDisabled(WorkTypeDefOf.Construction)
                        && !p.WorkTypeIsDisabled(WorkTypeDefOf.Hauling) && p.DevelopmentalStage == DevelopmentalStage.Adult))));
            if (target != "ground")
            {
                pilot.apparel.DestroyAll();
                foreach (string def in new[] { "Apparel_Vacsuit", "Apparel_VacsuitHelmet" })
                    pilot.apparel.Wear((Apparel)ThingMaker.MakeThing(c.Def<ThingDef>(def)));
            }
            GenSpawn.Spawn(pilot, engine.Position + IntVec3.South * 3, home);
            pilot.drafter.Drafted = true;
            pilotId = pilot.thingIDNumber;
            engine.launchInfo = new LaunchInfo { pilot = pilot, quality = 1 };
            if (transport) LoadDecks(c);
            pairedStairs = transport && c.Parameter("pairedStairs", "false") == "true";
            if (ShipStairs || pairedStairs)
            {
                var stair = (Building_ABStairs2)ThingMaker.MakeThing(c.Def<ThingDef>(basementStairs ? "AB2_StairsDown" : "AB2_StairsUp"), ThingDefOf.Steel);
                stair.SetFaction(Faction.OfPlayer);
                GenSpawn.Spawn(stair, engine.Position + new IntVec3(5, 0, pairedStairs ? 3 : 4), home, Rot4.North);
                var other = stair.Counterparts.Single();
                stairId = stair.thingIDNumber;
                oldEndId = other.thingIDNumber;
                c.Check(pairedStairs ? "both stairs aboard" : "only surface stair has valid support", engine.OnValidSubstructure(stair)
                    && engine.OnValidSubstructure(other) == pairedStairs && other.Counterparts.Single() == stair);
            }
            if (LandDecks && c.Parameter("cargo", "false") == "true") manifest = new CargoFixture(c, engine);
            if (LandDecks)
            {
                existing = c.Parameter("existing", "false") == "true";
                CheckShortTrip(c);
            }
            if (capacity) CheckCapacity(c);
            Destinations(c);
            CheckFailure(c);
            PrepareTarget(c);
            if (!ask)
            {
                ABMod.Settings.askFloors = false;
                GameFloors.Value = (1, 1);
            }
            if (existing)
            {
                ABMod.Settings.upperLevels = 1;
                var parent = SettleUtility.AddNewHome(destination, Faction.OfPlayer);
                var colony = GetOrGenerateMapUtility.GetOrGenerateMap(destination, new IntVec3(150, 1, 150), parent.def);
                ABMod.Settings.upperLevels = InitialAbove;
                Current.Game.CurrentMap = home;
                var bands = ABBands.CompOf(colony);
                pad = bands.RectOfBand(bands.surfaceBand).CenterCell;
                ClearPad(colony, pad, TerrainDefOf.Sand);
                ClearPad(colony, bands.Translate(pad, 2), ABDefOf.AB_OpenAir);
                colony.roofGrid.SetRoof(bands.Translate(pad, 2) + Wing, RoofDefOf.RoofRockThick);
            }
            else if (LandDecks && target == "ground")
            {
                buttons.Patch(AccessTools.Method("AsAboveSoBelow.ABGravshipReservation:ClearAfterCarve"),
                    prefix: new HarmonyMethod(typeof(GravshipFloors), nameof(SeedMountain)));
                if (c.Parameter("longWing", "false") == "true")
                {
                    buttons.Patch(AccessTools.Method(typeof(GenStep_ReserveGravshipArea), "Generate"),
                        prefix: new HarmonyMethod(typeof(GravshipFloors), nameof(ExtendWing)),
                        postfix: new HarmonyMethod(typeof(GravshipFloors), nameof(RestoreWing)));
                    buttons.Patch(AccessTools.Method(typeof(GravshipPlacementUtility), "ClearArea"),
                        prefix: new HarmonyMethod(typeof(GravshipFloors), nameof(SeedLump)));
                }
            }
            if (LandDecks && !existing)
            {
                buttons.Patch(AccessTools.Method("AsAboveSoBelow.ABGravshipReservation:ClearAfterCarve"),
                    prefix: new HarmonyMethod(typeof(GravshipFloors), nameof(BeginRoomCheck)),
                    postfix: new HarmonyMethod(typeof(GravshipFloors), nameof(EndRoomCheck)));
                buttons.Patch(AccessTools.Method(typeof(GravshipPlacementUtility), "ClearArea"),
                    prefix: new HarmonyMethod(typeof(GravshipFloors), nameof(ObserveRockPass)));
            }
            fuel = engine.TotalFuel;
            if (!GravshipUtility.TryGetPathFuelCost(home.Tile, destination, out float cost, out int distance,
                    10f, engine.FuelUseageFactor) || cost > fuel || distance * destination.LayerDef.rangeDistanceFactor > engine.MaxLaunchDistance)
                throw new InvalidOperationException($"Unreachable fixture destination {destination}, distance {distance}, fuel {cost}/{fuel}");
            if (propulsion)
            {
                remainingFuel = fuel - cost;
                CheckPropulsion(c, engine, Rot4.North, fuel, "departure");
            }
            c.Check("ship ready", console.engine == engine && engine.CanLaunch(console).Accepted
                && engine.ValidSubstructure.Contains(pilot.Position), new { fuel, engine.MaxLaunchDistance, reason = engine.CanLaunch(console).Reason });
            SelectView(c, home, "departure");
            if (!propulsion) StartDeparture(c);
        }
        if (BlockedStairs && frame == 5)
        {
            var warning = Find.WindowStack.Windows.OfType<Dialog_MessageBox>().Single();
            c.Check("stationary upper end obstructs two cells", warning.text.Resolve()
                .Contains("AB_GravshipObstructed".Translate(2).Resolve()));
            warning.Close();
            warning.buttonAAction();
        }
        if (Direct && frame == 35)
        {
            c.ReleaseForNativeTransition();
            press = "Next".Translate();
        }
        if (Direct && frame > 35)
        {
            if (frame == 43) c.Check("no floor prompt", !Find.TilePicker.Active
                && !Find.WindowStack.Windows.Any(w => w.GetType().Name == "DestinationDialog"));
            if (frame == 43 && Find.WindowStack.Windows.OfType<Dialog_MessageBox>().Any())
                press = "Confirm".Translate();
            if (!Find.GravshipController.LandingAreaConfirmationInProgress && !landing && work == null) return false;
        }
        else if (frame == 10 || frame == 70)
        {
            Find.WorldInterface.SelectedTile = destination;
            Find.WorldCameraDriver.JumpTo(Find.WorldGrid.GetTileCenter(destination));
        }
        if (Direct && frame <= 35) return false;
        if (!Direct && (frame == 35 || frame == 90))
        {
            press = "Next".Translate();
        }
        if (!Direct && (frame == 43 || frame == 97))
        {
            if (Find.TilePicker.Active || Find.WindowStack.Windows.Count(w => w.GetType().Name == "DestinationDialog") != 1)
                throw new InvalidOperationException("Expected a single floor prompt on frame " + frame);
            if (!secondLeg) press = "−";
        }
        // The first press took the only upper floor, so this one takes the basement.
        if (!Direct && SurfaceOnly && !OrbitWithoutBasement && !secondLeg && (frame == 47 || frame == 101)) press = "−";
        if (!Direct && (frame == 52 || frame == 80))
            ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(c.Output, (secondLeg ? "again-" : "") + (frame == 52 ? "prompt.png" : "back.png")));
        if (!Direct && frame == 60)
            press = "GoBack".Translate();
        if (!Direct && frame == 65)
        {
            c.Check("Back returns to picker without fuel or map", Find.TilePicker.Active && engine.TotalFuel == fuel
                && Current.Game.FindMap(destination) == null && (Find.WorldObjects.MapParentAt(destination)?.ID ?? 0) == siteId
                && engine.Spawned && Choice(engine) == null);
        }
        if (!Direct && frame == 105)
        {
            if (capacity)
                c.Check("marked deck at launch", engine.ValidSubstructureAt(rock) && !engine.ValidSubstructureAt(rejected)
                    && home.roofGrid.RoofAt(rock) == (thick ? RoofDefOf.RoofRockThick : null)
                    && rock.GetThingList(home).Any(t => t.thingIDNumber == kept)
                    && rejected.GetThingList(home).Any(t => t.thingIDNumber == left),
                    new { thick, kept, left, aboard = rock.ToString(), excluded = rejected.ToString() });
            c.ReleaseForNativeTransition();
            press = "Confirm".Translate();
        }
        if (!Direct && frame <= 105)
            return false;

        if (SaveInFlight)
        {
            if (Find.CurrentGravship?.Spawned != true)
                return false;
            Current.Game.CurrentMap = home;
            c.AcquireNativeMap();
            Configure(c);
            return true;
        }

        var map = Current.Game.FindMap(destination);
        if (map == null)
            return false;
        if (LandDecks && !landing)
        {
            work ??= Land(c, map).GetEnumerator();
            if (work.MoveNext()) return false;
            SelectView(c, map, "arrival");
            press = "ConfirmLandGravship".Translate();
            landing = true;
            return false;
        }
        if (!landing)
        {
            var marker = map.listerThings.AllThings.OfType<GravshipLandingMarker>().Single();
            var bands = map.GetComponent<ABBandMap>();
            c.Check("native marker", marker.gravship.Engine == engine && (!bands.Banded ||
                marker.GravshipCells.All(cell => bands.RectOfBand(bands.surfaceBand).Contains(marker.Position + cell))));
            if (BlockedStairs)
                c.Check("obstructed stairs excluded", !marker.gravship.Things.OfType<Building_ABStairs2>().Any());
            if (basementStairs)
            {
                var stair = marker.gravship.Things.OfType<Building_ABStairs2>().Single();
                c.Check("departure detached the old link", stair.thingIDNumber == stairId && !stair.Spawned
                    && stair.Counterparts.Count == 0 && !home.listerThings.AllThings.Any(t => t.thingIDNumber == oldEndId));
            }
            if (Layers)
            {
                CheckInset(c, map, bands.RectOfBand(bands.surfaceBand));
                CheckLayers(c, map, bands, "generated");
            }
            SelectView(c, map, "arrival");
            press = "ConfirmLandGravship".Translate();
            landing = true;
            return false;
        }
        if (Current.Game.Gravship != null || !engine.Spawned)
            return false;
        if (renderOrbit && CheckOrbitalRendering(c, map))
            return false;
        if (renderDebris && CheckOrbitalDebris(c, map))
            return false;
        if ((propulsion || manifest != null) && passengers == null && pictureFrames < 10)
        {
            Current.Game.CurrentMap = map;
            var band = ABBands.CompOf(map).surfaceBand + 1;
            var center = ABBands.CompOf(map).Translate(engine.Position, band);
            ABBandView.SetBand(map, band, false);
            Find.CameraDriver.SetRootPosAndSize(center.ToVector3Shifted(), 10f);
            if (++pictureFrames < 10) return false;
            c.Check("upper equipment viewport", ABBandView.CurrentBand(map) == band && Find.CameraDriver.CurrentViewRect.Contains(center));
            var image = manifest != null ? "cargo.png" : secondLeg ? "arrival.png" : "propulsion.png";
            ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(c.Output, image));
            return false;
        }
        if (target == "station" && work == null)
        {
            // Remove the combat challenge in this fixture. Let Site.Tick send the
            // normal completion signal and the quest decide its own outcome.
            if (GenHostility.AnyHostileActiveThreatTo(map, Faction.OfPlayer, out var threat, true, true))
            {
                if (++clearedThreats > 100)
                    throw new InvalidOperationException("Could not clear platform threats");
                if (threat.Thing is Pawn pawn)
                    pawn.Kill(null);
                else
                    threat.Thing.Destroy();
                return false;
            }
            if (Find.QuestManager.QuestsListForReading.Single(q => q.id == questId).State == QuestState.Ongoing)
                return false;
            c.Event("platform-cleared", new { clearedThreats });
        }
        if (construction)
        {
            work ??= Build(c, map).GetEnumerator();
            if (work.MoveNext())
                return false;
        }
        else if (Layers)
            Mine(c, map, map.GetComponent<ABBandMap>());
        if (FilmFlight && LandDecks) c.Check("one ship image per cutscene", shipImages == 2);
        if (FilmFlight)
            c.Check("rendered departure, world travel and arrival", departures > 10 && samples > 1 && arrivals > 10
                && !observed.Spawned && engine.Map == map, new { departures, samples, arrivals });
        c.Check("confirmed launch spent fuel", engine.TotalFuel < fuel);
        Current.Game.CurrentMap = abandon ? map : home;
        c.AcquireNativeMap();
        Configure(c);
        if (journey && !secondLeg)
        {
            relaunch = PilotAgain(c, map).GetEnumerator();
            return false;
        }
        return true;
    }

    // Optional LINK=Ladder or Stairs. Work on the generated surface with the
    // suited pilot and stock steel. Use vanilla placement, work givers and jobs.
    private bool construction;
    private IEnumerator<bool> work;
    private readonly List<(IntVec3 source, IntVec3 end, IntVec3 target, int id)> built = new();

    private IEnumerable<bool> Build(Context c, Map map)
    {
        var bands = map.GetComponent<ABBandMap>();
        var pilot = map.mapPawns.FreeColonistsSpawned.Single(p => p.thingIDNumber == pilotId);
        Current.Game.CurrentMap = map;
        pilot.drafter.Drafted = false;
        pilot.jobs.StopAll();
        pilot.skills.GetSkill(SkillDefOf.Construction).Level = 20;
        pilot.skills.GetSkill(SkillDefOf.Mining).Level = 20;
        foreach (string project in new[] { "AB2_Ladders", "AB2_Stairs", "HeavyBridges" })
            Find.ResearchManager.FinishProject(c.Def<ResearchProjectDef>(project), doCompletionLetter: false);
        int sourceBand = bands.surfaceBand;
        if (target == "station")
        {
            // A down-only link needs an isolated landing clear of station rooftops on +1.
            sourceBand = bands.BandForLevel(occupied ? 3 : 2);
            foreach (var cell in CellRect.CenteredOn(bands.RectOfBand(sourceBand).CenterCell, 8).Cells)
            {
                map.terrainGrid.SetTerrain(cell, TerrainDefOf.OrbitalPlatform);
                map.fogGrid.Unfog(cell);
            }
            ABBandView.SetBand(map, sourceBand, false);
        }
        foreach (int delta in new[] { 1, -1 })
        {
            if (occupied && delta > 0) continue;
            var def = c.Def<ThingDef>("AB2_" + c.Parameter("LINK", "") + (delta > 0 ? "Up" : "Down"));
            int band = sourceBand + delta;
            IntVec3 Far(IntVec3 cell) => bands.Translate(cell, band);
            // An asteroid's ledges are rooftops over its thin rock roof.
            bool Free(IntVec3 far) => far.GetTerrain(map) == TerrainDefOf.Space || Layers && ABBands.IsRooftop(far.GetTerrain(map));
            bool Suitable(IntVec3 cell)
            {
                if (!Free(Far(cell)) || cell.GetEdifice(map) != null
                    || cell.GetTerrain(map) != (Layers ? TerrainDefOf.Vacstone_Rough : TerrainDefOf.OrbitalPlatform))
                    return false;
                if (Layers && (Far(cell) + IntVec3.East).GetEdifice(map)?.def != ThingDefOf.Vacstone)
                    return false;
                return GenAdj.OccupiedRect(cell, Rot4.North, def.Size).Cells.All(x => Free(Far(x)))
                    && (environment && delta == 1 ? Shell(cell, def) : CellRect.CenteredOn(cell, 2)).Cells.All(x =>
                        x.GetEdifice(map) == null && x.GetTerrain(map) == cell.GetTerrain(map)
                        && map.terrainGrid.FoundationAt(x) == null && !x.Fogged(map));
            }
            var origin = bands.RectOfBand(sourceBand).ContractedBy(5).Cells.First(Suitable);
            var end = Far(origin);
            var targetCell = end + IntVec3.East;
            if (!Layers && delta == 1)
                CheckSupport(c, map, bands, origin);
            var roof = origin.GetRoof(map);
            var start = origin + IntVec3.West;
            pilot.Position = start;
            pilot.Notify_Teleported();
            var steel = ThingMaker.MakeThing(ThingDefOf.Steel);
            steel.stackCount = 75;
            GenSpawn.Spawn(steel, start + IntVec3.West, map);
            steel.SetForbidden(false);
            if (!Layers && def.costStuffCount == 75)
            {
                var extra = ThingMaker.MakeThing(ThingDefOf.Steel);
                extra.stackCount = 14;
                GenSpawn.Spawn(extra, start + IntVec3.South, map);
                extra.SetForbidden(false);
            }
            c.Check("suited builder " + delta, pilot.GetStatValue(StatDefOf.VacuumResistance) >= 1);
            if (occupied)
            {
                foreach (var wait in RemoveOccupied(c, map, pilot, def, origin, start)) yield return wait;
                yield break;
            }
            c.Event("site", new { delta, origin = origin.ToString(), end = end.ToString(), pilot.Drafted, tick = c.Tick,
                suit = pilot.GetStatValue(StatDefOf.VacuumResistance), fog = end.Fogged(map) });
            foreach (var wait in Construct(c, map, pilot, def, origin))
                yield return wait;
            c.Check("finished from source " + delta, bands.BandOf(pilot.Position) == sourceBand);
            var source = (Building_ABStairs2)origin.GetEdifice(map);
            var far = source.Counterparts.Single();
            c.Check("walkable first landing " + delta, far.Position == end && far.Faction == Faction.OfPlayer
                && origin.GetRoof(map) == (delta == 1 ? roof ?? RoofDefOf.RoofConstructed : roof)
                && far.OccupiedRect().Cells.All(x => x.Walkable(map) && !x.Fogged(map))
                && GenAdj.CellsAdjacentCardinal(far).All(x => x.GetTerrain(map) != ABDefOf.AB_TemporaryBridge));
            ABBandView.SetBand(map, band, false);
            float minZoom = Find.CameraDriver.config.sizeRange.min;
            Find.CameraDriver.config.sizeRange.min = 3;
            Find.CameraDriver.SetRootPosAndSize(end.ToVector3Shifted(), 4f);
            if (Layers)
            {
                var wall = targetCell.GetEdifice(map);
                c.Check("intact asteroid " + delta, wall?.def == ThingDefOf.Vacstone && !targetCell.Fogged(map));
                map.designationManager.AddDesignation(new Designation(targetCell, DesignationDefOf.Mine));
                var job = MineAIUtility.JobOnThing(pilot, wall, true);
                c.Check("ordered mine " + delta, job?.def == JobDefOf.Mine && pilot.jobs.TryTakeOrderedJob(job));
                for (int i = 0; !wall.Destroyed && i < 1500; i++)
                {
                    if (i % 100 == 0) LogWork(c, pilot, targetCell);
                    yield return false;
                }
                c.Check("mined from landing " + delta, wall.Destroyed && bands.BandOf(pilot.Position) == band);
            }
            else
            {
                foreach (var wait in Construct(c, map, pilot, c.Def<TerrainDef>("HeavyBridge"), targetCell))
                    yield return wait;
            }
            c.Check("worked on destination " + delta, bands.BandOf(pilot.Position) == band);
            built.Add((origin, end, targetCell, source.thingIDNumber));
            for (int i = 0; i < 12; i++) yield return false;
            ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(c.Output, $"landing{delta}.png"));
            yield return false;
            Find.CameraDriver.config.sizeRange.min = minZoom;
            c.Check("return order " + delta, pilot.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Goto, start)));
            for (int i = 0; i < 600 && pilot.Position != start; i++) yield return false;
            c.Check("walked back " + delta, pilot.Position == start);
            ABBandView.SetBand(map, bands.surfaceBand, false);
        }
        if (environment)
            foreach (var wait in EnvironmentTest(c, map, bands, pilot)) yield return wait;
    }

    // ENV=true on a station LINK run. After paid construction of each link
    // and its first bridge, place the shell and equipment directly. Let the
    // game tick power, heat, pressure and exposure throughout.
    private bool environment;

    // Supply the cursor cell and observe the final label during the game's own repaint.
    private static IntVec3? hover;
    private static string readout;

    private static void HoverCell(ref IntVec3 __result)
    {
        if (hover.HasValue) __result = hover.Value;
    }

    [HarmonyPriority(Priority.Last)]
    private static void ObserveTemperature(string __result)
    {
        if (hover.HasValue && Event.current.type == EventType.Repaint && UI.MouseCell() == hover.Value)
            readout = __result;
    }

    private IEnumerable<bool> CheckReadout(Context c, Map map, IntVec3 cell, string name, string expected)
    {
        hover = cell;
        readout = null;
        try
        {
            for (int i = 0; i < 5 && readout == null; i++) yield return false;
            c.Check("temperature widget " + name, readout == expected && Find.CurrentMap == map
                && Find.CameraDriver.CurrentViewRect.Contains(cell),
                new { cell = cell.ToString(), expected, readout, level = ABBandView.CurrentLevel(map) });
            ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(c.Output, name + ".png"));
            yield return false;
        }
        finally { hover = null; }
    }

    private static CellRect Shell(IntVec3 center, ThingDef link) =>
        GenAdj.OccupiedRect(center, Rot4.North, link.Size).ExpandedBy(2);

    // The portal is a doorway room. Sample the habitable space beside it.
    private static IntVec3 Interior(IntVec3 center) => center + IntVec3.East;
    private IntVec3[] Centers => new[] { built[0].source, built[0].end, built[1].end };

    private static Thing Install(Map map, ThingDef def, IntVec3 pos)
    {
        var stuff = def.MadeFromStuff ? ThingDefOf.Steel : null;
        var report = GenConstruct.CanPlaceBlueprintAt(def, pos, Rot4.North, map, stuffDef: stuff);
        if (!report.Accepted) throw new InvalidOperationException($"{def} at {pos}: {report.Reason}");
        var thing = ThingMaker.MakeThing(def, stuff);
        thing.SetFactionDirect(Faction.OfPlayer);
        return GenSpawn.Spawn(thing, pos, map);
    }

    private void CheckRooms(Context c, Map map, string stage)
    {
        foreach (var center in Centers)
        {
            var room = Interior(center).GetRoom(map);
            var link = center.GetEdifice(map);
            int area = Shell(center, link.def).ContractedBy(1).Area - link.OccupiedRect().Area;
            c.Check(stage + " sealed " + center, room.CellCount == area && !room.ExposedToSpace
                && room.Vacuum < .05f && room.Temperature > 10 && center.Roofed(map)
                && GenTemperature.GetTemperatureForCell(Interior(center), map) == room.Temperature,
                new { room.CellCount, room.Vacuum, room.Temperature, room.ExposedToSpace });
        }
    }

    private IEnumerable<bool> EnvironmentTest(Context c, Map map, ABBandMap bands, Pawn pilot)
    {
        pilot.drafter.Drafted = true;
        var bridge = c.Def<TerrainDef>("HeavyBridge");
        var wall = ThingDefOf.Wall;
        var centers = Centers;
        var surface = centers[0];
        var upper = centers[1];
        pilot.Position = Interior(surface);
        pilot.Notify_Teleported();
        var lower = centers[2];
        var power = new List<CompPowerTrader>();
        foreach (var center in centers)
        {
            var outside = bands.RectOfBand(bands.BandOf(center)).ContractedBy(10).Cells
                .First(x => x.GetTerrain(map) == TerrainDefOf.Space && x.GetRoom(map)?.UsesOutdoorTemperature == true);
            float actual = GenTemperature.GetTemperatureForCell(outside, map);
            c.Check("orbital outdoor temperature " + outside, actual == outside.GetRoom(map).Temperature
                && outside.GetVacuum(map) == 1, new { actual, outside.GetRoom(map).Temperature, map.mapTemperature.OutdoorTemp });
            var shell = Shell(center, center.GetEdifice(map).def);
            foreach (var cell in shell.Cells.OrderBy(x => x.DistanceToSquared(center)))
            {
                if (cell.GetTerrain(map) != TerrainDefOf.Space) continue;
                var report = GenConstruct.CanPlaceBlueprintAt(bridge, cell, Rot4.North, map);
                if (!report.Accepted) throw new InvalidOperationException($"Bridge at {cell}: {report.Reason}");
                map.terrainGrid.SetFoundation(cell, bridge);
            }
            foreach (var cell in shell.EdgeCells) Install(map, wall, cell);
            c.Check("unroofed vacuum " + center, Interior(center).GetVacuum(map) == 1);
            foreach (var cell in shell.Cells)
                map.roofGrid.SetRoof(cell, RoofDefOf.RoofConstructed);
            c.Check("supported " + center, shell.Cells.All(x => RoofCollapseUtility.WithinRangeOfRoofHolder(x, map)
                && RoofUtility.FirstBlockingThing(x, map) == null));
            Install(map, c.Def<ThingDef>("VanometricPowerCell"), center + IntVec3.West + IntVec3.South);
            var mount = new IntVec3(center.x - 1, 0, shell.maxZ - 1);
            power.Add(Install(map, c.Def<ThingDef>("OxygenPump"), mount).TryGetComp<CompPowerTrader>());
            foreach (var offset in new[] { IntVec3.North + IntVec3.East, IntVec3.South + IntVec3.East, IntVec3.South })
                power.Add(Install(map, c.Def<ThingDef>("Heater"), center + offset).TryGetComp<CompPowerTrader>());
        }
        void Sample(string stage) => c.Event("habitat", new { stage, tick = c.Tick, power = power.Select(x => x.PowerOn).ToArray(),
            rooms = centers.Select(Interior).Select(x => new { cell = x.ToString(), x.GetRoom(map).CellCount, x.GetRoom(map).Temperature,
                x.GetRoom(map).Vacuum, x.GetRoom(map).ExposedToSpace }).ToArray() });
        IEnumerable<bool> Capture(string name, IntVec3 cell)
        {
            int band = bands.BandOf(cell);
            ABBandView.SetBand(map, band, false);
            Find.CameraDriver.SetRootPosAndSize(cell.ToVector3Shifted(), 10f);
            for (int i = 0; i < 10; i++) yield return false;
            c.Check("viewport " + name, ABBandView.CurrentBand(map) == band && Find.CameraDriver.CurrentViewRect.Contains(cell));
            ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(c.Output, name + ".png"));
            yield return false;
        }
        Sample("sealed");
        c.Check("three separate evacuated rooms", centers.Select(Interior).Select(x => x.GetRoom(map)).Distinct().Count() == 3
            && centers.Select(Interior).All(x => !x.GetRoom(map).ExposedToSpace && x.GetVacuum(map) == 1));
        Find.PlaySettings.showVacuumOverlay = true;
        foreach (var wait in Capture("evacuated", upper)) yield return wait;
        for (int i = 0; i < 1500; i++)
        {
            if (i % 250 == 0) Sample("warming");
            yield return false;
        }
        Sample("powered");
        c.Check("vanilla power", power.All(x => x.PowerOn));
        CheckRooms(c, map, "powered");
        foreach (var center in centers)
        {
            foreach (var wait in Capture("sealed" + bands.LevelOf(center), center)) yield return wait;
            int level = bands.LevelOf(center);
            if (level == 0) continue;
            var inside = Interior(center);
            string indoor = "Indoors".Translate() + " " + inside.GetRoom(map).Temperature.ToStringTemperature("F0");
            foreach (var wait in CheckReadout(c, map, inside, "indoor" + level, indoor)) yield return wait;

            var edge = new IntVec3(0, 0, center.z);
            Find.CameraDriver.SetRootPosAndSize(edge.ToVector3Shifted(), 15f);
            c.Check("outdoor map edge " + level, ABBandView.CurrentLevel(map) == level
                && edge.GetRoom(map)?.UsesOutdoorTemperature == true
                && !(edge + IntVec3.West).InBounds(map) && map.mapTemperature.OutdoorTemp == -75f);
            string outdoor = "Outdoors".Translate().CapitalizeFirst() + " " + (-75f).ToStringTemperature("F0");
            foreach (var wait in CheckReadout(c, map, edge, "edge" + level, outdoor)) yield return wait;
            foreach (var wait in CheckReadout(c, map, edge + IntVec3.West, "beyond" + level, outdoor)) yield return wait;
        }
        Find.PlaySettings.showVacuumOverlay = false;
        Find.PlaySettings.showRoofOverlay = true;
        foreach (var wait in Capture("roof", upper)) yield return wait;
        Find.PlaySettings.showRoofOverlay = false;
        foreach (var wait in Walk(c, pilot, Interior(upper))) yield return wait;
        CheckRooms(c, map, "crossed");
        foreach (var wait in Walk(c, pilot, Interior(surface))) yield return wait;
        var observer = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer,
            forceGenerateNewPawn: true, canGeneratePawnRelations: false,
            validatorPostGear: p => p.DevelopmentalStage == DevelopmentalStage.Adult));
        observer.apparel.DestroyAll();
        GenSpawn.Spawn(observer, Interior(upper), map);
        observer.drafter.Drafted = true;
        float Exposure() => observer.health.hediffSet.GetFirstHediffOfDef(HediffDefOf.VacuumExposure)?.Severity ?? 0;
        for (int i = 0; i < 100; i++) yield return false;
        c.Check("unsuited in air", Exposure() == 0 && observer.GetStatValue(StatDefOf.VacuumResistance) < 1);
        var breach = upper + IntVec3.East * 2;
        breach.GetEdifice(map).Destroy();
        c.Check("hull opening exposes only upper room", Interior(upper).GetVacuum(map) == 1
            && Interior(lower).GetVacuum(map) == 0 && Interior(surface).GetVacuum(map) == 0);
        map.roofGrid.SetRoof(Interior(lower), null);
        for (int i = 0; i < 300; i++) yield return false;
        Sample("breached");
        c.Check("unsuited exposure", Exposure() > 0, new { severity = Exposure() });
        Find.PlaySettings.showVacuumOverlay = true;
        foreach (var wait in Capture("breach", upper)) yield return wait;
        Find.PlaySettings.showVacuumOverlay = false;
        c.Check("breaches isolated", Interior(upper).GetVacuum(map) == 1
            && Interior(lower).GetVacuum(map) == 1 && Interior(surface).GetVacuum(map) == 0);
        Install(map, wall, breach);
        map.roofGrid.SetRoof(Interior(lower), RoofDefOf.RoofConstructed);
        for (int i = 0; i < 1500; i++) yield return false;
        Sample("repaired");
        c.Check("recovered in air", observer.Spawned && !observer.Dead && Exposure() == 0);
        foreach (var wait in Capture("repaired", upper)) yield return wait;

        CheckRooms(c, map, "repaired");
        var gap = Interior(lower);
        map.terrainGrid.RemoveFoundation(gap, false);
        yield return false;
        c.Check("missing floor exposes roofed cabin", gap.GetTerrain(map) == TerrainDefOf.Space
            && gap.Roofed(map) && (gap + IntVec3.North).GetVacuum(map) == 1 && Interior(surface).GetVacuum(map) == 0);
        map.terrainGrid.SetFoundation(gap, bridge);
        for (int i = 0; i < 900 && gap.GetVacuum(map) > 0; i++) yield return false;
        ABBandView.SetBand(map, bands.surfaceBand, false);
    }

    // OCCUPIED=true removes a station link while the pilot stands on its temporary bridge.
    private bool occupied;
    private IntVec3 stranded;

    private IEnumerable<bool> RemoveOccupied(Context c, Map map, Pawn pilot, ThingDef def, IntVec3 origin, IntVec3 start)
    {
        Building_ABStairs2 SpawnLink()
        {
            var link = ThingMaker.MakeThing(def, ThingDefOf.Steel);
            link.SetFaction(Faction.OfPlayer);
            return (Building_ABStairs2)GenSpawn.Spawn(link, origin, map, Rot4.North);
        }

        var source = SpawnLink();
        var far = source.Counterparts.Single();
        var footprint = far.OccupiedRect();
        stranded = footprint.Cells.Last();
        c.Check("isolated footprint", !GenRadial.RadialPattern.Any(d =>
            !footprint.Contains(stranded + d) && (stranded + d).WalkableBy(map, pilot)));
        pilot.drafter.Drafted = true;
        foreach (var wait in Walk(c, pilot, stranded)) yield return wait;

        var builder = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer,
            forceGenerateNewPawn: true, canGeneratePawnRelations: false,
            validatorPostGear: p => !p.WorkTypeIsDisabled(WorkTypeDefOf.Construction)
                && !p.WorkTypeIsDisabled(WorkTypeDefOf.Hauling) && p.DevelopmentalStage == DevelopmentalStage.Adult));
        builder.apparel.DestroyAll();
        foreach (string item in new[] { "Apparel_Vacsuit", "Apparel_VacsuitHelmet" })
            builder.apparel.Wear((Apparel)ThingMaker.MakeThing(c.Def<ThingDef>(item)));
        GenSpawn.Spawn(builder, start, map);
        builder.skills.GetSkill(SkillDefOf.Construction).Level = 20;
        c.Check("suited rescuer", builder.GetStatValue(StatDefOf.VacuumResistance) >= 1);

        void CheckRemoval(string label)
        {
            c.Check(label, source.Destroyed && far.Destroyed && origin.GetTerrain(map) == TerrainDefOf.OrbitalPlatform
                && footprint.Cells.All(x => x.GetEdifice(map) == null && x.GetTerrain(map) ==
                    (x == stranded ? ABDefOf.AB_TemporaryBridge : TerrainDefOf.Space)));
            CheckOccupant(c, map, label);
        }

        map.designationManager.AddDesignation(new Designation(source, DesignationDefOf.Deconstruct));
        var giver = (WorkGiver_Scanner)c.Def<WorkGiverDef>("Deconstruct").Worker;
        c.Check("ordered source deconstruction", giver.HasJobOnThing(builder, source, true)
            && builder.jobs.TryTakeOrderedJob(giver.JobOnThing(builder, source, true)));
        for (int i = 0; i < 2000 && !source.Destroyed; i++) yield return false;
        CheckRemoval("source deconstruction");
        foreach (var wait in Construct(c, map, builder, def, origin)) yield return wait;
        source = (Building_ABStairs2)origin.GetEdifice(map);
        far = source.Counterparts.Single();
        foreach (var wait in Walk(c, pilot, start)) yield return wait;
        c.Check("replacement owns full landing", footprint.Cells.All(x => x.GetTerrain(map) == ABDefOf.AB_TemporaryBridge));
        foreach (var wait in Walk(c, pilot, stranded)) yield return wait;

        far.Destroy(DestroyMode.Deconstruct);
        CheckRemoval("far deconstruction");
        source = SpawnLink();
        far = source.Counterparts.Single();
        source.Destroy();
        CheckRemoval("forced source removal");

        // Give the pilot a separate supported exit and let ordinary movement
        // vacate the tile. Only the temporary surface should disappear.
        var exit = stranded + IntVec3.East;
        var bridge = c.Def<TerrainDef>("HeavyBridge");
        map.terrainGrid.SetTerrain(exit, bridge);
        foreach (var wait in Walk(c, pilot, exit)) yield return wait;
        for (int i = 0; i < 10 && stranded.GetTerrain(map) != TerrainDefOf.Space; i++) yield return false;
        c.Check("vacated by walking", stranded.GetTerrain(map) == TerrainDefOf.Space && exit.GetTerrain(map) == bridge);
        source = SpawnLink();
        foreach (var wait in Walk(c, pilot, stranded)) yield return wait;
        map.terrainGrid.RemoveFoundation(exit, doLeavings: false);
        far = source.Counterparts.Single();
        far.Destroy();
        CheckRemoval("forced far removal");
        for (int i = 0; i < 30; i++) yield return false;
    }

    private static IEnumerable<bool> Walk(Context c, Pawn pilot, IntVec3 cell)
    {
        c.Check("goto " + cell, pilot.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Goto, cell)));
        for (int i = 0; i < 600 && pilot.Position != cell; i++) yield return false;
        if (pilot.Position != cell) throw new InvalidOperationException("Pilot did not reach " + cell);
    }

    private void CheckOccupant(Context c, Map map, string stage)
    {
        var pilot = map.mapPawns.FreeColonistsSpawned.Single(p => p.thingIDNumber == pilotId);
        if (pilot.Position != stranded || !stranded.WalkableBy(map, pilot))
            throw new InvalidOperationException("Unsafe landing at " + stage);
        c.Check(stage + " original pilot safe", !pilot.Dead && stranded.GetTerrain(map) == ABDefOf.AB_TemporaryBridge
            && pilot.pather.TryRecoverFromUnwalkablePosition() && pilot.Position == stranded);
    }

    private static void LogWork(Context c, Pawn p, IntVec3 cell) =>
        c.Event("work", new { tick = c.Tick, job = p.CurJob?.ToString(), at = p.Position.ToString(),
            things = cell.GetThingList(p.Map).Select(t => t.ToString()).ToArray(),
            progress = cell.GetThingList(p.Map).OfType<Frame>().FirstOrDefault()?.workDone });

    private static IEnumerable<bool> Construct(Context c, Map map, Pawn pilot, BuildableDef def, IntVec3 cell)
    {
        var stuff = def is ThingDef ? ThingDefOf.Steel : null;
        var report = GenConstruct.CanPlaceBlueprintAt(def, cell, Rot4.North, map, stuffDef: stuff);
        c.Check("place " + def.defName, report.Accepted, new { report.Reason });
        if (!report.Accepted) throw new InvalidOperationException(report.Reason);
        GenConstruct.PlaceBlueprintForBuild(def, cell, map, Rot4.North, Faction.OfPlayer, stuff);
        bool supplied = false;
        for (int i = 0; i < 3000; i++)
        {
            if (cell.GetEdifice(map)?.def == def || cell.GetTerrain(map) == def)
            {
                c.Check("paid for " + def.defName, supplied);
                yield break;
            }
            if (cell.GetThingList(map).OfType<Frame>().FirstOrDefault(f => f.def.entityDefToBuild == def) is Frame frame
                && frame.IsCompleted() && frame.resourceContainer.TotalStackCountOfDef(ThingDefOf.Steel)
                    == (def is ThingDef link ? link.costStuffCount : 14))
                supplied = true;
            if (i % 100 == 0) LogWork(c, pilot, cell);
            if (pilot.CurJob?.playerForced != true && i % 5 == 0)
            {
                var plan = cell.GetThingList(map).FirstOrDefault(t => t.def.entityDefToBuild == def);
                if (plan != null && pilot.CurJob?.targetA.Thing != plan && pilot.CurJob?.targetB.Thing != plan)
                {
                    string name = plan is Blueprint ? "ConstructDeliverResourcesToBlueprints"
                        : ((Frame)plan).IsCompleted() ? "ConstructFinishFrames" : "ConstructDeliverResourcesToFrames";
                    var giver = (WorkGiver_Scanner)c.Def<WorkGiverDef>(name).Worker;
                    var job = giver.JobOnThing(pilot, plan, true);
                    if (job != null)
                    {
                        job.workGiverDef = giver.def;
                        c.Check("ordered " + name, pilot.jobs.TryTakeOrderedJob(job));
                    }
                }
            }
            yield return false;
        }
        throw new InvalidOperationException("Timed out building " + def);
    }

    private void CheckBuild(Context c, Map map, string stage)
    {
        if (environment) CheckRooms(c, map, stage);
        c.Check(stage + " both directions", built.Count == 2);
        var bands = ABBands.CompOf(map);
        foreach (var site in built)
        {
            c.Check(stage + " connected " + site.id, site.source.GetEdifice(map) is Building_ABStairs2 link
                && link.thingIDNumber == site.id && link.Counterparts.Single().Position == site.end
                && site.end.Walkable(map) && site.target.GetEdifice(map) == null
                && site.target.GetTerrain(map) == (Layers ? TerrainDefOf.Vacstone_RoughHewn : c.Def<TerrainDef>("HeavyBridge")));
            if (!environment && stage == "reload")
            {
                var source = (Building_ABStairs2)site.source.GetEdifice(map);
                var footprint = source.Counterparts.Single().OccupiedRect();
                var terrain = site.target.GetTerrain(map);
                source.Destroy();
                c.Check("removed only landing " + site.id,
                    footprint.Cells.All(x => x.GetEdifice(map) == null && (bands.BandOf(x) > bands.BandOf(site.source)
                        ? ABBands.IsRooftop(x.GetTerrain(map)) : x.GetTerrain(map) == TerrainDefOf.Space))
                    && site.target.GetTerrain(map) == terrain);
            }
        }
    }

    private static void CheckDesignator(Context c, Map map, ThingDef up, IntVec3 origin, IntVec3 far)
    {
        var manager = Find.DesignatorManager;
        if (Find.CurrentMap != map || manager.SelectedDesignator != null)
            throw new InvalidOperationException("Expected the station map with no active designator");
        var build = new Designator_Build(up);
        var worker = up.PlaceWorkers.OfType<PlaceWorker_ABLinkApproach>().Single();
        var rot = up.defaultPlacingRot;
        var grid = map.terrainGrid;
        var source = grid.TerrainAt(origin);
        var landing = grid.TerrainAt(far);
        var marsh = c.Def<TerrainDef>("MarshyTerrain");
        bool fogged = far.Fogged(map);

        // Only vanilla's check of the near end depends on the material.
        void Switch(string label, bool steelBuilds)
        {
            ABLinkLanding.InvalidatePlacementCache();
            int frame = Time.frameCount;
            void Preview(ThingDef stuff, bool expected, string step)
            {
                build.SetStuffDef(stuff);
                bool vanilla = GenConstruct.CanBuildOnTerrain(up, origin, map, rot, stuffDef: stuff);
                var preview = worker.AllowsPlacing(up, origin, rot, map);
                var designate = build.CanDesignateCell(origin);
                c.Check(label + " " + step + " " + stuff.defName, Time.frameCount == frame && manager.SelectedDesignator == build
                    && build.StuffDef == stuff && vanilla == expected && preview.Accepted
                    && designate.Accepted == vanilla,
                    new { vanilla, preview = preview.Accepted, designate = designate.Accepted, designate.Reason });
            }
            Preview(ThingDefOf.Steel, steelBuilds, "initial");
            Preview(ThingDefOf.WoodLog, true, "switch");
            Preview(ThingDefOf.Steel, steelBuilds, "return");
        }

        try
        {
            manager.Select(build);
            map.fogGrid.Unfog(far);
            grid.SetTerrain(far, marsh);
            Switch("destination marshy preview", true);
            grid.SetTerrain(far, TerrainDefOf.Soil);
            grid.SetTerrain(origin, marsh);
            Switch("source marshy preview", false);
        }
        finally
        {
            manager.Deselect();
            grid.SetTerrain(origin, source);
            grid.SetTerrain(far, landing);
            if (fogged) map.fogGrid.Refog(CellRect.SingleCell(far));
            ABLinkLanding.InvalidatePlacementCache();
        }
    }

    private static void CheckSupport(Context c, Map map, ABBandMap bands, IntVec3 origin)
    {
        var grid = map.terrainGrid;
        var original = grid.TerrainAt(origin);
        var roofed = CellRect.CenteredOn(origin, 3).Cells.Where(x => x.Roofed(map)).ToHashSet();
        var stairs = c.Def<ThingDef>("AB2_StairsUp");
        var up = c.Def<ThingDef>("AB2_LadderUp");
        var down = c.Def<ThingDef>("AB2_LadderDown");
        LandingReport Landing(ThingDef def, bool throughFog = true) =>
            ABLinkLanding.Check(map, def, origin, Rot4.North, throughFog, null, Faction.OfPlayer);
        bool Allowed(ThingDef def, bool throughFog = true) => Landing(def, throughFog).Ok;

        // Vanilla decides whether the near end can stand here. The landing check doesn't look at it.
        void CheckSource(string label, bool vanilla)
        {
            foreach (var link in new[] { up, down })
            {
                ABLinkLanding.InvalidatePlacementCache();
                var report = GenConstruct.CanPlaceBlueprintAt(link, origin, Rot4.North, map, stuffDef: ThingDefOf.Steel);
                c.Check(label + " " + link.defName, report.Accepted == vanilla && Allowed(link),
                    new { report.Accepted, report.Reason, landing = Landing(link).Reason.ToString() });
            }
        }
        void CheckFoundation(TerrainDef foundation, bool vanilla)
        {
            grid.SetFoundation(origin, foundation);
            CheckSource("foundation " + foundation, vanilla);
            grid.RemoveFoundation(origin, false);
        }
        bool CanPlaceStairs()
        {
            ABLinkLanding.InvalidatePlacementCache();
            return GenConstruct.CanPlaceBlueprintAt(stairs, origin, Rot4.North, map, stuffDef: ThingDefOf.Steel).Accepted;
        }

        var edge = GenAdj.OccupiedRect(origin, Rot4.North, stairs.Size).Cells.Single(x => x != origin);
        grid.SetTerrain(edge, TerrainDefOf.Space);
        c.Check("unsupported second stair cell", !CanPlaceStairs());
        grid.SetTerrain(edge, original);
        grid.SetTerrain(origin, TerrainDefOf.Soil);
        c.Check("soil at source", grid.BaseTerrainAt(origin) == TerrainDefOf.Soil);
        CheckSource("soil", true);
        c.Check("player can place steel stairs on soil", CanPlaceStairs());
        grid.SetTerrain(edge, original);
        foreach (var terrain in new[] { TerrainDefOf.Vacstone_Rough, TerrainDefOf.Vacstone_RoughHewn,
            TerrainDefOf.Vacstone_Rough.smoothedTerrain, TerrainDefOf.OrbitalPlatform, TerrainDefOf.MechanoidPlatform })
        {
            grid.SetTerrain(origin, terrain);
            CheckSource("supported " + terrain, true);
            grid.SetTerrain(origin, TerrainDefOf.MetalTile);
            CheckSource("floored " + terrain, true);
        }
        grid.SetTerrain(origin, TerrainDefOf.Space);
        CheckSource("bare space", false);
        CheckFoundation(TerrainDefOf.Substructure, true);
        grid.SetFoundation(origin, TerrainDefOf.Substructure);
        grid.SetTerrain(origin, TerrainDefOf.MetalTile);
        c.Check("floor covers substructure", grid.FoundationAt(origin).IsSubstructure
            && grid.TerrainAt(origin) == TerrainDefOf.MetalTile);
        CheckSource("floored substructure", true);
        grid.RemoveTopLayer(origin, false);
        grid.RemoveFoundation(origin, false);
        grid.SetTerrain(origin, TerrainDefOf.Space);
        CheckFoundation(c.Def<TerrainDef>("Bridge"), false);
        CheckFoundation(c.Def<TerrainDef>("HeavyBridge"), true);
        CheckFoundation(c.Def<TerrainDef>("AncientHeavyBridge"), true);
        grid.SetTerrain(origin, c.Def<TerrainDef>("AB_RoofSurface"));
        CheckSource("modded rooftop", true);
        grid.SetTerrain(origin, original);

        // The link makes its own landing, so what is there doesn't matter.
        var far = bands.Translate(origin, bands.BandOf(origin) + 1);
        foreach (var terrain in new[] { TerrainDefOf.Soil, c.Def<TerrainDef>("Mud"), TerrainDefOf.Space })
        {
            grid.SetTerrain(far, terrain);
            c.Check("destination " + terrain, Allowed(up));
        }
        CheckDesignator(c, map, up, origin, far);
        grid.SetTerrain(far, c.Def<TerrainDef>("MarshyTerrain"));

        void RemoveAddedRoof(IEnumerable<IntVec3> below)
        {
            foreach (var x in below) if (!roofed.Contains(x)) map.roofGrid.SetRoof(x, null);
        }

        void CheckOrphan(ThingDef sourceStuff, ThingDef endStuff)
        {
            var orphan = (Building_ABStairs2)ThingMaker.MakeThing(down, endStuff);
            orphan.SetFactionDirect(Faction.OfPlayer);
            // Spawn a lone end without letting it create its own partner.
            var spawning = AccessTools.Field(typeof(Building_ABStairs2), "counterpartInSpawn");
            var previous = spawning.GetValue(null);
            try
            {
                spawning.SetValue(null, orphan);
                GenSpawn.Spawn(orphan, far, map, Rot4.North);
            }
            finally
            {
                spawning.SetValue(null, previous);
            }
            var ladder = (Building_ABStairs2)ThingMaker.MakeThing(up, sourceStuff);
            ladder.SetFactionDirect(Faction.OfPlayer);
            var report = ABLinkLanding.Check(map, up, origin, Rot4.North, true, ladder, Faction.OfPlayer);
            GenSpawn.Spawn(ladder, origin, map, Rot4.North);
            bool adopted = ladder.Counterparts.SingleOrDefault() == orphan
                && orphan.Counterparts.SingleOrDefault() == ladder;
            c.Check("destination marshy soil orphan " + sourceStuff.defName + " to " + endStuff.defName,
                orphan.Spawned && orphan.Stuff == endStuff && ladder.Spawned
                && report.Ok && adopted,
                new { landing = report.Reason.ToString(), adopted });
            ladder.Destroy();
            if (orphan.Spawned)
                orphan.Destroy();
            RemoveAddedRoof(new[] { origin });
            grid.SetTerrain(far, c.Def<TerrainDef>("MarshyTerrain"));
        }
        CheckOrphan(ThingDefOf.Steel, ThingDefOf.WoodLog);
        CheckOrphan(ThingDefOf.WoodLog, ThingDefOf.Steel);

        grid.SetTerrain(far, TerrainDefOf.Soil);
        var counterpart = ABLinkLanding.CounterpartDefFor(stairs);
        var second = GenAdj.OccupiedRect(far, Rot4.East, counterpart.Size).Cells.Single(x => x != far);
        LandingReport East(bool throughFog) =>
            ABLinkLanding.Check(map, stairs, origin, Rot4.East, throughFog, null, Faction.OfPlayer);
        map.fogGrid.Unfog(far);
        map.fogGrid.Unfog(second);
        grid.SetTerrain(second, TerrainDefOf.Space);
        var plan = GenConstruct.PlaceBlueprintForBuild(c.Def<TerrainDef>("HeavyBridge"), second, map,
            Rot4.North, Faction.OfPlayer, null);
        c.Check("mixed landing protects terrain plan", plan.Spawned && East(true).Reason == LandingBlock.Protected);
        plan.Destroy(DestroyMode.Cancel);
        c.Check("mixed landing accepted", East(true).Ok);
        var linkThing = ThingMaker.MakeThing(stairs, ThingDefOf.Steel);
        linkThing.SetFaction(Faction.OfPlayer);
        var source = (Building_ABStairs2)GenSpawn.Spawn(linkThing, origin, map, Rot4.East);
        var end = source.Counterparts.Single();
        c.Check("mixed landing adds a rooftop only where it is open", end.def == counterpart && end.Stuff == linkThing.Stuff
            && end.Rotation == Rot4.East && end.Position == far && far.GetTerrain(map) == TerrainDefOf.Soil
            && ABBands.IsRooftop(second.GetTerrain(map)));
        source.Destroy();
        c.Check("mixed landing keeps the soil and rooftop", end.Destroyed && far.GetTerrain(map) == TerrainDefOf.Soil
            && ABBands.IsRooftop(second.GetTerrain(map)));
        RemoveAddedRoof(GenAdj.OccupiedRect(origin, Rot4.East, stairs.Size));
        grid.SetTerrain(second, TerrainDefOf.Space);
        grid.SetTerrain(far, TerrainDefOf.Space);
        grid.SetFoundation(far, TerrainDefOf.Substructure);
        c.Check("destination substructure", Allowed(up));
        grid.SetTerrain(far, TerrainDefOf.MetalTile);
        c.Check("destination floored substructure", Allowed(up));
        grid.RemoveTopLayer(far, false);
        grid.RemoveFoundation(far, false);
        var elevator = c.Def<ThingDef>("AB2_Elevator");
        c.Check("clear shaft", Allowed(elevator));
        // Rock over bare Space would be moved to the ground floor, so lay its terrain first as asteroid generation does.
        grid.SetTerrain(far, ThingDefOf.Vacstone.building.naturalTerrain);
        var obstruction = GenSpawn.Spawn(ThingDefOf.Vacstone, far, map);
        c.Check("rock at the landing is dug out, not refused", Allowed(up, false) && Allowed(up) && Allowed(elevator));
        obstruction.Destroy();
        grid.SetTerrain(far, TerrainDefOf.Space);
        var column = c.Def<ThingDef>("AB_ColumnPower");
        c.Check("column on platform only", GenConstruct.CanPlaceBlueprintAt(column, origin, Rot4.North, map).Accepted
            && !GenConstruct.CanPlaceBlueprintAt(column, far, Rot4.North, map).Accepted);
    }


    private static void CheckInset(Context c, Map map, CellRect surface)
    {
        var validate = AccessTools.Method(typeof(Designator_MoveGravship), "IsValidCell");
        AcceptanceReport At(int z) => (AcceptanceReport)validate.Invoke(null, new object[] { new IntVec3(25, 0, z), map });
        foreach (int edge in new[] { surface.minZ, surface.maxZ })
        {
            var report = At(edge);
            c.Check("manual landing inset " + edge, !report.Accepted && report.Reason == At(0).Reason
                && At(edge == surface.minZ ? edge + 1 : edge - 1).Accepted, new { edge, report.Reason });
        }
    }

    private void CheckLayers(Context c, Map map, ABBandMap bands, string stage)
    {
        TerrainDef rock = ThingDefOf.Vacstone.building.naturalTerrain;
        TerrainDef Expected(IntVec3 cell) => mined.Contains(cell) ? ThingDefOf.Vacstone.building.leaveTerrain : rock;
        var surface = bands.RectOfBand(bands.surfaceBand);
        foreach (int direction in new[] { -1, 1 })
        {
            int previous = surface.Cells.Count(x => map.terrainGrid.BaseTerrainAt(x) == rock);
            for (int band = bands.surfaceBand + direction; bands.BandExists(band); band += direction)
            {
                int count = 0;
                int invalid = 0;
                foreach (var cell in bands.RectOfBand(band))
                {
                    var things = cell.GetThingList(map);
                    if (cell.GetTerrain(map) == TerrainDefOf.Space)
                    {
                        if (things.Count != 0 || cell.Roofed(map))
                            invalid++;
                        continue;
                    }
                    // A ledge or a wall top over the floor below, or what a link up left.
                    if (ABBands.IsRooftop(cell.GetTerrain(map)) || cell.GetTerrain(map) == ABDefOf.AB_WallTop)
                        continue;
                    count++;
                    var nearer = bands.Translate(cell, band - direction);
                    bool intact = things.Count == 1 && things[0] is Mineable && things[0].def == ThingDefOf.Vacstone;
                    if (cell.GetTerrain(map) != Expected(cell) || cell.GetRoof(map) != RoofDefOf.RoofRockThin
                        || map.terrainGrid.BaseTerrainAt(nearer) != Expected(nearer)
                        || (mined.Contains(cell) ? cell.GetEdifice(map) != null : !intact))
                        invalid++;
                }
                int level = band - bands.surfaceBand;
                c.Check(stage + " asteroid level " + level, invalid == 0 && count < previous && count > 0
                    && (stage == "generated" || counts[level] == count), new { previous, level, count, invalid });
                counts[level] = count;
                previous = count;
            }
        }
    }

    // Exercise the vanilla mining hits and final yield without requiring
    // stairs, pathing or a mining schedule on an otherwise sealed floor.
    private void Mine(Context c, Map map, ABBandMap bands)
    {
        var pilot = map.mapPawns.AllPawnsSpawned.Single(p => p.thingIDNumber == pilotId);
        var driver = new JobDriver_Mine { pawn = pilot };
        var hit = AccessTools.Method(typeof(JobDriver_Mine), "DoDamage");
        var toil = new Verse.AI.Toil { actor = pilot };
        foreach (int level in new[] { -1, 1 })
        {
            var cell = bands.RectOfBand(bands.BandForLevel(level)).Cells.First(x => x.GetEdifice(map) is Mineable
                && GenAdj.CardinalDirections.All(d => (x + d).GetEdifice(map) is Mineable));
            var wall = cell.GetEdifice(map);
            for (int i = 0; i < 100 && wall.Spawned; i++)
                hit.Invoke(driver, new object[] { wall, toil, pilot, cell });
            c.Check("mined " + level, wall.Destroyed && cell.GetEdifice(map) == null, new { level, cell = cell.ToString() });
            mined.Add(cell);
        }
    }

    private static object Choice(Building_GravEngine engine)
    {
        var type = AccessTools.TypeByName("AsAboveSoBelow.ABGravshipFloors");
        var choices = AccessTools.Field(type, "Choices").GetValue(null);
        object[] args = { engine, null };
        AccessTools.Method(choices.GetType(), "TryGetValue").Invoke(choices, args);
        return args[1];
    }

    private bool propulsion;
    private int pictureFrames;
    private int upperConsole, upperTank, upperShield, upperPower, chargeFrames;
    private CompGravshipShieldGenerator shield;
    private static readonly IntVec3 ShieldOffset = new(5, 0, 3);
    private float remainingFuel;
    private static readonly IntVec3 ThrusterOffset = new(2, 0, -4);
    private static readonly IntVec3 ConsoleOffset = new(0, 0, 3);
    private static readonly IntVec3 TankOffset = new(2, 0, 0);
    private int upperThruster, stationary;
    private IntVec3 pad, wingCell;
    private static Thing mountain;
    private static IntVec3 margin;
    private static bool seeded;

    private void CheckShortTrip(Context c)
    {
        bool invoked = false, returned = false;
        ABMod.Settings.upperLevels = 0;
        if (existing)
        {
            var tile = Enumerable.Range(0, Find.WorldGrid.TilesCount).Select(i => new PlanetTile(i))
                .First(t => t != destination && !Find.WorldObjects.AnyWorldObjectAt(t)
                    && t.Tile.PrimaryBiome == BiomeDefOf.Desert && t.Tile.hilliness == Hilliness.Flat);
            var parent = SettleUtility.AddNewHome(tile, Faction.OfPlayer);
            var shortMap = GetOrGenerateMapUtility.GetOrGenerateMap(tile, new IntVec3(100, 1, 100), parent.def);
            Current.Game.CurrentMap = home;
            float original = engine.TotalFuel;
            SettlementProximityGoodwillUtility.CheckConfirmSettle(tile, () => invoked = true, () => returned = true, engine);
            c.Check("existing missing +1 returns before fuel", !invoked && returned && !ABBands.CompOf(shortMap).BandExists(2)
                && engine.TotalFuel == original && engine.Spawned && Choice(engine) == null);
            returned = false;
        }
        var request = Activator.CreateInstance(AccessTools.TypeByName("AsAboveSoBelow.ABGravshipFloors"),
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, null,
            new object[] { engine, 7, destination, (Action)(() => { }), (Action)(() => { }) }, null);
        Traverse.Create(request).Method("Prompt").GetValue();
        var tall = Find.WindowStack.Windows.OfType<Dialog_MessageBox>().Single(w => w.GetType().Name == "DestinationDialog");
        var controls = Traverse.Create(tall);
        c.Check("starts at the required eighth floor", controls.Field("above").GetValue<int>() == 7
            && controls.Field("below").GetValue<int>() == 0
            && controls.Field("allowMore").GetValue<bool>() && !ABMod.Settings.allowMoreFloors);
        tall.Close();
        SettlementProximityGoodwillUtility.CheckConfirmSettle(destination, () => invoked = true, () => returned = true, engine);
        var dialog = Find.WindowStack.Windows.OfType<Dialog_MessageBox>().Single(w => w.GetType().Name == "DestinationDialog");
        ABMod.Settings.upperLevels = InitialAbove;
        c.Check("minimum raised above settings", Traverse.Create(dialog).Field("above").GetValue<int>() == 1);
        Traverse.Create(dialog).Field("above").SetValue(0);
        dialog.buttonAAction();
        dialog.Close();
        c.Check("insufficient floors return before departure", !invoked && returned && Choice(engine) == null);
    }

    // Extend only the reservation geometry. Keep the transported ship unchanged.
    private static readonly CellRect Extension = new(7, -3, 26, 7);
    private static Thing surfaceRock, upperRock;
    private static IntVec3 lumpCell;
    private static bool surfaceSeeded, upperSeeded;

    private static void ExtendWing(GenStepParams parms)
    {
        var ship = parms.gravship;
        foreach (var cell in Extension.Cells) ship.Foundations.Add(cell, TerrainDefOf.Substructure);
        Traverse.Create(ship).Field("occupiedRects").GetValue<List<CellRect>>().Add(Extension);
    }

    private static void RestoreWing(GenStepParams parms)
    {
        var ship = parms.gravship;
        foreach (var cell in Extension.Cells) ship.Foundations.Remove(cell);
        Traverse.Create(ship).Field("occupiedRects").GetValue<List<CellRect>>().Remove(Extension);
    }

    private static void SeedLump(Map map, IntVec3 root, HashSet<IntVec3> clearCells, GravshipPlacementUtility.ClearMode mode)
    {
        if (mode != GravshipPlacementUtility.ClearMode.NaturalRockOnly || surfaceRock != null) return;
        // Every native lump is a subset of the first 2 * size radial cells.
        int reach = GenRadial.RadialPattern.Take(2 * 180).Max(c => Math.Abs(c.x));
        var offset = clearCells.First(c => c.x > Wing.x + 2 + reach && !Extension.ExpandedBy(2).Contains(c)
            && (root + c).GetEdifice(map) == null);
        lumpCell = root + offset;
        surfaceRock = GenSpawn.Spawn(ThingDefOf.Sandstone, lumpCell, map);
        map.roofGrid.SetRoof(lumpCell, RoofDefOf.RoofRockThick);
        surfaceSeeded = surfaceRock.Spawned && lumpCell.GetRoof(map) == RoofDefOf.RoofRockThick;
    }

    private static bool checkingRooms, originalRooms, roomsRestored, roomsEnabled;
    private static int rockPasses;

    private static void BeginRoomCheck(Map map)
    {
        originalRooms = map.regionAndRoomUpdater.Enabled;
        checkingRooms = roomsEnabled = true;
        rockPasses = 0;
    }

    private static void ObserveRockPass(Map map, GravshipPlacementUtility.ClearMode mode)
    {
        if (!checkingRooms || mode != GravshipPlacementUtility.ClearMode.NaturalRockOnly) return;
        rockPasses++;
        roomsEnabled &= map.regionAndRoomUpdater.Enabled;
    }

    private static void EndRoomCheck(Map map)
    {
        checkingRooms = false;
        roomsRestored = map.regionAndRoomUpdater.Enabled == originalRooms;
    }

    private static void SeedMountain(Map map, ABBandMap bands)
    {
        var marker = map.listerThings.AllThings.OfType<GravshipLandingMarker>().Single();
        var cell = bands.Translate(marker.Position, bands.surfaceBand + 1) + Wing;
        if (surfaceRock != null)
        {
            var other = bands.Translate(lumpCell, bands.surfaceBand + 1);
            map.terrainGrid.SetTerrain(other, TerrainDefOf.Sand);
            upperRock = GenSpawn.Spawn(ThingDefOf.Sandstone, other, map);
            map.roofGrid.SetRoof(other, RoofDefOf.RoofRockThick);
            upperSeeded = upperRock.Spawned && other.GetRoof(map) == RoofDefOf.RoofRockThick;
        }
        margin = cell + IntVec3.East * 2;
        map.terrainGrid.SetTerrain(margin, TerrainDefOf.Sand);
        mountain = GenSpawn.Spawn(ThingDefOf.Sandstone, margin, map);
        map.roofGrid.SetRoof(margin, RoofDefOf.RoofRockThick);
        map.roofGrid.SetRoof(cell, RoofDefOf.RoofRockThick);
        seeded = mountain.Spawned && mountain.Position == margin && margin.Roofed(map) && cell.Roofed(map);
    }

    private IEnumerable<bool> Land(Context c, Map map)
    {
        var bands = ABBands.CompOf(map);
        if (!existing)
            c.Check("deferred rock clearance enables and restores room updates", rockPasses > 0 && roomsEnabled && roomsRestored,
                new { originalRooms, rockPasses, roomsEnabled, roomsRestored });
        var move = Find.GravshipController.MoveDesignator();
        var marker = move.marker;
        manifest?.Packed(c, marker.gravship);
        if (propulsion)
        {
            var ship = marker.gravship;
            var thrust = ship.Thrusters.Single().TryGetComp<CompGravshipThruster>();
            var tank = ship.Things.Single(t => t.thingIDNumber == upperTank).TryGetComp<CompRefuelable>();
            var generator = ship.Things.Single(t => t.thingIDNumber == upperShield);
            c.Check("packed shield retains power", ship.PoweredOn[generator]
                && ship.ConnectParents[generator].thingIDNumber == upperPower);
            c.Check("upper equipment powered flight", ship.PilotConsole.thingIDNumber == upperConsole
                && thrust.parent.thingIDNumber == upperThruster
                && ship.launchDirection == (secondLeg ? console.parent.Rotation.AsIntVec3 : IntVec3.North) * thrust.Props.directionInfluence
                && tank.Fuel == remainingFuel && tank.Fuel < fuel,
                new { upperThruster, upperConsole, upperTank, direction = ship.launchDirection.ToString(), tank.Fuel, remainingFuel });
        }
        if (secondLeg)
        {
            c.Check("second marker keeps heading", marker.Spawned && marker.gravship.Engine == engine
                && marker.GravshipRotation == Rot4.North && marker.gravship.Foundations.Count == 250);
            yield break;
        }
        if (pairedStairs) CheckStairPair(c, marker.gravship.Things, "arrival");
        passengers?.Packed(marker.gravship, "arrival");
        var surface = bands.RectOfBand(bands.surfaceBand);
        if (target != "ground")
        {
            var root = marker.Position;
            var upper = bands.Translate(root, bands.surfaceBand + 1);
            var orbital = move.CanDesignateCell(root);
            c.Check("orbit anchor and blocker", marker.Spawned && bands.surfaceBand == DestinationBelow && surface.Contains(root)
                && map.landingBlockers.Any(r => r.Contains(upper)) && !move.CanDesignateCell(upper).Accepted,
                new { orbital.Reason, cell = upper.ToString(), terrain = upper.GetTerrain(map).defName,
                    ordinary = GenConstruct.CanBuildOnTerrain(TerrainDefOf.Substructure, upper, map, Rot4.North) });
            if (target == "open")
                c.Check("manual all space", !orbital.Accepted && orbital.Reason == "GravshipMustBeConnectedToLand".Translate().Resolve());
            map.roofGrid.SetRoof(upper + Wing, RoofDefOf.RoofRockThick);
            press = "ConfirmLandGravship".Translate();
            for (int n = 0; n < 6; n++) yield return true;
            c.Check("orbit upper obstruction", press == null && marker.Spawned && !engine.Spawned);
            map.roofGrid.SetRoof(upper + Wing, null);
            ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(c.Output, "orbit.png"));
            for (int n = 0; n < 5; n++) yield return true;
            yield break;
        }
        if (!existing)
        {
            // Give the ship a seventh upper deck. Without a choice, it alone goes past the usual limit.
            var deck = new IntVec3(0, 7, 0);
            marker.gravship.Foundations.Add(deck, TerrainDefOf.Substructure);
            var plan = Traverse.Create(AccessTools.Method("AsAboveSoBelow.ABGravshipFloors:LayoutFor")
                .Invoke(null, new object[] { marker.gravship, destination, map.Size }));
            marker.gravship.Foundations.Remove(deck);
            c.Check("eighth floor only without a choice", plan.Field("bandCount").GetValue<int>() == 8
                && plan.Field("surfaceBand").GetValue<int>() == 0);
        }
        if (outpost != null) CheckOutpost(c, map, bands);
        // Vanilla keeps this list and walks it by the area of the whole map.
        c.Check("random cell order covers every floor", map.cellsInRandomOrder.GetAll().Count == map.Area);
        c.Check("native destination", marker.gravship.Engine == engine && marker.Spawned != existing
            && bands.surfaceBand == 1 && bands.bandHeight == map.Size.x && (outpost != null || map.Size.x == 150) && bands.BandExists(2));
        if (!existing)
        {
            pad = marker.Position;
            if (c.Parameter("longWing", "false") == "true")
            {
                var other = bands.Translate(lumpCell, 2);
                c.Check("native surface lump clears rock and roof", surfaceSeeded && surfaceRock.Destroyed
                    && !lumpCell.Roofed(map), new { offset = (lumpCell - pad).ToString() });
                c.Check("surface lump preserves upper rock and roof", upperSeeded && upperRock.Spawned
                    && other.GetEdifice(map) == upperRock && other.GetRoof(map) == RoofDefOf.RoofRockThick,
                    new { rock = upperRock?.Spawned, roof = other.GetRoof(map)?.defName, cell = other.ToString() });
            }
            c.Check("generated upper mountain cleared through second cell", seeded && mountain.Destroyed
                && mountain.Position == margin && margin.GetEdifice(map) == null && !margin.Roofed(map)
                && !(bands.Translate(pad, 2) + Wing).Roofed(map), new { rock = mountain.Position.ToString(), expected = margin.ToString() });
        }
        var above = bands.Translate(pad, 2);
        var roof = above + Wing;
        if (existing)
        {
            var refused = move.CanDesignateCell(pad);
            c.Check("existing roof preserved", roof.Roofed(map) && !refused.Accepted && refused.Reason.Contains("+1"),
                new { refused.Reason });
            map.roofGrid.SetRoof(roof, null);
        }
        c.Check("ordinary air still rejects construction", roof.GetTerrain(map) == ABDefOf.AB_OpenAir
            && !GenConstruct.CanBuildOnTerrain(TerrainDefOf.Substructure, roof, map, Rot4.North));
        if (!existing)
        {
            map.roofGrid.SetRoof(roof, RoofDefOf.RoofRockThick);
            press = "ConfirmLandGravship".Translate();
            for (int n = 0; n < 6; n++) yield return true;
            c.Check("automatic marker cannot bypass obstruction", press == null && marker.Spawned
                && Find.GravshipController.LandingAreaConfirmationInProgress && !engine.Spawned);
            map.roofGrid.SetRoof(roof, null);
            press = "DesignatorMoveGravship".Translate();
            for (int n = 0; n < 6; n++) yield return true;
        }
        c.Check("native move designator selected", Find.DesignatorManager.SelectedDesignator == move);
        foreach (var rot in Rot4.AllRotations)
        {
            marker.GravshipRotation = rot;
            var adjusted = Traverse.Create(move).Method("GetSizeRotAdjustedCell", pad).GetValue<IntVec3>();
            var anchor = PrefabUtility.GetRoot(adjusted, marker.gravship.Bounds.Size, rot);
            var upper = bands.Translate(anchor, 2) + PrefabUtility.GetAdjustedLocalPosition(Wing, rot);
            var good = move.CanDesignateCell(pad);
            map.roofGrid.SetRoof(upper, RoofDefOf.RoofRockThick);
            var bad = move.CanDesignateCell(pad);
            map.roofGrid.SetRoof(upper, null);
            var shadow = bands.Translate(upper, 1);
            map.roofGrid.SetRoof(shadow, RoofDefOf.RoofConstructed);
            var underneath = move.CanDesignateCell(pad);
            map.roofGrid.SetRoof(shadow, null);
            if (propulsion)
            {
                var exhaust = new List<IntVec3>();
                var thrust = marker.gravship.Thrusters.Single().TryGetComp<CompGravshipThruster>();
                thrust.Props.GetExclusionZone(PrefabUtility.GetAdjustedLocalPosition(ThrusterOffset, rot), rot, ref exhaust);
                c.Check("upper exhaust preview " + rot.AsInt, exhaust.ToHashSet().SetEquals(marker.ThrusterCells));
            }
            c.Check("manual rotation " + rot.AsInt, good.Accepted && underneath.Accepted && !bad.Accepted && bad.Reason.Contains("+1")
                && marker.GravshipCells.Count() == 178 && marker.GravshipCells.All(x => x.y == 0)
                && marker.ThrusterCells.All(x => x.y == 0) && marker.gravship.ThrusterPlacements.Any(x =>
                    x.Key.thingIDNumber == upperThruster && x.Value.local.y == 1 && x.Value.rotation == rot)
                && !move.CanDesignateCell(above).Accepted && !move.CanDesignateCell(surface.Min).Accepted
                && !move.CanDesignateCell(surface.Max).Accepted,
                new { good = good.Reason, bad = bad.Reason, upper = upper.ToString(), count = marker.GravshipCells.Count(),
                    exhaust = string.Join(",", marker.gravship.ThrusterPlacements.Select(x => $"{x.Key.thingIDNumber} {x.Value.local}")),
                    off = move.CanDesignateCell(above).Reason });
        }
        marker.GravshipRotation = new Rot4(int.Parse(c.Parameter("rotation", "0")));
        var report = move.CanDesignateCell(pad);
        if (!report.Accepted) throw new Exception(report.Reason);
        move.DesignateSingleCell(pad);
        wingCell = marker.Position + PrefabUtility.GetAdjustedLocalPosition(Wing, marker.GravshipRotation);
        stationary = GenSpawn.Spawn(ThingDefOf.Silver, wingCell, map).thingIDNumber;
        CameraJumper.TryJump(marker);
        for (int n = 0; n < 12; n++) yield return true;
        ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(c.Output, "marker.png"));
        for (int n = 0; n < 4; n++) yield return true;
        if (existing && c.Parameter("abort", "false") == "true")
        {
            // The first attempt leaves out the upper deck. Even a ship with one deck chooses its floors.
            var upper = marker.gravship.Foundations.Where(f => f.Key.y != 0).ToList();
            for (int attempt = ask ? -1 : 1; attempt < 2; attempt++)
            {
                if (attempt < 0) upper.ForEach(f => marker.gravship.Foundations.Remove(f.Key));
                press = "AbortLandGravship".Translate();
                for (int n = 0; n < 5; n++) yield return true;
                press = "Confirm".Translate();
                for (int n = 0; n < 5; n++) yield return true;
                var prompt = Find.WindowStack.Windows.OfType<Dialog_MessageBox>().SingleOrDefault(w => w.GetType().Name == "DestinationDialog");
                if (ask)
                    c.Check("abort selector before redirect " + attempt, marker.Spawned && Find.GravshipController.landingMap == map
                        && marker.gravship.destinationTile == destination && Traverse.Create(prompt).Field("minimum").GetValue<int>() == (attempt < 0 ? 0 : 1));
                else
                    c.Check("abort without selector", prompt == null);
                if (attempt < 1)
                {
                    press = "GoBack".Translate();
                    for (int n = 0; n < 6; n++) yield return true;
                    if (attempt < 0) upper.ForEach(f => marker.gravship.Foundations.Add(f.Key, f.Value));
                    c.Check("abort cancellation retains marker", marker.Spawned && Find.GravshipController.landingMap == map
                        && marker.gravship.destinationTile == destination && Choice(engine) == null);
                }
                else
                {
                    if (ask)
                    {
                        press = "−";
                        for (int n = 0; n < 6; n++) yield return true;
                        ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(c.Output, "redirect.png"));
                        press = "Confirm".Translate();
                    }
                    for (int n = 0; n < 10; n++) yield return true;
                    destination = marker.gravship.destinationTile;
                    var redirect = Current.Game.FindMap(destination);
                    var next = Find.GravshipController.MoveDesignator().marker;
                    c.Check("confirmed redirect", destination != map.Tile && marker.Destroyed && next.Spawned
                        && next.Map == redirect && ABBands.CompOf(redirect).bandCount == 3);
                    wingCell = next.Position + Wing;
                    stationary = GenSpawn.Spawn(ThingDefOf.Silver, wingCell, redirect).thingIDNumber;
                }
            }
        }
    }

    private void CheckPropulsion(Context c, Building_GravEngine motor, Rot4 rotation, float expectedFuel, string stage)
    {
        var map = motor.Map;
        var bands = ABBands.CompOf(map);
        var upper = bands.Translate(motor.Position, bands.surfaceBand + 1);
        CompGravshipFacility Component(int id, IntVec3 offset)
        {
            var comp = motor.GravshipComponents.Single(x => x.parent.thingIDNumber == id);
            var pos = upper + PrefabUtility.GetAdjustedLocalPosition(offset, rotation);
            var facing = comp.parent.def.rotatable ? rotation : comp.parent.def.defaultPlacingRot;
            c.Check(stage + " linked " + comp.parent.def.defName, comp.engine == motor && comp.CanBeActive
                && comp.parent.Position == pos && comp.parent.Rotation == facing,
                new { id, expected = pos.ToString(), actual = comp.parent.Position.ToString(), comp.CanBeActive });
            return comp;
        }
        if (stage != "departure")
        {
            var generator = Component(upperShield, ShieldOffset).parent;
            var power = generator.TryGetComp<CompPowerTrader>();
            var charge = generator.TryGetComp<CompGravshipShieldGenerator>().currentHitPoints;
            c.Check(stage + " shield powered", power.PowerOn && power.connectParent?.parent.thingIDNumber == upperPower
                && charge > 0, new { upperShield, upperPower, charge, power.PowerOn });
        }
        var controls = (CompPilotConsole)Component(upperConsole, ConsoleOffset);
        var tank = Component(upperTank, TankOffset).parent.TryGetComp<CompRefuelable>();
        var thrust = (CompGravshipThruster)Component(upperThruster, ThrusterOffset);
        var exhaust = new List<IntVec3>();
        thrust.Props.GetExclusionZone(thrust.parent.Position, thrust.parent.Rotation, ref exhaust);
        var blocker = exhaust.Last();
        c.Check(stage + " upper equipment operational", motor.ValidSubstructureAt(controls.parent.InteractionCell)
            && tank.Fuel == expectedFuel && motor.TotalFuel == tank.Fuel && motor.MaxLaunchDistance > 0
            && motor.ValidSubstructureAt(bands.Translate(blocker, bands.surfaceBand)) && !thrust.Blocked,
            new { tank.Fuel, expectedFuel, motor.MaxLaunchDistance, blocker = blocker.ToString() });
        if (stage == "departure")
        {
            thrust.Breakdownable.DoBreakdown();
            c.Check("broken thruster prevents launch", !thrust.CanBeActive && motor.MaxLaunchDistance == 0
                && !motor.CanLaunch(controls).Accepted);
            thrust.Breakdownable.Notify_Repaired();
            c.Check("repaired thruster restores launch", motor.CanLaunch(controls).Accepted);
        }
        if (stage == "reload")
        {
            map.terrainGrid.SetFoundation(blocker, TerrainDefOf.Substructure);
            thrust.CompTickRare();
            c.Check("same deck exhaust blocked after reload", thrust.Blocked && !thrust.CanBeActive && motor.MaxLaunchDistance == 0);
            map.terrainGrid.RemoveFoundation(blocker, false);
            thrust.CompTickRare();
            c.Check("cleared exhaust restores thrust", !thrust.Blocked && thrust.CanBeActive && motor.MaxLaunchDistance > 0);
            tank.parent.DeSpawn();
            c.Check("removed upper tank disconnects", motor.TotalFuel == 0 && motor.MaxFuel == 0
                && !motor.GravshipComponents.Any(x => x.parent == tank.parent));
        }
    }

    private static readonly (string name, int level, int pan, float zoom, bool deck)[] DebrisViews =
    {
        ("surface", 0, 0, 13f, false),
        ("upper", 1, 0, 13f, false),
        ("returned", 0, 0, 13f, false),
        ("panned-surface", 0, 5, 13f, false),
        ("panned-upper", 1, 5, 13f, false),
        ("zoomed-surface", 0, 5, 19f, false),
        ("zoomed-upper", 1, 5, 19f, false),
        ("covered", 1, 0, 13f, true),
        ("uncovered", 1, 0, 13f, false),
    };
    private int debrisFrame, debrisMapId;
    private LayerSubMesh debrisProbe;
    private Vector3 debrisPoint;
    private float debrisParallax;
    private IntVec3 debrisCamera;
    private CellRect debrisDeck;
    private Vector3[] debrisVertices;
    private Color32[] debrisVisiblePixels;
    private HashSet<int> debrisMask;
    private HashSet<int> movedDebrisMask;
    private bool? debrisStrayLogging;

    private static Dictionary<LayerSubMesh, float> DebrisPieces(Map map) =>
        Traverse.Create(map.mapDrawer.GetGlobalLayer<MapDrawLayer_OrbitalDebris>())
            .Field("parallaxPer10CellLookup").GetValue<Dictionary<LayerSubMesh, float>>();

    private bool CheckOrbitalDebris(Context c, Map map)
    {
        const int framesPerView = 20;
        int step = debrisFrame / framesPerView;
        var bands = ABBands.CompOf(map);
        if (step == (bands.Banded ? DebrisViews.Length : 1))
        {
            if (debrisStrayLogging is bool previousLogging)
            {
                var replayed = DebrisPieces(map).Keys.Select(mesh => mesh.material.engineMaterial.DebugName)
                    .Where(ABStackedWaylith.StrayNames.Contains).ToArray();
                c.Check("lower floor captures exclude orbital debris", replayed.Length == 0, new { replayed });
                ABStackedWaylith.LogStrayNames = previousLogging;
                debrisStrayLogging = null;
            }
            return false;
        }

        Current.Game.CurrentMap = map;
        int surface = bands.surfaceBand, slot = bands.Banded ? bands.Slot : 0;
        var rect = bands.RectOfBand(surface);
        if (debrisFrame == 0)
        {
            c.Check("station debris fixture", map.Parent is Site && map.generatorDef.renderWorld
                && map.OrbitalDebris != null && (SurfaceOnly ? !bands.Banded : bands.BandExists(surface + 1)));
            if (bands.Banded)
            {
                debrisStrayLogging = ABStackedWaylith.LogStrayNames;
                ABStackedWaylith.LogStrayNames = true;
                ABStackedWaylith.StrayNames.Clear();
            }
            debrisMapId = map.uniqueID;
            var pieces = DebrisPieces(map);
            debrisVertices = pieces.Keys.SelectMany(mesh => mesh.verts).ToArray();
            foreach (var (mesh, parallax) in pieces.OrderBy(entry => entry.Value))
            {
                if (!mesh.finalized || mesh.disabled || mesh.verts.Count != 4)
                    continue;
                var centroid = mesh.verts.Aggregate(Vector3.zero, (sum, v) => sum + v) / mesh.verts.Count;
                var center = rect.CenterCell.ToVector3();
                var offset = centroid - center;
                offset.y = 0;
                var camera = (center + offset / (1f - parallax / 10f)).ToIntVec3();
                var deck = CellRect.CenteredOn(camera, 3);
                if (!rect.ContractedBy(3).Contains(camera) || !deck.Cells.All(cell =>
                    cell.GetTerrain(map) == TerrainDefOf.Space && (!bands.Banded ||
                        (cell + IntVec3.North * slot).GetTerrain(map) == TerrainDefOf.Space)))
                    continue;
                (debrisProbe, debrisPoint, debrisParallax, debrisCamera, debrisDeck) = (mesh, centroid, parallax, camera, deck);
                break;
            }
            c.Check("finalized debris over clear space", debrisProbe != null,
                new { pieces = pieces.Count, camera = debrisCamera.ToString(), debrisParallax });
            if (debrisProbe == null)
                throw new InvalidOperationException("No finalized debris over clear space at the station");
            foreach (var cell in debrisDeck)
            {
                map.fogGrid.Unfog(cell);
                if (bands.Banded) map.fogGrid.Unfog(cell + IntVec3.North * slot);
            }
        }

        var (name, level, pan, zoom, deckPlaced) = DebrisViews[step];
        int phase = debrisFrame++ % framesPerView;
        if (phase == 0)
        {
            if (bands.Banded) ABBandView.SetBand(map, surface + level, false);
            if (step >= 7)
                foreach (var cell in debrisDeck)
                    map.terrainGrid.SetTerrain(cell, deckPlaced ? TerrainDefOf.MetalTile : TerrainDefOf.Space);
        }
        var root = (debrisCamera + IntVec3.East * pan + IntVec3.North * (level * slot)).ToVector3Shifted();
        Find.CameraDriver.SetRootPosAndSize(root, zoom);
        Vector3 localCamera = Find.Camera.transform.position - rect.CenterCell.ToVector3();
        localCamera.y = 0;
        localCamera.z -= level * slot;
        var point = debrisPoint + localCamera * (debrisParallax / 10f) + Vector3.forward * (level * slot);
        string path = System.IO.Path.Combine(c.Output, $"debris-{name}");
        if (phase == 5) ScreenCapture.CaptureScreenshot(path + ".png");
        if (phase == 10)
        {
            debrisVisiblePixels = DebrisSample(path + ".png", point);
            debrisProbe.disabled = true;
        }
        if (phase == 14) ScreenCapture.CaptureScreenshot(path + "-masked.png");
        if (phase == framesPerView - 1)
        {
            var masked = DebrisSample(path + "-masked.png", point);
            debrisProbe.disabled = false;
            var changed = Enumerable.Range(0, masked.Length)
                .Where(i => ColorDistance(debrisVisiblePixels[i], masked[i]) >= 24).ToHashSet();
            if (step == 0) debrisMask = changed;
            int overlap = changed.Count(debrisMask.Contains);
            if (step is 3 or 5) movedDebrisMask = changed;
            Vector3 screen = Find.Camera.WorldToScreenPoint(point);
            c.Event("debris-view", new { name, level, pan, zoom, pixels = changed.Count, overlap,
                screenX = screen.x, screenY = screen.y, root = root.ToString(), ABStacked.LastFloors });
            c.Check("debris view " + name, ABBandView.CurrentLevel(map) == level);
            if (deckPlaced)
                c.Check("exposed lower deck occludes orbital debris", ABStacked.LastFloors > 0
                    && ABStackedReach.AnyReached(surface, debrisDeck) && overlap * 10 <= debrisMask.Count);
            else if (step is 0 or 1 or 2 or 8)
                c.Check("debris silhouette " + name, debrisMask.Count >= 25 && overlap >= debrisMask.Count * 0.8f);
            else
                c.Check("debris parallax " + name, movedDebrisMask.Count >= 25
                    && changed.Count(movedDebrisMask.Contains) >= movedDebrisMask.Count * 0.8f);
        }
        return true;
    }

    private static int ColorDistance(Color32 a, Color32 b) =>
        Math.Abs(a.r - b.r) + Math.Abs(a.g - b.g) + Math.Abs(a.b - b.b);

    private static Color32[] DebrisSample(string path, Vector3 point)
    {
        var image = new Texture2D(2, 2);
        try
        {
            if (!image.LoadImage(System.IO.File.ReadAllBytes(path)))
                throw new InvalidOperationException("Could not read " + path);
            var pixel = Find.Camera.WorldToScreenPoint(point);
            int x = Mathf.RoundToInt(pixel.x), y = Mathf.RoundToInt(pixel.y);
            return image.GetPixels(x - 12, y - 12, 25, 25).Select(color => (Color32)color).ToArray();
        }
        finally
        {
            UnityEngine.Object.Destroy(image);
        }
    }

    private bool CheckOrbitalRendering(Context c, Map map)
    {
        const int framesPerView = 18;
        int step = orbitRenderFrame / framesPerView;
        if (step == 5)
            return false;

        Current.Game.CurrentMap = map;
        var bands = ABBands.CompOf(map);
        int band = bands.surfaceBand + (step == 0 ? 0 : 1);
        var center = bands.Translate(engine.Position, band);
        var tank = engine.Position + IntVec3.West * 4;
        var upper = bands.Translate(tank, bands.surfaceBand + 1);
        var cover = CellRect.CenteredOn(upper, 2);
        var fog = CellRect.CenteredOn(tank, 2);
        Vector3 edgeSample = upper.ToVector3Shifted() + Vector3.forward * 2.8f;
        Vector3 controlSample = upper.ToVector3Shifted() + Vector3.forward * 5.25f;
        int phase = orbitRenderFrame++ % framesPerView;
        if (phase == 0)
        {
            ABBandView.SetBand(map, band, false);
            switch (step)
            {
                case 0:
                    c.Check("orbital render fixture", map.generatorDef.renderWorld
                        && tank.GetTerrain(map) == TerrainDefOf.MetalTile
                        && cover.Cells.All(p => p.GetTerrain(map) == TerrainDefOf.Space && !p.Fogged(map))
                        && fog.Cells.All(p => !p.Fogged(map)));
                    c.Check("orbital edge-shadow fixture", new[] { edgeSample, controlSample }.All(sample =>
                    {
                        var cell = sample.ToIntVec3();
                        var lower = bands.Translate(cell, bands.surfaceBand);
                        return !cover.Contains(cell) && cell.GetTerrain(map) == TerrainDefOf.Space
                            && !cell.Fogged(map) && lower.GetTerrain(map) == TerrainDefOf.MetalTile
                            && !lower.Fogged(map) && lower.GetEdifice(map) == null;
                    }));
                    break;
                case 1:
                    orbitReachRebuilds = ABStackedReach.Rebuilds;
                    ABStackedReach.Forget(map);
                    break;
                case 2:
                case 3:
                    orbitReachRebuilds = ABStackedReach.Rebuilds;
                    orbitTerrainUpdates = ABStackedReach.CellUpdates;
                    foreach (var cell in cover)
                        map.terrainGrid.SetTerrain(cell, step == 2 ? TerrainDefOf.MetalTile : TerrainDefOf.Space);
                    break;
                case 4:
                    map.fogGrid.Refog(fog);
                    break;
            }
        }
        Find.CameraDriver.SetRootPosAndSize(center.ToVector3Shifted(), 13f);
        string path = System.IO.Path.Combine(c.Output, $"orbital-render-{step}.png");
        if (phase == 12)
            ScreenCapture.CaptureScreenshot(path);
        if (phase != framesPerView - 1)
            return true;

        bool reached = ABStackedReach.AnyReached(bands.surfaceBand, CellRect.SingleCell(tank));
        c.Check("orbital view and reach " + step, ABBandView.CurrentBand(map) == band
            && (step == 0 || (ABStacked.LastFloors > 0 && reached == (step != 2))),
            new { reached, ABStacked.LastFloors });
        if (step == 1)
            c.Check("orbital reach rebuilt", ABStackedReach.Rebuilds > orbitReachRebuilds);
        if (step == 2 || step == 3)
            c.Check("orbital incremental reach " + step, ABStackedReach.Rebuilds == orbitReachRebuilds
                && ABStackedReach.CellUpdates >= orbitTerrainUpdates + cover.Area);

        var image = new Texture2D(2, 2);
        try
        {
            if (!image.LoadImage(System.IO.File.ReadAllBytes(path)))
                throw new InvalidOperationException("Could not read " + path);

            // The red tank disappears under decking or fog.
            bool red = OrbitalTankVisible(image, bands.Translate(tank, band));
            c.Check("orbital rendered tank " + step, red == (step == 0 || step == 1 || step == 3));
            if (step >= 1 && step <= 3)
                CheckOrbitalEdgeShadow(c, step, image, edgeSample, controlSample);
        }
        finally
        {
            UnityEngine.Object.Destroy(image);
        }
        if (step == 4)
            foreach (var cell in fog)
                map.fogGrid.Unfog(cell);
        return true;
    }

    private void CheckOrbitalEdgeShadow(Context c, int step, Texture2D image, Vector3 edge, Vector3 control)
    {
        float edgeLight = OrbitalLightAt(image, edge);
        float controlLight = OrbitalLightAt(image, control);
        float relativeLight = edgeLight / controlLight;
        var sample = new { step, edgeLight, controlLight, relativeLight, orbitOpenEdgeLight, orbitCoveredEdgeLight };
        if (step == 1)
        {
            c.Check("orbital edge and control are visible", edgeLight > 0f && controlLight > 0f, sample);
            orbitOpenEdgeLight = relativeLight;
        }
        else if (step == 2)
        {
            orbitCoveredEdgeLight = relativeLight;
            c.Check("orbital edge darkens after decking placement", relativeLight <= orbitOpenEdgeLight * 0.92f, sample);
        }
        else
        {
            c.Check("orbital edge clears after decking removal", relativeLight >= orbitCoveredEdgeLight * 1.08f
                && Mathf.Abs(relativeLight / orbitOpenEdgeLight - 1f) <= 0.04f, sample);
        }
    }

    private static float OrbitalLightAt(Texture2D image, Vector3 point)
    {
        var center = Find.Camera.WorldToScreenPoint(point);
        float light = 0f;
        for (int dz = -3; dz <= 3; dz++)
            for (int dx = -3; dx <= 3; dx++)
            {
                Color32 pixel = image.GetPixel(Mathf.RoundToInt(center.x) + dx, Mathf.RoundToInt(center.y) + dz);
                light += pixel.r + pixel.g + pixel.b;
            }
        return light / (49f * 3f);
    }

    private static bool OrbitalTankVisible(Texture2D image, IntVec3 tank)
    {
        var center = Find.Camera.WorldToScreenPoint(tank.ToVector3Shifted());
        int red = 0;
        for (int dz = -3; dz <= 3; dz++)
            for (int dx = -3; dx <= 3; dx++)
            {
                Color32 pixel = image.GetPixel(Mathf.RoundToInt(center.x) + dx, Mathf.RoundToInt(center.y) + dz);
                // Orbital lighting can bring blue up to red on the tank, while green stays lower.
                if (pixel.r > pixel.g * 1.12f && pixel.g <= pixel.b + 1)
                    red++;
            }
        return red >= 25;
    }

    private void VerifyLanding(Context c, Map map, Building_GravEngine landed, string stage)
    {
        var bands = ABBands.CompOf(map);
        var rotation = new Rot4(int.Parse(c.Parameter("rotation", "0")));
        IntVec3 Rotate(IntVec3 cell) => PrefabUtility.GetAdjustedLocalPosition(cell, rotation);
        Thing FindId(int id) => map.listerThings.AllThings.Single(t => t.thingIDNumber == id);
        manifest?.Check(c, map, landed.Position, rotation, stage);
        if (pairedStairs) CheckStairPair(c, map.listerThings.AllThings, stage, map);
        passengers?.Landed(map, landed.Position, rotation, stage);
        var thruster = FindId(upperThruster);
        c.Check(stage + " upper thruster", bands.LevelOf(thruster.Position) == 1 && thruster.Rotation == rotation,
            new { upperThruster, position = thruster.Position.ToString() });
        if (propulsion) CheckPropulsion(c, landed, rotation, remainingFuel, stage);
        if (FilmFlight) c.Check(stage + " gold on upper wing",
            FindId(wingGold).Position == bands.Translate(landed.Position, bands.surfaceBand + 1) + Rotate(Wing));
        if (secondLeg) c.Check(stage + " pilot identity", landed.launchInfo.pilot.thingIDNumber == crew[1]);
        if (target == "ground" && !secondLeg) c.Check(stage + " stationary under overhang", FindId(stationary).Position == wingCell
            && map.terrainGrid.FoundationAt(wingCell) == null
            && map.terrainGrid.FoundationAt(bands.Translate(wingCell, 2)) == TerrainDefOf.Substructure,
            new { stationary, position = wingCell.ToString() });
        for (int i = 0; i <= 1; i++)
        {
            var root = bands.Translate(landed.Position, bands.BandForLevel(i));
            var freight = root + Rotate(Freight);
            var seat = secondLeg ? landed.Position + boarding[i] : root + Rotate(Berth);
            c.Check(stage + " native deck " + i, FindId(cargo[i]).Position == freight && FindId(crew[i]).Position == seat
                && map.terrainGrid.FoundationAt(freight) == TerrainDefOf.Substructure && map.zoneManager.ZoneAt(freight)?.label == "Hold" + i
                && map.areaManager.GetLabeled("Deck" + i)[freight] && freight.Roofed(map) == (i == 0),
                new { cargo = cargo[i], crew = crew[i], freight = freight.ToString(), passenger = FindId(crew[i]).Position.ToString() });
        }
    }

    private CargoFixture manifest;

    private sealed class CargoFixture
    {
        private readonly List<(int id, ThingDef def, int deck, IntVec3 offset)> aboard = new();
        private readonly Dictionary<int, IntVec3> stayed = new();
        private int stockId, growId, wallId;
        private static readonly IntVec3 Crops = Freight + IntVec3.East;

        public CargoFixture(Context c, Building_GravEngine engine)
        {
            var map = engine.Map;
            var upper = ABBands.CompOf(map).Translate(engine.Position, 1);
            var group = map.storageGroups.NewGroup("Deck shelves");
            group.GetStoreSettings().Priority = StoragePriority.Important;
            group.GetStoreSettings().filter.SetDisallowAll();
            group.GetStoreSettings().filter.SetAllow(ThingDefOf.Gold, true);

            for (int level = 0; level <= 1; level++)
            {
                var root = level == 0 ? engine.Position : upper;
                Thing Load(ThingDef def, int x, int z, Rot4? facing = null)
                {
                    var offset = new IntVec3(x, 0, z);
                    var thing = ThingMaker.MakeThing(def, def.MadeFromStuff ? ThingDefOf.Steel : null);
                    if (thing is Building) thing.SetFactionDirect(Faction.OfPlayer);
                    GenSpawn.Spawn(thing, root + offset, map, facing ?? Rot4.North);
                    aboard.Add((thing.thingIDNumber, def, level, offset));
                    return thing;
                }

                Load(ThingDef.Named("PlantPot"), 2, 3);
                ((Plant)Load(ThingDef.Named("Plant_Rose"), 2, 3)).Growth = .7f;
                ((Filth)Load(ThingDef.Named("Filth_Blood"), 1, 3)).ThickenFilth();
                ((Building_Storage)Load(ThingDef.Named("ShelfSmall"), 3, 3)).SetStorageGroup(group);
                if (level == 0) continue;

                var blueprint = GenConstruct.PlaceBlueprintForBuild(ThingDefOf.Wall, upper + new IntVec3(4, 0, 3),
                    map, Rot4.North, Faction.OfPlayer, ThingDefOf.Steel);
                aboard.Add((blueprint.thingIDNumber, blueprint.def, level, blueprint.Position - upper));
                var frame = (Frame)Load(ThingDefOf.Wall.frameDef, 5, 3);
                frame.workDone = 1;
                wallId = Load(ThingDefOf.Wall, 7, 2).thingIDNumber;
                var edge = upper + new IntVec3(8, 0, 2);
                map.terrainGrid.SetTerrain(edge, ABDefOf.AB_RoofSurface);
                var lamp = Load(ThingDef.Named("WallLamp"), 8, 2, Rot4.West);
                map.terrainGrid.SetTerrain(edge, ABDefOf.AB_OpenAir);
                c.Check("exterior lamp supported only by wall", !engine.ValidSubstructureAt(edge)
                    && engine.OnValidSubstructure(lamp) && GenConstruct.GetWallAttachedTo(lamp)?.thingIDNumber == wallId);
            }

            var stock = (Zone_Stockpile)map.zoneManager.ZoneAt(upper + Freight);
            stock.Hidden = true;
            stock.settings.Priority = StoragePriority.Critical;
            stock.AddCell(upper + Freight + IntVec3.North);
            stockId = stock.ID;
            var grow = new Zone_Growing(map.zoneManager) { label = "Deck crops", allowSow = false, allowCut = false };
            grow.SetPlantDefToGrow(ThingDef.Named("Plant_Corn"));
            map.zoneManager.RegisterZone(grow);
            grow.AddCell(upper + Crops);
            grow.AddCell(upper + Crops + IntVec3.North);
            growId = grow.ID;

            var end = upper + new IntVec3(7, 0, -5);
            map.terrainGrid.SetTerrain(end, ABDefOf.AB_RoofSurface);
            var bed = GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Bed, ThingDefOf.Steel), end + IntVec3.North, map, Rot4.South);
            map.terrainGrid.SetTerrain(end, ABDefOf.AB_OpenAir);
            var shuttle = GenSpawn.Spawn(ThingDef.Named("Shuttle"), upper + new IntVec3(1, 0, 1), map);
            stayed.Add(bed.thingIDNumber, bed.Position);
            stayed.Add(shuttle.thingIDNumber, shuttle.Position);
            c.Check("partial bed and excluded shuttle", bed.OccupiedRect().Cells.Count(engine.ValidSubstructureAt) == 1
                && !engine.OnValidSubstructure(bed) && engine.OnValidSubstructure(shuttle) && !shuttle.def.bringAlongOnGravship);
            c.Check("zones cross hull", new Zone[] { stock, grow }.All(z => z.Cells.Count == 2
                && z.Cells.Count(engine.ValidSubstructureAt) == 1));
            GravshipUtility.PreLaunchConfirmation(engine, () => { });
            var dialog = Find.WindowStack.Windows.OfType<Dialog_MessageBox>().Single();
            var warning = dialog.text.Resolve();
            dialog.Close();
            c.Check("warning names partial building only", warning.Contains("BuildingsWillBeLeftBehind".Translate().Resolve())
                && warning.Contains(bed.LabelShort.CapitalizeFirst()) && !warning.Contains(shuttle.LabelShort.CapitalizeFirst()),
                new { warning });
            Check(c, map, engine.Position, Rot4.North, "source");
        }

        public void Packed(Context c, Gravship ship)
        {
            var ids = ship.Things.Select(t => t.thingIDNumber).ToHashSet();
            c.Check("one ship holds only eligible cargo", aboard.All(t => ids.Contains(t.id))
                && !stayed.Keys.Any(ids.Contains), new { excluded = stayed.Keys.ToArray() });
        }

        public void Check(Context c, Map map, IntVec3 origin, Rot4 rot, string stage)
        {
            var bands = ABBands.CompOf(map);
            IntVec3 At(int level, IntVec3 offset) => bands.Translate(origin, bands.BandForLevel(level))
                + PrefabUtility.GetAdjustedLocalPosition(offset, rot);
            foreach (var (id, def, level, offset) in aboard)
            {
                var item = map.listerThings.AllThings.Single(t => t.thingIDNumber == id);
                bool intact = item switch
                {
                    Plant plant => plant.Growth >= .7f,
                    Filth filth => filth.thickness == 2,
                    Frame frame => frame.workDone == 1 && frame.Stuff == ThingDefOf.Steel,
                    Blueprint bp => bp.EntityToBuildStuff() == ThingDefOf.Steel,
                    _ => !def.building.isAttachment || GenConstruct.GetWallAttachedTo(item)?.thingIDNumber == wallId
                };
                c.Check($"{stage} deck {level} {def.defName} #{id}", intact && item.def == def && item.Position == At(level, offset),
                    new { actual = item.Position.ToString(), expected = At(level, offset).ToString(), intact });
            }
            var group = map.storageGroups.StorageGroupsForReading.Single(g => g.RenamableLabel == "Deck shelves");
            c.Check(stage + " linked shelves", group.members.All(m => m.Map == map && m.Group == group)
                && group.members.OfType<Thing>().Select(t => t.thingIDNumber).ToHashSet().SetEquals(
                    aboard.Where(t => t.def.defName == "ShelfSmall").Select(t => t.id))
                && group.GetStoreSettings().Priority == StoragePriority.Important
                && group.GetStoreSettings().filter.AllowedThingDefs.SequenceEqual(new[] { ThingDefOf.Gold }));
            if (stage == "source") return;
            c.Check(stage + " clipped stockpile", map.zoneManager.ZoneAt(At(1, Freight)) is Zone_Stockpile stock
                && stock.ID == stockId && stock.Cells.Count == 1 && stock.Hidden && stock.settings.Priority == StoragePriority.Critical);
            c.Check(stage + " clipped crops", map.zoneManager.ZoneAt(At(1, Crops)) is Zone_Growing grow
                && grow.ID == growId && grow.Cells.Count == 1 && grow.label == "Deck crops" && !grow.allowSow && !grow.allowCut
                && grow.PlantDefToGrow == ThingDef.Named("Plant_Corn"));
            c.Check(stage + " exclusions absent", !map.listerThings.AllThings.Any(t => stayed.ContainsKey(t.thingIDNumber)));
            if (c.Map != map)
                c.Check(stage + " source keeps exclusions and removes transferred zones",
                    stayed.All(pair => pair.Value.GetThingList(c.Map).Any(t => t.thingIDNumber == pair.Key && t.Position == pair.Value))
                    && !c.Map.zoneManager.AllZones.Any(z => z.ID == growId || z.ID == stockId));
        }
    }

    private static Passengers passengers;

    private sealed class Passengers(Context c, GravshipFloors trip)
    {
        private readonly List<(Pawn guest, Pawn worker, Thing steel, Thing nearby, IntVec3 target)> riders = new();
        private readonly List<(int id, int deck, IntVec3 offset)> patients = new();
        private readonly List<int> penalties = new();
        private int goodwill, expectedChange, wait;
        private Dialog_MessageBox warning;
        public IEnumerable<int> Colonists => trip.crew.Concat(riders.Select(r => r.worker.thingIDNumber))
            .Concat(patients.Select(p => p.id));

        private Pawn Spawn(IntVec3 cell, Faction faction)
        {
            var pawn = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, faction,
                forceGenerateNewPawn: true, canGeneratePawnRelations: false,
                validatorPostGear: p => !p.WorkTypeIsDisabled(WorkTypeDefOf.Hauling)));
            return (Pawn)GenSpawn.Spawn(pawn, cell, trip.home);
        }

        public void Prepare()
        {
            trip.buttons.Patch(AccessTools.Method(typeof(GravshipUtility), nameof(GravshipUtility.GenerateGravship)),
                prefix: new HarmonyMethod(typeof(Passengers), nameof(Board)));
            trip.buttons.Patch(AccessTools.Method(typeof(Faction), nameof(Faction.TryAffectGoodwillWith)),
                prefix: new HarmonyMethod(typeof(Passengers), nameof(Penalty)));
            var faction = Find.FactionManager.AllFactionsVisible.First(f => !f.IsPlayer && f.def.humanlikeFaction
                && f.PlayerRelationKind == FactionRelationKind.Neutral && !f.def.permanentEnemy);
            var map = trip.home;
            for (int deck = 0; deck < 2; deck++)
            {
                var root = ABBands.CompOf(map).Translate(trip.sourceRoot, deck);
                var guest = Spawn(root + new IntVec3(2, 0, 3), faction);
                guest.jobs.StartJob(JobMaker.MakeJob(JobDefOf.Wait, 5000), JobCondition.InterruptForced);
                var worker = Spawn(root + new IntVec3(-1, 0, 3), Faction.OfPlayer);
                worker.drafter.Drafted = true;
                var steel = GenSpawn.Spawn(ThingDefOf.Steel, worker.Position, map);
                steel.stackCount = 17;
                var nearby = GenSpawn.Spawn(ThingDefOf.Steel, worker.Position + IntVec3.North, map);
                nearby.stackCount = 11;
                var target = root + new IntVec3(-1, 0, -3);
                var zone = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, map.zoneManager);
                map.zoneManager.RegisterZone(zone);
                zone.AddCell(target);
                riders.Add((guest, worker, steel, nearby, target));
            }
            GravshipUtility.PreLaunchConfirmation(trip.engine, () => { });
            warning = Find.WindowStack.Windows.OfType<Dialog_MessageBox>().Last();
            string text = warning.text.ToString();
            c.Check("one kidnapping warning per visitor", text.Contains("PawnsKidnappedOnGravship".Translate())
                && riders.All(r => text.Split(new[] { r.guest.NameFullColored.Resolve() }, StringSplitOptions.None).Length == 2),
                new { text });
            Find.CameraDriver.SetRootPosAndSize(trip.sourceRoot.ToVector3Shifted(), 12f);
        }

        public bool WaitForWarning()
        {
            if (warning == null) return false;
            if (++wait == 10) ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(c.Output, "visitors.png"));
            if (wait < 16) return true;
            warning.Close();
            warning = null;
            trip.console.StartChoosingDestination_NewTemp();
            wait = 0;
            return false;
        }

        public bool Loading()
        {
            if (++wait == 1)
            {
                Find.WindowStack.Windows.Single(w => w.GetType().Name == "DestinationDialog").forcePause = false;
                foreach (var (_, worker, steel, _, target) in riders)
                {
                    worker.drafter.Drafted = false;
                    var job = HaulAIUtility.HaulToCellStorageJob(worker, steel, target, fitInStoreCell: false);
                    job.haulOpportunisticDuplicates = false;
                    job.count = steel.stackCount;
                    if (!worker.jobs.TryTakeOrderedJob(job)) throw new Exception("Haul refused by " + worker);
                }
            }
            if (wait > 600) throw new Exception("Haulers never picked up both stacks");
            return riders.Any(r => r.worker.carryTracker.CarriedThing != r.steel);
        }

        private static void Penalty(Faction __instance, int goodwillChange, HistoryEventDef reason)
        {
            if (reason == HistoryEventDefOf.PawnKidnappedOnGravShip && __instance == passengers.riders[0].guest.Faction)
                passengers.penalties.Add(goodwillChange);
        }

        private static void Board(Building_GravEngine engine) => passengers.CheckBoarding(engine);

        private void CheckBoarding(Building_GravEngine engine)
        {
            if (engine != trip.engine) return;
            var faction = riders[0].guest.Faction;
            goodwill = faction.BaseGoodwillWith(Faction.OfPlayer);
            expectedChange = faction.CalculateAdjustedGoodwillChange(Faction.OfPlayer, -20);
            var map = trip.home;
            for (int deck = 0; deck < 2; deck++)
            {
                var (guest, worker, steel, nearby, _) = riders[deck];
                var root = ABBands.CompOf(map).Translate(trip.sourceRoot, deck);
                c.Check("active haul and guest " + deck, GravshipUtility.ConsideredKidnapped(trip.engine, guest)
                    && worker.CurJobDef == JobDefOf.HaulToCell && worker.carryTracker.CarriedThing == steel
                    && !steel.Spawned && steel.stackCount == 17 && nearby.Spawned && nearby.stackCount == 11,
                    new { guest.ThingID, job = worker.CurJobDef?.defName, held = worker.carryTracker.CarriedThing?.ThingID });
                var carrier = map.mapPawns.AllPawnsSpawned.Single(p => p.thingIDNumber == trip.crew[deck]);
                var patient = Spawn(carrier.Position, Faction.OfPlayer);
                var area = map.areaManager.GetLabeled("Deck" + deck);
                var outside = root + IntVec3.East * 10;
                area[outside] = true;
                patient.playerSettings.AreaRestrictionInPawnCurrentMap = area;
                patient.health.AddHediff(HediffDefOf.Anesthetic);
                patient.DeSpawn();
                bool carried = carrier.carryTracker.TryStartCarry(patient);
                c.Check("restricted patient carried " + deck, carried && patient.Downed && !patient.Spawned
                    && patient.ParentHolder == carrier.carryTracker && patient.playerSettings.AreaRestrictionInPawnCurrentMap == area
                    && area[outside] && !trip.engine.ValidSubstructureAt(outside), new { patient.ThingID, area.Label });
                patients.Add((patient.thingIDNumber, deck, worker.Position - root));
            }
        }

        public void Packed(Gravship ship, string stage)
        {
            c.Check(stage + " both patients boarded", patients.Count == 2);
            Pawn Passenger(int id) => ship.Pawns.Single(p => p.thingIDNumber == id);
            foreach (var (id, deck, offset) in patients)
            {
                var (guest, worker, steel, nearby, _) = riders[deck];
                var patient = Passenger(id);
                var hauler = Passenger(worker.thingIDNumber);
                var stack = ship.Things.Single(t => t.thingIDNumber == steel.thingIDNumber);
                var area = ship.areas.allowedAreas.Single(a => a.assignedPawns.Contains(patient));
                IntVec3 Local(IntVec3 pos) => PrefabUtility.GetAdjustedLocalPosition(new IntVec3(pos.x, deck, pos.z), ship.Rotation);
                int delta = Passenger(guest.thingIDNumber).Faction.BaseGoodwillWith(Faction.OfPlayer) - goodwill;
                c.Check(stage + " combined goodwill " + deck, penalties.SequenceEqual(new[] { -20 }) && delta == expectedChange,
                    new { penalties, goodwill, delta, expectedChange });
                c.Check(stage + " dropped steel " + deck, hauler.carryTracker.CarriedThing == null
                    && ship.PawnPlacements[hauler].local == Local(offset)
                    && !stack.Spawned && stack.ParentHolder == null && ship.ThingPlacements[stack].local == Local(offset) && stack.stackCount == 17
                    && ship.Things.Single(t => t.thingIDNumber == nearby.thingIDNumber).stackCount == 11);
                c.Check(stage + " patient and clipped area " + deck, ship.PawnPlacements[patient].local == Local(Berth)
                    && area.RelativeCells.Single() == Local(Freight), new { id });
            }
        }

        public void Landed(Map map, IntVec3 root, Rot4 rotation, string stage)
        {
            Thing FindId(int id) => map.listerThings.AllThings.Single(t => t.thingIDNumber == id);
            var bands = ABBands.CompOf(map);
            foreach (var (id, deck, offset) in patients)
            {
                var (guest, worker, steel, nearby, _) = riders[deck];
                var patient = (Pawn)FindId(id);
                var area = map.areaManager.GetLabeled("Deck" + deck);
                IntVec3 At(IntVec3 pos) => bands.Translate(root, bands.BandForLevel(deck))
                    + PrefabUtility.GetAdjustedLocalPosition(pos, rotation);
                c.Check(stage + " patient restriction " + deck, patient.Position == At(Berth)
                    && area.ActiveCells.Single() == At(Freight) && patient.playerSettings.AreaRestrictionInPawnCurrentMap == area,
                    new { id, area.Label, assigned = patient.playerSettings.AreaRestrictionInPawnCurrentMap?.Label });
                var stack = FindId(steel.thingIDNumber);
                c.Check(stage + " guest and independent haul " + deck, ABBands.CompOf(map).LevelOf(FindId(guest.thingIDNumber).Position) == deck
                    && ABBands.CompOf(map).LevelOf(FindId(worker.thingIDNumber).Position) == deck
                    && ((Pawn)FindId(worker.thingIDNumber)).carryTracker.CarriedThing == null
                    && stack.Position == At(offset) && stack.stackCount == 17 && FindId(nearby.thingIDNumber).stackCount == 11);
            }
        }
    }

    private bool transport;
    private readonly int[] cargo = new int[2];
    private readonly int[] crew = new int[2];
    private IntVec3 sourceRoot;
    private static readonly IntVec3 Freight = new(3, 0, 4);
    private static readonly IntVec3 Berth = new(0, 0, -3);
    private static readonly IntVec3 Cabin = new(5, 0, 0);
    private static readonly IntVec3 Wing = new(7, 0, 4);

    private static void ClearPad(Map map, IntVec3 root, TerrainDef terrain)
    {
        foreach (var cell in CellRect.CenteredOn(root, 10).Cells)
        {
            foreach (var thing in cell.GetThingList(map).ToList())
                if (thing.def.destroyable) thing.Destroy();
                else thing.DeSpawn(); // a geyser blocks the landing
            map.roofGrid.SetRoof(cell, null);
            map.terrainGrid.SetTerrain(cell, terrain);
            map.fogGrid.Unfog(cell);
        }
    }

    private void CheckStairPair(Context c, IEnumerable<Thing> things, string stage, Map map = null)
    {
        var ends = things.OfType<Building_ABStairs2>().ToList();
        var lower = ends.Single(t => t.thingIDNumber == stairId);
        var upper = ends.Single(t => t.thingIDNumber == oldEndId);
        c.Check(stage + " original stair pair", !lower.Destroyed && !upper.Destroyed
            && lower.Counterparts.Single() == upper && upper.Counterparts.Single() == lower,
            new { stairId, oldEndId });
        if (map == null) return;
        var bands = map.GetComponent<ABBandMap>();
        var links = new List<KeyValuePair<Building_Door, Building_Door>>();
        ABWormhole.CollectPairs(map, links);
        c.Check(stage + " one runtime stair link", links.Count(link =>
            (link.Key == lower && link.Value == upper) || (link.Key == upper && link.Value == lower)) == 1);
        c.Check(stage + " aligned stair pair", lower.Spawned && upper.Spawned
            && bands.LevelOf(lower.Position) == 0
            && bands.Translate(lower.Position, bands.BandForLevel(1)) == upper.Position);
    }

    private void LoadDecks(Context c)
    {
        sourceRoot = engine.Position;
        var upper = ABBands.CompOf(home).Translate(sourceRoot, 1);
        ClearPad(home, upper, ABDefOf.AB_OpenAir);
        home.roofGrid.SetRoof(sourceRoot + Freight, RoofDefOf.RoofConstructed);
        c.Check("upper backing starts on roof", ABBands.IsRooftop((upper + Freight).GetTerrain(home)));
        foreach (var cell in CellRect.FromLimits(upper + new IntVec3(-1, 0, -4), upper + Wing).Cells)
            home.terrainGrid.SetFoundation(cell, TerrainDefOf.Substructure);
        if (FilmFlight && LandDecks)
        {
            var stack = GenSpawn.Spawn(ThingDefOf.Gold, upper + Wing, home);
            stack.stackCount = stack.def.stackLimit;
            wingGold = stack.thingIDNumber;
            var red = c.Def<ColorDef>("Structure_Red");
            var blue = c.Def<ColorDef>("Structure_Blue");
            foreach (var cell in CellRect.CenteredOn(sourceRoot, 6).Cells)
                home.terrainGrid.SetTerrainColor(cell, red);
            foreach (var cell in CellRect.FromLimits(upper + new IntVec3(-1, 0, -4), upper + Wing).Cells)
            {
                home.terrainGrid.SetTerrain(cell, TerrainDefOf.MetalTile);
                home.terrainGrid.SetTerrainColor(cell, blue);
            }
        }
        if (LandDecks)
            upperThruster = Install(home, c.Def<ThingDef>("LargeThruster"), upper + ThrusterOffset).thingIDNumber;
        if (propulsion)
        {
            console = Install(home, ThingDefOf.PilotConsole, upper + ConsoleOffset).TryGetComp<CompPilotConsole>();
            upperConsole = console.parent.thingIDNumber;
            var tank = Install(home, c.Def<ThingDef>("LargeChemfuelTank"), upper + TankOffset);
            upperTank = tank.thingIDNumber;
            tank.TryGetComp<CompRefuelable>().Refuel(750);
            shield = Install(home, c.Def<ThingDef>("GravshipShieldGenerator"), upper + ShieldOffset)
                .TryGetComp<CompGravshipShieldGenerator>();
            upperShield = shield.parent.thingIDNumber;
            upperPower = Install(home, c.Def<ThingDef>("GravcorePowerCell"), upper + ShieldOffset + IntVec3.East * 2).thingIDNumber;
        }
        var cabin = upper + Cabin;
        foreach (var wall in CellRect.CenteredOn(cabin, 1).EdgeCells)
            Install(home, ThingDefOf.Wall, wall);
        home.roofGrid.SetRoof(cabin, RoofDefOf.RoofConstructed);
        var room = cabin.GetRoom(home);
        c.Check("enclosed upper cabin", room.CellCount == 1 && !room.UsesOutdoorTemperature);
        room.Temperature = 37f;
        var passenger = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist,
            Faction.OfPlayer, forceGenerateNewPawn: true, canGeneratePawnRelations: false,
            validatorPostGear: p => !journey || p.DevelopmentalStage == DevelopmentalStage.Adult
                && !p.skills.GetSkill(SkillDefOf.Intellectual).TotallyDisabled));
        if (target != "ground")
        {
            passenger.apparel.DestroyAll();
            foreach (string def in new[] { "Apparel_Vacsuit", "Apparel_VacsuitHelmet" })
                passenger.apparel.Wear((Apparel)ThingMaker.MakeThing(c.Def<ThingDef>(def)));
        }
        GenSpawn.Spawn(passenger, upper + Berth, home);
        passenger.drafter.Drafted = true;
        crew[0] = pilotId;
        crew[1] = passenger.thingIDNumber;
        for (int i = 0; i <= 1; i++)
        {
            var cell = (i == 0 ? sourceRoot : upper) + Freight;
            cargo[i] = GenSpawn.Spawn(i == 0 ? ThingDefOf.Steel : ThingDefOf.Gold, cell, home).thingIDNumber;
            var zone = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, home.zoneManager) { label = "Hold" + i };
            home.zoneManager.RegisterZone(zone);
            zone.AddCell(cell);
            home.areaManager.TryMakeNewAllowed(out var area);
            area.SetLabel("Deck" + i);
            area[cell] = true;
            home.areaManager.NoRoof[cell + IntVec3.West] = true;
        }
        engine.ForceSubstructureDirty();
        c.Check("stacked membership and overhang", engine.ValidSubstructure.Count == 169 + 81
            && engine.ValidSubstructureAt(upper + Wing) && !engine.ValidSubstructureAt(sourceRoot + Wing),
            new { count = engine.ValidSubstructure.Count, cargo, crew });
    }

    private void CheckDecks(Context c, Gravship ship, string stage)
    {
        var upper = ABBands.CompOf(c.Map).Translate(sourceRoot, 1);
        c.Check(stage + " retained source", (sourceRoot + Freight).GetTerrain(c.Map) == TerrainDefOf.Sand
            && !(sourceRoot + Freight).Roofed(c.Map) && (upper + Freight).GetTerrain(c.Map) == ABDefOf.AB_OpenAir
            && (upper + Berth).GetTerrain(c.Map) == ABDefOf.AB_OpenAir && c.Map.zoneManager.ZoneAt(upper + Freight) == null,
            new { upper = (upper + Freight).GetTerrain(c.Map).defName, berth = (upper + Berth).GetTerrain(c.Map).defName });
        c.Check(stage + " projected bounds", ship.Bounds.Width == 14 && ship.Bounds.Height == 13
            && ship.engineToCenter == new Vector3(1, 0, .5f) && ship.Foundations.Count == 250,
            new { bounds = ship.Bounds.ToString(), center = ship.engineToCenter.ToString(), ship.Foundations.Count });

        var rot = new Rot4(int.Parse(c.Parameter("rotation", "0")));
        IntVec3 Rotate(IntVec3 cell) => PrefabUtility.GetAdjustedLocalPosition(cell, rot);
        if (stage == "travel")
            c.Check("projected camera bounds", ship.capture.captureBounds == ship.Bounds.MovedBy(sourceRoot.x, sourceRoot.z).ExpandedBy(1),
                new { bounds = ship.capture.captureBounds.ToString() });
        if (stage == "reload")
            c.Check("rotation persisted", ship.Rotation == rot);
        ship.Rotation = rot;
        if (pairedStairs) CheckStairPair(c, ship.Things, stage);
        passengers?.Packed(ship, stage);
        var cabin = Rotate(Cabin);
        cabin.y = 1;
        c.Check(stage + " cabin reading", ship.RoomTemperatures.Any(r => r.local == cabin && Math.Abs(r.temperature - 37f) < .1f),
            new { readings = string.Join(",", ship.RoomTemperatures.Select(r => $"{r.local} {r.temperature}")) });
        for (int i = 0; i <= 1; i++)
        {
            var item = ship.Things.Single(t => t.thingIDNumber == cargo[i]);
            var person = ship.Pawns.Single(t => t.thingIDNumber == crew[i]);
            var freight = Rotate(Freight);
            var berth = Rotate(Berth);
            freight.y = berth.y = i;
            c.Check(stage + " local deck " + i, !item.Spawned && !person.Spawned
                && ship.ThingPlacements[item].local == freight && ship.PawnPlacements[person].local == berth
                && ship.Foundations.ContainsKey(freight) && ship.areas.stockpiles.Count(z => z.RelativeCells.Contains(freight)) == 1
                && ship.areas.allowedAreas.Count(a => a.RelativeCells.Contains(freight)) == 1
                && ship.OccupiedRects.Any(r => r.Contains(Rotate(Wing))),
                new { cargo = cargo[i], crew = crew[i], freight = ship.ThingPlacements[item].local.ToString(),
                    berth = ship.PawnPlacements[person].local.ToString(), rotation = rot.AsInt });
        }

        if (stage != "reload") return;
        // RWTF's checkpoint has no following frame loop. Invoke the controller's
        // placement step directly on a prepared map after the real flight reload.
        Find.WorldObjects.Remove(ship);
        var parent = SettleUtility.AddNewHome(destination, Faction.OfPlayer);
        var map = GetOrGenerateMapUtility.GetOrGenerateMap(destination, new IntVec3(150, 1, 150), parent.def);
        var bands = ABBands.CompOf(map);
        var root = bands.RectOfBand(bands.surfaceBand).CenterCell;
        c.Check("different slot height and surface", bands.bandHeight == 150 && bands.surfaceBand == 1
            && bands.BandExists(2), new { bands.bandHeight, bands.surfaceBand, bands.bandCount });
        ClearPad(map, root, TerrainDefOf.Sand);
        ClearPad(map, bands.Translate(root, 2), ABDefOf.AB_OpenAir);
        var canary = GenSpawn.Spawn(ThingDefOf.Silver, root + Rotate(Wing), map);
        Traverse.Create(Find.GravshipController).Method("PlaceGravship", ship, root, map).GetValue();
        if (pairedStairs) CheckStairPair(c, map.listerThings.AllThings, "placed", map);
        passengers?.Landed(map, root, rot, "placed");
        var room = (bands.Translate(root, 2) + Rotate(Cabin)).GetRoom(map);
        c.Check("restored cabin", !room.UsesOutdoorTemperature && Math.Abs(room.Temperature - 37f) < .1f,
            new { room.CellCount, room.Temperature });
        c.Check("stationary canary", canary.Spawned && canary.Position == root + Rotate(Wing)
            && map.terrainGrid.FoundationAt(canary.Position) == null
            && map.terrainGrid.FoundationAt(bands.Translate(canary.Position, 2)) == TerrainDefOf.Substructure,
            new { canary.thingIDNumber, position = canary.Position.ToString() });
        for (int i = 0; i <= 1; i++)
        {
            var cell = bands.Translate(root, i + 1) + Rotate(Freight);
            var person = map.mapPawns.AllPawnsSpawned.Single(p => p.thingIDNumber == crew[i]);
            var item = map.listerThings.AllThings.Single(t => t.thingIDNumber == cargo[i]);
            c.Check("landed deck " + i, person.Position == bands.Translate(root, i + 1) + Rotate(Berth)
                && item.Position == cell && map.terrainGrid.FoundationAt(cell) == TerrainDefOf.Substructure
                && cell.GetTerrain(map) == (i == 0 ? TerrainDefOf.MetalTile : TerrainDefOf.Substructure)
                && cell.Roofed(map) == (i == 0) && map.zoneManager.ZoneAt(cell)?.label == "Hold" + i
                && map.areaManager.GetLabeled("Deck" + i)[cell] && map.areaManager.NoRoof[cell + Rotate(IntVec3.West)],
                new { cargo = item.thingIDNumber, crew = person.thingIDNumber, freight = item.Position.ToString(),
                    berth = person.Position.ToString(), terrain = cell.GetTerrain(map).defName, roof = cell.Roofed(map),
                    zone = map.zoneManager.ZoneAt(cell)?.label, expected = cell.ToString(), area = map.areaManager.GetLabeled("Deck" + i)?[cell],
                    noRoof = map.areaManager.NoRoof[cell + Rotate(IntVec3.West)] });
        }
    }

    // Surface-only capacity controls. Mark one cell on either side of the native cutoff.
    private int kept, left, source;
    private bool capacity, abandon, thick;

    // Every other run spawns an anchor and keeps the source map. journey implies abandon.
    private bool Unanchored(Func<string, bool> flag) => LandDecks && (flag("abandon") || flag("journey"))
        || SurfaceOnly && flag("capacity") && flag("abandon");

    // KnownGameErrors is read before Setup, without a Context. Context.Parameter reads the same variables.
    private static bool Flag(string name) => Environment.GetEnvironmentVariable("RWTF_PARAMETER_" + name) == "true";
    private IntVec3 rejected, rock;

    private void CheckCapacity(Context c)
    {
        source = home.uniqueID;
        var center = engine.Position;
        int limit = (int)engine.GetStatValue(StatDefOf.SubstructureSupport);
        var deck = new HashSet<IntVec3>(engine.ValidSubstructure);
        var cells = CellRect.CenteredOn(center, 15).Cells.Where(x => !deck.Contains(x))
            .OrderBy(x => x.DistanceToSquared(center)).ToList();
        var color = AccessTools.Method(typeof(SubstructureGrid), "CellBoolDrawerGetExtraColorInt");
        Color At(IntVec3 x) => (Color)color.Invoke(home.substructureGrid, new object[] { home.cellIndices.CellToIndex(x) });
        foreach (int delta in new[] { -1, 0, 1, 90 })
        {
            foreach (var x in cells.Where(x => !deck.Contains(x)).Take(limit + delta - deck.Count))
            {
                home.terrainGrid.SetFoundation(x, TerrainDefOf.Substructure);
                deck.Add(x);
            }
            var loose = engine.AllConnectedSubstructure;
            var valid = engine.ValidSubstructure;
            var extra = loose.Except(valid).ToArray();
            GravshipUtility.PreLaunchConfirmation(engine, () => {});
            var box = Find.WindowStack.Windows.OfType<Dialog_MessageBox>().Single();
            string warning = box.text.Resolve();
            box.Close();
            c.Check("flat " + delta, loose.SetEquals(deck) && valid.SequenceEqual(loose.Take(limit))
                && extra.Length == Math.Max(0, delta) && loose.All(x => GravshipUtility.InsideFootprint(x, home))
                && valid.All(x => At(x) == GravshipUtility.ConnectedSubstructureColor)
                && extra.All(x => At(x) == GravshipUtility.DisconnectedSubstructureColor)
                && warning.Contains("DisconnectedSubstructure".Translate().Resolve().CapitalizeFirst()) == (delta > 0)
                && engine.CanLaunch(console).Accepted, new { limit, delta, loose = loose.Count, valid = valid.Count,
                warning, all = String.Join(" ", loose), excess = String.Join(" ", extra), cyan = At(center).ToString(),
                red = extra.Length > 0 ? At(extra[0]).ToString() : "" });
        }
        rejected = engine.AllConnectedSubstructure.Except(engine.ValidSubstructure).First();
        rock = engine.ValidSubstructure.Last();
        home.roofGrid.SetRoof(rock, RoofDefOf.RoofRockThick);
        GravshipUtility.PreLaunchConfirmation(engine, () => {});
        var thickBox = Find.WindowStack.Windows.OfType<Dialog_MessageBox>().Single();
        var message = thickBox.text.Resolve();
        thickBox.Close();
        c.Check("thick roof", engine.ValidSubstructure.Contains(rock) && engine.CanLaunch(console).Accepted
            && message.Contains("SubstructureUnderRockRoof".Translate().Resolve().CapitalizeFirst()), new { message, cell = rock.ToString() });
        if (!thick) home.roofGrid.SetRoof(rock, null);
        kept = GenSpawn.Spawn(ThingDefOf.Gold, rock, home).thingIDNumber;
        left = GenSpawn.Spawn(ThingDefOf.Steel, rejected, home).thingIDNumber;
    }

    private void Verify(Context c, string stage)
    {
        var map = Current.Game.FindMap(destination);
        if (SaveInFlight)
        {
            var ship = Find.CurrentGravship;
            c.Check(stage + " in transit", ship.Spawned && ship.destinationTile == destination && map == null
                && ship.Engine.thingIDNumber == engineId && ship.Pawns.Any(p => p.thingIDNumber == pilotId));
            if (transport) CheckDecks(c, ship, stage);
            var choice = Choice(ship.Engine);
            c.Check(stage + " trip selection", choice != null
                && Traverse.Create(choice).Field("tile").GetValue<PlanetTile>() == destination
                && Traverse.Create(choice).Field("above").GetValue<int>() == InitialAbove - 1
                && Traverse.Create(choice).Field("below").GetValue<int>() == DestinationBelow);
            return;
        }
        if (capacity)
        {
            var origin = Find.Maps.SingleOrDefault(m => m.uniqueID == source);
            var cargo = map.listerThings.AllThings.Single(t => t.thingIDNumber == kept);
            c.Check(stage + " cargo", cargo.def == ThingDefOf.Gold && map.terrainGrid.FoundationAt(cargo.Position)?.IsSubstructure == true
                && map.roofGrid.RoofAt(cargo.Position) == (thick ? RoofDefOf.RoofRockThick : null)
                && !map.listerThings.AllThings.Any(t => t.thingIDNumber == left)
                && (abandon ? origin == null : origin != null && origin.listerThings.AllThings.Any(t => t.thingIDNumber == left && t.Position == rejected)
                    && origin.terrainGrid.FoundationAt(rejected)?.IsSubstructure == true && origin.terrainGrid.FoundationAt(rock) == null),
                new { kept, left, abandon, retained = origin != null, landed = cargo.Position.ToString(),
                    roof = map.roofGrid.RoofAt(cargo.Position)?.defName });
        }
        var landed = map.listerThings.AllThings.OfType<Building_GravEngine>().Single();
        c.Check(stage + " choice consumed", Choice(landed) == null);
        var bands = map.GetComponent<ABBandMap>();
        if (LandDecks) VerifyLanding(c, map, landed, stage);
        if (BlockedStairs)
        {
            CheckStairPair(c, c.Map.listerThings.AllThings, stage + " source", c.Map);
            c.Check(stage + " no stair at destination", !map.listerThings.AllThings.OfType<Building_ABStairs2>().Any());
        }
        if (basementStairs)
        {
            var stair = map.listerThings.AllThings.OfType<Building_ABStairs2>().Single(t => t.thingIDNumber == stairId);
            var other = stair.Counterparts.Single();
            if (stage == "landed")
                newEndId = other.thingIDNumber;
            c.Check(stage + " stair reconnected on destination", stair.Position == landed.Position + new IntVec3(5, 0, 4)
                && bands.LevelOf(stair.Position) == 0 && other.Map == map && bands.LevelOf(other.Position) == -1
                && other.Counterparts.Single() == stair && other.thingIDNumber == newEndId && newEndId != oldEndId,
                new { stairId, oldEndId, newEndId });
            c.Check(stage + " no stale stair at home", !c.Map.listerThings.AllThings.Any(t =>
                t.thingIDNumber == stairId || t.thingIDNumber == oldEndId));
        }
        c.Check(stage + " selected layout, original settings",
            (SurfaceOnly ? !bands.Banded : bands.bandCount == InitialAbove + DestinationBelow + (secondLeg ? 1 : 0) && bands.surfaceBand == DestinationBelow)
            && ABMod.Settings.upperLevels == InitialAbove && ABMod.Settings.lowerLevels == InitialBelow);
        if (!ask) c.Check(stage + " keeps the game's default floors", GameFloors.Value == (1, 1), new { GameFloors.Value.above, GameFloors.Value.below });
        if (target == "station")
        {
            var quest = Find.QuestManager.QuestsListForReading.Single(q => q.id == questId);
            c.Check(stage + " platform retained", map.Parent is Site site && site.ID == siteId
                && quest.State == QuestState.EndedSuccess && site.CanBeSettled && site.Faction != Faction.OfPlayer
                && map.IsPlayerHome && map.generatorDef == MapGeneratorDefOf.Space
                && map.Size.x >= 200 && map.AllCells.Any(x => x.GetTerrain(map) == TerrainDefOf.OrbitalPlatform),
                new { state = quest.State.ToString(), parent = map.Parent.def.defName, map.IsPlayerHome });
        }
        else
            c.Check(stage + " vanilla settlement", map.Parent is Settlement && map.IsPlayerHome);
        if (target is "asteroid" or "basic")
            c.Check(stage + " asteroid resources", map.Size.x == 250
                && map.generatorDef.defName == (target == "basic" ? "AsteroidBasic" : "Asteroid")
                && map.listerThings.ThingsOfDef(ThingDefOf.Vacstone).Any(t => !bands.Banded || bands.LevelOf(t.Position) == 0)
                && map.listerThings.AllThings.Any(t => t.def.defName == "MineableGold" && (!bands.Banded || bands.LevelOf(t.Position) == 0)));
        if (target == "open")
            c.Check(stage + " open space", map.Size.x == 100 && map.generatorDef == MapGeneratorDefOf.Space);
        if (target != "ground" && bands.Banded)
        {
            c.Check(stage + " revisit keeps map", GetOrGenerateMapUtility.GetOrGenerateMap(destination,
                Find.World.info.initialMapSize, map.Parent.def) == map);
            var extra = bands.RectOfBand(OrbitWithoutBasement ? bands.surfaceBand + 1 : 0);
            c.Check(stage + " orbital layout", bands.basementBiome == null && bands.bandHeight == map.Size.x);
            if (occupied)
            {
                CheckOccupant(c, map, stage);
                if (stage == "reload")
                {
                    // AfterReload has no native frame loop. Vacate the saved cell
                    // in the fixture and run only the landing cleanup.
                    var pilot = map.mapPawns.FreeColonistsSpawned.Single(p => p.thingIDNumber == pilotId);
                    var bridge = stranded + IntVec3.East;
                    map.terrainGrid.SetTerrain(bridge, c.Def<TerrainDef>("HeavyBridge"));
                    pilot.Position = bridge;
                    pilot.Notify_Teleported();
                    Traverse.Create(ABPlannedLandings.Of(map)).Method("ReleaseVacatedLandings").GetValue();
                    c.Check("vacated after reload", stranded.GetTerrain(map) == TerrainDefOf.Space
                        && bridge.GetTerrain(map) == c.Def<TerrainDef>("HeavyBridge") && pilot.Spawned);
                }
            }
            else if (LandDecks)
                c.Check(stage + " orbital upper deck", bands.LevelOf(map.listerThings.AllThings.Single(t => t.thingIDNumber == cargo[1]).Position) == 1);
            else if (construction)
                CheckBuild(c, map, stage);
            else if (Layers)
                CheckLayers(c, map, bands, stage);
            else if (OrbitWithoutBasement)
                c.Check(stage + " unoccupied upper floor", extra.Cells.All(x =>
                    !x.Roofed(map) && (x.GetTerrain(map) == TerrainDefOf.Space
                        || ABBands.IsRooftop(x.GetTerrain(map)) || x.GetTerrain(map) == ABDefOf.AB_WallTop))
                    && !map.listerThings.AllThings.Any(t => extra.Contains(t.Position)));
            else
                c.Check(stage + " empty vacuum", extra.Cells.All(x => x.GetTerrain(map) == TerrainDefOf.Space && !x.Roofed(map))
                    && !map.listerThings.AllThings.Any(t => extra.Contains(t.Position)));
            c.Check(stage + " landing bounds", map.landingBlockers.Any(r => r.Contains(extra.Min) && r.Contains(extra.Max))
                && !map.landingBlockers.Any(r => r.Overlaps(bands.RectOfBand(bands.surfaceBand))));
        }
        foreach (int id in new[] { pilotId, engineId })
        {
            if (occupied && id == pilotId) continue;
            var thing = map.listerThings.AllThings.Single(t => t.thingIDNumber == id);
            c.Check(stage + " on surface " + id, !bands.Banded || bands.BandOf(thing.Position) == bands.surfaceBand, new { position = thing.Position.ToString() });
        }
    }

    public override void Assert(Context c) => Verify(c, SaveInFlight ? "travel" : "landed");
    public override void AfterReload(Context c)
    {
        Verify(c, "reload");
        if (renderDebris)
        {
            var map = Current.Game.FindMap(destination);
            c.Check("station debris regenerates on reload", map.uniqueID == debrisMapId
                && debrisVertices.SequenceEqual(DebrisPieces(map).Keys.SelectMany(mesh => mesh.verts)));
        }
    }
}

// Known vanilla Odyssey bug, not patched here (#273). #377 tracks why AASB triggers it much more often than vanilla.
internal static class Issue273
{
    private const string Reason = "https://github.com/ZadesSC/As-above-So-below/issues/273";

    public static KnownGameError[] Rules => new[]
    {
        new KnownGameError("odyssey-vacuum-collection-modified", Reason, "Error",
            "Verse.VacuumComponent.MergeRoomsIntoGroups", "Verse.VacuumComponent.RebuildData",
            "Verse.WorldComponent_GravshipController.OnGravshipCaptureComplete")
        {
            ExceptionType = "System.InvalidOperationException",
            MessagePrefix = "Exception from long event: System.InvalidOperationException: Collection was modified"
        },
        new KnownGameError("odyssey-vacuum-border-null", Reason, "Error",
            "Verse.Room.get_BorderCellsCardinal", "Verse.VacuumComponent.MergeRoomsIntoGroups",
            "Verse.VacuumComponent.RebuildData", "Verse.WorldComponent_GravshipController.OnGravshipCaptureComplete")
        {
            ExceptionType = "System.NullReferenceException"
        }
    };
}

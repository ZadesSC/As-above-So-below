using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using AsAboveSoBelow;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Rwtf;
using UnityEngine;
using Verse;

// RWTF 1.7, rendered native frames, foundation-0, with both Vanilla Gravship Expanded chapters.
// A two-deck gravship visits the maps those mods add. See GravshipVgeMaps.md.
public abstract class VgeShip : Rwtf.Scenario
{
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string ProgressionMode => "native-frames-v1";
    public override FixtureProvider Fixture => new HomeFixture();

    // VGE makes these maps itself when an attack starts, before any ship goes there.
    protected static readonly Dictionary<string, string> Threats = new()
    {
        ["VGE_ActiveWarplatform"] = "VGE_Warplatform", ["VGE_ActiveSalvagerStation"] = "VGE_SalvagerStation",
        ["VGE_ActiveEnemyGravjumper"] = "VGE_EnemyGravjumper", ["VGE_ActiveOrbitalCluster"] = "VGE_OrbitalCluster",
        ["VGE_ActiveEnemyGravship"] = "VGE_EnemyGravship"
    };

    protected Map home;
    protected Building_GravEngine engine;
    protected CompPilotConsole console;
    protected readonly Harmony patches = new("aasb.tests.vge");

    protected static void Configure(Context c) => c.ConfigureEnvironment(new EnvironmentPolicy
    {
        Weather = "Clear", OutdoorC = 21, Storyteller = false, RandomDiseases = false,
        RandomMentalStates = false, SuppressWildlife = true
    });

    private sealed class HomeFixture : FixtureProvider
    {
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
            ABMod.Settings.upperLevels = 1;
            ABMod.Settings.lowerLevels = 0;
            var tile = Enumerable.Range(0, Find.WorldGrid.TilesCount).Select(i => new PlanetTile(i))
                .First(t => t.Tile.PrimaryBiome == BiomeDefOf.Desert && t.Tile.hilliness == Hilliness.Flat
                    && !Find.WorldObjects.AnyMapParentAt(t));
            var parent = SettleUtility.AddNewHome(tile, Faction.OfPlayer);
            Current.Game.CurrentMap = GetOrGenerateMapUtility.GetOrGenerateMap(tile, new IntVec3(100, 1, 100), parent.def);
            c.Rebind(false);
            foreach (var map in Find.Maps.Where(m => m != c.Map).ToList()) Current.Game.DeinitAndRemoveMap(map, false);
            Configure(c);
            foreach (var pawn in c.Map.mapPawns.AllPawnsSpawned.ToList())
            {
                pawn.jobs?.StopAll();
                pawn.DeSpawn();
                Find.WorldPawns.PassToWorld(pawn, PawnDiscardDecideMode.KeepForever);
            }
            c.RemoveRejectedPawnRelations();
        }

        public override void Validate(Context c, string stage)
        {
            // The game can reload on the map the ship went to. The runner then sets the weather there only.
            var home = Find.Maps.MinBy(m => m.uniqueID);
            var bands = home.GetComponent<ABBandMap>();
            bool pass = home.Size.x == 100 && bands.bandCount == 2 && bands.surfaceBand == 0
                && home.mapPawns.AllPawnsSpawned.Count == 0 && (c.Map != home || Math.Abs(home.mapTemperature.OutdoorTemp - 21) < .01);
            c.Check("colony " + stage, pass, new { size = home.Size.ToString(), floors = bands?.bandCount, parent = home.Parent.def.defName,
                pawns = home.mapPawns.AllPawnsSpawned.Count, outdoors = home.mapTemperature.OutdoorTemp, maps = Find.Maps.Count });
            c.Event("fixture-validation", new { stage, supported = true, passed = pass, invariants = Contract.Invariants });
        }
    }

    public override void Setup(Context c)
    {
        home = c.Map;
        Prefs.MaxNumberOfPlayerSettlements = 5;
        Find.World.info.initialMapSize = new IntVec3(250, 1, 250);
        ABMod.Settings.askFloors = true;
        // floors=false, with decks=1, flies to a map without floors.
        ABV2.Enabled = c.Parameter("floors", "true") == "true";
        var bands = home.GetComponent<ABBandMap>();
        var center = bands.RectOfBand(0).CenterCell;
        Clear(center, TerrainDefOf.Sand);
        Clear(bands.Translate(center, 1), ABDefOf.AB_OpenAir);
        // tiled=true lays floors on the ground deck. VGE logs an error for each tiled cell damaged in a crash landing.
        foreach (var cell in CellRect.CenteredOn(center, 6).Cells)
        {
            home.terrainGrid.SetFoundation(cell, TerrainDefOf.Substructure);
            if (c.Parameter("tiled", "false") == "true") home.terrainGrid.SetTerrain(cell, TerrainDefOf.MetalTile);
        }

        Thing Spawn(string def, int x, int z)
        {
            var thing = GenSpawn.Spawn(c.Def<ThingDef>(def), center + new IntVec3(x, 0, z), home);
            thing.SetFaction(Faction.OfPlayer);
            return thing;
        }

        Spawn("GravAnchor", 10, 0);
        engine = (Building_GravEngine)Spawn("GravEngine", 0, 0);
        console = Spawn("PilotConsole", 0, 4).TryGetComp<CompPilotConsole>();
        foreach (int x in new[] { -4, 4 })
            Traverse.Create(((ThingWithComps)Spawn("LargeChemfuelTank", x, 0)).AllComps
                .Single(t => t.GetType().Name == "CompResourceStorage")).Method("AddResource", 750f).GetValue();
        for (int x = -6; x <= 4; x += 2) Spawn("LargeThruster", x, -6);
        foreach (var cell in CellRect.FromLimits(-6, -6, 6, 1).Cells) Spawn("VGE_HiddenAstrofuelPipe", cell.x, cell.z);
        if (c.Parameter("decks", "2") == "2")
            foreach (var offset in UpperDeck)
                home.terrainGrid.SetFoundation(bands.Translate(center, 1) + offset, TerrainDefOf.Substructure);
        engine.ForceSubstructureDirty();
    }

    // Hangs one cell over the edge of the 13x13 ground deck.
    protected static IEnumerable<IntVec3> UpperDeck => CellRect.FromLimits(-1, -4, 7, 4).Cells;

    private void Clear(IntVec3 root, TerrainDef terrain)
    {
        foreach (var cell in CellRect.CenteredOn(root, 15).Cells)
        {
            foreach (var thing in cell.GetThingList(home).ToList()) if (thing.def.destroyable) thing.Destroy();
            home.roofGrid.SetRoof(cell, null);
            home.terrainGrid.SetTerrain(cell, terrain);
            home.fogGrid.Unfog(cell);
        }
    }

    public override void Teardown(Context c)
    {
        ABV2.Enabled = true;
        patches.UnpatchAll(patches.Id);
    }

    private PlanetTile Tile(bool orbit, int sample)
    {
        var layer = orbit ? (PlanetLayer)Find.WorldGrid.Orbit : Find.WorldGrid.Surface;
        var from = Find.WorldGrid.GetTileCenter(home.Tile);
        return Enumerable.Range(0, layer.TilesCount).Select(i => new PlanetTile(i, layer))
            .Where(t => !Find.WorldObjects.AnyWorldObjectAt(t) && (orbit || t.Tile.hilliness == Hilliness.Flat
                && !t.Tile.Mutators.Any() && TileFinder.IsValidTileForNewSettlement(t, forGravship: true)))
            .OrderBy(t => (Find.WorldGrid.GetTileCenter(t) - from).sqrMagnitude).Skip(sample).First();
    }

    /// <summary>The world object VGE would make for this map, on a free tile close to home.</summary>
    protected MapParent Make(string name, int sample)
    {
        MapParent made;
        if (DefDatabase<SitePartDef>.GetNamedSilentFail(name) is { } part)
        {
            bool ground = name == "VGE_VacstoneMeteor";
            made = SiteMaker.MakeSite(part, Tile(!ground, sample), ground ? null
                    : name == "VGE_SalvagerStronghold" ? Faction.OfSalvagers : Faction.OfAncientsHostile, true, 500f,
                ground ? WorldObjectDefOf.Site : WorldObjectDefOf.ClaimableSpaceSite);
        }
        else
        {
            made = (MapParent)WorldObjectMaker.MakeWorldObject(DefDatabase<WorldObjectDef>.GetNamed(name));
            made.Tile = Tile(true, sample);
            if (made is SpaceMapParent space) space.preciousResource = DefDatabase<ThingDef>.GetNamed("MineableGold");
            var fields = Traverse.Create(made);
            if (name == "VGE_DerelictGravship")
            {
                // Insects, mechanoids, drones or pirates, as its quest picks.
                var type = fields.Field("threatType");
                var kind = Enum.ToObject(type.GetValueType(), sample % 4);
                type.SetValue(kind);
                fields.Field("threatPoints").SetValue(500f);
                made.SetFaction(kind.ToString() switch
                {
                    "Exoinsectoids" => Faction.OfInsects, "Mechanoids" => Faction.OfMechanoids,
                    "Pirates" => Faction.OfSalvagers, _ => Faction.OfAncientsHostile
                });
            }
            if (Threats.TryGetValue(name, out string threat))
            {
                var def = Threat(threat);
                fields.Field("threatDef").SetValue(def);
                made.SetFaction(Traverse.Create(def).Property("Worker").Property("EnemyFaction").GetValue<Faction>());
            }
        }
        Find.WorldObjects.Add(made);
        return made;
    }

    protected static Def Threat(string name) => (Def)GenGeneric.InvokeStaticMethodOnGenericType(typeof(DefDatabase<>),
        AccessTools.TypeByName("VanillaGravshipExpanded2.GravshipThreatDef"), "GetNamed", name, true);

    protected static Traverse<GravshipLandingMarker> Pending =>
        Traverse.Create(Find.GravshipController).Field<GravshipLandingMarker>("landingMarker");

    protected static AcceptanceReport CanLand(IntVec3 cell, Map map) => Landing(cell, map);
    private static readonly Func<IntVec3, Map, AcceptanceReport> Landing =
        AccessTools.Method("AsAboveSoBelow.ABGravshipLanding:Validate").CreateDelegate<Func<IntVec3, Map, AcceptanceReport>>();

    protected static List<string> Refusals(Gravship ship, IntVec3 at, Map map, bool groundDeck = false) => ship.Foundations.Keys
        .Where(k => !groundDeck || k.y == 0).Select(k => CanLand(at + k, map)).Where(r => !r.Accepted).Select(r => r.Reason).ToList();

    protected static CellRect Ground(Map map) => ABBands.CompOf(map) is { Banded: true } bands
        ? bands.RectOfBand(bands.surfaceBand) : new CellRect(0, 0, map.Size.x, map.Size.z);

    /// <summary>What the map's own generator put there: buildings and creatures. On the ground, upper floors
    /// get geysers, ruins and wildlife of their own, so only what belongs to the site counts.</summary>
    protected static List<Thing> Contents(Map map) => map.listerThings.AllThings.Where(t => t.Faction != Faction.OfPlayer
        && (t is Pawn || t is Building && t.def.building?.isNaturalRock != true && t.def.building?.isResourceRock != true)
        && (map.Tile.LayerDef.isSpace || t.Faction != null || t.def.defName.StartsWith("VGE_"))).ToList();

    protected static string Bounds(List<Thing> things) => things.Count == 0 ? null
        : CellRect.FromLimits(things.Min(t => t.Position.x), things.Min(t => t.Position.z),
            things.Max(t => t.Position.x), things.Max(t => t.Position.z)).ToString();

    protected static object Describe(IEnumerable<Thing> things, Map map) => things.Take(12)
        .Select(t => t.def.defName + "@" + t.Position + " level " + ABBands.CompOf(map)?.LevelOf(t.Position)).ToArray();
}

// Generate each map in LIST for the ship, without floors and then with them.
public sealed class VgeSweep : VgeShip
{
    public override string Id => "floors.gravship.vge.sweep";
    private Gravship ship;
    private IEnumerator<bool> work;
    private static List<string> errors;

    public override void Setup(Context c)
    {
        base.Setup(c);
        engine.launchInfo = new LaunchInfo { quality = 1 };
        // below=1 gives each map a basement, so the ground floor does not start at the map's bottom edge.
        Traverse.Create(Current.Game.GetComponent<ABGameComp>()).Property<(int above, int below)>("Floors").Value =
            (1, int.Parse(c.Parameter("below", "0")));
        patches.Patch(AccessTools.Method(typeof(Log), nameof(Log.Error), new[] { typeof(string) }),
            prefix: new HarmonyMethod(typeof(VgeSweep), nameof(Collect)));
        work = Sweep(c).GetEnumerator();
    }

    // VGE and VEF log errors of their own on some maps. Compare them with the run without floors.
    private static bool Collect(string text)
    {
        if (errors == null) return true;
        errors.Add(text);
        return false;
    }

    private static string Kind(string error) => Regex.Replace(error.Split('\n')[0], @"\d+", "#");

    public override bool AdvanceNative(Context c) => !work.MoveNext();

    private IEnumerable<bool> Sweep(Context c)
    {
        ship = GravshipUtility.GenerateGravship(engine);
        c.Check("ship has two decks", ship.Foundations.Keys.Select(k => k.y).Distinct().Count() == 2, new { ship.Foundations.Count });
        yield return true;
        foreach (string entry in c.Parameter("LIST", "").Split('+'))
        {
            var parts = entry.Split('~');
            var plain = new List<string>();
            foreach (bool floors in new[] { false, true })
            {
                Generate(c, entry, parts[0], parts.Length > 1 ? int.Parse(parts[1]) : 0, floors, plain);
                yield return true;
            }
        }
    }

    private void Generate(Context c, string label, string name, int sample, bool floors, List<string> plain)
    {
        var upper = ship.Foundations.Where(f => f.Key.y != 0).ToList();
        MapParent parent = null;
        Map map = null;
        string thrown = null;
        errors = new List<string>();
        try
        {
            if (!floors)
            {
                upper.ForEach(f => ship.Foundations.Remove(f.Key));
                ABV2.Enabled = false;
            }
            parent = Make(name, sample);
            var size = parent is Site site ? site.PreferredMapSize : parent.def.overrideMapSize ?? Find.World.info.initialMapSize;
            size.y = 1;
            map = GetOrGenerateMapUtility.GetOrGenerateMap(parent.Tile, size, parent.def, (IEnumerable<GenStepWithParams>)
                AccessTools.Method(typeof(GravshipUtility), "GetGenSteps").Invoke(null, new object[] { ship }));
        }
        catch (Exception e) { thrown = e.ToString(); }
        finally
        {
            ABV2.Enabled = true;
            if (!floors) upper.ForEach(f => ship.Foundations.Add(f.Key, f.Value));
        }
        if (map == null)
        {
            c.Check(label + (floors ? " generated" : " generated without floors"), false, new { thrown });
        }
        else if (!floors)
        {
            plainEdge = PadsOnEdge(map);
            c.Event("vge-control", new { label, size = map.Size.ToString(), banded = ABBands.CompOf(map)?.Banded == true,
                contents = Contents(map).Count,
                bounds = Bounds(Contents(map)), marker = Spot(map), refused = Pending.Value == null ? -1 : Refusals(ship, Pending.Value.Position, map, true).Count });
        }
        else
        {
            var bands = ABBands.CompOf(map);
            var ground = Ground(map);
            var contents = Contents(map);
            var stray = contents.Where(t => !ground.Contains(t.Position)).ToList();
            var marker = Pending.Value;
            var refused = marker == null ? null : Refusals(ship, marker.Position, map);
            int free = 0, tried = 0;
            foreach (var cell in ground.Cells.Where(x => x.x % 4 == 0 && x.z % 4 == 0))
            {
                tried++;
                if (ship.Foundations.Keys.All(k => CanLand(cell + k, map).Accepted)) free++;
            }
            c.Event("vge-map", new { label, size = map.Size.ToString(), bands = bands.bandCount, contents = contents.Count,
                bounds = Bounds(contents), marker = Spot(map), refused = refused?.Count, why = refused?.GroupBy(r => Regex.Replace(r, @"\([^)]*\)", ""))
                    .Select(g => g.Key + " x" + g.Count()).ToArray(), free, tried });
            c.Check(label + " has a floor for each deck", bands.Banded && bands.BandExists(bands.BandForLevel(1)));
            c.Check(label + " contents on the ground floor", stray.Count == 0, new { stray.Count, things = Describe(stray, map) });
            c.Check(label + " shuttle pad off the edge", PadsOnEdge(map) <= plainEdge, new { cells = PadsOnEdge(map), without = plainEdge });
            c.Check(label + " can be landed on", marker != null && free > 0, new { refused = refused?.Count, free, tried });
        }
        // The ship never lands, so do not leave the landing pending for the save.
        Pending.Value = null;
        Find.GravshipController.landingMap = null;
        Current.Game.CurrentMap = home;
        var now = map?.Parent;
        if (map != null) Current.Game.DeinitAndRemoveMap(map, false);
        foreach (var left in new[] { now, parent }) if (left?.Spawned == true) Find.WorldObjects.Remove(left);
        var logged = errors.Select(Kind).Distinct().ToList();
        c.Event("vge-errors", new { label, floors, errors = errors.GroupBy(Kind).Select(g => new { count = g.Count(), first = g.First() }).ToArray() });
        errors = null;
        if (!floors) plain.AddRange(logged);
        else c.Check(label + " logs no errors that need floors", !logged.Except(plain).Any(), new { extra = logged.Except(plain).ToArray() });
    }

    // VGE keeps the shuttle pads of its wrecks two cells inside the map.
    private int plainEdge;
    private static int PadsOnEdge(Map map) => Ground(map).Cells.Count(x => !Ground(map).ContractedBy(2).Contains(x)
        && x.GetTerrain(map).defName == "VGE_AncientSubstructure");

    private static string Spot(Map map)
    {
        if (Pending.Value is not { Spawned: true } marker) return null;
        return marker.Position + " on " + marker.Position.GetTerrain(map).defName;
    }

    public override void Assert(Context c) => c.Check("sweep finished", true);
}

// Fly to the map in TO, land, and save. decks=1 flies the ground deck alone.
public sealed class VgeFlight : VgeShip
{
    public override string Id => "floors.gravship.vge.flight";
    public override KnownGameError[] KnownGameErrors => Issue273.Rules;
    private IEnumerator<bool> work;
    private int pilotId, passengerId, engineId;
    private bool twoDecks, landed;
    private PlanetTile destination;
    private static string press, message;

    private static void Press(string label, bool active, ref bool __result)
    {
        if (press == null || !active || label != press || Event.current.type != EventType.Repaint) return;
        press = null;
        __result = true;
    }

    private static void Heard(string text) => message = text;

    public override void Setup(Context c)
    {
        base.Setup(c);
        twoDecks = c.Parameter("decks", "2") == "2";
        engineId = engine.thingIDNumber;
        press = message = null;
        patches.Patch(AccessTools.Method(typeof(Widgets), "ButtonText", new[] { typeof(Rect), typeof(string),
            typeof(bool), typeof(bool), typeof(bool), typeof(TextAnchor?) }), postfix: new HarmonyMethod(typeof(VgeFlight), nameof(Press)));
        patches.Patch(AccessTools.Method(typeof(Messages), nameof(Messages.Message), new[] { typeof(string), typeof(MessageTypeDef), typeof(bool) }),
            prefix: new HarmonyMethod(typeof(VgeFlight), nameof(Heard)));
        Prefs.GravshipCutscenes = false;
        work = Fly(c).GetEnumerator();
    }

    private int Crew(Context c, IntVec3 cell)
    {
        var pawn = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer,
            forceGenerateNewPawn: true, canGeneratePawnRelations: false));
        pawn.apparel.DestroyAll();
        foreach (string def in new[] { "Apparel_Vacsuit", "Apparel_VacsuitHelmet" })
            pawn.apparel.Wear((Apparel)ThingMaker.MakeThing(c.Def<ThingDef>(def)));
        GenSpawn.Spawn(pawn, cell, home);
        pawn.drafter.Drafted = true;
        return pawn.thingIDNumber;
    }

    public override bool AdvanceNative(Context c) => !work.MoveNext();

    // Press the first button of whatever VGE or this mod asks, as a player who agrees would.
    private readonly List<string> asked = new();
    private bool Answer(Context c)
    {
        var dialog = Find.WindowStack.Windows.OfType<Dialog_MessageBox>().LastOrDefault();
        if (dialog == null) return false;
        string text = dialog.GetType().Name + ": " + dialog.text.ToString().Split('\n')[0];
        if (!asked.Contains(text)) { asked.Add(text); c.Event("vge-dialog", new { text, button = dialog.buttonAText }); }
        press = dialog.buttonAText;
        return true;
    }

    private IEnumerable<bool> Fly(Context c)
    {
        string to = c.Parameter("TO", "");
        c.ReleaseForNativeTransition();
        MapParent target = null;
        bool threat = Threats.TryGetValue(to, out string threatName);
        if (threat)
        {
            // VGE sizes the attack by the colony's wealth, and logs errors when that buys no enemies.
            foreach (var cell in CellRect.CenteredOn(engine.Position + new IntVec3(12, 0, 7), 2).Cells)
                GenSpawn.Spawn(ThingDefOf.Gold, cell, home).stackCount = 500;
            home.wealthWatcher.ForceRecount();
            // Start the attack through VGE's own code. It makes the map at once.
            var combat = Traverse.Create(AccessTools.TypeByName("VanillaGravshipExpanded2.WorldComponent_GravshipCombat")).Field("Instance");
            var def = Threat(threatName);
            Traverse.Create(combat.GetValue()).Field("activeThreatDef").SetValue(def);
            Traverse.Create(def).Property("Worker").Method("SpawnThreat", new[] { typeof(bool) }, new object[] { false }).GetValue();
            for (int i = 0; i < 600 && target?.HasMap != true; i++)
            {
                yield return true;
                target = Find.WorldObjects.AllWorldObjects.OfType<MapParent>().FirstOrDefault(p => p.def.defName == to);
            }
            if (target?.HasMap != true) throw new InvalidOperationException("VGE made no map for " + to);
            for (int i = 0; i < 10; i++) yield return true;
            c.Check("attack map has only the ship's floors", Count(target.Map) == (twoDecks ? 2 : 1), new { floors = Count(target.Map) });
            // The enemy ships land a little after the attack starts.
            var landing = AccessTools.TypeByName("VanillaGravshipExpanded.LandingStructureBase");
            int started = Find.TickManager.TicksGame;
            while (target.Map.listerThings.AllThings.Any(landing.IsInstanceOfType) && Find.TickManager.TicksGame < started + 4000) yield return true;
            for (int i = 0; i < 10; i++) yield return true;
            var enemies = Contents(target.Map);
            c.Check("the enemy is there", enemies.Count > 0 && !enemies.Any(landing.IsInstanceOfType),
                new { enemies.Count, bounds = Bounds(enemies), ticks = Find.TickManager.TicksGame - started });
            Find.CameraDriver.SetRootPosAndSize(Ground(target.Map).CenterCell.ToVector3Shifted(), 40f);
            for (int i = 0; i < 5; i++) yield return true;
            ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(c.Output, "enemy.png"));
            for (int i = 0; i < 3; i++) yield return true;
            Current.Game.CurrentMap = home;
        }
        else target = Make(to, int.Parse(c.Parameter("sample", "0")));
        destination = target.Tile;
        var targetDef = target.def;

        pilotId = Crew(c, engine.Position + IntVec3.South * 3);
        if (twoDecks) passengerId = Crew(c, ABBands.CompOf(home).Translate(engine.Position, 1) + IntVec3.South * 3);
        if (target.RequiresSignalJammerToReach)
            GenSpawn.Spawn(c.Def<ThingDef>("SignalJammer"), engine.Position + new IntVec3(-3, 0, 4), home).SetFaction(Faction.OfPlayer);
        engine.launchInfo = new LaunchInfo { pilot = Locate(home, pilotId) as Pawn, quality = 1 };
        // VGE's ritual records where the launch began. This test starts after the ritual.
        Traverse.Create(AccessTools.Method("VanillaGravshipExpanded.LaunchInfo_ExposeData_Patch:ExtendedInfo")
            .Invoke(null, new object[] { engine.launchInfo, true })).Field("launchSourceTile").SetValue(home.Tile);
        bool path = GravshipUtility.TryGetPathFuelCost(home.Tile, destination, out float cost, out int distance, 10f, engine.FuelUseageFactor);
        c.Check("ship ready", engine.CanLaunch(console).Accepted && engine.ValidSubstructure.Count == 169 + (twoDecks ? 81 : 0),
            new { engine.CanLaunch(console).Reason, engine.ValidSubstructure.Count });
        int reach = Traverse.Create(console).Method("GetMaxLaunchDistance", destination.Layer).GetValue<int>();
        c.Check("in range", path && cost <= engine.TotalFuel && distance <= reach,
            new { cost, distance, engine.TotalFuel, reach, destination = destination.ToString() });
        float fuel = engine.TotalFuel;

        console.StartChoosingDestination_NewTemp();
        for (int i = 0; i < 30; i++)
        {
            if (i == 10)
            {
                Find.WorldInterface.SelectedTile = destination;
                Find.WorldCameraDriver.JumpTo(Find.WorldGrid.GetTileCenter(destination));
            }
            yield return true;
        }
        message = null;
        press = "Next".Translate();
        int waited = 0;
        while (!Find.GravshipController.LandingAreaConfirmationInProgress)
        {
            yield return true;
            if (Answer(c)) continue;
            // The picker opens again when the destination is refused.
            if (press == null && Find.TilePicker.Active && engine.Spawned && ++waited > 60)
            {
                ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(c.Output, "refused.png"));
                for (int i = 0; i < 5; i++) yield return true;
                c.Check("destination accepted", false, new { to, message, floors = Count(target.HasMap ? target.Map : null) });
                Find.TilePicker.StopTargeting();
                foreach (var pawn in home.mapPawns.FreeColonistsSpawned.ToList()) pawn.Destroy();
                foreach (bool step in Finish(c)) yield return step;
                yield break;
            }
        }
        c.Check("destination accepted", true, new { to, asked });

        var map = Current.Game.FindMap(destination);
        var bands = ABBands.CompOf(map);
        var marker = Pending.Value;
        var ship = marker.gravship;
        var contents = Contents(map);
        var stray = contents.Where(t => !Ground(map).Contains(t.Position)).ToList();
        c.Event("vge-arrival", new { to, size = map.Size.ToString(), floors = Count(map), contents = contents.Count, bounds = Bounds(contents), parent = map.Parent.def.defName,
            above = bands?.Banded == true ? bands.RectOfBand(bands.BandForLevel(1)).Cells.GroupBy(x => x.GetTerrain(map).defName).Select(g => g.Key + " x" + g.Count()).ToArray() : null });
        c.Check("arrived at the chosen map", map.Parent.def == targetDef || map.Parent is Settlement, new { parent = map.Parent.def.defName });
        if (twoDecks) c.Check("map has a floor for each deck", bands?.Banded == true && bands.BandExists(bands.BandForLevel(1)));
        c.Check("contents on the ground floor", stray.Count == 0, new { stray.Count, things = Describe(stray, map) });
        Current.Game.CurrentMap = map;
        for (int i = 0; i < 5; i++) yield return true;

        // Take the suggested spot, or the nearest one that takes the whole ship.
        // On a map that already existed the marker follows the mouse until the player places it. Land away from the enemy.
        var ground = Ground(map);
        bool placed = marker.Spawned;
        var suggested = placed ? marker.Position : new IntVec3(ground.minX + 25, 0, ground.minZ + 25);
        var refused = Refusals(ship, suggested, map);
        if (refused.Count > 0 || !placed)
        {
            var spot = ground.Cells.OrderBy(x => x.DistanceToSquared(suggested)).Where(x => (x.x + x.z) % 3 == 0)
                .FirstOrDefault(x => ship.Foundations.Keys.All(k => CanLand(x + k, map).Accepted
                    && (placed || (x + k).GetFirstBuilding(map) == null)));
            c.Check("another spot is free", spot != default(IntVec3), new { refused = refused.Count, first = refused.FirstOrDefault(), spot = spot.ToString() });
            // The marker's root is off the clicked cell when the ship is an even number of cells wide.
            Find.GravshipController.MoveDesignator().DesignateSingleCell(spot);
            if (marker.Position != spot) Find.GravshipController.MoveDesignator().DesignateSingleCell(spot + spot - marker.Position);
            for (int i = 0; i < 5; i++) yield return true;
            c.Check("marker moved", marker.Spawned && marker.Position == spot, new { suggested = suggested.ToString(), at = marker.Position.ToString() });
        }
        c.Event("vge-spot", new { suggested = suggested.ToString(), at = marker.Position.ToString(), refused = refused.Count });
        var root = marker.Position;
        press = "ConfirmLandGravship".Translate();
        while (Current.Game.Gravship != null || !engine.Spawned)
        {
            yield return true;
            Answer(c);
        }
        landed = true;
        c.Check("launch spent fuel", engine.TotalFuel < fuel, new { before = fuel, after = engine.TotalFuel });
        c.Check("engine at the marker", engine.Map == map && engine.Position == root, new { at = engine.Position.ToString(), root = root.ToString() });
        CheckShip(c, "landed");
        int end = Find.TickManager.TicksGame + 120;
        while (Find.TickManager.TicksGame < end) yield return true;
        for (int level = 0; level <= (twoDecks ? 1 : 0); level++)
        {
            Current.Game.CurrentMap = map;
            var at = engine.Position;
            if (bands?.Banded == true)
            {
                ABBandView.SetBand(map, bands.BandForLevel(level), false);
                at = bands.Translate(at, bands.BandForLevel(level));
            }
            for (int i = 0; i < 12; i++)
            {
                Find.WindowStack.TryRemove(typeof(LudeonTK.EditWindow_Log), false);
                Find.CameraDriver.SetRootPosAndSize(at.ToVector3Shifted(), 16f);
                if (i == 8) ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(c.Output, "level" + level + ".png"));
                yield return true;
            }
        }
        foreach (bool step in Finish(c)) yield return step;
    }

    private IEnumerable<bool> Finish(Context c)
    {
        Current.Game.CurrentMap = home;
        yield return true;
        c.AcquireNativeMap();
        Configure(c);
    }

    private static int Count(Map map) => map == null ? 0 : ABBands.CompOf(map) is { Banded: true } bands ? bands.bandCount : 1;

    private static Thing Locate(Map map, int id) => map.listerThings.AllThings.FirstOrDefault(t => t.thingIDNumber == id);

    private void CheckShip(Context c, string stage)
    {
        var map = Current.Game.FindMap(destination);
        var motor = (Building_GravEngine)Locate(map, engineId);
        var bands = ABBands.CompOf(map);
        int Missing(IntVec3 root, IEnumerable<IntVec3> deck) =>
            deck.Count(k => map.terrainGrid.FoundationAt(root + k)?.IsSubstructure != true);
        c.Check(stage + " ground deck on the ground floor", Ground(map).Contains(motor.Position)
            && Missing(motor.Position, CellRect.FromLimits(-6, -6, 6, 6).Cells) == 0,
            new { missing = Missing(motor.Position, CellRect.FromLimits(-6, -6, 6, 6).Cells) });
        if (twoDecks)
        {
            var above = bands.Translate(motor.Position, bands.BandForLevel(1));
            c.Check(stage + " upper deck one floor up", Missing(above, UpperDeck) == 0, new { missing = Missing(above, UpperDeck) });
        }
        if (stage != "landed") return;
        foreach (var (id, level) in twoDecks ? new[] { (pilotId, 0), (passengerId, 1) } : new[] { (pilotId, 0) })
        {
            var pawn = Locate(map, id) as Pawn;
            c.Check("person kept to deck " + level, pawn is { Dead: false } && (bands?.Banded == true ? bands.LevelOf(pawn.Position) : 0) == level,
                new { at = pawn?.Position.ToString() });
        }
    }

    public override void Assert(Context c)
    {
        if (landed) CheckShip(c, "settled");
    }

    public override void AfterReload(Context c)
    {
        if (landed) CheckShip(c, "reloaded");
    }
}

// VGE asks for the destination before the ritual. On a ship that has flown before, with something above it.
public sealed class VgeRelaunch : VgeShip
{
    public override string Id => "floors.gravship.vge.relaunch";
    public override KnownGameError[] KnownGameErrors => Issue273.Rules;
    private IEnumerator<bool> work;
    private Pawn pilot;
    private static string press, heard;
    private static void Heard(string text) => heard = text;

    private static void Press(string label, bool active, ref bool __result)
    {
        if (press == null || !active || label != press || Event.current.type != EventType.Repaint) return;
        press = null;
        __result = true;
    }

    public override void Setup(Context c)
    {
        base.Setup(c);
        press = null;
        ABMod.Settings.askFloors = false;
        Prefs.GravshipCutscenes = false;
        if (c.Parameter("anchor", "true") != "true")
            foreach (var anchor in home.listerThings.ThingsOfDef(ThingDefOf.GravAnchor).ToList()) anchor.Destroy();
        patches.Patch(AccessTools.Method(typeof(Widgets), "ButtonText", new[] { typeof(Rect), typeof(string),
            typeof(bool), typeof(bool), typeof(bool), typeof(TextAnchor?) }), postfix: new HarmonyMethod(typeof(VgeRelaunch), nameof(Press)));
        patches.Patch(AccessTools.Method(typeof(Messages), nameof(Messages.Message), new[] { typeof(string), typeof(MessageTypeDef), typeof(bool) }),
            prefix: new HarmonyMethod(typeof(VgeRelaunch), nameof(Heard)));
        work = Fly(c).GetEnumerator();
    }

    public override bool AdvanceNative(Context c) => !work.MoveNext();

    private static Dialog_MessageBox Box => Find.WindowStack.Windows.OfType<Dialog_MessageBox>().LastOrDefault();
    private static bool Ritual => Find.WindowStack.Windows.OfType<Dialog_BeginGravshipLaunch>().Any();
    private static object Look() => new { picker = Find.TilePicker.Active, ritual = Ritual, box = Box?.text.ToString() };
    private static IEnumerable<bool> Frames(int count) { for (int i = 0; i < count; i++) yield return true; }

    private void UseConsole() => ((Precept_Ritual)pilot.Ideo.GetPrecept(PreceptDefOf.GravshipLaunch)).ShowRitualBeginWindow(console.parent, null, pilot);

    private IEnumerable<bool> Fly(Context c)
    {
        bool anchored = c.Parameter("anchor", "true") == "true";
        c.ReleaseForNativeTransition();
        pilot = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer,
            forceGenerateNewPawn: true, canGeneratePawnRelations: false,
            validatorPostGear: p => !p.WorkTagIsDisabled(WorkTags.Intellectual)));
        GenSpawn.Spawn(pilot, engine.Position + IntVec3.South * 3, home);
        var old = engine.launchInfo = new LaunchInfo { pilot = pilot, quality = 1 };

        // A wall on the roof over one cell. By default a corner of the ground deck, clear of the upper deck.
        string block = c.Parameter("block", "corner");
        bool lift = c.Parameter("gravlift", "false") == "true", full = c.Parameter("full", "false") == "true";
        if (block == "optimizer") GenSpawn.Spawn(c.Def<ThingDef>("FuelOptimizer"), engine.Position + new IntVec3(-6, 0, 5), home).SetFaction(Faction.OfPlayer);
        var corner = engine.Position + (block == "engine" ? IntVec3.Zero : block == "tank" ? new IntVec3(4, 0, 0) : new IntVec3(-6, 0, 6));
        home.roofGrid.SetRoof(corner, RoofDefOf.RoofConstructed);
        foreach (bool f in Frames(10)) yield return f;
        var wall = GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.Steel), ABBands.CompOf(home).Translate(corner, 1), home);
        foreach (bool f in Frames(5)) yield return f;
        c.Check("wall stands above the ship", wall.Spawned && engine.ValidSubstructure.Contains(corner));

        for (int attempt = 1; attempt <= 2 && !lift; attempt++)
        {
            UseConsole();
            foreach (bool f in Frames(10)) yield return f;
            ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(c.Output, "attempt" + attempt + ".png"));
            foreach (bool f in Frames(3)) yield return f;
            c.Check("attempt " + attempt + " opens the world map first", Find.TilePicker.Active && !Ritual && Box == null, Look());
            if (attempt == 2) break;
            press = (Box?.buttonBText ?? "Cancel".Translate()).ToString();
            foreach (bool f in Frames(15)) yield return f;
            c.Check("cancelled", press == null && !Find.TilePicker.Active && !Ritual, Look());
        }
        if (!lift && !Find.TilePicker.Active)
        {
            // The first failure already decides the case.
            foreach (var window in Find.WindowStack.Windows.Where(w => w is Dialog_MessageBox || w is Dialog_BeginGravshipLaunch).ToList()) window.Close(false);
            foreach (bool f in Finish(c)) yield return f;
            yield break;
        }

        var center = Find.WorldGrid.GetTileCenter(home.Tile);
        var near = Enumerable.Range(0, Find.WorldGrid.TilesCount).Select(i => new PlanetTile(i))
            .Where(t => t.tileId != 0 && t != home.Tile && TileFinder.IsValidTileForNewSettlement(t, forGravship: true))
            .OrderBy(t => (Find.WorldGrid.GetTileCenter(t) - center).sqrMagnitude).Take(4000).ToList();
        // Without its full tank the ship cannot pay for the farthest trip the whole ship can make.
        if (block == "tank")
            Traverse.Create(((ThingWithComps)(engine.Position + new IntVec3(-4, 0, 0)).GetFirstBuilding(home)).AllComps
                .Single(x => x.GetType().Name == "CompResourceStorage")).Method("DrawResource", 700f).GetValue();
        int reach = Traverse.Create(console).Method("GetMaxLaunchDistance", home.Tile.Layer).GetValue<int>();
        var target = block != "tank" ? near[5] : near.OrderByDescending(t => GravshipUtility.TryGetPathFuelCost(home.Tile, t, out float cost, out int distance,
            10f, engine.FuelUseageFactor) && cost <= engine.TotalFuel && distance <= reach ? cost : -1).First();
        if (block == "optimizer")
        {
            // Ten tiles cost 85 with the optimizer and 100 without it.
            target = near.First(t => GravshipUtility.TryGetPathFuelCost(home.Tile, t, out _, out int distance, 10f, engine.FuelUseageFactor) && distance == 10);
            GravshipUtility.TryGetPathFuelCost(home.Tile, target, out float whole, out _, 10f, engine.FuelUseageFactor);
            c.Check("the optimizer saves fuel", Mathf.Approximately(whole, 85), new { whole, engine.FuelUseageFactor });
            if (!full) Drain(92);
        }
        if (lift)
        {
            Drain(30);
            target = Find.WorldGrid.Orbit.GetClosestTile_NewTemp(home.Tile);
            var gravlift = (Building)GenSpawn.Spawn(c.Def<ThingDef>("VGE_Gravlift"), engine.Position + new IntVec3(4, 0, 4), home);
            gravlift.SetFaction(Faction.OfPlayer);
            foreach (bool f in Frames(5)) yield return f;
            var launch = gravlift.GetGizmos().OfType<Command_Action>().Single(g => g.defaultLabel == "VGE_LaunchToOrbit".Translate());
            c.Check("gravlift is ready", !launch.Disabled, new { launch.disabledReason, engine.TotalFuel });
            launch.action();
        }
        else Find.WorldInterface.SelectedTile = target;
        heard = null;
        press = lift ? null : "Next".Translate().ToString();
        for (int i = 0; i < 600 && !Ritual; i++)
        {
            yield return true;
            if (press == null && Box is { } box) press = box.buttonAText;
        }
        if (!Ritual) throw new InvalidOperationException("No launch window for tile " + target + ": " + heard + " " + Look());
        // The window can make the only colonist an engineer, which leaves no pilot.
        var roles = Traverse.Create(Find.WindowStack.Windows.OfType<Dialog_BeginGravshipLaunch>().Single()).Field("assignments").GetValue<RitualRoleAssignments>();
        var role = roles.GetRole("pilot");
        if (!roles.AssignedPawns(role).Contains(pilot) && !roles.TryAssign(pilot, role, out _))
            throw new InvalidOperationException("No pilot: " + roles.PawnNotAssignableReason(pilot, role));
        press = "Begin".Translate();
        int limit = Find.TickManager.TicksGame + 4000;
        for (int i = 0; engine.launchInfo == old; i++)
        {
            if (i == 2990) ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(c.Output, "stalled.png"));
            if (i > 3000 || Find.TickManager.TicksGame > limit)
                throw new InvalidOperationException("The ritual did not finish: " + heard + " " + press + " " + string.Join(", ", Find.WindowStack.Windows.Where(w => w.forcePause)));
            Find.TickManager.CurTimeSpeed = TimeSpeed.Ultrafast;
            yield return true;
        }
        foreach (bool f in Frames(5)) yield return f;
        string warning = "AB_GravshipObstructed".Translate(1).RawText;
        c.Check("confirmation warns about the obstruction", Box?.text.RawText.Contains(warning) == true, Look());
        ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(c.Output, "confirmation.png"));
        foreach (bool f in Frames(3)) yield return f;
        if (!anchored)
        {
            press = Box.buttonBText;
            foreach (bool f in Frames(10)) yield return f;
            UseConsole();
            foreach (bool f in Frames(10)) yield return f;
            c.Check("refusing the confirmation lets the player choose again", Find.TilePicker.Active && !Ritual, Look());
            Find.TilePicker.StopTargeting();
            foreach (bool f in Finish(c)) yield return f;
            yield break;
        }
        if (block != "corner" && !full)
        {
            float fuel = engine.TotalFuel;
            string expected = block == "engine" ? "CannotLaunchNoEngine".Translate() : "CannotLaunchNotEnoughFuel".Translate().CapitalizeFirst();
            press = Box.buttonAText;
            foreach (bool f in Frames(30)) yield return f;
            c.Check("launch refused with vanilla's reason", heard == expected, new { heard, expected });
            c.Check("ship and fuel stay", Current.Game.Gravship == null && !WorldComponent_GravshipController.CutsceneInProgress
                && engine.Spawned && engine.TotalFuel == fuel, new { fuel, now = engine.TotalFuel });
            wall.Destroy();
            home.roofGrid.SetRoof(corner, null);
            foreach (bool f in Finish(c)) yield return f;
            yield break;
        }
        int deck = engine.ValidSubstructure.Count;
        press = Box.buttonAText;
        heard = null;
        for (int i = 0; i < 3000 && Current.Game.Gravship == null; i++) yield return true;
        var ship = Current.Game.Gravship ?? throw new InvalidOperationException("The ship did not leave: " + heard);
        if (lift || full)
        {
            float paid = Traverse.Create(AccessTools.Method("VanillaGravshipExpanded.LaunchInfo_ExposeData_Patch:ExtendedInfo")
                .Invoke(null, new object[] { engine.launchInfo, false })).Field("lastCost").GetValue<float>();
            c.Check("the trip costs what the remaining decks need", Mathf.Approximately(paid, lift ? 20 : 100), new { paid });
        }
        c.Check("ship flies to the chosen tile", ship.destinationTile == target, new { target = target.ToString(), went = ship.destinationTile.ToString() });
        c.Check("only the blocked corner stays", ship.Foundations.Count == deck - 1 && home.terrainGrid.FoundationAt(corner)?.IsSubstructure == true,
            new { deck, flew = ship.Foundations.Count });
        foreach (bool f in Finish(c)) yield return f;
    }

    private void Drain(float left)
    {
        foreach (int x in new[] { -4, 4 })
        {
            var tank = Traverse.Create(((ThingWithComps)(engine.Position + new IntVec3(x, 0, 0)).GetFirstBuilding(home)).AllComps
                .Single(t => t.GetType().Name == "CompResourceStorage"));
            for (int i = 0; i < 750 && engine.TotalFuel > left + 1; i++) tank.Method("DrawResource", 1f).GetValue();
        }
        if (engine.TotalFuel > left + 1 || engine.TotalFuel < left - 5) throw new InvalidOperationException("Fuel is " + engine.TotalFuel);
    }

    private IEnumerable<bool> Finish(Context c)
    {
        if (pilot.Spawned) pilot.Destroy();
        // Vanilla draws the ritual's area for a moment longer, and warns when saving a lord that has gone.
        home.lordManager.stencilDrawers.Clear();
        CameraJumper.TryHideWorld();
        Current.Game.CurrentMap = home;
        yield return true;
        c.AcquireNativeMap();
        Configure(c);
    }

    public override void Assert(Context c) { }
}

// VGE's pilot ability takes off at once, without a ritual or a confirmation.
public sealed class VgeEmergency : VgeShip
{
    public override string Id => "floors.gravship.vge.emergency";
    public override KnownGameError[] KnownGameErrors => Issue273.Rules;
    private IEnumerator<bool> work;

    public override void Setup(Context c)
    {
        base.Setup(c);
        ABMod.Settings.askFloors = false;
        Prefs.GravshipCutscenes = c.Parameter("cutscene", "false") == "true";
        work = Fly(c).GetEnumerator();
    }

    public override bool AdvanceNative(Context c) => !work.MoveNext();

    private IEnumerable<bool> Fly(Context c)
    {
        c.ReleaseForNativeTransition();
        string block = c.Parameter("block", "corner");
        var pilot = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer,
            forceGenerateNewPawn: true, canGeneratePawnRelations: false));
        GenSpawn.Spawn(pilot, engine.Position + IntVec3.South * 3, home);
        var cell = engine.Position + (block == "engine" ? new IntVec3(1, 0, 1) : block == "tank" ? new IntVec3(4, 0, 0) : new IntVec3(-6, 0, 6));
        Thing wall = null;
        if (block != "none")
        {
            home.roofGrid.SetRoof(cell, RoofDefOf.RoofConstructed);
            for (int i = 0; i < 10; i++) yield return true;
            wall = GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.Steel), ABBands.CompOf(home).Translate(cell, 1), home);
        }
        for (int i = 0; i < 10; i++) yield return true;

        int deck = engine.ValidSubstructure.Count;
        float fuel = engine.TotalFuel;
        var tanks = new[] { -4, 4 }.Select(x => ((ThingWithComps)(engine.Position + new IntVec3(x, 0, 0)).GetFirstBuilding(home)).AllComps
            .Single(t => t.GetType().Name == "CompResourceStorage")).ToArray();
        float[] Stored() => tanks.Select(t => Traverse.Create(t).Property("AmountStored").GetValue<float>()).ToArray();
        var before = Stored();
        var def = c.Def<AbilityDef>("VGE_EmergencyLaunch");
        pilot.abilities.GainAbility(def);
        var effect = pilot.abilities.GetAbility(def).comps.OfType<CompAbilityEffect>().Single(x => x.GetType().Name == "CompAbilityEmergencyLaunch");
        bool valid = effect.Valid((LocalTargetInfo)console.parent, true);
        c.Check("the ability needs the engine to leave", valid == (block != "engine"), new { block, valid });
        c.Check("checking the target changes nothing", engine.ValidSubstructure.Count == deck && engine.TotalFuel == fuel);
        effect.Apply(console.parent, LocalTargetInfo.Invalid);
        if (block == "engine")
        {
            for (int i = 0; i < 60; i++) yield return true;
            c.Check("ship and fuel stay", Current.Game.Gravship == null && !WorldComponent_GravshipController.CutsceneInProgress
                && engine.Spawned && engine.TotalFuel == fuel && engine.ValidSubstructure.Count == deck, new { fuel, now = engine.TotalFuel });
            wall.Destroy();
            home.roofGrid.SetRoof(cell, null);
        }
        else
        {
            for (int i = 0; i < 3000 && Current.Game.Gravship == null; i++) yield return true;
            var ship = Current.Game.Gravship ?? throw new InvalidOperationException("The ship did not leave");
            int left = block == "none" ? 0 : 1;
            c.Check("only the blocked cell stays", ship.Foundations.Count == deck - left && (left == 0
                || wall.Spawned && home.terrainGrid.FoundationAt(cell)?.IsSubstructure == true), new { deck, flew = ship.Foundations.Count });
            float paid = Traverse.Create(AccessTools.Method("VanillaGravshipExpanded.LaunchInfo_ExposeData_Patch:ExtendedInfo")
                .Invoke(null, new object[] { engine.launchInfo, false })).Field("lastCost").GetValue<float>();
            var after = Stored();
            c.Check("only tanks that leave pay", paid >= 50 && after[0] < before[0]
                && (after[1] == before[1]) == (block == "tank"), new { paid, before, after });
        }
        for (int i = 0; i < 6000 && WorldComponent_GravshipController.CutsceneInProgress; i++) yield return true;
        if (pilot.Spawned) pilot.Destroy();
        CameraJumper.TryHideWorld();
        Current.Game.CurrentMap = home;
        yield return true;
        c.AcquireNativeMap();
        Configure(c);
    }

    public override void Assert(Context c) { }
}

// Grav fields of the extender, the amplifier and the dilutor on both floors.
public sealed class VgeFields : VgeShip
{
    public override string Id => "floors.gravship.vge.fields";

    public override void Setup(Context c)
    {
        base.Setup(c);
        var bands = ABBands.CompOf(home);
        IntVec3 At(int level, int x, int z = 0) => bands.Translate(engine.Position, level) + new IntVec3(x, 0, z);
        // A deck on both floors that runs past the engine's own field.
        for (int level = 0; level < 2; level++)
            foreach (var cell in CellRect.FromLimits(At(level, 7, -2), At(level, 19, 2)).Cells)
                if (home.terrainGrid.FoundationAt(cell) == null) home.terrainGrid.SetFoundation(cell, TerrainDefOf.Substructure);
        int Reach(int level) => Enumerable.Range(0, 45).TakeWhile(x => At(level, x).InBounds(home) && GravshipUtility.InsideFootprint(At(level, x), home)).Count() - 1;
        int own = Reach(0);
        c.Check("engine field on both floors", Reach(1) == own, new { own, upper = Reach(1) });

        // The dilutor lowers the ship's size limit. Extenders make up for that.
        void Field(string def, int level, bool deck, int extenders = 0)
        {
            var extra = Enumerable.Range(0, extenders).Select(i => GenSpawn.Spawn(c.Def<ThingDef>("GravFieldExtender"), At(0, -5, 2 + i), home)).ToList();
            foreach (var thing in extra) thing.SetFaction(Faction.OfPlayer);
            var maker = GenSpawn.Spawn(ThingMaker.MakeThing(c.Def<ThingDef>(def)), At(level, 7), home);
            maker.SetFaction(Faction.OfPlayer);
            engine.ForceSubstructureDirty();
            int expected = 7 + (int)maker.TryGetComp<CompSubstructureFootprint>().Props.radius;
            c.Check(def + " on level " + level + " covers both floors", Reach(0) == expected && Reach(1) == expected,
                new { expected, ground = Reach(0), upper = Reach(1) });
            if (deck) c.Check(def + " on level " + level + " keeps the long upper deck", engine.ValidSubstructure.Contains(At(1, 19)), new { engine.ValidSubstructure.Count });
            maker.Destroy();
            foreach (var thing in extra) thing.Destroy();
            engine.ForceSubstructureDirty();
        }
        Field("GravFieldExtender", 0, true);
        Field("GravFieldExtender", 1, true);
        Field("VGE_GravFieldAmplifier", 0, true);
        Field("VGE_GravFieldAmplifier", 1, true);
        Field("VGE_GravFieldDilutor", 0, true, 4);

        var extender = c.Def<ThingDef>("GravFieldExtender");
        bool Allows(int level, int x) => extender.PlaceWorkers.All(w => w.AllowsPlacing(extender, At(level, x, 3), Rot4.North, home).Accepted);
        foreach (int x in new[] { 3, 14 })
            c.Check("extender placement at " + x + " is the same on both floors", Allows(0, x) == (x == 3) && Allows(1, x) == Allows(0, x),
                new { x, ground = Allows(0, x), upper = Allows(1, x) });
        var amplifier = GenSpawn.Spawn(ThingMaker.MakeThing(c.Def<ThingDef>("VGE_GravFieldAmplifier")), At(0, 7), home);
        c.Check("an amplifier below lets an extender stand farther out", Allows(0, 14) && Allows(1, 14));
        amplifier.Destroy();
        engine.ForceSubstructureDirty();
    }

    public override bool AdvanceNative(Context c) => true;
    public override void Assert(Context c) { }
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

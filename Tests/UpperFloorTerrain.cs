// #160. Append this file to Tests/MountainRim.cs for one RWTF adapter. Run aasb.upper-floor-terrain
// with initialWorldRecipe finite-no-pawn-v2, Core, Harmony and AASB. Parameters and controls below
// are for width 126, Mountainous, tile 13/TemperateForest/71001 or 107/BorealForest/71003.
// mode = natural (default), live, plain (no dressing), single, upper3, or late (synthetic, two up).
// For compatibility runs, old = absolute output directory of the same case run on the legacy writer.
// Keep its untouched checkpoint and first.terrain. Default comparison is exact.
// Only import=dev-ad156aa selects the recorded tile 13 dev checkpoint and its #68 expectation.
public sealed class UpperFloorFixture : MountainRimFixture
{
    public override FixtureContract Contract
    {
        get
        {
            var contract = base.Contract;
            contract.Id = "aasb-upper-floor-terrain";
            contract.Intent = "Check generated upper terrain and support changes across native reloads";
            contract.Interventions = contract.Interventions.Concat(new[] {
                "level-and-dressing-settings", "optional-live-support-changes",
                "optional-synthetic-dressing", "extra-native-loads"
            }).ToArray();
            contract.Invariants = new Dictionary<string, double> { { "width", 126 } };
            return contract;
        }
    }

    protected override void ConfigureLevels(Context c)
    {
        string mode = c.Parameter("mode", "natural");
        var settings = ABMod.Settings;
        settings.upperLevels = mode == "single" ? 0 : mode == "upper3" ? 3 : mode == "late" ? 2 : 1;
        settings.lowerLevels = mode == "single" ? 0 : 1;
        settings.bandFeatures = settings.bandLandmarks = mode != "plain";
        c.Event("level-settings", new { mode, settings.upperLevels, settings.lowerLevels,
            settings.bandFeatures, settings.bandLandmarks });
    }

    public override void Setup(Context c)
    {
        string tile = c.Parameter("tile"), mode = c.Parameter("mode", "natural");
        bool supported = tile == "13" && c.Parameter("seed") == "71001" ||
                         tile == "107" && c.Parameter("seed") == "71003" && mode == "natural";
        if (!supported || c.Parameter("width", "126") != "126" ||
            !new[] { "natural", "plain", "single", "live", "upper3", "late" }.Contains(mode))
            throw new Unsupported("Use a pinned #160 tile, seed and mode");
        try
        {
            if (mode == "late") LateSupports.Install();
            base.Setup(c);
        }
        finally { if (mode == "late") LateSupports.Remove(); }
    }

    public override void Validate(Context c, string stage)
    {
        var bands = ABBands.CompOf(c.Map);
        string mode = c.Parameter("mode");
        int count = mode == "upper3" ? 5 : mode == "late" ? 4 : 3;
        bool pass = c.Map.Size.x == 126 && c.Map.Tile == int.Parse(c.Parameter("tile")) &&
            Find.World.info.seedString == "rwtf-finite-no-pawn-v2" &&
            (mode == "single" ? !bands.Banded && c.Map.Size.z == 126 :
                bands.Banded && bands.surfaceBand == 1 && bands.bandCount == count && bands.Slot == 128);
        c.Check("pinned map and expected bands at " + stage, pass);
        c.Event("fixture-validation", new { stage, supported = true, passed = pass, invariants = Contract.Invariants });
    }
}

// Synthetic timing control. These are free unroofed cells on +1 of the pinned tile, away from
// the mountain mass on +2. Exercise both edifice hooks inside the real dressing terrain scope.
static class LateSupports
{
    internal static readonly IntVec3 Early = new(30, 0, 319), Removed = new(40, 0, 319), Late = new(35, 0, 319);
    internal static readonly List<IntVec3> Steel = new();
    internal static bool RemovalHadSupport;
    static readonly Harmony Patches = new("aasb.tests.late-supports");

    internal static void Install()
    {
        Steel.Clear();
        RemovalHadSupport = false;
        Patches.Patch(AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABSkyBandGen"), "Generate"),
            prefix: new HarmonyMethod(typeof(LateSupports), nameof(BeforeSky)));
        Patches.Patch(AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABBandMutators"), "DressBand"),
            postfix: new HarmonyMethod(typeof(LateSupports), nameof(DuringDressing)));
    }

    internal static void Remove() => Patches.UnpatchAll(Patches.Id);

    static void BeforeSky(Map map, int band)
    {
        if (band != 3 || map.Size.x != 126) return;
        foreach (var cell in new[] { Early, Removed })
            if (cell.GetEdifice(map) == null && !cell.Roofed(map))
                GenSpawn.Spawn(ThingDefOf.Granite, cell, map);
    }

    static void DuringDressing(Map map, int band)
    {
        if (band != 2 || map.Size.x != 126) return;
        var rock = Removed.GetEdifice(map);
        RemovalHadSupport = rock?.def == ThingDefOf.Granite &&
            ABBands.CompOf(map).Translate(Removed, 3).GetTerrain(map) == ABDefOf.AB_WallTop;
        rock?.Destroy(DestroyMode.Vanish);
        GenSpawn.Spawn(ThingDefOf.Granite, Late, map);

        // Run the vanilla scatterer directly. This does not claim a natural Odyssey tile.
        var existing = new HashSet<Thing>(map.listerThings.ThingsOfDef(ThingDefOf.MineableSteel));
        var scatter = new GenStep_ScatterLumpsMineable {
            maxValue = float.MaxValue, forcedDefToScatter = ThingDefOf.MineableSteel, count = 12
        };
        Rand.PushState(4471);
        try { scatter.Generate(map, default); }
        finally { Rand.PopState(); }
        foreach (var t in map.listerThings.ThingsOfDef(ThingDefOf.MineableSteel))
            if (!existing.Contains(t) && ABBands.CompOf(map).BandOf(t.Position) == band && !t.Position.Roofed(map))
                Steel.Add(t.Position);
    }
}

public sealed class UpperFloorTerrain : Rwtf.Scenario
{
    public override string Id => "aasb.upper-floor-terrain";
    public override string Intent => "Wall tops support nothing and refuse new orders from generation through repeated save and reload";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2", "brrainz.harmony" };
    public override string[] RequiredCapabilities => new[] { "save-reload", "generated-map" };
    public override FixtureProvider Fixture => new UpperFloorFixture();

    // Upper-floor cells above every bare wall, column, door and boulder of the pinned maps, as generated since #384.
    // When generation changes, take them from the run's first.holders file.
    // A census restricted to surviving wall tops or air misses stable repainting by soil or moss.
    static readonly (string def, int x, int z)[] Tile13 = {
        ("Slate", 110, 258), ("Slate", 104, 259), ("Slate", 105, 259), ("Slate", 106, 259),
        ("Slate", 107, 259), ("Slate", 108, 259), ("Slate", 109, 259), ("Slate", 103, 260),
        ("Slate", 104, 260), ("Slate", 105, 260), ("Slate", 106, 260), ("Slate", 107, 260),
        ("Slate", 108, 260), ("Slate", 92, 317), ("Slate", 93, 317), ("Slate", 93, 319),
        ("Slate", 93, 320), ("Wall", 92, 329), ("Wall", 92, 330), ("Wall", 99, 330), ("Wall", 92, 331),
        ("Wall", 98, 331), ("Wall", 92, 332), ("Wall", 99, 332), ("Door", 92, 333), ("Wall", 99, 333),
        ("Wall", 100, 333), ("Wall", 92, 334), ("Wall", 100, 334), ("Wall", 92, 335), ("Wall", 99, 335),
        ("Wall", 100, 335), ("Wall", 92, 336), ("Wall", 93, 336), ("Wall", 94, 336), ("Wall", 95, 336),
        ("Wall", 96, 336), ("Wall", 97, 336), ("Wall", 98, 336), ("Wall", 99, 336), ("Slate", 119, 336),
        ("Slate", 119, 337), ("Slate", 120, 337), ("Slate", 120, 338), ("Slate", 121, 338),
        ("Slate", 122, 338), ("Slate", 123, 338), ("Slate", 124, 338), ("Slate", 120, 339),
        ("Slate", 121, 341), ("Slate", 122, 341), ("Slate", 122, 342), ("Slate", 123, 342),
        ("Slate", 121, 343), ("Slate", 122, 343), ("Slate", 123, 343), ("Slate", 124, 343),
        ("Slate", 122, 344), ("Slate", 124, 344), ("Slate", 124, 347),
    };
    static readonly (string def, int x, int z)[] Tile107 = {
        ("Wall", 111, 335), ("Wall", 111, 336), ("Wall", 105, 337), ("Column", 108, 337),
        ("Wall", 114, 337), ("Wall", 114, 338), ("Wall", 105, 339), ("Wall", 113, 340), ("Wall", 114, 340),
        ("Wall", 113, 342), ("Column", 108, 343), ("Column", 108, 345), ("Wall", 105, 346),
        ("Wall", 111, 346), ("Wall", 105, 347), ("Wall", 108, 347), ("Wall", 109, 347), ("Wall", 110, 347),
        ("Wall", 111, 347), ("Wall", 112, 347), ("Wall", 113, 347), ("Wall", 115, 347), ("Wall", 105, 348),
        ("Wall", 106, 348), ("Wall", 107, 348), ("Wall", 108, 348), ("Marble", 66, 367),
        ("Marble", 66, 368), ("Marble", 71, 379), ("Marble", 70, 380), ("Marble", 71, 380),
        ("Marble", 69, 381),
    };

    // SupportsWall is raw terrain support, AllowsWall the placement answer. A bare wall top refuses both.
    static bool SupportsWall(Map m, IntVec3 p) =>
        GenConstruct.CanBuildOnTerrain(ThingDefOf.Wall, p, m, Rot4.North, stuffDef: ThingDefOf.Steel);

    static bool AllowsWall(Map m, IntVec3 p) =>
        GenConstruct.CanPlaceBlueprintAt_NewTemp(ThingDefOf.Wall, p, Rot4.North, m, stuffDef: ThingDefOf.Steel).Accepted;

    static string Layers(Map m, IntVec3 p) => string.Join("|", p.GetTerrain(m)?.defName ?? "-",
        m.terrainGrid.UnderTerrainAt(p)?.defName ?? "-", m.terrainGrid.FoundationAt(p)?.defName ?? "-",
        p.GetRoof(m)?.defName ?? "-");

    static string[] Snapshot(Context c, string stage)
    {
        Map map = c.Map;
        var rows = new string[map.cellIndices.NumGridCells];
        for (int i = 0; i < rows.Length; ++i)
            rows[i] = Layers(map, map.cellIndices.IndexToCell(i));
        File.WriteAllLines(Path.Combine(c.Output, stage + ".terrain"), rows);
        return rows;
    }

    // RWTF checks its startup gate again on every native load. Report observed terrain
    // failures together at the end so a bad fresh map still exercises both reloads.
    readonly List<(string name, bool pass, object detail)> observations = new();
    void Observe(string name, bool pass, object detail = null) => observations.Add((name, pass, detail));

    void Compare(Context c, string stage, string[] before, string[] after)
    {
        var changes = new List<string>();
        for (int i = 0; i < Math.Min(before.Length, after.Length); ++i)
            if (before[i] != after[i])
                changes.Add(c.Map.cellIndices.IndexToCell(i) + "\t" + before[i] + "\t" + after[i]);
        File.WriteAllLines(Path.Combine(c.Output, stage + ".delta"), changes);
        Observe(stage + " preserves top, under, foundation and roof on every cell",
            before.Length == after.Length && changes.Count == 0,
            new { cells = before.Length, loaded = after.Length, changed = changes.Count, samples = changes.Take(3).ToArray() });
    }

    void CheckSupports(Context c, string stage)
    {
        Map m = c.Map;
        var bands = ABBands.CompOf(m);
        string mode = c.Parameter("mode", "natural");
        if (mode == "single")
        {
            Observe(stage + " unbanded map has no wall tops", !m.AllCells.Any(p => p.GetTerrain(m) == ABDefOf.AB_WallTop));
            return;
        }
        var rows = new List<string> { "x\tz\tlower\tlayers\tsupportsWall\tplacement\twalkable\tplant" };
        var errors = new Dictionary<IntVec3, string>();
        int placeable = 0, supported = 0;
        void Check(IntVec3 p, string expected)
        {
            int band = bands.BandOf(p);
            IntVec3 below = bands.Translate(p, band - 1);
            Building edifice = below.GetEdifice(m);
            bool holder = expected != null;
            var terrain = p.GetTerrain(m);
            bool build = SupportsWall(m, p), place = AllowsWall(m, p), walk = p.Walkable(m);
            bool plant = p.GetThingList(m).Any(t => t is Plant);
            string row = $"{p.x}\t{p.z}\t{edifice?.def.defName}\t{Layers(m, p)}\t{build}\t{place}\t{walk}\t{plant}";
            rows.Add(row);
            if (build) supported++;
            if (place) placeable++;
            if (edifice?.def.defName != expected || (edifice?.def.holdsRoof == true) != holder ||
                below.Roofed(m) || terrain != (holder ? ABDefOf.AB_WallTop : ABDefOf.AB_OpenAir) ||
                !ABBands.SeesThrough(terrain) || m.terrainGrid.UnderTerrainAt(p) != null ||
                build || place || walk || plant)
                errors[p] = row;
        }

        var pinned = c.Parameter("tile") == "13" ? Tile13 : Tile107;
        if (mode != "plain")
        {
            foreach (var (def, x, z) in pinned)
                Check(new IntVec3(x, 0, z), def);
            Observe(stage + " pinned wall terrain refuses support and placement",
                supported == 0 && placeable == 0, new { supported, placeable });
        }
        if (mode == "late")
        {
            IntVec3 Above(IntVec3 p) => bands.Translate(p, 3);
            Observe(stage + " synthetic removal had footing and scatter produced exposed steel",
                LateSupports.RemovalHadSupport && LateSupports.Steel.Count == 19, LateSupports.Steel.Count);
            Check(Above(LateSupports.Early), "Granite");
            Check(Above(LateSupports.Removed), null);
            Check(Above(LateSupports.Late), "Granite");
            foreach (var p in LateSupports.Steel) Check(Above(p), "MineableSteel");
        }

        // Also check empty columns, extra floors and the alternate layout with dressing off.
        // Mountain terrain and player-owned cells have independent rules.
        int holders = 0, empty = 0;
        var found = new List<string>();
        for (int band = bands.surfaceBand + 1; band < bands.bandCount; ++band)
        {
            foreach (var p in bands.RectOfBand(band))
            {
                IntVec3 below = bands.Translate(p, band - 1);
                if (below.Roofed(m) || p.Roofed(m) || p.GetEdifice(m) != null ||
                    m.terrainGrid.UnderTerrainAt(p) != null || !ABBands.SeesThrough(p.GetTerrain(m))) continue;
                if (below.GetEdifice(m)?.def.holdsRoof == true)
                {
                    holders++;
                    found.Add($"{p.x}\t{p.z}\t{below.GetEdifice(m).def.defName}");
                    if (mode == "plain") Check(p, below.GetEdifice(m).def.defName);
                    else if (p.GetTerrain(m) != ABDefOf.AB_WallTop) errors.TryAdd(p, "missing top " + p);
                }
                else
                {
                    empty++;
                    if (p.GetTerrain(m) != ABDefOf.AB_OpenAir || SupportsWall(m, p) || p.Walkable(m))
                        errors.TryAdd(p, "unsupported " + p);
                }
            }
        }
        File.WriteAllLines(Path.Combine(c.Output, stage + ".tsv"), rows);
        File.WriteAllLines(Path.Combine(c.Output, stage + ".holders"), found);
        Observe(stage + " support, terrain, placement, pathing and vegetation",
            // Live leaves one wall of its own unroofed.
            errors.Count == 0 && empty > 0 && holders == (mode == "plain" ? 60
                : pinned.Length + (mode == "late" ? 21 : 0) + (structures.Count > 0 ? 1 : 0)),
            new { holders, empty, supported, placeable, errors = errors.Count, samples = errors.Values.Take(6).ToArray() });
    }

    readonly Dictionary<IntVec3, int> structures = new();

    void Live(Context c)
    {
        Map m = c.Map;
        var bands = ABBands.CompOf(m);
        IntVec3 Up(IntVec3 cell) => bands.Translate(cell, bands.surfaceBand + 1);
        bool Free(IntVec3 p) => !p.Roofed(m) && p.GetEdifice(m) == null && p.Walkable(m) && SupportsWall(m, p)
            && !Up(p).Roofed(m) && Up(p).GetEdifice(m) == null && Up(p).GetTerrain(m) == ABDefOf.AB_OpenAir
            && !Up(p).Fogged(m) && !Up(p).InNoBuildEdgeArea(m) && !p.GetThingList(m).Any(t => t is Pawn);
        var center = bands.RectOfBand(bands.surfaceBand).ContractedBy(12).Cells
            .First(p => CellRect.CenteredOn(p, 3).Cells.All(Free));
        var left = center - new IntVec3(2, 0, 0);
        var right = center + new IntVec3(2, 0, 0);
        c.Event("live-plot", new { origin = center.ToString(), bands.Slot });

        Thing Add(IntVec3 p, string name)
        {
            var def = c.Def<ThingDef>(name);
            var thing = ThingMaker.MakeThing(def, def.MadeFromStuff ? ThingDefOf.Steel : null);
            if (def.CanHaveFaction) thing.SetFaction(Faction.OfPlayer);
            GenSpawn.Spawn(thing, p, m);
            c.Check("registered " + name, thing.Spawned && thing.Position == p && p.GetEdifice(m) == thing);
            return thing;
        }

        void Expect(IntVec3 p, string name, bool support, bool walk)
        {
            var u = Up(p);
            bool build = SupportsWall(m, u), place = AllowsWall(m, u), path = u.Walkable(m);
            c.Check("live " + p + " gives " + name,
                u.GetTerrain(m).defName == name && build == support && place == support && path == walk,
                new { actual = Layers(m, u), build, place, path });
        }

        Expect(left, "AB_OpenAir", false, false);
        foreach (string name in new[] { "Wall", "Slate", "Column", "Door" })
        {
            var thing = Add(left, name);
            c.Check(name + " is an unroofed holder", thing.def.holdsRoof && !left.Roofed(m));
            Expect(left, "AB_WallTop", false, false);
            thing.DeSpawn();
            Expect(left, "AB_OpenAir", false, false);
        }
        var dispenser = Add(center, "NutrientPasteDispenser");
        var footprint = dispenser.OccupiedRect().Cells.ToList();
        c.Check("impassable non-holder", !dispenser.def.holdsRoof && dispenser.def.passability == Traversability.Impassable
            && footprint.Count == 12 && footprint.All(p => p.GetEdifice(m) == dispenser && !p.Roofed(m)));
        foreach (var p in footprint) Expect(p, "AB_OpenAir", false, false);
        dispenser.DeSpawn();

        var field = AccessTools.Field(typeof(ABGuardSwitch), "on");
        bool wasOn = ABGuard.RoofSync.IsOn;
        try
        {
            field.SetValue(ABGuard.RoofSync, false);
            var ignored = Add(left, "Wall");
            Expect(left, "AB_OpenAir", false, false);
            ignored.DeSpawn();
        }
        finally { field.SetValue(ABGuard.RoofSync, wasOn); }

        structures[left] = Add(left, "Wall").thingIDNumber;
        Expect(left, "AB_WallTop", false, false);
        // Direct compatibility setups below: the plank and the stacked wall are written
        // straight to the grids, not ordered, so they do not go through placement.
        m.roofGrid.SetRoof(left, RoofDefOf.RoofConstructed);
        Expect(left, "AB_RoofSurface", true, true);
        m.roofGrid.SetRoof(left, null);
        Expect(left, "AB_WallTop", false, false);
        m.terrainGrid.SetTerrain(Up(left), TerrainDefOf.WoodPlankFloor);
        void Plank(TerrainDef under) => c.Check("laid plank over " + under.defName,
            Up(left).GetTerrain(m) == TerrainDefOf.WoodPlankFloor && m.terrainGrid.UnderTerrainAt(Up(left)) == under);
        Plank(ABDefOf.AB_WallTop);
        m.roofGrid.SetRoof(left, RoofDefOf.RoofConstructed);
        Plank(ABDefOf.AB_RoofSurface);
        m.roofGrid.SetRoof(left, null);
        Expect(left, "AB_WallTop", false, false);

        structures[center] = Add(center, "Column").thingIDNumber;
        structures[Up(center)] = Add(Up(center), "Wall").thingIDNumber;
        m.roofGrid.SetRoof(center, RoofDefOf.RoofConstructed);
        c.Check("stacked wall keeps its footing", Up(center).GetTerrain(m) == ABDefOf.AB_WallTop);
        m.roofGrid.SetRoof(center, null);

        var granite = Add(right, "Granite");
        m.roofGrid.SetRoof(right, RoofDefOf.RoofRockThin);
        Expect(right, "AB_ThinRockRooftop_Granite", true, true);
        granite.DeSpawn();
        Add(right, "Slate");
        Expect(right, "AB_ThinRockRooftop_Granite", true, true);
        m.roofGrid.SetRoof(right, null);
        Expect(right, "AB_WallTop", false, false);
        m.roofGrid.SetRoof(right, RoofDefOf.RoofRockThin);
        Expect(right, "AB_ThinRockRooftop_Slate", true, true);
        var back = center + new IntVec3(0, 0, 3);
        m.terrainGrid.SetTerrain(back, TerrainDefOf.Soil);
        Add(back, "Granite");
        m.roofGrid.SetRoof(back, RoofDefOf.RoofRockThick);
        Expect(back, "AB_MountainTop_Granite", true, true);
    }

    // Pinned dev checkpoint and first native load. Do not infer exceptions from the candidate.
    const string CheckpointHash = "365087F4DCD87074C848A4806C62B00348B62A7C1D80824B7B17C3BA02F63AD7";
    static void VerifyCopy(string destination, string expected)
    {
        if (Hash(destination) != expected)
            throw new InvalidDataException("checkpoint changed before load");
    }

    static string Hash(string path) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));

    static string[] ExpectedImport(string legacy, string import)
    {
        string grid = Path.Combine(legacy, "first.terrain");
        var rows = File.ReadAllLines(grid);
        if (import.Length == 0) return rows;
        if (import != "dev-ad156aa" || rows.Length != 48384 ||
            Hash(Path.Combine(legacy, "profile", "Saves", "checkpoint.rws")) != CheckpointHash ||
            Hash(grid) != "D5286FBEC8EF7F1A226E1E1291C934184FA961D00116A684D64049658139C1F6")
            throw new InvalidDataException("unrecognized #68 import fixture");
        const int stride = 126 * 128;
        int changed = 0;
        for (int i = stride; i < rows.Length; i++)
        {
            if (rows[i] != "AB_RoofSurface|-|-|-" || rows[i - stride] != "Slate_Rough|-|-|RoofRockThin")
                continue;
            rows[i] = "AB_ThinRockRooftop_Slate|-|-|-";
            ++changed;
        }
        if (changed != 23) throw new InvalidDataException("unexpected #68 slate column count");
        return rows;
    }

    static UpperFloorTerrain active;
    readonly Harmony reload = new("aasb.tests.upper-terrain-reload");
    Context context;
    Map previous;
    int mapId;
    int loads;
    string[] fresh, before, first, old;
    string legacy;
    string[] expectedImport;
    string checkpointHash;

    public override void Setup(Context c)
    {
        context = c;
        legacy = c.Parameter("old");
        string import = c.Parameter("import");
        if (import.Length > 0 && legacy.Length == 0)
            throw new InvalidDataException("import requires old");
        if (legacy.Length > 0)
        {
            expectedImport = ExpectedImport(legacy, import);
            checkpointHash = import.Length == 0 ? Hash(Path.Combine(legacy, "profile", "Saves", "checkpoint.rws")) : CheckpointHash;
        }
        fresh = Snapshot(c, "fresh");
        CheckSupports(c, "fresh");
        active = this;
        reload.Patch(AccessTools.Method(typeof(Game), "LoadGame"),
            postfix: new HarmonyMethod(typeof(UpperFloorTerrain), nameof(OnLoad)));
    }

    public override void Assert(Context c)
    {
        Compare(c, "warmup", fresh, Snapshot(c, "warm"));
        if (c.Parameter("mode") == "live") Live(c);
        previous = c.Map;
        mapId = previous.uniqueID;
        before = Snapshot(c, "before");
    }

    // The runner loads checkpoint. Chain one native re-save/reload, then optionally load
    // an unmodified base checkpoint and round-trip that too, before AfterReload runs.
    static void OnLoad() => LongEventHandler.QueueLongEvent(active.Loaded, "LoadingLongEvent", false, null);

    void Loaded()
    {
        var c = context;
        string stage = new[] { "first", "second", "old", "old-second" }[loads++];
        Map map = c.Map;
        c.Check(stage + " replaced map", map != previous && map.uniqueID == mapId && map.Tile == int.Parse(c.Parameter("tile")));
        previous = map;
        var rows = Snapshot(c, stage);
        CheckSupports(c, stage);
        if (loads <= 2 && structures.Count > 0)
            c.Check(stage + " restored player buildings", structures.All(kv => kv.Key.GetEdifice(map)?.thingIDNumber == kv.Value));

        if (loads == 1 || loads == 3)
        {
            if (loads == 1)
            {
                first = rows;
                Compare(c, stage, before, rows);
            }
            else
            {
                old = rows;
                Compare(c, "old-vs-original-load", expectedImport, rows);
            }
            string name = "terrain-" + stage;
            GameDataSaveLoader.SaveGame(name);
            GameDataSaveLoader.LoadGame(name);
        }
        else
        {
            Compare(c, stage, loads == 2 ? first : old, rows);
            if (loads != 2 || legacy.Length == 0) return;
            string src = Path.Combine(legacy, "profile", "Saves", "checkpoint.rws");
            string dst = GenFilePaths.FilePathForSavedGame("terrain-base");
            File.Copy(src, dst);
            c.Event("base-checkpoint", new { checkpointHash });
            VerifyCopy(dst, checkpointHash);
            GameDataSaveLoader.LoadGame("terrain-base");
        }
    }

    public override void AfterReload(Context c)
    {
        c.Check("all native loads completed", loads == (legacy.Length == 0 ? 2 : 4), loads);
        c.Check("sky sync remains enabled", ABGuard.RoofSync.IsOn &&
            !(bool)AccessTools.Field(typeof(ABSkySync), "Suspended").GetValue(null));
        Compare(c, "final", old ?? first, Snapshot(c, "final"));
        foreach (var result in observations) c.Check(result.name, result.pass, result.detail);
    }

    public override void Teardown(Context c)
    {
        reload.UnpatchAll(reload.Id);
        active = null;
    }
}

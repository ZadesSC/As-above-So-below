using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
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

// Issues #369 and #362: the tile above every cell follows the floor below it, in orbit as on the ground.
// Standalone rwtf adapter, needs Odyssey. Terrain, roofs and buildings are placed directly.
//
//   aasb.orbit-tiles.orbit / .ground          Every row of the table on every kind of floor, and the owner decisions.
//   aasb.orbit-tiles.generated                kind=asteroid|basic|station|relay|stash|ground size=100 (a station is always 200): every cell of a
//                                             generated map, before and after a reload, with timings.
//   aasb.orbit-tiles.ship.orbit / .ground     The columns a two-deck gravship leaves and lands on.
//   aasb.orbit-tiles.film                     --rendered only, in orbit: screenshots.
public abstract class OrbitTiles : Rwtf.Scenario
{
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2", "ludeon.rimworld.odyssey" };
    public override string ProgressionMode => "native-frames-v1";
    protected virtual string Kind => "basic";
    protected virtual int Size => 100;
    protected bool Orbit => Kind != "ground";
    public override FixtureProvider Fixture => new TileFixture(this);

    protected Context c;
    protected Map map;
    protected ABBandMap bands;
    protected IntVec3 mid;
    private IEnumerator<bool> run;
    private bool finished;
    protected static TerrainDef[] saved;
    protected static double passMs, initMs;

    private static int surfaceBand = 1;

    private static void Layout(IntVec3 size, ref object __result)
    {
        __result = Activator.CreateInstance(AccessTools.TypeByName("AsAboveSoBelow.ABBandPlan"),
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic,
            null, new object[] { size.x, size.z, 4, surfaceBand }, null);
    }

    private static void Start(out long __state) => __state = Stopwatch.GetTimestamp();

    // Ground on the surface and in the basement that no floor below holds up, as the generator left it
    // before the first pass. Nothing that follows may change it.
    protected static readonly List<(IntVec3 cell, TerrainDef tile)> ground = new();
    private static double hookMs;

    private static double Since(long start) => (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;

    private static void PassStart(Map __0, out long __state)
    {
        long hook = Stopwatch.GetTimestamp();
        var b = ground.Count == 0 ? ABBands.CompOf(__0) : null;
        for (int band = 0; b != null && b.Banded && band < 2; band++)
            foreach (var x in b.RectOfBand(band))
            {
                var tile = __0.terrainGrid.TopTerrainAt(x);
                if (tile != TerrainDefOf.Space && !tile.defName.StartsWith("AB_")) ground.Add((x, tile));
            }
        hookMs += Since(hook);
        __state = Stopwatch.GetTimestamp();
    }

    private static void PassEnd(long __state) => passMs += Since(__state);

    private static void InitEnd(long __state) => initMs += Since(__state);

    private sealed class TileFixture : FixtureProvider
    {
        private readonly OrbitTiles s;
        public TileFixture(OrbitTiles s) => this.s = s;

        public override FixtureContract Contract => new()
        {
            Id = "orbit-tiles", Version = "1", Intent = "generated map with a basement and two floors above", HorizonTicks = 10000,
            Capabilities = new[] { "generated-map", "environment", "save-reload" },
            Interventions = new[] { "floor-count-forced", "storyteller-disabled", "random-diseases-disabled", "random-mental-states-disabled",
                "setup-pawn-world-retirement", "controlled-test-plots" },
            Invariants = new Dictionary<string, double> { { "bands", 4 } }
        };

        public override void Setup(Context c)
        {
            s.c = c;
            var sync = AccessTools.TypeByName("AsAboveSoBelow.ABSkySync");
            var timing = new Harmony("aasb.tests.orbit-tiles.timing");
            timing.Patch(AccessTools.GetDeclaredMethods(sync).Single(m => m.Name is "SyncVacuumMap" or "SyncVacuumRoofs"),
                new HarmonyMethod(typeof(OrbitTiles), nameof(PassStart)), new HarmonyMethod(typeof(OrbitTiles), nameof(PassEnd)));
            timing.Patch(AccessTools.Method(typeof(Map), nameof(Map.FinalizeInit)),
                new HarmonyMethod(typeof(OrbitTiles), nameof(Start)) { priority = Priority.First }, new HarmonyMethod(typeof(OrbitTiles), nameof(InitEnd)) { priority = Priority.Last });
            surfaceBand = Basement(c) ? 1 : 0;
            var h = new Harmony("aasb.tests.orbit-tiles");
            h.Patch(AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABBandedGeneration"), "LayoutFor"),
                postfix: new HarmonyMethod(typeof(OrbitTiles), nameof(Layout)));
            PlanetTile tile;
            MapParent parent;
            if (s.Orbit)
            {
                var layer = Find.WorldGrid.Orbit;
                tile = Enumerable.Range(0, layer.TilesCount).Select(i => new PlanetTile(i, layer)).First(t => !Find.WorldObjects.AnyWorldObjectAt(t));
                parent = (MapParent)WorldObjectMaker.MakeWorldObject(c.Def<WorldObjectDef>(s.Kind switch
                {
                    "asteroid" => "AsteroidMiningSite", "station" => "SpaceSettlement", "stash" => "OrbitalItemStash", _ => "AsteroidBasic"
                }));
                parent.Tile = tile;
                if (parent is SpaceMapParent rock)
                {
                    rock.Name = "Kestrel";
                    rock.preciousResource = c.Def<ThingDef>("MineableGold");
                }
                if (s.Kind == "station") parent.SetFaction(Find.FactionManager.AllFactionsVisible.First(f => f.def.humanlikeFaction && !f.IsPlayer));
                Find.WorldObjects.Add(parent);
            }
            else
            {
                var hills = c.Parameter("hills", "") == "true" ? Hilliness.Mountainous : Hilliness.Flat;
                tile = Enumerable.Range(0, Find.WorldGrid.TilesCount).Select(i => new PlanetTile(i)).First(t =>
                    !t.Tile.WaterCovered && t.Tile.hilliness == hills && (hills != Hilliness.Flat || t.Tile.PrimaryBiome == BiomeDefOf.Desert)
                    && !Find.WorldObjects.AnyMapParentAt(t));
                parent = SettleUtility.AddNewHome(tile, Faction.OfPlayer);
            }
            // The same map every run, so two builds can be compared.
            Find.World.info.seedString = "orbit tiles";
            passMs = initMs = hookMs = 0;
            ground.Clear();
            var watch = Stopwatch.StartNew();
            Current.Game.CurrentMap = s.Kind == "relay"
                ? MapGenerator.GenerateMap(new IntVec3(s.Size, 1, s.Size), parent, MapGeneratorDefOf.OrbitalRelay)
                : GetOrGenerateMapUtility.GetOrGenerateMap(tile, new IntVec3(s.Size, 1, s.Size), parent.def);
            watch.Stop();
            c.Event("timing", new { stage = "generation", s.Kind, s.Size, totalMs = watch.Elapsed.TotalMilliseconds - hookMs, passMs, initMs = initMs - hookMs, worldSeed = Find.World.info.Seed, tile = tile.tileId });
            h.UnpatchAll(h.Id);
            c.Rebind(false);
            var mine = c.Map;
            foreach (var other in Find.Maps.Where(m => m != mine).ToList()) Current.Game.DeinitAndRemoveMap(other, false);
            Current.Game.CurrentMap = mine;
            c.Rebind(false);
            s.Prepare(mine);
            c.ConfigureEnvironment(new EnvironmentPolicy { Storyteller = false, RandomDiseases = false, RandomMentalStates = false, SuppressWildlife = true });
            foreach (var pawn in mine.mapPawns.AllPawnsSpawned.ToList())
            {
                pawn.GetLord()?.Notify_PawnLost(pawn, PawnLostCondition.ExitedMap);
                pawn.DeSpawn();
                Find.WorldPawns.PassToWorld(pawn, PawnDiscardDecideMode.KeepForever);
            }
            // Vanilla removes a space map with no colonists on it.
            var bands = ABBands.CompOf(mine);
            var pad = bands.RectOfBand(bands.surfaceBand).CenterCell + new IntVec3(s.Size / 2 - 29, 0, s.Size / 2 - 33);
            foreach (var t in pad.GetThingList(mine).ToList()) if (t.def.destroyable) t.Destroy();
            ground.RemoveAll(g => g.cell == pad);
            mine.terrainGrid.SetTerrain(pad, s.Orbit ? TerrainDefOf.OrbitalPlatform : TerrainDefOf.Sand);
            var keeper = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer,
                forceGenerateNewPawn: true, canGeneratePawnRelations: false));
            keeper.Name = new NameSingle("Keeper");
            GenSpawn.Spawn(keeper, pad, mine);
            if (s.Orbit) foreach (var d in new[] { "Apparel_Vacsuit", "Apparel_VacsuitHelmet" })
                keeper.apparel.Wear((Apparel)ThingMaker.MakeThing(c.Def<ThingDef>(d)), false);
            keeper.drafter.Drafted = true;
        }

        // basement=false: the same number of floors, all of them from the surface up.
        private static bool Basement(Context c) => c.Parameter("basement", "true") == "true";

        public override void Validate(Context c, string stage)
        {
            var b = ABBands.CompOf(c.Map);
            bool pass = b != null && b.bandCount == 4 && b.surfaceBand == (Basement(c) ? 1 : 0) && c.Map.Biome.inVacuum == s.Orbit;
            c.Check("map " + stage, pass);
            c.Event("fixture-validation", new { stage, supported = true, passed = pass, invariants = Contract.Invariants });
        }
    }

    protected void Bind(Context ctx)
    {
        c = ctx;
        map = c.Map;
        bands = ABBands.CompOf(map);
        mid = bands.RectOfBand(bands.surfaceBand).CenterCell;
    }

    public override void Setup(Context ctx) => Bind(ctx);

    protected void ClearPlots()
    {
        for (int level = bands.bandCount - 1 - bands.surfaceBand; level >= -bands.surfaceBand; level--)
            foreach (var low in CellRect.CenteredOn(mid, 46, 40).Cells)
            {
                var x = Shift(low, level);
                // Roofs first: rock mined under a thick roof leaves a mountain top that stays.
                map.roofGrid.SetRoof(x, null);
                foreach (var t in x.GetThingList(map).ToList()) if (t.def.destroyable && t is not Pawn) t.Destroy();
                if (Grid.FoundationAt(x) != null) Grid.RemoveFoundation(x, false);
                if (level > 0) Grid.SetTerrain(x, Open);
                else Grid.SetTerrain(x, Ground);
            }
        foreach (var x in map.AllCells) map.fogGrid.Unfog(x);
        map.roofCollapseBuffer.Clear();
    }

    protected TerrainDef Open => Orbit ? TerrainDefOf.Space : ABDefOf.AB_OpenAir;
    protected TerrainDef Ground => Orbit ? TerrainDefOf.OrbitalPlatform : TerrainDefOf.Sand;
    protected TerrainGrid Grid => map.terrainGrid;
    protected IntVec3 At(int x, int z, int level = 0) => Shift(mid + new IntVec3(x, 0, z), level);
    protected IntVec3 Shift(IntVec3 x, int levels) => bands.Translate(x, bands.BandOf(x) + levels);
    protected Pawn Keeper => map.mapPawns.FreeColonistsSpawned.First(p => p.Name.ToStringShort == "Keeper");
    protected void Roof(IntVec3 x, RoofDef roof) { map.roofGrid.SetRoof(x, roof); map.roofCollapseBuffer.Clear(); }
    protected static bool Rooftop(TerrainDef t) => ABBands.IsRooftop(t);
    /// <summary>The tile itself: what is under a foundation or a finish.</summary>
    protected TerrainDef Tile(IntVec3 x) => Grid.BaseTerrainAt(x);
    protected object See(IntVec3 x) => new { cell = x.ToString(), level = bands.LevelOf(x), top = Grid.TerrainAt(x).defName, under = Grid.UnderTerrainAt(x)?.defName,
        foundation = Grid.FoundationAt(x)?.defName, stored = Tile(x).defName, roof = x.GetRoof(map)?.defName,
        below = bands.BandOf(x) == 0 ? null : (Shift(x, -1).GetRoof(map)?.defName ?? "no roof") + " " + Shift(x, -1).GetEdifice(map)?.def.defName };

    protected Thing Build(ThingDef def, IntVec3 x, Rot4 rot = default)
    {
        var t = ThingMaker.MakeThing(def, def.MadeFromStuff ? ThingDefOf.Steel : null);
        if (!def.mineable) t.SetFactionDirect(Faction.OfPlayer);
        return GenSpawn.Spawn(t, x, map, rot);
    }

    protected static IEnumerable<bool> Ticks(int n)
    {
        int end = Find.TickManager.TicksGame + n;
        while (Find.TickManager.TicksGame < end) yield return false;
    }

    protected void Place(Pawn p, IntVec3 x)
    {
        p.Position = x;
        p.Notify_Teleported();
    }

    // ---- the target table, worked out here from the roof and building below, not by the mod ----

    protected bool Follows(IntVec3 upper)
    {
        var low = Shift(upper, -1);
        var roof = low.GetRoof(map);
        var tile = Tile(upper);
        if (roof == null) return tile == (low.GetEdifice(map)?.def.holdsRoof == true ? ABDefOf.AB_WallTop : Open);
        if (roof == RoofDefOf.RoofRockThin) return ABRockTops.IsThinRockRooftop(tile);
        if (roof.isNatural) return ABRockTops.IsMountainTop(tile) || tile == ABDefOf.AB_RoofSurface;
        return tile == ABDefOf.AB_RoofSurface;
    }

    protected bool Derived(TerrainDef t) => t == ABDefOf.AB_OpenAir || t == TerrainDefOf.Space || t == ABDefOf.AB_WallTop || Rooftop(t) || ABRockTops.IsMountainTop(t);

    protected TerrainDef[] Snapshot() => map.AllCells.SelectMany(x => new[] { Grid.TopTerrainAt(x), Grid.UnderTerrainAt(x), Grid.FoundationAt(x) }).ToArray();

    protected virtual void Prepare(Map map) { }
    protected virtual IEnumerable<bool> Script() { yield break; }

    public override bool AdvanceNative(Context ctx)
    {
        run ??= Script().GetEnumerator();
        if (run.MoveNext()) return false;
        finished = true;
        saved = Snapshot();
        passMs = initMs = hookMs = 0;
        return true;
    }

    public override void Assert(Context ctx) => ctx.Check("script finished", finished);

    public override void AfterReload(Context ctx)
    {
        Bind(ctx);
        c.Event("timing", new { stage = "load", Kind, Size, passMs, initMs = initMs - hookMs });
        var now = Snapshot();
        var cells = map.AllCells.ToList();
        var changed = Enumerable.Range(0, now.Length).Where(i => now[i] != saved[i]).ToList();
        c.Check("after loading, no tile has changed", changed.Count == 0,
            new { changed.Count, first = changed.Take(8).Select(i => cells[i / 3] + " " + saved[i]?.defName + " -> " + now[i]?.defName).ToArray() });
    }
}

public abstract class OrbitTilesBuilt : OrbitTiles
{
    public override void Setup(Context ctx)
    {
        Bind(ctx);
        ClearPlots();
    }

    private void Table()
    {
        var rock = Orbit ? ThingDefOf.Vacstone : ThingDefOf.Granite;
        // Each floor the row can stand on: how many levels up it is, and how to lay it.
        var floors = new (string name, int level, Action<IntVec3> lay)[]
        {
            ("rock", 0, x => Grid.SetTerrain(x, rock.building.naturalTerrain)),
            ("station floor", 0, x => { Grid.SetTerrain(x, TerrainDefOf.OrbitalPlatform); Grid.SetTerrain(x, TerrainDefOf.MetalTile); }),
            ("a bridge", 0, x => { if (Orbit) Grid.SetTerrain(x, TerrainDefOf.Space); Grid.SetFoundation(x, c.Def<TerrainDef>("HeavyBridge")); }),
            ("a gravship deck", 0, x => { if (Orbit) Grid.SetTerrain(x, TerrainDefOf.Space); Grid.SetFoundation(x, TerrainDefOf.Substructure); }),
            ("a rooftop", 1, x => Roof(Shift(x, -1), RoofDefOf.RoofConstructed)),
            ("a bridge upstairs", 1, x => Grid.SetFoundation(x, c.Def<TerrainDef>("HeavyBridge"))),
            ("the basement", -1, x => { if (Orbit) Grid.SetTerrain(Shift(x, 1), TerrainDefOf.Space); }),
        };
        var rows = new (string name, bool holds, Func<IntVec3, Thing> build)[]
        {
            ("wall", true, x => Build(ThingDefOf.Wall, x)), ("door", true, x => Build(ThingDefOf.Door, x)),
            ("column", true, x => Build(ThingDefOf.Column, x)), ("rock", true, x => Build(rock, x)), ("fence", false, x => Build(c.Def<ThingDef>("Fence"), x)),
        };
        for (int f = 0; f < floors.Length; f++)
        {
            var (name, level, lay) = floors[f];
            // A ground map's surface is real ground, whatever is in the basement.
            bool real = level < 0 && !Orbit;
            int z = 18 - 5 * f;
            var open = real ? Ground : Open;
            void Expect(string label, IntVec3 low, bool ok) => c.Check($"{name}: {label}", real ? Tile(Shift(low, 1)) == Ground : ok, See(Shift(low, 1)));

            foreach (var (roof, x) in new[] { (RoofDefOf.RoofConstructed, -21), (RoofDefOf.RoofRockThin, -18), (RoofDefOf.RoofRockThick, -15) })
            {
                var low = At(x, z, level);
                lay(low);
                Expect("nothing below", low, Tile(Shift(low, 1)) == open);
                Roof(low, roof);
                Expect(roof.defName + " raises its ground", low, Follows(Shift(low, 1)) && Shift(low, 1).Walkable(map));
                Roof(low, null);
                // A mountain top stays, as it does on a ground map.
                if (roof != RoofDefOf.RoofRockThick) Expect(roof.defName + " removed", low, Tile(Shift(low, 1)) == open);
            }
            for (int r = 0; r < rows.Length; r++)
            {
                var low = At(-12 + 3 * r, z, level);
                var up = Shift(low, 1);
                lay(low);
                var thing = rows[r].build(low);
                Expect(rows[r].name, low, Tile(up) == (rows[r].holds ? ABDefOf.AB_WallTop : open));
                Roof(low, RoofDefOf.RoofConstructed);
                Expect(rows[r].name + " with a roof", low, Tile(up) == ABDefOf.AB_RoofSurface);
                Roof(low, null);
                Expect(rows[r].name + ", roof gone", low, Tile(up) == (rows[r].holds ? ABDefOf.AB_WallTop : open));
                if (thing is Mineable m) m.DestroyMined(Keeper); else thing.Destroy(DestroyMode.Deconstruct);
                map.roofCollapseBuffer.Clear();
                Expect(rows[r].name + " removed", low, Tile(up) == open);
            }
            // Roofed rock mined out keeps its roof and rooftop; a collapse takes both.
            var ore = At(6, z, level);
            lay(ore);
            Roof(ore, RoofDefOf.RoofRockThin);
            ((Mineable)Build(rock, ore)).DestroyMined(Keeper);
            map.roofCollapseBuffer.Clear();
            Expect("roofed rock mined", ore, ABRockTops.IsThinRockRooftop(Tile(Shift(ore, 1))));
            RoofCollapserImmediate.DropRoofInCells(ore, map);
            Expect("collapsed", ore, !ore.Roofed(map) && Tile(Shift(ore, 1)) == open);
            map.roofCollapseBuffer.Clear();
        }
    }

    private Room Room(IntVec3 x) => x.GetRoom(map);

    private IEnumerable<bool> Rooms()
    {
        // An upper room with its own ceiling and four openings in its floor.
        var room = CellRect.CenteredOn(At(15, 12, 1), 3);
        var holes = new[] { room.CenterCell, room.CenterCell + IntVec3.East, room.CenterCell + IntVec3.West, room.CenterCell + IntVec3.North };
        foreach (var x in room.Cells) if (!holes.Contains(x)) Roof(Shift(x, -1), RoofDefOf.RoofConstructed);
        foreach (var x in room.EdgeCells) Build(ThingDefOf.Wall, x);
        foreach (var x in room.Cells) Roof(x, RoofDefOf.RoofConstructed);
        var bridge = c.Def<TerrainDef>("HeavyBridge");
        Grid.SetFoundation(holes[1], bridge);
        var probe = room.CenterCell + IntVec3.South;
        c.Check("ceiling first: the floor is open", new[] { 0, 2, 3 }.All(i => Tile(holes[i]) == Open));
        if (Orbit)
        {
            Room(probe).Vacuum = 0;
            foreach (var w in Ticks(1500)) yield return w;
            c.Check("open floor: the room loses its air", Room(probe).ExposedToSpace && probe.GetVacuum(map) > .5f, new { vacuum = probe.GetVacuum(map) });
        }
        // Decision 4: each opening closes with the roof built below it, or with the wall.
        foreach (int i in new[] { 0, 1, 2 }) Roof(Shift(holes[i], -1), RoofDefOf.RoofConstructed);
        var under = Build(ThingDefOf.Wall, Shift(holes[3], -1));
        c.Check("a roof built below closes the floor", Tile(holes[0]) == ABDefOf.AB_RoofSurface && Tile(holes[2]) == ABDefOf.AB_RoofSurface, See(holes[0]));
        c.Check("a wall built below closes the floor", Tile(holes[3]) == ABDefOf.AB_WallTop, See(holes[3]));
        Grid.RemoveFoundation(holes[1], false);
        c.Check("a bridge removed over a roof built below it shows the rooftop", Grid.TerrainAt(holes[1]) == ABDefOf.AB_RoofSurface, See(holes[1]));
        Roof(Shift(holes[3], -1), RoofDefOf.RoofConstructed);
        c.Check("a roof over that wall makes it walkable", Tile(holes[3]) == ABDefOf.AB_RoofSurface, See(holes[3]));
        if (Orbit)
        {
            yield return false;
            Room(probe).Vacuum = 0;
            foreach (var w in Ticks(1500)) yield return w;
            c.Check("closed floor: the room keeps its air", !Room(probe).ExposedToSpace && probe.GetVacuum(map) < .05f, new { vacuum = probe.GetVacuum(map) });
        }
        // Decision 5: the floor stays when the roof below goes.
        foreach (var x in room.Cells) Roof(Shift(x, -1), null);
        foreach (var w in Ticks(60)) yield return w;
        c.Check("roofs below removed: the room keeps its floor", room.Cells.All(x => Rooftop(Tile(x))),
            new { terrain = room.Cells.GroupBy(x => Tile(x).defName).Select(g => g.Key + " " + g.Count()).ToArray() });
        if (Orbit)
        {
            foreach (var w in Ticks(600)) yield return w;
            c.Check("roofs below removed: the room keeps its air", !Room(probe).ExposedToSpace && probe.GetVacuum(map) < .05f, new { vacuum = probe.GetVacuum(map) });
        }
    }

    private IEnumerable<bool> UnderPawn()
    {
        var low = At(10, 0);
        var up = Shift(low, 1);
        Build(ThingDefOf.Wall, low);
        Roof(low, RoofDefOf.RoofConstructed);
        Roof(low + IntVec3.East, RoofDefOf.RoofConstructed);
        var home = Keeper.Position;
        Place(Keeper, up);
        Roof(low, null);
        foreach (var w in Ticks(60)) yield return w;
        c.Check("a rooftop over a wall becomes a wall top under a pawn", Tile(up) == ABDefOf.AB_WallTop, See(up));
        c.Check("the pawn is moved to the rooftop beside it", Keeper.Position == up + IntVec3.East, new { at = Keeper.Position.ToString() });
        Place(Keeper, home);
    }

    private void Foundations()
    {
        var open = At(14, -4, 1);
        var top = At(17, -4, 1);
        Build(ThingDefOf.Wall, Shift(top, -1));
        var bridge = c.Def<TerrainDef>("HeavyBridge");
        bool Can(BuildableDef d, IntVec3 x) => GenConstruct.CanPlaceBlueprintAt(d, x, Rot4.North, map).Accepted;
        c.Check("a bridge can't be placed over a wall top", !Can(bridge, top));
        c.Check("nor a gravship deck", !GenConstruct.CanBuildOnTerrain(TerrainDefOf.Substructure, top, map, Rot4.North));
        if (!Orbit) return;
        c.Check("a bridge can be placed over Space", Can(bridge, open));
        c.Check("and a gravship deck", GenConstruct.CanBuildOnTerrain(TerrainDefOf.Substructure, open, map, Rot4.North));
        var frame = (Frame)ThingMaker.MakeThing(bridge.frameDef);
        frame.SetFactionDirect(Faction.OfPlayer);
        GenSpawn.Spawn(frame, open, map);
        c.Check("a bridge frame stays over Space", frame.Spawned && frame.Position == open);
        frame.CompleteConstruction(Keeper);
        c.Check("the bridge is built", Grid.FoundationAt(open) == bridge && Tile(open) == Open, See(open));
    }

    // In orbit the surface over a basement is derived too (decision 1).
    private IEnumerable<bool> SurfaceLinks()
    {
        if (!Orbit) yield break;
        Building_ABStairs2 Link(string def, IntVec3 x) => (Building_ABStairs2)Build(c.Def<ThingDef>(def), x, Rot4.North);
        IntVec3 Spot(int x)
        {
            Grid.SetTerrain(At(x, -10), TerrainDefOf.Space);
            return At(x, -10);
        }
        var roofed = Spot(8);
        Roof(Shift(roofed, -1), RoofDefOf.RoofConstructed);
        var near = Link("AB2_LadderUp", Shift(roofed, -1));
        c.Check("up to a surface rooftop: connects on it", near.AnyLiveCounterpart && Rooftop(Tile(roofed)), See(roofed));
        near.Destroy();
        c.Check("up to a surface rooftop: it stays", Rooftop(Tile(roofed)), See(roofed));
        Roof(Shift(roofed, -1), null);
        c.Check("and goes with its roof", Tile(roofed) == Open, See(roofed));

        var late = Spot(11);
        near = Link("AB2_LadderUp", Shift(late, -1));
        c.Check("up to Space: a rooftop over a real roof", near.AnyLiveCounterpart && Tile(late) == ABDefOf.AB_RoofSurface
            && Shift(late, -1).GetRoof(map) == RoofDefOf.RoofConstructed, See(late));
        near.Counterparts[0].Destroy();
        c.Check("up to Space: the rooftop is left", !near.Spawned && Tile(late) == ABDefOf.AB_RoofSurface, See(late));

        var walled = Spot(14);
        Build(ThingDefOf.Wall, Shift(walled, -1));
        Roof(walled, RoofDefOf.RoofConstructed);
        near = Link("AB2_LadderDown", Shift(walled, 1));
        c.Check("down onto a surface wall top: temporary footing", near.AnyLiveCounterpart && Grid.FoundationAt(walled) == ABDefOf.AB_TemporaryBridge && walled.Walkable(map), See(walled));
        near.Destroy();
        c.Check("the wall top is back", Tile(walled) == ABDefOf.AB_WallTop, See(walled));

        // #362: the same under a ceiling.
        var sealedAt = Spot(17);
        Roof(sealedAt, RoofDefOf.RoofConstructed);
        near = Link("AB2_LadderUp", Shift(sealedAt, -1));
        Roof(Shift(sealedAt, -1), RoofDefOf.RoofConstructed);
        near.Destroy();
        c.Check("under a ceiling: the footing becomes a rooftop", Tile(sealedAt) == ABDefOf.AB_RoofSurface, See(sealedAt));

        // A floor generated straight on Space is real ground, not something a basement holds up.
        var floor = Spot(20);
        Grid.SetTerrain(floor, TerrainDefOf.MetalTile);
        Roof(Shift(floor, -1), RoofDefOf.RoofConstructed);
        Roof(Shift(floor, -1), null);
        c.Check("the surface's own floor is never touched", Grid.TerrainAt(floor) == TerrainDefOf.MetalTile && Tile(floor) == TerrainDefOf.Space, See(floor));
        // A carpeted deck over a wall top keeps the wall top hidden under it.
        var deck = Spot(-20);
        Build(ThingDefOf.Wall, Shift(deck, -1));
        Grid.SetFoundation(deck, TerrainDefOf.Substructure);
        Grid.SetTerrain(deck, c.Def<TerrainDef>("CarpetRed"));
        c.Check("a finished surface deck hides the tile below it", Tile(deck) == ABDefOf.AB_WallTop, See(deck));
        yield return false;
    }

    // A floor laid straight on the surface's Space, as stations generate it, taken up over a basement
    // that has something to hold up. On the ground the surface under it is its own.
    private IEnumerable<bool> SurfaceFloors()
    {
        var tile = c.Def<TerrainDef>("AncientTile");
        var under = Orbit ? TerrainDefOf.Space : Ground;
        var home = Keeper.Position;
        int n = 0;
        foreach (bool ceiling in new[] { false, true })
            foreach (string below in new[] { "a roof", "a bare wall", "nothing" })
                foreach (string how in new[] { "by hand", "by damage" })
                {
                    string label = $"a floor over {below}{(ceiling ? " in a roofed room" : "")}, taken up {how}";
                    var x = At(-20 + 3 * n++, -16);
                    Grid.SetTerrain(x, under);
                    Grid.SetTerrain(x, tile);
                    Grid.SetUnderTerrain(x, under);
                    if (ceiling)
                    {
                        Build(ThingDefOf.Wall, x + IntVec3.South);
                        Roof(x + IntVec3.South, RoofDefOf.RoofConstructed);
                        Roof(x, RoofDefOf.RoofConstructed);
                    }
                    if (below == "a roof") Roof(Shift(x, -1), RoofDefOf.RoofConstructed);
                    else if (below == "a bare wall") Build(ThingDefOf.Wall, Shift(x, -1));
                    c.Check(label + ": it stays until then", Grid.TerrainAt(x) == tile && Tile(x) == under, See(x));
                    if (how == "by damage") Grid.Notify_TerrainDestroyed(x);
                    else
                    {
                        Place(Keeper, x + IntVec3.North);
                        map.designationManager.AddDesignation(new Designation(x, DesignationDefOf.RemoveFloor));
                        Keeper.jobs.StartJob(JobMaker.MakeJob(JobDefOf.RemoveFloor, x), JobCondition.InterruptForced);
                        for (int i = 0; i < 1500 && Grid.TerrainAt(x) == tile; i++) yield return false;
                    }
                    var want = !Orbit ? Ground : below == "a roof" ? ABDefOf.AB_RoofSurface : below == "a bare wall" ? ABDefOf.AB_WallTop : Open;
                    c.Check(label + ": leaves " + want.defName, Grid.TerrainAt(x) == want && Grid.UnderTerrainAt(x) == null, See(x));
                }
        Place(Keeper, home);
    }

    protected override IEnumerable<bool> Script()
    {
        Table();
        foreach (var w in Rooms()) yield return w;
        foreach (var w in UnderPawn()) yield return w;
        Foundations();
        foreach (var w in SurfaceLinks()) yield return w;
        foreach (var w in SurfaceFloors()) yield return w;
        c.Check(Orbit ? "no AB_OpenAir on a playable floor" : "no Space on a ground map", !map.AllCells.Any(x => !bands.InGutter(x)
            && new[] { Grid.TopTerrainAt(x), Grid.UnderTerrainAt(x) }.Contains(Orbit ? ABDefOf.AB_OpenAir : TerrainDefOf.Space)));
        foreach (var w in Ticks(60)) yield return w;
    }
}

public sealed class OrbitTilesOrbit : OrbitTilesBuilt
{
    public override string Id => "aasb.orbit-tiles.orbit";
}

public sealed class OrbitTilesGround : OrbitTilesBuilt
{
    public override string Id => "aasb.orbit-tiles.ground";
    protected override string Kind => "ground";
}

// A two-deck ship over basement rooms leaves and lands on a site with walls and roofs of its own.
// GenerateGravship and PlaceGravshipInMap are what takeoff and landing call.
public abstract class OrbitTilesShip : OrbitTilesBuilt
{
    private void Columns(string stage)
    {
        var wrong = new List<object>();
        int count = 0, checkedCells = 0;
        for (int level = Orbit ? 0 : 1; level <= 2; level++)
            foreach (var low in CellRect.CenteredOn(mid, 46, 40).Cells)
            {
                var x = Shift(low, level);
                if (!Derived(Tile(x))) continue;
                checkedCells++;
                if (Follows(x)) continue;
                count++;
                if (wrong.Count < 6) wrong.Add(See(x));
            }
        c.Check(stage + ": every tile follows the floor below, under decks too", count == 0 && checkedCells > 3000, new { count, checkedCells, wrong });
    }

    // A wall, a roofed cell and a column in the basement, each under Space on the surface.
    private void Basement(IntVec3 at)
    {
        var low = Shift(at, -1);
        Build(ThingDefOf.Wall, low);
        Build(ThingDefOf.Column, low + IntVec3.North);
        Roof(low + IntVec3.East, RoofDefOf.RoofConstructed);
        Roof(low + IntVec3.West, RoofDefOf.RoofConstructed);
    }

    protected override IEnumerable<bool> Script()
    {
        if (Orbit) foreach (var x in CellRect.CenteredOn(mid, 46, 40).Cells) Grid.SetTerrain(x, TerrainDefOf.Space);
        var from = At(-11, 0);
        var to = At(11, 0);
        Basement(from + new IntVec3(-3, 0, 2));
        Basement(to + new IntVec3(3, 0, -3));
        // At the landing site: a roofed room and a bare wall under the hull, and a wall and a roof beside
        // it that the upper deck will overhang.
        foreach (var x in CellRect.CenteredOn(to + new IntVec3(-3, 0, 3), 1).Cells) Roof(x, RoofDefOf.RoofConstructed);
        for (int i = -2; i < 3; i++) Build(ThingDefOf.Wall, to + new IntVec3(i, 0, 0));
        for (int i = -2; i < 3; i++)
        {
            Build(ThingDefOf.Wall, to + new IntVec3(7, 0, i));
            Roof(to + new IntVec3(8, 0, i), RoofDefOf.RoofConstructed);
        }

        foreach (var x in CellRect.CenteredOn(from, 6).Cells) Grid.SetFoundation(x, TerrainDefOf.Substructure);
        foreach (var x in CellRect.CenteredOn(from, 5).EdgeCells) Build(ThingDefOf.Wall, x);
        foreach (var x in CellRect.CenteredOn(from, 5).Cells) if (x.x < from.x + 3) Roof(x, RoofDefOf.RoofConstructed);
        var deck = new CellRect(from.x - 4, from.z - 4, 13, 9);
        foreach (var x in deck.Cells) Grid.SetFoundation(Shift(x, 1), TerrainDefOf.Substructure);
        foreach (var x in deck.EdgeCells) Build(ThingDefOf.Wall, Shift(x, 1));
        foreach (var x in deck.Cells) if (x.z > from.z) Roof(Shift(x, 1), RoofDefOf.RoofConstructed);
        foreach (var x in deck.ContractedBy(1).Cells) if (x.x % 2 == 0) Grid.SetTerrain(Shift(x, 1), c.Def<TerrainDef>("CarpetRed"));
        foreach (var x in CellRect.CenteredOn(from + new IntVec3(-3, 0, 2), 1).Cells) if (x.GetEdifice(map) == null) Grid.SetTerrain(x, c.Def<TerrainDef>("CarpetRed"));
        var engine = (Building_GravEngine)Build(ThingDefOf.GravEngine, from);
        Build(ThingDefOf.PilotConsole, from + new IntVec3(0, 0, 3));
        foreach (var w in Ticks(5)) yield return w;
        c.Check("both decks belong to the ship", deck.Cells.All(x => engine.ValidSubstructure.Contains(Shift(x, 1))), new { count = engine.ValidSubstructure.Count });
        Columns("docked");

        var ship = GravshipUtility.GenerateGravship(engine);
        yield return false;
        c.Check("the ship took its decks", !map.AllCells.Any(x => Grid.FoundationAt(x) == TerrainDefOf.Substructure));
        Columns("launched");
        Current.Game.Gravship = ship;
        try
        {
            GravshipPlacementUtility.PlaceGravshipInMap(ship, to, map, out var landed);
            AccessTools.Method(typeof(GravshipPlacementUtility), "PostSwapMap").Invoke(null, new object[] { ship, landed });
        }
        finally { Current.Game.Gravship = null; }
        foreach (var w in Ticks(60)) yield return w;
        var at = engine.Position;
        c.Check("the ship landed whole", at == to && deck.Cells.All(x => Grid.FoundationAt(Shift(x + (to - from), 1)) == TerrainDefOf.Substructure));
        Columns("landed");
        var held = Shift(to + new IntVec3(7, 0, 0), 1);
        c.Check("the overhanging deck hides the wall top under it", Tile(held) == ABDefOf.AB_WallTop && Grid.FoundationAt(held) == TerrainDefOf.Substructure, See(held));

        // Clearing a landing site lays no ground over an opening or a wall top.
        var wall = At(-15, -14);
        Build(ThingDefOf.Wall, wall);
        GravshipPlacementUtility.ClearArea(map, Shift(wall, 1), new HashSet<IntVec3> { IntVec3.Zero, IntVec3.East }, GravshipPlacementUtility.ClearMode.All);
        c.Check("clearing keeps the wall top and the opening", Tile(Shift(wall, 1)) == ABDefOf.AB_WallTop && Tile(Shift(wall, 1) + IntVec3.East) == Open,
            new[] { See(Shift(wall, 1)), See(Shift(wall, 1) + IntVec3.East) });
    }
}

public sealed class OrbitTilesShipOrbit : OrbitTilesShip
{
    public override string Id => "aasb.orbit-tiles.ship.orbit";
}

public sealed class OrbitTilesShipGround : OrbitTilesShip
{
    public override string Id => "aasb.orbit-tiles.ship.ground";
    protected override string Kind => "ground";
}

public sealed class OrbitTilesGenerated : OrbitTiles
{
    public override string Id => "aasb.orbit-tiles.generated";
    protected override string Kind => c?.Parameter("kind", "basic") ?? "basic";
    // SpaceSettlement's overrideMapSize. A smaller map cuts the platform off or overlaps its cannons.
    protected override int Size => Kind == "station" ? 200 : int.Parse(c?.Parameter("size", "100") ?? "100");

    private void Audit(string stage)
    {
        var wrong = new Dictionary<string, int>();
        var first = new List<object>();
        TerrainDef natural = ThingDefOf.Vacstone.building.naturalTerrain;
        var rock = new int[4];
        int unroofed = 0, badOpen = 0;
        for (int band = 0; band < 4; band++)
        {
            var census = new Dictionary<string, int>();
            foreach (var x in bands.RectOfBand(band))
            {
                var tile = Tile(x);
                census[tile.defName] = census.GetValueOrDefault(tile.defName) + 1;
                if (tile == natural) rock[band]++;
                if (new[] { Grid.TopTerrainAt(x), Grid.UnderTerrainAt(x) }.Contains(Orbit ? ABDefOf.AB_OpenAir : TerrainDefOf.Space)) badOpen++;
                if (band != 1 && tile == natural && x.GetEdifice(map)?.def == ThingDefOf.Vacstone && x.GetRoof(map) != RoofDefOf.RoofRockThin) unroofed++;
                if (band == 0 || (!Orbit && band == 1) || !Derived(tile) || ABRockTops.IsMountainTop(tile) && !Orbit) continue;
                // A finish straight on Space is the surface's own floor.
                if (band == 1 && Grid.FoundationAt(x) == null && Grid.UnderTerrainAt(x) == TerrainDefOf.Space) { census["own floor on Space"] = census.GetValueOrDefault("own floor on Space") + 1; continue; }
                if (Follows(x)) continue;
                var low = Shift(x, -1);
                string key = $"{band - 1}: {tile.defName} over {low.GetRoof(map)?.defName ?? "no roof"} {(low.GetEdifice(map)?.def.holdsRoof == true ? "holder" : "")}";
                wrong[key] = wrong.GetValueOrDefault(key) + 1;
                if (first.Count < 5) first.Add(See(x));
            }
            c.Event("census", new { stage, level = band - 1, census });
        }
        int lost = ground.Count(g => Grid.TopTerrainAt(g.cell) != g.tile);
        if (Orbit) c.Check(stage + ": all real ground is kept", ground.Count > 0 && lost == 0, new { ground.Count, lost });
        c.Check(stage + ": every tile follows the floor below", wrong.Count == 0, new { wrong, first });
        c.Check(stage + (Orbit ? ": no AB_OpenAir on a playable floor" : ": no Space on a ground map"), badOpen == 0, new { badOpen });
        if (Kind is "basic" or "asteroid")
        {
            c.Check(stage + ": the asteroid tapers both ways and has rock on every floor it reaches", rock[1] > rock[2] && rock[2] >= rock[3] && rock[1] > rock[0] && rock[0] > 0 && rock[2] > 0, new { rock });
            c.Check(stage + ": the added rock has thin rock roofs", unroofed == 0, new { unroofed });
            int ledges = bands.RectOfBand(2).Cells.Count(x => ABRockTops.IsThinRockRooftop(Tile(x)) && x.Walkable(map));
            c.Check(stage + ": the ledges can be walked on", ledges > 0, new { ledges });
        }
    }

    protected override IEnumerable<bool> Script()
    {
        Audit("generated");
        if (Orbit)
        {
            var hidden = Enumerable.Range(0, 4).Where(i => i != bands.surfaceBand).SelectMany(i => bands.RectOfBand(i).Cells).Count(x => x.Fogged(map));
            c.Check("nothing is hidden above or below the ground floor", hidden == 0, new { hidden });
        }
        // A large roof change on the surface, on and off.
        var area = CellRect.CenteredOn(mid, 30);
        var before = area.Cells.Select(x => x.GetRoof(map)).ToList();
        foreach (int pass in new[] { 0, 1, 2 })
        {
            var on = Stopwatch.StartNew();
            foreach (var x in area) map.roofGrid.SetRoof(x, RoofDefOf.RoofConstructed);
            on.Stop();
            var off = Stopwatch.StartNew();
            foreach (var x in area) map.roofGrid.SetRoof(x, null);
            off.Stop();
            c.Event("timing", new { stage = "roof change", pass, cells = area.Area, onMs = on.Elapsed.TotalMilliseconds, offMs = off.Elapsed.TotalMilliseconds });
        }
        int i = 0;
        foreach (var x in area) map.roofGrid.SetRoof(x, before[i++]);
        map.roofCollapseBuffer.Clear();
        yield return false;
        Audit("after the roof changes");
    }

    public override void AfterReload(Context ctx)
    {
        base.AfterReload(ctx);
        if (Orbit) Audit("loaded");
    }
}

public sealed class OrbitTilesFilm : OrbitTiles
{
    public override string Id => "aasb.orbit-tiles.film";

    private IEnumerable<bool> Shot(string name, IntVec3 centre, float size)
    {
        ABBandView.SetBand(map, bands.BandOf(centre), false);
        for (int i = 0; i < 60; i++)
        {
            Find.CameraDriver.SetRootPosAndSize(centre.ToVector3Shifted(), size);
            Find.UIRoot.screenshotMode.Active = true;
            yield return false;
        }
        ScreenCapture.CaptureScreenshot(Path.Combine(c.Output, name + ".png"));
        for (int i = 0; i < 10; i++) yield return false;
        Find.UIRoot.screenshotMode.Active = false;
    }

    // The same view with rooftops marked purple and wall tops red.
    private IEnumerable<bool> Marked(string name, IntVec3 centre, float size)
    {
        foreach (var x in CellRect.CenteredOn(centre, 24, 14).ClipInsideRect(bands.RectOfBand(bands.BandOf(centre))))
            if (ABBands.IsRooftop(Tile(x)) || ABRockTops.IsThinRockRooftop(Tile(x))) map.debugDrawer.FlashCell(x, 0.99f, null, 100000);
            else if (Tile(x) == ABDefOf.AB_WallTop) map.debugDrawer.FlashCell(x, 0f, null, 100000);
        foreach (var w in Shot(name, centre, size)) yield return w;
        ((System.Collections.IList)AccessTools.Field(typeof(DebugCellDrawer), "debugCells").GetValue(map.debugDrawer)).Clear();
    }

    protected override void Prepare(Map map)
    {
        // The brightest hour, so shots of two builds match.
        int now = GenTicks.TicksAbs, best = Enumerable.Range(0, 24).OrderByDescending(h => GenCelestial.CelestialSunGlow(map, now + h * 2500)).First();
        Find.TickManager.DebugSetTicksGame(Find.TickManager.TicksGame + best * 2500);
    }

    // Two huts of bare walls, one of them roofed, a column, a fence and a lump of rock.
    private void Huts(IntVec3 at)
    {
        foreach (int side in new[] { -5, 4 })
        {
            var hut = CellRect.CenteredOn(at + new IntVec3(side, 0, 2), 2);
            foreach (var x in hut.EdgeCells) Build(x.x == hut.CenterCell.x && x.z == hut.minZ ? ThingDefOf.Door : ThingDefOf.Wall, x);
            if (side > 0) foreach (var x in hut.Cells) Roof(x, RoofDefOf.RoofConstructed);
        }
        Build(ThingDefOf.Column, at + new IntVec3(-5, 0, -3));
        for (int i = -2; i < 1; i++) Build(c.Def<ThingDef>("Fence"), at + new IntVec3(i, 0, -3));
        foreach (var x in new CellRect(at.x + 3, at.z - 4, 3, 2)) Build(ThingDefOf.Vacstone, x);
    }

    protected override IEnumerable<bool> Script()
    {
        Current.Game.CurrentMap = map;
        foreach (var x in map.AllCells) map.fogGrid.Unfog(x);
        foreach (var w in Shot("1-asteroid-upper-floor", At(0, 0, 1), 32f)) yield return w;
        ClearPlots();
        Huts(At(0, 0));
        foreach (var w in Shot("2-walls-and-roofs-below", At(0, 0, 1), 11f)) yield return w;
        foreach (var w in Marked("2-walls-and-roofs-below-marked", At(0, 0, 1), 11f)) yield return w;
        foreach (var x in CellRect.CenteredOn(mid, 46, 40)) foreach (var t in x.GetThingList(map).ToList()) if (t.def.destroyable && t is not Pawn) t.Destroy();
        foreach (var x in CellRect.CenteredOn(mid, 46, 40)) Roof(x, null);
        foreach (var x in CellRect.CenteredOn(mid, 46, 40)) Grid.SetTerrain(x, TerrainDefOf.Space);
        Huts(At(0, 0, -1));
        foreach (var w in Shot("3-surface-over-basement", At(0, 0), 11f)) yield return w;
        foreach (var w in Marked("3-surface-over-basement-marked", At(0, 0), 11f)) yield return w;
    }

    public override void AfterReload(Context ctx) { }
}

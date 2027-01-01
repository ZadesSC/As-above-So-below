using System;
using System.Collections.Generic;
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

// Issues #369 and #362: links in orbit follow the ground rules. Standalone rwtf adapter, needs Odyssey.
// The same cases run on both maps, so every expectation is one the ground already meets.
//
//   aasb.orbit-links.orbit    A generated asteroid with a basement and two upper floors.
//   aasb.orbit-links.ground   The same cases on a flat desert map.
//   aasb.orbit-links.ship.*   Links on a three-deck gravship that launches and lands.
// Parameter only=name+name runs some of the cases (names in Cases, with dashes for spaces).
//   aasb.orbit-links.film.*   --rendered only: screenshots of links on both floors.
public abstract class OrbitLinks : Rwtf.Scenario
{
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2", "ludeon.rimworld.odyssey" };
    public override string ProgressionMode => "native-frames-v1";
    protected abstract bool Orbit { get; }
    public override FixtureProvider Fixture => new LinkFixture(Orbit);

    protected Context c;
    protected Map map;
    protected ABBandMap bands;
    protected IntVec3 mid;
    private IEnumerator<bool> run;
    private bool finished;

    private static void Layout(IntVec3 size, ref object __result)
    {
        __result = Activator.CreateInstance(AccessTools.TypeByName("AsAboveSoBelow.ABBandPlan"),
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic,
            null, new object[] { size.x, size.z, 4, 1 }, null);
    }

    private sealed class LinkFixture : FixtureProvider
    {
        private readonly bool orbit;
        public LinkFixture(bool orbit) => this.orbit = orbit;

        public override FixtureContract Contract => new()
        {
            Id = "orbit-links", Version = "1", Intent = "generated map with a basement and two floors above", HorizonTicks = 10000,
            Capabilities = new[] { "generated-map", "environment", "save-reload" },
            Interventions = new[] { "floor-count-forced", "storyteller-disabled", "random-diseases-disabled", "random-mental-states-disabled",
                "setup-pawn-world-retirement", "controlled-test-plots" },
            Invariants = new Dictionary<string, double> { { "bands", 4 } }
        };

        public override void Setup(Context c)
        {
            var h = new Harmony("aasb.tests.orbit-links");
            h.Patch(AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABBandedGeneration"), "LayoutFor"),
                postfix: new HarmonyMethod(typeof(OrbitLinks), nameof(Layout)));
            PlanetTile tile;
            MapParent parent;
            if (orbit)
            {
                var layer = Find.WorldGrid.Orbit;
                tile = Enumerable.Range(0, layer.TilesCount).Select(i => new PlanetTile(i, layer)).First(t => !Find.WorldObjects.AnyWorldObjectAt(t));
                var asteroid = (SpaceMapParent)WorldObjectMaker.MakeWorldObject(c.Def<WorldObjectDef>("AsteroidBasic"));
                asteroid.Tile = tile;
                asteroid.Name = "Kestrel";
                asteroid.preciousResource = c.Def<ThingDef>("MineableGold");
                Find.WorldObjects.Add(parent = asteroid);
            }
            else
            {
                tile = Enumerable.Range(0, Find.WorldGrid.TilesCount).Select(i => new PlanetTile(i)).First(t =>
                    t.Tile.PrimaryBiome == BiomeDefOf.Desert && t.Tile.hilliness == Hilliness.Flat && !Find.WorldObjects.AnyMapParentAt(t));
                parent = SettleUtility.AddNewHome(tile, Faction.OfPlayer);
            }
            Current.Game.CurrentMap = GetOrGenerateMapUtility.GetOrGenerateMap(tile, new IntVec3(100, 1, 100), parent.def);
            h.UnpatchAll(h.Id);
            c.Rebind(false);
            var mine = c.Map;
            foreach (var other in Find.Maps.Where(m => m != mine).ToList()) Current.Game.DeinitAndRemoveMap(other, false);
            Current.Game.CurrentMap = mine;
            c.Rebind(false);
            c.ConfigureEnvironment(new EnvironmentPolicy { Storyteller = false, RandomDiseases = false, RandomMentalStates = false, SuppressWildlife = true });
            foreach (var pawn in mine.mapPawns.AllPawnsSpawned.ToList())
            {
                pawn.GetLord()?.Notify_PawnLost(pawn, PawnLostCondition.ExitedMap);
                pawn.DeSpawn();
                Find.WorldPawns.PassToWorld(pawn, PawnDiscardDecideMode.KeepForever);
            }
            // Vanilla removes a space map with no colonists on it.
            var bands = ABBands.CompOf(mine);
            var pad = bands.RectOfBand(bands.surfaceBand).CenterCell + new IntVec3(21, 0, 17);
            foreach (var t in pad.GetThingList(mine).ToList()) if (t.def.destroyable) t.Destroy();
            mine.terrainGrid.SetTerrain(pad, orbit ? TerrainDefOf.OrbitalPlatform : TerrainDefOf.Sand);
            var keeper = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer,
                forceGenerateNewPawn: true, canGeneratePawnRelations: false,
                validatorPostGear: p => !p.WorkTypeIsDisabled(WorkTypeDefOf.Construction) && !p.WorkTypeIsDisabled(WorkTypeDefOf.Hauling)
                    && p.DevelopmentalStage == DevelopmentalStage.Adult));
            keeper.Name = new NameSingle("Keeper");
            GenSpawn.Spawn(keeper, pad, mine);
            keeper.apparel.DestroyAll();
            foreach (var d in new[] { "Apparel_Vacsuit", "Apparel_VacsuitHelmet" })
                keeper.apparel.Wear((Apparel)ThingMaker.MakeThing(c.Def<ThingDef>(d)), false);
            keeper.skills.GetSkill(SkillDefOf.Construction).Level = 20;
            foreach (string project in new[] { "AB2_Ladders", "AB2_Stairs" })
                Find.ResearchManager.FinishProject(c.Def<ResearchProjectDef>(project), doCompletionLetter: false);
        }

        public override void Validate(Context c, string stage)
        {
            var b = ABBands.CompOf(c.Map);
            bool pass = b != null && b.bandCount == 4 && b.surfaceBand == 1 && c.Map.Biome.inVacuum == orbit;
            c.Check("map " + stage, pass);
            c.Event("fixture-validation", new { stage, supported = true, passed = pass, invariants = Contract.Invariants });
        }
    }

    private void Bind(Context ctx)
    {
        c = ctx;
        map = c.Map;
        bands = ABBands.CompOf(map);
        mid = bands.RectOfBand(bands.surfaceBand).CenterCell;
    }

    public override void Setup(Context ctx)
    {
        Bind(ctx);
        // The basement plot is solid floor, so each case lays its own rock or Space.
        // Lowest first: clearing rock under a thick roof writes a mountain top on the floor above.
        foreach (int level in new[] { -1, 0, 1, 2 })
            foreach (var low in CellRect.CenteredOn(mid, 46, 40).Cells)
            {
                var x = bands.Translate(low, bands.surfaceBand + level);
                foreach (var t in x.GetThingList(map).ToList()) if (t.def.destroyable && t is not Pawn) t.Destroy();
                map.roofGrid.SetRoof(x, null);
                map.terrainGrid.SetTerrain(x, level > 0 ? Open : Ground);
            }
        foreach (var x in map.AllCells) map.fogGrid.Unfog(x);
        map.roofCollapseBuffer.Clear();
    }

    protected TerrainDef Open => Orbit ? TerrainDefOf.Space : ABDefOf.AB_OpenAir;
    protected TerrainDef Ground => Orbit ? TerrainDefOf.OrbitalPlatform : TerrainDefOf.Sand;
    protected ThingDef Rock => Orbit ? ThingDefOf.Vacstone : ThingDefOf.Granite;
    protected TerrainGrid Grid => map.terrainGrid;
    protected IntVec3 At(int x, int z, int level = 0) => bands.Translate(mid + new IntVec3(x, 0, z), bands.surfaceBand + level);
    protected IntVec3 Shift(IntVec3 x, int levels) => bands.Translate(x, bands.BandOf(x) + levels);
    protected Pawn Keeper => map.mapPawns.FreeColonistsSpawned.First(p => p.Name.ToStringShort == "Keeper");
    protected ThingDef LinkDef(string name) => c.Def<ThingDef>("AB2_" + name);
    protected bool Rooftop(IntVec3 x) => ABBands.IsRooftop(Grid.TerrainAt(x));
    protected bool BuiltRoof(IntVec3 x) => x.GetRoof(map) == RoofDefOf.RoofConstructed;
    protected TerrainDef Temporary => ABDefOf.AB_TemporaryBridge;
    protected bool NoFooting() => !map.AllCells.Any(x => Grid.FoundationAt(x) == Temporary || Grid.BaseTerrainAt(x) == ABDefOf.AB_OrbitalLanding);

    protected object See(IEnumerable<IntVec3> cells) => cells.Select(x => new
    {
        cell = x.ToString(), level = bands.LevelOf(x), top = Grid.TerrainAt(x).defName, under = Grid.UnderTerrainAt(x)?.defName,
        foundation = Grid.FoundationAt(x)?.defName, roof = x.GetRoof(map)?.defName, fogged = x.Fogged(map), walkable = x.Walkable(map),
        things = x.GetThingList(map).Select(t => t.def.defName + " " + t.stackCount).ToArray(),
        roofBelow = bands.BandOf(x) > 0 ? Shift(x, -1).GetRoof(map)?.defName : null
    }).ToArray();

    protected Thing Build(ThingDef def, IntVec3 x, Rot4 rot = default, bool owned = true)
    {
        var t = ThingMaker.MakeThing(def, def.MadeFromStuff ? ThingDefOf.Steel : null);
        if (owned) t.SetFactionDirect(Faction.OfPlayer);
        return GenSpawn.Spawn(t, x, map, rot);
    }

    // Vanilla keeps a roof only if it connects to something that holds it.
    protected void Support(IntVec3 at, ThingDef link)
    {
        var foot = GenAdj.OccupiedRect(at, Rot4.North, link.Size);
        Build(ThingDefOf.Wall, new IntVec3(foot.minX - 1, 0, foot.maxZ));
    }

    protected static IEnumerable<bool> Ticks(int n)
    {
        int end = Find.TickManager.TicksGame + n;
        while (Find.TickManager.TicksGame < end) yield return false;
    }

    protected void Place(Pawn p, IntVec3 x)
    {
        p.jobs.StopAll();
        p.Position = x;
        p.Notify_Teleported();
    }

    protected IEnumerable<bool> Walk(IntVec3 to, string label)
    {
        var p = Keeper;
        p.jobs.StartJob(JobMaker.MakeJob(JobDefOf.Goto, to), JobCondition.InterruptForced);
        for (int i = 0; i < 1500 && p.Position != to; i++) yield return false;
        c.Check(label, p.Position == to, new { at = p.Position.ToString(), to = to.ToString() });
    }

    // Vanilla placement, hauling and construction by the colonist.
    protected IEnumerable<bool> BuildByHand(ThingDef def, IntVec3 at, string label)
    {
        var report = GenConstruct.CanPlaceBlueprintAt(def, at, Rot4.North, map, stuffDef: ThingDefOf.Steel);
        c.Check(label + ": can be placed", report.Accepted, new { report.Reason });
        if (!report.Accepted) yield break;
        var p = Keeper;
        Place(p, at + new IntVec3(-2, 0, -2));
        var steel = ThingMaker.MakeThing(ThingDefOf.Steel);
        steel.stackCount = ThingDefOf.Steel.stackLimit;
        GenSpawn.Spawn(steel, p.Position + IntVec3.South, map);
        var more = ThingMaker.MakeThing(ThingDefOf.Steel);
        more.stackCount = ThingDefOf.Steel.stackLimit;
        GenSpawn.Spawn(more, p.Position + IntVec3.West, map);
        GenConstruct.PlaceBlueprintForBuild(def, at, map, Rot4.North, Faction.OfPlayer, ThingDefOf.Steel);
        for (int i = 0; i < 5000 && at.GetEdifice(map)?.def != def; i++)
        {
            var plan = at.GetThingList(map).FirstOrDefault(t => t.def.entityDefToBuild == def);
            if (plan != null && i % 5 == 0 && p.CurJob?.playerForced != true)
            {
                string name = plan is Blueprint ? "ConstructDeliverResourcesToBlueprints"
                    : ((Frame)plan).IsCompleted() ? "ConstructFinishFrames" : "ConstructDeliverResourcesToFrames";
                var giver = (WorkGiver_Scanner)c.Def<WorkGiverDef>(name).Worker;
                var job = giver.JobOnThing(p, plan, true);
                if (job != null)
                {
                    job.workGiverDef = giver.def;
                    p.jobs.TryTakeOrderedJob(job);
                }
            }
            yield return false;
        }
        c.Check(label + ": built by a colonist", at.GetEdifice(map)?.def == def, See(new[] { at }));
        foreach (var t in new[] { steel, more }) if (!t.Destroyed) t.Destroy();
    }

    protected Building_ABStairs2 Link(string name, IntVec3 at, string label, out Building_ABStairs2 far)
    {
        var link = Build(LinkDef(name), at, Rot4.North) as Building_ABStairs2;
        return Connected(link, label, out far) ? link : null;
    }

    protected bool Connected(Building_ABStairs2 link, string label, out Building_ABStairs2 far)
    {
        far = link?.Counterparts.FirstOrDefault(x => x.Spawned);
        c.Check(label + ": connects", far != null, new { inspect = link?.GetInspectString() });
        if (far == null && link?.Spawned == true) link.Destroy();
        return far != null;
    }

    // Up from a floor, beside a wall that holds the roof once the link goes.
    private IEnumerable<bool> Up(string name, int x, int z, bool byHand, int level = 0)
    {
        string label = name + (level == 0 ? " up" : " up from level " + level);
        var at = At(x, z, level);
        Support(at, LinkDef(name));
        foreach (bool lower in new[] { true, false })
        {
            Building_ABStairs2 near, far;
            if (byHand)
            {
                foreach (var w in BuildByHand(LinkDef(name), at, label)) yield return w;
                near = at.GetEdifice(map) as Building_ABStairs2;
                if (!Connected(near, label, out far)) yield break;
            }
            else
            {
                near = Link(name, at, label, out far);
                if (near == null) yield break;
            }
            var foot = far.OccupiedRect().Cells.ToList();
            var ring = far.OccupiedRect().ExpandedBy(1).EdgeCells.ToList();
            c.Check(label + ": lands on a rooftop over a real roof", foot.All(k => Rooftop(k) && BuiltRoof(Shift(k, -1)) && k.Walkable(map) && !k.Fogged(map)), See(foot));
            c.Check(label + ": nothing beside the landing changes", ring.All(k => Grid.TerrainAt(k) == Open || (!lower && Rooftop(k))
                || Shift(k, -1).GetEdifice(map)?.def == ThingDefOf.Wall), See(ring));
            Place(Keeper, at + new IntVec3(-2, 0, 0));
            foreach (var w in Walk(far.Position, label + ": climbs")) yield return w;
            foreach (var w in Walk(at + new IntVec3(-2, 0, 0), label + ": comes back")) yield return w;
            (lower ? near : far).Destroy(DestroyMode.Deconstruct);
            foreach (var w in Ticks(90)) yield return w;
            c.Check(label + ": removed from " + (lower ? "below" : "above") + ", both ends go", !near.Spawned && !far.Spawned);
            c.Check(label + ": the roof and rooftop stay", foot.All(k => Rooftop(k) && BuiltRoof(Shift(k, -1))), See(foot));
            foreach (var k in foot) map.roofGrid.SetRoof(Shift(k, -1), null);
            foreach (var w in Ticks(60)) yield return w;
            c.Check(label + ": the rooftop goes with its roof", foot.All(k => Grid.TerrainAt(k) == Open), See(foot));
        }
    }

    // Down from a floor. Fill sets up each landing cell; after gives what each should be once the link has gone.
    private IEnumerable<bool> Down(string name, string label, int x, int z, int level, Action<List<IntVec3>> fill,
        Func<IntVec3, int, bool> landed, Func<IntVec3, int, bool> after, bool walk = true)
    {
        var at = At(x, z, level);
        foreach (bool lower in new[] { true, false })
        {
            var foot = GenAdj.OccupiedRect(Shift(at, -1), Rot4.North, LinkDef(name).Size).Cells.ToList();
            fill(foot);
            c.Event("before", new { label, foot = See(foot) });
            var near = Link(name, at, label, out var far);
            if (near == null) yield break;
            c.Check(label + ": landing", foot.Select((k, i) => landed(k, i) && k.Walkable(map) && !k.Fogged(map)
                && k.GetEdifice(map) == far).All(ok => ok), See(foot));
            if (walk)
            {
                Place(Keeper, at + new IntVec3(-2, 0, 0));
                foreach (var w in Walk(far.Position, label + ": climbs down")) yield return w;
                foreach (var w in Walk(at + new IntVec3(-2, 0, 0), label + ": comes back")) yield return w;
            }
            (lower ? far : near).Destroy(DestroyMode.Deconstruct);
            foreach (var w in Ticks(90)) yield return w;
            c.Check(label + ": removed from " + (lower ? "below" : "above"), !near.Spawned && !far.Spawned
                && foot.Select((k, i) => after(k, i)).All(ok => ok), See(foot));
        }
    }

    private int Count(ThingDef def, IntVec3 near) => map.listerThings.ThingsOfDef(def)
        .Where(t => bands.BandOf(t.Position) == bands.BandOf(near) && t.Position.InHorDistOf(near, 8f)).Sum(t => t.stackCount);

    protected void Plant(IntVec3 x, ThingDef rock)
    {
        Grid.SetTerrain(x, Rock.building.naturalTerrain);
        GenSpawn.Spawn(rock, x, map);
    }

    private static IEnumerable<(string name, IEnumerable<bool> steps)> None => Enumerable.Empty<(string, IEnumerable<bool>)>();

    protected virtual IEnumerable<(string name, IEnumerable<bool> steps)> Cases()
    {
        yield return ("fog", Fog());
        yield return ("ladder up", Up("LadderUp", -18, 15, true));
        yield return ("stairs up", Up("StairsUp", -9, 15, true));
        yield return ("grand stairs up", Up("GrandStairsUp", 0, 15, false));
        yield return ("loose", Loose());
        yield return ("thin rock", ThinRock());
        yield return ("rock", InRock());
        yield return ("ruin", Ruin());
        yield return ("floor", Floor());
        if (Orbit) yield return ("space", InSpace());
        if (Orbit) yield return ("bridge plan", BridgePlan());
        yield return ("basement up", BasementUp());
        yield return ("two down", TwoDown());
        yield return ("elevator", Elevator());
        yield return ("open stop", OpenStop());
        if (Orbit) yield return ("replace", Replace());
        yield return ("room", Room());
        yield return ("deck", Deck());
        yield return ("occupied", Occupied());
        if (Orbit) yield return ("ceiling", UnderCeiling());
        yield return ("adopt ladder", Adopt("Ladder", -18));
        yield return ("adopt stairs", Adopt("Stairs", 0));
        yield return ("save", LeaveForSave());
    }

    // No support for the roof once the link goes: vanilla brings it down.
    private IEnumerable<bool> Loose()
    {
        var at = At(9, 15);
        var near = Link("LadderUp", at, "ladder with no other support", out var far);
        if (near == null) yield break;
        var upper = far.Position;
        near.Destroy(DestroyMode.Deconstruct);
        foreach (var w in Ticks(120)) yield return w;
        c.Check("ladder with no other support: roof and rooftop go", !at.Roofed(map) && Grid.TerrainAt(upper) == Open, See(new[] { upper }));
    }

    private IEnumerable<bool> ThinRock()
    {
        var at = At(18, 15);
        Support(at, LinkDef("LadderUp"));
        foreach (var x in CellRect.CenteredOn(at, 1).Cells)
        {
            Grid.SetTerrain(x, Rock.building.naturalTerrain);
            map.roofGrid.SetRoof(x, RoofDefOf.RoofRockThin);
        }
        var near = Link("LadderUp", at, "under a thin rock roof", out var far);
        if (near == null) yield break;
        var upper = far.Position;
        c.Check("under a thin rock roof: lands on a rooftop", Rooftop(upper) && at.GetRoof(map) == RoofDefOf.RoofRockThin, See(new[] { upper }));
        near.Destroy(DestroyMode.Deconstruct);
        foreach (var w in Ticks(90)) yield return w;
        c.Check("under a thin rock roof: both stay", Rooftop(upper) && at.GetRoof(map) == RoofDefOf.RoofRockThin, See(new[] { upper }));
    }

    private IEnumerable<bool> InRock()
    {
        var ore = c.Def<ThingDef>("MineableSteel");
        foreach (string name in new[] { "LadderDown", "StairsDown", "GrandStairsDown" })
        {
            string label = name + " into rock";
            int x = name == "LadderDown" ? -18 : name == "StairsDown" ? -9 : 0;
            int size = LinkDef(name).Size.Area;
            int before = 0;
            foreach (var w in Down(name, label, x, 4, 0, foot =>
                {
                    var area = CellRect.FromCellList(foot).ExpandedBy(2);
                    foreach (var k in area.Cells)
                    {
                        foreach (var t in k.GetThingList(map).ToList()) t.Destroy();
                        Plant(k, foot.Contains(k) ? ore : Rock);
                    }
                    // Room for the yield, as a dug-out basement would have.
                    foreach (var k in area.ExpandedBy(3).EdgeCells) Grid.SetTerrain(k, Ground);
                    before = Count(ThingDefOf.Steel, foot[0]);
                },
                (k, _) => Grid.TerrainAt(k) != Temporary, (k, _) => k.GetEdifice(map) == null && k.Walkable(map))) yield return w;
            var end = Shift(At(x, 4), -1);
            // Deconstructing the far end refunds steel there too, so only a lower bound is fixed.
            int got = Count(ThingDefOf.Steel, end) - before;
            c.Check(label + ": the ore is dropped on that floor", got >= size * ore.building.EffectiveMineableYield,
                new { got, expected = size * ore.building.EffectiveMineableYield });
        }
    }

    private IEnumerable<bool> Ruin()
    {
        foreach (var w in Down("LadderDown", "onto a ruin", 9, 4, 0, foot =>
            {
                if (foot[0].GetEdifice(map) == null) Build(ThingDefOf.Wall, foot[0], default, owned: false);
            }, (k, _) => Grid.TerrainAt(k) == Ground, (k, _) => Grid.TerrainAt(k) == Ground && k.GetEdifice(map) == null)) yield return w;
    }

    // Things the landing doesn't touch.
    private IEnumerable<bool> Floor()
    {
        foreach (var w in Down("LadderDown", "onto a floor with silver and a conduit", 18, 4, 0, foot =>
            {
                foreach (var t in foot[0].GetThingList(map).ToList()) t.Destroy();
                var silver = ThingMaker.MakeThing(ThingDefOf.Silver);
                silver.stackCount = 40;
                GenSpawn.Spawn(silver, foot[0], map);
                Build(ThingDefOf.PowerConduit, foot[0]);
            }, (k, _) => Grid.TerrainAt(k) == Ground && k.GetFirstThing(map, ThingDefOf.PowerConduit) != null,
            (k, _) => Grid.TerrainAt(k) == Ground && k.GetFirstThing(map, ThingDefOf.PowerConduit) != null
                && Count(ThingDefOf.Silver, k) == 40)) yield return w;
    }

    private IEnumerable<bool> InSpace()
    {
        void Clear(IEnumerable<IntVec3> cells)
        {
            foreach (var k in cells)
            {
                foreach (var t in k.GetThingList(map).ToList()) t.Destroy();
                Grid.SetTerrain(k, Open);
            }
        }
        bool Footing(IntVec3 k, int _) => Grid.TerrainAt(k) == Temporary && Grid.BaseTerrainAt(k) == Open;
        bool Gone(IntVec3 k, int _) => Grid.TerrainAt(k) == Open;
        foreach (string name in new[] { "LadderDown", "StairsDown", "GrandStairsDown", "VehicleRampDown" })
            foreach (var w in Down(name, name + " into Space", name == "LadderDown" ? -18 : name == "StairsDown" ? -9 : 0, -6, 0,
                foot => Clear(CellRect.FromCellList(foot).ExpandedBy(2).Cells), Footing, Gone)) yield return w;
        foreach (var w in Down("StairsDown", "half on rock, half on Space", 9, -6, 0, foot =>
            {
                Clear(CellRect.FromCellList(foot).ExpandedBy(2).Cells);
                Plant(foot[0], Rock);
            }, (k, i) => i == 0 ? Grid.TerrainAt(k) == Rock.building.leaveTerrain : Footing(k, i),
            (k, i) => i == 0 ? Grid.TerrainAt(k) == Rock.building.leaveTerrain : Gone(k, i))) yield return w;
        // From the basement up to Space on the surface floor, beside the asteroid.
        var hole = At(18, -6);
        Clear(CellRect.CenteredOn(hole, 1).Cells);
        var planned = GenConstruct.PlaceBlueprintForBuild(c.Def<TerrainDef>("HeavyBridge"), hole, map, Rot4.North, Faction.OfPlayer, null);
        c.Check("basement up to Space: refused over a planned bridge, which a rooftop can't take", !Can(LinkDef("LadderUp"), Shift(hole, -1)).Accepted);
        planned.Destroy();
        var near = Link("LadderUp", Shift(hole, -1), "basement up to Space", out var far);
        if (near == null) yield break;
        c.Check("basement up to Space: a rooftop over a real roof", Rooftop(hole) && BuiltRoof(Shift(hole, -1)) && Grid.FoundationAt(hole) == null, See(new[] { hole }));
        near.Destroy(DestroyMode.Deconstruct);
        foreach (var w in Ticks(120)) yield return w;
        c.Check("basement up to Space: nothing else holds the roof, so both go", Gone(hole, 0) && !Shift(hole, -1).Roofed(map), See(new[] { hole }));
        c.Check("Space can't hold the near end", !GenConstruct.CanPlaceBlueprintAt(LinkDef("LadderDown"), hole, Rot4.North, map, stuffDef: ThingDefOf.Steel).Accepted);
        c.Check("no temporary footing left", NoFooting());
    }

    // A heavy bridge can be planned on the landing before or after the link. A wooden one can't hold it.
    private IEnumerable<bool> BridgePlan()
    {
        var ladder = LinkDef("LadderDown");
        var bridge = c.Def<TerrainDef>("HeavyBridge");
        AcceptanceReport CanPlace(BuildableDef def, IntVec3 x)
        {
            ABLinkLanding.InvalidatePlacementCache();
            return GenConstruct.CanPlaceBlueprintAt(def, x, Rot4.North, map, stuffDef: def is ThingDef ? ThingDefOf.Steel : null);
        }

        var first = At(18, -12);
        Grid.SetTerrain(Shift(first, -1), Open);
        var plan = GenConstruct.PlaceBlueprintForBuild(bridge, Shift(first, -1), map, Rot4.North, Faction.OfPlayer, null);
        c.Check("heavy bridge planned first: the link is accepted", CanPlace(ladder, first).Accepted, new { CanPlace(ladder, first).Reason });
        var over = Build(ladder, first) as Building_ABStairs2;
        foreach (var w in Ticks(30)) yield return w;
        c.Check("heavy bridge planned first: the link lands and the plan stays", plan.Spawned
            && Grid.TerrainAt(Shift(first, -1)) == Temporary && over.AnyLiveCounterpart, new { inspect = over.GetInspectString() });
        over.Destroy();
        foreach (var w in Ticks(30)) yield return w;
        c.Check("heavy bridge planned first: the plan outlives the link", plan.Spawned && Grid.TerrainAt(Shift(first, -1)) == Open);
        plan.Destroy();
        plan = GenConstruct.PlaceBlueprintForBuild(TerrainDefOf.Bridge, Shift(first, -1), map, Rot4.North, Faction.OfPlayer, null);
        var refusal = CanPlace(ladder, first);
        c.Check("wooden bridge planned first: the link is refused because of it", !refusal.Accepted
            && refusal.Reason == "AB_LandingBlocked".Translate(-1, plan.LabelShort), new { refusal.Reason, plan.LabelShort });
        plan.Destroy();

        // A wall lamp needs no ground, so its plan stays.
        var wall = Shift(first, -1) + IntVec3.North;
        Grid.SetTerrain(wall, Ground);
        Build(ThingDefOf.Wall, wall);
        plan = GenConstruct.PlaceBlueprintForBuild(c.Def<ThingDef>("WallLamp"), Shift(first, -1), map, Rot4.North, Faction.OfPlayer, null);
        c.Check("wall lamp planned first: the link is accepted", plan.Spawned && CanPlace(ladder, first).Accepted, new { CanPlace(ladder, first).Reason });
        over = Build(ladder, first) as Building_ABStairs2;
        c.Check("wall lamp planned first: the link lands and the plan stays", plan.Spawned
            && Grid.TerrainAt(Shift(first, -1)) == Temporary && over.AnyLiveCounterpart, new { inspect = over.GetInspectString() });
        over.Destroy();
        if (plan.Spawned) plan.Destroy();

        var at = At(12, -12);
        var landing = Shift(at, -1);
        Grid.SetTerrain(landing, Open);
        var linkPlan = GenConstruct.PlaceBlueprintForBuild(ladder, at, map, Rot4.North, Faction.OfPlayer, ThingDefOf.Steel);
        c.Check("bridge planned second: the bridge can be planned", CanPlace(bridge, landing).Accepted);
        plan = GenConstruct.PlaceBlueprintForBuild(bridge, landing, map, Rot4.North, Faction.OfPlayer, null);
        // The plan becomes a frame as it does when a colonist brings the first materials.
        linkPlan.TryReplaceWithSolidThing(Keeper, out var solid, out _);
        var frame = (Frame)solid;
        foreach (var cost in frame.TotalMaterialCost())
        {
            var t = ThingMaker.MakeThing(cost.thingDef);
            t.stackCount = cost.count;
            frame.resourceContainer.TryAdd(t);
        }
        frame.workDone = frame.WorkToBuild;
        frame.CompleteConstruction(Keeper);
        var link = at.GetEdifice(map) as Building_ABStairs2;
        c.Check("bridge planned second: the link lands and the plan stays", link?.AnyLiveCounterpart == true && plan.Spawned
            && Grid.TerrainAt(landing) == Temporary, See(new[] { at, landing }));
        plan.Destroy();
        Supplied(bridge, landing).CompleteConstruction(Keeper);
        c.Check("bridge planned second: built, it replaces the temporary one", link?.AnyLiveCounterpart == true
            && Grid.FoundationAt(landing) == bridge, See(new[] { at, landing }));
        link?.Destroy(DestroyMode.Deconstruct);
        foreach (var w in Ticks(30)) yield return w;
        c.Check("bridge planned second: the bridge stays when the link goes", Grid.FoundationAt(landing) == bridge && NoFooting(), See(new[] { landing }));
    }

    // Only what the landing opens is revealed.
    private IEnumerable<bool> Fog()
    {
        foreach (string kind in new[] { "room", "cave", "corner" })
            foreach (string name in new[] { "LadderDown", "StairsDown", "GrandStairsDown" })
            {
                bool room = kind == "room", opens = kind == "cave";
                string label = name + (room ? " beside a sealed room" : opens ? " into a cave" : " touching a cave at a corner");
                var at = At(-12, 0);
                var foot = GenAdj.OccupiedRect(Shift(at, -1), Rot4.North, LinkDef(name).Size);
                var area = foot.ExpandedBy(6);
                void Reset()
                {
                    foreach (var k in area.Cells)
                    {
                        foreach (var t in k.GetThingList(map).ToList()) t.Destroy();
                        map.roofGrid.SetRoof(k, null);
                        Grid.SetTerrain(k, Ground);
                        map.fogGrid.Unfog(k);
                    }
                }
                Reset();
                // The room's wall touches the footprint. The cave has no wall there, or meets it only diagonally.
                var inside = new CellRect(foot.maxX + (room ? 2 : 1), kind == "corner" ? foot.maxZ + 1 : foot.minZ, 3, 3);
                var walls = inside.ExpandedBy(1);
                CellRect hidden;
                if (!room)
                {
                    hidden = foot.ExpandedBy(4);
                    foreach (var k in hidden.Cells) if (!inside.Contains(k)) Plant(k, Rock);
                }
                else
                {
                    hidden = walls;
                    foreach (var k in walls.EdgeCells) Build(ThingDefOf.Wall, k, default, owned: false);
                }
                var sleeper = PawnGenerator.GeneratePawn(new PawnGenerationRequest(c.Def<PawnKindDef>("Mech_Scyther"), Faction.OfMechanoids,
                    forceGenerateNewPawn: true));
                GenSpawn.Spawn(sleeper, inside.CenterCell, map);
                sleeper.mindState.Active = false;
                map.fogGrid.Refog(hidden);
                c.Check(label + ": hidden before", inside.Cells.All(k => k.Fogged(map)) && !sleeper.mindState.Active);
                var near = Link(name, at, label, out var far);
                if (near != null)
                {
                    foreach (var w in Ticks(30)) yield return w;
                    c.Check(label + ": the landing is explored", foot.Cells.All(k => !k.Fogged(map)));
                    c.Check(label + (opens ? ": it is revealed and the pawn wakes" : ": it stays hidden and the pawn asleep"),
                        inside.Cells.All(k => k.Fogged(map) != opens) && sleeper.mindState.Active == opens,
                        new { fogged = inside.Cells.Count(k => k.Fogged(map)), sleeper.mindState.Active });
                    if (!room)
                        c.Check(label + ": the rock around the landing shows",
                            foot.ExpandedBy(1).EdgeCells.All(k => inside.Contains(k) || !k.Fogged(map)));
                    // A colonist coming off the link reveals by the same rule. They stop on the cell they land on:
                    // another step would reveal through vanilla's door code. Grand stairs land them at the middle
                    // of the north edge, which touches neither cave.
                    if (!room && name != "GrandStairsDown")
                    {
                        sleeper.Destroy();
                        map.fogGrid.Refog(inside);
                        Place(Keeper, at + new IntVec3(-2, 0, 0));
                        var landing = new IntVec3(foot.CenterCell.x, 0, foot.maxZ);
                        foreach (var w in Walk(landing, label + ": a colonist climbs down")) yield return w;
                        c.Check(label + (opens ? ": arriving reveals it" : ": it stays hidden on arrival"),
                            inside.Cells.All(k => k.Fogged(map) != opens), new { fogged = inside.Cells.Count(k => k.Fogged(map)) });
                        Place(Keeper, At(20, 17));
                    }
                    near.Destroy();
                }
                Reset();
                yield return false;
            }
    }

    private IEnumerable<bool> BasementUp()
    {
        var at = At(-12, 9, -1);
        foreach (bool lower in new[] { true, false })
        {
            var near = Link("StairsUp", at, "basement up to the surface", out var far);
            if (near == null) yield break;
            var foot = far.OccupiedRect().Cells.ToList();
            bool Same() => foot.All(x => Grid.TerrainAt(x) == Ground && !Shift(x, -1).Roofed(map));
            c.Check("basement up to the surface: the ground and roofs are left alone", Same(), See(foot));
            Place(Keeper, at + new IntVec3(-2, 0, 0));
            foreach (var w in Walk(Shift(at, 1) + new IntVec3(-2, 0, 0), "basement up to the surface: climbs")) yield return w;
            foreach (var w in Walk(at + new IntVec3(-2, 0, 0), "basement up to the surface: comes back")) yield return w;
            (lower ? near : far).Destroy(DestroyMode.Deconstruct);
            foreach (var w in Ticks(60)) yield return w;
            c.Check("basement up to the surface: removed", !near.Spawned && !far.Spawned && Same(), See(foot));
        }
        Place(Keeper, At(20, 17));
    }

    private IEnumerable<bool> TwoDown()
    {
        var at = At(9, -15, 2);
        // A wall on both floors holds the roof the ladder starts from, and one holds the roof under its landing.
        var tower = at + IntVec3.West * 4;
        foreach (int down in new[] { -2, -1 })
        {
            Build(ThingDefOf.Wall, Shift(tower, down));
            map.roofGrid.SetRoof(Shift(tower, down), RoofDefOf.RoofConstructed);
        }
        foreach (var x in CellRect.CenteredOn(at, 3).Cells) map.roofGrid.SetRoof(Shift(x, -1), RoofDefOf.RoofConstructed);
        Support(Shift(at, -2), LinkDef("LadderDown"));
        var landing = Shift(at, -1);
        bool Unroofed() => !Shift(landing, -1).Roofed(map);
        if (Orbit)
        {
            foreach (var w in Down("LadderDown", "upper floor down over nothing", 9, -15, 2, _ => { },
                (k, _) => Grid.TerrainAt(k) == Temporary && Unroofed(), (k, _) => Grid.TerrainAt(k) == Open && Unroofed())) yield return w;
            yield break;
        }
        var report = Can(LinkDef("LadderDown"), at);
        c.Check("upper floor down over nothing: refused", !report.Accepted && report.Reason == "AB_LandingNoGround".Translate(1, 0), new { report.Reason });
        var forced = Build(LinkDef("LadderDown"), at) as Building_ABStairs2;
        c.Check("upper floor down over nothing: one spawned anyway connects to nothing", !forced.AnyLiveCounterpart
            && Grid.TerrainAt(landing) == Open && Unroofed(), See(new[] { landing }));
        forced.Destroy();
        map.roofGrid.SetRoof(Shift(landing, -1), RoofDefOf.RoofConstructed);
        c.Check("upper floor down: accepted once the floor below has a roof there", Can(LinkDef("LadderDown"), at).Accepted);
        foreach (var w in Down("LadderDown", "upper floor down onto a rooftop", 9, -15, 2, _ => { },
            (k, _) => Rooftop(k) && BuiltRoof(Shift(k, -1)), (k, _) => Rooftop(k) && BuiltRoof(Shift(k, -1)))) yield return w;
        // The landing opens while the ladder is being built.
        var frame = Supplied("LadderDown", at);
        map.roofGrid.SetRoof(Shift(landing, -1), null);
        Grid.SetTerrain(landing, Open);
        frame.CompleteConstruction(Keeper);
        c.Check("upper floor down: a frame waits when the roof below has gone", frame.Spawned && frame.IsForbidden(Faction.OfPlayer) && Unroofed());
        map.roofGrid.SetRoof(Shift(landing, -1), RoofDefOf.RoofConstructed);
        ABPlannedLandings.Of(map).RecheckRefused();
        c.Check("upper floor down: it is released once the roof is back", !frame.IsForbidden(Faction.OfPlayer));
        frame.Destroy();

        // The same where the player hasn't looked yet.
        map.roofGrid.SetRoof(Shift(landing, -1), null);
        Grid.SetTerrain(landing, Open);
        map.fogGrid.Refog(CellRect.SingleCell(landing));
        c.Check("unexplored open landing: placement doesn't give it away", landing.Fogged(map) && Can(LinkDef("LadderDown"), at).Accepted);
        frame = Supplied("LadderDown", at);
        frame.CompleteConstruction(Keeper);
        c.Check("unexplored open landing: refused on completion and revealed", frame.Spawned && frame.IsForbidden(Faction.OfPlayer)
            && !landing.Fogged(map) && Unroofed(), See(new[] { landing }));
        frame.Destroy();
    }

    private AcceptanceReport Can(BuildableDef def, IntVec3 x)
    {
        ABLinkLanding.InvalidatePlacementCache();
        return GenConstruct.CanPlaceBlueprintAt(def, x, Rot4.North, map, stuffDef: def.MadeFromStuff ? ThingDefOf.Steel : null);
    }

    private Frame Supplied(BuildableDef def, IntVec3 at)
    {
        var frame = (Frame)ThingMaker.MakeThing(def is ThingDef t ? t.frameDef : ((TerrainDef)def).frameDef, def.MadeFromStuff ? ThingDefOf.Steel : null);
        frame.SetFactionDirect(Faction.OfPlayer);
        GenSpawn.Spawn(frame, at, map, Rot4.North);
        foreach (var cost in frame.TotalMaterialCost())
        {
            var item = ThingMaker.MakeThing(cost.thingDef);
            item.stackCount = cost.count;
            frame.resourceContainer.TryAdd(item);
        }
        frame.workDone = frame.WorkToBuild;
        return frame;
    }

    private Frame Supplied(string link, IntVec3 at) => Supplied(LinkDef(link), at);

    // Building over the temporary bridge, and moving the stairs instead.
    private IEnumerable<bool> Replace()
    {
        var bridge = c.Def<TerrainDef>("HeavyBridge");
        var at = At(12, 0);
        var foot = GenAdj.OccupiedRect(Shift(at, -1), Rot4.North, LinkDef("StairsDown").Size).Cells.ToList();
        foreach (var x in CellRect.FromCellList(foot).ExpandedBy(4).Cells) Grid.SetTerrain(x, Open);
        int Steel() => map.listerThings.ThingsOfDef(ThingDefOf.Steel).Sum(t => t.stackCount);
        var near = Link("StairsDown", at, "build over it", out var far);
        if (near == null) yield break;
        var cell = foot[0];
        c.Check("temporary bridge: only a bridge that holds the stairs can go over it", Can(bridge, cell).Accepted
            && !Can(TerrainDefOf.Bridge, cell).Accepted && !Can(TerrainDefOf.MetalTile, cell).Accepted
            && !GenConstruct.CanBuildOnTerrain(TerrainDefOf.Substructure, cell, map, Rot4.North)
            && !Can(TerrainDefOf.Substructure, cell).Accepted, new { heavy = Can(bridge, cell).Reason, wood = Can(TerrainDefOf.Bridge, cell).Reason,
            tile = Can(TerrainDefOf.MetalTile, cell).Reason, deck = Can(TerrainDefOf.Substructure, cell).Reason });
        c.Check("temporary bridge: players can't remove it", !Grid.CanRemoveFoundationAt(cell) && !Grid.CanRemoveTopLayerAt(cell));

        // Outward from the landing first, then under it: planned, supplied from upstairs and built by the colonist.
        Place(Keeper, At(9, 0));
        var supply = ThingMaker.MakeThing(ThingDefOf.Steel);
        supply.stackCount = 60;
        GenSpawn.Spawn(supply, At(9, 1), map);
        Find.ResearchManager.FinishProject(c.Def<ResearchProjectDef>("HeavyBridges"), doCompletionLetter: false);
        var outward = foot[0] + IntVec3.West;
        foreach (var x in new[] { outward, foot[0], foot[1] })
        {
            var report = Can(bridge, x);
            c.Check("replace in place: a heavy bridge can be planned", report.Accepted, new { x = x.ToString(), report.Reason });
            if (!report.Accepted) yield break;
            GenConstruct.PlaceBlueprintForBuild(bridge, x, map, Rot4.North, Faction.OfPlayer, null);
            for (int i = 0; i < 5000 && Grid.FoundationAt(x) != bridge; i++)
            {
                var plan = x.GetThingList(map).FirstOrDefault(t => t.def.entityDefToBuild == bridge);
                if (plan != null && i % 5 == 0 && Keeper.CurJob?.playerForced != true)
                {
                    string name = plan is Blueprint ? "ConstructDeliverResourcesToBlueprints"
                        : ((Frame)plan).IsCompleted() ? "ConstructFinishFrames" : "ConstructDeliverResourcesToFrames";
                    var giver = (WorkGiver_Scanner)c.Def<WorkGiverDef>(name).Worker;
                    if (giver.JobOnThing(Keeper, plan, true) is Job job)
                    {
                        job.workGiverDef = giver.def;
                        Keeper.jobs.TryTakeOrderedJob(job);
                    }
                }
                yield return false;
            }
            c.Check("replace in place: a colonist builds it from the landing", Grid.FoundationAt(x) == bridge && near.Spawned && far.Spawned
                && near.Counterparts.Contains(far), See(new[] { x }));
        }
        Place(Keeper, At(20, 17));
        near.Destroy(DestroyMode.Deconstruct);
        foreach (var w in Ticks(30)) yield return w;
        c.Check("replace in place: the player's bridge stays when the stairs go", foot.All(x => Grid.FoundationAt(x) == bridge) && NoFooting(), See(foot));

        // New stairs onto that bridge while others stand on a temporary one.
        var old = At(18, 0);
        var oldFoot = Shift(old, -1);
        Grid.SetTerrain(oldFoot, Open);
        var first = Link("LadderDown", old, "move the stairs: old", out _);
        var second = Link("StairsDown", at, "move the stairs: new", out _);
        if (first == null || second == null) yield break;
        c.Check("move the stairs: new ones use the player's bridge", foot.All(x => Grid.FoundationAt(x) == bridge));
        int steel = Steel();
        first.Destroy();
        foreach (var w in Ticks(30)) yield return w;
        c.Check("move the stairs: only the temporary bridge goes, and leaves nothing", Grid.TerrainAt(oldFoot) == Open && Steel() == steel
            && second.AnyLiveCounterpart && foot.All(x => Grid.FoundationAt(x) == bridge), See(foot.Append(oldFoot)));
        second.Destroy();

        // Stairs facing east: the bridge covers their own footprint.
        var east = At(12, 6);
        foreach (var x in CellRect.CenteredOn(Shift(east, -1), 2).Cells) Grid.SetTerrain(x, Open);
        var turned = Build(LinkDef("StairsDown"), east, Rot4.East) as Building_ABStairs2;
        var turnedFoot = GenAdj.OccupiedRect(Shift(east, -1), Rot4.East, LinkDef("StairsDown").Size);
        c.Check("facing east: the bridge covers exactly the landing", turned.AnyLiveCounterpart && turnedFoot.Width == 2
            && CellRect.CenteredOn(Shift(east, -1), 2).Cells.All(x => Grid.TerrainAt(x) == (turnedFoot.Contains(x) ? Temporary : Open)), See(turnedFoot.Cells));
        turned.Destroy();
        foreach (var w in Ticks(30)) yield return w;
        c.Check("facing east: it all goes", turnedFoot.Cells.All(x => Grid.TerrainAt(x) == Open), See(turnedFoot.Cells));

        // A room whose floor was closed by a roof below keeps it when that roof goes (#371), stairs or not.
        var sealedTop = At(-3, 0, 2);
        var sealedHole = Shift(sealedTop, -1);
        Support(Shift(sealedHole, -1), LinkDef("LadderDown"));
        map.roofGrid.SetRoof(sealedHole, RoofDefOf.RoofConstructed);
        var inRoom = Link("LadderDown", sealedTop, "a floor closed under the bridge", out _);
        if (inRoom != null)
        {
            map.roofGrid.SetRoof(Shift(sealedHole, -1), RoofDefOf.RoofConstructed);
            map.roofGrid.SetRoof(Shift(sealedHole, -1), null);
            inRoom.Destroy();
            foreach (var w in Ticks(30)) yield return w;
            c.Check("a floor closed under the bridge: it stays when the stairs go", Rooftop(sealedHole), See(new[] { sealedHole }));
        }

        // A roof built below while the stairs stand; and a wall below that.
        foreach (bool wall in new[] { false, true })
        {
            var top = At(wall ? 21 : 18, 0, 2);
            var hole = Shift(top, -1);
            string label = wall ? "down onto a wall top" : "a roof built below the temporary bridge";
            if (wall) Build(ThingDefOf.Wall, Shift(hole, -1));
            else Support(Shift(hole, -1), LinkDef("LadderDown"));
            map.roofGrid.SetRoof(hole, RoofDefOf.RoofConstructed);
            if (wall)
                foreach (BuildableDef def in new BuildableDef[] { TerrainDefOf.MetalTile, ThingDefOf.PowerConduit })
                {
                    var plan = GenConstruct.PlaceBlueprintForBuild(def, hole, map, Rot4.North, Faction.OfPlayer, null);
                    var refusal = Can(LinkDef("LadderDown"), top);
                    c.Check(label + ": refused over a planned " + def.defName, Grid.TerrainAt(hole) == ABDefOf.AB_WallTop && plan.Spawned
                        && !refusal.Accepted && refusal.Reason == "AB_LandingBlocked".Translate(1, plan.LabelShort), new { refusal.Reason, plan.LabelShort });
                    plan.Destroy();
                }
            var link = Link("LadderDown", top, label, out _);
            if (link == null) continue;
            c.Check(label + ": temporary bridge, no roof added", Grid.TerrainAt(hole) == Temporary && !Shift(hole, -1).Roofed(map), See(new[] { hole }));
            if (!wall) map.roofGrid.SetRoof(Shift(hole, -1), RoofDefOf.RoofConstructed);
            link.Destroy();
            foreach (var w in Ticks(30)) yield return w;
            c.Check(label + ": leaves the right tile", wall ? Grid.TerrainAt(hole) == ABDefOf.AB_WallTop : Rooftop(hole), See(new[] { hole }));
        }
        c.Check("replace: no temporary bridge left", NoFooting());
    }

    // An elevator from the top floor: every open stop below it counts. From the ground it always works.
    private IEnumerable<bool> OpenStop()
    {
        var at = At(9, -8, 2);
        var foot = GenAdj.OccupiedRect(at, Rot4.North, LinkDef("Elevator").Size).Cells.ToList();
        foreach (var x in foot) map.roofGrid.SetRoof(Shift(x, -1), RoofDefOf.RoofConstructed);
        var middle = foot.Select(x => Shift(x, -1)).ToList();
        if (Orbit)
        {
            var plan = GenConstruct.PlaceBlueprintForBuild(c.Def<TerrainDef>("HeavyBridge"), middle[0], map, Rot4.North, Faction.OfPlayer, null);
            var near = Link("Elevator", at, "elevator from the top", out _);
            if (near == null) yield break;
            c.Check("elevator from the top: a bridge planned at the open stop stays", plan.Spawned, See(middle));
            c.Check("elevator from the top: stops listed by level", near.Counterparts.Select(x => bands.LevelOf(x.Position)).SequenceEqual(new[] { -1, 0, 1 }),
                near.Counterparts.Select(x => bands.LevelOf(x.Position)));
            c.Check("elevator from the top: temporary bridge at the open stop", near.Counterparts.Count == 3
                && middle.All(x => Grid.TerrainAt(x) == Temporary && !Shift(x, -1).Roofed(map)), See(middle));
            near.Destroy();
            foreach (var w in Ticks(30)) yield return w;
            c.Check("elevator from the top: it goes", middle.All(x => Grid.TerrainAt(x) == Open), See(middle));
            c.Check("elevator from the top: the planned bridge outlives it", plan.Spawned);
            if (plan.Spawned) plan.Destroy();
            yield break;
        }
        var report = Can(LinkDef("Elevator"), at);
        c.Check("elevator from the top: refused for the open stop", !report.Accepted && report.Reason == "AB_LandingNoGround".Translate(1, 0), new { report.Reason });
        c.Check("elevator from the ground: accepted", Can(LinkDef("Elevator"), Shift(at, -2)).Accepted, new { Can(LinkDef("Elevator"), Shift(at, -2)).Reason });
        // Far from any support, nothing may put a roof on the ground floor.
        var lone = Build(LinkDef("Elevator"), at) as Building_ABStairs2;
        c.Check("elevator from the top: spawned anyway, it adds no roof", !lone.AnyLiveCounterpart && middle.All(x => !Shift(x, -1).Roofed(map)), See(middle));
        lone.Destroy();
        var ladder = Build(LinkDef("LadderDown"), at) as Building_ABStairs2;
        c.Check("ladder down over open air: no floating roof", middle.All(x => !Shift(x, -1).Roofed(map) || RoofCollapseUtility.WithinRangeOfRoofHolder(Shift(x, -1), map)), See(middle));
        ladder.Destroy();
        foreach (var x in middle) map.roofGrid.SetRoof(Shift(x, -1), RoofDefOf.RoofConstructed);
        c.Check("elevator from the top: accepted once that stop has a rooftop", Can(LinkDef("Elevator"), at).Accepted, new { Can(LinkDef("Elevator"), at).Reason });
    }

    private IEnumerable<bool> Elevator()
    {
        var at = At(-18, -15);
        Support(at, LinkDef("Elevator"));
        foreach (bool top in new[] { false, true })
        {
            var near = Link("Elevator", at, "elevator", out _);
            if (near == null) yield break;
            c.Check("elevator: a stop on every floor", near.Counterparts.Count == 3
                && near.Counterparts.Select(x => bands.LevelOf(x.Position)).SequenceEqual(new[] { -1, 1, 2 }), near.Counterparts.Select(x => bands.LevelOf(x.Position)));
            var stops = near.Counterparts.OrderBy(x => bands.BandOf(x.Position)).ToList();
            var upper = stops.Skip(1).SelectMany(x => x.OccupiedRect().Cells).ToList();
            c.Check("elevator: upper stops are rooftops over real roofs", upper.All(x => Rooftop(x) && BuiltRoof(Shift(x, -1))), See(upper));
            Place(Keeper, at + new IntVec3(-2, 0, 0));
            foreach (var w in Walk(stops.Last().Position, "elevator: rides to the top")) yield return w;
            foreach (var w in Walk(at + new IntVec3(-2, 0, 0), "elevator: rides back")) yield return w;
            (top ? stops.Last() : near).Destroy(DestroyMode.Deconstruct);
            foreach (var w in Ticks(90)) yield return w;
            c.Check("elevator: every stop goes", !near.Spawned && stops.All(x => !x.Spawned));
            c.Event("elevator-removed", See(upper));
            c.Check("elevator: the first upper floor keeps its rooftop", upper.Where(x => bands.LevelOf(x) == 1).All(x => Rooftop(x) && BuiltRoof(Shift(x, -1))), See(upper));
        }
    }

    // #362: a sealed upper room stays sealed when its stairs go.
    private IEnumerable<bool> Room()
    {
        foreach (bool lower in new[] { true, false })
        {
            string label = "sealed room, stairs removed from " + (lower ? "below" : "above");
            var at = At(lower ? -8 : 0, -15);
            var near = Link("StairsUp", at, label, out var far);
            if (near == null) yield break;
            var foot = far.OccupiedRect().Cells.ToList();
            var room = CellRect.CenteredOn(at, 3);
            foreach (int level in new[] { 0, 1 })
            {
                foreach (var x in room.Cells) map.roofGrid.SetRoof(Shift(x, level), RoofDefOf.RoofConstructed);
                foreach (var x in room.EdgeCells) Build(ThingDefOf.Wall, Shift(x, level));
            }
            var probe = far.Position + IntVec3.West * 2;
            bool Sealed() => !probe.GetRoom(map).ExposedToSpace && !probe.GetRoom(map).PsychologicallyOutdoors;
            c.Check(label + ": sealed before", Sealed());
            (lower ? near : far).Destroy(DestroyMode.Deconstruct);
            foreach (var w in Ticks(90)) yield return w;
            c.Check(label + ": still sealed", Sealed() && foot.All(Rooftop), See(foot));
        }
    }

    private IEnumerable<bool> Deck()
    {
        var at = At(18, -15);
        var decks = CellRect.CenteredOn(at, 2).Cells.SelectMany(x => new[] { x, Shift(x, 1) }).ToList();
        foreach (var x in decks) Grid.SetFoundation(x, TerrainDefOf.Substructure);
        bool Whole() => decks.All(x => Grid.FoundationAt(x) == TerrainDefOf.Substructure);
        foreach (bool lower in new[] { true, false })
        {
            foreach (var w in BuildByHand(LinkDef("StairsUp"), at, "on gravship decks")) yield return w;
            if (!Connected(at.GetEdifice(map) as Building_ABStairs2, "on gravship decks", out var far)) yield break;
            var near = far.Counterparts.Single();
            Place(Keeper, at + new IntVec3(-2, 0, 0));
            foreach (var w in Walk(far.Position + new IntVec3(-2, 0, 0), "on gravship decks: climbs")) yield return w;
            foreach (var w in Walk(at + new IntVec3(-2, 0, 0), "on gravship decks: comes back")) yield return w;
            (lower ? near : far).Destroy(DestroyMode.Deconstruct);
            foreach (var w in Ticks(60)) yield return w;
            c.Check("on gravship decks: both decks stay whole", Whole() && NoFooting(), See(decks.Where(x => x == at || x == Shift(at, 1))));
        }
    }

    // A colonist on the landing when the link goes.
    private IEnumerable<bool> Occupied()
    {
        var at = At(-4, 9);
        Support(at, LinkDef("LadderUp"));
        var near = Link("LadderUp", at, "occupied upper landing", out var far);
        if (near != null)
        {
            var upper = far.Position;
            Place(Keeper, upper);
            near.Destroy(DestroyMode.Deconstruct);
            foreach (var w in Ticks(60)) yield return w;
            c.Check("occupied upper landing: the rooftop stays under the colonist", Keeper.Position == upper && Rooftop(upper) && BuiltRoof(at), See(new[] { upper }));
            Place(Keeper, At(0, 9));
        }
        if (!Orbit) yield break;
        var hole = At(6, 9, -1);
        foreach (var x in CellRect.CenteredOn(hole, 2).Cells) Grid.SetTerrain(x, Open);
        var exit = hole + IntVec3.East;
        near = Link("LadderDown", Shift(hole, 1), "occupied landing in Space", out far);
        if (near == null) yield break;
        Place(Keeper, hole);
        near.Destroy(DestroyMode.Deconstruct);
        foreach (var w in Ticks(60)) yield return w;
        c.Check("occupied landing in Space: the footing waits for the colonist", Keeper.Position == hole
            && Grid.TerrainAt(hole) == Temporary, See(new[] { hole }));
        var wooden = GenConstruct.PlaceBlueprintForBuild(TerrainDefOf.Bridge, hole, map, Rot4.North, Faction.OfPlayer, null);
        var refusal = Can(LinkDef("LadderDown"), Shift(hole, 1));
        c.Check("occupied landing in Space: new stairs are refused over a planned wooden bridge", !refusal.Accepted
            && refusal.Reason == "AB_LandingBlocked".Translate(-1, wooden.LabelShort), new { refusal.Reason, wooden.LabelShort });
        wooden.Destroy();
        Grid.SetFoundation(exit, c.Def<TerrainDef>("HeavyBridge"));
        foreach (var w in Walk(exit, "occupied landing in Space: walks off")) yield return w;
        foreach (var w in Ticks(5)) yield return w;
        c.Check("occupied landing in Space: then it goes", Grid.TerrainAt(hole) == Open, See(new[] { hole }));
        Place(Keeper, At(0, 9));
    }

    // Links through surface Space with a ceiling over it leave the same tile whichever end goes first.
    private IEnumerable<bool> UnderCeiling()
    {
        int n = 0;
        foreach (string name in new[] { "LadderUp", "StairsUp" })
            foreach (bool roofed in new[] { false, true })
                foreach (bool lower in new[] { true, false })
                {
                    string label = $"{name} under a ceiling, {(roofed ? "roof" : "no roof")} below, {(lower ? "basement" : "surface")} end first";
                    var at = At(-20 + 5 * n++, -18, -1);
                    var foot = GenAdj.OccupiedRect(at, Rot4.North, LinkDef(name).Size).Cells.Select(x => Shift(x, 1)).ToList();
                    Support(at, LinkDef(name));
                    Support(Shift(at, 1), LinkDef(name));
                    foreach (var x in foot)
                    {
                        Grid.SetTerrain(x, Open);
                        map.roofGrid.SetRoof(x, RoofDefOf.RoofConstructed);
                    }
                    var near = Link(name, at, label, out var far);
                    if (near == null) continue;
                    c.Check(label + ": a rooftop over a real roof", foot.All(x => Rooftop(x) && x.Walkable(map) && Shift(x, -1).Roofed(map)), See(foot));
                    if (roofed) foreach (var x in foot) map.roofGrid.SetRoof(Shift(x, -1), RoofDefOf.RoofConstructed);
                    (lower ? near : far).Destroy(DestroyMode.Deconstruct);
                    bool Right() => foot.All(Rooftop);
                    c.Check(label + ": leaves what the basement holds up", !near.Spawned && !far.Spawned && Right(), See(foot));
                    foreach (var w in Ticks(60)) yield return w;
                    c.Check(label + ": it stays so", Right() && NoFooting(), See(foot));
                }

        // The rooftop stays under a colonist too.
        var hole = At(0, -14);
        Support(hole, LinkDef("LadderUp"));
        Grid.SetTerrain(hole, Open);
        map.roofGrid.SetRoof(hole, RoofDefOf.RoofConstructed);
        var low = Link("LadderUp", Shift(hole, -1), "a colonist under a ceiling", out var top);
        if (low != null)
        {
            Place(Keeper, hole);
            top.Destroy(DestroyMode.Deconstruct);
            foreach (var w in Ticks(30)) yield return w;
            c.Check("a colonist under a ceiling: the rooftop stays", Keeper.Position == hole && Rooftop(hole), See(new[] { hole }));
            foreach (var w in Walk(hole + IntVec3.East, "a colonist under a ceiling: walks off")) yield return w;
            foreach (var w in Ticks(5)) yield return w;
            c.Check("a colonist under a ceiling: and after they leave", Rooftop(hole), See(new[] { hole }));
        }

        // An elevator roofs its own surface stop.
        for (int first = 0; first < 4; first++)
        {
            string label = "elevator through Space, stop " + (first - 1) + " first";
            var at = At(-10 + 6 * first, -10);
            Support(at, LinkDef("Elevator"));
            var foot = GenAdj.OccupiedRect(at, Rot4.North, LinkDef("Elevator").Size).Cells.ToList();
            foreach (var x in foot) Grid.SetTerrain(x, Open);
            var lift = Link("Elevator", Shift(at, -1), label, out _);
            if (lift == null) continue;
            var stops = lift.Counterparts.Append(lift).OrderBy(x => bands.BandOf(x.Position)).ToList();
            c.Check(label + ": four stops, a rooftop on the surface", stops.Count == 4 && foot.All(x => Rooftop(x) && x.Roofed(map)), See(foot));
            stops[first].Destroy(DestroyMode.Deconstruct);
            c.Check(label + ": the surface keeps its rooftop", stops.All(x => !x.Spawned) && foot.All(Rooftop), See(foot));
            foreach (var w in Ticks(60)) yield return w;
            c.Check(label + ": it stays so", foot.All(Rooftop) && NoFooting(), See(foot));
        }
        Place(Keeper, At(0, 9));
    }

    // An upper end that stood alone, taken over by a link built below it.
    private IEnumerable<bool> Adopt(string kind, int west)
    {
        int n = 0;
        foreach (string tile in new[] { "an open tile", "a wall top", "a bridge" })
        {
            string label = kind + " up to a lone end on " + tile;
            var at = At(west + 6 * n++, -6);
            Support(at, LinkDef(kind + "Up"));
            var foot = GenAdj.OccupiedRect(at, Rot4.North, LinkDef(kind + "Up").Size).Cells.ToList();
            var ups = foot.Select(x => Shift(x, 1)).ToList();
            var bridge = c.Def<TerrainDef>("HeavyBridge");
            bool onBridge = tile == "a bridge";
            // The player's own building below keeps the upper end from connecting.
            var blocks = foot.Select(x => Build(tile == "a wall top" ? ThingDefOf.Wall : c.Def<ThingDef>("Fence"), x)).ToList();
            if (onBridge) foreach (var x in ups) Grid.SetFoundation(x, bridge);
            var far = Build(LinkDef(kind + "Down"), Shift(at, 1), Rot4.North) as Building_ABStairs2;
            foreach (var b in blocks) b.Destroy();
            foreach (var w in Ticks(60)) yield return w;
            var start = tile == "an open tile" ? Open : tile == "a wall top" ? ABDefOf.AB_WallTop : bridge;
            c.Check(label + ": it stands alone there", far?.Spawned == true && !far.AnyLiveCounterpart && ups.All(x => Grid.TerrainAt(x) == start), See(ups));
            var near = Build(LinkDef(kind + "Up"), at, Rot4.North) as Building_ABStairs2;
            c.Check(label + ": connects to it", near?.Counterparts.Contains(far) == true, new { inspect = near?.GetInspectString() });
            c.Check(label + ": the landing can be walked on", ups.All(x => x.Walkable(map) && BuiltRoof(Shift(x, -1))
                && (onBridge ? Grid.TerrainAt(x) == bridge && ABBands.IsRooftop(Grid.BaseTerrainAt(x)) : Rooftop(x))), See(ups));
            Place(Keeper, at + new IntVec3(-2, 0, 0));
            foreach (var w in Walk(far.Position, label + ": climbs")) yield return w;
            Place(Keeper, far.Position);
            foreach (var w in Walk(at + new IntVec3(-2, 0, 0), label + ": comes back")) yield return w;
            near.Destroy(DestroyMode.Deconstruct);
            foreach (var w in Ticks(90)) yield return w;
            c.Check(label + ": the roof and landing stay once it goes", !far.Spawned && ups.All(x => BuiltRoof(Shift(x, -1))
                && (onBridge ? Grid.TerrainAt(x) == bridge : Rooftop(x))), See(ups));
            foreach (var x in foot) map.roofGrid.SetRoof(x, null);
            foreach (var w in Ticks(60)) yield return w;
            c.Check(label + ": the tile opens with the roof", ups.All(x => onBridge ? Grid.TerrainAt(x) == bridge && Grid.BaseTerrainAt(x) == Open
                : Grid.TerrainAt(x) == Open), See(ups));
        }
        Place(Keeper, At(0, 9));
    }

    private static IntVec3 savedUp, savedDown;
    private static bool saved;

    private IEnumerable<bool> LeaveForSave()
    {
        savedUp = At(12, 9);
        Support(savedUp, LinkDef("LadderUp"));
        savedDown = At(18, 9);
        if (Orbit) Grid.SetTerrain(Shift(savedDown, -1), Open);
        var up = Build(LinkDef("LadderUp"), savedUp) as Building_ABStairs2;
        var down = Build(LinkDef("LadderDown"), savedDown) as Building_ABStairs2;
        saved = true;
        c.Check("links stand for the save", up.AnyLiveCounterpart && down.AnyLiveCounterpart, new { up = up.GetInspectString(), down = down.GetInspectString() });
        yield return false;
    }

    public override void AfterReload(Context ctx)
    {
        if (!saved) return;
        Bind(ctx);
        var above = Shift(savedUp, 1);
        var below = Shift(savedDown, -1);
        var up = savedUp.GetEdifice(map) as Building_ABStairs2;
        var down = savedDown.GetEdifice(map) as Building_ABStairs2;
        c.Check("after loading, links are connected", up?.AnyLiveCounterpart == true && down?.AnyLiveCounterpart == true);
        c.Check("after loading, landings are unchanged", Rooftop(above) && BuiltRoof(savedUp)
            && Grid.TerrainAt(below) == (Orbit ? Temporary : Ground), See(new[] { above, below }));
        up?.Destroy(DestroyMode.Deconstruct);
        down?.Destroy(DestroyMode.Deconstruct);
        for (int i = 0; i < 60; i++) Find.TickManager.DoSingleTick();
        c.Check("after loading, removal leaves what it should", Rooftop(above) && BuiltRoof(savedUp)
            && Grid.TerrainAt(below) == (Orbit ? Open : Ground) && NoFooting(), See(new[] { above, below }));
    }

    public override bool AdvanceNative(Context ctx)
    {
        if (Find.TickManager.CurTimeSpeed != TimeSpeed.Superfast) Find.TickManager.CurTimeSpeed = TimeSpeed.Superfast;
        run ??= All().GetEnumerator();
        if (run.MoveNext()) return false;
        finished = true;
        return true;
    }

    private IEnumerable<bool> All()
    {
        string only = c.Parameter("only", "");
        foreach (var (name, steps) in Cases())
        {
            if (only != "" && !only.Split('+').Contains(name.Replace(' ', '-'))) continue;
            c.Event("case", new { name, tick = c.Tick });
            using var step = steps.GetEnumerator();
            while (true)
            {
                bool more;
                // One broken case must not hide the rest.
                try { more = step.MoveNext(); }
                catch (Exception e)
                {
                    c.Check(name + ": no exception", false, new { e = e.ToString() });
                    more = false;
                }
                if (!more) break;
                yield return false;
            }
        }
    }

    public override void Assert(Context ctx) => ctx.Check("script finished", finished);
}

public class OrbitLinksOrbit : OrbitLinks
{
    public override string Id => "aasb.orbit-links.orbit";
    protected override bool Orbit => true;
}

public class OrbitLinksGround : OrbitLinks
{
    public override string Id => "aasb.orbit-links.ground";
    protected override bool Orbit => false;
}

// A three-deck ship with links on it. GenerateGravship, PlaceGravshipInMap and PostSwapMap are what takeoff and landing call.
public abstract class OrbitLinksShip : OrbitLinks
{
    protected override IEnumerable<(string name, IEnumerable<bool> steps)> Cases()
    {
        yield return ("ship", Ship());
    }

    private IEnumerable<bool> Ship()
    {
        var root = At(-12, 0);
        var hull = CellRect.CenteredOn(root, 6);
        foreach (var x in hull.Cells) Grid.SetFoundation(x, TerrainDefOf.Substructure);
        foreach (var x in CellRect.CenteredOn(root, 4).Cells)
        {
            map.roofGrid.SetRoof(x, RoofDefOf.RoofConstructed);
            Grid.SetFoundation(Shift(x, 1), TerrainDefOf.Substructure);
        }
        foreach (var x in CellRect.FromLimits(root + new IntVec3(1, 0, -4), root + new IntVec3(4, 0, -1)).Cells)
        {
            map.roofGrid.SetRoof(Shift(x, 1), RoofDefOf.RoofConstructed);
            Grid.SetFoundation(Shift(x, 2), TerrainDefOf.Substructure);
        }
        foreach (var x in CellRect.CenteredOn(root, 5).EdgeCells) Build(ThingDefOf.Wall, x);
        foreach (var x in CellRect.CenteredOn(root, 5).EdgeCells) map.roofGrid.SetRoof(x, RoofDefOf.RoofConstructed);
        var engine = (Building_GravEngine)Build(ThingDefOf.GravEngine, root);
        Build(ThingDefOf.PilotConsole, root + new IntVec3(0, 0, 3));
        foreach (var w in Ticks(5)) yield return w;
        c.Check("ship: every deck belongs to it", engine.ValidSubstructure.Contains(Shift(root, 1))
            && engine.ValidSubstructure.Contains(Shift(root + new IntVec3(2, 0, -3), 2)), new { count = engine.ValidSubstructure.Count });

        // Both ends aboard, one end beyond the hull above, and one below the ship.
        var pair = Link("StairsUp", root + new IntVec3(-3, 0, -3), "ship: both ends aboard", out var pairFar);
        var half = Link("LadderUp", root + new IntVec3(6, 0, 0), "ship: upper end off the ship", out var halfFar);
        var down = root + new IntVec3(3, 0, 3);
        if (Orbit) foreach (var x in CellRect.CenteredOn(Shift(down, -1), 2).Cells) Grid.SetTerrain(x, Open);
        var low = Link("LadderDown", down, "ship: lower end off the ship", out var lowFar);
        // A car on every deck. A ship has no deck below the ground, so the basement car stays behind.
        var lift = Link("Elevator", root + new IntVec3(2, 0, -3), "ship: elevator", out _);
        if (pair == null || half == null || low == null || lift == null) yield break;
        var halfAt = halfFar.Position;
        var lowAt = lowFar.Position;
        Place(Keeper, At(20, 17));
        yield return false;

        var ship = GravshipUtility.GenerateGravship(engine);
        yield return false;
        c.Check("ship: the pair leaves connected", !pair.Spawned && !pairFar.Spawned && pair.Counterparts.Contains(pairFar));
        c.Check("ship: ends left behind go", halfFar.Destroyed && lowFar.Destroyed);
        foreach (var w in Ticks(60)) yield return w;
        c.Check("ship: nothing is left where the ends stood", Grid.TerrainAt(halfAt) == Open
            && Grid.TerrainAt(lowAt) == (Orbit ? Open : Ground) && NoFooting(), See(new[] { halfAt, lowAt }));

        var to = At(12, 0);
        Current.Game.Gravship = ship;
        try
        {
            GravshipPlacementUtility.PlaceGravshipInMap(ship, to, map, out var landed);
            AccessTools.Method(typeof(GravshipPlacementUtility), "PostSwapMap").Invoke(null, new object[] { ship, landed });
        }
        finally { Current.Game.Gravship = null; }
        foreach (var w in Ticks(60)) yield return w;
        var stairs = map.listerThings.AllThings.OfType<Building_ABStairs2>().ToList();
        c.Event("landed", stairs.Select(x => new { x.def.defName, at = x.Position.ToString(), level = bands.LevelOf(x.Position), x.AnyLiveCounterpart,
            inspect = x.GetInspectString() }).ToArray());
        c.Check("ship: the pair lands connected", pair.Spawned && pairFar.Spawned && pair.Counterparts.Contains(pairFar)
            && Shift(pair.Position, 1) == pairFar.Position);
        Place(Keeper, pair.Position + new IntVec3(0, 0, -1));
        foreach (var w in Walk(pairFar.Position + new IntVec3(2, 0, 0), "ship: climbs after landing")) yield return w;
        foreach (var w in Walk(pair.Position + new IntVec3(0, 0, -1), "ship: comes back after landing")) yield return w;
        var cars = lift.Counterparts.Append(lift).OrderBy(x => bands.LevelOf(x.Position)).ToList();
        var links = new List<KeyValuePair<Building_Door, Building_Door>>();
        ABWormhole.CollectPairs(map, links);
        links.RemoveAll(x => !cars.Contains(x.Key));
        c.Check("ship: an elevator through three decks lands with its two links", cars.All(x => x.Spawned)
            && cars.Select(x => bands.LevelOf(x.Position)).SequenceEqual(new[] { 0, 1, 2 }) && links.Count == 2
            && links.All(x => Math.Abs(bands.BandOf(x.Key.Position) - bands.BandOf(x.Value.Position)) == 1),
            new { cars = cars.Select(x => x.Position.ToString()).ToArray(), links = links.Count });
        foreach (var w in Walk(cars[2].Position + new IntVec3(2, 0, 0), "ship: rides to the top deck after landing")) yield return w;
        foreach (var w in Walk(cars[0].Position + new IntVec3(0, 0, -1), "ship: rides back after landing")) yield return w;
        var cells = pair.OccupiedRect().Cells.Concat(pairFar.OccupiedRect().Cells).ToList();
        pair.Destroy(DestroyMode.Deconstruct);
        foreach (var w in Ticks(60)) yield return w;
        c.Check("ship: both decks stay whole when the stairs go", !pairFar.Spawned
            && cells.All(x => Grid.FoundationAt(x) == TerrainDefOf.Substructure), See(cells));
        foreach (var x in stairs) if (x.Spawned) x.Destroy();
        foreach (var w in Ticks(30)) yield return w;
        c.Check("ship: no temporary footing left", NoFooting());
    }

    public override void AfterReload(Context ctx) { }
}

public sealed class OrbitLinksShipOrbit : OrbitLinksShip
{
    public override string Id => "aasb.orbit-links.ship.orbit";
    protected override bool Orbit => true;
}

public sealed class OrbitLinksShipGround : OrbitLinksShip
{
    public override string Id => "aasb.orbit-links.ship.ground";
    protected override bool Orbit => false;
}

public abstract class OrbitLinksFilm : OrbitLinks
{
    private IEnumerable<bool> Shot(string name, IntVec3 centre)
    {
        ABBandView.SetBand(map, bands.BandOf(centre), false);
        for (int i = 0; i < 60; i++)
        {
            Find.CameraDriver.SetRootPosAndSize(centre.ToVector3Shifted(), 11f);
            Find.UIRoot.screenshotMode.Active = true;
            yield return false;
        }
        ScreenCapture.CaptureScreenshot(Path.Combine(c.Output, name + ".png"));
        for (int i = 0; i < 10; i++) yield return false;
        Find.UIRoot.screenshotMode.Active = false;
    }

    protected override IEnumerable<(string name, IEnumerable<bool> steps)> Cases()
    {
        yield return ("film", Film());
        yield return ("film fog", FilmFog());
        if (Orbit) yield return ("film bridge", FilmBridge());
    }

    // A ladder dug down beside a hidden cave that meets it only at a corner.
    private IEnumerable<bool> FilmFog()
    {
        Current.Game.CurrentMap = map;
        Place(Keeper, At(20, 17));
        var at = At(0, 0);
        var foot = Shift(at, -1);
        var cave = new CellRect(foot.x + 1, foot.z + 1, 7, 5);
        var hidden = CellRect.CenteredOn(foot, 21, 15);
        foreach (var k in hidden.Cells) if (!cave.Contains(k)) Plant(k, Rock);
        map.fogGrid.Refog(hidden);
        var link = Link("LadderDown", at, "film fog", out var far);
        if (link == null) yield break;
        foreach (var w in Ticks(30)) yield return w;
        c.Check("film fog: the cave stays hidden", cave.Cells.All(k => k.Fogged(map)),
            new { caveCells = cave.Area, revealed = cave.Cells.Count(k => !k.Fogged(map)) });
        foreach (var w in Shot("corner-cave", foot)) yield return w;
    }

    // Stairs down into Space, then with a heavy bridge beside the temporary one, then over it.
    private IEnumerable<bool> FilmBridge()
    {
        Current.Game.CurrentMap = map;
        var at = At(0, 0);
        foreach (var x in CellRect.CenteredOn(Shift(at, -1), 12, 8).Cells) Grid.SetTerrain(x, Open);
        var link = Link("GrandStairsDown", at, "film bridge", out var far);
        if (link == null) yield break;
        var lone = Link("StairsDown", At(5, 0), "film bridge", out _);
        var bridge = c.Def<TerrainDef>("HeavyBridge");
        Place(Keeper, far.Position);
        foreach (var w in Shot("bridge-1-temporary", far.Position)) yield return w;
        foreach (var x in far.OccupiedRect().ExpandedBy(2).Cells) if (!far.OccupiedRect().Contains(x) && x.x < far.Position.x) Grid.SetFoundation(x, bridge);
        foreach (var w in Shot("bridge-2-extended", far.Position)) yield return w;
        foreach (var x in far.OccupiedRect().Cells) Grid.SetFoundation(x, bridge);
        foreach (var w in Shot("bridge-3-replaced", far.Position)) yield return w;
        Place(Keeper, At(20, 17));
        link.Destroy();
        lone?.Destroy();
        foreach (var w in Ticks(30)) yield return w;
        foreach (var w in Shot("bridge-4-stairs-removed", Shift(at, -1))) yield return w;
    }

    private IEnumerable<bool> Film()
    {
        Current.Game.CurrentMap = map;
        Place(Keeper, At(20, 17));
        // Ladder, stairs, grand stairs and an elevator, each beside a wall that holds its roof.
        var up = new List<Building_ABStairs2>();
        int x = -9;
        foreach (string name in new[] { "LadderUp", "StairsUp", "GrandStairsUp", "Elevator" })
        {
            Support(At(x, 0), LinkDef(name));
            var link = Build(LinkDef(name), At(x, 0), Rot4.North) as Building_ABStairs2;
            if (link != null) up.Add(link);
            c.Event("film", new { name, connected = link?.AnyLiveCounterpart, inspect = link?.GetInspectString() });
            x += 6;
        }
        foreach (int level in new[] { 0, 1 })
            foreach (var w in Shot("up-" + level, At(0, 0, level))) yield return w;
        foreach (var link in up) if (link.Spawned) link.Destroy(DestroyMode.Deconstruct);
        foreach (var w in Ticks(90)) yield return w;
        foreach (int level in new[] { 0, 1 })
            foreach (var w in Shot("up-removed-" + level, At(0, 0, level))) yield return w;

        // Down: into rock, half rock and half open, into the open.
        var basement = CellRect.CenteredOn(At(0, -12, -1), 10, 5);
        foreach (var k in basement.Cells)
            if (Orbit && k.x > At(1, 0).x) Grid.SetTerrain(k, Open);
            else
            {
                Grid.SetTerrain(k, Rock.building.naturalTerrain);
                GenSpawn.Spawn(Rock, k, map);
            }
        var down = new List<Building_ABStairs2>();
        foreach (var (name, dx, rot) in new[] { ("StairsDown", -6, Rot4.North), ("StairsDown", 1, Rot4.East), ("LadderDown", 6, Rot4.North) })
        {
            var link = Build(LinkDef(name), At(dx, -12), rot) as Building_ABStairs2;
            if (link != null) down.Add(link);
            c.Event("film", new { name, dx, connected = link?.AnyLiveCounterpart, inspect = link?.GetInspectString() });
        }
        foreach (int level in new[] { 0, -1 })
            foreach (var w in Shot("down" + level, At(0, -12, level))) yield return w;
        foreach (var link in down) if (link.Spawned) link.Destroy(DestroyMode.Deconstruct);
        foreach (var w in Ticks(90)) yield return w;
        foreach (var w in Shot("down-removed-1", At(0, -12, -1))) yield return w;
    }

    public override void AfterReload(Context ctx) { }
}

public sealed class OrbitLinksFilmOrbit : OrbitLinksFilm
{
    public override string Id => "aasb.orbit-links.film.orbit";
    protected override bool Orbit => true;
}

public sealed class OrbitLinksFilmGround : OrbitLinksFilm
{
    public override string Id => "aasb.orbit-links.film.ground";
    protected override bool Orbit => false;
}

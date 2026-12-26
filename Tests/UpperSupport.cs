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

// Issues #360 and #363: what holds up an upper floor cell when the roof below it changes. Standalone rwtf adapter,
// needs Odyssey. Terrain, roofs and buildings are placed directly; pawns walk.
//
//   aasb.upper-support.orbit    A generated asteroid with a basement and two upper floors.
//   aasb.upper-support.ground   The same checks on a flat desert map.
//   aasb.upper-support.falls.*  Issues #189 and #56: floors, orders and pawns on a rooftop whose roof goes.
//   aasb.upper-support.film     --rendered only, in orbit: screenshots before and after the roofs go.
public abstract class UpperSupport : Rwtf.Scenario
{
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2", "ludeon.rimworld.odyssey" };
    public override string ProgressionMode => "native-frames-v1";
    protected abstract bool Orbit { get; }
    public override FixtureProvider Fixture => new SupportFixture(Orbit);

    protected Context c;
    protected Map map;
    protected ABBandMap bands;
    protected IntVec3 mid;
    private IEnumerator<bool> run;
    private bool finished;
    private static IntVec3 reloadCell;

    private static void Layout(IntVec3 size, ref object __result)
    {
        __result = Activator.CreateInstance(AccessTools.TypeByName("AsAboveSoBelow.ABBandPlan"),
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic,
            null, new object[] { size.x, size.z, 4, 1 }, null);
    }

    private sealed class SupportFixture : FixtureProvider
    {
        private readonly bool orbit;
        public SupportFixture(bool orbit) => this.orbit = orbit;

        public override FixtureContract Contract => new()
        {
            Id = "upper-support", Version = "1", Intent = "generated map with a basement and two floors above", HorizonTicks = 10000,
            Capabilities = new[] { "generated-map", "environment", "save-reload" },
            Interventions = new[] { "floor-count-forced", "storyteller-disabled", "random-diseases-disabled", "random-mental-states-disabled",
                "setup-pawn-world-retirement", "controlled-test-plots" },
            Invariants = new Dictionary<string, double> { { "bands", 4 } }
        };

        public override void Setup(Context c)
        {
            var h = new Harmony("aasb.tests.upper-support");
            h.Patch(AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABBandedGeneration"), "LayoutFor"),
                postfix: new HarmonyMethod(typeof(UpperSupport), nameof(Layout)));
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
                forceGenerateNewPawn: true, canGeneratePawnRelations: false));
            keeper.Name = new NameSingle("Keeper");
            GenSpawn.Spawn(keeper, pad, mine);
            foreach (var d in new[] { "Apparel_Vacsuit", "Apparel_VacsuitHelmet" })
                keeper.apparel.Wear((Apparel)ThingMaker.MakeThing(c.Def<ThingDef>(d)), false);
            keeper.drafter.Drafted = true;
            c.RemoveRejectedPawnRelations();
        }

        public override void Validate(Context c, string stage)
        {
            var b = ABBands.CompOf(c.Map);
            bool pass = b != null && b.bandCount == 4 && b.surfaceBand == 1 && c.Map.Biome.inVacuum == orbit;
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

    public override void Setup(Context ctx)
    {
        Bind(ctx);
        foreach (int level in new[] { 2, 1, 0, -1 })
            foreach (var low in CellRect.CenteredOn(mid, 46, 40).Cells)
            {
                var x = bands.Translate(low, bands.surfaceBand + level);
                // Roofs first: rock mined under a thick roof leaves a mountain top that stays.
                map.roofGrid.SetRoof(x, null);
                foreach (var t in x.GetThingList(map).ToList()) if (t.def.destroyable && t is not Pawn) t.Destroy();
                if (level > 0) map.terrainGrid.SetTerrain(x, Open);
                else if (level == 0) map.terrainGrid.SetTerrain(x, Orbit ? TerrainDefOf.OrbitalPlatform : TerrainDefOf.Sand);
            }
        foreach (var x in map.AllCells) map.fogGrid.Unfog(x);
        map.roofCollapseBuffer.Clear();
    }

    protected TerrainDef Open => Orbit ? TerrainDefOf.Space : ABDefOf.AB_OpenAir;
    protected TerrainGrid Grid => map.terrainGrid;
    protected IntVec3 At(int x, int z, int level = 0) => bands.Translate(mid + new IntVec3(x, 0, z), bands.surfaceBand + level);
    protected IntVec3 Below(IntVec3 x) => bands.Translate(x, bands.BandOf(x) - 1);
    protected void Roof(IntVec3 upper, bool on) => map.roofGrid.SetRoof(Below(upper), on ? RoofDefOf.RoofConstructed : null);
    protected Pawn Keeper => map.mapPawns.FreeColonistsSpawned.First(p => p.Name.ToStringShort == "Keeper");
    protected bool IsOpen(IntVec3 x) => Grid.TerrainAt(x) == Open && Grid.UnderTerrainAt(x) == null && Grid.FoundationAt(x) == null;
    protected object Layers(IntVec3 x) => new { cell = x.ToString(), top = Grid.TerrainAt(x).defName, under = Grid.UnderTerrainAt(x)?.defName,
        foundation = Grid.FoundationAt(x)?.defName, stored = Grid.BaseTerrainAt(x).defName, roofBelow = Below(x).GetRoof(map)?.defName };

    protected Thing Build(ThingDef def, IntVec3 x, Rot4 rot = default)
    {
        var t = ThingMaker.MakeThing(def, def.MadeFromStuff ? ThingDefOf.Steel : null);
        t.SetFactionDirect(Faction.OfPlayer);
        return GenSpawn.Spawn(t, x, map, rot);
    }

    protected IEnumerable<bool> Until(Func<bool> done, int frames = 2500)
    {
        for (int i = 0; i < frames && !done(); i++) yield return false;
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

    protected static void Walk(Pawn p, IntVec3 to) => p.jobs.StartJob(JobMaker.MakeJob(JobDefOf.Goto, to), JobCondition.InterruptForced);

    private int Refunds() => map.listerThings.ThingsOfDef(ThingDefOf.Cloth).Sum(t => t.stackCount);

    // Carpet on, or nothing on, one kind of foundation.
    private void Foundation(TerrainDef foundation, bool finish, int x, int z)
    {
        string label = foundation.defName + (finish ? " with carpet" : " bare");
        var carpet = c.Def<TerrainDef>("CarpetRed");
        TerrainDef top = finish ? carpet : foundation;
        int refunds = Refunds();
        bool Holds(IntVec3 a, bool roofed) => Grid.TerrainAt(a) == top && Grid.FoundationAt(a) == foundation
            && (roofed ? ABBands.IsRooftop(Grid.BaseTerrainAt(a)) : Grid.BaseTerrainAt(a) == Open);

        var first = At(x, z, 1);
        Grid.SetFoundation(first, foundation);
        if (finish) Grid.SetTerrain(first, carpet);
        c.Check(label + ": built over the opening", Holds(first, false), Layers(first));
        FilthMaker.TryMakeFilth(first, map, ThingDefOf.Filth_Dirt);
        int filth = first.GetThingList(map).Count(t => t is Filth);
        Roof(first, true);
        c.Check(label + ": a roof built below changes only the layer beneath", Holds(first, true), Layers(first));
        Roof(first, false);
        c.Check(label + ": stays when that roof goes", Holds(first, false), Layers(first));
        c.Check(label + ": dirt on it stays", filth > 0 && first.GetThingList(map).Count(t => t is Filth) == filth, new { filth });

        var second = At(x, z - 2, 1);
        Roof(second, true);
        Grid.SetFoundation(second, foundation);
        if (finish) Grid.SetTerrain(second, carpet);
        Roof(second, false);
        c.Check(label + ": built over a rooftop, stays when the roof goes", Holds(second, false), Layers(second));
        c.Check(label + ": nothing refunded", Refunds() == refunds, new { refunds, now = Refunds() });

        // Vanilla's own order: the finish goes first, then the foundation.
        Grid.Notify_FoundationDestroyed(first);
        c.Check(label + ": removed over nothing, leaves the opening", IsOpen(first), Layers(first));
        Grid.Notify_FoundationDestroyed(second);
        c.Check(label + ": removed over a roof that has gone, leaves the opening", IsOpen(second), Layers(second));

        var third = At(x, z - 4, 1);
        Grid.SetFoundation(third, foundation);
        if (finish) Grid.SetTerrain(third, carpet);
        Roof(third, true);
        Grid.Notify_FoundationDestroyed(third);
        c.Check(label + ": removed over a roof, shows the rooftop", Grid.TerrainAt(third) == ABDefOf.AB_RoofSurface && Grid.FoundationAt(third) == null, Layers(third));
        Roof(third, false);
        c.Check(label + ": and that rooftop goes with its roof", IsOpen(third), Layers(third));
    }

    protected virtual IEnumerable<bool> Script()
    {
        var kinds = new[] { c.Def<TerrainDef>("Bridge"), c.Def<TerrainDef>("HeavyBridge"), TerrainDefOf.Substructure };
        for (int i = 0; i < kinds.Length; i++)
        {
            Foundation(kinds[i], true, -20 + 4 * i, 16);
            Foundation(kinds[i], false, -18 + 4 * i, 16);
        }

        // Vanilla asks the hidden layer whether a foundation still holds up a building.
        var stool = At(-6, 16, 1);
        Grid.SetFoundation(stool, kinds[1]);
        Build(c.Def<ThingDef>("Stool"), stool);
        c.Check("a bridge under a stool over nothing can't be removed", WorkGiver_ConstructRemoveFoundation.AnyBuildingBlockingFoundationRemoval(stool, map), Layers(stool));
        Roof(stool, true);
        c.Check("over a roof it can", !WorkGiver_ConstructRemoveFoundation.AnyBuildingBlockingFoundationRemoval(stool, map), Layers(stool));
        var blocker = AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABRoofRemoval"), "Blocker");
        c.Check("a roof under a bridge can be removed", blocker.Invoke(null, new object[] { map, Below(stool) }) == null);
        Roof(stool, false);
        c.Check("and the building doesn't hold the layer back", WorkGiver_ConstructRemoveFoundation.AnyBuildingBlockingFoundationRemoval(stool, map), Layers(stool));

        // A pawn, a conduit and a wall on plain rooftops.
        var strip = Enumerable.Range(0, 7).Select(i => At(-20 + i, 6, 1)).ToList();
        foreach (var x in strip) Roof(x, true);
        var keeper = Keeper;
        var deck1 = strip[0] + IntVec3.West;
        Roof(deck1, true);
        Grid.SetFoundation(deck1, kinds[2]);
        Place(keeper, deck1);
        Roof(deck1, false);
        Grid.RemoveFoundation(deck1, false);
        c.Check("a foundation removed under a pawn leaves the opening", IsOpen(deck1), Layers(deck1));
        c.Check("the pawn falls to the floor below", keeper.Spawned && keeper.Position == Below(deck1), new { at = keeper.Position.ToString() });
        keeper.health.RemoveAllHediffs();
        Place(keeper, strip[0]);
        c.Check("a player's roof removal is still refused under a pawn", blocker.Invoke(null, new object[] { map, Below(strip[0]) }) != null);
        Roof(strip[0], false);
        c.Check("a rooftop opens under a pawn, which falls", keeper.Position == Below(strip[0]) && IsOpen(strip[0]), Layers(strip[0]));
        keeper.health.RemoveAllHediffs();
        c.Check("its neighbours stay", strip.Skip(1).All(x => ABBands.IsRooftop(Grid.TerrainAt(x))));

        foreach (var (def, x) in new[] { (ThingDefOf.PowerConduit, At(-10, 6, 1)), (ThingDefOf.Wall, At(-7, 6, 1)) })
        {
            Roof(x, true);
            var thing = Build(def, x);
            Roof(x, false);
            foreach (var w in Ticks(60)) yield return w;
            c.Check("the rooftop stays under a " + def.defName, ABBands.IsRooftop(Grid.TerrainAt(x)), Layers(x));
            thing.Destroy(DestroyMode.Deconstruct);
            foreach (var w in Ticks(60)) yield return w;
            c.Check("the cell opens once the " + def.defName + " is gone", IsOpen(x), Layers(x));
        }
        var rebuilt = At(-4, 6, 1);
        Roof(rebuilt, true);
        var kept = Build(ThingDefOf.PowerConduit, rebuilt);
        Roof(rebuilt, false);
        Roof(rebuilt, true);
        kept.Destroy();
        foreach (var w in Ticks(60)) yield return w;
        c.Check("a rooftop whose roof was built again stays", ABBands.IsRooftop(Grid.TerrainAt(rebuilt)), Layers(rebuilt));

        // Stairs: the roof goes first, then either end.
        foreach (bool lower in new[] { true, false })
        {
            var corner = At(lower ? -20 : -12, -3);
            var area = CellRect.CenteredOn(corner, 2);
            foreach (var x in area.Cells) map.roofGrid.SetRoof(x, RoofDefOf.RoofConstructed);
            var stairs = (Building_ABStairs2)Build(c.Def<ThingDef>("AB2_StairsUp"), corner, Rot4.North);
            var far = stairs.Counterparts.FirstOrDefault();
            c.Check("stairs connect", far != null && far.Spawned);
            if (far == null) continue;
            var foot = far.OccupiedRect().Cells.ToList();
            foreach (var x in area.Cells) map.roofGrid.SetRoof(x, null);
            foreach (var w in Ticks(60)) yield return w;
            c.Check("the landing stays while the stairs stand", far.Spawned && foot.All(x => ABBands.IsRooftop(Grid.TerrainAt(x))), Layers(foot[0]));
            (lower ? stairs : far).Destroy(DestroyMode.Deconstruct);
            foreach (var w in Ticks(60)) yield return w;
            var left = area.Cells.Select(x => bands.Translate(x, bands.surfaceBand + 1)).Where(x => !IsOpen(x)).ToList();
            c.Check("no floating cells after removing the " + (lower ? "lower" : "upper") + " end", !stairs.Spawned && !far.Spawned && left.Count == 0,
                new { left = left.Select(x => x + " " + Grid.TerrainAt(x).defName).ToArray() });
        }

        // An upper room with its own ceiling keeps its floor (#371).
        var room = CellRect.CenteredOn(At(8, 8, 1), 3);
        foreach (var x in room.Cells) Roof(x, true);
        foreach (var x in room.EdgeCells) Build(ThingDefOf.Wall, x);
        foreach (var x in room.Cells) map.roofGrid.SetRoof(x, RoofDefOf.RoofConstructed);
        var inside = Build(ThingDefOf.PowerConduit, room.CenterCell);
        var deck = room.CenterCell + IntVec3.East;
        Grid.SetFoundation(deck, kinds[1]);
        foreach (var x in room.Cells) Roof(x, false);
        inside.Destroy();
        Grid.RemoveFoundation(deck, false);
        foreach (var w in Ticks(90)) yield return w;
        c.Check("a room with its own ceiling keeps its floor", room.Cells.All(x => ABBands.IsRooftop(Grid.TerrainAt(x))),
            new { terrain = room.Cells.GroupBy(x => Grid.TerrainAt(x).defName).Select(g => g.Key + " " + g.Count()).ToArray() });

        // A wall top with nowhere to step off to waits, through the save too.
        reloadCell = At(20, -12, 1);
        Build(ThingDefOf.Wall, Below(reloadCell));
        Roof(reloadCell, true);
        Place(keeper, reloadCell);
        Roof(reloadCell, false);
        foreach (var w in Ticks(60)) yield return w;
        c.Check("a lone rooftop over a wall stays under the pawn before the save", keeper.Position == reloadCell && ABBands.IsRooftop(Grid.TerrainAt(reloadCell)), Layers(reloadCell));
    }

    public override bool AdvanceNative(Context ctx)
    {
        run ??= Script().GetEnumerator();
        if (run.MoveNext()) return false;
        finished = true;
        return true;
    }

    public override void Assert(Context ctx) => ctx.Check("script finished", finished);

    public override void AfterReload(Context ctx)
    {
        Bind(ctx);
        var keeper = Keeper;
        c.Check("after loading, the cell is still under the pawn", keeper.Position == reloadCell && ABBands.IsRooftop(Grid.TerrainAt(reloadCell)), Layers(reloadCell));
        var to = reloadCell + IntVec3.West;
        Roof(to, true);
        for (int i = 0; i < 60; i++) Find.TickManager.DoSingleTick();
        c.Check("after loading, the pawn is moved off once there is a rooftop beside it",
            keeper.Position == to && Grid.TerrainAt(reloadCell) == ABDefOf.AB_WallTop,
            new { at = keeper.Position.ToString(), layers = Layers(reloadCell) });
    }
}

public abstract class UpperSupportFalls : UpperSupport
{
    private static readonly List<(float amount, BodyPartHeight height, DamageDef def)> Hits = new();
    private static readonly Harmony Tap = new("aasb.tests.upper-support-falls");
    private static TerrainDef[] saved;

    private static void Record(Thing __instance, DamageInfo dinfo)
    {
        if (__instance is Pawn) Hits.Add((dinfo.Amount, dinfo.Height, dinfo.Def));
    }

    public override void Setup(Context ctx)
    {
        base.Setup(ctx);
        Tap.Patch(AccessTools.Method(typeof(Thing), nameof(Thing.TakeDamage)), prefix: new HarmonyMethod(typeof(UpperSupportFalls), nameof(Record)));
    }

    public override void Teardown(Context ctx)
    {
        Tap.UnpatchAll(Tap.Id);
        base.Teardown(ctx);
    }

    private int Count(ThingDef def) => map.listerThings.ThingsOfDef(def).Sum(t => t.stackCount);
    private int Wood() => Count(ThingDefOf.WoodLog);
    private void Collapse(IntVec3 upper) => RoofCollapserImmediate.DropRoofInCells(Below(upper), map);
    private bool Bare(IntVec3 x) => Grid.TerrainAt(x) == ABDefOf.AB_WallTop && Grid.UnderTerrainAt(x) == null && !x.Walkable(map);
    private object Now(Pawn p, IntVec3 x) => new { pawn = p.Position.ToString(), p.Downed, p.Dead, hits = Hits.Select(h => h.ToString()).ToArray(), cell = Layers(x) };
    private bool Hurt(int floors) => Hits.Count == floors && Hits.All(h => h.amount >= 15f && h.amount <= 30f && h.height == BodyPartHeight.Bottom && h.def == DamageDefOf.Crush);

    private void Heal(Pawn p)
    {
        p.health.RemoveAllHediffs();
        Hits.Clear();
    }

    // A planked rooftop with a second rooftop west of it.
    private IntVec3 Plank(int x, int z, string holder = null, int level = 1)
    {
        var up = At(x, z, level);
        if (holder != null) Build(c.Def<ThingDef>(holder), Below(up));
        Roof(up, true);
        Roof(up + IntVec3.West, true);
        Grid.SetTerrain(up, TerrainDefOf.WoodPlankFloor);
        return up;
    }

    private void Floors()
    {
        int n = 0;
        foreach (var holder in new[] { "Wall", "Column", "Door", "Granite" })
        {
            var up = Plank(-20 + 4 * n++, 16, holder);
            int wood = Wood();
            Roof(up, false);
            int back = Wood() - wood;
            c.Check("over a " + holder + ": the floor goes with the roof", Bare(up), Layers(up));
            c.Check("over a " + holder + ": it is refunded once", back > 0 && back <= TerrainDefOf.WoodPlankFloor.CostList[0].count, new { back });
            c.Check("over a " + holder + ": the refund can be hauled", map.listerThings.ThingsOfDef(ThingDefOf.WoodLog).All(t => t.Position != up
                || map.reachability.CanReach(up + IntVec3.West, t, PathEndMode.ClosestTouch, TraverseParms.For(TraverseMode.PassDoors))), Layers(up));
            if (holder != "Granite") continue;
            wood = Wood();
            SmoothableWallUtility.SmoothWall(Below(up).GetEdifice(map), Keeper);
            c.Check("smoothing the rock after that changes nothing", Bare(up) && Wood() == wood, Layers(up));
        }
        var kept = Plank(-4, 16, "Granite");
        SmoothableWallUtility.SmoothWall(Below(kept).GetEdifice(map), Keeper);
        c.Check("smoothing under a roof keeps the floor", Grid.TerrainAt(kept) == TerrainDefOf.WoodPlankFloor, Layers(kept));

        foreach (var holder in new[] { null, "Wall" })
        {
            var up = Plank(holder == null ? 0 : 4, 16, holder);
            int wood = Wood();
            Collapse(up);
            c.Check("a collapse over " + (holder ?? "nothing") + " takes the floor without a refund",
                (holder == null ? IsOpen(up) : Bare(up)) && Wood() == wood, new { refund = Wood() - wood, cell = Layers(up) });
        }
        var open = Plank(8, 16);
        int before = Wood();
        Roof(open, false);
        c.Check("a roof removed over nothing refunds the floor", IsOpen(open) && Wood() > before, Layers(open));
    }

    private void Orders()
    {
        var orders = new (BuildableDef what, bool stocked, bool wall)[]
        {
            (TerrainDefOf.WoodPlankFloor, false, true), (ThingDefOf.Wall, false, true),
            (TerrainDefOf.WoodPlankFloor, true, true), (ThingDefOf.Wall, true, true), (ThingDefOf.Wall, true, false),
        };
        for (int i = 0; i < orders.Length; i++)
        {
            var (what, stocked, wall) = orders[i];
            var up = At(-20 + 4 * i, 11, 1);
            if (wall) Build(ThingDefOf.Wall, Below(up));
            Roof(up, true);
            var material = what == ThingDefOf.Wall ? ThingDefOf.Steel : ThingDefOf.WoodLog;
            string label = (stocked ? "a stocked " : "a planned ") + what.label + (wall ? "" : " over nothing");
            Thing order = GenConstruct.PlaceBlueprintForBuild(what, up, map, Rot4.North, Faction.OfPlayer, what == ThingDefOf.Wall ? ThingDefOf.Steel : null);
            int before = Count(material);
            if (stocked)
            {
                ((Blueprint)order).TryReplaceWithSolidThing(Keeper, out order, out _);
                var delivered = ThingMaker.MakeThing(material);
                delivered.stackCount = 3;
                ((Frame)order).resourceContainer.TryAdd(delivered);
            }
            c.Check(label + " stands on the rooftop", order.Spawned && order.Position == up && (order is Frame) == stocked, Layers(up));
            Roof(up, false);
            c.Check(label + " is cancelled with the roof", order.Destroyed && (wall ? Bare(up) : IsOpen(up)) && Count(material) - before == (stocked ? 3 : 0),
                new { returned = Count(material) - before, cell = Layers(up) });
        }
    }

    // A tornado takes the middle of a roof held up at one end. Vanilla then removes the far end.
    private void Tornado()
    {
        Build(ThingDefOf.Wall, At(-20, -10));
        for (int x = -20; x <= -6; x++) Roof(At(x, -10, 1), true);
        var struck = At(-14, -10, 1);
        var cutOff = At(-7, -10, 1);
        foreach (var x in new[] { struck, cutOff }) Grid.SetTerrain(x, TerrainDefOf.WoodPlankFloor);
        int wood = Wood();
        var tornado = GenSpawn.Spawn(c.Def<ThingDef>("Tornado"), Below(struck), map);
        AccessTools.Method(typeof(Tornado), "DestroyRoofs").Invoke(tornado, null);
        tornado.Destroy();
        c.Check("a tornado takes the floors it hits and cuts off without a refund", IsOpen(struck) && IsOpen(cutOff) && Wood() == wood,
            new { refund = Wood() - wood, struck = Layers(struck), cutOff = Layers(cutOff) });
    }

    protected override IEnumerable<bool> Script()
    {
        Floors();
        Orders();
        Tornado();
        var keeper = Keeper;
        var home = keeper.Position;

        var wall = Plank(-20, 6, "Wall");
        Place(keeper, wall);
        Heal(keeper);
        Collapse(wall);
        c.Check("over a wall: the floor goes and the pawn is moved beside it unhurt",
            Bare(wall) && keeper.Position == wall + IntVec3.West && Hits.Count == 0, Now(keeper, wall));
        foreach (var w in Ticks(30)) yield return w;

        var corner = At(12, -16, 1);
        Build(ThingDefOf.Wall, Below(corner));
        Roof(corner, true);
        Roof(corner + IntVec3.NorthWest, true);
        Place(keeper, corner);
        Heal(keeper);
        Collapse(corner);
        c.Check("a diagonal neighbour will do", Bare(corner) && keeper.Position == corner + IntVec3.NorthWest && Hits.Count == 0, Now(keeper, corner));
        Roof(corner + IntVec3.NorthWest, false); // the lone wall further on needs room

        // A colonist takes out the middle of a roof held up at one end. Vanilla removes the far end too.
        Build(ThingDefOf.Wall, At(-4, -18));
        for (int x = -4; x <= 0; x++) Roof(At(x, -18, 1), true);
        var cutOff = At(0, -18, 1);
        Place(keeper, cutOff);
        Heal(keeper);
        var worker = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer,
            forceGenerateNewPawn: true, canGeneratePawnRelations: false));
        GenSpawn.Spawn(worker, At(-2, -17), map);
        var driver = JobMaker.MakeJob(JobDefOf.RemoveRoof, At(-2, -18), At(-2, -18)).MakeDriver(worker);
        AccessTools.Method(typeof(JobDriver_RemoveRoof), "DoEffect").Invoke(driver, null);
        c.Check("a pawn above a roof section cut off by hand steps aside unhurt", IsOpen(cutOff) && keeper.Position.Walkable(map)
            && bands.BandOf(keeper.Position) == bands.BandOf(cutOff) && Hits.Count == 0, Now(keeper, cutOff));
        worker.Destroy();

        // Its neighbours go in the same collapse.
        var patch = CellRect.CenteredOn(At(-14, -14, 1), 1);
        foreach (var x in patch.ExpandedBy(1).Cells) Roof(x, true);
        foreach (var x in patch.Cells)
        {
            Build(ThingDefOf.Wall, Below(x));
            Grid.SetTerrain(x, TerrainDefOf.WoodPlankFloor);
        }
        Place(keeper, patch.CenterCell);
        Heal(keeper);
        RoofCollapserImmediate.DropRoofInCells(patch.Cells.Select(Below).ToList(), map);
        c.Check("in a bigger collapse the pawn gets clear of all of it", patch.Cells.All(Bare) && keeper.Position.Walkable(map)
            && bands.BandOf(keeper.Position) == bands.BandOf(patch.CenterCell) && Hits.Count == 0, Now(keeper, patch.CenterCell));

        foreach (bool downed in new[] { false, true })
        {
            var up = Plank(downed ? -12 : -16, 6);
            Place(keeper, up);
            Heal(keeper);
            if (downed) keeper.health.AddHediff(HediffDefOf.Anesthetic);
            Collapse(up);
            c.Check("over nothing: a " + (downed ? "downed" : "standing") + " pawn falls one floor and is hurt",
                IsOpen(up) && keeper.Position == Below(up) && Hurt(1) && keeper.Downed | !downed, Now(keeper, up));
            foreach (var w in Ticks(30)) yield return w;
            c.Check("and stays there", keeper.Spawned && bands.BandOf(keeper.Position) == bands.surfaceBand, Now(keeper, up));
        }

        var high = Plank(-8, 6, level: 2);
        Place(keeper, high);
        Heal(keeper);
        Collapse(high);
        c.Check("two floors: the pawn falls past the opening and is hit twice", keeper.Position == At(-8, 6) && Hurt(2), Now(keeper, high));

        var above = Plank(-1, 6);
        var machine = Build(c.Def<ThingDef>("NutrientPasteDispenser"), Below(above));
        var foot = machine.OccupiedRect();
        Place(keeper, above);
        Heal(keeper);
        keeper.drafter.Drafted = false; // free to start a job the moment it lands
        c.Check("the machine blocks its cells", !Below(above).Walkable(map));
        Collapse(above);
        c.Check("onto a machine: the pawn ends up beside it", keeper.Position.Walkable(map) && !foot.Contains(keeper.Position)
            && foot.ExpandedBy(3).Contains(keeper.Position) && Hurt(1), Now(keeper, above));
        keeper.drafter.Drafted = true;

        var dark = Plank(7, 6);
        map.fogGrid.Refog(CellRect.SingleCell(Below(dark)));
        Place(keeper, dark);
        Heal(keeper);
        c.Check("the landing is unexplored", Below(dark).Fogged(map));
        Collapse(dark);
        c.Check("an unexplored landing is revealed", keeper.Position == Below(dark) && !Below(dark).Fogged(map), Now(keeper, dark));

        // Bridges: destroyed, and taken up by the pawn standing on one.
        var heavy = c.Def<TerrainDef>("HeavyBridge");
        var bridge = At(11, 6, 1);
        Grid.SetFoundation(bridge, heavy);
        Place(keeper, bridge);
        Heal(keeper);
        Grid.Notify_FoundationDestroyed(bridge);
        c.Check("a destroyed bridge drops the pawn", IsOpen(bridge) && keeper.Position == Below(bridge) && Hurt(1), Now(keeper, bridge));

        var own = At(15, 6, 1);
        Grid.SetFoundation(own, heavy);
        Roof(own + IntVec3.West, true);
        Place(keeper, own);
        Heal(keeper);
        keeper.drafter.Drafted = false;
        map.designationManager.AddDesignation(new Designation(own, DesignationDefOf.RemoveFoundation));
        keeper.jobs.StartJob(JobMaker.MakeJob(JobDefOf.RemoveFoundation, own), JobCondition.InterruptForced);
        foreach (var w in Until(() => Grid.FoundationAt(own) == null)) yield return w;
        c.Check("a pawn taking up the bridge under it steps aside unhurt", IsOpen(own) && keeper.Position == own + IntVec3.West && Hits.Count == 0,
            Now(keeper, own));
        keeper.drafter.Drafted = true;

        // The same with no neighbour left to step to.
        var last = At(20, 6, 1);
        Grid.SetFoundation(last, heavy);
        Place(keeper, last);
        Heal(keeper);
        keeper.drafter.Drafted = false;
        map.designationManager.AddDesignation(new Designation(last, DesignationDefOf.RemoveFoundation));
        keeper.jobs.StartJob(JobMaker.MakeJob(JobDefOf.RemoveFoundation, last), JobCondition.InterruptForced);
        foreach (var w in Until(() => Grid.FoundationAt(last) == null)) yield return w;
        c.Check("one taking up the last bridge under it isn't dropped", IsOpen(last) && bands.BandOf(keeper.Position) == bands.BandOf(last)
            && keeper.Position.Walkable(map) && Hits.Count == 0, Now(keeper, last));
        keeper.drafter.Drafted = true;

        // The only way off a wall top is a cell an enemy stands on.
        var ledge = Plank(-20, -4, "Wall");
        var enemy = PawnGenerator.GeneratePawn(new PawnGenerationRequest(c.Def<PawnKindDef>("Warg"), null, forceGenerateNewPawn: true));
        GenSpawn.Spawn(enemy, ledge + IntVec3.West, map);
        enemy.mindState.mentalStateHandler.TryStartMentalState(MentalStateDefOf.ManhunterPermanent, forced: true);
        enemy.mindState.anyCloseHostilesRecently = true; // vanilla lets pawns pass one that has noticed nobody
        Place(keeper, ledge);
        Heal(keeper);
        c.Check("the enemy is in the way", PawnUtility.AnyPawnBlockingPathAt(enemy.Position, keeper));
        Collapse(ledge);
        c.Check("a pawn is never left on a wall top", Bare(ledge) && keeper.Position == ledge + IntVec3.West && Hits.Count == 0, Now(keeper, ledge));
        Place(keeper, home);
        enemy.Destroy();

        // Onto a wall with nothing to stand on near it.
        var post = At(8, -9, 2);
        Build(ThingDefOf.Wall, At(8, -9));
        Roof(post, true);
        Place(keeper, post);
        Heal(keeper);
        c.Check("a lone wall top is below", Bare(Below(post)) && !GenRadial.RadialCellsAround(Below(post), 10f, true).Any(x => x.InBounds(map) && x.Walkable(map)));
        Collapse(post);
        c.Check("a pawn falling onto it ends up on the nearest free tile of that floor", keeper.Position.Walkable(map)
            && bands.BandOf(keeper.Position) == bands.BandOf(post) - 1 && Hurt(1), Now(keeper, post));

        var hole = At(-20, 0, 1);
        Place(keeper, hole);
        Heal(keeper);
        Walk(keeper, At(-18, 0, 0));
        c.Check("a pawn that is over an opening for another reason falls when it walks", keeper.Position == Below(hole) && Hurt(1), Now(keeper, hole));

        if (Orbit)
        {
            var edge = At(-14, 0, 1);
            foreach (int level in new[] { 0, -1 }) Grid.SetTerrain(At(-14, 0, level), TerrainDefOf.Space);
            Roof(edge, true);
            Roof(edge + IntVec3.West, true);
            Place(keeper, edge);
            Heal(keeper);
            Collapse(edge);
            c.Check("with Space all the way down the pawn steps aside", IsOpen(edge) && keeper.Position == edge + IntVec3.West && Hits.Count == 0, Now(keeper, edge));

            var lone = At(8, 0, 1);
            foreach (int level in new[] { 0, -1 }) Grid.SetTerrain(At(8, 0, level), TerrainDefOf.Space);
            Roof(lone, true);
            Roof(At(6, 0, 1), true);
            Place(keeper, lone);
            Heal(keeper);
            Collapse(lone);
            c.Check("across a gap if it has to", IsOpen(lone) && keeper.Position == At(6, 0, 1) && Hits.Count == 0, Now(keeper, lone));
        }

        // A conduit isn't an edifice, but it keeps its floor over a wall too.
        var wired = Plank(-10, 0, "Wall");
        var wire = Build(ThingDefOf.PowerConduit, wired);
        Collapse(wired);
        c.Check("a conduit keeps the floor over a wall", Grid.TerrainAt(wired) == TerrainDefOf.WoodPlankFloor && wire.Spawned, Layers(wired));
        wire.Destroy();
        foreach (var w in Ticks(60)) yield return w;
        c.Check("which goes once the conduit is gone", Bare(wired), Layers(wired));
        // Something for the wall lamp to hang on, so that only the wall top is in its way.
        Roof(wired + IntVec3.North, true);
        Build(ThingDefOf.Wall, wired + IntVec3.North);
        foreach (var def in new BuildableDef[] { ThingDefOf.Wall, TerrainDefOf.WoodPlankFloor, c.Def<ThingDef>("WallLamp") })
        {
            var answer = GenConstruct.CanPlaceBlueprintAt_NewTemp(def, wired, Rot4.North, map, stuffDef: def == ThingDefOf.Wall ? ThingDefOf.Steel : null);
            c.Check("a wall top refuses a " + def.label + " and says why", !answer.Accepted && answer.Reason == "AB_WallTopNeedsRoof".Translate(), new { answer.Reason });
        }

        var shared = Plank(-6, 0);
        var conduit = Build(ThingDefOf.PowerConduit, shared);
        Place(keeper, shared);
        Heal(keeper);
        Collapse(shared);
        c.Check("a cell with a building still waits for it", !IsOpen(shared) && keeper.Position == shared, Now(keeper, shared));
        conduit.Destroy();
        foreach (var w in Ticks(60)) yield return w;
        c.Check("and opens under the pawn once the building is gone", IsOpen(shared) && bands.BandOf(keeper.Position) == bands.surfaceBand && Hurt(1), Now(keeper, shared));

        Heal(keeper);
        Place(keeper, home);
        saved = map.AllCells.Select(x => Grid.TerrainAt(x)).ToArray();
    }

    public override void AfterReload(Context ctx)
    {
        Tap.UnpatchAll(Tap.Id);
        Bind(ctx);
        var changed = map.AllCells.Where((x, i) => Grid.TerrainAt(x) != saved[i]).ToList();
        c.Check("after loading, no tile has changed", changed.Count == 0, new { changed.Count, first = changed.Take(6).Select(Layers).ToArray() });
    }
}

public sealed class UpperSupportFallsOrbit : UpperSupportFalls
{
    public override string Id => "aasb.upper-support.falls.orbit";
    protected override bool Orbit => true;
}

public sealed class UpperSupportFallsGround : UpperSupportFalls
{
    public override string Id => "aasb.upper-support.falls.ground";
    protected override bool Orbit => false;
}

public sealed class UpperSupportOrbit : UpperSupport
{
    public override string Id => "aasb.upper-support.orbit";
    protected override bool Orbit => true;
}

public sealed class UpperSupportGround : UpperSupport
{
    public override string Id => "aasb.upper-support.ground";
    protected override bool Orbit => false;
}

public sealed class UpperSupportFilm : UpperSupport
{
    public override string Id => "aasb.upper-support.film";
    protected override bool Orbit => true;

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

    protected override IEnumerable<bool> Script()
    {
        Current.Game.CurrentMap = map;
        var centre = At(0, 0, 1);
        var bridge = CellRect.CenteredOn(At(-7, 0, 1), 3);
        foreach (var x in bridge.Cells)
        {
            Grid.SetFoundation(x, c.Def<TerrainDef>("HeavyBridge"));
            Grid.SetTerrain(x, c.Def<TerrainDef>("CarpetRed"));
            Roof(x, true);
        }
        var shelf = new CellRect(At(1, 0, 1).x, At(1, 0, 1).z - 2, 9, 5);
        foreach (var x in shelf.Cells) Roof(x, true);
        var keeper = Keeper;
        var stand = new IntVec3(shelf.minX, 0, shelf.CenterCell.z);
        Place(keeper, stand);
        foreach (var w in Shot("1-roofs", centre)) yield return w;
        foreach (var x in bridge.Cells) Roof(x, false);
        var end = new IntVec3(shelf.maxX, 0, stand.z);
        var gone = shelf.Cells.Where(x => x.x < shelf.minX + 3).ToList();
        Walk(keeper, end);
        foreach (var w in Until(() => keeper.Position == end, 4000)) yield return w;
        foreach (var x in gone) Roof(x, false);
        foreach (var w in Ticks(60)) yield return w;
        foreach (var w in Shot("2-roofs-gone", centre)) yield return w;
        c.Check("the carpet stays", bridge.Cells.All(x => Grid.TerrainAt(x).defName == "CarpetRed"));
        c.Check("the cell the pawn left is open", keeper.Position == end && IsOpen(stand));
    }

    public override void AfterReload(Context ctx) { }
}

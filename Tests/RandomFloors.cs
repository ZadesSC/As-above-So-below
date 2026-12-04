using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Text;
using AsAboveSoBelow;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Rwtf;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;

// Issue #65: random cells on every floor. Standalone rwtf adapter (Harmony + this mod). It reuses FloorEdges.cs (the
// fixture, the step runner and the arrival routes), so build it from both files joined into one adapter:
// `cat`-style join with duplicate `using` lines removed, then `rwtf build --adapter <joined>.cs`.
// It touches the new ABRandomFloors code by reflection only, so the same adapter also runs against a build without it
// (the "base" build) to record the old behaviour; checks that only hold with #65 are skipped there.
// Set parameter "media" to "1" on a `--rendered` run to save screenshots and video frames.
//
//   aasb.random-floors.cells        All floors: 20,000 RandomCell and RandomNotEdgeCell(10) picks hit every floor, never
//                                   a gap or open air; margins hold on the picked floor; a margin of half the floor's
//                                   height gives its centre row and one more gives Invalid. The generation window and
//                                   the tick-0 decoration window keep picks on the ground floor. "Near the centre of
//                                   the map" searches start at the ground floor's centre.
//   aasb.random-floors.ground-only  Ground floor only: every pick is on the ground floor, and a fixed-seed sequence of
//                                   picks equals the old code's arithmetic (and the base build's hash).
//   aasb.random-floors.trees        Forced root-cell picks for anima, polux, harbinger, gauranlen, ambrosia and
//                                   boomshroom on a map with a fertile, rock-roofed basement and a fertile sky plateau:
//                                   none in the basement, none on a rock-roofed cell of an indoor room, none in a gap.
//                                   Reports success rates and how many land on the sky floor (anima, polux and
//                                   harbinger never do: ABGroundOnly keeps special trees on the ground floor).
//   aasb.random-floors.visitors     A real visitor group gathers on a sky colony's floor and walks there; the same for a
//                                   basement colony. The "just outside the colony" search's random fallback uses every
//                                   floor in All floors and only the ground floor in Ground floor only.
//   aasb.random-floors.events       Deep-scanner finds land on the ground floor or the basement only; flying animals and
//                                   the fleshbeast ritual get standable cells, never a gap or open air.
//   aasb.random-floors.settings     An old config loads with the default; the new key is read; switching applies to the
//                                   next pick and leaves the map-edge setting alone; settings tab screenshots.
//   aasb.random-floors.oasis        A real banded colony map on an Oasis tile has its lake on the ground floor. Fails on
//                                   the base build (the lake centre was Invalid).
//   aasb.random-floors.generation   A real banded colony map on a plain tile: a per-floor census (for comparison with the
//                                   base build), every basement cell rock-roofed, and the starting wild animals by floor.
//
// Map for the first six: FloorEdgesFixture, 192 x 192, three floors of 62 rows in 64-row slots. Floor 0 (z 0..61) is
// the basement, floor 1 (z 64..125) the ground floor, floor 2 (z 128..189) the sky.

/// <summary>Reflection access to ABRandomFloors, so this adapter also builds and runs against the base build.</summary>
public static class RF
{
    public static Type Floors => AccessTools.TypeByName("AsAboveSoBelow.ABRandomFloors");
    public static bool Present => Floors != null;
    public static string Build => Present ? "branch" : "base";

    public static void SetMode(string mode)
    {
        if (!Present)
            return;
        var type = AccessTools.TypeByName("AsAboveSoBelow.ABRandomFloorMode");
        AccessTools.Method(Floors, "ApplyMode").Invoke(null, new[] { Enum.Parse(type, mode) });
    }

    public static string Mode => Present ? AccessTools.Property(Floors, "Mode").GetValue(null).ToString() : "none";

    public static bool InGap(Map map, IntVec3 c) => ABBands.CompOf(map).InGutter(c);

    public static bool OpenAir(Map map, IntVec3 c) => c.InBounds(map) && c.GetTerrain(map).defName == "AB_OpenAir";

    public static string Hash(string s)
    {
        ulong h = 14695981039346656037UL;
        foreach (char ch in s)
        {
            h ^= ch;
            h *= 1099511628211UL;
        }
        return h.ToString("x16");
    }

    /// <summary>Counts of picks by floor and by problem.</summary>
    public sealed class Tally
    {
        public readonly int[] Bands = new int[8];
        public int Gap, Air, Invalid, Total, MarginBad;

        public void Add(Map map, IntVec3 c, int margin = -1)
        {
            Total++;
            if (!c.IsValid)
            {
                Invalid++;
                return;
            }
            var bands = ABBands.CompOf(map);
            if (bands.InGutter(c))
                Gap++;
            if (OpenAir(map, c))
                Air++;
            int b = bands.BandOf(c);
            Bands[b]++;
            if (margin >= 0)
            {
                CellRect r = bands.RectOfBand(b);
                if (c.x < r.minX + margin || c.x > r.maxX - margin || c.z < r.minZ + margin || c.z > r.maxZ - margin)
                    MarginBad++;
            }
        }

        public object Report() => new { bands = Bands.Take(3).ToArray(), gap = Gap, air = Air, invalid = Invalid, total = Total, marginBad = MarginBad };
    }

    /// <summary>Reset the sky floor to open air, then lay <paramref name="terrain"/> (unroofed, explored) on each rect.</summary>
    public static void Sky(Context c, TerrainDef terrain, params CellRect[] rects)
    {
        Map map = c.Map;
        var roofSync = AccessTools.Field(AccessTools.TypeByName("AsAboveSoBelow.ABSkySync"), "Suspended");
        var prior = roofSync.GetValue(null);
        roofSync.SetValue(null, true);
        try
        {
            var openAir = c.Def<TerrainDef>("AB_OpenAir");
            foreach (var cell in CellRect.FromLimits(0, 128, map.Size.x - 1, 189))
            {
                FloorEdgesFixture.Clear(map, cell);
                map.terrainGrid.SetTerrain(cell, openAir);
                map.roofGrid.SetRoof(cell, null);
            }
            foreach (var rect in rects)
                foreach (var cell in rect)
                {
                    map.terrainGrid.SetTerrain(cell, terrain);
                    map.fogGrid.Unfog(cell);
                }
        }
        finally
        {
            roofSync.SetValue(null, prior);
        }
        map.roofCollapseBuffer.Clear();
    }

    /// <summary>Dig a room out of the basement rock: <paramref name="terrain"/>, the given roof, explored.</summary>
    public static void Dig(Context c, CellRect rect, TerrainDef terrain, RoofDef roof)
    {
        Map map = c.Map;
        foreach (var cell in rect)
        {
            FloorEdgesFixture.Clear(map, cell);
            map.terrainGrid.SetTerrain(cell, terrain);
            map.roofGrid.SetRoof(cell, roof);
            map.fogGrid.Unfog(cell);
        }
        map.roofCollapseBuffer.Clear();
    }

    public static Thing Spawn(Context c, string defName, IntVec3 at, bool player = true)
    {
        var def = c.Def<ThingDef>(defName);
        var thing = ThingMaker.MakeThing(def, def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null);
        if (player)
            thing.SetFactionDirect(Faction.OfPlayer);
        return GenSpawn.Spawn(thing, at, c.Map);
    }

    /// <summary>The old (pre-#65) ground-floor arithmetic, for the fixed-seed comparison.</summary>
    public static IntVec3 OldRandomCell(CellRect s) =>
        new IntVec3(Rand.RangeInclusive(s.minX, s.maxX), 0, Rand.RangeInclusive(s.minZ, s.maxZ));

    public static IntVec3 OldNotEdge(CellRect s, int margin)
    {
        if (margin > (s.Width - 1) / 2 || margin > (s.Height - 1) / 2)
            return IntVec3.Invalid;
        return new IntVec3(Rand.RangeInclusive(s.minX + margin, s.maxX - margin), 0,
            Rand.RangeInclusive(s.minZ + margin, s.maxZ - margin));
    }
}

/// <summary>Shared pieces: a colonist helper, a step that works in slices across frames, and a mode reset.</summary>
public abstract class RandomFloorsCase : FloorEdgesArrivalCase
{
    public override string[] RequiredDefs => new[] { "AB2_LadderUp", "Granite" };

    public override void Teardown(Context c)
    {
        RF.SetMode("AllFloors");
        base.Teardown(c);
    }

    protected Pawn Colonist(IntVec3 at)
    {
        var p = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer,
            forceGenerateNewPawn: true, canGeneratePawnRelations: false));
        p.relations?.ClearAllRelations();
        foreach (var hediff in p.health.hediffSet.hediffs.Where(h => h.def.isBad).ToList())
            p.health.RemoveHediff(hediff);
        Track(p);
        GenSpawn.Spawn(p, at, Map);
        return p;
    }

    /// <summary>A step that calls <paramref name="one"/> until it has run <paramref name="n"/> times or used
    /// <paramref name="seconds"/> of wall time, at most ~250 ms per frame.</summary>
    protected void Repeat(string label, int n, double seconds, Action<int> one, Action<int, double> done)
    {
        int i = 0;
        var total = new Stopwatch();
        bool finished = false;
        Until(label, () =>
        {
            if (finished)
                return true;
            total.Start();
            var frame = Stopwatch.StartNew();
            while (i < n && total.Elapsed.TotalSeconds < seconds && frame.ElapsedMilliseconds < 250)
                one(i++);
            total.Stop();
            if (i >= n || total.Elapsed.TotalSeconds >= seconds)
            {
                finished = true;
                done(i, total.Elapsed.TotalSeconds);
                return true;
            }
            return false;
        }, 100000);
    }
}

// ---------------------------------------------------------------------------------------------------------------------

public sealed class RandomFloorsCellsScenario : RandomFloorsCase
{
    public override string Id => "aasb.random-floors.cells";
    public override string Intent =>
        "All floors: random cells hit every floor, never a gap or open air, margins per floor, generation stays on the ground floor";

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            RF.SetMode("AllFloors");
            ArrivalRoutes.Build(c); // sky = open air plus a 36 x 32 gravel ridge
            c.Event("build", new { build = RF.Build, mode = RF.Mode });
            var bands = ABBands.CompOf(Map);

            var cells = new RF.Tally();
            for (int i = 0; i < 20000; i++)
                cells.Add(Map, CellFinder.RandomCell(Map));
            var notEdge = new RF.Tally();
            for (int i = 0; i < 20000; i++)
                notEdge.Add(Map, CellFinder.RandomNotEdgeCell(10, Map), 10);
            c.Event("random-cell", cells.Report());
            c.Event("random-not-edge-cell-10", notEdge.Report());
            c.Check("RandomCell hits every floor", cells.Bands.Take(3).All(n => n > 0), cells.Report());
            c.Check("RandomNotEdgeCell(10) hits every floor", notEdge.Bands.Take(3).All(n => n > 0), notEdge.Report());
            c.Check("no pick in a gap or on open air, none Invalid",
                cells.Gap + cells.Air + cells.Invalid + notEdge.Gap + notEdge.Air + notEdge.Invalid == 0,
                new { cells = cells.Report(), notEdge = notEdge.Report() });
            c.Check("RandomNotEdgeCell(10) keeps 10 cells from the picked floor's edge", notEdge.MarginBad == 0, notEdge.Report());

            // Vanilla's margin rule, per floor: half the floor's size gives its centre; one more gives Invalid.
            int half = bands.bandHeight / 2;
            var centre = new RF.Tally();
            int offCentre = 0;
            for (int i = 0; i < 2000; i++)
            {
                IntVec3 p = CellFinder.RandomNotEdgeCell(half, Map);
                centre.Add(Map, p); // at exactly half, vanilla leaves one row fewer above than below
                if (p.IsValid && p.z - bands.RectOfBand(bands.BandOf(p)).minZ != half)
                    offCentre++;
            }
            int over = 0;
            for (int i = 0; i < 2000; i++)
                if (CellFinder.RandomNotEdgeCell(half + 1, Map).IsValid)
                    over++;
            c.Event("margin-half", new { half, centre = centre.Report(), offCentre, over });
            c.Check("a margin of half the floor height returns the floor's centre row on every floor",
                centre.Invalid == 0 && offCentre == 0 && centre.Bands.Take(3).All(n => n > 0),
                new { half, centre = centre.Report(), offCentre });
            c.Check("a margin one over half the floor height returns Invalid", over == 0, new { over });

            // The unscoped carve and the tick-0 decoration window use the ground floor.
            var gen = AccessTools.TypeByName("AsAboveSoBelow.ABBandedGeneration");
            var carve = AccessTools.Property(gen, "CarvingMap");
            var inCarve = new RF.Tally();
            carve.SetValue(null, Map);
            try
            {
                for (int i = 0; i < 2000; i++)
                {
                    inCarve.Add(Map, CellFinder.RandomCell(Map));
                    inCarve.Add(Map, CellFinder.RandomNotEdgeCell(10, Map));
                }
            }
            finally
            {
                carve.SetValue(null, null);
            }
            var guard = AccessTools.TypeByName("AsAboveSoBelow.ABAirSpawnGuard");
            var inWindow = new RF.Tally();
            AccessTools.Method(guard, "ArmDecorationWindow").Invoke(null, new object[] { Map });
            try
            {
                for (int i = 0; i < 2000; i++)
                {
                    inWindow.Add(Map, CellFinder.RandomCell(Map));
                    inWindow.Add(Map, CellFinder.RandomNotEdgeCell(10, Map));
                }
            }
            finally
            {
                AccessTools.Field(guard, "decorWindowTick").SetValue(null, int.MinValue);
                AccessTools.Field(guard, "decorWindowMap").SetValue(null, null);
            }
            c.Event("generation-gates", new { carve = inCarve.Report(), window = inWindow.Report() });
            c.Check("during the carve every pick is on the ground floor", inCarve.Bands[1] == inCarve.Total, inCarve.Report());
            c.Check("in the tick-0 decoration window every pick is on the ground floor", inWindow.Bands[1] == inWindow.Total,
                inWindow.Report());

            // "Near the centre of the map" starts at the ground floor's centre.
            CellRect ground = bands.RectOfBand(bands.surfaceBand);
            var near = new RF.Tally();
            float far = 0f;
            for (int i = 0; i < 300; i++)
            {
                if (RCellFinder.TryFindRandomCellNearTheCenterOfTheMapWith(x => x.Standable(Map), Map, out IntVec3 r))
                {
                    near.Add(Map, r);
                    far = Mathf.Max(far, r.DistanceTo(ground.CenterCell));
                }
                else
                    near.Add(Map, IntVec3.Invalid);
            }
            c.Event("near-centre", new { near = near.Report(), far, groundCentre = ground.CenterCell.ToString(), mapCenter = Map.Center.ToString() });
            c.Check("near-the-centre searches land on the ground floor within 15 cells of its centre",
                near.Bands[1] == near.Total && far <= 15f, new { near = near.Report(), far });
        });
        View(new IntVec3(150, 0, 140), 30f);
        Shot("sky-ridge");
    }

    protected override void Verify(Context c)
    {
    }
}

public sealed class RandomFloorsGroundOnlyScenario : RandomFloorsCase
{
    public override string Id => "aasb.random-floors.ground-only";
    public override string Intent => "Ground floor only: every random cell is on the ground floor, with the old random sequence";

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            ArrivalRoutes.Build(c);
            var edgeBefore = ABMod.Settings.edgeMode;
            RF.SetMode("GroundFloorOnly");
            c.Event("build", new { build = RF.Build, mode = RF.Mode });
            c.Check("the map-edge setting is not changed by the random-floor setting", ABMod.Settings.edgeMode == edgeBefore);

            var cells = new RF.Tally();
            var notEdge = new RF.Tally();
            for (int i = 0; i < 20000; i++)
            {
                cells.Add(Map, CellFinder.RandomCell(Map));
                notEdge.Add(Map, CellFinder.RandomNotEdgeCell(10, Map), 10);
            }
            c.Event("ground-only-picks", new { cells = cells.Report(), notEdge = notEdge.Report() });
            c.Check("ground floor only: every RandomCell is on the ground floor", cells.Bands[1] == cells.Total, cells.Report());
            c.Check("ground floor only: every RandomNotEdgeCell(10) is on the ground floor, 10 from its edge",
                notEdge.Bands[1] == notEdge.Total && notEdge.MarginBad == 0, notEdge.Report());

            // Fixed seed: the picks equal the old arithmetic, call for call (margins the old code accepted).
            var bands = ABBands.CompOf(Map);
            CellRect s = bands.RectOfBand(bands.surfaceBand);
            var got = new StringBuilder();
            var want = new StringBuilder();
            Rand.PushState(65065);
            try
            {
                for (int i = 0; i < 2000; i++)
                    got.Append(CellFinder.RandomCell(Map)).Append(CellFinder.RandomNotEdgeCell(10, Map))
                        .Append(CellFinder.RandomNotEdgeCell(30, Map)).Append(CellFinder.RandomNotEdgeCell(0, Map));
            }
            finally
            {
                Rand.PopState();
            }
            Rand.PushState(65065);
            try
            {
                for (int i = 0; i < 2000; i++)
                    want.Append(RF.OldRandomCell(s)).Append(RF.OldNotEdge(s, 10)).Append(RF.OldNotEdge(s, 30))
                        .Append(RF.OldNotEdge(s, 0));
            }
            finally
            {
                Rand.PopState();
            }
            string hash = RF.Hash(got.ToString());
            c.Event("sequence", new { hash, oldArithmetic = RF.Hash(want.ToString()), first = got.ToString().Substring(0, 120) });
            c.Check("ground floor only: a fixed-seed pick sequence equals the old code's", got.ToString() == want.ToString(),
                new { hash, old = RF.Hash(want.ToString()) });
            RF.SetMode("AllFloors");
        });
    }

    protected override void Verify(Context c)
    {
    }
}

// ---------------------------------------------------------------------------------------------------------------------

public sealed class RandomFloorsTreesScenario : RandomFloorsCase
{
    // Basement: a large fertile cavern under thick rock (an indoor room), and a fertile room under thick rock that touches
    // the basement's top edge (#44 counts it as touching a map edge; it is still not outdoors). Sky: a fertile plateau.
    public static readonly CellRect Cavern = CellRect.FromLimits(8, 4, 100, 46);
    public static readonly CellRect EdgeRoom = CellRect.FromLimits(110, 40, 180, 61);
    public static readonly CellRect Plateau = CellRect.FromLimits(110, 132, 185, 185);
    public static readonly CellRect GroundSoil = CellRect.FromLimits(4, 70, 187, 121);

    private readonly List<object> results = new List<object>();
    private bool media;

    public override string Id => "aasb.random-floors.trees";
    public override string Intent =>
        "Special-tree root cells never land in a rock-roofed basement; success rates and sky-floor share";

    protected override void Arrange(Context c)
    {
        media = Media;
        Do(() =>
        {
            RF.SetMode("AllFloors");
            c.Event("build", new { build = RF.Build, mode = RF.Mode });
            var soil = c.Def<TerrainDef>("Soil");
            RF.Sky(c, soil, Plateau);
            RF.Dig(c, Cavern, soil, RoofDefOf.RoofRockThick);
            RF.Dig(c, EdgeRoom, soil, RoofDefOf.RoofRockThick);
            foreach (var cell in GroundSoil)
                Map.terrainGrid.SetTerrain(cell, soil);
            RF.Spawn(c, "AB2_LadderUp", new IntVec3(150, 0, 110)); // up to (150, 174) on the plateau
            Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();

            var bands = ABBands.CompOf(Map);
            int unroofed = bands.RectOfBand(0).Cells.Count(x => !x.Roofed(Map));
            c.Check("every basement cell is roofed", unroofed == 0, new { unroofed });
            Room edge = new IntVec3(140, 0, 50).GetRoom(Map);
            Room cave = new IntVec3(50, 0, 20).GetRoom(Map);
            c.Event("basement-rooms", new
            {
                edgeTouches = edge?.TouchesMapEdge, edgeOutdoors = edge?.PsychologicallyOutdoors, edgeCells = edge?.CellCount,
                caveTouches = cave?.TouchesMapEdge, caveOutdoors = cave?.PsychologicallyOutdoors, caveCells = cave?.CellCount,
            });
            // Issue #57: a room on the basement's top row joins the gap's free-air room and through it the ground floor's
            // outdoor room, so it reads as outdoors although it is rock-roofed. Recorded, not asserted; the sprout
            // basement rule is what keeps ambrosia and boomshrooms out of it.
            c.Event("edge-room-merged-57", new { merged = edge != null && edge.CellCount > EdgeRoom.Area, outdoors = edge?.PsychologicallyOutdoors });
            c.Check("the basement cavern is not outdoors", cave != null && !cave.PsychologicallyOutdoors);
        });

        Finder("anima", Worker(typeof(IncidentWorker_AnimaTreeSpawn)), "TryFindRootCell");
        Finder("polux", Worker(typeof(IncidentWorker_PoluxTreeSpawn)), "TryFindRootCell");
        Finder("harbinger", null, null, (Map m, out IntVec3 cell) => IncidentWorker_HarbingerTreeSpawn.TryGetHarbingerTreeSpawnCell(m, out cell));
        Finder("gauranlen", null, null, (Map m, out IntVec3 cell) => IncidentWorker_GauranlenPodSpawn.TryFindRootCell(m, out cell));
        Finder("ambrosia", Worker(typeof(IncidentWorker_AmbrosiaSprout)), "TryFindRootCell");
        Finder("boomshroom", Worker(typeof(IncidentWorker_BoomshroomSprout)), "TryFindRootCell");

        if (Media)
        {
            Do(() => AmbrosiaOnSky(c));
            Hold(20);
            Shot("ambrosia-on-sky");
        }
    }

    private delegate bool RootFinder(Map map, out IntVec3 cell);

    private static IncidentWorker Worker(Type exact) =>
        DefDatabase<IncidentDef>.AllDefs.FirstOrDefault(d => d.workerClass == exact)?.Worker;

    private void Finder(string name, IncidentWorker worker, string method, RootFinder direct = null)
    {
        RootFinder find = direct;
        if (find == null)
        {
            MethodInfo m = worker == null ? null : AccessTools.Method(worker.GetType(), method);
            if (m == null)
            {
                Do(() => Ctx.Event("finder-missing", new { name }));
                return;
            }
            find = (Map map, out IntVec3 cell) =>
            {
                var args = new object[] { map, IntVec3.Invalid };
                bool ok = (bool)m.Invoke(worker, args);
                cell = (IntVec3)args[1];
                return ok;
            };
        }
        var tally = new RF.Tally();
        int found = 0, basement = 0, indoorRock = 0;
        var basementCells = new List<string>();
        Repeat("finder " + name, 2000, 50, i =>
        {
            if (!find(Map, out IntVec3 cell) || !cell.IsValid)
                return;
            found++;
            tally.Add(Map, cell);
            if (ABBands.BandOf(Map, cell) < 1)
            {
                basement++;
                if (basementCells.Count < 10)
                    basementCells.Add(cell.ToString());
            }
            RoofDef roof = cell.GetRoof(Map);
            Room room = cell.GetRoom(Map);
            if (roof != null && roof.isThickRoof && (room == null || !room.PsychologicallyOutdoors))
                indoorRock++;
        }, (n, seconds) =>
        {
            var r = new { name, build = RF.Build, tries = n, found, rate = n == 0 ? 0f : (float)found / n, seconds,
                tally = tally.Report(), basement, basementCells, indoorRock };
            results.Add(r);
            Ctx.Event("finder", r);
            Ctx.Check(name + ": no root cell in the basement, in a gap or on open air",
                basement == 0 && tally.Gap == 0 && tally.Air == 0, r);
            Ctx.Check(name + ": no root cell on a rock-roofed cell of an indoor room", indoorRock == 0, r);
        });
    }

    /// <summary>Media: real ambrosia sprout incidents until one sprouts on the sky plateau (All floors only).</summary>
    private void AmbrosiaOnSky(Context c)
    {
        var def = DefDatabase<IncidentDef>.AllDefs.FirstOrDefault(d => d.workerClass == typeof(IncidentWorker_AmbrosiaSprout));
        var plant = c.Def<ThingDef>("Plant_Ambrosia");
        var bands = new List<int>();
        for (int i = 0; i < 40 && def != null; i++)
        {
            var before = new HashSet<Thing>(Map.listerThings.ThingsOfDef(plant));
            def.Worker.TryExecute(new IncidentParms { target = Map, forced = true });
            var added = Map.listerThings.ThingsOfDef(plant).Where(t => !before.Contains(t)).ToList();
            if (added.Count == 0)
                continue;
            int band = ABBands.BandOf(Map, added[0].Position);
            bands.Add(band);
            if (band == 2)
            {
                Messages.Clear();
                ABBandView.SetBand(Map, 2, false);
                Find.CameraDriver.SetRootPosAndSize(added[0].Position.ToVector3Shifted(), 14f);
                Find.Selector.ClearSelection();
                Find.Selector.Select(added[0]);
                break;
            }
            foreach (var t in added)
                t.Destroy();
        }
        Find.LetterStack.LettersListForReading.ToList().ForEach(l => Find.LetterStack.RemoveLetter(l));
        c.Event("ambrosia-incidents", new { bands });
    }

    protected override void Verify(Context c)
    {
        c.Check("every finder ran", results.Count == 6, new { results = results.Count });
    }
}

// ---------------------------------------------------------------------------------------------------------------------

public sealed class RandomFloorsVisitorsScenario : RandomFloorsCase
{
    public static readonly CellRect SkyColony = CellRect.FromLimits(110, 140, 191, 187);
    public static readonly IntVec3 SkyLadder = new IntVec3(150, 0, 110); // up to (150, 174)
    public static readonly CellRect BasementColony = CellRect.FromLimits(108, 36, 135, 61);
    public static readonly IntVec3 BasementLadder = new IntVec3(120, 0, 42); // up to (120, 106)

    private IntVec3 skySpot = IntVec3.Invalid;
    private IntVec3 basementSpot = IntVec3.Invalid;
    private List<Pawn> group;
    private Pawn skyColonist;
    private Pawn basementColonist;
    private readonly List<Thing> colony = new List<Thing>();
    private bool skyReached;
    private bool basementReached;

    public override string Id => "aasb.random-floors.visitors";
    public override string Intent =>
        "Visitors gather on a sky or basement colony's floor; the random fallback of the gather-spot search follows the setting";

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            RF.SetMode("AllFloors");
            c.Event("build", new { build = RF.Build, mode = RF.Mode });
            RF.Sky(c, c.Def<TerrainDef>("Gravel"), SkyColony);
            RF.Spawn(c, "AB2_LadderUp", SkyLadder);
            skyColonist = Colonist(new IntVec3(165, 0, 170));
            foreach (int x in new[] { 160, 161, 162, 163, 164 })
                colony.Add(RF.Spawn(c, "Wall", new IntVec3(x, 0, 176)));
            colony.Add(RF.Spawn(c, "Campfire", new IntVec3(162, 0, 172)));
            Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
            group = Visitors(c, out _);
            skySpot = ChillSpot(group);
            c.Event("sky-visitors", new { spot = skySpot.ToString(), band = skySpot.IsValid ? ABBands.BandOf(Map, skySpot) : -1 });
            c.Check("sky colony: the visitors' gather spot is on the sky floor",
                skySpot.IsValid && ABBands.BandOf(Map, skySpot) == 2, skySpot.ToString());
        });
        View(new IntVec3(150, 0, 168), 26f);
        Do(() => StartVideo("visitors-sky-colony", 5, ("gather spot", skySpot)));
        Until("a visitor reaches the sky spot", () => skyReached = group.Any(p => p.Spawned && p.Position.InHorDistOf(skySpot, 8f)
            && ABBands.BandOf(Map, p.Position) == 2), 8000);
        Hold(120);
        Do(StopVideo);
        Do(() =>
        {
            Dismiss(group);
            FloorEdgesFixture.Retire(skyColonist);
            foreach (var t in colony.Where(t => t.Spawned).ToList())
                t.Destroy();
            colony.Clear();

            // A basement colony around a dug-out mouth open to the sky at the basement's top edge (outdoors).
            RF.Dig(c, BasementColony, c.Def<TerrainDef>("Gravel"), null);
            RF.Spawn(c, "AB2_LadderUp", BasementLadder);
            basementColonist = Colonist(new IntVec3(115, 0, 45));
            foreach (int x in new[] { 125, 126, 127, 128, 129 })
                colony.Add(RF.Spawn(c, "Wall", new IntVec3(x, 0, 40)));
            colony.Add(RF.Spawn(c, "Campfire", new IntVec3(127, 0, 45)));
            Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
            group = Visitors(c, out _);
            basementSpot = ChillSpot(group);
            c.Event("basement-visitors", new { spot = basementSpot.ToString(), band = basementSpot.IsValid ? ABBands.BandOf(Map, basementSpot) : -1 });
            c.Check("basement colony: the visitors' gather spot is in the basement",
                basementSpot.IsValid && ABBands.BandOf(Map, basementSpot) == 0, basementSpot.ToString());
        });
        View(new IntVec3(120, 0, 50), 22f);
        Do(() => StartVideo("visitors-basement-colony", 5, ("gather spot", basementSpot)));
        Until("a visitor reaches the basement spot", () => basementReached = group.Any(p => p.Spawned
            && p.Position.InHorDistOf(basementSpot, 8f) && ABBands.BandOf(Map, p.Position) == 0), 8000);
        Hold(120);
        Do(StopVideo);
        Do(() =>
        {
            Dismiss(group);
            // The search's last resort is a random cell. Keep every colony building and colonist out of reach of its
            // near-colony passes with an extra validator, so only the random pass can answer.
            IntVec3 root = new IntVec3(102, 0, 66);
            var anchors = Map.listerBuildings.allBuildingsColonist.Select(b => b.Position)
                .Concat(Map.mapPawns.FreeColonistsSpawned.Select(p => p.Position)).ToList();
            Predicate<IntVec3> farFromColony = x => anchors.All(a => !x.InHorDistOf(a, 22f));
            foreach (var mode in new[] { "AllFloors", "GroundFloorOnly" })
            {
                RF.SetMode(mode);
                var tally = new RF.Tally();
                var sw = Stopwatch.StartNew();
                int found = 0;
                for (int i = 0; i < 200; i++)
                {
                    if (RCellFinder.TryFindRandomSpotJustOutsideColony(root, Map, null, out IntVec3 spot, farFromColony))
                    {
                        found++;
                        tally.Add(Map, spot);
                    }
                }
                var r = new { mode, build = RF.Build, found, ms = sw.ElapsedMilliseconds, tally = tally.Report() };
                c.Event("spot-fallback", r);
                c.Check(mode + ": the random fallback never answers a gap or open air", tally.Gap + tally.Air == 0, r);
                if (!RF.Present)
                    continue;
                if (mode == "AllFloors")
                    c.Check("All floors: the random fallback also finds spots off the ground floor",
                        found > 150 && tally.Bands[1] < found, r);
                else
                    c.Check("Ground floor only: the random fallback finds only ground-floor spots",
                        found > 150 && tally.Bands[1] == found, r);
            }
            RF.SetMode("AllFloors");
        });
    }

    private IntVec3 ChillSpot(List<Pawn> pawns)
    {
        var lord = pawns.Select(p => p.GetLord()).FirstOrDefault(l => l != null);
        if (lord?.LordJob is LordJob_VisitColony job)
            return (IntVec3)AccessTools.Field(typeof(LordJob_VisitColony), "chillSpot").GetValue(job);
        return IntVec3.Invalid;
    }

    protected override void Verify(Context c)
    {
        c.Check("sky colony: a visitor walked to the gather spot on the sky floor", skyReached);
        c.Check("basement colony: a visitor walked to the gather spot in the basement", basementReached);
    }
}

// ---------------------------------------------------------------------------------------------------------------------

public sealed class RandomFloorsEventsScenario : RandomFloorsCase
{
    private Pawn worker;
    private readonly List<Thing> flyers = new List<Thing>();

    public override string[] RequiredDefs => new[] { "AB2_LadderUp", "Granite", "GroundPenetratingScanner" };
    public override string Id => "aasb.random-floors.events";
    public override string Intent => "Deep-scanner finds stay off the sky floor; flying animals and the fleshbeast ritual get sensible cells";

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            RF.SetMode("AllFloors");
            c.Event("build", new { build = RF.Build, mode = RF.Mode });
            ArrivalRoutes.Build(c);
            Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
            worker = Colonist(new IntVec3(58, 0, 100));

            // Deep scanner.
            var scanner = RF.Spawn(c, "GroundPenetratingScanner", new IntVec3(60, 0, 100));
            var comp = scanner.TryGetComp<CompDeepScanner>();
            var can = AccessTools.Method(typeof(CompDeepScanner), "CanScatterAt");
            bool Can(IntVec3 x) => (bool)can.Invoke(comp, new object[] { x, Map });
            IntVec3 sky = new IntVec3(158, 0, 140), ground = new IntVec3(40, 0, 100), basement = new IntVec3(24, 0, 22);
            var single = new { sky = Can(sky), ground = Can(ground), basement = Can(basement) };
            c.Event("deep-scanner-cells", single);
            c.Check("deep scanner: a sky-ridge cell is refused; ground and basement cells are allowed",
                !single.sky && single.ground && single.basement, single);
            var grid = Map.deepResourceGrid;
            var beforeLumps = new HashSet<IntVec3>(Map.AllCells.Where(x => grid.ThingDefAt(x) != null));
            var doFind = AccessTools.Method(typeof(CompDeepScanner), "DoFind");
            for (int i = 0; i < 40; i++)
                doFind.Invoke(comp, new object[] { worker });
            var lump = new RF.Tally();
            foreach (var x in Map.AllCells.Where(x => grid.ThingDefAt(x) != null && !beforeLumps.Contains(x)))
                lump.Add(Map, x);
            c.Event("deep-scanner-finds", lump.Report());
            c.Check("deep scanner: 40 finds put no ore on the sky floor or in a gap",
                lump.Total > 0 && lump.Bands[2] == 0 && lump.Gap == 0, lump.Report());
            Find.LetterStack.LettersListForReading.ToList().ForEach(l => Find.LetterStack.RemoveLetter(l));

            // Flying animals: vanilla's own cell validator for a fly-in, as a pick count, then real fly-ins.
            var kinds = DefDatabase<PawnKindDef>.AllDefs.Where(k => k.RaceProps != null && k.RaceProps.Animal && k.RaceProps.canFlyIntoMap).ToList();
            c.Event("flying-kinds", kinds.Select(k => k.defName).ToArray());
            Predicate<IntVec3> flyIn = x => x.Walkable(Map) && !x.Fogged(Map) && !x.Roofed(Map) && x.GetEdifice(Map) == null
                && Map.reachability.CanReachMapEdge(x, TraverseParms.For(TraverseMode.ByPawn, Danger.Some));
            var flyCells = new RF.Tally();
            for (int i = 0; i < 400; i++)
                flyCells.Add(Map, CellFinderLoose.TryGetRandomCellWith(flyIn, Map, 1000, out IntVec3 x) ? x : IntVec3.Invalid);
            c.Event("fly-in-cells", flyCells.Report());
            c.Check("fly-in cells: never a gap or open air, and found on more than one floor",
                flyCells.Gap + flyCells.Air == 0 && flyCells.Bands.Take(3).Count(n => n > 0) > 1 && flyCells.Invalid < 10,
                flyCells.Report());
            if (kinds.Count > 0)
            {
                var before = new HashSet<Thing>(Map.listerThings.ThingsOfDef(ThingDefOf.FlyerArrival));
                for (int i = 0; i < 20; i++)
                    Map.wildAnimalSpawner.SpawnRandomWildAnimalAt(new IntVec3(40, 0, 100), true, kinds[i % kinds.Count]);
                flyers.AddRange(Map.listerThings.ThingsOfDef(ThingDefOf.FlyerArrival).Where(t => !before.Contains(t)));
                var landing = new RF.Tally();
                foreach (var f in flyers)
                    landing.Add(Map, f.Position);
                c.Event("fly-ins", landing.Report());
                c.Check("real fly-ins land on standable cells, never a gap or open air",
                    flyers.Count > 0 && landing.Gap + landing.Air == 0 && flyers.All(f => f.Position.Standable(Map)), landing.Report());
            }

            // The fleshbeast ritual's fallback: a walkable cell 10 from the edge.
            var ritual = new RF.Tally();
            for (int i = 0; i < 500; i++)
                ritual.Add(Map, CellFinderLoose.TryFindRandomNotEdgeCellWith(10, x => x.Walkable(Map), Map, out IntVec3 x) ? x : IntVec3.Invalid, 10);
            c.Event("ritual-cells", ritual.Report());
            c.Check("fleshbeast ritual cells: walkable, never a gap or open air, 10 from the floor's edge",
                ritual.Gap + ritual.Air + ritual.Invalid + ritual.MarginBad == 0, ritual.Report());
        });
        Hold(400);
        Do(() =>
        {
            foreach (var p in Map.mapPawns.AllPawnsSpawned.Where(p => p.Faction == null && p.RaceProps.Animal).ToList())
                FloorEdgesFixture.Retire(p);
            foreach (var f in Map.listerThings.ThingsOfDef(ThingDefOf.FlyerArrival).ToList())
                f.Destroy();
            FloorEdgesFixture.Retire(worker);
        });
    }

    protected override void Verify(Context c)
    {
    }
}

// ---------------------------------------------------------------------------------------------------------------------

public sealed class RandomFloorsSettingsScenario : RandomFloorsCase
{
    private Dialog_ModSettings dialog;
    private float priorUiScale = -1f;

    public override string Id => "aasb.random-floors.settings";
    public override string Intent => "The random-floor setting loads, saves and applies live, independent of the map-edge setting";

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            ArrivalRoutes.Build(c);
            string old = System.IO.Path.Combine(c.Output, "Mod_old_ABSettings.xml");
            System.IO.File.WriteAllText(old, "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<SettingsBlock>\n"
                + "  <ModSettings Class=\"AsAboveSoBelow.ABSettings\">\n    <edgeMode>GroundFloorOnly</edgeMode>\n"
                + "  </ModSettings>\n</SettingsBlock>\n");
            string fresh = System.IO.Path.Combine(c.Output, "Mod_new_ABSettings.xml");
            System.IO.File.WriteAllText(fresh, "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<SettingsBlock>\n"
                + "  <ModSettings Class=\"AsAboveSoBelow.ABSettings\">\n    <randomFloorMode>GroundFloorOnly</randomFloorMode>\n"
                + "  </ModSettings>\n</SettingsBlock>\n");
            ABSettings a = Load(old), b = Load(fresh);
            var field = AccessTools.Field(typeof(ABSettings), "randomFloorMode");
            c.Check("an old config without the key loads with All floors and keeps its edge mode",
                a != null && field.GetValue(a).ToString() == "AllFloors" && a.edgeMode == ABEdgeMode.GroundFloorOnly);
            c.Check("the randomFloorMode key is read, and the edge mode stays at its default",
                b != null && field.GetValue(b).ToString() == "GroundFloorOnly" && b.edgeMode == ABEdgeMode.AllFloors);
            c.Check("the game's own setting defaults to All floors", RF.Mode == "AllFloors");

            var edge = ABMod.Settings.edgeMode;
            RF.SetMode("GroundFloorOnly");
            var t = new RF.Tally();
            for (int i = 0; i < 3000; i++)
                t.Add(Map, CellFinder.RandomCell(Map));
            c.Check("switching to Ground floor only applies to the next picks", t.Bands[1] == t.Total, t.Report());
            c.Check("switching the random-floor setting leaves the edge mode alone", ABMod.Settings.edgeMode == edge);
            RF.SetMode("AllFloors");
            var u = new RF.Tally();
            for (int i = 0; i < 3000; i++)
                u.Add(Map, CellFinder.RandomCell(Map));
            c.Check("switching back to All floors applies to the next picks", u.Bands[1] < u.Total && u.Bands[0] > 0, u.Report());
        });
        Do(() => Open(c));
        Shot("settings-random-all");
        Do(() =>
        {
            Close();
            RF.SetMode("GroundFloorOnly");
        });
        Do(() => Open(c));
        Shot("settings-random-ground");
        Do(() =>
        {
            RF.SetMode("AllFloors"); // before closing: closing writes the config
            Close();
        });
    }

    private static ABSettings Load(string path)
    {
        ABSettings s = null;
        Scribe.loader.InitLoading(path);
        try
        {
            Scribe_Deep.Look(ref s, "ModSettings");
        }
        finally
        {
            Scribe.loader.FinalizeLoading();
        }
        return s;
    }

    private void Open(Context c)
    {
        if (!Media)
            return;
        var mod = LoadedModManager.GetMod<ABMod>();
        var tabField = AccessTools.Field(typeof(ABSettings), "tab");
        tabField.SetValue(ABMod.Settings, Enum.Parse(tabField.FieldType, "Arrivals"));
        if (priorUiScale < 0f)
            priorUiScale = Prefs.UIScale;
        Prefs.UIScale = 1f;
        dialog = new Dialog_ModSettings(mod);
        Find.WindowStack.Add(dialog);
    }

    private void Close()
    {
        if (dialog != null)
        {
            Find.WindowStack.TryRemove(dialog, false);
            dialog = null;
        }
        if (priorUiScale >= 0f)
        {
            Prefs.UIScale = priorUiScale;
            priorUiScale = -1f;
        }
    }

    protected override void Verify(Context c)
    {
        c.Check("settings photographs taken in media runs", !Media || Shots.Count == 2, new { Shots });
    }
}

// ---------------------------------------------------------------------------------------------------------------------
// Real banded generation.

/// <summary>A real banded colony map (126 wide, three floors) made by the game's own MapGenerator on a chosen tile.
/// A small unbanded placeholder map is generated first through the framework (which owns the generation scope) and
/// removed afterwards.</summary>
public abstract class RandomFloorsGenFixture : FixtureProvider
{
    protected abstract string ContractId { get; }
    protected abstract string Biome { get; }
    protected abstract string Mutator { get; }
    protected abstract int Seed { get; }

    public override FixtureContract Contract => new FixtureContract
    {
        Id = ContractId,
        Version = "1",
        Intent = "A real banded colony map, 126 wide with three floors, from MapGenerator on a " + Biome + " tile"
            + (Mutator == null ? " with no mutators" : " with only the " + Mutator + " mutator"),
        HorizonTicks = 30000,
        Capabilities = new[] { "generated-map", "environment", "save-reload" },
        Interventions = new[]
        {
            "placeholder-map-removed", "real-banded-generation", "tile-mutators-replaced", "storyteller-disabled",
            "random-diseases-disabled", "random-mental-states-disabled", "fixed-weather-temperature",
            "ambient-wildlife-disabled", "setup-pawn-world-retirement",
        },
        Invariants = new Dictionary<string, double> { { "mapWidth", 126 }, { "bands", 3 } },
    };

    protected virtual Map GenerateColony(MapParent parent, Map placeholder, Context c)
    {
        return MapGenerator.GenerateMap(new IntVec3(126, 1, 126), parent, parent.MapGeneratorDef);
    }

    public override void Setup(Context c)
    {
        var settings = ABMod.Settings;
        bool old = settings.multiLevel;
        settings.multiLevel = false;
        try
        {
            new MapRecipe { Size = 75, Seed = 65000, Biome = "Desert", Weather = "Clear", Temperature = 21 }.Generate(c);
        }
        finally
        {
            settings.multiLevel = old;
        }
        Map placeholder = c.Map;
        settings.upperLevels = 1;
        settings.lowerLevels = 1;

        // The test world is generated afresh each run with a random seed, so a tile found by search would differ from
        // run to run. Use a fixed tile index instead and overwrite everything map generation reads from it (and its
        // neighbours' biome, which decides the coast), so the same seed gives the same map in every run and build.
        var biome = c.Def<BiomeDef>(Biome);
        int tile = 2000;
        while (Find.WorldObjects.AnyMapParentAt(tile))
            tile++;
        var t = Find.WorldGrid[tile];
        var neighbours = new List<PlanetTile>();
        Find.WorldGrid.GetTileNeighbors(t.tile, neighbours);
        foreach (var n in neighbours.Select(n => Find.WorldGrid[n.tileId]).Append(t))
        {
            n.PrimaryBiome = biome;
            n.elevation = 250f;
            n.potentialRivers = null;
            n.potentialRoads = null;
            n.mutatorsNullable = null;
        }
        t.hilliness = Hilliness.SmallHills;
        t.temperature = Biome == "Desert" ? 30f : 14f;
        t.rainfall = Biome == "Desert" ? 150f : 1400f;
        t.swampiness = 0f;
        t.pollution = 0f;
        t.feature = null;
        t.riverDist = 0;
        t.mutatorsNullable = Mutator == null ? null : new List<TileMutatorDef> { c.Def<TileMutatorDef>(Mutator) };
        Find.World.landmarks.landmarks.Remove(t.tile);
        c.ReleaseEnvironment();
        var parent = (MapParent)WorldObjectMaker.MakeWorldObject(WorldObjectDefOf.Settlement);
        parent.Tile = tile;
        parent.SetFaction(Faction.OfPlayer);
        Find.WorldObjects.Add(parent);
        // The test game's start date is random too; fix it (day 10 of the year, 06:00) so seasons and plants match.
        Find.TickManager.gameStartAbsTick = 10 * GenDate.TicksPerDay + 6 * GenDate.TicksPerHour - Find.TickManager.TicksGame;
        string prior = Find.World.info.seedString;
        Find.World.info.seedString = Seed.ToString();
        Map map;
        try
        {
            map = GenerateColony(parent, placeholder, c);
        }
        finally
        {
            Find.World.info.seedString = prior;
        }
        Current.Game.CurrentMap = map;
        c.Rebind(false);
        foreach (var pawn in placeholder.mapPawns.AllPawnsSpawned.ToList())
            FloorEdgesFixture.Retire(pawn);
        Current.Game.DeinitAndRemoveMap(placeholder, false);
        var bands = ABBands.CompOf(map);
        var spawner = map.wildAnimalSpawner;
        var wild = map.mapPawns.AllPawnsSpawned.Where(p => p.Faction == null && p.RaceProps.Animal).ToList();
        c.Event("generated-animals", new
        {
            animalDensity = map.Biome.animalDensity,
            desiredWeightCapped = (float)AccessTools.Property(typeof(WildAnimalSpawner), "DesiredTotalAnimalWeight").GetValue(spawner),
            currentWeight = (float)AccessTools.Property(typeof(WildAnimalSpawner), "CurrentTotalAnimalWeight").GetValue(spawner),
            oneFloorWeight = bands.RectOfBand(bands.surfaceBand).Area / (10000f / map.Biome.animalDensity),
            wholeStackWeight = map.Area / (10000f / map.Biome.animalDensity),
            count = wild.Count,
            byFloor = wild.GroupBy(p => bands.InGutter(p.Position) ? "gap" : "floor" + bands.BandOf(p.Position)).ToDictionary(g => g.Key, g => g.Count()),
        });
        c.Event("generated", new
        {
            tile, ticksAbs = Find.TickManager.TicksAbs, coast = map.TileInfo.IsCoastal, caves = Find.World.HasCaves(map.Tile),
            biome = map.Biome.defName, mutators = map.TileInfo.Mutators.Select(m => m.defName).ToArray(),
            size = map.Size.ToString(), bands = bands?.bandCount, height = bands?.bandHeight, surface = bands?.surfaceBand,
        });
        c.ConfigureEnvironment(new EnvironmentPolicy
        {
            Weather = "Clear", OutdoorC = 21, Storyteller = false, RandomDiseases = false,
            RandomMentalStates = false, SuppressWildlife = true,
        });
    }

    public override void Validate(Context c, string stage)
    {
        var bands = ABBands.CompOf(c.Map);
        bool pass = c.Map.Size.x == 126 && bands != null && bands.Banded && bands.bandCount == 3 && bands.surfaceBand == 1;
        c.Check("banded generation fixture " + stage, pass);
        c.Event("fixture-validation", new { stage, supported = true, passed = pass, invariants = Contract.Invariants });
    }
}

public sealed class RandomFloorsOasisFixture : RandomFloorsGenFixture
{
    protected override string ContractId => "aasb-random-floors-oasis";
    protected override string Biome => "Desert";
    protected override string Mutator => "Oasis";
    protected override int Seed => 65001;
}

public sealed class RandomFloorsPlainFixture : RandomFloorsGenFixture
{
    protected override string ContractId => "aasb-random-floors-plain";
    protected override string Biome => "TemperateForest";
    protected override string Mutator => null;
    protected override int Seed => 65002;
}

public static class Census
{
    /// <summary>Per floor (and "gap"): a layout part (terrain, roofs, natural rock) and a things part (everything else
    /// spawned, pawns by kind), each as a sorted text with its hash. The layout is reproducible run to run for a fixed
    /// tile and seed; the things are not, even on the base build (scatter, junk, animals, some plant counts).</summary>
    public static Dictionary<string, object> Of(Map map, out string layoutTotal)
    {
        var bands = ABBands.CompOf(map);
        var layout = new SortedDictionary<string, SortedDictionary<string, int>>(StringComparer.Ordinal);
        var things = new SortedDictionary<string, SortedDictionary<string, int>>(StringComparer.Ordinal);
        void Add(SortedDictionary<string, SortedDictionary<string, int>> to, string floor, string key)
        {
            if (!to.TryGetValue(floor, out var d))
                to[floor] = d = new SortedDictionary<string, int>(StringComparer.Ordinal);
            d.TryGetValue(key, out int n);
            d[key] = n + 1;
        }
        string Floor(IntVec3 c) => bands.InGutter(c) ? "gap" : "floor" + bands.BandOf(c);
        foreach (var c in map.AllCells)
        {
            string f = Floor(c);
            Add(layout, f, "terrain:" + c.GetTerrain(map).defName);
            Add(layout, f, "roof:" + (c.GetRoof(map)?.defName ?? "none"));
        }
        foreach (var t in map.listerThings.AllThings)
        {
            if (!t.Spawned)
                continue;
            if (t.def.building != null && t.def.building.isNaturalRock)
                Add(layout, Floor(t.Position), "rock:" + t.def.defName);
            else
                Add(things, Floor(t.Position), t is Pawn p ? "pawn:" + p.kindDef.defName : "thing:" + t.def.defName);
        }
        string Text(SortedDictionary<string, int> d) => d == null ? "" : string.Join(";", d.Select(x => x.Key + "=" + x.Value));
        var result = new Dictionary<string, object>();
        var all = new StringBuilder();
        foreach (var floor in layout.Keys.Union(things.Keys).OrderBy(x => x, StringComparer.Ordinal))
        {
            layout.TryGetValue(floor, out var l);
            things.TryGetValue(floor, out var t);
            all.Append(floor).Append('|').Append(Text(l)).Append('\n');
            result[floor] = new { layoutHash = RF.Hash(Text(l)), thingsHash = RF.Hash(Text(t)), layout = Text(l), things = Text(t) };
        }
        layoutTotal = RF.Hash(all.ToString());
        return result;
    }
}

public abstract class RandomFloorsGenCase : RandomFloorsCase
{
    public override string[] RequiredDefs => new[] { "Granite" };
}

public sealed class RandomFloorsOasisScenario : RandomFloorsGenCase
{
    private IntVec3 centre;

    public override FixtureProvider Fixture => new RandomFloorsOasisFixture();
    public override string Id => "aasb.random-floors.oasis";
    public override string Intent => "An Oasis tile's lake is centred on the ground floor of a banded map";

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            var bands = ABBands.CompOf(Map);
            centre = Map.waterInfo.lakeCenter;
            CellRect ground = bands.RectOfBand(bands.surfaceBand);
            int water = ground.Cells.Count(x => x.GetTerrain(Map).IsWater);
            int near = ground.Cells.Count(x => x.GetTerrain(Map).IsWater && centre.IsValid && x.InHorDistOf(centre, 30f));
            int rich = ground.Cells.Count(x => x.GetTerrain(Map) == TerrainDefOf.SoilRich);
            var census = Census.Of(Map, out string total);
            c.Event("oasis", new { build = RF.Build, centre = centre.ToString(), groundCentre = ground.CenterCell.ToString(),
                water, near, rich });
            c.Event("census", new { build = RF.Build, layout = total, floors = census });
            c.Check("the oasis lake centre is a valid cell at the ground floor's centre",
                centre.IsValid && bands.BandOf(centre) == bands.surfaceBand && centre == ground.CenterCell,
                new { centre = centre.ToString(), groundCentre = ground.CenterCell.ToString() });
            c.Check("the ground floor has oasis water around the lake centre, and rich soil", near > 100 && rich > 50,
                new { water, near, rich });
        });
        View(new IntVec3(63, 0, 190), 58f);
        Shot("oasis-" + RF.Build);
    }

    protected override void Verify(Context c)
    {
    }
}

public sealed class RandomFloorsGenerationScenario : RandomFloorsGenCase
{
    public override FixtureProvider Fixture => new RandomFloorsPlainFixture();
    public override string Id => "aasb.random-floors.generation";
    public override string Intent => "A plain banded colony map: per-floor census, rock-roofed basement, starting wild animals";

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            var bands = ABBands.CompOf(Map);
            var census = Census.Of(Map, out string total);
            c.Event("census", new { build = RF.Build, layout = total, floors = census });
            CellRect basement = bands.RectOfBand(0);
            int notThick = basement.Cells.Count(x => x.GetRoof(Map) == null || !x.GetRoof(Map).isThickRoof);
            c.Check("every basement cell has a thick rock roof", notThick == 0, new { notThick, cells = basement.Area });

            var wild = Map.mapPawns.AllPawnsSpawned.Where(p => p.Faction == null && p.RaceProps.Animal).ToList();
            var byFloor = wild.GroupBy(p => bands.InGutter(p.Position) ? "gap" : "floor" + bands.BandOf(p.Position))
                .ToDictionary(g => g.Key, g => g.Count());
            var spawner = Map.wildAnimalSpawner;
            float desired = (float)AccessTools.Property(typeof(WildAnimalSpawner), "DesiredTotalAnimalWeight").GetValue(spawner);
            float current = (float)AccessTools.Property(typeof(WildAnimalSpawner), "CurrentTotalAnimalWeight").GetValue(spawner);
            c.Event("wild-animals", new { build = RF.Build, count = wild.Count, byFloor, desiredWeightNow = desired, currentWeight = current });
            c.Check("starting wild animals are on the ground floor only", wild.All(p => bands.BandOf(p.Position) == bands.surfaceBand
                && !bands.InGutter(p.Position)), byFloor);
        });
        View(new IntVec3(63, 0, 190), 58f);
        Shot("generation-" + RF.Build);
    }

    protected override void Verify(Context c)
    {
    }
}

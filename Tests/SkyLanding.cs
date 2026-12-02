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

// Issue #66 part 1: sky arrivals land by ray cast. Standalone rwtf adapter (Harmony + this mod). It reuses RandomFloors.cs
// and FloorEdges.cs (the fixture, the step runner, the helpers), so build it from the three files joined into one
// adapter: `cat`-style join with duplicate `using` lines removed, then `rwtf build --adapter <joined>.cs`.
// Set parameter "media" to "1" on a `--rendered` run to save screenshots and video frames.
//
//   aasb.sky-landing.raycast      HitBand, IsLanding and Resolve on plateau (gravel), open sky, bare rooftop, floored rooftop,
//                                 built-on rooftop, wall top, mountaintop, basement and gap columns. A real transport pod
//                                 aimed under the plateau lands on the plateau; aimed at open sky on the sky floor it
//                                 lands on the ground below.
//   aasb.sky-landing.never-below  Thousands of results from each finder (RandomDropSpot, TryFindDropSpotNear from
//                                 basement, gap and under-plateau centres, FindRaidDropCenterDistant, TryFindSkyfallerCell
//                                 with each vanilla caller's parameters, FindSafeLandingSpot): none in the basement or a
//                                 gap, none with a floor above. Incoming skyfallers force-spawned in the basement, a gap,
//                                 under the plateau and on open air are moved; a leaving pod and good landings are not.
//                                 Random drops prefer the colony's reach. A thing dropped on open air over a wall stops on
//                                 the ground floor, not in the basement (TryFindFooting).
//   aasb.sky-landing.footprints   A 2x2 ship chunk and a shuttle never straddle floors or hang over open air;
//                                 ShuttleCanLandHere refuses a spot under the plateau and says why.
//   aasb.sky-landing.roofs        A bare rooftop is the room's roof: a roof-punching pod aimed at the room lands inside it,
//                                 a no-punch drop aimed at it lands outside, never on the rooftop. A floored rooftop is a
//                                 floor: a pod aimed at it lands on it.
//   aasb.sky-landing.incidents    Real meteorite, ship chunk, resource pod and random-drop raid incidents: every skyfaller
//                                 lands on a landing. One meteorite on the plateau (media).
//   aasb.sky-landing.ground-only  "Ground floor only": every finder and every re-base answers the ground floor.
//   aasb.sky-landing.vanilla      Control on an ordinary map: every patched finder gives the same results for a fixed
//                                 seed with and without the #66 patches.
//
// Map: FloorEdgesFixture, 192 x 192, three floors of 62 rows in 64-row slots. Floor 0 (z 0..61) is the basement, floor 1
// (z 64..125) the ground floor, floor 2 (z 128..189) the sky. Gaps are rows 62-63, 126-127 and 190-191.

/// <summary>The test layout, and where a cell is in it.</summary>
public static class SL
{
    public const int Slot = 64;
    public static readonly CellRect Plateau = CellRect.FromLimits(20, 135, 70, 180);
    public static readonly CellRect UnderPlateau = CellRect.FromLimits(20, 71, 70, 116);
    public static readonly CellRect RoomWalls = CellRect.FromLimits(122, 80, 132, 90);
    public static readonly CellRect Room = CellRect.FromLimits(123, 81, 131, 89);
    public static readonly IntVec3 Door = new IntVec3(127, 0, 80);
    public static readonly CellRect Rooftop = CellRect.FromLimits(123, 145, 131, 153);
    public static readonly CellRect WallTops = CellRect.FromLimits(122, 144, 132, 154);
    public static readonly CellRect FlooredRooftop = CellRect.FromLimits(123, 145, 126, 148);
    public static readonly IntVec3 BuiltOn = new IntVec3(130, 0, 152);
    public static readonly CellRect Mountain = CellRect.FromLimits(150, 100, 175, 115);
    public static readonly CellRect MountainTop = CellRect.FromLimits(150, 164, 175, 179);
    public static readonly CellRect BasementRoom = CellRect.FromLimits(140, 20, 160, 40);
    public static readonly IntVec3 ColonistAt = new IntVec3(100, 0, 100);
    public static readonly IntVec3 PlateauLadder = new IntVec3(45, 0, 100); // up to (45, 164)

    public static ABBandMap Bands(Map map) => ABBands.CompOf(map);

    public static bool Landing(Map map, IntVec3 c) => ABSkyLanding.IsLanding(map, Bands(map), c);

    public static int BandOf(Map map, IntVec3 c) => Bands(map).BandOf(c);

    public static string Where(Map map, IntVec3 c)
    {
        if (!c.IsValid)
            return "invalid";
        var bands = Bands(map);
        if (bands.InGutter(c))
            return "gap";
        int b = bands.BandOf(c);
        if (b == 0)
            return "basement";
        if (b == 1)
        {
            if (UnderPlateau.Contains(c))
                return "under-plateau";
            if (Room.Contains(c))
                return CellRect.FromLimits(123, 81, 126, 84).Contains(c) ? "room-under-floored-rooftop" : "room";
            if (Mountain.Contains(c))
                return "under-mountaintop";
            return "ground";
        }
        if (Plateau.Contains(c))
            return "plateau";
        if (FlooredRooftop.Contains(c))
            return "floored-rooftop";
        if (Rooftop.Contains(c))
            return "rooftop";
        if (WallTops.Contains(c))
            return "wall-top";
        if (MountainTop.Contains(c))
            return "mountaintop";
        return c.GetTerrain(map).defName == "AB_OpenAir" ? "open-air" : "sky-other";
    }

    /// <summary>Lay out the plateau, the roofed room with its rooftop, the wall tops, the mountain with its top and the
    /// basement room. The sky floor is reset to open air first. Sky terrain is set directly (the sky sync is
    /// suspended), then compared with what the sync would derive.</summary>
    public static void Build(Context c, bool withDerivationCheck = true)
    {
        Map map = c.Map;
        var gravel = c.Def<TerrainDef>("Gravel");
        RF.Sky(c, gravel, Plateau);
        RF.Dig(c, BasementRoom, gravel, RoofDefOf.RoofRockThick);
        var roofSync = AccessTools.Field(AccessTools.TypeByName("AsAboveSoBelow.ABSkySync"), "Suspended");
        var prior = roofSync.GetValue(null);
        roofSync.SetValue(null, true);
        try
        {
            var granite = c.Def<ThingDef>("Granite");
            foreach (var cell in Mountain)
            {
                FloorEdgesFixture.Clear(map, cell);
                GenSpawn.Spawn(granite, cell, map);
                map.roofGrid.SetRoof(cell, RoofDefOf.RoofRockThick);
            }
            foreach (var cell in RoomWalls)
            {
                FloorEdgesFixture.Clear(map, cell);
                if (cell == Door)
                    RF.Spawn(c, "Door", cell);
                else if (!Room.Contains(cell))
                    RF.Spawn(c, "Wall", cell);
            }
            foreach (var cell in Room)
                map.roofGrid.SetRoof(cell, RoofDefOf.RoofConstructed);
            var mountainTop = c.Def<TerrainDef>("AB_MountainTop");
            foreach (var cell in MountainTop)
            {
                map.terrainGrid.SetTerrain(cell, mountainTop);
                map.fogGrid.Unfog(cell);
            }
            var roofTop = c.Def<TerrainDef>("AB_RoofSurface");
            var wallTop = c.Def<TerrainDef>("AB_WallTop");
            foreach (var cell in WallTops)
            {
                map.terrainGrid.SetTerrain(cell, Rooftop.Contains(cell) ? roofTop : wallTop);
                map.fogGrid.Unfog(cell);
            }
            var concrete = c.Def<TerrainDef>("Concrete");
            foreach (var cell in FlooredRooftop)
                map.terrainGrid.SetTerrain(cell, concrete);
            RF.Spawn(c, "PowerConduit", BuiltOn);
        }
        finally
        {
            roofSync.SetValue(null, prior);
        }
        map.roofCollapseBuffer.Clear();
        map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();

        if (withDerivationCheck)
        {
            // What ABSkySync derives for the room and mountain columns (read only, nothing is written).
            var resolve = AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABSkySync"), "Resolve");
            var derived = new Dictionary<string, string>();
            foreach (var probe in new[] { new IntVec3(128, 0, 86), new IntVec3(122, 0, 85), new IntVec3(160, 0, 108) })
                derived[probe.ToString()] = ((TerrainDef)resolve.Invoke(null, new object[] { map, probe }))?.defName;
            c.Event("sky-derivation", derived);
        }
    }

    /// <summary>A plain pod: one stack of steel in an active transporter's container.</summary>
    public static ActiveTransporterInfo Pod(Context c, int count = 20)
    {
        var info = new ActiveTransporterInfo();
        var steel = ThingMaker.MakeThing(c.Def<ThingDef>("Steel"));
        steel.stackCount = count;
        info.innerContainer.TryAdd(steel);
        return info;
    }

    /// <summary>Every incoming skyfaller spawned while the recorder runs: def, the cell it really spawned at (after
    /// every prefix) and where that is.</summary>
    public sealed class Recorder
    {
        public static Recorder Current;
        public readonly List<(string def, IntVec3 cell, Skyfaller thing)> Spawns = new List<(string, IntVec3, Skyfaller)>();

        public static void Postfix(Thing __result)
        {
            if (Current != null && __result is Skyfaller s && !s.def.skyfaller.reversed)
                Current.Spawns.Add((s.def.defName, s.Position, s));
        }
    }

    /// <summary>Tally of finder results by place, with a count of bad ones (basement, gap, or a floor above).</summary>
    public sealed class Places
    {
        public readonly Dictionary<string, int> By = new Dictionary<string, int>();
        public int Bad, Total, Invalid;
        public readonly List<string> BadCells = new List<string>();

        public void Add(Map map, IntVec3 c)
        {
            Total++;
            string w = Where(map, c);
            By.TryGetValue(w, out int n);
            By[w] = n + 1;
            if (!c.IsValid)
            {
                Invalid++;
                return;
            }
            if (!Landing(map, c))
            {
                Bad++;
                if (BadCells.Count < 10)
                    BadCells.Add(c + " " + w);
            }
        }

        public int Get(string k) => By.TryGetValue(k, out int v) ? v : 0;

        public object Report() => new { total = Total, invalid = Invalid, bad = Bad, badCells = BadCells, by = By };
    }
}

/// <summary>Shared pieces: the layout, a colonist, a skyfaller recorder.</summary>
public abstract class SkyLandingCase : RandomFloorsCase
{
    private Harmony recorderHarmony;
    protected readonly SL.Recorder Rec = new SL.Recorder();

    public override string[] RequiredDefs =>
        new[] { "AB2_LadderUp", "Granite", "Wall", "Door", "Steel", "PowerConduit" };

    public override void Setup(Context c)
    {
        recorderHarmony = new Harmony("aasb.test.sky-landing.recorder." + Id);
        recorderHarmony.Patch(AccessTools.Method(typeof(GenSpawn), nameof(GenSpawn.Spawn), new[]
            {
                typeof(Thing), typeof(IntVec3), typeof(Map), typeof(Rot4), typeof(WipeMode), typeof(bool), typeof(bool)
            }),
            postfix: new HarmonyMethod(typeof(SL.Recorder), nameof(SL.Recorder.Postfix)) { priority = Priority.Last });
        SL.Recorder.Current = Rec;
        base.Setup(c);
    }

    public override void Teardown(Context c)
    {
        SL.Recorder.Current = null;
        recorderHarmony?.UnpatchAll(recorderHarmony.Id);
        base.Teardown(c);
    }

    /// <summary>Wait until every recorded skyfaller has landed (despawned).</summary>
    protected void UntilLanded(string label, int maxFrames = 3000) =>
        Until(label, () => Rec.Spawns.All(s => s.thing == null || !s.thing.Spawned), maxFrames);

    protected object Spawned(int from = 0) =>
        Rec.Spawns.Skip(from).Select(s => new { s.def, cell = s.cell.ToString(), where = SL.Where(Map, s.cell), landing = SL.Landing(Map, s.cell) }).ToArray();

    protected void ClearLetters() =>
        Find.LetterStack.LettersListForReading.ToList().ForEach(l => Find.LetterStack.RemoveLetter(l));
}

// ---------------------------------------------------------------------------------------------------------------------

public sealed class SkyLandingRaycastScenario : SkyLandingCase
{
    private int podsFrom;
    private int skyPodFrom;

    public override string Id => "aasb.sky-landing.raycast";
    public override string Intent => "The ray cast: which floor each column lands on; real transport pods aimed under a plateau and at open sky";

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            RF.SetMode("AllFloors");
            SL.Build(c);
            Colonist(SL.ColonistAt);
            var bands = SL.Bands(Map);
            var probes = new (string name, IntVec3 cell, int hit, bool landing, IntVec3 resolve)[]
            {
                ("plateau", new IntVec3(45, 0, 159), 2, true, new IntVec3(45, 0, 159)),
                ("under plateau (ground)", new IntVec3(45, 0, 95), 2, false, new IntVec3(45, 0, 159)),
                ("basement under plateau", new IntVec3(45, 0, 31), 2, false, new IntVec3(45, 0, 159)),
                ("open sky (sky floor)", new IntVec3(100, 0, 160), 1, false, new IntVec3(100, 0, 96)),
                ("open sky (ground)", new IntVec3(100, 0, 96), 1, true, new IntVec3(100, 0, 96)),
                ("bare rooftop", new IntVec3(129, 0, 150), 1, false, new IntVec3(129, 0, 86)),
                ("room under bare rooftop", new IntVec3(129, 0, 86), 1, true, new IntVec3(129, 0, 86)),
                ("floored rooftop", new IntVec3(124, 0, 146), 2, true, new IntVec3(124, 0, 146)),
                ("room under floored rooftop", new IntVec3(124, 0, 82), 2, false, new IntVec3(124, 0, 146)),
                ("built-on rooftop", SL.BuiltOn, 2, true, SL.BuiltOn),
                ("wall top", new IntVec3(122, 0, 149), 1, false, new IntVec3(122, 0, 85)),
                ("wall under wall top", new IntVec3(122, 0, 85), 1, true, new IntVec3(122, 0, 85)),
                ("mountaintop", new IntVec3(160, 0, 172), 2, true, new IntVec3(160, 0, 172)),
                ("under mountaintop (thick roof)", new IntVec3(160, 0, 108), 2, false, new IntVec3(160, 0, 172)),
                ("basement room", new IntVec3(150, 0, 30), 1, false, new IntVec3(150, 0, 94)),
                ("gap above ground", new IntVec3(100, 0, 126), 1, false, new IntVec3(100, 0, 125)),
                ("gap above basement", new IntVec3(100, 0, 62), 1, false, new IntVec3(100, 0, 125)),
                ("gap above sky", new IntVec3(100, 0, 190), 1, false, new IntVec3(100, 0, 125)),
            };
            var rows = new List<object>();
            int wrong = 0;
            foreach (var p in probes)
            {
                int local = Math.Min(p.cell.z % SL.Slot, bands.bandHeight - 1);
                int hit = ABSkyLanding.HitBand(Map, bands, p.cell.x, local);
                bool landing = ABSkyLanding.IsLanding(Map, bands, p.cell);
                IntVec3 resolve = ABSkyLanding.Resolve(Map, bands, p.cell);
                bool ok = hit == p.hit && landing == p.landing && resolve == p.resolve;
                if (!ok)
                    wrong++;
                rows.Add(new { p.name, cell = p.cell.ToString(), hit, landing, resolve = resolve.ToString(), ok,
                    want = new { p.hit, p.landing, resolve = p.resolve.ToString() } });
            }
            c.Event("raycast-probes", rows);
            c.Check("HitBand, IsLanding and Resolve give the expected answer on every probe column", wrong == 0, rows);
            c.Check("a bare rooftop counts as a roof; a floored or built-on rooftop counts as a floor",
                ABSkyLanding.IsBareRooftop(Map, new IntVec3(129, 0, 150)) && !ABSkyLanding.IsBareRooftop(Map, new IntVec3(124, 0, 146))
                && !ABSkyLanding.IsBareRooftop(Map, SL.BuiltOn));
            // Resolve never answers a basement or gap cell, from any cell of the map.
            int resolveBad = 0;
            foreach (var cell in Map.AllCells)
            {
                IntVec3 r = ABSkyLanding.Resolve(Map, bands, cell);
                if (bands.InGutter(r) || bands.BandOf(r) < bands.surfaceBand || !ABSkyLanding.IsLanding(Map, bands, r))
                    resolveBad++;
            }
            c.Event("resolve-all-cells", new { cells = Map.cellIndices.NumGridCells, bad = resolveBad });
            c.Check("Resolve of every cell of the map is a landing, never a basement or gap cell", resolveBad == 0, resolveBad);

            podsFrom = Rec.Spawns.Count;
            TransportersArrivalActionUtility.DropTravellingDropPods(new List<ActiveTransporterInfo> { SL.Pod(c) }, new IntVec3(45, 0, 95), Map);
            c.Event("pod-under-plateau", Spawned(podsFrom));
        });
        View(new IntVec3(55, 0, 159), 34f);
        Do(() => StartVideo("pod-plateau-sky-view", 2, ("aimed under here", new IntVec3(45, 0, 159))));
        UntilLanded("the pod aimed under the plateau lands");
        Hold(60);
        Do(StopVideo);
        Shot("pod-plateau-landed");
        Do(() =>
        {
            // The same again, watched from the ground floor below it.
            podsFrom = Rec.Spawns.Count;
            TransportersArrivalActionUtility.DropTravellingDropPods(new List<ActiveTransporterInfo> { SL.Pod(c) }, new IntVec3(55, 0, 95), Map);
            c.Event("pod-under-plateau-2", Spawned(podsFrom));
        });
        View(new IntVec3(60, 0, 95), 34f);
        Do(() => StartVideo("pod-plateau-ground-view", 2, ("aimed here", new IntVec3(55, 0, 95))));
        UntilLanded("the second pod aimed under the plateau lands");
        Hold(60);
        Do(StopVideo);
        Do(() =>
        {
            skyPodFrom = Rec.Spawns.Count;
            TransportersArrivalActionUtility.DropTravellingDropPods(new List<ActiveTransporterInfo> { SL.Pod(c) }, new IntVec3(100, 0, 160), Map);
            c.Event("pod-open-sky", Spawned(skyPodFrom));
        });
        View(new IntVec3(100, 0, 96), 28f);
        Do(() => StartVideo("pod-open-sky", 2, ("below the aimed cell", new IntVec3(100, 0, 96))));
        UntilLanded("the pod aimed at open sky lands");
        Hold(250);
        Do(StopVideo);
        Shot("pod-open-sky-landed");
    }

    protected override void Verify(Context c)
    {
        var plateau = Rec.Spawns.Take(skyPodFrom).ToList();
        var sky = Rec.Spawns.Skip(skyPodFrom).ToList();
        c.Event("pods", new { plateau = plateau.Select(s => s.cell.ToString() + " " + SL.Where(Map, s.cell)).ToArray(),
            sky = sky.Select(s => s.cell.ToString() + " " + SL.Where(Map, s.cell)).ToArray() });
        c.Check("transport pods aimed under the plateau land on the plateau",
            plateau.Count == 2 && plateau.All(s => SL.Plateau.Contains(s.cell)), plateau.Select(s => s.cell.ToString()).ToArray());
        c.Check("a transport pod aimed at open sky on the sky floor lands on the ground floor below it",
            sky.Count == 1 && SL.BandOf(Map, sky[0].cell) == 1
            && Math.Max(Math.Abs(sky[0].cell.x - 100), Math.Abs(sky[0].cell.z - 96)) <= 16, // the drop search's radius
            sky.Select(s => s.cell.ToString()).ToArray());
        var pods = Map.listerThings.ThingsOfDef(ThingDefOf.Steel).Select(t => t.Position).ToList();
        c.Event("steel-after", pods.Select(p => p.ToString() + " " + SL.Where(Map, p)).ToArray());
        c.Check("the pods' steel is on the plateau (two) and the ground (one)",
            pods.Count(p => SL.Plateau.Contains(p)) >= 2 && pods.Count(p => SL.BandOf(Map, p) == 1) >= 1, pods.Count);
    }
}

// ---------------------------------------------------------------------------------------------------------------------

public sealed class SkyLandingNeverBelowScenario : SkyLandingCase
{
    private readonly Dictionary<string, SL.Places> tallies = new Dictionary<string, SL.Places>();
    private Thing ladder;

    public override string Id => "aasb.sky-landing.never-below";
    public override string Intent => "No finder answers the basement, a gap or a covered cell; the spawn backstop moves bad incoming skyfallers";

    private SL.Places T(string name)
    {
        if (!tallies.TryGetValue(name, out var t))
            tallies[name] = t = new SL.Places();
        return t;
    }

    private void Finder(string name, int n, double seconds, Func<int, IntVec3> one)
    {
        Repeat(name, n, seconds, i => T(name).Add(Map, one(i)), (done, secs) =>
        {
            var t = T(name);
            Ctx.Event("finder", new { name, done, secs, t = t.Report() });
            Ctx.Check(name + ": no result in the basement, a gap or under a floor (" + done + " results)", t.Bad == 0 && done > 0, t.Report());
        });
    }

    private static readonly MethodInfo MeteorFind = AccessTools.Method(typeof(IncidentWorker_MeteoriteImpact), "TryFindCell");

    private static ThingDef Sf(string defName) => DefDatabase<ThingDef>.GetNamedSilentFail(defName) ?? ThingDefOf.MeteoriteIncoming;

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            RF.SetMode("AllFloors");
            SL.Build(c);
            Colonist(SL.ColonistAt);
            c.Event("skyfaller-defs", new[] { "WarpedObeliskIncoming", "LavaRockIncoming", "MeteoriteCraterIncoming" }
                .Select(d => d + "=" + (DefDatabase<ThingDef>.GetNamedSilentFail(d) != null)).ToArray());
        });
        IntVec3[] centres = { new IntVec3(150, 0, 30), new IntVec3(100, 0, 126), new IntVec3(45, 0, 95), new IntVec3(100, 0, 62) };
        Finder("RandomDropSpot", 5000, 40, i => DropCellFinder.RandomDropSpot(Map));
        Finder("TryFindDropSpotNear basement/gap/under-plateau centres", 5000, 40, i =>
            DropCellFinder.TryFindDropSpotNear(centres[i % centres.Length], Map, out IntVec3 r, false, i % 2 == 0) ? r : IntVec3.Invalid);
        Finder("TryFindDropSpotNear basement/gap/under-plateau centres, failure fallback included", 2000, 20, i =>
        {
            DropCellFinder.TryFindDropSpotNear(centres[i % centres.Length], Map, out IntVec3 r, false, i % 2 == 0);
            return r;
        });
        Finder("FindRaidDropCenterDistant", 5000, 60, i => DropCellFinder.FindRaidDropCenterDistant(Map, i % 2 == 0));
        Finder("TryFindSkyfallerCell meteorite", 5000, 40, i =>
        {
            var args = new object[] { null, Map };
            return (bool)MeteorFind.Invoke(null, args) ? (IntVec3)args[0] : IntVec3.Invalid;
        });
        Finder("TryFindSkyfallerCell ship chunk (whole-map near search)", 1000, 30, i =>
            CellFinderLoose.TryFindSkyfallerCell(ThingDefOf.ShipChunkIncoming, Map, ThingDefOf.ShipChunk.terrainAffordanceNeeded, out IntVec3 r, 10, Map.Center, 999999) ? r : IntVec3.Invalid);
        Finder("TryFindSkyfallerCell ship chunk (second chunk, near the plateau edge)", 1000, 20, i =>
            CellFinderLoose.TryFindSkyfallerCell(ThingDefOf.ShipChunkIncoming, Map, ThingDefOf.ShipChunk.terrainAffordanceNeeded, out IntVec3 r, 10, new IntVec3(45, 0, 134), 5) ? r : IntVec3.Invalid);
        Finder("TryFindSkyfallerCell obelisk", 1000, 20, i =>
            CellFinderLoose.TryFindSkyfallerCell(Sf("WarpedObeliskIncoming"), Map, TerrainAffordanceDefOf.Heavy, out IntVec3 r, 10, default, -1, true, false, false, false, true, true) ? r : IntVec3.Invalid);
        Finder("TryFindSkyfallerCell volcanic debris", 1000, 20, i =>
            CellFinderLoose.TryFindSkyfallerCell(Sf("LavaRockIncoming"), Map, TerrainAffordanceDefOf.Walkable, out IntVec3 r, 10, default, -1, true, false, false, false, true, true) ? r : IntVec3.Invalid);
        Finder("TryFindSkyfallerCell orbital debris", 1000, 20, i =>
            CellFinderLoose.TryFindSkyfallerCell(Sf("MeteoriteCraterIncoming"), Map, TerrainAffordanceDefOf.Light, out IntVec3 r, 10, default, -1, false, false, false, false, false) ? r : IntVec3.Invalid);
        Finder("FindSafeLandingSpot", 500, 40, i =>
            DropCellFinder.FindSafeLandingSpot(out IntVec3 r, null, Map) ? r : IntVec3.Invalid);
        Finder("FindSafeLandingSpot shuttle size", 300, 40, i =>
            DropCellFinder.FindSafeLandingSpot(out IntVec3 r, null, Map, 35, 15, 25, ThingDefOf.Shuttle.Size + new IntVec2(2, 2)) ? r : IntVec3.Invalid);
        Do(() =>
        {
            // The whole-map skyfaller search lands uniform columns: the plateau's share of results follows its share of
            // the floor plan (10 from the edge), not a whole floor's third.
            var bands = SL.Bands(Map);
            int cols = 0, plateauCols = 0;
            for (int x = 10; x < Map.Size.x - 10; x++)
                for (int z = 10; z < bands.bandHeight - 10; z++)
                {
                    cols++;
                    if (ABSkyLanding.HitBand(Map, bands, x, z) == 2 && SL.Plateau.Contains(new IntVec3(x, 0, 2 * SL.Slot + z)))
                        plateauCols++;
                }
            var debris = T("TryFindSkyfallerCell orbital debris");
            float want = plateauCols / (float)cols, got = debris.Get("plateau") / (float)(debris.Total - debris.Invalid);
            c.Event("column-share", new { cols, plateauCols, want, got });
            c.Check("whole-map skyfaller search: the plateau gets about its share of the floor plan (" + want.ToString("0.00") + "), got "
                + got.ToString("0.00"), Mathf.Abs(got - want) < 0.08f, new { want, got });

            // Reachable first: with no ladder to the plateau or the mountaintop, random drops keep to the colony's reach.
            var noLadder = T("RandomDropSpot");
            c.Check("random drops with no way up: none on the plateau or the mountaintop",
                noLadder.Get("plateau") + noLadder.Get("mountaintop") == 0, noLadder.Report());
            ladder = RF.Spawn(c, "AB2_LadderUp", SL.PlateauLadder);
            Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
            var withLadder = T("RandomDropSpot with a ladder up to the plateau");
            for (int i = 0; i < 3000; i++)
                withLadder.Add(Map, DropCellFinder.RandomDropSpot(Map));
            c.Event("finder", new { name = "RandomDropSpot with a ladder up to the plateau", done = 3000, t = withLadder.Report() });
            c.Check("random drops with a ladder up: some land on the plateau, none on the unreachable mountaintop, none bad",
                withLadder.Get("plateau") > 0 && withLadder.Get("mountaintop") == 0 && withLadder.Bad == 0, withLadder.Report());
            var conduitCell = SL.BuiltOn;

            // The backstop: incoming skyfallers spawned where nothing could fall.
            var cases = new (string name, IntVec3 at, string want)[]
            {
                ("basement room", new IntVec3(150, 0, 30), "ground"),
                ("gap", new IntVec3(100, 0, 126), "ground"),
                ("under the plateau", new IntVec3(45, 0, 95), "plateau"),
                ("open air", new IntVec3(100, 0, 160), "ground"),
                ("under the mountaintop (inside rock)", new IntVec3(160, 0, 108), "mountaintop"),
                ("control: plateau", new IntVec3(30, 0, 170), "plateau"),
                ("control: open ground", new IntVec3(90, 0, 96), "ground"),
                ("control: bare rooftop (open sky above)", new IntVec3(129, 0, 150), "rooftop"),
            };
            var rows = new List<object>();
            bool all = true;
            foreach (var k in cases)
            {
                int from = Rec.Spawns.Count;
                DropPodUtility.MakeDropPodAt(k.at, Map, SL.Pod(c, 5));
                var s = Rec.Spawns.Skip(from).FirstOrDefault();
                string where = s.thing != null ? SL.Where(Map, s.cell) : "none";
                bool control = k.name.StartsWith("control");
                bool ok = s.thing != null && where == k.want && (control ? s.cell == k.at : s.cell != k.at)
                    && (control || s.cell.Standable(Map));
                all &= ok;
                rows.Add(new { k.name, at = k.at.ToString(), cell = s.cell.ToString(), where, k.want, ok });
                s.thing?.Destroy();
            }
            c.Event("backstop", rows);
            c.Check("incoming pods spawned in the basement, a gap, under a floor or on open air are moved to a landing; good landings are not moved", all, rows);

            // A leaving pod is never moved, even under the plateau.
            var active = (ActiveTransporter)ThingMaker.MakeThing(ThingDefOf.ActiveDropPod);
            active.Contents = new ActiveTransporterInfo();
            var leaving = (FlyShipLeaving)SkyfallerMaker.MakeSkyfaller(ThingDefOf.DropPodLeaving, active);
            GenSpawn.Spawn(leaving, new IntVec3(45, 0, 95), Map);
            IntVec3 leftFrom = leaving.Position;
            leaving.Destroy();
            c.Event("leaving-pod", new { cell = leftFrom.ToString() });
            c.Check("a leaving pod under the plateau stays where it is", leftFrom == new IntVec3(45, 0, 95), leftFrom.ToString());

            // TryFindFooting (S4): steel dropped on open air over a ground-floor wall, with a standable basement cell
            // below the wall, stops on the ground floor.
            var steel = ThingMaker.MakeThing(ThingDefOf.Steel);
            steel.stackCount = 10;
            var footing = GenSpawn.Spawn(steel, new IntVec3(83, 0, 188), Map);
            c.Event("footing", new { cell = footing.Position.ToString(), where = SL.Where(Map, footing.Position),
                groundBelowStandable = new IntVec3(83, 0, 124).Standable(Map), basementBelowStandable = new IntVec3(83, 0, 60).Standable(Map) });
            c.Check("a thing placed on open air over a wall stops on the ground floor, not in the basement",
                SL.BandOf(Map, footing.Position) == 1 && !Map.terrainGrid.TerrainAt(footing.Position).passability.Equals(Traversability.Impassable)
                && new IntVec3(83, 0, 60).Standable(Map), footing.Position.ToString());
            footing.Destroy();
            ladder.Destroy();
        });
    }

    protected override void Verify(Context c)
    {
    }
}

// ---------------------------------------------------------------------------------------------------------------------

public sealed class SkyLandingFootprintsScenario : SkyLandingCase
{
    public override string Id => "aasb.sky-landing.footprints";
    public override string Intent => "Ship chunks and shuttles never straddle floors or hang over open air; the shuttle targeter refuses a covered spot and says why";

    private static bool OneFloorAllLandings(Map map, CellRect r)
    {
        var bands = SL.Bands(map);
        int b = -1;
        foreach (var x in r)
        {
            if (!x.InBounds(map) || !SL.Landing(map, x))
                return false;
            if (b < 0)
                b = bands.BandOf(x);
            else if (bands.BandOf(x) != b)
                return false;
        }
        return true;
    }

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            RF.SetMode("AllFloors");
            SL.Build(c);
            Colonist(SL.ColonistAt);
        });
        var chunk = new SL.Places();
        int chunkBad = 0;
        var near = new[] { Map.Center, new IntVec3(45, 0, 134), new IntVec3(70, 0, 160), new IntVec3(45, 0, 70), new IntVec3(100, 0, 126) };
        var nearDist = new[] { 999999, 5, 5, 5, 5 };
        Repeat("ship chunk cells", 3000, 40, i =>
        {
            int k = i % near.Length;
            if (CellFinderLoose.TryFindSkyfallerCell(ThingDefOf.ShipChunkIncoming, Map, ThingDefOf.ShipChunk.terrainAffordanceNeeded,
                    out IntVec3 r, 10, near[k], nearDist[k]))
            {
                chunk.Add(Map, r);
                if (!OneFloorAllLandings(Map, GenAdj.OccupiedRect(r, Rot4.North, ThingDefOf.ShipChunkIncoming.size)))
                    chunkBad++;
            }
            else
                chunk.Add(Map, IntVec3.Invalid);
        }, (n, s) =>
        {
            Ctx.Event("ship-chunk-cells", new { n, s, chunkBad, t = chunk.Report() });
            Ctx.Check("2x2 ship chunk cells: the whole footprint is landings on one floor", chunkBad == 0 && chunk.Total - chunk.Invalid > 0,
                new { chunkBad, t = chunk.Report() });
        });
        Do(() =>
        {
            // SkyfallerCanLandAt with a shuttle's size, over every 3rd cell of the map.
            IntVec2 size = ThingDefOf.Shuttle.Size;
            int yes = 0, bad = 0;
            var badCells = new List<string>();
            foreach (var x in Map.AllCells.Where(x => x.x % 3 == 0 && x.z % 3 == 0))
            {
                if (!DropCellFinder.SkyfallerCanLandAt(x, Map, size))
                    continue;
                yes++;
                if (!OneFloorAllLandings(Map, GenAdj.OccupiedRect(x, Rot4.North, size)))
                {
                    bad++;
                    if (badCells.Count < 10)
                        badCells.Add(x.ToString());
                }
            }
            c.Event("skyfaller-can-land-shuttle", new { yes, bad, badCells });
            c.Check("SkyfallerCanLandAt (shuttle size) never accepts a footprint off one floor's landings", yes > 0 && bad == 0, new { yes, bad, badCells });

            // A straddling anchor: half on the plateau, half over open air.
            IntVec3 straddle = new IntVec3(69, 0, 160);
            c.Check("SkyfallerCanLandAt refuses a shuttle half over the plateau's edge",
                !DropCellFinder.SkyfallerCanLandAt(straddle, Map, size));

            // The shuttle targeter's check.
            var spots = new (string name, IntVec3 at, bool accept, string reasonHas)[]
            {
                ("under the plateau", new IntVec3(45, 0, 95), false, "AB_ShuttleBlockedAbove".Translate()),
                ("under the floored rooftop", new IntVec3(124, 0, 83), false, null),
                ("on the plateau", new IntVec3(45, 0, 159), true, null),
                ("open ground", new IntVec3(110, 0, 105), true, null),
                ("half over the plateau's edge", new IntVec3(70, 0, 160), false, null),
                ("basement room", new IntVec3(150, 0, 30), false, null),
            };
            var rows = new List<object>();
            bool all = true;
            foreach (var s in spots)
            {
                AcceptanceReport rep = RoyalTitlePermitWorker_CallShuttle.ShuttleCanLandHere(s.at, Map);
                bool ok = rep.Accepted == s.accept && (s.reasonHas == null || (rep.Reason ?? "").Contains(s.reasonHas));
                all &= ok;
                rows.Add(new { s.name, at = s.at.ToString(), accepted = rep.Accepted, reason = rep.Reason, ok });
            }
            c.Event("shuttle-can-land-here", rows);
            c.Check("ShuttleCanLandHere refuses covered, straddling and basement spots (the plateau one with the new reason) and accepts the plateau and open ground", all, rows);
            var under = RoyalTitlePermitWorker_CallShuttle.ShuttleCanLandHere(new IntVec3(45, 0, 95), Map);
            Messages.Message(under.Reason, new LookTargets(new IntVec3(45, 0, 95), Map), MessageTypeDefOf.RejectInput, false);
        });
        View(new IntVec3(45, 0, 95), 30f);
        Do(() =>
        {
            var under = RoyalTitlePermitWorker_CallShuttle.ShuttleCanLandHere(new IntVec3(45, 0, 95), Map);
            Messages.Message(under.Reason, new LookTargets(new IntVec3(45, 0, 95), Map), MessageTypeDefOf.RejectInput, false);
            Point(new IntVec3(45, 0, 95));
        });
        Hold(10);
        Shot("shuttle-refused-under-plateau");
        Do(ReleaseMouse);
    }

    protected override void Verify(Context c)
    {
    }
}

// ---------------------------------------------------------------------------------------------------------------------

public sealed class SkyLandingRoofsScenario : SkyLandingCase
{
    private int punchFrom, noPunchFrom, flooredFrom, endFrom;

    public override string Id => "aasb.sky-landing.roofs";
    public override string Intent => "A bare rooftop is the room's roof (roof punch lands inside, no-punch lands outside); a floored rooftop is a floor";

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            RF.SetMode("AllFloors");
            SL.Build(c);
            Colonist(SL.ColonistAt);
            IntVec3 room = new IntVec3(129, 0, 86), roof = new IntVec3(129, 0, 150), floored = new IntVec3(124, 0, 146),
                shadow = new IntVec3(124, 0, 82), wallTop = new IntVec3(122, 0, 149);
            var gate = new
            {
                roomPunch = DropCellFinder.CanPhysicallyDropInto(room, Map, true),
                roomNoPunch = DropCellFinder.CanPhysicallyDropInto(room, Map, false),
                bareRooftop = DropCellFinder.CanPhysicallyDropInto(roof, Map, true),
                flooredRooftop = DropCellFinder.CanPhysicallyDropInto(floored, Map, true),
                roomUnderFlooredRooftop = DropCellFinder.CanPhysicallyDropInto(shadow, Map, true),
                wallTop = DropCellFinder.CanPhysicallyDropInto(wallTop, Map, true),
            };
            c.Event("drop-gate", gate);
            c.Check("CanPhysicallyDropInto: the room takes a roof-punching drop and refuses a no-punch one; the bare rooftop and wall top refuse; the floored rooftop takes it and the room cells under it refuse",
                gate.roomPunch && !gate.roomNoPunch && !gate.bareRooftop && gate.flooredRooftop && !gate.roomUnderFlooredRooftop && !gate.wallTop, gate);
            punchFrom = Rec.Spawns.Count;
            for (int i = 0; i < 6; i++)
                DropPodUtility.DropThingsNear(new IntVec3(129, 0, 86), Map, new[] { ThingMaker.MakeThing(ThingDefOf.Steel) }, canRoofPunch: true);
            noPunchFrom = Rec.Spawns.Count;
            for (int i = 0; i < 6; i++)
                DropPodUtility.DropThingsNear(new IntVec3(129, 0, 86), Map, new[] { ThingMaker.MakeThing(ThingDefOf.Steel) }, canRoofPunch: false);
            // Aimed at the rooftop itself: it is the room's roof, so the search starts in the room below.
            for (int i = 0; i < 4; i++)
                DropPodUtility.DropThingsNear(new IntVec3(129, 0, 150), Map, new[] { ThingMaker.MakeThing(ThingDefOf.Steel) }, canRoofPunch: false);
            flooredFrom = Rec.Spawns.Count;
            for (int i = 0; i < 4; i++)
                DropPodUtility.DropThingsNear(floored, Map, new[] { ThingMaker.MakeThing(ThingDefOf.Steel) }, canRoofPunch: true);
            endFrom = Rec.Spawns.Count;
            c.Event("pods", Spawned(punchFrom));
        });
        View(new IntVec3(127, 0, 85), 20f);
        Do(() => StartVideo("roof-punch-room", 2, ("room", new IntVec3(127, 0, 85))));
        UntilLanded("all pods land");
        Hold(60);
        Do(StopVideo);
        Shot("room-after-drops");
        View(new IntVec3(127, 0, 149), 20f);
        Shot("rooftop-after-drops");
    }

    protected override void Verify(Context c)
    {
        var punch = Rec.Spawns.Skip(punchFrom).Take(noPunchFrom - punchFrom).ToList();
        var noPunch = Rec.Spawns.Skip(noPunchFrom).Take(flooredFrom - noPunchFrom).ToList();
        var floored = Rec.Spawns.Skip(flooredFrom).Take(endFrom - flooredFrom).ToList();
        c.Check("roof-punching pods aimed at the room land inside the room (ground floor), never on the rooftop",
            punch.Count == 6 && punch.All(s => SL.Where(Map, s.cell) == "room"), punch.Select(s => s.cell + " " + SL.Where(Map, s.cell)).ToArray());
        c.Check("no-punch pods aimed at the room or its rooftop land on open ground outside it, never on the rooftop",
            noPunch.Count == 10 && noPunch.All(s => SL.Where(Map, s.cell) == "ground" && !s.cell.Roofed(Map)),
            noPunch.Select(s => s.cell + " " + SL.Where(Map, s.cell)).ToArray());
        c.Check("pods aimed at the floored rooftop land on it",
            floored.Count == 4 && floored.All(s => SL.Where(Map, s.cell) == "floored-rooftop"), floored.Select(s => s.cell + " " + SL.Where(Map, s.cell)).ToArray());
    }
}

// ---------------------------------------------------------------------------------------------------------------------

public sealed class SkyLandingIncidentsScenario : SkyLandingCase
{
    private int raidFrom;
    private readonly List<Pawn> raiders = new List<Pawn>();
    private IntVec3 plateauMeteor = IntVec3.Invalid;
    private int meteorFrom;

    public override string Id => "aasb.sky-landing.incidents";
    public override string Intent => "Real meteorite, ship chunk, resource pod and random-drop raid incidents: every skyfaller lands on a landing";

    private static readonly MethodInfo MeteorFind = AccessTools.Method(typeof(IncidentWorker_MeteoriteImpact), "TryFindCell");

    private bool Fire(string defName, IncidentParms parms)
    {
        var def = DefDatabase<IncidentDef>.GetNamed(defName);
        parms.target = Map;
        parms.forced = true;
        bool ok = def.Worker.TryExecute(parms);
        Ctx.Event("incident", new { defName, ok });
        return ok;
    }

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            RF.SetMode("AllFloors");
            SL.Build(c);
            colonist = Colonist(SL.ColonistAt);
            for (int i = 0; i < 8; i++)
                Fire("MeteoriteImpact", new IncidentParms());
            for (int i = 0; i < 4; i++)
                Fire("ShipChunkDrop", new IncidentParms());
            for (int i = 0; i < 6; i++)
                Fire("ResourcePodCrash", new IncidentParms());
            raidFrom = Rec.Spawns.Count;
            var before = new HashSet<Pawn>(Map.mapPawns.AllPawnsSpawned);
            Fire("RaidEnemy", new IncidentParms
            {
                faction = Hostile(), points = 300f, raidArrivalMode = PawnsArrivalModeDefOf.RandomDrop,
                raidStrategy = RaidStrategyDefOf.ImmediateAttack, podOpenDelay = 30,
            });
            c.Event("skyfallers", Spawned());
            ClearLetters();
        });
        UntilLanded("all incident skyfallers land", 4000);
        Until("the raiders leave their pods", () => Map.mapPawns.AllPawnsSpawned.Any(p => p.Faction == Hostile())
            && !Map.listerThings.ThingsOfDef(ThingDefOf.ActiveDropPod).Any(t => t is ActiveTransporter a
                && a.Contents?.innerContainer.Any(x => x is Pawn) == true), 4000);
        Do(() =>
        {
            foreach (var p in Map.mapPawns.AllPawnsSpawned.Where(p => p.Faction == Hostile()).ToList())
            {
                raiders.Add(p);
                Track(p);
            }
            c.Event("raiders", new { raiders = raiders.Select(p => p.Position.ToString() + " " + SL.Where(Map, p.Position)).ToArray(),
                pods = Map.listerThings.ThingsOfDef(ThingDefOf.ActiveDropPod).Select(t => t.Position.ToString()).ToArray(),
                allPawns = Map.mapPawns.AllPawnsSpawned.Select(p => p.LabelShort + "/" + p.Faction?.Name + "/" + p.Position).ToArray(),
                tick = Find.TickManager.TicksGame });
            Dismiss(raiders);
            ClearLetters();

            // One meteorite on the plateau, for the record: find a seed whose meteorite search picks the plateau, then
            // fire the real incident under that seed.
            meteorFrom = Rec.Spawns.Count;
            for (int seed = 1; seed < 400 && !plateauMeteor.IsValid; seed++)
            {
                Rand.PushState(seed);
                var args = new object[] { null, Map };
                bool found = (bool)MeteorFind.Invoke(null, args);
                Rand.PopState();
                if (!found || !SL.Plateau.Contains((IntVec3)args[0]))
                    continue;
                int from = Rec.Spawns.Count;
                Rand.PushState(seed);
                Fire("MeteoriteImpact", new IncidentParms());
                Rand.PopState();
                var s = Rec.Spawns.Skip(from).FirstOrDefault();
                if (s.thing != null && SL.Plateau.Contains(s.cell))
                    plateauMeteor = s.cell;
                c.Event("plateau-meteor", new { seed, predicted = args[0].ToString(), cell = s.cell.ToString() });
            }
        });
        View(plateauMeteor.IsValid ? plateauMeteor : new IntVec3(45, 0, 159), 34f);
        Do(() => StartVideo("meteorite-plateau", 2, ("meteorite", plateauMeteor)));
        UntilLanded("the plateau meteorite lands", 3000);
        Hold(90);
        Do(StopVideo);
        Shot("meteorite-on-plateau");
        Do(ClearLetters);
    }

    protected override void Verify(Context c)
    {
        var all = Rec.Spawns.ToList();
        var bad = all.Where(s => !SL.Landing(Map, s.cell)).Select(s => s.def + " " + s.cell + " " + SL.Where(Map, s.cell)).ToArray();
        var byDef = all.GroupBy(s => s.def).ToDictionary(g => g.Key, g => g.Count());
        var byPlace = all.GroupBy(s => SL.Where(Map, s.cell)).ToDictionary(g => g.Key, g => g.Count());
        c.Event("incident-landings", new { total = all.Count, byDef, byPlace, bad });
        c.Check("every incident skyfaller landed on a landing (no basement, gap, open air or covered cell)",
            all.Count > 10 && bad.Length == 0, new { total = all.Count, bad });
        c.Check("meteorites, ship chunks, resource pods and raid pods all fired",
            byDef.Keys.Any(k => k.Contains("Meteorite")) && byDef.Keys.Any(k => k.Contains("ShipChunk")) && byDef.Keys.Any(k => k.Contains("DropPod")),
            byDef);
        c.Check("the random-drop raid's pods landed (" + (all.Count - raidFrom) + " skyfallers after the raid)", raiders.Count > 0,
            raiders.Count);
        c.Check("a real meteorite landed on the plateau", plateauMeteor.IsValid, plateauMeteor.ToString());
    }
}

// ---------------------------------------------------------------------------------------------------------------------

public sealed class SkyLandingGroundOnlyScenario : SkyLandingCase
{
    private int podFrom;

    public override string Id => "aasb.sky-landing.ground-only";
    public override string Intent => "Ground floor only: every finder, re-base and backstop answers the ground floor";

    private static readonly MethodInfo MeteorFind = AccessTools.Method(typeof(IncidentWorker_MeteoriteImpact), "TryFindCell");

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            SL.Build(c);
            Colonist(SL.ColonistAt);
            RF.SetMode("GroundFloorOnly");
            var t = new Dictionary<string, SL.Places>
            {
                ["RandomDropSpot"] = new SL.Places(), ["TryFindDropSpotNear under plateau"] = new SL.Places(),
                ["meteorite cell"] = new SL.Places(), ["FindRaidDropCenterDistant"] = new SL.Places(),
                ["ship chunk cell"] = new SL.Places(),
            };
            for (int i = 0; i < 2000; i++)
                t["RandomDropSpot"].Add(Map, DropCellFinder.RandomDropSpot(Map));
            for (int i = 0; i < 500; i++)
                t["TryFindDropSpotNear under plateau"].Add(Map, DropCellFinder.TryFindDropSpotNear(new IntVec3(45, 0, 159), Map, out IntVec3 r, false, true) ? r : IntVec3.Invalid);
            for (int i = 0; i < 500; i++)
            {
                var args = new object[] { null, Map };
                t["meteorite cell"].Add(Map, (bool)MeteorFind.Invoke(null, args) ? (IntVec3)args[0] : IntVec3.Invalid);
            }
            for (int i = 0; i < 300; i++)
                t["FindRaidDropCenterDistant"].Add(Map, DropCellFinder.FindRaidDropCenterDistant(Map));
            for (int i = 0; i < 300; i++)
                t["ship chunk cell"].Add(Map, CellFinderLoose.TryFindSkyfallerCell(ThingDefOf.ShipChunkIncoming, Map,
                    ThingDefOf.ShipChunk.terrainAffordanceNeeded, out IntVec3 r, 10, Map.Center, 999999) ? r : IntVec3.Invalid);
            foreach (var kv in t)
            {
                var places = kv.Value;
                int ground = places.By.Where(p => p.Key == "ground" || p.Key.StartsWith("room") || p.Key == "under-plateau").Sum(p => p.Value);
                c.Event("finder", new { name = kv.Key, t = places.Report() });
                c.Check("ground floor only: " + kv.Key + " answers only ground-floor cells",
                    places.Total - places.Invalid > 0 && ground == places.Total - places.Invalid && places.Bad == 0, places.Report());
            }
            var bands = SL.Bands(Map);
            c.Check("ground floor only: a column under the plateau lands on the ground floor",
                ABSkyLanding.Resolve(Map, bands, new IntVec3(45, 0, 159)) == new IntVec3(45, 0, 95)
                && ABSkyLanding.IsLanding(Map, bands, new IntVec3(45, 0, 95)) && !ABSkyLanding.IsLanding(Map, bands, new IntVec3(45, 0, 159)));

            // Backstop: an incoming pod spawned on the plateau moves to the ground below.
            int from = Rec.Spawns.Count;
            DropPodUtility.MakeDropPodAt(new IntVec3(45, 0, 159), Map, SL.Pod(c, 5));
            var s = Rec.Spawns.Skip(from).First();
            c.Event("backstop", new { cell = s.cell.ToString(), where = SL.Where(Map, s.cell) });
            c.Check("ground floor only: a pod spawned on the plateau is moved to the ground below it", s.cell == new IntVec3(45, 0, 95), s.cell.ToString());
            s.thing.Destroy();

            var shuttle = RoyalTitlePermitWorker_CallShuttle.ShuttleCanLandHere(new IntVec3(45, 0, 159), Map);
            c.Event("shuttle-plateau", new { shuttle.Accepted, shuttle.Reason });
            c.Check("ground floor only: the shuttle targeter refuses the plateau",
                !shuttle.Accepted && (shuttle.Reason ?? "").Contains("AB_ShuttleNoLanding".Translate()), shuttle.Reason);

            // A real transport pod aimed at the plateau lands on the ground.
            podFrom = Rec.Spawns.Count;
            TransportersArrivalActionUtility.DropTravellingDropPods(new List<ActiveTransporterInfo> { SL.Pod(c) }, new IntVec3(45, 0, 159), Map);
        });
        View(new IntVec3(55, 0, 95), 34f);
        Do(() => StartVideo("ground-only-pod", 2, ("below the aimed cell", new IntVec3(45, 0, 95))));
        UntilLanded("the pod lands");
        Hold(60);
        Do(StopVideo);
        Do(() => RF.SetMode("AllFloors"));
    }

    protected override void Verify(Context c)
    {
        var pod = Rec.Spawns.Skip(podFrom).ToList();
        c.Check("ground floor only: a transport pod aimed at the plateau lands on the ground floor under it",
            pod.Count == 1 && SL.Where(Map, pod[0].cell) == "under-plateau", pod.Select(s => s.cell.ToString()).ToArray());
    }
}

// ---------------------------------------------------------------------------------------------------------------------

public sealed class SkyLandingVanillaScenario : SkyLandingCase
{
    public override string Id => "aasb.sky-landing.vanilla";
    public override string Intent => "Control on an ordinary map: the #66 patches change no finder result";
    public override FixtureProvider Fixture => new VanillaEdgesFixture();

    private static readonly string[] Ours =
    {
        "Patch_DropCellFinder_ABCanPhysicallyDropInto", "Patch_DropCellFinder_ABSkyfallerCanLandAt",
        "Patch_CellFinderLoose_ABSkyfallerCell", "Patch_CallShuttle_ABShuttleCanLandHere", "Patch_DropCellFinder_ABDropSpotNear",
        "Patch_DropCellFinder_ABRandomDropSpot", "Patch_GenSpawn_ABSkyfallerLanding",
    };

    private string Sample(int seed)
    {
        var sb = new StringBuilder();
        Rand.PushState(seed);
        try
        {
            for (int i = 0; i < 200; i++)
                sb.Append(DropCellFinder.RandomDropSpot(Map));
            for (int i = 0; i < 200; i++)
            {
                DropCellFinder.TryFindDropSpotNear(new IntVec3(30 + i % 40, 0, 50), Map, out IntVec3 r, false, i % 2 == 0);
                sb.Append(r);
            }
            for (int i = 0; i < 100; i++)
            {
                CellFinderLoose.TryFindSkyfallerCell(ThingDefOf.ShipChunkIncoming, Map, ThingDefOf.ShipChunk.terrainAffordanceNeeded, out IntVec3 r, 10, Map.Center, 999999);
                sb.Append(r);
                CellFinderLoose.TryFindSkyfallerCell(ThingDefOf.MeteoriteIncoming, Map, TerrainAffordanceDefOf.Light, out r);
                sb.Append(r);
            }
            for (int i = 0; i < 20; i++)
            {
                DropCellFinder.FindSafeLandingSpot(out IntVec3 r, null, Map);
                sb.Append(r);
            }
            for (int i = 0; i < 10; i++)
                sb.Append(DropCellFinder.FindRaidDropCenterDistant(Map));
            foreach (var x in Map.AllCells)
            {
                sb.Append(DropCellFinder.CanPhysicallyDropInto(x, Map, true) ? '1' : '0');
                if (x.x % 4 == 0 && x.z % 4 == 0)
                {
                    sb.Append(DropCellFinder.SkyfallerCanLandAt(x, Map, ThingDefOf.Shuttle.Size) ? '1' : '0');
                    sb.Append(RoyalTitlePermitWorker_CallShuttle.ShuttleCanLandHere(x, Map).Accepted ? '1' : '0');
                }
            }
            var info = SL.Pod(Ctx, 3);
            int from = Rec.Spawns.Count;
            DropPodUtility.MakeDropPodAt(new IntVec3(40, 0, 40), Map, info);
            var s = Rec.Spawns.Skip(from).First();
            sb.Append(s.cell);
            s.thing.Destroy();
        }
        finally
        {
            Rand.PopState();
        }
        return sb.ToString();
    }

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            c.Check("the control map is not banded", !ABBands.Banded(Map));
            Colonist(new IntVec3(50, 0, 50));
            string with = Sample(66066);
            var removed = new List<(MethodBase original, Patch patch, string kind)>();
            foreach (var original in Harmony.GetAllPatchedMethods().ToList())
            {
                var info = Harmony.GetPatchInfo(original);
                foreach (var p in info.Prefixes.Where(p => Ours.Contains(p.PatchMethod.DeclaringType.Name)))
                    removed.Add((original, p, "prefix"));
                foreach (var p in info.Postfixes.Where(p => Ours.Contains(p.PatchMethod.DeclaringType.Name)))
                    removed.Add((original, p, "postfix"));
            }
            foreach (var r in removed)
                new Harmony(r.patch.owner).Unpatch(r.original, r.patch.PatchMethod);
            string without;
            try
            {
                without = Sample(66066);
            }
            finally
            {
                foreach (var r in removed)
                {
                    var hm = new HarmonyMethod(r.patch.PatchMethod, r.patch.priority, r.patch.before, r.patch.after);
                    if (r.kind == "prefix")
                        new Harmony(r.patch.owner).Patch(r.original, prefix: hm);
                    else
                        new Harmony(r.patch.owner).Patch(r.original, postfix: hm);
                }
            }
            c.Event("vanilla-control", new { patches = removed.Select(r => r.patch.PatchMethod.DeclaringType.Name + "." + r.kind).ToArray(),
                with = RF.Hash(with), without = RF.Hash(without), length = with.Length });
            c.Check("all seven #66 patches were found and removed for the comparison", removed.Select(r => r.patch.PatchMethod.DeclaringType.Name).Distinct().Count() == Ours.Length,
                removed.Select(r => r.patch.PatchMethod.DeclaringType.Name).ToArray());
            c.Check("an ordinary map: every finder gives the same results with and without the #66 patches", with == without,
                new { with = RF.Hash(with), without = RF.Hash(without) });
        });
    }

    protected override void Verify(Context c)
    {
    }
}

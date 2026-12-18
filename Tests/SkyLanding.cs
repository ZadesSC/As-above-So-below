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
using RimWorld.QuestGen;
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
//                                 built-on rooftop, thin rock rooftop, wall top, mountaintop, basement and gap columns.
//                                 A real transport pod aimed under the plateau lands on the plateau; aimed at open sky on
//                                 the sky floor it lands on the ground below.
//   aasb.sky-landing.never-below  Thousands of results from each finder (RandomDropSpot, TryFindDropSpotNear from
//                                 basement, gap and under-plateau centres, FindRaidDropCenterDistant, TryFindSkyfallerCell
//                                 with each vanilla caller's parameters, FindSafeLandingSpot): none in the basement or a
//                                 gap, none with a floor above. Incoming skyfallers force-spawned in the basement, a gap,
//                                 under the plateau and on open air are moved; a leaving pod and good landings are not.
//                                 Random drops take columns in proportion, whatever the colony can reach. A thing dropped on open air over a wall stops on
//                                 the ground floor, not in the basement (TryFindFooting).
//   aasb.sky-landing.footprints   A 2x2 ship chunk and a shuttle never straddle floors or hang over open air;
//                                 ShuttleCanLandHere refuses a spot under the plateau and says why.
//   aasb.sky-landing.roofs        A bare rooftop is the room's roof: a roof-punching pod aimed at the room lands inside it,
//                                 a no-punch drop stops on the roof or other open ground. A floored rooftop is a
//                                 floor: a pod aimed at it lands on it.
//   aasb.sky-landing.incidents    Real meteorite, ship chunk, resource pod and random-drop raid incidents: every skyfaller
//                                 lands on a landing. One meteorite on the plateau (media).
//   aasb.sky-landing.ground-only  "Ground floor only": every finder and every re-base answers the ground floor, with
//                                 vanilla's rules there (#163).
//   aasb.sky-landing.vanilla      Control on an ordinary map: every patched finder gives the same results for a fixed
//                                 seed with and without the arrival patches.
//   aasb.sky-landing.skyfaller-search  TryFindSkyfallerCell keeps vanilla's near and not-edge searches on landed columns
//                                 (local radius, exhaustive pass, validator, out values, other mods' patches); nested
//                                 searches see no projection; real meteorite and ship chunk incidents, and no fit.
//   aasb.sky-landing.delivery-callers  Trade, quest reward, hostile and aid centre-drop callers keep their own drop rules;
//                                 real trade and reward cargo on a disconnected and a connected plateau, scarce and no fit.
//   aasb.sky-landing.direct-skyfallers  Skyfallers other than pods spawned directly: a covered or basement cell takes its
//                                 column's fall end with no neighbour, open air and blocked columns are kept, ground only
//                                 and gaps keep the older rule. Real crashed ship parts, shuttle arrivals (chosen,
//                                 explicit, open air, beacon zones with Royalty; the cell is settled before passengers
//                                 leave the world) and quest skyfallers, with named contents through impact; projected
//                                 shuttle footprints at a cliff edge and a blocked corner; samples of the ungated cell
//                                 choices (flying animals, mechanoid signal chunks, large buildings).
//   aasb.sky-landing.direct-vanilla / direct-legacy  The same backstop on an ordinary map (never moves) and on the legacy
//                                 four-row gap layout.
//   aasb.sky-landing.pod-permission  The roof permission each pod carries from its worker: group and specific-location
//                                 drops (no-punch first search, punching retry, random fallback; searches scripted),
//                                 trade, direct and transporter pods, independent pods created inside another pod's
//                                 creation, a pod def without hitRoof and ground floor only. Named cargo and the room roof
//                                 are read after release.
//   aasb.sky-landing.pod-permission-vanilla  The same callers on an ordinary map: vanilla pods, no flight state.
//   aasb.sky-landing.pod-placement  A pod keeps its caller's cell when the fall ends there (vanilla's random fallback on
//                                 shallow water or sandbags, a direct pod on water, an ordinary group drop); a moved
//                                 landing, a wall top, open air and a floor built during the fall are still handled by
//                                 geometry. A landing the mod picks must also take the cargo: a one-cell floor built over
//                                 water or dry ground during the fall, or there before the spawn, moves the pod; a two-cell
//                                 floor whose spare cell only takes the cargo by stacking keeps it. Spawn and impact cells,
//                                 the cargo stack itself and the map's steel total after release, and the air guard's counts.
//   aasb.sky-landing.pod-cargo  Room for the cargo on a landing the mod picks: two separate stacks share one partial
//                                 stack's room, a new stack takes a later one, 75 + 20 next to a stack of 35 with and without
//                                 a spare cell. With no landing that takes the cargo, a late redirect and a landing moved up
//                                 at spawn hold the pod intact in the air (through the final save and reload) until room
//                                 appears, then release it once and whole.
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
    public static readonly CellRect ThinRock = CellRect.FromLimits(85, 80, 87, 82); // raycast case only; top at z 144..146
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
            // Per-rock mountain top where the build has one (every landing site takes any mountain top).
            var mountainTop = DefDatabase<TerrainDef>.GetNamedSilentFail("AB_MountainTop_Granite") ?? c.Def<TerrainDef>("AB_MountainTop");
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
            // What ABSkySync derives for the room and mountain columns (read only, nothing is written; with no current top passed).
            var resolve = AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABSkySync"), "Resolve");
            var derived = new Dictionary<string, string>();
            foreach (var probe in new[] { new IntVec3(128, 0, 86), new IntVec3(122, 0, 85), new IntVec3(160, 0, 108) })
                derived[probe.ToString()] = ((TerrainDef)resolve.Invoke(null, resolve.GetParameters().Length == 2
                    ? new object[] { map, probe } : new object[] { map, probe, null }))?.defName;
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
        /// <summary>Whether each spawn cell was a landing when it spawned. A meteorite's own rock makes its cell an
        /// exposed wall afterwards (#163), so later checks read this.</summary>
        public readonly Dictionary<Skyfaller, bool> LandingAtSpawn = new Dictionary<Skyfaller, bool>();

        public static void Postfix(Thing __result)
        {
            if (Current != null && __result is Skyfaller s && !s.def.skyfaller.reversed)
            {
                Current.Spawns.Add((s.def.defName, s.Position, s));
                Current.LandingAtSpawn[s] = s.Map != null && Landing(s.Map, s.Position);
            }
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
            // A natural thin rock roof over granite on the ground floor; live sync gives the sky cells above the granite
            // thin rock rooftop (#68).
            var thinTop = DefDatabase<TerrainDef>.GetNamedSilentFail("AB_ThinRockRooftop_Granite");
            foreach (var cell in SL.ThinRock)
            {
                FloorEdgesFixture.Clear(Map, cell);
                FloorEdgesFixture.Clear(Map, cell + new IntVec3(0, 0, SL.Slot));
            }
            GenSpawn.Spawn(c.Def<ThingDef>("Granite"), new IntVec3(SL.ThinRock.minX, 0, SL.ThinRock.minZ), Map);
            foreach (var cell in SL.ThinRock)
                Map.roofGrid.SetRoof(cell, RoofDefOf.RoofRockThin);
            Map.roofCollapseBuffer.Clear();
            IntVec3 thinBelow = SL.ThinRock.CenterCell, thinAbove = thinBelow + new IntVec3(0, 0, SL.Slot);
            c.Check("the sky cell over the thin rock roof is a thin rock rooftop", thinAbove.GetTerrain(Map) == thinTop,
                thinAbove.GetTerrain(Map).defName);
            var probes = new (string name, IntVec3 cell, int hit, bool landing, IntVec3 resolve)[]
            {
                ("thin rock rooftop", thinAbove, 1, false, thinBelow),
                ("ground under thin rock rooftop", thinBelow, 1, true, thinBelow),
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
                // An exposed wall top is neither a landing nor a path (#163): the column stops there with no landing.
                ("wall top", new IntVec3(122, 0, 149), 2, false, new IntVec3(122, 0, 149)),
                ("wall under wall top", new IntVec3(122, 0, 85), 2, false, new IntVec3(122, 0, 149)),
                ("mountaintop", new IntVec3(160, 0, 172), 2, true, new IntVec3(160, 0, 172)),
                ("under mountaintop (thick roof)", new IntVec3(160, 0, 108), 2, false, new IntVec3(160, 0, 172)),
                ("basement room", new IntVec3(150, 0, 30), 1, false, new IntVec3(150, 0, 94)),
                // A gap row is its floor's top row. The fixture seals the ground floor's top row with rock, an exposed
                // wall, so this column is blocked at the sky floor (#163).
                ("gap above ground", new IntVec3(100, 0, 126), 2, false, new IntVec3(100, 0, 189)),
                ("gap above basement", new IntVec3(100, 0, 62), 2, false, new IntVec3(100, 0, 189)),
                ("gap above sky", new IntVec3(100, 0, 190), 2, false, new IntVec3(100, 0, 189)),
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
            c.Check("a bare thin rock rooftop counts as a roof", ABSkyLanding.IsBareRooftop(Map, thinAbove));
            // Resolve never answers a basement or gap cell, from any cell of the map. Only a blocked column (a wall top)
            // answers a cell that is not a landing.
            int resolveBad = 0, blocked = 0;
            foreach (var cell in Map.AllCells)
            {
                IntVec3 r = ABSkyLanding.Resolve(Map, bands, cell);
                bool lands = ABSkyTrace.Column(Map, bands, cell, true).Lands;
                if (!lands)
                    blocked++;
                if (bands.InGutter(r) || bands.BandOf(r) < bands.surfaceBand || ABSkyLanding.IsLanding(Map, bands, r) != lands)
                    resolveBad++;
            }
            c.Event("resolve-all-cells", new { cells = Map.cellIndices.NumGridCells, bad = resolveBad, blocked });
            c.Check("Resolve of every cell of the map is a landing unless its column is blocked, never a basement or gap cell",
                resolveBad == 0 && blocked > 0, new { resolveBad, blocked });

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
        // A failed search returns its re-based centre (vanilla). Successes must be landings; a failure's centre must be the
        // ground cell in the aimed column, never the basement or a gap. The gap centres' column is blocked by the
        // fixture's sealed top row (#163), so those calls fail on every build and return that wall cell.
        var failedOuts = new List<(IntVec3 aim, IntVec3 got)>();
        Finder("TryFindDropSpotNear basement/gap/under-plateau centres, failure fallback included", 2000, 20, i =>
        {
            IntVec3 aim = centres[i % centres.Length];
            if (DropCellFinder.TryFindDropSpotNear(aim, Map, out IntVec3 r, false, i % 2 == 0))
                return r;
            failedOuts.Add((aim, r));
            return IntVec3.Invalid;
        });
        Do(() =>
        {
            var bands = SL.Bands(Map);
            var wrong = failedOuts.Where(f => f.got != ABSkyTrace.OnBand(bands, f.aim, bands.surfaceBand)
                || ABSkyTrace.Column(Map, bands, f.aim, true).Lands).Select(f => f.aim + " -> " + f.got).Distinct().ToArray();
            Ctx.Event("failed-near-outs", new { count = failedOuts.Count, cells = failedOuts.Select(f => f.got.ToString()).Distinct().ToArray(), wrong });
            Ctx.Check("failed near searches only come from blocked columns and return that column's ground cell", wrong.Length == 0, wrong);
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

            // Random drops are not biased toward the colony's reach: each draw is a uniform column, so the plateau and
            // the unreachable mountaintop get their share of the columns whose landing passes vanilla's first pass.
            int legal = 0, plateauLegal = 0, mountainLegal = 0;
            for (int x = 0; x < Map.Size.x; x++)
                for (int z = 0; z < bands.bandHeight; z++)
                {
                    var r = ABSkyTrace.Column(Map, bands, x, z, true);
                    if (!r.Lands || !r.Cell.Standable(Map) || r.Cell.GetTerrain(Map).IsWater || r.Cell.Roofed(Map) || r.Cell.Fogged(Map))
                        continue;
                    legal++;
                    if (SL.Plateau.Contains(r.Cell))
                        plateauLegal++;
                    if (SL.MountainTop.Contains(r.Cell))
                        mountainLegal++;
                }
            float Share(SL.Places t, string k) => t.Get(k) / (float)(t.Total - t.Invalid);
            var noLadder = T("RandomDropSpot");
            float wantPlateau = plateauLegal / (float)legal, wantMountain = mountainLegal / (float)legal;
            var shares = new { legal, wantPlateau, wantMountain, plateau = Share(noLadder, "plateau"), mountaintop = Share(noLadder, "mountaintop") };
            c.Event("random-drop-share", shares);
            c.Check("random drops with no way up: the plateau and the unreachable mountaintop get their column share, none bad",
                wantPlateau > 0.05f && wantMountain > 0.01f && noLadder.Bad == 0 && noLadder.Invalid == 0
                && Mathf.Abs(shares.plateau - wantPlateau) < 0.03f && Mathf.Abs(shares.mountaintop - wantMountain) < 0.02f, shares);
            ladder = RF.Spawn(c, "AB2_LadderUp", SL.PlateauLadder);
            Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
            var withLadder = T("RandomDropSpot with a ladder up to the plateau");
            for (int i = 0; i < 3000; i++)
                withLadder.Add(Map, DropCellFinder.RandomDropSpot(Map));
            c.Event("finder", new { name = "RandomDropSpot with a ladder up to the plateau", done = 3000, t = withLadder.Report() });
            c.Check("random drops with a ladder up: reach does not change the plateau's share, none bad",
                Mathf.Abs(Share(withLadder, "plateau") - wantPlateau) < 0.035f && withLadder.Get("mountaintop") > 0 && withLadder.Bad == 0,
                withLadder.Report());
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
                ("bare constructed roof with punch permission", new IntVec3(129, 0, 150), "room"),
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
            c.Check("incoming pods use a valid landing, including the room below a punchable bare roof", all, rows);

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
    public override string Intent => "Punch-capable pods can land inside a room; other pods use exposed ground or rooftop";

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
            // The same no-punch rule applies when the aim starts at rooftop level.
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
        c.Check("no-punch pods aimed at the room or its rooftop land on an exposed surface",
            noPunch.Count == 10 && noPunch.All(s => (SL.Where(Map, s.cell) == "ground"
                || SL.Where(Map, s.cell) == "floored-rooftop" || SL.Rooftop.Contains(s.cell)) && !s.cell.Roofed(Map)),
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
        var bad = all.Where(s => !Rec.LandingAtSpawn[s.thing]).Select(s => s.def + " " + s.cell + " " + SL.Where(Map, s.cell)).ToArray();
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
                t["TryFindDropSpotNear under plateau"].Add(Map, DropCellFinder.TryFindDropSpotNear(new IntVec3(24, 0, 159), Map, out IntVec3 r, false, true) ? r : IntVec3.Invalid);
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
            // Ground only is vanilla targeting on the ground floor (#163): the floors above do not refuse a ground cell.
            c.Check("ground floor only: vanilla's rules accept the unroofed ground below a finished plateau",
                DropCellFinder.CanPhysicallyDropInto(new IntVec3(45, 0, 95), Map, true)
                && DropCellFinder.CanPhysicallyDropInto(new IntVec3(100, 0, 95), Map, true));

            // A pod spawned on the plateau is moved down its column to the ground floor.
            int from = Rec.Spawns.Count;
            DropPodUtility.MakeDropPodAt(new IntVec3(24, 0, 159), Map, SL.Pod(c, 5));
            var s = Rec.Spawns.Skip(from).First();
            c.Event("backstop", new { cell = s.cell.ToString(), where = SL.Where(Map, s.cell) });
            c.Check("ground floor only: a pod spawned on the plateau lands on the ground floor in its column",
                s.cell == new IntVec3(24, 0, 95), s.cell.ToString());
            s.thing.Destroy();

            var shuttle = RoyalTitlePermitWorker_CallShuttle.ShuttleCanLandHere(new IntVec3(45, 0, 159), Map);
            c.Event("shuttle-plateau", new { shuttle.Accepted, shuttle.Reason });
            c.Check("ground floor only: the shuttle targeter refuses the plateau",
                !shuttle.Accepted && (shuttle.Reason ?? "").Contains("AB_ShuttleNoLanding".Translate()), shuttle.Reason);

            // A real transport pod aimed at the plateau lands on the ground.
            podFrom = Rec.Spawns.Count;
            TransportersArrivalActionUtility.DropTravellingDropPods(new List<ActiveTransporterInfo> { SL.Pod(c) }, new IntVec3(24, 0, 159), Map);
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
        c.Check("ground floor only: a transport pod aimed at the plateau lands on the ground floor below it",
            pod.Count == 1 && SL.BandOf(Map, pod[0].cell) == 1 && Math.Max(Math.Abs(pod[0].cell.x - 24), Math.Abs(pod[0].cell.z - 95)) <= 16,
            pod.Select(s => s.cell + " " + SL.Where(Map, s.cell)).ToArray());
    }
}

public sealed class RandomDropSpotValidityScenario : SkyLandingCase
{
    public override string Id => "aasb.sky-landing.random-drop-validity";
    public override string Intent => "Random drops keep vanilla's two passes and budgets; on a stacked map each draw is a landed column";

    private static string[] Cells(IEnumerable<IntVec3> cells) => cells.Select(x => x.ToString()).ToArray();

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            SL.Build(c);
            var bands = SL.Bands(Map);
            var gravel = c.Def<TerrainDef>("Gravel");
            var open = CellRect.FromLimits(84, 92, 115, 106);
            var roofed = CellRect.FromLimits(84, 72, 115, 86);
            var water = CellRect.FromLimits(84, 110, 93, 114);
            foreach (IntVec3 cell in open.Cells.Concat(roofed.Cells).Concat(water.Cells))
            {
                FloorEdgesFixture.Clear(Map, cell);
                Map.terrainGrid.SetTerrain(cell, gravel);
                Map.roofGrid.SetRoof(cell, roofed.Contains(cell) ? RoofDefOf.RoofConstructed : null);
            }
            foreach (IntVec3 cell in water)
                Map.terrainGrid.SetTerrain(cell, c.Def<TerrainDef>("WaterShallow"));
            Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
            var whole = CellRect.WholeMap(Map);
            void Unfog(CellRect r) { foreach (IntVec3 cell in r) Map.fogGrid.Unfog(cell); }
            IntVec3[] Draw(int n, bool standableOnly = true) =>
                Enumerable.Range(0, n).Select(_ => DropCellFinder.RandomDropSpot(Map, standableOnly)).ToArray();

            // Ground floor only: vanilla's RandomDropSpot on the ground floor, untouched.
            RF.SetMode("GroundFloorOnly");
            Map.fogGrid.Refog(whole);
            Unfog(open);
            Unfog(roofed);
            Unfog(water);
            var first = Draw(40);
            c.Check("ground only: the first pass returns varied unroofed legal cells, never roofed or water",
                first.All(open.Contains) && first.Distinct().Count() > 20, Cells(first));
            Map.fogGrid.Refog(open);
            var second = Draw(40);
            c.Check("ground only: with no unroofed legal cell, the second pass relaxes only the roof",
                second.All(roofed.Contains) && second.All(x => x.Roofed(Map)), Cells(second));
            Map.fogGrid.Refog(roofed);
            var none = Draw(8, false);
            c.Check("ground only: allowing non-standable terrain still excludes water and fog, and the search fails",
                none.All(x => !x.IsValid), Cells(none));

            // Standability: the room's walls are the only unfogged cells (the door stays fogged).
            Map.fogGrid.Refog(whole);
            var walls = SL.RoomWalls.Cells.Where(x => !SL.Room.Contains(x) && x != SL.Door).ToList();
            foreach (IntVec3 cell in walls)
                Map.fogGrid.Unfog(cell);
            var standable = Draw(8);
            var any = Draw(16, false);
            c.Check("ground only: standableOnly refuses walls; without it a wall can be the answer",
                standable.All(x => !x.IsValid) && any.All(x => !x.IsValid || walls.Contains(x)) && any.Any(walls.Contains),
                new { standable = Cells(standable), any = Cells(any) });

            // A lone legal cell is found only when vanilla's 1000 draws hit it (about 8% per call): no exhaustive search.
            Map.fogGrid.Refog(whole);
            var rare = new IntVec3(100, 0, 99);
            Map.fogGrid.Unfog(rare);
            var lone = Draw(16);
            c.Event("lone-cell", new { rare = rare.ToString(), hits = lone.Count(x => x == rare), misses = lone.Count(x => !x.IsValid) });
            c.Check("ground only: a lone legal cell is not guaranteed; misses return Invalid",
                lone.All(x => x == rare || !x.IsValid) && lone.Any(x => !x.IsValid), Cells(lone));

            // All floors: each draw is a uniform column, landed by the trace; the predicate sees that landing.
            RF.SetMode("AllFloors");
            Map.fogGrid.Refog(whole);
            var under = CellRect.FromLimits(30, 90, 40, 100);
            var plateau = CellRect.FromLimits(30, 154, 40, 164);
            Unfog(under);
            foreach (IntVec3 cell in walls)
                Map.fogGrid.Unfog(cell);
            foreach (IntVec3 cell in SL.WallTops.Cells.Where(x => !SL.Rooftop.Contains(x)))
                Map.fogGrid.Unfog(cell);
            bool blockedWalls = walls.All(x => !ABSkyTrace.Column(Map, bands, x, true).Lands);
            var hidden = Draw(8, false);
            c.Check("all floors: blocked wall columns and ground under a fogged plateau are never answered",
                blockedWalls && hidden.All(x => !x.IsValid), new { blockedWalls, hidden = Cells(hidden) });
            Unfog(plateau);
            var up = Draw(40);
            bool same = up.All(x => x.IsValid && ABSkyTrace.Column(Map, bands, x, true) is var r && r.Lands && r.Cell == x);
            c.Check("all floors: the answer is the plateau cell the column lands on, never the ground beneath it",
                up.All(plateau.Contains) && same, Cells(up));

            // The second pass on a stacked map: the only legal cells are in the roofed room under a bare rooftop.
            Map.fogGrid.Refog(whole);
            Unfog(SL.Room);
            var room = Draw(24);
            var landed = room.Where(x => x.IsValid).ToArray();
            c.Event("room-fallback", new { cells = Cells(room), punches = landed.Select(x => ABSkyTrace.Column(Map, bands, x, true).Punches).ToArray() });
            c.Check("all floors: the roof fallback answers the punchable room below a bare rooftop, at the cell the drop reaches",
                landed.Length >= 20 && landed.All(x => SL.Room.Contains(x) && x.Roofed(Map)
                    && ABSkyTrace.Column(Map, bands, x, true) is var r && r.Lands && r.Cell == x && r.Punches > 0), Cells(room));
            Map.fogGrid.Refog(whole);
            var fogged = Draw(4, false);
            c.Check("all floors: an entirely fogged map fails like vanilla", fogged.All(x => !x.IsValid), Cells(fogged));
            Map.fogGrid.Unfog(SL.ColonistAt);
        });
    }

    protected override void Verify(Context c)
    {
    }
}

public sealed class SkyLandingLegacyGutterScenario : SkyLandingCase
{
    public override string Id => "aasb.sky-landing.legacy-gutters";
    public override string Intent => "Legacy band slots govern ray casting, pod placement and per-floor edges";
    public override FixtureProvider Fixture => new FloorEdgesFixture(3, 60);

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            RF.SetMode("AllFloors");
            SL.Build(c);
            var bands = SL.Bands(Map);
            var sky = new IntVec3(40, 0, 158);
            var gutter = new IntVec3(40, 0, 127);
            var edge = new IntVec3(40, 0, 187);
            var edgeLanding = ABSkyLanding.Resolve(Map, bands, gutter);
            c.Check("four-row legacy gutter never gives a landing or a random cell",
                bands.GutterRows == 4 && bands.InGutter(gutter) && !ABSkyLanding.IsLanding(Map, bands, gutter)
                && Enumerable.Range(0, 512).All(_ => !bands.InGutter(CellFinder.RandomCell(Map))));
            c.Check("gutter row clamps to the old playable edge before projecting",
                edge.OnEdge(Map) && !gutter.OnEdge(Map) && edgeLanding.z % bands.Slot == 59);
            try
            {
                foreach (string mode in new[] { "AllFloors", "GroundFloorOnly" })
                {
                    RF.SetMode(mode);
                    RaidSquare.Check(c, Map, "legacy four-row gutter, " + mode);
                }
            }
            finally
            {
                RF.SetMode("AllFloors");
            }
            DropPodUtility.MakeDropPodAt(bands.Translate(sky, 1), Map, SL.Pod(c));
        });
        UntilLanded("legacy-layout pod lands");
    }

    protected override void Verify(Context c)
    {
        c.Check("pod lands on the legacy layout plateau",
            Rec.Spawns.Count == 1 && SL.Plateau.Contains(Rec.Spawns[0].cell), Spawned());
    }
}

// ---------------------------------------------------------------------------------------------------------------------

public sealed class SkyLandingVanillaScenario : SkyLandingCase
{
    public override string Id => "aasb.sky-landing.vanilla";
    public override string Intent => "Control on an ordinary map: the arrival patches change no finder result";
    public override FixtureProvider Fixture => new VanillaEdgesFixture();

    private static readonly string[] Ours =
    {
        "Patch_DropCellFinder_ABCanPhysicallyDropInto", "Patch_DropCellFinder_ABSkyfallerCanLandAt",
        "Patch_CellFinderLoose_ABSkyfallerCell", "Patch_CallShuttle_ABShuttleCanLandHere", "Patch_DropCellFinder_ABDropSpotNear",
        "Patch_DropCellFinder_ABRandomDropSpot", "Patch_GenSpawn_ABSkyfallerLanding",
        "Patch_DropCellFinder_ABTradeDropSpot", "Patch_QuestPart_DropPods_ABDropSpot", "Patch_QuestNode_GetDropSpot_ABDropSpot",
        "Patch_DropCellFinder_ABRaidDropCenterClose",
    };

    private static readonly MethodInfo QuestPodSpot = AccessTools.Method(typeof(QuestPart_DropPods), "GetRandomDropSpot");
    private static readonly MethodInfo QuestNodeSpot = AccessTools.Method(typeof(RimWorld.QuestGen.QuestNode_GetDropSpot), "TryFindDropSpot");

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
            for (int i = 0; i < 40; i++)
            {
                sb.Append(DropCellFinder.TryFindRaidDropCenterClose(out IntVec3 r, Map, i % 2 == 0, i % 3 != 0, i % 4 != 0,
                    i % 5 == 0 ? 6 : -1)).Append(r);
            }
            for (int i = 0; i < 50; i++)
            {
                sb.Append(DropCellFinder.TradeDropSpot(Map));
                sb.Append((IntVec3)QuestPodSpot.Invoke(new QuestPart_DropPods { mapParent = Map.Parent }, null));
                var args = new object[] { Map, 10f, null };
                sb.Append((bool)QuestNodeSpot.Invoke(new RimWorld.QuestGen.QuestNode_GetDropSpot(), args)).Append(args[2]);
            }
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
                foreach (var p in info.Transpilers.Where(p => Ours.Contains(p.PatchMethod.DeclaringType.Name)))
                    removed.Add((original, p, "transpiler"));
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
                    else if (r.kind == "transpiler")
                        new Harmony(r.patch.owner).Patch(r.original, transpiler: hm);
                    else
                        new Harmony(r.patch.owner).Patch(r.original, postfix: hm);
                }
            }
            c.Event("vanilla-control", new { patches = removed.Select(r => r.patch.PatchMethod.DeclaringType.Name + "." + r.kind).ToArray(),
                with = RF.Hash(with), without = RF.Hash(without), length = with.Length });
            c.Check("all " + Ours.Length + " arrival patches were found and removed for the comparison", removed.Select(r => r.patch.PatchMethod.DeclaringType.Name).Distinct().Count() == Ours.Length,
                removed.Select(r => r.patch.PatchMethod.DeclaringType.Name).ToArray());
            c.Check("an ordinary map: every finder gives the same results with and without the arrival patches", with == without,
                new { with = RF.Hash(with), without = RF.Hash(without) });
        });
    }

    protected override void Verify(Context c)
    {
    }
}

// ---------------------------------------------------------------------------------------------------------------------
// Part 2 (P3): reach rules, the raid drop centre, mech clusters and the relay's visuals.

/// <summary>Helpers for the part 2 cases.</summary>
public static class SL2
{
    /// <summary>Column distance (x and row within the floor) between two cells, ignoring which floor they are on.</summary>
    public static int ColumnDistance(IntVec3 a, IntVec3 b) =>
        Math.Max(Math.Abs(a.x - b.x), Math.Abs(a.z % SL.Slot - b.z % SL.Slot));

    /// <summary>Run <paramref name="f"/> with the named patch classes removed, then put them back.</summary>
    public static T Without<T>(string[] names, Func<T> f)
    {
        var removed = new List<(MethodBase original, Patch patch, string kind)>();
        foreach (var original in Harmony.GetAllPatchedMethods().ToList())
        {
            var info = Harmony.GetPatchInfo(original);
            foreach (var p in info.Prefixes.Where(p => names.Contains(p.PatchMethod.DeclaringType.Name)))
                removed.Add((original, p, "prefix"));
            foreach (var p in info.Postfixes.Where(p => names.Contains(p.PatchMethod.DeclaringType.Name)))
                removed.Add((original, p, "postfix"));
            foreach (var p in info.Transpilers.Where(p => names.Contains(p.PatchMethod.DeclaringType.Name)))
                removed.Add((original, p, "transpiler"));
        }
        foreach (var r in removed)
            new Harmony(r.patch.owner).Unpatch(r.original, r.patch.PatchMethod);
        try
        {
            return f();
        }
        finally
        {
            foreach (var r in removed)
            {
                var hm = new HarmonyMethod(r.patch.PatchMethod, r.patch.priority, r.patch.before, r.patch.after);
                if (r.kind == "prefix")
                    new Harmony(r.patch.owner).Patch(r.original, prefix: hm);
                else if (r.kind == "transpiler")
                    new Harmony(r.patch.owner).Patch(r.original, transpiler: hm);
                else
                    new Harmony(r.patch.owner).Patch(r.original, postfix: hm);
            }
        }
    }

    /// <summary>Errors and warnings logged while it is attached.</summary>
    public sealed class LogWatch
    {
        public readonly List<string> Lines = new List<string>();
        private bool on;

        public void Start()
        {
            if (on)
                return;
            on = true;
            Application.logMessageReceived += Got;
        }

        public void Stop()
        {
            if (!on)
                return;
            on = false;
            Application.logMessageReceived -= Got;
        }

        private void Got(string condition, string stack, LogType type)
        {
            if ((type == LogType.Error || type == LogType.Exception || type == LogType.Warning) && Lines.Count < 40)
                Lines.Add(type + ": " + (condition.Length > 300 ? condition.Substring(0, 300) : condition));
        }
    }

    public static Faction Mechs(Context c)
    {
        var f = Faction.OfMechanoids;
        if (f != null)
            return f;
        f = FactionGenerator.NewGeneratedFaction(new FactionGeneratorParms(FactionDefOf.Mechanoid, default, true));
        Find.FactionManager.Add(f);
        c.Event("faction-created", new { def = "Mechanoid" });
        return Faction.OfMechanoids;
    }

    /// <summary>Remove every mechanoid thing and lord (so the runner's final save holds nothing unusual).</summary>
    public static int ClearMechs(Map map)
    {
        int n = 0;
        var mechs = Faction.OfMechanoids;
        if (mechs == null)
            return 0;
        foreach (var t in map.listerThings.AllThings.Where(t => t.Faction == mechs && t.Spawned).ToList())
        {
            n++;
            if (t is Pawn p)
                FloorEdgesFixture.Retire(p);
            else
                t.Destroy();
        }
        foreach (var lord in map.lordManager.lords.Where(l => l.faction == mechs).ToList())
            map.lordManager.RemoveLord(lord);
        return n;
    }
}

// ---------------------------------------------------------------------------------------------------------------------

public sealed class SkyLandingQuestDropSpotScenario : SkyLandingCase
{
    private const float MinEdgeDistance = 15f;
    private const int FinderSeed = 193;
    private static readonly MethodInfo Finder = AccessTools.Method(typeof(QuestNode_GetDropSpot), "TryFindDropSpot");

    public override string Id => "aasb.sky-landing.quest-drop-spot";
    public override string Intent => "The quest finder and slate only accept a landing the colony can reach";
    public override string EvidenceLevel => "direct-api";

    private (bool found, IntVec3 cell) FindSpot(QuestNode_GetDropSpot node)
    {
        var args = new object[] { Map, MinEdgeDistance, IntVec3.Invalid };
        Rand.PushState(FinderSeed);
        try
        {
            return ((bool)Finder.Invoke(node, args), (IntVec3)args[2]);
        }
        finally
        {
            Rand.PopState();
        }
    }

    private (bool accepted, bool stored, IntVec3 cell) TestSlate(QuestNode_GetDropSpot node)
    {
        var slate = new Slate();
        slate.Set("map", Map);
        Rand.PushState(FinderSeed);
        try
        {
            bool accepted = node.TestRun(slate);
            bool stored = slate.TryGet<IntVec3>("dropSpot", out var cell);
            return (accepted, stored, cell);
        }
        finally
        {
            Rand.PopState();
        }
    }

    private bool VanillaCell(IntVec3 cell) => cell.IsValid && cell.InBounds(Map)
        && cell.Standable(Map) && !cell.Roofed(Map) && !cell.Fogged(Map)
        && cell.DistanceToEdge(Map) >= MinEdgeDistance;

    protected override void Arrange(Context c) { }

    protected override void Verify(Context c)
    {
        RF.SetMode("AllFloors");
        RF.Sky(c, c.Def<TerrainDef>("Gravel"), SL.Plateau);
        Colonist(SL.PlateauLadder);
        var sealedGround = CellRect.FromLimits(107, 85, 129, 107);
        var granite = c.Def<ThingDef>("Granite");
        foreach (var cell in sealedGround.EdgeCells)
        {
            FloorEdgesFixture.Clear(Map, cell);
            GenSpawn.Spawn(granite, cell, Map);
        }
        Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
        var groundPocket = sealedGround.ContractedBy(1);
        Map.fogGrid.Refog(CellRect.WholeMap(Map));
        foreach (var cell in SL.UnderPlateau.Concat(SL.Plateau).Concat(groundPocket))
            Map.fogGrid.Unfog(cell);

        var node = new QuestNode_GetDropSpot { minDistanceFromEdge = MinEdgeDistance };
        var raw = SL2.Without(new[] { "Patch_QuestNode_GetDropSpot_ABDropSpot" }, () => FindSpot(node));
        bool Reachable(IntVec3 cell) => Map.reachability.CanReachColony(cell);
        bool Landing(IntVec3 cell) => VanillaCell(cell) && SL.Landing(Map, cell);
        var qualified = Map.AllCells.Where(Landing).ToList();
        int plateauLandings = qualified.Count(SL.Plateau.Contains);
        int groundLandings = qualified.Count(groundPocket.Contains);
        int reachableLandings = qualified.Count(Reachable);
        c.Check("vanilla returns a reachable raw cell below a plateau",
            raw.found && SL.UnderPlateau.Contains(raw.cell) && VanillaCell(raw.cell)
            && Reachable(raw.cell) && !SL.Landing(Map, raw.cell), raw.cell.ToString());
        c.Check("standable legal landings exist above and on disconnected ground, with none reachable",
            plateauLandings > 0 && groundLandings > 0 && reachableLandings == 0,
            new { plateauLandings, groundLandings, reachableLandings });

        var blocked = FindSpot(node);
        var rejected = TestSlate(node);
        c.Check("the quest finder reports failure with an invalid out cell when no reachable landing exists",
            !blocked.found && blocked.cell == IntVec3.Invalid,
            new { blocked.found, cell = blocked.cell.ToString(),
                legal = Landing(blocked.cell), reachable = blocked.cell.IsValid && Reachable(blocked.cell) });
        c.Check("a failed quest test leaves dropSpot absent from the slate",
            !rejected.accepted && !rejected.stored,
            new { rejected.accepted, rejected.stored, cell = rejected.cell.ToString() });

        Map.fogGrid.Refog(groundPocket);
        c.Check("refogging the pocket removes every legal ground landing",
            !qualified.Any(cell => SL.BandOf(Map, cell) == 1 && Landing(cell)));
        var noGround = FindSpot(node);
        c.Check("the quest finder never returns the raw covered cell as a fallback",
            !noGround.found && noGround.cell == IntVec3.Invalid,
            new { noGround.found, cell = noGround.cell.ToString() });

        // Reveal open ground next to the colony so the same finder can relocate its raw result.
        var openGround = CellRect.FromLimits(71, 77, 104, 113);
        foreach (var cell in openGround)
            Map.fogGrid.Unfog(cell);
        c.Check("the positive layout exposes reachable legal ground",
            openGround.Any(cell => Landing(cell) && Reachable(cell)));
        var found = FindSpot(node);
        var accepted = TestSlate(node);
        c.Check("the finder succeeds and the slate stores the same reachable landing",
            found.found && Landing(found.cell) && Reachable(found.cell)
            && accepted.accepted && accepted.stored && accepted.cell == found.cell,
            new { found.found, cell = found.cell.ToString(), accepted.accepted, accepted.stored,
                slateCell = accepted.cell.ToString() });
    }
}

public sealed class SkyLandingTradeReachScenario : SkyLandingCase
{
    // On the ground floor at the plateau's last column; the cell east of it is open ground, so vanilla picks this beacon
    // and searches around it - which the drop re-base moves up onto the plateau.
    public static readonly IntVec3 Beacon = new IntVec3(70, 0, 100);
    private int tradeFrom, questFrom;
    private TradeShip ship;

    public override string Id => "aasb.sky-landing.trade-reach";
    public override string Intent => "Trade drops and quest reward drops land where the colony can reach them; a real orbital trade delivers reachable silver";
    public override string[] RequiredDefs =>
        new[] { "AB2_LadderUp", "Granite", "Wall", "Door", "Steel", "PowerConduit", "Silver", "OrbitalTradeBeacon" };

    private static readonly MethodInfo QuestPodSpot = AccessTools.Method(typeof(QuestPart_DropPods), "GetRandomDropSpot");
    private static readonly MethodInfo QuestNodeSpot = AccessTools.Method(typeof(RimWorld.QuestGen.QuestNode_GetDropSpot), "TryFindDropSpot");

    private readonly List<IntVec3> last = new List<IntVec3>();

    private (SL.Places t, int unreachable, double msAvg, double msMax) Measure(string name, int n, Func<IntVec3> one)
    {
        var t = new SL.Places();
        last.Clear();
        int unreachable = 0;
        double total = 0, max = 0;
        for (int i = 0; i < n; i++)
        {
            var sw = Stopwatch.StartNew();
            IntVec3 r = one();
            double ms = sw.Elapsed.TotalMilliseconds;
            total += ms;
            max = Math.Max(max, ms);
            t.Add(Map, r);
            last.Add(r);
            if (r.IsValid && !Map.reachability.CanReachColony(r))
                unreachable++;
        }
        Ctx.Event("finder", new { name, n, unreachable, msAvg = total / n, msMax = max, t = t.Report() });
        return (t, unreachable, total / n, max);
    }

    private IntVec3 QuestPod()
    {
        var part = new QuestPart_DropPods { mapParent = Map.Parent };
        return (IntVec3)QuestPodSpot.Invoke(part, null);
    }

    private IntVec3 QuestNode()
    {
        var node = new RimWorld.QuestGen.QuestNode_GetDropSpot();
        var args = new object[] { Map, 10f, null };
        return (bool)QuestNodeSpot.Invoke(node, args) ? (IntVec3)args[2] : IntVec3.Invalid;
    }

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            RF.SetMode("AllFloors");
            SL.Build(c);
            colonist = Colonist(SL.ColonistAt);
            RF.Spawn(c, "OrbitalTradeBeacon", Beacon);
            Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
            c.Event("beacon", new { at = Beacon.ToString(), where = SL.Where(Map, Beacon), landingAbove = ABSkyLanding.Resolve(Map, SL.Bands(Map), Beacon).ToString() });

            // Without the reach rule (the P2 build's behaviour): trade drops by the beacon land on the plateau.
            var before = SL2.Without(new[] { "Patch_DropCellFinder_ABTradeDropSpot" }, () => Measure("TradeDropSpot, reach rule removed", 100, () => DropCellFinder.TradeDropSpot(Map)));
            c.Check("control: without the reach rule, trade drops by a beacon under the plateau's edge land on the unreachable plateau",
                before.t.Get("plateau") > 0, before.t.Report());

            var trade = Measure("TradeDropSpot, no way up", 500, () => DropCellFinder.TradeDropSpot(Map));
            var near = last.Where(x => x.IsValid).Select(x => SL2.ColumnDistance(x, Beacon)).OrderBy(d => d).ToList();
            var nearReport = new { median = near[near.Count / 2], p90 = near[near.Count * 9 / 10], max = near[near.Count - 1] };
            c.Event("trade-distance-from-beacon", nearReport);
            c.Check("trade drops moved off the plateau stay near the beacon's column (90% within 20 columns)", nearReport.p90 <= 20, nearReport);
            var pods = Measure("QuestPart_DropPods.GetRandomDropSpot, no way up", 500, QuestPod);
            var node = Measure("QuestNode_GetDropSpot.TryFindDropSpot, no way up", 500, QuestNode);
            foreach (var (name, m) in new[] { ("trade drops", trade), ("quest reward pods", pods), ("quest drop spots", node) })
                c.Check(name + " with no way up: none on the plateau or mountaintop, every one a landing the colony can reach",
                    m.t.Get("plateau") + m.t.Get("mountaintop") == 0 && m.t.Bad == 0 && m.unreachable == 0 && m.t.Invalid == 0,
                    new { t = m.t.Report(), m.unreachable });
            var roof = new IntVec3(124, 0, 146);
            c.Event("rooftop-reach", new { colony = Map.reachability.CanReachColony(roof), colonist = colonist.CanReach(roof, PathEndMode.OnCell, Danger.Deadly),
                edge = Map.reachability.CanReachBiggestMapEdgeDistrict(roof) });

            var ladder = RF.Spawn(c, "AB2_LadderUp", SL.PlateauLadder);
            Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
            var tradeL = Measure("TradeDropSpot, ladder up", 500, () => DropCellFinder.TradeDropSpot(Map));
            var podsL = Measure("QuestPart_DropPods.GetRandomDropSpot, ladder up", 500, QuestPod);
            var nodeL = Measure("QuestNode_GetDropSpot.TryFindDropSpot, ladder up", 500, QuestNode);
            c.Check("with a ladder up: trade drops by the beacon land on the plateau, now reachable",
                tradeL.t.Get("plateau") > 0 && tradeL.unreachable == 0 && tradeL.t.Bad == 0, tradeL.t.Report());
            c.Check("with a ladder up: some quest reward drops land on the plateau, none unreachable or bad",
                podsL.t.Get("plateau") > 0 && nodeL.t.Get("plateau") > 0 && podsL.unreachable + nodeL.unreachable == 0 && podsL.t.Bad + nodeL.t.Bad == 0,
                new { pods = podsL.t.Report(), node = nodeL.t.Report() });
            c.Event("reach-cost", new { trade = new { trade.msAvg, trade.msMax }, pods = new { pods.msAvg, pods.msMax }, node = new { node.msAvg, node.msMax } });
            ladder.Destroy();
            Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();

            // A real orbital trade: the trader's goods come down by the vanilla delivery.
            var kind = DefDatabase<TraderKindDef>.AllDefs.First(d => d.orbital);
            ship = new TradeShip(kind);
            Map.passingShipManager.AddShip(ship);
            var silver = ThingMaker.MakeThing(ThingDefOf.Silver);
            silver.stackCount = 300;
            tradeFrom = Rec.Spawns.Count;
            ship.GiveSoldThingToPlayer(silver, 300, colonist);
            c.Event("trade-pod", Spawned(tradeFrom));
            ClearLetters();
        });
        View(new IntVec3(70, 0, 105), 30f);
        Do(() => StartVideo("trade-drop", 2, ("beacon", Beacon)));
        UntilLanded("the trade pod lands");
        Until("the silver is out of the pod", () => Map.listerThings.ThingsOfDef(ThingDefOf.Silver).Any(t => t.Spawned && t.stackCount == 300), 1500);
        Hold(60);
        Do(StopVideo);
        Shot("trade-drop-landed");
        View(new IntVec3(60, 0, 160), 30f);
        Shot("trade-drop-plateau-empty");
        Do(() =>
        {
            Map.passingShipManager.RemoveShip(ship);
            questFrom = Rec.Spawns.Count;
            var reward = new QuestPart_DropPods
            {
                mapParent = Map.Parent,
                quest = new Quest { root = new QuestScriptDef() },
                inSignal = "aasb.quest-reward",
                sendStandardLetter = false,
            };
            reward.thingDefs.Add(new ThingDefCountClass(ThingDefOf.Gold, 37));
            reward.Notify_QuestSignalReceived(new Signal(reward.inSignal));
        });
        UntilLanded("the quest reward pod lands");
        Until("the gold is out of its pod", () => Map.listerThings.ThingsOfDef(ThingDefOf.Gold).Any(t => t.Spawned && t.stackCount == 37), 1500);
    }

    protected override void Verify(Context c)
    {
        var pod = Rec.Spawns.Skip(tradeFrom).Take(questFrom - tradeFrom).ToList();
        var silver = Map.listerThings.ThingsOfDef(ThingDefOf.Silver).Where(t => t.stackCount == 300).ToList();
        var where = silver.Select(t => t.Position + " " + SL.Where(Map, t.Position)).ToArray();
        c.Event("trade-silver", new { pod = pod.Select(s => s.cell + " " + SL.Where(Map, s.cell)).ToArray(), silver = where });
        c.Check("a real orbital trade delivers its silver where the colonist can reach it, not on the plateau",
            pod.Count == 1 && silver.Count == 1 && !SL.Plateau.Contains(silver[0].Position)
            && colonist.CanReach(silver[0], PathEndMode.Touch, Danger.Deadly), where);
        var rewards = Map.listerThings.ThingsOfDef(ThingDefOf.Gold).Where(t => t.stackCount == 37).ToList();
        var questCells = Rec.Spawns.Skip(questFrom).Select(s => s.cell).ToList();
        c.Check("a random quest reward signal delivers its gold within reach",
            questCells.Count == 1 && rewards.Count == 1 && !SL.Plateau.Contains(rewards[0].Position)
            && colonist.CanReach(rewards[0], PathEndMode.Touch, Danger.Deadly),
            new { pods = questCells.Select(s => s.ToString()).ToArray(),
                gold = rewards.Select(t => t.Position + " " + SL.Where(Map, t.Position)).ToArray() });
    }
}

// ---------------------------------------------------------------------------------------------------------------------

/// <summary>What one real raid trigger did: the branches it reached, the pawns it generated, the pods that carry them,
/// the letters it sent, and where each named raider first stood.</summary>
public sealed class RaidRun
{
    public readonly string Name;
    public IncidentParms Parms;
    public bool Ok;
    public string ModeAtLaunch, ModeAfter;
    public bool RequireColonists;
    public int FreeColonists;
    public readonly List<string> Trace = new List<string>();
    public readonly List<object> Centres = new List<object>();
    public readonly List<Pawn> Pawns = new List<Pawn>();
    /// <summary>Every pawn the raid's group maker returned.</summary>
    public readonly List<Pawn> Generated = new List<Pawn>();
    /// <summary>Every pawn inside one of the raid's pods when the pod spawned.</summary>
    public readonly HashSet<Pawn> PodPawns = new HashSet<Pawn>();
    public readonly List<DropPodIncoming> Pods = new List<DropPodIncoming>();
    public readonly Dictionary<DropPodIncoming, object> PodAtSpawn = new Dictionary<DropPodIncoming, object>();
    public readonly Dictionary<DropPodIncoming, bool> PodLandingAtSpawn = new Dictionary<DropPodIncoming, bool>();
    public readonly Dictionary<DropPodIncoming, RoofDef> PodRoofAtSpawn = new Dictionary<DropPodIncoming, RoofDef>();
    public readonly Dictionary<DropPodIncoming, IntVec3> PodImpact = new Dictionary<DropPodIncoming, IntVec3>();
    public readonly Dictionary<DropPodIncoming, string> PodRoofAfter = new Dictionary<DropPodIncoming, string>();
    public readonly Dictionary<Pawn, object> FirstStood = new Dictionary<Pawn, object>();
    public readonly Dictionary<Pawn, bool> FirstLanding = new Dictionary<Pawn, bool>();
    public readonly Dictionary<Pawn, bool> FirstReach = new Dictionary<Pawn, bool>();
    public readonly List<object> Lords = new List<object>();
    public readonly List<string> LordJobs = new List<string>();
    public readonly Dictionary<DropPodIncoming, IntVec3> PodSpawnCell = new Dictionary<DropPodIncoming, IntVec3>();
    public bool LordsAtLaunch;
    public bool LetterTargets;
    public int Letters;

    public RaidRun(string name)
    {
        Name = name;
    }

    public bool Fired => Ok && Pawns.Count > 0 && Pods.Count > 0;

    public bool AllPodsDown => Pods.All(p => !p.Spawned);

    public bool AllPawnsOut => Pawns.All(p => p.Dead || FirstStood.ContainsKey(p));

    public object Report() => new
    {
        name = Name, ok = Ok, modeAtLaunch = ModeAtLaunch, modeAfter = ModeAfter, requireColonists = RequireColonists,
        freeColonists = FreeColonists, trace = Trace, centres = Centres, spawnCenter = Parms?.spawnCenter.ToString(),
        pawns = Pawns.Select(p => p.ThingID + " " + p.LabelShort).ToArray(),
        pods = Pods.Select(p => PodAtSpawn.TryGetValue(p, out var o) ? o : null).ToArray(),
        lords = Lords, letters = Letters, letterTargets = LetterTargets,
    };
}

/// <summary>Probes on the raid incident's branches (vanilla IncidentWorker_Raid.TryGenerateRaidInfo order) so a trigger
/// that returns false says where it stopped. Installed only by the raid-centre case.</summary>
public static class RaidProbe
{
    public static RaidRun Current;
    public static Func<IntVec3, object> Describe;

    public static void Install(Harmony h)
    {
        h.Patch(AccessTools.Method(typeof(IncidentWorker_RaidEnemy), "TryResolveRaidFaction"),
            postfix: new HarmonyMethod(typeof(RaidProbe), nameof(FactionResolved)));
        foreach (Type t in typeof(PawnsArrivalModeWorker).AllSubclassesNonAbstract())
        {
            MethodInfo resolve = AccessTools.DeclaredMethod(t, nameof(PawnsArrivalModeWorker.TryResolveRaidSpawnCenter));
            if (resolve != null)
                h.Patch(resolve, postfix: new HarmonyMethod(typeof(RaidProbe), nameof(Resolve)));
            MethodInfo arrive = AccessTools.DeclaredMethod(t, nameof(PawnsArrivalModeWorker.Arrive));
            if (arrive != null)
                h.Patch(arrive, postfix: new HarmonyMethod(typeof(RaidProbe), nameof(Arrive)));
        }
        h.Patch(AccessTools.Method(typeof(PawnGroupKindWorker), nameof(PawnGroupKindWorker.GeneratePawns),
                new[] { typeof(PawnGroupMakerParms), typeof(PawnGroupMaker), typeof(bool) }),
            postfix: new HarmonyMethod(typeof(RaidProbe), nameof(Generated)));
        h.Patch(AccessTools.Method(typeof(DropCellFinder), nameof(DropCellFinder.TryFindRaidDropCenterClose)),
            postfix: new HarmonyMethod(typeof(RaidProbe), nameof(Centre)) { priority = Priority.Last });
        h.Patch(AccessTools.Method(typeof(IncidentWorker_Raid), nameof(IncidentWorker_Raid.TryGenerateRaidInfo)),
            postfix: new HarmonyMethod(typeof(RaidProbe), nameof(Info)));
    }

    private static void FactionResolved(bool __result, IncidentParms parms) =>
        Current?.Trace.Add("faction " + __result + " " + parms.faction?.Name + " hostile=" + parms.faction?.HostileTo(RimWorld.Faction.OfPlayer));

    private static void Resolve(object __instance, bool __result, IncidentParms parms) =>
        Current?.Trace.Add("centre " + __instance.GetType().Name + " " + __result + " mode=" + parms.raidArrivalMode?.defName
            + " c=" + parms.spawnCenter);

    private static void Arrive(object __instance, List<Pawn> pawns)
    {
        if (Current == null)
            return;
        Current.Trace.Add("arrive " + __instance.GetType().Name + " " + pawns.Count);
        Current.Pawns.AddRange(pawns.Where(p => !Current.Pawns.Contains(p)));
    }

    private static void Generated(List<Pawn> __result)
    {
        if (Current == null)
            return;
        Current.Trace.Add("generated " + (__result?.Count ?? -1));
        if (__result != null)
            Current.Generated.AddRange(__result);
    }

    private static void Info(bool __result) => Current?.Trace.Add("raid-info " + __result);

    private static void Centre(bool __result, ref IntVec3 spot, bool canRoofPunch, bool allowIndoors, bool closeWalk, int maxRadius)
    {
        if (Current == null)
            return;
        Current.Trace.Add("close-centre " + __result + " " + spot);
        Current.Centres.Add(new { ok = __result, canRoofPunch, allowIndoors, closeWalk, maxRadius, at = Describe?.Invoke(spot) });
    }
}

/// <summary>The raid centre's square candidate drawn straight from the patch's helper with vanilla's arguments (no
/// validator, 50 tries), so every draw comes back. Rows are read within a floor; a draw off the map is vanilla's
/// one-past-the-end cell, which the gate refuses.</summary>
public static class RaidSquare
{
    private static MethodInfo Helper => AccessTools.Method(
        AccessTools.TypeByName("AsAboveSoBelow.Patch_DropCellFinder_ABRaidDropCenterClose"), "LandedNear");

    public sealed class Rows
    {
        public int Draws, OffMap, Gutter, OutsideWindow;
        public int[] PerRow;
        public object Report(int lo, int hi) => new
        {
            Draws, OffMap, Gutter, OutsideWindow, window = lo + ".." + hi,
            perRow = PerRow.Select((n, row) => (n, row)).Where(t => t.n > 0).Select(t => t.row + ":" + t.n).ToArray(),
        };
    }

    /// <summary><paramref name="n"/> draws around <paramref name="root"/>, counted by row within a floor.</summary>
    public static Rows Draw(Map map, IntVec3 root, int squareRadius, int n, int seed, int windowLo, int windowHi)
    {
        var bands = ABBands.CompOf(map);
        var rows = new Rows { PerRow = new int[bands.bandHeight] };
        MethodInfo helper = Helper;
        Rand.PushState(seed);
        try
        {
            for (int i = 0; i < n; i++)
            {
                var args = new object[] { root, map, squareRadius, null, null, 50, true };
                helper.Invoke(null, args);
                var cell = (IntVec3)args[4];
                rows.Draws++;
                if (!cell.InBounds(map))
                    rows.OffMap++;
                else if (bands.InGutter(cell))
                    rows.Gutter++;
                else
                {
                    int row = cell.z % bands.Slot;
                    rows.PerRow[row]++;
                    if (row < windowLo || row > windowHi)
                        rows.OutsideWindow++;
                }
            }
        }
        finally
        {
            Rand.PopState();
        }
        return rows;
    }

    /// <summary>Radius 3 (square half-width 9) at both ends of the ground floor stays in that floor's rows; one past the
    /// last row is off the map. Radius 40 spreads evenly over the rows: no gutter row adds weight to the last one.</summary>
    public static void Check(Context c, Map map, string label)
    {
        var bands = ABBands.CompOf(map);
        int baseZ = bands.surfaceBand * bands.Slot;
        int last = bands.bandHeight - 1;
        var bottom = Draw(map, new IntVec3(100, 0, baseZ + 1), 9, 2000, 1631, 0, 10);
        c.Event("raid-square-" + label + "-bottom", bottom.Report(0, 10));
        c.Check(label + ": radius 3 at the floor's first row draws only rows 0..10 of that floor, none across the seam",
            bottom.OutsideWindow == 0 && bottom.Gutter == 0 && bottom.OffMap == 0 && bottom.PerRow[0] > 0 && bottom.PerRow[10] > 0,
            bottom.Report(0, 10));
        int lo = last - 1 - 9;
        var top = Draw(map, new IntVec3(100, 0, baseZ + last - 1), 9, 2000, 1632, lo, last);
        c.Event("raid-square-" + label + "-top", top.Report(lo, last));
        c.Check(label + ": radius 3 at the floor's last rows draws only that floor's rows, and one past the last row is off the map",
            top.OutsideWindow == 0 && top.Gutter == 0 && top.OffMap > 0 && top.PerRow[lo] > 0 && top.PerRow[last] > 0,
            top.Report(lo, last));
        var wide = Draw(map, new IntVec3(100, 0, baseZ + 30), 40 * 40, 6000, 1633, 0, last);
        double mean = wide.PerRow.Take(last).Average();
        var report = new { mean, first = wide.PerRow[0], lastRow = wide.PerRow[last], gutterRows = bands.GutterRows, rows = wide.Report(0, last) };
        c.Event("raid-square-" + label + "-wide", report);
        c.Check(label + ": radius 40 draws every row about equally; the last row carries no gutter rows' weight",
            wide.Gutter == 0 && wide.PerRow[last] < mean * 1.6 && wide.PerRow[0] < mean * 1.6 && wide.PerRow.All(n => n > mean * 0.5),
            report);
    }
}

// ---------------------------------------------------------------------------------------------------------------------

public sealed class SkyLandingRaidCentreScenario : SkyLandingCase
{
    public static readonly IntVec3[] Colony = { new IntVec3(145, 0, 30), new IntVec3(155, 0, 34) };
    public static readonly IntVec3[] RoomColony = { new IntVec3(129, 0, 87), new IntVec3(129, 0, 83) };
    public static readonly IntVec3[] UnderPlateauColony = { new IntVec3(45, 0, 95), new IntVec3(50, 0, 100) };
    public static readonly IntVec3 BasementLadder = new IntVec3(142, 0, 22); // up to (142, 86)
    private readonly List<Pawn> colonists = new List<Pawn>();
    private readonly RaidRun basement = new RaidRun("basement centre drop");
    private readonly RaidRun room = new RaidRun("roofed room centre drop");
    private readonly RaidRun aimed = new RaidRun("aimed under the plateau");
    private readonly RaidRun fog = new RaidRun("random drop, fogged ground");
    private Harmony probes;
    private readonly PhasedLog watch = new PhasedLog();
    private readonly HashSet<int> refogged = new HashSet<int>();

    public override string Id => "aasb.sky-landing.raid-centre";
    public override string Intent =>
        "The close raid centre keeps vanilla's search with each candidate on its column's landing: a basement colony gets the ground above it, a roofed room is punched or roofed over by permission, no fit keeps vanilla's failure";

    /// <summary>Raider lords and AI after landing are a separate window: warnings there are reported, not counted as
    /// a failed drop.</summary>
    private sealed class PhasedLog
    {
        /// <summary>The first lines, for the report. Counts below cover every line.</summary>
        public readonly List<string> Lines = new List<string>();
        private readonly Dictionary<(string phase, LogType type), int> counts = new Dictionary<(string, LogType), int>();
        public string Phase = "setup";
        private bool on;

        public void Start()
        {
            if (on)
                return;
            on = true;
            Application.logMessageReceived += Got;
        }

        public void Stop()
        {
            if (!on)
                return;
            on = false;
            Application.logMessageReceived -= Got;
        }

        private void Got(string condition, string stack, LogType type)
        {
            if ((type != LogType.Error && type != LogType.Exception && type != LogType.Warning) || condition.Contains("[AASB test]"))
                return;
            counts.TryGetValue((Phase, type), out int n);
            counts[(Phase, type)] = n + 1;
            if (Lines.Count < 200)
                Lines.Add(Phase + " | " + type + ": " + (condition.Length > 300 ? condition.Substring(0, 300) : condition));
        }

        /// <summary>Every logged line whose phase and type match, including those past the report's sample.</summary>
        public int Count(Func<string, LogType, bool> match) => counts.Where(kv => match(kv.Key.phase, kv.Key.type)).Sum(kv => kv.Value);

        public object Counts() => counts.Select(kv => kv.Key.phase + " " + kv.Key.type + " " + kv.Value).ToArray();
    }

    public override void Setup(Context c)
    {
        probes = new Harmony("aasb.test.sky-landing.raid-probes");
        RaidProbe.Install(probes);
        RaidProbe.Describe = Live;
        base.Setup(c);
    }

    public override void Teardown(Context c)
    {
        RaidProbe.Current = null;
        RaidProbe.Describe = null;
        probes?.UnpatchAll(probes.Id);
        watch.Stop();
        base.Teardown(c);
    }

    /// <summary>The live geometry of a cell now: its label is only a hint, the trace and the gate decide.</summary>
    private object Live(IntVec3 c)
    {
        if (!c.IsValid || !c.InBounds(Map))
            return new { cell = c.ToString(), valid = false };
        var bands = SL.Bands(Map);
        return new
        {
            cell = c.ToString(), label = SL.Where(Map, c), band = bands.InGutter(c) ? -1 : bands.BandOf(c),
            terrain = c.GetTerrain(Map)?.defName, edifice = c.GetEdifice(Map)?.def.defName, roof = c.GetRoof(Map)?.defName,
            fogged = c.Fogged(Map), landing = SL.Landing(Map, c), trace = ABSkyTrace.Column(Map, bands, c, true).ToString(),
        };
    }

    /// <summary>A cell a drop with this roof permission ends on, accepted by vanilla's gate, and unfogged, read now.</summary>
    private bool LiveLanding(IntVec3 c, bool punch = true, bool indoors = true)
    {
        if (!c.IsValid || !c.InBounds(Map) || c.Fogged(Map) || !DropCellFinder.CanPhysicallyDropInto(c, Map, punch, indoors))
            return false;
        ABSkyTraceResult r = ABSkyTrace.Column(Map, SL.Bands(Map), c, punch);
        return r.Lands && r.Cell == c;
    }

    private int NearestColony(IntVec3 c) => colonists.Min(p => SL2.ColumnDistance(p.Position, c));

    /// <summary>Move every colonist (the only free humanlikes of the map's faction, so the only raid anchors).</summary>
    private void MoveColony(IntVec3[] cells)
    {
        for (int i = 0; i < colonists.Count; i++)
        {
            Pawn p = colonists[i];
            p.pather?.StopDead();
            p.Position = cells[i];
            p.Notify_Teleported(true, false);
            p.drafter.Drafted = true;
        }
        Ctx.Event("colony-moved", colonists.Select(p => p.Position + " " + SL.Where(Map, p.Position)).ToArray());
    }

    /// <summary>A finder sweep: every result's live geometry at the moment it is returned.</summary>
    private object Sweep(string name, int n, Func<(bool ok, IntVec3 spot)> call, Func<IntVec3, bool> allowed, out int found,
        out int bad, bool punch = true, bool indoors = true)
    {
        found = 0;
        bad = 0;
        var by = new Dictionary<string, int>();
        var badCells = new List<object>();
        int unreachable = 0, maxDist = 0;
        for (int i = 0; i < n; i++)
        {
            var (ok, spot) = call();
            if (!ok)
                continue;
            found++;
            string w = SL.Where(Map, spot);
            by.TryGetValue(w, out int k);
            by[w] = k + 1;
            if (!LiveLanding(spot, punch, indoors) || !allowed(spot))
            {
                bad++;
                if (badCells.Count < 8)
                    badCells.Add(Live(spot));
            }
            maxDist = Math.Max(maxDist, NearestColony(spot));
            if (!Map.reachability.CanReachColony(spot))
                unreachable++;
        }
        var report = new { name, tries = n, found, bad, badCells, by, maxColumnDistance = maxDist, unreachableInfo = unreachable };
        Ctx.Event("finder-" + name, report);
        return report;
    }

    private static int CountBy(object sweep, string where)
    {
        var by = (Dictionary<string, int>)sweep.GetType().GetProperty("by").GetValue(sweep);
        return by.TryGetValue(where, out int n) ? n : 0;
    }

    private IEnumerable<CellRect> SkyFloors()
    {
        var bands = SL.Bands(Map);
        for (int band = bands.surfaceBand + 1; band < bands.bandCount; band++)
            yield return bands.RectOfBand(band);
    }

    private (bool, IntVec3) Close(bool punch = true, bool indoors = true, bool closeWalk = true, int radius = -1)
    {
        bool ok = DropCellFinder.TryFindRaidDropCenterClose(out IntVec3 spot, Map, punch, indoors, closeWalk, radius);
        return (ok, spot);
    }

    /// <summary>What the real CenterDrop worker decides for a fresh raid of <paramref name="faction"/>.</summary>
    private object Resolve(Faction faction, out string mode, out IntVec3 centre)
    {
        var parms = new IncidentParms { target = Map, faction = faction, raidArrivalMode = PawnsArrivalModeDefOf.CenterDrop };
        bool ok = PawnsArrivalModeDefOf.CenterDrop.Worker.TryResolveRaidSpawnCenter(parms);
        mode = parms.raidArrivalMode?.defName;
        centre = parms.spawnCenter;
        return new { ok, mode, centre = Live(parms.spawnCenter) };
    }

    /// <summary>
    /// Pin the raid's vanilla group choice to one that yields raiders. Vanilla picks a combat group by `AnyOptions`,
    /// which compares option costs with the total points, then chooses pawns by `GetOptions`, which also caps each
    /// pawn at `MaxPawnCost`. Pirates' "snipers only" group (commonality 10) passes the first and gets nothing from
    /// the second at these points, so about one raid in eighteen returns false with no log line. The test is about
    /// where raids land, so it sets `pawnGroupMakerSeed` to the first seed whose seeded group and options (the same
    /// ones the raid will draw) give raiders without a warning, and records it.
    /// </summary>
    private void PinGroup(IncidentParms parms, string label)
    {
        var tried = new List<object>();
        var probe = new IncidentParms
        {
            target = Map, faction = parms.faction, raidStrategy = parms.raidStrategy,
            points = IncidentWorker_Raid.AdjustedRaidPoints(parms.points, parms.raidArrivalMode, parms.raidStrategy, parms.faction,
                PawnGroupKindDefOf.Combat, Map),
        };
        string phase = watch.Phase;
        try
        {
            for (int seed = 1; seed <= 40; seed++)
            {
                watch.Phase = "group-" + label + "-" + seed;
                probe.pawnGroupMakerSeed = seed;
                var gp = IncidentParmsUtility.GetDefaultPawnGroupMakerParms(PawnGroupKindDefOf.Combat, probe);
                var kinds = PawnGroupMakerUtility.GeneratePawnKindsExample(gp).Select(k => k.defName).ToList();
                string groupPhase = watch.Phase;
                int logged = watch.Count((ph, _) => ph == groupPhase);
                tried.Add(new { seed, kinds, logged });
                if (kinds.Count > 0 && logged == 0)
                {
                    parms.pawnGroupMakerSeed = seed;
                    Ctx.Event("raid-group-" + label, new { points = parms.points, adjusted = probe.points, tried });
                    return;
                }
            }
        }
        finally
        {
            watch.Phase = phase;
        }
        Ctx.Event("raid-group-" + label, new { points = parms.points, adjusted = probe.points, tried });
        Ctx.Check(label + " raid: a pawn group seed in 1..40 gives raiders without a log line", false,
            new { faction = parms.faction.def.defName, parms.points, tried });
        throw new InvalidOperationException("No pawn group seed in 1..40 gives " + parms.faction.def.defName + " raiders at "
            + parms.points + " points");
    }

    private void CheckExplicitRadius(Context c)
    {
        var bands = SL.Bands(Map);
        IntVec3 ground = ABSkyLanding.Resolve(Map, bands, colonists[0].Position);
        IntVec3 corner = ground + new IntVec3(-10, 0, 10);
        var limits = Enumerable.Range(bands.surfaceBand, bands.bandCount - bands.surfaceBand)
            .Select(band => CellRect.CenteredOn(bands.Translate(ground, band), 10)).ToList();
        var visible = limits.SelectMany(rect => rect.Cells).Where(cell => !cell.Fogged(Map)).ToList();
        foreach (CellRect rect in limits)
            Map.fogGrid.Refog(rect);
        try
        {
            Map.fogGrid.Unfog(corner);
            c.Check("the diagonal-only fixture exposes a reachable and legal landing",
                corner.Standable(Map) && Map.reachability.CanReachColony(corner)
                && DropCellFinder.CanPhysicallyDropInto(corner, Map, true, true));
            var outside = new List<string>();
            var outs = new List<string>();
            Rand.PushState(1210);
            try
            {
                for (int i = 0; i < 8; i++)
                {
                    bool ok = DropCellFinder.TryFindRaidDropCenterClose(out IntVec3 spot, Map, maxRadius: 10);
                    if (ok)
                        outside.Add(spot.ToString());
                    else
                        outs.Add(spot.ToString());
                }
            }
            finally
            {
                Rand.PopState();
            }
            c.Check("a diagonal corner outside radius 10 is rejected and the search fails as vanilla does", outside.Count == 0,
                new { anchor = ground.ToString(), corner = corner.ToString(), found = outside, failedOut = outs });

            CellRect interior = CellRect.CenteredOn(ground + new IntVec3(-4, 0, 5), 1);
            foreach (IntVec3 cell in interior)
                Map.fogGrid.Unfog(cell);
            int found = 0;
            for (int i = 0; i < 20; i++)
            {
                if (DropCellFinder.TryFindRaidDropCenterClose(out IntVec3 spot, Map, maxRadius: 10)
                    && interior.Contains(spot))
                {
                    found++;
                }
            }
            c.Check("the same explicit radius accepts interior landings", found == 20, new { found });
        }
        finally
        {
            foreach (CellRect rect in limits)
                Map.fogGrid.Refog(rect);
            foreach (IntVec3 cell in visible)
                Map.fogGrid.Unfog(cell);
        }
    }

    /// <summary>The square search (no close walk, radius 3) next to each seam of the ground floor, in both modes: only
    /// rows of the anchor's floor count. With only the far edge's rows visible it fails; with near rows visible it
    /// finds them.</summary>
    private void CheckSeams(Context c)
    {
        var bands = SL.Bands(Map);
        int baseZ = bands.surfaceBand * bands.Slot;
        int last = bands.bandHeight - 1;
        CellRect columns = CellRect.FromLimits(80, 0, 120, Map.Size.z - 1);
        var visible = columns.Cells.Where(cell => !cell.Fogged(Map)).ToList();
        var ends = new[]
        {
            // Rows 0, 1 and the last two are the fixture's sealing rock; rows 2 and last - 2 are open ground.
            (name: "bottom seam", row: 2, near: (lo: 3, hi: 6), far: (lo: last - 5, hi: last - 2)),
            (name: "top seam", row: last - 2, near: (lo: last - 6, hi: last - 3), far: (lo: 2, hi: 5)),
        };
        try
        {
            foreach (string mode in new[] { "AllFloors", "GroundFloorOnly" })
            {
                RF.SetMode(mode);
                foreach (var end in ends)
                {
                    MoveColony(new[] { new IntVec3(99, 0, baseZ + end.row), new IntVec3(101, 0, baseZ + end.row) });
                    foreach (var (kind, rows, expect) in new[] { ("far edge only", end.far, false), ("near rows", end.near, true) })
                    {
                        Map.fogGrid.Refog(columns);
                        CellRect open = CellRect.FromLimits(91, baseZ + rows.lo, 109, baseZ + rows.hi);
                        foreach (IntVec3 cell in open)
                            Map.fogGrid.Unfog(cell);
                        string label = mode + ", colony by the ground floor's " + end.name + ", " + kind + " visible";
                        int seen = columns.Cells.Count(cell => !cell.Fogged(Map));
                        var notLanding = open.Cells.Where(cell => !LiveLanding(cell)).Take(4).Select(cell => Live(cell)).ToArray();
                        c.Check(label + ": fixture has standing colonists and only the chosen ground cells visible, each a live landing",
                            colonists.All(p => p.Position.Standable(Map)) && seen == open.Area && notLanding.Length == 0,
                            new { colony = colonists.Select(p => Live(p.Position)).ToArray(), seen, open.Area, notLanding });
                        int found = 0;
                        var bad = new List<object>();
                        for (int i = 0; i < 10; i++)
                        {
                            bool ok = DropCellFinder.TryFindRaidDropCenterClose(out IntVec3 spot, Map, closeWalk: false, maxRadius: 3);
                            if (!ok)
                                continue;
                            found++;
                            if (!open.Contains(spot) && bad.Count < 4)
                                bad.Add(Live(spot));
                        }
                        var report = new { found, bad, window = (end.row - 9) + ".." + (end.row + 9) };
                        c.Event("seam-" + mode + "-" + end.name + "-" + kind, report);
                        c.Check(label + (expect ? ": every search finds a visible cell in the anchor's rows"
                            : ": every search fails, as vanilla does with nothing in its square"),
                            expect ? found == 10 && bad.Count == 0 : found == 0, report);
                    }
                }
                RaidSquare.Check(c, Map, mode);
            }
        }
        finally
        {
            RF.SetMode("AllFloors");
            Map.fogGrid.Refog(columns);
            foreach (IntVec3 cell in visible)
                Map.fogGrid.Unfog(cell);
            MoveColony(Colony);
        }
    }

    /// <summary>No fit with the default radius: every landing within 14 columns of the colony is fogged, one stays
    /// visible 16 columns away. Vanilla's 300 rounds fail and the worker switches to an edge drop.</summary>
    private void CheckNoFit(Context c)
    {
        var bands = SL.Bands(Map);
        IntVec3 ground = ABSkyLanding.Resolve(Map, bands, colonists[0].Position);
        var limits = Enumerable.Range(bands.surfaceBand, bands.bandCount - bands.surfaceBand)
            .Select(band => CellRect.CenteredOn(bands.Translate(ground, band), 24)).ToList();
        var visible = limits.SelectMany(rect => rect.Cells).Where(cell => cell.InBounds(Map) && !cell.Fogged(Map)).ToList();
        foreach (CellRect rect in limits)
            Map.fogGrid.Refog(rect.ClipInsideMap(Map));
        IntVec3 far = ground + new IntVec3(-16, 0, 0);
        try
        {
            CellRect beyond = CellRect.CenteredOn(far, 1);
            foreach (IntVec3 cell in beyond)
                Map.fogGrid.Unfog(cell);
            c.Check("no-fit fixture: a reachable legal landing stays visible beyond the default radius",
                LiveLanding(far) && Map.reachability.CanReachColony(far), Live(far));
            int okCount = 0;
            var outs = new List<object>();
            for (int i = 0; i < 10; i++)
            {
                bool ok = DropCellFinder.TryFindRaidDropCenterClose(out IntVec3 spot, Map);
                if (ok)
                    okCount++;
                else if (outs.Count < 4)
                    outs.Add(Live(spot));
            }
            c.Event("no-fit", new { okCount, outs });
            c.Check("no fit near the colony: the close search fails (no extra retry beyond vanilla's radius)", okCount == 0,
                new { okCount, outs });
            var hostile = Resolve(Hostile(), out string hostileMode, out _);
            var friendly = Resolve(Friendly(), out string friendlyMode, out _);
            c.Event("no-fit-workers", new { hostile, friendly });
            c.Check("no fit: the CenterDrop worker switches hostile and friendly raids to an edge drop",
                hostileMode == "EdgeDrop" && friendlyMode == "EdgeDrop", new { hostile, friendly });
        }
        finally
        {
            foreach (CellRect rect in limits)
                Map.fogGrid.Refog(rect.ClipInsideMap(Map));
            foreach (IntVec3 cell in visible)
                Map.fogGrid.Unfog(cell);
        }
    }

    /// <summary>A colony in the roofed room: hostile drops punch the thin roof into the room (or stop on the floored
    /// rooftop over part of it); drops without punch stop on the room's rooftop; mech drops are never indoors.</summary>
    private void CheckRoom(Context c)
    {
        MoveColony(RoomColony);
        int unfogged = 0;
        foreach (IntVec3 cell in SL.Room)
            if (cell.Fogged(Map))
            {
                Map.fogGrid.Unfog(cell);
                unfogged++;
            }
        c.Event("room-unfogged", unfogged);
        CellRect over = SL.Rooftop;
        bool InRoomColumns(IntVec3 s) => SL.Room.Contains(s) || over.Contains(s);
        var punch = Sweep("room-punch", 100, () => Close(), s => InRoomColumns(s), out int pf, out int pb);
        c.Check("roofed room, roof punch allowed: every centre is a live landing in the room's columns", pf == 100 && pb == 0, punch);
        var noPunch = Sweep("room-no-punch", 100, () => Close(punch: false), s => over.Contains(s), out int nf, out int nb, punch: false);
        c.Check("roofed room, no roof punch (friendly aid): every centre stops on the room's rooftop", nf == 100 && nb == 0, noPunch);
        var mech = Sweep("room-mech", 100, () => Close(indoors: false, closeWalk: false, radius: 40),
            s => s.GetRoom(Map) == null || s.GetRoom(Map).PsychologicallyOutdoors, out int mf, out int mb, indoors: false);
        c.Check("mech form (not indoors): every centre is an outdoor live landing", mf == 100 && mb == 0, mech);
    }

    /// <summary>"Ground floor only": only the ground floor counts. A colony under the plateau gets ground cells under
    /// it; a basement colony gets the ground above; a roofed room keeps vanilla's punch rule and its failure.</summary>
    private void CheckGroundOnly(Context c)
    {
        RF.SetMode("GroundFloorOnly");
        try
        {
            var bands = SL.Bands(Map);
            bool Ground(IntVec3 s) => bands.BandOf(s) == bands.surfaceBand;
            MoveColony(UnderPlateauColony);
            var under = Sweep("ground-only-under-plateau", 100, () => Close(), s => Ground(s) && SL.UnderPlateau.ExpandedBy(10).Contains(s),
                out int uf, out int ub);
            c.Check("ground only, colony under the plateau: centres on the ground under it, the plateau ignored", uf == 100 && ub == 0, under);
            MoveColony(Colony);
            var cellar = Sweep("ground-only-basement", 100, () => Close(), s => Ground(s), out int bf, out int bb);
            c.Check("ground only, basement colony: centres on the ground floor above it", bf == 100 && bb == 0, cellar);
            MoveColony(RoomColony);
            var punch = Sweep("ground-only-room-punch", 50, () => Close(), s => SL.Room.Contains(s), out int rf, out int rb);
            c.Check("ground only, roofed room with punch: vanilla's indoor centres, under the floored rooftop too", rf == 50 && rb == 0, punch);
            int noPunch = 0;
            for (int i = 0; i < 10; i++)
                if (Close(punch: false).Item1)
                    noPunch++;
            c.Check("ground only, roofed room without punch: vanilla fails (every close cell is roofed)", noPunch == 0, noPunch);
        }
        finally
        {
            RF.SetMode("AllFloors");
            MoveColony(Colony);
        }
        // All floors, colony under the plateau: the overhead landing is the plateau.
        MoveColony(UnderPlateauColony);
        var overhead = Sweep("under-plateau", 100, () => Close(), s => SL.Plateau.Contains(s), out int of, out int ob);
        c.Check("all floors, colony under the plateau: centres on the plateau above it (no reach required)", of == 100 && ob == 0, overhead);
        MoveColony(Colony);
    }

    /// <summary>Another mod's veto on vanilla's own gate is honoured: refused cells are never returned, and refusing
    /// everything fails the search.</summary>
    private void CheckVetoes(Context c)
    {
        var h = new Harmony("aasb.test.sky-landing.raid-veto");
        var gate = AccessTools.Method(typeof(DropCellFinder), nameof(DropCellFinder.CanPhysicallyDropInto));
        try
        {
            VetoAll = false;
            h.Patch(gate, postfix: new HarmonyMethod(typeof(SkyLandingRaidCentreScenario), nameof(Veto)) { priority = Priority.First });
            var part = Sweep("veto-east", 100, () => Close(), s => s.x < 150, out int f, out int b);
            c.Check("a third-party veto (x >= 150) is honoured: no refused centre, centres still found", f > 0 && b == 0, part);
            VetoAll = true;
            int any = 0;
            for (int i = 0; i < 5; i++)
                if (Close().Item1)
                    any++;
            c.Check("a third-party veto of every cell fails the search", any == 0, any);
        }
        finally
        {
            h.UnpatchAll(h.Id);
            VetoAll = false;
        }
    }

    private static bool VetoAll;

    private static void Veto(IntVec3 c, ref bool __result)
    {
        if (VetoAll || c.x >= 150)
            __result = false;
    }

    /// <summary>Fire a raid with the probes on and capture its named pawns, their pods and the new letters.</summary>
    private void Fire(RaidRun run, IncidentParms parms)
    {
        parms.target = Map;
        parms.forced = true;
        // A generated hidden faction counts as defeated once its last pawn has left; the test retires each raid.
        parms.faction.defeated = false;
        PinGroup(parms, run.Name.Split(' ')[0]);
        run.Parms = parms;
        run.ModeAtLaunch = parms.raidArrivalMode?.defName;
        var def = DefDatabase<IncidentDef>.GetNamed("RaidEnemy");
        run.RequireColonists = def.requireColonistsPresent;
        run.FreeColonists = Map.mapPawns.FreeColonistsSpawnedCount;
        var lettersBefore = new HashSet<Letter>(Find.LetterStack.LettersListForReading);
        int from = Rec.Spawns.Count;
        RaidProbe.Current = run;
        try
        {
            run.Ok = def.Worker.TryExecute(parms);
        }
        finally
        {
            RaidProbe.Current = null;
        }
        run.ModeAfter = parms.raidArrivalMode?.defName;
        foreach (var s in Rec.Spawns.Skip(from))
        {
            if (s.thing is DropPodIncoming pod && pod.Contents?.innerContainer.Any(t => t is Pawn p && run.Pawns.Contains(p)) == true)
            {
                run.Pods.Add(pod);
                run.PodSpawnCell[pod] = s.cell;
                run.PodLandingAtSpawn[pod] = Rec.LandingAtSpawn.TryGetValue(pod, out bool l) && l;
                run.PodRoofAtSpawn[pod] = pod.Position.GetRoof(Map);
                foreach (Pawn p in pod.Contents.innerContainer.OfType<Pawn>())
                    run.PodPawns.Add(p);
                run.PodAtSpawn[pod] = new
                {
                    id = pod.ThingID, pawns = pod.Contents.innerContainer.OfType<Pawn>().Select(p => p.ThingID).ToArray(),
                    at = Live(pod.Position),
                };
            }
        }
        foreach (Pawn p in run.Pawns)
        {
            Lord lord = p.GetLord();
            run.Lords.Add(new { pawn = p.ThingID, lord = lord?.LordJob?.GetType().Name, toil = lord?.CurLordToil?.GetType().Name });
            run.LordJobs.Add(lord?.LordJob?.GetType().Name);
        }
        run.LordsAtLaunch = run.Pawns.Count > 0 && run.Pawns.All(p => p.GetLord() != null);
        var letters = Find.LetterStack.LettersListForReading.Where(l => !lettersBefore.Contains(l)).ToList();
        run.Letters = letters.Count;
        var podCells = new HashSet<IntVec3>(run.Pods.Select(p => p.Position));
        var targets = letters.SelectMany(l => l.lookTargets?.targets ?? new List<GlobalTargetInfo>()).ToList();
        run.LetterTargets = targets.Count > 0 && targets.All(t => t.Map == Map
            && ((t.Thing is Pawn tp && run.Pawns.Contains(tp)) || podCells.Contains(t.Cell)));
        Ctx.Event("raid-fired", run.Report());
        Ctx.Event("raid-letters", letters.Select(l => new
        {
            label = l.Label.ToString(),
            targets = l.lookTargets?.targets.Select(t => (t.Thing?.ThingID ?? "cell") + " " + t.Cell).ToArray(),
        }).ToArray());
    }

    /// <summary>Wait for the named pods, recording each pod's impact cell and roof as it lands. No pods: nothing to
    /// wait for, and the checks fail on the empty run.</summary>
    private void UntilPodsDown(RaidRun run, string label) =>
        Until(label, () =>
        {
            foreach (var pod in run.Pods)
            {
                if (!pod.Spawned && !run.PodImpact.ContainsKey(pod))
                {
                    run.PodImpact[pod] = pod.Position;
                    run.PodRoofAfter[pod] = pod.Position.GetRoof(Map)?.defName ?? "none";
                }
            }
            return run.AllPodsDown;
        }, 3000);

    /// <summary>Wait until every named raider has left its pod, recording where it first stood, whether that cell is a
    /// landing, its lord and whether it has a route to the colony then, before any fighting.</summary>
    private void UntilPawnsOut(RaidRun run, string label) =>
        Until(label, () =>
        {
            foreach (Pawn p in run.Pawns)
            {
                if (!p.Spawned || run.FirstStood.ContainsKey(p))
                    continue;
                bool reach = colonists.Any(col => col.Spawned && p.CanReach(col, PathEndMode.Touch, Danger.Deadly));
                run.FirstLanding[p] = SL.Landing(Map, p.Position);
                run.FirstReach[p] = reach;
                run.FirstStood[p] = new
                {
                    pawn = p.ThingID, tick = Find.TickManager.TicksGame, at = Live(p.Position), lord = p.GetLord()?.LordJob?.GetType().Name,
                    toil = p.GetLord()?.CurLordToil?.GetType().Name, job = p.CurJobDef?.defName, reach,
                };
            }
            return run.AllPawnsOut;
        }, 2000);

    private void Report(RaidRun run)
    {
        Ctx.Event("raid-landed", new
        {
            name = run.Name,
            pods = run.Pods.Select(p => new
            {
                id = p.ThingID, spawn = run.PodAtSpawn[p], impact = run.PodImpact.TryGetValue(p, out var i) ? i.ToString() : null,
                roofAtSpawn = run.PodRoofAtSpawn[p]?.defName, roofAfter = run.PodRoofAfter.TryGetValue(p, out var r) ? r : null,
            }).ToArray(),
            raiders = run.Pawns.Select(p => run.FirstStood.TryGetValue(p, out var o) ? o : new { pawn = p.ThingID, dead = p.Dead }).ToArray(),
        });
    }

    private void Retire(RaidRun run)
    {
        foreach (var p in Map.mapPawns.AllPawnsSpawned.Concat(run.Pawns).Distinct().ToList())
            p.stances?.CancelBusyStanceHard();
        foreach (Pawn p in run.Pawns)
            Track(p);
        Dismiss(run.Pawns);
        foreach (var pod in Map.listerThings.ThingsOfDef(ThingDefOf.ActiveDropPod).ToList())
            if (pod is ActiveTransporter a && a.Contents?.innerContainer.Any(t => t is Pawn p && run.Pawns.Contains(p)) == true)
                pod.Destroy();
    }

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            RF.SetMode("AllFloors");
            SL.Build(c);
            colonists.Add(Colonist(Colony[0]));
            RF.Spawn(c, "AB2_LadderUp", BasementLadder);
            Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
            CheckExplicitRadius(c);
            colonists.Add(Colonist(Colony[1]));
            foreach (Pawn p in colonists)
                p.drafter.Drafted = true;
            c.Event("colony", new { colonists = colonists.Select(p => p.ThingID + " " + p.Position + " " + SL.Where(Map, p.Position)).ToArray(),
                groundAbove = ABSkyLanding.Resolve(Map, SL.Bands(Map), Colony[0]).ToString(),
                reachGround = colonists[0].CanReach(new IntVec3(145, 0, 94), PathEndMode.OnCell, Danger.Deadly) });

            // The gate alone: vanilla's search on a basement colony draws basement cells, which are no landing.
            var ours = new[] { "Patch_DropCellFinder_ABRaidDropCenterClose" };
            var vanilla = SL2.Without(ours, () =>
            {
                int found = 0;
                for (int i = 0; i < 20; i++)
                    if (DropCellFinder.TryFindRaidDropCenterClose(out IntVec3 _, Map))
                        found++;
                return new { tries = 20, found };
            });
            c.Event("raid-centre-vanilla", vanilla);
            c.Check("control: without the column projection, vanilla finds no drop centre for a basement colony", vanilla.found == 0, vanilla);

            var bands = SL.Bands(Map);
            // Each centre is the landing of a column within vanilla's radius 10: the ground above, or the mountaintop
            // over the granite that covers part of the colony's columns.
            var cellar = Sweep("basement", 300, () => Close(), s => bands.BandOf(s) >= bands.surfaceBand && NearestColony(s) <= 10,
                out int bf, out int bb);
            c.Check("basement colony: every centre is the live landing of a column within vanilla's radius 10 of a colonist",
                bf == 300 && bb == 0, cellar);
            c.Check("basement colony: the sweep covers both the connected ground and the disconnected mountaintop over the colony's columns",
                CountBy(cellar, "ground") > 0 && CountBy(cellar, "mountaintop") > 0, cellar);
            var cellarNoPunch = Sweep("basement-no-punch", 100, () => Close(punch: false),
                s => bands.BandOf(s) >= bands.surfaceBand && NearestColony(s) <= 10, out int nf, out int nb, punch: false);
            c.Check("basement colony, no roof punch (friendly aid): the same column landings", nf == 100 && nb == 0, cellarNoPunch);
            var mech = Sweep("mech", 100, () => Close(closeWalk: false, indoors: false, radius: 40), s => true, out int mf, out int mb,
                indoors: false);
            c.Check("mech cluster form (no close walk, radius 40, not indoors): every centre is a live landing", mf == 100 && mb == 0, mech);

            CheckSeams(c);
            CheckNoFit(c);
            CheckRoom(c);
            MoveColony(Colony);
            CheckGroundOnly(c);
            CheckVetoes(c);

            // A real centre-drop raid on the basement colony. The sky floor is fogged for the trigger, so vanilla's fog
            // check leaves only ground centres and every run checks the raiders' route down the ladder. The sweep above
            // covers the disconnected mountaintop.
            var skyVisible = SkyFloors().SelectMany(rect => rect.Cells).Where(cell => !cell.Fogged(Map)).ToList();
            foreach (CellRect rect in SkyFloors())
                Map.fogGrid.Refog(rect);
            try
            {
                var control = Sweep("basement-raid-control", 50, () => Close(), s => bands.BandOf(s) == bands.surfaceBand
                    && NearestColony(s) <= 10 && Map.reachability.CanReachColony(s), out int cf, out int cb);
                c.Check("basement raid fixture: with the sky floor fogged, every close centre is ground connected to the colony",
                    cf == 50 && cb == 0, control);
                watch.Start();
                watch.Phase = "basement-launch";
                ClearLetters();
                Fire(basement, new IncidentParms
                {
                    faction = Hostile(), raidArrivalMode = PawnsArrivalModeDefOf.CenterDrop, raidStrategy = RaidStrategyDefOf.ImmediateAttack,
                    points = 300f,
                });
            }
            finally
            {
                foreach (IntVec3 cell in skyVisible)
                    Map.fogGrid.Unfog(cell);
            }
        });
        View(new IntVec3(150, 0, 94), 30f);
        Do(() => StartVideo("raid-centre-ground", 2, ("over the colony", new IntVec3(150, 0, 94))));
        UntilPodsDown(basement, "the basement raid's named pods land");
        UntilPawnsOut(basement, "the basement raid's named raiders leave their pods");
        Do(() => watch.Phase = "basement-ai");
        Hold(120);
        Do(StopVideo);
        Shot("raid-centre-landed");
        View(new IntVec3(150, 0, 30), 30f);
        Shot("raid-centre-basement");
        Hold(180);
        Do(() =>
        {
            Report(basement);
            Retire(basement);
            ClearLetters();

            // A real centre-drop raid on a colony in the roofed room: the pods punch the thin roof. The floored part of
            // the rooftop goes back to a bare rooftop first, so every room column is punchable.
            var bareTop = c.Def<TerrainDef>("AB_RoofSurface");
            foreach (IntVec3 cell in SL.FlooredRooftop)
                Map.terrainGrid.SetTerrain(cell, bareTop);
            c.Event("room-rooftop", SL.Room.Cells.Select(cell => cell + new IntVec3(0, 0, SL.Slot)).GroupBy(cell => cell.GetTerrain(Map).defName)
                .ToDictionary(g => g.Key, g => g.Count()));
            MoveColony(RoomColony);
            watch.Phase = "room-launch";
            Fire(room, new IncidentParms
            {
                faction = Hostile(), raidArrivalMode = PawnsArrivalModeDefOf.CenterDrop, raidStrategy = RaidStrategyDefOf.ImmediateAttack,
                points = 200f,
            });
        });
        View(new IntVec3(127, 0, 85), 20f);
        UntilPodsDown(room, "the room raid's named pods land");
        Shot("raid-centre-room");
        UntilPawnsOut(room, "the room raid's named raiders leave their pods");
        Do(() =>
        {
            Report(room);
            Retire(room);
            MoveColony(Colony);
            ClearLetters();

            // Decision 4 and the stale cell: a hostile drop aimed under the plateau lands on the unreachable plateau.
            // The raid's spawn centre stays at the aimed cell; the lord, letter and staging must still behave.
            watch.Phase = "aimed-launch";
            Fire(aimed, new IncidentParms
            {
                faction = Hostile(), raidArrivalMode = DefDatabase<PawnsArrivalModeDef>.GetNamed("SpecificDropDebug"),
                raidStrategy = DefDatabase<RaidStrategyDef>.GetNamed("StageThenAttack"), spawnCenter = new IntVec3(45, 0, 95),
                dropInRadius = 10,
                points = 200f,
            });
        });
        View(new IntVec3(50, 0, 159), 30f);
        Do(() => StartVideo("raid-aimed-plateau", 2, ("aimed under here", new IntVec3(45, 0, 159))));
        UntilPodsDown(aimed, "the aimed raid's named pods land");
        UntilPawnsOut(aimed, "the aimed raid's named raiders leave their pods");
        Do(() => watch.Phase = "aimed-ai");
        Hold(90);
        Do(StopVideo);
        Hold(300);
        Do(() =>
        {
            Report(aimed);
            Ctx.Event("aimed-lords-later", aimed.Pawns.Select(p => new { pawn = p.ThingID, at = p.Spawned ? Live(p.Position) : null,
                lord = p.GetLord()?.LordJob?.GetType().Name, toil = p.GetLord()?.CurLordToil?.GetType().Name, job = p.CurJobDef?.defName }).ToArray());
            Retire(aimed);
            ClearLetters();

            // Random drops' fogged worst case: fog the ground floor and basement, so the only unfogged landings are on
            // the sky floor. Each result is judged by its live geometry when it is returned, not by the layout label
            // (raiders and colonists change the room's walls and roof over the run).
            var bands = SL.Bands(Map);
            foreach (var cell in Map.AllCells)
                if (bands.BandOf(cell) <= 1 && !cell.Fogged(Map))
                    refogged.Add(Map.cellIndices.CellToIndex(cell));
            Map.fogGrid.Refog(CellRect.FromLimits(0, 0, Map.Size.x - 1, 127));
            watch.Phase = "fog-launch";
            var rt = Sweep("random-drop-fogged", 200, () => (true, DropCellFinder.RandomDropSpot(Map)),
                s => bands.BandOf(s) == 2, out int rf, out int rb);
            var sw = Stopwatch.StartNew();
            double max = 0;
            for (int i = 0; i < 200; i++)
            {
                var one = Stopwatch.StartNew();
                DropCellFinder.RandomDropSpot(Map);
                max = Math.Max(max, one.Elapsed.TotalMilliseconds);
            }
            double avg = sw.Elapsed.TotalMilliseconds / 200;
            var sw2 = Stopwatch.StartNew();
            bool safe = DropCellFinder.FindSafeLandingSpot(out IntVec3 _, null, Map);
            double safeMs = sw2.Elapsed.TotalMilliseconds;
            var cost = new { randomDropSpot = new { n = 200, msAvg = avg, msMax = max }, findSafeLandingSpot = new { found = safe, ms = safeMs } };
            Ctx.Event("reach-worst-case", cost);
            Ctx.Check("with only sky landings unfogged, every random drop is a live unfogged sky-floor landing when returned",
                rf == 200 && rb == 0, rt);
            Ctx.Check("fogged worst case is bounded: RandomDropSpot under 20 ms, FindSafeLandingSpot under 2 s",
                max < 20 && safeMs < 2000, cost);

            Fire(fog, new IncidentParms
            {
                faction = Hostile(), raidArrivalMode = PawnsArrivalModeDefOf.RandomDrop, raidStrategy = RaidStrategyDefOf.ImmediateAttack,
                podOpenDelay = 30, points = 500f,
            });
        });
        UntilPodsDown(fog, "the random-drop raid's named pods land");
        UntilPawnsOut(fog, "the random-drop raid's named raiders leave their pods");
        Do(() =>
        {
            Report(fog);
            Retire(fog);
            foreach (int i in refogged)
                Map.fogGrid.Unfog(Map.cellIndices.IndexToCell(i));
            watch.Stop();
            ClearLetters();
        });
    }

    private void CheckFired(Context c, RaidRun run, string expectedMode, string expectedLord)
    {
        c.Check(run.Name + ": the trigger succeeded, generated named raiders and dropped them in pods, in mode " + expectedMode,
            run.Fired && run.ModeAfter == expectedMode, run.Report());
        c.Check(run.Name + ": every named raider had a " + expectedLord + " lord at launch",
            run.LordsAtLaunch && run.LordJobs.Count == run.Pawns.Count && run.LordJobs.All(j => j == expectedLord), run.Lords);
        c.Check(run.Name + ": every named pod was on a live landing when it spawned and landed where it spawned",
            run.Pods.Count > 0 && run.Pods.All(p => run.PodLandingAtSpawn[p] && run.PodImpact.TryGetValue(p, out var i)
                && i == run.PodSpawnCell[p]),
            run.Pods.Select(p => new { spawn = run.PodAtSpawn[p], impact = run.PodImpact.TryGetValue(p, out var i) ? i.ToString() : null }).ToArray());
        var generated = new HashSet<Pawn>(run.Generated);
        var named = new HashSet<Pawn>(run.Pawns);
        c.Check(run.Name + ": every generated raider arrived and was inside one of the raid's pods, and the pods held no one else",
            generated.Count > 0 && generated.SetEquals(named) && run.PodPawns.SetEquals(named),
            new { generated = run.Generated.Select(p => p.ThingID).ToArray(), arrived = run.Pawns.Select(p => p.ThingID).ToArray(),
                inPods = run.PodPawns.Select(p => p.ThingID).ToArray() });
        c.Check(run.Name + ": every named raider was seen standing out of its pod, on a landing", run.Pawns.Count > 0
            && run.Pawns.All(p => run.FirstStood.ContainsKey(p) && run.FirstLanding.TryGetValue(p, out bool l) && l),
            new { stood = run.FirstStood.Values.ToArray(), notSeen = run.Pawns.Where(p => !run.FirstStood.ContainsKey(p))
                .Select(p => new { pawn = p.ThingID, dead = p.Dead }).ToArray() });
        c.Check(run.Name + ": its letter points at its own raiders or pods", run.Letters > 0 && run.LetterTargets,
            new { run.Letters, run.LetterTargets });
    }

    protected override void Verify(Context c)
    {
        watch.Stop();
        var bands = SL.Bands(Map);

        CheckFired(c, basement, "CenterDrop", "LordJob_AssaultColony");
        var centre = basement.Parms?.spawnCenter ?? IntVec3.Invalid;
        var chosen = basement.Centres.Count == 1 ? basement.Centres[0] : null;
        c.Check("basement raid: one close-centre search, which succeeded, and the raid kept its centre",
            basement.Centres.Count == 1 && basement.Trace.Contains("close-centre True " + centre), new { basement.Centres, centre = centre.ToString() });
        c.Check("basement raid: its centre is a landing in a column within radius 10 of a colonist",
            centre.IsValid && bands.BandOf(centre) >= bands.surfaceBand && SkyLandingRaidCentreScenario.Colony.Min(p => SL2.ColumnDistance(p, centre)) <= 10,
            chosen);
        c.Check("basement raid: its pods landed on the centre's floor near the centre",
            basement.Pods.Count > 0 && basement.Pods.All(p => centre.IsValid && bands.BandOf(p.Position) == bands.BandOf(centre)
                && SL2.ColumnDistance(p.Position, centre) <= 20), basement.Pods.Select(p => p.Position.ToString()).ToArray());
        // The sky floor was fogged for this trigger, so the centre is on the ground, joined to the basement by the ladder.
        bool groundCentre = centre.IsValid && bands.BandOf(centre) == bands.surfaceBand;
        c.Event("basement-raid-routes", new { groundCentre, centre = centre.IsValid ? Live(centre) : null, stood = basement.FirstStood.Values.ToArray() });
        c.Check("basement raid on the ground above: every named raider had a route down to the colony when it first stood, before fighting",
            groundCentre && basement.Pawns.Count > 0 && basement.Pawns.All(p => basement.FirstReach.TryGetValue(p, out bool r) && r),
            basement.FirstStood.Values.ToArray());

        CheckFired(c, room, "CenterDrop", "LordJob_AssaultColony");
        var roomPods = room.Pods.Where(p => SL.Room.Contains(p.Position)).ToList();
        c.Check("room raid: its centre and every pod came down inside the roofed room",
            SL.Room.Contains(room.Parms?.spawnCenter ?? IntVec3.Invalid) && room.Pods.Count > 0 && roomPods.Count == room.Pods.Count,
            new { centre = room.Parms?.spawnCenter.ToString(), pods = room.Pods.Select(p => RoomPod(p)).ToArray() });
        c.Check("room raid: each pod broke the thin roof over its cell (vanilla roof punch)",
            roomPods.Count > 0 && roomPods.All(p => room.PodRoofAtSpawn[p] == RoofDefOf.RoofConstructed && room.PodRoofAfter.TryGetValue(p, out var after)
                && after == "none"),
            roomPods.Select(p => RoomPod(p)).ToArray());
        object RoomPod(DropPodIncoming p) => new { cell = p.Position.ToString(), roofAtSpawn = room.PodRoofAtSpawn[p]?.defName,
            roofAfter = room.PodRoofAfter.TryGetValue(p, out var r) ? r : null };

        CheckFired(c, aimed, "SpecificDropDebug", "LordJob_StageThenAttack");
        c.Check("aimed raid: a hostile drop aimed under the unreachable plateau lands on the plateau (decision 4) and keeps the aimed centre",
            aimed.Pods.Count > 0 && aimed.Pods.All(p => SL.Plateau.Contains(p.Position)) && aimed.Parms?.spawnCenter == new IntVec3(45, 0, 95),
            aimed.Pods.Select(p => p.Position.ToString()).ToArray());

        CheckFired(c, fog, "RandomDrop", "LordJob_AssaultColony");
        c.Check("random drop with only sky landings unfogged: its pods land on the sky floor",
            fog.Pods.Count > 0 && fog.Pods.All(p => bands.BandOf(p.Position) == 2), fog.Pods.Select(p => p.Position.ToString()).ToArray());

        int launchCount = watch.Count((ph, _) => ph.EndsWith("-launch"));
        int laterErrors = watch.Count((ph, type) => ph.EndsWith("-ai") && type != LogType.Warning);
        int laterWarnings = watch.Count((ph, type) => ph.EndsWith("-ai") && type == LogType.Warning);
        var launch = watch.Lines.Where(l => l.Contains("-launch |")).ToList();
        var later = watch.Lines.Where(l => l.Contains("-ai |")).ToList();
        c.Event("log-during-raids", new { launchCount, laterErrors, laterWarnings, counts = watch.Counts(), launch, later });
        c.Check("no error or warning was logged from each trigger until its raiders left their pods", launchCount == 0,
            new { launchCount, launch });
        c.Check("no error or exception was logged while the raiders' lords ran (warnings reported in log-during-raids)",
            laterErrors == 0, new { laterErrors, laterWarnings, later });
    }
}

// ---------------------------------------------------------------------------------------------------------------------

public sealed class SkyLandingMechClusterScenario : SkyLandingCase
{
    private static IntVec3 vanillaResult = IntVec3.Invalid;
    private Harmony probe;
    private int plateauFrom = -1, groundFrom = -1, spawnFrom = -1, directEnd, fallbackFrom, endFrom;
    private int plateauSeed = -1;
    private List<Thing> obstructedThings;
    private bool obstructionEscaped, obstructionOnOneFloor;
    private bool? plateauFired, groundFired;
    private List<Thing> wideThings;
    private readonly Dictionary<string, List<string>> buildings = new Dictionary<string, List<string>>();
    private readonly Dictionary<string, List<IntVec3>> buildingCells = new Dictionary<string, List<IntVec3>>();

    public override string Id => "aasb.sky-landing.mech-cluster";
    public override string Intent => "Mech clusters land whole on one floor: 200 positions, a real incident on the plateau and on the ground, a spawn aimed under the plateau";

    private static void VanillaProbe(IntVec3 __result) => vanillaResult = __result;

    private static bool OneFloor(Map map, CellRect r)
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

    private bool Fire(IncidentParms parms)
    {
        parms.target = Map;
        parms.forced = true;
        bool ok = IncidentDefOf.MechCluster.Worker.TryExecute(parms);
        Ctx.Event("incident", new { defName = "MechCluster", ok });
        return ok;
    }

    private Dictionary<string, int> Landed(int from, int to) =>
        Rec.Spawns.Skip(from).Take(to - from).GroupBy(s => SL.Where(Map, s.cell)).ToDictionary(g => g.Key, g => g.Count());

    private void RecordBuildings(string name)
    {
        var list = Map.listerThings.AllThings.Where(t => t.Faction == Faction.OfMechanoids && t is Building && t.Spawned).ToList();
        buildings[name] = list.Select(t => SL.Where(Map, t.Position)).ToList();
        buildingCells[name] = list.Select(t => t.Position).ToList();
        Ctx.Event("cluster-buildings", new { name, things = list.Select(t => t.def.defName + " " + t.Position + " " + SL.Where(Map, t.Position)).ToArray() });
    }

    public override void Teardown(Context c)
    {
        probe?.UnpatchAll(probe.Id);
        base.Teardown(c);
    }

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            RF.SetMode("AllFloors");
            SL.Build(c);
            colonist = Colonist(SL.ColonistAt);
            SL2.Mechs(c);
            probe = new Harmony("aasb.test.sky-landing.mech-probe");
            probe.Patch(AccessTools.Method(typeof(MechClusterUtility), nameof(MechClusterUtility.FindClusterPosition)),
                postfix: new HarmonyMethod(typeof(SkyLandingMechClusterScenario), nameof(VanillaProbe)) { priority = Priority.First });
        });
        var t = new SL.Places();
        int bad = 0, vanillaBad = 0, n = 0;
        var sizes = new List<string>();
        MechClusterSketch sketch = null;
        Repeat("200 cluster positions", 200, 120, i =>
        {
            if (i % 10 == 0)
            {
                sketch = MechClusterGenerator.GenerateClusterSketch(1500f + 150f * (i / 10), Map);
                var r0 = ABSkyLanding.ClusterRect(sketch, IntVec3.Zero);
                sizes.Add(r0.Width + "x" + r0.Height);
            }
            IntVec3 pos = MechClusterUtility.FindClusterPosition(Map, sketch, 100, i % 2 == 0 ? 0.5f : 0f);
            n++;
            t.Add(Map, pos);
            if (!pos.IsValid || !OneFloor(Map, ABSkyLanding.ClusterRect(sketch, pos)))
                bad++;
            if (!vanillaResult.IsValid || !OneFloor(Map, ABSkyLanding.ClusterRect(sketch, vanillaResult)))
                vanillaBad++;
        }, (done, secs) =>
        {
            var report = new { done, secs, bad, vanillaBad, sizes, t = t.Report() };
            Ctx.Event("cluster-positions", report);
            Ctx.Check("every cluster position (" + done + ") puts the whole cluster on one floor's landings", done == 200 && bad == 0, report);
        });
        // The incident makes the same random calls as this prediction on the same map.
        Repeat("find a plateau incident seed", 400, 150, seed =>
        {
            if (plateauSeed >= 0)
                return;
            IntVec3 pos;
            Rand.PushState(seed + 1);
            try
            {
                var sk = MechClusterGenerator.GenerateClusterSketch(1500f, Map);
                pos = MechClusterUtility.FindClusterPosition(Map, sk, 100, 0.5f);
            }
            finally
            {
                Rand.PopState();
            }
            string w = pos.IsValid ? SL.Where(Map, pos) : "invalid";
            if (w == "plateau")
                plateauSeed = seed + 1;
        }, (done, secs) => Ctx.Event("cluster-seeds", new { done, secs, plateauSeed }));
        Do(() =>
        {
            Ctx.Check("found a real incident seed on the plateau", plateauSeed >= 0, new { plateauSeed });
            plateauFrom = Rec.Spawns.Count;
            if (plateauSeed >= 0)
            {
                Rand.PushState(plateauSeed);
                try
                {
                    plateauFired = Fire(new IncidentParms { points = 1500f });
                }
                finally
                {
                    Rand.PopState();
                }
            }
            Ctx.Event("plateau-cluster", Spawned(plateauFrom));
            ClearLetters();
        });
        View(new IntVec3(45, 0, 158), 40f);
        Do(() => StartVideo("mech-cluster-plateau", 2));
        UntilLanded("the plateau cluster lands", 3000);
        Until("its pods have opened", () => !Map.listerThings.AllThings.Any(t => t is ActiveTransporter), 3000);
        Hold(90);
        Do(StopVideo);
        Shot("mech-cluster-plateau");
        Do(() =>
        {
            RecordBuildings("plateau incident");
            Ctx.Event("cleared", SL2.ClearMechs(Map));
            groundFrom = Rec.Spawns.Count;
            RF.SetMode("GroundFloorOnly");
            groundFired = Fire(new IncidentParms { points = 1500f });
            ClearLetters();
        });
        UntilLanded("the ground cluster lands", 3000);
        Until("its pods have opened", () => !Map.listerThings.AllThings.Any(t => t is ActiveTransporter), 3000);
        Do(() =>
        {
            RecordBuildings("ground incident");
            RF.SetMode("AllFloors");
            Ctx.Event("cleared", SL2.ClearMechs(Map));
            spawnFrom = Rec.Spawns.Count;
            var sk = MechClusterGenerator.GenerateClusterSketch(800f, Map);
            var r = ABSkyLanding.ClusterRect(sk, IntVec3.Zero);
            Ctx.Event("spawn-cluster-sketch", new { size = r.Width + "x" + r.Height });
            MechClusterUtility.SpawnCluster(new IntVec3(45, 0, 95), Map, sk, dropInPods: true, canAssaultColony: false);
            directEnd = Rec.Spawns.Count;
        });
        UntilLanded("the spawned cluster lands", 3000);
        Until("its pods have opened", () => !Map.listerThings.AllThings.Any(t => t is ActiveTransporter), 3000);
        Do(() =>
        {
            RecordBuildings("SpawnCluster under the plateau");
            Ctx.Event("cleared", SL2.ClearMechs(Map));
            ClearLetters();

            var aim = new IntVec3(67, 0, 160);
            var lightOffset = new IntVec3(2, 0, 0);
            var pawnOffset = new IntVec3(3, 0, 0);
            var obstructed = new Sketch();
            var gloomlight = c.Def<ThingDef>("Gloomlight");
            obstructed.AddThing(gloomlight, IntVec3.Zero, Rot4.North);
            obstructed.AddThing(gloomlight, lightOffset, Rot4.North);
            var pawn = new MechClusterSketch.Mech(c.Def<PawnKindDef>("Mech_Scyther")) { position = pawnOffset };
            var blocked = new MechClusterSketch(obstructed, new List<MechClusterSketch.Mech> { pawn }, true);
            var clear = new
            {
                oneFloor = OneFloor(Map, ABSkyLanding.ClusterRect(blocked, aim)),
                where = SL.Where(Map, aim),
                spawningBlocked = obstructed.IsSpawningBlocked(Map, aim, Faction.OfMechanoids),
                pawnStandable = (aim + pawnOffset).Standable(Map),
            };
            c.Check("before the walls, the whole plateau footprint fits on one floor",
                clear.oneFloor && clear.where == "plateau" && !clear.spawningBlocked && clear.pawnStandable, clear);
            var lightWall = RF.Spawn(c, "Wall", aim + lightOffset);
            var pawnWall = RF.Spawn(c, "Wall", aim + pawnOffset);
            Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
            var walled = new
            {
                lightWall = lightWall != null && lightWall.Spawned && lightWall.Position == aim + lightOffset,
                pawnWall = pawnWall != null && pawnWall.Spawned && pawnWall.Position == aim + pawnOffset,
                oneFloor = OneFloor(Map, ABSkyLanding.ClusterRect(blocked, aim)),
                spawningBlocked = obstructed.IsSpawningBlocked(Map, aim, Faction.OfMechanoids),
                pawnStandable = (aim + pawnOffset).Standable(Map),
            };
            c.Check("the walls block the off-centre building and pawn, so the footprint no longer fits",
                walled.lightWall && walled.pawnWall && !walled.oneFloor && walled.spawningBlocked && !walled.pawnStandable, walled);
            int from = Rec.Spawns.Count;
            obstructedThings = MechClusterUtility.SpawnCluster(aim, Map, blocked);
            var cells = Rec.Spawns.Skip(from).Select(s => s.cell).ToArray();
            var bands = SL.Bands(Map);
            obstructionEscaped = cells.Length == 3 && cells[0] != aim
                && cells[1] == cells[0] + lightOffset && cells[2] == cells[0] + pawnOffset
                && cells.All(x => !bands.InGutter(x) && bands.BandOf(x) == bands.BandOf(cells[0]));
            Ctx.Event("obstructed-cluster-pods", Spawned(from));
        });
        UntilLanded("the obstructed cluster's pods land", 3000);
        Until("its pods have opened", () => !Map.listerThings.AllThings.Any(t => t is ActiveTransporter), 3000);
        Do(() =>
        {
            var floors = obstructedThings.Where(t => t.Spawned).Select(t => SL.BandOf(Map, t.Position)).ToArray();
            obstructionOnOneFloor = floors.Length == 3 && floors.Distinct().Count() == 1
                && obstructedThings.Count(t => t.Spawned && t is Building) == 2
                && obstructedThings.Count(t => t.Spawned && t is Pawn) == 1;
            Ctx.Event("obstructed-cluster-members", obstructedThings.Select(t => new
            {
                def = t.def.defName, position = t.Position.ToString(), spawned = t.Spawned,
            }).ToArray());
            Ctx.Event("cleared", SL2.ClearMechs(Map));
            fallbackFrom = Rec.Spawns.Count;

            // Alternating air and gravel columns rule out a 65-cell footprint near the aim.
            // Open ground farther east still has room for it.
            var stripes = CellRect.FromLimits(0, 128, 104, 189);
            var air = c.Def<TerrainDef>("AB_OpenAir");
            var gravel = c.Def<TerrainDef>("Gravel");
            foreach (IntVec3 cell in stripes)
                Map.terrainGrid.SetTerrain(cell, cell.x % 2 == 0 ? gravel : air);
            var wide = new Sketch();
            var gloomlight = c.Def<ThingDef>("Gloomlight");
            wide.AddThing(gloomlight, IntVec3.Zero, Rot4.North);
            wide.AddThing(gloomlight, new IntVec3(64, 0, 0), Rot4.North);
            var fallback = new MechClusterSketch(wide, new List<MechClusterSketch.Mech>(), true);
            var aim = new IntVec3(20, 0, 95);
            wideThings = MechClusterUtility.SpawnCluster(aim, Map, fallback);
            endFrom = Rec.Spawns.Count;
        });
        UntilLanded("the wide cluster lands", 3000);
        Until("its pods have opened", () => !Map.listerThings.AllThings.Any(t => t is ActiveTransporter), 3000);
        Do(() =>
        {
            buildings["wide cluster"] = wideThings.Where(t => t.Spawned)
                .Select(t => SL.Where(Map, t.Position)).ToList();
            Ctx.Event("wide-cluster-buildings", wideThings.Select(t => new
            {
                def = t.def.defName, spawned = t.Spawned, position = t.Position.ToString(),
            }).ToArray());
            Ctx.Event("cleared", SL2.ClearMechs(Map));
        });
    }

    protected override void Verify(Context c)
    {
        var plateau = Landed(plateauFrom, groundFrom);
        var ground = Landed(groundFrom, spawnFrom);
        var spawned = Landed(spawnFrom, directEnd);
        var fallback = Landed(fallbackFrom, endFrom);
        c.Event("cluster-landings", new { plateau, ground, spawned, fallback, buildings });
        List<string> B(string k) => buildings.TryGetValue(k, out var v) ? v : new List<string>();
        var bands = SL.Bands(Map);
        bool OnGround(IntVec3 x) => x.IsValid && !bands.InGutter(x) && bands.BandOf(x) == bands.surfaceBand;
        var groundPods = Rec.Spawns.Skip(groundFrom).Take(spawnFrom - groundFrom).Select(s => s.cell).ToList();
        var groundBuildings = buildingCells.TryGetValue("ground incident", out var gb) ? gb : new List<IntVec3>();
        c.Check("both real mech cluster incidents report success", plateauFired == true && groundFired == true,
            new { plateauFired, groundFired });
        c.Check("a real mech cluster incident lands whole on the plateau",
            plateau.Count == 1 && plateau.ContainsKey("plateau") && B("plateau incident").Count > 0 && B("plateau incident").All(w => w == "plateau"),
            new { plateau, b = B("plateau incident").Distinct().ToArray() });
        c.Check("a real mech cluster incident lands whole on the ground floor",
            groundPods.Count > 0 && groundPods.All(OnGround) && groundBuildings.Count > 0 && groundBuildings.All(OnGround),
            new { ground, pods = groundPods.Count, buildings = groundBuildings.Count, b = B("ground incident").Distinct().ToArray() });
        c.Check("SpawnCluster aimed under the plateau lands whole on the plateau",
            spawned.Count == 1 && spawned.ContainsKey("plateau") && B("SpawnCluster under the plateau").All(w => w == "plateau"),
            new { spawned, b = B("SpawnCluster under the plateau").Distinct().ToArray() });
        c.Check("an obstructed plateau aim moves the whole cluster before individual placements",
            obstructionEscaped && obstructionOnOneFloor, new { obstructionEscaped, obstructionOnOneFloor });
        c.Check("a wide cluster with no nearby footprint lands whole on the distant ground floor",
            fallback.Count == 1 && fallback.TryGetValue("ground", out int pods) && pods == 2
            && B("wide cluster").Count == 2 && B("wide cluster").All(w => w == "ground"),
            new { fallback, b = B("wide cluster").ToArray() });
    }
}

// ---------------------------------------------------------------------------------------------------------------------

public sealed class SkyLandingRelayScenario : SkyLandingCase
{
    private readonly List<(string name, int from, int to)> drops = new List<(string, int, int)>();

    public override string Id => "aasb.sky-landing.relay";
    public override FixtureProvider Fixture => new FloorEdgesFixture(4);
    public override string Intent => "How falling pods look from each floor: on a plateau, through open sky, into a roofed room, a ship chunk and a shuttle";

    private static readonly Type Relay = AccessTools.TypeByName("AsAboveSoBelow.ABSkyfallerRelay");

    private int Relayed()
    {
        var table = AccessTools.Field(Relay, "live").GetValue(null) as System.Runtime.CompilerServices.ConditionalWeakTable<Map, List<Skyfaller>>;
        return table != null && table.TryGetValue(Map, out var list) ? list.Count(s => s != null && s.Spawned) : -1;
    }

    private void Drop(string name, IntVec3 view, Action spawn)
    {
        int from = 0;
        Do(() =>
        {
            from = Rec.Spawns.Count;
            spawn();
            Ctx.Event("drop", new { name, relayed = Relayed(), spawns = Spawned(from) });
        });
        View(view, 26f);
        Do(() => StartVideo("relay-" + name, 2));
        UntilLanded(name + " lands", 3000);
        Hold(40);
        Do(() =>
        {
            StopVideo();
            drops.Add((name, from, Rec.Spawns.Count));
        });
    }

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            RF.SetMode("AllFloors");
            SL.Build(c);
            var openAir = c.Def<TerrainDef>("AB_OpenAir");
            var upperFloor = SL.Bands(Map).RectOfBand(3);
            foreach (var cell in upperFloor)
            {
                FloorEdgesFixture.Clear(Map, cell);
                Map.terrainGrid.SetTerrain(cell, openAir);
                Map.roofGrid.SetRoof(cell, null);
            }
            Map.roofCollapseBuffer.Clear();
            colonist = Colonist(SL.ColonistAt);
        });
        Drop("plateau-from-sky", new IntVec3(45, 0, 159), () =>
            TransportersArrivalActionUtility.DropTravellingDropPods(new List<ActiveTransporterInfo> { SL.Pod(c) }, new IntVec3(45, 0, 95), Map));
        Drop("plateau-from-above", new IntVec3(45, 0, 223), () =>
            TransportersArrivalActionUtility.DropTravellingDropPods(new List<ActiveTransporterInfo> { SL.Pod(c) }, new IntVec3(45, 0, 95), Map));
        Drop("plateau-from-ground", new IntVec3(45, 0, 95), () =>
            TransportersArrivalActionUtility.DropTravellingDropPods(new List<ActiveTransporterInfo> { SL.Pod(c) }, new IntVec3(50, 0, 100), Map));
        Drop("open-sky-from-sky", new IntVec3(100, 0, 160), () => DropPodUtility.MakeDropPodAt(new IntVec3(100, 0, 96), Map, SL.Pod(c)));
        Drop("open-sky-from-ground", new IntVec3(100, 0, 96), () => DropPodUtility.MakeDropPodAt(new IntVec3(104, 0, 98), Map, SL.Pod(c)));
        Drop("roof-punch-from-rooftop", new IntVec3(127, 0, 149), () =>
            DropPodUtility.DropThingsNear(new IntVec3(129, 0, 86), Map, new[] { ThingMaker.MakeThing(ThingDefOf.Steel) }, canRoofPunch: true));
        Drop("chunk-and-shuttle-on-plateau", new IntVec3(45, 0, 160), () =>
        {
            SkyfallerMaker.SpawnSkyfaller(ThingDefOf.ShipChunkIncoming, ThingDefOf.ShipChunk, new IntVec3(32, 0, 168), Map);
            SkyfallerMaker.SpawnSkyfaller(ThingDefOf.ShuttleIncoming, ThingMaker.MakeThing(ThingDefOf.Shuttle), new IntVec3(55, 0, 152), Map);
        });
        Shot("relay-chunk-shuttle-landed");
        Do(() =>
        {
            foreach (var t in Map.listerThings.AllThings.Where(t => (t.def == ThingDefOf.Shuttle || t.def == ThingDefOf.ShipChunk) && t.Spawned).ToList())
                t.Destroy();
        });
    }

    protected override void Verify(Context c)
    {
        var rows = drops.Select(d => new { d.name, landed = Rec.Spawns.Skip(d.from).Take(d.to - d.from).Select(s => s.def + " " + s.cell + " " + SL.Where(Map, s.cell)).ToArray() }).ToList();
        c.Event("relay-drops", rows);
        string W(string name, int i = 0)
        {
            var d = drops.FirstOrDefault(x => x.name == name);
            var s = Rec.Spawns.Skip(d.from).Take(d.to - d.from).ToList();
            return i < s.Count ? SL.Where(Map, s[i].cell) : "none";
        }
        c.Check("every relay drop landed where the ray cast says: plateau from three viewpoints, ground from two, room, plateau",
            W("plateau-from-sky") == "plateau" && W("plateau-from-above") == "plateau" && W("plateau-from-ground") == "plateau" && W("open-sky-from-sky") == "ground"
            && W("open-sky-from-ground") == "ground" && W("roof-punch-from-rooftop") == "room"
            && W("chunk-and-shuttle-on-plateau", 0) == "plateau" && W("chunk-and-shuttle-on-plateau", 1) == "plateau", rows);
    }
}

public sealed class SkyLandingClusterFailureScenario : SkyLandingCase
{
    private static int exhaustiveSearches;
    private Harmony probe;
    private List<Thing> members;
    private static readonly IntVec3 SkyCenter = new IntVec3(62, 0, 158);
    private static readonly IntVec3 FirstLightOffset = new IntVec3(5, 0, 0);
    private static readonly IntVec3 SecondLightOffset = new IntVec3(53, 0, 0);
    private static readonly IntVec3 PawnOffset = new IntVec3(29, 0, 0);

    public override string Id => "aasb.sky-landing.cluster-failure";
    public override string Intent => "An impossible cluster leaves no side effects and an exhaustive search finds a single upper footprint";

    private static void RecordExhaustiveSearch() => exhaustiveSearches++;

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            SL2.Mechs(c);
            RF.SetMode("AllFloors");
            colonist = Colonist(SL.ColonistAt);
            var placement = AccessTools.Inner(typeof(ABSkyLanding), "ClusterPlacement");
            probe = new Harmony("aasb.test.cluster-exhaustive");
            probe.Patch(AccessTools.Method(placement, "FindExhaustive"),
                prefix: new HarmonyMethod(typeof(SkyLandingClusterFailureScenario), nameof(RecordExhaustiveSearch)));

            var bands = SL.Bands(Map);
            var ground = bands.RectOfBand(bands.surfaceBand);
            var previousRoofs = ground.Select(cell => cell.GetRoof(Map)).ToArray();
            var roofSync = AccessTools.Field(AccessTools.TypeByName("AsAboveSoBelow.ABSkySync"), "Suspended");
            object previousSync = roofSync.GetValue(null);
            var buildings = new Sketch();
            var light = c.Def<ThingDef>("Gloomlight");
            buildings.AddThing(light, FirstLightOffset, Rot4.North);
            buildings.AddThing(light, SecondLightOffset, Rot4.North);
            var pawn = new MechClusterSketch.Mech(c.Def<PawnKindDef>("Mech_Scyther")) { position = PawnOffset };
            var sketch = new MechClusterSketch(buildings, new List<MechClusterSketch.Mech> { pawn }, true);
            var aim = new IntVec3(165, 0, 110);
            int letters = Find.LetterStack.LettersListForReading.Count;
            int lords = Map.lordManager.lords.Count;
            int spawns = Rec.Spawns.Count;
            try
            {
                RF.Sky(c, c.Def<TerrainDef>("Gravel"));
                int mapThings = Map.listerThings.AllThings.Count;
                roofSync.SetValue(null, true);
                foreach (IntVec3 cell in ground)
                    Map.roofGrid.SetRoof(cell, RoofDefOf.RoofRockThick);
                Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();

                IntVec3 impossible = MechClusterUtility.FindClusterPosition(Map, sketch);
                var podResult = MechClusterUtility.SpawnCluster(aim, Map, sketch);
                var normalResult = MechClusterUtility.SpawnCluster(aim, Map, sketch, dropInPods: false);
                var invalidResult = MechClusterUtility.SpawnCluster(impossible, Map, sketch);
                bool fired = IncidentDefOf.MechCluster.Worker.TryExecute(new IncidentParms
                    { target = Map, points = 1500f, forced = true });
                var questPart = new QuestPart_MechCluster
                {
                    quest = new Quest { root = new QuestScriptDef() },
                    mapParent = Map.Parent,
                    dropSpot = aim,
                    sketch = sketch,
                    inSignal = "aasb.cluster-failure",
                };
                questPart.Notify_QuestSignalReceived(new Signal(questPart.inSignal));
                var arrival = new PawnsArrivalModeWorker_ClusterDrop();
                var parms = new IncidentParms { target = Map, spawnCenter = aim, mechClusterSketch = sketch };
                bool raidResolved = arrival.TryResolveRaidSpawnCenter(parms);
                var verb = new Verb_MechCluster { caster = colonist };
                AccessTools.Field(typeof(Verb), "currentTarget").SetValue(verb, new LocalTargetInfo(aim));
                bool cast = (bool)AccessTools.Method(typeof(Verb_MechCluster), "TryCastShot").Invoke(verb, null);

                c.Check("no valid footprint returns an invalid center and empty spawn results",
                    !impossible.IsValid && podResult.Count == 0 && normalResult.Count == 0 && invalidResult.Count == 0);
                c.Check("incident, explicit quest target, raid arrival and orbital verb report no placement",
                    !fired && !questPart.QuestLookTargets.Any() && !raidResolved && !parms.spawnCenter.IsValid && !cast);
                c.Check("failed callers leave no pods, spawned things, lords or letters",
                    Rec.Spawns.Count == spawns && Map.listerThings.AllThings.Count == mapThings
                    && Map.lordManager.lords.Count == lords && Find.LetterStack.LettersListForReading.Count == letters);

                // Only this strip fits the full bounding rectangle, at one center.
                var strip = ABSkyLanding.ClusterRect(sketch, SkyCenter);
                RF.Sky(c, c.Def<TerrainDef>("Gravel"), strip);
                Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
                RF.SetMode("GroundFloorOnly");
                IntVec3 groundResult = MechClusterUtility.FindClusterPosition(Map, sketch, maxTries: 0);
                c.Check("ground only excludes the sole legal upper footprint",
                    !groundResult.IsValid && MechClusterUtility.SpawnCluster(SkyCenter, Map, sketch).Count == 0
                    && Rec.Spawns.Count == spawns);
                var rareGroundCenter = new IntVec3(62, 0, 90);
                var rareGround = ABSkyLanding.ClusterRect(sketch, rareGroundCenter);
                foreach (IntVec3 cell in rareGround)
                {
                    Map.roofGrid.SetRoof(cell, null);
                }
                Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
                Rand.PushState(3741);
                try
                {
                    IntVec3 found = MechClusterUtility.FindClusterPosition(Map, sketch, maxTries: 0);
                    c.Check("ground only finds a rare exposed ground footprint once it fits", found == rareGroundCenter,
                        found.ToString());
                }
                finally
                {
                    Rand.PopState();
                    foreach (IntVec3 cell in rareGround)
                        Map.roofGrid.SetRoof(cell, RoofDefOf.RoofRockThick);
                    Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
                }
                RF.SetMode("AllFloors");

                int before = exhaustiveSearches;
                Rand.PushState(3741);
                try
                {
                    var found = MechClusterUtility.FindClusterPosition(Map, sketch, maxTries: 0);
                    c.Check("missed random candidates lead to the sole legal sky footprint",
                        found == SkyCenter && exhaustiveSearches == before + 1 && !SL.Landing(Map, SkyCenter),
                        new { found = found.ToString(), exhaustiveSearches });
                    members = MechClusterUtility.SpawnCluster(aim, Map, sketch);
                }
                finally
                {
                    Rand.PopState();
                }
                var incoming = Rec.Spawns.Skip(spawns).Select(s => s.cell).ToArray();
                c.Check("direct spawn relocates all three pods to their exact cells on the same upper floor",
                    members.Count == 3 && incoming.SequenceEqual(new[] { SkyCenter + FirstLightOffset, SkyCenter + SecondLightOffset, SkyCenter + PawnOffset }),
                    incoming.Select(cell => cell.ToString()).ToArray());
            }
            finally
            {
                int index = 0;
                foreach (IntVec3 cell in ground)
                    Map.roofGrid.SetRoof(cell, previousRoofs[index++]);
                roofSync.SetValue(null, previousSync);
                Map.roofCollapseBuffer.Clear();
            }
        });
        View(SkyCenter + PawnOffset, 34f);
        UntilLanded("the rare upper cluster's pods land");
        Until("the rare upper cluster unloads", () => members != null && members.All(t => t.Spawned), 3000);
        Shot("rare-upper-cluster");
    }

    protected override void Verify(Context c)
    {
        var positions = members.Where(t => t.Spawned).Select(t => t.Position).ToArray();
        c.Check("both buildings and the mech deploy to their original upper footprint",
            positions.SequenceEqual(new[] { SkyCenter + FirstLightOffset, SkyCenter + SecondLightOffset, SkyCenter + PawnOffset }),
            positions.Select(cell => cell.ToString()).ToArray());
    }

    public override void Teardown(Context c)
    {
        probe?.UnpatchAll(probe.Id);
        base.Teardown(c);
    }
}

public sealed class SkyLandingSafeSearchScenario : SkyLandingCase
{
    private static int landedColumns;
    private static readonly List<IntVec3> podResolves = new List<IntVec3>();
    private static readonly List<IntVec3> safetyCandidates = new List<IntVec3>();
    private static Func<bool> nested;
    private static bool inNested;
    private static readonly List<bool> nestedResults = new List<bool>();
    private Harmony probe;

    public override string Id => "aasb.sky-landing.safe-search";
    public override string Intent => "FindSafeLandingSpot keeps vanilla's 200 random drops and safety checks; stacked maps feed it landed columns";

    private static void RecordLandColumn() => landedColumns++;
    private static void RecordPodResolve(IntVec3 c) => podResolves.Add(c);

    private static void RecordSafetyCheck(IntVec3 cell)
    {
        safetyCandidates.Add(cell);
        if (nested != null && !inNested)
        {
            Func<bool> once = nested;
            nested = null;
            inNested = true;
            try
            {
                nestedResults.Add(once());
            }
            finally
            {
                inNested = false;
            }
        }
    }

    private static void ResetProbe()
    {
        landedColumns = 0;
        podResolves.Clear();
        safetyCandidates.Clear();
        nestedResults.Clear();
        nested = null;
    }

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            SL.Build(c);
            RF.SetMode("GroundFloorOnly");
            colonist = Colonist(SL.ColonistAt);
            var bands = SL.Bands(Map);
            var ground = bands.RectOfBand(1);
            var roofs = CellRect.FromLimits(79, 91, 96, 108);
            var edge = new IntVec3(3, 0, 96);
            var interior = new IntVec3(106, 0, 99);
            var footprint = CellRect.CenteredOn(interior, 3, 3);
            var water = new IntVec3(99, 0, 96);
            Map.fogGrid.Refog(ground);
            var gravel = c.Def<TerrainDef>("Gravel");
            foreach (IntVec3 cell in roofs)
            {
                FloorEdgesFixture.Clear(Map, cell);
                Map.terrainGrid.SetTerrain(cell, gravel);
                Map.roofGrid.SetRoof(cell, RoofDefOf.RoofConstructed);
                Map.fogGrid.Unfog(cell);
            }
            foreach (IntVec3 cell in footprint.Concat(new[] { edge, water }))
            {
                FloorEdgesFixture.Clear(Map, cell);
                Map.terrainGrid.SetTerrain(cell, gravel);
                Map.roofGrid.SetRoof(cell, null);
            }
            Map.terrainGrid.SetTerrain(water, c.Def<TerrainDef>("WaterShallow"));
            Map.fogGrid.Unfog(water);
            Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();

            probe = new Harmony("aasb.test.safe-landing-retries");
            probe.Patch(AccessTools.Method(typeof(ABSkyLanding), "TryLandColumn"),
                prefix: new HarmonyMethod(typeof(SkyLandingSafeSearchScenario), nameof(RecordLandColumn)));
            probe.Patch(AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABPodDescent"), "Resolve"),
                prefix: new HarmonyMethod(typeof(SkyLandingSafeSearchScenario), nameof(RecordPodResolve)));
            var vanillaSafety = AccessTools.Method(typeof(DropCellFinder), "IsSafeDropSpot");
            probe.Patch(vanillaSafety, prefix: new HarmonyMethod(typeof(SkyLandingSafeSearchScenario), nameof(RecordSafetyCheck)));
            bool FindSafe(out IntVec3 spot) => DropCellFinder.FindSafeLandingSpot(out spot, Faction.OfPlayer, Map,
                distToEdge: 10, size: new IntVec2(3, 3));

            // Ground only: vanilla's FindSafeLandingSpot and RandomDropSpot, with no landed columns.
            ResetProbe();
            bool safe = FindSafe(out IntVec3 blocked);
            c.Check("ground only, roofs only: vanilla's 200 random drops all come from the roofed fallback and all fail",
                !safe && !blocked.IsValid && landedColumns == 0 && podResolves.Count == 0
                && safetyCandidates.Count == 200 && safetyCandidates.All(cell => roofs.Contains(cell) && cell.Roofed(Map)),
                new { landedColumns, podResolves = podResolves.Count, safetyChecks = safetyCandidates.Count,
                    distinct = safetyCandidates.Distinct().Count() });
            var fallback = DropCellFinder.GetBestShuttleLandingSpot(Map, Faction.OfPlayer);
            c.Check("the actual shuttle caller falls back to a legal roofed random drop",
                roofs.Contains(fallback) && fallback.Roofed(Map), fallback.ToString());

            Map.fogGrid.Unfog(edge);
            Map.fogGrid.Unfog(interior);
            ResetProbe();
            safe = FindSafe(out blocked);
            int exposed = safetyCandidates.Count(cell => cell == edge || cell == interior);
            c.Check("ground only: exposed cells win whenever a random drop's first pass hits them; the edge and the incomplete footprint fail",
                !safe && !blocked.IsValid && safetyCandidates.Count == 200 && exposed > 0
                && safetyCandidates.All(cell => cell == edge || cell == interior || roofs.Contains(cell)),
                new { exposed, first = safetyCandidates.Take(6).Select(cell => cell.ToString()).ToArray() });
            bool EdgeAccepted(int margin) => (bool)vanillaSafety.Invoke(null,
                new object[] { edge, Map, Faction.OfPlayer, null, margin, 35, 15, null });
            c.Check("the vanilla edge distance independently rejects the exposed edge center",
                EdgeAccepted(0) && !EdgeAccepted(10));

            foreach (IntVec3 cell in footprint)
                Map.fogGrid.Unfog(cell);
            ResetProbe();
            safe = FindSafe(out IntVec3 found);
            c.Check("ground only: a fresh request finds the newly exposed full footprint with the vanilla size test",
                safe && found == interior && safetyCandidates.Count <= 200 && safetyCandidates.LastOrDefault() == interior,
                new { found = found.ToString(), safetyChecks = safetyCandidates.Count });

            // No fit: every cell fogged. Vanilla's cost on the ground floor, then the stacked map's.
            var whole = CellRect.WholeMap(Map);
            Map.fogGrid.Refog(whole);
            ResetProbe();
            var sw = Stopwatch.StartNew();
            safe = FindSafe(out blocked);
            double groundMs = sw.Elapsed.TotalMilliseconds;
            c.Check("ground only, no fit: 200 failed safety checks and Invalid", !safe && !blocked.IsValid && safetyCandidates.Count == 200,
                safetyCandidates.Count);

            RF.SetMode("AllFloors");
            ResetProbe();
            sw.Restart();
            safe = FindSafe(out blocked);
            double stackedMs = sw.Elapsed.TotalMilliseconds;
            int stackedColumns = landedColumns;
            c.Event("no-fit-cost", new { groundMs, stackedMs, stackedColumns });
            c.Check("all floors, no fit: vanilla's 200 attempts of two 1000-draw passes, Invalid, bounded (under 3 s)",
                !safe && !blocked.IsValid && safetyCandidates.Count == 200 && stackedColumns == 200 * 2000 && stackedMs < 3000,
                new { safetyChecks = safetyCandidates.Count, stackedColumns, groundMs, stackedMs });

            // Nested: a safe search started inside another's safety check runs its own 200 attempts.
            ResetProbe();
            nested = () => DropCellFinder.FindSafeLandingSpot(out IntVec3 _, Faction.OfPlayer, Map, distToEdge: 10, size: new IntVec2(3, 3));
            safe = FindSafe(out blocked);
            c.Check("all floors: a nested safe search has its own budget and leaves the outer search's alone",
                !safe && nestedResults.Count == 1 && !nestedResults[0] && safetyCandidates.Count == 400 && landedColumns == 400 * 2000,
                new { nested = nestedResults.Count, safetyChecks = safetyCandidates.Count, landedColumns });

            // All floors: the plateau columns answer the plateau, never the unfogged ground beneath it; the plateau is
            // out of the colony's reach, so vanilla's reach check refuses it, and an exposed ground area succeeds.
            var under = CellRect.FromLimits(30, 90, 40, 100);
            var plateau = CellRect.FromLimits(30, 154, 40, 164);
            var area = CellRect.CenteredOn(interior, 9, 9);
            foreach (IntVec3 cell in area)
            {
                FloorEdgesFixture.Clear(Map, cell);
                Map.terrainGrid.SetTerrain(cell, gravel);
                Map.roofGrid.SetRoof(cell, null);
            }
            Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
            foreach (IntVec3 cell in under.Cells.Concat(plateau.Cells))
                Map.fogGrid.Unfog(cell);
            ResetProbe();
            safe = FindSafe(out blocked);
            var tally = new { plateau = safetyCandidates.Count(plateau.Contains), under = safetyCandidates.Count(under.Contains),
                other = safetyCandidates.Count(x => !plateau.Contains(x)) };
            c.Event("stacked-refused", new { tally, checks = safetyCandidates.Count });
            c.Check("all floors: candidates are the plateau cells the columns land on, never the ground below; the unreachable plateau is refused",
                !safe && !blocked.IsValid && safetyCandidates.Count == 200 && tally.plateau == 200 && tally.under == 0, tally);
            foreach (IntVec3 cell in area)
                Map.fogGrid.Unfog(cell);
            ResetProbe();
            safe = FindSafe(out found);
            c.Event("stacked-safe", new { found = found.ToString(), checks = safetyCandidates.Count,
                under = safetyCandidates.Count(under.Contains) });
            c.Check("all floors: the safe spot is a full ground footprint where its column lands",
                safe && area.Contains(found) && CellRect.CenteredOn(found, 3, 3).Cells.All(area.Contains)
                && !safetyCandidates.Any(under.Contains)
                && ABSkyTrace.Column(Map, bands, found, true) is var r && r.Lands && r.Cell == found,
                found.ToString());
            Map.fogGrid.Unfog(SL.ColonistAt);
        });
    }

    protected override void Verify(Context c) { }

    public override void Teardown(Context c)
    {
        probe?.UnpatchAll(probe.Id);
        ResetProbe();
        base.Teardown(c);
    }
}

// ---------------------------------------------------------------------------------------------------------------------

/// <summary>
/// #163 phase 2b: each delivery caller keeps its own vanilla contract. Quest reward pods take a reachable landing first,
/// then vanilla's relaxed random drop. Trade drops keep the beacon and console priorities, prefer a reachable landing
/// when one exists and otherwise keep vanilla's spot. Hostile and aid centre drops that borrow the trade spot are
/// recorded through the real arrival worker. Real trade and reward cargo is counted on the map.
/// </summary>
public sealed class SkyLandingDeliveryCallersScenario : SkyLandingCase
{
    private static readonly IntVec3 Beacon = SkyLandingTradeReachScenario.Beacon;
    private static readonly IntVec3 OpenBeacon = new IntVec3(90, 0, 95);
    private static readonly IntVec3 Console = new IntVec3(96, 0, 108);
    private static readonly CellRect PocketRing = CellRect.FromLimits(136, 66, 146, 76);
    private static readonly CellRect Pocket = PocketRing.ContractedBy(1);
    private const int SilverCount = 300, GoldConnected = 37, GoldSparse = 41, GoldFogged = 43;
    private const string QuestPatch = "Patch_QuestPart_DropPods_ABDropSpot";
    private const string TradePatch = "Patch_DropCellFinder_ABTradeDropSpot";

    private static readonly MethodInfo QuestPodSpot = AccessTools.Method(typeof(QuestPart_DropPods), "GetRandomDropSpot");

    public override string Id => "aasb.sky-landing.delivery-callers";
    public override string Intent =>
        "Trade, quest reward, hostile and aid callers keep their own drop rules; real cargo reaches the colony when it can";
    public override string[] RequiredDefs =>
        new[] { "AB2_LadderUp", "Granite", "Wall", "Door", "Steel", "PowerConduit", "Silver", "Gold", "OrbitalTradeBeacon", "CommsConsole" };

    private Thing ladder, beacon;
    private TradeShip ship;
    private int tradeFrom, connectedFrom, sparseFrom, foggedFrom, foggedEnd;
    private bool[] fogBefore;

    private static int tradeCalls;
    private static IntVec3 tradeLast;

    public static void TradeProbe(IntVec3 __result)
    {
        tradeCalls++;
        tradeLast = __result;
    }

    private bool Reach(IntVec3 cell) => cell.IsValid && Map.reachability.CanReachColony(cell);

    private (SL.Places t, int unreachable, double msAvg, List<IntVec3> cells) Measure(string name, int n, int seed, Func<IntVec3> one)
    {
        var t = new SL.Places();
        var cells = new List<IntVec3>();
        int unreachable = 0;
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < n; i++)
        {
            Rand.PushState(seed + i);
            IntVec3 r;
            try
            {
                r = one();
            }
            finally
            {
                Rand.PopState();
            }
            t.Add(Map, r);
            cells.Add(r);
            if (r.IsValid && !Reach(r))
                unreachable++;
        }
        double ms = sw.Elapsed.TotalMilliseconds / n;
        Ctx.Event("finder", new { name, n, unreachable, msAvg = ms, t = t.Report() });
        return (t, unreachable, ms, cells);
    }

    private IntVec3 QuestPod(bool allowFogged = false)
    {
        var part = new QuestPart_DropPods { mapParent = Map.Parent, allowFogged = allowFogged };
        return (IntVec3)QuestPodSpot.Invoke(part, null);
    }

    private void Power(Thing t)
    {
        var power = t.TryGetComp<CompPowerTrader>();
        if (power != null)
            power.PowerOn = true;
    }

    private void FogAllBut(params IEnumerable<IntVec3>[] keep)
    {
        Map.fogGrid.Refog(CellRect.WholeMap(Map));
        foreach (var set in keep)
            foreach (var cell in set)
                Map.fogGrid.Unfog(cell);
    }

    private void RestoreFog()
    {
        Map.fogGrid.Refog(CellRect.WholeMap(Map));
        foreach (var cell in Map.AllCells)
            if (!fogBefore[Map.cellIndices.CellToIndex(cell)])
                Map.fogGrid.Unfog(cell);
    }

    private void Reward(ThingDef def, int count)
    {
        var reward = new QuestPart_DropPods
        {
            mapParent = Map.Parent,
            quest = new Quest { root = new QuestScriptDef() },
            inSignal = "aasb.delivery-callers.reward",
            sendStandardLetter = false,
        };
        reward.thingDefs.Add(new ThingDefCountClass(def, count));
        reward.Notify_QuestSignalReceived(new Signal(reward.inSignal));
    }

    private List<Thing> Stacks(ThingDef def, int count) =>
        Map.listerThings.ThingsOfDef(def).Where(t => t.Spawned && t.stackCount == count).ToList();

    private object Cargo(List<Thing> stacks) =>
        stacks.Select(t => new { cell = t.Position.ToString(), where = SL.Where(Map, t.Position), reach = Reach(t.Position),
            colonist = colonist.CanReach(t, PathEndMode.Touch, Danger.Deadly) }).ToArray();

    /// <summary>Raid centres the real CenterDrop worker resolves; the trade-spot branch is told apart by a probe.</summary>
    private (int trade, int other, int tradeOk, int tradePlateau, int tradeUnreachable, List<string> sample) CentreDrops(Faction f, bool aid, int n)
    {
        var worker = PawnsArrivalModeDefOf.CenterDrop.Worker;
        int trade = 0, other = 0, ok = 0, plateau = 0, unreachable = 0;
        var sample = new List<string>();
        for (int i = 0; i < n; i++)
        {
            var parms = new IncidentParms { target = Map, faction = f, raidArrivalModeForQuickMilitaryAid = aid,
                raidArrivalMode = PawnsArrivalModeDefOf.CenterDrop };
            int before = tradeCalls;
            Rand.PushState(7100 + i);
            try
            {
                worker.TryResolveRaidSpawnCenter(parms);
            }
            finally
            {
                Rand.PopState();
            }
            if (tradeCalls == before)
            {
                other++;
                continue;
            }
            trade++;
            IntVec3 centre = parms.spawnCenter;
            if (centre == tradeLast && SL.Landing(Map, centre) && Reach(centre))
                ok++;
            if (SL.Plateau.Contains(centre))
                plateau++;
            if (!Reach(centre))
                unreachable++;
            if (sample.Count < 6)
                sample.Add(centre + " " + SL.Where(Map, centre) + (centre == tradeLast ? "" : " (not the trade spot " + tradeLast + ")"));
        }
        return (trade, other, ok, plateau, unreachable, sample);
    }

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            RF.SetMode("AllFloors");
            SL.Build(c);
            colonist = Colonist(SL.ColonistAt);
            var granite = c.Def<ThingDef>("Granite");
            foreach (var cell in PocketRing.EdgeCells)
            {
                FloorEdgesFixture.Clear(Map, cell);
                GenSpawn.Spawn(granite, cell, Map);
            }
            foreach (var cell in Pocket)
                Map.fogGrid.Unfog(cell);
            Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
            fogBefore = new bool[Map.cellIndices.NumGridCells];
            foreach (var cell in Map.AllCells)
                fogBefore[Map.cellIndices.CellToIndex(cell)] = cell.Fogged(Map);
            c.Event("layout", new { pocketReach = Reach(Pocket.CenterCell), pocketLanding = SL.Landing(Map, Pocket.CenterCell),
                plateauReach = Reach(SL.Plateau.CenterCell) });

            // Quest reward pods: vanilla's first pass wants an unroofed cell the colony can reach, then RandomDropSpot.
            var pods = Measure("quest pods, no way up", 200, 1000, () => QuestPod());
            var raw = SL2.Without(new[] { QuestPatch }, () => Measure("quest pods, quest patch removed", 200, 1000, () => QuestPod()));
            c.Check("quest pods with no way up: every result a reachable landing, none on the plateau",
                pods.t.Invalid == 0 && pods.t.Bad == 0 && pods.unreachable == 0 && pods.t.Get("plateau") == 0, pods.t.Report());
            c.Check("control: without the quest patch vanilla's first pass returns covered cells under the plateau",
                raw.t.Get("under-plateau") > 0 && raw.t.Bad > 0, raw.t.Report());
            ladder = RF.Spawn(c, "AB2_LadderUp", SL.PlateauLadder);
            Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
            var podsL = Measure("quest pods, ladder up", 200, 2000, () => QuestPod());
            c.Check("quest pods with a ladder up: some on the reachable plateau, none unreachable or bad",
                podsL.t.Get("plateau") > 0 && podsL.t.Invalid == 0 && podsL.t.Bad == 0 && podsL.unreachable == 0, podsL.t.Report());
            ladder.Destroy();
            Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();

            // Trade: an unroofed beacon in open reachable ground.
            beacon = RF.Spawn(c, "OrbitalTradeBeacon", OpenBeacon);
            var open = Measure("trade, open beacon", 200, 3000, () => DropCellFinder.TradeDropSpot(Map));
            int far = open.cells.Count(x => !x.IsValid || SL2.ColumnDistance(x, OpenBeacon) > 16);
            c.Check("trade drops by an open beacon stay within vanilla's 16-cell search of it, reachable",
                far == 0 && open.t.Bad == 0 && open.unreachable == 0, new { far, t = open.t.Report() });
            beacon.Destroy();

            // Trade: no beacon, a powered comms console.
            var console = RF.Spawn(c, "CommsConsole", Console);
            Power(console);
            var con = Measure("trade, powered console", 200, 4000, () => DropCellFinder.TradeDropSpot(Map));
            var conDist = con.cells.Where(x => x.IsValid).Select(x => SL2.ColumnDistance(x, Console)).OrderBy(d => d).ToList();
            c.Check("trade drops with only a powered console land near it (90% within 12 columns), reachable",
                conDist.Count == 200 && conDist[180] <= 12 && con.t.Bad == 0 && con.unreachable == 0,
                new { p90 = conDist.Count > 180 ? conDist[180] : -1, max = conDist.LastOrDefault(), t = con.t.Report() });
            console.Destroy();

            // Trade: a powered beacon under the plateau's last column, whose vanilla spot lands on the plateau.
            beacon = RF.Spawn(c, "OrbitalTradeBeacon", Beacon);
            Power(beacon);
            Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
            var edge = Measure("trade, beacon under the plateau edge", 200, 5000, () => DropCellFinder.TradeDropSpot(Map));
            var edgeRaw = SL2.Without(new[] { TradePatch }, () => Measure("trade, beacon under the plateau edge, trade patch removed", 200, 5000, () => DropCellFinder.TradeDropSpot(Map)));
            var edgeDist = edge.cells.Where(x => x.IsValid).Select(x => SL2.ColumnDistance(x, Beacon)).OrderBy(d => d).ToList();
            c.Check("trade drops by the edge beacon: reachable landings near it (90% within 20 columns)",
                edge.t.Invalid == 0 && edge.t.Bad == 0 && edge.unreachable == 0 && edgeDist[180] <= 20,
                new { p90 = edgeDist[180], t = edge.t.Report() });
            c.Check("control: without the trade patch the edge beacon's spot is on the unreachable plateau",
                edgeRaw.t.Get("plateau") > 0 && edgeRaw.unreachable > 0, edgeRaw.t.Report());

            // Hostile and aid centre drops through the real arrival worker, which uses the trade spot 40% of the time.
            var probe = new Harmony("aasb.test.delivery-callers.trade-probe");
            probe.Patch(AccessTools.Method(typeof(DropCellFinder), nameof(DropCellFinder.TradeDropSpot)),
                postfix: new HarmonyMethod(typeof(SkyLandingDeliveryCallersScenario), nameof(TradeProbe)) { priority = Priority.Last });
            try
            {
                var factions = Find.FactionManager.AllFactionsListForReading.Where(f => !f.IsPlayer && !f.Hidden && f.def.humanlikeFaction && !f.temporary).ToList();
                var hostile = factions.FirstOrDefault(f => f.HostileTo(Faction.OfPlayer));
                var ally = factions.FirstOrDefault(f => !f.HostileTo(Faction.OfPlayer));
                c.Event("factions", new { hostile = hostile?.def.defName, ally = ally?.def.defName });
                foreach (var (label, f, aid) in new[] { ("hostile", hostile, false), ("aid", ally, true) })
                {
                    if (f == null)
                    {
                        c.Check(label + " faction exists for the centre-drop control", false);
                        continue;
                    }
                    var got = CentreDrops(f, aid, 60);
                    var bare = SL2.Without(new[] { TradePatch }, () => CentreDrops(f, aid, 60));
                    c.Event("centre-drop", new { label, got.trade, got.other, got.tradeOk, got.tradePlateau, got.tradeUnreachable, got.sample,
                        control = new { bare.trade, bare.tradePlateau, bare.tradeUnreachable, bare.sample } });
                    c.Check(label + " centre drop: the real worker used the trade spot and got a reachable landing each time",
                        got.trade > 0 && got.tradeOk == got.trade && got.tradeUnreachable == 0,
                        new { got.trade, got.other, got.tradeOk, got.sample });
                    c.Check(label + " centre drop control: without the trade patch its trade-spot centres are on the plateau",
                        bare.trade > 0 && bare.tradePlateau > 0, new { bare.trade, bare.tradePlateau, bare.sample });
                }
            }
            finally
            {
                probe.UnpatchAll(probe.Id);
            }

            // Real deliveries with a way up: the orbital trade and a quest reward.
            ladder = RF.Spawn(c, "AB2_LadderUp", SL.PlateauLadder);
            Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
            var kind = DefDatabase<TraderKindDef>.AllDefs.First(d => d.orbital);
            ship = new TradeShip(kind);
            Map.passingShipManager.AddShip(ship);
            var silver = ThingMaker.MakeThing(ThingDefOf.Silver);
            silver.stackCount = SilverCount;
            tradeFrom = Rec.Spawns.Count;
            ship.GiveSoldThingToPlayer(silver, SilverCount, colonist);
            connectedFrom = Rec.Spawns.Count;
            Reward(ThingDefOf.Gold, GoldConnected);
            c.Event("connected-pods", Spawned(tradeFrom));
            ClearLetters();
        });
        UntilLanded("the connected trade and reward pods land");
        Until("the silver and gold are out of their pods", () => Stacks(ThingDefOf.Silver, SilverCount).Any() && Stacks(ThingDefOf.Gold, GoldConnected).Any(), 1500);
        Do(() =>
        {
            Map.passingShipManager.RemoveShip(ship);
            var silver = Stacks(ThingDefOf.Silver, SilverCount);
            var gold = Stacks(ThingDefOf.Gold, GoldConnected);
            c.Event("connected-cargo", new { pods = Spawned(tradeFrom), silver = Cargo(silver), gold = Cargo(gold) });
            c.Check("connected plateau: one trade pod and one reward pod, each stack delivered once where the colonist can reach it",
                Rec.Spawns.Count - tradeFrom == 2 && silver.Count == 1 && gold.Count == 1
                && colonist.CanReach(silver[0], PathEndMode.Touch, Danger.Deadly) && colonist.CanReach(gold[0], PathEndMode.Touch, Danger.Deadly),
                new { silver = Cargo(silver), gold = Cargo(gold) });
            ladder.Destroy();
            Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();

            // Scarce: only the disconnected plateau and the sealed pocket are explored.
            FogAllBut(SL.Plateau.Cells, Pocket.Cells);
            var relaxed = Measure("quest pods, only unreachable landings explored", 40, 6000, () => QuestPod());
            c.Check("quest pods with no reachable explored landing fall back to vanilla's relaxed random drop: legal unreachable landings",
                relaxed.t.Invalid == 0 && relaxed.t.Bad == 0 && relaxed.unreachable == relaxed.t.Total
                && relaxed.t.Get("plateau") + relaxed.t.Get("ground") == relaxed.t.Total,
                new { relaxed.msAvg, t = relaxed.t.Report() });
            // RandomDropSpot draws columns uniformly: the plateau has 2,346 explored cells, the pocket 81.
            c.Check("the relaxed fallback keeps vanilla's area-proportional draw (no extra preference for ground)",
                relaxed.t.Get("plateau") >= 30, new { plateau = relaxed.t.Get("plateau"), pocket = relaxed.t.Get("ground") });
            var fogOk = Measure("quest pods allowing fog, only unreachable landings explored", 40, 6500, () => QuestPod(true));
            c.Check("a quest pod that allows fog still takes a reachable landing first",
                fogOk.t.Invalid == 0 && fogOk.t.Bad == 0 && fogOk.unreachable == 0, new { fogOk.msAvg, t = fogOk.t.Report() });

            // Trade with no reachable alternative keeps vanilla's choice.
            int same = 0, kept = 0, pocket = 0;
            var pairs = new List<string>();
            double ms = 0;
            for (int i = 0; i < 20; i++)
            {
                Rand.PushState(8000 + i);
                IntVec3 vanilla;
                try { vanilla = SL2.Without(new[] { TradePatch }, () => DropCellFinder.TradeDropSpot(Map)); }
                finally { Rand.PopState(); }
                var sw = Stopwatch.StartNew();
                Rand.PushState(8000 + i);
                IntVec3 got;
                try { got = DropCellFinder.TradeDropSpot(Map); }
                finally { Rand.PopState(); }
                ms += sw.Elapsed.TotalMilliseconds;
                if (got == vanilla)
                    same++;
                if (got.IsValid && SL.Landing(Map, got))
                    kept++;
                if (Pocket.Contains(got))
                    pocket++;
                if (pairs.Count < 6)
                    pairs.Add(vanilla + " " + SL.Where(Map, vanilla) + " -> " + got + " " + SL.Where(Map, got));
            }
            c.Event("trade-no-reach", new { same, kept, pocket, msAvg = ms / 20, pairs });
            c.Check("trade with no reachable landing keeps vanilla's spot by the beacon priority, not a random disconnected pocket",
                same == 20 && kept == 20 && pocket == 0, new { same, kept, pocket, pairs });

            sparseFrom = Rec.Spawns.Count;
            Reward(ThingDefOf.Gold, GoldSparse);
            c.Event("sparse-pods", Spawned(sparseFrom));
        });
        UntilLanded("the sparse reward pod lands");
        Until("the sparse gold is out of its pod", () => Stacks(ThingDefOf.Gold, GoldSparse).Any(), 1500);
        Do(() =>
        {
            var gold = Stacks(ThingDefOf.Gold, GoldSparse);
            c.Event("sparse-cargo", new { pods = Spawned(sparseFrom), gold = Cargo(gold) });
            c.Check("scarce: the reward pod uses vanilla's relaxed fallback and its gold arrives once on an explored landing",
                Rec.Spawns.Count - sparseFrom == 1 && gold.Count == 1 && SL.Landing(Map, gold[0].Position) && !gold[0].Position.Fogged(Map),
                Cargo(gold));
            gold.ForEach(t => t.Destroy());

            // No fit: everything fogged. Vanilla returns Invalid and drops nothing.
            FogAllBut();
            var none = Measure("quest pods, fully fogged", 20, 9000, () => QuestPod());
            c.Check("fully fogged: quest pods find nothing (vanilla's Invalid)", none.t.Invalid == none.t.Total, none.t.Report());
            foggedFrom = Rec.Spawns.Count;
            Reward(ThingDefOf.Gold, GoldFogged);
            foggedEnd = Rec.Spawns.Count;
            RestoreFog();

            // Ground floor only: the same callers answer exactly as with the delivery patches removed.
            RF.SetMode("GroundFloorOnly");
            var nodeSpot = AccessTools.Method(typeof(RimWorld.QuestGen.QuestNode_GetDropSpot), "TryFindDropSpot");
            Func<IntVec3> node = () =>
            {
                var args = new object[] { Map, 10f, null };
                return (bool)nodeSpot.Invoke(new RimWorld.QuestGen.QuestNode_GetDropSpot(), args) ? (IntVec3)args[2] : IntVec3.Invalid;
            };
            var patches = new[] { TradePatch, QuestPatch, "Patch_QuestNode_GetDropSpot_ABDropSpot" };
            foreach (var (label, f) in new (string, Func<IntVec3>)[] { ("trade", () => DropCellFinder.TradeDropSpot(Map)), ("quest pod", () => QuestPod()), ("quest node", node) })
            {
                var with = Measure("ground only, " + label, 60, 9500, f);
                var without = SL2.Without(patches, () => Measure("ground only, " + label + ", delivery patches removed", 60, 9500, f));
                int same = with.cells.Zip(without.cells, (a, b) => a == b ? 1 : 0).Sum();
                c.Check("ground floor only: " + label + " spots match vanilla's for the same seeds, all on the ground floor",
                    same == 60 && with.cells.All(x => !x.IsValid || SL.BandOf(Map, x) == 1) && with.t.Invalid < 60,
                    new { same, t = with.t.Report() });
            }
            RF.SetMode("AllFloors");
        });
        Hold(60);
    }

    protected override void Verify(Context c)
    {
        var gold = Stacks(ThingDefOf.Gold, GoldFogged);
        c.Check("fully fogged: the reward signal spawns no pod and no gold, as in vanilla",
            foggedEnd == foggedFrom && gold.Count == 0, new { pods = foggedEnd - foggedFrom, gold = gold.Count });
    }
}

// ---------------------------------------------------------------------------------------------------------------------
// #163 phase 2c: the skyfaller cell search.

/// <summary>
/// `CellFinderLoose.TryFindSkyfallerCell` on the banded layout. Vanilla's near search (20 draws, then every cell of the
/// square) and not-edge search (1000 draws) are kept, measured in columns within a floor, and vanilla's validator sees
/// the landing each column ends on. Checks: nested searches see no projection, the returned cell is the one the
/// validator accepted, vanilla's vetoes still apply, local radius bounds, a radius as wide as the map still finds a
/// single legal cell, no-fit failures keep vanilla's out values, ground-only matches the unpatched search, other mods'
/// patches on the search and on `RandomCellWith` still run, and real meteorite and ship chunk incidents.
/// </summary>
public sealed class SkyfallerSearchScenario : SkyLandingCase
{
    public override string Id => "aasb.sky-landing.skyfaller-search";
    public override string Intent =>
        "The skyfaller cell search keeps vanilla's near and not-edge searches, validator and failures on landed columns measured within a floor";

    private const string Patch = "Patch_CellFinderLoose_ABSkyfallerCell";
    private static readonly MethodInfo MeteorFind = AccessTools.Method(typeof(IncidentWorker_MeteoriteImpact), "TryFindCell");
    private static readonly MethodInfo Search = AccessTools.Method(typeof(CellFinderLoose), nameof(CellFinderLoose.TryFindSkyfallerCell));
    private static readonly MethodInfo RandomCellWith = AccessTools.Method(typeof(CellFinderLoose), nameof(CellFinderLoose.RandomCellWith));

    private static readonly IntVec3 PlateauEdge = new IntVec3(69, 0, 150);
    private static readonly IntVec3 UnderPlateau = new IntVec3(45, 0, 94);
    private static readonly IntVec3 OpenGround = new IntVec3(110, 0, 95);
    private static readonly CellRect Cluttered = CellRect.FromLimits(30, 150, 37, 157);

    private static int randomCellWithCalls;
    private static Predicate<IntVec3> thirdPartyVeto;
    private static bool thirdPartyFail;

    public static void CountRandomCellWith() => randomCellWithCalls++;

    public static void ThirdPartyPrefix(ref Predicate<IntVec3> extraValidator)
    {
        if (thirdPartyVeto == null)
            return;
        var inner = extraValidator;
        var veto = thirdPartyVeto;
        extraValidator = x => veto(x) && (inner == null || inner(x));
    }

    public static void ThirdPartyPostfix(ref bool __result)
    {
        if (thirdPartyFail)
            __result = false;
    }

    private int meteorFrom, chunkFrom, realEnd;
    private readonly Dictionary<Skyfaller, int> rockBefore = new Dictionary<Skyfaller, int>();

    private int Mineables(IntVec3 at) =>
        GenRadial.RadialCellsAround(at, 4.9f, true).Count(x => x.InBounds(Map) && x.GetEdifice(Map)?.def.mineable == true);
    private readonly List<(int from, int to)> chunkGroups = new List<(int, int)>();

    private static T Seeded<T>(int seed, Func<T> f)
    {
        Rand.PushState(seed);
        try
        {
            return f();
        }
        finally
        {
            Rand.PopState();
        }
    }

    private bool Chunk(IntVec3 near, int dist, out IntVec3 r, Predicate<IntVec3> extra = null) =>
        CellFinderLoose.TryFindSkyfallerCell(ThingDefOf.ShipChunkIncoming, Map, ThingDefOf.ShipChunk.terrainAffordanceNeeded, out r, 10,
            near, dist, true, false, false, false, true, false, extra);

    private bool NotEdge(out IntVec3 r, Predicate<IntVec3> extra = null, bool roofed = true) =>
        CellFinderLoose.TryFindSkyfallerCell(ThingDefOf.ShipChunkIncoming, Map, ThingDefOf.ShipChunk.terrainAffordanceNeeded, out r, 10,
            default, -1, roofed, false, false, false, true, false, extra);

    private IntVec3 Meteor()
    {
        var args = new object[] { null, Map };
        return (bool)MeteorFind.Invoke(null, args) ? (IntVec3)args[0] : IntVec3.Invalid;
    }

    private int LocalDist(IntVec3 a, IntVec3 b)
    {
        var bands = SL.Bands(Map);
        return Math.Max(Math.Abs(a.x - b.x), Math.Abs(ABSkyTrace.LocalZ(bands, a) - ABSkyTrace.LocalZ(bands, b)));
    }

    private bool FootprintLanding(IntVec3 x, ThingDef sf) =>
        ABSkyLanding.FootprintIsLanding(Map, SL.Bands(Map), GenAdj.OccupiedRect(x, Rot4.North, sf.size));

    /// <summary>Why vanilla's validator (without the colonist and reach rules) would refuse <paramref name="x"/>, or null.</summary>
    private string Illegal(IntVec3 x, ThingDef sf, TerrainAffordanceDef affordance, bool roofed = true)
    {
        if (!x.IsValid)
            return "invalid";
        if (!FootprintLanding(x, sf))
            return "not-a-landing";
        foreach (var c in GenAdj.OccupiedRect(x, Rot4.North, sf.size))
        {
            if (!c.InBounds(Map) || c.Fogged(Map) || !c.Standable(Map))
                return "fogged-or-unstandable";
            if (!c.GetAffordances(Map).Contains(affordance))
                return "affordance";
            var roof = c.GetRoof(Map);
            if (roof != null && (roof.isThickRoof || !roofed))
                return "roof";
            if (c.GetFirstItem(Map) != null)
                return "item";
            if (c.GetFirstBuilding(Map) != null)
                return "building";
            if (c.GetFirstSkyfaller(Map) != null)
                return "skyfaller";
        }
        return x.DistanceToEdge(Map) < 10 ? "edge" : null;
    }

    /// <summary>Remove this mod's patches on the skyfaller search, run <paramref name="f"/>, put them back.</summary>
    private T WithoutOurSearchPatch<T>(Func<T> f, out int removedCount)
    {
        var info = Harmony.GetPatchInfo(Search);
        var removed = new List<(Patch patch, string kind)>();
        if (info != null)
        {
            removed.AddRange(info.Prefixes.Where(p => p.PatchMethod.DeclaringType.Name == Patch).Select(p => (p, "prefix")));
            removed.AddRange(info.Postfixes.Where(p => p.PatchMethod.DeclaringType.Name == Patch).Select(p => (p, "postfix")));
            removed.AddRange(info.Transpilers.Where(p => p.PatchMethod.DeclaringType.Name == Patch).Select(p => (p, "transpiler")));
            removed.AddRange(info.Finalizers.Where(p => p.PatchMethod.DeclaringType.Name == Patch).Select(p => (p, "finalizer")));
        }
        removedCount = removed.Count;
        foreach (var r in removed)
            new Harmony(r.patch.owner).Unpatch(Search, r.patch.PatchMethod);
        try
        {
            return f();
        }
        finally
        {
            foreach (var r in removed)
            {
                var hm = new HarmonyMethod(r.patch.PatchMethod, r.patch.priority, r.patch.before, r.patch.after);
                var h = new Harmony(r.patch.owner);
                switch (r.kind)
                {
                    case "prefix": h.Patch(Search, prefix: hm); break;
                    case "postfix": h.Patch(Search, postfix: hm); break;
                    case "transpiler": h.Patch(Search, transpiler: hm); break;
                    default: h.Patch(Search, finalizer: hm); break;
                }
            }
        }
    }

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            RF.SetMode("AllFloors");
            SL.Build(c);
            Colonist(SL.ColonistAt);
            var info = Harmony.GetPatchInfo(Search);
            c.Event("search-patches", new
            {
                prefixes = info?.Prefixes.Select(p => p.owner + ":" + p.PatchMethod.DeclaringType.Name).ToArray(),
                transpilers = info?.Transpilers.Select(p => p.owner + ":" + p.PatchMethod.DeclaringType.Name).ToArray(),
                finalizers = info?.Finalizers.Select(p => p.owner + ":" + p.PatchMethod.DeclaringType.Name).ToArray(),
            });
            var chunk = ThingDefOf.ShipChunkIncoming;
            var affordance = ThingDefOf.ShipChunk.terrainAffordanceNeeded;
            var bands = SL.Bands(Map);

            // 1. Nested searches: a random not-edge cell drawn inside the caller's validator is the same cell the same
            // seed gives outside any search.
            var expected = Enumerable.Range(0, 200).Select(k => Seeded(9000 + k, () => CellFinder.RandomNotEdgeCell(10, Map))).ToArray();
            var nestRows = new List<object>();
            bool nestOk = true;
            foreach (var (name, run) in new (string, Func<Predicate<IntVec3>, (bool, IntVec3)>)[]
            {
                ("not-edge", v => (NotEdge(out IntVec3 r, v), r)),
                ("near 5", v => (Chunk(OpenGround, 5, out IntVec3 r, v), r)),
                ("near 999999", v => (Chunk(Map.Center, 999999, out IntVec3 r, v), r)),
            })
            {
                int n = 0, diff = 0, asked = 0, notLanding = 0, nearEdge = 0;
                Predicate<IntVec3> nest = x =>
                {
                    asked++;
                    if (!FootprintLanding(x, chunk))
                        notLanding++;
                    if (x.DistanceToEdge(Map) < 10)
                        nearEdge++;
                    if (n < expected.Length)
                    {
                        int k = n++;
                        if (Seeded(9000 + k, () => CellFinder.RandomNotEdgeCell(10, Map)) != expected[k])
                            diff++;
                    }
                    return false;
                };
                var sw = Stopwatch.StartNew();
                var (found, r) = Seeded(4242, () => run(nest));
                double ms = sw.Elapsed.TotalMilliseconds;
                IntVec3 wantOut = name == "not-edge" ? IntVec3.Invalid : name == "near 5" ? OpenGround : Map.Center;
                bool after = Enumerable.Range(0, 20).All(k => Seeded(9000 + k, () => CellFinder.RandomNotEdgeCell(10, Map)) == expected[k]);
                bool ok = n > 0 && diff == 0 && after && notLanding == 0 && nearEdge == 0 && !found;
                nestOk &= ok;
                nestRows.Add(new { name, asked, compared = n, diff, after, notLanding, nearEdge, found, @out = r.ToString(),
                    wantOut = wantOut.ToString(), outOk = r == wantOut, ms, ok });
            }
            c.Event("nested", nestRows);
            c.Check("a random not-edge cell drawn inside the caller's validator matches the same seed outside the search; the validator only sees landings away from the floor's edge; refusing all fails",
                nestOk, nestRows);
            c.Check("a refused search keeps vanilla's out value: Invalid for the not-edge search, the requested centre for a near search (999999 included)",
                nestRows.All(o => (bool)o.GetType().GetProperty("outOk").GetValue(o)), nestRows);

            // 2. The returned cell is the cell the caller's validator accepted, and every cell it was shown is a landing.
            var acceptRows = new List<object>();
            bool acceptOk = true;
            foreach (var (name, run) in new (string, Func<Predicate<IntVec3>, (bool, IntVec3)>)[]
            {
                ("not-edge", v => (NotEdge(out IntVec3 r, v), r)),
                ("near 5 at the plateau edge", v => (Chunk(PlateauEdge, 5, out IntVec3 r, v), r)),
                ("near 999999", v => (Chunk(Map.Center, 999999, out IntVec3 r, v), r)),
            })
            {
                int same = 0, found = 0, notLanding = 0, illegal = 0;
                for (int s = 0; s < 200; s++)
                {
                    IntVec3 last = IntVec3.Invalid;
                    Predicate<IntVec3> pick = x =>
                    {
                        if (!FootprintLanding(x, chunk))
                            notLanding++;
                        bool ok = (x.x * 7 + x.z * 13) % 5 == 0;
                        if (ok)
                            last = x;
                        return ok;
                    };
                    var (f, r) = Seeded(5000 + s, () => run(pick));
                    if (!f)
                        continue;
                    found++;
                    if (r == last)
                        same++;
                    if (Illegal(r, chunk, affordance) != null)
                        illegal++;
                }
                bool good = found > 0 && same == found && notLanding == 0 && illegal == 0;
                acceptOk &= good;
                acceptRows.Add(new { name, found, same, notLanding, illegal, good });
            }
            c.Event("accepted-is-returned", acceptRows);
            c.Check("the returned cell is the landing the caller's validator accepted, and the validator only sees landings", acceptOk, acceptRows);

            // 3. Vanilla's own vetoes: items, buildings and the floor's edge. The caller accepts only a cluttered patch
            // of the plateau with one free strip, or only cells near the floor's edge.
            var steel = c.Def<ThingDef>("Steel");
            var placed = new List<Thing>();
            foreach (var cell in Cluttered)
            {
                if (cell.x <= 32)
                {
                    var t = ThingMaker.MakeThing(steel);
                    t.stackCount = 5;
                    placed.Add(GenSpawn.Spawn(t, cell, Map));
                }
                else if (cell.x <= 34)
                    placed.Add(RF.Spawn(c, "Wall", cell));
            }
            var clutterRows = new List<object>();
            int clutterBad = 0, clutterFound = 0;
            foreach (var (name, run) in new (string, Func<Predicate<IntVec3>, (bool, IntVec3)>)[]
            {
                ("near 999999", v => (Chunk(Map.Center, 999999, out IntVec3 r, v), r)),
                ("near 192 (map width)", v => (Chunk(Map.Center, Map.Size.x, out IntVec3 r, v), r)),
                ("near 5", v => (Chunk(new IntVec3(34, 0, 153), 5, out IntVec3 r, v), r)),
            })
            {
                var cells = new Dictionary<string, int>();
                for (int s = 0; s < 20; s++)
                {
                    var (f, r) = Seeded(6000 + s, () => run(x => Cluttered.Contains(x)));
                    if (!f)
                        continue;
                    clutterFound++;
                    string why = Illegal(r, chunk, affordance);
                    if (why != null)
                        clutterBad++;
                    string key = r + " " + (why ?? "legal");
                    cells.TryGetValue(key, out int k);
                    cells[key] = k + 1;
                }
                clutterRows.Add(new { name, cells });
            }
            c.Event("cluttered", clutterRows);
            c.Check("only the free strip of a cluttered patch is chosen: items, buildings and their footprints are refused", clutterFound > 0 && clutterBad == 0,
                new { clutterFound, clutterBad, clutterRows });
            foreach (var t in placed)
                if (!t.Destroyed)
                    t.Destroy();
            Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();

            Predicate<IntVec3> nearFloorEdge = x => ABSkyTrace.LocalZ(bands, x) < 10 || x.x < 10 || x.x >= Map.Size.x - 10;
            var (edgeNear, edgeNearOut) = Seeded(6100, () => (Chunk(Map.Center, 999999, out IntVec3 r, nearFloorEdge), r));
            var (edgeNotEdge, edgeNotEdgeOut) = Seeded(6101, () => (NotEdge(out IntVec3 r, nearFloorEdge), r));
            c.Event("edge-only", new { edgeNear, edgeNearOut = edgeNearOut.ToString(), edgeNotEdge, edgeNotEdgeOut = edgeNotEdgeOut.ToString() });
            c.Check("a caller that accepts only cells near a floor's edge gets no cell (vanilla's edge distance, measured within the floor)",
                !edgeNear && !edgeNotEdge && edgeNearOut == Map.Center && !edgeNotEdgeOut.IsValid,
                new { edgeNear, edgeNearOut = edgeNearOut.ToString(), edgeNotEdge, edgeNotEdgeOut = edgeNotEdgeOut.ToString() });

            // Orbital debris refuses roofed cells: never a roofed result.
            int roofed = 0, debris = 0;
            for (int s = 0; s < 300; s++)
            {
                var (f, r) = Seeded(6200 + s, () => (NotEdge(out IntVec3 x, null, false), x));
                if (!f)
                    continue;
                debris++;
                if (Illegal(r, chunk, affordance, false) != null)
                    roofed++;
            }
            c.Check("a search that refuses roofed cells never returns one (" + debris + " results)", debris > 0 && roofed == 0, new { debris, roofed });

            // 4. Near searches measure the radius in columns within a floor; each column lands where it lands.
            var nearRows = new List<object>();
            var nearWhere = new Dictionary<string, Dictionary<string, int>>();
            foreach (var (name, anchor) in new[] { ("plateau edge", PlateauEdge), ("under the plateau", UnderPlateau), ("open ground", OpenGround) })
            {
                var by = new Dictionary<string, int>();
                int found = 0, far = 0, illegal = 0;
                for (int s = 0; s < 300; s++)
                {
                    var (f, r) = Seeded(7000 + s, () => (Chunk(anchor, 5, out IntVec3 x), x));
                    if (!f)
                        continue;
                    found++;
                    if (LocalDist(r, anchor) > 5)
                        far++;
                    if (Illegal(r, chunk, affordance) != null)
                        illegal++;
                    string w = SL.Where(Map, r);
                    by.TryGetValue(w, out int k);
                    by[w] = k + 1;
                }
                nearWhere[name] = by;
                nearRows.Add(new { name, anchor = anchor.ToString(), found, far, illegal, by });
            }
            c.Event("near-local", nearRows);
            int F(string n, string w) => nearWhere[n].TryGetValue(w, out int v) ? v : 0;
            c.Check("near searches stay within 5 columns of the anchor within a floor, legal",
                nearRows.All(o => (int)o.GetType().GetProperty("far").GetValue(o) == 0 && (int)o.GetType().GetProperty("illegal").GetValue(o) == 0
                    && (int)o.GetType().GetProperty("found").GetValue(o) > 0), nearRows);
            c.Check("each column lands individually: near the plateau's edge some cells land on the plateau and some on the ground beside it; under the plateau they land on it",
                F("plateau edge", "plateau") > 0 && F("plateau edge", "ground") > 0
                && F("under the plateau", "plateau") == nearWhere["under the plateau"].Values.Sum()
                && F("open ground", "ground") == nearWhere["open ground"].Values.Sum(), nearWhere);

            // 5. A near search as wide as the map keeps vanilla's exhaustive second pass: a single legal cell is found.
            var singleRows = new List<object>();
            bool singleOk = true;
            // A legal ground landing: the first answer of a near search on open ground.
            IntVec3 groundTarget = Seeded(7999, () => Chunk(OpenGround, 5, out IntVec3 g) ? g : IntVec3.Invalid);
            foreach (int dist in new[] { Map.Size.x, 999999 })
            {
                foreach (var (name, target, want) in new[]
                {
                    ("plateau", new IntVec3(45, 0, 160), true), ("ground", groundTarget, true),
                    ("under the plateau", new IntVec3(45, 0, 100), false),
                })
                {
                    int hits = 0, outRoot = 0;
                    var sw = Stopwatch.StartNew();
                    for (int s = 0; s < 20; s++)
                    {
                        var (f, r) = Seeded(8000 + s, () => (Chunk(Map.Center, dist, out IntVec3 x, x2 => x2 == target), x));
                        if (f && r == target)
                            hits++;
                        if (!f && r == Map.Center)
                            outRoot++;
                    }
                    bool ok = want ? hits == 20 : hits == 0 && outRoot == 20;
                    singleOk &= ok;
                    singleRows.Add(new { dist, name, target = target.ToString(), why = Illegal(target, chunk, affordance), hits, outRoot, msPer = sw.Elapsed.TotalMilliseconds / 20, ok });
                }
            }
            c.Event("single-cell", singleRows);
            c.Check("a near search as wide as the map (192 and 999999) finds a lone legal landing every time and never a covered cell",
                singleOk, singleRows);

            // 6. Ground floor only: identical to the unpatched search for the same seed (near 5 and not-edge).
            RF.SetMode("GroundFloorOnly");
            Func<string> sample = () =>
            {
                var sb = new StringBuilder();
                for (int s = 0; s < 200; s++)
                {
                    sb.Append(Seeded(9500 + s, () => Chunk(OpenGround, 5, out IntVec3 r) ? r : IntVec3.Invalid));
                    sb.Append(Seeded(9700 + s, () => NotEdge(out IntVec3 r) ? r : IntVec3.Invalid));
                    sb.Append(Seeded(9900 + s, Meteor));
                    sb.Append(Seeded(10100 + s, () => NotEdge(out IntVec3 r, null, false) ? r : IntVec3.Invalid));
                }
                return sb.ToString();
            };
            string withPatch = sample();
            string withoutPatch = WithoutOurSearchPatch(sample, out int removedCount);
            var groundOnly = new SL.Places();
            for (int s = 0; s < 300; s++)
                groundOnly.Add(Map, Seeded(10300 + s, () => Chunk(Map.Center, 999999, out IntVec3 r) ? r : IntVec3.Invalid));
            c.Event("ground-only-parity", new { removedCount, with = RF.Hash(withPatch), without = RF.Hash(withoutPatch), length = withPatch.Length,
                wholeMap = groundOnly.Report() });
            c.Check("ground floor only: near and not-edge skyfaller searches match the unpatched search for the same seed",
                removedCount > 0 && withPatch == withoutPatch, new { removedCount, with = RF.Hash(withPatch), without = RF.Hash(withoutPatch) });
            c.Check("ground floor only: the whole-map ship chunk search answers ground cells",
                groundOnly.Total - groundOnly.Invalid > 0 && groundOnly.Bad == 0
                && groundOnly.By.Where(p => p.Key != "invalid")
                    .All(p => p.Key == "ground" || p.Key == "under-plateau" || p.Key.StartsWith("room") || p.Key == "under-mountaintop"),
                groundOnly.Report());

            // 7. Another mod's patch on RandomCellWith still runs when random drops are not projected.
            var third = new Harmony("aasb.test.third-party." + Id);
            try
            {
                third.Patch(RandomCellWith, prefix: new HarmonyMethod(typeof(SkyfallerSearchScenario), nameof(CountRandomCellWith)));
                randomCellWithCalls = 0;
                var groundDrops = new SL.Places();
                for (int s = 0; s < 100; s++)
                    groundDrops.Add(Map, Seeded(11000 + s, () => DropCellFinder.RandomDropSpot(Map)));
                int groundOnlyCalls = randomCellWithCalls;
                RF.SetMode("AllFloors");
                randomCellWithCalls = 0;
                for (int s = 0; s < 100; s++)
                    Seeded(11000 + s, () => DropCellFinder.RandomDropSpot(Map));
                int allFloorsCalls = randomCellWithCalls;
                c.Event("random-cell-with", new { groundOnlyCalls, allFloorsCalls, groundDrops = groundDrops.Report() });
                c.Check("ground floor only: RandomDropSpot still goes through CellFinderLoose.RandomCellWith (another mod's prefix ran)",
                    groundOnlyCalls >= 100 && groundDrops.Bad == 0, new { groundOnlyCalls, allFloorsCalls });

                // 8. Another mod's prefix that adds a veto, and a postfix that refuses, both still apply.
                third.Patch(Search, prefix: new HarmonyMethod(typeof(SkyfallerSearchScenario), nameof(ThirdPartyPrefix)) { priority = Priority.High },
                    postfix: new HarmonyMethod(typeof(SkyfallerSearchScenario), nameof(ThirdPartyPostfix)));
                thirdPartyVeto = x => x.x >= 96;
                int vetoFound = 0, vetoBroken = 0, edgeFound = 0;
                for (int s = 0; s < 100; s++)
                {
                    foreach (var (f, r) in new[]
                    {
                        Seeded(12000 + s, () => (Chunk(Map.Center, 999999, out IntVec3 x), x)),
                        Seeded(12200 + s, () => (NotEdge(out IntVec3 x), x)),
                        Seeded(12400 + s, () => { IntVec3 m = Meteor(); return (m.IsValid, m); }),
                    })
                    {
                        if (!f)
                            continue;
                        vetoFound++;
                        if (r.x < 96)
                            vetoBroken++;
                    }
                    if (Seeded(12600 + s, () => Chunk(PlateauEdge, 5, out IntVec3 _)))
                        edgeFound++;
                }
                thirdPartyVeto = null;
                thirdPartyFail = true;
                int failFound = Enumerable.Range(0, 20).Count(s => Seeded(12800 + s, () => Chunk(Map.Center, 999999, out IntVec3 _) || NotEdge(out IntVec3 _)));
                thirdPartyFail = false;
                c.Event("third-party", new { vetoFound, vetoBroken, edgeFound, failFound });
                c.Check("another mod's added veto and refusing postfix on the skyfaller search still apply",
                    vetoFound > 0 && vetoBroken == 0 && edgeFound == 0 && failFound == 0, new { vetoFound, vetoBroken, edgeFound, failFound });
            }
            finally
            {
                thirdPartyVeto = null;
                thirdPartyFail = false;
                third.UnpatchAll(third.Id);
                RF.SetMode("AllFloors");
            }

            // 9. Real callers: meteorites (one carrier with its contents) and ship chunks (the first chunk searches the
            // whole map, the rest within 5 of it).
            ClearLetters();
            meteorFrom = Rec.Spawns.Count;
            for (int i = 0; i < 4; i++)
            {
                int from = Rec.Spawns.Count;
                Fire("MeteoriteImpact");
                foreach (var s in Rec.Spawns.Skip(from))
                    rockBefore[s.thing] = Mineables(s.cell);
            }
            chunkFrom = Rec.Spawns.Count;
            for (int i = 0; i < 3; i++)
            {
                int from = Rec.Spawns.Count;
                Fire("ShipChunkDrop");
                chunkGroups.Add((from, Rec.Spawns.Count));
            }
            realEnd = Rec.Spawns.Count;
            c.Event("real-skyfallers", Spawned(meteorFrom));
        });
        UntilLanded("the real meteorites and ship chunks land", 4000);
        Do(() =>
        {
            ClearLetters();
            // No fit: the whole map fogged. Vanilla's callers fail and spawn nothing.
            var fogged = Map.AllCells.Where(x => x.Fogged(Map)).ToHashSet();
            Map.fogGrid.Refog(CellRect.WholeMap(Map));
            int from = Rec.Spawns.Count;
            bool meteor = Fire("MeteoriteImpact");
            bool chunkCan = DefDatabase<IncidentDef>.GetNamed("ShipChunkDrop").Worker.CanFireNow(new IncidentParms { target = Map });
            bool chunk = Fire("ShipChunkDrop");
            int spawned = Rec.Spawns.Count - from;
            foreach (var x in Map.AllCells)
                if (!fogged.Contains(x))
                    Map.fogGrid.Unfog(x);
            Ctx.Event("no-fit-real", new { meteor, chunkCan, chunk, spawned });
            Ctx.Check("no fit (whole map fogged): the meteorite and ship chunk incidents fail and spawn nothing", !meteor && !chunkCan && !chunk && spawned == 0,
                new { meteor, chunkCan, chunk, spawned });
            ClearLetters();
        });
    }

    private bool Fire(string defName)
    {
        var def = DefDatabase<IncidentDef>.GetNamed(defName);
        bool ok = def.Worker.TryExecute(new IncidentParms { target = Map, forced = true });
        Ctx.Event("incident", new { defName, ok });
        return ok;
    }

    protected override void Verify(Context c)
    {
        var meteors = Rec.Spawns.Skip(meteorFrom).Take(chunkFrom - meteorFrom).ToList();
        var rows = new List<object>();
        bool meteorOk = meteors.Count == 4;
        foreach (var m in meteors)
        {
            int before = rockBefore.TryGetValue(m.thing, out int b) ? b : -1, after = Mineables(m.cell);
            bool ok = m.def == ThingDefOf.MeteoriteIncoming.defName && Rec.LandingAtSpawn[m.thing] && before >= 0 && after > before;
            meteorOk &= ok;
            rows.Add(new { m.def, cell = m.cell.ToString(), where = SL.Where(Map, m.cell), landing = Rec.LandingAtSpawn[m.thing], before, after, ok });
        }
        c.Event("real-meteorites", rows);
        c.Check("four real meteorites each landed on a landing and left new rock around it", meteorOk, rows);

        var chunkRows = new List<object>();
        bool chunkOk = chunkGroups.Count == 3;
        foreach (var (from, to) in chunkGroups)
        {
            var group = Rec.Spawns.Skip(from).Take(to - from).ToList();
            if (group.Count == 0)
            {
                chunkOk = false;
                continue;
            }
            var first = group[0].cell;
            foreach (var s in group)
            {
                bool landed = Rec.LandingAtSpawn[s.thing];
                bool near = LocalDist(s.cell, first) <= 5;
                bool chunkThere = GenAdj.OccupiedRect(s.cell, Rot4.North, ThingDefOf.ShipChunkIncoming.size)
                    .Any(x => x.GetThingList(Map).Any(t => t.def == ThingDefOf.ShipChunk));
                bool ok = s.def == ThingDefOf.ShipChunkIncoming.defName && landed && near && chunkThere;
                chunkOk &= ok;
                chunkRows.Add(new { first = first.ToString(), cell = s.cell.ToString(), where = SL.Where(Map, s.cell), landed, localDist = LocalDist(s.cell, first), chunkThere, ok });
            }
        }
        c.Event("real-ship-chunks", chunkRows);
        c.Check("three real ship chunk drops: every chunk landed on a landing within 5 columns of the first, and a ship chunk is there", chunkOk, chunkRows);
    }
}

// ---------------------------------------------------------------------------------------------------------------------

/// <summary>The cell each incoming skyfaller was asked to spawn at, before any mod's prefix changed it.</summary>
public static class DirectAsk
{
    public static readonly Dictionary<Thing, IntVec3> Asked = new Dictionary<Thing, IntVec3>();

    public static void Prefix(Thing newThing, IntVec3 loc)
    {
        if (newThing is Skyfaller s && s.def.skyfaller != null && !s.def.skyfaller.reversed)
            Asked[newThing] = loc;
    }
}

/// <summary>The shuttle arrival being started, the cell vanilla's landing spot search gave, and the arrival's cell when
/// each passenger left the world.</summary>
public static class ArriveWatch
{
    public static ShipJob_Arrive Current;
    public static readonly Dictionary<ShipJob_Arrive, (IntVec3 start, IntVec3 chosen, IntVec3 atTransfer)> Jobs =
        new Dictionary<ShipJob_Arrive, (IntVec3, IntVec3, IntVec3)>();

    public static void StartPrefix(ShipJob_Arrive __instance)
    {
        Current = __instance;
        Jobs[__instance] = (__instance.cell, IntVec3.Invalid, IntVec3.Invalid);
    }

    public static void StartFinalizer() => Current = null;

    public static void BestPostfix(IntVec3 __result)
    {
        if (Current != null && Jobs.TryGetValue(Current, out var j))
            Jobs[Current] = (j.start, __result, j.atTransfer);
    }

    public static void RemovePawnPrefix()
    {
        if (Current != null && Jobs.TryGetValue(Current, out var j) && !j.atTransfer.IsValid)
            Jobs[Current] = (j.start, j.chosen, Current.cell);
    }
}

/// <summary>
/// #163 phase 2e: the spawn backstop for skyfallers other than pods, and the shuttle arrival cell. With all floors, a
/// forced direct spawn (dev tools, other mods) under a surface or in the basement takes the surface above in the same
/// column; open air and blocked columns are kept exactly as asked (removed before impact); a gap is left; no neighbour
/// is substituted for a column end that is not standable. "Ground floor only" keeps the older rule. Shuttle arrivals
/// (ShipJob_Arrive: chosen, explicit plateau, covered, open air, Royalty beacon zones) take their column's fall end
/// before the passengers leave the world, and are followed through impact with a named passenger and silver. Projected
/// shuttle footprints at the plateau's cliff edges (north and east rotations), a blocked corner and a beacon zone across
/// the plateau's edge are recorded. Crashed ship parts and quest skyfallers keep their gated cells. Callers that choose
/// cells without the gates (the flying-animal cell, the mechanoid signal chunk cell, the large building cell finder) are
/// sampled for covered cells and open air.
/// </summary>
public sealed class SkyLandingDirectScenario : SkyLandingCase
{
    public override string Id => "aasb.sky-landing.direct-skyfallers";
    public override string Intent => "Non-pod skyfallers spawned directly: only a covered cell changes, to its column's fall end; shuttle arrivals take the fall end before passengers transfer; real callers keep theirs";

    private Harmony ask;
    private readonly List<(string name, Skyfaller s, List<Thing> contents, Func<IntVec3, bool> placeOk)> tracked =
        new List<(string, Skyfaller, List<Thing>, Func<IntVec3, bool>)>();
    private readonly List<(string name, int from, int to)> realGroups = new List<(string, int, int)>();
    private readonly Dictionary<string, ShipJob_Arrive> arrivals = new Dictionary<string, ShipJob_Arrive>();
    private readonly HashSet<string> footprintRows = new HashSet<string>();
    private readonly List<Thing> cleanup = new List<Thing>();
    private readonly List<object> forcedRows = new List<object>();
    private bool forcedOk = true;

    public override string[] RequiredDefs =>
        new[] { "AB2_LadderUp", "Granite", "Wall", "Door", "Steel", "PowerConduit", "Silver", "Shuttle", "ShipChunk" };

    public override void Setup(Context c)
    {
        DirectAsk.Asked.Clear();
        ask = new Harmony("aasb.test.sky-landing.direct-ask");
        ask.Patch(AccessTools.Method(typeof(GenSpawn), nameof(GenSpawn.Spawn), new[]
            {
                typeof(Thing), typeof(IntVec3), typeof(Map), typeof(Rot4), typeof(WipeMode), typeof(bool), typeof(bool)
            }),
            prefix: new HarmonyMethod(typeof(DirectAsk), nameof(DirectAsk.Prefix)) { priority = Priority.First });
        ArriveWatch.Jobs.Clear();
        ArriveWatch.Current = null;
        ask.Patch(AccessTools.Method(typeof(ShipJob_Arrive), nameof(ShipJob_Arrive.TryStart)),
            prefix: new HarmonyMethod(typeof(ArriveWatch), nameof(ArriveWatch.StartPrefix)) { priority = Priority.First },
            finalizer: new HarmonyMethod(typeof(ArriveWatch), nameof(ArriveWatch.StartFinalizer)));
        ask.Patch(AccessTools.Method(typeof(DropCellFinder), nameof(DropCellFinder.GetBestShuttleLandingSpot),
                new[] { typeof(Map), typeof(Faction), typeof(Thing).MakeByRefType() }),
            postfix: new HarmonyMethod(typeof(ArriveWatch), nameof(ArriveWatch.BestPostfix)) { priority = Priority.Last });
        ask.Patch(AccessTools.Method(typeof(WorldPawns), nameof(WorldPawns.RemovePawn)),
            prefix: new HarmonyMethod(typeof(ArriveWatch), nameof(ArriveWatch.RemovePawnPrefix)) { priority = Priority.First });
        base.Setup(c);
    }

    public override void Teardown(Context c)
    {
        ask?.UnpatchAll(ask.Id);
        DirectAsk.Asked.Clear();
        ArriveWatch.Jobs.Clear();
        ArriveWatch.Current = null;
        base.Teardown(c);
    }

    private IntVec3 Asked(Thing s) => DirectAsk.Asked.TryGetValue(s, out var a) ? a : IntVec3.Invalid;

    private static Thing Named(ThingDef def, int count = 1)
    {
        var t = ThingMaker.MakeThing(def, def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null);
        t.stackCount = count;
        return t;
    }

    private string Foot(Skyfaller s, IntVec3 at)
    {
        var bands = SL.Bands(Map);
        Rot4 rot = ABSkyTrace.EffectiveRotation(s, s.Rotation);
        var rect = GenAdj.OccupiedRect(at, rot, s.def.size);
        return rot.ToStringHuman() + " " + rect + (ABSkyLanding.FootprintIsLanding(Map, bands, rect) ? " landing" : " not-landing");
    }

    /// <summary>Spawn a skyfaller directly, as a dev tool or another mod would, and check where it went.</summary>
    private Skyfaller Force(string mode, string name, ThingDef def, Thing content, IntVec3 at, Func<IntVec3, bool> ok,
        string want, bool land)
    {
        var s = SkyfallerMaker.MakeSkyfaller(def, content);
        bool landingAsked = SL.Landing(Map, at);
        string column = ABSkyTrace.Column(Map, SL.Bands(Map), at, true).ToString();
        GenSpawn.Spawn(s, at, Map);
        IntVec3 got = s.Position;
        bool good = s.Spawned && Asked(s) == at && ok(got);
        forcedOk &= good;
        forcedRows.Add(new { mode, name, def = def.defName, asked = at.ToString(), askedWhere = SL.Where(Map, at), landingAsked, column,
            got = got.ToString(), where = SL.Where(Map, got), moved = got != at, foot = Foot(s, got), want, ok = good });
        if (land)
            tracked.Add((mode + " " + name, s, new List<Thing> { content }, x => !SL.Bands(Map).InGutter(x)));
        else
            s.Destroy(DestroyMode.Vanish);
        return s;
    }

    private bool Fire(string defName)
    {
        var def = DefDatabase<IncidentDef>.GetNamed(defName);
        bool ok = def.Worker.TryExecute(new IncidentParms { target = Map, forced = true, points = 300f });
        Ctx.Event("incident", new { defName, ok });
        return ok;
    }

    private string realGroupsPending;

    private void Real(string name, Action act)
    {
        realGroupsPending = name;
        int from = Rec.Spawns.Count;
        try
        {
            act();
        }
        catch (Exception e)
        {
            Ctx.Event("real-caller-threw", new { name, e = e.ToString() });
            Ctx.Check(name + ": the caller ran", false, e.Message);
        }
        realGroups.Add((name, from, Rec.Spawns.Count));
    }

    private TransportShip Shuttle(string name, IntVec3 cell, out List<Thing> contents, Rot4? rot = null)
    {
        var passenger = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer,
            forceGenerateNewPawn: true, canGeneratePawnRelations: false));
        passenger.relations?.ClearAllRelations();
        Track(passenger);
        Find.WorldPawns.PassToWorld(passenger);
        var silver = Named(ThingDefOf.Silver, 77);
        contents = new List<Thing> { passenger, silver };
        var shuttle = ThingMaker.MakeThing(ThingDefOf.Shuttle);
        if (rot.HasValue)
            shuttle.Rotation = rot.Value;
        var ship = TransportShipMaker.MakeTransportShip(TransportShipDefOf.Ship_Shuttle, contents, shuttle);
        contents = new List<Thing>(contents) { shuttle };
        Ctx.Event("shuttle-made", new { name, passenger = passenger.ThingID, world = passenger.IsWorldPawn(), silver = silver.ThingID });
        var before = new HashSet<ShipJob_Arrive>(ArriveWatch.Jobs.Keys);
        ship.ArriveAt(cell, Map.Parent);
        var job = ArriveWatch.Jobs.Keys.FirstOrDefault(j => !before.Contains(j));
        if (job != null)
            arrivals[realGroupsPending] = job;
        return ship;
    }

    private List<Thing> Beacons(IntVec3 corner, int span)
    {
        var made = new List<Thing>();
        foreach (var off in new[] { IntVec3.Zero, new IntVec3(span, 0, 0), new IntVec3(0, 0, span), new IntVec3(span, 0, span) })
        {
            IntVec3 at = corner + off;
            FloorEdgesFixture.Clear(Map, at);
            var b = ThingMaker.MakeThing(ThingDefOf.ShipLandingBeacon);
            b.SetFaction(Faction.OfPlayer);
            GenSpawn.Spawn(b, at, Map);
            var power = b.TryGetComp<CompPowerTrader>();
            if (power != null)
                power.PowerOn = true;
            made.Add(b);
        }
        foreach (var b in made)
            b.TryGetComp<CompShipLandingBeacon>()?.EstablishConnections();
        return made;
    }

    private SL.Places Sample(int n, Func<IntVec3> one, out int covered, out int openAir)
    {
        var t = new SL.Places();
        covered = 0;
        openAir = 0;
        var bands = SL.Bands(Map);
        for (int i = 0; i < n; i++)
        {
            IntVec3 x = one();
            t.Add(Map, x);
            if (!x.IsValid)
                continue;
            var r = ABSkyTrace.Column(Map, bands, x, true);
            if (r.Lands && r.Band > bands.BandOf(x))
                covered++;
            if (x.GetTerrain(Map).defName == "AB_OpenAir")
                openAir++;
        }
        return t;
    }

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            RF.SetMode("AllFloors");
            SL.Build(c);
            Colonist(SL.ColonistAt);
            var bands = SL.Bands(Map);
            var chunk = ThingDefOf.ShipChunkIncoming;
            IntVec3 Col(IntVec3 at) => ABSkyTrace.Column(Map, bands, at, true).Cell;

            // All floors, forced direct spawns.
            string m = "all-floors";
            Force(m, "open air (dev or third-party raw spawn)", chunk, Named(ThingDefOf.ShipChunk), new IntVec3(100, 0, 160), x => x == new IntVec3(100, 0, 160), "kept, removed before impact", false);
            Force(m, "open air beside the plateau's top edge", chunk, Named(ThingDefOf.ShipChunk), new IntVec3(45, 0, 184), x => x == new IntVec3(45, 0, 184), "kept, removed before impact", false);
            Force(m, "under the plateau", chunk, Named(ThingDefOf.ShipChunk), new IntVec3(45, 0, 95), x => x == new IntVec3(45, 0, 159), "plateau above", true);
            IntVec3 basement = new IntVec3(150, 0, 30);
            IntVec3 basementEnd = Col(basement);
            Force(m, "basement room", chunk, Named(ThingDefOf.ShipChunk), basement, x => x == basementEnd && SL.BandOf(Map, x) == 1, "column end " + basementEnd, true);
            Force(m, "inside rock under the mountaintop", chunk, Named(ThingDefOf.ShipChunk), new IntVec3(160, 0, 108), x => x == new IntVec3(160, 0, 172), "mountaintop above", false);
            Force(m, "basement under the room wall (blocked column)", chunk, Named(ThingDefOf.ShipChunk), new IntVec3(122, 0, 21), x => x == new IntVec3(122, 0, 21), "kept", false);
            Force(m, "room wall (blocked column)", chunk, Named(ThingDefOf.ShipChunk), new IntVec3(122, 0, 85), x => x == new IntVec3(122, 0, 85), "kept", false);
            Force(m, "bare wall top (blocked)", chunk, Named(ThingDefOf.ShipChunk), new IntVec3(122, 0, 150), x => x == new IntVec3(122, 0, 150), "kept", false);
            Force(m, "gap", chunk, Named(ThingDefOf.ShipChunk), new IntVec3(100, 0, 126), x => !bands.InGutter(x) && SL.Landing(Map, x), "out of the gap", false);
            Force(m, "control: plateau", chunk, Named(ThingDefOf.ShipChunk), new IntVec3(30, 0, 170), x => x == new IntVec3(30, 0, 170), "kept", false);
            Force(m, "control: open ground", chunk, Named(ThingDefOf.ShipChunk), new IntVec3(90, 0, 96), x => x == new IntVec3(90, 0, 96), "kept", false);
            Force(m, "control: punchable room roof", chunk, Named(ThingDefOf.ShipChunk), new IntVec3(128, 0, 86), x => x == new IntVec3(128, 0, 86), "kept", false);
            bool shuttles = ThingDefOf.ShuttleIncoming != null && TransportShipDefOf.Ship_Shuttle != null;
            c.Event("shuttles", shuttles);
            if (shuttles)
            {
                var eastShuttle = Named(ThingDefOf.Shuttle);
                eastShuttle.Rotation = Rot4.East;
                Force(m, "east shuttle under the plateau", ThingDefOf.ShuttleIncoming, eastShuttle, new IntVec3(60, 0, 95), x => x == new IntVec3(60, 0, 159), "plateau above, same column", true);
                var eastShuttle2 = Named(ThingDefOf.Shuttle);
                eastShuttle2.Rotation = Rot4.East;
                Force(m, "east shuttle raw spawn on open air (third-party bypass of the arrival)", ThingDefOf.ShuttleIncoming, eastShuttle2, new IntVec3(100, 0, 170), x => x == new IntVec3(100, 0, 170), "kept, removed before impact", false);
            }

            // A rock chunk lying on the plateau: the fall under it ends on the chunk's cell, which is not standable.
            GenSpawn.Spawn(ThingMaker.MakeThing(c.Def<ThingDef>("ChunkGranite")), new IntVec3(40, 0, 165), Map);
            c.Event("chunk-on-plateau", new { standable = new IntVec3(40, 0, 165).Standable(Map) });
            Force(m, "under a rock chunk on the plateau (end not standable)", chunk, Named(ThingDefOf.ShipChunk), new IntVec3(40, 0, 101),
                x => x == new IntVec3(40, 0, 165) && !x.Standable(Map), "the chunk's cell, no neighbour", true);

            // Ground floor only, forced direct spawns: the older rule (column, then a standable neighbour) is kept.
            RF.SetMode("GroundFloorOnly");
            m = "ground-only";
            Force(m, "plateau", chunk, Named(ThingDefOf.ShipChunk), new IntVec3(30, 0, 170), x => x == new IntVec3(30, 0, 106), "ground below", false);
            Force(m, "mountaintop over rock", chunk, Named(ThingDefOf.ShipChunk), new IntVec3(160, 0, 172), x => SL.BandOf(Map, x) == 1 && x.Standable(Map) && x != new IntVec3(160, 0, 108), "a standable ground cell near the rock below (unchanged)", true);
            Force(m, "open air", chunk, Named(ThingDefOf.ShipChunk), new IntVec3(100, 0, 160), x => x == new IntVec3(100, 0, 96), "ground below", false);
            Force(m, "basement room", chunk, Named(ThingDefOf.ShipChunk), basement, x => x == new IntVec3(150, 0, 94), "ground above", false);
            Force(m, "ground under the plateau", chunk, Named(ThingDefOf.ShipChunk), new IntVec3(45, 0, 95), x => x == new IntVec3(45, 0, 95), "kept", false);
            Force(m, "gap", chunk, Named(ThingDefOf.ShipChunk), new IntVec3(100, 0, 126), x => !bands.InGutter(x) && SL.BandOf(Map, x) == 1, "out of the gap", false);
            RF.SetMode("AllFloors");
            c.Event("forced", forcedRows);
            c.Check("forced non-pod skyfallers: open air and blocked columns kept exactly; a surface above takes the column's fall end with no neighbour; ground only and a gap keep the older rule",
                forcedOk, forcedRows);

            // Real callers, all floors.
            bool mechs = Faction.OfMechanoids != null;
            c.Event("mechanoid-faction", mechs);
            for (int i = 0; i < 2; i++)
            {
                Real("crashed ship part (defoliator) " + i, () => Fire("DefoliatorShipPartCrash"));
                Real("crashed ship part (psychic) " + i, () => Fire("PsychicEmanatorShipPartCrash"));
            }
            for (int i = 0; i < 2 && shuttles; i++)
            {
                List<Thing> contents = null;
                Real("shuttle arrival, chosen cell " + i, () => Shuttle("chosen " + i, IntVec3.Invalid, out contents));
                TrackLast(contents);
            }
            if (shuttles)
            {
                List<Thing> contents = null;
                Real("shuttle arrival, explicit plateau cell", () => Shuttle("explicit plateau", new IntVec3(60, 0, 170), out contents));
                TrackLast(contents);
                Real("shuttle arrival, explicit cell under the plateau", () => Shuttle("explicit under", new IntVec3(32, 0, 85), out contents));
                TrackLast(contents);
                Real("shuttle arrival, explicit open-air cell", () => Shuttle("explicit open air", new IntVec3(100, 0, 150), out contents));
                TrackLast(contents);
                Real("shuttle arrival, explicit open-air cell over the plateau's top edge", () => Shuttle("explicit open air top", new IntVec3(45, 0, 184), out contents));
                TrackLast(contents);

                // Projected footprints (Shuttle 5x3): anchors under the plateau whose footprint at the column end crosses
                // the plateau's east cliff (north), its north cliff (east-rotated), or a blocked corner.
                foreach (var (name, at, rot) in new[]
                {
                    ("footprint: explicit cell under the plateau, east cliff edge", new IntVec3(69, 0, 90), Rot4.North),
                    ("footprint: explicit east-rotated cell under the plateau, north cliff edge", new IntVec3(40, 0, 115), Rot4.East),
                })
                {
                    footprintRows.Add(name);
                    Real(name, () => Shuttle(name, at, out contents, rot));
                    TrackLast(contents);
                }
                FloorEdgesFixture.Clear(Map, new IntVec3(52, 0, 165));
                RF.Spawn(c, "Wall", new IntVec3(52, 0, 165));
                c.Event("corner-wall", new { landing = SL.Landing(Map, new IntVec3(52, 0, 165)),
                    column = ABSkyTrace.Column(Map, bands, new IntVec3(52, 0, 101), true).ToString() });
                const string corner = "footprint: explicit cell under the plateau, wall on a footprint corner";
                footprintRows.Add(corner);
                Real(corner, () => Shuttle(corner, new IntVec3(50, 0, 100), out contents));
                TrackLast(contents);
            }
            foreach (var (name, safe, zone) in new[] { ("quest skyfaller, safe spot", true, false), ("quest skyfaller, random drop spot", false, false),
                ("quest skyfaller, landing zone first", false, true) })
            {
                var content = Named(ThingDefOf.ShipChunk);
                var part = new QuestPart_SpawnThing
                {
                    thing = SkyfallerMaker.MakeSkyfaller(ThingDefOf.ShipChunkIncoming, content),
                    mapParent = Map.Parent,
                    inSignal = "aasb.direct-skyfallers.spawn",
                    lookForSafeSpot = safe,
                    tryLandInShipLandingZone = zone,
                };
                part.quest = new Quest { root = new QuestScriptDef() };
                Real(name, () => part.Notify_QuestSignalReceived(new Signal(part.inSignal)));
                TrackLast(new List<Thing> { content });
            }

            // Cell choices made without the gates: which of them ask for a covered cell or open air.
            var choices = new List<object>();
            var flyer = Sample(400, () => CellFinderLoose.TryGetRandomCellWith(x => x.Walkable(Map) && !x.Fogged(Map) && !x.Roofed(Map)
                && x.GetEdifice(Map) == null && Map.reachability.CanReachMapEdge(x, TraverseParms.For(TraverseMode.ByPawn, Danger.Some)),
                Map, 1000, out IntVec3 r) ? r : IntVec3.Invalid, out int flyerCovered, out int flyerAir);
            choices.Add(new { caller = "WildAnimalSpawner fly-in cell", covered = flyerCovered, openAir = flyerAir, t = flyer.Report() });
            var canLand = AccessTools.Method(typeof(QuestNode_Root_MechanoidSignal), "CanLandHere");
            var node = new QuestNode_Root_MechanoidSignal();
            var spots = new List<IntVec3>();
            var signal = Sample(300, () => CellFinder.RandomClosewalkCellNear(new IntVec3(75, 0, 95), Map, 15,
                x => (bool)canLand.Invoke(node, new object[] { x, Map, false, spots })), out int signalCovered, out int signalAir);
            choices.Add(new { caller = "mechanoid signal chunk cell (closewalk near a ground root by the plateau)", covered = signalCovered, openAir = signalAir, t = signal.Report() });
            var parms = QuestNode_Root_UnnaturalDarkness.NoctolithSpawnParms.ForThing(ThingDefOf.ShipChunk);
            parms.overrideSize = new IntVec2(3, 3);
            var large = Sample(200, () => LargeBuildingCellFinder.TryFindCell(out IntVec3 r2, Map, parms) ? r2 : IntVec3.Invalid,
                out int largeCovered, out int largeAir);
            choices.Add(new { caller = "LargeBuildingCellFinder (noctolith parms, 3x3)", covered = largeCovered, openAir = largeAir, t = large.Report() });
            c.Event("ungated-choices", choices);
            c.Check("no ungated caller asks for open air", flyerAir == 0 && signalAir == 0 && largeAir == 0, choices);

            // Royalty landing beacons: vanilla's zone search does not consult the gates.
            c.Event("royalty", ModsConfig.RoyaltyActive);
            if (ModsConfig.RoyaltyActive)
            {
                var under = Beacons(new IntVec3(25, 0, 75), 10);
                bool zone = DropCellFinder.TryFindShipLandingArea(Map, out IntVec3 zc, out Thing blocking);
                c.Event("beacon-zone-under-plateau", new { zone, centre = zc.ToString(), where = SL.Where(Map, zc), blocking = blocking?.ToString() });
                List<Thing> contents = null;
                Real("shuttle arrival, beacon zone under the plateau", () => Shuttle("beacon under", IntVec3.Invalid, out contents));
                TrackLast(contents);
                under.ForEach(b => b.Destroy());
                beaconUnder = zc;

                // A beacon zone across the plateau's east edge: part of it is under the plateau, part has open sky.
                var across = Beacons(new IntVec3(64, 0, 75), 12);
                bool zone2 = DropCellFinder.TryFindShipLandingArea(Map, out IntVec3 zc2, out Thing blocking2);
                c.Event("beacon-zone-across-the-edge", new { zone = zone2, centre = zc2.ToString(), where = SL.Where(Map, zc2), blocking = blocking2?.ToString() });
                const string acrossName = "footprint: shuttle arrival, beacon zone across the plateau's east edge";
                footprintRows.Add(acrossName);
                Real(acrossName, () => Shuttle("beacon across", IntVec3.Invalid, out contents));
                TrackLast(contents);
                across.ForEach(b => b.Destroy());
            }
        });
        UntilLanded("every skyfaller lands", 4000);
        Do(() =>
        {
            if (!ModsConfig.RoyaltyActive)
                return;
            // Ground floor only: a beacon zone on the plateau.
            RF.SetMode("GroundFloorOnly");
            var top = Beacons(new IntVec3(22, 0, 160), 10);
            bool zone = DropCellFinder.TryFindShipLandingArea(Map, out IntVec3 zc, out Thing blocking);
            Ctx.Event("beacon-zone-plateau-ground-only", new { zone, centre = zc.ToString(), where = SL.Where(Map, zc), blocking = blocking?.ToString() });
            beaconTop = zc;
            List<Thing> contents = null;
            Real("ground only: shuttle arrival, beacon zone on the plateau", () => Shuttle("beacon plateau ground-only", IntVec3.Invalid, out contents));
            TrackLast(contents);
            RF.SetMode("AllFloors");
            top.ForEach(b => b.Destroy());
        });
        UntilLanded("the beacon shuttle lands", 3000);
        Hold(120);
    }

    private IntVec3 beaconUnder = IntVec3.Invalid, beaconTop = IntVec3.Invalid;

    private void TrackLast(List<Thing> contents)
    {
        var g = realGroups[realGroups.Count - 1];
        var s = Rec.Spawns.Skip(g.from).Take(g.to - g.from).Select(x => x.thing).FirstOrDefault(x => x != null && !(x is DropPodIncoming));
        if (s != null && contents != null)
            tracked.Add((g.name, s, contents, x => !SL.Bands(Map).InGutter(x)));
    }

    protected override void Verify(Context c)
    {
        var bands = SL.Bands(Map);
        var rows = new List<object>();
        bool realOk = true;
        foreach (var g in realGroups)
        {
            var spawns = Rec.Spawns.Skip(g.from).Take(g.to - g.from).Where(x => !(x.thing is DropPodIncoming)).ToList();
            bool explicitCovered = g.name.Contains("explicit cell under") || g.name.Contains("explicit open-air")
                || g.name.Contains("beacon zone under") || g.name.Contains("beacon zone on the plateau");
            bool groundOnly = g.name.StartsWith("ground only");
            bool footprint = footprintRows.Contains(g.name);
            if (spawns.Count == 0)
            {
                realOk = false;
                rows.Add(new { g.name, spawned = 0 });
                continue;
            }
            foreach (var s in spawns)
            {
                IntVec3 asked = Asked(s.thing);
                bool moved = asked != s.cell;
                bool landing = Rec.LandingAtSpawn[s.thing];
                if (groundOnly)
                    RF.SetMode("GroundFloorOnly");
                string foot = Foot(s.thing, s.cell);
                IntVec3 end = asked.IsValid ? ABSkyTrace.Column(Map, bands, asked, true).Cell : IntVec3.Invalid;
                RF.SetMode("AllFloors");
                bool ok;
                object arrival = null;
                if (arrivals.TryGetValue(g.name, out var job) && !groundOnly)
                {
                    // A shuttle arrival's cell is settled before its passengers leave the world: the spawn is asked for
                    // the fall end of the cell the arrival started with or vanilla chose, and nothing moves it after.
                    ok = false;
                    if (ArriveWatch.Jobs.TryGetValue(job, out var j))
                    {
                        IntVec3 requested = j.start.IsValid ? j.start : j.chosen;
                        IntVec3 reqEnd = requested.IsValid ? ABSkyTrace.Column(Map, bands, requested, true).Cell : IntVec3.Invalid;
                        bool reqLanding = requested.IsValid && SL.Landing(Map, requested);
                        IntVec3 want = reqLanding ? requested : reqEnd;
                        ok = requested.IsValid && j.atTransfer == want && !moved && s.cell == want && landing
                            && (explicitCovered ? !reqLanding : footprint ? s.cell == reqEnd : reqLanding && foot.EndsWith(" landing"));
                        arrival = new { start = j.start.ToString(), chosen = j.chosen.ToString(), requestedWhere = SL.Where(Map, requested),
                            requestedLanding = reqLanding, requestedEnd = reqEnd.ToString(), atTransfer = j.atTransfer.ToString() };
                    }
                }
                else if (explicitCovered)
                    ok = moved && landing && s.cell == end;
                else
                    ok = !moved && landing && foot.EndsWith(" landing");
                realOk &= ok;
                rows.Add(new { g.name, s.def, asked = asked.ToString(), askedWhere = SL.Where(Map, asked), cell = s.cell.ToString(),
                    where = SL.Where(Map, s.cell), columnEnd = end.ToString(), moved, landing, foot, footprint, arrival, ok });
            }
        }
        c.Event("real-callers", rows);
        c.Event("footprints", rows.Where(r => r.ToString().Contains("footprint = True")).ToList());
        c.Check("real callers: gated cells are kept (landing, whole footprint); a shuttle arrival's covered, open-air or beacon cell takes its column's fall end before its passengers leave the world; projected footprints keep the anchor at the column end",
            realOk && realGroups.Count >= (ThingDefOf.ShuttleIncoming == null ? 7 : ModsConfig.RoyaltyActive ? 19 : 16), rows);

        var own = new List<object>();
        bool ownOk = true;
        foreach (var t in tracked)
        {
            foreach (var x in t.contents)
            {
                bool alive = !x.Destroyed;
                bool onMap = x.MapHeld == Map;
                IntVec3 at = x.PositionHeld;
                bool world = x is Pawn p && p.IsWorldPawn();
                string holder = x.ParentHolder?.ToString();
                bool ok = alive && onMap && !world && t.placeOk(at) && !t.s.Spawned;
                ownOk &= ok;
                string rect = null, rectWhere = null;
                if (x.Spawned && x.def.size != IntVec2.One)
                {
                    rect = x.OccupiedRect().ToString();
                    rectWhere = string.Join(",", x.OccupiedRect().Cells.Select(cell => SL.Where(Map, cell)).Distinct());
                }
                own.Add(new { t.name, thing = x.ThingID, alive, onMap, world, at = at.ToString(), where = SL.Where(Map, at), rect, rectWhere,
                    holder, skyfallerGone = !t.s.Spawned, ok });
            }
        }
        c.Event("contents", own);
        c.Check("named contents (passengers, silver, ship chunks, shuttles) survive spawn and impact on the map, out of the world and out of a gap",
            ownOk && own.Count > 0, own);
        if (ModsConfig.RoyaltyActive)
            c.Check("beacon zones were found (under the plateau with all floors, on the plateau with ground only)",
                SL.Where(Map, beaconUnder) == "under-plateau" && SL.Where(Map, beaconTop) == "plateau",
                new { under = beaconUnder.ToString(), top = beaconTop.ToString() });
    }
}

/// <summary>Controls for the non-pod spawn backstop on an ordinary map and on the legacy four-row gap layout.</summary>
public abstract class SkyLandingDirectControl : SkyLandingCase
{
    protected readonly List<object> Rows = new List<object>();
    protected bool AllOk = true;

    protected void Spawn(string name, IntVec3 at, Func<IntVec3, bool> ok, string want)
    {
        var s = SkyfallerMaker.MakeSkyfaller(ThingDefOf.ShipChunkIncoming, ThingMaker.MakeThing(ThingDefOf.ShipChunk));
        GenSpawn.Spawn(s, at, Map);
        IntVec3 got = s.Position;
        bool good = s.Spawned && ok(got);
        AllOk &= good;
        Rows.Add(new { name, asked = at.ToString(), got = got.ToString(), moved = got != at, want, ok = good });
        s.Destroy(DestroyMode.Vanish);
    }

    protected override void Verify(Context c)
    {
    }
}

public sealed class SkyLandingDirectVanillaControl : SkyLandingDirectControl
{
    public override string Id => "aasb.sky-landing.direct-vanilla";
    public override string Intent => "Control on an ordinary map: the spawn backstop never moves a skyfaller";
    public override FixtureProvider Fixture => new VanillaEdgesFixture();
    public override string[] RequiredDefs => new[] { "Steel" };

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            var bands = ABBands.CompOf(Map);
            c.Event("banded", bands != null && bands.Banded);
            IntVec3 rock = Map.AllCells.FirstOrDefault(x => x.GetEdifice(Map)?.def.building?.isNaturalRock == true);
            IntVec3 open = Map.AllCells.FirstOrDefault(x => x.Standable(Map) && !x.Roofed(Map) && !x.OnEdge(Map));
            foreach (string mode in new[] { "AllFloors", "GroundFloorOnly" })
            {
                RF.SetMode(mode);
                foreach (var (name, at) in new[] { ("open ground", open), ("natural rock", rock), ("map corner", new IntVec3(0, 0, 0)),
                    ("top rows", new IntVec3(10, 0, Map.Size.z - 2)) })
                    if (at.IsValid)
                        Spawn(mode + " " + name, at, x => x == at, "kept");
            }
            RF.SetMode("AllFloors");
            c.Event("forced", Rows);
            c.Check("ordinary map: forced skyfallers stay where asked in both modes", AllOk && Rows.Count >= 6 && (bands == null || !bands.Banded), Rows);
        });
    }
}

public sealed class SkyLandingDirectLegacyControl : SkyLandingDirectControl
{
    public override string Id => "aasb.sky-landing.direct-legacy";
    public override string Intent => "Legacy four-row gaps: the spawn backstop moves a skyfaller out of every gap row, and a covered one to its column's fall end";
    public override FixtureProvider Fixture => new FloorEdgesFixture(3, 60);

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            RF.SetMode("AllFloors");
            SL.Build(c);
            var bands = SL.Bands(Map);
            c.Event("layout", new { bands.GutterRows, bands.bandHeight, slot = bands.Slot });
            for (int z = 120; z < 128; z++)
            {
                var at = new IntVec3(100, 0, z);
                bool gap = bands.InGutter(at);
                if (gap)
                    Spawn("gap row " + z, at, x => !bands.InGutter(x) && SL.Landing(Map, x), "out of the gap");
            }
            for (int z = 184; z < 192; z++)
            {
                var at = new IntVec3(100, 0, z);
                if (bands.InGutter(at))
                    Spawn("top gap row " + z, at, x => !bands.InGutter(x) && x.InBounds(Map), "out of the gap");
            }
            IntVec3 air = new IntVec3(100, 0, 160);
            Spawn("open air", air, x => x == air, "kept");
            Spawn("under the plateau", new IntVec3(45, 0, 95), x => x == new IntVec3(45, 0, 159), "plateau above");
            Spawn("plateau", new IntVec3(30, 0, 170), x => x == new IntVec3(30, 0, 170), "kept");
            c.Event("forced", Rows);
            c.Check("legacy gaps: no skyfaller is left in a gap row; a covered cell takes its column's fall end; open air is kept",
                AllOk && bands.GutterRows == 4 && Rows.Count(r => r.ToString().Contains("gap row")) >= 4, Rows);
        });
    }
}

// ---------------------------------------------------------------------------------------------------------------------
// #163 phase 2f: the roof permission each incoming pod carries from the worker that created it.

/// <summary>Test hooks: scripted drop-spot searches and random fallback cells for the worker under test, a record of
/// each marked pod (asked cell, spawn cell, carried permission), and an independent arrival nested inside a marked
/// pod's creation, either before its spawn (SkyfallerMaker) or after it (GenSpawn postfix).</summary>
public static class PodPerm
{
    public static Queue<(bool found, IntVec3 cell)> Finds;
    public static readonly List<string> FindCalls = new List<string>();
    public static IntVec3? Fallback;
    public static readonly List<bool> FallbackAccepted = new List<bool>();
    public static int NestBefore = -1, NestAfter = -1;
    public static Action Nested;
    public static readonly Dictionary<int, string> Asked = new Dictionary<int, string>();
    public static readonly Dictionary<int, (IntVec3 cell, string perm, string def)> Spawned = new Dictionary<int, (IntVec3, string, string)>();
    /// <summary>Where each marked pod was when vanilla's Skyfaller.Impact ran.</summary>
    public static readonly Dictionary<int, IntVec3> ImpactAt = new Dictionary<int, IntVec3>();

    public static void Reset()
    {
        Finds = null;
        FindCalls.Clear();
        Fallback = null;
        FallbackAccepted.Clear();
        NestBefore = NestAfter = -1;
        Nested = null;
    }

    /// <summary>The last steel stack made for each marker, to follow the cargo itself after release.</summary>
    public static readonly Dictionary<int, Thing> Made = new Dictionary<int, Thing>();

    public static Thing Steel(int n)
    {
        var t = ThingMaker.MakeThing(ThingDefOf.Steel);
        t.stackCount = n;
        Made[n] = t;
        return t;
    }

    public static ActiveTransporterInfo Info(int n)
    {
        var info = new ActiveTransporterInfo();
        info.innerContainer.TryAdd(Steel(n));
        return info;
    }

    private static int MarkerOf(ActiveTransporterInfo info) =>
        info != null && info.innerContainer.Count > 0 && info.innerContainer[0].def == ThingDefOf.Steel ? info.innerContainer[0].stackCount : -1;

    public static int MarkerOf(Thing pod) =>
        pod is Skyfaller s && s.innerContainer.Count > 0 && s.innerContainer[0] is ActiveTransporter t ? MarkerOf(t.Contents) : -1;

    /// <summary>The permission ABPodDescent recorded for this pod: punch, no-punch or none (no flight).</summary>
    public static string Permission(Thing pod)
    {
        var table = AccessTools.Field(AccessTools.TypeByName("AsAboveSoBelow.ABPodDescent"), "flights").GetValue(null);
        var args = new object[] { pod, null };
        if (!(bool)table.GetType().GetMethod("TryGetValue").Invoke(table, args))
            return "none";
        return (bool)AccessTools.Field(args[1].GetType(), "canRoofPunch").GetValue(args[1]) ? "punch" : "no-punch";
    }

    /// <summary>Static permission state ABPodDescent holds outside any pod creation (should be at rest).</summary>
    public static string Ambient()
    {
        var t = AccessTools.TypeByName("AsAboveSoBelow.ABPodDescent");
        var parts = new List<string>();
        foreach (var f in t.GetFields(BindingFlags.Static | BindingFlags.NonPublic))
            if (f.GetCustomAttributes(typeof(ThreadStaticAttribute), false).Length > 0)
                parts.Add(f.Name + "=" + (f.GetValue(null) ?? "null"));
        return string.Join(",", parts);
    }

    public static bool FindPrefix(bool canRoofPunch, int maxRadius, ref IntVec3 result, ref bool __result)
    {
        if (Finds == null)
            return true;
        var (found, cell) = Finds.Count > 0 ? Finds.Dequeue() : (false, IntVec3.Invalid);
        FindCalls.Add((canRoofPunch ? "punch" : "no-punch") + " r" + maxRadius + (found ? " found" : " failed"));
        result = cell;
        __result = found;
        return false;
    }

    public static bool RandomPrefix(Predicate<IntVec3> validator, ref IntVec3 __result)
    {
        if (Fallback == null)
            return true;
        __result = Fallback.Value;
        Fallback = null;
        FallbackAccepted.Add(validator(__result));
        return false;
    }

    public static void MakerPrefix(Thing innerThing)
    {
        if (Nested != null && innerThing is ActiveTransporter t && MarkerOf(t.Contents) == NestBefore)
            Fire();
    }

    public static void SpawnPrefix(Thing newThing, IntVec3 loc)
    {
        int m = MarkerOf(newThing);
        if (m >= 0 && newThing is DropPodIncoming && !Asked.ContainsKey(m))
            Asked[m] = loc.ToString();
    }

    public static void ImpactPrefix(Skyfaller __instance)
    {
        int m = MarkerOf(__instance);
        if (m >= 0 && __instance is DropPodIncoming && !ImpactAt.ContainsKey(m))
            ImpactAt[m] = __instance.Position;
    }

    /// <summary>ABAirSpawnGuard's counts of moved loose spawns: air spawns given footing, failures, decoration moves.</summary>
    public static string GuardCounts()
    {
        var t = AccessTools.TypeByName("AsAboveSoBelow.ABAirSpawnGuard");
        return string.Join(",", new[] { "intercepted", "relocationFailures", "decorMoved" }
            .Select(n => n + "=" + (AccessTools.Field(t, n)?.GetValue(null) ?? "missing")));
    }

    public static void SpawnPostfix(Thing __result)
    {
        int m = MarkerOf(__result);
        if (m < 0 || !(__result is DropPodIncoming))
            return;
        Spawned[m] = (__result.Position, Permission(__result), __result.def.defName);
        if (Nested != null && m == NestAfter)
            Fire();
    }

    private static void Fire()
    {
        var n = Nested;
        Nested = null;
        n();
    }

    public static Harmony Patch(string id)
    {
        var h = new Harmony(id);
        h.Patch(AccessTools.Method(typeof(DropCellFinder), nameof(DropCellFinder.TryFindDropSpotNear), new[]
            {
                typeof(IntVec3), typeof(Map), typeof(IntVec3).MakeByRefType(), typeof(bool), typeof(bool), typeof(int),
                typeof(bool), typeof(IntVec2?), typeof(bool)
            }),
            prefix: new HarmonyMethod(typeof(PodPerm), nameof(FindPrefix)) { priority = Priority.First });
        h.Patch(AccessTools.Method(typeof(CellFinderLoose), nameof(CellFinderLoose.RandomCellWith)),
            prefix: new HarmonyMethod(typeof(PodPerm), nameof(RandomPrefix)) { priority = Priority.First });
        h.Patch(AccessTools.Method(typeof(SkyfallerMaker), nameof(SkyfallerMaker.SpawnSkyfaller),
                new[] { typeof(ThingDef), typeof(Thing), typeof(IntVec3), typeof(Map) }),
            prefix: new HarmonyMethod(typeof(PodPerm), nameof(MakerPrefix)));
        var spawn = AccessTools.Method(typeof(GenSpawn), nameof(GenSpawn.Spawn), new[]
            { typeof(Thing), typeof(IntVec3), typeof(Map), typeof(Rot4), typeof(WipeMode), typeof(bool), typeof(bool) });
        h.Patch(spawn, prefix: new HarmonyMethod(typeof(PodPerm), nameof(SpawnPrefix)) { priority = Priority.First },
            postfix: new HarmonyMethod(typeof(PodPerm), nameof(SpawnPostfix)) { priority = Priority.Last });
        h.Patch(AccessTools.Method(typeof(Skyfaller), "Impact"),
            prefix: new HarmonyMethod(typeof(PodPerm), nameof(ImpactPrefix)) { priority = Priority.First });
        return h;
    }
}

/// <summary>Rows of real pod workers aimed at a thin-roofed room; each row's pods, cargo and roof outcome.</summary>
public abstract class PodPermissionCase : SkyLandingCase
{
    protected sealed class Pod
    {
        public int Marker;
        public IntVec3 Aim;
        public bool Punch;
        public string Role;
    }

    protected sealed class Row
    {
        public string Name, Mode;
        public Action Run;
        public Pod[] Pods;
        public string[] FindCalls;
        public int Fallbacks = -1;
        public object Result;
        public bool Ok;
    }

    protected readonly List<Row> Rows = new List<Row>();
    private Harmony hooks;
    // Steel stacks to 75, so every marker in a case stays at or below it.
    private int nextMarker = 41;

    public override string[] RequiredDefs => new[] { "AB2_LadderUp", "Granite", "Wall", "Door", "Steel", "PowerConduit" };

    protected abstract CellRect RoomCells { get; }

    /// <summary>Whether ABPodDescent places pods here (a map with sky floors). Otherwise pods carry no flight state.</summary>
    protected virtual bool SkyFlights => true;

    public override void Setup(Context c)
    {
        PodPerm.Reset();
        PodPerm.Asked.Clear();
        PodPerm.Spawned.Clear();
        PodPerm.ImpactAt.Clear();
        hooks = PodPerm.Patch("aasb.test.pod-permission." + Id);
        base.Setup(c);
    }

    public override void Teardown(Context c)
    {
        PodPerm.Reset();
        hooks?.UnpatchAll(hooks.Id);
        base.Teardown(c);
    }

    protected Pod P(IntVec3 aim, bool punch, string role = "pod") => new Pod { Marker = nextMarker++, Aim = aim, Punch = punch, Role = role };

    protected void Reroof()
    {
        foreach (var cell in RoomCells)
            if (!cell.Roofed(Map))
                Map.roofGrid.SetRoof(cell, RoofDefOf.RoofConstructed);
    }

    private List<Thing> Cargo(int marker) =>
        Map.listerThings.ThingsOfDef(ThingDefOf.Steel).Where(t => t.Spawned && t.stackCount == marker).ToList();

    protected void AddRow(Row row)
    {
        Rows.Add(row);
        int roomRoofsBefore = 0;
        Do(() =>
        {
            RF.SetMode(row.Mode);
            Reroof();
            roomRoofsBefore = RoomCells.Cells.Count(x => x.Roofed(Map));
            PodPerm.Reset();
            var pre = row.Pods.Select(p => new { p.Marker, aim = p.Aim.ToString(), roofed = p.Aim.Roofed(Map), clash = Cargo(p.Marker).Count }).ToArray();
            Ctx.Event("pod-permission-pre", new { row = row.Name, row.Mode, pre, ambient = PodPerm.Ambient() });
            if (pre.Any(p => !p.roofed || p.clash > 0))
            {
                Ctx.Check(row.Name + ": every aim is under the room's thin roof and no cargo marker is in use", false, pre);
                return;
            }
            try
            {
                row.Run();
            }
            finally
            {
                row.FindCalls = PodPerm.FindCalls.ToArray();
                row.Fallbacks = PodPerm.FallbackAccepted.Count(a => a);
                PodPerm.Reset();
            }
        });
        UntilLanded(row.Name + ": pods land", 4000);
        Until(row.Name + ": cargo released", () => row.Pods.All(p => Cargo(p.Marker).Count > 0), 2000);
        Do(() =>
        {
            var pods = row.Pods.Select(p =>
            {
                var cargo = Cargo(p.Marker);
                PodPerm.Spawned.TryGetValue(p.Marker, out var s);
                PodPerm.Asked.TryGetValue(p.Marker, out var asked);
                bool inRoom = cargo.Count == 1 && RoomCells.Contains(cargo[0].Position);
                bool aimRoofed = p.Aim.Roofed(Map);
                // The permission ABPodDescent recorded for the pod, read in the spawn postfix: none when it does not
                // place pods (vanilla map, ground floor only). A pod that was never observed fails.
                string carry = SkyFlights && row.Mode != "GroundFloorOnly" ? (p.Punch ? "punch" : "no-punch") : "none";
                bool observed = asked != null && s.def != null;
                bool carriedOk = observed && s.perm == carry;
                bool ok = carriedOk && cargo.Count == 1 && (p.Punch ? inRoom && !aimRoofed : !inRoom && aimRoofed);
                return new
                {
                    p.Marker, p.Role, aim = p.Aim.ToString(), want = p.Punch ? "punch" : "no-punch", wantCarried = carry, asked,
                    spawned = s.cell.ToString(), carried = s.perm, def = s.def, observed, carriedOk,
                    cargo = cargo.Select(t => t.Position + " " + SL.Where(Map, t.Position)).ToArray(), inRoom, aimRoofed, ok,
                };
            }).ToArray();
            int roomRoofsAfter = RoomCells.Cells.Count(x => x.Roofed(Map));
            bool roofsOk = row.Pods.Any(p => p.Punch) ? roomRoofsAfter < roomRoofsBefore : roomRoofsAfter == roomRoofsBefore;
            row.Ok = pods.All(p => p.ok) && roofsOk;
            row.Result = new { row = row.Name, row.Mode, finds = row.FindCalls, fallbacksAccepted = row.Fallbacks, pods,
                roomRoofsBefore, roomRoofsAfter, ambient = PodPerm.Ambient() };
            Ctx.Event("pod-permission-row", row.Result);
            foreach (var p in row.Pods)
                foreach (var t in Cargo(p.Marker))
                    t.Destroy();
        });
    }

    protected void CheckRow(string name, string claim, Func<Row, bool> extra = null)
    {
        var row = Rows.First(r => r.Name == name);
        Ctx.Check(name + ": " + claim, row.Result != null && row.Ok && (extra == null || extra(row)), row.Result);
    }

    protected static readonly MethodInfo SpecificDrop =
        AccessTools.Method(typeof(PawnsArrivalModeWorker_SpecificLocationDrop), "DropThingGroupsNear");

    protected void Specific(IntVec3 centre, Thing thing, int radius, bool canRoofPunch) =>
        SpecificDrop.Invoke(null, new object[] { centre, Map, new List<List<Thing>> { new List<Thing> { thing } }, radius, 110,
            false, false, canRoofPunch, true, true, false, null });

    protected static string Finds(Row r) => string.Join("; ", r.FindCalls ?? new string[0]);
}

public sealed class SkyLandingPodPermissionScenario : PodPermissionCase
{
    public override string Id => "aasb.sky-landing.pod-permission";
    public override string Intent =>
        "Each incoming pod carries the roof permission of the vanilla branch that chose its cell, and nothing else's";

    protected override CellRect RoomCells => SL.Room;

    private static readonly IntVec3 A = new IntVec3(129, 0, 87), B = new IntVec3(124, 0, 87);
    private ThingDef noRoofPod;

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            RF.SetMode("AllFloors");
            SL.Build(c, false);
            c.Event("layout", new { a = SL.Where(Map, A), aRoof = A.GetRoof(Map)?.defName, b = SL.Where(Map, B), bRoof = B.GetRoof(Map)?.defName,
                aAbove = (A + new IntVec3(0, 0, SL.Slot)).GetTerrain(Map).defName, bAbove = (B + new IntVec3(0, 0, SL.Slot)).GetTerrain(Map).defName });
        });

        // Group drops (DropPodUtility.DropThingGroupsNear through DropThingsNear) with scripted searches.
        Pod g1 = P(A, false), g2 = P(A, true), g3 = P(A, true), g4 = P(A, true), g5 = P(A, true);
        AddRow(new Row { Name = "group no-punch first search", Mode = "AllFloors", Pods = new[] { g1 }, Run = () =>
        {
            PodPerm.Finds = new Queue<(bool, IntVec3)>(new[] { (true, A) });
            DropPodUtility.DropThingsNear(A, Map, new[] { PodPerm.Steel(g1.Marker) }, canRoofPunch: false);
        } });
        AddRow(new Row { Name = "group punch retry", Mode = "AllFloors", Pods = new[] { g2 }, Run = () =>
        {
            PodPerm.Finds = new Queue<(bool, IntVec3)>(new[] { (false, IntVec3.Invalid), (true, A) });
            DropPodUtility.DropThingsNear(A, Map, new[] { PodPerm.Steel(g2.Marker) }, canRoofPunch: false);
        } });
        AddRow(new Row { Name = "group random fallback", Mode = "AllFloors", Pods = new[] { g3 }, Run = () =>
        {
            PodPerm.Finds = new Queue<(bool, IntVec3)>(new[] { (false, IntVec3.Invalid), (false, IntVec3.Invalid) });
            PodPerm.Fallback = A;
            DropPodUtility.DropThingsNear(A, Map, new[] { PodPerm.Steel(g3.Marker) }, canRoofPunch: false);
        } });
        AddRow(new Row { Name = "group caller punch", Mode = "AllFloors", Pods = new[] { g4 }, Run = () =>
        {
            PodPerm.Finds = new Queue<(bool, IntVec3)>(new[] { (true, A) });
            DropPodUtility.DropThingsNear(A, Map, new[] { PodPerm.Steel(g4.Marker) }, canRoofPunch: true);
        } });
        AddRow(new Row { Name = "group caller punch fallback", Mode = "AllFloors", Pods = new[] { g5 }, Run = () =>
        {
            PodPerm.Finds = new Queue<(bool, IntVec3)>(new[] { (false, IntVec3.Invalid) });
            PodPerm.Fallback = A;
            DropPodUtility.DropThingsNear(A, Map, new[] { PodPerm.Steel(g5.Marker) }, canRoofPunch: true);
        } });

        // Specific-location drops (the raid worker's own DropThingGroupsNear, with its radius).
        Pod s1 = P(A, false), s2 = P(A, true), s3 = P(A, true);
        AddRow(new Row { Name = "specific no-punch first search", Mode = "AllFloors", Pods = new[] { s1 }, Run = () =>
        {
            PodPerm.Finds = new Queue<(bool, IntVec3)>(new[] { (true, A) });
            Specific(A, PodPerm.Steel(s1.Marker), 7, false);
        } });
        AddRow(new Row { Name = "specific punch retry", Mode = "AllFloors", Pods = new[] { s2 }, Run = () =>
        {
            PodPerm.Finds = new Queue<(bool, IntVec3)>(new[] { (false, IntVec3.Invalid), (true, A) });
            Specific(A, PodPerm.Steel(s2.Marker), 7, false);
        } });
        AddRow(new Row { Name = "specific random fallback", Mode = "AllFloors", Pods = new[] { s3 }, Run = () =>
        {
            PodPerm.Finds = new Queue<(bool, IntVec3)>(new[] { (false, IntVec3.Invalid), (false, IntVec3.Invalid) });
            PodPerm.Fallback = A;
            Specific(A, PodPerm.Steel(s3.Marker), 7, false);
        } });

        // Trade, direct and transporter callers.
        Pod t1 = P(A, false), d1 = P(A, true), tr1 = P(A, true);
        AddRow(new Row { Name = "trade pod", Mode = "AllFloors", Pods = new[] { t1 }, Run = () =>
            TradeUtility.SpawnDropPod(A, Map, PodPerm.Steel(t1.Marker)) });
        AddRow(new Row { Name = "direct pod", Mode = "AllFloors", Pods = new[] { d1 }, Run = () =>
            DropPodUtility.MakeDropPodAt(A, Map, PodPerm.Info(d1.Marker)) });
        AddRow(new Row { Name = "transporter arrival", Mode = "AllFloors", Pods = new[] { tr1 }, Run = () =>
        {
            PodPerm.Finds = new Queue<(bool, IntVec3)>(new[] { (true, A) });
            TransportersArrivalActionUtility.DropTravellingDropPods(new List<ActiveTransporterInfo> { PodPerm.Info(tr1.Marker) }, A, Map);
        } });

        // An independent arrival created inside another pod's creation keeps its own permission.
        Pod n1o = P(A, false, "outer trade"), n1i = P(B, true, "nested direct after spawn");
        AddRow(new Row { Name = "direct nested in trade", Mode = "AllFloors", Pods = new[] { n1o, n1i }, Run = () =>
        {
            PodPerm.NestAfter = n1o.Marker;
            PodPerm.Nested = () => DropPodUtility.MakeDropPodAt(B, Map, PodPerm.Info(n1i.Marker));
            TradeUtility.SpawnDropPod(A, Map, PodPerm.Steel(n1o.Marker));
        } });
        Pod n2o = P(A, false, "outer trade"), n2i = P(B, true, "nested direct before spawn");
        AddRow(new Row { Name = "direct nested before trade spawn", Mode = "AllFloors", Pods = new[] { n2o, n2i }, Run = () =>
        {
            PodPerm.NestBefore = n2o.Marker;
            PodPerm.Nested = () => DropPodUtility.MakeDropPodAt(B, Map, PodPerm.Info(n2i.Marker));
            TradeUtility.SpawnDropPod(A, Map, PodPerm.Steel(n2o.Marker));
        } });
        Pod n3o = P(A, false, "outer group no-punch"), n3i = P(B, true, "nested direct after spawn");
        AddRow(new Row { Name = "direct nested in group", Mode = "AllFloors", Pods = new[] { n3o, n3i }, Run = () =>
        {
            PodPerm.Finds = new Queue<(bool, IntVec3)>(new[] { (true, A) });
            PodPerm.NestAfter = n3o.Marker;
            PodPerm.Nested = () => DropPodUtility.MakeDropPodAt(B, Map, PodPerm.Info(n3i.Marker));
            DropPodUtility.DropThingsNear(A, Map, new[] { PodPerm.Steel(n3o.Marker) }, canRoofPunch: false);
        } });
        Pod n4o = P(A, true, "outer direct"), n4i = P(B, false, "nested trade before spawn");
        AddRow(new Row { Name = "trade nested before direct spawn", Mode = "AllFloors", Pods = new[] { n4o, n4i }, Run = () =>
        {
            PodPerm.NestBefore = n4o.Marker;
            PodPerm.Nested = () => TradeUtility.SpawnDropPod(B, Map, PodPerm.Steel(n4i.Marker));
            DropPodUtility.MakeDropPodAt(A, Map, PodPerm.Info(n4o.Marker));
        } });
        Pod n5o = P(A, true, "outer group retry"), n5i = P(B, false, "nested trade before spawn");
        AddRow(new Row { Name = "trade nested before group retry spawn", Mode = "AllFloors", Pods = new[] { n5o, n5i }, Run = () =>
        {
            PodPerm.Finds = new Queue<(bool, IntVec3)>(new[] { (false, IntVec3.Invalid), (true, A) });
            PodPerm.NestBefore = n5o.Marker;
            PodPerm.Nested = () => TradeUtility.SpawnDropPod(B, Map, PodPerm.Steel(n5i.Marker));
            DropPodUtility.DropThingsNear(A, Map, new[] { PodPerm.Steel(n5o.Marker) }, canRoofPunch: false);
        } });

        Pod n6o = P(A, false, "outer group no-punch first search"), n6i = P(B, false, "nested trade before spawn");
        AddRow(new Row { Name = "trade nested before no-punch group spawn", Mode = "AllFloors", Pods = new[] { n6o, n6i }, Run = () =>
        {
            PodPerm.Finds = new Queue<(bool, IntVec3)>(new[] { (true, A) });
            PodPerm.NestBefore = n6o.Marker;
            PodPerm.Nested = () => TradeUtility.SpawnDropPod(B, Map, PodPerm.Steel(n6i.Marker));
            DropPodUtility.DropThingsNear(A, Map, new[] { PodPerm.Steel(n6o.Marker) }, canRoofPunch: false);
        } });

        // A pod def that does not hit roofs never breaks one.
        Pod h1 = P(A, false, "hitRoof false");
        AddRow(new Row { Name = "pod def without hitRoof", Mode = "AllFloors", Pods = new[] { h1 }, Run = () =>
        {
            noRoofPod = NoRoofPod();
            var transporter = (ActiveTransporter)ThingMaker.MakeThing(ThingDefOf.ActiveDropPod);
            transporter.Contents = PodPerm.Info(h1.Marker);
            SkyfallerMaker.SpawnSkyfaller(noRoofPod, transporter, A, Map);
        } });

        // Ground floor only: vanilla's pods on the ground floor, which break the thin roof whatever the search.
        Pod o1 = P(A, true, "trade, ground only"), o2 = P(A, true, "group no-punch first search, ground only");
        AddRow(new Row { Name = "ground-only trade pod", Mode = "GroundFloorOnly", Pods = new[] { o1 }, Run = () =>
            TradeUtility.SpawnDropPod(A, Map, PodPerm.Steel(o1.Marker)) });
        AddRow(new Row { Name = "ground-only group no-punch first search", Mode = "GroundFloorOnly", Pods = new[] { o2 }, Run = () =>
        {
            PodPerm.Finds = new Queue<(bool, IntVec3)>(new[] { (true, A) });
            DropPodUtility.DropThingsNear(A, Map, new[] { PodPerm.Steel(o2.Marker) }, canRoofPunch: false);
        } });
        Do(() =>
        {
            RF.SetMode("AllFloors");
            Reroof();
        });
    }

    /// <summary>A copy of the vanilla incoming pod def with hitRoof off (not registered; destroyed by its impact).</summary>
    private static ThingDef NoRoofPod()
    {
        var clone = AccessTools.Method(typeof(object), "MemberwiseClone");
        var def = (ThingDef)clone.Invoke(ThingDefOf.DropPodIncoming, null);
        def.skyfaller = (SkyfallerProperties)clone.Invoke(ThingDefOf.DropPodIncoming.skyfaller, null);
        def.skyfaller.hitRoof = false;
        def.defName = "AASBTest_DropPodIncomingNoRoof";
        return def;
    }

    protected override void Verify(Context c)
    {
        CheckRow("group no-punch first search", "a no-punch caller's first search keeps the no-punch permission (roof intact, cargo outside the room)",
            r => Finds(r) == "no-punch r16 found");
        CheckRow("group punch retry", "vanilla's punching retry confers punching (roof broken, cargo in the room)",
            r => Finds(r) == "no-punch r16 failed; punch r16 found");
        CheckRow("group random fallback", "vanilla's random fallback admits thin roofs, so the pod breaks one",
            r => Finds(r) == "no-punch r16 failed; punch r16 failed" && r.Fallbacks == 1);
        CheckRow("group caller punch", "a punching caller's pod breaks the roof", r => Finds(r) == "punch r16 found");
        CheckRow("group caller punch fallback", "a punching caller's fallback (no retry) breaks the roof",
            r => Finds(r) == "punch r16 failed" && r.Fallbacks == 1);
        CheckRow("specific no-punch first search", "the specific-location worker's no-punch first search keeps no-punch, with its radius",
            r => Finds(r) == "no-punch r7 found");
        CheckRow("specific punch retry", "the specific-location worker's punching retry confers punching",
            r => Finds(r) == "no-punch r7 failed; punch r7 found");
        CheckRow("specific random fallback", "the specific-location worker's random fallback breaks the thin roof",
            r => Finds(r) == "no-punch r7 failed; punch r7 failed" && r.Fallbacks == 1);
        CheckRow("trade pod", "a trade pod keeps the no-punch permission");
        CheckRow("direct pod", "a direct MakeDropPodAt pod breaks the roof");
        CheckRow("transporter arrival", "a transport pod arrival breaks the roof", r => Finds(r) == "punch r16 found");
        CheckRow("direct nested in trade", "a direct pod created after a trade pod's spawn, inside its creation, breaks its own roof; the trade pod does not");
        CheckRow("direct nested before trade spawn", "a direct pod created before a trade pod's spawn, inside its creation, breaks its own roof; the trade pod does not");
        CheckRow("direct nested in group", "a direct pod created inside a no-punch group pod's creation breaks its own roof; the group pod does not",
            r => Finds(r) == "no-punch r16 found");
        CheckRow("trade nested before direct spawn", "a trade pod created inside a direct pod's creation keeps no-punch; the direct pod breaks its roof");
        CheckRow("trade nested before group retry spawn", "a trade pod nested in a retried group pod's creation keeps no-punch; the group pod breaks its roof",
            r => Finds(r) == "no-punch r16 failed; punch r16 found");
        CheckRow("trade nested before no-punch group spawn", "a no-punch trade pod nested in a no-punch group pod's creation keeps no-punch, "
            + "and the group pod's own no-punch survives the nested creation", r => Finds(r) == "no-punch r16 found");
        CheckRow("pod def without hitRoof", "a pod whose def does not hit roofs leaves the roof whole and releases its cargo");
        CheckRow("ground-only trade pod", "ground floor only: vanilla breaks the thin roof for a trade pod");
        CheckRow("ground-only group no-punch first search", "ground floor only: vanilla breaks the thin roof after a no-punch search",
            r => Finds(r) == "no-punch r16 found");
        string ambient = PodPerm.Ambient();
        c.Check("no permission state is left behind once creation returns",
            ambient.Split(',').Where(p => p.Length > 0).All(p => p.EndsWith("=null") || p.EndsWith("=False")), ambient);
    }
}

/// <summary>Control on an ordinary map: pods are vanilla's (no flight state), and every thin roof they meet is broken.</summary>
public sealed class SkyLandingPodPermissionVanillaControl : PodPermissionCase
{
    public override string Id => "aasb.sky-landing.pod-permission-vanilla";
    public override string Intent => "Control on an ordinary map: trade, group and nested pods are vanilla's and break the thin roof";
    public override FixtureProvider Fixture => new VanillaEdgesFixture();

    private CellRect room;
    protected override CellRect RoomCells => room;
    protected override bool SkyFlights => false;

    protected override void Arrange(Context c)
    {
        Pod t1 = P(IntVec3.Invalid, true, "trade"), g1 = P(IntVec3.Invalid, true, "group no-punch first search"),
            n1o = P(IntVec3.Invalid, true, "outer trade"), n1i = P(IntVec3.Invalid, true, "nested direct");
        Do(() =>
        {
            var bands = ABBands.CompOf(Map);
            c.Event("banded", bands != null && bands.Banded);
            RF.SetMode("AllFloors");
            CellRect walls = CellRect.CenteredOn(Map.Center, 5);
            if (!walls.Cells.All(x => x.Standable(Map) && !x.Roofed(Map)))
                walls = CellRect.CenteredOn(Map.AllCells.First(x => CellRect.CenteredOn(x, 5).InBounds(Map)
                    && CellRect.CenteredOn(x, 5).Cells.All(y => y.Standable(Map) && !y.Roofed(Map) && !y.GetTerrain(Map).IsWater)), 5);
            room = walls.ContractedBy(1);
            foreach (var cell in walls.EdgeCells)
            {
                FloorEdgesFixture.Clear(Map, cell);
                RF.Spawn(c, "Wall", cell);
            }
            foreach (var cell in room)
            {
                FloorEdgesFixture.Clear(Map, cell);
                Map.fogGrid.Unfog(cell);
            }
            Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
            IntVec3 a = room.CenterCell + new IntVec3(-2, 0, 0), b = room.CenterCell + new IntVec3(2, 0, 0);
            t1.Aim = g1.Aim = n1o.Aim = a;
            n1i.Aim = b;
            c.Event("layout", new { room = room.ToString(), a = a.ToString(), b = b.ToString() });
        });
        AddRow(new Row { Name = "vanilla trade pod", Mode = "AllFloors", Pods = new[] { t1 }, Run = () =>
            TradeUtility.SpawnDropPod(t1.Aim, Map, PodPerm.Steel(t1.Marker)) });
        AddRow(new Row { Name = "vanilla group no-punch first search", Mode = "AllFloors", Pods = new[] { g1 }, Run = () =>
        {
            PodPerm.Finds = new Queue<(bool, IntVec3)>(new[] { (true, g1.Aim) });
            DropPodUtility.DropThingsNear(g1.Aim, Map, new[] { PodPerm.Steel(g1.Marker) }, canRoofPunch: false);
        } });
        AddRow(new Row { Name = "vanilla direct nested in trade", Mode = "AllFloors", Pods = new[] { n1o, n1i }, Run = () =>
        {
            PodPerm.NestAfter = n1o.Marker;
            PodPerm.Nested = () => DropPodUtility.MakeDropPodAt(n1i.Aim, Map, PodPerm.Info(n1i.Marker));
            TradeUtility.SpawnDropPod(n1o.Aim, Map, PodPerm.Steel(n1o.Marker));
        } });
    }

    protected override void Verify(Context c)
    {
        foreach (var name in new[] { "vanilla trade pod", "vanilla group no-punch first search", "vanilla direct nested in trade" })
            CheckRow(name, "vanilla breaks the thin roof; the pod has no flight state",
                r => ((IEnumerable<object>)r.Result.GetType().GetProperty("pods").GetValue(r.Result)).All(p => p.ToString().Contains("carried = none")));
    }
}

/// <summary>
/// Where incoming pods land when their caller's own cell is the end of its column's fall: vanilla's relaxed random
/// fallback (shallow water, a walkable cell that is not standable) and direct spawns keep the caller's cell through
/// impact; an ordinary group drop keeps vanilla's choice. Controls: a moved landing (a rooftop surface above the
/// caller's cell) and a wall top still get a standable landing, open air falls to its column's end, and a floor built
/// over a kept cell during the fall still redirects the pod. Named cargo is read after release.
/// </summary>
public sealed class SkyLandingPodPlacementScenario : SkyLandingCase
{
    public override string Id => "aasb.sky-landing.pod-placement";
    public override string Intent =>
        "A pod keeps the cell its caller chose when its fall ends there; geometry alone moves it";

    public override string[] RequiredDefs => new[] { "AB2_LadderUp", "Granite", "Wall", "Door", "Steel", "PowerConduit",
        "Sandbags" };

    private sealed class Row
    {
        public string Name, Expect;
        public int Marker;
        public IntVec3 Aim, Want;
        public Action Run;
        public string Guard;
        public string[] Finds;
        public int Fallbacks = -1;
        public int SteelBefore;
        public Thing Made;
        public object Result;
        public bool Ok;
    }

    private readonly List<Row> rows = new List<Row>();
    private Harmony hooks;
    private int nextMarker = 31;

    private static readonly IntVec3 Water = new IntVec3(110, 0, 95), Bags = new IntVec3(114, 0, 95),
        DirectWater = new IntVec3(110, 0, 100), Ordinary = new IntVec3(106, 0, 110), OpenAir = new IntVec3(118, 0, 159),
        LateFloor = new IntVec3(114, 0, 105), UnderPlateau = new IntVec3(40, 0, 90), WallTop = new IntVec3(122, 0, 150);
    private static IntVec3 Up(IntVec3 c) => c + new IntVec3(0, 0, SL.Slot);

    public override void Setup(Context c)
    {
        PodPerm.Reset();
        PodPerm.Asked.Clear();
        PodPerm.Spawned.Clear();
        PodPerm.ImpactAt.Clear();
        hooks = PodPerm.Patch("aasb.test.pod-placement." + Id);
        base.Setup(c);
    }

    public override void Teardown(Context c)
    {
        PodPerm.Reset();
        hooks?.UnpatchAll(hooks.Id);
        base.Teardown(c);
    }

    private List<Thing> Cargo(int marker) =>
        Map.listerThings.ThingsOfDef(ThingDefOf.Steel).Where(t => t.Spawned && t.stackCount == marker).ToList();

    private int SteelTotal() => Map.listerThings.ThingsOfDef(ThingDefOf.Steel).Where(t => t.Spawned).Sum(t => t.stackCount);

    private void SetSky(Action set)
    {
        var sync = AccessTools.Field(AccessTools.TypeByName("AsAboveSoBelow.ABSkySync"), "Suspended");
        var prior = sync.GetValue(null);
        sync.SetValue(null, true);
        try
        {
            set();
        }
        finally
        {
            sync.SetValue(null, prior);
        }
    }

    /// <summary>Expect: "caller" (lands on the caller's cell), "as-asked" (lands where it was spawned), "moved" (a standable landing elsewhere on Want's floor, never
    /// on Want), "fall-end" (exactly Want), "late-floor" (redirected at impact away from Aim), "off" (impact elsewhere than Want,
    /// on a standable cell where a no-punch fall ends, as FindOpenLanding picks), "kept" (impact exactly on Want, the cargo merged into the stack of 10 placed there).
    /// Every row needs the map's steel to rise by exactly the cargo; all but "kept" need the cargo stack itself, whole,
    /// on the impact's floor within 4 cells.</summary>
    private void AddRow(string name, string expect, IntVec3 aim, IntVec3 want, Action<int> run, Action during = null)
    {
        var row = new Row { Name = name, Expect = expect, Marker = nextMarker++, Aim = aim, Want = want };
        rows.Add(row);
        Do(() =>
        {
            int clash = Cargo(row.Marker).Count;
            Ctx.Event("pod-placement-pre", new { row = name, aim = aim.ToString(), where = SL.Where(Map, aim), clash,
                terrain = aim.IsValid ? aim.GetTerrain(Map).defName : "-", standable = aim.IsValid && aim.Standable(Map),
                walkable = aim.IsValid && aim.Walkable(Map) });
            if (clash > 0)
            {
                Ctx.Check(name + ": cargo marker is free", false, clash);
                return;
            }
            row.Guard = PodPerm.GuardCounts();
            PodPerm.Reset();
            PodPerm.Made.Remove(row.Marker);
            row.SteelBefore = SteelTotal();
            try
            {
                run(row.Marker);
                PodPerm.Made.TryGetValue(row.Marker, out row.Made);
                during?.Invoke();
            }
            finally
            {
                row.Finds = PodPerm.FindCalls.ToArray();
                row.Fallbacks = PodPerm.FallbackAccepted.Count(a => a);
                PodPerm.Reset();
            }
        });
        UntilLanded(name + ": pod lands", 4000);
        Until(name + ": cargo released or gone", () => row.Made == null || row.Made.Spawned || row.Made.Destroyed, 2000);
        Do(() =>
        {
            var cargo = Cargo(row.Marker);
            PodPerm.Spawned.TryGetValue(row.Marker, out var s);
            PodPerm.Asked.TryGetValue(row.Marker, out var asked);
            bool impacted = PodPerm.ImpactAt.TryGetValue(row.Marker, out var impact);
            string guard = PodPerm.GuardCounts();
            bool observed = asked != null && s.def != null && impacted;
            int delta = SteelTotal() - row.SteelBefore - (expect == "kept" ? 10 : 0);
            var made = row.Made;
            bool once = made != null && delta == row.Marker;
            bool cargoNear = expect == "kept"
                ? once && made.Destroyed && impacted && Map.listerThings.ThingsOfDef(ThingDefOf.Steel)
                    .Any(t => t.Spawned && t.stackCount == 10 + row.Marker && t.Position.InHorDistOf(impact, 1.5f))
                : once && made.Spawned && made.stackCount == row.Marker && impacted
                    && SL.BandOf(Map, made.Position) == SL.BandOf(Map, impact) && made.Position.InHorDistOf(impact, 4f);
            bool placed;
            switch (expect)
            {
                case "caller":
                    placed = asked == aim.ToString() && s.cell == aim && impact == aim;
                    break;
                case "as-asked":
                    placed = asked != null && asked == s.cell.ToString() && impact == s.cell;
                    break;
                case "fall-end":
                    placed = s.cell == want && impact == want;
                    break;
                case "moved":
                    placed = s.cell != want && impact == s.cell && SL.BandOf(Map, s.cell) == SL.BandOf(Map, want)
                        && s.cell.Standable(Map) && ABSkyTrace.Column(Map, SL.Bands(Map), s.cell, false) is var t && t.Lands && t.Cell == s.cell;
                    break;
                case "late-floor":
                    placed = impact != aim && SL.BandOf(Map, impact) >= SL.BandOf(Map, aim);
                    break;
                case "off":
                    placed = impacted && impact != want && impact.Standable(Map)
                        && ABSkyTrace.Column(Map, SL.Bands(Map), impact, false) is var o && o.Lands && o.Cell == impact;
                    break;
                case "kept":
                    placed = impact == want;
                    break;
                default:
                    placed = false;
                    break;
            }
            row.Ok = observed && s.perm == "punch" && placed && cargoNear && guard == row.Guard;
            row.Result = new { row = name, expect, aim = aim.ToString(), want = want.ToString(), asked, spawned = s.cell.ToString(),
                spawnedWhere = SL.Where(Map, s.cell), impact = impacted ? impact.ToString() : "none", carried = s.perm, finds = row.Finds,
                fallbacksAccepted = row.Fallbacks, cargo = cargo.Select(t => t.Position + " " + SL.Where(Map, t.Position)).ToArray(),
                made = made == null ? "none" : made.ThingID + " x" + made.stackCount + (made.Destroyed ? " destroyed" : "")
                    + (made.Spawned ? " at " + made.Position + " " + SL.Where(Map, made.Position) : ""),
                steelDelta = delta, once,
                guardBefore = row.Guard, guardAfter = guard, observed, placed, cargoNear,
                atImpact = impacted && impact.InBounds(Map) ? impact.GetThingList(Map).Select(t => t.def.defName).ToArray() : new string[0] };
            Ctx.Event("pod-placement-row", row.Result);
            if (made != null && made.Spawned)
                made.Destroy();
            foreach (var t in Cargo(row.Marker))
                t.Destroy();
        });
    }

    private void CheckRow(string name, string claim, Func<Row, bool> extra = null)
    {
        var row = rows.First(r => r.Name == name);
        Ctx.Check(name + ": " + claim, row.Result != null && row.Ok && (extra == null || extra(row)), row.Result);
    }

    private static string Finds(Row r) => string.Join("; ", r.Finds ?? new string[0]);

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            RF.SetMode("AllFloors");
            SL.Build(c, false);
            var gravel = c.Def<TerrainDef>("Gravel");
            var water = c.Def<TerrainDef>("WaterShallow");
            foreach (var cell in new[] { Water, Bags, DirectWater, Ordinary, LateFloor, new IntVec3(118, 0, 95) })
                foreach (var x in GenRadial.RadialCellsAround(cell, 2.9f, true))
                {
                    FloorEdgesFixture.Clear(Map, x);
                    Map.terrainGrid.SetTerrain(x, gravel);
                    Map.roofGrid.SetRoof(x, null);
                    Map.fogGrid.Unfog(x);
                }
            foreach (var cell in new[] { Water, DirectWater, LateFloor })
                Map.terrainGrid.SetTerrain(cell, water);
            RF.Spawn(c, "Sandbags", Bags);
            FloorEdgesFixture.Clear(Map, Up(UnderPlateau));
            RF.Spawn(c, "Sandbags", Up(UnderPlateau));
            Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
            var probes = new[] { Water, Bags, DirectWater, Ordinary, LateFloor, OpenAir, UnderPlateau, Up(UnderPlateau), WallTop }
                .Select(x => new { cell = x.ToString(), where = SL.Where(Map, x), terrain = x.GetTerrain(Map).defName,
                    above = x.z + SL.Slot < Map.Size.z ? SL.Where(Map, Up(x)) : "-", roofed = x.Roofed(Map),
                    walkable = x.Walkable(Map), standable = x.Standable(Map), landing = SL.Landing(Map, x) }).ToArray();
            c.Event("layout", probes);
            bool groundOpen(IntVec3 x) => SL.Where(Map, x) == "ground" && SL.Where(Map, Up(x)) == "open-air" && !x.Roofed(Map);
            c.Check("layout: water and sandbag cells are open-sky ground, walkable, the water standable and the sandbags not",
                new[] { Water, Bags, DirectWater, LateFloor, Ordinary }.All(groundOpen)
                && Water.Walkable(Map) && Water.GetTerrain(Map).IsWater && Bags.Walkable(Map) && !Bags.Standable(Map)
                && SL.Where(Map, OpenAir) == "open-air" && SL.Where(Map, UnderPlateau) == "under-plateau"
                && SL.Where(Map, Up(UnderPlateau)) == "plateau" && !Up(UnderPlateau).Standable(Map)
                && SL.Where(Map, WallTop) == "wall-top", probes);
        });

        // Vanilla's own relaxed choices (DropThingGroupsNear's random fallback: walkable, no thick roof).
        AddRow("group fallback on shallow water", "caller", Water, Water, m =>
        {
            PodPerm.Finds = new Queue<(bool, IntVec3)>(new[] { (false, IntVec3.Invalid) });
            PodPerm.Fallback = Water;
            DropPodUtility.DropThingsNear(Water, Map, new[] { PodPerm.Steel(m) }, canRoofPunch: true);
        });
        AddRow("group fallback on sandbags", "caller", Bags, Bags, m =>
        {
            PodPerm.Finds = new Queue<(bool, IntVec3)>(new[] { (false, IntVec3.Invalid) });
            PodPerm.Fallback = Bags;
            DropPodUtility.DropThingsNear(Bags, Map, new[] { PodPerm.Steel(m) }, canRoofPunch: true);
        });
        // A direct spawn (mech cluster pawns, sketches, permits and other mods choose their own cells).
        AddRow("direct pod on shallow water", "caller", DirectWater, DirectWater, m =>
            DropPodUtility.MakeDropPodAt(DirectWater, Map, PodPerm.Info(m)));
        // An ordinary group drop with vanilla's own search.
        AddRow("ordinary group drop", "as-asked", IntVec3.Invalid, IntVec3.Invalid, m =>
            DropPodUtility.DropThingsNear(Ordinary, Map, new[] { PodPerm.Steel(m) }, canRoofPunch: true));
        // Controls: geometry still decides.
        AddRow("direct pod under a blocked plateau cell", "moved", UnderPlateau, Up(UnderPlateau), m =>
            DropPodUtility.MakeDropPodAt(UnderPlateau, Map, PodPerm.Info(m)));
        AddRow("direct pod on a wall top", "moved", WallTop, WallTop, m =>
            DropPodUtility.MakeDropPodAt(WallTop, Map, PodPerm.Info(m)));
        AddRow("direct pod on open air", "fall-end", OpenAir, new IntVec3(118, 0, 95), m =>
            DropPodUtility.MakeDropPodAt(OpenAir, Map, PodPerm.Info(m)));
        AddRow("floor built over a kept cell during the fall", "late-floor", LateFloor, Up(LateFloor), m =>
            DropPodUtility.MakeDropPodAt(LateFloor, Map, PodPerm.Info(m)),
            () => SetSky(() =>
            {
                foreach (var x in GenRadial.RadialCellsAround(Up(LateFloor), 1.5f, true))
                    Map.terrainGrid.SetTerrain(x, c.Def<TerrainDef>("Concrete"));
            }));
        RetireFloor();

        // A landing the mod picks must take the cargo too. On a one-cell floor the opened pod takes the only item slot and
        // every neighbour is open air, so vanilla's ActiveTransporter.PodOpen would destroy the cargo.
        var concrete = c.Def<TerrainDef>("Concrete");
        void OneCell() => SetSky(() => Map.terrainGrid.SetTerrain(Up(LateFloor), concrete));
        AddRow("one-cell floor built over water during the fall", "off", LateFloor, Up(LateFloor), m =>
            DropPodUtility.MakeDropPodAt(LateFloor, Map, PodPerm.Info(m)), OneCell);
        RetireFloor();
        Do(() => Map.terrainGrid.SetTerrain(LateFloor, c.Def<TerrainDef>("Gravel")));
        AddRow("one-cell floor built over dry ground during the fall", "off", LateFloor, Up(LateFloor), m =>
            DropPodUtility.MakeDropPodAt(LateFloor, Map, PodPerm.Info(m)), OneCell);
        RetireFloor();
        // The same floor there before the spawn: the column ends on it, so the mod moved the landing up.
        Do(OneCell);
        AddRow("pod moved up to a one-cell floor at spawn", "off", LateFloor, Up(LateFloor), m =>
            DropPodUtility.MakeDropPodAt(LateFloor, Map, PodPerm.Info(m)));
        RetireFloor();
        // Control: a second cell whose only item slot holds steel with room. The cargo fits only by stacking, so the pod
        // keeps the floor.
        AddRow("two-cell floor with a steel stack built during the fall", "kept", LateFloor, Up(LateFloor), m =>
            DropPodUtility.MakeDropPodAt(LateFloor, Map, PodPerm.Info(m)), () =>
            {
                SetSky(() =>
                {
                    Map.terrainGrid.SetTerrain(Up(LateFloor), concrete);
                    Map.terrainGrid.SetTerrain(Up(LateFloor) + IntVec3.East, concrete);
                });
                var stack = ThingMaker.MakeThing(ThingDefOf.Steel);
                stack.stackCount = 10;
                GenSpawn.Spawn(stack, Up(LateFloor) + IntVec3.East, Map);
            });
        RetireFloor();
    }

    private void RetireFloor() => Do(() => SetSky(() =>
    {
        foreach (var x in GenRadial.RadialCellsAround(Up(LateFloor), 1.5f, true))
        {
            foreach (var t in x.GetThingList(Map).Where(t => t.def.category == ThingCategory.Item).ToList())
                t.Destroy();
            Map.terrainGrid.SetTerrain(x, ABDefOf.AB_OpenAir);
        }
    }));

    protected override void Verify(Context c)
    {
        CheckRow("group fallback on shallow water", "vanilla's random fallback onto shallow water keeps its cell through impact and release",
            r => Finds(r) == "punch r16 failed" && r.Fallbacks == 1);
        CheckRow("group fallback on sandbags", "vanilla's random fallback onto a walkable, non-standable cell keeps its cell",
            r => Finds(r) == "punch r16 failed" && r.Fallbacks == 1);
        CheckRow("direct pod on shallow water", "a direct MakeDropPodAt pod keeps its caller's cell on shallow water");
        CheckRow("ordinary group drop", "an ordinary group drop lands where vanilla's search put it");
        CheckRow("direct pod under a blocked plateau cell", "a landing moved up to a non-standable plateau cell is replaced by a standable plateau landing");
        CheckRow("direct pod on a wall top", "a pod aimed at a wall top is moved to a standable landing on the same floor");
        CheckRow("direct pod on open air", "a pod aimed at open air falls to the end of its column");
        CheckRow("floor built over a kept cell during the fall", "a kept cell covered during the fall still redirects the pod at impact");
        CheckRow("one-cell floor built over water during the fall", "a redirect skips a one-cell floor with no room for the cargo; the cargo arrives once, whole");
        CheckRow("one-cell floor built over dry ground during the fall", "the same over dry ground");
        CheckRow("pod moved up to a one-cell floor at spawn", "a landing moved up to a one-cell floor is replaced; the cargo arrives once, whole");
        CheckRow("two-cell floor with a steel stack built during the fall", "a floor whose spare slot takes the cargo only by stacking keeps the pod; the cargo merges once");
    }
}

/// <summary>
/// The cargo check on a landing the mod picks, through real pods and vanilla release. Shared stack room counts once
/// (two separate stacks against one partial stack), a new stack's room takes a later compatible stack, and the normal
/// full-plus-remainder layout keeps a floor that takes it. With no landing anywhere that takes the cargo, a late
/// redirect and a landing moved up at spawn both hold the pod in the air, intact, until room appears, then release it
/// once and whole. The held pod at spawn goes through the final save and reload.
/// </summary>
public sealed class SkyLandingPodCargoScenario : SkyLandingCase
{
    public override string Id => "aasb.sky-landing.pod-cargo";
    public override string Intent =>
        "A landing the mod picks takes all the pod's cargo, or the pod waits in the air until one does";

    private static readonly IntVec3 Aim = new IntVec3(114, 0, 105);
    private static readonly IntVec3 Upper = Aim + new IntVec3(0, 0, SL.Slot);
    private static SkyLandingPodCargoScenario current;
    private Harmony hooks;
    private Type descent;

    private string row;
    private Thing[] cargo = new Thing[0];
    private readonly List<string> lost = new List<string>();
    private readonly List<int> fitTicks = new List<int>();
    private readonly List<(int tick, double ms, string result)> searches = new List<(int, double, string)>();
    private readonly List<Thing> made = new List<Thing>();
    private readonly List<IntVec3> floor = new List<IntVec3>();
    private DropPodIncoming pod;
    private ActiveTransporter receiver;
    private IntVec3 spawnedAt, impact;
    private int before, placements;
    private string guard;
    // The pod held at the end of the steps, for the reload.
    private string heldPod, heldCargo;
    private int heldTicks;

    public override void Setup(Context c)
    {
        base.Setup(c);
        descent = AccessTools.TypeByName("AsAboveSoBelow.ABPodDescent");
        hooks = new Harmony("aasb.test.pod-cargo." + Id);
        hooks.Patch(AccessTools.Method(descent, "CargoFits"),
            postfix: new HarmonyMethod(typeof(SkyLandingPodCargoScenario), nameof(FitPostfix)));
        hooks.Patch(AccessTools.Method(descent, "FindOpenLanding"),
            prefix: new HarmonyMethod(typeof(SkyLandingPodCargoScenario), nameof(SearchPrefix)),
            postfix: new HarmonyMethod(typeof(SkyLandingPodCargoScenario), nameof(SearchPostfix)));
        hooks.Patch(AccessTools.Method(typeof(Skyfaller), "Impact"),
            prefix: new HarmonyMethod(typeof(SkyLandingPodCargoScenario), nameof(ImpactPrefix)) { priority = Priority.First });
        hooks.Patch(typeof(GenPlace).GetMethods().Single(m => m.Name == nameof(GenPlace.TryPlaceThing)
                && m.GetParameters().Any(p => p.IsOut)),
            postfix: new HarmonyMethod(typeof(SkyLandingPodCargoScenario), nameof(PlacedPostfix)) { priority = Priority.Last });
        hooks.Patch(AccessTools.Method(typeof(Thing), nameof(Thing.Destroy)),
            prefix: new HarmonyMethod(typeof(SkyLandingPodCargoScenario), nameof(DestroyPrefix)) { priority = Priority.First });
        current = this;
    }

    public override void Teardown(Context c)
    {
        current = null;
        hooks?.UnpatchAll(hooks.Id);
        base.Teardown(c);
    }

    private static void FitPostfix(ActiveTransporter transporter)
    {
        if (current?.row != null && transporter != null && transporter == current.receiver)
            current.fitTicks.Add(Find.TickManager.TicksGame);
    }

    private static void SearchPrefix(out long __state) => __state = Stopwatch.GetTimestamp();

    private static void SearchPostfix(ActiveTransporter transporter, IntVec3 __result, long __state)
    {
        if (current?.row == null || transporter == null || transporter != current.receiver)
            return;
        double ms = (Stopwatch.GetTimestamp() - __state) * 1000.0 / Stopwatch.Frequency;
        current.searches.Add((Find.TickManager.TicksGame, ms, __result.ToString()));
    }

    private static void ImpactPrefix(Skyfaller __instance)
    {
        if (current != null && __instance == current.pod)
            current.impact = __instance.Position;
    }

    private static void PlacedPostfix(Thing thing)
    {
        if (current != null && current.cargo.Contains(thing))
            current.placements++;
    }

    // Cargo destroyed with items left is lost; a stack absorbed into another is destroyed empty.
    private static void DestroyPrefix(Thing __instance)
    {
        if (current != null && current.cargo.Contains(__instance) && __instance.stackCount > 0)
            current.lost.Add(__instance.ThingID + " x" + __instance.stackCount);
    }

    private int Total => Map.listerThings.ThingsOfDef(ThingDefOf.Steel).Where(t => t.Spawned).Sum(t => t.stackCount);
    private int WoodTotal => Map.listerThings.ThingsOfDef(ThingDefOf.WoodLog).Where(t => t.Spawned).Sum(t => t.stackCount);

    private object Flight(DropPodIncoming p)
    {
        var table = AccessTools.Field(descent, "flights").GetValue(null);
        var args = new object[] { p, null };
        return (bool)table.GetType().GetMethod("TryGetValue").Invoke(table, args) ? args[1] : null;
    }

    private bool? Picked(DropPodIncoming p)
    {
        var f = Flight(p);
        return f == null ? (bool?)null : (bool)AccessTools.Field(f.GetType(), "picked").GetValue(f);
    }

    private static object State(Thing t) => t == null ? null : new
    {
        id = t.ThingID, t.stackCount, t.Spawned, t.Destroyed, pos = t.Spawned ? t.Position.ToString() : "-",
        owner = t.holdingOwner?.Owner?.GetType().Name
    };

    private void Emit(string phase, object detail = null) => Ctx.Event("pod-cargo", new
    {
        row, phase, tick = Find.TickManager.TicksGame, pod = State(pod), cargo = cargo.Select(State).ToArray(),
        total = Total, wood = WoodTotal, lost = lost.ToArray(), fits = fitTicks.Count,
        searches = searches.Select(s => new { s.tick, s.ms, s.result }).ToArray(), detail
    });

    private void Floor(IEnumerable<IntVec3> cells, TerrainDef terrain)
    {
        var sync = AccessTools.Field(AccessTools.TypeByName("AsAboveSoBelow.ABSkySync"), "Suspended");
        var prior = sync.GetValue(null);
        sync.SetValue(null, true);
        try
        {
            foreach (var x in cells)
                Map.terrainGrid.SetTerrain(x, terrain);
        }
        finally
        {
            sync.SetValue(null, prior);
        }
    }

    private Thing Put(ThingDef def, int count, IntVec3 at)
    {
        var t = ThingMaker.MakeThing(def);
        t.stackCount = count;
        t = GenSpawn.Spawn(t, at, Map);
        made.Add(t);
        return t;
    }

    private void Retire()
    {
        foreach (var t in made.Concat(cargo).Where(t => t.Spawned).ToList())
            t.Destroy();
        made.Clear();
        Floor(floor, ABDefOf.AB_OpenAir);
        floor.Clear();
        row = null;
    }

    /// <summary>Start a pod at the caller's water cell with these separate steel stacks (merging as TryAdd does when
    /// <paramref name="merge"/>). The pod keeps its caller's cell at spawn unless a floor is already above it.</summary>
    private void Launch(string name, int[] counts, bool merge, int wood = 0, bool woodFirst = false)
    {
        row = name;
        lost.Clear();
        fitTicks.Clear();
        searches.Clear();
        placements = 0;
        impact = IntVec3.Invalid;
        var info = new ActiveTransporterInfo();
        void Wood()
        {
            var t = ThingMaker.MakeThing(ThingDefOf.WoodLog);
            t.stackCount = wood;
            info.innerContainer.TryAdd(t, true);
        }
        if (wood > 0 && woodFirst)
            Wood();
        foreach (int n in counts)
        {
            var t = ThingMaker.MakeThing(ThingDefOf.Steel);
            t.stackCount = n;
            info.innerContainer.TryAdd(t, merge);
        }
        if (wood > 0 && !woodFirst)
            Wood();
        cargo = info.innerContainer.ToArray();
        guard = PodPerm.GuardCounts();
        before = Total;
        DropPodUtility.MakeDropPodAt(Aim, Map, info);
        pod = (DropPodIncoming)Rec.Spawns.Last().thing;
        receiver = (ActiveTransporter)pod.innerContainer.Single();
        spawnedAt = pod.Position;
        Emit("spawn", new { counts, merge, layout = cargo.Select(t => t.stackCount).ToArray(), spawned = spawnedAt.ToString(),
            picked = Picked(pod), pod.ticksToImpact });
    }

    private bool Released() => receiver != null && receiver.Destroyed && !pod.Spawned;

    /// <summary>A floor of <paramref name="cells"/> built during the fall, with steel stacks of the given sizes on some of
    /// them. Expect "kept" (impact on Upper) or "off" (impact elsewhere); either way every unit arrives.</summary>
    private void Shared(string name, int[] counts, bool merge, IntVec3[] cells, (IntVec3 at, int n)[] stacks, bool kept,
        Func<int> after)
    {
        Thing[] existing = null;
        Do(() =>
        {
            Launch(name, counts, merge);
            Ctx.Check(name + ": the pod keeps its caller's cell at spawn", spawnedAt == Aim && Picked(pod) == false
                && pod.ticksToImpact > 30, new { spawned = spawnedAt.ToString(), picked = Picked(pod) });
            floor.AddRange(cells);
            Floor(cells, Ctx.Def<TerrainDef>("Concrete"));
            existing = stacks.Select(s => Put(ThingDefOf.Steel, s.n, s.at)).ToArray();
            before = Total;
            Emit("floor", new { cells = cells.Select(x => x.ToString()).ToArray(),
                stacks = existing.Select(State).ToArray() });
        });
        Until(name + ": pod released", Released, 2600);
        Do(() =>
        {
            int delta = Total - before;
            int sum = counts.Sum();
            bool whole = cargo.All(t => t.Spawned || t.Destroyed && t.stackCount == 0);
            int partial = existing.Length > 0 ? existing.Max(t => t.Spawned ? t.stackCount : -1) : -1;
            Emit("released", new { impact = impact.ToString(), delta, sum, placements, whole,
                existing = existing.Select(State).ToArray(), guardBefore = guard, guardAfter = PodPerm.GuardCounts() });
            Ctx.Check(name + (kept ? ": the pod keeps the floor and every unit arrives" : ": the pod lands elsewhere and every unit arrives"),
                impact.IsValid && (impact == Upper) == kept && delta == sum && lost.Count == 0 && whole
                && placements == cargo.Length && partial == after() && PodPerm.GuardCounts() == guard,
                new { impact = impact.ToString(), delta, sum, lost, partial, want = after(), placements });
        });
        Do(Retire);
    }

    /// <summary>38 steel and 20 wood onto a floor of <paramref name="cells"/> built during the fall, with these stacks on
    /// it. PodOpen releases the last cargo entry first: wood unless <paramref name="woodFirst"/>. Expect "kept" (impact
    /// on Upper) or "off"; either way both stacks arrive whole, and <paramref name="layout"/> holds for the floor stacks.</summary>
    private void Mixed(string name, bool woodFirst, IntVec3[] cells, (IntVec3 at, ThingDef def, int n)[] stacks, bool kept,
        Func<Thing[], bool> layout)
    {
        Thing[] existing = null;
        int wood0 = 0;
        Do(() =>
        {
            Launch(name, new[] { 38 }, true, 20, woodFirst);
            Ctx.Check(name + ": the pod keeps its caller's cell at spawn", spawnedAt == Aim && Picked(pod) == false
                && pod.ticksToImpact > 30 && cargo.Length == 2, new { spawned = spawnedAt.ToString(), picked = Picked(pod) });
            floor.AddRange(cells);
            Floor(cells, Ctx.Def<TerrainDef>("Concrete"));
            existing = stacks.Select(s => Put(s.def, s.n, s.at)).ToArray();
            before = Total;
            wood0 = WoodTotal;
            Emit("floor", new { cells = cells.Select(x => x.ToString()).ToArray(), stacks = existing.Select(State).ToArray() });
        });
        Until(name + ": pod released", Released, 2600);
        Do(() =>
        {
            int steel = Total - before, wood = WoodTotal - wood0;
            bool whole = cargo.All(t => t.Spawned || t.Destroyed && t.stackCount == 0);
            bool shape = layout(existing);
            Emit("released", new { impact = impact.ToString(), steel, wood, placements, whole, shape,
                existing = existing.Select(State).ToArray(), guardBefore = guard, guardAfter = PodPerm.GuardCounts() });
            Ctx.Check(name + (kept ? ": the pod keeps the floor and both stacks arrive" : ": the pod lands elsewhere and both stacks arrive"),
                impact.IsValid && (impact == Upper) == kept && steel == 38 && wood == 20 && lost.Count == 0 && whole
                && placements == cargo.Length && shape && PodPerm.GuardCounts() == guard,
                new { impact = impact.ToString(), steel, wood, lost, placements, shape });
        });
        Do(Retire);
    }

    protected override void Arrange(Context c)
    {
        var east = Upper + IntVec3.East;
        var west = Upper + IntVec3.West;
        Do(() =>
        {
            RF.SetMode("AllFloors");
            SL.Build(c, false);
            foreach (var x in GenRadial.RadialCellsAround(Aim, 2.9f, true))
            {
                FloorEdgesFixture.Clear(Map, x);
                Map.terrainGrid.SetTerrain(x, c.Def<TerrainDef>("Gravel"));
                Map.roofGrid.SetRoof(x, null);
                Map.fogGrid.Unfog(x);
            }
            Map.terrainGrid.SetTerrain(Aim, c.Def<TerrainDef>("WaterShallow"));
            Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
            c.Check("layout: shallow water on open-sky ground, open air above, a one-slot cell either side up there",
                SL.Where(Map, Aim) == "ground" && Aim.GetTerrain(Map).IsWater && !Aim.Roofed(Map)
                && new[] { Upper, east, west }.All(x => SL.Where(Map, x) == "open-air" && x.GetMaxItemsAllowedInCell(Map) == 1),
                new { aim = SL.Where(Map, Aim), upper = SL.Where(Map, Upper) });
        });

        // The pod takes Upper; the stack of 35 on the east cell has 40 room for both stacks together, not 40 each.
        Shared("two separate 30 stacks and a floor stack of 35", new[] { 30, 30 }, false, new[] { Upper, east },
            new[] { (east, 35) }, false, () => 35);
        // Control: 20 and 20 fill the same room exactly.
        Shared("two separate 20 stacks fill a floor stack of 35", new[] { 20, 20 }, false, new[] { Upper, east },
            new[] { (east, 35) }, true, () => 75);
        // A new stack's room takes a later compatible stack: 30 and 30 share the one empty slot.
        Shared("two separate 30 stacks share one empty slot", new[] { 30, 30 }, false, new[] { Upper, east },
            new (IntVec3, int)[0], true, () => -1);
        // The normal layout of 95 (75 and 20): no room next to a stack of 35 alone, room with a spare empty cell.
        Shared("75 and 20 next to a floor stack of 35", new[] { 75, 20 }, true, new[] { Upper, east },
            new[] { (east, 35) }, false, () => 35);
        Shared("75 and 20 with a floor stack of 35 and an empty cell", new[] { 75, 20 }, true, new[] { Upper, east, west },
            new[] { (east, 35) }, true, () => 75);

        // Mixed cargo. The opened pod takes the first free cell from the landing, and each cargo stack then takes the first
        // usable cell from the pod, so a stack can take the slot a later one needed.
        var east2 = east + IntVec3.East;
        var log = ThingDefOf.WoodLog;
        Mixed("mixed steel and wood with room for both", false, new[] { Upper, east, west },
            new (IntVec3, ThingDef, int)[0], true, s => true);
        // Wood merges into the 55 next to the pod; steel takes the empty cell beyond the full one.
        Mixed("mixed cargo merges wood into a partial stack", false, new[] { Upper, west, east, east2 },
            new[] { (west, log, 55), (east, log, 75) }, true, s => s[0].stackCount == 75 && s[1].stackCount == 75);
        // Upper is full, so the pod opens on east. Wood comes out first and takes east2 before it reaches the 55 on
        // west, which leaves steel nowhere: this landing would destroy the steel, so the pod goes elsewhere.
        Mixed("mixed cargo whose wood takes steel's slot", false, new[] { Upper, east, east2, west },
            new[] { (Upper, log, 75), (west, log, 55) }, false, s => s[0].stackCount == 75 && s[1].stackCount == 55);
        // Same floor, other order: steel takes east2 and the wood then merges into the 55.
        Mixed("mixed cargo released steel first onto the same floor", true, new[] { Upper, east, east2, west },
            new[] { (Upper, log, 75), (west, log, 55) }, true, s => s[0].stackCount == 75 && s[1].stackCount == 75);

        // No landing anywhere takes the cargo: a radius-5 platform full of wood around Upper, every other cell fogged.
        List<Thing> wood = new List<Thing>();
        void Crowd()
        {
            var cells = GenRadial.RadialCellsAround(Upper, 5f, true).ToList();
            floor.AddRange(cells);
            Floor(cells, Ctx.Def<TerrainDef>("Concrete"));
            foreach (var x in cells.Where(x => x != Upper))
                wood.Add(Put(ThingDefOf.WoodLog, ThingDefOf.WoodLog.stackLimit, x));
            Map.fogGrid.Refog(new CellRect(0, 0, Map.Size.x, Map.Size.z));
            Map.fogGrid.Unfog(Aim);
            Map.fogGrid.Unfog(Upper);
        }
        bool Held() => pod.Spawned && !receiver.Destroyed && receiver.Contents.innerContainer.Count == cargo.Length
            && cargo.All(t => t.holdingOwner == receiver.Contents.innerContainer) && Total == before && lost.Count == 0;
        int heldFrom = 0, heldAt = 0;

        const string late = "late redirect with no landing that takes the cargo";
        Do(() =>
        {
            Launch(late, new[] { 38 }, true);
            Ctx.Check(late + ": the pod keeps its caller's cell at spawn", spawnedAt == Aim && Picked(pod) == false);
            Crowd();
            before = Total;
            Ctx.Check(late + ": only the caller's cell and the crowded platform's centre are visible",
                Map.AllCells.Count(x => !x.Fogged(Map)) == 2 && wood.Count == 80);
            Emit("crowded", new { wood = wood.Count });
        });
        Until(late + ": the pod stops in the air", () => searches.Count > 0, 600);
        Do(() => { heldFrom = Find.TickManager.TicksGame; heldAt = pod.ticksToImpact; });
        Until(late + ": held for 600 ticks", () => !Held() || Find.TickManager.TicksGame >= heldFrom + 600, 1200);
        Do(() =>
        {
            int span = Find.TickManager.TicksGame - heldFrom;
            int checkTicks = fitTicks.Where(t => t >= heldFrom).Distinct().Count();
            Emit("held", new { span, heldAt, now = pod.ticksToImpact, checkTicks });
            Ctx.Check(late + ": the pod waits in the air with its cargo intact and checks at most once a second",
                Held() && span >= 600 && pod.ticksToImpact == heldAt && pod.Position == Aim && searches.All(s => s.result == IntVec3.Invalid.ToString())
                && checkTicks <= span / 60 + 2, new { span, heldAt, now = pod.ticksToImpact, checkTicks, searches = searches.Count });
            wood.First(t => t.Position == Upper + IntVec3.East).Destroy();
        });
        Until(late + ": pod released after room appears", Released, 2600);
        Do(() =>
        {
            Emit("released", new { impact = impact.ToString(), delta = Total - before, placements });
            Ctx.Check(late + ": the pod lands on the freed floor and releases its cargo once and whole",
                impact == Upper && Total - before == 38 && lost.Count == 0 && placements == 1 && cargo.Single().Spawned
                && cargo.Single().stackCount == 38 && cargo.Single().Position == Upper + IntVec3.East
                && PodPerm.GuardCounts() == guard);
            cargo.Single().Destroy();
            wood.Add(Put(ThingDefOf.WoodLog, ThingDefOf.WoodLog.stackLimit, Upper + IntVec3.East));
        });

        // Mixed cargo onto the crowded platform with three cells open: Upper for the pod and both sides of it. A late
        // blocker on west leaves east and a stack of 55 wood two cells north, where wood would take east and steel
        // would have nowhere to go.
        const string mixed = "mixed cargo with a slot filled after the landing roof check";
        var north2 = Upper + IntVec3.North * 2;
        Thing partial = null, lateBlock = null;
        int wood0 = 0;
        bool MixedHeld() => pod.Spawned && !receiver.Destroyed && receiver.Contents.innerContainer.Count == 2
            && cargo.All(t => t.holdingOwner == receiver.Contents.innerContainer) && Total == before
            && WoodTotal == wood0 + (lateBlock != null && lateBlock.Spawned ? lateBlock.stackCount : 0)
            && lost.Count == 0 && impact == IntVec3.Invalid;
        Do(() =>
        {
            wood.First(t => t.Spawned && t.Position == east).Destroy();
            wood.First(t => t.Spawned && t.Position == west).Destroy();
            partial = wood.First(t => t.Spawned && t.Position == north2);
            partial.stackCount = 55;
            before = Total;
            wood0 = WoodTotal;
            Launch(mixed, new[] { 38 }, true, 20);
            before = Total;
            Ctx.Check(mixed + ": the pod spawns on the crowded floor, marked as the mod's choice, with both stacks",
                spawnedAt == Upper && Picked(pod) == true && cargo.Length == 2 && searches.Count == 0,
                new { spawned = spawnedAt.ToString(), picked = Picked(pod), layout = cargo.Select(t => t.stackCount).ToArray() });
        });
        Until(mixed + ": the pod passes the landing roof check", () => pod.ticksToImpact < 15 || !pod.Spawned, 600);
        Do(() =>
        {
            Ctx.Check(mixed + ": still falling after the landing roof check", pod.Spawned && pod.ticksToImpact > 0
                && fitTicks.Count >= 1 && impact == IntVec3.Invalid, new { pod.ticksToImpact, fitTicks });
            lateBlock = Put(ThingDefOf.WoodLog, ThingDefOf.WoodLog.stackLimit, west);
            Emit("late-blocker", new { at = west.ToString(), pod.ticksToImpact });
        });
        Until(mixed + ": the impact check stops the pod", () => searches.Count > 0 || !pod.Spawned, 100);
        Do(() => { heldFrom = Find.TickManager.TicksGame; heldAt = pod.ticksToImpact; });
        Until(mixed + ": held for 240 ticks", () => !MixedHeld() || Find.TickManager.TicksGame >= heldFrom + 240, 600);
        Do(() =>
        {
            int span = Find.TickManager.TicksGame - heldFrom;
            int checkTicks = fitTicks.Where(t => t >= heldFrom).Distinct().Count();
            Emit("held", new { span, heldAt, now = pod.ticksToImpact, checkTicks, partial = partial.stackCount });
            Ctx.Check(mixed + ": with one open cell and a partial wood stack the pod waits with both stacks intact",
                MixedHeld() && span >= 240 && pod.ticksToImpact == heldAt && pod.Position == Upper && checkTicks >= 3
                && checkTicks <= span / 60 + 2 && partial.stackCount == 55
                && searches.All(s => s.result == IntVec3.Invalid.ToString()),
                new { span, heldAt, now = pod.ticksToImpact, checkTicks, searches = searches.Count });
            lateBlock.Destroy();
        });
        Until(mixed + ": pod released after the blocker goes", Released, 400);
        Do(() =>
        {
            int steel = Total - before, timber = WoodTotal - wood0;
            Emit("released", new { impact = impact.ToString(), steel, timber, placements, partial = partial.stackCount });
            Ctx.Check(mixed + ": the pod lands on Upper and releases both stacks once and whole",
                impact == Upper && steel == 38 && timber == 20 && lost.Count == 0 && placements == 2
                && cargo.All(t => t.Spawned || t.Destroyed && t.stackCount == 0) && PodPerm.GuardCounts() == guard,
                new { impact = impact.ToString(), steel, timber, lost, placements, cargo = cargo.Select(State).ToArray() });
            foreach (var t in cargo.Where(t => t.Spawned))
                t.Destroy();
            partial.stackCount = ThingDefOf.WoodLog.stackLimit;
            wood.RemoveAll(t => t.Destroyed);
            wood.Add(Put(ThingDefOf.WoodLog, ThingDefOf.WoodLog.stackLimit, west));
            wood.Add(Put(ThingDefOf.WoodLog, ThingDefOf.WoodLog.stackLimit, east));
        });

        const string spawn = "landing moved up at spawn with no landing that takes the cargo";
        Do(() =>
        {
            Launch(spawn, new[] { 44 }, true);
            Ctx.Check(spawn + ": the pod spawns on the crowded floor it was moved up to, marked as the mod's choice",
                spawnedAt == Upper && Picked(pod) == true, new { spawned = spawnedAt.ToString(), picked = Picked(pod) });
        });
        Until(spawn + ": the pod stops before impact", () => searches.Count > 0, 600);
        Do(() => { heldFrom = Find.TickManager.TicksGame; heldAt = pod.ticksToImpact; });
        Until(spawn + ": held for 300 ticks", () => !Held() || Find.TickManager.TicksGame >= heldFrom + 300, 900);
        Do(() =>
        {
            int span = Find.TickManager.TicksGame - heldFrom;
            int checkTicks = fitTicks.Where(t => t >= heldFrom).Distinct().Count();
            Emit("held", new { span, heldAt, now = pod.ticksToImpact, checkTicks });
            Ctx.Check(spawn + ": the impact check holds the pod over the crowded floor with its cargo intact",
                Held() && span >= 300 && pod.ticksToImpact == heldAt && heldAt <= 16 && pod.Position == Upper
                && impact == IntVec3.Invalid && checkTicks <= span / 60 + 2, new { span, heldAt, checkTicks });
            heldPod = pod.ThingID;
            heldCargo = cargo.Single().ThingID;
        });
    }

    protected override void Verify(Context c)
    {
        c.Check("the held pod is still in the air at the save", pod != null && pod.ThingID == heldPod && pod.Spawned
            && !receiver.Destroyed);
        heldTicks = pod.ticksToImpact;
    }

    public override void AfterReload(Context c)
    {
        base.AfterReload(c);
        var restored = c.Map.listerThings.AllThings.OfType<DropPodIncoming>().SingleOrDefault(p => p.ThingID == heldPod);
        var transporter = restored?.innerContainer.FirstOrDefault() as ActiveTransporter;
        var loaded = transporter?.Contents?.innerContainer.FirstOrDefault();
        c.Check("reload: the held pod, its flag and its cargo come back", restored != null && restored.Position == Upper
            && Picked(restored) == true && loaded != null && loaded.ThingID == heldCargo && loaded.stackCount == 44
            && restored.ticksToImpact == heldTicks, new { pod = State(restored), picked = restored == null ? null : Picked(restored),
                cargo = State(loaded), restored?.ticksToImpact, heldTicks });
        if (loaded == null)
            return;
        current = this;
        row = "after reload";
        pod = restored;
        receiver = transporter;
        cargo = new[] { loaded };
        lost.Clear();
        placements = 0;
        impact = IntVec3.Invalid;
        int total0 = Total;
        // The game clock moves on: the hold rechecks once a second.
        for (int i = 0; i < 180; i++)
            Find.TickManager.DoSingleTick();
        c.Check("reload: still held over the crowded floor", restored.Spawned && !transporter.Destroyed && lost.Count == 0
            && Total == total0 && impact == IntVec3.Invalid, new { pod = State(restored), restored.ticksToImpact });
        var block = c.Map.listerThings.ThingsOfDef(ThingDefOf.WoodLog).First(t => t.Position == Upper + IntVec3.East);
        block.Destroy();
        for (int i = 0; i < 400 && !transporter.Destroyed; i++)
            Find.TickManager.DoSingleTick();
        Emit("released", new { impact = impact.ToString(), delta = Total - total0, placements });
        c.Check("reload: once room appears the pod lands there and releases its cargo once and whole",
            impact == Upper && transporter.Destroyed && Total - total0 == 44 && lost.Count == 0 && placements == 1
            && loaded.Spawned && loaded.stackCount == 44 && loaded.ThingID == heldCargo,
            new { impact = impact.ToString(), delta = Total - total0, lost, placements, cargo = State(loaded) });
    }
}

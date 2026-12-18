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
//                                 Random drops prefer the colony's reach. A thing dropped on open air over a wall stops on
//                                 the ground floor, not in the basement (TryFindFooting).
//   aasb.sky-landing.footprints   A 2x2 ship chunk and a shuttle never straddle floors or hang over open air;
//                                 ShuttleCanLandHere refuses a spot under the plateau and says why.
//   aasb.sky-landing.roofs        A bare rooftop is the room's roof: a roof-punching pod aimed at the room lands inside it,
//                                 a no-punch drop stops on the roof or other open ground. A floored rooftop is a
//                                 floor: a pod aimed at it lands on it.
//   aasb.sky-landing.wall-top     Issue #163: a bare wall top stops a drop and is never a landing, and the wall under it
//                                 is not reached. Pods and meteorites forced at the wall top or the wall (past every
//                                 finder) hit a legal cell nearby and the wall stands; ground, floored rooftop and
//                                 roof-punch controls land where aimed. Records the impact cell and where pawns came out.
//                                 2x2 chunks forced with part of the footprint in the gap or on a wall top move whole
//                                 onto one floor. A skyfaller no floor can hold does not fall and is held intact.
//   aasb.sky-landing.held         Issue #163: a 5x3 crashing shuttle with a colonist and steel, aimed at a wall top while
//                                 parked shuttles block every 5x3 footprint of landings and granite fills others, is held
//                                 intact (granite-only footprints are never used) through the save and reload. Freeing
//                                 one footprint after the reload lands it there exactly once.
//   aasb.sky-landing.held-rotated The same with the crashed shuttle facing east as the first content: the crashing shuttle
//                                 lands 3x5, is held with that rotation through the save and reload, and lands on a freed
//                                 3x5 footprint with its wreck facing east on the impact footprint.
//   aasb.sky-landing.rotation     A crashing shuttle spawned facing north but carrying an east-facing crashed shuttle: with
//                                 only the east-facing footprint clear it lands where aimed; with only the north-facing
//                                 footprint clear (the east-facing one meets a wall under its wall top) it is moved.
//   aasb.sky-landing.rotation-edge The same shuttle one cell from the east edge (3x5 fits, 5x3 off the map) spawns where
//                                 aimed, and when moved to such a root.
//   aasb.sky-landing.stacked-wall-top  Four floors (relay fixture). 2x2 chunks whose root is a landing but whose corner is a
//                                 bare wall top, or the wall under one, with a finished floor above it on floor 3, are
//                                 moved; a chunk on that floor-3 floor over the wall tops lands where aimed.
//   aasb.sky-landing.incidents    Real meteorite, ship chunk, resource pod and random-drop raid incidents: every skyfaller
//                                 lands on a landing. One meteorite on the plateau (media).
//   aasb.sky-landing.ground-only  "Ground floor only": every finder and every re-base answers the ground floor. Walls under
//                                 bare wall tops are not landings: meteorites forced at the wall, or with a corner on it,
//                                 are moved and the walls stand; controls at open ground and the plateau land on the ground.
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
    public static readonly CellRect ThinRock = CellRect.FromLimits(85, 80, 87, 82); // raycast case only; top at z 144..146
    public static readonly IntVec3 PlateauLadder = new IntVec3(45, 0, 100); // up to (45, 164)

    public static ABBandMap Bands(Map map) => ABBands.CompOf(map);

    public static bool Landing(Map map, IntVec3 c) => ABSkyLanding.IsLanding(map, Bands(map), c);

    public static int BandOf(Map map, IntVec3 c) => Bands(map).BandOf(c);

    /// <summary>The cell is a bare wall top, or a wall top stands above it in its column on a higher floor. Written
    /// here rather than called from the mod so the adapter also builds against builds without it.</summary>
    public static bool WallTopOnPath(Map map, IntVec3 c)
    {
        if (!c.InBounds(map))
            return false;
        if (c.GetTerrain(map) == ABDefOf.AB_WallTop)
            return true;
        var bands = Bands(map);
        if (bands == null || !bands.Banded || bands.InGutter(c))
            return false;
        int local = c.z % bands.Slot;
        for (int b = bands.BandOf(c) + 1; b < bands.bandCount; b++)
            if (new IntVec3(c.x, 0, b * bands.Slot + local).GetTerrain(map) == ABDefOf.AB_WallTop)
                return true;
        return false;
    }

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
            // Once a wall below is roofed (the raid-centre colonists roof the room), its top is a walkable rooftop.
            return c.GetTerrain(map) == ABDefOf.AB_WallTop ? "wall-top" : "roofed-wall-top";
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
    /// every prefix) and where that is. Also where each one actually hit (its cell when vanilla's Impact runs, which
    /// can differ from the spawn cell after a mid-flight redirect) and where each drop pod's pawns came out.</summary>
    public sealed class Recorder
    {
        public static Recorder Current;
        public readonly List<(string def, IntVec3 cell, Skyfaller thing)> Spawns = new List<(string, IntVec3, Skyfaller)>();
        public readonly List<Hit> Impacts = new List<Hit>();
        public readonly List<Hit> Emerged = new List<Hit>();
        /// <summary>Whether each skyfaller's spawn cell was a landing when it spawned. An impact can change the map
        /// (a meteorite's rocks give the cell above them a wall top), so this is not read back later.</summary>
        public readonly Dictionary<Skyfaller, bool> LandingAtSpawn = new Dictionary<Skyfaller, bool>();

        /// <summary>A cell something reached, with the terrain and building there at that moment.</summary>
        public sealed class Hit
        {
            public Thing thing;
            public string def;
            public IntVec3 cell;
            public string terrain;
            public string edifice;
            public string below;
            public bool footprintOnWallTop;
            /// <summary>The rotation it really had at that moment, and the footprint that gives.</summary>
            public Rot4 rot;
            public CellRect rect;
            /// <summary>Buildings standing in the footprint at that moment.</summary>
            public string[] rectEdifices;
            public bool roofed;
            public bool standable;
            /// <summary>For a pawn that came out of a drop pod: the pod's cell.</summary>
            public IntVec3 origin = IntVec3.Invalid;

            public static Hit At(Thing thing, IntVec3 cell, Map map)
            {
                CellRect rect = GenAdj.OccupiedRect(cell, thing.Rotation, thing.def.size);
                // On a wall top, or under one on a higher floor.
                bool covers = rect.Cells.Any(x => WallTopOnPath(map, x));
                var bands = ABBands.CompOf(map);
                IntVec3 under = bands != null && bands.Banded && bands.BandOf(cell) > bands.surfaceBand
                    ? cell - new IntVec3(0, 0, bands.Slot) : IntVec3.Invalid;
                return new Hit
                {
                    thing = thing, def = thing.def.defName, cell = cell, terrain = cell.GetTerrain(map)?.defName,
                    edifice = cell.GetEdifice(map)?.def.defName,
                    below = under.IsValid ? under.GetEdifice(map)?.def.defName ?? "none" : null,
                    footprintOnWallTop = covers, roofed = cell.Roofed(map), standable = cell.Standable(map),
                    rot = thing.Rotation, rect = rect,
                    rectEdifices = rect.Cells.Where(x => x.InBounds(map) && x.GetEdifice(map) != null && x.GetEdifice(map) != thing)
                        .Select(x => x + " " + x.GetEdifice(map).def.defName).ToArray(),
                };
            }

            /// <summary>The cell, or any cell of the thing's footprint there, is a bare wall top.</summary>
            public bool OnWallTop => terrain == "AB_WallTop" || footprintOnWallTop;

            public override string ToString() =>
                def + " " + cell + " terrain=" + terrain + " edifice=" + (edifice ?? "none") + (below != null ? " below=" + below : "")
                + (thing.def.size != IntVec2.One ? " rot=" + rot.ToStringHuman() + " rect=" + rect : "")
                + (footprintOnWallTop ? " footprint-on-or-under-wall-top" : "") + (roofed ? " roofed" : "")
                + (rectEdifices != null && rectEdifices.Length > 0 && thing.def.size != IntVec2.One ? " under: " + string.Join(", ", rectEdifices) : "")
                + (origin.IsValid ? " from pod at " + origin : "");
        }

        public static void Postfix(Thing __result)
        {
            if (Current != null && __result is Skyfaller s && !s.def.skyfaller.reversed)
            {
                Current.Spawns.Add((s.def.defName, s.Position, s));
                Current.LandingAtSpawn[s] = s.Spawned && Landing(s.Map, s.Position);
            }
        }

        public static void ImpactPrefix(Skyfaller __instance)
        {
            if (Current != null && __instance.Spawned && !__instance.def.skyfaller.reversed)
                Current.Impacts.Add(Hit.At(__instance, __instance.Position, __instance.Map));
        }

        public static void PodOpenPrefix(ActiveTransporter __instance, out (IntVec3 pod, List<Pawn> pawns) __state)
        {
            __state = (__instance.Position, __instance.Contents?.innerContainer.OfType<Pawn>().ToList() ?? new List<Pawn>());
        }

        public static void PodOpenPostfix((IntVec3 pod, List<Pawn> pawns) __state)
        {
            if (Current == null)
                return;
            foreach (var p in __state.pawns.Where(p => p.Spawned))
            {
                var hit = Hit.At(p, p.Position, p.Map);
                hit.origin = __state.pod;
                Current.Emerged.Add(hit);
            }
        }

        /// <summary>The impact recorded for this skyfaller, if it has hit.</summary>
        public Hit ImpactOf(Skyfaller s) => Impacts.LastOrDefault(h => h.thing == s);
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
        recorderHarmony.Patch(AccessTools.Method(typeof(Skyfaller), "Impact"),
            prefix: new HarmonyMethod(typeof(SL.Recorder), nameof(SL.Recorder.ImpactPrefix)) { priority = Priority.Last });
        recorderHarmony.Patch(AccessTools.Method(typeof(ActiveTransporter), "PodOpen"),
            prefix: new HarmonyMethod(typeof(SL.Recorder), nameof(SL.Recorder.PodOpenPrefix)),
            postfix: new HarmonyMethod(typeof(SL.Recorder), nameof(SL.Recorder.PodOpenPostfix)));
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
        Rec.Spawns.Skip(from).Select(s => new { s.def, cell = s.cell.ToString(), where = SL.Where(Map, s.cell), landing = SL.Landing(Map, s.cell),
            terrain = s.cell.GetTerrain(Map)?.defName }).ToArray();

    /// <summary>Where the skyfallers spawned from index <paramref name="from"/> actually hit, in spawn order.</summary>
    protected List<SL.Recorder.Hit> ImpactsOf(int from, int to = int.MaxValue) =>
        Rec.Spawns.Skip(from).Take(to - from).Select(s => Rec.ImpactOf(s.thing)).ToList();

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
                // A bare wall top stops the drop but is not a landing; the wall under it is not reached (#163).
                ("wall top", new IntVec3(122, 0, 149), 2, false, new IntVec3(122, 0, 149)),
                ("wall under wall top", new IntVec3(122, 0, 85), 2, false, new IntVec3(122, 0, 149)),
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
            c.Check("a bare thin rock rooftop counts as a roof", ABSkyLanding.IsBareRooftop(Map, thinAbove));
            // Resolve never answers a basement or gap cell, from any cell of the map. Its answer is a landing, except in a
            // wall-top column, where it is the wall top itself: the drop stops there and must find another cell.
            int resolveBad = 0, wallTopColumns = 0;
            var wallTopTerrain = c.Def<TerrainDef>("AB_WallTop");
            int wallTopCells = Map.AllCells.Count(x => x.GetTerrain(Map) == wallTopTerrain);
            var wallTopAnswers = new HashSet<IntVec3>();
            foreach (var cell in Map.AllCells)
            {
                IntVec3 r = ABSkyLanding.Resolve(Map, bands, cell);
                bool wallTop = r.GetTerrain(Map) == wallTopTerrain;
                if (wallTop)
                {
                    wallTopColumns++;
                    wallTopAnswers.Add(r);
                }
                if (bands.InGutter(r) || bands.BandOf(r) < bands.surfaceBand
                    || (wallTop ? ABSkyLanding.IsLanding(Map, bands, r) : !ABSkyLanding.IsLanding(Map, bands, r)))
                    resolveBad++;
            }
            c.Event("resolve-all-cells", new { cells = Map.cellIndices.NumGridCells, bad = resolveBad, wallTopColumns, wallTopCells,
                wallTopAnswers = wallTopAnswers.Count });
            c.Check("Resolve of every cell of the map is a landing or (in a wall-top column) the non-landing wall top, never a basement or gap cell",
                resolveBad == 0 && wallTopCells > 0 && wallTopAnswers.Count == wallTopCells, new { resolveBad, wallTopCells, wallTopAnswers = wallTopAnswers.Count });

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

/// <summary>
/// Issue #163: a bare wall top is the top of the wall below. It is impassable, no drop may target or occupy it, and it
/// stops a drop from falling through into the wall. Drops forced at a wall top or at the wall under it (bypassing every
/// finder) are moved to a legal landing nearby, and the wall is left standing. Positive controls: ground, a floored
/// rooftop and a roof-punching pod into the room under a bare rooftop.
/// </summary>
public sealed class SkyLandingWallTopScenario : SkyLandingCase
{
    // The room's west wall at (122, 85); its wall top at (122, 149). The north wall at (127, 90); its top at (127, 154).
    private static readonly IntVec3 WallTop = new IntVec3(122, 0, 149), WallBelow = new IntVec3(122, 0, 85);
    private static readonly IntVec3 NorthTop = new IntVec3(127, 0, 154), NorthBelow = new IntVec3(127, 0, 90);
    private static readonly IntVec3 Ground = new IntVec3(100, 0, 96), Floored = new IntVec3(124, 0, 146);
    private static readonly IntVec3 BareRoof = new IntVec3(129, 0, 150), Room = new IntVec3(129, 0, 86);
    // The east wall at (132, 85) gets a constructed roof, so its top becomes a walkable rooftop over a roof-holding wall:
    // the state the raid-centre case reaches when its colonists roof the walls.
    private static readonly IntVec3 RoofedTop = new IntVec3(132, 0, 149), RoofedWall = new IntVec3(132, 0, 85);

    private readonly List<(string name, IntVec3 aim, int from, int to)> drops = new List<(string, IntVec3, int, int)>();
    private readonly List<Pawn> passengers = new List<Pawn>();
    private int meteorFrom = -1, meteorTo = -1;
    private Dictionary<IntVec3, int> wallHp;
    // Multi-cell edge overlaps: a 2x2 chunk whose root is a landing but whose footprint reaches the gap above the ground
    // floor, and one whose footprint reaches the north wall top.
    private static readonly IntVec3 GapEdge = new IntVec3(100, 0, 125), WallTopCorner = new IntVec3(124, 0, 153);
    private int chunkFrom = -1, chunkTo = -1;
    // No fit anywhere: a skyfaller taller than a floor (63 rows on 62-row floors) carrying a colonist and steel, aimed
    // at the west wall top.
    private Pawn noFitPawn;
    private Thing noFitSteel, noFitResult;
    private Skyfaller noFitFaller;
    private bool noFitThrew;
    private string noFitError;
    private bool noFitHeld;
    private int noFitSteelBefore, noFitSteelAfter;

    public override string Id => "aasb.sky-landing.wall-top";
    public override string Intent => "A bare wall top stops drops, is never a drop target, and pods or skyfallers forced at it or the wall below land on a legal cell nearby";

    private static readonly MethodInfo PodIsLanding =
        AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABPodDescent"), "IsLanding");
    private static readonly MethodInfo PodCanLandAt =
        AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABPodDescent"), "CanLandAt");

    private bool PodLanding(IntVec3 cell, bool punch) =>
        (bool)PodIsLanding.Invoke(null, new object[] { Map, SL.Bands(Map), cell, punch });

    private bool PodFits(IntVec3 cell, bool punch) =>
        (bool)PodCanLandAt.Invoke(null, new object[] { Map, SL.Bands(Map), cell, Rot4.North, IntVec2.One, punch });

    private Pawn Passenger()
    {
        var p = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer,
            forceGenerateNewPawn: true, canGeneratePawnRelations: false));
        p.relations?.ClearAllRelations();
        Track(p);
        passengers.Add(p);
        return p;
    }

    private void Drop(string name, IntVec3 aim, Action spawn)
    {
        int from = Rec.Spawns.Count;
        spawn();
        drops.Add((name, aim, from, Rec.Spawns.Count));
    }

    private object Probe(IntVec3 cell)
    {
        var bands = SL.Bands(Map);
        return new
        {
            cell = cell.ToString(), terrain = cell.GetTerrain(Map)?.defName, edifice = cell.GetEdifice(Map)?.def.defName,
            walkable = cell.Walkable(Map), passes = ABSkyLanding.Passes(Map, cell),
            hit = ABSkyLanding.HitBand(Map, bands, cell.x, cell.z % SL.Slot), landing = ABSkyLanding.IsLanding(Map, bands, cell),
            clearAbove = ABSkyLanding.ClearAbove(Map, bands, cell), cannotFall = ABSkyLanding.CannotFallTo(Map, bands, cell),
            resolve = ABSkyLanding.Resolve(Map, bands, cell).ToString(),
            podLandingPunch = PodLanding(cell, true), podLandingNoPunch = PodLanding(cell, false),
            podFitsPunch = PodFits(cell, true), dropPunch = DropCellFinder.CanPhysicallyDropInto(cell, Map, true),
            dropNoPunch = DropCellFinder.CanPhysicallyDropInto(cell, Map, false),
            skyfaller = DropCellFinder.SkyfallerCanLandAt(cell, Map, IntVec2.One),
        };
    }

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            RF.SetMode("AllFloors");
            SL.Build(c);
            Colonist(SL.ColonistAt);
            var bands = SL.Bands(Map);
            var wallTop = c.Def<TerrainDef>("AB_WallTop");
            Map.roofGrid.SetRoof(RoofedWall, RoofDefOf.RoofConstructed);
            c.Check("fixture: roofing the east wall turns its top into a walkable rooftop (live sky sync)",
                RoofedTop.GetTerrain(Map)?.defName == "AB_RoofSurface" && RoofedTop.Walkable(Map)
                && RoofedWall.GetEdifice(Map)?.def.defName == "Wall", Probe(RoofedTop));
            c.Check("fixture: the wall tops are bare AB_WallTop over standing walls, and impassable",
                new[] { WallTop, NorthTop }.All(t => t.GetTerrain(Map) == wallTop && !t.Walkable(Map))
                && new[] { WallBelow, NorthBelow }.All(w => w.GetEdifice(Map)?.def.defName == "Wall"),
                new { west = Probe(WallTop), north = Probe(NorthTop) });

            var probes = new Dictionary<string, object>
            {
                ["wallTop"] = Probe(WallTop), ["wallBelow"] = Probe(WallBelow), ["northTop"] = Probe(NorthTop),
                ["northBelow"] = Probe(NorthBelow), ["ground"] = Probe(Ground), ["floored"] = Probe(Floored),
                ["bareRoof"] = Probe(BareRoof), ["room"] = Probe(Room), ["roofedTop"] = Probe(RoofedTop),
                ["roofedWall"] = Probe(RoofedWall),
            };
            c.Event("wall-top-probes", probes);
            int wallTopLocal = WallTop.z % SL.Slot;
            c.Check("ray cast: a wall top stops the drop on its own floor and is not a landing; the wall under it is not a landing either",
                !ABSkyLanding.Passes(Map, WallTop) && ABSkyLanding.HitBand(Map, bands, WallTop.x, wallTopLocal) == 2
                && !ABSkyLanding.IsLanding(Map, bands, WallTop) && !ABSkyLanding.IsLanding(Map, bands, WallBelow)
                && !ABSkyLanding.ClearAbove(Map, bands, WallBelow)
                && !ABSkyLanding.IsLanding(Map, bands, NorthTop) && !ABSkyLanding.IsLanding(Map, bands, NorthBelow),
                new { wallTop = probes["wallTop"], wallBelow = probes["wallBelow"], northTop = probes["northTop"], northBelow = probes["northBelow"] });
            c.Check("a wall top and the wall below are never a drop target: every gate refuses them with or without roof punching",
                new[] { WallTop, WallBelow, NorthTop, NorthBelow }.All(x => !PodLanding(x, true) && !PodLanding(x, false)
                    && !PodFits(x, true) && !DropCellFinder.CanPhysicallyDropInto(x, Map, true)
                    && !DropCellFinder.CanPhysicallyDropInto(x, Map, false) && !DropCellFinder.SkyfallerCanLandAt(x, Map, IntVec2.One)),
                probes);
            c.Check("the backstop treats a wall top and the wall under it as cells nothing can fall to",
                ABSkyLanding.CannotFallTo(Map, bands, WallTop) && ABSkyLanding.CannotFallTo(Map, bands, WallBelow), probes);
            c.Check("positive controls: ground and a floored rooftop take any drop; the room under a bare rooftop takes a roof-punching pod only",
                ABSkyLanding.IsLanding(Map, bands, Ground) && DropCellFinder.CanPhysicallyDropInto(Ground, Map, false)
                && DropCellFinder.SkyfallerCanLandAt(Ground, Map, IntVec2.One)
                && ABSkyLanding.IsLanding(Map, bands, Floored) && DropCellFinder.CanPhysicallyDropInto(Floored, Map, false)
                && DropCellFinder.CanPhysicallyDropInto(Room, Map, true) && !DropCellFinder.CanPhysicallyDropInto(Room, Map, false),
                probes);
            c.Check("a rooftop over a roofed wall is a floor for every model: it stops the ray, it is the landing, and the wall under it is not",
                !ABSkyLanding.Passes(Map, RoofedTop) && ABSkyLanding.IsLanding(Map, bands, RoofedTop)
                && !ABSkyLanding.IsLanding(Map, bands, RoofedWall) && ABSkyLanding.Resolve(Map, bands, RoofedWall) == RoofedTop
                && PodLanding(RoofedTop, true) && PodLanding(RoofedTop, false)
                && DropCellFinder.CanPhysicallyDropInto(RoofedTop, Map, true) && !DropCellFinder.CanPhysicallyDropInto(RoofedWall, Map, true),
                new { roofedTop = probes["roofedTop"], roofedWall = probes["roofedWall"] });

            // Random searches never pick a wall top, wall under a wall top, or anything else that is not a landing.
            var random = new SL.Places();
            Rand.PushState(16301);
            try
            {
                for (int i = 0; i < 400; i++)
                {
                    random.Add(Map, DropCellFinder.RandomDropSpot(Map));
                    random.Add(Map, DropCellFinder.RandomDropSpot(Map, standableOnly: false));
                }
            }
            finally
            {
                Rand.PopState();
            }
            c.Check("random drop spots, standable or not, are never a wall top or the wall under it", random.Bad == 0
                && random.Invalid == 0 && random.Get("wall-top") == 0, random.Report());

            wallHp = new[] { WallBelow, NorthBelow, RoofedWall }.ToDictionary(w => w, w => w.GetEdifice(Map).HitPoints);

            // Forced targets: straight to MakeDropPodAt and SpawnSkyfaller, past every finder.
            Drop("steel pod at the west wall top", WallTop, () => DropPodUtility.MakeDropPodAt(WallTop, Map, SL.Pod(c)));
            Drop("steel pod at the north wall top", NorthTop, () => DropPodUtility.MakeDropPodAt(NorthTop, Map, SL.Pod(c)));
            Drop("steel pod at the wall under the west wall top", WallBelow, () => DropPodUtility.MakeDropPodAt(WallBelow, Map, SL.Pod(c)));
            Drop("colonist pod at the west wall top", WallTop, () =>
            {
                var info = new ActiveTransporterInfo { openDelay = 30 };
                info.innerContainer.TryAdd(Passenger());
                DropPodUtility.MakeDropPodAt(WallTop, Map, info);
            });
            Drop("colonist pod at the wall under the north wall top", NorthBelow, () =>
            {
                var info = new ActiveTransporterInfo { openDelay = 30 };
                info.innerContainer.TryAdd(Passenger());
                DropPodUtility.MakeDropPodAt(NorthBelow, Map, info);
            });
            // Through the finders: an aimed drop near the wall top.
            Drop("DropThingsNear the west wall top", WallTop, () =>
                DropPodUtility.DropThingsNear(WallTop, Map, new[] { ThingMaker.MakeThing(ThingDefOf.Steel) }, canRoofPunch: true));
            // Positive controls.
            Drop("control: steel pod at the ground", Ground, () => DropPodUtility.MakeDropPodAt(Ground, Map, SL.Pod(c)));
            Drop("control: steel pod at the floored rooftop", Floored, () => DropPodUtility.MakeDropPodAt(Floored, Map, SL.Pod(c)));
            Drop("control: roof-punching pod at the bare rooftop", BareRoof, () => DropPodUtility.MakeDropPodAt(BareRoof, Map, SL.Pod(c)));
            Drop("control: roof-punching pod at the rooftop over the roofed wall", RoofedTop, () => DropPodUtility.MakeDropPodAt(RoofedTop, Map, SL.Pod(c)));
            c.Event("forced-drops", drops.Select(d => new { d.name, aim = d.aim.ToString(), spawned = Spawned(d.from) }).ToArray());
        });
        View(new IntVec3(127, 0, 120), 40f);
        UntilLanded("the forced pods land", 3000);
        Until("the passengers leave their pods", () => passengers.All(p => p.Spawned), 2000);
        Hold(60);
        Shot("wall-top-pods-landed");
        Do(() =>
        {
            c.Event("wall-hp-after-pods", wallHp.Select(kv => new { cell = kv.Key.ToString(), before = kv.Value,
                after = kv.Key.GetEdifice(Map)?.HitPoints ?? -1, edifice = kv.Key.GetEdifice(Map)?.def.defName }).ToArray());
            c.Check("the walls under the targeted wall tops are still standing and undamaged after the pods",
                wallHp.All(kv => kv.Key.GetEdifice(Map)?.def.defName == "Wall" && kv.Key.GetEdifice(Map).HitPoints == kv.Value)
                && new[] { WallTop, NorthTop }.All(t => t.GetTerrain(Map)?.defName == "AB_WallTop")
                && RoofedWall.Roofed(Map) && RoofedTop.GetTerrain(Map)?.defName == "AB_RoofSurface",
                wallHp.Select(kv => kv.Key + " " + kv.Key.GetEdifice(Map)?.def.defName + " " + kv.Key.GetEdifice(Map)?.HitPoints).ToArray());
            Dismiss(passengers);
            // Non-pod skyfallers forced at the wall top and the wall below (the spawn backstop's job).
            meteorFrom = Rec.Spawns.Count;
            foreach (var cell in new[] { WallTop, WallBelow })
                SkyfallerMaker.SpawnSkyfaller(c.Def<ThingDef>("MeteoriteIncoming"), ThingMaker.MakeThing(c.Def<ThingDef>("ChunkGranite")), cell, Map);
            meteorTo = Rec.Spawns.Count;
            c.Event("forced-meteorites", Spawned(meteorFrom));
        });
        UntilLanded("the forced meteorites land", 3000);
        Hold(30);
        Do(() =>
        {
            var bands = SL.Bands(Map);
            var chunkSize = ThingDefOf.ShipChunkIncoming.size;
            CellRect gapRect = GenAdj.OccupiedRect(GapEdge, Rot4.North, chunkSize);
            CellRect cornerRect = GenAdj.OccupiedRect(WallTopCorner, Rot4.North, chunkSize);
            c.Check("fixture: each chunk's root cell is a cell a drop can fall to, but its footprint reaches the gap or a wall top",
                !ABSkyLanding.CannotFallTo(Map, bands, GapEdge) && gapRect.Cells.Any(x => bands.InGutter(x))
                && !ABSkyLanding.CannotFallTo(Map, bands, WallTopCorner)
                && cornerRect.Cells.Any(x => x.GetTerrain(Map) == ABDefOf.AB_WallTop),
                new { gap = gapRect.ToString(), corner = cornerRect.ToString(), gapRoot = Probe(GapEdge), cornerRoot = Probe(WallTopCorner) });
            chunkFrom = Rec.Spawns.Count;
            foreach (var cell in new[] { GapEdge, WallTopCorner })
                SkyfallerMaker.SpawnSkyfaller(ThingDefOf.ShipChunkIncoming, ThingDefOf.ShipChunk, cell, Map);
            chunkTo = Rec.Spawns.Count;
            c.Event("forced-chunks", Spawned(chunkFrom));

            // A copy of the ship chunk skyfaller no floor can hold. Never registered or saved.
            var tall = (ThingDef)AccessTools.Method(typeof(object), "MemberwiseClone").Invoke(ThingDefOf.ShipChunkIncoming, null);
            tall.defName = "AASB_TestNoFitFaller";
            tall.size = new IntVec2(3, SL.Slot - 1);
            c.Check("fixture: the no-fit skyfaller is taller than a floor, so no footprint of landings exists anywhere",
                tall.size.z > bands.bandHeight, new { size = tall.size.ToString(), bands.bandHeight });
            noFitPawn = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer,
                forceGenerateNewPawn: true, canGeneratePawnRelations: false));
            noFitPawn.relations?.ClearAllRelations();
            Track(noFitPawn);
            noFitSteel = ThingMaker.MakeThing(ThingDefOf.Steel);
            noFitSteel.stackCount = 30;
            noFitFaller = SkyfallerMaker.MakeSkyfaller(tall, new Thing[] { noFitPawn, noFitSteel });
            noFitSteelBefore = SteelOnMap();
            try
            {
                noFitResult = GenSpawn.Spawn(noFitFaller, WallTop, Map);
            }
            catch (Exception e)
            {
                noFitThrew = true;
                noFitError = e.ToString();
            }
            noFitHeld = ABHeldSkyfallers.Of(Map).Held.Contains(noFitFaller);
            noFitSteelAfter = SteelOnMap();
            c.Event("no-fit-skyfaller", new
            {
                steelBefore = noFitSteelBefore, steelAfter = noFitSteelAfter,
                threw = noFitThrew, error = noFitError, result = noFitResult?.ToString(), resultSpawned = noFitResult?.Spawned,
                fallerSpawned = noFitFaller.Spawned, fallerDestroyed = noFitFaller.Destroyed, held = noFitHeld,
                contents = noFitFaller.innerContainer.Select(t => t.ToString()).ToArray(),
            });
        });
        UntilLanded("the forced chunks land", 3000);
        Hold(30);
        Shot("wall-top-no-fit");
    }

    protected override void Verify(Context c)
    {
        var bands = SL.Bands(Map);
        var rows = new List<object>();
        bool podsOk = true, controlsOk = true;
        foreach (var d in drops)
        {
            var hits = ImpactsOf(d.from, d.to);
            bool control = d.name.StartsWith("control:");
            bool ok;
            if (!control)
            {
                // A legal landing nearby: not a wall top or the wall under one, standable, a pod landing without punching,
                // within the pod redirect's 16-cell search of the aimed column.
                ok = hits.Count == 1 && hits.All(h => h != null && !h.OnWallTop && h.edifice == null
                    && h.terrain != "AB_OpenAir" && h.standable && SL.Bands(Map).BandOf(h.cell) >= bands.surfaceBand
                    && SL2.ColumnDistance(h.cell, d.aim) <= 16 && h.cell != WallBelow && h.cell != NorthBelow);
                podsOk &= ok;
            }
            else if (d.aim == BareRoof)
            {
                // Punching: through the bare rooftop into the room, whose roof over the pod is gone when it hits.
                ok = hits.Count == 1 && hits[0] != null && SL.Where(Map, hits[0].cell) == "room" && !hits[0].roofed;
                controlsOk &= ok;
            }
            else
            {
                ok = hits.Count == 1 && hits[0] != null && hits[0].cell == d.aim;
                controlsOk &= ok;
            }
            rows.Add(new { d.name, aim = d.aim.ToString(), ok,
                spawned = Rec.Spawns.Skip(d.from).Take(d.to - d.from).Select(s => s.cell + " " + SL.Where(Map, s.cell)).ToArray(),
                hit = hits.Select(h => h?.ToString() ?? "no impact").ToArray() });
        }
        c.Event("forced-drop-results", rows);
        c.Check("pods forced at a wall top or the wall under it hit a legal cell nearby, never the wall top or the wall", podsOk, rows);
        c.Check("controls: pods at the ground, the floored rooftop and the rooftop over the roofed wall land where aimed; a roof-punching pod at the bare rooftop lands in the room",
            controlsOk, rows);

        var emerged = Rec.Emerged.Where(h => passengers.Contains(h.thing as Pawn)).ToList();
        c.Check("the passengers came out on standable ground, never on a wall top",
            emerged.Count == passengers.Count && emerged.All(h => !h.OnWallTop && h.terrain != "AB_OpenAir" && h.standable),
            emerged.Select(h => h.ToString()).ToArray());

        var meteors = ImpactsOf(meteorFrom, meteorTo);
        c.Check("meteorites forced at a wall top or the wall under it are moved by the backstop to a landing nearby",
            meteors.Count == 2 && meteors.All(h => h != null && !h.OnWallTop
                && !GenAdj.OccupiedRect(h.cell, Rot4.North, h.thing.def.size).Contains(WallBelow)
                && ABSkyLanding.IsLanding(Map, bands, h.cell) && SL2.ColumnDistance(h.cell, WallTop) <= 16),
            meteors.Select(h => h?.ToString() ?? "no impact").ToArray());
        var chunks = ImpactsOf(chunkFrom, chunkTo);
        c.Check("2x2 chunks forced with part of their footprint in the gap or on a wall top are moved whole onto landings on one floor",
            chunks.Count == 2 && chunks.All(h => h != null && !h.OnWallTop
                && GenAdj.OccupiedRect(h.cell, Rot4.North, h.thing.def.size).Cells.All(x => x.InBounds(Map) && !bands.InGutter(x)
                    && bands.BandOf(x) == bands.BandOf(h.cell) && ABSkyLanding.IsLanding(Map, bands, x)))
            && ChunkNear(chunks[0], GapEdge) && ChunkNear(chunks[1], WallTopCorner),
            chunks.Select(h => h?.ToString() ?? "no impact").ToArray());

        var holder = ABHeldSkyfallers.Of(Map);
        c.Check("with no footprint anywhere, a forced skyfaller does not fall: GenSpawn returns it unspawned and intact, no null and no exception",
            !noFitThrew && noFitResult == noFitFaller && noFitHeld && !noFitFaller.Spawned && !noFitFaller.Destroyed
            && Rec.ImpactOf(noFitFaller) == null,
            new { noFitThrew, noFitError, result = noFitResult?.ToString(), spawned = noFitFaller?.Spawned,
                destroyed = noFitFaller?.Destroyed, noFitHeld });
        c.Check("it is still held at the end, with its colonist alive inside and its 30 steel, none of which reached the map",
            holder.Held.Contains(noFitFaller) && noFitFaller.innerContainer.Contains(noFitPawn) && !noFitPawn.Spawned
            && !noFitPawn.Dead && !noFitPawn.Destroyed && noFitFaller.innerContainer.Contains(noFitSteel) && noFitSteel.stackCount == 30
            && noFitSteelAfter == noFitSteelBefore && SteelOnMap() == noFitSteelAfter,
            new { held = holder.Held.Select(h => h.ToString()).ToArray(), contents = noFitFaller.innerContainer.Select(t => t.ToString()).ToArray(),
                noFitSteelBefore, noFitSteelAfter, now = SteelOnMap() });
        // Its def is a test copy that is not registered, so it cannot be saved: discard it before the runner's reload.
        holder.GetDirectlyHeldThings().Remove(noFitFaller);
        noFitFaller.Destroy();
        c.Check("the walls are still standing and undamaged at the end",
            wallHp.All(kv => kv.Key.GetEdifice(Map)?.def.defName == "Wall" && kv.Key.GetEdifice(Map).HitPoints == kv.Value),
            wallHp.Select(kv => kv.Key + " " + kv.Key.GetEdifice(Map)?.def.defName + " " + kv.Key.GetEdifice(Map)?.HitPoints).ToArray());

        var allHits = Rec.Impacts.Where(h => h.OnWallTop).Select(h => h.ToString()).ToArray();
        c.Check("no skyfaller in this case hit a wall top", allHits.Length == 0, allHits);
    }

    private int SteelOnMap() => Map.listerThings.ThingsOfDef(ThingDefOf.Steel).Where(t => t.Spawned).Sum(t => t.stackCount);

    // Moved to the near search around the aimed column (radius 8), or the nearest ground cell when that is closer.
    private static bool ChunkNear(SL.Recorder.Hit h, IntVec3 aim) => h != null && SL2.ColumnDistance(h.cell, aim) <= 16;
}

// ---------------------------------------------------------------------------------------------------------------------

public class SkyLandingHeldScenario : SkyLandingCase
{
    // Aimed at the room's west wall top. Parked crashed shuttles (5x3, preventSkyfallersLandingOn) block every 5x3
    // footprint of landings on the map, so the backstop has nowhere to move it.
    private static readonly IntVec3 WallTop = new IntVec3(122, 0, 149);
    // Blockers touching this rect are removed after the reload to free a landing.
    private static readonly CellRect FreeArea = CellRect.FromLimits(96, 92, 104, 100);
    private static readonly IntVec2 Size = new IntVec2(5, 3);
    /// <summary>The crashed shuttle's rotation. The crashing shuttle lands with its first content's rotation.</summary>
    protected virtual Rot4 Rot => Rot4.North;

    private static readonly MethodInfo FitsMethod = AccessTools.Method(typeof(ABSkyLanding), "FootprintFits");

    private Skyfaller faller;
    // The rotation vanilla gives the skyfaller on spawn: its first content's. East in the rotated case; in the north
    // case the first content is the colonist, whose rotation gives the same 5x3 shape either way.
    private Rot4 landRot;
    private Thing result;
    private bool threw;
    private string error;
    private int steelBefore, crashedBefore, blockers, startTick;
    private string pawnId, steelId, fallerId;
    // After the reload.
    private int impactsFrom, spawnsFrom, steelAfterReload, crashedAfterReload;
    private List<IntVec3> freedRoots;
    // Footprints of landings that nothing prevents skyfallers on, but where granite stands: the backstop must not use them.
    private List<IntVec3> graniteCells = new List<IntVec3>();
    private List<IntVec3> graniteRoots;
    private HashSet<string> blockerIdsBefore;

    public override string Id => "aasb.sky-landing.held";
    public override string Intent => "A skyfaller that fits nowhere is held intact through a save and reload, and lands once when a landing frees up";
    public override string[] RequiredDefs => base.RequiredDefs.Concat(new[] { "ShuttleCrashing", "ShuttleCrashed" }).ToArray();

    private bool Fits(IntVec3 x) =>
        (bool)FitsMethod.Invoke(null, new object[] { Map, SL.Bands(Map), x, Rot, Size });

    private List<IntVec3> FittingRoots() => Map.AllCells.Where(Fits).ToList();

    private int SteelOnMap() => Map.listerThings.ThingsOfDef(ThingDefOf.Steel).Where(t => t.Spawned).Sum(t => t.stackCount);

    // The 30 steel is in the skyfaller, loose or in its colonist's inventory.
    private bool HasSteel(Skyfaller f) => f.innerContainer.Concat(f.innerContainer.OfType<Pawn>().SelectMany(p => p.inventory.innerContainer))
        .Any(t => t.GetUniqueLoadID() == steelId && t.stackCount == 30);

    // Spawned steel plus steel a pawn on the map carries or keeps: a colonist may haul it right after landing.
    private int SteelWithPawns() => SteelOnMap() + Map.mapPawns.AllPawnsSpawned.Sum(p =>
        (p.carryTracker?.CarriedThing?.def == ThingDefOf.Steel ? p.carryTracker.CarriedThing.stackCount : 0)
        + (p.inventory?.innerContainer.Where(t => t.def == ThingDefOf.Steel).Sum(t => t.stackCount) ?? 0));

    private int GraniteLeft() => graniteCells.Count(x => x.GetEdifice(Map)?.def.defName == "Granite");

    // Landings on one floor, with only natural rock standing on them, and some rock.
    private List<IntVec3> GraniteOnlyRoots()
    {
        var bands = SL.Bands(Map);
        return Map.AllCells.Where(x =>
        {
            if (bands.InGutter(x))
                return false;
            var r = GenAdj.OccupiedRect(x, Rot, Size);
            int band = bands.BandOf(x);
            bool rock = false;
            foreach (var y in r)
            {
                if (!y.InBounds(Map) || bands.InGutter(y) || bands.BandOf(y) != band || !ABSkyLanding.IsLanding(Map, bands, y))
                    return false;
                var e = y.GetEdifice(Map);
                if (e != null && e.def.building?.isNaturalRock != true)
                    return false;
                if (y.GetThingList(Map).Any(th => th.def.preventSkyfallersLandingOn))
                    return false;
                rock |= e != null;
            }
            return rock;
        }).ToList();
    }

    /// <summary>Replace up to three blockers away from the free area with granite, leaving footprints whose only
    /// obstacle is rock.</summary>
    private void GraniteAlternatives(Context c)
    {
        var bands = SL.Bands(Map);
        var picks = Map.listerThings.ThingsOfDef(ThingDefOf.ShuttleCrashed)
            .Where(t => t.Spawned && !t.OccupiedRect().ExpandedBy(6).Overlaps(FreeArea) && bands.BandOf(t.Position) == bands.surfaceBand
                // Keep the fixture's seam cells open.
                && !t.OccupiedRect().ExpandedBy(2).Overlaps(CellRect.FromLimits(FloorEdgesFixture.GapMinX, FloorEdgesFixture.GroundMinZ,
                    FloorEdgesFixture.GapMaxX, FloorEdgesFixture.GroundMinZ)))
            .Take(3).ToList();
        var granite = ThingDef.Named("Granite");
        // Internal to the mod; suspended so the new rock stays unroofed like the fixture's own granite seal.
        var sync = AccessTools.Field(typeof(ABSkySync), "Suspended");
        object was = sync.GetValue(null);
        sync.SetValue(null, true);
        try
        {
            foreach (var t in picks)
            {
                var r = t.OccupiedRect();
                t.Destroy(DestroyMode.Vanish);
                foreach (var x in r)
                    if (x.GetEdifice(Map) == null)
                    {
                        GenSpawn.Spawn(ThingMaker.MakeThing(granite), x, Map);
                        graniteCells.Add(x);
                    }
            }
        }
        finally
        {
            sync.SetValue(null, was);
        }
        graniteRoots = GraniteOnlyRoots();
        c.Event("granite", new { replaced = picks.Count, cells = graniteCells.Count, roots = graniteRoots.Count });
        c.Check("fixture: blockers replaced by granite leave footprints of landings whose only obstacle is rock",
            picks.Count > 0 && graniteRoots.Count > 0 && FittingRoots().Count == 0,
            new { picks = picks.Count, roots = graniteRoots.Count, fitting = FittingRoots().Count });
    }

    private int Crashed() => Map.listerThings.ThingsOfDef(ThingDefOf.ShuttleCrashed).Count(t => t.Spawned);

    // With rock allowed, the blocker replaces part of the fixture's granite seal.
    private bool Clean(CellRect r, int band, bool rock)
    {
        var bands = SL.Bands(Map);
        return r.Cells.All(x => x.InBounds(Map) && !bands.InGutter(x) && bands.BandOf(x) == band
            && x.GetTerrain(Map) != ABDefOf.AB_OpenAir && x.GetTerrain(Map) != ABDefOf.AB_WallTop
            && (x.GetEdifice(Map) == null || rock && x.GetEdifice(Map).def.building?.isNaturalRock == true)
            && x.GetFirstPawn(Map) == null
            // The fixture's seam cells stay open.
            && !(x.z == FloorEdgesFixture.GroundMinZ && x.x >= FloorEdgesFixture.GapMinX && x.x <= FloorEdgesFixture.GapMaxX));
    }

    /// <summary>Park crashed shuttles until no footprint of landings (5x3 for Rot) is free. Each one goes on the free footprint
    /// itself, or overlapping it where that would wipe a building or meet a pawn, or over natural rock.</summary>
    private int BlockEverything(Context c)
    {
        var bands = SL.Bands(Map);
        int placed = 0;
        var stuck = new List<string>();
        foreach (var x in Map.AllCells.OrderBy(x => x.z).ThenBy(x => x.x).ToList())
        {
            if (!Fits(x))
                continue;
            CellRect window = GenAdj.OccupiedRect(x, Rot, Size);
            int band = bands.BandOf(x);
            IntVec3 at = IntVec3.Invalid;
            for (int pass = 0; pass < 2 && !at.IsValid; pass++)
            for (int d = 0; d <= 6 && !at.IsValid; d++)
                for (int dx = -d; dx <= d && !at.IsValid; dx++)
                    for (int dz = -d; dz <= d && !at.IsValid; dz++)
                    {
                        if (Math.Max(Math.Abs(dx), Math.Abs(dz)) != d)
                            continue;
                        var p = x + new IntVec3(dx, 0, dz);
                        // Blockers are parked north-facing whatever the shape they block.
                        CellRect r = GenAdj.OccupiedRect(p, Rot4.North, Size);
                        if (r.Overlaps(window) && Clean(r, band, pass == 1))
                            at = p;
                    }
            if (!at.IsValid)
            {
                if (stuck.Count < 20)
                    stuck.Add(x.ToString());
                continue;
            }
            GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.ShuttleCrashed), at, Map, Rot4.North);
            placed++;
        }
        c.Event("blockers", new { placed, stuck });
        return placed;
    }

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            RF.SetMode("AllFloors");
            SL.Build(c);
            // In the basement room, where nothing can land, so no blocker is parked on it.
            Colonist(SL.BasementRoom.CenterCell);
            var bands = SL.Bands(Map);
            c.Check("fixture: the aim is a bare wall top, which nothing can fall to",
                WallTop.GetTerrain(Map) == ABDefOf.AB_WallTop && ABSkyLanding.CannotFallTo(Map, bands, WallTop));
            int before = FittingRoots().Count;
            var sw = Stopwatch.StartNew();
            blockers = BlockEverything(c);
            sw.Stop();
            var left = FittingRoots();
            c.Event("map-blocked", new { fittingBefore = before, blockers, fittingAfter = left.Count, ms = sw.ElapsedMilliseconds,
                left = left.Take(10).Select(x => x.ToString()).ToArray() });
            c.Check("fixture: parked crashed shuttles leave no 5x3 footprint of landings anywhere on the map",
                before > 0 && blockers > 0 && left.Count == 0, new { before, blockers, left = left.Take(10).Select(x => x.ToString()).ToArray() });
            GraniteAlternatives(c);
            blockerIdsBefore = new HashSet<string>(Map.listerThings.ThingsOfDef(ThingDefOf.ShuttleCrashed).Where(t => t.Spawned).Select(t => t.GetUniqueLoadID()));
            sw.Restart();
            bool found = ABSkyLanding.TryResolveLanding(Map, bands, WallTop, Rot, Size, out IntVec3 none);
            sw.Stop();
            c.Event("no-fit-search", new { found, none = none.ToString(), ms = sw.Elapsed.TotalMilliseconds });
            c.Check("fixture: the backstop's search finds no landing for a 5x3 skyfaller", !found, new { none = none.ToString() });

            var pawn = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer,
                forceGenerateNewPawn: true, canGeneratePawnRelations: false));
            pawn.relations?.ClearAllRelations();
            Track(pawn);
            var steel = ThingMaker.MakeThing(ThingDefOf.Steel);
            steel.stackCount = 30;
            // A crashing shuttle with a passenger and cargo. Contents come out last first: the crashed shuttle is last
            // so it is placed first, as an impassable building would wipe steel already lying under it.
            var crashed = ThingMaker.MakeThing(ThingDefOf.ShuttleCrashed);
            if (Rot == Rot4.North)
                faller = SkyfallerMaker.MakeSkyfaller(ThingDefOf.ShuttleCrashing, new Thing[] { pawn, steel, crashed });
            else
            {
                // The rotated shuttle is the first content, so the skyfaller takes its rotation (Skyfaller.SpawnSetup).
                // It is placed last and would wipe loose steel under it, so the colonist carries the steel instead.
                crashed.Rotation = Rot;
                pawn.inventory.innerContainer.TryAdd(steel);
                faller = SkyfallerMaker.MakeSkyfaller(ThingDefOf.ShuttleCrashing, new Thing[] { crashed, pawn });
            }
            landRot = faller.innerContainer[0].Rotation;
            pawnId = pawn.GetUniqueLoadID();
            steelId = steel.GetUniqueLoadID();
            fallerId = faller.GetUniqueLoadID();
            steelBefore = SteelOnMap();
            crashedBefore = Crashed();
            startTick = Find.TickManager.TicksGame;
            try
            {
                result = GenSpawn.Spawn(faller, WallTop, Map);
            }
            catch (Exception e)
            {
                threw = true;
                error = e.ToString();
            }
            c.Event("held", new { threw, error, result = result?.ToString(), spawned = faller.Spawned, destroyed = faller.Destroyed,
                rot = faller.Rotation.ToStringHuman(), cargoRot = faller.innerContainer.FirstOrDefault()?.Rotation.ToStringHuman(),
                held = ABHeldSkyfallers.Of(Map).Held.Select(h => h.ToString()).ToArray(),
                contents = faller.innerContainer.Select(t => t.ToString()).ToArray() });
        });
        // At least two retries while everything is blocked.
        Until("two retries pass", () => Find.TickManager.TicksGame >= startTick + 2 * ABHeldSkyfallers.RetryInterval + 10, 20000);
        View(WallTop, 40f);
        Shot("held-blocked");
    }

    protected override void Verify(Context c)
    {
        var holder = ABHeldSkyfallers.Of(Map);
        c.Check("the skyfaller that fits nowhere is not spawned: GenSpawn returned it unspawned and undestroyed, with no exception",
            !threw && result == faller && !faller.Spawned && !faller.Destroyed, new { threw, error, result = result?.ToString() });
        c.Check("after two retries it is still held, unspawned, with the crashed shuttle, the colonist (alive) and 30 steel inside",
            holder.Held.Count == 1 && holder.Held[0] == faller && !faller.Spawned && faller.innerContainer.Count == (Rot == Rot4.North ? 3 : 2)
            && faller.innerContainer.Any(t => t is Pawn p && p.GetUniqueLoadID() == pawnId && !p.Dead && !p.Spawned)
            && HasSteel(faller)
            && faller.innerContainer.Any(t => t.def == ThingDefOf.ShuttleCrashed),
            new { held = holder.Held.Select(h => h.ToString()).ToArray(), contents = faller.innerContainer.Select(t => t.ToString()).ToArray() });
        var pawn = faller.innerContainer.OfType<Pawn>().FirstOrDefault();
        c.Check("it is held with the rotation it lands with, its first content's (" + landRot.ToStringHuman() + ")",
            faller.Rotation == landRot && GenAdj.OccupiedRect(IntVec3.Zero, landRot, Size) == GenAdj.OccupiedRect(IntVec3.Zero, Rot, Size)
            && (Rot == Rot4.North || landRot == Rot && faller.innerContainer[0].def == ThingDefOf.ShuttleCrashed),
            new { rot = faller.Rotation.ToStringHuman(), first = faller.innerContainer.FirstOrDefault()?.ToString(), firstRot = faller.innerContainer.FirstOrDefault()?.Rotation.ToStringHuman() });
        c.Check("the held colonist is on the map (MapHeld, among the map's unspawned pawns) and not a world pawn",
            pawn != null && pawn.MapHeld == Map && !pawn.IsWorldPawn() && Map.mapPawns.AllPawnsUnspawned.Contains(pawn),
            new { mapHeld = pawn?.MapHeld?.ToString(), world = pawn?.IsWorldPawn() });
        var spawned = Rec.Spawns.Where(s => s.def == "ShuttleCrashing").Select(s => new { s.cell, spawned = s.thing.Spawned, landing = Rec.LandingAtSpawn.TryGetValue(s.thing, out bool l) && l }).ToList();
        c.Check("nothing fell: no shuttle skyfaller was spawned on the map, nothing hit, no steel or crashed shuttle appeared",
            spawned.All(s => !s.spawned) && !Rec.Impacts.Any(h => h.def == "ShuttleCrashing")
            && SteelOnMap() == steelBefore && Crashed() == crashedBefore && GraniteLeft() == graniteCells.Count,
            new { spawned = spawned.Select(s => s.ToString()).ToArray(), steel = SteelOnMap(), steelBefore, crashed = Crashed(), crashedBefore });
    }

    public override void AfterReload(Context c)
    {
        var holder = ABHeldSkyfallers.Of(Map);
        var held = holder.Held.ToList();
        var f = held.FirstOrDefault();
        c.Check("after the reload the same skyfaller is held, aimed at the wall top with its landing rotation, with the same colonist (alive) and 30 steel",
            held.Count == 1 && f.GetUniqueLoadID() == fallerId && !f.Spawned && f.Position == WallTop && f.Rotation == landRot
            && f.innerContainer[0].Rotation == landRot && f.innerContainer.Any(t => t.def == ThingDefOf.ShuttleCrashed && t.Rotation == Rot)
            && f.innerContainer.Any(t => t is Pawn p && p.GetUniqueLoadID() == pawnId && !p.Dead && p.MapHeld == Map && !p.IsWorldPawn())
            && HasSteel(f)
            && f.innerContainer.Any(t => t.def == ThingDefOf.ShuttleCrashed),
            new { held = held.Select(h => h.GetUniqueLoadID() + " at " + h.Position + " " + h.Rotation.ToStringHuman()).ToArray(),
                contents = f?.innerContainer.Select(t => t.GetUniqueLoadID() + " x" + t.stackCount).ToArray() });
        var blockersNow = new HashSet<string>(Map.listerThings.ThingsOfDef(ThingDefOf.ShuttleCrashed).Where(t => t.Spawned).Select(t => t.GetUniqueLoadID()));
        c.Check("after the reload every blocker and every granite cell is still there",
            blockersNow.SetEquals(blockerIdsBefore) && GraniteLeft() == graniteCells.Count,
            new { blockers = blockersNow.Count, before = blockerIdsBefore?.Count, granite = GraniteLeft(), graniteCells = graniteCells.Count,
                graniteRoots = graniteRoots?.Count, graniteRootsNow = GraniteOnlyRoots().Count });
        steelAfterReload = SteelWithPawns();
        crashedAfterReload = Crashed();
        impactsFrom = Rec.Impacts.Count;
        spawnsFrom = Rec.Spawns.Count;

        // Free a landing: remove the blockers that touch the free area.
        var removed = Map.listerThings.ThingsOfDef(ThingDefOf.ShuttleCrashed).Where(t => t.Spawned && t.OccupiedRect().Overlaps(FreeArea)).ToList();
        var removedRects = removed.Select(t => t.OccupiedRect()).ToList();
        foreach (var t in removed)
            t.Destroy(DestroyMode.Vanish);
        freedRoots = FittingRoots();
        var blockerIds = new HashSet<string>(Map.listerThings.ThingsOfDef(ThingDefOf.ShuttleCrashed).Where(t => t.Spawned).Select(t => t.GetUniqueLoadID()));
        var bands = SL.Bands(Map);
        c.Event("freed", new { removed = removed.Count, roots = freedRoots.Select(x => x.ToString()).ToArray() });
        c.Check("fixture: removing the blockers in the free area opens footprints of its shape there and nowhere else",
            removed.Count > 0 && freedRoots.Count > 0 && freedRoots.All(x => bands.BandOf(x) == bands.surfaceBand
                && removedRects.Any(r => GenAdj.OccupiedRect(x, Rot, Size).Overlaps(r))),
            new { removed = removed.Count, roots = freedRoots.Count });

        int start = Find.TickManager.TicksGame;
        c.Wait(() => holder.Held.Count == 0 && Rec.Impacts.Count > impactsFrom, ABHeldSkyfallers.RetryInterval + 1500, 300, "the held skyfaller lands");
        int landedTick = Find.TickManager.TicksGame;
        // Contents come out in the impact's tick: count them before the colonist hauls anything.
        int steelLanded = SteelWithPawns();
        var crashedNow = Map.listerThings.ThingsOfDef(ThingDefOf.ShuttleCrashed).Where(t => t.Spawned).ToList();
        var newCrashedThings = crashedNow.Where(t => !blockerIds.Contains(t.GetUniqueLoadID())).ToList();
        var newCrashed = newCrashedThings.Select(t => t.Position + " " + t.Rotation.ToStringHuman() + " " + t.OccupiedRect()).ToList();
        var lostBlockers = blockerIds.Count(id => !crashedNow.Any(t => t.GetUniqueLoadID() == id));
        int graniteAtImpact = GraniteLeft();
        // Two more retry intervals: nothing else may fall.
        c.Wait(() => Find.TickManager.TicksGame >= landedTick + 2 * ABHeldSkyfallers.RetryInterval, 2 * ABHeldSkyfallers.RetryInterval + 100, 300, "settle after landing");

        var impacts = Rec.Impacts.Skip(impactsFrom).Where(h => h.def == "ShuttleCrashing").ToList();
        var spawns = Rec.Spawns.Skip(spawnsFrom).Where(s => s.def == "ShuttleCrashing").ToList();
        var hit = impacts.FirstOrDefault();
        c.Event("landed", new { ticks = landedTick - start, impacts = impacts.Select(h => h.ToString()).ToArray(),
            spawns = spawns.Select(s => s.cell + " " + SL.Where(Map, s.cell)).ToArray() });
        c.Check("it was spawned once and hit once, within a retry interval and its fall",
            impacts.Count == 1 && spawns.Count == 1 && landedTick - start <= ABHeldSkyfallers.RetryInterval + 400,
            new { impacts = impacts.Count, spawns = spawns.Count, ticks = landedTick - start });
        c.Check("it hit with its landing rotation on a freed footprint of ground-floor landings, never a wall top",
            hit != null && hit.rot == landRot && hit.rect == GenAdj.OccupiedRect(hit.cell, Rot, Size) && freedRoots.Contains(hit.cell) && !hit.OnWallTop
            && GenAdj.OccupiedRect(hit.cell, Rot, Size).Cells.All(x => ABSkyLanding.IsLanding(Map, bands, x) && bands.BandOf(x) == bands.surfaceBand),
            hit?.ToString());
        var pawn = Map.mapPawns.AllPawnsSpawned.FirstOrDefault(p => p.GetUniqueLoadID() == pawnId);
        c.Check("its colonist came out alive on a standable cell of the ground floor, not a wall top",
            pawn != null && !pawn.Dead && pawn.Position.Standable(Map) && pawn.Position.GetTerrain(Map) != ABDefOf.AB_WallTop
            && bands.BandOf(pawn.Position) == bands.surfaceBand,
            pawn == null ? "not spawned" : SL.Recorder.Hit.At(pawn, pawn.Position, Map).ToString());
        c.Check("its 30 steel and its crashed shuttle reached the map, once; the shuttle keeps its rotation and sits on the impact footprint",
            steelLanded - steelAfterReload == 30 && newCrashed.Count == 1 && hit != null && newCrashedThings[0].Rotation == Rot
            // North: the wreck is placed first, on the impact footprint. Rotated: it is the first content, so vanilla places
            // the colonist first and may nudge the wreck off the colonist's cell; it must still overlap the impact and lie
            // on ground-floor landings. (The rotation case checks the exact footprint with no passenger.)
            && (Rot == Rot4.North ? newCrashedThings[0].OccupiedRect() == hit.rect
                : newCrashedThings[0].OccupiedRect().Overlaps(hit.rect) && newCrashedThings[0].OccupiedRect().Cells.All(x =>
                    ABSkyLanding.IsLanding(Map, bands, x) && bands.BandOf(x) == bands.surfaceBand && !SL.WallTopOnPath(Map, x))),
            new { steelLanded, steelAfterReload, newCrashed, lostBlockers, steelLater = SteelWithPawns(), crashedLater = Crashed(), crashedAfterReload });
        // Counted in the impact's tick. Vanilla's crash explosion (radius 3, Bomb) may destroy nearby wrecks a few ticks later.
        c.Check("at impact no remaining blocker and no granite cell had been lost, and the impact touched no granite-only footprint",
            lostBlockers == 0 && graniteAtImpact == graniteCells.Count
            && !impacts.Any(h => graniteRoots.Any(g => GenAdj.OccupiedRect(g, Rot, Size).Overlaps(GenAdj.OccupiedRect(h.cell, Rot, Size)))),
            new { lostBlockers, graniteAtImpact, graniteLater = GraniteLeft(), graniteCells = graniteCells.Count });
        c.Check("nothing is held any more", holder.Held.Count == 0);
    }
}

// ---------------------------------------------------------------------------------------------------------------------

/// <summary>The held case with the crashed shuttle facing east: the crashing shuttle lands 3x5, not the 5x3 of the
/// rotation it is spawned with.</summary>
public sealed class SkyLandingHeldRotatedScenario : SkyLandingHeldScenario
{
    public override string Id => "aasb.sky-landing.held-rotated";
    public override string Intent => "A skyfaller held for lack of a landing keeps the rotation it lands with through a save and reload and lands on a footprint of that shape";
    protected override Rot4 Rot => Rot4.East;
}

// ---------------------------------------------------------------------------------------------------------------------

/// <summary>Issue #163 review: a crashing shuttle spawned facing north but carrying an east-facing crashed shuttle lands
/// 3x5 (Skyfaller.SpawnSetup takes its first content's rotation). The backstop must judge that footprint.</summary>
public sealed class SkyLandingRotationScenario : SkyLandingCase
{
    // West of the room: the north-facing 5x3 footprint (118..122, 84..86) meets the west wall, under its wall top; the
    // east-facing 3x5 footprint (119..121, 83..87) is clear, and so is the wreck's interaction cell (118, 85). It must
    // land where aimed.
    private static readonly IntVec3 EastClean = new IntVec3(120, 0, 85);
    // South of the room: the 5x3 footprint (123..127, 77..79) is clear; the 3x5 one (124..126, 76..80) meets the south
    // wall at (124..126, 80), under its wall tops. It must be moved.
    private static readonly IntVec3 NorthClean = new IntVec3(125, 0, 78);
    private static readonly IntVec2 Size = new IntVec2(5, 3);
    private static readonly MethodInfo FitsMethod = AccessTools.Method(typeof(ABSkyLanding), "FootprintFits");

    private readonly List<(string name, IntVec3 aim, Skyfaller faller, Thing crashed)> drops = new List<(string, IntVec3, Skyfaller, Thing)>();
    private List<IntVec3> southWall;

    public override string Id => "aasb.sky-landing.rotation";
    public override string Intent => "The backstop judges a rotatable skyfaller by the rotation it lands with (its first content's), not the one it is spawned with";
    public override string[] RequiredDefs => base.RequiredDefs.Concat(new[] { "ShuttleCrashing", "ShuttleCrashed" }).ToArray();

    private bool Fits(IntVec3 x, Rot4 rot) => (bool)FitsMethod.Invoke(null, new object[] { Map, SL.Bands(Map), x, rot, Size });

    private void Crash(string name, IntVec3 aim)
    {
        var crashed = ThingMaker.MakeThing(ThingDefOf.ShuttleCrashed);
        crashed.Rotation = Rot4.East;
        var faller = SkyfallerMaker.MakeSkyfaller(ThingDefOf.ShuttleCrashing, crashed);
        // Spawned with the default rotation, north, as ShipJob_Arrive and QuestPart_SpawnSkyfaller do.
        GenSpawn.Spawn(faller, aim, Map);
        drops.Add((name, aim, faller, crashed));
        Ctx.Event("crash-spawned", new { name, aim = aim.ToString(), at = faller.Position.ToString(), spawned = faller.Spawned,
            rot = faller.Rotation.ToStringHuman(), rect = faller.Spawned ? faller.OccupiedRect().ToString() : null });
    }

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            RF.SetMode("AllFloors");
            SL.Build(c);
            Colonist(SL.ColonistAt);
            southWall = new[] { 124, 125, 126 }.Select(x => new IntVec3(x, 0, 80)).ToList();
            var probe = new
            {
                eastCleanNorth = Fits(EastClean, Rot4.North), eastCleanEast = Fits(EastClean, Rot4.East),
                northCleanNorth = Fits(NorthClean, Rot4.North), northCleanEast = Fits(NorthClean, Rot4.East),
                westWall = new IntVec3(122, 0, 85).GetEdifice(Map)?.def.defName,
                southWall = southWall.Select(w => w.GetEdifice(Map)?.def.defName + "/" + SL.WallTopOnPath(Map, w)).ToArray(),
            };
            c.Event("rotation-probe", probe);
            c.Check("fixture: at the east aim only the east-facing footprint fits; at the south aim only the north-facing one",
                !probe.eastCleanNorth && probe.eastCleanEast && probe.northCleanNorth && !probe.northCleanEast
                && southWall.All(w => w.GetEdifice(Map)?.def.defName == "Wall" && SL.WallTopOnPath(Map, w)), probe);
            Crash("east-facing footprint clear, north-facing one on the west wall", EastClean);
        });
        View(new IntVec3(128, 0, 82), 30f);
        UntilLanded("the first crashing shuttle lands", 3000);
        Hold(30);
        Do(() => Crash("north-facing footprint clear, east-facing one on the south wall", NorthClean));
        UntilLanded("the second crashing shuttle lands", 3000);
        Hold(60);
        Shot("rotation-landed");
    }

    protected override void Verify(Context c)
    {
        var bands = SL.Bands(Map);
        var rows = drops.Select(d =>
        {
            var hit = Rec.ImpactOf(d.faller);
            return new
            {
                d.name, aim = d.aim.ToString(), hit = hit?.ToString() ?? "no impact",
                crashed = d.crashed.Spawned ? d.crashed.Position + " " + d.crashed.Rotation.ToStringHuman() + " " + d.crashed.OccupiedRect() : "not spawned",
                d, h = hit,
            };
        }).ToList();
        c.Event("rotation-results", rows.Select(r => new { r.name, r.aim, r.hit, r.crashed }).ToArray());
        bool Legal(SL.Recorder.Hit h) => h != null && h.rot == Rot4.East && h.rect == GenAdj.OccupiedRect(h.cell, Rot4.East, Size)
            && !h.OnWallTop && h.rect.Cells.All(x => x.InBounds(Map) && !bands.InGutter(x) && bands.BandOf(x) == bands.BandOf(h.cell)
                && ABSkyLanding.IsLanding(Map, bands, x));
        bool Wreck((string name, IntVec3 aim, Skyfaller faller, Thing crashed) d, SL.Recorder.Hit h) =>
            h != null && d.crashed.Spawned && d.crashed.Rotation == Rot4.East && d.crashed.OccupiedRect() == h.rect;
        var a = rows[0];
        var b = rows.Count > 1 ? rows[1] : null;
        c.Check("each crashing shuttle hit once, facing east, on a 3x5 footprint of landings on one floor, none on or under a wall top",
            rows.Count == 2 && rows.All(r => Rec.Impacts.Count(h => h.thing == r.d.faller) == 1 && Legal(r.h)),
            rows.Select(r => new { r.name, r.hit }).ToArray());
        c.Check("its crashed shuttle lies facing east on exactly the footprint it hit",
            rows.Count == 2 && rows.All(r => Wreck(r.d, r.h)), rows.Select(r => new { r.name, r.hit, r.crashed }).ToArray());
        c.Check("east-facing footprint clear: it landed where aimed although the north-facing footprint meets the west wall",
            a.h != null && a.h.cell == EastClean, a.hit);
        c.Check("north-facing footprint clear: it was moved, because its real east-facing footprint meets the south wall",
            b?.h != null && b.h.cell != NorthClean && !b.h.rect.Cells.Any(x => southWall.Contains(x)), b?.hit);
        c.Check("the south wall it was aimed across still stands",
            southWall.All(w => w.GetEdifice(Map)?.def.defName == "Wall"),
            southWall.Select(w => w + " " + w.GetEdifice(Map)?.def.defName + " " + w.GetEdifice(Map)?.HitPoints).ToArray());
    }
}

/// <summary>Issue #163 review: GenSpawn.Spawn checks the bounds of the rotation it is given before Skyfaller.SpawnSetup
/// turns the skyfaller to its first content's rotation. A crashing shuttle spawned north but carrying an east-facing wreck,
/// aimed one cell from the east edge, has a legal 3x5 footprint but a 5x3 one off the map. The backstop must pass the
/// real rotation on, both where aimed and when it moves the shuttle to such a root.</summary>
public sealed class SkyLandingRotationEdgeScenario : SkyLandingCase
{
    private static readonly IntVec2 Size = new IntVec2(5, 3);
    private static readonly MethodInfo FitsMethod = AccessTools.Method(typeof(ABSkyLanding), "FootprintFits");

    private readonly List<(string name, IntVec3 aim, Skyfaller faller, Thing crashed)> drops = new List<(string, IntVec3, Skyfaller, Thing)>();

    public override string Id => "aasb.sky-landing.rotation-edge";
    public override string Intent => "A rotatable skyfaller whose landing footprint fits at the map edge but whose spawn rotation's footprint does not still spawns, where aimed or moved";
    public override string[] RequiredDefs => base.RequiredDefs.Concat(new[] { "ShuttleCrashing", "ShuttleCrashed" }).ToArray();

    private bool Fits(IntVec3 x, Rot4 rot) => (bool)FitsMethod.Invoke(null, new object[] { Map, SL.Bands(Map), x, rot, Size });

    private void Crash(string name, IntVec3 aim)
    {
        var crashed = ThingMaker.MakeThing(ThingDefOf.ShuttleCrashed);
        crashed.Rotation = Rot4.East;
        var faller = SkyfallerMaker.MakeSkyfaller(ThingDefOf.ShuttleCrashing, crashed);
        Thing result = GenSpawn.Spawn(faller, aim, Map, Rot4.North);
        drops.Add((name, aim, faller, crashed));
        Ctx.Event("crash-spawned", new { name, aim = aim.ToString(), result = result != null, at = faller.Position.ToString(),
            spawned = faller.Spawned, rot = faller.Rotation.ToStringHuman(), rect = faller.Spawned ? faller.OccupiedRect().ToString() : null });
    }

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            RF.SetMode("AllFloors");
            SL.Build(c);
            Colonist(SL.ColonistAt);
            var bands = SL.Bands(Map);
            int x = Map.Size.x - 2;
            // Clear the east strip of every landing floor that reaches the edge, so 3x5 roots exist there.
            var edgeLandings = Enumerable.Range(0, Map.Size.z).Select(z => new IntVec3(x + 1, 0, z))
                .Where(e => !bands.InGutter(e) && ABSkyLanding.IsLanding(Map, bands, e)).ToList();
            var blockers = new List<string>();
            foreach (var e in edgeLandings)
            {
                for (int dx = 0; dx < 6; dx++)
                {
                    var cell = new IntVec3(e.x - dx, 0, e.z);
                    foreach (var t in cell.GetThingList(Map).ToList())
                    {
                        if (t is Pawn || t.def.category == ThingCategory.Mote) continue;
                        blockers.Add(t.def.defName);
                        t.Destroy();
                    }
                }
            }
            c.Event("edge-cleared", new { edgeLandings = edgeLandings.Count, blockers = blockers.GroupBy(b => b).Select(g => g.Key + " x" + g.Count()).ToArray(),
                sample = edgeLandings.Take(3).Select(e => new { e = e.ToString(), standable = e.Standable(Map), terrain = e.GetTerrain(Map)?.defName,
                    fitsEast = Fits(e + IntVec3.West, Rot4.East) }).ToArray() });
            // Two clear 3x5 roots at x = width - 2, far enough apart that the first wreck does not cover the second.
            var roots = Enumerable.Range(0, Map.Size.z).Select(z => new IntVec3(x, 0, z))
                .Where(r => Fits(r, Rot4.East) && !GenAdj.OccupiedRect(r, Rot4.North, Size).InBounds(Map))
                .ToList();
            IntVec3 first = IntVec3.Invalid, second = IntVec3.Invalid;
            foreach (var r in roots)
            {
                var o = roots.FirstOrDefault(q => q.z >= r.z + 12 && q.z <= r.z + 40);
                if (o.x == x)
                {
                    first = r;
                    second = o;
                    break;
                }
            }
            c.Event("edge-probe", new { width = Map.Size.x, roots = roots.Count, first = first.ToString(), second = second.ToString(),
                rootZ = roots.Select(r => r.z).ToArray(), edgeLandings = Enumerable.Range(0, Map.Size.z).Count(z => ABSkyLanding.IsLanding(Map, bands, new IntVec3(x + 1, 0, z))),
                firstNorthInBounds = first.IsValid && GenAdj.OccupiedRect(first, Rot4.North, Size).InBounds(Map) });
            c.Check("fixture: a 3x5 landing root one cell from the east edge whose 5x3 footprint leaves the map", roots.Count > 0 && first.IsValid && second.IsValid, roots.Count);
            if (first.IsValid) Crash("aimed at an edge root: 3x5 fits, 5x3 off the map", first);
            // Aimed at the edge cell itself: no 3x5 footprint there, so the backstop moves it. Wall off every other nearby
            // root so the only footprint within reach is the edge root (also 5x3 off the map).
            if (second.IsValid)
            {
                foreach (var cell in CellRect.CenteredOn(second, 10).ClipInsideMap(Map).Cells)
                {
                    if (cell.x < x - 1 && bands.BandOf(cell) == bands.BandOf(second) && cell.GetEdifice(Map) == null)
                        GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.Steel), cell, Map);
                }
                c.Event("redirect-probe", new { aim = new IntVec3(x + 1, 0, second.z).ToString(),
                    roots = CellRect.CenteredOn(second, 10).ClipInsideMap(Map).Cells.Where(r => Fits(r, Rot4.East)).Select(r => r.ToString()).ToArray() });
                Crash("aimed at the edge cell: moved to an edge root whose 5x3 footprint is off the map", new IntVec3(x + 1, 0, second.z));
            }
        });
        UntilLanded("the crashing shuttles land", 3000);
        Hold(60);
    }

    protected override void Verify(Context c)
    {
        var rows = drops.Select(d => new { d.name, d.aim, d.faller, d.crashed, h = Rec.ImpactOf(d.faller) }).ToList();
        c.Event("edge-results", rows.Select(r => new { r.name, aim = r.aim.ToString(), hit = r.h?.cell.ToString() ?? "no impact",
            rot = r.h?.rot.ToStringHuman(), rect = r.h?.rect.ToString(),
            crashed = r.crashed.Spawned ? r.crashed.Position + " " + r.crashed.Rotation.ToStringHuman() : "not spawned" }).ToArray());
        int x = Map.Size.x - 2;
        c.Check("both crashing shuttles spawned and hit once, facing east, on an in-bounds 3x5 footprint",
            rows.Count == 2 && rows.All(r => r.h != null && Rec.Impacts.Count(h => h.thing == r.faller) == 1 && r.h.rot == Rot4.East
                && r.h.rect.InBounds(Map) && r.h.rect.Width == 3 && r.h.rect.Height == 5),
            rows.Select(r => r.h?.cell.ToString() ?? "no impact").ToArray());
        c.Check("the first landed where aimed", rows.Count > 0 && rows[0].h != null && rows[0].h.cell == rows[0].aim, rows.FirstOrDefault()?.h?.cell.ToString());
        c.Check("the second was moved to a root one cell from the edge, whose 5x3 footprint is off the map",
            rows.Count > 1 && rows[1].h != null && rows[1].h.cell.x == x && !GenAdj.OccupiedRect(rows[1].h.cell, Rot4.North, Size).InBounds(Map),
            rows.Count > 1 ? rows[1].h?.cell.ToString() : null);
        // The walls that force the move also block the second wreck's interaction cell, so vanilla places that wreck
        // nearby; only the first must lie on its impact footprint.
        c.Check("each wreck lies facing east, the first on its impact footprint",
            rows.Count == 2 && rows.All(r => r.h != null && r.crashed.Spawned && r.crashed.Rotation == Rot4.East)
                && rows[0].crashed.OccupiedRect() == rows[0].h.rect);
    }
}

/// <summary>Issue #163 review: four floors. A 2x2 drop whose root is a landing but whose corner is a bare wall top, or the
/// wall under one, with a finished floor on the floor above that corner. The corner's column stops on that higher
/// floor, so checking only where each column stops misses the wall top. A drop onto that higher floor is legal.</summary>
public sealed class SkyLandingStackedWallTopScenario : SkyLandingCase
{
    // The room's west wall column x = 122: walls at (122, 80..90), wall tops at (122, 144..154) on floor 2.
    // Floor 3 (z 192..253) gets a finished floor at x 122..123, z 208..215, over the wall tops at z 144..151.
    private static readonly CellRect UpperFloor = CellRect.FromLimits(122, 208, 123, 215);
    // A finished floor on floor 2 beside the wall tops, so a floor-2 root is a landing.
    private static readonly CellRect Ledge = CellRect.FromLimits(120, 147, 121, 150);
    // Floor 2: root on the ledge, corner cells (122, 148..149) are bare wall tops.
    private static readonly IntVec3 OnTop = new IntVec3(121, 0, 148);
    // Ground: root beside the wall, corner cells (122, 82..83) are the wall under the wall tops.
    private static readonly IntVec3 UnderTop = new IntVec3(121, 0, 82);
    // Floor 3: on the finished floor over the wall tops. Legal; must land where aimed.
    private static readonly IntVec3 Above = new IntVec3(122, 0, 212);

    private readonly List<(string name, IntVec3 aim, int from, int to)> drops = new List<(string, IntVec3, int, int)>();
    private List<IntVec3> walls, tops;
    private Dictionary<IntVec3, int> wallHp;

    public override string Id => "aasb.sky-landing.stacked-wall-top";
    public override FixtureProvider Fixture => new FloorEdgesFixture(4);
    public override string Intent => "A multi-cell drop is checked cell by cell on its own floor: no corner on a wall top or under one, even when a higher floor covers it, while a floor above a wall top still takes drops";

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            RF.SetMode("AllFloors");
            SL.Build(c);
            var openAir = c.Def<TerrainDef>("AB_OpenAir");
            var concrete = c.Def<TerrainDef>("Concrete");
            var sync = AccessTools.Field(typeof(ABSkySync), "Suspended");
            object was = sync.GetValue(null);
            sync.SetValue(null, true);
            try
            {
                foreach (var cell in SL.Bands(Map).RectOfBand(3))
                {
                    FloorEdgesFixture.Clear(Map, cell);
                    Map.terrainGrid.SetTerrain(cell, openAir);
                    Map.roofGrid.SetRoof(cell, null);
                }
                foreach (var cell in UpperFloor.Cells.Concat(Ledge.Cells))
                {
                    Map.terrainGrid.SetTerrain(cell, concrete);
                    Map.fogGrid.Unfog(cell);
                }
            }
            finally
            {
                sync.SetValue(null, was);
            }
            Map.roofCollapseBuffer.Clear();
            Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
            Colonist(SL.ColonistAt);

            var bands = SL.Bands(Map);
            var size = ThingDefOf.ShipChunkIncoming.size;
            walls = Enumerable.Range(80, 11).Select(z => new IntVec3(122, 0, z)).ToList();
            tops = Enumerable.Range(144, 11).Select(z => new IntVec3(122, 0, z)).ToList();
            wallHp = walls.ToDictionary(w => w, w => w.GetEdifice(Map)?.HitPoints ?? -1);
            object Probe(IntVec3 root) => new
            {
                root = root.ToString(), rect = GenAdj.OccupiedRect(root, Rot4.North, size).ToString(),
                landing = ABSkyLanding.IsLanding(Map, bands, root), cannotFall = ABSkyLanding.CannotFallTo(Map, bands, root),
                cells = GenAdj.OccupiedRect(root, Rot4.North, size).Cells.Select(x => x + " " + x.GetTerrain(Map)?.defName + " "
                    + (x.GetEdifice(Map)?.def.defName ?? "-") + " stops=" + ABSkyLanding.Resolve(Map, bands, x) + " "
                    + ABSkyLanding.Resolve(Map, bands, x).GetTerrain(Map)?.defName + " wallTopOnPath=" + SL.WallTopOnPath(Map, x)).ToArray(),
            };
            var probes = new { onTop = Probe(OnTop), underTop = Probe(UnderTop), above = Probe(Above) };
            c.Event("stacked-probes", probes);
            bool CornerSlips(IntVec3 root) => GenAdj.OccupiedRect(root, Rot4.North, size).Cells.Any(x => SL.WallTopOnPath(Map, x))
                && GenAdj.OccupiedRect(root, Rot4.North, size).Cells.All(x => ABSkyLanding.Resolve(Map, bands, x).GetTerrain(Map) != ABDefOf.AB_WallTop);
            c.Check("fixture: four floors; the wall tops and walls stand; both roots are landings whose corner is on or under a wall top, "
                + "yet every corner's column stops on the finished floor above, not on the wall top",
                bands.bandCount == 4 && walls.All(w => w.GetEdifice(Map)?.def.defName == "Wall") && tops.All(t => t.GetTerrain(Map) == ABDefOf.AB_WallTop)
                && ABSkyLanding.IsLanding(Map, bands, OnTop) && ABSkyLanding.IsLanding(Map, bands, UnderTop)
                && !ABSkyLanding.CannotFallTo(Map, bands, OnTop) && !ABSkyLanding.CannotFallTo(Map, bands, UnderTop)
                && CornerSlips(OnTop) && CornerSlips(UnderTop), probes);
            c.Check("fixture: the floor-3 aim is a footprint of landings over the wall tops",
                GenAdj.OccupiedRect(Above, Rot4.North, size).Cells.All(x => ABSkyLanding.IsLanding(Map, bands, x) && !SL.WallTopOnPath(Map, x))
                && (Above - new IntVec3(0, 0, SL.Slot)).GetTerrain(Map) == ABDefOf.AB_WallTop, probes.above);

            foreach (var d in new[] { ("chunk with a corner on a wall top under a higher floor", OnTop),
                         ("chunk with a corner on the wall under a wall top under a higher floor", UnderTop),
                         ("control: chunk on the finished floor above the wall tops", Above) })
            {
                int from = Rec.Spawns.Count;
                SkyfallerMaker.SpawnSkyfaller(ThingDefOf.ShipChunkIncoming, ThingDefOf.ShipChunk, d.Item2, Map);
                drops.Add((d.Item1, d.Item2, from, Rec.Spawns.Count));
            }
            c.Event("stacked-drops", drops.Select(d => new { d.name, aim = d.aim.ToString(), spawned = Spawned(d.from) }).ToArray());
        });
        View(new IntVec3(122, 0, 150), 40f);
        UntilLanded("the chunks land", 3000);
        Hold(60);
        Shot("stacked-landed");
    }

    protected override void Verify(Context c)
    {
        var bands = SL.Bands(Map);
        var rows = drops.Select(d =>
        {
            var hits = ImpactsOf(d.from, d.to);
            var h = hits.FirstOrDefault();
            bool legal = hits.Count == 1 && h != null && !h.OnWallTop
                && h.rect.Cells.All(x => x.InBounds(Map) && !bands.InGutter(x) && bands.BandOf(x) == bands.BandOf(h.cell));
            return new { d.name, aim = d.aim.ToString(), legal, cell = h != null ? h.cell.ToString() : "none", hit = h?.ToString() ?? "no impact" };
        }).ToList();
        c.Event("stacked-results", rows);
        c.Check("chunks aimed with a corner on or under a wall top hit footprints with no cell on or under a wall top, on one floor",
            rows.Count == 3 && rows.Take(2).All(r => r.legal && r.cell != r.aim), rows);
        c.Check("control: the chunk aimed at the finished floor above the wall tops lands where aimed",
            rows.Count == 3 && rows[2].legal && rows[2].cell == Above.ToString(), rows.LastOrDefault());
        c.Check("the wall column under the wall tops still stands, and its wall tops are intact",
            walls.All(w => w.GetEdifice(Map)?.def.defName == "Wall") && tops.All(t => t.GetTerrain(Map) == ABDefOf.AB_WallTop),
            walls.Select(w => w + " " + (w.GetEdifice(Map)?.def.defName ?? "gone") + " hp " + (w.GetEdifice(Map)?.HitPoints ?? -1) + "/" + wallHp[w]).ToArray());
        c.Event("stacked-wall-hp", walls.Select(w => new { cell = w.ToString(), before = wallHp[w], after = w.GetEdifice(Map)?.HitPoints ?? -1 }).ToArray());
        var allHits = Rec.Impacts.Where(h => h.OnWallTop).Select(h => h.ToString()).ToArray();
        c.Check("no skyfaller in this case hit on or under a wall top", allHits.Length == 0, allHits);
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
        // Judged when each one spawned: a meteorite's rocks later give the sky cell above them a wall top.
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
    private int podFrom, podTo;
    // The room's west wall at (122, 85), under its bare wall top at (122, 149). A 2x2 meteorite rooted at (121, 84)
    // covers (122, 84..85). Ground (90, 112) is open ground away from the colonist; (45, 159) is the plateau, whose column lands on (45, 95).
    private static readonly IntVec3 WallBelow = new IntVec3(122, 0, 85), WallCorner = new IntVec3(121, 0, 84);
    private static readonly IntVec3 Ground = new IntVec3(90, 0, 112), Plateau = new IntVec3(45, 0, 159);
    private readonly List<(string name, IntVec3 aim, int from, int to)> meteors = new List<(string, IntVec3, int, int)>();
    private Dictionary<IntVec3, int> wallHp;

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
            c.Check("pod roof rules still refuse the ground directly below a finished plateau",
                !DropCellFinder.CanPhysicallyDropInto(new IntVec3(45, 0, 95), Map, true)
                && DropCellFinder.CanPhysicallyDropInto(new IntVec3(100, 0, 95), Map, true));

            // A finished floor blocks pods. Ground-only mode uses a clear column beside it.
            int from = Rec.Spawns.Count;
            DropPodUtility.MakeDropPodAt(new IntVec3(24, 0, 159), Map, SL.Pod(c, 5));
            var s = Rec.Spawns.Skip(from).First();
            c.Event("backstop", new { cell = s.cell.ToString(), where = SL.Where(Map, s.cell) });
            c.Check("ground floor only: a pod aimed at the plateau takes a clear route to nearby ground",
                SL.Where(Map, s.cell) == "ground" && Math.Max(Math.Abs(s.cell.x - 24), Math.Abs(s.cell.z - 95)) <= 16,
                s.cell.ToString());
            s.thing.Destroy();

            var shuttle = RoyalTitlePermitWorker_CallShuttle.ShuttleCanLandHere(new IntVec3(45, 0, 159), Map);
            c.Event("shuttle-plateau", new { shuttle.Accepted, shuttle.Reason });
            c.Check("ground floor only: the shuttle targeter refuses the plateau",
                !shuttle.Accepted && (shuttle.Reason ?? "").Contains("AB_ShuttleNoLanding".Translate()), shuttle.Reason);

            // A real transport pod aimed at the plateau lands on the ground.
            podFrom = Rec.Spawns.Count;
            TransportersArrivalActionUtility.DropTravellingDropPods(new List<ActiveTransporterInfo> { SL.Pod(c) }, new IntVec3(24, 0, 159), Map);
            podTo = Rec.Spawns.Count;
        });
        View(new IntVec3(55, 0, 95), 34f);
        Do(() => StartVideo("ground-only-pod", 2, ("below the aimed cell", new IntVec3(45, 0, 95))));
        UntilLanded("the pod lands");
        Hold(60);
        Do(StopVideo);
        Do(() =>
        {
            // Forced meteorites, past every finder. The walls under bare wall tops are not landings in this mode either.
            var bands = SL.Bands(Map);
            var wallCells = SL.RoomWalls.Cells.Where(x => !SL.Room.Contains(x) && x != SL.Door).ToList();
            c.Check("ground floor only: the walls under bare wall tops are not landings, open ground and the ground under the plateau are",
                wallCells.All(x => !ABSkyLanding.IsLanding(Map, bands, x) && SL.WallTopOnPath(Map, x))
                && ABSkyLanding.IsLanding(Map, bands, Ground) && ABSkyLanding.IsLanding(Map, bands, new IntVec3(45, 0, 95)),
                wallCells.Where(x => ABSkyLanding.IsLanding(Map, bands, x)).Select(x => x.ToString()).ToArray());
            wallHp = wallCells.ToDictionary(w => w, w => w.GetEdifice(Map)?.HitPoints ?? -1);
            foreach (var m in new[] { ("meteorite at the wall under the west wall top", WallBelow),
                         ("2x2 meteorite with two cells on the west wall", WallCorner),
                         ("control: meteorite at open ground", Ground), ("control: meteorite at the plateau", Plateau) })
            {
                int from = Rec.Spawns.Count;
                SkyfallerMaker.SpawnSkyfaller(c.Def<ThingDef>("MeteoriteIncoming"), ThingMaker.MakeThing(c.Def<ThingDef>("ChunkGranite")), m.Item2, Map);
                meteors.Add((m.Item1, m.Item2, from, Rec.Spawns.Count));
            }
            c.Event("ground-only-meteorites", meteors.Select(m => new { m.name, aim = m.aim.ToString(), spawned = Spawned(m.from) }).ToArray());
        });
        View(new IntVec3(110, 0, 88), 34f);
        UntilLanded("the meteorites land", 3000);
        Hold(60);
        Shot("ground-only-meteorites");
        Do(() => RF.SetMode("AllFloors"));
    }

    protected override void Verify(Context c)
    {
        var pod = Rec.Spawns.Skip(podFrom).Take(podTo - podFrom).ToList();
        c.Check("ground floor only: a transport pod aimed at the plateau lands on exposed ground",
            pod.Count == 1 && SL.Where(Map, pod[0].cell) == "ground", pod.Select(s => s.cell.ToString()).ToArray());

        var bands = SL.Bands(Map);
        var rows = meteors.Select(m =>
        {
            var hits = ImpactsOf(m.from, m.to);
            var h = hits.FirstOrDefault();
            return new { m.name, aim = m.aim.ToString(), n = hits.Count, h, hit = h?.ToString() ?? "no impact" };
        }).ToList();
        c.Event("ground-only-meteorite-results", rows.Select(r => new { r.name, r.aim, r.n, r.hit }).ToArray());
        bool Ground1(SL.Recorder.Hit h) => h != null && !h.OnWallTop && h.rectEdifices.Length == 0
            && h.rect.Cells.All(x => x.InBounds(Map) && !bands.InGutter(x) && bands.BandOf(x) == bands.surfaceBand && !wallHp.ContainsKey(x));
        c.Check("ground floor only: meteorites forced at the wall, or with part of their footprint on it, hit ground-floor footprints "
            + "clear of the walls and of every cell under a wall top, near the aim",
            rows.Count == 4 && rows.Take(2).All(r => r.n == 1 && Ground1(r.h) && SL2.ColumnDistance(r.h.cell, WallBelow) <= 16),
            rows.Take(2).Select(r => r.hit).ToArray());
        c.Check("ground floor only controls: a meteorite at open ground lands where aimed; one at the plateau lands on the ground below it",
            rows.Count == 4 && rows[2].n == 1 && rows[2].h?.cell == Ground && rows[3].n == 1 && rows[3].h?.cell == new IntVec3(45, 0, 95),
            rows.Skip(2).Select(r => r.hit).ToArray());
        // A meteorite's vanilla blast (Bomb, radius 4) may hit walls near where it is moved to. Walls beyond every
        // blast must be untouched; walls inside one are reported.
        var impacts = rows.Where(r => r.h != null).Select(r => r.h.cell).ToList();
        float radius = c.Def<ThingDef>("MeteoriteIncoming").skyfaller.explosionRadius + 1.5f;
        var damaged = wallHp.Where(kv => kv.Key.GetEdifice(Map)?.def.defName != "Wall" || kv.Key.GetEdifice(Map).HitPoints != kv.Value)
            .Select(kv => new { cell = kv.Key.ToString(), now = kv.Key.GetEdifice(Map)?.HitPoints ?? -1, before = kv.Value,
                inBlast = impacts.Any(i => i.DistanceTo(kv.Key) <= radius) }).ToList();
        c.Event("ground-only-wall-hp", new { damaged });
        c.Check("ground floor only: no wall stood in any meteorite's footprint when it hit, and every wall beyond the meteorites' blasts keeps full hit points",
            rows.All(r => r.h == null || r.h.rectEdifices.Length == 0) && damaged.All(d => d.inBlast), damaged);
        var b2 = SL.Bands(Map);
        var modeNow = new
        {
            plateau = ABSkyLanding.IsLanding(Map, b2, new IntVec3(45, 0, 159)), underPlateau = ABSkyLanding.IsLanding(Map, b2, new IntVec3(45, 0, 95)),
            wall = ABSkyLanding.IsLanding(Map, b2, new IntVec3(122, 0, 89)), wallTop = ABSkyLanding.IsLanding(Map, b2, new IntVec3(122, 0, 153)),
            ground = ABSkyLanding.IsLanding(Map, b2, new IntVec3(100, 0, 96)), anyFloor = ABSkyLanding.SkyFloorsLand(Map),
            wallEdifice = new IntVec3(122, 0, 89).GetEdifice(Map)?.def.defName, wallTopTerrain = new IntVec3(122, 0, 153).GetTerrain(Map)?.defName,
        };
        c.Check("back in All floors mode the plateau is a landing again, the ground under it is not, and an intact wall and its top are not",
            modeNow.anyFloor && modeNow.plateau && !modeNow.underPlateau && modeNow.ground
            && (modeNow.wallEdifice != "Wall" || !modeNow.wall) && !modeNow.wallTop, modeNow);
    }
}

public sealed class RandomDropSpotValidityScenario : SkyLandingCase
{
    public override string Id => "aasb.sky-landing.random-drop-validity";
    public override string Intent => "Random drops prefer the only legal unroofed cell, then relax only the roof check";

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            SL.Build(c);
            RF.SetMode("GroundFloorOnly");
            var ground = SL.Bands(Map).RectOfBand(1);
            var open = new IntVec3(100, 0, 95);
            var roofed = new IntVec3(102, 0, 95);
            var water = new IntVec3(104, 0, 95);
            var fogged = new IntVec3(106, 0, 95);
            Map.fogGrid.Refog(ground);
            Map.fogGrid.Unfog(open);
            Map.fogGrid.Unfog(roofed);
            Map.fogGrid.Unfog(water);
            Map.terrainGrid.SetTerrain(water, c.Def<TerrainDef>("WaterShallow"));
            Map.roofGrid.SetRoof(roofed, RoofDefOf.RoofConstructed);
            c.Check("only one legal open candidate and a legal roofed fallback",
                open.Standable(Map) && !open.Roofed(Map) && !open.Fogged(Map)
                && roofed.Standable(Map) && roofed.Roofed(Map) && !roofed.Fogged(Map)
                && water.GetTerrain(Map).IsWater && !water.Fogged(Map) && !water.Roofed(Map)
                && fogged.Standable(Map) && fogged.Fogged(Map) && !fogged.Roofed(Map));

            var preferred = Enumerable.Range(0, 8).Select(_ => DropCellFinder.RandomDropSpot(Map)).ToArray();
            c.Check("an open cell wins even when the random sample misses it",
                preferred.All(cell => cell == open), preferred.Select(cell => cell.ToString()).ToArray());
            Map.fogGrid.Refog(CellRect.SingleCell(open));
            var fallback = Enumerable.Range(0, 8).Select(_ => DropCellFinder.RandomDropSpot(Map)).ToArray();
            c.Check("the roof fallback excludes water and fog",
                fallback.All(cell => cell == roofed), fallback.Select(cell => cell.ToString()).ToArray());
            Map.fogGrid.Refog(CellRect.SingleCell(roofed));
            c.Check("allowing non-standable terrain still excludes water and fog",
                !DropCellFinder.RandomDropSpot(Map, standableOnly: false).IsValid);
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

public sealed class SkyLandingRaidCentreScenario : SkyLandingCase
{
    public static readonly IntVec3[] Colony = { new IntVec3(145, 0, 30), new IntVec3(155, 0, 34) };
    public static readonly IntVec3 BasementLadder = new IntVec3(142, 0, 22); // up to (142, 86)
    private readonly List<Pawn> colonists = new List<Pawn>();
    private readonly List<Pawn> raiders = new List<Pawn>();
    private readonly List<Pawn> aimed = new List<Pawn>();
    private readonly List<Pawn> fogDrop = new List<Pawn>();
    private IncidentParms centreParms, aimedParms;
    private IntVec3[] centreColonyPositions;
    private int centreFrom, aimedFrom, fogFrom;
    private bool centreLordAndReach, aimedLord, centreLetter, aimedLetter;
    private readonly SL2.LogWatch watch = new SL2.LogWatch();
    private readonly HashSet<int> refogged = new HashSet<int>();

    public override string Id => "aasb.sky-landing.raid-centre";
    public override string Intent => "A centre-drop raid on a basement colony drops on the ground above it; hostile drops may still land on an unreachable plateau";

    private bool Fire(string defName, IncidentParms parms)
    {
        parms.target = Map;
        parms.forced = true;
        // A generated hidden faction counts as defeated once its last pawn has left; the test retires each raid.
        parms.faction.defeated = false;
        bool ok = DefDatabase<IncidentDef>.GetNamed(defName).Worker.TryExecute(parms);
        Ctx.Event("incident", new { defName, ok, mode = parms.raidArrivalMode?.defName, spawnCenter = parms.spawnCenter.ToString(),
            where = parms.spawnCenter.IsValid ? SL.Where(Map, parms.spawnCenter) : "invalid" });
        return ok;
    }

    /// <summary>Retire raiders after clearing every pawn's busy stance: a stance can hold a retired pawn's verb, which the
    /// runner's reload then cannot resolve.</summary>
    private void Retire(List<Pawn> pawns)
    {
        foreach (var p in Map.mapPawns.AllPawnsSpawned.Concat(pawns).Distinct().ToList())
            p.stances?.CancelBusyStanceHard();
        Dismiss(pawns);
    }

    private int NearestColony(IntVec3 c) => colonists.Min(p => SL2.ColumnDistance(p.Position, c));

    private List<Pawn> NewHostiles(HashSet<Pawn> before) =>
        Map.mapPawns.AllPawnsSpawned.Where(p => p.Faction == Hostile() && !before.Contains(p)).ToList();

    private bool LetterTargetsPods(int from)
    {
        var letters = Find.LetterStack.LettersListForReading;
        var targets = letters.SelectMany(l => l.lookTargets?.targets ?? new List<GlobalTargetInfo>()).ToList();
        Ctx.Event("letters", letters.Select(l => new
        {
            label = l.Label.ToString(),
            targets = l.lookTargets?.targets.Select(t => t.Cell + " " + (t.Cell.IsValid ? SL.Where(Map, t.Cell) : "invalid")).ToArray(),
        }).ToArray());
        var pods = new HashSet<IntVec3>(Rec.Spawns.Skip(from).Select(s => s.cell));
        return targets.Count > 0 && targets.All(t => t.Map == Map && pods.Contains(t.Cell));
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
            Rand.PushState(1210);
            try
            {
                for (int i = 0; i < 8; i++)
                    if (DropCellFinder.TryFindRaidDropCenterClose(out IntVec3 spot, Map, maxRadius: 10))
                        outside.Add(spot.ToString());
            }
            finally
            {
                Rand.PopState();
            }
            c.Check("a diagonal corner outside radius 10 is rejected", outside.Count == 0,
                new { anchor = ground.ToString(), corner = corner.ToString(), found = outside });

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
            c.Event("colony", new { colonists = colonists.Select(p => p.Position + " " + SL.Where(Map, p.Position)).ToArray(),
                groundAbove = ABSkyLanding.Resolve(Map, SL.Bands(Map), Colony[0]).ToString(),
                reachGround = colonists[0].CanReach(new IntVec3(145, 0, 94), PathEndMode.OnCell, Danger.Deadly) });

            // The finder itself: vanilla gives up on a basement colony; the retry drops above it.
            var ours = new[] { "Patch_DropCellFinder_ABRaidDropCenterClose" };
            var vanilla = SL2.Without(ours, () =>
            {
                int found = 0;
                var sw = Stopwatch.StartNew();
                for (int i = 0; i < 20; i++)
                    if (DropCellFinder.TryFindRaidDropCenterClose(out IntVec3 _, Map))
                        found++;
                return new { tries = 20, found, ms = sw.Elapsed.TotalMilliseconds / 20 };
            });
            c.Event("raid-centre-vanilla", vanilla);
            c.Check("control: without the retry, vanilla finds no drop centre for a basement colony", vanilla.found == 0, vanilla);

            var t = new SL.Places();
            int found2 = 0, unreachable = 0, far = 0;
            var dist = new List<int>();
            double total = 0, max = 0;
            for (int i = 0; i < 300; i++)
            {
                var sw = Stopwatch.StartNew();
                bool ok = DropCellFinder.TryFindRaidDropCenterClose(out IntVec3 spot, Map);
                double ms = sw.Elapsed.TotalMilliseconds;
                total += ms;
                max = Math.Max(max, ms);
                if (!ok)
                    continue;
                found2++;
                t.Add(Map, spot);
                int d = NearestColony(spot);
                dist.Add(d);
                if (d > 30)
                    far++;
                if (!Map.reachability.CanReachColony(spot))
                    unreachable++;
            }
            dist.Sort();
            var report = new { tries = 300, found = found2, unreachable, far, median = dist.Count > 0 ? dist[dist.Count / 2] : -1,
                max = dist.Count > 0 ? dist[dist.Count - 1] : -1, msAvg = total / 300, msMax = max, t = t.Report() };
            c.Event("raid-centre", report);
            c.Check("a basement colony: every drop centre is a ground-floor landing above the colony, reachable, within 30 columns",
                found2 == 300 && t.Bad == 0 && t.By.Keys.All(k => k == "ground") && unreachable == 0 && far == 0, report);

            // Mech clusters' close-to-colony search (no close walk, radius 40): also finds a centre, no reach checks.
            int mechFound = 0;
            var mt = new SL.Places();
            for (int i = 0; i < 100; i++)
                if (DropCellFinder.TryFindRaidDropCenterClose(out IntVec3 s, Map, true, true, false, 40))
                {
                    mechFound++;
                    mt.Add(Map, s);
                }
            c.Event("raid-centre-mech", new { found = mechFound, t = mt.Report() });
            c.Check("the mech cluster form (no close walk) also finds landings above the colony", mechFound == 100 && mt.Bad == 0, mt.Report());

            // A real centre-drop raid.
            watch.Start();
            ClearLetters();
            var before = new HashSet<Pawn>(Map.mapPawns.AllPawnsSpawned);
            centreFrom = Rec.Spawns.Count;
            centreParms = new IncidentParms
            {
                faction = Hostile(), points = 300f, raidArrivalMode = PawnsArrivalModeDefOf.CenterDrop,
                raidStrategy = RaidStrategyDefOf.ImmediateAttack,
            };
            centreColonyPositions = colonists.Select(p => p.Position).ToArray();
            c.Event("centre-raid-colony-at-launch", centreColonyPositions.Select(p => p.ToString()).ToArray());
            Fire("RaidEnemy", centreParms);
            c.Event("centre-raid-pods", Spawned(centreFrom));
            centreLetter = LetterTargetsPods(centreFrom);
        });
        View(new IntVec3(150, 0, 94), 30f);
        Do(() => StartVideo("raid-centre-ground", 2, ("over the colony", new IntVec3(150, 0, 94))));
        UntilLanded("the centre-drop raid's pods land", 3000);
        Until("the raiders leave their pods", () => !Map.listerThings.ThingsOfDef(ThingDefOf.ActiveDropPod).Any(t => t is ActiveTransporter a
            && a.Contents?.innerContainer.Any(x => x is Pawn) == true), 2000);
        Hold(120);
        Do(StopVideo);
        Shot("raid-centre-landed");
        View(new IntVec3(150, 0, 30), 30f);
        Shot("raid-centre-basement");
        Do(() =>
        {
            raiders.AddRange(Map.mapPawns.AllPawnsSpawned.Where(p => p.Faction == Hostile()));
            foreach (var p in raiders)
                Track(p);
        });
        Hold(600);
        Do(() =>
        {
            Ctx.Event("centre-raiders", raiders.Select(p => new { pos = p.Position.ToString(), where = SL.Where(Map, p.Position),
                lord = p.GetLord()?.LordJob?.GetType().Name, toil = p.GetLord()?.CurLordToil?.GetType().Name, job = p.CurJobDef?.defName,
                reach = p.Spawned && p.CanReach(colonists[0], PathEndMode.Touch, Danger.Deadly) }).ToArray());
            centreLordAndReach = raiders.Count > 0 && raiders.All(p => p.Spawned && p.GetLord() != null
                && p.CanReach(colonists[0], PathEndMode.Touch, Danger.Deadly));
            Retire(raiders);
            ClearLetters();

            // Decision 4 and the stale cell: a hostile drop aimed under the plateau lands on the unreachable plateau.
            // The raid's spawn centre stays at the aimed cell; the lord, letter and staging must still behave.
            var before = new HashSet<Pawn>(Map.mapPawns.AllPawnsSpawned);
            aimedFrom = Rec.Spawns.Count;
            aimedParms = new IncidentParms
            {
                faction = Hostile(), points = 200f, raidArrivalMode = DefDatabase<PawnsArrivalModeDef>.GetNamed("SpecificDropDebug"),
                raidStrategy = DefDatabase<RaidStrategyDef>.GetNamed("StageThenAttack"), spawnCenter = new IntVec3(45, 0, 95),
                dropInRadius = 10,
            };
            Fire("RaidEnemy", aimedParms);
            Ctx.Event("aimed-raid-pods", Spawned(aimedFrom));
            aimedLetter = LetterTargetsPods(aimedFrom);
        });
        View(new IntVec3(50, 0, 159), 30f);
        Do(() => StartVideo("raid-aimed-plateau", 2, ("aimed under here", new IntVec3(45, 0, 159))));
        UntilLanded("the aimed raid's pods land", 3000);
        Until("the aimed raiders leave their pods", () => !Map.listerThings.ThingsOfDef(ThingDefOf.ActiveDropPod).Any(t => t is ActiveTransporter a
            && a.Contents?.innerContainer.Any(x => x is Pawn) == true), 2000);
        Hold(90);
        Do(StopVideo);
        Do(() =>
        {
            aimed.AddRange(Map.mapPawns.AllPawnsSpawned.Where(p => p.Faction == Hostile()));
            foreach (var p in aimed)
                Track(p);
        });
        Hold(1500);
        Do(() =>
        {
            Ctx.Event("aimed-raiders", aimed.Select(p => new { pos = p.Position.ToString(), where = SL.Where(Map, p.Position),
                lord = p.GetLord()?.LordJob?.GetType().Name, toil = p.GetLord()?.CurLordToil?.GetType().Name, job = p.CurJobDef?.defName }).ToArray());
            aimedLord = aimed.Count > 0 && aimed.All(p => p.Spawned && p.GetLord() != null);
            Retire(aimed);
            ClearLetters();

            // The random-drop reach check's worst case, and a hostile random drop that has only unreachable landings:
            // fog the ground floor and basement, so the only unfogged landings are the plateau and the mountaintop.
            var bands = SL.Bands(Map);
            foreach (var cell in Map.AllCells)
                if (bands.BandOf(cell) <= 1 && !cell.Fogged(Map))
                    refogged.Add(Map.cellIndices.CellToIndex(cell));
            Map.fogGrid.Refog(CellRect.FromLimits(0, 0, Map.Size.x - 1, 127));
            var rt = new SL.Places();
            double total = 0, max = 0;
            for (int i = 0; i < 200; i++)
            {
                var sw = Stopwatch.StartNew();
                rt.Add(Map, DropCellFinder.RandomDropSpot(Map));
                double ms = sw.Elapsed.TotalMilliseconds;
                total += ms;
                max = Math.Max(max, ms);
            }
            var sw2 = Stopwatch.StartNew();
            bool safe = DropCellFinder.FindSafeLandingSpot(out IntVec3 safeSpot, null, Map);
            double safeMs = sw2.Elapsed.TotalMilliseconds;
            var cost = new { randomDropSpot = new { n = 200, msAvg = total / 200, msMax = max }, findSafeLandingSpot = new { found = safe, ms = safeMs },
                t = rt.Report() };
            Ctx.Event("reach-worst-case", cost);
            int skyLandings = rt.Get("plateau") + rt.Get("mountaintop") + rt.Get("floored-rooftop") + rt.Get("rooftop")
                + rt.Get("roofed-wall-top");
            Ctx.Check("with no reachable landing, random drops still land on the unreachable sky landings (plateau, mountaintop, floored or built-on rooftop, rooftop over a roofed wall), never a bad cell or bare wall top",
                rt.Bad == 0 && rt.Invalid == 0 && skyLandings == rt.Total && rt.Get("plateau") > 0, rt.Report());
            Ctx.Check("reach-check worst case is bounded: RandomDropSpot under 20 ms, FindSafeLandingSpot under 2 s",
                max < 20 && safeMs < 2000, cost);

            var before = new HashSet<Pawn>(Map.mapPawns.AllPawnsSpawned);
            fogFrom = Rec.Spawns.Count;
            Fire("RaidEnemy", new IncidentParms
            {
                faction = Hostile(), points = 500f, raidArrivalMode = PawnsArrivalModeDefOf.RandomDrop,
                raidStrategy = RaidStrategyDefOf.ImmediateAttack, podOpenDelay = 30,
            });
            Ctx.Event("fog-raid-pods", Spawned(fogFrom));
        });
        UntilLanded("the random-drop raid's pods land", 3000);
        Until("the random-drop raiders leave their pods", () => !Map.listerThings.ThingsOfDef(ThingDefOf.ActiveDropPod).Any(t => t is ActiveTransporter a
            && a.Contents?.innerContainer.Any(x => x is Pawn) == true), 2000);
        Do(() =>
        {
            fogDrop.AddRange(Map.mapPawns.AllPawnsSpawned.Where(p => p.Faction == Hostile()));
            foreach (var p in fogDrop)
                Track(p);
            Ctx.Event("fog-raiders", fogDrop.Select(p => p.Position + " " + SL.Where(Map, p.Position)).ToArray());
            Retire(fogDrop);
            foreach (int i in refogged)
                Map.fogGrid.Unfog(Map.cellIndices.IndexToCell(i));
            watch.Stop();
            ClearLetters();
        });
    }

    protected override void Verify(Context c)
    {
        watch.Stop();
        var pods = Rec.Spawns.Skip(centreFrom).Take(aimedFrom - centreFrom).ToList();
        int DistanceAtLaunch(IntVec3 cell) => centreColonyPositions.Min(p => SL2.ColumnDistance(p, cell));
        var podCells = pods.Select(s => s.cell + " " + SL.Where(Map, s.cell) + " d" + DistanceAtLaunch(s.cell)).ToArray();
        int centreDistance = centreParms.spawnCenter.IsValid ? DistanceAtLaunch(centreParms.spawnCenter) : int.MaxValue;
        c.Check("the centre-drop raid stayed a centre drop, with its centre on the ground above the colony",
            centreParms.raidArrivalMode == PawnsArrivalModeDefOf.CenterDrop && centreParms.spawnCenter.IsValid
            && SL.Where(Map, centreParms.spawnCenter) == "ground" && centreDistance <= 30,
            new { mode = centreParms.raidArrivalMode?.defName, centre = centreParms.spawnCenter.ToString(), centreDistance });
        c.Check("its pods landed on the ground floor near the centre, not at a random cell",
            pods.Count > 0 && pods.All(s => SL.Where(Map, s.cell) == "ground" && SL2.ColumnDistance(s.cell, centreParms.spawnCenter) <= 20), podCells);
        c.Check("its raiders came out on the ground above the colony, under a raid lord, with a route down to the colonists",
            centreLordAndReach, raiders.Count);

        var aimedPods = Rec.Spawns.Skip(aimedFrom).Take(fogFrom - aimedFrom).ToList();
        c.Check("a hostile drop aimed under the unreachable plateau lands on the plateau (decision 4)",
            aimedPods.Count > 0 && aimedPods.All(s => SL.Where(Map, s.cell) == "plateau"),
            aimedPods.Select(s => s.cell + " " + SL.Where(Map, s.cell)).ToArray());
        c.Check("its raid kept the aimed cell as its spawn centre (the accepted stale cell) and the raiders got a lord",
            aimedParms.spawnCenter == new IntVec3(45, 0, 95) && aimedLord, new { centre = aimedParms.spawnCenter.ToString(), aimed.Count });

        c.Check("both raid letters point to the actual pods", centreLetter && aimedLetter,
            new { centreLetter, aimedLetter });

        var fogPods = Rec.Spawns.Skip(fogFrom).ToList();
        c.Check("a hostile random drop with only unreachable landings lands on them (sky floor landings)",
            fogPods.Count > 0 && fogPods.All(s => SL.BandOf(Map, s.cell) == 2 && SL.Landing(Map, s.cell)),
            fogPods.Select(s => s.cell + " " + SL.Where(Map, s.cell)).ToArray());
        // The spawn cell is only where the pod started falling; check where it hit and where its raider came out.
        var fogHits = ImpactsOf(fogFrom);
        var fogCells = new HashSet<IntVec3>(fogHits.Where(h => h != null).Select(h => h.cell));
        var fogEmerged = Rec.Emerged.Where(h => fogCells.Contains(h.origin) && fogDrop.Contains(h.thing as Pawn)).ToList();
        var fogDetail = new { hits = fogHits.Select(h => h?.ToString() ?? "no impact").ToArray(), emerged = fogEmerged.Select(h => h.ToString()).ToArray() };
        c.Event("fog-raid-impacts", fogDetail);
        c.Check("the random-drop pods hit standable sky floor cells, never a wall top, and each pod's raider came out on standable ground",
            fogHits.Count > 0 && fogHits.All(h => h != null && SL.BandOf(Map, h.cell) == 2 && !h.OnWallTop && h.standable)
            && fogCells.All(cell => fogEmerged.Any(h => h.origin == cell))
            && fogEmerged.All(h => !h.OnWallTop && h.terrain != "AB_OpenAir" && h.standable),
            fogDetail);
        var relevant = watch.Lines.Where(l => !l.Contains("[AASB test]")).ToList();
        c.Event("log-during-raids", relevant);
        c.Check("no error or warning was logged while the raids landed and their lords ran", relevant.Count == 0, relevant);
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
    private List<Thing> wideThings;
    private readonly Dictionary<string, List<string>> buildings = new Dictionary<string, List<string>>();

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
            Rand.PushState(seed + 1);
            var sk = MechClusterGenerator.GenerateClusterSketch(1500f, Map);
            IntVec3 pos = MechClusterUtility.FindClusterPosition(Map, sk, 100, 0.5f);
            Rand.PopState();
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
                Fire(new IncidentParms { points = 1500f });
                Rand.PopState();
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
            Fire(new IncidentParms { points = 1500f });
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
            RF.Spawn(c, "Wall", aim + lightOffset);
            RF.Spawn(c, "Wall", aim + pawnOffset);
            Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
            c.Check("the obstructed plateau footprint is a landing but its off-centre building and pawn are blocked",
                OneFloor(Map, ABSkyLanding.ClusterRect(blocked, aim))
                && obstructed.IsSpawningBlocked(Map, aim, Faction.OfMechanoids)
                && !(aim + pawnOffset).Standable(Map));
            int from = Rec.Spawns.Count;
            obstructedThings = MechClusterUtility.SpawnCluster(aim, Map, blocked);
            var cells = Rec.Spawns.Skip(from).Select(s => s.cell).ToArray();
            obstructionEscaped = cells.Length == 3 && cells[0] != aim
                && cells[1] == cells[0] + lightOffset && cells[2] == cells[0] + pawnOffset;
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
        c.Check("a real mech cluster incident lands whole on the plateau",
            plateau.Count == 1 && plateau.ContainsKey("plateau") && B("plateau incident").Count > 0 && B("plateau incident").All(w => w == "plateau"),
            new { plateau, b = B("plateau incident").Distinct().ToArray() });
        c.Check("a real mech cluster incident lands whole on the ground floor",
            ground.Count > 0 && ground.Keys.All(k => k == "ground") && B("ground incident").Count > 0 && B("ground incident").All(w => w == "ground"),
            new { ground, b = B("ground incident").Distinct().ToArray() });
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
    private static int resolvedColumns;
    private static readonly List<IntVec3> podResolves = new List<IntVec3>();
    private static readonly List<IntVec3> safetyCandidates = new List<IntVec3>();
    private Harmony probe;

    public override string Id => "aasb.sky-landing.safe-search";
    public override string Intent => "Vanilla's safety retries reuse one traversal and reject roofed, edge and incomplete landings";

    private static void RecordResolve() => resolvedColumns++;
    private static void RecordPodResolve(IntVec3 c) => podResolves.Add(c);
    private static void RecordSafetyCheck(IntVec3 cell) => safetyCandidates.Add(cell);

    private static void ResetProbe()
    {
        resolvedColumns = 0;
        podResolves.Clear();
        safetyCandidates.Clear();
    }

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            SL.Build(c);
            RF.SetMode("GroundFloorOnly");
            colonist = Colonist(SL.ColonistAt);
            var ground = SL.Bands(Map).RectOfBand(1);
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
            probe.Patch(AccessTools.Method(typeof(ABSkyLanding), nameof(ABSkyLanding.Resolve)),
                prefix: new HarmonyMethod(typeof(SkyLandingSafeSearchScenario), nameof(RecordResolve)));
            probe.Patch(AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABPodDescent"), "Resolve"),
                prefix: new HarmonyMethod(typeof(SkyLandingSafeSearchScenario), nameof(RecordPodResolve)));
            var vanillaSafety = AccessTools.Method(typeof(DropCellFinder), "IsSafeDropSpot");
            probe.Patch(vanillaSafety, prefix: new HarmonyMethod(typeof(SkyLandingSafeSearchScenario), nameof(RecordSafetyCheck)));
            bool FindSafe(out IntVec3 spot) => DropCellFinder.FindSafeLandingSpot(out spot, Faction.OfPlayer, Map,
                distToEdge: 10, size: new IntVec2(3, 3));

            ResetProbe();
            bool safe = FindSafe(out IntVec3 blocked);
            c.Check("roof-only search runs all 200 vanilla safety checks with one resolution per column",
                !safe && !blocked.IsValid && resolvedColumns == ground.Area && podResolves.Count <= ground.Area
                && podResolves.Count == podResolves.Distinct().Count()
                && safetyCandidates.All(podResolves.Contains) && safetyCandidates.Count == 200 && safetyCandidates.Distinct().Count() == 200
                && safetyCandidates.All(cell => roofs.Contains(cell) && cell.Roofed(Map)),
                new { resolvedColumns, podResolves = podResolves.Count, columns = ground.Area, safetyChecks = safetyCandidates.Count });
            var fallback = DropCellFinder.GetBestShuttleLandingSpot(Map, Faction.OfPlayer);
            c.Check("the actual shuttle caller falls back to a legal roofed random drop",
                roofs.Contains(fallback) && fallback.Roofed(Map), fallback.ToString());

            Map.fogGrid.Unfog(edge);
            Map.fogGrid.Unfog(interior);
            ResetProbe();
            safe = FindSafe(out blocked);
            c.Check("safe landing considers exposed cells first and rejects an edge and an incomplete footprint",
                !safe && !blocked.IsValid && resolvedColumns == ground.Area
                && safetyCandidates.Take(2).ToHashSet().SetEquals(new[] { edge, interior })
                && safetyCandidates.Skip(2).All(cell => roofs.Contains(cell)),
                new { resolvedColumns, first = safetyCandidates.Take(4).Select(cell => cell.ToString()).ToArray() });
            bool EdgeAccepted(int margin) => (bool)vanillaSafety.Invoke(null,
                new object[] { edge, Map, Faction.OfPlayer, null, margin, 35, 15, null });
            c.Check("the vanilla edge distance independently rejects the exposed edge center",
                EdgeAccepted(0) && !EdgeAccepted(10));

            foreach (IntVec3 cell in footprint)
                Map.fogGrid.Unfog(cell);
            ResetProbe();
            safe = FindSafe(out IntVec3 found);
            c.Check("a fresh request sees the newly exposed full footprint and retains the vanilla size test",
                safe && found == interior && resolvedColumns <= ground.Area && safetyCandidates.LastOrDefault() == interior,
                new { found = found.ToString(), resolvedColumns, safetyChecks = safetyCandidates.Count });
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

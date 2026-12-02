using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace AsAboveSoBelow
{
    /// <summary>
    /// EDGE CELLS FOR ARRIVALS (issue #44, second half): vanilla's edge-cell pickers pick on
    /// the offered floor edges (see ABFloorEdges for the words).
    ///
    /// Vanilla's pickers sample the edge of the whole stack: the basement's bottom row, the
    /// sky's top row and every floor's x sides, never a seam row. Every walk-in in the game
    /// (raids, visitors, traders, herds, wildlife, ~25 call sites) funnels through
    /// `CellFinder.TryFindRandomEdgeCellWith` by way of `RCellFinder.TryFindRandomPawnEntryCell`,
    /// so one helper covers them: a random offered edge cell across every offered floor,
    /// honouring the caller's road chance and validator. Vanilla's entry validator does the
    /// rest (open, standable, unroofed unless the tile allows a roofed walk-in, a route to the
    /// colony, an edge district), so a sealed or disconnected floor never hosts an arrival,
    /// and a rock-roofed basement edge hosts one only where someone dug an open mouth.
    ///
    /// The Rot4 overloads mean "that side of each offered floor", by our own side test
    /// (vanilla's `OnEdge(map, dir)` measures the stack and is the wrong way round for this).
    ///
    /// A few vanilla callers do their own edge geometry and are patched here too:
    /// `TryFindRandomEdgeCellNearWith` (gave up unless the circle met the stack's boundary),
    /// `TryFindEdgeCellFromPositionAvoidingColony` (walks to the stack's edge),
    /// `TryFindTravelDestFrom` (opposite side of the stack) and the walk-in arrival modes'
    /// facing (towards the stack's centre).
    /// </summary>
    public static class ABFloorEdgeCells
    {
        /// <summary>How many floors the mode offers.</summary>
        public static int OfferedFloorCount(ABBandMap bands)
        {
            return ABFloorEdges.Mode == ABEdgeMode.AllFloors ? bands.bandCount : 1;
        }

        /// <summary>The i-th offered floor (0-based, 0 &lt;= i &lt; OfferedFloorCount).</summary>
        public static int OfferedFloor(ABBandMap bands, int i)
        {
            return ABFloorEdges.Mode == ABEdgeMode.AllFloors ? i : bands.surfaceBand;
        }

        /// <summary>On the given side of its own floor's rect. Gutter cells are on no side.</summary>
        public static bool OnFloorSide(ABBandMap bands, Map map, IntVec3 c, Rot4 dir)
        {
            if (!ABFloorEdges.IsFloorEdge(bands, map, c))
            {
                return false;
            }
            CellRect r = bands.RectOfBand(bands.BandOf(c));
            switch (dir.AsInt)
            {
                case 0: return c.z == r.maxZ; // North
                case 1: return c.x == r.maxX; // East
                case 2: return c.z == r.minZ; // South
                default: return c.x == r.minX; // West
            }
        }

        /// <summary>A random cell on one side of the rect.</summary>
        private static IntVec3 RandomOnSide(CellRect r, Rot4 side)
        {
            switch (side.AsInt)
            {
                case 0: return new IntVec3(Rand.RangeInclusive(r.minX, r.maxX), 0, r.maxZ);
                case 1: return new IntVec3(r.maxX, 0, Rand.RangeInclusive(r.minZ, r.maxZ));
                case 2: return new IntVec3(Rand.RangeInclusive(r.minX, r.maxX), 0, r.minZ);
                default: return new IntVec3(r.minX, 0, Rand.RangeInclusive(r.minZ, r.maxZ));
            }
        }

        /// <summary>A random offered edge cell: a random offered floor, then a random side
        /// (or the given one), then a random cell along it. Floors are the same size, so
        /// this is the same spread vanilla gives one map.</summary>
        public static IntVec3 RandomOfferedEdgeCell(ABBandMap bands, Rot4? dir)
        {
            int floor = OfferedFloor(bands, Rand.Range(0, OfferedFloorCount(bands)));
            Rot4 side = dir ?? new Rot4(Rand.RangeInclusive(0, 3));
            return RandomOnSide(bands.RectOfBand(floor), side);
        }

        /// <summary>Every offered edge cell (on the given side of each offered floor, or the
        /// whole perimeter), each once.</summary>
        private static void AddOfferedEdgeCells(ABBandMap bands, Rot4? dir, List<IntVec3> into)
        {
            int n = OfferedFloorCount(bands);
            for (int i = 0; i < n; i++)
            {
                CellRect r = bands.RectOfBand(OfferedFloor(bands, i));
                if (dir.HasValue)
                {
                    Rot4 d = dir.Value;
                    if (d == Rot4.North || d == Rot4.South)
                    {
                        int z = d == Rot4.North ? r.maxZ : r.minZ;
                        for (int x = r.minX; x <= r.maxX; x++)
                        {
                            into.Add(new IntVec3(x, 0, z));
                        }
                    }
                    else
                    {
                        int x = d == Rot4.East ? r.maxX : r.minX;
                        for (int z = r.minZ; z <= r.maxZ; z++)
                        {
                            into.Add(new IntVec3(x, 0, z));
                        }
                    }
                    continue;
                }
                for (int x = r.minX; x <= r.maxX; x++)
                {
                    into.Add(new IntVec3(x, 0, r.minZ));
                    if (r.maxZ != r.minZ)
                    {
                        into.Add(new IntVec3(x, 0, r.maxZ));
                    }
                }
                for (int z = r.minZ + 1; z < r.maxZ; z++)
                {
                    into.Add(new IntVec3(r.minX, 0, z));
                    if (r.maxX != r.minX)
                    {
                        into.Add(new IntVec3(r.maxX, 0, z));
                    }
                }
            }
        }

        /// <summary>
        /// THE edge-cell finder on a banded map, with vanilla's shape: a road edge tile with
        /// probability <paramref name="roadChance"/> (vanilla's `roadEdgeTiles`, kept to the
        /// offered edges and the side), then random tries, then a shuffled sweep of every
        /// offered edge cell so a validator that rejects almost everything still gets an
        /// answer. A null <paramref name="dir"/> means any side.
        /// </summary>
        public static bool TryRandomOfferedEdgeCell(Map map, ABBandMap bands, Rot4? dir, float roadChance,
            Predicate<IntVec3> validator, out IntVec3 result)
        {
            if (roadChance > 0f && Rand.Value < roadChance && TryRoadEdgeTile(map, bands, dir, validator, out result))
            {
                return true;
            }
            int attempts = Math.Min(100 * OfferedFloorCount(bands), 300);
            for (int i = 0; i < attempts; i++)
            {
                result = RandomOfferedEdgeCell(bands, dir);
                if (validator == null || validator(result))
                {
                    return true;
                }
            }
            List<IntVec3> cells = SimplePool<List<IntVec3>>.Get();
            try
            {
                cells.Clear();
                AddOfferedEdgeCells(bands, dir, cells);
                cells.Shuffle();
                for (int i = 0; i < cells.Count; i++)
                {
                    try
                    {
                        if (validator == null || validator(cells[i]))
                        {
                            result = cells[i];
                            return true;
                        }
                    }
                    catch (Exception e)
                    {
                        // Vanilla's sweep does the same: one bad cell does not end the search.
                        Log.Error("TryFindRandomEdgeCellWith exception validating " + cells[i] + ": " + e);
                    }
                }
            }
            finally
            {
                cells.Clear();
                SimplePool<List<IntVec3>>.Return(cells);
            }
            result = IntVec3.Invalid;
            return false;
        }

        private static bool TryRoadEdgeTile(Map map, ABBandMap bands, Rot4? dir, Predicate<IntVec3> validator,
            out IntVec3 result)
        {
            result = IntVec3.Invalid;
            List<IntVec3> roads = map.roadInfo?.roadEdgeTiles;
            if (roads == null || roads.Count == 0)
            {
                return false;
            }
            List<IntVec3> ok = SimplePool<List<IntVec3>>.Get();
            try
            {
                ok.Clear();
                for (int i = 0; i < roads.Count; i++)
                {
                    IntVec3 c = roads[i];
                    if (ABFloorEdges.IsOfferedEdge(bands, map, c)
                        && (!dir.HasValue || OnFloorSide(bands, map, c, dir.Value))
                        && (validator == null || validator(c)))
                    {
                        ok.Add(c);
                    }
                }
                return ok.TryRandomElement(out result);
            }
            finally
            {
                ok.Clear();
                SimplePool<List<IntVec3>>.Return(ok);
            }
        }

        // ---- the edge cell nearest a point (raids aimed at a target) --------------

        /// <summary>The cell clamped into its own floor's rect (a gutter cell moves onto its
        /// floor's last row).</summary>
        internal static IntVec3 OntoFloor(ABBandMap bands, IntVec3 c, out int band, out CellRect floor)
        {
            band = bands.BandOf(c);
            floor = bands.RectOfBand(band);
            return new IntVec3(Mathf.Clamp(c.x, floor.minX, floor.maxX), 0, Mathf.Clamp(c.z, floor.minZ, floor.maxZ));
        }

        /// <summary>
        /// Banded `TryFindEdgeCellFromPositionAvoidingColony`. Vanilla picks the direction
        /// from <paramref name="position"/> that best avoids the colonists and colony
        /// buildings, walks that way to the edge of the stack, and takes the edge cell nearest
        /// the hit that passes the predicate. Here the colony is folded onto the position's
        /// floor, the walk stops at that floor's edge, and the candidates are every offered
        /// edge cell: the position's own floor first, then floors further and further away,
        /// each nearest the hit (measured on the position's floor).
        /// </summary>
        internal static bool TryFindEdgeCellFromPositionAvoidingColony(Map map, ABBandMap bands, IntVec3 position,
            Predicate<IntVec3> predicate, out IntVec3 result)
        {
            result = IntVec3.Invalid;
            IntVec3 start = OntoFloor(bands, position, out int band, out CellRect floor);
            List<IntVec3> spots = SimplePool<List<IntVec3>>.Get();
            List<IntVec3> cells = SimplePool<List<IntVec3>>.Get();
            List<long> order = SimplePool<List<long>>.Get();
            try
            {
                spots.Clear();
                List<Pawn> people = map.mapPawns.FreeColonistsAndPrisonersSpawned;
                for (int i = 0; i < people.Count; i++)
                {
                    spots.Add(bands.Translate(people[i].Position, band));
                }
                List<Building> buildings = map.listerBuildings.allBuildingsColonist;
                for (int i = 0; i < buildings.Count; i++)
                {
                    spots.Add(bands.Translate(buildings[i].Position, band));
                }
                RCellFinder.FindBestAngleAvoidingSpots(start, spots, out float bestAngle, out _);
                Vector3 step = IntVec3.North.ToVector3().RotatedBy(bestAngle).normalized;
                Vector3 at = start.ToVector3();
                IntVec3 hit = start;
                while (!floor.IsOnEdge(hit))
                {
                    at += step;
                    hit = at.ToIntVec3();
                    if (!floor.Contains(hit))
                    {
                        Log.Error("Failed to find map edge cell from position " + position);
                        return false;
                    }
                }
                cells.Clear();
                AddOfferedEdgeCells(bands, null, cells);
                // Own floor first, then floors further away; within a floor, nearest the hit.
                // Packed as key << 20 | index so a plain sort of longs orders them (no comparer).
                int slot = bands.Slot;
                order.Clear();
                for (int i = 0; i < cells.Count && i < (1 << 20); i++)
                {
                    IntVec3 c = cells[i];
                    int b = c.z / slot;
                    long far = b == band ? 0 : 1 + Math.Abs(b - band);
                    long key = far * 10000000L + (bands.Translate(c, band) - hit).LengthHorizontalSquared;
                    order.Add((key << 20) | (long)i);
                }
                order.Sort();
                for (int k = 0; k < order.Count; k++)
                {
                    IntVec3 c = cells[(int)(order[k] & ((1 << 20) - 1))];
                    if (predicate(c))
                    {
                        result = c;
                        return true;
                    }
                }
                return false;
            }
            finally
            {
                spots.Clear();
                cells.Clear();
                order.Clear();
                SimplePool<List<IntVec3>>.Return(spots);
                SimplePool<List<IntVec3>>.Return(cells);
                SimplePool<List<long>>.Return(order);
            }
        }

        // ---- an edge cell near a point (leaving near a duty target) ----------------

        /// <summary>
        /// Banded `CellFinder.TryFindRandomEdgeCellNearWith`: a random offered edge cell within
        /// <paramref name="radius"/> of <paramref name="near"/> that passes the validator. Vanilla
        /// gives up at once when the circle does not reach the stack's own boundary, which
        /// rules out every seam row. Here the candidates are the perimeter of the floor
        /// <paramref name="near"/> is on (a gutter cell counts as its floor's), if the mode
        /// offers it: a cell straight across the gutter is on another floor, a stair trip away,
        /// and not "near".
        /// </summary>
        internal static bool TryFindRandomOfferedEdgeCellNear(Map map, ABBandMap bands, IntVec3 near, float radius,
            Predicate<IntVec3> validator, out IntVec3 spot)
        {
            spot = IntVec3.Invalid;
            OntoFloor(bands, near, out int band, out CellRect floor);
            if (!ABFloorEdges.FloorOffered(bands, band))
            {
                return false;
            }
            CellRect box = CellRect.CenteredOn(near, Mathf.CeilToInt(radius)).ClipInsideRect(floor);
            if (box.IsEmpty)
            {
                return false;
            }
            List<IntVec3> cells = SimplePool<List<IntVec3>>.Get();
            try
            {
                cells.Clear();
                for (int x = box.minX; x <= box.maxX; x++)
                {
                    if (box.minZ == floor.minZ)
                    {
                        cells.Add(new IntVec3(x, 0, floor.minZ));
                    }
                    if (box.maxZ == floor.maxZ && floor.maxZ != floor.minZ)
                    {
                        cells.Add(new IntVec3(x, 0, floor.maxZ));
                    }
                }
                for (int z = box.minZ; z <= box.maxZ; z++)
                {
                    if (z == floor.minZ || z == floor.maxZ)
                    {
                        continue; // corners are already in
                    }
                    if (box.minX == floor.minX)
                    {
                        cells.Add(new IntVec3(floor.minX, 0, z));
                    }
                    if (box.maxX == floor.maxX && floor.maxX != floor.minX)
                    {
                        cells.Add(new IntVec3(floor.maxX, 0, z));
                    }
                }
                cells.Shuffle();
                for (int i = 0; i < cells.Count; i++)
                {
                    IntVec3 c = cells[i];
                    if (c.InHorDistOf(near, radius) && (validator == null || validator(c)))
                    {
                        spot = c;
                        return true;
                    }
                }
                return false;
            }
            finally
            {
                cells.Clear();
                SimplePool<List<IntVec3>>.Return(cells);
            }
        }

        // ---- travellers: the far side of the map ---------------------------------

        private delegate bool GoodDestination(IntVec3 c, Map map, bool careAboutDanger);

        private static GoodDestination isGoodDestination;

        private static bool resolved;

        /// <summary>Vanilla's private `RCellFinder.IsGoodDestination`, bound on first use.
        /// Null if a game update renamed it (the travel patch then leaves vanilla alone).</summary>
        private static GoodDestination IsGoodDestination
        {
            get
            {
                if (!resolved)
                {
                    resolved = true;
                    try
                    {
                        System.Reflection.MethodInfo m = AccessTools.Method(typeof(RCellFinder), "IsGoodDestination",
                            new[] { typeof(IntVec3), typeof(Map), typeof(bool) });
                        if (m != null)
                        {
                            isGoodDestination = AccessTools.MethodDelegate<GoodDestination>(m);
                        }
                    }
                    catch (Exception e)
                    {
                        Log.ErrorOnce(ABLog.Tag + " V2: could not bind RCellFinder.IsGoodDestination: " + e,
                            447120941);
                    }
                }
                return isGoodDestination;
            }
        }

        internal static bool TravelReady => IsGoodDestination != null;

        /// <summary>
        /// Banded `TryFindTravelDestFrom`: a traveller group that entered on one side heads
        /// for the opposite side. Vanilla tests the stack's edges (x = 0, z = 0 ...), so a
        /// group that entered on a seam row got no opposite side and fell through to "any
        /// edge cell far away". Here the side is read on the entry cell's own floor and the
        /// opposite side of every offered floor is a candidate; the "far away" fallbacks
        /// measure on the entry floor (another floor's cell straight across the gap is not
        /// far). Validator and road chance are vanilla's.
        /// </summary>
        internal static bool TryFindTravelDestFrom(Map map, ABBandMap bands, IntVec3 root, out IntVec3 travelDest)
        {
            GoodDestination good = IsGoodDestination;
            Predicate<IntVec3> cellValidator = c => good(c, map, true)
                && map.reachability.CanReach(root, c, PathEndMode.OnCell, TraverseMode.NoPassClosedDoors, Danger.None)
                && (map.TileInfo.AllowRoofedEdgeWalkIn || !map.roofGrid.Roofed(c));
            int band = bands.BandOf(root);
            Rot4? opposite = null;
            if (ABFloorEdges.IsFloorEdge(bands, map, root))
            {
                CellRect r = bands.RectOfBand(band);
                if (root.x == r.minX)
                {
                    opposite = Rot4.East;
                }
                else if (root.x == r.maxX)
                {
                    opposite = Rot4.West;
                }
                else if (root.z == r.minZ)
                {
                    opposite = Rot4.North;
                }
                else if (root.z == r.maxZ)
                {
                    opposite = Rot4.South;
                }
            }
            bool found = false;
            travelDest = root;
            if (opposite.HasValue)
            {
                found = TryRandomOfferedEdgeCell(map, bands, opposite, CellFinder.EdgeRoadChance_Always,
                    cellValidator, out travelDest);
            }
            if (!found)
            {
                found = TryRandomOfferedEdgeCell(map, bands, null, CellFinder.EdgeRoadChance_Always,
                    c => (bands.Translate(c, band) - root).LengthHorizontalSquared > 10000 && cellValidator(c),
                    out travelDest);
            }
            if (!found)
            {
                found = TryRandomOfferedEdgeCell(map, bands, null, CellFinder.EdgeRoadChance_Always,
                    c => (bands.Translate(c, band) - root).LengthHorizontalSquared > 2500 && cellValidator(c),
                    out travelDest);
            }
            return found;
        }
    }

    // ---- the four vanilla edge-cell pickers ------------------------------------------

    [HarmonyPatch(typeof(CellFinder), nameof(CellFinder.RandomEdgeCell), new Type[] { typeof(Map) })]
    public static class Patch_CellFinder_ABFloorRandomEdgeCell
    {
        private static bool Prefix(Map map, ref IntVec3 __result)
        {
            try
            {
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded)
                {
                    return true;
                }
                __result = ABFloorEdgeCells.RandomOfferedEdgeCell(bands, null);
                return false;
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: floor-edge RandomEdgeCell threw (vanilla used): " + e, 447120942);
                return true;
            }
        }
    }

    [HarmonyPatch(typeof(CellFinder), nameof(CellFinder.RandomEdgeCell), new Type[] { typeof(Rot4), typeof(Map) })]
    public static class Patch_CellFinder_ABFloorRandomEdgeCellDir
    {
        private static bool Prefix(Rot4 dir, Map map, ref IntVec3 __result)
        {
            try
            {
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded || !dir.IsValid)
                {
                    return true;
                }
                __result = ABFloorEdgeCells.RandomOfferedEdgeCell(bands, dir);
                return false;
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: floor-edge RandomEdgeCell(dir) threw (vanilla used): " + e, 447120943);
                return true;
            }
        }
    }

    [HarmonyPatch(typeof(CellFinder), nameof(CellFinder.TryFindRandomEdgeCellWith),
        new Type[] { typeof(Predicate<IntVec3>), typeof(Map), typeof(float), typeof(IntVec3) },
        new ArgumentType[] { ArgumentType.Normal, ArgumentType.Normal, ArgumentType.Normal, ArgumentType.Out })]
    public static class Patch_CellFinder_ABFloorTryFindRandomEdgeCellWith
    {
        private static bool Prefix(Predicate<IntVec3> validator, Map map, float roadChance, ref IntVec3 result,
            ref bool __result)
        {
            try
            {
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded)
                {
                    return true;
                }
                __result = ABFloorEdgeCells.TryRandomOfferedEdgeCell(map, bands, null, roadChance, validator,
                    out result);
                return false;
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: floor-edge TryFindRandomEdgeCellWith threw (vanilla used): " + e,
                    447120944);
                return true;
            }
        }
    }

    [HarmonyPatch(typeof(CellFinder), nameof(CellFinder.TryFindRandomEdgeCellWith),
        new Type[] { typeof(Predicate<IntVec3>), typeof(Map), typeof(Rot4), typeof(float), typeof(IntVec3) },
        new ArgumentType[] { ArgumentType.Normal, ArgumentType.Normal, ArgumentType.Normal, ArgumentType.Normal, ArgumentType.Out })]
    public static class Patch_CellFinder_ABFloorTryFindRandomEdgeCellWithDir
    {
        private static bool Prefix(Predicate<IntVec3> validator, Map map, Rot4 dir, float roadChance,
            ref IntVec3 result, ref bool __result)
        {
            try
            {
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded || !dir.IsValid)
                {
                    return true;
                }
                __result = ABFloorEdgeCells.TryRandomOfferedEdgeCell(map, bands, dir, roadChance, validator,
                    out result);
                return false;
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: floor-edge TryFindRandomEdgeCellWith(dir) threw (vanilla used): " + e,
                    447120945);
                return true;
            }
        }
    }

    // ---- callers with their own edge geometry ----------------------------------------

    /// <summary>Leaving near a point (JobGiver_ExitMapNearDutyTarget, by way of
    /// `RCellFinder.TryFindExitSpotNear`): vanilla's early-out for a circle that misses the
    /// stack's boundary blocked every seam. Search the offered edge of the point's floor.</summary>
    [HarmonyPatch(typeof(CellFinder), nameof(CellFinder.TryFindRandomEdgeCellNearWith))]
    public static class Patch_CellFinder_ABFloorEdgeCellNear
    {
        private static bool Prefix(IntVec3 near, float radius, Map map, Predicate<IntVec3> validator, ref IntVec3 spot,
            ref bool __result)
        {
            try
            {
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded)
                {
                    return true;
                }
                __result = ABFloorEdgeCells.TryFindRandomOfferedEdgeCellNear(map, bands, near, radius, validator,
                    out spot);
                return false;
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: floor-edge TryFindRandomEdgeCellNearWith threw (vanilla used): " + e,
                    447120951);
                return true;
            }
        }
    }

    /// <summary>Raids aimed at a target (EdgeWalkIn with attack targets) and anything else
    /// that asks for the edge cell "behind" a point, away from the colony.</summary>
    [HarmonyPatch(typeof(RCellFinder), nameof(RCellFinder.TryFindEdgeCellFromPositionAvoidingColony))]
    public static class Patch_RCellFinder_ABFloorEdgeAvoidingColony
    {
        private static bool Prefix(IntVec3 position, Map map, Predicate<IntVec3> predicate, ref IntVec3 result,
            ref bool __result)
        {
            try
            {
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded)
                {
                    return true;
                }
                __result = ABFloorEdgeCells.TryFindEdgeCellFromPositionAvoidingColony(map, bands, position, predicate,
                    out result);
                return false;
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: floor-edge avoiding-colony search threw (vanilla used): " + e,
                    447120946);
                return true;
            }
        }
    }

    /// <summary>Traveller groups crossing the map: the far side of the entry floor.</summary>
    [HarmonyPatch(typeof(RCellFinder), nameof(RCellFinder.TryFindTravelDestFrom))]
    public static class Patch_RCellFinder_ABFloorTravelDest
    {
        private static bool Prefix(IntVec3 root, Map map, ref IntVec3 travelDest, ref bool __result)
        {
            try
            {
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded || !ABFloorEdgeCells.TravelReady)
                {
                    return true;
                }
                __result = ABFloorEdgeCells.TryFindTravelDestFrom(map, bands, root, out travelDest);
                return false;
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: floor-edge travel destination threw (vanilla used): " + e, 447120947);
                return true;
            }
        }
    }

    /// <summary>The walk-in arrival modes face the group toward the map's centre, which on a
    /// banded map is the middle of the stack: a group entering a basement's x side faced
    /// north-east up into the rock. Face the centre of the floor they entered instead.</summary>
    [HarmonyPatch]
    public static class Patch_EdgeWalkIn_ABFloorFacing
    {
        private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            foreach (Type t in new[] { typeof(PawnsArrivalModeWorker_EdgeWalkIn), typeof(PawnsArrivalModeWorker_EdgeWalkInDarkness) })
            {
                System.Reflection.MethodBase m = AccessTools.DeclaredMethod(t,
                    nameof(PawnsArrivalModeWorker.TryResolveRaidSpawnCenter));
                if (m != null)
                {
                    yield return m;
                }
            }
        }

        private static void Postfix(IncidentParms parms, bool __result)
        {
            if (!__result || !(parms?.target is Map map))
            {
                return;
            }
            try
            {
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded || !parms.spawnCenter.IsValid)
                {
                    return;
                }
                IntVec3 centre = bands.RectOfBand(bands.BandOf(parms.spawnCenter)).CenterCell;
                if (centre != parms.spawnCenter)
                {
                    parms.spawnRotation = Rot4.FromAngleFlat((centre - parms.spawnCenter).AngleFlat);
                }
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: floor-edge arrival facing threw: " + e, 447120948);
            }
        }
    }
}

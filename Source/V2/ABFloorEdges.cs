using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace AsAboveSoBelow
{
    /// <summary>Which floors' edges are map edges on a banded map.</summary>
    public enum ABEdgeMode
    {
        /// <summary>Every floor's perimeter is a map edge (the default).</summary>
        AllFloors,

        /// <summary>Only the ground floor's perimeter is a map edge.</summary>
        GroundFloorOnly
    }

    /// <summary>
    /// EVERY FLOOR'S EDGE IS A MAP EDGE (issue #44).
    ///
    /// A banded map stacks its floors in one tall map, so vanilla's map edge (x = 0,
    /// x = max, z = 0, z = max) is the edge of the STACK: each floor's x sides, the bottom
    /// floor's bottom row and the top gutter. The rows where one floor meets the gutter
    /// below or above it are, to vanilla, the middle of the map. A ground floor whose x
    /// sides are rock therefore had no exit at all, even with its seam sides wide open,
    /// and leaving pawns wandered until they starved.
    ///
    /// Two words, used the same way in every file that touches edges:
    ///   * FLOOR EDGE: a cell on its own floor's rect perimeter (that floor's first and last
    ///     rows, x = 0 and x = max). Pure geometry, the same in every mode.
    ///   * OFFERED EDGE: a floor edge on a floor the edge mode offers (all floors, or the
    ///     ground floor only).
    ///
    /// The pieces:
    ///   * `GenGrid.OnEdge(c, map)` also answers true on a floor edge, so a leaver that
    ///     arrives on a seam row leaves through vanilla's own arrival check.
    ///   * Regions are flagged `touchesMapEdge` when they hold an offered edge cell, so
    ///     districts, rooms ("outdoors"), `CanReachMapEdge` and the entry-cell validator see
    ///     the same edges. A region on the stack's own boundary keeps vanilla's true.
    ///   * The two exit finders search regions outward from the pawn, through stairs, for
    ///     the nearest offered edge it can reach.
    ///   * Arrivals: vanilla's edge-cell pickers pick on the offered edges (ABFloorEdgeCells).
    ///   * A leaver's exit direction (which way a new caravan sets off) is read on its floor.
    ///   * The exit grid, when a mod turns it on, rings each offered floor (ABFloorExitGrid);
    ///     the no-build strip and its lines are per floor (ABFloorNoBuild).
    ///   * The mode is the "Map edges" setting; changing it re-flags live maps in place.
    /// </summary>
    public static class ABFloorEdges
    {
        /// <summary>Used only when the mod settings are not loaded yet.</summary>
        private static ABEdgeMode fallbackMode = ABEdgeMode.AllFloors;

        /// <summary>The edge mode: the "Map edges" setting. Setting it here changes the
        /// setting but not the live regions; use <see cref="ApplyMode"/> for that (or call
        /// <see cref="RefreshRegionFlags"/> on each map yourself).</summary>
        public static ABEdgeMode Mode
        {
            get
            {
                ABSettings s = ABMod.Settings;
                return s != null ? s.edgeMode : fallbackMode;
            }
            set
            {
                ABSettings s = ABMod.Settings;
                if (s != null)
                {
                    s.edgeMode = value;
                }
                else
                {
                    fallbackMode = value;
                }
            }
        }

        /// <summary>Switch the edge mode and re-flag every loaded banded map in place, so
        /// the change takes effect at once. Returns the number of regions flipped.</summary>
        public static int ApplyMode(ABEdgeMode mode)
        {
            Mode = mode;
            int flipped = 0;
            if (Current.Game == null)
            {
                return 0;
            }
            List<Map> maps = Find.Maps;
            for (int i = 0; i < maps.Count; i++)
            {
                try
                {
                    flipped += RefreshRegionFlags(maps[i]);
                    // The exit grid (on when a mod such as Just Leave Already turns it on) rings the
                    // offered floors; rebuild it on next use.
                    maps[i].exitMapGrid?.Notify_LOSBlockerSpawned();
                }
                catch (Exception e)
                {
                    Log.ErrorOnce(ABLog.Tag + " V2: re-flagging map edges after a mode change threw"
                        + " (they follow on the next region rebuild): " + e, 447120935);
                }
            }
            ABLog.Dev("Map edge mode set to " + mode + "; " + flipped + " region flag(s) flipped.");
            return flipped;
        }

        /// <summary>True when the mode offers this floor's edges.</summary>
        public static bool FloorOffered(ABBandMap bands, int band)
        {
            return Mode == ABEdgeMode.AllFloors || band == bands.surfaceBand;
        }

        /// <summary>On its floor's rect perimeter. Gutter cells are on no floor. Callers
        /// pass a banded map.</summary>
        public static bool IsFloorEdge(ABBandMap bands, Map map, IntVec3 c)
        {
            IntVec3 size = map.Size;
            if (c.x < 0 || c.z < 0 || c.x >= size.x || c.z >= size.z)
            {
                return false;
            }
            int within = c.z % bands.Slot;
            if (within >= bands.bandHeight)
            {
                return false; // gutter
            }
            return c.x == 0 || c.x == size.x - 1 || within == 0 || within == bands.bandHeight - 1;
        }

        public static bool IsOfferedEdge(ABBandMap bands, Map map, IntVec3 c)
        {
            return IsFloorEdge(bands, map, c) && FloorOffered(bands, bands.BandOf(c));
        }

        /// <summary>The value `touchesMapEdge` should hold for this region on a banded map:
        /// vanilla's own answer (a cell on the stack's boundary), or a passable region holding
        /// at least one offered edge cell.
        ///
        /// ⚠ NEVER FALSE WHERE VANILLA SAYS TRUE. Vanilla code relies on "a room that does not
        /// touch the map edge has every neighbour cell in bounds": AutoBuildRoofAreaSetter, for
        /// one, walks a non-edge room's border and logs "out of bounds" at x = -1 otherwise
        /// (seen in the rooms test when the ground-floor-only mode cleared a basement x side).
        /// Regions on the outer boundary, including free-air regions in the playable sky,
        /// stay edges in every mode. The mode controls the added edges, and the exit
        /// finders check the floor at the cell.</summary>
        public static bool RegionEdgeFlag(ABBandMap bands, Map map, Region r)
        {
            if (r == null)
            {
                return false;
            }
            CellRect e = r.extentsClose;
            if (e.minX == 0 || e.minZ == 0 || e.maxX == map.Size.x - 1 || e.maxZ == map.Size.z - 1)
            {
                return true; // extentsClose is the cells' bounding box, so a cell lies on that line
            }
            return RegionTouchesOfferedEdge(bands, map, r);
        }

        /// <summary>Whether a passable region holds at least one offered edge cell.
        /// Impassable free-air regions in the playable sky cannot offer an exit.</summary>
        public static bool RegionTouchesOfferedEdge(ABBandMap bands, Map map, Region r)
        {
            if (r == null || !r.type.Passable())
            {
                return false;
            }
            CellRect e = r.extentsClose;
            int band = bands.BandOf(new IntVec3(e.minX, 0, e.minZ));
            if (!FloorOffered(bands, band))
            {
                return false;
            }
            CellRect floor = bands.RectOfBand(band);
            // Cheap reject: a region whose bounding box misses every perimeter line holds no
            // edge cell. Most regions end here.
            if (e.minX > floor.minX && e.maxX < floor.maxX
                && e.minZ > floor.minZ && e.maxZ < floor.maxZ)
            {
                return false;
            }
            RegionGrid grid = map.regionGrid;
            for (int x = e.minX; x <= e.maxX; x++)
            {
                if (e.minZ <= floor.minZ && floor.minZ <= e.maxZ
                    && grid.GetRegionAt_NoRebuild_InvalidAllowed(new IntVec3(x, 0, floor.minZ)) == r)
                {
                    return true;
                }
                if (e.minZ <= floor.maxZ && floor.maxZ <= e.maxZ
                    && grid.GetRegionAt_NoRebuild_InvalidAllowed(new IntVec3(x, 0, floor.maxZ)) == r)
                {
                    return true;
                }
            }
            for (int z = e.minZ; z <= e.maxZ; z++)
            {
                if (e.minX <= floor.minX
                    && grid.GetRegionAt_NoRebuild_InvalidAllowed(new IntVec3(floor.minX, 0, z)) == r)
                {
                    return true;
                }
                if (e.maxX >= floor.maxX
                    && grid.GetRegionAt_NoRebuild_InvalidAllowed(new IntVec3(floor.maxX, 0, z)) == r)
                {
                    return true;
                }
            }
            return false;
        }

        private static readonly AccessTools.FieldRef<District, int> EdgeRegionCount =
            AccessTools.FieldRefAccess<District, int>("numRegionsTouchingMapEdge");

        private static AccessTools.FieldRef<Room, bool> roomStatsAndRoleDirty;

        private static bool roomDirtyResolved;

        /// <summary>`Room.statsAndRoleDirty`, bound on first use inside a try, so a renamed
        /// field costs only the immediate role refresh (logged once), not the class holding
        /// the edge logic. Null when it can't be bound.</summary>
        private static AccessTools.FieldRef<Room, bool> RoomStatsAndRoleDirty
        {
            get
            {
                if (!roomDirtyResolved)
                {
                    roomDirtyResolved = true;
                    try
                    {
                        roomStatsAndRoleDirty = AccessTools.FieldRefAccess<Room, bool>("statsAndRoleDirty");
                    }
                    catch (Exception e)
                    {
                        roomStatsAndRoleDirty = null;
                        Log.ErrorOnce(ABLog.Tag + " V2: could not bind Room.statsAndRoleDirty (rooms whose"
                            + " edge flag flips update their role on the next room rebuild): " + e, 447120959);
                    }
                }
                return roomStatsAndRoleDirty;
            }
        }

        /// <summary>Re-derive the existing regions' edge flags after a mode change.
        /// Update district edge counts in place to preserve room identity and temperature.
        /// Refresh role and thermal caches after all edge flags settle. Returns the number
        /// of regions whose flags changed.</summary>
        public static int RefreshRegionFlags(Map map)
        {
            ABBandMap bands = ABBands.CompOf(map);
            if (bands == null || !bands.Banded)
            {
                return 0;
            }

            int flipped = 0;
            var outdoorBefore = new Dictionary<Room, bool>();
            foreach (Region r in map.regionGrid.AllRegions_NoRebuild_InvalidAllowed)
            {
                if (r == null || !r.valid)
                {
                    continue;
                }
                bool want = RegionEdgeFlag(bands, map, r);
                if (r.touchesMapEdge == want)
                {
                    continue;
                }

                District d = r.District;
                Room room = d?.Room;
                if (room != null && !outdoorBefore.ContainsKey(room))
                {
                    outdoorBefore.Add(room, room.UsesOutdoorTemperature);
                }

                r.touchesMapEdge = want;
                if (d != null)
                {
                    EdgeRegionCount(d) += want ? 1 : -1;
                }
                flipped++;
            }

            if (flipped > 0)
            {
                AccessTools.FieldRef<Room, bool> dirty = RoomStatsAndRoleDirty;
                foreach (var entry in outdoorBefore)
                {
                    Room room = entry.Key;
                    if (dirty != null)
                    {
                        dirty(room) = true;
                    }
                    if (room.UsesOutdoorTemperature != entry.Value)
                    {
                        room.TempTracker.RoofChanged();
                    }
                }
                map.reachability.ClearCache();
            }
            return flipped;
        }

        // ---- the exit search ---------------------------------------------------

        private delegate bool GoodDestinationFor(IntVec3 c, Pawn pawn, bool careAboutDanger);

        private static GoodDestinationFor isGoodDestinationFor;

        private static bool resolved;

        /// <summary>Vanilla's own private exit-cell test (standable, walkable by the pawn,
        /// not forbidden, not deadly, no known danger, no vacuum), called rather than
        /// copied so other mods' patches to it still apply. Resolved on first use, inside a
        /// try: if a game update renames it, the exit finders report not ready and vanilla's
        /// run instead (logged once).</summary>
        private static GoodDestinationFor IsGoodDestinationFor
        {
            get
            {
                if (!resolved)
                {
                    resolved = true;
                    try
                    {
                        System.Reflection.MethodInfo m =
                            AccessTools.Method(typeof(RCellFinder), "IsGoodDestinationFor");
                        if (m != null)
                        {
                            isGoodDestinationFor = AccessTools.MethodDelegate<GoodDestinationFor>(m);
                        }
                    }
                    catch (Exception e)
                    {
                        Log.ErrorOnce(ABLog.Tag + " V2: could not bind RCellFinder.IsGoodDestinationFor: "
                            + e, 447120936);
                    }
                    if (isGoodDestinationFor == null)
                    {
                        Log.ErrorOnce(ABLog.Tag + " V2: RCellFinder.IsGoodDestinationFor not found;"
                            + " leaving pawns use vanilla's exit finders (stack edge only).", 447120937);
                    }
                }
                return isGoodDestinationFor;
            }
        }

        internal static bool Ready => IsGoodDestinationFor != null;

        internal static bool IsDigMode(TraverseMode mode)
        {
            return mode == TraverseMode.PassAllDestroyableThings
                || mode == TraverseMode.PassAllDestroyableThingsNotWater
                || mode == TraverseMode.PassAllDestroyablePlayerOwnedThings;
        }

        [ThreadStatic]
        private static List<Region> edgeRegions;

        /// <summary>
        /// Region search from the pawn for exit regions, the way `CanReachMapEdge` searches:
        /// ByPawn traverse parms, the default passable region set, and the stair links
        /// ABWormhole stitches between floors. A stair link is entered only when the native
        /// pather can carry this pawn across it (`ABNativePortals.CanCarry`); region
        /// `Allows` alone lets a pawn that may bash doors "through" a stairwell it cannot
        /// use, and the pawn would then walk at an exit no path reaches.
        ///
        /// With <paramref name="firstOnly"/> the search stops at the first region (in
        /// breadth-first order, so roughly the nearest) that holds a usable exit cell, and
        /// <paramref name="spot"/> is that cell. Otherwise every exit region is collected
        /// and one is picked at random.
        /// </summary>
        /// <para>With <paramref name="from"/> the search starts there instead of at the pawn
        /// (the far side of a stair it has not reached yet), and each cell's reachability is
        /// tested from that cell, walking.</para>
        internal static bool TryFindExit(Pawn pawn, ABBandMap bands, Danger danger, bool canBash,
            TraverseMode mode, bool firstOnly, out IntVec3 spot, IntVec3? from = null)
        {
            spot = IntVec3.Invalid;
            Map map = pawn.Map;
            Region start = (from ?? pawn.Position).GetRegion(map);
            if (start == null)
            {
                return false;
            }
            TraverseParms tp = TraverseParms.For(pawn, danger, TraverseMode.ByPawn, canBash);
            List<Region> found = edgeRegions ?? (edgeRegions = new List<Region>());
            found.Clear();
            IntVec3 best = IntVec3.Invalid;
            RegionTraverser.BreadthFirstTraverse(start,
                (Region prev, Region r) => r.Allows(tp, false) && CanCrossInto(pawn, bands, prev, r),
                (Region r) =>
                {
                    if (!r.touchesMapEdge)
                    {
                        return false;
                    }
                    if (!firstOnly)
                    {
                        found.Add(r);
                        return false;
                    }
                    if (TryNearestExitCellIn(pawn, bands, map, r, danger, canBash, mode, from, out best))
                    {
                        return true;
                    }
                    return false;
                }, 99999);
            if (firstOnly)
            {
                spot = best;
                return best.IsValid;
            }
            try
            {
                while (found.Count > 0)
                {
                    int i = Rand.Range(0, found.Count);
                    if (TryNearestExitCellIn(pawn, bands, map, found[i], danger, canBash, mode, from,
                            out IntVec3 cell))
                    {
                        spot = cell;
                        return true;
                    }
                    found.RemoveAt(i);
                }
                return false;
            }
            finally
            {
                found.Clear();
            }
        }

        private static bool CanCrossInto(Pawn pawn, ABBandMap bands, Region from, Region r)
        {
            if (from == null || from.door == null || r.door == null)
            {
                return true;
            }
            if (bands.BandOf(from.door.Position) == bands.BandOf(r.door.Position))
            {
                return true; // two doors side by side on one floor
            }
            return ABNativePortals.CanCarry(pawn, from.door, r.door);
        }

        /// <summary>The offered edge cell of region <paramref name="r"/> nearest the pawn
        /// (measured on the region's floor) that vanilla would accept as an exit spot. The
        /// pawn's own cell qualifies: Goto ends at once and the OnEdge patch lets it leave.</summary>
        private static bool TryNearestExitCellIn(Pawn pawn, ABBandMap bands, Map map, Region r,
            Danger danger, bool canBash, TraverseMode mode, IntVec3? from, out IntVec3 result)
        {
            TraverseParms walk = TraverseParms.For(pawn, danger, TraverseMode.ByPawn, canBash);
            result = IntVec3.Invalid;
            CellRect e = r.extentsClose;
            int band = bands.BandOf(new IntVec3(e.minX, 0, e.minZ));
            if (!FloorOffered(bands, band))
            {
                return false;
            }
            CellRect floor = bands.RectOfBand(band);
            IntVec3 near = bands.Translate(from ?? pawn.Position, band);
            int bestDist = int.MaxValue;
            IntVec3 bestCell = IntVec3.Invalid;
            for (int x = e.minX; x <= e.maxX; x++)
            {
                if (e.minZ <= floor.minZ && floor.minZ <= e.maxZ)
                {
                    Consider(new IntVec3(x, 0, floor.minZ));
                }
                if (e.minZ <= floor.maxZ && floor.maxZ <= e.maxZ)
                {
                    Consider(new IntVec3(x, 0, floor.maxZ));
                }
            }
            for (int z = e.minZ; z <= e.maxZ; z++)
            {
                if (e.minX <= floor.minX)
                {
                    Consider(new IntVec3(floor.minX, 0, z));
                }
                if (e.maxX >= floor.maxX)
                {
                    Consider(new IntVec3(floor.maxX, 0, z));
                }
            }
            result = bestCell;
            return result.IsValid;

            void Consider(IntVec3 c)
            {
                int d = (c - near).LengthHorizontalSquared;
                if (d >= bestDist || map.regionGrid.GetValidRegionAt_NoRebuild(c) != r)
                {
                    return;
                }
                if (!IsGoodDestinationFor(c, pawn, true)
                    || (from.HasValue
                        ? !map.reachability.CanReach(from.Value, c, PathEndMode.OnCell, walk)
                        : !pawn.CanReach(c, PathEndMode.OnCell, danger, canBash, false, mode)))
                {
                    return;
                }
                bestDist = d;
                bestCell = c;
            }
        }

        /// <summary>
        /// Vanilla's dig-out branch of `TryFindBestExitSpot`, restricted to the pawn's own
        /// floor: a random entry cell (open, standable, unroofed unless the tile allows a
        /// roofed walk-in, colony-connected, in an edge district) the pawn can reach by
        /// digging. A dig target is checked with vanilla's dig reachability, which first
        /// tries PassDoors: that crosses every stairwell, including ones the native pather
        /// will not carry this pawn over (an animal that cannot use stairs), so a target on
        /// another floor could hand the pawn a trip it can never make. Kept to its own floor,
        /// a fully sealed pawn with no open edge there stays put, like a pawn ringed by
        /// roofed mountain on a vanilla map.
        /// </summary>
        internal static bool TryFindDigExit(Pawn pawn, ABBandMap bands, TraverseMode mode,
            out IntVec3 spot)
        {
            int band = bands.BandOf(pawn.Position);
            return RCellFinder.TryFindRandomPawnEntryCell(out spot, pawn.Map, 0f, allowFogged: true,
                    (IntVec3 x) => bands.BandOf(x) == band
                        && pawn.CanReach(x, PathEndMode.OnCell, Danger.Deadly, false, false, mode))
                || TryFindDigToStairs(pawn, bands, mode, out spot);
        }

        /// <summary>
        /// DIG TO THE STAIRS (user's decision). A pawn with no dig target on its own floor
        /// digs to a stair on its own floor instead, when the stair pather would carry it
        /// across (`ABNativePortals.CanCarry`, the walk search's own test) and an offered
        /// edge is walk-reachable from the far side. The target is the stair's near mouth;
        /// dig reachability and vanilla's dig pathing stay within the floor, so the pawn
        /// breaks through to it, and once there it has a walk route and the ordinary exit
        /// search takes it up (or down) and out. Pawns with no eligible connector stay.
        /// The nearest qualifying connector wins.
        /// The stair pather itself is not taught to dig (issue #23).
        /// </summary>
        internal static bool TryFindDigToStairs(Pawn pawn, ABBandMap bands, TraverseMode mode,
            out IntVec3 spot)
        {
            spot = IntVec3.Invalid;
            Map map = pawn.Map;
            int band = bands.BandOf(pawn.Position);
            List<ABNativePortals.Link> links = ABNativePortals.LinksFor(map);
            // Cheap tests first (floor, the stair pather's own permission test), then the
            // candidates nearest-first, so the dig reachability and the far-side search run
            // only until one qualifies. Packed as distance << 20 | index: sorting longs
            // needs no comparer.
            List<long> order = SimplePool<List<long>>.Get();
            try
            {
                order.Clear();
                for (int i = 0; i < links.Count && i < (1 << 20); i++)
                {
                    ABNativePortals.Link link = links[i];
                    if (link.Near == null || link.Far == null || bands.InGutter(link.Entry)
                        || bands.BandOf(link.Entry) != band
                        || !ABNativePortals.CanCarry(pawn, link.Near, link.Far))
                    {
                        continue;
                    }
                    long d = (link.Entry - pawn.Position).LengthHorizontalSquared;
                    order.Add((d << 20) | (long)i);
                }
                order.Sort();
                for (int k = 0; k < order.Count; k++)
                {
                    ABNativePortals.Link link = links[(int)(order[k] & ((1 << 20) - 1))];
                    if (pawn.CanReach(link.Entry, PathEndMode.OnCell, Danger.Deadly, false, false, mode)
                        && TryFindExit(pawn, bands, Danger.Deadly, false, TraverseMode.ByPawn, firstOnly: true,
                            out _, from: link.Exit))
                    {
                        spot = link.Entry;
                        return true;
                    }
                }
                return false;
            }
            finally
            {
                order.Clear();
                SimplePool<List<long>>.Return(order);
            }
        }
    }

    /// <summary>A pawn on its floor's perimeter is on the map edge. False to true only, and
    /// only on banded maps: vanilla's own edge cells keep their answer. During generation
    /// the map is not banded yet, so gensteps see vanilla's edge. The Rot4 overload is
    /// untouched.</summary>
    [HarmonyPatch(typeof(GenGrid), nameof(GenGrid.OnEdge), new Type[] { typeof(IntVec3), typeof(Map) })]
    public static class Patch_GenGrid_ABFloorOnEdge
    {
        private static void Postfix(IntVec3 c, Map map, ref bool __result)
        {
            if (__result || map == null)
            {
                return;
            }
            try
            {
                ABBandMap bands = ABBands.CompOf(map);
                if (bands != null && bands.Banded && ABFloorEdges.IsFloorEdge(bands, map, c))
                {
                    __result = true;
                }
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: floor-edge OnEdge check threw: " + e, 447120931);
            }
        }
    }

    /// <summary>Exclude impassable free-air gutters from vanilla's region roots and links.
    /// Free-air regions on either side can otherwise be part of the same room.</summary>
    [HarmonyPatch(typeof(RegionTypeUtility), nameof(RegionTypeUtility.GetExpectedRegionType))]
    public static class Patch_RegionTypeUtility_ABGutterRegions
    {
        private static void Postfix(IntVec3 c, Map map, ref RegionType __result)
        {
            if (__result != RegionType.ImpassableFreeAirExchange)
            {
                return;
            }

            // Read the live component before FinalizeInit has rebound the band cache.
            // Its slot is authoritative for older saves with wider gutters.
            ABBandMap bands = map.GetComponent<ABBandMap>();
            if (bands != null && bands.Banded ? bands.InGutter(c) : ABBandedGeneration.InPendingGutter(map, c))
            {
                __result = RegionType.None;
            }
        }
    }

    /// <summary>Set each new region's `touchesMapEdge` from the floor edges as well as the
    /// stack's (see RegionEdgeFlag). Runs before the region joins a district, so the
    /// district's edge count and every room built on it follow.</summary>
    [HarmonyPatch(typeof(RegionMaker), nameof(RegionMaker.TryGenerateRegionFrom))]
    public static class Patch_RegionMaker_ABFloorEdges
    {
        private static void Postfix(Region __result, Map ___map)
        {
            if (__result == null || ___map == null)
            {
                return;
            }
            try
            {
                // The first load-time region build can run before the band cache is rebound.
                ABBandMap bands = ___map.GetComponent<ABBandMap>();
                if (bands == null || !bands.Banded)
                {
                    return;
                }
                __result.touchesMapEdge = ABFloorEdges.RegionEdgeFlag(bands, ___map, __result);
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: floor-edge region flag threw: " + e, 447120932);
            }
        }
    }

    /// <summary>
    /// The "best" exit: departing guests, quest pawns, traders, fleeing raiders. Vanilla
    /// projects the pawn's position onto the stack's outer edge and tries 30 times; on a
    /// banded map that never looks at a seam row, and a ground floor with rock x sides has
    /// no exit at all (#44). Here the nearest reachable offered edge wins, on any floor the
    /// pawn can walk to.
    ///
    /// Dig mode keeps vanilla's rule: when the pawn cannot walk to any edge, it picks an
    /// entry cell to dig toward, on its own floor only (see TryFindDigExit). "Cannot walk"
    /// means the walk search found nothing, not vanilla's CanReachMapEdge (see below).
    /// </summary>
    [HarmonyPatch(typeof(RCellFinder), nameof(RCellFinder.TryFindBestExitSpot))]
    public static class Patch_RCellFinder_ABFloorExitBest
    {
        private static bool Prefix(Pawn pawn, ref IntVec3 spot, TraverseMode mode, bool canBash,
            ref bool __result)
        {
            try
            {
                if (pawn == null || !pawn.Spawned || !ABFloorEdges.Ready)
                {
                    return true;
                }
                Map map = pawn.Map;
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded || pawn.Position.GetRegion(map) == null)
                {
                    return true;
                }
                // Walk first, then dig. Not vanilla's CanReachMapEdge gate: that crosses a
                // stair on region Allows alone, which with canBash lets a hostile animal
                // "through" a stairwell the pather will not carry it over, so the gate said
                // "walk", the walk search found nothing, and the dig was never tried.
                __result = ABFloorEdges.TryFindExit(pawn, bands, Danger.Deadly, canBash, mode,
                    firstOnly: true, out spot);
                if (!__result && ABFloorEdges.IsDigMode(mode))
                {
                    __result = ABFloorEdges.TryFindDigExit(pawn, bands, mode, out spot);
                }
                if (!__result)
                {
                    spot = pawn.Position;
                }
                return false;
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: floor-edge best exit search threw (vanilla used): " + e,
                    447120933);
                return true;
            }
        }
    }

    /// <summary>
    /// The "random" exit: wandering and panicking animals, some mental states, groups that
    /// scatter. Same region search, but every reachable exit region is a candidate and one
    /// is picked at random; within it, the cell nearest the pawn. Mirrors vanilla's danger
    /// ladder (Danger.Some first, then Danger.Deadly) and never bashes. Dig mode with no
    /// walkable edge uses the same own-floor dig rule as the best exit.
    /// </summary>
    [HarmonyPatch(typeof(RCellFinder), nameof(RCellFinder.TryFindRandomExitSpot))]
    public static class Patch_RCellFinder_ABFloorExitRandom
    {
        private static bool Prefix(Pawn pawn, ref IntVec3 spot, TraverseMode mode, ref bool __result)
        {
            try
            {
                if (pawn == null || !pawn.Spawned || !ABFloorEdges.Ready)
                {
                    return true;
                }
                Map map = pawn.Map;
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded || pawn.Position.GetRegion(map) == null)
                {
                    return true;
                }
                // Walk first (vanilla's danger ladder), then dig; see the best finder.
                __result = ABFloorEdges.TryFindExit(pawn, bands, Danger.Some, false, mode,
                        firstOnly: false, out spot)
                    || ABFloorEdges.TryFindExit(pawn, bands, Danger.Deadly, false, mode,
                        firstOnly: false, out spot);
                if (!__result && ABFloorEdges.IsDigMode(mode))
                {
                    __result = ABFloorEdges.TryFindDigExit(pawn, bands, mode, out spot);
                }
                if (!__result)
                {
                    spot = pawn.Position;
                }
                return false;
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: floor-edge random exit search threw (vanilla used): " + e,
                    447120934);
                return true;
            }
        }
    }

    /// <summary>
    /// The direction a pawn leaves in, read on its own floor. Vanilla's leave-the-map jobs
    /// (Goto, Flee, TakeAndExitMap) pass `CellRect.WholeMap(map).GetClosestEdge(position)`,
    /// which on a banded map measures the stack: a colonist leaving through the basement's
    /// top row (its north side) is nearer the stack's south edge, and a new caravan sets off
    /// toward the world tile to the south. Rebased only when the caller passed exactly that
    /// whole-map answer and the pawn may join or form a caravan, so a direction a caller
    /// chose on purpose is kept. Overrides of the virtual `ExitMap` that do not call this
    /// one are not covered.
    /// </summary>
    [HarmonyPatch(typeof(Pawn), nameof(Pawn.ExitMap))]
    public static class Patch_Pawn_ABFloorExitDir
    {
        private static void Prefix(Pawn __instance, bool allowedToJoinOrCreateCaravan, ref Rot4 exitDir)
        {
            if (!allowedToJoinOrCreateCaravan || __instance == null || !__instance.Spawned)
            {
                return;
            }
            try
            {
                Map map = __instance.Map;
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded)
                {
                    return;
                }
                IntVec3 pos = __instance.Position;
                if (exitDir != CellRect.WholeMap(map).GetClosestEdge(pos))
                {
                    return;
                }
                IntVec3 onFloor = ABFloorEdgeCells.OntoFloor(bands, pos, out _, out CellRect floor);
                exitDir = floor.GetClosestEdge(onFloor);
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: floor-edge exit direction threw (vanilla's kept): " + e, 447120950);
            }
        }
    }
}

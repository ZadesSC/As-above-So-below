using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using RimWorld.QuestGen;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// Where things falling from the sky come down on a banded map (issue #66).
    ///
    /// A drop picks a column (x, z within a floor) and falls from the top floor down. A floor
    /// lets it pass when its cell is open air or a bare rooftop (rooftop terrain with no floor
    /// laid and nothing built on it) over a cell whose roof is not held up by a wall or other
    /// roof-holding building. The first floor that does not let it pass is where it
    /// lands, and the ground floor always stops it, so nothing lands in the basement or a gap.
    /// A bare wall top is the top of the wall below: it stops the drop, but nothing may land
    /// on it, so its column has no landing and the drop needs another cell. Incoming pods use
    /// ABPodDescent for the actual roof layers. A thin bare roof can be punched through with
    /// the caller's permission, while a finished floor or a roof the pod cannot cross stops
    /// the descent.
    ///
    /// With "Ground floor only", or while the map is being generated, every drop lands on the
    /// ground floor. During generation the finder patches (the re-bases and the skyfaller
    /// cell search) stay out of the way entirely, so the band dressing's gensteps see the
    /// same finders as before; only the gates and the old basement and gap refusals apply.
    ///
    /// Patches: gates make vanilla's validators accept only landings
    /// (`CanPhysicallyDropInto`, `SkyfallerCanLandAt`, `TryFindSkyfallerCell`,
    /// `ShuttleCanLandHere`); re-bases move a requested cell to its column's landing
    /// (`TryFindDropSpotNear`, `RandomDropSpot`); a spawn-time backstop moves an incoming
    /// skyfaller that skipped them. Reach rules keep trade drops and quest rewards where the
    /// colony can reach them; a centre-drop raid on a colony with no landing near it drops on
    /// the landing above it; a mech cluster lands whole on one floor.
    /// </summary>
    public static class ABSkyLanding
    {
        /// <summary>How many random-drop candidates are checked for a route to the colony
        /// before any landing is accepted. `CanReachColony` is slow when it fails.</summary>
        public const int ReachChecks = 50;

        /// <summary>Rooftop terrain: the top side of a roof on the floor below, built or thin
        /// rock.</summary>
        public static bool IsRooftopTerrain(TerrainDef t)
        {
            return ABBands.IsRooftop(t);
        }

        /// <summary>A rooftop with no floor laid on it and nothing built on it. It counts as
        /// the roof of the cell below, so a drop passes through to that cell.</summary>
        public static bool IsBareRooftop(Map map, IntVec3 c)
        {
            return IsBareRooftop(map, c, map.terrainGrid.TerrainAt(c));
        }

        private static bool IsBareRooftop(Map map, IntVec3 c, TerrainDef terrain)
        {
            return IsRooftopTerrain(terrain) && c.GetFirstBuilding(map) == null;
        }

        /// <summary>True when a drop falls through this sky cell to the floor below.</summary>
        public static bool Passes(Map map, IntVec3 c)
        {
            return Passes(map, ABBands.CompOf(map), c);
        }

        // A rooftop over a wall or other roof-holding building stops the drop, as it stops an
        // incoming pod (ABPodDescent.CanCrossSurface): the drop never reaches the building.
        private static bool Passes(Map map, ABBandMap bands, IntVec3 c)
        {
            TerrainDef t = map.terrainGrid.TerrainAt(c);
            if (t == ABDefOf.AB_OpenAir)
            {
                return true;
            }
            if (!IsBareRooftop(map, c, t))
            {
                return false;
            }
            IntVec3 below = bands != null && bands.Banded ? c - new IntVec3(0, 0, bands.Slot) : IntVec3.Invalid;
            return !below.InBounds(map) || below.GetEdifice(map)?.def.holdsRoof != true;
        }

        /// <summary>A bare wall top: impassable, and never a place for a drop to land.</summary>
        public static bool IsWallTop(Map map, IntVec3 c)
        {
            return map.terrainGrid.TerrainAt(c) == ABDefOf.AB_WallTop;
        }

        /// <summary>True when sky floors can take drops: "All floors" mode, and not while the map
        /// is being generated.</summary>
        public static bool SkyFloorsLand(Map map)
        {
            return ABRandomFloors.AnyFloor(map);
        }

        /// <summary>The floor a drop at column (x, <paramref name="localZ"/>) lands on.</summary>
        public static int HitBand(Map map, ABBandMap bands, int x, int localZ)
        {
            if (!SkyFloorsLand(map))
            {
                return bands.surfaceBand;
            }
            int slot = bands.Slot;
            for (int band = bands.bandCount - 1; band > bands.surfaceBand; band--)
            {
                if (!Passes(map, bands, new IntVec3(x, 0, band * slot + localZ)))
                {
                    return band;
                }
            }
            return bands.surfaceBand;
        }

        /// <summary>The cell's row within its floor. A gap row is treated as the floor's top
        /// row.</summary>
        private static int LocalZ(ABBandMap bands, IntVec3 c)
        {
            int z = c.z % bands.Slot;
            return z < bands.bandHeight ? z : bands.bandHeight - 1;
        }

        /// <summary>True when a drop at this cell's column lands on this cell. Never true in the
        /// basement, a gap or on a wall top. Always true on a map that is not banded.</summary>
        public static bool IsLanding(Map map, ABBandMap bands, IntVec3 c)
        {
            if (bands == null || !bands.Banded)
            {
                return true;
            }
            if (!c.InBounds(map) || bands.InGutter(c))
            {
                return false;
            }
            int band = bands.BandOf(c);
            return band >= bands.surfaceBand && HitBand(map, bands, c.x, c.z % bands.Slot) == band
                && !IsWallTop(map, c);
        }

        /// <summary>True when every floor above the cell lets a drop through.</summary>
        public static bool ClearAbove(Map map, ABBandMap bands, IntVec3 c)
        {
            if (!SkyFloorsLand(map))
            {
                return true;
            }
            int slot = bands.Slot;
            int localZ = LocalZ(bands, c);
            for (int band = bands.BandOf(c) + 1; band < bands.bandCount; band++)
            {
                if (!Passes(map, bands, new IntVec3(c.x, 0, band * slot + localZ)))
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>The cell where a drop in this cell's column stops. Works for basement, gap,
        /// open-air and covered cells; never returns a basement or gap cell. In a wall-top column
        /// this is the wall top, which is not a landing.</summary>
        public static IntVec3 Resolve(Map map, ABBandMap bands, IntVec3 c)
        {
            if (bands == null || !bands.Banded || !c.InBounds(map))
            {
                return c;
            }
            int localZ = LocalZ(bands, c);
            return new IntVec3(c.x, 0, HitBand(map, bands, c.x, localZ) * bands.Slot + localZ);
        }

        /// <summary>Every cell of the rect is a landing, all on one floor.</summary>
        public static bool FootprintIsLanding(Map map, ABBandMap bands, CellRect r)
        {
            if (bands == null || !bands.Banded)
            {
                return true;
            }
            int band = -1;
            for (int z = r.minZ; z <= r.maxZ; z++)
            {
                for (int x = r.minX; x <= r.maxX; x++)
                {
                    IntVec3 c = new IntVec3(x, 0, z);
                    if (!IsLanding(map, bands, c))
                    {
                        return false;
                    }
                    int b = bands.BandOf(c);
                    if (band < 0)
                    {
                        band = b;
                    }
                    else if (b != band)
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        /// <summary>
        /// A random landing that passes <paramref name="validator"/>: a uniform column, then the
        /// floor it lands on. The first <paramref name="reachChecks"/> candidates that pass are
        /// also asked for a route to the colony, and the first reachable one wins; after that
        /// the first candidate that passed is taken, reachable or not.
        /// </summary>
        public static bool TryRandomLanding(Map map, ABBandMap bands, Predicate<IntVec3> validator, int tries,
            int reachChecks, out IntVec3 cell)
        {
            return TryRandomLanding(map, bands, validator, tries, reachChecks, out cell, out _);
        }

        /// <summary>As above; <paramref name="reached"/> says whether the answer passed a reach
        /// check.</summary>
        public static bool TryRandomLanding(Map map, ABBandMap bands, Predicate<IntVec3> validator, int tries,
            int reachChecks, out IntVec3 cell, out bool reached)
        {
            reached = false;
            IntVec3 fallback = IntVec3.Invalid;
            int width = map.Size.x;
            int height = bands.bandHeight;
            int slot = bands.Slot;
            for (int i = 0; i < tries; i++)
            {
                int x = Rand.Range(0, width);
                int localZ = Rand.Range(0, height);
                IntVec3 c = new IntVec3(x, 0, HitBand(map, bands, x, localZ) * slot + localZ);
                if (IsWallTop(map, c) || (validator != null && !validator(c)))
                {
                    continue;
                }
                if (reachChecks <= 0)
                {
                    cell = fallback.IsValid ? fallback : c;
                    return true;
                }
                reachChecks--;
                if (map.reachability.CanReachColony(c))
                {
                    cell = c;
                    reached = true;
                    return true;
                }
                if (!fallback.IsValid)
                {
                    fallback = c;
                }
            }
            cell = fallback;
            return fallback.IsValid;
        }

        /// <summary>A random ground-floor landing (a ground cell with nothing above it that stops
        /// drops) that passes <paramref name="validator"/>.</summary>
        public static bool TryRandomGroundLanding(Map map, ABBandMap bands, Predicate<IntVec3> validator, int tries,
            out IntVec3 cell)
        {
            int width = map.Size.x;
            int height = bands.bandHeight;
            int baseZ = bands.surfaceBand * bands.Slot;
            for (int i = 0; i < tries; i++)
            {
                int x = Rand.Range(0, width);
                int localZ = Rand.Range(0, height);
                if (HitBand(map, bands, x, localZ) != bands.surfaceBand)
                {
                    continue;
                }
                IntVec3 c = new IntVec3(x, 0, baseZ + localZ);
                if (validator == null || validator(c))
                {
                    cell = c;
                    return true;
                }
            }
            cell = IntVec3.Invalid;
            return false;
        }

        /// <summary>
        /// A landing in a column near <paramref name="anchor"/>'s column. Each round draws up to
        /// 20 columns within the round's radius (<paramref name="radius"/> plus
        /// <paramref name="grow"/> per round) of the anchor's column, lands each by the ray
        /// cast, and takes the first that passes <paramref name="validator"/>. In the first
        /// <paramref name="reachRounds"/> rounds that cell must also reach the colony; after
        /// that the first cell that passed is taken. Measured in columns, so a colony in the
        /// basement or under a plateau gets the landing above it, then landings around that.
        /// </summary>
        public static bool TryLandingNearColumn(Map map, ABBandMap bands, IntVec3 anchor, int radius, int grow,
            int rounds, int reachRounds, Predicate<IntVec3> validator, out IntVec3 cell, out bool reached)
        {
            reached = false;
            IntVec3 fallback = IntVec3.Invalid;
            int width = map.Size.x;
            int height = bands.bandHeight;
            int slot = bands.Slot;
            int ax = anchor.x;
            int az = LocalZ(bands, anchor);
            for (int round = 0; round < rounds; round++)
            {
                int r = radius + round * grow;
                IntVec3 found = IntVec3.Invalid;
                for (int k = 0; k < 20; k++)
                {
                    int dx = Rand.RangeInclusive(-r, r);
                    int dz = Rand.RangeInclusive(-r, r);
                    int x = ax + dx;
                    int localZ = az + dz;
                    if ((long)dx * dx + (long)dz * dz > (long)r * r
                        || x < 0 || x >= width || localZ < 0 || localZ >= height)
                    {
                        continue;
                    }
                    IntVec3 c = new IntVec3(x, 0, HitBand(map, bands, x, localZ) * slot + localZ);
                    if (!IsWallTop(map, c) && (validator == null || validator(c)))
                    {
                        found = c;
                        break;
                    }
                }
                if (!found.IsValid)
                {
                    continue;
                }
                if (round >= reachRounds)
                {
                    cell = fallback.IsValid ? fallback : found;
                    return true;
                }
                if (map.reachability.CanReachColony(found))
                {
                    cell = found;
                    reached = true;
                    return true;
                }
                if (!fallback.IsValid)
                {
                    fallback = found;
                }
            }
            cell = fallback;
            return fallback.IsValid;
        }

        /// <summary>Find a reachable landing at the requested cell, near its column, or anywhere.
        /// Failed reach checks are costly, so limit the searches to 30 near and 50 anywhere.</summary>
        internal static bool TryFindColonyLanding(Map map, ABBandMap bands, IntVec3 cell,
            Predicate<IntVec3> validator, string what, out IntVec3 result)
        {
            if (cell.IsValid && cell.InBounds(map) && validator(cell) && map.reachability.CanReachColony(cell))
            {
                result = cell;
                return true;
            }
            if (cell.IsValid && cell.InBounds(map)
                && TryLandingNearColumn(map, bands, cell, 6, 2, 30, 30, validator, out result, out bool reachedNear)
                && reachedNear)
            {
                ABLog.Dev(what + " moved to a landing the colony can reach, near its column: " + cell + " -> " + result + ".");
                return true;
            }
            if (TryRandomLanding(map, bands, validator, 300, ReachChecks, out result, out bool reachedAnywhere)
                && reachedAnywhere)
            {
                ABLog.Dev(what + " moved to a landing the colony can reach: " + cell + " -> " + result + ".");
                return true;
            }
            result = IntVec3.Invalid;
            return false;
        }

        /// <summary>For callers that require a cell, prefer a reachable landing, then any legal
        /// ground-floor landing. Keep the requested cell when neither search succeeds.</summary>
        public static IntVec3 EnsureColonyLanding(Map map, ABBandMap bands, IntVec3 cell, Predicate<IntVec3> validator,
            string what)
        {
            if (TryFindColonyLanding(map, bands, cell, validator, what, out IntVec3 result))
            {
                return result;
            }
            if (cell.IsValid && cell.InBounds(map) && bands.BandOf(cell) == bands.surfaceBand && validator(cell))
            {
                return cell;
            }
            if (TryRandomGroundLanding(map, bands, validator, 300, out result))
            {
                ABLog.Dev(what + ": no reachable landing; using a ground-floor landing: " + cell + " -> " + result + ".");
                return result;
            }
            return cell;
        }

        /// <summary>The cells a mech cluster at <paramref name="center"/> covers: its buildings'
        /// rect, stretched to take in its mechs' cells (which can lie outside it).</summary>
        public static CellRect ClusterRect(MechClusterSketch sketch, IntVec3 center)
        {
            CellRect r = sketch.buildingsSketch != null && sketch.buildingsSketch.Entities.Count > 0
                ? sketch.buildingsSketch.OccupiedRect.MovedBy(center)
                : CellRect.SingleCell(center);
            if (sketch.pawns != null)
            {
                for (int i = 0; i < sketch.pawns.Count; i++)
                {
                    r = r.Encapsulate(sketch.pawns[i].position + center);
                }
            }
            return r;
        }

        internal static ABBandMap ClusterBands(Map map)
        {
            ABBandMap bands = ABBands.CompOf(map);
            return bands != null && bands.Banded && !ABRandomFloors.Generating(map) ? bands : null;
        }

        private sealed class ClusterPlacement
        {
            private readonly Map map;
            private readonly ABBandMap bands;
            private readonly MechClusterSketch sketch;
            private readonly CellRect footprint;
            private readonly ThingDef pod;

            internal ClusterPlacement(Map map, ABBandMap bands, MechClusterSketch sketch, bool dropInPods)
            {
                this.map = map;
                this.bands = bands;
                this.sketch = sketch;
                footprint = ClusterRect(sketch, IntVec3.Zero);
                if (dropInPods && ABPodDescent.BandsWithSky(map) != null)
                {
                    pod = Faction.OfMechanoids.def.dropPodIncoming ?? ThingDefOf.DropPodIncoming;
                }
            }

            private bool PodKeepsPosition(IntVec3 cell, Rot4 rotation) =>
                pod == null || ABPodDescent.CanLandAt(map, bands, cell, pod.rotatable ? rotation : Rot4.North,
                    pod.size, pod.skyfaller.hitRoof);

            internal float Score(IntVec3 center)
            {
                CellRect occupied = footprint.MovedBy(center);
                if (!center.InBounds(map) || bands.InGutter(center)
                    || bands.BandOf(center) != bands.BandOf(occupied.CenterCell)
                    || !FootprintIsLanding(map, bands, occupied)
                    || sketch.buildingsSketch.IsSpawningBlocked(map, center, Faction.OfMechanoids))
                {
                    return -1f;
                }
                foreach (SketchEntity entity in sketch.buildingsSketch.Entities)
                {
                    if (entity is SketchThing thing && !PodKeepsPosition(center + thing.pos, thing.rot))
                    {
                        return -1f;
                    }
                    foreach (IntVec3 cell in entity.OccupiedRect)
                    {
                        // The vanilla callback offsets the occupied rect by the entity's spawn cell.
                        if (BlocksSkyfallers(map, cell + center) || BlocksSkyfallers(map, cell + center + entity.pos))
                        {
                            return -1f;
                        }
                    }
                }
                if (sketch.pawns != null)
                {
                    foreach (MechClusterSketch.Mech mech in sketch.pawns)
                    {
                        IntVec3 cell = mech.position + center;
                        if (!cell.Standable(map) || !PodKeepsPosition(cell, Rot4.North))
                        {
                            return -1f;
                        }
                        foreach (SketchEntity entity in sketch.buildingsSketch.Entities)
                        {
                            if (entity is SketchThing thing && thing.def.passability == Traversability.Impassable
                                && entity.OccupiedRect.Contains(mech.position))
                            {
                                return -1f;
                            }
                        }
                    }
                }
                return MechClusterUtility.GetClusterPositionScore(center, map, sketch);
            }

            internal IntVec3 Find()
            {
                IntVec3 best = IntVec3.Invalid;
                float bestScore = -1f;
                for (int i = 0; i < 200; i++)
                {
                    int x = Rand.Range(0, map.Size.x);
                    int localZ = Rand.Range(0, bands.bandHeight);
                    IntVec3 center = new IntVec3(x, 0, HitBand(map, bands, x, localZ) * bands.Slot + localZ);
                    float score = Score(center);
                    if (score >= 0f && score > bestScore)
                    {
                        best = center;
                        bestScore = score;
                        if (score >= 100f)
                        {
                            return best;
                        }
                    }
                }
                return best.IsValid ? best : FindExhaustive();
            }

            private IntVec3 FindExhaustive()
            {
                int lastBand = SkyFloorsLand(map) ? bands.bandCount - 1 : bands.surfaceBand;
                for (int band = bands.surfaceBand; band <= lastBand; band++)
                {
                    CellRect floor = bands.RectOfBand(band);
                    int minZ = Math.Max(floor.minZ, floor.minZ - footprint.minZ);
                    int maxZ = Math.Min(floor.maxZ, floor.maxZ - footprint.maxZ);
                    int minX = Math.Max(floor.minX, floor.minX - footprint.minX);
                    int maxX = Math.Min(floor.maxX, floor.maxX - footprint.maxX);
                    for (int z = minZ; z <= maxZ; z++)
                    {
                        for (int x = minX; x <= maxX; x++)
                        {
                            IntVec3 center = new IntVec3(x, 0, z);
                            if (Score(center) >= 0f)
                            {
                                return center;
                            }
                        }
                    }
                }
                return IntVec3.Invalid;
            }
        }

        internal static IntVec3 FitCluster(Map map, ABBandMap bands, MechClusterSketch sketch, IntVec3 center,
            bool dropInPods, bool nearRequestedCenter)
        {
            if (Faction.OfMechanoids == null || sketch?.buildingsSketch == null)
            {
                return IntVec3.Invalid;
            }

            var placement = new ClusterPlacement(map, bands, sketch, dropInPods);
            if (placement.Score(center) >= 0f)
            {
                return center;
            }
            if (nearRequestedCenter && center.InBounds(map))
            {
                IntVec3 landing = Resolve(map, bands, center);
                bool Fits(IntVec3 c) => placement.Score(c) >= 0f;
                if (Fits(landing))
                {
                    return landing;
                }
                if (TryLandingNearColumn(map, bands, landing, 4, 2, 15, 0, Fits, out IntVec3 near, out _))
                {
                    return near;
                }
            }
            return placement.Find();
        }

        private static bool BlocksSkyfallers(Map map, IntVec3 cell)
        {
            if (!cell.InBounds(map))
            {
                return false;
            }
            List<Thing> things = cell.GetThingList(map);
            for (int i = 0; i < things.Count; i++)
            {
                if (things[i].def.preventSkyfallersLandingOn)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// The backstop's test: true when an incoming skyfaller at <paramref name="c"/> could
        /// not have fallen there. That is a cell in the basement or a gap, on open air or a wall
        /// top, under a floor or wall top that stops drops, or (with sky floors off) on any floor
        /// but the ground. A cell with open sky above is kept even where the gates would not have
        /// chosen it, such as a ship landing beacon zone on a bare rooftop.
        /// </summary>
        public static bool CannotFallTo(Map map, ABBandMap bands, IntVec3 c)
        {
            if (!c.InBounds(map))
            {
                return false;
            }
            if (bands.InGutter(c))
            {
                return true;
            }
            int band = bands.BandOf(c);
            if (band < bands.surfaceBand)
            {
                return true;
            }
            if (band > bands.surfaceBand)
            {
                TerrainDef terrain = map.terrainGrid.TerrainAt(c);
                if (!SkyFloorsLand(map) || terrain == ABDefOf.AB_OpenAir || terrain == ABDefOf.AB_WallTop)
                {
                    return true;
                }
            }
            return !ClearAbove(map, bands, c);
        }

        /// <summary>True when any cell of the footprint is a wall top or lies under one.</summary>
        public static bool FootprintMeetsWallTop(Map map, ABBandMap bands, CellRect r)
        {
            foreach (IntVec3 c in r)
            {
                if (c.InBounds(map) && !bands.InGutter(c) && IsWallTop(map, Resolve(map, bands, c)))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>True when part of the footprint is off the map, in a gap or on another floor
        /// than <paramref name="loc"/>.</summary>
        public static bool FootprintLeavesFloor(Map map, ABBandMap bands, IntVec3 loc, CellRect r)
        {
            if (!loc.InBounds(map))
            {
                return false;
            }
            int band = bands.BandOf(loc);
            foreach (IntVec3 c in r)
            {
                if (!c.InBounds(map) || bands.InGutter(c) || bands.BandOf(c) != band)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool FootprintFits(Map map, ABBandMap bands, IntVec3 x, Rot4 rot, IntVec2 size,
            bool standable)
        {
            if (!x.InBounds(map) || bands.InGutter(x))
            {
                return false;
            }
            int floor = bands.BandOf(x);
            foreach (IntVec3 cell in GenAdj.OccupiedRect(x, rot, size))
            {
                if (!cell.InBounds(map) || bands.InGutter(cell) || bands.BandOf(cell) != floor
                    || !IsLanding(map, bands, cell))
                {
                    return false;
                }
                if (standable ? !cell.Standable(map) : BlocksSkyfallers(map, cell))
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Where the backstop moves a skyfaller whose callers did not check its cell: the landing
        /// in this cell's column, or a standable landing near it on the same floor, a standable
        /// ground-floor cell near the column, or any standable landing on the map. If no
        /// standable footprint exists, any footprint of landings on one floor that nothing
        /// blocks. Every cell of the footprint must be a landing on one floor, so no part rests
        /// on a wall top or falls into the wall below. False when there is no such footprint.
        /// </summary>
        public static bool TryResolveLanding(Map map, ABBandMap bands, IntVec3 c, Rot4 rot, IntVec2 size,
            out IntVec3 result)
        {
            result = IntVec3.Invalid;
            IntVec2 rotated = rot.IsHorizontal ? new IntVec2(size.z, size.x) : size;
            if (rotated.x > map.Size.x || rotated.z > bands.bandHeight)
            {
                return false;
            }
            IntVec3 r = Resolve(map, bands, c);
            int band = bands.BandOf(r);
            for (int pass = 0; pass < 2; pass++)
            {
                bool standable = pass == 0;
                bool Fits(IntVec3 x) => FootprintFits(map, bands, x, rot, size, standable);
                if (Fits(r))
                {
                    result = r;
                    return true;
                }
                if (CellFinder.TryFindRandomCellNear(r, map, 8, x => bands.BandOf(x) == band && Fits(x),
                    out result))
                {
                    return true;
                }
                if (ABBandSafety.TryFindSurfaceCell(map, bands, r, standable, out result) && Fits(result))
                {
                    return true;
                }
                if (CellFinder.TryFindRandomCell(map, Fits, out result))
                {
                    return true;
                }
            }
            result = IntVec3.Invalid;
            return false;
        }

        /// <summary>A standable cell to put a refused skyfaller's contents on: a standable
        /// landing near the column, any standable landing, or a standable ground-floor cell.
        /// Never a wall top, which is impassable.</summary>
        public static bool TryFindDeliveryCell(Map map, ABBandMap bands, IntVec3 c, out IntVec3 result)
        {
            IntVec3 r = Resolve(map, bands, c);
            int band = bands.BandOf(r);
            bool Ok(IntVec3 x) => x.InBounds(map) && IsLanding(map, bands, x) && x.Standable(map);
            if (CellFinder.TryFindRandomCellNear(r, map, 8, x => bands.BandOf(x) == band && Ok(x), out result)
                || CellFinder.TryFindRandomCell(map, Ok, out result))
            {
                return true;
            }
            return ABBandSafety.TryFindSurfaceCell(map, bands, r, true, out result);
        }

        /// <summary>
        /// Takes a refused skyfaller's contents out and puts them near <paramref name="cell"/>,
        /// as an impact would. A pod's contents are its active transporter, which opens there
        /// as usual. Anything that cannot be placed is reported and destroyed.
        /// </summary>
        public static void DeliverContents(Skyfaller skyfaller, Map map, IntVec3 cell)
        {
            ThingOwner inner = skyfaller.innerContainer;
            if (inner == null)
            {
                return;
            }
            for (int i = inner.Count - 1; i >= 0; i--)
            {
                Thing thing = inner[i];
                if (!GenPlace.TryPlaceThing(thing, cell, map, ThingPlaceMode.Near))
                {
                    Log.Warning(ABLog.Tag + " V2: could not place " + thing.ToStringSafe() + " from "
                        + skyfaller.def.defName + " near " + cell + "; destroyed.");
                    if (inner.Contains(thing))
                    {
                        inner.Remove(thing);
                    }
                    if (!thing.Destroyed)
                    {
                        thing.Destroy();
                    }
                }
            }
        }
    }

    /// <summary>G1: `IsGoodDropSpot` and every finder built on it accept only landings.</summary>
    [HarmonyPatch(typeof(DropCellFinder), nameof(DropCellFinder.CanPhysicallyDropInto))]
    internal static class Patch_DropCellFinder_ABCanPhysicallyDropInto
    {
        private static void Postfix(ref bool __result, IntVec3 c, Map map, bool canRoofPunch)
        {
            if (!__result)
            {
                return;
            }
            try
            {
                ABBandMap bands = ABBands.CompOf(map);
                if (bands != null && bands.Banded)
                {
                    __result = ABPodDescent.BandsWithSky(map) != null
                        ? ABPodDescent.IsLanding(map, bands, c, canRoofPunch)
                        : ABSkyLanding.IsLanding(map, bands, c);
                }
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: drop landing check threw; using vanilla's answer: " + e, 661120401);
            }
        }
    }

    /// <summary>G2: a skyfaller or shuttle footprint must be all landings, on one floor.</summary>
    [HarmonyPatch(typeof(DropCellFinder), nameof(DropCellFinder.SkyfallerCanLandAt))]
    internal static class Patch_DropCellFinder_ABSkyfallerCanLandAt
    {
        private static void Postfix(ref bool __result, IntVec3 c, Map map, IntVec2 size)
        {
            if (!__result)
            {
                return;
            }
            try
            {
                ABBandMap bands = ABBands.CompOf(map);
                if (bands != null && bands.Banded
                    && !ABSkyLanding.FootprintIsLanding(map, bands, GenAdj.OccupiedRect(c, Rot4.North, size)))
                {
                    __result = false;
                }
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: skyfaller footprint check threw; using vanilla's answer: " + e,
                    661120402);
            }
        }
    }

    /// <summary>
    /// G3: meteorites, ship chunks, the warped obelisk, volcanic debris and orbital debris
    /// (and mods that use `TryFindSkyfallerCell`) land only where the whole footprint is a
    /// landing on one floor. A "near" search whose radius covers the whole map (ship chunks
    /// search 999999 cells around the map centre, 20 tries over the whole stack) becomes the
    /// random not-edge search instead, which gets 1000 tries. The random search picks a
    /// uniform column and lands it by the ray cast (`ABRandomFloors.ColumnPick`), so a small
    /// plateau gets a plateau-sized share of meteorites, not a whole floor's.
    /// </summary>
    [HarmonyPatch(typeof(CellFinderLoose), nameof(CellFinderLoose.TryFindSkyfallerCell))]
    internal static class Patch_CellFinderLoose_ABSkyfallerCell
    {
        private static void Prefix(ThingDef skyfaller, Map map, ref int nearLocMaxDist,
            ref Predicate<IntVec3> extraValidator, out bool __state)
        {
            __state = false;
            try
            {
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded || skyfaller == null || ABRandomFloors.Generating(map))
                {
                    return;
                }
                if (nearLocMaxDist >= map.Size.x)
                {
                    nearLocMaxDist = -1;
                }
                if (nearLocMaxDist <= 0 && !ABRandomFloors.ColumnPick)
                {
                    ABRandomFloors.ColumnPick = true;
                    __state = true;
                }
                Predicate<IntVec3> inner = extraValidator;
                IntVec2 size = skyfaller.size;
                extraValidator = x => ABSkyLanding.FootprintIsLanding(map, bands, GenAdj.OccupiedRect(x, Rot4.North, size))
                    && (inner == null || inner(x));
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: skyfaller cell gate threw; using vanilla's search: " + e, 661120403);
            }
        }

        private static void Finalizer(bool __state)
        {
            if (__state)
            {
                ABRandomFloors.ColumnPick = false;
            }
        }
    }

    /// <summary>G4: the player's shuttle targeter, permit shuttles and shuttles dropped by
    /// transporters refuse a footprint that is not all landings on one floor, and say
    /// why.</summary>
    [HarmonyPatch(typeof(RoyalTitlePermitWorker_CallShuttle), nameof(RoyalTitlePermitWorker_CallShuttle.ShuttleCanLandHere))]
    internal static class Patch_CallShuttle_ABShuttleCanLandHere
    {
        private static void Postfix(LocalTargetInfo target, Map map, ThingDef shuttleDef, Rot4? rot,
            ref AcceptanceReport __result)
        {
            if (!__result.Accepted || map == null || !target.IsValid)
            {
                return;
            }
            try
            {
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded)
                {
                    return;
                }
                ThingDef def = shuttleDef ?? ThingDefOf.Shuttle;
                CellRect rect = GenAdj.OccupiedRect(target.Cell, rot ?? def.defaultPlacingRot, def.size);
                if (ABSkyLanding.FootprintIsLanding(map, bands, rect))
                {
                    return;
                }
                bool covered = false;
                foreach (IntVec3 c in rect)
                {
                    if (c.InBounds(map) && !bands.InGutter(c) && !ABSkyLanding.ClearAbove(map, bands, c))
                    {
                        covered = true;
                        break;
                    }
                }
                __result = new AcceptanceReport("ShuttleCannotLand".Translate() + ": "
                    + (covered ? "AB_ShuttleBlockedAbove" : "AB_ShuttleNoLanding").Translate());
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: shuttle landing check threw; using vanilla's answer: " + e, 661120404);
            }
        }
    }

    /// <summary>R1: a drop aimed at a point (transport pods, `DropThingsNear`, specific-location
    /// raids, quest and reward drops) searches around the landing in that point's column. Aimed
    /// under a plateau it lands on the plateau; aimed at a basement colonist it lands on the
    /// ground above. The 8-argument overload calls this one.</summary>
    [HarmonyPatch]
    internal static class Patch_DropCellFinder_ABDropSpotNear
    {
        private static MethodBase TargetMethod()
        {
            return AccessTools.Method(typeof(DropCellFinder), nameof(DropCellFinder.TryFindDropSpotNear), new[]
            {
                typeof(IntVec3), typeof(Map), typeof(IntVec3).MakeByRefType(), typeof(bool), typeof(bool), typeof(int),
                typeof(bool), typeof(IntVec2?), typeof(bool)
            });
        }

        private static void Prefix(ref IntVec3 center, Map map, bool canRoofPunch, IntVec2? size)
        {
            try
            {
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded || !center.IsValid || !center.InBounds(map)
                    || ABRandomFloors.Generating(map))
                {
                    return;
                }
                IntVec3 landing = ABSkyLanding.Resolve(map, bands, center);
                if (ABPodDescent.BandsWithSky(map) != null && ABSkyLanding.SkyFloorsLand(map))
                {
                    IntVec3 podLanding = ABPodDescent.Resolve(map, bands, center, Rot4.North,
                        size ?? IntVec2.One, canRoofPunch);
                    if (podLanding.IsValid && podLanding.GetTerrain(map) != ABDefOf.AB_OpenAir)
                    {
                        landing = podLanding;
                    }
                }
                if (landing != center)
                {
                    ABLog.Dev("Drop centre moved to its column's landing: " + center + " -> " + landing + ".");
                    center = landing;
                }
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: drop centre re-base threw; using the requested centre: " + e, 661120405);
            }
        }
    }

    /// <summary>R2: random drops pick a column and land where it lands, with vanilla's two
    /// conditions in vanilla's order (unroofed first, then roofed allowed). Candidates that
    /// can reach the colony are tried first. Scan the remaining columns before relaxing
    /// the roof rule, so sparse legal open cells still win.</summary>
    [HarmonyPatch(typeof(DropCellFinder), nameof(DropCellFinder.RandomDropSpot))]
    internal static class Patch_DropCellFinder_ABRandomDropSpot
    {
        private static bool Prefix(Map map, bool standableOnly, ref IntVec3 __result)
        {
            try
            {
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded || ABRandomFloors.Generating(map))
                {
                    return true;
                }
                bool hasSky = ABPodDescent.BandsWithSky(map) != null;
                bool Legal(IntVec3 c) => IsLegal(map, bands, c, standableOnly, hasSky);
                bool Unroofed(IntVec3 c) => Legal(c) && !c.Roofed(map);
                var columns = bands.RectOfBand(bands.surfaceBand).Cells;
                _ = ABSkyLanding.TryRandomLanding(map, bands, Unroofed, 1000, ABSkyLanding.ReachChecks, out IntVec3 cell)
                    || TryFindLanding(columns, map, bands, Unroofed, out cell)
                    || ABSkyLanding.TryRandomLanding(map, bands, Legal, 1000, ABSkyLanding.ReachChecks, out cell)
                    || TryFindLanding(columns, map, bands, Legal, out cell);
                __result = cell;
                return false;
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: random drop spot threw; using vanilla's: " + e, 661120406);
                return true;
            }
        }

        internal static bool IsLegal(Map map, ABBandMap bands, IntVec3 cell, bool standableOnly, bool hasSky) =>
            (!standableOnly || cell.Standable(map)) && !cell.GetTerrain(map).IsWater && !cell.Fogged(map)
                && (!hasSky || ABPodDescent.IsLanding(map, bands, cell, true));

        private static bool TryFindLanding(IEnumerable<IntVec3> columns, Map map, ABBandMap bands,
            Predicate<IntVec3> validator, out IntVec3 cell)
        {
            foreach (IntVec3 column in columns)
            {
                IntVec3 landing = ABSkyLanding.Resolve(map, bands, column);
                if (validator(landing))
                {
                    cell = landing;
                    return true;
                }
            }
            cell = IntVec3.Invalid;
            return false;
        }
    }

    [HarmonyPatch(typeof(DropCellFinder), nameof(DropCellFinder.FindSafeLandingSpot))]
    internal static class Patch_DropCellFinder_ABSafeLandingCandidates
    {
        private sealed class Candidates
        {
            private readonly Map map;
            private readonly ABBandMap bands;
            private readonly bool standableOnly;
            private readonly bool hasSky;
            private readonly int columnCount;
            private readonly int stride;
            private readonly List<IntVec3> roofed = new List<IntVec3>();
            private int index;
            private int remaining;

            internal Candidates(Map map, ABBandMap bands, bool standableOnly)
            {
                this.map = map;
                this.bands = bands;
                this.standableOnly = standableOnly;
                hasSky = ABPodDescent.BandsWithSky(map) != null;
                columnCount = remaining = map.Size.x * bands.bandHeight;
                index = Rand.Range(0, columnCount);

                // A coprime stride visits each column once, in a different order for each request.
                stride = Rand.Range(1, columnCount);
                while (Gcd(stride, columnCount) != 1)
                {
                    stride--;
                }
            }

            private static int Gcd(int a, int b)
            {
                while (b != 0)
                {
                    (a, b) = (b, a % b);
                }
                return a;
            }

            internal IntVec3 Next()
            {
                while (remaining > 0)
                {
                    int width = map.Size.x;
                    IntVec3 column = new IntVec3(index % width, 0, index / width);
                    index = (index + stride) % columnCount;
                    remaining--;
                    IntVec3 cell = ABSkyLanding.Resolve(map, bands, column);
                    if (!Patch_DropCellFinder_ABRandomDropSpot.IsLegal(map, bands, cell, standableOnly, hasSky))
                    {
                        continue;
                    }
                    if (!cell.Roofed(map))
                    {
                        return cell;
                    }
                    roofed.Add(cell);
                }

                if (roofed.Count == 0)
                {
                    return IntVec3.Invalid;
                }
                int last = roofed.Count - 1;
                IntVec3 fallback = roofed[last];
                roofed.RemoveAt(last);
                return fallback;
            }
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            // Store the traversal in a vanilla loop local so nested calls have separate searches.
            LocalBuilder candidates = generator.DeclareLocal(typeof(Candidates));
            MethodInfo random = AccessTools.Method(typeof(DropCellFinder), nameof(DropCellFinder.RandomDropSpot));
            MethodInfo next = AccessTools.Method(typeof(Patch_DropCellFinder_ABSafeLandingCandidates), nameof(Next));
            int calls = 0;
            foreach (CodeInstruction instruction in instructions)
            {
                if (instruction.Calls(random))
                {
                    calls++;
                    yield return new CodeInstruction(OpCodes.Ldloca, candidates).MoveLabelsFrom(instruction);
                    instruction.operand = next;
                }
                yield return instruction;
            }
            if (calls != 1)
            {
                throw new InvalidOperationException("Unexpected safe landing candidate loop");
            }
        }

        private static IntVec3 Next(Map map, bool standableOnly, ref Candidates candidates)
        {
            if (candidates == null)
            {
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded || ABRandomFloors.Generating(map))
                {
                    return DropCellFinder.RandomDropSpot(map, standableOnly);
                }
                candidates = new Candidates(map, bands, standableOnly);
            }
            return candidates.Next();
        }
    }

    /// <summary>
    /// R3, the backstop: an incoming skyfaller spawned where nothing could have fallen (the
    /// basement, a gap, open air, under a floor that stops drops), with part of its footprint
    /// off its floor, or with any part of its footprint on or under a wall top, is moved to a
    /// footprint of landings (see `TryResolveLanding`). If none exists on the map it does not
    /// fall: its contents are placed on a standable cell, as an impact would, and the spawn is
    /// skipped. Catches unchecked fallbacks, quest and dev spawns, flying animals and mods that
    /// spawn vanilla skyfallers. Leaving skyfallers, loads and generation are left alone.
    /// </summary>
    [HarmonyPatch(typeof(GenSpawn), nameof(GenSpawn.Spawn), new Type[]
    {
        typeof(Thing), typeof(IntVec3), typeof(Map), typeof(Rot4), typeof(WipeMode), typeof(bool), typeof(bool)
    })]
    internal static class Patch_GenSpawn_ABSkyfallerLanding
    {
        private static bool Prefix(Thing newThing, ref IntVec3 loc, Map map, Rot4 rot, bool respawningAfterLoad,
            ref Thing __result)
        {
            if (respawningAfterLoad || !(newThing is Skyfaller) || map == null)
            {
                return true;
            }
            try
            {
                if (newThing.def.skyfaller == null || newThing.def.skyfaller.reversed
                    || VanillaGravshipCompat.IsLandingStructure(newThing))
                {
                    return true;
                }
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded || ABRandomFloors.Generating(map)
                    || (newThing is DropPodIncoming && ABPodDescent.BandsWithSky(map) != null))
                {
                    return true;
                }
                IntVec2 size = newThing.def.size;
                CellRect rect = GenAdj.OccupiedRect(loc, rot, size);
                if (!ABSkyLanding.CannotFallTo(map, bands, loc)
                    && !ABSkyLanding.FootprintLeavesFloor(map, bands, loc, rect)
                    && !(ABSkyLanding.SkyFloorsLand(map) && ABSkyLanding.FootprintMeetsWallTop(map, bands, rect)))
                {
                    return true;
                }
                if (ABSkyLanding.TryResolveLanding(map, bands, loc, rot, size, out IntVec3 moved))
                {
                    ABLog.Dev("Incoming " + newThing.def.defName + " moved to a landing: " + loc + " -> " + moved + ".");
                    loc = moved;
                    return true;
                }
                if (!ABSkyLanding.TryFindDeliveryCell(map, bands, loc, out IntVec3 drop))
                {
                    Log.Warning(ABLog.Tag + " V2: no landing or standable cell for " + newThing.def.defName
                        + " at " + loc + "; spawning where asked.");
                    return true;
                }
                Log.Message(ABLog.Tag + " V2: no landing fits " + newThing.def.defName + " (" + size.x + "x"
                    + size.z + ") from " + loc + "; it does not fall, its contents are placed near " + drop + ".");
                ABSkyLanding.DeliverContents((Skyfaller)newThing, map, drop);
                if (!newThing.Destroyed)
                {
                    newThing.Destroy();
                }
                __result = newThing;
                return false;
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: skyfaller landing backstop threw; spawning where asked: " + e,
                    661120407);
                return true;
            }
        }
    }

    /// <summary>
    /// Trade drops (trade ships, ransom, royal rewards, quest drops that use the trade spot)
    /// must land where the colony can reach them. A beacon under a plateau, or a building near
    /// a floor's top edge, would otherwise put the goods on a plateau nobody can climb to.
    /// </summary>
    [HarmonyPatch(typeof(DropCellFinder), nameof(DropCellFinder.TradeDropSpot))]
    internal static class Patch_DropCellFinder_ABTradeDropSpot
    {
        private static void Postfix(Map map, ref IntVec3 __result)
        {
            try
            {
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded || ABRandomFloors.Generating(map))
                {
                    return;
                }
                __result = ABSkyLanding.EnsureColonyLanding(map, bands, __result,
                    c => DropCellFinder.IsGoodDropSpot(c, map, false, false), "Trade drop");
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: trade drop reach check threw; using vanilla's spot: " + e, 661120408);
            }
        }
    }

    /// <summary>Quest reward pods: vanilla picks a random cell the colony can reach, but a
    /// cell under a plateau then drops onto the plateau. Keep it to a reachable
    /// landing.</summary>
    [HarmonyPatch(typeof(QuestPart_DropPods), "GetRandomDropSpot")]
    internal static class Patch_QuestPart_DropPods_ABDropSpot
    {
        private static void Postfix(QuestPart_DropPods __instance, ref IntVec3 __result)
        {
            try
            {
                if (__instance.useTradeDropSpot)
                {
                    return; // TradeDropSpot's own patch has already done this
                }
                Map map = __instance.mapParent?.Map;
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded || ABRandomFloors.Generating(map))
                {
                    return;
                }
                bool allowFogged = __instance.allowFogged;
                __result = ABSkyLanding.EnsureColonyLanding(map, bands, __result,
                    c => ABSkyLanding.IsLanding(map, bands, c) && c.Standable(map) && !c.Roofed(map)
                        && (allowFogged || !c.Fogged(map)), "Quest drop");
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: quest drop reach check threw; using vanilla's spot: " + e, 661120409);
            }
        }
    }

    /// <summary>The quest generator stores a drop spot only when it is a legal landing the
    /// colony can reach.</summary>
    [HarmonyPatch(typeof(QuestNode_GetDropSpot), "TryFindDropSpot")]
    internal static class Patch_QuestNode_GetDropSpot_ABDropSpot
    {
        private static void Postfix(Map map, float minDistFromEdge, ref IntVec3 spawnSpot, ref bool __result)
        {
            if (!__result)
            {
                return;
            }
            try
            {
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded || ABRandomFloors.Generating(map))
                {
                    return;
                }
                __result = ABSkyLanding.TryFindColonyLanding(map, bands, spawnSpot,
                    c => ABSkyLanding.IsLanding(map, bands, c) && c.Standable(map) && !c.Roofed(map)
                        && !c.Fogged(map) && c.DistanceToEdge(map) >= minDistFromEdge,
                    "Quest drop spot", out spawnSpot);
            }
            catch (Exception e)
            {
                __result = false;
                spawnSpot = IntVec3.Invalid;
                Log.ErrorOnce(ABLog.Tag + " V2: quest drop spot reach check threw: " + e, 661120410);
            }
        }
    }

    /// <summary>
    /// Centre-drop raids (and mech clusters that drop close to the colony) aim at a random
    /// colonist and drop near them. For a colony in the basement or under a plateau every
    /// cell near the colonists fails the landing gate, and vanilla gives up after 300 rounds
    /// (the raid then switches to an edge drop, or the pods fall at a random cell). When that
    /// happens, retry from the landing above the colonist (or colony building): columns near
    /// it, landed by the ray cast, reachable from the colony first, then any. Mech clusters
    /// (no close walk) skip the reach checks.
    /// </summary>
    [HarmonyPatch(typeof(DropCellFinder), nameof(DropCellFinder.TryFindRaidDropCenterClose))]
    internal static class Patch_DropCellFinder_ABRaidDropCenterClose
    {
        private const int Rounds = 100;
        private const int ReachRounds = 50;

        private static void Postfix(ref IntVec3 spot, Map map, bool canRoofPunch, bool allowIndoors, bool closeWalk,
            int maxRadius, ref bool __result)
        {
            if (__result)
            {
                return;
            }
            try
            {
                ABBandMap bands = ABBands.CompOf(map);
                Faction faction = map?.ParentFaction;
                if (bands == null || !bands.Banded || faction == null || ABRandomFloors.Generating(map))
                {
                    return;
                }
                IntVec3 anchor;
                List<Pawn> pawns = map.mapPawns.FreeHumanlikesSpawnedOfFaction(faction);
                if (pawns.Count > 0)
                {
                    anchor = pawns.RandomElement().Position;
                }
                else if (faction == Faction.OfPlayer && map.listerBuildings.allBuildingsColonist.Count > 0)
                {
                    anchor = map.listerBuildings.allBuildingsColonist.RandomElement().Position;
                }
                else
                {
                    return;
                }
                Predicate<IntVec3> ok = c => DropCellFinder.CanPhysicallyDropInto(c, map, canRoofPunch, allowIndoors)
                    && !c.Fogged(map) && c.Standable(map);
                if (ABSkyLanding.TryLandingNearColumn(map, bands, anchor, maxRadius >= 0 ? maxRadius : 10, maxRadius >= 0 ? 0 : 1, Rounds,
                        closeWalk ? ReachRounds : 0, ok, out IntVec3 found, out bool reached))
                {
                    ABLog.Dev("Raid drop centre above the colony: " + anchor + " -> " + found
                        + (reached ? " (reachable)." : " (no reachable cell found)."));
                    spot = found;
                    __result = true;
                }
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: raid drop centre retry threw; using vanilla's answer: " + e, 661120411);
            }
        }
    }

    [HarmonyPatch(typeof(MechClusterUtility), nameof(MechClusterUtility.FindClusterPosition))]
    internal static class Patch_MechClusterUtility_ABFindClusterPosition
    {
        private static void Postfix(Map map, MechClusterSketch sketch, ref IntVec3 __result)
        {
            ABBandMap bands = ABSkyLanding.ClusterBands(map);
            if (bands != null)
            {
                __result = ABSkyLanding.FitCluster(map, bands, sketch, __result,
                    dropInPods: true, nearRequestedCenter: false);
            }
        }
    }

    [HarmonyPatch(typeof(MechClusterUtility), nameof(MechClusterUtility.SpawnCluster))]
    internal static class Patch_MechClusterUtility_ABSpawnCluster
    {
        private static bool Prefix(ref IntVec3 center, Map map, MechClusterSketch sketch, bool dropInPods,
            ref List<Thing> __result)
        {
            ABBandMap bands = ABSkyLanding.ClusterBands(map);
            if (bands == null)
            {
                return true;
            }
            // An invalid center from FindClusterPosition already represents an exhausted search.
            if (center.IsValid)
            {
                center = ABSkyLanding.FitCluster(map, bands, sketch, center, dropInPods, nearRequestedCenter: true);
                if (center.IsValid)
                {
                    return true;
                }
            }
            __result = new List<Thing>();
            return false;
        }
    }

    [HarmonyPatch(typeof(PawnsArrivalModeWorker_ClusterDrop), nameof(PawnsArrivalModeWorker_ClusterDrop.TryResolveRaidSpawnCenter))]
    internal static class Patch_ClusterDrop_ABResolve
    {
        private static bool Prefix(IncidentParms parms, ref bool __result)
        {
            if (!parms.spawnCenter.IsValid || !(parms.target is Map map) || ABSkyLanding.ClusterBands(map) is not ABBandMap bands)
            {
                return true;
            }
            parms.spawnCenter = ABSkyLanding.FitCluster(map, bands, parms.mechClusterSketch, parms.spawnCenter,
                dropInPods: true, nearRequestedCenter: true);
            parms.spawnRotation = Rot4.Random;
            __result = parms.spawnCenter.IsValid;
            return false;
        }

        private static void Postfix(IncidentParms parms, ref bool __result)
        {
            if (parms.target is Map map && ABSkyLanding.ClusterBands(map) != null)
            {
                __result &= parms.spawnCenter.IsValid;
            }
        }
    }

    [HarmonyPatch(typeof(QuestPart_MechCluster), nameof(QuestPart_MechCluster.Notify_QuestSignalReceived))]
    internal static class Patch_QuestPart_MechCluster_ABSpawn
    {
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            var code = new List<CodeInstruction>(instructions);
            MethodInfo spawn = AccessTools.Method(typeof(MechClusterUtility), nameof(MechClusterUtility.SpawnCluster));
            int call = code.FindIndex(instruction => instruction.Calls(spawn));
            if (call < 0 || code[call + 1].opcode != OpCodes.Pop || code[code.Count - 1].opcode != OpCodes.Ret)
            {
                throw new InvalidOperationException("Unexpected quest mech cluster spawn path");
            }

            Label done = generator.DefineLabel();
            code[code.Count - 1].labels.Add(done);
            code[call + 1] = new CodeInstruction(OpCodes.Brfalse, done).MoveLabelsFrom(code[call + 1]);
            code[call].operand = AccessTools.Method(typeof(Patch_QuestPart_MechCluster_ABSpawn), nameof(Spawn));
            code.InsertRange(call, new[]
            {
                new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(code[call]),
                new CodeInstruction(OpCodes.Ldflda, AccessTools.Field(typeof(QuestPart_MechCluster), "spawnedClusterPos"))
            });
            return code;
        }

        private static bool Spawn(IntVec3 center, Map map, MechClusterSketch sketch, bool dropInPods,
            bool canAssaultColony, string questTag, ref IntVec3 spawnedCenter)
        {
            ABBandMap bands = ABSkyLanding.ClusterBands(map);
            if (bands != null)
            {
                center = ABSkyLanding.FitCluster(map, bands, sketch, center, dropInPods, nearRequestedCenter: true);
            }
            if (!center.IsValid || MechClusterUtility.SpawnCluster(center, map, sketch, dropInPods, canAssaultColony, questTag).Count == 0)
            {
                spawnedCenter = IntVec3.Invalid;
                return false;
            }
            spawnedCenter = center;
            return true;
        }
    }

    [HarmonyPatch(typeof(Verb_MechCluster), "TryCastShot")]
    internal static class Patch_Verb_MechCluster_ABSpawn
    {
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            var code = new List<CodeInstruction>(instructions);
            MethodInfo spawn = AccessTools.Method(typeof(MechClusterUtility), nameof(MechClusterUtility.SpawnCluster));
            int call = code.FindIndex(instruction => instruction.Calls(spawn));
            if (call < 0 || code[call + 1].opcode != OpCodes.Pop)
            {
                throw new InvalidOperationException("Unexpected mech cluster verb spawn path");
            }

            Label failed = generator.DefineLabel();
            code[call + 1] = new CodeInstruction(OpCodes.Callvirt, AccessTools.PropertyGetter(typeof(List<Thing>), nameof(List<Thing>.Count)))
                .MoveLabelsFrom(code[call + 1]);
            code.Insert(call + 2, new CodeInstruction(OpCodes.Brfalse, failed));
            code.Add(new CodeInstruction(OpCodes.Ldc_I4_0).WithLabels(failed));
            code.Add(new CodeInstruction(OpCodes.Ret));
            return code;
        }
    }
}

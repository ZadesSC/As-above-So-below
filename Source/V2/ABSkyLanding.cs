using System;
using System.Collections.Generic;
using System.Reflection;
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
    /// lets it pass when its cell is open air, a wall top, or a bare rooftop (rooftop terrain
    /// with no floor laid and nothing built on it). The first floor that does not let it pass
    /// is where it lands, and the ground floor always stops it, so nothing lands in the
    /// basement or a gap. Incoming pods use ABPodDescent for the actual roof layers. A thin
    /// bare roof can be punched through with the caller's permission, while a finished
    /// floor or a roof the pod cannot cross stops the descent.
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

        /// <summary>Rooftop terrain: the top side of a roof on the floor below. Every rooftop
        /// terrain goes here (a thin-rock rooftop, #68, would join this test).</summary>
        public static bool IsRooftopTerrain(TerrainDef t)
        {
            return t != null && t == ABDefOf.AB_RoofSurface;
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
            TerrainDef t = map.terrainGrid.TerrainAt(c);
            return t == ABDefOf.AB_OpenAir || t == ABDefOf.AB_WallTop || IsBareRooftop(map, c, t);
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
                if (!Passes(map, new IntVec3(x, 0, band * slot + localZ)))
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
        /// basement or a gap. Always true on a map that is not banded.</summary>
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
            return band >= bands.surfaceBand && HitBand(map, bands, c.x, c.z % bands.Slot) == band;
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
                if (!Passes(map, new IntVec3(c.x, 0, band * slot + localZ)))
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>The landing in this cell's column. Works for basement, gap, open-air and
        /// covered cells; never returns a basement or gap cell.</summary>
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
                if (validator != null && !validator(c))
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
                    if (validator == null || validator(c))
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

        /// <summary>
        /// For drops meant for the colony (trade goods, quest rewards): <paramref name="cell"/> if
        /// it is a landing the colony can reach. Otherwise a reachable landing near its column,
        /// then a reachable landing anywhere, then any ground-floor landing, all passing
        /// <paramref name="validator"/>. Keeps <paramref name="cell"/> when nothing qualifies.
        /// `CanReachColony` is slow when it fails, so the reach checks are capped (30 near, 50
        /// anywhere).
        /// </summary>
        public static IntVec3 EnsureColonyLanding(Map map, ABBandMap bands, IntVec3 cell, Predicate<IntVec3> validator,
            string what)
        {
            if (cell.IsValid && cell.InBounds(map) && validator(cell) && map.reachability.CanReachColony(cell))
            {
                return cell;
            }
            IntVec3 result;
            bool reached;
            if (cell.IsValid && cell.InBounds(map)
                && TryLandingNearColumn(map, bands, cell, 6, 2, 30, 30, validator, out result, out reached) && reached)
            {
                ABLog.Dev(what + " moved to a landing the colony can reach, near its column: " + cell + " -> " + result + ".");
                return result;
            }
            if (TryRandomLanding(map, bands, validator, 300, ReachChecks, out result, out reached) && reached)
            {
                ABLog.Dev(what + " moved to a landing the colony can reach: " + cell + " -> " + result + ".");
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

        internal static bool ClusterCanSpawn(Map map, ABBandMap bands, MechClusterSketch sketch, IntVec3 center)
        {
            if (!center.IsValid || !FootprintIsLanding(map, bands, ClusterRect(sketch, center)))
            {
                return false;
            }
            Sketch buildings = sketch.buildingsSketch;
            if (buildings != null)
            {
                if (buildings.IsSpawningBlocked(map, center, Faction.OfMechanoids))
                {
                    return false;
                }
                foreach (SketchEntity entity in buildings.Entities)
                {
                    foreach (IntVec3 cell in entity.OccupiedRect)
                    {
                        // SpawnCluster's callback also offsets the sketch rect by the entity's world position.
                        if (BlocksSkyfallers(map, cell + center) || BlocksSkyfallers(map, cell + center + entity.pos))
                        {
                            return false;
                        }
                    }
                }
            }
            if (sketch.pawns != null)
            {
                foreach (MechClusterSketch.Mech mech in sketch.pawns)
                {
                    if (!(mech.position + center).Standable(map))
                    {
                        return false;
                    }
                }
            }
            return true;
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

        internal static IntVec3 FindFittedClusterPosition(Map map, ABBandMap bands, MechClusterSketch sketch)
        {
            const int tries = 200;
            IntVec3 best = IntVec3.Invalid;
            float bestScore = float.MinValue;
            int width = map.Size.x;
            int height = bands.bandHeight;
            int slot = bands.Slot;
            for (int pass = 0; pass < 2 && !best.IsValid; pass++)
            {
                for (int i = 0; i < tries; i++)
                {
                    int x = Rand.Range(0, width);
                    int localZ = Rand.Range(0, height);
                    int band = HitBand(map, bands, x, localZ);
                    if (pass == 1 && band != bands.surfaceBand)
                    {
                        continue;
                    }
                    IntVec3 center = new IntVec3(x, 0, band * slot + localZ);
                    if (!ClusterCanSpawn(map, bands, sketch, center))
                    {
                        continue;
                    }
                    float score = MechClusterUtility.GetClusterPositionScore(center, map, sketch);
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
            }
            return best;
        }

        internal static IntVec3 FindGroundClusterFootprint(Map map, ABBandMap bands, MechClusterSketch sketch)
        {
            CellRect floor = bands.RectOfBand(bands.surfaceBand);
            CellRect footprint = ClusterRect(sketch, IntVec3.Zero);
            for (int z = floor.minZ - footprint.minZ; z <= floor.maxZ - footprint.maxZ; z++)
            {
                for (int x = floor.minX - footprint.minX; x <= floor.maxX - footprint.maxX; x++)
                {
                    IntVec3 center = new IntVec3(x, 0, z);
                    if (center.InBounds(map) && ClusterCanSpawn(map, bands, sketch, center)
                        && MechClusterUtility.GetClusterPositionScore(center, map, sketch) >= 0f)
                    {
                        return center;
                    }
                }
            }
            return IntVec3.Invalid;
        }

        /// <summary>
        /// The backstop's test: true when an incoming skyfaller at <paramref name="c"/> could
        /// not have fallen there. That is a cell in the basement or a gap, on open air, under a
        /// floor that stops drops, or (with sky floors off) on any floor but the ground. A cell
        /// with open sky above is kept even where the gates would not have chosen it, such as a
        /// ship landing beacon zone on a bare rooftop.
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
                if (!SkyFloorsLand(map) || map.terrainGrid.TerrainAt(c) == ABDefOf.AB_OpenAir)
                {
                    return true;
                }
            }
            return !ClearAbove(map, bands, c);
        }

        /// <summary>The landing in this cell's column, or a standable landing near it on the
        /// same floor, or a standable ground-floor cell near the column. Used by the backstop,
        /// whose callers did not check the cell.</summary>
        public static IntVec3 ResolveStandable(Map map, ABBandMap bands, IntVec3 c)
        {
            IntVec3 r = Resolve(map, bands, c);
            if (r.Standable(map))
            {
                return r;
            }
            int band = bands.BandOf(r);
            if (CellFinder.TryFindRandomCellNear(r, map, 8,
                    x => bands.BandOf(x) == band && IsLanding(map, bands, x) && x.Standable(map), out IntVec3 near))
            {
                return near;
            }
            if (ABBandSafety.TryFindSurfaceCell(map, bands, r, true, out IntVec3 ground)
                && IsLanding(map, bands, ground))
            {
                return ground;
            }
            return r;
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

    /// <summary>R2: random drops (random-drop raids, resource and refugee pods,
    /// `FindSafeLandingSpot`) pick a column and land where it lands, with vanilla's two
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
                bool Legal(IntVec3 c) => (!standableOnly || c.Standable(map))
                    && !c.GetTerrain(map).IsWater && !c.Fogged(map)
                    && (!hasSky || ABPodDescent.IsLanding(map, bands, c, true));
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

    /// <summary>
    /// R3, the backstop: an incoming skyfaller spawned where nothing could have fallen (the
    /// basement, a gap, open air, under a floor that stops drops) is moved to the landing in
    /// its column, or a standable landing near it. Catches unchecked fallbacks, quest and dev
    /// spawns, flying animals and mods that spawn vanilla skyfallers. Leaving skyfallers,
    /// loads and generation are left alone.
    /// </summary>
    [HarmonyPatch(typeof(GenSpawn), nameof(GenSpawn.Spawn), new Type[]
    {
        typeof(Thing), typeof(IntVec3), typeof(Map), typeof(Rot4), typeof(WipeMode), typeof(bool), typeof(bool)
    })]
    internal static class Patch_GenSpawn_ABSkyfallerLanding
    {
        private static void Prefix(Thing newThing, ref IntVec3 loc, Map map, bool respawningAfterLoad)
        {
            if (respawningAfterLoad || !(newThing is Skyfaller) || map == null)
            {
                return;
            }
            try
            {
                if (newThing.def.skyfaller == null || newThing.def.skyfaller.reversed
                    || VanillaGravshipCompat.IsLandingStructure(newThing))
                {
                    return;
                }
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded || ABRandomFloors.Generating(map)
                    || (newThing is DropPodIncoming && ABPodDescent.BandsWithSky(map) != null)
                    || !ABSkyLanding.CannotFallTo(map, bands, loc))
                {
                    return;
                }
                IntVec3 moved = ABSkyLanding.ResolveStandable(map, bands, loc);
                ABLog.Dev("Incoming " + newThing.def.defName + " moved to a landing: " + loc + " -> " + moved + ".");
                loc = moved;
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: skyfaller landing backstop threw; spawning where asked: " + e,
                    661120407);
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

    /// <summary>The quest generator's drop spot: the same rule as the quest reward
    /// pods.</summary>
    [HarmonyPatch(typeof(QuestNode_GetDropSpot), "TryFindDropSpot")]
    internal static class Patch_QuestNode_GetDropSpot_ABDropSpot
    {
        private static void Postfix(Map map, float minDistFromEdge, ref IntVec3 spawnSpot, bool __result)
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
                spawnSpot = ABSkyLanding.EnsureColonyLanding(map, bands, spawnSpot,
                    c => ABSkyLanding.IsLanding(map, bands, c) && c.Standable(map) && !c.Roofed(map)
                        && !c.Fogged(map) && c.DistanceToEdge(map) >= minDistFromEdge,
                    "Quest drop spot");
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: quest drop spot reach check threw; using vanilla's spot: " + e, 661120410);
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

    /// <summary>
    /// A mech cluster lands whole on one floor. Vanilla scores candidate centres but never
    /// rejects one (the first candidate always beats the starting score), so a cluster could
    /// come down half on a plateau and half over open air, and the spawn backstop would then
    /// split it between two floors. When vanilla's choice does not fit, search again: random
    /// columns landed by the ray cast, keeping the best vanilla score among those whose whole
    /// cluster (buildings and mechs) lands on one floor; then ground-floor centres only.
    /// </summary>
    [HarmonyPatch(typeof(MechClusterUtility), nameof(MechClusterUtility.FindClusterPosition))]
    internal static class Patch_MechClusterUtility_ABFindClusterPosition
    {
        private static void Postfix(Map map, MechClusterSketch sketch, ref IntVec3 __result)
        {
            try
            {
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded || sketch == null || ABRandomFloors.Generating(map)
                    || (ABSkyLanding.ClusterCanSpawn(map, bands, sketch, __result)
                        && MechClusterUtility.GetClusterPositionScore(__result, map, sketch) >= 0f))
                {
                    return;
                }
                IntVec3 best = ABSkyLanding.FindFittedClusterPosition(map, bands, sketch);
                if (!best.IsValid)
                {
                    best = ABSkyLanding.FindGroundClusterFootprint(map, bands, sketch);
                }
                if (best.IsValid)
                {
                    ABLog.Dev("Mech cluster moved so it lands on one floor: " + __result + " -> " + best + ".");
                    __result = best;
                }
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: mech cluster position check threw; using vanilla's: " + e, 661120412);
            }
        }
    }

    /// <summary>
    /// Mech clusters spawned at a given cell (the cluster ability and verb, dev tools, and any
    /// caller that skipped `FindClusterPosition`): the centre moves to its column's landing,
    /// then to a nearby column where the whole cluster fits on one floor. If the nearby
    /// search fails, look across the map, with a final ground-floor footprint search.
    /// </summary>
    [HarmonyPatch(typeof(MechClusterUtility), nameof(MechClusterUtility.SpawnCluster))]
    internal static class Patch_MechClusterUtility_ABSpawnCluster
    {
        private static void Prefix(ref IntVec3 center, Map map, MechClusterSketch sketch)
        {
            try
            {
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded || sketch == null || !center.IsValid || !center.InBounds(map)
                    || ABRandomFloors.Generating(map))
                {
                    return;
                }
                bool Fits(IntVec3 cell) => ABSkyLanding.ClusterCanSpawn(map, bands, sketch, cell)
                    && MechClusterUtility.GetClusterPositionScore(cell, map, sketch) >= 0f;
                if (Fits(center))
                {
                    return;
                }
                IntVec3 landing = ABSkyLanding.Resolve(map, bands, center);
                IntVec3 moved;
                if (Fits(landing))
                {
                    moved = landing;
                }
                else if (!ABSkyLanding.TryLandingNearColumn(map, bands, landing, 4, 2, 15, 0,
                             Fits, out moved, out _))
                {
                    moved = ABSkyLanding.FindFittedClusterPosition(map, bands, sketch);
                    if (!moved.IsValid)
                    {
                        moved = ABSkyLanding.FindGroundClusterFootprint(map, bands, sketch);
                    }
                }
                if (moved.IsValid && moved != center)
                {
                    ABLog.Dev("Mech cluster spawn centre moved to a landing: " + center + " -> " + moved + ".");
                    center = moved;
                }
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: mech cluster spawn re-base threw; spawning where asked: " + e, 661120413);
            }
        }
    }
}

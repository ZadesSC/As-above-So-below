using System;
using System.Reflection;
using HarmonyLib;
using RimWorld;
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
    /// basement or a gap. Whether it may land on a roofed cell there, punch the roof or must
    /// go elsewhere stays with the vanilla caller's own roof rules.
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
    /// skyfaller that skipped them.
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
            return IsRooftopTerrain(map.terrainGrid.TerrainAt(c)) && c.GetFirstBuilding(map) == null;
        }

        /// <summary>True when a drop falls through this sky cell to the floor below.</summary>
        public static bool Passes(Map map, IntVec3 c)
        {
            TerrainDef t = map.terrainGrid.TerrainAt(c);
            if (t == ABDefOf.AB_OpenAir || t == ABDefOf.AB_WallTop)
            {
                return true;
            }
            return IsRooftopTerrain(t) && c.GetFirstBuilding(map) == null;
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
        private static void Postfix(ref bool __result, IntVec3 c, Map map)
        {
            if (!__result)
            {
                return;
            }
            try
            {
                ABBandMap bands = ABBands.CompOf(map);
                if (bands != null && bands.Banded && !ABSkyLanding.IsLanding(map, bands, c))
                {
                    __result = false;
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

        private static void Prefix(ref IntVec3 center, Map map)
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
    /// can reach the colony are tried first. Vanilla runs if neither finds a cell.</summary>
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
                if (ABSkyLanding.TryRandomLanding(map, bands,
                        c => (!standableOnly || c.Standable(map)) && !c.GetTerrain(map).IsWater && !c.Roofed(map)
                            && !c.Fogged(map), 1000, ABSkyLanding.ReachChecks, out IntVec3 cell)
                    || ABSkyLanding.TryRandomLanding(map, bands,
                        c => (!standableOnly || c.Standable(map)) && !c.GetTerrain(map).IsWater && !c.Fogged(map),
                        1000, ABSkyLanding.ReachChecks, out cell))
                {
                    __result = cell;
                    return false;
                }
                return true;
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: random drop spot threw; using vanilla's: " + e, 661120406);
                return true;
            }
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
}

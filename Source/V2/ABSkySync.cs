using System;
using System.Collections.Generic;
using System.Text;
using HarmonyLib;
using RimWorld;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// Roof and edifice changes update derived terrain one band above. Roofs take
    /// priority over unroofed supports. Generated mountain terrain stays independent.
    /// Load replays the requested cells once the saved buildings have respawned.
    /// </summary>
    public static class ABSkySync
    {
        // Skip per-cell sync during structure relocation and the bottom-up band carve.
        internal static bool Suspended;

        /// <summary>Terrains this system may OVERWRITE. Anything else in a cell was put there by the
        /// generator or the player and is left strictly alone.
        ///
        /// AB_MountainTop is deliberately absent even though Resolve can still return it:
        /// a generated ledge is indistinguishable from a derived one by terrain.
        ///
        /// Space is the open tile of a vacuum map, on every floor with another one below it.</summary>
        private static bool IsDerived(TerrainDef t, bool vacuum)
        {
            return t != null
                && (t == ABDefOf.AB_OpenAir
                    || ABBands.IsRooftop(t)
                    || t == ABDefOf.AB_WallTop
                    || (vacuum && t == TerrainDefOf.Space));
        }

        /// <summary>What holds this cell up: its foundation, else the ground under any finish.</summary>
        internal static TerrainDef DerivedLayerAt(TerrainGrid grid, IntVec3 c)
        {
            return grid.FoundationAt(c) ?? grid.UnderTerrainAt(c) ?? grid.TerrainAt(c);
        }

        /// <summary>The layer sync rewrites. Under a foundation that is the hidden terrain, which vanilla
        /// reads to decide whether the foundation can be removed and shows once it is.</summary>
        private static TerrainDef SyncedLayerAt(TerrainGrid grid, IntVec3 c)
        {
            return grid.FoundationAt(c) != null ? grid.BaseTerrainAt(c) : DerivedLayerAt(grid, c);
        }

        /// <summary>True while vanilla destroys a roof. A floor lost that way is destroyed,
        /// so it leaves no materials.</summary>
        internal static bool Collapsing;

        /// <summary>
        /// Write the derived terrain. A finish stays while the cell is still a surface: one kind of
        /// rooftop becoming another. It goes with a rooftop that opens or becomes a bare wall top.
        ///
        /// Take the finish up before SetTerrain, which would clear it without leavings.
        ///
        /// A foundation holds up itself and its finish, so there only the layer beneath changes.
        /// </summary>
        private static void WriteDerived(Map map, IntVec3 target, TerrainDef want)
        {
            TerrainGrid grid = map.terrainGrid;
            bool foundation = grid.FoundationAt(target) != null;
            if (foundation)
            {
                map.mapDrawer.MapMeshDirty(target, MapMeshFlagDefOf.Terrain, regenAdjacentCells: true, regenAdjacentSections: false);
                if (grid.UnderTerrainAt(target) == null)
                {
                    // SetTerrain would clear the filth and snow lying on the foundation.
                    grid.topGrid[map.cellIndices.CellToIndex(target)] = want;
                    ABGravshipMembership.Dirty(map, target);
                    map.events.Notify_TerrainChanged(target);
                    return;
                }
            }
            TerrainDef under = grid.UnderTerrainAt(target);
            if (under != null)
            {
                bool supportLost = ABBands.PassesThrough(want)
                    || (want == ABDefOf.AB_WallTop && ABBands.IsRooftop(under));
                if (foundation || !supportLost)
                {
                    grid.SetUnderTerrain(target, want);
                    return;
                }
                grid.RemoveTopLayer(target, doLeavings: !Collapsing);
            }
            grid.SetTerrain(target, want);
        }

        // ⚠ THE PROTECTED LANDING APRON IS GONE. THIRD AND FINAL SHRINK, AND THE REASON
        // IS THAT EVERY VERSION OF IT PRODUCED THE SAME FIELD REPORT.
        //
        // History, because the direction of travel is the argument: the whole carved apron
        // (two cells wide) was permanent -> "landings cannot be removed".
        // §45 made landings ROOF-BACKED (CarveLanding lays real RoofConstructed on the origin
        // apron and the platform above is DERIVED from it) and shrank protection to a ring of
        // 1 -> "the roof retains an unremovable 4x4 landing near the top of the stairs",
        // which is exactly a 2x2 stair footprint grown by that ring of 1. The residual core
        // was invisible, undocumented in game, and immune to the one tool the player had.
        //
        // There is no protected ring any more. The link's OWN footprint still keeps its
        // platform, for free and by a rule that already existed: Building_ABStairs2 is a
        // Building_Door and therefore an edifice, and Decide never takes ground from under
        // one. Everything outside that footprint is now ordinary roof-backed rooftop:
        // vanilla's remove-roof area on the level below is the trim tool, and it trims all
        // the way in.
        //
        // ⚠ YES, A PLAYER CAN NOW STRAND A PAWN ON A STAIRCASE by removing every roof around
        // it. That is deliberate. Crossing arrives on the footprint mouth even if no
        // neighbour is usable; the pawn simply has
        // nowhere to step. Walling yourself in is a thing RimWorld lets you do, and a
        // predictable rule the player can see and undo beats an invisible one that quietly
        // refuses. Colonists still won't remove a roof under a pawn or building (ABRoofRemoval).

        /// <summary>
        /// The map whose saved things are being respawned right now (Map.FinalizeLoading),
        /// and the cells whose sync was asked for meanwhile.
        ///
        /// ⚠ WHY LOAD MUST WAIT (issue #21, "stacked wall stands on open air after reload").
        /// FinalizeLoading respawns buildings one at a time. Registering a wall requests
        /// sync for its footprint and neighbours (SyncRectFor). So the first wall of a run to
        /// come back re-derives the cells above its NEIGHBOURS while their walls are still
        /// unspawned: each resolves to AB_OpenAir and is written, stripping any floor laid
        /// there. When the neighbour's own wall registers a moment later the cell above is
        /// already protected - a wall stacked on it has respawned too, so its ground can't
        /// be written - and the stacked wall is left standing on open air for good. Which cells
        /// lose depends on spawn order, so it looked random from save to save.
        ///
        /// Deferring keeps exactly the same set of cells and the same rules; it only moves
        /// the work to Map.FinalizeInit, which runs after everything has respawned, so every
        /// resolve sees the finished map. Deduplicated by cell index, which also makes the
        /// load cheaper than the per-building 3x3 storms it replaces.
        /// </summary>
        private static Map deferringMap;

        private static readonly HashSet<int> deferredCells = new HashSet<int>();

        internal static void BeginDeferring(Map map)
        {
            deferringMap = map;
            deferredCells.Clear();
        }

        /// <summary>Replay every sync requested while <paramref name="map"/> was loading.
        /// Safe to call more than once; only the first call after BeginDeferring does work.</summary>
        internal static void FlushDeferred(Map map)
        {
            if (map == null || deferringMap != map)
            {
                return;
            }
            deferringMap = null;
            if (deferredCells.Count == 0)
            {
                return;
            }
            int[] cells = new int[deferredCells.Count];
            deferredCells.CopyTo(cells);
            deferredCells.Clear();
            Array.Sort(cells);
            for (int i = 0; i < cells.Length; i++)
            {
                SyncAbove(map, map.cellIndices.IndexToCell(cells[i]));
            }
        }

        // Keep dressing separate from the load queue. During the carve even a
        // transient replacement must wait until the last dressing scope has closed.
        private static Action<Map, IntVec3> recordDressingChange;

        internal static void DressWithDeferredSync(Map map, ABBandMap bands)
        {
            var cells = new SortedSet<int>();
            void Record(Map source, IntVec3 cell)
            {
                if (source != map || !cell.InBounds(map) || !ABGuard.On(ABGuard.RoofSync))
                {
                    return;
                }
                int band = bands.BandOf(cell);
                if (band > bands.surfaceBand && bands.BandExists(band + 1) && !bands.InGutter(cell))
                {
                    cells.Add(map.cellIndices.CellToIndex(cell));
                }
            }

            var previous = recordDressingChange;
            try
            {
                recordDressingChange = Record;
                ABBandDressing.Dress(map, bands);
            }
            finally
            {
                recordDressingChange = previous;
                // Keep the carve suspended even during replay. Only the recorded
                // indices may bypass suspension, and an active load still owns its queue.
                try
                {
                    foreach (int index in cells)
                    {
                        SyncOrDefer(map, map.cellIndices.IndexToCell(index));
                    }
                }
                catch (Exception e)
                {
                    ABGuard.Disable(ABGuard.RoofSync, e, "V2 sky sync after band dressing");
                }
            }
        }

        /// <summary>Recompute the cell directly above <paramref name="below"/>.</summary>
        public static void SyncAbove(Map map, IntVec3 below)
        {
            if (Suspended)
            {
                recordDressingChange?.Invoke(map, below);
                return;
            }
            SyncOrDefer(map, below);
        }

        private static void SyncOrDefer(Map map, IntVec3 below)
        {
            if (map == null || !ABGuard.On(ABGuard.RoofSync))
            {
                return;
            }
            if (map == deferringMap)
            {
                if (below.InBounds(map))
                {
                    deferredCells.Add(map.cellIndices.CellToIndex(below));
                }
                return;
            }
            ABBandMap bands = ABBands.CompOf(map);
            if (bands == null || !bands.Banded)
            {
                return;
            }
            switch (Decide(map, bands, below, out IntVec3 target, out _, out TerrainDef want, out _))
            {
                case SyncStep.Write:
                    WriteDerived(map, target, want);
                    ABFalling.Settle(map, target);
                    break;
                case SyncStep.Retry:
                    ABPlannedLandings.Of(map)?.RetrySync(target);
                    break;
            }
        }

        /// <summary>Recompute <paramref name="cell"/> itself from the floor below it.</summary>
        internal static void SyncCell(Map map, IntVec3 cell)
        {
            ABBandMap bands = ABBands.CompOf(map);
            if (bands != null && bands.Banded && bands.BandExists(bands.BandOf(cell) - 1))
            {
                SyncAbove(map, bands.Translate(cell, bands.BandOf(cell) - 1));
            }
        }

        private enum SyncStep
        {
            Keep,
            Write,
            Retry,
        }

        /// <summary>What sync does with the cell above <paramref name="below"/>, and why.</summary>
        private static SyncStep Decide(Map map, ABBandMap bands, IntVec3 below, out IntVec3 target,
            out TerrainDef current, out TerrainDef want, out string why)
        {
            target = IntVec3.Invalid;
            current = null;
            want = null;
            int above = bands.BandOf(below) + 1;
            if (!bands.BandExists(above) || bands.InGutter(below))
            {
                why = "no floor above, or the source cell is in the gutter";
                return SyncStep.Keep;
            }
            target = bands.Translate(below, above);
            if (!target.InBounds(map) || bands.InGutter(target))
            {
                why = "target out of bounds or in the gutter";
                return SyncStep.Keep;
            }
            bool vacuum = ABOrbitRules.InVacuum(map);
            if (above <= bands.surfaceBand && !vacuum)
            {
                why = "a ground map's surface and basements are real ground";
                return SyncStep.Keep;
            }

            TerrainGrid grid = map.terrainGrid;
            bool foundation = grid.FoundationAt(target) != null;
            current = SyncedLayerAt(grid, target);
            if (!IsDerived(current, vacuum))
            {
                why = "target terrain is not ours to rewrite (generated ground, or a floor laid on it)";
                return SyncStep.Keep;
            }
            if (above <= bands.surfaceBand && !foundation && current == TerrainDefOf.Space && grid.UnderTerrainAt(target) != null)
            {
                why = "a floor generated straight on Space is the surface's own ground";
                return SyncStep.Keep;
            }
            want = Resolve(map, below, current, vacuum);
            if (want == current)
            {
                why = "already correct";
                return SyncStep.Keep;
            }

            // A roof or a building without a foundation needs the ground it has. The kind of rooftop
            // may change, and a roofed cell may gain ground, but neither loses any. A link footprint
            // is left alone.
            bool roofed = map.roofGrid.RoofAt(target) != null;
            // A frame is an order, not a building: when its ground goes, vanilla cancels it.
            Building edifice = foundation ? null : target.GetEdifice(map);
            if (edifice is Frame)
            {
                edifice = null;
            }
            if (roofed || edifice != null)
            {
                if (!(edifice is Building_ABStairs2)
                    && (ABBands.IsRooftop(current) ? ABBands.IsRooftop(want) : roofed && !ABBands.PassesThrough(want)))
                {
                    why = "under a structure, but the cell only gains ground or changes its kind of rooftop";
                    return SyncStep.Write;
                }
                if (ABBands.IsRooftop(current) && !roofed)
                {
                    why = "a building stands on the target (retried until it has gone)";
                    return SyncStep.Retry;
                }
                // Not under its own ceiling: that room keeps its floor (#371).
                why = "target carries its own structure";
                return SyncStep.Keep;
            }

            // Ground is never dissolved out from under a building. Pawns fall or are moved off, and hold
            // the cell only when there is nowhere for them to go.
            bool opens = ABBands.PassesThrough(want);
            if (!foundation && (opens || (want == ABDefOf.AB_WallTop && ABBands.IsRooftop(current)))
                && (target.GetThingList(map).Exists(t => t.def.category == ThingCategory.Building && !t.def.IsFrame)
                    || !ABFalling.CanClear(map, target, opens)))
            {
                why = "a building, or a pawn with nowhere to go, is on the target (retried until it has gone)";
                return SyncStep.Retry;
            }
            why = "follows the floor below";
            return SyncStep.Write;
        }

        /// <summary>A pawn, building or building frame on an upper cell. Items don't count.</summary>
        internal static Thing RooftopOccupant(Map map, IntVec3 target)
        {
            System.Collections.Generic.List<Thing> things =
                map.thingGrid.ThingsListAtFast(target);
            for (int i = 0; i < things.Count; i++)
            {
                ThingCategory cat = things[i].def.category;
                if (cat == ThingCategory.Pawn || cat == ThingCategory.Building)
                {
                    return things[i];
                }
            }
            return null;
        }

        internal static bool IsRooftopRoof(RoofDef roof)
        {
            return roof != null && (!roof.isNatural || roof == RoofDefOf.RoofRockThin);
        }

        /// <summary>The tile that belongs above <paramref name="below"/>.</summary>
        /// <param name="current">The derived layer now at the target, so a thin rock rooftop
        /// already there keeps its rock.</param>
        internal static TerrainDef Resolve(Map map, IntVec3 below, TerrainDef current, bool vacuum)
        {
            RoofDef roofDef = map.roofGrid.RoofAt(below);
            if (IsRooftopRoof(roofDef))
            {
                if (roofDef != RoofDefOf.RoofRockThin)
                {
                    return ABDefOf.AB_RoofSurface;
                }
                // The rock is chosen once, when the rooftop is written. Mining or building in
                // the column below fires this sync too and must not change it.
                if (ABRockTops.IsThinRockRooftop(current))
                {
                    return current;
                }
                return ABBands.RooftopFor(roofDef, LiveRock(map, below));
            }

            if (roofDef != null)
            {
                return ABSkyBandGen.PregenRoofOver(map, below)
                    ? ABDefOf.AB_RoofSurface
                    : ABRockTops.MountainTopOf(LiveRock(map, below));
            }

            TerrainDef bare = UnroofedTerrain(map, below);
            return vacuum && bare == ABDefOf.AB_OpenAir ? TerrainDefOf.Space : bare;
        }

        // Only roof holders support a stacked wall (#21). Impassability alone would
        // also admit buildings such as nutrient paste dispensers.
        internal static TerrainDef UnroofedTerrain(Map map, IntVec3 below)
        {
            return below.GetEdificeSafe(map)?.def?.holdsRoof == true ? ABDefOf.AB_WallTop : ABDefOf.AB_OpenAir;
        }

        /// <summary>The rock of a top written in play: the rock in the column below, else the
        /// map's default rock.</summary>
        private static ThingDef LiveRock(Map map, IntVec3 below)
        {
            return ABRockTops.RockBelow(map, below) ?? ABRockTops.DefaultRock(map);
        }

        /// <summary>
        /// Derive every cell of a vacuum map from the floor below it. Its floors generate as Space
        /// and live sync only answers changes, so nothing has read the generator's roofs, walls
        /// and rock yet. One pass over the map; cells already right are left as they are.
        /// </summary>
        internal static void SyncVacuumMap(Map map)
        {
            ABBandMap bands = ABBands.CompOf(map);
            if (bands == null || !bands.Banded || !ABOrbitRules.InVacuum(map) || !ABGuard.On(ABGuard.RoofSync))
            {
                return;
            }
            for (int band = 0; bands.BandExists(band + 1); band++)
            {
                foreach (IntVec3 c in bands.RectOfBand(band))
                {
                    SyncAbove(map, c);
                }
            }
        }

        /// <summary>Every cell a multi-cell building covers.</summary>
        public static void SyncAbove(Map map, CellRect rect)
        {
            foreach (IntVec3 c in rect)
            {
                SyncAbove(map, c);
            }
        }

        /// <summary>
        /// Probe support: what sync would do with the cell above <paramref name="below"/>, without
        /// doing it, and the gate that decided it.
        /// </summary>
        internal static string DebugSyncInfo(Map map, IntVec3 below)
        {
            StringBuilder sb = new StringBuilder();
            if (map == null)
            {
                return "no map";
            }
            sb.Append("guard=").Append(ABGuard.On(ABGuard.RoofSync) ? "on" : "OFF")
                .Append(" suspended=").Append(Suspended);
            ABBandMap bands = ABBands.CompOf(map);
            if (bands == null || !bands.Banded)
            {
                return sb.Append(" -> NOT BANDED (sync never runs)").ToString();
            }
            SyncStep step = Decide(map, bands, below, out IntVec3 target, out TerrainDef current,
                out TerrainDef want, out string why);
            sb.Append(" band=").Append(bands.BandOf(below)).Append(" target=").Append(target)
                .Append(" targetTerrain=").Append(current?.defName ?? "none");
            if (current != null)
            {
                sb.Append(" (top: ").Append(map.terrainGrid.TerrainAt(target).defName)
                    .Append(" roof: ").Append(map.roofGrid.RoofAt(target)?.defName ?? "none")
                    .Append(" edifice: ").Append(target.GetEdifice(map)?.def?.defName ?? "none").Append(")");
            }
            return sb.Append(" want=").Append(want?.defName ?? "none").Append(" -> ")
                .Append(step == SyncStep.Write ? "WOULD WRITE: " : step == SyncStep.Retry ? "WAITS: " : "STOP: ")
                .Append(why).ToString();
        }

        internal static CellRect SyncRectFor(Building ed)
        {
            CellRect result = ed.OccupiedRect();
            // Dressing records only the cells whose edifice actually changed.
            if (Suspended || ed.def == null || ed.def.mineable || (ed.def.building != null && ed.def.building.isNaturalRock))
            {
                return result;
            }

            return result.ExpandedBy(1);
        }

    }

    /// <summary>Roofs: built, removed, or collapsed. SetRoof is the single writer for the
    /// roof grid, so one hook covers player roof-building, deconstruction, mining out a
    /// mountain and roof collapse alike.</summary>
    [HarmonyPatch(typeof(RoofGrid), nameof(RoofGrid.SetRoof))]
    public static class Patch_RoofGrid_ABSyncAbove
    {
        private static readonly AccessTools.FieldRef<RoofGrid, Map> MapRef =
            AccessTools.FieldRefAccess<RoofGrid, Map>("map");

        private static void Postfix(RoofGrid __instance, IntVec3 c)
        {
            try
            {
                ABSkySync.SyncAbove(MapRef(__instance), c);
            }
            catch (Exception e)
            {
                ABGuard.Disable(ABGuard.RoofSync, e, "V2 sky roof sync");
            }
        }
    }

    /// <summary>Where vanilla destroys roofs: the step of a collapse that takes the roof away, and a
    /// tornado, which also removes the roofs it cuts off without a collapse.</summary>
    [HarmonyPatch]
    public static class Patch_RoofsDestroyed_ABCollapsing
    {
        private static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(RoofCollapserImmediate), "DropRoofInCellPhaseTwo");
            yield return AccessTools.Method(typeof(Tornado), "DestroyRoofs");
        }

        private static void Prefix(out bool __state)
        {
            __state = ABSkySync.Collapsing;
            ABSkySync.Collapsing = true;
        }

        private static void Finalizer(bool __state)
        {
            ABSkySync.Collapsing = __state;
        }
    }

    /// <summary>Taking up a floor or foundation, by hand or by damage, can bare a tile that sync left
    /// alone while it was covered, and takes the ground from under the pawns on it.</summary>
    [HarmonyPatch]
    public static class Patch_TerrainGrid_ABSyncBared
    {
        private static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(TerrainGrid), nameof(TerrainGrid.RemoveTopLayer));
            yield return AccessTools.Method(typeof(TerrainGrid), nameof(TerrainGrid.RemoveFoundation));
        }

        private static void Prefix(bool doLeavings, out bool __state)
        {
            __state = ABFalling.Deconstructing;
            ABFalling.Deconstructing = doLeavings;
        }

        private static void Postfix(TerrainGrid __instance, Map ___map, IntVec3 c)
        {
            try
            {
                // WriteDerived takes up floors too, but never one that lies on Space.
                if (__instance.TerrainAt(c) == TerrainDefOf.Space)
                {
                    ABSkySync.SyncCell(___map, c);
                }
                ABFalling.Settle(___map, c);
            }
            catch (Exception e)
            {
                ABGuard.Disable(ABGuard.RoofSync, e, "V2 sky floor removal sync");
            }
        }

        private static void Finalizer(bool __state)
        {
            ABFalling.Deconstructing = __state;
        }
    }

    /// <summary>Recheck the footprint after registration, including when respawning on load.</summary>
    [HarmonyPatch(typeof(EdificeGrid), nameof(EdificeGrid.Register))]
    public static class Patch_EdificeGrid_ABRegister
    {
        private static readonly AccessTools.FieldRef<EdificeGrid, Map> MapRef =
            AccessTools.FieldRefAccess<EdificeGrid, Map>("map");

        private static void Postfix(EdificeGrid __instance, Building ed)
        {
            try
            {
                if (ed != null)
                {
                    ABSkySync.SyncAbove(MapRef(__instance), ABSkySync.SyncRectFor(ed));
                }
            }
            catch (Exception e)
            {
                ABGuard.Disable(ABGuard.RoofSync, e, "V2 sky edifice sync");
            }
        }
    }

    /// <summary>Defers sky sync while a loaded map respawns its things; see
    /// ABSkySync.deferringMap. The finalizer flushes even if loading threw, so a failed
    /// load can never leave sync switched off for the rest of the session.</summary>
    [HarmonyPatch(typeof(Map), nameof(Map.FinalizeLoading))]
    public static class Patch_Map_ABDeferSkySyncDuringLoad
    {
        private static void Prefix(Map __instance)
        {
            ABSkySync.BeginDeferring(__instance);
        }

        private static void Finalizer(Map __instance)
        {
            try
            {
                ABSkySync.FlushDeferred(__instance);
            }
            catch (Exception e)
            {
                ABGuard.Disable(ABGuard.RoofSync, e, "V2 sky sync load flush");
            }
        }
    }

    /// <summary>FinalizeLoading calls FinalizeInit once every saved thing is back on the
    /// map, and before regions, power nets or PostMapInit read the terrain: the right
    /// moment to replay the deferred sky sync.</summary>
    [HarmonyPatch(typeof(Map), nameof(Map.FinalizeInit))]
    public static class Patch_Map_ABFlushSkySyncAfterLoad
    {
        private static void Prefix(Map __instance)
        {
            try
            {
                ABSkySync.FlushDeferred(__instance);
            }
            catch (Exception e)
            {
                ABGuard.Disable(ABGuard.RoofSync, e, "V2 sky sync load flush");
                return;
            }
            try
            {
                ABSkySync.SyncVacuumMap(__instance);
            }
            catch (Exception e)
            {
                ABGuard.Disable(ABGuard.RoofSync, e, "V2 vacuum map sync on map init");
            }
        }
    }

    // Run after the grid has cleared the old footprint so a removed support is gone.
    [HarmonyPatch(typeof(EdificeGrid), nameof(EdificeGrid.DeRegister))]
    public static class Patch_EdificeGrid_ABDeRegister
    {
        private static readonly AccessTools.FieldRef<EdificeGrid, Map> MapRef =
            AccessTools.FieldRefAccess<EdificeGrid, Map>("map");

        private static void Postfix(EdificeGrid __instance, Building ed)
        {
            try
            {
                if (ed != null)
                {
                    ABSkySync.SyncAbove(MapRef(__instance), ABSkySync.SyncRectFor(ed));
                }
            }
            catch (Exception e)
            {
                ABGuard.Disable(ABGuard.RoofSync, e, "V2 sky edifice sync");
            }
        }
    }

    /// <summary>
    /// KEEP THE DERIVED LAYER ALIVE UNDER A FLOOR LAID ON A WALL TOP.
    ///
    /// The companion to ABSkySync.DerivedLayerAt, and it exists because vanilla's layering
    /// rule has one branch that loses information. `TerrainGrid.SetTerrain` demotes the old
    /// top layer into the under grid when a layerable floor is laid over it - but ONLY if
    /// the old top layer was passable. If it was impassable it writes
    /// `generatorDef.defaultUnderGridTerrain ?? Sand` instead, on the reasonable vanilla
    /// assumption that you are bridging over water or a chasm and there is nothing worth
    /// remembering underneath.
    ///
    /// AB_WallTop is impassable, so a floor written straight onto one would leave Sand in the
    /// under grid, and sync would no longer treat the cell as its own. Players can't order such
    /// a floor (Patch_GenConstruct_ABWallTopPlacement); this covers code that sets terrain itself.
    ///
    /// AB_OpenAir is impassable too and is deliberately NOT restored: a floor over open air
    /// is the thing this mod refuses to have, and letting the sand-bridge behaviour stand
    /// there means the cell keeps looking like the mistake it is instead of pretending to be
    /// a legitimate surface.
    ///
    /// Cost is one `layerable` bool test on the overwhelming majority of calls, which is what
    /// keeps this off the generation carve's hot path - the carve writes natural terrains,
    /// and natural terrains are not layerable.
    /// </summary>
    [HarmonyPatch(typeof(TerrainGrid), nameof(TerrainGrid.SetTerrain))]
    public static class Patch_TerrainGrid_ABKeepWallTopUnder
    {
        [ThreadStatic]
        private static TerrainDef displaced;

        private static void Prefix(TerrainGrid __instance, IntVec3 c, TerrainDef newTerr)
        {
            displaced = null;
            try
            {
                if (newTerr == null || !newTerr.layerable || ABDefOf.AB_WallTop == null)
                {
                    return;
                }
                if (__instance.UnderTerrainAt(c) == null
                    && __instance.TerrainAt(c) == ABDefOf.AB_WallTop)
                {
                    displaced = ABDefOf.AB_WallTop;
                }
            }
            catch
            {
                displaced = null;
            }
        }

        private static void Postfix(TerrainGrid __instance, IntVec3 c)
        {
            TerrainDef lost = displaced;
            displaced = null;
            if (lost == null)
            {
                return;
            }
            try
            {
                // Only correct the case vanilla actually clobbered; if it managed to keep
                // something sensible, leave it be.
                if (__instance.UnderTerrainAt(c) != lost)
                {
                    __instance.SetUnderTerrain(c, lost);
                }
            }
            catch (Exception e)
            {
                ABGuard.Disable(ABGuard.RoofSync, e, "V2 wall-top under-layer preserve");
            }
        }
    }
}

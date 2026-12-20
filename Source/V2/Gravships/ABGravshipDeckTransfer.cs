using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace AsAboveSoBelow;

internal static class ABGravshipDeckTransfer
{
    private static readonly ConditionalWeakTable<Gravship, ABGravshipDecks> Payloads = new();

    [ThreadStatic] internal static ABGravshipDeckLayout Departing;
    [ThreadStatic] internal static ABGravshipDecks Arriving;
    [ThreadStatic] private static (Thing thing, Map map, IntVec3 cell) restoring;

    internal static ABGravshipDecks Payload(Gravship ship) => Payloads.TryGetValue(ship, out var payload) ? payload : null;

    internal static void Attach(Gravship ship, ABGravshipDecks payload)
    {
        Payloads.Remove(ship);
        if (payload != null)
            Payloads.Add(ship, payload);
    }

    internal static bool RestoresAt(Thing thing, Map map, IntVec3 cell) =>
        restoring.thing == thing && restoring.map == map && restoring.cell == cell;

    internal static bool DepartingEnd(Building_ABStairs2 end) =>
        Departing?.Links.Any(link => link.Lower == end || link.Upper == end) == true;

    internal static bool ArrivingEnd(Building_ABStairs2 end) =>
        Arriving?.Links.Any(link => link.Lower == end || link.Upper == end) == true;

    internal static IEnumerable<Bill> BillsOn(Thing thing) =>
        thing.GetInnerIfMinified() is IBillGiver { BillStack: { } stack }
            ? stack.Bills.Where(bill => !bill.DeletedOrDereferenced)
            : Enumerable.Empty<Bill>();

    internal static ABGravshipDecks Capture(ABGravshipDeckLayout layout, Gravship ship, Dictionary<Pawn, Area> restrictions)
    {
        var payload = new ABGravshipDecks { Links = layout.Links };
        Map map = layout.Map;
        var bands = ABBands.CompOf(map);
        var surfacePawns = ship.Pawns.ToList();
        var stockpiles = new Dictionary<Zone_Stockpile, ABGravshipDeckZone>();
        foreach (var (offset, cells) in layout.Decks)
        {
            var deck = new ABGravshipDeck { Offset = offset };
            var origin = bands.Translate(layout.Origin, bands.BandForLevel(offset));
            foreach (var cell in cells)
            {
                var room = cell.GetRoom(map);
                var designation = map.designationManager.AllDesignationsAt(cell).FirstOrDefault(d =>
                    !d.target.HasThing && (d.def == DesignationDefOf.RemoveFloor
                        || d.def == DesignationDefOf.PaintFloor || d.def == DesignationDefOf.RemovePaintFloor));
                deck.Cells.Add(new ABGravshipDeckCell
                {
                    Local = cell - origin,
                    Terrain = map.terrainGrid.TopTerrainAt(cell),
                    Under = map.terrainGrid.UnderTerrainAt(cell),
                    Foundation = map.terrainGrid.FoundationAt(cell),
                    Roof = map.roofGrid.RoofAt(cell),
                    Color = map.terrainGrid.ColorAt(cell),
                    Gas = map.gasGrid.GetDirect(cell),
                    Indoor = room != null && !room.UsesOutdoorTemperature,
                    Temperature = room?.Temperature ?? 0f,
                    Vacuum = room?.Vacuum ?? 0f,
                    Home = map.areaManager.Home[cell],
                    BuildRoof = map.areaManager.BuildRoof[cell],
                    NoRoof = map.areaManager.NoRoof[cell],
                    Designation = designation?.def,
                    DesignationColor = designation?.colorDef
                });
            }

            var things = layout.Cargo[offset];
            foreach (var thing in things)
                deck.Objects.Add(new ABGravshipDeckObject
                {
                    Thing = thing,
                    Position = new PositionData(thing.Position - origin, thing.Rotation, thing is Pawn { Drafted: true }),
                    ConnectParent = thing.TryGetComp<CompPower>()?.connectParent?.parent is { } parent
                        && things.Contains(parent) ? parent : null,
                    PowerOn = thing.TryGetComp<CompPowerTrader>()?.PowerOn == true
                });

            var deckPawns = things.OfType<Pawn>().ToList();
            payload.HomeAssigned.AddRange(deckPawns.Where(pawn => restrictions.GetValueOrDefault(pawn) == map.areaManager.Home));
            foreach (var pawn in deckPawns)
                pawn.playerSettings?.Notify_MapRemoved(map);

            foreach (var area in map.areaManager.AllAreas.OfType<Area_Allowed>())
            {
                var owned = cells.Where(cell => area[cell]).Select(cell => cell - origin).ToList();
                var assigned = (owned.Count > 0 ? deckPawns.Concat(surfacePawns) : deckPawns)
                    .Where(pawn => restrictions.GetValueOrDefault(pawn) == area).ToList();
                if (owned.Count > 0 || assigned.Count > 0)
                    deck.Areas.Add(new ABGravshipDeckArea
                    {
                        Label = area.Label,
                        RenamableLabel = area.RenamableLabel,
                        Color = area.Color,
                        Cells = owned,
                        Assigned = assigned
                    });
            }

            foreach (var zone in cells.Select(cell => map.zoneManager.ZoneAt(cell)).OfType<Zone>().Distinct())
            {
                var saved = new ABGravshipDeckZone
                {
                    Label = zone.label, Hidden = zone.Hidden, Cells = zone.Cells.Select(cell => cell - origin).ToList()
                };
                if (zone is Zone_Stockpile stock)
                {
                    saved.Settings = new StorageSettings();
                    saved.Settings.CopyFrom(stock.settings);
                    stockpiles.Add(stock, saved);
                }
                else if (zone is Zone_Growing grow)
                {
                    saved.Growing = true;
                    saved.Plant = grow.PlantDefToGrow;
                    saved.AllowSow = grow.allowSow;
                    saved.AllowCut = grow.allowCut;
                }
                deck.Zones.Add(saved);
            }

            payload.Decks.Add(deck);
        }
        // Keep the exact zone association and clear the native reference before its source zone is deleted.
        foreach (var bill in ship.Things.Concat(payload.Objects).SelectMany(BillsOn))
            if (bill.GetStoreMode() == BillStoreModeDefOf.SpecificStockpile
                && bill.GetSlotGroup() is SlotGroup { parent: Zone_Stockpile stock }
                && stockpiles.TryGetValue(stock, out var saved))
            {
                saved.DestinationBills.Add(bill);
                bill.SetStoreMode(BillStoreModeDefOf.DropOnFloor);
            }
        return payload;
    }

    internal static void CopyStorageGroups(Gravship ship, Map source, ABGravshipDecks payload)
    {
        var things = ship.Things.ToHashSet();
        var shelfByGroup = new Dictionary<StorageGroup, Thing>();
        foreach (var group in source.storageGroups.StorageGroupsForReading.ToList())
        {
            var members = group.members.Where(member => member is Thing thing && things.Contains(thing)).ToList();
            if (members.Count == 0)
                continue;

            var moved = new MoveableStorageGroup(group) { members = members };
            ship.areas.storageGroups.Add(moved);
            shelfByGroup.Add(group, (Thing)members[0]);
            foreach (var member in members)
                member.SetStorageGroup(null);
        }

        var movingBills = things.SelectMany(BillsOn).ToHashSet();
        foreach (var bill in movingBills)
        {
            var production = bill as Bill_Production;
            var store = bill.GetSlotGroup() as StorageGroup;
            var include = production?.GetIncludeSlotGroup() as StorageGroup;
            if (store == null && include == null)
                continue;

            var storeShelf = store == null ? null : shelfByGroup.GetValueOrDefault(store);
            var includeShelf = include == null ? null : shelfByGroup.GetValueOrDefault(include);
            if (storeShelf != null || includeShelf != null)
                payload.ShelfBills.Add(new ABGravshipShelfBill { Bill = bill, StoreShelf = storeShelf, IncludeShelf = includeShelf });
            if (store != null)
                bill.SetStoreMode(BillStoreModeDefOf.DropOnFloor);
            if (include != null)
                production.SetIncludeGroup(null);
        }

        foreach (var bill in BillUtility.MapBills(source))
            if (!bill.DeletedOrDereferenced && !movingBills.Contains(bill))
            {
                if (bill.GetSlotGroup() is StorageGroup store && !source.storageGroups.HasStorageGroup(store))
                    bill.SetStoreMode(BillStoreModeDefOf.DropOnFloor);
                if (bill is Bill_Production production && production.GetIncludeSlotGroup() is StorageGroup include
                    && !source.storageGroups.HasStorageGroup(include))
                    production.SetIncludeGroup(null);
            }
    }

    internal static void RemoveCapturedRoofs(ABGravshipDeckLayout layout)
    {
        // Remove all captured roofs before taking their holders out of the map.
        foreach (var cell in layout.Decks.Values.SelectMany(cells => cells).Concat(layout.Surface))
            if (cell.Roofed(layout.Map))
                layout.Map.roofGrid.SetRoof(cell, null);
    }

    internal static void ClearSource(ABGravshipDeckLayout layout)
    {
        var map = layout.Map;
        var empty = ABOrbitRules.OrbitalLanding(map) ? TerrainDefOf.Space : ABDefOf.AB_OpenAir;
        foreach (var cells in layout.Decks.Values)
        {
            foreach (var zone in cells.Select(cell => map.zoneManager.ZoneAt(cell)).OfType<Zone>().Distinct().ToList())
                zone.Delete();
            foreach (var cell in cells)
            {
                map.terrainGrid.RemoveGravshipTerrainUnsafe(cell, map.cellIndices.CellToIndex(cell));
                map.terrainGrid.SetTerrain(cell, empty);
                map.gasGrid.ClearCellUnsafe(cell);
                foreach (var designation in map.designationManager.AllDesignationsAt(cell).ToList())
                    map.designationManager.RemoveDesignation(designation);
                map.areaManager.Home[cell] = false;
                map.areaManager.BuildRoof[cell] = false;
                map.areaManager.NoRoof[cell] = false;
                foreach (var area in map.areaManager.AllAreas.OfType<Area_Allowed>())
                    area[cell] = false;
            }
        }
    }

    internal static void RefreshSource(ABGravshipDeckLayout layout)
    {
        foreach (var cell in layout.Surface.Concat(layout.Decks.Values.SelectMany(deck => deck)))
            ABSkySync.SyncAbove(layout.Map, cell);
        ABBands.CompOf(layout.Map).orbitalGravshipSupports?.ExceptWith(layout.Surface);
        layout.Map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
    }

    internal static (int above, int below) AvailableFloors(Map map)
    {
        var bands = ABBands.CompOf(map);
        return bands is { Banded: true } ? (bands.bandCount - bands.surfaceBand - 1, bands.surfaceBand) : (0, 0);
    }

    internal static string CheckCapacity(int above, int below, Map map)
    {
        var (availableAbove, availableBelow) = AvailableFloors(map);
        return above <= availableAbove && below <= availableBelow
            ? null
            : "AB_GravshipDecksShortage".Translate(above, below, availableAbove, availableBelow,
                Math.Max(0, above - availableAbove), Math.Max(0, below - availableBelow));
    }

    internal static string LandingProblem(Gravship ship, Map map, IntVec3 root, Rot4 rotation)
    {
        if (Payload(ship) is not { } payload)
            return null;
        if (!ABGravshipFloors.SupportsDecks(map))
            return "AB_GravshipDecksDestinationUnsupported".Translate();
        if (payload.Below > 0)
            return "AB_GravshipDecksBelowSurface".Translate();
        if (CheckCapacity(payload.Above, payload.Below, map) is { } shortage)
            return shortage;

        var bands = ABBands.CompOf(map);
        var surface = bands.RectOfBand(bands.surfaceBand);
        if (!surface.Contains(root) || ship.Foundations.Keys.Any(local => !surface.Contains(root + local)))
            return "AB_GravshipDecksBoundary".Translate();
        bool orbital = ABOrbitRules.OrbitalLanding(map);
        if (orbital)
        {
            if (ship.Foundations.Keys.Any(local => map.terrainGrid.FoundationAt(root + local)?.IsSubstructure == true))
                return "AB_GravshipDecksLandingBlocked".Translate(0);
            foreach (var deck in payload.Decks)
            {
                var unsupported = deck.Cells.Where(saved => !ABSkySync.CanCarryOrbitalDeck(saved.Foundation));
                if (!unsupported.Any())
                    continue;
                var above = payload.Decks.Find(other => other.Offset == deck.Offset + 1);
                if (above != null)
                {
                    var footing = unsupported.Select(saved => saved.Local).ToHashSet();
                    if (above.Cells.Any(saved => footing.Contains(saved.Local)))
                        return "AB_GravshipDecksOrbitalFooting".Translate(deck.Offset);
                }
            }
        }

        int firstUpper = bands.BandForLevel(1);
        var surfaceSupports = ship.Roofs.Where(pair => pair.Item2 != null).Select(pair => root + pair.Item1).ToHashSet();
        foreach (var (thing, position) in ship.ThingPlacements)
            if (thing.def.holdsRoof)
                surfaceSupports.UnionWith(GenAdj.OccupiedRect(root + position.local, position.rotation, thing.def.Size).Cells);

        if (surfaceSupports.Any(cell => !surface.Contains(cell)
            || !EmptyLandingCell(map, bands.Translate(cell, firstUpper), orbital)))
            return "AB_GravshipDecksLandingBlocked".Translate(1);

        foreach (var deck in payload.Decks)
        {
            int band = bands.BandForLevel(deck.Offset);
            var origin = bands.Translate(root, band);
            var rect = bands.RectOfBand(band);
            var inset = rect.ContractedBy(1);
            var cells = deck.Cells.Select(saved => At(origin, saved.Local, rotation)).ToHashSet();
            if (cells.Any(cell => !inset.Contains(cell)))
                return "AB_GravshipDecksBoundary".Translate();
            if (cells.Any(cell => !EmptyLandingCell(map, cell, orbital) || GenAdj.CardinalDirections.Any(delta =>
                rect.Contains(cell + delta) && !cells.Contains(cell + delta)
                && !ABOrbitRules.EmptyUpperTerrain(map.terrainGrid.TerrainAt(cell + delta), orbital))))
                return "AB_GravshipDecksLandingBlocked".Translate(deck.Offset);

            var needsClearAbove = deck.Cells.Where(saved => saved.Roof != null)
                .Select(saved => At(origin, saved.Local, rotation)).ToHashSet();
            var placements = deck.Placements(rotation);
            foreach (var item in deck.Objects)
            {
                var position = placements[item.Thing];
                var footprint = GenAdj.OccupiedRect(origin + position.local, position.rotation, item.Thing.def.Size);
                if (item.Thing.def.building?.isAttachment == true)
                {
                    if (footprint.Cells.Any(cell => !rect.Contains(cell) || !cells.Contains(cell)
                        && !EmptyLandingCell(map, cell, orbital)))
                        return "AB_GravshipDecksLandingBlocked".Translate(deck.Offset);
                }
                else if (!footprint.Cells.All(cells.Contains))
                    return "AB_GravshipDecksBoundary".Translate();
                if (item.Thing.def.holdsRoof)
                    needsClearAbove.UnionWith(footprint);
            }
            if (bands.BandExists(band + 1)
                && needsClearAbove.Any(cell => !EmptyLandingCell(map, bands.Translate(cell, band + 1), orbital)))
                return "AB_GravshipDecksLandingBlocked".Translate(deck.Offset + 1);
        }
        return null;
    }

    private static bool EmptyLandingCell(Map map, IntVec3 cell, bool orbital) =>
        ABOrbitRules.EmptyUpperTerrain(map.terrainGrid.TopTerrainAt(cell), orbital) && map.terrainGrid.UnderTerrainAt(cell) == null
        && map.terrainGrid.FoundationAt(cell) == null && map.terrainGrid.TempTerrainAt(cell) == null && !cell.Roofed(map)
        && map.zoneManager.ZoneAt(cell) == null && cell.GetThingList(map).All(ABGravshipDeckLayout.Transient);

    private static IntVec3 At(IntVec3 origin, IntVec3 local, Rot4 rotation) =>
        origin + PrefabUtility.GetAdjustedLocalPosition(local, rotation);

    internal static void Restore(Gravship ship, Map map, IntVec3 root, List<Thing> spawned)
    {
        var payload = Payload(ship);
        var bands = ABBands.CompOf(map);
        var rotation = ship.Rotation;
        var areas = new List<(ABGravshipDeckArea saved, Area_Allowed area)>();
        var stockpiles = new List<(ABGravshipDeckZone saved, Zone_Stockpile stockpile)>();
        foreach (var deck in payload.Decks.OrderBy(deck => deck.Offset))
        {
            int band = bands.BandForLevel(deck.Offset);
            var origin = bands.Translate(root, band);
            foreach (var saved in deck.Cells)
            {
                var cell = At(origin, saved.Local, rotation);
                if (saved.Foundation != null)
                    map.terrainGrid.SetFoundation(cell, saved.Foundation);
                map.terrainGrid.SetTerrain(cell, saved.Terrain);
                if (saved.Under != null)
                    map.terrainGrid.SetUnderTerrain(cell, saved.Under);
                if (saved.Color != null)
                    map.terrainGrid.SetTerrainColor(cell, saved.Color);
            }

            var placements = deck.Placements(rotation);
            foreach (var item in deck.Objects.OrderBy(item => item.Thing is Pawn ? int.MaxValue : GravshipUtility.ThingSpawnPriority(item.Thing)))
            {
                var thing = item.Thing;
                if (thing.Destroyed || thing is Pawn { Discarded: true })
                    continue;
                var position = placements[item.Thing];
                var cell = origin + position.local;
                var prior = restoring;
                restoring = (thing, map, cell);
                try
                {
                    GenSpawn.Spawn(thing, cell, map, position.rotation);
                }
                finally
                {
                    restoring = prior;
                }
                if (thing is Pawn pawn)
                {
                    if (pawn.drafter != null)
                        pawn.drafter.Drafted = position.drafted;
                    if ((pawn.Downed || pawn.Deathresting) && map.thingGrid.ThingAt<Building_Bed>(cell) is { } bed)
                        RestUtility.TuckIntoBed(bed, pawn, pawn, rescued: false);
                }
                else
                    spawned.Add(thing);
            }
            deck.RestorePower();

            foreach (var saved in deck.Cells)
            {
                var cell = At(origin, saved.Local, rotation);
                if (saved.Roof != null)
                    map.roofGrid.SetRoof(cell, saved.Roof);
                map.gasGrid.SetDirect(cell, saved.Gas);
                map.areaManager.Home[cell] = saved.Home;
                map.areaManager.BuildRoof[cell] = saved.BuildRoof;
                map.areaManager.NoRoof[cell] = saved.NoRoof;
                map.fogGrid.Unfog(cell);
                if (saved.Designation != null)
                    map.designationManager.AddDesignation(new Designation(cell, saved.Designation, saved.DesignationColor));
            }
            foreach (var zone in deck.Zones)
                if (zone.Restore(map, origin, rotation) is Zone_Stockpile stockpile)
                    stockpiles.Add((zone, stockpile));
            foreach (var area in deck.Areas)
                if (area.Restore(map, origin, rotation) is { } allowed)
                    areas.Add((area, allowed));
            bands.Open(band);
        }

        foreach (var pawn in payload.HomeAssigned ?? Enumerable.Empty<Pawn>())
            if (pawn?.MapHeld == map && pawn.playerSettings != null)
                pawn.playerSettings.AreaRestrictionInPawnCurrentMap = map.areaManager.Home;
        foreach (var (saved, area) in areas)
            foreach (var pawn in saved.Assigned)
                if (pawn?.MapHeld == map && pawn.playerSettings != null)
                    pawn.playerSettings.AreaRestrictionInPawnCurrentMap = area;
        foreach (var (saved, stockpile) in stockpiles)
            foreach (var bill in saved.DestinationBills ?? Enumerable.Empty<Bill>())
                if (bill?.Map == map && !bill.DeletedOrDereferenced)
                    bill.SetStoreMode(BillStoreModeDefOf.SpecificStockpile, stockpile.GetSlotGroup());

        foreach (var saved in payload.SurfaceStockpileBills ?? Enumerable.Empty<ABGravshipSurfaceStockpileBill>())
            if (saved.Bill?.Map == map && !saved.Bill.DeletedOrDereferenced
                && map.zoneManager.ZoneAt(At(root, saved.Local, rotation)) is Zone_Stockpile surfaceStockpile)
                saved.Bill.SetStoreMode(BillStoreModeDefOf.SpecificStockpile, surfaceStockpile.GetSlotGroup());

        foreach (var saved in payload.ShelfBills ?? Enumerable.Empty<ABGravshipShelfBill>())
        {
            if (saved.Bill?.Map != map || saved.Bill.DeletedOrDereferenced)
                continue;
            if (saved.StoreShelf is IStorageGroupMember { Group: { } store } && store.Map == map)
                saved.Bill.SetStoreMode(BillStoreModeDefOf.SpecificStockpile, store);
            if (saved.Bill is Bill_Production production
                && saved.IncludeShelf is IStorageGroupMember { Group: { } include } && include.Map == map)
                production.SetIncludeGroup(include);
        }

        foreach (var link in payload.Links)
        {
            link.Lower.AddCounterpart(link.Upper);
            link.Upper.AddCounterpart(link.Lower);
            ABWormhole.Link(link.Lower, link.Upper);
        }
    }

    internal static void FinishRestore(Gravship ship, Map map, IntVec3 root)
    {
        var payload = Payload(ship);
        var bands = ABBands.CompOf(map);
        if (ABOrbitRules.OrbitalLanding(map))
        {
            bands.orbitalGravshipSupports ??= new HashSet<IntVec3>();
            foreach (var deck in payload.Decks.Where(deck => deck.Offset == 1))
                foreach (var saved in deck.Cells)
                    bands.orbitalGravshipSupports.Add(At(root, saved.Local, ship.Rotation));
        }
        foreach (IntVec3 local in ship.Foundations.Keys)
            ABSkySync.SyncAbove(map, root + local);
        foreach (var deck in payload.Decks)
        {
            var origin = bands.Translate(root, bands.BandForLevel(deck.Offset));
            foreach (var saved in deck.Cells)
                ABSkySync.SyncAbove(map, At(origin, saved.Local, ship.Rotation));
        }
        map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
        foreach (var deck in payload.Decks)
        {
            var origin = bands.Translate(root, bands.BandForLevel(deck.Offset));
            var restored = new HashSet<Room>();
            foreach (var saved in deck.Cells.Where(cell => cell.Indoor))
            {
                var room = At(origin, saved.Local, ship.Rotation).GetRoom(map);
                if (room != null && !room.UsesOutdoorTemperature && restored.Add(room))
                {
                    room.Temperature = saved.Temperature;
                    room.Vacuum = saved.Vacuum;
                }
            }
        }
    }
}

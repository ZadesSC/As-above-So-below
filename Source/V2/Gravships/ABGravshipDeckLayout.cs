using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace AsAboveSoBelow;

internal sealed class ABGravshipDeckLayout
{
    private static readonly Func<Thing, IntVec3, bool> ShouldBring =
        AccessTools.Method(typeof(Gravship), "ShouldBringOnGravship").CreateDelegate<Func<Thing, IntVec3, bool>>();

    private static readonly Action<Gravship, Thing, IntVec3> AddThing =
        AccessTools.Method(typeof(Gravship), "AddThing").CreateDelegate<Action<Gravship, Thing, IntVec3>>();
    private static readonly AccessTools.FieldRef<Gravship, Building_GravEngine> DeckEngine =
        AccessTools.FieldRefAccess<Gravship, Building_GravEngine>("engine");
    private static readonly AccessTools.FieldRef<Gravship, Dictionary<Pawn, PositionData>> Passengers =
        AccessTools.FieldRefAccess<Gravship, Dictionary<Pawn, PositionData>>("pawns");

    internal Dictionary<int, Dictionary<Thing, PositionData>> Cargo { get; } = new();
    internal Building_GravEngine Engine { get; }
    internal Map Map { get; }
    internal IntVec3 Origin { get; }
    internal HashSet<IntVec3> Surface { get; }
    internal Dictionary<int, HashSet<IntVec3>> Decks { get; } = new();
    internal List<ABGravshipStairPair> Links { get; } = new();

    private ABGravshipDeckLayout(Building_GravEngine engine)
    {
        Engine = engine;
        Map = engine.Map;
        Origin = engine.Position;
        Surface = new HashSet<IntVec3>(engine.ValidSubstructure);
    }

    internal static string Inspect(Building_GravEngine engine, out ABGravshipDeckLayout layout)
    {
        layout = null;
        Map map = engine.Map;
        if (!ABV2.Enabled || ABBands.CompOf(map) is not { Banded: true } bands)
            return null;

        var surface = engine.ValidSubstructure;
        var ends = StairsAt(map, surface);
        if (ABMod.Settings?.experimentalGravshipDecks != true)
            return ends.Count == 0 ? null : "AB_GravshipDecksDisabled".Translate();
        if (bands.LevelOf(engine.Position) != 0)
            return ends.Count == 0 ? null : "AB_GravshipDecksSurfaceEngine".Translate();
        if (!surface.All(bands.RectOfBand(bands.surfaceBand).Contains))
            return ends.Count == 0 ? null : "AB_GravshipDecksBoundary".Translate();

        var candidate = new ABGravshipDeckLayout(engine);
        var incoming = new HashSet<Building_ABStairs2>();
        var lower = candidate.Surface;
        for (int band = bands.surfaceBand; ; band++)
        {
            var pending = new Queue<IntVec3>();
            var outgoing = new HashSet<Building_ABStairs2>();
            foreach (var end in ends)
            {
                if (incoming.Contains(end))
                    continue;
                if (band == bands.surfaceBand && !end.LinksAllLevels && end.LevelDelta < 0)
                    return "AB_GravshipDecksBelowSurface".Translate();
                if (!bands.BandExists(band + 1) || !TryLink(end, map, bands, band + 1, lower, out var far)
                    || !outgoing.Add(far))
                    return "AB_GravshipDecksExternalLink".Translate(end.LabelCap);

                candidate.Links.Add(new ABGravshipStairPair { Lower = end, Upper = far });
                foreach (var cell in far.OccupiedRect())
                    pending.Enqueue(cell);
            }
            if (!bands.BandExists(band + 1))
                break;

            var upper = new HashSet<IntVec3>();
            var error = FindUpperDeck(map, bands, band + 1, lower, pending, upper);
            if (error != null)
                return error;

            // Only independent contents are disconnected. A footprint or zone can
            // straddle the edge. A wall owns even mounts that vanilla leaves behind.
            if (HasDisconnectedContents(map, bands, band + 1, lower, upper))
                return "AB_GravshipDecksDisconnected".Translate(band + 1 - bands.surfaceBand);
            if (upper.Count == 0)
                break;

            if (!RoofsTravelWithSupports(map, upper))
                return "AB_GravshipDecksRoof".Translate();

            int level = band + 1 - bands.surfaceBand;
            candidate.Decks.Add(level, upper);
            lower = upper;
            incoming = outgoing;
            ends = StairsAt(map, upper);
        }

        if (candidate.Decks.Count == 0)
            return null;
        if (!ABGravshipFloors.SupportsDecks(map))
            return "AB_GravshipDecksDestinationUnsupported".Translate();
        if (!RoofsTravelWithSupports(map, surface))
            return "AB_GravshipDecksRoof".Translate();
        layout = candidate;
        return null;
    }

    internal void RegisterCargo(Gravship ship)
    {
        var bands = ABBands.CompOf(Map);
        var passengers = Passengers(ship);
        var registered = passengers.Keys.ToHashSet();
        foreach (var (level, cells) in Decks)
        {
            // Share the flight's pawn registry, but keep each deck's footprint, equipment
            // and placements separate. AddThing also registers the result of a carry drop.
            var deck = (Gravship)Activator.CreateInstance(typeof(Gravship), nonPublic: true);
            DeckEngine(deck) = new Building_GravEngine { def = Engine.def };
            deck.Engine.ValidSubstructure.UnionWith(cells);
            Passengers(deck) = passengers;
            var origin = bands.Translate(Origin, bands.BandForLevel(level));
            foreach (var cell in cells)
            {
                var list = cell.GetThingList(Map);
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    var thing = list[i];
                    if (!ShouldBring(thing, cell) || thing is Building && thing.def.building.isAttachment)
                        continue;
                    foreach (var attached in GenConstruct.GetAttachedBuildings(thing))
                        AddThing(deck, attached, cell - origin + attached.Rotation.Opposite.FacingCell);
                    AddThing(deck, thing, cell - origin);
                }
            }
            var cargo = ABGravshipDeck.Things(deck);
            foreach (var (pawn, position) in passengers)
                if (registered.Add(pawn))
                    cargo.Add(pawn, position);
            Cargo.Add(level, cargo);
        }
    }

    private static List<Building_ABStairs2> StairsAt(Map map, HashSet<IntVec3> cells) =>
        cells.Select(cell => cell.GetEdifice(map)).OfType<Building_ABStairs2>().Distinct().ToList();

    internal string OrbitalFootingProblem()
    {
        var bands = ABBands.CompOf(Map);
        foreach (var (level, cells) in Decks)
            if (level > 1 && cells.Any(cell => !ABSkySync.CanCarryOrbitalDeck(
                Map.terrainGrid.FoundationAt(bands.Translate(cell, bands.BandForLevel(level - 1))))))
                return "AB_GravshipDecksOrbitalFooting".Translate(level - 1);
        return null;
    }

    private static bool TryLink(Building_ABStairs2 end, Map map, ABBandMap bands, int targetBand,
        HashSet<IntVec3> lower, out Building_ABStairs2 far)
    {
        far = end.Counterparts.Count == 1 ? end.Counterparts[0] : null;
        var target = bands.RectOfBand(targetBand);
        return end.Faction == Faction.OfPlayer && !end.LinksAllLevels && end.LevelDelta == 1
            && end.OccupiedRect().Cells.All(lower.Contains)
            && far is { Spawned: true, LinksAllLevels: false, LevelDelta: -1 } && far.Map == map
            && far.Faction == Faction.OfPlayer && far.Counterparts.Count == 1 && far.Counterparts[0] == end
            && far.Position == bands.Translate(end.Position, targetBand)
            && far.OccupiedRect().Cells.All(cell => target.Contains(cell)
                && lower.Contains(bands.Translate(cell, targetBand - 1)));
    }

    private static string FindUpperDeck(Map map, ABBandMap bands, int band, HashSet<IntVec3> lower,
        Queue<IntVec3> pending, HashSet<IntVec3> upper)
    {
        var grid = map.terrainGrid;
        var rect = bands.RectOfBand(band);
        bool orbital = ABOrbitRules.OrbitalLanding(map);
        // Follow the supported roof from each link. A solid edge into another platform
        // makes the boundary ambiguous, even when that platform is empty.
        while (pending.TryDequeue(out IntVec3 cell))
        {
            if (upper.Contains(cell))
                continue;
            IntVec3 below = bands.Translate(cell, band - 1);
            var terrain = grid.BaseTerrainAt(cell);
            if (!lower.Contains(below) || !ABSkySync.ProjectsUpperLevel(map, below) || grid.TempTerrainAt(cell) != null
                || (terrain != ABDefOf.AB_RoofSurface || map.roofGrid.RoofAt(below) != RoofDefOf.RoofConstructed)
                && (terrain != ABDefOf.AB_WallTop || !TravelingWall(map, below, lower)))
                return "AB_GravshipDecksAmbiguous".Translate();

            upper.Add(cell);
            foreach (var delta in GenAdj.CardinalDirections)
            {
                IntVec3 neighbor = cell + delta;
                if (rect.Contains(neighbor) && !upper.Contains(neighbor)
                    && !ABOrbitRules.EmptyUpperTerrain(grid.TerrainAt(neighbor), orbital))
                    pending.Enqueue(neighbor);
            }
        }
        return null;
    }

    private static bool HasDisconnectedContents(Map map, ABBandMap bands, int band, HashSet<IntVec3> lower,
        HashSet<IntVec3> upper)
    {
        var grid = map.terrainGrid;
        foreach (var below in lower)
        {
            IntVec3 cell = bands.Translate(below, band);
            if (!upper.Contains(cell) && (band > bands.surfaceBand + 1
                || map.roofGrid.RoofAt(below) == RoofDefOf.RoofConstructed || TravelingWall(map, below, lower))
                && (cell.GetThingList(map).Any(thing => OccupiesDeck(thing)
                        && !thing.OccupiedRect().Cells.Any(upper.Contains)
                        && !(GenConstruct.GetWallAttachedTo(thing) is { } wall && upper.Contains(wall.Position)))
                    || cell.Roofed(map) || grid.FoundationAt(cell) != null || grid.UnderTerrainAt(cell) != null
                    || grid.TempTerrainAt(cell) != null
                    || map.zoneManager.ZoneAt(cell) is { } zone && !zone.Cells.Any(upper.Contains)))
                return true;
        }
        return false;
    }

    private static bool TravelingWall(Map map, IntVec3 cell, HashSet<IntVec3> deck) =>
        ABSkySync.UnroofedTerrain(map, cell) == ABDefOf.AB_WallTop && cell.GetEdifice(map) is { } holder
        && holder.def.bringAlongOnGravship && holder.OccupiedRect().Cells.All(deck.Contains);

    internal static bool Transient(Thing thing) => thing is Mote or Skyfaller
        || thing.def.category == ThingCategory.Ethereal && thing is not Blueprint && thing is not Frame;

    private static bool OccupiesDeck(Thing thing) => thing is Pawn or Building or Blueprint or Frame
        || thing.def.category == ThingCategory.Item;

    private static bool RoofsTravelWithSupports(Map map, HashSet<IntVec3> cells)
    {
        var visited = new HashSet<IntVec3>();
        var frontier = new Queue<IntVec3>();
        foreach (var cell in cells)
        {
            if (!cell.Roofed(map))
                continue;
            if (cell.GetRoof(map) != RoofDefOf.RoofConstructed || map.roofCollapseBuffer.IsMarkedToCollapse(cell)
                || GenAdj.CardinalDirections.Any(delta => (cell + delta).InBounds(map)
                    && (cell + delta).Roofed(map) && !cells.Contains(cell + delta)))
                return false;

            visited.Clear();
            frontier.Clear();
            frontier.Enqueue(cell);
            bool supported = false;
            // Use vanilla's roof-support radius, limiting its roof walk and holders to this deck.
            while (!supported && frontier.TryDequeue(out IntVec3 roof))
            {
                foreach (var delta in GenAdj.CardinalDirectionsAndInside)
                {
                    var near = roof + delta;
                    if (!cells.Contains(near) || !near.InHorDistOf(cell, 6.9f) || !visited.Add(near))
                        continue;
                    if (near.GetEdifice(map) is { } holder && holder.def.holdsRoof
                        && holder.def.bringAlongOnGravship && holder.OccupiedRect().Cells.All(cells.Contains))
                    {
                        supported = true;
                        break;
                    }
                    if (near.Roofed(map))
                        frontier.Enqueue(near);
                }
            }
            if (!supported)
                return false;
        }
        return true;
    }
}

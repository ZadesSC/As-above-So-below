using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace AsAboveSoBelow;

// Adapted from AASB Two-Deck Gravships (b328eea). See the MIT notice in LICENSE.
internal sealed class ABGravshipDecks : IExposable
{
    public List<ABGravshipDeck> Decks = new();
    public List<ABGravshipStairPair> Links = new();
    public List<Pawn> HomeAssigned = new();
    public List<ABGravshipStockpileBill> StockpileBills = new();
    public List<ABGravshipShelfBill> ShelfBills = new();

    public IEnumerable<Thing> Objects => Decks.SelectMany(deck => deck.Objects).Select(item => item.Thing);
    public int Above => Decks.Max(deck => System.Math.Max(0, deck.Offset));
    public int Below => Decks.Max(deck => System.Math.Max(0, -deck.Offset));

    public void ExposeData()
    {
        Scribe_Collections.Look(ref Decks, "decks", LookMode.Deep);
        Scribe_Collections.Look(ref Links, "links", LookMode.Deep);
        Scribe_Collections.Look(ref HomeAssigned, "homeAssigned", LookMode.Reference);
        Scribe_Collections.Look(ref StockpileBills, "surfaceStockpileBills", LookMode.Deep);
        Scribe_Collections.Look(ref ShelfBills, "shelfBills", LookMode.Deep);
    }
}

internal sealed class ABGravshipShelfBill : IExposable
{
    public Bill Bill;
    public Thing StoreShelf, IncludeShelf;

    public void ExposeData()
    {
        Scribe_References.Look(ref Bill, "bill");
        Scribe_References.Look(ref StoreShelf, "storeShelf");
        Scribe_References.Look(ref IncludeShelf, "includeShelf");
    }
}

internal sealed class ABGravshipStockpileBill : IExposable
{
    public Bill Bill;
    public int Level;
    public IntVec3 Local;

    public void ExposeData()
    {
        Scribe_References.Look(ref Bill, "bill");
        Scribe_Values.Look(ref Level, "level");
        Scribe_Values.Look(ref Local, "local");
    }
}

internal sealed class ABGravshipDeck : IExposable
{
    // Keep vanilla's placement cache and power references separate from the flight ship.
    private static readonly AccessTools.FieldRef<Gravship, Dictionary<Thing, PositionData>> Things =
        AccessTools.FieldRefAccess<Gravship, Dictionary<Thing, PositionData>>("things");
    private static readonly Action<Gravship> PowerBuildings =
        AccessTools.Method(typeof(GravshipPlacementUtility), "PowerBuildings").CreateDelegate<Action<Gravship>>();
    private Gravship placement;

    internal Dictionary<Thing, PositionData.Data> Placements(Rot4 rotation)
    {
        if (placement == null)
        {
            placement = (Gravship)Activator.CreateInstance(typeof(Gravship), nonPublic: true);
            foreach (var item in Objects)
            {
                Things(placement).Add(item.Thing, item.Position);
                if (item.Thing.TryGetComp<CompPowerTrader>() != null)
                    placement.PoweredOn.Add(item.Thing, item.PowerOn);
                if (item.ConnectParent != null)
                    placement.ConnectParents.Add(item.Thing, item.ConnectParent);
            }
        }
        placement.Rotation = rotation;
        return placement.ThingPlacements;
    }

    internal void RestorePower() => PowerBuildings(placement);

    public int Offset;
    public List<ABGravshipDeckCell> Cells = new();
    public List<ABGravshipDeckObject> Objects = new();
    public MoveableAreas Zones = new();
    public List<ABGravshipDeckZone> LegacyZones;
    public List<ABGravshipDeckArea> Areas = new();

    public void ExposeData()
    {
        Scribe_Values.Look(ref Offset, "offset");
        Scribe_Collections.Look(ref Cells, "cells", LookMode.Deep);
        Scribe_Collections.Look(ref Objects, "objects", LookMode.Deep);
        Scribe_Deep.Look(ref Zones, "moveableZones");
        Scribe_Collections.Look(ref LegacyZones, "zones", LookMode.Deep);
        Scribe_Collections.Look(ref Areas, "areas", LookMode.Deep);
    }
}

internal sealed class ABGravshipDeckCell : IExposable
{
    public IntVec3 Local;
    public TerrainDef Terrain, Under, Foundation;
    public RoofDef Roof;
    public ColorDef Color;
    public DesignationDef Designation;
    public ColorDef DesignationColor;
    public uint Gas;
    public float Temperature, Vacuum;
    public bool Indoor, Home, BuildRoof, NoRoof;

    public void ExposeData()
    {
        Scribe_Values.Look(ref Local, "local");
        Scribe_Defs.Look(ref Terrain, "terrain");
        Scribe_Defs.Look(ref Under, "under");
        Scribe_Defs.Look(ref Foundation, "foundation");
        Scribe_Defs.Look(ref Roof, "roof");
        Scribe_Defs.Look(ref Color, "color");
        Scribe_Defs.Look(ref Designation, "designation");
        Scribe_Defs.Look(ref DesignationColor, "designationColor");
        Scribe_Values.Look(ref Gas, "gas");
        Scribe_Values.Look(ref Temperature, "temperature");
        Scribe_Values.Look(ref Vacuum, "vacuum");
        Scribe_Values.Look(ref Indoor, "indoor");
        Scribe_Values.Look(ref Home, "home");
        Scribe_Values.Look(ref BuildRoof, "buildRoof");
        Scribe_Values.Look(ref NoRoof, "noRoof");
    }
}

internal sealed class ABGravshipDeckObject : IExposable
{
    public Thing Thing;
    public PositionData Position;
    public bool PowerOn;
    public Thing ConnectParent;

    public void ExposeData()
    {
        Scribe_Deep.Look(ref Thing, "thing");
        Scribe_Deep.Look(ref Position, "position");
        Scribe_Values.Look(ref PowerOn, "powerOn");
        Scribe_References.Look(ref ConnectParent, "connectParent");
    }
}

internal sealed class ABGravshipStairPair : IExposable
{
    public Building_ABStairs2 Lower, Upper;

    public void ExposeData()
    {
        Scribe_References.Look(ref Lower, "lower");
        Scribe_References.Look(ref Upper, "upper");
    }
}

// In-flight saves made before upper decks used Odyssey zone transfer.
internal sealed class ABGravshipDeckZone : IExposable
{
    public string Label;
    public bool Growing, Hidden, AllowSow, AllowCut;
    public StorageSettings Settings;
    public ThingDef Plant;
    public List<IntVec3> Cells = new();
    public List<Bill> DestinationBills = new();

    public void ExposeData()
    {
        Scribe_Values.Look(ref Label, "label");
        Scribe_Values.Look(ref Growing, "growing");
        Scribe_Values.Look(ref Hidden, "hidden");
        Scribe_Values.Look(ref AllowSow, "allowSow");
        Scribe_Values.Look(ref AllowCut, "allowCut");
        Scribe_Deep.Look(ref Settings, "settings");
        Scribe_Defs.Look(ref Plant, "plant");
        Scribe_Collections.Look(ref Cells, "cells", LookMode.Value);
        Scribe_Collections.Look(ref DestinationBills, "destinationBills", LookMode.Reference);
    }

    public Zone Restore(Map map, IntVec3 origin, Rot4 rotation)
    {
        Zone zone;
        if (Growing)
        {
            var grow = new Zone_Growing(map.zoneManager);
            grow.SetPlantDefToGrow(Plant);
            grow.allowSow = AllowSow;
            grow.allowCut = AllowCut;
            zone = grow;
        }
        else
        {
            var stock = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, map.zoneManager);
            stock.settings.CopyFrom(Settings);
            zone = stock;
        }
        zone.label = Label;
        zone.Hidden = Hidden;
        map.zoneManager.RegisterZone(zone);
        foreach (IntVec3 local in Cells)
            zone.AddCell(origin + PrefabUtility.GetAdjustedLocalPosition(local, rotation));
        return zone;
    }
}

internal sealed class ABGravshipDeckArea : IExposable
{
    public string Label, RenamableLabel;
    public UnityEngine.Color Color;
    public List<IntVec3> Cells = new();
    public List<Pawn> Assigned = new();

    public void ExposeData()
    {
        Scribe_Values.Look(ref Label, "label");
        Scribe_Values.Look(ref RenamableLabel, "renamableLabel");
        Scribe_Values.Look(ref Color, "color");
        Scribe_Collections.Look(ref Cells, "cells", LookMode.Value);
        Scribe_Collections.Look(ref Assigned, "assigned", LookMode.Reference);
    }

    public Area_Allowed Restore(Map map, IntVec3 origin, Rot4 rotation)
    {
        var area = map.areaManager.GetLabeled(Label) as Area_Allowed;
        if (area == null && !map.areaManager.TryMakeNewAllowed(out area))
            return null;
        area.SetLabel(Label);
        area.RenamableLabel = RenamableLabel;
        area.SetColor(Color);
        foreach (IntVec3 local in Cells)
            area[origin + PrefabUtility.GetAdjustedLocalPosition(local, rotation)] = true;
        return area;
    }
}

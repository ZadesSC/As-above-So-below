using System;
using RimWorld;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>What a falling object meets on its way into one cell from above (#163).</summary>
    public enum ABSkyLayer
    {
        /// <summary>No roof: the fall continues into the cell.</summary>
        Open,
        /// <summary>A thin roof the fall may break: it continues into the cell.</summary>
        Punch,
        /// <summary>The floor above is a surface: the fall ends on it.</summary>
        Surface,
        /// <summary>An exposed wall top, or a roof that cannot be crossed with no rooftop over it (the
        /// top floor's roof, or one under open air or a wall top): no surface.</summary>
        Blocked,
    }

    /// <summary>Where a fall ends.</summary>
    public enum ABSkyEnd
    {
        /// <summary>On a surface of an upper floor.</summary>
        Surface,
        /// <summary>On the ground floor, after a clear or punched path.</summary>
        Ground,
        /// <summary>No usable surface: a wall top, a footprint that does not fit or straddles floors, or an
        /// uncrossable roof with no rooftop over it.</summary>
        Blocked,
    }

    /// <summary>The result of a trace. <see cref="Band"/> is the band the fall ends on, or for
    /// <see cref="ABSkyEnd.Blocked"/> the band where it stops with nothing to stand on
    /// (bandCount when the top floor's roof refuses it, -1 when the footprint does not fit).</summary>
    public readonly struct ABSkyTraceResult
    {
        public readonly ABSkyEnd End;
        public readonly int Band;
        public readonly IntVec3 Cell;
        /// <summary>Roof layers the fall breaks on its way, over the whole footprint.</summary>
        public readonly int Punches;

        public ABSkyTraceResult(ABSkyEnd end, int band, IntVec3 cell, int punches)
        {
            End = end;
            Band = band;
            Cell = cell;
            Punches = punches;
        }

        public bool Lands => End != ABSkyEnd.Blocked;

        public override string ToString() => End + "@" + Band + " " + Cell + (Punches > 0 ? " punches " + Punches : "");
    }

    /// <summary>
    /// The one read-only vertical trace for things falling onto a banded map (#163). Callers keep
    /// their own horizontal search, roof permission and validation; this only answers where a fall
    /// in a column or footprint ends. It reads the live roof grid and edifices, not only the derived
    /// sky terrain, so a rooftop whose roof is gone is not a surface.
    ///
    /// Rules, from the top floor down: open air passes; an exposed wall (a roof holder with no roof)
    /// is neither a landing nor a path; a roof over a roof holder is never punched;
    /// a roof that cannot be crossed (thick, over a roof holder, or thin without permission) is a
    /// surface only where rooftop terrain lies over it, and otherwise blocks the fall: the top floor's
    /// own roof, or a roof under open air or a wall top, stops the fall with nothing to stand on. A
    /// finished floor or anything standing on a rooftop is a surface. With "Ground floor only" every
    /// column ends on the ground floor.
    /// </summary>
    public static class ABSkyTrace
    {
        /// <summary>The same horizontal cell on another band. A gap row counts as the floor's top row.</summary>
        public static IntVec3 OnBand(ABBandMap bands, IntVec3 c, int band)
        {
            return new IntVec3(c.x, 0, band * bands.Slot + LocalZ(bands, c));
        }

        public static int LocalZ(ABBandMap bands, IntVec3 c)
        {
            return Math.Min(c.z % bands.Slot, bands.bandHeight - 1);
        }

        /// <summary>What the fall meets on its way into <paramref name="c"/>, which must be on the ground
        /// floor or above, outside a gap.</summary>
        public static ABSkyLayer LayerAbove(Map map, ABBandMap bands, IntVec3 c, bool canRoofPunch)
        {
            int band = bands.BandOf(c);
            bool top = band == bands.bandCount - 1;
            // Whether the cell above can hold anything: the top floor has nothing above it, and
            // open air or a wall top is no surface even when a roof lies under it.
            bool upperSurface = false;
            if (!top)
            {
                IntVec3 above = c + new IntVec3(0, 0, bands.Slot);
                // Open air and a wall top are never surfaces. A pod doesn't break a rooftop
                // that has a pawn or building on it.
                TerrainDef terrain = above.GetTerrain(map);
                if (!ABBands.SeesThrough(terrain)
                    && (!ABBands.IsRooftop(terrain) || ABSkySync.RooftopOccupant(map, above) != null))
                {
                    return ABSkyLayer.Surface;
                }
                upperSurface = ABBands.IsRooftop(terrain);
            }
            RoofDef roof = c.GetRoof(map);
            bool support = c.GetEdifice(map)?.def.holdsRoof == true;
            if (roof == null)
            {
                return support ? ABSkyLayer.Blocked : ABSkyLayer.Open;
            }
            if (roof.isThickRoof || support || !canRoofPunch)
            {
                return upperSurface ? ABSkyLayer.Surface : ABSkyLayer.Blocked;
            }
            return ABSkyLayer.Punch;
        }

        /// <summary>True when a fall continues into <paramref name="c"/>.</summary>
        public static bool Crosses(Map map, ABBandMap bands, IntVec3 c, bool canRoofPunch)
        {
            ABSkyLayer layer = LayerAbove(map, bands, c, canRoofPunch);
            return layer == ABSkyLayer.Open || layer == ABSkyLayer.Punch;
        }

        /// <summary>The fall in one column: x and the row within a floor.</summary>
        public static ABSkyTraceResult Column(Map map, ABBandMap bands, int x, int localZ, bool canRoofPunch) =>
            ColumnFrom(map, bands, x, localZ, canRoofPunch, bands.bandCount - 1);

        internal static ABSkyTraceResult ColumnFrom(Map map, ABBandMap bands, int x, int localZ,
            bool canRoofPunch, int fromBand)
        {
            int slot = bands.Slot;
            if (!ABRandomFloors.AnyFloor(map))
            {
                return new ABSkyTraceResult(ABSkyEnd.Ground, bands.surfaceBand,
                    new IntVec3(x, 0, bands.surfaceBand * slot + localZ), 0);
            }
            int punches = 0;
            for (int band = fromBand; band >= bands.surfaceBand; band--)
            {
                IntVec3 c = new IntVec3(x, 0, band * slot + localZ);
                switch (LayerAbove(map, bands, c, canRoofPunch))
                {
                    case ABSkyLayer.Open:
                        continue;
                    case ABSkyLayer.Punch:
                        punches++;
                        continue;
                    case ABSkyLayer.Surface:
                        return new ABSkyTraceResult(ABSkyEnd.Surface, band + 1, c + new IntVec3(0, 0, slot), punches);
                    default:
                        return new ABSkyTraceResult(ABSkyEnd.Blocked, band + 1,
                            band + 1 < bands.bandCount ? c + new IntVec3(0, 0, slot) : IntVec3.Invalid, punches);
                }
            }
            return new ABSkyTraceResult(ABSkyEnd.Ground, bands.surfaceBand,
                new IntVec3(x, 0, bands.surfaceBand * slot + localZ), punches);
        }

        /// <summary>The fall in the column of <paramref name="c"/>, which may be on any band or a gap.</summary>
        public static ABSkyTraceResult Column(Map map, ABBandMap bands, IntVec3 c, bool canRoofPunch)
        {
            return Column(map, bands, c.x, LocalZ(bands, c), canRoofPunch);
        }

        /// <summary>
        /// The fall of a footprint placed by <paramref name="center"/>, <paramref name="rot"/> and
        /// <paramref name="size"/> as GenAdj places it, measured within one floor. The footprint stops
        /// at the highest layer any of its cells meets, and lands only when every cell ends on that
        /// same floor with something under it. A footprint that leaves the floor's rows, hangs over
        /// a lower cell or rests on a wall top is blocked.
        /// </summary>
        public static ABSkyTraceResult Footprint(Map map, ABBandMap bands, IntVec3 center, Rot4 rot, IntVec2 size,
            bool canRoofPunch)
        {
            IntVec3 local = OnBand(bands, center, bands.surfaceBand);
            CellRect rect = GenAdj.OccupiedRect(local, rot, size);
            int baseZ = bands.surfaceBand * bands.Slot;
            if (rect.minX < 0 || rect.maxX >= map.Size.x || rect.minZ < baseZ || rect.maxZ >= baseZ + bands.bandHeight)
            {
                return new ABSkyTraceResult(ABSkyEnd.Blocked, -1, IntVec3.Invalid, 0);
            }
            int stop = -1;
            int punches = 0;
            bool coherent = true;
            int first = int.MinValue;
            foreach (IntVec3 c in rect)
            {
                ABSkyTraceResult r = Column(map, bands, c.x, c.z - baseZ, canRoofPunch);
                punches += r.Punches;
                if (first == int.MinValue)
                {
                    first = r.Band;
                }
                if (!r.Lands || r.Band != first)
                {
                    coherent = false;
                }
                stop = Math.Max(stop, r.Band);
            }
            IntVec3 cell = stop >= 0 && stop < bands.bandCount ? OnBand(bands, center, stop) : IntVec3.Invalid;
            if (!coherent)
            {
                return new ABSkyTraceResult(ABSkyEnd.Blocked, stop, cell, punches);
            }
            return new ABSkyTraceResult(stop == bands.surfaceBand ? ABSkyEnd.Ground : ABSkyEnd.Surface, stop, cell, punches);
        }

        /// <summary>The rotation a skyfaller lands with: vanilla's Skyfaller.SpawnSetup takes the first
        /// content's rotation when the def is rotatable.</summary>
        public static Rot4 EffectiveRotation(Skyfaller skyfaller, Rot4 requested)
        {
            ThingOwner contents = skyfaller.GetDirectlyHeldThings();
            return skyfaller.def.rotatable && contents != null && contents.Count > 0 ? contents[0].Rotation : requested;
        }
    }
}

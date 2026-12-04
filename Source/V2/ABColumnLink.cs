using System;
using System.Collections.Generic;
using RimWorld;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// Decides which column carriers join across floors. Every host adapter asks
    /// <see cref="AppendPartners"/> and adapts the answer to its own rebuild.
    ///
    /// A column spawns a carrier per enabled network in its own cell and in the cell one
    /// floor up. Columns share carriers where they stack, so a spawned carrier does not mean
    /// an edge exists. The edge between a cell and the cell one floor up exists only while
    /// a spawned column in the lower cell has that network enabled.
    ///
    /// Floors are one Slot apart in z (band height plus gutter), not one band height.
    /// </summary>
    public static class ABColumnLink
    {
        /// <summary>The two cells a carrier at <paramref name="cell"/> could pair with.
        /// Invalid where the band does not exist, the cell is off-map, or it lands in a
        /// gutter.</summary>
        public static bool TryPartnerCells(Map map, IntVec3 cell, out IntVec3 up, out IntVec3 down)
        {
            up = IntVec3.Invalid;
            down = IntVec3.Invalid;
            ABBandMap bands = ABBands.CompOf(map);
            if (bands == null || !bands.Banded)
            {
                return false;
            }
            int slot = bands.Slot;
            int band = bands.BandOf(cell);
            IntVec3 u = new IntVec3(cell.x, 0, cell.z + slot);
            IntVec3 d = new IntVec3(cell.x, 0, cell.z - slot);
            if (u.InBounds(map) && !bands.InGutter(u) && bands.BandOf(u) == band + 1)
            {
                up = u;
            }
            if (d.InBounds(map) && !bands.InGutter(d) && bands.BandOf(d) == band - 1)
            {
                down = d;
            }
            return up.IsValid || down.IsValid;
        }

        /// <summary>True when a spawned column in <paramref name="lowerCell"/> has
        /// <paramref name="network"/> enabled, which joins that cell to the one a floor up.</summary>
        public static bool EdgeEnabled(Map map, IntVec3 lowerCell, string network)
        {
            if (map == null || !lowerCell.IsValid || !lowerCell.InBounds(map))
            {
                return false;
            }
            List<Thing> here = lowerCell.GetThingList(map);
            for (int i = 0; i < here.Count; i++)
            {
                if (here[i] is Building_ABColumn column && column.Spawned
                    && column.IsNetworkEnabled(network))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>Append the carriers this one is joined to one floor up or down. The up
        /// edge needs an enabled column in this cell and the down edge one in the cell
        /// below, so both ends of an edge give the same answer.</summary>
        public static void AppendPartners(Thing t, List<Thing> into)
        {
            if (into == null || !ABGuard.On(ABGuard.Utilities))
            {
                return;
            }
            try
            {
                ABCarrierExt ext = t?.def?.GetModExtension<ABCarrierExt>();
                if (ext == null || t.Map == null || ext.network.NullOrEmpty())
                {
                    return;
                }
                if (!TryPartnerCells(t.Map, t.Position, out IntVec3 up, out IntVec3 down))
                {
                    return;
                }
                if (up.IsValid && EdgeEnabled(t.Map, t.Position, ext.network))
                {
                    AddAt(t.Map, up, ext.network, into);
                }
                if (down.IsValid && EdgeEnabled(t.Map, down, ext.network))
                {
                    AddAt(t.Map, down, ext.network, into);
                }
            }
            catch (Exception e)
            {
                ABGuard.Disable(ABGuard.Utilities, e, "column link", t);
            }
        }

        /// <summary>Tell the host networks that the edge from <paramref name="lowerCell"/> to
        /// the cell one floor up changed. A carrier that stays spawned gives the host no
        /// spawn or despawn to react to, so each adapter rebuilds from the spawned carriers
        /// at both ends. <paramref name="afterLoad"/> limits this to hosts that link
        /// carriers while things spawn; the rest rebuild after load on their own.
        /// <paramref name="skipPipeSystem"/> is for callers that rebuild VE pipes once for
        /// the whole map instead.</summary>
        public static void NotifyEdgeChanged(Map map, IntVec3 lowerCell, ABNetwork network,
            bool afterLoad = false, bool skipPipeSystem = false)
        {
            if (map == null || network?.carrier == null || !ABGuard.On(ABGuard.Utilities))
            {
                return;
            }
            List<Thing> carriers = new List<Thing>(2);
            AddCarrier(map, lowerCell, network.carrier, carriers);
            IntVec3 up = IntVec3.Invalid;
            if (TryPartnerCells(map, lowerCell, out IntVec3 partner, out _))
            {
                up = partner;
                AddCarrier(map, up, network.carrier, carriers);
            }
            // One host failing should not skip the others.
            if (!afterLoad)
            {
                Notify(map, "power", () => Patch_PowerNetMaker_ABRiserLink.NotifyCarriersChanged(carriers));
                Notify(map, "RimIOT", () => RimIOTCompat.NotifyCarriersChanged(map, network));
            }
            Notify(map, "Dubwise", () => Patch_DubsPipes_ABRiserLink.NotifyCarriersChanged(map, carriers));
            if (!skipPipeSystem)
            {
                Notify(map, "PipeSystem", () => Patch_PipeSystem_ABRiserLink.NotifyEdgeChanged(map, lowerCell, up, network));
            }
            Notify(map, "Eccentric", () => EccentricGridCompat.NotifyCarriersChanged(map, carriers));
        }

        /// <summary>Runs one host's rebuild. A failure is logged and skipped rather than
        /// tripping the Utilities guard, which would also stop AppendPartners and leave
        /// every later rebuild without cross-floor links.</summary>
        internal static void Notify(Map map, string host, Action notify)
        {
            try
            {
                notify();
            }
            catch (Exception e)
            {
                // Once per host and map, and again after an in-game hour, so a
                // repeat on another map or later on is still reported.
                int tick = Find.TickManager?.TicksGame ?? 0;
                string key = host + "/" + (map?.uniqueID ?? -1);
                if (!lastErrorTick.TryGetValue(key, out int last) || tick - last >= GenDate.TicksPerHour)
                {
                    lastErrorTick[key] = tick;
                    Log.Error(ABLog.Tag + " column edge rebuild for " + host + " on map "
                        + (map?.uniqueID ?? -1) + " threw: " + e);
                }
            }
        }

        private static readonly Dictionary<string, int> lastErrorTick = new Dictionary<string, int>();

        private static void AddCarrier(Map map, IntVec3 cell, ThingDef carrier, List<Thing> into)
        {
            if (!cell.IsValid || !cell.InBounds(map))
            {
                return;
            }
            List<Thing> here = cell.GetThingList(map);
            for (int i = 0; i < here.Count; i++)
            {
                if (here[i].def == carrier && here[i].Spawned)
                {
                    into.Add(here[i]);
                    return;
                }
            }
        }

        private static void AddAt(Map map, IntVec3 cell, string network, List<Thing> into)
        {
            if (!cell.IsValid)
            {
                return;
            }
            List<Thing> here = cell.GetThingList(map);
            for (int i = 0; i < here.Count; i++)
            {
                Thing candidate = here[i];
                ABCarrierExt ext = candidate.def?.GetModExtension<ABCarrierExt>();
                if (ext == null || ext.network != network)
                {
                    continue;
                }
                if (!candidate.Spawned || into.Contains(candidate))
                {
                    continue;
                }
                into.Add(candidate);
            }
        }
    }
}

using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RimWorld;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>Joins the native Dubwise pipe networks after they rebuild their local grids.</summary>
    [HarmonyPatch]
    public static class Patch_DubsPipes_ABRiserLink
    {
        /// <summary>Reflection handles for one host mod, resolved once per map-component
        /// type. Null entries mean "this family is not installed", which is the normal case
        /// for two of the three.</summary>
        private sealed class Family
        {
            public readonly Dictionary<int, string> gridLayers = new Dictionary<int, string>();
            public FieldInfo pipeGrid, cachedPipes, netId, netType, cells;
            public PropertyInfo pipeMode, gridId, closed;
            public MethodInfo rebuild, tickAir;
            public FieldInfo pipeNets;      // Net[] on the map component
            public Type compPipe;           // <Mod>.CompPipe
            public FieldInfo pipeNetRef;    // Net on CompPipe
            public FieldInfo pipedThings;   // ICollection on Net
            public MethodInfo initNet;      // Net.InitNet()
            public MethodInfo addThing;     // PipedThings.Add(T), resolved on first use
            public MethodInfo dirtyAll;     // <MapComp>.DirtyAllPipeGrids()
            public MethodInfo regen;        // <MapComp>.RegenPipeGrids()
            public string prefix;           // our network-id prefix, e.g. "DBH."
            public string name;             // for the report
            public int rebuilds, joins, drops;
            public string skip = "(none)";
        }

        internal const string DchHeatingNetworkId = DchNamespace + ".Heating";
        private const string DchNamespace = "DubsCentralHeating";
        private static readonly Dictionary<Type, Family> families = new Dictionary<Type, Family>();
        private static (Type host, MethodInfo dirty, object layer) dchHeatingGrid;

        public static string CounterReport()
        {
            if (families.Count == 0)
            {
                return "    (no Dubwise host installed)";
            }
            StringBuilder sb = new StringBuilder();
            foreach (Family f in families.Values)
            {
                sb.AppendLine("    " + f.name + ": rebuilds=" + f.rebuilds
                    + " joins=" + f.joins + " dropped=" + f.drops + " | skip: " + f.skip);
            }
            return sb.ToString().TrimEnd();
        }

        /// <summary>A short identity for the net a riser currently sits on, for the report.
        /// Two ends showing the SAME id means the merge worked and the fault is downstream;
        /// different ids means the merge did not take.</summary>
        public static string DescribeNet(Thing t)
        {
            try
            {
                foreach (Family fam in families.Values)
                {
                    object net = NetOf(fam, t);
                    if (net == null)
                    {
                        continue;
                    }
                    return net.GetType().Name + "#" + net.GetHashCode()
                        + " things=" + CountOf(fam.pipedThings.GetValue(net));
                }
            }
            catch
            {
                // diagnostics must never be the thing that throws
            }
            return null;
        }

        /// <summary>
        /// ⚠ THE NETWORK-ID PREFIX IS DERIVED, NEVER HAND-WRITTEN. The riser era authored
        /// ids in XML as "DBH.Sewage", so this table carried the literal "DBH." - and the
        /// moment §62's probe started BUILDING ids from the host namespace
        /// ("DubsBadHygiene.Sewage"), that literal matched nothing at all. Every Bad
        /// Hygiene merge was skipped by the filter before it could record a decline, so the
        /// field report read `joins=0 | skip: (none)`: no work done and no reason given.
        /// Deriving the prefix from the same namespace the probe uses makes the two
        /// physically incapable of drifting apart again.
        /// </summary>
        private static readonly (string comp, string net)[] Hosts =
        {
            (DchNamespace + ".HygienePipeMapComp", DchNamespace + ".PlumbingNet"),
            ("DubsBadHygiene.HygienePipeMapComp", "DubsBadHygiene.PlumbingNet"),
            ("Rimefeller.MapComponent_Rimefeller", "Rimefeller.PipelineNet"),
            ("Rimatomics.MapComponent_Rimatomics", "Rimatomics.BasePipeNet")
        };

        private static bool Prepare()
        {
            return TargetsInternal().Count > 0;
        }

        private static IEnumerable<MethodBase> TargetMethods()
        {
            return TargetsInternal();
        }

        private static List<MethodBase> TargetsInternal()
        {
            List<MethodBase> found = new List<MethodBase>();
            foreach ((string compName, string netName) in Hosts)
            {
                Type mapComp = AccessTools.TypeByName(compName);
                Type net = AccessTools.TypeByName(netName);
                if (mapComp == null || net == null)
                {
                    continue;
                }
                bool isDch = mapComp.Namespace == DchNamespace;
                // The standalone fix and its bundled copy both ship this patch class.
                if (isDch && AccessTools.TypeByName("Zades.AASBDchHeatingFix.HeatingNetworks") != null)
                    continue;

                MethodInfo rebuild = AccessTools.Method(mapComp, "RebuildPipeGrid", new[] { typeof(int) });
                Type comp = AccessTools.TypeByName(compName.Split('.')[0] + ".CompPipe");
                FieldInfo nets = AccessTools.Field(mapComp, "PipeNets");
                FieldInfo netRef = comp != null ? AccessTools.Field(comp, "pipeNetRef") : null;
                FieldInfo things = AccessTools.Field(net, "PipedThings");
                MethodInfo init = AccessTools.Method(net, "InitNet");
                if (rebuild == null || nets == null || netRef == null || things == null || init == null)
                {
                    Log.Warning(ABLog.Tag + " " + compName + " is present but its pipe internals did not "
                        + "resolve; cross-level pipes are disabled for it.");
                    continue;
                }
                Family family = new Family
                {
                    pipeNets = nets, compPipe = comp, pipeNetRef = netRef,
                    pipedThings = things, initNet = init,
                    prefix = compName.Split('.')[0] + ".",
                    name = compName.Split('.')[0],
                    dirtyAll = AccessTools.Method(mapComp, "DirtyAllPipeGrids"),
                    regen = AccessTools.Method(mapComp, "RegenPipeGrids")
                };
                ConfigureGridLayers(mapComp, net, family);
                MethodInfo changed = family.gridLayers.Count > 0
                    ? AccessTools.Method(mapComp, "RebuildChangedNets", new[] { typeof(int) })
                    : null;
                if (isDch)
                {
                    Type pipeType = family.pipeMode?.PropertyType;
                    MethodInfo dirty = pipeType == null ? null
                        : AccessTools.Method(mapComp, "DirtyPipeGrid", new[] { pipeType });
                    if (changed == null || dirty == null || family.cells?.FieldType != typeof(HashSet<IntVec3>))
                    {
                        Log.Warning(ABLog.Tag + " Could not bind Dubs Central Heating riser rebuilds.");
                        continue;
                    }
                    dchHeatingGrid = (mapComp, dirty, Enum.Parse(pipeType, "Heating"));
                }

                family.rebuild = rebuild;
                families[mapComp] = family;
                found.Add(rebuild);
                if (changed != null)
                    found.Add(changed);
            }
            return found;
        }

        private static void ConfigureGridLayers(Type mapComp, Type net, Family family)
        {
            string[] layerNames = family.name switch
            {
                DchNamespace => new[] { "Heating" },
                "DubsBadHygiene" => new[] { "Air", "Sewage", "Heating", "Water" },
                "Rimefeller" => new[] { "Oil" },
                "Rimatomics" => new[] { "ColdWater", "Cooling", "Steam", "HighVoltage", "Loom" },
                _ => Array.Empty<string>()
            };
            if (layerNames.Length == 0)
                return;

            family.pipeMode = AccessTools.Property(family.compPipe, "mode");
            family.closed = AccessTools.Property(family.compPipe, "closed");
            family.gridId = AccessTools.Property(family.compPipe, "GridID");
            family.pipeGrid = AccessTools.Field(mapComp, "PipeGrid");
            family.cachedPipes = AccessTools.Field(mapComp, "cachedPipes");
            family.netId = AccessTools.Field(net, "NetID");
            family.netType = AccessTools.Field(net, "NetType");
            family.cells = AccessTools.Field(net, "cells");
            if (family.pipeMode?.PropertyType.IsEnum != true || family.closed?.PropertyType != typeof(bool)
                || family.gridId?.PropertyType != typeof(int) || family.gridId.GetSetMethod(true) == null
                || family.pipeGrid?.FieldType != typeof(int[,]) || family.cachedPipes == null
                || family.netId?.FieldType != typeof(int) || family.netType?.FieldType != typeof(int))
            {
                Log.Warning(ABLog.Tag + " Cannot resolve grid ownership for " + family.name);
                return;
            }

            foreach (string layer in layerNames)
                if (Enum.IsDefined(family.pipeMode.PropertyType, layer))
                    family.gridLayers.Add(Convert.ToInt32(Enum.Parse(family.pipeMode.PropertyType, layer)),
                        family.prefix + layer);
            if (family.name == "DubsBadHygiene")
                family.tickAir = AccessTools.Method(net, "TickAircon", Type.EmptyTypes);
        }

        private static Family FamilyFor(object holder)
        {
            Family family = null;
            for (Type type = holder?.GetType(); type != null && family == null; type = type.BaseType)
                families.TryGetValue(type, out family);
            return family;
        }

        private static bool Prefix(object __instance, MethodBase __originalMethod, int P)
        {
            if (__originalMethod.Name != "RebuildChangedNets" || !ABGuard.On(ABGuard.Utilities)
                || !(__instance is MapComponent host) || !ABBands.Banded(host.map))
                return true;

            Family family = FamilyFor(__instance);
            if (family == null || !family.gridLayers.ContainsKey(P))
                return true;

            // An incremental rebuild can leave the former cross-floor component
            // partly registered. Rebuild the edited layer before reconnecting it.
            family.rebuild.Invoke(__instance, new object[] { P });
            return false;
        }

        private static void Postfix(object __instance, MethodBase __originalMethod, int P)
        {
            if (__originalMethod.Name != "RebuildPipeGrid" || !ABGuard.On(ABGuard.Utilities))
                return;
            try
            {
                Family family = FamilyFor(__instance);
                if (family == null)
                    return;

                family.rebuilds++;
                Map map = (__instance as MapComponent)?.map;
                if (map == null || !ABBands.Banded(map))
                {
                    family.skip = "map null or unbanded";
                    return;
                }

                family.gridLayers.TryGetValue(P, out string layer);
                if (family.name == DchNamespace && layer == null)
                    return;
                // Rimatomics dereferences a valve's last network during native despawn.
                // Its closed valves are excluded from joins but keep that reference.
                if (layer != null && family.name != "Rimatomics")
                {
                    foreach (object pipe in (IEnumerable)family.cachedPipes.GetValue(__instance))
                        if (PipeMode(family, pipe) == P && (bool)family.closed.GetValue(pipe))
                            family.pipeNetRef.SetValue(pipe, null);
                }

                if (layer == DchHeatingNetworkId)
                    MergeHeating(map, family, __instance, P);
                else
                    MergeFor(map, family, __instance, P);
                if (layer == "DubsBadHygiene.Air" && family.tickAir != null)
                    foreach (object network in (Array)family.pipeNets.GetValue(__instance))
                        if ((int)family.netType.GetValue(network) == P)
                            family.tickAir.Invoke(network, null);
            }
            catch (Exception e)
            {
                ABGuard.Disable(ABGuard.Utilities, e, "Dubwise pipe riser merge");
            }
        }

        private static int PipeMode(Family family, object pipe) =>
            Convert.ToInt32(family.pipeMode.GetValue(pipe));

        internal static void NotifyHeatingRiserChanged(Map map)
        {
            var (host, dirty, layer) = dchHeatingGrid;
            if (host == null || map == null || !ABGuard.On(ABGuard.Utilities))
                return;

            try
            {
                if (map.GetComponent(host) is MapComponent component)
                    dirty.Invoke(component, new[] { layer });
            }
            catch (Exception e)
            {
                ABGuard.Disable(ABGuard.Utilities, e, "Dubs Central Heating riser change");
            }
        }

        private static void MergeHeating(Map map, Family family, object holder, int layer)
        {
            ThingDef carrier = ABColumnNetworks.ById(DchHeatingNetworkId)?.carrier;
            if (carrier == null)
                return;

            foreach (Thing lower in map.listerThings.ThingsOfDef(carrier))
            {
                // Stacked risers share carriers. Each edge needs an enabled riser at its lower end.
                if (!lower.Spawned || !HasHeatingRiser(map, lower.Position)
                    || !ABColumnLink.TryPartnerCells(map, lower.Position, out IntVec3 up, out _) || !up.IsValid)
                    continue;

                foreach (Thing upper in up.GetThingList(map))
                {
                    if (upper.def == carrier && upper.Spawned)
                    {
                        Join(family, holder, lower, upper, layer);
                        break;
                    }
                }
            }
        }

        private static bool HasHeatingRiser(Map map, IntVec3 cell)
        {
            foreach (Thing thing in cell.GetThingList(map))
                if (thing is Building_ABColumn riser && riser.Spawned && riser.IsNetworkEnabled(DchHeatingNetworkId))
                    return true;

            return false;
        }

        private static readonly List<Thing> partners = new List<Thing>();

        private static void MergeFor(Map map, Family fam, object holder, int rebuiltLayer)
        {
            // Both ends of a link are the SAME carrier def now, so this walks every pair
            // twice - once from each end. Harmless: the second visit lands in Join's
            // "already the same net" early-out.
            List<ABNetwork> nets = ABColumnNetworks.All;
            int matched = 0;
            int carriers = 0;
            for (int i = 0; i < nets.Count; i++)
            {
                ABNetwork n = nets[i];
                if (n.carrier == null || n.id == null || !n.id.StartsWith(fam.prefix))
                {
                    continue;
                }
                bool gridAware = fam.gridLayers.ContainsValue(n.id);
                if (gridAware && (!fam.gridLayers.TryGetValue(rebuiltLayer, out string id) || id != n.id))
                    continue;
                matched++;
                List<Thing> here = map.listerThings.ThingsOfDef(n.carrier);
                carriers += here.Count;
                for (int j = 0; j < here.Count; j++)
                {
                    partners.Clear();
                    ABColumnLink.AppendPartners(here[j], partners);
                    for (int k = 0; k < partners.Count; k++)
                    {
                        Join(fam, holder, here[j], partners[k], gridAware ? rebuiltLayer : -1);
                    }
                }
            }
            // ⚠ RULE 31, ADDED THE HARD WAY. Without these two lines the prefix mismatch
            // above was INVISIBLE: the filter rejected every network, the loop never
            // reached a decline point, and the report showed `joins=0 | skip: (none)` -
            // no work and no reason. A filter that can reject everything must say so.
            if (matched == 0)
            {
                fam.skip = "NO NETWORK ID STARTS WITH '" + fam.prefix
                    + "' - prefix/probe-id mismatch, nothing was even considered";
            }
            else if (carriers == 0)
            {
                fam.skip = matched + " network(s) matched the prefix, but no carrier of "
                    + "theirs is spawned on this map (no column, or its toggle is off)";
            }
        }

        /// <summary>Fold the partner's net into the anchor's, then delete the loser.
        ///
        /// ⚠ THE HOLDER IS `__instance`, NOT A LOOKUP. An earlier version re-found the map
        /// component from `pipeNets.DeclaringType` - which is the ABSTRACT
        /// `UniversalPipeMapComp` base for Rimefeller and Rimatomics, so `GetComponent` on it
        /// could miss and the losing net was never removed from the array. The component that
        /// just rebuilt its own grid is sitting right there in `__instance`; use it.</summary>
        private static void Join(Family fam, object holder, Thing anchor, Thing partner, int layer)
        {
            fam.joins++;
            object keep = NetOf(fam, anchor, layer);
            object drop = NetOf(fam, partner, layer);
            if (keep == null || drop == null)
            {
                fam.skip = "net was null (keep=" + (keep != null) + " drop=" + (drop != null)
                    + ") - the riser's CompPipe has no pipeNetRef yet";
                return;
            }
            if (ReferenceEquals(keep, drop))
            {
                fam.skip = "already the same net - nothing to merge";
                return;
            }
            if (layer >= 0)
            {
                Array registered = (Array)fam.pipeNets.GetValue(holder);
                if ((int)fam.netType.GetValue(keep) != layer || (int)fam.netType.GetValue(drop) != layer
                    || Array.IndexOf(registered, keep) < 0 || Array.IndexOf(registered, drop) < 0)
                    return;
            }
            object keepThings = fam.pipedThings.GetValue(keep);
            // ⚠ DO NOT CAST TO NON-GENERIC ICollection. `PipedThings` is a
            // HashSet<ThingWithComps>, and HashSet<T> implements ICollection<T> but NOT the
            // non-generic System.Collections.ICollection - unlike List<T>, which does both.
            // An `is ICollection` guard therefore fails on every single call and the merge
            // silently never runs. Only IEnumerable is safe to lean on here.
            if (keepThings == null || !(fam.pipedThings.GetValue(drop) is IEnumerable dropThings))
            {
                fam.skip = "PipedThings was null or not enumerable";
                return;
            }
            MethodInfo add = AddMethodFor(fam, keepThings);
            if (add == null)
            {
                fam.skip = "no single-argument Add on " + keepThings.GetType().Name;
                return;
            }
            // Snapshot: the loser's set is read while the winner's is written. They are
            // different objects today, but copying first makes that independent of whether a
            // future host ever shares one instance between nets.
            List<object> moving = new List<object>();
            foreach (object t in dropThings)
            {
                moving.Add(t);
            }
            if (layer >= 0 && fam.cells?.GetValue(keep) is HashSet<IntVec3> keepCells
                && fam.cells.GetValue(drop) is HashSet<IntVec3> dropCells)
                keepCells.UnionWith(dropCells);
            for (int i = 0; i < moving.Count; i++)
            {
                add.Invoke(keepThings, new[] { moving[i] });
                RepointPipes(fam, holder, moving[i], keep, drop, layer);
            }
            RemoveNet(fam, holder, drop);
            fam.initNet.Invoke(keep, null);
        }

        /// <summary>`Add` resolved by shape rather than by name-plus-signature, so it works
        /// whatever element type a host used. Cached per family - this runs inside a network
        /// rebuild.</summary>
        private static MethodInfo AddMethodFor(Family fam, object collection)
        {
            if (fam.addThing != null)
            {
                return fam.addThing;
            }
            MethodInfo[] all = collection.GetType().GetMethods();
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i].Name == "Add" && all[i].GetParameters().Length == 1)
                {
                    fam.addThing = all[i];
                    break;
                }
            }
            return fam.addThing;
        }

        /// <summary>Count without assuming a non-generic interface. See the warning in Join.</summary>
        private static int CountOf(object collection)
        {
            if (collection == null)
            {
                return -1;
            }
            PropertyInfo p = collection.GetType().GetProperty("Count");
            return p != null ? (int)p.GetValue(collection) : -1;
        }

        private static object NetOf(Family fam, Thing t, int layer = -1)
        {
            if (!(t is ThingWithComps twc))
            {
                return null;
            }
            for (int i = 0; i < twc.AllComps.Count; i++)
            {
                ThingComp pipe = twc.AllComps[i];
                if (fam.compPipe.IsInstanceOfType(pipe) && (layer < 0
                    || (PipeMode(fam, pipe) == layer && !(bool)fam.closed.GetValue(pipe))))
                    return fam.pipeNetRef.GetValue(pipe);
            }
            return null;
        }

        private static void RepointPipes(Family fam, object holder, object thing, object net, object drop, int layer)
        {
            if (!(thing is ThingWithComps twc))
            {
                return;
            }
            for (int i = 0; i < twc.AllComps.Count; i++)
            {
                ThingComp pipe = twc.AllComps[i];
                if (!fam.compPipe.IsInstanceOfType(pipe) || !ReferenceEquals(fam.pipeNetRef.GetValue(pipe), drop)
                    || (layer >= 0 && PipeMode(fam, pipe) != layer))
                    continue;

                fam.pipeNetRef.SetValue(pipe, net);
                if (layer >= 0)
                {
                    int keepId = (int)fam.netId.GetValue(net);
                    int dropId = (int)fam.netId.GetValue(drop);
                    fam.gridId.SetValue(pipe, keepId);
                    int[,] grid = (int[,])fam.pipeGrid.GetValue(holder);
                    Map map = ((MapComponent)holder).map;
                    foreach (IntVec3 cell in twc.OccupiedRect())
                    {
                        int index = map.cellIndices.CellToIndex(cell);
                        if (grid[layer, index] == dropId)
                            grid[layer, index] = keepId;
                    }
                }
            }
        }

        /// <summary>Drop a net from the map component's array so it stops ticking. Rebuilt
        /// as a new array because the field is a plain `Net[]`, not a List.</summary>
        private static void RemoveNet(Family fam, object holder, object drop)
        {
            if (holder == null)
            {
                return;
            }
            if (!(fam.pipeNets.GetValue(holder) is Array arr))
            {
                return;
            }
            List<object> kept = new List<object>(arr.Length);
            foreach (object n in arr)
            {
                if (!ReferenceEquals(n, drop))
                {
                    kept.Add(n);
                }
            }
            if (kept.Count == arr.Length)
            {
                return;
            }
            Array rebuilt = Array.CreateInstance(arr.GetType().GetElementType(), kept.Count);
            for (int i = 0; i < kept.Count; i++)
            {
                rebuilt.SetValue(kept[i], i);
            }
            fam.pipeNets.SetValue(holder, rebuilt);
            fam.drops++;
        }
    }
}

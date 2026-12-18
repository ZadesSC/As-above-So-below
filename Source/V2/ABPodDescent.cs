using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;
using Verse.Sound;

namespace AsAboveSoBelow
{
    /// <summary>Incoming drop pods on a banded map with sky floors: where they land (ABSkyTrace,
    /// with the caller's roof permission), the upper roofs they break on the way, and the
    /// permission they carry. "Ground floor only" leaves pods to vanilla on the ground floor.</summary>
    internal static class ABPodDescent
    {
        internal static ABBandMap BandsWithSky(Map map)
        {
            if (map == null || Current.ProgramState != ProgramState.Playing || !ABRandomFloors.AnyFloor(map))
            {
                return null;
            }
            ABBandMap bands = ABBands.CompOf(map);
            return bands != null && bands.Banded && bands.bandCount > bands.surfaceBand + 1 ? bands : null;
        }

        private static IntVec3 OnBand(ABBandMap bands, IntVec3 c, int band) => ABSkyTrace.OnBand(bands, c, band);

        /// <summary>The footprint's landing in its column, or Invalid when the fall is blocked or the
        /// footprint would straddle floors or rest partly on a wall top or open air.</summary>
        internal static IntVec3 Resolve(Map map, ABBandMap bands, IntVec3 c, Rot4 rot, IntVec2 size, bool canRoofPunch)
        {
            ABSkyTraceResult r = ABSkyTrace.Footprint(map, bands, c, rot, size, canRoofPunch);
            return r.Lands ? r.Cell : IntVec3.Invalid;
        }

        internal static bool IsLanding(Map map, ABBandMap bands, IntVec3 c, bool canRoofPunch)
        {
            return AllowsLandingBand(map, bands, c) && HasLandingSurface(map, bands, c)
                && Resolve(map, bands, c, Rot4.North, IntVec2.One, canRoofPunch) == c;
        }

        private static bool AllowsLandingBand(Map map, ABBandMap bands, IntVec3 c)
        {
            return bands.BandOf(c) == bands.surfaceBand || ABSkyLanding.SkyFloorsLand(map);
        }

        private static bool HasLandingSurface(Map map, ABBandMap bands, IntVec3 c)
        {
            return c.InBounds(map) && !bands.InGutter(c) && bands.BandOf(c) >= bands.surfaceBand
                && c.GetTerrain(map) != ABDefOf.AB_OpenAir;
        }

        private static bool CanCrossRoofLayer(Map map, ABBandMap bands, IntVec3 c, bool canRoofPunch) =>
            ABSkyTrace.Crosses(map, bands, c, canRoofPunch);

        /// <summary>Whether the footprint can come down at <paramref name="center"/>. The floor, surface and roof rules
        /// always apply. Standability, water and vacuum apply only to a landing the caller did not choose
        /// (<paramref name="callerCell"/> false): a caller's own cell follows the caller's rules, which in vanilla's
        /// random drop fallback and direct spawns admit water and cells that are walkable but not standable.</summary>
        private static bool LandingFits(Map map, ABBandMap bands, IntVec3 center, Rot4 rot, IntVec2 size,
            bool canRoofPunch, bool crossedLandingRoof = false, bool callerCell = false)
        {
            if (!center.IsValid)
            {
                return false;
            }
            int band = bands.BandOf(center);
            foreach (IntVec3 c in GenAdj.OccupiedRect(center, rot, size))
            {
                if (bands.BandOf(c) != band || !HasLandingSurface(map, bands, c))
                {
                    return false;
                }
                bool blocked = crossedLandingRoof ? c.Roofed(map) : !CanCrossRoofLayer(map, bands, c, canRoofPunch);
                if (blocked)
                {
                    return false;
                }
                if (!callerCell)
                {
                    TerrainDef terrain = c.GetTerrain(map);
                    if (!c.Standable(map) || terrain.IsWater || terrain.exposesToVacuum)
                    {
                        return false;
                    }
                }
            }
            return AllowsLandingBand(map, bands, center);
        }

        internal static bool CanLandAt(Map map, ABBandMap bands, IntVec3 cell, Rot4 rotation, IntVec2 size, bool canRoofPunch)
        {
            return LandingFits(map, bands, cell, rotation, size, canRoofPunch)
                && Resolve(map, bands, cell, rotation, size, canRoofPunch) == cell;
        }

        /// <summary>An open landing that also takes the pod's cargo, or Invalid. <paramref name="rejected"/> is a
        /// cell already found too full for the cargo.</summary>
        private static IntVec3 FindOpenLanding(Map map, ABBandMap bands, IntVec3 near, Rot4 rot, IntVec2 size,
            ActiveTransporter transporter, IntVec3 rejected)
        {
            bool allowFogged = near.Fogged(map);
            CargoPlan plan = new CargoPlan();
            bool IsOpen(IntVec3 c) => c != rejected && LandingFits(map, bands, c, rot, size, false)
                && (allowFogged || !c.Fogged(map)) && Resolve(map, bands, c, rot, size, false) == c
                && CargoFits(map, bands, c, transporter, plan);

            // Try the surface in this column, then exposed land nearby on each floor.
            IntVec3 exposed = Resolve(map, bands, near, rot, size, false);
            if (IsOpen(exposed))
            {
                return exposed;
            }
            for (int band = bands.bandCount - 1; band >= bands.surfaceBand; band--)
            {
                if (CellFinder.TryFindRandomCellNear(OnBand(bands, near, band), map, 16,
                    c => bands.BandOf(c) == band && IsOpen(c), out IntVec3 found))
                {
                    return found;
                }
            }
            return CellFinder.TryFindRandomCell(map, IsOpen, out IntVec3 fallback) ? fallback : IntVec3.Invalid;
        }

        private static ActiveTransporter TransporterOf(DropPodIncoming pod) =>
            pod.innerContainer.Count > 0 ? pod.innerContainer[0] as ActiveTransporter : null;

        private static readonly int PlaceNearCells = GenRadial.NumCellsInRadius(12.9f);
        private static readonly int PlaceNearMiddleCells = GenRadial.NumCellsInRadius(3f);

        // GenPlace.PlaceSpotQuality.
        private enum Spot : byte { Unusable, Awful, Bad, Okay, Perfect }

        /// <summary>What a replayed drop has put down so far: things on cells (a stack keeps the room left in it) and
        /// the room taken from stacks already on the map. Nothing on the map changes.</summary>
        private sealed class CargoPlan
        {
            internal readonly List<IntVec3> cells = new List<IntVec3>();
            internal readonly List<Thing> things = new List<Thing>();
            internal readonly List<int> room = new List<int>();
            private readonly List<Thing> filled = new List<Thing>();
            private readonly List<int> filledRoom = new List<int>();

            internal void Clear()
            {
                cells.Clear();
                things.Clear();
                room.Clear();
                filled.Clear();
                filledRoom.Clear();
            }

            internal int RoomOf(Thing stack)
            {
                int i = filled.IndexOf(stack);
                return i >= 0 ? filledRoom[i] : stack.def.stackLimit - stack.stackCount;
            }

            internal void Fill(Thing stack, int count)
            {
                int i = filled.IndexOf(stack);
                if (i < 0)
                {
                    filled.Add(stack);
                    filledRoom.Add(stack.def.stackLimit - stack.stackCount - count);
                }
                else
                {
                    filledRoom[i] -= count;
                }
            }

            internal int ItemsAt(IntVec3 c)
            {
                int n = 0;
                for (int i = 0; i < cells.Count; i++)
                {
                    if (cells[i] == c && things[i].def.category == ThingCategory.Item)
                    {
                        n++;
                    }
                }
                return n;
            }
        }

        /// <summary>Whether a pod landing at <paramref name="center"/> puts down itself and all its item cargo on this
        /// floor. This replays vanilla's drop without changing the map: Skyfaller.SpawnThings places the opened pod
        /// with GenPlace Near from the landing, then ActiveTransporter.PodOpen places each thing Near the pod's own
        /// cell, last first, and destroys whatever finds no spot. Each step uses GenPlace's spot rules and search
        /// order on the map plus what earlier steps put down. A spot off this floor counts as a failure. Pods with
        /// no item cargo or with a wipe mode are not checked.</summary>
        private static bool CargoFits(Map map, ABBandMap bands, IntVec3 center, ActiveTransporter transporter,
            CargoPlan plan = null)
        {
            ActiveTransporterInfo contents = transporter?.Contents;
            if (contents?.innerContainer == null || contents.spawnWipeMode.HasValue)
            {
                return true;
            }
            bool anyItem = false;
            foreach (Thing thing in contents.innerContainer)
            {
                anyItem |= thing.def.category == ThingCategory.Item;
            }
            if (!anyItem)
            {
                return true;
            }
            plan = plan ?? new CargoPlan();
            plan.Clear();
            try
            {
                int band = bands.BandOf(center);
                if (!PlaceNear(map, bands, band, plan, transporter, center, transporter.Rotation, out IntVec3 opened))
                {
                    return false;
                }
                if (contents.despawnPodBeforeSpawningThing)
                {
                    // The pod leaves its cell before the cargo comes out, but the cargo still starts from that cell.
                    plan.Clear();
                }
                Rot4 rot = contents.setRotation ?? Rot4.North;
                for (int i = contents.innerContainer.Count - 1; i >= 0; i--)
                {
                    Thing thing = contents.innerContainer[i];
                    // Pawns take no item slot, but a downed one makes later spots worse.
                    if (!PlaceNear(map, bands, band, plan, thing, opened, rot, out _)
                        && thing.def.category == ThingCategory.Item)
                    {
                        return false;
                    }
                }
                return true;
            }
            finally
            {
                plan.Clear();
            }
        }

        /// <summary>GenPlace.TryPlaceThing in Near mode, replayed into <paramref name="plan"/>.</summary>
        private static bool PlaceNear(Map map, ABBandMap bands, int band, CargoPlan plan, Thing thing, IntVec3 center,
            Rot4 rot, out IntVec3 at)
        {
            at = IntVec3.Invalid;
            bool item = thing.def.category == ThingCategory.Item;
            int limit = thing.def.stackLimit;
            int left = thing.stackCount;
            while (true)
            {
                IntVec3 c = SpotNear(map, plan, thing, center, rot);
                if (!c.IsValid || bands.BandOf(c) != band || bands.InGutter(c))
                {
                    return false;
                }
                at = c;
                int before = left;
                if (limit > 1)
                {
                    foreach (Thing there in c.GetThingList(map))
                    {
                        if (left > 0 && there.CanStackWith(thing))
                        {
                            int taken = Math.Min(left, plan.RoomOf(there));
                            if (taken > 0)
                            {
                                plan.Fill(there, taken);
                                left -= taken;
                            }
                        }
                    }
                    for (int i = 0; i < plan.cells.Count && left > 0; i++)
                    {
                        if (plan.cells[i] == c && plan.room[i] > 0 && plan.things[i].CanStackWith(thing))
                        {
                            int taken = Math.Min(left, plan.room[i]);
                            plan.room[i] -= taken;
                            left -= taken;
                        }
                    }
                }
                int slots = item ? c.GetMaxItemsAllowedInCell(map) - c.GetItemCount(map) - plan.ItemsAt(c) : left + 1;
                if (slots <= 0 && limit <= 1)
                {
                    slots = 1;
                }
                for (int k = 0; k < slots && left > 0; k++)
                {
                    int count = Math.Min(left, limit);
                    plan.cells.Add(c);
                    plan.things.Add(thing);
                    plan.room.Add(limit - count);
                    left -= count;
                }
                if (left <= 0)
                {
                    return true;
                }
                if (left == before)
                {
                    return false;
                }
            }
        }

        /// <summary>GenPlace.TryFindPlaceSpotNear: the best spot in radial order, stopping at the first perfect one,
        /// or at an okay one after the first 9 and the first radius-3 cells.</summary>
        private static IntVec3 SpotNear(Map map, CargoPlan plan, Thing thing, IntVec3 center, Rot4 rot)
        {
            Spot best = Spot.Unusable;
            IntVec3 bestCell = IntVec3.Invalid;
            Room room = center.GetRoom(map);
            for (int i = 0; i < PlaceNearCells; i++)
            {
                if ((i == 9 || i == PlaceNearMiddleCells) && best >= Spot.Okay)
                {
                    break;
                }
                IntVec3 c = center + GenRadial.RadialPattern[i];
                Spot spot = SpotAt(map, plan, thing, c, center, room, rot);
                if (spot > best)
                {
                    best = spot;
                    bestCell = c;
                    if (best == Spot.Perfect)
                    {
                        break;
                    }
                }
            }
            return bestCell;
        }

        /// <summary>GenPlace.PlaceSpotQualityAt with stacking allowed and no validator, counting what
        /// <paramref name="plan"/> has put down. Buildings are not replayed.</summary>
        private static Spot SpotAt(Map map, CargoPlan plan, Thing thing, IntVec3 c, IntVec3 center, Room centerRoom,
            Rot4 rot)
        {
            if (!c.InBounds(map) || !GenSpawn.CanSpawnAt(thing.def, c, map, rot))
            {
                return Spot.Unusable;
            }
            bool item = thing.def.category == ThingCategory.Item;
            bool compress = thing.def.saveCompressible;
            CellRect rect = GenAdj.OccupiedRect(c, rot, thing.def.Size);
            bool stackable = false;
            foreach (IntVec3 x in rect)
            {
                foreach (Thing there in x.GetThingList(map))
                {
                    if (compress && there.def.saveCompressible)
                    {
                        return Spot.Unusable;
                    }
                    stackable |= item && there.def.category == ThingCategory.Item && plan.RoomOf(there) > 0
                        && there.CanStackWith(thing);
                }
                for (int i = 0; i < plan.cells.Count; i++)
                {
                    if (plan.cells[i] == x)
                    {
                        Thing put = plan.things[i];
                        if (compress && put.def.saveCompressible)
                        {
                            return Spot.Unusable;
                        }
                        stackable |= item && plan.room[i] > 0 && put.CanStackWith(thing);
                    }
                }
            }
            if (item && !stackable && c.GetItemCount(map) + plan.ItemsAt(c) >= c.GetMaxItemsAllowedInCell(map))
            {
                return Spot.Unusable;
            }
            if (c.GetEdifice(map) is IHaulDestination storage && !storage.Accepts(thing))
            {
                return Spot.Unusable;
            }
            if (c.GetRoom(map) != centerRoom)
            {
                return map.reachability.CanReach(center, c, PathEndMode.OnCell, TraverseMode.PassDoors, Danger.Deadly)
                    ? Spot.Bad : Spot.Awful;
            }
            if (stackable)
            {
                return Spot.Perfect;
            }
            bool downed = thing is Pawn pawn && pawn.Downed;
            Spot spot = Spot.Perfect;
            foreach (IntVec3 x in rect)
            {
                foreach (Thing there in x.GetThingList(map))
                {
                    if (WorseSpot(there, downed, ref spot))
                    {
                        return Spot.Bad;
                    }
                }
                for (int i = 0; i < plan.cells.Count; i++)
                {
                    if (plan.cells[i] == x && WorseSpot(plan.things[i], downed, ref spot))
                    {
                        return Spot.Bad;
                    }
                }
            }
            return spot;
        }

        private static bool WorseSpot(Thing there, bool downed, ref Spot spot)
        {
            ThingDef def = there.def;
            if (def.Fillage == FillCategory.Full || def.preventDroppingThingsOn || def.IsDoor
                || there is Building_WorkTable || there is Pawn other && (other.Downed || downed))
            {
                return true;
            }
            if (def.category == ThingCategory.Plant && def.selectable && spot > Spot.Okay)
            {
                spot = Spot.Okay;
            }
            return false;
        }

        // The contents of the pod being created without roof punching. Only the pod that
        // carries these contents takes the restriction, so a pod another mod creates in
        // the meantime keeps its own.
        [ThreadStatic]
        private static ActiveTransporterInfo noPunchContents;

        private sealed class Flight
        {
            internal bool canRoofPunch = true;
            internal int nextUpperBand = -1;
            internal int retryAt;
            // The pod is on the cell its caller spawned it at, which is that column's landing.
            internal bool callerCell;
            // The mod chose this landing, so its cargo has to fit there at impact.
            internal bool picked;
        }

        private static readonly ConditionalWeakTable<DropPodIncoming, Flight> flights =
            new ConditionalWeakTable<DropPodIncoming, Flight>();

        private static void MakeDropPodAt(IntVec3 c, Map map, ActiveTransporterInfo info, Faction faction, bool canRoofPunch)
        {
            if (canRoofPunch || info == null)
            {
                DropPodUtility.MakeDropPodAt(c, map, info, faction);
                return;
            }
            ActiveTransporterInfo previous = noPunchContents;
            noPunchContents = info;
            try
            {
                DropPodUtility.MakeDropPodAt(c, map, info, faction);
            }
            finally
            {
                noPunchContents = previous;
            }
        }

        private static bool ForbidsRoofPunch(DropPodIncoming pod) =>
            noPunchContents != null && pod.innerContainer.Count > 0
            && pod.innerContainer[0] is ActiveTransporter transporter && transporter.Contents == noPunchContents;

        private static readonly MethodInfo VanillaMakeDropPodAt =
            AccessTools.Method(typeof(DropPodUtility), nameof(DropPodUtility.MakeDropPodAt));

        private static readonly MethodInfo MakeDropPodWithPermission =
            AccessTools.Method(typeof(ABPodDescent), nameof(MakeDropPodAt));

        // Trade ships and ransom returns pick their cell with TradeDropSpot, whose usual
        // branches refuse roofed cells.
        [HarmonyPatch(typeof(TradeUtility), nameof(TradeUtility.SpawnDropPod))]
        private static class CarryTradePermission
        {
            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                int spawns = 0;
                foreach (CodeInstruction instruction in instructions)
                {
                    if (instruction.Calls(VanillaMakeDropPodAt))
                    {
                        spawns++;
                        yield return new CodeInstruction(OpCodes.Ldc_I4_0).MoveLabelsFrom(instruction);
                        instruction.operand = MakeDropPodWithPermission;
                    }
                    yield return instruction;
                }
                if (spawns != 1)
                {
                    throw new InvalidOperationException("Unexpected drop-pod spawn path in TradeUtility.SpawnDropPod");
                }
            }
        }

        // Vanilla searches with the caller's permission, then, for a no-punch caller,
        // retries with punching, then takes a random walkable cell without a thick roof.
        // Only a successful first no-punch search keeps its pod from breaking a roof.
        [HarmonyPatch]
        private static class CarryGroupPermission
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                yield return AccessTools.Method(typeof(DropPodUtility), nameof(DropPodUtility.DropThingGroupsNear));
                yield return AccessTools.Method(typeof(PawnsArrivalModeWorker_SpecificLocationDrop), "DropThingGroupsNear");
            }

            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,
                ILGenerator generator, MethodBase original)
            {
                int permissionArgument = Array.FindIndex(original.GetParameters(), parameter => parameter.Name == "canRoofPunch");
                LocalBuilder firstFound = generator.DeclareLocal(typeof(bool));
                int searches = 0;
                int spawns = 0;
                foreach (CodeInstruction instruction in instructions)
                {
                    if (instruction.operand is MethodInfo search && search.DeclaringType == typeof(DropCellFinder)
                        && search.Name == nameof(DropCellFinder.TryFindDropSpotNear))
                    {
                        searches++;
                        yield return instruction;
                        if (searches == 1)
                        {
                            yield return new CodeInstruction(OpCodes.Dup);
                            yield return new CodeInstruction(OpCodes.Stloc, firstFound);
                        }
                    }
                    else if (instruction.Calls(VanillaMakeDropPodAt))
                    {
                        spawns++;
                        // canRoofPunch || !firstFound
                        yield return new CodeInstruction(OpCodes.Ldarg, permissionArgument).MoveLabelsFrom(instruction);
                        yield return new CodeInstruction(OpCodes.Ldloc, firstFound);
                        yield return new CodeInstruction(OpCodes.Ldc_I4_0);
                        yield return new CodeInstruction(OpCodes.Ceq);
                        yield return new CodeInstruction(OpCodes.Or);
                        instruction.operand = MakeDropPodWithPermission;
                        yield return instruction;
                    }
                    else
                    {
                        yield return instruction;
                    }
                }
                if (permissionArgument < 0 || searches != 2 || spawns != 1)
                {
                    throw new InvalidOperationException($"Unexpected drop-pod search or spawn path in {original.DeclaringType}.{original.Name}");
                }
            }
        }

        [HarmonyPatch(typeof(GenSpawn), nameof(GenSpawn.Spawn), new Type[]
        {
            typeof(Thing), typeof(IntVec3), typeof(Map), typeof(Rot4), typeof(WipeMode), typeof(bool), typeof(bool)
        })]
        private static class ResolvePodSpawn
        {
            private static void Prefix(Thing newThing, ref IntVec3 loc, Map map, Rot4 rot, bool respawningAfterLoad)
            {
                if (!(newThing is DropPodIncoming pod) || respawningAfterLoad || pod.def.skyfaller.reversed)
                {
                    return;
                }
                ABBandMap bands = BandsWithSky(map);
                if (bands == null || !loc.InBounds(map))
                {
                    return;
                }

                Rot4 landingRotation = ABSkyTrace.EffectiveRotation(pod, rot);
                Flight flight = flights.GetOrCreateValue(pod);
                flight.canRoofPunch = pod.def.skyfaller.hitRoof && !ForbidsRoofPunch(pod);
                flight.nextUpperBand = bands.bandCount - 1;
                IntVec3 resolved = Resolve(map, bands, loc, landingRotation, pod.def.size, flight.canRoofPunch);
                flight.callerCell = resolved == loc;
                ActiveTransporter transporter = TransporterOf(pod);
                if (!LandingFits(map, bands, resolved, landingRotation, pod.def.size, flight.canRoofPunch, callerCell: flight.callerCell))
                {
                    resolved = FindOpenLanding(map, bands, loc, landingRotation, pod.def.size, transporter, IntVec3.Invalid);
                    flight.callerCell = false;
                }
                else if (!flight.callerCell && !CargoFits(map, bands, resolved, transporter))
                {
                    // A landing moved up the column has to take the cargo too.
                    resolved = FindOpenLanding(map, bands, loc, landingRotation, pod.def.size, transporter, resolved);
                }
                flight.picked = !flight.callerCell;
                if (resolved.IsValid)
                {
                    loc = resolved;
                }
                else
                {
                    // Keep a blocked flight ticking until the impact guard finds a legal route.
                    loc = ABSkyLanding.Resolve(map, bands, loc);
                }
            }
        }

        [HarmonyPatch(typeof(Skyfaller), nameof(Skyfaller.ExposeData))]
        private static class SaveFlight
        {
            private static void Postfix(Skyfaller __instance)
            {
                if (!(__instance is DropPodIncoming pod))
                {
                    return;
                }
                if (Scribe.mode == LoadSaveMode.LoadingVars || flights.TryGetValue(pod, out _))
                {
                    Flight flight = flights.GetOrCreateValue(pod);
                    Scribe_Values.Look(ref flight.canRoofPunch, "abCanRoofPunch", true);
                    Scribe_Values.Look(ref flight.nextUpperBand, "abNextUpperRoofBand", -1);
                    Scribe_Values.Look(ref flight.callerCell, "abCallerCell", false);
                    Scribe_Values.Look(ref flight.picked, "abPickedLanding", false);
                }
            }
        }

        [HarmonyPatch(typeof(Skyfaller), "Tick")]
        private static class CrossUpperRoofs
        {
            // Vanilla checks the landing floor 15 ticks before impact. The relay uses the
            // same per-storey interval to draw the descent.
            private const int LandingRoofTicks = 15;

            private static bool Prefix(Skyfaller __instance, bool ___hasHitRoof)
            {
                if (!(__instance is DropPodIncoming pod) || !pod.Spawned || pod.def.skyfaller.reversed)
                {
                    return true;
                }
                Map map = pod.Map;
                ABBandMap bands = BandsWithSky(map);
                if (bands == null)
                {
                    return true;
                }
                Flight flight = flights.GetOrCreateValue(pod);
                bool canRoofPunch = flight.canRoofPunch && pod.def.skyfaller.hitRoof;
                int landing = bands.BandOf(pod.Position);
                int ticks = pod.ticksToImpact - 1;
                if (flight.nextUpperBand < 0)
                {
                    // A pod spawned before play started (the game's starting drop pods) has no cursor yet;
                    // start it from the time left.
                    int levelsRemaining = Math.Max(0, ticks - LandingRoofTicks) / ABSkyfallerRelay.PassThroughTicksPerLevel;
                    flight.nextUpperBand = Math.Min(bands.bandCount - 1, landing + levelsRemaining + 1);
                }

                CellRect footprint = pod.OccupiedRect();
                while (flight.nextUpperBand > landing
                    && ticks <= LandingRoofTicks + (flight.nextUpperBand - landing) * ABSkyfallerRelay.PassThroughTicksPerLevel)
                {
                    int roofBand = flight.nextUpperBand;
                    int offset = (roofBand - landing) * bands.Slot;
                    foreach (IntVec3 c in footprint)
                    {
                        IntVec3 roofCell = c + new IntVec3(0, 0, offset);
                        if (!roofCell.InBounds(map) || bands.BandOf(roofCell) != roofBand || bands.InGutter(roofCell)
                            || !CanCrossRoofLayer(map, bands, roofCell, canRoofPunch))
                        {
                            return Redirect(pod, bands, flight, IntVec3.Invalid);
                        }
                    }
                    flight.nextUpperBand--;
                    foreach (IntVec3 c in footprint)
                    {
                        IntVec3 roofCell = c + new IntVec3(0, 0, offset);
                        // Recheck after mutations, including another pod opening this roof first.
                        RoofDef roof = roofCell.GetRoof(map);
                        if (roof != null && canRoofPunch && CanCrossRoofLayer(map, bands, roofCell, true))
                        {
                            if (!roof.soundPunchThrough.NullOrUndefined())
                            {
                                roof.soundPunchThrough.PlayOneShot(new TargetInfo(roofCell, map));
                            }
                            RoofCollapserImmediate.DropRoofInCells(roofCell, map);
                        }
                    }
                }

                // At impact the pod is already below the final roof. A new roof at the
                // target still requires a redirect, but a surface behind it may stay supported.
                bool approachingImpact = ticks <= LandingRoofTicks && (!___hasHitRoof || ticks <= 0);
                if (!approachingImpact)
                {
                    return true;
                }
                if (!LandingFits(map, bands, pod.Position, pod.Rotation, pod.def.size, canRoofPunch, ___hasHitRoof, flight.callerCell))
                {
                    return Redirect(pod, bands, flight, IntVec3.Invalid);
                }
                // A landing the mod chose must still take the cargo, once before the landing roof and once at impact.
                // A held pod rechecks only when Redirect would retry.
                if (flight.picked && (Find.TickManager.TicksGame < flight.retryAt
                    || !CargoFits(map, bands, pod.Position, TransporterOf(pod))))
                {
                    return Redirect(pod, bands, flight, pod.Position);
                }
                return true;
            }

            private static bool Redirect(DropPodIncoming pod, ABBandMap bands, Flight flight, IntVec3 rejected)
            {
                int now = Find.TickManager.TicksGame;
                if (now < flight.retryAt)
                {
                    return false;
                }
                IntVec3 safe = FindOpenLanding(pod.Map, bands, pod.Position, pod.Rotation, pod.def.size, TransporterOf(pod),
                    rejected);
                if (!safe.IsValid)
                {
                    flight.retryAt = now + GenTicks.TicksPerRealSecond;
                    return false;
                }
                pod.Position = safe;
                flight.nextUpperBand = bands.bandCount - 1;
                flight.callerCell = false;
                flight.picked = true;
                return true;
            }
        }

        [HarmonyPatch(typeof(Skyfaller), "HitRoof")]
        private static class GuardVanillaRoofPunch
        {
            private static bool Prefix(Skyfaller __instance, ref bool ___hasHitRoof)
            {
                if (__instance is DropPodIncoming pod && flights.TryGetValue(pod, out Flight flight)
                    && !flight.canRoofPunch)
                {
                    ___hasHitRoof = true;
                    return false;
                }
                return true;
            }

            // Vanilla can expand the final hole beyond the pod. Protect any neighboring
            // thick roof, finished floor or occupied rooftop in that expansion.
            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                var collapse = AccessTools.Method(typeof(RoofCollapserImmediate), nameof(RoofCollapserImmediate.DropRoofInCells),
                    new[] { typeof(IEnumerable<IntVec3>), typeof(Map), typeof(List<Thing>) });
                return new CodeMatcher(instructions)
                    .MatchStartForward(CodeMatch.Calls(collapse))
                    .ThrowIfInvalid("Skyfaller.HitRoof roof collapse call not found")
                    .Insert(new CodeInstruction(OpCodes.Ldarg_0))
                    .Advance(1)
                    .SetInstruction(new CodeInstruction(OpCodes.Call,
                        AccessTools.Method(typeof(GuardVanillaRoofPunch), nameof(CollapseLandingRoof))))
                    .InstructionEnumeration();
            }

            private static void CollapseLandingRoof(IEnumerable<IntVec3> cells, Map map, List<Thing> crushed, Skyfaller skyfaller)
            {
                ABBandMap bands = skyfaller is DropPodIncoming ? BandsWithSky(map) : null;
                if (bands == null)
                {
                    RoofCollapserImmediate.DropRoofInCells(cells, map, crushed);
                    return;
                }
                int band = bands.BandOf(skyfaller.Position);
                List<IntVec3> eligible = new List<IntVec3>();
                foreach (IntVec3 c in cells)
                {
                    if (bands.BandOf(c) == band && !bands.InGutter(c) && c.Roofed(map)
                        && CanCrossRoofLayer(map, bands, c, true))
                    {
                        eligible.Add(c);
                    }
                }
                RoofCollapserImmediate.DropRoofInCells(eligible, map, crushed);
            }
        }
    }
}

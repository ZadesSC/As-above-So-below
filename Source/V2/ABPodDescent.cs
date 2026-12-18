using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.Sound;

namespace AsAboveSoBelow
{
    internal static class ABPodDescent
    {
        internal static ABBandMap BandsWithSky(Map map)
        {
            if (map == null || Current.ProgramState != ProgramState.Playing || ABRandomFloors.Generating(map))
            {
                return null;
            }
            ABBandMap bands = ABBands.CompOf(map);
            return bands != null && bands.Banded && bands.bandCount > bands.surfaceBand + 1 ? bands : null;
        }

        // The terrain is the surface of the layer below. It can be stale, or supported by
        // a stair landing with no roof. Only the RoofGrid can tell us what would actually break.
        private static bool CanCrossSurface(Map map, IntVec3 surface, IntVec3 below, bool canRoofPunch)
        {
            if (!surface.InBounds(map))
            {
                return false;
            }
            TerrainDef terrain = surface.GetTerrain(map);
            RoofDef roof = below.GetRoof(map);
            if (terrain != ABDefOf.AB_OpenAir && !ABBands.IsRooftop(terrain))
            {
                return false;
            }
            if (ABSkySync.RooftopOccupant(map, surface) != null)
            {
                return false;
            }
            if (roof == null)
            {
                return terrain == ABDefOf.AB_OpenAir;
            }
            return canRoofPunch && !roof.isThickRoof && below.GetEdifice(map)?.def.holdsRoof != true;
        }

        private static IntVec3 OnBand(ABBandMap bands, IntVec3 c, int band)
        {
            int localZ = Math.Min(c.z % bands.Slot, bands.bandHeight - 1);
            return new IntVec3(c.x, 0, band * bands.Slot + localZ);
        }

        internal static IntVec3 Resolve(Map map, ABBandMap bands, IntVec3 c, Rot4 rot, IntVec2 size, bool canRoofPunch)
        {
            for (int band = bands.bandCount - 1; band >= bands.surfaceBand; band--)
            {
                IntVec3 center = OnBand(bands, c, band);
                foreach (IntVec3 cell in GenAdj.OccupiedRect(center, rot, size))
                {
                    if (!cell.InBounds(map) || bands.BandOf(cell) != band || bands.InGutter(cell)
                        || !CanCrossRoofLayer(map, bands, cell, canRoofPunch))
                    {
                        // A blocked ceiling leaves the surface above it as the landing.
                        // Above the highest storey there is no surface on this map.
                        return band == bands.bandCount - 1 ? IntVec3.Invalid : OnBand(bands, c, band + 1);
                    }
                }
            }
            return OnBand(bands, c, bands.surfaceBand);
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

        // A bare wall top stops a descent (CanCrossSurface) but is never somewhere to land.
        private static bool HasLandingSurface(Map map, ABBandMap bands, IntVec3 c)
        {
            if (!c.InBounds(map) || bands.InGutter(c) || bands.BandOf(c) < bands.surfaceBand)
            {
                return false;
            }
            TerrainDef terrain = c.GetTerrain(map);
            return terrain != ABDefOf.AB_OpenAir && terrain != ABDefOf.AB_WallTop;
        }

        private static bool CanCrossRoofLayer(Map map, ABBandMap bands, IntVec3 c, bool canRoofPunch)
        {
            if (bands.BandOf(c) == bands.bandCount - 1)
            {
                // The highest represented storey can have a roof of its own.
                RoofDef roof = c.GetRoof(map);
                return roof == null || (canRoofPunch && !roof.isThickRoof);
            }
            return CanCrossSurface(map, c + new IntVec3(0, 0, bands.Slot), c, canRoofPunch);
        }

        private static bool LandingFits(Map map, ABBandMap bands, IntVec3 center, Rot4 rot, IntVec2 size,
            bool canRoofPunch, bool crossedLandingRoof = false)
        {
            if (!center.IsValid)
            {
                return false;
            }
            int band = bands.BandOf(center);
            foreach (IntVec3 c in GenAdj.OccupiedRect(center, rot, size))
            {
                if (bands.BandOf(c) != band || !HasLandingSurface(map, bands, c) || !c.Standable(map))
                {
                    return false;
                }
                TerrainDef terrain = c.GetTerrain(map);
                bool blocked = crossedLandingRoof ? c.Roofed(map) : !CanCrossRoofLayer(map, bands, c, canRoofPunch);
                if (blocked || terrain.IsWater || terrain.exposesToVacuum)
                {
                    return false;
                }
            }
            return AllowsLandingBand(map, bands, center);
        }

        internal static bool CanLandAt(Map map, ABBandMap bands, IntVec3 cell, Rot4 rotation, IntVec2 size, bool canRoofPunch)
        {
            return LandingFits(map, bands, cell, rotation, size, canRoofPunch)
                && Resolve(map, bands, cell, rotation, size, canRoofPunch) == cell;
        }

        private static IntVec3 FindOpenLanding(Map map, ABBandMap bands, IntVec3 near, Rot4 rot, IntVec2 size)
        {
            bool allowFogged = near.Fogged(map);
            bool IsOpen(IntVec3 c) => LandingFits(map, bands, c, rot, size, false)
                && (allowFogged || !c.Fogged(map)) && Resolve(map, bands, c, rot, size, false) == c;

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

        [ThreadStatic]
        private static bool forbidRoofPunch;

        private sealed class Flight
        {
            internal bool canRoofPunch = true;
            internal int nextUpperBand = -1;
            internal int retryAt;
        }

        private static readonly ConditionalWeakTable<DropPodIncoming, Flight> flights =
            new ConditionalWeakTable<DropPodIncoming, Flight>();

        // Orbital purchases and ransom returns both use the no-punch TradeDropSpot
        // finder before calling this helper, including its emergency random-cell path.
        [HarmonyPatch(typeof(TradeUtility), nameof(TradeUtility.SpawnDropPod))]
        private static class CarryTradePermission
        {
            private static void Prefix(out bool __state)
            {
                __state = forbidRoofPunch;
                forbidRoofPunch = true;
            }

            private static void Finalizer(bool __state)
            {
                forbidRoofPunch = __state;
            }
        }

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
                LocalBuilder retryFound = generator.DeclareLocal(typeof(bool));
                MethodInfo spawn = AccessTools.Method(typeof(DropPodUtility), nameof(DropPodUtility.MakeDropPodAt));
                MethodInfo spawnWithPermission = AccessTools.Method(typeof(CarryGroupPermission), nameof(SpawnWithPermission));
                int searches = 0;
                int spawns = 0;
                foreach (CodeInstruction instruction in instructions)
                {
                    if (instruction.operand is MethodInfo search && search.DeclaringType == typeof(DropCellFinder)
                        && search.Name == nameof(DropCellFinder.TryFindDropSpotNear))
                    {
                        searches++;
                        if (searches == 1)
                        {
                            // Clear the result for each group, including when its first search succeeds.
                            yield return new CodeInstruction(OpCodes.Ldc_I4_0).MoveLabelsFrom(instruction);
                            yield return new CodeInstruction(OpCodes.Stloc, retryFound);
                        }
                        yield return instruction;
                        if (searches == 2)
                        {
                            // Vanilla explicitly retries with punching enabled. Only a successful
                            // retry confers that permission; random fallback keeps the caller's.
                            yield return new CodeInstruction(OpCodes.Dup);
                            yield return new CodeInstruction(OpCodes.Stloc, retryFound);
                        }
                    }
                    else if (instruction.Calls(spawn))
                    {
                        spawns++;
                        yield return new CodeInstruction(OpCodes.Ldarg, permissionArgument).MoveLabelsFrom(instruction);
                        yield return new CodeInstruction(OpCodes.Ldloc, retryFound);
                        yield return new CodeInstruction(OpCodes.Or);
                        instruction.operand = spawnWithPermission;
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

            private static void SpawnWithPermission(IntVec3 c, Map map, ActiveTransporterInfo info, Faction faction,
                bool canRoofPunch)
            {
                bool previous = forbidRoofPunch;
                forbidRoofPunch |= !canRoofPunch;
                try
                {
                    DropPodUtility.MakeDropPodAt(c, map, info, faction);
                }
                finally
                {
                    forbidRoofPunch = previous;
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

                ThingOwner contents = pod.GetDirectlyHeldThings();
                Rot4 landingRotation = pod.def.rotatable && contents.Count > 0 ? contents[0].Rotation : rot;
                Flight flight = flights.GetOrCreateValue(pod);
                flight.canRoofPunch = pod.def.skyfaller.hitRoof && !forbidRoofPunch;
                flight.nextUpperBand = bands.bandCount - 1;
                IntVec3 resolved = Resolve(map, bands, loc, landingRotation, pod.def.size, flight.canRoofPunch);
                if (!LandingFits(map, bands, resolved, landingRotation, pod.def.size, flight.canRoofPunch))
                {
                    resolved = FindOpenLanding(map, bands, loc, landingRotation, pod.def.size);
                }
                if (resolved.IsValid)
                {
                    loc = resolved;
                }
                else
                {
                    // Keep a blocked flight ticking until the impact guard finds a legal route. The
                    // guard holds the impact until then, so this cell (possibly a wall top) is never hit.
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
                            return Redirect(pod, bands, flight);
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
                if (approachingImpact
                    && !LandingFits(map, bands, pod.Position, pod.Rotation, pod.def.size, canRoofPunch, ___hasHitRoof))
                {
                    return Redirect(pod, bands, flight);
                }
                return true;
            }

            private static bool Redirect(DropPodIncoming pod, ABBandMap bands, Flight flight)
            {
                int now = Find.TickManager.TicksGame;
                if (now < flight.retryAt)
                {
                    return false;
                }
                IntVec3 safe = FindOpenLanding(pod.Map, bands, pod.Position, pod.Rotation, pod.def.size);
                if (!safe.IsValid)
                {
                    flight.retryAt = now + GenTicks.TicksPerRealSecond;
                    return false;
                }
                pod.Position = safe;
                flight.nextUpperBand = bands.bandCount - 1;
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

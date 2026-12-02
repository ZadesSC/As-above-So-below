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
            if (map == null || Current.ProgramState != ProgramState.Playing || MapGenerator.mapBeingGenerated == map
                || ABBandedGeneration.CarveInProgress)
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
            if (terrain != ABDefOf.AB_OpenAir && terrain != ABDefOf.AB_RoofSurface)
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
            for (int band = bands.bandCount - 1; band > bands.surfaceBand; band--)
            {
                IntVec3 center = OnBand(bands, c, band);
                foreach (IntVec3 surface in GenAdj.OccupiedRect(center, rot, size))
                {
                    IntVec3 below = surface - new IntVec3(0, 0, bands.Slot);
                    if (!surface.InBounds(map) || bands.BandOf(surface) != band || bands.InGutter(surface)
                        || !CanCrossSurface(map, surface, below, canRoofPunch))
                    {
                        return center;
                    }
                }
            }
            return OnBand(bands, c, bands.surfaceBand);
        }

        internal static bool IsLanding(Map map, ABBandMap bands, IntVec3 c, bool canRoofPunch)
        {
            return HasLandingSurface(map, bands, c) && CanCrossRoofLayer(map, bands, c, canRoofPunch)
                && Resolve(map, bands, c, Rot4.North, IntVec2.One, canRoofPunch) == c;
        }

        private static bool HasLandingSurface(Map map, ABBandMap bands, IntVec3 c)
        {
            return c.InBounds(map) && !bands.InGutter(c) && bands.BandOf(c) >= bands.surfaceBand
                && c.GetTerrain(map) != ABDefOf.AB_OpenAir;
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
            return ABLandingPolicy.AllowsArrival(map, center);
        }

        private static IntVec3 FindOpenLanding(Map map, ABBandMap bands, IntVec3 near, Rot4 rot, IntVec2 size)
        {
            bool IsOpen(IntVec3 c) => LandingFits(map, bands, c, rot, size, false)
                && Resolve(map, bands, c, rot, size, false) == c;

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

        // Vanilla's reward/return pod helper uses the same incoming def as combat pods.
        // Hold its caller's permission through the finder, vanilla fallback and actual spawn.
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

        [HarmonyPatch(typeof(DropPodUtility), nameof(DropPodUtility.DropThingGroupsNear))]
        private static class CarryPermission
        {
            private static void Prefix(Map map, bool canRoofPunch, out bool __state)
            {
                __state = forbidRoofPunch;
                if (!canRoofPunch && BandsWithSky(map) != null)
                {
                    forbidRoofPunch = true;
                }
            }

            private static void Finalizer(bool __state)
            {
                forbidRoofPunch = __state;
            }
        }

        [HarmonyPatch]
        private static class RebaseDropSearch
        {
            private static MethodBase TargetMethod()
            {
                return AccessTools.Method(typeof(DropCellFinder), nameof(DropCellFinder.TryFindDropSpotNear), new[]
                {
                    typeof(IntVec3), typeof(Map), typeof(IntVec3).MakeByRefType(), typeof(bool), typeof(bool),
                    typeof(int), typeof(bool), typeof(IntVec2?), typeof(bool)
                });
            }

            private static void Prefix(ref IntVec3 center, Map map, ref bool canRoofPunch, IntVec2? size)
            {
                ABBandMap bands = BandsWithSky(map);
                if (bands == null || !center.InBounds(map))
                {
                    return;
                }
                canRoofPunch &= !forbidRoofPunch;
                IntVec3 resolved = Resolve(map, bands, center, Rot4.North, size ?? IntVec2.One, canRoofPunch);
                if (ABLandingPolicy.AllowsArrival(map, resolved))
                {
                    center = resolved;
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
                    // Saves from before the flight cursor use the current flight time.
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
                flight.nextUpperBand = bands.BandOf(safe);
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

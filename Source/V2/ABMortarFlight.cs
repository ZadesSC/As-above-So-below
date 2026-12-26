using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow;

internal static class ABMortarFlight
{
    private sealed class Flight
    {
        internal int sourceBand = -1;
        internal int targetBand = -1;
        internal bool ascending;
        internal bool relayed;
    }

    private static readonly ConditionalWeakTable<Projectile, Flight> flights = new();

    internal static bool IsVanillaMortar(Verb verb) =>
        verb is Verb_LaunchProjectile && verb.caster?.def.building?.IsMortar == true
        && ABCECompat.VerbCE?.IsInstanceOfType(verb) != true;

    internal static bool CanAscend(Map map, ABBandMap bands, IntVec3 muzzle)
    {
        if (!muzzle.InBounds(map) || bands.InGutter(muzzle))
        {
            return false;
        }

        for (int band = bands.BandOf(muzzle); band < bands.bandCount; band++)
        {
            if (ABSkyTrace.LayerAbove(map, bands, bands.Translate(muzzle, band), false) != ABSkyLayer.Open)
            {
                return false;
            }
        }
        return true;
    }

    private static bool TryGetFlight(Projectile shell, out Flight flight)
    {
        flight = null;
        return shell.def.projectile.flyOverhead && flights.TryGetValue(shell, out flight);
    }

    internal static bool WatchesBand(Thing thing, int band) =>
        thing is Projectile shell && TryGetFlight(shell, out Flight flight)
        && (flight.sourceBand == band || TargetBand(shell, flight) == band);

    private static int TargetBand(Projectile shell, Flight flight)
    {
        if (flight.targetBand >= 0)
        {
            return flight.targetBand;
        }
        // Older saves recorded the source band only.
        return shell.usedTarget.IsValid ? ABBands.CompOf(shell.Map).BandOf(shell.usedTarget.Cell) : -1;
    }

    internal static void Clear(Projectile shell)
    {
        if (shell.def.projectile.flyOverhead)
        {
            flights.Remove(shell);
        }
    }

    internal static void Begin(Projectile shell, int sourceBand, int targetBand)
    {
        ABBandMap bands = ABBands.CompOf(shell.Map);
        Translate(shell, (sourceBand - targetBand) * bands.Slot);
        Flight flight = flights.GetOrCreateValue(shell);
        flight.sourceBand = sourceBand;
        flight.targetBand = targetBand;
        flight.ascending = sourceBand < bands.bandCount - 1;
        Register(shell, flight, sourceBand);
    }

    private static void Translate(Projectile shell, int rows)
    {
        var offset = new Vector3(0f, 0f, rows);
        ABVanillaFlight.OriginRef(shell) += offset;
        ABVanillaFlight.DestinationRef(shell) += offset;
        shell.Position = shell.ExactPosition.ToIntVec3();
    }

    private static void Register(Projectile shell, Flight flight, int band)
    {
        ABCombatRelay.Register(shell, shell.Launcher, flight.sourceBand, band, default);
        flight.relayed = true;
    }

    [HarmonyPatch(typeof(Projectile), "TickInterval")]
    private static class EnterSky
    {
        private static void Prefix(Projectile __instance)
        {
            if (!TryGetFlight(__instance, out Flight flight)
                || !__instance.Spawned || ABVanillaFlight.LandedRef(__instance))
            {
                return;
            }

            ABBandMap bands = ABBands.CompOf(__instance.Map);
            int band = bands.BandOf(__instance.Position);
            if (flight.ascending)
            {
                int skyBand = bands.bandCount - 1;
                Translate(__instance, (skyBand - band) * bands.Slot);
                band = skyBand;
                flight.ascending = false;
            }

            if (!flight.relayed)
            {
                Register(__instance, flight, band);
            }
        }
    }

    [HarmonyPatch(typeof(CompProjectileInterceptor), nameof(CompProjectileInterceptor.CheckIntercept))]
    private static class InterceptOnRelatedBand
    {
        private static bool Prefix(CompProjectileInterceptor __instance, Projectile projectile,
            ref Vector3 lastExactPos, ref Vector3 newExactPos, ref bool __result)
        {
            if (!TryGetFlight(projectile, out Flight flight))
            {
                return true;
            }

            ABBandMap bands = ABBands.CompOf(projectile.Map);
            int band = bands.BandOf(__instance.parent.Position);
            int flightBand = bands.bandCount - 1;
            if (band == flightBand)
            {
                return true;
            }
            if (band != TargetBand(projectile, flight))
            {
                __result = false;
                return false;
            }

            // Compare both endpoints in the shield's coordinates for vanilla's boundary check and effects.
            float offset = (band - flightBand) * bands.Slot;
            lastExactPos.z += offset;
            newExactPos.z += offset;
            return true;
        }
    }

    [HarmonyPatch(typeof(Projectile), "ImpactSomething")]
    private static class Descend
    {
        private static void Prefix(Projectile __instance)
        {
            if (!TryGetFlight(__instance, out _))
            {
                return;
            }

            Map map = __instance.Map;
            ABBandMap bands = ABBands.CompOf(map);
            IntVec3 cell = __instance.Position;
            int startBand = bands.BandOf(cell);
            int band = startBand;
            for (; band > 0; band--)
            {
                TerrainDef terrain = cell.GetTerrain(map);
                bool rooftop = ABBands.IsRooftop(terrain);
                // A wall-top tile represents the wall in the cell below.
                if (rooftop ? ABSkySync.RooftopOccupant(map, cell) != null
                    : terrain != ABDefOf.AB_WallTop && !ABBands.OpenOnFloor(bands, band, terrain))
                {
                    break;
                }
                if (cell.GetEdifice(map)?.def.Fillage == FillCategory.Full)
                {
                    break;
                }

                RoofDef roof = cell.GetRoof(map);
                if (roof?.isThickRoof == true)
                {
                    break;
                }
                if (roof != null)
                {
                    RoofCollapserImmediate.DropRoofInCells(cell, map);
                }
                cell = bands.Translate(cell, band - 1);
            }

            if (band != startBand)
            {
                Translate(__instance, (band - startBand) * bands.Slot);
            }
        }
    }

    [HarmonyPatch(typeof(Projectile), nameof(Projectile.ExposeData))]
    private static class SaveFlight
    {
        private static void Postfix(Projectile __instance)
        {
            if (!__instance.def.projectile.flyOverhead)
            {
                return;
            }

            if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                int sourceBand = -1;
                Scribe_Values.Look(ref sourceBand, "abMortarSourceBand", -1);
                if (sourceBand >= 0)
                {
                    Flight loaded = flights.GetOrCreateValue(__instance);
                    loaded.sourceBand = sourceBand;
                    Scribe_Values.Look(ref loaded.targetBand, "abMortarTargetBand", -1);
                    Scribe_Values.Look(ref loaded.ascending, "abMortarAscending", false);
                }
            }
            else if (Scribe.mode == LoadSaveMode.Saving && TryGetFlight(__instance, out Flight flight))
            {
                Scribe_Values.Look(ref flight.sourceBand, "abMortarSourceBand", -1);
                Scribe_Values.Look(ref flight.targetBand, "abMortarTargetBand", -1);
                Scribe_Values.Look(ref flight.ascending, "abMortarAscending", false);
            }
        }
    }
}

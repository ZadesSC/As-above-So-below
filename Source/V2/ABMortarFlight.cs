using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow;

internal static class ABMortarFlight
{
    private sealed class Flight
    {
        internal int sourceBand = -1;
        internal bool ascending;
        internal bool relayed;
    }

    private static readonly ConditionalWeakTable<Projectile, Flight> flights = new();

    internal static bool IsVanillaMortar(Verb verb) =>
        verb is Verb_LaunchProjectile && verb.caster?.def.defName == "Turret_Mortar"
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

    internal static void Clear(Projectile shell) => flights.Remove(shell);

    internal static void Begin(Projectile shell, int sourceBand, int targetBand)
    {
        ABBandMap bands = ABBands.CompOf(shell.Map);
        Translate(shell, (sourceBand - targetBand) * bands.Slot);
        Flight flight = flights.GetOrCreateValue(shell);
        flight.sourceBand = sourceBand;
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
            if (!flights.TryGetValue(__instance, out Flight flight) || flight.sourceBand < 0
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

    [HarmonyPatch(typeof(Projectile), "ImpactSomething")]
    private static class Descend
    {
        private static void Prefix(Projectile __instance)
        {
            if (!flights.TryGetValue(__instance, out Flight flight) || flight.sourceBand < 0)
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
                IntVec3 below = bands.Translate(cell, band - 1);
                // Mountain-top terrain can represent the thick roof of the room below.
                bool thickRoofTop = ABRockTops.IsMountainTop(terrain) && below.GetRoof(map)?.isThickRoof == true;
                if (!ABBands.SeesThrough(terrain) && !ABBands.IsRooftop(terrain) && !thickRoofTop)
                {
                    break;
                }

                // Match Projectile.ImpactSomething on each roof. At a stopping cell,
                // vanilla still owns the impact, including thick rock and full edifices.
                RoofDef roof = cell.GetRoof(map);
                if (roof != null)
                {
                    if (roof.isThickRoof || cell.GetEdifice(map)?.def.Fillage == FillCategory.Full)
                    {
                        break;
                    }
                    RoofCollapserImmediate.DropRoofInCells(cell, map);
                }
                cell = below;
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
            if (Scribe.mode == LoadSaveMode.LoadingVars
                && __instance.def.projectile.flyOverhead)
            {
                flights.GetOrCreateValue(__instance);
            }

            if (flights.TryGetValue(__instance, out Flight flight))
            {
                Scribe_Values.Look(ref flight.sourceBand, "abMortarSourceBand", -1);
                Scribe_Values.Look(ref flight.ascending, "abMortarAscending", false);
            }
        }
    }
}

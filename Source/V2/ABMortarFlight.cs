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

    /// <summary>True when any floor or roof lies over the cell, on its own floor or above.</summary>
    internal static bool Covered(Map map, IntVec3 cell)
    {
        if (cell.Roofed(map))
        {
            return true;
        }

        ABBandMap bands = ABBands.CompOf(map);
        if (!ABCombatV2.Enabled || bands?.Banded != true || bands.InGutter(cell))
        {
            return false;
        }

        for (int band = bands.BandOf(cell); band < bands.bandCount; band++)
        {
            if (ABSkyTrace.LayerAbove(map, bands, bands.Translate(cell, band), false) != ABSkyLayer.Open)
            {
                return true;
            }
        }
        return false;
    }

    private static bool TryGetFlight(Projectile shell, out Flight flight)
    {
        flight = null;
        return shell.def.projectile.flyOverhead && flights.TryGetValue(shell, out flight);
    }

    internal static bool IsInFlight(Thing thing) =>
        thing is Projectile shell && TryGetFlight(shell, out _);

    /// <summary>True for a mortar shell, vanilla or Combat Extended, that flies over the floors.</summary>
    internal static bool IsShell(Thing thing) => IsInFlight(thing) || ABCEFlight.IsPhysicalMortar(thing);

    /// <summary>Can a shell above <paramref name="cell"/> be seen and heard from a lower floor?
    /// Roofs and mountains don't hide it, as in vanilla. A built floor does.</summary>
    internal static bool PerceivedBelow(Map map, ABBandMap bands, IntVec3 cell, int band, int viewBand)
    {
        for (; band > viewBand; band--)
        {
            IntVec3 floor = bands.Translate(cell, band);
            TerrainDef terrain = floor.GetTerrain(map);
            if (!ABBands.SeesThrough(terrain) && !ABBands.IsRooftop(terrain)
                && !(band > bands.surfaceBand && IsMountain(map, floor, terrain)))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Bare rock, natural ground, water or a mined floor. A floor laid over them is built.</summary>
    private static bool IsMountain(Map map, IntVec3 cell, TerrainDef terrain) =>
        terrain.IsWater || SectionLayer_ABMountainCap.SurfaceOf(map.terrainGrid, cell, terrain)
            is SectionLayer_ABMountainCap.RimSurface.Mass or SectionLayer_ABMountainCap.RimSurface.Ground;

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

    internal static void Translate(Projectile shell, int rows)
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
        private static bool Prefix(Projectile __instance, int delta)
        {
            if (!TryGetFlight(__instance, out Flight flight)
                || !__instance.Spawned || ABVanillaFlight.LandedRef(__instance))
            {
                return true;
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

            // Vanilla destroys a shell whose next step leaves the map. A floor's edge is its map edge.
            ref int ticks = ref ABVanillaFlight.TicksRef(__instance);
            ticks -= delta;
            IntVec3 next = __instance.ExactPosition.ToIntVec3();
            ticks += delta;
            if (next.InBounds(__instance.Map) && (bands.BandOf(next) != band || bands.InGutter(next)))
            {
                __instance.Destroy();
                return false;
            }
            return true;
        }
    }

    internal static bool TryGetTargetBand(Projectile shell, out int target)
    {
        target = -1;
        if (!TryGetFlight(shell, out Flight flight))
            return false;
        target = flight.targetBand;
        return true;
    }

    internal static bool StopsOnFloor(Map map, ABBandMap bands, IntVec3 cell, int band)
    {
        TerrainDef terrain = cell.GetTerrain(map);
        return (ABBands.IsRooftop(terrain) ? ABSkySync.RooftopOccupant(map, cell) != null
                : terrain != ABDefOf.AB_WallTop && !ABBands.OpenOnFloor(bands, band, terrain))
            || cell.GetEdifice(map)?.def.Fillage == FillCategory.Full;
    }

    /// <summary>True when an upper floor would stop a shell coming down on the cell.</summary>
    internal static bool StoppedAbove(Map map, IntVec3 cell)
    {
        ABBandMap bands = ABBands.CompOf(map);
        if (!ABCombatV2.Enabled || bands?.Banded != true || bands.InGutter(cell))
        {
            return false;
        }

        for (int band = bands.BandOf(cell) + 1; band < bands.bandCount; band++)
        {
            IntVec3 above = bands.Translate(cell, band);
            if (StopsOnFloor(map, bands, above, band) || above.GetRoof(map)?.isThickRoof == true)
            {
                return true;
            }
        }
        return false;
    }

    [HarmonyPatch(typeof(Projectile), "ImpactSomething")]
    private static class Descend
    {
        private static bool Prefix(Projectile __instance)
        {
            if (!TryGetFlight(__instance, out _))
            {
                return true;
            }

            Map map = __instance.Map;
            ABBandMap bands = ABBands.CompOf(map);
            IntVec3 cell = __instance.Position;
            int startBand = bands.BandOf(cell);
            int band = startBand;
            for (; band > 0; band--)
            {
                if (StopsOnFloor(map, bands, cell, band))
                    break;

                RoofDef roof = cell.GetRoof(map);
                if (roof?.isThickRoof == true)
                {
                    break;
                }
                if (roof != null)
                {
                    RoofCollapserImmediate.DropRoofInCells(cell, map);
                }
                if (ABHighShield.InterceptDescent(__instance, bands, cell, band))
                    return false;
                cell = bands.Translate(cell, band - 1);
            }

            if (band != startBand)
            {
                Translate(__instance, (band - startBand) * bands.Slot);
            }
            return true;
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

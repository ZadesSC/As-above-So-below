using HarmonyLib;
using RimWorld;
using Verse;

namespace AsAboveSoBelow;

/// <summary>Mortars can't be placed under an upper floor, as vanilla refuses under a roof.
/// Sieges choose their mortar cells through the same check.</summary>
[HarmonyPatch(typeof(PlaceWorker_NotUnderRoof), nameof(PlaceWorker_NotUnderRoof.AllowsPlacing))]
internal static class Patch_PlaceWorker_ABMortarFloor
{
    private static void Postfix(BuildableDef checkingDef, IntVec3 loc, Rot4 rot, Map map, ref AcceptanceReport __result)
    {
        if (!__result.Accepted || checkingDef is not ThingDef { building.IsMortar: true })
        {
            return;
        }
        foreach (IntVec3 cell in GenAdj.OccupiedRect(loc, rot, checkingDef.Size))
        {
            if (ABMortarFlight.Covered(map, cell))
            {
                __result = new AcceptanceReport("MustPlaceUnroofed".Translate());
                return;
            }
        }
    }
}

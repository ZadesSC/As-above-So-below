using System;
using HarmonyLib;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>Draws the stair transit ghosts (§73 entry clips at the origin mouth) after the
    /// viewed floor's own dynamic things. Not during a lower floor's pass.</summary>
    [HarmonyPatch(typeof(DynamicDrawManager), nameof(DynamicDrawManager.DrawDynamicThings))]
    public static class Patch_DynamicDrawManager_ABStairGhosts
    {
        private static readonly AccessTools.FieldRef<DynamicDrawManager, Map> MapRef =
            AccessTools.FieldRefAccess<DynamicDrawManager, Map>("map");

        private static void Postfix(DynamicDrawManager __instance)
        {
            if (ABStacked.InBandPass)
            {
                return;
            }
            try
            {
                ABStairAnim.DrawGhosts(MapRef(__instance));
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: stair ghost pass threw: " + e, 762195873);
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Text;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace AsAboveSoBelow
{

    /// <summary>
    /// THE ACTIVE PATH LINE, lifted into the viewed band.
    ///
    /// Reimplemented rather than postfixed for the same reason the job lines were: the
    /// geometry is a chain of segments and individual endpoints cannot be corrected after
    /// GenDraw has already issued them.
    /// </summary>
    [HarmonyPatch(typeof(PawnPath), nameof(PawnPath.DrawPath))]
    public static class Patch_PawnPath_ABLiftPathLine
    {
        private static bool Prefix(PawnPath __instance, Pawn pathingPawn)
        {
            Map map;
            ABBandMap bands;
            try
            {
                if (pathingPawn == null || !pathingPawn.Spawned)
                {
                    return true;
                }
                map = pathingPawn.Map;
                bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded)
                {
                    return true; // ordinary map: vanilla draws it
                }
            }
            catch
            {
                return true;
            }

            try
            {
                int viewBand = ABBandView.CurrentBand(map);
                float alt = AltitudeLayer.Item.AltitudeFor();
                if (__instance.Found && __instance.NodesLeftCount > 0)
                {
                    for (int i = 0; i < __instance.NodesLeftCount - 1; i++)
                    {
                        GenDraw.DrawLineBetween(
                            ABUIGeometry.LiftToView(bands, viewBand, __instance.Peek(i), alt),
                            ABUIGeometry.LiftToView(bands, viewBand, __instance.Peek(i + 1), alt));
                    }
                    Vector3 drawPos = ABUIGeometry.LiftToView(bands, viewBand, pathingPawn.DrawPos);
                    drawPos.y = alt;
                    Vector3 first = ABUIGeometry.LiftToView(bands, viewBand, __instance.Peek(0), alt);
                    if ((drawPos - first).sqrMagnitude > 0.01f)
                    {
                        GenDraw.DrawLineBetween(drawPos, first);
                    }
                }
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: path line draw threw: " + e, 762195935);
            }
            return false;
        }
    }
}

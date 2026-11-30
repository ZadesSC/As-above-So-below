using System;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;
using Verse;
using Verse.AI;

namespace AsAboveSoBelow
{
    /// <summary>Pathing diagnostics (request counts) and heuristic tuning.</summary>
    public static class ABPathBandScope
    {
        // ---- diagnostics ----------------------------------------------------

        public static void ResetStats()
        {
            ABPerfStats.ResetPath();
        }

        public static string Report()
        {
            var sb = new StringBuilder();
            sb.AppendLine("AB2 PATHING REPORT");
            sb.AppendLine("  heuristic multiplier: " + HeuristicBoost().ToString("0.00")
                + (Mathf.Approximately(HeuristicBoost(), 1f) ? " (off, vanilla accuracy)" : ""));
            sb.AppendLine("  same-island-first: "
                + Patch_GenClosest_ABSameIslandFirst.localHits + " local picks, "
                + Patch_GenClosest_ABSameIslandFirst.fallbacks + " cross-island fallbacks");
            sb.AppendLine("  mech command range: "
                + Patch_MechanitorTracker_ABBandLocalRange.rescued
                + " cross-band orders permitted (0 with no mechanitor, or if no order was "
                + "ever aimed at another level)");
            sb.Append(ABPerfStats.PathReport());
            return sb.ToString();
        }


        internal static float HeuristicBoost()
        {
            ABSettings s = ABMod.Settings;
            return s == null ? 1f : Mathf.Clamp(s.pathHeuristic, MinHeuristic, MaxHeuristic);
        }

        public const float MinHeuristic = 1f;

        public const float MaxHeuristic = 2.5f;

        /// <summary>
        /// Heuristic floor for the LEGS OF A SEGMENTED CROSS-ISLAND TRIP, applied even when
        /// the player's slider is at 1.00 (off).
        ///
        /// ⚠ WHY A FLOOR AND NOT A CHANGED DEFAULT. Turning the slider's shipped default up
        /// would silently make ALL pathing greedier for every user; this instead prices only
        /// the trips §34 newly enabled - long down-across-up hauls where a slightly longer
        /// route is invisible but the A* expansion count is not. Vanilla precedent for the
        /// magnitude: 1.5 for colonists in darkness, 1.75 for animals; 1.35 is milder than
        /// both.
        ///
        /// ⚠ COMPOSED BY MAX(), NEVER MULTIPLIED, with the slider. A player at 2.5 already
        /// gets more than the floor asks for; 2.5 x 1.35 = 3.4 would be a different (and
        /// unrequested) trade.
        /// </summary>


        // ---- the cross band test --------------------------------------------

    }

    // =====================================================================================
    // 1. CROSS BAND REQUESTS
    // =====================================================================================

    /// <summary>Counts synchronous path requests (FindPathNow) for the pathing report.</summary>
    [HarmonyPatch]
    public static class Patch_PathFinder_ABCountSyncRequest
    {
        private static MethodBase TargetMethod()
        {
            return AccessTools.Method(typeof(PathFinder), nameof(PathFinder.FindPathNow), new[]
            {
                typeof(IntVec3),
                typeof(LocalTargetInfo),
                typeof(TraverseParms),
                typeof(PathFinderCostTuning?),
                typeof(PathEndMode),
                typeof(PathRequest.IPathGridCustomizer)
            });
        }
        private static void Prefix(Map ___map)
        {
            ABPerfStats.NoteRequest(___map, sync: true);
        }

    }

    /// <summary>Counts asynchronous path requests for the pathing report.</summary>
    [HarmonyPatch(typeof(PathFinder), nameof(PathFinder.PushRequest))]
    public static class Patch_PathFinder_ABCountAsyncRequest
    {
        private static bool Prefix(PathRequest request)
        {
            if (request == null || request.ResultIsReady || request.Cancelled)
            {
                return true;
            }

            ABPerfStats.NoteRequest(request.map, sync: false);
            return true;
        }
    }


    // =====================================================================================
    // HEURISTIC STRENGTH
    // =====================================================================================

    /// <summary>
    /// A* expansion count is governed by how greedy the heuristic is. PathFinderJob computes
    /// hCost as `octileDistance * 13 * heuristicStrength`, and 13 is exactly
    /// DefaultMoveTicksCardinal, so strength 1.0 is admissible for an ordinary pawn on
    /// cost-free terrain: optimal paths, maximum expansions. Above 1.0 the search is greedier,
    /// visits far fewer cells and may return a slightly longer route.
    ///
    /// ⚠ THIS IS A VANILLA TRADE, NOT A NEW ONE. DetermineHeuristicStrength already returns
    /// 1.75 for every animal and a distance scaled curve for AI pawns, and 1.5 for colonists
    /// under unnatural darkness. The slider extends the same dial to colonists.
    ///
    /// ⚠ GATED ON A BANDED MAP ON PURPOSE. The mod has no business changing pathfinding on a
    /// player's ordinary maps, and pawn == null (map generation, GenStep_Roads, world work)
    /// keeps vanilla's flat 1.0 because there is no map to test.
    /// </summary>
    [HarmonyPatch(typeof(PathFinder), "DetermineHeuristicStrength")]
    public static class Patch_PathFinder_ABHeuristicStrength
    {
        private static void Postfix(Pawn pawn, ref float __result)
        {
            if (pawn == null)
            {
                return;
            }

            Map map = pawn.Map;
            if (map != null && ABBands.Banded(map))
            {
                float num = ABPathBandScope.HeuristicBoost();

                if (!(num <= 1f))
                {
                    __result = Mathf.Max(__result, num);
                }
            }
        }
    }
}

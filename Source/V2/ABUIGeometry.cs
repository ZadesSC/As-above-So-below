using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace AsAboveSoBelow
{
    /// <summary>
    /// Moves UI drawing between bands. Floors are bands stacked along z in one map, so a
    /// line or hit-test against a real cell on another floor lands a whole Slot away from
    /// where that floor is shown.
    /// </summary>
    [StaticConstructorOnStartup]
    public static class ABUIGeometry
    {
        /// <summary>
        /// Lifts a world position from its own band into the band being viewed, keeping its
        /// place within the band. Use the view band, not the pawn's band: things seen through
        /// the floor are drawn in the view band, and their overlays must match.
        /// </summary>
        public static Vector3 LiftToView(Map map, Vector3 world)
        {
            ABBandMap bands = ABBands.CompOf(map);
            if (bands == null || !bands.Banded)
            {
                return world;
            }
            return LiftToView(bands, ABBandView.CurrentBand(map), world);
        }

        /// <summary>Same transform with the band comp and view band already resolved, for
        /// callers drawing many points in one pass.</summary>
        public static Vector3 LiftToView(ABBandMap bands, int viewBand, Vector3 world)
        {
            if (bands == null || !bands.Banded)
            {
                return world;
            }
            int band = bands.BandOf(world.ToIntVec3());
            if (band < 0 || band == viewBand)
            {
                return world;
            }
            return new Vector3(world.x, world.y, world.z + (viewBand - band) * bands.Slot);
        }

        /// <summary>Cell overload, shifted to the cell centre at a fixed altitude.</summary>
        public static Vector3 LiftToView(ABBandMap bands, int viewBand, IntVec3 c, float altitude)
        {
            return LiftToView(bands, viewBand, c.ToVector3ShiftedWithAltitude(altitude));
        }

        /// <summary>Kept as the name every UI call site already uses. Delegates to the view
        /// band transform; the pawn argument now only supplies the map.</summary>
        public static Vector3 LocalizeForPawn(Pawn pawn, Vector3 world)
        {
            if (pawn == null || !pawn.Spawned)
            {
                return world;
            }
            return LiftToView(pawn.Map, world);
        }

        /// <summary>
        /// Drop-in for <c>GenDraw.DrawLineBetween(Vector3, Vector3)</c> in link lines: selection
        /// overlays (blueprint to building, minified item to blueprint, and so on), gizmo hovers
        /// and a turret's forced target. When the two ends are on different floors it lifts both
        /// into the viewed floor, draws the line cyan and labels each end that is not on the
        /// viewed floor with its level. When both ends are on another floor and either end
        /// shows through the viewed one, it draws vanilla's line lifted into view. Otherwise it
        /// draws exactly what vanilla draws.
        /// </summary>
        public static void DrawLinkLine(Vector3 a, Vector3 b)
        {
            if (!RouteLinkLine(ref a, ref b))
            {
                GenDraw.DrawLineBetween(a, b);
            }
        }

        /// <summary>Drop-in for <c>GenDraw.DrawLineBetween(Vector3, Vector3, SimpleColor, float)</c>.
        /// The caller's colour is kept unless the ends are on different floors.</summary>
        public static void DrawLinkLine(Vector3 a, Vector3 b, SimpleColor color, float lineWidth)
        {
            if (!RouteLinkLine(ref a, ref b))
            {
                GenDraw.DrawLineBetween(a, b, color, lineWidth);
            }
        }

        /// <summary>Drop-in for <c>GenDraw.DrawLineBetween(Vector3, Vector3, Material, float)</c>.
        /// The caller's material is kept unless the ends are on different floors.</summary>
        public static void DrawLinkLine(Vector3 a, Vector3 b, Material mat, float lineWidth)
        {
            if (!RouteLinkLine(ref a, ref b))
            {
                GenDraw.DrawLineBetween(a, b, mat, lineWidth);
            }
        }

        /// <summary>True when the line was drawn as a cross-floor link. Otherwise the caller
        /// draws its own line between <paramref name="a"/> and <paramref name="b"/>, which
        /// may have been lifted into the viewed floor.</summary>
        private static bool RouteLinkLine(ref Vector3 a, ref Vector3 b)
        {
            try
            {
                return TryDrawCrossBandLink(ref a, ref b);
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " link line draw threw: " + e, 762195990);
                return false;
            }
        }

        private const float LinkLineWidth = 0.25f;

        private static Material linkLineMat;

        /// <summary>Vanilla's line material (its texture and shader, so its transparency),
        /// tinted a brighter cyan than vanilla's own <c>Color.cyan</c> line.</summary>
        internal static Material LinkLineMat => linkLineMat ??= MaterialPool.MatFrom(GenDraw.LineTexPath,
            ShaderDatabase.Transparent, LinkLineColor);

        internal static readonly Color LinkLineColor = new Color(0.4f, 1f, 1f);

        private static bool TryDrawCrossBandLink(ref Vector3 a, ref Vector3 b)
        {
            if (!ABGuard.On(ABGuard.Rendering))
            {
                return false;
            }
            Map map = Find.CurrentMap;
            ABBandMap bands = ABBands.CompOf(map);
            if (bands == null || !bands.Banded)
            {
                return false;
            }
            IntVec3 cellA = a.ToIntVec3();
            IntVec3 cellB = b.ToIntVec3();
            if (!cellA.InBounds(map) || !cellB.InBounds(map))
            {
                return false;
            }
            int bandA = bands.BandOf(cellA);
            int bandB = bands.BandOf(cellB);
            int viewBand = ABBandView.CurrentBand(map);
            if (bandA == bandB)
            {
                // Both ends on one floor. Lift them only when that floor is another one and
                // either end shows through the viewed floor, the same test the selection
                // brackets use. The caller then draws its own line.
                if (bandA != viewBand
                    && (ABBelowOverlays.TryLocalizeToView(map, a, out _)
                        || ABBelowOverlays.TryLocalizeToView(map, b, out _)))
                {
                    a = LiftToView(bands, viewBand, a);
                    b = LiftToView(bands, viewBand, b);
                }
                return false;
            }
            Vector3 liftedA = LiftToView(bands, viewBand, a);
            Vector3 liftedB = LiftToView(bands, viewBand, b);
            // Meta-overlay altitude, as vanilla's turret forced-target line uses. On level -1
            // every line, vanilla's included, shows about half as bright as on the surface,
            // whatever its altitude.
            liftedA.y = liftedB.y = AltitudeLayer.MetaOverlays.AltitudeFor();
            // Zero length when one end is straight above the other; GenDraw then draws
            // nothing and the tag is the only cue.
            GenDraw.DrawLineBetween(liftedA, liftedB, LinkLineMat, LinkLineWidth);
            try
            {
                if (bandA != viewBand)
                {
                    ABLinkLineLabels.Add(map, liftedA, bands.LevelOf(cellA));
                }
                if (bandB != viewBand)
                {
                    ABLinkLineLabels.Add(map, liftedB, bands.LevelOf(cellB));
                }
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " link line tag threw: " + e, 762195992);
            }
            return true;
        }
    }

    /// <summary>
    /// JOB LINES. The white lines from a selected pawn to its destination and queued
    /// targets are drawn to real positions, so a cross-band job draws a line hundreds of
    /// cells off the screen - read as "the pathing line skips around".
    ///
    /// Reimplemented rather than postfixed because the geometry is a CHAIN: each segment
    /// starts where the previous ended, so individual endpoints cannot be corrected after
    /// the fact.
    /// </summary>
    [HarmonyPatch(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.DrawLinesBetweenTargets))]
    public static class Patch_JobTracker_ABLocalizeJobLines
    {
        private static readonly AccessTools.FieldRef<Pawn_JobTracker, Pawn> PawnRef =
            AccessTools.FieldRefAccess<Pawn_JobTracker, Pawn>("pawn");

        private static bool Prefix(Pawn_JobTracker __instance)
        {
            Pawn pawn;
            try
            {
                pawn = PawnRef(__instance);
                if (pawn == null || !pawn.Spawned)
                {
                    return true;
                }
                ABBandMap bands = ABBands.CompOf(pawn.Map);
                if (bands == null || !bands.Banded)
                {
                    return true; // ordinary map: vanilla
                }
            }
            catch
            {
                return true;
            }

            try
            {
                float alt = AltitudeLayer.Item.AltitudeFor();
                // ⚠ THE CHAIN START WAS THE ONE UNLIFTED POINT IN THIS METHOD, AND IT DREW A
                // LINE STRAIGHT UP OR DOWN THE MAP. Every other endpoint below goes through
                // LocalizeForPawn; this one used the pawn's raw world position. On the pawn's
                // own band that is identical, so it was invisible - but when you look DOWN at
                // a pawn the renderer draws it lifted into the viewed band while this point
                // stayed a full Slot below, so the first segment ran vertically off the
                // screen toward the pawn's real coordinates. Exactly the same defect as the
                // one fixed in LocalizeForPawn itself, in the same file, missed because the
                // fix was applied to the helper and not audited at the call sites.
                Vector3 a = ABUIGeometry.LocalizeForPawn(pawn, pawn.DrawPos);
                a.y = alt;
                if (pawn.pather.curPath != null)
                {
                    a = ABUIGeometry.LocalizeForPawn(pawn, pawn.pather.Destination.CenterVector3);
                }
                else if (__instance.curJob != null && __instance.curJob.def != JobDefOf.LayDown
                    && __instance.curJob.targetA.IsValid
                    && (!__instance.curJob.targetA.HasThing
                        || (__instance.curJob.targetA.Thing.Spawned
                            && __instance.curJob.targetA.Thing.Map == pawn.Map)))
                {
                    Vector3 b = ABUIGeometry.LocalizeForPawn(pawn, __instance.curJob.targetA.CenterVector3);
                    GenDraw.DrawLineBetween(a, b, alt);
                    a = b;
                }
                JobQueue queue = __instance.jobQueue;
                if (queue == null)
                {
                    return false;
                }
                for (int i = 0; i < queue.Count; i++)
                {
                    Job job = queue[i].job;
                    if (job.targetA.IsValid)
                    {
                        if (!job.targetA.HasThing
                            || (job.targetA.Thing.Spawned && job.targetA.Thing.Map == pawn.Map))
                        {
                            Vector3 c = ABUIGeometry.LocalizeForPawn(pawn, job.targetA.CenterVector3);
                            GenDraw.DrawLineBetween(a, c, alt);
                            a = c;
                        }
                        continue;
                    }
                    List<LocalTargetInfo> queueA = job.targetQueueA;
                    if (queueA == null)
                    {
                        continue;
                    }
                    for (int j = 0; j < queueA.Count; j++)
                    {
                        if (!queueA[j].HasThing
                            || (queueA[j].Thing.Spawned && queueA[j].Thing.Map == pawn.Map))
                        {
                            Vector3 d = ABUIGeometry.LocalizeForPawn(pawn, queueA[j].CenterVector3);
                            GenDraw.DrawLineBetween(a, d, alt);
                            a = d;
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: job line draw threw: " + e, 762195880);
            }
            return false;
        }
    }
}

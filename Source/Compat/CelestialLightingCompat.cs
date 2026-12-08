using System;
using System.Reflection;
using System.Text;
using HarmonyLib;
using LudeonTK;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// Soft compat with Celestial Lighting (joof.celestiallighting), a purely visual lighting
    /// overhaul. Detection and binding are by reflection only; neither mod references the
    /// other's assembly, and every failure path here falls open to "Celestial Lighting is not
    /// installed".
    ///
    /// ⚠ CELESTIAL LIGHTING IS COSMETIC BY DESIGN. It never writes glowGrid or any gameplay
    /// light value, and nothing in this file may change that. Everything below moves vertex
    /// COLOURS on a mesh; no band-resolution result is ever fed back into a grid.
    ///
    /// Each floor is lit by vanilla's own lighting overlay (stacked rendering), so their
    /// postfixes on SectionLayer_LightingOverlay.Regenerate run as on any map
    /// (<see cref="OverlayExternallyOwned"/> is false). Their independent layers (night
    /// desaturation, eave shade, sun-shadow mesh) resolve glow, roof, edifice and room through
    /// their CellResolver, which is given the band mapping here so a cell reads the level that
    /// shows through it. Untested in game since the copy layers were removed: how their
    /// layers combine with a lower floor's image on open-air cells is unverified.
    /// </summary>
    [StaticConstructorOnStartup]
    public static class CelestialLightingCompat
    {
        public const string PackageId = "joof.celestiallighting";

        private const string ResolverType = "CelestialLighting.CellResolver";
        private const string PassesType = "CelestialLighting.OverlayPasses";

        private static bool active;

        /// <summary>Optional diagnostic reach-ins. Not required for binding: their absence costs the
        /// dev report, not the feature.</summary>
        private static FieldInfo logNextField;

        private static MethodInfo forceRebuild;

        private static string bindReport = "never attempted";

        /// <summary>True once binding succeeded. Read on the render path, so it is a plain
        /// field test rather than a lazy resolve.</summary>
        public static bool Active => active;

        static CelestialLightingCompat()
        {
            try
            {
                if (!ModsConfig.IsActive(PackageId) && !ModsConfig.IsActive(PackageId + "_steam"))
                {
                    bindReport = "Celestial Lighting is not active in this load";
                    ABLog.Dev("Celestial Lighting compat: not present");
                    return;
                }
                Bind();
            }
            catch (Exception e)
            {
                // A binding failure must never cost us the map. Their effects stay wrong on
                // banded maps; ours keep working exactly as they did before this file existed.
                active = false;
                Log.ErrorOnce(ABLog.Tag + " Celestial Lighting compat bind threw (compat disabled,"
                    + " everything else unaffected): " + e, 762195897);
            }
        }

        private static void Bind()
        {
            Type resolver = AccessTools.TypeByName(ResolverType);
            Type passes = AccessTools.TypeByName(PassesType);
            if (resolver == null || passes == null)
            {
                bindReport = "CellResolver=" + (resolver != null) + " OverlayPasses=" + (passes != null)
                    + " - their build predates the integration hook";
                ABLog.Dev("Celestial Lighting compat: active but CellResolver/OverlayPasses not"
                    + " found - their build predates the integration hook. Skipping.");
                return;
            }

            // ⚠ THE DELEGATE TYPES ARE SHARED, SO THESE ARE ORDINARY ASSIGNMENTS.
            // Func<Map, IntVec3, IntVec3> resolves to the same runtime type in both assemblies
            // (System.Core plus Assembly-CSharp), which is the whole reason this integration
            // needs no reference in either direction. Only the FIELD is reached reflectively.
            FieldInfo resolveCell = AccessTools.Field(resolver, "ResolveCell");
            FieldInfo bandOf = AccessTools.Field(resolver, "BandOf");
            FieldInfo externallyOwned = AccessTools.Field(resolver, "OverlayExternallyOwned");

            MethodInfo occlusion = AccessTools.Method(passes, "IndoorSkyOcclusion",
                new[] { typeof(Map), typeof(CellRect), typeof(Color32[]) });
            MethodInfo fill = AccessTools.Method(passes, "VectorLightFill",
                new[] { typeof(Map), typeof(CellRect), typeof(Color32[]) });

            if (resolveCell == null || bandOf == null || externallyOwned == null
                || occlusion == null || fill == null)
            {
                bindReport = "hook incomplete: resolveCell=" + (resolveCell != null)
                    + " bandOf=" + (bandOf != null) + " owned=" + (externallyOwned != null)
                    + " occlusion=" + (occlusion != null) + " fill=" + (fill != null);
                ABLog.Dev("Celestial Lighting compat: hook present but incomplete"
                    + " (resolveCell=" + (resolveCell != null)
                    + " bandOf=" + (bandOf != null)
                    + " owned=" + (externallyOwned != null)
                    + " occlusion=" + (occlusion != null)
                    + " fill=" + (fill != null)
                    + "). Skipping rather than half-binding.");
                return;
            }

            resolveCell.SetValue(null, (Func<Map, IntVec3, IntVec3>)ResolveCell);
            bandOf.SetValue(null, (Func<Map, IntVec3, int>)BandOf);
            externallyOwned.SetValue(null, (Func<Map, bool>)OverlayExternallyOwned);

            // Diagnostic reach-ins, best effort.
            Type fillPatch = AccessTools.TypeByName("CelestialLighting.Patch_VectorLightFill");
            logNextField = fillPatch == null ? null : AccessTools.Field(fillPatch, "LogNext");
            forceRebuild = AccessTools.Method("CelestialLighting.VectorShadowRedraw:ForceRebuild");

            active = true;
            bindReport = "BOUND";
            ABLog.Dev("Celestial Lighting compat: BOUND (cell resolver)");
        }

        /// <summary>
        /// One-click chain report: did we bind, and what does the cell under the mouse resolve
        /// to. Arms their §20 dump and forces a whole-map rebuild so the dump fires on the next
        /// regenerate.
        /// </summary>
        [DebugAction("As above", "AB2: celestial lighting report",
            allowedGameStates = AllowedGameStates.PlayingOnMap)]
        private static void CelestialReport()
        {
            Map map = Find.CurrentMap;
            if (map == null)
            {
                return;
            }

            StringBuilder sb = new StringBuilder();
            sb.AppendLine(ABLog.Tag + " Celestial Lighting compat report");
            sb.AppendLine("  installed: " + (ModsConfig.IsActive(PackageId)
                || ModsConfig.IsActive(PackageId + "_steam")));
            sb.AppendLine("  bind: " + bindReport + "  (active=" + active + ")");
            sb.AppendLine("  banded map: " + ABBands.Banded(map)
                + "   rendering guard: " + ABGuard.On(ABGuard.Rendering));
            sb.AppendLine("  overlay externally owned (their postfixes skip): "
                + OverlayExternallyOwned(map));
            sb.AppendLine("  skyGlow: " + (map.skyManager?.CurSkyGlow ?? -1f).ToString("F3")
                + "   (§20 fill outdoors scales by 1-skyGlow, so daylight = ZERO by design)");

            IntVec3 c = UI.MouseCell();
            if (c.InBounds(map))
            {
                ABBandMap bands = ABBands.CompOf(map);
                IntVec3 resolved = ResolveCell(map, c);
                sb.AppendLine("  mouse cell " + c + " band=" + BandOf(map, c)
                    + (bands != null && bands.Banded ? " gutter=" + bands.InGutter(c) : ""));
                sb.AppendLine("    resolves to " + resolved + " band=" + BandOf(map, resolved)
                    + (resolved == c ? "  (IDENTITY - opaque, bottom band or seam)" : "  (SEE-THROUGH)"));
                sb.AppendLine("    resolved cell roofed=" + map.roofGrid.Roofed(resolved)
                    + "  (roofed cells keep full fill regardless of daylight)");
            }

            if (logNextField != null && forceRebuild != null)
            {
                logNextField.SetValue(null, true);
                forceRebuild.Invoke(null, null);
                sb.AppendLine("  ARMED their §20 dump and forced a whole-map rebuild -"
                    + " look for a '[CelestialLighting §20 fill]' line next.");
            }

            Log.Message(sb.ToString());
        }

        /// <summary>
        /// Cell -> the cell whose content is actually drawn there.
        ///
        /// </summary>
        private static IntVec3 ResolveCell(Map map, IntVec3 cell)
        {
            ABBandMap bands = ABBands.CompOf(map);
            if (bands == null || !bands.Banded)
            {
                return cell;
            }
            if (!ABBands.TryResolveVisibleFrom(map, bands, cell, requireUnfogged: false,
                    out IntVec3 below, out _))
            {
                return cell;
            }
            return below;
        }

        /// <summary>
        /// Band id, used on their side to keep light and line-of-sight inside one level.
        ///
        /// ⚠ A GUTTER CELL RETURNS NEGATIVE, WHICH IS WHAT KEEPS LIGHT OFF THE SEAM. The seam
        /// rows are impassable open air with everything cleared, so to any flood or ray march
        /// they read as an open corridor spanning the map into the bands above and below - the
        /// §49.1 leak, in a new place. A negative band never lights and is never lit, so their
        /// DDA cannot walk it even if a lamp sits right against the edge.
        /// </summary>
        private static int BandOf(Map map, IntVec3 cell)
        {
            ABBandMap bands = ABBands.CompOf(map);
            if (bands == null || !bands.Banded)
            {
                return 0;
            }
            if (!cell.InBounds(map) || bands.InGutter(cell))
            {
                return -1;
            }
            return bands.BandOf(cell);
        }

        /// <summary>Whether this mod draws its own lighting overlay instead of vanilla's, so
        /// their postfixes should skip vanilla's. Never since stacked rendering: every floor
        /// uses vanilla's overlay.</summary>
        private static bool OverlayExternallyOwned(Map map)
        {
            return false;
        }

    }
}

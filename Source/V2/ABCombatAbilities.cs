using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    // Vanilla primary targets already use the verb shoot-line patch. Destination selectors
    // measure from the selected pawn/item and validate their own range and sight.
    public static class ABCombatAbilities
    {
        public static int destSolves;

        public static void ResetCounters()
        {
            destSolves = 0;
        }

        public static string CounterReport()
        {
            return "abilities: crossBandDestinations=" + destSolves;
        }

        internal static bool DifferentBands(Map map, IntVec3 origin, IntVec3 target,
            out ABBandMap bands)
        {
            bands = ABCombatV2.Enabled && map != null ? ABBands.CompOf(map) : null;
            return bands != null && bands.Banded && origin.InBounds(map) && target.InBounds(map)
                && bands.BandOf(origin) != bands.BandOf(target);
        }

        internal static bool TryEffectFloor(Map map, IntVec3 center, out CellRect floor)
        {
            ABBandMap bands = ABCombatV2.Enabled && map != null ? ABBands.CompOf(map) : null;
            floor = default;
            if (bands == null || !bands.Banded || !center.InBounds(map) || bands.InGutter(center))
            {
                return false;
            }
            floor = bands.RectOfBand(bands.BandOf(center));
            return true;
        }

        internal static bool TryPreviewCell(Map map, ABBandMap bands, IntVec3 viewCell,
            out IntVec3 cell)
        {
            cell = viewCell;
            if (!viewCell.InBounds(map) || bands.InGutter(viewCell))
            {
                return false;
            }

            // Resolve the same visible cell as mouse click-through, including opaque
            // floors and columns covered by an edifice on the viewed floor.
            if (ABMouseDescend.Enabled && ABBelowClickThrough.Enabled
                && !ABBands.CoveredAt(map, viewCell)
                && ABBands.TryResolveVisibleFrom(map, bands, viewCell, requireUnfogged: true,
                    out IntVec3 below, out _))
            {
                cell = below;
            }
            return true;
        }

        internal static bool DestinationInRange(Map map, ABBandMap bands, IntVec3 origin,
            IntVec3 target, CompProperties_EffectWithDest props)
        {
            if (bands.InGutter(origin) || bands.InGutter(target))
            {
                return false;
            }

            float range = props.range;
            if (props.requiresLineOfSight)
            {
                // Keep Skip's opening search and its existing arc distance budget.
                return ABShaft.TrySolveArc(map, origin, target, range > 0f ? range : float.MaxValue,
                    0f, out _);
            }

            // Range-only effects measure direct physical distance across the storeys.
            // Word of Love asks for neither a distance limit nor an opening.
            return !(range > 0f) || ABShaft.CrossBandDistance(bands, origin, target) <= range;
        }
    }

    [HarmonyPatch(typeof(Ability), nameof(Ability.GetAffectedTargets))]
    internal static class Patch_Psycast_ABAffectedTargets
    {
        private static void Postfix(Ability __instance, LocalTargetInfo target,
            ref IEnumerable<LocalTargetInfo> __result)
        {
            Map map = __instance.pawn?.Map;
            if (__instance is Psycast && __instance.def.HasAreaOfEffect && __instance.def.canUseAoeToGetTargets
                && (!target.HasThing || target.Thing.MapHeld == map)
                && ABCombatAbilities.TryEffectFloor(map, target.Cell, out CellRect floor))
            {
                __result = __result.Where(candidate => floor.Contains(candidate.Cell));
            }
        }
    }

    [HarmonyPatch(typeof(CompAbilityEffect_WithDest), nameof(CompAbilityEffect_WithDest.CanHitTarget))]
    internal static class Patch_AbilityDestination_ABCrossBand
    {
        private static bool Prefix(CompAbilityEffect_WithDest __instance, LocalTargetInfo target,
            LocalTargetInfo ___selectedTarget, ref bool __result)
        {
            Pawn caster = __instance.parent?.pawn;
            if (!target.IsValid || !___selectedTarget.IsValid || caster == null || !caster.Spawned
                || (___selectedTarget.HasThing && ___selectedTarget.Thing.MapHeld != caster.Map)
                || (target.HasThing && target.Thing.MapHeld != caster.Map)
                || !ABCombatAbilities.DifferentBands(caster.Map, ___selectedTarget.Cell, target.Cell,
                    out ABBandMap bands))
            {
                return true;
            }

            // Teleport's override still checks pawn/item placement before calling the base.
            __result = ABCombatAbilities.DestinationInRange(caster.Map, bands, ___selectedTarget.Cell,
                target.Cell, __instance.Props);
            if (__result)
            {
                ABCombatAbilities.destSolves++;
            }
            return false;
        }
    }

    [HarmonyPatch(typeof(CompAbilityEffect_WithDest), nameof(CompAbilityEffect_WithDest.DrawHighlight))]
    internal static class Patch_AbilityDestination_ABPreview
    {
        private static bool Prefix(CompAbilityEffect_WithDest __instance, LocalTargetInfo target,
            LocalTargetInfo ___selectedTarget)
        {
            Pawn caster = __instance.parent?.pawn;
            Map map = caster?.Map;
            ABBandMap bands = map != null ? ABBands.CompOf(map) : null;
            float range = __instance.Props.range;
            if (!ABCombatV2.Enabled || !ABGuard.On(ABGuard.Rendering) || Find.CurrentMap != map
                || bands == null || !bands.Banded || !___selectedTarget.IsValid
                || !___selectedTarget.Cell.InBounds(map) || bands.InGutter(___selectedTarget.Cell)
                || !(range > 0f && range < GenRadial.MaxRadialPatternRadius))
            {
                return true;
            }

            IntVec3 origin = ___selectedTarget.Cell;
            int viewBand = ABBandView.CurrentBand(map);
            GenDraw.DrawRadiusRing(bands.Translate(origin, viewBand), range, Color.white,
                cell => PreviewContains(__instance, map, bands, origin, cell));
            if (target.IsValid)
            {
                GenDraw.DrawTargetHighlight(target);
            }
            return false;
        }

        private static bool PreviewContains(CompAbilityEffect_WithDest selector, Map map,
            ABBandMap bands, IntVec3 origin, IntVec3 viewCell)
        {
            if (!ABCombatAbilities.TryPreviewCell(map, bands, viewCell, out IntVec3 cell))
            {
                return false;
            }

            CompProperties_EffectWithDest props = selector.Props;
            bool geometry = bands.BandOf(cell) == bands.BandOf(origin)
                ? !props.requiresLineOfSight || GenSight.LineOfSight(origin, cell, map)
                : ABCombatAbilities.DestinationInRange(map, bands, origin, cell, props);
            return geometry && (!(selector is CompAbilityEffect_Teleport) && !props.requiresLineOfSight
                || selector.CanPlaceSelectedTargetAt(cell));
        }
    }
}

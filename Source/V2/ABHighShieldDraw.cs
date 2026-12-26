using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow;

internal static class ABHighShieldDraw
{
    [ThreadStatic] private static Thing projected;
    [ThreadStatic] private static CompProperties_ProjectileInterceptor projectedProps;
    [ThreadStatic] private static int offset;
    [ThreadStatic] private static float radius;

    [HarmonyPatch(typeof(DynamicDrawManager), nameof(DynamicDrawManager.DrawDynamicThings))]
    private static class DrawViewedSection
    {
        private static void Postfix(Map ___map)
        {
            if (ABStacked.InBandPass || ___map != Find.CurrentMap)
                return;
            ABBandMap bands = ABBands.CompOf(___map);
            if (bands?.Banded != true)
                return;
            var interceptors = ___map.listerThings.ThingsInGroup(ThingRequestGroup.ProjectileInterceptor);
            if (interceptors.Count == 0)
                return;

            int viewBand = ABBandView.RenderBand(___map);
            if (viewBand == 0)
                return;

            CellRect view = Find.CameraDriver.CurrentViewRect;
            for (int i = 0; i < interceptors.Count; i++)
            {
                Thing thing = interceptors[i];
                if (!ABHighShield.IsHigh(thing))
                    continue;
                int floors = viewBand - bands.BandOf(thing.Position);
                if (floors <= 0)
                    continue;

                var shield = thing.TryGetComp<CompProjectileInterceptor>();
                float slice = ABHighShield.SectionRadius(shield.Props.radius, floors);
                if (slice <= 0f || !view.ExpandedBy(Mathf.CeilToInt(slice * 1.17f + 1f))
                        .Contains(bands.Translate(thing.Position, viewBand)) || thing.Position.Fogged(___map))
                    continue;

                projected = thing;
                projectedProps = shield.Props;
                offset = floors * bands.Slot;
                radius = slice;
                try
                {
                    shield.PostDraw();
                }
                finally
                {
                    projected = null;
                    projectedProps = null;
                }
            }
        }
    }

    private static Vector3 DrawPosition(Thing thing)
    {
        Vector3 pos = thing.DrawPos;
        if (thing == projected)
            pos.z += offset;
        return pos;
    }

    private static float DrawRadius(CompProperties_ProjectileInterceptor props) =>
        props == projectedProps ? radius : props.radius;

    [HarmonyPatch(typeof(CompProjectileInterceptor), nameof(CompProjectileInterceptor.PostDraw))]
    private static class ProjectNativeField
    {
        private static bool Prefix(CompProjectileInterceptor __instance)
        {
            Thing thing = __instance.parent;
            if (!ABStacked.InBandPass || !ABHighShield.IsHigh(thing))
                return true;

            Map map = thing.Map;
            ABBandMap bands = ABBands.CompOf(map);
            int floors = ABBandView.RenderBand(map) - bands.BandOf(thing.Position);
            return floors <= 0 || ABHighShield.SectionRadius(__instance.Props.radius, floors) <= 0f;
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var position = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.DrawPos));
            var nativeRadius = AccessTools.Field(typeof(CompProperties_ProjectileInterceptor),
                nameof(CompProperties_ProjectileInterceptor.radius));
            foreach (CodeInstruction instruction in instructions)
            {
                if (instruction.Calls(position))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = AccessTools.Method(typeof(ABHighShieldDraw), nameof(DrawPosition));
                }
                else if (instruction.LoadsField(nativeRadius))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = AccessTools.Method(typeof(ABHighShieldDraw), nameof(DrawRadius));
                }
                yield return instruction;
            }
        }
    }
}

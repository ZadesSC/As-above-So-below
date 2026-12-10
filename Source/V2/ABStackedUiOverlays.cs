using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    // Map-wide UI overlays belong to the viewed floor only. Vanilla draws each of these once for
    // the whole map, so without these tags every lower floor's image would take its share of
    // them as well (#155). The tags only leave them out of the lower floors' share of the frame.

    /// <summary>Designation icons. Cell designations are drawn as one instanced batch per def
    /// for the whole map; thing designations use the same icon material.</summary>
    [HarmonyPatch(typeof(DesignationManager), nameof(DesignationManager.DrawDesignations))]
    public static class Patch_DesignationManager_ABStackedViewOnly
    {
        private static void Prefix()
        {
            if (!ABStacked.On)
            {
                return;
            }
            List<DesignationDef> defs = DefDatabase<DesignationDef>.AllDefsListForReading;
            for (int i = 0; i < defs.Count; i++)
            {
                ABStackedWaylith.ViewOnly(defs[i].iconMat);
            }
        }
    }

    /// <summary>Thing overlays (forbidden, needs power, power off, broken down, out of fuel and
    /// the rest). OverlayDrawer queues every one on the map into its own draw batch, with
    /// materials that change from frame to frame (pulsing ones are faded copies), so the
    /// materials are taken from the batch as it is flushed.</summary>
    [HarmonyPatch(typeof(OverlayDrawer), nameof(OverlayDrawer.DrawAllOverlays))]
    public static class Patch_OverlayDrawer_ABStackedViewOnly
    {
        private static readonly AccessTools.FieldRef<OverlayDrawer, DrawBatch> BatchOf =
            AccessTools.FieldRefAccess<OverlayDrawer, DrawBatch>("drawBatch");

        internal static DrawBatch flushing;

        private static void Prefix(OverlayDrawer __instance)
        {
            flushing = ABStacked.On ? BatchOf(__instance) : null;
        }

        private static void Finalizer()
        {
            flushing = null;
        }
    }

    [HarmonyPatch(typeof(DrawBatch), nameof(DrawBatch.Flush))]
    public static class Patch_DrawBatch_ABStackedViewOnly
    {
        private static readonly FieldInfo Batches = AccessTools.Field(typeof(DrawBatch), "batches");

        private static readonly Action<object> TagKeys = (Action<object>)Delegate.CreateDelegate(typeof(Action<object>),
            typeof(KeyMaterials<,>).MakeGenericType(Batches.FieldType.GetGenericArguments())
                .GetMethod(nameof(KeyMaterials<int, int>.Tag)));

        private static void Prefix(DrawBatch __instance)
        {
            if (__instance == Patch_OverlayDrawer_ABStackedViewOnly.flushing)
            {
                TagKeys(Batches.GetValue(__instance));
            }
        }

        private static class KeyMaterials<K, V> where K : struct
        {
            private static readonly AccessTools.StructFieldRef<K, Material> MaterialOf =
                AccessTools.StructFieldRefAccess<K, Material>("material");

            public static void Tag(object batches)
            {
                foreach (KeyValuePair<K, V> e in (Dictionary<K, V>)batches)
                {
                    K key = e.Key;
                    ABStackedWaylith.ViewOnly(MaterialOf(ref key));
                }
            }
        }
    }

    /// <summary>Cell overlays drawn from whole-map meshes: areas (home, allowed areas and the
    /// rest), roofs, fertility, pollution, terrain affordance and others. Each drawer owns its
    /// meshes; its material is a shared solid colour, so the meshes are tagged instead.</summary>
    [HarmonyPatch(typeof(CellBoolDrawer), "ActuallyDraw")]
    public static class Patch_CellBoolDrawer_ABStackedViewOnly
    {
        private static readonly AccessTools.FieldRef<CellBoolDrawer, List<Mesh>> MeshesOf =
            AccessTools.FieldRefAccess<CellBoolDrawer, List<Mesh>>("meshes");

        private static void Postfix(CellBoolDrawer __instance)
        {
            if (!ABStacked.On)
            {
                return;
            }
            List<Mesh> meshes = MeshesOf(__instance);
            for (int i = 0; i < meshes.Count; i++)
            {
                ABStackedWaylith.ViewOnly(meshes[i]);
            }
        }
    }
}

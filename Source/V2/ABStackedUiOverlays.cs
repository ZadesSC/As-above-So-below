using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    // Map-wide UI overlays belong to the viewed floor only. Vanilla draws each of these once for
    // the whole map, so without these tags every lower floor's image would take its share of
    // them as well (#155). The tags only leave them out of the lower floors' share of the frame.
    // Odyssey's grav engine footprint outline (SubstructureGrid.DrawSubstructureFootprint) is
    // left untagged on purpose: it stays visible from the floors above.

    /// <summary>Designations. Batched cell designations are drawn as one instanced batch per def
    /// for the whole map, so their icons are tagged. Every other designation is drawn only inside
    /// the view rect grown by 3 cells; on a banded map that grown rect is kept to the viewed
    /// floor's rows, as across the 2-row gutter it reaches the top row of the floor below, whose
    /// marks would land past the viewed floor's south edge and in that floor's image.</summary>
    [HarmonyPatch(typeof(DesignationManager), nameof(DesignationManager.DrawDesignations))]
    public static class Patch_DesignationManager_ABStackedViewOnly
    {
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            MethodInfo expanded = AccessTools.Method(typeof(CellRect), nameof(CellRect.ExpandedBy), new[] { typeof(int) });
            MethodInfo clip = AccessTools.Method(typeof(Patch_DesignationManager_ABStackedViewOnly), nameof(ViewedFloorOnly));
            foreach (CodeInstruction ins in code)
            {
                yield return ins;
                if (ins.Calls(expanded))
                {
                    yield return new CodeInstruction(OpCodes.Call, clip);
                }
            }
        }

        private static CellRect ViewedFloorOnly(CellRect rect)
        {
            Map map = Find.CurrentMap;
            ABBandMap bands = ABBands.CompOf(map);
            if (bands == null || !bands.Banded)
            {
                return rect;
            }
            return rect.ClipInsideRect(bands.RectOfBand(ABBandView.CurrentBand(map)));
        }

        private static void Prefix()
        {
            if (!ABStacked.On)
            {
                return;
            }
            List<DesignationDef> defs = DefDatabase<DesignationDef>.AllDefsListForReading;
            for (int i = 0; i < defs.Count; i++)
            {
                if (defs[i].targetType == TargetType.Cell && defs[i].shouldBatchDraw)
                {
                    ABStackedWaylith.ViewOnly(defs[i].iconMat);
                }
            }
        }
    }

    /// <summary>The batched cell designations of the whole map go into one draw, over the curtain
    /// outside the viewed floor. Other floors' icons are moved far off screen when the batch is
    /// built, and the batch is rebuilt when the floor drawn changes (#191).</summary>
    [HarmonyPatch(typeof(DesignationManager), "CalculateCellDesignationDrawMatricies")]
    public static class Patch_DesignationManager_ABBatchViewedFloor
    {
        private static readonly Vector3 OffScreen = new Vector3(-10000f, 0f, -10000f);

        private static void Prefix(DesignationDef def, Map ___map, DefMap<DesignationDef, bool> ___designationMatriciesDirty)
        {
            ABBandMap bands = ABBands.CompOf(___map);
            if (bands == null || !bands.Banded)
            {
                return;
            }
            if (bands.designationRows == null)
            {
                bands.designationRows = new DefMap<DesignationDef, int>();
            }
            int row = Patch_CameraDriver_ABClipViewToBand.FirstRowDrawn(___map);
            // Offset by 2 so the map's default 0 never matches a real value.
            if (bands.designationRows[def] != row + 2)
            {
                bands.designationRows[def] = row + 2;
                ___designationMatriciesDirty[def] = true;
            }
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            MethodInfo drawLoc = AccessTools.Method(typeof(Designation), nameof(Designation.DrawLoc));
            MethodInfo ours = AccessTools.Method(typeof(Patch_DesignationManager_ABBatchViewedFloor), nameof(DrawLoc));
            int found = 0;
            foreach (CodeInstruction ins in code)
            {
                if (ins.Calls(drawLoc))
                {
                    ins.opcode = OpCodes.Call;
                    ins.operand = ours;
                    found++;
                }
                yield return ins;
            }
            if (found != 1)
            {
                Log.Warning(ABLog.Tag + " designation batch: found " + found + " DrawLoc call(s), expected 1; "
                    + "other floors' designations may show outside the viewed floor.");
            }
        }

        private static Vector3 DrawLoc(Designation designation)
        {
            return Patch_CameraDriver_ABClipViewToBand.OnOtherFloor(designation.designationManager.map, designation.target.Cell)
                ? OffScreen : designation.DrawLoc();
        }
    }

    /// <summary>Vanilla draws thing overlays for the whole map, over the curtain outside the
    /// viewed floor. Things on other floors keep only the burning wick, which shows through
    /// openings (#191).</summary>
    [HarmonyPatch(typeof(OverlayDrawer), nameof(OverlayDrawer.DrawOverlay))]
    public static class Patch_OverlayDrawer_ABViewedFloorOnly
    {
        private static void Prefix(Thing t, ref OverlayTypes overlayType)
        {
            if (Patch_CameraDriver_ABClipViewToBand.OnOtherFloor(t.MapHeld, t.PositionHeld))
            {
                overlayType &= OverlayTypes.BurningWick;
            }
        }
    }

    /// <summary>Thing overlays (forbidden, needs power, power off, broken down, out of fuel and
    /// the rest). OverlayDrawer queues every one on the map into its own draw batch, with
    /// materials that change from frame to frame (pulsing ones are faded copies), so the
    /// materials are taken from the batch as it is flushed. The burning wick, drawn from the
    /// same batch, is an effect rather than a mark and stays visible from above.</summary>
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

    [StaticConstructorOnStartup]
    [HarmonyPatch(typeof(DrawBatch), nameof(DrawBatch.Flush))]
    public static class Patch_DrawBatch_ABStackedViewOnly
    {
        private static readonly FieldInfo Batches = AccessTools.Field(typeof(DrawBatch), "batches");

        private static readonly Material WickA = (Material)AccessTools.Field(typeof(OverlayDrawer), "WickMaterialA").GetValue(null);

        private static readonly Material WickB = (Material)AccessTools.Field(typeof(OverlayDrawer), "WickMaterialB").GetValue(null);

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
                    Material mat = MaterialOf(ref key);
                    if (mat != WickA && mat != WickB)
                    {
                        ABStackedWaylith.ViewOnly(mat);
                    }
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

    /// <summary>Odyssey's vacuum warning icons, drawn with the vacuum overlay as one instanced
    /// batch for the whole map.</summary>
    [StaticConstructorOnStartup]
    [HarmonyPatch(typeof(VacuumComponent), nameof(VacuumComponent.MapComponentDraw))]
    public static class Patch_VacuumComponent_ABStackedViewOnly
    {
        private static readonly Material Warning = (Material)AccessTools.Field(typeof(VacuumComponent), "IntWarningMat").GetValue(null);

        private static void Prefix()
        {
            if (ABStacked.On)
            {
                ABStackedWaylith.ViewOnly(Warning);
            }
        }
    }
}

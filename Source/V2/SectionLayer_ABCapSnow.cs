using System;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// Snow on the cells the mountain cap draws on (upper floors only: mass, and ground or
    /// floor cells at a drop).
    ///
    /// Vanilla's snow draws at the Terrain altitude, under the cap, so the cap's edge tile
    /// hid it. This layer draws the same snow over the cap instead: vanilla's 9-vertex fan,
    /// the same per-vertex depth and pollution weights, and a clone of vanilla's snow
    /// material queued above the cap's fades and below the cutout family, at an altitude
    /// above the cap and far below conduits, filth, blueprints and pawns. Deep snow covers
    /// the lip and outline, as it covers any ground. Vanilla's own snow is cleared on these
    /// cells (<see cref="Patch_SectionLayer_Snow_ABCap"/>), so no cell gets snow twice, and
    /// a rim cell matches the vanilla snow one row in.
    /// </summary>
    public class SectionLayer_ABCapSnow : SectionLayer
    {
        /// <summary>Above the cap's fade fans (+0.05 over the Floor altitude).</summary>
        private const float AltBias = 0.06f;

        private static readonly CachedTexture PollutedSnowTex = new CachedTexture("Other/SnowPolluted");

        private static Material snowClone;

        private readonly float[] adjValues = new float[9];

        private readonly Color32[] fanColors = new Color32[9];

        private static readonly int[] FanTris = { 7, 0, 1, 1, 2, 3, 3, 4, 5, 5, 6, 7, 7, 1, 8, 1, 3, 8, 3, 5, 8, 5, 7, 8 };

        private readonly bool[] capCells = new bool[17 * 17];

        private readonly bool[] lastCapCells = new bool[17 * 17];

        public SectionLayer_ABCapSnow(Section section) : base(section)
        {
            // Snow for depth; terrain, buildings and fog for which cells the cap draws on.
            relevantChangeTypes = (ulong)MapMeshFlagDefOf.Snow | (ulong)MapMeshFlagDefOf.Terrain
                | (ulong)MapMeshFlagDefOf.Buildings | (ulong)MapMeshFlagDefOf.FogOfWar;
        }

        public override bool Visible => DebugViewSettings.drawSnow && ABGuard.On(ABGuard.Rendering);

        internal static Material SnowMaterial
        {
            get
            {
                Material source = MatBases.Snow;
                if (source == null)
                {
                    return null;
                }
                if (snowClone == null)
                {
                    snowClone = new Material(source);
                }
                // Over the cap's fades (up to its low queue + 43), under the cutout family.
                snowClone.renderQueue = SectionLayer_ABMountainCap.LowQueue + 44;
                return snowClone;
            }
        }

        public override void Regenerate()
        {
            ClearSubMeshes(MeshParts.All);
            Map map = section.map;
            if (!ABGuard.On(ABGuard.Rendering))
            {
                return;
            }
            try
            {
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded || !SectionLayer_ABMountainCap.SectionHasUpperFloor(map, bands, section.CellRect))
                {
                    return;
                }
                CellRect rect = section.CellRect;
                bool capChanged = false;
                int i = 0;
                foreach (IntVec3 cell in rect)
                {
                    bool draws = SectionLayer_ABMountainCap.CapDrawsOn(map, bands, cell);
                    capChanged |= draws != lastCapCells[i];
                    capCells[i] = draws;
                    lastCapCells[i] = draws;
                    i++;
                }
                if (capChanged)
                {
                    // Vanilla's snow only regenerates on snow changes; clear it again on the
                    // cells that just joined or left the cap.
                    section.GetLayer(typeof(SectionLayer_Snow))?.Regenerate();
                }

                Material mat = SnowMaterial;
                if (mat == null)
                {
                    return;
                }
                LayerSubMesh sub = GetSubMesh(mat);
                if (ModsConfig.BiotechActive)
                {
                    sub.material.SetTexture(ShaderPropertyIDs.PollutedTex, PollutedSnowTex.Texture);
                }
                float y = AltitudeLayer.Floor.AltitudeFor() + AltBias;
                i = 0;
                foreach (IntVec3 cell in rect)
                {
                    if (capCells[i++])
                    {
                        AddCellFan(map, sub, cell, y);
                    }
                }
                if (sub.verts.Count > 0)
                {
                    FinalizeMesh(MeshParts.All);
                }
            }
            catch (Exception e)
            {
                ABGuard.Disable(ABGuard.Rendering, e, "cap snow layer");
            }
        }

        /// <summary>Vanilla SectionLayer_Snow's fan for one cell: the same vertex order and
        /// triangles as SectionLayerGeometryMaker_Solid, the same depth and pollution averages.
        /// Skipped when no vertex has snow.</summary>
        private void AddCellFan(Map map, LayerSubMesh sub, IntVec3 c, float y)
        {
            SnowGrid snow = map.snowGrid;
            float own = snow.GetDepth(c);
            for (int k = 0; k < 9; k++)
            {
                IntVec3 n = c + GenAdj.AdjacentCellsAndInsideForUV[k];
                adjValues[k] = n.InBounds(map) ? snow.GetDepth(n) : own;
            }
            Color32[] colors = fanColors;
            bool any = false;
            for (int v = 0; v < 9; v++)
            {
                float depth = Average(v);
                any |= depth > 0f;
                colors[v].a = Convert.ToByte(Mathf.Clamp01(depth) * 255f);
            }
            if (!any)
            {
                return;
            }
            for (int k = 0; k < 9; k++)
            {
                adjValues[k] = map.pollutionGrid.IsPolluted(c + GenAdj.AdjacentCellsAndInsideForUV[k]) ? 1f : 0f;
            }
            int first = sub.verts.Count;
            float x = c.x;
            float z = c.z;
            sub.verts.Add(new Vector3(x, y, z));
            sub.verts.Add(new Vector3(x, y, z + 0.5f));
            sub.verts.Add(new Vector3(x, y, z + 1f));
            sub.verts.Add(new Vector3(x + 0.5f, y, z + 1f));
            sub.verts.Add(new Vector3(x + 1f, y, z + 1f));
            sub.verts.Add(new Vector3(x + 1f, y, z + 0.5f));
            sub.verts.Add(new Vector3(x + 1f, y, z));
            sub.verts.Add(new Vector3(x + 0.5f, y, z));
            sub.verts.Add(new Vector3(x + 0.5f, y, z + 0.5f));
            for (int v = 0; v < 9; v++)
            {
                sub.colors.Add(new Color32(Convert.ToByte(Average(v) * 255f), byte.MaxValue, byte.MaxValue, colors[v].a));
            }
            for (int t = 0; t < FanTris.Length; t++)
            {
                sub.tris.Add(first + FanTris[t]);
            }
        }

        private float Average(int vertex)
        {
            var weights = SectionLayer_Snow.vertexWeights[vertex];
            float sum = 0f;
            for (int m = 0; m < weights.Count; m++)
            {
                sum += adjValues[weights[m]];
            }
            return sum / weights.Count;
        }
    }

    /// <summary>Clears vanilla's snow on the cells <see cref="SectionLayer_ABCapSnow"/>
    /// draws, so they never get snow twice. Vanilla's mesh keeps its geometry; only those
    /// cells' vertex alphas go to zero.</summary>
    [HarmonyPatch(typeof(SectionLayer_Snow), nameof(SectionLayer_Snow.Regenerate))]
    public static class Patch_SectionLayer_Snow_ABCap
    {
        private static readonly AccessTools.FieldRef<SectionLayer, Section> SectionOf =
            AccessTools.FieldRefAccess<SectionLayer, Section>("section");

        private static void Postfix(SectionLayer_Snow __instance)
        {
            try
            {
                if (!ABGuard.On(ABGuard.Rendering))
                {
                    return;
                }
                Section section = SectionOf(__instance);
                Map map = section?.map;
                ABBandMap bands = map != null ? ABBands.CompOf(map) : null;
                if (bands == null || !bands.Banded || !SectionLayer_ABMountainCap.SectionHasUpperFloor(map, bands, section.CellRect))
                {
                    return;
                }
                LayerSubMesh sub = null;
                foreach (LayerSubMesh s in __instance.subMeshes)
                {
                    if (s.material == MatBases.Snow)
                    {
                        sub = s;
                        break;
                    }
                }
                if (sub == null || sub.disabled)
                {
                    return;
                }
                // Same cell order as SectionLayerGeometryMaker_Solid: x outer, z inner, 9 each.
                CellRect rect = new CellRect(section.botLeft.x, section.botLeft.z, 17, 17);
                rect.ClipInsideMap(map);
                bool changed = false;
                int index = 0;
                for (int x = rect.minX; x <= rect.maxX; x++)
                {
                    for (int z = rect.minZ; z <= rect.maxZ; z++)
                    {
                        if (index + 9 <= sub.colors.Count && SectionLayer_ABMountainCap.CapDrawsOn(map, bands, new IntVec3(x, 0, z)))
                        {
                            for (int v = 0; v < 9; v++)
                            {
                                Color32 col = sub.colors[index + v];
                                col.a = 0;
                                sub.colors[index + v] = col;
                            }
                            changed = true;
                        }
                        index += 9;
                    }
                }
                if (changed)
                {
                    sub.mesh.SetColors(sub.colors);
                }
            }
            catch (Exception e)
            {
                ABGuard.Disable(ABGuard.Rendering, e, "vanilla snow under the cap");
            }
        }
    }
}

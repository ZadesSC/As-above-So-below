using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// Snow on the cells the mountain cap covers (upper floors only: mass, ground at a drop,
    /// and interior ground under the rim's rock fade; see SectionLayer_ABMountainCap.CapCovers).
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
    [StaticConstructorOnStartup]
    public class SectionLayer_ABCapSnow : SectionLayer_ABCapCover
    {
        private static readonly CachedTexture PollutedSnowTex = new CachedTexture("Other/SnowPolluted");

        private static Material snowClone;

        public SectionLayer_ABCapSnow(Section section) : base(section, MapMeshFlagDefOf.Snow)
        {
        }

        public override bool Visible => DebugViewSettings.drawSnow && base.Visible;

        internal static Material SnowMaterial => QueuedClone(MatBases.Snow, ref snowClone);

        protected override Material Material => SnowMaterial;

        protected override Texture2D PollutedTexture => PollutedSnowTex.Texture;

        protected override Type VanillaLayer => typeof(SectionLayer_Snow);

        protected override float DepthAt(Map map, IntVec3 c) => map.snowGrid.GetDepth(c);

        protected override List<List<int>> VertexWeights => SectionLayer_Snow.vertexWeights;
    }

    /// <summary>
    /// Odyssey's windswept sand on the cells the mountain cap draws on: the same shape as
    /// <see cref="SectionLayer_ABCapSnow"/>, with vanilla's sand fan and a clone of its sand
    /// material. Vanilla's own sand is cleared on these cells
    /// (<see cref="Patch_SectionLayer_Sand_ABCap"/>).
    /// </summary>
    [StaticConstructorOnStartup]
    public class SectionLayer_ABCapSand : SectionLayer_ABCapCover
    {
        private static readonly CachedTexture PollutedSandTex = new CachedTexture("Other/WindsweptSandPolluted");

        private static Material sandClone;

        public SectionLayer_ABCapSand(Section section) : base(section, MapMeshFlagDefOf.Sand)
        {
        }

        public override bool Visible => ModsConfig.OdysseyActive && DebugViewSettings.drawSand && base.Visible;

        internal static Material SandMaterial => QueuedClone(MatBases.Sand, ref sandClone);

        protected override Material Material => SandMaterial;

        protected override Texture2D PollutedTexture => PollutedSandTex.Texture;

        protected override Type VanillaLayer => typeof(SectionLayer_Sand);

        protected override float DepthAt(Map map, IntVec3 c) => ModsConfig.OdysseyActive ? c.GetSandDepth(map) : 0f;

        protected override List<List<int>> VertexWeights => SectionLayer_Sand.vertexWeights;

        /// <summary>Only Odyssey has windswept sand.</summary>
        protected override bool CoverExists => ModsConfig.OdysseyActive;
    }

    /// <summary>A snow-like cover (snow, sand) drawn over the cap. See
    /// <see cref="SectionLayer_ABCapSnow"/>.</summary>
    public abstract class SectionLayer_ABCapCover : SectionLayer
    {
        /// <summary>Above the cap's fade fans (+0.05 over the Floor altitude).</summary>
        private const float AltBias = 0.06f;

        private readonly float[] adjValues = new float[9];

        private readonly Color32[] fanColors = new Color32[9];

        [ThreadStatic]
        private static bool[] capCells;

        /// <summary>The cells drawn on at the last full pass; null until a pass finds one.</summary>
        private bool[] lastCapCells;

        protected SectionLayer_ABCapCover(Section section, MapMeshFlagDef cover) : base(section)
        {
            // The cover's own flag for depth; terrain, buildings and fog for which cells the
            // cap draws on; AB_DepthShade for terrain changing in the next section, which can
            // make a cell here a rim or bring a rim's rock fade onto it.
            relevantChangeTypes = (ulong)cover | (ulong)MapMeshFlagDefOf.Terrain
                | (ulong)MapMeshFlagDefOf.Buildings | (ulong)MapMeshFlagDefOf.FogOfWar
                | (ulong)ABDefOf.AB_DepthShade;
        }

        public override bool Visible => ABGuard.On(ABGuard.Rendering);

        /// <summary>Over the cap's fades (up to its low queue + 43), under the cutout family.</summary>
        internal static int CoverQueue => SectionLayer_ABMountainCap.LowQueue + 44;

        protected abstract Material Material { get; }

        protected abstract Texture2D PollutedTexture { get; }

        protected abstract Type VanillaLayer { get; }

        protected abstract float DepthAt(Map map, IntVec3 c);

        protected abstract List<List<int>> VertexWeights { get; }

        /// <summary>False when this cover cannot exist in the game at all.</summary>
        protected virtual bool CoverExists => true;

        protected static Material QueuedClone(Material source, ref Material clone)
        {
            if (source == null)
            {
                return null;
            }
            if (clone == null)
            {
                clone = new Material(source);
            }
            clone.renderQueue = CoverQueue;
            return clone;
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
                if (!CoverExists || bands == null || !bands.Banded
                    || !SectionLayer_ABMountainCap.SectionHasUpperFloor(map, bands, section.CellRect))
                {
                    return;
                }
                CellRect rect = section.CellRect;
                // No cover on the section or the cells beside it: every fan would be empty, and
                // vanilla's layer has nothing to clear (it disables its mesh). Its clear runs
                // again when cover arrives, as both layers regenerate on the cover's flag.
                if (!AnyCover(map, rect))
                {
                    return;
                }
                bool[] cells = capCells ?? (capCells = new bool[17 * 17]);
                bool capChanged = false;
                int i = 0;
                foreach (IntVec3 cell in rect)
                {
                    bool draws = SectionLayer_ABMountainCap.CapCovers(map, bands, cell);
                    if (draws && lastCapCells == null)
                    {
                        lastCapCells = new bool[17 * 17];
                    }
                    if (lastCapCells != null)
                    {
                        capChanged |= draws != lastCapCells[i];
                        lastCapCells[i] = draws;
                    }
                    cells[i] = draws;
                    i++;
                }
                if (capChanged)
                {
                    // Vanilla's layer only regenerates on its own changes; clear it again on
                    // the cells that just joined or left the cap.
                    section.GetLayer(VanillaLayer)?.Regenerate();
                }

                Material mat = Material;
                if (mat == null)
                {
                    return;
                }
                LayerSubMesh sub = GetSubMesh(mat);
                if (ModsConfig.BiotechActive)
                {
                    sub.material.SetTexture(ShaderPropertyIDs.PollutedTex, PollutedTexture);
                }
                float y = AltitudeLayer.Floor.AltitudeFor() + AltBias;
                i = 0;
                foreach (IntVec3 cell in rect)
                {
                    if (cells[i++])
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
                ABGuard.Disable(ABGuard.Rendering, e, GetType().Name);
            }
        }

        /// <summary>True when any cell of <paramref name="rect"/>, or beside it, has this cover.</summary>
        private bool AnyCover(Map map, CellRect rect)
        {
            foreach (IntVec3 c in rect.ExpandedBy(1).ClipInsideMap(map))
            {
                if (DepthAt(map, c) > 0f)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>Vanilla's snow or sand fan for one cell: the same vertex order and
        /// triangles as SectionLayerGeometryMaker_Solid, the same depth and pollution averages.
        /// Skipped when no vertex has any cover.</summary>
        private void AddCellFan(Map map, LayerSubMesh sub, IntVec3 c, float y)
        {
            float own = DepthAt(map, c);
            for (int k = 0; k < 9; k++)
            {
                IntVec3 n = c + GenAdj.AdjacentCellsAndInsideForUV[k];
                adjValues[k] = n.InBounds(map) ? DepthAt(map, n) : own;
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
            for (int v = 0; v < 9; v++)
            {
                colors[v] = new Color32(Convert.ToByte(Average(v) * 255f), byte.MaxValue, byte.MaxValue, colors[v].a);
            }
            ABNineFan.AddFan(sub, c.x, c.z, y, colors);
        }

        private float Average(int vertex)
        {
            var weights = VertexWeights[vertex];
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
        private static void Postfix(SectionLayer_Snow __instance)
        {
            CapCoverClear.Clear(__instance, MatBases.Snow, "vanilla snow under the cap");
        }
    }

    /// <summary>Clears vanilla's sand on the cells <see cref="SectionLayer_ABCapSand"/>
    /// draws, as <see cref="Patch_SectionLayer_Snow_ABCap"/> does for snow.</summary>
    [HarmonyPatch(typeof(SectionLayer_Sand), nameof(SectionLayer_Sand.Regenerate))]
    public static class Patch_SectionLayer_Sand_ABCap
    {
        private static void Postfix(SectionLayer_Sand __instance)
        {
            CapCoverClear.Clear(__instance, MatBases.Sand, "vanilla sand under the cap");
        }
    }

    internal static class CapCoverClear
    {
        private static readonly AccessTools.FieldRef<SectionLayer, Section> SectionOf =
            AccessTools.FieldRefAccess<SectionLayer, Section>("section");

        internal static void Clear(SectionLayer layer, Material material, string what)
        {
            try
            {
                if (!ABGuard.On(ABGuard.Rendering))
                {
                    return;
                }
                Section section = SectionOf(layer);
                Map map = section?.map;
                ABBandMap bands = map != null ? ABBands.CompOf(map) : null;
                if (bands == null || !bands.Banded || !SectionLayer_ABMountainCap.SectionHasUpperFloor(map, bands, section.CellRect))
                {
                    return;
                }
                LayerSubMesh sub = null;
                foreach (LayerSubMesh s in layer.subMeshes)
                {
                    if (s.material == material)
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
                        if (index + 9 <= sub.colors.Count && SectionLayer_ABMountainCap.CapCovers(map, bands, new IntVec3(x, 0, z)))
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
                ABGuard.Disable(ABGuard.Rendering, e, what);
            }
        }
    }
}

using System;
using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    public class SectionLayer_ABBelowSnow : ABBelowPrecipitationLayer
    {
        private static readonly CachedTexture pollutedSnow = new CachedTexture("Other/SnowPolluted");

        public SectionLayer_ABBelowSnow(Section section)
            : base(section, MapMeshFlagDefOf.Snow)
        {
        }

        public override bool Visible => DebugViewSettings.drawSnow && base.Visible;
        protected override Material Material => SectionLayer_ABCapSnow.SnowMaterial;
        protected override Texture2D PollutedTexture => pollutedSnow.Texture;
        protected override float DepthAt(IntVec3 cell) => Map.snowGrid.GetDepth(cell);
        protected override List<List<int>> VertexWeights => SectionLayer_Snow.vertexWeights;
    }

    public class SectionLayer_ABBelowSand : ABBelowPrecipitationLayer
    {
        private static readonly CachedTexture pollutedSand = new CachedTexture("Other/WindsweptSandPolluted");

        public SectionLayer_ABBelowSand(Section section)
            : base(section, MapMeshFlagDefOf.Sand)
        {
        }

        public override bool Visible => ModsConfig.OdysseyActive && DebugViewSettings.drawSand && base.Visible;
        protected override Material Material => SectionLayer_ABCapSand.SandMaterial;
        protected override Texture2D PollutedTexture => pollutedSand.Texture;
        protected override float DepthAt(IntVec3 cell) => cell.GetSandDepth(Map);
        protected override List<List<int>> VertexWeights => SectionLayer_Sand.vertexWeights;
    }

    /// <summary>Mirrors the snow and sand fans on visible terrain from lower bands. Drawn
    /// with the cap's snow and sand materials (queued over the cap) at an altitude over the
    /// lower floor's mass silhouette, so the silhouette does not cover its snow.</summary>
    public abstract class ABBelowPrecipitationLayer : ABProjectedSectionLayer
    {
        /// <summary>Above the lower floor's terrain and mass silhouette, which SectionLayer_ABBelowV2
        /// prints from TerrainScatter up to +0.07 (silhouette at +0.02, its fades +0.05 over that).
        /// Lower-floor things print layers higher, so they still draw over the snow.</summary>
        private const float AltBias = 0.08f;

        private readonly float[] adjDepth = new float[9];
        private readonly float[] adjPolluted = new float[9];
        private readonly Color32[] vertexColors = new Color32[9];

        protected ABBelowPrecipitationLayer(Section section, MapMeshFlagDef flag)
            : base(section)
        {
            relevantChangeTypes = (ulong)flag | (ulong)MapMeshFlagDefOf.Terrain
                | (ulong)MapMeshFlagDefOf.FogOfWar | (ulong)ABDefOf.AB_BelowThings | (ulong)ABDefOf.AB_BelowCover;
        }

        public override bool Visible => ABGuard.On(ABGuard.Rendering) && !ABStacked.On;

        protected abstract Material Material { get; }
        protected abstract Texture2D PollutedTexture { get; }
        protected abstract float DepthAt(IntVec3 cell);
        protected abstract List<List<int>> VertexWeights { get; }

        protected override void RegenerateGeometry()
        {
            Map map = section.map;
            ABBandMap bands = ABBands.CompOf(map);
            if (bands == null || !bands.Banded || !Visible)
            {
                return;
            }

            try
            {
                CellRect rect = section.CellRect;
                BuildVisibilityCache(map, bands, rect);
                float altitude = AltitudeLayer.TerrainScatter.AltitudeFor() + AltBias;
                List<List<int>> weights = VertexWeights;
                Material material = Material;
                bool biotech = ModsConfig.BiotechActive;
                if (biotech)
                {
                    material.SetTexture(ShaderPropertyIDs.PollutedTex, PollutedTexture);
                }

                foreach (IntVec3 view in rect)
                {
                    if (!VisibleAt(view, out int drop))
                    {
                        continue;
                    }

                    IntVec3 offset = new IntVec3(0, 0, drop);
                    IntVec3 source = view - offset;
                    float centre = DepthAt(source);
                    for (int k = 0; k < 9; k++)
                    {
                        IntVec3 neighbour = view + GenAdj.AdjacentCellsAndInsideForUV[k];
                        IntVec3 sample = neighbour - offset;
                        // Preserve vanilla's map-edge coverage at the playable seam.
                        if (!neighbour.InBounds(map) || bands.InGutter(neighbour)
                            || !sample.InBounds(map) || bands.InGutter(sample))
                        {
                            adjDepth[k] = centre;
                            adjPolluted[k] = 0f;
                        }
                        else if (!VisibleAt(neighbour, out _))
                        {
                            adjDepth[k] = 0f;
                            adjPolluted[k] = 0f;
                        }
                        else
                        {
                            // Keep every smoothing sample on the centre cell's source band.
                            adjDepth[k] = DepthAt(sample);
                            adjPolluted[k] = biotech && map.pollutionGrid.IsPolluted(sample) ? 1f : 0f;
                        }
                    }

                    bool any = false;
                    for (int v = 0; v < 9; v++)
                    {
                        List<int> samples = weights[v];
                        float depth = 0f;
                        float polluted = 0f;
                        foreach (int sampleIndex in samples)
                        {
                            depth += adjDepth[sampleIndex];
                            polluted += adjPolluted[sampleIndex];
                        }
                        depth /= samples.Count;
                        polluted /= samples.Count;
                        byte opacity = Convert.ToByte(Mathf.Clamp01(depth) * 255f);
                        any |= opacity != 0;
                        vertexColors[v] = new Color32(
                            Convert.ToByte(Mathf.Clamp01(polluted) * 255f),
                            byte.MaxValue, byte.MaxValue, opacity);
                    }
                    if (any)
                    {
                        ABNineFan.AddFan(ProjectedSubMesh(material, drop), source.x, source.z,
                            altitude, vertexColors);
                    }
                }
            }
            catch (Exception e)
            {
                ClearProjectedMeshes();
                Log.ErrorOnce(ABLog.Tag + " V2: " + GetType().Name + " threw: " + e,
                    Gen.HashCombineInt(733391104, GetType().GetHashCode()));
            }
        }

        // Cache the destination section and a one-cell apron so weather fades
        // read visibility on both sides of each section boundary.
        private bool[] visCache;

        private int[] dropCache;

        private int cacheMinX;

        private int cacheMinZ;

        private int cacheWidth;

        private int cacheHeight;

        private void BuildVisibilityCache(Map map, ABBandMap bands, CellRect rect)
        {
            cacheMinX = rect.minX - 1;
            cacheMinZ = rect.minZ - 1;
            cacheWidth = rect.Width + 2;
            cacheHeight = rect.Height + 2;
            int need = cacheWidth * cacheHeight;
            if (visCache == null || visCache.Length < need)
            {
                visCache = new bool[need];
                dropCache = new int[need];
            }
            for (int x = 0; x < cacheWidth; x++)
            {
                for (int z = 0; z < cacheHeight; z++)
                {
                    IntVec3 p = new IntVec3(cacheMinX + x, 0, cacheMinZ + z);
                    int i = (x * cacheHeight) + z;
                    // The shared gate handles off-map cells itself, so the apron needs no
                    // bounds test of its own.
                    visCache[i] = ABBands.TryResolveVisibleFrom(map, bands, p,
                        requireUnfogged: true, out IntVec3 _, out int d);
                    dropCache[i] = d;
                }
            }
        }

        private bool VisibleAt(IntVec3 c, out int drop)
        {
            drop = 0;
            int x = c.x - cacheMinX;
            int z = c.z - cacheMinZ;
            if (x < 0 || z < 0 || x >= cacheWidth || z >= cacheHeight)
            {
                return false;
            }
            int i = (x * cacheHeight) + z;
            drop = dropCache[i];
            return visCache[i];
        }

    }
}

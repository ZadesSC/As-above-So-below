using System;
using RimWorld;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// Stacked rendering's drop shadow: the floor's solid cells darken the open-air cells
    /// beside them, so the lower floor seen through an opening reads as lying under the
    /// edge. Ported from the drop-shadow part of the depth shade layer on edges-stack (#123);
    /// dimming is done by the image tint instead.
    ///
    /// One 9-vertex fan per open-air cell within <see cref="Reach"/> of a solid cell of the
    /// same floor, drawn as alpha-blended black (AB_StackedShade): it counts as this floor's
    /// coverage, so the floors layered behind it come out darker. Wall tops and gutter rows
    /// get nothing. Built from this floor's own terrain only.
    /// </summary>
    public class SectionLayer_ABStackedShade : SectionLayer
    {
        /// <summary>How far the shadow reaches into the open area, in cells.</summary>
        internal const float Reach = 2.5f;

        /// <summary>Darkening at the foot of the solid (0 = none, 1 = black).</summary>
        internal const float ShadowStrength = 0.3f;

        /// <summary>Cells around the section read for casters.</summary>
        internal const int Apron = 3;

        private const int Side = Section.Size + 2 * Apron;

        [ThreadStatic]
        private static bool[] casters;

        [ThreadStatic]
        private static Color32[] fan;

        private static readonly Vector2[] FanPoints =
        {
            new Vector2(0f, 0f), new Vector2(0f, 0.5f), new Vector2(0f, 1f), new Vector2(0.5f, 1f),
            new Vector2(1f, 1f), new Vector2(1f, 0.5f), new Vector2(1f, 0f), new Vector2(0.5f, 0f),
            new Vector2(0.5f, 0.5f),
        };

        public SectionLayer_ABStackedShade(Section section) : base(section)
        {
            relevantChangeTypes = (ulong)MapMeshFlagDefOf.Terrain | (ulong)ABDefOf.AB_StackedShade;
        }

        public override bool Visible => ABStacked.On && ABStacked.DropShadow && DebugViewSettings.drawShadows;

        /// <summary>Over the floor below's image and this floor's terrain, under its things.</summary>
        internal static float Altitude => AltitudeLayer.Floor.AltitudeFor();

        internal static float ShadowAt(float distance)
        {
            if (distance >= Reach)
            {
                return 1f;
            }
            float t = 1f - distance / Reach;
            return 1f - ShadowStrength * t * t;
        }

        private static bool Casts(Map map, ABBandMap bands, TerrainGrid grid, IntVec3 c, int band)
        {
            return c.InBounds(map) && !bands.InGutter(c) && bands.BandOf(c) == band
                && !ABBands.ShowsBelow(grid.TerrainAt(c));
        }

        public override void Regenerate()
        {
            ClearSubMeshes(MeshParts.All);
            if (!ABStacked.On)
            {
                return;
            }
            try
            {
                Map map = section.map;
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded)
                {
                    return;
                }
                CellRect rect = section.CellRect;
                TerrainGrid grid = map.terrainGrid;
                bool[] cast = casters ?? (casters = new bool[Side * Side]);
                Color32[] colors = fan ?? (fan = new Color32[9]);
                int originX = rect.minX - Apron, originZ = rect.minZ - Apron;
                LayerSubMesh sub = null;
                float y = Altitude;
                foreach (IntVec3 cell in rect)
                {
                    int band = bands.BandOf(cell);
                    if (band <= 0 || bands.InGutter(cell) || grid.TerrainAt(cell) != ABDefOf.AB_OpenAir)
                    {
                        continue;
                    }
                    // Casters around this cell, same band only.
                    bool any = false;
                    for (int dx = -Apron; dx <= Apron; dx++)
                    {
                        for (int dz = -Apron; dz <= Apron; dz++)
                        {
                            IntVec3 c = new IntVec3(cell.x + dx, 0, cell.z + dz);
                            bool s = Casts(map, bands, grid, c, band);
                            cast[(c.x - originX) * Side + (c.z - originZ)] = s;
                            any |= s;
                        }
                    }
                    if (!any)
                    {
                        continue;
                    }
                    bool dark = false;
                    for (int v = 0; v < 9; v++)
                    {
                        float px = cell.x + FanPoints[v].x, pz = cell.z + FanPoints[v].y;
                        float best = Reach;
                        for (int x = cell.x - Apron; x <= cell.x + Apron; x++)
                        {
                            for (int z = cell.z - Apron; z <= cell.z + Apron; z++)
                            {
                                if (!cast[(x - originX) * Side + (z - originZ)])
                                {
                                    continue;
                                }
                                float ddx = Mathf.Max(0f, Mathf.Max(x - px, px - (x + 1)));
                                float ddz = Mathf.Max(0f, Mathf.Max(z - pz, pz - (z + 1)));
                                float d = Mathf.Sqrt(ddx * ddx + ddz * ddz);
                                if (d < best)
                                {
                                    best = d;
                                }
                            }
                        }
                        byte b = (byte)Mathf.RoundToInt(255f * ShadowAt(best));
                        dark |= b < 255;
                        colors[v] = new Color32(0, 0, 0, (byte)(255 - b));
                    }
                    if (dark)
                    {
                        sub = sub ?? GetSubMesh(ABStacked.ShadeMat);
                        ABNineFan.AddFan(sub, cell.x, cell.z, y, colors);
                    }
                }
                if (sub != null && sub.verts.Count > 0)
                {
                    FinalizeMesh(MeshParts.All);
                }
            }
            catch (Exception e)
            {
                ABGuard.Disable(ABGuard.Rendering, e, "stacked drop shadow layer");
            }
        }

        /// <summary>Dirties this layer in the sections other than <paramref name="c"/>'s own
        /// that lie within <see cref="Apron"/> cells of it.</summary>
        internal static void DirtyAround(Map map, IntVec3 c)
        {
            MapDrawer drawer = map?.mapDrawer;
            if (drawer == null || !ABBands.Banded(map))
            {
                return;
            }
            int sx = c.x / Section.Size, sz = c.z / Section.Size;
            ulong flag = (ulong)ABDefOf.AB_StackedShade;
            for (int dx = -1; dx <= 1; dx++)
            {
                for (int dz = -1; dz <= 1; dz++)
                {
                    if (dx == 0 && dz == 0)
                    {
                        continue;
                    }
                    IntVec3 n = new IntVec3(c.x + dx * Apron, 0, c.z + dz * Apron);
                    if (!n.InBounds(map) || (n.x / Section.Size == sx && n.z / Section.Size == sz))
                    {
                        continue;
                    }
                    drawer.MapMeshDirty(n, flag, regenAdjacentCells: false, regenAdjacentSections: false);
                }
            }
        }
    }
}

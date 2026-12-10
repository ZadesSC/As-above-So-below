using System;
using RimWorld;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// Stacked rendering's coverage for solid cells. Floors are layered by the alpha their
    /// draws leave, and terrain drawn with blending off writes whatever alpha its texture and
    /// colour give, which can be under 1. This layer sets the alpha to 1 over every cell that
    /// does not show the floor below, and leaves the colour alone (AB_StackedSolid). Gutter
    /// cells and cells whose terrain shows the floor below (ABBands.ShowsBelow) get nothing,
    /// so what overhangs them keeps its own coverage. Nor do the cells the mountain cap clears
    /// under its atlas edge tiles (SectionLayer_ABMountainCap.IsAtlasRimCell): their tiles'
    /// corners show the floor below.
    ///
    /// One quad per run of solid cells in a row. Built from this floor only.
    /// </summary>
    public class SectionLayer_ABStackedSolid : SectionLayer
    {
        public SectionLayer_ABStackedSolid(Section section) : base(section)
        {
            // IsAtlasRimCell reads only the cell and cells next to it, and vanilla dirties a
            // changed cell's neighbouring sections for these flags.
            relevantChangeTypes = (ulong)MapMeshFlagDefOf.Terrain | (ulong)MapMeshFlagDefOf.Buildings
                | (ulong)MapMeshFlagDefOf.FogOfWar;
        }

        public override bool Visible => ABStacked.On;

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
                LayerSubMesh sub = null;
                float y = AltitudeLayer.Floor.AltitudeFor();
                for (int z = rect.minZ; z <= rect.maxZ; z++)
                {
                    int start = -1;
                    for (int x = rect.minX; x <= rect.maxX + 1; x++)
                    {
                        bool solid = false;
                        if (x <= rect.maxX)
                        {
                            IntVec3 c = new IntVec3(x, 0, z);
                            solid = ABBands.IsSolid(bands, grid, c)
                                && !SectionLayer_ABMountainCap.IsAtlasRimCell(map, bands, c);
                        }
                        if (solid)
                        {
                            if (start < 0)
                            {
                                start = x;
                            }
                            continue;
                        }
                        if (start < 0)
                        {
                            continue;
                        }
                        sub = sub ?? GetSubMesh(ABStacked.SolidMat);
                        int v = sub.verts.Count;
                        sub.verts.Add(new Vector3(start, y, z));
                        sub.verts.Add(new Vector3(start, y, z + 1));
                        sub.verts.Add(new Vector3(x, y, z + 1));
                        sub.verts.Add(new Vector3(x, y, z));
                        sub.tris.Add(v); sub.tris.Add(v + 1); sub.tris.Add(v + 2);
                        sub.tris.Add(v); sub.tris.Add(v + 2); sub.tris.Add(v + 3);
                        start = -1;
                    }
                }
                if (sub != null && sub.verts.Count > 0)
                {
                    FinalizeMesh(MeshParts.Verts | MeshParts.Tris);
                }
            }
            catch (Exception e)
            {
                ABGuard.Disable(ABGuard.Rendering, e, "stacked solid coverage layer");
            }
        }
    }
}

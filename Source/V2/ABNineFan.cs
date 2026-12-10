using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// Vanilla's 9-vertex cell: four corners, four edge midpoints and a centre, eight
    /// triangles, per-vertex colour carrying how far a border reaches into the cell.
    /// <see cref="AddFan"/> is fog of war's triangulation (SectionLayerGeometryMaker_Solid),
    /// used by the stacked drop shadow; <see cref="AddPie"/> is SectionLayer_Terrain's edge
    /// fade, where every triangle meets the centre, used by the rim's rock fade.
    ///
    /// Vertex index space is vanilla FogOfWar's: 0=SW corner, 1=W mid, 2=NW, 3=N mid,
    /// 4=NE, 5=E mid, 6=SE, 7=S mid, 8=centre. <see cref="Cover"/> is vanilla's coverage
    /// rule: a matching cardinal neighbour claims its edge's three perimeter points, a
    /// matching diagonal neighbour only its corner.
    ///
    /// No uvs: terrain materials sample world position.
    /// </summary>
    internal static class ABNineFan
    {
        /// <summary>Coverage from the eight neighbours, vanilla FogOfWar rules.</summary>
        internal static void Cover(bool[] covered, bool north, bool south, bool east,
            bool west, bool southWest, bool northWest, bool northEast, bool southEast)
        {
            for (int i = 0; i < 9; i++)
            {
                covered[i] = false;
            }
            if (north)
            {
                covered[2] = true;
                covered[3] = true;
                covered[4] = true;
            }
            if (south)
            {
                covered[6] = true;
                covered[7] = true;
                covered[0] = true;
            }
            if (east)
            {
                covered[4] = true;
                covered[5] = true;
                covered[6] = true;
            }
            if (west)
            {
                covered[0] = true;
                covered[1] = true;
                covered[2] = true;
            }
            if (southWest)
            {
                covered[0] = true;
            }
            if (northWest)
            {
                covered[2] = true;
            }
            if (northEast)
            {
                covered[4] = true;
            }
            if (southEast)
            {
                covered[6] = true;
            }
        }

        /// <summary>One cell's terrain edge fade at (x..x+1, z..z+1), as SectionLayer_Terrain
        /// draws it: 9 verts, 8 tris that all meet the center. Covered perimeter verts get
        /// coveredColor; the rest, and the center, get clearColor.</summary>
        internal static void AddPie(LayerSubMesh sub, int x, int z, float y, bool[] covered,
            Color32 coveredColor, Color32 clearColor)
        {
            int n = sub.verts.Count;
            // Vanilla's order: S mid, SW, W mid, NW, N mid, NE, E mid, SE, center.
            sub.verts.Add(new Vector3(x + 0.5f, y, z));
            sub.verts.Add(new Vector3(x, y, z));
            sub.verts.Add(new Vector3(x, y, z + 0.5f));
            sub.verts.Add(new Vector3(x, y, z + 1));
            sub.verts.Add(new Vector3(x + 0.5f, y, z + 1));
            sub.verts.Add(new Vector3(x + 1, y, z + 1));
            sub.verts.Add(new Vector3(x + 1, y, z + 0.5f));
            sub.verts.Add(new Vector3(x + 1, y, z));
            sub.verts.Add(new Vector3(x + 0.5f, y, z + 0.5f));
            for (int j = 0; j < 8; j++)
            {
                // Vanilla vert j is this class's index (j + 7) % 8.
                sub.colors.Add(covered[(j + 7) % 8] ? coveredColor : clearColor);
            }
            sub.colors.Add(clearColor);
            for (int m = 0; m < 8; m++)
            {
                sub.tris.Add(n + m);
                sub.tris.Add(n + (m + 1) % 8);
                sub.tris.Add(n + 8);
            }
        }

        /// <summary>One cell's fan at (x..x+1, z..z+1), per-vertex colours in the index space
        /// documented on the class, so a caller can carry a gradient across it.</summary>
        internal static void AddFan(LayerSubMesh sub, int x, int z, float y, Color32[] colors)
        {
            int n = sub.verts.Count;
            sub.verts.Add(new Vector3(x, y, z));
            sub.verts.Add(new Vector3(x, y, z + 0.5f));
            sub.verts.Add(new Vector3(x, y, z + 1));
            sub.verts.Add(new Vector3(x + 0.5f, y, z + 1));
            sub.verts.Add(new Vector3(x + 1, y, z + 1));
            sub.verts.Add(new Vector3(x + 1, y, z + 0.5f));
            sub.verts.Add(new Vector3(x + 1, y, z));
            sub.verts.Add(new Vector3(x + 0.5f, y, z));
            sub.verts.Add(new Vector3(x + 0.5f, y, z + 0.5f));
            for (int i = 0; i < 9; i++)
            {
                sub.colors.Add(colors[i]);
            }
            sub.tris.Add(n + 7);
            sub.tris.Add(n);
            sub.tris.Add(n + 1);
            sub.tris.Add(n + 1);
            sub.tris.Add(n + 2);
            sub.tris.Add(n + 3);
            sub.tris.Add(n + 3);
            sub.tris.Add(n + 4);
            sub.tris.Add(n + 5);
            sub.tris.Add(n + 5);
            sub.tris.Add(n + 6);
            sub.tris.Add(n + 7);
            sub.tris.Add(n + 7);
            sub.tris.Add(n + 1);
            sub.tris.Add(n + 8);
            sub.tris.Add(n + 1);
            sub.tris.Add(n + 3);
            sub.tris.Add(n + 8);
            sub.tris.Add(n + 3);
            sub.tris.Add(n + 5);
            sub.tris.Add(n + 8);
            sub.tris.Add(n + 5);
            sub.tris.Add(n + 7);
            sub.tris.Add(n + 8);
        }
    }
}

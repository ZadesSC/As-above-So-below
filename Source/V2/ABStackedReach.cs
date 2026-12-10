using System;
using System.Diagnostics;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>Which lower floors a view reaches, and the cell rectangle it reaches on each.
    /// One bit per cell says whether the cell shows the floor below; the rows under the view
    /// are ANDed down the floors, widened by one cell per floor for edge fades and art that
    /// overhangs a cell. Atlas rim cells on the view's edge are added to the viewed floor's
    /// bits (<see cref="SeedRimEdges"/>). The bits follow terrain changes one cell at a time
    /// (<see cref="CellChanged"/>); they are rebuilt whole only for a new map, a new band
    /// layout or a gravship landing.</summary>
    public static class ABStackedReach
    {
        private static Map map;
        private static int builtBands = -1, builtSlot = -1;
        private static ulong[][] open;
        private static int words, rows, sizeX;
        private static ulong[] cur, wide;

        /// <summary>The reached rectangle per band, in that band's map cells.
        /// <see cref="CellRect.Empty"/> when the band isn't reached.</summary>
        public static readonly CellRect[] Rect = new CellRect[32];

        public static long LastTicks, RebuildTicks, TotalTicks;
        public static int Rebuilds, Calls, CellUpdates, RimSeeds;

        /// <summary>Drops the masks; the next <see cref="Compute"/> rebuilds them.</summary>
        public static void Forget(Map m)
        {
            if (m == null || m == map)
            {
                map = null;
            }
        }

        /// <summary>One cell's terrain changed: sets its bit from the terrain now there.</summary>
        public static void CellChanged(Map m, IntVec3 c)
        {
            if (m == null || m != map || open == null)
            {
                return;
            }
            ABBandMap bands = ABBands.CompOf(m);
            if (bands == null || bands.bandCount != builtBands || bands.Slot != builtSlot || !c.InBounds(m))
            {
                map = null;
                return;
            }
            int b = bands.BandOf(c);
            if (b < 0 || b >= open.Length || c.x >= sizeX)
            {
                return;
            }
            int row = c.z - bands.RectOfBand(b).minZ;
            if (row < 0 || row >= rows || bands.InGutter(c))
            {
                return;
            }
            ulong bit = 1UL << (c.x & 63);
            int i = row * words + (c.x >> 6);
            if (ABBands.ShowsBelow(m.terrainGrid.TerrainAt(c)))
            {
                open[b][i] |= bit;
            }
            else
            {
                open[b][i] &= ~bit;
            }
            CellUpdates++;
        }

        private static void Rebuild(Map m, ABBandMap bands)
        {
            long start = Stopwatch.GetTimestamp();
            map = m;
            builtBands = bands.bandCount;
            builtSlot = bands.Slot;
            sizeX = m.Size.x;
            words = (sizeX + 63) / 64;
            rows = bands.RectOfBand(0).Height;
            int n = bands.bandCount;
            if (open == null || open.Length != n || open[0].Length != rows * words)
            {
                open = new ulong[n][];
                for (int b = 0; b < n; b++)
                {
                    open[b] = new ulong[rows * words];
                }
                cur = new ulong[rows * words];
                wide = new ulong[rows * words];
            }
            TerrainGrid grid = m.terrainGrid;
            for (int b = 0; b < n; b++)
            {
                ulong[] o = open[b];
                Array.Clear(o, 0, o.Length);
                CellRect r = bands.RectOfBand(b);
                for (int z = 0; z < rows && z < r.Height; z++)
                {
                    int cz = r.minZ + z;
                    for (int x = r.minX; x <= r.maxX; x++)
                    {
                        if (ABBands.ShowsBelow(grid.TerrainAt(new IntVec3(x, 0, cz))))
                        {
                            o[z * words + (x >> 6)] |= 1UL << (x & 63);
                        }
                    }
                }
            }
            Rebuilds++;
            RebuildTicks = Stopwatch.GetTimestamp() - start;
        }

        /// <summary>Fills <see cref="Rect"/> for the bands under <paramref name="viewBand"/> and
        /// returns the deepest band reached (<paramref name="viewBand"/> when none).</summary>
        public static int Compute(Map m, ABBandMap bands, int viewBand, CellRect view)
        {
            if (map != m || builtBands != bands.bandCount || builtSlot != bands.Slot || open == null)
            {
                Rebuild(m, bands);
            }
            long start = Stopwatch.GetTimestamp();
            CellRect top = bands.RectOfBand(viewBand);
            int x0 = Math.Max(view.minX, top.minX), x1 = Math.Min(view.maxX, top.maxX);
            int z0 = Math.Max(view.minZ, top.minZ) - top.minZ, z1 = Math.Min(view.maxZ, top.maxZ) - top.minZ;
            z1 = Math.Min(z1, rows - 1);
            int lowest = viewBand;
            for (int b = 0; b < viewBand && b < Rect.Length; b++)
            {
                Rect[b] = CellRect.Empty;
            }
            if (x0 <= x1 && z0 <= z1 && viewBand > 0)
            {
                int w0 = x0 >> 6, w1 = x1 >> 6;
                ulong first = ~0UL << (x0 & 63), last = (x1 & 63) == 63 ? ~0UL : (1UL << ((x1 & 63) + 1)) - 1;
                ulong[] o = open[viewBand];
                for (int z = z0; z <= z1; z++)
                {
                    for (int w = w0; w <= w1; w++)
                    {
                        ulong v = o[z * words + w];
                        if (w == w0) v &= first;
                        if (w == w1) v &= last;
                        cur[z * words + w] = v;
                    }
                }
                SeedRimEdges(m, bands, top.minZ, x0, x1, z0, z1);
                for (int b = viewBand - 1; b >= 0; b--)
                {
                    // Widen by one cell, inside the view.
                    int minX = int.MaxValue, maxX = -1, minZ = int.MaxValue, maxZ = -1;
                    for (int z = z0; z <= z1; z++)
                    {
                        for (int w = w0; w <= w1; w++)
                        {
                            ulong c = cur[z * words + w];
                            if (z > z0) c |= cur[(z - 1) * words + w];
                            if (z < z1) c |= cur[(z + 1) * words + w];
                            wide[z * words + w] = c;
                        }
                    }
                    for (int z = z0; z <= z1; z++)
                    {
                        for (int w = w0; w <= w1; w++)
                        {
                            ulong c = wide[z * words + w];
                            ulong v = c | (c << 1) | (c >> 1);
                            if (w > w0) v |= wide[z * words + w - 1] >> 63;
                            if (w < w1) v |= wide[z * words + w + 1] << 63;
                            if (w == w0) v &= first;
                            if (w == w1) v &= last;
                            cur[z * words + w] = v;
                            if (v != 0)
                            {
                                if (z < minZ) minZ = z;
                                maxZ = z;
                                int lo = (w << 6) + System.Numerics.BitOperations.TrailingZeroCount(v);
                                int hi = (w << 6) + 63 - System.Numerics.BitOperations.LeadingZeroCount(v);
                                if (lo < minX) minX = lo;
                                if (hi > maxX) maxX = hi;
                            }
                        }
                    }
                    if (maxX < 0)
                    {
                        break;
                    }
                    CellRect br = bands.RectOfBand(b);
                    Rect[b] = CellRect.FromLimits(minX, br.minZ + minZ, maxX, br.minZ + maxZ);
                    lowest = b;
                    // What this floor lets through to the next one down.
                    ulong[] ob = open[b];
                    for (int z = z0; z <= z1; z++)
                    {
                        for (int w = w0; w <= w1; w++)
                        {
                            cur[z * words + w] &= ob[z * words + w];
                        }
                    }
                }
            }
            LastTicks = Stopwatch.GetTimestamp() - start;
            TotalTicks += LastTicks;
            Calls++;
            return lowest;
        }

        /// <summary>
        /// Atlas rim cells clear their tiles' corners to the floor below
        /// (SectionLayer_ABMountainCap.IsAtlasRimCell), so the floor below must be drawn under
        /// them. A rim cell inside the view with its drop inside the view and the band is
        /// reached through that drop's bit. The others lie on the edge of the clipped view: their
        /// drop is a gutter row (a seam) or outside the view. Only those edge cells are tested.
        /// </summary>
        private static void SeedRimEdges(Map m, ABBandMap bands, int bandMinZ, int x0, int x1, int z0, int z1)
        {
            for (int x = x0; x <= x1; x++)
            {
                SeedRim(m, bands, bandMinZ, x, z0);
                if (z1 != z0)
                {
                    SeedRim(m, bands, bandMinZ, x, z1);
                }
            }
            for (int z = z0 + 1; z < z1; z++)
            {
                SeedRim(m, bands, bandMinZ, x0, z);
                if (x1 != x0)
                {
                    SeedRim(m, bands, bandMinZ, x1, z);
                }
            }
        }

        private static void SeedRim(Map m, ABBandMap bands, int bandMinZ, int x, int z)
        {
            if (SectionLayer_ABMountainCap.IsAtlasRimCell(m, bands, new IntVec3(x, 0, bandMinZ + z)))
            {
                cur[z * words + (x >> 6)] |= 1UL << (x & 63);
                RimSeeds++;
            }
        }

        /// <summary>The slow, obvious answer, for checking <see cref="Compute"/> in the probe:
        /// per band, whether any cell in the view is reached, with the same one-cell widening.</summary>
        public static int Slow(Map m, ABBandMap bands, int viewBand, CellRect view, CellRect[] rects)
        {
            CellRect top = bands.RectOfBand(viewBand);
            CellRect v = view;
            v.ClipInsideRect(top);
            int W = v.Width, H = v.Height;
            if (W <= 0 || H <= 0)
            {
                return viewBand;
            }
            bool[,] c = new bool[W, H];
            TerrainGrid grid = m.terrainGrid;
            for (int x = 0; x < W; x++)
                for (int z = 0; z < H; z++)
                    c[x, z] = ABBands.ShowsBelow(grid.TerrainAt(new IntVec3(v.minX + x, 0, v.minZ + z)));
            int lowest = viewBand;
            for (int b = viewBand - 1; b >= 0; b--)
            {
                bool[,] d = new bool[W, H];
                int minX = int.MaxValue, maxX = -1, minZ = int.MaxValue, maxZ = -1;
                for (int x = 0; x < W; x++)
                    for (int z = 0; z < H; z++)
                    {
                        bool any = false;
                        for (int dx = -1; dx <= 1 && !any; dx++)
                            for (int dz = -1; dz <= 1 && !any; dz++)
                            {
                                int xx = x + dx, zz = z + dz;
                                any = xx >= 0 && zz >= 0 && xx < W && zz < H && c[xx, zz];
                            }
                        d[x, z] = any;
                        if (any)
                        {
                            minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
                            minZ = Math.Min(minZ, z); maxZ = Math.Max(maxZ, z);
                        }
                    }
                if (maxX < 0)
                {
                    break;
                }
                int dzBand = (b - viewBand) * bands.Slot;
                rects[b] = CellRect.FromLimits(v.minX + minX, v.minZ + minZ + dzBand, v.minX + maxX, v.minZ + maxZ + dzBand);
                lowest = b;
                for (int x = 0; x < W; x++)
                    for (int z = 0; z < H; z++)
                        c[x, z] = d[x, z] && ABBands.ShowsBelow(grid.TerrainAt(new IntVec3(v.minX + x, 0, v.minZ + z + dzBand)));
            }
            return lowest;
        }
    }
}

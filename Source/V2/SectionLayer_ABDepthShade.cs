using System;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// Depth cues on the see-through cells of an upper floor (#111): the drop shadow that an
    /// upper-floor solid casts onto the level below, and the "lower floor dimming" setting.
    ///
    /// One 9-vertex fan per see-through cell within reach of a solid (a flat quad elsewhere,
    /// for dimming alone), drawn with vanilla's EdgeShadow material, which multiplies what is
    /// under it by the vertex colour. A vertex's colour is the product of the dimming for the
    /// levels the cell looks down and the drop shadow at that vertex, so the two never stack
    /// as two overlapping multiplies.
    ///
    /// The drop shadow falls off with distance from the nearest solid cell of the same floor,
    /// up to <see cref="Reach"/> cells. Every solid kind casts it: mass, the rooftops, laid
    /// floors, plateau ground and anything built on them. A wall top shows the top of the
    /// wall below at this floor's height, so it is not dimmed, and only mass and ground cast
    /// onto it (a built rooftop ends on its walls' tops at the same height). Gutter rows end
    /// the floor and show nothing below, so they get nothing.
    ///
    /// The fan sits just under the Building altitude: lower-floor prints are nudged half a
    /// layer down (<see cref="SectionLayer_ABBelowV2.BelowAltitudeNudge"/>), so lower trees,
    /// plants, items and buildings draw under it, while this floor's own trees, buildings and
    /// pawns at a rim draw over it.
    /// </summary>
    [StaticConstructorOnStartup]
    public class SectionLayer_ABDepthShade : SectionLayer
    {
        /// <summary>How far the drop shadow reaches into the see-through area, in cells.</summary>
        internal const float Reach = 2.5f;

        /// <summary>Darkening at the foot of the solid (0 = none, 1 = black).</summary>
        internal const float ShadowStrength = 0.3f;

        private const int Apron = 3;

        private const int Side = 17 + 2 * Apron;

        /// <summary>Regeneration scratch, shared by every section on a thread instead of held by
        /// each section's layer.</summary>
        private sealed class Scratch
        {
            public readonly bool[] casts = new bool[Side * Side];
            public readonly bool[] castsOnWallTop = new bool[Side * Side];
            public readonly Color32[] fanColors = new Color32[9];
            public readonly float[] vertexShade = new float[(2 * 17 + 1) * (2 * 17 + 1)];
            public readonly float[] vertexShadeWallTop = new float[(2 * 17 + 1) * (2 * 17 + 1)];
            public readonly int[] vertexBand = new int[(2 * 17 + 1) * (2 * 17 + 1)];
            public readonly int[] vertexBandWallTop = new int[(2 * 17 + 1) * (2 * 17 + 1)];
            public readonly int[] castSums = new int[(Side + 1) * (Side + 1)];
            public readonly int[] flatDim = new int[17 * 17];
        }

        [ThreadStatic]
        private static Scratch scratch;

        private static Scratch S => scratch ?? (scratch = new Scratch());

        private static bool[] casts => S.casts;

        private static bool[] castsOnWallTop => S.castsOnWallTop;

        private static Color32[] fanColors => S.fanColors;

        /// <summary>Drop shadow per fan vertex, on a half-cell grid over the section, so a
        /// vertex shared by neighbouring cells is computed once. NaN = not yet computed. The
        /// shade depends on the cell's band, kept beside it in <see cref="vertexBand"/>.</summary>
        private static float[] vertexShade => S.vertexShade;

        private static float[] vertexShadeWallTop => S.vertexShadeWallTop;

        private static int[] vertexBand => S.vertexBand;

        private static int[] vertexBandWallTop => S.vertexBandWallTop;

        /// <summary>Summed-area table of <see cref="casts"/>, to skip cells with no caster in reach.</summary>
        private static int[] castSums => S.castSums;

        /// <summary>Per section cell: the brightness of its flat dimming quad, or -1 for none.</summary>
        private static int[] flatDim => S.flatDim;

        /// <summary>Dev switch: off draws one flat dimming quad per cell instead of merged
        /// rectangles. The look is the same either way.</summary>
        internal static bool MergeFlatQuads = true;

        private static readonly Vector2[] FanPoints =
        {
            new Vector2(0f, 0f), new Vector2(0f, 0.5f), new Vector2(0f, 1f), new Vector2(0.5f, 1f),
            new Vector2(1f, 1f), new Vector2(1f, 0.5f), new Vector2(1f, 0f), new Vector2(0.5f, 0f),
            new Vector2(0.5f, 0.5f),
        };

        public SectionLayer_ABDepthShade(Section section) : base(section)
        {
            // Terrain for which cells are solid or see-through; AB_BelowStructure, the mirror
            // of a lower floor's terrain and building changes, for how many levels a cell
            // looks down (a floor laid under it changes that); AB_DepthShade for terrain or a
            // natural rock changing up to Reach cells away in a neighbouring section. Buildings
            // for natural rock, which decides whether a solid casts onto a wall top, and for the
            // rim shade, which follows the cap's cells (a mined rock wall adds one); FogOfWar
            // for the rim shade too (lifted fog adds one).
            relevantChangeTypes = (ulong)MapMeshFlagDefOf.Terrain | (ulong)ABDefOf.AB_BelowStructure
                | (ulong)ABDefOf.AB_DepthShade | (ulong)MapMeshFlagDefOf.Buildings
                | (ulong)MapMeshFlagDefOf.FogOfWar;
        }

        public override bool Visible => ABGuard.On(ABGuard.Rendering) && (!ABStacked.On || ABStacked.DropShadow);

        internal static float Altitude => AltitudeLayer.Building.AltitudeFor() - SectionLayer_ABBelowV2.BelowAltitudeNudge * 0.5f;

        /// <summary>Brightness left after dimming a view that looks down
        /// <paramref name="levels"/> floors.</summary>
        internal static float DimFor(int levels)
        {
            float per = Mathf.Clamp(ABMod.Settings?.belowDimPerLevel ?? 0f, 0f, ABSettings.MaxBelowDim);
            if (per <= 0f || levels <= 0)
            {
                return 1f;
            }
            float f = 1f;
            for (int i = 0; i < levels && i < 8; i++)
            {
                f *= 1f - per;
            }
            return f;
        }

        /// <summary>Drop shadow brightness at <paramref name="distance"/> cells from the
        /// nearest solid.</summary>
        internal static float ShadowAt(float distance)
        {
            if (distance >= Reach)
            {
                return 1f;
            }
            float t = 1f - distance / Reach;
            return 1f - ShadowStrength * t * t;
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
                if (bands == null || !bands.Banded)
                {
                    return;
                }
                CellRect rect = section.CellRect;
                if (!SectionLayer_ABMountainCap.SectionHasUpperFloor(map, bands, rect))
                {
                    return;
                }
                TerrainGrid grid = map.terrainGrid;
                int originX = rect.minX - Apron;
                int originZ = rect.minZ - Apron;
                int casters = 0;
                for (int dx = 0; dx < Side; dx++)
                {
                    for (int dz = 0; dz < Side; dz++)
                    {
                        IntVec3 c = new IntVec3(originX + dx, 0, originZ + dz);
                        int i = dx * Side + dz;
                        bool solid = c.InBounds(map) && bands.BandOf(c) > bands.surfaceBand
                            && SectionLayer_ABMountainCap.IsSolidCell(map, bands, c);
                        casts[i] = solid;
                        castsOnWallTop[i] = solid && SectionLayer_ABMountainCap.CastsOntoWallTop(map, grid, c);
                        castSums[(dx + 1) * (Side + 1) + dz + 1] = (solid ? 1 : 0)
                            + castSums[dx * (Side + 1) + dz + 1] + castSums[(dx + 1) * (Side + 1) + dz]
                            - castSums[dx * (Side + 1) + dz];
                        casters += solid ? 1 : 0;
                    }
                }
                // Nothing to shade and nothing to dim: no fans at all.
                if (casters == 0 && DimFor(1) >= 1f)
                {
                    return;
                }
                for (int i = 0; i < vertexShade.Length; i++)
                {
                    vertexShade[i] = float.NaN;
                    vertexShadeWallTop[i] = float.NaN;
                }

                LayerSubMesh sub = GetSubMesh(MatBases.EdgeShadow);
                LayerSubMesh rimSub = null;
                int[] flat = flatDim;
                bool anyFlat = false;
                for (int i = 0; i < flat.Length; i++)
                {
                    flat[i] = -1;
                }
                float y = Altitude;
                float rimY = AltitudeLayer.Floor.AltitudeFor() - RimDepthBias;
                int slot = bands.Slot;
                foreach (IntVec3 cell in rect)
                {
                    if (bands.BandOf(cell) <= bands.surfaceBand || bands.InGutter(cell))
                    {
                        continue;
                    }
                    TerrainDef top = grid.TerrainAt(cell);
                    if (!ABBands.ShowsBelow(top))
                    {
                        // A rim cell: shade what shows past its rock outline as the drop beside
                        // it is shaded there. Drawn before the cap's tile, so the tile's flat rock
                        // covers it and only the tile's transparent edge takes it.
                        if (TryRimShade(map, bands, cell, slot, out byte rb))
                        {
                            rimSub = rimSub ?? GetSubMesh(RimShadeMat);
                            AddFlatQuad(rimSub, cell, rimY, rb);
                        }
                        continue;
                    }
                    bool wallTop = top == ABDefOf.AB_WallTop;
                    float dim = 1f;
                    if (!wallTop)
                    {
                        if (ABStacked.On)
                        {
                            // The images nest, so each floor dims one level; a tint on the image does it.
                            dim = ABStacked.TintImage ? 1f : DimFor(1);
                        }
                        else
                        {
                            int levels = ABBands.TryResolveVisibleBelow(map, bands, cell, out IntVec3 _, out int drop) && slot > 0
                                ? Mathf.Max(1, drop / slot) : 1;
                            dim = DimFor(levels);
                        }
                    }
                    bool[] grid2 = wallTop ? castsOnWallTop : casts;
                    float[] shades = wallTop ? vertexShadeWallTop : vertexShade;
                    int[] shadeBands = wallTop ? vertexBandWallTop : vertexBand;
                    bool nearCaster = CastersAround(cell.x - originX, cell.z - originZ) > 0;
                    if (!nearCaster)
                    {
                        // Dimming only: a flat quad, merged with its neighbours below.
                        if (dim < 1f)
                        {
                            flat[(cell.z - rect.minZ) * 17 + cell.x - rect.minX] = Mathf.RoundToInt(255f * dim);
                            anyFlat = true;
                        }
                        continue;
                    }
                    int band = bands.BandOf(cell);
                    bool any = false;
                    for (int v = 0; v < 9; v++)
                    {
                        int hx = 2 * (cell.x - rect.minX) + (int)(FanPoints[v].x * 2f);
                        int hz = 2 * (cell.z - rect.minZ) + (int)(FanPoints[v].y * 2f);
                        int hi = hx * (2 * 17 + 1) + hz;
                        float shade = shades[hi];
                        if (float.IsNaN(shade) || shadeBands[hi] != band)
                        {
                            shade = ShadowAt(NearestCaster(map, bands, grid2, originX, originZ, cell, band,
                                cell.x + FanPoints[v].x, cell.z + FanPoints[v].y));
                            shades[hi] = shade;
                            shadeBands[hi] = band;
                        }
                        byte b = (byte)Mathf.RoundToInt(255f * dim * shade);
                        any |= b < 255;
                        fanColors[v] = new Color32(b, b, b, byte.MaxValue);
                    }
                    if (any)
                    {
                        ABNineFan.AddFan(sub, cell.x, cell.z, y, fanColors);
                    }
                }
                if (anyFlat)
                {
                    EmitFlatQuads(sub, rect, y, flat);
                }
                if (sub.verts.Count > 0 || rimSub != null)
                {
                    FinalizeMesh(MeshParts.All);
                }
            }
            catch (Exception e)
            {
                ABGuard.Disable(ABGuard.Rendering, e, "depth shade layer");
            }
        }

        /// <summary>The rim shade sits this far under the cap's tile (Floor altitude) and over
        /// the rock root fill (TerrainScatter).</summary>
        private const float RimDepthBias = 0.01f;

        private static Material rimShadeMat;

        /// <summary>EdgeShadow between the cap's field and its tile (lowQueue + 1), so it darkens
        /// only what shows past the rock outline.</summary>
        private static Material RimShadeMat
        {
            get
            {
                if (rimShadeMat == null)
                {
                    rimShadeMat = new Material(MatBases.EdgeShadow)
                    {
                        name = "AB_RimShade",
                        renderQueue = SectionLayer_ABMountainCap.LowQueue + 1,
                    };
                }
                return rimShadeMat;
            }
        }

        /// <summary>The shade at the foot of a rim cell (one with a see-through side, where the cap
        /// draws an atlas edge tile): the drop shadow at distance 0 times the dimming of that
        /// side's view. None for variant rock (Better Mountains), whose sprite is not a tile.</summary>
        private static bool TryRimShade(Map map, ABBandMap bands, IntVec3 cell, int slot, out byte b)
        {
            b = 255;
            if (!SectionLayer_ABMountainCap.CapDrawsOn(map, bands, cell))
            {
                return false;
            }
            foreach (IntVec3 d in GenAdj.CardinalDirections)
            {
                IntVec3 n = cell + d;
                if (!n.InBounds(map) || bands.InGutter(n) || !ABBands.ShowsBelow(map.terrainGrid.TerrainAt(n))
                    || map.terrainGrid.TerrainAt(n) == ABDefOf.AB_WallTop)
                {
                    continue;
                }
                // Checked last: it is the costliest test, and most cells have no drop beside them.
                if (!SectionLayer_ABMountainCap.HasAtlasRock(map, bands, cell))
                {
                    return false;
                }
                int levels = ABStacked.On ? (ABStacked.TintImage ? 0 : 1)
                    : ABBands.TryResolveVisibleBelow(map, bands, n, out IntVec3 _, out int drop) && slot > 0
                    ? Mathf.Max(1, drop / slot) : 1;
                b = (byte)Mathf.RoundToInt(255f * DimFor(levels) * ShadowAt(0f));
                return true;
            }
            return false;
        }

        /// <summary>The flat dimming quads in <paramref name="flat"/> (brightness per section
        /// cell, -1 for none), merged greedily into rectangles of one brightness: the same
        /// cells in the same colour, in far fewer vertices.</summary>
        private static void EmitFlatQuads(LayerSubMesh sub, CellRect rect, float y, int[] flat)
        {
            int w = rect.Width, h = rect.Height;
            for (int z = 0; z < h; z++)
            {
                for (int x = 0; x < w; x++)
                {
                    int b = flat[z * 17 + x];
                    if (b < 0)
                    {
                        continue;
                    }
                    int x1 = x + 1;
                    int z1 = z + 1;
                    if (MergeFlatQuads)
                    {
                        while (x1 < w && flat[z * 17 + x1] == b)
                        {
                            x1++;
                        }
                        while (z1 < h && RowIs(flat, z1, x, x1, b))
                        {
                            z1++;
                        }
                    }
                    for (int zz = z; zz < z1; zz++)
                    {
                        for (int xx = x; xx < x1; xx++)
                        {
                            flat[zz * 17 + xx] = -1;
                        }
                    }
                    AddFlatQuad(sub, rect.minX + x, rect.minZ + z, rect.minX + x1, rect.minZ + z1, y, (byte)b);
                }
            }
        }

        private static bool RowIs(int[] flat, int z, int x0, int x1, int b)
        {
            for (int x = x0; x < x1; x++)
            {
                if (flat[z * 17 + x] != b)
                {
                    return false;
                }
            }
            return true;
        }

        private static void AddFlatQuad(LayerSubMesh sub, IntVec3 c, float y, byte b)
        {
            AddFlatQuad(sub, c.x, c.z, c.x + 1, c.z + 1, y, b);
        }

        private static void AddFlatQuad(LayerSubMesh sub, int x0, int z0, int x1, int z1, float y, byte b)
        {
            Color32 col = new Color32(b, b, b, byte.MaxValue);
            int n = sub.verts.Count;
            sub.verts.Add(new Vector3(x0, y, z0));
            sub.verts.Add(new Vector3(x0, y, z1));
            sub.verts.Add(new Vector3(x1, y, z1));
            sub.verts.Add(new Vector3(x1, y, z0));
            for (int i = 0; i < 4; i++)
            {
                sub.colors.Add(col);
            }
            sub.tris.Add(n);
            sub.tris.Add(n + 1);
            sub.tris.Add(n + 2);
            sub.tris.Add(n);
            sub.tris.Add(n + 2);
            sub.tris.Add(n + 3);
        }

        /// <summary>Casting cells within <see cref="Apron"/> of the cell at grid offset
        /// (dx, dz) from the apron's origin.</summary>
        private int CastersAround(int dx, int dz)
        {
            int x0 = dx - Apron, z0 = dz - Apron, x1 = dx + Apron + 1, z1 = dz + Apron + 1;
            const int W = Side + 1;
            return castSums[x1 * W + z1] - castSums[x0 * W + z1] - castSums[x1 * W + z0] + castSums[x0 * W + z0];
        }

        /// <summary>Distance from (px, pz) to the nearest casting cell of the same band within
        /// the apron, or Reach when none is that close.</summary>
        private static float NearestCaster(Map map, ABBandMap bands, bool[] casters, int originX, int originZ,
            IntVec3 cell, int band, float px, float pz)
        {
            float best = Reach;
            for (int x = cell.x - Apron; x <= cell.x + Apron; x++)
            {
                for (int z = cell.z - Apron; z <= cell.z + Apron; z++)
                {
                    if (!casters[(x - originX) * Side + (z - originZ)])
                    {
                        continue;
                    }
                    float dx = Mathf.Max(0f, Mathf.Max(x - px, px - (x + 1)));
                    float dz = Mathf.Max(0f, Mathf.Max(z - pz, pz - (z + 1)));
                    float d = Mathf.Sqrt(dx * dx + dz * dz);
                    if (d < best && bands.BandOf(new IntVec3(x, 0, z)) == band)
                    {
                        best = d;
                    }
                }
            }
            return best;
        }
    }

    /// <summary>A terrain or building change up to <see cref="Reach"/> cells from a section's
    /// edge can change that section's drop shadow, and its cap rim, rock fade and cap snow and
    /// sand (they read cells two away). Vanilla only dirties the sections of the cell and its 8
    /// neighbours. Every layer listing AB_DepthShade is refreshed.
    ///
    /// At two or more cells those layers read only what <see cref="ReachKey"/> keeps of a
    /// cell: its terrain, and whether it casts onto a wall top, which also reads its natural
    /// rock edifice. Most Terrain and Buildings dirties (pollution, the snow and sand depth
    /// thresholds, paint, a floor laid on a floor, most buildings) leave it alone, and send
    /// nothing. Things dirties are not read: Thing.DeSpawn sends one before the edifice is
    /// removed, and the Buildings dirty that follows carries the change.</summary>
    [HarmonyPatch(typeof(MapDrawer), nameof(MapDrawer.MapMeshDirty),
        new Type[] { typeof(IntVec3), typeof(ulong), typeof(bool), typeof(bool) })]
    public static class Patch_MapDrawer_ABDepthShadeReach
    {
        private static readonly AccessTools.FieldRef<MapDrawer, Map> MapRef =
            AccessTools.FieldRefAccess<MapDrawer, Map>("map");

        private const int Reach = 3;

        private static void Postfix(MapDrawer __instance, IntVec3 loc, ulong dirtyFlags)
        {
            if (Current.ProgramState != ProgramState.Playing
                || (dirtyFlags & ((ulong)MapMeshFlagDefOf.Terrain | (ulong)MapMeshFlagDefOf.Buildings)) == 0
                || !Patch_MapDrawer_ABMirrorDirtyUp.HasSections(__instance))
            {
                return;
            }
            try
            {
                Map map = MapRef(__instance);
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded || bands.BandOf(loc) <= bands.surfaceBand
                    || !ReachKeyChanged(map, bands, loc))
                {
                    return;
                }
                DirtyAcrossEdges(map, loc, Reach, (ulong)ABDefOf.AB_DepthShade);
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: depth shade dirty reach threw: " + e, 762195880);
            }
        }

        /// <summary>Dev switch: off sends the reach flags on every upper-floor Terrain or Buildings dirty.</summary>
        internal static bool OnlyOnReachChange = true;

        /// <summary>What the reach layers read of a cell two or more cells away: whether it is
        /// see-through or a wall top (the depth shade's casters, the cap's links), whether it is
        /// mass terrain and which surface it is, and whether it casts onto a wall top
        /// (<see cref="SectionLayer_ABMountainCap.CastsOntoWallTop"/>, which also reads its
        /// natural rock edifice). Never 0.</summary>
        internal static byte ReachKey(Map map, IntVec3 c)
        {
            TerrainGrid grid = map.terrainGrid;
            TerrainDef t = grid.TerrainAt(c);
            int key = 1;
            if (ABBands.ShowsBelow(t))
            {
                key |= 2;
            }
            if (t == ABDefOf.AB_WallTop)
            {
                key |= 4;
            }
            if (SectionLayer_ABMountainCap.IsCapMassTerrain(t))
            {
                key |= 8;
            }
            key |= (int)SectionLayer_ABMountainCap.SurfaceOf(grid, c, t) << 4;
            // The predicate's own answer: it also reads the cell's edifice (natural rock).
            if (SectionLayer_ABMountainCap.CastsOntoWallTop(map, grid, c))
            {
                key |= 64;
            }
            return (byte)key;
        }

        /// <summary>Marks the cell's reach key unknown, so its next dirty counts as a change.</summary>
        internal static void ForgetReachKey(Map map, IntVec3 c)
        {
            ABBandMap bands = map != null ? ABBands.CompOf(map) : null;
            if (!HasReachKey(map, bands, c))
            {
                return;
            }
            int i = map.cellIndices.CellToIndex(c);
            if (bands.reachKeys != null)
            {
                bands.reachKeys[i] = 0;
            }
            else
            {
                // The keys are not built yet; building them would record this cell's new key
                // as if nothing had changed, so the cell is held until then.
                (bands.reachForgotten ?? (bands.reachForgotten = new System.Collections.Generic.HashSet<int>())).Add(i);
            }
        }

        /// <summary>Only upper-floor cells of a banded map have reach keys.</summary>
        private static bool HasReachKey(Map map, ABBandMap bands, IntVec3 c)
        {
            return bands != null && bands.Banded && c.InBounds(map) && bands.BandOf(c) > bands.surfaceBand;
        }

        /// <summary>The cell's reach key before an under-terrain write, or 0 when it has none.</summary>
        internal static byte ReachKeyBeforeUnderWrite(Map map, IntVec3 c)
        {
            ABBandMap bands = map != null ? ABBands.CompOf(map) : null;
            return HasReachKey(map, bands, c) ? ReachKey(map, c) : (byte)0;
        }

        /// <summary>An under-terrain write makes no MapMeshDirty (ABSkySync.WriteDerived swaps the
        /// layer under a floor when the roof below changes). When it changes the cell's reach key,
        /// the reach layers in the cell's section and the sections within reach are dirtied now.
        /// These flags reach no other patch, so nothing recurses. Outside play, or with no key
        /// before, the key is forgotten instead.</summary>
        internal static void UnderTerrainWritten(Map map, IntVec3 c, byte before)
        {
            ABBandMap bands = map != null ? ABBands.CompOf(map) : null;
            if (!HasReachKey(map, bands, c))
            {
                return;
            }
            if (before == 0 || Current.ProgramState != ProgramState.Playing)
            {
                ForgetReachKey(map, c);
                return;
            }
            byte now = ReachKey(map, c);
            if (now == before)
            {
                return;
            }
            byte[] keys = bands.reachKeys;
            if (keys != null && keys.Length == map.cellIndices.NumGridCells)
            {
                int i = map.cellIndices.CellToIndex(c);
                // A key that was already out of date is forgotten, so the next dirty still counts.
                keys[i] = keys[i] == before ? now : (byte)0;
            }
            map.mapDrawer.MapMeshDirty(c, (ulong)ABDefOf.AB_DepthShade, regenAdjacentCells: false, regenAdjacentSections: false);
            DirtyAcrossEdges(map, c, Reach, (ulong)ABDefOf.AB_DepthShade);
        }

        /// <summary>True when the cell's <see cref="ReachKey"/> differs from the one last seen
        /// for it, and records the new one. The keys are first read for the whole floor on the
        /// first call, when this cell's earlier key is unknown, so it counts as changed, as does
        /// a cell forgotten before then. The key is recorded even with the dev switch off.</summary>
        private static bool ReachKeyChanged(Map map, ABBandMap bands, IntVec3 loc)
        {
            byte[] keys = bands.reachKeys;
            int i = map.cellIndices.CellToIndex(loc);
            byte now = ReachKey(map, loc);
            if (keys == null || keys.Length != map.cellIndices.NumGridCells)
            {
                keys = new byte[map.cellIndices.NumGridCells];
                foreach (IntVec3 c in map.AllCells)
                {
                    if (bands.BandOf(c) > bands.surfaceBand)
                    {
                        keys[map.cellIndices.CellToIndex(c)] = ReachKey(map, c);
                    }
                }
                keys[i] = 0;
                if (bands.reachForgotten != null)
                {
                    foreach (int f in bands.reachForgotten)
                    {
                        keys[f] = 0;
                    }
                    bands.reachForgotten = null;
                }
                bands.reachKeys = keys;
            }
            bool changed = keys[i] != now;
            keys[i] = now;
            return changed || !OnlyOnReachChange;
        }

        /// <summary>Dirties <paramref name="flag"/> in each section other than loc's that has a
        /// cell within <paramref name="reach"/> (under a section's size) of it, through that
        /// section's nearest cell, so a partial last section at the map edge is reached too.</summary>
        private static void DirtyAcrossEdges(Map map, IntVec3 loc, int reach, ulong flag)
        {
            int sx = loc.x % Section.Size;
            int sz = loc.z % Section.Size;
            int x0 = loc.x - sx, z0 = loc.z - sz;
            bool west = sx < reach, east = sx >= Section.Size - reach;
            bool south = sz < reach, north = sz >= Section.Size - reach;
            if (!(west | east | south | north))
            {
                return;
            }
            for (int dx = west ? -1 : 0; dx <= (east ? 1 : 0); dx++)
            {
                for (int dz = south ? -1 : 0; dz <= (north ? 1 : 0); dz++)
                {
                    if (dx == 0 && dz == 0)
                    {
                        continue;
                    }
                    int x = dx < 0 ? x0 - 1 : dx > 0 ? x0 + Section.Size : loc.x;
                    int z = dz < 0 ? z0 - 1 : dz > 0 ? z0 + Section.Size : loc.z;
                    IntVec3 c = new IntVec3(x, 0, z);
                    if (c.InBounds(map))
                    {
                        map.mapDrawer.MapMeshDirty(c, flag, regenAdjacentCells: false, regenAdjacentSections: false);
                    }
                }
            }
        }
    }
}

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
    /// One 9-vertex fan per see-through cell, drawn with vanilla's EdgeShadow material, which
    /// multiplies what is under it by the vertex colour. A vertex's colour is the product of
    /// the dimming for the levels the cell looks down and the drop shadow at that vertex, so
    /// the two never stack as two overlapping multiplies.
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
    public class SectionLayer_ABDepthShade : SectionLayer
    {
        /// <summary>How far the drop shadow reaches into the see-through area, in cells.</summary>
        internal const float Reach = 2.5f;

        /// <summary>Darkening at the foot of the solid (0 = none, 1 = black).</summary>
        internal const float ShadowStrength = 0.3f;

        private const int Apron = 3;

        private const int Side = 17 + 2 * Apron;

        private readonly bool[] casts = new bool[Side * Side];

        private readonly bool[] castsOnWallTop = new bool[Side * Side];

        private readonly Color32[] fanColors = new Color32[9];

        private static readonly Vector2[] FanPoints =
        {
            new Vector2(0f, 0f), new Vector2(0f, 0.5f), new Vector2(0f, 1f), new Vector2(0.5f, 1f),
            new Vector2(1f, 1f), new Vector2(1f, 0.5f), new Vector2(1f, 0f), new Vector2(0.5f, 0f),
            new Vector2(0.5f, 0.5f),
        };

        public SectionLayer_ABDepthShade(Section section) : base(section)
        {
            // Terrain for which cells are solid or see-through; AB_BelowThings for how many
            // levels a cell looks down; AB_DepthShade for solids changing up to Reach cells
            // away in a neighbouring section.
            relevantChangeTypes = (ulong)MapMeshFlagDefOf.Terrain | (ulong)MapMeshFlagDefOf.FogOfWar
                | (ulong)ABDefOf.AB_BelowThings | (ulong)ABDefOf.AB_DepthShade;
        }

        public override bool Visible => ABGuard.On(ABGuard.Rendering);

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
                for (int dx = 0; dx < Side; dx++)
                {
                    for (int dz = 0; dz < Side; dz++)
                    {
                        IntVec3 c = new IntVec3(originX + dx, 0, originZ + dz);
                        int i = dx * Side + dz;
                        bool solid = c.InBounds(map) && bands.BandOf(c) > bands.surfaceBand
                            && SectionLayer_ABMountainCap.IsSolidCell(map, c);
                        casts[i] = solid;
                        castsOnWallTop[i] = solid && SectionLayer_ABMountainCap.CastsOntoWallTop(map, grid, c);
                    }
                }

                LayerSubMesh sub = GetSubMesh(MatBases.EdgeShadow);
                float y = Altitude;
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
                        continue;
                    }
                    bool wallTop = top == ABDefOf.AB_WallTop;
                    float dim = 1f;
                    if (!wallTop)
                    {
                        int levels = ABBands.TryResolveVisibleBelow(map, bands, cell, out IntVec3 _, out int drop) && slot > 0
                            ? Mathf.Max(1, drop / slot) : 1;
                        dim = DimFor(levels);
                    }
                    bool[] casters = wallTop ? castsOnWallTop : casts;
                    int band = bands.BandOf(cell);
                    bool any = false;
                    for (int v = 0; v < 9; v++)
                    {
                        float px = cell.x + FanPoints[v].x;
                        float pz = cell.z + FanPoints[v].y;
                        float shade = ShadowAt(NearestCaster(map, bands, casters, originX, originZ, cell, band, px, pz));
                        byte b = (byte)Mathf.RoundToInt(255f * dim * shade);
                        any |= b < 255;
                        fanColors[v] = new Color32(b, b, b, byte.MaxValue);
                    }
                    if (any)
                    {
                        ABNineFan.AddFan(sub, cell.x, cell.z, y, fanColors);
                    }
                }
                if (sub.verts.Count > 0)
                {
                    FinalizeMesh(MeshParts.All);
                }
            }
            catch (Exception e)
            {
                ABGuard.Disable(ABGuard.Rendering, e, "depth shade layer");
            }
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

    /// <summary>A terrain change up to <see cref="SectionLayer_ABDepthShade.Reach"/> cells
    /// from a section's edge changes that section's drop shadow; vanilla only dirties the
    /// sections of the cell and its 8 neighbours.</summary>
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
                || (dirtyFlags & (ulong)MapMeshFlagDefOf.Terrain) == 0)
            {
                return;
            }
            try
            {
                Map map = MapRef(__instance);
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded || bands.BandOf(loc) <= bands.surfaceBand)
                {
                    return;
                }
                int sx = loc.x % Section.Size;
                int sz = loc.z % Section.Size;
                bool west = sx < Reach, east = sx >= Section.Size - Reach;
                bool south = sz < Reach, north = sz >= Section.Size - Reach;
                if (!(west | east | south | north))
                {
                    return;
                }
                ulong flag = (ulong)ABDefOf.AB_DepthShade;
                for (int dx = west ? -1 : 0; dx <= (east ? 1 : 0); dx++)
                {
                    for (int dz = south ? -1 : 0; dz <= (north ? 1 : 0); dz++)
                    {
                        if (dx == 0 && dz == 0)
                        {
                            continue;
                        }
                        IntVec3 c = new IntVec3(loc.x + dx * Reach, 0, loc.z + dz * Reach);
                        if (c.InBounds(map))
                        {
                            map.mapDrawer.MapMeshDirty(c, flag, regenAdjacentCells: false, regenAdjacentSections: false);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: depth shade dirty reach threw: " + e, 762195880);
            }
        }
    }
}

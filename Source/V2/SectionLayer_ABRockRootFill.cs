using System;
using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow;
[StaticConstructorOnStartup]
public class SectionLayer_ABRockRootFill : ABProjectedSectionLayer
{
    private static bool broken;
    private static int shadowFixState;
    private static Material shadeMat;
    private static readonly IntVec3[] Search = new IntVec3[8]
    {
        IntVec3.South,
        IntVec3.East,
        IntVec3.North,
        IntVec3.West,
        IntVec3.South + IntVec3.East,
        IntVec3.North + IntVec3.East,
        IntVec3.South + IntVec3.West,
        IntVec3.North + IntVec3.West
    };
    // Clockwise from southwest, alternating corner and edge midpoint.
    private static readonly IntVec3[] Perimeter =
    {
        IntVec3.SouthWest, IntVec3.West, IntVec3.NorthWest, IntVec3.North,
        IntVec3.NorthEast, IntVec3.East, IntVec3.SouthEast, IntVec3.South
    };

    internal const byte AllSectors = byte.MaxValue;

    private LayerSubMesh shadeSub;
    private Color32 lastShade;
    private bool shadeDirty;
    internal static bool Enabled = true;
    private static readonly Color32 White = new Color32(byte.MaxValue, byte.MaxValue, byte.MaxValue, byte.MaxValue);
    public override bool Visible => !broken && ABGuard.On(ABGuard.Rendering);

    internal static bool ShadowFixActive
    {
        get
        {
            if (shadowFixState == 0)
            {
                shadowFixState = ((!ModsConfig.IsActive("Antisodium.shadowfix") && !ModsConfig.IsActive("Antisodium.shadowfix_steam")) ? 1 : 2);
            }

            return shadowFixState == 2;
        }
    }

    private static int CutoutQueue => ShaderDatabase.Cutout.renderQueue;
    /// <summary>Over the ground the root fill and the cap draw, under the cutout family.</summary>
    private static int ShadeQueue => CutoutQueue - 1;

    private static Material ShadeMat
    {
        get
        {
            if (shadeMat == null)
            {
                shadeMat = new Material(MatBases.EdgeShadow)
                {
                    name = "AB_RockRootShade",
                    renderQueue = ShadeQueue
                };
            }

            return shadeMat;
        }
    }

    /// <summary>The legacy projected ground tone on builds without stacked compositing.</summary>
    private static readonly Color32 DropTone = new Color32(195, 195, 195, byte.MaxValue);

    public SectionLayer_ABRockRootFill(Section section) : base(section)
    {
        relevantChangeTypes = (ulong)MapMeshFlagDefOf.Buildings | (ulong)MapMeshFlagDefOf.Terrain | (ulong)MapMeshFlagDefOf.Roofs | (ulong)MapMeshFlagDefOf.FogOfWar | (ulong)ABDefOf.AB_StackedRim | (ulong)ABDefOf.AB_StackedBelow;
    }

    private static bool ShadowsOn(Map map)
    {
        int result;
        if (DebugViewSettings.drawShadows && map != null && map.info != null && !map.info.disableSunShadows)
        {
            BiomeDef biome = map.Biome;
            result = ((biome == null || !biome.disableShadows) ? 1 : 0);
        }
        else
        {
            result = 0;
        }

        return (byte)result != 0;
    }

    private static Color32 CurrentShade()
    {
        Color32 result = MatBases.SunShadow.color;
        result.a = byte.MaxValue;
        return result;
    }

    protected override void RegenerateGeometry()
    {
        ClearSubMeshes(MeshParts.All);
        shadeSub = null;
        shadeDirty = true;
        if (broken || !ABGuard.On(ABGuard.Rendering))
        {
            return;
        }

        Map map = section.map;
        try
        {
            ABBandMap aBBandMap = ABBands.CompOf(map);
            bool flag = aBBandMap?.Banded ?? false;
            int num;
            if (!map.info.disableSunShadows)
            {
                BiomeDef biome = map.Biome;
                num = ((biome == null || !biome.disableShadows) ? 1 : 0);
            }
            else
            {
                num = 0;
            }

            bool flag2 = (byte)num != 0;
            bool shadowFixActive = ShadowFixActive;
            bool stacked = flag && ABStacked.UseStackedTerrain;
            Building[] innerArray = map.edificeGrid.InnerArray;
            CellIndices cellIndices = map.cellIndices;
            RoofGrid roofGrid = map.roofGrid;
            FogGrid fogGrid = map.fogGrid;
            TerrainGrid terrainGrid = map.terrainGrid;
            float y = AltitudeLayer.TerrainScatter.AltitudeFor();
            float y2 = AltitudeLayer.Shadows.AltitudeFor();
            Color32 color = CurrentShade();
            bool flag3 = false;
            Span<byte> ledgeSectors = stackalloc byte[8];
            CellRect cellRect = new CellRect(section.botLeft.x, section.botLeft.z, 17, 17);
            cellRect.ClipInsideMap(map);
            for (int i = cellRect.minX; i <= cellRect.maxX; i++)
            {
                for (int j = cellRect.minZ; j <= cellRect.maxZ; j++)
                {
                    IntVec3 intVec = new IntVec3(i, 0, j);
                    Building building = innerArray[cellIndices.CellToIndex(intVec)];
                    if (fogGrid.IsFogged(intVec) || (flag && aBBandMap.InGutter(intVec)))
                    {
                        continue;
                    }

                    if (building == null)
                    {
                        continue;
                    }

                    bool mineable = building.def.mineable;
                    bool flag5 = roofGrid.Roofed(intVec);
                    byte open = 0;
                    if (mineable && flag && aBBandMap.LevelOf(intVec) > 0
                        && ABRockTops.IsMountainTop(terrainGrid.TerrainAt(intVec))
                        && IsExposedEdge(map, aBBandMap, true, innerArray, cellIndices, roofGrid, intVec))
                    {
                        if (stacked)
                        {
                            ledgeSectors.Clear();
                            open = DropSectors(map, aBBandMap, intVec, ledgeSectors);
                        }

                        byte groundSectors = (byte)(AllSectors ^ open);
                        if (open != 0)
                        {
                            AddSectors(GetSubMesh(SectionLayer_ABMountainCap.ClearMat), intVec, y, open, White);
                            flag3 = true;

                            // Where a mixed corner still faces land, use the terrain on that side.
                            for (int side = 0; side < Perimeter.Length; side++)
                            {
                                byte sectors = ledgeSectors[side];
                                if (sectors == 0)
                                    continue;

                                IntVec3 neighbour = intVec + Perimeter[side];
                                TerrainDef ground = terrainGrid.TerrainAt(neighbour);
                                IntVec3 sample = neighbour.Fogged(map) ? IntVec3.Invalid : neighbour;
                                if (ground != null && !ground.dontRender && !ground.IsWater
                                    && DrawGround(map, intVec, y, ground, sample, 0, sectors))
                                {
                                    groundSectors ^= sectors;
                                }
                            }
                        }

                        if (groundSectors != 0 && TryPickGround(map, aBBandMap, terrainGrid, intVec,
                            out TerrainDef fallback, out IntVec3 fallbackSample, out int drop))
                        {
                            flag3 |= DrawGround(map, intVec, y, fallback, fallbackSample, drop, groundSectors);
                        }
                    }

                    if (open == AllSectors || !flag2 || !(building.def.staticSunShadowHeight > 0f) || building.def.Fillage != FillCategory.Full || building.def.IsDoor)
                    {
                        continue;
                    }

                    bool flag6 = shadowFixActive && !flag5;
                    if (flag6 | flag5)
                    {
                        continue;
                    }

                    Material material6 = ShadeMat;
                    if (!(material6 == null))
                    {
                        if (shadeSub == null)
                        {
                            shadeSub = GetSubMesh(material6);
                        }

                        AddSectors(shadeSub, intVec, y2, (byte)(AllSectors ^ open), color);
                        flag3 = true;
                    }
                }
            }

            if (flag3)
            {
                FinalizeMesh(MeshParts.All);
                lastShade = color;
                shadeDirty = false;
            }
        }
        catch (Exception ex)
        {
            broken = true;
            ABGuard.Disable(ABGuard.Rendering, ex, "rock root fill");
            ClearProjectedMeshes();
            ClearSubMeshes(MeshParts.All);
            shadeSub = null;
        }
    }

    public override void DrawLayer()
    {
        if (!Enabled || !Visible)
        {
            return;
        }

        if (shadeSub != null && shadeSub.finalized)
        {
            shadeSub.disabled = !ShadowsOn(section.map);
            if (!shadeSub.disabled)
            {
                UpdateShade();
            }
        }

        base.DrawLayer();
    }

    private void UpdateShade()
    {
        List<Color32> colors = shadeSub.colors;
        if (colors == null || colors.Count == 0)
        {
            return;
        }

        Color32 value = CurrentShade();
        if (shadeDirty || value.r != lastShade.r || value.g != lastShade.g || value.b != lastShade.b)
        {
            shadeDirty = false;
            lastShade = value;
            for (int i = 0; i < colors.Count; i++)
            {
                colors[i] = value;
            }

            shadeSub.mesh.SetColors(colors);
        }
    }

    internal static bool IsExposedEdge(Map map, ABBandMap bands, bool banded, Building[] edifices, CellIndices indices, RoofGrid roofs, IntVec3 c)
    {
        int num = (banded ? bands.BandOf(c) : 0);
        for (int i = 0; i < Search.Length; i++)
        {
            IntVec3 c2 = c + Search[i];
            if (c2.InBounds(map) && (!banded || (!bands.InGutter(c2) && bands.BandOf(c2) == num)))
            {
                Building building = edifices[indices.CellToIndex(c2)];
                if ((building == null || !building.def.mineable) && !roofs.Roofed(c2))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static readonly Dictionary<Material, Material> groundClones = new Dictionary<Material, Material>();

    /// <summary>At the cap's lowest queue, over every natural terrain, so the ground under a
    /// wall's corners covers the wall cell's own terrain whatever its render precedence.
    /// Never cleared: TerrainGrid.GetMaterial pools the keys per terrain, pollution and colour.</summary>
    private static Material GroundClone(Material source)
    {
        if (source == null)
        {
            return null;
        }
        if (!groundClones.TryGetValue(source, out var value))
        {
            value = new Material(source) { renderQueue = SectionLayer_ABMountainCap.LowQueue };
            groundClones[source] = value;
        }
        return value;
    }

    private bool DrawGround(Map map, IntVec3 cell, float y, TerrainDef ground, IntVec3 sample, int drop, byte sectors)
    {
        TerrainGrid grid = map.terrainGrid;
        bool polluted = sample.IsValid && SectionLayer_ABMountainCap.DrawsPolluted(map, sample);
        Material material = GroundClone(grid.GetMaterial(ground, polluted && ground.graphicPolluted != BaseContent.BadGraphic,
            sample.IsValid ? grid.ColorAt(sample) : null));
        if (material == null)
            return false;

        AddSectors(ProjectedSubMesh(material, drop), cell - new IntVec3(0, 0, drop),
            y, sectors, drop > 0 ? DropTone : White);
        return true;
    }

    internal static bool TryPickGround(Map map, ABBandMap bands, TerrainGrid terrain, IntVec3 c, out TerrainDef def, out IntVec3 sample, out int drop)
    {
        def = null;
        sample = IntVec3.Invalid;
        drop = 0;
        int num = bands.BandOf(c);
        bool stacked = ABStacked.UseStackedTerrain;
        for (int i = 0; i < Search.Length; i++)
        {
            IntVec3 intVec = c + Search[i];
            if (!intVec.InBounds(map) || bands.InGutter(intVec) || bands.BandOf(intVec) != num)
            {
                continue;
            }

            Building edifice = intVec.GetEdifice(map);
            if (edifice != null && edifice.def.mineable)
            {
                continue;
            }

            TerrainDef terrainDef2 = terrain.TerrainAt(intVec);
            if (terrainDef2 == null)
            {
                continue;
            }

            if (ABBands.SeesThrough(terrainDef2))
            {
                if (!stacked && TryGroundSeenThrough(map, bands, terrain, c, intVec, out def, out sample, out drop))
                {
                    return true;
                }

                continue;
            }

            // The ground beside the wall, open ledge included, in its own terrain. It is the
            // sample for pollution and paint unless fogged.
            if (!terrainDef2.dontRender && !terrainDef2.IsWater)
            {
                def = terrainDef2;
                sample = map.fogGrid.IsFogged(intVec) ? IntVec3.Invalid : intVec;
                return true;
            }
        }

        return false;
    }

    private static bool TryGroundSeenThrough(Map map, ABBandMap bands, TerrainGrid terrain, IntVec3 c, IntVec3 n, out TerrainDef def, out IntVec3 sample, out int drop)
    {
        drop = 0;
        def = null;
        sample = IntVec3.Invalid;
        if (!ABBands.TryResolveVisibleFrom(map, bands, n, requireUnfogged: true, out var below, out int visibleDrop))
        {
            return false;
        }

        TerrainDef terrainDef = terrain.TerrainAt(below);
        if (terrainDef != null && !terrainDef.dontRender && !terrainDef.IsWater)
        {
            drop = visibleDrop;
            def = terrainDef;
            sample = below;
            return true;
        }

        IntVec3 intVec = new IntVec3(c.x, 0, c.z - visibleDrop);
        if (!intVec.InBounds(map) || bands.InGutter(intVec) || map.fogGrid.IsFogged(intVec))
        {
            return false;
        }

        TerrainDef terrainDef2 = terrain.TerrainAt(intVec);
        if (terrainDef2 != null && !terrainDef2.dontRender && !terrainDef2.IsWater)
        {
            drop = visibleDrop;
            def = terrainDef2;
            sample = intVec;
            return true;
        }

        return false;
    }

    // Reach and coverage must agree with the clear geometry. Check the edifice first so
    // ordinary terrain cells don't need any neighbour reads.
    internal static byte ClearedSectors(Map map, ABBandMap bands, IntVec3 cell)
    {
        if (!Enabled || broken || cell.GetEdifice(map)?.def.mineable != true
            || bands.LevelOf(cell) <= 0 || bands.InGutter(cell)
            || !ABRockTops.IsMountainTop(map.terrainGrid.TerrainAt(cell)) || cell.Fogged(map)
            || !IsExposedEdge(map, bands, true, map.edificeGrid.InnerArray, map.cellIndices, map.roofGrid, cell))
        {
            return 0;
        }

        return DropSectors(map, bands, cell);
    }

    private enum Beside : byte { Rock, Land, Drop }

    private static byte DropSectors(Map map, ABBandMap bands, IntVec3 cell, Span<byte> ledgeSectors = default)
    {
        Span<Beside> neighbours = stackalloc Beside[8];
        bool anyDrop = false;
        int band = bands.BandOf(cell);
        for (int i = 0; i < Perimeter.Length; i++)
        {
            IntVec3 n = cell + Perimeter[i];
            if (!n.InBounds(map) || bands.InGutter(n) || bands.BandOf(n) != band
                || n.GetEdifice(map)?.def.mineable == true)
            {
                neighbours[i] = Beside.Rock;
                continue;
            }

            bool drop = ABBands.SeesThrough(map.terrainGrid.TerrainAt(n));
            neighbours[i] = drop ? Beside.Drop : Beside.Land;
            anyDrop |= drop;
        }

        if (!anyDrop)
            return 0;

        // Each corner has two triangles. A triangle follows its own side, then the
        // shared diagonal if that side meets rock, then the other side of the corner.
        byte mask = 0;
        for (int corner = 0; corner < Perimeter.Length; corner += 2)
        {
            int before = (corner + 7) & 7;
            int after = corner + 1;
            mask |= ClassifySector(neighbours, before, corner, after, before, ledgeSectors);
            mask |= ClassifySector(neighbours, after, corner, before, corner, ledgeSectors);
        }

        return mask;
    }

    private static byte ClassifySector(ReadOnlySpan<Beside> neighbours, int side, int diagonal,
        int otherSide, int sector, Span<byte> ledgeSectors)
    {
        int sample = neighbours[side] != Beside.Rock ? side
            : neighbours[diagonal] != Beside.Rock ? diagonal : otherSide;
        byte bit = (byte)(1 << sector);
        if (neighbours[sample] == Beside.Drop)
            return bit;

        if (!ledgeSectors.IsEmpty && neighbours[sample] == Beside.Land)
            ledgeSectors[sample] |= bit;
        return 0;
    }

    internal static void AddSectors(LayerSubMesh sub, IntVec3 cell, float y, byte sectors, Color32? color = null)
    {
        if (sectors == AllSectors && color.HasValue)
        {
            AddQuad(sub, cell, y, color.Value);
            return;
        }

        Vector3 centre = new Vector3(cell.x + .5f, y, cell.z + .5f);
        int start = sub.verts.Count;
        sub.verts.Add(centre);
        foreach (IntVec3 offset in Perimeter)
            sub.verts.Add(centre + new Vector3(offset.x * .5f, 0f, offset.z * .5f));

        if (color.HasValue)
        {
            for (int i = 0; i < 9; i++)
                sub.colors.Add(color.Value);
        }

        for (int i = 0; i < Perimeter.Length; i++)
        {
            if ((sectors & (1 << i)) == 0)
                continue;
            sub.tris.Add(start);
            sub.tris.Add(start + 1 + i);
            sub.tris.Add(start + 1 + ((i + 1) & 7));
        }
    }

    internal static bool LitAsOpenEdge(Map map, ABBandMap bands, int idx)
    {
        if (!Enabled || bands == null || !bands.Banded)
        {
            return false;
        }

        Building[] innerArray = map.edificeGrid.InnerArray;
        Building building = innerArray[idx];
        if (building == null || !building.def.mineable)
        {
            return false;
        }

        CellIndices cellIndices = map.cellIndices;
        IntVec3 c = cellIndices.IndexToCell(idx);
        if (bands.InGutter(c) || bands.LevelOf(c) <= 0)
        {
            return false;
        }

        return IsExposedEdge(map, bands, banded: true, innerArray, cellIndices, map.roofGrid, c);
    }

    private static void AddQuad(LayerSubMesh sub, IntVec3 c, float y, Color32 color)
    {
        if (sub != null)
        {
            int count = sub.verts.Count;
            sub.verts.Add(new Vector3(c.x, y, c.z));
            sub.verts.Add(new Vector3(c.x, y, c.z + 1));
            sub.verts.Add(new Vector3(c.x + 1, y, c.z + 1));
            sub.verts.Add(new Vector3(c.x + 1, y, c.z));
            sub.colors.Add(color);
            sub.colors.Add(color);
            sub.colors.Add(color);
            sub.colors.Add(color);
            sub.tris.Add(count);
            sub.tris.Add(count + 1);
            sub.tris.Add(count + 2);
            sub.tris.Add(count);
            sub.tris.Add(count + 2);
            sub.tris.Add(count + 3);
        }
    }
}

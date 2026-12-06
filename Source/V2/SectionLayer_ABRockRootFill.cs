using System;
using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow;
[StaticConstructorOnStartup]
public class SectionLayer_ABRockRootFill : ABProjectedSectionLayer
{
    private const string ShadowFixId = "Antisodium.shadowfix";
    private static bool broken;
    private static int shadowFixState;
    private static int groundQueue = -1;
    private static Material shadeMat;
    private static readonly Dictionary<Material, Material> groundClones = new Dictionary<Material, Material>();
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
    private LayerSubMesh shadeSub;
    private Color32 lastShade;
    private bool shadeDirty;
    internal static bool Enabled = true;

    /// <summary>Test hook: the next this many regenerations throw, to drive the failure path.</summary>
    internal static int FailForTest;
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

    private static int GroundQueue
    {
        get
        {
            if (groundQueue < 0)
            {
                Material material = ABDefOf.AB_MountainTop?.graphic?.MatSingle;
                int num = ((material != null && material.renderQueue >= 500) ? material.renderQueue : 2231);
                groundQueue = Mathf.Min(num + 1, CutoutQueue - 2);
            }

            return groundQueue;
        }
    }

    private static int CutoutQueue => (ShaderDatabase.Cutout != null && ShaderDatabase.Cutout.renderQueue >= 500) ? ShaderDatabase.Cutout.renderQueue : 2450;
    private static int ShadeQueue => Mathf.Max(GroundQueue + 1, CutoutQueue - 1);

    private static Material ShadeMat
    {
        get
        {
            if (shadeMat == null && MatBases.EdgeShadow != null)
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

    private static Color32 DropTone => SectionLayer_ABMountainCap.EdgeShadowed;

    public SectionLayer_ABRockRootFill(Section section) : base(section)
    {
        // AB_BelowStructure: the ground seen through a drop, on the floor below.
        relevantChangeTypes = (ulong)MapMeshFlagDefOf.Buildings | (ulong)MapMeshFlagDefOf.Terrain | (ulong)MapMeshFlagDefOf.Roofs | (ulong)MapMeshFlagDefOf.FogOfWar | (ulong)ABDefOf.AB_BelowStructure;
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

    private static Material GroundClone(Material source)
    {
        if (source == null)
        {
            return null;
        }

        if (groundClones.TryGetValue(source, out var value))
        {
            return value;
        }

        value = new Material(source)
        {
            renderQueue = GroundQueue
        };
        groundClones[source] = value;
        return value;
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
            if (FailForTest > 0)
            {
                FailForTest--;
                throw new InvalidOperationException("test fault in the rock root fill");
            }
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
            Building[] innerArray = map.edificeGrid.InnerArray;
            CellIndices cellIndices = map.cellIndices;
            RoofGrid roofGrid = map.roofGrid;
            FogGrid fogGrid = map.fogGrid;
            TerrainGrid terrainGrid = map.terrainGrid;
            TerrainDef aB_MountainTop = ABDefOf.AB_MountainTop;
            float y = AltitudeLayer.TerrainScatter.AltitudeFor();
            float y2 = AltitudeLayer.Shadows.AltitudeFor();
            Color32 color = CurrentShade();
            bool flag3 = false;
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

                    if (TryLedgeGroundUnder(map, aBBandMap, terrainGrid, intVec, out var def, out var sample, out int drop))
                    {
                        Material material = terrainGrid.GetMaterial(def, sample.IsValid && SectionLayer_ABMountainCap.DrawsPolluted(map, sample) && def.graphicPolluted != BaseContent.BadGraphic, sample.IsValid ? terrainGrid.ColorAt(sample) : null);
                        Material material2 = IsOpenLedge(terrainGrid.TerrainAt(intVec)) ? GroundClone(material) : RimGroundClone(material);
                        if (material2 != null)
                        {
                            // Untoned: the depth shade darkens it with the drop beside it.
                            AddQuad(ProjectedSubMesh(material2, drop), intVec - new IntVec3(0, 0, drop),
                                y, White);
                            flag3 = true;
                        }
                    }

                    if (building == null)
                    {
                        continue;
                    }

                    bool mineable = building.def.mineable;
                    bool flag5 = roofGrid.Roofed(intVec);
                    if ((mineable & flag) && aBBandMap.LevelOf(intVec) > 0 && terrainGrid.TerrainAt(intVec) == aB_MountainTop && IsExposedEdge(map, aBBandMap, flag, innerArray, cellIndices, roofGrid, intVec) && TryPickGround(map, aBBandMap, terrainGrid, building, intVec, out var def2, out var sample2, out int dropBelowRoot))
                    {
                        // The rock's rough terrain stands for an open ledge beside the wall, or
                        // mountain top seen through a drop; the cap draws both as flat rock, so
                        // the wall's rounded corners show flat rock. Other ground shows itself.
                        bool polluted2 = sample2.IsValid && SectionLayer_ABMountainCap.DrawsPolluted(map, sample2);
                        Material material4 = def2 == building.def.building?.naturalTerrain
                            && (!sample2.IsValid || IsOpenLedge(terrainGrid.TerrainAt(sample2)))
                            ? SectionLayer_ABMountainCap.FlatRockField(building.def, polluted2) : null;
                        material4 = material4 ?? terrainGrid.GetMaterial(def2, polluted2 && def2.graphicPolluted != BaseContent.BadGraphic, sample2.IsValid ? terrainGrid.ColorAt(sample2) : null);
                        Material material5 = GroundClone(material4);
                        if (material5 != null)
                        {
                            AddQuad(ProjectedSubMesh(material5, dropBelowRoot), intVec - new IntVec3(0, 0, dropBelowRoot),
                                y, dropBelowRoot > 0 ? DropTone : White);
                            flag3 = true;
                        }
                    }

                    if (!flag2 || !(building.def.staticSunShadowHeight > 0f) || building.def.Fillage != FillCategory.Full || building.def.IsDoor)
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

                        AddQuad(shadeSub, intVec, y2, color);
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
            ClearProjectedMeshes();
            ClearSubMeshes(MeshParts.All);
            shadeSub = null;
            Log.Error("[As above, So below] Rock root fill failed and is off for this session (rock corners fall back to vanilla). Details: " + ex);
            Break(section);
        }
    }

    /// <summary>Turns the root fill off for the session and rebuilds the caps that left their
    /// rock field out for it. <paramref name="current"/> is the section whose root fill failed:
    /// Section.TryUpdate clears that section's dirty flags when it finishes, so its cap is
    /// regenerated here instead.</summary>
    internal static void Break(Section current)
    {
        if (broken)
        {
            return;
        }
        broken = true;
        RootFillChanged(null);
        SectionLayer cap = current?.GetLayer(typeof(SectionLayer_ABMountainCap));
        if (cap != null && cap.Visible)
        {
            try
            {
                cap.Regenerate();
            }
            catch (Exception e)
            {
                Log.Error("[As above, So below] Could not rebuild the mountain cap after the rock root fill failed: " + e);
            }
        }
    }

    /// <summary>The cap leaves its rock field out where the root fill draws the ground past the
    /// rim (TryLedgeGroundUnder), so when the root fill is switched on or off, or breaks, the
    /// root fill and the cap rebuild together on every loaded banded map as their sections next
    /// update. <paramref name="except"/> is a map the caller rebuilds itself.
    ///
    /// Flags are set section by section, skipping sections not built yet: this can run while
    /// RegenerateEverythingNow is still building a map's sections, where WholeMapChanged would
    /// throw on the empty entries. Sections built later read the new state anyway.</summary>
    internal static void RootFillChanged(Map except)
    {
        ABCapMemo.Bump();
        // Every layer that reads the root fill's state: the root fill and the cap (AB_BelowStructure),
        // the cap's snow and sand (AB_DepthShade), and the lower lighting, which bakes LitAsOpenEdge
        // into its vertex colours (AB_BelowThings).
        ulong flags = (ulong)ABDefOf.AB_BelowStructure | (ulong)ABDefOf.AB_DepthShade | (ulong)ABDefOf.AB_BelowThings;
        foreach (Map m in Find.Maps)
        {
            try
            {
                ABBandMap bands = m != except ? ABBands.CompOf(m) : null;
                Section[,] sections = bands != null && bands.Banded && m.mapDrawer != null
                    ? Patch_MapDrawer_ABMirrorDirtyUp.SectionsOf(m.mapDrawer) : null;
                if (sections == null)
                {
                    continue;
                }
                foreach (Section s in sections)
                {
                    if (s != null)
                    {
                        s.dirtyFlags |= flags;
                    }
                }
            }
            catch (Exception e)
            {
                Log.Error("[As above, So below] Could not mark map " + m?.uniqueID + " for a rock root fill rebuild: " + e);
            }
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

    /// <summary>Plateau ground the cap draws as a rock rim: the ground seen past the rim goes
    /// under it, over the cell's own terrain, so the cell's ground never shows past the rock
    /// outline. Laid floors are not rims; vanilla draws them.</summary>
    private static bool IsRimGround(Map map, ABBandMap bands, TerrainGrid terrain, IntVec3 c)
    {
        return !SectionLayer_ABMountainCap.IsCapMassTerrain(terrain.TerrainAt(c)) && SectionLayer_ABMountainCap.CapDrawsOn(map, bands, c);
    }

    private static readonly Dictionary<Material, Material> rimGroundClones = new Dictionary<Material, Material>();

    /// <summary>Over every land terrain (the cap's lowest queue), so it covers the rim cell's
    /// own ground whatever that ground's render precedence.</summary>
    private static Material RimGroundClone(Material source)
    {
        if (source == null)
        {
            return null;
        }
        if (!rimGroundClones.TryGetValue(source, out var value))
        {
            value = new Material(source) { renderQueue = SectionLayer_ABMountainCap.LowQueue };
            rimGroundClones[source] = value;
        }
        return value;
    }

    private static bool IsOpenLedge(TerrainDef t)
    {
        return SectionLayer_ABMountainCap.IsCapMassTerrain(t);
    }

    /// <summary>Does the root fill draw the ground seen past the rim under this cell? The cap
    /// leaves out its rock field there, so both read this one test.</summary>
    internal static bool TryLedgeGroundUnder(Map map, ABBandMap bands, TerrainGrid terrain, IntVec3 c, out TerrainDef def, out IntVec3 sample, out int drop)
    {
        def = null;
        sample = IntVec3.Invalid;
        drop = 0;
        if (!Enabled || broken || !ABGuard.On(ABGuard.Rendering) || !SectionLayer_ABMountainCap.LedgeRockTile
            || bands == null || !bands.Banded || !c.InBounds(map) || map.fogGrid.IsFogged(c) || bands.InGutter(c)
            || bands.LevelOf(c) <= 0)
        {
            return false;
        }
        Building b = map.edificeGrid[c];
        if (b != null && (b.def.mineable || (b.def.building != null && b.def.building.isNaturalRock)))
        {
            return false;
        }
        return (IsOpenLedge(terrain.TerrainAt(c)) || IsRimGround(map, bands, terrain, c))
            && TryPickLedgeGround(map, bands, terrain, ABDefOf.AB_MountainTop, c, out def, out sample, out drop)
            && SectionLayer_ABMountainCap.LedgeInteriorTileFor(map, bands, c) != null;
    }

    internal static bool TryPickLedgeGround(Map map, ABBandMap bands, TerrainGrid terrain, TerrainDef mountainTop, IntVec3 c, out TerrainDef def, out IntVec3 sample, out int drop)
    {
        def = null;
        sample = IntVec3.Invalid;
        drop = 0;
        int num = bands.BandOf(c);
        for (int i = 0; i < Search.Length; i++)
        {
            IntVec3 intVec = c + Search[i];
            if (!intVec.InBounds(map) || bands.InGutter(intVec) || bands.BandOf(intVec) != num || SectionLayer_ABMountainCap.Linked(map, intVec))
            {
                continue;
            }

            // Not linked, in bounds and not a gutter row: a see-through cell.
            if (TryGroundSeenThrough(map, bands, terrain, mountainTop, c, intVec, null, out def, out sample, out drop))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool TryPickGround(Map map, ABBandMap bands, TerrainGrid terrain, Building b, IntVec3 c, out TerrainDef def, out IntVec3 sample, out int drop)
    {
        def = null;
        sample = IntVec3.Invalid;
        drop = 0;
        TerrainDef aB_MountainTop = ABDefOf.AB_MountainTop;
        TerrainDef terrainDef = b.def.building?.naturalTerrain;
        int num = bands.BandOf(c);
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

            if (ABBands.ShowsBelow(terrainDef2))
            {
                if (TryGroundSeenThrough(map, bands, terrain, aB_MountainTop, c, intVec, terrainDef, out def, out sample, out drop))
                {
                    return true;
                }

                continue;
            }

            // An open ledge beside the rock: the rock's rough terrain, which the caller swaps
            // for the flat rock the cap draws the ledge with when the rock has an atlas. The
            // ledge is the sample, for its pollution, unless fogged.
            if (IsOpenLedge(terrainDef2))
            {
                if (terrainDef != null)
                {
                    def = terrainDef;
                    sample = map.fogGrid.IsFogged(intVec) ? IntVec3.Invalid : intVec;
                    return true;
                }
            }
            else if (!terrainDef2.dontRender && !terrainDef2.IsWater)
            {
                def = terrainDef2;
                sample = intVec;
                return true;
            }
        }

        return false;
    }

    private static bool TryGroundSeenThrough(Map map, ABBandMap bands, TerrainGrid terrain, TerrainDef mountainTop, IntVec3 c, IntVec3 n, TerrainDef rough, out TerrainDef def, out IntVec3 sample, out int drop)
    {
        drop = 0;
        def = null;
        sample = IntVec3.Invalid;
        if (!ABBands.TryResolveVisibleFrom(map, bands, n, requireUnfogged: true, out var below, out int visibleDrop))
        {
            return false;
        }

        TerrainDef terrainDef = terrain.TerrainAt(below);
        if (terrainDef != null && !terrainDef.dontRender && !terrainDef.IsWater && !SectionLayer_ABMountainCap.IsCapMassTerrain(terrainDef))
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
        if (SectionLayer_ABMountainCap.IsCapMassTerrain(terrainDef2) && rough != null)
        {
            drop = visibleDrop;
            def = rough;
            sample = IntVec3.Invalid;
            return true;
        }

        if (terrainDef2 != null && !terrainDef2.dontRender && !terrainDef2.IsWater && !SectionLayer_ABMountainCap.IsCapMassTerrain(terrainDef2))
        {
            drop = visibleDrop;
            def = terrainDef2;
            sample = intVec;
            return true;
        }

        return false;
    }

    /// <summary>Is this rock lit as an open edge, because the root fill draws ground under its
    /// corners? Not while the root fill is off or broken.</summary>
    internal static bool LitAsOpenEdge(Map map, ABBandMap bands, int idx)
    {
        if (!Enabled || broken || bands == null || !bands.Banded)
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

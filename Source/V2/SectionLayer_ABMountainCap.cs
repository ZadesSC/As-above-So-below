using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// The rim of an upper floor (#88, #19, #68, #122, #124): the rock edge drawn where a solid
    /// cell meets a drop. Everything else on the floor is vanilla's: mountain tops and thin rock
    /// rooftops are ordinary ground with their rock's rough look (ABRockTops), so vanilla's
    /// terrain layer draws them, with its fades, pollution, snow and sand.
    ///
    /// Links read two predicates: <see cref="IsSolidCell"/> (a cell of the floor that does not
    /// show the floor below: mass, rooftops, plateau ground, laid floors) and
    /// <see cref="IsDropSide"/> (a see-through cell or a gutter row). Every solid cell at a drop
    /// reads as an edge, and nothing else does. The drop shadow is SectionLayer_ABStackedShade.
    ///
    ///  - Natural rock edifices and fogged cells emit nothing: vanilla wall sprites and fog
    ///    draw them.
    ///  - At a drop, mass and plateau ground (mined floors included) draw the rock's linked
    ///    atlas edge tile (lip and black outline, with vanilla's corner fillers). A rim cell is
    ///    rock whatever its surface. The built rooftop gets no rock lip.
    ///  - Under each atlas edge tile the cap first clears the cell (<see cref="ClearMat"/>), so
    ///    the tile's transparent corners show the floor below, not the cell's own terrain.
    ///  - Laid floors are left to vanilla; at a drop they show as a full square, a balcony.
    ///  - One cell in from a rim, the tile's flat rock fades onto mass and plateau ground with
    ///    vanilla's rough stone edge fade, so the tile's flat interior has no straight inner edge.
    ///  - With Biotech, a rim tile's flat interior takes vanilla's stone pollution overlay.
    ///  - The rock comes from the cell (<see cref="CapRockAt"/>). Rock with per-cell variant
    ///    sprites (Better Mountains) has no atlas: its mass rims draw the variant sprite, and
    ///    plateau ground at a drop gets no lip.
    ///  - Vanilla's snow and sand draw over all of it: the cap sits under their altitude
    ///    (<see cref="Altitude"/>) and its queues under theirs (<see cref="LowQueue"/>).
    /// Kill switch: Rendering.
    /// </summary>
    [StaticConstructorOnStartup]
    public class SectionLayer_ABMountainCap : SectionLayer
    {
        private static int lowQueue;

        private static bool queueReady;

        /// <summary>
        /// The cap's altitude, a little under vanilla's terrain and its snow and sand
        /// (SectionLayerGeometryMaker_Solid at AltitudeLayer.Terrain). The edge tiles and corner
        /// fillers are Cutout and write depth; at most they reach 0.04 over this (north tilt plus
        /// the filler bias), so they stay under the snow and sand, which then draw over the cap by
        /// queue (<see cref="LowQueue"/>). The fades (+0.05) write no depth.
        /// </summary>
        internal static float Altitude => AltitudeLayer.Terrain.AltitudeFor() - 0.05f;

        private static void EnsureQueue()
        {
            if (queueReady)
            {
                return;
            }
            // The highest queue of the terrain a rim can stand on (vanilla gives each terrain
            // 2000 + renderPrecedence): natural ground, mined floors and the rock tops. Laid
            // floors are balconies the cap never draws on, so a floor mod with a high precedence
            // does not lift the rim, or the snow over it. Water is left out: its shaders sit in
            // their own queues.
            int terrain = 0;
            TerrainDef highest = null;
            foreach (TerrainDef def in DefDatabase<TerrainDef>.AllDefsListForReading)
            {
                if (def != null && !def.dontRender && !def.IsWater
                    && (def.natural || IsCapMassTerrain(def) || IsMinedFloor(def)))
                {
                    int q = MaxQ(terrain, def.graphic?.MatSingle);
                    if (q > terrain)
                    {
                        terrain = q;
                        highest = def;
                    }
                }
            }
            if (terrain < 500)
            {
                terrain = 2000;
            }
            int cutout = ShaderDatabase.Cutout.renderQueue;
            // Over that terrain and under the cutout family, in this order: the clear square under
            // each atlas edge tile (lowQueue), tiles (+1), pollution on rim tiles (+2), the rim's rock
            // fade (+3). Vanilla's snow and sand (2401) draw over all of it while the terrain a rim
            // stands on stays under precedence 397, as all vanilla and DLC terrain does.
            lowQueue = Mathf.Min(terrain + 1, cutout - 10);
            queueReady = true;
            int snow = MatBases.Snow.renderQueue;
            if (lowQueue + 3 >= snow)
            {
                Log.Warning(ABLog.Tag + " Mountain cap: natural terrain " + highest?.defName + " draws at render queue " + terrain
                    + ", at or over vanilla's snow (" + snow + "), so snow and sand draw under upper-floor rims.");
            }
        }

        private static int MaxQ(int current, Material m)
        {
            if (m == null)
            {
                return current;
            }
            int q = m.renderQueue;
            if (q <= 0 && m.shader != null)
            {
                q = m.shader.renderQueue;
            }
            return q >= 500 ? Mathf.Max(current, q) : current;
        }

        private static AccessTools.FieldRef<Graphic_Linked, Graphic> subGraphicRef;

        private static AccessTools.FieldRef<Graphic_Random, Graphic[]> subGraphicsRef;

        /// <summary>0 until the field lookups are tried, then 1 when they resolved and -1 when they
        /// failed (the cap is off for the session).</summary>
        private static int fieldsState;

        /// <summary>Whether the cap can draw: the vanilla fields it reads its rock art from
        /// (Graphic_Linked.subGraphic, Graphic_Random.subGraphics) resolve. Looked up on first
        /// use; if the engine renamed either, one error and the cap stays off, and every other
        /// layer builds as usual.</summary>
        internal static bool CapOn => fieldsState > 0 || (fieldsState == 0 && ResolveFields("subGraphic", "subGraphics"));

        private static bool ResolveFields(string linkedField, string randomField)
        {
            try
            {
                subGraphicRef = AccessTools.FieldRefAccess<Graphic_Linked, Graphic>(linkedField);
                subGraphicsRef = AccessTools.FieldRefAccess<Graphic_Random, Graphic[]>(randomField);
                fieldsState = 1;
            }
            catch (Exception e)
            {
                fieldsState = -1;
                Log.Error("[As above, So below] Mountain cap is off for this session: a rock graphic field it reads "
                    + "was not found. Details: " + e);
            }
            return fieldsState > 0;
        }

        /// <summary>The def's live graphic: graphicData.Graphic, rebuilt from the current
        /// graphicData, not the def.graphic field baked at PostLoad. Better Mountains swaps
        /// rockDef.graphicData at startup; the baked field would keep the vanilla atlas.</summary>
        private static Graphic LiveGraphicFor(ThingDef rockDef)
        {
            GraphicData gd = rockDef?.graphicData;
            if (gd != null)
            {
                try
                {
                    Graphic g = gd.Graphic;
                    if (g != null && g != BaseContent.BadGraphic)
                    {
                        return g;
                    }
                }
                catch
                {
                    // fall through to the baked field
                }
            }
            return rockDef?.graphic;
        }

        /// <summary>The rock's atlas base material (the inner graphic of its linked wrapper,
        /// def-tinted). Cached per def and checked against the def's live graphic: Better
        /// Mountains replaces rockDef.graphicData at startup and when its settings change.</summary>
        private static readonly Dictionary<ThingDef, (Graphic graphic, Material mat)> atlasBase =
            new Dictionary<ThingDef, (Graphic, Material)>();

        private static Material AtlasBaseFor(ThingDef rockDef)
        {
            if (rockDef == null || !CapOn)
            {
                return null;
            }
            Graphic current = LiveGraphicFor(rockDef);
            if (atlasBase.TryGetValue(rockDef, out (Graphic graphic, Material mat) entry)
                && entry.graphic == current)
            {
                return entry.mat;
            }
            Material mat = null;
            try
            {
                if (current is Graphic_Linked linked)
                {
                    Graphic inner = subGraphicRef(linked);
                    mat = inner?.MatSingle;
                }
                mat = mat ?? current?.MatSingle;
            }
            catch
            {
                mat = current?.MatSingle;
            }
            atlasBase[rockDef] = (current, mat);
            return mat;
        }

        /// <summary>Variant materials for rocks whose graphic is not a linked atlas (Better
        /// Mountains' Graphic_Random). Same live-graphic check as the atlas cache.</summary>
        private static readonly Dictionary<ThingDef, (Graphic graphic, Material[] mats)> variantMats =
            new Dictionary<ThingDef, (Graphic, Material[])>();

        private static Material[] VariantsFor(ThingDef rockDef)
        {
            if (rockDef == null)
            {
                return null;
            }
            Graphic current = LiveGraphicFor(rockDef);
            if (variantMats.TryGetValue(rockDef, out (Graphic graphic, Material[] mats) entry)
                && entry.graphic == current)
            {
                return entry.mats;
            }
            Material[] mats = null;
            try
            {
                if (current is Graphic_Random random)
                {
                    Graphic[] subs = subGraphicsRef(random);
                    if (subs != null && subs.Length > 0)
                    {
                        List<Material> list = new List<Material>(subs.Length);
                        for (int i = 0; i < subs.Length; i++)
                        {
                            Material m = subs[i]?.MatSingle;
                            if (m != null)
                            {
                                list.Add(m);
                            }
                        }
                        if (list.Count > 0)
                        {
                            mats = list.ToArray();
                        }
                    }
                }
            }
            catch
            {
                mats = null;
            }
            variantMats[rockDef] = (current, mats);
            return mats;
        }

        /// <summary>Deterministic variant pick per cell, stable across regenerations.</summary>
        private static int StableCellIndex(IntVec3 c, int count)
        {
            int h = (c.x * 73856093) ^ (c.z * 19349663);
            h &= int.MaxValue;
            return h % count;
        }

        /// <summary>Queue-forced clone per atlas submaterial or variant material. Never cleared: a
        /// section keeps the clone it was given until it regenerates. The keys are bounded:
        /// MaterialAtlasPool and the rock graphics pool them, 16 atlas tiles per rock plus its
        /// variants.</summary>
        private static readonly Dictionary<Material, Material> queueClones = new Dictionary<Material, Material>();

        internal static Material QueueClone(Material source)
        {
            if (source == null)
            {
                return null;
            }
            if (queueClones.TryGetValue(source, out Material clone))
            {
                return clone;
            }
            clone = new Material(source) { renderQueue = lowQueue + 1 };
            queueClones[source] = clone;
            return clone;
        }

        public SectionLayer_ABMountainCap(Section section) : base(section)
        {
            // Buildings and FogOfWar: a natural rock edifice or fog leaves a cell to vanilla.
            // AB_StackedRim: a change up to two cells away, in this section or the next; see
            // ABStackedRimSignal.
            relevantChangeTypes = (ulong)MapMeshFlagDefOf.Terrain | (ulong)MapMeshFlagDefOf.Buildings
                | (ulong)MapMeshFlagDefOf.FogOfWar | (ulong)ABDefOf.AB_StackedRim;
        }

        public override bool Visible => ABGuard.On(ABGuard.Rendering);

        private readonly bool[] fanCovered = new bool[9];

        /// <summary><see cref="IsDropSide"/> for the section and two cells around it, filled once per
        /// regeneration.</summary>
        private bool[] drops;

        private CellRect dropRect;

        private void FillDrops(Map map)
        {
            dropRect = section.CellRect.ExpandedBy(2);
            int size = dropRect.Width * dropRect.Height;
            if (drops == null || drops.Length < size)
            {
                drops = new bool[size];
            }
            int i = 0;
            for (int z = dropRect.minZ; z <= dropRect.maxZ; z++)
            {
                for (int x = dropRect.minX; x <= dropRect.maxX; x++)
                {
                    drops[i++] = IsDropSide(map, new IntVec3(x, 0, z));
                }
            }
        }

        private bool DropAt(Map map, IntVec3 c)
        {
            return dropRect.Contains(c)
                ? drops[(c.z - dropRect.minZ) * dropRect.Width + (c.x - dropRect.minX)]
                : IsDropSide(map, c);
        }

        public override void Regenerate()
        {
            ClearSubMeshes(MeshParts.All);
            Map map = section.map;
            if (!ABGuard.On(ABGuard.Rendering) || !CapOn)
            {
                return;
            }

            try
            {
                EnsureQueue();
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded)
                {
                    return;
                }
                float y = Altitude;
                bool emitted = false;
                FillDrops(map);
                var drops = new CachedDrops(this, map);
                bool clearCorners = ABStacked.UseStackedTerrain;
                foreach (IntVec3 cell in section.CellRect)
                {
                    CapCell kind = Classify(map, bands, cell, drops, out RimSurface surface, out int mask, out ThingDef rock, out Material atlas);
                    if (kind == CapCell.None)
                    {
                        continue;
                    }
                    if (kind == CapCell.Interior)
                    {
                        // Away from any drop: vanilla draws the cell; the rim's rock fades onto it.
                        emitted |= EmitRimRockFade(map, bands, cell, y);
                        continue;
                    }
                    if (kind == CapCell.Variant)
                    {
                        // Variant rock (Better Mountains): its own per-cell sprite carries the edge.
                        // No clear square: the solid pass covers the cell as before.
                        if (surface == RimSurface.Mass)
                        {
                            emitted |= EmitVariantTile(map, rock, LiveGraphicFor(rock), cell, y);
                        }
                        continue;
                    }

                    // An atlas rim cell: cleared, then the atlas edge tile for this cell's open
                    // sides, its flat interior the rim colour, whatever the cell's surface.
                    bool n = (mask & 1) != 0, e = (mask & 2) != 0, s = (mask & 4) != 0, w = (mask & 8) != 0;
                    if (clearCorners)
                        AddQuad(GetSubMesh(ClearMat), cell.x, cell.z, cell.x + 1, cell.z + 1, y);
                    emitted = true;
                    Material tile = QueueClone(MaterialAtlasPool.SubMaterialFromAtlas(atlas, (LinkDirections)mask));
                    if (tile == null)
                    {
                        continue;
                    }
                    bool nw = !DropAt(map, cell + IntVec3.North + IntVec3.West);
                    bool ne = !DropAt(map, cell + IntVec3.North + IntVec3.East);
                    bool sw = !DropAt(map, cell + IntVec3.South + IntVec3.West);
                    bool se = !DropAt(map, cell + IntVec3.South + IntVec3.East);
                    LayerSubMesh tileMesh = GetSubMesh(tile);
                    AddQuad(tileMesh, cell.x, cell.z, cell.x + 1, cell.z + 1, y);
                    emitted = true;
                    AddCornerFillers(tileMesh, map, cell, y, n, e, s, w, nw, ne, sw, se);
                    emitted |= EmitRimPollution(map, cell, y, rock, n, e, s, w, nw, ne, sw, se);
                }

                if (emitted)
                {
                    FinalizeMesh(MeshParts.All);
                }
            }
            catch (Exception e)
            {
                ABGuard.Disable(ABGuard.Rendering, e, "mountain cap layer");
            }
        }

        /// <summary>The cap's lowest render queue, over the terrain a rim stands on; the cap draws
        /// in LowQueue .. + 3, under vanilla's snow and sand.</summary>
        internal static int LowQueue
        {
            get
            {
                EnsureQueue();
                return lowQueue;
            }
        }

        /// <summary>
        /// True on the cells <see cref="Regenerate"/> draws an edge tile on: an unfogged, solid
        /// upper-floor cell with no natural rock edifice that is mass or natural ground or a
        /// mined floor, at a drop, whose rock has an atlas (or mass, for variant rock). Laid
        /// floors are left to vanilla. The rim's fade and its pollution read it.
        /// </summary>
        internal static bool CapDrawsOn(Map map, ABBandMap bands, IntVec3 cell)
        {
            CapCell kind = Classify(map, bands, cell, new LiveDrops(map), out RimSurface surface, out _, out _, out _);
            return kind == CapCell.Atlas || (kind == CapCell.Variant && surface == RimSurface.Mass);
        }

        /// <summary>What the cap makes of a cell (<see cref="Classify"/>).</summary>
        internal enum CapCell
        {
            /// <summary>Not a cell the cap reads (<see cref="CapSurfaceAt"/> is false).</summary>
            None,
            /// <summary>No drop on any side: the rim's rock fade only.</summary>
            Interior,
            /// <summary>At a drop, in rock with no atlas (Better Mountains): the variant sprite
            /// on mass, nothing on ground.</summary>
            Variant,
            /// <summary>At a drop, in atlas rock: cleared, then the atlas edge tile.</summary>
            Atlas,
        }

        /// <summary>Where a cell's neighbours are drops (<see cref="IsDropSide"/>).</summary>
        internal interface IDrops
        {
            bool At(IntVec3 c);
        }

        /// <summary><see cref="IsDropSide"/>, read from the map.</summary>
        internal readonly struct LiveDrops : IDrops
        {
            private readonly Map map;

            public LiveDrops(Map map)
            {
                this.map = map;
            }

            public bool At(IntVec3 c) => IsDropSide(map, c);
        }

        /// <summary><see cref="IsDropSide"/>, from the layer's per-regeneration cache.</summary>
        private readonly struct CachedDrops : IDrops
        {
            private readonly SectionLayer_ABMountainCap layer;
            private readonly Map map;

            public CachedDrops(SectionLayer_ABMountainCap layer, Map map)
            {
                this.layer = layer;
                this.map = map;
            }

            public bool At(IntVec3 c) => layer.DropAt(map, c);
        }

        /// <summary>
        /// The one decision of what the cap draws on a cell, run by the cap (with its cached
        /// drops), the stacked solid pass and lower-floor reach (<see cref="IsAtlasRimCell"/>).
        /// <paramref name="mask"/> has a bit per linked side (N 1, E 2, S 4, W 8); rock and
        /// atlas are set for <see cref="CapCell.Variant"/> and <see cref="CapCell.Atlas"/>.
        /// </summary>
        internal static CapCell Classify<T>(Map map, ABBandMap bands, IntVec3 cell, T drops,
            out RimSurface surface, out int mask, out ThingDef rock, out Material atlas) where T : struct, IDrops
        {
            mask = 0;
            rock = null;
            atlas = null;
            if (!CapOn)
            {
                surface = default;
                return CapCell.None;
            }
            if (!CapSurfaceAt(map, bands, cell, out surface))
            {
                return CapCell.None;
            }
            mask = (drops.At(cell + IntVec3.North) ? 0 : 1) | (drops.At(cell + IntVec3.East) ? 0 : 2)
                | (drops.At(cell + IntVec3.South) ? 0 : 4) | (drops.At(cell + IntVec3.West) ? 0 : 8);
            if (mask == 15)
            {
                return CapCell.Interior;
            }
            rock = CapRockAt(map, cell);
            atlas = AtlasOf(rock);
            return atlas == null ? CapCell.Variant : CapCell.Atlas;
        }

        /// <summary>A cell the cap reads: mass, natural ground or a mined floor on an upper floor,
        /// unfogged and with no natural rock edifice. Not a laid floor or a built rooftop.</summary>
        internal static bool CapSurfaceAt(Map map, ABBandMap bands, IntVec3 cell, out RimSurface surface)
        {
            surface = RimSurface.None;
            if (!cell.InBounds(map) || bands.BandOf(cell) <= bands.surfaceBand || bands.InGutter(cell))
            {
                return false;
            }
            TerrainGrid grid = map.terrainGrid;
            TerrainDef top = grid.TerrainAt(cell);
            if (ABBands.SeesThrough(top))
            {
                return false;
            }
            surface = SurfaceOf(grid, cell, top);
            return surface != RimSurface.None && surface != RimSurface.Floor
                && !IsNaturalRock(cell.GetEdifice(map)) && !map.fogGrid.IsFogged(cell);
        }

        /// <summary>True when the rock the cap draws on <paramref name="cell"/> (<see cref="CapRockAt"/>)
        /// has a linked atlas, so a rim there is an atlas edge tile. False for variant rock
        /// (Better Mountains).</summary>
        internal static bool HasAtlasRock(Map map, IntVec3 cell)
        {
            return AtlasOf(CapRockAt(map, cell)) != null;
        }

        /// <summary>The rock's atlas when its live graphic is linked; null for variant rock.</summary>
        private static Material AtlasOf(ThingDef rock)
        {
            return LiveGraphicFor(rock) is Graphic_Linked ? AtlasBaseFor(rock) : null;
        }

        /// <summary>
        /// True on the cells <see cref="Regenerate"/> draws an atlas edge tile on, and clears
        /// first (<see cref="CapCell.Atlas"/>). SectionLayer_ABStackedSolid leaves these cells
        /// out, so the cleared corners keep no coverage, and lower-floor reach
        /// (ABStackedReach) takes them in, so the floor below is drawn under them.
        /// </summary>
        internal static bool IsAtlasRimCell(Map map, ABBandMap bands, IntVec3 cell)
        {
            return Classify(map, bands, cell, new LiveDrops(map), out _, out _, out _, out _) == CapCell.Atlas;
        }

        private static Material clearMat;

        private static float clearShade;

        /// <summary>
        /// Clears a cell under its atlas edge tile, at <see cref="LowQueue"/>: over the cell's own
        /// terrain, under the tile. AB_ClearCorner keeps the destination as it is; inside stacked
        /// compositing's scope the pipeline patch gives the material, by name, a blend that
        /// writes its colour, (0,0,0,<see cref="SetClearShade"/>), so the floor below shows
        /// through the tile's corners. Outside the scope it draws nothing and the corners show
        /// the cell's terrain.
        /// </summary>
        internal static Material ClearMat => clearMat ?? (clearMat =
            new Material(DefDatabase<ShaderDef>.GetNamed(ABStacked.ClearCornerShaderName).Shader)
            {
                name = ABStackedWaylith.ClearCornerMaterialName,
                renderQueue = LowQueue,
                color = new Color(0f, 0f, 0f, clearShade),
            });

        /// <summary>The coverage the clear leaves: the drop shadow's strength at the foot of a
        /// solid cell while the drop shadow draws, so the cleared corners are as dark as the
        /// open cell beside them; 0 when it doesn't.</summary>
        internal static void SetClearShade(float alpha)
        {
            if (alpha == clearShade)
            {
                return;
            }
            clearShade = alpha;
            if (clearMat != null)
            {
                clearMat.color = new Color(0f, 0f, 0f, alpha);
            }
        }

        /// <summary>What a solid upper-floor cell is to the cap.</summary>
        internal enum RimSurface
        {
            /// <summary>Not drawn: a built rooftop, or a floor on one.</summary>
            None,
            /// <summary>Mountain top or the thin rock rooftop: a rock lip at a drop.</summary>
            Mass,
            /// <summary>Natural plateau ground or a mined floor: a rock lip at a drop.</summary>
            Ground,
            /// <summary>A floor laid on mass or natural ground. The cap leaves it to vanilla: at a
            /// drop it shows as a full square, a balcony. It still links the rock beside it.</summary>
            Floor,
        }

        internal static RimSurface SurfaceOf(TerrainGrid grid, IntVec3 c, TerrainDef top)
        {
            if (IsCapMassTerrain(top))
            {
                return RimSurface.Mass;
            }
            TerrainDef under = grid.UnderTerrainAt(c);
            if (under != null)
            {
                return IsCapMassTerrain(under) || IsNaturalGround(under) || IsMinedFloor(under) ? RimSurface.Floor : RimSurface.None;
            }
            return IsNaturalGround(top) || IsMinedFloor(top) ? RimSurface.Ground : RimSurface.None;
        }

        /// <summary>A rock's mining leave-terrain (rough-hewn stone): vanilla draws it, and the
        /// cap treats it as ground, with a rock lip at a drop.</summary>
        internal static bool IsMinedFloor(TerrainDef t)
        {
            return t != null && ABMinedRockLookup.TryGetMinedRockDef(t, out _);
        }

        /// <summary>A mountain top or a thin rock rooftop (#68), of any rock.</summary>
        internal static bool IsCapMassTerrain(TerrainDef t)
        {
            return ABRockTops.IsMountainTop(t) || ABRockTops.IsThinRockRooftop(t);
        }

        /// <summary>
        /// The rock the cap draws <paramref name="c"/> in: a per-rock top's rock, or the rock of
        /// a natural or mined stone floor; for other ground, the rock of the first per-rock top
        /// among its eight neighbours (GenAdj.AdjacentCells order); else the map's default
        /// rock. Read from this floor only.
        /// </summary>
        internal static ThingDef CapRockAt(Map map, IntVec3 c)
        {
            TerrainGrid grid = map.terrainGrid;
            TerrainDef t = grid.TerrainAt(c);
            ThingDef rock = ABRockTops.RockOf(t) ?? ABRockTops.RockOfFloor(t);
            if (rock != null || IsCapMassTerrain(t))
            {
                return rock ?? ABRockTops.DefaultRock(map);
            }
            IntVec3[] adj = GenAdj.AdjacentCells;
            for (int i = 0; i < adj.Length; i++)
            {
                IntVec3 n = c + adj[i];
                if (n.InBounds(map) && (rock = ABRockTops.RockOf(grid.TerrainAt(n))) != null)
                {
                    return rock;
                }
            }
            return ABRockTops.DefaultRock(map);
        }

        /// <summary>Natural plateau ground: soil, gravel, the biome's soils, sand and the rocks'
        /// rough terrain (natural and not hard-edged). Not water, not the built rooftop, and not
        /// built floors, which are hard-edged.</summary>
        private static bool IsNaturalGround(TerrainDef t)
        {
            if (t == null || t.dontRender || t.IsWater || t == ABDefOf.AB_RoofSurface)
            {
                return false;
            }
            if (t == TerrainDefOf.Soil || t == TerrainDefOf.Gravel)
            {
                return true;
            }
            if (t.edgeType == TerrainDef.TerrainEdgeType.Hard)
            {
                return false;
            }
            return t.natural || t.fertility > 0f;
        }

        private static bool IsNaturalRock(Building b)
        {
            return b != null && (b.def.mineable || (b.def.building != null && b.def.building.isNaturalRock));
        }

        /// <summary>A solid cell of the floor (<see cref="ABBands.IsSolid"/>), on the map.</summary>
        internal static bool IsSolidCell(Map map, IntVec3 c)
        {
            ABBandMap bands;
            return c.InBounds(map) && (bands = ABBands.CompOf(map)) != null && ABBands.IsSolid(bands, map.terrainGrid, c);
        }

        /// <summary>True when a solid cell beside <paramref name="n"/> stands at a drop on that
        /// side: <paramref name="n"/> is see-through or a gutter row (the end of the floor).
        /// Off the map is not a drop: vanilla rock links to the map edge, so a mountain runs
        /// off it without a lip.</summary>
        internal static bool IsDropSide(Map map, IntVec3 n)
        {
            return n.InBounds(map) && !IsSolidCell(map, n);
        }

        private bool EmitVariantTile(Map map, ThingDef rock, Graphic graphic, IntVec3 cell, float y)
        {
            Material[] variants = VariantsFor(rock);
            if (variants == null)
            {
                return false;
            }
            Material material = QueueClone(variants[StableCellIndex(cell, variants.Length)]);
            if (material == null)
            {
                return false;
            }
            Vector2 size = graphic?.drawSize ?? Vector2.one;
            float halfX = Mathf.Max(size.x, 1f) * 0.5f;
            float halfZ = Mathf.Max(size.y, 1f) * 0.5f;
            AddQuad(GetSubMesh(material), cell.x + 0.5f - halfX, cell.z + 0.5f - halfZ,
                cell.x + 0.5f + halfX, cell.z + 0.5f + halfZ, y);
            return true;
        }

        /// <summary>Linked, for the atlas mask: off the map (vanilla's MapEdge link) or any solid
        /// cell of the floor - mass, rooftops, plateau ground and laid floors (#19). Only a drop -
        /// a see-through cell or a gutter row - is unlinked.</summary>
        internal static bool Linked(Map map, IntVec3 c)
        {
            return !IsDropSide(map, c);
        }

        /// <summary>The neighbour each slot of the rim fade's scratch arrays samples, in
        /// <see cref="ABNineFan.Cover"/>'s argument order.</summary>
        private static readonly IntVec3[] FadeOffsets =
        {
            IntVec3.North, IntVec3.South, IntVec3.East, IntVec3.West,
            IntVec3.South + IntVec3.West, IntVec3.North + IntVec3.West,
            IntVec3.North + IntVec3.East, IntVec3.South + IntVec3.East,
        };

        /// <summary>A cell the cap draws an edge tile on.</summary>
        private static bool IsRimTileCell(Map map, ABBandMap bands, IntVec3 c)
        {
            return CapDrawsOn(map, bands, c);
        }

        /// <summary>Per rock: the rim's rock fade, clean and polluted, and the pollution over a
        /// rim tile's flat interior.</summary>
        private struct FlatRock
        {
            public Material fade;
            public Material fadePolluted;
            public Material rimPolluted;
        }

        /// <summary>Per rock and atlas, so swapping a rock's graphic back reuses its first set.</summary>
        private static readonly Dictionary<(ThingDef, Material), FlatRock> flatRocks = new Dictionary<(ThingDef, Material), FlatRock>();

        /// <summary>The flat rock of a linked (atlas) rock: a solid texture in the colour of the
        /// atlas's fully linked tile, the flat interior of the rim tile, on vanilla's
        /// TerrainFadeRough shader. False for rock without an atlas (Better Mountains variants).
        /// Called during regeneration, after <see cref="EnsureQueue"/>.</summary>
        private static bool TryFlatRock(ThingDef rock, out FlatRock flat)
        {
            flat = default;
            if (rock == null || !(LiveGraphicFor(rock) is Graphic_Linked))
            {
                return false;
            }
            Material atlas = AtlasBaseFor(rock);
            if (atlas == null)
            {
                return false;
            }
            if (flatRocks.TryGetValue((rock, atlas), out flat))
            {
                return true;
            }
            // New, or the rock's graphic was swapped to a new atlas (Better Mountains settings).
            // The old set is kept: meshes not yet regenerated still draw with it.
            Color top = AtlasTopColor(atlas);
            Texture2D tex = new Texture2D(4, 4, TextureFormat.RGBA32, false) { name = "AB_FlatRock_" + rock.defName };
            Color[] px = new Color[16];
            for (int i = 0; i < px.Length; i++)
            {
                px[i] = top;
            }
            tex.SetPixels(px);
            tex.Apply(false, true);
            flat = new FlatRock
            {
                fade = new Material(ShaderDatabase.TerrainFadeRough) { name = "AB_FlatRockFade_" + rock.defName, mainTexture = tex },
            };
            // Vanilla's rough stone fade: its alpha-add noise texture makes the edge ragged.
            flat.fade.SetTexture(ShaderPropertyIDs.AlphaAddTex, TexGame.AlphaAddTex);
            flat.fade.renderQueue = lowQueue + 3;
            Material polluted = PollutedFlatRock(rock, tex);
            if (polluted != null)
            {
                polluted.SetTexture(ShaderPropertyIDs.AlphaAddTex, TexGame.AlphaAddTex);
                flat.rimPolluted = new Material(polluted) { name = "AB_FlatRockRimPolluted_" + rock.defName, renderQueue = lowQueue + 2 };
                polluted.name = "AB_FlatRockFadePolluted_" + rock.defName;
                polluted.renderQueue = lowQueue + 3;
                flat.fadePolluted = polluted;
            }
            flatRocks[(rock, atlas)] = flat;
            return true;
        }

        /// <summary>The flat rock with vanilla's stone pollution overlay, built as vanilla builds a
        /// rough stone floor's polluted material (TerrainDef.PostLoad with the settings of
        /// TerrainDefGenerator_Stone): TerrainFadeRoughLinearAdd with the rough stone pollution
        /// overlay, on the flat colour in place of the polluted rough texture. Null without
        /// Biotech.</summary>
        private static Material PollutedFlatRock(ThingDef rock, Texture2D tex)
        {
            if (!ModsConfig.BiotechActive)
            {
                return null;
            }
            Material m = new Material(ShaderTypeDefOf.TerrainFadeRoughLinearAdd.Shader) { mainTexture = tex };
            m.SetTexture(ShaderPropertyIDs.BurnTex, ContentFinder<Texture2D>.Get("Terrain/Surfaces/RoughStonePollutionOverlay"));
            m.SetColor(ShaderPropertyIDs.BurnColor, Color.white);
            m.SetVector(ShaderPropertyIDs.BurnScale, Vector2.one);
            m.SetVector(ShaderPropertyIDs.ScrollSpeed, Vector2.zero);
            m.SetColor(ShaderPropertyIDs.PollutionTintColor, Color.white);
            m.SetFloat(ShaderPropertyIDs.IsPolluted, 1f);
            return m;
        }

        /// <summary>Vanilla's rule for drawing a cell's terrain polluted (SectionLayer_Terrain):
        /// polluted, under 0.4 snow and sand, and not hidden by the gravship controller.</summary>
        internal static bool DrawsPolluted(Map map, IntVec3 c)
        {
            return ModsConfig.BiotechActive && c.InBounds(map) && c.IsPolluted(map)
                && map.snowGrid.GetDepth(c) < 0.4f && c.GetSandDepth(map) < 0.4f
                && !WorldComponent_GravshipController.DisableDrawingPollution;
        }

        /// <summary>The tinted colour at the middle of the atlas's fully linked tile (LinkDirections
        /// 15, the top right of its 4 by 4 tiles), read back through a render texture since atlas
        /// textures are not CPU readable.</summary>
        private static Color AtlasTopColor(Material atlas)
        {
            Color tint = atlas.color;
            Texture source = atlas.mainTexture;
            if (source == null)
            {
                return new Color(tint.r, tint.g, tint.b, 1f);
            }
            const int Size = 64;
            RenderTexture rt = RenderTexture.GetTemporary(Size, Size, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            RenderTexture previous = RenderTexture.active;
            Texture2D read = new Texture2D(4, 4, TextureFormat.RGBA32, false);
            try
            {
                // uv 0.84375 .. 0.90625 around the middle of tile 15 (0.875), scaled to fill the
                // target; the centre 4 by 4 pixels are averaged.
                Graphics.Blit(source, rt, new Vector2(0.0625f, 0.0625f), new Vector2(0.84375f, 0.84375f));
                RenderTexture.active = rt;
                read.ReadPixels(new Rect(Size / 2 - 2, Size / 2 - 2, 4, 4), 0, 0, false);
                read.Apply(false);
                Color sum = Color.clear;
                foreach (Color c in read.GetPixels())
                {
                    sum += c;
                }
                sum /= 16f;
                return new Color(sum.r * tint.r, sum.g * tint.g, sum.b * tint.b, 1f);
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(rt);
                UnityEngine.Object.Destroy(read);
            }
        }

        [ThreadStatic]
        private static bool[] rimNeighbours, rimNeighboursPolluted, rimGroup;

        [ThreadStatic]
        private static ThingDef[] rimNeighbourRocks;

        /// <summary>Fades sit this far above the tile quads: the atlas family depth-writes, so a
        /// fade must win the depth test outright.</summary>
        private const float FadeAltBias = 0.05f;

        /// <summary>
        /// The inner edge of the rim: on an interior mass or ground cell beside a rim tile, the
        /// tile's flat rock fades in on vanilla's terrain edge fan, as rough stone fades onto
        /// soil at a vanilla mountain foot. Each rim tile brings its own rock, clean or polluted
        /// as it draws, on vanilla's TerrainFadeRough noise, which makes the edge ragged.
        /// </summary>
        private bool EmitRimRockFade(Map map, ABBandMap bands, IntVec3 c, float y)
        {
            // A rim tile beside c needs a drop beside it, so within two cells of c.
            bool near = false;
            for (int dx = -2; dx <= 2 && !near; dx++)
            {
                for (int dz = -2; dz <= 2 && !near; dz++)
                {
                    near = DropAt(map, new IntVec3(c.x + dx, 0, c.z + dz));
                }
            }
            if (!near)
            {
                return false;
            }
            bool[] rim = rimNeighbours ?? (rimNeighbours = new bool[8]);
            bool[] polluted = rimNeighboursPolluted ?? (rimNeighboursPolluted = new bool[8]);
            bool[] group = rimGroup ?? (rimGroup = new bool[8]);
            ThingDef[] rocks = rimNeighbourRocks ?? (rimNeighbourRocks = new ThingDef[8]);
            bool any = false;
            for (int k = 0; k < 8; k++)
            {
                IntVec3 n = c + FadeOffsets[k];
                rim[k] = (DropAt(map, n + IntVec3.North) || DropAt(map, n + IntVec3.East) || DropAt(map, n + IntVec3.South)
                    || DropAt(map, n + IntVec3.West)) && IsRimTileCell(map, bands, n);
                rocks[k] = null;
                polluted[k] = false;
                if (!rim[k])
                {
                    continue;
                }
                rocks[k] = CapRockAt(map, n);
                if (!TryFlatRock(rocks[k], out FlatRock flat))
                {
                    rim[k] = false;
                    continue;
                }
                // A rock with no polluted variant fades in clean.
                polluted[k] = flat.fadePolluted != null && DrawsPolluted(map, n);
                any = true;
            }
            if (!any)
            {
                return false;
            }
            // One pie per rock and pollution state among the rim tiles.
            for (int k = 0; k < 8; k++)
            {
                if (!rim[k])
                {
                    continue;
                }
                ThingDef rock = rocks[k];
                bool dirty = polluted[k];
                for (int j = 0; j < 8; j++)
                {
                    group[j] = rim[j] && rocks[j] == rock && polluted[j] == dirty;
                    if (group[j])
                    {
                        rim[j] = false;
                    }
                }
                TryFlatRock(rock, out FlatRock flat);
                ABNineFan.Cover(fanCovered, group[0], group[1], group[2], group[3], group[4], group[5], group[6], group[7]);
                ABNineFan.AddPie(GetSubMesh(dirty ? flat.fadePolluted : flat.fade),
                    c.x, c.z, y + FadeAltBias, fanCovered, White, ClearWhite);
            }
            return true;
        }

        // How far the rock's atlas art (outline, and the lip on the south) reaches in from an open
        // side, in cells, and the width of the fade inside it.
        private const float RimArtInset = 0.25f;
        private const float RimArtInsetSouth = 0.55f;
        private const float RimPollutionFade = 0.15f;

        [ThreadStatic]
        private static List<float> rimLinesX, rimLinesZ;

        [ThreadStatic]
        private static bool[] rimPollutionFrom;

        // Vanilla's terrain edge fan in SectionLayer_Terrain's order: S mid, SW, W mid, NW, N mid,
        // NE, E mid, SE, as cell fractions. The centre (0.5, 0.5) is always clear.
        private static readonly Vector2[] PiePoints =
        {
            new Vector2(0.5f, 0f), new Vector2(0f, 0f), new Vector2(0f, 0.5f), new Vector2(0f, 1f),
            new Vector2(0.5f, 1f), new Vector2(1f, 1f), new Vector2(1f, 0.5f), new Vector2(1f, 0f),
        };

        /// <summary>
        /// Vanilla's stone pollution over a rim tile's flat interior, in the polluted flat rock
        /// (<see cref="FlatRock.rimPolluted"/>), drawn at <paramref name="c"/>.
        ///
        /// On a polluted cell it covers the whole interior. On a clean one, polluted neighbours
        /// fade onto it as vanilla fades polluted terrain onto clean terrain: SectionLayer_Terrain's
        /// coverage on its edge fan, opaque at the polluted side, clear at the centre.
        ///
        /// Either way it is masked to the tile's flat interior: it stops short of each open
        /// side's outline and lip, and of a corner's rounded notch where both sides link but the
        /// diagonal does not (no corner filler), fading out over <see cref="RimPollutionFade"/>.
        /// The mask is sampled on a grid through every inset line and the cell's midlines, and
        /// each grid square is a four-triangle fan around its centre, so every corner fades the
        /// same way.
        /// </summary>
        private bool EmitRimPollution(Map map, IntVec3 c, float y, ThingDef rock,
            bool n, bool e, bool s, bool w, bool nw, bool ne, bool sw, bool se)
        {
            if (!ModsConfig.BiotechActive || !TryFlatRock(rock, out FlatRock flat) || flat.rimPolluted == null)
            {
                return false;
            }
            bool polluted = DrawsPolluted(map, c);
            bool[] from = rimPollutionFrom ?? (rimPollutionFrom = new bool[8]);
            if (!polluted)
            {
                ABBandMap bands = ABBands.CompOf(map);
                bool any = false;
                for (int k = 0; k < 8; k++)
                {
                    from[k] = false;
                }
                for (int k = 0; k < 8; k++)
                {
                    if (!PollutesNeighbours(map, bands, c + GenAdj.AdjacentCellsAroundBottom[k]))
                    {
                        continue;
                    }
                    any = true;
                    from[k] = true;
                    if (k % 2 == 0)
                    {
                        from[(k + 7) % 8] = true;
                        from[(k + 1) % 8] = true;
                    }
                }
                if (!any)
                {
                    return false;
                }
            }
            bool notchSW = s && w && !sw, notchNW = n && w && !nw, notchNE = n && e && !ne, notchSE = s && e && !se;

            List<float> xs = rimLinesX ?? (rimLinesX = new List<float>(8));
            List<float> zs = rimLinesZ ?? (rimLinesZ = new List<float>(8));
            xs.Clear();
            zs.Clear();
            xs.Add(0f); xs.Add(0.5f); xs.Add(1f);
            zs.Add(0f); zs.Add(0.5f); zs.Add(1f);
            void Near(List<float> lines, float inset)
            {
                lines.Add(inset);
                lines.Add(inset + RimPollutionFade);
            }
            void Far(List<float> lines, float inset)
            {
                lines.Add(1f - inset);
                lines.Add(1f - inset - RimPollutionFade);
            }
            if (!w || notchSW || notchNW) Near(xs, RimArtInset);
            if (!e || notchNE || notchSE) Far(xs, RimArtInset);
            if (!s) Near(zs, RimArtInsetSouth);
            if (notchSW || notchSE) Near(zs, RimArtInset);
            if (!n || notchNW || notchNE) Far(zs, RimArtInset);
            SortLines(xs);
            SortLines(zs);

            float Ramp(float d, float inset) => Mathf.Clamp01((d - inset) / RimPollutionFade);
            float Alpha(float u, float v)
            {
                float m = 1f;
                if (!w) m = Mathf.Min(m, Ramp(u, RimArtInset));
                if (!e) m = Mathf.Min(m, Ramp(1f - u, RimArtInset));
                if (!s) m = Mathf.Min(m, Ramp(v, RimArtInsetSouth));
                if (!n) m = Mathf.Min(m, Ramp(1f - v, RimArtInset));
                if (notchSW) m = Mathf.Min(m, Ramp(Mathf.Max(u, v), RimArtInset));
                if (notchNW) m = Mathf.Min(m, Ramp(Mathf.Max(u, 1f - v), RimArtInset));
                if (notchNE) m = Mathf.Min(m, Ramp(Mathf.Max(1f - u, 1f - v), RimArtInset));
                if (notchSE) m = Mathf.Min(m, Ramp(Mathf.Max(1f - u, v), RimArtInset));
                return m <= 0f || polluted ? m : m * PieAlpha(from, u, v);
            }

            LayerSubMesh sub = GetSubMesh(flat.rimPolluted);
            // Lifted like the fades: the tile under it writes depth at y.
            float vy = y + FadeAltBias;
            int cols = xs.Count, rows = zs.Count;
            int v0 = sub.verts.Count, c0 = sub.colors.Count;
            for (int i = 0; i < cols; i++)
            {
                for (int j = 0; j < rows; j++)
                {
                    sub.verts.Add(new Vector3(c.x + xs[i], vy, c.z + zs[j]));
                    sub.colors.Add(AlphaColor(Alpha(xs[i], zs[j])));
                }
            }
            bool drew = false;
            for (int i = 0; i + 1 < cols; i++)
            {
                for (int j = 0; j + 1 < rows; j++)
                {
                    int a = v0 + i * rows + j, b = a + 1, d = a + rows, f = d + 1;
                    if (sub.colors[a].a == 0 && sub.colors[b].a == 0 && sub.colors[d].a == 0 && sub.colors[f].a == 0)
                    {
                        float cu = (xs[i] + xs[i + 1]) * 0.5f, cv = (zs[j] + zs[j + 1]) * 0.5f;
                        if (Alpha(cu, cv) <= 0f)
                        {
                            continue;
                        }
                    }
                    float mu = (xs[i] + xs[i + 1]) * 0.5f, mv = (zs[j] + zs[j + 1]) * 0.5f;
                    int m = sub.verts.Count;
                    sub.verts.Add(new Vector3(c.x + mu, vy, c.z + mv));
                    sub.colors.Add(AlphaColor(Alpha(mu, mv)));
                    // A fan around the square's centre: SW, NW, NE, SE.
                    sub.tris.Add(a); sub.tris.Add(b); sub.tris.Add(m);
                    sub.tris.Add(b); sub.tris.Add(f); sub.tris.Add(m);
                    sub.tris.Add(f); sub.tris.Add(d); sub.tris.Add(m);
                    sub.tris.Add(d); sub.tris.Add(a); sub.tris.Add(m);
                    drew = true;
                }
            }
            if (!drew)
            {
                // Nothing survived the mask: drop this cell's grid, or the submesh keeps vertices with no triangles.
                sub.verts.RemoveRange(v0, sub.verts.Count - v0);
                sub.colors.RemoveRange(c0, sub.colors.Count - c0);
            }
            return drew;
        }

        private static Color32 AlphaColor(float a) => new Color32(255, 255, 255, (byte)Mathf.RoundToInt(Mathf.Clamp01(a) * 255f));

        /// <summary>Clamps to the cell, sorts, and drops near-duplicates. Inset lines from
        /// opposite sides that cross (a one-cell ridge) simply interleave; the mask, not the
        /// line order, decides the alpha, so nothing inverts.</summary>
        private static void SortLines(List<float> lines)
        {
            for (int i = 0; i < lines.Count; i++)
            {
                lines[i] = Mathf.Clamp01(lines[i]);
            }
            lines.Sort();
            for (int i = lines.Count - 1; i > 0; i--)
            {
                if (lines[i] - lines[i - 1] < 0.001f)
                {
                    lines.RemoveAt(i);
                }
            }
        }

        /// <summary>Alpha at (u, v) of vanilla's terrain edge fan with the given perimeter
        /// coverage (SectionLayer_Terrain's order), linear across each of its eight triangles,
        /// which all meet the clear centre.</summary>
        private static float PieAlpha(bool[] covered, float u, float v)
        {
            Vector2 p = new Vector2(u, v), centre = new Vector2(0.5f, 0.5f);
            for (int k = 0; k < 8; k++)
            {
                Vector2 a = PiePoints[k], b = PiePoints[(k + 1) % 8];
                float den = (b.y - centre.y) * (a.x - centre.x) + (centre.x - b.x) * (a.y - centre.y);
                float la = ((b.y - centre.y) * (p.x - centre.x) + (centre.x - b.x) * (p.y - centre.y)) / den;
                float lb = ((centre.y - a.y) * (p.x - centre.x) + (a.x - centre.x) * (p.y - centre.y)) / den;
                if (la >= -0.0001f && lb >= -0.0001f && la + lb <= 1.0001f)
                {
                    return (covered[k] ? la : 0f) + (covered[(k + 1) % 8] ? lb : 0f);
                }
            }
            return 0f;
        }

        /// <summary>A neighbour whose pollution fades onto a clean rim tile: drawn polluted, mass or
        /// a rim tile, and not fogged or under a floor-covering edifice (vanilla's Underwall).</summary>
        private static bool PollutesNeighbours(Map map, ABBandMap bands, IntVec3 n)
        {
            if (!DrawsPolluted(map, n) || map.fogGrid.IsFogged(n))
            {
                return false;
            }
            Building edifice = n.GetEdifice(map);
            if (edifice != null && edifice.def.coversFloor)
            {
                return false;
            }
            return IsCapMassTerrain(map.terrainGrid.TerrainAt(n)) || (bands != null && IsRimTileCell(map, bands, n));
        }

        /// <summary>Vanilla's corner fillers for an edge tile: one at each corner whose sides
        /// and diagonal are linked, filling the atlas tile's rounded-away corner.</summary>
        private static void AddCornerFillers(LayerSubMesh tileMesh, Map map, IntVec3 at, float y,
            bool n, bool e, bool s, bool w, bool nw, bool ne, bool sw, bool se)
        {
            if (sw && s && w)
            {
                AddCornerFiller(tileMesh, map, at, -1, -1, y);
            }
            if (nw && n && w)
            {
                AddCornerFiller(tileMesh, map, at, -1, 1, y);
            }
            if (ne && n && e)
            {
                AddCornerFiller(tileMesh, map, at, 1, 1, y);
            }
            if (se && s && e)
            {
                AddCornerFiller(tileMesh, map, at, 1, -1, y);
            }
        }

        /// <summary>A cell that continues the mass: natural rock (a wall) or an open mountain top
        /// or thin rock rooftop. Read by the dev rock-edge probe.</summary>
        internal static bool IsMassCell(Map map, TerrainGrid grid, IntVec3 c)
        {
            return IsNaturalRock(map.edificeGrid[c]) || IsCapMassTerrain(grid.TerrainAt(c));
        }

        /// <summary>Fillers sit this far above the tile quads: the atlas family depth-writes
        /// (cutout), so the bias draws them over the tiles.</summary>
        private const float FillerAltBias = 0.03f;

        /// <summary>One of vanilla's corner fillers (Graphic_LinkedCornerFiller): the quarter-cell
        /// square at the corner dx, dz (+-1 each), shifted 0.09 north as vanilla does, and
        /// stretched 0.09 further south on a south corner so it meets the lip. Off-map diagonals
        /// shift the quad a full cell outward at five times the size, vanilla's map-edge rule, so
        /// no rounding shows against the off-map surround. Inside the map it stays in its cell.</summary>
        private static void AddCornerFiller(LayerSubMesh sub, Map map, IntVec3 c, int dx, int dz, float y)
        {
            float cx = c.x + 0.5f + dx * 0.25f;
            float cz = c.z + 0.5f + dz * 0.25f + 0.09f;
            float sizeX = 0.5f, sizeZ = 0.5f;
            IntVec3 d = new IntVec3(c.x + dx, 0, c.z + dz);
            if (!d.InBounds(map))
            {
                if (d.x < 0)
                {
                    cx--;
                    sizeX *= 5f;
                }
                if (d.z < 0)
                {
                    cz--;
                    sizeZ *= 5f;
                }
                if (d.x >= map.Size.x)
                {
                    cx++;
                    sizeX *= 5f;
                }
                if (d.z >= map.Size.z)
                {
                    cz++;
                    sizeZ *= 5f;
                }
            }

            float z0 = cz - sizeZ * 0.5f;
            if (dz < 0 && d.z >= 0)
            {
                z0 -= 0.09f;
            }

            float x0 = cx - sizeX * 0.5f, x1 = cx + sizeX * 0.5f, z1 = cz + sizeZ * 0.5f;
            if (d.InBounds(map))
            {
                // Inside the map, keep the filler in its cell: the north shift and south stretch
                // would lay a strip of flat rock on the neighbour, which can be an interior cell.
                x0 = Mathf.Max(x0, c.x);
                x1 = Mathf.Min(x1, c.x + 1);
                z0 = Mathf.Max(z0, c.z);
                z1 = Mathf.Min(z1, c.z + 1);
            }
            AddCornerQuad(sub, x0, z0, x1, z1, y + FillerAltBias);
        }

        /// <summary>Vanilla CornerFillUVs: all four verts sample the tile's solid
        /// point (0.5, 0.6) - the filler is a flat-toned square.</summary>
        private static readonly Vector2 CornerFillUV = new Vector2(0.5f, 0.6f);

        private static void AddCornerQuad(LayerSubMesh sub, float x0, float z0, float x1, float z1, float y)
        {
            int vi = sub.verts.Count;
            sub.verts.Add(new Vector3(x0, y, z0));
            sub.verts.Add(new Vector3(x0, y + NorthAltBias, z1));
            sub.verts.Add(new Vector3(x1, y + NorthAltBias, z1));
            sub.verts.Add(new Vector3(x1, y, z0));
            for (int i = 0; i < 4; i++)
            {
                sub.uvs.Add(CornerFillUV);
                sub.colors.Add(White);
            }
            sub.tris.Add(vi);
            sub.tris.Add(vi + 1);
            sub.tris.Add(vi + 2);
            sub.tris.Add(vi);
            sub.tris.Add(vi + 2);
            sub.tris.Add(vi + 3);
        }

        private static readonly Color32 White = new Color32(byte.MaxValue, byte.MaxValue, byte.MaxValue, byte.MaxValue);

        private static readonly Color32 ClearWhite = new Color32(byte.MaxValue, byte.MaxValue, byte.MaxValue, 0);

        /// <summary>Vanilla Printer_Plane tilts every plane: the north (z+) verts sit +0.01
        /// higher, which orders overlapping quads at row seams.</summary>
        private const float NorthAltBias = 0.01f;

        private static void AddQuad(LayerSubMesh sub, float x0, float z0, float x1, float z1, float y)
        {
            int vi = sub.verts.Count;
            sub.verts.Add(new Vector3(x0, y, z0));
            sub.verts.Add(new Vector3(x0, y + NorthAltBias, z1));
            sub.verts.Add(new Vector3(x1, y + NorthAltBias, z1));
            sub.verts.Add(new Vector3(x1, y, z0));
            sub.uvs.Add(new Vector2(0f, 0f));
            sub.uvs.Add(new Vector2(0f, 1f));
            sub.uvs.Add(new Vector2(1f, 1f));
            sub.uvs.Add(new Vector2(1f, 0f));
            for (int i = 0; i < 4; i++)
            {
                sub.colors.Add(White);
            }
            sub.tris.Add(vi);
            sub.tris.Add(vi + 1);
            sub.tris.Add(vi + 2);
            sub.tris.Add(vi);
            sub.tris.Add(vi + 2);
            sub.tris.Add(vi + 3);
        }
    }
}

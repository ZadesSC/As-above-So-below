using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// V2 see-below: through every open-air cell of a band, show the band underneath.
    ///
    /// V1 needed `SectionLayer_ABBelowThings` PLUS `DrawPosOffsetPatcher` - hundreds of
    /// DrawPos getters patched on ParallelPreDraw worker threads - purely because the level
    /// below lived on a different Map and every draw position had to be lied about. None of
    /// that exists here: the level below is the same Map, one Slot down, so below content
    /// is printed normally and the vertices it emitted are TRANSLATED afterwards. Nothing
    /// is lied to; triangles are moved after they are generated.
    ///
    /// Composition, in draw order per open-air cell:
    ///   1. air mask      - opaque backdrop, SolidColorBehind (never leave a cell empty)
    ///   2. fog of war    - vanilla's own material, when the ground below is unexplored
    ///   3. below terrain - a faithful port of vanilla's terrain print, edge fades included
    ///   4. below things  - printed, then translated and dimmed
    ///
    /// Masking is by construction: only cells whose OWN terrain is AB_OpenAir print
    /// anything, so rooftops and mountain caps are opaque and can never lose a
    /// render-queue contest against below content (V1's hardest-won rendering lesson).
    /// </summary>
    [StaticConstructorOnStartup]
    public class SectionLayer_ABBelowV2 : ABProjectedSectionLayer
    {
        /// <summary>Vertex colour of the below terrain, its edge fades, the mass fill and the air
        /// backdrop: white, so their materials draw untinted. The "lower floor dimming" setting is
        /// not applied here: SectionLayer_ABDepthShade multiplies it over these prints, and
        /// FinishNewVerts tints the things that draw above that overlay. FinishNewVerts also
        /// shrinks things with depth (the depth falloff setting).</summary>
        private static readonly Color32 BelowTint = new Color32(255, 255, 255, 255);

        /// <summary>Transparent counterpart of BelowTint. Terrain edge fades encode their
        /// coverage in vertex ALPHA, so RGB stays full and only alpha goes to zero.</summary>
        private static readonly Color32 BelowTintClear = new Color32(255, 255, 255, 0);

        private static readonly Color32 OpaqueWhite = new Color32(255, 255, 255, 255);

        /// <summary>The opaque air mask: what an open-air cell shows when there is nothing
        /// legible beneath it.
        ///
        /// SolidColorBehind, not SimpleSolidColorMaterial: the plain solid-colour material
        /// sits in a LATE render queue and painted straight over below terrain that had
        /// already been emitted in the geometry queue, leaving a black field with only
        /// plants and buildings floating on it. Draw order inside a SectionLayer is decided
        /// by material render QUEUE, not by the altitude handed to the verts.</summary>
        private static readonly Material AirMaskMat =
            SolidColorMaterials.NewSolidColorMaterial(new Color(0.05f, 0.05f, 0.06f, 1f),
                ShaderDatabase.SolidColorBehind);

        private readonly List<int> vertCountsBefore = new List<int>();

        /// <summary>Things already printed during THIS Regenerate pass. Per-instance and
        /// per-pass, so it never leaks across sections or across maps. See the call site
        /// for why a multi-cell thing can otherwise elect more than one anchor.</summary>
        private readonly HashSet<Thing> printedThisPass = new HashSet<Thing>();

        private readonly CellTerrain[] adjTerrain = new CellTerrain[8];

        private readonly bool[] edgeReach = new bool[8];

        private readonly HashSet<CellTerrain> edgeSet = new HashSet<CellTerrain>();

        public SectionLayer_ABBelowV2(Section section) : base(section)
        {
            // AB_BelowThings is the mirrored "something on a band below changed" signal
            // (§36c-B1); the vanilla flags cover this section's OWN cells. Both are needed:
            // the mirror no longer forwards vanilla flags upward.
            relevantChangeTypes = (ulong)MapMeshFlagDefOf.Terrain
                | (ulong)MapMeshFlagDefOf.Things
                | (ulong)MapMeshFlagDefOf.Buildings
                | (ulong)MapMeshFlagDefOf.FogOfWar
                | (ulong)ABDefOf.AB_BelowThings;
        }

        public override bool Visible => ABGuard.On(ABGuard.Rendering) && !ABStacked.On;

        protected override void RegenerateGeometry()
        {
            SectionLayer_ABBelowShadows.SelectShadowLevel(subMeshes, ref shadowLevel, 0);
            ClearSubMeshes(MeshParts.All);
            tintOf.Clear();
            if (!ABGuard.On(ABGuard.Rendering))
            {
                return;
            }

            Map map = section.map;
            ABBandMap bands = ABBands.CompOf(map);
            if (bands == null || !bands.Banded)
            {
                return;
            }

            try
            {
                int slot = bands.Slot;
                TerrainDef openAir = ABDefOf.AB_OpenAir;
                TerrainGrid terrainGrid = map.terrainGrid;
                FogGrid fogGrid = map.fogGrid;
                ThingGrid thingGrid = map.thingGrid;
                float maskAltitude = AltitudeLayer.Terrain.AltitudeFor();
                float dressingAltitude = AltitudeLayer.TerrainScatter.AltitudeFor();
                // Fog sits above below-view wall sprites so the border keeps its depth.
                float fogAltitude = AltitudeLayer.FogOfWar.AltitudeFor();
                bool drawOpaqueMask = ABV2Debug.DrawBelowAirMask && !ABSpaceBackdrop.HasWorldBackdrop(map);
                bool hasGeometry = false;
                printedThisPass.Clear();
                foreignDrops.Clear();
                foreach (IntVec3 viewCell in section.CellRect)
                {
                    if (!viewCell.InBounds(map) || bands.BandOf(viewCell) <= 0 || bands.InGutter(viewCell) || !ABBands.ShowsBelow(terrainGrid.TerrainAt(viewCell)))
                    {
                        continue;
                    }

                    bool hasVisibleCell = ABBands.TryResolveVisibleBelow(map, bands, viewCell, out var below, out var drop);
                    // A wall stacked in this cell (#21) is drawn over whatever is printed here,
                    // except fog, which sits at FogOfWar altitude: never mirror the level
                    // below's fog onto it. Its own level's fog is vanilla's to draw.
                    bool coveredHere = ABBands.CoveredAt(map, viewCell);
                    bool belowIsFogged = hasVisibleCell && fogGrid.IsFogged(below);
                    if (!hasVisibleCell | belowIsFogged)
                    {
                        if (!ABV2Debug.DrawBelowAirMask)
                        {
                            continue;
                        }

                        if (drawOpaqueMask)
                        {
                            AddQuad(GetSubMesh(AirMaskMat), viewCell, maskAltitude, OpaqueWhite);
                        }

                        if (belowIsFogged && !coveredHere)
                        {
                            EmitBelowFogFan(map, bands, fogGrid, below, viewCell, fogAltitude);
                            if (slot > 0 && drop > slot)
                            {
                                SectionLayer_ABMountainCap.EmitMassRepresentationAt(this, map, below, drop, dressingAltitude);
                            }
                        }

                        hasGeometry = true;
                        continue;
                    }

                    if (ABV2Debug.DrawBelowTerrain)
                    {
                        foreignDrops.Add(drop);
                        // Print deeper floors first so an eroded rim reveals real geometry.
                        int depthCount = BuildDepthStack(map, bands, terrainGrid, fogGrid, below);
                        bool printedTerrain = false;
                        bool hasOpaqueBase = false;
                        for (int depthIndex = depthCount - 1; depthIndex >= 0; depthIndex--)
                        {
                            printedTerrain |= PrintBelowTerrain(map, terrainGrid, depthCell[depthIndex], viewCell, dressingAltitude - depthIndex * LevelAltStep, slot, depthIndex, depthCount, hasOpaqueBase, out var laidOpaque);
                            hasOpaqueBase |= laidOpaque;
                        }

                        if (!printedTerrain & drawOpaqueMask)
                        {
                            AddQuad(GetSubMesh(AirMaskMat), viewCell, maskAltitude, OpaqueWhite);
                        }
                    }

                    hasGeometry = true;
                    if (ABV2Debug.DrawBelowAirMask && !coveredHere)
                    {
                        EmitBelowFogFan(map, bands, fogGrid, below, viewCell, fogAltitude);
                    }

                    if (!ABV2Debug.DrawBelowThings)
                    {
                        continue;
                    }

                    // Different view cells can project the same multi-cell object here.
                    // Keep one print per object even when those cells have different depths.
                    List<Thing> things = thingGrid.ThingsListAtFast(below);
                    for (int i = 0; i < things.Count; i++)
                    {
                        Thing thing = things[i];
                        DrawerType drawerType = thing.def.drawerType;
                        if ((drawerType == DrawerType.MapMeshOnly || drawerType == DrawerType.MapMeshAndRealTime) && (thing.def.seeThroughFog || !fogGrid.IsFogged(thing.Position)) && !AdaptiveStorageCompat.HidesFromSectionLayer(thing, map) && IsPrintAnchor(thing, below, map, bands, terrainGrid, openAir, drop) && printedThisPass.Add(thing))
                        {
                            try
                            {
                                float shrink = (ABDepthView.CanShrink(thing) ? ABDepthView.ScaleForLevels((slot <= 0) ? 1 : (drop / slot)) : 1f);
                                int levels = (slot <= 0) ? 1 : Math.Max(1, drop / slot);
                                SectionLayer_ABBelowShadows.SelectShadowLevel(subMeshes, ref shadowLevel, levels);
                                SnapshotVertCounts();
                                thing.Print(this);
                                FinishNewVerts(drop, thing.TrueCenter(), shrink, SectionLayer_ABDepthShade.DimFor(levels));
                            }
                            catch (Exception ex)
                            {
                                Log.WarningOnce("[As above, So below] V2 below print failed for " + thing.LabelCap + ": " + ex.Message, thing.thingIDNumber ^ 0x2D6E2F9E);
                            }
                        }
                    }
                }

                // Other mods' layers print with vanilla's shadow materials; they count as one
                // level down.
                SectionLayer_ABBelowShadows.SelectShadowLevel(subMeshes, ref shadowLevel, 1);
                if (ABBelowForeignLayers.Emit(this, map, bands, section, foreignDrops))
                {
                    hasGeometry = true;
                }

                // Each level's shadows draw after the masks of every floor nearer the viewer,
                // so they only fall on their own floor.
                SectionLayer_ABBelowShadows.SelectShadowLevel(subMeshes, ref shadowLevel, 0);
                if (hasGeometry)
                {
                    FinalizeMesh(MeshParts.All);
                }
            }
            catch (Exception e)
            {
                ClearProjectedMeshes();
                ABGuard.Disable(ABGuard.Rendering, e, "V2 below layer");
            }
        }

        private readonly bool[] fogCovered = new bool[9];

        /// <summary>Scratch for the cap layer's shared fan emitters, owned here so nothing
        /// allocates per cell during a bake.</summary>
        private readonly bool[] fanCovered = new bool[9];

        private readonly TerrainDef[] meadowAdj = new TerrainDef[8];

        /// <summary>
        /// Vanilla SectionLayer_FogOfWar's per-cell corner smoothing, sampled one band
        /// DOWN and emitted one band UP. A fogged cell covers all nine points; an
        /// explored cell is covered only where fogged neighbours reach it (cardinal =
        /// that edge's three points, diagonal = the corner point). Returns true when
        /// anything was emitted.
        /// </summary>
        private bool EmitBelowFogFan(Map map, ABBandMap bands, FogGrid fog, IntVec3 below, IntVec3 above, float y)
        {
            bool[] covered = fogCovered;
            bool backdrop = ABSpaceBackdrop.HasWorldBackdrop(map);
            if (FoggedForView(map, bands, fog, below, backdrop))
            {
                ABNineFan.CoverAll(covered);
            }
            else
            {
                ABNineFan.Cover(covered, FoggedForView(map, bands, fog, below + IntVec3.North, backdrop), FoggedForView(map, bands, fog, below + IntVec3.South, backdrop), FoggedForView(map, bands, fog, below + IntVec3.East, backdrop), FoggedForView(map, bands, fog, below + IntVec3.West, backdrop), FoggedForView(map, bands, fog, below + IntVec3.South + IntVec3.West, backdrop), FoggedForView(map, bands, fog, below + IntVec3.North + IntVec3.West, backdrop), FoggedForView(map, bands, fog, below + IntVec3.North + IntVec3.East, backdrop), FoggedForView(map, bands, fog, below + IntVec3.South + IntVec3.East, backdrop));
                if (!ABNineFan.Any(covered))
                {
                    return false;
                }
            }

            ABNineFan.AddFan(GetSubMesh(MatBases.FogOfWar), above.x, above.z, y, covered, OpaqueWhite, BelowTintClear);
            return true;
        }

        /// <summary>One cell-sized quad in the vanilla terrain-mesh shape (verts + colors +
        /// tris, deliberately no uvs).</summary>
        private void AddQuad(LayerSubMesh sub, IntVec3 c, float y, Color32 color)
        {
            if (sub == null)
            {
                return;
            }
            int n = sub.verts.Count;
            sub.verts.Add(new Vector3(c.x, y, c.z));
            sub.verts.Add(new Vector3(c.x, y, c.z + 1));
            sub.verts.Add(new Vector3(c.x + 1, y, c.z + 1));
            sub.verts.Add(new Vector3(c.x + 1, y, c.z));
            sub.colors.Add(color);
            sub.colors.Add(color);
            sub.colors.Add(color);
            sub.colors.Add(color);
            sub.tris.Add(n);
            sub.tris.Add(n + 1);
            sub.tris.Add(n + 2);
            sub.tris.Add(n);
            sub.tris.Add(n + 2);
            sub.tris.Add(n + 3);
        }

        /// <summary>
        /// A FAITHFUL PORT of vanilla SectionLayer_Terrain.Regenerate's per-cell work,
        /// sampling one band DOWN and emitting one band UP.
        ///
        /// This replaces a hand-rolled single quad. That quad drew the right texture but
        /// none of what vanilla layers on top of it - terrain EDGE BLENDING above all, plus
        /// snow and sand coverage, the pollution variant, and the Underwall substitution
        /// under wall-covered floors - so the below view read as hard tiled squares rather
        /// than terrain.
        ///
        /// Two details that must not drift from vanilla:
        ///  - NO uvs. RimWorld terrain shaders sample from WORLD POSITION; writing 0..1 uvs
        ///    per quad (as Printer_Plane does) produces a muddy smear.
        ///  - In a single-level column the fade verts sit at y = 0 while the base quad sits at
        ///    the terrain altitude, as vanilla does: render queue orders base and fades. In a
        ///    column that shows more than one level the fades sit at their level's altitude,
        ///    so a nearer level's field still passes the depth test over them.
        /// </summary>
        private bool PrintBelowTerrain(Map map, TerrainGrid terrainGrid, IntVec3 below, IntVec3 above, float altitude, int slot, int depth, int levels, bool mayErode, out bool laidOpaque)
        {
            laidOpaque = false;
            TerrainDef terrainDef = terrainGrid.TerrainAt(below);
            if (terrainDef == null || (terrainDef.dontRender && !terrainDef.isFoundation))
            {
                return false;
            }

            CellTerrain cellTerrain = CellTerrainAt(map, terrainGrid, below);
            Material flatRock = null;
            if (SectionLayer_ABMountainCap.IsCapMassTerrain(terrainDef))
            {
                // The cap draws mountain top as flat rock in the rock it resolves; so does the
                // view from above, with the same rock.
                ThingDef capRock = SectionLayer_ABMountainCap.CapRockAt(map, below, slot);
                if (capRock?.building?.naturalTerrain != null)
                {
                    cellTerrain.def = capRock.building.naturalTerrain;
                    flatRock = SectionLayer_ABMountainCap.FlatRockField(capRock, MaterialFor(map, cellTerrain), DrawsPolluted(cellTerrain));
                }
            }

            Material material = DepthQueue(flatRock ?? MaterialFor(map, cellTerrain), depth, levels);
            // Water uses source XZ for surface effects and translated clip position to
            // sample the depth pass, which still writes at the viewing band's cells.
            int drop = above.z - below.z;
            LayerSubMesh layerSubMesh = ProjectedSubMesh(material, drop);
            if (layerSubMesh == null)
            {
                return false;
            }

            // Mass the cap decorates (its edge tile goes over this fill). Mined floors are not
            // mass: they keep vanilla's look from every level.
            bool flag3 = SectionLayer_ABMountainCap.IsCapMassTerrain(terrainDef);
            bool flag4 = false;
            if (mayErode && SectionLayer_ABMountainCap.TryMassFillCoverage(map, below, flag3, fanCovered))
            {
                CellTerrain backdrop;
                if (levels > 1)
                {
                    flag4 = true;
                }
                else if (TryBackdropTerrain(map, terrainGrid, below, out backdrop))
                {
                    Material material2 = MaterialFor(map, backdrop);
                    LayerSubMesh backdropMesh = ProjectedSubMesh(material2, drop);
                    if (backdropMesh != null)
                    {
                        AddQuad(backdropMesh, below, altitude, BelowTint);
                        flag4 = true;
                        laidOpaque = true;
                    }
                }
            }

            if (flag4)
            {
                ABNineFan.AddFan(layerSubMesh, below.x, below.z, altitude, fanCovered, BelowTint, BelowTintClear);
            }
            else
            {
                AddQuad(layerSubMesh, below, altitude, BelowTint);
                laidOpaque = true;
            }

            PrintBelowTerrainEdges(map, terrainGrid, below, above, cellTerrain, depth, levels, levels > 1 ? altitude : 0f);
            if (flag3)
            {
                capDepth = levels > 1 ? depth : -1;
                try
                {
                    if (!SectionLayer_ABMountainCap.EmitMassSilhouetteAt(this, map, below, drop, altitude + 0.02f, fanCovered, meadowAdj))
                    {
                        SectionLayer_ABMountainCap.EmitMassRepresentationAt(this, map, below, drop, altitude);
                    }
                }
                finally
                {
                    capDepth = -1;
                }
            }

            return true;
        }

        /// <summary>Levels resolved for one column, nearest first. Sized to the hard level
        /// cap (7) plus the terminating floor.</summary>
        private readonly IntVec3[] depthCell = new IntVec3[8];

        /// <summary>
        /// DESCEND THROUGH MASS, STOP AT THE FIRST SOLID FLOOR. Returns how many levels this
        /// column shows, nearest at index 0.
        ///
        /// ⚠ DELIBERATELY NOT AN EXTENSION OF <c>ABBands.TryResolveVisibleBelow</c>. That is
        /// THE shared descent rule, and ten systems - reachability, click-through, combat,
        /// selection, snow - depend on it answering ONE question: what does this column
        /// genuinely show. This is a RENDERING-ONLY descent that treats mass as translucent,
        /// which is true of how it is drawn and false of everything else about it. Widening
        /// the shared rule to match would make rock reachable and clickable through three
        /// levels. The single-step bug came back nine times by way of copies of that rule;
        /// this is not a copy of it, it is a different question asked beside it, and it must
        /// stay that way.
        ///
        /// The walk steps one Slot at a time, re-entering the shared descent whenever it
        /// lands on see-through terrain, so an air gap between two masses is crossed exactly
        /// as the normal view crosses it. It stops on: a non-mass cell (the solid floor, which
        /// is INCLUDED as the opaque bottom of the stack), a mass cell whose fill covers the
        /// whole cell (nothing under it can show), fog (illegible - the level above stays
        /// opaque instead), the gutter, or the map floor.
        /// </summary>
        private int BuildDepthStack(Map map, ABBandMap bands, TerrainGrid terrainGrid,
            FogGrid fog, IntVec3 first)
        {
            depthCell[0] = first;
            int count = 1;
            if (bands.Slot <= 0)
            {
                return count;
            }
            IntVec3 cur = first;
            while (count < depthCell.Length
                && SectionLayer_ABMountainCap.CarriesMass(map, cur)
                && FillErodes(map, terrainGrid, cur))
            {
                IntVec3 probe = new IntVec3(cur.x, cur.y, cur.z - bands.Slot);
                if (!probe.InBounds(map) || bands.InGutter(probe))
                {
                    break;
                }
                if (ABBands.ShowsBelow(terrainGrid.TerrainAt(probe)))
                {
                    if (!ABBands.TryResolveVisibleBelow(map, bands, probe,
                            out IntVec3 deeper, out int _))
                    {
                        break;
                    }
                    probe = deeper;
                }
                if (fog.IsFogged(probe))
                {
                    break;
                }
                depthCell[count++] = probe;
                cur = probe;
            }
            return count;
        }

        /// <summary>Each deeper level of a column prints this much lower. The cap's atlas tiles write
        /// depth, up to 0.06 over their level, so a nearer level's field must sit above them.</summary>
        private const float LevelAltStep = 0.08f;

        /// <summary>The level whose cap pieces are being printed in a column that shows more than
        /// one, or -1.</summary>
        private int capDepth = -1;

        /// <summary>Does the fill of mass cell <paramref name="c"/> retract anywhere, so the floor
        /// under it can show? A fully linked cell is an opaque square and ends the column.</summary>
        private bool FillErodes(Map map, TerrainGrid terrainGrid, IntVec3 c)
        {
            if (!SectionLayer_ABMountainCap.TryMassFillCoverage(map, c,
                    SectionLayer_ABMountainCap.IsCapMassTerrain(terrainGrid.TerrainAt(c)), fanCovered))
            {
                return false;
            }
            for (int i = 0; i < 9; i++)
            {
                if (!fanCovered[i])
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>Never cleared: a section keeps the clone it was given until it regenerates, and a
        /// second clone for the same key would give it a second submesh. The keys are bounded: one
        /// per cap material per level band, and the cap's materials come from its own clone caches.</summary>
        private static readonly Dictionary<(Material, int), Material> capQueued = new Dictionary<(Material, int), Material>();

        /// <summary>A cap piece in the band of the level it belongs to, over that level's terrain
        /// (0-16) and in the cap's own order: field 17, pollution fade 18, tile 19, rim pollution
        /// 20, meadow fades 21-30, rock fade 31.</summary>
        protected override Material LevelMaterial(Material capMaterial)
        {
            if (capDepth < 0 || capMaterial == null)
            {
                return capMaterial;
            }
            int k = capMaterial.renderQueue - SectionLayer_ABMountainCap.LowQueue;
            int sub = k <= 3 ? 17 + Mathf.Max(k, 0) : k >= 43 ? 31 : 21 + Mathf.Clamp(k - 4 - 7, 0, 9);
            int queue = DepthQueueBase + ((7 - Mathf.Clamp(capDepth, 0, 7)) * DepthQueueStride) + sub;
            if (!capQueued.TryGetValue((capMaterial, queue), out Material m) || m == null)
            {
                m = new Material(capMaterial) { renderQueue = queue };
                capQueued[(capMaterial, queue)] = m;
            }
            return m;
        }

        // Terrain draw order comes from the material's render queue, not from altitude or the
        // order of printing, so in a column that shows more than one level each level gets its
        // own band of 32 queues: the deepest (level 7) at 2000, the nearest (level 0) at 2224.
        // Inside a band the terrain takes 0-16 (its queue above 2000, clamped at 16) and the
        // level's cap pieces take 17-31 (LevelMaterial). A terrain's queue is 2000 plus its
        // renderPrecedence and most precedences are above 16, so most terrains sit at 16 and are
        // not ordered by precedence within a level. The whole range, 2000-2255, stays in the
        // terrain family, below the cutout queues of things. A single-level column keeps its
        // original materials.
        private const int DepthQueueBase = 2000;

        private const int DepthQueueStride = 32;

        /// <summary>The highest terrain offset in a level's band; the cap's pieces sit above it.</summary>
        private const int TerrainTieMax = 16;

        /// <summary>Never cleared, for the same reason as capQueued. One entry per terrain material;
        /// TerrainGrid.GetMaterial pools those per terrain, pollution and colour.</summary>
        private static readonly Dictionary<Material, Material[]> depthQueued =
            new Dictionary<Material, Material[]>();

        private static Material DepthQueue(Material source, int depth, int levels)
        {
            // ⚠ A SINGLE-LEVEL COLUMN IS LEFT COMPLETELY ALONE. Ordering only ever matters
            // WITHIN a column - two columns never overlap - so a one-level column keeps its
            // untouched material and stays byte-identical to the verified behaviour.
            if (source == null || levels <= 1)
            {
                return source;
            }
            if (!depthQueued.TryGetValue(source, out Material[] byDepth))
            {
                byDepth = new Material[8];
                depthQueued[source] = byDepth;
            }
            int slot = Mathf.Clamp(depth, 0, 7);
            if (byDepth[slot] == null)
            {
                // ⚠ DEPTH 0 MUST BE RE-QUEUED TOO. Leaving the nearest level on its natural
                // queue was the inversion bug: a shallow soil sits near 2000 while a deep
                // stone (renderPrecedence 190+) had been re-queued ABOVE it, so the deeper
                // level painted straight over the nearer one. Every level in a stack has to
                // live in the same controlled band or the ordering is only half-imposed.
                int tie = Mathf.Clamp(source.renderQueue - DepthQueueBase, 0, TerrainTieMax);
                byDepth[slot] = new Material(source)
                {
                    renderQueue = DepthQueueBase + ((7 - slot) * DepthQueueStride) + tie
                };
            }
            return byDepth[slot];
        }

        /// <summary>Cardinals before diagonals: a mass edge almost always has an orthogonal
        /// neighbour on the open side, and taking it keeps the backdrop the ground the rock
        /// actually abuts rather than something around a corner.</summary>
        private static readonly IntVec3[] BackdropSearch =
        {
            IntVec3.South, IntVec3.East, IntVec3.North, IntVec3.West,
            IntVec3.South + IntVec3.East, IntVec3.North + IntVec3.East,
            IntVec3.South + IntVec3.West, IntVec3.North + IntVec3.West
        };

        /// <summary>
        /// THE GROUND THE MASS STANDS IN, borrowed from the nearest non-mass neighbour, to be
        /// laid under an eroded rock fill so the retracted corners show continuous ground
        /// instead of a hole.
        ///
        /// Sampled through CellTerrainAt like any other below cell, so it carries that cell's
        /// own snow and pollution and matches what the neighbouring column actually draws.
        /// Ordering against the fill on top is settled by render QUEUE (renderPrecedence),
        /// not altitude - generated stone sits at 190+, above soil and gravel - which is the
        /// same mechanism vanilla uses to stack terrain, so no altitude bias is wanted here.
        ///
        /// Returns false when every neighbour is mass. That is an INTERIOR cell, where the
        /// erosion is a no-op anyway (full coverage), so declining costs nothing and makes a
        /// hole unrepresentable rather than merely unlikely.
        /// </summary>
        private bool TryBackdropTerrain(Map map, TerrainGrid terrainGrid, IntVec3 below,
            out CellTerrain backdrop)
        {
            backdrop = default(CellTerrain);
            for (int i = 0; i < BackdropSearch.Length; i++)
            {
                IntVec3 n = below + BackdropSearch[i];
                if (!n.InBounds(map) || ABBands.InGutter(map, n))
                {
                    continue;
                }
                if (SectionLayer_ABMountainCap.CarriesMass(map, n))
                {
                    continue;
                }
                TerrainDef t = terrainGrid.TerrainAt(n);
                if (t == null || t.dontRender)
                {
                    continue; // see-through or unrendered: no better a backdrop than the hole
                }
                backdrop = CellTerrainAt(map, terrainGrid, n);
                return true;
            }
            return false;
        }

        /// <summary>Vanilla's edge-fade pass: every distinct neighbouring terrain allowed to
        /// bleed over this cell gets a 9-vertex fan whose alpha marks which of the eight
        /// perimeter points it reaches.</summary>
        private void PrintBelowTerrainEdges(Map map, TerrainGrid terrainGrid, IntVec3 below,
            IntVec3 above, CellTerrain self, int depth, int levels, float y)
        {
            edgeSet.Clear();
            IntVec3[] around = GenAdj.AdjacentCellsAroundBottom;
            for (int i = 0; i < 8; i++)
            {
                IntVec3 n = below + around[i];
                if (!n.InBounds(map))
                {
                    adjTerrain[i] = self;
                    continue;
                }
                CellTerrain ct = CellTerrainAt(map, terrainGrid, n);
                Thing edifice = n.GetEdifice(map);
                if (edifice != null && edifice.def.coversFloor)
                {
                    ct.def = TerrainDefOf.Underwall;
                }
                adjTerrain[i] = ct;
                if (!ct.Equals(self)
                    && ct.def != null
                    && ct.def.edgeType != TerrainDef.TerrainEdgeType.Hard
                    && terrainGrid.FoundationAt(below) == null
                    && terrainGrid.FoundationAt(n) == null
                    && ct.def.renderPrecedence >= self.def.renderPrecedence)
                {
                    edgeSet.Add(ct);
                }
            }
            if (edgeSet.Count == 0)
            {
                return;
            }
            float x = below.x;
            float z = below.z;
            int drop = above.z - below.z;
            foreach (CellTerrain other in edgeSet)
            {
                // Depth-queued with the base fill it belongs to, or a fade from a DEEP level
                // would out-queue a nearer level's floor and bleed up through it.
                Material mat = DepthQueue(MaterialFor(map, other), depth, levels);
                LayerSubMesh sub = ProjectedSubMesh(mat, drop);
                if (sub == null)
                {
                    continue;
                }
                int count = sub.verts.Count;
                sub.verts.Add(new Vector3(x + 0.5f, y, z));
                sub.verts.Add(new Vector3(x, y, z));
                sub.verts.Add(new Vector3(x, y, z + 0.5f));
                sub.verts.Add(new Vector3(x, y, z + 1f));
                sub.verts.Add(new Vector3(x + 0.5f, y, z + 1f));
                sub.verts.Add(new Vector3(x + 1f, y, z + 1f));
                sub.verts.Add(new Vector3(x + 1f, y, z + 0.5f));
                sub.verts.Add(new Vector3(x + 1f, y, z));
                sub.verts.Add(new Vector3(x + 0.5f, y, z + 0.5f));
                for (int j = 0; j < 8; j++)
                {
                    edgeReach[j] = false;
                }
                for (int k = 0; k < 8; k++)
                {
                    if (!adjTerrain[k].Equals(other))
                    {
                        continue;
                    }
                    if (k % 2 == 0)
                    {
                        edgeReach[(k - 1 + 8) % 8] = true;
                        edgeReach[k] = true;
                        edgeReach[(k + 1) % 8] = true;
                    }
                    else
                    {
                        edgeReach[k] = true;
                    }
                }
                for (int l = 0; l < 8; l++)
                {
                    sub.colors.Add(edgeReach[l] ? BelowTint : BelowTintClear);
                }
                sub.colors.Add(BelowTintClear);
                for (int m = 0; m < 8; m++)
                {
                    sub.tris.Add(count + m);
                    sub.tris.Add(count + (m + 1) % 8);
                    sub.tris.Add(count + 8);
                }
            }
            edgeSet.Clear();
        }

        private static CellTerrain CellTerrainAt(Map map, TerrainGrid terrainGrid, IntVec3 c)
        {
            return new CellTerrain(terrainGrid.TerrainAt(c), c.IsPolluted(map),
                map.snowGrid.GetDepth(c), c.GetSandDepth(map), terrainGrid.ColorAt(c));
        }

        /// <summary>Mirrors SectionLayer_Terrain.GetMaterialFor, which is an instance method
        /// on a class we do not derive from.</summary>
        private static Material MaterialFor(Map map, CellTerrain ct)
        {
            if (ct.def == null)
            {
                return null;
            }
            bool polluted = DrawsPolluted(ct) && ct.def.graphicPolluted != BaseContent.BadGraphic;
            return map.terrainGrid.GetMaterial(ct.def, polluted, ct.color);
        }

        /// <summary>Vanilla's pollution gate (SectionLayer_Terrain), less the terrain's own
        /// polluted graphic.</summary>
        private static bool DrawsPolluted(CellTerrain ct)
        {
            return ct.polluted && ct.snowCoverage < 0.4f && ct.sandCoverage < 0.4f
                && !WorldComponent_GravshipController.DisableDrawingPollution;
        }

        /// <summary>Multi-cell things print exactly once, from the first occupied cell
        /// (row-major) that is actually seen from the viewing level - not from the root cell,
        /// which may sit under a rooftop while the rest of the body is exposed.</summary>
        private static bool IsPrintAnchor(Thing t, IntVec3 belowCell, Map map, ABBandMap bands,
            TerrainGrid terrainGrid, TerrainDef air, int drop)
        {
            if (t.def.size.x == 1 && t.def.size.z == 1)
            {
                return t.Position.x == belowCell.x && t.Position.z == belowCell.z;
            }
            CellRect rect = t.OccupiedRect();
            for (int z = rect.minZ; z <= rect.maxZ; z++)
            {
                for (int x = rect.minX; x <= rect.maxX; x++)
                {
                    IntVec3 q = new IntVec3(x, 0, z);
                    IntVec3 above = new IntVec3(x, 0, z + drop);
                    if (!above.InBounds(map) || bands.InGutter(above))
                    {
                        continue;
                    }
                    // The first cell whose view column actually LANDS on this footprint cell -
                    // not merely the first with see-through terrain above it, because the
                    // descent can stop earlier, on an opaque floor or on a wall stacked on an
                    // intermediate level (#21). Anchoring on such a cell printed nothing at
                    // all, hiding the whole building even where the rest of it is in view.
                    // Unfogged too: Regenerate skips a view cell whose source is fogged before
                    // it reaches the thing loop, so a fogged anchor would print nothing.
                    if (ABBands.TryResolveVisibleBelow(map, bands, above, out IntVec3 seen, out int seenDrop)
                        && seen.x == q.x && seen.z == q.z && seenDrop == drop
                        && !map.fogGrid.IsFogged(q))
                    {
                        return q.x == belowCell.x && q.z == belowCell.z;
                    }
                }
            }
            return false;
        }

        private void SnapshotVertCounts()
        {
            vertCountsBefore.Clear();
            List<LayerSubMesh> subs = subMeshes;
            for (int i = 0; i < subs.Count; i++)
            {
                vertCountsBefore.Add(subs[i].verts.Count);
            }
        }

        /// <summary>
        /// How far every print from a lower level sits below the same altitude on the
        /// viewing level: half an altitude layer (layers are ten AltInc apart).
        ///
        /// ⚠ NOT LESS THAN A FEW AltInc. Things print parts of themselves above their own
        /// layer base - Graphic_LinkedCornerFiller puts each wall corner filler one full
        /// AltInc above the wall face - so a nudge of half an AltInc left a lower 2x2 block's
        /// corner filler drawn over a wall stacked on that corner. Half a layer clears every
        /// such offset, and the lowest thing this layer prints (filth and conduits, a few
        /// layers above TerrainScatter, where this layer prints lower-level terrain dressing)
        /// still stays above the lower level's own terrain.
        ///
        /// Issue #21. A wall stacked on a lower wall stands on AB_WallTop, which shows the
        /// level below, so the lower wall is printed into the same cell at the same Building
        /// altitude as the upper wall. Equal depth meant the two fought per pixel and the
        /// lower wall usually won: the stacked wall vanished and its links read as the lower
        /// wall's. Shifting every print by one constant keeps the order among lower-level
        /// things exactly as it was and only breaks ties in favour of the viewing level.
        /// </summary>
        internal const float BelowAltitudeNudge = Altitudes.AltInc * 5f;

        /// <summary>
        /// Finishes the vertices the last print emitted: shrink about the thing's own
        /// centre, then translate up to the viewing level by the accumulated descent (which
        /// may be several bands, hence `drop` and not one slot).
        ///
        /// ONE PASS, not two, and in this order. Scaling first means the pivot is the
        /// thing's real TrueCenter rather than a translated copy of it, so there is no
        /// second place for the `- Slot` family of bugs to hide. Altitude (y) is draw order
        /// in this mod, not height, and it is only nudged down by BelowAltitudeNudge.
        ///
        /// Prints that sit above SectionLayer_ABDepthShade's altitude take the "lower floor
        /// dimming" setting as vertex colour, since that layer's overlay draws under them.
        /// </summary>
        private void FinishNewVerts(int drop, Vector3 centre, float shrink, float dim)
        {
            bool scaling = shrink < 0.999f;
            float shadeAltitude = SectionLayer_ABDepthShade.Altitude;
            List<LayerSubMesh> subs = subMeshes;
            for (int i = 0; i < subs.Count; i++)
            {
                List<Vector3> verts = subs[i].verts;
                List<Color32> colors = subs[i].colors;
                int from = i < vertCountsBefore.Count ? vertCountsBefore[i] : 0;
                if (from >= verts.Count)
                {
                    continue; // nothing new from this print
                }
                bool tints = dim < 0.999f && colors.Count == verts.Count && TakesVertexTint(subs[i].material);
                for (int j = from; j < verts.Count; j++)
                {
                    Vector3 v = verts[j];
                    if (scaling)
                    {
                        v.x = centre.x + (v.x - centre.x) * shrink;
                        v.z = centre.z + (v.z - centre.z) * shrink;
                    }
                    verts[j] = new Vector3(v.x, v.y - BelowAltitudeNudge, v.z + drop);
                    // Prints above the depth shade's altitude (items, things on top of
                    // buildings) draw over its dimming, so they take it as vertex colour.
                    if (tints && verts[j].y > shadeAltitude)
                    {
                        Color32 c = colors[j];
                        colors[j] = new Color32((byte)(c.r * dim), (byte)(c.g * dim), (byte)(c.b * dim), c.a);
                    }
                }
            }
        }

        /// <summary>Cutout shaders multiply by vertex colour (vanilla's texture atlas relies on
        /// it); plant and snow-style shaders use vertex colour for other data.</summary>
        private static bool TakesVertexTint(Material m)
        {
            if (m == null)
            {
                return false;
            }
            // Material.shader is a native call; the answer is kept per material for the bake.
            if (CacheVertexTint && tintOf.TryGetValue(m, out bool tints))
            {
                return tints;
            }
            Shader s = m.shader;
            tints = s != null && (s == ShaderDatabase.Cutout || s == ShaderDatabase.CutoutComplex);
            tintOf[m] = tints;
            return tints;
        }

        /// <summary>Dev switch: off reads the shader of every submesh a print added to.</summary>
        internal static bool CacheVertexTint = true;

        /// <summary><see cref="TakesVertexTint"/> per material, cleared at the start of each bake.
        /// Bakes run on the main thread.</summary>
        private static readonly Dictionary<Material, bool> tintOf = new Dictionary<Material, bool>();
        private static bool FoggedForView(Map map, ABBandMap bands, FogGrid fog, IntVec3 b, bool backdrop)
        {
            if (!b.InBounds(map) || bands.InGutter(b))
            {
                return !backdrop;
            }

            return fog.IsFogged(b);
        }

        private readonly HashSet<int> foreignDrops = new HashSet<int>();

        /// <summary>The level vanilla's sun shadow materials point at in this layer's
        /// submeshes (see SectionLayer_ABBelowShadows.SelectShadowLevel); 0 between bakes.</summary>
        private int shadowLevel;

    }

    /// <summary>
    /// Change propagation. A section only regenerates when its OWN cells are dirtied, so a
    /// wall built on the surface would never repaint the sky band that looks down on it.
    /// Mirroring the dirty flag one band up keeps the see-below view live.
    ///
    /// Terminates naturally: with three bands the mirror walks 0 -> 1 -> 2 and stops, and
    /// the re-entrancy latch makes that guarantee explicit rather than incidental.
    /// </summary>
    [HarmonyPatch(typeof(MapDrawer), nameof(MapDrawer.MapMeshDirty),
        new Type[] { typeof(IntVec3), typeof(ulong), typeof(bool), typeof(bool) })]
    public static class Patch_MapDrawer_ABMirrorDirtyUp
    {
        private static readonly AccessTools.FieldRef<MapDrawer, Map> MapRef =
            AccessTools.FieldRefAccess<MapDrawer, Map>("map");

        private static readonly AccessTools.FieldRef<MapDrawer, Section[,]> SectionsRef =
            AccessTools.FieldRefAccess<MapDrawer, Section[,]>("sections");

        /// <summary>False for a map generating during play: vanilla drops its dirties.</summary>
        internal static bool HasSections(MapDrawer drawer)
        {
            return SectionsRef(drawer) != null;
        }

        /// <summary>The drawer's sections, or null. Entries are null while RegenerateEverythingNow
        /// is still building a map's sections.</summary>
        internal static Section[,] SectionsOf(MapDrawer drawer)
        {
            return SectionsRef(drawer);
        }

        private static bool mirroring;

        /// <summary>For each thing bigger than one cell at <paramref name="loc"/> or under it
        /// on a lower level, dirty every section its footprint covers on each level above the
        /// thing. A few thing-list reads per call; dirties nothing for ordinary columns.
        /// Called with <c>mirroring</c> set, so these MapMeshDirty calls do not recurse.</summary>
        private static void DirtyMultiCellFootprints(Map map, ABBandMap bands, IntVec3 loc, int fromBand,
            ulong flag)
        {
            for (int b = fromBand; b >= 0; b--)
            {
                IntVec3 c = b == fromBand ? loc : bands.Translate(loc, b);
                if (!c.InBounds(map))
                {
                    continue;
                }
                System.Collections.Generic.List<Thing> things = map.thingGrid.ThingsListAtFast(c);
                for (int i = 0; i < things.Count; i++)
                {
                    Thing t = things[i];
                    if (t.def.size.x <= 1 && t.def.size.z <= 1)
                    {
                        continue;
                    }
                    CellRect rect = t.OccupiedRect();
                    for (int up = b + 1; up < bands.bandCount; up++)
                    {
                        int dz = (up - b) * bands.Slot;
                        // One dirty per section: step by the section size, plus the far edge.
                        for (int z = rect.minZ; ; z = System.Math.Min(z + Section.Size, rect.maxZ))
                        {
                            for (int x = rect.minX; ; x = System.Math.Min(x + Section.Size, rect.maxX))
                            {
                                IntVec3 above = new IntVec3(x, 0, z + dz);
                                if (above.InBounds(map))
                                {
                                    map.mapDrawer.MapMeshDirty(above, flag, regenAdjacentCells: false,
                                        regenAdjacentSections: false);
                                }
                                if (x == rect.maxX)
                                {
                                    break;
                                }
                            }
                            if (z == rect.maxZ)
                            {
                                break;
                            }
                        }
                    }
                }
            }
        }

        private static void Postfix(MapDrawer __instance, IntVec3 loc, ulong dirtyFlags)
        {
            // Our own section-only flags are never mirrored.
            if (mirroring || (dirtyFlags & ~((ulong)ABDefOf.AB_DepthShade | (ulong)ABDefOf.AB_ShadowMask
                | (ulong)ABDefOf.AB_BelowCover)) == 0)
            {
                return;
            }
            // MIRROR VANILLA'S OWN GUARD. MapDrawer.MapMeshDirty opens with exactly this
            // check and returns, so during map GENERATION every call - vanilla's and ours -
            // does nothing. The postfix ran anyway, and the carve is the worst possible
            // caller: SetTerrain and SetRoof each fire one, across ~36k cells per basement
            // band, and each one then dispatched (bandCount - 1) Harmony-wrapped re-entries
            // into a method whose first line is a return. On a seven-band map that is on the
            // order of 1.3 million dead dispatches per carve, paid entirely inside the
            // generation window this mod has spent three profiling runs shortening.
            if (Current.ProgramState != ProgramState.Playing || !HasSections(__instance))
            {
                return;
            }
            try
            {
                Map map = MapRef(__instance);
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded)
                {
                    return;
                }
                // Mirror UPWARD, but only as far as the change can actually be SEEN.
                //
                // One step was enough while only one level could look down. With levels
                // stacked, level +2 and +3 see the ground through the open air of the levels
                // between them - but nothing ever dirtied their sections when the ground
                // changed, so they kept whatever they baked the first time they were drawn.
                // Reported as "ground floor mineables disappear on floor 2, and all prior
                // levels' mineables on floor 3": not a masking or translation bug at all,
                // simply a mesh nobody had invalidated since it was built.
                int fromBand = bands.BandOf(loc);
                if (fromBand < 0)
                {
                    return;
                }
                if (ABStacked.On)
                {
                    // Stacked rendering: nothing above prints this floor. Only the cap and the
                    // root fill still read the floor below (rock type, fog), so they alone hear of it.
                    ulong sf = (ulong)MapMeshFlagDefOf.Terrain | (ulong)MapMeshFlagDefOf.Buildings
                        | (ulong)MapMeshFlagDefOf.FogOfWar | (ulong)MapMeshFlagDefOf.Roofs;
                    if ((dirtyFlags & sf) == 0)
                    {
                        return;
                    }
                    mirroring = true;
                    try
                    {
                        ulong keep = (ulong)ABDefOf.AB_BelowStructure;
                        if ((dirtyFlags & ((ulong)MapMeshFlagDefOf.Terrain | (ulong)MapMeshFlagDefOf.Buildings)) != 0)
                        {
                            DirtyCapRockViews(map, bands, loc, fromBand, keep);
                        }
                        for (int b = fromBand + 1; b < bands.bandCount; b++)
                        {
                            IntVec3 above = bands.Translate(loc, b);
                            if (!above.InBounds(map) || bands.InGutter(above))
                            {
                                break;
                            }
                            map.mapDrawer.MapMeshDirty(above, keep, regenAdjacentCells: AtSectionEdge(above), regenAdjacentSections: false);
                            ABStacked.MirrorDirties++;
                            if (!AnyOpenAround(map, bands, above) && !MassAround(map, above))
                            {
                                break;
                            }
                        }
                    }
                    finally
                    {
                        mirroring = false;
                    }
                    return;
                }
                int steps = 0;
                // ⚠ §36c-B1: THE MIRROR SENDS ONLY THE DEDICATED FLAG, NEVER THE VANILLA
                // FLAGS IT RECEIVED. Forwarding vanilla flags rebuilt the above sections'
                // VANILLA layers - ThingsGeneral is the 1.6 atlas bake - for content those
                // layers cannot render; #315 measured that waste at ~15-25 ms per 48-cell
                // burst, and the session's 83-100 ms worst frames were exactly these bursts.
                // A below layer that prints what the floor below holds lists AB_BelowThings;
                // one that misses it goes stale on below changes (the "mineables disappear
                // on floor 2" class), so add it when adding such a layer.
                ulong mirrorFlag = (ulong)ABDefOf.AB_BelowThings;
                // The cap, depth shade, root fill and lower sun shadows read only the floor
                // below's terrain, buildings, fog and roofs; they list AB_BelowStructure, sent
                // only for those, so an item, plant, filth or snow change below leaves them be.
                ulong structureFlags = (ulong)MapMeshFlagDefOf.Terrain | (ulong)MapMeshFlagDefOf.Buildings
                    | (ulong)MapMeshFlagDefOf.FogOfWar | (ulong)MapMeshFlagDefOf.Roofs;
                bool structural = (dirtyFlags & structureFlags) != 0;
                // The projected snow and sand average each cell's eight neighbours, as vanilla's
                // do, so a cover change reaches the sections beside the column.
                bool cover = (dirtyFlags & ((ulong)MapMeshFlagDefOf.Snow | (ulong)MapMeshFlagDefOf.Sand)) != 0;
                ulong upFlags = structural ? mirrorFlag | (ulong)ABDefOf.AB_BelowStructure : mirrorFlag;
                mirroring = true;
                try
                {
                    // A change in this column (fog, terrain, a building) can move the print
                    // anchor of a multi-cell thing at or under it (IsPrintAnchor) to another
                    // footprint cell, possibly in another section - which then keeps its old
                    // mesh and the thing vanishes until something else rebuilds it. Such a
                    // thing gets every section its footprint covers dirtied, on every level
                    // that can look down at it - including THIS level when the thing is below
                    // it (a terrain change on the viewing level moves anchors too). Exactly
                    // the sections it covers, not a 3x3 block, and only for those columns.
                    DirtyMultiCellFootprints(map, bands, loc, fromBand, mirrorFlag);
                    if ((dirtyFlags & ((ulong)MapMeshFlagDefOf.Terrain | (ulong)MapMeshFlagDefOf.Buildings)) != 0)
                    {
                        steps += DirtyCapRockViews(map, bands, loc, fromBand, upFlags);
                    }
                    // Lower sun-shadow skirts read the edifices beside their caster, and a solid caster
                    // borrows its drop from a see-through cell within one of it, so a building change
                    // matters to the shadows wherever a cell within two of the column is see-through.
                    bool buildings = (dirtyFlags & (ulong)MapMeshFlagDefOf.Buildings) != 0;
                    ulong shadowFlag = (ulong)ABDefOf.AB_ShadowMask;
                    bool shadowOnly = false;
                    for (int b = fromBand + 1; b < bands.bandCount; b++)
                    {
                        IntVec3 above = bands.Translate(loc, b);
                        if (!above.InBounds(map) || bands.InGutter(above))
                        {
                            break; // nothing above a gutter column can look down it
                        }
                        bool openAround = AnyOpenAround(map, bands, above);
                        bool openNear = buildings && !openAround && AnyOpenOnRing(map, bands, above, 2);
                        bool edge = AtSectionEdge(above);
                        if (shadowOnly)
                        {
                            // Reached only through see-through cells two from the column on the
                            // floors below: only the shadows here can see the change.
                            if (!openAround && !openNear)
                            {
                                break;
                            }
                            map.mapDrawer.MapMeshDirty(above, shadowFlag, regenAdjacentCells: edge, regenAdjacentSections: false);
                            steps++;
                            continue;
                        }
                        // A structural change also reaches the cells beside the column when a cell
                        // within one of it is see-through: the view's edge fades, the root fill and
                        // the depth shade's rim read the floor below one cell sideways of what they
                        // look through, and any of those cells may be in another section. (The
                        // two-argument overload only does this for Buildings, Fog and Roofs, never
                        // for our flags.)
                        map.mapDrawer.MapMeshDirty(above, upFlags, regenAdjacentCells: structural && openAround && edge,
                            regenAdjacentSections: false);
                        if (cover && openAround && edge)
                        {
                            map.mapDrawer.MapMeshDirty(above, (ulong)ABDefOf.AB_BelowCover, regenAdjacentCells: true,
                                regenAdjacentSections: false);
                        }
                        if (openNear && edge)
                        {
                            // Vanilla marks the neighbours' sections; the shadow mask flag alone
                            // reaches none of our MapMeshDirty patches.
                            map.mapDrawer.MapMeshDirty(above, shadowFlag, regenAdjacentCells: true, regenAdjacentSections: false);
                        }
                        steps++;
                        // The climb goes on while a floor above can see down to the change through
                        // this one. The first step is always taken, as the mountain cap derives from
                        // the floor exactly one below whether or not it is see-through. The view
                        // draws through mass (BuildDepthStack) and shows the floor under it wherever
                        // the mass fill is eroded, so a structural change under mass also climbs when
                        // the next floor has something open to look down from, or more mass. A
                        // see-through cell two from the column carries only the shadows up.
                        if (openAround || (structural && MassAround(map, above) && b + 1 < bands.bandCount
                            && MayLookDown(map, bands, bands.Translate(loc, b + 1))))
                        {
                            continue;
                        }
                        if (!openNear)
                        {
                            break;
                        }
                        shadowOnly = true;
                    }
                }
                finally
                {
                    mirroring = false;
                }
                if (steps > 0)
                {
                    ABPerfStats.NoteMirror(steps);
                }
            }
            catch (Exception e)
            {
                mirroring = false;
                Log.ErrorOnce(ABLog.Tag + " V2: dirty mirror threw: " + e, 762195871);
            }
        }

        /// <summary>
        /// A rock, or a mined floor, changing at <paramref name="loc"/> can change the rock the
        /// cap resolves for the cells one floor up within one cell of it
        /// (SectionLayer_ABMountainCap.CapRockAt reads the cell below and its neighbours),
        /// and so their field, edge tiles and the rim fades within one more cell. When one of
        /// those cells reads the ground rock (mass, or a ground rim tile) and its rock is now
        /// different, the cells within two of loc's column are dirtied on that floor for the
        /// cap and its snow and sand. Mining one rock of a mountain usually leaves every one of
        /// those cells on the same rock, and dirties nothing.
        ///
        /// That floor is drawn again by the views above it. A view looks straight down its own
        /// column, through see-through cells and through mass (BuildDepthStack), and its edge
        /// fades read one cell sideways. So each column within three of loc's is followed up
        /// while its cells are see-through or mass, and a floor is dirtied where a followed
        /// column is see-through on it. Returns the number of floors dirtied.
        /// </summary>
        private static int DirtyCapRockViews(Map map, ABBandMap bands, IntVec3 loc, int fromBand, ulong flag)
        {
            int capBand = fromBand + 1;
            if (capBand <= bands.surfaceBand || capBand >= bands.bandCount)
            {
                return 0;
            }
            IntVec3 cap = bands.Translate(loc, capBand);
            if (!cap.InBounds(map) || bands.InGutter(cap) || !CapRockChangedNear(map, bands, cap))
            {
                return 0;
            }
            // AB_DepthShade is listed by the cap's snow and sand, which follow CapCovers.
            ulong capFlag = flag | (ulong)ABDefOf.AB_DepthShade;
            DirtyBox(map, cap, capFlag);
            int floors = 1;
            const int reach = 3, side = 2 * reach + 1;
            for (int i = 0; i < side * side; i++)
            {
                capViewColumns[i] = true;
            }
            TerrainGrid terrain = map.terrainGrid;
            for (int b = capBand + 1; b < bands.bandCount; b++)
            {
                IntVec3 view = bands.Translate(loc, b);
                bool any = false;
                int minX = int.MaxValue, maxX = int.MinValue, minZ = int.MaxValue, maxZ = int.MinValue;
                for (int dx = -reach; dx <= reach; dx++)
                {
                    for (int dz = -reach; dz <= reach; dz++)
                    {
                        int i = (dx + reach) * side + dz + reach;
                        if (!capViewColumns[i])
                        {
                            continue;
                        }
                        IntVec3 c = new IntVec3(view.x + dx, 0, view.z + dz);
                        bool open = c.InBounds(map) && !bands.InGutter(c) && ABBands.ShowsBelow(terrain.TerrainAt(c));
                        if (!open && !(c.InBounds(map) && !bands.InGutter(c) && SectionLayer_ABMountainCap.CarriesMass(map, c)))
                        {
                            capViewColumns[i] = false;
                            continue;
                        }
                        any = true;
                        if (open)
                        {
                            minX = Math.Min(minX, c.x);
                            maxX = Math.Max(maxX, c.x);
                            minZ = Math.Min(minZ, c.z);
                            maxZ = Math.Max(maxZ, c.z);
                        }
                    }
                }
                if (!any)
                {
                    break;
                }
                if (minX <= maxX)
                {
                    DirtyRect(map, minX, maxX, minZ, maxZ, flag);
                    floors++;
                }
            }
            return floors;
        }

        /// <summary>DirtyCapRockViews' columns still followed up, within three of the change.</summary>
        private static readonly bool[] capViewColumns = new bool[49];

        /// <summary>Dev switch: off dirties whenever a cell near takes its rock from below,
        /// whether or not that rock changed.</summary>
        internal static bool OnlyOnCapRockChange = true;

        /// <summary>Does a cell within one of <paramref name="c"/> take its rock from the floor
        /// below (mass, or a ground rim tile) and resolve a different rock from the last one
        /// worked out for it (<see cref="ABCapMemo.RockChanged"/>)? Records each cell's rock.</summary>
        private static bool CapRockChangedNear(Map map, ABBandMap bands, IntVec3 c)
        {
            // Every cell's rock is recorded, whatever the switches, so the record never misses a
            // change and goes stale.
            ABCapMemo memo = ABCapMemo.Store(map, bands);
            bool changed = false;
            for (int i = 0; i < 9; i++)
            {
                IntVec3 n = i == 8 ? c : c + GenAdj.AdjacentCells[i];
                if (!n.InBounds(map))
                {
                    continue;
                }
                bool reads = SectionLayer_ABMountainCap.ReadsGroundRock(map, bands, n);
                // A cell with no rock recorded yet has never been drawn by the cap (the cap
                // records each rock it draws), so the change counts only if the cap draws it now.
                // With the memo switched off the cap records nothing, so an unknown cell counts.
                bool unknown = false;
                bool rockChanged = memo == null || memo.RockChanged(n, SectionLayer_ABMountainCap.CapRockAtLive(map, n, bands.Slot), out unknown)
                    || (unknown && (!ABCapMemo.Enabled || SectionLayer_ABMountainCap.CapSurfaceAt(map, bands, n, out _)));
                changed |= reads && (rockChanged || !OnlyOnCapRockChange);
            }
            return changed;
        }

        /// <summary>Is any cell exactly <paramref name="radius"/> from <paramref name="c"/>
        /// (outside the gutter) see-through? For when the cells nearer are already known not to be.</summary>
        private static bool AnyOpenOnRing(Map map, ABBandMap bands, IntVec3 c, int radius)
        {
            TerrainGrid terrain = map.terrainGrid;
            for (int dx = -radius; dx <= radius; dx++)
            {
                int step = dx == -radius || dx == radius ? 1 : 2 * radius;
                for (int dz = -radius; dz <= radius; dz += step)
                {
                    IntVec3 n = new IntVec3(c.x + dx, 0, c.z + dz);
                    if (n.InBounds(map) && !bands.InGutter(n) && ABBands.ShowsBelow(terrain.TerrainAt(n)))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>Dirties, once each, every section the cells within two of
        /// <paramref name="c"/> fall in, clipped to the map.</summary>
        internal static void DirtyBox(Map map, IntVec3 c, ulong flag)
        {
            DirtyRect(map, c.x - 2, c.x + 2, c.z - 2, c.z + 2, flag);
        }

        /// <summary>Dirties, once each, every section the rectangle's cells fall in, clipped to
        /// the map.</summary>
        private static void DirtyRect(Map map, int minX, int maxX, int minZ, int maxZ, ulong flag)
        {
            minX = Math.Max(minX, 0);
            maxX = Math.Min(maxX, map.Size.x - 1);
            minZ = Math.Max(minZ, 0);
            maxZ = Math.Min(maxZ, map.Size.z - 1);
            for (int sx = minX / Section.Size; sx <= maxX / Section.Size; sx++)
            {
                for (int sz = minZ / Section.Size; sz <= maxZ / Section.Size; sz++)
                {
                    IntVec3 n = new IntVec3(Math.Max(minX, sx * Section.Size), 0, Math.Max(minZ, sz * Section.Size));
                    map.mapDrawer.MapMeshDirty(n, flag, regenAdjacentCells: false, regenAdjacentSections: false);
                }
            }
        }

        /// <summary>
        /// Can ANY column in this cell's 3x3 neighbourhood still see downward?
        ///
        /// Nine cells, not one, and for exactly the reason
        /// SectionLayer_ABBelowShadows.TryResolveDropsAround already takes nine: the mirrored
        /// passes are NEIGHBOUR-SAMPLING. Terrain edge fades read the eight adjacent
        /// terrains, the fog fan reads eight neighbours' fog, the snow layer averages a
        /// nine-cell kernel, and the sun-shadow caster mask is defined on neighbours
        /// outright. A column that is opaque itself can still be read as a neighbour by an
        /// adjacent column that is not, so stopping the climb on the centre cell alone would
        /// drop invalidations a boundary pass genuinely needs - and boundary artifacts are
        /// the single hardest class of bug to attribute in this codebase.
        ///
        /// Nine terrain reads per band is array indexing plus two reference compares. It buys
        /// back whole section regenerations, so the trade is not close.
        /// </summary>
        private static bool AnyOpenAround(Map map, ABBandMap bands, IntVec3 c)
        {
            TerrainGrid terrain = map.terrainGrid;
            for (int i = 0; i < 9; i++)
            {
                IntVec3 n = i == 8 ? c : c + GenAdj.AdjacentCells[i];
                if (!n.InBounds(map) || bands.InGutter(n))
                {
                    continue;
                }
                if (ABBands.ShowsBelow(terrain.TerrainAt(n)))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>Is <paramref name="c"/> on its section's outer ring, so a neighbour may be in
        /// another section?</summary>
        private static bool AtSectionEdge(IntVec3 c)
        {
            int lx = c.x % Section.Size, lz = c.z % Section.Size;
            return lx == 0 || lz == 0 || lx == Section.Size - 1 || lz == Section.Size - 1;
        }

        /// <summary>Does a cell within one of <paramref name="c"/> carry mass, which the view
        /// draws through?</summary>
        private static bool MassAround(Map map, IntVec3 c)
        {
            for (int i = 0; i < 9; i++)
            {
                if (SectionLayer_ABMountainCap.CarriesMass(map, i == 8 ? c : c + GenAdj.AdjacentCells[i]))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>Can a view on <paramref name="c"/>'s floor look down near it: a see-through
        /// cell or mass within one, outside the gutter?</summary>
        private static bool MayLookDown(Map map, ABBandMap bands, IntVec3 c)
        {
            return c.InBounds(map) && !bands.InGutter(c) && (AnyOpenAround(map, bands, c) || MassAround(map, c));
        }
    }
}

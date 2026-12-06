using System.Text;
using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// The look of the solid cells of an upper floor (#88, #19, #68).
    ///
    /// Two shared predicates drive everything here: <see cref="IsSolidCell"/> (a cell of the
    /// floor that is not see-through: mass, rooftops, plateau ground, laid floors) and
    /// <see cref="IsDropSide"/> (a see-through cell or a gutter row beside one). Links and the
    /// rim read those two, so every solid cell at a drop reads as an edge and nothing else
    /// does. The drop shadow uses IsSolidCell too (<see cref="SectionLayer_ABDepthShade"/>).
    ///
    ///  - Natural rock edifices and fogged cells emit nothing: vanilla wall sprites and fog
    ///    draw them.
    ///  - Mass cells (mountain top and the thin rock rooftop) draw a flat field in the colour
    ///    of the rock's atlas interior, like the top of a vanilla rock wall. Mined floors are
    ///    left to vanilla and treated as plateau ground.
    ///  - At a drop, mass and plateau ground (mined floors included) draw the rock's linked atlas edge tile (lip and
    ///    black outline, with vanilla's corner fillers). A rim cell is rock whatever its
    ///    surface. The built rooftop gets no rock lip.
    ///  - Laid floors are left to vanilla; at a drop they show as a full square, a balcony.
    ///  - One cell in from a rim, the rim's rock fades onto mass and plateau ground with
    ///    vanilla's rough stone edge fade. Plateau ground also fades over the mass beside it
    ///    (vanilla's terrain fade fans).
    ///  - Per-cell rock type comes from the floor below (the standing rock, or a mined
    ///    floor's rock), else the map's rock. Rock with per-cell variant sprites (Better
    ///    Mountains) has no atlas: mass cells draw its rough terrain, with the variant sprite
    ///    at a drop, and plateau ground at a drop gets no lip.
    ///  - Everything draws at the Floor altitude, under conduits, floor coverings and spots.
    ///    The flat rock takes vanilla's stone pollution overlay but no paint; the rough field
    ///    of variant rock takes both.
    /// Kill switch: Rendering; regenerates on terrain, building and fog changes.
    /// </summary>
    [StaticConstructorOnStartup]
    public class SectionLayer_ABMountainCap : SectionLayer
    {
        private static int lowQueue;

        private static bool queueReady;

        private static void EnsureQueue()
        {
            if (queueReady)
            {
                return;
            }
            // The highest queue of any drawn land terrain (vanilla gives each terrain
            // 2000 + renderPrecedence), so a rim cell's own terrain never draws over the cap.
            // Water is left out: its shaders sit in their own queues.
            int terrain = 0;
            foreach (TerrainDef def in DefDatabase<TerrainDef>.AllDefsListForReading)
            {
                if (def != null && !def.dontRender && !def.IsWater)
                {
                    terrain = MaxQ(terrain, def.graphic?.MatSingle);
                }
            }
            if (ShaderDatabase.TerrainHard != null && ShaderDatabase.TerrainHard.renderQueue >= 500)
            {
                terrain = Mathf.Max(terrain, ShaderDatabase.TerrainHard.renderQueue);
            }
            if (terrain < 500)
            {
                terrain = 2000;
            }
            int cutout = ShaderDatabase.Cutout != null ? ShaderDatabase.Cutout.renderQueue : terrain + 450;
            // Above every land terrain, and far enough below the cutout family that the field
            // (lowQueue), the depth shade's rim quad and the pollution fade (+1), tiles (+2), pollution
            // on rim tiles (+3), meadow fades (+4 + up to 38),
            // the rim's rock fade (+43) and the cap snow (+44) all fit under it in that order.
            // Edge shadows (above cutout) draw over all of them.
            lowQueue = Mathf.Min(terrain + 1, cutout - 50);
            queueReady = true;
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

        /// <summary>Probe support: names the fill branch and material the cap
        /// layer would use at one cell, plus the queue relationship against
        /// the cap terrain underlay - so a "wrong look" report pins the
        /// failing stage (branch choice, variant harvest, tint, or queue
        /// inversion) without guesswork.</summary>
        internal static string DebugCapFillInfo(Map sky, Map ground, IntVec3 c)
        {
            try
            {
                EnsureQueue();
                ThingDef rock = GroundRockAt(ground, c) ?? FallbackRock(sky);
                Graphic g = LiveGraphicFor(rock);
                System.Text.StringBuilder sb = new System.Text.StringBuilder();
                sb.Append("fill: rock=").Append(rock?.defName ?? "null")
                    .Append(" graphic=").Append(g?.GetType().Name ?? "null")
                    .Append(" drawSize=").Append(g != null ? g.drawSize.ToString() : "-");
                if (g is Graphic_Linked)
                {
                    Material baseMat = AtlasBaseFor(rock);
                    sb.Append(" branch=atlas baseMat=")
                        .Append(baseMat != null ? baseMat.name : "NULL");
                }
                else
                {
                    Material[] variants = VariantsFor(rock);
                    if (variants != null)
                    {
                        Material chosen = variants[StableCellIndex(c, variants.Length)];
                        Material clone = QueueClone(chosen);
                        sb.Append(" branch=variant count=").Append(variants.Length)
                            .Append(" mat=").Append(chosen != null ? chosen.name : "NULL")
                            .Append(" shader=").Append(chosen != null && chosen.shader != null ? chosen.shader.name : "-")
                            .Append(" color=").Append(chosen != null ? chosen.color.ToString() : "-")
                            .Append(" cloneQueue=").Append(clone != null ? clone.renderQueue : -1);
                    }
                    else
                    {
                        Material flat = AtlasBaseFor(rock);
                        sb.Append(" branch=FALLBACK-FLAT mat=")
                            .Append(flat != null ? flat.name : "NULL");
                    }
                }
                Material capMat = ABDefOf.AB_MountainTop?.graphic?.MatSingle;
                sb.Append(" lowQueue=").Append(lowQueue)
                    .Append(" capTerrainQueue=").Append(capMat != null ? capMat.renderQueue : -1)
                    .Append(" guard=").Append(ABGuard.On(ABGuard.Rendering) ? "on" : "OFF");
                return sb.ToString();
            }
            catch (System.Exception e)
            {
                return "fill probe failed: " + e.Message;
            }
        }

        private static readonly AccessTools.FieldRef<Graphic_Linked, Graphic> SubGraphicRef =
            AccessTools.FieldRefAccess<Graphic_Linked, Graphic>("subGraphic");

        private static readonly AccessTools.FieldRef<Graphic_Random, Graphic[]> SubGraphicsRef =
            AccessTools.FieldRefAccess<Graphic_Random, Graphic[]>("subGraphics");

        /// <summary>The def's LIVE graphic: graphicData.Graphic (lazily rebuilt
        /// from the CURRENT graphicData), NOT the def.graphic field. The field
        /// is baked once at PostLoad and never refreshed - Better Mountains
        /// swaps rockDef.graphicData at startup and vanilla keeps working only
        /// because Thing rendering also reads graphicData.Graphic; reading the
        /// stale field made our fill render the vanilla atlas while the walls
        /// around it rendered BM art (run #53 probe: graphic=
        /// Graphic_LinkedCornerFiller on a BM-swapped Granite).</summary>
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

        /// <summary>The rock's atlas BASE material (the inner graphic of its linked
        /// wrapper, def-tinted). Cached per def and VALIDATED against the def's
        /// live graphic: Better Mountains replaces rockDef.graphicData wholesale
        /// (startup AND whenever its mod settings change), so a def-keyed cache
        /// alone would keep serving the old look after a swap.</summary>
        private static readonly Dictionary<ThingDef, (Graphic graphic, Material mat)> atlasBase =
            new Dictionary<ThingDef, (Graphic, Material)>();

        private static Material AtlasBaseFor(ThingDef rockDef)
        {
            if (rockDef == null)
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
                    Graphic inner = SubGraphicRef(linked);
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

        /// <summary>Variant materials for rocks whose graphic is NOT a linked
        /// atlas - Better Mountains swaps rocks to Graphic_Random with painterly
        /// per-cell variants. Same live-graphic validation as the atlas cache.</summary>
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
                    Graphic[] subs = SubGraphicsRef(random);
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

        /// <summary>Deterministic variant pick per cell: stable across regens
        /// and section boundaries so panning never reshuffles the rocks.</summary>
        private static int StableCellIndex(IntVec3 c, int count)
        {
            int h = (c.x * 73856093) ^ (c.z * 19349663);
            h &= int.MaxValue;
            return h % count;
        }

        /// <summary>Queue-forced clone per atlas submaterial (16 per rock at most).</summary>
        private static readonly Dictionary<Material, Material> queueClones = new Dictionary<Material, Material>();

        private static Material QueueClone(Material source)
        {
            if (source == null)
            {
                return null;
            }
            if (queueClones.TryGetValue(source, out Material clone))
            {
                return clone;
            }
            if (queueClones.Count > 512)
            {
                queueClones.Clear();
            }
            // Edge tiles sit over the field (lowQueue) and the depth shade's rim quad
            // (lowQueue + 1), under the fades, all below the cutout family (see EnsureQueue).
            clone = new Material(source) { renderQueue = lowQueue + 2 };
            queueClones[source] = clone;
            return clone;
        }

        /// <summary>
        /// DEV A/B SWITCH (debug action "AB2: toggle mass field fade") for the retracting
        /// field.
        ///
        /// OFF restores the historical behaviour: the rock field is a full-cell opaque quad.
        /// ON erodes it to the same neighbour rule the atlas tile's link mask uses, so the
        /// fill ends underneath the stylised outline instead of squaring it off.
        ///
        /// The reported symptom, from a night shot of a multi-level mountain: "at the
        /// mountain edges we get both the stylized black border of mineable rock AND the
        /// square texture", compounding once per level because every level draws its own
        /// field. The cause is that vanilla rock is ONLY the atlas tile - its transparent
        /// rounded corners are the silhouette - while we draw an opaque quad underneath and
        /// fill those corners back in.
        /// </summary>
        internal static bool MassFieldFadeEnabled = true;

        /// <summary>
        /// DEV A/B SWITCH (debug action "AB2: toggle mass depth cut") for the multi-level
        /// descent.
        ///
        /// OFF resolves one level per column, the shared descent's own answer. ON keeps
        /// descending THROUGH mass and stops at the first solid floor, drawing each level
        /// deepest-first so a mountain reads as one mass continuing down instead of a stack of
        /// tiers each lying on the next.
        ///
        /// ⚠ THIS IS THE ONE TOGGLE WITH A REAL RUNTIME COST. A column over deep mass emits up
        /// to one fill and one outline PER LEVEL rather than one of each, and section
        /// regeneration is this mod's documented hot spot (the unit of waste is a section
        /// regenerate, not a cell). If a mountainous map ever starts stuttering while panning,
        /// turn this off FIRST - it is the cheapest way to confirm or clear it.
        /// </summary>
        /// <summary>⚠ DEFAULTS ON, ACCEPTED ON LOOK ONLY (run #260, `massDepthCut=True` in the
        /// bisect stamp, three stone types, Mountain+Caves). It briefly defaulted OFF while
        /// the hole bug was open; that is no longer the shipped state.
        ///
        /// ⚠ THE FRAME COST WAS NEVER MEASURED. A column over deep mass emits up to one fill
        /// and one outline PER LEVEL, and section regeneration is this mod's documented hot
        /// spot. If a mountainous map stutters while panning, this is the FIRST switch to
        /// throw - and if it turns out to be the cause, flipping this default back is the
        /// whole fix.</summary>
        internal static bool MassDepthCutEnabled = true;

        /// <summary>Field clones for rock without an atlas: its rough terrain material,
        /// re-queued to draw over the cap terrain, under everything else.</summary>
        private static readonly Dictionary<Material, Material> fieldClones = new Dictionary<Material, Material>();

        private static Material FieldClone(Material source)
        {
            if (source == null)
            {
                return null;
            }
            if (fieldClones.TryGetValue(source, out Material clone))
            {
                return clone;
            }
            if (fieldClones.Count > 512)
            {
                fieldClones.Clear();
            }
            clone = new Material(source) { renderQueue = lowQueue };
            fieldClones[source] = clone;
            return clone;
        }

        /// <summary>Fade-capable field clone. Vanilla's generated stone terrains are
        /// <c>FadeRough</c> (`TerrainDefGenerator_Stone` sets it on both `_Rough` and
        /// `_RoughHewn`), so their materials already honour vertex alpha and carry the rough
        /// alpha-add mask that makes the retreating edge organic rather than a straight
        /// line. The swap below is for MODDED rock that ships a Hard-edged rough terrain:
        /// a Hard shader ignores vertex alpha outright, so without it the fan would render
        /// as a full opaque square and the fix would silently do nothing on that rock.
        /// Kept separate from <see cref="FieldClone"/> so the cap's opaque in-band quads
        /// cannot change shader as a side effect.</summary>
        private static readonly Dictionary<Material, Material> fieldFadeClones = new Dictionary<Material, Material>();

        private static Material FieldFadeClone(Material source)
        {
            if (source == null)
            {
                return null;
            }
            if (fieldFadeClones.TryGetValue(source, out Material clone))
            {
                return clone;
            }
            if (fieldFadeClones.Count > 512)
            {
                fieldFadeClones.Clear();
            }
            clone = new Material(source);
            if (clone.shader == ShaderDatabase.TerrainHard && ShaderDatabase.TerrainFadeRough != null)
            {
                clone.shader = ShaderDatabase.TerrainFadeRough;
                clone.SetTexture(ShaderPropertyIDs.AlphaAddTex, TexGame.AlphaAddTex);
            }
            // Shader assignment RESETS Unity's renderQueue, so this must come after.
            clone.renderQueue = lowQueue;
            fieldFadeClones[source] = clone;
            return clone;
        }

        [ThreadStatic]
        private static bool[] fieldCovered;

        /// <summary>
        /// THE ROCK FIELD FOR ONE MASS CELL - the single implementation, shared by the cap's
        /// own in-band pass and by the cross-level emitter, so the two cannot drift.
        ///
        /// Emitted as a RETRACTING FAN (<see cref="ABNineFan.CoverInterior"/>) rather than a
        /// full-cell quad: the atlas tile drawn on top is transparent outside the rock
        /// outline, and an opaque quad underneath fills those gaps back in, which is what
        /// turned a stylised silhouette into a square. Eroding the fill to the SAME link
        /// rule the tile's mask uses hides it under the art exactly.
        ///
        /// The caller passes its own link rule's answers: the cap uses <see cref="Linked"/>
        /// (any solid cell of the floor), the cross-level emitter counts only mass.
        ///
        /// An all-linked cell yields a fully covered fan, which is geometrically the same
        /// square the quad drew - so mass interiors are unchanged.
        /// </summary>
        internal static bool EmitFieldAt(MapDrawLayer layer, Map map, IntVec3 at, float y, ThingDef rock,
            TerrainDef rough, bool n, bool s, bool e, bool w, bool sw, bool nw, bool ne, bool se, int drop = 0)
        {
            if (layer == null || map == null)
            {
                return false;
            }
            // Linked rock is flat, like the top of a vanilla rock wall; rock without an atlas
            // (Better Mountains variants) keeps its rough terrain.
            bool polluted = DrawsPolluted(map, at);
            bool flatRock = TryFlatRock(rock, out FlatRock flat);
            Material mat = flatRock ? (polluted && flat.fieldPolluted != null ? flat.fieldPolluted : flat.field) : null;
            if (mat == null)
            {
                if (rough == null)
                {
                    return false;
                }
                Material source = TerrainMaterialAt(map, rough, at);
                mat = MassFieldFadeEnabled ? FieldFadeClone(source) : FieldClone(source);
            }
            LayerSubMesh sub = ABProjectedSectionLayer.TerrainSubMesh(layer, mat, drop);
            if (sub == null)
            {
                return false;
            }
            if (!MassFieldFadeEnabled)
            {
                AddTerrainQuad(sub, at, y, White, White);
                return true;
            }
            bool[] covered = fieldCovered ?? (fieldCovered = new bool[9]);
            ABNineFan.CoverInterior(covered, n, s, e, w, sw, nw, ne, se);
            ABNineFan.AddFan(sub, at.x, at.z, y, covered, White, ClearWhite);
            if (flatRock && !polluted)
            {
                EmitPollutionFade(layer, map, at, y, flat, drop, covered);
            }
            return true;
        }

        /// <summary>
        /// COVERAGE FOR A BELOW CELL'S BASE FILL - and WHICH RULE APPLIES DEPENDS ON WHO
        /// DRAWS THE OUTLINE OVER IT. Returns false when nothing will, in which case the
        /// caller must keep its full-cell quad: retracting a fill that nothing covers just
        /// punches a transparent notch.
        ///
        /// ⚠ THE FIRST VERSION OF THIS GATED ON THE DECORATION TEST AND MISSED THE COMMONEST
        /// CASE. The below-terrain mirror asked "is this cell one I emit mass decoration
        /// for?", which carries a `drop > slot` condition that exists to stop the CAP and the
        /// cross-level emitter double-drawing at one level down. That condition belongs to
        /// the DECORATION, not to the FILL. An undug rock outcrop exactly one level below the
        /// viewer therefore kept its hard quad while its own sprite - transparent at the
        /// rounded corners - sat on top, which is the "outcrops still show the floor texture"
        /// report. Two different questions had been collapsed into one gate again.
        ///
        /// A ROCK EDIFICE brings its own outline (the Mineable's sprite, printed by the thing
        /// loop because reaching this code path already proves the cell is unfogged), and
        /// vanilla rock links with rock and the MAP EDGE - never with soil. So it retracts on
        /// the MASS rule. Sky mass is decorated by our own atlas tile,
        /// which uses the CAP's rule, where any solid cell of the floor counts as linked and
        /// no lip is drawn against it. Matching each fill to its own outline's rule is the whole point;
        /// using one rule for both would either square off the outcrops or eat the fill at
        /// every plateau/meadow boundary.
        /// </summary>
        internal static bool TryMassFillCoverage(Map map, IntVec3 c, bool decorated, bool[] covered)
        {
            if (map == null || covered == null || !c.InBounds(map))
            {
                return false;
            }
            Building ed = map.edificeGrid[c];
            if (ed != null
                && (ed.def.mineable
                    || (ed.def.building != null && ed.def.building.isNaturalRock)))
            {
                bool n = MassLinked(map, c + IntVec3.North);
                bool s = MassLinked(map, c + IntVec3.South);
                bool e = MassLinked(map, c + IntVec3.East);
                bool w = MassLinked(map, c + IntVec3.West);
                // ⚠ AN ISOLATED ROCK KEEPS ITS FULL QUAD, and this guard is load-bearing.
                //
                // Nothing is drawn BEHIND a retracted fill: in an open-air column vanilla's
                // terrain layer emits nothing (AB_OpenAir is dontRender), so the fill IS the
                // backdrop and eroding it exposes the map background. On a mass edge that is
                // harmless and in fact desirable - the gap falls exactly where the atlas
                // outline lands, which is black anyway. A lone rock with no linked cardinal
                // erodes to the centre vertex alone, which would ring it with a dark halo
                // instead of the clean terrain vanilla shows. It also has nothing to square
                // off AGAINST: its sprite is the isolated tile, outlined on all four sides.
                if (!(n || s || e || w))
                {
                    return false;
                }
                ABNineFan.CoverInterior(covered, n, s, e, w,
                    MassLinked(map, c + IntVec3.South + IntVec3.West),
                    MassLinked(map, c + IntVec3.North + IntVec3.West),
                    MassLinked(map, c + IntVec3.North + IntVec3.East),
                    MassLinked(map, c + IntVec3.South + IntVec3.East));
                return true;
            }
            if (decorated)
            {
                MassFanCoverage(map, c, covered);
                return true;
            }
            return false;
        }

        /// <summary>Retraction coverage for a mass cell under the CAP's link rule, written
        /// into the caller's scratch. Exposed so the below-terrain mirror can erode its own
        /// base quad on exactly the cells this class then decorates, without restating the
        /// rule and letting it drift.</summary>
        internal static void MassFanCoverage(Map map, IntVec3 source, bool[] covered)
        {
            ABNineFan.CoverInterior(covered,
                Linked(map, source + IntVec3.North),
                Linked(map, source + IntVec3.South),
                Linked(map, source + IntVec3.East),
                Linked(map, source + IntVec3.West),
                Linked(map, source + IntVec3.South + IntVec3.West),
                Linked(map, source + IntVec3.North + IntVec3.West),
                Linked(map, source + IntVec3.North + IntVec3.East),
                Linked(map, source + IntVec3.South + IntVec3.East));
        }

        /// <summary>Terrain-mesh-shaped quad: verts + colors + tris, deliberately NO
        /// uvs - terrain shaders sample world position, and per-quad uvs are the
        /// documented muddy-smear trap. Terrain materials get their own submeshes, so
        /// uv-free and uv-carrying geometry never share one mesh.</summary>
        private static void AddTerrainQuad(LayerSubMesh sub, IntVec3 c, float y,
            Color32 south, Color32 north)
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
            sub.colors.Add(south);
            sub.colors.Add(north);
            sub.colors.Add(north);
            sub.colors.Add(south);
            sub.tris.Add(n);
            sub.tris.Add(n + 1);
            sub.tris.Add(n + 2);
            sub.tris.Add(n);
            sub.tris.Add(n + 2);
            sub.tris.Add(n + 3);
        }

        public SectionLayer_ABMountainCap(Section section) : base(section)
        {
            // Buildings and FogOfWar: a natural rock edifice or fog leaves a cell to vanilla.
            // AB_DepthShade: terrain changing in the next section, which can reach a rock
            // fade here (it reads cells two away).
            relevantChangeTypes = (ulong)MapMeshFlagDefOf.Terrain | (ulong)MapMeshFlagDefOf.Buildings
                | (ulong)MapMeshFlagDefOf.FogOfWar | (ulong)ABDefOf.AB_BelowThings
                | (ulong)ABDefOf.AB_DepthShade;
        }

        public override bool Visible => ABGuard.On(ABGuard.Rendering);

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
                EnsureQueue();
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded)
                {
                    return;
                }
                TerrainGrid grid = map.terrainGrid;
                IntVec3 toGround = new IntVec3(0, 0, -bands.Slot);
                ThingDef fallbackRock = FallbackRock(map);
                // Over terrain, terrain edges and the rock root fill (TerrainScatter), and
                // under conduits, floor coverings and spots, which can stand on a rim cell.
                // The fillers and fades add at most 0.05, far below the next layer.
                float y = AltitudeLayer.Floor.AltitudeFor();
                bool emitted = false;
                foreach (IntVec3 cell in section.CellRect)
                {
                    if (bands.BandOf(cell) <= bands.surfaceBand || bands.InGutter(cell))
                    {
                        continue;
                    }

                    TerrainDef top = grid.TerrainAt(cell);
                    if (ABBands.ShowsBelow(top))
                    {
                        continue;
                    }

                    RimSurface surface = SurfaceOf(grid, cell, top);
                    if (surface == RimSurface.None || surface == RimSurface.Floor
                        || IsNaturalRock(cell.GetEdifice(map)) || map.fogGrid.IsFogged(cell))
                    {
                        continue;
                    }

                    bool n = Linked(map, cell + IntVec3.North);
                    bool e = Linked(map, cell + IntVec3.East);
                    bool s = Linked(map, cell + IntVec3.South);
                    bool w = Linked(map, cell + IntVec3.West);
                    bool nw = Linked(map, cell + IntVec3.North + IntVec3.West);
                    bool ne = Linked(map, cell + IntVec3.North + IntVec3.East);
                    bool sw = Linked(map, cell + IntVec3.South + IntVec3.West);
                    bool se = Linked(map, cell + IntVec3.South + IntVec3.East);
                    int mask = (n ? 1 : 0) | (e ? 2 : 0) | (s ? 4 : 0) | (w ? 8 : 0);
                    ABNineFan.CoverInterior(rimKeep, n, s, e, w, sw, nw, ne, se);
                    if (surface != RimSurface.Mass && mask == 15)
                    {
                        // Ground away from any drop: vanilla draws it; the rim's rock fades onto it.
                        emitted |= EmitRimRockFade(this, map, bands, cell, 0, y, fanCovered,
                            GroundRockAt(map, cell + toGround) ?? fallbackRock);
                        continue;
                    }

                    ThingDef rock = GroundRockAt(map, cell + toGround) ?? fallbackRock;
                    TerrainDef rough = rock?.building?.naturalTerrain ?? fallbackRock?.building?.naturalTerrain;
                    Graphic graphic = LiveGraphicFor(rock);
                    Material atlas = graphic is Graphic_Linked ? AtlasBaseFor(rock) : null;

                    if (surface == RimSurface.Mass)
                    {
                        // The rock field: flat rock for atlas rock, rough terrain otherwise. It retracts
                        // from open sides; an edge cell's rounded atlas corners show the ground the
                        // rock root fill picks there instead, when it picks one.
                        bool rootFillUnder = mask != 15 && atlas != null && SectionLayer_ABRockRootFill.Enabled
                            && SectionLayer_ABRockRootFill.TryPickLedgeGround(map, bands, grid, ABDefOf.AB_MountainTop, cell, out _, out _, out _);
                        if (!rootFillUnder)
                        {
                            emitted |= EmitFieldAt(this, map, cell, y, rock, rough, n, s, e, w, sw, nw, ne, se);
                        }
                        if (mask == 15)
                        {
                            emitted |= EmitMeadowFade(map, grid, cell, y, rimKeep);
                            emitted |= EmitRimRockFade(this, map, bands, cell, 0, y, fanCovered, rock);
                        }
                    }
                    if (mask == 15)
                    {
                        continue;
                    }

                    if (atlas == null)
                    {
                        // Variant rock (Better Mountains): its own per-cell sprite carries the edge.
                        if (surface == RimSurface.Mass)
                        {
                            emitted |= EmitVariantTile(map, rock, graphic, cell, y);
                        }
                        continue;
                    }

                    // Every rim cell is rock: the atlas edge tile for this cell's open sides, its
                    // flat interior the rim colour, whatever the cell's surface.
                    Material tile = QueueClone(MaterialAtlasPool.SubMaterialFromAtlas(atlas, (LinkDirections)mask));
                    if (tile == null)
                    {
                        continue;
                    }
                    LayerSubMesh tileMesh = GetSubMesh(tile);
                    AddQuad(tileMesh, cell.x, cell.z, cell.x + 1, cell.z + 1, y, White, White);
                    emitted = true;
                    AddCornerFillers(tileMesh, map, cell, y, n, e, s, w, nw, ne, sw, se);
                    emitted |= EmitRimPollution(this, map, cell, 0, y, rock, n, e, s, w, nw, ne, sw, se);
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

        /// <summary>The cap's lowest render queue (its field); everything it draws sits in
        /// lowQueue .. lowQueue + 43.</summary>
        internal static int LowQueue
        {
            get
            {
                EnsureQueue();
                return lowQueue;
            }
        }

        /// <summary>True when any cell of the rect lies on an upper floor.</summary>
        internal static bool SectionHasUpperFloor(Map map, ABBandMap bands, CellRect rect)
        {
            return bands.BandOf(new IntVec3(rect.minX, 0, rect.maxZ)) > bands.surfaceBand
                || bands.BandOf(new IntVec3(rect.maxX, 0, rect.maxZ)) > bands.surfaceBand;
        }

        /// <summary>
        /// True on the cells <see cref="Regenerate"/> draws on: an unfogged, solid upper-floor
        /// cell with no natural rock edifice that is mass, or natural ground at a drop whose
        /// rock has an atlas. Laid floors are left to vanilla. Keep in step with Regenerate.
        /// The depth shade and the rock root fill read it; the cap snow and sand read it
        /// through <see cref="CapCovers"/>.
        /// </summary>
        internal static bool CapDrawsOn(Map map, ABBandMap bands, IntVec3 cell)
        {
            if (!cell.InBounds(map) || bands.BandOf(cell) <= bands.surfaceBand || bands.InGutter(cell))
            {
                return false;
            }
            TerrainGrid grid = map.terrainGrid;
            TerrainDef top = grid.TerrainAt(cell);
            if (ABBands.ShowsBelow(top))
            {
                return false;
            }
            RimSurface surface = SurfaceOf(grid, cell, top);
            if (surface == RimSurface.None || surface == RimSurface.Floor
                || IsNaturalRock(cell.GetEdifice(map)) || map.fogGrid.IsFogged(cell))
            {
                return false;
            }
            if (surface == RimSurface.Mass)
            {
                return true;
            }
            if (Linked(map, cell + IntVec3.North) && Linked(map, cell + IntVec3.East)
                && Linked(map, cell + IntVec3.South) && Linked(map, cell + IntVec3.West))
            {
                return false;
            }
            return HasAtlasRock(map, bands, cell);
        }

        /// <summary>True when the rock the cap draws on <paramref name="cell"/> (the rock of the
        /// floor below, else the map's) has a linked atlas, so a rim there is an atlas edge tile.
        /// False for variant rock (Better Mountains).</summary>
        internal static bool HasAtlasRock(Map map, ABBandMap bands, IntVec3 cell)
        {
            ThingDef rock = GroundRockAt(map, cell + new IntVec3(0, 0, -bands.Slot)) ?? FallbackRock(map);
            return LiveGraphicFor(rock) is Graphic_Linked && AtlasBaseFor(rock) != null;
        }

        /// <summary>
        /// <see cref="CapDrawsOn"/>, plus interior plateau ground beside a rim tile, where the cap
        /// draws the rim's rock fade. The cap's snow and sand cover these cells in place of
        /// vanilla's, which draw under the fade.
        /// </summary>
        internal static bool CapCovers(Map map, ABBandMap bands, IntVec3 cell)
        {
            if (CapDrawsOn(map, bands, cell))
            {
                return true;
            }
            if (!cell.InBounds(map) || bands.BandOf(cell) <= bands.surfaceBand || bands.InGutter(cell))
            {
                return false;
            }
            TerrainGrid grid = map.terrainGrid;
            TerrainDef top = grid.TerrainAt(cell);
            if (ABBands.ShowsBelow(top) || SurfaceOf(grid, cell, top) != RimSurface.Ground
                || IsNaturalRock(cell.GetEdifice(map)) || map.fogGrid.IsFogged(cell) || !IsInterior(map, cell))
            {
                return false;
            }
            for (int k = 0; k < 8; k++)
            {
                if (IsRimTileCell(map, bands, cell + MeadowOffsets[k]))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>What the cap draws on a solid upper-floor cell.</summary>
        internal enum RimSurface
        {
            /// <summary>Not drawn: a built rooftop, or a floor on one.</summary>
            None,
            /// <summary>Mountain top or the thin rock rooftop: the rock field everywhere, and a
            /// rock lip at a drop.</summary>
            Mass,
            /// <summary>Natural plateau ground or a mined floor: drawn by vanilla, with a rock lip
            /// at a drop.</summary>
            Ground,
            /// <summary>A floor laid on mass or natural ground. The cap leaves it to vanilla: at a
            /// drop it shows as a full square, a balcony. It still links the rock beside it.</summary>
            Floor,
        }

        internal static RimSurface SurfaceOf(TerrainGrid grid, IntVec3 c, TerrainDef top)
        {
            if (IsMassTerrain(top))
            {
                return RimSurface.Mass;
            }
            TerrainDef under = grid.UnderTerrainAt(c);
            if (under != null)
            {
                return IsMassTerrain(under) || IsNaturalGround(under) || IsMinedFloor(under) ? RimSurface.Floor : RimSurface.None;
            }
            return IsNaturalGround(top) || IsMinedFloor(top) ? RimSurface.Ground : RimSurface.None;
        }

        /// <summary>Terrain the cap draws as rock: mountain top and the thin rock rooftop (it
        /// looks like mountain top, #68). Mined floors keep vanilla's look.</summary>
        internal static bool IsMassTerrain(TerrainDef t)
        {
            return IsCapMassTerrain(t);
        }

        /// <summary>A rock's mining leave-terrain (rough-hewn stone): vanilla draws it, and the
        /// cap treats it as ground, with a rock lip at a drop.</summary>
        internal static bool IsMinedFloor(TerrainDef t)
        {
            return t != null && ABMinedRockLookup.TryGetMinedRockDef(t, out _);
        }

        /// <summary>Sky-band terrain that is mountain mass with no edifice: mountain top and the
        /// thin rock rooftop, which renders as mass (#68).</summary>
        internal static bool IsCapMassTerrain(TerrainDef t)
        {
            return t != null && (t == ABDefOf.AB_MountainTop || t == ABDefOf.AB_ThinRockRooftop);
        }

        /// <summary>The terrain material vanilla would use for <paramref name="def"/> at
        /// <paramref name="sample"/>: polluted when the cell is, and in the cell's paint
        /// colour when <paramref name="def"/> is the cell's own terrain.</summary>
        internal static Material TerrainMaterialAt(Map map, TerrainDef def, IntVec3 sample)
        {
            TerrainGrid grid = map.terrainGrid;
            if (!sample.InBounds(map))
            {
                return grid.GetMaterial(def, false, null);
            }
            bool polluted = DrawsPolluted(map, sample) && def.graphicPolluted != BaseContent.BadGraphic;
            ColorDef color = grid.TerrainAt(sample) == def ? grid.ColorAt(sample) : null;
            return grid.GetMaterial(def, polluted, color);
        }

        private static bool IsNaturalGround(TerrainDef t)
        {
            return IsMeadowGround(t) && t != ABDefOf.AB_RoofSurface;
        }

        private static bool IsNaturalRock(Building b)
        {
            return b != null && (b.def.mineable || (b.def.building != null && b.def.building.isNaturalRock));
        }

        /// <summary>A solid cell of an upper floor: in a band, not a gutter row, and not
        /// see-through (AB_OpenAir or AB_WallTop show the floor below). Mass, rooftops,
        /// plateau ground and laid floors all count.</summary>
        internal static bool IsSolidCell(Map map, IntVec3 c)
        {
            return c.InBounds(map) && IsSolidCell(map, ABBands.CompOf(map), c);
        }

        /// <summary><see cref="IsSolidCell(Map, IntVec3)"/> with the band map in hand.</summary>
        internal static bool IsSolidCell(Map map, ABBandMap bands, IntVec3 c)
        {
            if (!c.InBounds(map))
            {
                return false;
            }
            if (bands != null && bands.InGutter(c))
            {
                return false;
            }
            return !ABBands.ShowsBelow(map.terrainGrid.TerrainAt(c));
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
                cell.x + 0.5f + halfX, cell.z + 0.5f + halfZ, y, White, White);
            return true;
        }

        /// <summary>Linked, for the atlas mask and the field's retraction: off the map
        /// (vanilla's MapEdge link) or any solid cell of the floor - mass, rooftops, plateau
        /// ground and laid floors (#19: a floor on mountain top used to count as a pit, so its
        /// neighbours drew a lip and outline around it). Only a drop - a see-through cell or a
        /// gutter row - is unlinked.</summary>
        internal static bool Linked(Map map, IntVec3 c)
        {
            return !IsDropSide(map, c);
        }

        /// <summary>Plateau floor the mass visually melts into - EVERY natural ground
        /// the sky gen lays on a plateau, not just literal Soil/Gravel: gravel, the
        /// biome's arable terrain (matched by fertility so biome-specific soils
        /// participate), and the rocks' own ROUGH terrain patches (natural=true,
        /// FadeRough). Literal def-matching missed the rough patches, so the fill drew
        /// its wall lip with no fade against them - a hard "wall" seam INSIDE what
        /// should read as one seamless level. Mined-floor leave-terrains (RoughHewn)
        /// are natural=false and not meadow; the cap leaves them to vanilla
        /// (<see cref="IsMinedFloor"/>). Built floors are Hard-edged and deliberately excluded (a hard line
        /// against laid flooring is the vanilla look), and water is excluded outright -
        /// water materials must never be cloned into foreign render queues.</summary>
        internal static bool IsMeadowGround(TerrainDef t)
        {
            if (t == null || t.dontRender || t.IsWater)
            {
                return false;
            }
            if (t == TerrainDefOf.Soil || t == TerrainDefOf.Gravel)
            {
                return true;
            }
            // The built rooftop abuts the mass where a built roof below meets the mountain: it
            // fades into the ledge (Hard-edged, so FadeClone swaps in TerrainFadeRough) instead
            // of ending in a hard line. The thin rock rooftop is not meadow: it draws as mass.
            if (t == ABDefOf.AB_RoofSurface)
            {
                return true;
            }
            if (t.edgeType == TerrainDef.TerrainEdgeType.Hard)
            {
                return false;
            }
            if (t.natural)
            {
                return true;
            }
            return t.fertility > 0f;
        }

        /// <summary>Meadow-fade clones: the meadow terrain's OWN material, re-queued just
        /// above the atlas fill so vanilla's fade fan draws over the rock instead of
        /// being buried under it (the fill deliberately sits above every terrain queue).
        /// The source queue spread (renderPrecedence) is compressed and preserved so
        /// soil still beats gravel where both fade over the same cell - flattening the
        /// spread is the documented stairstep-border trap.</summary>
        private static readonly Dictionary<Material, Material> fadeClones = new Dictionary<Material, Material>();

        private static Material FadeClone(Material source)
        {
            if (source == null)
            {
                return null;
            }
            if (fadeClones.TryGetValue(source, out Material clone))
            {
                return clone;
            }
            if (fadeClones.Count > 512)
            {
                fadeClones.Clear();
            }
            int spread = Mathf.Clamp((source.renderQueue - 2000) / 25, 0, 38);
            int cutout = ShaderDatabase.Cutout != null ? ShaderDatabase.Cutout.renderQueue : lowQueue + 449;
            // Over the tiles (+2) and their pollution (+3), under the rim's rock fade (+43).
            int queue = Mathf.Min(lowQueue + 4 + spread, cutout - 1);
            clone = new Material(source);
            // Hard-edged sources (the rooftop tile) carry a TerrainHard shader that
            // ignores vertex alpha - the fan would render as a full opaque square.
            // Swap to TerrainFadeRough + the rough alpha-add mask, exactly what
            // TerrainDef does when it builds its own FadeRough graphics. Shader
            // assignment resets Unity's renderQueue, so the queue is set AFTER.
            if (clone.shader == ShaderDatabase.TerrainHard && ShaderDatabase.TerrainFadeRough != null)
            {
                clone.shader = ShaderDatabase.TerrainFadeRough;
                clone.SetTexture(ShaderPropertyIDs.AlphaAddTex, TexGame.AlphaAddTex);
            }
            clone.renderQueue = queue;
            fadeClones[source] = clone;
            return clone;
        }

        /// <summary>Fade fans sit this far above the tile quads: the atlas family depth-writes,
        /// so a fan must win the depth test outright.</summary>
        private const float MeadowFadeAltBias = 0.05f;

        private readonly bool[] fanCovered = new bool[9];

        private readonly TerrainDef[] meadowAdj = new TerrainDef[8];

        /// <summary>
        /// THE vanilla fade mechanic at the plateau boundary: each distinct meadow
        /// terrain among the eight neighbours gets its own 9-vertex fan emitted OVER this
        /// mass cell - SectionLayer_Terrain's edge coverage for soil fading onto rough
        /// stone at a vanilla mountain foot, on fog of war's triangulation
        /// (<see cref="ABNineFan.AddFan(LayerSubMesh, int, int, float, bool[], Color32, Color32)"/>), with the meadow's own
        /// world-position-sampled material so the texture continues seamlessly out of
        /// the meadow cell. Replaces the run-44 flat-tone skirt strips, which read as a
        /// painted gradient rather than grass creeping onto rock.
        /// </summary>
        private bool EmitMeadowFade(Map map, TerrainGrid grid, IntVec3 c, float y, bool[] keep)
        {
            return EmitMeadowFadeAt(this, map, grid, c, 0, y, fanCovered, meadowAdj, keep);
        }

        private readonly bool[] rimKeep = new bool[9];

        /// <summary>The neighbour each slot of the fade scratch arrays samples, in order.</summary>
        private static readonly IntVec3[] MeadowOffsets =
        {
            IntVec3.North, IntVec3.South, IntVec3.East, IntVec3.West,
            IntVec3.South + IntVec3.West, IntVec3.North + IntVec3.West,
            IntVec3.North + IntVec3.East, IntVec3.South + IntVec3.East,
        };

        /// <summary>What a fade draws, as vanilla's CellTerrain does: the terrain, its
        /// pollution and its paint. Two neighbours fade in separately when any of them differ.</summary>
        private struct FadeKey
        {
            public TerrainDef def;
            public bool polluted;
            public ColorDef color;

            public bool Same(FadeKey o) => def == o.def && polluted == o.polluted && color == o.color;
        }

        [ThreadStatic]
        private static FadeKey[] fadeKeys;

        private static FadeKey KeyAt(Map map, TerrainDef def, IntVec3 n)
        {
            TerrainGrid grid = map.terrainGrid;
            return new FadeKey
            {
                def = def,
                polluted = DrawsPolluted(map, n) && def.graphicPolluted != BaseContent.BadGraphic,
                color = grid.TerrainAt(n) == def ? grid.ColorAt(n) : null,
            };
        }

        /// <summary>One fan (vanilla's edge coverage, fog of war's triangulation) over
        /// <paramref name="c"/> per distinct key among the
        /// neighbours with a non-null <paramref name="adj"/> slot, above the cap's tile. Each fan
        /// covers the sides its key's neighbours are on. <paramref name="keep"/>,
        /// when given, clears the points on the cell's drop sides (CoverInterior of its links),
        /// so a fade never paints over the lip and outline.</summary>
        private static bool EmitFadeFans(MapDrawLayer layer, Map map, IntVec3 c, int zOffset, float y, bool[] fanCovered,
            TerrainDef[] adj, FadeKey[] keys, bool[] keep)
        {
            bool result = false;
            for (int k = 0; k < 8; k++)
            {
                if (adj[k] == null)
                {
                    continue;
                }
                bool seen = false;
                for (int l = 0; l < k && !seen; l++)
                {
                    seen = adj[l] != null && keys[l].Same(keys[k]);
                }
                if (seen)
                {
                    continue;
                }
                Material material = FadeClone(map.terrainGrid.GetMaterial(keys[k].def, keys[k].polluted, keys[k].color));
                if (material == null)
                {
                    continue;
                }
                bool At(int i) => adj[i] != null && keys[i].Same(keys[k]);
                ABNineFan.Cover(fanCovered, At(0), At(1), At(2), At(3), At(4), At(5), At(6), At(7));
                if (keep != null)
                {
                    for (int i = 0; i < 9; i++)
                    {
                        fanCovered[i] &= keep[i];
                    }
                }
                ABNineFan.AddFan(ABProjectedSectionLayer.TerrainSubMesh(layer, material, zOffset),
                    c.x, c.z, y + MeadowFadeAltBias, fanCovered, White, ClearWhite);
                result = true;
            }
            return result;
        }

        /// <summary>A cell the cap draws an edge tile on.</summary>
        private static bool IsRimTileCell(Map map, ABBandMap bands, IntVec3 c)
        {
            return CapDrawsOn(map, bands, c) && !IsInterior(map, c);
        }

        /// <summary>Per rock: the atlas the colour was read from, the solid texture, the flat
        /// field material and the rim fade material.</summary>
        private struct FlatRock
        {
            public Material atlas;
            public Texture2D tex;
            public Material field;
            public Material fieldPolluted;
            public Material pollutedFade;
            public Material fade;
            public Material fadePolluted;
            public Material rimPolluted;
        }

        private static readonly Dictionary<ThingDef, FlatRock> flatRocks = new Dictionary<ThingDef, FlatRock>();

        /// <summary>The flat rock look of a linked (atlas) rock: a solid texture in the colour of
        /// the atlas's fully linked tile, the flat top of a vanilla rock wall, on vanilla's
        /// TerrainFade shader, which blends by vertex alpha. False for rock without an atlas
        /// (Better Mountains variants), which keep their rough terrain field.</summary>
        private static bool TryFlatRock(ThingDef rock, out FlatRock flat)
        {
            flat = default;
            EnsureQueue();
            if (rock == null || !(LiveGraphicFor(rock) is Graphic_Linked) || ShaderDatabase.TerrainFade == null)
            {
                return false;
            }
            Material atlas = AtlasBaseFor(rock);
            if (atlas == null)
            {
                return false;
            }
            if (flatRocks.TryGetValue(rock, out flat) && flat.atlas == atlas)
            {
                return true;
            }
            // New, or the rock's graphic was swapped (Better Mountains settings). The old set is
            // left alive: meshes not yet regenerated still draw with it. Swaps are rare.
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
                atlas = atlas,
                tex = tex,
                field = new Material(ShaderDatabase.TerrainFade) { name = "AB_FlatRockField_" + rock.defName, mainTexture = tex },
                fade = new Material(ShaderDatabase.TerrainFadeRough ?? ShaderDatabase.TerrainFade) { name = "AB_FlatRockFade_" + rock.defName, mainTexture = tex },
            };
            // Vanilla's rough stone fade: its alpha-add noise texture makes the edge ragged.
            flat.fade.SetTexture(ShaderPropertyIDs.AlphaAddTex, TexGame.AlphaAddTex);
            flat.field.renderQueue = lowQueue; // the field's queue, under the tiles
            flat.fieldPolluted = PollutedFlatRock(rock, tex);
            if (flat.fieldPolluted != null)
            {
                // Pollution fading onto a clean neighbour, as vanilla's terrain edge fans do: the
                // same material with vanilla's rough alpha-add noise, over the field (+0) and under
                // the edge tile (+2).
                flat.pollutedFade = new Material(flat.fieldPolluted) { name = "AB_FlatRockPollutedFade_" + rock.defName, renderQueue = lowQueue + 1 };
                flat.pollutedFade.SetTexture(ShaderPropertyIDs.AlphaAddTex, TexGame.AlphaAddTex);
                // Over a polluted rim tile's flat interior (+3, over the tile at +2).
                flat.rimPolluted = new Material(flat.pollutedFade) { name = "AB_FlatRockRimPolluted_" + rock.defName, renderQueue = lowQueue + 3 };
                // The rim's rock fade onto a polluted cell, at the fade's queue.
                flat.fadePolluted = new Material(flat.pollutedFade) { name = "AB_FlatRockFadePolluted_" + rock.defName, renderQueue = lowQueue + 43 };
            }
            flat.fade.renderQueue = lowQueue + 43; // over the meadow fades, under the cap snow (+44)
            flatRocks[rock] = flat;
            return true;
        }

        /// <summary>The flat rock with vanilla's stone pollution overlay, built as vanilla builds a
        /// rough stone floor's polluted material (TerrainDef.PostLoad with the settings of
        /// TerrainDefGenerator_Stone): TerrainFadeRoughLinearAdd with the rough stone pollution
        /// overlay, on the flat colour in place of the polluted rough texture. Null without
        /// Biotech. The alpha-add noise is left black so the field's retraction under the edge
        /// tile stays exact.</summary>
        private static Material PollutedFlatRock(ThingDef rock, Texture2D tex)
        {
            Shader shader = ModsConfig.BiotechActive ? ShaderTypeDefOf.TerrainFadeRoughLinearAdd?.Shader : null;
            if (shader == null)
            {
                return null;
            }
            Material m = new Material(shader) { name = "AB_FlatRockPolluted_" + rock.defName, mainTexture = tex, renderQueue = lowQueue };
            Texture2D overlay = ContentFinder<Texture2D>.Get("Terrain/Surfaces/RoughStonePollutionOverlay", false);
            if (overlay != null)
            {
                m.SetTexture(ShaderPropertyIDs.BurnTex, overlay);
            }
            m.SetColor(ShaderPropertyIDs.BurnColor, Color.white);
            m.SetVector(ShaderPropertyIDs.BurnScale, Vector2.one);
            m.SetVector(ShaderPropertyIDs.ScrollSpeed, Vector2.zero);
            m.SetColor(ShaderPropertyIDs.PollutionTintColor, Color.white);
            m.SetTexture(ShaderPropertyIDs.AlphaAddTex, Texture2D.blackTexture);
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

        [ThreadStatic]
        private static bool[] pollutionCovered;

        /// <summary>On a clean mass cell, the polluted flat rock of mass neighbours fading in with
        /// vanilla's edge coverage on fog of war's triangulation, as vanilla fades polluted
        /// terrain onto clean terrain. Polluted rim tiles count only on a rim tile: on an interior
        /// cell the rim's rock fade already brings their pollution in.
        /// A neighbour under a floor-covering edifice or fog does not fade, as vanilla counts
        /// one under such an edifice as Underwall.</summary>
        private static void EmitPollutionFade(MapDrawLayer layer, Map map, IntVec3 at, float y, FlatRock flat, int drop, bool[] field)
        {
            if (flat.pollutedFade == null)
            {
                return;
            }
            ABBandMap bands = ABBands.CompOf(map);
            bool atRim = bands != null && IsRimTileCell(map, bands, at);
            bool At(IntVec3 n) => PollutesNeighbours(map, bands, n) && (atRim || bands == null || !IsRimTileCell(map, bands, n));
            bool[] covered = pollutionCovered ?? (pollutionCovered = new bool[9]);
            ABNineFan.Cover(covered, At(at + IntVec3.North), At(at + IntVec3.South), At(at + IntVec3.East), At(at + IntVec3.West),
                At(at + IntVec3.South + IntVec3.West), At(at + IntVec3.North + IntVec3.West),
                At(at + IntVec3.North + IntVec3.East), At(at + IntVec3.South + IntVec3.East));
            for (int i = 0; i < 9; i++)
            {
                covered[i] &= field[i]; // never past the field, which stops at the rock outline
            }
            if (!ABNineFan.Any(covered))
            {
                return;
            }
            ABNineFan.AddFan(ABProjectedSectionLayer.TerrainSubMesh(layer, flat.pollutedFade, drop), at.x, at.z, y, covered, White, ClearWhite);
        }

        /// <summary>The flat rock field material for <paramref name="rock"/>, polluted when asked
        /// and available, or null when the rock has no atlas.</summary>
        internal static Material FlatRockField(ThingDef rock, bool polluted = false)
        {
            if (!TryFlatRock(rock, out FlatRock flat))
            {
                return null;
            }
            return polluted && flat.fieldPolluted != null ? flat.fieldPolluted : flat.field;
        }

        private static readonly Dictionary<(ThingDef, int, bool), Material> flatRockQueued = new Dictionary<(ThingDef, int, bool), Material>();

        /// <summary>The flat rock field at <paramref name="queueOf"/>'s render queue, for a view
        /// that orders it as the terrain it replaces. Null when the rock has no atlas.</summary>
        internal static Material FlatRockField(ThingDef rock, Material queueOf, bool polluted)
        {
            Material field = FlatRockField(rock, polluted);
            if (field == null || queueOf == null)
            {
                return field;
            }
            var key = (rock, queueOf.renderQueue, polluted);
            if (!flatRockQueued.TryGetValue(key, out Material m) || m == null || m.mainTexture != field.mainTexture)
            {
                // A stale clone (after an atlas swap) is left alive like the flat rock it came from.
                m = new Material(field) { renderQueue = queueOf.renderQueue };
                flatRockQueued[key] = m;
            }
            return m;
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
        private static bool[] rimNeighbours, rimNeighboursPolluted;

        /// <summary>
        /// The inner edge of the rim: on an interior mass or ground cell beside a rim tile, the
        /// rim's flat rock fades in on vanilla's terrain edge fan, as rough stone fades onto
        /// soil at a vanilla mountain foot. The material is vanilla's TerrainFadeRough, whose
        /// noise texture makes the edge ragged. The rim tiles themselves stay flat rock.
        /// </summary>
        internal static bool EmitRimRockFade(MapDrawLayer layer, Map map, ABBandMap bands, IntVec3 c, int zOffset, float y,
            bool[] fanCovered, ThingDef rock)
        {
            if (rock == null)
            {
                return false;
            }
            bool[] rim = rimNeighbours ?? (rimNeighbours = new bool[8]);
            bool[] polluted = rimNeighboursPolluted ?? (rimNeighboursPolluted = new bool[8]);
            bool anyClean = false, anyPolluted = false;
            for (int k = 0; k < 8; k++)
            {
                IntVec3 n = c + MeadowOffsets[k];
                rim[k] = IsRimTileCell(map, bands, n);
                polluted[k] = rim[k] && DrawsPolluted(map, n);
                anyPolluted |= polluted[k];
                anyClean |= rim[k] && !polluted[k];
            }
            if (!anyClean && !anyPolluted)
            {
                return false;
            }
            if (!TryFlatRock(rock, out FlatRock flat))
            {
                return false;
            }
            if (anyPolluted && flat.fadePolluted == null)
            {
                // No polluted variant: every rim tile fades in clean.
                for (int k = 0; k < 8; k++)
                {
                    polluted[k] = false;
                }
                anyPolluted = false;
                anyClean = true;
            }
            // Each rim tile fades in as it draws, as vanilla fades a neighbour in its own polluted
            // or clean material: a polluted rim carries its pollution onto a clean cell, and a
            // clean rim fades clean rock onto a polluted one.
            if (anyClean)
            {
                for (int k = 0; k < 8; k++)
                {
                    rim[k] &= !polluted[k];
                }
                ABNineFan.Cover(fanCovered, rim[0], rim[1], rim[2], rim[3], rim[4], rim[5], rim[6], rim[7]);
                ABNineFan.AddPie(ABProjectedSectionLayer.TerrainSubMesh(layer, flat.fade, zOffset),
                    c.x, c.z, y + MeadowFadeAltBias, fanCovered, White, ClearWhite);
            }
            if (anyPolluted)
            {
                ABNineFan.Cover(fanCovered, polluted[0], polluted[1], polluted[2], polluted[3], polluted[4], polluted[5], polluted[6], polluted[7]);
                ABNineFan.AddPie(ABProjectedSectionLayer.TerrainSubMesh(layer, flat.fadePolluted, zOffset),
                    c.x, c.z, y + MeadowFadeAltBias, fanCovered, White, ClearWhite);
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
        /// (<see cref="FlatRock.rimPolluted"/>), drawn at <paramref name="c"/> shifted by
        /// <paramref name="zOffset"/> (the view from a floor above passes its drop).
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
        internal static bool EmitRimPollution(MapDrawLayer layer, Map map, IntVec3 c, int zOffset, float y, ThingDef rock,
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

            LayerSubMesh sub = ABProjectedSectionLayer.TerrainSubMesh(layer, flat.rimPolluted, zOffset);
            // Lifted like the fades: the tile under it writes depth at y.
            float vy = y + MeadowFadeAltBias;
            int cols = xs.Count, rows = zs.Count;
            int v0 = sub.verts.Count;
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

        /// <summary>A solid cell whose four sides are all linked: the cap draws no rim there.</summary>
        private static bool IsInterior(Map map, IntVec3 c)
        {
            return Linked(map, c + IntVec3.North) && Linked(map, c + IntVec3.East)
                && Linked(map, c + IntVec3.South) && Linked(map, c + IntVec3.West);
        }

        /// <summary>Static form, so the see-below view can emit the same fans one or more
        /// bands up. Scratch arrays come from the caller rather than being allocated per
        /// cell - this runs for every mass cell of every section bake.</summary>
        internal static bool EmitMeadowFadeAt(MapDrawLayer layer, Map map, TerrainGrid grid, IntVec3 c, int zOffset, float y, bool[] fanCovered, TerrainDef[] adj, bool[] keep = null)
        {
            for (int i = 0; i < 8; i++)
            {
                adj[i] = MeadowAt(map, grid, c + MeadowOffsets[i]);
            }
            bool flag = false;
            for (int i = 0; i < 8; i++)
            {
                if (flag)
                {
                    break;
                }

                flag = adj[i] != null;
            }

            if (!flag)
            {
                return false;
            }

            // Stone border rule: where the mass touches both the built rooftop and other
            // neighbours, or meadow and something that is neither, only one kind fades in, so
            // two fades never stack on one ledge cell. A drop (see-through or gutter) does not
            // count: the fade only covers the side its own neighbour is on, and the lip on the
            // drop side stays.
            bool otherNeighbour = false;
            bool rooftopNeighbour = false;
            bool meadowNeighbour = false;
            for (int j = 0; j < 8; j++)
            {
                IntVec3 n = c + GenAdj.AdjacentCells[j];
                if (!IsSolidCell(map, n) || IsMassCell(map, grid, n) || IsMinedFloor(grid.TerrainAt(n)))
                {
                    continue;
                }
                TerrainDef t = grid.TerrainAt(n);
                if (t == ABDefOf.AB_RoofSurface)
                {
                    rooftopNeighbour = true;
                }
                else if (IsMeadowGround(t))
                {
                    meadowNeighbour = true;
                }
                else
                {
                    otherNeighbour = true;
                }
            }

            FadeKey[] keys = fadeKeys ?? (fadeKeys = new FadeKey[8]);
            for (int k = 0; k < 8; k++)
            {
                TerrainDef meadow = adj[k];
                if (meadow == null)
                {
                    continue;
                }
                bool blocked = meadow == ABDefOf.AB_RoofSurface
                    ? meadowNeighbour || otherNeighbour
                    : otherNeighbour || rooftopNeighbour;
                if (StoneBorderRule && blocked)
                {
                    adj[k] = null;
                    continue;
                }
                keys[k] = KeyAt(map, meadow, c + MeadowOffsets[k]);
            }
            return EmitFadeFans(layer, map, c, zOffset, y, fanCovered, adj, keys, keep);
        }

        /// <summary>The neighbour's terrain when it is meadow ground the fade may sample,
        /// else null. Mirrors vanilla's Underwall rule: a coversFloor edifice owns its
        /// cell's look, so nothing fades out of it.</summary>
        private static TerrainDef MeadowAt(Map map, TerrainGrid grid, IntVec3 n)
        {
            if (!n.InBounds(map))
            {
                return null;
            }
            TerrainDef t = grid.TerrainAt(n);
            if (!IsMeadowGround(t))
            {
                return null;
            }
            Building ed = map.edificeGrid[n];
            if (ed != null && ed.def.coversFloor)
            {
                return null;
            }
            return t;
        }

        internal static readonly Color32 EdgeShadowed = new Color32(195, 195, 195, byte.MaxValue);

        /// <summary>Whether solid cell <paramref name="n"/> casts the drop shadow onto a wall
        /// top beside it: only mass and natural ground or floors on them do. A built rooftop
        /// ends on its walls' tops at the same height.</summary>
        internal static bool CastsOntoWallTop(Map map, TerrainGrid grid, IntVec3 n)
        {
            return IsMassCell(map, grid, n) || SurfaceOf(grid, n, grid.TerrainAt(n)) != RimSurface.None;
        }

        /// <summary>
        /// The mass SILHOUETTE for one cell, emitted into ANOTHER layer at a z offset.
        ///
        /// Exists because a mountain on a lower level used to read as flat ground from above.
        /// The see-below view can reproduce terrain and things, but the thing that makes a
        /// mass look like a mountain - the atlas edge tile's pale top lip and dark outline,
        /// plus the corner fillers - is emitted by THIS layer into the mass' own band's
        /// section mesh, which is invisible from any other level. Diagnosed from a below-
        /// layer report: the submeshes showed substituted rough stone and no edge material at
        /// all, so nothing was failing to print - the decoration simply lived elsewhere.
        ///
        /// Interior cells (mask 15) draw no tile: the field under them already reads as rock.
        /// They get only the meadow and rim rock fades. Cells holding natural rock
        /// return false too - their own wall sprite carries the edge, and the below view
        /// prints that itself.
        /// </summary>
        internal static bool EmitMassSilhouetteAt(MapDrawLayer layer, Map map, IntVec3 source, int zOffset, float altitude, bool[] fanScratch, TerrainDef[] adjScratch)
        {
            if (layer == null || map == null || !ABGuard.On(ABGuard.Rendering))
            {
                return false;
            }
            ABBandMap bands = ABBands.CompOf(map);
            if (bands == null || !bands.Banded)
            {
                return false;
            }
            TerrainGrid grid = map.terrainGrid;
            if (!IsMassCell(map, grid, source) || IsNaturalRock(map.edificeGrid[source]))
            {
                return false;
            }

            EnsureQueue();
            ThingDef rock = GroundRockAt(map, source + new IntVec3(0, 0, -bands.Slot)) ?? FallbackRock(map);
            if (!(LiveGraphicFor(rock) is Graphic_Linked))
            {
                return false;
            }
            Material atlas = AtlasBaseFor(rock);
            if (atlas == null)
            {
                return false;
            }

            bool n = Linked(map, source + IntVec3.North);
            bool e = Linked(map, source + IntVec3.East);
            bool s = Linked(map, source + IntVec3.South);
            bool w = Linked(map, source + IntVec3.West);
            int mask = (n ? 1 : 0) | (e ? 2 : 0) | (s ? 4 : 0) | (w ? 8 : 0);
            if (mask == 15)
            {
                // Interior: the field below already reads as rock; only the fades go on top.
                if (fanScratch == null || adjScratch == null)
                {
                    return false;
                }
                bool faded = EmitMeadowFadeAt(layer, map, grid, source, zOffset, altitude, fanScratch, adjScratch);
                return EmitRimRockFade(layer, map, bands, source, zOffset, altitude, fanScratch, rock) | faded;
            }
            Material tile = QueueClone(MaterialAtlasPool.SubMaterialFromAtlas(atlas, (LinkDirections)mask));
            LayerSubMesh tileMesh = tile != null ? layer.GetSubMesh(tile) : null;
            if (tileMesh == null)
            {
                return false;
            }

            IntVec3 at = new IntVec3(source.x, source.y, source.z + zOffset);
            AddQuad(tileMesh, at.x, at.z, at.x + 1, at.z + 1, altitude, White, White);
            bool nw = Linked(map, source + IntVec3.North + IntVec3.West);
            bool ne = Linked(map, source + IntVec3.North + IntVec3.East);
            bool sw = Linked(map, source + IntVec3.South + IntVec3.West);
            bool se = Linked(map, source + IntVec3.South + IntVec3.East);
            AddCornerFillers(tileMesh, map, at, altitude, n, e, s, w, nw, ne, sw, se);
            // In source coordinates on the projected mesh, like the fades.
            EmitRimPollution(layer, map, source, zOffset, altitude, rock, n, e, s, w, nw, ne, sw, se);
            return true;
        }

        /// <summary>Vanilla's corner fillers for an edge tile: one at each corner whose sides
        /// and diagonal are linked, filling the atlas tile's rounded-away corner.</summary>
        private static void AddCornerFillers(LayerSubMesh tileMesh, Map map, IntVec3 at, float y,
            bool n, bool e, bool s, bool w, bool nw, bool ne, bool sw, bool se)
        {
            if (!CornerFillersEnabled)
            {
                return;
            }
            if (sw && s && w)
            {
                AddCornerFiller(tileMesh, map, at, -1, -1, y, White);
            }
            if (nw && n && w)
            {
                AddCornerFiller(tileMesh, map, at, -1, 1, y, White);
            }
            if (ne && n && e)
            {
                AddCornerFiller(tileMesh, map, at, 1, 1, y, White);
            }
            if (se && s && e)
            {
                AddCornerFiller(tileMesh, map, at, 1, -1, y, White);
            }
        }

        /// <summary>A cell continues the mass when it holds natural rock (wall) or is
        /// itself an open mass cell (mountain top or thin rock rooftop).</summary>
        internal static bool IsMassCell(Map map, TerrainGrid grid, IntVec3 c)
        {
            Building ed = map.edificeGrid[c];
            if (IsNaturalRock(ed))
            {
                return true;
            }
            TerrainDef t = grid.TerrainAt(c);
            return IsMassTerrain(t);
        }

        /// <summary>The GROUND map's rock def at (or beside) the column: the standing
        /// mountain rock below, else the nearest one within a cardinal step, else the
        /// leave-terrain of a mined ground cell. Regen-time reads only.</summary>
        private static ThingDef GroundRockAt(Map ground, IntVec3 c)
        {
            if (ground == null || ground.Disposed || !c.InBounds(ground))
            {
                return null;
            }
            Building ed = ground.edificeGrid[c];
            if (IsHostStone(ed?.def))
            {
                return ed.def;
            }
            if (ABMinedRockLookup.TryGetMinedRockDef(ground.terrainGrid.TerrainAt(c), out ThingDef mined))
            {
                return mined;
            }
            IntVec3[] adj = GenAdj.AdjacentCells;
            for (int i = 0; i < adj.Length; i++)
            {
                IntVec3 n = c + adj[i];
                if (!n.InBounds(ground))
                {
                    continue;
                }
                Building nEd = ground.edificeGrid[n];
                if (IsHostStone(nEd?.def))
                {
                    return nEd.def;
                }
            }
            return null;
        }

        /// <summary>
        /// Host STONE only - never an ore, and never a rock without generated rough
        /// terrain.
        ///
        /// Ore is embedded IN stone: the mountain top above a vein is that host stone,
        /// not the vein. More importantly `TerrainDefGenerator_Stone.ImpliedTerrainDefs`
        /// only builds the `_Rough` / `_RoughHewn` terrains for
        /// `isNaturalRock &amp;&amp; !isResourceRock`, so **ore defs have a null
        /// `building.naturalTerrain`**. Typing a cell from an ore therefore left the
        /// field underlay with no terrain material to draw and fell through to an atlas
        /// fallback that rendered the whole sheet per cell - the "compacted steel looks
        /// like text" report. Requiring naturalTerrain here makes that unrepresentable
        /// rather than merely unlikely.
        /// </summary>
        private static bool IsHostStone(ThingDef def)
        {
            return def != null && def.mineable && def.building != null
                && !def.building.isResourceRock && def.building.naturalTerrain != null;
        }

        private static ThingDef FallbackRock(Map map)
        {
            try
            {
                // §99.A: every rock that can appear on ANY band, not just the tile's list.
                // Once bands carry their own stone, a band rock missing from this set would
                // render the cap with no material at all (rule 34).
                foreach (ThingDef rock in ABBandRocks.AllRocksOnMap(map))
                {
                    return rock;
                }
            }
            catch
            {
                // world data unavailable mid-gen
            }
            return ThingDefOf.Granite;
        }

        /// <summary>Dev A/B switch (debug action "AB: toggle cap corner fillers"):
        /// gates the vanilla-mirror filler pass so an artifact can be isolated to
        /// it (off = bare atlas tiles, baked rounding visible at every junction).</summary>
        internal static bool CornerFillersEnabled = true;

        /// <summary>Vanilla Graphic_LinkedCornerFiller geometry: CoverOffsetDist
        /// (DistCenterCorner - CoverSizeCornerCorner / 2) works out to exactly a
        /// quarter cell, so each 0.5 x 0.5 filler is the quarter-cell square at
        /// its corner, nudged 0.09 north like vanilla's ShiftUp vector.</summary>
        private const float FillerCornerOffset = 0.25f;

        /// <summary>Fillers sit this far above the tile quads; the atlas family
        /// depth-writes (cutout), so the bias orders them over the tiles by the
        /// same mechanism NorthAltBias orders row seams (run-19).</summary>
        private const float FillerAltBias = 0.03f;

        /// <summary>One vanilla corner filler; dx/dz pick the corner (+-1 each).
        /// Off-map diagonals shift the quad a full cell outward at five times
        /// the size, vanilla's map-edge rule, so no rounding shows against the
        /// off-map surround.</summary>
        private static void AddCornerFiller(LayerSubMesh sub, Map map, IntVec3 c, int dx, int dz, float y, Color32 color)
        {
            float num = (float)c.x + 0.5f + (float)dx * 0.25f;
            float num2 = (float)c.z + 0.5f + (float)dz * 0.25f + 0.09f;
            float num3 = 0.5f;
            float num4 = 0.5f;
            IntVec3 c2 = new IntVec3(c.x + dx, 0, c.z + dz);
            if (!c2.InBounds(map))
            {
                if (c2.x < 0)
                {
                    num--;
                    num3 *= 5f;
                }

                if (c2.z < 0)
                {
                    num2--;
                    num4 *= 5f;
                }

                if (c2.x >= map.Size.x)
                {
                    num++;
                    num3 *= 5f;
                }

                if (c2.z >= map.Size.z)
                {
                    num2++;
                    num4 *= 5f;
                }
            }

            float num5 = num2 - num4 * 0.5f;
            if (SouthFillerStretch && dz < 0 && c2.z >= 0)
            {
                num5 -= 0.09f;
            }

            float x0 = num - num3 * 0.5f, x1 = num + num3 * 0.5f, z1 = num2 + num4 * 0.5f;
            if (c2.InBounds(map))
            {
                // Inside the map, keep the filler in its cell: vanilla's north shift and south
                // stretch would lay a strip of flat rock on the neighbour, which here can be an
                // interior cell that is not rock-tiled.
                x0 = Mathf.Max(x0, c.x);
                x1 = Mathf.Min(x1, c.x + 1);
                num5 = Mathf.Max(num5, c.z);
                z1 = Mathf.Min(z1, c.z + 1);
            }
            AddCornerQuad(sub, x0, num5, x1, z1, y + 0.03f, color);
        }

        /// <summary>Vanilla CornerFillUVs: all four verts sample the tile's solid
        /// point (0.5, 0.6) - the filler is a flat-toned square.</summary>
        private static readonly Vector2 CornerFillUV = new Vector2(0.5f, 0.6f);

        private static void AddCornerQuad(LayerSubMesh sub, float x0, float z0, float x1, float z1,
            float y, Color32 color)
        {
            int vi = sub.verts.Count;
            sub.verts.Add(new Vector3(x0, y, z0));
            sub.verts.Add(new Vector3(x0, y + NorthAltBias, z1));
            sub.verts.Add(new Vector3(x1, y + NorthAltBias, z1));
            sub.verts.Add(new Vector3(x1, y, z0));
            for (int i = 0; i < 4; i++)
            {
                sub.uvs.Add(CornerFillUV);
                sub.colors.Add(color);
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

        /// <summary>
        /// THE MASS ITSELF, DRAWN FROM ANY DEPTH. Rock at every level.
        ///
        /// <see cref="EmitMassSilhouetteAt"/> adds a LIP to mass the cap is already drawing
        /// in its own band, and it opens with three guards that are right there and fatal
        /// here:
        ///   1. it returns false when the cell has a mineable edifice ("its own sprite draws
        ///      the edge") - but from two levels up that sprite is FOGGED and never printed;
        ///   2. it returns false for non-linked graphics ("variant-mode rocks have no lip") -
        ///      which is every rock once Better Mountains is installed, and is exactly why
        ///      the reported bug was BM-only;
        ///   3. it re-derives its rock from one Slot BELOW the cell handed in - correct when
        ///      the caller passes a sky cell, wrong when it passes an already-descended one.
        ///
        /// Routing the first attempt at this fix through that method meant it could never
        /// fire. This draws the mass rather than its outline, and carries none of those
        /// three assumptions.
        ///
        /// NO FOG TEST, deliberately: the caller has already established the cell is fogged,
        /// and that is precisely when this is needed. An undug mountain should read as rock
        /// from EVERY level, not as rock at +1 (where the cap reaches) and grey fog above it.
        /// </summary>
        internal static bool EmitMassRepresentationAt(MapDrawLayer layer, Map map,
            IntVec3 source, int zOffset, float altitude)
        {
            if (layer == null || map == null || !ABGuard.On(ABGuard.Rendering))
            {
                return false;
            }
            ThingDef rock = MassRockAt(map, source);
            if (rock == null)
            {
                return false; // not mass - the fog fan alone is right for open ground
            }
            EnsureQueue();
            IntVec3 at = new IntVec3(source.x, source.y, source.z + zOffset);
            bool emitted = false;

            // Links first, cardinals AND diagonals. The mask is derived from the GROUND
            // map's own mass rather than from the cap's per-band grids, which is what lets
            // this work at an arbitrary depth - and the FIELD is now eroded to the same rule,
            // so both must read one set of answers.
            bool n0 = MassLinked(map, source + IntVec3.North);
            bool e0 = MassLinked(map, source + IntVec3.East);
            bool s0 = MassLinked(map, source + IntVec3.South);
            bool w0 = MassLinked(map, source + IntVec3.West);
            bool nw = MassLinked(map, source + IntVec3.North + IntVec3.West);
            bool ne = MassLinked(map, source + IntVec3.North + IntVec3.East);
            bool sw = MassLinked(map, source + IntVec3.South + IntVec3.West);
            bool se = MassLinked(map, source + IntVec3.South + IntVec3.East);
            int mask = (n0 ? 1 : 0) | (e0 ? 2 : 0) | (s0 ? 4 : 0) | (w0 ? 8 : 0);

            // The field: the same one the cap lays down in its own band (flat for atlas rock,
            // the rock's rough terrain otherwise), from the host stone for ore.
            //
            // ⚠ AN ORE DEF HAS NO naturalTerrain (TerrainDefGenerator_Stone only builds the
            // _Rough terrains for isNaturalRock && !isResourceRock), and MassRockAt hands
            // back whatever edifice stands in the cell - ore included. Falling back to the
            // HOST stone beside it keeps every mass cell floored, which the mask-15 skip
            // below depends on: skipping the interior tile is only safe when something else
            // is already covering the cell.
            TerrainDef rough = rock.building?.naturalTerrain
                ?? GroundRockAt(map, source)?.building?.naturalTerrain
                ?? FallbackRock(map)?.building?.naturalTerrain;
            ThingDef flatRock = rock.building?.naturalTerrain != null ? rock : GroundRockAt(map, source) ?? FallbackRock(map);
            bool fieldDrawn = EmitFieldAt(layer, map, source, altitude, flatRock, rough,
                n0, s0, e0, w0, sw, nw, ne, se, zOffset);
            emitted |= fieldDrawn;

            Graphic live = LiveGraphicFor(rock);
            if (!(live is Graphic_Linked))
            {
                // Variant mode (Better Mountains). Same StableCellIndex the cap uses, so a
                // column does not reshuffle its rocks as the player changes level.
                Material[] variants = VariantsFor(rock);
                if (variants != null && variants.Length > 0)
                {
                    Material vmat = QueueClone(variants[StableCellIndex(source, variants.Length)]);
                    LayerSubMesh vsub = vmat != null ? layer.GetSubMesh(vmat) : null;
                    if (vsub != null)
                    {
                        Vector2 ds = live != null ? live.drawSize : Vector2.one;
                        float hw = Mathf.Max(ds.x, 1f) * 0.5f;
                        float hh = Mathf.Max(ds.y, 1f) * 0.5f;
                        AddQuad(vsub, at.x + 0.5f - hw, at.z + 0.5f - hh,
                            at.x + 0.5f + hw, at.z + 0.5f + hh, altitude + 0.02f, White, White);
                        emitted = true;
                    }
                }
                return emitted;
            }

            // Linked mode (vanilla rock): the atlas tile for this cell's neighbour mask. The
            // mask is derived from the GROUND map's own mass rather than from the cap's
            // per-band grids, which is what lets this work at an arbitrary depth.
            //
            // ⚠ AN ATLAS TILE IS HALF OF VANILLA'S LINKED DRAWER, NOT ALL OF IT. Every tile
            // in the rock atlas has its four corners ROUNDED AWAY; vanilla covers that with
            // Graphic_LinkedCornerFiller's quarter-cell fillers, and the cap's own in-band
            // pass mirrors them. Emitting bare tiles here reproduced the rounding across a
            // whole mass interior: a grid of pale pillows separated by dark diamonds at
            // every four-cell junction, reported as "corners on the inner bound, it looks
            // like holes". BM players never saw it because BM rock returns above, in the
            // variant branch - which is why the regression shipped with the BM support and
            // is the exact inverse of the bug that support fixed.
            Material baseMat = AtlasBaseFor(rock);
            if (baseMat == null)
            {
                return emitted;
            }
            if (mask == 15 && fieldDrawn)
            {
                // Interior, same rule the cap applies in its own band: no tile, the field alone
                // (flat rock, or rough terrain for variant rock) is the interior.
                return emitted;
            }
            Material tile = QueueClone(
                MaterialAtlasPool.SubMaterialFromAtlas(baseMat, (LinkDirections)mask));
            LayerSubMesh tsub = tile != null ? layer.GetSubMesh(tile) : null;
            if (tsub == null)
            {
                return emitted;
            }
            AddQuad(tsub, at.x, at.z, at.x + 1, at.z + 1, altitude + 0.02f, White, White);
            emitted = true;
            if (CornerFillersEnabled)
            {
                if (sw && s0 && w0)
                {
                    AddCornerFiller(tsub, map, at, -1, -1, altitude + 0.02f, White);
                }
                if (nw && n0 && w0)
                {
                    AddCornerFiller(tsub, map, at, -1, 1, altitude + 0.02f, White);
                }
                if (ne && n0 && e0)
                {
                    AddCornerFiller(tsub, map, at, 1, 1, altitude + 0.02f, White);
                }
                if (se && s0 && e0)
                {
                    AddCornerFiller(tsub, map, at, 1, -1, altitude + 0.02f, White);
                }
            }
            return emitted;
        }

        /// <summary>The rock def of a MASS cell - one whose edifice is mineable or natural
        /// rock. Null for everything else, which is what keeps this off open ground.
        ///
        /// Deliberately NOT <c>ABMinedRockLookup</c>: that maps a mined FLOOR back to the
        /// rock that produced it, and an undug mass cell has no mined floor to map.</summary>
        private static ThingDef MassRockAt(Map map, IntVec3 c)
        {
            if (map == null || !c.InBounds(map))
            {
                return null;
            }
            ThingDef d = map.edificeGrid[c]?.def;
            if (d != null && (d.mineable || (d.building != null && d.building.isNaturalRock)))
            {
                return d; // undug ground mountain: the rock wall itself
            }
            // ⚠ SKY-BAND MASS HAS NO EDIFICE AT ALL.
            //
            // A carved sky level's mountain is AB_MountainTop TERRAIN; there is no rock wall
            // to find, because the rock LOOK is supplied entirely by the cap drawing into
            // that band's own mesh. An edifice-only test therefore returns null for exactly
            // the cells that produced "+2 does not show the rock ledge of +1".
            //
            // Type it the way the cap itself does - from the band one Slot below - so the
            // stone matches what the level beneath is made of and a column stays consistent
            // as the player climbs.
            if (IsCapMassTerrain(map.terrainGrid.TerrainAt(c)))
            {
                ABBandMap bands = ABBands.CompOf(map);
                if (bands != null && bands.Banded && bands.Slot > 0)
                {
                    return GroundRockAt(map, c + new IntVec3(0, 0, -bands.Slot))
                        ?? FallbackRock(map);
                }
            }
            return null;
        }

        /// <summary>Does the mass CONTINUE into this cell, in the link-mask sense? Off-map
        /// counts as linked - vanilla rock carries the MapEdge link flag and the cap's own
        /// <see cref="Linked"/> says the same - so a mountain running off the map edge does
        /// not draw a phantom lip along it.</summary>
        private static bool MassLinked(Map map, IntVec3 c)
        {
            if (map == null || !c.InBounds(map))
            {
                return true;
            }
            return MassRockAt(map, c) != null;
        }

        /// <summary>Cheap "is this cell mass" for neighbour SCANS - the same two
        /// representations <see cref="MassRockAt"/> resolves (a rock edifice, or sky-band
        /// AB_MountainTop terrain) without the band lookup and adjacency walk it does in
        /// order to NAME the stone. Used when hunting for a non-mass neighbour, where the
        /// yes/no is the whole question and the rock def is not wanted.</summary>
        internal static bool CarriesMass(Map map, IntVec3 c)
        {
            if (map == null || !c.InBounds(map))
            {
                return false;
            }
            Building ed = map.edificeGrid[c];
            if (ed != null
                && (ed.def.mineable
                    || (ed.def.building != null && ed.def.building.isNaturalRock)))
            {
                return true;
            }
            return IsCapMassTerrain(map.terrainGrid.TerrainAt(c));
        }

        /// <summary>Vanilla Printer_Plane tilts every plane: the north (z+) verts
        /// sit +0.01 higher, giving deterministic overlap at row seams. Without it,
        /// horizontal seam dashes appear at cell bottoms (run-19).</summary>
        private const float NorthAltBias = 0.01f;

        private static void AddQuad(LayerSubMesh sub, float x0, float z0, float x1, float z1, float y,
            Color32 south, Color32 north)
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
            sub.colors.Add(south);
            sub.colors.Add(north);
            sub.colors.Add(north);
            sub.colors.Add(south);
            sub.tris.Add(vi);
            sub.tris.Add(vi + 1);
            sub.tris.Add(vi + 2);
            sub.tris.Add(vi);
            sub.tris.Add(vi + 2);
            sub.tris.Add(vi + 3);
        }
        internal static int MassMaskForProbe(Map map, IntVec3 c)
        {
            return (MassLinked(map, c + IntVec3.North) ? 1 : 0) | (MassLinked(map, c + IntVec3.East) ? 2 : 0) | (MassLinked(map, c + IntVec3.South) ? 4 : 0) | (MassLinked(map, c + IntVec3.West) ? 8 : 0);
        }


        internal static Material LedgeInteriorTileFor(Map map, ABBandMap bands, IntVec3 ledge)
        {
            if (!LedgeRockTile || map == null || bands == null || !bands.Banded)
            {
                return null;
            }

            ThingDef rockDef = GroundRockAt(map, ledge + new IntVec3(0, 0, -bands.Slot)) ?? FallbackRock(map);
            if (!(LiveGraphicFor(rockDef) is Graphic_Linked))
            {
                return null;
            }

            Material material = AtlasBaseFor(rockDef);
            return (material != null) ? MaterialAtlasPool.SubMaterialFromAtlas(material, LinkDirections.Up | LinkDirections.Right | LinkDirections.Down | LinkDirections.Left) : null;
        }

        internal static bool SouthFillerStretch = true;

        internal static bool StoneBorderRule = true;

        /// <summary>Dev switch "AB2: toggle ledge rock tile". It only gates the rock root fill's
        /// ground under ledge corners; the cap's own drawing ignores it.</summary>
        internal static bool LedgeRockTile = true;

    }
}

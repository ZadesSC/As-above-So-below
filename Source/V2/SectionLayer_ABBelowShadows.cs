using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// THE reason below-shadows were invisible, and it was never in our own layers.
    ///
    /// SectionLayer_Terrain does this:
    ///     GetSubMesh(terrainDef.dontRender ? MatBases.ShadowMask : GetMaterialFor(...))
    ///
    /// ShadowMask is the material MapDrawLayer_ExteriorLightingOverlay stamps over the void
    /// OUTSIDE the map - it suppresses shadow and lighting rendering. The only vanilla
    /// terrain that is dontRender is Odyssey's Space, where that behaviour is exactly
    /// right: no shadows should fall on the void.
    ///
    /// AB_OpenAir is also dontRender (that is what makes it see-through), so vanilla was
    /// stamping a shadow-suppressing mask over EVERY open-air cell - precisely the cells
    /// the see-below view draws into. The shadow geometry was present the whole time
    /// (verified: 220 verts, finalized, render queue 3175, above terrain and plants) and
    /// was being masked out at composite time.
    ///
    /// Diagnosis note: this survived five rounds of fixes because every symptom pointed
    /// inward. It was only isolated by toggling all of our own below layers off and finding
    /// shadows STILL absent, which cleared our code entirely.
    /// </summary>
    [HarmonyPatch(typeof(SectionLayer_Terrain), nameof(SectionLayer_Terrain.Regenerate))]
    public static class Patch_SectionLayer_Terrain_ABUnmaskShadows
    {
        private static readonly AccessTools.FieldRef<SectionLayer, Section> SectionRef =
            AccessTools.FieldRefAccess<SectionLayer, Section>("section");

        private static void Postfix(SectionLayer_Terrain __instance)
        {
            try
            {
                if (!ABGuard.On(ABGuard.Rendering))
                {
                    return;
                }

                Section section = SectionRef(__instance);
                Map map = section?.map;
                if (map == null || !ABBands.Banded(map))
                {
                    return;
                }

                bool flag = ABSpaceBackdrop.HasWorldBackdrop(map);
                ABBandMap bands = (flag ? ABBands.CompOf(map) : null);
                List<LayerSubMesh> subMeshes = __instance.subMeshes;
                for (int i = 0; i < subMeshes.Count; i++)
                {
                    LayerSubMesh layerSubMesh = subMeshes[i];
                    if (!(layerSubMesh.material != MatBases.ShadowMask))
                    {
                        if (!flag || SpaceMaskMode == 2)
                        {
                            layerSubMesh.disabled = true;
                        }
                        else if (SpaceMaskMode == 1)
                        {
                            layerSubMesh.disabled = false;
                        }
                        else
                        {
                            RebuildVoidMask(map, bands, section, layerSubMesh);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.ErrorOnce("[As above, So below] V2: shadow-unmask postfix threw: " + ex, 762195874);
            }
        }
        private static void RebuildVoidMask(Map map, ABBandMap bands, Section section, LayerSubMesh sm)
        {
            sm.Clear(MeshParts.All);
            sm.disabled = false;
            float y = AltitudeLayer.Terrain.AltitudeFor();
            foreach (IntVec3 item in section.CellRect)
            {
                if (item.InBounds(map) && ABSpaceBackdrop.IsVoid(map, bands, item))
                {
                    int count = sm.verts.Count;
                    sm.verts.Add(new Vector3(item.x, y, item.z));
                    sm.verts.Add(new Vector3(item.x, y, item.z + 1));
                    sm.verts.Add(new Vector3(item.x + 1, y, item.z + 1));
                    sm.verts.Add(new Vector3(item.x + 1, y, item.z));
                    sm.colors.Add(Color.white);
                    sm.colors.Add(Color.white);
                    sm.colors.Add(Color.white);
                    sm.colors.Add(Color.white);
                    sm.tris.Add(count);
                    sm.tris.Add(count + 1);
                    sm.tris.Add(count + 2);
                    sm.tris.Add(count);
                    sm.tris.Add(count + 2);
                    sm.tris.Add(count + 3);
                }
            }

            if (sm.verts.Count == 0)
            {
                sm.disabled = true;
            }
            else
            {
                sm.FinalizeMesh(MeshParts.All);
            }
        }

        internal static int SpaceMaskMode = 0;

    }

    /// <summary>
    /// V2 see-below: the sun's cast shadows from the band underneath.
    ///
    /// Vanilla's SectionLayer_SunShadows is `internal`, so it cannot be subclassed from a
    /// mod - but its geometry rule is short and public-API-only, so it is reproduced here
    /// against the band below. Buildings with a staticSunShadowHeight emit a cell quad plus
    /// skirt strips on the sides that face open ground; the SunShadow material's shader
    /// does the stretching and rotation from the sun vector, which is why this layer is
    /// DYNAMIC - it re-emits as the sun moves rather than baking a fixed shadow.
    ///
    /// A caster is emitted where the cell or a neighbour is see-through. The shader moves
    /// the shadow along the sun vector, so it can still reach this floor's solid cells; the
    /// shadow mask stops it there (see <see cref="MaskQueue"/>).
    /// </summary>
    [StaticConstructorOnStartup]
    public class SectionLayer_ABBelowShadows : SectionLayer_Dynamic
    {
        private static readonly Color32 LowVertexColor = new Color32(0, 0, 0, 0);

        /// <summary>
        /// Sun shadows from a lower floor must not fall on solid cells nearer the viewer (#111).
        /// The sun-shadow shader moves shadow geometry along the sun vector, so a shadow
        /// emitted at a see-through cell, or at a rim cell for the rock under it, lands on
        /// the solid cells beside it. Geometry cannot clip that; vanilla's ShadowMask can:
        /// shadows drawn after a mask do not show through it. Vanilla draws ShadowMask (3165),
        /// SunShadow (3170) and SunShadowFade (3175). Ordered by depth after those:
        /// <list type="bullet">
        /// <item>this floor's own shadows keep vanilla's queues;</item>
        /// <item>level 0 mask (<see cref="MaskQueue"/>(0) = 3176) on this floor's solid cells;</item>
        /// <item>shadows from one level down (<see cref="ShadowQueue"/>(1) = 3177);</item>
        /// <item>level 1 mask (3178) on the solid cells of the floor one level down that show
        /// through this one;</item>
        /// <item>shadows from two or more levels down (3179).</item>
        /// </list>
        /// So each floor's things shade that floor and nothing nearer the viewer.
        ///
        /// These queues are shared with vanilla: the Tornado draws at 3176 and the OrbitalBeam
        /// at 3177, and Odyssey's gravship shadow at 3176 (tied with the level 0 mask). The tie is
        /// harmless in either order: the masks write only stencil bit 4, with no colour or depth,
        /// and the gravship shadow tests only bit 128, which GravshipMask writes at 3160
        /// (Shaders.Map.xml). Anomaly's
        /// darkness and the gravship body draw at 3180, so the levels stop at
        /// <see cref="MaxLevels"/>: shadows from three or more levels down share the
        /// two-level queue and can fall on solids two levels down. The deepest level has no
        /// mask, as no shadows draw after it.
        /// </summary>
        internal static int MaskQueue(int level) => 3176 + 2 * Mathf.Clamp(level, 0, MaxLevels - 1);

        internal static int ShadowQueue(int level) => 3175 + 2 * Mathf.Clamp(level, 1, MaxLevels);

        /// <summary>Deepest level that gets its own shadow queue; deeper ones share it. Keeps
        /// every queue here below 3180.</summary>
        internal const int MaxLevels = 2;

        private static readonly Material[] masks = new Material[MaxLevels];

        private static readonly Material[] shadows = new Material[MaxLevels + 1];

        private static readonly Material[] fadeShadows = new Material[MaxLevels + 1];

        /// <summary>Each shadow clone's level, and whether it is a fade clone.</summary>
        private static readonly Dictionary<Material, (int level, bool fade)> levelOf = new Dictionary<Material, (int level, bool fade)>();

        internal static Material MaskFor(int level)
        {
            level = Mathf.Clamp(level, 0, MaxLevels - 1);
            return masks[level] ??= new Material(MatBases.ShadowMask)
                { name = "AB_ShadowMask_" + level, renderQueue = MaskQueue(level) };
        }

        /// <summary>The sun shadow material for things <paramref name="level"/> floors below
        /// the viewed one (1 or more).</summary>
        internal static Material ShadowFor(bool fade, int level)
        {
            level = Mathf.Clamp(level, 1, MaxLevels);
            Material[] cache = fade ? fadeShadows : shadows;
            if (cache[level] == null)
            {
                cache[level] = new Material(fade ? MatBases.SunShadowFade : MatBases.SunShadow)
                    { name = (fade ? "AB_BelowSunShadowFade_" : "AB_BelowSunShadow_") + level, renderQueue = ShadowQueue(level) };
                levelOf[cache[level]] = (level, fade);
                clonesChanged = true;
            }
            return cache[level];
        }

        private static Color syncedSun, syncedFade;

        private static bool clonesChanged = true;

        /// <summary>Vanilla sets the shadow colour (time of day, weather) on its two shadow
        /// materials every frame; the clones follow it here when it or the set of clones
        /// changed.</summary>
        internal static void SyncShadowColors()
        {
            Color sun = MatBases.SunShadow.color;
            Color fade = MatBases.SunShadowFade.color;
            if (!clonesChanged && sun == syncedSun && fade == syncedFade)
            {
                return;
            }
            clonesChanged = false;
            syncedSun = sun;
            syncedFade = fade;
            for (int i = 1; i <= MaxLevels; i++)
            {
                if (shadows[i] != null)
                {
                    shadows[i].color = sun;
                }
                if (fadeShadows[i] != null)
                {
                    fadeShadows[i].color = fade;
                }
            }
        }

        /// <summary>Dev switch: off walks the submeshes even when the level is already selected.</summary>
        internal static bool SkipSameLevel = true;

        /// <summary>
        /// Points vanilla's SunShadow and SunShadowFade at the submeshes of level
        /// <paramref name="next"/> and every other shadow submesh at its level's clone.
        /// Printer_Shadow and things' own prints find their submesh by vanilla's material,
        /// so this routes the next prints to that level. <paramref name="current"/> is the
        /// level vanilla's materials point at now (0 = none); 0 for <paramref name="next"/>
        /// leaves every submesh on a clone, which is how a finished mesh must be drawn.
        /// Levels past <see cref="MaxLevels"/> share its clone, so they share its submesh too.
        /// </summary>
        internal static void SelectShadowLevel(List<LayerSubMesh> subs, ref int current, int next)
        {
            next = Math.Min(next, MaxLevels);
            if (SkipSameLevel && next == current && next > 0)
            {
                // Already there: vanilla's materials hold this level's submeshes, and no clone
                // is at this level (switching to a level turns its clones back to vanilla's).
                return;
            }
            for (int i = 0; i < subs.Count; i++)
            {
                LayerSubMesh sub = subs[i];
                Material m = sub.material;
                if (m == null)
                {
                    continue;
                }
                bool fade;
                int level;
                if (m == MatBases.SunShadow || m == MatBases.SunShadowFade)
                {
                    fade = m == MatBases.SunShadowFade;
                    level = Math.Max(1, current);
                }
                else if (levelOf.TryGetValue(m, out var known))
                {
                    level = known.level;
                    fade = known.fade;
                }
                else
                {
                    continue;
                }
                sub.material = level == next ? (fade ? MatBases.SunShadowFade : MatBases.SunShadow) : ShadowFor(fade, level);
            }
            current = next;
        }

        public SectionLayer_ABBelowShadows(Section section) : base(section)
        {
            // AB_BelowStructure: casters (edifices), their fog and the view down change on the
            // floors below, and reach here only through the mirror.
            // AB_ShadowMask: the mirror's shadow-only dirty (skirts read the casters beside them).
            relevantChangeTypes = (ulong)MapMeshFlagDefOf.Buildings | (ulong)MapMeshFlagDefOf.Terrain
                | (ulong)ABDefOf.AB_BelowStructure | (ulong)ABDefOf.AB_ShadowMask;
        }

        public override bool Visible
        {
            get
            {
                if (!ABGuard.On(ABGuard.Rendering) || !DebugViewSettings.drawShadows)
                {
                    return false;
                }
                return section.map?.Biome?.disableShadows != true;
            }
        }

        /// <summary>The view grown against the sun vector, as vanilla's SunShadows layer does, so
        /// a section off screen whose shadows land on screen is drawn.
        ///
        /// Side effect: this can regenerate the layer. Only Section.DrawDynamicSections calls
        /// it, for sections out of view, just before it draws them. Section.TryUpdate
        /// regenerates only sections in view and leaves the others dirty, so a dirty layer that
        /// will be drawn is regenerated here first, and Dirty is cleared as TryUpdate does.</summary>
        public override bool ShouldDrawDynamic(CellRect view)
        {
            if (!section.CellRect.Overlaps(SunShadowsViewRect(section.map, view)))
            {
                return false;
            }
            if (Dirty && Visible)
            {
                try
                {
                    Regenerate();
                }
                catch (Exception e)
                {
                    Log.Error($"Could not regenerate layer {this.ToStringSafe()}: {e}");
                }
                Dirty = false;
            }
            return true;
        }

        /// <summary>Dev switch for tests: when set, used instead of the sun's shadow vector.</summary>
        internal static Vector2? ShadowVectorOverride = null;

        private static int viewFrame = -1;
        // The map's id, not the map: a static reference would keep the last map alive after it is gone.
        private static int viewMap = -1;
        private static CellRect viewIn, viewOut;

        /// <summary>Vanilla's SectionLayer_SunShadows.GetSunShadowsViewRect, cached per frame, map
        /// and view.</summary>
        internal static CellRect SunShadowsViewRect(Map map, CellRect rect)
        {
            if (viewFrame == RealTime.frameCount && viewMap == map.uniqueID && viewIn == rect && ShadowVectorOverride == null)
            {
                return viewOut;
            }
            Vector2 vector = ShadowVectorOverride ?? GenCelestial.GetLightSourceInfo(map, GenCelestial.LightType.Shadow).vector;
            CellRect r = rect;
            if (vector.x < 0f)
            {
                r.maxX -= Mathf.FloorToInt(vector.x);
            }
            else
            {
                r.minX -= Mathf.CeilToInt(vector.x);
            }
            if (vector.y < 0f)
            {
                r.maxZ -= Mathf.FloorToInt(vector.y);
            }
            else
            {
                r.minZ -= Mathf.CeilToInt(vector.y);
            }
            r = r.ClipInsideMap(map);
            if (ShadowVectorOverride != null)
            {
                return r;
            }
            viewFrame = RealTime.frameCount;
            viewMap = map.uniqueID;
            viewIn = rect;
            viewOut = r;
            return viewOut;
        }

        /// <summary>Whole map, mirroring vanilla's SunShadows layer. The shadow shader
        /// DISPLACES vertices along the sun vector, so geometry routinely ends up far
        /// outside the section that emitted it; a section-sized boundary would let Unity
        /// cull shadows that should still be on screen.</summary>
        public override CellRect GetBoundaryRect()
        {
            return new CellRect(0, 0, section.map.Size.x, section.map.Size.z);
        }

        /// <summary>Also vanilla's SunShadows behaviour: bounds must be refreshed every
        /// draw because the displaced geometry moves as the sun does.</summary>
        public override void DrawLayer()
        {
            RefreshSubMeshBounds();
            base.DrawLayer();
        }

        /// <summary>The masks are not displaced, so they keep the bounds their vertices gave them.</summary>
        public override void RefreshSubMeshBounds()
        {
            Bounds bounds = GetBoundaryRect().ExpandedBy(2).ToBounds();
            for (int i = 0; i < subMeshes.Count; i++)
            {
                if (!IsMask(subMeshes[i].material))
                {
                    subMeshes[i].mesh.bounds = bounds;
                }
            }
        }

        private static bool IsMask(Material m)
        {
            for (int i = 0; i < masks.Length; i++)
            {
                if (m != null && m == masks[i])
                {
                    return true;
                }
            }
            return false;
        }

        public override void Regenerate()
        {
            // Cleared before any early return, so a section that stops qualifying drops its old
            // shadows. ClearSubMeshes, not one submesh's Clear: every submesh is finalized
            // together, and one left finalized logs "Finalizing mesh which is already finalized".
            ClearSubMeshes(MeshParts.All);
            if (!MatBases.SunShadow.shader.isSupported || !ABGuard.On(ABGuard.Rendering))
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
                FogGrid fog = map.fogGrid;
                Building[] edifices = map.edificeGrid.InnerArray;
                CellIndices indices = map.cellIndices;
                float y = AltitudeLayer.Shadows.AltitudeFor();

                CellRect rect = new CellRect(section.botLeft.x, section.botLeft.z, 17, 17);
                rect.ClipInsideMap(map);
                bool emitted = false;

                for (int x = rect.minX; x <= rect.maxX; x++)
                {
                    for (int z = rect.minZ; z <= rect.maxZ; z++)
                    {
                        IntVec3 here = new IntVec3(x, 0, z);
                        // Upper floors only. Nothing in play makes a ground-floor cell see-through
                        // (sky sync rewrites only the terrain it derives), but if one ever is, the
                        // basement seen through it gets no lower sun shadows.
                        if (bands.BandOf(here) <= bands.surfaceBand || bands.InGutter(here))
                        {
                            continue;
                        }
                        // Masked on "is this cell, or any neighbour, see-through".
                        //
                        // Neither extreme works. Requiring the CASTER's own cell to be
                        // see-through kills every mountain shadow, because mountain rock
                        // sits under an opaque cap while the shadow it throws lands on open
                        // ground. Dropping the mask entirely makes every rock face inside
                        // the mass cast too - most visibly the walls of CAVES, whose skirts
                        // then hatch diagonal streaks all over the mountain cap.
                        //
                        // The neighbour test splits them correctly: rock at the mountain's
                        // outer edge touches open ground and casts, while cave walls and
                        // deep interior rock are surrounded by cap and stay silent. It also
                        // matches how the geometry behaves - AddSkirt only emits a side
                        // whose neighbour is shorter, so a caster with no see-through
                        // neighbour has nothing visible to contribute anyway.
                        //
                        // The neighbour scan also supplies the DESCENT. This layer used to
                        // step `z - slot` unconditionally, which is the one-descent bug for
                        // the sixth time: from level +1 that single step lands on the opaque
                        // surface and works, but from +2 or +3 it lands in the OPEN AIR of
                        // the level between, which holds no edifices - so shadows appeared
                        // on the first upper level and nowhere above it. See
                        // ABBands.TryResolveVisibleBelow for the one definition.
                        // ⚠ EVERY CANDIDATE DEPTH, SHALLOWEST FIRST - NOT ONE COMMITTED DEPTH.
                        //
                        // THE BUG THIS FIXES SHIPPED, and it is the one-descent family's
                        // ninth appearance wearing a new costume: the descent arithmetic was
                        // right, the CHOICE of descent was wrong. TryResolveDropAround used
                        // to return the MINIMUM drop over the 3x3 and this loop committed to
                        // it. From a sky band over open air the cell's own column resolves
                        // all the way to the ground, but any neighbour sitting over solid
                        // level-1 resolves to one Slot - the minimum won, we then looked for
                        // a caster one Slot down, found the OPEN AIR that made the column
                        // see-through in the first place, and skipped the cell entirely. So
                        // ground shadows vanished from level +2 exactly where level +1 had
                        // structures nearby, which is precisely where a colony is.
                        //
                        // Preferring the shallowest is still correct - a nearer caster
                        // occludes a deeper one - the error was deciding the depth BEFORE
                        // asking whether anything casts there. So: gather the candidates,
                        // walk them shallowest first, and take the first that actually holds
                        // a caster. A barren shallow candidate can no longer veto a real
                        // deep one, and the mountain-cap case still works because the
                        // neighbour-borrowed drops are still in the list.
                        TryResolveDropsAround(map, bands, here, dropCandidates);
                        IntVec3 below = IntVec3.Invalid;
                        Building b = null;
                        for (int ci = 0; ci < dropCandidates.Count; ci++)
                        {
                            IntVec3 cand = new IntVec3(x, 0, z - dropCandidates[ci]);
                            if (!cand.InBounds(map) || bands.InGutter(cand) || fog.IsFogged(cand))
                            {
                                continue;
                            }
                            Building cb = edifices[indices.CellToIndex(cand)];
                            if (cb == null || !(cb.def.staticSunShadowHeight > 0f))
                            {
                                continue;
                            }
                            below = cand;
                            b = cb;
                            break;
                        }
                        if (b == null)
                        {
                            continue;
                        }
                        int slot = bands.Slot;
                        LayerSubMesh sub = GetSubMesh(ShadowFor(false, slot > 0 ? Math.Max(1, (z - below.z) / slot) : 1));
                        float height = b.def.staticSunShadowHeight;
                        Color32 tall = new Color32(0, 0, 0, (byte)(255f * height));

                        // Emitted at the ABOVE cell's coordinates - no post-translation.
                        int baseIdx = sub.verts.Count;
                        sub.verts.Add(new Vector3(x, y, z));
                        sub.verts.Add(new Vector3(x, y, z + 1));
                        sub.verts.Add(new Vector3(x + 1, y, z + 1));
                        sub.verts.Add(new Vector3(x + 1, y, z));
                        sub.colors.Add(LowVertexColor);
                        sub.colors.Add(LowVertexColor);
                        sub.colors.Add(LowVertexColor);
                        sub.colors.Add(LowVertexColor);
                        sub.tris.Add(baseIdx);
                        sub.tris.Add(baseIdx + 1);
                        sub.tris.Add(baseIdx + 2);
                        sub.tris.Add(baseIdx);
                        sub.tris.Add(baseIdx + 2);
                        sub.tris.Add(baseIdx + 3);
                        emitted = true;

                        // Side skirts, ported VERBATIM from vanilla SectionLayer_SunShadows.
                        //
                        // Vanilla emits THREE skirts - west, east and south - and each uses a
                        // DIFFERENT triangle winding. An earlier generic AddSkirt helper
                        // applied the west winding to all four directions (and invented a
                        // north skirt vanilla never emits), which produced malformed tris
                        // and the jagged sawtooth peaks. Kept as explicit blocks so it stays
                        // obvious that the windings are not interchangeable.
                        Building n;

                        // west
                        if (below.x > 0)
                        {
                            n = edifices[indices.CellToIndex(below.x - 1, below.z)];
                            if (n == null || n.def.staticSunShadowHeight < height)
                            {
                                int c3 = sub.verts.Count;
                                sub.verts.Add(new Vector3(x, y, z));
                                sub.verts.Add(new Vector3(x, y, z + 1));
                                sub.colors.Add(tall);
                                sub.colors.Add(tall);
                                sub.tris.Add(baseIdx + 1);
                                sub.tris.Add(baseIdx);
                                sub.tris.Add(c3);
                                sub.tris.Add(c3);
                                sub.tris.Add(c3 + 1);
                                sub.tris.Add(baseIdx + 1);
                            }
                        }

                        // east
                        if (below.x < map.Size.x - 1)
                        {
                            n = edifices[indices.CellToIndex(below.x + 1, below.z)];
                            if (n == null || n.def.staticSunShadowHeight < height)
                            {
                                int c4 = sub.verts.Count;
                                sub.verts.Add(new Vector3(x + 1, y, z + 1));
                                sub.verts.Add(new Vector3(x + 1, y, z));
                                sub.colors.Add(tall);
                                sub.colors.Add(tall);
                                sub.tris.Add(baseIdx + 2);
                                sub.tris.Add(c4);
                                sub.tris.Add(c4 + 1);
                                sub.tris.Add(c4 + 1);
                                sub.tris.Add(baseIdx + 3);
                                sub.tris.Add(baseIdx + 2);
                            }
                        }

                        // south
                        if (below.z > 0)
                        {
                            n = edifices[indices.CellToIndex(below.x, below.z - 1)];
                            if (n == null || n.def.staticSunShadowHeight < height)
                            {
                                int c5 = sub.verts.Count;
                                sub.verts.Add(new Vector3(x, y, z));
                                sub.verts.Add(new Vector3(x + 1, y, z));
                                sub.colors.Add(tall);
                                sub.colors.Add(tall);
                                sub.tris.Add(baseIdx);
                                sub.tris.Add(baseIdx + 3);
                                sub.tris.Add(c5);
                                sub.tris.Add(baseIdx + 3);
                                sub.tris.Add(c5 + 1);
                                sub.tris.Add(c5);
                            }
                        }
                    }
                }
                emitted |= EmitMask(map, bands, rect);
                if (emitted)
                {
                    FinalizeMesh(MeshParts.All);
                }
            }
            catch (Exception e)
            {
                ABGuard.Disable(ABGuard.Rendering, e, "V2 below shadows");
            }
        }

        /// <summary>
        /// The shadow masks: level 0 over this floor's solid cells, and level k over each
        /// see-through cell that shows an upper-floor solid cell k floors down, for k below
        /// <see cref="MaxLevels"/> (deeper shadows have no later queue to mask). Every
        /// upper-floor section gets them: a lower shadow can land up to 15 cells east or west
        /// and 7 south of its caster (GenCelestial.GetLightSourceInfo). Merged greedily into
        /// rectangles per level, so a solid section is one quad. Drawn at the Terrain altitude.
        /// </summary>
        private bool EmitMask(Map map, ABBandMap bands, CellRect rect)
        {
            // Only upper-floor cells get a mask.
            if (!SectionLayer_ABMountainCap.SectionHasUpperFloor(map, bands, rect))
            {
                return false;
            }
            TerrainGrid grid = map.terrainGrid;
            int slot = bands.Slot;
            int w = rect.Width, h = rect.Height;
            for (int x = 0; x < w; x++)
            {
                for (int z = 0; z < h; z++)
                {
                    IntVec3 c = new IntVec3(rect.minX + x, 0, rect.minZ + z);
                    int level = -1;
                    if (bands.BandOf(c) > bands.surfaceBand && !bands.InGutter(c))
                    {
                        if (!ABBands.ShowsBelow(grid.TerrainAt(c)))
                        {
                            level = 0;
                        }
                        else if (slot > 0 && ABBands.TryResolveVisibleBelow(map, bands, c, out IntVec3 shown, out int drop)
                            && bands.BandOf(shown) > bands.surfaceBand && !bands.InGutter(shown))
                        {
                            int k = Math.Max(1, drop / slot);
                            level = k < MaxLevels ? k : -1;
                        }
                    }
                    maskLevels[z * 17 + x] = level;
                }
            }
            float y = AltitudeLayer.Terrain.AltitudeFor();
            bool emitted = false;
            for (int z = 0; z < h; z++)
            {
                for (int x = 0; x < w; x++)
                {
                    int level = maskLevels[z * 17 + x];
                    if (level < 0)
                    {
                        continue;
                    }
                    int x1 = x + 1, z1 = z + 1;
                    while (x1 < w && maskLevels[z * 17 + x1] == level)
                    {
                        x1++;
                    }
                    while (z1 < h && MaskRowIs(z1, x, x1, level))
                    {
                        z1++;
                    }
                    for (int zz = z; zz < z1; zz++)
                    {
                        for (int xx = x; xx < x1; xx++)
                        {
                            maskLevels[zz * 17 + xx] = -1;
                        }
                    }
                    LayerSubMesh mask = GetSubMesh(MaskFor(level));
                    int n = mask.verts.Count;
                    float x0 = rect.minX + x, z0 = rect.minZ + z, xe = rect.minX + x1, ze = rect.minZ + z1;
                    mask.verts.Add(new Vector3(x0, y, z0));
                    mask.verts.Add(new Vector3(x0, y, ze));
                    mask.verts.Add(new Vector3(xe, y, ze));
                    mask.verts.Add(new Vector3(xe, y, z0));
                    mask.tris.Add(n);
                    mask.tris.Add(n + 1);
                    mask.tris.Add(n + 2);
                    mask.tris.Add(n);
                    mask.tris.Add(n + 2);
                    mask.tris.Add(n + 3);
                    emitted = true;
                }
            }
            return emitted;
        }

        /// <summary>Mask level per section cell (-1 for none), row-major, 17 wide.</summary>
        private static readonly int[] maskLevels = new int[17 * 17];

        private static bool MaskRowIs(int z, int x0, int x1, int level)
        {
            for (int x = x0; x < x1; x++)
            {
                if (maskLevels[z * 17 + x] != level)
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>Scratch list for the candidate depths. One instance: section layers
        /// regenerate on the main thread and this runs per cell of a 17x17 section, so a
        /// fresh List per cell would be pure GC churn on every terrain change.</summary>
        private static readonly List<int> dropCandidates = new List<int>(9);

        /// <summary>
        /// EVERY depth this cell could be seeing a caster at, ordered shallowest first and
        /// deduplicated.
        ///
        /// The cell's OWN column is what it actually sees, so it is authoritative when it
        /// resolves; the eight neighbours are borrowed depths, and borrowing is what makes
        /// mountain shadows work at all (rock sits under an opaque cap, so its own column
        /// never resolves, while the shadow it throws lands on open ground beside it).
        ///
        /// ⚠ THIS RETURNS A LIST RATHER THAN A WINNER ON PURPOSE. Its previous form picked
        /// the minimum and handed back a single int, which meant the caller could not
        /// recover when that depth turned out to be empty - see the banner at the call site.
        /// Choosing among candidates requires knowing what is AT each one, and only the
        /// caller has the edifice grid in hand.
        /// </summary>
        private static void TryResolveDropsAround(Map map, ABBandMap bands,
            IntVec3 c, List<int> into)
        {
            into.Clear();
            for (int i = 0; i < 9; i++)
            {
                IntVec3 n = i == 8 ? c : c + GenAdj.AdjacentCells[i];
                // Fog is deliberately NOT required: a mountain's outer rock casts onto ground
                // whose exploration state is not the caster's business, and vanilla shadows
                // fall on fogged cells too.
                if (!ABBands.TryResolveVisibleFrom(map, bands, n, requireUnfogged: false,
                        out IntVec3 _, out int d)
                    || d <= 0 || into.Contains(d))
                {
                    continue;
                }
                into.Add(d);
            }
            // Shallowest first: a nearer caster occludes a deeper one, so the first candidate
            // that actually holds a caster is the one genuinely visible from up here.
            into.Sort();
        }

    }

    /// <summary>
    /// V2 see-below: vanilla's ambient edge shadows for the band underneath.
    ///
    /// The below view prints walls and rock faithfully, but the soft dark border vanilla
    /// draws around every castEdgeShadows edifice (SectionLayer_EdgeShadows,
    /// MatBases.EdgeShadow, 0.45-cell reach) regenerates at the edifice's OWN cells - one
    /// band down, where the camera never looks. Without it the printed rock sits flat on
    /// the below terrain, which is half of the "missing vanilla border" look (the other
    /// half was the fog fan). This is that layer's geometry, sampled one band down and
    /// emitted at the above cell's coordinates, masked by ShowsBelow like the rest of the
    /// see-below stack so nothing paints onto rooftops or mountain caps.
    ///
    /// The corner emission is ported VERBATIM from vanilla - same GenAdj direction
    /// tables, same non-symmetric per-corner blocks, same 0.45 reach. Generalizing the
    /// four blocks into a loop is exactly the trap the sun-shadow port above already
    /// documented (each block's winding and offset signs differ).
    /// </summary>
    public class SectionLayer_ABBelowEdgeShadows : SectionLayer
    {
        private readonly bool[] cornerShadowed = new bool[4];

        private readonly bool[] cardinalCaster = new bool[4];

        private readonly bool[] diagonalOnly = new bool[4];

        public SectionLayer_ABBelowEdgeShadows(Section section) : base(section)
        {
            // Buildings: casters below appear and disappear (arrives via the §36c-B1 mirror
            // flag now). Terrain: the ShowsBelow mask above changes when rooftops and caps
            // are laid or removed.
            relevantChangeTypes = (ulong)MapMeshFlagDefOf.Buildings | (ulong)MapMeshFlagDefOf.Terrain
                | (ulong)ABDefOf.AB_BelowThings;
        }

        public override bool Visible
        {
            get
            {
                if (!ABGuard.On(ABGuard.Rendering) || !DebugViewSettings.drawShadows)
                {
                    return false;
                }
                return section.map?.Biome?.disableShadows != true;
            }
        }

        public override void Regenerate()
        {
            ClearSubMeshes(MeshParts.All);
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
                Building[] edifices = map.edificeGrid.InnerArray;
                CellIndices indices = map.cellIndices;
                float y = AltitudeLayer.Shadows.AltitudeFor();
                CellRect rect = new CellRect(section.botLeft.x, section.botLeft.z, 17, 17);
                rect.ClipInsideMap(map);
                LayerSubMesh sm = GetSubMesh(MatBases.EdgeShadow);
                bool[] corner = cornerShadowed;
                bool[] cardinal = cardinalCaster;
                bool[] diagOnly = diagonalOnly;

                for (int i = rect.minX; i <= rect.maxX; i++)
                {
                    for (int j = rect.minZ; j <= rect.maxZ; j++)
                    {
                        IntVec3 above = new IntVec3(i, 0, j);
                        // Was a single `j - slot` step - the one-descent bug's SEVENTH
                        // appearance, and the other half of "shadows show on upper 1 but not
                        // upper 2 or 3": two stacked see-through levels put that step in the
                        // void. Now THE shared gate, so this pass cannot drift away from the
                        // terrain it is shading. Fog is deliberately not required: an ambient
                        // edge shadow under a fog skirt is what vanilla draws too.
                        if (!ABBands.TryResolveVisibleFrom(map, bands, above,
                                requireUnfogged: false, out IntVec3 below, out _))
                        {
                            continue;
                        }
                        Thing thing = edifices[indices.CellToIndex(below)];
                        if (thing != null && thing.def.castEdgeShadows)
                        {
                            // The caster's own cell: vanilla's full ambient quad.
                            ABEdgeShadowGeometry.EmitCasterCell(sm, y, i, j);
                            continue;
                        }

                        for (int k = 0; k < 4; k++)
                        {
                            corner[k] = false;
                            cardinal[k] = false;
                            diagOnly[k] = false;
                        }
                        IntVec3[] cardinals = GenAdj.CardinalDirectionsAround;
                        for (int k = 0; k < 4; k++)
                        {
                            if (Caster(map, bands, edifices, indices, below + cardinals[k]))
                            {
                                cardinal[k] = true;
                                corner[(k + 3) % 4] = true;
                                corner[k] = true;
                            }
                        }
                        IntVec3[] diagonals = GenAdj.DiagonalDirectionsAround;
                        for (int l = 0; l < 4; l++)
                        {
                            if (corner[l])
                            {
                                continue;
                            }
                            if (Caster(map, bands, edifices, indices, below + diagonals[l]))
                            {
                                corner[l] = true;
                                diagOnly[l] = true;
                            }
                        }

                        ABEdgeShadowGeometry.EmitCorners(sm, y, i, j, corner, cardinal, diagOnly);
                    }
                }
                if (sm.verts.Count > 0)
                {
                    sm.FinalizeMesh(MeshParts.Verts | MeshParts.Tris | MeshParts.Colors);
                }
            }
            catch (Exception e)
            {
                ABGuard.Disable(ABGuard.Rendering, e, "V2 below edge shadows");
            }
        }

        /// <summary>An edge-shadow caster at this below cell. Off-map and gutter cells
        /// cast nothing, so no phantom border appears along the band seam.</summary>
        private static bool Caster(Map map, ABBandMap bands, Building[] edifices,
            CellIndices indices, IntVec3 belowNeighbor)
        {
            if (!belowNeighbor.InBounds(map) || bands.InGutter(belowNeighbor))
            {
                return false;
            }
            Thing t = edifices[indices.CellToIndex(belowNeighbor)];
            return t != null && t.def.castEdgeShadows;
        }
    }

    /// <summary>
    /// Vanilla SectionLayer_EdgeShadows' per-cell geometry, extracted VERBATIM so the
    /// below-view port above keeps one authoritative copy of the four asymmetric corner
    /// blocks (they are NOT interchangeable - windings and offset signs differ per
    /// corner). Callers prepare the corner/cardinal/diagOnly arrays from their own caster
    /// rule and coordinate mapping; this emits at (i, j).
    ///
    /// A second consumer once lived here: a sky-mass-scoped replacement of vanilla's own
    /// EdgeShadows and SunShadows layers, which suppressed shadows cast INSIDE the
    /// mountain mass. It was retired along with the wall-sprite suppression it existed to
    /// support - with wall sprites visible again those shadows are correct vanilla
    /// shading, and the redundant-outline problem is fixed in the generator instead.
    /// </summary>
    internal static class ABEdgeShadowGeometry
    {
        internal const float InDist = 0.45f;

        internal static readonly Color32 Shadowed = new Color32(195, 195, 195, byte.MaxValue);

        internal static readonly Color32 Lit = new Color32(byte.MaxValue, byte.MaxValue, byte.MaxValue, byte.MaxValue);

        /// <summary>Vanilla's full ambient quad over a caster's own cell.</summary>
        internal static void EmitCasterCell(LayerSubMesh sm, float y, int i, int j)
        {
            sm.verts.Add(new Vector3(i, y, j));
            sm.verts.Add(new Vector3(i, y, j + 1));
            sm.verts.Add(new Vector3(i + 1, y, j + 1));
            sm.verts.Add(new Vector3(i + 1, y, j));
            sm.colors.Add(Shadowed);
            sm.colors.Add(Shadowed);
            sm.colors.Add(Shadowed);
            sm.colors.Add(Shadowed);
            int count = sm.verts.Count;
            sm.tris.Add(count - 4);
            sm.tris.Add(count - 3);
            sm.tris.Add(count - 2);
            sm.tris.Add(count - 4);
            sm.tris.Add(count - 2);
            sm.tris.Add(count - 1);
        }

        internal static void EmitCorners(LayerSubMesh sm, float y, int i, int j,
            bool[] corner, bool[] cardinal, bool[] diagOnly)
        {
            void ConnectCorner(int idx)
            {
                sm.tris.Add(sm.verts.Count - 2);
                sm.tris.Add(idx);
                sm.tris.Add(sm.verts.Count - 1);
                sm.tris.Add(sm.verts.Count - 1);
                sm.tris.Add(idx);
                sm.tris.Add(idx + 1);
            }
            void CloseCornerTri()
            {
                sm.colors.Add(Shadowed);
                sm.colors.Add(Lit);
                sm.colors.Add(Lit);
                sm.tris.Add(sm.verts.Count - 3);
                sm.tris.Add(sm.verts.Count - 2);
                sm.tris.Add(sm.verts.Count - 1);
            }
            float dx;
            float dz;
            int count2 = sm.verts.Count;
            if (corner[0])
            {
                if (cardinal[0] || cardinal[1])
                {
                    dx = 0f;
                    dz = 0f;
                    if (cardinal[0])
                    {
                        dz = InDist;
                    }
                    if (cardinal[1])
                    {
                        dx = InDist;
                    }
                    sm.verts.Add(new Vector3(i, y, j));
                    sm.colors.Add(Shadowed);
                    sm.verts.Add(new Vector3(i + dx, y, j + dz));
                    sm.colors.Add(Lit);
                    if (corner[1] && !diagOnly[1])
                    {
                        ConnectCorner(sm.verts.Count);
                    }
                }
                else
                {
                    sm.verts.Add(new Vector3(i, y, j));
                    sm.verts.Add(new Vector3(i, y, j + InDist));
                    sm.verts.Add(new Vector3(i + InDist, y, j));
                    CloseCornerTri();
                }
            }
            if (corner[1])
            {
                if (cardinal[1] || cardinal[2])
                {
                    dx = 0f;
                    dz = 0f;
                    if (cardinal[1])
                    {
                        dx = InDist;
                    }
                    if (cardinal[2])
                    {
                        dz = 0f - InDist;
                    }
                    sm.verts.Add(new Vector3(i, y, j + 1));
                    sm.colors.Add(Shadowed);
                    sm.verts.Add(new Vector3(i + dx, y, j + 1 + dz));
                    sm.colors.Add(Lit);
                    if (corner[2] && !diagOnly[2])
                    {
                        ConnectCorner(sm.verts.Count);
                    }
                }
                else
                {
                    sm.verts.Add(new Vector3(i, y, j + 1));
                    sm.verts.Add(new Vector3(i + InDist, y, j + 1));
                    sm.verts.Add(new Vector3(i, y, j + 1 - InDist));
                    CloseCornerTri();
                }
            }
            if (corner[2])
            {
                if (cardinal[2] || cardinal[3])
                {
                    dx = 0f;
                    dz = 0f;
                    if (cardinal[2])
                    {
                        dz = 0f - InDist;
                    }
                    if (cardinal[3])
                    {
                        dx = 0f - InDist;
                    }
                    sm.verts.Add(new Vector3(i + 1, y, j + 1));
                    sm.colors.Add(Shadowed);
                    sm.verts.Add(new Vector3(i + 1 + dx, y, j + 1 + dz));
                    sm.colors.Add(Lit);
                    if (corner[3] && !diagOnly[3])
                    {
                        ConnectCorner(sm.verts.Count);
                    }
                }
                else
                {
                    sm.verts.Add(new Vector3(i + 1, y, j + 1));
                    sm.verts.Add(new Vector3(i + 1, y, j + 1 - InDist));
                    sm.verts.Add(new Vector3(i + 1 - InDist, y, j + 1));
                    CloseCornerTri();
                }
            }
            if (!corner[3])
            {
                return;
            }
            if (cardinal[3] || cardinal[0])
            {
                dx = 0f;
                dz = 0f;
                if (cardinal[3])
                {
                    dx = 0f - InDist;
                }
                if (cardinal[0])
                {
                    dz = InDist;
                }
                sm.verts.Add(new Vector3(i + 1, y, j));
                sm.colors.Add(Shadowed);
                sm.verts.Add(new Vector3(i + 1 + dx, y, j + dz));
                sm.colors.Add(Lit);
                if (corner[0] && !diagOnly[0])
                {
                    ConnectCorner(count2);
                }
            }
            else
            {
                sm.verts.Add(new Vector3(i + 1, y, j));
                sm.verts.Add(new Vector3(i + 1 - InDist, y, j));
                sm.verts.Add(new Vector3(i + 1, y, j + InDist));
                CloseCornerTri();
            }
        }
    }

    /// <summary>Keeps the lower-floor shadow materials' colour in step with vanilla's.</summary>
    [HarmonyPatch(typeof(SkyManager), nameof(SkyManager.SkyManagerUpdate))]
    public static class Patch_SkyManager_ABBelowShadowColors
    {
        private static readonly AccessTools.FieldRef<SkyManager, Map> MapRef =
            AccessTools.FieldRefAccess<SkyManager, Map>("map");

        private static void Postfix(SkyManager __instance)
        {
            // Vanilla sets the shadow colours only for the current map.
            if (MapRef(__instance) == Find.CurrentMap)
            {
                SectionLayer_ABBelowShadows.SyncShadowColors();
            }
        }
    }
}

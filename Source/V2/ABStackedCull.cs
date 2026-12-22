using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// Keeps the lower floors' passes to what the view can see of them (#171). A floor shows
    /// only through the cells <see cref="ABStackedReach"/> reaches, so:
    /// a section is drawn whole when what it prints reaches a reached cell, only its dynamic
    /// layers (sun and edge shadows) when its shadows can, and not at all otherwise;
    /// each floor's DrawDynamicThings call gets its own list of potential contributors.
    /// Vanilla still applies its own culling to this list.
    /// </summary>
    public static class ABStackedCull
    {
        // Counters for tests and measurements.
        public static int CulledSections, ShadowOnlySections, CulledThings, DrawnThings;

        // A missing draw field must not prevent map cache invalidation.
        internal static class DrawFields
        {
            internal static readonly AccessTools.FieldRef<DynamicDrawManager, List<Thing>> Things =
                AccessTools.FieldRefAccess<DynamicDrawManager, List<Thing>>("drawThings");
            internal static readonly AccessTools.FieldRef<DynamicDrawManager, bool> DrawingNow =
                AccessTools.FieldRefAccess<DynamicDrawManager, bool>("drawingNow");
        }

        private static readonly List<Thing>[] floorThings = new List<Thing>[32];
        private static readonly (CellRect view, CellRect padded)[] camera = new (CellRect, CellRect)[32];
        private static int firstFloor, endFloor;

        /// <summary>The map's list while a floor's list stands in for it.</summary>
        private static List<Thing> mapThings;
        private static DynamicDrawManager swapped;
        internal static DynamicDrawManager FrameManager { get; private set; }
        private static int nextFloor;
        internal static bool DynamicFaulted;
        private static Exception interruptedWalk;
        private static bool outerWalk;

        // Inner calls clear drawingNow before their postfixes run. Remember any walk
        // they interrupted until the caller's flag is restored.
        [HarmonyPatch(typeof(DynamicDrawManager), nameof(DynamicDrawManager.DrawDynamicThings))]
        private static class FloorWalk
        {
            [HarmonyPriority(Priority.First)]
            private static void Prefix(DynamicDrawManager __instance, bool ___drawingNow, out (bool drawing, bool outer)? __state)
            {
                __state = null;
                if (__instance == swapped)
                {
                    __state = (___drawingNow, outerWalk);
                    outerWalk |= ___drawingNow;
                }
            }

            private static void Finalizer(Exception __exception, ref bool ___drawingNow, (bool drawing, bool outer)? __state)
            {
                if (__state.HasValue)
                {
                    // The outer Draw loop may catch a nested initialization fault.
                    // Vanilla clears drawingNow after disposal, before postfixes.
                    if (__exception != null && ___drawingNow)
                    {
                        interruptedWalk ??= __exception;
                    }
                    ___drawingNow = __state.Value.drawing;
                    outerWalk = __state.Value.outer;
                }
            }
        }

        // Shadows land this far from what casts them this frame, in cells (vanilla's
        // SectionLayer_SunShadows.GetSunShadowsViewRect reach).
        private static int shadowMinX, shadowMaxX, shadowMinZ, shadowMaxZ;

        // What each section's things reach, by section index; measured again after a change to
        // a cell's things or buildings.
        private static Map extentMap;
        private static CellRect[] extents;
        private static bool[] extentValid;
        private static int extentRows;

        /// <summary>Once a frame, before the floors: sorts the map's dynamic things into the
        /// lower floors' lists, by the floor they stand on, keeping those whose drawing reaches
        /// a reached cell or whose linked position is resolved during drawing. Offscreen
        /// drawables still go to every floor.</summary>
        internal static void BeginFrame(Map map, ABBandMap bands, int lowest, int viewBand, CellRect view)
        {
            Vector2 v = GenCelestial.GetLightSourceInfo(map, GenCelestial.LightType.Shadow).vector;
            shadowMinX = v.x < 0f ? Mathf.FloorToInt(v.x) : 0;
            shadowMaxX = v.x < 0f ? 0 : Mathf.CeilToInt(v.x);
            shadowMinZ = v.y < 0f ? Mathf.FloorToInt(v.y) : 0;
            shadowMaxZ = v.y < 0f ? 0 : Mathf.CeilToInt(v.y);
            for (int b = lowest; b < viewBand; b++)
            {
                (floorThings[b] ??= new List<Thing>(64)).Clear();
                CellRect floorView = view.MovedBy(0, (b - viewBand) * bands.Slot).ClipInsideRect(bands.RectOfBand(b));
                camera[b] = (floorView, floorView.ExpandedBy(1).ClipInsideMap(map));
            }
            firstFloor = lowest;
            endFloor = viewBand;
            int slot = bands.Slot;
            List<Thing> all = DrawFields.Things(map.dynamicDrawManager);
            for (int i = 0; i < all.Count; i++)
            {
                Thing t = all[i];
                if (t.def.drawOffscreen)
                {
                    for (int b = lowest; b < viewBand; b++)
                    {
                        floorThings[b].Add(t);
                    }
                    continue;
                }
                // Use vanilla's fog and depth cell for the floor. OccupiedDrawRect
                // uses Position and the rotated nominal DrawSize, even for pawns.
                IntVec3 cell = t is Pawn ? t.DrawPos.ToIntVec3() : t.Position;
                int band = cell.z / slot;
                if (band < lowest || band >= viewBand)
                {
                    continue;
                }
                // Reject camera misses before measuring the art against the openings.
                if (!camera[band].padded.Overlaps(t.OccupiedDrawRect()) || !ReachesOpening(t, band))
                {
                    CulledThings++;
                    continue;
                }
                floorThings[band].Add(t);
                DrawnThings++;
            }
            nextFloor = lowest;
            FrameManager = map.dynamicDrawManager;
        }

        private static bool ReachesOpening(Thing t, int band)
        {
            // A linked MoteDualAttached keeps its spawn Position. DrawAt resolves
            // its midpoint and may scale it to the link length. Until then only
            // the camera test is reliable, even for links behind solid floor.
            if (t is MoteDualAttached linked && linked.link1.Linked)
            {
                return true;
            }
            return ABStackedReach.AnyReached(band, DrawExtent(t));
        }

        internal static CellRect CameraRect(int band) => camera[band].view;

        /// <summary>After the floors: lets go of this frame's things.</summary>
        internal static void EndFrame()
        {
            FrameManager = null;
            for (int b = firstFloor; b < endFloor; b++)
            {
                floorThings[b]?.Clear();
            }
            firstFloor = endFloor = 0;
        }

        // Removal can run on the loader thread. Leave the current walk and its arrays alone.
        internal static void ForgetExtentOwner(Map removed)
        {
            if (removed == null || ReferenceEquals(removed, extentMap))
                extentMap = null;
        }

        /// <summary>The map changed or went away: lets go of it.</summary>
        internal static void Forget()
        {
            EndFrame();
            extentMap = null;
            extents = null;
            extentValid = null;
        }

        /// <summary>Remove from pending floors, including during planning and section drawing.
        /// Keep the current list intact while vanilla indexes it alongside its cull array.</summary>
        internal static void RemovedDuringFloor(DynamicDrawManager manager, Thing t)
        {
            if ((mapThings ?? DrawFields.Things(manager)).Contains(t))
            {
                // Not removed after all (a mod's prefix may have declined it).
                return;
            }
            bool pinned = manager == swapped && (outerWalk || DrawFields.DrawingNow(manager));
            for (int b = pinned ? nextFloor + 1 : nextFloor; b < endFloor; b++)
            {
                floorThings[b]?.Remove(t);
            }
        }

        /// <summary>Floor <paramref name="band"/>'s DrawDynamicThings call, with the floor's list
        /// standing in for the map's. The map's list is put back even if the call throws.</summary>
        internal static void DrawThings(Map map, int band)
        {
            DynamicDrawManager manager = map.dynamicDrawManager;
            List<Thing> all = DrawFields.Things(manager);
            // Motes are things, unlike flecks, so the effects switch leaves them out here.
            DrawFields.Things(manager) = ABGpuTrace.NoEffects
                ? floorThings[band].FindAll(t => t.def.category != ThingCategory.Mote) : floorThings[band];
            mapThings = all;
            swapped = manager;
            nextFloor = band;
            try
            {
                // Stays set if vanilla's call throws: its walk may not have disposed its
                // temporary array, so calling it again could leak again.
                DynamicFaulted = true;
                manager.DrawDynamicThings();
                if (interruptedWalk != null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(interruptedWalk);
                }
                DynamicFaulted = false;
            }
            finally
            {
                DrawFields.Things(manager) = all;
                interruptedWalk = null;
                nextFloor = band + 1;
                mapThings = null;
                swapped = null;
            }
        }

        /// <summary>The map's list, when <paramref name="manager"/> is drawing a floor's list.</summary>
        internal static List<Thing> MapListDuringFloor(DynamicDrawManager manager) => manager == swapped ? mapThings : null;

        /// <summary>How a section is drawn for floor <paramref name="band"/>: whole, its dynamic
        /// layers only, or not at all.</summary>
        internal static SectionDraw Decide(Section section, int band, CellRect view)
        {
            CellRect printed = PrintedExtent(section);
            if (view.Overlaps(printed) && ABStackedReach.AnyReached(band, printed))
            {
                return SectionDraw.Whole;
            }
            // Sun shadows fall up to the light's reach from what casts them; edge shadows a
            // cell past the section.
            CellRect cells = section.CellRect.ExpandedBy(1);
            CellRect shadows = CellRect.FromLimits(cells.minX + shadowMinX, cells.minZ + shadowMinZ, cells.maxX + shadowMaxX, cells.maxZ + shadowMaxZ);
            if (ABStackedReach.AnyReached(band, shadows))
            {
                ShadowOnlySections++;
                return SectionDraw.Dynamic;
            }
            CulledSections++;
            return SectionDraw.None;
        }

        internal enum SectionDraw
        {
            None,
            Dynamic,
            Whole,
        }

        /// <summary>What the section draws reaches: vanilla's bounds and the draw extent of every
        /// thing it prints. Measured from the things there now, so a change not yet printed
        /// counts too.</summary>
        private static CellRect PrintedExtent(Section section)
        {
            Map map = section.map;
            int nx = (map.Size.x + Section.Size - 1) / Section.Size;
            int nz = (map.Size.z + Section.Size - 1) / Section.Size;
            if (map != extentMap || extents == null || extents.Length != nx * nz)
            {
                extentMap = map;
                extentRows = nz;
                extents = new CellRect[nx * nz];
                extentValid = new bool[nx * nz];
            }
            int i = IndexOf(section);
            if (extentValid[i])
            {
                return extents[i].Encapsulate(section.Bounds);
            }
            CellRect r = section.CellRect;
            ThingGrid grid = map.thingGrid;
            foreach (IntVec3 c in section.CellRect)
            {
                List<Thing> list = grid.ThingsListAtFast(c);
                for (int k = 0; k < list.Count; k++)
                {
                    Thing t = list[k];
                    DrawerType d = t.def.drawerType;
                    if (t.Position == c && (d == DrawerType.MapMeshOnly || d == DrawerType.MapMeshAndRealTime))
                    {
                        r = r.Encapsulate(DrawExtent(t));
                    }
                }
            }
            extents[i] = r;
            extentValid[i] = true;
            return r.Encapsulate(section.Bounds);
        }

        internal static void CellChanged(Map map, IntVec3 c)
        {
            if (extentValid != null && map == extentMap && c.InBounds(map))
            {
                int i = c.x / Section.Size * extentRows + c.z / Section.Size;
                if (i < extentValid.Length)
                {
                    extentValid[i] = false;
                }
            }
        }

        private static int IndexOf(Section section) => section.botLeft.x / Section.Size * extentRows + section.botLeft.z / Section.Size;

        /// <summary>The cells a thing's drawing can cover: its graphic's size about where it is
        /// drawn (draw offsets included), as a square wide enough for any rotation, and for
        /// plants, pawns, motes and turret tops the sizes their own drawing uses.</summary>
        public static CellRect DrawExtent(Thing t)
        {
            Vector3 drawPos = t.DrawPos;
            Vector3 c = drawPos;
            float size = Mathf.Max(t.def.size.x, t.def.size.z);
            GraphicData data = t.def.graphicData;
            if (t is Pawn pawn)
            {
                // The body (humanlike meshes are 1.5 wide) and a cell's slack for the head,
                // apparel, weapon and carried things.
                Vector2 body = pawn.Drawer?.renderer?.BodyGraphic?.drawSize
                    ?? (pawn.RaceProps.Humanlike ? (Vector2?)null : pawn.ageTracker?.CurKindLifeStage?.bodyGraphicData?.drawSize)
                    ?? Vector2.one;
                size = Mathf.Max(size, Mathf.Max(1.5f, Mathf.Max(body.x, body.y)) + 1.5f);
            }
            else if (t is Plant && t.def.plant != null && data != null)
            {
                // Plant.Print: the mesh is drawSize.x times the visual size, its centre raised so
                // its bottom sits on the cell's bottom edge.
                float visual = t.def.plant.visualSizeRange.max;
                c = t.Position.ToVector3Shifted();
                c.z = Mathf.Max(c.z, t.Position.z + visual / 2f);
                size = Mathf.Max(size, data.drawSize.x * visual);
            }
            else if (data != null)
            {
                Vector2 drawn = t.DrawSize;
                size = Mathf.Max(size, Mathf.Max(drawn.x, drawn.y));
                Vector3 offset = data.DrawOffsetForRot(t.Rotation);
                c.x += offset.x;
                c.z += offset.z;
                if (t.def.building != null && t is Building_Turret)
                {
                    BuildingProperties b = t.def.building;
                    size = Mathf.Max(size, b.turretTopDrawSize + 2f * b.turretTopOffset.magnitude);
                }
            }
            CellRect r = RotatedExtent(c, size);
            if (t is Mote mote && data != null)
            {
                // Graphic_Mote scales at DrawPos. Keep the nominal offset extent
                // too, since a mote can use an ordinary graphic such as Graphic_Single.
                Vector3 scale = mote.ExactScale;
                float scaled = Mathf.Max(Mathf.Abs(data.drawSize.x * scale.x), Mathf.Abs(data.drawSize.y * scale.z));
                r = r.Encapsulate(RotatedExtent(drawPos, scaled));
            }
            else if (t is Pawn)
            {
                // A pawn's drawn position only catches up with its cell when it is drawn (its
                // tween), so a pawn that moved while not drawn is also judged by its cell.
                r = r.Encapsulate(RotatedExtent(t.Position.ToVector3Shifted(), size));
            }
            return r;
        }

        private static CellRect RotatedExtent(Vector3 centre, float size)
        {
            // Half the diagonal covers any rotation.
            float half = size * 0.7072f;
            return CellRect.FromLimits(Mathf.FloorToInt(centre.x - half), Mathf.FloorToInt(centre.z - half),
                Mathf.FloorToInt(centre.x + half), Mathf.FloorToInt(centre.z + half));
        }
    }

    /// <summary>A change to a cell's things marks its section's extent for measuring again.</summary>
    [HarmonyPatch(typeof(MapDrawer), nameof(MapDrawer.MapMeshDirty), new[] { typeof(IntVec3), typeof(ulong), typeof(bool), typeof(bool) })]
    public static class Patch_MapDrawer_ABStackedCullExtent
    {
        private static readonly AccessTools.FieldRef<MapDrawer, Map> MapRef = AccessTools.FieldRefAccess<MapDrawer, Map>("map");

        private static void Postfix(MapDrawer __instance, IntVec3 loc, ulong dirtyFlags)
        {
            // Snow, terrain, fog and the like don't move what is printed.
            if ((dirtyFlags & ((ulong)MapMeshFlagDefOf.Things | (ulong)MapMeshFlagDefOf.Buildings)) != 0)
            {
                ABStackedCull.CellChanged(MapRef(__instance), loc);
            }
        }
    }

    /// <summary>A thing spawned or despawned inside a floor's DrawDynamicThings call (vanilla
    /// warns that it shouldn't happen) changes the map's list; one despawned also leaves the
    /// floors' lists still to be drawn.</summary>
    [HarmonyPatch]
    public static class Patch_DynamicDrawManager_ABStackedCullList
    {
        private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(DynamicDrawManager), nameof(DynamicDrawManager.RegisterDrawable));
            yield return AccessTools.Method(typeof(DynamicDrawManager), nameof(DynamicDrawManager.DeRegisterDrawable));
        }

        // Prefixes that run after this one see the real map list.
        [HarmonyPriority(Priority.First)]
        private static void Prefix(DynamicDrawManager __instance, out List<Thing> __state)
        {
            __state = null;
            List<Thing> map = ABStackedCull.MapListDuringFloor(__instance);
            if (map != null)
            {
                __state = ABStackedCull.DrawFields.Things(__instance);
                ABStackedCull.DrawFields.Things(__instance) = map;
            }
        }

        private static Exception Finalizer(Exception __exception, DynamicDrawManager __instance, List<Thing> __state, Thing t, System.Reflection.MethodBase __originalMethod)
        {
            if (__state != null)
            {
                ABStackedCull.DrawFields.Things(__instance) = __state;
            }
            // A postfix can throw after removal. RemovedDuringFloor checks actual membership.
            if ((__state != null || __instance == ABStackedCull.FrameManager)
                && __originalMethod.Name == nameof(DynamicDrawManager.DeRegisterDrawable))
            {
                ABStackedCull.RemovedDuringFloor(__instance, t);
            }
            return __exception;
        }
    }
}

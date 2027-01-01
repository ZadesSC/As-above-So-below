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
    /// V2 - which band the player is looking at, and keeping the camera inside it.
    ///
    /// Band isolation is mostly FREE: MapDrawer.DrawMapMesh only draws sections that
    /// overlap the camera's ViewRect, so a band the camera cannot see costs nothing to
    /// render. Clamping the camera to the current band's z-range is therefore the whole
    /// of "hide the other levels" - no section-layer surgery, and above all no
    /// DrawPosOffsetPatcher (V1 had to patch hundreds of DrawPos getters on
    /// ParallelPreDraw worker threads purely because the level below was a different Map;
    /// here it is the same map, so the problem does not exist).
    /// </summary>
    public static class ABBandView
    {
        // The band being viewed lives on ABBandMap.viewBand. It used to be a static
        // Dictionary<int,int> keyed by map.uniqueID here, which was never cleared - and
        // uniqueID restarts at 0 for each new game, so every new or loaded colony inherited
        // the previous colony's band. See ABBandMap.viewBand.

        public static int CurrentBand(Map map)
        {
            if (map == null)
            {
                return 0;
            }
            ABBandMap bands = ABBands.CompOf(map);
            if (bands == null || !bands.Banded)
            {
                return 0;
            }
            if (bands.viewBand >= 0 && bands.BandExists(bands.viewBand))
            {
                return bands.viewBand;
            }
            return bands.surfaceBand;
        }

        public static int CurrentLevel(Map map)
        {
            ABBandMap bands = ABBands.CompOf(map);
            return bands == null || !bands.Banded ? 0 : CurrentBand(map) - bands.surfaceBand;
        }

        /// <summary>Switch bands, preserving the in-band position and the zoom. Because
        /// bands are aligned 1:1 the camera lands on exactly the cell above/below the one
        /// it was looking at, which is what makes the column read as a single place.</summary>
        public static bool SetBand(Map map, int band, bool preserveXZ = true)
        {
            ABBandMap bands = ABBands.CompOf(map);
            if (map == null || bands == null || !bands.Banded || !bands.BandExists(band))
            {
                return false;
            }
            // LOOKING UP IS FREE; LOOKING DOWN NEEDS STAIRS.
            //
            // You can see a mountain from the ground, so gating the view of a level ABOVE
            // the surface behind construction was arbitrary - the terrain up there is
            // simply visible. What lies BELOW is genuinely unknown until something digs
            // into it, so that gate stays and doubles as the reveal.
            if (band < bands.surfaceBand && !bands.IsOpen(band))
            {
                Messages.Message("AB_LevelNotDug".Translate(),
                    MessageTypeDefOf.RejectInput, false);
                return false;
            }
            int old = CurrentBand(map);
            bands.viewBand = band;
            Patch_CameraDriver_ABClipViewToBand.Invalidate();
            // Arm/release the Perspective Shift peek in the SAME frame as the band change.
            // The per-frame reconcile in the clamp postfix would otherwise land one frame
            // late, which is one frame of PS dragging the camera off the band the player
            // just asked for.
            PerspectiveShiftCompat.SyncPeek(map);
            if (preserveXZ && Find.CameraDriver != null)
            {
                IntVec3 look = CameraCell(map);
                if (bands.BandOf(look) == old)
                {
                    IntVec3 moved = bands.Translate(look, band);
                    if (moved.InBounds(map))
                    {
                        Find.CameraDriver.SetRootPosAndSize(
                            new Vector3(moved.x + 0.5f, 0f, moved.z + 0.5f),
                            Find.CameraDriver.ZoomRootSize);
                    }
                }
            }
            return true;
        }

        /// <summary>
        /// THE VIEW FOLLOWS A FOLLOWED PAWN ACROSS LEVELS. Called from both wormhole carry
        /// sites, immediately after the teleport.
        ///
        /// A transit moves a pawn to a band the camera may not be viewing. For an ordinary
        /// hauler that is fine - the player was not watching it in particular, and yanking
        /// the view every time anyone used the stairs would make a busy stairwell
        /// unwatchable. But when the camera is LOCKED to that pawn the situation inverts:
        /// Perspective Shift's avatar camera (and vanilla's own follow-selected mode, which
        /// Simple Camera Setting drives) re-centre on the pawn every frame, so after a
        /// transit the camera is dragged towards a band the view refuses to draw, and the
        /// player gets the band curtain with a selection bracket floating on it (field
        /// report, window 7). For a locked camera the pawn's transit IS the player's own
        /// level change - the same reading Patch_CameraJumper_ABBandJump already gives a
        /// colonist-bar double-click - so the viewed band switches with it.
        ///
        /// Deliberately NOT fired for plain selection without follow: selecting a miner and
        /// sending him downstairs while watching the surface is normal play, and vanilla's
        /// camera does not chase selection either.
        /// </summary>
        public static void FollowTransit(Pawn pawn)
        {
            try
            {
                if (pawn == null || !pawn.Spawned)
                {
                    return;
                }
                Map map = pawn.Map;
                if (map == null || map != Find.CurrentMap)
                {
                    return; // never yank the view for a transit on a map not being watched
                }
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded)
                {
                    return;
                }
                int band = bands.BandOf(pawn.Position);
                if (band == CurrentBand(map) || !bands.BandExists(band))
                {
                    return;
                }
                bool locked = PerspectiveShiftCompat.AvatarPawn() == pawn;
                if (!locked)
                {
                    CameraDriver cam = Find.CameraDriver;
                    locked = cam != null && cam.config != null && cam.config.followSelected
                        && Find.Selector != null && Find.Selector.IsSelected(pawn);
                }
                if (!locked)
                {
                    return;
                }
                // preserveXZ:false for the same reason the colonist-bar jump uses it: the
                // follower re-centres on the pawn within a frame, so preserving the old
                // in-band position would only add a visible double move.
                ABLog.Dev("V2: view following " + pawn.LabelShort + " to band " + band + ".");
                SetBand(map, band, preserveXZ: false);
                // preserveXZ:false leaves the camera for the follower to re-centre, which is
                // right for vanilla follow-selected (it snaps) and wrong for Perspective
                // Shift (it lerps 10% a frame, so a band stride becomes a long glide through
                // the gutter). Close the distance for PS so its lerp is a no-op and the
                // transit reads as a cut.
                PerspectiveShiftCompat.SnapToAvatar(pawn);
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: FollowTransit threw: " + e, 762195937);
            }
        }

        /// <summary>
        /// LAND ON THE COLONY, whatever the start spot ended up saying.
        ///
        /// Vanilla's Game.InitNewGame finishes with
        /// <c>JumpToCurrentMapLoc(MapGenerator.PlayerStartSpot)</c>, which is correct on an
        /// ordinary map because nothing moves the colony after the spot is chosen. On a
        /// banded map two things can, and both run AFTER the pawns are on the ground:
        /// RescueStrandedColonists relocates anything the pod scatter threw across a gutter
        /// into a band the carve is about to erase, and the carve itself can make the
        /// recorded spot unstandable. Either way the camera obeys a cell the colony is no
        /// longer standing on, and the player opens their new game looking at empty ground -
        /// intermittently, because it depends on where the scatter happened to land.
        ///
        /// Rather than chase the discrepancy, the camera is aimed at the pawns THEMSELVES,
        /// which is what the start spot was only ever a proxy for. That is the same answer
        /// the LOAD path already reaches in ABBandMap.FinalizeInit, for the same stated
        /// reason ("camera does not land on pawns as expected"); this closes the matching
        /// hole on the NEW-GAME path, which had no equivalent.
        ///
        /// Runs from GameComponent.StartedNewGame, which is the last thing InitNewGame does
        /// and therefore the only hook that lands AFTER vanilla's own camera jump. A
        /// GameComponent.FinalizeInit hook would be overwritten by it.
        ///
        /// rememberedCameraPos is written by hand as well as the live camera. The deferred
        /// delegate in ABBandMap.FinalizeInit judges by that field rather than the camera
        /// (deliberately - it cannot rely on the ordering of vanilla's own restore), so
        /// leaving it stale would let the load-path fixer immediately undo this one.
        /// </summary>
        public static bool LandOnColony(Map map)
        {
            ABBandMap bands = ABBands.CompOf(map);
            if (map == null || bands == null || !bands.Banded)
            {
                return false; // ordinary map: vanilla's jump is already right
            }
            try
            {
                if (!TryColonyAnchor(map, out IntVec3 anchor))
                {
                    return false;
                }

                JumpTo(map, anchor);
                if (map.rememberedCameraPos != null && Find.CameraDriver != null)
                {
                    map.rememberedCameraPos.rootPos =
                        new Vector3(anchor.x + 0.5f, 0f, anchor.z + 0.5f);
                    map.rememberedCameraPos.rootSize = Find.CameraDriver.ZoomRootSize;
                }
                ABLog.Dev("V2: new game camera landed on the colony at " + anchor
                    + " (band " + bands.BandOf(anchor) + ", start spot was "
                    + (MapGenerator.PlayerStartSpotValid
                        ? MapGenerator.PlayerStartSpot.ToString() : "invalid") + ").");
                return true;
            }
            catch (Exception e)
            {
                Log.Warning(ABLog.Tag + " V2: could not land the camera on the colony: " + e);
                return false;
            }
        }

        /// <summary>
        /// WHERE THE COLONY ACTUALLY IS, as a single cell. Shared by the new-game camera
        /// landing above and by the Immersive Opening bridge, which needs the same answer
        /// to aim its cinematic - two callers deriving "the colony" separately would
        /// eventually disagree, and the cinematic handing over to a different place than it
        /// framed is exactly the kind of seam a player notices.
        /// </summary>
        public static bool TryColonyAnchor(Map map, out IntVec3 anchor)
        {
            anchor = IntVec3.Invalid;
            if (map == null)
            {
                return false;
            }
            int best = int.MaxValue;
            int sumX = 0;
            int sumZ = 0;
            int n = 0;
            foreach (Pawn p in map.mapPawns.FreeColonistsSpawned)
            {
                sumX += p.Position.x;
                sumZ += p.Position.z;
                n++;
            }
            if (n == 0)
            {
                // No free colonists at all - a mech or animal start, or a scenario that
                // spawns nothing. Any player thing is a better aim point than a start
                // spot nobody is standing on.
                foreach (Thing t in map.listerThings.AllThings)
                {
                    if (t.Faction != null && t.Faction.IsPlayer && t.Spawned)
                    {
                        sumX += t.Position.x;
                        sumZ += t.Position.z;
                        n++;
                    }
                }
            }
            if (n == 0)
            {
                return false;
            }
            IntVec3 centroid = new IntVec3(sumX / n, 0, sumZ / n);

            // Aim at the pawn NEAREST the centroid, not the centroid itself: with pods
            // scattered around a lake or a rock face the mean of the positions can be a
            // cell nobody is anywhere near, and framing the group on a real member is
            // both closer to vanilla's intent and never inside a mountain.
            foreach (Pawn p in map.mapPawns.FreeColonistsSpawned)
            {
                int d = (p.Position - centroid).LengthHorizontalSquared;
                if (d < best)
                {
                    best = d;
                    anchor = p.Position;
                }
            }
            if (!anchor.IsValid)
            {
                anchor = centroid;
            }
            return anchor.InBounds(map);
        }

        public static void JumpTo(Map map, IntVec3 cell)
        {
            ABBandMap bands = ABBands.CompOf(map);
            if (bands == null || !bands.Banded)
            {
                CameraJumper.TryJump(new GlobalTargetInfo(cell, map));
                return;
            }
            int band = bands.BandOf(cell);
            // CUT across bands, PAN within one - the same rule Patch_CameraJumper_ABBandJump
            // applies to vanilla jumps. That patch cannot rescue THIS call on its own:
            // viewBand is already switched by the time its prefix compares bands, so a
            // cross-band jump looks same-band to it and vanilla's default Pan survives -
            // seen from the link gizmos as the camera sweeping through the gutter and the
            // intervening level (field report, window 8). Decide the mode BEFORE writing
            // viewBand.
            CameraJumper.MovementMode mode = band != bands.viewBand
                ? CameraJumper.MovementMode.Cut
                : CameraJumper.MovementMode.Pan;
            bands.viewBand = band;
            Patch_CameraDriver_ABClipViewToBand.Invalidate();
            CameraJumper.TryJump(new GlobalTargetInfo(cell, map), mode);
        }

        private static IntVec3 CameraCell(Map map)
        {
            Vector3 p = Find.CameraDriver.MapPosition.ToVector3();
            IntVec3 c = new IntVec3(Mathf.RoundToInt(p.x), 0, Mathf.RoundToInt(p.z));
            return c.InBounds(map) ? c : map.Center;
        }

        public static bool TryStep(Map map, int delta)
        {
            ABBandMap bands = ABBands.CompOf(map);
            if (bands == null || !bands.Banded)
            {
                return false;
            }
            return SetBand(map, CurrentBand(map) + delta);
        }

        /// <summary>World-space z bounds of the current band. The camera must keep its
        /// whole VIEW inside these, not just its centre - see the clamp below.</summary>
        public static bool TryBandBounds(Map map, out float minZ, out float maxZ)
        {
            return TryBoundsOf(map, CurrentBand(map), out minZ, out maxZ);
        }
        private static bool TryBoundsOf(Map map, int band, out float minZ, out float maxZ)
        {
            minZ = 0f;
            maxZ = 0f;
            ABBandMap aBBandMap = ABBands.CompOf(map);
            if (map == null || aBBandMap == null || !aBBandMap.Banded)
            {
                return false;
            }

            CellRect cellRect = aBBandMap.RectOfBand(band);
            minZ = cellRect.minZ;
            maxZ = cellRect.maxZ + 1;
            return true;
        }

        public static bool TryRenderBandBounds(Map map, out float minZ, out float maxZ)
        {
            return TryBoundsOf(map, RenderBand(map), out minZ, out maxZ);
        }

        public static int RenderBand(Map map)
        {
            int band;
            return ProgressRendererCompat.TryPinnedBand(map, out band) ? band : CurrentBand(map);
        }

    }

    /// <summary>
    /// HIDES THE OTHER LEVELS, whatever the camera does.
    ///
    /// Clipping the view rect to the current band is the whole mechanism, and it is one
    /// patch because vanilla funnels both halves of "what is on screen" through this one
    /// property:
    ///   - MapDrawer.ViewRect is `Find.CameraDriver.CurrentViewRect.ExpandedBy(1)...`, and
    ///     DrawMapMesh only calls Section.DrawSection for sections overlapping it, so
    ///     terrain, buildings, plants and items outside the band stop drawing.
    ///   - DynamicDrawManager.ComputeCulledThings builds its cull job from the same
    ///     property, so pawns and other dynamic things outside the band are culled too.
    ///
    /// Patching here rather than at either draw site avoids touching
    /// ThingCullDetails - a PRIVATE nested struct, which a postfix cannot name in its
    /// signature - and avoids a per-thing loop on a per-frame path.
    ///
    /// This is what makes any edge overhang visually harmless: the neighbouring band simply
    /// is not drawn, so the player sees empty space past the edge of the level they are on.
    ///
    /// ALWAYS ACTIVE as of the baked-bounds rework. It used to be gated on the free-pan
    /// setting, on the reasoning that a strictly clamped camera makes the clip a no-op.
    /// That reasoning died with the setting: per-level `panMargin` values mean the view is
    /// *expected* to overhang, so the clip is now the load-bearing guarantee rather than a
    /// redundant one. It is memoised per frame, so being unconditional costs one branch.
    ///
    /// The returned rect is modified, not the cached `lastViewRect` field, so vanilla's
    /// per-frame cache is not corrupted.
    /// </summary>
    [HarmonyPatch(typeof(CameraDriver), nameof(CameraDriver.CurrentViewRect), MethodType.Getter)]
    public static class Patch_CameraDriver_ABClipViewToBand
    {
        // Per-frame memo, mirroring vanilla's own lastViewRectGetFrame caching right next
        // door. CurrentViewRect is read several times a frame by vanilla and three more
        // times by this mod, and resolving the bounds costs TWO ConditionalWeakTable
        // probes (TryBandBounds and CurrentBand each call ABBands.CompOf). Recomputing that
        // per call on a per-frame render path is exactly the kind of cost this mod has
        // measured and removed before.
        private static int cachedFrame = -1;

        private static bool cachedActive;

        private static int cachedLo;

        private static int cachedHi;

        private static Map cachedMap;

        /// <summary>Called when the viewed band changes, so the clip cannot lag a frame
        /// behind a level switch.</summary>
        public static void Invalidate()
        {
            cachedFrame = -1;
            cachedMap = null;
        }

        /// <summary>First row of the floor being drawn, or -1 when nothing of this map is clipped
        /// (a map without floors, a gravship capture, an export across several floors, or a map
        /// other than the current one, such as a vehicle's interior drawn on top of it).</summary>
        internal static int FirstRowDrawn(Map map)
        {
            Refresh();
            return cachedActive && map == cachedMap && !ProgressRendererCompat.PhysicalExportRows ? cachedLo : -1;
        }

        /// <summary>Whether this cell of the map belongs to a floor other than the one drawn.</summary>
        internal static bool OnOtherFloor(Map map, IntVec3 cell)
        {
            Refresh();
            return cachedActive && (cell.z < cachedLo || cell.z > cachedHi) && map == cachedMap
                && !ProgressRendererCompat.PhysicalExportRows;
        }

        private static void Refresh()
        {
            if (cachedFrame == Time.frameCount)
            {
                return;
            }
            cachedFrame = Time.frameCount;
            cachedActive = false;
            Map currentMap = Find.CurrentMap;
            cachedMap = currentMap;
            if (currentMap != null && !WorldComponent_GravshipController.GravshipRenderInProgess && ABBandView.TryRenderBandBounds(currentMap, out var minZ, out var maxZ))
            {
                cachedActive = true;
                cachedLo = Mathf.RoundToInt(minZ);
                cachedHi = Mathf.RoundToInt(maxZ) - 1;
            }
        }

        internal static void PinExport(CellRect band)
        {
            cachedFrame = Time.frameCount;
            cachedActive = true;
            cachedMap = Find.CurrentMap;
            cachedLo = band.minZ;
            cachedHi = band.maxZ;
        }

        private static void Postfix(ref CellRect __result)
        {
            if (ABStacked.InBandPass)
            {
                // Stacked rendering: a lower floor's draw calls see that floor's area.
                __result = ABStacked.PassRect;
                return;
            }
            try
            {
                Refresh();
                if (!cachedActive)
                {
                    return;
                }

                int num = cachedLo;
                int num2 = cachedHi;
                if (__result.minZ < num || __result.maxZ > num2)
                {
                    CellRect cellRect = __result;
                    if (cellRect.maxZ < num)
                    {
                        cellRect.minZ = num;
                        cellRect.maxZ = num;
                    }
                    else if (cellRect.minZ > num2)
                    {
                        cellRect.minZ = num2;
                        cellRect.maxZ = num2;
                    }
                    else
                    {
                        cellRect.minZ = Mathf.Max(cellRect.minZ, num);
                        cellRect.maxZ = Mathf.Min(cellRect.maxZ, num2);
                    }

                    __result = cellRect;
                }
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// Holds the camera to the current band, using the BAKED per-level bounds in
    /// ABCameraBounds rather than a player-facing setting.
    ///
    /// Run #7 caught the naive version: clamping only rootPos (the view CENTRE) still let
    /// the viewport overhang the band edge, so the gutter and the neighbouring level were
    /// visible as a strip along the top/bottom of the screen. The camera is orthographic,
    /// so the visible half-height in world units IS RootSize - the centre must therefore
    /// stay RootSize away from each band edge, and the zoom must not exceed half the band
    /// height or no centre position can satisfy that. That remains the derived default
    /// (`maxZoom &lt;= 0`, `panMargin == 0`); a level may now widen either deliberately,
    /// because the view clip above guarantees the overhang shows empty space and never the
    /// neighbouring level.
    /// </summary>
    [HarmonyPatch(typeof(CameraDriver), nameof(CameraDriver.Update))]
    public static class Patch_CameraDriver_ABClampToBand
    {
        /// <summary>
        /// ⚠ LAST AMONG Update POSTFIXES, ON PURPOSE. Camera mods overwhelmingly do their
        /// work in a postfix of this same method - Perspective Shift slams `rootPos` to its
        /// avatar there, Simple Camera Setting re-centres on the followed pawn there - and
        /// whoever runs last decides where the camera is. A band clamp that runs first is
        /// not a clamp; it is a suggestion that the next postfix overwrites, and the view
        /// then leaves the band while the view-rect clip keeps the band the only thing
        /// drawn, which reads as the map going blank. Priority.Last is not a courtesy here,
        /// it is the ordering the invariant depends on.
        /// </summary>
        [HarmonyPriority(Priority.Last)]
        private static void Postfix(CameraDriver __instance)
        {
            try
            {
                // The camera updates every frame, also while a save is read or written,
                // when the band component may be only partly loaded.
                if (Current.ProgramState != ProgramState.Playing
                    || Scribe.mode != LoadSaveMode.Inactive
                    || !ABGuard.On(ABGuard.Camera))
                {
                    return;
                }
                Map map = Find.CurrentMap;
                // Loading a save from a running game disposes the old maps at once, then
                // MemoryUtility.ClearAllMapsAndWorld nulls their fields (map.info among them,
                // which Map.Size reads) on the loading thread before it drops them from the
                // list. Until then the old map is still the current one.
                if (map == null || map.Disposed || !ABBandView.TryBandBounds(map, out float minZ, out float maxZ))
                {
                    return;
                }
                // Per-frame reconcile: this is the one hook that cannot be skipped, so a
                // peek can never outlive the avatar, the playstyle, or the map.
                PerspectiveShiftCompat.SyncPeek(map);
                if (ABCameraBounds.CalibrationUnlocked)
                {
                    // The calibration window is open: stand down so the camera can be
                    // pushed PAST the baked limits. A tool that could only reach the
                    // limits already in force could not help choose better ones.
                    return;
                }
                float bandHeight = maxZ - minZ;
                ABCameraBounds.Limits lim = ABCameraBounds.For(ABBandView.CurrentLevel(map));
                ABSettings set = ABMod.Settings;
                bool moved = false;

                // Derived default: never zoom out further than the band can fill.
                if (set == null || set.clampZoomToLevel)
                {
                    float maxSize = lim.maxZoom > 0f ? lim.maxZoom : bandHeight * 0.5f;
                    // ⚠ THE TARGET FIRST, AND THIS IS THE WHOLE FLICKER FIX. Clamping only
                    // the current size leaves `desiredSize` parked wherever the player (or a
                    // camera mod's widened sizeRange) put it, and Update closes that gap
                    // again every single frame BEFORE this postfix runs. See
                    // ABCameraBounds.DesiredSize.
                    if (ABCameraBounds.DesiredSize != null
                        && ABCameraBounds.DesiredSize(__instance) > maxSize)
                    {
                        ABCameraBounds.DesiredSize(__instance) = maxSize;
                    }
                    if (ABCameraBounds.RootSize(__instance) > maxSize)
                    {
                        ABCameraBounds.RootSize(__instance) = maxSize;
                        moved = true;
                    }
                }

                float half = ABCameraBounds.RootSize(__instance);
                Vector3 p = ABCameraBounds.RootPos(__instance);
                float margin = Mathf.Max(0f, lim.panMargin);
                // ⚠ THE MARGIN IS CAPPED SO THE BAND CAN NEVER LEAVE THE SCREEN ENTIRELY.
                //
                // panMargin was calibrated at far zoom (63.5 cells against a viewport
                // half-height of ~63), where it means "the level may sit half a screen away
                // from centre". At CLOSE zoom the same absolute number is catastrophic: a
                // follow camera chasing a pawn past the seam parks the view centre dozens of
                // cells beyond the band edge with a viewport only ~10 cells tall, the band
                // is entirely off-screen, and the player sees nothing but curtain (window-7
                // field report: black screen with one selection bracket). Bounding the
                // centre to half a viewport past the edge guarantees at least a quarter of
                // the screen always shows the level, while leaving the calibrated far-zoom
                // freedom untouched - at zoom 63 the calibrated bound is the tighter one.
                float lo = Mathf.Max(minZ + half - margin, minZ - half * 0.5f);
                float hi = Mathf.Min(maxZ - half + margin, maxZ + half * 0.5f);
                float clamped = lo > hi ? (minZ + maxZ) * 0.5f : Mathf.Clamp(p.z, lo, hi);
                if (!Mathf.Approximately(clamped, p.z))
                {
                    p.z = clamped;
                    ABCameraBounds.RootPos(__instance) = p;
                    moved = true;
                }

                // The renderer reads the GameObject, not these fields. Vanilla already
                // pushed the PRE-clamp values onto it at the end of Update, so without this
                // every clamp shows up a frame late and loses to any mod that writes the
                // camera transform itself.
                if (moved)
                {
                    ABCameraBounds.ApplyToGameObject(__instance);
                }
            }
            catch (Exception e)
            {
                // ⚠ THIS IS A PER-FRAME POSTFIX. A bare Log.Error here wrote one line every
                // frame for as long as the fault lasted: the dev log filled, Player.log grew
                // without bound, and the resulting I/O was itself enough to make the game
                // unplayable - so the logging turned a cosmetic camera bug into a hang.
                // Every other error path in this mod is ErrorOnce or guard-switched; this one
                // was the exception. Tripping the switch also stops the throw recurring at
                // all, and the settings panel offers a re-arm.
                ABGuard.Disable(ABGuard.Camera, e, "V2 camera band clamp");
            }
        }
    }
}

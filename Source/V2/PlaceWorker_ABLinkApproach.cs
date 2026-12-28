using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// Refuses to place a vertical link that pawns could not actually walk into.
    ///
    /// THE BUG THIS CLOSES. Pawns stalled near stairwells for seconds at a time, retrying
    /// endlessly. The cause is placement geometry, not the link: a stairwell flush against
    /// walls can be left with only DIAGONAL approaches, and
    /// <c>PathUtility.BlocksDiagonalMovement</c> trips on unwalkable cells and does NOT
    /// special-case doors. The pawn paths to the anchor, cannot take the final step,
    /// <c>Pawn_PathFollower.ResetToCurrentPosition()</c> fires (its signature is
    /// <c>nextCell == pawn.Position</c>, which is exactly what the stuck watchdog reported),
    /// the path is requested again, and it loops until something else moves.
    ///
    /// The links themselves are NOT the blocker and were ruled out by reading the code:
    /// <c>Building_ABStairs2</c> overrides <c>FreePassage => true</c> and
    /// <c>PawnCanOpen => true</c>, and <c>Building_Door.BlocksPawn</c> is
    /// <c>openInt ? false : !PawnCanOpen(p)</c> - so it returns false unconditionally and a
    /// pawn can never be blocked BY a link. Only the cells around it can do that.
    ///
    /// So this is a placement-time guard rather than a pather fix: catch the bad geometry
    /// when the player draws it, at the one moment they can trivially move it one cell.
    ///
    /// WHAT COUNTS AS AN APPROACH. Any cardinal neighbour of any footprint cell that a pawn
    /// could stand in. Deliberately generous in two directions:
    ///  - Cells under a MINE designation count. Placing a ladder inside a mountain you are
    ///    about to hollow out is normal play, and rejecting it would be infuriating.
    ///  - Unexplored cells count. Fog hides what is there, so the refusal must not depend on it;
    ///    they are also left out of the white outline for the same reason.
    ///  - Only ONE approach is required. Two is better and the footprints are sized for it
    ///    (1x1 = 4, 2x2 = 8, 3x3 = 12 cardinal approaches), but demanding more would reject
    ///    legitimate corridor and doorway placements.
    ///
    /// Pending blueprints and frames of impassable things are treated as blocking, copying
    /// PlaceWorker_Cooler: sealing a stairwell in with planned walls is precisely the
    /// mistake that produced the bug, and it should be caught while it is still a plan.
    ///
    /// THE FAR LANDING IS VALIDATED FOR BLOCKERS, NOT FOR APPROACHES (issues #28, #31). The
    /// far footprint must not hold a player building or frame, a protected structure, another
    /// paired link or a steam geyser (see <see cref="ABLinkLanding"/>); those cells are tinted
    /// red on the ghost. Only cells the player can see are checked: an unexplored landing is
    /// only hinted at.
    /// Approaches on the far side stay unvalidated on purpose: the counterpart lands in a band
    /// that is usually still solid rock - opening it is the entire point of building the link -
    /// so requiring clear approaches over there would reject the normal case.
    /// </summary>
    public class PlaceWorker_ABLinkApproach : PlaceWorker
    {
        public override AcceptanceReport AllowsPlacing(BuildableDef def, IntVec3 center, Rot4 rot, Map map, Thing thingToIgnore = null, Thing thing = null)
        {
            if (map == null || def == null)
            {
                return true;
            }

            ABBandMap aBBandMap = ABBands.CompOf(map);
            if (aBBandMap == null || !aBBandMap.Banded)
            {
                return new AcceptanceReport("AB_NotBandedHere".Translate());
            }

            CellRect footprint = GenAdj.OccupiedRect(center, rot, def.Size);
            // Native routing crosses mouth to mouth, so a mouth off the map or in the gutter between levels could never be
            // crossed. (A footprint on a level always holds its mouth, so this is a guard, not a common refusal.)
            if (def is ThingDef mouthDef && ABLinkApproach.TryGetFor(mouthDef, footprint, rot, out ABApproach approach)
                && (!approach.mouth.InBounds(map) || aBBandMap.InGutter(approach.mouth)
                    || !ABBands.SameBand(map, approach.mouth, center)))
            {
                return new AcceptanceReport("AB_LinkMouthOffLevel".Translate());
            }
            LandingReport landing = def is ThingDef linkDef && ABLinkLanding.IsLinkDef(linkDef)
                ? ABLinkLanding.CheckForUI(map, linkDef, center, rot, thingToIgnore)
                : null;
            // The shared preflight (ABLinkLanding.Check), explored cells only - the same rules the
            // construction gate, frame completion and the far-end spawn enforce. Refusals about the link
            // itself (no level, the landing leaving its level) come before the approach check,
            // refusals about what stands on a landing after it, as before.
            if (landing != null && landing.AboutTheLink)
            {
                return new AcceptanceReport(landing.Message(map));
            }

            if (!AnyApproach(footprint, map, thingToIgnore))
            {
                return new AcceptanceReport("AB_LinkNeedsApproach".Translate());
            }

            if (landing != null && !landing.Ok)
            {
                return new AcceptanceReport(landing.Message(map));
            }

            return true;
        }

        /// <summary>Next to the cursor: why the landing is blocked (red), or that it leads into
        /// unexplored ground.</summary>
        public override void DrawPlaceMouseAttachments(float curX, ref float curY, BuildableDef def, IntVec3 center,
            Rot4 rot)
        {
            Map map = Find.CurrentMap;
            if (map == null || !(def is ThingDef linkDef) || !ABLinkLanding.IsLinkDef(def) || !center.InBounds(map))
            {
                return;
            }
            LandingReport landing = ABLinkLanding.CheckForUI(map, linkDef, center, rot, null);
            string text;
            Color colour;
            if (!landing.Ok)
            {
                text = landing.Message(map);
                colour = ColorLibrary.RedReadable;
            }
            else if (landing.AnyFogged)
            {
                text = "AB_LandingUnexplored".Translate();
                colour = Color.white;
            }
            else
            {
                return;
            }
            Text.Font = GameFont.Small;
            float width = Mathf.Min(400f, Text.CalcSize(text).x + 1f);
            Rect rect = new Rect(curX, curY, width, Text.CalcHeight(text, width));
            // Red text is hard to read on a pale floor, and vanilla's TexUI.GrayTextBG fades out at the ends.
            Widgets.DrawBoxSolid(rect.ExpandedBy(4f, 1f), new Color(0f, 0f, 0f, 0.75f));
            GUI.color = colour;
            Widgets.Label(rect, text);
            GUI.color = Color.white;
            curY += rect.height;
        }

        /// <summary>Outlines the cells a pawn will be able to walk in from, so a bad spot is
        /// visible before the click rather than only after the rejection message.</summary>
        public override void DrawGhost(ThingDef def, IntVec3 center, Rot4 rot, Color ghostCol,
            Thing thing = null)
        {
            Map map = Find.CurrentMap;
            if (map == null || def == null)
            {
                return;
            }
            CellRect footprint = GenAdj.OccupiedRect(center, rot, def.Size);
            // Reused across frames: DrawGhost runs every frame for as long as the placement
            // cursor is up, and DrawFieldEdges only reads the list. One allocation per frame
            // of an at-most-perimeter-sized list is small but it is pure garbage, and this
            // is the one draw path in the mod that a player holds open for minutes.
            OutlineCells(footprint, map, thing, ghostOpen);
            if (ghostOpen.Count > 0)
            {
                GenDraw.DrawFieldEdges(ghostOpen, Color.white);
            }

            // Red where the far landing is blocked. The landing has the same x/z as the ghost,
            // so the red cells are exactly the ones to move off; no view of the other floor needed.
            ABBandMap bands = ABBands.CompOf(map);
            if (bands == null || !bands.Banded || !ABLinkLanding.IsLinkDef(def) || !center.InBounds(map))
            {
                return;
            }
            LandingReport landing = ABLinkLanding.CheckForUI(map, def, center, rot, thing);
            ghostBlocked.Clear();
            ghostBlockedSet.Clear();
            int here = bands.BandOf(center);
            for (int i = 0; i < landing.BlockedCells.Count; i++)
            {
                // Projected onto this floor; an elevator's landings on several floors share cells.
                IntVec3 projected = bands.Translate(landing.BlockedCells[i], here);
                if (ghostBlockedSet.Add(projected))
                {
                    ghostBlocked.Add(projected);
                }
            }
            if (ghostBlocked.Count == 0)
            {
                return;
            }
            Material fill = SolidColorMaterials.SimpleSolidColorMaterial(new Color(1f, 0.1f, 0.1f, 0.45f));
            for (int i = 0; i < ghostBlocked.Count; i++)
            {
                Vector3 pos = ghostBlocked[i].ToVector3ShiftedWithAltitude(AltitudeLayer.MetaOverlays);
                Graphics.DrawMesh(MeshPool.plane10, pos, Quaternion.identity, fill, 0);
            }
            GenDraw.DrawFieldEdges(ghostBlocked, Color.red);
        }

        private static readonly List<IntVec3> ghostBlocked = new List<IntVec3>();

        private static readonly HashSet<IntVec3> ghostBlockedSet = new HashSet<IntVec3>();

        /// <summary>Scratch for <see cref="DrawGhost"/>. Main thread only - PlaceWorkers are
        /// drawn from the UI pass and never off it.</summary>
        private static readonly List<IntVec3> ghostOpen = new List<IntVec3>();

        private static bool AnyApproach(CellRect footprint, Map map, Thing thingToIgnore)
        {
            foreach (IntVec3 c in ApproachCells(footprint))
            {
                if (IsUsableApproach(c, map, thingToIgnore))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>Every cardinal neighbour of the footprint, excluding the footprint
        /// itself. Diagonals are excluded ON PURPOSE - a diagonal-only approach is the exact
        /// geometry that causes the stall, so counting it would defeat the check.</summary>
        private static IEnumerable<IntVec3> ApproachCells(CellRect footprint)
        {
            foreach (IntVec3 c in footprint)
            {
                for (int i = 0; i < 4; i++)
                {
                    IntVec3 n = c + GenAdj.CardinalDirections[i];
                    if (!footprint.Contains(n))
                    {
                        yield return n;
                    }
                }
            }
        }

        /// <summary>The approach cells the ghost outlines in white: explored ones a pawn could step in
        /// from. Fogged cells are never outlined, so the overlay says nothing about what fog hides.</summary>
        public static void OutlineCells(CellRect footprint, Map map, Thing thingToIgnore, List<IntVec3> into)
        {
            into.Clear();
            foreach (IntVec3 c in ApproachCells(footprint))
            {
                if (c.InBounds(map) && !c.Fogged(map) && IsUsableApproach(c, map, thingToIgnore))
                {
                    into.Add(c);
                }
            }
        }

        private static bool IsUsableApproach(IntVec3 c, Map map, Thing thingToIgnore)
        {
            if (!c.InBounds(map))
            {
                return false;
            }
            // An unexplored neighbour might be open: give the benefit of the doubt rather than
            // refuse (or accept) on what the player cannot see. Vanilla's Impassable ignores fog.
            if (c.Fogged(map))
            {
                return true;
            }
            // Rock the player has already marked for mining is about to become floor.
            if (map.designationManager.DesignationAt(c, DesignationDefOf.Mine) != null)
            {
                return true;
            }
            if (c.Impassable(map))
            {
                return false;
            }
            // Planned walls block just as surely as built ones - and catching it now is the
            // whole point, because once they are built the stairwell is already jammed.
            if (PlannedImpassable(c.GetFirstThing<Blueprint>(map), thingToIgnore)
                || PlannedImpassable(c.GetFirstThing<Frame>(map), thingToIgnore))
            {
                return false;
            }
            return true;
        }

        private static bool PlannedImpassable(Thing t, Thing thingToIgnore)
        {
            if (t == null || t == thingToIgnore)
            {
                return false;
            }
            ThingDef built = (t.def?.entityDefToBuild) as ThingDef;
            return built != null && built.passability == Traversability.Impassable;
        }
    }
}

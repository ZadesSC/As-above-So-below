using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// WHERE A VERTICAL LINK IS ENTERED AND LEFT: one tagged cell per def, per rotation.
    ///
    /// Native paths cross between the two footprint mouths. The outside tile is
    /// the ordinary walking destination for an explicit travel order to the link.
    ///
    /// ⚠⚠ THE OPEN SIDE IS A PROPERTY OF THE ART, NOT OF THE ROTATION, AND THE ART IS KNOWN
    /// TO BE INCONSISTENT (§77c: the grand staircase's east and west sprites are the north
    /// composition unrotated; AB_LadderUp_east is a sliver drawn off its own cell). Deriving
    /// the edge from Rotation.Opposite is right for honest art and wrong for exactly those
    /// sprites, and no amount of C# can tell which is which - only looking at the PNG can.
    /// Hence the table: 6 defs x 4 rotations, tagged by hand in Tools/LinkApproachTagger.html
    /// and pasted into each def's ABBandStairsExt as `approachCells`.
    ///
    /// ⚠ AN UNTAGGED DEF IS NOT A BROKEN DEF. Every lookup falls back to the derived default,
    /// which reproduces the pre-existing edge math EXACTLY (opposite edge, CenterCell along
    /// it). Shipping the table half-filled changes nothing for the rows that are missing.
    ///
    /// COORDINATES: the tag is (dx,dz) from the footprint's SOUTH-WEST corner, so it survives
    /// the even-size Position quirk (GenAdj.AdjustForRotation means Position is NOT the
    /// geometric centre of a 2x2 - deriving anything from it lands a cell off on half the
    /// rotations). It always names a cell exactly one step OUTSIDE one edge; a diagonal or
    /// interior tag is rejected and the derived default is used instead.
    /// </summary>
    public struct ABApproach
    {
        /// <summary>The footprint cell at the opening - what a pawn stands on to start a
        /// descent (§78c: ON the art, so the climb clip starts on the treads).</summary>
        public IntVec3 mouth;

        /// <summary>The adjacent walking cell outside the opening.</summary>
        public IntVec3 outside;

        /// <summary>Unit step, mouth -> outside. Also the direction the opening faces.</summary>
        public IntVec3 outward;

        /// <summary>True when this came from the def table rather than the rotation math.
        /// Diagnostics only; nothing branches on it.</summary>
        public bool tagged;
    }

    public static class ABLinkApproach
    {
        /// <summary>Links whose art has an open side worth pointing at: everything except
        /// the elevator.</summary>
        public static bool Directional(Thing link)
        {
            if (link?.def == null || !link.def.rotatable)
            {
                return false;
            }
            return !(link is Building_ABStairs2 s) || !s.LinksAllLevels;
        }

        public static bool TryGet(Thing link, out ABApproach a)
        {
            a = default;
            if (link == null || !link.Spawned || !Directional(link))
            {
                return false;
            }
            return TryGetFor(link.def, link.OccupiedRect(), link.Rotation, out a);
        }

        /// <summary>Directional for a def: rotatable art with an open side (every link but the elevator).</summary>
        public static bool Directional(ThingDef def) =>
            def != null && def.rotatable && !(def.GetModExtension<ABBandStairsExt>()?.linksAllLevels ?? false);

        /// <summary>The approach of a link of <paramref name="def"/> occupying <paramref name="r"/> at
        /// <paramref name="rot"/> - the same answer TryGet gives once it is built, so placement can ask first.</summary>
        public static bool TryGetFor(ThingDef def, CellRect r, Rot4 rot, out ABApproach a)
        {
            a = default;
            if (!Directional(def) || r.Width <= 0 || r.Height <= 0)
            {
                return false;
            }
            List<IntVec2> tags = def.GetModExtension<ABBandStairsExt>()?.approachCells;
            if (tags != null && tags.Count == 4 && FromTag(r, tags[rot.AsInt & 3], ref a))
            {
                a.tagged = true;
                return true;
            }
            Derive(r, rot, ref a);
            return true;
        }

        /// <summary>
        /// The tagged cell, validated. A tag that is not exactly one step outside exactly one
        /// edge (an interior cell, a diagonal corner, a typo two cells out) is REFUSED rather
        /// than clamped - a silently corrected tag would look like the tagger lied.
        /// </summary>
        private static bool FromTag(CellRect r, IntVec2 tag, ref ABApproach a)
        {
            int dx = tag.x, dz = tag.z;
            bool inX = dx >= 0 && dx < r.Width;
            bool inZ = dz >= 0 && dz < r.Height;
            IntVec3 outward;
            if (inZ && dx == -1) outward = new IntVec3(-1, 0, 0);
            else if (inZ && dx == r.Width) outward = new IntVec3(1, 0, 0);
            else if (inX && dz == -1) outward = new IntVec3(0, 0, -1);
            else if (inX && dz == r.Height) outward = new IntVec3(0, 0, 1);
            else return false;

            a.outside = new IntVec3(r.minX + dx, 0, r.minZ + dz);
            a.outward = outward;
            a.mouth = a.outside - outward;
            return true;
        }

        /// <summary>
        /// The pre-table behaviour, verbatim: the art leads the way it faces and is entered
        /// from the OPPOSITE edge (measured - every *_south sprite has its notch on its NORTH
        /// edge), centred on the run via CellRect.CenterCell.
        /// </summary>
        private static void Derive(CellRect r, Rot4 rot, ref ABApproach a)
        {
            IntVec3 f = rot.Opposite.FacingCell;
            IntVec3 mouth;
            if (f.z > 0)      mouth = new IntVec3(r.CenterCell.x, 0, r.maxZ);
            else if (f.z < 0) mouth = new IntVec3(r.CenterCell.x, 0, r.minZ);
            else if (f.x > 0) mouth = new IntVec3(r.maxX, 0, r.CenterCell.z);
            else              mouth = new IntVec3(r.minX, 0, r.CenterCell.z);
            a.mouth = mouth;
            a.outward = f;
            a.outside = mouth + f;
            a.tagged = false;
        }

        /// <summary>
        /// An explicit travel order aims at the tile outside the opening so the
        /// pawn walks off the footprint. Returns Invalid if that tile is unusable.
        ///
        /// Occupancy can change before the pawn arrives. The pather handles traffic
        /// when the order runs.
        ///
        /// ⚠ SAME-BAND IS NOT REDUNDANT. A link built flush against a band edge has a
        /// neighbour cell that is a different LEVEL sharing an x/z edge; aiming a journey at
        /// it would route the pawn to the wrong band entirely.
        /// </summary>
        public static IntVec3 DisembarkCell(Thing link)
        {
            if (link == null || !link.Spawned)
            {
                return IntVec3.Invalid;
            }
            Map map = link.Map;
            if (map == null || !TryGet(link, out ABApproach a))
            {
                return IntVec3.Invalid; // elevator, or nothing rotatable to point at
            }
            IntVec3 c = a.outside;
            // Avoid ending the travel order in another doorway.
            if (!c.InBounds(map) || !c.Standable(map)
                || !ABBands.SameBand(map, c, link.Position))
            {
                return IntVec3.Invalid;
            }
            return c;
        }

        /// <summary>
        /// The world point the transit clips are anchored on: the MIDDLE OF THE OPEN EDGE,
        /// not the middle of the building.
        ///
        /// ⚠ LATERALLY CENTRED ON PURPOSE, even though the tagged cell is not. On a 2x2 the
        /// opening spans both edge cells, so anchoring the clip on whichever one was tagged
        /// would draw the pawn emerging half a cell off the sprite's centreline. The tag
        /// answers "which cell does the body occupy"; this answers "where is the hole drawn".
        /// Identical to TrueCenter for a 1x1 ladder, which is what it used to be for
        /// everything.
        /// </summary>
        public static Vector3 MouthPoint(Thing link)
        {
            if (link == null)
            {
                return Vector3.zero;
            }
            Vector3 c = link.TrueCenter();
            if (!TryGet(link, out ABApproach a))
            {
                return c;
            }
            CellRect r = link.OccupiedRect();
            float half = (a.outward.x != 0 ? r.Width : r.Height) * 0.5f - 0.5f;
            return c + new Vector3(a.outward.x * half, 0f, a.outward.z * half);
        }
    }
}

using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    internal struct ABBeamRay
    {
        internal readonly struct Segment
        {
            public readonly Vector2 Start;
            public readonly Vector2 End;
            public readonly int Band;

            public Segment(Vector2 start, Vector2 end, int band)
            {
                Start = start;
                End = end;
                Band = band;
            }
        }

        public Segment terminal;
        public Segment? viewed;
        public IntVec3 hitCell;
        public bool reachedAim;

        // Instant beams need the last segment even when a ray stops before the aimed band.
        // A continuous beam also asks for the segment on the currently viewed floor.
        public static ABBeamRay Trace(Map map, ABBandMap bands, IntVec3 source, Vector2 muzzle,
            Vector2 aim, int targetBand, int viewBand = -1, bool checkWalls = true, Thing markFor = null)
        {
            ABBeamRay result = default;
            int sourceBand = bands.BandOf(source);
            int step = targetBand.CompareTo(sourceBand);
            int upperBand = Mathf.Max(sourceBand, targetBand);
            int lowerBand = Mathf.Min(sourceBand, targetBand);
            Vector2 upper = step > 0 ? aim : muzzle;
            Vector2 lower = step > 0 ? muzzle : aim;
            int levels = upperBand - lowerBand;
            lower.y += levels * bands.Slot;
            Vector2 start = muzzle;
            IntVec3 startCell = ABShaft.FloorCellAt(muzzle);
            for (int band = sourceBand; ; band += step)
            {
                bool last = band == targetBand;
                int floorBand = step > 0 ? band + 1 : band;
                Vector2 end = last ? aim : ABShaft.AlongRay(upper, lower,
                    (2d * (upperBand - floorBand) + 1d) / (2d * levels));
                if (!last)
                    end.y -= (upperBand - band) * bands.Slot;
                IntVec3 cell = ABShaft.FloorCellAt(end);
                bool inBand = InBand(map, bands, cell, band);
                if (!inBand)
                {
                    CellRect bounds = bands.RectOfBand(band);
                    Vector2 edge = new Vector2(Mathf.Clamp(end.x, bounds.minX, bounds.maxX + 1),
                        Mathf.Clamp(end.y, bounds.minZ, bounds.maxZ + 1));
                    double x = edge.x == end.x ? 1d : (edge.x - start.x) / ((double)end.x - start.x);
                    double z = edge.y == end.y ? 1d : (edge.y - start.y) / ((double)end.y - start.y);
                    end = ABShaft.AlongRay(start, end, System.Math.Min(x, z));
                    cell = new IntVec3(Mathf.Clamp(Mathf.FloorToInt(end.x), bounds.minX, bounds.maxX), 0,
                        Mathf.Clamp(Mathf.FloorToInt(end.y), bounds.minZ, bounds.maxZ));
                }
                IntVec3 obstruction = IntVec3.Invalid;
                bool hitWall = checkWalls && TryWall(map, bands, band, startCell, cell, out obstruction,
                    skipFirstCell: band == sourceBand);
                if (hitWall && inBand && last && obstruction == cell)
                    hitWall = false; // An aimed wall is a valid terminal target.
                if (hitWall)
                {
                    cell = obstruction;
                    end = cell == startCell ? start : ABShaft.Center(cell);
                }
                result.terminal = new Segment(start, end, band);
                if (band == viewBand)
                    result.viewed = result.terminal;
                result.hitCell = cell;
                if (hitWall || !inBand)
                    return result;
                if (last)
                {
                    result.reachedAim = true;
                    return result;
                }
                IntVec3 floor = bands.Translate(cell, floorBand);
                if (!ABShaft.FloorOpen(map, bands, floor, floorBand))
                    return result;
                if (markFor != null)
                    ABCombatRelay.MarkCrossing(map, floor, floorBand, floorBand - 1, markFor);
                start = new Vector2(end.x, end.y + step * bands.Slot);
                startCell = bands.Translate(cell, band + step);
            }
        }

        internal static bool InBand(Map map, ABBandMap bands, IntVec3 cell, int band)
        {
            return cell.InBounds(map) && !bands.InGutter(cell) && bands.BandOf(cell) == band;
        }

        internal static bool TryWall(Map map, ABBandMap bands, int band, IntVec3 start, IntVec3 end,
            out IntVec3 hit, bool skipFirstCell = true)
        {
            foreach (IntVec3 cell in GenSight.PointsOnLineOfSight(start, end))
            {
                if (skipFirstCell && cell == start)
                    continue;
                if (!InBand(map, bands, cell, band))
                    break;
                if (!cell.CanBeSeenOverFast(map))
                {
                    hit = cell;
                    return true;
                }
            }
            hit = IntVec3.Invalid;
            return false;
        }

        internal static Vector3 ToWorld(Vector2 point) => new Vector3(point.x, 0f, point.y);
    }
}

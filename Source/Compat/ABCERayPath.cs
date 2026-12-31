using System;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// One CE laser ray across floors. CE's RayCast keeps sampling one unit at a time from the
    /// real muzzle; each sample, and the ray used for its collision test, is moved into the
    /// floor the ray occupies at that distance. Floors are crossed where the ray meets a floor
    /// plane over open air. A closed floor and the edge of a band are checked where the ray meets
    /// the plane, and walls in the cells passed between the samples either side of it, because
    /// one-unit samples can step over them.
    /// </summary>
    internal sealed class ABCERayPath
    {
        internal const int NoStop = 0, FloorStop = 1, EdgeStop = 2;
        internal static readonly Vector3 OffMap = new Vector3(-10000f, 1f, -10000f);

        internal Thing beam;
        private Map map;
        private ABBandMap bands;
        private Vector3 origin;
        private Vector3 direction;
        private float range;

        // Spans in firing order: start distance, band, and floors moved from the shooter's.
        private int count;
        private float[] start = new float[4];
        private int[] band = new int[4];
        private int[] level = new int[4];

        internal int stopKind;
        private float stopAt;
        private int stopSpan;
        internal Vector3 stopEnd;
        internal IntVec3 stopCell;
        internal bool stopped;

        // Walls in an opening cell, hit at the first sample past the crossing.
        private int obstacles;
        private float[] obstacleAt = new float[4];
        private Thing[] obstacle = new Thing[4];
        private int[] obstacleSpan = new int[4];
        private Vector3[] obstaclePoint = new Vector3[4];
        private int nextObstacle;
        private bool forcing;
        private Thing forced;
        internal Thing current;

        internal int lastSpan;
        internal Vector3 muzzle;
        internal int muzzleSpan;
        private bool drawn;

        internal int Spans => count;

        internal bool Build(Thing beam, Map map, ABBandMap bands, int fromBand, VerbProperties props,
            Vector2 origin2, float shotAngle, float shotRotation, float shotHeight)
        {
            this.beam = beam;
            this.map = map;
            this.bands = bands;
            range = props.range;
            // Same bearing and ray as CE's RayCast.
            float rotation = Mathf.Deg2Rad * shotRotation + 1.570795f;
            direction = new Vector3(Mathf.Cos(rotation) * Mathf.Cos(shotAngle), Mathf.Sin(shotAngle),
                Mathf.Sin(rotation) * Mathf.Cos(shotAngle));
            origin = new Vector3(origin2.x, shotHeight, origin2.y);
            Ray ray = new Ray(origin, direction);
            direction = ray.direction;
            count = 0;
            obstacles = 0;
            nextObstacle = 0;
            stopKind = NoStop;
            stopped = false;
            forcing = false;
            forced = null;
            current = null;
            lastSpan = 0;
            muzzleSpan = 0;
            drawn = false;
            Add(0f, fromBand, 0);

            double rise = direction.y;
            int at = fromBand;
            int floors = 0;
            while (Math.Abs(rise) > 1e-6)
            {
                int step = rise > 0d ? 1 : -1;
                if (!bands.BandExists(at + step))
                    break;
                double plane = (step > 0 ? floors + 1 : floors) * ABShaft.StoreyHeight;
                double distance = (plane - shotHeight) / rise;
                if (distance < 0d || distance >= range)
                    break;
                float crossing = (float)distance;
                Vector3 meet = ray.GetPoint(crossing) + Offset(floors);
                IntVec3 cell = ABShaft.FloorCellAt(new Vector2(meet.x, meet.z));
                if (!ABBeamRay.InBand(map, bands, cell, at))
                {
                    Stop(EdgeStop, crossing, new Vector3(meet.x, step > 0 ? ABShaft.StoreyHeight : 0f, meet.z), cell);
                    break;
                }
                int floorBand = step > 0 ? at + 1 : at;
                if (!ABShaft.FloorOpen(map, bands, bands.Translate(cell, floorBand), floorBand))
                {
                    Stop(FloorStop, crossing, new Vector3(meet.x, step > 0 ? ABShaft.StoreyHeight : 0f, meet.z), cell);
                    break;
                }
                // CE samples one unit apart, so the cells next to the opening between the last
                // sample before the plane and the first one after can be stepped over.
                int next = Mathf.CeilToInt(crossing);
                if (next >= 2 && next <= range && !WalkOpening(ray, Mathf.Max(next - 1, 0), crossing, count - 1, floors, at))
                    WalkOpening(ray, crossing, next, count, floors + step, at + step);
                floors += step;
                at += step;
                Add(crossing, at, floors);
            }
            return count > 1 || stopKind != NoStop;
        }

        private void Add(float distance, int b, int floors)
        {
            if (count == start.Length)
            {
                Array.Resize(ref start, count * 2);
                Array.Resize(ref band, count * 2);
                Array.Resize(ref level, count * 2);
            }
            start[count] = distance;
            band[count] = b;
            level[count] = floors;
            count++;
        }

        private void Stop(int kind, float distance, Vector3 end, IntVec3 cell)
        {
            stopKind = kind;
            stopAt = distance;
            stopSpan = count - 1;
            stopEnd = end;
            stopCell = cell;
        }

        /// <summary>Walks the cells the ray passes between two distances on one floor and
        /// records the first one holding a wall (anything that cannot be seen over).</summary>
        private bool WalkOpening(Ray ray, float from, float to, int span, int floors, int floorBand)
        {
            if (to <= from)
                return false;
            Vector3 offset = Offset(floors);
            Vector3 a = ray.GetPoint(from) + offset, b = ray.GetPoint(to) + offset;
            float dx = b.x - a.x, dz = b.z - a.z;
            int x = Mathf.FloorToInt(a.x), z = Mathf.FloorToInt(a.z);
            int endX = Mathf.FloorToInt(b.x), endZ = Mathf.FloorToInt(b.z);
            int stepX = dx > 0f ? 1 : -1, stepZ = dz > 0f ? 1 : -1;
            float nextX = Mathf.Abs(dx) < 1e-7f ? float.PositiveInfinity : ((stepX > 0 ? x + 1 : x) - a.x) / dx;
            float nextZ = Mathf.Abs(dz) < 1e-7f ? float.PositiveInfinity : ((stepZ > 0 ? z + 1 : z) - a.z) / dz;
            float deltaX = Mathf.Abs(dx) < 1e-7f ? float.PositiveInfinity : stepX / dx;
            float deltaZ = Mathf.Abs(dz) < 1e-7f ? float.PositiveInfinity : stepZ / dz;
            float t = 0f;
            for (int guard = 0; guard < 8; guard++)
            {
                IntVec3 cell = new IntVec3(x, 0, z);
                if (ABBeamRay.InBand(map, bands, cell, floorBand) && !cell.CanBeSeenOverFast(map))
                {
                    Building wall = cell.GetEdifice(map);
                    if (wall != null)
                    {
                        AddObstacle(from + (to - from) * t, wall, span, a + (b - a) * t, cell);
                        return true;
                    }
                }
                if (x == endX && z == endZ)
                    return false;
                if (nextX < nextZ)
                {
                    t = nextX;
                    nextX += deltaX;
                    x += stepX;
                }
                else
                {
                    t = nextZ;
                    nextZ += deltaZ;
                    z += stepZ;
                }
                if (t > 1f)
                    return false;
            }
            return false;
        }

        private void AddObstacle(float distance, Thing wall, int span, Vector3 point, IntVec3 cell)
        {
            if (obstacles == obstacle.Length)
            {
                Array.Resize(ref obstacleAt, obstacles * 2);
                Array.Resize(ref obstacle, obstacles * 2);
                Array.Resize(ref obstacleSpan, obstacles * 2);
                Array.Resize(ref obstaclePoint, obstacles * 2);
            }
            // A point inside the wall's cell, so CE's sample reads that cell.
            point.x = Mathf.Clamp(point.x, cell.x + 0.001f, cell.x + 0.999f);
            point.z = Mathf.Clamp(point.z, cell.z + 0.001f, cell.z + 0.999f);
            point.y = Mathf.Clamp(point.y, 0f, ABShaft.StoreyHeight);
            obstacleAt[obstacles] = distance;
            obstacle[obstacles] = wall;
            obstacleSpan[obstacles] = span;
            obstaclePoint[obstacles] = point;
            obstacles++;
        }

        private Vector3 Offset(int floors) => new Vector3(0f, -floors * ABShaft.StoreyHeight, floors * bands.Slot);

        internal Vector3 OffsetOf(int span) => Offset(level[span]);

        internal int SpanAt(float distance)
        {
            int span = 0;
            while (span + 1 < count && distance >= start[span + 1])
                span++;
            return span;
        }

        private float SpanEnd(int span)
        {
            if (span + 1 < count)
                return start[span + 1];
            return stopKind != NoStop ? stopAt : float.PositiveInfinity;
        }

        /// <summary>CE's sample at <paramref name="distance"/>, moved into its floor.</summary>
        internal Vector3 Sample(Vector3 point, float distance)
        {
            forcing = false;
            if (nextObstacle < obstacles && distance >= obstacleAt[nextObstacle])
            {
                int k = nextObstacle++;
                forcing = true;
                forced = obstacle[k];
                lastSpan = obstacleSpan[k];
                return obstaclePoint[k];
            }
            if (stopKind != NoStop && distance >= stopAt)
            {
                stopped = true;
                lastSpan = stopSpan;
                // A negative height ends CE's loop as a landing; an off-map point ends it at
                // the previous sample, as at the map edge.
                return stopKind == FloorStop ? new Vector3(stopEnd.x, -1f, stopEnd.z) : OffMap;
            }
            int span = SpanAt(distance);
            lastSpan = span;
            Vector3 local = point + Offset(level[span]);
            if (span > 0 && level[span] > level[span - 1] && local.y < 0f)
                local.y = 0f;
            if (!ABBeamRay.InBand(map, bands, local.ToIntVec3(), band[span]))
                return OffMap;
            return local;
        }

        /// <summary>CE's ray-box test for a thing in the sampled cell, limited to the part of
        /// the ray inside that cell's floor.</summary>
        internal bool Intersect(Bounds bounds, ref float distance)
        {
            if (forcing)
            {
                distance = obstacleAt[nextObstacle - 1];
                return current == forced;
            }
            float near = start[lastSpan];
            float far = SpanEnd(lastSpan);
            Vector3 from = origin + Offset(level[lastSpan]);
            Vector3 min = bounds.min, max = bounds.max;
            for (int axis = 0; axis < 3; axis++)
            {
                float o = from[axis], d = direction[axis];
                if (Mathf.Abs(d) < 1e-7f)
                {
                    if (o < min[axis] || o > max[axis])
                        return false;
                    continue;
                }
                float a = (min[axis] - o) / d, b = (max[axis] - o) / d;
                if (a > b)
                {
                    float t = a;
                    a = b;
                    b = t;
                }
                near = Mathf.Max(near, a);
                far = Mathf.Min(far, b);
                if (near > far)
                    return false;
            }
            distance = near;
            return true;
        }

        /// <summary>The end of CE's loop: a stop reached between samples, or the range end
        /// moved into its floor.</summary>
        internal Vector3 LoopEnd(Vector3 end, bool landed)
        {
            if (stopped)
                return stopKind == FloorStop ? stopEnd : end;
            if (landed)
                return end;
            if (stopKind != NoStop)
            {
                stopped = true;
                lastSpan = stopSpan;
                return stopEnd;
            }
            lastSpan = SpanAt(range);
            return InBandEnd(end + Offset(level[lastSpan]), lastSpan);
        }

        /// <summary>A range end past its floor's band edge (between CE's last sample and the
        /// range) moved back along the ray to that edge. No collision test runs there.</summary>
        private Vector3 InBandEnd(Vector3 end, int span)
        {
            if (ABBeamRay.InBand(map, bands, end.ToIntVec3(), band[span]))
                return end;
            CellRect rect = bands.RectOfBand(band[span]);
            Vector3 from = origin + Offset(level[span]);
            float exit = range;
            if (direction.x > 1e-7f)
                exit = Mathf.Min(exit, (rect.maxX + 1 - from.x) / direction.x);
            else if (direction.x < -1e-7f)
                exit = Mathf.Min(exit, (rect.minX - from.x) / direction.x);
            if (direction.z > 1e-7f)
                exit = Mathf.Min(exit, (rect.maxZ + 1 - from.z) / direction.z);
            else if (direction.z < -1e-7f)
                exit = Mathf.Min(exit, (rect.minZ - from.z) / direction.z);
            Vector3 p = from + direction * Mathf.Max(exit, start[span]);
            p.x = Mathf.Clamp(p.x, rect.minX + 0.001f, rect.maxX + 0.999f);
            p.z = Mathf.Clamp(p.z, rect.minZ + 0.001f, rect.maxZ + 0.999f);
            return p;
        }

        /// <summary>Start of the terminal floor's visual, which CE's SpawnBeam draws: the muzzle
        /// on the muzzle's floor, otherwise where the ray entered the terminal floor. The floors
        /// crossed before it get their own beam graphics here, once per shot, starting at the
        /// muzzle on the muzzle's floor. Floors the barrel reaches past draw nothing.</summary>
        internal Vector3 VisualStart(Vector3 muzzlePoint, Vector3 end)
        {
            float muzzleAt = Vector3.Dot(muzzlePoint - origin, direction);
            muzzle = muzzlePoint;
            muzzleSpan = SpanAt(muzzleAt);
            int span = lastSpan;
            Vector3 from = span == muzzleSpan ? muzzlePoint + Offset(level[span]) : EntryOf(span);
            if (!drawn)
            {
                drawn = true;
                for (int s = muzzleSpan; s < span; s++)
                {
                    Vector3 a = PointAt(s, s == muzzleSpan ? Mathf.Max(muzzleAt, start[s]) : start[s]);
                    Vector3 b = ExitOf(s);
                    if (new Vector2(b.x - a.x, b.z - a.z).sqrMagnitude >= ABCEBeamSegments.MinLength * ABCEBeamSegments.MinLength)
                        ABCEBeamSegments.Draw(beam, map, bands, band[s], a, b);
                }
            }
            return from;
        }

        private Vector3 PointAt(int span, float distance) => origin + direction * distance + Offset(level[span]);

        internal Vector3 EntryOf(int span) => origin + direction * start[span] + Offset(level[span]);

        private Vector3 ExitOf(int span) => origin + direction * SpanEnd(span) + Offset(level[span]);

        internal IntVec3 CellAt(int span, bool exit)
        {
            Vector3 p = exit ? ExitOf(span) : EntryOf(span);
            IntVec3 cell = p.ToIntVec3();
            // An exact plane point can round into the next band's rows; keep it on its floor.
            CellRect rect = bands.RectOfBand(band[span]);
            return new IntVec3(Mathf.Clamp(cell.x, rect.minX, rect.maxX), 0, Mathf.Clamp(cell.z, rect.minZ, rect.maxZ));
        }

        internal int BandOfSpan(int span) => band[span];

        internal Vector3 ImpactMuzzle(Vector3 muzzlePoint) => muzzlePoint + Offset(level[lastSpan]);

        internal void Reset()
        {
            beam = null;
            map = null;
            bands = null;
            current = null;
            forced = null;
            Array.Clear(obstacle, 0, obstacle.Length);
        }
    }
}

using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// The answer to one cross-band shot question, so every consumer reads the same fields
    /// instead of re-deriving them. <see cref="opening"/> is the cell the shot actually
    /// passes through, which is what the renderer and the threat marker need and what the
    /// old bool-returning API threw away.
    /// </summary>
    public struct ABShotSolution
    {
        public bool valid;

        /// <summary>The cell in the UPPER band the shot passes through. Invalid for
        /// <see cref="overhead"/> solutions, which do not use an opening at all.</summary>
        public IntVec3 opening;

        /// <summary>The cell, in the TARGET's band, where the round enters that band: the
        /// mouth of the last floor it crosses on the way down, or <see cref="opening"/>
        /// itself on the way up. This is where a launch puts the projectile. For a shot one
        /// level down it is <see cref="opening"/> translated; across several levels the
        /// straight line crosses each floor at a different cell, so it is not.</summary>
        public IntVec3 entry;

        /// <summary>Distance the rest of the game should believe. Feeds range checks AND
        /// accuracy, so the two can never disagree.</summary>
        public float distance;

        /// <summary>Signed: targetBand - rootBand. Positive means the shooter is firing UP.
        /// Consumers that only care how far apart the two are use <see cref="Levels"/>.</summary>
        public int bandDelta;

        /// <summary>The two bands this solution was computed for.</summary>
        public int rootBand;

        public int targetBand;

        /// <summary>Resolved by the map-coordinate rule rather than by an opening: mortars
        /// and anything else whose projectile flies overhead. See ABShaft's banner.</summary>
        public bool overhead;

        /// <summary>
        /// Across two or more levels, the cell where the line crosses each floor, nearest the
        /// upper participant first: floors[k] is the open cell in band (upper band - k), the
        /// floor of that band. floors[0] is <see cref="opening"/>. Null for one level, where
        /// <see cref="opening"/> is the only floor (use <see cref="FloorCell"/>).
        /// </summary>
        public IntVec3[] floors;

        public int Levels => Mathf.Abs(bandDelta);

        public bool FiringUp => bandDelta > 0;

        /// <summary>The open cell of floor k (0 = the floor nearest the upper participant),
        /// in the band whose floor it is. Invalid when unknown.</summary>
        public IntVec3 FloorCell(int k)
        {
            if (floors != null && k >= 0 && k < floors.Length)
            {
                return floors[k];
            }
            return k == 0 ? opening : IntVec3.Invalid;
        }
    }

    /// <summary>
    /// THE CROSS-BAND FIRING GEOMETRY, and the only place it is computed.
    ///
    /// Everything else in the mod comes free from the banded design because hauling, needs,
    /// work and storage are GRAPH problems and the wormhole RegionLink makes the graph
    /// correct. Combat is the one GEOMETRY problem: GenSight and weapon range are flat 2D
    /// cell maths, and a pawn one level up is literally one Slot (128 to 256 cells) north
    /// behind an impassable gutter. Out of range, no line of sight, no target.
    ///
    /// TWO RULES LIVE HERE, AND WHICH ONE APPLIES DEPENDS ON HOW THE THING TRAVELS.
    ///
    /// THE BALLISTIC RULE (<see cref="TrySolve"/>): projectiles. Every level is
    /// <see cref="StoreyHeight"/> tall and both participants stand <see cref="BodyHeight"/>
    /// above their own floor, so the shot is a straight line in 3D. That line crosses each
    /// floor between the two at ONE place, a fixed fraction of the way along the band-local
    /// line, and that cell (give or take <see cref="CrossingSlack"/>) must be open air. Then:
    ///   1. line of sight WITHIN THE UPPER BAND from the upper participant to the first
    ///      crossing,
    ///   2. for multi-level shots, line of sight within each intermediate band between the
    ///      crossing that enters it and the crossing that leaves it,
    ///   3. line of sight WITHIN THE LOWER BAND from the last crossing's mouth to the lower
    ///      participant.
    /// Range is the real 3D distance. A shooter standing back from a roof edge therefore
    /// cannot hit someone at the foot of the wall (the line meets the roof, not the air past
    /// its edge), and the round enters the target's band partway along its flight rather
    /// than beside the target.
    ///
    /// ⚠ THE OLD BALCONY RULE (search outward from the TARGET's column for any opening the
    /// shooter could see) made range meaningless from above: the opening it found sat over
    /// the target, so a projectile launched from there flew 0-12 cells and walls on the
    /// lower level never intercepted it. It survives only as <see cref="TrySolveArc"/>, for
    /// jumps and destination abilities, which arc through a hole rather than flying straight.
    ///
    /// ⚠⚠ BOTH RULES ARE SYMMETRIC, AND THAT IS DELIBERATE. The mod is downward-only in its
    /// RENDERING (TryResolveVisibleBelow, the see-through click rule, the below view), but
    /// there is no reason for its PHYSICS to be. The same solution serves a colonist firing
    /// down a stairwell and a raider firing back up it, so "upward combat" is not a second
    /// code path that can rot - it is the same call with the arguments the other way round.
    ///
    /// ⚠ MORTARS DO NOT USE ANY OF THIS. By the user's call, anything whose projectile flies
    /// overhead hits MAP COORDINATES: levels are ignored entirely, no opening is needed, and
    /// range is measured on the band-local horizontal only - so minimum range still applies
    /// horizontally and a mortar still cannot hit something directly beneath itself. That is
    /// the `overhead` branch of TrySolve, and it also CLOSES A SHIPPED BUG: vanilla's
    /// TryFindShootLineFromTo returns a shot line for any no-line-of-sight verb purely on
    /// raw distance, and one Slot is well inside mortar range, so until now a mortar could
    /// shell your basement through solid rock at 256 cells with no opening whatsoever.
    /// </summary>
    public static class ABShaft
    {
        /// <summary>ARC RULE ONLY. How far sideways a leap may drift from the opening, per level dropped.
        /// This is the CONE half-width under a hole, measured from the opening's mouth to
        /// the lower participant - NOT from the shooter to the target. That distinction is
        /// the balcony rule: the shooter may stand as far back from the lip as its weapon
        /// range allows, because test 2 (line of sight in its own band) is what governs
        /// there.</summary>
        public const float MaxDriftPerLevel = 12f;

        /// <summary>ARC RULE ONLY. Range charged for each level crossed, so a vertical leap
        /// is not free. Projectiles use the 3D distance over <see cref="StoreyHeight"/>.</summary>
        public const float VerticalCostPerLevel = 3f;

        /// <summary>Height of one level, floor to floor, in cells. 2.0 is Combat Extended's
        /// wall height and constructed-roof plane, so a CE round that enters a band at the
        /// ceiling and one that flies between walls agree about where the ceiling is.</summary>
        public const float StoreyHeight = 2f;

        /// <summary>Height above its own floor at which a participant fires and is aimed
        /// at. One number for both ends keeps the crossing fraction a pure function of the
        /// level count: one level down, the line crosses the floor halfway along.</summary>
        public const float BodyHeight = 1f;

        /// <summary>How far along the line, either side of the geometric crossing, an open
        /// cell is still accepted. Covers the cell width and a pawn leaning over a lip; it is
        /// what lets a one-cell hole be used at all.</summary>
        public const float CrossingSlack = 1f;

        // Counters for `AB2: combat report`. Observe-only, by §36's rule: none of these may
        // ever be read by a decision.
        public static int solves;

        public static int cacheHits;

        public static int fastHits;

        public static int walks;

        public static int misses;

        public static int overheadSolves;

        public static int crossings;

        public static void ResetCounters()
        {
            crossings = 0;
            solves = 0;
            cacheHits = 0;
            fastHits = 0;
            walks = 0;
            misses = 0;
            overheadSolves = 0;
        }

        public static string CounterReport()
        {
            return "solves=" + solves + " (ballistic=" + crossings + " arcFastPath=" + fastHits
                + " arcLineWalk=" + walks + " overhead=" + overheadSolves + " miss=" + misses
                + ") cacheHits=" + cacheHits;
        }

        /// <summary>
        /// Same-tick memo, because one shot is solved many times over: the AI scans
        /// candidates, the verb re-validates on cast, the stance re-checks every tick and the
        /// targeter re-asks every FRAME. Keyed on the two cells plus the range asked for.
        ///
        /// ⚠ SAME-TICK IS THE CORRECT LIFETIME, not "until something changes". The only
        /// inputs are terrain and buildings, neither of which can change without a tick
        /// passing - and a tick-stamped memo needs no invalidation hooks at all, which is one
        /// less thing to be wrong. Frames while PAUSED reuse it happily, which is exactly the
        /// case where the targeter asks hardest.
        ///
        /// ⚠ [ThreadStatic] rather than a lock: GetDrawParms already proved that this mod's
        /// helpers get reached from worker threads, and a torn Dictionary is an unfindable
        /// bug. A per-thread array costs 512 structs on the one or two threads that ask.
        /// </summary>
        private const int CacheSize = 512;

        private struct CacheEntry
        {
            public long key;

            public int tick;

            public float range;

            public float minRange;

            public float rootHeight;

            public float targetHeight;

            public ABShotSolution sol;
        }

        [System.ThreadStatic]
        private static CacheEntry[] cache;

        /// <summary>
        /// When non-null, every rejection point in the solve appends the value that caused it.
        ///
        /// ⚠ THE SAME CODE PATH, INSTRUMENTED - NOT A SECOND EXPLAINER. Writing a parallel
        /// "why not" routine is how you get a diagnostic that agrees with your belief about
        /// the solver instead of with the solver (§14: TWO RESOLVERS FOR ONE QUANTITY IS A BUG
        /// WITH A DELAY FUSE). And it prints INTERMEDIATE VALUES, not a verdict: the verdict is
        /// already visible in game as "the pawn did not shoot".
        /// </summary>
        [System.ThreadStatic]
        private static System.Text.StringBuilder trace;

        private static void Trace(string line)
        {
            trace?.AppendLine("    " + line);
        }

        /// <summary>Runs the REAL solve with tracing on, bypassing the memo (a cache hit would
        /// return no trace at all). Used by `AB2: why can't this pawn shoot that`.</summary>
        public static string Explain(Map map, IntVec3 root, IntVec3 target, float range,
            float minRange, bool overheadFire, bool arc = false, float rootHeight = BodyHeight,
            float targetHeight = BodyHeight)
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            ABBandMap bands = ABBands.CompOf(map);
            if (bands == null || !bands.Banded)
            {
                return "    map is not banded\n";
            }
            if (!root.InBounds(map) || !target.InBounds(map))
            {
                return "    root or target out of bounds\n";
            }
            int bandRoot = bands.BandOf(root);
            int bandTarg = bands.BandOf(target);
            sb.AppendLine("    root " + root + " band " + bandRoot + ", target " + target
                + " band " + bandTarg + ", range " + range.ToString("0.0") + ", minRange "
                + minRange.ToString("0.0") + ", overhead=" + overheadFire + ", arc=" + arc
                + ", heights " + rootHeight.ToString("0.00") + " -> " + targetHeight.ToString("0.00"));
            if (bandRoot == bandTarg)
            {
                sb.AppendLine("    same band - vanilla handles this, we never look");
                return sb.ToString();
            }
            if (bands.InGutter(root) || bands.InGutter(target))
            {
                sb.AppendLine("    root or target is IN THE GUTTER - no band owns it");
                return sb.ToString();
            }
            trace = sb;
            try
            {
                Solve(map, bands, root, target, bandRoot, bandTarg, range, minRange,
                    overheadFire, arc, rootHeight, targetHeight, out ABShotSolution sol);
                sb.AppendLine("    => " + (sol.valid
                    ? "SOLVED via " + (sol.overhead ? "overhead fire" : "opening " + sol.opening)
                        + ", effective distance " + sol.distance.ToString("0.0")
                    : "NO SOLUTION"));
            }
            finally
            {
                trace = null;
            }
            return sb.ToString();
        }

        /// <summary>
        /// The projectile entry point. <paramref name="overheadFire"/> selects the
        /// map-coordinate rule (mortars); everything else goes through the ballistic solve.
        /// </summary>
        public static bool TrySolve(Map map, IntVec3 root, IntVec3 target, float range,
            float minRange, bool overheadFire, out ABShotSolution sol)
        {
            return TrySolveCore(map, root, target, range, minRange, overheadFire, false,
                BodyHeight, BodyHeight, out sol);
        }

        /// <summary>
        /// The projectile entry point with the participants' real heights above their own
        /// floors: where the shot leaves (<paramref name="rootHeight"/>) and where it is aimed
        /// on the target (<paramref name="targetHeight"/>). Combat Extended rounds fly the real
        /// line between those two points, so legality has to put the crossing where that line
        /// does (ABCombatV2.ShotHeights); vanilla keeps <see cref="BodyHeight"/> for both.
        /// </summary>
        public static bool TrySolve(Map map, IntVec3 root, IntVec3 target, float range,
            float minRange, bool overheadFire, float rootHeight, float targetHeight,
            out ABShotSolution sol)
        {
            return TrySolveCore(map, root, target, range, minRange, overheadFire, false,
                rootHeight, targetHeight, out sol);
        }

        /// <summary>
        /// The legacy balcony rule, for things that ARC through a hole instead of flying a
        /// straight line: jumps and destination abilities. See the banner.
        /// </summary>
        public static bool TrySolveArc(Map map, IntVec3 root, IntVec3 target, float range,
            float minRange, out ABShotSolution sol)
        {
            return TrySolveCore(map, root, target, range, minRange, false, true,
                BodyHeight, BodyHeight, out sol);
        }

        private static bool TrySolveCore(Map map, IntVec3 root, IntVec3 target, float range,
            float minRange, bool overheadFire, bool arc, float rootHeight, float targetHeight,
            out ABShotSolution sol)
        {
            sol = default(ABShotSolution);
            if (map == null)
            {
                return false;
            }
            ABBandMap bands = ABBands.CompOf(map);
            if (bands == null || !bands.Banded)
            {
                return false;
            }
            if (!root.InBounds(map) || !target.InBounds(map))
            {
                return false;
            }
            int bandRoot = bands.BandOf(root);
            int bandTarg = bands.BandOf(target);
            if (bandRoot == bandTarg)
            {
                return false; // same band: vanilla's job, and it is better at it
            }
            // ⚠ THE GUTTER IS NOT A PLACE. Nothing legitimately stands there, and letting a
            // gutter cell resolve a band would make every arithmetic below lie.
            if (bands.InGutter(root) || bands.InGutter(target))
            {
                return false;
            }

            long key = Key(map, root, target, overheadFire, arc);
            int now = Find.TickManager != null ? Find.TickManager.TicksGame : 0;
            if (cache == null)
            {
                cache = new CacheEntry[CacheSize];
            }
            // The root occupies bits 34 and up; fold them in too, or every query for one target
            // shares a slot and a launch's first attempt evicts the cast's own answer.
            int slotIdx = (int)((key ^ (key >> 21) ^ (key >> 34) ^ (key >> 47)) & (CacheSize - 1));
            if (cache[slotIdx].key == key && cache[slotIdx].tick == now
                && cache[slotIdx].range == range && cache[slotIdx].minRange == minRange
                && cache[slotIdx].rootHeight == rootHeight
                && cache[slotIdx].targetHeight == targetHeight)
            {
                cacheHits++;
                sol = cache[slotIdx].sol;
                return sol.valid;
            }

            solves++;
            Solve(map, bands, root, target, bandRoot, bandTarg, range, minRange, overheadFire,
                arc, rootHeight, targetHeight, out sol);
            if (!sol.valid)
            {
                misses++;
            }
            cache[slotIdx].key = key;
            cache[slotIdx].tick = now;
            cache[slotIdx].range = range;
            cache[slotIdx].minRange = minRange;
            cache[slotIdx].rootHeight = rootHeight;
            cache[slotIdx].targetHeight = targetHeight;
            cache[slotIdx].sol = sol;
            return sol.valid;
        }

        /// <summary>The real 3D distance a projectile covers between two cells on different
        /// levels: band-local horizontal against <see cref="StoreyHeight"/> per level.</summary>
        public static float CrossBandDistance(ABBandMap bands, IntVec3 root, IntVec3 target)
        {
            int sourceBand = bands.BandOf(root);
            float horizontal = (bands.Translate(target, sourceBand) - root).LengthHorizontal;
            int levels = Mathf.Abs(bands.BandOf(target) - sourceBand);
            return Ballistic(horizontal, levels);
        }

        private static float Ballistic(float horizontal, int levels)
        {
            float vertical = StoreyHeight * levels;
            return Mathf.Sqrt(horizontal * horizontal + vertical * vertical);
        }

        private static float LevelCharged(float horizontal, int levels)
        {
            return horizontal + VerticalCostPerLevel * levels;
        }

        private static long Key(Map map, IntVec3 a, IntVec3 b, bool overhead, bool arc)
        {
            long ia = map.cellIndices.CellToIndex(a);
            long ib = map.cellIndices.CellToIndex(b);
            return (ia << 34) | (ib << 2) | (arc ? 2L : 0L) | (overhead ? 1L : 0L);
        }

        private static void Solve(Map map, ABBandMap bands, IntVec3 root, IntVec3 target,
            int bandRoot, int bandTarg, float range, float minRange, bool overheadFire,
            bool arc, float rootHeight, float targetHeight, out ABShotSolution sol)
        {
            sol = default(ABShotSolution);
            sol.bandDelta = bandTarg - bandRoot;
            sol.rootBand = bandRoot;
            sol.targetBand = bandTarg;

            // ⚠ ANISOTROPY: the raw (target - root) vector runs THROUGH THE STACK and is
            // meaningless. Every distance here is taken with the target brought into the
            // shooter's own band, which is the only honest horizontal separation. §1's
            // warning about naive DistanceTo is exactly this trap.
            IntVec3 targetHere = bands.Translate(target, bandRoot);
            float horizontal = (targetHere - root).LengthHorizontal;

            if (overheadFire)
            {
                // MAP COORDINATES. Levels do not exist for a shell: it goes up and comes
                // down wherever it was aimed. Minimum range therefore still bites, measured
                // horizontally, which is why a mortar cannot drop one on the level directly
                // below its own feet.
                if (trace != null)
                {
                    Trace("overhead: band-local horizontal " + horizontal.ToString("0.0")
                        + " vs range " + range.ToString("0.0") + " / minRange "
                        + minRange.ToString("0.0"));
                }
                if (horizontal > range || horizontal < minRange)
                {
                    if (trace != null)
                    {
                        Trace(horizontal > range ? "REJECT: beyond maximum range"
                            : "REJECT: inside minimum range (a mortar cannot hit its own feet)");
                    }
                    return;
                }
                overheadSolves++;
                sol.valid = true;
                sol.overhead = true;
                sol.opening = IntVec3.Invalid;
                sol.entry = IntVec3.Invalid;
                sol.distance = horizontal;
                return;
            }

            if (!arc)
            {
                SolveBallistic(map, bands, root, target, horizontal, range, minRange,
                    rootHeight, targetHeight, ref sol);
                return;
            }

            int drop = Mathf.Abs(sol.bandDelta);
            float dist = LevelCharged(horizontal, drop);
            if (trace != null)
            {
                Trace("levels apart " + drop + ", band-local horizontal "
                    + horizontal.ToString("0.0") + " + vertical cost "
                    + (VerticalCostPerLevel * drop).ToString("0.0") + " = " + dist.ToString("0.0")
                    + " vs range " + range.ToString("0.0"));
            }
            if (dist > range || dist < minRange)
            {
                if (trace != null)
                {
                    Trace(dist > range ? "REJECT: beyond maximum range"
                        : "REJECT: inside minimum range");
                }
                return;
            }
            sol.distance = dist;

            bool firingUp = sol.bandDelta > 0;
            int upperBand = firingUp ? bandTarg : bandRoot;
            int lowerBand = firingUp ? bandRoot : bandTarg;
            IntVec3 upper = firingUp ? target : root;
            IntVec3 lower = firingUp ? root : target;
            float driftCap = MaxDriftPerLevel * drop;

            // FAST PATH: straight down (or up) the shaft. The opening directly over the lower
            // participant, which is the old rule and still the overwhelmingly common case -
            // someone standing in a stairwell mouth. One terrain read and one line of sight.
            if (trace != null)
            {
                Trace("upper participant " + upper + " (band " + upperBand + "), lower " + lower
                    + " (band " + lowerBand + "), drift cap " + driftCap.ToString("0.0"));
            }
            IntVec3 direct = bands.Translate(lower, upperBand);
            if (trace != null)
            {
                Trace("fast path: opening directly over the lower participant at " + direct);
            }
            if (Accepts(map, bands, direct, upper, lower, upperBand, lowerBand, driftCap))
            {
                fastHits++;
                sol.valid = true;
                sol.opening = direct;
                sol.entry = bands.Translate(direct, bandTarg);
                return;
            }

            // BALCONY PATH: walk the line from the lower participant's column toward the
            // upper participant and take the first opening that works. Walking from the
            // TARGET end outward is what makes this the balcony rule rather than a wider
            // fudge factor: the openings nearest the target are the ones a shooter standing
            // back from the lip would actually use, and the drift cap terminates the walk
            // early instead of being tested as an afterthought.
            walks++;
            if (trace != null)
            {
                Trace("balcony path: walking the line from " + direct + " toward " + upper);
            }
            IntVec3 from = direct;
            int dx = upper.x - from.x;
            int dz = upper.z - from.z;
            int steps = Mathf.Max(Mathf.Abs(dx), Mathf.Abs(dz));
            if (steps <= 0)
            {
                if (trace != null)
                {
                    Trace("REJECT: the two participants share a column and the fast path failed");
                }
                return;
            }
            int maxSteps = Mathf.Min(steps, Mathf.CeilToInt(driftCap));
            for (int i = 1; i <= maxSteps; i++)
            {
                IntVec3 candidate = new IntVec3(
                    from.x + Mathf.RoundToInt(dx * (i / (float)steps)), 0,
                    from.z + Mathf.RoundToInt(dz * (i / (float)steps)));
                if (candidate == direct)
                {
                    continue; // already tried, and the fast path is the only place it belongs
                }
                if (Accepts(map, bands, candidate, upper, lower, upperBand, lowerBand, driftCap))
                {
                    sol.valid = true;
                    sol.opening = candidate;
                    sol.entry = bands.Translate(candidate, bandTarg);
                    return;
                }
            }
            if (trace != null)
            {
                Trace("REJECT: no cell on the line from the target's column to the shooter is an "
                    + "open column with sight at both ends (tried " + maxSteps + ")");
            }
        }

        [System.ThreadStatic]
        private static IntVec3[] chain;

        /// <summary>
        /// THE BALLISTIC RULE. See the banner. The participants are reduced to the upper one
        /// (A) and the lower one (B), and the line A-B is walked in A's band. A is hUpper
        /// above its floor and B is hLower above its own, levels storeys down, so the line
        /// meets floor k below A (k = 0 is A's own floor) at fraction
        /// (hUpper + k * StoreyHeight) / (hUpper + levels * StoreyHeight - hLower).
        /// ⚠ THE HEIGHTS ARE THE REAL ONES. With both at BodyHeight this is (1 + 2k) / (2 *
        /// levels): one level down, halfway. A Combat Extended round leaves from the shooter's
        /// real muzzle (0.46 for a drafted, crouching rifleman) and is aimed at the target's
        /// body, so its line crosses about a quarter of the way out; legality checked at the
        /// halfway point approved shots that every round put into the roof.
        /// </summary>
        private static void SolveBallistic(Map map, ABBandMap bands, IntVec3 root,
            IntVec3 target, float horizontal, float range, float minRange,
            float rootHeight, float targetHeight, ref ABShotSolution sol)
        {
            int levels = Mathf.Abs(sol.bandDelta);
            float dist = Ballistic(horizontal, levels);
            if (trace != null)
            {
                Trace("levels apart " + levels + ", band-local horizontal "
                    + horizontal.ToString("0.0") + ", 3D distance " + dist.ToString("0.0")
                    + " vs range " + range.ToString("0.0"));
            }
            if (dist > range || dist < minRange)
            {
                if (trace != null)
                {
                    Trace(dist > range ? "REJECT: beyond maximum range"
                        : "REJECT: inside minimum range");
                }
                return;
            }
            sol.distance = dist;

            bool firingUp = sol.bandDelta > 0;
            int upperBand = firingUp ? sol.targetBand : sol.rootBand;
            int lowerBand = firingUp ? sol.rootBand : sol.targetBand;
            IntVec3 upper = firingUp ? target : root;
            IntVec3 lower = firingUp ? root : target;
            IntVec3 lowerHere = bands.Translate(lower, upperBand);

            Vector2 a = new Vector2(upper.x + 0.5f, upper.z + 0.5f);
            Vector2 b = new Vector2(lowerHere.x + 0.5f, lowerHere.z + 0.5f);
            float length = (b - a).magnitude;
            if (length < 0.01f)
            {
                if (trace != null)
                {
                    Trace("REJECT: the two participants share a column; a straight shot would "
                        + "have to pass through the upper one's own floor tile");
                }
                return;
            }
            Vector2 dir = (b - a) / length;
            float hUpper = Mathf.Clamp(firingUp ? targetHeight : rootHeight, 0f, StoreyHeight);
            float hLower = Mathf.Clamp(firingUp ? rootHeight : targetHeight, 0f, StoreyHeight);
            float span = hUpper + levels * StoreyHeight - hLower;
            if (span < 0.01f)
            {
                // One level, the upper end on its floor and the lower one a full storey up:
                // the line lies in the floor plane and has no crossing point.
                if (trace != null)
                {
                    Trace("REJECT: the line runs along the floor plane (span " + span.ToString("0.000") + ")");
                }
                return;
            }
            if (chain == null || chain.Length < levels)
            {
                chain = new IntVec3[Mathf.Max(levels, 4)];
            }

            // Candidates for the FIRST floor, nearest the geometric crossing first. Every
            // later floor is resolved greedily from the same rule; across one level (the
            // overwhelming case) there are no later floors.
            float along0 = length * (hUpper / span);
            if (trace != null)
            {
                Trace("upper participant " + upper + " (band " + upperBand + "), lower " + lower
                    + " (band " + lowerBand + "); line crosses the first floor "
                    + along0.ToString("0.0") + " of " + length.ToString("0.0") + " cells along");
            }
            if (firstFloor == null)
            {
                firstFloor = new List<IntVec3>();
                laterFloor = new List<IntVec3>();
                candidateDist = new List<float>();
                candidateCenter = new List<float>();
            }
            CrossingCandidates(a, dir, length, along0, firstFloor);
            for (int i = 0; i < firstFloor.Count; i++)
            {
                IntVec3 c0 = firstFloor[i];
                if (!FloorOpen(map, bands, c0, upperBand))
                {
                    continue;
                }
                if (c0 != upper && !GenSight.LineOfSight(upper, c0, map, skipFirstCell: true))
                {
                    if (trace != null)
                    {
                        Trace(c0 + ": open, but no line of sight from " + upper
                            + " within band " + upperBand);
                    }
                    continue;
                }
                chain[0] = c0;
                if (!CompleteChain(map, bands, a, dir, length, levels, span, hUpper, upperBand,
                        lower, lowerBand))
                {
                    continue;
                }
                crossings++;
                sol.valid = true;
                sol.opening = c0;
                sol.entry = firingUp ? c0 : bands.Translate(chain[levels - 1], lowerBand);
                if (levels > 1)
                {
                    // Every floor's own crossing, for the consumers that walk or mark each
                    // leg (smoke, opening markers): across several levels they are not one
                    // column (Fable #41 review, finding 4).
                    sol.floors = new IntVec3[levels];
                    for (int k = 0; k < levels; k++)
                    {
                        sol.floors[k] = bands.Translate(chain[k], upperBand - k);
                    }
                }
                if (trace != null)
                {
                    Trace("ACCEPTED: opening " + c0 + ", round enters band " + sol.targetBand
                        + " at " + sol.entry);
                }
                return;
            }
            if (trace != null)
            {
                Trace("REJECT: no open cell within " + CrossingSlack.ToString("0.0")
                    + " of where the line crosses the floor of band " + upperBand
                    + " with sight lines at both ends");
            }
        }

        /// <summary>Floors 1..levels-1 below the first crossing, then the lower leg.
        /// chain[k] is held in the UPPER band's coordinates.</summary>
        private static bool CompleteChain(Map map, ABBandMap bands, Vector2 a, Vector2 dir,
            float length, int levels, float span, float hUpper, int upperBand, IntVec3 lower,
            int lowerBand)
        {
            for (int k = 1; k < levels; k++)
            {
                int band = upperBand - k;
                float along = length * ((hUpper + k * StoreyHeight) / span);
                IntVec3 prev = bands.Translate(chain[k - 1], band);
                bool found = false;
                CrossingCandidates(a, dir, length, along, laterFloor);
                for (int i = 0; i < laterFloor.Count && !found; i++)
                {
                    IntVec3 ck = laterFloor[i];
                    IntVec3 here = bands.Translate(ck, band);
                    if (!FloorOpen(map, bands, here, band))
                    {
                        continue;
                    }
                    if (here != prev && !GenSight.LineOfSight(prev, here, map, skipFirstCell: true))
                    {
                        if (trace != null)
                        {
                            Trace(here + ": open, but no line of sight from " + prev
                                + " within band " + band);
                        }
                        continue;
                    }
                    chain[k] = ck;
                    found = true;
                }
                if (!found)
                {
                    if (trace != null)
                    {
                        Trace("no open cell where the line crosses the floor of band " + band);
                    }
                    return false;
                }
            }
            IntVec3 mouth = bands.Translate(chain[levels - 1], lowerBand);
            if (mouth != lower && !GenSight.LineOfSight(mouth, lower, map, skipFirstCell: true))
            {
                if (trace != null)
                {
                    Trace(mouth + ": no line of sight from the crossing's mouth to " + lower
                        + " within band " + lowerBand);
                }
                return false;
            }
            return true;
        }

        private static IntVec3 CellAt(Vector2 p)
        {
            return new IntVec3(Mathf.FloorToInt(p.x), 0, Mathf.FloorToInt(p.y));
        }

        [System.ThreadStatic]
        private static List<IntVec3> firstFloor;

        [System.ThreadStatic]
        private static List<IntVec3> laterFloor;

        [System.ThreadStatic]
        private static List<float> candidateDist;

        [System.ThreadStatic]
        private static List<float> candidateCenter;

        private const int SlackSamples = 64;

        /// <summary>
        /// The distinct cells the line passes through within <see cref="CrossingSlack"/> of
        /// the geometric crossing at <paramref name="along"/>, clamped to the line itself and
        /// nearest the crossing first. ⚠ THE WINDOW IS OPEN AT BOTH ENDS AND SAMPLED AT
        /// MIDPOINTS, so a crossing that falls exactly on a cell boundary gets the same cells
        /// on each side whichever way the shot runs (a closed window plus FloorToInt took two
        /// cells on one side and one on the other, so a mirrored base accepted different
        /// shots). Ties (a crossing on a boundary) go to the cell whose centre is nearer the
        /// crossing, then to the one nearer the upper participant: both are properties of the
        /// shot, not of the grid's orientation.
        /// </summary>
        private static void CrossingCandidates(Vector2 a, Vector2 dir, float length, float along,
            List<IntVec3> cells)
        {
            cells.Clear();
            candidateDist.Clear();
            candidateCenter.Clear();
            float lo = Mathf.Max(0f, along - CrossingSlack);
            float hi = Mathf.Min(length, along + CrossingSlack);
            for (int i = 0; i < SlackSamples; i++)
            {
                float t = lo + (hi - lo) * ((i + 0.5f) / SlackSamples);
                IntVec3 c = CellAt(a + dir * t);
                float d = Mathf.Abs(t - along);
                int idx = cells.IndexOf(c);
                if (idx < 0)
                {
                    cells.Add(c);
                    candidateDist.Add(d);
                    candidateCenter.Add(Vector2.Dot(new Vector2(c.x + 0.5f, c.z + 0.5f) - a, dir));
                }
                else if (d < candidateDist[idx])
                {
                    candidateDist[idx] = d;
                }
            }
            // Insertion sort: a handful of cells.
            for (int i = 1; i < cells.Count; i++)
            {
                for (int j = i; j > 0 && Before(j, j - 1, along); j--)
                {
                    Swap(cells, j, j - 1);
                    Swap(candidateDist, j, j - 1);
                    Swap(candidateCenter, j, j - 1);
                }
            }
        }

        private static bool Before(int x, int y, float along)
        {
            const float eps = 1e-4f;
            if (Mathf.Abs(candidateDist[x] - candidateDist[y]) > eps)
            {
                return candidateDist[x] < candidateDist[y];
            }
            float cx = Mathf.Abs(candidateCenter[x] - along);
            float cy = Mathf.Abs(candidateCenter[y] - along);
            if (Mathf.Abs(cx - cy) > eps)
            {
                return cx < cy;
            }
            return candidateCenter[x] < candidateCenter[y];
        }

        private static void Swap<T>(List<T> list, int x, int y)
        {
            T tmp = list[x];
            list[x] = list[y];
            list[y] = tmp;
        }

        /// <summary>Is <paramref name="cell"/> (already in <paramref name="band"/>'s
        /// coordinates) an open-air floor tile a round can pass through?</summary>
        private static bool FloorOpen(Map map, ABBandMap bands, IntVec3 cell, int band)
        {
            if (!cell.InBounds(map) || bands.BandOf(cell) != band || bands.InGutter(cell))
            {
                if (trace != null)
                {
                    Trace(cell + ": off map, wrong band, or in the gutter");
                }
                return false;
            }
            if (map.terrainGrid.TerrainAt(cell) != ABDefOf.AB_OpenAir)
            {
                if (trace != null)
                {
                    Trace(cell + ": terrain is " + map.terrainGrid.TerrainAt(cell).defName
                        + ", not AB_OpenAir - the line meets solid floor here");
                }
                return false;
            }
            return true;
        }

        /// <summary>The three tests, in the cheap-first order that matters: a terrain read,
        /// then a column walk of at most bandCount reads, then two line-of-sight traces.</summary>
        private static bool Accepts(Map map, ABBandMap bands, IntVec3 opening, IntVec3 upper,
            IntVec3 lower, int upperBand, int lowerBand, float driftCap)
        {
            if (!opening.InBounds(map) || bands.BandOf(opening) != upperBand
                || bands.InGutter(opening))
            {
                if (trace != null)
                {
                    Trace(opening + ": off map, wrong band, or in the gutter");
                }
                return false;
            }
            // The cone under the hole. Measured from the OPENING to the LOWER participant,
            // which is the only pair this cap is about.
            IntVec3 openingInLower = bands.Translate(opening, lowerBand);
            float drift = (openingInLower - lower).LengthHorizontal;
            if (drift > driftCap)
            {
                if (trace != null)
                {
                    Trace(opening + ": drift " + drift.ToString("0.0") + " exceeds cap "
                        + driftCap.ToString("0.0") + " (outside the cone under the hole)");
                }
                return false;
            }
            if (!ColumnOpen(map, bands, opening, upperBand, lowerBand))
            {
                return false; // ColumnOpen traces the offending cell itself
            }
            if (opening != upper
                && !GenSight.LineOfSight(upper, opening, map, skipFirstCell: true))
            {
                if (trace != null)
                {
                    Trace(opening + ": no line of sight from " + upper
                        + " to the opening within band " + upperBand);
                }
                return false;
            }
            if (openingInLower != lower
                && !GenSight.LineOfSight(openingInLower, lower, map, skipFirstCell: true))
            {
                if (trace != null)
                {
                    Trace(opening + ": open column and sight from above, but no line of sight from "
                        + "the opening's mouth " + openingInLower + " to " + lower
                        + " within band " + lowerBand);
                }
                return false;
            }
            if (trace != null)
            {
                Trace(opening + ": ACCEPTED (drift " + drift.ToString("0.0") + ")");
            }
            return true;
        }

        /// <summary>
        /// Is this column open air the whole way from <paramref name="upperBand"/> down to
        /// <paramref name="lowerBand"/>?
        ///
        /// ⚠ INTERNAL BECAUSE THE RENDER RELAYS SHARE IT: "can a bullet pass through this
        /// column" and "can the viewer see a thing flying above this column" are the same
        /// predicate, and §14 has the receipt for keeping one copy (THREE COPIES OF ONE
        /// TRANSFORM, TWO RIGHT). ABCombatRelay and ABSkyfallerRelay both call it with the
        /// thing's CURRENT cell to decide whether something on a band above the view shows
        /// through the holes in the ceiling.
        ///
        /// ⚠⚠ THIS IS DELIBERATELY *NOT* ABBands.TryResolveVisibleBelow, AND THE REASON IS
        /// LOAD-BEARING. That method is THE one descent rule for everything that LOOKS down,
        /// and it descends through <c>ABBands.ShowsBelow</c>, which accepts AB_WallTop as
        /// well as AB_OpenAir: seeing the top of a wall on the level below is legitimate,
        /// because the wall IS what you see. A bullet may not pass through it. Being able to
        /// SEE a surface is not being able to SHOOT through it, and the terrain file has
        /// carried that note since AB_WallTop was added.
        ///
        /// So this is a strict-open-air sibling, and the price of the copy is that it must be
        /// kept in step by hand. It is the ONLY descent in the mod allowed to differ, and it
        /// differs in exactly one predicate.
        /// </summary>
        internal static bool ColumnOpen(Map map, ABBandMap bands, IntVec3 opening, int upperBand,
            int lowerBand)
        {
            if (map.terrainGrid.TerrainAt(opening) != ABDefOf.AB_OpenAir)
            {
                if (trace != null)
                {
                    Trace(opening + ": terrain is "
                        + map.terrainGrid.TerrainAt(opening).defName
                        + ", not AB_OpenAir - nothing to shoot through");
                }
                return false;
            }
            // Every band STRICTLY between the two must be open air at this column too. For
            // adjacent bands this loop does not execute at all, which is why the common case
            // costs a single terrain read.
            for (int b = upperBand - 1; b > lowerBand; b--)
            {
                IntVec3 c = bands.Translate(opening, b);
                if (!c.InBounds(map) || bands.InGutter(c)
                    || map.terrainGrid.TerrainAt(c) != ABDefOf.AB_OpenAir)
                {
                    if (trace != null)
                    {
                        Trace(opening + ": column blocked at " + c + " (band " + b + ", terrain "
                            + (c.InBounds(map) ? map.terrainGrid.TerrainAt(c).defName : "off map")
                            + ") - the shot would have to pass through an intervening floor");
                    }
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Does anything whose projectile flies overhead use the map-coordinate rule?
        /// Two conditions, because they are not the same set: a mortar's shell has
        /// <c>flyOverhead</c>, while some verbs simply do not require line of sight.
        /// Both mean "the shot does not travel through the room", so both ignore levels.
        /// </summary>
        public static bool IsOverheadFire(Verb verb)
        {
            if (verb == null || verb.verbProps == null)
            {
                return false;
            }
            return !verb.verbProps.requireLineOfSight || verb.ProjectileFliesOverhead();
        }
    }
}

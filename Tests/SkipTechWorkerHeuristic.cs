using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Rwtf;
using Unity.Collections;
using Verse;

public sealed class SkipTechWorkerHeuristic : Rwtf.Scenario
{
    private static readonly Type Core = AccessTools.TypeByName("AsAboveSoBelow.ABNativePortals");
    private static readonly Type Kernel = AccessTools.TypeByName("AsAboveSoBelow.ABNativePortalKernel");
    private static readonly Type Registered = AccessTools.TypeByName("AsAboveSoBelow.ABRegisteredPortals");
    private static readonly IntVec3 Sample = new IntVec3(10, 0, 20);
    private static readonly IntVec3 NearExit = new IntVec3(78, 0, 20);
    private static readonly CellRect Goal = new CellRect(80, 20, 2, 3);

    public override string Id => "aasb.skiptech-worker-heuristic";
    public override string Intent => "Check the native worker's portal bound against known walking and crossing costs.";
    public override string EvidenceLevel => "direct-api";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };
    public override FixtureProvider Fixture => new WorkshopParityFixture(null);

    public override void Assert(Context c)
    {
        IntVec3 farEntry = new IntVec3(30, 0, 20);
        IntVec3 sideEntry = new IntVec3(10, 0, 32);
        IntVec3 farExit = new IntVec3(60, 0, 20);
        var sparse = Travel(c.Map.cellIndices, new[] { farEntry, sideEntry }, new[] { NearExit, farExit });
        Check(c, "unbanded sparse search uses exact nearest entrance and exit wait",
            Sample, Goal, 0, sparse, 150f);
        Check(c, "a goal rectangle corner has zero heuristic",
            new IntVec3(81, 0, 22), Goal, 0, sparse, 0f);
        Check(c, "a cheap special link contributes its approach and landing tail",
            Sample, Goal, 0, sparse, 11f, specialExit: new IntVec3(79, 0, 20));
        Check(c, "without any usable skip exit the unbanded worker uses vanilla",
            Sample, Goal, 0, sparse, null, blocked: new[] { NearExit, farExit });
        Check(c, "with no context the worker uses vanilla",
            Sample, Goal, 0, null, null);

        const int slot = 64;
        foreach (int offset in new[] { 0, slot })
        {
            var entries = Enumerable.Range(30, 16).SelectMany(z => new[] {
                new IntVec3(20, 0, z), new IntVec3(28, 0, z + offset)
            }).ToArray();
            var exits = new[] { NearExit, farExit };
            var inside = new IntVec3(24, 0, 32);
            // Four cells from either column, but already inside their projected rectangle.
            Check(c, $"32 entrances use the exact approach (slot {offset})",
                inside, Goal, offset, Travel(c.Map.cellIndices, entries, exits), 70f);
            var dense = Travel(c.Map.cellIndices, entries.Append(new IntVec3(20, 0, 46)).ToArray(), exits);
            Check(c, $"33 entrances use the rectangle (slot {offset})",
                inside, Goal, offset, dense, 30f);
            Check(c, $"outside the rectangle the approach includes two diagonals (slot {offset})",
                new IntVec3(18, 0, 28), Goal, offset, dense, 58f);
        }

        IntVec3 upperExit = NearExit + IntVec3.North * slot;
        var upperGoal = new CellRect(Goal.minX, Goal.minZ + slot, Goal.Width, Goal.Height);
        var banded = Travel(c.Map.cellIndices, new[] { farEntry, sideEntry }, new[] { upperExit });
        Check(c, "banded search projects both walking and eligible skip endpoints",
            Sample, upperGoal, slot, banded, 150f);
        Check(c, "without any usable skip exit the banded worker uses vanilla",
            Sample, upperGoal, slot, banded, null, blocked: new[] { upperExit });
        Check(c, "an open seam prevents modulo projection",
            Sample, upperGoal, slot, banded, 0f, sealSeam: false);

        Check(c, "a start on the seam prevents modulo projection",
            new IntVec3(10, 0, slot - 1), upperGoal, slot, banded, 0f);

        var pair = Travel(c.Map.cellIndices, new[] { farEntry, upperExit }, new[] { farEntry, upperExit },
            entryWait: new[] { 5, 11 }, exitWait: new[] { 20, 3 });
        Check(c, "isolated reciprocal ascent uses the crossing's exact wait",
            Sample, upperGoal, slot, pair, 232f);
        Check(c, "isolated reciprocal descent uses its own crossing cost",
            new IntVec3(80, 0, 84), CellRect.SingleCell(Sample), slot, pair, 247f);
    }

    private static void Check(Context c, string title, IntVec3 sample, CellRect goal, int slot,
        object travel, float? expected, IntVec3? specialExit = null, IntVec3[] blocked = null, bool sealSeam = true)
    {
        CellIndices indices = c.Map.cellIndices;
        using var path = new NativeList<IntVec3>(1, Allocator.Temp);
        using var nodes = new NativeArray<PathFinderJob.CalcNode>(indices.NumGridCells, Allocator.Temp);
        using var grid = new NativeArray<int>(indices.NumGridCells, Allocator.Temp);
        using var providers = new NativeArray<ushort>(indices.NumGridCells, Allocator.Temp);
        using var occupied = new NativeArray<bool>(indices.NumGridCells, Allocator.Temp);
        var gridWriter = grid;
        if (slot > 0 && sealSeam)
            for (int x = 0; x < c.Map.Size.x; x++)
                gridWriter[indices.CellToIndex(new IntVec3(x, 0, slot - 1))] = 10000;
        if (blocked != null)
            foreach (IntVec3 cell in blocked)
                gridWriter[indices.CellToIndex(cell)] = 10000;

        var job = new PathFinderJob
        {
            indices = indices, path = path, calcGrid = nodes, grid = grid.AsReadOnly(),
            providerCost = providers.AsReadOnly(), blocked = occupied.AsReadOnly(),
            start = sample, destRect = goal, moveTicksCardinal = 10, moveTicksDiagonal = 14, heuristicStrength = 1f
        };

        Type contextType = AccessTools.Inner(Core, "SearchContext");
        var pending = (IDictionary)AccessTools.Field(Core, "pending").GetValue(null);
        object key = AccessTools.Method(Core, "PathKey").Invoke(null, new object[] { job });
        if (travel != null)
        {
            object context = Activator.CreateInstance(contextType, true);
            AccessTools.Field(contextType, "Slot").SetValue(context, slot);
            AccessTools.Field(contextType, "Travel").SetValue(context, travel);
            var edgesField = AccessTools.Field(contextType, "Edges");
            var edges = (IDictionary)Activator.CreateInstance(edgesField.FieldType);
            edgesField.SetValue(context, edges);
            if (specialExit is { } exit)
            {
                Type edgeType = AccessTools.Inner(Core, "Edge");
                var edge = AccessTools.Constructor(edgeType, new[] { typeof(int), typeof(int), typeof(int), typeof(bool), typeof(int) });
                var lane = Array.CreateInstance(edgeType, 1);
                lane.SetValue(edge.Invoke(new object[] { indices.CellToIndex(exit), 1, 1, false, 0 }), 0);
                edges.Add(indices.CellToIndex(sample), lane);
            }
            pending.Add(key, context);
        }

        try
        {
            object frame = AccessTools.Method(Kernel, "Begin").Invoke(null, new object[] { job });
            var query = new[] { (object)sample, frame, 0f };
            bool supplied = (bool)AccessTools.Method(Kernel, "TryProjected").Invoke(null, query);
            c.Check(title, expected.HasValue ? supplied && (float)query[2] == expected.Value : !supplied,
                new { supplied, actual = (float)query[2], expected });
        }
        finally
        {
            pending.Remove(key);
        }
    }

    private static object Travel(CellIndices indices, IntVec3[] entries, IntVec3[] exits,
        int[] entryWait = null, int[] exitWait = null)
    {
        var sites = entries.Concat(exits).Distinct().ToArray();
        int[][] ids = sites.Select(from => sites.Select((to, i) => from == to ? 0 : i + 1).ToArray()).ToArray();
        var entryIndices = sites.Select((cell, site) => (cell, site))
            .ToDictionary(item => indices.CellToIndex(item.cell), item => new List<int> { item.site });
        Type topologyType = AccessTools.Inner(Core, "TravelTopology");
        object topology = AccessTools.Constructor(topologyType, new[] { typeof(int[][]), entryIndices.GetType() })
            .Invoke(new object[] { ids, entryIndices });

        Type mouthType = AccessTools.Inner(Registered, "Mouth");
        Type listType = typeof(List<>).MakeGenericType(mouthType);
        var mouth = AccessTools.Constructor(mouthType, new[] { typeof(IntVec3), typeof(int), typeof(int) });
        Type queryType = AccessTools.Inner(Registered, "TravelQuery");
        object query = AccessTools.Constructor(queryType, new[] { listType, listType, typeof(int) })
            .Invoke(new object[] { Mouths(entries, entryWait), Mouths(exits, exitWait ?? new[] { 3, 0 }), 7 });
        Type travelType = AccessTools.Inner(Core, "TravelEdges");
        return AccessTools.Constructor(travelType, new[] { topologyType, queryType, typeof(CellIndices), typeof(float) })
            .Invoke(new object[] { topology, query, indices, 1f });

        IList Mouths(IntVec3[] cells, int[] waits)
        {
            var mouths = (IList)Activator.CreateInstance(listType);
            for (int i = 0; i < cells.Length; i++)
                mouths.Add(mouth.Invoke(new object[] { cells[i], Array.IndexOf(sites, cells[i]), waits?[i] ?? 0 }));
            return mouths;
        }
    }
}

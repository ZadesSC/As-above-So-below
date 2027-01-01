using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow;

// Retain the native search loop. Add portal neighbors and adapt its heuristic
// only while the current request has usable portal edges.
internal static class ABNativePortalKernel
{
    private const int ExactEntranceLimit = 32;

    public struct Frame
    {
        internal ABNativePortals.SearchContext Context;
        internal int Slot, MinX, MaxX, MinZ, MaxZ, Cardinal, Diagonal;
        internal float Strength;
        internal bool Projected, SinglePair, PortalBound;
        internal CellRect EntranceBounds;
        internal IntVec2[] Entrances;
        internal long PortalTail;
        internal int GoalFloor, EntryFloor, EntryX, EntryZ;
        internal float EntryTail;
        internal Dictionary<int, (int Parent, int Cost, int Code)> PortalParents;
    }
    public static Frame Begin(ref PathFinderJob job)
    {
        ABNativePortals.TakeContext(ref job, out var context);
        if (context == null)
            return default;

        var frame = new Frame { Context = context, Slot = context.Slot };
        if (!ValidMoveCosts(job.moveTicksCardinal, job.moveTicksDiagonal))
            return frame;

        int floors = 1;
        if (frame.Slot > 0 && (job.destRect.minZ / frame.Slot != job.destRect.maxZ / frame.Slot
            || !TryValidateSeams(ref job, frame.Slot, out floors)))
            return frame;

        frame.MinX = job.destRect.minX;
        frame.MaxX = job.destRect.maxX;
        frame.MinZ = LocalZ(job.destRect.minZ, frame.Slot);
        frame.MaxZ = LocalZ(job.destRect.maxZ, frame.Slot);
        frame.Cardinal = job.moveTicksCardinal;
        frame.Diagonal = job.moveTicksDiagonal;
        frame.Strength = Mathf.Clamp01(job.heuristicStrength);

        if (floors == 2)
        {
            frame.GoalFloor = job.destRect.minZ / frame.Slot;
            PrepareSinglePair(ref job, ref frame);
        }
        if (!frame.SinglePair)
            PrepareHeuristic(ref job, ref frame, floors);
        return frame;
    }

    internal static bool ValidMoveCosts(int cardinal, int diagonal) =>
        cardinal > 0 && diagonal >= cardinal && diagonal <= 2L * cardinal;

    private static bool TryValidateSeams(ref PathFinderJob job, int slot, out int floors)
    {
        floors = 0;
        int width = job.indices.CellToIndex(new IntVec3(0, 0, 1));
        if (width <= 0 || job.calcGrid.Length % (width * slot) != 0)
            return false;

        floors = job.calcGrid.Length / (width * slot);
        if (job.start.z / slot < floors - 1 && job.start.z % slot == slot - 1)
            return false;
        // Modulo projection wraps at a seam. Every ordinary move must stay on
        // one side of that wrap or the projected distance can overestimate.
        for (int floor = 1; floor < floors; floor++)
        {
            int row = (floor * slot - 1) * width;
            for (int x = 0; x < width; x++)
                if (Cost(ref job, row + x) < 10000)
                    return false;
        }
        return true;
    }

    private static void PrepareSinglePair(ref PathFinderJob job, ref Frame frame)
    {
        var edges = frame.Context.Edges;
        if (frame.Context.Travel != null || edges.Count != 2)
            return;

        var iterator = edges.GetEnumerator();
        iterator.MoveNext();
        var a = iterator.Current;
        iterator.MoveNext();
        var b = iterator.Current;
        if (a.Value.Length != 1 || b.Value.Length != 1 || a.Value[0].Exit != b.Key
            || b.Value[0].Exit != a.Key || a.Value[0].Cost < 0 || b.Value[0].Cost < 0)
            return;

        SetSinglePair(ref frame, job.indices.IndexToCell(a.Key), job.indices.IndexToCell(b.Key),
            a.Value[0].Cost + a.Value[0].BoardCost, b.Value[0].Cost + b.Value[0].BoardCost);
    }

    private static void SetSinglePair(ref Frame frame, IntVec3 ac, IntVec3 bc, int aToB, int bToA)
    {
        int af = ac.z / frame.Slot;
        int bf = bc.z / frame.Slot;
        if (!((af == 0 && bf == 1) || (af == 1 && bf == 0))
            || (frame.GoalFloor != af && frame.GoalFloor != bf))
            return;

        bool goalA = frame.GoalFloor == af;
        var entry = goalA ? bc : ac;
        var exit = goalA ? ac : bc;
        int crossing = goalA ? bToA : aToB;
        frame.EntryFloor = entry.z / frame.Slot;
        frame.EntryX = entry.x;
        frame.EntryZ = entry.z % frame.Slot;
        frame.EntryTail = crossing + DistanceToGoal(exit.x, LocalZ(exit.z, frame.Slot), ref frame);
        frame.SinglePair = true;
    }
    private static void PrepareHeuristic(ref PathFinderJob job, ref Frame frame, int floors)
    {
        var context = frame.Context;
        long tail = long.MaxValue;
        Span<IntVec2> points = stackalloc IntVec2[ExactEntranceLimit];
        int count = 0;
        if (context.Travel is { } travel)
        {
            PrepareTravelBound(ref job, ref frame, travel, points, ref count, ref tail);
            if (count > 0 && floors == 2 && context.Edges.Count == 0)
            {
                PrepareTravelPair(ref job, ref frame, travel);
                if (frame.SinglePair)
                    return;
            }
        }

        bool travelBound = count > 0;
        if (!travelBound)
        {
            if (context.Edges.Count == 0)
            {
                frame.Context = null;
                return;
            }
            if (frame.Slot == 0)
                return;
        }

        foreach (var pair in context.Edges)
        {
            IntVec3 entry = job.indices.IndexToCell(pair.Key);
            int entryZ = LocalZ(entry.z, frame.Slot);
            bool shortcut = false;
            foreach (var edge in pair.Value)
            {
                IntVec3 exit = job.indices.IndexToCell(edge.Exit);
                int exitZ = LocalZ(exit.z, frame.Slot);
                if (Octile(entry.x - exit.x, entryZ - exitZ, frame.Cardinal, frame.Diagonal) <= edge.Cost)
                    continue;
                if (!travelBound || edge.Cost < 0)
                    return;

                tail = Math.Min(tail, edge.Cost + DistanceToGoal(exit.x, exitZ, ref frame));
                shortcut = true;
            }
            if (shortcut)
                IncludeEntrance(entry.x, entryZ, ref frame, points, ref count);
        }

        frame.Projected = true;
        if (travelBound)
        {
            frame.PortalBound = true;
            frame.PortalTail = tail;
            if (count <= points.Length)
                frame.Entrances = points[..count].ToArray();
        }
    }

    private static void PrepareTravelBound(ref PathFinderJob job, ref Frame frame, ABNativePortals.TravelEdges travel,
        Span<IntVec2> points, ref int count, ref long tail)
    {
        // The topology connects every pair of different cells. A mouth has a
        // partner unless the opposite set is empty or entirely at its cell.
        if (travel.Entries.Length == 0)
            return;
        int onlyEntry = travel.Entries[0].Cell;
        foreach (var entry in travel.Entries)
            if (entry.Cell != onlyEntry)
            {
                onlyEntry = -1;
                break;
            }

        int firstExit = -1;
        bool distinctExits = false;
        foreach (var exit in travel.Exits)
        {
            if (exit.Cell == onlyEntry || Cost(ref job, exit.Cell) >= 10000)
                continue;
            if (firstExit < 0)
                firstExit = exit.Cell;
            else
                distinctExits |= exit.Cell != firstExit;

            IntVec3 cell = job.indices.IndexToCell(exit.Cell);
            tail = Math.Min(tail, (long)travel.SkipCost + exit.Wait
                + DistanceToGoal(cell.x, LocalZ(cell.z, frame.Slot), ref frame));
        }
        if (firstExit < 0)
            return;

        foreach (var entry in travel.Entries)
        {
            if (!distinctExits && entry.Cell == firstExit)
                continue;
            IntVec3 cell = job.indices.IndexToCell(entry.Cell);
            IncludeEntrance(cell.x, LocalZ(cell.z, frame.Slot), ref frame, points, ref count);
        }
    }

    private static void PrepareTravelPair(ref PathFinderJob job, ref Frame frame, ABNativePortals.TravelEdges travel)
    {
        if (travel.Entries.Length != 2 || travel.Exits.Length != 2)
            return;

        var a = travel.Entries[0];
        var b = travel.Entries[1];
        var exitA = travel.Exits[0];
        var exitB = travel.Exits[1];
        if (exitA.Cell != a.Cell)
            (exitA, exitB) = (exitB, exitA);
        if (a.Cell == b.Cell || exitA.Cell != a.Cell || exitB.Cell != b.Cell
            || Cost(ref job, a.Cell) >= 10000 || Cost(ref job, b.Cell) >= 10000)
            return;

        SetSinglePair(ref frame, job.indices.IndexToCell(a.Cell), job.indices.IndexToCell(b.Cell),
            travel.SkipCost + Math.Max(travel.EntryWait[a.Site], exitB.Wait),
            travel.SkipCost + Math.Max(travel.EntryWait[b.Site], exitA.Wait));
    }

    private static void IncludeEntrance(int x, int z, ref Frame frame, Span<IntVec2> points, ref int count)
    {
        if (count == 0)
            frame.EntranceBounds = CellRect.SingleCell(new IntVec3(x, 0, z));
        else
        {
            frame.EntranceBounds.minX = Math.Min(frame.EntranceBounds.minX, x);
            frame.EntranceBounds.maxX = Math.Max(frame.EntranceBounds.maxX, x);
            frame.EntranceBounds.minZ = Math.Min(frame.EntranceBounds.minZ, z);
            frame.EntranceBounds.maxZ = Math.Max(frame.EntranceBounds.maxZ, z);
        }

        if (count < points.Length)
            points[count] = new IntVec2(x, z);
        count++;
    }

    private static int LocalZ(int z, int slot) => slot > 0 ? z % slot : z;

    private static long DistanceToGoal(int x, int z, ref Frame frame) =>
        Octile(x - Mathf.Clamp(x, frame.MinX, frame.MaxX), z - Mathf.Clamp(z, frame.MinZ, frame.MaxZ),
            frame.Cardinal, frame.Diagonal);

    private static long Octile(int x, int z, int cardinal, int diagonal)
    {
        x = Math.Abs(x);
        z = Math.Abs(z);
        int shared = Math.Min(x, z);
        return (long)shared * diagonal + (long)(Math.Max(x, z) - shared) * cardinal;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryProjected(IntVec3 cell, ref Frame frame, out float value)
    {
        value = 0;
        if (frame.Context == null)
            return false;
        value = ProjectedHeuristic(cell, ref frame);
        return true;
    }
    static float ProjectedHeuristic(IntVec3 cell, ref Frame frame)
    {
        if (!frame.Projected && !frame.SinglePair)
            return 0;
        int localZ = LocalZ(cell.z, frame.Slot);
        if (frame.SinglePair && cell.z / frame.Slot == frame.EntryFloor)
            return (Octile(cell.x - frame.EntryX, localZ - frame.EntryZ, frame.Cardinal, frame.Diagonal) + frame.EntryTail) * frame.Strength;

        long direct = DistanceToGoal(cell.x, localZ, ref frame);
        if (!frame.PortalBound)
            return direct * frame.Strength;

        // From the first shortcut entrance the common tail is no greater than
        // that crossing plus the exit's direct bound. If the exit uses another
        // shortcut, it also pays the common tail, so the bound stays consistent.
        if (direct <= frame.PortalTail)
            return direct * frame.Strength;

        long approach;
        if (frame.Entrances is { } points)
        {
            approach = direct - frame.PortalTail;
            foreach (var point in points)
                approach = Math.Min(approach, Octile(cell.x - point.x, localZ - point.z, frame.Cardinal, frame.Diagonal));
        }
        else
        {
            var bounds = frame.EntranceBounds;
            approach = Octile(cell.x - Mathf.Clamp(cell.x, bounds.minX, bounds.maxX),
                localZ - Mathf.Clamp(localZ, bounds.minZ, bounds.maxZ), frame.Cardinal, frame.Diagonal);
        }
        return Math.Min(direct, approach + frame.PortalTail) * frame.Strength;
    }
    delegate int CostReader(ref PathFinderJob job, int index);
    // Bind the native private cost method once; no worker reflection/game reads.
    static readonly CostReader Cost = BindCost();
    // Force binding during patch installation, so a failure cannot first occur
    // inside a scheduled search after routing guards have been bypassed.
    static ABNativePortalKernel() { }
    static CostReader BindCost()
    {
        var method = AccessTools.Method(typeof(PathFinderJob), "IndexCost");
        var bridge = new DynamicMethod("NativePortalIndexCost", typeof(int),
            new[] { typeof(PathFinderJob).MakeByRefType(), typeof(int) }, typeof(ABNativePortalKernel).Module, true);
        var il = bridge.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, method); il.Emit(OpCodes.Ret);
        return (CostReader)bridge.CreateDelegate(typeof(CostReader));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Expand(ref PathFinderJob job, int parent, ref Frame frame)
    {
        var context = frame.Context;
        if (context == null)
            return;

        if (context.Edges.TryGetValue(parent, out var edges))
            ExpandEdges(ref job, parent, ref frame, edges);
        if (context.Travel is { } travel && travel.Topology.EntryIndices.TryGetValue(parent, out var entries))
            ExpandTravel(ref job, parent, ref frame, travel, entries);
    }

    private static void ExpandTravel(ref PathFinderJob job, int parent, ref Frame frame,
        ABNativePortals.TravelEdges travel, List<int> entries)
    {
        foreach (int entry in entries)
        {
            int wait = travel.EntryWait[entry];
            if (wait < 0)
                continue;

            int[] ids = travel.Topology.Ids[entry];
            foreach (var exit in travel.Exits)
            {
                int id = ids[exit.Site];
                if (id != 0)
                {
                    int delay = travel.SkipCost + Math.Max(wait, exit.Wait);
                    ExpandEdge(ref job, parent, ref frame, new ABNativePortals.Edge(exit.Cell, delay, id, true));
                }
            }
        }
    }

    static void ExpandEdges(ref PathFinderJob job, int parent, ref Frame frame, ABNativePortals.Edge[] edges)
    {
        foreach (var edge in edges)
            ExpandEdge(ref job, parent, ref frame, edge);
    }

    private static void ExpandEdge(ref PathFinderJob job, int parent, ref Frame frame, ABNativePortals.Edge edge)
    {
        var node = job.calcGrid[edge.Exit];
        if (node.status == PathFinderJob.CalcNode.Status.Closed)
            return;
        int cost = Cost(ref job, edge.Exit);
        if (cost >= 10000)
            return;
        long total = (long)job.calcGrid[parent].gCost + cost + edge.Cost;
        if (edge.BoardCost > 0 && !ReachedByRide(ref job, parent, ref frame))
            total += edge.BoardCost;
        if (total >= int.MaxValue)
            return;
        int candidate = (int)total;
        if (node.status != PathFinderJob.CalcNode.Status.None && node.gCost <= candidate)
            return;
        if (node.status == PathFinderJob.CalcNode.Status.None)
            node.hCost = ProjectedHeuristic(job.indices.IndexToCell(edge.Exit), ref frame);
        node.parentIndex = parent;
        node.gCost = candidate;
        node.fCost = Math.Max(0, candidate + node.hCost);
        node.status = PathFinderJob.CalcNode.Status.Open;
        job.calcGrid[edge.Exit] = node;
        job.frontier.Enqueue(edge.Exit, node.fCost);
        if (edge.PortalCode != 0)
            (frame.PortalParents ??= new())[edge.Exit] = (parent, candidate, edge.PortalCode);
    }

    // The search keeps only the cheapest way to each car. If walking there was cheaper than riding, riding on from it
    // pays BoardCost again, so a route can be priced up to one BoardCost too high for each such car on it.
    private static bool ReachedByRide(ref PathFinderJob job, int car, ref Frame frame)
    {
        if (frame.Context.Edges.TryGetValue(job.calcGrid[car].parentIndex, out var edges))
            foreach (var edge in edges)
                if (edge.BoardCost > 0 && edge.Exit == car)
                    return true;
        return false;
    }

    // The native output list is recycled even for cancelled requests. Keep the
    // annotation there until PawnPath.Initialize restores standard map cells.
    // A native walking relaxation can replace a portal parent, including from
    // the same cell. In that case its strictly lower cost invalidates the tag.
    public static void WritePortalSteps(ref PathFinderJob job, ref Frame frame)
    {
        if (frame.PortalParents == null || job.path.Length < 2)
            return;

        bool marked = false;
        bool requiresSavings = false;
        for (int i = 0; i < job.path.Length - 1; i++)
        {
            IntVec3 cell = job.path[i];
            int index = job.indices.CellToIndex(cell);
            if (!frame.PortalParents.TryGetValue(index, out var portal)
                || job.calcGrid[index].gCost != portal.Cost
                || job.indices.CellToIndex(job.path[i + 1]) != portal.Parent)
                continue;
            cell.y = Math.Abs(portal.Code);
            job.path[i] = cell;
            marked = true;
            requiresSavings |= portal.Code < 0;
        }
        if (marked)
        {
            IntVec3 start = job.path[job.path.Length - 1];
            start.y = -1;
            job.path[job.path.Length - 1] = start;
        }
        if (requiresSavings)
            CompareWithOrdinaryRoute(ref job, frame.Context);
    }

    // Apply SkipTech's worth-it ratio to the full route's native cost. A skip-only
    // route wins when the same search without SkipTech edges has no path.
    private static void CompareWithOrdinaryRoute(ref PathFinderJob job, ABNativePortals.SearchContext context)
    {
        var skipPath = job.path.ToArray();
        var skipResult = job.result.Value;
        ABNativePortals.RerunWithoutSavingsEdges(ref job, context);
        if (job.path.Length > 0 && skipResult.pathCost >= job.result.Value.pathCost * context.SavingsRatio)
            return;
        job.path.Clear();
        foreach (IntVec3 cell in skipPath)
            job.path.Add(cell);
        job.result.Value = skipResult;
    }

    // Validate all anchors before editing anything. Reject unknown engine or
    // competing transpiler shapes instead of enabling only half the routing.
    public static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions, MethodBase original, ILGenerator generator)
    {
        var code = instructions.Select(c => new CodeInstruction(c)).ToList();
        var immutable = new[] { nameof(PathFinderJob.destRect), nameof(PathFinderJob.moveTicksCardinal), nameof(PathFinderJob.moveTicksDiagonal), nameof(PathFinderJob.heuristicStrength) }.Select(name => AccessTools.Field(typeof(PathFinderJob), name)).ToArray();
        if (code.Any(c => immutable.Any(field => c.StoresField(field)))) throw new InvalidOperationException("Unsupported mutation of captured native path parameters");
        var locals = original.GetMethodBody()?.LocalVariables;
        var h = AccessTools.Field(typeof(PathFinderJob.CalcNode), "hCost");
        var grid = AccessTools.Field(typeof(PathFinderJob), "calcGrid");
        var closes = new List<int>();
        for (int i = 0; i + 5 < code.Count; i++)
            if (code[i].opcode == OpCodes.Ldloc_2 && code[i + 1].opcode == OpCodes.Ldc_I4_1 &&
                code[i + 2].opcode == OpCodes.Add && code[i + 3].opcode == OpCodes.Stloc_2 &&
                code[i + 4].opcode == OpCodes.Ldarg_0 && code[i + 5].LoadsField(grid, true)) closes.Add(i);
        var heuristics = Enumerable.Range(0, code.Count).Where(i => code[i].StoresField(h)).ToArray();
        var dequeues = Enumerable.Range(0, code.Count).Where(i => code[i].operand is MethodInfo m && m.Name == "Dequeue").ToArray();
        var additions = Enumerable.Range(0, code.Count).Where(i => code[i].Calls(AccessTools.Method(typeof(IntVec3), "op_Addition"))).ToArray();
        bool localShape = locals != null && locals.Count > 12 && locals[2].LocalType == typeof(int) && locals[4].LocalType == typeof(int) && locals[12].LocalType == typeof(IntVec3);
        bool dequeueShape = dequeues.Length == 1 && dequeues[0] >= 2 && Local(code[dequeues[0] - 2], OpCodes.Ldloca_S, 4);
        bool neighborShape = additions.Length == 1 && additions[0] + 1 < code.Count && Local(code[additions[0] + 1], OpCodes.Stloc_S, 12);
        if (!localShape || !dequeueShape || !neighborShape || closes.Count != 1 || heuristics.Length != 1 || code.Any(c => c.blocks.Count != 0))
            throw new InvalidOperationException("Unsupported native PathFinderJob.Execute shape; no portal search hooks installed");
        int close = closes[0], heuristic = heuristics[0];
        var destination = AccessTools.Field(typeof(PathFinderJob), "destCell");
        var starts = Enumerable.Range(0, code.Count - 4).Where(i => code[i].opcode == OpCodes.Ldarg_0 && code[i+1].LoadsField(destination) && Local(code[i+2], OpCodes.Ldloc_S, 12) && code[i+3].Calls(AccessTools.Method(typeof(IntVec3), "op_Subtraction")) && Local(code[i+4], OpCodes.Stloc_S, 22)).ToArray();
        if (starts.Length != 1 || locals.Count <= 26 || locals[26].LocalType != typeof(PathFinderJob.CalcNode)) throw new InvalidOperationException("Unsupported native heuristic block");
        int heuristicStart = starts[0];
        var nativeHeuristic = generator.DefineLabel(); var storeHeuristic = generator.DefineLabel();
        code[heuristic].labels.Add(storeHeuristic);
        var projected = generator.DeclareLocal(typeof(float));
        var frame = generator.DeclareLocal(typeof(Frame));
        var result = new List<CodeInstruction>
        {
            new CodeInstruction(OpCodes.Ldarg_0),
            CodeInstruction.Call(typeof(ABNativePortalKernel), nameof(Begin)),
            new CodeInstruction(OpCodes.Stloc, frame)
        };
        for (int i = 0; i < code.Count; i++)
        {
            if (i == close)
            {
                var first = new CodeInstruction(OpCodes.Ldarg_0);
                first.labels.AddRange(code[i].labels); code[i].labels.Clear();
                result.Add(first);
                result.Add(new CodeInstruction(OpCodes.Ldloc_S, (byte)4));
                result.Add(new CodeInstruction(OpCodes.Ldloca, frame));
                result.Add(CodeInstruction.Call(typeof(ABNativePortalKernel), nameof(Expand)));
            }
            if (i == heuristicStart)
            {
                var first = new CodeInstruction(OpCodes.Ldloc_S, (byte)12);
                first.labels.AddRange(code[i].labels);
                code[i].labels.Clear();
                code[i].labels.Add(nativeHeuristic);
                result.Add(first);
                result.Add(new CodeInstruction(OpCodes.Ldloca, frame)); result.Add(new CodeInstruction(OpCodes.Ldloca, projected));
                result.Add(CodeInstruction.Call(typeof(ABNativePortalKernel), nameof(TryProjected))); result.Add(new CodeInstruction(OpCodes.Brfalse, nativeHeuristic));
                result.Add(new CodeInstruction(OpCodes.Ldarg_0)); result.Add(new CodeInstruction(OpCodes.Ldflda, grid)); result.Add(new CodeInstruction(OpCodes.Ldloc_S, (byte)13));
                result.Add(new CodeInstruction(OpCodes.Call, AccessTools.PropertyGetter(grid.FieldType, "Item"))); result.Add(new CodeInstruction(OpCodes.Stloc_S, (byte)26));
                result.Add(new CodeInstruction(OpCodes.Ldloca_S, (byte)26)); result.Add(new CodeInstruction(OpCodes.Ldloc, projected)); result.Add(new CodeInstruction(OpCodes.Br, storeHeuristic));
            }
            if (code[i].opcode == OpCodes.Ret)
            {
                var first = new CodeInstruction(OpCodes.Ldloca, frame);
                first.labels.AddRange(code[i].labels);
                code[i].labels.Clear();
                result.Add(first);
                result.Add(new CodeInstruction(OpCodes.Ldfld, AccessTools.Field(typeof(Frame), nameof(Frame.PortalParents))));
                var noPortals = generator.DefineLabel();
                code[i].labels.Add(noPortals);
                result.Add(new CodeInstruction(OpCodes.Brfalse, noPortals));
                result.Add(new CodeInstruction(OpCodes.Ldarg_0));
                result.Add(new CodeInstruction(OpCodes.Ldloca, frame));
                result.Add(CodeInstruction.Call(typeof(ABNativePortalKernel), nameof(WritePortalSteps)));
            }
            result.Add(code[i]);
        }
        return result;
    }
    static bool Local(CodeInstruction code, OpCode opcode, int index) => code.opcode == opcode && (code.operand switch
    {
        LocalBuilder b => b.LocalIndex == index,
        LocalVariableInfo v => v.LocalIndex == index,
        byte b => b == index,
        int n => n == index,
        _ => false
    });
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Unity.Collections;
using Verse;
using Verse.AI;

namespace AsAboveSoBelow
{
    /// <summary>Vanilla steps for the ground only: caves, roads, cave hives, large ruins and archean trees run
    /// with the ground floor as the whole map.</summary>
    [HarmonyPatch]
    internal static class ABGroundSteps
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(GenStep_Roads), nameof(GenStep_Roads.Generate));
            yield return AccessTools.Method(typeof(GenStep_CaveHives), nameof(GenStep_CaveHives.Generate));
            yield return AccessTools.Method(typeof(GenStep_BaseRuins), nameof(GenStep_BaseRuins.Generate));
            yield return AccessTools.Method(typeof(TileMutatorWorker_ArcheanTrees),
                nameof(TileMutatorWorker_ArcheanTrees.GenerateCriticalStructures));
            yield return AccessTools.Method(typeof(TileMutatorWorker_AncientRuins),
                nameof(TileMutatorWorker_AncientRuins.GenerateNonCriticalStructures));
            yield return AccessTools.Method(typeof(TileMutatorWorker_AncientRuins_Frozen),
                nameof(TileMutatorWorker_AncientRuins_Frozen.GenerateNonCriticalStructures));
            yield return AccessTools.Method(typeof(TileMutatorWorker_Caves), "GenerateCaves");
            yield return AccessTools.Method(typeof(TileMutatorWorker_Cavern),
                nameof(TileMutatorWorker_Cavern.GeneratePostElevationFertility));
        }

        private static void Prefix(Map map, out bool __state)
        {
            __state = false;
            if (!ABBandScope.Active && ABRandomFloors.TryGenerationRect(map, out CellRect ground))
            {
                __state = true;
                // Terrain past the floor's edge is not guarded: vanilla repeats some writes until they hold.
                // Those rows are rebuilt later.
                ABBandScope.Push(map, ground, false);
                ABBandScope.FloorIsMap = true;
            }
        }

        private static void Finalizer(bool __state)
        {
            if (__state)
            {
                ABBandScope.Pop();
            }
        }

        internal static bool OnFloor(Map map) => ABBandScope.FloorIsMap && ABBandScope.AppliesTo(map);

        /// <summary>The size vanilla's map would have: one floor's.</summary>
        internal static IntVec3 FloorSize(Map map)
        {
            if (!ABRandomFloors.TryGenerationRect(map, out CellRect floor))
            {
                ABBandMap bands = ABBands.CompOf(map);
                if (bands == null || !bands.Banded)
                {
                    return map.Size;
                }
                floor = bands.RectOfBand(bands.surfaceBand);
            }
            return new IntVec3(floor.Width, map.Size.y, floor.Height);
        }
    }

    // Vanilla smooths each body of rock before digging it, which can grow it a few cells past the floor's edge.
    [HarmonyPatch(typeof(MapGenCavesUtility), "Trim")]
    internal static class Patch_CaveRock_ABFloorEdge
    {
        private static void Postfix(List<IntVec3> group, Map map)
        {
            if (ABGroundSteps.OnFloor(map))
            {
                CellRect floor = ABBandScope.Rect;
                group.RemoveAll(c => !floor.Contains(c));
            }
        }
    }

    // Vanilla refills a set with the whole body of rock on every call, six times for each branch it weighs: on a
    // 500x500 floor that was most of a basement's time. The set is kept while the list is unchanged.
    [HarmonyPatch]
    internal static class Patch_CaveDistToNonRock_ABKeepGroupSet
    {
        private static readonly AccessTools.FieldRef<List<IntVec3>, int> ListVersion =
            AccessTools.Field(typeof(List<IntVec3>), "_version") is FieldInfo field
                ? AccessTools.FieldRefAccess<List<IntVec3>, int>(field) : null;

        private static readonly HashSet<IntVec3> groupSet = new HashSet<IntVec3>();

        private static List<IntVec3> setGroup;

        private static int setVersion;

        private static IEnumerable<MethodBase> TargetMethods() =>
            AccessTools.GetDeclaredMethods(typeof(MapGenCavesUtility)).Where(m => m.Name == "GetDistToNonRock");

        private static bool Prefix(object[] __args, ref int __result)
        {
            if (!ABBandScope.Active || !ABBandScope.FloorIsMap || ListVersion == null
                || __args[1] is not List<IntVec3> group)
            {
                return true;
            }
            int version = ListVersion(group);
            if (!ReferenceEquals(group, setGroup) || version != setVersion)
            {
                groupSet.Clear();
                groupSet.UnionWith(group);
                setGroup = group;
                setVersion = version;
            }
            var from = (IntVec3)__args[0];
            int maxDist = (int)__args[3];
            __result = maxDist;
            if (__args[2] is IntVec3 offset)
            {
                for (int i = 0; i <= maxDist; i++)
                {
                    if (!groupSet.Contains(from + offset * i))
                    {
                        __result = i;
                        break;
                    }
                }
            }
            else
            {
                UnityEngine.Vector3 step = Vector3Utility.FromAngleFlat((float)__args[2]);
                UnityEngine.Vector3 start = from.ToVector3Shifted();
                for (int i = 0; i <= maxDist; i++)
                {
                    if (!groupSet.Contains((start + step * i).ToIntVec3()))
                    {
                        __result = i;
                        break;
                    }
                }
            }
            return false;
        }

        internal static void Release()
        {
            groupSet.Clear();
            groupSet.TrimExcess();
            setGroup = null;
        }
    }

    // Vanilla counts these by the map's size. The anima tree incident asks for the same count in play.
    [HarmonyPatch]
    internal static class Patch_MapSizeCounts_ABOneFloor
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(GenStep_AnimaTrees), nameof(GenStep_AnimaTrees.DesiredTreeCountForMap));
            yield return AccessTools.Method(typeof(MapGenUtility), nameof(MapGenUtility.SpawnScatter));
            yield return AccessTools.Method(typeof(MapGenUtility), nameof(MapGenUtility.SpawnExteriorLumps));
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) => instructions
            .MethodReplacer(AccessTools.PropertyGetter(typeof(Map), nameof(Map.Size)),
                AccessTools.Method(typeof(ABGroundSteps), nameof(ABGroundSteps.FloorSize)))
            .MethodReplacer(AccessTools.PropertyGetter(typeof(Map), nameof(Map.Area)),
                AccessTools.Method(typeof(Patch_MapSizeCounts_ABOneFloor), nameof(FloorArea)));

        private static int FloorArea(Map map)
        {
            IntVec3 size = ABGroundSteps.FloorSize(map);
            return size.x * size.z;
        }
    }

    // Roads look for their paths with this grid, where 10000 blocks a cell.
    [HarmonyPatch(typeof(UsedRectPathGridCustomizer), MethodType.Constructor, typeof(Map))]
    internal static class Patch_RoadGrid_ABFloorOnly
    {
        private static void Postfix(Map map, NativeArray<ushort> ___grid)
        {
            if (!ABGroundSteps.OnFloor(map))
            {
                return;
            }
            CellRect floor = ABBandScope.Rect;
            for (int i = 0; i < ___grid.Length; i++)
            {
                if (!floor.Contains(map.cellIndices.IndexToCell(i)))
                {
                    ___grid[i] = 10000;
                }
            }
        }
    }

    // Vanilla straightens a road's last stretch if it ends within 5 cells of the map's edge.
    [HarmonyPatch(typeof(GenStep_Roads), "RefineEndcap")]
    internal static class Patch_RoadEnd_ABFloorEdge
    {
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            MethodInfo size = AccessTools.PropertyGetter(typeof(Map), nameof(Map.Size));
            foreach (CodeInstruction instruction in instructions)
            {
                if (instruction.Calls(size))
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_1).MoveLabelsFrom(instruction);
                    yield return new CodeInstruction(OpCodes.Call,
                        AccessTools.Method(typeof(Patch_RoadEnd_ABFloorEdge), nameof(SizeForEnd)));
                }
                else
                {
                    yield return instruction;
                }
            }
        }

        // Vanilla compares the road's end with 0 and with the size. The floor does not start at 0, so an
        // end near its bottom edge is made to match the size instead.
        private static IntVec3 SizeForEnd(Map map, List<IntVec3> road)
        {
            IntVec3 size = map.Size;
            if (ABGroundSteps.OnFloor(map))
            {
                CellRect floor = ABBandScope.Rect;
                int end = road[road.Count - 1].z;
                size.z = end - floor.minZ <= 5 ? end : floor.maxZ + 1;
            }
            return size;
        }
    }

    // Vanilla draws a road a few cells past its path, up to the map's edge. Bridges past the floor's edge would
    // outlast the rebuilding of those rows, which replaces the terrain under them.
    [HarmonyPatch(typeof(GenStep_Roads), "ApplyDistanceField")]
    internal static class Patch_RoadDrawing_ABFloorOnly
    {
        private static void Prefix(GenStep_Roads.DistanceElement[,] distance, Map map)
        {
            if (!ABGroundSteps.OnFloor(map))
            {
                return;
            }
            CellRect floor = ABBandScope.Rect;
            for (int x = 0; x < distance.GetLength(0); x++)
            {
                for (int z = 0; z < distance.GetLength(1); z++)
                {
                    ref GenStep_Roads.DistanceElement cell = ref distance[x, z];
                    if (!cell.touched)
                    {
                        continue;
                    }
                    cell.origin = cell.origin.ClampInsideRect(floor);
                    if (!floor.Contains(new IntVec3(x, 0, z)))
                    {
                        cell.touched = false;
                        cell.fromRoad = float.MaxValue;
                    }
                }
            }
        }
    }

    // A step that treats a floor as its map finds the map's edge at the floor's edge.
    [HarmonyPatch(typeof(CellFinder), nameof(CellFinder.TryFindRandomEdgeCellWith),
        new[] { typeof(Predicate<IntVec3>), typeof(Map), typeof(float), typeof(IntVec3) },
        new[] { ArgumentType.Normal, ArgumentType.Normal, ArgumentType.Normal, ArgumentType.Out })]
    [HarmonyPriority(Priority.High)]
    internal static class Patch_EdgeCell_ABFloorIsMap
    {
        private static bool Prefix(Predicate<IntVec3> validator, Map map, float roadChance, ref IntVec3 result, ref bool __result)
        {
            if (!ABGroundSteps.OnFloor(map))
            {
                return true;
            }
            // Vanilla's search: where a road leaves the map, 100 random picks, then every edge cell.
            if (Rand.Chance(roadChance) && map.roadInfo.roadEdgeTiles.Where(c => validator(c)).TryRandomElement(out result))
            {
                __result = true;
                return false;
            }
            for (int i = 0; i < 100; i++)
            {
                result = ABFloorEdgeCells.RandomEdgeCellOf(ABBandScope.Rect);
                if (validator(result))
                {
                    __result = true;
                    return false;
                }
            }
            result = ABBandScope.Rect.EdgeCells.InRandomOrder().FirstOrFallback(c => validator(c), IntVec3.Invalid);
            __result = result.IsValid;
            return false;
        }
    }
}

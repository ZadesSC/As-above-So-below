using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Unity.Collections;
using Verse;

namespace AsAboveSoBelow;

/// <summary>Vanilla's generation steps measure the whole map. On a stacked map that must mean the ground
/// floor, or they build on floors that are replaced afterwards.</summary>
internal static class ABGenerationBounds
{
    /// <summary>Runs every step of a gravship destination or attack map with the ground floor as the whole map.</summary>
    internal static void ConfineToGround(Map map)
    {
        // Steps read past the ground's edge, where nothing will write terrain any more.
        TerrainDef filler = ABOrbitRules.IsSpaceTile(map.Tile) ? TerrainDefOf.Space : TerrainDefOf.Soil;
        using (map.pathing.DisableIncrementalScope())
            foreach (IntVec3 cell in map.AllCells)
                map.terrainGrid.SetTerrain(cell, filler);
        if (ABRandomFloors.TryGenerationRect(map, out CellRect ground))
        {
            ABBandScope.Push(map, ground, false);
            ABBandScope.FloorIsMap = true;
        }
    }

    [HarmonyPatch(typeof(GenGrid), nameof(GenGrid.BoundsRect), typeof(Map), typeof(int))]
    private static class Bounds
    {
        private static bool Prefix(Map map, int contractedBy, ref CellRect __result)
        {
            if (!ABRandomFloors.TryGenerationRect(map, out CellRect ground)) return true;
            __result = ground.ContractedBy(contractedBy);
            return false;
        }
    }

    // Placement that builds its own rectangle from the map's size: vanilla's outposts, Vanilla
    // Expanded Framework's structure sets and Vanilla Gravship Expanded's wreck landing pads.
    [HarmonyPatch]
    private static class MapRects
    {
        private static IEnumerable<MethodBase> TargetMethods() => new[]
        {
            AccessTools.Method(typeof(GenStep_Outpost), "GetOutpostRect"),
            AccessTools.TypeByName("VEF.Storyteller.StructureSetGenerator")?.GetMethods()
                .FirstOrDefault(m => m.Name == "Generate" && m.GetParameters().Length == 7),
            AccessTools.TypeByName("VanillaGravshipExpanded2.GenStep_GravshipWreck") is { } wreck
                ? AccessTools.Method(wreck, "StampShuttleLandingPad") : null
        }.Where(m => m != null);

        private static CellRect Make(int x, int z, int width, int height, Map map)
        {
            // These rectangles are the map's size, less a margin on each side. Keep the margin.
            return ABRandomFloors.TryGenerationRect(map, out CellRect ground)
                ? new CellRect(x, ground.minZ + z, width, height - map.Size.z + ground.Height)
                : new CellRect(x, z, width, height);
        }

        private static void Set(ref CellRect rect, int x, int z, int width, int height, Map map) =>
            rect = Make(x, z, width, height, map);

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var size = AccessTools.PropertyGetter(typeof(Map), nameof(Map.Size));
            var rect = AccessTools.Constructor(typeof(CellRect), new[] { typeof(int), typeof(int), typeof(int), typeof(int) });
            int map = original.GetParameters().FirstIndexOf(p => p.ParameterType == typeof(Map)) + (original.IsStatic ? 0 : 1);
            bool sized = false, found = false;
            foreach (CodeInstruction i in instructions)
            {
                if (i.Calls(size)) sized = true;
                bool built = Equals(i.operand, rect);
                if (sized && built)
                {
                    found = true;
                    yield return CodeInstruction.LoadArgument(map);
                    yield return CodeInstruction.Call(typeof(MapRects), i.opcode == OpCodes.Newobj ? nameof(Make) : nameof(Set));
                }
                else
                {
                    yield return i;
                }
                if (built || i.opcode == OpCodes.Newobj) sized = false;
            }
            if (!found) Log.Error(ABLog.Tag + " V2: no map rectangle in " + original.FullDescription());
        }
    }

    // Vanilla's search for open rectangles, given only the ground's slice of the elevation grid.
    [HarmonyPatch(typeof(MapGenUtility), nameof(MapGenUtility.GetClearRects))]
    private static class ClearRects
    {
        private static readonly AccessTools.FieldRef<MapGenFloatGrid, NativeArray<float>> Cells =
            AccessTools.FieldRefAccess<MapGenFloatGrid, NativeArray<float>>("grid");

        private static NativeArray<float> slice;

        private static CellIndices Indices(Map map) =>
            ABRandomFloors.TryGenerationRect(map, out CellRect ground) ? new CellIndices(ground.Width, ground.Height) : map.cellIndices;

        private static ref NativeArray<float> Elevation(MapGenFloatGrid grid)
        {
            if (!ABRandomFloors.TryGenerationRect(MapGenerator.mapBeingGenerated, out CellRect ground)) return ref Cells(grid);
            slice = Cells(grid).GetSubArray(ground.minZ * ground.Width, ground.Area);
            return ref slice;
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var indices = AccessTools.Field(typeof(Map), nameof(Map.cellIndices));
            var elevation = AccessTools.PropertyGetter(typeof(MapGenFloatGrid), "Grid_Unsafe");
            return new CodeMatcher(instructions)
                .MatchStartForward(new CodeMatch(i => i.LoadsField(indices)))
                .ThrowIfInvalid("Missing clear rectangle size")
                .SetInstruction(CodeInstruction.Call(typeof(ClearRects), nameof(Indices)))
                .MatchStartForward(new CodeMatch(i => i.Calls(elevation)))
                .ThrowIfInvalid("Missing clear rectangle elevation")
                .SetInstruction(CodeInstruction.Call(typeof(ClearRects), nameof(Elevation)))
                .InstructionEnumeration();
        }

        private static void Postfix(ref List<CellRect> __result)
        {
            if (ABRandomFloors.TryGenerationRect(MapGenerator.mapBeingGenerated, out CellRect ground))
                __result = __result.Select(rect => rect.MovedBy(new IntVec2(0, ground.minZ))).ToList();
        }
    }
}

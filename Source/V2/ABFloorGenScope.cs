using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>Lets map generation steps run on one floor as if it were the whole map: placement
    /// is confined to the floor and MapGenerator's grids and used rectangles are blank ones.
    /// Dispose puts the map's own state back.</summary>
    internal sealed class ABFloorGenScope : IDisposable
    {
        private static readonly string[] GridNames =
        {
            MapGenerator.ElevationName, MapGenerator.FertilityName, MapGenerator.CavesName
        };

        private static readonly AccessTools.FieldRef<Dictionary<string, object>> GeneratorData =
            AccessTools.StaticFieldRefAccess<Dictionary<string, object>>(AccessTools.Field(typeof(MapGenerator), "data"));

        // Only what the steps read from a generator def. Never registered as a def.
        private static readonly MapGeneratorDef UndergroundGenerator = new MapGeneratorDef
        {
            defName = "AB_BasementFloor", isUnderground = true,
            pocketMapProperties = new PocketMapProperties()
        };

        private readonly Map map;
        private readonly Dictionary<string, object> savedVars = new Dictionary<string, object>();
        private readonly List<MapGenFloatGrid> grids = new List<MapGenFloatGrid>();
        private readonly bool regionsEnabled;
        private readonly MapGeneratorDef generatorDef;
        private readonly bool isPocketMap;
        private readonly Tile pocketTileInfo;
        private readonly List<RockNoises.RockNoise> rockNoises;
        private readonly bool[] mixedBiomeGrid;
        private readonly bool rejectAir;
        private readonly bool rockChunks;
        private Action resumeLandforms;

        /// <param name="rejectAir">For an upper floor: nothing may stand on open air or rooftops.</param>
        /// <param name="rockChunks">For vanilla's rock chunk step.</param>
        internal ABFloorGenScope(Map map, CellRect rect, bool rejectAir = false, bool rockChunks = false)
        {
            this.rejectAir = rejectAir;
            this.rockChunks = rockChunks;
            this.map = map;
            regionsEnabled = map.regionAndRoomUpdater.Enabled;
            generatorDef = map.generatorDef;
            isPocketMap = map.info.isPocketMap;
            pocketTileInfo = map.pocketTileInfo;
            rockNoises = RockNoises.rockNoises;
            mixedBiomeGrid = map.MixedBiomeComp.biomeGrid;
            foreach (string _ in GridNames)
            {
                grids.Add(new MapGenFloatGrid(map));
            }

            // Nothing below can fail, so a scope that was not made leaves nothing changed.
            Dictionary<string, object> data = GeneratorData();
            for (int i = 0; i < GridNames.Length; i++)
            {
                data.TryGetValue(GridNames[i], out object old);
                savedVars[GridNames[i]] = old;
                data[GridNames[i]] = grids[i];
            }
            data.TryGetValue(MapGenerator.UsedRectsName, out object rects);
            savedVars[MapGenerator.UsedRectsName] = rects;
            data[MapGenerator.UsedRectsName] = new List<CellRect>();
            Arm(rect);
        }

        /// <summary>Gives the floor the tile, generator and rock of a vanilla underground map
        /// of its own biome: no surface mutators, landform or neighbouring biomes, and not covered by water.</summary>
        internal void MakeUnderground(BiomeDef biome)
        {
            // A pocket map reads its outdoor temperature from its generator, unless its biome has a fixed one.
            UndergroundGenerator.pocketMapProperties.temperature = map.mapTemperature.OutdoorTemp;
            map.pocketTileInfo = UndergroundTile(map, biome);
            map.MixedBiomeComp.biomeGrid = null;
            resumeLandforms = GeologicalLandformsCompat.SuspendSurface(map);
            map.info.isPocketMap = true;
            map.generatorDef = UndergroundGenerator;
            ABBandRocks.InitRockNoises(map, biome);
        }

        internal static Tile UndergroundTile(Map map, BiomeDef biome)
        {
            var tile = new Tile
            {
                PrimaryBiome = biome,
                hilliness = map.TileInfo.hilliness,
                tile = map.Tile
            };
            // Plants ask the tile for its yearly temperatures, which it works out from its ID once and keeps.
            _ = tile.MinTemperature;
            _ = tile.MaxTemperature;
            // Geological Landforms adds the world tile's mutators and bordering biomes to any tile with a valid ID.
            tile.tile = PlanetTile.Invalid;
            return tile;
        }

        /// <summary>Moves the grids and the scope from one rectangle to another of the same size.</summary>
        internal void MoveTo(CellRect rect)
        {
            CellRect from = ABBandScope.Rect;
            if (rect == from)
            {
                return;
            }
            IntVec3 offset = rect.Min - from.Min;
            Dictionary<string, object> data = GeneratorData();
            for (int i = 0; i < GridNames.Length; i++)
            {
                var moved = new MapGenFloatGrid(map);
                MapGenFloatGrid old = grids[i];
                foreach (IntVec3 c in from)
                {
                    moved[c + offset] = old[c];
                }
                grids[i] = moved;
                data[GridNames[i]] = moved;
                old.Dispose();
            }
            ABBandScope.Pop();
            Arm(rect);
        }

        private void Arm(CellRect rect)
        {
            ABBandScope.Push(map, rect, rejectAir, guardTerrain: true, rockChunkPlacement: rockChunks);
            ABBandScope.FloorIsMap = true;
        }

        public void Dispose()
        {
            ABBandScope.Pop();
            Dictionary<string, object> data = GeneratorData();
            foreach (KeyValuePair<string, object> saved in savedVars)
            {
                if (saved.Value == null)
                {
                    data.Remove(saved.Key);
                }
                else
                {
                    data[saved.Key] = saved.Value;
                }
            }
            foreach (MapGenFloatGrid grid in grids)
            {
                grid.Dispose();
            }
            map.regionAndRoomUpdater.Enabled = regionsEnabled;
            map.generatorDef = generatorDef;
            map.info.isPocketMap = isPocketMap;
            map.pocketTileInfo = pocketTileInfo;
            RockNoises.rockNoises = rockNoises;
            map.MixedBiomeComp.biomeGrid = mixedBiomeGrid;
            resumeLandforms?.Invoke();
        }
    }

    // Steps measure from the centre of the map, which for them is the floor.
    // Goes before Patch_Map_ABSurfaceCenter, which answers with the ground floor's centre.
    [HarmonyPatch(typeof(Map), nameof(Map.Center), MethodType.Getter)]
    [HarmonyPriority(Priority.High)]
    internal static class Patch_Map_ABFloorCenter
    {
        private static bool Prefix(Map __instance, ref IntVec3 __result)
        {
            if (!ABBandScope.FloorIsMap || !ABBandScope.AppliesTo(__instance))
            {
                return true;
            }
            CellRect rect = ABBandScope.Rect;
            __result = new IntVec3(rect.minX + rect.Width / 2, 0, rect.minZ + rect.Height / 2);
            return false;
        }
    }

    // Vanilla's ruin step sizes a ruin to fit inside the map and leaves out parts with only rock around
    // them; the shrine step drops a shrine that does not fit; archean trees need 5 cells of soil around them;
    // caves are dug per connected body of rock; a road may not leave the map beside water.
    // On a floor (basements, and the ground's own steps), the map ends at the floor's edge, not in the gap or
    // on the next floor.
    [HarmonyPatch]
    internal static class Patch_VanillaBounds_ABFloorEdge
    {
        private static readonly MethodInfo Clip = AccessTools.Method(typeof(CellRect), nameof(CellRect.ClipInsideMap));

        private static readonly MethodInfo Bounds =
            AccessTools.Method(typeof(GenGrid), nameof(GenGrid.InBounds), new[] { typeof(IntVec3), typeof(Map) });

        private static IEnumerable<MethodBase> TargetMethods()
        {
            // Vanilla rejects a road exit with water within 8 cells of it.
            yield return typeof(GenStep_Roads).GetNestedTypes(AccessTools.all).Append(typeof(GenStep_Roads))
                .SelectMany(AccessTools.GetDeclaredMethods)
                .First(m => m.Name.Contains("<FindRoadExitCell>") && m.Name.Contains("TileValidator"));
            Type type = typeof(GenStep_ScatterRuinsSimple);
            yield return AccessTools.Method(type, "CanScatterAt");
            yield return AccessTools.Method(type, "ScatterAt");
            yield return AccessTools.Method(typeof(GenStep_ScatterShrines), "ScatterAt");
            yield return AccessTools.Method(typeof(CompTerraformer), nameof(CompTerraformer.CanEverConvertCell));
            yield return AccessTools.Method(typeof(TileMutatorWorker_Caves), nameof(TileMutatorWorker_Caves.IsRock));
            yield return AccessTools.Method(typeof(TileMutatorWorker_IceCaves), "ShouldCarve");
            // The check ScatterAt passes to Sketch.Spawn for every part of the ruin.
            foreach (MethodInfo check in type.GetNestedTypes(AccessTools.all)
                .SelectMany(AccessTools.GetDeclaredMethods).Where(m => m.Name.Contains("<ScatterAt>")))
            {
                yield return check;
            }
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
            instructions.MethodReplacer(Clip, AccessTools.Method(typeof(Patch_VanillaBounds_ABFloorEdge), nameof(ClipInsideFloor)))
                .MethodReplacer(Bounds, AccessTools.Method(typeof(Patch_VanillaBounds_ABFloorEdge), nameof(InFloor)));

        private static bool OnFloor(Map map) => ABBandScope.FloorIsMap && ABBandScope.AppliesTo(map);

        private static CellRect ClipInsideFloor(ref CellRect rect, Map map) =>
            OnFloor(map) ? rect.ClipInsideRect(ABBandScope.Rect) : rect.ClipInsideMap(map);

        private static bool InFloor(IntVec3 c, Map map) =>
            OnFloor(map) ? ABBandScope.Rect.Contains(c) : c.InBounds(map);
    }

    // Replaces only the rock list, so patches that adjust the noises afterwards still run.
    [HarmonyPatch(typeof(RockNoises), nameof(RockNoises.Init))]
    internal static class Patch_RockNoises_ABFloorPalette
    {
        private static bool Prefix()
        {
            if (ABBandRocks.InitPalette == null)
            {
                return true;
            }
            RockNoises.rockNoises = ABBandRocks.InitPalette;
            return false;
        }
    }
}

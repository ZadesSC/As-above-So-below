using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>Gives every floor its own vanilla wild plant spawner. Vanilla compares the plants on
    /// the map with the number the map wants, and weighs species by the map's biome, so each spawner
    /// is told its floor is the whole map. The ground uses the map's own spawner.</summary>
    public sealed class ABFloorPlants : IExposable
    {
        private static readonly AccessTools.FieldRef<WildPlantSpawner, Map> MapOf =
            AccessTools.FieldRefAccess<WildPlantSpawner, Map>("map");

        /// <summary>The map whose spawner is another floor's for now.</summary>
        private static Map swapped;

        private readonly Map map;

        // One per floor; null for the ground.
        private List<WildPlantSpawner> spawners;

        private int slot;
        private int height;
        private int ground;
        private BiomeDef[] biomes;

        // False for a spawner that has worked nothing out from its biome yet, such as a loaded one.
        private bool[] used;
        private Tile[] tiles;
        private Dictionary<ThingDef, int>[] countOf;
        private int[] countAll;

        // Vanilla's random cell order, for one floor. All floors use the same order.
        private int[] order;

        // What vanilla asks of a region that reaches past its floor, for the cells on the floor.
        private readonly Dictionary<Region, (float desired, int cells)> cutRegions =
            new Dictionary<Region, (float desired, int cells)>();

        public ABFloorPlants(Map map)
        {
            this.map = map;
        }

        // The spawners hold only vanilla's own saved progress.
        public void ExposeData() =>
            Scribe_Collections.Look(ref spawners, "spawners", LookMode.Deep, map);

        /// <summary>Null on a map with one floor.</summary>
        internal static ABFloorPlants For(Map map)
        {
            ABBandMap bands = ABBands.CompOf(map);
            if (bands == null)
            {
                return null;
            }
            int slot, height, ground;
            if (bands.Banded)
            {
                (slot, height, ground) = (bands.Slot, bands.bandHeight, bands.surfaceBand);
            }
            else if (ReferenceEquals(map, MapGenerator.mapBeingGenerated) && ABBandedGeneration.RealGenerationInFlight(map)
                && ABBandedGeneration.TryPendingSurfaceRect(map, out CellRect surface, out slot))
            {
                (height, ground) = (surface.Height, surface.minZ / slot);
            }
            else
            {
                return null;
            }
            ABFloorPlants plants = bands.floorPlants ??= new ABFloorPlants(map);
            if (plants.countOf == null)
            {
                plants.Build(slot, height, ground);
            }
            return plants;
        }

        private void Build(int slot, int height, int ground)
        {
            (this.slot, this.height, this.ground) = (slot, height, ground);
            int floors = map.Size.z / slot;
            if (spawners == null || spawners.Count != floors)
            {
                spawners = new List<WildPlantSpawner>(new WildPlantSpawner[floors]);
            }
            biomes = new BiomeDef[floors];
            used = new bool[floors];
            tiles = new Tile[floors];
            countAll = new int[floors];
            countOf = new Dictionary<ThingDef, int>[floors];
            for (int i = 0; i < floors; i++)
            {
                countOf[i] = new Dictionary<ThingDef, int>();
            }
            foreach (Thing plant in map.listerThings.ThingsInGroup(ThingRequestGroup.Plant))
            {
                Count(plant, 1);
            }
        }

        private void Count(Thing plant, int change)
        {
            int band = plant.Position.z / slot;
            countOf[band].TryGetValue(plant.def, out int n);
            countOf[band][plant.def] = n + change;
            if (ThingRequestGroup.NonStumpPlant.Includes(plant.def))
            {
                countAll[band] += change;
            }
        }

        internal static void Changed(Thing plant, Map map, int change)
        {
            ABFloorPlants plants = ABBands.CompOf(map)?.floorPlants;
            if (plants?.countOf != null)
            {
                plants.Count(plant, change);
            }
        }

        private WildPlantSpawner SpawnerFor(ABBandMap bands, int band)
        {
            BiomeDef biome = null;
            if (!ABOrbitRules.InVacuum(map))
            {
                if (band < ground)
                {
                    biome = ABBandEnv.BasementBiomeOf(map, bands);
                }
                else if (ABMod.Settings?.skyBiomeInherit == false)
                {
                    biome = map.BiomeAt(bands.RectOfBand(band).CenterCell);
                }
            }
            if (!used[band] || biomes[band] != biome)
            {
                if (spawners[band] == null || used[band])
                {
                    spawners[band] = new WildPlantSpawner(map);
                }
                used[band] = true;
                biomes[band] = biome;
                tiles[band] = band < ground && biome != null ? ABFloorGenScope.UndergroundTile(map, biome) : null;
            }
            return spawners[band];
        }

        /// <summary>Runs an action with another floor's spawner as the map's.</summary>
        internal static void OnFloor(Map map, ABBandMap bands, int band, Action<WildPlantSpawner> action)
        {
            ABFloorPlants plants = For(map);
            plants.cutRegions.Clear(); // the gaps between floors exist now, so no region is cut
            WildPlantSpawner spawner = plants.SpawnerFor(bands, band);
            WildPlantSpawner groundSpawner = map.wildPlantSpawner;
            map.wildPlantSpawner = spawner;
            swapped = map;
            try
            {
                action(spawner);
            }
            finally
            {
                map.wildPlantSpawner = groundSpawner;
                swapped = null;
            }
        }

        /// <summary>Vanilla ticks the ground's spawner; this ticks the other floors' after it.</summary>
        internal static void TickOtherFloors(Map map)
        {
            ABBandMap bands = ABBands.CompOf(map);
            if (swapped != null || bands == null || !bands.Banded)
            {
                return;
            }
            for (int band = 0; band < bands.bandCount; band++)
            {
                if (band != bands.surfaceBand)
                {
                    OnFloor(map, bands, band, spawner => spawner.WildPlantSpawnerTick());
                }
            }
        }

        /// <summary>The floor whose spawner this is; false on a map with one floor.</summary>
        private static bool TryFloor(WildPlantSpawner spawner, out ABFloorPlants plants, out int band)
        {
            band = 0;
            plants = For(MapOf(spawner));
            if (plants == null)
            {
                return false;
            }
            band = plants.spawners.IndexOf(spawner);
            if (band < 0)
            {
                band = plants.ground;
            }
            return true;
        }

        /// <summary>The biome of the floor being worked on, when it is not the ground's.</summary>
        internal static BiomeDef SwappedBiome(Map map) => ReferenceEquals(map, swapped)
            && TryFloor(map.wildPlantSpawner, out ABFloorPlants plants, out int band) ? plants.biomes[band] : null;

        // ---- What a spawner reads about the map, answered for its floor ----

        private static CellRect WholeMap(Map map, WildPlantSpawner spawner) =>
            TryFloor(spawner, out ABFloorPlants plants, out int band)
                ? new CellRect(0, band * plants.slot, map.Size.x, plants.height) : CellRect.WholeMap(map);

        private static bool InBounds(IntVec3 c, Map map, WildPlantSpawner spawner) => WholeMap(map, spawner).Contains(c);

        private static int Area(Map map, WildPlantSpawner spawner) => WholeMap(map, spawner).Area;

        private static IntVec3 Size(Map map, WildPlantSpawner spawner)
        {
            CellRect rect = WholeMap(map, spawner);
            return new IntVec3(rect.Width, map.Size.y, rect.Height);
        }

        private static IntVec3 RandomCell(MapCellsInRandomOrder cells, int index, WildPlantSpawner spawner)
        {
            if (!TryFloor(spawner, out ABFloorPlants plants, out int band))
            {
                return cells.Get(index);
            }
            Map map = plants.map;
            int cell = plants.Order()[index];
            return new IntVec3(cell % map.Size.x, 0, band * plants.slot + cell / map.Size.x);
        }

        private int[] Order()
        {
            if (order == null)
            {
                order = Enumerable.Range(0, map.Size.x * height).ToArray();
                Rand.PushState(Find.World.info.Seed ^ map.Tile.GetHashCode());
                try
                {
                    order.Shuffle();
                }
                finally
                {
                    Rand.PopState();
                }
            }
            return order;
        }

        private static Tile TileInfo(Map map, WildPlantSpawner spawner) =>
            TryFloor(spawner, out ABFloorPlants plants, out int band) ? plants.tiles[band] ?? map.TileInfo : map.TileInfo;

        private static BiomeDef Biome(Map map, WildPlantSpawner spawner) =>
            TryFloor(spawner, out ABFloorPlants plants, out int band) ? plants.biomes[band] ?? map.Biome : map.Biome;

        private static IEnumerable<BiomeDef> Biomes(Map map, WildPlantSpawner spawner) =>
            TryFloor(spawner, out ABFloorPlants plants, out int band) && plants.biomes[band] != null
                ? new[] { plants.biomes[band] } : map.Biomes;

        private static bool IsMixedBiome(Map map, WildPlantSpawner spawner) => MapGenUtility.IsMixedBiome(map)
            && !(TryFloor(spawner, out ABFloorPlants plants, out int band) && plants.biomes[band] != null);

        private static int CountInGroup(ListerThings lister, ThingRequestGroup group, WildPlantSpawner spawner) =>
            group == ThingRequestGroup.NonStumpPlant && TryFloor(spawner, out ABFloorPlants plants, out int band)
                ? plants.countAll[band] : lister.ThingsInGroup(group).Count;

        private static int CountOfDef(ListerThings lister, ThingDef def, WildPlantSpawner spawner)
        {
            if (!TryFloor(spawner, out ABFloorPlants plants, out int band))
            {
                return lister.ThingsOfDef(def).Count;
            }
            plants.countOf[band].TryGetValue(def, out int count);
            return count;
        }

        // The ground is planted before the gaps between floors exist, so its regions run on into the
        // floors next to it. Those have no plants yet and would make the ground's edges look bare.
        // Counting only the floor's part of a region is from merryck-wb's Astryls/As-above-So-below#10.
        private static bool TryCut(Region region, WildPlantSpawner spawner, out (float desired, int cells) part)
        {
            part = default;
            if (!TryFloor(spawner, out ABFloorPlants plants, out _))
            {
                return false;
            }
            CellRect floor = WholeMap(plants.map, spawner);
            if (region.extentsClose.FullyContainedWithin(floor))
            {
                return false;
            }
            if (!plants.cutRegions.TryGetValue(region, out part))
            {
                foreach (IntVec3 c in region.Cells)
                {
                    if (floor.Contains(c))
                    {
                        part.desired += spawner.GetBaseDesiredPlantsCountAt(c);
                        part.cells++;
                    }
                }
                plants.cutRegions[region] = part;
            }
            return true;
        }

        private static float BaseDesired(Region region, bool allowCache, WildPlantSpawner spawner) =>
            TryCut(region, spawner, out var part) ? part.desired : region.GetBaseDesiredPlantsCount(allowCache);

        private static int CellCount(Region region, WildPlantSpawner spawner) =>
            TryCut(region, spawner, out var part) ? part.cells : region.CellCount;

        // Vanilla also lists a plant in the regions next to its own, so a region wholly on another floor
        // still holds some of this floor's plants. Nothing lies past a map's edge, so none is searched.
        private static void Traverse(IntVec3 start, Map map, RegionEntryPredicate entry, RegionProcessor processor,
            int maxRegions, RegionType types, WildPlantSpawner spawner) =>
            RegionTraverser.BreadthFirstTraverse(start, map,
                (from, to) => entry(from, to) && (!TryCut(to, spawner, out var part) || part.cells > 0),
                processor, maxRegions, types);

        private static readonly Dictionary<MethodInfo, string> Reads = new Dictionary<MethodInfo, string>
        {
            { AccessTools.PropertyGetter(typeof(Map), nameof(Map.Area)), nameof(Area) },
            { AccessTools.PropertyGetter(typeof(Map), nameof(Map.Size)), nameof(Size) },
            { AccessTools.PropertyGetter(typeof(Map), nameof(Map.TileInfo)), nameof(TileInfo) },
            { AccessTools.PropertyGetter(typeof(Map), nameof(Map.Biome)), nameof(Biome) },
            { AccessTools.PropertyGetter(typeof(Map), nameof(Map.Biomes)), nameof(Biomes) },
            { AccessTools.Method(typeof(CellRect), nameof(CellRect.WholeMap)), nameof(WholeMap) },
            { AccessTools.Method(typeof(GenGrid), nameof(GenGrid.InBounds), new[] { typeof(IntVec3), typeof(Map) }), nameof(InBounds) },
            { AccessTools.Method(typeof(MapCellsInRandomOrder), nameof(MapCellsInRandomOrder.Get)), nameof(RandomCell) },
            { AccessTools.Method(typeof(MapGenUtility), nameof(MapGenUtility.IsMixedBiome)), nameof(IsMixedBiome) },
            { AccessTools.Method(typeof(Region), nameof(Region.GetBaseDesiredPlantsCount)), nameof(BaseDesired) },
            { AccessTools.PropertyGetter(typeof(Region), nameof(Region.CellCount)), nameof(CellCount) },
            { AccessTools.Method(typeof(RegionTraverser), nameof(RegionTraverser.BreadthFirstTraverse),
                new[] { typeof(IntVec3), typeof(Map), typeof(RegionEntryPredicate), typeof(RegionProcessor), typeof(int), typeof(RegionType) }), nameof(Traverse) }
        };

        // These return a list of which vanilla only takes the count.
        private static readonly Dictionary<MethodInfo, string> Counts = new Dictionary<MethodInfo, string>
        {
            { AccessTools.Method(typeof(ListerThings), nameof(ListerThings.ThingsInGroup)), nameof(CountInGroup) },
            { AccessTools.Method(typeof(ListerThings), nameof(ListerThings.ThingsOfDef)), nameof(CountOfDef) }
        };

        /// <summary>Points a method's reads of the whole map at the floor of the spawner that
        /// <paramref name="loadSpawner"/> puts on the stack.</summary>
        internal static IEnumerable<CodeInstruction> ReadFloor(IEnumerable<CodeInstruction> instructions,
            MethodBase method, params CodeInstruction[] loadSpawner)
        {
            List<CodeInstruction> code = instructions.ToList();
            int changed = 0;
            for (int i = 0; i < code.Count; i++)
            {
                if (!(code[i].operand is MethodInfo called))
                {
                    continue;
                }
                bool count = Counts.TryGetValue(called, out string name);
                if (count ? !code[i + 1].Calls(AccessTools.PropertyGetter(typeof(List<Thing>), "Count"))
                    : !Reads.TryGetValue(called, out name))
                {
                    continue;
                }
                code[i].opcode = OpCodes.Call;
                code[i].operand = AccessTools.Method(typeof(ABFloorPlants), name);
                if (count)
                {
                    code.RemoveAt(i + 1);
                }
                var load = loadSpawner.Select(x => x.Clone()).ToList();
                load[0].MoveLabelsFrom(code[i]);
                load[0].MoveBlocksFrom(code[i]);
                code.InsertRange(i, load);
                i += load.Count;
                changed++;
            }
            if (changed == 0)
            {
                Log.Warning(ABLog.Tag + " " + method.DeclaringType + "." + method.Name
                    + " no longer reads the map as expected: its plant numbers cover all floors together.");
            }
            return code;
        }
    }

    [HarmonyPatch]
    internal static class Patch_WildPlantSpawner_ABReadFloor
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            Type type = typeof(WildPlantSpawner);
            yield return AccessTools.PropertyGetter(type, nameof(WildPlantSpawner.CurrentPlantDensityFactor));
            yield return AccessTools.PropertyGetter(type, nameof(WildPlantSpawner.CurrentWholeMapNumDesiredPlants));
            yield return AccessTools.PropertyGetter(type, nameof(WildPlantSpawner.CurrentWholeMapNumNonZeroFertilityCells));
            yield return AccessTools.PropertyGetter(type, nameof(WildPlantSpawner.OverrideDensityForFertilityCurve));
            yield return AccessTools.PropertyGetter(type, nameof(WildPlantSpawner.MutatorWildPlants));
            yield return AccessTools.Method(type, "WildPlantSpawnerTickInternal");
            yield return AccessTools.Method(type, "CachePlantCommonalitiesIfShould");
            yield return AccessTools.Method(type, "PlantChoiceWeight");
            yield return AccessTools.Method(type, "SaturatedAt");
            yield return AccessTools.Method(type, "LocalPlantProportionsWeightFactor");
            yield return AccessTools.Method(type, "EnoughLowerOrderPlantsNearby");
            yield return AccessTools.Method(type, nameof(WildPlantSpawner.GetDesiredPlantsCountIn));
            yield return AccessTools.Method(type, "CalculateDistancesToNearbyClusters");
            yield return AccessTools.Method(type, "GetCommonalityOfPlant");
            yield return AccessTools.Method(type, nameof(WildPlantSpawner.GetCommonalityPctOfPlant));
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original) =>
            ABFloorPlants.ReadFloor(instructions, original, new CodeInstruction(OpCodes.Ldarg_0));
    }

    [HarmonyPatch(typeof(WildPlantSpawner), nameof(WildPlantSpawner.WildPlantSpawnerTick))]
    internal static class Patch_WildPlantSpawner_ABTickFloors
    {
        private static void Postfix(Map ___map) => ABFloorPlants.TickOtherFloors(___map);
    }

    [HarmonyPatch(typeof(Plant), nameof(Plant.SpawnSetup))]
    internal static class Patch_Plant_ABCountSpawn
    {
        private static void Postfix(Plant __instance, Map map) => ABFloorPlants.Changed(__instance, map, 1);
    }

    [HarmonyPatch(typeof(Plant), nameof(Plant.DeSpawn))]
    internal static class Patch_Plant_ABCountDeSpawn
    {
        private static void Prefix(Plant __instance)
        {
            if (__instance.Spawned)
            {
                ABFloorPlants.Changed(__instance, __instance.Map, -1);
            }
        }
    }

    // Biomes! Caverns runs its own copy of the spawner's tick on maps whose biome is a cavern.
    [HarmonyPatch]
    internal static class Patch_BiomesCaverns_ABPlantTick
    {
        private static MethodBase TargetMethod() => AccessTools.Method("BiomesCaverns.Utility:CavernPlantSpawnerTick");

        private static bool Prepare() => TargetMethod() != null;

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original) =>
            ABFloorPlants.ReadFloor(instructions, original, new CodeInstruction(OpCodes.Ldarg_0),
                CodeInstruction.LoadField(typeof(Map), nameof(Map.wildPlantSpawner)));
    }

    // It remembers the answer for the map's own biome, so a floor's plant tick is answered here.
    [HarmonyPatch]
    internal static class Patch_BiomesCaverns_ABIsCavern
    {
        private static MethodBase TargetMethod() => AccessTools.Method("BiomesCaverns.Utility:IsCavern");

        private static bool Prepare() => TargetMethod() != null;

        private static readonly Dictionary<BiomeDef, bool> Known = new Dictionary<BiomeDef, bool>();

        private static bool Prefix(Map map, ref bool __result)
        {
            BiomeDef biome = ABFloorPlants.SwappedBiome(map);
            if (biome == null)
            {
                return true;
            }
            if (!Known.TryGetValue(biome, out __result))
            {
                DefModExtension settings = biome.modExtensions?.Find(x => x.GetType().FullName == "BiomesCore.DefModExtensions.BiomesMap");
                __result = settings != null && (bool)AccessTools.Field(settings.GetType(), "isCavern").GetValue(settings);
                Known[biome] = __result;
            }
            return false;
        }
    }
}

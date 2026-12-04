using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>Opts a biome into new basement generation. Settings store the BiomeDef name.</summary>
    public sealed class ABBasementBiomeDef : Def
    {
        public BiomeDef biome;
        public float randomWeight = 1f;
        // ScatterGroup templates supply counts, validators and groups to a fresh vanilla
        // worker. Validators must be read-only and groups must contain floor decorations.
        public GenStepDef formations;
        public GenStepDef additionalFormations;
    }

    internal static class ABBasementBiomes
    {
        internal const string RandomChoice = "Random";
        internal const string NoneChoice = "None";
        internal const string VanillaChoice = "Vanilla";

        private static IEnumerable<ABBasementBiomeDef> Loaded =>
            DefDatabase<ABBasementBiomeDef>.AllDefsListForReading.Where(def => def.biome != null);

        internal static List<ABBasementBiomeDef> Options() => Loaded
            .OrderBy(def => def.defName, StringComparer.Ordinal).ToList();

        internal static ABBasementBiomeDef ProfileFor(BiomeDef biome) =>
            Loaded.FirstOrDefault(def => def.biome == biome);

        internal static bool HasRandomChoice => Loaded.Any(def => def.randomWeight > 0f);
        internal static bool HasAdjustableFormations => Loaded.Any(def => def.formations != null);

        internal static BiomeDef Resolve(Map map, string choice)
        {
            if (choice == NoneChoice || choice == VanillaChoice)
            {
                return null;
            }

            List<ABBasementBiomeDef> options = Options();
            ABBasementBiomeDef forced = choice == RandomChoice
                ? null
                : options.Find(def => def.biome.defName == choice);
            if (forced != null)
            {
                return forced.biome;
            }

            // An unloaded saved choice uses the same fallback as Random. Isolate the
            // single roll from the generator's other streams and the number of floors.
            int seed = Gen.HashCombineInt(Find.World.info.Seed, map.Tile.GetHashCode());
            using (Rand.Block(Gen.HashCombineInt(seed, 1926073189)))
            {
                return options.Where(def => def.randomWeight > 0f)
                    .TryRandomElementByWeight(def => def.randomWeight, out var selected)
                    ? selected.biome
                    : null;
            }
        }
    }
}

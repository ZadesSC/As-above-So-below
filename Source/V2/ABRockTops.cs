using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>Which rock top a terrain is.</summary>
    public enum ABRockTopKind
    {
        MountainTop,
        ThinRockRooftop,
    }

    /// <summary>
    /// The class of the mountain-top and thin rock rooftop terrains, generic and per-rock.
    /// The generic defs (AB_MountainTop, AB_ThinRockRooftop) come from XML and have no rock;
    /// the per-rock defs are generated at startup by <see cref="ABRockTops"/>.
    /// </summary>
    public class ABRockTopTerrainDef : TerrainDef
    {
        public ABRockTopKind topKind;

        /// <summary>The rock this top is made of. Null on the generic defs.</summary>
        public ThingDef rock;
    }

    /// <summary>
    /// Per-rock mountain tops and thin rock rooftops (owner decision, 2026-12-07).
    ///
    /// Each natural rock gets an <c>AB_MountainTop_&lt;rock&gt;</c> and an
    /// <c>AB_ThinRockRooftop_&lt;rock&gt;</c>, like vanilla's per-rock floors. The rock is
    /// chosen once, when the terrain is written (generation or live sync), and never read
    /// again from the floor below. The generic defs stay valid: a cell holding one shows the
    /// map's default rock.
    ///
    /// Compare with the helpers here, never with one def: a per-rock def is a different
    /// object from the generic one.
    /// </summary>
    public static class ABRockTops
    {
        private static readonly Dictionary<ThingDef, ABRockTopTerrainDef> mountainTops =
            new Dictionary<ThingDef, ABRockTopTerrainDef>();

        private static readonly Dictionary<ThingDef, ABRockTopTerrainDef> thinRooftops =
            new Dictionary<ThingDef, ABRockTopTerrainDef>();

        private static Dictionary<TerrainDef, ThingDef> rockOfFloor;

        public static bool IsMountainTop(TerrainDef t)
        {
            return t is ABRockTopTerrainDef r && r.topKind == ABRockTopKind.MountainTop;
        }

        public static bool IsThinRockRooftop(TerrainDef t)
        {
            return t is ABRockTopTerrainDef r && r.topKind == ABRockTopKind.ThinRockRooftop;
        }

        /// <summary>The rock of a per-rock top; null for the generic defs and any other
        /// terrain.</summary>
        public static ThingDef RockOf(TerrainDef t)
        {
            return (t as ABRockTopTerrainDef)?.rock;
        }

        /// <summary>The mountain top for this rock, or the generic one when the rock has
        /// none.</summary>
        public static TerrainDef MountainTopOf(ThingDef rock)
        {
            rock = SourceRock(rock);
            return rock != null && mountainTops.TryGetValue(rock, out ABRockTopTerrainDef d)
                ? d : ABDefOf.AB_MountainTop;
        }

        /// <summary>The thin rock rooftop for this rock, or the generic one when the rock
        /// has none.</summary>
        public static TerrainDef ThinRockRooftopOf(ThingDef rock)
        {
            rock = SourceRock(rock);
            return rock != null && thinRooftops.TryGetValue(rock, out ABRockTopTerrainDef d)
                ? d : ABDefOf.AB_ThinRockRooftop;
        }

        /// <summary>Smoothed rock counts as the rock it was smoothed from.</summary>
        private static ThingDef SourceRock(ThingDef def)
        {
            return def?.building?.unsmoothedThing ?? def;
        }

        /// <summary>A rock that gets per-rock tops: mineable natural rock that is not a
        /// resource rock and has a natural floor (vanilla's Granite_Rough and so on), which
        /// is also what vanilla's stone floor generator covers. Walls that only leave a floor
        /// (Biomes! sand walls) are not natural rock and are left out.</summary>
        public static bool IsTopRock(ThingDef def)
        {
            return def != null && def.mineable && def.building != null && def.building.isNaturalRock
                && !def.building.isResourceRock && def.building.naturalTerrain != null;
        }

        /// <summary>
        /// The rock in the column at <paramref name="below"/> on the floor under the top:
        /// the rock wall there, else the rock that left the floor there (rough, hewn or
        /// smoothed stone), else the first rock wall among the eight cells around it, in
        /// GenAdj.AdjacentCells order. Null when there is none.
        /// </summary>
        public static ThingDef RockBelow(Map map, IntVec3 below)
        {
            if (map == null || !below.InBounds(map))
            {
                return null;
            }
            ThingDef rock = SourceRock(map.edificeGrid[below]?.def);
            if (IsTopRock(rock))
            {
                return rock;
            }
            if (RockOfFloor(map.terrainGrid.TerrainAt(below)) is ThingDef floorRock)
            {
                return floorRock;
            }
            IntVec3[] adj = GenAdj.AdjacentCells;
            for (int i = 0; i < adj.Length; i++)
            {
                IntVec3 n = below + adj[i];
                if (!n.InBounds(map))
                {
                    continue;
                }
                rock = SourceRock(map.edificeGrid[n]?.def);
                if (IsTopRock(rock))
                {
                    return rock;
                }
            }
            return null;
        }

        /// <summary>The rock whose natural, mined or smoothed floor this is; null for any
        /// other terrain.</summary>
        public static ThingDef RockOfFloor(TerrainDef t)
        {
            if (t == null)
            {
                return null;
            }
            if (rockOfFloor == null)
            {
                var map = new Dictionary<TerrainDef, ThingDef>();
                foreach (ThingDef rock in mountainTops.Keys)
                {
                    TerrainDef natural = rock.building.naturalTerrain;
                    TerrainDef leave = rock.building.leaveTerrain;
                    foreach (TerrainDef f in new[] { natural, leave, natural?.smoothedTerrain, leave?.smoothedTerrain })
                    {
                        if (f != null && !map.ContainsKey(f))
                        {
                            map[f] = rock;
                        }
                    }
                }
                rockOfFloor = map;
            }
            return rockOfFloor.TryGetValue(t, out ThingDef r) ? r : null;
        }

        /// <summary>
        /// The rock a generic top shows, and the rock live sync uses when the column below
        /// has none: the tile's first natural rock that has per-rock tops, else Granite.
        /// Cached per map on its band component.
        /// </summary>
        public static ThingDef DefaultRock(Map map)
        {
            ABBandMap bands = ABBands.CompOf(map);
            if (bands?.defaultTopRock != null)
            {
                return bands.defaultTopRock;
            }
            ThingDef found = null;
            try
            {
                if (map != null && map.Tile.Valid)
                {
                    foreach (ThingDef rock in Find.World.NaturalRockTypesIn(map.Tile))
                    {
                        if (mountainTops.ContainsKey(SourceRock(rock)))
                        {
                            found = SourceRock(rock);
                            break;
                        }
                    }
                }
            }
            catch
            {
                // no world tile (a test map): fall through to Granite
            }
            found = found ?? ThingDefOf.Granite;
            if (bands != null)
            {
                bands.defaultTopRock = found;
            }
            return found;
        }

        /// <summary>The rock an open mass cell is drawn with: a per-rock top's rock, a mined
        /// or natural rock floor's rock, else the map's default rock (a generic top).</summary>
        public static ThingDef DrawRock(Map map, TerrainDef t)
        {
            return RockOf(t) ?? RockOfFloor(t) ?? DefaultRock(map);
        }

        /// <summary>Every per-rock def generated this session, for tests and the dev log.</summary>
        public static IEnumerable<TerrainDef> AllPerRockDefs()
        {
            foreach (ABRockTopTerrainDef d in mountainTops.Values)
            {
                yield return d;
            }
            foreach (ABRockTopTerrainDef d in thinRooftops.Values)
            {
                yield return d;
            }
        }

        /// <summary>Build the per-rock defs. Runs from GenerateImpliedDefs_PreResolve, after
        /// vanilla's stone floor generator has set every rock's naturalTerrain and before
        /// references are resolved and short hashes given out.</summary>
        internal static void Generate(bool hotReload)
        {
            mountainTops.Clear();
            thinRooftops.Clear();
            rockOfFloor = null;
            TerrainDef mountainTemplate = DefDatabase<TerrainDef>.GetNamedSilentFail("AB_MountainTop");
            TerrainDef thinTemplate = DefDatabase<TerrainDef>.GetNamedSilentFail("AB_ThinRockRooftop");
            if (mountainTemplate == null || thinTemplate == null)
            {
                Log.Error(ABLog.Tag + " The generic mountain top or thin rock rooftop def is missing; no per-rock tops generated.");
                return;
            }
            List<ThingDef> rocks = new List<ThingDef>();
            foreach (ThingDef def in DefDatabase<ThingDef>.AllDefsListForReading)
            {
                // Smoothed rock walls are not natural rock, so they get no tops of their own.
                if (IsTopRock(def))
                {
                    rocks.Add(def);
                }
            }
            foreach (ThingDef rock in rocks)
            {
                mountainTops[rock] = Make(mountainTemplate, ABRockTopKind.MountainTop, rock,
                    "AB_MountainTop_", "AB_MountainTopRockLabel", "AB_MountainTopRockDesc", hotReload);
                thinRooftops[rock] = Make(thinTemplate, ABRockTopKind.ThinRockRooftop, rock,
                    "AB_ThinRockRooftop_", "AB_ThinRockRooftopRockLabel", "AB_ThinRockRooftopRockDesc", hotReload);
            }
            ABLog.Dev("Per-rock tops: " + rocks.Count + " rock(s), " + (rocks.Count * 2) + " terrain def(s).");
        }

        private static ABRockTopTerrainDef Make(TerrainDef template, ABRockTopKind kind, ThingDef rock,
            string prefix, string labelKey, string descKey, bool hotReload)
        {
            string defName = prefix + rock.defName;
            ABRockTopTerrainDef d = hotReload
                ? DefDatabase<TerrainDef>.GetNamedSilentFail(defName) as ABRockTopTerrainDef ?? new ABRockTopTerrainDef()
                : new ABRockTopTerrainDef();
            d.defName = defName;
            d.topKind = kind;
            d.rock = rock;
            d.label = labelKey.Translate(rock.label).Resolve();
            d.description = descKey.Translate(rock.label).Resolve();
            d.modContentPack = ABMod.ModContent ?? template.modContentPack;
            // Everything else comes from the generic def, after XML patches.
            d.texturePath = template.texturePath;
            d.color = template.color;
            d.edgeType = template.edgeType;
            d.renderPrecedence = template.renderPrecedence;
            d.layerable = template.layerable;
            d.passability = template.passability;
            d.pathCost = template.pathCost;
            d.fertility = template.fertility;
            d.affordances = template.affordances != null ? new List<TerrainAffordanceDef>(template.affordances) : null;
            d.statBases = template.statBases != null ? new List<StatModifier>(template.statBases) : null;
            d.tags = template.tags != null ? new List<string>(template.tags) : null;
            d.modExtensions = template.modExtensions != null ? new List<DefModExtension>(template.modExtensions) : null;
            d.holdSnowOrSand = template.holdSnowOrSand;
            d.natural = template.natural;
            d.categoryType = template.categoryType;
            d.avoidWander = template.avoidWander;
            d.dontRender = template.dontRender;
            d.supportsRock = template.supportsRock;
            d.changeable = template.changeable;
            d.filthAcceptanceMask = template.filthAcceptanceMask;
            d.canBePolluted = template.canBePolluted;
            d.pollutedTexturePath = template.pollutedTexturePath;
            d.pollutionOverlayTexturePath = template.pollutionOverlayTexturePath;
            d.pollutionShaderType = template.pollutionShaderType;
            d.pollutionColor = template.pollutionColor;
            // Pinned to TerrainDef: inferred from the subclass it would land in a database
            // nothing reads.
            DefGenerator.AddImpliedDef<TerrainDef>(d, hotReload);
            return d;
        }
    }

    /// <summary>Patched from the mod's constructor: implied defs are generated before
    /// [StaticConstructorOnStartup] (HarmonyBoot) runs.</summary>
    internal static class ABRockTopsBoot
    {
        internal static void Register()
        {
            try
            {
                new Harmony("astryl.asabovesobelow.rocktops").Patch(
                    AccessTools.Method(typeof(DefGenerator), nameof(DefGenerator.GenerateImpliedDefs_PreResolve)),
                    postfix: new HarmonyMethod(typeof(ABRockTopsBoot), nameof(Postfix)));
            }
            catch (System.Exception e)
            {
                Log.Error(ABLog.Tag + " Could not patch implied defs for per-rock tops: " + e);
            }
        }

        private static void Postfix(bool hotReload)
        {
            ABRockTops.Generate(hotReload);
        }
    }
}

using System.Collections.Generic;
using System.Reflection;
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
    /// again from the floor below. The generic defs stay valid: vanilla draws a cell holding one
    /// as plain grey rough stone, and the cap draws its rim in the map's default rock.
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
        /// The rock the cap draws a generic top's rim in, and the rock live sync uses when the column below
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

        /// <summary>The rock the cap draws a cell's rim in: a per-rock top's rock, a mined or
        /// natural rock floor's rock, else the map's default rock (a generic top).</summary>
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

        /// <summary>Every TerrainDef field of the generic def as it stands after XML patches, so a
        /// patch on the generic def reaches the per-rock ones (the rock's look then replaces
        /// the look fields, <see cref="CopyRockLook"/>). Lists are copied, not shared.
        /// Load state and caches are reset; the caller sets the per-rock identity.
        /// shortHash, index and debugRandomId are reset only on a new def: a def reused on hot
        /// reload keeps them, as vanilla's hot reload does, since nothing assigns them again and
        /// saves key terrain by short hash.</summary>
        private static void CopyFrom(TerrainDef template, ABRockTopTerrainDef d, bool reused)
        {
            ushort shortHash = d.shortHash, index = d.index, debugRandomId = d.debugRandomId;
            for (System.Type t = typeof(TerrainDef); t != null && t != typeof(object); t = t.BaseType)
            {
                foreach (FieldInfo f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (f.IsInitOnly)
                    {
                        continue;
                    }
                    object value = f.GetValue(template);
                    if (value is System.Collections.IList list && value.GetType().IsGenericType
                        && value.GetType().GetGenericTypeDefinition() == typeof(List<>))
                    {
                        value = System.Activator.CreateInstance(value.GetType(), list);
                    }
                    f.SetValue(d, value);
                }
            }
            if (reused)
            {
                d.shortHash = shortHash;
                d.index = index;
                d.debugRandomId = debugRandomId;
            }
            else
            {
                d.shortHash = 0;
                d.index = ushort.MaxValue;
                d.debugRandomId = (ushort)Rand.RangeInclusive(0, 65535);
            }
            d.generated = false;
            d.fileName = null;
            d.blueprintDef = null;
            d.installBlueprintDef = null;
            d.frameDef = null;
            d.graphic = BaseContent.BadGraphic;
            d.graphicPolluted = BaseContent.BadGraphic;
            d.uiIcon = BaseContent.BadTex;
            d.uiIconMaterial = null;
            d.stuffUiIcons = null;
            d.waterDepthMaterial = null;
            d.bridgePropsLoopGraphic = BaseContent.BadGraphic;
            d.bridgePropsRightGraphic = BaseContent.BadGraphic;
            d.spaceBridgePropsLoopGraphic = BaseContent.BadGraphic;
            d.spaceBridgePropsRightGraphic = BaseContent.BadGraphic;
            typeof(BuildableDef).GetField("placeWorkersInstantiatedInt", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(d, null);
            typeof(Def).GetField("cachedLabelCap", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(d, default(TaggedString));
        }

        /// <summary>The rock's rough stone look (owner decision, 2026-12-09): texture, colour or tint
        /// def, custom shader and its parameters, edge fade, render precedence, scatter, paint and
        /// pollution, everything TerrainDef.PostLoad builds the materials from, from its natural floor as
        /// vanilla's stone floor generator or a rock mod set it. Vanilla's terrain layer then
        /// draws the top as that rough stone, fading between rocks and taking snow, sand,
        /// pollution and paint as rough stone does. Everything else (path cost, affordances,
        /// label) stays the generic def's.</summary>
        private static void CopyRockLook(TerrainDef rough, ABRockTopTerrainDef d)
        {
            d.texturePath = rough.texturePath;
            d.color = rough.color;
            d.colorDef = rough.colorDef;
            d.customShader = rough.customShader;
            d.customShaderParameters = rough.customShaderParameters == null ? null
                : new List<ShaderParameter>(rough.customShaderParameters);
            d.edgeType = rough.edgeType;
            d.renderPrecedence = rough.renderPrecedence;
            d.scatterType = rough.scatterType;
            d.isPaintable = rough.isPaintable;
            d.pollutedTexturePath = rough.pollutedTexturePath;
            d.pollutionOverlayTexturePath = rough.pollutionOverlayTexturePath;
            d.pollutionShaderType = rough.pollutionShaderType;
            d.pollutionColor = rough.pollutionColor;
            d.pollutionOverlayScale = rough.pollutionOverlayScale;
            d.pollutionOverlayScrollSpeed = rough.pollutionOverlayScrollSpeed;
            d.pollutionTintColor = rough.pollutionTintColor;
            d.pollutionCloudColor = rough.pollutionCloudColor;
        }

        private static ABRockTopTerrainDef Make(TerrainDef template, ABRockTopKind kind, ThingDef rock,
            string prefix, string labelKey, string descKey, bool hotReload)
        {
            string defName = prefix + rock.defName;
            ABRockTopTerrainDef existing = hotReload
                ? DefDatabase<TerrainDef>.GetNamedSilentFail(defName) as ABRockTopTerrainDef
                : null;
            ABRockTopTerrainDef d = existing ?? new ABRockTopTerrainDef();
            CopyFrom(template, d, existing != null);
            d.defName = defName;
            d.topKind = kind;
            d.rock = rock;
            d.label = labelKey.Translate(rock.label).Resolve();
            d.description = descKey.Translate(rock.label).Resolve();
            d.modContentPack = ABMod.ModContent ?? template.modContentPack;
            CopyRockLook(rock.building.naturalTerrain, d);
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

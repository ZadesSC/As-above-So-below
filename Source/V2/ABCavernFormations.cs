using System;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    internal static class ABCavernFormations
    {
        private static readonly AccessTools.FieldRef<Map, int> GeneratedId =
            AccessTools.FieldRefAccess<Map, int>("generatedId");

        internal static void Scatter(Map map, CellRect rect, ABBasementBiomeDef profile)
        {
            if (profile == null)
            {
                return;
            }

            int seed = Gen.HashCombineInt(Find.World.info.Seed,
                Gen.HashCombineInt(map.Tile.GetHashCode(), rect.minZ));
            using var random = Rand.Block(seed);
            float density = Mathf.Clamp(ABMod.Settings?.cavernFormations ?? 1f, 0f, 2f);
            int repeats = Mathf.FloorToInt(density);
            if (Rand.Chance(density - repeats))
            {
                repeats++;
            }

            // The native group worker advances NextGenSeed while evaluating its candidates.
            // Give each floor its own sequence and restore the map's sequence after decoration.
            int generatedId = GeneratedId(map);
            GeneratedId(map) = Gen.HashCombineInt(generatedId, rect.minZ);
            ABBandScope.Push(map, rect, rejectAir: false);
            try
            {
                RunTemplate(profile.formations, map, repeats);
                RunTemplate(profile.additionalFormations, map, 1);
            }
            finally
            {
                ABBandScope.Pop();
                GeneratedId(map) = generatedId;
            }
        }

        private static void RunTemplate(GenStepDef def, Map map, int repeats)
        {
            if (repeats == 0 || !(def?.genStep is GenStep_ScatterGroup template)
                || template.groups.NullOrEmpty() || template.isJunk
                || template.nearPlayerStart || template.nearMapCenter)
            {
                return;
            }

            // The loaded groups and read-only validators describe the formations. A new
            // vanilla worker has floor-local placement state and no foreign Generate override.
            var worker = new GenStep_ScatterGroup
            {
                def = def,
                groups = template.groups,
                count = template.count,
                countPer10kCellsRange = template.countPer10kCellsRange,
                minSpacing = template.minSpacing,
                spotMustBeStandable = template.spotMustBeStandable,
                minDistToPlayerStart = template.minDistToPlayerStart,
                minDistToPlayerStartPct = template.minDistToPlayerStartPct,
                minEdgeDist = template.minEdgeDist,
                minEdgeDistPct = template.minEdgeDistPct,
                extraNoBuildEdgeDist = template.extraNoBuildEdgeDist,
                validators = template.validators,
                fallbackValidators = template.fallbackValidators,
                allowInWaterBiome = template.allowInWaterBiome,
                allowFoggedPositions = template.allowFoggedPositions,
                allowRoofed = template.allowRoofed,
                onlyOnStartingMap = template.onlyOnStartingMap,
                minPollution = template.minPollution,
                allowMechanoidDatacoreReadOrLost = template.allowMechanoidDatacoreReadOrLost,
                warnOnFail = template.warnOnFail
            };
            try
            {
                for (int i = 0; i < repeats; i++)
                {
                    worker.Generate(map, default);
                }
            }
            catch (Exception e)
            {
                ABLog.Dev("Basement formation " + def.defName + " failed: " + e.Message);
            }
        }
    }
}

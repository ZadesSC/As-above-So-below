using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;

namespace AsAboveSoBelow
{
    // Keep VEF's validation pipeline intact. Only substitute the local distance value
    // and the direct/lean sight block after VEF has accepted the target parameters.
    [HarmonyPatch]
    internal static class Patch_VEFAbility_ABCrossBand
    {
        private static readonly Type AbilityType = AccessTools.TypeByName("VEF.Abilities.Ability");
        private static readonly FieldInfo DefField = Field(AbilityType, "def");
        private static readonly FieldInfo JobField = Field(DefField?.FieldType, "jobDef");
        private static readonly FieldInfo ModesField = Field(DefField?.FieldType, "targetModes");
        private static readonly FieldInfo IndexField = Field(AbilityType, "currentTargetingIndex");
        private static readonly FieldInfo WorldField = Field(DefField?.FieldType, "worldTargeting");
        private static readonly FieldInfo AoEField = Field(AbilityType, "currentAoETargeting");
        private static readonly FieldInfo MinRangeField = Field(DefField?.FieldType, "minRange");
        private static readonly FieldInfo SightField = Field(DefField?.FieldType, "requireLineOfSight");
        private static readonly Type CastDriver = AccessTools.TypeByName("VEF.Abilities.JobDriver_CastAbilityOnce");
        private static HashSet<object> localModes;
        internal static bool GeometryPatched { get; private set; }

        private static FieldInfo Field(Type type, string name) =>
            type == null ? null : AccessTools.Field(type, name);

        internal static MethodInfo AbilityMethod(string name, params Type[] args)
        {
            return AbilityType == null ? null : AccessTools.DeclaredMethod(AbilityType, name, args);
        }

        private static MethodInfo TargetMethod() =>
            AbilityMethod("CanHitTarget", typeof(LocalTargetInfo), typeof(bool));

        private static bool Prepare()
        {
            if (AbilityType == null)
            {
                return false;
            }
            Type mode = ModesField?.FieldType.GetGenericArguments().SingleOrDefault();
            if (TargetMethod() == null || JobField?.FieldType != typeof(JobDef)
                || IndexField?.FieldType != typeof(int) || WorldField?.FieldType != typeof(bool)
                || AoEField?.FieldType != typeof(bool) || MinRangeField?.FieldType != typeof(float)
                || SightField?.FieldType != typeof(bool) || CastDriver == null || mode?.IsEnum != true
                || !typeof(IList).IsAssignableFrom(ModesField.FieldType))
            {
                WarnUnknown();
                return false;
            }
            // VEF runs the manual targeter for None too. Several VPE abilities
            // declare target parameters directly instead of naming a mode.
            string[] names = { "None", "Location", "Thing", "Pawn", "Humanlike" };
            if (names.Any(name => !Enum.IsDefined(mode, name)))
            {
                WarnUnknown();
                return false;
            }
            localModes = new HashSet<object>(names.Select(name => Enum.Parse(mode, name)));
            return true;
        }

        private static void WarnUnknown()
        {
            Log.WarningOnce(ABLog.Tag + " VEF local targeting shape was not recognized. Using VEF targeting.",
                211837812);
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,
            ILGenerator generator)
        {
            List<CodeInstruction> code = instructions.ToList();
            int distance = UniqueCall(code, AccessTools.Method(typeof(IntVec3Utility), nameof(IntVec3Utility.DistanceTo),
                new[] { typeof(IntVec3), typeof(IntVec3) }));
            int getRange = UniqueCall(code, AbilityMethod("GetRangeForPawn"));
            int sight = UniqueCall(code, AccessTools.Method(typeof(GenSight), nameof(GenSight.LineOfSight),
                new[] { typeof(IntVec3), typeof(IntVec3), typeof(Map) }));
            int lean = UniqueCall(code, AccessTools.Method(typeof(ShootLeanUtility),
                nameof(ShootLeanUtility.LeanShootingSourcesFromTo)));
            int sightStart = sight - 9;
            MethodInfo getCell = AccessTools.PropertyGetter(typeof(LocalTargetInfo), nameof(LocalTargetInfo.Cell));
            MethodInfo getPosition = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.Position));
            MethodInfo getMap = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.Map));
            FieldInfo pawn = Field(AbilityType, "pawn");

            // Match the strict range comparisons and the entire flow the sight preamble skips.
            if (distance < 1 || getRange != distance + 8 || sightStart <= getRange + 7
                || lean != sight + 16 || lean + 10 >= code.Count
                || code[distance + 1].opcode != OpCodes.Stloc_1
                || code[getRange - 2].opcode != OpCodes.Ldloc_1
                || code[getRange - 1].opcode != OpCodes.Ldarg_0
                || code[getRange + 1].opcode != OpCodes.Bge_Un
                || code[getRange + 2].opcode != OpCodes.Ldloc_1
                || code[getRange + 3].opcode != OpCodes.Ldarg_0
                || !code[getRange + 4].LoadsField(DefField)
                || !code[getRange + 5].LoadsField(MinRangeField)
                || code[getRange + 6].opcode != OpCodes.Ble_Un
                || !BranchesTo(code[getRange + 1], code[lean + 9])
                || !BranchesTo(code[getRange + 6], code[lean + 9])
                || code[lean + 9].opcode != OpCodes.Ldc_I4_0
                || code[lean + 10].opcode != OpCodes.Ret
                || code[sightStart - 4].opcode != OpCodes.Ldarg_2
                || code[sightStart - 3].opcode != OpCodes.Brtrue_S
                || !BranchesTo(code[sightStart - 3], code[sightStart])
                || code[sightStart - 2].opcode != OpCodes.Ldc_I4_1
                || code[sightStart - 1].opcode != OpCodes.Ret
                || code[sightStart].opcode != OpCodes.Ldarg_0
                || !code[sightStart + 1].LoadsField(pawn)
                || !code[sightStart + 2].Calls(getPosition)
                || !code[sightStart + 5].Calls(getCell)
                || code[sightStart + 6].opcode != OpCodes.Ldarg_0
                || !code[sightStart + 7].LoadsField(pawn)
                || !code[sightStart + 8].Calls(getMap)
                || code[getRange + 1].labels.Count != 0 || code[getRange + 1].blocks.Count != 0
                || !MatchesSightFlow(code, sightStart, sight, lean))
            {
                GeometryPatched = false;
                WarnUnknown();
                return code;
            }

            LocalBuilder max = generator.DeclareLocal(typeof(float));
            LocalBuilder visible = generator.DeclareLocal(typeof(bool));
            Label nativeSight = generator.DefineLabel();
            var sightPreamble = new CodeInstruction(OpCodes.Ldarg_0);
            sightPreamble.labels.AddRange(code[sightStart].labels);
            code[sightStart].labels.Clear();
            code[sightStart].labels.Add(nativeSight);
            code.InsertRange(sightStart, new[]
            {
                sightPreamble,
                new CodeInstruction(OpCodes.Ldarg_1),
                new CodeInstruction(OpCodes.Ldloc, max),
                new CodeInstruction(OpCodes.Ldloca, visible),
                CodeInstruction.Call(typeof(Patch_VEFAbility_ABCrossBand), nameof(TrySight)),
                new CodeInstruction(OpCodes.Brfalse, nativeSight),
                new CodeInstruction(OpCodes.Ldloc, visible),
                new CodeInstruction(OpCodes.Ret)
            });

            // Keep the virtual GetRangeForPawn call and its value on both paths. Update
            // the distance local so the existing minimum uses the same metric.
            code.InsertRange(getRange + 1, new[]
            {
                new CodeInstruction(OpCodes.Stloc, max),
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldarg_1),
                new CodeInstruction(OpCodes.Ldloc, max),
                CodeInstruction.Call(typeof(Patch_VEFAbility_ABCrossBand), nameof(LocalDistance)),
                new CodeInstruction(OpCodes.Dup),
                new CodeInstruction(OpCodes.Stloc_1),
                new CodeInstruction(OpCodes.Ldloc, max)
            });
            GeometryPatched = true;
            return code;
        }

        private static bool MatchesSightFlow(List<CodeInstruction> code, int start, int sight, int lean)
        {
            int leanStart = sight + 4;
            int reject = lean + 9;
            if (code[start + 3].opcode != OpCodes.Ldloc_0
                || code[start + 4].opcode != OpCodes.Ldflda
                || code[sight + 1].opcode != OpCodes.Brfalse_S
                || !BranchesTo(code[sight + 1], code[leanStart])
                || code[sight + 2].opcode != OpCodes.Ldc_I4_1
                || code[sight + 3].opcode != OpCodes.Ret
                || code[leanStart].opcode != OpCodes.Newobj
                || code[leanStart + 1].opcode != OpCodes.Stloc_S
                || code[lean - 1].opcode != OpCodes.Ldloc_S
                || code[lean + 1].opcode != OpCodes.Ldloc_S
                || code[lean + 2].opcode != OpCodes.Ldloc_0
                || code[lean + 3].opcode != OpCodes.Ldftn
                || code[lean + 4].opcode != OpCodes.Newobj
                || code[lean + 5].opcode != OpCodes.Call
                || !MatchesLeanMethods(code[start + 4].operand, code[lean + 3].operand, code[lean + 5].operand)
                || code[lean + 6].opcode != OpCodes.Brfalse_S
                || !BranchesTo(code[lean + 6], code[reject])
                || code[lean + 7].opcode != OpCodes.Ldc_I4_1
                || code[lean + 8].opcode != OpCodes.Ret)
            {
                return false;
            }

            // Direct sight and the lean search load the same position, target cell and map.
            for (int i = 0; i < sight - start; i++)
            {
                CodeInstruction direct = code[start + i];
                CodeInstruction fromLean = code[leanStart + 2 + i];
                if (fromLean.opcode != direct.opcode || !Equals(fromLean.operand, direct.operand))
                {
                    return false;
                }
            }

            // Only sightCheck can enter direct sight and only direct failure can enter lean.
            for (int i = start; i < reject; i++)
            {
                if (code[i].blocks.Count != 0
                    || (i != start && i != leanStart && code[i].labels.Count != 0))
                {
                    return false;
                }
            }
            return HasOnlyEntry(code, start, start - 3) && HasOnlyEntry(code, leanStart, sight + 1);
        }

        private static bool MatchesLeanMethods(object targetField, object predicate, object aggregate)
        {
            if (!(targetField is FieldInfo field) || field.DeclaringType?.DeclaringType != AbilityType
                || field.Name != "target" || field.FieldType != typeof(LocalTargetInfo)
                || !(predicate is MethodInfo predicateMethod) || predicateMethod.IsStatic
                || predicateMethod.ReturnType != typeof(bool)
                || !Equals(predicateMethod, AccessTools.DeclaredMethod(field.DeclaringType,
                    "<CanHitTarget>b__0", new[] { typeof(IntVec3) }))
                || !(aggregate is MethodInfo any) || any.DeclaringType != typeof(GenCollection)
                || any.Name != nameof(GenCollection.Any) || !any.IsStatic
                || any.ReturnType != typeof(bool) || !any.IsGenericMethod
                || !any.GetGenericArguments().SequenceEqual(new[] { typeof(IntVec3) }))
            {
                return false;
            }

            ParameterInfo[] parameters = any.GetParameters();
            return parameters.Length == 2 && parameters[0].ParameterType == typeof(List<IntVec3>)
                && parameters[1].ParameterType == typeof(Predicate<IntVec3>);
        }

        private static bool HasOnlyEntry(List<CodeInstruction> code, int start, int branch)
        {
            if (code[start].labels.Count != 1)
            {
                return false;
            }

            Label label = code[start].labels[0];
            for (int i = 0; i < code.Count; i++)
            {
                if (i != branch && (BranchesTo(code[i], code[start])
                    || (code[i].operand is Label[] targets && targets.Contains(label))))
                {
                    return false;
                }
            }
            return true;
        }

        private static bool BranchesTo(CodeInstruction branch, CodeInstruction destination) =>
            branch.operand is Label label && destination.labels.Contains(label);

        internal static int UniqueCall(List<CodeInstruction> code, MethodInfo method)
        {
            if (method == null)
            {
                return -1;
            }
            int first = code.FindIndex(instruction => instruction.Calls(method));
            return first == code.FindLastIndex(instruction => instruction.Calls(method)) ? first : -1;
        }

        private static float LocalDistance(float distance, ITargetingSource source,
            LocalTargetInfo target, float range)
        {
            if (TryCrossBand(source, target, range, out Pawn caster, out ABBandMap bands))
            {
                return ABShaft.CrossBandDistance(bands, caster.Position, target.Cell);
            }
            return distance;
        }

        private static bool TrySight(ITargetingSource source, LocalTargetInfo target,
            float range, out bool visible)
        {
            visible = false;
            if (!TryCrossBand(source, target, range, out Pawn caster, out _))
            {
                return false;
            }
            visible = HasSight(caster.Map, caster.Position, target.Cell);
            return true;
        }

        private static bool TryCrossBand(ITargetingSource source, LocalTargetInfo target,
            float range, out Pawn caster, out ABBandMap bands)
        {
            caster = source.CasterPawn;
            bands = null;
            return target.IsValid && caster != null && caster.Spawned
                && (!target.HasThing || target.Thing.MapHeld == caster.Map)
                && ABCombatAbilities.DifferentBands(caster.Map, caster.Position, target.Cell, out bands)
                && !bands.InGutter(caster.Position) && !bands.InGutter(target.Cell)
                && TryLocalDef(source, range, out _);
        }

        private static bool TryLocalDef(ITargetingSource source, float range, out object def)
        {
            def = DefField.GetValue(source);
            if (!(range > 1.5f) || def == null || (bool)WorldField.GetValue(def)
                || (bool)AoEField.GetValue(source))
            {
                return false;
            }

            JobDef job = (JobDef)JobField.GetValue(def);
            int index = Math.Max(0, (int)IndexField.GetValue(source));
            return (job == null || job.driverClass == CastDriver)
                && ModesField.GetValue(def) is IList modes && index < modes.Count
                && localModes.Contains(modes[index]);
        }

        internal static bool HasSight(Map map, IntVec3 origin, IntVec3 target)
        {
            // Use the physical straight ray. The strict range check is independent of
            // sight, so toggling sight never changes the distance budget.
            return ABShaft.TrySolve(map, origin, target, float.MaxValue, 0f, false, out _);
        }

        internal static void DrawRange(IntVec3 origin, float range, Color color,
            Func<IntVec3, bool> predicate, ITargetingSource source)
        {
            Map map = source.CasterPawn?.Map;
            ABBandMap bands = map != null ? ABBands.CompOf(map) : null;
            if (!GeometryPatched || predicate != null || !ABCombatV2.Enabled
                || !ABGuard.On(ABGuard.Rendering) || Find.CurrentMap != map
                || bands == null || !bands.Banded || !origin.InBounds(map) || bands.InGutter(origin)
                || !TryLocalDef(source, range, out object def))
            {
                GenDraw.DrawRadiusRing(origin, range, color, predicate);
                return;
            }

            int viewBand = ABBandView.CurrentBand(map);
            int casterBand = bands.BandOf(origin);
            float min = (float)MinRangeField.GetValue(def);
            bool sight = (bool)SightField.GetValue(def);
            GenDraw.DrawRadiusRing(bands.Translate(origin, viewBand), range, color, cell =>
            {
                if (!ABCombatAbilities.TryPreviewCell(map, bands, cell, out IntVec3 visible))
                {
                    return false;
                }
                if (bands.BandOf(visible) == casterBand)
                {
                    return true;
                }

                // The ring previews geometry. Native target parameters and extensions
                // still decide whether the thing or cell under the cursor can be cast on.
                float distance = ABShaft.CrossBandDistance(bands, origin, visible);
                return distance < range && distance > min
                    && (!sight || HasSight(map, origin, visible));
            });
        }
    }

    [HarmonyPatch]
    internal static class Patch_VPETransmutation_ABSight
    {
        private static readonly MethodInfo NativeSight = AccessTools.Method(typeof(GenSight),
            nameof(GenSight.LineOfSight), new[] { typeof(IntVec3), typeof(IntVec3), typeof(Map),
                typeof(bool), typeof(Func<IntVec3, bool>), typeof(int), typeof(int) });

        private static MethodInfo TargetMethod()
        {
            Type type = AccessTools.TypeByName("VanillaPsycastsExpanded.Harmonist.Ability_TransmuteItem");
            return type == null ? null : AccessTools.DeclaredMethod(type, "CanHitTarget",
                new[] { typeof(LocalTargetInfo) });
        }

        private static bool Prepare() => TargetMethod() != null && NativeSight != null;

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> code = instructions.ToList();
            int sight = Patch_VEFAbility_ABCrossBand.UniqueCall(code, NativeSight);
            if (sight >= 0 && code[sight].labels.Count == 0 && code[sight].blocks.Count == 0)
            {
                // Change this ability's sight check only. VPE still owns its item
                // checks, including the subsequent value and item exclusions.
                code[sight].operand = AccessTools.Method(typeof(Patch_VPETransmutation_ABSight), nameof(LineOfSight));
                code.Insert(sight, new CodeInstruction(OpCodes.Ldarg_1));
            }
            return code;
        }

        private static bool LineOfSight(IntVec3 origin, IntVec3 target, Map map, bool skipFirstCell,
            Func<IntVec3, bool> validator, int startOffset, int endOffset, LocalTargetInfo selected)
        {
            if (skipFirstCell && validator == null && startOffset == 0 && endOffset == 0
                && selected.HasThing && selected.Thing.MapHeld == map
                && ABCombatAbilities.DifferentBands(map, origin, target, out ABBandMap bands))
            {
                return !bands.InGutter(origin) && !bands.InGutter(target)
                    && Patch_VEFAbility_ABCrossBand.HasSight(map, origin, target);
            }
            return GenSight.LineOfSight(origin, target, map, skipFirstCell, validator, startOffset, endOffset);
        }
    }

    [HarmonyPatch]
    internal static class Patch_VEFAbility_ABAreaTargets
    {
        private static MethodInfo TargetMethod() => Patch_VEFAbility_ABCrossBand.AbilityMethod("GetTargetsAround",
            typeof(IntVec3), typeof(TargetingParameters), typeof(bool));

        private static bool Prepare() => TargetMethod()?.ReturnType == typeof(IEnumerable<GlobalTargetInfo>);

        private static void Postfix(ITargetingSource __instance, IntVec3 cell,
            ref IEnumerable<GlobalTargetInfo> __result)
        {
            Map map = __instance.CasterPawn?.Map;
            if (ABCombatAbilities.TryEffectFloor(map, cell, out CellRect floor))
            {
                __result = __result.Where(candidate => candidate.Map == map
                    && floor.Contains(candidate.Cell));
            }
        }
    }

    [HarmonyPatch]
    internal static class Patch_VEFTesla_ABBounceFloor
    {
        private static readonly MethodInfo NativeSearch = AccessTools.Method(typeof(GenRadial),
            nameof(GenRadial.RadialDistinctThingsAround),
            new[] { typeof(IntVec3), typeof(Map), typeof(float), typeof(bool) });

        private static MethodInfo TargetMethod()
        {
            Type tesla = AccessTools.TypeByName("VEF.Weapons.TeslaProjectile");
            return tesla == null ? null : AccessTools.DeclaredMethod(tesla, "NextTarget", new[] { typeof(Thing) });
        }

        private static bool Prepare() => TargetMethod()?.ReturnType == typeof(Thing) && NativeSearch != null;

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> code = instructions.ToList();
            int search = Patch_VEFAbility_ABCrossBand.UniqueCall(code, NativeSearch);
            if (search >= 0 && code[search].labels.Count == 0 && code[search].blocks.Count == 0)
            {
                code[search].operand = AccessTools.Method(typeof(Patch_VEFTesla_ABBounceFloor), nameof(BounceCandidates));
                code.Insert(search, new CodeInstruction(OpCodes.Ldarg_0));
            }
            return code;
        }

        private static IEnumerable<Thing> BounceCandidates(IntVec3 center, Map map, float radius,
            bool useCenter, Projectile projectile)
        {
            IEnumerable<Thing> candidates = GenRadial.RadialDistinctThingsAround(center, map, radius, useCenter);
            return projectile.def.defName == "VPE_ChainBolt"
                && ABCombatAbilities.TryEffectFloor(map, center, out CellRect floor)
                ? candidates.Where(candidate => floor.Contains(candidate.PositionHeld))
                : candidates;
        }
    }

    [HarmonyPatch]
    internal static class Patch_VPEKillskip_ABFollowupFloor
    {
        private static readonly MethodInfo NativeSearch =
            AccessTools.Method(typeof(AttackTargetFinder), nameof(AttackTargetFinder.BestAttackTarget),
                new[] { typeof(IAttackTargetSearcher), typeof(TargetScanFlags), typeof(Predicate<Thing>),
                    typeof(float), typeof(float), typeof(IntVec3), typeof(float),
                    typeof(bool), typeof(bool), typeof(bool), typeof(bool) });

        private static MethodInfo TargetMethod()
        {
            Type type = AccessTools.TypeByName("VanillaPsycastsExpanded.Ability_Killskip");
            return type == null ? null : AccessTools.DeclaredMethod(type, "FindAttackTarget", Type.EmptyTypes);
        }

        private static bool Prepare() => TargetMethod()?.ReturnType == typeof(Pawn) && NativeSearch != null;

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> code = instructions.ToList();
            int search = Patch_VEFAbility_ABCrossBand.UniqueCall(code, NativeSearch);
            if (search >= 0)
            {
                code[search].operand = AccessTools.Method(typeof(Patch_VPEKillskip_ABFollowupFloor), nameof(FindOnArrivalFloor));
            }
            return code;
        }

        private static IAttackTarget FindOnArrivalFloor(IAttackTargetSearcher searcher, TargetScanFlags flags,
            Predicate<Thing> validator, float minDist, float maxDist, IntVec3 locus,
            float maxTravelRadiusFromLocus, bool canBashDoors, bool canTakeTargetsCloserThanEffectiveMinRange,
            bool canBashFences, bool onlyRanged)
        {
            Thing caster = searcher.Thing;
            Predicate<Thing> local = validator;
            if (ABCombatAbilities.TryEffectFloor(caster.Map, caster.Position, out CellRect floor))
            {
                local = target => floor.Contains(target.PositionHeld) && (validator == null || validator(target));
            }
            return AttackTargetFinder.BestAttackTarget(searcher, flags, local, minDist, maxDist, locus,
                maxTravelRadiusFromLocus, canBashDoors, canTakeTargetsCloserThanEffectiveMinRange,
                canBashFences, onlyRanged);
        }
    }

    [HarmonyPatch]
    internal static class Patch_VEFAbility_ABPreview
    {
        private static MethodInfo TargetMethod() =>
            Patch_VEFAbility_ABCrossBand.AbilityMethod("DrawHighlight", typeof(LocalTargetInfo));

        private static bool Prepare() => TargetMethod() != null;

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> code = instructions.ToList();
            MethodInfo draw = AccessTools.Method(typeof(GenDraw), nameof(GenDraw.DrawRadiusRing),
                new[] { typeof(IntVec3), typeof(float), typeof(Color), typeof(Func<IntVec3, bool>) });
            int ring = code.FindIndex(instruction => instruction.Calls(draw));
            if (ring > 1 && code.Count(instruction => instruction.Calls(draw)) == 3
                && code[ring - 1].opcode == OpCodes.Ldnull
                && code[ring - 2].opcode == OpCodes.Ldfld
                && code[ring - 2].operand is FieldInfo color && color.Name == "rangeRingColor"
                && code[ring].labels.Count == 0 && code[ring].blocks.Count == 0)
            {
                code[ring] = CodeInstruction.Call(typeof(Patch_VEFAbility_ABCrossBand),
                    nameof(Patch_VEFAbility_ABCrossBand.DrawRange));
                code.Insert(ring, new CodeInstruction(OpCodes.Ldarg_0));
            }
            return code;
        }
    }
}

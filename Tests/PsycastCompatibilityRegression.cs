// Include this source in the RWTF Royalty and VEF psycast adapters and invoke the
// corresponding check once the banded fixture and its caster are available.
namespace AsAboveSoBelow.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Reflection;
    using System.Reflection.Emit;
    using HarmonyLib;
    using RimWorld;
    using RimWorld.Planet;
    using Rwtf;
    using Verse;

    internal static class PsycastCompatibilityRegression
    {
        private sealed class DestinationProbe : CompAbilityEffect_WithDest
        {
        }

        private static bool ranNativeDestination;

        private static void RecordDestination(bool __runOriginal)
        {
            ranNativeDestination = __runOriginal;
        }

        internal static void CheckRoyalty(Context c, Ability ability,
            IntVec3 lower, IntVec3 upper)
        {
            Map map = ability.pawn.Map;
            var bands = ABBands.CompOf(map);
            c.Check("fixture endpoints lie in different bands and outside gutters",
                bands.Banded && bands.BandOf(lower) != bands.BandOf(upper)
                && !bands.InGutter(lower) && !bands.InGutter(upper));

            var selector = new DestinationProbe { parent = ability };
            selector.Initialize(new CompProperties_EffectWithDest
            {
                range = 20f,
                requiresLineOfSight = false
            });
            var native = AccessTools.DeclaredMethod(typeof(CompAbilityEffect_WithDest),
                nameof(CompAbilityEffect_WithDest.CanHitTarget));
            var observer = AccessTools.DeclaredMethod(typeof(PsycastCompatibilityRegression),
                nameof(RecordDestination));
            var harmony = new Harmony("aasb.tests.foreign-destination");
            harmony.Patch(native, postfix: new HarmonyMethod(observer));
            try
            {
                selector.SetTarget(lower);
                ranNativeDestination = false;
                c.Check("same-map cross-band cells use the compatibility range",
                    selector.CanHitTarget(upper) && !ranNativeDestination);

                int tile = Enumerable.Range(0, Find.WorldGrid.TilesCount).First(index => Find.WorldGrid[index].PrimaryBiome == map.Biome
                        && !Find.WorldObjects.AnyMapParentAt(index));
                var parent = (MapParent)WorldObjectMaker.MakeWorldObject(
                    WorldObjectDefOf.Settlement);
                parent.Tile = tile;
                parent.SetFaction(Faction.OfPlayer);
                Find.WorldObjects.Add(parent);
                var settings = ABMod.Settings;
                bool multiLevel = settings.multiLevel;
                try
                {
                    settings.multiLevel = false;
                    Map foreignMap = MapGenerator.GenerateMap(map.Size, parent, parent.MapGeneratorDef);
                    settings.multiLevel = multiLevel;
                    var foreignThing = ThingMaker.MakeThing(ThingDefOf.Steel);
                    GenSpawn.Spawn(foreignThing, lower, foreignMap);
                    c.Check("foreign thing uses the lower coordinate on a different map",
                        foreignThing.MapHeld == foreignMap && foreignMap != map && foreignThing.Position == lower);

                    selector.SetTarget(foreignThing);
                    ranNativeDestination = false;
                    c.Check("foreign selected thing runs vanilla and falls outside its flat range",
                        !selector.CanHitTarget(upper) && ranNativeDestination);

                    selector.SetTarget(upper);
                    ranNativeDestination = false;
                    c.Check("foreign destination thing runs vanilla and falls outside its flat range",
                        !selector.CanHitTarget(foreignThing) && ranNativeDestination);
                }
                finally
                {
                    settings.multiLevel = multiLevel;
                    if (parent.HasMap)
                    {
                        foreach (var pawn in parent.Map.mapPawns.AllPawnsSpawned.ToArray())
                        {
                            pawn.DeSpawn();
                            Find.WorldPawns.PassToWorld(pawn, PawnDiscardDecideMode.KeepForever);
                        }
                        Current.Game.DeinitAndRemoveMap(parent.Map, false);
                    }
                    if (parent.Spawned)
                    {
                        parent.Destroy();
                    }
                    Current.Game.CurrentMap = map;
                }
            }
            finally
            {
                harmony.Unpatch(native, observer);
            }
        }

        internal static void CheckVef(Context c)
        {
            var patchType = c.OptionalType("AsAboveSoBelow.Patch_VEFAbility_ABCrossBand");
            var transpiler = AccessTools.DeclaredMethod(patchType, "Transpiler");
            var armed = AccessTools.DeclaredProperty(patchType, "GeometryPatched");
            var original = AccessTools.DeclaredMethod(c.OptionalType("VEF.Abilities.Ability"),
                "CanHitTarget", new[] { typeof(LocalTargetInfo), typeof(bool) });
            var los = AccessTools.Method(typeof(GenSight), nameof(GenSight.LineOfSight),
                new[] { typeof(IntVec3), typeof(IntVec3), typeof(Map) });
            var lean = AccessTools.Method(typeof(ShootLeanUtility),
                nameof(ShootLeanUtility.LeanShootingSourcesFromTo));
            var instructions = PatchProcessor.GetOriginalInstructions(original, out var generator);
            int directBranch = instructions.FindIndex(instruction => instruction.Calls(los)) + 1;
            int leanBranch = instructions.FindIndex(instruction => instruction.Calls(lean)) + 6;
            var healthy = PatchProcessor.GetCurrentInstructions(original);
            c.Check("installed VEF patch emits range and sight helpers and arms the preview",
                (bool)armed.GetValue(null) && EmitsGeometry(healthy, patchType));
            c.Check("native direct failure enters lean and lean failure branches to rejection",
                instructions[directBranch].opcode == OpCodes.Brfalse_S
                && instructions[directBranch + 3].labels.Contains((Label)instructions[directBranch].operand)
                && instructions[leanBranch].opcode == OpCodes.Brfalse_S
                && instructions[leanBranch + 3].labels.Contains((Label)instructions[leanBranch].operand));

            // Model an earlier transpiler that disables leaning by changing only the destination.
            instructions[directBranch].operand = instructions[leanBranch].operand;
            var incoming = instructions.Select(instruction => new CodeInstruction(instruction)).ToArray();
            try
            {
                var output = (IEnumerable<CodeInstruction>)transpiler.Invoke(
                    null, new object[] { instructions, generator });
                c.Check("branch destination veto disarms geometry and emits no geometry calls",
                    !(bool)armed.GetValue(null) && !EmitsGeometry(output, patchType));
                c.Check("branch destination veto preserves the incoming IL including its labels",
                    incoming.Select(instruction => instruction.ToString())
                        .SequenceEqual(output.Select(instruction => instruction.ToString())));
            }
            finally
            {
                var native = PatchProcessor.GetOriginalInstructions(original, out var nativeGenerator);
                transpiler.Invoke(null, new object[] { native, nativeGenerator });
            }
        }

        private static bool EmitsGeometry(IEnumerable<CodeInstruction> code,
            Type patchType)
        {
            return code.Any(instruction =>
                instruction.operand is MethodInfo method && method.DeclaringType == patchType);
        }
    }
}

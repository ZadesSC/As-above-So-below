using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace AsAboveSoBelow;

/// <summary>
/// The optional "animals can't use ladders" rule (issue #77). Off by default, and then nothing here is patched.
///
/// Denied is the one rule. Region.Allows asks it for reachability, ABNativePortals for routes and crossings. A pawn
/// leading animals on ropes is denied too, just as vanilla makes a handler avoid the fences their animals can't pass
/// (Pawn.ShouldAvoidFences).
///
/// It is all or nothing: if any patch fails, or another mod has removed one by the time a game starts, the whole rule
/// is off.
/// </summary>
internal static class ABLadderAccess
{
    private const string HarmonyId = "astryl.asabovesobelow.ladders";

    private static readonly MethodInfo Allows = AccessTools.Method(typeof(Region), nameof(Region.Allows));
    private static readonly MethodInfo CanReach = AccessTools.Method(typeof(Reachability), nameof(Reachability.CanReach),
        new[] { typeof(IntVec3), typeof(LocalTargetInfo), typeof(PathEndMode), typeof(TraverseParms) });

    private static readonly List<MethodBase> Patched = new();

    private static bool active;

    // The handler whose route is being checked before the rope is on.
    private static Pawn aboutToLead;

    internal static bool Denied(Building_Door door, Pawn pawn) =>
        active && pawn != null && door is Building_ABStairs2 { IsLadder: true }
        && (pawn.RaceProps.Animal || pawn == aboutToLead || pawn.roping?.Ropees.Count > 0);

    /// <summary>Runs at startup, so a changed setting needs a restart.</summary>
    internal static void Install()
    {
        if (ABMod.Settings?.blockAnimalLadders != true)
            return;
        var harmony = new Harmony(HarmonyId);
        try
        {
            Patch(Allows, nameof(Region.Allows), nameof(CheckLadderFirst));
            foreach ((Type type, string name) in new[]
            {
                (typeof(AnimalPenUtility), "CheckUseAndReach"),
                (typeof(AnimalPenUtility), nameof(AnimalPenUtility.GetHitchingPostAnimalShouldBeTakenTo)),
                (typeof(GatherAnimalsAndSlavesForCaravanUtility),
                    nameof(GatherAnimalsAndSlavesForCaravanUtility.CanRoperTakeAnimalToDest)),
            })
                Patch(AccessTools.Method(type, name), name, nameof(CheckRouteForAnimal));
            active = true;
        }
        catch (Exception exception)
        {
            TurnOff("could not be installed", exception);
            return;
        }
        LongEventHandler.ExecuteWhenFinished(Verify);

        void Patch(MethodBase method, string name, string transpiler)
        {
            harmony.Patch(method ?? throw new MissingMethodException(name),
                transpiler: new HarmonyMethod(typeof(ABLadderAccess), transpiler));
            Patched.Add(method);
        }
    }

    /// <summary>Called once startup is done and again for each game, as other mods may patch late.</summary>
    internal static void Verify()
    {
        if (!active)
            return;
        MethodBase missing = Patched.Find(method =>
            Harmony.GetPatchInfo(method)?.Transpilers.Any(patch => patch.owner == HarmonyId) != true);
        if (missing != null)
            TurnOff("was removed from " + missing.Name + " by another mod", null);
    }

    private static void TurnOff(string what, Exception exception)
    {
        active = false;
        string others = string.Join(", ", (Allows == null ? null : Harmony.GetPatchInfo(Allows))?.Owners
            .Where(owner => owner != HarmonyId) ?? Enumerable.Empty<string>());
        string cleanup = null;
        try
        {
            new Harmony(HarmonyId).UnpatchAll(HarmonyId);
        }
        catch (Exception failure)
        {
            cleanup = "\nRemoving its patches also failed: " + failure;
        }
        if (Current.Game != null)
            ReachabilityUtility.ClearCache();
        Log.Error(ABLog.Tag + " Animals can still use ladders: the patch that stops them " + what
            + ". Other mods patching Region.Allows: " + (others.Length == 0 ? "none" : others) + "."
            + (exception == null ? "" : "\n" + exception) + cleanup);
    }

    /// <summary>Region.Allows is called very often, so a region without a door pays only for the field load and the
    /// branch. Nothing of the original is changed: other mods' transpilers look for instructions in it.</summary>
    private static IEnumerable<CodeInstruction> CheckLadderFirst(IEnumerable<CodeInstruction> instructions,
        ILGenerator generator)
    {
        List<CodeInstruction> original = instructions.ToList();
        Label start = generator.DefineLabel();
        original[0].labels.Add(start);
        FieldInfo door = AccessTools.Field(typeof(Region), nameof(Region.door));
        return new[]
        {
            new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Ldfld, door),
            new CodeInstruction(OpCodes.Brfalse, start),
            new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Ldfld, door),
            new CodeInstruction(OpCodes.Ldarg_1),
            new CodeInstruction(OpCodes.Ldfld, AccessTools.Field(typeof(TraverseParms), nameof(TraverseParms.pawn))),
            new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(ABLadderAccess), nameof(Denied))),
            new CodeInstruction(OpCodes.Brfalse, start),
            new CodeInstruction(OpCodes.Ldc_I4_0),
            new CodeInstruction(OpCodes.Ret),
        }.Concat(original);
    }

    /// <summary>Vanilla asks whether a place can be reached from the animal with the handler's permissions, or with no
    /// pawn at all. Both would offer a ladder the animal can't climb.</summary>
    private static IEnumerable<CodeInstruction> CheckRouteForAnimal(IEnumerable<CodeInstruction> instructions,
        MethodBase original)
    {
        int animal = Array.FindIndex(original.GetParameters(), parameter => parameter.Name == "animal");
        List<CodeInstruction> code = instructions.ToList();
        int call = code.FindIndex(instruction => instruction.Calls(CanReach));
        if (animal < 0 || call < 0)
            throw new InvalidOperationException("Unexpected code in " + original.Name);
        for (; call >= 0; call = code.FindIndex(call, instruction => instruction.Calls(CanReach)))
        {
            code.Insert(call, CodeInstruction.LoadArgument(animal).MoveLabelsFrom(code[call]));
            code[call + 1] = CodeInstruction.Call(typeof(ABLadderAccess), nameof(CanLead));
        }
        return code;
    }

    private static bool CanLead(Reachability reachability, IntVec3 start, LocalTargetInfo dest, PathEndMode peMode,
        TraverseParms parms, Pawn animal)
    {
        if (!active)
            return reachability.CanReach(start, dest, peMode, parms);
        if (parms.pawn == null)
        {
            parms.pawn = animal;
            return reachability.CanReach(start, dest, peMode, parms);
        }

        // Reachability answers are cached per TraverseParms. Vanilla only compares and hashes this flag, so setting it
        // keeps these answers apart from the handler's own, who may climb when not leading an animal.
        parms.alwaysUseAvoidGrid = true;
        Pawn outer = aboutToLead;
        aboutToLead = parms.pawn;
        try
        {
            return reachability.CanReach(start, dest, peMode, parms);
        }
        finally
        {
            aboutToLead = outer;
        }
    }
}

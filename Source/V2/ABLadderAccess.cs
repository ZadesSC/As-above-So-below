using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;

namespace AsAboveSoBelow;

/// <summary>
/// The optional "animals can't use ladders" rule (issue #77). Off by default, and then nothing here is patched.
///
/// Denied is the one rule. Region.Allows asks it for reachability, ABNativePortals for routes and crossings. It treats
/// a ladder the way vanilla treats a fence, so it also covers a pawn leading animals, and every search with
/// TraverseParms.fenceBlocked set. Most of those are for animals, such as a handler looking for a pen.
///
/// If the patch can't be installed, or another mod has removed it by the time a game starts, the whole rule is off.
/// </summary>
internal static class ABLadderAccess
{
    private const string HarmonyId = "astryl.asabovesobelow.ladders";

    private static readonly MethodInfo Allows = AccessTools.Method(typeof(Region), nameof(Region.Allows));

    private static bool active;

    internal static bool Denied(Building_Door door, Pawn pawn, bool fenceBlocked = false) =>
        active && door is Building_ABStairs2 { IsLadder: true }
        && (fenceBlocked || pawn != null && (pawn.RaceProps.Animal || pawn.roping?.Ropees.Count > 0));

    /// <summary>Runs at startup, so a changed setting needs a restart.</summary>
    internal static void Install()
    {
        if (ABMod.Settings?.blockAnimalLadders != true)
            return;
        try
        {
            new Harmony(HarmonyId).Patch(Allows,
                transpiler: new HarmonyMethod(typeof(ABLadderAccess), nameof(CheckLadderFirst)));
            active = true;
        }
        catch (Exception exception)
        {
            TurnOff("could not be installed", exception);
        }
    }

    /// <summary>Checked for each game, as other mods may patch late.</summary>
    [ABGameReset]
    private static void Verify()
    {
        if (active && Harmony.GetPatchInfo(Allows)?.Transpilers.Any(patch => patch.owner == HarmonyId) != true)
            TurnOff("was removed by another mod", null);
    }

    private static void TurnOff(string what, Exception exception)
    {
        active = false;
        string others = string.Join(", ", Harmony.GetPatchInfo(Allows)?.Owners.Where(owner => owner != HarmonyId)
            ?? Enumerable.Empty<string>());
        Log.Error(ABLog.Tag + " Animals can still use ladders: the patch that stops them " + what
            + ". Other mods patching Region.Allows: " + (others.Length == 0 ? "none" : others) + "."
            + (exception == null ? "" : "\n" + exception));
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
            new CodeInstruction(OpCodes.Ldarg_1),
            new CodeInstruction(OpCodes.Ldfld, AccessTools.Field(typeof(TraverseParms), nameof(TraverseParms.fenceBlocked))),
            new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(ABLadderAccess), nameof(Denied))),
            new CodeInstruction(OpCodes.Brfalse, start),
            new CodeInstruction(OpCodes.Ldc_I4_0),
            new CodeInstruction(OpCodes.Ret),
        }.Concat(original);
    }
}

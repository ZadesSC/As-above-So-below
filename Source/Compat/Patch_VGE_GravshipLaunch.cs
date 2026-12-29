using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow;

// None of these patches apply without Vanilla Gravship Expanded.
internal static class VGEGravship
{
    private const string Root = "VanillaGravshipExpanded.";
    private static readonly FieldInfo launchState =
        Find(Root + "Dialog_BeginRitual_ShowRitualBeginWindow_Patch") is { } type ? AccessTools.Field(type, "state") : null;
    private static readonly HashSet<string> fieldMakers = new() { "VGE_GravFieldAmplifier", "VGE_GravFieldDilutor" };

    internal static readonly Type LaunchConfirmation = Find(Root + "GravshipUtility_PreLaunchConfirmation_Patch");
    internal static readonly Type PlaceWorker = Find(Root + "PlaceWorker_InRangeOfGravSource");

    private static Type Find(string name) => AccessTools.TypeByName(name);

    /// <summary>VGE asks for the destination before the ritual. The engine's launch info is then
    /// still that of its last flight.</summary>
    internal static bool ChoosingBeforeRitual => launchState?.GetValue(null) != null;

    /// <summary>VGE's larger versions of the grav field extender.</summary>
    internal static bool ExtendsField(ThingDef def) => PlaceWorker != null && fieldMakers.Contains(def.defName);
}

// VGE replaces the launch action, for the destination chosen before the ritual. It has to do so
// before our confirmation wraps that action, and leave the wrapped one alone.
[HarmonyPatch(typeof(GravshipUtility), nameof(GravshipUtility.PreLaunchConfirmation))]
internal static class Patch_VGE_LaunchAction
{
    private delegate void Replace(Building_GravEngine engine, ref Action launchAction);
    private static Replace replace;

    private static bool Prepare()
    {
        if (VGEGravship.LaunchConfirmation == null) return false;
        replace ??= AccessTools.MethodDelegate<Replace>(AccessTools.Method(VGEGravship.LaunchConfirmation, "Prefix"));
        return true;
    }

    [HarmonyPriority(Priority.First)]
    private static void Prefix(Building_GravEngine engine, ref Action launchAction)
    {
        if (!ABGravshipDeparture.Active) replace(engine, ref launchAction);
    }
}

[HarmonyPatch]
internal static class Patch_VGE_KeepLaunchAction
{
    private static bool Prepare() => VGEGravship.LaunchConfirmation != null;
    private static MethodBase TargetMethod() => AccessTools.Method(VGEGravship.LaunchConfirmation, "Prefix");
    private static bool Prefix() => !ABGravshipDeparture.Active;
}

// VGE starts takeoffs without the destination picker, where decks under an obstruction are
// otherwise left out of the ship.
[HarmonyPatch(typeof(WorldComponent_GravshipController), nameof(WorldComponent_GravshipController.InitiateTakeoff))]
internal static class Patch_VGE_Takeoff
{
    private static bool Prepare() => VGEGravship.LaunchConfirmation != null;
    private static void Prefix(Building_GravEngine engine, out IDisposable __state) => __state = ABGravshipDeparture.Takeoff(engine);
    private static void Finalizer(IDisposable __state) => __state?.Dispose();
}

// The extender's own range check in VGE, which also accepts a nearby amplifier.
[HarmonyPatch]
internal static class Patch_VGE_ExtenderRange
{
    private static bool Prepare() => VGEGravship.PlaceWorker != null;

    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(VGEGravship.PlaceWorker, nameof(PlaceWorker.AllowsPlacing));
        yield return AccessTools.Method(VGEGravship.PlaceWorker, nameof(PlaceWorker.DrawGhost));
    }

    private static IntVec3 SourcePosition(Thing source, IntVec3 cell) =>
        ABGravshipFacilities.Project(source.Position, cell, source.Map);

    private static Vector3 LineEnd(Thing source) => ABUIGeometry.LiftToView(source.Map, source.TrueCenter());

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var position = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.Position));
        var center = AccessTools.Method(typeof(GenThing), nameof(GenThing.TrueCenter), new[] { typeof(Thing) });
        int found = 0;
        foreach (var x in instructions)
        {
            if (x.Calls(position))
            {
                found++;
                // Both methods take the cell as their second argument.
                yield return new CodeInstruction(OpCodes.Ldarg_2).MoveLabelsFrom(x);
                yield return CodeInstruction.Call(typeof(Patch_VGE_ExtenderRange), nameof(SourcePosition));
            }
            else if (x.Calls(center))
                yield return CodeInstruction.Call(typeof(Patch_VGE_ExtenderRange), nameof(LineEnd)).MoveLabelsFrom(x);
            else yield return x;
        }
        if (found != 2) throw new InvalidOperationException("Missing source distances in " + original);
    }
}

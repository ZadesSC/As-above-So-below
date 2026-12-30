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

    /// <summary>VGE marks the launch once the ritual ends, before the player can confirm it.</summary>
    internal static bool UsesGravlift(LaunchInfo trip) =>
        LaunchConfirmation != null && Traverse.Create(AccessTools.Method(Root + "LaunchInfo_ExposeData_Patch:ExtendedInfo")
            .Invoke(null, new object[] { trip, false })).Field("isGravliftLaunch").GetValue<bool>();

    /// <summary>VGE's larger versions of the grav field extender.</summary>
    internal static bool ExtendsField(ThingDef def) => PlaceWorker != null && fieldMakers.Contains(def.defName);
}

// VGE replaces the launch action with a takeoff to the destination chosen before the ritual.
// It has to do so before our confirmation wraps the action.
[HarmonyPatch(typeof(GravshipUtility), nameof(GravshipUtility.PreLaunchConfirmation))]
internal static class Patch_VGE_LaunchConfirmation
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
    private static void Prefix(Building_GravEngine engine, ref Action launchAction) => replace(engine, ref launchAction);
}

// VGE's replacement itself. It can run a second time after the call above, with the same result.
[HarmonyPatch]
internal static class Patch_VGE_LaunchAction
{
    private static Func<Map, Building_GravEngine, LordJob_Ritual> findRitual;
    private static AccessTools.FieldRef<Dictionary<LordJob_Ritual, PlanetTile>> destinations;

    private static bool Prepare()
    {
        if (VGEGravship.LaunchConfirmation == null) return false;
        findRitual ??= AccessTools.MethodDelegate<Func<Map, Building_GravEngine, LordJob_Ritual>>(
            AccessTools.Method("VanillaGravshipExpanded.GravshipHelper:FindLaunchRitualJob"));
        destinations ??= AccessTools.StaticFieldRefAccess<Dictionary<LordJob_Ritual, PlanetTile>>(
            AccessTools.Field("VanillaGravshipExpanded.LordJob_Ritual_ExposeData_Patch:targetTile"));
        return true;
    }

    private static MethodBase TargetMethod() => AccessTools.Method(VGEGravship.LaunchConfirmation, "Prefix");

    // Our confirmation passes on an action that VGE has already replaced.
    private static bool Prefix() => !ABGravshipDeparture.Active;

    private static void Postfix(Building_GravEngine engine, ref Action launchAction, bool __runOriginal)
    {
        if (!__runOriginal) return;
        var ritual = findRitual(engine.Map, engine);
        if (ritual == null || !destinations().TryGetValue(ritual, out var tile)) return;
        var console = ritual.selectedTarget.Thing.TryGetComp<CompPilotConsole>();
        var launch = launchAction;
        launchAction = () => ABGravshipDeparture.Launch(console, tile, launch);
    }
}

// The emergency launch takes off without the confirmation where we look for obstructions.
[HarmonyPatch]
internal static class Patch_VGE_EmergencyLaunch
{
    private static readonly Type ability = AccessTools.TypeByName("VanillaGravshipExpanded.CompAbilityEmergencyLaunch");

    private static bool Prepare() => ability != null;

    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(ability, "Valid", new[] { typeof(LocalTargetInfo), typeof(bool) });
        yield return AccessTools.Method(ability, "Apply", new[] { typeof(LocalTargetInfo), typeof(LocalTargetInfo) });
    }

    private static void Prefix(LocalTargetInfo target, MethodBase __originalMethod, out IDisposable __state) =>
        __state = ABGravshipDeparture.Unconfirmed(target.Thing?.TryGetComp<CompPilotConsole>(), __originalMethod.Name == "Apply");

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

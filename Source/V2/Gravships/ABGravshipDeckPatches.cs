using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;

namespace AsAboveSoBelow;

[HarmonyPatch(typeof(Building_GravEngine), nameof(Building_GravEngine.CanLaunch))]
internal static class ABGravshipDeckLaunch
{
    private static void Postfix(Building_GravEngine __instance, ref AcceptanceReport __result)
    {
        if (__result.Accepted && ABGravshipDeckLayout.Inspect(__instance, out _) is { } reason)
            __result = reason;
    }
}

[HarmonyPatch(typeof(GravshipUtility), nameof(GravshipUtility.GenerateGravship))]
internal static class ABGravshipDeckDeparture
{
    private static void Prefix(Building_GravEngine engine, out bool? __state)
    {
        __state = null;
        if (ABGravshipDeckLayout.Inspect(engine, out var layout) is { } reason)
            throw new InvalidOperationException(reason);
        if (layout == null)
            return;
        __state = ABSkySync.Suspended;
        ABSkySync.Suspended = true;
        ABGravshipDeckTransfer.Departing = layout;
    }

    private static void Postfix(Gravship __result, bool? __state)
    {
        if (__state.HasValue && __result != null)
        {
            var layout = ABGravshipDeckTransfer.Departing;
            ABGravshipDeckTransfer.ClearSource(layout);
            ABSkySync.Suspended = __state.Value;
            ABGravshipDeckTransfer.RefreshSource(layout);
        }
    }

    private static void Finalizer(bool? __state)
    {
        if (!__state.HasValue)
            return;
        ABGravshipDeckTransfer.Departing = null;
        ABSkySync.Suspended = __state.Value;
    }
}

[HarmonyPatch(typeof(Gravship), MethodType.Constructor, new[] { typeof(Building_GravEngine) })]
internal static class ABGravshipDeckCapture
{
    private sealed class SourceReferences
    {
        public Dictionary<Pawn, Area> Restrictions = new();
        public List<(Thing carrier, ABGravshipStockpileBill saved)> StockpileBills = new();
    }

    private static void Prefix(out SourceReferences __state)
    {
        __state = null;
        if (ABGravshipDeckTransfer.Departing is not { } layout)
            return;

        // Save exact bill destinations before vanilla deletes the source zones.
        __state = new SourceReferences();
        var bands = ABBands.CompOf(layout.Map);
        var cells = layout.Surface.Concat(layout.Decks.Values.SelectMany(deck => deck)).ToHashSet();
        // Exterior mounts can sit outside every floor cell. Upper cargo already
        // includes them. ContainsThing filters surface candidates after capture.
        var surface = layout.Surface.SelectMany(cell => cell.GetThingList(layout.Map)).ToHashSet();
        var things = surface.Concat(surface.SelectMany(GenConstruct.GetAttachedBuildings))
            .Concat(layout.Cargo.Values.SelectMany(deck => deck)).Distinct();
        foreach (var thing in things)
        {
            if (thing is Pawn pawn && pawn.playerSettings?.AreaRestrictionInPawnCurrentMap is { } area)
                __state.Restrictions.Add(pawn, area);
            foreach (Bill bill in ABGravshipDeckTransfer.BillsOn(thing))
            {
                if (bill.GetStoreMode() != BillStoreModeDefOf.SpecificStockpile
                    || bill.GetSlotGroup() is not SlotGroup { parent: Zone_Stockpile stock })
                    continue;
                var cell = stock.Cells.FirstOrDefault(cells.Contains, IntVec3.Invalid);
                if (!cell.IsValid)
                    continue;
                __state.StockpileBills.Add((thing, new ABGravshipStockpileBill
                {
                    Bill = bill,
                    Level = bands.LevelOf(cell),
                    Local = cell - bands.Translate(layout.Origin, bands.BandOf(cell))
                }));
            }
        }
    }

    private static void Postfix(Gravship __instance, SourceReferences __state)
    {
        if (ABGravshipDeckTransfer.Departing is not { } layout)
            return;
        var payload = ABGravshipDeckTransfer.Capture(layout, __instance, __state.Restrictions);
        ABGravshipDeckTransfer.Attach(__instance, payload);
        ABGravshipDeckTransfer.CopyStorageGroups(__instance, layout.Map, payload);
        foreach (var (carrier, saved) in __state.StockpileBills)
        {
            if (!__instance.ContainsThing(carrier))
                continue;
            payload.StockpileBills.Add(saved);
            saved.Bill.SetStoreMode(BillStoreModeDefOf.DropOnFloor);
        }
        ABGravshipDeckTransfer.RemoveCapturedRoofs(layout);
    }
}

[HarmonyPatch(typeof(Gravship), "CopyStorageGroups")]
internal static class ABGravshipDeckCopyStorageGroups
{
    // The deck constructor postfix copies groups once both surface and upper members are known.
    private static bool Prefix() => ABGravshipDeckTransfer.Departing == null;
}

[HarmonyPatch(typeof(Pawn_JobTracker), "CleanupCurrentJob")]
internal static class ABGravshipDeckKeepCargo
{
    private static void Prefix(Pawn ___pawn, ref bool? carryThingAfterJobOverride)
    {
        // Pawn.DeSpawn stops the current job, which would drop cargo after capture.
        if (ABGravshipDeckTransfer.Departing is { } layout && ___pawn.Map == layout.Map
            && ___pawn.carryTracker?.CarriedThing != null
            && layout.Decks.Values.Any(cells => cells.Contains(___pawn.Position))
            && Current.Game.Gravship?.ContainsPawn(___pawn) == true)
            carryThingAfterJobOverride = true;
    }
}

[HarmonyPatch(typeof(Gravship), nameof(Gravship.ExposeData))]
internal static class ABGravshipDeckSave
{
    private static void Postfix(Gravship __instance)
    {
        var payload = ABGravshipDeckTransfer.Payload(__instance);
        if (payload == null && Scribe.mode != LoadSaveMode.LoadingVars)
            return;
        Scribe_Deep.Look(ref payload, "aasbGravshipDecks");
        if (Scribe.mode == LoadSaveMode.LoadingVars)
            ABGravshipDeckTransfer.Attach(__instance, payload);
    }
}

[HarmonyPatch(typeof(Gravship), nameof(Gravship.Things), MethodType.Getter)]
internal static class ABGravshipDeckThings
{
    private static void Postfix(Gravship __instance, ref IEnumerable<Thing> __result)
    {
        if (ABGravshipDeckTransfer.Payload(__instance) is { } payload)
            __result = __result.Concat(payload.Objects.Where(thing => thing is not Pawn));
    }
}

[HarmonyPatch(typeof(Gravship), nameof(Gravship.Pawns), MethodType.Getter)]
internal static class ABGravshipDeckPawns
{
    private static void Postfix(Gravship __instance, ref IEnumerable<Pawn> __result)
    {
        if (ABGravshipDeckTransfer.Payload(__instance) is { } payload)
            __result = __result.Concat(payload.Objects.OfType<Pawn>());
    }
}

[HarmonyPatch]
internal static class ABGravshipDeckContains
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(Gravship), nameof(Gravship.ContainsPawn));
        yield return AccessTools.Method(typeof(Gravship), nameof(Gravship.ContainsThing));
    }

    private static void Postfix(Gravship __instance, Thing __0, ref bool __result)
    {
        if (!__result && ABGravshipDeckTransfer.Payload(__instance) is { } payload)
            __result = payload.Objects.Contains(__0);
    }
}

[HarmonyPatch(typeof(GravshipPlacementUtility), nameof(GravshipPlacementUtility.PlaceGravshipInMap))]
internal static class ABGravshipDeckPlacement
{
    private static void Prefix(Gravship gravship, IntVec3 root, Map map, out bool? __state)
    {
        __state = null;
        if (ABGravshipDeckTransfer.Payload(gravship) is not { } payload)
            return;
        if (ABGravshipDeckTransfer.LandingProblem(gravship, map, root, gravship.Rotation) is { } reason)
            throw new InvalidOperationException(reason);

        __state = ABSkySync.Suspended;
        ABSkySync.Suspended = true;
        ABGravshipDeckTransfer.Arriving = payload;
    }

    private static void Postfix(Gravship gravship, IntVec3 root, Map map, List<Thing> spawned, bool? __state)
    {
        if (!__state.HasValue)
            return;
        ABGravshipDeckTransfer.Restore(gravship, map, root, spawned);
        ABSkySync.Suspended = __state.Value;
        ABGravshipDeckTransfer.FinishRestore(gravship, map, root);
    }

    private static void Finalizer(bool? __state)
    {
        if (!__state.HasValue)
            return;
        ABGravshipDeckTransfer.Arriving = null;
        ABSkySync.Suspended = __state.Value;
    }
}

[HarmonyPatch(typeof(GravshipPlacementUtility), "PostSwapMap")]
internal static class ABGravshipDeckDelivered
{
    private static void Postfix(Gravship gravship)
    {
        if (ABGravshipDeckTransfer.Payload(gravship) != null)
            ABGravshipDeckTransfer.Attach(gravship, null);
    }
}

[HarmonyPatch(typeof(Designator_MoveGravship), nameof(Designator_MoveGravship.Selected))]
internal static class ABGravshipDeckLandingView
{
    private static void Prefix(Designator_MoveGravship __instance)
    {
        var map = Find.CurrentMap;
        if (__instance.marker?.gravship is not { } ship || ABGravshipDeckTransfer.Payload(ship) == null
            || ABBands.CompOf(map) is not { Banded: true } bands || ABBandView.CurrentBand(map) == bands.surfaceBand)
            return;

        // Existing-map arrival jumps to the packed map's center, which can be on another floor.
        ABBandView.SetBand(map, bands.surfaceBand);
        ABDesignatorClamp.ForgetMap(map);
    }
}

[HarmonyPatch(typeof(Designator_MoveGravship), "ValidGravshipLocation")]
internal static class ABGravshipDeckPreview
{
    private static readonly Func<Designator_MoveGravship, IntVec3, IntVec3> AdjustCell =
        AccessTools.MethodDelegate<Func<Designator_MoveGravship, IntVec3, IntVec3>>(
            AccessTools.Method(typeof(Designator_MoveGravship), "GetSizeRotAdjustedCell"));

    private static void Postfix(Designator_MoveGravship __instance, IntVec3 loc, List<IntVec3> validCells,
        List<IntVec3> invalidCells, ref AcceptanceReport __result)
    {
        var marker = __instance.marker;
        if (!__result.Accepted || ABGravshipDeckTransfer.Payload(marker.gravship) == null)
            return;
        var root = PrefabUtility.GetRoot(AdjustCell(__instance, loc), marker.gravship.Bounds.Size, marker.GravshipRotation);
        if (ABGravshipDeckTransfer.LandingProblem(marker.gravship, Find.CurrentMap, root, marker.GravshipRotation) is not { } reason)
            return;
        if (validCells != null)
            invalidCells?.AddRange(validCells);
        validCells?.Clear();
        __result = reason;
    }
}

[HarmonyPatch(typeof(GravshipLandingMarker), nameof(GravshipLandingMarker.BeginLanding))]
internal static class ABGravshipDeckConfirm
{
    private static readonly Func<IntVec3, Map, AcceptanceReport> IsValidCell =
        AccessTools.MethodDelegate<Func<IntVec3, Map, AcceptanceReport>>(
            AccessTools.Method(typeof(Designator_MoveGravship), "IsValidCell"));

    private static bool Prefix(GravshipLandingMarker __instance) => Check(__instance);

    internal static bool Check(GravshipLandingMarker marker)
    {
        if (ABGravshipDeckTransfer.Payload(marker.gravship) == null)
            return true;
        string reason = ABGravshipDeckTransfer.LandingProblem(marker.gravship, marker.Map, marker.Position, marker.GravshipRotation);
        if (reason == null)
        {
            foreach (var local in marker.gravship.Foundations.Keys)
            {
                var surface = IsValidCell(marker.Position + local, marker.Map);
                if (!surface.Accepted)
                {
                    reason = surface.Reason;
                    break;
                }
            }
        }
        if (reason == null)
            return true;
        Messages.Message(reason, marker, MessageTypeDefOf.RejectInput, historical: false);
        return false;
    }
}

[HarmonyPatch(typeof(WorldComponent_GravshipController), nameof(WorldComponent_GravshipController.WorldComponentOnGUI))]
internal static class ABGravshipDeckKeepMarker
{
    // Vanilla clears its marker even if BeginLanding is refused by a prefix.
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
    {
        var marker = AccessTools.Field(typeof(WorldComponent_GravshipController), "landingMarker");
        var begin = AccessTools.Method(typeof(GravshipLandingMarker), nameof(GravshipLandingMarker.BeginLanding));
        var allowed = generator.DefineLabel();
        var matcher = new CodeMatcher(instructions)
            .MatchStartForward(new CodeMatch(OpCodes.Ldarg_0),
                new CodeMatch(i => i.LoadsField(marker)), new CodeMatch(OpCodes.Ldarg_0), new CodeMatch(i => i.Calls(begin)))
            .ThrowIfInvalid("Missing landing confirmation");
        var original = matcher.Instruction;
        var load = new CodeInstruction(OpCodes.Ldarg_0);
        load.labels.AddRange(original.labels);
        original.labels.Clear();
        original.labels.Add(allowed);
        return matcher.Insert(load, new CodeInstruction(OpCodes.Ldfld, marker),
            CodeInstruction.Call(typeof(ABGravshipDeckConfirm), nameof(ABGravshipDeckConfirm.Check)),
            new CodeInstruction(OpCodes.Brtrue, allowed), new CodeInstruction(OpCodes.Ret)).InstructionEnumeration();
    }
}

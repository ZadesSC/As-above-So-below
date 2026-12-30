using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace AsAboveSoBelow;

internal sealed class ABGravshipDeparture
{
    private readonly Building_GravEngine engine;
    private readonly LaunchInfo trip;
    private readonly HashSet<IntVec3> capped;
    private readonly HashSet<IntVec3> remaining;
    private readonly HashSet<IntVec3> obstacles = new();
    private readonly bool anchored;
    private readonly (float fuel, float factor, int range, bool jammer) stats;
    private CompPilotConsole console;

    private static bool Banded(Building_GravEngine engine) =>
        engine?.launchInfo != null && ABBands.CompOf(engine.Map)?.Banded == true;

    private ABGravshipDeparture(Building_GravEngine engine)
    {
        this.engine = engine;
        trip = engine.launchInfo;
        var map = engine.Map;
        anchored = map.listerThings.AnyThingWithDef(ThingDefOf.GravAnchor);
        var bands = ABBands.CompOf(map);
        capped = new(engine.ValidSubstructure);
        var clear = new HashSet<IntVec3>(capped);
        remaining = capped;
        // A wall that stays keeps its risers, so look again whenever the ship shrinks.
        while (true)
        {
            int found = obstacles.Count;
            foreach (var cell in remaining)
            {
                for (int i = bands.BandOf(cell) + 1; i < bands.bandCount; i++)
                {
                    var above = bands.Translate(cell, i);
                    if (capped.Contains(above) || !Stationary(above, i)) continue;
                    obstacles.Add(above);
                    clear.Remove(cell);
                }
            }
            if (found == obstacles.Count) break;
            remaining = new();
            ABGravshipMembership.Traverse(map, bands, engine.Position, clear.Contains,
                c => !remaining.Add(c), int.MaxValue);
        }
        using var scope = new Scope(this);
        stats = (engine.TotalFuel, engine.FuelUseageFactor, engine.MaxLaunchDistance, engine.HasSignalJammer);

        bool Stationary(IntVec3 above, int band)
        {
            if (above.GetEdifice(map) != null || above.Roofed(map) || map.terrainGrid.FoundationAt(above) != null)
                return true;
            var terrain = above.GetTerrain(map);
            // A building on the rooftop holds that rooftop up once the ship's roof leaves
            // (ABSkySync trims it only once the building has gone).
            // A connector leaves with its column, or with the wall that holds its riser.
            if (ABBands.IsRooftop(terrain) && above.GetThingList(map).Any(t =>
                    ABColumnNetworks.IsCarrier(t.def) ? RiserStays(bands.Translate(above, band - 1))
                        : t.def.category == ThingCategory.Building))
                return true;
            if (ABBands.SeesThrough(terrain)
                || ABBands.IsRooftop(terrain)) return false;
            // A thick roof travels with its own deck. Its bare top represents the same roof.
            var below = bands.Translate(above, band - 1);
            return !(ABRockTops.IsMountainTop(terrain) && capped.Contains(below)
                && map.roofGrid.RoofAt(below)?.isThickRoof == true);
        }

        // Odyssey takes an attachment only along with its wall.
        bool RiserStays(IntVec3 cell) => cell.GetThingList(map).Any(t =>
            t is Building_ABColumn && t.def.building.isAttachment
            && (GenConstruct.GetWallAttachedTo(t) is not { } wall || !remaining.Contains(wall.Position)));
    }

    // The picker and confirmation windows retain the callbacks. No override
    // remains installed while a window is open or after the player cancels.
    [ThreadStatic] private static ABGravshipDeparture current;
    private static readonly ConditionalWeakTable<Building_GravEngine, HashSet<IntVec3>> InCapture = new();

    private readonly struct Scope : IDisposable
    {
        private readonly ABGravshipDeparture previous;
        public Scope(ABGravshipDeparture next)
        {
            previous = current;
            current = next;
        }
        public void Dispose() => current = previous;
    }

    internal static bool Active => current != null;

    /// <summary>Launches to a destination that was chosen before the ritual, so for the whole ship.
    /// The decks that remain need the console, the fuel and the range to get there.</summary>
    internal static void Launch(CompPilotConsole console, PlanetTile tile, Action launch)
    {
        if (current is not { } departure)
        {
            launch();
            return;
        }
        departure.console = console;
        if (departure.obstacles.Count == 0)
        {
            if (departure.Viable()) departure.Commit(launch);
            return;
        }
        // Odyssey keeps the last trip's cost, here the whole ship's, and charges that. The decks that
        // remain can have fewer fuel optimizers.
        costOrigin() = PlanetTile.Invalid;
        try
        {
            if (departure.Viable() && departure.CanReach(tile)) departure.Commit(launch);
        }
        finally { costOrigin() = PlanetTile.Invalid; }
    }

    /// <summary>Limits a launch that has no confirmation to the decks that can leave.
    /// Null when nothing is in the way.</summary>
    internal static IDisposable Unconfirmed(CompPilotConsole console, bool leaving)
    {
        var engine = console?.engine;
        if (engine == null || ABBands.CompOf(engine.Map)?.Banded != true) return null;
        var departure = new ABGravshipDeparture(engine) { console = console };
        return departure.obstacles.Count == 0 ? null : new Direct(departure, leaving);
    }

    private sealed class Direct : IDisposable
    {
        private readonly Building_GravEngine engine;
        private readonly bool leaving;
        private readonly Scope scope;

        public Direct(ABGravshipDeparture departure, bool leaving)
        {
            engine = departure.engine;
            this.leaving = leaving;
            scope = new Scope(departure);
            costOrigin() = PlanetTile.Invalid;
            if (!leaving) return;
            InCapture.Remove(engine);
            InCapture.Add(engine, departure.remaining);
        }

        public void Dispose()
        {
            scope.Dispose();
            costOrigin() = PlanetTile.Invalid;
            // Nothing took off.
            if (leaving && !WorldComponent_GravshipController.CutsceneInProgress) InCapture.Remove(engine);
        }
    }

    private static readonly AccessTools.FieldRef<PlanetTile> costOrigin =
        AccessTools.StaticFieldRefAccess<PlanetTile>(AccessTools.Field(typeof(GravshipUtility), "cachedOrigin"));

    // The same limits and messages as the native destination picker.
    private bool CanReach(PlanetTile tile)
    {
        // A gravlift takes any ship that can use its console to orbit, at a fixed price.
        if (VGEGravship.UsesGravlift(trip)) return true;
        string reason = null;
        if (!GravshipUtility.TryGetPathFuelCost(engine.Map.Tile, tile, out float cost, out int distance, 10f, engine.FuelUseageFactor)
            && !DebugSettings.ignoreGravshipRange)
            reason = "CannotLaunchDestination".Translate();
        else if (!engine.HasSignalJammer && Find.WorldObjects.TryGetWorldObjectAt<MapParent>(tile, out var target) && target.RequiresSignalJammerToReach)
            reason = "TransportPodDestinationRequiresSignalJammer".Translate();
        else if (cost > engine.TotalFuel && !DebugSettings.ignoreGravshipRange)
            reason = "CannotLaunchNotEnoughFuel".Translate().CapitalizeFirst();
        else if (distance > Traverse.Create(console).Method("GetMaxLaunchDistance", tile.Layer).GetValue<int>() && !DebugSettings.ignoreGravshipRange)
            reason = "TransportPodDestinationBeyondMaximumRange".Translate();
        if (reason == null) return true;
        Messages.Message(reason, MessageTypeDefOf.RejectInput, false);
        return false;
    }

    private Action Wrap(Action action) => () =>
    {
        using var scope = new Scope(this);
        action();
    };

    private TaggedString Warning
    {
        get
        {
            var bands = ABBands.CompOf(engine.Map);
            var locations = obstacles.Select(cell => "AB_GravshipObstacleLocation"
                .Translate(bands.LevelOf(cell), cell.x, bands.Translate(cell, 0).z).Resolve());
            return "AB_GravshipObstructed".Translate(capped.Count - remaining.Count) + "\n" + locations.ToLineList("  - ");
        }
    }

    private static bool OnSurface(Building_GravEngine engine) =>
        ABBands.LevelOf(engine.Map, engine.Position) == 0;

    [HarmonyPatch(typeof(Building_GravEngine), nameof(Building_GravEngine.CanLaunch))]
    private static class LaunchLevel
    {
        private static void Postfix(Building_GravEngine __instance, ref AcceptanceReport __result)
        {
            if (current?.engine == __instance && current.obstacles.Count != 0 && !__instance.OnValidSubstructure(__instance))
                __result = "CannotLaunchNoEngine".Translate().CapitalizeFirst();
            else if (__result.Accepted && !OnSurface(__instance))
                __result = "AB_GravshipEngineLevel".Translate();
        }
    }

    private bool Viable()
    {
        if (obstacles.Count == 0 && OnSurface(engine)) return true;
        AcceptanceReport report = engine.OnValidSubstructure(engine) ? console.CanUseNow()
            : new AcceptanceReport("CannotLaunchNoEngine".Translate());
        if (report.Accepted) return true;
        Messages.Message(report.Reason, MessageTypeDefOf.RejectInput, false);
        return false;
    }

    private void Confirm(Action launch)
    {
        using var scope = new Scope(this);
        var next = Wrap(launch);
        GravshipUtility.PreLaunchConfirmation(engine, next);
        if (obstacles.Count == 0) return;
        var dialog = Find.WindowStack.Windows.OfType<Dialog_MessageBox>().Last(w => w.buttonAAction == next);
        // The vanilla introduction says the entire map will be lost.
        var intro = "ConfirmGravEngineLaunch".Translate().RawText;
        dialog.text = anchored && dialog.text.RawText.StartsWith(intro, StringComparison.Ordinal)
            ? Warning + dialog.text.RawText[intro.Length..]
            : Warning + "\n\n" + dialog.text;
    }

    [HarmonyPatch(typeof(GravshipUtility), nameof(GravshipUtility.PreLaunchConfirmation))]
    private static class Unanchored
    {
        private static bool Prefix(Building_GravEngine engine, Action launchAction)
        {
            if (current != null || !Banded(engine)) return true;
            var departure = new ABGravshipDeparture(engine);
            departure.Confirm(launchAction);
            return false;
        }
    }

    [HarmonyPatch(typeof(CompPilotConsole), nameof(CompPilotConsole.StartChoosingDestination_NewTemp))]
    private static class Choose
    {
        private static bool Prefix(CompPilotConsole __instance, bool launching)
        {
            if (!launching || VGEGravship.ChoosingBeforeRitual || !Banded(__instance.engine)) return true;
            if (current != null)
            {
                current.console = __instance;
                return current.Viable();
            }
            // Anchored launches skip the native warning entirely.
            var departure = new ABGravshipDeparture(__instance.engine);
            void Next() => __instance.StartChoosingDestination_NewTemp();
            if (departure.obstacles.Count == 0) departure.Wrap(Next)();
            else departure.Confirm(Next);
            return false;
        }
    }

    [HarmonyPatch(typeof(TilePicker), nameof(TilePicker.StartTargeting_NewTemp))]
    private static class Picker
    {
        private static void Prefix(ref Func<PlanetTile, bool> validator, ref Action<PlanetTile> tileChosen,
            ref Action onGuiAction, ref Action onUpdateAction)
        {
            if (current is not { } departure) return;
            var validate = validator;
            var choose = tileChosen;
            validator = t => { using var scope = new Scope(departure); return validate(t); };
            tileChosen = t => { using var scope = new Scope(departure); choose(t); };
            onGuiAction = departure.Wrap(onGuiAction);
            onUpdateAction = departure.Wrap(onUpdateAction);
        }
    }

    internal static bool Guard(Building_GravEngine engine, ref Action launch, ref Action back)
    {
        if (current is not { console: not null } departure) return true;
        if (departure.engine != engine || engine.launchInfo != departure.trip)
        {
            Messages.Message("AB_GravshipChanged".Translate(), MessageTypeDefOf.RejectInput, false);
            return false;
        }
        var action = launch;
        launch = () => departure.Commit(action);
        back = departure.Wrap(back);
        return true;
    }

    private void Commit(Action launch)
    {
        using var scope = new Scope(this);
        if (!engine.Spawned || engine.launchInfo != trip || console.engine != engine || !Unchanged() || !Viable())
        {
            ABGravshipFloors.Cancel(engine);
            Messages.Message("AB_GravshipChanged".Translate(), MessageTypeDefOf.RejectInput, false);
            return;
        }

        // Capture continues across frames until Odyssey generates the one native ship.
        if (obstacles.Count != 0) InCapture.Add(engine, remaining);
        try { launch(); }
        catch { InCapture.Remove(engine); throw; }
    }

    private bool Unchanged()
    {
        using var scope = new Scope(null);
        var now = new ABGravshipDeparture(engine);
        return anchored == now.anchored && stats == now.stats && capped.SetEquals(now.capped)
            && obstacles.SetEquals(now.obstacles) && remaining.SetEquals(now.remaining);
    }

    [HarmonyPatch]
    private static class Membership
    {
        private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            yield return AccessTools.PropertyGetter(typeof(Building_GravEngine), nameof(Building_GravEngine.ValidSubstructure));
            yield return AccessTools.PropertyGetter(typeof(Building_GravEngine), nameof(Building_GravEngine.ValidSubstructureNoRegen));
        }

        private static void Postfix(Building_GravEngine __instance, ref HashSet<IntVec3> __result)
        {
            if (current?.engine == __instance && current.obstacles.Count != 0) __result = current.remaining;
            else if (WorldComponent_GravshipController.CutsceneInProgress && InCapture.TryGetValue(__instance, out var cells)) __result = cells;
        }
    }

    // This iterator counts life support using the field, then compares it
    // with thresholds using the property. Both must see the same decks.
    [HarmonyPatch(typeof(Building_GravEngine), nameof(Building_GravEngine.GetOrbitalWarnings), MethodType.Enumerator)]
    private static class OrbitalWarnings
    {
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var field = AccessTools.Field(typeof(Building_GravEngine), "validSubstructure");
            return new CodeMatcher(instructions)
                .MatchStartForward(new CodeMatch(i => i.LoadsField(field)))
                .ThrowIfInvalid("Missing orbital warning cells")
                .InsertAndAdvance(new CodeInstruction(System.Reflection.Emit.OpCodes.Dup))
                .Advance(1)
                .Insert(CodeInstruction.Call(typeof(OrbitalWarnings), nameof(Cells)))
                .InstructionEnumeration();
        }

        private static HashSet<IntVec3> Cells(Building_GravEngine engine, HashSet<IntVec3> original) =>
            current?.engine == engine && current.obstacles.Count != 0 ? current.remaining : original;
    }

    [HarmonyPatch(typeof(GravshipUtility), nameof(GravshipUtility.GenerateGravship))]
    private static class Captured
    {
        private static void Finalizer(Building_GravEngine engine) => InCapture.Remove(engine);
    }
}

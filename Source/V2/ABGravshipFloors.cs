using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow;

// The pilot console calls CheckConfirmSettle after its tile validator succeeds.
// Vanilla either invokes settleAction immediately or gives it to a confirmation.
[HarmonyPatch(typeof(SettlementProximityGoodwillUtility), nameof(SettlementProximityGoodwillUtility.CheckConfirmSettle))]
internal sealed class ABGravshipFloors
{
    private readonly Building_GravEngine engine;
    private readonly int top;
    private readonly PlanetTile tile;
    private readonly Action launch;
    private readonly Action back;

    private ABGravshipFloors(Building_GravEngine engine, int top, PlanetTile tile, Action launch, Action back)
    {
        this.engine = engine;
        this.top = top;
        this.tile = tile;
        this.launch = launch;
        this.back = back;
    }

    private static int Top(Building_GravEngine engine)
    {
        var bands = ABBands.CompOf(engine.Map);
        int top = 0;
        if (bands?.Banded == true)
            foreach (var cell in engine.ValidSubstructure)
                top = Math.Max(top, bands.LevelOf(cell));
        return top;
    }

    private static bool TooShort(int top, int above, Action back)
    {
        if (top <= above) return false;
        Messages.Message("AB_GravshipMissingLevel".Translate(top), MessageTypeDefOf.RejectInput, false);
        back();
        return true;
    }

    private static bool Prefix(PlanetTile tile, ref Action settleAction, ref Action cancelAction, Building_GravEngine gravEngine)
    {
        if (!ABGravshipDeparture.Guard(gravEngine, ref settleAction, ref cancelAction)) return false;
        if (!ABV2.Enabled || ABMod.Settings == null || gravEngine == null || cancelAction == null
            || !tile.Valid)
            return true;
        if (Current.Game.FindMap(tile) is { } existing)
        {
            var bands = ABBands.CompOf(existing);
            int above = bands?.Banded == true ? bands.bandCount - bands.surfaceBand - 1 : 0;
            return !TooShort(Top(gravEngine), above, cancelAction);
        }

        if (!ABMod.Settings.askFloors)
        {
            Choices.Remove(gravEngine);
            return true;
        }

        // Vanilla has already accepted the destination, whatever it is.
        settleAction = new ABGravshipFloors(gravEngine, Top(gravEngine), tile, settleAction, cancelAction).Prompt;
        return true;
    }

    private void Prompt() => Find.WindowStack.Add(new DestinationDialog(this, null));

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var factory = AccessTools.Method(typeof(Dialog_MessageBox), nameof(Dialog_MessageBox.CreateConfirmation),
            new[] { typeof(TaggedString), typeof(Action), typeof(Action), typeof(bool), typeof(string), typeof(WindowLayer) });
        return new CodeMatcher(instructions)
            .MatchStartForward(new CodeMatch(i => i.Calls(factory)))
            .ThrowIfInvalid("Missing settlement confirmation")
            .Advance(1)
            .Insert(CodeInstruction.Call(typeof(ABGravshipFloors), nameof(WithFloors)))
            .InstructionEnumeration();
    }

    private static Dialog_MessageBox WithFloors(Dialog_MessageBox warning) =>
        warning.buttonAAction?.Target is ABGravshipFloors request ? new DestinationDialog(request, warning) : warning;

    private sealed class DestinationDialog : Dialog_MessageBox
    {
        private readonly int minimum;
        private bool allowMore;
        private int above;
        private int below;
        private readonly bool allowBelow;
        private readonly bool hasWarning;

        public DestinationDialog(ABGravshipFloors request, Dialog_MessageBox warning)
            : base(warning?.text ?? "", "Confirm".Translate(), null, "GoBack".Translate(), request.back,
                cancelAction: request.back)
        {
            hasWarning = warning != null;
            var settings = ABMod.Settings;
            (above, below) = ABFloorPlan.Defaults;
            allowBelow = ABOrbitRules.AllowsFloorsBelow(request.tile);
            if (!allowBelow)
                below = 0;
            minimum = request.top;
            bool requiredExtra = !settings.allowMoreFloors && minimum >= ABFloorPlan.StandardLimit;
            allowMore = settings.allowMoreFloors || requiredExtra;
            (above, below) = requiredExtra ? (minimum, 0)
                : ABFloorPlan.Normalize(Math.Max(above, minimum), below, allowMore);
            buttonAAction = acceptAction = () => request.Confirm(above, below);
        }

        private const float LineGap = 12f;

        private static float ControlsHeight => ABFloorChooser.ControlsHeight(ABFloorChooser.FloorWidth);

        private float MinimumHeight
        {
            get
            {
                if (minimum == 0) return 0f;
                GameFont font = Text.Font;
                Text.Font = GameFont.Small;
                float height = Text.CalcHeight("AB_GravshipMissingLevel".Translate(minimum), ABFloorChooser.FloorWidth);
                Text.Font = font;
                return height;
            }
        }

        private float TopHeight => ControlsHeight + (minimum > 0 ? LineGap + MinimumHeight : 0f) + LineGap;

        public override Vector2 InitialSize => new(
            hasWarning ? base.InitialSize.x : ABFloorChooser.FloorWidth + 2 * StandardMargin,
            // Vanilla draws its empty text in a scroll view. Leave a line for it, or a scrollbar shows.
            Mathf.Min(UI.screenHeight - 16f, TopHeight + (hasWarning ? base.InitialSize.y
                : 2 * StandardMargin + ButtonHeight + 5f + Text.LineHeightOf(GameFont.Small))));

        public override void DoWindowContents(Rect inRect)
        {
            float width = ABFloorChooser.FloorWidth;
            float height = TopHeight;
            Widgets.BeginGroup(new Rect(0f, 0f, width, height));
            ABFloorChooser.DrawControls(0, width, ref above, ref below, ref allowMore,
                minAbove: minimum, allowBelow: allowBelow);
            if (minimum > 0)
            {
                Text.Font = GameFont.Small;
                Widgets.Label(new Rect(0, ControlsHeight + LineGap, width, MinimumHeight), "AB_GravshipMissingLevel".Translate(minimum));
            }
            Widgets.EndGroup();

            // Keep vanilla's scrollable warning, buttons and keyboard handling.
            inRect.yMin += height;
            Widgets.BeginGroup(inRect);
            base.DoWindowContents(inRect.AtZero());
            Widgets.EndGroup();
        }
    }

    private void Confirm(int above, int below)
    {
        if (TooShort(top, above, back)) return;
        Choices.Remove(engine);
        Choices.Add(engine, new Choice { tile = tile, above = above, below = below });
        try
        {
            launch();
        }
        catch
        {
            Choices.Remove(engine);
            throw;
        }
    }

    // Resume the native abort at its already chosen tile. A valid start
    // value skips the random search on reentry, leaving all consequences
    // (including the negative outcome roll) until the player confirms.
    [HarmonyPatch(typeof(WorldComponent_GravshipController), "AbortLanding")]
    private static class Abort
    {
        [ThreadStatic] private static PlanetTile? confirmed;
        private static PlanetTile Initial() => confirmed ?? PlanetTile.Invalid;

        private static bool Prompt(WorldComponent_GravshipController controller, PlanetTile tile)
        {
            if (confirmed != null) return false;
            var ship = Find.CurrentGravship;
            int top = Top(ship);
            if (Find.WorldObjects.MapParentAt(tile)?.HasMap == true)
            {
                if (top == 0) return false;
                Messages.Message("AB_GravshipMissingLevel".Translate(top), MessageTypeDefOf.RejectInput, false);
                return true;
            }
            if (!ABMod.Settings.askFloors) return false;
            new ABGravshipFloors(ship.Engine, top, tile, Resume, () => { }).Prompt();
            return true;

            void Resume()
            {
                confirmed = tile;
                try { Traverse.Create(controller).Method("AbortLanding").GetValue(); }
                finally { confirmed = null; }
            }
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            var code = instructions.ToList();
            int seed = code.FindIndex(i => i.LoadsField(AccessTools.Field(typeof(PlanetTile), "Invalid")));
            int commit = code.FindIndex(i => i.StoresField(AccessTools.Field(typeof(WorldComponent_GravshipController), "landingMap"))) - 2;
            int tile = code.FindIndex(i => i.StoresField(AccessTools.Field(typeof(Gravship), "destinationTile"))) - 1;
            if (seed < 0 || commit <= seed || tile <= commit || !code[tile].IsLdloc()
                || !code[commit].IsLdarg(0) || code[commit + 1].opcode != OpCodes.Ldnull)
                throw new InvalidOperationException("Missing gravship abort boundary");
            code[seed] = CodeInstruction.Call(typeof(Abort), nameof(Initial)).MoveLabelsFrom(code[seed]);
            var resume = generator.DefineLabel();
            var start = new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(code[commit]);
            code[commit].labels.Add(resume);
            code.InsertRange(commit, new[] { start, code[tile].Clone(), CodeInstruction.Call(typeof(Abort), nameof(Prompt)),
                new CodeInstruction(OpCodes.Brfalse, resume), new CodeInstruction(OpCodes.Ret) });
            return code;
        }
    }

    // Kept with the engine because Vanilla Gravship Expanded asks for the destination before the launch exists.
    private static readonly ConditionalWeakTable<Building_GravEngine, Choice> Choices = new();

    internal static void Cancel(Building_GravEngine engine) => Choices.Remove(engine);

    private sealed class Choice : IExposable
    {
        public PlanetTile tile;
        public int above;
        public int below;

        public void ExposeData()
        {
            Scribe_Values.Look(ref tile, "tile", PlanetTile.Invalid);
            Scribe_Values.Look(ref above, "above");
            Scribe_Values.Look(ref below, "below");
        }
    }

    [HarmonyPatch(typeof(Building_GravEngine), nameof(Building_GravEngine.ExposeData))]
    private static class SaveChoice
    {
        private static void Postfix(Building_GravEngine __instance)
        {
            if (!Choices.TryGetValue(__instance, out Choice choice) && Scribe.mode != LoadSaveMode.LoadingVars)
                return;
            Scribe_Deep.Look(ref choice, "aasbDestinationFloors");
            if (Scribe.mode == LoadSaveMode.LoadingVars && choice != null)
                Choices.Add(__instance, choice);
        }
    }

    private static int Top(Gravship ship) => ship.Foundations.Keys.Max(c => c.y);

    /// <summary>The floors for a new map this ship lands on: the player's choice for the tile, or the
    /// default floors if none was made, with enough floors above to hold the ship.</summary>
    internal static ABBandPlan LayoutFor(Gravship ship, PlanetTile tile, IntVec3 size)
    {
        var (above, below) = ABFloorPlan.Defaults;
        bool allowMore = ABMod.Settings.allowMoreFloors;
        if (Choices.TryGetValue(ship.Engine, out Choice choice))
        {
            Choices.Remove(ship.Engine);
            if (choice.tile == tile)
                (above, below, allowMore) = (choice.above, choice.below, true);
        }
        // A choice saved by an older build can still hold floors below a platform.
        if (!ABOrbitRules.AllowsFloorsBelow(tile))
            below = 0;
        int top = Top(ship);
        (above, below) = !allowMore && top >= ABFloorPlan.StandardLimit ? (top, 0)
            : ABFloorPlan.Normalize(Math.Max(above, top), below, allowMore);
        return new ABBandPlan(size.x, size.z, above + below + 1, below);
    }

    /// <summary>The fewest floors that hold the player's tallest gravship, so any of them can land there.</summary>
    internal static ABBandPlan LayoutForAttack(IntVec3 size)
    {
        int top = Find.Maps.SelectMany(map => map.listerBuildings.AllBuildingsColonistOfClass<Building_GravEngine>())
            .Select(Top).DefaultIfEmpty().Max();
        return new ABBandPlan(size.x, size.z, top + 1, 0);
    }
}

// Manual placement has a one-cell inset even in orbit. Automatic reservation
// uses landingBlockers too, but deliberately has no such inset.
[HarmonyPatch(typeof(Designator_MoveGravship), "IsValidCell")]
internal static class ABGravshipSurfaceEdge
{
    private static void Postfix(IntVec3 cell, Map map, ref AcceptanceReport __result)
    {
        if (!__result.Accepted || ABBands.CompOf(map) is not { Banded: true } bands
            || !ABOrbitRules.IsSpaceTile(map.Tile))
            return;

        CellRect surface = bands.RectOfBand(ABGravshipLanding.CheckingUpper ? bands.BandOf(cell) : bands.surfaceBand);
        if (cell.z == surface.minZ || cell.z == surface.maxZ)
            __result = "GravshipInNoBuildArea".Translate();
    }
}

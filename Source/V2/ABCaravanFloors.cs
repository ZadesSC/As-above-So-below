using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow;

internal sealed class Dialog_ABSettlementFloors : Window
{
    private readonly Action<int, int> settle;
    private bool allowMore;
    private int above;
    private int below;

    public Dialog_ABSettlementFloors(ABSettings settings, Action<int, int> settle)
    {
        this.settle = settle;
        allowMore = settings.allowMoreFloors;
        (above, below) = ABFloorPlan.Defaults;
        (above, below) = ABFloorPlan.Normalize(above, below, allowMore);
        forcePause = absorbInputAroundWindow = true;
    }

    public override Vector2 InitialSize => new(ABFloorChooser.FloorWidth + 2 * StandardMargin,
        ABFloorChooser.ControlsHeight(ABFloorChooser.FloorWidth) + 2 * StandardMargin + 52f);

    public override void DoWindowContents(Rect inRect)
    {
        ABFloorChooser.DrawControls(0f, inRect.width, ref above, ref below, ref allowMore);

        // DrawControls restores the font it was given, which can be tiny.
        Text.Font = GameFont.Small;
        float width = (inRect.width - 12f) / 2f;
        if (Widgets.ButtonText(new Rect(0f, inRect.yMax - 40f, width, 40f), "Cancel".Translate()))
            Close();
        if (Widgets.ButtonText(new Rect(width + 12f, inRect.yMax - 40f, width, 40f), "CommandSettle".Translate()))
            Confirm();
    }

    public override void OnAcceptKeyPressed()
    {
        Event.current.Use();
        Confirm();
    }

    private void Confirm()
    {
        if (!IsOpen)
            return;
        Close();
        settle(above, below);
    }
}

[HarmonyPatch(typeof(SettleInEmptyTileUtility), nameof(SettleInEmptyTileUtility.Settle))]
internal static class ABCaravanFloors
{
    [ThreadStatic] private static (Caravan caravan, int above, int below)? confirming;
    [ThreadStatic] private static (MapParent parent, int above, int below)? generating;

    // Vanilla has already handled the command's eligibility and confirmation warnings.
    private static bool Prefix(Caravan caravan)
    {
        if (!ABV2.Enabled || ABMod.Settings is not ABSettings { askFloors: true } settings || confirming?.caravan == caravan
            || !caravan.IsPlayerControlled || !caravan.Tile.Layer.IsRootSurface
            || Find.WorldObjects.AnyMapParentAt(caravan.Tile) || Current.Game.FindMap(caravan.Tile) != null)
            return true;

        PlanetTile tile = caravan.Tile;
        Find.WindowStack.Add(new Dialog_ABSettlementFloors(settings, (above, below) =>
        {
            if (!caravan.Spawned || caravan.Tile != tile)
                return;

            confirming = (caravan, above, below);
            try
            {
                SettleInEmptyTileUtility.Settle(caravan);
            }
            finally
            {
                confirming = null;
            }
        }));
        return false;
    }

    // Carry the counts on vanilla's generation delegate. The separate pawn-entry
    // event and every other long event remain untouched.
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        return new CodeMatcher(instructions)
            .MatchStartForward(new CodeMatch(OpCodes.Newobj, AccessTools.Constructor(typeof(Action),
                new[] { typeof(object), typeof(IntPtr) })), new CodeMatch(OpCodes.Ldstr, "GeneratingMap"))
            .ThrowIfInvalid("Missing caravan map generation action")
            .Advance(1)
            .Insert(new CodeInstruction(OpCodes.Ldarg_0), CodeInstruction.Call(typeof(ABCaravanFloors), nameof(Bind)))
            .InstructionEnumeration();
    }

    private static Action Bind(Action generate, Caravan caravan)
    {
        if (confirming is not { } choice || choice.caravan != caravan)
            return generate;

        MapParent parent = Find.WorldObjects.MapParentAt(caravan.Tile);
        return () =>
        {
            generating = (parent, choice.above, choice.below);
            try
            {
                generate();
            }
            finally
            {
                generating = null;
            }
        };
    }

    internal static ABBandPlan TakeLayout(MapParent parent, IntVec3 size)
    {
        if (generating is not { } choice || choice.parent != parent)
            return null;

        generating = null;
        return new ABBandPlan(size.x, size.z, choice.above + choice.below + 1, choice.below);
    }
}

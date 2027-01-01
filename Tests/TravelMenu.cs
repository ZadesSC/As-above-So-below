using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AsAboveSoBelow;
using RimWorld;
using Rwtf;
using UnityEngine;
using Verse;
using Verse.AI;

// Issue #324: the right-click menu of a link offers each floor only to the pawns that can reach it. Compile with
// Issue101Generation.cs and ElevatorRides.cs (ElevatorCase), with the same parameters as aasb.elevator-rides.
//
//   aasb.travel-menu  One shaft on seven floors, asked through vanilla's own menu builder: open, blocked in the middle for
//                     one pawn and for two on either side of the block, blocked at the clicked car with stairs beside it,
//                     and stairs alone. shot=1 (rendered) saves a picture of the menu on the blocked shaft.
public sealed class TravelMenu : ElevatorCase
{
    public override string Id => "aasb.travel-menu";
    public override string Intent => "Offer each floor only to the pawns that can reach it";
    public override string[] RequiredDefs => new[] { "AB2_Elevator", "AB2_StairsUp" };

    private Pawn low, high;

    // The link's own options in the whole menu, in order.
    private List<FloatMenuOption> Menu(Building_ABStairs2 link, params Pawn[] pawns)
    {
        string[] verbs = { "AB_GoUpElevator", "AB_GoDownElevator", "AB_GoUp", "AB_GoDown" };
        return FloatMenuMakerMap.GetOptions(pawns.ToList(), link.DrawPos, out _)
            .Where(o => verbs.Any(v => o.Label.StartsWith(v.Translate()))).ToList();
    }

    // The elevator lists one option per other car; returns the floors it offers after checking the rest are disabled.
    private List<int> Offered(int clicked, List<FloatMenuOption> menu, string what)
    {
        var floors = cars[clicked].Counterparts.Select(x => ABBands.BandOf(map, x.Position)).ToList();
        string Text(int b) => "AB_GoToLevel".Translate((b > clicked ? "AB_GoUpElevator" : "AB_GoDownElevator").Translate(),
            ABBands.LevelOf(map, cars[b].Position));
        bool labels = menu.Count == floors.Count && menu.Select((o, i) =>
            o.Label == Text(floors[i]) + (o.action == null ? " (" + "NoPath".Translate() + ")" : "")).All(x => x);
        c.Check(what + ": one row per floor, a disabled one says there is no path", labels, menu.Select(o => o.Label));
        return floors.Where((b, i) => i < menu.Count && !menu[i].Disabled).OrderBy(b => b).ToList();
    }

    private void Offers(string what, int clicked, IEnumerable<int> expected, params Pawn[] pawns)
    {
        var offered = Offered(clicked, Menu(cars[clicked], pawns), what);
        c.Check(what + ": offers the right floors", offered.SequenceEqual(expected), new { offered, expected = expected.ToList() });
    }

    private FloatMenuOption Row(List<FloatMenuOption> menu, int band) =>
        menu[cars[ground].Counterparts.ToList().FindIndex(x => ABBands.BandOf(map, x.Position) == band)];

    public override void Setup(Context ctx)
    {
        base.Setup(ctx);
        low = c.SpawnPawn("low", "Colonist", At(ground, -16, 5), Faction.OfPlayer);
        high = c.SpawnPawn("high", "Colonist", At(top - 1, -16, 5), Faction.OfPlayer);
        foreach (var p in new[] { low, high })
        {
            Heal(p);
            p.drafter.Drafted = true;
        }
        c.RemoveRejectedPawnRelations();
    }

    protected override IEnumerator Run()
    {
        var all = Enumerable.Range(0, bands.bandCount).Where(b => b != ground).ToList();
        Offers("open shaft", ground, all, low);
        Offers("open shaft, two pawns", ground, all, low, high);

        int blocked = ground + 2;
        Water(blocked, true);
        Offers("blocked shaft, pawn below", ground, all.Where(b => b < blocked), low);
        // A lone pawn's click on a floor it can't reach lands on its own floor, so click the car there.
        Offers("blocked shaft, pawn above", top - 1, new[] { top }, high);
        Offers("blocked shaft, one pawn on each side", ground, all.Where(b => b != blocked), low, high);
        Place(high, At(blocked, -16, 5));
        Offers("blocked shaft, one pawn below and one on the blocked floor", ground, all.Where(b => b < blocked), low, high);
        Place(high, At(top - 1, -16, 5));
        if (c.Parameter("shot", "0") == "1")
            foreach (var x in Picture()) yield return x;

        // Each pawn goes where only it can, whichever is selected first.
        foreach (var (goes, stays, to) in new[] { (high, low, top), (low, high, ground + 1) })
        {
            // A cell reserved by the pawn that goes reads as reserved only if the option asks for the other one.
            var dest = cars[to].Position;
            var hold = JobMaker.MakeJob(JobDefOf.Goto, dest);
            map.reservationManager.Reserve(goes, hold, dest);
            var option = Row(Menu(cars[ground], stays, goes), to);
            map.reservationManager.Release(dest, goes, hold);
            c.Check($"floor {to}: the option is made for the pawn that can go", !option.Label.Contains(goes.LabelShort), option.Label);
            var before = stays.CurJob;
            var at = stays.Position;
            option.action?.Invoke();
            c.Check($"floor {to}: only the pawn that can go is ordered", goes.CurJobDef == JobDefOf.Goto
                && goes.CurJob.targetA.Cell == dest && stays.CurJob == before,
                new { goes = goes.CurJob?.ToString(), stays = stays.CurJob?.ToString(), dest = dest.ToString() });
            foreach (var x in Until(() => goes.Position == dest, 1500)) yield return x;
            c.Check($"floor {to}: it gets there and the other one stays", goes.Position == dest && stays.Position == at,
                new { goes = goes.Position.ToString(), stays = stays.Position.ToString() });
        }
        Water(blocked, false);

        // The clicked car is blocked, but stairs beside it lead to the floors above.
        Place(low, At(ground, -16, 5));
        var stairs = Link("AB2_StairsUp", At(ground, -8, 0));
        Water(ground, true);
        Offers("clicked car blocked, stairs beside it", ground, all.Where(b => b > ground), low);
        Row(Menu(cars[ground], low), top).action?.Invoke();
        foreach (var x in Until(() => low.Position == cars[top].Position, 2000)) yield return x;
        c.Check("clicked car blocked: the order goes round by the stairs", low.Position == cars[top].Position, low.Position.ToString());
        Water(ground, false);

        cars[0].Destroy();
        Place(low, At(ground, -12, 5));
        Place(high, At(ground, -11, 5));
        var far = stairs.Counterparts.Single();
        var goal = ABLinkApproach.DisembarkCell(far);
        var menu = Menu(stairs, low, high);
        c.Check("stairs: one option, up", menu.Count == 1 && !menu[0].Disabled && menu[0].Label == "AB_GoUp".Translate(), menu.Select(o => o.Label));
        menu[0].action?.Invoke();
        c.Check("stairs: both pawns are sent to the tile in front of the far end", goal.IsValid
            && new[] { low, high }.All(p => p.CurJobDef == JobDefOf.Goto && p.CurJob.targetA.Cell == goal), goal.ToString());
        foreach (var x in Until(() => ABBands.BandOf(map, low.Position) == ground + 1 && ABBands.BandOf(map, high.Position) == ground + 1, 1500))
            yield return x;
        c.Check("stairs: both arrive", ABBands.BandOf(map, low.Position) == ground + 1 && ABBands.BandOf(map, high.Position) == ground + 1);
        Place(low, At(ground, -12, 5));
        stairs.SetForbidden(true, false);
        menu = Menu(stairs, low);
        c.Check("forbidden stairs: one disabled option", menu.Count == 1 && menu[0].Disabled
            && menu[0].Label == "AB_GoUp".Translate() + " (" + "NoPath".Translate() + ")", menu.Select(o => o.Label));
    }

    private IEnumerable Picture()
    {
        ABBandView.SetBand(map, ground);
        CameraJumper.TryJump(cars[ground].Position, map);
        Find.CameraDriver.SetRootPosAndSize(cars[ground].DrawPos, 12f);
        Find.Selector.ClearSelection();
        Find.Selector.Select(low, false, false);
        for (int i = 0; i < 30; i++) yield return null;
        var menu = new FloatMenuMap(Menu(cars[ground], low), low.LabelCap, cars[ground].DrawPos) { vanishIfMouseDistant = false };
        Find.WindowStack.Add(menu);
        menu.windowRect.position = new Vector2(UI.screenWidth / 2f + 60f, UI.screenHeight / 2f - 60f);
        for (int i = 0; i < 20; i++) yield return null;
        ScreenCapture.CaptureScreenshot(Path.Combine(c.Output, "menu.png"));
        for (int i = 0; i < 20; i++) yield return null;
        menu.Close(false);
    }
}

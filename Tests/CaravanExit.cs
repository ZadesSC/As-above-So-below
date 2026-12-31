using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using AsAboveSoBelow;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Rwtf;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;

// Issue #433: the exit spot the Form Caravan dialog picks. Build with Tests/FloorEdges.cs in the same adapter: it
// holds the fixtures, the frame loop and ArrivalRoutes. Every order goes through the dialog's own accept method.
//
//   aasb.caravan-exit          Sealed ground floor with a five-cell gap in its south side, and stairs into a basement
//                              room on the stack's west side. Both edge modes, a destination in each direction.
//   aasb.caravan-exit.leave    A ground-only caravan starting in that basement room walks out through the gap.
//   aasb.caravan-exit.vanilla  An ordinary one-floor map: caravans form, and the small-yard refusal is vanilla's own.
public abstract class CaravanExitCase : FloorEdgesCase
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private static readonly List<string> messages = new List<string>();
    private Harmony messageHarmony;
    protected List<Pawn> pawns;

    public override string[] RequiredDefs => new[] { "AB2_LadderUp", "Granite" };

    protected static readonly Rot4[] Sides = { Rot4.North, Rot4.East, Rot4.South, Rot4.West };

    protected sealed class Order
    {
        public bool Formed;
        public string Message;
        public IntVec3 Exit = IntVec3.Invalid;
        public IntVec3 Pack = IntVec3.Invalid;
        public bool AllReach;
        public Lord Lord;
        public object Row(Map map, string side) => new
        {
            side, Formed, AllReach, exit = Exit.ToString(), exitFloor = Exit.IsValid ? ABBands.BandOf(map, Exit) : -1,
            pack = Pack.ToString(), Message,
        };
    }

    private static void MessagePrefix(string text) => messages.Add(text);

    protected void Start(IntVec3 at)
    {
        messageHarmony = new Harmony("aasb.test.caravan-exit");
        foreach (var m in typeof(Messages).GetMethods().Where(x => x.Name == "Message"
            && x.GetParameters()[0].ParameterType == typeof(string)))
            messageHarmony.Patch(m, prefix: new HarmonyMethod(typeof(CaravanExitCase), nameof(MessagePrefix)));
        pawns = Enumerable.Range(0, 3).Select(_ => MakePawn(Faction.OfPlayer, at, PawnKindDefOf.Colonist)).ToList();
        foreach (var p in pawns)
        {
            if (p.needs?.rest != null) p.needs.rest.CurLevel = 1f;
            if (p.needs?.food != null) p.needs.food.CurLevel = p.needs.food.MaxLevel;
        }
    }

    private void Put(IntVec3[] cells)
    {
        for (int i = 0; i < cells.Length; i++)
        {
            pawns[i].Position = cells[i];
            pawns[i].Notify_Teleported();
            // Many orders are given in one tick, which would trip the ten-jobs-in-a-tick error.
            AccessTools.Field(typeof(Pawn_JobTracker), "jobsGivenThisTick").SetValue(pawns[i].jobs, 0);
        }
    }

    private Dialog_FormCaravan Dialog(List<Pawn> going, Rot4 side)
    {
        var neighbours = new List<PlanetTile>();
        Find.WorldGrid.GetTileNeighbors(Map.Tile, neighbours);
        var tile = neighbours.OrderBy(t =>
            Mathf.Abs(Mathf.DeltaAngle(Find.WorldGrid.GetHeadingFromTo(Map.Tile, t), side.AsAngle))).First();
        var dialog = new Dialog_FormCaravan(Map);
        typeof(Dialog_FormCaravan).GetMethod("CalculateAndRecacheTransferables", Any).Invoke(dialog, null);
        typeof(Dialog_FormCaravan).GetField("startingTile", Any).SetValue(dialog, tile);
        typeof(Dialog_FormCaravan).GetField("destinationTile", Any).SetValue(dialog, tile);
        foreach (var t in dialog.transferables.Where(t => t.AnyThing is Pawn))
            t.AdjustTo(t.things.Count(x => going.Contains(x as Pawn)));
        return dialog;
    }

    protected Order Send(Rot4 side, params IntVec3[] cells)
    {
        Put(cells);
        var going = pawns.Take(cells.Length).ToList();
        var dialog = Dialog(going, side);
        messages.Clear();
        var order = new Order { Formed = (bool)typeof(Dialog_FormCaravan).GetMethod("TryFormAndSendCaravan", Any).Invoke(dialog, null) };
        order.Message = string.Join(" | ", messages);
        order.Lord = going[0].GetLord();
        if (order.Formed && order.Lord?.LordJob is LordJob_FormAndSendCaravan job)
        {
            order.Exit = job.ExitSpot;
            order.Pack = (IntVec3)typeof(LordJob_FormAndSendCaravan).GetField("meetingPoint", Any).GetValue(job);
            order.AllReach = going.All(p => p.CanReach(order.Exit, PathEndMode.Touch, Danger.Deadly));
        }
        return order;
    }

    /// <summary>One order per destination side, each cancelled again. All must satisfy <paramref name="good"/>.</summary>
    protected void Orders(string label, Func<Order, bool> good, params IntVec3[] cells)
    {
        bool pass = true;
        var rows = new List<object>();
        foreach (var side in Sides)
        {
            var order = Send(side, cells);
            if (order.Lord != null)
                CaravanFormingUtility.StopFormingCaravan(order.Lord);
            pass &= good(order);
            rows.Add(order.Row(Map, side.ToStringHuman()));
        }
        Ctx.Check(label, pass, rows);
    }

    /// <summary>The dialog's last resort: the edge cell on one side that most colonists can reach.</summary>
    protected IntVec3 LastResort(Rot4 side, params IntVec3[] cells)
    {
        Put(cells);
        var going = pawns.Take(cells.Length).ToList();
        var args = new object[] { going, false, side, IntVec3.Invalid };
        typeof(Dialog_FormCaravan).GetMethod("TryFindExitSpot", Any, null,
            new[] { typeof(List<Pawn>), typeof(bool), typeof(Rot4), typeof(IntVec3).MakeByRefType() }, null)
            .Invoke(Dialog(going, side), args);
        return (IntVec3)args[3];
    }

    /// <summary>A walled yard of 40 cells with one door around the five-cell gap at (x, z).</summary>
    protected void Yard(int x, int z)
    {
        var box = CellRect.FromLimits(x - 1, z + 2, x + 5, z + 8);
        foreach (var cell in CellRect.FromLimits(x - 2, z + 2, x + 6, z + 9))
            FloorEdgesFixture.Clear(Map, cell);
        foreach (var cell in box.Cells.Where(c => c.x == box.minX || c.x == box.maxX || c.z == box.maxZ))
        {
            var def = cell.z == box.maxZ && cell.x == x + 2 ? ThingDefOf.Door : ThingDefOf.Wall;
            var thing = ThingMaker.MakeThing(def, ThingDefOf.Steel);
            thing.SetFactionDirect(Faction.OfPlayer);
            GenSpawn.Spawn(thing, cell, Map);
        }
        Map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
    }

    protected void PackingSpot(IntVec3 at) =>
        GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.CaravanPackingSpot), at, Map).SetFactionDirect(Faction.OfPlayer);

    protected static bool ByGap(Order o) => o.Formed && o.AllReach && OnGap(o.Exit);

    protected static bool NoPackingSpot(Order o) =>
        !o.Formed && o.Message.Contains("CaravanCouldNotFindPackingSpot".Translate("|").ToString().Split('|')[0]);

    public override void Teardown(Context c)
    {
        messageHarmony?.UnpatchAll(messageHarmony.Id);
        base.Teardown(c);
    }
}

public sealed class CaravanExitScenario : CaravanExitCase
{
    public override string Id => "aasb.caravan-exit";
    public override string Intent => "The Form Caravan dialog picks an exit on an offered floor that the caravan can reach";

    protected override void Arrange(Context c)
    {
        IntVec3 At(int x, int z) => new IntVec3(x, 0, z);
        var byGap = new[] { At(100, 75), At(101, 75), At(102, 76) };
        var byStairs = new[] { At(6, 95), At(6, 96), At(6, 97) };
        var sideRoom = new[] { At(4, 32), At(4, 33), At(4, 34) };
        var split = new[] { At(100, 75), At(101, 75), At(22, 22) };
        bool Basement(Order o) => o.Formed && o.AllReach && o.Exit.x == 0 && ABBands.BandOf(Map, o.Exit) == 0;

        Do(() =>
        {
            FloorEdgesFixture.Link(c, "AB2_LadderUp", At(3, 32));
            Start(byGap[0]);

            ABFloorEdges.ApplyMode(ABEdgeMode.GroundFloorOnly);
            Orders("ground only: a group by the gap leaves by it", ByGap, byGap);
            Orders("ground only: a group beside the basement stairs leaves by the gap", ByGap, byStairs);
            Orders("ground only: a group in the basement side room leaves by the gap", ByGap, sideRoom);
            Orders("ground only: a group split over two floors leaves by the gap", ByGap, split);
            var last = Sides.Select(side => LastResort(side, byStairs)).ToArray();
            c.Check("ground only: the last resort offers the gap to the south and nothing elsewhere",
                OnGap(last[2]) && !last[0].IsValid && !last[1].IsValid && !last[3].IsValid, last.Select(x => x.ToString()).ToArray());

            ABFloorEdges.ApplyMode(ABEdgeMode.AllFloors);
            Orders("all floors: a group in the basement side room leaves by the basement", Basement, sideRoom);
            Orders("all floors: a split group leaves by the gap its majority stands at", ByGap, split);
            last = Sides.Select(side => LastResort(side, byStairs)).ToArray();
            c.Check("all floors: the last resort offers the gap to the south and the basement room to the west",
                OnGap(last[2]) && last[3].x == 0 && ABBands.BandOf(Map, last[3]) == 0, last.Select(x => x.ToString()).ToArray());

            // One pawn above the ground and one below. Their average lies on the ridge only when taken on the upper floor.
            ArrivalRoutes.Build(c);
            Orders("all floors: a tie between the floors above and below goes to the upper one",
                o => o.Formed && o.AllReach && ArrivalRoutes.OnRidgeEdge(o.Exit), At(170, 130), At(117, 58));

            // Vanilla wants an outdoor area of 60 cells on the map edge to pack in; the yard has 40.
            Yard(FloorEdgesFixture.GapMinX, FloorEdgesFixture.GroundMinZ);
            var outside = new[] { At(102, 76), At(103, 76), At(101, 76) };
            Orders("all floors: a small yard packs on another floor and leaves by the gap",
                o => ByGap(o) && ABBands.BandOf(Map, o.Pack) != 1, outside);
            ABFloorEdges.ApplyMode(ABEdgeMode.GroundFloorOnly);
            Orders("ground only: a small yard has no packing spot, as in vanilla", NoPackingSpot, outside);
            PackingSpot(At(102, 80));
            Orders("ground only: a placed packing spot lets the caravan form", ByGap, outside);
        });
    }

    protected override void Verify(Context c) => Dismiss(pawns);
}

public sealed class CaravanExitLeaveScenario : CaravanExitCase
{
    public override string Id => "aasb.caravan-exit.leave";
    public override string Intent => "Ground floor only: a caravan formed in a basement edge room leaves by the ground floor";
    private Order order;

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            FloorEdgesFixture.Link(c, "AB2_LadderUp", new IntVec3(3, 0, 32));
            Start(new IntVec3(4, 0, 32));
            ABFloorEdges.ApplyMode(ABEdgeMode.GroundFloorOnly);
        });
        View(new IntVec3(8, 0, 34), 12f);
        Do(() =>
        {
            order = Send(Rot4.North, new IntVec3(4, 0, 32), new IntVec3(4, 0, 33), new IntVec3(4, 0, 34));
            c.Check("the caravan forms with an exit in the gap", ByGap(order), order.Row(Map, "North"));
        });
        Shot("ordered");
        Until("caravan close to an edge or refused", () => !order.Formed || pawns.Any(p => !p.Spawned || p.Position.InHorDistOf(order.Exit, 8f)), 6000);
        Do(() => { if (order.Formed) c.Event("near-exit", pawns.Select(Describe).ToArray()); });
        View(new IntVec3(102, 0, 72), 14f);
        Shot("gap");
        Until("caravan left or was refused", () => !order.Formed || pawns.All(p => !p.Spawned), 6000);
    }

    protected override void Verify(Context c)
    {
        c.Check("the whole caravan left the map", pawns.All(p => p.GetCaravan() != null), pawns.Select(Describe).ToArray());
        Dismiss(pawns);
    }
}

public sealed class CaravanExitVanillaScenario : CaravanExitCase
{
    public override string Id => "aasb.caravan-exit.vanilla";
    public override string Intent => "One-floor map: caravans form as in vanilla, and a small exit yard is refused by vanilla's own packing rule";
    public override FixtureProvider Fixture => new VanillaEdgesFixture();

    protected override void Arrange(Context c)
    {
        Do(() =>
        {
            var all = CellRect.WholeMap(Map);
            foreach (var cell in all)
            {
                FloorEdgesFixture.Clear(Map, cell);
                Map.terrainGrid.SetTerrain(cell, c.Def<TerrainDef>("Gravel"));
                Map.roofGrid.SetRoof(cell, null);
                Map.fogGrid.Unfog(cell);
            }
            foreach (var cell in all.Cells.Where(x => !all.ContractedBy(2).Contains(x) && !(x.z <= 1 && x.x >= 50 && x.x <= 54)))
                GenSpawn.Spawn(c.Def<ThingDef>("Granite"), cell, Map);
            Map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            bool Gap(Order o) => o.Formed && o.AllReach && o.Exit.z == 0 && o.Exit.x >= 50 && o.Exit.x <= 54;
            var group = new[] { new IntVec3(52, 0, 12), new IntVec3(53, 0, 12), new IntVec3(51, 0, 12) };
            Start(group[0]);
            Orders("one floor: the caravan leaves by the gap", Gap, group);
            Yard(50, 0);
            Orders("one floor: a small yard has no packing spot", NoPackingSpot, group);
            PackingSpot(new IntVec3(52, 0, 16));
            Orders("one floor: a placed packing spot lets the caravan form", Gap, group);
        });
    }

    protected override void Verify(Context c) => Dismiss(pawns);
}

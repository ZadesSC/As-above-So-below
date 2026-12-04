using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AsAboveSoBelow;
using HarmonyLib;
using RimWorld;
using Rwtf;
using UnityEngine;
using Verse;

// Issue #14: carriers only join floors where an enabled column stands on the lower floor.
// Standalone rwtf adapter (Harmony + this mod). Host config: fixtureMode "scenario", progression
// "native-frames-v1", fixtureContract mirrors ColumnEdgesFixture.Contract. Set parameter "media" to "1"
// on a `--rendered` run to save screenshots.
//
//   aasb.column-edges.power  Vanilla power on four floors. Stack A (x=20): columns on floors 0 and 2 keep
//                            0-1 and 2-3 apart; a floor-1 column joins all four; switching it off or
//                            deconstructing it splits 2-3 off with their own battery; removing the floor-0
//                            column leaves 1-3 live. Stack B (x=34): upper column built first, then the one
//                            below. Stack C (x=46): floor-1 column switched off. The reload checks A split
//                            (columns on 0 and 2), B joined and C split. Stack D (x=60): a lone column switched
//                            off and removed, so both its carriers despawn.
//   aasb.column-edges.pipes  Needs at least one of Dubs Bad Hygiene (sewage, x=20), Dubs Central Heating
//                            (heating, x=34) or VE Chemfuel (chemfuel, x=48); run each alone, since DBH and DCH
//                            together share DubCore and fail rwtf's input identity. On four floors: columns on 0
//                            and 2 keep 0-1 and 2-3 apart, a floor-1 column joins them, switching it off or
//                            deconstructing it splits them again, removing the floor-0 column leaves 1-3 joined.
//                            A lone stack (x+6, floors 0-2) has one column switched off and removed, then the
//                            upper column built before the lower one, then the floor-1 column switched off.
//                            Two more stacks per network (z=34) are reload cases for carriers that load before
//                            their column: columns built bottom, top, then middle (x+3), and three columns with
//                            the middle one removed and rebuilt (x+8). The reload checks every stack. Every net
//                            check also needs exactly one registered net to list the floor's probe pipe or
//                            conduit, and after every settle and after the reload the whole host manager must be
//                            consistent (no comp in two nets, none stranded, VE's net count in sync).

public sealed class ColumnEdgesFixture : FixtureProvider
{
    internal const int Floors = 4;

    public override FixtureContract Contract => new FixtureContract
    {
        Id = "aasb-column-edges",
        Version = "1",
        Intent = "Four cleared floors for utility column power stacks",
        HorizonTicks = 6000,
        Capabilities = new[] { "generated-map", "environment", "save-reload" },
        Interventions = new[] { "manual-four-band-layout", "controlled-floor", "storyteller-disabled",
            "fixed-weather-temperature", "ambient-wildlife-disabled", "completed-electricity-research" },
        Invariants = new Dictionary<string, double> { { "bands", Floors }, { "width", 64 * Floors } }
    };

    public override void Setup(Context c)
    {
        var settings = ABMod.Settings;
        var previous = settings.multiLevel;
        settings.multiLevel = false;
        try
        {
            new MapRecipe { Size = 64 * Floors, Biome = "Desert", Weather = "Clear", Temperature = 21 }.Generate(c);
        }
        finally
        {
            settings.multiLevel = previous;
        }
        c.ConfigureEnvironment(new EnvironmentPolicy
        {
            Weather = "Clear", OutdoorC = 21, Storyteller = false,
            RandomDiseases = false, RandomMentalStates = false, SuppressWildlife = true
        });

        var map = c.Map;
        var bands = map.GetComponent<ABBandMap>();
        bands.Setup(Floors, 62, 0);
        AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABBandedGeneration"), "Carve")
            .Invoke(null, new object[] { map, bands });
        bands.FinalizeInit();

        var roofSync = AccessTools.Field(AccessTools.TypeByName("AsAboveSoBelow.ABSkySync"), "Suspended");
        var previousRoofSync = roofSync.GetValue(null);
        roofSync.SetValue(null, true);
        try
        {
            for (int floor = 0; floor < Floors; floor++)
            {
                foreach (var cell in Cleared(floor))
                {
                    foreach (var thing in cell.GetThingList(map).ToArray())
                    {
                        if (thing is Pawn) continue;
                        if (thing.def.destroyable) thing.Destroy();
                        else thing.DeSpawn();
                    }
                    map.roofGrid.SetRoof(cell, null);
                    map.terrainGrid.SetTerrain(cell, c.Def<TerrainDef>(floor == 0 ? "Concrete" : "AB_RoofSurface"));
                    map.fogGrid.Unfog(cell);
                }
            }
            // Supports first, then roofs: a roof set while its supports are missing can be
            // queued to collapse, which crushes the probe pipes on that floor.
            for (int floor = 0; floor < Floors - 1; floor++)
            {
                foreach (int x in new[] { 15, 21, 27, 33, 39, 45, 51, 57, 63, 69 })
                {
                    foreach (int z in new[] { 26, 36 })
                    {
                        var support = ThingMaker.MakeThing(c.Def<ThingDef>("Column"), ThingDefOf.Steel);
                        support.SetFaction(Faction.OfPlayer);
                        GenSpawn.Spawn(support, new IntVec3(x, 0, z + 64 * floor), map);
                    }
                }
                // A roof keeps the floor above solid, so things placed there stay put.
                foreach (var cell in Cleared(floor))
                    map.roofGrid.SetRoof(cell, RoofDefOf.RoofConstructed);
            }
        }
        finally
        {
            roofSync.SetValue(null, previousRoofSync);
        }
        foreach (var research in c.Def<ThingDef>("PowerConduit").researchPrerequisites ?? new List<ResearchProjectDef>())
        {
            if (!research.IsFinished)
                Find.ResearchManager.FinishProject(research, false, null, false);
        }
        map.roofCollapseBuffer.Clear();
        map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
    }

    private static CellRect Cleared(int floor) => new CellRect(14, 20 + 64 * floor, 56, 22);

    public override void Validate(Context c, string stage)
    {
        var bands = c.Map.GetComponent<ABBandMap>();
        bool passed = c.Map.Size.x == 64 * Floors && bands.Banded && bands.bandCount == Floors && bands.Slot == 64;
        c.Check("four-floor fixture " + stage, passed);
        c.Event("fixture-validation", new { stage, supported = true, passed, invariants = Contract.Invariants });
    }
}

public sealed class ColumnEdgesPowerScenario : Rwtf.Scenario
{
    private const int StackA = 20, StackB = 34, StackC = 46, StackD = 60;

    private readonly List<(string label, Func<bool> run, int max)> steps = new List<(string, Func<bool>, int)>();
    private readonly List<string> timedOut = new List<string>();
    private readonly List<string> missingShots = new List<string>();
    private Context ctx;
    private bool media;
    private int step, frames, wait;
    private string pendingShot, writing;
    private int writeFrames;
    private bool priorPause;

    public override string Id => "aasb.column-edges.power";
    public override string Intent => "Utility column edges need an enabled lower column; vanilla power splits and joins with them";
    public override string ProgressionMode => "native-frames-v1";
    public override string EvidenceLevel => "direct-api";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };
    public override string[] RequiredDefs => new[] { "AB_ColumnPower", "PowerConduit", "StandingLamp", "Battery", "WoodFiredGenerator" };
    public override FixtureProvider Fixture => new ColumnEdgesFixture();

    private static Map Map => Find.CurrentMap;

    private static IntVec3 ColumnCell(int x, int floor) => new IntVec3(x, 0, 30 + 64 * floor);

    public override void Setup(Context c)
    {
        ctx = c;
        media = c.Parameter("media") == "1";
        priorPause = Prefs.PauseOnLoad;
        Prefs.PauseOnLoad = false;
        // Late evening, so lamp light and the no-power icon read in screenshots.
        Find.TickManager.gameStartAbsTick += ((22 - GenLocalDate.HourOfDay(c.Map) + 24) % 24) * GenDate.TicksPerHour;

        for (int floor = 0; floor < 4; floor++)
            Floor(c, StackA, floor);
        for (int floor = 0; floor < 3; floor++)
        {
            Floor(c, StackB, floor);
            Floor(c, StackC, floor);
            Floor(c, StackD, floor);
        }
        foreach (int x in new[] { StackA, StackB, StackC })
        {
            var generator = (ThingWithComps)Place(c, "WoodFiredGenerator", new IntVec3(x + 4, 0, 30));
            generator.GetComp<CompRefuelable>().Refuel(10000f);
        }

        // Step 1: columns on floors 0 and 2 only.
        Do(() => { Column(StackA, 0); Column(StackA, 2); });
        Settle();
        Lamps(() => false); // the floor-2 lamp must stay dark for the whole wait
        Do(() =>
        {
            CheckCarriers("1 carriers on floors 0-3", StackA, 0, 1, 2, 3);
            CheckNets("1 columns on 0 and 2: floors 0-1 joined", StackA, new[] { 0, 1 });
            CheckNets("1 columns on 0 and 2: floors 2-3 joined", StackA, new[] { 2, 3 });
            CheckApart("1 columns on 0 and 2: floor 1 and floor 2 are separate nets", StackA, 1, 2);
            ctx.Check("1 floor-1 lamp lit from the generator", LampOn(StackA, 1));
            ctx.Check("1 floor-2 lamp dark", !LampOn(StackA, 2));
        });
        Shots("1-split", StackA, 1, 2);

        // Step 2: a floor-1 column joins all four floors.
        Do(() => Column(StackA, 1));
        Settle();
        Lamps(() => LampOn(StackA, 2));
        Do(() =>
        {
            CheckNets("2 floor-1 column joins floors 0-3", StackA, new[] { 0, 1, 2, 3 });
            ctx.Check("2 floor-2 lamp lit", LampOn(StackA, 2));
            var battery = (ThingWithComps)Place(ctx, "Battery", new IntVec3(StackA + 4, 0, 30 + 64 * 3));
            battery.GetComp<CompPowerBattery>().SetStoredEnergyPct(1f);
        });
        Shots("2-joined", StackA, 1, 2);

        // Step 3: switch the floor-1 column's power off; both shared carriers stay.
        Do(() => ToggleOff(StackA, 1));
        Settle();
        Lamps(() => AllLit(StackA));
        Do(() =>
        {
            CheckCarriers("3 carriers stay on floors 0-3", StackA, 0, 1, 2, 3);
            CheckSplit("3 floor-1 column off", StackA);
        });
        Shots("3-toggled-off", StackA, 1, 2);
        Do(() => ToggleOn(StackA, 1));
        Settle();
        Do(() => CheckNets("3 floor-1 column back on rejoins floors 0-3", StackA, new[] { 0, 1, 2, 3 }));
        Shots("3-toggled-on", StackA, 1, 2);

        // Step 4: deconstruct the floor-1 column, then rebuild it and remove the floor-0 one.
        Do(() => Deconstruct(StackA, 1));
        Settle();
        Lamps(() => AllLit(StackA));
        Do(() =>
        {
            CheckCarriers("4 carriers stay on floors 0-3", StackA, 0, 1, 2, 3);
            CheckSplit("4 floor-1 column deconstructed", StackA);
        });
        Do(() => Column(StackA, 1));
        Settle();
        Do(() => CheckNets("4 rebuilt floor-1 column rejoins floors 0-3", StackA, new[] { 0, 1, 2, 3 }));
        Do(() => Deconstruct(StackA, 0));
        Settle();
        Lamps(() => AllLit(StackA));
        Do(() =>
        {
            ctx.Check("4 floor-0 carrier removed", Carrier(StackA, 0) == null);
            CheckNets("4 floor-0 column gone: floors 1-3 keep one net", StackA, new[] { 1, 2, 3 });
            CheckApart("4 floor-0 column gone: floor 0 separate", StackA, 0, 1);
            ctx.Check("4 floors 1-3 lamps lit from the floor-3 battery",
                LampOn(StackA, 1) && LampOn(StackA, 2) && LampOn(StackA, 3));
            ctx.Check("4 floor-0 lamp lit from the generator", LampOn(StackA, 0));
        });
        Shots("4-floor0-removed", StackA, 0, 1);

        // Back to the issue's shape for the reload: columns on floors 0 and 2.
        Do(() => Column(StackA, 0));
        Settle();
        Do(() => Deconstruct(StackA, 1));
        Settle();
        Do(() =>
        {
            CheckNets("4 columns on 0 and 2 again: floors 0-1 joined", StackA, new[] { 0, 1 });
            CheckNets("4 columns on 0 and 2 again: floors 2-3 joined", StackA, new[] { 2, 3 });
            CheckApart("4 columns on 0 and 2 again: floor 1 and floor 2 separate", StackA, 1, 2);
        });

        // Step 5: upper column first, then the one below it.
        Do(() => Column(StackB, 1));
        Settle();
        Do(() =>
        {
            CheckNets("5 lone floor-1 column joins floors 1-2", StackB, new[] { 1, 2 });
            CheckApart("5 floor 0 separate before its column", StackB, 0, 1);
        });
        Do(() => Column(StackB, 0));
        Settle();
        Lamps(() => LampOn(StackB, 2));
        Do(() =>
        {
            CheckNets("5 floor-0 column added below: floors 0-2 one net", StackB, new[] { 0, 1, 2 });
            ctx.Check("5 floor-2 lamp lit", LampOn(StackB, 2));
        });

        // Stack C: a switched-off column for the reload.
        Do(() => { Column(StackC, 0); Column(StackC, 1); });
        Settle();
        Do(() => ToggleOff(StackC, 1));
        Settle();
        Do(() =>
        {
            CheckNets("C floor-1 off: floors 0-1 joined", StackC, new[] { 0, 1 });
            CheckApart("C floor-1 off: floor 2 separate", StackC, 1, 2);
        });
        // Stack D: a lone column whose carriers both despawn when it is switched off or removed.
        Do(() => Column(StackD, 0));
        Settle();
        Do(() =>
        {
            CheckNets("D lone floor-0 column joins floors 0-1", StackD, new[] { 0, 1 });
            CheckApart("D lone floor-0 column: floor 2 separate", StackD, 1, 2);
        });
        Do(() => ToggleOff(StackD, 0));
        Settle();
        Do(() =>
        {
            ctx.Check("D lone column off: no carriers left", Carrier(StackD, 0) == null && Carrier(StackD, 1) == null);
            CheckApart("D lone column off: floors 0 and 1 separate", StackD, 0, 1);
        });
        Do(() => ToggleOn(StackD, 0));
        Settle();
        Do(() => CheckNets("D lone column back on joins floors 0-1", StackD, new[] { 0, 1 }));
        Do(() => Deconstruct(StackD, 0));
        Settle();
        Do(() =>
        {
            ctx.Check("D lone column removed: no carriers left", Carrier(StackD, 0) == null && Carrier(StackD, 1) == null);
            CheckApart("D lone column removed: floors 0 and 1 separate", StackD, 0, 1);
        });

        Shots("pre-save", StackA, 1, 2);
    }

    // ---- layout ----

    private static void Floor(Context c, int x, int floor)
    {
        int z = 30 + 64 * floor;
        Place(c, "PowerConduit", new IntVec3(x + 1, 0, z));
        Place(c, "PowerConduit", new IntVec3(x + 2, 0, z));
        // Generators and batteries transmit, so they join at x + 4 through this conduit.
        Place(c, "PowerConduit", new IntVec3(x + 3, 0, z));
        Place(c, "StandingLamp", new IntVec3(x + 2, 0, z + 2));
    }

    private static Thing Place(Context c, string def, IntVec3 cell)
    {
        var thingDef = c.Def<ThingDef>(def);
        var thing = ThingMaker.MakeThing(thingDef, thingDef.MadeFromStuff ? GenStuff.DefaultStuffFor(thingDef) : null);
        thing.SetFaction(Faction.OfPlayer);
        return GenSpawn.Spawn(thing, cell, Map);
    }

    private static void Column(int x, int floor)
    {
        var def = DefDatabase<ThingDef>.GetNamed("AB_ColumnPower");
        var column = (Building_ABColumn)ThingMaker.MakeThing(def, def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null);
        column.SetFaction(Faction.OfPlayer);
        GenSpawn.Spawn(column, ColumnCell(x, floor), Map);
    }

    private static Building_ABColumn ColumnAt(int x, int floor) =>
        ColumnCell(x, floor).GetThingList(Map).OfType<Building_ABColumn>().FirstOrDefault();

    private void Deconstruct(int x, int floor) => ColumnAt(x, floor).Destroy(DestroyMode.Deconstruct);

    private Command_Toggle PowerToggle(int x, int floor)
    {
        string label = DefDatabase<ThingDef>.GetNamed("PowerConduit").LabelCap;
        return ColumnAt(x, floor).GetGizmos().OfType<Command_Toggle>()
            .FirstOrDefault(g => g.defaultLabel != null && g.defaultLabel.Contains(label));
    }

    private void ToggleOff(int x, int floor)
    {
        var toggle = PowerToggle(x, floor);
        ctx.Check($"toggle found on {x}/{floor} and on", toggle != null && toggle.isActive());
        toggle?.toggleAction();
    }

    private void ToggleOn(int x, int floor)
    {
        var toggle = PowerToggle(x, floor);
        ctx.Check($"toggle found on {x}/{floor} and off", toggle != null && !toggle.isActive());
        toggle?.toggleAction();
    }

    // ---- observation ----

    private static CompPower Probe(int x, int floor) =>
        new IntVec3(x + 1, 0, 30 + 64 * floor).GetThingList(Map)
            .Select(t => (t as ThingWithComps)?.GetComp<CompPower>()).FirstOrDefault(p => p != null);

    private static PowerNet Net(int x, int floor) => Probe(x, floor)?.PowerNet;

    private static Thing Carrier(int x, int floor) =>
        ColumnCell(x, floor).GetThingList(Map).FirstOrDefault(t => ABColumnNetworks.IsCarrier(t.def));

    private static CompPowerTrader Lamp(int x, int floor) =>
        new IntVec3(x + 2, 0, 32 + 64 * floor).GetThingList(Map)
            .Select(t => (t as ThingWithComps)?.GetComp<CompPowerTrader>()).FirstOrDefault(p => p != null);

    private static string Generator(int x)
    {
        var g = new IntVec3(x + 4, 0, 30).GetThingList(Map).OfType<ThingWithComps>().FirstOrDefault(t => t.def.defName == "WoodFiredGenerator");
        var p = g?.GetComp<CompPowerTrader>();
        return g == null ? "none" : $"out={p?.PowerOutput} on={p?.PowerOn} net={(p?.PowerNet == null ? 0 : p.PowerNet.GetHashCode())} parent={p?.connectParent?.parent} parentNet={p?.connectParent?.PowerNet?.GetHashCode()} fuel={g.GetComp<CompRefuelable>()?.Fuel} pos={g.Position}";
    }

    private static bool LampOn(int x, int floor) => Lamp(x, floor)?.PowerOn == true;

    /// <summary>Registered nets that list the floor's conduit.</summary>
    private static int Holders(int x, int floor)
    {
        var probe = Probe(x, floor);
        return probe == null ? -1 : Map.powerNetManager.AllNetsListForReading.Count(n => n.transmitters.Contains(probe));
    }

    /// <summary>Exactly one registered net lists the floor's conduit, and it is the conduit's own
    /// net, so no floor is stranded or double counted.</summary>
    private static bool Live(int x, int floor)
    {
        var probe = Probe(x, floor);
        var net = probe?.PowerNet;
        return net != null && Holders(x, floor) == 1 && Map.powerNetManager.AllNetsListForReading.Contains(net)
            && net.transmitters.Contains(probe);
    }

    private object Describe(int x, IEnumerable<int> floors) => floors.Select(f => new
    {
        floor = f,
        net = Net(x, f) == null ? 0 : Net(x, f).GetHashCode(),
        live = Live(x, f),
        holders = Holders(x, f),
        lamp = LampOn(x, f),
        lampNet = Lamp(x, f)?.PowerNet == null ? 0 : Lamp(x, f).PowerNet.GetHashCode(),
        gain = Net(x, f)?.CurrentEnergyGainRate() ?? 0f,
        lampOut = Lamp(x, f)?.PowerOutput ?? -1f,
        lampParent = Lamp(x, f)?.connectParent?.parent?.ToString(),
        gen = f == 0 ? Generator(x) : null,
        stored = Net(x, f)?.CurrentStoredEnergy() ?? 0f,
        carrier = Carrier(x, f) != null,
        column = ColumnAt(x, f) != null
    }).ToArray();

    private void CheckNets(string name, int x, int[] floors)
    {
        var first = Net(x, floors[0]);
        bool pass = floors.All(f => Live(x, f) && ReferenceEquals(Net(x, f), first));
        ctx.Check(name, pass, Describe(x, Enumerable.Range(0, x == StackA ? 4 : 3)));
    }

    private void CheckApart(string name, int x, int a, int b)
    {
        bool pass = Live(x, a) && Live(x, b) && !ReferenceEquals(Net(x, a), Net(x, b));
        ctx.Check(name, pass, Describe(x, Enumerable.Range(0, x == StackA ? 4 : 3)));
    }

    private void CheckSplit(string name, int x)
    {
        CheckNets(name + ": floors 0-1 joined", x, new[] { 0, 1 });
        CheckNets(name + ": floors 2-3 joined", x, new[] { 2, 3 });
        CheckApart(name + ": floors 1 and 2 separate", x, 1, 2);
        ctx.Check(name + ": floors 2-3 run on the floor-3 battery", LampOn(x, 2) && LampOn(x, 3));
        ctx.Check(name + ": floors 0-1 still lit", LampOn(x, 0) && LampOn(x, 1));
    }

    private void CheckCarriers(string name, int x, params int[] floors) =>
        ctx.Check(name, floors.All(f => Carrier(x, f) != null), Describe(x, Enumerable.Range(0, 4)));

    // ---- steps ----

    private void Do(Action action) => steps.Add(("do", () => { action(); return true; }, 1));

    private void Settle()
    {
        int until = -1;
        int n = ++settles;
        steps.Add(("settle", () =>
        {
            if (until < 0) until = Find.TickManager.TicksGame + 10;
            if (Find.TickManager.TicksGame < until) return false;
            CheckManager("power manager consistent after settle " + n);
            return true;
        }, 600));
    }

    private int settles;

    /// <summary>Every registered net's comps point back at it, no comp is in two nets, and every
    /// spawned transmitter has a registered net.</summary>
    private void CheckManager(string name)
    {
        var nets = Map.powerNetManager.AllNetsListForReading;
        var problems = new List<string>();
        var holder = new Dictionary<CompPower, PowerNet>();
        foreach (var net in nets)
        {
            foreach (var comp in net.transmitters.Concat(net.connectors))
            {
                if (comp.PowerNet != net)
                    problems.Add(comp.parent + " at " + comp.parent.Position + " listed by a net it is not on");
                if (holder.TryGetValue(comp, out var other) && other != net)
                    problems.Add(comp.parent + " at " + comp.parent.Position + " in two nets");
                holder[comp] = net;
            }
        }
        foreach (var building in Map.listerBuildings.allBuildingsColonist)
        {
            var comp = building.PowerComp;
            if (comp == null || !comp.Props.transmitsPower || !building.Spawned)
                continue;
            if (comp.PowerNet == null || !nets.Contains(comp.PowerNet))
                problems.Add(building + " at " + building.Position + " has no registered net");
            else if (!comp.PowerNet.transmitters.Contains(comp))
                problems.Add(building + " at " + building.Position + " not listed by its own net");
        }
        ctx.Check(name, problems.Count == 0, problems.Take(20).ToArray());
    }

    private static bool AllLit(int x) => Enumerable.Range(0, 4).All(f => LampOn(x, f));

    /// <summary>Vanilla switches waiting consumers on every 30-200 ticks, so lamp checks
    /// wait for <paramref name="done"/> or 450 ticks.</summary>
    private void Lamps(Func<bool> done)
    {
        int until = -1;
        steps.Add(("lamps", () =>
        {
            if (until < 0) until = Find.TickManager.TicksGame + 450;
            return done() || Find.TickManager.TicksGame >= until;
        }, 2000));
    }

    private void Shots(string name, int x, params int[] floors)
    {
        foreach (int floor in floors)
        {
            Do(() =>
            {
                if (!media) return;
                Messages.Clear();
                Find.Selector.ClearSelection();
                var lamp = new IntVec3(x + 2, 0, 32 + 64 * floor).GetThingList(Map).FirstOrDefault(t => t.def.defName == "StandingLamp");
                if (lamp != null) Find.Selector.Select(lamp, false, false);
                ABBandView.SetBand(Map, floor, false);
                Find.CameraDriver.SetRootPosAndSize(new Vector3(x + 2.5f, 0f, 31.5f + 64 * floor), 9f);
                wait = 20;
            });
            string shot = name + "-floor" + floor;
            Do(() => { if (media) pendingShot = shot; wait = 15; });
        }
    }

    public override bool AdvanceNative(Context c)
    {
        if (Find.TickManager.CurTimeSpeed != TimeSpeed.Superfast)
            Find.TickManager.CurTimeSpeed = TimeSpeed.Superfast;

        if (writing != null)
        {
            if (File.Exists(writing) || ++writeFrames > 120)
            {
                if (!File.Exists(writing)) missingShots.Add(writing);
                writing = null;
                wait = 5;
            }
            return false;
        }
        if (pendingShot != null)
        {
            if (--wait <= 0)
            {
                writing = Path.Combine(c.Output, pendingShot + ".png");
                ScreenCapture.CaptureScreenshot(writing);
                c.Event("screenshot", new { path = writing, tick = c.Tick });
                writeFrames = 0;
                pendingShot = null;
            }
            return false;
        }
        if (wait > 0)
        {
            wait--;
            return false;
        }
        if (step >= steps.Count)
            return true;
        var (label, run, max) = steps[step];
        if (run())
        {
            step++;
            frames = 0;
        }
        else if (++frames > max)
        {
            timedOut.Add(label);
            step++;
            frames = 0;
        }
        return false;
    }

    public override void Assert(Context c)
    {
        c.Check("all steps ran", step >= steps.Count, new { step, of = steps.Count });
        c.Check("no step timed out", timedOut.Count == 0, new { timedOut });
        c.Check("every screenshot was written", missingShots.Count == 0, new { missingShots });
    }

    public override void AfterReload(Context c)
    {
        ctx = c;
        c.Wait(() => Map.powerNetManager.AllNetsListForReading.Count > 0, 60, 30, "power nets after reload");
        int start = c.Tick;
        c.Wait(() => c.Tick >= start + 10, 60, 30, "settle after reload");
        CheckCarriers("6 reload kept carriers on floors 0-3", StackA, 0, 1, 2, 3);
        CheckNets("6 reload: A floors 0-1 joined", StackA, new[] { 0, 1 });
        CheckNets("6 reload: A floors 2-3 joined", StackA, new[] { 2, 3 });
        CheckApart("6 reload: A floor 1 and floor 2 separate", StackA, 1, 2);
        CheckNets("6 reload: B floors 0-2 joined", StackB, new[] { 0, 1, 2 });
        CheckNets("6 reload: C floors 0-1 joined", StackC, new[] { 0, 1 });
        CheckApart("6 reload: C switched-off floor-1 column keeps floor 2 separate", StackC, 1, 2);
        CheckManager("6 reload: power manager consistent");
        Prefs.PauseOnLoad = priorPause;
    }
}

public sealed class ColumnEdgesPipesScenario : Rwtf.Scenario
{
    private static (int x, string pipe, string column, string network)[] Stacks;

    private static readonly (int x, string pipe, string column, string network)[] AllStacks =
    {
        (20, "sewagePipeStuff", "AB_ColumnPipe", "DubsBadHygiene.Sewage"),
        (34, "HeatingPipe", "AB_ColumnClimate", "DubsCentralHeating.Heating"),
        (48, "VCHE_ChemfuelPipe", "AB_ColumnPipe", "VEF.VCHE_ChemfuelNet"),
    };

    private readonly List<(string label, Func<bool> run, int max)> steps = new List<(string, Func<bool>, int)>();
    private readonly List<string> timedOut = new List<string>();
    private Context ctx;
    private int step, frames;

    public override string Id => "aasb.column-edges.pipes";
    public override string Intent => "Dubs and VE pipe nets only join floors through an enabled lower column";
    public override string ProgressionMode => "native-frames-v1";
    public override string EvidenceLevel => "direct-api";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };
    public override string[] RequiredDefs => new[] { "AB_ColumnPipe", "AB_ColumnClimate" };
    public override FixtureProvider Fixture => new ColumnEdgesFixture();

    private static Map Map => Find.CurrentMap;

    private const int OrderA = 3, OrderB = 8, OrderZ = 34;

    /// <summary>Base z of the stack whose column stands at <paramref name="x"/>.</summary>
    private static int Z(int x) => AllStacks.Any(st => x == st.x + OrderA || x == st.x + OrderB) ? OrderZ : 30;

    private static IntVec3 ColumnCell(int x, int floor) => new IntVec3(x, 0, Z(x) + 64 * floor);

    public override void Setup(Context c)
    {
        ctx = c;
        Stacks = AllStacks.Where(st => DefDatabase<ThingDef>.GetNamedSilentFail(st.pipe) != null
            && ABColumnNetworks.ById(st.network)?.carrier != null).ToArray();
        c.Check("a pipe network is loaded", Stacks.Length > 0, Stacks.Select(st => st.network).ToArray());
        c.Event("pipe-stacks", new { stacks = Stacks.Select(st => st.network).ToArray() });
        foreach (var stack in Stacks)
        {
            foreach (var research in c.Def<ThingDef>(stack.pipe).researchPrerequisites ?? new List<ResearchProjectDef>())
                if (!research.IsFinished)
                    Find.ResearchManager.FinishProject(research, false, null, false);
            for (int floor = 0; floor < 4; floor++)
            {
                Place(c, stack.pipe, new IntVec3(stack.x + 1, 0, 30 + 64 * floor));
                Place(c, stack.pipe, new IntVec3(stack.x + 2, 0, 30 + 64 * floor));
                if (floor < 3)
                {
                    Place(c, stack.pipe, new IntVec3(stack.x + LoneOffset + 1, 0, 30 + 64 * floor));
                    Place(c, stack.pipe, new IntVec3(stack.x + LoneOffset + 2, 0, 30 + 64 * floor));
                }
                foreach (int offset in new[] { OrderA, OrderB })
                {
                    Place(c, stack.pipe, new IntVec3(stack.x + offset + 1, 0, OrderZ + 64 * floor));
                    Place(c, stack.pipe, new IntVec3(stack.x + offset + 2, 0, OrderZ + 64 * floor));
                }
            }
        }

        Do(() => Each(s => { Column(s.x, s.column, 0); Column(s.x, s.column, 2); }));
        Settle();
        Do(() => Each(s => CheckSplit("1 columns on 0 and 2", s)));

        Do(() => Each(s => Column(s.x, s.column, 1)));
        Settle();
        Do(() => Each(s => CheckNets("2 floor-1 column joins floors 0-3", s, 0, 1, 2, 3)));

        Do(() => Each(s => Toggle(s, true)));
        Settle();
        Do(() => Each(s =>
        {
            ctx.Check(s.network + " 3 carriers stay on floors 1-2", Carrier(s, 1) != null && Carrier(s, 2) != null);
            CheckSplit("3 floor-1 column off", s);
        }));
        Do(() => Each(s => Toggle(s, false)));
        Settle();
        Do(() => Each(s => CheckNets("3 floor-1 column back on rejoins floors 0-3", s, 0, 1, 2, 3)));

        Do(() => Each(s => ColumnAt(s.x, 1).Destroy(DestroyMode.Deconstruct)));
        Settle();
        Do(() => Each(s => CheckSplit("4 floor-1 column deconstructed", s)));

        Do(() => Each(s => Column(s.x, s.column, 1)));
        Settle();
        Do(() => Each(s => CheckNets("4 rebuilt floor-1 column rejoins floors 0-3", s, 0, 1, 2, 3)));
        Do(() => Each(s => ColumnAt(s.x, 0).Destroy(DestroyMode.Deconstruct)));
        Settle();
        Do(() => Each(s =>
        {
            CheckNets("4 floor-0 column gone: floors 1-3 keep one net", s, 1, 2, 3);
            ctx.Check(s.network + " 4 floor-0 column gone: floor 0 separate",
                Net(s, 0).live && Net(s, 1).live && !ReferenceEquals(Net(s, 0).net, Net(s, 1).net), Describe(s));
        }));
        Do(() => Each(s => Column(s.x, s.column, 0)));
        Settle();
        Do(() => Each(s => ColumnAt(s.x, 1).Destroy(DestroyMode.Deconstruct)));
        Settle();
        Do(() => Each(s => CheckSplit("4 columns on 0 and 2 again", s)));

        // Lone stack (floors 0-2): one column whose carriers both despawn when it is
        // switched off or removed.
        Do(() => EachLone(l => Column(l.x, l.column, 0)));
        Settle();
        Do(() => EachLone(l =>
        {
            CheckNets("L lone floor-0 column joins floors 0-1", l, 0, 1);
            CheckApart("L lone floor-0 column: floor 2 separate", l, 1, 2);
        }));
        Do(() => EachLone(l => Toggle(l, true, 0)));
        Settle();
        Do(() => EachLone(l =>
        {
            ctx.Check(l.network + " L lone column off: no carriers left", Carrier(l, 0) == null && Carrier(l, 1) == null);
            CheckApart("L lone column off: floors 0 and 1 separate", l, 0, 1);
        }));
        Do(() => EachLone(l => Toggle(l, false, 0)));
        Settle();
        Do(() => EachLone(l => CheckNets("L lone column back on joins floors 0-1", l, 0, 1)));
        Do(() => EachLone(l => ColumnAt(l.x, 0).Destroy(DestroyMode.Deconstruct)));
        Settle();
        Do(() => EachLone(l =>
        {
            ctx.Check(l.network + " L lone column removed: no carriers left", Carrier(l, 0) == null && Carrier(l, 1) == null);
            CheckApart("L lone column removed: floors 0 and 1 separate", l, 0, 1);
        }));
        // Placement order: the upper column first, then the one below it.
        Do(() => EachLone(l => Column(l.x, l.column, 1)));
        Settle();
        Do(() => EachLone(l =>
        {
            CheckNets("L5 upper column first joins floors 1-2", l, 1, 2);
            CheckApart("L5 floor 0 separate before its column", l, 0, 1);
        }));
        Do(() => EachLone(l => Column(l.x, l.column, 0)));
        Settle();
        Do(() => EachLone(l => CheckNets("L5 column added below: floors 0-2 one net", l, 0, 1, 2)));
        // Switched off for the reload: the floor-2 carrier goes, the floor-1 one stays.
        Do(() => EachLone(l => Toggle(l, true, 1)));
        Settle();
        Do(() => EachLone(l => CheckSwitchedOff("L6 floor-1 column off", l)));

        // Reload cases: columns whose carriers both exist before the column is built, so on
        // load those carriers spawn before it.
        Do(() => EachOrder(OrderA, s => Column(s.x, s.column, 0)));
        Settle();
        Do(() => EachOrder(OrderA, s => Column(s.x, s.column, 2)));
        Settle();
        Do(() => EachOrder(OrderA, s => CheckSplit("R1 bottom and top", s)));
        Do(() => EachOrder(OrderA, s => Column(s.x, s.column, 1)));
        Settle();
        Do(() => EachOrder(OrderA, s => CheckNets("R1 bottom, top, then middle: floors 0-3 one net", s, 0, 1, 2, 3)));
        Do(() => EachOrder(OrderB, s => { Column(s.x, s.column, 0); Column(s.x, s.column, 1); Column(s.x, s.column, 2); }));
        Settle();
        Do(() => EachOrder(OrderB, s => CheckNets("R2 three columns: floors 0-3 one net", s, 0, 1, 2, 3)));
        Do(() => EachOrder(OrderB, s => ColumnAt(s.x, 1).Destroy(DestroyMode.Deconstruct)));
        Settle();
        Do(() => EachOrder(OrderB, s => CheckSplit("R2 middle removed", s)));
        Do(() => EachOrder(OrderB, s => Column(s.x, s.column, 1)));
        Settle();
        Do(() => EachOrder(OrderB, s => CheckNets("R2 middle rebuilt: floors 0-3 one net", s, 0, 1, 2, 3)));
    }

    private static void EachOrder(int offset, Action<(int x, string pipe, string column, string network)> action)
    {
        foreach (var stack in Stacks)
            action((stack.x + offset, stack.pipe, stack.column, stack.network));
    }

    /// <summary>The whole host manager: for VE, every registered net's comps point back at it,
    /// no comp or storage is in two nets, every spawned transmitting comp is in its registered
    /// net, and the ticked net count matches the list. For Dubs, no thing is in two nets of one
    /// pipe type.</summary>
    private void CheckManager(string name)
    {
        var problems = new List<string>();
        var manager = Map.components.FirstOrDefault(m => m.GetType().FullName == "PipeSystem.PipeNetManager");
        if (manager != null)
        {
            var nets = (AccessTools.Field(manager.GetType(), "pipeNets").GetValue(manager) as System.Collections.IList).Cast<object>().ToList();
            int count = (int)AccessTools.Field(manager.GetType(), "pipeNetsCount").GetValue(manager);
            if (count != nets.Count)
                problems.Add("pipeNetsCount " + count + " but " + nets.Count + " nets");
            var resource = AccessTools.TypeByName("PipeSystem.CompResource");
            var pipeNet = AccessTools.Property(resource, "PipeNet");
            var transmits = AccessTools.Property(resource, "TransmitResourceNow");
            var holder = new Dictionary<object, object>();
            var storages = new Dictionary<object, object>();
            foreach (var net in nets)
            {
                foreach (var comp in (AccessTools.Field(net.GetType(), "connectors").GetValue(net) as System.Collections.IList).Cast<object>())
                {
                    if (!ReferenceEquals(pipeNet.GetValue(comp), net))
                        problems.Add(Where(comp) + " listed by a net it is not on");
                    if (holder.TryGetValue(comp, out var other) && other != net)
                        problems.Add(Where(comp) + " in two nets");
                    holder[comp] = net;
                }
                foreach (var storage in (AccessTools.Field(net.GetType(), "storages").GetValue(net) as System.Collections.IList).Cast<object>())
                {
                    if (storages.TryGetValue(storage, out var other) && other != net)
                        problems.Add(Where(storage) + " storage in two nets");
                    storages[storage] = net;
                }
            }
            foreach (var thing in Map.listerThings.AllThings.OfType<ThingWithComps>().Where(t => t.Spawned).ToList())
            {
                foreach (var comp in thing.AllComps.Where(cp => resource.IsInstanceOfType(cp) && (bool)transmits.GetValue(cp)))
                {
                    var net = pipeNet.GetValue(comp);
                    if (net == null || !nets.Contains(net))
                        problems.Add(Where(comp) + " has no registered net");
                    else if (!holder.TryGetValue(comp, out var own) || own != net)
                        problems.Add(Where(comp) + " not listed by its own net");
                }
            }
        }
        foreach (var component in Map.components)
        {
            if (!(AccessTools.Field(component.GetType(), "PipeNets")?.GetValue(component) is Array dubsNets))
                continue;
            var seen = new HashSet<(object, object)>();
            foreach (var net in dubsNets.Cast<object>())
            {
                object type = Traverse.Create(net).Field("NetType").GetValue() ?? Traverse.Create(net).Property("NetType").GetValue();
                if (!(AccessTools.Field(net.GetType(), "PipedThings")?.GetValue(net) is System.Collections.IEnumerable things))
                    continue;
                foreach (var thing in things.Cast<object>().Distinct())
                {
                    if (!seen.Add((type, thing)))
                        problems.Add(component.GetType().Name + ": " + thing + " in two nets of type " + type);
                }
            }
        }
        ctx.Check(name, problems.Count == 0, problems.Take(20).ToArray());
    }

    private static string Where(object comp) =>
        comp is ThingComp tc ? tc.parent + " at " + tc.parent.Position : comp?.ToString();

    private const int LoneOffset = 6;

    private static void EachLone(Action<(int x, string pipe, string column, string network)> action)
    {
        foreach (var stack in Stacks)
            action((stack.x + LoneOffset, stack.pipe, stack.column, stack.network));
    }

    private void CheckApart(string name, (int x, string pipe, string column, string network) s, int a, int b) =>
        ctx.Check(s.network + " " + name,
            Net(s, a).live && Net(s, b).live && !ReferenceEquals(Net(s, a).net, Net(s, b).net), Describe(s));

    private void CheckSwitchedOff(string name, (int x, string pipe, string column, string network) s)
    {
        CheckNets(name + ": floors 0-1 joined", s, 0, 1);
        CheckApart(name + ": floor 2 separate", s, 1, 2);
    }

    private static void Each(Action<(int x, string pipe, string column, string network)> action)
    {
        foreach (var stack in Stacks)
            action(stack);
    }

    private static void Place(Context c, string def, IntVec3 cell)
    {
        var thingDef = c.Def<ThingDef>(def);
        var thing = ThingMaker.MakeThing(thingDef, thingDef.MadeFromStuff ? GenStuff.DefaultStuffFor(thingDef) : null);
        thing.SetFaction(Faction.OfPlayer);
        GenSpawn.Spawn(thing, cell, Map);
    }

    private static void Column(int x, string def, int floor)
    {
        var thingDef = DefDatabase<ThingDef>.GetNamed(def);
        var column = ThingMaker.MakeThing(thingDef, thingDef.MadeFromStuff ? GenStuff.DefaultStuffFor(thingDef) : null);
        column.SetFaction(Faction.OfPlayer);
        GenSpawn.Spawn(column, ColumnCell(x, floor), Map);
    }

    private static Building_ABColumn ColumnAt(int x, int floor) =>
        ColumnCell(x, floor).GetThingList(Map).OfType<Building_ABColumn>().FirstOrDefault();

    private void Toggle((int x, string pipe, string column, string network) s, bool expectOn, int floor = 1)
    {
        string label = ABColumnNetworks.ById(s.network)?.LabelCap;
        var toggle = ColumnAt(s.x, floor)?.GetGizmos().OfType<Command_Toggle>()
            .FirstOrDefault(g => label != null && g.defaultLabel != null && g.defaultLabel.Contains(label));
        ctx.Check(s.network + " toggle found and " + (expectOn ? "on" : "off"), toggle != null && toggle.isActive() == expectOn);
        toggle?.toggleAction();
    }

    private static Thing Carrier((int x, string pipe, string column, string network) s, int floor)
    {
        var def = ABColumnNetworks.ById(s.network)?.carrier;
        return ColumnCell(s.x, floor).GetThingList(Map).FirstOrDefault(t => t.def == def);
    }

    private static (object net, bool live) Net((int x, string pipe, string column, string network) s, int floor)
    {
        var (net, holders, registered) = Probe(s, floor);
        return (net, net != null && registered && holders == 1);
    }

    /// <summary>The floor's first pipe: its net, how many registered nets list the pipe, and
    /// whether its own net is registered. More than one holder is a duplicate net.</summary>
    private static (object net, int holders, bool registered) Probe((int x, string pipe, string column, string network) s, int floor)
    {
        var pipe = new IntVec3(s.x + 1, 0, Z(s.x) + 64 * floor).GetThingList(Map).OfType<ThingWithComps>()
            .FirstOrDefault(t => t.def.defName == s.pipe);
        var resource = pipe?.AllComps.FirstOrDefault(cp => cp.GetType().FullName == "PipeSystem.CompResource");
        if (resource != null)
        {
            object resourceNet = AccessTools.Property(resource.GetType(), "PipeNet").GetValue(resource);
            var manager = Map.components.FirstOrDefault(m => m.GetType().FullName == "PipeSystem.PipeNetManager");
            var nets = manager == null ? new List<object>()
                : (AccessTools.Field(manager.GetType(), "pipeNets").GetValue(manager) as System.Collections.IList).Cast<object>().ToList();
            int holders = nets.Count(n => (AccessTools.Field(n.GetType(), "connectors").GetValue(n) as System.Collections.IList).Contains(resource));
            return (resourceNet, holders, resourceNet != null && nets.Contains(resourceNet));
        }
        var comp = pipe?.AllComps.FirstOrDefault(cp => cp.GetType().Name == "CompPipe");
        object net = comp == null ? null : AccessTools.Field(comp.GetType(), "pipeNetRef")?.GetValue(comp);
        if (net == null)
            return (null, -1, false);
        foreach (var component in Map.components)
        {
            if (component.GetType().Namespace != comp.GetType().Namespace
                || !(AccessTools.Field(component.GetType(), "PipeNets")?.GetValue(component) is Array nets))
                continue;
            var list = nets.Cast<object>().ToList();
            int holders = list.Count(n => AccessTools.Field(n.GetType(), "PipedThings").GetValue(n) is System.Collections.IEnumerable things
                && things.Cast<object>().Contains(pipe));
            return (net, holders, list.Contains(net));
        }
        return (net, -1, false);
    }

    private object Describe((int x, string pipe, string column, string network) s) => Enumerable.Range(0, 4).Select(f => new
    {
        floor = f,
        net = Net(s, f).net == null ? 0 : Net(s, f).net.GetHashCode(),
        live = Net(s, f).live,
        holders = Probe(s, f).holders,
        at = string.Join(",", new IntVec3(s.x + 1, 0, Z(s.x) + 64 * f).GetThingList(Map).Select(t => t.def.defName)),
        carrier = Carrier(s, f) != null,
        column = ColumnAt(s.x, f) != null
    }).ToArray();

    private void CheckNets(string name, (int x, string pipe, string column, string network) s, params int[] floors)
    {
        var first = Net(s, floors[0]).net;
        ctx.Check(s.network + " " + name, floors.All(f => Net(s, f).live && ReferenceEquals(Net(s, f).net, first)), Describe(s));
    }

    private void CheckSplit(string name, (int x, string pipe, string column, string network) s)
    {
        CheckNets(name + ": floors 0-1 joined", s, 0, 1);
        CheckNets(name + ": floors 2-3 joined", s, 2, 3);
        ctx.Check(s.network + " " + name + ": floors 1 and 2 separate",
            Net(s, 1).live && Net(s, 2).live && !ReferenceEquals(Net(s, 1).net, Net(s, 2).net), Describe(s));
    }

    private void Do(Action action) => steps.Add(("do", () => { action(); return true; }, 1));

    private int settles;

    private void Settle()
    {
        int until = -1;
        int n = ++settles;
        steps.Add(("settle", () =>
        {
            if (until < 0) until = Find.TickManager.TicksGame + 60;
            if (Find.TickManager.TicksGame < until) return false;
            CheckManager("pipe managers consistent after settle " + n);
            return true;
        }, 2000));
    }

    public override bool AdvanceNative(Context c)
    {
        if (Find.TickManager.CurTimeSpeed != TimeSpeed.Superfast)
            Find.TickManager.CurTimeSpeed = TimeSpeed.Superfast;
        if (step >= steps.Count)
            return true;
        var (label, run, max) = steps[step];
        if (run())
        {
            step++;
            frames = 0;
        }
        else if (++frames > max)
        {
            timedOut.Add(label);
            step++;
            frames = 0;
        }
        return false;
    }

    public override void Assert(Context c)
    {
        c.Check("all steps ran", step >= steps.Count, new { step, of = steps.Count });
        c.Check("no step timed out", timedOut.Count == 0, new { timedOut });
    }

    public override void AfterReload(Context c)
    {
        ctx = c;
        Stacks = AllStacks.Where(st => ABColumnNetworks.ById(st.network)?.carrier != null).ToArray();
        int start = c.Tick;
        c.Wait(() => c.Tick >= start + 60, 120, 60, "settle after reload");
        Each(s => CheckSplit("6 reload with columns on 0 and 2", s));
        EachLone(l => CheckSwitchedOff("6 reload with the lone stack's floor-1 column off", l));
        EachOrder(OrderA, s => CheckNets("6 reload: bottom, top, then middle keeps floors 0-3 one net", s, 0, 1, 2, 3));
        EachOrder(OrderB, s => CheckNets("6 reload: middle removed and rebuilt keeps floors 0-3 one net", s, 0, 1, 2, 3));
        CheckManager("6 reload: pipe managers consistent");
    }
}

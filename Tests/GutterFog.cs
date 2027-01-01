using System;
using System.Collections.Generic;
using System.Linq;
using AsAboveSoBelow;
using RimWorld;
using RimWorld.Planet;
using Rwtf;
using Verse;

// Issue #87. Build with RandomFloors.cs and FloorEdges.cs.
public sealed class GutterFogFixture : RandomFloorsGenFixture
{
    private int seed = 87003;

    protected override string ContractId => "aasb-gutter-fog";
    protected override string Biome => "TemperateForest";
    protected override string Mutator => null;
    protected override int Seed => seed;

    public override FixtureContract Contract
    {
        get
        {
            var contract = base.Contract;
            contract.Intent = "A mountainous colony map, 126 wide, with two basements and one upper floor";
            contract.Invariants = new Dictionary<string, double> { { "mapWidth", 126 }, { "bands", 4 } };
            return contract;
        }
    }

    public override void Setup(Context c)
    {
        seed = int.Parse(c.Parameter("seed", "87003"));
        base.Setup(c);
    }

    protected override Map GenerateColony(MapParent parent, Map placeholder, Context c)
    {
        ABMod.Settings.lowerLevels = 2;
        Find.WorldGrid[parent.Tile].hilliness = Hilliness.Mountainous;
        return base.GenerateColony(parent, placeholder, c);
    }

    public override void Validate(Context c, string stage)
    {
        var bands = ABBands.CompOf(c.Map);
        bool pass = c.Map.Size.x == 126 && bands != null && bands.bandCount == 4 && bands.surfaceBand == 2;
        c.Check("banded generation fixture " + stage, pass);
        c.Event("fixture-validation", new { stage, supported = true, passed = pass, invariants = Contract.Invariants });
    }
}

public sealed class GutterFog : Rwtf.Scenario
{
    private Map map;
    private ABBandMap bands;

    public override string Id => "aasb.gutter-fog";
    public override string Intent => "A floor's edge hides and reveals rock as the map's edge does";
    public override string ProgressionMode => "native-frames-v1";
    public override bool AdvanceNative(Context c) => true;
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "ludeon.rimworld.odyssey", "astryl.AsAboveSoBelow2" };
    public override FixtureProvider Fixture => new GutterFogFixture();

    public override void Assert(Context c)
    {
        map = c.Map;
        bands = ABBands.CompOf(map);
        c.Check("no gutter cell is fogged", !map.AllCells.Any(p => bands.InGutter(p) && Fogged(p)));
        for (int band = 0; band < bands.bandCount; band++)
        {
            CellRect floor = bands.RectOfBand(band);
            var rows = new[] { floor.minZ, floor.maxZ }.SelectMany(z => Enumerable.Range(0, map.Size.x).Select(x => new IntVec3(x, 0, z))).ToList();
            var stray = rows.Where(p => Rock(p) && !Fogged(p) && !SeenFromOwnFloor(p, floor)).ToList();
            c.Event("edge-rows", new { floor = band - bands.surfaceBand, rock = rows.Count(Rock), stray = stray.Count });
            c.Check("floor " + (band - bands.surfaceBand) + " shows no edge rock without an open cell beside it", stray.Count == 0, stray.Count);
        }

        // The lower basement's last row, its gutter, then a cave dug into the upper basement's first row.
        CellRect below = bands.RectOfBand(0), above = bands.RectOfBand(1);
        int x = Enumerable.Range(6, map.Size.x - 12).First(i => new CellRect(i - 4, below.maxZ - 6, 9, 7).Cells.All(Hidden)
            && new CellRect(i - 4, above.minZ, 9, 7).Cells.All(Hidden));
        CellRect hidden = new CellRect(x - 4, above.minZ, 9, 7), cave = new CellRect(x - 1, above.minZ, 3, 3);
        foreach (IntVec3 p in cave) p.GetEdifice(map).Destroy();
        map.fogGrid.Refog(hidden);
        var rat = PawnGenerator.GeneratePawn(PawnKindDef.Named("Rat"));
        GenSpawn.Spawn(rat, cave.CenterCell, map);
        rat.mindState.Active = false;

        int[] before = Seen();
        new IntVec3(x + 2, 0, above.minZ).GetEdifice(map).Destroy();
        c.Check("rock lost in the dark beside a gutter reveals nothing", before.SequenceEqual(Seen()), new { before, after = Seen() });

        // Dig north through the lower basement.
        int letters = Find.LetterStack.LettersListForReading.Count;
        map.fogGrid.Unfog(new IntVec3(x, 0, below.maxZ - 4));
        for (int z = below.maxZ - 4; z < below.maxZ; z++) new IntVec3(x, 0, z).GetEdifice(map).Destroy();
        c.Check("digging shows the rock around it", new CellRect(x - 1, below.maxZ - 2, 3, 3).Cells.All(p => !Fogged(p)));
        new IntVec3(x, 0, below.maxZ).GetEdifice(map).Destroy();
        int[] after = Seen();
        c.Event("dug-to-the-edge", new { x, before, after });
        c.Check("digging out the edge row reveals only its own floor", before.Skip(1).SequenceEqual(after.Skip(1)) && after[0] == 15, new { before, after });
        c.Check("the cave on the next floor stays hidden and asleep", cave.Cells.All(Fogged) && !rat.mindState.Active
            && Find.LetterStack.LettersListForReading.Count == letters);

        // From the cave's own floor it opens as usual, up to the edge.
        IntVec3 wall = new IntVec3(x, 0, above.minZ + 3);
        map.fogGrid.Unfog(wall + IntVec3.North);
        (wall + IntVec3.North).GetEdifice(map).Destroy();
        wall.GetEdifice(map).Destroy();
        c.Check("breaking into the cave from its own floor reveals it", cave.Cells.All(p => !Fogged(p)) && rat.mindState.Active);
        c.Check("and nothing on the other floors", Seen()[0] == after[0] && Seen().Skip(2).SequenceEqual(after.Skip(2)));
        c.Check("the gutters are still clear", !map.AllCells.Any(p => bands.InGutter(p) && Fogged(p)));
    }

    private bool Fogged(IntVec3 p) => map.fogGrid.IsFogged(p);
    private bool Rock(IntVec3 p) => p.GetEdifice(map)?.def.MakeFog == true;
    private bool Hidden(IntVec3 p) => Rock(p) && p.GetEdifice(map).def.mineable && Fogged(p);
    private bool SeenFromOwnFloor(IntVec3 p, CellRect floor) =>
        GenAdj.AdjacentCells.Any(d => floor.Contains(p + d) && !Rock(p + d) && !Fogged(p + d));
    private int[] Seen() => Enumerable.Range(0, bands.bandCount).Select(i => bands.RectOfBand(i).Cells.Count(p => !Fogged(p))).ToArray();
}

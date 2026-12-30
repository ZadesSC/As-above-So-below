using System.Collections.Generic;
using System.Linq;
using RimWorld;
using Rwtf;
using Verse;
using Verse.AI.Group;

public sealed class MortarSiegeFixture : MortarFlightFixture
{
    public override FixtureContract Contract => new FixtureContract
    {
        Id = "aasb-mortar-siege",
        Version = "1",
        Intent = "Four aligned bands with time for a siege",
        HorizonTicks = 15000,
        Capabilities = new[] { "generated-map", "environment", "save-reload" },
        Interventions = new[] { "manual-four-band-layout", "controlled-flight-columns", "storyteller-disabled",
            "fixed-weather-temperature", "ambient-wildlife-disabled" },
        Invariants = new Dictionary<string, double> { { "bands", 4 }, { "width", 128 } }
    };
}

// Build with MortarFlight.cs and CrossLevelFireShow.cs. Run with and without Combat Extended.
public sealed class MortarSiegeScenario : Rwtf.Scenario
{
    private const int Slot = 32;
    private static readonly IntVec3 Camp = new(92, 0, 14);
    private readonly HashSet<Thing> shells = new();
    private Lord lord;
    private bool planned;
    private int blasts;

    public override string Id => "aasb.mortar-siege";
    public override string Intent => "Besiegers beside a covered area build, man and fire their mortars natively";
    public override string EvidenceLevel => "direct-api";
    public override string ProgressionMode => "native-frames-v1";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };
    public override string[] RequiredDefs => new[] { "Turret_Mortar", "Wall" };
    public override FixtureProvider Fixture => new MortarSiegeFixture();

    private static bool Covered(IntVec3 cell) => cell.x >= 94;

    public override void Setup(Context c)
    {
        foreach (IntVec3 cell in new CellRect(4, 2, 120, 26))
            for (int band = 0; band < 4; band++)
            {
                MortarFlightScenario.Clear(c, cell + IntVec3.North * (band * Slot), c.Def<TerrainDef>(
                    band == 0 ? "Soil" : band == 1 && Covered(cell) ? "Concrete" : "AB_OpenAir"));
            }
        c.Map.fogGrid.ClearAllFog();
        foreach (IntVec3 cell in CellRect.CenteredOn(new IntVec3(20, 0, 14), 4))
            MortarFlightScenario.SpawnStructure(c, "Wall", cell).SetFaction(Faction.OfPlayer);
        c.Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
    }

    private static bool IsMortar(Thing thing) => thing.def.building?.IsMortar == true
        || thing.def.entityDefToBuild is ThingDef { building.IsMortar: true };

    public override bool AdvanceNative(Context c)
    {
        CrossLevelFireShow.CloseDialogs(always: true);
        if (lord == null)
        {
            var faction = Find.FactionManager.AllFactions.First(f => f.HostileTo(Faction.OfPlayer) && f.def.humanlikeFaction && f.def.canSiege);
            var pawns = new List<Pawn>();
            for (int i = 0; i < 8; i++)
            {
                var pawn = PawnGenerator.GeneratePawn(new PawnGenerationRequest(c.Def<PawnKindDef>("Mercenary_Gunner"), faction,
                    forceGenerateNewPawn: true, canGeneratePawnRelations: false, mustBeCapableOfViolence: true));
                pawns.Add((Pawn)GenSpawn.Spawn(pawn, Camp + GenRadial.RadialPattern[i], c.Map));
            }
            lord = LordMaker.MakeNewLord(faction, new LordJob_Siege(faction, Camp, 120f), c.Map, pawns);
            return false;
        }

        var mortars = c.Map.listerThings.AllThings.Where(t => t.Faction == lord.faction && IsMortar(t)).ToArray();
        if (!planned && mortars.Length > 0)
        {
            planned = true;
            c.Check("besiegers plan mortars only where no floor covers them",
                mortars.All(m => m.Position.z < Slot && !m.OccupiedRect().Any(Covered)),
                new { cells = string.Join(" ", mortars.Select(m => m.Position)) });
        }

        foreach (Thing shell in CrossLevelFireShow.Projectiles(c.Map).Where(p => p.def.projectile.flyOverhead))
            shells.Add(shell);
        foreach (Thing blast in c.Map.listerThings.AllThings.Where(t => t is Explosion && t.Position.x < 60))
            blasts++;
        return shells.Count > 0 && blasts > 0 && !shells.Any(s => s.Spawned)
            && !c.Map.listerThings.AllThings.Any(t => t is Explosion);
    }

    public override void Assert(Context c)
    {
        c.Check("besiegers planned mortars", planned);
        c.Check("a siege mortar was built, manned and fired a shell that exploded by the colony", shells.Count > 0 && blasts > 0,
            new { shells = shells.Count, built = c.Map.listerThings.AllThings.Count(t => t is Building_Turret && t.Faction == lord.faction) });
    }
}

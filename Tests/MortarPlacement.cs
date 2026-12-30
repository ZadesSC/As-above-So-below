using System.Linq;
using HarmonyLib;
using RimWorld;
using Rwtf;
using Verse;

// Build with MortarFlight.cs and CrossLevelFireShow.cs.
public sealed class MortarPlacementScenario : Rwtf.Scenario
{
    private const int Slot = 32;
    private static readonly IntVec3 Site = new(60, 0, 14);

    public override string Id => "aasb.mortar-placement";
    public override string Intent => "Refuse mortar placement under upper floors for players and sieges";
    public override string EvidenceLevel => "direct-api";
    public override string ProgressionMode => "native-frames-v1";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };
    public override string[] RequiredDefs => new[] { "Turret_Mortar", "Turret_MiniTurret" };
    public override FixtureProvider Fixture => new MortarFlightFixture();

    public override bool AdvanceNative(Context c)
    {
        CrossLevelFireShow.CloseDialogs(always: true);
        c.Map.fogGrid.ClearAllFog();
        var mortar = c.Def<ThingDef>("Turret_Mortar");
        var area = CellRect.CenteredOn(Site, 10).ClipInsideRect(new CellRect(2, 2, 124, 26));
        foreach (IntVec3 cell in area)
            for (int band = 0; band < 4; band++)
                MortarFlightScenario.Clear(c, Up(cell, band), c.Def<TerrainDef>(band == 0 ? "Sand" : "AB_OpenAir"));
        c.Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();

        Check("open sky", mortar, true);
        Cover("a floor above the anchor", Up(Site, 1), "Concrete");
        Cover("a floor above another mortar cell", Up(Site + IntVec3.East, 1), "Concrete");
        Cover("a floor two levels up", Up(Site, 2), "Concrete");
        Set(Up(Site + IntVec3.East * 2, 1), "Concrete");
        Check("a floor beside the mortar", mortar, true);
        Set(Up(Site + IntVec3.East * 2, 1), "AB_OpenAir");
        c.Map.roofGrid.SetRoof(Site, RoofDefOf.RoofConstructed);
        Check("a roof", mortar, false);
        c.Map.roofGrid.SetRoof(Site, null);

        Set(Up(Site, 1), "Concrete");
        Check("another turret under a floor", c.Def<ThingDef>("Turret_MiniTurret"), true);
        Set(Up(Site, 1), "AB_OpenAir");

        c.Check("a siege finds a cell in the open", ArtySpot().IsValid);
        foreach (IntVec3 cell in area) Set(Up(cell, 1), "Concrete");
        IntVec3 covered = ArtySpot();
        c.Check("a siege finds no cell under a floor", !covered.IsValid, new { cell = covered.ToString() });
        return true;

        void Set(IntVec3 cell, string terrain) => c.Map.terrainGrid.SetTerrain(cell, c.Def<TerrainDef>(terrain));

        void Cover(string label, IntVec3 cell, string terrain)
        {
            Set(cell, terrain);
            Check(label, mortar, false);
            Set(cell, "AB_OpenAir");
        }

        void Check(string label, ThingDef def, bool allowed)
        {
            var report = GenConstruct.CanPlaceBlueprintAt(def, Site, Rot4.North, c.Map, stuffDef: ThingDefOf.Steel);
            c.Check(label + (allowed ? " allows " : " refuses ") + def.defName, report.Accepted == allowed
                && (allowed || report.Reason == "MustPlaceUnroofed".Translate()), new { report.Accepted, report.Reason });
        }

        IntVec3 ArtySpot()
        {
            var placer = typeof(SiegeBlueprintPlacer);
            AccessTools.Field(placer, "center").SetValue(null, Site);
            AccessTools.Field(placer, "faction").SetValue(null,
                Find.FactionManager.AllFactions.First(f => f.HostileTo(Faction.OfPlayer) && f.def.humanlikeFaction));
            return (IntVec3)AccessTools.Method(placer, "FindArtySpot").Invoke(null, new object[] { mortar, Rot4.North, c.Map });
        }
    }

    private static IntVec3 Up(IntVec3 cell, int band) => cell + IntVec3.North * (Slot * band);

    public override void Assert(Context c) { }
}

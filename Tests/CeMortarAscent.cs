using System;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Rwtf;
using UnityEngine;
using Verse;

// Build with MortarFlight.cs and CrossLevelFireShow.cs.
public sealed class CeMortarAscentScenario : Rwtf.Scenario
{
    private const int Slot = 32;
    private const float Plane = 2f;
    private static readonly IntVec3 Source = new(105, 0, 14);
    private static readonly IntVec3 Aim = new(15, 0, 14);
    private static readonly Type Projectile = AccessTools.TypeByName("CombatExtended.ProjectileCE");
    private static readonly System.Reflection.PropertyInfo Exact = AccessTools.Property(Projectile, "ExactPosition");
    private static readonly System.Reflection.MethodInfo Tick = AccessTools.Method(Projectile, "Tick");
    private Building mortar;
    private IntVec3 planeCell;
    private int test;

    public override string Id => "aasb.ce-mortar-ascent";
    public override string Intent => "Exercise a stock CE mortar firing past ordinary walls and roofs and into upper decks";
    public override string EvidenceLevel => "direct-api";
    public override string ProgressionMode => "native-frames-v1";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2", "CETeam.CombatExtended" };
    public override string[] RequiredDefs => new[] { "Turret_Mortar", "Wall", "Sandbags", "Shell_Smoke" };
    public override FixtureProvider Fixture => new MortarFlightFixture();

    public override void Setup(Context c)
    {
        var sand = c.Def<TerrainDef>("Sand");
        var open = c.Def<TerrainDef>("AB_OpenAir");
        for (int band = 0; band < 4; band++)
        {
            foreach (IntVec3 cell in new CellRect(3, 3 + band * Slot, 110, 24))
            {
                foreach (Thing thing in cell.GetThingList(c.Map).Where(thing => thing is not Pawn).ToArray())
                {
                    if (thing.def.destroyable)
                        thing.Destroy();
                    else
                        thing.DeSpawn();
                }
                c.Map.roofGrid.SetRoof(cell, null);
                c.Map.terrainGrid.SetTerrain(cell, band == 0 ? sand : open);
            }
        }

        mortar = SpawnBuilding(c, "Turret_Mortar", Source);
        mortar.SetFaction(Faction.OfPlayer);
        c.Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
    }

    public override bool AdvanceNative(Context c)
    {
        CrossLevelFireShow.CloseDialogs(always: true);
        if (c.Map.listerThings.AllThings.Any(thing => thing is Explosion))
            return false;

        switch (test++)
        {
            case 0:
                planeCell = Shoot(c, "open control");
                c.Check("open shot crosses the plane at the adjacent west cell",
                    GenAdj.OccupiedRect(mortar).ExpandedBy(1).Contains(planeCell)
                    && !GenAdj.OccupiedRect(mortar).Contains(planeCell) && planeCell.x < Source.x,
                    new { planeCell = planeCell.ToString(), footprint = GenAdj.OccupiedRect(mortar).ToString() });
                return false;
            case 1:
                WithObstacle(c, "unroofed wall", "Wall", planeCell, upperTerrain: "AB_WallTop");
                return false;
            case 2:
                WithObstacle(c, "roofed wall", "Wall", planeCell, roof: planeCell, upperTerrain: "AB_RoofSurface");
                return false;
            case 3:
                IntVec3 partialRoof = Source + IntVec3.East;
                c.Map.roofGrid.SetRoof(partialRoof, RoofDefOf.RoofConstructed);
                try
                {
                    c.Check("CE force attack is available with one mortar footprint cell roofed",
                        GenAdj.OccupiedRect(mortar).Contains(partialRoof)
                        && partialRoof.Roofed(c.Map) && !Source.Roofed(c.Map)
                        && mortar.GetGizmos().OfType<Command_VerbTarget>().Any(command => !command.Disabled));
                    c.Map.roofGrid.SetRoof(Source, RoofDefOf.RoofConstructed);
                    try
                    {
                        c.Check("CE force attack is disabled with the mortar anchor roofed",
                            mortar.GetGizmos().OfType<Command_VerbTarget>().Any(command => command.Disabled));
                    }
                    finally { c.Map.roofGrid.SetRoof(Source, null); }
                    WithObstacle(c, "partly roofed mortar and empty roof on flight path", roof: planeCell,
                        upperTerrain: "AB_RoofSurface");
                }
                finally { c.Map.roofGrid.SetRoof(partialRoof, null); }
                return false;
            case 4:
                WithObstacle(c, "building on adjacent upper deck", "Wall",
                    Above(planeCell + IntVec3.North), terrain: "Concrete");
                return false;
            case 5:
                WithObstacle(c, "solid upper deck in flight path", obstacle: Above(planeCell),
                    terrain: "Concrete", blocked: true);
                return false;
            case 6:
                WithObstacle(c, "occupied rooftop in flight path", "Sandbags", Above(planeCell),
                    roof: planeCell, terrain: "AB_RoofSurface", blocked: true);
                return false;
            case 7:
                LoadSmoke(c);
                MortarFlightScenario.CheckLaunchRoof(c, (Building_Turret)mortar, Aim, Aim + IntVec3.North * (Slot * 2));
                return false;
            default:
                return true;
        }
    }

    private void WithObstacle(Context c, string label, string building = null, IntVec3? obstacle = null,
        IntVec3? roof = null, string terrain = null, bool blocked = false, string upperTerrain = null)
    {
        IntVec3 cell = obstacle ?? planeCell;
        TerrainDef original = cell.GetTerrain(c.Map);
        if (roof.HasValue)
            c.Map.roofGrid.SetRoof(roof.Value, RoofDefOf.RoofConstructed);
        if (terrain != null)
            c.Map.terrainGrid.SetTerrain(cell, c.Def<TerrainDef>(terrain));
        Thing placed = building == null ? null : SpawnBuilding(c, building, cell);
        try
        {
            c.Check(label + " geometry established",
                (placed == null || placed.Spawned && placed.Position == cell)
                && (!roof.HasValue || roof.Value.Roofed(c.Map))
                && (terrain == null || cell.GetTerrain(c.Map).defName == terrain)
                && (upperTerrain == null || Above(cell).GetTerrain(c.Map).defName == upperTerrain),
                new { cell = cell.ToString(), roof = roof?.ToString(), terrain, building,
                    above = Above(cell).GetTerrain(c.Map).defName });
            IntVec3 crossing = Shoot(c, label, blocked);
            c.Check(label + " uses the same ascent column", crossing == planeCell,
                new { actual = crossing.ToString(), expected = planeCell.ToString() });
        }
        finally
        {
            if (placed?.Spawned == true)
                placed.Destroy();
            if (roof.HasValue)
                c.Map.roofGrid.SetRoof(roof.Value, null);
            if (terrain != null)
                c.Map.terrainGrid.SetTerrain(cell, original);
        }
    }

    private void LoadSmoke(Context c)
    {
        var verb = (Verb)AccessTools.Property(mortar.GetType(), "AttackVerb").GetValue(mortar);
        var ammo = verb.EquipmentSource.AllComps.Single(comp => comp.GetType().FullName == "CombatExtended.CompAmmoUser");
        AccessTools.Method(ammo.GetType(), "ResetAmmoCount").Invoke(ammo, new object[] { c.Def<ThingDef>("Shell_Smoke") });
    }

    private IntVec3 Shoot(Context c, string label, bool blocked = false)
    {
        c.Check(label + " still has its mortar", mortar.Spawned && mortar.Map == c.Map);
        var verb = (Verb)AccessTools.Property(mortar.GetType(), "AttackVerb").GetValue(mortar);
        LoadSmoke(c);
        c.Check(label + " permits native overhead targeting",
            !Source.Roofed(c.Map) && verb.TryFindShootLineFromTo(Source, Aim, out _));

        var before = CrossLevelFireShow.Projectiles(c.Map);
        bool fired;
        Rand.PushState(419);
        try { fired = CrossLevelFireShow.CastShot(verb, Aim); }
        finally { Rand.PopState(); }
        Thing shell = CrossLevelFireShow.Projectiles(c.Map).Except(before).SingleOrDefault();
        if (!fired || shell?.def.projectile.flyOverhead != true || !Projectile.IsInstanceOfType(shell))
            throw new InvalidOperationException(label + " failed to launch native CE mortar shell");

        Vector3 muzzle = Position(shell);
        IntVec3 crossing = IntVec3.Invalid;
        float apex = muzzle.y;
        try
        {
            for (int i = 0; i < 850 && shell.Spawned; i++)
            {
                Vector3 start = Position(shell);
                Tick.Invoke(shell, null);
                Vector3 end = Position(shell);
                apex = Mathf.Max(apex, end.y);
                if (!crossing.IsValid && start.y < Plane && end.y >= Plane)
                    crossing = Vector3.Lerp(start, end, (Plane - start.y) / (end.y - start.y)).ToIntVec3();
            }

            Vector3 contact = Position(shell);
            c.Check(label + (blocked ? " stops at the ascent plane" : " lands near the same-floor aim"),
                !shell.Spawned && (blocked
                    ? contact.ToIntVec3() == planeCell && Mathf.Abs(contact.y - Plane) < 0.001f
                    : shell.Position.z / Slot == 0 && shell.Position.DistanceTo(Aim) < 12f && apex > 15f),
                new { muzzle = muzzle.ToString("F4"), contact = contact.ToString("F4"),
                    cell = shell.Position.ToString(), crossing = crossing.ToString(), apex });
            return crossing;
        }
        finally
        {
            if (shell.Spawned)
                shell.Destroy();
        }
    }

    private static Vector3 Position(Thing shell)
    {
        Vector3 exact = (Vector3)Exact.GetValue(shell);
        int band = Mathf.FloorToInt(exact.z) / Slot;
        return exact + new Vector3(0f, band * Plane, -band * Slot);
    }

    private static IntVec3 Above(IntVec3 cell) => cell + IntVec3.North * Slot;

    private static Building SpawnBuilding(Context c, string defName, IntVec3 cell)
    {
        var def = c.Def<ThingDef>(defName);
        return (Building)GenSpawn.Spawn(
            ThingMaker.MakeThing(def, def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null),
            cell, c.Map, Rot4.North);
    }

    public override void Assert(Context c) => c.Check("completed all CE ascent cases", test == 9);
}

using System.Linq;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Rwtf;
using UnityEngine;
using Verse;

// Build with MortarFlight.cs and CrossLevelFireShow.cs.
public sealed class CeWorldShellScenario : Rwtf.Scenario
{
    private const int Slot = 32;
    private const int Ground = 1;
    private const int Top = 3;
    private static readonly IntVec3 Aim = new(64, 0, 14);
    private static readonly string[] Sides = { "north", "east", "south", "west", "northeast", "shallow west-southwest", "steep north" };
    // CE reads the direction from the centers of the two world tiles.
    private static Vector3 arrivalSide;
    private static PlanetTile sourceTile;
    private bool fired;
    private Thing airborne;
    private string airborneId;

    public override string Id => "aasb.ce-world-shell";
    public override string Intent => "CE shells arriving from another map land where CE aims them";
    public override string EvidenceLevel => "direct-api";
    public override string ProgressionMode => "native-frames-v1";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2", "CETeam.CombatExtended", "ludeon.rimworld.royalty" };
    public override string[] RequiredDefs => new[] { "Turret_Mortar", "ShieldGeneratorMortar" };
    public override FixtureProvider Fixture => new MortarFlightFixture(128, surface: Ground);

    private static IntVec3 At(int band) => Aim + IntVec3.North * (band * Slot);

    public override bool AdvanceNative(Context c)
    {
        CrossLevelFireShow.CloseDialogs(always: true);
        if (fired)
        {
            if (c.Map.listerThings.AllThings.Any(thing => thing is Explosion))
                return false;
            airborne = Arrive(c, "north", At(Ground), WorldPawn());
            Fly(airborne, 40);
            airborneId = airborne.GetUniqueLoadID();
            c.Check("a shell from the north is saved in flight", airborne.Spawned);
            return true;
        }
        fired = true;
        for (int band = 0; band < 4; band++)
            foreach (IntVec3 cell in new CellRect(3, band * Slot, 120, Slot - 2))
                MortarFlightScenario.Clear(c, cell, c.Def<TerrainDef>(band <= Ground ? "Concrete" : "AB_OpenAir"));

        int tile = Enumerable.Range(0, Find.WorldGrid.TilesCount).First(i => Find.WorldGrid[i].PrimaryBiome == c.Map.Biome
            && !Find.WorldObjects.AnyMapParentAt(i));
        Map from = GetOrGenerateMapUtility.GetOrGenerateMap(tile, new IntVec3(75, 1, 75), WorldObjectDefOf.Camp);
        ThingDef def = c.Def<ThingDef>("Turret_Mortar");
        var launcher = ThingMaker.MakeThing(def, GenStuff.DefaultStuffFor(def));
        launcher.SetFaction(Enemy);
        GenSpawn.Spawn(launcher, CellFinder.RandomClosewalkCellNear(from.Center, from, 10), from);
        c.Check("the launcher stands on another map", launcher.Spawned && launcher.Map == from && from != c.Map);
        Pawn pawn = WorldPawn();
        c.Check("the hostile world pawn is not spawned", !pawn.Spawned && pawn.HostileTo(Faction.OfPlayer));

        foreach (string side in Sides)
        {
            Lands(c, side, Ground, launcher, Ground);
            Lands(c, side, Ground, pawn, Ground);
        }
        for (int band = Ground + 1; band <= Top; band++)
        {
            SetFloor(c, band, "Concrete");
            foreach (string side in Sides)
            {
                Lands(c, side, band, pawn, band);
                Lands(c, side, Ground, pawn, band);
            }
            SetFloor(c, band, "AB_OpenAir");
        }
        // Too close to the floor's edge for CE's starting point to leave its row.
        foreach (int row in new[] { 0, Slot - 3 })
            foreach (string side in Sides)
                Lands(c, side, Ground, pawn, Ground, row - Aim.z);

        Shield(c, pawn);
        LocalShot(c, def);

        MapParent camp = from.Parent;
        Current.Game.DeinitAndRemoveMap(from, false);
        camp.Destroy();
        return false;
    }

    private static Faction Enemy => Find.FactionManager.AllFactions.First(f => f.HostileTo(Faction.OfPlayer) && f.def.humanlikeFaction && !f.Hidden);

    private static Pawn WorldPawn()
    {
        Pawn pawn = PawnGenerator.GeneratePawn(Enemy.RandomPawnKind(), Enemy);
        pawn.relations?.ClearAllRelations();
        Find.WorldPawns.PassToWorld(pawn, PawnDiscardDecideMode.KeepForever);
        return pawn;
    }

    private static void SetFloor(Context c, int band, string terrain)
    {
        foreach (IntVec3 cell in CellRect.CenteredOn(At(band), 10))
            c.Map.terrainGrid.SetTerrain(cell, c.Def<TerrainDef>(terrain));
    }

    private static Vector3 Way(string side) => (side switch
    {
        "north" => Vector3.forward,
        "east" => Vector3.right,
        "south" => Vector3.back,
        "west" => Vector3.left,
        "northeast" => new Vector3(1f, 0f, 1f),
        "shallow west-southwest" => new Vector3(-1f, 0f, -0.06f),
        _ => new Vector3(0.1f, 5f, 1f)
    }).normalized;

    /// <summary>Where CE starts the shell on a map the size of one floor.</summary>
    private static IntVec3 Start(IntVec3 target, string side)
    {
        Vector3 way = Way(side);
        float reach = Mathf.Min(way.x > 0f ? (128 - target.x) / way.x : way.x < 0f ? -target.x / way.x : float.MaxValue,
            way.y > 0f ? 64f / way.y : float.MaxValue,
            way.z > 0f ? (Slot - 2 - target.z % Slot) / way.z : way.z < 0f ? -(target.z % Slot) / way.z : float.MaxValue);
        return (target.ToVector3() + way * (reach * 0.75f)).ToIntVec3();
    }

    private static bool TileCenter(PlanetTile __0, ref Vector3 __result)
    {
        __result = __0 == sourceTile ? arrivalSide * 100f : Vector3.zero;
        return false;
    }

    /// <summary>Lets a traveling shell arrive at the map from the given side.</summary>
    private static Thing Arrive(Context c, string side, IntVec3 target, Thing launcher)
    {
        WorldObject traveller = WorldObjectMaker.MakeWorldObject(c.Def<WorldObjectDef>("TravelingShell"));
        var type = traveller.GetType();
        AccessTools.Field(type, "shellDef").SetValue(traveller, c.Def<ThingDef>("Bullet_81mmMortarShell_HE"));
        AccessTools.Field(type, "launcher").SetValue(traveller, launcher);
        sourceTile = Enumerable.Range(0, Find.WorldGrid.TilesCount).First(i => i != c.Map.Tile.tileId);
        AccessTools.Field(type, "globalSource").SetValue(traveller, new GlobalTargetInfo(sourceTile));
        AccessTools.Field(type, "globalTarget").SetValue(traveller, new GlobalTargetInfo(target, c.Map));
        // CE starts the shell on the side facing away from its source tile.
        arrivalSide = -Way(side);
        var centers = new Harmony("aasb.test.ce-world-shell");
        centers.Patch(AccessTools.Method(typeof(WorldGrid), nameof(WorldGrid.GetTileCenter), new[] { typeof(PlanetTile) }),
            prefix: new HarmonyMethod(typeof(CeWorldShellScenario), nameof(TileCenter)));
        var before = CrossLevelFireShow.Projectiles(c.Map);
        try
        {
            AccessTools.Method(type, "TryShell").Invoke(traveller, new object[] { c.Map.Parent });
        }
        catch (System.Reflection.TargetInvocationException e)
        {
            // CE looks up the shell's cell on the launcher's map, which is smaller here.
            c.Check("CE launches the shell arriving from the " + side, false, new { error = e.InnerException.GetType().Name });
            foreach (Thing failed in CrossLevelFireShow.Projectiles(c.Map).Except(before).ToArray())
                failed.Destroy();
            return null;
        }
        finally { centers.UnpatchAll(centers.Id); }
        Thing shell = CrossLevelFireShow.Projectiles(c.Map).Except(before).Single();
        // CE throws fragments over later frames and can fail there. They aren't tested here.
        ((ThingWithComps)shell).AllComps.RemoveAll(comp => comp.GetType().FullName == "CombatExtended.CompFragments");
        return shell;
    }

    private static void Fly(Thing shell, int ticks)
    {
        var tick = AccessTools.Method(shell.GetType(), "Tick");
        for (int i = 0; i < ticks && shell.Spawned; i++)
            tick.Invoke(shell, null);
    }

    private static void Lands(Context c, string side, int aimBand, Thing launcher, int landBand, int north = 0)
    {
        IntVec3 target = At(aimBand) + IntVec3.North * north;
        IntVec3 landing = At(landBand) + IntVec3.North * north;
        var blasts = c.Map.listerThings.AllThings.Where(t => t is Explosion).ToArray();
        Thing shell = Arrive(c, side, target, launcher);
        if (shell == null)
            return;
        IntVec3 start = shell.Position;
        IntVec3 expected = Start(target, side);
        Fly(shell, 2000);
        var blast = c.Map.listerThings.AllThings.Except(blasts).FirstOrDefault(t => t is Explosion && t.Position.DistanceTo(shell.Position) < 3f);
        c.Check($"a shell from the {side} aimed at floor {aimBand} row {target.z % Slot} starts where it would without floors",
            Mathf.Abs(start.x - expected.x) <= 1 && Mathf.Abs(start.z % Slot - expected.z % Slot) <= 1, new { start = start.ToString(), expected = expected.ToString() });
        c.Check($"a shell from the {side} by {(launcher is Pawn ? "a world pawn" : "a mortar")} aimed at floor {aimBand} row {target.z % Slot} explodes on floor {landBand}",
            !shell.Spawned && blast != null && shell.Position.z / Slot == landBand && shell.Position.DistanceTo(landing) < 4f,
            new { start = start.ToString(), last = shell.Position.ToString(), blast = blast?.Position.ToString() });
        if (shell.Spawned)
            shell.Destroy();
    }

    private static void Shield(Context c, Thing launcher)
    {
        var generator = GenSpawn.Spawn(c.Def<ThingDef>("ShieldGeneratorMortar"), At(Ground), c.Map);
        generator.SetFaction(Faction.OfPlayer);
        generator.TryGetComp<CompCanBeDormant>()?.WakeUp();
        var shield = generator.TryGetComp<CompProjectileInterceptor>();
        var hitTick = AccessTools.Field(typeof(CompProjectileInterceptor), "lastInterceptTicks");
        c.Check("the shield is active", shield.Active);
        foreach (string side in Sides)
        {
            hitTick.SetValue(shield, -999999);
            Thing shell = Arrive(c, side, At(Ground), launcher);
            Fly(shell, 2000);
            var last = (Vector3)AccessTools.Property(shell.GetType(), "ExactPosition").GetValue(shell);
            int floors = shell.Position.z / Slot - Ground;
            Vector3 gap = last + new Vector3(0f, floors * 2f, -floors * Slot) - At(Ground).ToVector3ShiftedWithAltitude(0.5f);
            c.Check("a shield stops a shell from the " + side + " on its sphere", !shell.Spawned
                && (int)hitTick.GetValue(shield) == Find.TickManager.TicksGame && Mathf.Abs(gap.magnitude - shield.Props.radius) < 0.05f,
                new { last = last.ToString("F2"), distance = gap.magnitude, radius = shield.Props.radius });
        }
        generator.Destroy();
    }

    /// <summary>A shell launched on the map itself still vanishes past a floor's edge.</summary>
    private static void LocalShot(Context c, ThingDef def)
    {
        Thing mortar = GenSpawn.Spawn(ThingMaker.MakeThing(def, GenStuff.DefaultStuffFor(def)), At(Ground) + IntVec3.East * 36, c.Map);
        mortar.SetFaction(Faction.OfPlayer);
        foreach (float rotation in new[] { 0f, 180f })
        {
            var blasts = c.Map.listerThings.AllThings.Count(t => t is Explosion);
            Thing shell = GenSpawn.Spawn(c.Def<ThingDef>("Bullet_81mmMortarShell_HE"), At(Ground), c.Map);
            AccessTools.Method(shell.GetType(), "Launch", new[] { typeof(Thing), typeof(Vector2), typeof(float), typeof(float),
                typeof(float), typeof(float), typeof(Thing), typeof(float) }).Invoke(shell, new object[]
                { mortar, new Vector2(Aim.x + 0.5f, At(Ground).z + 0.5f), Mathf.PI / 4f, rotation, 1f, 55f, null, -1f });
            Fly(shell, 2000);
            c.Check($"a local shell flying at {rotation} degrees vanishes at a floor's edge", !shell.Spawned
                && shell.Position.z % Slot == (rotation == 0f ? Slot - 3 : 0) && c.Map.listerThings.AllThings.Count(t => t is Explosion) == blasts,
                new { last = shell.Position.ToString() });
            if (shell.Spawned)
                shell.Destroy();
        }
        mortar.Destroy();
    }

    public override void Assert(Context c) { }

    public override void AfterReload(Context c)
    {
        Thing loaded = CrossLevelFireShow.Projectiles(c.Map).SingleOrDefault(shell => shell.GetUniqueLoadID() == airborneId);
        c.Check("the shell in flight is reloaded", loaded != null && loaded != airborne);
        if (loaded == null)
            return;
        var blasts = c.Map.listerThings.AllThings.Where(t => t is Explosion).ToArray();
        Fly(loaded, 2000);
        c.Check("the reloaded shell from the north explodes on its target", !loaded.Spawned
            && c.Map.listerThings.AllThings.Except(blasts).Any(t => t is Explosion && t.Position.DistanceTo(loaded.Position) < 3f)
            && loaded.Position.DistanceTo(At(Ground)) < 4f, new { last = loaded.Position.ToString() });
    }
}

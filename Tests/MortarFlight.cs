using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Rwtf;
using UnityEngine;
using Verse;

public class MortarFlightFixture : FixtureProvider
{
    private readonly int size;
    private readonly int bandCount;
    private readonly int surface;

    public MortarFlightFixture() : this(128) { }

    internal MortarFlightFixture(int size, int bandCount = 4, int surface = 0)
    {
        this.size = size;
        this.bandCount = bandCount;
        this.surface = surface;
    }

    public override FixtureContract Contract => new FixtureContract
    {
        Id = size == 128 ? "aasb-mortar-flight" : "aasb-mortar-flight-wide",
        Version = "1",
        Intent = "Four aligned bands with controlled mortar columns",
        HorizonTicks = 1200,
        Capabilities = new[] { "generated-map", "environment", "save-reload" },
        Interventions = new[] { "manual-four-band-layout", "controlled-flight-columns", "storyteller-disabled",
            "fixed-weather-temperature", "ambient-wildlife-disabled" },
        Invariants = new Dictionary<string, double> { { "bands", bandCount }, { "width", size } }
    };

    private static Type BandType => AccessTools.TypeByName("AsAboveSoBelow.ABBandMap");
    private static MapComponent Bands(Map map) => map.components.Single(BandType.IsInstanceOfType);

    public override void Setup(Context c)
    {
        var settings = AccessTools.Property(AccessTools.TypeByName("AsAboveSoBelow.ABMod"), "Settings").GetValue(null);
        var above = AccessTools.Field(settings.GetType(), "upperLevels");
        var below = AccessTools.Field(settings.GetType(), "lowerLevels");
        var savedAbove = above.GetValue(settings);
        var savedBelow = below.GetValue(settings);
        try
        {
            above.SetValue(settings, 0);
            below.SetValue(settings, 0);
            new MapRecipe { Size = size, Biome = "Desert", Weather = "Clear", Temperature = 21 }.Generate(c);
        }
        finally
        {
            above.SetValue(settings, savedAbove);
            below.SetValue(settings, savedBelow);
        }

        c.ConfigureEnvironment(new EnvironmentPolicy
        {
            Weather = "Clear", OutdoorC = 21, Storyteller = false,
            RandomDiseases = false, RandomMentalStates = false, SuppressWildlife = true
        });
        AccessTools.Method(BandType, "Setup").Invoke(Bands(c.Map), new object[] { bandCount, size / bandCount - 2, 0 });
        AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABBandedGeneration"), "Carve")
            .Invoke(null, new object[] { c.Map, Bands(c.Map) });
        // Vanilla's cave generator logs an error on floors this small, so basements are set afterwards.
        AccessTools.Field(BandType, "surfaceBand").SetValue(Bands(c.Map), surface);
        Bands(c.Map).FinalizeInit();
        c.RemoveRejectedPawnRelations();
    }

    public override void Validate(Context c, string stage)
    {
        bool passed = c.Map.Size.x == size && c.Map.Size.z == size
            && (int)AccessTools.Field(BandType, "bandCount").GetValue(Bands(c.Map)) == bandCount;
        c.Check("banded map at " + stage, passed);
        c.Event("fixture-validation", new { stage, supported = true, passed, invariants = Contract.Invariants });
    }
}

// Build with CrossLevelFireShow.cs.
public sealed class MortarFlightScenario : Rwtf.Scenario
{
    private const int Slot = 32;
    private static IntVec3 At(int x, int z, int band) => new IntVec3(x, 0, z + band * Slot);
    private static readonly System.Reflection.MethodInfo Step = AccessTools.Method(typeof(Projectile), "TickInterval");
    private static readonly System.Reflection.FieldInfo Destination = AccessTools.Field(typeof(Projectile), "destination");
    private static readonly System.Reflection.FieldInfo Countdown = AccessTools.Field(typeof(Projectile), "ticksToImpact");
    private Building_TurretGun lower;
    private Building_TurretGun upper;
    private bool done;
    private Projectile airborne;
    private IntVec3 reloadLanding;
    private IntVec3 reloadPosition;
    private int reloadTicks;
    private static MortarFlightScenario reloadObserver;
    private Harmony reloadHooks;
    private Projectile finalizedShell;
    private IntVec3 finalizedPosition;
    private int finalizedTicks;
    private int nativeTicks;

    private enum Surface { Floor, Mountain, Wall, WallTop, OccupiedRooftop }

    public override string Id => "aasb.mortar-flight";
    public override string Intent => "Cast mortar shells and exercise native launch, flight and impact across four bands";
    public override string EvidenceLevel => "direct-api";
    public override string ProgressionMode => "native-frames-v1";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };
    public override string[] RequiredDefs => new[] { "Turret_Mortar", "Turret_AutoMortar", "Shell_HighExplosive" };
    public override FixtureProvider Fixture => new MortarFlightFixture();

    public override bool AdvanceNative(Context c)
    {
        lower = PlaceMortar(c, 80, 0);
        upper = PlaceMortar(c, 97, 3);
        lower.gun.TryGetComp<CompChangeableProjectile>().LoadShell(c.Def<ThingDef>("Shell_HighExplosive"), 1);
        IntVec3 aimUp = At(24, 14, 2);
        IntVec3 aimDown = At(24, 14, 0);
        c.Check("minimum range uses the in-band distance",
            !lower.AttackVerb.TryFindShootLineFromTo(lower.Position, At(81, 14, 2), out _));
        CheckLaunchRoof(c, lower, aimDown, aimUp);

        RunShot(c, "up to solid floor", lower, aimUp, floorBand: 2);
        RunShot(c, "down through two rooftops", upper, aimDown, floorBand: 0);
        RunShot(c, "down stopped by intermediate floor", upper, aimDown, floorBand: 1);
        RunShot(c, "down stopped by mountain top", upper, aimDown, floorBand: 2, Surface.Mountain);
        RunShot(c, "down stopped by a roofless wall", upper, aimDown, floorBand: 2, Surface.Wall);
        RunShot(c, "down stopped by a wall top", upper, aimDown, floorBand: 2, Surface.WallTop);
        RunShot(c, "down stopped by an occupied rooftop", upper, aimDown, floorBand: 2, Surface.OccupiedRooftop);
        IntVec3 aimAcross = At(24, 14, 3);
        RunShot(c, "same floor to open ground", lower, aimDown, floorBand: 0);
        RunShot(c, "same floor stopped by an upper floor", lower, aimDown, floorBand: 2);
        RunShot(c, "same floor on the top level", upper, aimAcross, floorBand: 3);
        RunShot(c, "same floor on the top level through open air", upper, aimAcross, floorBand: 1);
        var autoMortar = PlaceMortar(c, 88, 0, "Turret_AutoMortar");
        RunShot(c, "auto mortar up to solid floor", autoMortar, aimUp, floorBand: 2);
        SaveAirborneShot(c, autoMortar, aimUp);
        done = true;
        return true;
    }

    /// <summary>Both turrets must treat a floor or roof on any upper level over their anchor cell
    /// as vanilla treats a roof there, for targets on every floor.</summary>
    internal static void CheckLaunchRoof(Context c, Building_Turret turret, params IntVec3[] aims)
    {
        IntVec3 Up(int levels) => turret.Position + IntVec3.North * (Slot * levels);
        void With(string label, IntVec3 cell, string terrain, bool roof, bool refused)
        {
            TerrainDef original = cell.GetTerrain(c.Map);
            if (terrain != null) c.Map.terrainGrid.SetTerrain(cell, c.Def<TerrainDef>(terrain));
            if (roof) c.Map.roofGrid.SetRoof(cell, RoofDefOf.RoofConstructed);
            try { Check(label, refused); }
            finally
            {
                if (roof) c.Map.roofGrid.SetRoof(cell, null);
                if (terrain != null) c.Map.terrainGrid.SetTerrain(cell, original);
            }
        }
        void Check(string label, bool refused)
        {
            string reason = "CannotFire".Translate() + ": " + "Roofed".Translate().CapitalizeFirst();
            var command = turret.GetGizmos().OfType<Command_VerbTarget>().Single();
            c.Check(label + (refused ? " disables" : " allows") + " the attack command",
                command.Disabled == refused && (!refused || command.disabledReason == reason),
                new { command.Disabled, command.disabledReason });
            c.Check(label + (refused ? " shows" : " omits") + " the roofed reason",
                turret.GetInspectString().Contains(reason) == refused);
            var forced = AccessTools.Field(typeof(Building_Turret), "forcedTarget");
            var warmup = AccessTools.Field(turret.GetType(), "burstWarmupTicksLeft");
            foreach (IntVec3 aim in aims)
            {
                forced.SetValue(turret, new LocalTargetInfo(aim));
                warmup.SetValue(turret, 0);
                AccessTools.Method(turret.GetType(), "TryStartShootSomething").Invoke(turret, new object[] { false });
                int ticks = (int)warmup.GetValue(turret);
                c.Check(label + (refused ? " refuses" : " starts") + " a shot at " + aim,
                    ticks > 0 != refused && turret.CurrentTarget.IsValid != refused,
                    new { ticks, target = turret.CurrentTarget.ToString() });
                AccessTools.Method(turret.GetType(), "ResetForcedTarget").Invoke(turret, null);
                AccessTools.Method(turret.GetType(), "ResetCurrentTarget").Invoke(turret, null);
            }
        }

        Check("open sky", false);
        With("a floor directly above", Up(1), "Concrete", false, true);
        With("a floor two levels up", Up(2), "Concrete", false, true);
        With("a roof on the level above", Up(1), null, true, true);
        With("a roof on the mortar's own level", Up(0), null, true, true);
        With("a floor over a cell other than the anchor", Up(1) + IntVec3.East, "Concrete", false, false);
    }

    internal static Building_TurretGun PlaceMortar(Context c, int x, int band, string defName = "Turret_Mortar")
    {
        for (int b = 0; b < 4; b++)
        {
            foreach (IntVec3 cell in new CellRect(x - 1, 13 + b * Slot, 3, 3))
            {
                Clear(c, cell, c.Def<TerrainDef>(b == band || b == 0 ? "Concrete" : "AB_OpenAir"));
            }
        }
        var def = c.Def<ThingDef>(defName);
        var mortar = (Building_TurretGun)GenSpawn.Spawn(
            ThingMaker.MakeThing(def, def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null),
            At(x, 14, band), c.Map, Rot4.North);
        mortar.SetFaction(Faction.OfPlayer);
        return mortar;
    }

    internal static void Clear(Context c, IntVec3 cell, TerrainDef terrain)
    {
        foreach (Thing thing in cell.GetThingList(c.Map).Where(t => t is not Pawn).ToArray())
        {
            if (thing.def.destroyable) thing.Destroy();
            else thing.DeSpawn();
        }
        c.Map.roofGrid.SetRoof(cell, null);
        c.Map.terrainGrid.SetTerrain(cell, terrain);
    }

    private static void RunShot(Context c, string name, Building_TurretGun mortar, IntVec3 aim, int floorBand,
        Surface surface = Surface.Floor)
    {
        var ammo = mortar.gun.TryGetComp<CompChangeableProjectile>();
        if (ammo is { Loaded: false })
            ammo.LoadShell(c.Def<ThingDef>("Shell_HighExplosive"), 1);
        c.Check(name + " has a valid shoot line",
            mortar.AttackVerb.TryFindShootLineFromTo(mortar.Position, aim, out _));
        var before = CrossLevelFireShow.Projectiles(c.Map);
        Vector3 muzzle = mortar.DrawPos;
        bool fired = CrossLevelFireShow.CastShot(mortar.AttackVerb, aim);
        Projectile shell = CrossLevelFireShow.Projectiles(c.Map).Except(before).OfType<Projectile>().Single();
        c.Check(name + " starts at the muzzle and consumes its shell",
            fired && ammo?.Loaded != true && shell.def.projectile.flyOverhead
            && shell.Position == muzzle.ToIntVec3() && (shell.DrawPos - muzzle).Yto0().sqrMagnitude < 0.0001f);

        Vector3 destination = (Vector3)Destination.GetValue(shell);
        IntVec3 scatter = destination.ToIntVec3();
        int z = scatter.z % Slot;
        int ticks = (int)Countdown.GetValue(shell);
        int expectedTicks = Mathf.CeilToInt((muzzle - destination).magnitude / shell.def.projectile.SpeedTilesPerTick);
        c.Check(name + " uses native flight time and in-band scatter", ticks == expectedTicks
            && z < Slot - 2 && shell.usedTarget.Cell.z / Slot == aim.z / Slot,
            new { ticks, expectedTicks, scatter = shell.usedTarget.Cell.ToString(), aim = aim.ToString() });

        // Build the stack at the scattered cell. A merely aimed-at column must never be breached.
        for (int band = 0; band < 4; band++)
        {
            string terrain = band == 0 || band == floorBand ? "Concrete" : band == 3 ? "AB_OpenAir" : "AB_RoofSurface";
            Clear(c, At(scatter.x, z, band), c.Def<TerrainDef>(terrain));
        }
        bool down = mortar.Position.z / Slot == 3;
        bool thick = surface == Surface.Mountain;
        IntVec3 landing = At(scatter.x, z, floorBand);
        IntVec3 belowLanding = landing - IntVec3.North * Slot;
        if (down)
        {
            c.Map.roofGrid.SetRoof(At(scatter.x, z, 0), RoofDefOf.RoofConstructed);
            c.Map.roofGrid.SetRoof(At(scatter.x, z, 1), thick ? RoofDefOf.RoofRockThick : RoofDefOf.RoofConstructed);
        }

        Thing occupant = null;
        if (surface == Surface.Wall)
        {
            occupant = SpawnStructure(c, "Wall", landing);
            c.Map.terrainGrid.SetTerrain(landing, c.Def<TerrainDef>("AB_OpenAir"));
            c.Map.terrainGrid.SetTerrain(landing + IntVec3.North * Slot, c.Def<TerrainDef>("AB_OpenAir"));
            c.Check(name + " fixture has a full edifice in open air without roof",
                occupant == landing.GetEdifice(c.Map) && occupant.def.Fillage == FillCategory.Full
                && !landing.Roofed(c.Map) && landing.GetTerrain(c.Map).defName == "AB_OpenAir");
        }
        else if (surface == Surface.WallTop)
        {
            occupant = SpawnStructure(c, "Wall", landing);
            var wallTop = landing + IntVec3.North * Slot;
            c.Check(name + " fixture has a wall top over the unroofed wall",
                !landing.Roofed(c.Map) && wallTop.GetTerrain(c.Map).defName == "AB_WallTop");
        }
        else if (surface == Surface.OccupiedRooftop)
        {
            SpawnStructure(c, "Column", belowLanding);
            c.Map.terrainGrid.SetTerrain(landing, c.Def<TerrainDef>("AB_RoofSurface"));
            occupant = SpawnStructure(c, "Column", landing);
            c.Check(name + " fixture has a non-full occupant on an unroofed roof surface",
                occupant.def.Fillage != FillCategory.Full && !landing.Roofed(c.Map)
                && landing.GetTerrain(c.Map).defName == "AB_RoofSurface");
        }
        else if (thick)
        {
            c.Map.terrainGrid.SetTerrain(landing, c.Def<TerrainDef>("AB_MountainTop"));
            var rockTops = AccessTools.TypeByName("AsAboveSoBelow.ABRockTops");
            c.Check("mountain cap covers the thick roof", belowLanding.GetRoof(c.Map)?.isThickRoof == true &&
                (bool)AccessTools.Method(rockTops, "IsMountainTop").Invoke(null, new object[] { landing.GetTerrain(c.Map) }));
        }
        int hp = occupant?.HitPoints ?? 0;
        var existingExplosions = c.Map.listerThings.ThingsOfDef(ThingDefOf.Explosion).ToArray();
        try
        {
            int elapsed = 0;
            while (shell.Spawned && elapsed < 240)
            {
                Step.Invoke(shell, new object[] { 1 });
                elapsed++;
                if (elapsed == 1)
                    c.Check(name + " uses the top band for native flight", shell.Spawned && shell.Position.z / Slot == 3);
            }
            c.Check(name + " resolves at the scattered landing cell on time",
                !shell.Spawned && shell.Position == landing && elapsed == ticks,
                new { actual = shell.Position.ToString(), expected = landing.ToString(), elapsed, ticks });
            var explosion = c.Map.listerThings.ThingsOfDef(ThingDefOf.Explosion)
                .Except(existingExplosions).OfType<Explosion>().SingleOrDefault();
            c.Check(name + " explodes on the landing band", explosion?.Position == landing);
            if (occupant != null && explosion != null)
            {
                AccessTools.Method(typeof(Explosion), "Tick").Invoke(explosion, null);
                c.Check(name + " damages the occupant", occupant.Destroyed || occupant.HitPoints < hp,
                    new { before = hp, after = occupant.HitPoints });
            }
            if (down)
            {
                c.Check(name + " preserves or breaches the correct roofs",
                    At(scatter.x, z, 0).Roofed(c.Map) == (thick || floorBand > 0)
                    && At(scatter.x, z, 1).Roofed(c.Map) == (floorBand >= 2));
            }
        }
        finally
        {
            if (shell.Spawned) shell.Destroy();
        }
    }

    private void SaveAirborneShot(Context c, Building_TurretGun mortar, IntVec3 aim)
    {
        var before = CrossLevelFireShow.Projectiles(c.Map);
        c.Check("auto mortar fires the reload shot", CrossLevelFireShow.CastShot(mortar.AttackVerb, aim));
        airborne = CrossLevelFireShow.Projectiles(c.Map).Except(before).OfType<Projectile>().Single();
        Step.Invoke(airborne, new object[] { 1 });
        IntVec3 scatter = ((Vector3)Destination.GetValue(airborne)).ToIntVec3();
        reloadLanding = At(scatter.x, scatter.z % Slot, 2);
        Clear(c, reloadLanding, c.Def<TerrainDef>("Concrete"));
        Clear(c, reloadLanding + IntVec3.North * Slot, c.Def<TerrainDef>("AB_OpenAir"));
        reloadTicks = (int)Countdown.GetValue(airborne);
        reloadPosition = airborne.Position;
        CheckProjectedView(c, airborne, "intermediate floor", 1);
        CheckProjectedView(c, airborne, "target before reload", 2);
    }

    private static void CheckProjectedView(Context c, Projectile shell, string phase, int band)
    {
        CrossLevelFireShow.ViewLevel(c.Map, band);
        var targetViewCell = At(shell.Position.x, shell.Position.z % Slot, band);
        var camera = Find.CameraDriver;
        // The batch frame has already computed the camera rect. Set its cached value
        // to exercise both native culling and the projected tick rate.
        var rect = AccessTools.Field(typeof(CameraDriver), "lastViewRect");
        var frame = AccessTools.Field(typeof(CameraDriver), "lastViewRectGetFrame");
        object previousRect = rect.GetValue(camera);
        object previousFrame = frame.GetValue(camera);
        try
        {
            rect.SetValue(camera, CellRect.CenteredOn(targetViewCell, 6));
            frame.SetValue(camera, Time.frameCount);
            var view = camera.CurrentViewRect.ExpandedBy(3);
            c.Check("airborne shell advances each tick from the " + phase,
                view.Contains(targetViewCell) && !view.Contains(shell.Position) && shell.UpdateRateTicks == 1,
                new { shell = shell.Position.ToString(), targetViewCell = targetViewCell.ToString(),
                    rate = shell.UpdateRateTicks, view = view.ToString() });
        }
        finally
        {
            rect.SetValue(camera, previousRect);
            frame.SetValue(camera, previousFrame);
        }
    }

    public override void AfterReload(Context c)
    {
        var shell = CrossLevelFireShow.Projectiles(c.Map).OfType<Projectile>()
            .SingleOrDefault(p => p.GetUniqueLoadID() == airborne.GetUniqueLoadID());
        RemoveReloadHooks();
        c.Check("airborne shell reloads with the same identity, position and clock before the load tick",
            shell != null && ReferenceEquals(shell, finalizedShell) && !ReferenceEquals(shell, airborne)
            && finalizedPosition == reloadPosition && finalizedTicks == reloadTicks,
            new { id = shell?.GetUniqueLoadID(), finalizedTicks, reloadTicks,
                finalizedPosition = finalizedPosition.ToString(), reloadPosition = reloadPosition.ToString() });
        if (shell == null)
            return;

        int callbackTicks = (int)Countdown.GetValue(shell);
        c.Check("callback clock matches the observed native flight steps",
            callbackTicks == reloadTicks - nativeTicks, new { callbackTicks, reloadTicks, nativeTicks });
        CheckProjectedView(c, shell, "target after reload", 2);
        int elapsed = 0;
        while (shell.Spawned && elapsed < 240)
        {
            Step.Invoke(shell, new object[] { 1 });
            elapsed++;
        }
        c.Check("reloaded shell reaches the scattered target floor on the remaining clock",
            !shell.Spawned && nativeTicks + elapsed == reloadTicks && shell.Position == reloadLanding,
            new { elapsed, nativeTicks, expectedTicks = reloadTicks, landing = shell.Position.ToString(), expected = reloadLanding.ToString() });
        if (shell.Spawned)
            shell.Destroy();
    }

    internal static Thing SpawnStructure(Context c, string defName, IntVec3 cell) =>
        GenSpawn.Spawn(ThingMaker.MakeThing(c.Def<ThingDef>(defName), ThingDefOf.Steel), cell, c.Map);

    public override void Assert(Context c)
    {
        c.Check("all mortar flights exercised", done);
        if (!done)
            return;

        reloadObserver = this;
        reloadHooks = new Harmony("aasb.test.mortar-flight.reload");
        reloadHooks.Patch(AccessTools.Method(typeof(Game), nameof(Game.FinalizeInit)),
            postfix: new HarmonyMethod(typeof(MortarFlightScenario), nameof(CaptureLoadedShell)));
        reloadHooks.Patch(Step,
            postfix: new HarmonyMethod(typeof(MortarFlightScenario), nameof(RecordNativeStep)));
    }

    private static void CaptureLoadedShell(Game __instance)
    {
        var observer = reloadObserver;
        var shell = __instance.Maps.SelectMany(CrossLevelFireShow.Projectiles).OfType<Projectile>()
            .SingleOrDefault(p => p.GetUniqueLoadID() == observer.airborne.GetUniqueLoadID());
        observer.finalizedShell = shell;
        if (shell == null)
            return;

        observer.finalizedPosition = shell.Position;
        observer.finalizedTicks = (int)Countdown.GetValue(shell);
    }

    private static void RecordNativeStep(Projectile __instance, int delta)
    {
        var observer = reloadObserver;
        if (ReferenceEquals(__instance, observer.finalizedShell))
            observer.nativeTicks += delta;
    }

    private void RemoveReloadHooks()
    {
        reloadHooks?.UnpatchAll(reloadHooks.Id);
        reloadHooks = null;
        reloadObserver = null;
    }

    public override void Teardown(Context c) => RemoveReloadHooks();
}

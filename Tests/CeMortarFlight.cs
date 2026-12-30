using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Rwtf;
using UnityEngine;
using Verse;

// Build with MortarFlight.cs and CrossLevelFireShow.cs.
public sealed class CeMortarFlightScenario : Rwtf.Scenario
{
    private const int Slot = 32;
    private static Thing observedFuse;
    private static int fuseImpacts;
    private static readonly Type Projectile = AccessTools.TypeByName("CombatExtended.ProjectileCE");
    private static readonly PropertyInfo Exact = AccessTools.Property(Projectile, "ExactPosition");
    private static readonly MethodInfo Step = AccessTools.Method(Projectile, "Tick");
    private static readonly IntVec3 GroundAim = new(34, 0, 14);
    private readonly Building[] mortars = new Building[2];
    private readonly CellRect landing = new(19, 5, 30, 19);
    private readonly List<int> visited = new();
    private Thing airborne;
    private string airborneId;
    private Vector3 savedPosition;
    private int savedClock;
    private int test;
    private float apex;
    private readonly List<Thing> roofOccupants = new();

    public override string Id => "aasb.ce-mortar-flight";
    public override string Intent => "Exercise CE mortar launch, floor planes, shield contact and in-flight save and reload";
    public override string EvidenceLevel => "direct-api";
    public override string ProgressionMode => "native-frames-v1";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2", "CETeam.CombatExtended", "ludeon.rimworld.royalty", "ludeon.rimworld.odyssey" };
    public override string[] RequiredDefs => new[] { "Turret_Mortar", "ShieldGeneratorMortar", "GravshipShieldGenerator" };
    public override FixtureProvider Fixture => new MortarFlightFixture();

    private static IntVec3 At(IntVec3 cell, int band) => cell + IntVec3.North * (band * Slot);
    private static Vector3 Position(Thing shell) => (Vector3)Exact.GetValue(shell);
    private static int Clock(Thing shell) => (int)AccessTools.Field(Projectile, "intTicksToImpact").GetValue(shell);

    public override void Setup(Context c)
    {
        var sand = c.Def<TerrainDef>("Sand");
        var open = c.Def<TerrainDef>("AB_OpenAir");
        for (int band = 0; band < 4; band++)
        {
            foreach (IntVec3 column in new CellRect(9, 3, 82, 23))
            {
                IntVec3 cell = At(column, band);
                foreach (Thing thing in cell.GetThingList(c.Map).ToArray())
                {
                    if (thing is Pawn)
                        continue;
                    if (thing.def.destroyable)
                        thing.Destroy();
                    else
                        thing.DeSpawn();
                }
                c.Map.roofGrid.SetRoof(cell, null);
                c.Map.terrainGrid.SetTerrain(cell, band == 0 ? sand : open);
            }
        }

        var mortarDef = c.Def<ThingDef>("Turret_Mortar");
        var source = new IntVec3(77, 0, 14);
        foreach (IntVec3 cell in GenAdj.OccupiedRect(At(source, 2), Rot4.North, mortarDef.size))
            c.Map.terrainGrid.SetTerrain(cell, c.Def<TerrainDef>("Concrete"));
        for (int i = 0; i < mortars.Length; i++)
        {
            var stuff = mortarDef.MadeFromStuff ? GenStuff.DefaultStuffFor(mortarDef) : null;
            IntVec3 cell = i == 0 ? source - IntVec3.North * 6 : At(source, 2);
            var mortar = (Building)GenSpawn.Spawn(ThingMaker.MakeThing(mortarDef, stuff),
                cell, c.Map, Rot4.North);
            mortar.SetFaction(Faction.OfPlayer);
            mortars[i] = mortar;
            c.Check("mortar in open sky at band " + i * 2,
                mortar.Position == cell && !mortar.Position.Roofed(c.Map),
                new { actual = mortar.Position.ToString(), expected = cell.ToString() });
        }
        c.Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
    }

    private Thing Cast(Context c, int source, IntVec3 target, bool legal = true, string ammoDef = null)
    {
        Building mortar = mortars[source];
        var verb = (Verb)AccessTools.Property(mortar.GetType(), "AttackVerb").GetValue(mortar);
        var ammo = verb.EquipmentSource.AllComps.Single(comp => comp.GetType().FullName == "CombatExtended.CompAmmoUser");
        AccessTools.Method(ammo.GetType(), "ResetAmmoCount").Invoke(ammo, new object[] { ammoDef == null ? null : c.Def<ThingDef>(ammoDef) });
        var before = CrossLevelFireShow.Projectiles(c.Map);
        bool fired;
        // CE rolls the miss from the global seed. An unlucky roll lands outside the prepared window.
        Rand.PushState(419);
        try { fired = CrossLevelFireShow.CastShot(verb, target); }
        finally { Rand.PopState(); }
        Thing shell = CrossLevelFireShow.Projectiles(c.Map).Except(before).SingleOrDefault();
        c.Check("native mortar cast at " + target, legal
            ? fired && shell?.def.projectile.flyOverhead == true && Projectile.IsInstanceOfType(shell)
            : !fired && shell == null);
        if (!legal)
            return shell;
        if (shell == null)
            throw new InvalidOperationException("CE fired no shell at " + target);

        Vector3 muzzle = mortar.TrueCenter();
        Vector3 exact = Position(shell);
        var origin = (Vector2)AccessTools.Field(Projectile, "origin").GetValue(shell);
        c.Check("first launch is at the real muzzle " + test,
            shell.Position == exact.ToIntVec3() && shell.Position.z / Slot == source * 2
            && Vector2.Distance(origin, new Vector2(muzzle.x, muzzle.z)) < 0.01f
            && Vector2.Distance(origin, new Vector2(exact.x, exact.z)) < 0.01f,
            new { exact = exact.ToString("F4"), muzzle = muzzle.ToString("F4"), origin = origin.ToString("F4") });
        return shell;
    }

    private void Fly(Thing shell, int limit)
    {
        visited.Clear();
        apex = 0f;
        for (int i = 0; i < limit && shell.Spawned; i++)
        {
            int band = shell.Position.z / Slot;
            if (visited.Count == 0 || visited.Last() != band)
                visited.Add(band);
            apex = Mathf.Max(apex, Position(shell).y + band * 2f);
            Step.Invoke(shell, null);
        }
    }

    private void CheckLanding(Context c, Thing shell, int band)
    {
        IntVec3 cell = shell.Position;
        c.Check("shell ends in the local scatter window on band " + band,
            !shell.Spawned && cell.z / Slot == band && landing.Contains(At(cell, -band))
            && cell == Position(shell).ToIntVec3(),
            new { test, cell = cell.ToString(), exact = Position(shell).ToString("F4"), visited, apex });
    }

    public override bool AdvanceNative(Context c)
    {
        CrossLevelFireShow.CloseDialogs(always: true);
        if (c.Map.listerThings.AllThings.Any(thing => thing is Explosion))
            return false;

        switch (test++)
        {
            case 0:
                Cast(c, 0, At(mortars[0].Position - IntVec3.East * 3, 2), legal: false);
                Thing down = Cast(c, 1, GroundAim);
                Fly(down, 850);
                CheckLanding(c, down, 0);
                c.Check("downward shot first rises then descends through existing levels",
                    visited.SequenceEqual(new[] { 2, 3, 2, 1, 0 }) && apex > 20f);
                return false;
            case 1:
                SetLayer(c, 2, "Concrete", null);
                Thing up = Cast(c, 0, At(GroundAim, 2));
                Fly(up, 850);
                CheckLanding(c, up, 2);
                c.Check("upward shot also descends from above the top floor",
                    visited.SequenceEqual(new[] { 0, 1, 2, 3, 2 }) && apex > 20f);
                return false;
            case 2:
                SetLayer(c, 0, "Sand", RoofDefOf.RoofConstructed);
                for (int band = 1; band <= 3; band++)
                    SetLayer(c, band, "AB_RoofSurface", band == 3 ? null : RoofDefOf.RoofConstructed);
                int[] roofCounts = Enumerable.Range(0, 3).Select(band => CountRoofs(c, band)).ToArray();
                Thing roofs = Cast(c, 1, GroundAim);
                Fly(roofs, 850);
                CheckLanding(c, roofs, 0);
                c.Check("empty roof layers breached before reaching the bottom",
                    visited.Contains(1) && Enumerable.Range(0, 3)
                        .All(band => CountRoofs(c, band) < roofCounts[band]));
                return false;
            case 3:
                SetLayer(c, 0, "Sand", null);
                SetLayer(c, 1, "AB_OpenAir", RoofDefOf.RoofRockThick);
                SetLayer(c, 2, "AB_MountainTop", null);
                SetLayer(c, 3, "AB_OpenAir", null);
                Thing cap = Cast(c, 1, GroundAim);
                Fly(cap, 850);
                CheckLanding(c, cap, 2);
                c.Check("cap stops the shell above the intact thick roof",
                    At(cap.Position, -1).GetRoof(c.Map) == RoofDefOf.RoofRockThick);
                return false;
            case 4:
                SetLayer(c, 1, "AB_OpenAir", RoofDefOf.RoofConstructed);
                SetLayer(c, 2, "AB_RoofSurface", null);
                Thing occupied = Cast(c, 1, GroundAim);
                var destination = (Vector2)AccessTools.Field(Projectile, "Destination").GetValue(occupied);
                IntVec3 predicted = new(Mathf.FloorToInt(destination.x), 0, Mathf.FloorToInt(destination.y));
                var sandbag = c.Def<ThingDef>("Sandbags");
                foreach (IntVec3 cell in CellRect.CenteredOn(predicted, 2))
                {
                    Thing building = ThingMaker.MakeThing(sandbag,
                        sandbag.MadeFromStuff ? GenStuff.DefaultStuffFor(sandbag) : null);
                    roofOccupants.Add(GenSpawn.Spawn(building, cell, c.Map));
                }
                Fly(occupied, 850);
                CheckLanding(c, occupied, 2);
                c.Check("occupied rooftop stops the shell without breaching its supporting roof",
                    At(occupied.Position, -1).Roofed(c.Map));
                return false;
            case 5:
                foreach (Thing building in roofOccupants.Where(thing => thing.Spawned))
                    building.Destroy();
                SetLayer(c, 1, "AB_OpenAir", null);
                SetLayer(c, 2, "AB_OpenAir", null);
                CheckShield(c, shooter: 1, targetBand: 0);
                CheckShield(c, shooter: 1, targetBand: 0, "GravshipShieldGenerator");
                CheckShield(c, shooter: 0, targetBand: 0, "GravshipShieldGenerator", shieldBand: 2);
                SetLayer(c, 2, "AB_OpenAir", null);
                return false;
            case 6:
                SetLayer(c, 2, "Concrete", null);
                CheckShield(c, shooter: 0, targetBand: 2);
                SetLayer(c, 2, "AB_OpenAir", null);
                return false;
            case 7:
                CheckBullets(c);
                CheckRoofedWallFuse(c);
                return false;
            default:
                airborne = Cast(c, 0, GroundAim, ammoDef: "Shell_HighExplosive");
                Fly(airborne, 80);
                airborneId = airborne.GetUniqueLoadID();
                savedPosition = Position(airborne);
                savedClock = Clock(airborne);
                c.Check("same-floor shot saved in open sky", airborne.Spawned && airborne.Position.z / Slot == 3);
                return true;
        }
    }

    private void CheckRoofedWallFuse(Context c)
    {
        const float roofHeight = 2f;
        Thing shell;
        Rand.PushState(419);
        try
        {
            shell = Cast(c, 0, GroundAim, ammoDef: "Shell_HighExplosive_HFuzed");
        }
        finally { Rand.PopState(); }

        // Isolate the fuse contact from CE's deferred fragment ticks.
        var comps = ((ThingWithComps)shell).AllComps;
        var fragments = comps.Single(comp => comp.GetType().FullName == "CombatExtended.CompFragments");
        comps.Remove(fragments);
        c.Event("ce-roof-fuse-fragments-disabled", new { shell = shell.def.defName });

        var wallCells = new HashSet<IntVec3>();
        var walls = new List<Thing>();
        ThingDef wallDef = c.Def<ThingDef>("Wall");
        FieldInfo armed = AccessTools.Field(shell.GetType(), "armed");
        var probe = new Harmony("aasb.test.ce-mortar-roof-fuse");
        probe.Patch(AccessTools.DeclaredMethod(Projectile, "Impact", new[] { typeof(Thing) }),
            prefix: new HarmonyMethod(typeof(CeMortarFlightScenario), nameof(CountFuseImpact)));
        fuseImpacts = 0;
        observedFuse = shell;
        try
        {
            for (int i = 0; i < 850 && shell.Spawned; i++)
            {
                Vector3 before = Position(shell);
                Step.Invoke(shell, null);
                Vector3 after = Position(shell);
                if (walls.Count == 0 && shell.Spawned && shell.Position.z / Slot == 3
                    && after.y <= 4f && after.y > roofHeight && after.y < before.y
                    && (bool)armed.GetValue(shell))
                {
                    foreach (IntVec3 cell in CellRect.CenteredOn(after.ToIntVec3(), 2))
                    {
                        c.Map.terrainGrid.SetTerrain(cell, c.Def<TerrainDef>("Concrete"));
                        var wall = ThingMaker.MakeThing(wallDef, GenStuff.DefaultStuffFor(wallDef));
                        walls.Add(GenSpawn.Spawn(wall, cell, c.Map));
                        c.Map.roofGrid.SetRoof(cell, RoofDefOf.RoofConstructed);
                        if (cell.GetEdifice(c.Map) == wall && wall.def.Fillage == FillCategory.Full)
                            wallCells.Add(cell);
                    }
                }
            }

            Vector3 contact = Position(shell);
            bool finite = float.IsFinite(contact.x) && float.IsFinite(contact.y) && float.IsFinite(contact.z);
            c.Check("armed 81mm fuse reaches a roofed wall three bands above its aim and impacts once",
                !shell.Spawned && wallCells.Count > 0 && finite && wallCells.Contains(contact.ToIntVec3())
                && Mathf.Abs(contact.y - roofHeight) < 0.001f && fuseImpacts == 1,
                new { walls = wallCells.Count, finite, contact = contact.ToString("F4"), fuseImpacts });
        }
        finally
        {
            observedFuse = null;
            probe.UnpatchAll(probe.Id);
            if (shell.Spawned)
                shell.Destroy();
            foreach (Thing wall in walls)
            {
                if (wall.Spawned)
                    wall.Destroy();
                c.Map.roofGrid.SetRoof(wall.Position, null);
                c.Map.terrainGrid.SetTerrain(wall.Position, c.Def<TerrainDef>("AB_OpenAir"));
            }
        }
    }

    private static void CountFuseImpact(Thing __instance)
    {
        if (__instance == observedFuse)
            fuseImpacts++;
    }

    private void CheckShield(Context c, int shooter, int targetBand, string shieldDef = "ShieldGeneratorMortar", int shieldBand = 0)
    {
        ThingDef def = c.Def<ThingDef>(shieldDef);
        IntVec3 center = At(GroundAim, shieldBand);
        if (shieldBand > 0)
            foreach (IntVec3 cell in CellRect.CenteredOn(center, 2))
                c.Map.terrainGrid.SetTerrain(cell, c.Def<TerrainDef>("Concrete"));
        Thing generator = GenSpawn.Spawn(ThingMaker.MakeThing(def, def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null), center, c.Map);
        generator.SetFaction(Faction.OfMechanoids);
        generator.TryGetComp<CompCanBeDormant>()?.WakeUp();
        var shield = generator.TryGetComp<CompProjectileInterceptor>();
        if (shield.HitPointsMax > 0)
        {
            shield.currentHitPoints = shield.HitPointsMax;
            shield.Activate();
        }
        c.Check($"hostile {shieldDef} on floor {shieldBand} is active", shield.Active && shield.Props.interceptAirProjectiles
            && generator.Position == center);
        var hitTick = AccessTools.Field(typeof(CompProjectileInterceptor), "lastInterceptTicks");
        object before = hitTick.GetValue(shield);
        Thing intercepted = Cast(c, shooter, At(GroundAim, targetBand));
        Fly(intercepted, 850);
        Vector3 contact = Position(intercepted);
        int bandAtContact = intercepted.Position.z / Slot;
        contact += new Vector3(0f, (bandAtContact - shieldBand) * 2f, (shieldBand - bandAtContact) * Slot);
        float distance = (contact - center.ToVector3ShiftedWithAltitude(0.5f)).magnitude;
        c.Check($"{shieldDef} on floor {shieldBand} intercepts above target band {targetBand}",
            !intercepted.Spawned && !Equals(before, hitTick.GetValue(shield))
            && bandAtContact > targetBand && contact.y > 2f && apex > shield.Props.radius
            && Mathf.Abs(distance - shield.Props.radius) < 0.02f,
            new { contact = contact.ToString("F4"), distance, radius = shield.Props.radius, apex, visited });
        generator.Destroy();
    }

    private void CheckBullets(Context c)
    {
        ThingDef def = c.Def<ThingDef>("GravshipShieldGenerator");
        IntVec3 center = At(GroundAim, 1);
        foreach (IntVec3 cell in CellRect.CenteredOn(center, 2))
            c.Map.terrainGrid.SetTerrain(cell, c.Def<TerrainDef>("Concrete"));
        Thing generator = GenSpawn.Spawn(ThingMaker.MakeThing(def, def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null), center, c.Map);
        generator.SetFaction(Faction.OfMechanoids);
        var shield = generator.TryGetComp<CompProjectileInterceptor>();
        shield.currentHitPoints = shield.HitPointsMax;
        shield.Activate();
        // The shield's circle reaches into the next floors' rows on the map.
        foreach (Vector3 way in new[] { Vector3.right, Vector3.forward, Vector3.back })
        {
            Vector3 rim = center.ToVector3ShiftedWithAltitude(1f) + way * shield.Props.radius;
            int band = rim.ToIntVec3().z / Slot;
            Thing bullet = GenSpawn.Spawn(c.Def<ThingDef>("Bullet_556x45mmNATO_FMJ"), (rim + way * 0.3f).ToIntVec3(), c.Map);
            AccessTools.Field(Projectile, "launcher").SetValue(bullet, mortars[0]);
            AccessTools.Field(Projectile, "LastPos").SetValue(bullet, rim + way * 0.3f);
            Exact.SetValue(bullet, rim - way * 0.3f);
            bool hit = (bool)AccessTools.Method(Projectile, "CheckIntercept", new[] { typeof(Thing), typeof(CompProjectileInterceptor), typeof(bool) })
                .Invoke(bullet, new object[] { generator, shield, false });
            c.Check($"gravship shield on floor 1 {(band == 1 ? "stops" : "ignores")} a CE bullet on floor {band}",
                hit == (way == Vector3.right) && (band == 1) == (way == Vector3.right), new { rim = rim.ToString("F2"), hit });
            if (bullet.Spawned)
                bullet.Destroy();
        }
        generator.Destroy();
        foreach (IntVec3 cell in CellRect.CenteredOn(center, 2))
            c.Map.terrainGrid.SetTerrain(cell, c.Def<TerrainDef>("AB_OpenAir"));
    }

    private int CountRoofs(Context c, int band) => landing.Count(cell => At(cell, band).Roofed(c.Map));

    private void SetLayer(Context c, int band, string terrain, RoofDef roof)
    {
        foreach (IntVec3 column in landing)
        {
            IntVec3 cell = At(column, band);
            c.Map.terrainGrid.SetTerrain(cell, c.Def<TerrainDef>(terrain));
            c.Map.roofGrid.SetRoof(cell, roof);
        }
    }

    public override void Assert(Context c) => c.Check("completed CE flight cases before reload", test == 9);

    public override void AfterReload(Context c)
    {
        Thing loaded = CrossLevelFireShow.Projectiles(c.Map).SingleOrDefault(shell => shell.GetUniqueLoadID() == airborneId);
        c.Check("in-flight CE shell persisted with its identity, position and clock",
            loaded != null && loaded != airborne && Vector3.Distance(Position(loaded), savedPosition) < 1f
            && Mathf.Abs(Clock(loaded) - savedClock) <= 1,
            new { airborneId, actual = loaded?.GetUniqueLoadID(), saved = savedPosition.ToString("F4"),
                restored = loaded == null ? null : Position(loaded).ToString("F4"), savedClock,
                restoredClock = loaded == null ? -1 : Clock(loaded) });
        if (loaded == null)
            return;
        Fly(loaded, 850);
        CheckLanding(c, loaded, 0);
        c.Check("reloaded same-floor shell descends through every crossed floor",
            visited.SequenceEqual(new[] { 3, 2, 1, 0 }));
    }
}

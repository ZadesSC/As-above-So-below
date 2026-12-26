using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using AsAboveSoBelow;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Rwtf;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;

// Issues #369, #361 and #354: Space is open to shots, clicks and sight, as open air is on the ground.
// Build it together with Tests/OrbitTiles.cs (the map, the plots and the helpers).
//
//   aasb.orbit-shots.orbit / .ground    Rifles, grenades, turrets, beams and explosions over one and two floors, what stops
//                                       them, clicks, view refresh and edges. Also runs with Combat Extended loaded.
//   aasb.orbit-shots.no-odyssey         The ground cases without the DLC.
//   aasb.orbit-shots.timing             kind=basic|ground: a fight across floors and section redraws.
//   aasb.orbit-shots.film    kind=basic|ground, --rendered only: the same scenes in orbit and on the ground.
public sealed class OrbitShotsFilm : OrbitTiles
{
    public override string Id => "aasb.orbit-shots.film";
    protected override string Kind => c?.Parameter("kind", "basic") ?? "basic";

    private IEnumerable<bool> Shot(string name, IntVec3 centre, float size)
    {
        ABBandView.SetBand(map, bands.BandOf(centre), false);
        for (int i = 0; i < 50; i++)
        {
            Find.CameraDriver.SetRootPosAndSize(centre.ToVector3Shifted(), size);
            Find.UIRoot.screenshotMode.Active = true;
            yield return false;
        }
        ScreenCapture.CaptureScreenshot(Path.Combine(c.Output, name + ".png"));
        for (int i = 0; i < 10; i++) yield return false;
        Find.UIRoot.screenshotMode.Active = false;
    }

    protected override void Prepare(Map map)
    {
        int now = GenTicks.TicksAbs, best = Enumerable.Range(0, 24).OrderByDescending(h => GenCelestial.CelestialSunGlow(map, now + h * 2500)).First();
        Find.TickManager.DebugSetTicksGame(Find.TickManager.TicksGame + best * 2500);
    }

    private ThingDef Rock => Orbit ? ThingDefOf.Vacstone : ThingDefOf.Granite;

    private void Room(CellRect r, int level, RoofDef roof)
    {
        foreach (var x in r.EdgeCells) Build(ThingDefOf.Wall, Shift(x, level));
        if (roof != null) foreach (var x in r.Cells) Roof(Shift(x, level), roof);
    }

    protected override IEnumerable<bool> Script()
    {
        Current.Game.CurrentMap = map;
        foreach (var x in map.AllCells) map.fogGrid.Unfog(x);
        if (Orbit) foreach (var w in Shot("0-generated-ledge", At(0, 0, 1), 26f)) yield return w;
        if (Orbit) foreach (var w in Shot("0-generated-ledge-close", At(14, 0, 1), 11f)) yield return w;
        ClearPlots();

        // 1: a hill with rock, a mined floor, a laid floor and bare rooftop upstairs.
        var hill = CellRect.CenteredOn(At(-18, 8), 8, 5);
        foreach (var x in hill.Cells)
        {
            Grid.SetTerrain(x, Rock.building.naturalTerrain);
            Build(Rock, x);
            Roof(x, RoofDefOf.RoofRockThin);
            var up = Shift(x, 1);
            if (x.x < hill.minX + 5) Grid.SetTerrain(up, Rock.building.naturalTerrain);
            else if (x.x < hill.minX + 9) Grid.SetTerrain(up, Rock.building.leaveTerrain);
            if (x.x > hill.minX + 1 && x.x < hill.minX + 5 && x.z > hill.minZ + 1 && x.z < hill.maxZ - 1) { Build(Rock, up); Roof(up, RoofDefOf.RoofRockThin); }
        }
        // 2: a roofed room, bare walls, a column.
        Room(new CellRect(At(2, 5).x, At(2, 5).z, 8, 7), 0, RoofDefOf.RoofConstructed);
        Room(new CellRect(At(13, 5).x, At(13, 5).z, 6, 7), 0, null);
        Build(ThingDefOf.Column, At(11, 8));
        // 3: a two-deck ship.
        var ship = CellRect.CenteredOn(At(-16, -9), 7, 5);
        if (Orbit) foreach (var x in ship.ExpandedBy(5).Cells) Grid.SetTerrain(x, TerrainDefOf.Space);
        foreach (var x in ship.Cells) Grid.SetFoundation(x, TerrainDefOf.Substructure);
        Room(ship.ContractedBy(1), 0, RoofDefOf.RoofConstructed);
        var upper = new CellRect(ship.minX + 3, ship.minZ + 2, 14, 7);
        foreach (var x in upper.Cells) Grid.SetFoundation(Shift(x, 1), TerrainDefOf.Substructure);
        Room(upper.ContractedBy(1), 1, null);
        // 4: a hole over the floor below. On a ground map the surface is real ground, so the same thing is one floor up.
        int hole = Orbit ? -1 : 0;
        var pit = CellRect.CenteredOn(At(12, -9), 9, 6);
        if (Orbit) foreach (var x in pit.Cells) Grid.SetTerrain(x, TerrainDefOf.Space);
        else foreach (var x in pit.ExpandedBy(3).Cells) if (!pit.Contains(x)) { Roof(x, RoofDefOf.RoofConstructed); }
        Room(new CellRect(pit.minX + 1, pit.minZ + 3, 7, 6), hole, RoofDefOf.RoofConstructed);
        Room(new CellRect(pit.minX + 11, pit.minZ + 3, 6, 6), hole, null);
        for (int i = 0; i < 6; i++) Build(ThingDefOf.Wall, new IntVec3(pit.minX - 1 + i, 0, pit.minZ).Moved(this, hole));
        for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) Grid.SetFoundation(new IntVec3(pit.minX + 9 + i, 0, pit.minZ + j).Moved(this, hole + 1), i == 2 ? c.Def<TerrainDef>("HeavyBridge") : TerrainDefOf.Substructure);
        for (int j = 0; j < 4; j++) Build(ThingDefOf.Wall, new IntVec3(pit.minX + 8, 0, pit.minZ - 0 + j).Moved(this, hole));
        yield return false;
        foreach (var w in Shot("1-hill", At(-18, 8, 1), 9f)) yield return w;
        foreach (var w in Shot("1-hill-two-up", At(-18, 8, 2), 9f)) yield return w;
        foreach (var w in Shot("2-station-roof", At(10, 8, 1), 9f)) yield return w;
        foreach (var w in Shot("3-ship-upper", At(-16, -9, 1), 10f)) yield return w;
        foreach (var w in Shot("3-ship-lower", At(-16, -9), 10f)) yield return w;
        foreach (var w in Shot("4-hole", At(12, -9, hole + 1), 10f)) yield return w;
        foreach (var w in Strip()) yield return w;
        c.Check("filmed", true);
    }

    // One round from the station's roof to the floor below, one frame a picture.
    private IEnumerable<bool> Strip()
    {
        Pawn Stand(IntVec3 x, Faction f)
        {
            var p = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, f, forceGenerateNewPawn: true, canGeneratePawnRelations: false, mustBeCapableOfViolence: true));
            p.equipment.DestroyAllEquipment();
            GenSpawn.Spawn(p, x, map);
            return p;
        }
        var from = Stand(At(5, 5, 1), Faction.OfPlayer);
        var to = Stand(At(5, 0), Faction.OfAncientsHostile);
        from.Rotation = Rot4.South;
        to.Rotation = Rot4.North;
        from.equipment.AddEquipment((ThingWithComps)ThingMaker.MakeThing(c.Def<ThingDef>("Gun_BoltActionRifle")));
        from.drafter.Drafted = true;
        from.skills.GetSkill(SkillDefOf.Shooting).Level = 20;
        to.stances.stunner.StunFor(100000, null, false, false);
        yield return false;
        bool line = from.equipment.PrimaryEq.PrimaryVerb.CanHitTarget(to);
        if (line)
        {
            var job = JobMaker.MakeJob(JobDefOf.AttackStatic, to);
            job.playerForced = true;
            from.jobs.StartJob(job, JobCondition.InterruptForced);
        }
        ABBandView.SetBand(map, bands.BandOf(from.Position), false);
        int pictures = 0;
        for (int i = 0; line && i < 900 && pictures < 40; i++)
        {
            Find.CameraDriver.SetRootPosAndSize(At(5, 3, 1).ToVector3Shifted(), 7f);
            Find.UIRoot.screenshotMode.Active = true;
            if (pictures > 0 || map.listerThings.AllThings.Any(t => t.def.projectile != null))
                ScreenCapture.CaptureScreenshot(Path.Combine(c.Output, $"5-shot-{pictures++:00}.png"));
            yield return false;
        }
        for (int f = 0; f < 10; f++) yield return false;
        Find.UIRoot.screenshotMode.Active = false;
        c.Event("strip", new { line, pictures, hurt = to.health.hediffSet.hediffs.Count, from = from.Position.ToString(), to = to.Position.ToString() });
        from.stances.CancelBusyStanceHard();
        // The save after the case would warn about memories of pawns that are gone.
        foreach (var p in map.mapPawns.AllPawns) p.needs?.mood?.thoughts.memories.Memories.Clear();
        from.Destroy();
        to.Destroy();
    }

    internal IntVec3 Up(IntVec3 x, int level) => Shift(x, level);
    public override void AfterReload(Context ctx) { }
}

internal static class OrbitShotsCells
{
    internal static IntVec3 Moved(this IntVec3 x, OrbitShotsFilm s, int level) => s.Up(x, level);
}

public abstract class OrbitShots : OrbitTiles
{
    private static readonly List<(Thing hit, Thing by)> damage = new();
    private static readonly List<IntVec3> blast = new();
    private static readonly List<string> bangs = new();
    private static void Damaged(Thing __instance, DamageInfo __0) => damage.Add((__instance, __0.Instigator));
    private static void Blasted(IntVec3 __0) => blast.Add(__0);

    protected static bool CE => ModsConfig.IsActive("CETeam.CombatExtended");
    private Harmony harmony;
    private TerrainDef Bridge => c.Def<TerrainDef>(ModsConfig.OdysseyActive ? "HeavyBridge" : "Bridge");

    // Combat Extended's dialog holds the game at tick 0, so the history is still empty when the home map goes.
    protected override void Prepare(Map map)
    {
        if (CE) foreach (var r in Find.History.Groups().SelectMany(g => g.recorders).Where(r => !r.records.Any())) r.records.Add(0f);
    }

    public override void Setup(Context ctx)
    {
        Bind(ctx);
        ClearPlots();
        harmony = new Harmony("aasb.tests.orbit-shots");
        harmony.Patch(AccessTools.Method(typeof(Thing), nameof(Thing.TakeDamage)), new HarmonyMethod(typeof(OrbitShots), nameof(Damaged)));
        harmony.Patch(AccessTools.Method(typeof(Explosion), "AffectCell"), new HarmonyMethod(typeof(OrbitShots), nameof(Blasted)));
        harmony.Patch(AccessTools.Method(typeof(UI), nameof(UI.UIToMapPosition), new[] { typeof(Vector2) }), new HarmonyMethod(typeof(OrbitShots), nameof(Supply)));
        // Combat Extended opens a dialog that pauses the game.
        foreach (var w in Find.WindowStack.Windows.Where(w => w.layer == WindowLayer.Dialog).ToList()) Find.WindowStack.TryRemove(w, false);
        if (Find.TickManager.Paused) Find.TickManager.TogglePaused();
    }

    protected Pawn Fighter(IntVec3 x, bool enemy = false, string gun = null)
    {
        var p = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, enemy ? Faction.OfAncientsHostile : Faction.OfPlayer,
            forceGenerateNewPawn: true, canGeneratePawnRelations: false, mustBeCapableOfViolence: true));
        p.skills.GetSkill(SkillDefOf.Shooting).Level = 20;
        p.equipment.DestroyAllEquipment();
        p.apparel.DestroyAll();
        if (Orbit) foreach (var d in new[] { "Apparel_Vacsuit", "Apparel_VacsuitHelmet" }) p.apparel.Wear((Apparel)ThingMaker.MakeThing(c.Def<ThingDef>(d)), false);
        GenSpawn.Spawn(p, x, map);
        if (gun != null) Arm(p, gun);
        if (!enemy) p.drafter.Drafted = true;
        return p;
    }

    protected void Arm(Pawn p, string gun)
    {
        p.equipment.DestroyAllEquipment();
        var def = c.Def<ThingDef>(gun);
        var w = (ThingWithComps)ThingMaker.MakeThing(def, def.MadeFromStuff ? ThingDefOf.Steel : null);
        p.equipment.AddEquipment(w);
        Reload(w);
    }

    protected static void Reload(ThingWithComps w)
    {
        var ammo = w?.AllComps.FirstOrDefault(x => x.GetType().FullName == "CombatExtended.CompAmmoUser");
        if (ammo != null) AccessTools.Method(ammo.GetType(), "ResetAmmoCount").Invoke(ammo, new object[] { null });
    }

    protected void Attack(Pawn p, Thing target)
    {
        if (p.CurJobDef == JobDefOf.AttackStatic) return;
        Reload(p.equipment.Primary);
        var job = JobMaker.MakeJob(JobDefOf.AttackStatic, target);
        job.playerForced = true;
        job.maxNumStaticAttacks = 100;
        p.jobs.StartJob(job, JobCondition.InterruptForced);
    }

    private static bool Can(Pawn p, LocalTargetInfo t) => p.equipment.PrimaryEq.PrimaryVerb.CanHitTarget(t);

    /// <summary>The order is given, a round leaves, is seen on both floors and hurts the target.</summary>
    private IEnumerable<bool> Fires(string name, IntVec3 from, IntVec3 to, bool enemy = false, string gun = "Gun_AssaultRifle", bool rounds = true)
    {
        var p = Fighter(from, enemy, gun);
        var t = Fighter(to, !enemy);
        t.stances.stunner.StunFor(100000, null, false, false); // People run from grenades.
        yield return false;
        bool line = Can(p, t);
        var seen = new HashSet<int>();
        int start = Find.TickManager.TicksGame;
        damage.Clear();
        blast.Clear();
        bool hit = false;
        while (line && !hit && Find.TickManager.TicksGame < start + 1500)
        {
            if (hit = damage.Any(d => d.hit == t && d.by == p)) break;
            if (!t.Spawned || !p.Spawned || p.Downed) break;
            Attack(p, t);
            foreach (var r in map.listerThings.AllThings)
                if (r.Spawned && r.def.projectile != null) seen.Add(bands.LevelOf(r.Position));
            yield return false;
        }
        // A round may cross and hit within one tick, so it isn't always seen on the target's floor.
        bool flew = !rounds || seen.Count > 0;
        c.Check($"{name}: fires, flies through and hits", line && hit && flew, new { line, hit, levels = seen.ToArray(), ticks = Find.TickManager.TicksGame - start,
            shooter = new { p.Spawned, p.Downed, job = p.CurJobDef?.defName }, target = new { t.Spawned, t.Downed, at = t.Position.ToString() }, hurt = damage.Take(5).Select(d => d.by + " > " + d.hit).ToArray(), blast = blast.Distinct().Take(12).Select(x => x.ToString()).ToArray() });
        Remove(p, t);
        foreach (var r in map.listerThings.AllThings.Where(r => r.def.projectile != null || r is Fire || r is Explosion).ToList()) r.Destroy();
    }

    // A stance left on a dead pawn would name a gun that is never saved.
    private static void Remove(params Pawn[] pawns)
    {
        foreach (var p in pawns)
        {
            p.stances?.CancelBusyStanceHard();
            if (!p.Destroyed) p.Destroy();
        }
    }

    private void Reset(IEnumerable<IntVec3> cells, int level)
    {
        foreach (var x in cells.Select(q => Shift(q, level)))
        {
            Roof(x, null);
            foreach (var t in x.GetThingList(map).ToList()) if (t is not Pawn && t.def.destroyable) t.Destroy();
            if (Grid.FoundationAt(x) != null) Grid.RemoveFoundation(x, false);
        }
        foreach (var x in cells.Select(q => Shift(q, level))) Grid.SetTerrain(x, level > 0 ? Open : Ground);
    }

    private void Room(CellRect r, int level)
    {
        foreach (var x in r.EdgeCells) Build(ThingDefOf.Wall, Shift(x, level));
        foreach (var x in r.Cells) Roof(Shift(x, level), RoofDefOf.RoofConstructed);
    }

    // Where the pointer is on the map, for the game's own two mouse methods.
    private static Vector3? supplied;
    private static bool Supply(ref Vector3 __result)
    {
        if (supplied == null) return true;
        __result = supplied.Value;
        return false;
    }

    /// <summary>The cell the pointer lands on from here. Both mouse methods have to agree.</summary>
    private IntVec3 Pointer(string name, Vector3 at)
    {
        supplied = at;
        try
        {
            var raw = ABMouseDescend.RawMouseMapPosition();
            IntVec3 cell = UI.MouseCell(), position = UI.MouseMapPosition().ToIntVec3();
            if (raw != at || cell != position) c.Check("pointer supplied, and both mouse methods agree: " + name, false, new { at = at.ToString(), raw = raw.ToString(), cell = Rel(cell), position = Rel(position) });
            return cell;
        }
        finally { supplied = null; }
    }

    private IntVec3 Look(string name, IntVec3 at)
    {
        ABBandView.SetBand(map, bands.BandOf(at), false);
        AccessTools.Field(typeof(ABMouseDescend), "memoFrame").SetValue(null, -1);
        return Pointer(name, at.ToVector3Shifted());
    }

    /// <summary>What a click on this cell lands on, by the pointer and by a right-click order.</summary>
    private void Click(string name, IntVec3 at, IntVec3 want, Pawn pawn)
    {
        var pointer = Look(name, at);
        FloatMenuMakerMap.GetOptions(new List<Pawn> { pawn }, at.ToVector3Shifted(), out var order);
        c.Check($"click {name}", pointer == want, new { at = at.ToString(), want = want.ToString(), pointer = pointer.ToString() });
        // No stairs in this part, so an order lands beside the same column on the pawn's own floor.
        var column = bands.Translate(at, bands.BandOf(pawn.Position));
        bool stuck = bands.BandOf(at) == bands.BandOf(pawn.Position) || !pawn.CanReach(at, PathEndMode.Touch, Danger.Deadly);
        c.Check($"order {name}", stuck && bands.BandOf(order.ClickedCell) == bands.BandOf(pawn.Position) && (order.ClickedCell - column).LengthHorizontal <= 8f,
            new { at = at.ToString(), got = order.ClickedCell.ToString(), column = column.ToString(), stuck });
    }

    private void Ladders(int lowest, params (IntVec3 up, int level)[] ladders)
    {
        foreach (var (x, level) in ladders)
        {
            if (level < lowest) continue;
            c.Check($"ladder from level {level} links the floors", ((Building_ABStairs2)Build(c.Def<ThingDef>("AB2_LadderUp"), Shift(x, level))).AnyLiveCounterpart);
        }
    }

    // Something in the clicked cell is clicked, whatever shows below it, as on a one-floor map.
    private IEnumerable<bool> Over()
    {
        int lowest = Orbit ? -bands.surfaceBand : 0;
        var plate = CellRect.FromLimits(At(-18, -19), At(-3, -8));
        IntVec3 hole = At(-9, -16), topped = At(-6, -16);
        foreach (int level in new[] { 1, 2 })
            foreach (var x in plate.Cells)
                if (x != hole && x != topped) Grid.SetFoundation(Shift(x, level), Orbit ? TerrainDefOf.Substructure : Bridge);
        if (Orbit) { Grid.SetTerrain(hole, TerrainDefOf.Space); }
        Build(ThingDefOf.Wall, topped);
        foreach (var w in Ticks(5)) yield return w;
        Ladders(lowest, (At(-9, -10), -1), (At(-13, -10), 0), (At(-16, -10), 1));
        foreach (var w in Ticks(5)) yield return w;
        c.Check("the wall below shows as a wall top", Grid.TerrainAt(Shift(topped, 1)) == ABDefOf.AB_WallTop);
        // One on each floor in view: an order from a pawn on another floor keeps the clicked cell.
        var whos = new[] { 0, 1, 2 }.Select(l => Fighter(At(-12, -13, l))).ToArray();
        foreach (var p in whos)
        {
            p.drafter.Drafted = false;
            foreach (var d in DefDatabase<WorkTypeDef>.AllDefs) if (!p.WorkTypeIsDisabled(d)) p.workSettings.SetPriority(d, 3);
        }
        foreach (var stuff in new[] { ThingDefOf.Steel, ThingDefOf.WoodLog })
        {
            var pile = ThingMaker.MakeThing(stuff);
            pile.stackCount = 75;
            GenPlace.TryPlaceThing(pile, At(-12, -12), map, ThingPlaceMode.Near);
        }
        Thing Order(BuildableDef def, IntVec3 x, bool frame)
        {
            if (!frame) return GenConstruct.PlaceBlueprintForBuild(def, x, map, Rot4.North, Faction.OfPlayer, def.MadeFromStuff ? ThingDefOf.Steel : null);
            var f = ThingMaker.MakeThing(def.frameDef, def.MadeFromStuff ? ThingDefOf.Steel : null);
            f.SetFactionDirect(Faction.OfPlayer);
            return GenSpawn.Spawn(f, x, map);
        }
        // The mod moves things that rest on the ground off open tiles upstairs.
        var lamp = c.Def<ThingDef>("WallLamp");
        var puts = new (string name, IntVec3 at, bool work, Func<IntVec3, Thing> make)[]
        {
            ("a bridge blueprint", hole, true, x => Order(Bridge, x, false)), ("a bridge frame", hole, true, x => Order(Bridge, x, true)),
            ("a wall lamp", hole, false, x => Build(lamp, x)), ("a wall lamp blueprint", hole, true, x => Order(lamp, x, false)), ("an item", hole, false, x => GenSpawn.Spawn(ThingDefOf.Steel, x, map)),
            ("a wall blueprint on a wall top", topped, true, x => Order(ThingDefOf.Wall, x, false)), ("an item on a wall top", topped, false, x => GenSpawn.Spawn(ThingDefOf.Steel, x, map))
        };
        foreach (var (name, x, work, make) in puts)
            foreach (int level in new[] { 0, 1, 2 })
            {
                if (level == 0 && (!Orbit || lowest == 0 || x != hole)) continue;
                if (level == 2 && x == topped || level > 0 && name == "an item") continue;
                var at = Shift(x, level);
                if (name.StartsWith("a wall lamp")) Build(ThingDefOf.Wall, at + IntVec3.North);
                if (name == "a wall lamp blueprint") c.Event("lamp placement", new { level, allowed = GenConstruct.CanPlaceBlueprintAt(lamp, at, Rot4.North, map).Accepted });
                var thing = make(at);
                foreach (var w in Ticks(1)) yield return w;
                if (!thing.Spawned || thing.Position != at) { c.Check($"{name}, level {level}: placed", false, thing.ToString()); continue; }
                // From its own floor, and from every floor above.
                for (int from = level; from <= 2; from++)
                {
                    var click = Shift(x, from);
                    string label = $"{name} on level {level}, from level {from}";
                    var pointer = Look(label, click);
                    c.Check("aim: " + label, pointer == at, Rel(pointer));
                    var list = FloatMenuMakerMap.GetOptions(new List<Pawn> { whos[from] }, click.ToVector3Shifted(), out var order);
                    c.Check("order: " + label, order.ClickedCell == at && order.ClickedThings.Contains(thing), Rel(order.ClickedCell));
                    if (work) c.Check("construct: " + label, list.Any(o => o.Label.IndexOf("construct", StringComparison.OrdinalIgnoreCase) >= 0 || o.Label.Contains(thing.LabelShort)), list.Select(o => o.Label).ToArray());
                }
                // Selecting reaches the things below as well.
                if (level > 0 && x == hole && (lowest < 0 || !Orbit))
                {
                    var under = GenSpawn.Spawn(ThingDefOf.WoodLog, Shift(hole, lowest), map);
                    c.Check($"select-through still reaches the bottom under {name} on level {level}", ABBelowClickThrough.TryTranslate(map, at.ToVector3Shifted(), out var seen) && seen.ToIntVec3() == under.Position, Rel(seen.ToIntVec3()));
                    under.Destroy();
                }
                if (!thing.Destroyed) thing.Destroy();
                if (name.StartsWith("a wall lamp")) (at + IntVec3.North).GetEdifice(map).Destroy();
            }
        foreach (var w in Planned(hole, lowest, Order, whos)) yield return w;
        Remove(whos);
    }

    // Planned work over an open tile with an enemy below it: fighting reaches the enemy, building the plan.
    private IEnumerable<bool> Planned(IntVec3 hole, int lowest, Func<BuildableDef, IntVec3, bool, Thing> order, Pawn[] builders)
    {
        var preview = AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABCombatAbilities"), "TryPreviewCell");
        var gunners = new[] { 0, 1, 2 }.Select(l => Fighter(At(-10, -16, l), false, "Gun_AssaultRifle")).ToArray();
        var throwers = new[] { 0, 1, 2 }.Select(l => Fighter(At(-8, -16, l), false, "Weapon_GrenadeFrag")).ToArray();
        foreach (var p in gunners.Concat(throwers)) p.drafter.FireAtWill = false;
        IntVec3 bottom = Shift(hole, lowest);
        foreach (string kind in new[] { "blueprint", "frame", "planned landing" })
            for (int level = lowest + 1; level <= 2; level++)
            {
                var at = Shift(hole, level);
                bool landing = kind == "planned landing";
                if (landing && level > lowest + 1) continue;
                // A ladder planned at the bottom plans its landing on the floor above.
                var thing = landing ? order(c.Def<ThingDef>("AB2_LadderUp"), bottom, false) : order(Bridge, at, kind == "frame");
                foreach (var w in Ticks(1)) yield return w;
                for (int from = level; from <= 2; from++)
                {
                    var click = Shift(hole, from);
                    string name = $"{kind} on level {level}, from level {from}";
                    var holds = landing ? at.GetThingList(map).FirstOrDefault(t => t is PlannedLanding) : at.GetThingList(map).FirstOrDefault(t => t == thing);
                    c.Check("in the open cell: " + name, holds != null, at.GetThingList(map).Select(t => t.ToString()).ToArray());
                    IntVec3 Preview()
                    {
                        var args = new object[] { map, bands, click, null };
                        preview.Invoke(null, args);
                        return (IntVec3)args[3];
                    }
                    LocalTargetInfo Aim(Pawn p, string what)
                    {
                        var verb = p.equipment.PrimaryEq.PrimaryVerb;
                        // One frame, one position: the answer has to change as targeting starts and stops.
                        c.Check($"{what}, not targeting: {name}", Look(name, click) == at && Preview() == at, Rel(Preview()));
                        Find.Targeter.BeginTargeting(verb);
                        try
                        {
                            c.Check($"{what}, targeting, pointer and preview: {name}", Find.Targeter.IsTargeting && Pointer(name, click.ToVector3Shifted()) == bottom && Preview() == bottom, Rel(Preview()));
                            supplied = click.ToVector3Shifted();
                            return GenUI.TargetsAtMouse(verb.targetParams, false, verb).FirstOrDefault();
                        }
                        finally
                        {
                            supplied = null;
                            Find.Targeter.StopTargeting();
                            c.Check($"{what}, targeting stopped: {name}", Pointer(name, click.ToVector3Shifted()) == at, null);
                        }
                    }
                    if (!landing)
                    {
                        var spot = Aim(throwers[from], "grenade");
                        c.Check("grenade goes to the cell below: " + name, spot.IsValid && !spot.HasThing && spot.Cell == bottom, spot.ToString() + " " + Rel(spot.Cell));
                    }
                    var enemy = Fighter(bottom, true);
                    enemy.stances.stunner.StunFor(100000, null, false, false);
                    var first = Aim(gunners[from], "rifle");
                    c.Check("rifle targets the enemy first: " + name, first.Thing == enemy, first.ToString());
                    var list = FloatMenuMakerMap.GetOptions(new List<Pawn> { gunners[from] }, click.ToVector3Shifted(), out var context);
                    c.Check("drafted, attack offered: " + name, context.ClickedPawns.Contains(enemy) && list.Any(o => !o.Disabled && o.Label.Contains(enemy.LabelShort)), list.Select(o => o.Label).ToArray());
                    list = FloatMenuMakerMap.GetOptions(new List<Pawn> { gunners[from], throwers[from] }, click.ToVector3Shifted(), out context);
                    c.Check("drafted group reaches the enemy: " + name, context.ClickedPawns.Contains(enemy), list.Select(o => o.Label).ToArray());
                    list = FloatMenuMakerMap.GetOptions(new List<Pawn> { builders[from] }, click.ToVector3Shifted(), out context);
                    c.Check("undrafted, the plan is clicked: " + name, context.ClickedCell == at && context.ClickedThings.Contains(holds), Rel(context.ClickedCell));
                    if (!landing) c.Check("undrafted, construction offered: " + name, list.Any(o => o.Label.IndexOf("construct", StringComparison.OrdinalIgnoreCase) >= 0 || o.Label.Contains(thing.LabelShort)), list.Select(o => o.Label).ToArray());
                    Remove(enemy);
                }
                if (!thing.Destroyed) thing.Destroy(DestroyMode.Cancel);
                foreach (var w in Ticks(1)) yield return w;
            }
        Remove(gunners);
        Remove(throwers);
    }

    /// <summary>A pawn beside a hole is clicked within vanilla's 0.8 of it, and no further.</summary>
    private void Radius(IntVec3 hole, int level, Pawn p, Pawn who)
    {
        var at = Shift(hole, level);
        var drawn = p.DrawPos;
        float up = at.z - p.Position.z;
        ABBandView.SetBand(map, bands.BandOf(at), false);
        AccessTools.Field(typeof(ABMouseDescend), "memoFrame").SetValue(null, -1);
        // Both in one frame, inside one cell.
        foreach (float d in new[] { 0.78f, 0.82f, 0.78f })
        {
            var point = new Vector3(drawn.x - d, 0f, drawn.z + up);
            string name = $"{d} from a pawn beside the hole, from level {level}";
            c.Check("the point is over the hole: " + name, point.ToIntVec3() == at, point.ToString());
            var pointer = Pointer(name, point);
            c.Check("aim: " + name, bands.BandOf(pointer) == bands.BandOf(d < 0.8f ? p.Position : at), Rel(pointer));
            FloatMenuMakerMap.GetOptions(new List<Pawn> { who }, point, out var order);
            c.Check("order: " + name, bands.BandOf(order.ClickedCell) == bands.BandOf(pointer) && order.ClickedThings.Contains(p) == d < 0.8f, Rel(order.ClickedCell));
        }
    }

    // Space down to the lowest floor. An empty column has nothing to click, so the viewed floor answers, as on a one-floor map.
    private IEnumerable<bool> Bottomless()
    {
        int lowest = -bands.surfaceBand;
        foreach (var (n, at) in new[] { ("up", At(-13, -10)), ("down", At(-9, -10)) })
        {
            if (n == "down" && lowest == 0) continue;
            var stairs = (Building_ABStairs2)Build(c.Def<ThingDef>(n == "up" ? "AB2_LadderUp" : "AB2_LadderDown"), at);
            foreach (var w in Ticks(5)) yield return w;
            c.Check("ladder " + n + " links the floors", stairs.AnyLiveCounterpart);
        }
        // Floor upstairs around the ladder and both holes.
        IntVec3 one = At(-15, -16), corner = At(-9, -18);
        var wide = new CellRect(corner.x, corner.z, 5, 5);
        var plate = CellRect.FromLimits(At(-18, -19), At(-3, -8));
        foreach (var x in plate.Cells)
            if (x != one && !wide.Contains(x)) Grid.SetFoundation(Shift(x, 1), TerrainDefOf.Substructure);
        foreach (var x in wide.Cells.Append(one)) for (int l = lowest; l <= 0; l++) Grid.SetTerrain(Shift(x, l), TerrainDefOf.Space);
        var low = Fighter(At(-12, -13), false, "Weapon_GrenadeFrag");
        var up = Fighter(At(-12, -13, 1), false, "Weapon_GrenadeFrag");
        foreach (var w in Ticks(5)) yield return w;
        foreach (var (hole, x) in new[] { ("one cell", one), ("the edge of a wide hole", new IntVec3(wide.minX, 0, wide.minZ + 2)) })
            foreach (var (who, p, level) in new[] { ("surface", low, 0), ("one floor up", up, 1) })
            {
                if (level == lowest) continue;
                IntVec3 at = Shift(x, level), bottom = Shift(x, lowest);
                foreach (var put in new (string name, Func<Thing> make)[] { ("empty", null), ("an item", () => GenSpawn.Spawn(ThingDefOf.Steel, bottom, map)),
                    ("a bridge blueprint", () => GenConstruct.PlaceBlueprintForBuild(Bridge, bottom, map, Rot4.North, Faction.OfPlayer, null)),
                    ("a building", () => Build(ThingDefOf.Wall, bottom)) })
                {
                    var thing = put.make?.Invoke();
                    bool there = thing != null && thing.Spawned && thing.Position == bottom;
                    if (put.make != null) c.Check($"{hole}, {put.name}: placed in the bottom cell", there, thing?.ToString());
                    foreach (var w in Ticks(1)) yield return w;
                    string name = $"{hole} from {who}, {put.name}";
                    var pointer = Look(name, at);
                    c.Check("aim: " + name, pointer == (there ? bottom : at), Rel(pointer));
                    var list = FloatMenuMakerMap.GetOptions(new List<Pawn> { p }, at.ToVector3Shifted(), out var order);
                    c.Check("order: " + name, order.ClickedCell == (there ? bottom : at) && (!there || order.ClickedThings.Contains(thing)), Rel(order.ClickedCell));
                    if (put.make == null)
                    {
                        var go = list.FirstOrDefault(o => o.isGoto && !o.Disabled);
                        go?.Chosen(true, null);
                        var to = p.CurJobDef == JobDefOf.Goto ? p.CurJob.targetA.Cell : IntVec3.Invalid;
                        c.Check("go here: " + name, to.IsValid && bands.BandOf(to) == bands.BandOf(at) && to.InHorDistOf(at, 3f), Rel(to));
                        p.jobs.StopAll();
                        // A group: the same click starts the drag.
                        var goTo = Find.Selector.gotoController;
                        goTo.StartInteraction(CellFinder.StandableCellNear(order.ClickedCell, map, 2.9f));
                        goTo.AddPawn(p); goTo.AddPawn(Mate(p));
                        goTo.RecomputeDestinations();
                        var dests = ((List<IntVec3>)AccessTools.Field(typeof(MultiPawnGotoController), "dests").GetValue(goTo)).ToList();
                        goTo.Deactivate();
                        c.Check("group: " + name, dests.Count == 2 && dests.All(d => d.IsValid && bands.BandOf(d) == bands.BandOf(at)), dests.Select(Rel).ToArray());
                        if (!CE)
                        {
                            // A grenade at the hole goes off on the thrower's floor.
                            blast.Clear();
                            var verb = p.equipment.PrimaryEq.PrimaryVerb;
                            c.Check("grenade can be aimed: " + name, verb.CanHitTarget(pointer), Rel(pointer));
                            var job = JobMaker.MakeJob(JobDefOf.AttackStatic, pointer);
                            job.playerForced = true; job.maxNumStaticAttacks = 1; job.verbToUse = verb;
                            p.jobs.StartJob(job, JobCondition.InterruptForced);
                            for (int i = 0; i < 900 && blast.Count == 0; i++) yield return false;
                            c.Check("grenade goes off on that floor: " + name, blast.Count > 0 && blast.All(b => bands.BandOf(b) == bands.BandOf(at)), blast.Select(bands.LevelOf).Distinct().ToArray());
                            foreach (var w in Ticks(60)) yield return w;
                            p.jobs.StopAll();
                            foreach (var h in p.health.hediffSet.hediffs.ToList()) p.health.RemoveHediff(h);
                        }
                    }
                    if (thing != null && !thing.Destroyed) thing.Destroy();
                }
            }
        if (lowest < 0)
        {
            var beside = Fighter(Shift(one + IntVec3.East, lowest));
            foreach (var w in Ticks(2)) yield return w;
            Radius(one, 0, beside, low);
            Radius(one, 1, beside, up);
            Remove(beside);
        }
        Remove(low, up);
        Remove(mates.Values.ToArray());
        mates.Clear();
    }

    private readonly Dictionary<Pawn, Pawn> mates = new();
    private Pawn Mate(Pawn p) => mates.TryGetValue(p, out var m) ? m : mates[p] = Fighter(p.Position + IntVec3.East * 2);
    private string Rel(IntVec3 x) => x.IsValid ? $"{x.x - mid.x},{bands.Translate(x, bands.surfaceBand).z - mid.z} level {bands.LevelOf(x)}" : "none";

    private bool Sees(IntVec3 at, out IntVec3 below) => ABBands.TryResolveVisibleFrom(map, bands, at, true, out below, out _);

    protected override IEnumerable<bool> Script()
    {
        Current.Game.CurrentMap = map;
        Room(new CellRect(At(-20, 2).x, At(-20, 2).z, 7, 7), 0);
        Room(new CellRect(At(-20, 4).x, At(-20, 4).z, 5, 5), 1);
        IntVec3 edge = At(-17, 2, 1), foot = At(-17, -6), high = At(-18, 4, 2), far = At(-18, -8);
        foreach (bool enemy in new[] { false, true }.Where(_ => Part("shots")))
        {
            string who = enemy ? "enemy" : "player";
            foreach (var w in Fires(who + ", down one floor", edge, foot, enemy)) yield return w;
            foreach (var w in Fires(who + ", up one floor", foot, edge, enemy)) yield return w;
            foreach (var w in Fires(who + ", down two floors", high, far, enemy)) yield return w;
            foreach (var w in Fires(who + ", up two floors", far, high, enemy)) yield return w;
        }
        if (Part("weapons")) foreach (var w in Weapons(edge, foot)) yield return w;
        if (Part("stops")) foreach (var w in Stops(edge, foot, high, far)) yield return w;
        if (Part("view")) foreach (var w in Views()) yield return w;
        if (Part("edges")) foreach (var w in Edges()) yield return w;
        if (Part("over")) foreach (var w in Over()) yield return w;
        if (Orbit && Part("bottomless"))
        {
            // The parts before it leave decks and walls where this one needs open tiles.
            ClearPlots();
            foreach (var w in Bottomless()) yield return w;
        }
        harmony.UnpatchAll(harmony.Id);
    }

    /// <summary>part=shots|weapons|stops|view|edges|over|bottomless runs one part, so a run can be split. All of them by default.</summary>
    private bool Part(string name) => c.Parameter("part", "all") is var part && (part == "all" || part == name);

    private IEnumerable<bool> Weapons(IntVec3 edge, IntVec3 foot)
    {
        foreach (var w in Fires("grenade, down", edge, foot, false, "Weapon_GrenadeFrag", !CE)) yield return w;
        if (DefDatabase<ThingDef>.GetNamedSilentFail("Gun_BeamGraser") != null && !CE)
        {
            foreach (var w in Fires("beam, down", edge, foot, false, "Gun_BeamGraser", false)) yield return w;
            foreach (var w in Fires("beam, up", foot, edge, false, "Gun_BeamGraser", false)) yield return w;
        }

        // A turret on the rooftop, an explosion at the edge and a shell over it.
        var target = Fighter(foot, true);
        var gun = (Building_TurretGun)Build(ThingDefOf.Turret_MiniTurret, edge + IntVec3.East);
        yield return false;
        c.Check("a turret on the edge can hit the floor below", gun.AttackVerb.CanHitTarget(target));
        gun.Destroy();
        Remove(target);
        blast.Clear();
        GenExplosion.DoExplosion(edge, map, 3.9f, DamageDefOf.Bomb, null, 1);
        foreach (var w in Ticks(60)) yield return w;
        Parity("explosion at the edge", edge);
        c.Check("an explosion at the edge has cells", blast.Count > 0);
        if (!CE)
            foreach (var (name, to) in new[] { ("shell onto open ground", foot), ("shell onto a rooftop", edge) })
            {
                blast.Clear();
                var shell = (Projectile)GenSpawn.Spawn(c.Def<ThingDef>("Bullet_Shell_HighExplosive"), At(-17, 12), map);
                shell.Launch(Keeper, At(-17, 12).ToVector3Shifted(), to, to, ProjectileHitFlags.IntendedTarget);
                foreach (var w in Ticks(400)) yield return w;
                Parity(name, to);
                c.Check(name + " goes off there", blast.Contains(to), new { blast.Count });
            }
        foreach (var f in map.listerThings.ThingsOfDef(ThingDefOf.Fire).ToList()) f.Destroy();

    }

    private IEnumerable<bool> Stops(IntVec3 edge, IntVec3 foot, IntVec3 high, IntVec3 far)
    {
        // What stops a shot. The strip lies under the whole line.
        var strip = new CellRect(At(-20, -5).x, At(-20, -5).z, 7, 7).Cells.Where(x => x.z < At(0, 2).z).ToList();
        var shooter = Fighter(edge, false, "Gun_AssaultRifle");
        var target = Fighter(foot, true, "Gun_AssaultRifle");
        var top = Fighter(high, false, "Gun_AssaultRifle");
        var bottom = Fighter(far, true, "Gun_AssaultRifle");
        yield return false;
        // The solver keeps an answer for the rest of the tick.
        bool[] Lines() => new[] { Can(shooter, target), Can(target, shooter), Can(top, bottom), Can(bottom, top) };
        c.Check("nothing in the way: every line is open", Lines().All(x => x), Lines());
        var blocks = new (string name, int level, Action<IntVec3> put, bool stops)[]
        {
            ("rooftops", 0, x => Roof(x, RoofDefOf.RoofConstructed), true),
            ("rock roofs", 0, x => Roof(x, RoofDefOf.RoofRockThin), true),
            ("unroofed walls", 0, x => Build(ThingDefOf.Wall, x), true),
            ("columns", 0, x => Build(ThingDefOf.Column, x), true),
            ("rock", 0, x => Build(ThingDefOf.Granite, x), true),
            ("bridges", 1, x => Grid.SetFoundation(x, Bridge), true),
            ("decks", 1, x => Grid.SetFoundation(x, TerrainDefOf.Substructure), true),
            ("temporary bridges", 1, x => Grid.SetFoundation(x, ABDefOf.AB_TemporaryBridge ?? Bridge), true),
            ("fences", 0, x => Build(c.Def<ThingDef>("Fence"), x), false),
        };
        foreach (var (name, level, put, stops) in blocks)
        {
            if (name == "decks" && TerrainDefOf.Substructure == null) continue;
            foreach (var x in strip) put(Shift(x, level));
            foreach (var w in Ticks(2)) yield return w;
            var lines = Lines();
            c.Check($"{name} {(stops ? "stop" : "don't stop")} shots", stops ? !lines.Any(x => x) : lines.All(x => x), new { lines, tile = Grid.TerrainAt(Shift(strip[0], 1)).defName });
            Reset(strip, level == 1 ? 1 : 0);
            if (level == 0) Reset(strip, 1);
            foreach (var w in Ticks(2)) yield return w;
            c.Check($"{name} gone: the lines are open again", Lines().All(x => x), Lines());
        }
        Remove(shooter, target, top, bottom);
    }

    private IEnumerable<bool> Views()
    {
        // Clicks and the view, from the floor above.
        IntVec3 wall = At(2, 0), open = At(5, 0), stacked = At(8, 0), roofed = At(11, 0);
        var near = Fighter(At(5, -4));
        Build(ThingDefOf.Wall, wall);
        Build(ThingDefOf.Wall, stacked);
        Build(ThingDefOf.Wall, Shift(stacked, 1));
        Roof(roofed, RoofDefOf.RoofConstructed);
        yield return false;
        Click("through an open tile", Shift(open, 1), open, near);
        Click("through two open tiles", Shift(open, 2), open, near);
        Click("on a wall top reaches the wall", Shift(wall, 1), wall, near);
        Click("on a wall standing on a wall top stays there", Shift(stacked, 1), Shift(stacked, 1), near);
        Click("from two floors up stops at that wall", Shift(stacked, 2), Shift(stacked, 1), near);
        Click("on a rooftop stays there", Shift(roofed, 1), Shift(roofed, 1), near);

        // The view follows what is built and taken away.
        void View(string name, IntVec3 at, bool open, IntVec3 want) => c.Check("view: " + name, Sees(at, out var b) == open && (!open || b == want), new { at = at.ToString(), got = b.ToString() });
        var two = Shift(open, 2);
        View("open", two, true, open);
        Roof(open, RoofDefOf.RoofConstructed); View("a roof appears", two, true, Shift(open, 1));
        Roof(open, null); View("the roof goes", two, true, open);
        var built = Build(ThingDefOf.Wall, open); View("a wall appears", two, true, open);
        var upper = Build(ThingDefOf.Wall, Shift(open, 1)); View("a wall on its top appears", two, true, Shift(open, 1));
        upper.Destroy(); View("the upper wall goes", two, true, open);
        built.Destroy(); View("the wall goes", two, true, open);
        Grid.SetFoundation(Shift(open, 1), Bridge); View("a bridge appears", two, true, Shift(open, 1));
        Grid.RemoveFoundation(Shift(open, 1), false); View("the bridge goes", two, true, open);
        View("the bottom floor sees nothing below", At(5, 0, -1), false, default);

        if (Orbit) foreach (var w in Basement(near)) yield return w;
        Remove(near);
    }

    private void Parity(string name, IntVec3 at) => c.Event("parity", new { name, count = blast.Distinct().Count(),
        cells = string.Join(" ", blast.Distinct().Select(x => (x: x.x - at.x, z: bands.Translate(x, 0).z - bands.Translate(at, 0).z, l: bands.LevelOf(x))).OrderBy(x => x).Select(x => $"{x.x},{x.z},{x.l}")) });

    // The surface over a basement: only orbit has an open surface tile.
    private IEnumerable<bool> Basement(Pawn near)
    {
        var hole = new CellRect(At(8, -14).x, At(8, -14).z, 9, 9);
        foreach (var x in hole.Cells) Grid.SetTerrain(x, TerrainDefOf.Space);
        Room(new CellRect(At(10, -5).x, At(10, -5).z, 5, 4), 0);
        IntVec3 rim = At(12, -15), low = At(12, -7, -1), roofEdge = At(12, -5, 1), deep = At(12, -15, -1);
        foreach (var w in Fires("surface, down into the basement", rim, low)) yield return w;
        foreach (var w in Fires("basement, up to the surface", low, rim)) yield return w;
        foreach (var w in Fires("enemy, down into the basement", rim, low, true)) yield return w;
        Roof(At(12, -5, 1), null);
        var a = Fighter(rim, false, "Gun_AssaultRifle");
        var b = Fighter(low, true, "Gun_AssaultRifle");
        foreach (var w in Ticks(2)) yield return w;
        bool Open() => Can(a, b) && Can(b, a);
        c.Check("basement: the line is open", Open());
        var strip = hole.Cells.Where(x => x != low && Shift(x, -1) != low && x.z < At(0, -7).z).ToList();
        foreach (var x in strip) Roof(Shift(x, -1), RoofDefOf.RoofConstructed);
        foreach (var w in Ticks(2)) yield return w;
        c.Check("basement roofs stop shots", !Can(a, b) && !Can(b, a));
        Click("on a surface rooftop stays there", At(12, -12), At(12, -12), near);
        foreach (var x in strip) Roof(Shift(x, -1), null);
        foreach (var w in Ticks(2)) yield return w;
        c.Check("basement roofs gone: open again", Open());
        foreach (var x in strip) Build(ThingDefOf.Column, Shift(x, -1));
        foreach (var w in Ticks(2)) yield return w;
        c.Check("basement wall tops stop shots", !Can(a, b) && !Can(b, a), See(strip[0]));
        View2("a surface wall top shows the column", strip[0], Shift(strip[0], -1));
        foreach (var x in strip) Shift(x, -1).GetEdifice(map).Destroy();
        foreach (var w in Ticks(2)) yield return w;
        Remove(a, b);
        Click("through surface Space", At(12, -10), At(12, -10, -1), near);
        Click("through three floors", At(12, -10, 2), At(12, -10, -1), near);
    }

    private void View2(string name, IntVec3 at, IntVec3 want) => c.Check("view: " + name, Sees(at, out var b) && b == want, new { at = at.ToString(), got = b.ToString() });

    private int Verts(Type layer, IntVec3 x, Func<LayerSubMesh, bool> of = null)
    {
        var r = new Rect(x.x - 0.01f, x.z - 0.01f, 1.02f, 1.02f);
        return map.mapDrawer.SectionAt(x).GetLayer(layer).subMeshes.Where(m => of == null || m.material != null && of(m)).Sum(m => m.verts.Count(v => r.Contains(new Vector2(v.x, v.z))));
    }

    private IEnumerable<bool> Edges()
    {
        var rock = Orbit ? ThingDefOf.Vacstone : ThingDefOf.Granite;
        // Rock with a ledge upstairs, and a deck beside it.
        var hill = new CellRect(At(-4, 8).x, At(-4, 8).z, 6, 6);
        foreach (var x in hill.Cells) { Build(rock, x); Roof(x, RoofDefOf.RoofRockThin); Grid.SetTerrain(Shift(x, 1), rock.building.naturalTerrain); }
        IntVec3 ledge = Shift(new IntVec3(hill.minX + 2, 0, hill.minZ), 1), inner = ledge + new IntVec3(0, 0, 2);
        c.Check("an upper ledge beside the opening gets the rock lip", (bool)AccessTools.Method(typeof(SectionLayer_ABMountainCap), "IsAtlasRimCell").Invoke(null, new object[] { map, bands, ledge }));
        c.Check("rock away from the drop gets none", !(bool)AccessTools.Method(typeof(SectionLayer_ABMountainCap), "IsAtlasRimCell").Invoke(null, new object[] { map, bands, inner }));

        // A surface deck beside Space and beside a wall top; a rooftop on the surface.
        bool deckless = TerrainDefOf.Substructure == null;
        IntVec3 deck = At(18, 8), floored = deck + new IntVec3(-3, 0, 2), beside = deck + new IntVec3(3, 0, 0), landing = deck + new IntVec3(0, 0, 3), alone = At(19, -2);
        if (Orbit)
        {
            foreach (var x in CellRect.CenteredOn(deck, 3).Cells) Grid.SetTerrain(x, TerrainDefOf.Space);
            foreach (var x in CellRect.CenteredOn(deck, 1).Cells) Grid.SetFoundation(x, TerrainDefOf.Substructure);
            Build(ThingDefOf.Wall, Shift(deck + new IntVec3(2, 0, 0), -1));
            Roof(Shift(deck + new IntVec3(0, 0, -3), -1), RoofDefOf.RoofConstructed);
            // Floors laid on a rooftop and on a landing, beside Space; and on a rooftop beside a wall top.
            foreach (var x in CellRect.CenteredOn(alone, 3).Cells) Grid.SetTerrain(x, TerrainDefOf.Space);
            foreach (var x in new[] { floored, beside, alone }) Roof(Shift(x, -1), RoofDefOf.RoofConstructed);
            Grid.SetTerrain(landing, ABDefOf.AB_OrbitalLanding);
            foreach (var x in new[] { floored, beside, alone, landing, deck }) Grid.SetTerrain(x, TerrainDefOf.MetalTile);
        }

        // Walls upstairs: vanilla doesn't join one on a ship's deck to one off it (#354).
        IntVec3 joint = At(-10, -14, 1);
        if (!deckless)
        {
            foreach (int i in new[] { 0, 1, 2, 3 }) Roof(Shift(joint + new IntVec3(i, 0, 0), -1), RoofDefOf.RoofConstructed);
            foreach (int i in new[] { 0, 1 }) Grid.SetFoundation(joint + new IntVec3(i, 0, 0), TerrainDefOf.Substructure);
            var walls = new[] { 0, 1, 2 }.Select(i => Build(ThingDefOf.Wall, joint + new IntVec3(i, 0, 0))).ToArray();
            Build(ThingDefOf.Wall, Shift(joint + new IntVec3(3, 0, 0), -1));
            bool Joins(int from, int to) => ((Graphic_Linked)walls[from].Graphic).ShouldLinkWith(joint + new IntVec3(to, 0, 0), walls[from]);
            c.Check("walls on one deck join", Joins(0, 1) && Joins(1, 0));
            c.Check("a deck wall and a wall off the deck don't join, either way", !Joins(1, 2) && !Joins(2, 1));
            c.Check("a wall doesn't join a rooftop's edge", !Joins(2, 3));
        }
        foreach (var x in map.AllCells) map.fogGrid.Unfog(x);
        map.mapDrawer.RegenerateEverythingNow();
        yield return false;
        bool Line(LayerSubMesh m) => m.material.name == "ABRoofEdgeLine";
        c.Check("vanilla's space border is not drawn on upper floors", Verts(typeof(SectionLayer_TerrainEdges), ledge) == 0 && Verts(typeof(SectionLayer_TerrainEdges), ledge + IntVec3.South) == 0,
            new { verts = Verts(typeof(SectionLayer_TerrainEdges), ledge) });
        if (!Orbit) yield break;
        var platform = CellRect.CenteredOn(deck, 4).Cells.First(x => x.z == deck.z && Grid.TerrainAt(x) == TerrainDefOf.OrbitalPlatform);
        c.Check("the surface keeps vanilla's border", Verts(typeof(SectionLayer_TerrainEdges), platform) > 0);
        c.Check("a surface deck beside Space and a wall top gets no line of ours",
            Grid.TerrainAt(deck + new IntVec3(2, 0, 0)) == ABDefOf.AB_WallTop && CellRect.CenteredOn(deck, 1).EdgeCells.All(x => Verts(typeof(SectionLayer_ABRoofEdge), x + new IntVec3(0, 0, 0), Line) == 0));
        c.Check("a rooftop on the surface beside Space gets the edge line", Verts(typeof(SectionLayer_ABRoofEdge), deck + new IntVec3(0, 0, -3), Line) > 0, See(deck + new IntVec3(0, 0, -3)));
        // Nothing but Space around it, so no neighbour's border touches it.
        c.Check("vanilla draws no border on a floored rooftop", Verts(typeof(SectionLayer_TerrainEdges), alone) == 0 && Verts(typeof(SectionLayer_ABRoofEdge), alone, Line) == 16, new { vanilla = Verts(typeof(SectionLayer_TerrainEdges), alone), ours = Verts(typeof(SectionLayer_ABRoofEdge), alone, Line) });
        // Four corners for each side with a line.
        int Sides(IntVec3 x) => GenAdj.CardinalDirections.Count(d => ABBands.SeesThrough(Grid.TerrainAt(x + d)));
        foreach (var (name, x) in new[] { ("a floored rooftop beside Space", floored), ("a floored rooftop beside a wall top", beside), ("a floored landing beside Space", landing) })
            c.Check(name + " gets the edge line on every open side", Grid.UnderTerrainAt(x) != null && Sides(x) > 0 && Verts(typeof(SectionLayer_ABRoofEdge), x, Line) == 4 * Sides(x), new { sides = Sides(x), verts = Verts(typeof(SectionLayer_ABRoofEdge), x, Line), tile = See(x) });
    }

    public override void AfterReload(Context ctx) { }
}

public sealed class OrbitShotsOrbit : OrbitShots
{
    public override string Id => "aasb.orbit-shots.orbit";
}

public class OrbitShotsGround : OrbitShots
{
    public override string Id => "aasb.orbit-shots.ground";
    protected override string Kind => "ground";
}

public sealed class OrbitShotsNoOdyssey : OrbitShotsGround
{
    public override string Id => "aasb.orbit-shots.no-odyssey";
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2" };
}

// Twelve against twelve across a rooftop's edge, and every section redrawn.
public sealed class OrbitShotsTiming : OrbitShots
{
    public override string Id => "aasb.orbit-shots.timing";
    protected override string Kind => c?.Parameter("kind", "basic") ?? "basic";
    private static readonly Stopwatch tick = new();
    private static void On() => tick.Start();
    private static void Off() => tick.Stop();

    protected override IEnumerable<bool> Script()
    {
        Current.Game.CurrentMap = map;
        foreach (var x in new CellRect(At(-20, 0).x, At(-20, 0).z, 30, 8).Cells) Roof(x, RoofDefOf.RoofConstructed);
        for (int i = 0; i < 30; i += 3) Build(ThingDefOf.Wall, At(-20 + i, 4));
        var ups = Enumerable.Range(0, 12).Select(i => Fighter(At(-18 + 2 * i, 0, 1), false, "Gun_AssaultRifle")).ToList();
        var lows = Enumerable.Range(0, 12).Select(i => Fighter(At(-18 + 2 * i, -9), true, "Gun_AssaultRifle")).ToList();
        foreach (var x in map.AllCells) map.fogGrid.Unfog(x);
        yield return false;
        var draws = new List<double>();
        for (int i = 0; i < 9; i++)
        {
            var w = Stopwatch.StartNew();
            map.mapDrawer.RegenerateEverythingNow();
            draws.Add(w.Elapsed.TotalMilliseconds);
            yield return false;
        }
        draws.Sort();
        // Line checks both ways, as the AI and the targeter make them.
        var checks = new List<double>();
        int open = 0, asked = 0;
        for (int pass = 0; pass < 15; pass++)
        {
            open = asked = 0;
            var w = Stopwatch.StartNew();
            foreach (var a in ups) foreach (var b in lows)
            {
                if (a.equipment.PrimaryEq.PrimaryVerb.CanHitTarget(b)) open++;
                if (b.equipment.PrimaryEq.PrimaryVerb.CanHitTarget(a)) open++;
                asked += 2;
            }
            checks.Add(w.Elapsed.TotalMilliseconds);
            yield return false;
        }
        checks.Sort();
        var seen = new List<double>();
        for (int pass = 0; pass < 15; pass++)
        {
            bands.DirtySeeBelowCache();
            var w = Stopwatch.StartNew();
            for (int again = 0; again < 5; again++) foreach (var x in bands.RectOfBand(3)) ABBands.TryResolveVisibleFrom(map, bands, x, true, out _, out _);
            seen.Add(w.Elapsed.TotalMilliseconds);
        }
        seen.Sort();
        var h = new Harmony("aasb.tests.orbit-shots.timing");
        h.Patch(AccessTools.Method(typeof(TickManager), nameof(TickManager.DoSingleTick)), new HarmonyMethod(typeof(OrbitShotsTiming), nameof(On)), new HarmonyMethod(typeof(OrbitShotsTiming), nameof(Off)));
        tick.Reset();
        int start = Find.TickManager.TicksGame, shots = 0;
        while (Find.TickManager.TicksGame < start + 1200)
        {
            for (int i = 0; i < 12; i++)
            {
                foreach (var p in new[] { ups[i], lows[i] })
                {
                    if (!p.Spawned || p.Downed) continue;
                    if (p.IsHashIntervalTick(60)) foreach (var j in p.health.hediffSet.hediffs.ToList()) p.health.RemoveHediff(j);
                    Attack(p, p == ups[i] ? lows[i] : ups[i]);
                }
            }
            shots = Math.Max(shots, map.listerThings.AllThings.Count(t => t.def.projectile != null));
            yield return false;
        }
        h.UnpatchAll(h.Id);
        int ticks = Find.TickManager.TicksGame - start;
        c.Event("timing", new { Kind, redrawMedianMs = draws[draws.Count / 2], lineChecksMedianMs = checks[checks.Count / 2], asked, open, resolveMedianMs = seen[seen.Count / 2],
            fightTicks = ticks, fightMsPerTick = tick.Elapsed.TotalMilliseconds / ticks, mostRoundsInFlight = shots });
        c.Check("timed", true);
    }
}

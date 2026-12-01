using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using HarmonyLib;
using RimWorld;
using Rwtf;
using UnityEngine;
using Verse;

// Shared by the cross-level fire scenarios: fire a weapon through its verb's real
// TryCastShot, follow the round, and (under `rwtf run --rendered`) save a real rendered frame
// per game frame while it flies. Frames go to "<run folder>.frames/" beside the run, each with
// a JSON sidecar giving the screen position of the marked points, so they can be labelled
// afterwards. Uses no mod types, so it also runs against older builds of the mod.
public static class CrossLevelFireShow
{
    public static bool Enabled =>
        Environment.GetEnvironmentVariable("RWTF_RENDERED") == "1"
        && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("RWTF_OUTPUT"));

    public static string Dir =>
        Environment.GetEnvironmentVariable("RWTF_OUTPUT").TrimEnd('/', '\\') + ".frames";

    /// <summary>Generated colonists are sometimes incapable of violence, and the game logs an
    /// error when such a pawn's shooting accuracy is read. Give a shooter peaceable-free
    /// backstories and drop any trait that forbids violence.</summary>
    /// <summary>
    /// A colonist placed for a test: the cell is made standable first (generation is not the
    /// same every run, and a cell can come up as water, rock or a wall), and the pawn has no
    /// relations, so the save does not reference generated relatives that are never saved
    /// ("Could not resolve reference ... DirectPawnRelation" on load).
    /// </summary>
    public static Pawn SpawnClean(Context c, string name, IntVec3 cell)
    {
        Map map = c.Map;
        if (cell.InBounds(map) && !cell.Standable(map))
        {
            foreach (var t in cell.GetThingList(map).ToArray())
            {
                if (t is Pawn) continue;
                if (t.def.destroyable) t.Destroy();
                else t.DeSpawn();
            }
            var terrain = map.terrainGrid.TerrainAt(cell);
            if (terrain == null || terrain.passability == Traversability.Impassable || terrain.IsWater || terrain.defName == "AB_OpenAir")
                map.terrainGrid.SetTerrain(cell, c.Def<TerrainDef>("Gravel"));
        }
        var p = c.SpawnPawn(name, "Colonist", cell, Faction.OfPlayer);
        p.relations?.ClearAllRelations();
        return p;
    }

    /// <summary>Move a (possibly downed) test pawn out of the way. rwtf captures every named
    /// subject at each boundary, so it must stay spawned.</summary>
    public static void Park(Pawn p, IntVec3 cell)
    {
        if (!p.Spawned)
            return;
        Map map = p.Map;
        p.DeSpawn();
        GenSpawn.Spawn(p, cell, map);
    }

    public static void MakeAbleToShoot(Pawn pawn)
    {
        if (!pawn.WorkTagIsDisabled(WorkTags.Violent))
            return;
        var story = pawn.story;
        BackstoryDef Clean(BackstorySlot slot) => DefDatabase<BackstoryDef>.AllDefsListForReading
            .First(b => b.slot == slot && b.workDisables == WorkTags.None && b.requiredWorkTags == WorkTags.None);
        if (story.Childhood != null && story.Childhood.workDisables != WorkTags.None)
            story.Childhood = Clean(BackstorySlot.Childhood);
        if (story.Adulthood != null && story.Adulthood.workDisables != WorkTags.None)
            story.Adulthood = Clean(BackstorySlot.Adulthood);
        foreach (var trait in story.traits.allTraits.ToList())
            if ((trait.def.disabledWorkTags & WorkTags.Violent) != 0)
                story.traits.RemoveTrait(trait);
        pawn.Notify_DisabledWorkTypesChanged();
    }

    /// <summary>Fire the verb's real TryCastShot at <paramref name="target"/>.</summary>
    public static bool CastShot(Verb verb, LocalTargetInfo target)
    {
        AccessTools.Field(typeof(Verb), "currentTarget").SetValue(verb, target);
        var destination = AccessTools.Field(typeof(Verb), "currentDestination");
        if (destination != null)
            destination.SetValue(verb, target);
        return (bool)AccessTools.Method(typeof(Verb), "TryCastShot").Invoke(verb, null);
    }

    /// <summary>Daylight for the photographs only: the fixture's clock starts at midnight.
    /// Rendered runs only; the shots themselves do not read the sun.</summary>
    public static void Daylight(bool on)
    {
        if (!Enabled)
            return;
        var harmony = new Harmony("aasb.test.cross-level-fire-daylight");
        var sun = AccessTools.Method(typeof(GenCelestial), nameof(GenCelestial.CurCelestialSunGlow), new[] { typeof(Map) });
        if (on)
            harmony.Patch(sun, postfix: new HarmonyMethod(typeof(CrossLevelFireShow), nameof(FullSun)));
        else
            harmony.Unpatch(sun, HarmonyPatchType.Postfix, harmony.Id);
    }

    private static void FullSun(ref float __result) => __result = 1f;

    /// <summary>Show one level, the way the player switches levels. The mod draws one level
    /// at a time and holds the camera to it.</summary>
    public static void ViewLevel(Map map, int band)
    {
        var view = AccessTools.TypeByName("AsAboveSoBelow.ABBandView");
        AccessTools.Method(view, "SetBand").Invoke(null, new object[] { map, band, true });
    }

    /// <summary>Startup dialogs (Combat Extended opens one) would cover the photographs.
    /// ⚠ With <paramref name="always"/>, also outside rendered runs: CE's startup dialog
    /// FORCE-PAUSES the game, and while it is open no tick runs at all, so no CE round ever
    /// leaves its muzzle. Returns the dialogs closed.</summary>
    public static string[] CloseDialogs(bool always = false)
    {
        if (!Enabled && !always)
            return new string[0];
        var closed = Find.WindowStack.Windows.Where(w => w.layer == WindowLayer.Dialog).ToList();
        foreach (var window in closed)
            Find.WindowStack.TryRemove(window, doCloseSound: false);
        return closed.Select(w => w.GetType().FullName + (w.forcePause ? " (forcePause)" : "")).ToArray();
    }

    public static HashSet<Thing> Projectiles(Map map) =>
        new HashSet<Thing>(map.listerThings.AllThings.Where(t => t.def.projectile != null && t.Spawned));

    public static void Capture(Context c, string name, params object[] marks)
    {
        if (!Enabled)
            return;
        Directory.CreateDirectory(Dir);
        var capture = AppDomain.CurrentDomain.GetAssemblies()
            .Select(a => a.GetType("UnityEngine.ScreenCapture", false))
            .FirstOrDefault(t => t != null);
        if (capture == null)
        {
            c.Event("show-frame-unavailable", new { name });
            return;
        }
        capture.GetMethod("CaptureScreenshot", new[] { typeof(string), typeof(int) })
            .Invoke(null, new object[] { Path.Combine(Dir, name + ".png"), 1 });

        var camera = Find.Camera;
        var inv = CultureInfo.InvariantCulture;
        var json = new StringBuilder();
        json.Append("{\"file\":\"").Append(name).Append(".png\",\"tick\":").Append(Find.TickManager.TicksGame)
            .Append(",\"screen\":[").Append(Screen.width).Append(',').Append(Screen.height).Append(']')
            .Append(",\"camera\":[")
            .Append(camera.transform.position.x.ToString("R", inv)).Append(',')
            .Append(camera.transform.position.z.ToString("R", inv)).Append(',')
            .Append(camera.orthographicSize.ToString("R", inv)).Append("],\"marks\":[");
        for (int i = 0; i + 1 < marks.Length; i += 2)
        {
            var world = (Vector3)marks[i + 1];
            Vector3 screen = camera.WorldToScreenPoint(world);
            if (i > 0)
                json.Append(',');
            json.Append("{\"label\":\"").Append(((string)marks[i]).Replace("\"", "'")).Append("\",\"world\":[")
                .Append(world.x.ToString("R", inv)).Append(',').Append(world.z.ToString("R", inv))
                .Append("],\"screen\":[").Append(screen.x.ToString("R", inv)).Append(',')
                .Append(screen.y.ToString("R", inv)).Append("]}");
        }
        json.Append("]}");
        File.WriteAllText(Path.Combine(Dir, name + ".json"), json.ToString());
    }
}

/// <summary>
/// One shot, played over native frames: point the camera, let it settle, fire through the
/// verb's real TryCastShot, then follow the round frame by frame until it is gone.
/// </summary>
public sealed class CrossLevelShot
{
    public readonly string Name;
    private readonly int band;
    private readonly Vector3 cameraAt;
    private readonly float cameraSize;
    private readonly Func<bool> fire;
    private readonly Func<object[]> marks;
    private int step;
    private int wait;
    private int frame;

    public bool Fired;
    public Thing Round;
    public Vector3 RoundStart;
    public readonly List<string> Flight = new List<string>();

    private readonly int maxFrames;

    public CrossLevelShot(string name, int band, Vector3 cameraAt, float cameraSize, Func<bool> fire, Func<object[]> marks, int maxFrames = 30)
    {
        this.maxFrames = maxFrames;
        Name = name;
        this.band = band;
        this.cameraAt = cameraAt;
        this.cameraSize = cameraSize;
        this.fire = fire;
        this.marks = marks;
    }

    private object[] Marks()
    {
        var list = new List<object>(marks());
        if (Round != null)
        {
            list.Add("round started here");
            list.Add(RoundStart);
            if (Round.Spawned)
            {
                list.Add("round");
                list.Add(Round.DrawPos);
            }
        }
        return list.ToArray();
    }

    /// <summary>Returns true when the shot is over.</summary>
    public bool Advance(Context c)
    {
        switch (step)
        {
            case 0:
                CrossLevelFireShow.CloseDialogs();
                CrossLevelFireShow.ViewLevel(c.Map, band);
                Find.CameraDriver.SetRootPosAndSize(cameraAt, cameraSize);
                wait = 30;
                step = 1;
                return false;
            case 1:
                if (--wait > 0)
                    return false;
                var before = CrossLevelFireShow.Projectiles(c.Map);
                Fired = fire();
                Round = CrossLevelFireShow.Projectiles(c.Map).FirstOrDefault(t => !before.Contains(t));
                if (Round != null)
                    RoundStart = Round.DrawPos;
                c.Event("show-shot", new { name = Name, fired = Fired, round = Round?.def.defName, start = RoundStart.ToString("F2") });
                CrossLevelFireShow.Capture(c, Name + "-00", Marks());
                frame = 1;
                step = 2;
                return false;
            case 2:
                if (Round != null && Round.Spawned && frame < maxFrames)
                {
                    Flight.Add(Round.DrawPos.ToString("F2"));
                    CrossLevelFireShow.Capture(c, Name + "-" + frame.ToString("00"), Marks());
                    frame++;
                    return false;
                }
                CrossLevelFireShow.Capture(c, Name + "-end", Marks());
                c.Event("show-flight", new { name = Name, frames = frame, positions = Flight.ToArray() });
                wait = 10;
                step = 3;
                return false;
            default:
                return --wait <= 0;
        }
    }
}

/// <summary>A solver answer read back by reflection (the mod's struct is internal to it).</summary>
public struct CrossLevelSol
{
    public bool valid;
    public IntVec3 opening;
    public IntVec3 entry;
    public float distance;

    public override string ToString() => "valid=" + valid + " opening=" + opening + " entry=" + entry + " distance=" + distance;

    public static CrossLevelSol Solve(Map map, IntVec3 root, IntVec3 target, float range)
    {
        var args = new object[] { map, root, target, range, 0f, false, null };
        AccessTools.GetDeclaredMethods(AccessTools.TypeByName("AsAboveSoBelow.ABShaft")).First(m => m.Name == "TrySolve" && m.GetParameters().Length == 7).Invoke(null, args);
        var boxed = args[6];
        var t = boxed.GetType();
        return new CrossLevelSol
        {
            valid = (bool)t.GetField("valid").GetValue(boxed),
            opening = (IntVec3)t.GetField("opening").GetValue(boxed),
            entry = (IntVec3)t.GetField("entry").GetValue(boxed),
            distance = (float)t.GetField("distance").GetValue(boxed)
        };
    }
}

/// <summary>
/// Fire several rounds through real casts in one frame, then wait (native frames) until every
/// one of them has landed.
/// </summary>
public sealed class CrossLevelVolley
{
    public readonly string Name;
    private readonly int count;
    private readonly Func<bool> fire;
    private int step;
    private int wait;
    public readonly List<Thing> Rounds = new List<Thing>();
    public int Fired;

    public CrossLevelVolley(string name, int count, Func<bool> fire)
    {
        Name = name;
        this.count = count;
        this.fire = fire;
    }

    public bool Advance(Context c)
    {
        if (step == 0)
        {
            for (int i = 0; i < count; i++)
            {
                var before = CrossLevelFireShow.Projectiles(c.Map);
                if (fire())
                    Fired++;
                Rounds.AddRange(CrossLevelFireShow.Projectiles(c.Map).Where(t => !before.Contains(t)));
            }
            step = 1;
            wait = 600;
            return false;
        }
        return Rounds.All(r => !r.Spawned) || --wait <= 0;
    }
}

/// <summary>
/// The review round's additions, shared by the vanilla and CE scenarios (same fixture):
///   * a 2x2 autocannon turret on the roof firing east at a target 10 cells away below. Of its
///     four cells, and of the cells next to its draw-position cell (the far corner, where a
///     lean search from the draw position would look), ONLY the cell it is placed on has a
///     crossing, through a one-cell hole at the near edge of its slack window;
///   * sandbags on the lower leg of a roof-edge shot (cover the round flies past or into);
///   * a wall on the lower leg of another (no line of sight, so no shot);
///   * solver-only cases for where the slack window falls (odd distances that put the
///     crossing on a cell boundary, diagonals through a cell corner), each fired both ways.
/// All of it lives on the roof (band 1, z 86..105) and in the room under it (band 0, z 22..41)
/// or the open ground south of it, away from the lines the original cases use.
/// </summary>
public sealed class CrossLevelFireRig
{
    public const int Slot = 64;
    public static readonly IntVec3 TurretCell = new IntVec3(53, 0, 90);
    public static readonly IntVec3 TurretDrawCell = new IntVec3(54, 0, 91);
    public static readonly IntVec3 TurretHole = new IntVec3(57, 0, 90);
    public static readonly IntVec3 TurretTargetCell = new IntVec3(63, 0, 26);
    public static readonly IntVec3 SandbagShooterCell = new IntVec3(55, 0, 86);
    public static readonly IntVec3 SandbagTargetCell = new IntVec3(55, 0, 12);
    public static readonly IntVec3 SandbagCell = new IntVec3(55, 0, 14);
    public static readonly IntVec3 WallShooterCell = new IntVec3(72, 0, 86);
    public static readonly IntVec3 WallTargetCell = new IntVec3(72, 0, 12);
    public static readonly IntVec3 WallCell = new IntVec3(72, 0, 14);

    // Slack cases: (shooter on the roof, target cell in band 0, the one hole, expected).
    private struct SlackCase
    {
        public string name;
        public IntVec3 shooter, target, hole;
        public bool expected;
    }

    private static SlackCase Case(string name, int sx, int sz, int tx, int tz, int hx, int hz, bool expected) =>
        new SlackCase { name = name, shooter = new IntVec3(sx, 0, sz), target = new IntVec3(tx, 0, tz), hole = new IntVec3(hx, 0, hz), expected = expected };

    // One level down, 5 cells along an axis: the line crosses the roof 2.5 cells out, exactly
    // on the boundary between the 2nd and 3rd cells. The window (1.5, 3.5) holds those two
    // cells and nothing else, whichever way the shot runs. Diagonals: 3+3 puts the crossing
    // on a cell corner, 4+4 on a cell centre.
    private static readonly SlackCase[] SlackCases =
    {
        Case("north 5, hole 2 out (boundary, shooter's side)", 56, 95, 56, 36, 56, 97, true),
        Case("north 5, hole 3 out (boundary, target's side)", 57, 95, 57, 36, 57, 98, true),
        Case("north 5, hole 1 out (outside the window)", 58, 95, 58, 36, 58, 96, false),
        Case("north 5, hole 4 out (outside the window)", 59, 95, 59, 36, 59, 99, false),
        Case("south 5, hole 2 out (boundary, shooter's side)", 66, 95, 66, 26, 66, 93, true),
        Case("south 5, hole 3 out (boundary, target's side)", 67, 95, 67, 26, 67, 92, true),
        Case("south 5, hole 1 out (outside the window)", 68, 95, 68, 26, 68, 94, false),
        Case("south 5, hole 4 out (outside the window)", 69, 95, 69, 26, 69, 91, false),
        Case("diagonal +3,+3 (corner), hole before the corner", 56, 88, 59, 27, 57, 89, true),
        Case("diagonal -3,+3 (corner), hole before the corner", 69, 88, 66, 27, 68, 89, true),
        Case("diagonal +4,+4 (centre), hole at the centre", 56, 100, 60, 40, 58, 102, true),
        Case("diagonal -4,+4 (centre), hole at the centre", 66, 100, 62, 40, 64, 102, true),
    };

    public Thing Turret;
    public Pawn TurretTarget, SandbagShooter, SandbagTarget, WallShooter, WallTarget;
    public Thing Sandbag, Wall;
    public CrossLevelSol TurretSol, SandbagSol;
    public CrossLevelShot TurretShot, WallShot;
    public CrossLevelVolley SandbagVolley;
    private int stage;
    private int sandbagHpBefore;
    private int targetInjuriesBefore;

    /// <param name="arm">Give a pawn its rifle (and ammo).</param>
    public void Setup(Context c, Action<Pawn> arm)
    {
        var openAir = c.Def<TerrainDef>("AB_OpenAir");
        foreach (var hole in SlackCases.Select(k => k.hole).Concat(new[] { TurretHole }))
            c.Map.terrainGrid.SetTerrain(hole, openAir);

        Turret = GenSpawn.Spawn(ThingMaker.MakeThing(c.Def<ThingDef>("Turret_Autocannon")), TurretCell, c.Map, Rot4.North);
        Turret.SetFaction(Faction.OfPlayer);
        TurretTarget = CrossLevelFireShow.SpawnClean(c, "turret-target", TurretTargetCell);

        SandbagShooter = CrossLevelFireShow.SpawnClean(c, "sandbag-shooter", SandbagShooterCell);
        SandbagTarget = CrossLevelFireShow.SpawnClean(c, "sandbag-target", SandbagTargetCell);
        var sandbagDef = c.Def<ThingDef>("Sandbags");
        Sandbag = GenSpawn.Spawn(ThingMaker.MakeThing(sandbagDef, sandbagDef.MadeFromStuff ? GenStuff.DefaultStuffFor(sandbagDef) : null), SandbagCell, c.Map);
        Sandbag.SetFaction(Faction.OfPlayer);

        WallShooter = CrossLevelFireShow.SpawnClean(c, "wall-shooter", WallShooterCell);
        WallTarget = CrossLevelFireShow.SpawnClean(c, "wall-target", WallTargetCell);
        Wall = GenSpawn.Spawn(ThingMaker.MakeThing(c.Def<ThingDef>("Wall"), ThingDefOf.Steel), WallCell, c.Map);
        Wall.SetFaction(Faction.OfPlayer);

        foreach (var p in new[] { TurretTarget, SandbagShooter, SandbagTarget, WallShooter, WallTarget })
            p.drafter.Drafted = true;
        foreach (var p in new[] { SandbagShooter, WallShooter })
        {
            CrossLevelFireShow.MakeAbleToShoot(p);
            arm(p);
        }
        c.Map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
        c.Check("rig: the turret is 2x2 and its draw position is the far corner cell",
            Turret.def.size == new IntVec2(2, 2) && Turret.DrawPos.ToIntVec3() == TurretDrawCell
            && Turret.OccupiedRect().Contains(TurretCell) && Turret.OccupiedRect().Contains(TurretDrawCell),
            new { size = Turret.def.size.ToString(), draw = Turret.DrawPos.ToString(), rect = Turret.OccupiedRect().ToString() });
    }

    public Verb TurretVerb => (Verb)AccessTools.Property(Turret.GetType(), "AttackVerb").GetValue(Turret);

    /// <summary>Solver-only checks; run once before any shot.</summary>
    public void SolverChecks(Context c, bool slack)
    {
        Map map = c.Map;
        TurretSol = CrossLevelSol.Solve(map, TurretCell, TurretTargetCell, 100f);
        var fromDraw = CrossLevelSol.Solve(map, TurretDrawCell, TurretTargetCell, 100f);
        c.Check("rig: the turret's placed cell crosses through the one-cell hole",
            TurretSol.valid && TurretSol.opening == TurretHole, TurretSol);
        c.Check("rig: the turret's draw-position cell has no crossing (the hole is not on its line)",
            !fromDraw.valid, fromDraw);
        var others = new[] { new IntVec3(54, 0, 90), new IntVec3(53, 0, 91), new IntVec3(55, 0, 91), new IntVec3(54, 0, 92) }
            .Select(cell => new { cell = cell.ToString(), sol = CrossLevelSol.Solve(map, cell, TurretTargetCell, 100f) }).ToList();
        c.Check("rig: no other turret cell, nor a cell beside the draw-position cell, has a crossing either",
            others.All(o => !o.sol.valid), others.Select(o => o.cell + ": " + o.sol).ToArray());

        SandbagSol = CrossLevelSol.Solve(map, SandbagShooterCell, SandbagTargetCell, 100f);
        c.Check("rig: sandbags on the lower leg do not block the shot (they don't block sight)",
            SandbagSol.valid && SandbagSol.entry.z > SandbagCell.z, SandbagSol);
        var wallSol = CrossLevelSol.Solve(map, WallShooterCell, WallTargetCell, 100f);
        c.Check("rig: a wall on the lower leg refuses the shot (no sight from the crossing to the target)",
            !wallSol.valid, wallSol);

        if (!slack)
            return;
        foreach (var k in SlackCases)
        {
            var down = CrossLevelSol.Solve(map, k.shooter, k.target, 100f);
            var up = CrossLevelSol.Solve(map, k.target, k.shooter, 100f);
            bool ok = down.valid == k.expected && up.valid == k.expected
                && (!k.expected || (down.opening == k.hole && up.opening == k.hole));
            c.Check("slack: " + k.name + (k.expected ? " is accepted" : " is refused") + ", firing down and up",
                ok, new { down = down.ToString(), up = up.ToString(), hole = k.hole.ToString() });
        }
    }

    public void BuildShots(Func<Verb, Thing, bool> cast, string prefix)
    {
        Func<object[]> turretMarks = () => new object[]
        {
            "shooter (upper floor)", Turret.DrawPos,
            "line crosses the floor", TurretSol.opening.ToVector3Shifted(),
            "entry (lower floor)", TurretSol.entry.ToVector3Shifted(),
            "target seen from above", TurretTarget.DrawPos + new Vector3(0f, 0f, Slot),
            "target (lower floor)", TurretTarget.DrawPos
        };
        Func<object[]> wallMarks = () => new object[]
        {
            "shooter (upper floor)", WallShooter.DrawPos,
            "target (lower floor)", WallTarget.DrawPos,
            "target seen from above", WallTarget.DrawPos + new Vector3(0f, 0f, Slot)
        };
        TurretShot = new CrossLevelShot(prefix + "-turret-upper", 1, new Vector3(58f, 0f, 92f), 12f,
            () => cast(TurretVerb, TurretTarget), turretMarks);
        WallShot = new CrossLevelShot(prefix + "-wall-lower", 0, new Vector3(72f, 0f, 15f), 10f,
            () => cast(WallShooter.equipment.PrimaryEq.PrimaryVerb, WallTarget), wallMarks);
        SandbagVolley = new CrossLevelVolley(prefix + "-sandbag", 8,
            () => cast(SandbagShooter.equipment.PrimaryEq.PrimaryVerb, SandbagTarget));
    }

    /// <summary>Run the shots over native frames. True when all are done.</summary>
    public bool Advance(Context c)
    {
        switch (stage)
        {
            case 0:
                if (!TurretShot.Advance(c)) return false;
                stage = 1;
                return false;
            case 1:
                if (!WallShot.Advance(c)) return false;
                sandbagHpBefore = Sandbag.HitPoints;
                targetInjuriesBefore = SandbagTarget.health.hediffSet.hediffs.Count;
                stage = 2;
                return false;
            default:
                return SandbagVolley.Advance(c);
        }
    }

    /// <summary>
    /// Checks for real (non-remapped) flight: <paramref name="samplesOf"/> gives a round's
    /// positions tick by tick (first = where it left), <paramref name="crossingOf"/> the cell
    /// where it crossed the floor (upper band), or Invalid.
    /// </summary>
    public void ShotChecks(Context c, Func<Thing, List<Vector3>> samplesOf, Func<Thing, IntVec3> crossingOf)
    {
        var ts = TurretShot.Round != null ? samplesOf(TurretShot.Round) : new List<Vector3>();
        Vector3 center = Turret.TrueCenter();
        IntVec3 cross = TurretShot.Round != null ? crossingOf(TurretShot.Round) : IntVec3.Invalid;
        // The real cast's hit roll decides where its line goes, so only where it leaves from is
        // asserted here; the crossing at the hole is tested deterministically by the scenario.
        c.Check("turret: the 2x2 turret's real cast fired from the turret, in its own band",
            TurretShot.Fired && ts.Count > 0 && ts[0].z >= Slot
            && new Vector2(ts[0].x - center.x, ts[0].z - center.z).magnitude < 1.5f,
            new { fired = TurretShot.Fired, start = ts.Count > 0 ? ts[0].ToString("F2") : "-", round = TurretShot.Round?.def.defName });
        c.Event("turret-real-cast", new { crossing = cross.ToString(), hole = TurretHole.ToString() });
        c.Check("wall: the cast at a target behind a wall on the lower leg is refused, no round",
            !WallShot.Fired && WallShot.Round == null, new { fired = WallShot.Fired });

        var starts = SandbagVolley.Rounds.Select(r => samplesOf(r)).Where(l => l.Count > 0).Select(l => l[0]).ToList();
        c.Check("sandbags: every round fired past the sandbags left from the shooter, on the roof",
            SandbagVolley.Rounds.Count > 0 && starts.Count == SandbagVolley.Rounds.Count
            && starts.All(v => v.z >= Slot && Mathf.Abs(v.x - (SandbagShooterCell.x + 0.5f)) < 1f && Mathf.Abs(v.z - (SandbagShooterCell.z + 0.5f)) < 1f),
            new { fired = SandbagVolley.Fired, rounds = SandbagVolley.Rounds.Count, starts = starts.Select(v => v.ToString("F2")).ToArray() });
        // Observed, not asserted: what the sandbags actually did.
        c.Event("sandbag-outcome", new
        {
            rounds = SandbagVolley.Rounds.Count,
            sandbagHpBefore,
            sandbagHpAfter = Sandbag.Destroyed ? 0 : Sandbag.HitPoints,
            sandbagDestroyed = Sandbag.Destroyed,
            targetHediffsBefore = targetInjuriesBefore,
            targetHediffsAfter = SandbagTarget.health.hediffSet.hediffs.Count,
            entryToSandbag = (SandbagSol.entry - SandbagCell).LengthHorizontal,
            entryToTarget = (SandbagSol.entry - SandbagTargetCell).LengthHorizontal
        });
    }
}

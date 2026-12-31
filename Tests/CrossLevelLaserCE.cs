using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Rwtf;
using UnityEngine;
using Verse;
using Verse.AI;

// Combat Extended laser rays across floors (#48, collisions and beam graphics). Build with Tests/CrossLevelFire3.cs
// (three-level fixture and layout), Tests/CrossLevelFireShow.cs, Tests/CrossLevelFire.cs,
// Tests/CrossLevelFireCE.cs and Tests/WorkshopParity.cs.
//
// Each case calls CE's real RayCast on a beam-repeater laser with a hand-set angle, so the ray
// is known exactly; every Harmony patch on RayCast runs. Columns are 10 cells apart so
// suppression (3 cells) never reaches a neighbour. Layout: see Tests/CrossLevelFire3.cs.
//
// The drawn path is read from the beam graphics (LaserBeamGraphicCE) the shot really spawns:
// CE's SpawnBeam draws the last floor; each floor crossed before it has its own graphic.
public sealed class CrossLevelLaserCEScenario : Rwtf.Scenario
{
    private const int Slot = ThreeLevel.Slot;
    private const float Storey = 2f;
    private const float Muzzle = 1.4f;
    private const float Chest = 0.9f;

    public override string Id => "aasb.cross-level-laser-ce";
    public override string Intent => "A CE laser fired across floors samples one ray from its real muzzle: it hits what stands on any floor it passes, stops at closed floors and at walls in an opening, falls off and suppresses along the whole path, draws one inert beam graphic per floor joined at each floor plane, and same-floor rays are unchanged";
    public override string ProgressionMode => "native-frames-v1";
    public override string EvidenceLevel => "direct-api";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2", "CETeam.CombatExtended", "ludeon.rimworld.odyssey" };
    public override string[] RequiredDefs => new[] { "Gun_BeamRepeater", "Bullet_Laser_BeamRepeater", "Sandbags", "Steel" };
    public override FixtureProvider Fixture => new ThreeLevelFixture();

    private static Type ProjectileCE => AccessTools.TypeByName("CombatExtended.ProjectileCE");
    private static Type LaserBeamCE => AccessTools.TypeByName("CombatExtended.Lasers.LaserBeamCE");
    private static Type RayPatch => AccessTools.TypeByName("AsAboveSoBelow.Patch_CE_ProjectileRayCast_ABCrossBand");
    private static MethodInfo RayCast => AccessTools.GetDeclaredMethods(ProjectileCE).Single(m => m.Name == "RayCast");
    private static bool HasEffectiveRange => RayCast.GetParameters().Any(p => p.Name == "effectiveRange");
    private static Type BeamGraphic => AccessTools.TypeByName("CombatExtended.Lasers.LaserBeamGraphicCE");

    /// <summary>One spawned beam graphic. Native ones come from CE's SpawnBeam.</summary>
    private sealed class Graphic
    {
        public Thing thing;
        public Vector3 a, b;
        public IntVec3 anchor;
        public int detonation;
        public ThingDef projDef;
        public bool native;

        public override string ToString() => (native ? "native " : "extra ") + a.ToString("F3") + " -> " + b.ToString("F3")
            + " at " + anchor + " detonation " + detonation;
    }

    private sealed class Shot
    {
        public string name;
        public Thing beam;
        public Vector3 from, dir;
        public readonly List<(Vector3 a, Vector3 b)> visuals = new List<(Vector3, Vector3)>();
        public readonly List<(Thing hit, Vector3 muzzle, Vector3 exact, IntVec3 cell, float modifier)> impacts = new List<(Thing, Vector3, Vector3, IntVec3, float)>();
        public readonly List<(Pawn pawn, float scale)> suppressed = new List<(Pawn, float)>();
        public List<(Vector2 start, Vector2 end, int band)> path = new List<(Vector2, Vector2, int)>();
        public readonly List<Graphic> graphics = new List<Graphic>();
        public bool destroyed;
        public Pawn launcher;
        public Vector3 aim;
        public LocalTargetInfo target;
        public float range, spread;
        public float? effective;
        public float? angle;

        public object Describe() => new
        {
            name,
            visuals = visuals.Select(v => v.a.ToString("F3") + " -> " + v.b.ToString("F3")).ToArray(),
            impacts = impacts.Select(i => (i.hit?.LabelShort ?? "null") + " at " + i.cell + " exact " + i.exact.ToString("F3")
                + " muzzle " + i.muzzle.ToString("F3") + " modifier " + i.modifier.ToString("F5")).ToArray(),
            suppressed = suppressed.Select(s => s.pawn.LabelShort + " x" + s.scale.ToString("F2")).ToArray(),
            path = path.Select(p => "band " + p.band + ": " + p.start.ToString("F3") + " -> " + p.end.ToString("F3")).ToArray(),
            graphics = graphics.Select(g => g.ToString()).ToArray(),
            destroyed
        };
    }

    // The ranges the last RayCast was given, before any patch, and the ones CE's own code used.
    private static float givenBase, givenEffective, usedBase, usedEffective;
    private static int rays;
    private static Shot recording;
    private static int inSpawnBeam;
    private static readonly List<Graphic> allGraphics = new List<Graphic>();
    private static readonly List<(Thing graphic, IntVec3 cell, int tick)> explosions = new List<(Thing, IntVec3, int)>();
    private Harmony observer;
    private Pawn gunner;
    private readonly Dictionary<string, Pawn> pawns = new Dictionary<string, Pawn>();
    private readonly Dictionary<string, Thing> things = new Dictionary<string, Thing>();
    private readonly List<Func<Context, bool>> steps = new List<Func<Context, bool>>();
    private int stepIndex;
    private bool done;
    private Faction others;

    public override void Setup(Context c)
    {
        ThreeLevel.Layout(c);
        allGraphics.Clear();
        explosions.Clear();
        inSpawnBeam = 0;
        others = Find.FactionManager.AllFactionsListForReading
            .Where(f => !f.IsPlayer && f.def.humanlikeFaction && f.def.basicMemberKind != null && !f.temporary)
            .OrderBy(f => f.HostileTo(Faction.OfPlayer) ? 1 : 0).FirstOrDefault();

        // Shooters stand on band 2's strip (z 150..153) or band 0's ground; the rays are set by
        // hand, so their positions only give CE a launcher and the suppression muzzle.
        gunner = Spawn(c, "gunner", new IntVec3(10, 0, 151), Faction.OfPlayer);
        CrossLevelFireCEScenario.Arm(c, gunner, "Gun_BeamRepeater");
        Spawn(c, "down-target", new IntVec3(20, 0, 8));
        Spawn(c, "pass-target", new IntVec3(30, 0, 8));
        Spawn(c, "mid-blocker", new IntVec3(30, 0, Slot + 14));
        Spawn(c, "cover-target", new IntVec3(40, 0, 8));
        things["cover-wall"] = Build(c, ThingDefOf.Wall, new IntVec3(40, 0, 10));
        Spawn(c, "sandbag-target", new IntVec3(50, 0, 8));
        things["sandbags"] = Build(c, c.Def<ThingDef>("Sandbags"), new IntVec3(50, 0, 10));
        Spawn(c, "up-target", new IntVec3(60, 0, 2 * Slot + 23));
        Spawn(c, "opening-target", new IntVec3(70, 0, 8));
        things["opening-wall"] = Build(c, ThingDefOf.Wall, new IntVec3(70, 0, 12));
        PlanSkippedWall(c);
        Spawn(c, "falloff-target", new IntVec3(80, 0, 8));
        Spawn(c, "falloff-control-target", new IntVec3(90, 0, 4 + 15));
        Spawn(c, "floor-target", new IntVec3(105, 0, 8));
        Spawn(c, "ceiling-target", new IntVec3(108, 0, 2 * Slot + 23));
        // Suppression: around a down shot at x 130 that lands on band 0's ground.
        // CE suppresses pawns of another faction than the shooter's; factionless pawns qualify.
        // CE's segment search reaches about 1 + 3 / length cells to the side, so these stand
        // one cell off the line.
        Spawn(c, "sup-muzzle", new IntVec3(131, 0, 2 * Slot + 23), others, bystander: true);
        Spawn(c, "sup-band1", new IntVec3(131, 0, Slot + 16), others, bystander: true);
        Spawn(c, "sup-opening", new IntVec3(131, 0, 13), others, bystander: true);
        Spawn(c, "sup-end", new IntVec3(129, 0, 9), others, bystander: true);
        Spawn(c, "sup-far", new IntVec3(137, 0, 10), others, bystander: true);
        Spawn(c, "same-target", new IntVec3(150, 0, 16));
        Spawn(c, "shield-target", new IntVec3(115, 0, 8));
        // A shallow miss aimed at band 1 that never reaches a floor plane in range: CE's whole-map
        // samples would cross the gutter into band 1 and hit this wall and suppress this pawn.
        // Band 1 is open air there; floor the cell so the wall stays on band 1.
        c.Map.terrainGrid.SetTerrain(new IntVec3(40, 0, Slot + 59), c.Def<TerrainDef>("AB_RoofSurface"));
        things["shallow-wall"] = Build(c, ThingDefOf.Wall, new IntVec3(40, 0, Slot + 59));
        Spawn(c, "shallow-band1", new IntVec3(41, 0, Slot + 60), others, bystander: true);

        Spawn(c, "far-target", new IntVec3(25, 0, 8));
        Spawn(c, "unowned-target", new IntVec3(143, 0, 8));
        Spawn(c, "fallback-far-target", new IntVec3(165, 0, 8));
        Spawn(c, "fallback-near-target", new IntVec3(155, 0, 8));
        Spawn(c, "fog-target", new IntVec3(10, 0, 8));

        observer = new Harmony("aasb.test.cross-level-laser-ce");
        rays = 0;
        observer.Patch(RayCast,
            prefix: new HarmonyMethod(typeof(CrossLevelLaserCEScenario), nameof(RayGiven)) { priority = 10000 },
            postfix: new HarmonyMethod(typeof(CrossLevelLaserCEScenario), nameof(RayUsed)));
        if (HasEffectiveRange)
            observer.Patch(RayCast, postfix: new HarmonyMethod(typeof(CrossLevelLaserCEScenario), nameof(EffectiveUsed)));
        observer.Patch(AccessTools.DeclaredMethod(LaserBeamCE, "SpawnBeam", new[] { typeof(Vector3), typeof(Vector3) }),
            prefix: new HarmonyMethod(typeof(CrossLevelLaserCEScenario), nameof(SpawnBeam)),
            finalizer: new HarmonyMethod(typeof(CrossLevelLaserCEScenario), nameof(SpawnBeamDone)));
        observer.Patch(AccessTools.DeclaredMethod(BeamGraphic, "SpawnSetup"),
            postfix: new HarmonyMethod(typeof(CrossLevelLaserCEScenario), nameof(GraphicSpawned)));
        observer.Patch(AccessTools.DeclaredMethod(BeamGraphic, "Explode"),
            prefix: new HarmonyMethod(typeof(CrossLevelLaserCEScenario), nameof(Explode)));
        observer.Patch(AccessTools.DeclaredMethod(LaserBeamCE, "Impact", new[] { typeof(Thing), typeof(Vector3) }),
            prefix: new HarmonyMethod(typeof(CrossLevelLaserCEScenario), nameof(Impact)));
        observer.Patch(AccessTools.DeclaredMethod(ProjectileCE, "ApplySuppression", new[] { typeof(Pawn), typeof(float) }),
            prefix: new HarmonyMethod(typeof(CrossLevelLaserCEScenario), nameof(Suppressed)) { priority = Priority.Last });
        // The layout leaves the generated map on each floor's outer rows, where rock would stop
        // the shallow misses early.
        foreach (int x in new[] { 35, 40, 45 })
            for (int z = 2 * Slot; z < 2 * Slot + 22; z++)
                foreach (Thing t in new IntVec3(x, 0, z).GetThingList(c.Map).ToArray())
                    if (t.def.category == ThingCategory.Item || t.def.category == ThingCategory.Building)
                        t.Destroy();
        CrossLevelFireShow.Daylight(true);
        BuildSteps();
    }

    private Pawn Spawn(Context c, string name, IntVec3 cell, Faction faction = null, bool bystander = false)
    {
        Map map = c.Map;
        foreach (var t in cell.GetThingList(map).ToArray())
            if (!(t is Pawn) && t.def.destroyable)
                t.Destroy();
        int band = cell.z / Slot;
        map.terrainGrid.SetTerrain(cell, c.Def<TerrainDef>(band == 0 ? "Gravel" : "AB_RoofSurface"));
        map.fogGrid.Unfog(cell);
        Pawn p = !bystander
            ? CrossLevelFireShow.SpawnClean(c, name, cell)
            : c.SpawnPawn(name, faction?.def.basicMemberKind.defName ?? "Colonist", cell, faction);
        p.relations?.ClearAllRelations();
        p.jobs.StartJob(JobMaker.MakeJob(JobDefOf.Wait, 60000), JobCondition.InterruptForced);
        pawns[name] = p;
        return p;
    }

    private static Thing Build(Context c, ThingDef def, IntVec3 cell)
    {
        foreach (var t in cell.GetThingList(c.Map).ToArray())
            if (!(t is Pawn) && t.def.destroyable)
                t.Destroy();
        return GenSpawn.Spawn(ThingMaker.MakeThing(def, def.MadeFromStuff ? ThingDefOf.Steel : null), cell, c.Map);
    }

    private static void RayGiven(object[] __args)
    {
        rays++;
        givenBase = (__args[1] as VerbProperties)?.range ?? -1f;
        givenEffective = __args.Length > 11 ? (float)__args[11] : 0f;
    }

    // By index: a postfix's __args still holds the values from before the prefixes.
    private static void RayUsed(VerbProperties __1) => usedBase = __1?.range ?? -1f;

    private static void EffectiveUsed(float __11) => usedEffective = __11;

    private static void SpawnBeam(Thing __instance, Vector3 a, Vector3 b)
    {
        inSpawnBeam++;
        if (recording != null && recording.beam == __instance)
            recording.visuals.Add((a, b));
    }

    private static void SpawnBeamDone() => inSpawnBeam--;

    private static void GraphicSpawned(Thing __instance)
    {
        var g = new Graphic
        {
            thing = __instance,
            a = (Vector3)AccessTools.Field(BeamGraphic, "a").GetValue(__instance),
            b = (Vector3)AccessTools.Field(BeamGraphic, "b").GetValue(__instance),
            anchor = __instance.Position,
            detonation = (int)AccessTools.Field(BeamGraphic, "ticksToDetonation").GetValue(__instance),
            projDef = (ThingDef)AccessTools.Field(BeamGraphic, "projDef").GetValue(__instance),
            native = inSpawnBeam > 0
        };
        allGraphics.Add(g);
        recording?.graphics.Add(g);
    }

    // Recorded, not run: the test checks which graphic explodes, not the blast.
    private static bool Explode(Thing __instance)
    {
        explosions.Add((__instance, ((Vector3)AccessTools.Field(BeamGraphic, "b").GetValue(__instance)).ToIntVec3(), Find.TickManager.TicksGame));
        return false;
    }

    private static void Impact(Thing __instance, Thing hitThing, Vector3 muzzle)
    {
        if (recording == null || recording.beam != __instance)
            return;
        var exact = (Vector3)AccessTools.Property(ProjectileCE, "ExactPosition").GetValue(__instance);
        float modifier = (float)AccessTools.Field(LaserBeamCE, "DamageModifier").GetValue(__instance);
        recording.impacts.Add((hitThing, muzzle, exact, __instance.Position, modifier));
    }

    private static void Suppressed(Thing __instance, Pawn __0, float __1)
    {
        if (recording != null && recording.beam == __instance)
            recording.suppressed.Add((__0, __1));
    }

    /// <summary>Fire one laser through CE's RayCast from <paramref name="from"/> (map
    /// coordinates, y = height above its floor) at <paramref name="aim"/> on band
    /// <paramref name="aimBand"/>. The ray is the straight 3D line between them with floors
    /// stacked <see cref="Storey"/> apart.</summary>
    /// <paramref name="effective"/> is the range CE's guns pass beside verbProps (17.8 and later);
    /// it defaults to <paramref name="range"/>.
    private Shot Fire(Context c, string name, Pawn launcher, Vector3 from, Vector3 aim, LocalTargetInfo target,
        float range = 40f, float spread = 0f, float? shotAngle = null, float? effective = null)
    {
        int fromBand = Mathf.FloorToInt(from.z) / Slot, aimBand = Mathf.FloorToInt(aim.z) / Slot;
        var global = new Vector3(aim.x, aim.y + (aimBand - fromBand) * Storey, aim.z - (aimBand - fromBand) * Slot);
        Vector3 d = global - from;
        // A set angle (a missed aim) keeps the bearing toward the aim point.
        float angle = shotAngle ?? Mathf.Atan2(d.y, new Vector2(d.x, d.z).magnitude);
        float rotation = (Mathf.Atan2(d.z, d.x) - 1.570795f) * Mathf.Rad2Deg;
        if (shotAngle.HasValue)
        {
            var flat = new Vector2(d.x, d.z).normalized;
            d = new Vector3(flat.x * Mathf.Cos(angle), Mathf.Sin(angle), flat.y * Mathf.Cos(angle));
        }
        var shot = new Shot { name = name, from = from, dir = d.normalized, launcher = launcher, aim = aim, target = target,
            range = range, spread = spread, angle = shotAngle, effective = effective };
        var beam = ThingMaker.MakeThing(c.Def<ThingDef>("Bullet_Laser_BeamRepeater"));
        GenSpawn.Spawn(beam, launcher.Position, c.Map);
        AccessTools.Field(ProjectileCE, "intendedTarget").SetValue(beam, target);
        shot.beam = beam;
        var props = (VerbProperties)AccessTools.Method(typeof(object), "MemberwiseClone")
            .Invoke(gunner.equipment.Primary.def.Verbs[0], null);
        props.range = range;
        recording = shot;
        try
        {
            var args = new List<object> { launcher, props, new Vector2(from.x, from.z), angle, rotation, from.y, -1f,
                spread, 0.03f, launcher.equipment?.Primary, false };
            if (HasEffectiveRange)
                args.Add(effective ?? range);
            else if (effective.HasValue)
                throw new InvalidOperationException("this Combat Extended has no effectiveRange");
            RayCast.Invoke(beam, args.ToArray());
        }
        finally
        {
            recording = null;
        }
        // The drawn path: every floor's graphic in firing order, the native (last) one at the end.
        // Shield reflections are native graphics after the first and are not part of the path.
        foreach (var g in shot.graphics.Where(g => !g.native).Concat(shot.graphics.Where(g => g.native).Take(1)))
            shot.path.Add((new Vector2(g.a.x, g.a.z), new Vector2(g.b.x, g.b.z), BandOf((g.a + g.b) / 2f)));
        shot.destroyed = beam.Destroyed;
        if (!beam.Destroyed)
            beam.Destroy();
        c.Event("laser-shot", shot.Describe());
        return shot;
    }

    // A diagonal down shot from band 2 at x 180 whose path into band 0, between the band 1
    // floor plane and CE's next sample, passes through a cell neither reads: a wall there.
    private Vector3 skipFrom, skipAim;
    private int skipNext;
    private IntVec3 skipWall = IntVec3.Invalid, skipOpening, skipSample;

    private void PlanSkippedWall(Context c)
    {
        skipFrom = new Vector3(180.5f, Muzzle, 2 * Slot + 23.5f);
        for (int dx = 2; dx <= 10 && !skipWall.IsValid; dx++)
            for (int f = 1; f <= 9 && !skipWall.IsValid; f++)
            {
                var aim = new Vector3(180.5f - dx - f * 0.1f, Chest, 8.5f);
                var g = new Vector3(aim.x, aim.y - 2 * Storey, aim.z + 2 * Slot);
                Vector3 d = g - skipFrom;
                float angle = Mathf.Atan2(d.y, new Vector2(d.x, d.z).magnitude);
                float rot = Mathf.Atan2(d.z, d.x);
                var dir = new Ray(skipFrom, new Vector3(Mathf.Cos(rot) * Mathf.Cos(angle), Mathf.Sin(angle), Mathf.Sin(rot) * Mathf.Cos(angle))).direction;
                float crossing = (-Storey - skipFrom.y) / dir.y;
                int next = Mathf.CeilToInt(crossing);
                Vector3 Local(float t) => skipFrom + dir * t + new Vector3(0f, 2 * Storey, -2 * Slot);
                IntVec3 opening = Local(crossing).ToIntVec3(), sample = Local(next).ToIntVec3();
                for (float t = crossing; t <= next; t += 0.005f)
                {
                    IntVec3 cell = Local(t).ToIntVec3();
                    if (cell != opening && cell != sample)
                    {
                        skipWall = cell;
                        skipOpening = opening;
                        skipSample = sample;
                        skipAim = aim;
                        skipNext = next;
                        break;
                    }
                }
            }
        if (skipWall.IsValid)
        {
            things["skipped-wall"] = Build(c, ThingDefOf.Wall, skipWall);
            Spawn(c, "skip-target", skipAim.ToIntVec3());
        }
        c.Event("skipped-wall-plan", new { wall = skipWall.ToString(), opening = skipOpening.ToString(), sample = skipSample.ToString(), aim = skipAim.ToString("F2") });
    }

    private static Vector3 At(IntVec3 cell, float height) => new Vector3(cell.x + 0.5f, height, cell.z + 0.5f);

    private static int BandOf(Vector3 v) => Mathf.FloorToInt(v.z) / Slot;

    private int Hurt(string name) => pawns[name].health.hediffSet.hediffs.Count;

    private static bool Bands(Shot s, params int[] bands) => s.path.Select(p => p.band).SequenceEqual(bands);

    // One native visual (CE's SpawnBeam), on the terminal floor, from where the ray entered it
    // (or the muzzle), and one inert graphic, anchored on its own floor, for each floor before.
    private static bool OneLocalVisual(Shot s)
    {
        if (s.visuals.Count != 1 || s.path.Count == 0 || s.graphics.Count(g => g.native) != 1)
            return false;
        var (a, b) = s.visuals[0];
        var last = s.path[s.path.Count - 1];
        return BandOf(a) == last.band && BandOf(b) == last.band && ExtrasOnOwnFloors(s)
            && s.graphics.Count(g => !g.native) == s.path.Count - 1
            && (new Vector2(a.x, a.z) - last.start).magnitude < 0.01f && (new Vector2(b.x, b.z) - last.end).magnitude < 0.01f;
    }

    // Every extra graphic: wholly on one floor, anchored inside it, the shot's own beam def,
    // no delayed explosion, and not empty.
    private static bool ExtrasOnOwnFloors(Shot s) => s.graphics.Where(g => !g.native).All(g =>
        BandOf(g.a) == BandOf(g.b) && g.anchor.z / Slot == BandOf(g.a) && g.detonation == 0 && g.projDef == s.beam.def
        && new Vector2(g.b.x - g.a.x, g.b.z - g.a.z).magnitude >= 0.01f);

    // The first drawn segment starts at the barrel end: 0.9 along the ray from the real muzzle.
    private static bool StartsAtBarrel(Shot s)
    {
        if (s.path.Count == 0)
            return false;
        var first = s.path[0];
        int floors = first.band - BandOf(s.from);
        Vector3 barrel = s.from + s.dir * 0.9f;
        return (new Vector2(barrel.x, barrel.z + floors * Slot) - first.start).magnitude < 0.01f;
    }

    // Consecutive floor segments meet one Slot apart, at the same x.
    private static bool Joined(Shot s)
    {
        for (int i = 1; i < s.path.Count; i++)
        {
            var prev = s.path[i - 1].end;
            var next = s.path[i].start;
            int step = s.path[i].band - s.path[i - 1].band;
            if (Mathf.Abs(prev.x - next.x) > 0.002f || Mathf.Abs(next.y - prev.y - step * Slot) > 0.002f)
                return false;
        }
        return s.path.Count > 0;
    }

    private void BuildSteps()
    {
        Shot down = null, pass = null, cover = null, sandbag = null, up = null, opening = null, falloff = null,
            control = null, floor = null, ceiling = null, suppression = null, same = null, spent = null, skip = null,
            steep = null, shield = null, delayed = null, shallow = null, level = null, rising = null;
        int delayedTick = 0, waited = 0;

        steps.Add(c =>
        {
            CrossLevelFireShow.CloseDialogs(always: true);
            // Wildlife can wander into a lane between setup and the first frame.
            foreach (Pawn stray in c.Map.mapPawns.AllPawnsSpawned.ToList())
                if (stray != gunner && !pawns.ContainsValue(stray))
                    stray.Destroy();
            c.Check("the CE ray loop hooks are armed", AccessTools.Field(RayPatch, "integrated")?.GetValue(null) is true);
            Vector3 top(int x) => new Vector3(x + 0.5f, Muzzle, 2 * Slot + 23.5f);

            int before = Hurt("down-target");
            down = Fire(c, "down-two-floors", gunner, top(20), At(new IntVec3(20, 0, 8), Chest), pawns["down-target"]);
            c.Check("down two floors: the ray hits the target on the ground, once", down.impacts.Count == 1
                && down.impacts[0].hit == pawns["down-target"] && Hurt("down-target") > before, down.Describe());
            c.Check("down two floors: the path crosses band 2, band 1 and band 0, joined at each floor plane",
                Bands(down, 2, 1, 0) && Joined(down), down.Describe());
            c.Check("down two floors: one visual, on the ground floor, from where the ray entered it",
                OneLocalVisual(down), down.Describe());
            c.Check("down two floors: the drawn path starts at the barrel end on the top floor and every graphic is CE's own beam",
                StartsAtBarrel(down) && down.graphics.All(g => g.projDef == down.beam.def)
                && down.graphics.Count(g => !g.native) == 2 && down.graphics.Single(g => g.native).detonation
                    == down.beam.def.projectile.explosionDelay, down.Describe());
            var hit = down.impacts.FirstOrDefault();
            c.Check("down two floors: the impact's muzzle is on the ground floor, on the shot's bearing",
                down.impacts.Count == 1 && BandOf(hit.muzzle) == 0 && Mathf.Abs(hit.muzzle.x - 20.5f) < 0.01f
                && hit.muzzle.z > hit.exact.z, down.Describe());

            before = Hurt("pass-target");
            int blockerBefore = Hurt("mid-blocker");
            pass = Fire(c, "blocker-on-middle-floor", gunner, top(30), At(new IntVec3(30, 0, 8), Chest), pawns["pass-target"]);
            c.Check("middle floor: a pawn standing on band 1 in the ray's path takes the hit; the target does not",
                pass.impacts.Count == 1 && pass.impacts[0].hit == pawns["mid-blocker"] && Hurt("mid-blocker") > blockerBefore
                && Hurt("pass-target") == before && Bands(pass, 2, 1) && Joined(pass) && OneLocalVisual(pass), pass.Describe());

            cover = Fire(c, "wall-cover", gunner, top(40), At(new IntVec3(40, 0, 8), Chest), pawns["cover-target"]);
            c.Check("cover: a wall in front of the target on the ground floor stops the ray",
                cover.impacts.Count == 1 && cover.impacts[0].hit == things["cover-wall"] && Bands(cover, 2, 1, 0)
                && Joined(cover) && OneLocalVisual(cover), cover.Describe());

            before = Hurt("sandbag-target");
            sandbag = Fire(c, "over-sandbags", gunner, top(50), At(new IntVec3(50, 0, 8), Chest), pawns["sandbag-target"]);
            c.Check("cover: a ray passing over sandbags on the ground floor (tested against its translated line) hits the target",
                sandbag.impacts.Count == 1 && sandbag.impacts[0].hit == pawns["sandbag-target"] && Hurt("sandbag-target") > before,
                sandbag.Describe());

            before = Hurt("up-target");
            up = Fire(c, "up-two-floors", gunner, new Vector3(60.5f, Muzzle, 4.5f), At(new IntVec3(60, 0, 2 * Slot + 23), Chest), pawns["up-target"]);
            c.Check("up two floors: a ray from the ground crosses band 1 and hits the target on band 2",
                up.impacts.Count == 1 && up.impacts[0].hit == pawns["up-target"] && Hurt("up-target") > before
                && Bands(up, 0, 1, 2) && Joined(up) && OneLocalVisual(up), up.Describe());

            before = Hurt("opening-target");
            opening = Fire(c, "wall-under-opening", gunner, top(70), At(new IntVec3(70, 0, 8), Chest), pawns["opening-target"]);
            c.Check("opening: a wall right under band 1's opening tops it with a floor (ABSkySync), so the ray stops on that floor",
                c.Map.terrainGrid.TerrainAt(new IntVec3(70, 0, Slot + 12)).defName != "AB_OpenAir"
                && opening.impacts.Count == 1 && opening.impacts[0].hit == null && Hurt("opening-target") == before
                && opening.impacts[0].exact.ToIntVec3() == new IntVec3(70, 0, Slot + 12) && Bands(opening, 2, 1)
                && Joined(opening) && OneLocalVisual(opening), opening.Describe());

            var skipOpeningAbove = new IntVec3(skipOpening.x, 0, skipOpening.z + Slot);
            c.Check("opening premise: a diagonal ray enters band 0 through open air and passes a wall cell that no CE sample reads",
                skipWall.IsValid && c.Map.terrainGrid.TerrainAt(skipOpeningAbove).defName == "AB_OpenAir"
                && skipWall != skipSample && skipWall != skipOpening,
                new { wall = skipWall.ToString(), opening = skipOpening.ToString(), sample = skipSample.ToString(),
                    above = c.Map.terrainGrid.TerrainAt(skipOpeningAbove).defName });
            if (skipWall.IsValid)
            {
                before = Hurt("skip-target");
                skip = Fire(c, "wall-beside-opening", gunner, skipFrom, skipAim, pawns["skip-target"]);
                c.Check("opening: the wall the ray passes between the floor plane and CE's next sample stops it",
                    skip.impacts.Count == 1 && skip.impacts[0].hit == things["skipped-wall"] && Hurt("skip-target") == before
                    && skip.impacts[0].exact.ToIntVec3() == skipWall && Bands(skip, 2, 1, 0) && OneLocalVisual(skip), skip.Describe());
            }

            falloff = Fire(c, "falloff", gunner, top(80), At(new IntVec3(80, 0, 8), Chest), pawns["falloff-target"], spread: 2f);
            // Same 3D length on one floor: band 0 ground, 15 cells and the same drop.
            control = Fire(c, "falloff-control", gunner, new Vector3(90.5f, Muzzle + 4f, 4.5f), At(new IntVec3(90, 0, 4 + 15), Chest),
                pawns["falloff-control-target"], spread: 2f);
            bool falls = falloff.impacts.Count == 1 && control.impacts.Count == 1 && falloff.impacts[0].hit == pawns["falloff-target"];
            float expected = falls ? Modifier(SampleIndex(falloff, falloff.impacts[0].exact), 2f) : 0f;
            c.Check("falloff: the ray's damage falls off with its whole 3D length from the real muzzle",
                falls && Mathf.Abs(falloff.impacts[0].modifier - expected) < 1e-4f
                && SampleIndex(falloff, falloff.impacts[0].exact) > 14,
                new { falloff = falloff.Describe(), expected, index = falls ? SampleIndex(falloff, falloff.impacts[0].exact) : -1 });
            c.Check("falloff: the same 3D length on one floor gives the same modifier",
                falls && Mathf.Abs(falloff.impacts[0].modifier - control.impacts[0].modifier) < 0.02f * control.impacts[0].modifier,
                new { falloff = falloff.Describe(), control = control.Describe() });

            before = Hurt("floor-target");
            floor = Fire(c, "closed-middle-floor", gunner, top(105), At(new IntVec3(105, 0, 8), Chest), pawns["floor-target"]);
            var fi = floor.impacts.FirstOrDefault();
            c.Check("closed floor: the ray stops on band 1's solid floor and impacts it once, never reaching the target",
                floor.impacts.Count == 1 && fi.hit == null && Hurt("floor-target") == before && BandOf(fi.exact) == 1
                && Mathf.Abs(fi.exact.y) < 0.001f && Bands(floor, 2, 1) && OneLocalVisual(floor) && floor.destroyed, floor.Describe());

            before = Hurt("ceiling-target");
            ceiling = Fire(c, "closed-ceiling", gunner, new Vector3(108.5f, Muzzle, 4.5f), At(new IntVec3(108, 0, 2 * Slot + 23), Chest), pawns["ceiling-target"]);
            var ci = ceiling.impacts.FirstOrDefault();
            c.Check("closed ceiling: firing up under band 1's solid floor, the ray impacts the ceiling once on the ground floor",
                ceiling.impacts.Count == 1 && ci.hit == null && Hurt("ceiling-target") == before && BandOf(ci.exact) == 0
                && Mathf.Abs(ci.exact.y - Storey) < 0.001f && Bands(ceiling, 0) && OneLocalVisual(ceiling), ceiling.Describe());

            suppression = Fire(c, "suppression", gunner, top(130), new Vector3(130.5f, -0.6f, 8.5f), new LocalTargetInfo(new IntVec3(130, 0, 8)));
            var hitPawns = suppression.suppressed.Select(s => s.pawn).ToList();
            bool Once(string n) => hitPawns.Count(p => p == pawns[n]) == 1;
            c.Check("native miss: the ray lands on the ground floor without an impact; its visual ends there",
                suppression.impacts.Count == 0 && suppression.destroyed && Bands(suppression, 2, 1, 0) && OneLocalVisual(suppression),
                suppression.Describe());
            c.Check("suppression: pawns near the path on the middle floor, at the ground opening and near the end are each suppressed once",
                Once("sup-band1") && Once("sup-opening") && Once("sup-end"), suppression.Describe());
            c.Check("suppression: the pawn beside the real muzzle keeps CE's exemption; a pawn 7 cells off the path is untouched",
                !hitPawns.Contains(pawns["sup-muzzle"]) && !hitPawns.Contains(pawns["sup-far"]), suppression.Describe());
            c.Check("suppression: the high-ground scale still applies (shooter above every victim)",
                suppression.suppressed.Count > 0 && suppression.suppressed.All(s => s.scale > 1f), suppression.Describe());

            spent = Fire(c, "spent-in-air", gunner, top(160), new Vector3(160.5f, 1.2f, Slot + 10.5f), new LocalTargetInfo(new IntVec3(160, 0, Slot + 10)), range: 12f);
            c.Check("range: a ray spent over the middle floor ends there, at its range, without an impact",
                spent.impacts.Count == 0 && spent.destroyed && Bands(spent, 2, 1) && OneLocalVisual(spent)
                && Mathf.Abs((spent.visuals.FirstOrDefault().b - At(new IntVec3(160, 0, 0), 0f)).x) < 0.01f, spent.Describe());

            before = Hurt("same-target");
            same = Fire(c, "same-floor", gunner, new Vector3(150.5f, Muzzle, 4.5f), At(new IntVec3(150, 0, 16), Chest), pawns["same-target"]);
            c.Check("same floor: CE's own ray hits the target; one native visual from the barrel and no extra graphic",
                same.impacts.Count == 1 && same.impacts[0].hit == pawns["same-target"] && Hurt("same-target") > before
                && same.graphics.Count == 1 && same.graphics[0].native && same.visuals.Count == 1
                && Mathf.Abs(Vector3.Distance(same.visuals[0].a, same.from) - 0.9f) < 0.001f, same.Describe());
            // The barrel ends past the first floor plane: nothing is drawn on the ground floor, the
            // middle floor's graphic starts at the barrel end and the ray is spent on the top floor.
            steep = Fire(c, "barrel-past-floor", gunner, new Vector3(175.5f, Muzzle, 4.5f), new Vector3(175.5f, 1.132f, Slot + 5.5f),
                new LocalTargetInfo(new IntVec3(175, 0, Slot + 5)), range: 4f);
            c.Check("barrel past a floor: no graphic below the barrel end; the first starts at it on the middle floor; the ray is spent on the top floor",
                Bands(steep, 1, 2) && StartsAtBarrel(steep) && Joined(steep) && OneLocalVisual(steep) && steep.impacts.Count == 0
                && steep.destroyed, steep.Describe());

            // A shield belt reflects the beam where it hits (CE's SpawnBeamReflections, five
            // native visuals); the floors before still get one graphic each, once.
            var shielded = pawns["shield-target"];
            ThreeLevel.WearChargedShieldBelt(c, shielded);
            shield = Fire(c, "shield-reflections", gunner, top(115), At(new IntVec3(115, 0, 8), Chest), shielded);
            c.Check("shield: the ray hits the shielded target once; CE adds its five reflections on the ground floor; the floors above get one graphic each",
                shield.impacts.Count == 1 && shield.impacts[0].hit == shielded && shield.visuals.Count == 6
                && shield.graphics.Count(g => g.native) == 6 && shield.graphics.Count(g => !g.native) == 2
                && shield.graphics.Where(g => g.native).All(g => BandOf(g.b) == 0) && Bands(shield, 2, 1, 0) && Joined(shield)
                && ExtrasOnOwnFloors(shield), shield.Describe());

            // Misses aimed at band 1 that stay on the top floor: CE's samples stop at band 2's edge
            // (z 128) and nothing past the gutter is hit, suppressed or drawn.
            bool OnTop(Vector3 v) => BandOf(v) == 2 && Mathf.FloorToInt(v.z) % Slot < Slot - 2;
            bool StaysOnTop(Shot s) => s.graphics.Count == 1 && s.graphics[0].native && s.visuals.Count == 1
                && OnTop(s.visuals[0].a) && OnTop(s.visuals[0].b) && s.impacts.All(i => i.hit == null && OnTop(i.exact))
                && s.suppressed.All(p => BandOf(p.pawn.Position.ToVector3Shifted()) == 2) && s.destroyed;
            var wall = things["shallow-wall"];
            int wallHp = wall.HitPoints, bystanderBefore = Hurt("shallow-band1");
            var shallowTarget = new LocalTargetInfo(new IntVec3(40, 0, Slot + 10));
            shallow = Fire(c, "shallow-miss", gunner, top(40), At(new IntVec3(40, 0, Slot + 10), Chest), shallowTarget,
                shotAngle: -0.03f);
            Vector3 sample28 = shallow.from + shallow.dir * 28f;
            c.Check("shallow miss premise: the ray meets band 1's floor plane past its range, and CE's sample 28 is over band 1 at the wall",
                (0f - Muzzle) / shallow.dir.y > 40f && new IntVec3(Mathf.FloorToInt(sample28.x), 0, Mathf.FloorToInt(sample28.z)) == wall.Position,
                new { crossing = (0f - Muzzle) / shallow.dir.y, sample28 = sample28.ToString("F2"), wall = wall.Position.ToString(),
                    wallSpawned = wall.Spawned, at = string.Join(", ", new IntVec3(40, 0, Slot + 59).GetThingList(c.Map).Select(t => t.def.defName)) });
            c.Check("shallow miss: the ray stops at the top floor's band edge; the band 1 wall and pawn beyond the gutter are untouched",
                StaysOnTop(shallow) && wall.HitPoints == wallHp && Hurt("shallow-band1") == bystanderBefore
                && !shallow.suppressed.Any(p => p.pawn == pawns["shallow-band1"]), new { shot = shallow.Describe(), wallHp, now = wall.HitPoints });
            // Level, range ending in the gutter between CE's last sample (z 128.5) and the range end.
            level = Fire(c, "level-short-miss", gunner, top(45), At(new IntVec3(45, 0, Slot + 10), Chest),
                new LocalTargetInfo(new IntVec3(45, 0, Slot + 10)), range: 23.8f, shotAngle: 0f);
            c.Check("level short miss: the range end past the last sample is drawn to the top floor's edge, not into the gutter",
                StaysOnTop(level) && level.impacts.Count == 0 && level.visuals[0].b.z >= 2 * Slot && level.visuals[0].b.z < 2 * Slot + 0.01f,
                level.Describe());
            // Wrong way: rising with no floor above.
            rising = Fire(c, "rising-miss", gunner, top(35), At(new IntVec3(35, 0, Slot + 10), Chest),
                new LocalTargetInfo(new IntVec3(35, 0, Slot + 10)), shotAngle: 0.03f);
            c.Check("rising miss: a ray climbing away from band 1 stops at the top floor's edge",
                StaysOnTop(rising), rising.Describe());

            // CE's ability and API launches: null verbProps with a 1000 range since 17.8.
            before = Hurt("unowned-target");
            Vector3 start = top(143), toward = At(new IntVec3(143, 0, 8), Chest);
            float drop = toward.y - 2 * Storey - start.y, along = start.z - 2 * Slot - toward.z;
            AccessTools.GetDeclaredMethods(AccessTools.TypeByName("CombatExtended.CE_Utility"))
                .Single(m => m.Name == "LaunchProjectileCE" && m.GetParameters().Length == 10)
                .Invoke(null, new object[] { c.Def<ThingDef>("Bullet_Laser_BeamRepeater"), null, null,
                    new Vector2(start.x, start.z), new LocalTargetInfo(pawns["unowned-target"]), gunner,
                    Mathf.Atan2(drop, along), 180f, start.y, -1f });
            c.Check("CE's launch API: a laser fired without a verb crosses the floors and hits its target",
                Hurt("unowned-target") > before && (!HasEffectiveRange || givenBase < 0f),
                new { givenBase, givenEffective, usedBase, usedEffective });

            c.Event("ce-effective-range", new { HasEffectiveRange });
            if (HasEffectiveRange)
                EffectiveRangeChecks(c, top);

            // A delayed explosion stays on CE's own (last) graphic.
            var projectile = down.beam.def.projectile;
            int delay = projectile.explosionDelay;
            projectile.explosionDelay = 3;
            try
            {
                delayed = Fire(c, "delayed-explosion", gunner, top(125), new Vector3(125.5f, -0.6f, 8.5f), new LocalTargetInfo(new IntVec3(125, 0, 8)));
            }
            finally
            {
                projectile.explosionDelay = delay;
            }
            delayedTick = Find.TickManager.TicksGame;
            c.Check("delayed explosion: only CE's last graphic carries the delay; the graphics above carry none",
                Bands(delayed, 2, 1, 0) && delayed.graphics.Single(g => g.native).detonation == 3
                && delayed.graphics.Where(g => !g.native).All(g => g.detonation == 0), delayed.Describe());
            c.Event("ce-counters", AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABCECompat"), "CounterReport").Invoke(null, null));
            return true;
        });

        // Graphics fade out and go; the delayed one explodes once, on the ground floor at its end.
        steps.Add(c =>
        {
            var def = (ThingDef)AccessTools.Field(AccessTools.TypeByName("CombatExtended.Lasers.LaserBeamDefCE"), "beamGraphic")
                .GetValue(down.beam.def);
            int lifetime = (int)AccessTools.Field(down.beam.def.GetType(), "lifetime").GetValue(down.beam.def);
            if (Find.TickManager.TicksGame < delayedTick + lifetime + 5 && ++waited < 2400)
                return false;
            var native = delayed.graphics.Single(g => g.native);
            c.Check("delayed explosion: CE's last graphic explodes once, at its end on the ground floor; no other graphic explodes",
                explosions.Count == 1 && explosions[0].graphic == native.thing && explosions[0].cell == native.b.ToIntVec3()
                && BandOf(native.b) == 0, new { explosions = explosions.Select(e => e.graphic + " " + e.cell + " @" + e.tick).ToArray(),
                    delayed = delayed.Describe() });
            var left = c.Map.listerThings.ThingsOfDef(def).Count;
            c.Check("cleanup: every beam graphic the shots spawned is gone after its lifetime",
                allGraphics.Count > 0 && allGraphics.All(g => g.thing.Destroyed) && left == 0,
                new { graphics = allGraphics.Count, alive = allGraphics.Count(g => !g.thing.Destroyed), left, lifetime,
                    ticks = Find.TickManager.TicksGame - delayedTick });
            return true;
        });

        // Odyssey's blind fog caps range at 22.9, below the beam repeater's 40.
        int raysBefore = 0, fogWait = 0;
        steps.Add(c =>
        {
            if (!HasEffectiveRange)
                return true;
            WeatherManager weather = c.Map.weatherManager;
            Verb verb = gunner.equipment.PrimaryEq.PrimaryVerb;
            if (fogWait == 0)
                c.ReleaseEnvironment();
            weather.lastWeather = weather.curWeather = c.Def<WeatherDef>("BlindFog");
            if (fogWait == 0)
            {
                // Along the top floor's strip: the ray meets that floor 30 cells out.
                float cap = verb.EffectiveRange, angle = -Mathf.Asin(Muzzle / 30f);
                var from = new Vector3(20.5f, Muzzle, 2 * Slot + 23.5f);
                var target = new LocalTargetInfo(new IntVec3(50, 0, Slot + 23));
                Shot clear = Fire(c, "strip-clear", gunner, from, At(target.Cell, Chest), target, shotAngle: angle);
                Shot fog = Fire(c, "strip-blind-fog", gunner, from, At(target.Cell, Chest), target, shotAngle: angle, effective: cap);
                c.Check("blind fog: a floor 30 cells out, hit in clear weather, is past the beam repeater's range",
                    Mathf.Abs(cap - 22.9f) < 0.01f && clear.impacts.Count == 1 && clear.impacts[0].hit == null
                    && fog.impacts.Count == 0 && fog.destroyed && Mathf.Abs(fog.visuals[0].b.x - (from.x + fog.dir.x * cap)) < 0.01f,
                    new { cap, clear = clear.Describe(), fog = fog.Describe() });
                raysBefore = rays;
                bool started = verb.TryStartCastOn(pawns["fog-target"]);
                c.Event("fog-cast", new { started, verb = verb.GetType().Name });
            }
            if (rays == raysBefore && ++fogWait < 2400)
                return false;
            c.Check("blind fog: the gunner's own shot at the ground passes the capped range, and CE's code uses it",
                rays > raysBefore && Mathf.Abs(givenBase - 40f) < 0.01f && Mathf.Abs(givenEffective - 22.9f) < 0.01f
                && Mathf.Abs(usedBase - 22.9f) < 0.01f && usedEffective == 0f,
                new { rays, raysBefore, fogWait, givenBase, givenEffective, usedBase, usedEffective });
            weather.lastWeather = weather.curWeather = WeatherDefOf.Clear;
            gunner.stances.CancelBusyStanceHard();
            return true;
        });

        // Photographs (--rendered): each collision case, viewed on its terminal floor with the
        // path's segments shifted onto that floor.
        foreach (var (name, get) in new (string, Func<Shot>)[]
        {
            ("down-two-floors", () => down), ("blocker-on-middle-floor", () => pass), ("wall-cover", () => cover),
            ("wall-under-opening", () => opening), ("wall-beside-opening", () => skip), ("closed-middle-floor", () => floor), ("closed-ceiling", () => ceiling),
            ("up-two-floors", () => up), ("suppression", () => suppression),
            ("effective-range-longer", () => far), ("effective-range-shorter", () => near)
        })
            Photograph(name, get);
        // The joined segments seen from every floor: the top floor shows the floors below
        // through the openings (stacked), each lower floor shows its own segment. Open and blocked.
        foreach (int view in new[] { 2, 1, 0 })
        {
            Photograph("down-two-floors", () => down, view);
            Photograph("closed-middle-floor", () => floor, view);
        }
        // The top floor's band edge (z 128) and, one floor down, the wall and pawn the ray used to reach.
        Photograph("shallow-miss", () => shallow, 2, new Vector3(40.5f, 0f, 2 * Slot + 3f));
        Photograph("shallow-miss", () => shallow, 1, new Vector3(40.5f, 0f, Slot + 59f));
        steps.Add(c => done = true);
    }

    private Shot far, near;

    /// <summary>CE 17.8 and later: the range beside verbProps is the ray's length.</summary>
    private void EffectiveRangeChecks(Context c, Func<int, Vector3> top)
    {
        int before = Hurt("far-target");
        far = Fire(c, "effective-range-longer", gunner, top(25), At(new IntVec3(25, 0, 8), Chest), pawns["far-target"],
            range: 8f, effective: 40f);
        c.Check("effective range above the base range: the ray goes through the opening past its base range and hits",
            far.impacts.Count == 1 && far.impacts[0].hit == pawns["far-target"] && Hurt("far-target") > before
            && Bands(far, 2, 1, 0) && Joined(far) && OneLocalVisual(far), far.Describe());

        near = Fire(c, "effective-range-shorter", gunner, top(105), At(new IntVec3(105, 0, 8), Chest), pawns["floor-target"],
            range: 40f, effective: 8f);
        c.Check("effective range below the base range: the ray is spent above the middle floor and does not impact it",
            near.impacts.Count == 0 && near.destroyed && Bands(near, 2, 1) && OneLocalVisual(near)
            && Mathf.Abs(near.visuals[0].b.z - (near.from.z + near.dir.z * 8f - Slot)) < 0.01f, near.Describe());

        if (skipWall.IsValid)
        {
            Shot last = Fire(c, "wall-at-range-end", gunner, skipFrom, skipAim, pawns["skip-target"], range: skipNext);
            c.Check("range end: a wall passed just before the sample at exactly the range stops the ray",
                last.impacts.Count == 1 && last.impacts[0].hit == things["skipped-wall"], new { skipNext, shot = last.Describe() });
        }

        // The single-floor clip, used when CE's loop does not fit the hooks. Its closed-floor
        // hooks are not installed here, so only the traced range and the clip are checked.
        FieldInfo integrated = AccessTools.Field(RayPatch, "integrated");
        integrated.SetValue(null, false);
        try
        {
            before = Hurt("fallback-far-target");
            Shot clipped = Fire(c, "fallback-longer", gunner, top(165), At(new IntVec3(165, 0, 8), Chest),
                pawns["fallback-far-target"], range: 8f, effective: 40f);
            c.Check("fallback: the longer effective range reaches the target's floor, and CE's code gets the shortened length",
                clipped.impacts.Count == 1 && clipped.impacts[0].hit == pawns["fallback-far-target"]
                && Hurt("fallback-far-target") > before && usedEffective == 0f && usedBase > 0f && usedBase < 7.1f,
                new { usedBase, usedEffective, shot = clipped.Describe() });
            before = Hurt("fallback-near-target");
            Shot stopped = Fire(c, "fallback-shorter", gunner, top(155), At(new IntVec3(155, 0, 8), Chest),
                pawns["fallback-near-target"], range: 40f, effective: 8f);
            c.Check("fallback: a ray whose effective range ends before the target's floor does not reach it",
                stopped.impacts.Count == 0 && stopped.destroyed && Hurt("fallback-near-target") == before, stopped.Describe());
        }
        finally
        {
            integrated.SetValue(null, true);
        }
    }

    private void Photograph(string name, Func<Shot> get, int viewBand = -1, Vector3? focus = null)
    {
        int wait = -1;
        steps.Add(c =>
        {
            if (!CrossLevelFireShow.Enabled)
                return true;
            Shot s = get();
            if (s == null || s.path.Count == 0)
                return true;
            var last = s.path[s.path.Count - 1];
            int view = viewBand < 0 ? last.band : viewBand;
            if (wait < 0)
            {
                CrossLevelFireShow.ViewLevel(c.Map, view);
                if (focus.HasValue)
                    Find.CameraDriver.SetRootPosAndSize(focus.Value, 9f);
                else if (viewBand < 0)
                    Find.CameraDriver.SetRootPosAndSize(new Vector3(last.end.x, 0f, last.end.y + 2f), 9f);
                else
                {
                    var first = s.path[0];
                    Vector2 a = first.start + new Vector2(0f, (view - first.band) * Slot), b = last.end + new Vector2(0f, (view - last.band) * Slot);
                    Find.CameraDriver.SetRootPosAndSize(new Vector3((a.x + b.x) / 2f, 0f, (a.y + b.y) / 2f), 12f);
                }
                wait = 22;
                return false;
            }
            // Fire the same ray again once the view has settled, so CE's beam is on screen.
            if (wait == 2)
            {
                CrossLevelFireShow.CloseDialogs(always: true);
                Fire(c, s.name + "-photo", s.launcher, s.from, s.aim, s.target, s.range, s.spread, s.angle, s.effective);
            }
            if (--wait > 0)
                return false;
            var marks = new List<object>();
            foreach (var p in s.path)
            {
                float shift = (view - p.band) * Slot;
                marks.Add("segment start (band " + p.band + ")");
                marks.Add(new Vector3(p.start.x, 0f, p.start.y + shift));
                marks.Add("segment end (band " + p.band + ")");
                marks.Add(new Vector3(p.end.x, 0f, p.end.y + shift));
            }
            foreach (var i in s.impacts)
            {
                marks.Add("impact " + (i.hit?.LabelShort ?? "floor"));
                marks.Add(i.exact + new Vector3(0f, 0f, (view - BandOf(i.exact)) * Slot));
            }
            if (name == "shallow-miss")
            {
                marks.Add("band 1 wall");
                marks.Add(things["shallow-wall"].Position.ToVector3Shifted() + new Vector3(0f, 0f, (view - 1) * Slot));
            }
            CrossLevelFireShow.Capture(c, "laser-" + name + (viewBand < 0 ? "" : "-view") + "-band" + view, marks.ToArray());
            return true;
        });
    }

    // CE's sample index of a hit: the distance along the ray from the real muzzle origin.
    private static int SampleIndex(Shot s, Vector3 exact)
    {
        int band = BandOf(exact), fromBand = BandOf(s.from);
        var global = new Vector3(exact.x, exact.y + (band - fromBand) * Storey, exact.z - (band - fromBand) * Slot);
        return Mathf.RoundToInt(Vector3.Dot(global - s.from, s.dir));
    }

    // CE's RayCast falloff at sample i: aperture 0.03.
    private static float Modifier(int i, float spread)
    {
        float aperture = 0.03f;
        float num = Mathf.Sin(0.00052359875f) + aperture;
        float num2 = 1f / (num * num * 3.14159f);
        float num3 = Mathf.Sin(spread / 2f * ((float)Math.PI / 180f));
        float num4 = (i * num3 + aperture) * (i * num3 + aperture) * 3.14159f;
        return 1f / (num2 * num4);
    }

    public override bool AdvanceNative(Context c)
    {
        if (done)
            return true;
        if (stepIndex < steps.Count && steps[stepIndex](c))
            stepIndex++;
        return done;
    }

    public override void Assert(Context c) => c.Check("the CE laser checks ran", done);

    public override void Teardown(Context c)
    {
        CrossLevelFireShow.Daylight(false);
        observer?.UnpatchAll(observer.Id);
    }
}

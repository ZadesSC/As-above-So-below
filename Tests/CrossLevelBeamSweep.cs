using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using Rwtf;
using UnityEngine;
using Verse;
using Verse.AI;

public abstract class CrossLevelBeamSweep : Rwtf.Scenario
{
    private const int Slot = 64;
    private static readonly IntVec3 Aim = new IntVec3(64, 0, 12);
    private static readonly IntVec3 SweepVent = new IntVec3(65, 0, 17);
    private static readonly IntVec3 ShieldedCell = new IntVec3(65, 0, 13);
    protected abstract bool Baseline { get; }
    public override string Intent => "Trace the stock Beam Graser sweep through open air and against a solid floor";
    public override string ProgressionMode => "native-frames-v1";
    public override string EvidenceLevel => "direct-api";
    public override string[] SupportedGameVersions => new[] { "1.7" };
    public override string[] RequiredPackages => new[] { "astryl.AsAboveSoBelow2", "ludeon.rimworld.biotech" };
    public override string[] RequiredDefs => new[] { "Gun_BeamGraser" };
    public override FixtureProvider Fixture => new WorkshopParityFixture();

    private static CrossLevelBeamSweep active;
    private readonly List<IntVec3> impacts = new List<IntVec3>();
    private readonly HashSet<IntVec3> visualEndpoints = new HashSet<IntVec3>();
    private bool spanningVisual;
    private Harmony harmony;
    private Pawn shooter;
    private Verb_ShootBeam verb;
    private MoteDualAttached currentMote;
    private Thing shieldedTarget;
    private int shieldedHitPoints;
    private int phase, frames, start;
    private bool done;

    public override void Setup(Context c)
    {
        PrepareLanes(c, false);
        shooter = CrossLevelFireShow.SpawnClean(c, "graser-shooter", new IntVec3(64, 0, 4));
        CrossLevelFireShow.MakeAbleToShoot(shooter);
        shooter.equipment.AddEquipment((ThingWithComps)ThingMaker.MakeThing(c.Def<ThingDef>("Gun_BeamGraser")));
        verb = (Verb_ShootBeam)shooter.equipment.PrimaryEq.PrimaryVerb;
        shooter.drafter.Drafted = true;
        shooter.jobs.StartJob(JobMaker.MakeJob(JobDefOf.Wait_Combat, 60000), JobCondition.InterruptForced);

        active = this;
        harmony = new Harmony("aasb.test.beam-sweep");
        harmony.Patch(AccessTools.DeclaredMethod(typeof(Verb_ShootBeam), "HitCell"),
            prefix: new HarmonyMethod(typeof(CrossLevelBeamSweep), nameof(Hit)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(MoteDualAttached), nameof(MoteDualAttached.UpdateTargets)),
            postfix: new HarmonyMethod(typeof(CrossLevelBeamSweep), nameof(MoteUpdated)));
        CrossLevelFireShow.Daylight(true);
    }

    private static void PrepareLanes(Context c, bool obstruct)
    {
        Map map = c.Map;
        var solid = c.Def<TerrainDef>("AB_RoofSurface");
        var air = c.Def<TerrainDef>("AB_OpenAir");
        foreach (int band in new[] { 0, 1 })
        {
            foreach (var cell in new CellRect(58, band * Slot + 2, 13, band == 0 ? 20 : 21))
            {
                foreach (var thing in cell.GetThingList(map).ToArray())
                {
                    if (thing is Pawn)
                        continue;
                    if (thing.def.destroyable)
                        thing.Destroy();
                    else
                        thing.DeSpawn();
                }
                map.roofGrid.SetRoof(cell, null);
                var terrain = band == 0 ? TerrainDefOf.Concrete
                    : cell.z == 86 || obstruct && cell.z >= 78 && cell.z <= 83 && cell.x != 64 ? solid : air;
                map.terrainGrid.SetTerrain(cell, terrain);
                map.fogGrid.Unfog(cell);
            }
        }
        map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
    }

    private static void Hit(Verb_ShootBeam __instance, IntVec3 cell)
    {
        if (active?.verb == __instance)
            active.impacts.Add(cell);
    }

    private static void MoteUpdated(MoteDualAttached __instance, TargetInfo a, TargetInfo b)
    {
        if (active == null || __instance != active.currentMote)
            return;
        active.visualEndpoints.Add(b.Cell);
        active.spanningVisual |= a.Cell.z / Slot != b.Cell.z / Slot;
    }

    public override bool AdvanceNative(Context c)
    {
        if (frames++ == 0)
        {
            CrossLevelFireShow.CloseDialogs(always: true);
            if (phase == 0 && !Baseline)
            {
                CheckSolverCache(c);
                CheckBandEdge(c);
                CheckReceivingWall(c);
            }
            IntVec3 source = phase == 0 ? new IntVec3(64, 0, 4) : new IntVec3(64, 0, 86);
            if (shooter.Position != source)
                CrossLevelFireShow.Park(shooter, source);
            shooter.jobs.StartJob(JobMaker.MakeJob(JobDefOf.Wait_Combat, 60000), JobCondition.InterruptForced);
            int view = phase == 2 ? 1 : 0;
            CrossLevelFireShow.ViewLevel(c.Map, view);
            Find.CameraDriver.SetRootPosAndSize(new Vector3(64.5f, 0f, view * Slot + 16f), 12f);
            return false;
        }
        if (frames == 25)
        {
            PrepareLanes(c, phase == 2);
            if (phase == 3)
            {
                GenSpawn.Spawn(ThingMaker.MakeThing(c.Def<ThingDef>("Vent")), SweepVent, c.Map);
                ThingDef sandbags = c.Def<ThingDef>("Sandbags");
                shieldedTarget = GenSpawn.Spawn(ThingMaker.MakeThing(sandbags,
                    sandbags.MadeFromStuff ? GenStuff.DefaultStuffFor(sandbags) : null), ShieldedCell, c.Map);
                shieldedHitPoints = shieldedTarget.HitPoints;
                c.Check("the outer sweep lane has a vent below an open crossing and a target behind it",
                    !SweepVent.CanBeSeenOverFast(c.Map) && SweepVent.GetRoof(c.Map) == null
                    && c.Map.terrainGrid.TerrainAt(SweepVent + new IntVec3(0, 0, Slot)) == c.Def<TerrainDef>("AB_OpenAir")
                    && shieldedTarget.Spawned);
            }
            bool legal = verb.TryFindShootLineFromTo(shooter.Position, Aim, out _);
            c.Check($"graser phase {phase} has a legal shoot line", legal,
                new { position = shooter.Position.ToString(), verb.EffectiveRange,
                    clearBelow = GenSight.LineOfSight(new IntVec3(64, 0, 4), Aim, c.Map),
                    crossing = c.Map.terrainGrid.TerrainAt(new IntVec3(64, 0, 81)).defName });
            c.Check($"graser phase {phase} starts a native warmup", verb.TryStartCastOn(Aim));
            start = Find.TickManager.TicksGame;
        }
        if (frames < 25)
            return false;

        currentMote = (MoteDualAttached)AccessTools.Field(typeof(Verb_ShootBeam), "mote").GetValue(verb);
        if (impacts.Count > 0 && frames % 3 == 0)
            CrossLevelFireShow.Capture(c, $"graser-{phase}-{frames:000}");
        if (Find.TickManager.TicksGame - start < 180 && frames < 650)
            return false;

        var detail = new { impacts = impacts.Select(c => c.ToString()).ToArray(),
            visual = visualEndpoints.Select(c => c.ToString()).ToArray(), spanningVisual };
        bool ReachedAim(IntVec3 cell) => cell.z >= 9 && cell.z <= 14 && Math.Abs(cell.x - Aim.x) <= 4;
        switch (phase)
        {
            case 0:
                c.Check("same-floor graser resolves five hits and renders near the aim",
                    impacts.Count == 5 && impacts.All(ReachedAim) && visualEndpoints.Any(ReachedAim) && !spanningVisual, detail);
                break;
            case 1:
                c.Check(Baseline ? "dev sweeps near the lower aim and its mote spans the band seam"
                        : "cross-floor graser resolves five hits and renders in the receiving band",
                    Baseline ? impacts.Count == 5 && impacts.All(ReachedAim) && visualEndpoints.Any(ReachedAim) && spanningVisual
                        : impacts.Count == 5 && impacts.All(ReachedAim) && visualEndpoints.Any(ReachedAim) && !spanningVisual, detail);
                break;
            case 2:
                c.Check("off-center graser rays stop at the solid floor while open rays reach the lower band",
                    impacts.Count == 5 && impacts.Any(ReachedAim)
                    && impacts.Any(c => c.z >= 78 && c.z <= 83 && c.x != 64)
                    && visualEndpoints.Any(c => c.z >= 78 && c.z <= 83 && c.x != 64) && !spanningVisual, detail);
                break;
            default:
                c.Check("the outer graser sweep hits and renders at the vent while the center ray crosses",
                    impacts.Contains(SweepVent) && visualEndpoints.Contains(SweepVent)
                    && impacts.Contains(Aim) && !spanningVisual, detail);
                c.Check("the obstruction protects the target behind the graser sweep entry",
                    !impacts.Contains(ShieldedCell) && shieldedTarget.Spawned
                    && shieldedTarget.HitPoints == shieldedHitPoints, detail);
                break;
        }
        if (++phase == (Baseline ? 2 : 4))
            return done = true;
        impacts.Clear();
        visualEndpoints.Clear();
        spanningVisual = false;
        currentMote = null;
        frames = 0;
        return false;
    }

    private static void CheckBandEdge(Context c)
    {
        Type bandsType = AccessTools.TypeByName("AsAboveSoBelow.ABBands");
        object bands = AccessTools.Method(bandsType, "CompOf").Invoke(null, new object[] { c.Map });
        var trace = AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABBeamRay"), "Trace");
        var root = new IntVec3(64, 0, 58);
        object ray = trace.Invoke(null, new object[]
            { c.Map, bands, root, new Vector2(64.5f, 58.5f), new Vector2(64.5f, 63.5f), 0, 0, false, null });
        Type rayType = ray.GetType();
        IntVec3 hit = (IntVec3)AccessTools.Field(rayType, "hitCell").GetValue(ray);
        bool reached = (bool)AccessTools.Field(rayType, "reachedAim").GetValue(ray);
        c.Check("a sweep leaving the playable band clips at its boundary", !reached && hit == new IntVec3(64, 0, 61),
            new { hit = hit.ToString() });
    }

    private static void CheckReceivingWall(Context c)
    {
        var root = new IntVec3(64, 0, 86);
        var floor = new IntVec3(64, 0, 81);
        var receivingCell = new IntVec3(64, 0, 17);
        Type bandsType = AccessTools.TypeByName("AsAboveSoBelow.ABBands");
        object bands = AccessTools.Method(bandsType, "CompOf").Invoke(null, new object[] { c.Map });
        var trace = AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABBeamRay"), "Trace");
        object[] args = { c.Map, bands, root, new Vector2(64.5f, 86.5f), new Vector2(64.5f, 12.5f),
            0, 0, true, null };
        object before = trace.Invoke(null, args);
        Type rayType = before.GetType();
        var reachedAim = AccessTools.Field(rayType, "reachedAim");
        var hitCell = AccessTools.Field(rayType, "hitCell");
        c.Check("an open receiving entry admits the beam to its lower-floor aim",
            (bool)reachedAim.GetValue(before) && (IntVec3)hitCell.GetValue(before) == Aim);

        Thing vent = GenSpawn.Spawn(ThingMaker.MakeThing(c.Def<ThingDef>("Vent")), receivingCell, c.Map);
        try
        {
            c.Check("the beam fixture has an opening directly over an unroofed opaque vent",
                !receivingCell.CanBeSeenOverFast(c.Map) && receivingCell.GetRoof(c.Map) == null
                && c.Map.terrainGrid.TerrainAt(floor) == c.Def<TerrainDef>("AB_OpenAir"));
            object after = trace.Invoke(null, args);
            IntVec3 hit = (IntVec3)hitCell.GetValue(after);
            object terminal = AccessTools.Field(rayType, "terminal").GetValue(after);
            Type segmentType = terminal.GetType();
            var start = (Vector2)AccessTools.Field(segmentType, "Start").GetValue(terminal);
            var end = (Vector2)AccessTools.Field(segmentType, "End").GetValue(terminal);
            c.Check("a beam hits an obstruction in its first receiving cell",
                !(bool)reachedAim.GetValue(after) && hit == receivingCell && start == end,
                new { hit = hit.ToString(), start = start.ToString(), end = end.ToString() });
        }
        finally
        {
            vent.Destroy();
        }
    }

    private static void CheckSolverCache(Context c)
    {
        var weak = SolveOnTemporaryMaps(c);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        c.Check("the solver cache leaves temporary maps collectible",
            !weak.open.TryGetTarget(out _) && !weak.solid.TryGetTarget(out _));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (System.WeakReference<Map> open, System.WeakReference<Map> solid) SolveOnTemporaryMaps(Context c)
    {
        var root = new IntVec3(64, 0, 86);
        var floor = new IntVec3(64, 0, 81);
        var shaft = AccessTools.TypeByName("AsAboveSoBelow.ABShaft");
        var hits = AccessTools.Field(shaft, "cacheHits");
        Type bands = AccessTools.TypeByName("AsAboveSoBelow.ABBandMap");
        Map MakeMap(TerrainDef terrain)
        {
            var map = new Map { info = new MapInfo { Size = c.Map.Size }, uniqueID = c.Map.uniqueID };
            map.cellIndices = new CellIndices(map);
            map.edificeGrid = new EdificeGrid(map);
            map.terrainGrid = new TerrainGrid(map);
            map.terrainGrid.topGrid[map.cellIndices.CellToIndex(floor)] = terrain;
            var component = (MapComponent)Activator.CreateInstance(bands, map);
            map.components.Add(component);
            AccessTools.Method(bands, "Setup").Invoke(component, new object[] { 2, 62, 0 });
            return map;
        }

        Map open = MakeMap(c.Def<TerrainDef>("AB_OpenAir"));
        Map solid = MakeMap(c.Def<TerrainDef>("AB_RoofSurface"));
        int tick = Find.TickManager.TicksGame;
        bool traverses = CrossLevelSol.Solve(open, root, Aim, 25f).valid;
        int before = (int)hits.GetValue(null);
        bool repeated = CrossLevelSol.Solve(open, root, Aim, 25f).valid;
        bool cached = (int)hits.GetValue(null) == before + 1;
        bool solidResult = CrossLevelSol.Solve(solid, root, Aim, 25f).valid;
        bool openAgain = CrossLevelSol.Solve(open, root, Aim, 25f).valid;
        c.Check("equal grid indices and map IDs keep different same-tick shot answers",
            traverses && repeated && cached && !solidResult && openAgain && tick == Find.TickManager.TicksGame);

        // Move the band lookup's own current-map memo away from the temporary maps.
        AccessTools.Method(AccessTools.TypeByName("AsAboveSoBelow.ABBands"), "CompOf").Invoke(null, new object[] { c.Map });
        return (new System.WeakReference<Map>(open), new System.WeakReference<Map>(solid));
    }

    public override void Assert(Context c) => c.Check("graser comparisons completed", done);

    public override void Teardown(Context c)
    {
        harmony?.UnpatchAll(harmony.Id);
        CrossLevelFireShow.Daylight(false);
        active = null;
    }
}

public sealed class CrossLevelBeamSweepBaseline : CrossLevelBeamSweep
{
    protected override bool Baseline => true;
    public override string Id => "aasb.beam-graser-baseline";
}

public sealed class CrossLevelBeamSweepCandidate : CrossLevelBeamSweep
{
    protected override bool Baseline => false;
    public override string Id => "aasb.beam-graser-cross-floor";
}

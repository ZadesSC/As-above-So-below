using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow;

/// <summary>
/// Newer CE passes the ray's length as effectiveRange, which replaces verbProps.range when
/// above 0; verbProps may then be null. Moves that length into a copy of verbProps before the
/// cross-floor patch below, so it and CE read the ray's length from one place. Older CE has no
/// such argument, and this patch is not applied.
/// </summary>
[HarmonyPatch]
public static class Patch_CE_ProjectileRayCast_EffectiveRange
{
    private static bool Prepare()
    {
        ParameterInfo[] args = Patch_CE_ProjectileRayCast_ABCrossBand.TargetMethod()?.GetParameters();
        return args != null && args.Length > 11 && args[11].Name == "effectiveRange"
            && args[11].ParameterType == typeof(float);
    }

    private static MethodBase TargetMethod() => Patch_CE_ProjectileRayCast_ABCrossBand.TargetMethod();

    [HarmonyPriority(Priority.First)]
    private static void Prefix(Thing __0, ref VerbProperties __1, ref float __11)
    {
        if (!(__11 > 0f) || __0?.Map == null || ABBands.CompOf(__0.Map)?.Banded != true)
            return;
        __1 = __1 == null ? new VerbProperties()
            : (VerbProperties)Patch_CE_ProjectileRayCast_ABCrossBand.CloneProperties.Invoke(__1, null);
        __1.range = __11;
        __11 = 0f;
    }
}

[HarmonyPatch]
public static class Patch_CE_ProjectileRayCast_ABCrossBand
{
    internal static MethodBase TargetMethod()
    {
        Type projectile = ABCECompat.ProjectileCE;
        if (projectile == null)
            return null;
        foreach (MethodInfo method in AccessTools.GetDeclaredMethods(projectile))
        {
            if (method.Name != "RayCast")
                continue;
            ParameterInfo[] args = method.GetParameters();
            if (args.Length >= 10 && args[0].ParameterType == typeof(Thing)
                && args[1].ParameterType == typeof(VerbProperties) && args[2].ParameterType == typeof(Vector2)
                && args[3].ParameterType == typeof(float) && args[4].ParameterType == typeof(float)
                && args[5].ParameterType == typeof(float) && args[9].ParameterType == typeof(Thing))
                return method;
        }
        return null;
    }

    internal static readonly MethodInfo CloneProperties = AccessTools.Method(typeof(object), "MemberwiseClone");
    private static MethodInfo spawnBeam, impact, suppression, pawnsNearSegment, pawnsInRange, applySuppression;
    private static FieldInfo destination, lastPosition, landed, suppressionFactor, airborneSuppressionFactor;
    private static PropertyInfo exactPosition;
    private static bool terminalSeam;

    /// <summary>True when CE's sample loop carries the cross-floor hooks. Otherwise lasers
    /// fall back to the older single-leg clip.</summary>
    internal static bool integrated;

    [ThreadStatic]
    private static ABCERayPath active;
    [ThreadStatic]
    private static ABCERayPath spare;
    [ThreadStatic]
    private static Vector3 stashedEnd;
    [ThreadStatic]
    private static HashSet<Pawn> suppressed;

    internal struct State
    {
        public FloorImpact legacy;
        public ABCERayPath path;
    }

    internal struct FloorImpact
    {
        public Thing beam;
        public Vector3 start;
        public Vector3 end;
        public Vector3 muzzle;
        public IntVec3 cell;
    }

    [ThreadStatic]
    private static FloorImpact terminal;

    private static bool Prepare()
    {
        Type projectile = ABCECompat.ProjectileCE;
        if (projectile == null || ABCECompat.fIntendedTarget == null || TargetMethod() == null)
            return false;
        Type laser = AccessTools.TypeByName("CombatExtended.Lasers.LaserBeamCE");
        if (laser != null)
        {
            spawnBeam = AccessTools.Method(laser, "SpawnBeam", new[] { typeof(Vector3), typeof(Vector3) });
            impact = AccessTools.Method(laser, "Impact", new[] { typeof(Thing), typeof(Vector3) });
            ABCEBeamSegments.Resolve(projectile, AccessTools.TypeByName("CombatExtended.Lasers.LaserBeamDefCE"));
        }
        suppression = AccessTools.Method(projectile, "RayCastSuppression", new[] { typeof(IntVec3), typeof(IntVec3), typeof(Map) });
        applySuppression = AccessTools.Method(projectile, "ApplySuppression", new[] { typeof(Pawn), typeof(float) });
        Type closest = AccessTools.TypeByName("CombatExtended.Utilities.GenClosest");
        if (closest != null)
        {
            pawnsNearSegment = AccessTools.Method(closest, "PawnsNearSegment",
                new[] { typeof(IntVec3), typeof(IntVec3), typeof(Map), typeof(float), typeof(bool), typeof(bool) });
            pawnsInRange = AccessTools.Method(closest, "PawnsInRange", new[] { typeof(IntVec3), typeof(Map), typeof(float) });
        }
        Type props = AccessTools.TypeByName("CombatExtended.ProjectilePropertiesCE");
        if (props != null)
        {
            suppressionFactor = AccessTools.Field(props, "suppressionFactor");
            airborneSuppressionFactor = AccessTools.Field(props, "airborneSuppressionFactor");
        }
        destination = AccessTools.Field(projectile, "Destination");
        lastPosition = AccessTools.Field(projectile, "LastPos");
        landed = AccessTools.Field(projectile, "landed");
        exactPosition = AccessTools.Property(projectile, "ExactPosition");
        return true;
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> input, ILGenerator generator)
    {
        var code = new List<CodeInstruction>(ABCEForwardLeanBounds.ReplaceBoundsReads(input));
        integrated = false;
        terminalSeam = false;
        if (spawnBeam == null || impact == null || destination?.FieldType != typeof(Vector2)
            || lastPosition?.FieldType != typeof(Vector3) || landed?.FieldType != typeof(bool)
            || exactPosition?.PropertyType != typeof(Vector3) || !exactPosition.CanWrite)
            return code;

        try
        {
            List<CodeInstruction> hooked = Integrate(code, generator);
            if (hooked != null)
            {
                integrated = true;
                return hooked;
            }
        }
        catch (Exception e)
        {
            Log.Warning(ABLog.Tag + " CE ray loop hooks not applied: " + e.Message);
        }
        Log.Warning(ABLog.Tag + " CE's laser RayCast changed shape; cross-floor lasers use the single-floor clip.");

        MethodInfo destroy = AccessTools.Method(typeof(Thing), nameof(Thing.Destroy), new[] { typeof(DestroyMode) });
        int draw = code.FindLastIndex(i => i.Calls(spawnBeam));
        int finish = code.FindLastIndex(i => i.Calls(destroy));
        terminalSeam = draw >= 0 && finish > draw && code.FindAll(i => i.Calls(destroy)).Count == 1;
        if (terminalSeam)
        {
            code[draw].opcode = OpCodes.Call;
            code[draw].operand = AccessTools.Method(typeof(Patch_CE_ProjectileRayCast_ABCrossBand), nameof(DrawMiss));
            code[finish].opcode = OpCodes.Call;
            code[finish].operand = AccessTools.Method(typeof(Patch_CE_ProjectileRayCast_ABCrossBand), nameof(FinishMiss));
        }
        return code;
    }

    private static MethodInfo Hook(string name) => AccessTools.Method(typeof(Patch_CE_ProjectileRayCast_ABCrossBand), name);

    /// <summary>Hooks CE's sample loop, or returns null if its shape is not the one these
    /// hooks were written against. Every call keeps its place, so other patches on the
    /// loop (VMF reads the sampled cell after ThingsListAtFast) still find their anchors.</summary>
    private static List<CodeInstruction> Integrate(List<CodeInstruction> source, ILGenerator generator)
    {
        if (suppression == null || pawnsNearSegment == null || pawnsInRange == null || applySuppression == null
            || suppressionFactor?.FieldType != typeof(float) || airborneSuppressionFactor?.FieldType != typeof(float))
            return null;
        var code = new List<CodeInstruction>(source);
        MethodInfo getPoint = AccessTools.Method(typeof(Ray), nameof(Ray.GetPoint), new[] { typeof(float) });
        MethodInfo intersect = AccessTools.Method(typeof(Bounds), nameof(Bounds.IntersectRay),
            new[] { typeof(Ray), typeof(float).MakeByRefType() });
        MethodInfo leanBounds = AccessTools.Method(typeof(ABCEForwardLeanBounds), nameof(ABCEForwardLeanBounds.BoundsFor));
        MethodInfo destroy = AccessTools.Method(typeof(Thing), nameof(Thing.Destroy), new[] { typeof(DestroyMode) });

        List<int> Find(MethodInfo m)
        {
            var found = new List<int>();
            for (int i = 0; i < code.Count; i++)
                if (code[i].Calls(m))
                    found.Add(i);
            return found;
        }

        List<int> points = Find(getPoint), intersects = Find(intersect), bounds = Find(leanBounds),
            beams = Find(spawnBeam), suppressions = Find(suppression), impacts = Find(impact), destroys = Find(destroy);
        if (points.Count != 3 || intersects.Count != 1 || bounds.Count < 1 || beams.Count != 3
            || suppressions.Count != 3 || impacts.Count != 2 || destroys.Count != 1)
            return null;
        int last = beams[2];
        if (last < 3 || !code[last - 1].IsLdloc() || !code[last - 2].IsLdloc() || !code[last - 3].IsLdloc()
            || destroys[0] < last || intersects[0] < points[1] || points[0] > points[1])
            return null;
        int end = code[last - 1].LocalIndex();

        // Samples in the loop (not the barrel point) and the ray-box test.
        code[points[1]] = new CodeInstruction(OpCodes.Call, Hook(nameof(Sample))).MoveLabelsFrom(code[points[1]]).MoveBlocksFrom(code[points[1]]);
        code[points[2]] = new CodeInstruction(OpCodes.Call, Hook(nameof(Sample))).MoveLabelsFrom(code[points[2]]).MoveBlocksFrom(code[points[2]]);
        code[intersects[0]] = new CodeInstruction(OpCodes.Call, Hook(nameof(Intersect))).MoveLabelsFrom(code[intersects[0]]).MoveBlocksFrom(code[intersects[0]]);
        foreach (int i in bounds)
            code[i].operand = Hook(nameof(RayBounds));
        code[destroys[0]] = new CodeInstruction(OpCodes.Call, Hook(nameof(FinishPath))).MoveLabelsFrom(code[destroys[0]]).MoveBlocksFrom(code[destroys[0]]);

        // Insert from the back so earlier indices stay valid.
        var inserts = new List<(int at, CodeInstruction[] code, bool takeLabels)>();
        foreach (int i in beams)
            inserts.Add((i, new[]
            {
                new CodeInstruction(OpCodes.Call, Hook(nameof(StashEnd))),
                new CodeInstruction(OpCodes.Call, Hook(nameof(BeamStart))),
                new CodeInstruction(OpCodes.Call, Hook(nameof(StashedEnd)))
            }, false));
        foreach (int i in impacts)
            inserts.Add((i, new[] { new CodeInstruction(OpCodes.Call, Hook(nameof(ImpactMuzzle))) }, false));
        inserts.Add((last - 3, new[]
        {
            CodeInstruction.LoadLocal(end),
            new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Ldfld, landed),
            new CodeInstruction(OpCodes.Call, Hook(nameof(LoopEnd))),
            CodeInstruction.StoreLocal(end)
        }, true));
        foreach (int i in suppressions)
        {
            Label native = generator.DefineLabel(), done = generator.DefineLabel();
            if (i + 1 >= code.Count)
                return null;
            code[i + 1].labels.Add(done);
            code[i].labels.Add(native);
            inserts.Add((i, new[]
            {
                new CodeInstruction(OpCodes.Call, Hook(nameof(NativeSuppression))),
                new CodeInstruction(OpCodes.Brtrue, native),
                new CodeInstruction(OpCodes.Call, Hook(nameof(SuppressPath))),
                new CodeInstruction(OpCodes.Br, done)
            }, false));
        }
        inserts.Sort((a, b) => b.at.CompareTo(a.at));
        foreach (var (at, add, takeLabels) in inserts)
        {
            if (takeLabels)
            {
                add[0].MoveLabelsFrom(code[at]);
            }
            code.InsertRange(at, add);
        }
        return code;
    }

    private static Vector3 Sample(ref Ray ray, float distance)
    {
        ABCERayPath path = active;
        return path == null ? ray.GetPoint(distance) : path.Sample(ray.GetPoint(distance), distance);
    }

    private static Bounds RayBounds(Thing thing, Thing projectile)
    {
        ABCERayPath path = active;
        if (path != null)
            path.current = thing;
        return ABCEForwardLeanBounds.BoundsFor(thing, projectile);
    }

    private static bool Intersect(ref Bounds bounds, Ray ray, ref float distance)
    {
        ABCERayPath path = active;
        return path == null ? bounds.IntersectRay(ray, out distance) : path.Intersect(bounds, ref distance);
    }

    private static Vector3 LoopEnd(Vector3 end, bool landedNow)
    {
        ABCERayPath path = active;
        return path == null ? end : path.LoopEnd(end, landedNow);
    }

    private static void StashEnd(Vector3 end) => stashedEnd = end;

    private static Vector3 StashedEnd() => stashedEnd;

    private static Vector3 BeamStart(Vector3 muzzle)
    {
        ABCERayPath path = active;
        return path == null ? muzzle : path.VisualStart(muzzle, stashedEnd);
    }

    private static Vector3 ImpactMuzzle(Vector3 muzzle)
    {
        ABCERayPath path = active;
        return path == null ? muzzle : path.ImpactMuzzle(muzzle);
    }

    private static bool NativeSuppression() => active == null;

    /// <summary>CE's ray suppression along every floor the ray traversed: CE's own segment
    /// query on each floor's segment, keeping pawns on that floor, each suppressed once. Only
    /// the real muzzle gets CE's three-cell exemption.</summary>
    private static void SuppressPath(Thing beam, IntVec3 muzzleCell, IntVec3 end, Map map)
    {
        ABCERayPath path = active;
        try
        {
            object props = beam.def.projectile;
            if (path == null || !(suppressionFactor.DeclaringType.IsInstanceOfType(props))
                || (float)suppressionFactor.GetValue(props) <= 0f || (float)airborneSuppressionFactor.GetValue(props) <= 0f)
                return;
            map ??= beam.Map;
            int last = path.lastSpan;
            int first = Math.Min(path.muzzleSpan, last);
            IntVec3 muzzle = (path.muzzle + path.OffsetOf(path.muzzleSpan)).ToIntVec3();
            if (first == last && muzzle == end)
                return;
            ABBandMap bands = ABBands.CompOf(map);
            HashSet<Pawn> done = suppressed ??= new HashSet<Pawn>();
            done.Clear();
            var args = new object[2];
            for (int span = first; span <= last; span++)
            {
                IntVec3 from = span == path.muzzleSpan ? muzzle : path.CellAt(span, exit: false);
                IntVec3 to = span == last ? end : path.CellAt(span, exit: true);
                if (from == to && span != last)
                    continue;
                int floor = path.BandOfSpan(span);
                if (span == path.muzzleSpan)
                {
                    foreach (Pawn near in (IEnumerable<Pawn>)pawnsInRange.Invoke(null, new object[] { muzzle, map, 3f }))
                        done.Add(near);
                }
                var nearSegment = (IEnumerable<Thing>)pawnsNearSegment.Invoke(null, new object[] { from, to, map, 3f, false, true });
                foreach (Thing thing in nearSegment)
                {
                    if (!(thing is Pawn pawn) || !pawn.Spawned || bands.BandOf(pawn.Position) != floor || !done.Add(pawn))
                        continue;
                    args[0] = pawn;
                    args[1] = 1f;
                    applySuppression.Invoke(beam, args);
                }
            }
            done.Clear();
        }
        catch (Exception e)
        {
            Log.ErrorOnce(ABLog.Tag + " could not apply cross-floor CE ray suppression: " + e, 0x2D8CBD);
        }
    }

    /// <summary>CE ends a landed or spent ray with Destroy. A ray stopped by a closed floor
    /// impacts that floor once instead.</summary>
    private static void FinishPath(Thing beam, DestroyMode mode)
    {
        ABCERayPath path = active;
        if (path == null || path.beam != beam || !path.stopped || path.stopKind != ABCERayPath.FloorStop)
        {
            beam.Destroy(mode);
            return;
        }
        Vector3 end = path.stopEnd;
        exactPosition.SetValue(beam, end);
        beam.Position = path.stopCell;
        lastPosition.SetValue(beam, end);
        destination.SetValue(beam, new Vector2(end.x, end.z));
        landed.SetValue(beam, true);
        impact.Invoke(beam, new object[] { null, path.ImpactMuzzle(path.muzzle) });
    }

    private static void DrawMiss(Thing beam, Vector3 muzzle, Vector3 end)
    {
        if (terminal.beam == beam)
        {
            // The barrel offset can run past a floor on a close, steep shot.
            if ((muzzle - terminal.start).sqrMagnitude >= (terminal.end - terminal.start).sqrMagnitude)
                muzzle = terminal.start;
            terminal.muzzle = muzzle;
            end = terminal.end;
        }
        spawnBeam.Invoke(beam, new object[] { muzzle, end });
    }

    private static void FinishMiss(Thing beam, DestroyMode mode)
    {
        if (terminal.beam != beam)
        {
            beam.Destroy(mode);
            return;
        }
        exactPosition.SetValue(beam, terminal.end);
        beam.Position = terminal.cell;
        lastPosition.SetValue(beam, terminal.end);
        destination.SetValue(beam, new Vector2(terminal.end.x, terminal.end.z));
        landed.SetValue(beam, true);
        impact.Invoke(beam, new object[] { null, terminal.muzzle });
    }

    private static bool Prefix(Thing __instance, Thing __0, ref VerbProperties __1,
        ref Vector2 __2, ref float __3, ref float __4, ref float __5, Thing __9,
        out State __state)
    {
        __state = new State { legacy = terminal, path = active };
        terminal = default;
        active = null;
        if (__instance == null || __0 == null || !__0.Spawned || !ABCombatV2.Enabled)
            return true;

        ABCEFlight.MarkReturnRound(__instance, false);
        Map map = __0.Map;
        ABBandMap bands = ABBands.CompOf(map);
        if (bands == null || !bands.Banded)
            return true;

        LocalTargetInfo target = (LocalTargetInfo)ABCECompat.fIntendedTarget.GetValue(__instance);
        IntVec3 source = ABShaft.FloorCellAt(__2);
        if (!target.IsValid || !target.Cell.InBounds(map) || !source.InBounds(map)
            || bands.InGutter(target.Cell) || bands.InGutter(source))
            return true;
        int fromBand = bands.BandOf(source);
        int toBand = bands.BandOf(target.Cell);
        if (fromBand == toBand)
            return true;

        try
        {
            Verb verb = ABCombatV2.LaunchVerb(__0, __9);
            if (ABCombatV2.LaunchIsOverhead(__instance.def, verb, __1))
            {
                if (ABCECompat.TryRemap(__instance, map, bands, ref __2, ref __3, ref __4, ref __5,
                        0f, instant: true, verb, __1, out _))
                    ABCECompat.ceRayCastsRemapped++;
                return true;
            }

            if (integrated && spawnBeam.DeclaringType.IsInstanceOfType(__instance))
            {
                ABCERayPath path = spare ?? new ABCERayPath();
                spare = null;
                active = path;
                // A ray that never leaves the shooter's floor keeps the path, so CE's samples
                // stop at that floor's band edge instead of running into the next band.
                if (!path.Build(__instance, map, bands, fromBand, __1, __2, __3, __4, __5))
                    return true;
                if (ABCombatV2.TryCastingLine(verb, out _, out ABShotSolution solved)
                    && solved.exposedTarget && target == verb.CurrentTarget)
                    ABCEFlight.MarkReturnRound(__instance, true);
                ABCECompat.fIgnoreRoof?.SetValue(__instance, true);
                if (path.Spans > 1)
                    ABCECompat.ceOpeningEmergences++;
                ABCECompat.ceRayCastsRemapped++;
                return true;
            }

            int step = toBand > fromBand ? 1 : -1;
            double rise = Mathf.Sin(__3);
            double run = Mathf.Cos(__3);
            // Match CE's RayCast bearing, then keep its native raycast on the terminal leg.
            float rotation = Mathf.Deg2Rad * __4 + (float)(3.14159 / 2.0);
            Vector2 bearing = new Vector2(Mathf.Cos(rotation), Mathf.Sin(rotation));
            float remainingRange = __1.range;
            Vector2 entry = __2;
            double travelled = 0d;
            double entryDistance = 0d;
            float entryHeight = __5;
            IntVec3 previous = source;
            for (int band = fromBand; band != toBand; band += step)
            {
                float plane = (band - fromBand + (step > 0 ? 1 : 0)) * ABShaft.StoreyHeight;
                if (rise * step <= 0d)
                    return Stop(__instance);
                travelled = (plane - __5) / rise;
                if (travelled < 0d || travelled >= remainingRange)
                    return Stop(__instance);

                double horizontal = travelled * run;
                Vector2 meet = new Vector2((float)(__2.x + bearing.x * horizontal),
                    (float)(__2.y + bearing.y * horizontal + (band - fromBand) * bands.Slot));
                IntVec3 cell = ABShaft.FloorCellAt(meet);
                int floorBand = step > 0 ? band + 1 : band;
                if (!ABBeamRay.InBand(map, bands, cell, band))
                    return Stop(__instance);
                if (ABBeamRay.TryWall(map, bands, band, previous, cell, out IntVec3 wall) && wall != cell)
                {
                    // Let CE's collision routine resolve the wall before this floor.
                    Clip(ref __1, ref __2, ref __5, entry, entryHeight, travelled - entryDistance);
                    __instance.Position = previous;
                    return true;
                }
                if (!ABShaft.FloorOpen(map, bands, bands.Translate(cell, floorBand), floorBand))
                {
                    if (!terminalSeam || !spawnBeam.DeclaringType.IsInstanceOfType(__instance))
                        return Stop(__instance);
                    terminal = new FloorImpact
                    {
                        beam = __instance,
                        start = new Vector3(entry.x, entryHeight, entry.y),
                        end = new Vector3(meet.x, step < 0 ? 0f : ABShaft.StoreyHeight, meet.y),
                        cell = cell
                    };
                    Clip(ref __1, ref __2, ref __5, entry, entryHeight, travelled - entryDistance);
                    __instance.Position = previous;
                    return true;
                }
                if (wall == cell)
                {
                    Clip(ref __1, ref __2, ref __5, entry, entryHeight, travelled - entryDistance);
                    __instance.Position = previous;
                    return true;
                }
                entry = new Vector2(meet.x, meet.y + step * bands.Slot);
                entryDistance = travelled;
                entryHeight = step < 0 ? ABShaft.StoreyHeight : 0f;
                previous = bands.Translate(cell, band + step);
            }

            Clip(ref __1, ref __2, ref __5, entry, entryHeight,
                Math.Min(remainingRange - travelled, ABShaft.StoreyHeight / Math.Abs(rise)));
            __instance.Position = previous;
            if (ABCombatV2.TryCastingLine(verb, out _, out ABShotSolution shot)
                && shot.exposedTarget && target == verb.CurrentTarget)
                ABCEFlight.MarkReturnRound(__instance, true);
            ABCECompat.fIgnoreRoof?.SetValue(__instance, true);
            ABCECompat.ceOpeningEmergences++;
            ABCECompat.ceRayCastsRemapped++;
            return true;
        }
        catch (Exception e)
        {
            Log.ErrorOnce(ABLog.Tag + " could not trace a cross-floor CE ray: " + e, 0x2D8CBC);
            return Stop(__instance);
        }
    }

    private static void Clip(ref VerbProperties props, ref Vector2 origin, ref float height,
        Vector2 entry, float entryHeight, double distance)
    {
        props = (VerbProperties)CloneProperties.Invoke(props, null);
        props.range = (float)distance;
        origin = entry;
        height = entryHeight;
    }

    private static void Finalizer(State __state)
    {
        if (active != null && active != __state.path)
        {
            active.Reset();
            spare = active;
        }
        terminal = __state.legacy;
        active = __state.path;
    }

    private static bool Stop(Thing beam)
    {
        if (!beam.Destroyed)
            beam.Destroy(DestroyMode.Vanish);
        return false;
    }
}

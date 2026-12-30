using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;

namespace AsAboveSoBelow;

// Keep the caller's maker list and exclusion. Vanilla still decides whether an
// extender is active and provides both radii.
[HarmonyPatch(typeof(GravshipUtility), nameof(GravshipUtility.InsideFootprint))]
internal static class ABGravshipFootprint
{
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var position = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.Position));
        var distance = AccessTools.Method(typeof(IntVec3), nameof(IntVec3.InHorDistOf), new[] { typeof(IntVec3), typeof(float) });
        int start = code.FindIndex(i => i.Calls(position));
        int end = code.FindIndex(i => i.Calls(distance));
        if (start < 0 || end <= start) throw new InvalidOperationException("Missing gravship footprint radius check");

        // Leave the maker itself on the stack for the distance check.
        code[start].opcode = OpCodes.Nop;
        code[start].operand = null;
        code[end].operand = AccessTools.Method(typeof(ABGravshipFootprint), nameof(InRange));
        return code;
    }

    private static bool InRange(ref IntVec3 loc, Thing maker, float radius)
    {
        var bands = ABBands.CompOf(maker.Map);
        var center = maker.Position;
        if (bands == null || !bands.Banded) return loc.InHorDistOf(center, radius);
        if (bands.InGutter(loc) || !loc.InBounds(maker.Map)) return false;
        return TryCenter(maker, bands, bands.BandOf(loc), out center) && loc.InHorDistOf(center, radius);
    }

    internal static bool TryCenter(Thing maker, ABBandMap bands, int band, out IntVec3 center)
    {
        center = maker.Position;
        int target = band - bands.surfaceBand;
        int source = bands.LevelOf(center);
        if (target < 0 || source < 0 || Math.Abs(target - source) > 2) return false;
        if (source == target) return true;
        if (maker is Building_GravEngine ? source != 0 : maker.def != ThingDefOf.GravFieldExtender
            && !VGEGravship.ExtendsField(maker.def)) return false;
        center = bands.Translate(center, band);
        return true;
    }
}

// Rooftops support walking but omit the Walkable affordance. Supply it only
// for this query, so GenConstruct still checks changeability and other plans.
[HarmonyPatch(typeof(GenConstruct), nameof(GenConstruct.CanBuildOnTerrain))]
internal static class ABGravshipRooftop
{
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var original = AccessTools.Method(typeof(GridsUtility), nameof(GridsUtility.GetAffordances));
        foreach (var code in instructions)
        {
            if (code.Calls(original))
            {
                yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(code);
                yield return CodeInstruction.Call(typeof(ABGravshipRooftop), nameof(Affordances));
            }
            else yield return code;
        }
    }

    private static List<TerrainAffordanceDef> Affordances(IntVec3 cell, Map map, BuildableDef def)
    {
        var actual = cell.GetAffordances(map);
        if (def != TerrainDefOf.Substructure || !(ABBands.IsRooftop(cell.GetTerrain(map))
            || ABGravshipLanding.CheckingUpper && cell.GetTerrain(map) == ABDefOf.AB_OpenAir)
            || map.terrainGrid.FoundationAt(cell) != null) return actual;
        return new List<TerrainAffordanceDef>(actual) { TerrainAffordanceDefOf.Walkable };
    }
}


// RemoveFoundation reveals the stored terrain, which may be out of date: sync keeps a floor under
// its own ceiling when the roof below goes.
[HarmonyPatch(typeof(TerrainGrid), "DoTerrainChangedEffects")]
internal static class ABFoundationRemoval
{
    private static void Postfix(Map ___map, IntVec3 c, TerrainDef oldFoundation)
    {
        if (oldFoundation != null) ABSkySync.SyncCell(___map, c);
    }
}

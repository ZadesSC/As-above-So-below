using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;

namespace AsAboveSoBelow;

[HarmonyPatch]
internal static class ABGravshipDeckBoarding
{
    internal static bool Onboard(Building_GravEngine engine, IntVec3 cell)
    {
        if (engine.ValidSubstructureAt(cell))
            return true;
        if (ABMod.Settings?.experimentalGravshipDecks != true
            || ABBands.CompOf(engine.Map) is not { Banded: true } bands || bands.LevelOf(cell) <= 0 || bands.InGutter(cell)
            || !engine.ValidSubstructureAt(bands.Translate(cell, bands.surfaceBand)))
            return false;
        var layout = ABGravshipDeckTransfer.Departing;
        if (layout?.Engine != engine && ABGravshipDeckLayout.Inspect(engine, out layout) != null)
            return false;
        return layout != null && layout.Decks.TryGetValue(bands.LevelOf(cell), out var deck) && deck.Contains(cell);
    }

    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(GravshipUtility), "IsOnboardGravship_NewTemp");
        yield return AccessTools.Method(typeof(StageEndTrigger_RoleArrivedAndSpectatorsOnSubstructure), "ArrivedCheck");
        yield return AccessTools.Method(typeof(JobDriver_BoardOrLeaveGravship), "CheckFailedToBoardOrLeave");
        yield return AccessTools.Method(typeof(GravshipUtility), nameof(GravshipUtility.PreLaunchConfirmation));
        yield return AccessTools.Method(typeof(GravshipUtility), "ConsideredKidnapped");
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var getter = AccessTools.PropertyGetter(typeof(Building_GravEngine), nameof(Building_GravEngine.ValidSubstructure));
        var contains = AccessTools.Method(typeof(HashSet<IntVec3>), nameof(HashSet<IntVec3>.Contains));
        var original = AccessTools.Method(typeof(Building_GravEngine), nameof(Building_GravEngine.ValidSubstructureAt));
        var replacement = AccessTools.Method(typeof(ABGravshipDeckBoarding), nameof(Onboard));
        bool foundGetter = false;
        foreach (var instruction in instructions)
        {
            if (instruction.Calls(getter))
            {
                foundGetter = true;
                instruction.opcode = OpCodes.Nop;
                instruction.operand = null;
            }
            else if (instruction.Calls(original) || foundGetter && instruction.Calls(contains))
            {
                foundGetter = false;
                instruction.opcode = OpCodes.Call;
                instruction.operand = replacement;
            }
            yield return instruction;
        }
    }
}

[HarmonyPatch(typeof(GravshipUtility), nameof(GravshipUtility.PreLaunchConfirmation))]
internal static class ABGravshipDeckBuildingWarning
{
    // Supply the warning checks with deck cells without changing the live engine.
    private static Building_GravEngine WarningFootprint(Building_GravEngine engine)
    {
        if (ABGravshipDeckLayout.Inspect(engine, out var layout) != null || layout == null)
            return engine;
        var footprint = new Building_GravEngine { def = engine.def };
        footprint.AllConnectedSubstructure.UnionWith(engine.AllConnectedSubstructure);
        footprint.ValidSubstructure.UnionWith(engine.ValidSubstructure);
        foreach (var cells in layout.Decks.Values)
        {
            footprint.AllConnectedSubstructure.UnionWith(cells);
            footprint.ValidSubstructure.UnionWith(cells);
        }
        return footprint;
    }

    private static bool InsideFootprint(IntVec3 cell, Map map, List<Thing> makers, Thing excluded,
        Building_GravEngine footprint)
    {
        // The range providers are on the surface. Only project cells on a travelling deck.
        if (!footprint.Spawned && footprint.ValidSubstructureAt(cell))
        {
            var bands = ABBands.CompOf(map);
            cell = bands.Translate(cell, bands.surfaceBand);
        }
        return GravshipUtility.InsideFootprint(cell, map, makers, excluded);
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
    {
        var connected = AccessTools.PropertyGetter(typeof(Building_GravEngine), nameof(Building_GravEngine.AllConnectedSubstructure));
        var check = AccessTools.Method(typeof(Building_GravEngine), nameof(Building_GravEngine.OnValidSubstructure));
        var inside = AccessTools.Method(typeof(GravshipUtility), nameof(GravshipUtility.InsideFootprint));
        var footprint = generator.DeclareLocal(typeof(Building_GravEngine));
        return new CodeMatcher(instructions)
            .MatchStartForward(new CodeMatch(i => i.Calls(connected)))
            .ThrowIfInvalid("Missing gravship warning footprint")
            .InsertAndAdvance(CodeInstruction.Call(typeof(ABGravshipDeckBuildingWarning), nameof(WarningFootprint)),
                new CodeInstruction(OpCodes.Dup), new CodeInstruction(OpCodes.Stloc, footprint))
            .MatchStartForward(new CodeMatch(i => i.IsLdarg(0)), new CodeMatch(i => i.IsLdloc()), new CodeMatch(i => i.Calls(check)))
            .ThrowIfInvalid("Missing gravship building warning check")
            .SetInstruction(new CodeInstruction(OpCodes.Ldloc, footprint))
            .MatchStartForward(new CodeMatch(i => i.Calls(inside)))
            .ThrowIfInvalid("Missing gravship range warning check")
            .InsertAndAdvance(new CodeInstruction(OpCodes.Ldloc, footprint))
            .SetInstruction(CodeInstruction.Call(typeof(ABGravshipDeckBuildingWarning), nameof(InsideFootprint)))
            .InstructionEnumeration();
    }
}

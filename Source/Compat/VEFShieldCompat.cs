using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow;

/// <summary>Vanilla Expanded Framework's shield generators don't use vanilla's shield code. They scan
/// the map cells around them, so shells over other floors need adding. As without floors, a shell's
/// height doesn't matter.</summary>
[HarmonyPatch]
internal static class Patch_VEF_ShieldField_ABOtherFloors
{
    internal static readonly Type Shield = AccessTools.TypeByName("VEF.Apparels.CompShieldField");
    private static readonly MethodInfo host = Shield == null ? null : AccessTools.PropertyGetter(Shield, "HostThing");
    private static readonly MethodInfo radius = Shield == null ? null : AccessTools.PropertyGetter(Shield, "ShieldRadius");
    private static readonly FieldInfo covered = Shield == null ? null : AccessTools.Field(Shield, "coveredCells");

    private static MethodBase TargetMethod() =>
        Shield == null ? null : AccessTools.DeclaredMethod(Shield, "GetThingsInAreas");

    private static bool Prepare() => TargetMethod() != null && host != null && radius != null && covered != null;

    private static void Postfix(ThingComp __instance, (HashSet<Thing> inside, List<Thing> projectiles) __result)
    {
        var thing = (Thing)host.Invoke(__instance, null);
        Map map = thing?.MapHeld;
        if (map == null || ABBands.CompOf(map) is not { Banded: true } bands
            || covered.GetValue(__instance) is not HashSet<IntVec3> cells)
        {
            return;
        }

        int shieldBand = bands.BandOf(thing.PositionHeld);
        // The circle can reach the next floor's rows.
        __result.projectiles.RemoveAll(p => bands.BandOf(p.Position) != shieldBand);

        Vector3 center = GenThing.TrueCenter(thing).Yto0();
        float reach = (float)radius.Invoke(__instance, null);
        foreach (Thing p in map.listerThings.ThingsInGroup(ThingRequestGroup.Projectile))
        {
            int floors = bands.BandOf(p.Position) - shieldBand;
            if (floors == 0 || !ABMortarFlight.IsInFlight(p))
            {
                continue;
            }

            var shell = (Projectile)p;
            var offset = new Vector3(0f, 0f, floors * bands.Slot);
            if (((GenThing.TrueCenter(p) - offset).Yto0() - center).magnitude <= reach
                && !Inside(ABVanillaFlight.OriginRef(shell).ToIntVec3())
                // VEF fills its own list of things inside only when it found a projectile itself.
                && !(shell.Launcher is { Spawned: true } launcher && launcher.OccupiedRect().Cells.Any(Inside)))
            {
                __result.projectiles.Add(p);
            }
        }

        bool Inside(IntVec3 cell) => cells.Contains(bands.Translate(cell, shieldBand));
    }
}

/// <summary>A shell these shields absorb goes off where they caught it.</summary>
[HarmonyPatch]
internal static class Patch_VEF_ShieldField_ABAbsorb
{
    internal static bool Absorbing { get; private set; }

    private static MethodBase TargetMethod() => Patch_VEF_ShieldField_ABOtherFloors.Shield == null ? null
        : AccessTools.DeclaredMethod(Patch_VEF_ShieldField_ABOtherFloors.Shield, "EnergyShieldTick");

    private static bool Prepare() => TargetMethod() != null;

    private static void Prefix() => Absorbing = true;

    private static void Finalizer() => Absorbing = false;
}

/// <summary>Combat Extended checks its projectiles against these shields itself, as spheres.</summary>
[HarmonyPatch]
internal static class Patch_CE_VEFShield_ABOtherFloors
{
    private static MethodBase TargetMethod()
    {
        Type patch = AccessTools.TypeByName("CombatExtended.Compatibility.VanillaExpandedFramework");
        return patch == null ? null : AccessTools.DeclaredMethod(patch, "CheckIntercept");
    }

    private static bool Prepare() => TargetMethod() != null;

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator il)
    {
        var code = instructions.ToList();
        MethodInfo host = AccessTools.PropertyGetter(Patch_VEF_ShieldField_ABOtherFloors.Shield, "HostThing");
        MethodInfo center = AccessTools.Method(typeof(IntVec3), nameof(IntVec3.ToVector3ShiftedWithAltitude), new[] { typeof(float) });
        int hostAt = code.FindIndex(i => i.Calls(host));
        int centerAt = code.FindIndex(i => i.Calls(center));
        if (hostAt < 0 || centerAt <= hostAt)
        {
            Log.Warning(ABLog.Tag + " CE's check for Vanilla Expanded shields was not recognized.");
            return code;
        }

        LocalBuilder shield = il.DeclareLocal(typeof(Thing));
        code.InsertRange(centerAt + 1, new[]
        {
            new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Ldloc, shield),
            CodeInstruction.Call(typeof(Patch_CE_CheckIntercept_ABHighShield), nameof(Patch_CE_CheckIntercept_ABHighShield.OnShellFloor))
        });
        code.InsertRange(hostAt + 1, new[] { new CodeInstruction(OpCodes.Dup), new CodeInstruction(OpCodes.Stloc, shield) });
        return code;
    }
}

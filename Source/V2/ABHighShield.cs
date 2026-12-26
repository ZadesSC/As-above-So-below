using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow;

internal static class ABHighShield
{
    private enum Geometry { Native, Miss, Hit }

    // Descent supplies an already-tested vertical segment to vanilla's shield handling.
    [ThreadStatic] private static Projectile descendingShell;
    [ThreadStatic] private static CompProjectileInterceptor descendingShield;

    private static readonly Action<Projectile, Thing, bool> Impact =
        AccessTools.MethodDelegate<Action<Projectile, Thing, bool>>(
            AccessTools.Method(typeof(Projectile), "Impact"), virtualCall: true);

    private static float SectionRadiusSquared(float radius, int floors)
    {
        float height = floors * ABShaft.StoreyHeight;
        return radius * radius - height * height;
    }

    internal static float SectionRadius(float radius, int floors) =>
        Mathf.Sqrt(Mathf.Max(0f, SectionRadiusSquared(radius, floors)));

    internal static bool IsHigh(Thing thing) => thing.def == ThingDefOf.ShieldGeneratorMortar;

    private static Geometry CheckGeometry(CompProjectileInterceptor shield, Projectile shell,
        ref Vector3 from, ref Vector3 to)
    {
        if (!shell.def.projectile.flyOverhead)
            return Geometry.Native;
        if (shell == descendingShell && shield == descendingShield)
            return Geometry.Hit;

        bool high = IsHigh(shield.parent);
        int target = -1;
        if (!high && !ABMortarFlight.TryGetTargetBand(shell, out target))
            return Geometry.Native;

        Map map = shell.Map;
        ABBandMap bands = ABBands.CompOf(map);
        if (bands?.Banded != true)
            return Geometry.Native;

        int shieldBand = bands.BandOf(shield.parent.Position);
        if (!high)
        {
            if (shieldBand == bands.bandCount - 1)
                return Geometry.Native;
            if (shieldBand != target)
                return Geometry.Miss;
            float offset = (shieldBand - (bands.bandCount - 1)) * bands.Slot;
            from.z += offset;
            to.z += offset;
            return Geometry.Native;
        }

        IntVec3 start = from.ToIntVec3();
        IntVec3 end = to.ToIntVec3();
        int flightBand = bands.BandOf(start);
        if (flightBand != bands.BandOf(end) || bands.InGutter(start) || bands.InGutter(end)
            || flightBand < shieldBand)
            return Geometry.Miss;
        if (flightBand == shieldBand)
            return Geometry.Native;

        float radiusSquared = SectionRadiusSquared(shield.Props.radius, flightBand - shieldBand);
        if (radiusSquared < 0f)
            return Geometry.Miss;

        float rows = (flightBand - shieldBand) * bands.Slot;
        Vector3 center = shield.parent.Position.ToVector3Shifted();
        Vector2 start2 = new(from.x, from.z - rows);
        Vector2 end2 = new(to.x, to.z - rows);
        Vector2 center2 = new(center.x, center.z);
        // Keep distant shots out of the more expensive outline test.
        float reach = Mathf.Abs(end2.x - start2.x) + Mathf.Abs(end2.y - start2.y);
        float maxDistance = shield.Props.radius + reach;
        if ((end2 - center2).sqrMagnitude > maxDistance * maxDistance)
            return Geometry.Miss;
        if (!shield.Props.interceptOutgoingProjectiles && (start2 - center2).sqrMagnitude <= radiusSquared)
            return Geometry.Miss;
        if (!GenGeo.IntersectLineCircleOutline(center2, Mathf.Sqrt(radiusSquared), start2, end2))
            return Geometry.Miss;

        // Vanilla uses the start for the cone angle and the end for the effect's cell.
        from.z -= rows;
        return Geometry.Hit;
    }

    internal static bool InterceptDescent(Projectile shell, ABBandMap bands, IntVec3 cell, int band)
    {
        if (bands.InGutter(cell))
            return false;

        var interceptors = shell.Map.listerThings.ThingsInGroup(ThingRequestGroup.ProjectileInterceptor);
        if (interceptors.Count == 0)
            return false;

        Vector3 point = ABVanillaFlight.DestinationRef(shell);
        // Destination is still in the top band's coordinates during descent.
        point.z += (band - bands.BandOf(point.ToIntVec3())) * bands.Slot;
        for (int i = 0; i < interceptors.Count; i++)
        {
            Thing thing = interceptors[i];
            if (!IsHigh(thing))
                continue;
            int floors = band - bands.BandOf(thing.Position);
            if (floors <= 0)
                continue;
            var shield = thing.TryGetComp<CompProjectileInterceptor>();
            float lowerRadiusSquared = SectionRadiusSquared(shield.Props.radius, floors - 1);
            if (lowerRadiusSquared < 0f)
                continue;
            Vector3 local = point;
            local.z -= floors * bands.Slot;
            Vector3 center = thing.Position.ToVector3Shifted();
            float distanceSquared = (local - center).Yto0().sqrMagnitude;
            if (distanceSquared > lowerRadiusSquared
                || distanceSquared <= SectionRadiusSquared(shield.Props.radius, floors))
                continue;

            bool intercepted;
            Projectile previousShell = descendingShell;
            CompProjectileInterceptor previousShield = descendingShield;
            descendingShell = shell;
            descendingShield = shield;
            try
            {
                intercepted = shield.CheckIntercept(shell, local, point);
            }
            finally
            {
                descendingShell = previousShell;
                descendingShield = previousShield;
            }
            if (intercepted)
            {
                ABMortarFlight.Translate(shell, (band - bands.BandOf(shell.Position)) * bands.Slot);
                Impact(shell, null, true);
                return true;
            }
        }
        return false;
    }

    [HarmonyPatch(typeof(CompProjectileInterceptor), nameof(CompProjectileInterceptor.CheckIntercept))]
    private static class UseNativeIntercept
    {
        // Vanilla impacts an intercepted shell in the cell it held before this step.
        // Other air shields stop it in that cell on their own floor.
        private static void Postfix(CompProjectileInterceptor __instance, Projectile projectile, bool __result)
        {
            if (!__result || IsHigh(__instance.parent) || !ABMortarFlight.IsInFlight(projectile))
                return;
            ABBandMap bands = ABBands.CompOf(projectile.Map);
            int floors = bands.BandOf(__instance.parent.Position) - bands.BandOf(projectile.Position);
            if (floors != 0)
            {
                IntVec3 cell = projectile.Position;
                ABMortarFlight.Translate(projectile, floors * bands.Slot);
                projectile.Position = cell + IntVec3.North * (floors * bands.Slot);
            }
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator il)
        {
            var code = instructions.ToList();
            int active = code.FindIndex(i => i.Calls(AccessTools.PropertyGetter(typeof(CompProjectileInterceptor), "Active"))) - 1;
            int outgoing = code.FindIndex(i => i.LoadsField(AccessTools.Field(typeof(CompProperties_ProjectileInterceptor),
                nameof(CompProperties_ProjectileInterceptor.interceptOutgoingProjectiles)))) - 2;
            int outline = code.FindIndex(i => i.Calls(AccessTools.Method(typeof(GenGeo), nameof(GenGeo.IntersectLineCircleOutline))));
            if (active < 0 || outgoing <= active || outline <= outgoing
                || code[active].opcode != OpCodes.Ldarg_0 || code[outgoing].opcode != OpCodes.Ldarg_0
                || (code[outline + 1].opcode != OpCodes.Brtrue && code[outline + 1].opcode != OpCodes.Brtrue_S)
                || code[outline + 1].operand is not Label effects)
                throw new InvalidOperationException("Cannot locate vanilla shield eligibility and effect handling.");

            var geometry = il.DeclareLocal(typeof(Geometry));
            Label eligibility = il.DefineLabel();
            code[active].labels.Add(eligibility);
            var geometryStart = new CodeInstruction(OpCodes.Ldloc, geometry);
            geometryStart.labels.AddRange(code[outgoing].labels);
            code[outgoing].labels.Clear();
            code.InsertRange(outgoing, new[]
            {
                geometryStart,
                new CodeInstruction(OpCodes.Ldc_I4, (int)Geometry.Hit),
                new CodeInstruction(OpCodes.Beq, effects)
            });

            Label native = il.DefineLabel();
            code[0].labels.Add(native);
            code.InsertRange(0, new[]
            {
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldarg_1),
                new CodeInstruction(OpCodes.Ldarga_S, (byte)2),
                new CodeInstruction(OpCodes.Ldarga_S, (byte)3),
                CodeInstruction.Call(typeof(ABHighShield), nameof(CheckGeometry)),
                new CodeInstruction(OpCodes.Stloc, geometry),
                new CodeInstruction(OpCodes.Ldloc, geometry),
                new CodeInstruction(OpCodes.Brfalse, native),
                new CodeInstruction(OpCodes.Ldloc, geometry),
                new CodeInstruction(OpCodes.Ldc_I4, (int)Geometry.Hit),
                new CodeInstruction(OpCodes.Beq, eligibility),
                new CodeInstruction(OpCodes.Ldc_I4_0),
                new CodeInstruction(OpCodes.Ret)
            });
            return code;
        }
    }
}

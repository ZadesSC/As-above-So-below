using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    [HarmonyPatch]
    internal static class Patch_VPEFrostRay_ABDamagePath
    {
        private static readonly MethodInfo NativePoints = AccessTools.Method(typeof(ShootLine), nameof(ShootLine.Points));

        private static MethodInfo TargetMethod()
        {
            Type type = AccessTools.TypeByName("VanillaPsycastsExpanded.Projectile_FrostRay");
            return type == null ? null : AccessTools.DeclaredMethod(type, "Tick", Type.EmptyTypes);
        }

        private static bool Prepare() => TargetMethod()?.ReturnType == typeof(void) && NativePoints != null;

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> code = instructions.ToList();
            int points = Patch_VEFAbility_ABCrossBand.UniqueCall(code, NativePoints);
            if (points > 0 && code[points - 1].opcode == OpCodes.Ldflda
                && code[points - 1].operand is FieldInfo field && field.FieldType == typeof(ShootLine)
                && code[points].labels.Count == 0 && code[points].blocks.Count == 0)
            {
                code[points] = CodeInstruction.Call(typeof(Patch_VPEFrostRay_ABDamagePath), nameof(DamageCells));
                code.Insert(points, new CodeInstruction(OpCodes.Ldarg_0));
            }
            return code;
        }

        private static IEnumerable<IntVec3> DamageCells(ref ShootLine line, Projectile projectile)
        {
            Map map = projectile.Map;
            ABBandMap bands = ABBands.CompOf(map);
            if (bands == null || !bands.Banded
                || !ABVanillaFlight.TryGetPlan(projectile, out var flight) || flight.next == 0)
            {
                return line.Points();
            }

            // Flight translates its origin after each crossing. Restore the actual muzzle
            // in the captured line so VPE's own source-cell exclusion still has meaning.
            int stride = flight.dir * bands.Slot;
            IntVec3 tip = line.Dest;
            var source = new IntVec3(line.Source.x, line.Source.y, line.Source.z - flight.next * stride);
            line = new ShootLine(source, tip);
            return FloorSegments(projectile, bands, flight, source, tip, stride);
        }

        private static IEnumerable<IntVec3> FloorSegments(Projectile projectile, ABBandMap bands,
            ABVanillaFlight.FlightPlan flight, IntVec3 source, IntVec3 tip, int stride)
        {
            Map map = projectile.Map;
            IntVec3 start = source;
            for (int leg = 0; leg <= flight.next; leg++)
            {
                bool current = leg == flight.next;
                IntVec3 end = tip;
                if (!current)
                {
                    Vector3 crossing = ABVanillaFlight.PositionAt(projectile, flight.fractions[leg]);
                    crossing.z -= (flight.next - leg) * stride;
                    end = crossing.ToIntVec3();
                }

                int band = bands.BandOf(start);
                foreach (IntVec3 cell in new ShootLine(start, end).Points())
                {
                    if (ABBeamRay.InBand(map, bands, cell, band))
                    {
                        yield return cell;
                    }
                }
                start = new IntVec3(end.x, end.y, end.z + stride);
            }
        }
    }
}

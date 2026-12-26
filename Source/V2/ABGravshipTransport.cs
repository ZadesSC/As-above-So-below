using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow;

internal static class ABGravshipTransport
{
    // Only ship-local coordinates carry a level. Odyssey rotates x/z and
    // scribes all three components, including dictionary keys.
    internal static IntVec3 Pack(IntVec3 cell, IntVec3 origin, Map map)
    {
        var bands = ABBands.CompOf(map);
        if (bands?.Banded != true) return cell - origin;
        var local = bands.Translate(cell, bands.BandOf(origin)) - origin;
        local.y = bands.LevelOf(cell);
        return local;
    }

    // Keep the rotated caches independent of the destination's slot height.
    internal static IntVec3 Unpack(IntVec3 root, IntVec3 local, Map map)
    {
        if (local.y == 0) return root + local;
        var bands = ABBands.CompOf(map);
        return new IntVec3(root.x + local.x, 0, root.z + local.z + local.y * bands.Slot);
    }

    [HarmonyPatch]
    private static class Coordinates
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(Gravship), "CopyCellContents");
            yield return AccessTools.Method(typeof(Gravship), "TransferZones");
            yield return AccessTools.Method(typeof(Gravship), "CopyAreas");

            var placement = typeof(GravshipPlacementUtility);
            yield return AccessTools.Method(placement, "SpawnTerrain", new[] { typeof(Map), typeof(IntVec3),
                typeof(Dictionary<IntVec3, TerrainDef>), typeof(bool) });
            yield return AccessTools.Method(placement, "SpawnTerrain", new[] { typeof(Gravship), typeof(Map), typeof(IntVec3) });
            foreach (string name in new[] { "SpawnGas", "SpawnNonPawnThings", "SpawnPawns", "SpawnRoofs",
                "CopyDesignations", "CopyAreasIntoMap", nameof(GravshipPlacementUtility.ApplyTemperatureVacuumFromBase) })
                yield return AccessTools.Method(placement, name);
            yield return AccessTools.Method(typeof(MoveableArea_Allowed), nameof(MoveableArea_Allowed.TryCreateArea));
            yield return AccessTools.Method(typeof(MoveableStockpile), nameof(MoveableStockpile.TryCreateStockpile));
            yield return AccessTools.Method(typeof(MoveableGrowZone), nameof(MoveableGrowZone.TryCreateGrowZone));
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            bool packing = original.DeclaringType == typeof(Gravship);
            var op = AccessTools.Method(typeof(IntVec3), packing ? "op_Subtraction" : "op_Addition",
                new[] { typeof(IntVec3), typeof(IntVec3) });
            var map = original.GetParameters().Single(p => p.ParameterType == typeof(Map)
                || p.ParameterType == typeof(AreaManager) || p.ParameterType == typeof(ZoneManager));
            int count = 0;
            foreach (var code in instructions)
            {
                if (!code.Calls(op))
                {
                    yield return code;
                    continue;
                }

                count++;
                yield return CodeInstruction.LoadArgument(map.Position + (original.IsStatic ? 0 : 1)).MoveLabelsFrom(code);
                if (map.ParameterType != typeof(Map))
                    yield return CodeInstruction.LoadField(map.ParameterType, "map");
                yield return CodeInstruction.Call(typeof(ABGravshipTransport), packing ? nameof(Pack) : nameof(Unpack));
            }
            int expected = original.Name switch
            {
                "CopyCellContents" or "CopyAreas" => 3,
                "TransferZones" => 2,
                "CopyAreasIntoMap" => 5,
                _ => 1
            };
            if (count != expected) throw new InvalidOperationException($"Unexpected gravship offsets in {original}: {count}");
        }
    }

    // Departure bypasses both RemoveFoundation and SetRoof. Once everything is gone, derive
    // each cell the ship left and the one above it again.
    [HarmonyPatch(typeof(GravshipUtility), nameof(GravshipUtility.GenerateGravship))]
    private static class Departure
    {
        private static void Prefix(Building_GravEngine engine, out Map __state) => __state = engine.Map;

        private static void Postfix(Map __state, Gravship __result)
        {
            var bands = ABBands.CompOf(__state);
            if (__result == null || bands?.Banded != true) return;
            var root = bands.Translate(__result.originalPosition, bands.surfaceBand);
            foreach (var local in __result.Foundations.Keys)
            {
                var cell = Unpack(root, local, __state);
                ABSkySync.SyncCell(__state, cell);
                ABSkySync.SyncAbove(__state, cell);
            }
        }
    }

    // Only the native rectangle builder needs a distinct planar footprint.
    [HarmonyPatch(typeof(Gravship), "UpdateBoundingBoxes")]
    private static class Outline
    {
        private static void Prefix(ref HashSet<IntVec3> occupiedCells)
        {
            if (occupiedCells.Any(c => c.y != 0))
                occupiedCells = occupiedCells.Select(c => new IntVec3(c.x, 0, c.z)).ToHashSet();
        }
    }

    // Landing jumps to its marker. Takeoff pans directly to the capture center,
    // so the camera clamp must already be on the engine's floor.
    [HarmonyPatch(typeof(WorldComponent_GravshipController), nameof(WorldComponent_GravshipController.InitiateTakeoff))]
    private static class TakeoffView
    {
        private static void Prefix(Building_GravEngine engine)
        {
            var map = engine.Map;
            var bands = ABBands.CompOf(map);
            if (bands?.Banded != true) return;
            int band = bands.BandOf(engine.Position);
            if (band != ABBandView.CurrentBand(map))
                ABBandView.SetBand(map, band);
        }
    }

    [HarmonyPatch]
    private static class CaptureBounds
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Constructor(typeof(Gravship), new[] { typeof(Building_GravEngine) });
            yield return AccessTools.Method(typeof(GravshipCapturer), nameof(GravshipCapturer.BeginGravshipRender));
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var bounds = AccessTools.Method(typeof(CellRect), nameof(CellRect.FromCellList));
            var code = instructions.ToList();
            int i = code.FindIndex(c => c.Calls(bounds));
            if (i < 0) throw new InvalidOperationException("Missing gravship capture bounds");
            code.Insert(i, new CodeInstruction(OpCodes.Ldarg_1).MoveLabelsFrom(code[i]));
            code.Insert(i + 1, new CodeInstruction(original.IsConstructor ? OpCodes.Ldnull : OpCodes.Ldarg_0));
            code[i + 2] = CodeInstruction.Call(typeof(CaptureBounds), nameof(ProjectedBounds));
            return code;
        }

        private static CellRect ProjectedBounds(IEnumerable<IntVec3> cells, Building_GravEngine engine,
            GravshipCapturer capturer)
        {
            var bands = ABBands.CompOf(engine.Map);
            if (bands?.Banded != true) return CellRect.FromCellList(cells);
            int band = bands.BandOf(engine.Position);
            if (capturer != null && Pending.TryGetValue(capturer, out var pending))
                return pending.NextBounds();

            var bounds = CellRect.FromCellList(cells.Select(c => bands.Translate(c, band)));
            if (capturer == null) return bounds;
            var decks = cells.GroupBy(bands.BandOf).OrderBy(g => g.Key).ToArray();
            if (decks.Length == 1) return bounds;
            var stack = new StackImage(bounds, decks, bands, band);
            Pending.Add(capturer, stack);
            return stack.NextBounds();
        }
    }

    private static readonly ConditionalWeakTable<GravshipCapturer, StackImage> Pending = new();

    [HarmonyPatch]
    private static class FleetReadableCapture
    {
        private static bool Prepare()
        {
            if (ModLister.GetActiveModWithIdentifier("asunib.GravshipFleet", ignorePostfix: true) == null)
                return false;
            if (TargetMethod() != null) return true;
            Log.Warning(ABLog.Tag + " Could not find Gravship Fleet's CapturePipeline.Route. "
                + "Multi-deck takeoff images may be unreadable.");
            return false;
        }

        private static MethodBase TargetMethod() =>
            AccessTools.TypeByName("GravshipFleet.CapturePipeline")?.GetMethod("Route",
                BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(GravshipCapturer) }, null);

        // Leave vanilla's camera callback intact when Overlay needs CPU-readable pixels.
        private static bool Prefix(GravshipCapturer __0) =>
            __0 == null || !Pending.TryGetValue(__0, out _);
    }

    private sealed class StackImage
    {
        private readonly CellRect bounds, padded;
        private readonly int[] offsets;
        private readonly int[,] top;
        private int pass;
        private Color32[] pixels;
        private int width, height;

        internal StackImage(CellRect bounds, IGrouping<int, IntVec3>[] decks, ABBandMap bands, int engineBand)
        {
            this.bounds = bounds;
            // BeginGravshipRender adds one cell on all sides after projection.
            padded = bounds.ExpandedBy(1);
            offsets = decks.Select(g => (g.Key - engineBand) * bands.Slot).ToArray();
            top = new int[padded.Width, padded.Height];
            for (int i = 0; i < decks.Length; i++)
                foreach (var cell in decks[i])
                    top[cell.x - padded.minX, cell.z - offsets[i] - padded.minZ] = i + 1;
        }

        internal CellRect NextBounds() => bounds.MovedBy(0, offsets[pass++]);

        internal bool Overlay(Capture image)
        {
            var texture = image.capture.Texture;
            var deck = texture.GetPixels32();
            int w = texture.width, h = texture.height;
            if (pixels != null)
            {
                // Choose by occupied column, even when a sprite on a neighbouring
                // deck spills over its edge. Preserve native masked hull fringes.
                // Screen size can change between camera passes.
                bool resized = width != w || height != h;
                for (int y = 0; y < h; y++)
                {
                    int row = (2 * y + 1) * padded.Height / (2 * h);
                    for (int x = 0; x < w; x++)
                    {
                        int owner = top[(2 * x + 1) * padded.Width / (2 * w), row];
                        int index = y * w + x;
                        if (owner == pass || (owner == 0 && deck[index].a != 0)) continue;
                        deck[index] = pixels[resized ? (y * height / h) * width + x * width / w : index];
                    }
                }
            }
            if (pass == offsets.Length)
            {
                texture.SetPixels32(deck);
                texture.Apply();
                image.captureBounds = padded;
                image.captureCenter = image.captureBounds.CenterVector3;
                GravshipCapturer.GravshipCaptureBounds = image.captureBounds;
                return true;
            }
            pixels = deck;
            width = w;
            height = h;
            image.capture.Dispose();
            return false;
        }
    }

    // Each camera pass uses Odyssey's own mask and chroma key. Hold its
    // completion callback until the topmost occupied band has rendered.
    [HarmonyPatch(typeof(GravshipCapturer), nameof(GravshipCapturer.Update))]
    private static class Compose
    {
        private static bool Prefix(GravshipCapturer __instance, ref int ___framesToWait,
            Capture ___captureInProgress, Action<Capture> ___onComplete)
        {
            if (___framesToWait != 0 || !Pending.TryGetValue(__instance, out var stack)) return true;
            if (stack.Overlay(___captureInProgress))
            {
                Pending.Remove(__instance);
                return true;
            }
            ___framesToWait = -1;
            __instance.BeginGravshipRender(___captureInProgress.engine, ___onComplete);
            return false;
        }
    }
}

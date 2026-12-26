using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace AsAboveSoBelow
{
    /// <summary>
    /// What happens to pawns when the cell under them stops being ground. Over open air or Space they
    /// fall to the first solid floor below and are hurt. On a bare wall top they are moved to a
    /// neighbouring cell.
    /// </summary>
    internal static class ABFalling
    {
        /// <summary>Damage per floor fallen: what vanilla's thin roof does to a pawn it lands on.</summary>
        private static readonly IntRange DamagePerFloor = new IntRange(15, 30);

        /// <summary>True while a floor, foundation or roof is taken away by hand, which moves pawns aside
        /// instead of dropping them.</summary>
        internal static bool Deconstructing;

        /// <summary>Pawns larger than one cell (mod vehicles, the nociosphere) are not moved. The cell waits
        /// for them.</summary>
        internal static bool Movable(Pawn pawn) => pawn.def.size == IntVec2.One;

        /// <summary>Whether every pawn on the cell has somewhere to go if it opens, or becomes a wall top.</summary>
        internal static bool CanClear(Map map, IntVec3 cell, bool opens)
        {
            List<Thing> things = map.thingGrid.ThingsListAtFast(cell);
            for (int i = 0; i < things.Count; i++)
            {
                // Nobody falls while a map loads: the cell waits for the first ticks.
                if (things[i] is Pawn pawn && !pawn.Flying
                    && (Current.ProgramState != ProgramState.Playing || !Movable(pawn)
                        || (!(opens && TryLanding(pawn, out _, out _)) && !TryAside(pawn, opens, out _))))
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>Where the pawn would land: on the first floor below that is not open.</summary>
        private static bool TryLanding(Pawn pawn, out IntVec3 cell, out int floors)
        {
            ABBandMap bands = ABBands.CompOf(pawn.Map);
            int start = bands.BandOf(pawn.Position);
            for (floors = 1; bands.BandExists(start - floors); floors++)
            {
                IntVec3 below = bands.Translate(pawn.Position, start - floors);
                if (!ABBands.PassesThrough(pawn.Map.terrainGrid.TerrainAt(below)))
                {
                    return TryNearest(pawn, below, GenRadial.RadialPattern.Length, out cell);
                }
            }
            cell = IntVec3.Invalid;
            return false;
        }

        /// <summary>Where the pawn can go on its own floor: one of the eight cells around it, or anywhere if its
        /// cell opens.</summary>
        private static bool TryAside(Pawn pawn, bool opens, out IntVec3 cell)
        {
            return TryNearest(pawn, pawn.Position, opens ? GenRadial.RadialPattern.Length : 9, out cell);
        }

        /// <summary>The nearest cell on the same floor as <paramref name="from"/>, by vanilla's rule for a pawn
        /// on an unwalkable cell (Pawn_PathFollower.TryRecoverFromUnwalkablePosition).</summary>
        private static bool TryNearest(Pawn pawn, IntVec3 from, int count, out IntVec3 cell)
        {
            ABBandMap bands = ABBands.CompOf(pawn.Map);
            CellRect floor = bands.RectOfBand(bands.BandOf(from));
            for (int i = 0; i < count; i++)
            {
                cell = from + GenRadial.RadialPattern[i];
                if (cell != pawn.Position && floor.Contains(cell) && cell.WalkableBy(pawn.Map, pawn)
                    && (!(cell.GetDoor(pawn.Map) is Building_Door door) || door.PawnCanOpen(pawn) || door.Open))
                {
                    return true;
                }
            }
            cell = IntVec3.Invalid;
            return false;
        }

        /// <summary>Move everyone off a cell that has just opened or become a wall top.</summary>
        internal static void Settle(Map map, IntVec3 cell)
        {
            TerrainDef terrain = map.terrainGrid.TerrainAt(cell);
            bool open = ABBands.PassesThrough(terrain);
            ABBandMap bands = ABBands.CompOf(map);
            if ((!open && terrain != ABDefOf.AB_WallTop) || bands == null || !bands.Banded
                || Current.ProgramState != ProgramState.Playing || !ABGuard.On(ABGuard.RoofSync))
            {
                return;
            }
            // Copied first: moving a pawn edits the cell's list.
            foreach (Pawn pawn in cell.GetThingList(map).OfType<Pawn>().ToList())
            {
                if (!pawn.Spawned || pawn.Flying || !Movable(pawn))
                {
                    continue;
                }
                // Another mod's damage or death code can throw here; that must not stop roof sync.
                try
                {
                    if (open && !Deconstructing && TryFall(pawn))
                    {
                        continue;
                    }
                    // Vanilla's own Space, with nothing under it: vanilla moves the pawn when it next walks.
                    if (!open || bands.BandOf(cell) > bands.surfaceBand || TryLanding(pawn, out _, out _))
                    {
                        StepAside(pawn, open);
                    }
                }
                catch (Exception e)
                {
                    Log.Error(ABLog.Tag + " V2: moving " + pawn.LabelShort + " off a lost floor threw: " + e);
                }
            }
        }

        /// <summary>Drop a pawn to the first solid floor below. False if it has nowhere to land.</summary>
        internal static bool TryFall(Pawn pawn)
        {
            if (!TryLanding(pawn, out IntVec3 cell, out int floors))
            {
                return false;
            }
            pawn.Position = cell;
            pawn.Notify_Teleported();
            ABFogReveal.RevealArrival(pawn, cell);
            for (int i = 0; i < floors && !pawn.Dead; i++)
            {
                DamageInfo hit = new DamageInfo(DamageDefOf.Crush, DamagePerFloor.RandomInRange, 0f, -1f, null, null, null,
                    DamageInfo.SourceCategory.Collapse);
                hit.SetBodyRegion(BodyPartHeight.Bottom, BodyPartDepth.Outside);
                pawn.TakeDamage(hit);
            }
            return true;
        }

        private static void StepAside(Pawn pawn, bool opens)
        {
            if (!TryAside(pawn, opens, out IntVec3 cell))
            {
                return;
            }
            // Vanilla's floor jobs still read their job after taking up the floor, so it can't be ended.
            bool ownWork = pawn.jobs?.curDriver is JobDriver_AffectFloor && pawn.CurJob.targetA.Cell == pawn.Position;
            pawn.Position = cell;
            pawn.Notify_Teleported(endCurrentJob: !ownWork, resetTweenedPos: false);
        }
    }

    /// <summary>Vanilla moves a pawn off an unwalkable cell when it next walks. One over an opening
    /// falls instead, however it got there.</summary>
    [HarmonyPatch(typeof(Pawn_PathFollower), nameof(Pawn_PathFollower.TryRecoverFromUnwalkablePosition))]
    internal static class Patch_PawnPathFollower_ABFall
    {
        private static bool Prefix(Pawn ___pawn, ref bool __result)
        {
            if (!ABGuard.On(ABGuard.RoofSync) || !(ABBands.CompOf(___pawn.Map)?.Banded ?? false)
                || ___pawn.Flying || !ABFalling.Movable(___pawn)
                || !ABBands.PassesThrough(___pawn.Map.terrainGrid.TerrainAt(___pawn.Position))
                || !ABFalling.TryFall(___pawn))
            {
                return true;
            }
            // The path being started belonged to the job the fall ended.
            __result = false;
            return false;
        }
    }
}

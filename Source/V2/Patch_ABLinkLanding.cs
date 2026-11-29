using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace AsAboveSoBelow
{
    /// <summary>
    /// Issue #28: the one place unexplored landings are checked during normal play. If a
    /// protected thing was hidden in fog on the landing, the frame is NOT completed: it keeps all
    /// its materials and work, the landing and its apron are revealed, and a message points at
    /// the blocker. Now visible, the blocker trips the construction gate above, so pawns stop
    /// instead of retrying. Reveal only happens after the player committed materials and work, so
    /// it is no cheap way to scout another floor.
    /// </summary>
    [HarmonyPatch(typeof(Frame), nameof(Frame.CompleteConstruction))]
    public static class Patch_Frame_ABLinkLandingReveal
    {
        public static bool Prefix(Frame __instance)
        {
            Map map = __instance.Map;
            if (map == null || !(__instance.def.entityDefToBuild is ThingDef built) || !ABLinkLanding.IsLinkDef(built))
            {
                return true;
            }
            // The shared preflight, through fog: everything placement and the gate could not see is
            // checked here, before the player's materials turn into a link.
            LandingReport landing = ABLinkLanding.Check(map, built, __instance.Position, __instance.Rotation,
                seeThroughFog: true, __instance, __instance.Faction);
            if (landing.Ok)
            {
                return true;
            }

            if (landing.AboutTheLink || landing.Reason == LandingBlock.NearGeyser)
            {
                // About the link's own spot: reveal its footprint (a hidden non-platform cell, a geyser).
                foreach (IntVec3 c in __instance.OccupiedRect().ClipInsideMap(map))
                {
                    map.fogGrid.Unfog(c);
                }
                if (landing.Blocker != null && landing.Blocker.Spawned)
                {
                    foreach (IntVec3 c in landing.Blocker.OccupiedRect().ClipInsideMap(map))
                    {
                        map.fogGrid.Unfog(c);
                    }
                }
                Refuse(__instance, map, landing.Message(map), landing.Blocker ?? __instance);
                return false;
            }

            ABBandMap bands = ABBands.CompOf(map);
            ThingDef cpDef = ABLinkLanding.CounterpartDefFor(built);
            if (bands != null && cpDef != null && landing.BlockedBand >= 0)
            {
                CellRect far = ABLinkLanding.FarRect(bands, cpDef, __instance.Position, __instance.Rotation,
                    landing.BlockedBand);
                CellRect bandRect = bands.RectOfBand(landing.BlockedBand);
                foreach (IntVec3 c in Building_ABStairs2.LandingApron(map, far, cpDef))
                {
                    if (bandRect.Contains(c))
                    {
                        map.fogGrid.Unfog(c);
                    }
                }
                if (landing.Blocker != null && landing.Blocker.Spawned)
                {
                    foreach (IntVec3 c in landing.Blocker.OccupiedRect().ClipInsideMap(map))
                    {
                        map.fogGrid.Unfog(c);
                    }
                }
            }
            int level = landing.BlockedCell.IsValid ? ABBands.LevelOf(map, landing.BlockedCell) : 0;
            Refuse(__instance, map, "AB_LandingRevealed".Translate(built.label, level, landing.Blocker?.LabelShort ?? "?"),
                landing.Blocker);
            return false;
        }

        /// <summary>Refused: the frame keeps its materials and work and is forbidden (unless the player had
        /// already forbidden it - see below), so no pawn comes back
        /// to it; <see cref="ABPlannedLandings"/> re-checks it every 250 ticks and releases it once the
        /// landing is clear. Un-forbidding it by hand while it is still blocked just refuses (and forbids)
        /// again on the next attempt - the attempt ends the job, and a forbidden frame is never offered.</summary>
        private static void Refuse(Frame frame, Map map, string text, Thing lookAt)
        {
            ABLinkLanding.RefusedCompletions++;
            // A frame the player already forbade (completed anyway by a job that ignores forbidding, or a direct
            // caller) is refused and revealed like any other, but stays the player's: the mod neither forbids
            // it nor takes it on, so it never un-forbids it either.
            if (!frame.IsForbidden(Faction.OfPlayer))
            {
                frame.SetForbidden(true, warnOnFail: false);
                ABPlannedLandings.Of(map)?.NoteRefused(frame);
            }
            Messages.Message(text, new LookTargets(lookAt ?? frame), MessageTypeDefOf.RejectInput, historical: false);
        }
    }
}

namespace AsAboveSoBelow
{
    /// <summary>
    /// A link building spawned directly onto a plan of a building in its own footprint (dev tools, other mods;
    /// placement already refuses this): vanilla's spawn wipe would vanish a frame with all its materials, and a
    /// blueprint would survive under the live link. Instead the plan is cancelled first - <see cref="DestroyMode.Cancel"/>,
    /// so vanilla refunds a frame's materials - with a short message, and the spawn then goes on exactly as vanilla's,
    /// so the edifice grid only ever holds the link.
    ///
    /// The hook is called from inside <see cref="GenSpawn.Spawn(Thing, IntVec3, Map, Rot4, WipeMode, bool, bool)"/>
    /// right before its wipe step: after vanilla has picked a random rotation (randomizeRotationOnSpawn), checked
    /// the footprint is in bounds and that the thing is not already spawned, so only the real footprint is touched
    /// and a rejected spawn cancels nothing.
    ///
    /// Not on save load (respawningAfterLoad), gravship placement (vanilla's placingGravship), outside play (map
    /// generation), or while this mod spawns a link's far end: the far floor is only ever refused, by the landing
    /// preflight, never cleared. A link's own frame completing is unaffected: completion destroys that frame before
    /// spawning the link. For anything that is not a link building this is one type check per spawn.
    /// </summary>
    [HarmonyPatch(typeof(GenSpawn), nameof(GenSpawn.Spawn), new[] { typeof(Thing), typeof(IntVec3), typeof(Map),
        typeof(Rot4), typeof(WipeMode), typeof(bool), typeof(bool) })]
    public static class Patch_GenSpawn_ABLinkCancelsPlans
    {
        public static int CancelledPlans;

        public static System.Collections.Generic.IEnumerable<CodeInstruction> Transpiler(
            System.Collections.Generic.IEnumerable<CodeInstruction> instructions)
        {
            bool done = false;
            foreach (CodeInstruction ci in instructions)
            {
                // The first read of wipeMode (argument 4) is the switch that picks the wipe step.
                if (!done && ci.IsLdarg(4))
                {
                    done = true;
                    var first = new CodeInstruction(System.Reflection.Emit.OpCodes.Ldarg_0);
                    first.MoveLabelsFrom(ci);
                    first.MoveBlocksFrom(ci);
                    yield return first;
                    yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Ldarg_1);
                    yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Ldarg_2);
                    yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Ldarg_3);
                    yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Ldarg_S, (byte)5);
                    yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Call,
                        AccessTools.Method(typeof(Patch_GenSpawn_ABLinkCancelsPlans), nameof(BeforeWipe)));
                }
                yield return ci;
            }
            if (!done)
            {
                Log.Error("[As above, So below] GenSpawn.Spawn has no wipeMode switch to hook; a link spawned onto a "
                    + "plan will not cancel it.");
            }
        }

        public static void BeforeWipe(Thing newThing, IntVec3 loc, Map map, Rot4 rot, bool respawningAfterLoad)
        {
            if (!(newThing is Building_ABStairs2) || respawningAfterLoad || Building_ABStairs2.SpawningCounterpart
                || GravshipPlacementUtility.placingGravship || Current.ProgramState != ProgramState.Playing
                || !ABLinkLanding.IsLinkDef(newThing.def))
            {
                return;
            }
            System.Collections.Generic.List<Thing> plans = null;
            foreach (IntVec3 c in GenAdj.OccupiedRect(loc, rot, newThing.def.Size))
            {
                foreach (Thing t in c.GetThingList(map))
                {
                    if (t != newThing && t.def.destroyable && ABLinkLanding.IsBuildingPlan(t))
                    {
                        if (plans == null)
                        {
                            plans = new System.Collections.Generic.List<Thing>();
                        }
                        if (!plans.Contains(t))
                        {
                            plans.Add(t);
                        }
                    }
                }
            }
            if (plans == null)
            {
                return;
            }
            foreach (Thing plan in plans)
            {
                if (plan.Destroyed)
                {
                    continue;
                }
                string label = plan.LabelShort;
                plan.Destroy(DestroyMode.Cancel);
                CancelledPlans++;
                Messages.Message("AB_LinkCancelledPlan".Translate(label, newThing.LabelShort),
                    new TargetInfo(loc, map), MessageTypeDefOf.NeutralEvent, historical: false);
            }
        }
    }
}

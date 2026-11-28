using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace AsAboveSoBelow
{
    /// <summary>
    /// Issue #28: pauses construction of a link while its far landing is blocked by something
    /// the player can see (typically: a wall was built on the landing after the stairs were
    /// placed). This one method gates material delivery, blueprint to frame and frame finishing,
    /// so pawns stop with the reason on right-click and carry on by themselves once the blocker
    /// is gone.
    ///
    /// Deliberately NOT <c>GenConstruct.FirstBlockingThing</c>: that would send a pawn to
    /// deconstruct the player's wall on the other floor.
    /// </summary>
    [HarmonyPatch(typeof(GenConstruct), nameof(GenConstruct.CanConstruct),
        new[] { typeof(Thing), typeof(Pawn), typeof(bool), typeof(bool), typeof(JobDef) })]
    public static class Patch_GenConstruct_ABLinkLandingGate
    {
        public static void Postfix(Thing t, ref bool __result)
        {
            if (!__result || t == null || !t.Spawned || !(t.def.entityDefToBuild is ThingDef built)
                || !ABLinkLanding.IsLinkDef(built))
            {
                return;
            }
            // The shared preflight, explored cells only (the same rules and fog rule as placement).
            LandingReport landing = ABLinkLanding.Check(t.Map, built, t.Position, t.Rotation, seeThroughFog: false, t, t.Faction);
            if (!landing.Ok)
            {
                __result = false;
                JobFailReason.Is(landing.Message(t.Map));
            }
        }
    }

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
                ABLinkLanding.RefusedCompletions++;
                Messages.Message(landing.Message(map), new LookTargets(landing.Blocker ?? __instance),
                    MessageTypeDefOf.RejectInput, historical: false);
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
            ABLinkLanding.RefusedCompletions++;
            int level = landing.BlockedCell.IsValid ? ABBands.LevelOf(map, landing.BlockedCell) : 0;
            string text = "AB_LandingRevealed".Translate(built.label, level, landing.Blocker?.LabelShort ?? "?");
            Messages.Message(text,
                new LookTargets(landing.Blocker), MessageTypeDefOf.RejectInput, historical: false);
            return false;
        }
    }
}

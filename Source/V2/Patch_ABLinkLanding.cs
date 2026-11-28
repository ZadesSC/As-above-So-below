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
            if (Rises(built) && !ABOrbitRules.LinkMayRise(t.Map, t.OccupiedRect(), visibleOnly: true))
            {
                __result = false;
                JobFailReason.Is("AB_OrbitLinkNeedsPlatform".Translate());
                return;
            }
            LandingReport landing = ABLinkLanding.Check(t.Map, built, t.Position, t.Rotation, seeThroughFog: false, t,
                includeNear: true);
            if (!landing.Ok)
            {
                __result = false;
                JobFailReason.Is(landing.Message(t.Map));
            }
        }

        /// <summary>Links that reach upward, which in vacuum must stand on platform.</summary>
        internal static bool Rises(ThingDef built)
        {
            ABBandStairsExt ext = built.GetModExtension<ABBandStairsExt>();
            return ext != null && (ext.linksAllLevels || ext.levelDelta > 0);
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
            // In vacuum, a rising link needs platform under every footprint cell. Placement could only check
            // the explored ones, so the hidden ones are checked here: refuse, keep the frame, reveal.
            CellRect own = __instance.OccupiedRect();
            if (Patch_GenConstruct_ABLinkLandingGate.Rises(built) && !ABOrbitRules.LinkMayRise(map, own))
            {
                foreach (IntVec3 c in own.ClipInsideMap(map))
                {
                    map.fogGrid.Unfog(c);
                }
                ABLinkLanding.RefusedCompletions++;
                Messages.Message("AB_OrbitLinkNeedsPlatform".Translate(), new LookTargets(__instance),
                    MessageTypeDefOf.RejectInput, historical: false);
                return false;
            }
            LandingReport landing = ABLinkLanding.Check(map, built, __instance.Position, __instance.Rotation,
                seeThroughFog: true, __instance, includeNear: true);
            if (landing.Ok)
            {
                return true;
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
            string text = landing.Reason == LandingBlock.NearGeyser
                ? landing.Message(map)
                : (string)"AB_LandingRevealed".Translate(built.label, level, landing.Blocker?.LabelShort ?? "?");
            Messages.Message(text,
                new LookTargets(landing.Blocker), MessageTypeDefOf.RejectInput, historical: false);
            return false;
        }
    }
}

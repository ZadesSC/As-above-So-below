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
    /// A link spawned directly onto a frame of a building (dev tools, other mods) must not destroy it: vanilla's
    /// spawn wipe removes the frame before the link's SpawnSetup, so the link's own check would no longer see it,
    /// would connect, and the player would lose the frame. For a link building only, a frame of a building is not
    /// wiped; it stays, the link's check sees it under its footprint and leaves the link "Not connected", as for
    /// any other blocked forced spawn. (Blueprints already survive vanilla's spawn wipe.)
    ///
    /// The link's own paths are unaffected: blueprint-to-frame wipes with the frame's def, frame completion
    /// destroys its own frame before spawning the link, links are not minifiable (no reinstall), and on save load
    /// or a gravship move a plan that was under the link before stays under it, which changes nothing.
    /// One cached array lookup per call for any non-link def.
    /// </summary>
    [HarmonyLib.HarmonyPatch(typeof(Verse.GenSpawn), nameof(Verse.GenSpawn.SpawningWipes))]
    public static class Patch_GenSpawn_ABLinkKeepsFrames
    {
        public static bool Prefix(Verse.BuildableDef newEntDef, Verse.BuildableDef oldEntDef, ref bool __result)
        {
            if (!(newEntDef is Verse.ThingDef link) || !ABLinkLanding.IsLinkDefFast(link)
                || !(oldEntDef is Verse.ThingDef old) || !old.IsFrame
                || !(old.entityDefToBuild is Verse.ThingDef planned) || !planned.IsEdifice())
            {
                return true;
            }
            __result = false;
            return false;
        }
    }
}

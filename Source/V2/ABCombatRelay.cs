using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// Draws rounds in flight on floors above the viewed one, and marks openings that fire
    /// passes through. Vanilla draws rounds on the viewed floor, and each lower floor's
    /// stacked pass draws its own.
    ///
    /// A round above the view shows while every floor between its cell and the view is open
    /// (<see cref="ABShaft.ColumnOpen"/>). Mortar shells also show over roofs and mountains
    /// (<see cref="ABMortarFlight.PerceivedBelow"/>); only built floors hide them.
    /// </summary>
    [StaticConstructorOnStartup]
    public static class ABCombatRelay
    {
        /// <summary>Ticks an opening stays flagged after fire passes through it. Long enough
        /// to read during a firefight, short enough that it stops the moment the shooting
        /// does.</summary>
        private const int OpeningMarkerTicks = 40;

        private const int MaxMarkers = 32;

        private static readonly Material OutgoingMat = MaterialPool.MatFrom(
            "UI/Overlays/AB_ShotThrough", ShaderDatabase.MetaOverlay,
            new Color(0.85f, 0.95f, 1f, 0.85f));

        private static readonly Material IncomingMat = MaterialPool.MatFrom(
            "UI/Overlays/AB_ShotThrough", ShaderDatabase.MetaOverlay,
            new Color(1f, 0.35f, 0.3f, 0.9f));

        private struct Live
        {
            /// <summary>Thing, not Projectile: Combat Extended's ProjectileCE is a
            /// ThingWithComps that never touches Verse.Projectile, and the relay's draw
            /// path only needs DrawPos/Position/DynamicDrawPhaseAt - all Thing members.
            /// One relay serves both worlds (§14: three copies, two right).</summary>
            public Thing proj;

            /// <summary>The band the projectile physically flies in (the target's band).</summary>
            public int band;

            /// <summary>The band the shot was fired FROM.</summary>
            public int fromBand;

            /// <summary>The opening it came through, in the UPPER of the two bands. Invalid
            /// for overhead fire, which does not use one.</summary>
            public IntVec3 opening;
        }

        private struct Marker
        {
            public IntVec3 opening;

            public int upperBand;

            public int lowerBand;

            public bool incoming;

            public int tick;
        }

        /// <summary>Keyed by the Map OBJECT, never by uniqueID: ids restart at zero every new
        /// game, and a static keyed by one is exactly the leak that made wormholes and the
        /// viewed band bleed between colonies (§38).</summary>
        private static readonly ConditionalWeakTable<Map, List<Live>> live =
            new ConditionalWeakTable<Map, List<Live>>();

        private static readonly ConditionalWeakTable<Map, List<Marker>> markers =
            new ConditionalWeakTable<Map, List<Marker>>();

        // Observe-only counters for `AB2: combat report`.
        public static int relayedProjectiles;

        public static int relayDraws;

        public static int markerDraws;

        public static void ResetCounters()
        {
            relayedProjectiles = 0;
            relayDraws = 0;
            markerDraws = 0;
        }

        public static string CounterReport()
        {
            return "relay: registered=" + relayedProjectiles + " draws=" + relayDraws
                + " markerDraws=" + markerDraws;
        }

        // ⚠ THERE IS NO SHOT-SOLUTION HANDOFF ANY MORE (issue #11). The shoot-line patch
        // used to park its solution in one [ThreadStatic] slot for Launch to collect, keyed
        // on nothing that identified the shot, so any probe in between could hand one
        // shooter's opening to another. Each launch now re-solves its own crossing from its
        // own origin and aim (ABCombatV2.TrySolveForLaunch); ABShaft's same-tick memo makes
        // that a cache hit for the cast that has just solved it.

        /// <summary>Is this projectile one the relay has taken responsibility for drawing?
        /// Read by the see-below realtime pass so the two never both draw it.</summary>
        public static bool Handles(Thing t)
        {
            if (t == null || t.Map == null)
            {
                return false;
            }
            if (!live.TryGetValue(t.Map, out List<Live> list) || list.Count == 0)
            {
                return false;
            }
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].proj == t)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>Use single-tick updates when the camera is watching a cross-band shot.
        /// Project the projectile into the viewed band for the camera bounds check.</summary>
        public static bool WatchedFrom(Thing t)
        {
            Map map = t?.Map;
            if (map == null || Find.CurrentMap != map)
            {
                return false;
            }
            bool registered = live.TryGetValue(map, out List<Live> list) && list.Count > 0;
            if (!registered && (t is not Projectile shell || !shell.def.projectile.flyOverhead))
            {
                return false;
            }

            int view = ABBandView.CurrentBand(map);
            // An open column can show a mortar from any floor along its path.
            if (ABMortarFlight.IsInFlight(t))
            {
                return InProjectedView(t, map, view);
            }
            if (registered)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    Live e = list[i];
                    if (e.proj == t)
                    {
                        return (e.fromBand == view || e.band == view) && InProjectedView(t, map, view);
                    }
                }
            }
            return false;
        }

        private static bool InProjectedView(Thing t, Map map, int view)
        {
            ABBandMap bands = ABBands.CompOf(map);
            if (bands == null || !bands.Banded)
            {
                return false;
            }
            IntVec3 cell = t.Position;
            if (!cell.InBounds(map) || bands.InGutter(cell))
            {
                return true;
            }
            return Find.CameraDriver.CurrentViewRect.ExpandedBy(3).Contains(bands.Translate(cell, view));
        }

        public static void Register(Thing proj, Thing launcher, int fromBand, int toBand,
            ABShotSolution sol)
        {
            if (proj == null)
            {
                return;
            }
            Map map = proj.Map ?? launcher?.Map;
            if (map == null)
            {
                return;
            }
            List<Live> list = live.GetValue(map, _ => new List<Live>());
            // The draw pass prunes only the viewed map, and ABVanillaFlight scans this list
            // every tick for each planned round, so keep it short here as well.
            if (list.Count >= 16)
            {
                list.RemoveAll(l => l.proj == null || l.proj.Destroyed || !l.proj.Spawned);
            }
            list.Add(new Live
            {
                proj = proj,
                band = toBand,
                fromBand = fromBand,
                opening = sol.valid && !sol.overhead ? sol.opening : IntVec3.Invalid
            });
            relayedProjectiles++;

            if (sol.valid && !sol.overhead && sol.opening.IsValid)
            {
                bool incoming = launcher != null && Faction.OfPlayerSilentFail != null
                    && launcher.HostileTo(Faction.OfPlayer);
                if (sol.floors != null)
                {
                    // ⚠ One marker per floor, at that floor's own crossing, seen from the band
                    // above and the band below it: across several levels the line does not
                    // cross every floor at the opening's column (Fable #41 review, finding 4).
                    for (int k = 0; k < sol.floors.Length; k++)
                    {
                        int floorBand = BandOfOrNone(map, sol.floors[k]);
                        if (floorBand > 0)
                        {
                            MarkOpening(map, sol.floors[k], floorBand, floorBand - 1, incoming);
                        }
                    }
                }
                else
                {
                    MarkOpening(map, sol.opening, Mathf.Max(fromBand, toBand),
                        Mathf.Min(fromBand, toBand), incoming);
                }
            }
        }

        private static int BandOfOrNone(Map map, IntVec3 c)
        {
            ABBandMap bands = ABBands.CompOf(map);
            return bands == null || !c.InBounds(map) || bands.InGutter(c) ? -1 : bands.BandOf(c);
        }

        /// <summary>A Combat Extended round has just crossed a floor at
        /// <paramref name="upperCell"/> (ABCEFlight): mark it the way a solved opening is
        /// marked at launch.</summary>
        public static void MarkCrossing(Map map, IntVec3 upperCell, int upperBand, int lowerBand,
            Thing launcher)
        {
            if (map == null)
            {
                return;
            }
            bool incoming = launcher != null && Faction.OfPlayerSilentFail != null
                && launcher.HostileTo(Faction.OfPlayer);
            MarkOpening(map, upperCell, upperBand, lowerBand, incoming);
        }

        private static void MarkOpening(Map map, IntVec3 opening, int upperBand, int lowerBand,
            bool incoming)
        {
            List<Marker> list = markers.GetValue(map, _ => new List<Marker>());
            int now = Find.TickManager != null ? Find.TickManager.TicksGame : 0;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].opening == opening && list[i].upperBand == upperBand)
                {
                    Marker m = list[i];
                    m.tick = now;
                    m.incoming = incoming;
                    list[i] = m;
                    return;
                }
            }
            if (list.Count >= MaxMarkers)
            {
                list.RemoveAt(0);
            }
            list.Add(new Marker
            {
                opening = opening,
                upperBand = upperBand,
                lowerBand = lowerBand,
                incoming = incoming,
                tick = now
            });
        }

        public static void Draw(Map map)
        {
            if (map == null || !ABGuard.On(ABGuard.Rendering) || !ABCombatV2.Enabled)
            {
                return;
            }
            ABBandMap bands = ABBands.CompOf(map);
            if (bands == null || !bands.Banded)
            {
                return;
            }
            int viewBand = ABBandView.CurrentBand(map);
            DrawProjectiles(map, bands, viewBand);
            DrawMarkers(map, bands, viewBand);
        }

        [ThreadStatic]
        private static Stack<HashSet<Thing>> freeDrawSets;

        /// <summary>
        /// ⚠ COMBAT EXTENDED ROUNDS ABOVE THE VIEWED BAND ARE FOUND, NOT REMEMBERED. Any CE
        /// round can rise into the band above (ABCEFlight): a same-floor lob, a grenade, a
        /// fragment, or a round reloaded mid-flight that the relay never registered. Nothing
        /// else draws a round in a band ABOVE the viewed one (the see-below pass looks down
        /// only), so they are picked up here each frame from the map's projectile list and
        /// drawn through the same open-column rule as registered rounds.
        /// </summary>
        private static void DrawUnregisteredAbove(Map map, ABBandMap bands, int viewBand, HashSet<Thing> drawnThisPass)
        {
            Type ce = ABCECompat.ProjectileCE;
            if (ce == null || viewBand >= bands.bandCount - 1)
            {
                return;
            }
            List<Thing> all = map.listerThings.ThingsInGroup(ThingRequestGroup.Projectile);
            for (int i = 0; i < all.Count; i++)
            {
                Thing t = all[i];
                if (t == null || !t.Spawned || !ce.IsInstanceOfType(t)
                    || (drawnThisPass != null && drawnThisPass.Contains(t)))
                {
                    continue;
                }
                // One round that throws must not abort the pass (and the markers) every frame.
                try
                {
                    IntVec3 now = t.Position;
                    if (!now.InBounds(map) || bands.InGutter(now))
                    {
                        continue;
                    }
                    int band = bands.BandOf(now);
                    if (band > viewBand)
                    {
                        TryDrawFromAbove(map, bands, t, band, viewBand);
                    }
                }
                catch (Exception e)
                {
                    Log.ErrorOnce(ABLog.Tag + " drawing a projectile from above threw ("
                        + t.def?.defName + "): " + e, 0x7E1A4 ^ (t.def?.shortHash ?? 0));
                }
            }
        }

        private static bool ShowsBelow(Map map, ABBandMap bands, Thing proj, IntVec3 cell, int band, int viewBand) =>
            ABMortarFlight.IsShell(proj)
                ? !map.fogGrid.IsFogged(bands.Translate(cell, viewBand))
                    && ABMortarFlight.PerceivedBelow(map, bands, cell, band, viewBand)
                : ABShaft.ColumnOpen(map, bands, cell, band, viewBand);

        private static void TryDrawFromAbove(Map map, ABBandMap bands, Thing proj, int band, int viewBand)
        {
            // ⚠ The column is tested at the round's true cell (Position): a lerped CE round's
            // DrawPos sits up to 1.7 cells north of it (its height is drawn as z). It is
            // drawn at DrawPos.
            Vector3 loc = proj.DrawPos;
            IntVec3 cell = proj.Position;
            if (!cell.InBounds(map) || bands.BandOf(cell) != band || bands.InGutter(cell))
            {
                return;
            }
            if (!ShowsBelow(map, bands, proj, cell, band, viewBand))
            {
                return;
            }
            DrawAt(proj, new Vector3(loc.x, loc.y, loc.z + (viewBand - band) * bands.Slot));
        }

        private static void DrawProjectiles(Map map, ABBandMap bands, int viewBand)
        {
            if (!live.TryGetValue(map, out List<Live> list) || list.Count == 0)
            {
                DrawUnregisteredAbove(map, bands, viewBand, null);
                return;
            }

            // A nested draw needs its own set. Keep ours through the second pass, then
            // drop the projectiles here, on the drawing thread, even if a draw throws.
            var pool = freeDrawSets ??= new Stack<HashSet<Thing>>();
            if (!pool.TryPop(out var drawn))
                drawn = new HashSet<Thing>();
            try
            {
                DrawRegistered(map, bands, viewBand, list, drawn);
                DrawUnregisteredAbove(map, bands, viewBand, drawn);
            }
            finally
            {
                drawn.Clear();
                pool.Push(drawn);
            }
        }

        private static void DrawRegistered(Map map, ABBandMap bands, int viewBand,
            List<Live> list, HashSet<Thing> drawnThisPass)
        {
            for (int i = list.Count - 1; i >= 0; i--)
            {
                Live e = list[i];
                // Pruned lazily on the draw pass rather than hooked on destroy: a projectile
                // leaves by impact, by Destroy, or with the map, and one liveness test here
                // covers all three without three more patches.
                if (e.proj == null || e.proj.Destroyed || !e.proj.Spawned || e.proj.Map != map)
                {
                    list.RemoveAt(i);
                    continue;
                }
                // ⚠ THE BAND IS READ FROM WHERE THE ROUND IS NOW, not fixed at launch: a
                // Combat Extended round starts in the shooter's band and moves one band each
                // time it crosses a floor (ABCEFlight). A remapped round is already in its
                // target's band, so for those this is the band they were registered with.
                IntVec3 now = e.proj.Position;
                if (now.InBounds(map) && !bands.InGutter(now))
                {
                    e.band = bands.BandOf(now);
                }
                drawnThisPass.Add(e.proj);
                if (e.band == viewBand)
                {
                    continue; // it is in the viewed band; vanilla draws it
                }
                try
                {
                    if (e.band > viewBand)
                    {
                        TryDrawFromAbove(map, bands, e.proj, e.band, viewBand);
                    }
                    // A round below the view is drawn by its own floor's stacked pass.
                }
                catch (Exception ex)
                {
                    Log.WarningOnce(ABLog.Tag + " V2: combat relay draw threw: " + ex.Message,
                        762195931);
                    list.RemoveAt(i);
                }
            }
        }

        /// <summary>All three phases: a thing culled from the camera's view rect never gets
        /// EnsureInitialized or ParallelPreDraw from vanilla, yet its cached render results
        /// stay flagged valid, so skipping a phase is how it draws stale.</summary>
        private static void DrawAt(Thing t, Vector3 loc)
        {
            t.DynamicDrawPhaseAt(DrawPhase.EnsureInitialized, loc);
            t.DynamicDrawPhaseAt(DrawPhase.ParallelPreDraw, loc);
            t.DynamicDrawPhaseAt(DrawPhase.Draw, loc);
            relayDraws++;
        }

        /// <summary>
        /// The opening marker. Drawn in the VIEWED band whenever that band sits between the
        /// two ends of the shot, which is what makes one rule serve both directions: from
        /// above you see which hole your pawns are firing through, from below you see which
        /// hole is being fired through at you.
        /// </summary>
        private static void DrawMarkers(Map map, ABBandMap bands, int viewBand)
        {
            if (!markers.TryGetValue(map, out List<Marker> list) || list.Count == 0)
            {
                return;
            }
            int now = Find.TickManager != null ? Find.TickManager.TicksGame : 0;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                Marker m = list[i];
                int age = now - m.tick;
                // Rewind-proof, by §38's rule: loading an earlier save moves TicksGame
                // BACKWARDS, so a plain `now - tick > life` test can never expire an entry
                // stamped in a future that no longer happens.
                if (age < 0 || age > OpeningMarkerTicks)
                {
                    list.RemoveAt(i);
                    continue;
                }
                if (viewBand > m.upperBand || viewBand < m.lowerBand)
                {
                    continue; // the shot never passed through the level being watched
                }
                IntVec3 here = bands.Translate(m.opening, viewBand);
                if (!here.InBounds(map) || bands.InGutter(here))
                {
                    continue;
                }
                float fade = 1f - age / (float)OpeningMarkerTicks;
                Vector3 pos = here.ToVector3ShiftedWithAltitude(AltitudeLayer.MetaOverlays);
                // Rotated a half turn for fire heading UP through the opening, so the glyph
                // reads as a direction rather than just a warning.
                Quaternion rot = Quaternion.identity;
                if (viewBand <= m.lowerBand && m.upperBand != m.lowerBand)
                {
                    rot = Quaternion.Euler(0f, 180f, 0f);
                }
                Material mat = m.incoming ? IncomingMat : OutgoingMat;
                Graphics.DrawMesh(MeshPool.plane10,
                    Matrix4x4.TRS(pos, rot, new Vector3(1f + 0.35f * fade, 1f, 1f + 0.35f * fade)),
                    FadedMaterialPool.FadedVersionOf(mat, 0.35f + 0.65f * fade), 0);
                markerDraws++;
            }
        }
    }

    /// <summary>
    /// Draws the relayed rounds and opening markers after the viewed floor's dynamic things.
    /// Skipped inside a lower floor's stacked pass.
    /// </summary>
    [HarmonyPatch(typeof(DynamicDrawManager), nameof(DynamicDrawManager.DrawDynamicThings))]
    public static class Patch_DynamicDrawManager_ABCombatRelay
    {
        private static readonly AccessTools.FieldRef<DynamicDrawManager, Map> MapRef =
            AccessTools.FieldRefAccess<DynamicDrawManager, Map>("map");

        /// <summary>Nothing in this mod depends on the low priority since the copy system's
        /// below-pawn postfix went away.</summary>
        [HarmonyPriority(Priority.Low)]
        private static void Postfix(DynamicDrawManager __instance)
        {
            if (ABStacked.InBandPass)
            {
                return;
            }
            try
            {
                ABCombatRelay.Draw(MapRef(__instance));
            }
            catch (Exception e)
            {
                Log.ErrorOnce(ABLog.Tag + " V2: combat relay pass threw: " + e, 762195932);
            }
        }
    }
}

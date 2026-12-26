using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// The planned landing of a link that is still a blueprint or frame: one marker per far end, sized and
    /// rotated like the far end itself (def <c>AB_PlannedLanding</c> for 1x1 ends, generated
    /// <c>AB_PlannedLanding_WxH_Cells</c> defs for larger ones - see <see cref="ABPlannedLandingDefs"/>), so it is
    /// selected, bracketed and inspected as one thing, like a blueprint. A multi-cell thing is registered on
    /// every cell it covers, so every cell of the landing still reserves itself. While it stands, plans that would block the landing
    /// can't be placed there, so construction never has to look at the other floor again; frame
    /// completion checks once more for what a marker can't prevent (raiders, quests, other mods, dev
    /// spawns, things hidden in fog).
    ///
    /// Linked both ways: the marker saves its source, and <see cref="ABPlannedLandings"/> indexes
    /// markers by source. An ethereal thing, so it shares cells with rock and ore, is never built,
    /// hauled or damaged, never blocks a path and is never wiped by a spawn. It is hidden in fog like
    /// any thing: not drawn (checked here), not selectable (vanilla's fog rule for map clicks).
    /// </summary>
    public class PlannedLanding : Thing
    {
        private Thing source;

        private static readonly Color GhostColour = new Color(0.5f, 0.8f, 1f, 0.6f);

        private static readonly Color EdgeColour = new Color(0.55f, 0.85f, 1f);

        /// <summary>The far footprint, for the outline (built on first draw).</summary>
        private List<IntVec3> outline;

        /// <summary>The link blueprint or frame this landing belongs to.</summary>
        public Thing Source => source;

        public ThingDef LinkDef => source?.def.entityDefToBuild as ThingDef;

        public ThingDef FarDef => ABLinkLanding.CounterpartDefFor(LinkDef);

        /// <summary>Vanilla's rule for multi-cell things: shown (drawn, clickable, cancellable) while any of its
        /// cells is explored; a landing wholly in fog shows nothing about the unexplored floor.</summary>
        public bool VisibleToPlayer
        {
            get
            {
                if (!Spawned)
                {
                    return false;
                }
                if (!Position.Fogged(Map))
                {
                    return true;
                }
                foreach (IntVec3 c in this.OccupiedRect())
                {
                    if (c.InBounds(Map) && !c.Fogged(Map))
                    {
                        return true;
                    }
                }
                return false;
            }
        }

        /// <summary>The far end this marker belongs to: its own cells for a full-size marker, or - for the 1x1
        /// fallback markers used when no def of the far end's size exists - the whole far footprint.</summary>
        public CellRect FarEndRect
        {
            get
            {
                ThingDef far = FarDef;
                if (!Spawned || source == null || far == null || def.size == far.size)
                {
                    return this.OccupiedRect();
                }
                ABBandMap bands = ABBands.CompOf(Map);
                IntVec3 anchor = bands == null ? Position : bands.Translate(source.Position, bands.BandOf(Position));
                return GenAdj.OccupiedRect(anchor, source.Rotation, far.size);
            }
        }

        /// <summary>The one marker per far end that draws the ghost: a full-size marker, or the fallback marker on
        /// the far end's own Position.</summary>
        public bool DrawsGhost
        {
            get
            {
                ThingDef far = FarDef;
                if (!Spawned || source == null || far == null)
                {
                    return false;
                }
                if (def.size == far.size)
                {
                    return true;
                }
                ABBandMap bands = ABBands.CompOf(Map);
                return bands != null && Position == bands.Translate(source.Position, bands.BandOf(Position));
            }
        }

        // Drawing only: whether any cell of the far end is explored, re-checked at most every 30 frames when the
        // marker's own Position is fogged (a fully fogged landing in view would otherwise scan its cells every
        // frame). Game logic (Cancel, placement) uses the exact checks.
        private int visibleCheckedFrame = -1000;
        private bool visibleCached;

        private bool VisibleForDraw
        {
            get
            {
                if (!Position.Fogged(Map))
                {
                    return true;
                }
                int frame = Time.frameCount;
                if (frame - visibleCheckedFrame >= 30)
                {
                    visibleCheckedFrame = frame;
                    visibleCached = false;
                    foreach (IntVec3 c in FarEndRect)
                    {
                        if (c.InBounds(Map) && !c.Fogged(Map))
                        {
                            visibleCached = true;
                            break;
                        }
                    }
                }
                return visibleCached;
            }
        }

        internal void Bind(Thing s)
        {
            source = s;
        }

        /// <summary>Set only while this mod removes a marker (its plan went, was moved, or is being
        /// reconciled). Anything else - a roof collapse's Kill, another mod's cleanup - leaves it standing: a
        /// reservation only ends with its plan.</summary>
        private bool removing;

        internal void Remove()
        {
            if (Destroyed)
            {
                return;
            }
            removing = true;
            Destroy(DestroyMode.Vanish);
        }

        public override void Kill(DamageInfo? dinfo = null, Hediff exactCulprit = null)
        {
            // Never killed (a collapsing roof Kills every destroyable thing in the cell).
        }

        public override void Destroy(DestroyMode mode = DestroyMode.Vanish)
        {
            // A marker whose plan is gone may go any way; a live plan's marker only through Remove().
            if (!removing && source != null && !source.Destroyed)
            {
                return;
            }
            base.Destroy(mode);
        }

        internal void Relink(Thing s)
        {
            source = s;
            outline = null;
        }

        /// <summary>"Planned landing for the ladder down from level 0."</summary>
        public string Describe()
        {
            string label = LinkDef?.label ?? "link";
            int level = source != null && source.Spawned ? ABBands.LevelOf(source.Map, source.Position) : 0;
            return "AB_PlannedLandingFor".Translate(label, level);
        }

        public override void SpawnSetup(Map map, bool respawningAfterLoad)
        {
            base.SpawnSetup(map, respawningAfterLoad);
            ABPlannedLandings.Of(map)?.Register(this);
        }

        public override void DeSpawn(DestroyMode mode = DestroyMode.Vanish)
        {
            ABPlannedLandings.Of(Map)?.Unregister(this);
            base.DeSpawn(mode);
        }

        /// <summary>The last frame the ghost was drawn (for tests).</summary>
        public int DrawnFrame = -1;

        // The defs set seeThroughFog, so vanilla's dynamic drawer does not cull a marker by its Position's fog
        // alone; this decides instead, by vanilla's multi-cell rule (any explored cell).
        protected override void DrawAt(Vector3 drawLoc, bool flip = false)
        {
            if (source == null || !source.Spawned || !DrawsGhost || !VisibleForDraw)
            {
                return;
            }
            DrawnFrame = Time.frameCount;
            ThingDef far = FarDef;
            GhostDrawer.DrawGhostThing(Position, source.Rotation, far, null, GhostColour, AltitudeLayer.Blueprint,
                null, drawPlaceWorkers: false);
            if (outline == null)
            {
                outline = new List<IntVec3>(FarEndRect.Cells);
            }
            GenDraw.DrawFieldEdges(outline, EdgeColour);
        }

        /// <summary>A visible marker of a live player plan.</summary>
        public bool Cancellable => VisibleToPlayer && source != null && source.Spawned && !source.Destroyed
            && source.Faction == Faction.OfPlayer;

        /// <summary>Vanilla cancel of the plan: a blueprint just goes, a frame refunds what was delivered. Its
        /// markers, this one included, go with it.</summary>
        public void CancelPlan()
        {
            if (Cancellable)
            {
                source.Destroy(DestroyMode.Cancel);
            }
        }

        public override string GetInspectString()
        {
            string s = base.GetInspectString();
            string mine = Describe();
            return string.IsNullOrEmpty(s) ? mine : s + "\n" + mine;
        }

        // No Cancel command of its own: vanilla's Cancel designator button appears for it (the patches on
        // Designator_Cancel below accept a visible marker of a live player plan), so there is exactly one.

        public override void ExposeData()
        {
            base.ExposeData();
            Scribe_References.Look(ref source, "AB_source");
        }
    }

    /// <summary>
    /// Per map: the planned-landing markers indexed by their source, and the link frames whose
    /// completion was refused (and which this mod therefore forbade). Those few frames are re-checked
    /// every 250 ticks and released once their landing is clear. Occupied temporary bridges
    /// are tracked separately until the last pawn leaves, and so are rooftops whose roof has gone.
    /// </summary>
    public class ABPlannedLandings : MapComponent
    {
        private readonly Dictionary<Thing, List<PlannedLanding>> bySource = new Dictionary<Thing, List<PlannedLanding>>();

        private List<Frame> refused = new List<Frame>();

        private readonly LandingReport scratch = new LandingReport();

        // The placement check's per-frame cache (ABLinkLanding.CheckForUI) lives here, on the map, so nothing
        // of it outlives the map or the game.
        internal readonly LandingReport UiReport = new LandingReport();
        internal ThingDef uiDef;
        internal IntVec3 uiOrigin;
        internal Rot4 uiRot;
        internal Thing uiIgnore;
        internal int uiFrame = -1;
        internal int uiTick = -1;
        internal int uiVersion = -1;
        internal int uiGeneration = -1;

        /// <summary>Bumped whenever a marker appears or goes; part of the placement-check cache key.</summary>
        public static int Version;

        /// <summary>The link blueprint being replaced by its frame, while vanilla destroys one and spawns the
        /// other (<c>Blueprint.TryReplaceWithSolidThing</c>): its markers are kept and handed over.</summary>
        internal static Thing TransferringFrom;

        /// <summary>The link blueprint or frame Thing.Destroy is currently destroying; a DeSpawn of anything else
        /// is a move (a gravship, another mod), after which the plan gets fresh markers where it lands.</summary>
        internal static Thing Destroying;

        /// <summary>A link plan is leaving its cells: free its reservations now, while its map is known.</summary>
        internal static void NotePlanDespawning(Thing plan)
        {
            if (plan == TransferringFrom)
            {
                return;
            }
            ABPlannedLandings comp = Of(plan.Map);
            comp?.RemoveFor(plan);
            if (plan == Destroying)
            {
                if (plan is Frame f)
                {
                    comp?.Forget(f);
                }
                return;
            }
            // A move: the state goes with the plan itself (CompABLinkPlan, saved with it - also inside a
            // gravship's deep save), so nothing global is left if the plan never comes back.
            CompABLinkPlan state = plan.TryGetComp<CompABLinkPlan>();
            if (state != null)
            {
                state.InTransit = true;
            }
            if (plan is Frame frame)
            {
                comp?.Forget(frame);
            }
        }

        /// <summary>A link plan arrived: give it markers (not when loading, unless it is one that moved), and
        /// carry over a refused frame's tracking.</summary>
        internal static void NotePlanSpawned(Thing plan, bool respawningAfterLoad)
        {
            if (TransferringFrom != null)
            {
                return;
            }
            CompABLinkPlan state = plan.TryGetComp<CompABLinkPlan>();
            bool moved = state != null && state.InTransit;
            if (respawningAfterLoad && !moved)
            {
                return;
            }
            if (state != null)
            {
                state.InTransit = false;
            }
            ABPlannedLandings comp = Of(plan.Map);
            comp?.CreateFor(plan);
            // Only a frame this mod refused goes back on the release check; one the player forbade stays theirs.
            if (state != null && state.RefusedByMod && plan is Frame frame && frame.IsForbidden(Faction.OfPlayer))
            {
                comp?.NoteRefused(frame);
            }
        }

        /// <summary>The 1x1 marker def (larger landings use generated defs, <see cref="ABPlannedLandingDefs"/>).</summary>
        public static ThingDef MarkerDef => ABPlannedLandingDefs.For(new IntVec2(1, 1));

        public IReadOnlyList<Frame> Refused => refused;

        public ABPlannedLandings(Map map) : base(map)
        {
        }

        public static ABPlannedLandings Of(Map map) => map?.GetComponent<ABPlannedLandings>();

        /// <summary>A blueprint or frame of a vertical link.</summary>
        public static bool IsLinkPlan(Thing t) =>
            (t is Blueprint || t is Frame) && t.def.entityDefToBuild is ThingDef d && ABLinkLanding.IsLinkDef(d);

        internal void Register(PlannedLanding m)
        {
            Version++;
            if (m.Source == null)
            {
                return;
            }
            if (!bySource.TryGetValue(m.Source, out List<PlannedLanding> list))
            {
                bySource[m.Source] = list = new List<PlannedLanding>();
            }
            if (!list.Contains(m))
            {
                list.Add(m);
            }
        }

        internal void Unregister(PlannedLanding m)
        {
            Version++;
            if (m.Source != null && bySource.TryGetValue(m.Source, out List<PlannedLanding> list))
            {
                list.Remove(m);
                if (list.Count == 0)
                {
                    bySource.Remove(m.Source);
                }
            }
        }

        public List<PlannedLanding> MarkersOf(Thing source) =>
            source != null && bySource.TryGetValue(source, out List<PlannedLanding> list) ? list : null;

        /// <summary>Spawn the markers for a link plan: every cell of every far footprint that lies inside its
        /// level. Nothing is spawned for a destination the link could never use (no such level, or the
        /// footprint would leave the level); the preflight refuses those anyway.</summary>
        public void CreateFor(Thing source)
        {
            ThingDef linkDef = source?.def.entityDefToBuild as ThingDef;
            ABBandMap bands = ABBands.CompOf(map);
            ThingDef cpDef = ABLinkLanding.CounterpartDefFor(linkDef);
            if (cpDef == null || linkDef == null || bands == null || !bands.Banded || !source.Spawned)
            {
                return;
            }
            // What this plan's markers must be: one marker of the far end's size at each far end's Position and
            // rotation. If no def of that size exists (a size first seen after a hot reload, say), fall back to
            // 1x1 markers on every cell: the landing is still reserved, never silently skipped.
            ThingDef sized = ABPlannedLandingDefs.For(cpDef.size);
            ThingDef single = ABPlannedLandingDefs.For(new IntVec2(1, 1));
            if (sized == null)
            {
                if (!ABPlannedLandingDefs.MissingSizeForced)
                {
                    Log.ErrorOnce(ABLog.Tag + " No planned-landing def for size " + cpDef.size + " (" + cpDef.defName
                        + "); reserving its landings with 1x1 markers.", cpDef.shortHash ^ 0x5a17);
                }
            }
            List<(IntVec3 pos, ThingDef def)> expected = new List<(IntVec3, ThingDef)>();
            List<int> targets = new List<int>();
            ABLinkLanding.TargetBands(bands, linkDef, source.Position, targets);
            for (int b = 0; b < targets.Count; b++)
            {
                int band = targets[b];
                CellRect far = ABLinkLanding.FarRect(bands, cpDef, source.Position, source.Rotation, band);
                CellRect level = bands.RectOfBand(band);
                if (!far.InBounds(map) || !level.Contains(new IntVec3(far.minX, 0, far.minZ))
                    || !level.Contains(new IntVec3(far.maxX, 0, far.maxZ)))
                {
                    continue;
                }
                if (sized != null)
                {
                    expected.Add((bands.Translate(source.Position, band), sized));
                }
                else if (single != null)
                {
                    foreach (IntVec3 c in far)
                    {
                        expected.Add((c, single));
                    }
                }
            }
            // Keep markers that are exactly right; replace any other: a marker of the wrong size or place (e.g.
            // 1x1 fallback markers once a sized def exists, or markers left from before the plan moved) or of
            // the wrong rotation.
            List<PlannedLanding> existing = MarkersOf(source);
            if (existing != null)
            {
                foreach (PlannedLanding m in existing.ToArray())
                {
                    // The cells it covers must be the expected ones: for even sizes GenAdj.OccupiedRect shifts with
                    // rotation, so the same Position and def in another rotation reserve the wrong cells.
                    bool right = expected.Any(e => e.pos == m.Position && e.def == m.def
                        && m.OccupiedRect() == GenAdj.OccupiedRect(e.pos, source.Rotation, e.def.size));
                    if (right)
                    {
                        expected.RemoveAll(e => e.pos == m.Position && e.def == m.def);
                    }
                    else
                    {
                        m.Remove();
                    }
                }
            }
            for (int i = 0; i < expected.Count; i++)
            {
                // One marker for the whole far end, at its Position and rotation: its OccupiedRect is exactly
                // the far footprint (the same GenAdj.OccupiedRect the link uses).
                PlannedLanding m = (PlannedLanding)ThingMaker.MakeThing(expected[i].def);
                m.Bind(source);
                GenSpawn.Spawn(m, expected[i].pos, map, source.Rotation, WipeMode.Vanish);
            }
        }

        public void RemoveFor(Thing source)
        {
            List<PlannedLanding> list = MarkersOf(source);
            if (list == null)
            {
                return;
            }
            foreach (PlannedLanding m in list.ToArray())
            {
                m.Remove();
            }
            bySource.Remove(source);
        }

        internal void Relink(Thing from, Thing to)
        {
            List<PlannedLanding> list = MarkersOf(from);
            if (list == null)
            {
                CreateFor(to);
                return;
            }
            bySource.Remove(from);
            foreach (PlannedLanding m in list)
            {
                m.Relink(to);
            }
            bySource[to] = list;
            Version++;
        }

        /// <summary>A frame whose completion was refused and which was forbidden for it.</summary>
        internal void NoteRefused(Frame f)
        {
            if (!refused.Contains(f))
            {
                refused.Add(f);
            }
            CompABLinkPlan state = f.TryGetComp<CompABLinkPlan>();
            if (state != null)
            {
                state.RefusedByMod = true;
            }
        }

        private static void Released(Frame f)
        {
            CompABLinkPlan state = f?.TryGetComp<CompABLinkPlan>();
            if (state != null)
            {
                state.RefusedByMod = false;
            }
        }

        internal void Forget(Frame f) => refused.Remove(f);

        private List<IntVec3> occupiedLandings = new List<IntVec3>();

        internal void ReleaseLanding(IntVec3 cell)
        {
            if (!TryReleaseLanding(cell) && !occupiedLandings.Contains(cell))
                occupiedLandings.Add(cell);
        }

        private bool TryReleaseLanding(IntVec3 cell)
        {
            // A replacement link takes ownership even if the pawn is still here.
            TerrainDef foundation = map.terrainGrid.FoundationAt(cell);
            if (foundation == null || foundation != ABDefOf.AB_TemporaryBridge || cell.GetEdifice(map) is Building_ABStairs2)
                return true;
            if (cell.GetFirstPawn(map) != null)
                return false;

            // A wall top under it may be the link's own stop below, now gone. Under a ceiling sync would
            // keep it, so start from Space; removing the foundation syncs it with the floor below.
            if (map.terrainGrid.BaseTerrainAt(cell) == ABDefOf.AB_WallTop)
                map.terrainGrid.SetTerrain(cell, TerrainDefOf.Space);
            map.terrainGrid.RemoveFoundation(cell, doLeavings: false);
            return true;
        }

        private void ReleaseVacatedLandings()
        {
            for (int i = occupiedLandings.Count - 1; i >= 0; i--)
                if (TryReleaseLanding(occupiedLandings[i]))
                    occupiedLandings.RemoveAt(i);
        }

        // Upper cells that lost their support while something stood on them. Saved: on a ground map
        // nothing else comes back to them after a load.
        private HashSet<IntVec3> unsupported = new HashSet<IntVec3>();

        private HashSet<IntVec3> retrying = new HashSet<IntVec3>();

        internal void RetrySync(IntVec3 cell) => unsupported.Add(cell);

        /// <summary>Sync the waiting cells again. One that is still occupied puts itself back.</summary>
        private void RetryUnsupported()
        {
            (unsupported, retrying) = (retrying, unsupported);
            try
            {
                foreach (IntVec3 cell in retrying)
                    ABSkySync.SyncCell(map, cell);
            }
            catch (System.Exception e)
            {
                ABGuard.Disable(ABGuard.RoofSync, e, "V2 sky sync of vacated rooftops");
            }
            retrying.Clear();
        }

        public override void MapComponentTick()
        {
            ReleaseVacatedLandings();
            if (unsupported.Count > 0 && Find.TickManager.TicksGame % 30 == 0)
            {
                RetryUnsupported();
            }

            if (refused.Count == 0 || Find.TickManager.TicksGame % 250 != 0)
            {
                return;
            }
            RecheckRefused();
        }

        /// <summary>Re-check the frames this mod forbade; release those whose landing is clear. Called every 250
        /// ticks while there are any.</summary>
        public void RecheckRefused()
        {
            // A copy: releasing a frame un-forbids it, and the forbid hook (Patch_CompForbiddable_ABLinkPlanAllowed)
            // then drops it from the live list itself.
            foreach (Frame f in refused.ToArray())
            {
                if (f == null || !f.Spawned || f.Map != map)
                {
                    refused.Remove(f);
                    continue;
                }
                // Not forbidden any more: the player took it back (the hook normally saw that already).
                if (!f.IsForbidden(Faction.OfPlayer))
                {
                    Released(f);
                    refused.Remove(f);
                    continue;
                }
                if (f.def.entityDefToBuild is ThingDef built)
                {
                    scratch.Clear();
                    ABLinkLanding.Check(map, built, f.Position, f.Rotation, seeThroughFog: true, f, f.Faction, scratch,
                        collectAll: false);
                    if (scratch.Ok)
                    {
                        f.SetForbidden(false, warnOnFail: false);
                        Released(f);
                        refused.Remove(f);
                    }
                }
            }
        }

        public override void ExposeData()
        {
            base.ExposeData();
            Scribe_Collections.Look(ref occupiedLandings, "AB_occupiedLandings", LookMode.Value);
            occupiedLandings ??= new List<IntVec3>();
            Scribe_Collections.Look(ref unsupported, "AB_unsupportedCells", LookMode.Value);
            unsupported ??= new HashSet<IntVec3>();
            Scribe_Collections.Look(ref refused, "AB_refusedLinkFrames", LookMode.Reference);
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                if (refused == null)
                {
                    refused = new List<Frame>();
                }
                refused.RemoveAll(f => f == null);
            }
        }

        /// <summary>After load: drop markers whose source is gone, and reconcile each link plan's markers. A plan
        /// that lost all of its markers gets them back only where its landing passes the normal (explored-cells)
        /// preflight, as placement would have required.</summary>
        public override void FinalizeInit()
        {
            base.FinalizeInit();
            List<Thing> markers = new List<Thing>();
            foreach (ThingDef d in ABPlannedLandingDefs.All)
            {
                markers.AddRange(map.listerThings.ThingsOfDef(d));
            }
            foreach (Thing t in markers)
            {
                if (t is PlannedLanding m && (m.Source == null || !m.Source.Spawned || m.Source.Map != map
                    || !IsLinkPlan(m.Source)))
                {
                    m.Remove();
                }
            }
            List<Thing> plans = new List<Thing>(map.listerThings.ThingsInGroup(ThingRequestGroup.Blueprint));
            plans.AddRange(map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingFrame));
            for (int i = 0; i < plans.Count; i++)
            {
                Thing p = plans[i];
                if (!IsLinkPlan(p) || !(p.def.entityDefToBuild is ThingDef built))
                {
                    continue;
                }
                if (MarkersOf(p) != null)
                {
                    // Reserved before: put back any cell that lost its marker.
                    CreateFor(p);
                    continue;
                }
                scratch.Clear();
                ABLinkLanding.Check(map, built, p.Position, p.Rotation, seeThroughFog: false, p, p.Faction, scratch,
                    collectAll: false);
                if (scratch.Ok)
                {
                    CreateFor(p);
                }
            }
        }
    }

    /// <summary>
    /// Per-plan state that must travel with a link blueprint or frame, saved with it (so also inside a
    /// gravship's deep save, and gone with it if it is destroyed, discarded or lost): whether it left its cells
    /// without being destroyed (it needs fresh markers where it lands), and whether its completion was refused
    /// and this mod forbade it (it goes back on the release check). The forbidden flag alone is never read as a
    /// refusal: the player may have forbidden the frame themselves. Added at startup to the blueprint,
    /// install-blueprint and frame defs of every link def (<see cref="ABLinkPlanCompInjector"/>).
    /// </summary>
    public class CompABLinkPlan : ThingComp
    {
        public bool InTransit;

        public bool RefusedByMod;

        public override void PostExposeData()
        {
            base.PostExposeData();
            Scribe_Values.Look(ref InTransit, "AB_inTransit");
            Scribe_Values.Look(ref RefusedByMod, "AB_refusedByMod");
        }
    }

    [StaticConstructorOnStartup]
    public static class ABLinkPlanCompInjector
    {
        static ABLinkPlanCompInjector()
        {
            foreach (ThingDef def in DefDatabase<ThingDef>.AllDefsListForReading)
            {
                if (!ABLinkLanding.IsLinkDef(def))
                {
                    continue;
                }
                Add(def.blueprintDef);
                Add(def.installBlueprintDef);
                Add(def.frameDef);
            }
        }

        private static void Add(ThingDef plan)
        {
            if (plan == null)
            {
                return;
            }
            if (plan.comps == null)
            {
                plan.comps = new List<CompProperties>();
            }
            for (int i = 0; i < plan.comps.Count; i++)
            {
                if (plan.comps[i].compClass == typeof(CompABLinkPlan))
                {
                    return;
                }
            }
            plan.comps.Add(new CompProperties(typeof(CompABLinkPlan)));
        }
    }

    /// <summary>
    /// The moment anyone allows a frame this mod refused and forbade, it is the player's again: the refusal
    /// mark is cleared and the frame leaves the release check at once. So a frame the player allows and then
    /// forbids again - even within one tick, even moved in between - is never un-forbidden by this mod.
    /// </summary>
    [HarmonyPatch(typeof(CompForbiddable), nameof(CompForbiddable.Forbidden), MethodType.Setter)]
    public static class Patch_CompForbiddable_ABLinkPlanAllowed
    {
        public static void Postfix(CompForbiddable __instance, bool value)
        {
            if (value || !(__instance.parent is Frame frame))
            {
                return;
            }
            CompABLinkPlan state = frame.TryGetComp<CompABLinkPlan>();
            if (state == null || !state.RefusedByMod)
            {
                return;
            }
            state.RefusedByMod = false;
            if (frame.Spawned)
            {
                ABPlannedLandings.Of(frame.Map)?.Forget(frame);
            }
        }
    }

    /// <summary>
    /// One planned-landing def per far-end size the link defs use: <c>AB_PlannedLanding</c> (1x1, from XML) and,
    /// generated from it with vanilla's implied defs, <c>AB_PlannedLanding_WxH_Cells</c> (a ThingDef name may not end in a digit) for every other counterpart
    /// size (1x2 stairs, 2x2 elevator, 3x3 grand stairs, 5x5 ramp in this mod; modded link sizes are covered
    /// the same way). A thing's size comes from its def, so this is what lets one marker cover a whole far end.
    /// </summary>
    public static class ABPlannedLandingDefs
    {
        /// <summary>Patched from the mod's constructor, because the implied defs are generated before
        /// [StaticConstructorOnStartup] (HarmonyBoot) runs.</summary>
        internal static void Register()
        {
            try
            {
                new Harmony("astryl.asabovesobelow.plannedlandingdefs").Patch(
                    AccessTools.Method(typeof(DefGenerator), nameof(DefGenerator.GenerateImpliedDefs_PreResolve)),
                    postfix: new HarmonyMethod(typeof(ABPlannedLandingDefs), nameof(Postfix)));
            }
            catch (System.Exception e)
            {
                Log.Error(ABLog.Tag + " Could not patch implied defs for planned landings: " + e);
            }
        }

        private const string BaseName = "AB_PlannedLanding";

        private static readonly Dictionary<IntVec2, ThingDef> bySize = new Dictionary<IntVec2, ThingDef>();

        private static readonly List<ThingDef> all = new List<ThingDef>();

        public static IReadOnlyList<ThingDef> All
        {
            get
            {
                Fill();
                return all;
            }
        }

        /// <summary>Test hook: makes <see cref="For"/> report no def for this size, to exercise the 1x1
        /// fallback (and keeps its error out of the log, which the test runner fails on).</summary>
        public static IntVec2? ForceMissingSizeForTests;

        internal static bool MissingSizeForced => ForceMissingSizeForTests.HasValue;

        public static ThingDef For(IntVec2 size)
        {
            if (ForceMissingSizeForTests == size)
            {
                return null;
            }
            Fill();
            if (bySize.TryGetValue(size, out ThingDef d))
            {
                return d;
            }
            // A size not seen when the cache was filled (defs hot-reloaded since): look again.
            all.Clear();
            bySize.Clear();
            Fill();
            return bySize.TryGetValue(size, out d) ? d : null;
        }

        public static string NameFor(IntVec2 size) =>
            size.x == 1 && size.z == 1 ? BaseName : BaseName + "_" + size.x + "x" + size.z + "_Cells";

        private static void Fill()
        {
            if (all.Count > 0)
            {
                return;
            }
            foreach (ThingDef d in DefDatabase<ThingDef>.AllDefsListForReading)
            {
                if (d.thingClass == typeof(PlannedLanding))
                {
                    all.Add(d);
                    bySize[d.size] = d;
                }
            }
        }

        public static void Postfix(bool hotReload)
        {
            ThingDef template = DefDatabase<ThingDef>.GetNamedSilentFail(BaseName);
            if (template == null)
            {
                return;
            }
            HashSet<IntVec2> sizes = new HashSet<IntVec2>();
            foreach (ThingDef d in DefDatabase<ThingDef>.AllDefsListForReading.ToArray())
            {
                if (!ABLinkLanding.IsLinkDef(d))
                {
                    continue;
                }
                ThingDef cp = ABLinkLanding.CounterpartDefFor(d);
                if (cp != null && (cp.size.x != 1 || cp.size.z != 1))
                {
                    sizes.Add(cp.size);
                }
            }
            foreach (IntVec2 size in sizes)
            {
                string name = NameFor(size);
                if (DefDatabase<ThingDef>.GetNamedSilentFail(name) != null)
                {
                    continue;
                }
                ThingDef def = new ThingDef
                {
                    defName = name,
                    label = template.label,
                    description = template.description,
                    thingClass = template.thingClass,
                    category = template.category,
                    altitudeLayer = template.altitudeLayer,
                    drawerType = template.drawerType,
                    selectable = template.selectable,
                    useHitPoints = template.useHitPoints,
                    destroyable = template.destroyable,
                    rotatable = true,
                    passability = template.passability,
                    tickerType = template.tickerType,
                    seeThroughFog = template.seeThroughFog,
                    size = size,
                    modContentPack = template.modContentPack,
                    generated = true,
                };
                if (template.graphicData != null)
                {
                    def.graphicData = new GraphicData();
                    def.graphicData.CopyFrom(template.graphicData);
                }
                DefGenerator.AddImpliedDef(def, hotReload);
            }
        }
    }

    /// <summary>Markers appear with a link blueprint (not when one is loaded: <see cref="ABPlannedLandings.FinalizeInit"/>
    /// reconciles saves).</summary>
    [HarmonyPatch(typeof(Blueprint), nameof(Blueprint.SpawnSetup))]
    public static class Patch_Blueprint_ABPlannedLandingSpawn
    {
        public static void Postfix(Blueprint __instance, bool respawningAfterLoad)
        {
            if (ABPlannedLandings.IsLinkPlan(__instance))
            {
                ABPlannedLandings.NotePlanSpawned(__instance, respawningAfterLoad);
            }
        }
    }

    /// <summary>...and leave with it: destroyed (cancelled, replaced, completed) or just despawned (moved) -
    /// except while vanilla is turning it into its frame, when they are handed over instead.</summary>
    [HarmonyPatch(typeof(Blueprint), nameof(Blueprint.DeSpawn))]
    public static class Patch_Blueprint_ABPlannedLandingDespawn
    {
        public static void Prefix(Blueprint __instance)
        {
            if (ABPlannedLandings.IsLinkPlan(__instance))
            {
                ABPlannedLandings.NotePlanDespawning(__instance);
            }
        }
    }

    /// <summary>Tells a destroy (cancel, completion, ...) from a plain despawn (a move).</summary>
    [HarmonyPatch(typeof(Thing), nameof(Thing.Destroy))]
    public static class Patch_Thing_ABPlannedLandingDestroying
    {
        public static void Prefix(Thing __instance, out Thing __state)
        {
            __state = ABPlannedLandings.Destroying;
            if ((__instance is Blueprint || __instance is Frame) && ABPlannedLandings.IsLinkPlan(__instance))
            {
                ABPlannedLandings.Destroying = __instance;
            }
        }

        public static void Finalizer(Thing __state)
        {
            ABPlannedLandings.Destroying = __state;
        }
    }

    /// <summary>Blueprint to frame: vanilla destroys the blueprint, then spawns the frame. The markers are
    /// kept across the gap and re-linked to the frame.</summary>
    [HarmonyPatch(typeof(Blueprint), nameof(Blueprint.TryReplaceWithSolidThing))]
    public static class Patch_Blueprint_ABPlannedLandingTransfer
    {
        public static void Prefix(Blueprint __instance, out Map __state)
        {
            __state = __instance.Map;
            if (ABPlannedLandings.IsLinkPlan(__instance))
            {
                ABPlannedLandings.TransferringFrom = __instance;
            }
        }

        public static void Postfix(Blueprint __instance, ref Thing createdThing, Map __state)
        {
            if (ABPlannedLandings.TransferringFrom != __instance)
            {
                return;
            }
            ABPlannedLandings.TransferringFrom = null;
            ABPlannedLandings comp = ABPlannedLandings.Of(__state);
            if (comp == null)
            {
                return;
            }
            if (createdThing is Frame frame && frame.Spawned)
            {
                comp.Relink(__instance, frame);
            }
            else if (__instance.Destroyed)
            {
                comp.RemoveFor(__instance);
            }
        }

        public static System.Exception Finalizer(System.Exception __exception)
        {
            ABPlannedLandings.TransferringFrom = null;
            return __exception;
        }
    }

    /// <summary>A link frame spawned any other way (dev tools, other mods, a move) gets its own markers.</summary>
    [HarmonyPatch(typeof(Building), nameof(Building.SpawnSetup))]
    public static class Patch_Building_ABPlannedLandingFrameSpawn
    {
        public static void Postfix(Building __instance, bool respawningAfterLoad)
        {
            if (__instance is Frame && ABPlannedLandings.IsLinkPlan(__instance))
            {
                ABPlannedLandings.NotePlanSpawned(__instance, respawningAfterLoad);
            }
        }
    }

    /// <summary>A link frame's markers leave with it: completed (the real far end replaces them), cancelled
    /// (vanilla refunds), deconstructed, destroyed, or despawned to be moved (Frame has no DeSpawn of its
    /// own, so this is Building's).</summary>
    [HarmonyPatch(typeof(Building), nameof(Building.DeSpawn))]
    public static class Patch_Building_ABPlannedLandingFrameDespawn
    {
        public static void Prefix(Building __instance)
        {
            if (__instance is Frame && ABPlannedLandings.IsLinkPlan(__instance))
            {
                ABPlannedLandings.NotePlanDespawning(__instance);
            }
        }
    }

    /// <summary>The area Cancel tool: a visible planned landing of a live player plan counts as that plan, and
    /// cancelling it cancels the plan (vanilla refund) - once, however many of its cells the drag covers,
    /// because the plan's other markers go with it. Fogged ones stay untouchable.</summary>
    [HarmonyPatch(typeof(Designator_Cancel), nameof(Designator_Cancel.CanDesignateThing))]
    public static class Patch_DesignatorCancel_ABPlannedLandingCan
    {
        public static void Postfix(Thing t, ref AcceptanceReport __result)
        {
            // Through a cell (an area drag), only that cell counts: a drag that touches only fogged cells of a
            // partly explored landing must not cancel it. Through the selected marker's button, its visibility.
            IntVec3 cell = Patch_DesignatorCancel_ABPlannedLandingCell.Current;
            if (!__result.Accepted && t is PlannedLanding m && m.Cancellable
                && (!cell.IsValid || !cell.Fogged(m.Map)))
            {
                __result = true;
            }
        }
    }

    /// <summary>The cell the Cancel designator is working on (CanDesignateCell / DesignateSingleCell), so the
    /// marker patches can tell an area drag over a fogged cell from the selected marker's own button.</summary>
    [HarmonyPatch]
    public static class Patch_DesignatorCancel_ABPlannedLandingCell
    {
        private static IntVec3? current;

        public static IntVec3 Current => current ?? IntVec3.Invalid;

        static IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(Designator_Cancel), nameof(Designator_Cancel.CanDesignateCell));
            yield return AccessTools.Method(typeof(Designator_Cancel), nameof(Designator_Cancel.DesignateSingleCell));
        }

        public static void Prefix(IntVec3 c, out IntVec3? __state)
        {
            __state = current;
            current = c;
        }

        public static void Finalizer(IntVec3? __state)
        {
            current = __state;
        }
    }

    [HarmonyPatch(typeof(Designator_Cancel), nameof(Designator_Cancel.DesignateThing))]
    public static class Patch_DesignatorCancel_ABPlannedLandingDo
    {
        public static bool Prefix(Thing t)
        {
            if (!(t is PlannedLanding m))
            {
                return true;
            }
            IntVec3 cell = Patch_DesignatorCancel_ABPlannedLandingCell.Current;
            if (!cell.IsValid || !cell.Fogged(m.Map))
            {
                m.CancelPlan();
            }
            return false;
        }
    }

    /// <summary>
    /// Placing any plan (build, install, reinstall all go through this) that would block a planned
    /// landing on one of its cells is refused, naming the link. Runs only while placing, and only
    /// reads the cells being placed. This covers link plans too, for their own footprint; a link whose
    /// far landing would meet a marker is refused by its preflight (<see cref="LandingBlock.Planned"/>).
    /// </summary>
    [HarmonyPatch(typeof(GenConstruct), nameof(GenConstruct.CanPlaceBlueprintAt_NewTemp))]
    public static class Patch_GenConstruct_ABPlannedLandingPlacement
    {
        public static void Postfix(BuildableDef entDef, IntVec3 center, Rot4 rot, Map map,
            ref AcceptanceReport __result)
        {
            if (!__result.Accepted || map == null || !(entDef is ThingDef def))
            {
                return;
            }
            foreach (IntVec3 c in GenAdj.OccupiedRect(center, rot, def.Size))
            {
                // Explored cells only: an unexplored cell of a landing reveals nothing and refuses nothing.
                if (!c.InBounds(map) || c.Fogged(map))
                {
                    continue;
                }
                List<Thing> things = c.GetThingList(map);
                for (int i = 0; i < things.Count; i++)
                {
                    if (things[i] is PlannedLanding m && m.FarDef != null
                        && (GenSpawn.SpawningWipes(m.FarDef, def) || (def.IsEdifice() && !def.destroyable)))
                    {
                        __result = new AcceptanceReport(m.Describe());
                        return;
                    }
                }
            }
        }
    }
}

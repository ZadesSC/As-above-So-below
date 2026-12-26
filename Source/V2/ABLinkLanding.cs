using System;
using System.Linq;
using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>Why a link's far landing cannot be used.</summary>
    public enum LandingBlock
    {
        None,
        /// <summary>A player building or frame. The player can move it or move the link.</summary>
        PlayerBuilding,
        /// <summary>Something the link must not destroy and the player may not be able to
        /// remove: another faction's building, anything not deconstructible, a container holding
        /// a pawn, a quest thing.</summary>
        Protected,
        /// <summary>Another link already lands on this spot (issues #31).</summary>
        PairedLink,
        /// <summary>A steam geyser, which a geothermal generator would need.</summary>
        Geyser,
        /// <summary>A steam geyser under the link's own footprint, on its own floor.</summary>
        NearGeyser,
        /// <summary>A plan (blueprint or frame) of a building under the link's own footprint.</summary>
        NearPlan,
        /// <summary>The map has no levels.</summary>
        NotBanded,
        /// <summary>There is no level in the link's direction (or, for a shaft, no other level).</summary>
        NoLevel,
        /// <summary>A far footprint would leave its level (into a gutter or off the map).</summary>
        OutOfBand,
        /// <summary>Another link's planned landing (<see cref="PlannedLanding"/>) is here.</summary>
        Planned,

        /// <summary>A link going down would land on an open tile or a wall top. Not in orbit, where it
        /// gets a temporary bridge.</summary>
        NoGround,
    }

    /// <summary>The result of <see cref="ABLinkLanding.Check"/>.</summary>
    public sealed class LandingReport
    {
        public LandingBlock Reason;
        public Thing Blocker;
        public int BlockedBand = -1;
        public IntVec3 BlockedCell = IntVec3.Invalid;

        /// <summary>Every far-side cell that holds a blocker (for the placement overlay), each once.</summary>
        public readonly List<IntVec3> BlockedCells = new List<IntVec3>();

        private readonly HashSet<IntVec3> blockedSet = new HashSet<IntVec3>();

        internal void AddBlocked(IntVec3 c)
        {
            if (blockedSet.Add(c))
            {
                BlockedCells.Add(c);
            }
        }

        /// <summary>Per target band, the unpaired matching end to adopt instead of spawning.</summary>
        public readonly Dictionary<int, Building_ABStairs2> Adopt = new Dictionary<int, Building_ABStairs2>();

        /// <summary>The target bands that were checked, in order.</summary>
        public readonly List<int> Bands = new List<int>();

        /// <summary>True when part of a landing (footprint or apron) is still unexplored.</summary>
        public bool AnyFogged;

        /// <summary>For <see cref="LandingBlock.NoLevel"/>: the missing level is above.</summary>
        public bool NoLevelAbove;

        public bool Ok => Reason == LandingBlock.None;

        internal void Clear()
        {
            Reason = LandingBlock.None;
            Blocker = null;
            BlockedBand = -1;
            BlockedCell = IntVec3.Invalid;
            BlockedCells.Clear();
            blockedSet.Clear();
            Adopt.Clear();
            Bands.Clear();
            AnyFogged = false;
            NoLevelAbove = false;
        }

        /// <summary>A refusal that is about the link itself or the shape of the map, not about
        /// something standing on a landing.</summary>
        public bool AboutTheLink => Reason == LandingBlock.NotBanded || Reason == LandingBlock.NoLevel
            || Reason == LandingBlock.OutOfBand;

        /// <summary>The player-facing sentence for the first blocker.</summary>
        public string Message(Map map)
        {
            if (Ok)
            {
                return null;
            }
            int level = BlockedCell.IsValid ? ABBands.LevelOf(map, BlockedCell) : 0;
            string label = Blocker?.LabelShort ?? "?";
            switch (Reason)
            {
                case LandingBlock.PairedLink:
                    return "AB_LandingPairedLink".Translate(level);
                case LandingBlock.Geyser:
                    return "AB_LandingGeyser".Translate(level, label);
                case LandingBlock.NearPlan:
                    return "AB_LinkOverPlan".Translate(label);
                case LandingBlock.NearGeyser:
                    return "AB_LinkOverGeyser".Translate();
                case LandingBlock.NotBanded:
                    return "AB_NotBandedHere".Translate();
                case LandingBlock.NoLevel:
                    return (NoLevelAbove ? "AB_NoLevelAbove" : "AB_NoLevelBelow").Translate();
                case LandingBlock.Planned:
                    return (Blocker as PlannedLanding)?.Describe() ?? "AB_LandingBlocked".Translate(level, label);
                case LandingBlock.NoGround:
                    return "AB_LandingNoGround".Translate(level, level - 1);
                case LandingBlock.OutOfBand:
                    return "AB_LandingOutOfBand".Translate(level);
                default:
                    return "AB_LandingBlocked".Translate(level, label);
            }
        }
    }

    /// <summary>
    /// Issues #28 and #31: decides what a vertical link may do to the landing on the far floor.
    ///
    /// The far end used to be spawned with <c>WipeMode.Vanish</c> (the default of
    /// <c>GenSpawn.Spawn</c>), which deleted every edifice in the far footprint without a refund,
    /// and any link already standing there was adopted however it was paired. This classifier is
    /// the one place that sorts each thing on a landing into: dig it out (natural rock, ore), clear
    /// it with its yield (unowned ruins and debris), cancel it (a player blueprint), adopt it (an
    /// unpaired end of exactly the right link), leave it (items, pawns, plants, filth, conduits)
    /// or BLOCK.
    ///
    /// A floor or foundation planned where the landing would leave nothing to build it on blocks as well.
    /// Candidates for blocking are exactly the things vanilla's own spawn would wipe
    /// (<see cref="GenSpawn.SpawningWipes"/>), so modded edifices are covered with no list. Steam
    /// geysers are not edifices and are never wiped, but a link over one wastes it, so they block
    /// too (maintainer decision on #28).
    ///
    /// It is used at placement (visible cells only), by the construction gate (visible cells
    /// only), when a frame finishes (fog included) and when the far end is actually spawned (fog
    /// included). The cost is at most one footprint (25 cells for a vehicle ramp) per target band,
    /// and only for link defs.
    /// </summary>
    public static class ABLinkLanding
    {
        /// <summary>Refused frame completions since load. Read by the scenario tests to prove
        /// pawns do not loop on a refused frame.</summary>
        public static int RefusedCompletions;


        private static readonly Dictionary<ThingDef, bool> geyserLike = new Dictionary<ThingDef, bool>();

        public static bool IsLinkDef(BuildableDef def) =>
            def is ThingDef td && td.GetModExtension<ABBandStairsExt>() != null;

        /// <summary>The building spawned at the far end of <paramref name="linkDef"/>.</summary>
        public static ThingDef CounterpartDefFor(ThingDef linkDef)
        {
            ABBandStairsExt ext = linkDef?.GetModExtension<ABBandStairsExt>();
            string name = ext?.counterpartDef;
            if (string.IsNullOrEmpty(name))
            {
                // The far end travels the opposite way.
                name = (ext?.levelDelta ?? -1) < 0 ? "AB2_StairsUp" : "AB2_StairsDown";
            }
            return DefDatabase<ThingDef>.GetNamedSilentFail(name);
        }

        internal static ThingDef CounterpartStuff(ThingDef counterpart, ThingDef stuff) =>
            stuff ?? GenStuff.DefaultStuffFor(counterpart);

        /// <summary>The bands a link at <paramref name="origin"/> would land on.</summary>
        public static void TargetBands(ABBandMap bands, ThingDef linkDef, IntVec3 origin, List<int> into)
        {
            into.Clear();
            ABBandStairsExt ext = linkDef?.GetModExtension<ABBandStairsExt>();
            if (bands == null || !bands.Banded || ext == null)
            {
                return;
            }
            int from = bands.BandOf(origin);
            if (ext.linksAllLevels)
            {
                for (int i = 0; i < bands.bandCount; i++)
                {
                    if (i != from)
                    {
                        into.Add(i);
                    }
                }
            }
            else if (bands.BandExists(from + ext.levelDelta))
            {
                into.Add(from + ext.levelDelta);
            }
        }

        /// <summary>The far footprint of a link at <paramref name="origin"/> on band
        /// <paramref name="band"/>: the same in-band x/z and the origin's rotation.</summary>
        public static CellRect FarRect(ABBandMap bands, ThingDef counterpartDef, IntVec3 origin, Rot4 rot, int band) =>
            GenAdj.OccupiedRect(bands.Translate(origin, band), rot, counterpartDef.Size);

        /// <summary>
        /// The placement check, shared within a frame: the two <c>AllowsPlacing</c> calls a frame makes,
        /// <c>DrawGhost</c> and the cursor text all ask the same question for the same cell, so it is
        /// answered once per (map, def, cell, rotation, ignored thing, frame, tick, marker version). A
        /// different cell, a new frame, a game tick or any planned landing appearing or going is a fresh
        /// check, and so is any check made while handling a mouse click: placing a plan (single click or
        /// the end of a drag) always validates fresh, never from the cache.
        /// </summary>
        internal static LandingReport CheckForUI(Map map, ThingDef linkDef, IntVec3 origin, Rot4 rot, Thing ignore)
        {
            ABPlannedLandings comp = ABPlannedLandings.Of(map);
            LandingReport report = comp?.UiReport ?? new LandingReport();
            int frame = Time.frameCount;
            int tick = Find.TickManager?.TicksGame ?? 0;
            Event e = Event.current;
            bool clicking = e != null && (e.type == EventType.MouseDown || e.type == EventType.MouseUp);
            if (comp != null && !clicking && linkDef == comp.uiDef && origin == comp.uiOrigin && rot == comp.uiRot
                && ignore == comp.uiIgnore && frame == comp.uiFrame && tick == comp.uiTick
                && ABPlannedLandings.Version == comp.uiVersion && cacheGeneration == comp.uiGeneration)
            {
                return report;
            }
            report.Clear();
            Check(map, linkDef, origin, rot, seeThroughFog: false, ignore, Faction.OfPlayer, report, collectAll: true,
                wantFogHint: true);
            if (comp != null)
            {
                comp.uiDef = linkDef;
                comp.uiOrigin = origin;
                comp.uiRot = rot;
                comp.uiIgnore = ignore;
                comp.uiFrame = frame;
                comp.uiTick = tick;
                comp.uiVersion = ABPlannedLandings.Version;
                comp.uiGeneration = cacheGeneration;
            }
            return report;
        }

        /// <summary>Forget the cached placement check (for code that changes a map and re-checks within the
        /// same frame, such as tests and dev tools). The cache itself lives on each map's component.</summary>
        public static void InvalidatePlacementCache() => cacheGeneration++;

        private static int cacheGeneration;

        /// <param name="owner">The faction the link belongs to (or will): the player when placing, the
        /// blueprint's or frame's faction, or the spawned link's own. Things owned by anyone else are
        /// never adopted, dug out, cleared, cancelled or wiped.</param>
        public static LandingReport Check(Map map, ThingDef linkDef, IntVec3 origin, Rot4 rot, bool seeThroughFog,
            Thing ignore, Faction owner)
        {
            LandingReport report = new LandingReport();
            Check(map, linkDef, origin, rot, seeThroughFog, ignore, owner, report, collectAll: false);
            return report;
        }

        /// <summary>Upward links and shafts spanning all levels.</summary>
        public static bool Rises(ThingDef linkDef)
        {
            ABBandStairsExt ext = linkDef?.GetModExtension<ABBandStairsExt>();
            return ext != null && (ext.linksAllLevels || ext.levelDelta > 0);
        }

        /// <summary>
        /// THE ONE PREFLIGHT for a link at <paramref name="origin"/>. Placement, the construction gate,
        /// frame completion and the far-end spawn (including Retry) all call this and enforce exactly
        /// what it returns; the only difference between them is the fog rule. With
        /// <paramref name="seeThroughFog"/> false (placement, gate) unexplored cells are skipped: the
        /// player is never refused, and never accepted, on what fog hides. With it true (frame
        /// completion, spawn) every cell counts. In order:
        ///   1. the map has levels; 2. a level exists in the link's direction (a shaft needs any other
        ///   level); 3. every far footprint lies wholly inside its level and the map; 4. no steam geyser under
        ///   the link's own footprint; 5. every far footprint is classified (<see cref="Classify"/>).
        /// Whether the ground holds the near end is vanilla's own check.
        /// All destinations are checked before the caller creates any endpoint, so a refusal never leaves
        /// a partial connection. <paramref name="collectAll"/> keeps going after the first landing
        /// blocker so the overlay can mark every blocked cell.
        /// </summary>
        public static void Check(Map map, ThingDef linkDef, IntVec3 origin, Rot4 rot, bool seeThroughFog, Thing ignore,
            Faction owner, LandingReport report, bool collectAll, bool wantFogHint = false)
        {
            ABBandMap bands = ABBands.CompOf(map);
            ThingDef cpDef = CounterpartDefFor(linkDef);
            if (bands == null || !bands.Banded || cpDef == null || linkDef == null)
            {
                report.Reason = LandingBlock.NotBanded;
                return;
            }
            ABBandStairsExt ext = linkDef.GetModExtension<ABBandStairsExt>();
            TargetBands(bands, linkDef, origin, report.Bands);
            if (report.Bands.Count == 0)
            {
                report.Reason = LandingBlock.NoLevel;
                report.NoLevelAbove = ext != null && !ext.linksAllLevels && ext.levelDelta > 0;
                return;
            }

            CellRect own = GenAdj.OccupiedRect(origin, rot, linkDef.Size);
            for (int b = 0; b < report.Bands.Count; b++)
            {
                int band = report.Bands[b];
                CellRect far = FarRect(bands, cpDef, origin, rot, band);
                CellRect level = bands.RectOfBand(band);
                if (!far.InBounds(map) || !level.Contains(new IntVec3(far.minX, 0, far.minZ))
                    || !level.Contains(new IntVec3(far.maxX, 0, far.maxZ)))
                {
                    report.Reason = LandingBlock.OutOfBand;
                    report.BlockedBand = band;
                    report.BlockedCell = bands.Translate(origin, band);
                    return;
                }
            }

            {
                foreach (IntVec3 c in own)
                {
                    if (!c.InBounds(map) || (!seeThroughFog && c.Fogged(map)))
                    {
                        continue;
                    }
                    List<Thing> here = c.GetThingList(map);
                    for (int i = 0; i < here.Count; i++)
                    {
                        // A geyser (vanilla lets an edifice cover one) or a plan of a building (vanilla lets a door -
                        // and so a link - be placed over a wall plan, replacing it).
                        bool geyser = IsGeyserLike(here[i].def);
                        if (here[i] == ignore || (!geyser && !IsBuildingPlan(here[i])))
                        {
                            continue;
                        }
                        if (report.Reason == LandingBlock.None)
                        {
                            report.Reason = geyser ? LandingBlock.NearGeyser : LandingBlock.NearPlan;
                            report.Blocker = here[i];
                            report.BlockedBand = bands.BandOf(origin);
                            report.BlockedCell = c;
                        }
                        report.AddBlocked(c);
                        if (!collectAll)
                        {
                            return;
                        }
                    }
                }
            }

            for (int b = 0; b < report.Bands.Count; b++)
            {
                int band = report.Bands[b];
                IntVec3 farPos = bands.Translate(origin, band);
                CellRect far = FarRect(bands, cpDef, origin, rot, band);
                // Only the placement cursor shows the "leads into unexplored ground" hint, so only it pays for
                // scanning the landing (25 cells for a vehicle ramp).
                if (wantFogHint && !report.AnyFogged)
                {
                    foreach (IntVec3 c in Building_ABStairs2.LandingApron(map, far, cpDef))
                    {
                        if (c.Fogged(map))
                        {
                            report.AnyFogged = true;
                            break;
                        }
                    }
                }
                // The apron (the ring dug out around the landing for its approach): a plan of a building there would
                // be built across the approach, so it blocks like one on the landing. Nothing else in the apron is
                // touched except rock, which is dug out.
                foreach (IntVec3 c in Building_ABStairs2.LandingApron(map, far, cpDef))
                {
                    if (far.Contains(c) || (!seeThroughFog && c.Fogged(map)) || !bands.RectOfBand(band).Contains(c))
                    {
                        continue;
                    }
                    List<Thing> inApron = c.GetThingList(map);
                    for (int i = 0; i < inApron.Count; i++)
                    {
                        Thing t = inApron[i];
                        if (t == ignore || !IsBuildingPlan(t))
                        {
                            continue;
                        }
                        if (report.Reason == LandingBlock.None)
                        {
                            report.Reason = t.Faction == Faction.OfPlayer ? LandingBlock.PlayerBuilding : LandingBlock.Protected;
                            report.Blocker = t;
                            report.BlockedBand = band;
                            report.BlockedCell = c;
                        }
                        report.AddBlocked(c);
                        if (!collectAll)
                        {
                            return;
                        }
                    }
                }
                foreach (IntVec3 c in far)
                {
                    if (!seeThroughFog && c.Fogged(map))
                    {
                        continue;
                    }
                    Building_ABStairs2 matchingEnd = null;
                    LandingBlock cellReason = LandingBlock.None;
                    Thing blocker = null;
                    TerrainDef ground = map.terrainGrid.TerrainAt(c);
                    bool open = band < bands.BandOf(origin) && ABBands.SeesThrough(ground);
                    bool vacuum = ABOrbitRules.InVacuum(map);
                    bool bridged = open && vacuum || ground == ABDefOf.AB_TemporaryBridge;
                    List<Thing> things = c.GetThingList(map);
                    for (int i = 0; i < things.Count; i++)
                    {
                        Thing t = things[i];
                        if (t == ignore)
                        {
                            continue;
                        }
                        LandingBlock why = Classify(t, cpDef, farPos, rot, ignore, owner, out Building_ABStairs2 adopt);
                        if (adopt != null)
                        {
                            matchingEnd = adopt;
                            continue;
                        }
                        // Vanilla cancels a plan the landing's new terrain can't take: a temporary bridge takes bridges
                        // and what needs no ground, a rooftop no bridges. A bridge must also be able to hold the link.
                        if (why == LandingBlock.None && t.def.entityDefToBuild is BuildableDef plan
                            && (bridged ? plan.terrainAffordanceNeeded != null
                                    && !ABDefOf.AB_TemporaryBridge.affordances.Contains(plan.terrainAffordanceNeeded)
                                    || plan is TerrainDef floor && !floor.affordances.Contains(cpDef.terrainAffordanceNeeded)
                                : plan is TerrainDef && ground == TerrainDefOf.Space))
                            why = LandingBlock.Protected;
                        if (why != LandingBlock.None && cellReason == LandingBlock.None)
                        {
                            cellReason = why;
                            blocker = t;
                        }
                    }
                    if (cellReason == LandingBlock.None && open && !vacuum)
                        cellReason = LandingBlock.NoGround;
                    if (matchingEnd != null && (collectAll || cellReason == LandingBlock.None))
                        report.Adopt[band] = matchingEnd;
                    if (cellReason == LandingBlock.None)
                        continue;
                    if (report.Reason == LandingBlock.None)
                    {
                        report.Reason = cellReason;
                        report.Blocker = blocker;
                        report.BlockedBand = band;
                        report.BlockedCell = c;
                    }
                    report.AddBlocked(c);
                    if (!collectAll)
                        return;
                }
            }
        }

        /// <summary>One thing on a far footprint. Returns None for anything the link may dig out,
        /// clear, cancel or leave; sets <paramref name="adopt"/> for a matching unpaired end.</summary>
        public static LandingBlock Classify(Thing t, ThingDef cpDef, IntVec3 farPos, Rot4 rot, Thing self,
            Faction owner, out Building_ABStairs2 adopt)
        {
            adopt = null;
            // A planned landing: our own (this plan's) is fine; another link's reserves the cells.
            if (t is PlannedLanding planned)
            {
                return planned.Source == null || planned.Source == self ? LandingBlock.None : LandingBlock.Planned;
            }
            // A quest's thing is never adopted, cancelled, cleared, dug out or wiped. Pawns and items are
            // exempt because the link never touches them (they stay where they are), so a quest pawn or
            // reward standing on the landing does not block it.
            if (!t.questTags.NullOrEmpty() && t.def.category != ThingCategory.Pawn && t.def.category != ThingCategory.Item)
            {
                return LandingBlock.Protected;
            }
            // Ownership, one rule for every branch below: a thing owned by a faction other than the link's
            // owner is never adopted, dug out, cleared, cancelled or wiped. It blocks - as the player's own
            // building if it is the player's, otherwise as protected. Things the link leaves untouched (pawns,
            // items, a conduit or floor plan it stands over) are exempt, as they are from every other rule.
            if (t.Faction != null && t.Faction != owner && LinkWouldAct(t, cpDef))
            {
                return t.Faction == Faction.OfPlayer ? LandingBlock.PlayerBuilding : LandingBlock.Protected;
            }
            if (t is Building_ABStairs2 link)
            {
                // Adopt only exactly the end this link would have spawned, and only if nothing else
                // owns it. An elevator's shaft members are shared by design.
                bool shaft = link.LinksAllLevels;
                if (link.def == cpDef && link.Position == farPos && link.Rotation == rot
                    && (shaft || !HasLiveCounterpart(link, self)))
                {
                    // Only an end with the same owner (a player ladder's broken end, or two factionless ends)
                    // is adopted: an adopted end is destroyed with its partner, so taking anyone else's -
                    // including a factionless one from map generation - would let removing ours delete theirs.
                    if (link.Faction != owner)
                    {
                        return LandingBlock.Protected;
                    }
                    adopt = link;
                    return LandingBlock.None;
                }
                return LandingBlock.PairedLink;
            }
            ThingDef def = t.def;
            if (IsGeyserLike(def))
            {
                return LandingBlock.Geyser;
            }
            if (IsDiggable(t))
            {
                return LandingBlock.None; // dug out with its mining yield
            }
            if (t is Blueprint)
            {
                // A plan of something the link stands over (a conduit, a floor) is left alone and is built under
                // it later. Any plan of a building is refused - the player's own too: placing a link never
                // cancels a plan.
                if (!IsBuildingPlan(t))
                {
                    return LandingBlock.None;
                }
                return t.Faction == Faction.OfPlayer ? LandingBlock.PlayerBuilding : LandingBlock.Protected;
            }
            if (t is Frame)
            {
                // A frame of something the link can stand over (a conduit, a floor) is left alone. A frame of a
                // building is always refused, even one vanilla's spawn would not wipe (a non-destroyable def):
                // the far end never spawns over a plan.
                if (!IsBuildingPlan(t) && !GenSpawn.SpawningWipes(cpDef, def))
                {
                    return LandingBlock.None;
                }
                return t.Faction == Faction.OfPlayer ? LandingBlock.PlayerBuilding : LandingBlock.Protected;
            }
            if (def.category != ThingCategory.Building)
            {
                return LandingBlock.None; // items, pawns, plants, filth
            }
            bool wiped = GenSpawn.SpawningWipes(cpDef, def);
            if (!wiped && !(def.IsEdifice() && !def.destroyable))
            {
                return LandingBlock.None; // conduits and other things the link can stand over
            }
            if (t.Faction == Faction.OfPlayer)
            {
                return LandingBlock.PlayerBuilding;
            }
            return IsClearableRuin(t) ? LandingBlock.None : LandingBlock.Protected;
        }

        /// <summary>An unowned building the player could deconstruct themselves and which holds
        /// nothing dangerous: ruin walls, ancient debris, empty caskets. Deliberately not
        /// <c>Building.DeconstructibleBy</c>, which says yes to everything in god mode.</summary>
        public static bool IsClearableRuin(Thing t)
        {
            if (t.Faction != null || !t.def.destroyable || t.def.building == null)
            {
                return false;
            }
            if (!t.questTags.NullOrEmpty())
            {
                return false;
            }
            if (HoldsPawn(t))
            {
                return false;
            }
            if (t is ThingWithComps twc)
            {
                List<ThingComp> comps = twc.AllComps;
                for (int i = 0; i < comps.Count; i++)
                {
                    if (comps[i].CompForceDeconstructable())
                    {
                        return true;
                    }
                }
            }
            if (!t.def.building.IsDeconstructible)
            {
                return false;
            }
            if (t.def.building.alwaysDeconstructible)
            {
                return true;
            }
            return t is Building b && b.ClaimableBy(Faction.OfPlayer).Accepted;
        }

        /// <summary>Rock a pawn could mine: natural rock and ore, and unowned mineables such as the
        /// collapsed rocks a cave-in leaves. Dug out with their mining yield. Anything with quest tags is
        /// protected instead: on a footprint it blocks like any protected thing, in an apron it is left
        /// standing.</summary>
        public static bool IsDiggable(Thing t)
        {
            if (t?.def.building == null || !t.questTags.NullOrEmpty())
            {
                return false;
            }
            // Owned rock (any faction) is someone's building: it goes through the ownership rules instead.
            return t.Faction == null && (t.def.building.isNaturalRock || t is Mineable);
        }

        /// <summary>A blueprint or frame of a building (an edifice): what a link refuses to be placed on or next to.
        /// Plans of things a link stands over - conduits, floors - are not.</summary>
        public static bool IsBuildingPlan(Thing t) =>
            (t is Blueprint || t is Frame) && t.def.entityDefToBuild is ThingDef planned && planned.IsEdifice();

        /// <summary>Whether <paramref name="t"/> is something the link would have to act on to land: adopt it (a
        /// link), or clear or wipe it (a building or frame its spawn would wipe, or an undestroyable edifice it
        /// cannot share a cell with) - or a blueprint of a building, which is refused rather than cancelled. Used by the
        /// ownership rule: such a thing owned by another faction blocks. Pawns, items, plants and filth are never
        /// owned-and-touched; conduits and floor plans are stood over.</summary>
        public static bool LinkWouldAct(Thing t, ThingDef cpDef)
        {
            if (t is Building_ABStairs2)
            {
                return true;
            }
            if (t is Blueprint)
            {
                return IsBuildingPlan(t);
            }
            if (t.def.category != ThingCategory.Building)
            {
                return false;
            }
            return GenSpawn.SpawningWipes(cpDef, t.def) || (t.def.IsEdifice() && !t.def.destroyable);
        }

        public static bool HoldsPawn(Thing t)
        {
            if (!(t is IThingHolder holder))
            {
                return false;
            }
            ThingOwner held = holder.GetDirectlyHeldThings();
            if (held == null)
            {
                return false;
            }
            for (int i = 0; i < held.Count; i++)
            {
                if (held[i] is Pawn)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>A steam geyser, or anything a geothermal-style building (a def with
        /// <see cref="PlaceWorker_OnSteamGeyser"/>) lists as its related build.</summary>
        public static bool IsGeyserLike(ThingDef def)
        {
            if (def == null || def.category != ThingCategory.Building)
            {
                return false;
            }
            if (geyserLike.TryGetValue(def, out bool known))
            {
                return known;
            }
            bool result = def == ThingDefOf.SteamGeyser || typeof(Building_SteamGeyser).IsAssignableFrom(def.thingClass);
            List<ThingDef> related = def.building?.relatedBuildCommands;
            if (!result && related != null)
            {
                for (int i = 0; i < related.Count && !result; i++)
                {
                    List<System.Type> workers = related[i]?.placeWorkers;
                    if (workers == null)
                    {
                        continue;
                    }
                    for (int j = 0; j < workers.Count; j++)
                    {
                        if (workers[j] != null && typeof(PlaceWorker_OnSteamGeyser).IsAssignableFrom(workers[j]))
                        {
                            result = true;
                            break;
                        }
                    }
                }
            }
            geyserLike[def] = result;
            return result;
        }

        /// <summary>Any live counterpart other than <paramref name="except"/>.</summary>
        public static bool HasLiveCounterpart(Building_ABStairs2 link, Thing except)
        {
            IReadOnlyList<Building_ABStairs2> cps = link.Counterparts;
            for (int i = 0; i < cps.Count; i++)
            {
                if (cps[i] != null && cps[i] != except && cps[i].Spawned)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Prepares a validated far footprint for spawning: clears unowned ruins with their deconstruct yield. Yield and contents are placed on the same
        /// band, off the footprint.
        /// </summary>
        internal static void ClearFootprint(Map map, ABBandMap bands, CellRect far, int band, ThingDef cpDef, Faction owner)
        {
            CellRect bandRect = bands.RectOfBand(band);
            System.Predicate<IntVec3> onBand = c => bandRect.Contains(c) && !bands.InGutter(c) && !far.Contains(c);
            List<Thing> doomed = new List<Thing>();
            foreach (IntVec3 c in far)
            {
                List<Thing> things = c.GetThingList(map);
                for (int i = 0; i < things.Count; i++)
                {
                    Thing t = things[i];
                    // Plans are never cancelled here: the preflight refuses any plan of a building, and conduit or
                    // floor plans stay and are built under the link.
                    if (t is Blueprint || t is Building_ABStairs2 || t is Frame || t.def.category != ThingCategory.Building
                        || IsDiggable(t) || IsGeyserLike(t.def))
                    {
                        continue;
                    }
                    if (GenSpawn.SpawningWipes(cpDef, t.def) && IsClearableRuin(t) && !doomed.Contains(t))
                    {
                        doomed.Add(t);
                    }
                }
            }
            for (int i = 0; i < doomed.Count; i++)
            {
                Thing t = doomed[i];
                if (t.Destroyed)
                {
                    continue;
                }
                IntVec3 at = t.Position;
                CellRect rect = t.OccupiedRect();
                if (t is IThingHolder holder)
                {
                    holder.GetDirectlyHeldThings()?.TryDropAll(at, map, ThingPlaceMode.Near, null, onBand);
                }
                GenLeaving.DoLeavingsFor(t, map, DestroyMode.Deconstruct, rect, onBand);
                t.Destroy(DestroyMode.Vanish);
                ABLog.Dev("V2: link landing cleared " + t.def.defName + " at " + at + " with its deconstruct yield.");
            }
        }

        /// <summary>
        /// Digs out one natural rock with the yield vanilla mining gives: its
        /// <c>mineableThing</c> (ore, or a rock chunk), rolled against <c>mineableDropChance</c>,
        /// with <c>EffectiveMineableYield</c> as a full-yield miner would get it. Vanilla's own path
        /// (<c>Mineable.Destroy(KillFinalize)</c>) needs a pawn's accumulated mining damage, gives a
        /// single unit without one, and can drop it on another band, so this mirrors it instead.
        ///
        /// PLACED AS VANILLA MINING PLACES IT (#40 review): each stack-limit stack goes through
        /// GenPlace.TryPlaceThing(Near) from the dug cell on the far floor, then from the near link on its own floor,
        /// each with a validator that keeps it on that floor's band, out of the gutter, off both link tiles and off
        /// planned landings. What neither placement takes is not spawned - exactly as vanilla mining with no room -
        /// and a message names the amount. This never spawns onto an occupied cell, so no existing item is ever
        /// displaced or destroyed.
        /// </summary>
        internal static void Excavate(Building rock, Map map, ABBandMap bands, CellRect bandRect, CellRect footprint,
            CellRect nearFootprint)
        {
            ThingDef def = rock.def;
            IntVec3 at = rock.Position;
            rock.Destroy(DestroyMode.Vanish);
            BuildingProperties b = def.building;
            if (b?.mineableThing == null || Rand.Value > b.mineableDropChance)
            {
                return;
            }
            IntVec3 nearAt = nearFootprint.Area > 0 ? nearFootprint.CenterCell : IntVec3.Invalid;
            int nearBand = nearAt.IsValid && nearAt.InBounds(map) ? bands.BandOf(nearAt) : -1;
            CellRect nearRect = nearBand >= 0 ? bands.RectOfBand(nearBand) : CellRect.Empty;
            ThingDef yieldDef = b.mineableThing;
            // ONE rotation for the placement and its check (review): passed explicitly to GenPlace, and the validator
            // scans the rect the yield will really occupy at it.
            Rot4 rot = yieldDef.defaultPlacingRot;
            bool Allowed(IntVec3 c, CellRect rect) => YieldSpotAllowed(map, bands, yieldDef, rot, c, rect, footprint, nearFootprint);

            int remaining = Mathf.Max(1, b.EffectiveMineableYield);
            int limit = Mathf.Max(1, b.mineableThing.stackLimit);
            int lost = 0;
            while (remaining > 0)
            {
                Thing stack = ThingMaker.MakeThing(b.mineableThing);
                stack.stackCount = Mathf.Min(remaining, limit);
                remaining -= stack.stackCount;
                if (GenPlace.TryPlaceThing(stack, at, map, ThingPlaceMode.Near, null, c => Allowed(c, bandRect), rot))
                {
                    continue;
                }
                // A part placed above is spawned; what is left in `stack` was not.
                if (nearBand >= 0 && !stack.Destroyed && stack.stackCount > 0
                    && GenPlace.TryPlaceThing(stack, nearAt, map, ThingPlaceMode.Near, null, c => Allowed(c, nearRect), rot))
                {
                    continue;
                }
                if (!stack.Spawned && !stack.Destroyed)
                {
                    lost += stack.stackCount;
                }
            }
            if (lost > 0)
            {
                YieldNotPlaced += lost;
                Messages.Message("AB_NoRoomForYield".Translate(lost, b.mineableThing.label), new TargetInfo(at, map),
                    MessageTypeDefOf.NeutralEvent, historical: false);
            }
        }

        /// <summary>
        /// Whether excavation yield may be placed with its origin at <paramref name="c"/>: on the given floor's band, out
        /// of the gutter, off both link tiles, and - over every cell it would occupy - on no planned landing and over
        /// nothing it would WIPE. A modded yield that is impassable with surfaceType None wipes the items under it
        /// (GenSpawn.SpawningWipes), and GenPlace spawns with WipeMode.Vanish, so a storage cell whose own spot check
        /// accepts it would lose its items (#40 review).
        /// </summary>
        internal static bool YieldSpotAllowed(Map map, ABBandMap bands, ThingDef yieldDef, Rot4 rot, IntVec3 c, CellRect rect,
            CellRect footprint, CellRect nearFootprint)
        {
            // Every cell the yield would occupy - not just its origin - must be on the floor's band, out of the gutter,
            // off both link tiles and any other link's, on no planned landing and over nothing it would wipe. At the placing rotation; and
            // since GenSpawn replaces that rotation with a random one for a def with randomizeRotationOnSpawn, at all four
            // for such a def when it is not 1x1.
            bool random = yieldDef.randomizeRotationOnSpawn && (yieldDef.size.x != 1 || yieldDef.size.z != 1);
            for (int r = 0; r < 4; r++)
            {
                Rot4 at = random ? new Rot4(r) : rot;
                if (!CellsAllowed(map, bands, yieldDef, GenAdj.OccupiedRect(c, at, yieldDef.size), rect, footprint, nearFootprint))
                {
                    return false;
                }
                if (!random)
                {
                    break;
                }
            }
            return true;
        }

        private static bool CellsAllowed(Map map, ABBandMap bands, ThingDef yieldDef, CellRect occupied, CellRect rect,
            CellRect footprint, CellRect nearFootprint)
        {
            foreach (IntVec3 cell in occupied)
            {
                if (!cell.InBounds(map) || !rect.Contains(cell) || bands.InGutter(cell)
                    || footprint.Contains(cell) || nearFootprint.Contains(cell))
                {
                    return false;
                }
                List<Thing> things = cell.GetThingList(map);
                for (int i = 0; i < things.Count; i++)
                {
                    // Any link's tile - not only this link's: a second link carved beside a first must not drop its
                    // yield into the first one's doorway.
                    if (things[i] is PlannedLanding || things[i] is Building_ABStairs2
                        || GenSpawn.SpawningWipes(yieldDef, things[i].def))
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        /// <summary>Units of excavation yield that found no room and were not spawned, as vanilla mining (runtime only;
        /// read by the scenario tests).</summary>
        public static int YieldNotPlaced;

    }
}

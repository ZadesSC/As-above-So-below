using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>Direction a V2 stairwell travels, in levels. +1 up, -1 down.</summary>
    public class ABBandStairsExt : DefModExtension
    {
        public int levelDelta = -1;

        /// <summary>defName of the building spawned at the far end. Lets ladders pair with
        /// ladders and stairs with stairs instead of everything collapsing to one type.</summary>
        public string counterpartDef;

        /// <summary>The elevator: one car on every level of the column instead of a single far end. Each car is a
        /// counterpart of all the others, but pawns cross only between cars on adjacent floors. levelDelta is ignored
        /// when set.</summary>
        public bool linksAllLevels;

        /// <summary>Animals can't use this link when the player's setting says so (ABLadderAccess).</summary>
        public bool isLadder;

        /// <summary>Ticks a pawn is held at the mouth before crossing (native routing's portal delay). 0 uses this
        /// mod's value for its own links, and the stairs value for another mod's directional link. Ignored for an
        /// elevator.</summary>
        public int portalDelayTicks;

        /// <summary>
        /// WHERE THE ART'S OPENING IS, one entry per rotation in Rot4 order (north, east,
        /// south, west). Each is the landing tile as (dx,dz) from the footprint's SOUTH-WEST
        /// corner, always one step OUTSIDE the open edge - so a 2x2 rotated south, opening
        /// north, is (1,2).
        ///
        /// ⚠ TAGGED BY HAND IN Tools/LinkApproachTagger.html AND THAT IS NOT LAZINESS. The
        /// open side is a property of the PNG, and §77c records that some of these sprites
        /// disagree with their own rotation (the grand staircase's east/west are the north
        /// composition unrotated). Rotation math cannot see that; a human looking at the
        /// sprite can.
        ///
        /// ⚠ OPTIONAL. Omit it, give it the wrong length, or name a cell that is not
        /// edge-adjacent, and ABLinkApproach falls back to the derived default, which is the
        /// pre-table behaviour exactly. Nothing breaks; the arrival is just placed by
        /// rotation instead of by art.
        /// </summary>
        public List<IntVec2> approachCells;
    }

    /// <summary>
    /// V2 stairwell. Replaces V1's Building_ABStairs entirely.
    ///
    /// Subclasses Building_Door because a door cell is the only thing that becomes a
    /// RegionType.Portal region, and Portal is what lets ABWormhole join two bands
    /// without merging their rooms, temperatures or vacuum. The connector stays open,
    /// and native routing still checks whether either end is forbidden to the pawn.
    ///
    /// Spawning one does four things: carve a landing on the far side, spawn the
    /// counterpart directly above/below (bands are aligned 1:1, so the far cell is the
    /// same in-band x/z), join the pair with a wormhole RegionLink, and mark the target
    /// band open. From that moment the two bands are ONE connectivity graph and vanilla
    /// does the rest - hauling, work scanning, needs, prisoners, everything.
    /// </summary>
    public class Building_ABStairs2 : Building_Door
    {
        /// <summary>Every far end this link connects to. Stairs and ladders have exactly
        /// one; the elevator has one per other level of the column, which pawns reach floor by floor.</summary>
        private List<Building_ABStairs2> counterparts = new List<Building_ABStairs2>();

        public IReadOnlyList<Building_ABStairs2> Counterparts => counterparts;

        public bool AnyLiveCounterpart => ABLinkLanding.HasLiveCounterpart(this, null);

        /// <summary>The end a camera-jump or go-order should prefer: the one on the band the
        /// player is looking at (they are looking at where they want to go), else the first
        /// live one.</summary>
        public Building_ABStairs2 BestCounterpartFor(int viewBand)
        {
            Building_ABStairs2 first = null;
            for (int i = 0; i < counterparts.Count; i++)
            {
                Building_ABStairs2 cp = counterparts[i];
                if (cp == null || !cp.Spawned)
                {
                    continue;
                }
                if (first == null)
                {
                    first = cp;
                }
                ABBandMap bands = ABBands.CompOf(cp.Map);
                if (bands != null && bands.BandOf(cp.Position) == viewBand)
                {
                    return cp;
                }
            }
            return first;
        }

        internal void AddCounterpart(Building_ABStairs2 cp)
        {
            if (cp != null && cp != this && !counterparts.Contains(cp))
            {
                counterparts.Add(cp);
            }
        }

        /// <summary>Guards the recursive spawn: the counterpart must not try to build its
        /// own counterpart back again.</summary>
        /// <summary>The far end this mod is spawning right now (after its landing preflight passed), or null. Scoped
        /// to that one instance: a link spawned re-entrantly from a callback during it is treated normally.</summary>
        private static Thing counterpartInSpawn;

        /// <summary>Whether <paramref name="t"/> is the far end this mod is spawning right now.</summary>
        internal static bool IsCounterpartInSpawn(Thing t) => t != null && t == counterpartInSpawn;

        /// <summary>Guards shaft collapse: destroying one member destroys them all, and
        /// each of those DeSpawns must not re-enter the collapse.</summary>
        private static bool collapsingShaft;

        // Footprints of the ends that have gone in the current removal.
        private static readonly List<CellRect> vacated = new List<CellRect>();

        private ABBandStairsExt ext;

        public ABBandStairsExt Ext => ext ?? (ext = def.GetModExtension<ABBandStairsExt>());

        public int LevelDelta => Ext?.levelDelta ?? -1;

        public bool LinksAllLevels => Ext?.linksAllLevels ?? false;

        public bool IsLadder => Ext?.isLadder ?? false;

        protected override bool AlwaysOpen => true;

        // Links stay open. This is what lets every pawn ride an elevator, as on stairs and ladders. It also skips
        // vanilla's nearby-pawn scan in WillCloseSoon.
        public override bool FreePassage => Open;

        public override bool PawnCanOpen(Pawn p)
        {
            if (base.PawnCanOpen(p))
            {
                return true;
            }

            return p != null && p.RaceProps != null && p.RaceProps.Animal && !p.RaceProps.predator && p.Faction == null && !p.InAggroMentalState && !p.HostileTo(this);
        }

        /// <summary>No sliding door halves. The def uses MapMeshOnly so the graphic is
        /// PRINTED like any other building - which also means a stairwell on the surface
        /// shows up in the sky level's see-below view, where a RealtimeOnly door would
        /// not.</summary>
        protected override bool CanDrawMovers => false;

        /// <summary>Large enough that TicksTillFullyOpened clamps to 0 forever. Survives
        /// the Normal ticker: the open branch of Building_Door.Tick only increments
        /// ticksSinceOpen while it is BELOW TicksToOpenNow, and the closed branch (the
        /// only place it decays) is unreachable because AlwaysOpen keeps links from ever
        /// closing. Set once, holds forever.</summary>
        private const int AlreadyFullyOpen = 100000;

        public override void SpawnSetup(Map map, bool respawningAfterLoad)
        {
            base.SpawnSetup(map, respawningAfterLoad);

            // AlwaysOpen prevents closing. Initialize the door fully open so the
            // path follower never waits for an opening animation on approach.
            openInt = true;
            ticksSinceOpen = AlreadyFullyOpen;

            if (respawningAfterLoad || (GravshipPlacementUtility.placingGravship && counterparts.Count > 0))
            {
                // The second end to spawn restores the runtime link for a saved or packed pair. Link skips elevator cars
                // that are not on adjacent floors.
                for (int i = 0; i < counterparts.Count; i++)
                {
                    if (counterparts[i] != null && counterparts[i].Spawned)
                    {
                        ABWormhole.Link(this, counterparts[i]);
                    }
                }
                return;
            }
            if (counterpartInSpawn == this)
            {
                return;
            }
            TryEstablish(map);
        }

        /// <summary>
        /// Connects this link. Issue #28: every landing is validated (fog included) BEFORE
        /// anything is carved or spawned. If any landing is blocked - only reachable through dev
        /// spawns, map generation, tests or other mods, because placement, the construction gate
        /// and frame completion all refuse it first - nothing is connected and nothing is carved:
        /// the link stands "Not connected" with a message and a Retry connection button. For the
        /// elevator this is all or nothing, never a partial shaft.
        /// </summary>
        internal bool TryEstablish(Map map)
        {
            ABBandMap aBBandMap = ABBands.CompOf(map);
            if (aBBandMap == null || !aBBandMap.Banded)
            {
                Messages.Message("AB_StairsNoBands".Translate(), MessageTypeDefOf.RejectInput, historical: false);
                return false;
            }

            // The shared preflight, through fog (ABLinkLanding.Check): the same rules placement, the
            // construction gate and frame completion enforce, for every destination, before any endpoint
            // is created. A refusal connects nothing - never part of a shaft.
            LandingReport report = ABLinkLanding.Check(map, def, Position, Rotation, seeThroughFog: true, this, Faction);
            if (!report.Ok)
            {
                lastBlock = report.Message(map);
                ABLog.Dev("V2: " + def.defName + " at " + Position + " not connected: " + lastBlock);
                Messages.Message("AB_LinkNotConnected".Translate(LabelCap, lastBlock),
                    new LookTargets(new TargetInfo[] { this, report.Blocker ?? (Thing)this }),
                    MessageTypeDefOf.RejectInput, historical: false);
                return false;
            }
            // Nearest first: a stop turns the open tile above it into a wall top, which cancels a bridge planned
            // there unless the temporary bridge is already in place.
            int from = aBBandMap.BandOf(Position);
            List<int> targets = report.Bands.OrderBy(band => Math.Abs(band - from)).ToList();

            // The far end must land in the rotation its landing was validated for. That is pinned inside
            // GenSpawn.Spawn (Patch_GenSpawn_ABLinkCancelsPlans); if another mod's patch kept the pin from
            // applying, a far-end def that rolls its rotation on spawn could land on a footprint nobody checked
            // and wipe what is there. Only a new end is spawned (an adopted one is not), so this applies only if
            // some band needs one, and refuses the whole connection - every elevator stop - before anything is
            // cleared, carved or spawned.
            if (!Patch_GenSpawn_ABLinkCancelsPlans.RotationPinned && FarEndMayRollOffFootprint()
                && targets.Any(band => !report.Adopt.TryGetValue(band, out Building_ABStairs2 a) || a == null))
            {
                lastBlock = "AB_LinkRotationUnpinned".Translate();
                ABLog.Dev("V2: " + def.defName + " at " + Position + " not connected: " + lastBlock);
                Messages.Message("AB_LinkNotConnectedPatch".Translate(LabelCap, lastBlock), this,
                    MessageTypeDefOf.RejectInput, historical: false);
                return false;
            }
            lastBlock = null;

            List<Building_ABStairs2> list2 = new List<Building_ABStairs2>();
            for (int j = 0; j < targets.Count; j++)
            {
                int num2 = targets[j];
                report.Adopt.TryGetValue(num2, out Building_ABStairs2 adopt);
                Building_ABStairs2 building_ABStairs = EstablishEnd(map, aBBandMap, num2, adopt);
                if (building_ABStairs != null)
                {
                    AddCounterpart(building_ABStairs);
                    building_ABStairs.AddCounterpart(this);
                    ABWormhole.Link(this, building_ABStairs);
                    aBBandMap.Open(num2);
                    list2.Add(building_ABStairs);
                }
            }

            for (int k = 0; k < list2.Count; k++)
            {
                for (int l = k + 1; l < list2.Count; l++)
                {
                    list2[k].AddCounterpart(list2[l]);
                    list2[l].AddCounterpart(list2[k]);
                    ABWormhole.Link(list2[k], list2[l]);
                }
            }
            // Listed by level.
            counterparts.SortBy(end => aBBandMap.BandOf(end.Position));
            return list2.Count > 0;
        }

        /// <summary>Whether the far end's def rolls a random rotation on spawn and some rotation would give it a
        /// different footprint from the validated one. A 1x1 or odd square end covers the same cells in every
        /// rotation; an even square (GenAdj shifts it by rotation) or a rectangle does not.</summary>
        private bool FarEndMayRollOffFootprint()
        {
            ThingDef cp = CounterpartDef();
            if (cp == null || !cp.randomizeRotationOnSpawn)
            {
                return false;
            }
            CellRect validated = GenAdj.OccupiedRect(Position, Rotation, cp.Size);
            for (int r = 0; r < 4; r++)
            {
                if (GenAdj.OccupiedRect(Position, new Rot4(r), cp.Size) != validated)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>Why the last connection attempt was refused (runtime only, not saved).</summary>
        private string lastBlock;

        /// <summary>Spawn or adopt the far end on a validated footprint, clearing ruins and digging out rock.</summary>
        private Building_ABStairs2 EstablishEnd(Map map, ABBandMap bands, int targetBand, Building_ABStairs2 adopt)
        {
            IntVec3 intVec = bands.Translate(Position, targetBand);
            if (!intVec.InBounds(map))
            {
                return null;
            }

            ThingDef thingDef = CounterpartDef();
            if (thingDef == null)
            {
                Log.Error("[As above, So below] V2: no counterpart stairs def for " + def.defName + ".");
                return null;
            }

            Building_ABStairs2 building_ABStairs = adopt;
            CellRect footprint = building_ABStairs?.OccupiedRect() ?? GenAdj.OccupiedRect(intVec, Rotation, thingDef.Size);
            if (building_ABStairs == null)
                ABLinkLanding.ClearFootprint(map, bands, footprint, targetBand, thingDef, Faction);
            CarveLanding(map, bands, footprint, targetBand, building_ABStairs?.def ?? thingDef, this.OccupiedRect());
            if (building_ABStairs == null)
            {
                Thing outer = counterpartInSpawn;
                try
                {
                    Thing thing = ThingMaker.MakeThing(thingDef, ABLinkLanding.CounterpartStuff(thingDef, Stuff));
                    if (Faction != null)
                    {
                        thing.SetFactionDirect(Faction);
                    }
                    counterpartInSpawn = thing;

                    // FullRefund, explicitly: the default overload is WipeMode.Vanish, which is how
                    // #28 deleted walls and benches. After validation only plants and filth are
                    // left to wipe; anything unexpected is refunded rather than deleted.
                    // The far end takes the rotation its landing was validated for, even if its def rolls a random
                    // rotation on spawn (Patch_GenSpawn_ABLinkCancelsPlans pins it for this instance).
                    building_ABStairs = (Building_ABStairs2)GenSpawn.Spawn(thing, intVec, map, Rotation, WipeMode.FullRefund);
                }
                finally
                {
                    counterpartInSpawn = outer;
                }
            }

            map.fogGrid.Unfog(intVec);
            try
            {
                // Only the footprint is opened, so a room behind a wall beside it stays hidden.
                ABFogReveal.RevealBreach(map, bands, targetBand, footprint);
            }
            catch (Exception ex)
            {
                ABLog.Dev("V2: landing flood-unfog failed (ignored): " + ex.Message);
            }

            return building_ABStairs;
        }

        private ThingDef CounterpartDef() => ABLinkLanding.CounterpartDefFor(def);

        /// <summary>What a far end carves and checks: its own footprint, for every link type (#37) - vehicle ramps
        /// included. The player digs, roofs or floors the surroundings; a pawn arriving with no exit lands on the
        /// footprint mouth and works from there. A vehicle needs the player to dig its exit lane
        /// (VehicleRamps' RampClearance) before it can use a ramp into rock.</summary>
        internal static CellRect LandingApron(Map map, CellRect footprint, ThingDef connector) =>
            footprint.ClipInsideMap(map);

        /// <summary>Makes the far end's footprint usable: digs out rock, gives an upper end a roof
        /// to stand on and a lower end over Space a temporary bridge, and unfogs. Rock dug out keeps
        /// its roof, as mining does.
        ///
        /// TAKES THE FOOTPRINT, NOT THE CENTRE CELL. The original carved
        /// <c>CellRect.CenteredOn(center, 1)</c> - a fixed 3x3 around the building's
        /// Position - which is only correct for the 1x1 ladder. The arithmetic for the
        /// larger links is brutal:
        ///   - 2x2 stairs: the footprint runs from Position to Position+1, so the 3x3 apron
        ///     leaves NO margin past the far edge - clearance on two sides only.
        ///   - 3x3 grand stairs: the footprint IS Position +/- 1, i.e. exactly the apron.
        ///     Zero approach cells were carved and the arriving pawn was sealed in solid
        ///     rock on every side. Observed as a colonist stranded on the stairs.
        ///
        /// #37: every link carves only its own footprint (LandingApron). Transit searches for a usable landing independently and lands on the footprint
        /// when there is no exit. <paramref name="nearFootprint"/> is where a chunk goes when the far
        /// floor has no free cell off the footprint (see ABLinkLanding.Excavate).</summary>
        private static void CarveLanding(Map map, ABBandMap bands, CellRect footprint, int targetBand,
            ThingDef connector, CellRect nearFootprint)
        {
            bool sky = targetBand > bands.surfaceBand;
            bool rising = targetBand > bands.BandOf(nearFootprint.CenterCell);
            bool vacuum = ABOrbitRules.InVacuum(map);
            CellRect apron = LandingApron(map, footprint, connector);
            CellRect bandRect = bands.RectOfBand(targetBand);
            foreach (IntVec3 c in apron)
            {
                if (!c.InBounds(map) || !bandRect.Contains(c))
                {
                    continue;
                }
                Building edifice = c.GetEdifice(map);
                if (edifice != null && ABLinkLanding.IsDiggable(edifice))
                {
                    // Dug out as vanilla mining would: ore drops its yield and plain rock its
                    // chunks (maintainer decision on #28), all kept on this band.
                    ABLinkLanding.Excavate(edifice, map, bands, bandRect, footprint, nearFootprint);
                }
                TerrainDef ground = map.terrainGrid.TerrainAt(c);
                if (rising && (sky || vacuum && ABBands.SeesThrough(ground)))
                {
                    // A real roof on the floor below, so vanilla's remove-roof area trims it. The link's
                    // lower end holds it up. An existing roof is kept.
                    IntVec3 below = bands.Translate(c, targetBand - 1);
                    if (below.InBounds(map) && !bands.InGutter(below)
                        && map.roofGrid.RoofAt(below) == null)
                    {
                        map.roofGrid.SetRoof(below, RoofDefOf.RoofConstructed);
                    }
                    // Sync leaves the tile under a link alone, so an end that already stood here
                    // unpaired may still be on an open tile or a wall top. A deck keeps its surface.
                    TerrainDef top = map.terrainGrid.TerrainAt(c);
                    if (ABBands.SeesThrough(top))
                    {
                        map.terrainGrid.SetTerrain(c, ABSkySync.Resolve(map, below, top, vacuum));
                    }
                }
                else if (vacuum && ABBands.SeesThrough(ground))
                {
                    map.terrainGrid.SetFoundation(c, ABDefOf.AB_TemporaryBridge);
                }
                else if (ground == ABDefOf.AB_OpenAir)
                {
                    // §99.A2: the landing takes the ground of the band it lands ON, so a
                    // stair into a volcanic or cavern level does not floor itself in
                    // generic gravel.
                    map.terrainGrid.SetTerrain(c, ABBandRocks.GravelAt(map, c));
                }
                map.fogGrid.Unfog(c);
            }
        }

        public override void DeSpawn(DestroyMode mode = DestroyMode.Vanish)
        {
            Map map = Map;
            ABWormhole.Unlink(this, map);
            List<Building_ABStairs2> cps = new List<Building_ABStairs2>(counterparts);
            // Odyssey calls PreSwapMap on every packed thing before despawning the first.
            // Keep references between packed ends and detach only those left behind.
            if (BeingTransportedOnGravship)
                cps.RemoveAll(end => end?.BeingTransportedOnGravship == true);
            foreach (var end in cps)
            {
                counterparts.Remove(end);
                end?.counterparts.Remove(this);
            }
            CellRect footprint = this.OccupiedRect();
            base.DeSpawn(mode);
            vacated.Add(footprint);
            // Collapse the detached ends once, even for a shaft with several stops.
            if (collapsingShaft)
            {
                return;
            }
            collapsingShaft = true;
            try
            {
                for (int i = 0; i < cps.Count; i++)
                {
                    if (cps[i] != null && cps[i].Spawned)
                    {
                        cps[i].Destroy(DestroyMode.Vanish);
                    }
                }
            }
            finally
            {
                collapsingShaft = false;
                // Opening a cell can remove another link, so empty the list first.
                var rects = vacated.ToArray();
                vacated.Clear();
                // Not before every end has gone: one still standing holds up a wall top over it,
                // which a ceiling above would then keep.
                var landings = ABPlannedLandings.Of(map);
                foreach (CellRect rect in rects)
                    foreach (IntVec3 c in rect)
                        landings.ReleaseLanding(c);
            }
        }

        public override void ExposeData()
        {
            base.ExposeData();
            Scribe_Collections.Look(ref counterparts, "AB2_counterparts", LookMode.Reference);
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                // A link saved before the list existed has no node, and the loader leaves the list null.
                counterparts ??= new List<Building_ABStairs2>();
                counterparts.RemoveAll(c => c == null);
            }
        }

        public override string GetInspectString()
        {
            string s = base.GetInspectString();
            string mine = "Not connected";
            if (counterparts.Count > 0 && Spawned)
            {
                List<string> levels = new List<string>();
                for (int i = 0; i < counterparts.Count; i++)
                {
                    if (counterparts[i] != null && counterparts[i].Spawned)
                    {
                        levels.Add(ABBands.LevelOf(Map, counterparts[i].Position).ToString());
                    }
                }
                if (levels.Count > 0)
                {
                    mine = "Connects to level" + (levels.Count > 1 ? "s " : " ")
                        + string.Join(", ", levels);
                }
                if (levels.Count > 0
                    && !counterparts.Any(c => c != null && c.Spawned && ABNativePortals.Crossable(this, c)))
                {
                    mine = "Not connected: " + "AB_LinkNotCrossable".Translate();
                }
            }
            if (lastBlock != null && !AnyLiveCounterpart)
            {
                mine += ": " + lastBlock;
            }
            return string.IsNullOrEmpty(s) ? mine : s + "\n" + mine;
        }

        public override IEnumerable<Gizmo> GetGizmos()
        {
            foreach (Gizmo g in base.GetGizmos())
            {
                yield return g;
            }
            if (!AnyLiveCounterpart && Faction == Faction.OfPlayer)
            {
                yield return new Command_Action
                {
                    defaultLabel = "AB_RetryConnection".Translate(),
                    defaultDesc = "AB_RetryConnectionDesc".Translate(),
                    icon = LevelDelta > 0 ? ABTex.ViewLevelUp : ABTex.ViewLevelDown,
                    action = delegate
                    {
                        if (TryEstablish(Map))
                        {
                            Messages.Message("AB_LinkConnected".Translate(LabelCap), this, MessageTypeDefOf.PositiveEvent, historical: false);
                        }
                    }
                };
            }
            int myLevel = ABBands.LevelOf(Map, Position);
            for (int i = 0; i < counterparts.Count; i++)
            {
                Building_ABStairs2 cp = counterparts[i];
                if (cp == null || !cp.Spawned)
                {
                    continue;
                }
                int level = ABBands.LevelOf(Map, cp.Position);
                yield return new Command_Action
                {
                    defaultLabel = "AB_ViewLevel".Translate(level),
                    defaultDesc = "AB_ViewLevelDesc".Translate(level),
                    icon = level > myLevel ? ABTex.ViewLevelUp : ABTex.ViewLevelDown,
                    action = delegate
                    {
                        // Order matters: JumpTo switches the viewed band FIRST, so by
                        // the time the counterpart is selected it is on the visible
                        // level and the selection brackets draw normally.
                        ABBandView.JumpTo(Map, cp.Position);
                        Find.Selector.ClearSelection();
                        Find.Selector.Select(cp);
                    }
                };
            }
        }
    }
}

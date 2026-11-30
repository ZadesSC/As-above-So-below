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

        /// <summary>The elevator: one shaft member on EVERY level of the column, all
        /// pairwise linked, instead of a single far end. levelDelta is ignored when set.</summary>
        public bool linksAllLevels;

        /// <summary>Ticks a pawn is held at the mouth before crossing (native routing's portal delay). 0 uses this
        /// mod's value for its own links, and the stairs value for another mod's directional link.</summary>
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
    /// WITHOUT merging their rooms, temperatures or vacuum. Door behaviour proper is
    /// suppressed (AlwaysOpen / FreePassage) - a stairwell is a hole, not a door - while
    /// the inherited forbidden-passage and pawn-permission semantics are kept, because
    /// those are exactly right for a shaft.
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
        /// one; the elevator has one per other level of the column.
        ///
        /// This replaced a single scribed `counterpart` reference - the rework the elevator
        /// was deferred for. Old saves are migrated in ExposeData: the legacy
        /// "AB2_counterpart" key is still read and merged into the list at PostLoadInit, so
        /// pre-elevator stairs keep their pairing across the upgrade.</summary>
        private List<Building_ABStairs2> counterparts = new List<Building_ABStairs2>();

        private Building_ABStairs2 legacyCounterpart;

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

        private ABBandStairsExt ext;

        public ABBandStairsExt Ext => ext ?? (ext = def.GetModExtension<ABBandStairsExt>());

        public int LevelDelta => Ext?.levelDelta ?? -1;

        public bool LinksAllLevels => Ext?.linksAllLevels ?? false;

        protected override bool AlwaysOpen => true;

        /// <summary>
        /// ⚠ FALSE, AND THAT IS THE FIX FOR "MANHUNTER PACKS CLIMB THE STAIRS".
        ///
        /// FreePassage true means vanilla NEVER CONSULTS PERMISSION AT ALL:
        /// `CanPhysicallyPass` short-circuits on it, so a factionless manhunter used the
        /// stairwell exactly like a colonist and any colony with an unwalled stairwell had a
        /// free route to every level. Returning false lets the permission check below run.
        ///
        /// ⚠ THIS DOES NOT RE-OPEN THE PATHING STALL DOCUMENTED IN SpawnSetup. That stall
        /// needed `(!door.Open || door.TicksTillFullyOpened > 0)`, and the openInt latch set
        /// there keeps Open true and TicksTillFullyOpened at 0 forever. FreePassage is not
        /// part of that condition.
        ///
        /// ⚠ AND IT CHANGES ONLY THE PERMISSION SURFACE. Temperature equalization, region
        /// type and the room graph all key off `openInt`, which is untouched - so the
        /// stairwell remains physically and thermally the hole it always was.
        /// </summary>
        public override bool FreePassage => false;

        /// <summary>
        /// Vanilla's own door permission, restored. It already encodes exactly the wanted
        /// behaviour and we do not need to invent any of it:
        ///   colonists      - CanOpenAnyDoor, pass.
        ///   colony animals - GenAI.MachinesLike(player, animal), pass.
        ///   raiders        - humanlike, CanOpenAnyDoor, pass. Stairs are not a wall.
        ///   manhunters and
        ///   wild animals   - hostile to a player-factioned door, REFUSED.
        ///
        /// ⚠ THE EXPLICIT OVERRIDE STAYS RATHER THAN BEING DELETED so nobody restores
        /// `=> true` to "fix pathing". Returning false here CANNOT cause the SpawnSetup
        /// stall: that path is gated on `door.PawnCanOpen(pawn)` being TRUE, so a pawn we
        /// refuse is excluded from the region and never approaches at all.
        /// </summary>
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

            // FORCE THE DOOR PERMANENTLY OPEN. This is the fix for pawns freezing beside a
            // stairwell, and it is subtle enough to be worth spelling out.
            //
            // Pawn_PathFollower.NextCellDoorToWaitForOrManuallyOpen returns a door - making
            // the pawn stand still in a Stance_Cooldown instead of stepping - when ALL of:
            //     door.SlowsPawns && (!door.Open || door.TicksTillFullyOpened > 0)
            //         && door.PawnCanOpen(pawn)
            //
            // Every one of those was true for a stairwell:
            //   * SlowsPawns is `DoorPowerOn ? TicksToOpenNow > 20 : true` - a link has no
            //     power comp, so it takes the unpowered branch and is ALWAYS true.
            //   * PawnCanOpen is overridden to true here.
            //   * Open is `openInt`, and openInt only ever flips inside Building_Door.Tick.
            //     In the tickerType Never era (see history below) Tick NEVER RAN, so
            //     openInt stayed false for the life of the building.
            //
            // So the pawn asked the door to open, waited TicksTillFullyOpened, the door
            // could not possibly open, and it retried forever. Overriding AlwaysOpen did not
            // help because AlwaysOpen only feeds StuckOpen and the auto-close logic - it
            // never assigns openInt.
            //
            // Setting both fields directly is what a ticking door would have reached on its
            // own. FreePassage/BlocksPawn were already correct, which is exactly why the
            // diagnostics looked clean: links armed 9/9, CanReach true, a 15-node path
            // found, every neighbour walkable - and a pawn that would not move.
            //
            // ⚠ HISTORY - THE TICKER IS NOW NORMAL, AND THE LATCH IS STILL REQUIRED.
            // The def shipped <tickerType>Never</tickerType> for six windows, which made
            // this latch the only thing keeping links open. But Building_Door.Tick is
            // also where vanilla runs GenTemperature.EqualizeTemperaturesThroughBuilding,
            // so a never-ticking link's portal room kept whatever temperature heat pushed
            // into it FOREVER (field report: a stair end pinned at 716 C after a fire,
            // burning every pawn that crossed; independently diagnosed by Workshop mod
            // 3788710126). The ticker is Normal now and the latch's job shifted rather
            // than vanished: it makes Open true from the FIRST tick (no 45-tick opening
            // stall, and ABStairsPermission's "permanently Open by our own hand" premise
            // holds from spawn), and the pin is one-way because AlwaysOpen=true keeps
            // both close paths - the ticksUntilClose countdown and
            // CanTryCloseAutomatically - unreachable. Nothing a tick does can un-open a
            // link.
            openInt = true;
            ticksSinceOpen = AlreadyFullyOpen;

            if (respawningAfterLoad)
            {
                NoteLegacySharedEnd(map);
                // Links are runtime state; rebuild them from the saved counterpart refs.
                // Each pair links when its SECOND end spawns (the first end sees the other
                // still unspawned and skips); ABWormhole.Link dedupes, so both trying is fine.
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

        /// <summary>Issue #31: builds before the fix let a second ladder adopt a middle end that was
        /// already paired, so one end can have two non-shaft counterparts. Those are kept (splitting
        /// would delete something the player built); the teardown rule in DeSpawn keeps both routes
        /// safe. One dev log line per map.</summary>
        private void NoteLegacySharedEnd(Map map)
        {
            if (LinksAllLevels || counterparts.Count < 2 || map == null || !legacyLogged.Add(map.uniqueID))
            {
                return;
            }
            ABLog.Dev("V2: " + def.defName + " at " + Position + " is a shared landing for "
                + counterparts.Count + " links (saved before #31). Both routes are kept.");
        }

        private static readonly HashSet<int> legacyLogged = new HashSet<int>();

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
            List<int> targets = report.Bands;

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

        /// <summary>Spawn (or adopt) the far end on one band of an already validated landing:
        /// clear ruins on the footprint (building plans were already refused), carve the apron with mining yield,
        /// spawn with matching rotation and an explicit FullRefund wipe, unfog. Returns null on
        /// failure.</summary>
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
            {
                ABLinkLanding.ClearFootprint(map, bands, footprint, targetBand, thingDef, Faction);
            }
            CarveLanding(map, bands, footprint, targetBand, building_ABStairs?.def ?? thingDef, this.OccupiedRect());
            if (building_ABStairs == null)
            {
                Thing outer = counterpartInSpawn;
                try
                {
                    Thing thing = ThingMaker.MakeThing(thingDef, Stuff ?? GenStuff.DefaultStuffFor(thingDef));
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
                CellRect pocket = (building_ABStairs?.OccupiedRect() ?? GenAdj.OccupiedRect(intVec, Rotation, thingDef.Size)).ExpandedBy(2).ClipInsideMap(map);
                ABFogReveal.RevealBreach(map, bands, targetBand, pocket);
            }
            catch (Exception ex)
            {
                ABLog.Dev("V2: landing flood-unfog failed (ignored): " + ex.Message);
            }

            return building_ABStairs;
        }

        private ThingDef CounterpartDef() => ABLinkLanding.CounterpartDefFor(def);

        /// <summary>What a far end carves and checks: its own footprint (#37). The player digs, roofs or
        /// floors the surroundings; an arrival with no exit lands on the footprint and works from there
        /// (ABWormholePather.LandingCell). A vehicle ramp keeps a ring of LandingRadius: a vehicle cannot dig
        /// its own way out, and the ramp's approach needs the room.</summary>
        internal static CellRect LandingApron(Map map, CellRect footprint, ThingDef connector)
        {
            return IsVehicleRamp(connector)
                ? footprint.ExpandedBy(ABWormholePather.LandingRadius).ClipInsideMap(map)
                : footprint.ClipInsideMap(map);
        }

        internal static bool IsVehicleRamp(ThingDef def) =>
            def != null && (def.defName == "AB2_VehicleRampUp" || def.defName == "AB2_VehicleRampDown");

        /// <summary>Makes the far END (and an apron around it) usable: clears rock below,
        /// lays a platform above, unfogs, and leaves the roof alone below so the basement
        /// stays a roofed interior exactly as a mined-out shaft would.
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
        /// #37: every link carves only its own footprint (LandingApron); a vehicle ramp keeps its
        /// ring. Transit searches for a usable landing independently and lands on the footprint
        /// when there is no exit. <paramref name="nearFootprint"/> is where a chunk goes when the far
        /// floor has no free cell off the footprint (see ABLinkLanding.Excavate).</summary>
        private static void CarveLanding(Map map, ABBandMap bands, CellRect footprint, int targetBand,
            ThingDef connector, CellRect nearFootprint)
        {
            bool sky = targetBand > bands.surfaceBand;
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
                if (sky)
                {
                    // A platform to stand on, otherwise the pawn arrives in open air.
                    if (map.terrainGrid.TerrainAt(c) == ABDefOf.AB_OpenAir)
                    {
                        map.terrainGrid.SetTerrain(c, ABDefOf.AB_RoofSurface);
                    }
                    // §45: ROOF-BACKED. The platform above is a real constructed roof on
                    // the origin apron below, not terrain magic - so the player's vanilla
                    // remove-roof area below trims it, ABSkySync derives it, and it obeys
                    // the same rules as every other rooftop. The stair def holdsRoof (via
                    // DoorBase), and the apron is well inside the 6.9 support
                    // range, so the apron roof can never collapse while the link stands.
                    // Existing roofs (a natural roof above all) are never overwritten.
                    IntVec3 below = bands.Translate(c, targetBand - 1);
                    if (below.InBounds(map) && !bands.InGutter(below)
                        && map.roofGrid.RoofAt(below) == null)
                    {
                        map.roofGrid.SetRoof(below, RoofDefOf.RoofConstructed);
                    }
                }
                else if (map.terrainGrid.TerrainAt(c) == ABDefOf.AB_OpenAir)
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
            counterparts.Clear();
            for (int i = 0; i < cps.Count; i++)
            {
                cps[i]?.counterparts.Remove(this);
            }
            base.DeSpawn(mode);
            // A shaft is one structure: destroying any member collapses all of it. The
            // latch stops each cascading DeSpawn from re-entering the collapse.
            if (collapsingShaft)
            {
                return;
            }
            collapsingShaft = true;
            try
            {
                // Issue #31: a counterpart goes only when this is a shaft (collapse, unchanged) or
                // nothing else still uses it. An ordinary pair behaves exactly as before. A middle
                // landing shared by two ladders (saved before the fix) stays while either ladder
                // stands, so removing one ladder never cuts the other route.
                bool shaft = LinksAllLevels;
                for (int i = 0; i < cps.Count; i++)
                {
                    if (cps[i] != null && cps[i].Spawned
                        && (shaft || !ABLinkLanding.HasLiveCounterpart(cps[i], this)))
                    {
                        cps[i].Destroy(DestroyMode.Vanish);
                    }
                }
            }
            finally
            {
                collapsingShaft = false;
            }
        }

        public override void ExposeData()
        {
            base.ExposeData();
            Scribe_Collections.Look(ref counterparts, "AB2_counterparts", LookMode.Reference);
            // Legacy single-counterpart saves (pre-elevator). Read the old key and merge.
            Scribe_References.Look(ref legacyCounterpart, "AB2_counterpart");
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                if (counterparts == null)
                {
                    counterparts = new List<Building_ABStairs2>();
                }
                counterparts.RemoveAll(c => c == null);
                if (legacyCounterpart != null)
                {
                    AddCounterpart(legacyCounterpart);
                    legacyCounterpart = null;
                }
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
                if (levels.Count > 0 && !LinksAllLevels
                    && !counterparts.Any(c => c != null && c.Spawned && ABNativePortals.Crossable(this, c)))
                {
                    mine = "Not connected: " + "AB_LinkNotCrossable".Translate();
                }
            }
            if (lastBlock != null && !AnyLiveCounterpart)
            {
                mine += ": " + lastBlock;
            }
            if (LinksAllLevels)
            {
                // Not crossable and not stitched (native routing has no elevator yet). The building and its shaft
                // stay; a connection problem is still reported under it.
                string disabled = "AB_ElevatorDisabled".Translate();
                mine = lastBlock != null && !AnyLiveCounterpart ? disabled + "\n" + mine : disabled;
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

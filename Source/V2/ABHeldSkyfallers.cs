using System;
using System.Collections.Generic;
using RimWorld;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>
    /// Incoming skyfallers the backstop found no landing for (issue #163). Each is kept whole and
    /// unspawned, contents and all, with the cell it was aimed at and the rotation it lands with
    /// (ABSkyLanding.LandingRotation) as its own Position and Rotation, which it saves. Every
    /// <see cref="RetryInterval"/> ticks each one looks for a footprint of landings near its aim
    /// again and, when one exists, is spawned there and falls as usual.
    ///
    /// The map holds this component, so pawns inside stay on the map (they are not world pawns and
    /// count as the colony's) and everything is saved with the map.
    /// </summary>
    public sealed class ABHeldSkyfallers : MapComponent, IThingHolder
    {
        // TryResolveLanding can scan the whole map when nothing fits, so retries are rare.
        public const int RetryInterval = 1000;

        private ThingOwner<Skyfaller> held;

        public ABHeldSkyfallers(Map map) : base(map)
        {
            held = new ThingOwner<Skyfaller>(this);
        }

        public static ABHeldSkyfallers Of(Map map)
        {
            ABHeldSkyfallers comp = map.GetComponent<ABHeldSkyfallers>();
            if (comp == null)
            {
                comp = new ABHeldSkyfallers(map);
                map.components.Add(comp);
            }
            return comp;
        }

        public IReadOnlyList<Skyfaller> Held => held.InnerListForReading;

        public IThingHolder ParentHolder => map;

        public ThingOwner GetDirectlyHeldThings() => held;

        public void GetChildHolders(List<IThingHolder> outChildren)
        {
            ThingOwnerUtility.AppendThingHoldersFromThings(outChildren, GetDirectlyHeldThings());
        }

        public bool TryHold(Skyfaller skyfaller, IntVec3 aim, Rot4 rot)
        {
            skyfaller.holdingOwner?.Remove(skyfaller);
            skyfaller.Position = aim;
            skyfaller.Rotation = rot;
            return held.TryAdd(skyfaller, false);
        }

        public override void MapComponentTick()
        {
            if (held.Count == 0 || (Find.TickManager.TicksGame + map.uniqueID) % RetryInterval != 0)
            {
                return;
            }
            ABBandMap bands = ABBands.CompOf(map);
            // Backwards: a skyfaller the backstop holds again is appended and not retried this round.
            for (int i = held.Count - 1; i >= 0; i--)
            {
                Skyfaller skyfaller = held[i];
                IntVec3 aim = skyfaller.Position;
                Rot4 rot = ABSkyLanding.LandingRotation(skyfaller, skyfaller.Rotation);
                IntVec3 cell = aim;
                if (bands != null && bands.Banded
                    && !ABSkyLanding.TryResolveLanding(map, bands, aim, rot, skyfaller.def.size, out cell))
                {
                    continue;
                }
                held.Remove(skyfaller);
                ABLog.Dev("Held " + skyfaller.def.defName + " (aimed at " + aim + ") lands at " + cell + ".");
                try
                {
                    GenSpawn.Spawn(skyfaller, cell, map, rot);
                }
                catch (Exception e)
                {
                    Log.Error(ABLog.Tag + " V2: spawning held " + skyfaller.def.defName + " threw: " + e);
                    if (!skyfaller.Spawned && skyfaller.holdingOwner == null && !skyfaller.Destroyed)
                    {
                        TryHold(skyfaller, aim, rot);
                    }
                }
            }
        }

        public override void ExposeData()
        {
            Scribe_Deep.Look(ref held, "held", this);
            if (Scribe.mode == LoadSaveMode.PostLoadInit && held == null)
            {
                held = new ThingOwner<Skyfaller>(this);
            }
        }
    }
}

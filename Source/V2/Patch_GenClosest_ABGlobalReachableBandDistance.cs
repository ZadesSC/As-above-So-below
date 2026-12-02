using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace AsAboveSoBelow;
[HarmonyPatch(typeof(GenClosest), "ClosestThing_Global_Reachable")]
public static class Patch_GenClosest_ABGlobalReachableBandDistance
{
    private const int FloorDistance = 7;

    private static bool Prefix(IntVec3 center, Map map, IEnumerable<Thing> searchSet, PathEndMode peMode, TraverseParms traverseParams, float maxDistance, Predicate<Thing> validator, Func<Thing, float> priorityGetter, bool canLookInHaulableSources, ref Thing __result)
    {
        try
        {
            if (searchSet == null || map == null || !UnityData.IsInMainThread || ABWormhole.PairCount(map) == 0 || !center.InBounds(map))
            {
                return true;
            }

            ABBandMap bands = ABBands.CompOf(map);
            if (bands == null || !bands.Banded)
            {
                return true;
            }

            __result = Search(center, map, searchSet, peMode, traverseParams, maxDistance, validator, priorityGetter, canLookInHaulableSources, bands);
            return false;
        }
        catch (Exception ex)
        {
            Log.WarningOnce("[As above, So below] V2: band-aware closest-thing threw; vanilla ran: " + ex.Message, 11218691);
            return true;
        }
    }

    private static Thing Search(IntVec3 center, Map map, IEnumerable<Thing> searchSet, PathEndMode peMode, TraverseParms traverseParams, float maxDistance, Predicate<Thing> validator, Func<Thing, float> priorityGetter, bool canLookInHaulableSources, ABBandMap bands)
    {
        Thing bestThing = null;
        float bestPrio = float.MinValue;
        float maxDistanceSquared = maxDistance * maxDistance;
        float closestDistSquared = 2.1474836E+09f;
        int centerBand = bands.BandOf(center);
        int slot = bands.Slot;
        int lastBand = bands.bandCount - 1;
        bool careAboutHaulSourceEnabled = canLookInHaulableSources && traverseParams.pawn != null && traverseParams.pawn.IsColonist;
        if (searchSet is IList<Thing> list)
        {
            for (int i = 0; i < list.Count; i++)
            {
                Process(list[i]);
            }
        }
        else if (searchSet is IList<Pawn> list2)
        {
            for (int j = 0; j < list2.Count; j++)
            {
                Process(list2[j]);
            }
        }
        else if (searchSet is IList<Building> list3)
        {
            for (int k = 0; k < list3.Count; k++)
            {
                Process(list3[k]);
            }
        }
        else
        {
            foreach (Thing item in searchSet)
            {
                Process(item);
            }
        }

        return bestThing;
        void Process(Thing t)
        {
            if (t != null && t.Spawned)
            {
                IntVec3 position = t.PositionHeld;
                IntVec3 offset = position - center;
                int floorsApart = position.InBounds(map) ? Math.Min(position.z / slot, lastBand) - centerBand : 0;
                offset.z -= floorsApart * slot;
                int vertical = floorsApart * FloorDistance;
                float distanceSquared = offset.LengthHorizontalSquared + vertical * vertical;
                if (!(distanceSquared > maxDistanceSquared) && (priorityGetter != null || distanceSquared < closestDistSquared))
                {
                    ValidateThing(t, distanceSquared);
                    if (canLookInHaulableSources && t is IHaulSource haulSource && (!careAboutHaulSourceEnabled || haulSource.HaulSourceEnabled))
                    {
                        ThingOwner directlyHeldThings = haulSource.GetDirectlyHeldThings();
                        for (int l = 0; l < directlyHeldThings.Count; l++)
                        {
                            ValidateThing(directlyHeldThings[l], distanceSquared);
                        }
                    }
                }
            }
        }

        void ValidateThing(Thing t, float distSquared)
        {
            if (map.reachability.CanReach(center, t.SpawnedParentOrMe, peMode, traverseParams) && (validator == null || validator(t)))
            {
                float num = 0f;
                if (priorityGetter != null)
                {
                    num = priorityGetter(t);
                    if (num < bestPrio || (Mathf.Approximately(num, bestPrio) && distSquared >= closestDistSquared))
                    {
                        return;
                    }
                }

                bestThing = t;
                closestDistSquared = distSquared;
                bestPrio = num;
            }
        }
    }
}

using HarmonyLib;
using RimWorld;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Verse;
using Verse.AI;

namespace SK_Matter_Network.Patches
{
    public static class Patch_GenClosest
    {
        [HarmonyPatch(typeof(GenClosest), "ClosestThing_Global")]
        public static class ClosestThing_Global
        {
            public static void Postfix(
                IntVec3 center,
                IEnumerable searchSet,
                float maxDistance,
                Predicate<Thing> validator,
                Func<Thing, float> priorityGetter,
                bool lookInHaulSources,
                ref Thing __result)
            {
                if (!lookInHaulSources)
                {
                    return;
                }

                Map map = TryGetMapFromSearchSet(searchSet);
                if (map == null)
                {
                    return;
                }

                NetworksMapComponent mapComp = map.GetComponent<NetworksMapComponent>();
                if (mapComp.Networks.Count == 0)
                {
                    return;
                }

                float maxDistanceSquared = maxDistance * maxDistance;
                float currentBestDistSquared = (__result != null) ? (center - __result.Position).LengthHorizontalSquared : float.MaxValue;
                float currentBestPrio = (priorityGetter != null && __result != null) ? priorityGetter(__result) : float.MinValue;
                Thing bestNetworkThing = null;
                float bestNetworkDistSquared = float.MaxValue;
                float bestNetworkPrio = float.MinValue;

                foreach (DataNetwork network in mapComp.ExtractionEnabledNetworks)
                {
                    float distSquared = GetClosestInterfaceDistanceSquared(center, network);
                    foreach (Thing item in network.StoredItems)
                    {
                        if (distSquared > maxDistanceSquared)
                        {
                            continue;
                        }

                        if (validator != null && !validator(item))
                        {
                            continue;
                        }

                        if (priorityGetter != null)
                        {
                            float prio = priorityGetter(item);
                            if (prio > bestNetworkPrio || (Mathf.Approximately(prio, bestNetworkPrio) && distSquared < bestNetworkDistSquared))
                            {
                                bestNetworkThing = item;
                                bestNetworkDistSquared = distSquared;
                                bestNetworkPrio = prio;
                            }
                        }
                        else
                        {
                            if (distSquared < bestNetworkDistSquared)
                            {
                                bestNetworkThing = item;
                                bestNetworkDistSquared = distSquared;
                            }
                        }
                    }
                }

                if (bestNetworkThing != null)
                {
                    if (__result == null)
                    {
                        __result = bestNetworkThing;
                    }
                    else if (priorityGetter != null)
                    {
                        if (bestNetworkPrio > currentBestPrio ||
                            (Mathf.Approximately(bestNetworkPrio, currentBestPrio) && bestNetworkDistSquared < currentBestDistSquared))
                        {
                            __result = bestNetworkThing;
                        }
                    }
                    else
                    {
                        if (bestNetworkDistSquared < currentBestDistSquared)
                        {
                            __result = bestNetworkThing;
                        }
                    }
                }
            }
        }

        [HarmonyPatch(typeof(GenClosest), "ClosestThing_Global_Reachable")]
        public static class ClosestThing_Global_Reachable
        {
            public static void Postfix(
                IntVec3 center,
                Map map,
                IEnumerable<Thing> searchSet,
                PathEndMode peMode,
                TraverseParms traverseParams,
                float maxDistance,
                Predicate<Thing> validator,
                Func<Thing, float> priorityGetter,
                bool canLookInHaulableSources,
                ref Thing __result)
            {
                if (searchSet is IList<Pawn> || searchSet is IList<Building>)
                {
                    return;
                }

                NetworksMapComponent mapComp = map.GetComponent<NetworksMapComponent>();
                if (mapComp.Networks.Count == 0)
                {
                    return;
                }

                float maxDistanceSquared = maxDistance * maxDistance;
                float currentBestDistSquared = (__result != null) ? GetThingDistanceSquared(center, map, peMode, traverseParams, __result) : float.MaxValue;
                float currentBestPrio = (priorityGetter != null && __result != null) ? priorityGetter(__result) : float.MinValue;
                Thing bestNetworkThing = null;
                float bestNetworkDistSquared = float.MaxValue;
                float bestNetworkPrio = float.MinValue;
                Dictionary<DataNetwork, float> reachableInterfaceDistanceByNetwork = new Dictionary<DataNetwork, float>();

                foreach (Thing item in searchSet)
                {
                    if (!mapComp.TryGetItemNetwork(item, out DataNetwork network))
                    {
                        continue;
                    }

                    if (!reachableInterfaceDistanceByNetwork.TryGetValue(network, out float distSquared))
                    {
                        distSquared = GetClosestReachableInterfaceDistanceSquared(center, map, peMode, traverseParams, network);
                        reachableInterfaceDistanceByNetwork.Add(network, distSquared);
                    }

                    if (distSquared > maxDistanceSquared)
                    {
                        continue;
                    }

                    if (validator != null && !validator(item))
                    {
                        continue;
                    }

                    if (priorityGetter != null)
                    {
                        float prio = priorityGetter(item);
                        if (prio > bestNetworkPrio || (Mathf.Approximately(prio, bestNetworkPrio) && distSquared < bestNetworkDistSquared))
                        {
                            bestNetworkThing = item;
                            bestNetworkDistSquared = distSquared;
                            bestNetworkPrio = prio;
                        }
                    }
                    else if (distSquared < bestNetworkDistSquared)
                    {
                        bestNetworkThing = item;
                        bestNetworkDistSquared = distSquared;
                    }
                }

                if (Patch_HealthAIUtility.UseHaulSourcesForMedicineSearch)
                {
                    foreach (DataNetwork network in mapComp.ExtractionEnabledNetworks)
                    {
                        if (!reachableInterfaceDistanceByNetwork.TryGetValue(network, out float distSquared))
                        {
                            distSquared = GetClosestReachableInterfaceDistanceSquared(center, map, peMode, traverseParams, network);
                            reachableInterfaceDistanceByNetwork.Add(network, distSquared);
                        }

                        if (distSquared > maxDistanceSquared)
                        {
                            continue;
                        }

                        foreach (Thing item in network.StoredItems)
                        {
                            if (!ThingRequestGroup.Medicine.Includes(item.def))
                            {
                                continue;
                            }

                            if (validator != null && !validator(item))
                            {
                                continue;
                            }

                            if (priorityGetter != null)
                            {
                                float prio = priorityGetter(item);
                                if (prio > bestNetworkPrio || (Mathf.Approximately(prio, bestNetworkPrio) && distSquared < bestNetworkDistSquared))
                                {
                                    bestNetworkThing = item;
                                    bestNetworkDistSquared = distSquared;
                                    bestNetworkPrio = prio;
                                }
                            }
                            else if (distSquared < bestNetworkDistSquared)
                            {
                                bestNetworkThing = item;
                                bestNetworkDistSquared = distSquared;
                            }
                        }
                    }
                }

                if (bestNetworkThing != null)
                {
                    if (__result == null)
                    {
                        __result = bestNetworkThing;
                    }
                    else if (priorityGetter != null)
                    {
                        if (bestNetworkPrio > currentBestPrio ||
                            (Mathf.Approximately(bestNetworkPrio, currentBestPrio) && bestNetworkDistSquared < currentBestDistSquared))
                        {
                            __result = bestNetworkThing;
                        }
                    }
                    else
                    {
                        if (bestNetworkDistSquared < currentBestDistSquared)
                        {
                            __result = bestNetworkThing;
                        }
                    }
                }
            }
        }

        [HarmonyPatch(typeof(GenClosest), nameof(GenClosest.ClosestThingReachable))]
        public static class ClosestThingReachable
        {
            public static void Postfix(
                IntVec3 root,
                Map map,
                ThingRequest thingReq,
                PathEndMode peMode,
                TraverseParms traverseParams,
                float maxDistance,
                Predicate<Thing> validator,
                IEnumerable<Thing> customGlobalSearchSet,
                int searchRegionsMin,
                int searchRegionsMax,
                bool forceAllowGlobalSearch,
                RegionType traversableRegionTypes,
                bool ignoreEntirelyForbiddenRegions,
                bool lookInHaulSources,
                ref Thing __result)
            {
                // thingReq.singleDef == null || thingReq.singleDef.defName.NullOrEmpty() was added for a weird edge case bug with a specific mod list
                if (thingReq.singleDef == null || thingReq.singleDef.defName.NullOrEmpty() || !thingReq.singleDef.EverStorable(false))
                {
                    CombatExtendedCompat.TryAddNetworkItemsForGroupSearch(
                        root, map, peMode, traverseParams, thingReq, maxDistance, validator, ref __result);
                    return;
                }

                NetworksMapComponent mapComp = map.GetComponent<NetworksMapComponent>();
                if (mapComp.Networks.Count == 0)
                {
                    return;
                }

                float maxDistanceSquared = maxDistance * maxDistance;
                float currentBestDistSquared = (__result != null)
                    ? GetThingDistanceSquared(root, map, peMode, traverseParams, __result)
                    : float.MaxValue;
                Thing bestNetworkThing = null;
                float bestNetworkDistSquared = float.MaxValue;

                foreach (DataNetwork network in mapComp.ExtractionEnabledNetworks)
                {
                    float reachableInterfaceDistSquared = GetClosestReachableInterfaceDistanceSquared(root, map, peMode, traverseParams, network);
                    if (reachableInterfaceDistSquared > maxDistanceSquared)
                    {
                        continue;
                    }

                    foreach (Thing item in network.StoredItems)
                    {
                        if (item.def != thingReq.singleDef)
                        {
                            continue;
                        }

                        if (validator != null && !validator(item))
                        {
                            continue;
                        }

                        if (reachableInterfaceDistSquared < bestNetworkDistSquared)
                        {
                            bestNetworkThing = item;
                            bestNetworkDistSquared = reachableInterfaceDistSquared;
                        }
                    }
                }

                if (bestNetworkThing != null && (__result == null || bestNetworkDistSquared < currentBestDistSquared))
                {
                    __result = bestNetworkThing;
                }
            }
        }

        // Group-search entry point for infixes on specific vanilla finders (see Patch_JobDriver_ManTurret).
        // Only player-faction pawns may use the network, so hostile/neutral pawns keep vanilla behaviour.
        internal static Thing FindBetterNetworkThingForGroupSearch(
            Pawn pawn,
            IntVec3 root,
            Map map,
            ThingRequest thingReq,
            PathEndMode peMode,
            TraverseParms traverseParams,
            float maxDistance,
            Predicate<Thing> validator,
            Thing current)
        {
            if (pawn == null || pawn.Faction != Faction.OfPlayer)
            {
                return current;
            }

            return FindBetterNetworkThingForGroupSearch(root, map, thingReq, peMode, traverseParams, maxDistance, validator, current);
        }

        // Returns the nearest acceptable network-stored thing for a group request when it beats `current`
        // (distance to the nearest reachable interface vs. the real distance), otherwise `current`.
        internal static Thing FindBetterNetworkThingForGroupSearch(
            IntVec3 root,
            Map map,
            ThingRequest thingReq,
            PathEndMode peMode,
            TraverseParms traverseParams,
            float maxDistance,
            Predicate<Thing> validator,
            Thing current)
        {
            NetworksMapComponent mapComp = map.GetComponent<NetworksMapComponent>();
            if (mapComp.Networks.Count == 0)
            {
                return current;
            }

            float maxDistanceSquared = maxDistance * maxDistance;
            float currentBestDistSquared = (current != null)
                ? GetThingDistanceSquared(root, map, peMode, traverseParams, current)
                : float.MaxValue;
            Thing bestThing = null;
            float bestDistSquared = float.MaxValue;

            foreach (DataNetwork network in mapComp.ExtractionEnabledNetworks)
            {
                float interfaceDistSquared = GetClosestReachableInterfaceDistanceSquared(root, map, peMode, traverseParams, network);
                if (interfaceDistSquared >= maxDistanceSquared)
                {
                    continue;
                }

                foreach (Thing item in network.StoredItems)
                {
                    if (!thingReq.Accepts(item))
                    {
                        continue;
                    }

                    if (validator != null && !validator(item))
                    {
                        continue;
                    }

                    if (interfaceDistSquared < bestDistSquared)
                    {
                        bestThing = item;
                        bestDistSquared = interfaceDistSquared;
                    }
                }
            }

            if (bestThing != null && (current == null || bestDistSquared < currentBestDistSquared))
            {
                return bestThing;
            }

            return current;
        }

        private static Map TryGetMapFromSearchSet(IEnumerable searchSet)
        {
            if (searchSet == null)
            {
                return null;
            }

            foreach (object obj in searchSet)
            {
                if (obj is Thing thing && thing.Map != null)
                {
                    return thing.Map;
                }
            }

            return null;
        }

        private static float GetClosestInterfaceDistanceSquared(IntVec3 center, DataNetwork network)
        {
            if (!network.IsOperational)
            {
                return float.MaxValue;
            }

            float closestDistSquared = float.MaxValue;

            foreach (NetworkBuildingNetworkInterface interf in network.NetworkInterfaces)
            {
                float distSquared = (center - interf.InteractionCell).LengthHorizontalSquared;
                if (distSquared < closestDistSquared)
                {
                    closestDistSquared = distSquared;
                }
            }

            return closestDistSquared;
        }

        internal static float GetClosestReachableInterfaceDistanceSquared(IntVec3 center, Map map, PathEndMode peMode, TraverseParms traverseParams, DataNetwork network)
        {
            if (!network.IsOperational)
            {
                return float.MaxValue;
            }

            float closestDistSquared = float.MaxValue;
            PathEndMode interfacePeMode = GetInterfacePathEndMode(peMode);

            foreach (NetworkBuildingNetworkInterface interf in network.NetworkInterfaces)
            {
                if (interf.Map != map)
                {
                    continue;
                }

                if (!map.reachability.CanReach(center, interf.InteractionCell, interfacePeMode, traverseParams))
                {
                    continue;
                }

                float distSquared = (center - interf.InteractionCell).LengthHorizontalSquared;
                if (distSquared < closestDistSquared)
                {
                    closestDistSquared = distSquared;
                }
            }

            return closestDistSquared;
        }

        internal static float GetThingDistanceSquared(IntVec3 center, Map map, PathEndMode peMode, TraverseParms traverseParams, Thing thing)
        {
            NetworksMapComponent mapComp = map.GetComponent<NetworksMapComponent>();
            if (mapComp.TryGetItemNetwork(thing, out DataNetwork network))
            {
                if (!network.IsOperational)
                {
                    return float.MaxValue;
                }

                return GetClosestReachableInterfaceDistanceSquared(center, map, peMode, traverseParams, network);
            }

            return (center - thing.PositionHeld).LengthHorizontalSquared;
        }

        private static PathEndMode GetInterfacePathEndMode(PathEndMode peMode)
        {
            return peMode == PathEndMode.InteractionCell ? PathEndMode.OnCell : peMode;
        }
    }
}

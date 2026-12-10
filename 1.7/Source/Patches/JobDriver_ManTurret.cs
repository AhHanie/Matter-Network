using HarmonyLib;
using RimWorld;
using System;
using Verse;
using Verse.AI;

namespace SK_Matter_Network.Patches
{
    // Vanilla mortar loading (JobDriver_ManTurret) finds shells and reinforced barrels with group searches
    // through GenClosest.ClosestThingReachable, which never sees network-stored items. These infixes wrap that
    // single call inside each finder so the vanilla validator (forbidden, reservation, allowed shells, fuel
    // filter) is reused as-is. Each finder gets its own class because both infixes are postfixes.
    public static class Patch_JobDriver_ManTurret
    {
        [HarmonyPatch(typeof(JobDriver_ManTurret), nameof(JobDriver_ManTurret.FindAmmoForTurret))]
        public static class FindAmmoForTurret
        {
            [HarmonyPostfix]
            [HarmonyInfix(typeof(GenClosest), nameof(GenClosest.ClosestThingReachable))]
            public static Thing AddNetworkShells(
                Thing __result,
                IntVec3 root,
                Map map,
                ThingRequest thingReq,
                PathEndMode peMode,
                TraverseParms traverseParams,
                float maxDistance,
                Predicate<Thing> validator,
                [HarmonyOuter] Pawn pawn)
            {
                return Patch_GenClosest.FindBetterNetworkThingForGroupSearch(
                    pawn, root, map, thingReq, peMode, traverseParams, maxDistance, validator, __result);
            }
        }

        [HarmonyPatch(typeof(JobDriver_ManTurret), nameof(JobDriver_ManTurret.FindFuelForTurret))]
        public static class FindFuelForTurret
        {
            [HarmonyPostfix]
            [HarmonyInfix(typeof(GenClosest), nameof(GenClosest.ClosestThingReachable))]
            public static Thing AddNetworkBarrels(
                Thing __result,
                IntVec3 root,
                Map map,
                ThingRequest thingReq,
                PathEndMode peMode,
                TraverseParms traverseParams,
                float maxDistance,
                Predicate<Thing> validator,
                [HarmonyOuter] Pawn pawn)
            {
                return Patch_GenClosest.FindBetterNetworkThingForGroupSearch(
                    pawn, root, map, thingReq, peMode, traverseParams, maxDistance, validator, __result);
            }
        }
    }
}

using HarmonyLib;
using RimWorld;
using Verse;

namespace SK_Matter_Network.Patches
{
    public static class Patch_StoreUtility
    {
        [HarmonyPatch(typeof(StoreUtility), nameof(StoreUtility.TryFindBestBetterNonSlotGroupStorageFor))]
        public static class TryFindBestBetterNonSlotGroupStorageFor
        {
            public static bool Prefix(Thing t, Pawn carrier, Map map, ref IHaulDestination haulDestination,
                ref bool __result, out IntVec3? __state)
            {
                __state = null;
                if (carrier == null || !carrier.Spawned || carrier.Map != map || carrier.Faction != Faction.OfPlayer ||
                    t is not Corpse || t.Destroyed || t.Spawned ||
                    t.ParentHolder is not NetworkBuildingController controller || !controller.Spawned || controller.Map != map ||
                    controller.innerContainer?.Contains(t) != true ||
                    !NetworkItemSearchUtility.TryResolveNetworkItem(map, t, out DataNetwork network) ||
                    network.ActiveController != controller)
                {
                    return true;
                }

                NetworkBuildingNetworkInterface pickup = Patch_Toils_Goto.GotoThing.FindClosestReachableInterface(
                    carrier, network, requireAllowedPickupCell: true);
                if (pickup == null)
                {
                    haulDestination = null;
                    __result = false;
                    return false;
                }

                __state = pickup.InteractionCell;
                return true;
            }

            [HarmonyPostfix]
            [HarmonyInfix(typeof(Thing), nameof(Thing.PositionHeld), InnerTargetKind.Getter)]
            public static IntVec3 UsePickupCell(IntVec3 __result, Thing __instance,
                [HarmonyOuter] Thing t, [HarmonyOuter] IntVec3? __state)
            {
                // The carrier also has a PositionHeld read in this search.
                return __instance == t ? __state.GetValueOrDefault(__result) : __result;
            }
        }
    }
}

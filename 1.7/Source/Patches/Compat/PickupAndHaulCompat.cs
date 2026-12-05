using HarmonyLib;
using RimWorld;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Verse;
using Verse.AI;

namespace SK_Matter_Network.Patches
{
    // Compatibility with "Pick Up And Haul" (original, mehni.pickupandhaul) and
    // "Pick Up And Haul - Continued" (Memegoddess.PickUpAndHaul). Both use the "PickUpAndHaul"
    // namespace.
    //
    // Two things go wrong when PUAH targets a network endpoint (IHaulEnroute) without help:
    //
    // 1. PUAH reserves the endpoint exclusively. Vanilla only accepts an IHaulEnroute destination
    //    while OnlyReservationsForJobDef(destination, HaulToContainer) holds, so one PUAH pawn makes
    //    the endpoint invisible to every search (vanilla's, PUAH's and PUAH's unload search).
    //    Endpoint reservations made by PUAH jobs are therefore turned into no-ops below. Matter
    //    Network never reserves its endpoints; capacity is tracked by Map.enrouteManager.
    //
    // 2. PUAH sizes a destination with ThingOwner.GetCountCanAccept(firstThing), which for the
    //    network is the size of that first stack, and only stacks later things into an existing
    //    destination when they can stack with the first one. The network therefore got exactly one
    //    stack per trip. While PUAH plans a job we report the network's real free space, and let
    //    later things join an existing network destination when vanilla would send them there.
    internal static class PuahVariants
    {
        public const string Mehni = "mehni.pickupandhaul";
        public const string Continued = "memegoddess.pickupandhaul";
        public const string DriverNamespace = "PickUpAndHaul";

        public static bool IsActive(string packageIdLowerCase)
        {
            return ModsConfig.IsActive(packageIdLowerCase) || ModsConfig.IsActive(packageIdLowerCase + ModMetaData.SteamModPostfix);
        }

        public static bool AnyActive => IsActive(Mehni) || IsActive(Continued);

        private static readonly Dictionary<JobDef, bool> puahJobCache = new Dictionary<JobDef, bool>();

        public static bool IsPuahJob(Job job)
        {
            JobDef def = job.def;
            if (def == null)
            {
                return false;
            }

            if (!puahJobCache.TryGetValue(def, out bool isPuah))
            {
                isPuah = def.driverClass != null && def.driverClass.Namespace == DriverNamespace;
                puahJobCache[def] = isPuah;
            }

            return isPuah;
        }
    }

    // True while PUAH's WorkGiver_HaulToInventory.JobOnThing is running (a depth counter, because
    // JobOnThing can be reached again from JobDriver_HaulToInventory.FindMoreToHaul).
    internal static class PuahPlanningContext
    {
        private static int depth;

        public static bool Active => depth > 0;

        public static void Enter()
        {
            depth++;
        }

        public static void Exit()
        {
            if (depth > 0)
            {
                depth--;
            }
        }
    }

    public static class PickupAndHaulCompat
    {
        private const string WorkGiverTypeName = "PickUpAndHaul.WorkGiver_HaulToInventory";

        private static readonly Type workGiverType = AccessTools.TypeByName(WorkGiverTypeName);

        // PUAH types are not referenced at compile time, so the pieces of its planner state that we
        // need are read through delegates compiled once.
        private static Func<object, Thing> getStoreTargetContainer;
        private static Func<object, int> getAllocationCapacity;
        private static Action<object, int> setAllocationCapacity;
        private static bool plannerAccessResolved;

        private static bool ResolvePlannerAccess()
        {
            if (plannerAccessResolved)
            {
                return true;
            }

            Type storeTargetType = workGiverType == null ? null : AccessTools.Inner(workGiverType, "StoreTarget");
            Type allocationType = workGiverType == null ? null : AccessTools.Inner(workGiverType, "CellAllocation");
            FieldInfo containerField = storeTargetType == null ? null : AccessTools.Field(storeTargetType, "container");
            FieldInfo capacityField = allocationType == null ? null : AccessTools.Field(allocationType, "capacity");
            if (containerField == null || capacityField == null)
            {
                return false;
            }

            ParameterExpression boxedTarget = Expression.Parameter(typeof(object), "target");
            getStoreTargetContainer = Expression.Lambda<Func<object, Thing>>(
                Expression.Field(Expression.Convert(boxedTarget, storeTargetType), containerField),
                boxedTarget).Compile();

            ParameterExpression boxedAllocation = Expression.Parameter(typeof(object), "allocation");
            ParameterExpression newCapacity = Expression.Parameter(typeof(int), "capacity");
            Expression allocationField = Expression.Field(Expression.Convert(boxedAllocation, allocationType), capacityField);
            getAllocationCapacity = Expression.Lambda<Func<object, int>>(allocationField, boxedAllocation).Compile();
            setAllocationCapacity = Expression.Lambda<Action<object, int>>(
                Expression.Assign(allocationField, newCapacity),
                boxedAllocation,
                newCapacity).Compile();

            plannerAccessResolved = true;
            return true;
        }

        private static bool PlannerPatchAvailable(MethodBase target, string patchName)
        {
            if (!PuahVariants.AnyActive)
            {
                return false;
            }

            if (target == null || !ResolvePlannerAccess())
            {
                Logger.Warning($"[Pick Up And Haul] {patchName} was not installed: the expected PUAH method or fields were not found. " +
                    "PUAH may have been updated; network hauling will fall back to one stack per trip.");
                return false;
            }

            Logger.Message($"[Pick Up And Haul] Installed {patchName}.");
            return true;
        }

        // Endpoint reservations made by PUAH jobs succeed without recording anything, so PUAH pawns
        // never hide an endpoint from vanilla's IHaulEnroute destination checks. Covers
        // HaulToInventory (targetB), UnloadYourHauledInventory (FindTargetOrDrop) and the
        // TryMakePreToilReservations calls. Item and stockpile-cell reservations are untouched.
        [HarmonyPatch(typeof(ReservationManager), nameof(ReservationManager.Reserve))]
        public static class ReservationManager_Reserve
        {
            [HarmonyPrepare]
            public static bool Prepare()
            {
                bool active = PuahVariants.AnyActive;
                if (active)
                {
                    Logger.Message("[Pick Up And Haul] Installed network endpoint reservation bypass.");
                }

                return active;
            }

            public static bool Prefix(Job job, LocalTargetInfo target, ref bool __result)
            {
                if (!target.HasThing)
                {
                    return true;
                }

                Thing thing = target.Thing;
                if (!(thing is NetworkBuilding) || !(thing is IHaulEnroute))
                {
                    return true;
                }

                if (job == null || !PuahVariants.IsPuahJob(job))
                {
                    return true;
                }

                __result = true;
                return false;
            }
        }

        // Marks the span in which PUAH plans a HaulToInventory job (see ControllerItemOwner.GetCountCanAccept).
        [HarmonyPatch]
        public static class WorkGiver_HaulToInventory_JobOnThing
        {
            [HarmonyPrepare]
            public static bool Prepare()
            {
                return PlannerPatchAvailable(TargetMethod(), "PUAH planning context patch");
            }

            public static MethodBase TargetMethod()
            {
                return workGiverType == null ? null : AccessTools.DeclaredMethod(workGiverType, "JobOnThing");
            }

            // Runs first so that a prefix from another mod cannot skip us and leave Exit unbalanced.
            [HarmonyPriority(Priority.First)]
            public static void Prefix()
            {
                PuahPlanningContext.Enter();
            }

            // A void finalizer does not touch exceptions; they still propagate.
            public static void Finalizer()
            {
                PuahPlanningContext.Exit();
            }
        }

        // PUAH only reuses a destination for a later thing when that thing stacks with the first
        // one allocated there (or the destination is a hold-multiple-things cell), and never picks
        // the same non-slot-group destination twice. For the network that meant one stack per trip.
        // When vanilla would send nextThing to an endpoint of a network PUAH already allocated
        // to, and that allocation still has room, allocate it there directly.
        [HarmonyPatch]
        public static class WorkGiver_HaulToInventory_AllocateThingAtCell
        {
            [HarmonyPrepare]
            public static bool Prepare()
            {
                return PlannerPatchAvailable(TargetMethod(), "PUAH multi-stack network allocation patch");
            }

            public static MethodBase TargetMethod()
            {
                return workGiverType == null ? null : AccessTools.DeclaredMethod(workGiverType, "AllocateThingAtCell");
            }

            public static bool Prefix(IDictionary storeCellCapacity, Pawn pawn, Thing nextThing, Job job, ref bool __result)
            {
                int count = nextThing.stackCount;
                if (count <= 0)
                {
                    return true;
                }

                object networkKey = null;
                object networkAllocation = null;
                DataNetwork network = null;
                foreach (DictionaryEntry entry in storeCellCapacity)
                {
                    Thing container = getStoreTargetContainer(entry.Key);
                    if (container is NetworkBuilding building && container is IHaulEnroute && building.ParentNetwork != null)
                    {
                        networkKey = entry.Key;
                        networkAllocation = entry.Value;
                        network = building.ParentNetwork;
                        break;
                    }
                }

                if (network == null)
                {
                    return true;
                }

                int capacity = getAllocationCapacity(networkAllocation);
                if (capacity < count || network.ControllerCanAcceptCount(nextThing) < count)
                {
                    return true;
                }

                // Same priority/distance rules as vanilla; only take over when it picks this network.
                if (!StoreUtility.TryFindBestBetterStorageFor(
                        nextThing,
                        pawn,
                        pawn.Map,
                        StoreUtility.CurrentStoragePriorityOf(nextThing),
                        pawn.Faction,
                        out IntVec3 _,
                        out IHaulDestination destination,
                        true))
                {
                    return true;
                }

                if (!(destination is NetworkBuilding destinationBuilding) || destinationBuilding.ParentNetwork != network)
                {
                    return true;
                }

                job.targetQueueA.Add(nextThing);
                job.countQueue.Add(count);

                int remaining = capacity - count;
                setAllocationCapacity(networkAllocation, remaining);
                if (remaining <= 0)
                {
                    storeCellCapacity.Remove(networkKey);
                }

                __result = true;
                return false;
            }
        }
    }
}

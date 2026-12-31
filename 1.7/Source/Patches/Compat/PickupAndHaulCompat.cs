using HarmonyLib;
using RimWorld;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using Verse;
using Verse.AI;

namespace SK_Matter_Network.Patches
{
    public static class PickupAndHaulCompat
    {
        private const string OriginalPackage = "mehni.pickupandhaul";
        private const string ContinuedPackage = "memegoddess.pickupandhaul";
        private const string PuahNamespace = "PickUpAndHaul";
        private const string WorkGiverTypeName = PuahNamespace + ".WorkGiver_HaulToInventory";

        private static Func<object, Thing> getStoreTargetContainer;
        private static FieldInfo skipThingsField;
        private static FieldInfo skipCellsField;
        private static Type hauledInventoryCompType;
        private static Func<ThingComp, HashSet<Thing>> getHauledItems;
        private static bool plannerInstalled;

        [ThreadStatic]
        private static PlanningState currentPlan;

        private sealed class PlanningState
        {
            public readonly PlanningState Previous;
            public readonly Pawn Pawn;
            public readonly Thing Seed;
            public readonly HashSet<Thing> PreviousSkipThings;
            public readonly HashSet<IntVec3> PreviousSkipCells;
            public readonly Dictionary<DataNetwork, long> QueuedByNetwork = new Dictionary<DataNetwork, long>();
            public readonly Dictionary<(DataNetwork, ThingDef), long> QueuedByDef = new Dictionary<(DataNetwork, ThingDef), long>();
            public Job Job;
            public List<Thing> Endpoints;
            public Thing LastNetworkItem;
            public int LastNetworkCount;
            public bool TriedNetwork;

            public PlanningState(Pawn pawn, Thing seed)
            {
                Previous = currentPlan;
                Pawn = pawn;
                Seed = seed;
                PreviousSkipThings = (HashSet<Thing>)skipThingsField.GetValue(null);
                PreviousSkipCells = (HashSet<IntVec3>)skipCellsField.GetValue(null);
            }
        }

        private sealed class SkipState
        {
            public readonly HashSet<Thing> Set;
            public readonly List<Thing> Added = new List<Thing>();

            public SkipState(HashSet<Thing> set)
            {
                Set = set;
            }
        }

        private static bool IsActive(string packageId)
        {
            return ModsConfig.IsActive(packageId) || ModsConfig.IsActive(packageId + ModMetaData.SteamModPostfix);
        }

        private static bool IsPuahPackage(string packageId)
        {
            return string.Equals(packageId, OriginalPackage, StringComparison.OrdinalIgnoreCase)
                || string.Equals(packageId, ContinuedPackage, StringComparison.OrdinalIgnoreCase)
                || string.Equals(packageId, OriginalPackage + ModMetaData.SteamModPostfix, StringComparison.OrdinalIgnoreCase)
                || string.Equals(packageId, ContinuedPackage + ModMetaData.SteamModPostfix, StringComparison.OrdinalIgnoreCase);
        }

        internal static void Install(Harmony modHarmony)
        {
            if (!IsActive(OriginalPackage) && !IsActive(ContinuedPackage))
            {
                return;
            }

            const BindingFlags members = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
            ModContentPack pack = LoadedModManager.RunningMods.FirstOrDefault(mod => IsPuahPackage(mod.PackageId));
            Assembly assembly = null;
            var harmony = new Harmony(modHarmony.Id + ".pickupandhaul");
            var patchTargets = new List<MethodBase>();
            MethodBase installing = null;
            try
            {
                assembly = pack?.assemblies.loadedAssemblies.FirstOrDefault(candidate => candidate.GetType(WorkGiverTypeName) != null);
                if (assembly == null)
                {
                    throw new TypeLoadException($"Could not find {WorkGiverTypeName} in the active mod's assemblies.");
                }

                Type workGiver = assembly.GetType(WorkGiverTypeName, throwOnError: true);
                Type storeTarget = workGiver.GetNestedType("StoreTarget", members)
                    ?? throw new TypeLoadException($"{WorkGiverTypeName}.StoreTarget was not found.");
                Type cellAllocation = workGiver.GetNestedType("CellAllocation", members)
                    ?? throw new TypeLoadException($"{WorkGiverTypeName}.CellAllocation was not found.");
                FieldInfo container = RequireField(storeTarget, "container", typeof(Thing), false);
                skipThingsField = RequireField(workGiver, "skipThings", typeof(HashSet<Thing>), true);
                skipCellsField = RequireField(workGiver, "skipCells", typeof(HashSet<IntVec3>), true);

                ParameterExpression key = Expression.Parameter(typeof(object), "key");
                getStoreTargetContainer = Expression.Lambda<Func<object, Thing>>(
                    Expression.Field(Expression.Convert(key, storeTarget), container), key).Compile();

                Type driver = assembly.GetType(PuahNamespace + ".JobDriver_HaulToInventory", throwOnError: true);
                hauledInventoryCompType = assembly.GetType(PuahNamespace + ".CompHauledToInventory", throwOnError: true);
                MethodInfo cargo = RequireMethod(hauledInventoryCompType, "GetHashSet", typeof(HashSet<Thing>), false);
                ParameterExpression comp = Expression.Parameter(typeof(ThingComp), "comp");
                getHauledItems = Expression.Lambda<Func<ThingComp, HashSet<Thing>>>(
                    Expression.Call(Expression.Convert(comp, hauledInventoryCompType), cargo), comp).Compile();

                MethodInfo jobOnThing = RequireMethod(workGiver, "JobOnThing", typeof(Job), false, typeof(Pawn), typeof(Thing), typeof(bool));
                MethodInfo allocate = RequireMethod(workGiver, "AllocateThingAtCell", typeof(bool), true,
                    typeof(Dictionary<,>).MakeGenericType(storeTarget, cellAllocation), typeof(Pawn), typeof(Thing), typeof(Job));
                MethodInfo addedMass = RequireMethod(workGiver, "AddedEncumberance", typeof(float), true, typeof(Pawn), typeof(Thing));
                MethodInfo countPastCapacity = RequireMethod(workGiver, "CountPastCapacity", typeof(int), true, typeof(Pawn), typeof(Thing), typeof(float));
                MethodInfo findMore = RequireMethod(driver, "FindMoreToHaul", typeof(Toil), false);
                RequireSingleCall(jobOnThing, allocate);
                RequireSingleCall(jobOnThing, addedMass);
                RequireSingleCall(jobOnThing, countPastCapacity);

                MethodInfo pickup = null;
                MethodInfo ceFit = null;
                Type compatibility = assembly.GetType(PuahNamespace + ".ModCompatibilityCheck", throwOnError: true);
                MethodInfo ceActive = RequireMethod(compatibility, "get_CombatExtendedIsActive", typeof(bool), true);
                if ((bool)ceActive.Invoke(null, null))
                {
                    Type inventory = assembly.GetType(PuahNamespace + ".InventoryUtilities", throwOnError: true);
                    Type helper = assembly.GetType(PuahNamespace + ".CompatHelper", throwOnError: true);
                    pickup = RequireMethod(inventory, "TryAddItemToInventory", typeof(bool), true,
                        typeof(Pawn), typeof(Thing), typeof(int), typeof(int).MakeByRefType(), typeof(bool));
                    ceFit = RequireMethod(helper, "CanFitInInventory", typeof(int), true, typeof(Pawn), typeof(Thing));
                    RequireSingleCall(pickup, ceFit);
                }

                installing = jobOnThing;
                patchTargets.Add(installing);
                harmony.CreateProcessor(jobOnThing)
                    .AddPrefix(Hook(nameof(BeginPlan), priority: Priority.First))
                    .AddPostfix(Hook(nameof(FinishPlan)))
                    .AddFinalizer(Hook(nameof(EndPlan)))
                    .AddInnerPostfix(Hook(nameof(UseQueuedMass), addedMass))
                    .AddInnerPostfix(Hook(nameof(KeepQueuedCount), countPastCapacity))
                    .Patch();
                var jobHooks = Harmony.GetPatchInfo(jobOnThing);
                RequireHook(jobHooks?.Prefixes, harmony, nameof(BeginPlan));
                RequireHook(jobHooks?.Postfixes, harmony, nameof(FinishPlan));
                RequireHook(jobHooks?.Finalizers, harmony, nameof(EndPlan));
                RequireHook(jobHooks?.InnerPostfixes, harmony, nameof(UseQueuedMass));
                RequireHook(jobHooks?.InnerPostfixes, harmony, nameof(KeepQueuedCount));

                installing = allocate;
                patchTargets.Add(installing);
                harmony.CreateProcessor(allocate)
                    .AddPrefix(Hook(nameof(Allocate)))
                    .AddFinalizer(Hook(nameof(RestoreSkippedEndpoints)))
                    .Patch();
                var allocationHooks = Harmony.GetPatchInfo(allocate);
                RequireHook(allocationHooks?.Prefixes, harmony, nameof(Allocate));
                RequireHook(allocationHooks?.Finalizers, harmony, nameof(RestoreSkippedEndpoints));

                installing = findMore;
                patchTargets.Add(installing);
                harmony.Patch(findMore, postfix: Hook(nameof(FinishLoadingNetworkCargo)));
                RequireHook(Harmony.GetPatchInfo(findMore)?.Postfixes, harmony, nameof(FinishLoadingNetworkCargo));

                if (pickup != null)
                {
                    installing = pickup;
                    patchTargets.Add(installing);
                    harmony.CreateProcessor(pickup)
                        .AddInnerPostfix(Hook(nameof(CapCombatExtendedPickup), ceFit))
                        .Patch();
                    RequireHook(Harmony.GetPatchInfo(pickup)?.InnerPostfixes, harmony, nameof(CapCombatExtendedPickup));
                }

                plannerInstalled = true;
                Logger.Message($"[Pick Up And Haul] Installed Matter Network batching for {pack.PackageId} ({assembly.GetName().Version}).");
            }
            catch (Exception ex)
            {
                plannerInstalled = false;
                var rollbackErrors = new List<string>();
                for (int i = patchTargets.Count - 1; i >= 0; i--)
                {
                    try
                    {
                        harmony.Unpatch(patchTargets[i], HarmonyPatchType.All, harmony.Id);
                    }
                    catch (Exception rollbackError)
                    {
                        rollbackErrors.Add($"{patchTargets[i].Name}: {rollbackError.GetBaseException().Message}");
                    }
                }

                string package = pack?.PackageId ?? $"{OriginalPackage} or {ContinuedPackage}";
                string version = assembly?.GetName().Version?.ToString()
                    ?? pack?.assemblies.loadedAssemblies.FirstOrDefault()?.GetName().Version?.ToString() ?? "unknown";
                string method = installing == null ? string.Empty : $" While patching {installing.FullDescription()}.";
                string rollback = rollbackErrors.Count == 0 ? string.Empty : $" Could not remove hooks for {string.Join(", ", rollbackErrors)}.";
                Log.Warning($"[Matter Network] Pick Up And Haul batching unavailable for {package} (assembly {version})." +
                    $"{method} {ex.GetBaseException().Message}{rollback} Check for a compatible Pick Up And Haul build.");
            }
        }

        private static FieldInfo RequireField(Type type, string name, Type fieldType, bool isStatic)
        {
            FieldInfo field = AccessTools.DeclaredField(type, name);
            if (field == null || field.FieldType != fieldType || field.IsStatic != isStatic)
            {
                throw new MissingFieldException(type.FullName, name);
            }

            return field;
        }

        private static MethodInfo RequireMethod(Type type, string name, Type result, bool isStatic, params Type[] parameters)
        {
            MethodInfo method = AccessTools.DeclaredMethod(type, name, parameters);
            if (method == null || method.ReturnType != result || method.IsStatic != isStatic || method.ContainsGenericParameters)
            {
                throw new MissingMethodException(type.FullName, name);
            }

            return method;
        }

        private static void RequireSingleCall(MethodInfo outer, MethodInfo inner)
        {
            int count = PatchProcessor.GetOriginalInstructions(outer).Count(instruction => instruction.Calls(inner));
            if (count != 1)
            {
                throw new InvalidOperationException($"Expected one call to {inner.FullDescription()} in {outer.FullDescription()}, found {count}.");
            }
        }

        private static HarmonyMethod Hook(string name, MethodInfo inner = null, int priority = Priority.Normal)
        {
            var hook = new HarmonyMethod(AccessTools.DeclaredMethod(typeof(PickupAndHaulCompat), name)) { priority = priority };
            if (inner != null)
            {
                hook.innerTarget = new InnerTarget(inner);
            }

            return hook;
        }

        private static void RequireHook(IEnumerable<Patch> patches, Harmony harmony, string name)
        {
            if (patches == null || !patches.Any(patch => patch.owner == harmony.Id && patch.PatchMethod.Name == name))
            {
                throw new InvalidOperationException($"Harmony did not register {name}.");
            }
        }

        // Exclusive PUAH endpoint claims would hide the destination from other haulers and unloads.
        // Vanilla HaulToContainer still uses its own endpoint en-route tracking.
        [HarmonyPatch(typeof(ReservationManager), nameof(ReservationManager.Reserve))]
        public static class ReservationManager_Reserve
        {
            [HarmonyPrepare]
            public static bool Prepare() => IsActive(OriginalPackage) || IsActive(ContinuedPackage);

            public static bool Prefix(Job job, LocalTargetInfo target, ref bool __result)
            {
                if (target.Thing is NetworkBuilding and IHaulEnroute && job?.def?.driverClass?.Namespace == PuahNamespace)
                {
                    __result = true;
                    return false;
                }

                return true;
            }
        }

        private static void BeginPlan(Pawn __0, Thing __1, out PlanningState __state)
        {
            __state = null;
            if (!plannerInstalled)
            {
                return;
            }

            __state = new PlanningState(__0, __1);
            currentPlan = __state;
        }

        private static void FinishPlan(PlanningState __state, bool __2, ref Job __result)
        {
            if (__state == null || !__state.TriedNetwork || !ReferenceEquals(__result, __state.Job))
            {
                return;
            }

            // PUAH can append a zero-count entry when its ordinary allocation runs out of space.
            for (int i = __result.countQueue.Count - 1; i >= 0; i--)
            {
                if (__result.countQueue[i] <= 0)
                {
                    __result.countQueue.RemoveAt(i);
                    __result.targetQueueA.RemoveAt(i);
                }
            }

            if (__result.targetQueueA.Count == 0)
            {
                Pawn pawn = __state.Pawn;
                Thing seed = __state.Seed;
                JobMaker.ReturnToPool(__result);
                __result = seed.Spawned && !seed.IsForbidden(pawn) && HaulAIUtility.PawnCanAutomaticallyHaulFast(pawn, seed, __2)
                    ? HaulAIUtility.HaulToStorageJob(pawn, seed, __2)
                    : null;
            }
        }

        private static void EndPlan(PlanningState __state)
        {
            if (__state == null)
            {
                return;
            }

            currentPlan = __state.Previous;
            // PUAH itself uses static search sets. Nested workgiver calls must leave the outer sets intact.
            skipThingsField.SetValue(null, __state.PreviousSkipThings);
            skipCellsField.SetValue(null, __state.PreviousSkipCells);
        }

        private static bool Allocate(IDictionary __0, Pawn __1, Thing __2, Job __3, ref bool __result, out SkipState __state)
        {
            __state = null;
            IDictionary allocations = __0;
            Pawn pawn = __1;
            Thing item = __2;
            Job job = __3;
            PlanningState plan = currentPlan;
            if (plan == null || plan.Pawn != pawn)
            {
                return true;
            }

            bool first = plan.Job == null;
            if (first)
            {
                if (item != plan.Seed)
                {
                    return true;
                }

                plan.Job = job;
                plan.Endpoints = pawn.Map.haulDestinationManager.AllHaulDestinationsListInPriorityOrder
                    .OfType<Thing>().Where(IsNetworkIntake).ToList();
                // PUAH starts the dictionary with a seed entry. Keep seeds for ordinary storage there.
                if (IsNetworkIntake(job.targetB.Thing))
                {
                    plan.TriedNetwork = true;
                    object seedKey = allocations.Keys.Cast<object>().FirstOrDefault(entry => getStoreTargetContainer(entry) == job.targetB.Thing);
                    if (seedKey != null)
                    {
                        allocations.Remove(seedKey);
                    }
                }
            }

            if (!ReferenceEquals(plan.Job, job) || plan.Endpoints.Count == 0)
            {
                return true;
            }

            plan.LastNetworkItem = null;
            NetworkBuilding endpoint = first ? job.targetB.Thing as NetworkBuilding : null;
            if (!first && StoreUtility.TryFindBestBetterStorageFor(item, pawn, pawn.Map,
                    StoreUtility.CurrentStoragePriorityOf(item), pawn.Faction, out _, out IHaulDestination destination))
            {
                endpoint = destination as NetworkBuilding;
            }

            if (IsNetworkIntake(endpoint))
            {
                plan.TriedNetwork = true;
                if (endpoint.Spawned && endpoint.Map == pawn.Map && ((IHaulDestination)endpoint).HaulDestinationEnabled
                    && TryQueueNetworkPickup(plan, endpoint, item))
                {
                    __result = true;
                    return false;
                }
            }

            // PUAH's own non-slot search could allocate a routed endpoint again. Temporarily
            // exclude them while preserving its ordinary destination search and existing skips.
            __state = new SkipState((HashSet<Thing>)skipThingsField.GetValue(null));
            foreach (Thing intake in plan.Endpoints)
            {
                if (__state.Set.Add(intake))
                {
                    __state.Added.Add(intake);
                }
            }

            return true;
        }

        private static void RestoreSkippedEndpoints(SkipState __state)
        {
            if (__state != null)
            {
                foreach (Thing endpoint in __state.Added)
                {
                    __state.Set.Remove(endpoint);
                }
            }
        }

        private static bool TryQueueNetworkPickup(PlanningState plan, NetworkBuilding endpoint, Thing item)
        {
            DataNetwork network = endpoint.ParentNetwork;
            if (network == null || network.CanAcceptCount(item) <= 0)
            {
                return false;
            }

            var key = (network, item.def);
            long queued = plan.QueuedByNetwork.GetValueOrDefault(network);
            long queuedOfDef = plan.QueuedByDef.GetValueOrDefault(key);
            long count = Math.Min(item.stackCount, (long)network.TotalCapacityBytes - network.UsedBytes - queued);
            count = Math.Min(count, network.RemainingQuotaFor(item.def) - queuedOfDef);
            count = Math.Min(count, ((IHaulEnroute)endpoint).GetSpaceRemainingWithEnroute(item.def) - queuedOfDef);
            if (count <= 0)
            {
                return false;
            }

            Job job = plan.Job;
            double freeMass = MassUtility.FreeSpace(plan.Pawn);
            for (int i = 0; i < job.countQueue.Count; i++)
            {
                int queuedCount = job.countQueue[i];
                if (queuedCount > 0)
                {
                    freeMass -= queuedCount * (double)job.targetQueueA[i].Thing.GetStatValue(StatDefOf.Mass);
                }
            }

            float unitMass = item.GetStatValue(StatDefOf.Mass);
            if (unitMass > 0f)
            {
                count = (long)Math.Min(count, Math.Floor(Math.Max(0d, freeMass) / unitMass));
            }

            if (count <= 0)
            {
                return false;
            }

            job.targetQueueA.Add(item);
            job.countQueue.Add((int)count);
            if (job.targetB.Thing != endpoint && !job.targetQueueB.Contains(endpoint))
            {
                job.targetQueueB.Add(endpoint);
            }

            plan.QueuedByNetwork[network] = queued + count;
            plan.QueuedByDef[key] = queuedOfDef + count;
            plan.LastNetworkItem = item;
            plan.LastNetworkCount = (int)count;
            return true;
        }

        private static void UseQueuedMass(Pawn pawn, Thing thing, ref float __result)
        {
            if (currentPlan is PlanningState plan && plan.Pawn == pawn && plan.LastNetworkItem == thing)
            {
                float capacity = MassUtility.Capacity(pawn);
                __result = capacity > 0f ? plan.LastNetworkCount * thing.GetStatValue(StatDefOf.Mass) / capacity : 0f;
            }
        }

        private static void KeepQueuedCount(Pawn pawn, Thing thing, ref int __result)
        {
            if (currentPlan is PlanningState plan && plan.Pawn == pawn && plan.LastNetworkItem == thing)
            {
                __result = plan.LastNetworkCount;
            }
        }

        private static bool IsNetworkIntake(Thing thing) => thing is NetworkBuildingNetworkInterface or NetworkBuildingNetworkChute;

        private static bool HasNetworkTarget(Job job)
        {
            return job != null && (IsNetworkIntake(job.targetB.Thing)
                || job.targetQueueB?.Any(target => IsNetworkIntake(target.Thing)) == true);
        }

        private static void FinishLoadingNetworkCargo(JobDriver __instance, Toil __result)
        {
            if (!plannerInstalled)
            {
                return;
            }

            Action scan = __result.initAction;
            __result.initAction = () =>
            {
                Pawn pawn = __instance.pawn;
                if (HasNetworkTarget(__instance.job))
                {
                    ThingComp comp = pawn.AllComps.FirstOrDefault(hauledInventoryCompType.IsInstanceOfType);
                    if (comp != null && getHauledItems(comp).Any(item => item.holdingOwner == pawn.inventory.innerContainer))
                    {
                        return;
                    }
                }

                scan?.Invoke();
            };
        }

        private static void CapCombatExtendedPickup(Pawn pawn, Thing thing, [HarmonyOuter] int pickupCount, ref int __result)
        {
            Job job = pawn.CurJob;
            if (plannerInstalled && job?.def?.driverClass?.FullName == PuahNamespace + ".JobDriver_HaulToInventory"
                && job.targetA.Thing == thing && HasNetworkTarget(job))
            {
                __result = Math.Min(__result, pickupCount);
            }
        }
    }
}

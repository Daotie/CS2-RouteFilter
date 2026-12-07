using Game;
using Game.Common;
using Game.Pathfind;
using Game.Prefabs;
using Colossal.Entities;
using Game.Simulation;
using Game.Tools;
using Game.Vehicles;
using RouteFilter.Components;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace RouteFilter.Systems;

/// <summary>O(new candidates + 64 active approaches). No physical blockage or global scan.
/// Query-local graph exclusion is executed and restored by RestrictionPathfindHook.</summary>
public sealed partial class RoadEnforcementCoordinator : GameSystemBase
{
    private const int MaxAttempts = 64;
    private const uint DeadlineFrames = 240;
    [BurstCompile]
    private struct AdmitJob : IJob
    {
        [ReadOnly] public NativeArray<RerouteSafetyEvaluation> Evaluations;
        [ReadOnly] public EntityStorageInfoLookup Entities;
        [ReadOnly] public ComponentLookup<Deleted> Deleted;
        [ReadOnly] public ComponentLookup<Temp> Temporary;
        [ReadOnly] public ComponentLookup<Train> Trains;
        public ComponentLookup<CarCurrentLane> Current;
        [ReadOnly] public ComponentLookup<Game.Objects.Moving> Moving;
        [ReadOnly] public ComponentLookup<PrefabRef> Prefabs;
        [ReadOnly] public ComponentLookup<CarData> CarPrefabs;
        [ReadOnly] public ComponentLookup<Game.Net.CarLane> RoadLanes;
        [ReadOnly] public ComponentLookup<Game.Net.PedestrianLane> PedestrianLanes;
        [ReadOnly] public ComponentLookup<Game.Net.Curve> Curves;
        [ReadOnly] public ComponentLookup<Game.Common.Target> Destinations;
        public BufferLookup<CarNavigationLane> Navigation;
        public ComponentLookup<PathOwner> Owners;
        public NativeList<EnforcementAttempt> Attempts;
        public NativeParallelHashMap<Entity, int> ByVehicle;
        public NativeArray<uint> Counters;
        public NativeArray<ulong> Generations;
        public uint Frame;
        public int Revision;
        public bool EmergencyProtection;
        public Entity TraceVehicle;
        private void Trace(Entity vehicle, uint reason) { if (vehicle == TraceVehicle) Counters[22] = reason; }
        private bool Valid(Entity e) => e != Entity.Null && Entities.Exists(e) && !Deleted.HasComponent(e) && !Temporary.HasComponent(e);
        public void Execute()
        {
            Counters[22] = 0;
            for (var i = Attempts.Length - 1; i >= 0; i--)
            {
                var attempt = Attempts[i];
                if (!Valid(attempt.Vehicle) || !Valid(attempt.Target) || attempt.RestrictionRevision != Revision ||
                    !Current.TryGetComponent(attempt.Vehicle, out var current) || current.m_Lane != attempt.GateEntryLane ||
                    EnforcementPolicy.HasExpired(Frame, attempt.AbsoluteDeadlineFrame))
                {
                    if (Owners.TryGetComponent(attempt.Vehicle, out var owner) && EnforcementPolicy.OwnsRequest(attempt, owner.m_State, owner.m_ElementIndex))
                    {
                        owner.m_State = attempt.OriginalPathState;
                        Owners[attempt.Vehicle] = owner;
                        if (Current.TryGetComponent(attempt.Vehicle, out var restoredCurrent))
                        {
                            restoredCurrent.m_LaneFlags &= ~Game.Vehicles.CarLaneFlags.ClearedForPathfind;
                            Current[attempt.Vehicle] = restoredCurrent;
                        }
                    }
                    ByVehicle.Remove(attempt.Vehicle); Attempts.RemoveAtSwapBack(i);
                    if (i < Attempts.Length) ByVehicle[Attempts[i].Vehicle] = i;
                    continue;
                }
                if (attempt.State == EnforcementAttemptState.Requested && !attempt.QueryIntercepted && Owners.TryGetComponent(attempt.Vehicle, out var result) &&
                    (result.m_State & (PathFlags.Pending | PathFlags.Scheduled | PathFlags.Obsolete)) == 0)
                {
                    // A vanilla result without an owned query receipt proves nothing about our exclusion.
                    attempt.State = EnforcementAttemptState.Grandfathered;
                    Counters[8]++; Counters[19]++; Attempts[i] = attempt;
                }
            }
            for (var i = 0; i < Evaluations.Length; i++)
            {
                var v = Evaluations[i];
                var nextIndex = EnforcementPolicy.NavigationGateIndex(v.m_ViaLane, v.m_ViaLane2, v.m_ViaLane3);
                if (v.m_Verdict != RerouteSafetyVerdict.Safe) { Counters[9]++; Trace(v.m_Vehicle, 1); continue; }
                if (!Valid(v.m_Vehicle) || !Valid(v.m_Target) || Trains.HasComponent(v.m_Vehicle) || v.m_RestrictionRevision != Revision ||
                    Frame - v.m_EvaluationFrame > 2 || Frame - v.m_FirstSeenFrame > DeadlineFrames ||
                    !Current.TryGetComponent(v.m_Vehicle, out var current) || current.m_Lane != v.m_EntryLane ||
                    current.m_ChangeLane != Entity.Null || current.m_ChangeProgress != 0 ||
                    !Navigation.TryGetBuffer(v.m_Vehicle, out var nav) ||
                    nav.Length <= nextIndex || nav[nextIndex].m_Lane != v.m_NextLane ||
                    (nextIndex > 0 && nav[0].m_Lane != v.m_ViaLane) ||
                    (nextIndex > 1 && nav[1].m_Lane != v.m_ViaLane2) ||
                    (nextIndex > 2 && nav[2].m_Lane != v.m_ViaLane3))
                { Counters[14]++; Trace(v.m_Vehicle, 2); continue; }
                if (EmergencyProtection && EnforcementPolicy.IsExempt(v.m_Category)) { Counters[12]++; Trace(v.m_Vehicle, 3); continue; }
                if (ByVehicle.ContainsKey(v.m_Vehicle)) { Counters[10]++; Trace(v.m_Vehicle, 4); continue; }
                if (Attempts.Length >= MaxAttempts) { Counters[17]++; Trace(v.m_Vehicle, 5); continue; }
                if (!Destinations.TryGetComponent(v.m_Vehicle, out var destination) || destination.m_Target == Entity.Null)
                { Trace(v.m_Vehicle, 6); continue; }
                if (Frame - Counters[16] >= 64) { Counters[16] = Frame; Counters[18] = 0; }
                if (Counters[18] >= 8) { Counters[15]++; Trace(v.m_Vehicle, 7); continue; }
                if (!Owners.TryGetComponent(v.m_Vehicle, out var owner) || !EnforcementPolicy.CanRequestReroute(owner.m_State)) { Counters[11]++; Trace(v.m_Vehicle, 8); continue; }
                var gateEnd = current.m_CurvePosition.z;
                // Anchor the pathfind query origin on the current entry lane at gateEnd and clear
                // queued navigation lanes that lead into the restricted connector/target. This prevents
                // CarNavigationSystem.ClearNavigationLanes from truncating current.z to current.y and
                // prevents PathfindTargetSeeker.GetCarLane from advancing the query start into the
                // restricted turn connector or target lane.
                current.m_CurvePosition.z = gateEnd;
                current.m_LaneFlags |= Game.Vehicles.CarLaneFlags.ClearedForPathfind;
                Current[v.m_Vehicle] = current;
                nav.Clear();
                Counters[21]++;
                var before = owner.m_State; owner.m_State |= PathFlags.Obsolete; Owners[v.m_Vehicle] = owner;
                ByVehicle.TryAdd(v.m_Vehicle, Attempts.Length);
                Attempts.Add(new EnforcementAttempt { Vehicle = v.m_Vehicle, PhysicalVehicle = v.m_PhysicalVehicle, Target = v.m_Target, GateEntryLane = v.m_EntryLane, ViaLane = v.m_ViaLane,
                    ViaLane2 = v.m_ViaLane2,
                    ViaLane3 = v.m_ViaLane3,
                    OwnedLane = v.m_NextLane, MatchedPrefab = v.m_MatchedPrefab, Generation = ++Generations[0],
                    RestrictionRevision = Revision, OriginalPathState = before, WrittenPathState = owner.m_State,
                    OriginalElementIndex = owner.m_ElementIndex, RequestedFrame = Frame, AbsoluteDeadlineFrame = Frame + DeadlineFrames,
                    Braking = v.m_Braking, GeometryLength = v.m_VehicleGeometryLength,
                    NativeDestination = destination.m_Target, TraversalEnd = gateEnd,
                    Forward = gateEnd > current.m_CurvePosition.x,
                    Backend = EnforcementBackend.Road, State = EnforcementAttemptState.Requested, Category = v.m_Category });
                Counters[5]++; Counters[6]++; Counters[18]++;
                Trace(v.m_Vehicle, 9);
            }
        }
    }
    private NativeList<EnforcementAttempt> m_Attempts;
    private NativeParallelHashMap<Entity, int> m_ByVehicle;
    private NativeArray<uint> m_Counters;
    private NativeArray<ulong> m_Generations;
    private readonly uint[] m_LastCompletedCounters = new uint[23];
    private RestrictionSafetySystem m_Safety;
    private RestrictionIndexSystem m_Index;
    private SimulationSystem m_Simulation;
    private UpdateSystem m_Update;
    private JobHandle m_Work;
    private Entity m_AdmissionTraceVehicle;
    private bool m_MayHaveRequests;
    public bool EnforcementEnabled { get; set; } = true;
    public int ActiveLeases => 0;
    public int ActiveAttempts { get; private set; }
    private void SyncCounters()
    {
        for (var i = 0; i < m_Counters.Length; i++) m_LastCompletedCounters[i] = m_Counters[i];
        ActiveAttempts = m_Attempts.Length;
    }
    protected override void OnCreate()
    {
        base.OnCreate();
        m_Attempts = new NativeList<EnforcementAttempt>(MaxAttempts, Allocator.Persistent);
        m_ByVehicle = new NativeParallelHashMap<Entity, int>(MaxAttempts, Allocator.Persistent);
        m_Counters = new NativeArray<uint>(23, Allocator.Persistent);
        m_Generations = new NativeArray<ulong>(1, Allocator.Persistent);
        m_Safety = World.GetOrCreateSystemManaged<RestrictionSafetySystem>(); m_Index = World.GetOrCreateSystemManaged<RestrictionIndexSystem>();
        m_Simulation = World.GetOrCreateSystemManaged<SimulationSystem>(); m_Update = World.GetOrCreateSystemManaged<UpdateSystem>();
    }
    protected override void OnDestroy()
    { ReleaseAll(); m_Attempts.Dispose(); m_ByVehicle.Dispose(); m_Counters.Dispose(); m_Generations.Dispose(); base.OnDestroy(); }
    protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, GameMode mode)
    { ReleaseAll(); base.OnGamePreload(purpose, mode); }
    protected override void OnUpdate()
    {
        RestrictionPathfindHook.RetireCompleted();
        if (m_Update.currentPhase == SystemUpdatePhase.Serialize) { ReleaseAll(); return; }
        if (!m_Work.IsCompleted) return;
        m_Work.Complete(); SyncCounters(); m_MayHaveRequests = ActiveAttempts > 0;
        if (m_AdmissionTraceVehicle != Entity.Null && m_AdmissionTraceVehicle == P0Diagnostics.Vehicle)
            P0Diagnostics.Record("RoadAdmission", m_Counters[22] switch
            {
                1 => "SafetyNotSafe: see SafetyVerdict/SafetyReason",
                2 => "ApproachInvalid: revision/age/current lane/lane change/navigation prefix",
                3 => "IntentionalEmergencyProtectionExemption",
                4 => "ExistingApproachRecord: see AttemptState; not a new request",
                5 => "ActiveApproachCapacity64Reached",
                6 => "NativeDestinationMissing",
                7 => "AdmissionBudget8Per64SimulationFramesReached",
                8 => "PathOwnerMissingOrVanillaRequireNewPathNotRequestable",
                9 => "Admitted: one-shot Obsolete issued",
                _ => "NoEvaluationForSelectedVehicleInThisCompletedBatch"
            });
        foreach (var attempt in m_Attempts)
            if (attempt.Vehicle == P0Diagnostics.Vehicle && attempt.Target == P0Diagnostics.Target)
            {
                P0Diagnostics.Milestone("RerouteRequested", "True");
                P0Diagnostics.Record("AttemptGeneration", attempt.Generation.ToString());
                P0Diagnostics.Milestone("PathOwnerBefore", attempt.OriginalPathState.ToString());
                P0Diagnostics.Milestone("PathOwnerAfterRequest", attempt.WrittenPathState.ToString());
                P0Diagnostics.Record("AttemptState", $"state={attempt.State} intercepted={attempt.QueryIntercepted} entry={attempt.GateEntryLane} next={attempt.OwnedLane} expiry={attempt.AbsoluteDeadlineFrame}");
            }
        if (!P0Diagnostics.Restriction || !EnforcementEnabled || !RestrictionPathfindHook.Available || Mod.Settings?.EnableRoadEnforcement == false ||
            !World.GetOrCreateSystemManaged<RestrictionPersistenceSystem>().ConfigurationEditable || Mod.RestrictionsDirty)
        { if (m_Attempts.Length > 0) ReleaseAll(); return; }
        if (m_Index.ActiveTargetCount == 0 && m_Attempts.Length == 0) return;
        // EvaluationCount returns zero while fresh work is pending; use its deferred array/dependency.
        var evaluations = m_Safety.GetEvaluations(out var safetyDependency);
        m_MayHaveRequests = ActiveAttempts > 0 || m_Safety.EvaluationCount > 0;
        m_AdmissionTraceVehicle = P0Diagnostics.Vehicle;
        m_Work = new AdmitJob { Evaluations = evaluations, Entities = GetEntityStorageInfoLookup(), Deleted = GetComponentLookup<Deleted>(true),
            Temporary = GetComponentLookup<Temp>(true), Trains = GetComponentLookup<Train>(true), Current = GetComponentLookup<CarCurrentLane>(),
            Moving = GetComponentLookup<Game.Objects.Moving>(true), Prefabs = GetComponentLookup<PrefabRef>(true),
            CarPrefabs = GetComponentLookup<CarData>(true), RoadLanes = GetComponentLookup<Game.Net.CarLane>(true),
            PedestrianLanes = GetComponentLookup<Game.Net.PedestrianLane>(true), Curves = GetComponentLookup<Game.Net.Curve>(true),
            Navigation = GetBufferLookup<CarNavigationLane>(), Owners = GetComponentLookup<PathOwner>(), Attempts = m_Attempts,
            Destinations = GetComponentLookup<Game.Common.Target>(true),
            ByVehicle = m_ByVehicle, Counters = m_Counters, Generations = m_Generations, Frame = m_Simulation.frameIndex, Revision = m_Index.Revision,
            EmergencyProtection = Mod.Settings?.EmergencyProtection ?? true, TraceVehicle = m_AdmissionTraceVehicle }.Schedule(JobHandle.CombineDependencies(Dependency, safetyDependency));
        m_Safety.AddEvaluationReader(m_Work); Dependency = m_Work;
    }
    internal bool TryGetRequest(Entity vehicle, out EnforcementAttempt attempt)
        => TryGetRequest(vehicle, out attempt, out _);

    internal bool TryGetRequest(Entity vehicle, out EnforcementAttempt attempt, out string invariant)
    {
        attempt = default;
        invariant = "None";
        if (!m_MayHaveRequests && m_Work.IsCompleted && ActiveAttempts == 0) { invariant = "NoOwnedRoadAttemptForCanonicalVehicle"; return false; }
        m_Work.Complete();
        SyncCounters();
        m_MayHaveRequests = ActiveAttempts > 0;
        if (!m_ByVehicle.TryGetValue(vehicle, out var index)) { invariant = "NoOwnedRoadAttemptForCanonicalVehicle"; return false; }
        attempt = m_Attempts[index];
        if (attempt.State != EnforcementAttemptState.Requested) { invariant = "RoadAttemptAlreadyTerminal"; return false; }
        if (attempt.QueryIntercepted) { invariant = "OwnedQueryAlreadyIntercepted"; return false; }
        return true;
    }
    internal void MarkIntercepted(Entity vehicle)
    { if (m_ByVehicle.TryGetValue(vehicle, out var i)) { var a = m_Attempts[i]; a.QueryIntercepted = true; m_Attempts[i] = a; } }

    // Called while the exact native Action is still held by the hook, before no-route adoption.
    // The receipt is runtime-only and cannot be replaced by an unrelated Failed flag.
    internal bool ConsumeOwnedResult(in EnforcementAttempt captured, RoadQueryOutcome outcome,
        out RoadQueryOutcome accepted)
    {
        accepted = RoadQueryOutcome.EnforcementUncertain;
        m_Work.Complete();
        SyncCounters();
        if (!m_ByVehicle.TryGetValue(captured.Vehicle, out var i)) return RefuseReceipt(captured, "AttemptMissingFromVehicleMap");
        var attempt = m_Attempts[i];
        if (!EnforcementPolicy.OwnsRoadReceipt(attempt, captured)) return RefuseReceipt(captured, $"ReceiptIdentityMismatch liveGeneration={attempt.Generation} receiptGeneration={captured.Generation} state={attempt.State} intercepted={attempt.QueryIntercepted}");
        if (m_Index.Revision != attempt.RestrictionRevision) return RefuseReceipt(captured, $"RestrictionRevisionChanged current={m_Index.Revision} admitted={attempt.RestrictionRevision}");
        if (Mod.RestrictionsDirty) return RefuseReceipt(captured, "RestrictionIndexDirty");
        if (EnforcementPolicy.HasExpired(m_Simulation.frameIndex, attempt.AbsoluteDeadlineFrame)) return RefuseReceipt(captured, $"AbsoluteDeadlineExpired frame={m_Simulation.frameIndex} deadline={attempt.AbsoluteDeadlineFrame}");
        if (!ValidLive(attempt.Vehicle)) return RefuseReceipt(captured, "CanonicalVehicleDeletedOrTemporary");
        if (!ValidLive(attempt.Target)) return RefuseReceipt(captured, "RestrictedTargetDeletedOrTemporary");
        if (!ValidLive(attempt.OwnedLane)) return RefuseReceipt(captured, "ExcludedLaneDeletedOrTemporary");
        if (!ValidLive(attempt.NativeDestination)) return RefuseReceipt(captured, "NativeDestinationDeletedOrTemporary");
        if (EntityManager.HasComponent<Train>(attempt.Vehicle)) return RefuseReceipt(captured, "CanonicalVehicleIsRail");
        if (EntityManager.TryGetComponent(attempt.Vehicle, out Controller controller) &&
            controller.m_Controller != Entity.Null && controller.m_Controller != attempt.Vehicle) return RefuseReceipt(captured, "CanonicalControllerChanged");
        if (!EntityManager.TryGetComponent(attempt.Vehicle, out Game.Common.Target destination) ||
            destination.m_Target != attempt.NativeDestination) return RefuseReceipt(captured, "NativeDestinationChangedOrMissing");
        if (!StillForbidden(attempt)) return RefuseReceipt(captured, "ForbiddenPrefabNoLongerMatchesCurrentTargetAndLayout");
        if (!EntityManager.TryGetComponent(attempt.Vehicle, out CarCurrentLane current) ||
            current.m_Lane != attempt.GateEntryLane || current.m_ChangeLane != Entity.Null || current.m_ChangeProgress != 0 ||
            (attempt.Forward ? current.m_CurvePosition.x > attempt.TraversalEnd + 1e-4f : current.m_CurvePosition.x < attempt.TraversalEnd - 1e-4f)) return RefuseReceipt(captured, $"ApproachInvariantChanged currentLane={current.m_Lane} expectedEntry={attempt.GateEntryLane} changeLane={current.m_ChangeLane} changeProgress={current.m_ChangeProgress} position={current.m_CurvePosition.x} endpoint={attempt.TraversalEnd}");
        if (outcome == RoadQueryOutcome.ConfirmedNoAlternative)
        {
            if (!EntityManager.TryGetComponent(attempt.Vehicle, out PathOwner owner) ||
                !EnforcementPolicy.IsExpectedSetup(attempt, owner.m_State)) return RefuseReceipt(captured, $"OwnedPendingLifecycleChanged current={owner.m_State} expected={attempt.OriginalPathState | PathFlags.Pending}");
            // Vanilla's own deletion entry point marks the canonical vehicle and articulated layout
            // for normal cleanup; never delete lane/PathOwner state or scan unrelated vehicles.
            EntityManager.TryGetBuffer(attempt.Vehicle, true, out DynamicBuffer<LayoutElement> layout);
            if (layout.IsCreated)
                foreach (var part in layout)
                    if (!ValidLive(part.m_Vehicle) ||
                        (part.m_Vehicle != attempt.Vehicle && (!EntityManager.TryGetComponent(part.m_Vehicle, out Controller partOwner) ||
                         partOwner.m_Controller != attempt.Vehicle))) return RefuseReceipt(captured, $"LayoutOwnershipInvalid part={part.m_Vehicle} canonical={attempt.Vehicle}");
            // Returning/dummy delivery or transport AI terminates on the original empty native
            // result. Other states would request a depot path (or park a private car), so use
            // vanilla's deletion entry point instead of adding a retry/parking state machine.
            var nativeConsumer = HasNativeTerminalNoPathLifecycle(EntityManager, attempt.Vehicle, false);
            Mod.Log.Warn($"[RouteFilter.NoRouteRemoval] lifecycle={(nativeConsumer ? "NativeFailedResultConsumer" : "VehicleUtils.DeleteVehicle")} vehicle={attempt.Vehicle} prefab={attempt.MatchedPrefab} target={attempt.Target} revision={attempt.RestrictionRevision} generation={attempt.Generation} frame={m_Simulation.frameIndex} deadline={attempt.AbsoluteDeadlineFrame} outcome=NoPath build={Mod.BuildId}");
            if (!nativeConsumer)
            {
                var commands = World.GetOrCreateSystemManaged<EndFrameBarrier>().CreateCommandBuffer();
                VehicleUtils.DeleteVehicle(commands, attempt.Vehicle, layout);
                var includesHead = false;
                if (layout.IsCreated) foreach (var part in layout) if (part.m_Vehicle == attempt.Vehicle) includesHead = true;
                if (layout.IsCreated && layout.Length > 0 && !includesHead) commands.AddComponent(attempt.Vehicle, default(Deleted));
            }
            attempt.State = EnforcementAttemptState.ConfirmedNoAlternative;
            m_Counters[20]++; m_LastCompletedCounters[20] = m_Counters[20];
        }
        else if (outcome == RoadQueryOutcome.AlternativePathFound)
        { attempt.State = EnforcementAttemptState.Rerouted; m_Counters[7]++; m_LastCompletedCounters[7] = m_Counters[7]; }
        else { attempt.State = EnforcementAttemptState.Grandfathered; m_Counters[8]++; m_Counters[19]++; m_LastCompletedCounters[8] = m_Counters[8]; m_LastCompletedCounters[19] = m_Counters[19]; }
        m_Attempts[i] = attempt; accepted = outcome;
        P0Diagnostics.OwnedResult(attempt.Vehicle, outcome, attempt.Generation);
        if (attempt.Vehicle == P0Diagnostics.Vehicle)
            P0Diagnostics.Milestone("PathResult", $"ownedQueryOutcome={outcome} generation={attempt.Generation} prefab={attempt.MatchedPrefab} target={attempt.Target} revision={attempt.RestrictionRevision}; adopted path verification is separate");
        return true;
    }

    // Verified in Game.dll 1.6.0f1 DeliveryTruckAI, TransportCarAI and TransportTrainAI.
    // Reads current vanilla state only; never manufactures Failed/Stuck/Returning flags.
    internal static bool HasNativeTerminalNoPathLifecycle(EntityManager manager, Entity vehicle, bool rail)
    {
        if (!rail && manager.TryGetComponent(vehicle, out Game.Vehicles.DeliveryTruck delivery))
            return (delivery.m_State & (DeliveryTruckFlags.Returning | DeliveryTruckFlags.DummyTraffic)) != 0;
        if (rail ? !manager.HasBuffer<TrainNavigationLane>(vehicle) : !manager.HasComponent<Car>(vehicle)) return false;
        return (manager.TryGetComponent(vehicle, out Game.Vehicles.CargoTransport cargo) &&
                (cargo.m_State & (CargoTransportFlags.Returning | CargoTransportFlags.DummyTraffic)) != 0) ||
               (manager.TryGetComponent(vehicle, out Game.Vehicles.PublicTransport transport) &&
                (transport.m_State & (PublicTransportFlags.Returning | PublicTransportFlags.DummyTraffic)) != 0);
    }

    private static bool RefuseReceipt(in EnforcementAttempt attempt, string invariant)
    { P0Diagnostics.Grandfather(attempt.Vehicle, invariant); return true; }

    private bool ValidLive(Entity entity) => entity != Entity.Null && EntityManager.Exists(entity) &&
        !EntityManager.HasComponent<Deleted>(entity) && !EntityManager.HasComponent<Temp>(entity);

    private bool StillForbidden(in EnforcementAttempt attempt)
    {
        if (!EntityManager.TryGetBuffer(attempt.Target, true, out DynamicBuffer<RestrictedVehicleAssetV1> restricted)) return false;
        var forbidden = false;
        foreach (var item in restricted) if (item.m_Prefab == attempt.MatchedPrefab) forbidden = true;
        if (!forbidden) return false;
        return VehiclePrefabMatcher.StillMatches(attempt.PhysicalVehicle, attempt.Vehicle,
            attempt.MatchedPrefab, EntityManager);
    }
    public void ReleaseAll()
    {
        if (!m_Attempts.IsCreated) return;
        m_Work.Complete(); Dependency.Complete(); RestrictionPathfindHook.ReleaseAll();
        for (var i = 0; i < m_Attempts.Length; i++)
        {
            var attempt = m_Attempts[i];
            if (!EntityManager.Exists(attempt.Vehicle) || !EntityManager.HasComponent<PathOwner>(attempt.Vehicle)) continue;
            var owner = EntityManager.GetComponentData<PathOwner>(attempt.Vehicle);
            if (!EnforcementPolicy.OwnsRequest(attempt, owner.m_State, owner.m_ElementIndex)) continue;
            owner.m_State = attempt.OriginalPathState; EntityManager.SetComponentData(attempt.Vehicle, owner);
        }
        m_Attempts.Clear(); m_ByVehicle.Clear(); ActiveAttempts = 0; m_MayHaveRequests = false;
    }
    public void ResetRuntimeState()
    {
        ReleaseAll();
        for (var i = 0; i < m_Counters.Length; i++) { m_Counters[i] = 0; m_LastCompletedCounters[i] = 0; }
    }
    public void CopyCounters(NativeArray<uint> destination)
    {
        if (!destination.IsCreated || destination.Length < 20) return;
        if (m_Work.IsCompleted) { m_Work.Complete(); SyncCounters(); }
        for (var i = 0; i < System.Math.Min(destination.Length, m_LastCompletedCounters.Length); i++) destination[i] = m_LastCompletedCounters[i];
    }
}

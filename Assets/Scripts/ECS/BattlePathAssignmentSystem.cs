using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Transforms;

/// <summary>
/// Turns a confirmed Battle-Mode placement into marching orders without stalling the frame.
/// The rank-preserving assignment runs on the main thread (it needs every soldier's current rank and
/// costs microseconds), then a Burst job computes one A* path per soldier on a worker thread. This
/// system only gathers inputs, schedules the job, and copies the finished paths into soldier buffers
/// once it completes.
/// </summary>
[UpdateInGroup(typeof(SimulationSystemGroup))]
[UpdateAfter(typeof(FormationPlacementSystem))]
public partial struct BattlePathAssignmentSystem : ISystem
{
    private const int PathStride = 64;
    private const int MinPlanCapacity = 256;

    private EntityQuery navigationQuery;

    private bool planningPending;
    private bool warmedUp;
    private JobHandle planningHandle;
    private int planningCount;
    private float planningMoveSpeed;
    private uint planningEpoch;
    private quaternion planningFacing;
    private int planningSlotsPerRow;
    private Entity planningFormation;

    private NativeList<Entity> gatherSoldiers;
    private NativeList<float3> gatherStarts;
    private NativeList<int> gatherRows;

    private NativeArray<Entity> planSoldiers;
    private NativeArray<float3> planStarts;
    private NativeArray<float3> planGoals;
    private NativeArray<int> planSlotIndices;
    private NativeArray<int> planPathLengths;
    private NativeArray<float3> planPathPool;
    private int planCapacity;

    private FormationAssignmentScratch assignment;
    private PathfinderScratch pathScratch;
    private int pathScratchCells;

    public void OnCreate(ref SystemState state)
    {
        state.RequireForUpdate<BattleMoveRequest>();
        state.RequireForUpdate<FormationBattleSettings>();
        state.RequireForUpdate<GameModeState>();

        navigationQuery = state.GetEntityQuery(ComponentType.ReadOnly<NavigationGrid>());

        gatherSoldiers = new NativeList<Entity>(MinPlanCapacity, Allocator.Persistent);
        gatherStarts = new NativeList<float3>(MinPlanCapacity, Allocator.Persistent);
        gatherRows = new NativeList<int>(MinPlanCapacity, Allocator.Persistent);

        assignment = default;
        pathScratch = default;
        planCapacity = 0;
        pathScratchCells = 0;
        planningPending = false;
        warmedUp = false;
        planningSlotsPerRow = 1;
    }

    public void OnDestroy(ref SystemState state)
    {
        CompletePending();

        if (gatherSoldiers.IsCreated) gatherSoldiers.Dispose();
        if (gatherStarts.IsCreated) gatherStarts.Dispose();
        if (gatherRows.IsCreated) gatherRows.Dispose();

        DisposePlanBuffers();
        assignment.Dispose();
        pathScratch.Dispose();
    }

    public void OnUpdate(ref SystemState state)
    {
        // Publish a plan as soon as its worker job has finished.
        if (planningPending && planningHandle.IsCompleted)
        {
            planningHandle.Complete();
            planningPending = false;
            ApplyPlan(ref state);
        }

        TryWarmUp();

        // Let an in-flight plan finish first. The one-shot request stays set and is picked up on a
        // later frame; the epoch check below drops it if a newer placement superseded it.
        if (planningPending)
            return;

        RefRW<BattleMoveRequest> request = SystemAPI.GetSingletonRW<BattleMoveRequest>();
        BattleMoveRequest move = request.ValueRO;
        if (move.Formation == Entity.Null)
            return;

        // Consume regardless of validity so a stale request cannot linger.
        request.ValueRW.Formation = Entity.Null;
        request.ValueRW.SlotCount = 0;

        GameModeState modeState = SystemAPI.GetSingleton<GameModeState>();
        if (modeState.Mode != GameMode.Battle || move.PlacementEpoch != modeState.PlacementEpoch)
        {
            ClearMovePending(ref state, move.Formation);
            return;
        }

        if (move.SlotCount <= 0 || !SystemAPI.Exists(move.Formation))
        {
            ClearMovePending(ref state, move.Formation);
            return;
        }

        DynamicBuffer<FormationPlacementSlot> slots = SystemAPI.GetSingletonBuffer<FormationPlacementSlot>(true);
        int usableSlots = math.min(move.SlotCount, slots.Length);
        if (usableSlots <= 0)
        {
            ClearMovePending(ref state, move.Formation);
            return;
        }

        SchedulePlan(ref state, move.Formation, slots, usableSlots, move.Rotation, move.SlotsPerRow);
    }

    /// <summary>
    /// Runs a zero-count planning job once the grid exists so Burst compilation and the scratch
    /// allocations happen during startup instead of the first drag release.
    /// </summary>
    private void TryWarmUp()
    {
        if (warmedUp || planningPending || navigationQuery.IsEmptyIgnoreFilter)
            return;

        NavigationGrid navigation = navigationQuery.GetSingleton<NavigationGrid>();
        if (!navigation.Blob.IsCreated)
            return;

        int cells = navigation.Blob.Value.Width * navigation.Blob.Value.Height;
        if (cells <= 0)
            return;

        EnsurePlanCapacity(MinPlanCapacity);
        assignment.EnsureCapacity(MinPlanCapacity);
        EnsurePathScratch(cells);

        var warmup = new BattleMovePlanningJob
        {
            Starts = planStarts,
            Goals = planGoals,
            Count = 0,
            PathLengths = planPathLengths,
            PathPool = planPathPool,
            PathStride = PathStride,
            Navigation = default,
            HasNavigation = false,
            PathScratch = pathScratch
        };

        warmup.Schedule().Complete();
        warmedUp = true;
    }

    private void SchedulePlan(
        ref SystemState state,
        Entity formation,
        DynamicBuffer<FormationPlacementSlot> slots,
        int usableSlots,
        quaternion facing,
        int slotsPerRow)
    {
        gatherSoldiers.Clear();
        gatherStarts.Clear();
        gatherRows.Clear();

        foreach (var (transform, member, entity) in
                 SystemAPI.Query<RefRO<LocalTransform>, RefRO<FormationMember>>().WithEntityAccess())
        {
            if (member.ValueRO.Formation != formation)
                continue;

            gatherSoldiers.Add(entity);
            gatherStarts.Add(transform.ValueRO.Position);
            gatherRows.Add(member.ValueRO.Row);
        }

        int count = math.min(gatherSoldiers.Length, usableSlots);
        if (count <= 0)
            return;

        EnsurePlanCapacity(count);
        assignment.EnsureCapacity(count);

        for (int i = 0; i < count; i++)
        {
            planSoldiers[i] = gatherSoldiers[i];
            planStarts[i] = gatherStarts[i];

            assignment.SoldierPositions[i] = gatherStarts[i];
            assignment.SoldierRows[i] = gatherRows[i];
            assignment.Slots[i] = slots[i].Position;
        }

        if (slotsPerRow <= 0)
            slotsPerRow = count;

        float3 rowAxis = FormationAssignment.ResolveRowAxis(assignment.Slots, count, slotsPerRow);
        FormationAssignment.Solve(count, slotsPerRow, rowAxis, ref assignment);

        for (int i = 0; i < count; i++)
        {
            int slotIndex = assignment.Assignment[i];
            planSlotIndices[i] = slotIndex;
            planGoals[i] = assignment.Slots[slotIndex];
        }

        FormationBattleSettings settings = SystemAPI.GetSingleton<FormationBattleSettings>();
        planningMoveSpeed = settings.MoveSpeed;

        bool hasNavigation = false;
        NavigationGrid navigation = default;
        if (!navigationQuery.IsEmptyIgnoreFilter)
        {
            navigation = navigationQuery.GetSingleton<NavigationGrid>();
            if (navigation.Blob.IsCreated)
            {
                int cells = navigation.Blob.Value.Width * navigation.Blob.Value.Height;
                EnsurePathScratch(cells);
                hasNavigation = cells > 0;
            }
        }

        // The job must receive created containers even when navigation is unavailable and unused.
        if (!hasNavigation)
            EnsurePathScratch(1);

        planningEpoch = SystemAPI.GetSingleton<GameModeState>().PlacementEpoch;
        planningFacing = facing;
        planningSlotsPerRow = slotsPerRow;
        planningFormation = formation;

        FormationPlacementSystem.ApplySlotGrid(ref state, formation, slots, count, slotsPerRow, facing);

        var job = new BattleMovePlanningJob
        {
            Starts = planStarts,
            Goals = planGoals,
            Count = count,
            PathLengths = planPathLengths,
            PathPool = planPathPool,
            PathStride = PathStride,
            Navigation = navigation.Blob,
            HasNavigation = hasNavigation,
            PathScratch = pathScratch
        };

        planningHandle = job.Schedule();
        planningPending = true;
        planningCount = count;
    }

    private void ApplyPlan(ref SystemState state)
    {
        int count = planningCount;
        planningCount = 0;
        if (count <= 0)
            return;

        // Discard the plan if the mode changed or a newer placement superseded it. A newer request
        // bumps the epoch and keeps MovePending set for its own plan, so that case is left alone.
        // A mode change (for example Tab pressed mid-march) can never be picked up again, so the
        // pending flag must be released or the formation would never fire or close up again.
        GameModeState modeState = SystemAPI.GetSingleton<GameModeState>();
        if (modeState.Mode != GameMode.Battle)
        {
            ClearMovePending(ref state, planningFormation);
            return;
        }

        if (modeState.PlacementEpoch != planningEpoch)
            return;

        EntityManager entityManager = state.EntityManager;
        int slotsPerRow = math.max(1, planningSlotsPerRow);
        Entity plannedFormation = Entity.Null;

        for (int i = 0; i < count; i++)
        {
            Entity entity = planSoldiers[i];
            if (!entityManager.Exists(entity))
                continue;

            float3 goal = planGoals[i];
            int length = planPathLengths[i];
            int baseIndex = i * PathStride;

            if (length <= 0)
            {
                planPathPool[baseIndex] = goal;
                length = 1;
            }

            DynamicBuffer<PathWaypoint> path = entityManager.GetBuffer<PathWaypoint>(entity);
            path.Clear();
            for (int waypoint = 0; waypoint < length; waypoint++)
                path.Add(new PathWaypoint { Position = planPathPool[baseIndex + waypoint] });

            entityManager.SetComponentData(entity, new SoldierMovement
            {
                Target = goal,
                NextWaypoint = path[0].Position,
                Speed = planningMoveSpeed,
                StuckTime = 0f,
                WaypointIndex = 0,
                Facing = planningFacing
            });
            entityManager.SetComponentEnabled<SoldierMoving>(entity, true);

            int slotIndex = planSlotIndices[i];
            FormationMember member = entityManager.GetComponentData<FormationMember>(entity);
            member.SlotIndex = slotIndex;
            member.Row = slotIndex / slotsPerRow;
            member.SlotPosition = goal;
            entityManager.SetComponentData(entity, member);

            plannedFormation = member.Formation;
        }

        if (plannedFormation != Entity.Null && entityManager.Exists(plannedFormation))
        {
            FormationData data = entityManager.GetComponentData<FormationData>(plannedFormation);
            data.Facing = planningFacing;
            entityManager.SetComponentData(plannedFormation, data);
            ClearMovePending(ref state, plannedFormation);
        }
    }

    private static void ClearMovePending(ref SystemState state, Entity formation)
    {
        if (formation == Entity.Null)
            return;

        EntityManager entityManager = state.EntityManager;
        if (!entityManager.Exists(formation) || !entityManager.HasComponent<FormationCombat>(formation))
            return;

        FormationCombat combat = entityManager.GetComponentData<FormationCombat>(formation);
        combat.MovePending = 0;
        combat.MovePendingTime = 0f;
        entityManager.SetComponentData(formation, combat);
    }

    private void CompletePending()
    {
        if (!planningPending)
            return;

        planningHandle.Complete();
        planningPending = false;
        planningCount = 0;
    }

    private void EnsurePlanCapacity(int count)
    {
        if (planCapacity >= count && planSoldiers.IsCreated)
            return;

        DisposePlanBuffers();

        planCapacity = math.max(count, MinPlanCapacity);
        planSoldiers = new NativeArray<Entity>(planCapacity, Allocator.Persistent);
        planStarts = new NativeArray<float3>(planCapacity, Allocator.Persistent);
        planGoals = new NativeArray<float3>(planCapacity, Allocator.Persistent);
        planSlotIndices = new NativeArray<int>(planCapacity, Allocator.Persistent);
        planPathLengths = new NativeArray<int>(planCapacity, Allocator.Persistent);
        planPathPool = new NativeArray<float3>(planCapacity * PathStride, Allocator.Persistent);
    }

    private void EnsurePathScratch(int cells)
    {
        if (cells <= 0)
            return;

        if (pathScratchCells >= cells && pathScratch.IsReadyFor(cells))
            return;

        pathScratch.EnsureCapacity(cells);
        pathScratchCells = cells;
    }

    private void DisposePlanBuffers()
    {
        if (planSoldiers.IsCreated) planSoldiers.Dispose();
        if (planStarts.IsCreated) planStarts.Dispose();
        if (planGoals.IsCreated) planGoals.Dispose();
        if (planSlotIndices.IsCreated) planSlotIndices.Dispose();
        if (planPathLengths.IsCreated) planPathLengths.Dispose();
        if (planPathPool.IsCreated) planPathPool.Dispose();

        planSoldiers = default;
        planStarts = default;
        planGoals = default;
        planSlotIndices = default;
        planPathLengths = default;
        planPathPool = default;
        planCapacity = 0;
    }
}

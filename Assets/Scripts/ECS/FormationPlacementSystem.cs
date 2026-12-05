using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

/// <summary>
/// Consumes the slots the player previewed with the existing formation placement drag. In
/// Deployment mode every soldier of the formation is snapped into its slot immediately; in Battle
/// mode the slots are forwarded to <see cref="BattlePathAssignmentSystem"/> and soldiers walk there
/// instead. Both modes assign slots with <see cref="FormationAssignment"/>, so a new formation keeps
/// soldiers in the ranks they already hold instead of reshuffling the unit.
/// </summary>
[UpdateInGroup(typeof(SimulationSystemGroup))]
[UpdateAfter(typeof(FormationSelectionSystem))]
public partial struct FormationPlacementSystem : ISystem
{
    private NativeList<Entity> gatheredSoldiers;
    private NativeHashMap<Entity, int> assignedSlots;
    private FormationAssignmentScratch assignment;

    public void OnCreate(ref SystemState state)
    {
        state.RequireForUpdate<FormationPlacementRequest>();
        state.RequireForUpdate<GameModeState>();

        gatheredSoldiers = new NativeList<Entity>(256, Allocator.Persistent);
        assignedSlots = new NativeHashMap<Entity, int>(256, Allocator.Persistent);
        assignment = default;
    }

    public void OnDestroy(ref SystemState state)
    {
        if (gatheredSoldiers.IsCreated)
            gatheredSoldiers.Dispose();

        if (assignedSlots.IsCreated)
            assignedSlots.Dispose();

        assignment.Dispose();
    }

    public void OnUpdate(ref SystemState state)
    {
        RefRW<FormationPlacementRequest> request = SystemAPI.GetSingletonRW<FormationPlacementRequest>();
        Entity formation = request.ValueRO.Formation;
        if (formation == Entity.Null)
            return;

        int slotCount = request.ValueRO.SlotCount;
        quaternion facing = request.ValueRO.Rotation;
        int slotsPerRow = request.ValueRO.SlotsPerRow;

        request.ValueRW.Formation = Entity.Null;
        request.ValueRW.SlotCount = 0;
        request.ValueRW.Rotation = quaternion.identity;
        request.ValueRW.SlotsPerRow = 0;

        if (slotCount <= 0 || !SystemAPI.Exists(formation))
            return;

        DynamicBuffer<FormationPlacementSlot> slots = SystemAPI.GetSingletonBuffer<FormationPlacementSlot>(true);
        int usableSlots = math.min(slotCount, slots.Length);
        if (usableSlots <= 0)
            return;

        // A single-row layout never needs the lateral axis, and the rank of every slot is 0.
        if (slotsPerRow <= 0)
            slotsPerRow = usableSlots;

        RefRW<GameModeState> modeState = SystemAPI.GetSingletonRW<GameModeState>();
        GameMode mode = modeState.ValueRO.Mode;
        uint epoch = modeState.ValueRO.PlacementEpoch + 1;
        modeState.ValueRW.PlacementEpoch = epoch;

        // Battle mode hands the confirmed slots to the path assignment system instead of teleporting.
        if (mode == GameMode.Battle)
        {
            RefRW<BattleMoveRequest> battle = SystemAPI.GetSingletonRW<BattleMoveRequest>();
            battle.ValueRW.Formation = formation;
            battle.ValueRW.SlotCount = usableSlots;
            battle.ValueRW.Rotation = facing;
            battle.ValueRW.SlotsPerRow = slotsPerRow;
            battle.ValueRW.Generation++;
            battle.ValueRW.PlacementEpoch = epoch;

            // Block volleys while the plan is being built; soldiers are not moving yet.
            EntityManager entityManager = state.EntityManager;
            FormationCombat combat = entityManager.GetComponentData<FormationCombat>(formation);
            combat.MovePending = 1;
            combat.MovePendingTime = 0f;
            entityManager.SetComponentData(formation, combat);
            return;
        }

        AssignAndSnap(ref state, formation, slots, usableSlots, slotsPerRow, facing);
    }

    /// <summary>
    /// Matches soldiers to slots while preserving ranks, then snaps each soldier (and its ring) into
    /// the assigned slot facing the requested direction. Every transform write goes through a query
    /// so ECS syncs the transform jobs scheduled by other systems before this system writes.
    /// </summary>
    private void AssignAndSnap(
        ref SystemState state,
        Entity formation,
        DynamicBuffer<FormationPlacementSlot> slots,
        int usableSlots,
        int slotsPerRow,
        quaternion facing)
    {
        gatheredSoldiers.Clear();
        assignment.EnsureCapacity(usableSlots);

        foreach (var (transform, member, entity) in
                 SystemAPI.Query<RefRO<LocalTransform>, RefRO<FormationMember>>().WithEntityAccess())
        {
            if (member.ValueRO.Formation != formation)
                continue;

            int index = gatheredSoldiers.Length;
            if (index >= usableSlots)
                break;

            gatheredSoldiers.Add(entity);
            assignment.SoldierPositions[index] = transform.ValueRO.Position;
            assignment.SoldierRows[index] = member.ValueRO.Row;
            assignment.Slots[index] = slots[index].Position;
        }

        int count = gatheredSoldiers.Length;
        if (count <= 0)
            return;

        float3 rowAxis = FormationAssignment.ResolveRowAxis(assignment.Slots, count, slotsPerRow);
        FormationAssignment.Solve(count, slotsPerRow, rowAxis, ref assignment);

        assignedSlots.Clear();
        if (assignedSlots.Capacity < count)
            assignedSlots.Capacity = math.max(count, 64);

        for (int i = 0; i < count; i++)
            assignedSlots[gatheredSoldiers[i]] = assignment.Assignment[i];

        ApplySnappedSoldiers(ref state, formation, slots, slotsPerRow, facing);
        ApplySnappedRings(ref state, formation, slots);
        ApplySlotGrid(ref state, formation, slots, usableSlots, slotsPerRow, facing);
    }

    /// <summary>
    /// Persists the confirmed layout so the formation keeps an authoritative grid to compact its
    /// ranks against when soldiers die.
    /// </summary>
    internal static void ApplySlotGrid(
        ref SystemState state,
        Entity formation,
        DynamicBuffer<FormationPlacementSlot> slots,
        int usableSlots,
        int slotsPerRow,
        quaternion facing)
    {
        EntityManager entityManager = state.EntityManager;
        FormationData data = entityManager.GetComponentData<FormationData>(formation);
        data.Facing = facing;
        data.SlotsPerRow = math.max(1, slotsPerRow);
        data.SlotCount = usableSlots;
        entityManager.SetComponentData(formation, data);

        if (!entityManager.HasBuffer<FormationSlot>(formation))
            return;

        DynamicBuffer<FormationSlot> grid = entityManager.GetBuffer<FormationSlot>(formation);
        grid.ResizeUninitialized(usableSlots);
        for (int i = 0; i < usableSlots; i++)
            grid[i] = new FormationSlot { Position = slots[i].Position };
    }

    private void ApplySnappedSoldiers(
        ref SystemState state,
        Entity formation,
        DynamicBuffer<FormationPlacementSlot> slots,
        int slotsPerRow,
        quaternion facing)
    {
        EntityManager entityManager = state.EntityManager;

        foreach (var (transform, member, movement, entity) in
                 SystemAPI.Query<RefRW<LocalTransform>, RefRW<FormationMember>, RefRW<SoldierMovement>>()
                     .WithEntityAccess())
        {
            if (member.ValueRO.Formation != formation)
                continue;

            if (!assignedSlots.TryGetValue(entity, out int slotIndex))
                continue;

            float3 slotPosition = slots[slotIndex].Position;

            transform.ValueRW.Position = slotPosition;
            transform.ValueRW.Rotation = facing;

            member.ValueRW.SlotIndex = slotIndex;
            member.ValueRW.Row = slotIndex / slotsPerRow;
            member.ValueRW.SlotPosition = slotPosition;

            // Deployment is deterministic: cancel any leftover march and park the movement state.
            movement.ValueRW = new SoldierMovement
            {
                Target = slotPosition,
                NextWaypoint = slotPosition,
                Speed = 0f,
                StuckTime = 0f,
                WaypointIndex = 0,
                Facing = facing
            };

            entityManager.SetComponentEnabled<SoldierMoving>(entity, false);
            entityManager.GetBuffer<PathWaypoint>(entity).Clear();
        }
    }

    private void ApplySnappedRings(
        ref SystemState state,
        Entity formation,
        DynamicBuffer<FormationPlacementSlot> slots)
    {
        foreach (var (transform, ring) in
                 SystemAPI.Query<RefRW<LocalTransform>, RefRW<FormationRingTag>>())
        {
            if (ring.ValueRO.Formation != formation)
                continue;

            if (!assignedSlots.TryGetValue(ring.ValueRO.Soldier, out int slotIndex))
                continue;

            transform.ValueRW.Position = slots[slotIndex].Position;
            ring.ValueRW.SlotIndex = slotIndex;
        }
    }
}

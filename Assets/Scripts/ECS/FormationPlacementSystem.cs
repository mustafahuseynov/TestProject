using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

/// <summary>
/// Consumes the slots the player previewed with the existing formation placement drag. In
/// Deployment mode every soldier of the formation is snapped into its slot immediately; in Battle
/// mode the slots are forwarded to <see cref="BattlePathAssignmentSystem"/> and soldiers walk
/// there instead. Slot indices are never changed, so each soldier keeps exactly one target slot.
/// </summary>
[UpdateInGroup(typeof(SimulationSystemGroup))]
[UpdateAfter(typeof(FormationSelectionSystem))]
public partial struct FormationPlacementSystem : ISystem
{
    public void OnCreate(ref SystemState state)
    {
        state.RequireForUpdate<FormationPlacementRequest>();
        state.RequireForUpdate<GameModeState>();
    }

    public void OnUpdate(ref SystemState state)
    {
        RefRW<FormationPlacementRequest> request = SystemAPI.GetSingletonRW<FormationPlacementRequest>();
        Entity formation = request.ValueRO.Formation;
        if (formation == Entity.Null)
            return;

        int slotCount = request.ValueRO.SlotCount;
        quaternion rotation = request.ValueRO.Rotation;

        request.ValueRW.Formation = Entity.Null;
        request.ValueRW.SlotCount = 0;
        request.ValueRW.Rotation = quaternion.identity;

        if (slotCount <= 0 || !SystemAPI.Exists(formation))
            return;

        DynamicBuffer<FormationPlacementSlot> slots = SystemAPI.GetSingletonBuffer<FormationPlacementSlot>(true);
        int usableSlots = math.min(slotCount, slots.Length);
        if (usableSlots <= 0)
            return;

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
            battle.ValueRW.Rotation = rotation;
            battle.ValueRW.Generation++;
            battle.ValueRW.PlacementEpoch = epoch;
            return;
        }

        EntityManager entityManager = state.EntityManager;

        foreach (var (transform, member, entity) in
                 SystemAPI.Query<RefRW<LocalTransform>, RefRO<FormationMember>>().WithEntityAccess())
        {
            if (member.ValueRO.Formation != formation)
                continue;

            int index = member.ValueRO.SlotIndex;
            if ((uint)index >= (uint)usableSlots)
                continue;

            float3 slotPosition = slots[index].Position;
            transform.ValueRW.Position = slotPosition;
            transform.ValueRW.Rotation = rotation;

            // Deployment is deterministic: cancel any leftover march and park the movement state.
            entityManager.SetComponentEnabled<SoldierMoving>(entity, false);
            entityManager.GetBuffer<PathWaypoint>(entity).Clear();
            entityManager.SetComponentData(entity, new SoldierMovement
            {
                Target = slotPosition,
                NextWaypoint = slotPosition,
                Speed = 0f,
                StuckTime = 0f,
                WaypointIndex = 0
            });
        }

        foreach (var (transform, ring) in
                 SystemAPI.Query<RefRW<LocalTransform>, RefRO<FormationRingTag>>())
        {
            if (ring.ValueRO.Formation != formation)
                continue;

            int index = ring.ValueRO.SlotIndex;
            if ((uint)index >= (uint)usableSlots)
                continue;

            transform.ValueRW.Position = slots[index].Position;
        }
    }
}

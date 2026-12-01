using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

/// <summary>
/// Applies the slots the player previewed with the existing formation placement drag to every
/// soldier of the requesting formation. Soldiers keep their slot index, so each entity ends up in
/// exactly one slot; the highlight rings follow their soldier's slot.
/// </summary>
[UpdateInGroup(typeof(SimulationSystemGroup))]
[UpdateAfter(typeof(FormationSelectionSystem))]
public partial struct FormationPlacementSystem : ISystem
{
    public void OnCreate(ref SystemState state)
    {
        state.RequireForUpdate<FormationPlacementRequest>();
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

        foreach (var (transform, member) in
                 SystemAPI.Query<RefRW<LocalTransform>, RefRO<FormationMember>>())
        {
            if (member.ValueRO.Formation != formation)
                continue;

            int index = member.ValueRO.SlotIndex;
            if ((uint)index >= (uint)usableSlots)
                continue;

            transform.ValueRW.Position = slots[index].Position;
            transform.ValueRW.Rotation = rotation;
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

using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Rendering;
using Unity.Transforms;

/// <summary>
/// Turns the pending click from <see cref="FormationSelectionInput"/> into a formation selection.
/// Picking runs against soldier entity transforms, so no colliders or GameObjects are involved, and
/// only the deselected / selected formations have their colors rewritten.
/// </summary>
[UpdateInGroup(typeof(SimulationSystemGroup))]
[UpdateBefore(typeof(FormationPlacementSystem))]
public partial struct FormationSelectionSystem : ISystem
{
    public void OnCreate(ref SystemState state)
    {
        state.RequireForUpdate<FormationSelectionInput>();
        state.RequireForUpdate<FormationSelectionState>();
    }

    public void OnUpdate(ref SystemState state)
    {
        RefRW<FormationSelectionInput> input = SystemAPI.GetSingletonRW<FormationSelectionInput>();
        if (input.ValueRO.HasClick == 0)
            return;

        input.ValueRW.HasClick = 0;

        float3 origin = input.ValueRO.RayOrigin;
        float3 direction = math.normalizesafe(input.ValueRO.RayDirection, new float3(0f, 0f, 1f));

        float closestDistance = float.MaxValue;
        Entity hitFormation = Entity.Null;

        foreach (var (transform, visual, member) in
                 SystemAPI.Query<RefRO<LocalTransform>, RefRO<SoldierVisualData>, RefRO<FormationMember>>())
        {
            if (!FormationPicking.RayIntersectsCapsule(
                    origin,
                    direction,
                    transform.ValueRO.Position,
                    visual.ValueRO.Radius,
                    visual.ValueRO.Height,
                    out float distance))
                continue;

            if (distance >= closestDistance)
                continue;

            closestDistance = distance;
            hitFormation = member.ValueRO.Formation;
        }

        Entity previous = SystemAPI.GetSingleton<FormationSelectionState>().Selected;
        if (previous == hitFormation)
            return;

        if (previous != Entity.Null && SystemAPI.Exists(previous))
        {
            SystemAPI.SetComponentEnabled<FormationSelected>(previous, false);
            ApplyVisuals(ref state, previous, false);
        }

        if (hitFormation != Entity.Null)
        {
            SystemAPI.SetComponentEnabled<FormationSelected>(hitFormation, true);
            ApplyVisuals(ref state, hitFormation, true);
        }

        SystemAPI.SetSingleton(new FormationSelectionState { Selected = hitFormation });
    }

    private void ApplyVisuals(ref SystemState state, Entity formation, bool selected)
    {
        FormationVisualStyle style = SystemAPI.GetSingleton<FormationVisualStyle>();
        float4 baseColor = SystemAPI.GetComponent<FormationData>(formation).BaseColor;
        float4 bodyColor = selected ? style.SelectedColor : baseColor;
        float4 ringColor = selected ? style.RingColor : new float4(style.RingColor.xyz, 0f);

        foreach (var (color, member) in
                 SystemAPI.Query<RefRW<URPMaterialPropertyBaseColor>, RefRO<FormationMember>>())
        {
            if (member.ValueRO.Formation == formation)
                color.ValueRW.Value = bodyColor;
        }

        EntityManager entityManager = state.EntityManager;

        // Ring entities stay in the world but are excluded from rendering while their formation is
        // not selected, so 10k transparent rings are not submitted every frame. Structural changes
        // are collected first because they cannot run while the query is being iterated.
        var ringsToShow = new NativeList<Entity>(64, Allocator.Temp);
        var ringsToHide = new NativeList<Entity>(64, Allocator.Temp);
        try
        {
            foreach (var (color, ring, ringEntity) in
                     SystemAPI.Query<RefRW<URPMaterialPropertyBaseColor>, RefRO<FormationRingTag>>()
                         .WithEntityAccess())
            {
                if (ring.ValueRO.Formation != formation)
                    continue;

                color.ValueRW.Value = ringColor;

                bool hidden = entityManager.HasComponent<DisableRendering>(ringEntity);
                if (selected && hidden)
                    ringsToShow.Add(ringEntity);
                else if (!selected && !hidden)
                    ringsToHide.Add(ringEntity);
            }

            if (ringsToShow.Length > 0)
                entityManager.RemoveComponent<DisableRendering>(ringsToShow.AsArray());

            if (ringsToHide.Length > 0)
                entityManager.AddComponent<DisableRendering>(ringsToHide.AsArray());
        }
        finally
        {
            ringsToShow.Dispose();
            ringsToHide.Dispose();
        }
    }
}

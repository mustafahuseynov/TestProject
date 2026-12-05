using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

/// <summary>
/// Maintains the formation line after casualties. A formation that lost soldiers waits for the
/// reorganization cooldown, then runs the local redistribution solver: only men physically near a
/// gap are re-seated, soldiers already walking keep their orders, and the rest of the rank keeps
/// firing and reloading. Runs while volleys are in progress; it never touches combat timers.
/// </summary>
[UpdateInGroup(typeof(SimulationSystemGroup))]
[UpdateAfter(typeof(CasualtyReinforcementSystem))]
[UpdateBefore(typeof(SoldierAnimationSystem))]
public partial struct FormationReorganizationSystem : ISystem
{
    private EntityQuery formationQuery;
    private EntityQuery soldierQuery;
    private ComponentLookup<SoldierMoving> movingLookup;

    private NativeList<Entity> gatheredSoldiers;
    private NativeList<int> gatheredSlots;
    private NativeList<float3> gatheredPositions;
    private NativeArray<byte> canMove;
    private NativeArray<float3> gridScratch;
    private FormationReorganizationScratch scratch;

    public void OnCreate(ref SystemState state)
    {
        state.RequireForUpdate<GameModeState>();
        state.RequireForUpdate<FormationBattleSettings>();
        state.RequireForUpdate<FormationCombatSettings>();
        state.RequireForUpdate<FormationCombat>();

        formationQuery = state.GetEntityQuery(
            ComponentType.ReadWrite<FormationCombat>(),
            ComponentType.ReadOnly<FormationData>());
        soldierQuery = state.GetEntityQuery(
            ComponentType.ReadOnly<SoldierTag>(),
            ComponentType.ReadOnly<FormationMember>(),
            ComponentType.ReadOnly<LocalTransform>());

        movingLookup = state.GetComponentLookup<SoldierMoving>(true);

        gatheredSoldiers = new NativeList<Entity>(256, Allocator.Persistent);
        gatheredSlots = new NativeList<int>(256, Allocator.Persistent);
        gatheredPositions = new NativeList<float3>(256, Allocator.Persistent);
        canMove = default;
        gridScratch = default;
        scratch = default;
    }

    public void OnDestroy(ref SystemState state)
    {
        if (gatheredSoldiers.IsCreated) gatheredSoldiers.Dispose();
        if (gatheredSlots.IsCreated) gatheredSlots.Dispose();
        if (gatheredPositions.IsCreated) gatheredPositions.Dispose();
        if (canMove.IsCreated) canMove.Dispose();
        if (gridScratch.IsCreated) gridScratch.Dispose();
        scratch.Dispose();
    }

    public void OnUpdate(ref SystemState state)
    {
        GameModeState mode = SystemAPI.GetSingleton<GameModeState>();
        if (mode.Mode != GameMode.Battle)
            return;

        movingLookup.Update(ref state);

        EntityManager entityManager = state.EntityManager;

        using NativeArray<Entity> formations = formationQuery.ToEntityArray(Allocator.Temp);
        using NativeArray<FormationCombat> combats = formationQuery.ToComponentDataArray<FormationCombat>(Allocator.Temp);
        using NativeArray<FormationData> datas = formationQuery.ToComponentDataArray<FormationData>(Allocator.Temp);

        using NativeArray<Entity> soldiers = soldierQuery.ToEntityArray(Allocator.Temp);
        using NativeArray<FormationMember> members = soldierQuery.ToComponentDataArray<FormationMember>(Allocator.Temp);
        using NativeArray<LocalTransform> transforms = soldierQuery.ToComponentDataArray<LocalTransform>(Allocator.Temp);

        float deltaTime = SystemAPI.Time.DeltaTime;
        FormationBattleSettings battleSettings = SystemAPI.GetSingleton<FormationBattleSettings>();
        FormationCombatSettings combatSettings = SystemAPI.GetSingleton<FormationCombatSettings>();
        FormationReorganizationTuning tuning = FormationReorganizationTuning.From(combatSettings);

        for (int f = 0; f < formations.Length; f++)
        {
            FormationCombat combat = combats[f];
            if (combat.RosterDirty == 0)
                continue;

            Entity formation = formations[f];

            // A pending player placement re-assigns everyone anyway; let it settle first.
            if (combat.MovePending != 0)
                continue;

            if (!entityManager.Exists(formation) || !entityManager.HasBuffer<FormationSlot>(formation))
            {
                combat.RosterDirty = 0;
                combat.ReorganizeTimer = 0f;
                entityManager.SetComponentData(formation, combat);
                continue;
            }

            if (combat.ReorganizeTimer > 0f)
            {
                combat.ReorganizeTimer = math.max(0f, combat.ReorganizeTimer - deltaTime);
                entityManager.SetComponentData(formation, combat);
                if (combat.ReorganizeTimer > 0f)
                    continue;
            }

            combat.RosterDirty = 0;
            entityManager.SetComponentData(formation, combat);

            Reorganize(
                entityManager,
                formation,
                datas[f],
                battleSettings.MoveSpeed,
                tuning,
                soldiers,
                members,
                transforms);
        }
    }

    private void Reorganize(
        EntityManager entityManager,
        Entity formation,
        in FormationData data,
        float moveSpeed,
        in FormationReorganizationTuning tuning,
        NativeArray<Entity> soldiers,
        NativeArray<FormationMember> members,
        NativeArray<LocalTransform> transforms)
    {
        DynamicBuffer<FormationSlot> slots = entityManager.GetBuffer<FormationSlot>(formation);
        int slotCount = slots.Length;
        int width = data.SlotsPerRow;
        if (slotCount < 2 || width <= 0)
            return;

        gatheredSoldiers.Clear();
        gatheredSlots.Clear();
        gatheredPositions.Clear();

        for (int i = 0; i < members.Length; i++)
        {
            if (members[i].Formation != formation)
                continue;

            gatheredSoldiers.Add(soldiers[i]);
            gatheredSlots.Add(members[i].SlotIndex);
            gatheredPositions.Add(transforms[i].Position);
        }

        int count = gatheredSoldiers.Length;
        if (count <= 0)
            return;

        EnsureMoveMask(count);
        for (int i = 0; i < count; i++)
        {
            Entity soldier = gatheredSoldiers[i];
            bool moving = movingLookup.HasComponent(soldier) && movingLookup.IsComponentEnabled(soldier);
            canMove[i] = (byte)(moving ? 0 : 1);
        }

        EnsureGridCapacity(slotCount);
        for (int i = 0; i < slotCount; i++)
            gridScratch[i] = slots[i].Position;

        // Local moves converge into adjacent slots, so a slightly looser arrival tolerance is
        // needed or men can hover a few centimetres apart forever.
        float spacing = 1f;
        if (slotCount > 1)
        {
            float3 delta = gridScratch[1] - gridScratch[0];
            delta.y = 0f;
            float length = math.length(delta);
            if (length > 0.05f)
                spacing = length;
        }

        float arriveTolerance = math.clamp(spacing * 0.4f, 0.15f, 0.45f);

        FormationReorganization.Solve(
            gatheredSlots.AsArray(),
            gatheredPositions.AsArray(),
            canMove.GetSubArray(0, count),
            width,
            gridScratch.GetSubArray(0, slotCount),
            tuning,
            ref scratch);

        for (int i = 0; i < count; i++)
        {
            Entity soldier = gatheredSoldiers[i];
            int target = scratch.TargetSlot[i];
            if (target == gatheredSlots[i] || canMove[i] == 0 || !entityManager.Exists(soldier))
                continue;

            MoveSoldier(
                entityManager,
                soldier,
                target,
                width,
                data.Facing,
                gridScratch[target],
                moveSpeed,
                arriveTolerance);
        }
    }

    private void EnsureMoveMask(int soldierCount)
    {
        if (canMove.IsCreated && canMove.Length >= soldierCount)
            return;

        if (canMove.IsCreated)
            canMove.Dispose();

        canMove = new NativeArray<byte>(math.max(soldierCount, 256), Allocator.Persistent);
    }

    private static void MoveSoldier(
        EntityManager entityManager,
        Entity soldier,
        int target,
        int width,
        quaternion facing,
        float3 position,
        float moveSpeed,
        float arriveTolerance)
    {
        if (!entityManager.HasComponent<FormationMember>(soldier) ||
            !entityManager.HasComponent<SoldierMovement>(soldier))
            return;

        FormationMember member = entityManager.GetComponentData<FormationMember>(soldier);
        member.SlotIndex = target;
        member.Row = target / math.max(1, width);
        member.SlotPosition = position;
        entityManager.SetComponentData(soldier, member);

        SoldierMovement movement = entityManager.GetComponentData<SoldierMovement>(soldier);
        movement.Target = position;
        movement.NextWaypoint = position;
        movement.Speed = movement.Speed > 0.01f ? movement.Speed : math.max(0.1f, moveSpeed);
        movement.StuckTime = 0f;
        movement.MoveTime = 0f;
        movement.ArriveTolerance = arriveTolerance;
        movement.WaypointIndex = 0;
        movement.Facing = facing;
        entityManager.SetComponentData(soldier, movement);

        DynamicBuffer<PathWaypoint> path = entityManager.GetBuffer<PathWaypoint>(soldier);
        path.Clear();
        path.Add(new PathWaypoint { Position = position });
        entityManager.SetComponentEnabled<SoldierMoving>(soldier, true);

        UpdateRingSlot(entityManager, soldier, target);
    }

    private static void UpdateRingSlot(EntityManager entityManager, Entity soldier, int slotIndex)
    {
        if (!entityManager.HasComponent<SoldierRingLink>(soldier))
            return;

        Entity ring = entityManager.GetComponentData<SoldierRingLink>(soldier).Ring;
        if (ring == Entity.Null || !entityManager.Exists(ring) ||
            !entityManager.HasComponent<FormationRingTag>(ring))
            return;

        FormationRingTag tag = entityManager.GetComponentData<FormationRingTag>(ring);
        tag.SlotIndex = slotIndex;
        entityManager.SetComponentData(ring, tag);
    }

    private void EnsureGridCapacity(int slotCount)
    {
        if (gridScratch.IsCreated && gridScratch.Length >= slotCount)
            return;

        if (gridScratch.IsCreated)
            gridScratch.Dispose();

        gridScratch = new NativeArray<float3>(math.max(slotCount, 256), Allocator.Persistent);
    }
}

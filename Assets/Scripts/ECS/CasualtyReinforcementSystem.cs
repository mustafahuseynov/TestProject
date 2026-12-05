using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

/// <summary>
/// Applies the casualties queued by <see cref="RangedDamageSystem"/>: removes the dead soldiers and
/// their rings and keeps the formation count in sync. Closing the resulting gaps is left to
/// <see cref="FormationReorganizationSystem"/>, which the formation is marked dirty for here. Only
/// runs in Battle mode.
/// </summary>
[UpdateInGroup(typeof(SimulationSystemGroup))]
[UpdateAfter(typeof(RangedDamageSystem))]
public partial struct CasualtyReinforcementSystem : ISystem
{
    private EntityQuery globalsQuery;

    public void OnCreate(ref SystemState state)
    {
        state.RequireForUpdate<GameModeState>();
        state.RequireForUpdate<CombatCasualty>();

        globalsQuery = state.GetEntityQuery(ComponentType.ReadWrite<CombatCasualty>());
    }

    public void OnUpdate(ref SystemState state)
    {
        GameModeState mode = SystemAPI.GetSingleton<GameModeState>();
        if (mode.Mode != GameMode.Battle || globalsQuery.IsEmptyIgnoreFilter)
            return;

        EntityManager entityManager = state.EntityManager;
        Entity globals = globalsQuery.GetSingletonEntity();
        DynamicBuffer<CombatCasualty> buffer = entityManager.GetBuffer<CombatCasualty>(globals);
        if (buffer.Length == 0)
            return;

        float reorganizeCooldown = 0.35f;
        if (state.EntityManager.HasComponent<FormationCombatSettings>(globals))
        {
            FormationCombatSettings settings = entityManager.GetComponentData<FormationCombatSettings>(globals);
            if (settings.ReorganizeCooldown > 0f)
                reorganizeCooldown = settings.ReorganizeCooldown;
        }

        // Structural changes invalidate the buffer, so copy the records and clear first.
        using NativeArray<CombatCasualty> records = buffer.ToNativeArray(Allocator.Temp);
        buffer.Clear();

        for (int i = 0; i < records.Length; i++)
        {
            CombatCasualty casualty = records[i];
            Entity soldier = casualty.Soldier;
            if (soldier == Entity.Null || !entityManager.Exists(soldier))
                continue;

            KillSoldier(entityManager, soldier);
            ApplyLoss(entityManager, casualty.Formation, reorganizeCooldown);
        }
    }

    private static void KillSoldier(EntityManager entityManager, Entity soldier)
    {
        if (entityManager.HasComponent<SoldierRingLink>(soldier))
        {
            Entity ring = entityManager.GetComponentData<SoldierRingLink>(soldier).Ring;
            if (ring != Entity.Null && entityManager.Exists(ring))
                entityManager.DestroyEntity(ring);
        }

        entityManager.DestroyEntity(soldier);
    }

    private static void ApplyLoss(EntityManager entityManager, Entity formation, float reorganizeCooldown)
    {
        if (formation == Entity.Null || !entityManager.Exists(formation) ||
            !entityManager.HasComponent<FormationData>(formation))
        {
            return;
        }

        FormationData data = entityManager.GetComponentData<FormationData>(formation);
        data.SoldierCount = math.max(0, data.SoldierCount - 1);
        entityManager.SetComponentData(formation, data);

        if (!entityManager.HasComponent<FormationCombat>(formation))
            return;

        FormationCombat combat = entityManager.GetComponentData<FormationCombat>(formation);
        if (data.SoldierCount == 0)
        {
            combat.Phase = VolleyPhase.Ready;
            combat.PhaseTimer = 0f;
            combat.ReleaseTimer = 0f;
            combat.ReleasePending = 0;
            combat.Released = 0;
            combat.MovePending = 0;
            combat.RosterDirty = 0;
            combat.OpportunityTimer = 0f;
            combat.ReorganizeTimer = 0f;
        }
        else
        {
            // Do not restore the ideal grid after every single death: arm a cooldown and let the
            // reorganization system decide how much of the line actually needs to shift.
            combat.RosterDirty = 1;
            if (combat.ReorganizeTimer <= 0f)
                combat.ReorganizeTimer = reorganizeCooldown;
        }

        entityManager.SetComponentData(formation, combat);
    }
}

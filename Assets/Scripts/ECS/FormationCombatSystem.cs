using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

/// <summary>
/// Drives the formation-level firing cadence. The formation decides when a firing opportunity
/// opens; every soldier decides for himself whether he is loaded, stationary and has a valid shot.
/// Reload timers run per soldier, so casualties, reorganization and marching never reset the rank's
/// progress and a moving soldier never blocks the men next to him. Only runs in Battle mode.
/// </summary>
[UpdateInGroup(typeof(SimulationSystemGroup))]
[UpdateAfter(typeof(SoldierMovementSystem))]
public partial struct FormationCombatSystem : ISystem
{
    private const float DefaultOpportunityFraction = 0.35f;
    private const float DefaultReloadJitter = 0.1f;
    private const float EmptyOpportunityRetry = 0.1f;

    private EntityQuery formationQuery;
    private EntityQuery soldierQuery;
    private ComponentLookup<SoldierMoving> movingLookup;

    private NativeList<Entity> formationList;
    private NativeList<int> shooters;
    private NativeList<int> targets;

    private bool wasInBattle;

    public void OnCreate(ref SystemState state)
    {
        state.RequireForUpdate<GameModeState>();
        state.RequireForUpdate<FormationCombatSettings>();
        state.RequireForUpdate<FormationCombat>();

        formationQuery = state.GetEntityQuery(ComponentType.ReadWrite<FormationCombat>());
        soldierQuery = state.GetEntityQuery(
            ComponentType.ReadOnly<SoldierTag>(),
            ComponentType.ReadOnly<FormationMember>(),
            ComponentType.ReadOnly<LocalTransform>(),
            ComponentType.ReadOnly<SoldierVolleyMember>(),
            ComponentType.ReadOnly<SoldierCombatState>());

        movingLookup = state.GetComponentLookup<SoldierMoving>(true);

        formationList = new NativeList<Entity>(8, Allocator.Persistent);
        shooters = new NativeList<int>(64, Allocator.Persistent);
        targets = new NativeList<int>(64, Allocator.Persistent);
        wasInBattle = false;
    }

    public void OnDestroy(ref SystemState state)
    {
        if (formationList.IsCreated) formationList.Dispose();
        if (shooters.IsCreated) shooters.Dispose();
        if (targets.IsCreated) targets.Dispose();
    }

    public void OnUpdate(ref SystemState state)
    {
        movingLookup.Update(ref state);

        GameModeState mode = SystemAPI.GetSingleton<GameModeState>();
        if (mode.Mode != GameMode.Battle)
        {
            if (wasInBattle)
                CancelAll(ref state);

            wasInBattle = false;
            return;
        }

        wasInBattle = true;

        float deltaTime = SystemAPI.Time.DeltaTime;
        if (deltaTime <= 0f)
            return;

        FormationCombatSettings settings = SystemAPI.GetSingleton<FormationCombatSettings>();

        using NativeArray<Entity> formationEntities = formationQuery.ToEntityArray(Allocator.Temp);
        if (formationEntities.Length == 0)
            return;

        EntityManager entityManager = state.EntityManager;

        using NativeArray<Entity> soldiers = soldierQuery.ToEntityArray(Allocator.Temp);
        using NativeArray<FormationMember> members = soldierQuery.ToComponentDataArray<FormationMember>(Allocator.Temp);
        using NativeArray<LocalTransform> transforms = soldierQuery.ToComponentDataArray<LocalTransform>(Allocator.Temp);
        using NativeArray<SoldierVolleyMember> volleys = soldierQuery.ToComponentDataArray<SoldierVolleyMember>(Allocator.Temp);
        using NativeArray<SoldierCombatState> combatStates = soldierQuery.ToComponentDataArray<SoldierCombatState>(Allocator.Temp);

        // Reload progress belongs to the soldier; nothing below resets it.
        AdvanceReloadTimers(entityManager, soldiers, combatStates, deltaTime);

        for (int f = 0; f < formationEntities.Length; f++)
        {
            Entity formation = formationEntities[f];
            if (!entityManager.Exists(formation) || !entityManager.HasComponent<FormationCombat>(formation))
                continue;

            FormationCombat combat = entityManager.GetComponentData<FormationCombat>(formation);
            if (combat.IsRanged == 0)
                continue;

            // A move lock should only live for the few frames a path plan takes. If it ever gets
            // stuck (a discarded plan, a missed clear), release it so the formation keeps fighting.
            if (combat.MovePending != 0)
            {
                combat.MovePendingTime += deltaTime;
                if (combat.MovePendingTime >= 5f)
                {
                    UnityEngine.Debug.LogWarning(
                        $"[Combat] formation {formation.Index} had a stale move lock for " +
                        $"{combat.MovePendingTime:0.0}s; cleared so it can fire and close up again.");
                    combat.MovePending = 0;
                    combat.MovePendingTime = 0f;
                }
            }
            else
            {
                combat.MovePendingTime = 0f;
            }

            if (combat.Enemy == Entity.Null ||
                !entityManager.Exists(combat.Enemy) ||
                !entityManager.HasComponent<FormationCombat>(combat.Enemy))
            {
                ResetCombat(entityManager, formation, combat, soldiers, members, volleys);
                continue;
            }

            bool hasEnemySoldier = false;
            bool hasOwnSoldier = false;

            for (int i = 0; i < members.Length; i++)
            {
                if (members[i].Formation == combat.Enemy)
                    hasEnemySoldier = true;

                if (members[i].Formation == formation)
                    hasOwnSoldier = true;
            }

            if (!hasOwnSoldier || !hasEnemySoldier ||
                !FormationCombatRules.TryComputeCenter(members, transforms, formation, out float3 center))
            {
                ResetCombat(entityManager, formation, combat, soldiers, members, volleys);
                continue;
            }

            bool inRange = FormationCombatRules.TryFindEnemyInRange(
                center,
                combat.FiringRange,
                soldiers,
                members,
                transforms,
                combat.Enemy,
                out _,
                out _);

            switch (combat.Phase)
            {
                case VolleyPhase.Ready:
                    combat.OpportunityTimer -= deltaTime;

                    // A pending march only blocks new opportunities; an in-flight volley still
                    // resolves and its moving shooters are skipped individually at release.
                    if (combat.OpportunityTimer > 0f || combat.MovePending != 0 || !inRange)
                        break;

                    bool started = TryStartVolley(
                        entityManager,
                        formation,
                        ref combat,
                        settings,
                        center,
                        soldiers,
                        members,
                        transforms,
                        volleys,
                        combatStates);

                    combat.OpportunityTimer = started
                        ? OpportunityInterval(combat.ReloadDuration, settings)
                        : EmptyOpportunityRetry;
                    break;

                case VolleyPhase.Firing:
                    combat.PhaseTimer -= deltaTime;
                    combat.ReleaseTimer -= deltaTime;

                    if (combat.Released == 0 && combat.ReleaseTimer <= 0f)
                    {
                        combat.ReleasePending = 1;
                        combat.Released = 1;
                    }

                    if (combat.PhaseTimer <= 0f)
                    {
                        ClearParticipants(entityManager, formation, soldiers, members, volleys);
                        combat.Phase = VolleyPhase.Ready;
                        combat.PhaseTimer = 0f;
                        combat.ReleasePending = 0;
                        combat.Released = 0;
                        combat.OpportunityTimer = OpportunityInterval(combat.ReloadDuration, settings);
                    }
                    break;
            }

            if (entityManager.Exists(formation))
                entityManager.SetComponentData(formation, combat);
        }
    }

    /// <summary>
    /// Recruits every front-rank soldier that is stationary, loaded and has a valid shot. The
    /// formation never waits for men that are still reloading or walking.
    /// </summary>
    private bool TryStartVolley(
        EntityManager entityManager,
        Entity formation,
        ref FormationCombat combat,
        in FormationCombatSettings settings,
        float3 center,
        NativeArray<Entity> soldiers,
        NativeArray<FormationMember> members,
        NativeArray<LocalTransform> transforms,
        NativeArray<SoldierVolleyMember> volleys,
        NativeArray<SoldierCombatState> combatStates)
    {
        shooters.Clear();
        targets.Clear();

        quaternion facing = entityManager.GetComponentData<FormationData>(formation).Facing;
        float3 lateralAxis = FormationCombatRules.LateralAxis(facing);

        int frontRow = FrontMostRow(members, formation);
        int enemyFrontRow = FrontMostRow(members, combat.Enemy);

        for (int i = 0; i < members.Length; i++)
        {
            if (members[i].Formation != formation || members[i].Row != frontRow)
                continue;

            if (IsMoving(soldiers[i]))
                continue;

            if (combatStates[i].Reloading != 0 || combatStates[i].ReloadTimer > 0f)
                continue;

            shooters.Add(i);
        }

        if (shooters.Length == 0)
            return false;

        // Front-rank enemies are preferred; back ranks are used only when the front rank is gone
        // or outnumbered by the shooters.
        for (int i = 0; i < members.Length; i++)
        {
            if (members[i].Formation == combat.Enemy && members[i].Row == enemyFrontRow)
                targets.Add(i);
        }

        int frontRankTargets = targets.Length;

        for (int i = 0; i < members.Length; i++)
        {
            if (members[i].Formation == combat.Enemy && members[i].Row != enemyFrontRow)
                targets.Add(i);
        }

        if (targets.Length == 0)
            return false;

        SortByLateral(shooters, 0, shooters.Length, lateralAxis, members, transforms);
        SortByLateral(targets, 0, frontRankTargets, lateralAxis, members, transforms);
        SortByRowThenLateral(targets, frontRankTargets, targets.Length, lateralAxis, members, transforms);

        uint volleyId = combat.VolleyId + 1;
        if (volleyId == 0)
            volleyId = 1;

        ClearParticipants(entityManager, formation, soldiers, members, volleys);

        int participantCount = 0;
        int targetPool = frontRankTargets > 0 ? frontRankTargets : targets.Length;

        float fireDuration = combat.FireDuration > 0.05f
            ? combat.FireDuration
            : math.max(0.1f, settings.FallbackFireDuration);
        float reloadDuration = combat.ReloadDuration > 0.05f
            ? combat.ReloadDuration
            : math.max(0.1f, settings.FallbackReloadDuration);
        float jitterFraction = settings.ReloadJitterFraction > 0f
            ? settings.ReloadJitterFraction
            : DefaultReloadJitter;

        for (int s = 0; s < shooters.Length; s++)
        {
            int shooterIndex = shooters[s];
            Entity shooter = soldiers[shooterIndex];

            // Spread the line across the target pool instead of having everyone pick the same man.
            int targetSlot = (int)((long)s * targetPool / shooters.Length);
            targetSlot = math.clamp(targetSlot, 0, targetPool - 1);
            int targetIndex = targets[targetSlot];
            Entity target = soldiers[targetIndex];

            bool valid = FormationCombatRules.PlanarDistance(center, transforms[targetIndex].Position) <=
                         combat.FiringRange + 0.01f;

            if (valid)
            {
                valid = FormationCombatRules.HasLineOfSight(
                    shooter,
                    target,
                    transforms[shooterIndex].Position,
                    transforms[targetIndex].Position,
                    settings,
                    soldiers,
                    members,
                    transforms);
            }

            entityManager.SetComponentData(shooter, new SoldierVolleyMember
            {
                Participating = (byte)(valid ? 1 : 0),
                Target = valid ? target : Entity.Null,
                VolleyId = volleyId
            });

            if (!valid)
                continue;

            participantCount++;

            float jitter = 1f + (Hash01(shooter) * 2f - 1f) * jitterFraction;
            float soldierReload = math.max(0.05f, reloadDuration * jitter);
            var combatState = new SoldierCombatState
            {
                FireTimer = fireDuration,
                ReloadTimer = soldierReload,
                ReloadDuration = soldierReload,
                Reloading = 1,
                LastVolleyId = volleyId
            };

            combatStates[shooterIndex] = combatState;
            entityManager.SetComponentData(shooter, combatState);
        }

        if (participantCount == 0)
        {
            ClearParticipants(entityManager, formation, soldiers, members, volleys);
            return false;
        }

        float releaseFraction = math.saturate(settings.ReleaseFraction <= 0f ? 0.35f : settings.ReleaseFraction);

        combat.VolleyId = volleyId;
        combat.FireDuration = fireDuration;
        combat.ReloadDuration = reloadDuration;
        combat.ReleaseTime = combat.ReleaseTime > 0f
            ? math.min(combat.ReleaseTime, fireDuration * 0.95f)
            : math.max(0.01f, fireDuration * releaseFraction);
        combat.Phase = VolleyPhase.Firing;
        combat.PhaseTimer = fireDuration;
        combat.ReleaseTimer = combat.ReleaseTime;
        combat.ReleasePending = 0;
        combat.Released = 0;
        return true;
    }

    private static float OpportunityInterval(float reloadDuration, in FormationCombatSettings settings)
    {
        float fraction = settings.VolleyOpportunityFraction > 0.01f
            ? settings.VolleyOpportunityFraction
            : DefaultOpportunityFraction;

        return math.max(0.05f, math.max(0.1f, reloadDuration) * fraction);
    }

    private static void AdvanceReloadTimers(
        EntityManager entityManager,
        NativeArray<Entity> soldiers,
        NativeArray<SoldierCombatState> states,
        float deltaTime)
    {
        for (int i = 0; i < states.Length; i++)
        {
            SoldierCombatState state = states[i];
            if (state.FireTimer <= 0f && state.ReloadTimer <= 0f && state.Reloading == 0)
                continue;

            state.FireTimer = math.max(0f, state.FireTimer - deltaTime);
            state.ReloadTimer = math.max(0f, state.ReloadTimer - deltaTime);
            state.Reloading = (byte)(state.ReloadTimer > 0f ? 1 : 0);
            states[i] = state;

            if (i < soldiers.Length)
                entityManager.SetComponentData(soldiers[i], state);
        }
    }

    private static int FrontMostRow(NativeArray<FormationMember> members, Entity formation)
    {
        int row = int.MaxValue;
        for (int i = 0; i < members.Length; i++)
        {
            if (members[i].Formation == formation)
                row = math.min(row, members[i].Row);
        }

        return row == int.MaxValue ? 0 : row;
    }

    private static float Hash01(Entity entity)
    {
        uint hash = (uint)entity.Index * 2654435761u ^
                    (uint)entity.Version * 2246822519u ^
                    0x9E3779B9u;
        hash ^= hash >> 15;
        hash *= 0x85EBCA6Bu;
        hash ^= hash >> 13;
        hash *= 0xC2B2AE35u;
        hash ^= hash >> 16;
        return (hash & 0xFFFFFFu) / 16777216f;
    }

    private void CancelAll(ref SystemState state)
    {
        EntityManager entityManager = state.EntityManager;
        using NativeArray<Entity> formations = formationQuery.ToEntityArray(Allocator.Temp);
        using NativeArray<Entity> soldiers = soldierQuery.ToEntityArray(Allocator.Temp);
        using NativeArray<FormationMember> members = soldierQuery.ToComponentDataArray<FormationMember>(Allocator.Temp);
        using NativeArray<SoldierVolleyMember> volleys = soldierQuery.ToComponentDataArray<SoldierVolleyMember>(Allocator.Temp);

        for (int f = 0; f < formations.Length; f++)
        {
            Entity formation = formations[f];
            if (!entityManager.Exists(formation) || !entityManager.HasComponent<FormationCombat>(formation))
                continue;

            FormationCombat combat = entityManager.GetComponentData<FormationCombat>(formation);
            ClearParticipants(entityManager, formation, soldiers, members, volleys);
            combat.Phase = VolleyPhase.Ready;
            combat.PhaseTimer = 0f;
            combat.ReleaseTimer = 0f;
            combat.ReleasePending = 0;
            combat.Released = 0;
            combat.OpportunityTimer = 0f;
            entityManager.SetComponentData(formation, combat);
        }
    }

    private static void ResetCombat(
        EntityManager entityManager,
        Entity formation,
        FormationCombat combat,
        NativeArray<Entity> soldiers,
        NativeArray<FormationMember> members,
        NativeArray<SoldierVolleyMember> volleys)
    {
        ClearParticipants(entityManager, formation, soldiers, members, volleys);
        combat.Phase = VolleyPhase.Ready;
        combat.PhaseTimer = 0f;
        combat.ReleaseTimer = 0f;
        combat.ReleasePending = 0;
        combat.Released = 0;
        combat.OpportunityTimer = 0f;
        entityManager.SetComponentData(formation, combat);
    }

    private static void ClearParticipants(
        EntityManager entityManager,
        Entity formation,
        NativeArray<Entity> soldiers,
        NativeArray<FormationMember> members,
        NativeArray<SoldierVolleyMember> volleys)
    {
        for (int i = 0; i < members.Length; i++)
        {
            if (members[i].Formation != formation || volleys[i].Participating == 0)
                continue;

            entityManager.SetComponentData(soldiers[i], new SoldierVolleyMember
            {
                Participating = 0,
                Target = Entity.Null,
                VolleyId = 0
            });
        }
    }

    private bool IsMoving(Entity entity)
    {
        return movingLookup.HasComponent(entity) && movingLookup.IsComponentEnabled(entity);
    }

    private static void SortByLateral(
        NativeList<int> indices,
        int start,
        int end,
        float3 axis,
        NativeArray<FormationMember> members,
        NativeArray<LocalTransform> transforms)
    {
        for (int i = start + 1; i < end; i++)
        {
            int index = indices[i];
            float key = math.dot(transforms[index].Position, axis);
            int j = i - 1;

            while (j >= start && math.dot(transforms[indices[j]].Position, axis) > key)
            {
                indices[j + 1] = indices[j];
                j--;
            }

            indices[j + 1] = index;
        }
    }

    private static void SortByRowThenLateral(
        NativeList<int> indices,
        int start,
        int end,
        float3 axis,
        NativeArray<FormationMember> members,
        NativeArray<LocalTransform> transforms)
    {
        for (int i = start + 1; i < end; i++)
        {
            int index = indices[i];
            int row = members[index].Row;
            float key = math.dot(transforms[index].Position, axis);
            int j = i - 1;

            while (j >= start)
            {
                int other = indices[j];
                int otherRow = members[other].Row;
                float otherKey = math.dot(transforms[other].Position, axis);

                if (otherRow < row || (otherRow == row && otherKey <= key))
                    break;

                indices[j + 1] = indices[j];
                j--;
            }

            indices[j + 1] = index;
        }
    }
}

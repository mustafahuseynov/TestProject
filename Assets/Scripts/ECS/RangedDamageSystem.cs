using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

/// <summary>
/// Resolves the shots of every formation whose volley has reached its release moment. All shots are
/// gathered before any casualty is queued, so simultaneous volleys see the same pre-death state and
/// a soldier hit by several shooters dies exactly once.
/// </summary>
[UpdateInGroup(typeof(SimulationSystemGroup))]
[UpdateAfter(typeof(FormationCombatSystem))]
public partial struct RangedDamageSystem : ISystem
{
    private EntityQuery formationQuery;
    private EntityQuery soldierQuery;
    private EntityQuery globalsQuery;
    private ComponentLookup<SoldierMoving> movingLookup;
    private NativeHashSet<Entity> hitSoldiers;

    public void OnCreate(ref SystemState state)
    {
        state.RequireForUpdate<GameModeState>();
        state.RequireForUpdate<FormationCombatSettings>();
        state.RequireForUpdate<CombatCasualty>();

        formationQuery = state.GetEntityQuery(ComponentType.ReadWrite<FormationCombat>());
        soldierQuery = state.GetEntityQuery(
            ComponentType.ReadOnly<SoldierTag>(),
            ComponentType.ReadOnly<FormationMember>(),
            ComponentType.ReadOnly<LocalTransform>(),
            ComponentType.ReadOnly<SoldierVolleyMember>());
        globalsQuery = state.GetEntityQuery(ComponentType.ReadWrite<CombatCasualty>());

        movingLookup = state.GetComponentLookup<SoldierMoving>(true);
        hitSoldiers = new NativeHashSet<Entity>(256, Allocator.Persistent);
    }

    public void OnDestroy(ref SystemState state)
    {
        if (hitSoldiers.IsCreated) hitSoldiers.Dispose();
    }

    public void OnUpdate(ref SystemState state)
    {
        GameModeState mode = SystemAPI.GetSingleton<GameModeState>();
        if (mode.Mode != GameMode.Battle || globalsQuery.IsEmptyIgnoreFilter)
            return;

        EntityManager entityManager = state.EntityManager;
        FormationCombatSettings settings = SystemAPI.GetSingleton<FormationCombatSettings>();
        movingLookup.Update(ref state);

        using NativeArray<Entity> formations = formationQuery.ToEntityArray(Allocator.Temp);
        using NativeArray<Entity> soldiers = soldierQuery.ToEntityArray(Allocator.Temp);
        using NativeArray<FormationMember> members = soldierQuery.ToComponentDataArray<FormationMember>(Allocator.Temp);
        using NativeArray<LocalTransform> transforms = soldierQuery.ToComponentDataArray<LocalTransform>(Allocator.Temp);
        using NativeArray<SoldierVolleyMember> volleys = soldierQuery.ToComponentDataArray<SoldierVolleyMember>(Allocator.Temp);

        Entity globals = globalsQuery.GetSingletonEntity();
        DynamicBuffer<CombatCasualty> casualties = entityManager.GetBuffer<CombatCasualty>(globals);
        hitSoldiers.Clear();

        // The queue is owned by CasualtyReinforcementSystem, which clears it after consuming it.
        // Producers only append, so a casualty queued by another source is never discarded here.

        for (int f = 0; f < formations.Length; f++)
        {
            Entity formation = formations[f];
            if (!entityManager.Exists(formation) || !entityManager.HasComponent<FormationCombat>(formation))
                continue;

            FormationCombat combat = entityManager.GetComponentData<FormationCombat>(formation);
            if (combat.ReleasePending == 0)
                continue;

            combat.ReleasePending = 0;
            entityManager.SetComponentData(formation, combat);

            if (!FormationCombatRules.TryComputeCenter(members, transforms, formation, out float3 center))
                continue;

            for (int i = 0; i < members.Length; i++)
            {
                if (members[i].Formation != formation)
                    continue;

                SoldierVolleyMember volley = volleys[i];
                if (volley.Participating == 0 || volley.VolleyId != combat.VolleyId)
                    continue;

                // A soldier cannot fire while he is walking into a new slot; the rest of the rank
                // still shoots, so nobody waits for him.
                if (movingLookup.HasComponent(soldiers[i]) && movingLookup.IsComponentEnabled(soldiers[i]))
                    continue;

                Entity target = volley.Target;
                if (target == Entity.Null ||
                    !entityManager.Exists(target) ||
                    !entityManager.HasComponent<SoldierTag>(target) ||
                    !entityManager.HasComponent<FormationMember>(target))
                {
                    continue;
                }

                FormationMember targetMember = entityManager.GetComponentData<FormationMember>(target);
                if (targetMember.Formation != combat.Enemy)
                    continue;

                LocalTransform targetTransform = entityManager.GetComponentData<LocalTransform>(target);
                if (FormationCombatRules.PlanarDistance(center, targetTransform.Position) >
                    combat.FiringRange + 0.01f)
                {
                    continue;
                }

                if (!FormationCombatRules.HasLineOfSight(
                        soldiers[i],
                        target,
                        transforms[i].Position,
                        targetTransform.Position,
                        settings,
                        soldiers,
                        members,
                        transforms))
                {
                    continue;
                }

                if (combat.Accuracy < 1f)
                {
                    uint seed = combat.VolleyId * 747796405u + (uint)target.Index * 2891336453u + 1u;
                    var random = new Random(seed);
                    if (combat.Accuracy <= 0f || random.NextFloat() > combat.Accuracy)
                        continue;
                }

                hitSoldiers.Add(target);
            }
        }

        foreach (Entity target in hitSoldiers)
        {
            if (!entityManager.Exists(target) || !entityManager.HasComponent<FormationMember>(target))
                continue;

            FormationMember member = entityManager.GetComponentData<FormationMember>(target);
            casualties.Add(new CombatCasualty
            {
                Formation = member.Formation,
                Soldier = target,
                SlotIndex = member.SlotIndex,
                Row = member.Row,
                SlotPosition = member.SlotPosition,
                VolleyId = 0
            });
        }
    }
}

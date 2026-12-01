using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

/// <summary>
/// Steers marching soldiers along their precomputed paths. Separation keeps soldiers from
/// overlapping (idle soldiers are included as obstacles too), grid sliding keeps them out of
/// obstacles, and the ring entities follow their soldier. Only soldiers with the enabled
/// <see cref="SoldierMoving"/> flag are processed, so settled formations cost nothing. Every
/// soldier's position is snapshotted first so all movers steer against the same neighbour state.
/// </summary>
[UpdateInGroup(typeof(SimulationSystemGroup))]
[UpdateAfter(typeof(BattlePathAssignmentSystem))]
public partial struct SoldierMovementSystem : ISystem
{
    private const float NeighborCellSize = 2f;
    private const int MaxSeparationNeighbors = 8;

    private NativeParallelMultiHashMap<int, int> neighborHash;
    private NativeList<float3> soldierPositions;
    private NativeList<Entity> arrived;
    private PathfinderScratch recalcScratch;
    private EntityQuery navigationQuery;

    public void OnCreate(ref SystemState state)
    {
        state.RequireForUpdate<FormationBattleSettings>();
        neighborHash = new NativeParallelMultiHashMap<int, int>(4096, Allocator.Persistent);
        soldierPositions = new NativeList<float3>(1024, Allocator.Persistent);
        arrived = new NativeList<Entity>(256, Allocator.Persistent);
        recalcScratch = default;
        navigationQuery = state.GetEntityQuery(ComponentType.ReadOnly<NavigationGrid>());
    }

    public void OnDestroy(ref SystemState state)
    {
        if (neighborHash.IsCreated) neighborHash.Dispose();
        if (soldierPositions.IsCreated) soldierPositions.Dispose();
        if (arrived.IsCreated) arrived.Dispose();
        recalcScratch.Dispose();
    }

    public void OnUpdate(ref SystemState state)
    {
        float deltaTime = SystemAPI.Time.DeltaTime;
        if (deltaTime <= 0f)
            return;

        int movingCount = 0;
        foreach (var _ in SystemAPI.Query<RefRO<SoldierMovement>>().WithAll<SoldierMoving>())
            movingCount++;

        if (movingCount == 0)
            return;

        FormationBattleSettings settings = SystemAPI.GetSingleton<FormationBattleSettings>();
        EntityManager entityManager = state.EntityManager;

        // Snapshot every soldier so movers also avoid formations that are standing still.
        soldierPositions.Clear();
        foreach (var transform in SystemAPI.Query<RefRO<LocalTransform>>().WithAll<SoldierTag>())
            soldierPositions.Add(transform.ValueRO.Position);

        BuildNeighborHash(soldierPositions.Length);

        bool hasGrid = false;
        NavigationGrid navigation = default;
        if (!navigationQuery.IsEmptyIgnoreFilter)
        {
            navigation = navigationQuery.GetSingleton<NavigationGrid>();
            hasGrid = navigation.Blob.IsCreated;
        }

        arrived.Clear();

        foreach (var (transform, movement, ringLink, entity) in
                 SystemAPI.Query<RefRW<LocalTransform>, RefRW<SoldierMovement>, RefRO<SoldierRingLink>>()
                     .WithAll<SoldierMoving>()
                     .WithEntityAccess())
        {
            float3 position = transform.ValueRO.Position;

            ref SoldierMovement move = ref movement.ValueRW;
            if (move.Speed <= 0f)
                move.Speed = settings.MoveSpeed;

            DynamicBuffer<PathWaypoint> path = entityManager.GetBuffer<PathWaypoint>(entity);

            // Skip waypoints we already stand on.
            while (move.WaypointIndex < path.Length)
            {
                float3 delta = path[move.WaypointIndex].Position - position;
                delta.y = 0f;
                if (math.lengthsq(delta) > settings.WaypointTolerance * settings.WaypointTolerance)
                    break;

                move.WaypointIndex++;
            }

            bool onFinalWaypoint = move.WaypointIndex >= path.Length;
            float3 steerTarget = onFinalWaypoint ? move.Target : path[move.WaypointIndex].Position;
            float3 toSteer = steerTarget - position;
            toSteer.y = 0f;
            float steerDistance = math.length(toSteer);

            float3 toTarget = move.Target - position;
            toTarget.y = 0f;
            float targetDistance = math.length(toTarget);

            float3 newPosition = position;

            if (steerDistance > 1e-4f && targetDistance > 0f)
            {
                float3 desiredDirection = toSteer / steerDistance;
                float3 separation = ComputeSeparation(position, settings.SeparationRadius);
                float3 steering = desiredDirection + separation * settings.SeparationWeight;
                steering.y = 0f;

                float steeringLength = math.length(steering);
                if (steeringLength > 1e-4f)
                    steering /= steeringLength;

                float step = settings.MoveSpeed * deltaTime;
                if (onFinalWaypoint)
                    step = math.min(step, steerDistance);

                float3 candidate = position + steering * step;

                if (hasGrid)
                {
                    ref NavigationGridBlob grid = ref navigation.Blob.Value;
                    candidate = ResolveMove(ref grid, position, candidate);
                    float groundHeight = FormationPathfinder.SampleHeight(ref grid, candidate);
                    candidate.y = math.lerp(position.y, groundHeight, 0.5f);
                }
                else
                {
                    candidate.y = math.lerp(position.y, move.Target.y, 0.25f);
                }

                float movedSqr = math.lengthsq(new float3(
                    candidate.x - position.x, 0f, candidate.z - position.z));
                float expected = step * 0.25f;
                if (movedSqr < expected * expected && targetDistance > settings.ArriveDistance * 2f)
                    move.StuckTime += deltaTime;
                else
                    move.StuckTime = 0f;

                newPosition = candidate;
            }

            bool arrivedNow = onFinalWaypoint && targetDistance <= settings.ArriveDistance;

            if (arrivedNow)
            {
                newPosition = move.Target;
                move.WaypointIndex = 0;
                arrived.Add(entity);
            }
            else if (move.StuckTime >= settings.StuckTimeLimit &&
                     targetDistance > settings.ArriveDistance * 2f &&
                     hasGrid)
            {
                ref NavigationGridBlob grid = ref navigation.Blob.Value;
                if (FormationPathfinder.TryFindPathAlloc(
                        ref grid, newPosition, move.Target, ref recalcScratch, out int waypointCount)
                    && waypointCount > 0)
                {
                    path.Clear();
                    for (int i = 0; i < waypointCount; i++)
                        path.Add(new PathWaypoint { Position = recalcScratch.Result[i] });
                    move.WaypointIndex = 0;
                }

                move.StuckTime = 0f;
            }

            if (!arrivedNow)
            {
                float3 facing = newPosition - position;
                facing.y = 0f;
                if (math.lengthsq(facing) > 1e-6f)
                {
                    quaternion targetRotation = quaternion.LookRotationSafe(facing, math.up());
                    float turn = math.saturate(settings.TurnSpeed * deltaTime);
                    transform.ValueRW.Rotation = math.slerp(
                        transform.ValueRO.Rotation, targetRotation, turn);
                }
            }

            transform.ValueRW.Position = newPosition;
            move.NextWaypoint = arrivedNow ? move.Target : steerTarget;

            Entity ring = ringLink.ValueRO.Ring;
            if (ring != Entity.Null && entityManager.Exists(ring))
            {
                LocalTransform ringTransform = entityManager.GetComponentData<LocalTransform>(ring);
                ringTransform.Position = newPosition;
                entityManager.SetComponentData(ring, ringTransform);
            }
        }

        // Enabling / disabling the movement flag changes query matching, so settle after iterating.
        for (int i = 0; i < arrived.Length; i++)
        {
            Entity entity = arrived[i];
            if (!entityManager.Exists(entity))
                continue;

            entityManager.SetComponentEnabled<SoldierMoving>(entity, false);
            entityManager.GetBuffer<PathWaypoint>(entity).Clear();
        }
    }

    private void BuildNeighborHash(int count)
    {
        if (neighborHash.Capacity < count)
        {
            neighborHash.Dispose();
            neighborHash = new NativeParallelMultiHashMap<int, int>(
                math.max(count * 2, 1024), Allocator.Persistent);
        }

        neighborHash.Clear();

        for (int i = 0; i < count; i++)
            neighborHash.Add(CellHash(soldierPositions[i]), i);
    }

    private float3 ComputeSeparation(float3 position, float radius)
    {
        float3 sum = float3.zero;
        int neighbors = 0;

        int cellX = (int)math.floor(position.x / NeighborCellSize);
        int cellZ = (int)math.floor(position.z / NeighborCellSize);
        float radiusSqr = radius * radius;

        for (int dz = -1; dz <= 1; dz++)
        {
            for (int dx = -1; dx <= 1; dx++)
            {
                int key = HashCell(cellX + dx, cellZ + dz);
                foreach (int other in neighborHash.GetValuesForKey(key))
                {
                    float3 offset = position - soldierPositions[other];
                    offset.y = 0f;
                    float distanceSqr = math.lengthsq(offset);

                    // Zero distance is the soldier itself (or an exact overlap) and needs no push.
                    if (distanceSqr < 1e-6f || distanceSqr >= radiusSqr)
                        continue;

                    float distance = math.sqrt(distanceSqr);
                    sum += (offset / distance) * (1f - distance / radius);

                    if (++neighbors >= MaxSeparationNeighbors)
                        return sum / neighbors;
                }
            }
        }

        return neighbors > 0 ? sum / neighbors : float3.zero;
    }

    private static int CellHash(float3 position)
    {
        int x = (int)math.floor(position.x / NeighborCellSize);
        int z = (int)math.floor(position.z / NeighborCellSize);
        return HashCell(x, z);
    }

    private static int HashCell(int x, int z)
    {
        return (x * 73856093) ^ (z * 19349663);
    }

    private static float3 ResolveMove(ref NavigationGridBlob grid, float3 from, float3 to)
    {
        // Outside the baked area there is no obstacle data, so allow the step instead of freezing.
        if (IsFree(ref grid, to))
            return to;

        float3 alongX = new float3(to.x, from.y, from.z);
        if (IsFree(ref grid, alongX))
            return alongX;

        float3 alongZ = new float3(from.x, from.y, to.z);
        if (IsFree(ref grid, alongZ))
            return alongZ;

        return from;
    }

    private static bool IsFree(ref NavigationGridBlob grid, float3 position)
    {
        return !FormationPathfinder.WorldToCell(ref grid, position, out int x, out int z) ||
               FormationPathfinder.IsWalkable(ref grid, x, z);
    }
}

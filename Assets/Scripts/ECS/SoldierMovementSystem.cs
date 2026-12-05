using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Transforms;

/// <summary>
/// Steers marching soldiers along their precomputed paths. Separation keeps soldiers from
/// overlapping (idle soldiers are included as obstacles too) and grid sliding keeps them out of
/// obstacles. The per-frame work is fully Burst compiled: gathering positions, building the
/// neighbour hash and steering run as jobs, and ring transforms are written through a lookup instead
/// of EntityManager calls. Only soldiers with the enabled <see cref="SoldierMoving"/> flag steer.
/// </summary>
[UpdateInGroup(typeof(SimulationSystemGroup))]
[UpdateAfter(typeof(BattlePathAssignmentSystem))]
public partial struct SoldierMovementSystem : ISystem
{
    /// <summary>A formation ring that must follow the soldier standing in it.</summary>
    internal struct RingUpdate
    {
        public Entity Entity;
        public float3 Position;
    }

    private const float NeighborCellSize = 2f;
    private const int MaxSeparationNeighbors = 8;

    private NativeArray<float3> soldierPositions;
    private NativeArray<int> gatherCounters;
    private NativeParallelMultiHashMap<int, int> neighborHash;
    private NativeList<Entity> arrived;
    private NativeList<Entity> stuck;
    private NativeList<Entity> timedOut;
    private NativeList<RingUpdate> ringUpdates;

    private PathfinderScratch recalcScratch;
    private EntityQuery allSoldiersQuery;
    private EntityQuery navigationQuery;

    public void OnCreate(ref SystemState state)
    {
        state.RequireForUpdate<FormationBattleSettings>();

        allSoldiersQuery = state.GetEntityQuery(
            ComponentType.ReadOnly<LocalTransform>(),
            ComponentType.ReadOnly<SoldierTag>());
        navigationQuery = state.GetEntityQuery(ComponentType.ReadOnly<NavigationGrid>());

        soldierPositions = new NativeArray<float3>(64, Allocator.Persistent);
        gatherCounters = new NativeArray<int>(2, Allocator.Persistent);
        neighborHash = new NativeParallelMultiHashMap<int, int>(1024, Allocator.Persistent);
        arrived = new NativeList<Entity>(64, Allocator.Persistent);
        stuck = new NativeList<Entity>(64, Allocator.Persistent);
        timedOut = new NativeList<Entity>(64, Allocator.Persistent);
        ringUpdates = new NativeList<RingUpdate>(64, Allocator.Persistent);
        recalcScratch = default;
    }

    public void OnDestroy(ref SystemState state)
    {
        if (soldierPositions.IsCreated) soldierPositions.Dispose();
        if (gatherCounters.IsCreated) gatherCounters.Dispose();
        if (neighborHash.IsCreated) neighborHash.Dispose();
        if (arrived.IsCreated) arrived.Dispose();
        if (stuck.IsCreated) stuck.Dispose();
        if (timedOut.IsCreated) timedOut.Dispose();
        if (ringUpdates.IsCreated) ringUpdates.Dispose();
        recalcScratch.Dispose();
    }

    public void OnUpdate(ref SystemState state)
    {
        float deltaTime = SystemAPI.Time.DeltaTime;
        if (deltaTime <= 0f)
            return;

        int soldierCount = allSoldiersQuery.CalculateEntityCount();
        if (soldierCount == 0)
            return;

        EnsureCapacity(soldierCount);

        FormationBattleSettings settings = SystemAPI.GetSingleton<FormationBattleSettings>();

        bool hasGrid = false;
        NavigationGrid navigation = default;
        if (!navigationQuery.IsEmptyIgnoreFilter)
        {
            navigation = navigationQuery.GetSingleton<NavigationGrid>();
            hasGrid = navigation.Blob.IsCreated;
        }

        gatherCounters[0] = 0;
        gatherCounters[1] = 0;
        arrived.Clear();
        stuck.Clear();
        timedOut.Clear();
        ringUpdates.Clear();
        neighborHash.Clear();

        JobHandle gatherHandle = new GatherPositionsJob
        {
            Positions = soldierPositions,
            Counter = gatherCounters
        }.Schedule(state.Dependency);

        JobHandle hashHandle = new BuildNeighborHashJob
        {
            Positions = soldierPositions,
            Count = soldierCount,
            Hash = neighborHash.AsParallelWriter()
        }.Schedule(soldierCount, 64, gatherHandle);

        JobHandle steerHandle = new SteerSoldiersJob
        {
            Positions = soldierPositions,
            NeighborHash = neighborHash,
            MovingLookup = SystemAPI.GetComponentLookup<SoldierMoving>(true),
            Paths = SystemAPI.GetBufferLookup<PathWaypoint>(false),
            Settings = settings,
            HasGrid = hasGrid,
            Grid = navigation.Blob,
            DeltaTime = deltaTime,
            Arrived = arrived.AsParallelWriter(),
            Stuck = stuck.AsParallelWriter(),
            TimedOut = timedOut.AsParallelWriter(),
            Rings = ringUpdates.AsParallelWriter()
        }.ScheduleParallel(hashHandle);

        steerHandle.Complete();
        state.Dependency = steerHandle;

        ApplyRingTransforms(ref state);
        ApplyArrivals(ref state);
        ReportTimedOut();
        ApplyStuckRecalculations(ref state, navigation, hasGrid);
    }

    private void EnsureCapacity(int soldierCount)
    {
        if (!soldierPositions.IsCreated || soldierPositions.Length < soldierCount)
        {
            if (soldierPositions.IsCreated)
                soldierPositions.Dispose();

            soldierPositions = new NativeArray<float3>(math.max(soldierCount, 64), Allocator.Persistent);
        }

        if (neighborHash.Capacity < soldierCount)
        {
            neighborHash.Dispose();
            neighborHash = new NativeParallelMultiHashMap<int, int>(
                math.max(soldierCount * 2, 1024), Allocator.Persistent);
        }

        if (arrived.Capacity < soldierCount) arrived.Capacity = soldierCount;
        if (stuck.Capacity < soldierCount) stuck.Capacity = soldierCount;
        if (timedOut.Capacity < soldierCount) timedOut.Capacity = soldierCount;
        if (ringUpdates.Capacity < soldierCount) ringUpdates.Capacity = soldierCount;
    }

    private void ApplyRingTransforms(ref SystemState state)
    {
        if (ringUpdates.Length == 0)
            return;

        ComponentLookup<LocalTransform> transforms = state.GetComponentLookup<LocalTransform>();
        EntityManager entityManager = state.EntityManager;

        for (int i = 0; i < ringUpdates.Length; i++)
        {
            RingUpdate update = ringUpdates[i];
            Entity ring = update.Entity;
            if (!entityManager.Exists(ring) || !transforms.HasComponent(ring))
                continue;

            LocalTransform ringTransform = transforms[ring];
            ringTransform.Position = update.Position;
            transforms[ring] = ringTransform;
        }
    }

    private void ApplyArrivals(ref SystemState state)
    {
        EntityManager entityManager = state.EntityManager;

        for (int i = 0; i < arrived.Length; i++)
        {
            Entity entity = arrived[i];
            if (!entityManager.Exists(entity))
                continue;

            entityManager.SetComponentEnabled<SoldierMoving>(entity, false);
            entityManager.GetBuffer<PathWaypoint>(entity).Clear();

            if (entityManager.HasComponent<SoldierMovement>(entity))
            {
                SoldierMovement movement = entityManager.GetComponentData<SoldierMovement>(entity);
                movement.MoveTime = 0f;
                movement.StuckTime = 0f;
                entityManager.SetComponentData(entity, movement);
            }
        }
    }

    /// <summary>
    /// A soldier that could not reach its slot within the time limit is force-arrived. Without this
    /// one stuck man would keep SoldierMoving enabled and freeze the whole formation's volleys.
    /// </summary>
    private void ReportTimedOut()
    {
        for (int i = 0; i < timedOut.Length; i++)
            UnityEngine.Debug.LogWarning(
                $"[Soldiers] soldier {timedOut[i]} could not reach its slot in time and was stopped; " +
                "the formation can fire again.");
    }

    private void ApplyStuckRecalculations(ref SystemState state, NavigationGrid navigation, bool hasGrid)
    {
        if (stuck.Length == 0 || !hasGrid)
            return;

        EntityManager entityManager = state.EntityManager;
        ref NavigationGridBlob grid = ref navigation.Blob.Value;

        for (int i = 0; i < stuck.Length; i++)
        {
            Entity entity = stuck[i];
            if (!entityManager.Exists(entity))
                continue;

            LocalTransform transform = entityManager.GetComponentData<LocalTransform>(entity);
            SoldierMovement movement = entityManager.GetComponentData<SoldierMovement>(entity);

            if (!FormationPathfinder.TryFindPathAlloc(
                    ref grid, transform.Position, movement.Target, ref recalcScratch, out int waypointCount) ||
                waypointCount <= 0)
                continue;

            DynamicBuffer<PathWaypoint> path = entityManager.GetBuffer<PathWaypoint>(entity);
            path.Clear();
            for (int waypoint = 0; waypoint < waypointCount; waypoint++)
                path.Add(new PathWaypoint { Position = recalcScratch.Result[waypoint] });

            movement.WaypointIndex = 0;
            entityManager.SetComponentData(entity, movement);
        }
    }

    [BurstCompile]
    [WithAll(typeof(SoldierTag))]
    private partial struct GatherPositionsJob : IJobEntity
    {
        public NativeArray<float3> Positions;
        public NativeArray<int> Counter;

        private void Execute(in LocalTransform transform)
        {
            int index = Counter[0];
            if (index >= Positions.Length)
                return;

            Positions[index] = transform.Position;
            Counter[0] = index + 1;
        }
    }

    [BurstCompile]
    private struct BuildNeighborHashJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<float3> Positions;
        public int Count;
        public NativeParallelMultiHashMap<int, int>.ParallelWriter Hash;

        public void Execute(int index)
        {
            if (index >= Count)
                return;

            Hash.Add(CellHash(Positions[index]), index);
        }
    }

    [BurstCompile]
    private partial struct SteerSoldiersJob : IJobEntity
    {
        [ReadOnly] public NativeArray<float3> Positions;
        [ReadOnly] public NativeParallelMultiHashMap<int, int> NeighborHash;
        [ReadOnly] public ComponentLookup<SoldierMoving> MovingLookup;
        [ReadOnly] public BufferLookup<PathWaypoint> Paths;
        public FormationBattleSettings Settings;
        public bool HasGrid;
        public BlobAssetReference<NavigationGridBlob> Grid;
        public float DeltaTime;

        public NativeList<Entity>.ParallelWriter Arrived;
        public NativeList<Entity>.ParallelWriter Stuck;
        public NativeList<Entity>.ParallelWriter TimedOut;
        public NativeList<RingUpdate>.ParallelWriter Rings;

        private void Execute(Entity entity, ref LocalTransform transform, ref SoldierMovement movement, in SoldierRingLink ringLink)
        {
            if (!MovingLookup.HasComponent(entity) || !MovingLookup.IsComponentEnabled(entity))
                return;

            float3 position = transform.Position;

            if (movement.Speed <= 0f)
                movement.Speed = Settings.MoveSpeed;

            movement.MoveTime += DeltaTime;

            // Compacting moves use a looser tolerance so men converging into adjacent slots settle;
            // the global tolerance stays tight for precise placements.
            float arriveDistance = movement.ArriveTolerance > 0.01f
                ? movement.ArriveTolerance
                : Settings.ArriveDistance;
            float moveTimeLimit = Settings.MoveTimeLimit > 0.5f ? Settings.MoveTimeLimit : 10f;
            bool stalled = movement.MoveTime >= moveTimeLimit;

            DynamicBuffer<PathWaypoint> path = Paths[entity];

            // Skip waypoints we already stand on.
            while (movement.WaypointIndex < path.Length)
            {
                float3 delta = path[movement.WaypointIndex].Position - position;
                delta.y = 0f;
                if (math.lengthsq(delta) > Settings.WaypointTolerance * Settings.WaypointTolerance)
                    break;

                movement.WaypointIndex++;
            }

            bool onFinalWaypoint = movement.WaypointIndex >= path.Length;
            float3 steerTarget = onFinalWaypoint ? movement.Target : path[movement.WaypointIndex].Position;
            float3 toSteer = steerTarget - position;
            toSteer.y = 0f;
            float steerDistance = math.length(toSteer);

            float3 toTarget = movement.Target - position;
            toTarget.y = 0f;
            float targetDistance = math.length(toTarget);

            float3 newPosition = position;

            if (steerDistance > 1e-4f && targetDistance > 0f)
            {
                float3 desiredDirection = toSteer / steerDistance;
                float3 separation = ComputeSeparation(position, Settings.SeparationRadius);
                float3 steering = desiredDirection + separation * Settings.SeparationWeight;
                steering.y = 0f;

                float steeringLength = math.length(steering);
                if (steeringLength > 1e-4f)
                    steering /= steeringLength;

                float step = Settings.MoveSpeed * DeltaTime;
                if (onFinalWaypoint)
                    step = math.min(step, steerDistance);

                float3 candidate = position + steering * step;

                if (HasGrid)
                {
                    ref NavigationGridBlob grid = ref Grid.Value;
                    candidate = ResolveMove(ref grid, position, candidate);
                    float groundHeight = FormationPathfinder.SampleHeight(ref grid, candidate);
                    candidate.y = math.lerp(position.y, groundHeight, 0.5f);
                }
                else
                {
                    candidate.y = math.lerp(position.y, movement.Target.y, 0.25f);
                }

                float movedSqr = math.lengthsq(new float3(
                    candidate.x - position.x, 0f, candidate.z - position.z));
                float expected = step * 0.25f;
                if (movedSqr < expected * expected && targetDistance > arriveDistance * 2f)
                    movement.StuckTime += DeltaTime;
                else
                    movement.StuckTime = 0f;

                newPosition = candidate;
            }

            bool arrivedNow = (onFinalWaypoint && targetDistance <= arriveDistance) || stalled;

            if (arrivedNow)
            {
                // Only snap on an exact arrival; stopping inside the looser tolerance keeps the
                // close-up smooth instead of popping each man onto the slot.
                if (!stalled && targetDistance <= Settings.ArriveDistance)
                    newPosition = movement.Target;

                movement.WaypointIndex = 0;
                movement.MoveTime = 0f;
                Arrived.AddNoResize(entity);

                if (stalled)
                    TimedOut.AddNoResize(entity);
            }
            else if (movement.StuckTime >= Settings.StuckTimeLimit &&
                     targetDistance > arriveDistance * 2f &&
                     HasGrid)
            {
                Stuck.AddNoResize(entity);
                movement.StuckTime = 0f;
            }

            // Square up to the formation facing on the final leg so the unit ends the march aligned
            // instead of keeping the rotation it travelled with.
            if (arrivedNow)
            {
                transform.Rotation = ResolveFormationFacing(movement.Facing, transform.Rotation);
            }
            else
            {
                quaternion targetRotation;

                if (onFinalWaypoint && targetDistance <= Settings.FacingBlendDistance)
                {
                    targetRotation = ResolveFormationFacing(movement.Facing, transform.Rotation);
                }
                else
                {
                    float3 travel = newPosition - position;
                    travel.y = 0f;
                    targetRotation = math.lengthsq(travel) > 1e-6f
                        ? quaternion.LookRotationSafe(travel, math.up())
                        : transform.Rotation;
                }

                float turn = math.saturate(Settings.TurnSpeed * DeltaTime);
                transform.Rotation = math.slerp(transform.Rotation, targetRotation, turn);
            }

            transform.Position = newPosition;
            movement.NextWaypoint = arrivedNow ? movement.Target : steerTarget;

            Entity ring = ringLink.Ring;
            if (ring != Entity.Null)
            {
                Rings.AddNoResize(new RingUpdate { Entity = ring, Position = newPosition });
            }
        }

        private static quaternion ResolveFormationFacing(quaternion facing, quaternion fallback)
        {
            return math.lengthsq(facing.value) > 1e-8f ? facing : fallback;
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
                    foreach (int other in NeighborHash.GetValuesForKey(key))
                    {
                        float3 offset = position - Positions[other];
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
}

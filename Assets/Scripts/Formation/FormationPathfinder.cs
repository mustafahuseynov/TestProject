using System;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

/// <summary>
/// Reusable storage for grid searches. The heap is a fixed-size array with a decrease-key position
/// table, so a search never reallocates — this is what lets the same code run inside a Burst job.
/// </summary>
public struct PathfinderScratch : IDisposable
{
    private const byte Unvisited = 0;
    private const byte Open = 1;
    private const byte Closed = 2;

    public NativeArray<int> CameFrom;
    public NativeArray<float> GScore;
    public NativeArray<float> FScore;
    public NativeArray<byte> State;
    public NativeArray<int> Heap;
    public NativeArray<int> HeapPosition;
    public int HeapCount;
    public NativeList<int> Touched;
    public NativeList<int> NodePath;
    public NativeList<float3> Result;

    public bool IsCreated => State.IsCreated;

    public bool IsReadyFor(int cellCount)
    {
        return State.IsCreated && State.Length >= cellCount &&
               CameFrom.IsCreated && CameFrom.Length >= cellCount &&
               GScore.IsCreated && GScore.Length >= cellCount &&
               FScore.IsCreated && FScore.Length >= cellCount &&
               Heap.IsCreated && Heap.Length >= cellCount &&
               HeapPosition.IsCreated && HeapPosition.Length >= cellCount &&
               Touched.IsCreated && NodePath.IsCreated && Result.IsCreated;
    }

    public void EnsureCapacity(int cellCount)
    {
        if (IsReadyFor(cellCount))
            return;

        Dispose();
        if (cellCount <= 0)
            return;

        CameFrom = new NativeArray<int>(cellCount, Allocator.Persistent, NativeArrayOptions.ClearMemory);
        GScore = new NativeArray<float>(cellCount, Allocator.Persistent, NativeArrayOptions.ClearMemory);
        FScore = new NativeArray<float>(cellCount, Allocator.Persistent, NativeArrayOptions.ClearMemory);
        State = new NativeArray<byte>(cellCount, Allocator.Persistent, NativeArrayOptions.ClearMemory);
        Heap = new NativeArray<int>(cellCount, Allocator.Persistent, NativeArrayOptions.ClearMemory);
        HeapPosition = new NativeArray<int>(cellCount, Allocator.Persistent, NativeArrayOptions.ClearMemory);

        for (int i = 0; i < cellCount; i++)
            HeapPosition[i] = -1;

        // Full capacity so search-time list additions never grow inside a job.
        Touched = new NativeList<int>(cellCount, Allocator.Persistent);
        NodePath = new NativeList<int>(cellCount, Allocator.Persistent);
        Result = new NativeList<float3>(cellCount, Allocator.Persistent);
        HeapCount = 0;
    }

    public void ResetSearch()
    {
        for (int i = 0; i < Touched.Length; i++)
        {
            int index = Touched[i];
            State[index] = Unvisited;
            CameFrom[index] = -1;
            GScore[index] = 0f;
            FScore[index] = 0f;
            HeapPosition[index] = -1;
        }

        Touched.Clear();
        NodePath.Clear();
        Result.Clear();
        HeapCount = 0;
    }

    public void Dispose()
    {
        if (State.IsCreated) State.Dispose();
        if (CameFrom.IsCreated) CameFrom.Dispose();
        if (GScore.IsCreated) GScore.Dispose();
        if (FScore.IsCreated) FScore.Dispose();
        if (Heap.IsCreated) Heap.Dispose();
        if (HeapPosition.IsCreated) HeapPosition.Dispose();
        if (Touched.IsCreated) Touched.Dispose();
        if (NodePath.IsCreated) NodePath.Dispose();
        if (Result.IsCreated) Result.Dispose();

        State = default;
        CameFrom = default;
        GScore = default;
        FScore = default;
        Heap = default;
        HeapPosition = default;
        HeapCount = 0;
        Touched = default;
        NodePath = default;
        Result = default;
    }

    internal void MarkDiscovered(int index, int parent, float g, float f)
    {
        CameFrom[index] = parent;
        GScore[index] = g;
        FScore[index] = f;
        State[index] = Open;
        Touched.Add(index);
        HeapPosition[index] = -1;
        HeapInsertOrDecrease(index);
    }

    internal void Improve(int index, int parent, float g, float f)
    {
        CameFrom[index] = parent;
        GScore[index] = g;
        FScore[index] = f;
        HeapInsertOrDecrease(index);
    }

    internal void SetClosed(int index) => State[index] = Closed;

    internal bool IsOpen(int index) => State[index] == Open;

    internal bool IsClosed(int index) => State[index] == Closed;

    internal bool IsTracked(int index) => State[index] != Unvisited;

    private void HeapInsertOrDecrease(int node)
    {
        int position = HeapPosition[node];
        if (position < 0)
        {
            position = HeapCount;
            HeapCount++;
            Heap[position] = node;
            HeapPosition[node] = position;
        }

        // Costs only ever decrease here, so the node can only move up.
        while (position > 0)
        {
            int parent = (position - 1) >> 1;
            int parentNode = Heap[parent];
            if (FScore[parentNode] <= FScore[node])
                break;

            Heap[position] = parentNode;
            HeapPosition[parentNode] = position;
            position = parent;
        }

        Heap[position] = node;
        HeapPosition[node] = position;
    }

    internal int HeapPop()
    {
        int root = Heap[0];
        HeapPosition[root] = -1;
        HeapCount--;

        if (HeapCount > 0)
        {
            int last = Heap[HeapCount];
            int position = 0;

            while (true)
            {
                int left = (position << 1) + 1;
                if (left >= HeapCount)
                    break;

                int right = left + 1;
                int smallest = left;
                if (right < HeapCount && FScore[Heap[right]] < FScore[Heap[left]])
                    smallest = right;

                if (FScore[Heap[smallest]] >= FScore[last])
                    break;

                Heap[position] = Heap[smallest];
                HeapPosition[Heap[position]] = position;
                position = smallest;
            }

            Heap[position] = last;
            HeapPosition[last] = position;
        }

        return root;
    }
}

/// <summary>
/// Pure grid A* over the baked navigation blob. 8-connected with octile costs, no corner cutting,
/// an expansion cap, nearest-walkable recovery and line-of-sight smoothing. It writes into
/// caller-owned scratch, so repeated per-soldier searches allocate nothing.
/// </summary>
public static class FormationPathfinder
{
    private const float DiagonalCost = 1.41421356f;
    private const int MaxExpansions = 20000;
    private const int NearestWalkableRadius = 8;

    /// <summary>
    /// Resolves a slot that landed on a blocked cell to the nearest walkable cell center. Returns
    /// false when the grid is unusable; callers should then fall back to the raw goal.
    /// </summary>
    public static bool TryResolveGoal(ref NavigationGridBlob grid, float3 goal, out float3 resolved)
    {
        resolved = goal;

        if (!WorldToCell(ref grid, goal, out int x, out int z))
            return false;

        if (IsWalkable(ref grid, x, z))
            return true;

        if (!FindNearestWalkable(ref grid, x, z, out int nearestX, out int nearestZ))
            return false;

        resolved = CellCenter(ref grid, nearestX, nearestZ);
        resolved.y = goal.y;
        return true;
    }

    /// <summary>
    /// Main-thread convenience wrapper: ensures the scratch can hold a full grid, then searches.
    /// Use <see cref="TryFindPath"/> directly from jobs where the scratch is preallocated.
    /// </summary>
    public static bool TryFindPathAlloc(
        ref NavigationGridBlob grid,
        float3 start,
        float3 goal,
        ref PathfinderScratch scratch,
        out int waypointCount)
    {
        int cellCount = grid.Width * grid.Height;
        if (cellCount <= 0)
        {
            waypointCount = 0;
            return false;
        }

        scratch.EnsureCapacity(cellCount);
        return TryFindPath(ref grid, start, goal, ref scratch, out waypointCount);
    }

    public static bool TryFindPath(
        ref NavigationGridBlob grid,
        float3 start,
        float3 goal,
        ref PathfinderScratch scratch,
        out int waypointCount)
    {
        waypointCount = 0;

        int cellCount = grid.Width * grid.Height;
        if (cellCount <= 0 || !scratch.IsReadyFor(cellCount))
            return false;

        scratch.ResetSearch();

        if (!WorldToCell(ref grid, start, out int startX, out int startZ))
            return false;

        if (!WorldToCell(ref grid, goal, out int goalX, out int goalZ))
            return false;

        if (!IsWalkable(ref grid, goalX, goalZ))
        {
            if (!FindNearestWalkable(ref grid, goalX, goalZ, out goalX, out goalZ))
                return false;

            // The slot itself sits inside an obstacle; steer to the closest walkable cell instead.
            float3 nearest = CellCenter(ref grid, goalX, goalZ);
            goal = new float3(nearest.x, goal.y, nearest.z);
        }

        int startIndex = IndexOf(ref grid, startX, startZ);
        int goalIndex = IndexOf(ref grid, goalX, goalZ);

        if (startIndex == goalIndex || HasLineOfSight(ref grid, startX, startZ, goalX, goalZ))
        {
            scratch.Result.Add(goal);
            waypointCount = scratch.Result.Length;
            return true;
        }

        scratch.MarkDiscovered(startIndex, -1, 0f, Heuristic(startX, startZ, goalX, goalZ));

        int expansions = 0;
        bool found = false;

        while (scratch.HeapCount > 0)
        {
            int current = scratch.HeapPop();
            if (scratch.IsClosed(current))
                continue;

            scratch.SetClosed(current);
            if (current == goalIndex)
            {
                found = true;
                break;
            }

            if (++expansions > MaxExpansions)
                break;

            int currentX = current % grid.Width;
            int currentZ = current / grid.Width;
            float currentG = scratch.GScore[current];

            for (int dz = -1; dz <= 1; dz++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dz == 0)
                        continue;

                    int nextX = currentX + dx;
                    int nextZ = currentZ + dz;
                    if (!IsInside(ref grid, nextX, nextZ) || !IsWalkable(ref grid, nextX, nextZ))
                        continue;

                    if (dx != 0 && dz != 0 &&
                        (!IsWalkable(ref grid, currentX + dx, currentZ) ||
                         !IsWalkable(ref grid, currentX, currentZ + dz)))
                        continue;

                    int nextIndex = IndexOf(ref grid, nextX, nextZ);
                    if (scratch.IsClosed(nextIndex))
                        continue;

                    float tentativeG = currentG + ((dx != 0 && dz != 0) ? DiagonalCost : 1f);
                    if (scratch.IsTracked(nextIndex) && tentativeG >= scratch.GScore[nextIndex])
                        continue;

                    float f = tentativeG + Heuristic(nextX, nextZ, goalX, goalZ);
                    if (scratch.IsTracked(nextIndex))
                        scratch.Improve(nextIndex, current, tentativeG, f);
                    else
                        scratch.MarkDiscovered(nextIndex, current, tentativeG, f);
                }
            }
        }

        if (!found)
            return false;

        BuildSmoothedPath(ref grid, startX, startZ, goalX, goalZ, goal, ref scratch);
        waypointCount = scratch.Result.Length;
        return waypointCount > 0;
    }

    public static bool IsWorldWalkable(ref NavigationGridBlob grid, float3 world)
    {
        return WorldToCell(ref grid, world, out int x, out int z) && IsWalkable(ref grid, x, z);
    }

    public static float SampleHeight(ref NavigationGridBlob grid, float3 world)
    {
        if (!WorldToCell(ref grid, world, out int x, out int z))
            return world.y;

        return grid.Heights[IndexOf(ref grid, x, z)];
    }

    public static bool IsInside(ref NavigationGridBlob grid, int x, int z)
    {
        return (uint)x < (uint)grid.Width && (uint)z < (uint)grid.Height;
    }

    public static bool IsWalkable(ref NavigationGridBlob grid, int x, int z)
    {
        return IsInside(ref grid, x, z) && grid.Walkable[z * grid.Width + x] != 0;
    }

    public static bool WorldToCell(ref NavigationGridBlob grid, float3 world, out int x, out int z)
    {
        float cellSize = grid.CellSize > 1e-4f ? grid.CellSize : 1f;
        x = (int)math.floor((world.x - grid.Origin.x) / cellSize);
        z = (int)math.floor((world.z - grid.Origin.z) / cellSize);
        return IsInside(ref grid, x, z);
    }

    private static int IndexOf(ref NavigationGridBlob grid, int x, int z) => z * grid.Width + x;

    private static float3 CellCenter(ref NavigationGridBlob grid, int x, int z)
    {
        float cellSize = grid.CellSize > 1e-4f ? grid.CellSize : 1f;
        return new float3(
            grid.Origin.x + (x + 0.5f) * cellSize,
            grid.Heights[IndexOf(ref grid, x, z)],
            grid.Origin.z + (z + 0.5f) * cellSize);
    }

    private static float Heuristic(int x, int z, int goalX, int goalZ)
    {
        int dx = math.abs(x - goalX);
        int dz = math.abs(z - goalZ);
        int min = math.min(dx, dz);
        int max = math.max(dx, dz);
        return (max - min) + DiagonalCost * min;
    }

    private static bool FindNearestWalkable(
        ref NavigationGridBlob grid,
        int x,
        int z,
        out int resultX,
        out int resultZ)
    {
        for (int radius = 1; radius <= NearestWalkableRadius; radius++)
        {
            for (int dz = -radius; dz <= radius; dz++)
            {
                for (int dx = -radius; dx <= radius; dx++)
                {
                    if (math.max(math.abs(dx), math.abs(dz)) != radius)
                        continue;

                    int candidateX = x + dx;
                    int candidateZ = z + dz;
                    if (!IsWalkable(ref grid, candidateX, candidateZ))
                        continue;

                    resultX = candidateX;
                    resultZ = candidateZ;
                    return true;
                }
            }
        }

        resultX = x;
        resultZ = z;
        return false;
    }

    private static bool HasLineOfSight(ref NavigationGridBlob grid, int startX, int startZ, int endX, int endZ)
    {
        int dx = endX - startX;
        int dz = endZ - startZ;
        int steps = math.max(math.abs(dx), math.abs(dz));
        if (steps == 0)
            return true;

        int previousX = startX;
        int previousZ = startZ;

        for (int i = 1; i <= steps; i++)
        {
            float t = i / (float)steps;
            int x = (int)math.round(startX + dx * t);
            int z = (int)math.round(startZ + dz * t);

            if (!IsWalkable(ref grid, x, z))
                return false;

            // A diagonal cell transition would squeeze through a blocked corner.
            if (x != previousX && z != previousZ &&
                (!IsWalkable(ref grid, x, previousZ) || !IsWalkable(ref grid, previousX, z)))
                return false;

            previousX = x;
            previousZ = z;
        }

        return true;
    }

    private static void BuildSmoothedPath(
        ref NavigationGridBlob grid,
        int startX,
        int startZ,
        int goalX,
        int goalZ,
        float3 goal,
        ref PathfinderScratch scratch)
    {
        scratch.NodePath.Clear();

        int node = IndexOf(ref grid, goalX, goalZ);
        int startIndex = IndexOf(ref grid, startX, startZ);

        while (node != -1)
        {
            scratch.NodePath.Add(node);
            if (node == startIndex)
                break;

            node = scratch.CameFrom[node];
        }

        scratch.Result.Clear();

        int count = scratch.NodePath.Length - 1; // exclude the start cell
        if (count <= 0)
        {
            scratch.Result.Add(goal);
            return;
        }

        int anchorX = startX;
        int anchorZ = startZ;
        int cursor = 0;

        while (cursor < count)
        {
            int best = cursor;
            for (int candidate = count - 1; candidate > cursor; candidate--)
            {
                int candidateNode = scratch.NodePath[scratch.NodePath.Length - 2 - candidate];
                int candidateX = candidateNode % grid.Width;
                int candidateZ = candidateNode / grid.Width;

                if (HasLineOfSight(ref grid, anchorX, anchorZ, candidateX, candidateZ))
                {
                    best = candidate;
                    break;
                }
            }

            int bestNode = scratch.NodePath[scratch.NodePath.Length - 2 - best];
            int bestX = bestNode % grid.Width;
            int bestZ = bestNode / grid.Width;
            bool isGoal = best == count - 1;

            float3 waypoint = isGoal ? goal : CellCenter(ref grid, bestX, bestZ);
            if (isGoal)
            {
                waypoint.x = goal.x;
                waypoint.z = goal.z;
            }

            scratch.Result.Add(waypoint);
            anchorX = bestX;
            anchorZ = bestZ;
            cursor = best + 1;
        }
    }
}

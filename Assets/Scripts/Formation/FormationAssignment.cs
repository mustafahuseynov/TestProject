using System;
using Unity.Collections;
using Unity.Mathematics;

/// <summary>
/// Reusable native storage for the assignment solver. Keeping the buffers persistent means a
/// confirmed formation move never allocates after the first one of that size.
/// </summary>
public struct FormationAssignmentScratch : IDisposable
{
    // Cost matrix is row-major: Cost[soldier * count + slot].
    public NativeArray<float> Cost;
    public NativeArray<float> U;
    public NativeArray<float> V;
    public NativeArray<float> MinV;
    public NativeArray<byte> Used;
    public NativeArray<int> P;
    public NativeArray<int> Way;

    /// <summary>Result: Assignment[soldier] = assigned slot index.</summary>
    public NativeArray<int> Assignment;

    public bool IsCreated => Cost.IsCreated;

    public bool IsReadyFor(int count)
    {
        return Assignment.IsCreated && Assignment.Length >= count &&
               Cost.IsCreated && Cost.Length >= count * count &&
               U.IsCreated && U.Length >= count + 1 &&
               V.IsCreated && V.Length >= count + 1 &&
               MinV.IsCreated && MinV.Length >= count + 1 &&
               Used.IsCreated && Used.Length >= count + 1 &&
               P.IsCreated && P.Length >= count + 1 &&
               Way.IsCreated && Way.Length >= count + 1;
    }

    public void EnsureCapacity(int count)
    {
        if (IsReadyFor(count))
            return;

        Dispose();
        if (count <= 0)
            return;

        int cells = count * count;
        int potentials = count + 1;

        Cost = new NativeArray<float>(cells, Allocator.Persistent, NativeArrayOptions.ClearMemory);
        U = new NativeArray<float>(potentials, Allocator.Persistent, NativeArrayOptions.ClearMemory);
        V = new NativeArray<float>(potentials, Allocator.Persistent, NativeArrayOptions.ClearMemory);
        MinV = new NativeArray<float>(potentials, Allocator.Persistent, NativeArrayOptions.ClearMemory);
        Used = new NativeArray<byte>(potentials, Allocator.Persistent, NativeArrayOptions.ClearMemory);
        P = new NativeArray<int>(potentials, Allocator.Persistent, NativeArrayOptions.ClearMemory);
        Way = new NativeArray<int>(potentials, Allocator.Persistent, NativeArrayOptions.ClearMemory);
        Assignment = new NativeArray<int>(count, Allocator.Persistent, NativeArrayOptions.ClearMemory);
    }

    public void Dispose()
    {
        if (Cost.IsCreated) Cost.Dispose();
        if (U.IsCreated) U.Dispose();
        if (V.IsCreated) V.Dispose();
        if (MinV.IsCreated) MinV.Dispose();
        if (Used.IsCreated) Used.Dispose();
        if (P.IsCreated) P.Dispose();
        if (Way.IsCreated) Way.Dispose();
        if (Assignment.IsCreated) Assignment.Dispose();

        Cost = default;
        U = default;
        V = default;
        MinV = default;
        Used = default;
        P = default;
        Way = default;
        Assignment = default;
    }
}

/// <summary>
/// One-to-one soldier-to-slot assignment minimizing total straight-line movement. The Hungarian
/// algorithm is run once per confirmed move; its minimum-total Euclidean matching is non-crossing,
/// so soldiers keep their relative order and neighbours instead of swapping across the formation.
/// </summary>
public static class FormationAssignment
{
    /// <summary>
    /// Allocation-free solve. The caller must preallocate <paramref name="scratch"/> for at least
    /// <paramref name="count"/>; this makes the method safe to run inside a Burst job.
    /// </summary>
    public static int Solve(
        NativeArray<float3> soldiers,
        NativeArray<float3> slots,
        int count,
        ref FormationAssignmentScratch scratch)
    {
        if (count <= 0 || soldiers.Length < count || slots.Length < count || !scratch.IsReadyFor(count))
            return 0;

        for (int soldier = 0; soldier < count; soldier++)
        {
            float3 start = soldiers[soldier];
            int row = soldier * count;

            for (int slot = 0; slot < count; slot++)
            {
                float3 target = slots[slot];
                float dx = start.x - target.x;
                float dz = start.z - target.z;
                scratch.Cost[row + slot] = math.sqrt(dx * dx + dz * dz);
            }
        }

        // Hungarian potentials are 1-indexed; index 0 is a sentinel.
        for (int i = 0; i <= count; i++)
        {
            scratch.U[i] = 0f;
            scratch.V[i] = 0f;
            scratch.P[i] = 0;
            scratch.Way[i] = 0;
        }

        for (int row = 1; row <= count; row++)
        {
            scratch.P[0] = row;
            int column = 0;

            for (int j = 0; j <= count; j++)
            {
                scratch.MinV[j] = float.PositiveInfinity;
                scratch.Used[j] = 0;
            }

            do
            {
                scratch.Used[column] = 1;

                int currentRow = scratch.P[column];
                float delta = float.PositiveInfinity;
                int nextColumn = 0;

                for (int j = 1; j <= count; j++)
                {
                    if (scratch.Used[j] != 0)
                        continue;

                    float reduced = scratch.Cost[(currentRow - 1) * count + (j - 1)]
                                    - scratch.U[currentRow] - scratch.V[j];

                    if (reduced < scratch.MinV[j])
                    {
                        scratch.MinV[j] = reduced;
                        scratch.Way[j] = column;
                    }

                    if (scratch.MinV[j] < delta)
                    {
                        delta = scratch.MinV[j];
                        nextColumn = j;
                    }
                }

                for (int j = 0; j <= count; j++)
                {
                    if (scratch.Used[j] != 0)
                    {
                        scratch.U[scratch.P[j]] += delta;
                        scratch.V[j] -= delta;
                    }
                    else
                    {
                        scratch.MinV[j] -= delta;
                    }
                }

                column = nextColumn;
            }
            while (scratch.P[column] != 0);

            do
            {
                int previous = scratch.Way[column];
                scratch.P[column] = scratch.P[previous];
                column = previous;
            }
            while (column != 0);
        }

        for (int column = 1; column <= count; column++)
            scratch.Assignment[scratch.P[column] - 1] = column - 1;

        return count;
    }
}

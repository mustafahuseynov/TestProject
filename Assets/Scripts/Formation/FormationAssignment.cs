using System;
using Unity.Collections;
using Unity.Mathematics;

/// <summary>
/// Reusable native storage for the assignment solver. Keeping the buffers persistent means a
/// confirmed formation move never allocates after the first one of that size.
/// </summary>
public struct FormationAssignmentScratch : IDisposable
{
    /// <summary>Current soldier positions and the rank each soldier holds in its formation.</summary>
    public NativeArray<float3> SoldierPositions;
    public NativeArray<int> SoldierRows;

    /// <summary>Soldier indices ordered by rank and then lateral position.</summary>
    public NativeArray<int> SoldierOrder;

    /// <summary>Target slot positions in the layout's row-major order.</summary>
    public NativeArray<float3> Slots;

    /// <summary>Result: Assignment[soldier] = assigned slot index.</summary>
    public NativeArray<int> Assignment;

    public NativeArray<float3> SourceCentroids;
    public NativeArray<int> SourceCounts;
    public NativeArray<float3> TargetCentroids;

    public bool IsReadyFor(int count)
    {
        return Assignment.IsCreated && Assignment.Length >= count &&
               SoldierPositions.IsCreated && SoldierPositions.Length >= count &&
               SoldierRows.IsCreated && SoldierRows.Length >= count &&
               SoldierOrder.IsCreated && SoldierOrder.Length >= count &&
               Slots.IsCreated && Slots.Length >= count &&
               SourceCentroids.IsCreated && SourceCentroids.Length >= count &&
               SourceCounts.IsCreated && SourceCounts.Length >= count &&
               TargetCentroids.IsCreated && TargetCentroids.Length >= count;
    }

    public void EnsureCapacity(int count)
    {
        if (IsReadyFor(count))
            return;

        Dispose();
        if (count <= 0)
            return;

        SoldierPositions = new NativeArray<float3>(count, Allocator.Persistent);
        SoldierRows = new NativeArray<int>(count, Allocator.Persistent);
        SoldierOrder = new NativeArray<int>(count, Allocator.Persistent);
        Slots = new NativeArray<float3>(count, Allocator.Persistent);
        Assignment = new NativeArray<int>(count, Allocator.Persistent);

        // Rows can never outnumber the soldiers or the slots, so one buffer size covers both.
        SourceCentroids = new NativeArray<float3>(count, Allocator.Persistent);
        SourceCounts = new NativeArray<int>(count, Allocator.Persistent);
        TargetCentroids = new NativeArray<float3>(count, Allocator.Persistent);
    }

    public void Dispose()
    {
        if (SoldierPositions.IsCreated) SoldierPositions.Dispose();
        if (SoldierRows.IsCreated) SoldierRows.Dispose();
        if (SoldierOrder.IsCreated) SoldierOrder.Dispose();
        if (Slots.IsCreated) Slots.Dispose();
        if (Assignment.IsCreated) Assignment.Dispose();
        if (SourceCentroids.IsCreated) SourceCentroids.Dispose();
        if (SourceCounts.IsCreated) SourceCounts.Dispose();
        if (TargetCentroids.IsCreated) TargetCentroids.Dispose();

        SoldierPositions = default;
        SoldierRows = default;
        SoldierOrder = default;
        Slots = default;
        Assignment = default;
        SourceCentroids = default;
        SourceCounts = default;
        TargetCentroids = default;
    }
}

/// <summary>
/// Rank-preserving soldier-to-slot assignment. Soldiers keep the rank they already stand in and are
/// matched to that rank's slots in their current left-to-right order, so a formation change reads as
/// a unit stepping into a new alignment instead of soldiers swapping places.
///
/// The slot buffer is row-major. The solver first walks the soldiers in rank order and hands each
/// target row the next block of men, so ranks are preserved exactly when the new formation has the
/// same row structure: extra rows are filled from the neighbouring ranks, removed ranks merge into
/// the remaining ones. Each target row is then dressed by lateral position, which lets men of an
/// adjacent rank step into the gaps beside them instead of marching around the flank.
///
/// Drawing the formation on the other side of the unit (or dragging it from the opposite end)
/// reverses the rank order instead of marching every rank across the unit.
/// </summary>
public static class FormationAssignment
{
    /// <summary>
    /// Solves the assignment in place. The caller fills
    /// <see cref="FormationAssignmentScratch.SoldierPositions"/>,
    /// <see cref="FormationAssignmentScratch.SoldierRows"/> and
    /// <see cref="FormationAssignmentScratch.Slots"/> for <paramref name="count"/> entries, then
    /// reads the result from <see cref="FormationAssignmentScratch.Assignment"/>.
    /// </summary>
    /// <param name="count">Number of soldiers and slots to match.</param>
    /// <param name="slotsPerRow">Slots in a full row of the target layout; it defines each slot's rank.</param>
    /// <param name="rowAxis">Horizontal axis the target rows are laid out along, left to right.</param>
    public static int Solve(int count, int slotsPerRow, float3 rowAxis, ref FormationAssignmentScratch scratch)
    {
        if (count <= 0 || !scratch.IsReadyFor(count))
            return 0;

        int perRow = math.max(1, slotsPerRow);
        int targetRows = (count + perRow - 1) / perRow;

        int sourceRows = 1;
        for (int i = 0; i < count; i++)
        {
            // Ranks are always within the formation, but clamp defensively so a stale rank from a
            // larger layout can never index past the scratch buffers.
            int row = math.clamp(scratch.SoldierRows[i], 0, count - 1);
            scratch.SoldierRows[i] = row;
            sourceRows = math.max(sourceRows, row + 1);
        }

        AccumulateSourceCentroids(count, sourceRows, ref scratch);
        AccumulateTargetCentroids(count, perRow, targetRows, ref scratch);

        bool reversed = ShouldReverseRanks(sourceRows, targetRows, ref scratch);
        float3 axis = NormalizeAxis(rowAxis);

        for (int i = 0; i < count; i++)
            scratch.SoldierOrder[i] = i;

        // Insertion sort keeps the comparison stable and needs no comparer allocation; the formation
        // cap (a few hundred soldiers) makes the quadratic worst case irrelevant.
        for (int i = 1; i < count; i++)
        {
            int soldier = scratch.SoldierOrder[i];
            int j = i - 1;
            while (j >= 0 && Compare(scratch.SoldierOrder[j], soldier, reversed, sourceRows, axis, ref scratch) > 0)
            {
                scratch.SoldierOrder[j + 1] = scratch.SoldierOrder[j];
                j--;
            }

            scratch.SoldierOrder[j + 1] = soldier;
        }

        // Hand each target row the next block of men in rank order, then dress that block by lateral
        // position so men of the neighbouring rank step into the gaps beside them.
        int rowStart = 0;
        for (int row = 0; row < targetRows; row++)
        {
            int size = math.min(perRow, count - rowStart);
            DressRow(rowStart, size, axis, ref scratch);

            for (int column = 0; column < size; column++)
                scratch.Assignment[scratch.SoldierOrder[rowStart + column]] = rowStart + column;

            rowStart += size;
        }

        return count;
    }

    private static void DressRow(int start, int size, float3 axis, ref FormationAssignmentScratch scratch)
    {
        for (int i = start + 1; i < start + size; i++)
        {
            int soldier = scratch.SoldierOrder[i];
            int j = i - 1;
            while (j >= start && CompareLateral(scratch.SoldierOrder[j], soldier, axis, ref scratch) > 0)
            {
                scratch.SoldierOrder[j + 1] = scratch.SoldierOrder[j];
                j--;
            }

            scratch.SoldierOrder[j + 1] = soldier;
        }
    }

    private static void AccumulateSourceCentroids(int count, int sourceRows, ref FormationAssignmentScratch scratch)
    {
        for (int row = 0; row < sourceRows; row++)
        {
            scratch.SourceCentroids[row] = float3.zero;
            scratch.SourceCounts[row] = 0;
        }

        for (int i = 0; i < count; i++)
        {
            int row = scratch.SoldierRows[i];
            scratch.SourceCentroids[row] += scratch.SoldierPositions[i];
            scratch.SourceCounts[row]++;
        }

        for (int row = 0; row < sourceRows; row++)
        {
            int soldiers = scratch.SourceCounts[row];
            if (soldiers > 0)
                scratch.SourceCentroids[row] /= soldiers;
        }
    }

    private static void AccumulateTargetCentroids(
        int count,
        int perRow,
        int targetRows,
        ref FormationAssignmentScratch scratch)
    {
        for (int row = 0; row < targetRows; row++)
            scratch.TargetCentroids[row] = float3.zero;

        for (int slot = 0; slot < count; slot++)
            scratch.TargetCentroids[slot / perRow] += scratch.Slots[slot];

        for (int row = 0; row < targetRows; row++)
        {
            int slotsInRow = math.min(perRow, count - row * perRow);
            if (slotsInRow > 0)
                scratch.TargetCentroids[row] /= slotsInRow;
        }
    }

    /// <summary>
    /// Recovers the lateral axis of a slot layout from its first row. Slots are generated row-major,
    /// so slot 0 and slot 1 sit next to each other at the left end of the front rank.
    /// </summary>
    public static float3 ResolveRowAxis(NativeArray<float3> slots, int count, int slotsPerRow)
    {
        if (count < 2 || slotsPerRow < 2)
            return new float3(1f, 0f, 0f);

        float3 axis = slots[1] - slots[0];
        axis.y = 0f;
        float lengthSq = math.lengthsq(axis);
        return lengthSq > 1e-6f ? axis / math.sqrt(lengthSq) : new float3(1f, 0f, 0f);
    }

    /// <summary>
    /// Picks the rank order that travels the least. Reversing only wins by a clear margin so small
    /// drifts and near-identical redraws keep the current rank identity.
    /// </summary>
    private static bool ShouldReverseRanks(int sourceRows, int targetRows, ref FormationAssignmentScratch scratch)
    {
        if (sourceRows <= 1 || targetRows <= 1)
            return false;

        float scale = (targetRows - 1) / (float)(sourceRows - 1);
        float forwardCost = 0f;
        float reversedCost = 0f;

        for (int row = 0; row < sourceRows; row++)
        {
            int soldiers = scratch.SourceCounts[row];
            if (soldiers <= 0)
                continue;

            int mapped = math.clamp((int)math.round(row * scale), 0, targetRows - 1);
            float weight = soldiers;
            forwardCost += weight * PlanarDistance(scratch.SourceCentroids[row], scratch.TargetCentroids[mapped]);
            reversedCost += weight * PlanarDistance(
                scratch.SourceCentroids[row],
                scratch.TargetCentroids[targetRows - 1 - mapped]);
        }

        return reversedCost < forwardCost * 0.85f;
    }

    private static int Compare(
        int a,
        int b,
        bool reversed,
        int sourceRows,
        float3 axis,
        ref FormationAssignmentScratch scratch)
    {
        int rankA = Rank(a, reversed, sourceRows, ref scratch);
        int rankB = Rank(b, reversed, sourceRows, ref scratch);
        if (rankA != rankB)
            return rankA < rankB ? -1 : 1;

        return CompareLateral(a, b, axis, ref scratch);
    }

    private static int CompareLateral(int a, int b, float3 axis, ref FormationAssignmentScratch scratch)
    {
        float lateralA = math.dot(scratch.SoldierPositions[a], axis);
        float lateralB = math.dot(scratch.SoldierPositions[b], axis);
        if (lateralA < lateralB)
            return -1;
        if (lateralA > lateralB)
            return 1;

        return a.CompareTo(b);
    }

    private static int Rank(int soldier, bool reversed, int sourceRows, ref FormationAssignmentScratch scratch)
    {
        int row = scratch.SoldierRows[soldier];
        return reversed ? sourceRows - 1 - row : row;
    }

    private static float3 NormalizeAxis(float3 axis)
    {
        axis.y = 0f;
        float lengthSq = math.lengthsq(axis);
        return lengthSq > 1e-6f ? axis / math.sqrt(lengthSq) : new float3(1f, 0f, 0f);
    }

    private static float PlanarDistance(float3 from, float3 to)
    {
        float dx = from.x - to.x;
        float dz = from.z - to.z;
        return math.sqrt(dx * dx + dz * dz);
    }
}

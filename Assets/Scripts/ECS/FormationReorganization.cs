using System;
using Unity.Collections;
using Unity.Mathematics;

/// <summary>
/// Reusable storage for the formation redistribution solver. Sized once per formation shape so a
/// close-up never allocates after the first one of that size.
/// </summary>
public struct FormationReorganizationScratch : IDisposable
{
    /// <summary>Target slot index per gathered soldier.</summary>
    public NativeArray<int> TargetSlot;

    /// <summary>Slot index the soldier owned when the solve started.</summary>
    public NativeArray<int> CurrentSlot;

    /// <summary>Slot to soldier index + 1 while vacancies are filled; 0 means empty.</summary>
    public NativeArray<int> Filled;

    /// <summary>Vacancy created by a sideways step; lateral shuffling stops there so gaps do not drift down the line.</summary>
    public NativeArray<byte> LateralTail;

    /// <summary>Vacancies found at the start of a pass; filling them must not close the holes they leave.</summary>
    public NativeArray<int> Vacancies;

    public bool IsCreated => TargetSlot.IsCreated;

    public bool IsReadyFor(int soldierCount, int slotCount)
    {
        return TargetSlot.IsCreated && TargetSlot.Length >= soldierCount &&
               CurrentSlot.IsCreated && CurrentSlot.Length >= soldierCount &&
               Filled.IsCreated && Filled.Length >= slotCount &&
               LateralTail.IsCreated && LateralTail.Length >= slotCount &&
               Vacancies.IsCreated && Vacancies.Length >= slotCount;
    }

    public void EnsureCapacity(int soldierCount, int slotCount)
    {
        if (IsReadyFor(soldierCount, slotCount))
            return;

        Dispose();
        if (soldierCount <= 0 || slotCount <= 0)
            return;

        TargetSlot = new NativeArray<int>(soldierCount, Allocator.Persistent);
        CurrentSlot = new NativeArray<int>(soldierCount, Allocator.Persistent);
        Filled = new NativeArray<int>(slotCount, Allocator.Persistent);
        LateralTail = new NativeArray<byte>(slotCount, Allocator.Persistent);
        Vacancies = new NativeArray<int>(slotCount, Allocator.Persistent);
    }

    public void Dispose()
    {
        if (TargetSlot.IsCreated) TargetSlot.Dispose();
        if (CurrentSlot.IsCreated) CurrentSlot.Dispose();
        if (Filled.IsCreated) Filled.Dispose();
        if (LateralTail.IsCreated) LateralTail.Dispose();
        if (Vacancies.IsCreated) Vacancies.Dispose();

        TargetSlot = default;
        CurrentSlot = default;
        Filled = default;
        LateralTail = default;
        Vacancies = default;
    }
}

/// <summary>Tuning for the local redistribution solver.</summary>
public struct FormationReorganizationTuning
{
    public int MaxLateralSteps;
    public int MaxRankAdvance;
    public int MaxPasses;
    public float LateralMoveShare;
    public float MaxMoveDistance;

    public static FormationReorganizationTuning Default => new FormationReorganizationTuning
    {
        MaxLateralSteps = 2,
        MaxRankAdvance = 2,
        MaxPasses = 3,
        LateralMoveShare = 0.125f,
        MaxMoveDistance = 4f
    };

    public static FormationReorganizationTuning From(in FormationCombatSettings settings)
    {
        FormationReorganizationTuning tuning = Default;

        if (settings.ReorganizeMaxLateralSteps > 0)
            tuning.MaxLateralSteps = settings.ReorganizeMaxLateralSteps;
        if (settings.ReorganizeMaxRankAdvance > 0)
            tuning.MaxRankAdvance = settings.ReorganizeMaxRankAdvance;
        if (settings.ReorganizeMaxPasses > 0)
            tuning.MaxPasses = settings.ReorganizeMaxPasses;
        if (settings.ReorganizeLateralShare > 0f)
            tuning.LateralMoveShare = settings.ReorganizeLateralShare;
        if (settings.ReorganizeMaxMoveDistance > 0f)
            tuning.MaxMoveDistance = settings.ReorganizeMaxMoveDistance;

        return tuning;
    }
}

/// <summary>
/// Local formation maintenance after casualties. Instead of cascading whole files into the exact
/// column of a casualty, gaps are closed from the men physically nearest to them:
/// <list type="number">
/// <item>every pass scans the grid front rank first and treats an empty slot as a real vacancy only
/// when the line around it is occupied;</item>
/// <item>the front rank prefers a sideways shuffle from a neighbouring file (bounded by the lateral
/// budget), which stops casualties from creating queues along the original file;</item>
/// <item>the ranks behind prefer advancing a man from the nearest file behind the gap, with a small
/// bias towards a diagonal when two candidates are otherwise equally close;</item>
/// <item>men that are already walking keep their slot and are never chosen as donors;</item>
/// <item>trailing empty slots (the ragged edge of a worn formation) are never "repaired".</item>
/// </list>
/// The mapping stays deterministic and order-preserving: a lateral donor only moves through empty
/// slots, so no two soldiers ever overtake each other in a rank.
/// </summary>
public static class FormationReorganization
{
    private const float LateralWeight = 1f;
    private const float RankWeight = 1f;
    private const float DistanceWeight = 0.1f;
    private const float StraightBehindPenalty = 0.25f;

    /// <summary>
    /// Computes the target slot of every gathered soldier. Slots are row-major and
    /// <paramref name="slotsPerRow"/> defines each slot's column and rank. Soldiers whose
    /// <paramref name="canMove"/> flag is 0 keep their current slot and are never donors.
    /// </summary>
    /// <returns>Number of soldiers whose slot changes.</returns>
    public static int Solve(
        NativeArray<int> currentSlots,
        NativeArray<float3> positions,
        NativeArray<byte> canMove,
        int slotsPerRow,
        NativeArray<float3> slots,
        in FormationReorganizationTuning tuning,
        ref FormationReorganizationScratch scratch)
    {
        int count = currentSlots.Length;
        int slotCount = slots.Length;
        int width = math.max(1, slotsPerRow);
        if (count <= 0 || slotCount <= 0)
            return 0;

        scratch.EnsureCapacity(count, slotCount);
        if (!scratch.IsCreated)
            return 0;

        for (int slot = 0; slot < slotCount; slot++)
        {
            scratch.Filled[slot] = 0;
            scratch.LateralTail[slot] = 0;
        }

        for (int i = 0; i < count; i++)
        {
            int slot = currentSlots[i];
            if (slot < 0 || slot >= slotCount)
                slot = math.clamp(i, 0, slotCount - 1);

            scratch.CurrentSlot[i] = slot;
            scratch.TargetSlot[i] = slot;
            scratch.Filled[slot] = i + 1;
        }

        int maxLateralSteps = math.max(1, tuning.MaxLateralSteps);
        int maxRankAdvance = math.max(1, tuning.MaxRankAdvance);
        int maxPasses = math.max(1, tuning.MaxPasses);
        int lateralBudget = math.max(1, (int)math.floor(count * math.max(0.01f, tuning.LateralMoveShare)));

        for (int pass = 0; pass < maxPasses; pass++)
        {
            int frontRow = FrontMostOccupiedRow(width, slotCount, scratch.Filled);
            if (frontRow < 0)
                break;

            // Snapshot the vacancies before filling any of them. The holes an advance leaves behind
            // are handled by the next pass, so a single casualty can never drag a whole file along.
            int vacancyCount = 0;
            for (int slot = 0; slot < slotCount; slot++)
            {
                if (scratch.Filled[slot] != 0)
                    continue;

                int vacancyRow = slot / width;
                int vacancyColumn = slot % width;
                if (!IsRepairable(vacancyRow, vacancyColumn, frontRow, width, slotCount, scratch.Filled))
                    continue;

                scratch.Vacancies[vacancyCount++] = slot;
            }

            if (vacancyCount == 0)
                break;

            bool moved = false;

            for (int v = 0; v < vacancyCount; v++)
            {
                int slot = scratch.Vacancies[v];
                int row = slot / width;
                int column = slot % width;

                int donor = FindDonor(
                    slot,
                    row,
                    column,
                    frontRow,
                    width,
                    slotCount,
                    maxLateralSteps,
                    maxRankAdvance,
                    lateralBudget > 0 && scratch.LateralTail[slot] == 0,
                    tuning.MaxMoveDistance,
                    slots,
                    positions,
                    canMove,
                    scratch);

                if (donor < 0)
                    continue;

                int donorSlot = scratch.TargetSlot[donor];
                bool lateral = donorSlot / width == row;

                scratch.Filled[donorSlot] = 0;
                scratch.TargetSlot[donor] = slot;
                scratch.Filled[slot] = donor + 1;
                scratch.LateralTail[slot] = 0;
                scratch.LateralTail[donorSlot] = (byte)(lateral ? 1 : 0);

                if (lateral && lateralBudget > 0)
                    lateralBudget--;

                moved = true;
            }

            if (!moved)
                break;
        }

        int movers = 0;
        for (int i = 0; i < count; i++)
        {
            if (scratch.TargetSlot[i] != scratch.CurrentSlot[i])
                movers++;
        }

        return movers;
    }

    private static int FrontMostOccupiedRow(int width, int slotCount, NativeArray<int> filled)
    {
        for (int slot = 0; slot < slotCount; slot++)
        {
            if (filled[slot] != 0)
                return slot / width;
        }

        return -1;
    }

    /// <summary>
    /// A slot is worth filling only when it sits inside the living line: a front-rank gap between
    /// men, or a hole with men in front of it / on both sides. Empty space past the last man of a
    /// file is the ragged edge of the formation, not a casualty.
    /// </summary>
    private static bool IsRepairable(
        int row,
        int column,
        int frontRow,
        int width,
        int slotCount,
        NativeArray<int> filled)
    {
        int rowStart = row * width;
        bool left = column > 0 && rowStart + column - 1 < slotCount && filled[rowStart + column - 1] != 0;
        bool right = column + 1 < width &&
                     rowStart + column + 1 < slotCount &&
                     filled[rowStart + column + 1] != 0;

        if (row == frontRow)
            return left || right;

        // Only holes with men behind them are real casualties; the ragged end of a worn formation
        // has nobody behind it and must stay untouched.
        int behind = rowStart + width + column;
        if (behind >= slotCount || filled[behind] == 0)
            return false;

        int front = rowStart - width + column;
        if (front >= 0 && front < slotCount && filled[front] != 0)
            return true;

        return left && right;
    }

    private static int FindDonor(
        int vacancy,
        int row,
        int column,
        int frontRow,
        int width,
        int slotCount,
        int maxLateralSteps,
        int maxRankAdvance,
        bool lateralAllowed,
        float maxMoveDistance,
        NativeArray<float3> slots,
        NativeArray<float3> positions,
        NativeArray<byte> canMove,
        in FormationReorganizationScratch scratch)
    {
        int lateral = lateralAllowed
            ? FindLateralDonor(
                vacancy, row, column, width, slotCount, maxLateralSteps, maxMoveDistance,
                slots, positions, canMove, scratch)
            : -1;

        int rear = FindRearDonor(
            vacancy, row, column, width, slotCount, maxLateralSteps, maxRankAdvance, maxMoveDistance,
            slots, positions, canMove, scratch);

        // The front rank prefers the sideways shuffle so files stop queueing straight forward; the
        // ranks behind prefer advancing a man so the line does not hollow out.
        if (row == frontRow && lateral >= 0)
            return lateral;

        return rear >= 0 ? rear : lateral;
    }

    private static int FindLateralDonor(
        int vacancy,
        int row,
        int column,
        int width,
        int slotCount,
        int maxLateralSteps,
        float maxMoveDistance,
        NativeArray<float3> slots,
        NativeArray<float3> positions,
        NativeArray<byte> canMove,
        in FormationReorganizationScratch scratch)
    {
        int best = -1;
        float bestCost = float.MaxValue;

        for (int delta = 1; delta <= maxLateralSteps; delta++)
        {
            for (int side = 0; side < 2; side++)
            {
                int candidateColumn = side == 0 ? column - delta : column + delta;
                if (candidateColumn < 0 || candidateColumn >= width)
                    continue;

                int candidateSlot = row * width + candidateColumn;
                if (candidateSlot >= slotCount)
                    continue;

                int donor = scratch.Filled[candidateSlot] - 1;
                if (donor < 0 || !CanMove(donor, canMove))
                    continue;

                if (!IsLaneEmpty(row, column, candidateColumn, width, slotCount, scratch.Filled))
                    continue;

                float distance = FormationCombatRules.PlanarDistance(positions[donor], slots[vacancy]);
                if (distance > maxMoveDistance)
                    continue;

                float cost = delta * LateralWeight + distance * DistanceWeight;
                if (cost < bestCost || (cost == bestCost && donor < best))
                {
                    bestCost = cost;
                    best = donor;
                }
            }
        }

        return best;
    }

    private static int FindRearDonor(
        int vacancy,
        int row,
        int column,
        int width,
        int slotCount,
        int maxLateralSteps,
        int maxRankAdvance,
        float maxMoveDistance,
        NativeArray<float3> slots,
        NativeArray<float3> positions,
        NativeArray<byte> canMove,
        in FormationReorganizationScratch scratch)
    {
        int best = -1;
        float bestCost = float.MaxValue;

        for (int rankDelta = 1; rankDelta <= maxRankAdvance; rankDelta++)
        {
            int donorRow = row + rankDelta;
            if (donorRow * width >= slotCount)
                break;

            // Diagonals come first so a casualty does not become a straight column queue.
            for (int lateralDelta = 1; lateralDelta <= maxLateralSteps; lateralDelta++)
            {
                ConsiderRearCandidate(
                    vacancy, row, column, donorRow, column - lateralDelta, rankDelta, lateralDelta,
                    width, slotCount, maxMoveDistance, slots, positions, canMove, scratch,
                    ref best, ref bestCost);

                ConsiderRearCandidate(
                    vacancy, row, column, donorRow, column + lateralDelta, rankDelta, lateralDelta,
                    width, slotCount, maxMoveDistance, slots, positions, canMove, scratch,
                    ref best, ref bestCost);
            }

            ConsiderRearCandidate(
                vacancy, row, column, donorRow, column, rankDelta, 0,
                width, slotCount, maxMoveDistance, slots, positions, canMove, scratch,
                ref best, ref bestCost);
        }

        return best;
    }

    private static void ConsiderRearCandidate(
        int vacancy,
        int row,
        int column,
        int donorRow,
        int donorColumn,
        int rankDelta,
        int lateralDelta,
        int width,
        int slotCount,
        float maxMoveDistance,
        NativeArray<float3> slots,
        NativeArray<float3> positions,
        NativeArray<byte> canMove,
        in FormationReorganizationScratch scratch,
        ref int best,
        ref float bestCost)
    {
        if (donorColumn < 0 || donorColumn >= width)
            return;

        int donorSlot = donorRow * width + donorColumn;
        if (donorSlot >= slotCount)
            return;

        int donor = scratch.Filled[donorSlot] - 1;
        if (donor < 0 || !CanMove(donor, canMove))
            return;

        // A two-rank advance must not walk through the man standing in the rank between.
        if (rankDelta > 1)
        {
            int betweenColumn = (donorColumn + column) / 2;
            int betweenSlot = (row + 1) * width + betweenColumn;
            if (betweenSlot >= 0 && betweenSlot < slotCount && scratch.Filled[betweenSlot] != 0)
                return;
        }

        float distance = FormationCombatRules.PlanarDistance(positions[donor], slots[vacancy]);
        if (distance > maxMoveDistance)
            return;

        float cost = rankDelta * RankWeight + lateralDelta * LateralWeight +
                     (lateralDelta == 0 ? StraightBehindPenalty : 0f) +
                     distance * DistanceWeight;

        if (cost < bestCost || (cost == bestCost && donor < best))
        {
            bestCost = cost;
            best = donor;
        }
    }

    private static bool IsLaneEmpty(
        int row,
        int fromColumn,
        int toColumn,
        int width,
        int slotCount,
        NativeArray<int> filled)
    {
        int step = toColumn > fromColumn ? 1 : -1;
        for (int column = fromColumn + step; column != toColumn; column += step)
        {
            int slot = row * width + column;
            if (slot < 0 || slot >= slotCount)
                return false;
            if (filled[slot] != 0)
                return false;
        }

        return true;
    }

    private static bool CanMove(int soldier, NativeArray<byte> canMove)
    {
        return soldier >= 0 && soldier < canMove.Length && canMove[soldier] != 0;
    }

    /// <summary>
    /// Debug/verification helper: every slot distinct and inside the grid.
    /// </summary>
    public static bool Validate(
        NativeArray<int> targets,
        int slotsPerRow,
        int slotCount,
        out string error)
    {
        int count = targets.Length;
        error = null;

        var occupied = new NativeArray<byte>(slotCount, Allocator.Temp);
        try
        {
            for (int i = 0; i < count; i++)
            {
                int slot = targets[i];
                if (slot < 0 || slot >= slotCount)
                {
                    error = $"slot {slot} outside grid";
                    return false;
                }

                if (occupied[slot] != 0)
                {
                    error = $"slot {slot} assigned twice";
                    return false;
                }

                occupied[slot] = 1;
            }

            return true;
        }
        finally
        {
            occupied.Dispose();
        }
    }

    /// <summary>
    /// Debug/verification helper: soldiers that stay in their rank keep their left-to-right order,
    /// i.e. nobody walks through a neighbour of the same rank.
    /// </summary>
    public static bool ValidateOrderPreserved(
        NativeArray<int> currentSlots,
        NativeArray<int> targets,
        int slotsPerRow,
        out string error)
    {
        int width = math.max(1, slotsPerRow);
        int count = math.min(currentSlots.Length, targets.Length);
        error = null;

        for (int i = 0; i < count; i++)
        {
            int row = currentSlots[i] / width;
            if (targets[i] / width != row)
                continue;

            int currentColumn = currentSlots[i] % width;
            int targetColumn = targets[i] % width;

            for (int j = 0; j < count; j++)
            {
                if (j == i)
                    continue;

                if (currentSlots[j] / width != row || targets[j] / width != row)
                    continue;

                int otherCurrentColumn = currentSlots[j] % width;
                int otherTargetColumn = targets[j] % width;

                if ((currentColumn < otherCurrentColumn && targetColumn > otherTargetColumn) ||
                    (currentColumn > otherCurrentColumn && targetColumn < otherTargetColumn))
                {
                    error = $"rank {row} soldiers {i} and {j} cross";
                    return false;
                }
            }
        }

        return true;
    }
}

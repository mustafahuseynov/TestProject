using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

/// <summary>
/// Plans one confirmed Battle-Mode move entirely off the main thread: the Hungarian slot
/// assignment followed by one A* path per soldier. Results are written into plain native arrays
/// (no ECS access), so the main thread can copy them into soldier buffers when the job completes.
/// </summary>
[BurstCompile]
public struct BattleMovePlanningJob : IJob
{
    public NativeArray<float3> Starts;
    public NativeArray<float3> Slots;
    public int Count;

    public NativeArray<float3> Goals;
    public NativeArray<int> PathLengths;
    public NativeArray<float3> PathPool;
    public int PathStride;

    public BlobAssetReference<NavigationGridBlob> Navigation;
    public bool HasNavigation;

    public FormationAssignmentScratch AssignmentScratch;
    public PathfinderScratch PathScratch;

    public void Execute()
    {
        if (Count <= 0 || PathStride <= 0)
            return;

        int assigned = FormationAssignment.Solve(Starts, Slots, Count, ref AssignmentScratch);
        bool hasAssignment = assigned == Count;

        for (int i = 0; i < Count; i++)
        {
            // Identity is only a defensive fallback; Solve normally returns a full assignment.
            int slotIndex = hasAssignment ? AssignmentScratch.Assignment[i] : i;
            float3 goal = Slots[slotIndex];
            int baseIndex = i * PathStride;

            if (HasNavigation)
            {
                ref NavigationGridBlob grid = ref Navigation.Value;

                if (FormationPathfinder.TryResolveGoal(ref grid, goal, out float3 resolved))
                    goal = resolved;

                Goals[i] = goal;

                if (FormationPathfinder.TryFindPath(
                        ref grid, Starts[i], goal, ref PathScratch, out int length)
                    && length > 0)
                {
                    int stored = math.min(length, PathStride);

                    if (length <= PathStride)
                    {
                        for (int k = 0; k < length; k++)
                            PathPool[baseIndex + k] = PathScratch.Result[k];
                    }
                    else
                    {
                        // Keep the start of the smoothed path and guarantee the goal remains last.
                        for (int k = 0; k < PathStride - 1; k++)
                            PathPool[baseIndex + k] = PathScratch.Result[k];
                        PathPool[baseIndex + PathStride - 1] = goal;
                    }

                    PathLengths[i] = stored;
                    continue;
                }
            }
            else
            {
                Goals[i] = goal;
            }

            // No navigation data (or no path): walk straight at the goal, still never teleport.
            PathPool[baseIndex] = goal;
            PathLengths[i] = 1;
        }
    }
}

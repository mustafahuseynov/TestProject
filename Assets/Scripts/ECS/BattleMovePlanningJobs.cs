using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

/// <summary>
/// Plans the walk of one confirmed Battle-Mode move entirely off the main thread: one A* path per
/// soldier toward the slot it was already assigned. Assignment happens on the main thread because it
/// needs each soldier's current rank; this job only turns goals into paths and writes plain native
/// arrays (no ECS access), so the main thread can copy the result into soldier buffers afterwards.
/// </summary>
[BurstCompile]
public struct BattleMovePlanningJob : IJob
{
    public NativeArray<float3> Starts;

    /// <summary>Slot assigned to each soldier; rewritten with the walkable goal actually used.</summary>
    public NativeArray<float3> Goals;

    public int Count;

    public NativeArray<int> PathLengths;
    public NativeArray<float3> PathPool;
    public int PathStride;

    public BlobAssetReference<NavigationGridBlob> Navigation;
    public bool HasNavigation;

    public PathfinderScratch PathScratch;

    public void Execute()
    {
        if (Count <= 0 || PathStride <= 0)
            return;

        for (int i = 0; i < Count; i++)
        {
            float3 goal = Goals[i];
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

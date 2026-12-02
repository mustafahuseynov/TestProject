using Unity.Mathematics;
using UnityEngine;

/// <summary>
/// Small positional imperfections for soldiers once they are actually stationed. The drag preview
/// keeps exact slot positions; only the positions handed to the stationing systems are scattered.
/// </summary>
public static class FormationImperfection
{
    /// <summary>
    /// Offsets a stationed position inside a uniform disc of <paramref name="amount"/> in the
    /// formation's local XZ plane, then rotates that offset by <paramref name="rotation"/> so the
    /// scatter follows the formation's facing.
    /// </summary>
    public static Vector3 Scatter(Vector3 position, Quaternion rotation, float amount, uint seed)
    {
        if (amount <= 0f)
            return position;

        var random = new Unity.Mathematics.Random(seed);
        float2 direction = random.NextFloat2Direction();
        float radius = math.sqrt(random.NextFloat()) * amount;
        var localOffset = new Vector3(direction.x * radius, 0f, direction.y * radius);
        return position + rotation * localOffset;
    }

    /// <summary>Mixes a per-placement seed with a slot index into a non-zero random seed.</summary>
    public static uint Hash(uint seed, int index)
    {
        uint hash = seed + 0x9E3779B9u + (uint)index * 0x85EBCA6Bu;
        hash ^= hash >> 16;
        hash *= 0x7FEB352Du;
        hash ^= hash >> 15;
        return hash == 0u ? 1u : hash;
    }
}

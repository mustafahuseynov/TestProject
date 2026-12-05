using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

/// <summary>
/// Pure ranged-combat math shared by the combat systems and the offline verification tool. Nothing
/// here touches ECS state, so the exact same rules run in tests.
/// </summary>
public static class FormationCombatRules
{
    public static float PlanarDistance(float3 a, float3 b)
    {
        float dx = a.x - b.x;
        float dz = a.z - b.z;
        return math.sqrt(dx * dx + dz * dz);
    }

    public static float PlanarDistanceSq(float3 a, float3 b)
    {
        float dx = a.x - b.x;
        float dz = a.z - b.z;
        return dx * dx + dz * dz;
    }

    /// <summary>Average position of the formation's living soldiers. False when none remain.</summary>
    public static bool TryComputeCenter(
        NativeArray<FormationMember> members,
        NativeArray<LocalTransform> transforms,
        Entity formation,
        out float3 center)
    {
        float3 sum = float3.zero;
        int count = 0;
        int length = math.min(members.Length, transforms.Length);

        for (int i = 0; i < length; i++)
        {
            if (members[i].Formation != formation)
                continue;

            sum += transforms[i].Position;
            count++;
        }

        if (count == 0)
        {
            center = float3.zero;
            return false;
        }

        center = sum / count;
        return true;
    }

    /// <summary>
    /// True when at least one living enemy soldier lies inside the firing circle centred on the
    /// attacker. Returns the nearest such soldier so targeting can prefer it if needed.
    /// </summary>
    public static bool TryFindEnemyInRange(
        float3 center,
        float range,
        NativeArray<Entity> soldiers,
        NativeArray<FormationMember> members,
        NativeArray<LocalTransform> transforms,
        Entity enemyFormation,
        out Entity nearest,
        out float nearestDistance)
    {
        nearest = Entity.Null;
        nearestDistance = float.MaxValue;
        int length = math.min(math.min(soldiers.Length, members.Length), transforms.Length);
        float rangeSq = range * range;

        for (int i = 0; i < length; i++)
        {
            if (members[i].Formation != enemyFormation)
                continue;

            float distanceSq = PlanarDistanceSq(center, transforms[i].Position);
            if (distanceSq > rangeSq || distanceSq >= nearestDistance)
                continue;

            nearestDistance = distanceSq;
            nearest = soldiers[i];
        }

        if (nearest == Entity.Null)
            return false;

        nearestDistance = math.sqrt(nearestDistance);
        return true;
    }

    /// <summary>Horizontal right axis of a formation facing.</summary>
    public static float3 LateralAxis(quaternion facing)
    {
        return math.normalizesafe(math.mul(facing, new float3(1f, 0f, 0f)), new float3(1f, 0f, 0f));
    }

    /// <summary>
    /// Clear line of fire from a shooter's muzzle to a target's chest. Static colliders are probed
    /// with a physics raycast and other soldiers with a horizontal segment/capsule test.
    /// </summary>
    public static bool HasLineOfSight(
        Entity shooter,
        Entity target,
        float3 shooterPosition,
        float3 targetPosition,
        in FormationCombatSettings settings,
        NativeArray<Entity> soldiers,
        NativeArray<FormationMember> members,
        NativeArray<LocalTransform> transforms)
    {
        float3 muzzle = shooterPosition + new float3(0f, settings.MuzzleHeight, 0f);
        float3 aimPoint = targetPosition + new float3(0f, settings.TargetHeight, 0f);

        if (settings.LineOfSightEnabled != 0)
        {
            float3 delta = aimPoint - muzzle;
            float distance = math.length(delta);
            if (distance > 0.05f)
            {
                var direction = delta / distance;
                if (Physics.Raycast(
                        (Vector3)muzzle,
                        (Vector3)direction,
                        out _,
                        distance - 0.05f,
                        settings.ObstacleLayerMask,
                        QueryTriggerInteraction.Ignore))
                {
                    return false;
                }
            }
        }

        if (settings.UnitBlockingEnabled == 0)
            return true;

        float radius = math.max(0.05f, settings.UnitBlockerRadius);
        for (int i = 0; i < members.Length; i++)
        {
            Entity blocker = soldiers[i];
            if (blocker == shooter || blocker == target)
                continue;

            if (SegmentBlocksLineOfFire(muzzle, aimPoint, transforms[i].Position, radius))
                return false;
        }

        return true;
    }

    /// <summary>
    /// True when a soldier capsule blocks the horizontal line of fire. The segment runs from the
    /// muzzle to the target chest; the blocker is treated as a vertical cylinder of the same radius.
    /// </summary>
    public static bool SegmentBlocksLineOfFire(float3 start, float3 end, float3 blocker, float blockerRadius)
    {
        float3 a = new float3(start.x, 0f, start.z);
        float3 b = new float3(end.x, 0f, end.z);
        float3 p = new float3(blocker.x, 0f, blocker.z);

        float3 ab = b - a;
        float lengthSq = math.lengthsq(ab);
        if (lengthSq < 1e-6f)
            return false;

        float t = math.saturate(math.dot(p - a, ab) / lengthSq);
        float3 closest = a + ab * t;
        float radius = math.max(0.01f, blockerRadius);
        return math.distancesq(p, closest) < radius * radius;
    }
}

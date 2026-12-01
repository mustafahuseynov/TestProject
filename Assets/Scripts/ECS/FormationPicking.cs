using Unity.Mathematics;

/// <summary>
/// Ray picking against soldier capsules. Pure math so the selection system and offline tests share
/// the exact same code path.
/// </summary>
public static class FormationPicking
{
    /// <summary>
    /// Ray against an upright capsule whose pivot is at the soldier's feet. Hits the cylinder side
    /// plus both caps so packed formations pick the soldier that is actually under the cursor.
    /// </summary>
    public static bool RayIntersectsCapsule(
        float3 origin,
        float3 direction,
        float3 feetPosition,
        float radius,
        float height,
        out float distance)
    {
        distance = float.MaxValue;
        radius = math.max(0.01f, radius);
        float length = math.max(height, radius * 2f);

        // Capsule math runs around the capsule's own vertical axis, so the ray is expressed relative
        // to the feet pivot instead of the world origin.
        float3 localOrigin = origin - feetPosition;
        float axisStartY = radius;
        float axisEndY = length - radius;

        bool hit = false;

        float a = direction.x * direction.x + direction.z * direction.z;
        if (a > 1e-8f)
        {
            float b = 2f * (localOrigin.x * direction.x + localOrigin.z * direction.z);
            float c = localOrigin.x * localOrigin.x + localOrigin.z * localOrigin.z - radius * radius;
            float discriminant = b * b - 4f * a * c;
            if (discriminant >= 0f)
            {
                float root = math.sqrt(discriminant);
                float t0 = (-b - root) / (2f * a);
                float t1 = (-b + root) / (2f * a);

                if (t0 >= 0f && IsOnAxisSegment(localOrigin.y + direction.y * t0, axisStartY, axisEndY))
                    hit |= TakeCloser(t0, ref distance);
                if (t1 >= 0f && IsOnAxisSegment(localOrigin.y + direction.y * t1, axisStartY, axisEndY))
                    hit |= TakeCloser(t1, ref distance);
            }
        }

        hit |= RaySphere(origin, direction, feetPosition + new float3(0f, axisStartY, 0f), radius, ref distance);
        hit |= RaySphere(origin, direction, feetPosition + new float3(0f, axisEndY, 0f), radius, ref distance);
        return hit;
    }

    private static bool IsOnAxisSegment(float y, float axisStart, float axisEnd)
    {
        return y >= axisStart && y <= axisEnd;
    }

    private static bool TakeCloser(float candidate, ref float distance)
    {
        if (candidate < distance)
            distance = candidate;

        return true;
    }

    private static bool RaySphere(float3 origin, float3 direction, float3 center, float radius, ref float distance)
    {
        float3 offset = origin - center;
        float b = math.dot(offset, direction);
        float c = math.dot(offset, offset) - radius * radius;
        float discriminant = b * b - c;
        if (discriminant < 0f)
            return false;

        float root = math.sqrt(discriminant);
        float t = -b - root;
        if (t < 0f)
            t = -b + root;
        if (t < 0f)
            return false;

        return TakeCloser(t, ref distance);
    }
}

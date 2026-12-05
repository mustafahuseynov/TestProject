using Unity.Entities;
using Unity.Mathematics;
using Unity.Rendering;

/// <summary>
/// Per-soldier playback state for the baked vertex-animation (VAT) model. The system advances both
/// sampled clips and crossfades between them; the shader receives the packed result through the
/// <see cref="VatClipA"/>, <see cref="VatClipB"/> and <see cref="VatTime"/> material properties.
/// </summary>
public struct SoldierAnimation : IComponentData
{
    public ushort FromClip;
    public ushort ToClip;
    public float FromTime;
    public float ToTime;
    public float Blend;
    public float BlendSpeed;
    public float IdleRate;
    public float WalkRate;
    public float Phase;
}

/// <summary>Baked VAT clip layout: (startRow, frameCount, fps, loop ? 1 : 0).</summary>
[MaterialProperty("_VatClipA")]
public struct VatClipA : IComponentData
{
    public float4 Value;
}

/// <summary>Baked VAT clip layout of the clip being faded in, same packing as <see cref="VatClipA"/>.</summary>
[MaterialProperty("_VatClipB")]
public struct VatClipB : IComponentData
{
    public float4 Value;
}

/// <summary>Playback values for the vertex shader: (timeA, timeB, blend, unused).</summary>
[MaterialProperty("_VatTime")]
public struct VatTime : IComponentData
{
    public float4 Value;
}

/// <summary>One clip entry of the shared clip table. Kept unmanaged so jobs can read it directly.</summary>
public struct SoldierClipElement : IBufferElementData
{
    public int StartRow;
    public int FrameCount;
    public float Fps;
    public float ReferenceSpeed;
    public byte Loop;

    public float Length => Fps > 0f ? FrameCount / Fps : 0f;
}

/// <summary>Singleton pointing at the clip table buffer and the idle / walk entries in it.</summary>
public struct SoldierAnimationClips : IComponentData
{
    public int IdleClip;
    public int WalkClip;
    public int FireClip;
    public int ReloadClip;
    public int Count;
}

/// <summary>
/// Builds the shared clip table and seeds a soldier with its randomized playback values.
/// </summary>
public static class SoldierAnimationSetup
{
    public const float DefaultCrossfadeSeconds = 0.2f;

    public static void BuildClipTable(EntityManager entityManager, Entity tableEntity, SoldierModelSet model)
    {
        DynamicBuffer<SoldierClipElement> buffer = entityManager.GetBuffer<SoldierClipElement>(tableEntity);
        buffer.Clear();

        SoldierClipInfo[] clips = model != null ? model.Clips : null;
        int count = clips != null ? clips.Length : 0;
        if (count == 0)
        {
            // Keep one dummy entry so index-based reads stay valid even for a misconfigured asset.
            buffer.Add(default);
            entityManager.SetComponentData(tableEntity, new SoldierAnimationClips
            {
                IdleClip = 0,
                WalkClip = 0,
                FireClip = 0,
                ReloadClip = 0,
                Count = 0
            });
            return;
        }

        int idleClip = -1;
        int walkClip = -1;
        int fireClip = -1;
        int reloadClip = -1;

        for (int i = 0; i < count; i++)
        {
            SoldierClipInfo clip = clips[i];
            buffer.Add(new SoldierClipElement
            {
                StartRow = clip.StartRow,
                FrameCount = clip.FrameCount,
                Fps = clip.Fps,
                ReferenceSpeed = clip.ReferenceSpeed,
                Loop = (byte)(clip.Loop ? 1 : 0)
            });

            if (clip.Name == null)
                continue;

            if (clip.Name.IndexOf("idle", System.StringComparison.OrdinalIgnoreCase) >= 0)
                idleClip = i;
            else if (clip.Name.IndexOf("walk", System.StringComparison.OrdinalIgnoreCase) >= 0)
                walkClip = i;
            else if (clip.Name.IndexOf("fire", System.StringComparison.OrdinalIgnoreCase) >= 0)
                fireClip = i;
            else if (clip.Name.IndexOf("reload", System.StringComparison.OrdinalIgnoreCase) >= 0)
                reloadClip = i;
        }

        // Authored indices win: Mixamo clips are all named "mixamo.com", so names cannot tell the
        // clips apart.
        if (model != null && (uint)model.IdleClipIndex < (uint)count)
            idleClip = model.IdleClipIndex;
        if (model != null && (uint)model.WalkClipIndex < (uint)count)
            walkClip = model.WalkClipIndex;
        if (model != null && (uint)model.FireClipIndex < (uint)count)
            fireClip = model.FireClipIndex;
        if (model != null && (uint)model.ReloadClipIndex < (uint)count)
            reloadClip = model.ReloadClipIndex;

        if (idleClip < 0)
            idleClip = 0;
        if (walkClip < 0)
            walkClip = 0;
        if (fireClip < 0)
            fireClip = idleClip;
        if (reloadClip < 0)
            reloadClip = idleClip;

        entityManager.SetComponentData(tableEntity, new SoldierAnimationClips
        {
            IdleClip = idleClip,
            WalkClip = walkClip,
            FireClip = fireClip,
            ReloadClip = reloadClip,
            Count = count
        });
    }

    /// <summary>
    /// Seeds one soldier. The hash makes every soldier start at a different phase, play at a
    /// slightly different rate and crossfade over a slightly different duration, so formations
    /// never animate in lockstep. Clip data is passed as a snapshot because the spawn loop performs
    /// structural changes that invalidate cached ECS buffer handles.
    /// </summary>
    public static void Initialize(
        EntityManager entityManager,
        Entity soldier,
        in SoldierAnimationClips table,
        SoldierClipElement[] clips,
        float moveSpeed,
        uint seed)
    {
        if (table.Count == 0 || clips == null || clips.Length == 0)
            return;

        float r1 = Hash01(seed, 0x9E3779B9u);
        float r2 = Hash01(seed, 0x85EBCA6Bu);
        float r3 = Hash01(seed, 0xC2B2AE35u);

        SoldierClipElement idle = clips[table.IdleClip];
        SoldierClipElement walk = clips[table.WalkClip];

        float walkSync = moveSpeed / math.max(0.05f, walk.ReferenceSpeed);
        float walkRate = math.clamp(walkSync, 0.6f, 1.6f) * (0.95f + r2 * 0.1f);
        float idleRate = 0.95f + r1 * 0.1f;

        var animation = new SoldierAnimation
        {
            FromClip = (ushort)table.IdleClip,
            ToClip = (ushort)table.IdleClip,
            FromTime = idle.Length * r3,
            ToTime = idle.Length * r3,
            Blend = 1f,
            BlendSpeed = 1f / (DefaultCrossfadeSeconds * (0.8f + r1 * 0.4f)),
            IdleRate = idleRate,
            WalkRate = walkRate,
            Phase = r2
        };

        entityManager.SetComponentData(soldier, animation);
        entityManager.SetComponentData(soldier, new VatClipA { Value = ToClipFloat(idle) });
        entityManager.SetComponentData(soldier, new VatClipB { Value = ToClipFloat(idle) });
        entityManager.SetComponentData(soldier, new VatTime
        {
            Value = new float4(animation.FromTime, animation.ToTime, 1f, 0f)
        });
    }

    public static float4 ToClipFloat(in SoldierClipElement clip)
    {
        return new float4(clip.StartRow, clip.FrameCount, clip.Fps, clip.Loop != 0 ? 1f : 0f);
    }

    private static float Hash01(uint seed, uint salt)
    {
        uint hash = seed * 0x9E3779B9u + salt;
        hash ^= hash >> 15;
        hash *= 0x85EBCA6Bu;
        hash ^= hash >> 13;
        hash *= 0xC2B2AE35u;
        hash ^= hash >> 16;
        return (hash & 0xFFFFFFu) / 16777216f;
    }
}

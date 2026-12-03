using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

/// <summary>
/// Advances the baked VAT playback of every soldier. Walk is selected while
/// <see cref="SoldierMoving"/> is enabled, idle otherwise, and the change is crossfaded instead of
/// switched. Writes only presentation data, so it runs after the movement systems.
/// </summary>
[UpdateInGroup(typeof(SimulationSystemGroup))]
[UpdateAfter(typeof(SoldierMovementSystem))]
public partial struct SoldierAnimationSystem : ISystem
{
    public void OnCreate(ref SystemState state)
    {
        state.RequireForUpdate<SoldierAnimationClips>();
    }

    public void OnUpdate(ref SystemState state)
    {
        float deltaTime = SystemAPI.Time.DeltaTime;
        if (deltaTime <= 0f)
            return;

        SoldierAnimationClips table = SystemAPI.GetSingleton<SoldierAnimationClips>();
        if (table.Count == 0)
            return;

        state.Dependency = new SoldierAnimationJob
        {
            TableEntity = SystemAPI.GetSingletonEntity<SoldierAnimationClips>(),
            IdleClip = table.IdleClip,
            WalkClip = table.WalkClip,
            Clips = SystemAPI.GetBufferLookup<SoldierClipElement>(true),
            MovingLookup = SystemAPI.GetComponentLookup<SoldierMoving>(true),
            DeltaTime = deltaTime
        }.ScheduleParallel(state.Dependency);
    }
}

[BurstCompile]
public partial struct SoldierAnimationJob : IJobEntity
{
    public Entity TableEntity;
    public int IdleClip;
    public int WalkClip;
    [ReadOnly] public BufferLookup<SoldierClipElement> Clips;
    [ReadOnly] public ComponentLookup<SoldierMoving> MovingLookup;
    public float DeltaTime;

    private void Execute(
        Entity entity,
        ref SoldierAnimation animation,
        ref VatClipA clipA,
        ref VatClipB clipB,
        ref VatTime time)
    {
        DynamicBuffer<SoldierClipElement> clips = Clips[TableEntity];

        bool moving = MovingLookup.HasComponent(entity) && MovingLookup.IsComponentEnabled(entity);
        float rate = moving ? animation.WalkRate : animation.IdleRate;

        Advance(ref animation.FromTime, clips[animation.FromClip], DeltaTime * rate);
        Advance(ref animation.ToTime, clips[animation.ToClip], DeltaTime * rate);

        int target = moving ? WalkClip : IdleClip;
        if (animation.ToClip != target)
        {
            // Fade away from whatever is currently on screen and start the new clip at this
            // soldier's own phase so legs never line up across the formation.
            animation.FromClip = animation.ToClip;
            animation.FromTime = animation.ToTime;
            animation.ToClip = (ushort)target;
            animation.ToTime = clips[target].Length * animation.Phase;
            animation.Blend = 0f;
        }
        else if (animation.Blend < 1f)
        {
            animation.Blend = math.saturate(animation.Blend + DeltaTime * animation.BlendSpeed);

            if (animation.Blend >= 1f)
            {
                animation.FromClip = animation.ToClip;
                animation.FromTime = animation.ToTime;
            }
        }

        clipA.Value = SoldierAnimationSetup.ToClipFloat(clips[animation.FromClip]);
        clipB.Value = SoldierAnimationSetup.ToClipFloat(clips[animation.ToClip]);
        time.Value = new float4(animation.FromTime, animation.ToTime, animation.Blend, 0f);
    }

    private static void Advance(ref float time, in SoldierClipElement clip, float delta)
    {
        if (clip.Fps <= 0f || clip.FrameCount <= 0)
            return;

        time += delta;
        float length = clip.Length;

        if (clip.Loop != 0)
        {
            if (length > 0f)
            {
                time = math.fmod(time, length);
                if (time < 0f)
                    time += length;
            }
        }
        else if (time > length)
        {
            time = length;
        }
    }
}

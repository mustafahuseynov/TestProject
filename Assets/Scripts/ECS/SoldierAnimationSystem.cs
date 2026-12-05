using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

/// <summary>
/// Advances the baked VAT playback of every soldier. Walk is selected while
/// <see cref="SoldierMoving"/> is enabled, Fire while the soldier takes part in the current firing
/// opportunity, Reload while his own reload timer runs, idle otherwise. Writes only presentation
/// data, so it runs after the movement systems.
/// </summary>
[UpdateInGroup(typeof(SimulationSystemGroup))]
[UpdateAfter(typeof(SoldierMovementSystem))]
[UpdateAfter(typeof(CasualtyReinforcementSystem))]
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
            FireClip = table.FireClip,
            ReloadClip = table.ReloadClip,
            Clips = SystemAPI.GetBufferLookup<SoldierClipElement>(true),
            MovingLookup = SystemAPI.GetComponentLookup<SoldierMoving>(true),
            CombatLookup = SystemAPI.GetComponentLookup<FormationCombat>(true),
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
    public int FireClip;
    public int ReloadClip;
    [ReadOnly] public BufferLookup<SoldierClipElement> Clips;
    [ReadOnly] public ComponentLookup<SoldierMoving> MovingLookup;
    [ReadOnly] public ComponentLookup<FormationCombat> CombatLookup;
    public float DeltaTime;

    private void Execute(
        Entity entity,
        in FormationMember member,
        in SoldierVolleyMember volley,
        in SoldierCombatState combatState,
        ref SoldierAnimation animation,
        ref VatClipA clipA,
        ref VatClipB clipB,
        ref VatTime time)
    {
        DynamicBuffer<SoldierClipElement> clips = Clips[TableEntity];

        bool moving = MovingLookup.HasComponent(entity) && MovingLookup.IsComponentEnabled(entity);
        bool firing = false;

        if (volley.Participating != 0 && CombatLookup.HasComponent(member.Formation))
        {
            FormationCombat combat = CombatLookup[member.Formation];
            if (volley.VolleyId == combat.VolleyId && combat.Phase == VolleyPhase.Firing)
                firing = true;
        }

        bool reloading = combatState.Reloading != 0 &&
                         combatState.ReloadTimer > 0f &&
                         combatState.FireTimer <= 0f;
        bool combatPlaying = firing;
        int target = moving ? WalkClip : firing ? FireClip : reloading ? ReloadClip : IdleClip;

        float rate = (firing || reloading) ? 1f : (moving ? animation.WalkRate : animation.IdleRate);

        Advance(ref animation.FromTime, clips[animation.FromClip], DeltaTime * rate);
        Advance(ref animation.ToTime, clips[animation.ToClip], DeltaTime * rate);

        if (animation.ToClip != target)
        {
            animation.FromClip = animation.ToClip;
            animation.FromTime = animation.ToTime;
            animation.ToClip = (ushort)target;

            if (combatPlaying)
            {
                // Volleys snap every participant to frame 0 so the whole rank fires and reloads in
                // lockstep, even while soldiers still carry different idle phases.
                animation.ToTime = 0f;
                animation.Blend = 1f;
            }
            else
            {
                // Fade away from whatever is currently on screen and start the new clip at this
                // soldier's own phase so legs never line up across the formation. The reload clip
                // follows the remaining reload timer so a freshly loaded man starts reloading at
                // the right frame instead of restarting.
                float phase = animation.Phase;
                if (target == ReloadClip && combatState.ReloadDuration > 0.01f)
                {
                    phase = math.saturate(1f - combatState.ReloadTimer / combatState.ReloadDuration);
                }

                animation.ToTime = clips[target].Length * phase;
                animation.Blend = 0f;
            }
        }
        else if (combatPlaying)
        {
            animation.Blend = 1f;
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

using Unity.Entities;
using Unity.Mathematics;

/// <summary>Ordered states of a line infantry firing opportunity.</summary>
public enum VolleyPhase : byte
{
    Ready = 0,
    Firing = 1
}

/// <summary>
/// Per-formation ranged combat state. The formation only decides when a firing opportunity occurs;
/// each soldier decides for himself whether he can take part, so reload progression is never reset
/// by casualties, reorganization or the rest of the rank.
/// </summary>
public struct FormationCombat : IComponentData
{
    public byte IsRanged;
    public Entity Enemy;

    /// <summary>Radius shown by the range indicator and used by every range test.</summary>
    public float FiringRange;

    /// <summary>Length of the Fire clip, so the animation and the timer cannot drift.</summary>
    public float FireDuration;

    /// <summary>Length of the Reloading clip.</summary>
    public float ReloadDuration;

    /// <summary>Seconds into the Fire phase at which shots are resolved.</summary>
    public float ReleaseTime;

    /// <summary>Probability (0..1) that a valid shot kills its target.</summary>
    public float Accuracy;

    public VolleyPhase Phase;
    public float PhaseTimer;

    /// <summary>Seconds left until the current volley's shots are released.</summary>
    public float ReleaseTimer;

    /// <summary>Set once per volley for <see cref="RangedDamageSystem"/> and cleared by it.</summary>
    public byte ReleasePending;

    /// <summary>Guards against resolving the same volley's shots more than once.</summary>
    public byte Released;

    /// <summary>Set while a battle placement is being planned, before soldiers start marching.</summary>
    public byte MovePending;

    /// <summary>Seconds MovePending has been set; a stale flag is cleared so it can never lock a formation.</summary>
    public float MovePendingTime;

    /// <summary>Set when the formation lost soldiers and its ranks still need to close up.</summary>
    public byte RosterDirty;

    /// <summary>Seconds left before the next firing opportunity may open.</summary>
    public float OpportunityTimer;

    /// <summary>Seconds left before the formation may reorganize after the last casualty.</summary>
    public float ReorganizeTimer;

    /// <summary>Monotonic id used to bind soldiers to the volley they were recruited for.</summary>
    public uint VolleyId;
}

/// <summary>
/// Per-soldier ranged combat readiness. The reload timer runs independently of formation movement
/// and casualties, so a soldier keeps his own Fire → Reload → Ready cycle regardless of what the
/// rest of the formation is doing.
/// </summary>
public struct SoldierCombatState : IComponentData
{
    /// <summary>Seconds left of the fire animation before the reload visibly starts.</summary>
    public float FireTimer;

    /// <summary>Seconds left until the soldier is loaded again.</summary>
    public float ReloadTimer;

    /// <summary>Total reload length needed to sync the reload clip to the remaining timer.</summary>
    public float ReloadDuration;

    public byte Reloading;

    /// <summary>Volley the soldier last joined, kept for diagnostics and tests.</summary>
    public uint LastVolleyId;
}

/// <summary>
/// Per-soldier volley participation. Targets are acquired before the Fire animation starts and are
/// retained for the whole volley.
/// </summary>
public struct SoldierVolleyMember : IComponentData
{
    public byte Participating;
    public Entity Target;
    public uint VolleyId;
}

/// <summary>
/// One dead soldier queued by <see cref="RangedDamageSystem"/> and consumed by
/// <see cref="CasualtyReinforcementSystem"/>.
/// </summary>
public struct CombatCasualty : IBufferElementData
{
    public Entity Formation;
    public Entity Soldier;
    public int SlotIndex;
    public int Row;
    public float3 SlotPosition;
    public uint VolleyId;
}

/// <summary>Global tuning for ranged combat, seeded once by the battlefield bootstrap.</summary>
public struct FormationCombatSettings : IComponentData
{
    public float FallbackFireDuration;
    public float FallbackReloadDuration;

    /// <summary>Fraction of the Fire clip at which shots resolve.</summary>
    public float ReleaseFraction;

    public float MuzzleHeight;
    public float TargetHeight;

    /// <summary>Approximate capsule radius used when other soldiers block line of fire.</summary>
    public float UnitBlockerRadius;

    public int ObstacleLayerMask;
    public byte LineOfSightEnabled;
    public byte UnitBlockingEnabled;

    /// <summary>
    /// Share of the reload duration between two formation firing opportunities. Smaller values let
    /// recently reloaded soldiers shoot sooner; 0 falls back to 0.35.
    /// </summary>
    public float VolleyOpportunityFraction;

    /// <summary>
    /// Deterministic ± spread applied to each soldier's reload so a rank does not reload in perfect
    /// lockstep. 0 falls back to 0.1.
    /// </summary>
    public float ReloadJitterFraction;

    /// <summary>Seconds a formation waits after a casualty before closing up; 0 falls back to 0.35.</summary>
    public float ReorganizeCooldown;

    /// <summary>How many columns a soldier may step sideways to fill a gap; 0 falls back to 2.</summary>
    public int ReorganizeMaxLateralSteps;

    /// <summary>How many ranks a soldier may advance to fill a gap; 0 falls back to 2.</summary>
    public int ReorganizeMaxRankAdvance;

    /// <summary>How many repair passes each reorganization runs; 0 falls back to 3.</summary>
    public int ReorganizeMaxPasses;

    /// <summary>Share of living soldiers allowed to shuffle sideways per reorganization; 0 falls back to 0.125.</summary>
    public float ReorganizeLateralShare;

    /// <summary>Longest world-space move a reorganizing soldier may receive; 0 falls back to 4.</summary>
    public float ReorganizeMaxMoveDistance;
}

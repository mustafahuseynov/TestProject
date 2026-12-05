using Unity.Entities;
using Unity.Mathematics;

/// <summary>
/// How a confirmed formation placement is executed. Deployment snaps soldiers into their slots;
/// Battle assigns the slots and lets the movement systems walk them there.
/// </summary>
public enum GameMode : byte
{
    Deployment = 0,
    Battle = 1
}

/// <summary>
/// The currently active placement behavior. Toggled at runtime, never changes formation data.
/// PlacementEpoch increases on every confirmed placement so a late async plan can detect that a
/// newer placement superseded it.
/// </summary>
public struct GameModeState : IComponentData
{
    public GameMode Mode;
    public uint PlacementEpoch;
}

/// <summary>
/// Per-soldier movement state. The path itself lives in the soldier's <see cref="PathWaypoint"/>
/// buffer; this component only stores the current steering target and progress counters.
/// </summary>
public struct SoldierMovement : IComponentData
{
    public float3 Target;
    public float3 NextWaypoint;
    public float Speed;
    public float StuckTime;
    public ushort WaypointIndex;

    /// <summary>Formation facing the soldier squares up to on the last leg of the march.</summary>
    public quaternion Facing;

    /// <summary>Seconds spent on the current move. Bounds soldiers that can never reach their slot.</summary>
    public float MoveTime;

    /// <summary>
    /// Arrival distance for this move; 0 falls back to the global setting. Compacting moves use a
    /// looser tolerance so converging men settle instead of hovering a few centimetres apart.
    /// </summary>
    public float ArriveTolerance;
}

/// <summary>Enableable so the movement system iterates only marching soldiers without structural changes.</summary>
public struct SoldierMoving : IComponentData, IEnableableComponent
{
}

/// <summary>One point along a soldier's precomputed path, from its current cell to its formation slot.</summary>
public struct PathWaypoint : IBufferElementData
{
    public float3 Position;
}

/// <summary>Link from a soldier to its highlight ring so the ring follows the soldier while marching.</summary>
public struct SoldierRingLink : IComponentData
{
    public Entity Ring;
}

/// <summary>
/// Written when a Battle-Mode placement is confirmed. The path assignment system consumes it and
/// fills every soldier's path; the shared slot buffer still holds the previewed positions.
/// </summary>
public struct BattleMoveRequest : IComponentData
{
    public Entity Formation;
    public int SlotCount;
    public quaternion Rotation;
    public int SlotsPerRow;
    public uint Generation;
    public uint PlacementEpoch;
}

/// <summary>Global tuning for Battle-Mode marching, seeded once by the bootstrap.</summary>
public struct FormationBattleSettings : IComponentData
{
    public float MoveSpeed;
    public float TurnSpeed;
    public float ArriveDistance;
    public float SeparationRadius;
    public float SeparationWeight;
    public float StuckTimeLimit;
    public float WaypointTolerance;
    public float FacingBlendDistance;

    /// <summary>
    /// Longest time a soldier may spend on one move. A stuck man is force-arrived so a single
    /// unreachable slot can never freeze the formation's firing.
    /// </summary>
    public float MoveTimeLimit;
}

/// <summary>Singleton handle to the baked navigation grid.</summary>
public struct NavigationGrid : IComponentData
{
    public BlobAssetReference<NavigationGridBlob> Blob;
}

/// <summary>
/// Immutable walkability/height grid baked from the scene colliders. Array fields must be read
/// through a reference to the blob (never copied) because BlobArray offsets are relative to their
/// own address.
/// </summary>
public struct NavigationGridBlob
{
    public float3 Origin;
    public float CellSize;
    public int Width;
    public int Height;
    public BlobArray<byte> Walkable;
    public BlobArray<float> Heights;
}

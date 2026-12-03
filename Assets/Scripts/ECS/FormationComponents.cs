using Unity.Entities;
using Unity.Mathematics;

/// <summary>Marks an entity as a soldier managed by the formation systems.</summary>
public struct SoldierTag : IComponentData
{
}

/// <summary>Upright capsule footprint used for click picking. Pivot sits at the soldier's feet.</summary>
public struct SoldierVisualData : IComponentData
{
    public float Radius;
    public float Height;
}

/// <summary>Formation membership plus the preview slot the soldier currently occupies.</summary>
public struct FormationMember : IComponentData
{
    public Entity Formation;
    public int SlotIndex;

    /// <summary>Row (rank) the soldier holds. Assignments preserve it whenever the new formation allows it.</summary>
    public int Row;
}

/// <summary>Per-formation data shared by selection and placement.</summary>
public struct FormationData : IComponentData
{
    public int Index;
    public int SoldierCount;
    public float4 BaseColor;
}

/// <summary>Enableable so selecting a formation never causes a structural change.</summary>
public struct FormationSelected : IComponentData, IEnableableComponent
{
}

/// <summary>Ground ring drawn under a soldier while its formation is selected.</summary>
public struct FormationRingTag : IComponentData
{
    public Entity Formation;
    public int SlotIndex;
    public Entity Soldier;
}

/// <summary>The single formation that is currently selected, if any.</summary>
public struct FormationSelectionState : IComponentData
{
    public Entity Selected;
}

/// <summary>Written by the selection controller, consumed once by the selection system.</summary>
public struct FormationSelectionInput : IComponentData
{
    public float3 RayOrigin;
    public float3 RayDirection;
    public byte HasClick;
}

/// <summary>Colors applied to soldiers and rings when the selection changes.</summary>
public struct FormationVisualStyle : IComponentData
{
    public float4 SelectedColor;
    public float4 RingColor;
}

/// <summary>Preview slots handed from the drag controller to the placement system.</summary>
public struct FormationPlacementRequest : IComponentData
{
    public Entity Formation;
    public int SlotCount;

    /// <summary>Direction every soldier of the formation faces after the placement.</summary>
    public quaternion Rotation;

    /// <summary>Slots in a full row of the preview, used to recover each slot's rank from its index.</summary>
    public int SlotsPerRow;
}

public struct FormationPlacementSlot : IBufferElementData
{
    public float3 Position;
}

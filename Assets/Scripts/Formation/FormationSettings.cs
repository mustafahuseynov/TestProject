using System;
using UnityEngine;
using UnityEngine.Serialization;

/// <summary>
/// Configuration for formation slot layout. Values are intentionally inspector-editable
/// so the fixed prototype parameters can be tuned later without touching layout code.
/// </summary>
[Serializable]
public class FormationSettings
{
    [Header("Formation")]
    [Tooltip("Total number of slots to place.")]
    [Min(1)] public int totalSlots = 200;

    [Tooltip("Maximum number of slots allowed in a single row.")]
    [Min(1)] public int maxSlotsPerRow = 100;

    [Tooltip("Smallest allowed formation width in world units. Shorter drags are clamped to this width.")]
    [Min(0.01f)] public float minRowWidth = 6f;

    [FormerlySerializedAs("minSlotSpacing")]
    [Tooltip("Fixed world-space distance between neighbouring slots. The drag distance changes how many slots fit per row, not the spacing.")]
    [Min(0.01f)] public float slotSpacing = 1f;

    [Tooltip("Maximum drag width used to size the formation. At default spacing this equals (maxSlotsPerRow - 1) * slotSpacing.")]
    [Min(0.01f)] public float maxFormationWidth = 99f;

    [Tooltip("Rows produced at maximum drag. Shorter drags create additional rows beyond this value.")]
    [Min(1)] public int maxRows = 2;

    [Tooltip("Reverse the row stacking direction: rows extend toward the camera instead of away from it.")]
    public bool flipVertical = true;

    [Header("Stationing")]
    [Tooltip("Maximum distance, in world units, each soldier may drift from its slot once it is actually stationed. The drag preview keeps exact slot positions.")]
    [Min(0f)] public float stationPositionJitter = 0.3f;

    public void Validate()
    {
        totalSlots = Mathf.Max(1, totalSlots);
        maxSlotsPerRow = Mathf.Max(1, maxSlotsPerRow);
        minRowWidth = Mathf.Max(0.01f, minRowWidth);
        slotSpacing = Mathf.Max(0.01f, slotSpacing);
        maxFormationWidth = Mathf.Max(minRowWidth, maxFormationWidth);
        maxRows = Mathf.Max(1, maxRows);
        stationPositionJitter = Mathf.Max(0f, stationPositionJitter);
    }
}

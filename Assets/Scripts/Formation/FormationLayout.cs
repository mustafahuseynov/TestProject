using System.Collections.Generic;
using UnityEngine;

public readonly struct FormationLayoutResult
{
    public readonly float Width;
    public readonly int SlotsPerRow;
    public readonly int RowCount;
    public readonly float SlotSpacing;
    public readonly float Depth;

    public FormationLayoutResult(float width, int slotsPerRow, int rowCount, float slotSpacing)
    {
        Width = width;
        SlotsPerRow = slotsPerRow;
        RowCount = rowCount;
        SlotSpacing = slotSpacing;
        Depth = rowCount > 1 ? (rowCount - 1) * slotSpacing : 0f;
    }
}

/// <summary>
/// Pure formation math. It never touches rendering and writes into a caller-owned list
/// so repeated layout updates during a drag do not allocate.
/// </summary>
public static class FormationLayout
{
    /// <summary>
    /// True when the drag is wide enough to place a formation at or above its minimum row width.
    /// </summary>
    public static bool CanPreview(FormationSettings settings, float dragDistance)
    {
        return settings != null && dragDistance >= Mathf.Max(0.01f, settings.minRowWidth);
    }

    public static FormationLayoutResult Calculate(
        FormationSettings settings,
        Vector3 anchor,
        Vector3 rowDirection,
        Vector3 stackSide,
        float dragDistance,
        List<Vector3> results,
        int slotCountOverride = 0)
    {
        if (results == null)
            throw new System.ArgumentNullException(nameof(results));

        results.Clear();
        if (settings == null)
            return default;

        Vector3 rowAxis = Vector3.ProjectOnPlane(rowDirection, Vector3.up);
        if (rowAxis.sqrMagnitude < 1e-6f)
            rowAxis = Vector3.right;
        else
            rowAxis.Normalize();

        Vector3 stackAxis = Vector3.Cross(Vector3.up, rowAxis);
        if (Vector3.Dot(stackAxis, stackSide) < 0f)
            stackAxis = -stackAxis;

        float minRowWidth = Mathf.Max(0.01f, settings.minRowWidth);
        float spacing = Mathf.Max(0.01f, settings.slotSpacing);
        float maxDragWidth = Mathf.Max(minRowWidth, settings.maxFormationWidth);
        int totalSlots = Mathf.Max(1, slotCountOverride > 0 ? slotCountOverride : settings.totalSlots);
        int maxSlotsPerRow = Mathf.Max(1, settings.maxSlotsPerRow);

        float dragWidth = Mathf.Clamp(dragDistance, minRowWidth, maxDragWidth);
        int slotsPerRow = Mathf.Clamp(
            Mathf.FloorToInt((dragWidth + 1e-4f) / spacing) + 1,
            1,
            maxSlotsPerRow);
        int rowCount = Mathf.CeilToInt((float)totalSlots / slotsPerRow);
        float rowWidth = (slotsPerRow - 1) * spacing;

        int remaining = totalSlots;
        for (int row = 0; row < rowCount && remaining > 0; row++)
        {
            int slotCount = Mathf.Min(slotsPerRow, remaining);
            float rowSpan = (slotCount - 1) * spacing;

            // Full rows define the formation width; a partial final row is centered inside it.
            float centeringOffset = (rowWidth - rowSpan) * 0.5f;
            Vector3 rowStart = anchor + stackAxis * (row * spacing);

            for (int slot = 0; slot < slotCount; slot++)
            {
                results.Add(rowStart + rowAxis * (centeringOffset + slot * spacing));
            }

            remaining -= slotCount;
        }

        return new FormationLayoutResult(rowWidth, slotsPerRow, rowCount, spacing);
    }
}

using System.Collections.Generic;
using Unity.Entities;
using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// Starts a formation preview when the right mouse button is pressed on the referenced plain
/// GameObject, follows the drag direction, and hands the previewed slots to the ECS formation
/// placement system when the button is released.
/// </summary>
[DisallowMultipleComponent]
[RequireComponent(typeof(FormationPreviewRenderer))]
public class FormationPlacementController : MonoBehaviour
{
    [Header("References")]
    [Tooltip("Plain GameObject that is right-clicked to start the drag. Hits on its collider provide the floor height for the formation. Defaults to this object.")]
    [SerializeField] private GameObject formationTarget;

    [Tooltip("Camera used for mouse raycasts. Defaults to Camera.main.")]
    [SerializeField] private Camera targetCamera;

    [Header("Interaction")]
    [Tooltip("Layers used to detect the initial right-click and the floor point under the cursor.")]
    [SerializeField] private LayerMask interactionLayers = ~0;

    [Tooltip("Maximum raycast distance for the initial right-click.")]
    [Min(0.01f)]
    [SerializeField] private float maxRayDistance = 500f;

    [Tooltip("Click tolerance around a target that has neither colliders nor renderers.")]
    [Min(0.01f)]
    [SerializeField] private float pressPickRadius = 1f;

    [Header("Formation")]
    [SerializeField] private FormationSettings settings = new FormationSettings();

    [Header("Facing")]
    [Tooltip("Degrees the facing rotates per mouse-wheel notch while drawing.")]
    [Min(1f)]
    [SerializeField] private float facingSnapDegrees = 15f;

    [Tooltip("Degrees per second the facing rotates while Q or E is held.")]
    [Min(1f)]
    [SerializeField] private float facingRotateSpeed = 90f;

    [Tooltip("Gap between the front row and the base of the facing arrow, in slot spacings.")]
    [Min(0f)]
    [SerializeField] private float facingArrowGap = 0.9f;

    private readonly List<Vector3> slotPositions = new List<Vector3>(256);
    private FormationPreviewRenderer previewRenderer;
    private Plane dragPlane;
    private Vector3 pressPoint;
    private Quaternion previewRotation = Quaternion.identity;
    private Quaternion previewFacing = Quaternion.identity;
    private float facingOffsetDegrees;
    private int layoutSlotsPerRow = 1;
    private Entity selectedFormation = Entity.Null;
    private int selectedSoldierCount;
    private int placementSeed;
    private bool isDragging;
    private bool hasPreview;

    /// <summary>True while the player is drawing a formation preview with the right mouse button.</summary>
    public bool IsDragging => isDragging;

    private void Awake()
    {
        previewRenderer = GetComponent<FormationPreviewRenderer>();
        settings ??= new FormationSettings();
        settings.Validate();
        ReserveSlotBuffer();

        if (targetCamera == null)
            targetCamera = Camera.main;
    }

    private void OnValidate()
    {
        if (settings == null)
            settings = new FormationSettings();

        settings.Validate();

        if (previewRenderer == null)
            previewRenderer = GetComponent<FormationPreviewRenderer>();
    }

    private void Update()
    {
        Mouse mouse = Mouse.current;
        if (mouse == null)
        {
            StopDragging();
            return;
        }

        if (isDragging)
        {
            if (mouse.rightButton.wasReleasedThisFrame)
            {
                EndDrag();
                return;
            }

            if (!mouse.rightButton.isPressed)
            {
                StopDragging();
                return;
            }

            UpdateFacingInput(mouse);
            UpdateDrag(mouse.position.ReadValue());
            return;
        }

        if (mouse.rightButton.wasPressedThisFrame)
            TryBeginDrag(mouse.position.ReadValue());
    }

    private void OnDisable()
    {
        StopDragging();
    }

    private void OnDestroy()
    {
        StopDragging();
    }

    private void TryBeginDrag(Vector2 screenPosition)
    {
        Camera camera = ResolveCamera();
        GameObject target = ResolveTarget();
        if (camera == null || target == null)
            return;

        // The preview belongs to a selected formation: it shows the slots its soldiers will occupy.
        if (!TryGetSelectedFormation(out Entity formation, out int soldierCount))
            return;

        Ray ray = camera.ScreenPointToRay(screenPosition);
        if (!TryGetGroundPoint(ray, target, out Vector3 groundPoint))
            return;

        dragPlane = new Plane(Vector3.up, groundPoint);
        pressPoint = groundPoint;
        selectedFormation = formation;
        selectedSoldierCount = soldierCount;
        facingOffsetDegrees = 0f;
        isDragging = true;
        hasPreview = false;

        ReserveSlotBuffer(soldierCount);

        // The preview stays hidden until the drag reaches the formation's minimum row width.
        if (previewRenderer != null)
            previewRenderer.Hide();
    }

    private void UpdateDrag(Vector2 screenPosition)
    {
        Camera camera = ResolveCamera();
        if (camera == null)
        {
            StopDragging();
            return;
        }

        Ray ray = camera.ScreenPointToRay(screenPosition);
        if (!dragPlane.Raycast(ray, out float enter))
        {
            StopDragging();
            return;
        }

        Vector3 currentPoint = ray.GetPoint(enter);
        UpdateLayout(currentPoint - pressPoint);
    }

    /// <summary>
    /// Rotates the facing arrow with the mouse wheel (discrete steps) or by holding Q / E. The
    /// camera zoom is suppressed while dragging so the wheel is free for the facing.
    /// </summary>
    private void UpdateFacingInput(Mouse mouse)
    {
        float scroll = mouse.scroll.ReadValue().y;
        if (!Mathf.Approximately(scroll, 0f))
            facingOffsetDegrees += Mathf.Sign(scroll) * facingSnapDegrees;

        Keyboard keyboard = Keyboard.current;
        if (keyboard != null)
        {
            float direction = 0f;
            if (keyboard.qKey.isPressed) direction -= 1f;
            if (keyboard.eKey.isPressed) direction += 1f;

            if (direction != 0f)
                facingOffsetDegrees += direction * facingRotateSpeed * Time.deltaTime;
        }

        facingOffsetDegrees = Mathf.Repeat(facingOffsetDegrees, 360f);
    }

    private void UpdateLayout(Vector3 dragVector)
    {
        if (previewRenderer == null)
            return;

        Vector3 horizontalDrag = Vector3.ProjectOnPlane(dragVector, Vector3.up);
        float dragDistance = horizontalDrag.magnitude;

        // Don't preview a formation narrower than its minimum row width.
        if (!FormationLayout.CanPreview(settings, dragDistance))
        {
            hasPreview = false;
            previewRenderer.Hide();
            return;
        }

        Vector3 rowDirection = horizontalDrag / dragDistance;
        Vector3 stackSide = GetStackSide();

        if (settings.flipVertical)
            stackSide = -stackSide;

        FormationLayoutResult layout = FormationLayout.Calculate(
            settings,
            pressPoint,
            rowDirection,
            stackSide,
            dragDistance,
            slotPositions,
            selectedSoldierCount);

        layoutSlotsPerRow = Mathf.Max(1, layout.SlotsPerRow);
        previewRotation = Quaternion.LookRotation(rowDirection, Vector3.up);

        // Rows stack away from the front of the formation, so "forward" is the opposite direction.
        // That points the unit away from the player's camera by default.
        Vector3 forward = Vector3.ProjectOnPlane(-stackSide, Vector3.up);
        forward = forward.sqrMagnitude > 1e-6f ? forward.normalized : Vector3.forward;
        forward = Quaternion.AngleAxis(facingOffsetDegrees, Vector3.up) * forward;

        previewFacing = Quaternion.LookRotation(forward, Vector3.up);

        previewRenderer.SetLayout(slotPositions);
        previewRenderer.SetDirection(
            GetFrontRowCenter() + forward * (settings.slotSpacing * facingArrowGap),
            previewFacing);
        previewRenderer.SetVisible(true);
        hasPreview = true;
    }

    private Vector3 GetFrontRowCenter()
    {
        int count = slotPositions.Count;
        if (count == 0)
            return pressPoint;

        int rowSlots = Mathf.Clamp(layoutSlotsPerRow, 1, count);
        Vector3 sum = Vector3.zero;
        for (int i = 0; i < rowSlots; i++)
            sum += slotPositions[i];

        return sum / rowSlots;
    }

    private void EndDrag()
    {
        if (hasPreview)
            SubmitPlacement();

        StopDragging();
    }

    private void StopDragging()
    {
        isDragging = false;
        hasPreview = false;
        selectedFormation = Entity.Null;
        selectedSoldierCount = 0;

        if (previewRenderer != null)
            previewRenderer.Hide();
    }

    /// <summary>
    /// Hands the previewed slots to the ECS so the placement system can move every soldier of the
    /// selected formation into its slot.
    /// </summary>
    private void SubmitPlacement()
    {
        if (selectedFormation == Entity.Null || slotPositions.Count == 0)
            return;

        World world = World.DefaultGameObjectInjectionWorld;
        if (world == null || !world.IsCreated)
            return;

        EntityManager entityManager = world.EntityManager;
        using (EntityQuery query = entityManager.CreateEntityQuery(
                   ComponentType.ReadWrite<FormationPlacementRequest>(),
                   ComponentType.ReadWrite<FormationPlacementSlot>()))
        {
            if (query.IsEmptyIgnoreFilter)
                return;

            Entity globals = query.GetSingletonEntity();
            DynamicBuffer<FormationPlacementSlot> buffer = entityManager.GetBuffer<FormationPlacementSlot>(globals);
            int slotCount = Mathf.Min(slotPositions.Count, selectedSoldierCount);
            buffer.ResizeUninitialized(slotCount);

            // Stationed soldiers drift slightly from their exact slot; the preview list stays clean.
            // A fresh seed per submission re-rolls the scatter while keeping it fixed until the next placement.
            uint seed = unchecked((uint)++placementSeed);
            float jitter = settings != null ? settings.stationPositionJitter : 0f;

            for (int i = 0; i < slotCount; i++)
            {
                buffer[i] = new FormationPlacementSlot
                {
                    Position = FormationImperfection.Scatter(
                        slotPositions[i], previewRotation, jitter, FormationImperfection.Hash(seed, i))
                };
            }

            entityManager.SetComponentData(globals, new FormationPlacementRequest
            {
                Formation = selectedFormation,
                SlotCount = slotCount,
                Rotation = previewFacing,
                SlotsPerRow = layoutSlotsPerRow
            });
        }
    }

    private void ReserveSlotBuffer(int slotCount = 0)
    {
        int capacity = Mathf.Max(slotCount, settings != null ? settings.totalSlots : 0);
        if (slotPositions.Capacity < capacity)
            slotPositions.Capacity = capacity;
    }

    /// <summary>
    /// Resolves the floor point under the press. The collider hit is preferred so slots use the real
    /// floor height; targets without colliders fall back to the target plane.
    /// </summary>
    private bool TryGetGroundPoint(Ray ray, GameObject target, out Vector3 groundPoint)
    {
        Transform targetTransform = target.transform;
        groundPoint = Vector3.zero;

        if (Physics.Raycast(ray, out RaycastHit hit, maxRayDistance, interactionLayers, QueryTriggerInteraction.Ignore))
        {
            if (hit.transform != targetTransform && !hit.transform.IsChildOf(targetTransform))
                return false;

            groundPoint = hit.point;
            return true;
        }

        if (HasColliders(targetTransform))
            return false;

        var plane = new Plane(Vector3.up, targetTransform.position);
        if (!plane.Raycast(ray, out float enter))
            return false;

        Vector3 planePoint = ray.GetPoint(enter);
        if (!RayIntersectsRendererBounds(ray, targetTransform) &&
            Vector3.Distance(planePoint, targetTransform.position) > pressPickRadius)
            return false;

        groundPoint = planePoint;
        return true;
    }

    /// <summary>Reads the formation the selection system has marked as selected.</summary>
    private static bool TryGetSelectedFormation(out Entity formation, out int soldierCount)
    {
        formation = Entity.Null;
        soldierCount = 0;

        World world = World.DefaultGameObjectInjectionWorld;
        if (world == null || !world.IsCreated)
            return false;

        EntityManager entityManager = world.EntityManager;
        using (EntityQuery query = entityManager.CreateEntityQuery(ComponentType.ReadOnly<FormationSelectionState>()))
        {
            if (query.IsEmptyIgnoreFilter)
                return false;

            Entity selected = entityManager.GetComponentData<FormationSelectionState>(query.GetSingletonEntity()).Selected;
            if (selected == Entity.Null || !entityManager.Exists(selected) ||
                !entityManager.HasComponent<FormationData>(selected))
                return false;

            formation = selected;
            soldierCount = entityManager.GetComponentData<FormationData>(selected).SoldierCount;
            return soldierCount > 0;
        }
    }

    private static bool HasColliders(Transform target)
    {
        Collider[] colliders = target.GetComponentsInChildren<Collider>(true);
        return colliders.Length > 0;
    }

    private static bool RayIntersectsRendererBounds(Ray ray, Transform target)
    {
        Renderer[] renderers = target.GetComponentsInChildren<Renderer>(true);
        for (int i = 0; i < renderers.Length; i++)
        {
            if (renderers[i].bounds.IntersectRay(ray))
                return true;
        }

        return false;
    }

    private Vector3 GetStackSide()
    {
        Camera camera = ResolveCamera();
        if (camera != null)
        {
            Vector3 forward = Vector3.ProjectOnPlane(camera.transform.forward, Vector3.up);
            if (forward.sqrMagnitude > 0.001f)
                return forward;

            Vector3 up = Vector3.ProjectOnPlane(camera.transform.up, Vector3.up);
            if (up.sqrMagnitude > 0.001f)
                return up;
        }

        return Vector3.forward;
    }

    private Camera ResolveCamera()
    {
        if (targetCamera == null)
            targetCamera = Camera.main;

        return targetCamera;
    }

    private GameObject ResolveTarget()
    {
        return formationTarget != null ? formationTarget : gameObject;
    }
}

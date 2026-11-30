using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// Starts a formation preview when the right mouse button is pressed on the referenced
/// plain GameObject, follows the drag direction, and hides the preview on release.
/// </summary>
[DisallowMultipleComponent]
[RequireComponent(typeof(FormationPreviewRenderer))]
public class FormationPlacementController : MonoBehaviour
{
    [Header("References")]
    [Tooltip("Plain GameObject that is right-clicked to start the drag and used as the formation anchor. Defaults to this object.")]
    [SerializeField] private GameObject formationTarget;

    [Tooltip("Camera used for mouse raycasts. Defaults to Camera.main.")]
    [SerializeField] private Camera targetCamera;

    [Header("Interaction")]
    [Tooltip("Layers used to detect the initial right-click on the target.")]
    [SerializeField] private LayerMask interactionLayers = ~0;

    [Tooltip("Maximum raycast distance for the initial right-click.")]
    [Min(0.01f)]
    [SerializeField] private float maxRayDistance = 500f;

    [Tooltip("Click tolerance around a target that has neither colliders nor renderers.")]
    [Min(0.01f)]
    [SerializeField] private float pressPickRadius = 1f;

    [Header("Formation")]
    [SerializeField] private FormationSettings settings = new FormationSettings();

    private readonly List<Vector3> slotPositions = new List<Vector3>(256);
    private FormationPreviewRenderer previewRenderer;
    private Plane dragPlane;
    private Vector3 pressPoint;
    private bool isDragging;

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
            if (mouse.rightButton.wasReleasedThisFrame || !mouse.rightButton.isPressed)
            {
                StopDragging();
                return;
            }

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

        Ray ray = camera.ScreenPointToRay(screenPosition);
        dragPlane = new Plane(Vector3.up, target.transform.position);

        if (!dragPlane.Raycast(ray, out float enter))
            return;

        Vector3 planePoint = ray.GetPoint(enter);
        if (!IsPressOnTarget(ray, planePoint, target))
            return;

        ReserveSlotBuffer();
        pressPoint = planePoint;
        isDragging = true;

        if (previewRenderer != null)
            previewRenderer.SetVisible(true);

        UpdateLayout(Vector3.zero);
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

    private void UpdateLayout(Vector3 dragVector)
    {
        Vector3 horizontalDrag = Vector3.ProjectOnPlane(dragVector, Vector3.up);
        float dragDistance = horizontalDrag.magnitude;
        Vector3 rowDirection = dragDistance > 0.001f ? horizontalDrag : GetFallbackRowDirection();
        Vector3 stackSide = GetStackSide();

        if (settings.flipVertical)
            stackSide = -stackSide;

        FormationLayout.Calculate(
            settings,
            pressPoint,
            rowDirection,
            stackSide,
            dragDistance,
            slotPositions);

        if (previewRenderer != null)
            previewRenderer.SetLayout(slotPositions);
    }

    private void StopDragging()
    {
        isDragging = false;

        if (previewRenderer != null)
            previewRenderer.Hide();
    }

    private void ReserveSlotBuffer()
    {
        int slotCount = settings != null ? settings.totalSlots : 0;
        if (slotPositions.Capacity < slotCount)
            slotPositions.Capacity = slotCount;
    }

    private bool IsPressOnTarget(Ray ray, Vector3 planePoint, GameObject target)
    {
        Transform targetTransform = target.transform;

        if (HasColliders(targetTransform))
        {
            if (!Physics.Raycast(ray, out RaycastHit hit, maxRayDistance, interactionLayers, QueryTriggerInteraction.Ignore))
                return false;

            return hit.transform == targetTransform || hit.transform.IsChildOf(targetTransform);
        }

        if (RayIntersectsRendererBounds(ray, targetTransform))
            return true;

        return Vector3.Distance(planePoint, targetTransform.position) <= pressPickRadius;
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

    private Vector3 GetFallbackRowDirection()
    {
        GameObject target = ResolveTarget();
        if (target != null)
        {
            Vector3 right = Vector3.ProjectOnPlane(target.transform.right, Vector3.up);
            if (right.sqrMagnitude > 0.001f)
                return right;

            Vector3 forward = Vector3.ProjectOnPlane(target.transform.forward, Vector3.up);
            if (forward.sqrMagnitude > 0.001f)
                return forward;
        }

        Camera camera = ResolveCamera();
        if (camera != null)
        {
            Vector3 right = Vector3.ProjectOnPlane(camera.transform.right, Vector3.up);
            if (right.sqrMagnitude > 0.001f)
                return right;
        }

        return Vector3.right;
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

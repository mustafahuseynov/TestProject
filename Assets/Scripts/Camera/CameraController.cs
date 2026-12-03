
using UnityEngine;
using UnityEngine.InputSystem;

public class CameraController : MonoBehaviour
{
    [Header("Movement")]
    [SerializeField] private float minMoveSpeed = 8f;
    [SerializeField] private float maxMoveSpeed = 35f;
    [SerializeField] private float movementSmoothTime = 0.15f;

    [Header("Zoom")]
    [SerializeField] private float zoomSpeed = 10f;
    [SerializeField] private float zoomSmoothTime = 0.15f;
    [SerializeField] private float minHeight = 5f;
    [SerializeField] private float maxHeight = 40f;

    [Header("Rotation")]
    [SerializeField] private float rotationSpeed = 0.2f;

    [Header("References")]
    [Tooltip("Formation placement controller that takes over the mouse wheel while a formation is being drawn. Defaults to this object's controller.")]
    [SerializeField] private FormationPlacementController formationPlacement;

    private Vector3 movementVelocity;
    private Vector3 zoomVelocity;

    private float targetHeight;

    private void Awake()
    {
        if (formationPlacement == null)
            formationPlacement = GetComponent<FormationPlacementController>();
    }

    private void Start()
    {
        targetHeight = transform.position.y;
    }

    private void Update()
    {
        HandleMovement();
        HandleZoom();
        HandleRotation();
    }

    private void HandleMovement()
    {
        if (Keyboard.current == null)
            return;

        Vector2 input = Vector2.zero;

        if (Keyboard.current.wKey.isPressed) input.y += 1f;
        if (Keyboard.current.sKey.isPressed) input.y -= 1f;
        if (Keyboard.current.dKey.isPressed) input.x += 1f;
        if (Keyboard.current.aKey.isPressed) input.x -= 1f;

        input = input.normalized;

        // Calculate movement speed based on camera height.
        float heightPercent = Mathf.InverseLerp(
            minHeight,
            maxHeight,
            transform.position.y
        );

        float currentMoveSpeed = Mathf.Lerp(
            minMoveSpeed,
            maxMoveSpeed,
            heightPercent
        );

        // Get horizontal camera directions.
        Vector3 forward = transform.forward;
        Vector3 right = transform.right;

        forward.y = 0f;
        right.y = 0f;

        forward.Normalize();
        right.Normalize();

        Vector3 movementDirection = forward * input.y + right * input.x;

        Vector3 targetPosition = transform.position +
                                 movementDirection * currentMoveSpeed * Time.deltaTime;

        targetPosition.y = transform.position.y;

        Vector3 currentPosition = transform.position;

        currentPosition.x = Mathf.SmoothDamp(
            currentPosition.x,
            targetPosition.x,
            ref movementVelocity.x,
            movementSmoothTime
        );

        currentPosition.z = Mathf.SmoothDamp(
            currentPosition.z,
            targetPosition.z,
            ref movementVelocity.z,
            movementSmoothTime
        );

        transform.position = currentPosition;
    }

    private void HandleZoom()
    {
        if (Mouse.current == null)
            return;

        // The wheel rotates the facing while a formation is being drawn, so leave the zoom alone.
        if (formationPlacement != null && formationPlacement.IsDragging)
            return;

        float scroll = Mouse.current.scroll.ReadValue().y;

        if (!Mathf.Approximately(scroll, 0f))
        {
            targetHeight -= Mathf.Sign(scroll) * zoomSpeed;
            targetHeight = Mathf.Clamp(targetHeight, minHeight, maxHeight);
        }

        Vector3 position = transform.position;

        position.y = Mathf.SmoothDamp(
            position.y,
            targetHeight,
            ref zoomVelocity.y,
            zoomSmoothTime
        );

        transform.position = position;
    }

    private void HandleRotation()
    {
        if (Mouse.current == null ||
            !Mouse.current.middleButton.isPressed)
            return;

        Vector2 mouseDelta = Mouse.current.delta.ReadValue();

        float yaw = mouseDelta.x * rotationSpeed;
        float pitch = -mouseDelta.y * rotationSpeed;

        transform.Rotate(Vector3.up, yaw, Space.World);
        transform.Rotate(Vector3.right, pitch, Space.Self);
    }
}

using Unity.Entities;
using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// Left-click selection input. The ray is handed to <see cref="FormationSelectionSystem"/>, which
/// picks soldier entities; clicking nothing deselects, clicking another formation switches to it.
/// </summary>
[DisallowMultipleComponent]
public class FormationSelectionController : MonoBehaviour
{
    [Header("References")]
    [Tooltip("Camera used to build the selection ray. Defaults to Camera.main.")]
    [SerializeField] private Camera targetCamera;

    [Tooltip("Placement controller whose drag suppresses clicks. Defaults to this object's formation placement controller.")]
    [SerializeField] private FormationPlacementController placementController;

    private void Awake()
    {
        if (targetCamera == null)
            targetCamera = Camera.main;

        if (placementController == null)
            placementController = GetComponent<FormationPlacementController>();
    }

    private void Update()
    {
        Mouse mouse = Mouse.current;
        if (mouse == null || !mouse.leftButton.wasPressedThisFrame)
            return;

        // The right-button drag owns the cursor while a formation preview is being drawn.
        if (placementController != null && placementController.IsDragging)
            return;

        Camera camera = targetCamera != null ? targetCamera : Camera.main;
        if (camera == null)
            return;

        World world = World.DefaultGameObjectInjectionWorld;
        if (world == null || !world.IsCreated)
            return;

        EntityManager entityManager = world.EntityManager;
        using (EntityQuery query = entityManager.CreateEntityQuery(ComponentType.ReadWrite<FormationSelectionInput>()))
        {
            if (query.IsEmptyIgnoreFilter)
                return;

            Ray ray = camera.ScreenPointToRay(mouse.position.ReadValue());
            entityManager.SetComponentData(query.GetSingletonEntity(), new FormationSelectionInput
            {
                RayOrigin = ray.origin,
                RayDirection = ray.direction,
                HasClick = 1
            });
        }
    }
}

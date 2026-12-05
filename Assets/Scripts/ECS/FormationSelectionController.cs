using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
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

    [Tooltip("Preview renderer used to draw the selected formation's firing range. Defaults to this object's renderer.")]
    [SerializeField] private FormationPreviewRenderer previewRenderer;

    private World cachedWorld;
    private EntityQuery selectionQuery;
    private EntityQuery soldierQuery;
    private bool queriesCreated;

    private void Awake()
    {
        if (targetCamera == null)
            targetCamera = Camera.main;

        if (placementController == null)
            placementController = GetComponent<FormationPlacementController>();

        if (previewRenderer == null)
            previewRenderer = GetComponent<FormationPreviewRenderer>();
    }

    private void LateUpdate()
    {
        UpdateRangeIndicator();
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

    /// <summary>
    /// Keeps the firing-range circle in sync with the current selection. Uses the same
    /// <see cref="FormationCombat.FiringRange"/> value as the volley system, so the drawing and the
    /// actual combat range can never diverge.
    /// </summary>
    private void UpdateRangeIndicator()
    {
        if (previewRenderer == null)
            previewRenderer = GetComponent<FormationPreviewRenderer>();

        if (previewRenderer == null)
            return;

        World world = World.DefaultGameObjectInjectionWorld;
        if (world == null || !world.IsCreated)
        {
            previewRenderer.HideRange();
            return;
        }

        EnsureQueries(world);
        if (selectionQuery.IsEmptyIgnoreFilter)
        {
            previewRenderer.HideRange();
            return;
        }

        EntityManager entityManager = world.EntityManager;
        Entity selected = entityManager
            .GetComponentData<FormationSelectionState>(selectionQuery.GetSingletonEntity())
            .Selected;

        if (selected == Entity.Null ||
            !entityManager.Exists(selected) ||
            !entityManager.HasComponent<FormationCombat>(selected))
        {
            previewRenderer.HideRange();
            return;
        }

        FormationCombat combat = entityManager.GetComponentData<FormationCombat>(selected);
        if (combat.IsRanged == 0 || combat.FiringRange <= 0.01f)
        {
            previewRenderer.HideRange();
            return;
        }

        using NativeArray<FormationMember> members = soldierQuery.ToComponentDataArray<FormationMember>(Allocator.Temp);
        using NativeArray<LocalTransform> transforms = soldierQuery.ToComponentDataArray<LocalTransform>(Allocator.Temp);

        if (!FormationCombatRules.TryComputeCenter(members, transforms, selected, out float3 center))
        {
            previewRenderer.HideRange();
            return;
        }

        previewRenderer.SetRange((Vector3)center, combat.FiringRange);
        previewRenderer.SetRangeVisible(true);
    }

    private void EnsureQueries(World world)
    {
        if (cachedWorld == world && queriesCreated)
            return;

        cachedWorld = world;
        queriesCreated = true;
        EntityManager entityManager = world.EntityManager;

        selectionQuery = entityManager.CreateEntityQuery(ComponentType.ReadOnly<FormationSelectionState>());
        soldierQuery = entityManager.CreateEntityQuery(
            ComponentType.ReadOnly<SoldierTag>(),
            ComponentType.ReadOnly<FormationMember>(),
            ComponentType.ReadOnly<LocalTransform>());
    }
}

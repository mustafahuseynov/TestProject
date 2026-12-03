using Unity.Entities;
using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// Debug control for switching placement behavior at runtime. Toggling only rewrites the
/// <see cref="GameModeState"/> singleton; formations, entities and slot assignments are untouched.
/// The active mode is shown in a small OnGUI overlay.
/// </summary>
[DisallowMultipleComponent]
public class GameModeController : MonoBehaviour
{
    [Tooltip("Key that toggles between Deployment and Battle mode.")]
    [SerializeField] private Key toggleKey = Key.Tab;

    [Header("Overlay")]
    [SerializeField] private Vector2 overlayOffset = new Vector2(10f, 10f);
    [SerializeField] private Vector2 overlaySize = new Vector2(380f, 54f);
    [SerializeField] private Vector2 statsSize = new Vector2(380f, 44f);

    private float smoothedFrameMs;
    private float statsRefreshTimer;
    private int soldierCount;
    private EntityQuery soldierCountQuery;
    private bool soldierQueryCreated;

    private void Update()
    {
        smoothedFrameMs = Mathf.Lerp(smoothedFrameMs, Time.unscaledDeltaTime * 1000f, 0.1f);
        statsRefreshTimer -= Time.unscaledDeltaTime;

        Keyboard keyboard = Keyboard.current;
        if (keyboard == null)
            return;

        if (keyboard[toggleKey].wasPressedThisFrame)
            ToggleMode();
    }

    private static void ToggleMode()
    {
        World world = World.DefaultGameObjectInjectionWorld;
        if (world == null || !world.IsCreated)
            return;

        EntityManager entityManager = world.EntityManager;
        using EntityQuery query = entityManager.CreateEntityQuery(ComponentType.ReadWrite<GameModeState>());
        if (query.IsEmptyIgnoreFilter)
            return;

        Entity entity = query.GetSingletonEntity();
        GameModeState state = entityManager.GetComponentData<GameModeState>(entity);
        state.Mode = state.Mode == GameMode.Deployment ? GameMode.Battle : GameMode.Deployment;
        entityManager.SetComponentData(entity, state);
    }

    private void OnGUI()
    {
        World world = World.DefaultGameObjectInjectionWorld;
        if (world == null || !world.IsCreated)
            return;

        EntityManager entityManager = world.EntityManager;
        using EntityQuery query = entityManager.CreateEntityQuery(ComponentType.ReadOnly<GameModeState>());
        if (query.IsEmptyIgnoreFilter)
            return;

        GameMode mode = entityManager.GetComponentData<GameModeState>(query.GetSingletonEntity()).Mode;
        string label = mode == GameMode.Battle
            ? "MODE: BATTLE\n[Tab] switch to Deployment  |  Right-drag a selected formation to march"
            : "MODE: DEPLOYMENT\n[Tab] switch to Battle  |  Right-drag a selected formation to place";

        GUI.Box(new Rect(overlayOffset.x, overlayOffset.y, overlaySize.x, overlaySize.y), label);
        RefreshCrowdStats(entityManager);
        GUI.Box(
            new Rect(overlayOffset.x, overlayOffset.y + overlaySize.y + 6f, statsSize.x, statsSize.y),
            $"SOLDIERS: {soldierCount}\nFRAME: {smoothedFrameMs:0.0} ms ({1000f / Mathf.Max(0.0001f, smoothedFrameMs):0} FPS)");
    }

    private void RefreshCrowdStats(EntityManager entityManager)
    {
        if (statsRefreshTimer > 0f)
            return;

        statsRefreshTimer = 0.5f;

        if (!soldierQueryCreated)
        {
            soldierCountQuery = entityManager.CreateEntityQuery(ComponentType.ReadOnly<SoldierTag>());
            soldierQueryCreated = true;
        }

        soldierCount = soldierCountQuery.CalculateEntityCount();
    }
}

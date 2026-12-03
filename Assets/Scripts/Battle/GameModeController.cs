using Unity.Entities;
using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// Debug control for switching placement behavior at runtime. Toggling only rewrites the
/// <see cref="GameModeState"/> singleton; formations, entities and slot assignments are untouched.
/// The overlay is allocation free: queries and labels are cached and only rebuilt when values change.
/// </summary>
[DisallowMultipleComponent]
public class GameModeController : MonoBehaviour
{
    [Tooltip("Key that toggles between Deployment and Battle mode.")]
    [SerializeField] private Key toggleKey = Key.Tab;

    [Header("Overlay")]
    [SerializeField] private Vector2 overlayOffset = new Vector2(10f, 10f);
    [SerializeField] private Vector2 overlaySize = new Vector2(380f, 54f);
    [SerializeField] private Vector2 statsSize = new Vector2(380f, 64f);

    private readonly FrameTiming[] frameTimings = new FrameTiming[1];

    private float smoothedFrameMs;
    private float statsRefreshTimer;
    private float mainThreadMs;
    private float gpuFrameMs;
    private int soldierCount;

    private World cachedWorld;
    private EntityQuery modeQuery;
    private EntityQuery soldierCountQuery;
    private bool queriesCreated;

    private GameMode cachedMode;
    private bool hasCachedMode;
    private string modeLabel;
    private string statsLabel;

    private void Update()
    {
        smoothedFrameMs = Mathf.Lerp(smoothedFrameMs, Time.unscaledDeltaTime * 1000f, 0.1f);
        statsRefreshTimer -= Time.unscaledDeltaTime;
        CaptureFrameTimings();

        Keyboard keyboard = Keyboard.current;
        if (keyboard == null)
            return;

        if (keyboard[toggleKey].wasPressedThisFrame)
            ToggleMode();
    }

    private void CaptureFrameTimings()
    {
        FrameTimingManager.CaptureFrameTimings();
        if (FrameTimingManager.GetLatestTimings(1, frameTimings) == 0)
            return;

        mainThreadMs = (float)frameTimings[0].cpuMainThreadFrameTime;
        gpuFrameMs = (float)frameTimings[0].gpuFrameTime;
    }

    private void ToggleMode()
    {
        World world = World.DefaultGameObjectInjectionWorld;
        if (world == null || !world.IsCreated)
            return;

        EnsureQueries(world);
        if (modeQuery.IsEmptyIgnoreFilter)
            return;

        EntityManager entityManager = world.EntityManager;
        Entity entity = modeQuery.GetSingletonEntity();
        GameModeState state = entityManager.GetComponentData<GameModeState>(entity);
        state.Mode = state.Mode == GameMode.Deployment ? GameMode.Battle : GameMode.Deployment;
        entityManager.SetComponentData(entity, state);
    }

    private void OnGUI()
    {
        World world = World.DefaultGameObjectInjectionWorld;
        if (world == null || !world.IsCreated)
            return;

        EnsureQueries(world);
        if (modeQuery.IsEmptyIgnoreFilter)
            return;

        GameMode mode = modeQuery.GetSingleton<GameModeState>().Mode;
        if (!hasCachedMode || mode != cachedMode)
        {
            hasCachedMode = true;
            cachedMode = mode;
            modeLabel = mode == GameMode.Battle
                ? "MODE: BATTLE\n[Tab] switch to Deployment  |  Right-drag to march  |  Wheel / Q / E to face"
                : "MODE: DEPLOYMENT\n[Tab] switch to Battle  |  Right-drag to place  |  Wheel / Q / E to face";
        }

        if (statsRefreshTimer <= 0f)
        {
            statsRefreshTimer = 0.5f;
            soldierCount = soldierCountQuery.CalculateEntityCount();
            statsLabel =
                $"SOLDIERS: {soldierCount}\n" +
                $"FRAME: {smoothedFrameMs:0.0} ms ({1000f / Mathf.Max(0.0001f, smoothedFrameMs):0} FPS)\n" +
                $"CPU MAIN: {mainThreadMs:0.0} ms   GPU: {gpuFrameMs:0.0} ms";
        }

        GUI.Box(new Rect(overlayOffset.x, overlayOffset.y, overlaySize.x, overlaySize.y), modeLabel ?? string.Empty);
        GUI.Box(
            new Rect(overlayOffset.x, overlayOffset.y + overlaySize.y + 6f, statsSize.x, statsSize.y),
            statsLabel ?? string.Empty);
    }

    private void EnsureQueries(World world)
    {
        if (cachedWorld == world && queriesCreated)
            return;

        cachedWorld = world;
        modeQuery = world.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<GameModeState>());
        soldierCountQuery = world.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<SoldierTag>());
        queriesCreated = true;
    }
}

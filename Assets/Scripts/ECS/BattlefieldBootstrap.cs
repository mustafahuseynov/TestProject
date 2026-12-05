using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Rendering;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// Builds the initial ECS battlefield: formations, soldier entities and their Entities Graphics
/// render components, plus the singleton entity the Mono side talks to. Everything the gameplay
/// systems use afterwards lives in the ECS world; this component only seeds it.
/// </summary>
[DefaultExecutionOrder(-100)]
[DisallowMultipleComponent]
public class BattlefieldBootstrap : MonoBehaviour
{
    [Header("Formations")]
    [Tooltip("Number of formations created at startup. At most 200 soldiers per formation.")]
    [SerializeField] private int formationCount = 2;

    [Tooltip("Soldiers per formation. Each soldier is one entity.")]
    [SerializeField] private int soldiersPerFormation = 200;

    [Tooltip("Soldiers per row in the initial grid layout. Also caps how the formation looks before it is re-placed.")]
    [SerializeField] private int soldiersPerRow = 20;

    [Tooltip("World-space distance between neighbouring soldiers in the initial layout.")]
    [SerializeField] private float slotSpacing = 1f;

    [Tooltip("Center of the first formation, on the floor.")]
    [SerializeField] private Vector3 firstFormationPosition = new Vector3(-2f, 0f, -8f);

    [Tooltip("Distance between formation centers along +Z.")]
    [SerializeField] private float formationDepthGap = 24f;

    [Tooltip("Formations per row. 1 keeps them in a single line along +Z.")]
    [Min(1)]
    [SerializeField] private int formationColumns = 1;

    [Tooltip("Distance between formation centers along +X when formations wrap into rows.")]
    [SerializeField] private float formationColumnGap = 18f;

    [Tooltip("Maximum distance, in world units, each soldier may drift from its spawn slot so the initial formation does not look machine-perfect.")]
    [Min(0f)]
    [SerializeField] private float stationPositionJitter = 0.3f;

    [Header("Soldier")]
    [Tooltip("Capsule radius used for the soldier mesh and for click picking.")]
    [SerializeField] private float soldierRadius = 0.35f;

    [Tooltip("Soldier height. The mesh pivot sits at the feet so the entity position is the floor contact point.")]
    [SerializeField] private float soldierHeight = 1.8f;

    [Header("Visuals")]
    [Tooltip("Per-formation body color. Repeats when there are more formations than colors.")]
    [SerializeField] private Color[] formationColors =
    {
        new Color(0.25f, 0.45f, 0.8f, 1f),
        new Color(0.75f, 0.32f, 0.28f, 1f)
    };

    [Tooltip("Body color used for the selected formation.")]
    [SerializeField] private Color selectedColor = new Color(1f, 0.78f, 0.25f, 1f);

    [Tooltip("Highlight ring color drawn under selected soldiers. Alpha controls its opacity when selected.")]
    [SerializeField] private Color ringColor = new Color(1f, 0.85f, 0.35f, 0.6f);

    [Header("Soldier Models")]
    [Tooltip("Optional baked soldier model library. When empty, soldiers render as procedural capsules.")]
    [SerializeField] private SoldierModelLibrary soldierModels;

    [Tooltip("Positive values push soldiers towards lower-detail LODs. 0 leaves the baked LOD curve untouched; 1 is one whole level coarser.")]
    [SerializeField] private float meshLodBias;

    [Tooltip("Debug: forces one mesh LOD level for every soldier (-1 = automatic).")]
    [SerializeField] private int forceMeshLod = -1;

    [Header("Battle Movement")]
    [Tooltip("Walking speed in meters per second while marching to a formation slot. Match this to the baked walk clip so feet do not slide.")]
    [Min(0.1f)]
    [SerializeField] private float battleMoveSpeed = 1.5f;

    [Tooltip("How quickly soldiers turn toward their travel direction.")]
    [Min(0.1f)]
    [SerializeField] private float battleTurnSpeed = 10f;

    [Tooltip("Distance at which a soldier is considered to have reached its slot.")]
    [Min(0.001f)]
    [SerializeField] private float battleArriveDistance = 0.05f;

    [Tooltip("Radius in which soldiers push away from one another while marching. Kept below the slot spacing so settled soldiers do not push.")]
    [Min(0.1f)]
    [SerializeField] private float battleSeparationRadius = 0.8f;

    [Tooltip("Strength of soldier-to-soldier separation steering.")]
    [Min(0f)]
    [SerializeField] private float battleSeparationWeight = 0.9f;

    [Tooltip("Seconds without progress before a soldier recalculates its path.")]
    [Min(0.1f)]
    [SerializeField] private float battleStuckTimeLimit = 0.75f;

    [Tooltip("Distance at which a path waypoint counts as visited.")]
    [Min(0.05f)]
    [SerializeField] private float battleWaypointTolerance = 0.35f;

    [Tooltip("Distance from the slot at which a soldier starts turning to the formation's facing, so the unit ends the march squared up.")]
    [Min(0f)]
    [SerializeField] private float battleFacingBlendDistance = 1.5f;

    [Tooltip("Longest time a soldier may spend walking to one slot. A man that still has not arrived is stopped so he can never freeze the formation's firing.")]
    [Min(1f)]
    [SerializeField] private float battleMoveTimeLimit = 10f;

    [Header("Ranged Combat")]
    [Tooltip("Radius of the firing circle drawn for a selected ranged formation and used by every range test.")]
    [Min(1f)]
    [SerializeField] private float firingRange = 35f;

    [Tooltip("Probability that a valid shot kills its target.")]
    [Range(0f, 1f)]
    [SerializeField] private float volleyAccuracy = 1f;

    [Tooltip("Fraction of the Fire clip at which the volley's shots are released.")]
    [Range(0.05f, 0.95f)]
    [SerializeField] private float releaseFraction = 0.35f;

    [Tooltip("Obstacle layers used by the line-of-fire raycast.")]
    [SerializeField] private LayerMask combatObstacleLayers = ~0;

    [Tooltip("When enabled, static colliders block line of fire.")]
    [SerializeField] private bool lineOfSightEnabled = true;

    [Tooltip("When enabled, other soldier capsules block line of fire.")]
    [SerializeField] private bool unitBlockingEnabled = true;

    [Tooltip("Fire animation duration used when the running model has no Fire clip.")]
    [Min(0.1f)]
    [SerializeField] private float fallbackFireDuration = 0.9f;

    [Tooltip("Reload animation duration used when the running model has no Reloading clip.")]
    [Min(0.1f)]
    [SerializeField] private float fallbackReloadDuration = 1.6f;

    [Tooltip("Height of the muzzle above the shooter's feet.")]
    [Min(0.1f)]
    [SerializeField] private float muzzleHeight = 1.25f;

    [Tooltip("Height of the aim point above the target's feet.")]
    [Min(0.1f)]
    [SerializeField] private float targetHeight = 1.1f;

    [Tooltip("Fraction of the reload duration between two formation firing opportunities. Lower values let recently reloaded soldiers shoot again sooner.")]
    [Range(0.05f, 1f)]
    [SerializeField] private float volleyOpportunityFraction = 0.35f;

    [Tooltip("Deterministic ± spread applied to each soldier's reload so a rank never reloads in perfect lockstep.")]
    [Range(0f, 0.4f)]
    [SerializeField] private float reloadJitterFraction = 0.1f;

    [Header("Formation Reorganization")]
    [Tooltip("Seconds a formation waits after a casualty before local redistribution runs.")]
    [Min(0f)]
    [SerializeField] private float reorganizeCooldown = 0.35f;

    [Tooltip("How many columns a soldier may step sideways to fill a gap.")]
    [Min(1)]
    [SerializeField] private int reorganizeMaxLateralSteps = 2;

    [Tooltip("How many ranks a soldier may advance to fill a gap.")]
    [Min(1)]
    [SerializeField] private int reorganizeMaxRankAdvance = 2;

    [Tooltip("How many repair passes each reorganization runs; bounds how far a gap can ripple.")]
    [Min(1)]
    [SerializeField] private int reorganizeMaxPasses = 3;

    [Tooltip("Share of the living formation allowed to shuffle sideways per reorganization.")]
    [Range(0.01f, 0.5f)]
    [SerializeField] private float reorganizeLateralShare = 0.125f;

    [Tooltip("Longest world-space move a reorganizing soldier may receive.")]
    [Min(0.1f)]
    [SerializeField] private float reorganizeMaxMoveDistance = 4f;

    private const float RingHeight = 0.02f;
    private const int PathCapacity = 256;
    private const int MaxSoldiersPerFormation = 200;

    private void Awake()
    {
        if (formationCount <= 0 || soldiersPerFormation <= 0 || soldiersPerRow <= 0)
            return;

        World world = World.DefaultGameObjectInjectionWorld;
        if (world == null || !world.IsCreated)
        {
            Debug.LogWarning("BattlefieldBootstrap could not find the default ECS world; no soldiers were created.");
            return;
        }

        EntityManager entityManager = world.EntityManager;
        if (HasGlobals(entityManager))
            return;

        soldierRadius = Mathf.Max(0.05f, soldierRadius);
        soldierHeight = Mathf.Max(soldierRadius * 2f, soldierHeight);
        slotSpacing = Mathf.Max(0.05f, slotSpacing);
        stationPositionJitter = Mathf.Max(0f, stationPositionJitter);
        soldiersPerFormation = Mathf.Clamp(soldiersPerFormation, 1, MaxSoldiersPerFormation);

        Mesh soldierMesh = CreateCapsuleMesh(soldierRadius / soldierHeight, 12, 6);
        Mesh ringMesh = CreateRingMesh(soldierRadius * 1.2f, soldierRadius * 1.45f, 40);
        Material bodyMaterial = CreateBodyMaterial();
        Material ringMaterial = CreateRingMaterial();
        if (bodyMaterial == null || ringMaterial == null)
            return;

        SoldierRenderSetup renderSetup = SoldierRenderBuilder.Build(
            soldierModels,
            soldierHeight,
            soldierRadius,
            soldierMesh,
            bodyMaterial,
            ringMesh,
            ringMaterial);

        RenderMeshArray renderMeshArray = renderSetup.RenderMeshArray;
        MaterialMeshInfo soldierMeshInfo = renderSetup.SoldierMeshInfo;
        MaterialMeshInfo ringMeshInfo = renderSetup.RingMeshInfo;
        var renderDescription = new RenderMeshDescription(
            ShadowCastingMode.On,
            receiveShadows: true,
            forceMeshLod: forceMeshLod,
            meshLodSelectionBias: meshLodBias);

        if (renderSetup.UsingModel)
            LogLodThresholds(soldierModels.Get(0));

        Entity globals = CreateGlobals(entityManager, renderSetup.UsingModel);

        SoldierClipElement[] clipSnapshot = null;
        SoldierAnimationClips clipTable = default;
        if (renderSetup.UsingModel)
        {
            SoldierAnimationSetup.BuildClipTable(entityManager, globals, soldierModels.Get(0));
            clipTable = entityManager.GetComponentData<SoldierAnimationClips>(globals);

            // Snapshot the clip table: the spawn loop performs structural changes, which invalidate
            // any buffer handle obtained here.
            DynamicBuffer<SoldierClipElement> clipBuffer = entityManager.GetBuffer<SoldierClipElement>(globals);
            clipSnapshot = new SoldierClipElement[clipBuffer.Length];
            for (int clipIndex = 0; clipIndex < clipBuffer.Length; clipIndex++)
                clipSnapshot[clipIndex] = clipBuffer[clipIndex];
        }

        var soldierComponentTypes = new List<ComponentType>
        {
            typeof(LocalTransform),
            typeof(SoldierTag),
            typeof(SoldierVisualData),
            typeof(FormationMember),
            typeof(SoldierMovement),
            typeof(SoldierMoving),
            typeof(SoldierRingLink),
            typeof(SoldierVolleyMember),
            typeof(SoldierCombatState),
            typeof(PathWaypoint),
            typeof(URPMaterialPropertyBaseColor)
        };

        if (renderSetup.UsingModel)
        {
            soldierComponentTypes.Add(typeof(SoldierAnimation));
            soldierComponentTypes.Add(typeof(VatClipA));
            soldierComponentTypes.Add(typeof(VatClipB));
            soldierComponentTypes.Add(typeof(VatTime));

            // Entities Graphics 6.6 writes MeshLodInfoComponent for meshes with LODs but never adds
            // it first; the internal type has to exist on the archetype or spawning throws.
            if (renderSetup.SoldierMeshLodCount > 1)
            {
                if (SoldierRenderBuilder.TryGetMeshLodInfoComponentType(out ComponentType meshLodInfoComponent))
                    soldierComponentTypes.Add(meshLodInfoComponent);
                else
                    Debug.LogError("Soldier mesh has LODs but MeshLodInfoComponent could not be resolved; soldier spawn will fail.");
            }
        }

        EntityArchetype soldierArchetype = entityManager.CreateArchetype(soldierComponentTypes.ToArray());

        EntityArchetype ringArchetype = entityManager.CreateArchetype(
            typeof(LocalTransform),
            typeof(FormationRingTag),
            typeof(URPMaterialPropertyBaseColor),
            typeof(DisableRendering));

        EntityArchetype formationArchetype = entityManager.CreateArchetype(
            typeof(FormationData),
            typeof(FormationCombat),
            typeof(FormationSelected),
            typeof(FormationSlot));

        float4 ringHiddenColor = new float4(ToFloat4(ringColor).xyz, 0f);
        int formationColumnCount = Mathf.Max(1, formationColumns);

        float fireDuration = ResolveClipLength(clipSnapshot, clipTable.FireClip, fallbackFireDuration);
        float reloadDuration = ResolveClipLength(clipSnapshot, clipTable.ReloadClip, fallbackReloadDuration);
        float releaseTime = Mathf.Clamp(fireDuration * releaseFraction, 0.01f, fireDuration - 0.01f);

        Entity[] formations = new Entity[formationCount];

        for (int formationIndex = 0; formationIndex < formationCount; formationIndex++)
        {
            float4 baseColor = ResolveFormationColor(formationIndex);
            quaternion formationRotation =
                formationCount == 2 && (formationIndex & 1) == 1
                    ? Quaternion.Euler(0f, 180f, 0f)
                    : Quaternion.identity;

            Entity formation = entityManager.CreateEntity(formationArchetype);
            formations[formationIndex] = formation;

            entityManager.SetComponentData(formation, new FormationData
            {
                Index = formationIndex,
                SoldierCount = soldiersPerFormation,
                BaseColor = baseColor,
                Facing = formationRotation,
                SlotsPerRow = Mathf.Max(1, soldiersPerRow),
                SlotCount = soldiersPerFormation
            });
            entityManager.SetComponentData(formation, new FormationCombat
            {
                IsRanged = 1,
                Enemy = Entity.Null,
                FiringRange = firingRange,
                FireDuration = fireDuration,
                ReloadDuration = reloadDuration,
                ReleaseTime = releaseTime,
                Accuracy = volleyAccuracy,
                Phase = VolleyPhase.Ready,
                PhaseTimer = 0f,
                ReleaseTimer = 0f,
                ReleasePending = 0,
                Released = 0,
                MovePending = 0,
                RosterDirty = 0,
                VolleyId = 0
            });
            entityManager.SetComponentEnabled<FormationSelected>(formation, false);

            var center = (float3)(firstFormationPosition + new Vector3(
                (formationIndex % formationColumnCount - (formationColumnCount - 1) * 0.5f) * formationColumnGap,
                0f,
                formationIndex / formationColumnCount * formationDepthGap));

            using (var soldiers = new NativeArray<Entity>(soldiersPerFormation, Allocator.Temp))
            using (var rings = new NativeArray<Entity>(soldiersPerFormation, Allocator.Temp))
            {
                entityManager.CreateEntity(soldierArchetype, soldiers);
                entityManager.CreateEntity(ringArchetype, rings);

                // The layout is written before the spawn loop because adding render components below
                // performs structural changes that invalidate a buffer handle.
                DynamicBuffer<FormationSlot> formationSlots = entityManager.GetBuffer<FormationSlot>(formation);
                formationSlots.ResizeUninitialized(soldiersPerFormation);

                for (int slot = 0; slot < soldiersPerFormation; slot++)
                    formationSlots[slot] = new FormationSlot { Position = GetStationedPosition(center, slot, formationIndex, formationRotation) };

                for (int slot = 0; slot < soldiersPerFormation; slot++)
                {
                    float3 position = GetStationedPosition(center, slot, formationIndex, formationRotation);

                    entityManager.SetComponentData(soldiers[slot], LocalTransform.FromPositionRotationScale(
                        position, formationRotation, renderSetup.VisualScale));
                    entityManager.SetComponentData(soldiers[slot], new SoldierVisualData
                    {
                        Radius = renderSetup.VisualRadius,
                        Height = renderSetup.VisualHeight
                    });
                    entityManager.SetComponentData(soldiers[slot], new FormationMember
                    {
                        Formation = formation,
                        SlotIndex = slot,
                        Row = GetInitialSlotRow(slot),
                        SlotPosition = position
                    });
                    entityManager.SetComponentData(soldiers[slot], new SoldierMovement
                    {
                        Target = position,
                        NextWaypoint = position,
                        Speed = battleMoveSpeed,
                        StuckTime = 0f,
                        WaypointIndex = 0,
                        Facing = formationRotation
                    });
                    entityManager.SetComponentData(soldiers[slot], new SoldierVolleyMember
                    {
                        Participating = 0,
                        Target = Entity.Null,
                        VolleyId = 0
                    });
                    entityManager.SetComponentData(soldiers[slot], new SoldierCombatState());
                    entityManager.SetComponentEnabled<SoldierMoving>(soldiers[slot], false);
                    entityManager.SetComponentData(soldiers[slot], new SoldierRingLink { Ring = rings[slot] });

                    if (renderSetup.UsingModel)
                    {
                        SoldierAnimationSetup.Initialize(
                            entityManager,
                            soldiers[slot],
                            clipTable,
                            clipSnapshot,
                            battleMoveSpeed,
                            (uint)(formationIndex * 73856093 + slot * 19349663 + 1));
                    }

                    // Reserve the path buffer once so confirming a battle placement never reallocates.
                    DynamicBuffer<PathWaypoint> path = entityManager.GetBuffer<PathWaypoint>(soldiers[slot]);
                    path.ResizeUninitialized(PathCapacity);
                    path.Clear();

                    entityManager.SetComponentData(soldiers[slot], new URPMaterialPropertyBaseColor { Value = baseColor });
                    RenderMeshUtility.AddComponents(
                        soldiers[slot], entityManager, renderDescription, renderMeshArray, soldierMeshInfo);

                    // Rings are independent entities so the soldier's uniform mesh scale cannot distort them.
                    entityManager.SetComponentData(rings[slot], LocalTransform.FromPositionRotationScale(
                        position, quaternion.identity, 1f));
                    entityManager.SetComponentData(rings[slot], new FormationRingTag
                    {
                        Formation = formation,
                        SlotIndex = slot,
                        Soldier = soldiers[slot]
                    });
                    entityManager.SetComponentData(rings[slot], new URPMaterialPropertyBaseColor { Value = ringHiddenColor });
                    RenderMeshUtility.AddComponents(
                        rings[slot], entityManager, renderDescription, renderMeshArray, ringMeshInfo);
                }
            }
        }

        // Pair formations into opposing sides. With the two-formation setup this makes each the
        // other's enemy; larger counts pair around a ring so every formation has a valid target.
        if (formations.Length > 1)
        {
            for (int i = 0; i < formations.Length; i++)
            {
                FormationCombat combat = entityManager.GetComponentData<FormationCombat>(formations[i]);
                combat.Enemy = formations[(i + 1) % formations.Length];
                entityManager.SetComponentData(formations[i], combat);
            }
        }
    }

    private static float ResolveClipLength(SoldierClipElement[] clips, int index, float fallback)
    {
        if (clips == null || index < 0 || index >= clips.Length)
            return Mathf.Max(0.1f, fallback);

        float length = clips[index].Length;
        return length > 0.01f ? length : Mathf.Max(0.1f, fallback);
    }

    private static bool HasGlobals(EntityManager entityManager)
    {
        using (EntityQuery query = entityManager.CreateEntityQuery(ComponentType.ReadOnly<FormationSelectionState>()))
        {
            return !query.IsEmptyIgnoreFilter;
        }
    }

    /// <summary>
    /// Prints the camera distances where each mesh LOD takes over, so the LOD behaviour is visible
    /// instead of having to be guessed. The baked curve is screen-relative (resolution independent),
    /// so these distances are for the current camera's field of view.
    /// </summary>
    private void LogLodThresholds(SoldierModelSet model)
    {
        Mesh mesh = model != null ? model.Mesh : null;
        if (mesh == null || mesh.lodCount <= 1)
            return;

        Camera camera = Camera.main;
        float pixelHeight = camera != null ? camera.pixelHeight : Screen.height;
        float fieldOfView = camera != null && !camera.orthographic ? camera.fieldOfView : 60f;
        float threshold = Mathf.Max(1e-4f, QualitySettings.meshLodThreshold);
        float constant = threshold * 2f * Mathf.Tan(fieldOfView * 0.5f * Mathf.Deg2Rad) / Mathf.Max(1f, pixelHeight);
        float diagonal = Mathf.Max(1e-3f, mesh.bounds.size.magnitude);
        Mesh.LodSelectionCurve curve = mesh.lodSelectionCurve;

        var report = new System.Text.StringBuilder();
        for (int level = 1; level < mesh.lodCount; level++)
        {
            float exponent = (level - curve.lodBias - meshLodBias) / Mathf.Max(1e-4f, curve.lodSlope);
            float distance = diagonal / constant * Mathf.Pow(2f, exponent);
            report.Append($"LOD{level} from {distance:0.#}m  ");
        }

        Debug.Log(
            $"[Soldiers] {mesh.lodCount} LODs, curve slope {curve.lodSlope:0.###}/bias {curve.lodBias:0.###}, " +
            $"bias {meshLodBias:0.##} at {pixelHeight:0}p / {fieldOfView:0.#}°: {report}");
    }

    private Entity CreateGlobals(EntityManager entityManager, bool animated)
    {
        var componentTypes = new List<ComponentType>
        {
            typeof(FormationSelectionState),
            typeof(FormationSelectionInput),
            typeof(FormationVisualStyle),
            typeof(FormationPlacementRequest),
            typeof(FormationPlacementSlot),
            typeof(GameModeState),
            typeof(BattleMoveRequest),
            typeof(FormationBattleSettings),
            typeof(FormationCombatSettings),
            typeof(CombatCasualty)
        };

        if (animated)
        {
            componentTypes.Add(typeof(SoldierAnimationClips));
            componentTypes.Add(typeof(SoldierClipElement));
        }

        EntityArchetype globalsArchetype = entityManager.CreateArchetype(componentTypes.ToArray());

        Entity globals = entityManager.CreateEntity(globalsArchetype);
        entityManager.SetComponentData(globals, new FormationVisualStyle
        {
            SelectedColor = ToFloat4(selectedColor),
            RingColor = ToFloat4(ringColor)
        });

        entityManager.SetComponentData(globals, new GameModeState { Mode = GameMode.Deployment });
        entityManager.SetComponentData(globals, new BattleMoveRequest
        {
            Formation = Entity.Null,
            SlotCount = 0,
            Rotation = quaternion.identity,
            SlotsPerRow = 0,
            Generation = 0
        });
        entityManager.SetComponentData(globals, new FormationBattleSettings
        {
            MoveSpeed = battleMoveSpeed,
            TurnSpeed = battleTurnSpeed,
            ArriveDistance = battleArriveDistance,
            SeparationRadius = battleSeparationRadius,
            SeparationWeight = battleSeparationWeight,
            StuckTimeLimit = battleStuckTimeLimit,
            WaypointTolerance = battleWaypointTolerance,
            FacingBlendDistance = battleFacingBlendDistance,
            MoveTimeLimit = battleMoveTimeLimit
        });
        entityManager.SetComponentData(globals, new FormationCombatSettings
        {
            FallbackFireDuration = fallbackFireDuration,
            FallbackReloadDuration = fallbackReloadDuration,
            ReleaseFraction = releaseFraction,
            MuzzleHeight = muzzleHeight,
            TargetHeight = targetHeight,
            UnitBlockerRadius = soldierRadius,
            ObstacleLayerMask = combatObstacleLayers,
            LineOfSightEnabled = (byte)(lineOfSightEnabled ? 1 : 0),
            UnitBlockingEnabled = (byte)(unitBlockingEnabled ? 1 : 0),
            VolleyOpportunityFraction = volleyOpportunityFraction,
            ReloadJitterFraction = reloadJitterFraction,
            ReorganizeCooldown = reorganizeCooldown,
            ReorganizeMaxLateralSteps = reorganizeMaxLateralSteps,
            ReorganizeMaxRankAdvance = reorganizeMaxRankAdvance,
            ReorganizeMaxPasses = reorganizeMaxPasses,
            ReorganizeLateralShare = reorganizeLateralShare,
            ReorganizeMaxMoveDistance = reorganizeMaxMoveDistance
        });

        // Reserve the preview buffer once so placing a formation never reallocates.
        entityManager.GetBuffer<FormationPlacementSlot>(globals).ResizeUninitialized(soldiersPerFormation);

        // Reserve the casualty queue as well; volleys append without reallocating.
        DynamicBuffer<CombatCasualty> casualties = entityManager.GetBuffer<CombatCasualty>(globals);
        casualties.ResizeUninitialized(soldiersPerFormation);
        casualties.Clear();

        return globals;
    }

    /// <summary>
    /// Slot position including the stationing scatter. Deterministic, so the stored layout and the
    /// spawned transform always match.
    /// </summary>
    private float3 GetStationedPosition(float3 center, int slot, int formationIndex, quaternion rotation)
    {
        float3 position = GetInitialSlotPosition(center, slot, rotation);
        return (float3)FormationImperfection.Scatter(
            (Vector3)position,
            rotation,
            stationPositionJitter,
            FormationImperfection.Hash((uint)(formationIndex + 1), slot));
    }

    private float3 GetInitialSlotPosition(float3 center, int slot, quaternion rotation)
    {
        int perRow = Mathf.Max(1, soldiersPerRow);
        int rowCount = Mathf.CeilToInt((float)soldiersPerFormation / perRow);
        int row = GetInitialSlotRow(slot);
        int column = slot % perRow;
        int soldiersInRow = Mathf.Min(perRow, soldiersPerFormation - row * perRow);

        float fullWidth = (perRow - 1) * slotSpacing;
        float rowWidth = (soldiersInRow - 1) * slotSpacing;
        float depth = (rowCount - 1) * slotSpacing;

        float x = -fullWidth * 0.5f + (fullWidth - rowWidth) * 0.5f + column * slotSpacing;

        // Row 0 is the front rank, so it sits on the +Z side before the formation rotation.
        float z = depth * 0.5f - row * slotSpacing;

        return center + math.mul(rotation, new float3(x, 0f, z));
    }

    /// <summary>Row the initial grid places the soldier in; it seeds rank preservation.</summary>
    private int GetInitialSlotRow(int slot)
    {
        return slot / Mathf.Max(1, soldiersPerRow);
    }

    private float4 ResolveFormationColor(int formationIndex)
    {
        if (formationColors == null || formationColors.Length == 0)
            return new float4(0.6f, 0.6f, 0.6f, 1f);

        return ToFloat4(formationColors[formationIndex % formationColors.Length]);
    }

    private static float4 ToFloat4(Color color)
    {
        Color linear = color.linear;
        return new float4(linear.r, linear.g, linear.b, linear.a);
    }

    private static Material CreateBodyMaterial()
    {
        Shader shader = ResolveShader(
            "Universal Render Pipeline/Lit",
            "Universal Render Pipeline/Simple Lit",
            "Standard");
        if (shader == null)
            return null;

        var material = new Material(shader)
        {
            name = "Soldier Body (Runtime)",
            hideFlags = HideFlags.HideAndDontSave
        };

        SetBaseColor(material, Color.white);
        return material;
    }

    private static Material CreateRingMaterial()
    {
        Shader shader = ResolveShader(
            "Universal Render Pipeline/Unlit",
            "Unlit/Color");
        if (shader == null)
            return null;

        var material = new Material(shader)
        {
            name = "Soldier Ring (Runtime)",
            hideFlags = HideFlags.HideAndDontSave
        };

        SetBaseColor(material, Color.white);
        MakeTransparent(material);
        return material;
    }

    private static Shader ResolveShader(params string[] names)
    {
        for (int i = 0; i < names.Length; i++)
        {
            Shader shader = Shader.Find(names[i]);
            if (shader != null)
                return shader;
        }

        Debug.LogWarning("BattlefieldBootstrap could not find a shader for " + string.Join(", ", names));
        return null;
    }

    private static void SetBaseColor(Material material, Color color)
    {
        if (material.HasProperty("_BaseColor"))
            material.SetColor("_BaseColor", color);
        else if (material.HasProperty("_Color"))
            material.SetColor("_Color", color);
    }

    private static void MakeTransparent(Material material)
    {
        if (!material.HasProperty("_Surface"))
            return;

        material.SetFloat("_Surface", 1f);
        if (material.HasProperty("_Blend"))
            material.SetFloat("_Blend", 0f);
        material.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
        material.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
        material.SetFloat("_ZWrite", 0f);
        material.DisableKeyword("_SURFACE_TYPE_OPAQUE");
        material.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
        material.renderQueue = (int)RenderQueue.Transparent;
    }

    /// <summary>
    /// Capsule with its pivot at the feet and a total height of 1, so a uniform LocalTransform scale
    /// gives the soldier its height. The radius is passed in the same normalized units.
    /// </summary>
    private static Mesh CreateCapsuleMesh(float radius, int segments, int hemisphereRings)
    {
        const float height = 1f;
        radius = Mathf.Clamp(radius, 0.001f, height * 0.499f);
        segments = Mathf.Max(3, segments);
        hemisphereRings = Mathf.Max(2, hemisphereRings);

        float cylinderTop = height - radius;
        var profiles = new List<Vector2>(hemisphereRings * 2 + 1);

        for (int i = 0; i <= hemisphereRings; i++)
        {
            float phi = -0.5f * Mathf.PI + 0.5f * Mathf.PI * (i / (float)hemisphereRings);
            profiles.Add(new Vector2(radius + radius * Mathf.Sin(phi), radius * Mathf.Cos(phi)));
        }

        if (cylinderTop > radius + 1e-4f)
            profiles.Add(new Vector2(cylinderTop, radius));

        for (int i = 1; i <= hemisphereRings; i++)
        {
            float phi = 0.5f * Mathf.PI * (i / (float)hemisphereRings);
            profiles.Add(new Vector2(cylinderTop + radius * Mathf.Sin(phi), radius * Mathf.Cos(phi)));
        }

        var vertices = new List<Vector3>();
        var normals = new List<Vector3>();
        var triangles = new List<int>();
        var ringStart = new int[profiles.Count];
        var ringIsPole = new bool[profiles.Count];

        for (int ring = 0; ring < profiles.Count; ring++)
        {
            float y = profiles[ring].x;
            float ringRadius = profiles[ring].y;
            ringStart[ring] = vertices.Count;
            ringIsPole[ring] = ringRadius <= 1e-5f;

            float3 sphereCenter = new float3(0f, y < radius ? radius : (y > cylinderTop ? cylinderTop : y), 0f);

            if (ringIsPole[ring])
            {
                vertices.Add(new Vector3(0f, y, 0f));
                normals.Add(new Vector3(0f, y < 0.5f ? -1f : 1f, 0f));
                continue;
            }

            for (int i = 0; i < segments; i++)
            {
                float angle = 2f * Mathf.PI * (i / (float)segments);
                var vertex = new Vector3(Mathf.Cos(angle) * ringRadius, y, Mathf.Sin(angle) * ringRadius);
                vertices.Add(vertex);

                Vector3 normal = y > radius + 1e-5f && y < cylinderTop - 1e-5f
                    ? new Vector3(vertex.x, 0f, vertex.z).normalized
                    : (Vector3)math.normalize((float3)vertex - sphereCenter);
                normals.Add(normal.normalized);
            }
        }

        for (int ring = 0; ring < profiles.Count - 1; ring++)
        {
            int lowerStart = ringStart[ring];
            int upperStart = ringStart[ring + 1];
            bool lowerPole = ringIsPole[ring];
            bool upperPole = ringIsPole[ring + 1];

            for (int i = 0; i < segments; i++)
            {
                int next = (i + 1) % segments;

                if (lowerPole)
                {
                    triangles.Add(lowerStart);
                    triangles.Add(upperStart + i);
                    triangles.Add(upperStart + next);
                }
                else if (upperPole)
                {
                    triangles.Add(lowerStart + i);
                    triangles.Add(upperStart);
                    triangles.Add(lowerStart + next);
                }
                else
                {
                    int lowerCurrent = lowerStart + i;
                    int lowerNext = lowerStart + next;
                    int upperCurrent = upperStart + i;
                    int upperNext = upperStart + next;

                    triangles.Add(lowerCurrent);
                    triangles.Add(upperCurrent);
                    triangles.Add(lowerNext);
                    triangles.Add(lowerNext);
                    triangles.Add(upperCurrent);
                    triangles.Add(upperNext);
                }
            }
        }

        var mesh = new Mesh
        {
            name = "Soldier Capsule (Runtime)",
            hideFlags = HideFlags.HideAndDontSave
        };
        mesh.SetVertices(vertices);
        mesh.SetNormals(normals);
        mesh.SetTriangles(triangles, 0);
        mesh.RecalculateBounds();
        return mesh;
    }

    private static Mesh CreateRingMesh(float innerRadius, float outerRadius, int segments)
    {
        segments = Mathf.Max(3, segments);
        innerRadius = Mathf.Max(0.01f, innerRadius);
        outerRadius = Mathf.Max(innerRadius + 0.01f, outerRadius);

        var vertices = new Vector3[segments * 2];
        var normals = new Vector3[vertices.Length];
        var triangles = new int[segments * 6];

        for (int i = 0; i < segments; i++)
        {
            float angle = 2f * Mathf.PI * (i / (float)segments);
            float cos = Mathf.Cos(angle);
            float sin = Mathf.Sin(angle);

            vertices[i * 2] = new Vector3(cos * innerRadius, RingHeight, sin * innerRadius);
            vertices[i * 2 + 1] = new Vector3(cos * outerRadius, RingHeight, sin * outerRadius);
            normals[i * 2] = Vector3.up;
            normals[i * 2 + 1] = Vector3.up;
        }

        int triangleIndex = 0;
        for (int i = 0; i < segments; i++)
        {
            int next = (i + 1) % segments;
            int innerCurrent = i * 2;
            int outerCurrent = i * 2 + 1;
            int innerNext = next * 2;
            int outerNext = next * 2 + 1;

            triangles[triangleIndex++] = innerCurrent;
            triangles[triangleIndex++] = innerNext;
            triangles[triangleIndex++] = outerNext;
            triangles[triangleIndex++] = innerCurrent;
            triangles[triangleIndex++] = outerNext;
            triangles[triangleIndex++] = outerCurrent;
        }

        var mesh = new Mesh
        {
            name = "Soldier Ring (Runtime)",
            hideFlags = HideFlags.HideAndDontSave
        };
        mesh.vertices = vertices;
        mesh.normals = normals;
        mesh.triangles = triangles;
        mesh.RecalculateBounds();
        return mesh;
    }
}

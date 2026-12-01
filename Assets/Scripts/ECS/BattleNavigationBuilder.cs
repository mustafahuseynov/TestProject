using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

/// <summary>
/// Bakes the static environment into a walkability/height grid once at startup and publishes it as
/// an ECS blob singleton. Raised colliders (the cube platform, the capsule pillar) become blocked
/// cells; the floor plane provides the walkable height. Nothing here runs per frame.
/// </summary>
[DisallowMultipleComponent]
public class BattleNavigationBuilder : MonoBehaviour
{
    [Header("Grid")]
    [Tooltip("World XZ center of the baked area.")]
    [SerializeField] private Vector2 navigationCenter = new Vector2(0f, 10f);

    [Tooltip("World XZ size of the baked area in meters.")]
    [SerializeField] private Vector2 navigationSize = new Vector2(160f, 160f);

    [Tooltip("Grid resolution in meters. Smaller is more precise but bakes more cells.")]
    [Min(0.25f)]
    [SerializeField] private float cellSize = 1f;

    [Header("Obstacles")]
    [Tooltip("Height above the floor where a soldier-sized sphere is tested for obstacle overlap.")]
    [Min(0.1f)]
    [SerializeField] private float obstacleProbeHeight = 0.5f;

    [Tooltip("Footprint radius used to inflate obstacles so soldiers keep clearance.")]
    [Min(0.05f)]
    [SerializeField] private float soldierRadius = 0.35f;

    [Tooltip("Layers probed for floor height and obstacles.")]
    [SerializeField] private LayerMask obstacleLayers = ~0;

    private BlobAssetReference<NavigationGridBlob> blob;

    private void Start()
    {
        BuildGrid();
    }

    private void OnDestroy()
    {
        if (blob.IsCreated)
            blob.Dispose();

        blob = default;
    }

    private void BuildGrid()
    {
        World world = World.DefaultGameObjectInjectionWorld;
        if (world == null || !world.IsCreated)
        {
            Debug.LogWarning("BattleNavigationBuilder could not find the default ECS world; navigation is disabled.");
            return;
        }

        float cell = Mathf.Max(0.25f, cellSize);
        float radius = Mathf.Max(0.05f, soldierRadius);
        float probeHeight = Mathf.Max(radius + 0.05f, obstacleProbeHeight);
        int width = Mathf.Max(1, Mathf.CeilToInt(navigationSize.x / cell));
        int height = Mathf.Max(1, Mathf.CeilToInt(navigationSize.y / cell));
        int cellCount = width * height;

        float originX = navigationCenter.x - width * cell * 0.5f;
        float originZ = navigationCenter.y - height * cell * 0.5f;
        float floorY = transform.position.y;

        var builder = new BlobBuilder(Allocator.Temp);
        ref NavigationGridBlob root = ref builder.ConstructRoot<NavigationGridBlob>();
        root.Origin = new float3(originX, floorY, originZ);
        root.CellSize = cell;
        root.Width = width;
        root.Height = height;

        BlobBuilderArray<byte> walkable = builder.Allocate(ref root.Walkable, cellCount);
        BlobBuilderArray<float> heights = builder.Allocate(ref root.Heights, cellCount);

        const float rayStartHeight = 100f;
        const float rayLength = 200f;

        for (int z = 0; z < height; z++)
        {
            for (int x = 0; x < width; x++)
            {
                float centerX = originX + (x + 0.5f) * cell;
                float centerZ = originZ + (z + 0.5f) * cell;
                int index = z * width + x;

                var probe = new Vector3(centerX, floorY + probeHeight, centerZ);
                bool blocked = Physics.CheckSphere(
                    probe, radius, obstacleLayers, QueryTriggerInteraction.Ignore);

                var rayOrigin = new Vector3(centerX, floorY + rayStartHeight, centerZ);
                bool hasGround = Physics.Raycast(
                    rayOrigin, Vector3.down, out RaycastHit hit, rayLength, obstacleLayers,
                    QueryTriggerInteraction.Ignore);

                walkable[index] = (!blocked && hasGround) ? (byte)1 : (byte)0;
                heights[index] = hasGround ? hit.point.y : floorY;
            }
        }

        var created = builder.CreateBlobAssetReference<NavigationGridBlob>(Allocator.Persistent);
        builder.Dispose();

        if (blob.IsCreated)
            blob.Dispose();

        blob = created;
        Publish(created, world.EntityManager);
    }

    private static void Publish(BlobAssetReference<NavigationGridBlob> gridBlob, EntityManager entityManager)
    {
        using EntityQuery query = entityManager.CreateEntityQuery(ComponentType.ReadWrite<NavigationGrid>());
        Entity entity = query.IsEmptyIgnoreFilter
            ? entityManager.CreateEntity(typeof(NavigationGrid))
            : query.GetSingletonEntity();

        entityManager.SetComponentData(entity, new NavigationGrid { Blob = gridBlob });
    }
}

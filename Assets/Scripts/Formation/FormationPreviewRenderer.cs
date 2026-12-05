using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// Draws the formation slot preview and its facing arrow with instanced draw calls. Positions are
/// copied into reused matrices, so dragging does not create GameObjects or allocate every frame.
/// </summary>
[DisallowMultipleComponent]
public class FormationPreviewRenderer : MonoBehaviour
{
    [Header("Preview")]
    [Tooltip("Optional material for the preview discs. A URP Unlit material is created at runtime when empty.")]
    [SerializeField] private Material previewMaterial;

    [Tooltip("Tint used when no preview material is assigned.")]
    [SerializeField] private Color previewColor = new Color(0.2f, 0.75f, 1f, 0.65f);

    [Tooltip("Diameter of each preview circle in world units.")]
    [Min(0.01f)]
    [SerializeField] private float markerDiameter = 0.8f;

    [Tooltip("Tint of the facing arrow drawn at the front of the preview.")]
    [SerializeField] private Color directionColor = new Color(1f, 0.86f, 0.3f, 0.9f);

    [Tooltip("Length of the facing arrow in world units.")]
    [Min(0.1f)]
    [SerializeField] private float directionArrowLength = 3f;

    [Tooltip("Width of the facing arrow in world units.")]
    [Min(0.01f)]
    [SerializeField] private float directionArrowWidth = 1f;

    [Tooltip("Small lift above the formation plane to avoid z-fighting.")]
    [SerializeField] private float surfaceOffset = 0.02f;

    [Header("Firing Range")]
    [Tooltip("Translucent fill color of the selected formation's firing range.")]
    [SerializeField] private Color rangeFillColor = new Color(1f, 0.42f, 0.2f, 0.07f);

    [Tooltip("Outline color of the selected formation's firing range.")]
    [SerializeField] private Color rangeRingColor = new Color(1f, 0.55f, 0.25f, 0.7f);

    private const int DiscSegments = 32;
    private const int MaxInstancesPerBatch = 1023;

    private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");
    private static readonly int ColorId = Shader.PropertyToID("_Color");
    private static readonly int SurfaceId = Shader.PropertyToID("_Surface");
    private static readonly int BlendId = Shader.PropertyToID("_Blend");
    private static readonly int SrcBlendId = Shader.PropertyToID("_SrcBlend");
    private static readonly int DstBlendId = Shader.PropertyToID("_DstBlend");
    private static readonly int ZWriteId = Shader.PropertyToID("_ZWrite");

    private Matrix4x4[] matrices;
    private Matrix4x4[] batchMatrices;
    private readonly Matrix4x4[] arrowMatrices = new Matrix4x4[1];
    private readonly Matrix4x4[] rangeFillMatrix = new Matrix4x4[1];
    private readonly Matrix4x4[] rangeRingMatrix = new Matrix4x4[1];
    private Mesh discMesh;
    private Mesh arrowMesh;
    private Mesh rangeRingMesh;
    private Material activeMaterial;
    private Material directionMaterial;
    private Material rangeFillMaterial;
    private Material rangeRingMaterial;
    private int instanceCount;
    private bool hasDirection;
    private bool isVisible;
    private bool hasRange;
    private Vector3 rangeCenter;
    private float rangeRadius;

    public void SetLayout(IReadOnlyList<Vector3> slotPositions)
    {
        int count = slotPositions != null ? slotPositions.Count : 0;
        EnsureMatrixCapacity(count);

        Vector3 offset = Vector3.up * surfaceOffset;
        Vector3 scale = Vector3.one * markerDiameter;

        for (int i = 0; i < count; i++)
        {
            matrices[i] = Matrix4x4.TRS(slotPositions[i] + offset, Quaternion.identity, scale);
        }

        instanceCount = count;
    }

    /// <summary>
    /// Places the facing arrow at the front of the preview. The arrow keeps the formation's facing
    /// independent of the slot footprint.
    /// </summary>
    public void SetDirection(Vector3 origin, Quaternion rotation)
    {
        arrowMatrices[0] = Matrix4x4.TRS(
            origin + Vector3.up * surfaceOffset,
            rotation,
            new Vector3(directionArrowWidth, 1f, directionArrowLength));
        hasDirection = true;
    }

    public void SetVisible(bool visible)
    {
        isVisible = visible;
    }

    public void Hide()
    {
        isVisible = false;
        instanceCount = 0;
        hasDirection = false;
    }

    /// <summary>
    /// Shows the selected formation's firing circle. The same radius is used by the combat range
    /// checks, so the drawing always represents the actual firing range.
    /// </summary>
    public void SetRange(Vector3 center, float radius)
    {
        if (radius <= 0.01f)
        {
            HideRange();
            return;
        }

        rangeCenter = center;
        rangeRadius = radius;
        hasRange = true;
    }

    public void SetRangeVisible(bool visible)
    {
        hasRange = visible && rangeRadius > 0.01f;
    }

    public void HideRange()
    {
        hasRange = false;
    }

    private void Awake()
    {
        EnsureResources();
    }

    private void OnValidate()
    {
        markerDiameter = Mathf.Max(0.01f, markerDiameter);
        directionArrowLength = Mathf.Max(0.1f, directionArrowLength);
        directionArrowWidth = Mathf.Max(0.01f, directionArrowWidth);
    }

    private void OnDisable()
    {
        Hide();
        HideRange();
    }

    private void OnDestroy()
    {
        if (activeMaterial != null)
            Destroy(activeMaterial);

        if (directionMaterial != null)
            Destroy(directionMaterial);

        if (rangeFillMaterial != null)
            Destroy(rangeFillMaterial);

        if (rangeRingMaterial != null)
            Destroy(rangeRingMaterial);

        if (discMesh != null)
            Destroy(discMesh);

        if (arrowMesh != null)
            Destroy(arrowMesh);

        if (rangeRingMesh != null)
            Destroy(rangeRingMesh);
    }

    private void LateUpdate()
    {
        bool hasPreview = isVisible && (instanceCount > 0 || hasDirection);
        if (!hasRange && !hasPreview)
            return;

        if (activeMaterial == null || discMesh == null)
            EnsureResources();

        if (hasRange)
            DrawRange();

        if (hasPreview && matrices != null)
            DrawInstanced();
    }

    private void DrawRange()
    {
        if (rangeFillMaterial == null || rangeRingMaterial == null || discMesh == null || rangeRingMesh == null)
            return;

        float diameter = rangeRadius * 2f;
        Vector3 fillPosition = rangeCenter + Vector3.up * surfaceOffset;
        Vector3 ringPosition = rangeCenter + Vector3.up * (surfaceOffset + 0.006f);

        rangeFillMatrix[0] = Matrix4x4.TRS(fillPosition, Quaternion.identity, new Vector3(diameter, 1f, diameter));
        rangeRingMatrix[0] = Matrix4x4.TRS(ringPosition, Quaternion.identity, new Vector3(diameter, 1f, diameter));

        Graphics.DrawMeshInstanced(
            discMesh,
            0,
            rangeFillMaterial,
            rangeFillMatrix,
            1,
            null,
            ShadowCastingMode.Off,
            false,
            gameObject.layer);

        Graphics.DrawMeshInstanced(
            rangeRingMesh,
            0,
            rangeRingMaterial,
            rangeRingMatrix,
            1,
            null,
            ShadowCastingMode.Off,
            false,
            gameObject.layer);
    }

    private void DrawInstanced()
    {
        if (directionMaterial != null && arrowMesh != null && hasDirection)
        {
            Graphics.DrawMeshInstanced(
                arrowMesh,
                0,
                directionMaterial,
                arrowMatrices,
                1,
                null,
                ShadowCastingMode.Off,
                false,
                gameObject.layer);
        }

        if (instanceCount <= 0 || activeMaterial == null || discMesh == null || matrices == null)
            return;

        if (instanceCount <= MaxInstancesPerBatch)
        {
            Graphics.DrawMeshInstanced(
                discMesh,
                0,
                activeMaterial,
                matrices,
                instanceCount,
                null,
                ShadowCastingMode.Off,
                false,
                gameObject.layer);
            return;
        }

        if (batchMatrices == null)
            batchMatrices = new Matrix4x4[MaxInstancesPerBatch];

        int offset = 0;
        while (offset < instanceCount)
        {
            int count = Mathf.Min(MaxInstancesPerBatch, instanceCount - offset);
            System.Array.Copy(matrices, offset, batchMatrices, 0, count);
            Graphics.DrawMeshInstanced(
                discMesh,
                0,
                activeMaterial,
                batchMatrices,
                count,
                null,
                ShadowCastingMode.Off,
                false,
                gameObject.layer);
            offset += count;
        }
    }

    private void EnsureMatrixCapacity(int count)
    {
        if (matrices != null && matrices.Length >= count)
            return;

        matrices = new Matrix4x4[Mathf.Max(1, count)];
    }

    private void EnsureResources()
    {
        if (discMesh == null)
            discMesh = CreateDiscMesh(DiscSegments);

        if (arrowMesh == null)
            arrowMesh = CreateArrowMesh();

        if (rangeRingMesh == null)
            rangeRingMesh = CreateRangeRingMesh(DiscSegments);

        if (activeMaterial == null)
            activeMaterial = CreateInstancedMaterial(previewMaterial, previewColor, "Formation Preview");

        if (directionMaterial == null)
            directionMaterial = CreateInstancedMaterial(null, directionColor, "Formation Facing");

        if (rangeFillMaterial == null)
            rangeFillMaterial = CreateInstancedMaterial(null, rangeFillColor, "Formation Range Fill");

        if (rangeRingMaterial == null)
            rangeRingMaterial = CreateInstancedMaterial(null, rangeRingColor, "Formation Range Ring");
    }

    private static Material CreateInstancedMaterial(Material source, Color color, string name)
    {
        Material material;

        if (source != null)
        {
            material = new Material(source)
            {
                name = name + " (Instance)",
                hideFlags = HideFlags.HideAndDontSave
            };
        }
        else
        {
            Shader shader = Shader.Find("Universal Render Pipeline/Unlit");
            if (shader == null)
                shader = Shader.Find("Unlit/Color");

            if (shader == null)
            {
                Debug.LogWarning($"FormationPreviewRenderer could not find a shader for the {name} material.");
                return null;
            }

            material = new Material(shader)
            {
                name = name + " (Runtime)",
                hideFlags = HideFlags.HideAndDontSave
            };
            ApplyPreviewColor(material, color);
        }

        material.enableInstancing = true;
        return material;
    }

    private static void ApplyPreviewColor(Material material, Color color)
    {
        if (material.HasProperty(BaseColorId))
            material.SetColor(BaseColorId, color);
        else if (material.HasProperty(ColorId))
            material.SetColor(ColorId, color);

        if (color.a >= 0.999f || !material.HasProperty(SurfaceId))
            return;

        material.SetFloat(SurfaceId, 1f);
        if (material.HasProperty(BlendId))
            material.SetFloat(BlendId, 0f);
        material.SetFloat(SrcBlendId, (float)BlendMode.SrcAlpha);
        material.SetFloat(DstBlendId, (float)BlendMode.OneMinusSrcAlpha);
        material.SetFloat(ZWriteId, 0f);
        material.DisableKeyword("_SURFACE_TYPE_OPAQUE");
        material.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
        material.renderQueue = (int)RenderQueue.Transparent;
    }

    private static Mesh CreateDiscMesh(int segments)
    {
        segments = Mathf.Max(3, segments);
        int ringCount = segments + 1;
        int vertexCount = (ringCount + 1) * 2;
        var vertices = new Vector3[vertexCount];
        var normals = new Vector3[vertexCount];
        var triangles = new int[segments * 6];

        int topCenter = 0;
        vertices[topCenter] = Vector3.zero;
        normals[topCenter] = Vector3.up;

        for (int i = 0; i <= segments; i++)
        {
            float angle = (Mathf.PI * 2f * i) / segments;
            int index = 1 + i;
            vertices[index] = new Vector3(Mathf.Cos(angle) * 0.5f, 0f, Mathf.Sin(angle) * 0.5f);
            normals[index] = Vector3.up;
        }

        int bottomCenter = ringCount + 1;
        vertices[bottomCenter] = Vector3.zero;
        normals[bottomCenter] = Vector3.down;

        for (int i = 0; i <= segments; i++)
        {
            float angle = (Mathf.PI * 2f * i) / segments;
            int index = bottomCenter + 1 + i;
            vertices[index] = new Vector3(Mathf.Cos(angle) * 0.5f, 0f, Mathf.Sin(angle) * 0.5f);
            normals[index] = Vector3.down;
        }

        int triangleIndex = 0;
        for (int i = 0; i < segments; i++)
        {
            triangles[triangleIndex++] = topCenter;
            triangles[triangleIndex++] = 2 + i;
            triangles[triangleIndex++] = 1 + i;

            triangles[triangleIndex++] = bottomCenter;
            triangles[triangleIndex++] = bottomCenter + 1 + i;
            triangles[triangleIndex++] = bottomCenter + 2 + i;
        }

        var mesh = new Mesh
        {
            name = "Formation Preview Disc",
            hideFlags = HideFlags.HideAndDontSave
        };
        mesh.vertices = vertices;
        mesh.normals = normals;
        mesh.triangles = triangles;
        mesh.RecalculateBounds();

        // Instanced batches are culled using the mesh bounds, so keep them large enough
        // that a formation anywhere in the scene is not rejected at the origin.
        mesh.bounds = new Bounds(Vector3.zero, Vector3.one * 100000f);
        return mesh;
    }

    /// <summary>
    /// Unit annulus (outer radius 0.5). The instance matrix scales it to the firing radius, so the
    /// outline thickness stays proportional to the circle. Both faces exist for low cameras.
    /// </summary>
    private static Mesh CreateRangeRingMesh(int segments)
    {
        segments = Mathf.Max(3, segments);
        const float outerRadius = 0.5f;
        const float innerRadius = 0.485f;

        int verticesPerSide = (segments + 1) * 2;
        int vertexCount = verticesPerSide * 2;
        var vertices = new Vector3[vertexCount];
        var normals = new Vector3[vertexCount];
        var triangles = new int[segments * 12];

        for (int side = 0; side < 2; side++)
        {
            int offset = side * verticesPerSide;
            for (int i = 0; i <= segments; i++)
            {
                float angle = (Mathf.PI * 2f * i) / segments;
                float cos = Mathf.Cos(angle);
                float sin = Mathf.Sin(angle);
                int outer = offset + i * 2;
                int inner = outer + 1;
                vertices[outer] = new Vector3(cos * outerRadius, 0f, sin * outerRadius);
                vertices[inner] = new Vector3(cos * innerRadius, 0f, sin * innerRadius);
                normals[outer] = side == 0 ? Vector3.up : Vector3.down;
                normals[inner] = normals[outer];
            }
        }

        int triangle = 0;
        for (int side = 0; side < 2; side++)
        {
            int offset = side * verticesPerSide;
            for (int i = 0; i < segments; i++)
            {
                int outer = offset + i * 2;
                int inner = outer + 1;
                int nextOuter = outer + 2;
                int nextInner = inner + 2;

                if (side == 0)
                {
                    triangles[triangle++] = outer;
                    triangles[triangle++] = nextOuter;
                    triangles[triangle++] = inner;
                    triangles[triangle++] = nextOuter;
                    triangles[triangle++] = nextInner;
                    triangles[triangle++] = inner;
                }
                else
                {
                    triangles[triangle++] = outer;
                    triangles[triangle++] = inner;
                    triangles[triangle++] = nextOuter;
                    triangles[triangle++] = nextOuter;
                    triangles[triangle++] = inner;
                    triangles[triangle++] = nextInner;
                }
            }
        }

        var mesh = new Mesh
        {
            name = "Formation Range Ring",
            hideFlags = HideFlags.HideAndDontSave
        };
        mesh.vertices = vertices;
        mesh.normals = normals;
        mesh.triangles = triangles;
        mesh.RecalculateBounds();
        mesh.bounds = new Bounds(Vector3.zero, Vector3.one * 100000f);
        return mesh;
    }

    /// <summary>
    /// Unit arrow lying in the XZ plane, pointing along +Z. The instance matrix supplies the world
    /// scale, so the same mesh serves formations of any width. Both faces are built so the arrow
    /// stays readable from a low camera.
    /// </summary>
    private static Mesh CreateArrowMesh()
    {
        const float shaftHalfWidth = 0.14f;
        const float headHalfWidth = 0.45f;
        const float shaftEnd = 0.62f;
        const float tip = 1f;
        const float tail = 0f;

        var vertices = new Vector3[7];
        vertices[0] = new Vector3(-shaftHalfWidth, 0f, tail);
        vertices[1] = new Vector3(shaftHalfWidth, 0f, tail);
        vertices[2] = new Vector3(shaftHalfWidth, 0f, shaftEnd);
        vertices[3] = new Vector3(-shaftHalfWidth, 0f, shaftEnd);
        vertices[4] = new Vector3(-headHalfWidth, 0f, shaftEnd);
        vertices[5] = new Vector3(headHalfWidth, 0f, shaftEnd);
        vertices[6] = new Vector3(0f, 0f, tip);

        var triangles = new int[]
        {
            0, 1, 2, 0, 2, 3,
            4, 5, 6
        };

        int faceTriangles = triangles.Length;
        var allTriangles = new int[faceTriangles * 2];
        var normals = new Vector3[vertices.Length * 2];
        var allVertices = new Vector3[vertices.Length * 2];

        for (int i = 0; i < vertices.Length; i++)
        {
            allVertices[i] = vertices[i];
            allVertices[i + vertices.Length] = vertices[i];
            normals[i] = Vector3.up;
            normals[i + vertices.Length] = Vector3.down;
        }

        for (int i = 0; i < faceTriangles; i++)
            allTriangles[i] = triangles[i];

        for (int triangle = 0; triangle < faceTriangles; triangle += 3)
        {
            int target = faceTriangles + triangle;
            allTriangles[target] = triangles[triangle] + vertices.Length;
            allTriangles[target + 1] = triangles[triangle + 2] + vertices.Length;
            allTriangles[target + 2] = triangles[triangle + 1] + vertices.Length;
        }

        var mesh = new Mesh
        {
            name = "Formation Preview Arrow",
            hideFlags = HideFlags.HideAndDontSave
        };
        mesh.vertices = allVertices;
        mesh.normals = normals;
        mesh.triangles = allTriangles;
        mesh.RecalculateBounds();
        mesh.bounds = new Bounds(Vector3.zero, Vector3.one * 100000f);
        return mesh;
    }
}

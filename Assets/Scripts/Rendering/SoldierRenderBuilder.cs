using System;
using Unity.Entities;
using Unity.Rendering;
using UnityEngine;

/// <summary>Everything the bootstrap needs to spawn and pick soldiers with a given visual.</summary>
public struct SoldierRenderSetup
{
    public RenderMeshArray RenderMeshArray;
    public MaterialMeshInfo SoldierMeshInfo;
    public MaterialMeshInfo RingMeshInfo;
    public bool UsingModel;
    public float VisualScale;
    public float VisualHeight;
    public float VisualRadius;
    public int SoldierMeshLodCount;
}

/// <summary>
/// Chooses between a baked soldier model and the procedural capsule fallback and produces the
/// shared render data plus the picking footprint for that visual.
/// </summary>
public static class SoldierRenderBuilder
{
    private static bool s_meshLodTypeResolved;
    private static Type s_meshLodType;

    /// <summary>
    /// Entities Graphics <c>RenderMeshUtility.AddComponents</c> writes <c>MeshLodInfoComponent</c> for
    /// meshes with LODs but never adds the component to the entity, which throws at spawn time. The
    /// component type is internal, so it is resolved by name and must be added to the entity archetype
    /// before the render components are added.
    /// </summary>
    public static bool TryGetMeshLodInfoComponentType(out ComponentType componentType)
    {
        if (!s_meshLodTypeResolved)
        {
            s_meshLodTypeResolved = true;
            s_meshLodType = typeof(RenderMeshArray).Assembly.GetType("Unity.Rendering.MeshLodInfoComponent");
        }

        if (s_meshLodType == null)
        {
            componentType = default;
            return false;
        }

        try
        {
            componentType = ComponentType.ReadWrite(s_meshLodType);
            return true;
        }
        catch (Exception exception)
        {
            Debug.LogError($"Could not resolve MeshLodInfoComponent: {exception}");
            componentType = default;
            return false;
        }
    }

    public static SoldierRenderSetup Build(
        SoldierModelLibrary library,
        float soldierHeight,
        float capsuleRadius,
        Mesh capsuleMesh,
        Material capsuleMaterial,
        Mesh ringMesh,
        Material ringMaterial)
    {
        SoldierModelSet model = library != null ? library.Get(0) : null;
        Material[] modelMaterials = model != null ? model.Materials : Array.Empty<Material>();

        if (model != null && model.Mesh != null && modelMaterials.Length > 0 && model.Clips != null && model.Clips.Length > 0)
        {
            Mesh modelMesh = model.Mesh;
            int lodCount = modelMesh.lodCount;

            if (lodCount > 1 && !TryGetMeshLodInfoComponentType(out _))
                modelMesh = CreateLodFreeCopy(modelMesh, out lodCount);

            int submeshCount = Mathf.Max(1, modelMesh.subMeshCount);

            // One entry per soldier submesh plus the ring, so a single MaterialMeshInfo range draws
            // every submesh with its own material (Mixamo body + joints).
            var materials = new Material[submeshCount + 1];
            var materialMeshIndices = new MaterialMeshIndex[submeshCount + 1];

            for (int submeshIndex = 0; submeshIndex < submeshCount; submeshIndex++)
            {
                materials[submeshIndex] = modelMaterials[Mathf.Min(submeshIndex, modelMaterials.Length - 1)];
                materialMeshIndices[submeshIndex] = new MaterialMeshIndex
                {
                    MaterialIndex = submeshIndex,
                    MeshIndex = 0,
                    SubMeshIndex = submeshIndex
                };
            }

            materials[submeshCount] = ringMaterial;
            materialMeshIndices[submeshCount] = new MaterialMeshIndex
            {
                MaterialIndex = submeshCount,
                MeshIndex = 1,
                SubMeshIndex = 0
            };

            var modelRenderMeshArray = new RenderMeshArray(
                materials,
                new[] { modelMesh, ringMesh },
                materialMeshIndices);

            float scale = soldierHeight / Mathf.Max(0.01f, model.ModelHeight);
            Bounds bounds = modelMesh.bounds;

            return new SoldierRenderSetup
            {
                RenderMeshArray = modelRenderMeshArray,
                SoldierMeshInfo = MaterialMeshInfo.FromMaterialMeshIndexRange(0, submeshCount),
                RingMeshInfo = MaterialMeshInfo.FromMaterialMeshIndexRange(submeshCount, 1),
                UsingModel = true,
                VisualScale = scale,
                VisualHeight = soldierHeight,
                VisualRadius = Mathf.Max(0.05f, Mathf.Max(bounds.extents.x, bounds.extents.z) * scale),
                SoldierMeshLodCount = lodCount
            };
        }

        if (model != null)
        {
            Debug.LogWarning($"Soldier model '{model.name}' is missing its mesh, material or clip table; using the capsule fallback.");
        }

        var fallbackRenderMeshArray = new RenderMeshArray(
            new[] { capsuleMaterial, ringMaterial },
            new[] { capsuleMesh, ringMesh });

        return new SoldierRenderSetup
        {
            RenderMeshArray = fallbackRenderMeshArray,
            SoldierMeshInfo = MaterialMeshInfo.FromRenderMeshArrayIndices(0, 0),
            RingMeshInfo = MaterialMeshInfo.FromRenderMeshArrayIndices(1, 1),
            UsingModel = false,
            VisualScale = soldierHeight,
            VisualHeight = soldierHeight,
            VisualRadius = capsuleRadius,
            SoldierMeshLodCount = capsuleMesh != null ? capsuleMesh.lodCount : 1
        };
    }

    private static Mesh CreateLodFreeCopy(Mesh mesh, out int lodCount)
    {
        try
        {
            var copy = UnityEngine.Object.Instantiate(mesh);
            copy.name = mesh.name + " (No LOD)";
            copy.lodCount = 1;
            lodCount = copy.lodCount;
            Debug.LogWarning($"MeshLodInfoComponent is unavailable; rendering '{mesh.name}' without mesh LODs.");
            return copy;
        }
        catch (Exception exception)
        {
            Debug.LogError($"Could not strip mesh LODs from '{mesh.name}': {exception}");
            lodCount = mesh.lodCount;
            return mesh;
        }
    }
}

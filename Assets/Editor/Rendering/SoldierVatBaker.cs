using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Bakes a skinned Mixamo character plus its clips into a <see cref="SoldierModelSet"/>: one merged
/// mesh with UV3 vertex indices, RGBAHalf position / RGHalf normal atlases, and one SoldierVAT
/// material per submesh. Models made of several SkinnedMeshRenderers (e.g. Y Bot body + joints) are
/// merged.
/// </summary>
public class SoldierVatBakerWindow : EditorWindow
{
    // Serialized so a re-bake does not lose the setup when the bake triggers an asset import and
    // therefore a domain reload.
    [SerializeField] private GameObject model;
    [SerializeField] private AnimationClip idleClip;
    [SerializeField] private AnimationClip walkClip;
    [SerializeField] private AnimationClip fireClip;
    [SerializeField] private AnimationClip reloadClip;
    [SerializeField] private float walkReferenceSpeed = 1.5f;
    [SerializeField] private int idleFps = 8;
    [SerializeField] private int walkFps = 20;
    [SerializeField] private int fireFps = 20;
    [SerializeField] private int reloadFps = 20;
    [SerializeField] private int extraLods = 5;
    [SerializeField] private float firstLodScreenHeight = 0.30f;
    [SerializeField] private float lodScreenHeightStep = 0.5f;
    [SerializeField] private int jointsMaxLod = 3;
    [SerializeField] private bool includeJoints = true;
    [SerializeField] private float yawOffsetDegrees;
    [SerializeField] private string outputFolder = "Assets/Models & Animations/Baked";
    [SerializeField] private string assetName = "Soldier";
    [SerializeField] private SoldierModelLibrary library;
    private Vector2 scrollPosition;

    [MenuItem("Tools/Soldiers/Bake VAT Soldier Model...")]
    private static void OpenWindow()
    {
        var window = GetWindow<SoldierVatBakerWindow>(false, "Bake VAT Soldier Model", true);
        window.minSize = new Vector2(420f, 460f);
        window.Show();
    }

    private void OnGUI()
    {
        scrollPosition = EditorGUILayout.BeginScrollView(scrollPosition);

        try
        {
            EditorGUILayout.LabelField("Source", EditorStyles.boldLabel);
            model = (GameObject)EditorGUILayout.ObjectField(
                new GUIContent("Model", "Mixamo character model (rig type Generic)."), model, typeof(GameObject), false);
            idleClip = (AnimationClip)EditorGUILayout.ObjectField(
                new GUIContent("Idle Clip", "Idle clip, authored in place."), idleClip, typeof(AnimationClip), false);
            walkClip = (AnimationClip)EditorGUILayout.ObjectField(
                new GUIContent("Walk Clip", "Walking clip, authored in place."), walkClip, typeof(AnimationClip), false);
            fireClip = (AnimationClip)EditorGUILayout.ObjectField(
                new GUIContent("Fire Clip", "Optional firing clip, played once per volley."), fireClip, typeof(AnimationClip), false);
            reloadClip = (AnimationClip)EditorGUILayout.ObjectField(
                new GUIContent("Reload Clip", "Optional reloading clip, played once after firing."), reloadClip, typeof(AnimationClip), false);
            walkReferenceSpeed = EditorGUILayout.FloatField(
                new GUIContent("Walk Reference Speed", "Speed in m/s the walk clip was authored for."), Mathf.Max(0.1f, walkReferenceSpeed));

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Bake Settings", EditorStyles.boldLabel);
            idleFps = EditorGUILayout.IntSlider(
                new GUIContent("Idle Fps", "Idle bake rate. Idle is slow, so a low rate saves texture memory."), idleFps, 5, 60);
            walkFps = EditorGUILayout.IntSlider(
                new GUIContent("Walk Fps", "Walk bake rate."), walkFps, 5, 60);
            fireFps = EditorGUILayout.IntSlider(
                new GUIContent("Fire Fps", "Fire clip bake rate."), fireFps, 5, 60);
            reloadFps = EditorGUILayout.IntSlider(
                new GUIContent("Reload Fps", "Reloading clip bake rate."), reloadFps, 5, 60);
            extraLods = EditorGUILayout.IntSlider(
                new GUIContent(
                    "Extra Lods",
                    "Mesh LOD levels generated on top of the full detail level. The last level is what distant crowds draw."),
                extraLods, 0, 7);
            firstLodScreenHeight = EditorGUILayout.Slider(
                new GUIContent(
                    "First Lod Screen Height",
                    "Screen height fraction of the model where LOD0 turns into LOD1. Lower keeps full detail further away."),
                firstLodScreenHeight, 0.02f, 0.9f);
            lodScreenHeightStep = EditorGUILayout.Slider(
                new GUIContent(
                    "Lod Screen Height Step",
                    "Ratio between successive LOD transitions. 0.5 halves the on-screen size per level."),
                lodScreenHeightStep, 0.25f, 0.9f);
            jointsMaxLod = EditorGUILayout.IntSlider(
                new GUIContent(
                    "Joints Max Lod",
                    "The Mixamo joint spheres stop drawing at this level and beyond. -1 keeps them at every level."),
                jointsMaxLod, -1, 7);
            includeJoints = EditorGUILayout.Toggle(
                new GUIContent("Include Joints", "Bake the Mixamo joint sphere mesh at all. Turn off if it is hidden inside the body."),
                includeJoints);
            yawOffsetDegrees = EditorGUILayout.FloatField(
                new GUIContent("Yaw Offset", "Rotate the baked mesh around Y. Set to 180 if the soldier walks backwards."), yawOffsetDegrees);

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Output", EditorStyles.boldLabel);
            outputFolder = EditorGUILayout.TextField(new GUIContent("Output Folder"), outputFolder);
            assetName = EditorGUILayout.TextField(new GUIContent("Asset Name"), assetName);
            library = (SoldierModelLibrary)EditorGUILayout.ObjectField(
                new GUIContent(
                    "Model Library",
                    "Optional. When set, the baked model is added to this library so the scene spawns it without manual wiring."),
                library,
                typeof(SoldierModelLibrary),
                false);

            EditorGUILayout.Space();
            bool valid = model != null && idleClip != null && walkClip != null && !string.IsNullOrWhiteSpace(assetName);

            using (new EditorGUI.DisabledScope(!valid))
            {
                if (GUILayout.Button("Bake", GUILayout.Height(30f)))
                {
                    // Deferred so asset creation and reimports never run inside an IMGUI layout pass.
                    EditorApplication.delayCall += Bake;
                }
            }

            if (!valid)
                EditorGUILayout.HelpBox("Assign a model, an idle clip and a walk clip to bake.", MessageType.Info);
        }
        finally
        {
            EditorGUILayout.EndScrollView();
        }
    }

    private void Bake()
    {
        try
        {
            SoldierModelSet modelSet = SoldierVatBaker.Bake(
                model,
                outputFolder,
                assetName,
                idleClip,
                idleFps,
                walkClip,
                walkFps,
                walkReferenceSpeed,
                new SoldierVatBaker.LodBakeSettings
                {
                    ExtraLevels = extraLods,
                    FirstScreenHeight = firstLodScreenHeight,
                    ScreenHeightStep = lodScreenHeightStep,
                    JointsMaxLod = jointsMaxLod,
                    IncludeJoints = includeJoints,
                },
                yawOffsetDegrees,
                fireClip,
                fireFps,
                reloadClip,
                reloadFps);

            RegisterInLibrary(modelSet);
        }
        catch (Exception exception)
        {
            Debug.LogException(exception);
            EditorUtility.DisplayDialog("VAT bake failed", exception.Message, "OK");
        }
    }

    /// <summary>Fills the first empty library slot so a freshly baked model is used right away.</summary>
    private void RegisterInLibrary(SoldierModelSet modelSet)
    {
        if (library == null || modelSet == null)
            return;

        var serialized = new SerializedObject(library);
        SerializedProperty models = serialized.FindProperty("models");
        if (models == null)
            return;

        int emptySlot = -1;
        for (int i = 0; i < models.arraySize; i++)
        {
            UnityEngine.Object existing = models.GetArrayElementAtIndex(i).objectReferenceValue;
            if (existing == modelSet)
                return;

            if (existing == null && emptySlot < 0)
                emptySlot = i;
        }

        if (emptySlot >= 0)
        {
            models.GetArrayElementAtIndex(emptySlot).objectReferenceValue = modelSet;
        }
        else
        {
            models.InsertArrayElementAtIndex(models.arraySize);
            models.GetArrayElementAtIndex(models.arraySize - 1).objectReferenceValue = modelSet;
        }

        serialized.ApplyModifiedPropertiesWithoutUndo();
        EditorUtility.SetDirty(library);
        AssetDatabase.SaveAssets();
    }
}

public static class SoldierVatBaker
{
    private const int MaxVatTextureWidth = 16384;

    /// <summary>Reference pixel height the LOD curve is authored against. Screen-relative, so the
    /// result only changes with render resolution, never with FOV.</summary>
    private const float ReferencePixelHeight = 1440f;

    /// <summary>How the baked mesh maps camera distance to LOD levels.</summary>
    public struct LodBakeSettings
    {
        /// <summary>Levels generated on top of the full detail level.</summary>
        public int ExtraLevels;

        /// <summary>Screen height fraction (of the model) where LOD0 turns into LOD1.</summary>
        public float FirstScreenHeight;

        /// <summary>Ratio between successive transitions. 0.5 means every level halves the screen size.</summary>
        public float ScreenHeightStep;

        /// <summary>The joints submesh stops drawing at this level and beyond. -1 keeps it at every level.</summary>
        public int JointsMaxLod;

        /// <summary>When false the joint spheres are not baked at all.</summary>
        public bool IncludeJoints;

        public static LodBakeSettings Default => new LodBakeSettings
        {
            ExtraLevels = 5,
            FirstScreenHeight = 0.30f,
            ScreenHeightStep = 0.5f,
            JointsMaxLod = 3,
            IncludeJoints = true,
        };
    }

    private sealed class ClipSpec
    {
        public AnimationClip Clip;
        public string Name;
        public bool Loop;
        public float Fps;
        public float ReferenceSpeed;
        public int StartRow;
        public int FrameCount;
    }

    private sealed class RendererPart
    {
        public SkinnedMeshRenderer Renderer;
        public Mesh Mesh;
        public int VertexOffset;
        public int SubmeshCount;
    }

    public static SoldierModelSet Bake(
        GameObject modelAsset,
        string outputFolder,
        string assetName,
        AnimationClip idleClip,
        float idleFps,
        AnimationClip walkClip,
        float walkFps,
        float walkReferenceSpeed,
        LodBakeSettings lod,
        float yawOffsetDegrees)
    {
        return Bake(
            modelAsset,
            outputFolder,
            assetName,
            idleClip,
            idleFps,
            walkClip,
            walkFps,
            walkReferenceSpeed,
            lod,
            yawOffsetDegrees,
            null,
            20f,
            null,
            20f);
    }

    public static SoldierModelSet Bake(
        GameObject modelAsset,
        string outputFolder,
        string assetName,
        AnimationClip idleClip,
        float idleFps,
        AnimationClip walkClip,
        float walkFps,
        float walkReferenceSpeed,
        LodBakeSettings lod,
        float yawOffsetDegrees,
        AnimationClip fireClip,
        float fireFps,
        AnimationClip reloadClip,
        float reloadFps)
    {
        if (modelAsset == null)
            throw new ArgumentNullException(nameof(modelAsset));
        if (idleClip == null || walkClip == null)
            throw new ArgumentException("Both an idle and a walk clip are required.");

        EnsureFolder(outputFolder);

        var clipList = new List<ClipSpec>
        {
            new ClipSpec
            {
                Clip = idleClip,
                Name = "Idle",
                Loop = true,
                Fps = Mathf.Max(1f, idleFps)
            },
            new ClipSpec
            {
                Clip = walkClip,
                Name = "Walk",
                Loop = true,
                Fps = Mathf.Max(1f, walkFps),
                ReferenceSpeed = Mathf.Max(0.1f, walkReferenceSpeed)
            }
        };

        if (fireClip != null)
        {
            clipList.Add(new ClipSpec
            {
                Clip = fireClip,
                Name = "Fire",
                Loop = false,
                Fps = Mathf.Max(1f, fireFps)
            });
        }

        if (reloadClip != null)
        {
            clipList.Add(new ClipSpec
            {
                Clip = reloadClip,
                Name = "Reloading",
                Loop = false,
                Fps = Mathf.Max(1f, reloadFps)
            });
        }

        ClipSpec[] clips = clipList.ToArray();

        int totalRows = 0;
        foreach (ClipSpec clip in clips)
        {
            clip.FrameCount = FrameCount(clip.Clip, clip.Fps);
            clip.StartRow = totalRows;
            totalRows += clip.FrameCount;
        }

        GameObject instance = InstantiateModel(modelAsset);
        var bakedMesh = new Mesh { name = "VAT Bake Scratch" };

        try
        {
            Animator animator = instance.GetComponentInChildren<Animator>();
            if (animator != null)
                animator.enabled = false;

            WarnOnHumanoidRig(modelAsset);

            RendererPart[] parts = CollectRendererParts(instance);
            if (!lod.IncludeJoints)
                parts = WithoutJoints(parts);

            int vertexCount = 0;
            int submeshCount = 0;
            foreach (RendererPart part in parts)
            {
                part.VertexOffset = vertexCount;
                vertexCount += part.Mesh.vertexCount;
                submeshCount += part.SubmeshCount;
            }

            if (vertexCount == 0)
                throw new InvalidOperationException("The model has no vertices.");

            // Frames wrap across several rows when the merged mesh has more vertices than the maximum
            // texture width, so merged multi-renderer characters still fit in one atlas.
            int textureWidth = Mathf.Min(vertexCount, MaxVatTextureWidth);
            int rowsPerFrame = Mathf.Max(1, Mathf.CeilToInt(vertexCount / (float)textureWidth));
            int textureHeight = totalRows * rowsPerFrame;
            if (textureHeight > MaxVatTextureWidth)
                throw new InvalidOperationException(
                    $"The VAT atlas would be {textureWidth}x{textureHeight}; at most {MaxVatTextureWidth} rows are supported. Reduce clip lengths or bake rates.");

            var positionTexture = new Texture2D(textureWidth, textureHeight, TextureFormat.RGBAHalf, false, true)
            {
                name = assetName + "_VatPositions",
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
                anisoLevel = 0
            };

            var normalTexture = new Texture2D(textureWidth, textureHeight, TextureFormat.RGHalf, false, true)
            {
                name = assetName + "_VatNormals",
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
                anisoLevel = 0
            };

            Quaternion yaw = Quaternion.Euler(0f, yawOffsetDegrees, 0f);
            var positionRow = new Color[vertexCount];
            var normalRow = new Color[vertexCount];
            var textureRow = new Color[textureWidth];

            Vector3 boundsMin = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            Vector3 boundsMax = new Vector3(float.MinValue, float.MinValue, float.MinValue);
            int row = 0;

            foreach (ClipSpec spec in clips)
            {
                for (int frameIndex = 0; frameIndex < spec.FrameCount; frameIndex++)
                {
                    // Looped clips sample [0, length) so the last frame never duplicates the first;
                    // one-shot clips include the final pose.
                    float normalized = spec.FrameCount > 1
                        ? (spec.Loop
                            ? frameIndex / (float)spec.FrameCount
                            : frameIndex / (float)(spec.FrameCount - 1))
                        : 0f;
                    spec.Clip.SampleAnimation(instance, spec.Clip.length * normalized);

                    foreach (RendererPart part in parts)
                    {
                        part.Renderer.BakeMesh(bakedMesh);

                        Vector3[] vertices = bakedMesh.vertices;
                        Vector3[] normals = bakedMesh.normals;

                        if (vertices.Length != part.Mesh.vertexCount)
                            throw new InvalidOperationException(
                                $"Baked vertex count ({vertices.Length}) does not match '{part.Mesh.name}' ({part.Mesh.vertexCount}).");

                        if (normals.Length != vertices.Length)
                        {
                            bakedMesh.RecalculateNormals();
                            normals = bakedMesh.normals;
                        }

                        for (int vertexIndex = 0; vertexIndex < vertices.Length; vertexIndex++)
                        {
                            int destination = part.VertexOffset + vertexIndex;
                            Vector3 position = yaw * vertices[vertexIndex];
                            Vector3 normal = yaw * normals[vertexIndex];

                            positionRow[destination] = new Color(position.x, position.y, position.z, 1f);

                            Vector2 encodedNormal = EncodeOctahedral(normal);
                            normalRow[destination] = new Color(encodedNormal.x, encodedNormal.y, 0f, 1f);

                            boundsMin = Vector3.Min(boundsMin, position);
                            boundsMax = Vector3.Max(boundsMax, position);
                        }
                    }

                    int frameStartRow = row * rowsPerFrame;
                    for (int slice = 0; slice < rowsPerFrame; slice++)
                    {
                        int sourceIndex = slice * textureWidth;
                        int count = Mathf.Min(textureWidth, vertexCount - sourceIndex);

                        Array.Copy(positionRow, sourceIndex, textureRow, 0, count);
                        if (count < textureWidth)
                            Array.Clear(textureRow, count, textureWidth - count);
                        positionTexture.SetPixels(0, frameStartRow + slice, textureWidth, 1, textureRow);

                        Array.Copy(normalRow, sourceIndex, textureRow, 0, count);
                        if (count < textureWidth)
                            Array.Clear(textureRow, count, textureWidth - count);
                        normalTexture.SetPixels(0, frameStartRow + slice, textureWidth, 1, textureRow);
                    }

                    row++;
                }
            }

            positionTexture.Apply(false, false);
            normalTexture.Apply(false, false);

            var bounds = new Bounds((boundsMin + boundsMax) * 0.5f, boundsMax - boundsMin);
            if (Mathf.Abs(bounds.min.y) > 0.1f)
            {
                Debug.LogWarning(
                    $"Baked mesh is {bounds.min.y:0.###}m off the ground plane. Mixamo characters usually sit at Y=0; check the model pivot if soldiers float or sink.");
            }

            string stem = UniqueStem(outputFolder, assetName);

            Mesh runtimeMesh = BuildRuntimeMesh(parts, vertexCount, textureWidth, submeshCount, bounds, lod, yaw, stem);
            AssetDatabase.CreateAsset(runtimeMesh, $"{outputFolder}/{stem}_Mesh.asset");
            AssetDatabase.CreateAsset(positionTexture, $"{outputFolder}/{stem}_VatPositions.asset");
            AssetDatabase.CreateAsset(normalTexture, $"{outputFolder}/{stem}_VatNormals.asset");

            Material[] bakedMaterials = BuildMaterials(
                parts, positionTexture, normalTexture, textureHeight, rowsPerFrame, submeshCount, stem, outputFolder);

            var clipInfos = new SoldierClipInfo[clips.Length];
            int fireIndex = -1;
            int reloadIndex = -1;

            for (int i = 0; i < clips.Length; i++)
            {
                clipInfos[i] = new SoldierClipInfo
                {
                    Name = clips[i].Name,
                    StartRow = clips[i].StartRow,
                    FrameCount = clips[i].FrameCount,
                    Fps = clips[i].Fps,
                    Loop = clips[i].Loop,
                    ReferenceSpeed = clips[i].ReferenceSpeed
                };

                if (clips[i].Name == "Fire")
                    fireIndex = i;
                else if (clips[i].Name == "Reloading")
                    reloadIndex = i;
            }

            var modelSet = ScriptableObject.CreateInstance<SoldierModelSet>();
            modelSet.Configure(
                runtimeMesh,
                bakedMaterials,
                clipInfos,
                0,
                1,
                bounds.size.y,
                fireIndex,
                reloadIndex);
            string modelSetPath = $"{outputFolder}/{stem}.asset";
            AssetDatabase.CreateAsset(modelSet, modelSetPath);

            AssetDatabase.SaveAssets();
            Selection.activeObject = modelSet;
            EditorGUIUtility.PingObject(modelSet);

            var clipReport = new System.Text.StringBuilder();
            for (int i = 0; i < clips.Length; i++)
            {
                clipReport.Append(
                    $"{clipInfos[i].Name} {clips[i].FrameCount}f @ {clips[i].Fps}fps" +
                    (clipInfos[i].Loop ? " loop; " : " once; "));
            }

            Debug.Log(
                $"VAT bake complete for '{modelSetPath}': {parts.Length} skinned renderer(s) merged into " +
                $"{vertexCount} vertices / {submeshCount} submesh(es), {totalRows} frames " +
                $"({clipReport}), {runtimeMesh.lodCount} LODs, model height {bounds.size.y:0.###}m, " +
                $"atlas {positionTexture.width}x{positionTexture.height} RGBAHalf per texture.");

            return modelSet;
        }
        finally
        {
            UnityEngine.Object.DestroyImmediate(instance);
            UnityEngine.Object.DestroyImmediate(bakedMesh);
        }
    }

    private static RendererPart[] CollectRendererParts(GameObject instance)
    {
        SkinnedMeshRenderer[] renderers = instance.GetComponentsInChildren<SkinnedMeshRenderer>(true);
        var parts = new List<RendererPart>(renderers.Length);

        foreach (SkinnedMeshRenderer renderer in renderers)
        {
            if (renderer.sharedMesh == null || renderer.sharedMesh.vertexCount == 0)
            {
                Debug.LogWarning($"Skipping SkinnedMeshRenderer '{renderer.name}' because it has no mesh.");
                continue;
            }

            parts.Add(new RendererPart
            {
                Renderer = renderer,
                Mesh = renderer.sharedMesh,
                SubmeshCount = Mathf.Max(1, renderer.sharedMesh.subMeshCount)
            });
        }

        if (parts.Count == 0)
            throw new InvalidOperationException("The model has no SkinnedMeshRenderer with a mesh.");

        return parts.ToArray();
    }

    private static Mesh BuildRuntimeMesh(
        RendererPart[] parts,
        int vertexCount,
        int textureWidth,
        int submeshCount,
        Bounds bounds,
        LodBakeSettings lod,
        Quaternion yaw,
        string stem)
    {
        var mesh = new Mesh { name = stem + "_Mesh" };
        mesh.indexFormat = vertexCount > 65535 ? UnityEngine.Rendering.IndexFormat.UInt32 : UnityEngine.Rendering.IndexFormat.UInt16;

        var vertices = new Vector3[vertexCount];
        var normals = new Vector3[vertexCount];
        var uvs = new Vector2[vertexCount];

        foreach (RendererPart part in parts)
        {
            Mesh source = part.Mesh;
            Vector3[] sourceVertices = source.vertices;
            Vector3[] sourceNormals = source.normals;
            var sourceUVs = new List<Vector2>(source.vertexCount);
            source.GetUVs(0, sourceUVs);

            for (int vertexIndex = 0; vertexIndex < source.vertexCount; vertexIndex++)
            {
                int destination = part.VertexOffset + vertexIndex;
                vertices[destination] = yaw * sourceVertices[vertexIndex];
                normals[destination] = yaw * sourceNormals[vertexIndex];
                uvs[destination] = vertexIndex < sourceUVs.Count ? sourceUVs[vertexIndex] : Vector2.zero;
            }
        }

        mesh.SetVertices(vertices);
        mesh.SetNormals(normals);
        mesh.SetUVs(0, uvs);
        mesh.subMeshCount = submeshCount;

        int submeshWrite = 0;
        foreach (RendererPart part in parts)
        {
            for (int submeshIndex = 0; submeshIndex < part.SubmeshCount; submeshIndex++)
            {
                int[] triangles = part.Mesh.GetTriangles(submeshIndex);
                for (int i = 0; i < triangles.Length; i++)
                    triangles[i] += part.VertexOffset;

                mesh.SetTriangles(triangles, submeshWrite++, false);
            }
        }

        // Each vertex's VAT atlas column lives in UV3 (TEXCOORD3), so the shader is independent of
        // how the atlas is laid out.
        var vatUVs = new List<Vector2>(vertexCount);
        float inverseWidth = 1f / textureWidth;
        for (int vertexIndex = 0; vertexIndex < vertexCount; vertexIndex++)
        {
            vatUVs.Add(new Vector2(
                (vertexIndex % textureWidth + 0.5f) * inverseWidth,
                vertexIndex / textureWidth));
        }

        mesh.SetUVs(3, vatUVs);
        mesh.bounds = bounds;

        if (lod.ExtraLevels > 0)
        {
            var candidate = (Mesh)UnityEngine.Object.Instantiate(mesh);
            int requestedLevels = lod.ExtraLevels + 1;

            if (!TryGenerateLods(candidate, requestedLevels))
            {
                UnityEngine.Object.DestroyImmediate(candidate);
                candidate = (Mesh)UnityEngine.Object.Instantiate(mesh);

                if (!TryGenerateLods(candidate, 4))
                {
                    UnityEngine.Object.DestroyImmediate(candidate);
                    Debug.LogWarning(
                        "Mesh LOD generation failed; baking a single LOD. " +
                        "Enable mesh LODs in the model importer instead.");
                    candidate = null;
                }
            }

            if (candidate != null &&
                candidate.vertexCount == vertexCount &&
                candidate.lodCount > 1 &&
                SameVertexOrder(mesh, candidate))
            {
                UnityEngine.Object.DestroyImmediate(mesh);
                mesh = candidate;
                mesh.name = stem + "_Mesh";
            }
            else
            {
                if (candidate != null)
                {
                    UnityEngine.Object.DestroyImmediate(candidate);
                    Debug.LogWarning(
                        "Mesh LOD generation changed the vertex data; baking without extra LODs. " +
                        "Enable mesh LODs in the model importer instead.");
                }
            }
        }

        if (mesh.lodCount > 1)
        {
            mesh.lodSelectionCurve = BuildLodSelectionCurve(mesh, bounds, lod);
            DropJointsFromFarLods(mesh, parts, lod.JointsMaxLod);
            LogLodChain(mesh, stem);
        }

        mesh.UploadMeshData(false);
        return mesh;
    }

    private static bool TryGenerateLods(Mesh mesh, int levelCount)
    {
        try
        {
            MeshLodUtility.GenerateMeshLods(mesh, levelCount);
            return mesh.lodCount > 1;
        }
        catch (Exception exception)
        {
            Debug.LogWarning($"MeshLodUtility.GenerateMeshLods({levelCount}) failed: {exception.Message}");
            return false;
        }
    }

    /// <summary>
    /// Authors the LOD selection curve so it expresses intent instead of Unity's automatic fit.
    /// Entities Graphics evaluates <c>level = log2(distance * constant / boundsDiagonal) * slope + bias</c>,
    /// where the constant only depends on render resolution, so a screen-height based curve keeps the
    /// same visual result at any FOV or camera distance.
    /// </summary>
    private static Mesh.LodSelectionCurve BuildLodSelectionCurve(Mesh mesh, Bounds fallback, LodBakeSettings lod)
    {
        Bounds bounds = mesh.bounds.size.sqrMagnitude > 1e-6f ? mesh.bounds : fallback;
        float step = Mathf.Clamp(lod.ScreenHeightStep, 0.1f, 0.95f);
        float firstScreenHeight = Mathf.Clamp(lod.FirstScreenHeight, 0.01f, 0.99f);
        float threshold = Mathf.Max(1e-4f, QualitySettings.meshLodThreshold);

        // Every level halves the on-screen size, so the level index must climb by one when the
        // screen height fraction halves.
        float slope = -1f / Mathf.Log(step, 2f);

        // Invert the formula at the LOD0 -> LOD1 transition so level 1 lands exactly on firstScreenHeight.
        float metricAtFirstTransition = bounds.size.y * threshold /
                                        (firstScreenHeight * ReferencePixelHeight * Mathf.Max(1e-3f, bounds.size.magnitude));
        float bias = 1f - Mathf.Log(metricAtFirstTransition, 2f);

        return new Mesh.LodSelectionCurve(slope, bias);
    }

    /// <summary>
    /// Zeroes the index range of the joint sphere submeshes from <paramref name="maxLod"/> up. At those
    /// distances the spheres are invisible but they are the majority of the triangles.
    /// </summary>
    private static void DropJointsFromFarLods(Mesh mesh, RendererPart[] parts, int maxLod)
    {
        if (maxLod < 0)
            return;

        int submesh = 0;
        foreach (RendererPart part in parts)
        {
            bool joints = IsJointsPart(part);
            for (int partSubmesh = 0; partSubmesh < part.SubmeshCount; partSubmesh++, submesh++)
            {
                if (!joints || submesh >= mesh.subMeshCount)
                    continue;

                MeshLodRange[] ranges = mesh.GetLods(submesh);
                if (ranges == null || ranges.Length <= maxLod)
                    continue;

                bool changed = false;
                for (int level = maxLod; level < ranges.Length; level++)
                {
                    if (ranges[level].indexCount == 0)
                        continue;

                    ranges[level].indexCount = 0;
                    changed = true;
                }

                if (changed)
                    mesh.SetLods(ranges, submesh, UnityEngine.Rendering.MeshUpdateFlags.Default);
            }
        }
    }

    private static void LogLodChain(Mesh mesh, string stem)
    {
        var report = new System.Text.StringBuilder();
        for (int level = 0; level < mesh.lodCount; level++)
        {
            long indices = 0;
            for (int submesh = 0; submesh < mesh.subMeshCount; submesh++)
            {
                MeshLodRange[] ranges = mesh.GetLods(submesh);
                if (ranges != null && level < ranges.Length)
                    indices += ranges[level].indexCount;
            }

            if (level > 0)
                report.Append(", ");

            report.Append($"LOD{level} {indices / 3:N0} tris");
        }

        Debug.Log(
            $"VAT LODs for '{stem}': {mesh.lodCount} levels [{report}], " +
            $"curve slope {mesh.lodSelectionCurve.lodSlope:0.###} / bias {mesh.lodSelectionCurve.lodBias:0.###}.");
    }

    private static RendererPart[] WithoutJoints(RendererPart[] parts)
    {
        var kept = new List<RendererPart>(parts.Length);
        foreach (RendererPart part in parts)
        {
            if (IsJointsPart(part))
                continue;

            kept.Add(part);
        }

        if (kept.Count == 0)
            throw new InvalidOperationException("Every skinned mesh renderer looked like a joints mesh; nothing left to bake.");

        if (kept.Count == parts.Length)
            Debug.LogWarning(
                "No joints mesh was detected (looked for 'joint' in the renderer or material name), so 'Include Joints' did nothing.");

        return kept.ToArray();
    }

    private static bool IsJointsPart(RendererPart part)
    {
        if (ContainsJoint(part.Renderer.name))
            return true;

        Material[] materials = part.Renderer.sharedMaterials;
        if (materials == null)
            return false;

        foreach (Material material in materials)
        {
            if (material != null && ContainsJoint(material.name))
                return true;
        }

        return false;
    }

    private static bool ContainsJoint(string name)
    {
        return !string.IsNullOrEmpty(name) &&
               name.IndexOf("joint", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static Vector2 EncodeOctahedral(Vector3 normal)
    {
        normal = normal.normalized;
        float l1 = Mathf.Abs(normal.x) + Mathf.Abs(normal.y) + Mathf.Abs(normal.z);
        if (l1 < 1e-6f)
            return new Vector2(0.5f, 0.5f);

        var octahedral = new Vector2(normal.x / l1, normal.y / l1);
        if (normal.z < 0f)
        {
            octahedral = new Vector2(
                (1f - Mathf.Abs(octahedral.y)) * (octahedral.x >= 0f ? 1f : -1f),
                (1f - Mathf.Abs(octahedral.x)) * (octahedral.y >= 0f ? 1f : -1f));
        }

        return octahedral * 0.5f + new Vector2(0.5f, 0.5f);
    }

    private static bool SameVertexOrder(Mesh reference, Mesh candidate)
    {
        Vector3[] referenceVertices = reference.vertices;
        Vector3[] candidateVertices = candidate.vertices;
        if (referenceVertices.Length != candidateVertices.Length)
            return false;

        int[] samples = { 0, referenceVertices.Length / 3, referenceVertices.Length / 2, referenceVertices.Length - 1 };
        foreach (int index in samples)
        {
            if ((referenceVertices[index] - candidateVertices[index]).sqrMagnitude > 1e-10f)
                return false;
        }

        return true;
    }

    private static Material[] BuildMaterials(
        RendererPart[] parts,
        Texture positionTexture,
        Texture normalTexture,
        int textureHeight,
        int rowsPerFrame,
        int submeshCount,
        string stem,
        string outputFolder)
    {
        var bakedMaterials = new Material[submeshCount];
        int materialIndex = 0;

        foreach (RendererPart part in parts)
        {
            Material[] sourceMaterials = part.Renderer.sharedMaterials;

            for (int submeshIndex = 0; submeshIndex < part.SubmeshCount; submeshIndex++)
            {
                Material sourceMaterial = sourceMaterials != null && sourceMaterials.Length > 0
                    ? sourceMaterials[Mathf.Min(submeshIndex, sourceMaterials.Length - 1)]
                    : null;

                string materialName = $"{stem}_Material{materialIndex}";
                Material bakedMaterial = BuildMaterial(
                    sourceMaterial, positionTexture, normalTexture, textureHeight, rowsPerFrame, materialName);
                AssetDatabase.CreateAsset(bakedMaterial, $"{outputFolder}/{materialName}.mat");
                bakedMaterials[materialIndex] = bakedMaterial;
                materialIndex++;
            }
        }

        return bakedMaterials;
    }

    private static Material BuildMaterial(
        Material sourceMaterial,
        Texture positionTexture,
        Texture normalTexture,
        int textureHeight,
        int rowsPerFrame,
        string materialName)
    {
        Shader shader = Shader.Find("Soldiers/SoldierVAT");
        if (shader == null)
            throw new InvalidOperationException("Shader 'Soldiers/SoldierVAT' was not found.");

        var material = new Material(shader) { name = materialName };

        if (sourceMaterial != null)
        {
            if (sourceMaterial.HasProperty("_BaseMap"))
                material.SetTexture("_BaseMap", sourceMaterial.GetTexture("_BaseMap"));
            else if (sourceMaterial.HasProperty("_MainTex"))
                material.SetTexture("_BaseMap", sourceMaterial.GetTexture("_MainTex"));
        }

        material.SetColor("_BaseColor", Color.white);
        material.SetFloat("_Smoothness", 0.25f);
        material.SetTexture("_VatPositions", positionTexture);
        material.SetTexture("_VatNormals", normalTexture);
        material.SetFloat("_VatRowStep", 1f / Mathf.Max(1, textureHeight));
        material.SetFloat("_VatRowsPerFrame", rowsPerFrame);
        return material;
    }

    private static string ResolveClipName(AnimationClip clip, string fallback)
    {
        string path = AssetDatabase.GetAssetPath(clip);
        if (!string.IsNullOrEmpty(path))
        {
            string fileName = Path.GetFileNameWithoutExtension(path);
            if (!string.IsNullOrEmpty(fileName) && !string.Equals(fileName, "mixamo.com", StringComparison.OrdinalIgnoreCase))
                return fileName;
        }

        if (string.IsNullOrEmpty(clip.name) || string.Equals(clip.name, "mixamo.com", StringComparison.OrdinalIgnoreCase))
            return fallback;

        return clip.name;
    }

    private static GameObject InstantiateModel(GameObject modelAsset)
    {
        GameObject instance = PrefabUtility.GetPrefabAssetType(modelAsset) != PrefabAssetType.NotAPrefab
            ? (GameObject)PrefabUtility.InstantiatePrefab(modelAsset)
            : UnityEngine.Object.Instantiate(modelAsset);

        instance.hideFlags = HideFlags.HideAndDontSave;
        instance.transform.position = Vector3.zero;
        instance.transform.rotation = Quaternion.identity;
        instance.SetActive(true);
        return instance;
    }

    private static void WarnOnHumanoidRig(GameObject modelAsset)
    {
        string path = AssetDatabase.GetAssetPath(modelAsset);
        if (string.IsNullOrEmpty(path))
            return;

        if (AssetImporter.GetAtPath(path) is ModelImporter importer &&
            importer.animationType == ModelImporterAnimationType.Human)
        {
            Debug.LogWarning(
                "The model rig is Humanoid. VAT baking samples raw clip curves, which requires the 'Generic' " +
                "animation type. Change the import setting or the bake will not animate.");
        }
    }

    private static int FrameCount(AnimationClip clip, float fps)
    {
        return Mathf.Max(1, Mathf.RoundToInt(clip.length * fps));
    }

    private static string UniqueStem(string folder, string name)
    {
        string stem = string.IsNullOrWhiteSpace(name) ? "Soldier" : name.Trim();
        string candidate = stem;
        int suffix = 1;

        while (File.Exists($"{folder}/{candidate}_Mesh.asset") ||
               File.Exists($"{folder}/{candidate}_VatPositions.asset") ||
               File.Exists($"{folder}/{candidate}_VatNormals.asset") ||
               File.Exists($"{folder}/{candidate}_Material0.mat") ||
               File.Exists($"{folder}/{candidate}_Material.mat") ||
               File.Exists($"{folder}/{candidate}.asset"))
        {
            candidate = $"{stem}_{suffix++}";
        }

        return candidate;
    }

    private static void EnsureFolder(string folder)
    {
        if (AssetDatabase.IsValidFolder(folder))
            return;

        string[] parts = folder.Split('/');
        string current = parts[0];

        for (int i = 1; i < parts.Length; i++)
        {
            string next = current + "/" + parts[i];
            if (!AssetDatabase.IsValidFolder(next))
                AssetDatabase.CreateFolder(current, parts[i]);

            current = next;
        }
    }
}

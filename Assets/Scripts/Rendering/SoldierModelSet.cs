using System;
using UnityEngine;

/// <summary>One baked animation clip: where its frames live in the VAT atlas and how to play it.</summary>
[Serializable]
public struct SoldierClipInfo
{
    public string Name;

    [Tooltip("First atlas row of this clip.")]
    public int StartRow;

    [Tooltip("Number of baked frames. Looped clips wrap after the last frame.")]
    public int FrameCount;

    public float Fps;

    public bool Loop;

    [Tooltip("Speed in m/s the clip was authored for. Walk playback is scaled against this so feet do not slide.")]
    public float ReferenceSpeed;

    public float Length => Fps > 0f ? FrameCount / Fps : 0f;
}

/// <summary>
/// A baked soldier model: one mesh whose LODs share a single vertex buffer, the vertex animation
/// textures sampled by the SoldierVAT shader, and the clip table describing the atlas layout.
/// </summary>
[CreateAssetMenu(menuName = "Soldiers/Soldier Model Set", fileName = "SoldierModelSet")]
public class SoldierModelSet : ScriptableObject
{
    [SerializeField] private Mesh mesh;

    [Tooltip("One material per mesh submesh, in submesh order.")]
    [SerializeField] private Material[] materials = Array.Empty<Material>();

    [Tooltip("Legacy single-material bake. Used only when the materials array is empty.")]
    [SerializeField] private Material material;

    [SerializeField] private SoldierClipInfo[] clips = Array.Empty<SoldierClipInfo>();

    [Tooltip("Index of the idle clip in the clips array.")]
    [SerializeField] private int idleClipIndex;

    [Tooltip("Index of the walk clip in the clips array.")]
    [SerializeField] private int walkClipIndex = 1;

    [Tooltip("Index of the Fire clip in the clips array. -1 falls back to the idle clip.")]
    [SerializeField] private int fireClipIndex = 2;

    [Tooltip("Index of the Reloading clip in the clips array. -1 falls back to the idle clip.")]
    [SerializeField] private int reloadClipIndex = 3;

    [Tooltip("Height of the source model in meters. Soldiers are scaled to the configured soldier height.")]
    [SerializeField, Min(0.01f)] private float modelHeight = 1.8f;

    public Mesh Mesh => mesh;
    public SoldierClipInfo[] Clips => clips;
    public int IdleClipIndex => idleClipIndex;
    public int WalkClipIndex => walkClipIndex;
    public int FireClipIndex => fireClipIndex;
    public int ReloadClipIndex => reloadClipIndex;
    public float ModelHeight => modelHeight;

    /// <summary>Materials in submesh order. Falls back to the legacy single material when needed.</summary>
    public Material[] Materials
    {
        get
        {
            if (materials != null && materials.Length > 0)
                return materials;

            return material != null ? new[] { material } : Array.Empty<Material>();
        }
    }

    /// <summary>Used by the editor bake tool; keeps the serialized fields authoritative.</summary>
    public void Configure(
        Mesh bakedMesh,
        Material[] bakedMaterials,
        SoldierClipInfo[] bakedClips,
        int idleIndex,
        int walkIndex,
        float height,
        int fireIndex = -1,
        int reloadIndex = -1)
    {
        mesh = bakedMesh;
        materials = bakedMaterials ?? Array.Empty<Material>();
        material = null;
        clips = bakedClips ?? Array.Empty<SoldierClipInfo>();
        idleClipIndex = idleIndex;
        walkClipIndex = walkIndex;
        fireClipIndex = fireIndex;
        reloadClipIndex = reloadIndex;
        modelHeight = Mathf.Max(0.01f, height);
    }
}

using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Rebuilds the baked soldier with the Idle, Walk, Fire and Reloading clips used by the volley
/// mechanic. Run from the menu or through <c>-executeMethod SoldierCombatBake.BakeCombat</c> so the
/// same four-clip model can be regenerated headlessly after animation changes.
/// </summary>
public static class SoldierCombatBake
{
    private const string ModelPath = "Assets/Models & Animations/Y Bot.fbx";
    private const string IdlePath = "Assets/Models & Animations/Idle.fbx";
    private const string WalkPath = "Assets/Models & Animations/Walking.fbx";
    private const string FirePath = "Assets/Models & Animations/Fire.fbx";
    private const string ReloadPath = "Assets/Models & Animations/Reloading.fbx";
    private const string OutputFolder = "Assets/Models & Animations/Baked";
    private const string AssetName = "Soldier";
    private const string LibraryPath = "Assets/Models & Animations/SoldierLibrary.asset";

    private static readonly string[] PreviousAssets =
    {
        $"{OutputFolder}/Soldier.asset",
        $"{OutputFolder}/Soldier_Mesh.asset",
        $"{OutputFolder}/Soldier_VatPositions.asset",
        $"{OutputFolder}/Soldier_VatNormals.asset",
        $"{OutputFolder}/Soldier_Material0.mat",
        $"{OutputFolder}/Soldier_Material1.mat"
    };

    [MenuItem("Tools/Soldiers/Rebake Combat Soldier (Fire + Reload)")]
    public static void BakeCombatMenu()
    {
        BakeCombat();
    }

    public static void BakeCombat()
    {
        GameObject model = AssetDatabase.LoadAssetAtPath<GameObject>(ModelPath);
        AnimationClip idle = LoadClip(IdlePath);
        AnimationClip walk = LoadClip(WalkPath);
        AnimationClip fire = LoadClip(FirePath);
        AnimationClip reload = LoadClip(ReloadPath);

        if (model == null || idle == null || walk == null)
            throw new InvalidOperationException("Combat VAT bake is missing the model, idle clip or walk clip.");

        if (fire == null)
            Debug.LogWarning($"No Fire clip found at '{FirePath}'; the volley will fall back to idle.");
        if (reload == null)
            Debug.LogWarning($"No Reloading clip found at '{ReloadPath}'; the volley will fall back to idle.");

        AnimationClip fireInPlace = StripRootTranslation(fire, "Fire");
        AnimationClip reloadInPlace = StripRootTranslation(reload, "Reloading");

        try
        {
            DeletePreviousAssets();

            SoldierModelSet modelSet = SoldierVatBaker.Bake(
                model,
                OutputFolder,
                AssetName,
                idle,
                8f,
                walk,
                20f,
                1.5f,
                new SoldierVatBaker.LodBakeSettings
                {
                    ExtraLevels = 8,
                    FirstScreenHeight = 0.30f,
                    ScreenHeightStep = 0.5f,
                    JointsMaxLod = 3,
                    IncludeJoints = true
                },
                0f,
                fireInPlace,
                20f,
                reloadInPlace,
                20f);

            SetLibraryModel(modelSet);
            LogClipTable(modelSet);
        }
        finally
        {
            if (fireInPlace != null && fireInPlace != fire)
                UnityEngine.Object.DestroyImmediate(fireInPlace);
            if (reloadInPlace != null && reloadInPlace != reload)
                UnityEngine.Object.DestroyImmediate(reloadInPlace);
        }
    }

    private static AnimationClip LoadClip(string path)
    {
        UnityEngine.Object[] assets = AssetDatabase.LoadAllAssetsAtPath(path);
        for (int i = 0; i < assets.Length; i++)
        {
            if (assets[i] is AnimationClip clip && clip.length > 0.01f)
                return clip;
        }

        return null;
    }

    /// <summary>
    /// The fire/reload clips must animate in place: a Hips translation would slide the soldier out of
    /// its slot and break rank synchronization. Only translation is removed; rotations are kept.
    /// </summary>
    private static AnimationClip StripRootTranslation(AnimationClip source, string name)
    {
        if (source == null)
            return null;

        AnimationClip copy = UnityEngine.Object.Instantiate(source);
        copy.name = name;

        EditorCurveBinding[] bindings = AnimationUtility.GetCurveBindings(copy);
        for (int i = 0; i < bindings.Length; i++)
        {
            EditorCurveBinding binding = bindings[i];
            if (binding.path != null &&
                binding.path.EndsWith("Hips", StringComparison.Ordinal) &&
                binding.propertyName.StartsWith("m_LocalPosition", StringComparison.Ordinal))
            {
                AnimationUtility.SetEditorCurve(copy, binding, null);
            }
        }

        return copy;
    }

    private static void DeletePreviousAssets()
    {
        for (int i = 0; i < PreviousAssets.Length; i++)
        {
            if (AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(PreviousAssets[i]) != null)
                AssetDatabase.DeleteAsset(PreviousAssets[i]);
        }

        AssetDatabase.Refresh();
    }

    private static void SetLibraryModel(SoldierModelSet modelSet)
    {
        SoldierModelLibrary library = AssetDatabase.LoadAssetAtPath<SoldierModelLibrary>(LibraryPath);
        if (library == null)
        {
            Debug.LogWarning($"Soldier library '{LibraryPath}' was not found; assign '{modelSet.name}' manually.");
            return;
        }

        var serialized = new SerializedObject(library);
        SerializedProperty models = serialized.FindProperty("models");
        if (models == null)
            return;

        if (models.arraySize == 0)
            models.arraySize = 1;

        models.GetArrayElementAtIndex(0).objectReferenceValue = modelSet;
        serialized.ApplyModifiedPropertiesWithoutUndo();
        EditorUtility.SetDirty(library);
        AssetDatabase.SaveAssets();
    }

    private static void LogClipTable(SoldierModelSet modelSet)
    {
        var report = new List<string>();
        SoldierClipInfo[] clips = modelSet.Clips;
        for (int i = 0; i < clips.Length; i++)
        {
            SoldierClipInfo clip = clips[i];
            report.Add($"{i}:{clip.Name} {clip.FrameCount}f @ {clip.Fps}fps {(clip.Loop ? "loop" : "once")} len={clip.Length:0.###}s");
        }

        Debug.Log(
            $"Combat VAT model '{modelSet.name}' clips: {string.Join(", ", report)}; " +
            $"idle={modelSet.IdleClipIndex}, walk={modelSet.WalkClipIndex}, " +
            $"fire={modelSet.FireClipIndex}, reload={modelSet.ReloadClipIndex}");
    }
}

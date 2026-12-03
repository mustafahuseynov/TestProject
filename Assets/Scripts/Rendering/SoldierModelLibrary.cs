using System;
using UnityEngine;

/// <summary>
/// Ordered list of baked soldier models. Index 0 is the model every soldier spawns with today;
/// additional entries are the extension point for per-soldier model variety.
/// </summary>
[CreateAssetMenu(menuName = "Soldiers/Soldier Model Library", fileName = "SoldierModelLibrary")]
public class SoldierModelLibrary : ScriptableObject
{
    [SerializeField] private SoldierModelSet[] models = Array.Empty<SoldierModelSet>();

    public int Count => models != null ? models.Length : 0;

    public SoldierModelSet Get(int index)
    {
        if (models == null || index < 0 || index >= models.Length)
            return null;

        return models[index];
    }
}

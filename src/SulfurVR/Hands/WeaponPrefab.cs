using System;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Items;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;

namespace SulfurVR.Hands
{
    // A weapon's prefab. Up to game 1.0 ItemDefinition.prefab held it for every weapon; since 1.1 only melee and thrown
    // weapons have it there: guns are loaded when needed (WeaponAssetLoading, from ItemDefinition.prefabRef).
    internal static class WeaponPrefab
    {
        private static bool failed;

        /// <summary>The prefab if the game has it in memory (always so for an equipped weapon), else null. Never throws.</summary>
        internal static GameObject Of(WeaponSO def)
        {
            if (def == null) return null;
            // In its own method: a game member gone after an update fails there, and the callers do without the prefab.
            try { return Read(def); }
            catch (Exception e)
            {
                if (!failed) { failed = true; Plugin.Log.LogError("[weapons] cannot read the weapon prefabs: " + e); }
                return null;
            }
        }

        private static GameObject Read(WeaponSO def)
        {
            if (def.prefab != null) return def.prefab;
            var loader = StaticInstance<WeaponAssetLoading>.Instance;
            if (loader == null || !loader.weaponHandles.TryGetValue(def, out var data)) return null;
            return data.handle.IsValid() && data.handle.IsDone && data.handle.Status == AsyncOperationStatus.Succeeded ? data.handle.Result : null;
        }

        /// <summary>Dev commands only: the same, loading it now if needed (the game waits, and it stays in memory).</summary>
        internal static GameObject Load(WeaponSO def)
        {
            var prefab = Of(def);
            if (prefab != null || def == null || !def.hasWeaponRef) return prefab;
            // Some definitions point to a prefab that is not in the build: asked first, as the game does.
            var places = Addressables.LoadResourceLocationsAsync(def.prefabRef, typeof(GameObject));
            bool there = places.WaitForCompletion()?.Count > 0;
            Addressables.Release(places);
            return there ? Addressables.LoadAssetAsync<GameObject>(def.prefabRef).WaitForCompletion() : null;
        }
    }
}

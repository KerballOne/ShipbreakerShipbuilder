using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEditor;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;
using UnityEditor.AddressableAssets.Settings;

[InitializeOnLoad]
public class LoadGameAssets
{
    public static AsyncOperationHandle<UnityEngine.AddressableAssets.ResourceLocators.IResourceLocator> customAssetResourceHandle;
    public static AsyncOperationHandle<UnityEngine.AddressableAssets.ResourceLocators.IResourceLocator> gameAssetResourceHandle;

    public static string knownAssetString;
    public static Dictionary<string, string> knownAssetMap = new Dictionary<string, string>();
    
    static Finalizer finalizer;

    static bool customAssetsLoaded = false;

    static LoadGameAssets()
    {
        finalizer = new Finalizer();
        ReloadAssets();
        EditorApplication.hierarchyChanged += OnHierarchyChanged;
    }

    [MenuItem("Shipbuilder/Actions/Force View Refresh %&r", priority = 11)]
    static void ViewRefresh()
    {
        lastNumRoot = UnityEngine.SceneManagement.SceneManager.GetActiveScene().rootCount;
        AddressableRendering.ForceResetUpdateFlag();
        AddressableRendering.UpdateViewList();
    }

    [MenuItem("Shipbuilder/Actions/Clear Editor Cache", priority = 30)]
    static void ClearAssetCache()
    {
        AssetDatabase.DeleteAssets(new string[] { "Assets/EditorCache" }, new List<string>());
        AssetDatabase.CreateFolder("Assets", "EditorCache");
        AddressableRendering.ClearView();
        AssetDatabase.Refresh();
    }

    [MenuItem("Shipbuilder/Actions/Clear View", priority = 31)]
    static void ClearView()
    {
        AddressableRendering.ClearView();
    }

    [MenuItem("Shipbuilder/Actions/Reload Assets", priority = 50)]
    public static void ReloadAssets()
    {
        // Unload all AssetBundles before reloading catalogs. Without this, a second
        // LoadFromFileAsync on an already-loaded bundle returns null, which
        // AssetBundleProvider misreports as "Invalid path in AssetBundleProvider".
        // unload=false keeps already-loaded assets alive in memory.
        // Post-Build: safe because the new custom ship bundle has a new filename hash,
        // so it is never the "same file" as any currently-loaded bundle.
        AssetBundle.UnloadAllAssetBundles(false);
        UnloadAssets();

        if(File.Exists(Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Library", "com.unity.addressables", "aa", "Windows", "catalog.json"))))
        {
            customAssetsLoaded = true;
            customAssetResourceHandle = Addressables.LoadContentCatalogAsync(Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Library", "com.unity.addressables", "aa", "Windows", "catalog.json")), false);
            customAssetResourceHandle.Completed += status => { Debug.Log($"Loading custom assets complete. Valid: {status.IsValid()}"); };
        }
        else
        {
            Debug.LogWarning("No custom assets loaded - assuming none have been built yet");
        }

        if(File.Exists(Path.GetFullPath(Path.Combine(Application.dataPath, "..", "modded_catalog.json"))))
        {
            gameAssetResourceHandle = Addressables.LoadContentCatalogAsync(Path.GetFullPath(Path.Combine(Application.dataPath, "..", "modded_catalog.json")), false);
            gameAssetResourceHandle.Completed += status => { Debug.Log($"Loading game assets complete. Valid: {status.IsValid()}"); };
        }
        else
        {
            Debug.LogError("No game assets loaded - Make sure you have built the catalog!");
        }

        knownAssetString = File.ReadAllText(Path.GetFullPath(Path.Combine(Application.dataPath, "..", "known_assets.json")));
        knownAssetMap = Newtonsoft.Json.JsonConvert.DeserializeObject<Dictionary<string, string>>(knownAssetString);
        Debug.Log($"Known Asset list is {System.Text.Encoding.Unicode.GetByteCount(knownAssetString)} bytes in {knownAssetMap.Count} records");    
    }

    public static bool CheckHandlesValid()
    {
        if(customAssetsLoaded)
        {
            return customAssetResourceHandle.IsValid() && gameAssetResourceHandle.IsValid();
        }
        else
        {
            return gameAssetResourceHandle.IsValid();
        }
    }

    [MenuItem("Shipbuilder/Actions/Rebuild Addressables", priority = 51)]
    public static void RebuildAddressables()
    {
        AddressableAssetSettings.BuildPlayerContent();
        // Delay reload so the catalog file is fully written before we try to load it.
        EditorApplication.delayCall += ReloadAssets;
    }

    static int lastNumRoot;
    static void OnHierarchyChanged()
    {
        // While the view is updating, root changes are its own temporary "_temp" objects.
        // Restarting here destroyed the part being cached, so caching never finished.
        if (AddressableRendering.IsUpdating) return;

        if(lastNumRoot != UnityEngine.SceneManagement.SceneManager.GetActiveScene().rootCount)
        {
            ViewRefresh();
        }
    }

    // Called when a view update finishes: refresh if the user added or removed a root object meanwhile.
    public static void CheckRootCountAfterUpdate()
    {
        EditorApplication.delayCall += OnHierarchyChanged;
    }

    static void UnloadAssets()
    {
        customAssetsLoaded = false;

        if (customAssetResourceHandle.IsValid())
        {
            Addressables.RemoveResourceLocator(customAssetResourceHandle.Result);
            Addressables.Release(customAssetResourceHandle);
        }
        if (gameAssetResourceHandle.IsValid())
        {
            Addressables.RemoveResourceLocator(gameAssetResourceHandle.Result);
            Addressables.Release(gameAssetResourceHandle); 
        }

        Addressables.ClearResourceLocators(); 
    }

    sealed class Finalizer {
        ~Finalizer()
        {
            Debug.Log("Unloading");
            LoadGameAssets.UnloadAssets();
        }
    }
}

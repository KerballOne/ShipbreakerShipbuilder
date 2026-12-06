using BBI.Unity.Game;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Experimental.SceneManagement;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.SceneManagement;

public class AddressableRendering : MonoBehaviour
{
    public static List<RenderableMapping> rooms = new List<RenderableMapping>();
    public static List<RenderableMapping> roomOverlaps = new List<RenderableMapping>();
    public static List<JointGizmoData> jointData = new List<JointGizmoData>();
    public static List<JointGizmoData> bakedJointData = new List<JointGizmoData>();

    static bool isUpdating = false;
    static int currentRecursiveDepth = 0;

    static List<GameObject> fakes = new List<GameObject>();

    static Dictionary<string, string> prefabToHardpoint = new Dictionary<string, string>();

    static Dictionary<string, Mesh> meshCache = new Dictionary<string, Mesh>();

    // EditorCache assets made while a part is being copied. They stay in memory until
    // FlushPendingCacheAssets writes them in one batch, instead of one asset import (and one
    // AssetDatabase.Refresh per material) each. Keys are asset paths.
    static Dictionary<string, Mesh> pendingMeshes = new Dictionary<string, Mesh>();
    static Dictionary<string, Material> pendingMaterials = new Dictionary<string, Material>();
    static Dictionary<Material, Dictionary<string, string>> pendingMaterialTextures = new Dictionary<Material, Dictionary<string, string>>();
    static HashSet<string> pendingPngs = new HashSet<string>();

    public class JointGizmoData
    {
        public enum JointType { Root, Standard, CutPoint }
        public Matrix4x4 worldMatrix;
        public Bounds bounds;
        public JointType type;
    }

    public static void ClearView()
    {
        isUpdating = false;

        foreach (var fakePrefab in fakes)
            if (fakePrefab != null)
                DestroyImmediate(fakePrefab.gameObject);
        fakes.Clear();

        // Catch orphaned fakes parented to AddressableLoader wrappers
        foreach (var root in GetActiveRootObjects())
        {
            foreach (var loader in root.GetComponentsInChildren<BBI.Unity.Game.AddressableLoader>(includeInactive: true))
            {
                for (int i = loader.transform.childCount - 1; i >= 0; i--)
                {
                    var child = loader.transform.GetChild(i);
                    if (child.GetComponent<SelectAddressableParent>() != null ||
                        child.GetComponent<FakePrefabDisplay>() != null)
                    {
                        if (!EditorUtility.IsPersistent(child.gameObject) &&
                            !PrefabUtility.IsPartOfPrefabInstance(child.gameObject))
                            DestroyImmediate(child.gameObject);
                    }
                }
            }

            // Destroy leaked _temp wrappers left at scene root by interrupted TryCacheAsset calls
            if (root.name == "_temp")
                DestroyImmediate(root);
        }

        rooms.Clear();
        roomOverlaps.Clear();
        jointData.Clear();
        bakedJointData.Clear();
    }

    public static void ForceResetUpdateFlag() => isUpdating = false;

    // True while UpdateViewList is running. Caching a part adds a temporary "_temp" root to the
    // scene; LoadGameAssets.OnHierarchyChanged uses this to ignore those changes instead of
    // restarting the update (which destroyed the part being cached and looped forever).
    public static bool IsUpdating => isUpdating;

    // Addressables completes its loads from ResourceManager.Update, called by a hidden
    // MonoBehaviour's Update. In edit mode that only runs when the editor repaints or gets input
    // (QueuePlayerLoopUpdate did not help), so an update stalled until the mouse moved.
    // EditorApplication.update keeps ticking while the editor is idle or unfocused, so drive
    // ResourceManager.Update from it directly while an update runs.
    static System.Reflection.MethodInfo resourceManagerUpdate;
    static bool resourceManagerUpdateFailed;
    static double lastPumpTime;

    static void PumpPlayerLoop()
    {
        if (!isUpdating)
        {
            EditorApplication.update -= PumpPlayerLoop;
            return;
        }

        if (resourceManagerUpdateFailed) return;
        try
        {
            if (resourceManagerUpdate == null)
            {
                resourceManagerUpdate = typeof(UnityEngine.ResourceManagement.ResourceManager).GetMethod(
                    "Update",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public,
                    null, new[] { typeof(float) }, null);
                if (resourceManagerUpdate == null)
                {
                    resourceManagerUpdateFailed = true;
                    Debug.LogWarning("[AddressableRendering] ResourceManager.Update(float) not found; move the mouse over the Scene view to keep the view update going");
                    return;
                }
            }

            double now = EditorApplication.timeSinceStartup;
            float delta = lastPumpTime > 0 ? (float)(now - lastPumpTime) : 0f;
            lastPumpTime = now;
            resourceManagerUpdate.Invoke(Addressables.ResourceManager, new object[] { delta });
        }
        catch (System.Exception ex)
        {
            resourceManagerUpdateFailed = true;
            Debug.LogWarning($"[AddressableRendering] Could not drive Addressables updates ({ex.GetBaseException().Message}); move the mouse over the Scene view to keep the view update going");
        }
    }

    // Identifies the newest UpdateViewList call, so an older call that was superseded does not
    // clear the flag while the newer one is still running.
    static int updateRun = 0;

    static GameObject[] GetActiveRootObjects()
    {
        var stage = PrefabStageUtility.GetCurrentPrefabStage();
        if (stage != null)
        {
            var mainRoots = SceneManager.GetActiveScene().GetRootGameObjects();
            var stageRoots = stage.scene.GetRootGameObjects();
            var combined = new GameObject[mainRoots.Length + stageRoots.Length];
            mainRoots.CopyTo(combined, 0);
            stageRoots.CopyTo(combined, mainRoots.Length);
            return combined;
        }
        return SceneManager.GetActiveScene().GetRootGameObjects();
    }

    public async static void UpdateViewList()
    {
        if (isUpdating) return;

        // ClearView resets isUpdating, so it must run before the flag is set.
        ClearView();
        isUpdating = true;
        int thisRun = ++updateRun;
        EditorApplication.update -= PumpPlayerLoop;
        EditorApplication.update += PumpPlayerLoop;

        try
        {
            bool needToRefreshCache = false;
            List<AddressableLoader> addressablesToLoad = new List<AddressableLoader>();
            List<HardPoint> hardPoints = new List<HardPoint>();

            var rootObjects = GetActiveRootObjects();

            foreach (var rootGameObject in rootObjects)
            {
                currentRecursiveDepth = 0;
                if (rootGameObject.TryGetComponent<BBI.Unity.Game.ModuleDefinition>(out var moduleDefinition))
                {
                    foreach (var addressable in rootGameObject.GetComponentsInChildren<BBI.Unity.Game.AddressableLoader>())
                    {
                        addressablesToLoad.Add(addressable);

                        if (string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID($"Assets/EditorCache/{addressable.assetGUID ?? addressable.refs[0]}.prefab")))
                        {
                            needToRefreshCache = true;
                        }
                    }

                    foreach (var hardpoint in rootGameObject.GetComponentsInChildren<HardPoint>())
                    {
                        hardPoints.Add(hardpoint);

                        if (hardpoint.AssetRef != null && string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID($"Assets/EditorCache/{hardpoint.AssetRef.AssetGUID}.prefab")))
                        {
                            needToRefreshCache = true;
                        }
                    }

                    foreach (var room in rootGameObject.GetComponentsInChildren<RoomSubVolumeDefinition>())
                    {
                        rooms.Add(RenderableMapping.RoomMapping(room.transform, false));
                    }

                    foreach (var roomOverlap in rootGameObject.GetComponentsInChildren<RoomOpeningDefinition>())
                    {
                        roomOverlaps.Add(RenderableMapping.RoomMapping(roomOverlap.transform, false));
                    }

                    CollectBakedStructureParts(rootGameObject.transform);

                    if (!needToRefreshCache || LoadGameAssets.CheckHandlesValid())
                    {
                        foreach (var addressable in addressablesToLoad)
                        {
                            try { await LoadAddress(addressable.assetGUID ?? addressable.refs[0], addressable.transform, false, addressable.childPath, addressable.disabledChildren); }
                            catch (System.Exception ex) { Debug.LogError($"[AddressableRendering] Skipped {addressable.assetGUID}: {ex.Message}"); }
                        }

                        foreach (var hardpoint in hardPoints)
                        {
                            try
                            {
                                var assetGUID = await LoadHardpoint(hardpoint);
                                if (!string.IsNullOrEmpty(assetGUID))
                                    await LoadAddress(assetGUID, hardpoint.transform, true);
                            }
                            catch (System.Exception ex) { Debug.LogError($"[AddressableRendering] Skipped hardpoint: {ex.Message}"); }
                        }
                    }
                    else
                    {
                        Debug.Log("Please load the catalogs");
                    }
                }
            }
        }
        catch (System.Exception ex)
        {
            Debug.LogException(ex);
        }
        finally
        {
            if (thisRun == updateRun)
            {
                isUpdating = false;
                // Root changes were ignored while updating; check once more for any made by the user.
                LoadGameAssets.CheckRootCountAfterUpdate();
            }
        }
    }

    async static System.Threading.Tasks.Task<string> LoadHardpoint(HardPoint hardPoint)
    {
        if (hardPoint.AssetRef == null) return string.Empty;
        if (!string.IsNullOrEmpty(AssetDatabase.GUIDToAssetPath(hardPoint.AssetRef.AssetGUID)))
        {
            var moduleEntry = AssetDatabase.LoadAssetAtPath<ModuleListAsset>(AssetDatabase.GUIDToAssetPath(hardPoint.AssetRef.AssetGUID)).Data.ModuleEntryContainer.Data.FirstOrDefault();
            if (moduleEntry == null) return "";
            if (moduleEntry.GetType() == typeof(ModuleEntryDefinition))
            {
                prefabToHardpoint[((ModuleEntryDefinition)moduleEntry).ModuleDefRef.AssetGUID] = hardPoint.AssetRef.AssetGUID;
                return ((ModuleEntryDefinition)moduleEntry).ModuleDefRef.AssetGUID;
            }
        }
        else if (System.IO.File.Exists($"{Application.dataPath}/EditorCache/{hardPoint.AssetRef.AssetGUID}.prefab"))
        {
            return hardPoint.AssetRef.AssetGUID;
        }
        else
        {
            var guid = await LoadHardpointGuidFromModuleListAsset(hardPoint.AssetRef.AssetGUID);
            if (!string.IsNullOrEmpty(guid))
                prefabToHardpoint[guid] = hardPoint.AssetRef.AssetGUID;
            return guid;
        }

        throw new System.Exception("LoadHardpoint");
    }

    async static System.Threading.Tasks.Task<string> LoadHardpointGuidFromModuleListAsset(string moduleListAssetGuid)
    {
        if(string.IsNullOrEmpty(moduleListAssetGuid))
        {
            Debug.LogError($"Missing HardPoint GUID");
            return "";
        }

        UnityEngine.ResourceManagement.AsyncOperations.AsyncOperationHandle<ModuleListAsset> res;
        try
        {
            res = Addressables.LoadAssetAsync<ModuleListAsset>(moduleListAssetGuid);
        }
        catch(System.Exception ex)
        {
            Debug.LogError($"Failed to load GUID {moduleListAssetGuid}");
            Debug.LogError(ex);
            return "";
        }
        await res.Task;

        if (res.IsValid())
        {
            var moduleEntry = res.Result.Data.ModuleEntryContainer.Data.FirstOrDefault();
            if (moduleEntry == null) return "";
            if (moduleEntry.GetType() == typeof(ModuleEntryDefinition))
            {
                return ((ModuleEntryDefinition)moduleEntry).ModuleDefRef.AssetGUID;
            }
            else if (moduleEntry.GetType() == typeof(ModuleEntryList))
            {
                return await LoadHardpointGuidFromModuleListAsset(((ModuleEntryList)moduleEntry).ModuleListRef.AssetGUID);
            }
            else if (moduleEntry.GetType() == typeof(ModuleEntryEmpty))
            {
                return "";
            }
        }

        Debug.LogWarning($"[AddressableRendering] Could not resolve hardpoint GUID {moduleListAssetGuid} (handle valid: {res.IsValid()})");
        return "";
    }

    async static System.Threading.Tasks.Task<GameObject> LoadAddress(string addressRef, Transform parent, bool isHardpoint, string assetPath = "", List<string> disabledChildren = null)
    {
        var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GUIDToAssetPath(addressRef));

        bool treatAsHardpointPosition = isHardpoint;

        // Only treat it as a hardpoint if it's loading from the game files, for some reason?
        if (prefab)
        {
            treatAsHardpointPosition = false;
        }
        else
        {
            prefab = AssetDatabase.LoadAssetAtPath<GameObject>($"Assets/EditorCache/{addressRef + assetPath.Replace("/", "_")}.prefab");
        }

        if (!prefab)
        {
            var locations = Addressables.LoadResourceLocationsAsync(addressRef, typeof(GameObject));
            await locations.Task;

            if (locations.Status != UnityEngine.ResourceManagement.AsyncOperations.AsyncOperationStatus.Succeeded || locations.Result == null || locations.Result.Count == 0)
            {
                Debug.LogError($"[AddressableRendering] No GameObject location for {addressRef}");
                return null;
            }

            var res = Addressables.LoadAssetAsync<GameObject>(locations.Result[0]);
            await res.Task;

            if (res.Status == UnityEngine.ResourceManagement.AsyncOperations.AsyncOperationStatus.Succeeded && res.Result != null)
            {
                GameObject result;

                Vector3 cachedPosition;

                if (string.IsNullOrEmpty(assetPath))
                {
                    result = res.Result;
                    cachedPosition = result.transform.localPosition;
                }
                else
                {
                    result = res.Result.transform.Find(assetPath)?.gameObject;

                    if (result == null)
                    {
                        throw new System.Exception($"Can't find {assetPath} in {addressRef}.");
                    }

                    cachedPosition = result.transform.localPosition;
                    result.transform.localPosition = Vector3.zero;
                }

                if (result.TryGetComponent<BBI.Unity.Game.AddressableLoader>(out var loader))
                {
                    if(currentRecursiveDepth++ < GameRenderWindow.maxLoopDepth)
                    {
                        await LoadAddress(loader.assetGUID ?? loader.refs[0], res.Result.transform, false, loader.childPath, loader.disabledChildren);
                    }
                    currentRecursiveDepth--;
                }

                await TryCacheAsset(addressRef, result, treatAsHardpointPosition, addressRef + assetPath.Replace("/", "_"));

                // Collect StructurePart data from the loaded game asset (result.localPosition is 0 here,
                // correctly treating the result as anchored at the parent wrapper's world position).
                if (parent != null && !EditorUtility.IsPersistent(parent.gameObject))
                    CollectStructurePartData(result.transform, parent.localToWorldMatrix, true);

                result.transform.localPosition = cachedPosition;

                foreach (var hardpoint in result.GetComponentsInChildren<HardPoint>())
                {
                    var assetGUID = await LoadHardpoint(hardpoint);
                    if (!string.IsNullOrEmpty(assetGUID))
                    {
                        if(currentRecursiveDepth++ < GameRenderWindow.maxLoopDepth)
                        {
                            await LoadAddress(assetGUID, hardpoint.transform, treatAsHardpointPosition);
                        }
                        currentRecursiveDepth--;
                    }
                }

                return res.Result;
            }
            else
            {
                Debug.LogError($"[AddressableRendering] Failed to load {addressRef}: status={res.Status} exception={res.OperationException?.Message}");
                return null;
            }
        }
        else if (parent != null && !EditorUtility.IsPersistent(parent.gameObject))
        {
            var temp = Instantiate(prefab, parent);
            temp.name = !string.IsNullOrEmpty(assetPath) ? assetPath : addressRef;
            temp.hideFlags = HideFlags.DontSave;

            if (treatAsHardpointPosition)
                temp.transform.GetChild(0).localPosition = Vector3.zero;

            foreach (var room in temp.GetComponentsInChildren<RoomSubVolumeDefinition>())
            {
                rooms.Add(RenderableMapping.RoomMapping(room.transform, treatAsHardpointPosition));
            }

            foreach (var roomOverlap in temp.GetComponentsInChildren<RoomOpeningDefinition>())
            {
                roomOverlaps.Add(RenderableMapping.RoomMapping(roomOverlap.transform, treatAsHardpointPosition));
            }

            // Collect joint data from FakeStructurePart components baked into the EditorCache prefab.
            foreach (var fsp in temp.GetComponentsInChildren<FakeStructurePart>(true))
            {
                jointData.Add(new JointGizmoData
                {
                    worldMatrix = fsp.transform.localToWorldMatrix,
                    bounds = fsp.localColliderBounds,
                    type = (JointGizmoData.JointType)fsp.type
                });
            }

            if (disabledChildren != null)
            {
                foreach (var disabledChild in disabledChildren)
                {
                    var found = new List<GameObject>();
                    CollectChildrenByPath(temp.transform, disabledChild, found);
                    foreach (var go in found)
                        if (go != null) GameObject.DestroyImmediate(go);
                }
            }

            temp.AddComponent<FakePrefabDisplay>();
            fakes.Add(temp);

            if (isHardpoint)
            {
                foreach (var hardpoint in temp.GetComponentsInChildren<FakeHardpoint>())
                {
                    if (hardpoint == null) continue;
                    if (currentRecursiveDepth++ < GameRenderWindow.maxLoopDepth)
                        await LoadAddress(hardpoint.AssetGUID, hardpoint.transform, true);
                    currentRecursiveDepth--;
                }
            }
        }

        return prefab;
    }

    // Collects baked StructureParts (e.g. InvisibleJoints) directly in the scene hierarchy,
    // skipping subtrees rooted at AddressableLoader since those are covered by EditorCache FakeStructureParts.
    // Collects all matches for a disabled child entry into results.
    // '/' in path = walk from root step by step (precise). No '/' = collect all matching anywhere in subtree.
    static void CollectChildrenByPath(Transform root, string path, List<GameObject> results)
    {
        if (!path.Contains("/"))
        {
            CollectChildrenRecursive(root, path, results);
            return;
        }

        var parts = path.Split('/');
        Transform current = root;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            Transform next = null;
            foreach (Transform child in current)
            {
                if (child.name.StartsWith(parts[i])) { next = child; break; }
            }
            if (next == null) return;
            current = next;
        }
        string leaf = parts[parts.Length - 1];
        foreach (Transform child in current)
            if (child.name.StartsWith(leaf))
                results.Add(child.gameObject);
    }

    static void CollectChildrenRecursive(Transform t, string namePrefix, List<GameObject> results)
    {
        foreach (Transform child in t)
        {
            if (child.name.StartsWith(namePrefix))
                results.Add(child.gameObject);
            else
                CollectChildrenRecursive(child, namePrefix, results);
        }
    }

    static void CollectBakedStructureParts(Transform t)
    {
        if (t.TryGetComponent<BBI.Unity.Game.AddressableLoader>(out _)) return;

        if (t.TryGetComponent<InvisibleJointMarker>(out _) && t.TryGetComponent<StructurePart>(out _))
        {
            Bounds bounds = new Bounds(Vector3.zero, Vector3.one * 0.05f);
            if (t.TryGetComponent<MeshCollider>(out var mc) && mc.sharedMesh != null)
                bounds = mc.sharedMesh.bounds;
            else if (t.TryGetComponent<BoxCollider>(out var bc))
                bounds = new Bounds(bc.center, bc.size);

            bakedJointData.Add(new JointGizmoData
            {
                worldMatrix = t.localToWorldMatrix,
                bounds = bounds,
                type = JointGizmoData.JointType.Standard
            });
        }

        foreach (Transform child in t)
            CollectBakedStructureParts(child);
    }

    // Traverses the game prefab hierarchy (not in scene) and collects StructurePart data into jointData.
    // parentWorld is the local-to-world matrix of the ancestor scene transform (AddressableLoader wrapper).
    static void CollectStructurePartData(Transform t, Matrix4x4 parentWorld, bool isRoot)
    {
        var world = parentWorld * Matrix4x4.TRS(t.localPosition, t.localRotation, t.localScale);

        if (t.TryGetComponent<StructurePart>(out _))
        {
            Bounds bounds = new Bounds(Vector3.zero, Vector3.one * 0.1f);
            if (t.TryGetComponent<MeshCollider>(out var mc) && mc.sharedMesh != null)
                bounds = mc.sharedMesh.bounds;
            else if (t.TryGetComponent<BoxCollider>(out var bc))
                bounds = new Bounds(bc.center, bc.size);

            var jtype = isRoot ? JointGizmoData.JointType.Root
                      : t.name.IndexOf("cutpoint", System.StringComparison.OrdinalIgnoreCase) >= 0
                        ? JointGizmoData.JointType.CutPoint
                        : JointGizmoData.JointType.Standard;

            jointData.Add(new JointGizmoData { worldMatrix = world, bounds = bounds, type = jtype });
        }

        foreach (Transform child in t)
            CollectStructurePartData(child, world, false);
    }

    static int count = 0;
    async static System.Threading.Tasks.Task TryCacheAsset(string address, GameObject obj, bool isHardpoint, string cachePath)
    {
        count = 0;
        var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GUIDToAssetPath(address)) ?? AssetDatabase.LoadAssetAtPath<GameObject>($"Assets/EditorCache/{cachePath}.prefab");

        if (!prefab)
        {
            // Use a temporary wrapper so CloneMeshTree's root node becomes the prefab root
            var tempWrapper = new GameObject("_temp");
            await CloneMeshTree(address, obj.transform, tempWrapper.transform, cachePath, true);

            // Write this part's new meshes, materials and textures before the prefab that uses them.
            FlushPendingCacheAssets();

            if (tempWrapper.transform.childCount > 0)
            {
                var prefabRoot = tempWrapper.transform.GetChild(0).gameObject;
                prefabRoot.transform.SetParent(null);
                PrefabUtility.SaveAsPrefabAsset(prefabRoot, $"Assets/EditorCache/{cachePath}.prefab");
                DestroyImmediate(prefabRoot);
            }
            DestroyImmediate(tempWrapper);
            prefab = AssetDatabase.LoadAssetAtPath<GameObject>($"Assets/EditorCache/{cachePath}.prefab");
        }

        if (isHardpoint)
        {
            var hardpointPrefab = AssetDatabase.LoadAssetAtPath<GameObject>($"Assets/EditorCache/{prefabToHardpoint[address]}.prefab");

            if (!hardpointPrefab)
            {
                var tempGO = (GameObject)PrefabUtility.InstantiatePrefab(prefab);
                PrefabUtility.SaveAsPrefabAsset(tempGO, $"Assets/EditorCache/{prefabToHardpoint[address]}.prefab");
                DestroyImmediate(tempGO);
            }
        }

        foreach (var hardpoint in prefab.GetComponentsInChildren<FakeHardpoint>())
        {
            if (hardpoint == null) continue;
            await LoadAddress(hardpoint.AssetGUID, hardpoint.transform, isHardpoint);
        }
    }

    private async static System.Threading.Tasks.Task CloneMeshTree(string address, Transform inTransform, Transform outParent, string cachePath, bool isRoot = false)
    {
        var newPrefabChild = new GameObject(inTransform.name);
        newPrefabChild.transform.parent = outParent;
        newPrefabChild.transform.localPosition = inTransform.localPosition;
        newPrefabChild.transform.localRotation = inTransform.localRotation;
        newPrefabChild.transform.localScale = inTransform.localScale;
        newPrefabChild.AddComponent<SelectAddressableParent>().sourceGUID = address;
        foreach (Transform child in inTransform)
        {
            await CloneMeshTree(address, child, newPrefabChild.transform, cachePath);
        }

        var meshPath = $"Assets/EditorCache/";

        if (inTransform.TryGetComponent<MeshRenderer>(out var meshRenderer) && inTransform.TryGetComponent<MeshFilter>(out var meshFilter) && meshFilter.sharedMesh != null)
        {
            // TODO: Is this stable enough?
            var dataArray = Mesh.AcquireReadOnlyMeshData(meshFilter.sharedMesh);
//
            var meshHashText = "";
            for(int i = 0; i < dataArray.Length; i++)
            {
                if(dataArray[i].vertexCount == 0) continue;

                var data = dataArray[i];
                meshHashText += Hash128.Compute(ref data).ToString();
            }
            dataArray.Dispose();

            var meshAssetPath = $"{meshPath}{meshHashText}.asset";
            if (!meshCache.TryGetValue(meshHashText, out var cachedMesh) || cachedMesh == null)
            {
                cachedMesh = System.IO.File.Exists($"{Application.dataPath}/EditorCache/{meshHashText}.asset")
                    ? AssetDatabase.LoadAssetAtPath<Mesh>(meshAssetPath)
                    : null;
                if (cachedMesh == null)
                {
                    // New mesh: written with the rest of this part in FlushPendingCacheAssets.
                    cachedMesh = Instantiate(meshFilter.sharedMesh);
                    pendingMeshes[meshAssetPath] = cachedMesh;
                }
                meshCache[meshHashText] = cachedMesh;
            }
            newPrefabChild.AddComponent<MeshFilter>().sharedMesh = cachedMesh;

            MeshRenderer newRenderer = newPrefabChild.AddComponent<MeshRenderer>();
            newRenderer.sharedMaterials = meshRenderer.sharedMaterials.Select((mat, matIndex) => CloneMaterial(mat)).ToArray();

            count++;
        }

        if (inTransform.TryGetComponent<RoomSubVolumeDefinition>(out var roomVolume))
        {
            var newRoomVolume = newPrefabChild.AddComponent<RoomSubVolumeDefinition>();
            EditorUtility.CopySerialized(roomVolume, newRoomVolume);
        }

        if (inTransform.TryGetComponent<RoomOpeningDefinition>(out var roomOpening))
        {
            var newRoomOpening = newPrefabChild.AddComponent<RoomOpeningDefinition>();
            EditorUtility.CopySerialized(roomOpening, newRoomOpening);
        }

        if (inTransform.TryGetComponent<HardPoint>(out var hardPoint) && hardPoint.gameObject.activeSelf)
        {
            var assetGUID = await LoadHardpoint(hardPoint);
            if (!string.IsNullOrEmpty(assetGUID))
            {
                var newHardpoint = newPrefabChild.AddComponent<FakeHardpoint>();
                newHardpoint.AssetGUID = assetGUID;
            }
        }

        // Bake StructurePart collider data into the EditorCache prefab for joint visualization.
        if (inTransform.TryGetComponent<StructurePart>(out _))
        {
            Bounds colliderBounds = new Bounds(Vector3.zero, Vector3.one * 0.1f);
            if (inTransform.TryGetComponent<MeshCollider>(out var mc) && mc.sharedMesh != null)
                colliderBounds = mc.sharedMesh.bounds;
            else if (inTransform.TryGetComponent<BoxCollider>(out var bc))
                colliderBounds = new Bounds(bc.center, bc.size);

            var fsp = newPrefabChild.AddComponent<FakeStructurePart>();
            fsp.localColliderBounds = colliderBounds;
            fsp.type = inTransform.name.IndexOf("cutpoint", System.StringComparison.OrdinalIgnoreCase) >= 0
                       ? FakeStructurePart.JointType.CutPoint
                       : FakeStructurePart.JointType.Standard;
        }

        // Bake Root marker for independent jointing units (MandatoryJointContainer), regardless
        // of whether this node also has a StructurePart. Island detection uses this to split parts.
        if (!isRoot && inTransform.TryGetComponent<BBI.Unity.Game.MandatoryJointContainer>(out _))
        {
            var existing = newPrefabChild.GetComponent<FakeStructurePart>();
            if (existing != null)
                existing.type = FakeStructurePart.JointType.Root;
            else
            {
                var fsp = newPrefabChild.AddComponent<FakeStructurePart>();
                fsp.localColliderBounds = new Bounds(Vector3.zero, Vector3.one * 0.1f);
                fsp.type = FakeStructurePart.JointType.Root;
            }
        }
    }

    static Texture2D DuplicateTexture(Texture2D source)
    {
        RenderTexture renderTex = RenderTexture.GetTemporary(
                    source.width,
                    source.height,
                    0,
                    RenderTextureFormat.Default,
                    RenderTextureReadWrite.sRGB);

        Graphics.Blit(source, renderTex);
        RenderTexture previous = RenderTexture.active;
        RenderTexture.active = renderTex;
        Texture2D readableText = new Texture2D(source.width, source.height);
        readableText.ReadPixels(new Rect(0, 0, renderTex.width, renderTex.height), 0, 0);
        readableText.Apply();
        RenderTexture.active = previous;
        RenderTexture.ReleaseTemporary(renderTex);
        return readableText;
    }

    static Material CloneMaterial(Material material)
    {
        var matPath = $"EditorCache/{material.ComputeCRC()}.mat";
        var matAssetPath = $"Assets/{matPath}";

        // Already made for an earlier node or part and not yet written to disk.
        if (pendingMaterials.TryGetValue(matAssetPath, out var pendingMaterial) && pendingMaterial != null)
            return pendingMaterial;

        if (!System.IO.File.Exists($"{Application.dataPath}/{matPath}"))
        {
            // Texture property -> PNG asset path. The textures are assigned in FlushPendingCacheAssets,
            // once all new PNGs have been imported together.
            Dictionary<string, string> validTextures = new Dictionary<string, string>();

            foreach (var textureName in material.GetTexturePropertyNames())
            {
                if(material.GetTexture(textureName) is Texture2D)
                {
                    var orgTexture = (Texture2D)material.GetTexture(textureName);
                    if (orgTexture != null)
                    {
                        Texture2D newTexture = DuplicateTexture(orgTexture);
                        var pngName = newTexture.imageContentsHash.ToString();
                        var pngAssetPath = $"Assets/EditorCache/{pngName}.png";
                        if (!System.IO.File.Exists($"{Application.dataPath}/EditorCache/{pngName}.png"))
                            System.IO.File.WriteAllBytes($"{Application.dataPath}/EditorCache/{pngName}.png", newTexture.EncodeToPNG());
                        DestroyImmediate(newTexture);

                        if (string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(pngAssetPath)))
                            pendingPngs.Add(pngAssetPath);

                        validTextures[textureName] = pngAssetPath;
                    }
                }
            }

            Material tempMaterial;
            switch (material.shader.name)
            {
                case "_Lynx/Surface/HDRP/Lit":
                    tempMaterial = new Material(Shader.Find("Fake/_Lynx/Surface/HDRP/Lit"));
                    tempMaterial.CopyPropertiesFromMaterial(material);
                    break;
                default:
                    tempMaterial = new Material(Shader.Find("HDRP/Lit")); // Unknown material, use the default
                    Debug.LogWarning($"Unknown shader {material.shader.name}");
                    break;
            }

            tempMaterial.enableInstancing = true;

            // Written with the rest of this part in FlushPendingCacheAssets.
            pendingMaterials[matAssetPath] = tempMaterial;
            pendingMaterialTextures[tempMaterial] = validTextures;
            return tempMaterial;
        }

        return AssetDatabase.LoadAssetAtPath<Material>(matAssetPath);
    }

    // Writes the EditorCache meshes, materials and textures made since the last flush: new PNGs
    // are imported in one batch, then materials get their textures, then all meshes and materials
    // are created in one batch. Must run before a prefab that uses them is saved.
    static void FlushPendingCacheAssets()
    {
        if (pendingPngs.Count > 0)
        {
            AssetDatabase.StartAssetEditing();
            try
            {
                foreach (var png in pendingPngs)
                    AssetDatabase.ImportAsset(png);
            }
            finally
            {
                AssetDatabase.StopAssetEditing();
            }
            pendingPngs.Clear();
        }

        if (pendingMeshes.Count == 0 && pendingMaterials.Count == 0)
            return;

        foreach (var entry in pendingMaterialTextures)
        {
            if (entry.Key == null) continue;
            foreach (var texture in entry.Value)
            {
                var loaded = AssetDatabase.LoadAssetAtPath<Texture2D>(texture.Value);
                if (loaded == null)
                    Debug.LogWarning($"[AddressableRendering] Cached texture {texture.Value} did not import");
                entry.Key.SetTexture(texture.Key, loaded);
            }
        }

        AssetDatabase.StartAssetEditing();
        try
        {
            foreach (var mesh in pendingMeshes)
                if (mesh.Value != null && !AssetDatabase.Contains(mesh.Value) && !System.IO.File.Exists(mesh.Key))
                    AssetDatabase.CreateAsset(mesh.Value, mesh.Key);

            foreach (var material in pendingMaterials)
                if (material.Value != null && !AssetDatabase.Contains(material.Value) && !System.IO.File.Exists(material.Key))
                    AssetDatabase.CreateAsset(material.Value, material.Key);
        }
        finally
        {
            AssetDatabase.StopAssetEditing();
        }

        foreach (var mesh in pendingMeshes)
            if (mesh.Value != null && !AssetDatabase.Contains(mesh.Value))
                Debug.LogWarning($"[AddressableRendering] Cached mesh {mesh.Key} was not saved; the part's prefab will be missing it");
        foreach (var material in pendingMaterials)
            if (material.Value != null && !AssetDatabase.Contains(material.Value))
                Debug.LogWarning($"[AddressableRendering] Cached material {material.Key} was not saved; the part's prefab will be missing it");

        pendingMeshes.Clear();
        pendingMaterials.Clear();
        pendingMaterialTextures.Clear();
    }

    public class RenderableMapping
    {
        public Mesh mesh;
        public Material[] mats;
        public Transform parent;
        public Vector3 offset;
        public Quaternion rotation;
        public Vector3 scale;

        private RenderableMapping() { }

        public static RenderableMapping AddressableMapping(Mesh _mesh, Material[] _mats, Transform _parent, Transform _offsetParent, Transform _offset, bool _hardpoint)
        {
            return new RenderableMapping()
            {
                mesh = _mesh,
                mats = _mats,
                parent = _parent,
                offset = _hardpoint ? _offset.position - _offsetParent.GetChild(0).position : _offset.position,
                rotation = _offset.rotation,
                scale = _offset.lossyScale
            };
        }

        public static RenderableMapping AddressableHardpointMapping(Mesh _mesh, Material[] _mats, Transform _parent, Transform _offsetParent, Transform _offset)
        {
            return new RenderableMapping()
            {
                mesh = _mesh,
                mats = _mats,
                parent = _parent,
                offset = _offsetParent.position + _offset.position,
                rotation = _offsetParent.rotation * _offset.rotation,
                scale = Vector3.Scale(_offsetParent.lossyScale, _offset.lossyScale)
            };
        }

        public static RenderableMapping RoomMapping(Transform _parent, bool _hardpoint)
        {
            return new RenderableMapping()
            {
                parent = _parent
            };
        }
    }
}

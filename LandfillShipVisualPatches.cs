using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Mafi;
using Mafi.Core;
using Mafi.Core.Buildings.Cargo.Ships;
using Mafi.Core.Buildings.Cargo.Ships.Modules;
using Mafi.Core.Terrain;
using Mafi.Unity;
using UnityEngine;

namespace LandfillShip;

/// <summary>
/// Uses the single dredger prefab (v2: vanilla T4 hull, open hopper hold, bow rainbow nozzle)
/// instead of the vanilla front/rear/module visuals; on hydrogen, the cut dredger plus the vanilla hydrogen ends.
/// </summary>
internal static class LandfillShipVisualPatches {
    internal static readonly string[] CargoStageNames = {
        "CargoPile_Continuous", "CargoPile_Fill_025", "CargoPile_Fill_050",
        "CargoPile_Fill_075", "CargoPile_Full_100"
    };
    internal const string NozzleYawName = "Nozzle_Yaw";
    internal const string NozzlePitchName = "Nozzle_Pitch";
    internal const string NozzleMuzzleName = "Nozzle_Muzzle";

    private static Type s_cargoShipMbType;
    private static FieldInfo s_shipField;
    private static FieldInfo s_modulesField;
    private static FieldInfo s_assetsDbField;
    private static Material s_vanillaHullMaterial;
    private static Material s_cargoMaterial;
    private static Material s_oceanMaskMaterial;
    private static Mesh s_oceanMaskMesh;
    private const string VanillaLooseModulePrefab = "Assets/Base/Ships/CargoShip/CargoShipModule_Loose.prefab";
    private static readonly System.Collections.Generic.Dictionary<int, string> s_visualDebug =
        new System.Collections.Generic.Dictionary<int, string>();
    private static int s_initializeCalls;
    private static int s_renderUpdateCalls;
    private static string s_patchTargets = "not initialized";
    private static string s_materialState = "not applied";

    internal static void Apply(Harmony harmony) {
        s_cargoShipMbType = AccessTools.TypeByName("Mafi.Unity.Entities.Ships.CargoShipMb")
            ?? throw new TypeLoadException("Mafi.Unity.Entities.Ships.CargoShipMb");
        const BindingFlags instanceField = BindingFlags.Instance | BindingFlags.NonPublic;
        s_shipField = s_cargoShipMbType.GetField("m_cargoShip", instanceField)
            ?? throw new MissingFieldException(s_cargoShipMbType.FullName, "m_cargoShip");
        s_modulesField = s_cargoShipMbType.GetField("m_modulesMb", instanceField)
            ?? throw new MissingFieldException(s_cargoShipMbType.FullName, "m_modulesMb");
        s_assetsDbField = s_cargoShipMbType.GetField("m_assetsDb", instanceField);

        const BindingFlags declaredInstance = BindingFlags.Instance | BindingFlags.Public
            | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        MethodInfo initialize = s_cargoShipMbType.GetMethod("Initialize", declaredInstance)
            ?? throw new MissingMethodException(s_cargoShipMbType.FullName, "Initialize");
        MethodInfo renderUpdate = s_cargoShipMbType.GetMethod("RenderUpdate", declaredInstance)
            ?? throw new MissingMethodException(s_cargoShipMbType.FullName, "RenderUpdate");
        MethodInfo createModule = s_cargoShipMbType.GetMethod("createModuleForSlot", declaredInstance)
            ?? throw new MissingMethodException(s_cargoShipMbType.FullName, "createModuleForSlot");
        s_patchTargets = $"{initialize}; {renderUpdate}; {createModule}";
        harmony.Patch(initialize, postfix: new HarmonyMethod(typeof(LandfillShipVisualPatches), nameof(OnInitialized)));
        harmony.Patch(renderUpdate, postfix: new HarmonyMethod(typeof(LandfillShipVisualPatches), nameof(OnRenderUpdate)));
        harmony.Patch(createModule, postfix: new HarmonyMethod(typeof(LandfillShipVisualPatches), nameof(OnModuleCreated)));
    }

    private static void SetDebug(int shipId, string state) {
        lock (s_visualDebug) s_visualDebug[shipId] = state;
    }

    /// <summary>World point where the stream lands: the dump tile's centre, at sea level or the ground if higher.</summary>
    internal static Vector3 TargetWorldPoint(CargoShipV2 ship, Tile2i tile) {
        TerrainManager terrain = ship.Context.TerrainManager;
        Tile2iAndIndex extended = terrain.ExtendTileIndex(tile);
        HeightTilesF ground = terrain.GetHeight(extended.Index);
        Vector3 point = new Tile3f((tile.X + 0.5f).ToFix32(), (tile.Y + 0.5f).ToFix32(), ground.Value).ToVector3();
        point.y = Mathf.Max(point.y, HeightTilesF.Zero.ToUnityUnits());
        return point;
    }

    private static void OnInitialized(MonoBehaviour __instance, CargoShipV2 __0) {
        System.Threading.Interlocked.Increment(ref s_initializeCalls);
        CargoShipV2 cargoShip = __0;
        if (cargoShip.Prototype.Id != LandfillShipIds.Ship) return;
        Transform shipRoot = __instance.transform;
        Transform yaw = shipRoot.GetComponentsInChildren<Transform>(true).FirstOrDefault(t => t.name == NozzleYawName);
        Transform model = yaw;
        while (model != null && model.parent != shipRoot) model = model.parent;
        if (model == null) {
            SetDebug(cargoShip.Id.Value, "dredger model missing; children="
                + string.Join(", ", shipRoot.Cast<Transform>().Select(t => t.name)));
            Log.Error("LandfillShip: custom dredger prefab (Nozzle_Yaw) was not found under CargoShipMb.");
            return;
        }
        // CargoShipMb puts the "front" prefab at +L/2; the dredger model is authored around the ship centre.
        model.localPosition = Vector3.zero;
        model.localRotation = Quaternion.identity;
        AssetsDb assetsDb = s_assetsDbField?.GetValue(__instance) as AssetsDb;
        AttachHydrogenEnds(cargoShip, shipRoot, model, assetsDb);
        PrepareStackerParts(assetsDb);
        ApplyModelMaterials(model, assetsDb);
        LandfillShipStackerParts.Attach(model, yaw);
        if (s_oceanMaskMaterial == null && assetsDb != null
            && assetsDb.TryGetSharedPrefab(VanillaLooseModulePrefab, out GameObject looseModule, true)) {
            CaptureOceanMask(looseModule);
        }
        LandfillShipVisualsMb visuals = __instance.gameObject.AddComponent<LandfillShipVisualsMb>();
        visuals.Initialize(cargoShip, model);
        HideVanillaModules(__instance);
        visuals.EnsureOceanMask();
        Log.Info($"LandfillShip: dredger v2 visuals attached to ship #{cargoShip.Id.Value}; materials: {s_materialState}");
    }

    /// <summary>Half the hull length between the vanilla bow and stern joints (eight 10 m module slots).</summary>
    private const float HalfHullLength = 40f;

    /// <summary>Hydrogen model's bow: the vanilla hydrogen bow mesh without its forecastle mast, at the bow joint.</summary>
    private const string HydrogenFrontRendererName = "H2_Front";
    private static Material s_vanillaHydrogenMaterial;

    /// <summary>
    /// Hydrogen fuel: the model is the dredger with its ends cut off plus the mast-less hydrogen bow (H2_Front).
    /// CargoShipMb placed the vanilla hydrogen stern (BackPrefabPath, which also drives the engine particles) for a
    /// one-slot ship; move it to the stern joint. The bow gets the vanilla hydrogen ship material.
    /// </summary>
    private static void AttachHydrogenEnds(CargoShipV2 ship, Transform shipRoot, Transform model, AssetsDb assetsDb) {
        if (ship.Prototype.GetGraphicsFor(ship.FuelProto).FrontPrefabPath != LandfillShipData.HydrogenPrefabPath) return;
        Transform rear = shipRoot.Cast<Transform>().FirstOrDefault(t => t != model
            && t.GetComponentsInChildren<Transform>(true).Any(c => c.name == "RearEngineParticles"));
        if (rear != null) rear.localPosition = new Vector3(-HalfHullLength, 0f, 0f);
        else Log.Warning("LandfillShip: hydrogen stern not found under the ship");
        if (assetsDb == null) return;

        Renderer bow = model.GetComponentsInChildren<Renderer>(true).FirstOrDefault(r => r.name == HydrogenFrontRendererName);
        if (s_vanillaHydrogenMaterial == null
            && assetsDb.TryGetSharedPrefab(LandfillShipData.VanillaHydrogenFrontPrefabPath, out GameObject vanillaFront)) {
            s_vanillaHydrogenMaterial = vanillaFront.GetComponentsInChildren<Renderer>(true)
                .SelectMany(r => r.sharedMaterials).FirstOrDefault(m => m != null);
        }
        if (bow != null && s_vanillaHydrogenMaterial != null) {
            Material[] slots = bow.sharedMaterials;
            for (int i = 0; i < slots.Length; i++) slots[i] = s_vanillaHydrogenMaterial;
            bow.sharedMaterials = slots;
        } else if (bow == null) {
            // Older bundle without the mast-less bow: fall back to the vanilla hydrogen bow.
            GameObject front = assetsDb.GetClonedPrefabOrEmptyGo(LandfillShipData.VanillaHydrogenFrontPrefabPath);
            front.transform.SetParent(shipRoot, false);
            // Keep the prefab's own root rotation, as CargoShipMb does for the vanilla ends.
            front.transform.localPosition = new Vector3(HalfHullLength, 0f, 0f);
            Log.Warning("LandfillShip: H2_Front missing from the hydrogen model; using the vanilla hydrogen bow");
        } else {
            Log.Warning("LandfillShip: vanilla hydrogen ship material not found; the hydrogen bow keeps its bundle material");
        }
        Log.Info($"LandfillShip: hydrogen bow and stern attached to ship #{ship.Id.Value} (stern found: {rear != null}, " +
            $"bow material: {s_vanillaHydrogenMaterial?.name ?? "none"})");
    }

    /// <summary>
    /// The bundle carries Unity "Standard" fallback materials. The game renders ships with Mafi/Standard,
    /// so reuse the vanilla T4 hull material (same CargoShip atlas the model is UV-mapped to) and derive
    /// the cargo material from it.
    /// </summary>
    private static void ApplyModelMaterials(Transform model, AssetsDb assetsDb) {
        if (s_vanillaHullMaterial == null && assetsDb != null
            && assetsDb.TryGetSharedPrefab(LandfillShipData.VanillaFrontPrefabPath, out GameObject front)) {
            s_vanillaHullMaterial = front.GetComponentsInChildren<Renderer>(true)
                .SelectMany(r => r.sharedMaterials)
                .FirstOrDefault(m => m != null && m.name.StartsWith("CargoShip", StringComparison.Ordinal));
        }
        if (s_vanillaHullMaterial == null) {
            s_materialState = "vanilla CargoShip material not found; using bundle fallback";
            Log.Warning("LandfillShip: " + s_materialState + " (" + LandfillShipData.VanillaFrontPrefabPath + ")");
            return;
        }

        if (s_sorterMaterial == null && assetsDb != null
            && assetsDb.TryGetSharedPrefab(SorterPrefabPath, out GameObject sorterPrefab)) {
            s_sorterMaterial = sorterPrefab.GetComponentsInChildren<Renderer>(true)
                .Select(r => r.sharedMaterial)
                .FirstOrDefault(m => m != null && m.name.StartsWith("OreSorter", StringComparison.Ordinal));
        }
        if (s_sorterMaterial == null) {
            Log.Warning("LandfillShip: OreSorter material not found (" + SorterPrefabPath + "); hoppers keep the bundle fallback");
        }
        int hull = 0, cargo = 0, stacker = 0, sorter = 0;
        foreach (Renderer renderer in model.GetComponentsInChildren<Renderer>(true)) {
            if (renderer.name == HydrogenFrontRendererName) continue;  // set by AttachHydrogenEnds
            bool isCargo = renderer.name.StartsWith("CargoPile_", StringComparison.Ordinal);
            Material replacement;
            if (renderer.name == HopperRendererName) {
                if (s_sorterMaterial == null) continue;
                replacement = s_sorterMaterial;
                sorter++;
            } else if (LandfillShipStackerParts.Material != null
                && Array.IndexOf(LandfillShipStackerParts.StyledRenderers, renderer.name) >= 0) {
                replacement = LandfillShipStackerParts.Material;
                stacker++;
            } else if (isCargo) {
                if (s_cargoMaterial == null) s_cargoMaterial = CreateCargoMaterial(renderer.sharedMaterial);
                replacement = s_cargoMaterial;
                cargo++;
            } else {
                replacement = s_vanillaHullMaterial;
                hull++;
            }
            Material[] slots = renderer.sharedMaterials;
            for (int i = 0; i < slots.Length; i++) slots[i] = replacement;
            renderer.sharedMaterials = slots;
        }
        s_materialState = $"hull={hull}x '{s_vanillaHullMaterial.name}' [{s_vanillaHullMaterial.shader.name}], cargo={cargo}x [{s_cargoMaterial?.shader.name}], stacker={stacker}x, sorter={sorter}x";
    }

    private static bool s_stackerPrepareTried;
    // Hopper slopes are UV-mapped to the Ore Sorter T1 atlas (its feed bin's perforated grate).
    private const string SorterPrefabPath = "Assets/Base/Buildings/OreSorterT1.prefab";
    private const string HopperRendererName = "Hold_Hoppers";
    private static Material s_sorterMaterial;

    private static void PrepareStackerParts(AssetsDb assetsDb) {
        if (LandfillShipStackerParts.IsPrepared || s_stackerPrepareTried || assetsDb == null) return;
        s_stackerPrepareTried = true;
        string error = assetsDb.TryGetSharedPrefab(LandfillShipStackerParts.StackerPrefabPath, out GameObject stacker)
            ? LandfillShipStackerParts.Prepare(stacker)
            : "prefab " + LandfillShipStackerParts.StackerPrefabPath + " not found";
        if (error != null) {
            Log.Warning("LandfillShip: Stacker drive-house parts unavailable: " + error);
        } else {
            Log.Info($"LandfillShip: Stacker drive house cut out ({LandfillShipStackerParts.DriveHouseSize}), material '{LandfillShipStackerParts.Material.name}'");
        }
    }

    private static Material CreateCargoMaterial(Material bundleCargo) {
        var material = new Material(s_vanillaHullMaterial) { name = "LandfillShip_Cargo" };
        Texture albedo = bundleCargo != null && bundleCargo.HasProperty("_MainTex") ? bundleCargo.GetTexture("_MainTex") : null;
        material.SetTexture("_MainTex", albedo);
        material.SetTextureScale("_MainTex", Vector2.one);
        material.SetTextureOffset("_MainTex", Vector2.zero);
        material.SetColor("_Color", Color.white);
        if (material.HasProperty("_BumpMap")) material.SetTexture("_BumpMap", null);
        if (material.HasProperty("_MetallicGlossMap")) material.SetTexture("_MetallicGlossMap", null);
        if (material.HasProperty("_EmissionMap")) material.SetTexture("_EmissionMap", null);
        material.DisableKeyword("_NORMALMAP");
        material.DisableKeyword("_METALLICGLOSSMAP");
        material.DisableKeyword("_EMISSION");
        if (material.HasProperty("_Metallic")) material.SetFloat("_Metallic", 0f);
        if (material.HasProperty("_Glossiness")) material.SetFloat("_Glossiness", 0.08f);
        return material;
    }

    private static void OnRenderUpdate(MonoBehaviour __instance, GameTime __0) {
        System.Threading.Interlocked.Increment(ref s_renderUpdateCalls);
        if (s_shipField.GetValue(__instance) is not CargoShipV2 ship || ship.Prototype.Id != LandfillShipIds.Ship) return;
        __instance.GetComponent<LandfillShipVisualsMb>()?.RenderUpdateVisuals(__0);
    }

    private static void OnModuleCreated(MonoBehaviour __instance, int moduleIndex) {
        if (s_shipField.GetValue(__instance) is not CargoShipV2 ship || ship.Prototype.Id != LandfillShipIds.Ship) return;
        if (s_modulesField.GetValue(__instance) is not IEnumerable modules) return;
        object module = modules.Cast<object>().ElementAtOrDefault(moduleIndex);
        if (module is Component component) HideRenderers(component);
        __instance.GetComponent<LandfillShipVisualsMb>()?.EnsureOceanMask();
    }

    private static void HideVanillaModules(MonoBehaviour instance) {
        if (s_modulesField.GetValue(instance) is not IEnumerable modules) return;
        foreach (object module in modules) {
            if (module is Component component) HideRenderers(component);
        }
    }

    private static void HideRenderers(Component component) {
        CaptureOceanMask(component.gameObject);
        foreach (Renderer renderer in component.GetComponentsInChildren<Renderer>(true)) renderer.enabled = false;
    }

    /// <summary>Vanilla modules carry a "Mafi/DisableOcean" quad that cuts the water out of the hull.</summary>
    private static void CaptureOceanMask(GameObject source) {
        if (s_oceanMaskMaterial != null) return;
        foreach (MeshRenderer renderer in source.GetComponentsInChildren<MeshRenderer>(true)) {
            Material material = renderer.sharedMaterial;
            MeshFilter filter = renderer.GetComponent<MeshFilter>();
            if (material == null || filter == null || filter.sharedMesh == null) continue;
            if (material.shader == null || material.shader.name.IndexOf("DisableOcean", StringComparison.Ordinal) < 0) continue;
            s_oceanMaskMaterial = material;
            s_oceanMaskMesh = filter.sharedMesh;
            return;
        }
    }

    private sealed class LandfillShipVisualsMb : MonoBehaviour {
        // Render follows the simulated angle with a ~0.15 s time constant (scaled by game speed).
        private const float YawSmoothingPerSec = 6f;
        private CargoShipV2 m_ship;
        private Transform m_yaw;
        private Transform[] m_cargoStages;
        private int m_activeCargoStage = -2;
        private float m_yawAngle;

        internal void Initialize(CargoShipV2 ship, Transform model) {
            m_ship = ship;
            m_model = model;
            Transform[] transforms = model.GetComponentsInChildren<Transform>(true);
            m_yaw = transforms.FirstOrDefault(t => t.name == NozzleYawName);
            m_cargoStages = CargoStageNames.Select(name => transforms.FirstOrDefault(t => t.name == name)).ToArray();
            if (m_yaw == null || m_cargoStages.Any(t => t == null)) {
                Log.Error("LandfillShip: dredger nozzle or one of five cargo stages is missing.");
            }
            UpdateCargoFill();
            RecordDebug(false);
        }

        private Transform m_model;
        private GameObject m_oceanMask;

        /// <summary>One water-cut quad over the whole hold opening (x -39.75..39.75, beam 18.9 m), just under the coaming top (5.05, deck level).</summary>
        internal void EnsureOceanMask() {
            if (m_oceanMask != null || m_model == null || s_oceanMaskMaterial == null) return;
            m_oceanMask = new GameObject("LandfillShip_OceanMask");
            m_oceanMask.layer = m_model.gameObject.layer;
            Transform t = m_oceanMask.transform;
            t.SetParent(m_model, false);
            t.localPosition = new Vector3(0f, 4.95f, 0f);
            t.localRotation = Quaternion.Euler(90f, 0f, 0f);
            Vector3 meshSize = s_oceanMaskMesh.bounds.size;
            float sx = meshSize.x > 0.001f ? meshSize.x : 1f;
            float sy = meshSize.y > 0.001f ? meshSize.y : 1f;
            t.localScale = new Vector3(79.6f / sx, 19.0f / sy, 1f);
            m_oceanMask.AddComponent<MeshFilter>().sharedMesh = s_oceanMaskMesh;
            MeshRenderer renderer = m_oceanMask.AddComponent<MeshRenderer>();
            renderer.sharedMaterial = s_oceanMaskMaterial;
            renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            Log.Info($"LandfillShip: hold ocean mask created ({s_oceanMaskMaterial.shader.name}, mesh {s_oceanMaskMesh.name} {meshSize})");
        }

        private LandfillShipCargoGfx m_cargoGfx;

        internal void RenderUpdateVisuals(GameTime time) {
            UpdateCargoFill();
            LandfillShipJobProvider provider = m_ship.JobProvider as LandfillShipJobProvider;
            if (m_cargoGfx == null && m_cargoStages != null && m_cargoStages.All(s => s != null)) {
                m_cargoGfx = LandfillShipCargoGfx.TryCreate(m_cargoStages);
                if (m_cargoGfx != null) Log.Info($"LandfillShip: hold cargo uses the mixed loose-pile renderer (ship #{m_ship.Id.Value})");
            }
            if (m_cargoGfx != null && provider != null) {
                m_cargoGfx.Apply(provider.VisualCargoComposition);
                m_cargoGfx.Render(m_activeCargoStage);
            }
            bool isDumping = provider != null && provider.IsDumpingVisualActive;
            if (m_yaw != null && provider != null) {
                // The simulation owns the nozzle angle (CCW in tile space); Unity local yaw is its negation.
                // Rendering only smooths towards it, and freezes while the game is paused.
                float simYaw = -provider.NozzleAngleDeg;
                if (!time.IsGamePaused) {
                    // Exponential smoothing hides the 10 Hz sim steps (no stop-and-go between ticks).
                    float k = 1f - Mathf.Exp(-YawSmoothingPerSec * Mathf.Max(1f, time.GameSpeedMult) * Time.deltaTime);
                    m_yawAngle = Mathf.LerpAngle(m_yawAngle, simYaw, k);
                }
                m_yaw.localRotation = Quaternion.AngleAxis(m_yawAngle, Vector3.up);
            }
            RecordDebug(isDumping);
        }

        private void RecordDebug(bool isDumping) {
            string stage = m_activeCargoStage == -1 ? "Empty"
                : m_activeCargoStage >= 0 && m_activeCargoStage < CargoStageNames.Length
                    ? CargoStageNames[m_activeCargoStage] : "Uninitialized";
            bool stageActive = m_activeCargoStage >= 0 && m_cargoStages != null
                && m_activeCargoStage < m_cargoStages.Length && m_cargoStages[m_activeCargoStage].gameObject.activeSelf;
            SetDebug(m_ship.Id.Value,
                $"model=v2; stage={stage}; stageActive={stageActive}; dumping={isDumping}; nozzleYaw={m_yawAngle:F1}");
        }

        private void UpdateCargoFill() {
            if (m_cargoStages == null || m_cargoStages.Any(t => t == null)) return;
            float quantity = 0f;
            float capacity = 0f;
            for (int i = 0; i < m_ship.Modules.Count; i++) {
                CargoShipModule module = m_ship.Modules[i].ValueOrNull;
                if (module == null) continue;
                quantity += module.Quantity.Value;
                capacity += module.Capacity.Value;
            }
            float fill = capacity > 0f ? Mathf.Clamp01(quantity / capacity) : 0f;
            int stage = fill <= 0.001f ? -1 : fill < 0.125f ? 0 : fill < 0.375f ? 1 : fill < 0.625f ? 2 : fill < 0.875f ? 3 : 4;
            if (stage == m_activeCargoStage) return;
            m_activeCargoStage = stage;
            for (int i = 0; i < m_cargoStages.Length; i++) m_cargoStages[i].gameObject.SetActive(i == stage);
        }
    }
}

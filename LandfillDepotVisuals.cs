using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Mafi;
using Mafi.Core.Buildings.Cargo;
using Mafi.Core.Buildings.Cargo.Modules;
using Mafi.Unity;
using UnityEngine;

namespace LandfillShip;

/// <summary>
/// Dresses the landfill depot. The yard module uses the bundle prefab LandfillYard directly (its proto points to
/// it); the depot keeps the vanilla Cargo depot (8) prefab and gets, under its CargoDepotMb: the bundle prefab
/// LandfillDepotExtras (slot part of the loose crane with the tower plinth), the game Stacker T2 tower at its
/// TowerAnchor with the edited body mesh, and three rail segments with clipped legs. The eight empty-slot
/// placeholders are replaced by their deck slab alone (their crates and barrels would stand inside the yard).
/// Bundle materials are placeholders named like game materials and are swapped here.
/// </summary>
internal static class LandfillDepotVisuals {
    internal const string YardPrefabPath = "Assets/LandfillShip/Depot/Runtime/LandfillYard.prefab";
    internal const string DepotIconPath = "Assets/LandfillShip/Icons/LandfillDepot.png";   // icons_* bundle
    internal const string YardIconPath = "Assets/LandfillShip/Icons/LandfillYard.png";
    internal const string YardCranePrefabPath = "Assets/LandfillShip/Depot/Runtime/YardCrane.prefab";
    private const string SlabSourceMesh = "Harbor_Base_Structure";
    private const string ExtrasPrefabPath = "Assets/LandfillShip/Depot/Runtime/LandfillDepotExtras.prefab";
    private const string TowerPrefabPath = "Assets/Base/Transports/StackerTower/StackerTower.prefab";
    private const string PillarPrefabPath = "Assets/Base/Transports/StackerTower/StackerTower-pillar.prefab";
    private const float RailFirstOffset = 15f, RailSegment = 24f;
    private const int RailSegments = 3;
    /// <summary>Game prefabs holding the materials the bundle placeholders stand for.</summary>
    private static readonly string[] MaterialSources = {
        "Assets/Base/Buildings/CargoDepot/Module_Loose_T2.prefab",
        "Assets/Base/Buildings/CargoDepot/Crane_Loose.prefab",
        "Assets/Base/Buildings/Storages/LooseT3.prefab",
        "Assets/Base/Buildings/Storages/LooseT4.prefab",
    };

    private static readonly Dictionary<string, Material> s_materials = new Dictionary<string, Material>();
    private static readonly Dictionary<(Mesh, float), Mesh> s_slabs = new Dictionary<(Mesh, float), Mesh>();
    /// <summary>Depot x where the kept loose-crane part's own deck (y 0.25) begins; slot 0's slab stops there.</summary>
    private const float CraneDeckSeaX = -13.5f;
    private static bool s_yardPrefabFixed;
    internal static string State = "not initialized";

    internal static void Apply(Harmony harmony) {
        Type mbType = AccessTools.TypeByName("Mafi.Unity.Buildings.CargoDepotMb")
            ?? throw new TypeLoadException("Mafi.Unity.Buildings.CargoDepotMb");
        MethodInfo init = AccessTools.GetDeclaredMethods(mbType).FirstOrDefault(m => m.Name == "Initialize" && m.GetParameters().Length == 3)
            ?? throw new MissingMethodException(mbType.FullName, "Initialize(CargoDepot, IGameLoopEvents, AssetsDb)");
        harmony.Patch(init, postfix: new HarmonyMethod(typeof(LandfillDepotVisuals), nameof(OnDepotInitialized)));
    }

    private static void OnDepotInitialized(MonoBehaviour __instance, CargoDepot __0, AssetsDb __2) {
        if (__0 == null || __0.Prototype.Id != LandfillShipIds.Depot || __2 == null) return;
        try {
            Dress(__instance.transform, __2);
        } catch (Exception ex) {
            State = "failed: " + ex.Message;
            Log.Error("LandfillShip: landfill depot visuals failed: " + ex);
        }
    }

    private static void Dress(Transform depotRoot, AssetsDb assetsDb) {
        CollectMaterials(assetsDb);
        FixYard(assetsDb);
        int slabs = ReplaceEmptySlots(depotRoot);

        GameObject extras = assetsDb.GetClonedPrefabOrEmptyGo(ExtrasPrefabPath);
        extras.transform.SetParent(depotRoot, false);
        extras.SetActive(true);
        int swapped = ApplyMaterials(extras);

        Transform anchor = extras.transform.Find("TowerAnchor");
        Mesh body = extras.transform.Find("Mesh_TowerBody")?.GetComponent<MeshFilter>()?.sharedMesh;
        Mesh leg = extras.transform.Find("Mesh_RailLeg")?.GetComponent<MeshFilter>()?.sharedMesh;
        string tower = "no anchor";
        if (anchor != null) {
            GameObject t = assetsDb.GetClonedPrefabOrEmptyGo(TowerPrefabPath);
            t.transform.SetParent(anchor, false);
            t.SetActive(true);
            OnlyLod0(t);
            int bodies = SwapMesh(t, f => f.name == "body_16ppm_LOD0", body);
            int legs = 0;
            for (int k = 0; k < RailSegments; k++) {
                GameObject seg = assetsDb.GetClonedPrefabOrEmptyGo(PillarPrefabPath);
                seg.transform.SetParent(t.transform, false);
                seg.transform.localPosition = new Vector3(RailFirstOffset + RailSegment * k, 0f, 0f);
                seg.transform.localRotation = Quaternion.identity;
                seg.SetActive(true);
                OnlyLod0(seg);
                legs += SwapMesh(seg, f => f.sharedMesh != null && f.sharedMesh.name.StartsWith("leg_16ppm_LOD0", StringComparison.Ordinal), leg);
            }
            tower = $"tower body swaps {bodies}, leg swaps {legs}";
        }
        State = $"materials {s_materials.Count} ({string.Join(",", s_materials.Keys)}), slabs {slabs}, extras swapped {swapped}, {tower}";
        Log.Info("LandfillShip: landfill depot dressed: " + State);
    }

    private static void CollectMaterials(AssetsDb assetsDb) {
        if (s_materials.Count > 0) return;
        foreach (string path in MaterialSources) {
            if (!assetsDb.TryGetSharedPrefab(path, out GameObject prefab)) {
                Log.Warning("LandfillShip: material source prefab not found: " + path);
                continue;
            }
            foreach (Renderer r in prefab.GetComponentsInChildren<Renderer>(true))
                foreach (Material m in r.sharedMaterials)
                    if (m != null && !s_materials.ContainsKey(Safe(m.name))) s_materials[Safe(m.name)] = m;
        }
    }

    /// <summary>
    /// Hides the EmptyCraneN placeholders of slots 0..7 and puts back only their deck slab (the largest connected
    /// piece of the readable placeholder mesh), so the land strip along the pier keeps its deck. Slot 0 holds the yard's
    /// crane part (LandfillDepotExtras), whose own deck (y 0.25) starts at x -13.5: its slab covers only the sea side
    /// of that, else the lower base deck of the depot (y 0, other texture and markings) shows there.
    /// </summary>
    private static int ReplaceEmptySlots(Transform depotRoot) {
        int n = 0;
        Transform[] all = depotRoot.GetComponentsInChildren<Transform>(true);
        for (int i = 0; i < LandfillDepotLayout.VanillaSlots; i++) {
            Transform empty = all.FirstOrDefault(t => t.name == "EmptyCrane" + i);
            if (empty == null) continue;
            foreach (MeshRenderer r in empty.GetComponentsInChildren<MeshRenderer>(true)) {
                Mesh src = r.GetComponent<MeshFilter>()?.sharedMesh;
                if (src == null || !src.name.StartsWith(SlabSourceMesh, StringComparison.Ordinal) || IsLowerLod(r.name) || IsLowerLod(src.name)) continue;
                // Slot 0: the crane part brings its deck from CraneDeckSeaX landwards; the slab fills the sea side.
                float maxX = i == 0
                    ? r.transform.InverseTransformPoint(depotRoot.TransformPoint(new Vector3(CraneDeckSeaX, 0f, 0f))).x
                    : float.PositiveInfinity;
                Mesh slab = Slab(src, maxX);
                if (slab == null) continue;
                var go = new GameObject("LandfillSlab" + i);
                go.transform.SetParent(depotRoot, false);
                go.transform.SetPositionAndRotation(r.transform.position, r.transform.rotation);
                go.transform.localScale = r.transform.lossyScale;
                go.AddComponent<MeshFilter>().sharedMesh = slab;
                go.AddComponent<MeshRenderer>().sharedMaterials = r.sharedMaterials;
                n++;
            }
            empty.gameObject.SetActive(false);
        }
        return n;
    }

    private static bool IsLowerLod(string n) => n.Contains("LOD1") || n.Contains("LOD2") || n.Contains("LOD3");

    /// <summary>The largest connected island of a readable mesh (vertices joined by position), as a new mesh.</summary>
    private static Mesh Slab(Mesh src, float maxX) {
        if (s_slabs.TryGetValue((src, maxX), out Mesh cached)) return cached;
        Mesh result = null;
        if (src.isReadable) {
            Vector3[] v = src.vertices;
            var parent = new int[v.Length];
            for (int i = 0; i < v.Length; i++) parent[i] = i;
            int Find(int x) { while (parent[x] != x) x = parent[x] = parent[parent[x]]; return x; }
            void Union(int a, int b) { a = Find(a); b = Find(b); if (a != b) parent[a] = b; }
            var byPos = new Dictionary<Vector3Int, int>();
            for (int i = 0; i < v.Length; i++) {
                Vector3Int key = Vector3Int.RoundToInt(v[i] * 1000f);
                if (byPos.TryGetValue(key, out int other)) Union(i, other); else byPos[key] = i;
            }
            var tris = new int[src.subMeshCount][];
            for (int s = 0; s < src.subMeshCount; s++) {
                tris[s] = src.GetTriangles(s);
                for (int t = 0; t < tris[s].Length; t += 3) { Union(tris[s][t], tris[s][t + 1]); Union(tris[s][t], tris[s][t + 2]); }
            }
            var bounds = new Dictionary<int, Bounds>();
            foreach (int[] list in tris)
                foreach (int idx in list) {
                    int root = Find(idx);
                    if (bounds.TryGetValue(root, out Bounds b)) { b.Encapsulate(v[idx]); bounds[root] = b; } else bounds[root] = new Bounds(v[idx], Vector3.zero);
                }
            if (bounds.Count > 0) {
                int best = bounds.OrderByDescending(kv => kv.Value.size.sqrMagnitude).First().Key;
                result = UnityEngine.Object.Instantiate(src);
                result.name = src.name + "_LandfillSlab";
                float topY = bounds[best].max.y - 0.01f;
                var top = new List<int>();
                var keptPerSub = new List<int>[tris.Length];
                for (int s = 0; s < tris.Length; s++) {
                    var kept = new List<int>();
                    for (int t = 0; t < tris[s].Length; t += 3) {
                        if (Find(tris[s][t]) != best) continue;
                        bool isTop = v[tris[s][t]].y >= topY && v[tris[s][t + 1]].y >= topY && v[tris[s][t + 2]].y >= topY;
                        if (isTop && s == 0) { top.Add(tris[s][t]); top.Add(tris[s][t + 1]); top.Add(tris[s][t + 2]); }
                        else if (v[tris[s][t]].x > maxX && v[tris[s][t + 1]].x > maxX && v[tris[s][t + 2]].x > maxX) { } // under the crane part's deck
                        else { kept.Add(tris[s][t]); kept.Add(tris[s][t + 1]); kept.Add(tris[s][t + 2]); }
                    }
                    keptPerSub[s] = kept;
                }
                if (top.Count > 0) CleanTop(result, top, bounds[best], keptPerSub[0], maxX);
                if (!float.IsPositiveInfinity(maxX)) {
                    // Side faces crossing the cut end there (their original vertices serve nothing else: the top
                    // is rebuilt by CleanTop).
                    var cut = new List<Vector3>();
                    result.GetVertices(cut);
                    for (int i = 0; i < v.Length; i++)
                        if (cut[i].x > maxX) cut[i] = new Vector3(maxX, cut[i].y, cut[i].z);
                    result.SetVertices(cut);
                }
                for (int s = 0; s < tris.Length; s++) result.SetTriangles(keptPerSub[s], s);
                result.RecalculateBounds();
                Log.Info($"LandfillShip: deck slab from {src.name}: {bounds.Count} islands, kept {bounds[best].min}..{bounds[best].max}");
            }
        } else {
            Log.Warning("LandfillShip: deck slab source mesh is not readable: " + src.name);
        }
        s_slabs[(src, maxX)] = result;
        return result;
    }

    /// <summary>The yard prefab is shared by every yard instance: fix it once, and any instance made before.</summary>
    private static void FixYard(AssetsDb assetsDb) {
        if (s_yardPrefabFixed) return;
        s_yardPrefabFixed = true;
        if (assetsDb.TryGetSharedPrefab(YardPrefabPath, out GameObject yard)) ApplyMaterials(yard);
        foreach (MeshRenderer r in UnityEngine.Object.FindObjectsOfType<MeshRenderer>(true)) {
            if (r.sharedMaterials.Any(m => m != null && m.shader != null && m.shader.name == "Standard" && s_materials.ContainsKey(Safe(m.name))))
                ApplyMaterials(r);
        }
    }

    // The slab's top uses one stretch of the CargoDepot_Cranes atlas across the whole pier (about 17 px/m), with the
    // empty-slot markings and the baked shadows of the crates painted in. The new top keeps the original mapping
    // only along the two edges (the white lines at the sea, the light strip at the land) and tiles the middle
    // with one clean column of concrete slabs, u 0.0124..0.0630 (one slab, about 3 m), over the full v range.
    private const float CleanU0 = 0.0124f, CleanU1 = 0.0630f, SeaEdgeU = 0.4972f;
    // Inside the v range: without the faint labels painted along both slot ends.
    private const float CleanV0 = 0.371f, CleanV1 = 0.519f;

    /// <summary>Appends a new top (strips across x, the full z range) to the slab mesh; top = the original top triangles (indices),
    /// used for the original uv mapping, the normal, tangent and colour.</summary>
    private static void CleanTop(Mesh mesh, List<int> top, Bounds island, List<int> triangles, float maxX) {
        var verts = new List<Vector3>(); mesh.GetVertices(verts);
        var uvs = new List<Vector2>(); mesh.GetUVs(0, uvs);
        var normals = new List<Vector3>(); mesh.GetNormals(normals);
        var tangents = new List<Vector4>(); mesh.GetTangents(tangents);
        var colors = new List<Color>(); mesh.GetColors(colors);
        // Original top mapping, linear: u along x, v along z.
        int ia = top.OrderBy(i => verts[i].x).First(), ib = top.OrderBy(i => verts[i].x).Last();
        int ic = top.OrderBy(i => verts[i].z).First(), id = top.OrderBy(i => verts[i].z).Last();
        if (Mathf.Abs(verts[ib].x - verts[ia].x) < 1f || Mathf.Abs(verts[id].z - verts[ic].z) < 1f) {
            triangles.AddRange(top);
            return;
        }
        float ku = (uvs[ib].x - uvs[ia].x) / (verts[ib].x - verts[ia].x), u0 = uvs[ia].x - ku * verts[ia].x;
        float kv = (uvs[id].y - uvs[ic].y) / (verts[id].z - verts[ic].z), v0 = uvs[ic].y - kv * verts[ic].z;
        float U(float x) => u0 + ku * x;
        float V(float z) => v0 + kv * z;
        float X(float u) => Mathf.Clamp((u - u0) / ku, island.min.x, island.max.x);
        int refV = top[0];
        float y = island.max.y, z0 = island.min.z, z1 = island.max.z;

        void Quad(float xa, float xb, float ua, float ub, bool clean) {
            float va = V(z0), vb = V(z1);
            if (clean) { bool up = vb > va; va = up ? CleanV0 : CleanV1; vb = up ? CleanV1 : CleanV0; }
            int k = verts.Count;
            verts.Add(new Vector3(xa, y, z0)); uvs.Add(new Vector2(ua, va));
            verts.Add(new Vector3(xb, y, z0)); uvs.Add(new Vector2(ub, va));
            verts.Add(new Vector3(xb, y, z1)); uvs.Add(new Vector2(ub, vb));
            verts.Add(new Vector3(xa, y, z1)); uvs.Add(new Vector2(ua, vb));
            for (int i = 0; i < 4; i++) {
                if (normals.Count > 0) normals.Add(normals[refV]);
                if (tangents.Count > 0) tangents.Add(tangents[refV]);
                if (colors.Count > 0) colors.Add(colors[refV]);
            }
            // Unity front faces wind clockwise seen from the normal: keep the face looking up.
            foreach (int[] t in new[] { new[] { k, k + 2, k + 1 }, new[] { k, k + 3, k + 2 } }) {
                if (Vector3.Cross(verts[t[1]] - verts[t[0]], verts[t[2]] - verts[t[0]]).y < 0f) (t[1], t[2]) = (t[2], t[1]);
                triangles.AddRange(t);
            }
        }

        // Edges keep the original mapping: where the original u lies beyond the clean column / sea-edge lines.
        float xSea = X(SeaEdgeU), xLand = X(CleanU0);
        float xMax = Mathf.Min(island.max.x, maxX);
        float mid0 = Mathf.Min(Mathf.Min(xSea, xLand), xMax), mid1 = Mathf.Min(Mathf.Max(xSea, xLand), xMax);
        if (mid0 > island.min.x + 0.01f) Quad(island.min.x, mid0, U(island.min.x), U(mid0), false);
        if (xMax > mid1 + 0.01f) Quad(mid1, xMax, U(mid1), U(xMax), false);
        // Middle: clean columns, u running the same way as the original mapping.
        float cell = (CleanU1 - CleanU0) / Mathf.Abs(ku);
        bool uFalls = ku < 0f;
        for (float xa = mid0; xa < mid1 - 0.01f; xa += cell) {
            float xb = Mathf.Min(xa + cell, mid1), f = (xb - xa) / cell;
            float ua = uFalls ? CleanU1 : CleanU0, ub = uFalls ? CleanU1 - (CleanU1 - CleanU0) * f : CleanU0 + (CleanU1 - CleanU0) * f;
            Quad(xa, xb, ua, ub, true);
        }
        mesh.SetVertices(verts);
        mesh.SetUVs(0, uvs);
        if (normals.Count == verts.Count) mesh.SetNormals(normals);
        if (tangents.Count == verts.Count) mesh.SetTangents(tangents);
        if (colors.Count == verts.Count) mesh.SetColors(colors);
    }

    private static int ApplyMaterials(GameObject root) => root.GetComponentsInChildren<Renderer>(true).Sum(ApplyMaterials);

    private static int ApplyMaterials(Renderer r) {
        Material[] slots = r.sharedMaterials;
        int n = 0;
        for (int i = 0; i < slots.Length; i++) {
            if (slots[i] != null && s_materials.TryGetValue(Safe(slots[i].name), out Material game) && slots[i] != game) {
                slots[i] = game;
                n++;
            }
        }
        if (n > 0) r.sharedMaterials = slots;
        return n;
    }

    private static void OnlyLod0(GameObject go) {
        foreach (LODGroup g in go.GetComponentsInChildren<LODGroup>(true)) g.enabled = false;
        foreach (Renderer r in go.GetComponentsInChildren<Renderer>(true))
            if (!r.name.Contains("LOD0")) r.enabled = false;
    }

    private static int SwapMesh(GameObject go, Func<MeshFilter, bool> match, Mesh mesh) {
        if (mesh == null) return 0;
        int n = 0;
        foreach (MeshFilter f in go.GetComponentsInChildren<MeshFilter>(true))
            if (match(f)) { f.sharedMesh = mesh; n++; }
        return n;
    }

    private static string Safe(string n) {
        n = n.Replace(" (Instance)", "");
        return new string(n.Select(c => char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_').ToArray());
    }
}

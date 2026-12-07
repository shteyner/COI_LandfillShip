using System.Collections.Generic;
using UnityEngine;

namespace LandfillShip {

/// <summary>
/// Dresses the dredger with pieces of the vanilla Stacker T1 (pure Unity code, shared with the editor preview).
/// The Stacker mesh is readable; its drive house (blue motor housing with the roof grille and the red motors)
/// is a set of mesh islands at the conveyor's lower end. They are cut out at runtime and rendered with the
/// Stacker's own game material, so the mod ships none of the game's geometry or textures.
/// </summary>
internal static class LandfillShipStackerParts {
    internal const string StackerPrefabPath = "Assets/Base/Transports/Stacker/Stacker.prefab";
    private const string StackerMeshNode = "stacker";
    // Islands of the drive house all lie at x <= -18.4 (house 5.55 x 3.16 x 5.5 m); the conveyor starts at -19.44
    // but extends to +21, so whole-island selection by max X separates them cleanly.
    private const float DriveHouseMaxX = -18.3f;

    internal const string PumpHouseName = "LandfillShip_PumpHouse";
    internal const string TurretHouseName = "LandfillShip_TurretHouse";
    internal const string ConveyorName = "LandfillShip_Conveyor";

    /// <summary>
    /// Stacker-truss belt conveyors (model space, centre line in the x-y plane, start.x &lt; end.x):
    /// pump house -> nozzle pedestal. The pump draws from the hold below deck, so nothing runs aft of it.
    /// </summary>
    internal static readonly Vector3[][] ConveyorPaths = {
        new[] { new Vector3(48.9f, 8.2f, 0f), new Vector3(51.5f, 8.2f, 0f) },
    };

    // Model space (Unity: bow +X, up +Y). The house mesh is re-centred: origin at the middle of its floor,
    // round intake on -X (faces the hold), conveyor side on +X (faces the bow).
    // The forecastle deck starts at x 43.4 (a stair ramp drops to the main deck at 42..43.4); the house stands
    // on a 0.3 m plinth (tools/build_dredger_v2.py) at x 44.1..49.15, clear of the turret's sweep (from 50.5).
    // Closed intake (5.05 m long): the pump draws from the hold through below-deck piping.
    internal static readonly Vector3 PumpHousePosition = new Vector3(46.625f, 6.5f, 0f);
    internal const float PumpHouseScale = 1f;
    // Nozzle_Yaw space (pivot at the pedestal top): a 0.55-scale house that the barrel leaves from its +X face.
    internal static readonly Vector3 TurretHousePosition = new Vector3(0.04f, 0f, 0f);
    internal const float TurretHouseScale = 0.55f;

    // The round intake is a 0.5 m collar on the back wall (x -23.95..-23.45); the hole is painted on its end face.
    private const float IntakeWallX = -23.45f;

    private static Mesh s_driveHouse;
    private static Mesh s_driveHouseClosed;   // turret copy: no intake, nothing feeds it from behind
    private static Material s_material;

    /// <summary>Model renderers UV-mapped to the Stacker atlas (tools/build_dredger_v2.py STACKER_OBJECTS).</summary>
    internal static readonly string[] StyledRenderers = { "Nozzle_Pedestal", "Bow_Feed", "Nozzle_Turret", "Nozzle_Barrel" };

    internal static Material Material => s_material;
    internal static bool IsPrepared => s_driveHouse != null && s_material != null && s_conveyorModule != null;
    internal static float ConveyorPeriod => s_conveyorPeriod;
    internal static Bounds ConveyorModuleBounds => s_conveyorModuleBounds;
    internal static Vector3 DriveHouseSize => s_driveHouse != null ? s_driveHouse.bounds.size : Vector3.zero;

    /// <summary>Cuts the drive house out of the Stacker prefab once. Returns an error text or null.</summary>
    internal static string Prepare(GameObject stackerPrefab, Material materialOverride = null) {
        if (IsPrepared) return null;
        if (stackerPrefab == null) return "Stacker prefab is null";
        Transform node = stackerPrefab.transform.Find(StackerMeshNode);
        MeshFilter filter = node != null ? node.GetComponent<MeshFilter>() : null;
        Renderer renderer = node != null ? node.GetComponent<Renderer>() : null;
        if (filter == null || filter.sharedMesh == null || renderer == null) return "Stacker mesh node not found";
        if (!filter.sharedMesh.isReadable) return "Stacker mesh is not readable";
        s_driveHouse = BuildDriveHouse(filter.sharedMesh, closeIntake: false);
        s_driveHouseClosed = BuildDriveHouse(filter.sharedMesh, closeIntake: true);
        if (s_driveHouse == null || s_driveHouseClosed == null) return "drive house islands not found";
        string conveyorError = BuildConveyorModule(filter.sharedMesh);
        if (conveyorError != null) return conveyorError;
        s_material = materialOverride != null ? materialOverride : renderer.sharedMaterial;
        return null;
    }

    /// <summary>Adds the pump house (on the model) and the turret house (on the yaw pivot). Idempotent.</summary>
    internal static void Attach(Transform model, Transform yaw) {
        if (!IsPrepared) return;
        if (model != null && model.Find(PumpHouseName) == null) {
            Spawn(PumpHouseName, model, PumpHousePosition, PumpHouseScale, s_driveHouseClosed);
        }
        if (model != null && model.Find(ConveyorName + "_0") == null) {
            for (int i = 0; i < ConveyorPaths.Length; i++) {
                Mesh mesh = BuildConveyor(ConveyorPaths[i][0], ConveyorPaths[i][1]);
                mesh.name = ConveyorName + "_" + i;
                Spawn(ConveyorName + "_" + i, model, Vector3.zero, 1f, mesh);
            }
        }
        if (yaw != null && yaw.Find(TurretHouseName) == null) {
            Spawn(TurretHouseName, yaw, TurretHousePosition, TurretHouseScale, s_driveHouseClosed);
        }
    }

    private static void Spawn(string name, Transform parent, Vector3 position, float scale, Mesh mesh) {
        var go = new GameObject(name);
        go.layer = parent.gameObject.layer;
        go.transform.SetParent(parent, false);
        go.transform.localPosition = position;
        go.transform.localRotation = Quaternion.identity;
        go.transform.localScale = Vector3.one * scale;
        go.AddComponent<MeshFilter>().sharedMesh = mesh;
        go.AddComponent<MeshRenderer>().sharedMaterial = s_material;
    }

    /// <summary>
    /// Presses the intake collar flat into the back wall: its sides collapse (and are dropped) and its end face
    /// becomes a wall patch, re-textured with a plain blue-paint area of the Stacker atlas.
    /// </summary>
    private static bool CloseIntake(List<Vector3> vertices, List<Vector2> uv, List<int> indices) {
        const float eps = 0.02f;
        // Plain blue drive-house paint in the Stacker-512 atlas (pixels, top-left origin): 150,425 - 225,478.
        const float u0 = 150f / 512f, u1 = 225f / 512f, v0 = 1f - 478f / 512f, v1 = 1f - 425f / 512f;
        if (uv.Count != vertices.Count) return false;
        float minY = float.MaxValue, maxY = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
        foreach (Vector3 v in vertices) {
            if (v.x >= IntakeWallX - eps) continue;
            minY = Mathf.Min(minY, v.y); maxY = Mathf.Max(maxY, v.y);
            minZ = Mathf.Min(minZ, v.z); maxZ = Mathf.Max(maxZ, v.z);
        }
        if (minY > maxY) return false;
        for (int i = 0; i < vertices.Count; i++) {
            Vector3 v = vertices[i];
            if (v.x >= IntakeWallX - eps) continue;
            float su = (v.z - minZ) / Mathf.Max(maxZ - minZ, 1e-4f);
            float sv = (v.y - minY) / Mathf.Max(maxY - minY, 1e-4f);
            uv[i] = new Vector2(Mathf.Lerp(u0, u1, su), Mathf.Lerp(v0, v1, sv));
            vertices[i] = new Vector3(IntakeWallX, v.y, v.z);
        }
        var kept = new List<int>(indices.Count);
        for (int t = 0; t < indices.Count; t += 3) {
            Vector3 a = vertices[indices[t]], b = vertices[indices[t + 1]], c = vertices[indices[t + 2]];
            if (Vector3.Cross(b - a, c - a).sqrMagnitude < 1e-8f) continue;
            kept.Add(indices[t]); kept.Add(indices[t + 1]); kept.Add(indices[t + 2]);
        }
        indices.Clear();
        indices.AddRange(kept);
        return true;
    }

    // ------------------------------------------------------------------ conveyor truss
    private struct Vtx {
        public Vector3 P, N;
        public Vector4 T;
        public Vector2 U;

        public static Vtx Lerp(Vtx a, Vtx b, float t) => new Vtx {
            P = Vector3.Lerp(a.P, b.P, t), N = Vector3.Lerp(a.N, b.N, t), T = Vector4.Lerp(a.T, b.T, t), U = Vector2.Lerp(a.U, b.U, t)
        };
    }

    private static List<Vtx> s_conveyorModule;   // triangles (3 per), local frame: x = along belt, y = up, z = lateral
    private static float s_conveyorPeriod;
    private static Bounds s_conveyorModuleBounds;

    /// <summary>
    /// Cuts one period of the Stacker's inclined conveyor (rails, belt, one cross frame) out of the boom,
    /// away from the support joints and the head, and straightens it into a local frame.
    /// </summary>
    private static string BuildConveyorModule(Mesh source) {
        Vector3[] v = source.vertices;
        Vector3[] n = source.normals;
        Vector4[] tg = source.tangents;
        Vector2[] uv = source.uv;
        int[] tri = source.triangles;
        if (n.Length != v.Length || uv.Length != v.Length) return "Stacker mesh lacks normals or UVs";
        bool hasTangents = tg.Length == v.Length;

        // Boom axis: least-squares line through every vertex of the long islands (rails and belt, > 30 m in x).
        List<int[]> islands = Islands(v, tri);
        double sx = 0, sy = 0, sxx = 0, sxy = 0, syy = 0;
        int count = 0;
        var crossFrames = new List<Vector3>();
        foreach (int[] island in islands) {
            float minX = float.MaxValue, maxX = float.MinValue;
            Vector3 centre = Vector3.zero;
            foreach (int t in island) {
                for (int k = 0; k < 3; k++) {
                    Vector3 p = v[tri[t * 3 + k]];
                    minX = Mathf.Min(minX, p.x); maxX = Mathf.Max(maxX, p.x);
                    centre += p;
                }
            }
            centre /= island.Length * 3;
            if (maxX - minX > 30f) {
                foreach (int t in island) {
                    for (int k = 0; k < 3; k++) {
                        Vector3 p = v[tri[t * 3 + k]];
                        sx += p.x; sy += p.y; sxx += p.x * p.x; sxy += p.x * p.y; syy += p.y * p.y;
                        count++;
                    }
                }
            } else if (island.Length == 24 && maxX - minX < 0.5f && centre.x > -18.3f) {
                crossFrames.Add(centre);
            }
        }
        if (count < 10) return "Stacker boom rails not found";
        double mx = sx / count, my = sy / count;
        double cxx = sxx / count - mx * mx, cxy = sxy / count - mx * my, cyy = syy / count - my * my;
        double angle = 0.5 * System.Math.Atan2(2 * cxy, cxx - cyy);
        var dir = new Vector3((float)System.Math.Cos(angle), (float)System.Math.Sin(angle), 0f);
        if (dir.x < 0) dir = -dir;
        var up = new Vector3(-dir.y, dir.x, 0f);
        var origin = new Vector3((float)mx, (float)my, 0f);
        float S(Vector3 p) => Vector3.Dot(p - origin, dir);

        // Period from the cross frames that sit on the boom, spaced evenly along it.
        var frameS = new List<float>();
        foreach (Vector3 c in crossFrames) {
            if (Mathf.Abs(Vector3.Dot(c - origin, up)) < 1.5f && Mathf.Abs(c.z) < 0.3f) frameS.Add(S(c));
        }
        frameS.Sort();
        if (frameS.Count < 4) return "Stacker boom cross frames not found";
        var gaps = new List<float>();
        for (int i = 1; i < frameS.Count; i++) gaps.Add(frameS[i] - frameS[i - 1]);
        gaps.Sort();
        float period = gaps[gaps.Count / 2];
        // Window centred on a cross frame between the A-frame joint and the head.
        float target = frameS[0] + (frameS[frameS.Count - 1] - frameS[0]) * 0.72f;
        float frame = frameS[0];
        foreach (float f in frameS) if (Mathf.Abs(f - target) < Mathf.Abs(frame - target)) frame = f;
        float s0 = frame - period * 0.5f, s1 = frame + period * 0.5f;

        var module = new List<Vtx>();
        var poly = new List<Vtx>(8);
        for (int t = 0; t < tri.Length; t += 3) {
            Vector3 a = v[tri[t]], b = v[tri[t + 1]], c = v[tri[t + 2]];
            Vector3 centre = (a + b + c) / 3f;
            float off = Vector3.Dot(centre - origin, up);
            if (Mathf.Abs(off) > 1.6f || Mathf.Abs(centre.z) > 1.4f) continue;
            float smin = Mathf.Min(S(a), Mathf.Min(S(b), S(c))), smax = Mathf.Max(S(a), Mathf.Max(S(b), S(c)));
            if (smax <= s0 || smin >= s1) continue;
            poly.Clear();
            for (int k = 0; k < 3; k++) {
                int i = tri[t + k];
                Vector3 p = v[i] - origin;
                Vector4 tv = hasTangents ? tg[i] : new Vector4(1, 0, 0, 1);
                Vector3 t3 = new Vector3(tv.x, tv.y, tv.z);
                poly.Add(new Vtx {
                    P = new Vector3(Vector3.Dot(p, dir) - s0, Vector3.Dot(p, up), p.z),
                    N = new Vector3(Vector3.Dot(n[i], dir), Vector3.Dot(n[i], up), n[i].z),
                    T = new Vector4(Vector3.Dot(t3, dir), Vector3.Dot(t3, up), t3.z, tv.w),
                    U = uv[i]
                });
            }
            ClipAndEmit(poly, 0f, s1 - s0, module);
        }
        if (module.Count == 0) return "Stacker boom module is empty";
        s_conveyorModule = module;
        s_conveyorPeriod = period;
        var bounds = new Bounds(module[0].P, Vector3.zero);
        foreach (Vtx x in module) bounds.Encapsulate(x.P);
        s_conveyorModuleBounds = bounds;
        return null;
    }

    /// <summary>Clips a convex polygon (local frame) to lo &lt;= x &lt;= hi and appends it as a triangle fan.</summary>
    private static void ClipAndEmit(List<Vtx> poly, float lo, float hi, List<Vtx> output) {
        List<Vtx> a = ClipPlane(poly, lo, keepAbove: true);
        List<Vtx> b = ClipPlane(a, hi, keepAbove: false);
        for (int i = 1; i + 1 < b.Count; i++) {
            output.Add(b[0]); output.Add(b[i]); output.Add(b[i + 1]);
        }
    }

    private static List<Vtx> ClipPlane(List<Vtx> poly, float x, bool keepAbove) {
        var result = new List<Vtx>(poly.Count + 2);
        for (int i = 0; i < poly.Count; i++) {
            Vtx cur = poly[i], next = poly[(i + 1) % poly.Count];
            float dc = keepAbove ? cur.P.x - x : x - cur.P.x;
            float dn = keepAbove ? next.P.x - x : x - next.P.x;
            if (dc >= 0) result.Add(cur);
            if ((dc >= 0) != (dn >= 0)) result.Add(Vtx.Lerp(cur, next, dc / (dc - dn)));
        }
        return result;
    }

    /// <summary>Lays straight copies of the module from start to end (cut flush at the end).</summary>
    internal static Mesh BuildConveyor(Vector3 start, Vector3 end) {
        Vector3 d = end - start;
        float length = d.magnitude;
        d /= length;
        var up = new Vector3(-d.y, d.x, 0f);
        Vector3 lateral = Vector3.forward;
        int modules = Mathf.Max(1, Mathf.CeilToInt(length / s_conveyorPeriod - 0.01f));
        var verts = new List<Vector3>();
        var norms = new List<Vector3>();
        var tans = new List<Vector4>();
        var uvs = new List<Vector2>();
        var tris = new List<int>();
        var poly = new List<Vtx>(3);
        var clipped = new List<Vtx>();
        for (int m = 0; m < modules; m++) {
            float shift = m * s_conveyorPeriod;
            for (int t = 0; t < s_conveyorModule.Count; t += 3) {
                poly.Clear();
                for (int k = 0; k < 3; k++) {
                    Vtx x = s_conveyorModule[t + k];
                    x.P.x += shift;
                    poly.Add(x);
                }
                clipped.Clear();
                ClipAndEmit(poly, 0f, length, clipped);
                foreach (Vtx x in clipped) {
                    tris.Add(verts.Count);
                    verts.Add(start + d * x.P.x + up * x.P.y + lateral * x.P.z);
                    norms.Add((d * x.N.x + up * x.N.y + lateral * x.N.z).normalized);
                    Vector3 tv = d * x.T.x + up * x.T.y + lateral * x.T.z;
                    tans.Add(new Vector4(tv.x, tv.y, tv.z, x.T.w));
                    uvs.Add(x.U);
                }
            }
        }
        var mesh = new Mesh { name = ConveyorName };
        if (verts.Count > 65000) mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
        mesh.SetVertices(verts);
        mesh.SetNormals(norms);
        mesh.SetTangents(tans);
        mesh.SetUVs(0, uvs);
        mesh.SetTriangles(tris, 0);
        mesh.RecalculateBounds();
        mesh.UploadMeshData(markNoLongerReadable: false);
        return mesh;
    }

    private static List<int[]> Islands(Vector3[] vertices, int[] triangles) {
        var keys = new Dictionary<Vector3Int, int>();
        int[] weld = new int[vertices.Length];
        for (int i = 0; i < vertices.Length; i++) {
            Vector3Int key = Vector3Int.RoundToInt(vertices[i] * 1000f);
            if (!keys.TryGetValue(key, out int id)) { id = keys.Count; keys[key] = id; }
            weld[i] = id;
        }
        int[] parent = new int[keys.Count];
        for (int i = 0; i < parent.Length; i++) parent[i] = i;
        int Find(int a) { while (parent[a] != a) { parent[a] = parent[parent[a]]; a = parent[a]; } return a; }
        for (int t = 0; t < triangles.Length; t += 3) {
            int a = Find(weld[triangles[t]]);
            parent[Find(weld[triangles[t + 1]])] = a;
            parent[Find(weld[triangles[t + 2]])] = a;
        }
        var groups = new Dictionary<int, List<int>>();
        for (int t = 0; t < triangles.Length; t += 3) {
            int r = Find(weld[triangles[t]]);
            if (!groups.TryGetValue(r, out List<int> list)) groups[r] = list = new List<int>();
            list.Add(t / 3);
        }
        var result = new List<int[]>(groups.Count);
        foreach (List<int> g in groups.Values) result.Add(g.ToArray());
        return result;
    }

    private static Mesh BuildDriveHouse(Mesh source, bool closeIntake) {
        Vector3[] vertices = source.vertices;
        Vector3[] normals = source.normals;
        Vector4[] tangents = source.tangents;
        Vector2[] uv = source.uv;
        int[] triangles = source.triangles;

        // Weld by position so UV seams do not split an island, then union triangles into islands.
        var keys = new Dictionary<Vector3Int, int>();
        int[] weld = new int[vertices.Length];
        for (int i = 0; i < vertices.Length; i++) {
            Vector3Int key = Vector3Int.RoundToInt(vertices[i] * 1000f);
            if (!keys.TryGetValue(key, out int id)) {
                id = keys.Count;
                keys[key] = id;
            }
            weld[i] = id;
        }
        int[] parent = new int[keys.Count];
        for (int i = 0; i < parent.Length; i++) parent[i] = i;
        int Find(int a) {
            while (parent[a] != a) {
                parent[a] = parent[parent[a]];
                a = parent[a];
            }
            return a;
        }
        for (int t = 0; t < triangles.Length; t += 3) {
            int a = Find(weld[triangles[t]]);
            parent[Find(weld[triangles[t + 1]])] = a;
            parent[Find(weld[triangles[t + 2]])] = a;
        }
        var islandMaxX = new Dictionary<int, float>();
        for (int i = 0; i < vertices.Length; i++) {
            int root = Find(weld[i]);
            islandMaxX[root] = islandMaxX.TryGetValue(root, out float m) ? Mathf.Max(m, vertices[i].x) : vertices[i].x;
        }

        var remap = new Dictionary<int, int>();
        var outIndices = new List<int>();
        var outVertices = new List<Vector3>();
        var outNormals = new List<Vector3>();
        var outTangents = new List<Vector4>();
        var outUv = new List<Vector2>();
        for (int t = 0; t < triangles.Length; t += 3) {
            if (islandMaxX[Find(weld[triangles[t]])] > DriveHouseMaxX) continue;
            for (int k = 0; k < 3; k++) {
                int src = triangles[t + k];
                if (!remap.TryGetValue(src, out int dst)) {
                    dst = outVertices.Count;
                    remap[src] = dst;
                    outVertices.Add(vertices[src]);
                    if (normals.Length == vertices.Length) outNormals.Add(normals[src]);
                    if (tangents.Length == vertices.Length) outTangents.Add(tangents[src]);
                    if (uv.Length == vertices.Length) outUv.Add(uv[src]);
                }
                outIndices.Add(dst);
            }
        }
        if (outIndices.Count == 0) return null;
        if (closeIntake && !CloseIntake(outVertices, outUv, outIndices)) return null;

        // Re-centre: origin at the middle of the house floor.
        Bounds bounds = new Bounds(outVertices[0], Vector3.zero);
        foreach (Vector3 v in outVertices) bounds.Encapsulate(v);
        Vector3 offset = new Vector3(bounds.center.x, bounds.min.y, bounds.center.z);
        for (int i = 0; i < outVertices.Count; i++) outVertices[i] -= offset;

        var mesh = new Mesh { name = "LandfillShip_StackerDriveHouse" };
        mesh.SetVertices(outVertices);
        if (outNormals.Count == outVertices.Count) mesh.SetNormals(outNormals);
        if (outTangents.Count == outVertices.Count) mesh.SetTangents(outTangents);
        if (outUv.Count == outVertices.Count) mesh.SetUVs(0, outUv);
        mesh.SetTriangles(outIndices, 0);
        mesh.RecalculateBounds();
        if (outNormals.Count != outVertices.Count) mesh.RecalculateNormals();
        mesh.UploadMeshData(markNoLongerReadable: false);
        return mesh;
    }
}
}

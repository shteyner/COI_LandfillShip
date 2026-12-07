using System;
using System.Collections.Generic;
using Mafi;
using Mafi.Collections;
using Mafi.Core;
using Mafi.Core.Buildings.Cargo.Modules;
using Mafi.Core.Buildings.Storages;
using Mafi.Core.Entities.Static;
using Mafi.Core.Products;
using Mafi.Unity;
using Mafi.Unity.Entities;
using Mafi.Unity.Particles;
using Mafi.Unity.Terrain;
using UnityEngine;

namespace LandfillShip;

/// <summary>
/// Shows what the Landfill yard holds, like the vanilla loose storages do:
/// <list type="bullet">
/// <item>a pile of the real mixed material (the game's mixed loose-pile shader) that grows as a cone of repose under
/// the feeder's discharge, spreads along the yard and ends level with the wall tops when full; its height eases
/// towards the fill like a vanilla storage pile;</item>
/// <item>the falling ore of the Bunker T4 (its stones, gravel and dust particle emitters, carried to the feeder
/// boom), playing while the yard receives cargo, coloured by the last received material.</item>
/// </list>
/// The cargo module itself gets only a plain StaticEntityMb, so this hooks in as a particles controller factory,
/// which the game asks for every entity it renders and then drives through SimEnd / Sync / Render.
/// All coordinates are in the space of the yard prefab (LandfillYard root = depot (12, 0, 6)).
/// </summary>
[GlobalDependency(RegistrationMode.AsAllInterfaces, false, false)]
public sealed class LandfillYardGfx : IParticlesControllerFactory {
    private const string BunkerT4Prefab = "Assets/Base/Buildings/Storages/LooseT4.prefab";
    private static readonly string[] EmitterNames = { "P_stones-in", "P_gravel-in", "P_dust-in" };
    private const string DustEmitter = "P_dust-in";

    // ---- yard geometry (DepotOpenYard): inner lining faces, sloped floor, wall tops -------------------------
    private const float InnerX0 = -8.75f, InnerX1 = 7.67f, InnerZ0 = -40.37f, InnerZ1 = 38.37f;
    private const float FloorY = 1f, FloorRise = 3f, FloorFlatUntilZ = -31f, FloorRiseLength = 70f;
    /// <summary>Full yard: the pile ends level a little under the lining top (6.42).</summary>
    private const float PileTop = 6.1f;
    /// <summary>Cone of repose, metres of drop per metre from the discharge point (about 29 degrees).</summary>
    private const float ReposeSlope = 0.55f;
    private const float GridX = 0.5f, GridZ = 1f, UvMetresPerTile = 14f;

    // ---- feeder (Bunker T4 boom carried by DepotOpenYard.AddFeeders): T4 -> yard space -----------------------
    // yard = Euler(0, 90, 0) * (t.x + 7.6, 0, t.z) + (0, 0, 38.6); y = t.y - 7.83 above T4 y 2.5.
    private static readonly Quaternion FeederRotation = Quaternion.Euler(0f, 90f, 0f);
    private const float FeederColumnFaceT4 = -7.6f, FeederEndZ = 38.6f, FeederDrop = 7.83f, FeederBandBottom = 2.5f;
    /// <summary>Where the boom drops the cargo (P_stones-in carried over) and the T4 fall it was tuned for.</summary>
    private static readonly Vector2 Discharge = new Vector2(0.12f, 30.96f);
    private const float DischargeY = 8.72f, T4FallHeight = 13.5f;

    /// <summary>Sim steps the stream keeps running after the last delivery (10 steps = 1 s at normal speed).</summary>
    private const int ReceiveHoldSteps = 15;

    private sealed class Activity {
        public volatile int LastStep = int.MinValue;
        public volatile ProductProto LastProduct;
    }
    private static readonly Dictionary<int, Activity> s_activity = new Dictionary<int, Activity>();

    private readonly AssetsDb m_assetsDb;

    public LandfillYardGfx(AssetsDb assetsDb, LooseProductMaterialManager looseMaterials) {
        m_assetsDb = assetsDb;
        if (LandfillShipCargoGfx.MaterialManager == null) LandfillShipCargoGfx.MaterialManager = looseMaterials;
    }

    /// <summary>Simulation side: the yard accepted (part of) a delivery from a conveyor.</summary>
    internal static void MarkReceived(CargoDepotModule yard, ProductProto product) {
        Activity a;
        lock (s_activity) {
            if (!s_activity.TryGetValue(yard.Id.Value, out a)) s_activity[yard.Id.Value] = a = new Activity();
        }
        a.LastStep = yard.Context.SimLoopEvents.CurrentStep.Value;
        a.LastProduct = product;
    }

    private static Activity ActivityOf(CargoDepotModule yard) {
        lock (s_activity) {
            return s_activity.TryGetValue(yard.Id.Value, out Activity a) ? a : null;
        }
    }

    public bool TryCreate(EntityMb entityMb, out IParticlesController controller) {
        controller = null;
        if (!(entityMb.Entity is CargoDepotModule yard) || yard.Prototype.Id != LandfillShipIds.Yard) return false;
        try {
            controller = new YardController(yard, entityMb.transform, m_assetsDb);
            return true;
        } catch (Exception ex) {
            Log.Error("LandfillShip: yard visuals failed: " + ex);
            return false;
        }
    }

    public void Remove(EntityMb entityMb) {
        // The pile and the emitters are children of the yard EntityMb and go with it.
    }

    private static float FloorAt(float z) => FloorY + FloorRise * Mathf.Clamp01((z - FloorFlatUntilZ) / FloorRiseLength);

    private static Vector3 FromT4(Vector3 t) {
        Vector3 q = FeederRotation * new Vector3(t.x - FeederColumnFaceT4, 0f, t.z) + new Vector3(0f, 0f, FeederEndZ);
        q.y = t.y <= FeederBandBottom ? t.y : Mathf.Max(t.y - FeederDrop, FeederBandBottom);
        return q;
    }

    private sealed class YardController : IParticlesController {
        private struct Snapshot {
            public float Fill;
            public bool Receiving;
            public Color? StreamColor;
            public LandfillShipJobProvider.CargoComposition Composition;
        }

        private readonly CargoDepotModule m_yard;
        private readonly Mesh m_mesh;
        private readonly MeshRenderer m_renderer;
        private readonly LandfillShipCargoGfx m_gfx;
        private readonly int m_nx, m_nz;
        private readonly Vector3[] m_vertices;
        private readonly float[] m_floor, m_dist;
        private readonly float m_volumeMax, m_dMax;
        private readonly ParticleSystem[] m_systems;
        private readonly float[] m_baseLifetimes, m_baseSpeeds;
        private readonly Transform m_dust;

        private Snapshot m_prepared, m_active;
        private float m_shownFill = -1f, m_meshFill = -1f, m_surfaceAtDischarge;
        private int m_compositionVersion, m_compositionCountdown;
        private Lyst<ProductQuantity> m_scratch;
        private Color? m_appliedColor;
        private float m_lastSpeed = 1f;
        private bool m_pausedByGame;

        public YardController(CargoDepotModule yard, Transform root, AssetsDb assetsDb) {
            m_yard = yard;

            // Pile: a height field over the yard floor; vertex (i, k) at x0 + i*GridX, z0 + k*GridZ.
            m_nx = Mathf.CeilToInt((InnerX1 - InnerX0) / GridX);
            m_nz = Mathf.CeilToInt((InnerZ1 - InnerZ0) / GridZ);
            int count = (m_nx + 1) * (m_nz + 1);
            m_vertices = new Vector3[count];
            m_floor = new float[count];
            m_dist = new float[count];
            var uv = new Vector2[count];
            float volumeMax = 0f, dMax = 0f;
            for (int k = 0; k <= m_nz; k++)
                for (int i = 0; i <= m_nx; i++) {
                    int v = k * (m_nx + 1) + i;
                    float x = Mathf.Lerp(InnerX0, InnerX1, i / (float)m_nx), z = Mathf.Lerp(InnerZ0, InnerZ1, k / (float)m_nz);
                    m_floor[v] = FloorAt(z);
                    m_dist[v] = Vector2.Distance(new Vector2(x, z), Discharge);
                    dMax = Mathf.Max(dMax, m_dist[v]);
                    volumeMax += PileTop - m_floor[v];
                    m_vertices[v] = new Vector3(x, m_floor[v] - 0.1f, z);
                    uv[v] = new Vector2(x, z) / UvMetresPerTile;
                }
            m_volumeMax = volumeMax;
            m_dMax = dMax;
            var tris = new int[m_nx * m_nz * 6];
            int t = 0;
            for (int k = 0; k < m_nz; k++)
                for (int i = 0; i < m_nx; i++) {
                    int a = k * (m_nx + 1) + i, b = a + 1, c = a + m_nx + 1, d = c + 1;
                    // clockwise seen from above (+y): front faces up
                    tris[t++] = a; tris[t++] = c; tris[t++] = b;
                    tris[t++] = b; tris[t++] = c; tris[t++] = d;
                }
            m_mesh = new Mesh { name = "LandfillYardPile" };
            m_mesh.MarkDynamic();
            m_mesh.vertices = m_vertices;
            m_mesh.uv = uv;
            m_mesh.triangles = tris;
            m_mesh.RecalculateNormals();
            m_mesh.bounds = new Bounds(new Vector3((InnerX0 + InnerX1) / 2f, 4f, (InnerZ0 + InnerZ1) / 2f),
                new Vector3(InnerX1 - InnerX0, 8f, InnerZ1 - InnerZ0));
            var pile = new GameObject("LandfillYardPile");
            pile.transform.SetParent(root, false);
            pile.AddComponent<MeshFilter>().sharedMesh = m_mesh;
            m_renderer = pile.AddComponent<MeshRenderer>();
            m_renderer.enabled = false;
            m_gfx = LandfillShipCargoGfx.TryCreate(new[] { pile.transform });
            m_surfaceAtDischarge = FloorAt(Discharge.y);

            // Falling ore: the Bunker T4 emitters, carried to our boom.
            var systems = new List<ParticleSystem>();
            if (assetsDb.TryGetSharedPrefab(BunkerT4Prefab, out GameObject bunker)) {
                foreach (string name in EmitterNames) {
                    Transform src = FindChild(bunker.transform, name);
                    if (src == null) { Log.Warning("LandfillShip: Bunker T4 emitter not found: " + name); continue; }
                    GameObject clone = UnityEngine.Object.Instantiate(src.gameObject, root, false);
                    clone.name = "LandfillYard_" + name;
                    clone.transform.localPosition = FromT4(src.localPosition);
                    clone.transform.localRotation = FeederRotation * src.localRotation;
                    clone.SetActive(true);
                    if (name == DustEmitter) m_dust = clone.transform;
                    foreach (ParticleSystem ps in clone.GetComponentsInChildren<ParticleSystem>(true)) {
                        ParticleSystem.MainModule main = ps.main;
                        // the T4 emitters simulate in the T4 root's space, which is not part of this clone
                        if (main.simulationSpace == ParticleSystemSimulationSpace.Custom) main.simulationSpace = ParticleSystemSimulationSpace.World;
                        ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                        systems.Add(ps);
                    }
                }
            } else {
                Log.Warning("LandfillShip: Bunker T4 prefab not found; the yard shows no falling ore");
            }
            m_systems = systems.ToArray();
            m_baseLifetimes = new float[m_systems.Length];
            m_baseSpeeds = new float[m_systems.Length];
            for (int i = 0; i < m_systems.Length; i++) {
                m_baseLifetimes[i] = m_systems[i].main.startLifetimeMultiplier;
                m_baseSpeeds[i] = m_systems[i].main.simulationSpeed;
            }
        }

        private static Transform FindChild(Transform root, string name) {
            foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
                if (t.name == name) return t;
            return null;
        }

        public void SimEndUpdate() {
            int capacity = m_yard.Capacity.Value;
            var snap = new Snapshot {
                Fill = capacity > 0 ? Mathf.Clamp01(m_yard.CurrentQuantity.Value / (float)capacity) : 0f,
                Composition = m_prepared.Composition,
            };
            Activity activity = ActivityOf(m_yard);
            if (activity != null) {
                snap.Receiving = m_yard.Context.SimLoopEvents.CurrentStep.Value - activity.LastStep <= ReceiveHoldSteps;
                if (activity.LastProduct is LooseProductProto loose && loose.TerrainMaterial.HasValue)
                    snap.StreamColor = loose.TerrainMaterial.Value.Graphics.ParticleColor.AsColor();
            }
            if (m_compositionCountdown-- <= 0) {
                m_compositionCountdown = 20;
                snap.Composition = ReadComposition() ?? snap.Composition;
            }
            m_prepared = snap;
        }

        /// <summary>The yard buffer's real members, for the mixed pile shader.</summary>
        private LandfillShipJobProvider.CargoComposition ReadComposition() {
            LogisticsBuffer buffer = m_yard.Buffer.ValueOrNull;
            if (buffer == null || buffer.IsEmpty || !(m_yard.StoredProduct.ValueOrNull is ProductProto pile)) return null;
            if (m_scratch == null) m_scratch = new Lyst<ProductQuantity>();
            m_scratch.Clear();
            ((IMixedProductBuffer)buffer).GetMixedBreakdown(m_scratch);
            var members = new KeyValuePair<ProductSlimId, Quantity>[Math.Max(m_scratch.Count, 1)];
            int count = 0;
            for (int i = 0; i < m_scratch.Count; i++)
                if (m_scratch[i].Quantity.IsPositive)
                    members[count++] = new KeyValuePair<ProductSlimId, Quantity>(m_scratch[i].Product.SlimId, m_scratch[i].Quantity);
            LandfillShipJobProvider.CargoComposition previous = m_prepared.Composition;
            if (previous != null && previous.Count == count) {
                bool same = true;
                for (int i = 0; i < count && same; i++)
                    same = previous.Members[i].Key.Equals(members[i].Key) && previous.Members[i].Value == members[i].Value;
                if (same) return previous;
            }
            if (count == 0) {
                // a plain (unmixed) product: show it as a single member
                members[0] = new KeyValuePair<ProductSlimId, Quantity>(pile.SlimId, buffer.Quantity);
                count = 1;
            }
            return new LandfillShipJobProvider.CargoComposition(pile, members, count, ++m_compositionVersion);
        }

        public void SyncUpdate() {
            m_active = m_prepared;
        }

        public void RenderUpdateAfterSync(GameTime time) {
            if (m_active.StreamColor.HasValue && m_appliedColor != m_active.StreamColor) {
                m_appliedColor = m_active.StreamColor;
                foreach (ParticleSystem ps in m_systems) {
                    ParticleSystem.MainModule main = ps.main;
                    main.startColor = m_appliedColor.Value;
                }
            }
            if (m_lastSpeed != time.GameSpeedMult) {
                m_lastSpeed = time.GameSpeedMult;
                for (int i = 0; i < m_systems.Length; i++) {
                    ParticleSystem.MainModule main = m_systems[i].main;
                    main.simulationSpeed = m_baseSpeeds[i] * Mathf.Max(m_lastSpeed, 0.01f);
                }
            }
        }

        public void RenderUpdate(GameTime time) {
            // The pile eases towards the fill like a vanilla storage pile (faster when far off).
            float target = m_active.Fill;
            if (m_shownFill < 0f) m_shownFill = target;
            else if (!time.IsGamePaused) {
                float step = Mathf.Max(Mathf.Abs(target - m_shownFill) * 2f, 0.01f) * Time.deltaTime * Mathf.Max(time.GameSpeedMult, 1f);
                m_shownFill = Mathf.MoveTowards(m_shownFill, target, step);
            }
            if (Mathf.Abs(m_shownFill - m_meshFill) > 0.0005f || (m_meshFill < 0f)) RebuildPile(m_shownFill);
            if (m_gfx != null && m_renderer.enabled) {
                if (m_active.Composition != null) m_gfx.Apply(m_active.Composition);
                m_gfx.Render(0);
            }
            UpdateStream(time);
        }

        /// <summary>Solves the cone level P for the fill (volume of clamp(P - k*d, floor, top)) and reshapes the mesh.</summary>
        private void RebuildPile(float fill) {
            m_meshFill = fill;
            if (fill <= 0.0005f) {
                m_renderer.enabled = false;
                m_surfaceAtDischarge = FloorAt(Discharge.y);
                return;
            }
            float want = fill * m_volumeMax, lo = FloorY, hi = PileTop + ReposeSlope * m_dMax;
            for (int it = 0; it < 26; it++) {
                float mid = (lo + hi) * 0.5f;
                if (Volume(mid) < want) lo = mid; else hi = mid;
            }
            float level = (lo + hi) * 0.5f;
            for (int v = 0; v < m_vertices.Length; v++) {
                float h = Mathf.Min(level - ReposeSlope * m_dist[v], PileTop);
                m_vertices[v].y = h > m_floor[v] + 0.02f ? h : m_floor[v] - 0.1f;
            }
            m_mesh.vertices = m_vertices;
            m_mesh.RecalculateNormals();
            m_renderer.enabled = true;
            m_surfaceAtDischarge = Mathf.Max(Mathf.Min(level, PileTop), FloorAt(Discharge.y));
        }

        private float Volume(float level) {
            float sum = 0f;
            for (int v = 0; v < m_dist.Length; v++) {
                float h = Mathf.Min(level - ReposeSlope * m_dist[v], PileTop) - m_floor[v];
                if (h > 0f) sum += h;
            }
            return sum;
        }

        private void UpdateStream(GameTime time) {
            if (m_systems.Length == 0) return;
            if (time.IsGamePaused) {
                if (!m_pausedByGame && m_systems[0].isEmitting) {
                    m_pausedByGame = true;
                    foreach (ParticleSystem ps in m_systems) ps.Pause(false);
                }
                return;
            }
            if (m_pausedByGame) {
                m_pausedByGame = false;
                foreach (ParticleSystem ps in m_systems) ps.Play(false);
            }
            // the stream lands on the pile: shorter fall, shorter life; the dust rises with the surface
            float fall = Mathf.Max(DischargeY - m_surfaceAtDischarge, 0.5f);
            float scale = Mathf.Sqrt(fall / T4FallHeight);
            for (int i = 0; i < m_systems.Length; i++) {
                ParticleSystem.MainModule main = m_systems[i].main;
                if (m_dust == null || !m_systems[i].transform.IsChildOf(m_dust)) main.startLifetimeMultiplier = m_baseLifetimes[i] * scale;
            }
            if (m_dust != null) {
                Vector3 p = m_dust.localPosition;
                m_dust.localPosition = new Vector3(p.x, m_surfaceAtDischarge + 0.75f, p.z);
            }
            foreach (ParticleSystem ps in m_systems) {
                if (m_active.Receiving) { if (!ps.isEmitting) ps.Play(false); }
                else if (ps.isEmitting) ps.Stop(false, ParticleSystemStopBehavior.StopEmitting);
            }
        }
    }
}

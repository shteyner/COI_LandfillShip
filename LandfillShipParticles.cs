using System.Linq;
using Mafi;
using Mafi.Core;
using Mafi.Core.Buildings.Cargo.Ships;
using Mafi.Core.Products;
using Mafi.Core.Terrain;
using Mafi.Unity;
using Mafi.Unity.Entities;
using Mafi.Unity.Particles;
using UnityEngine;

namespace LandfillShip;

/// <summary>
/// Attaches only Stacker T2's waste particle emitter to the custom ship. No tower
/// model is spawned; the controller moves the emitter above the actual dump target.
/// </summary>
[GlobalDependency(RegistrationMode.AsAllInterfaces, false, false)]
public sealed class LandfillShipParticlesFactory : IParticlesControllerFactory {
    private const string StackerTowerPrefab = "Assets/Base/Transports/StackerTower/StackerTower.prefab";
    private const string ParticleSystemName = "WasteParticles";
    private const string CloneName = "LandfillShipDumpParticles";

    private readonly AssetsDb m_assetsDb;

    public LandfillShipParticlesFactory(AssetsDb assetsDb, Mafi.Unity.Terrain.LooseProductMaterialManager looseMaterials) {
        m_assetsDb = assetsDb;
        // Piggy-backs on this DI-constructed factory to hand the loose-pile material manager to the hold renderer.
        LandfillShipCargoGfx.MaterialManager = looseMaterials;
    }

    public bool TryCreate(EntityMb entityMb, out IParticlesController controller) {
        controller = null;
        CargoShipV2 ship = entityMb.Entity as CargoShipV2;
        if (ship == null || ship.Prototype.Id != LandfillShipIds.Ship) {
            return false;
        }
        if (!m_assetsDb.TryGetSharedPrefab(StackerTowerPrefab, out GameObject prefab)) {
            Log.Error("LandfillShip: Stacker T2 prefab was not found; dumping particles disabled");
            return false;
        }

        ParticleSystem source = prefab.GetComponentsInChildren<ParticleSystem>(includeInactive: true)
            .FirstOrDefault(x => x.name == ParticleSystemName);
        if (source == null) {
            Log.Error("LandfillShip: Stacker T2 WasteParticles emitter was not found");
            return false;
        }

        GameObject instance = Object.Instantiate(source.gameObject);
        instance.name = CloneName;
        instance.transform.SetParent(entityMb.transform, worldPositionStays: false);
        instance.SetActive(true);
        ParticleSystem[] systems = instance.GetComponentsInChildren<ParticleSystem>(includeInactive: true);
        for (int i = 0; i < systems.Length; i++) {
            systems[i].Stop(withChildren: false, ParticleSystemStopBehavior.StopEmittingAndClear);
        }

        controller = new LandfillShipParticlesController(ship, instance, systems, source.transform.rotation);
        return true;
    }

    public void Remove(EntityMb entityMb) {
        // The emitter is parented to the ship EntityMb and is destroyed with it.
    }

    private sealed class LandfillShipParticlesController : IParticlesController {
        private struct Snapshot {
            public bool IsActive;
            public TerrainMaterialProto Material;
            public Tile2i TargetTile;
        }

        private readonly CargoShipV2 m_ship;
        private readonly GameObject m_root;
        private readonly ParticleSystem[] m_systems;
        private readonly float[] m_initialSimulationSpeeds;
        private readonly Quaternion m_emitterRotation;
        private Snapshot m_prepared;
        private Snapshot m_active;
        private TerrainMaterialProto m_lastMaterial;
        private float m_lastSpeedMultiplier = 1f;
        private bool m_pendingUnpause;
        private Transform m_muzzle;
        private Transform m_pitch;
        private bool m_rigSearched;

        public LandfillShipParticlesController(
            CargoShipV2 ship,
            GameObject root,
            ParticleSystem[] systems,
            Quaternion emitterRotation) {
            m_ship = ship;
            m_root = root;
            m_systems = systems;
            m_emitterRotation = emitterRotation;
            m_initialSimulationSpeeds = new float[systems.Length];
            for (int i = 0; i < systems.Length; i++) {
                m_initialSimulationSpeeds[i] = systems[i].main.simulationSpeed;
            }
        }

        public void SimEndUpdate() {
            LandfillShipJobProvider provider = m_ship.JobProvider as LandfillShipJobProvider;
            m_prepared = provider == null
                ? default
                : new Snapshot {
                    IsActive = provider.IsDumpingVisualActive,
                    Material = provider.VisualMaterial,
                    TargetTile = provider.VisualTargetTile
                };
        }

        public void SyncUpdate() {
            m_active = m_prepared;
        }

        public void RenderUpdateAfterSync(GameTime time) {
            if (m_lastMaterial != m_active.Material) {
                m_lastMaterial = m_active.Material;
                if (m_lastMaterial != null) {
                    Color color = m_lastMaterial.Graphics.ParticleColor.AsColor();
                    for (int i = 0; i < m_systems.Length; i++) {
                        ParticleSystem.MainModule main = m_systems[i].main;
                        main.startColor = color;
                    }
                }
            }

            if (m_lastSpeedMultiplier != time.GameSpeedMult) {
                m_lastSpeedMultiplier = time.GameSpeedMult;
                for (int i = 0; i < m_systems.Length; i++) {
                    ParticleSystem.MainModule main = m_systems[i].main;
                    main.simulationSpeed = m_initialSimulationSpeeds[i] * m_lastSpeedMultiplier;
                }
            }

            if (!m_active.IsActive) {
                return;
            }

            if (TryAimRainbow()) {
                return;
            }

            TerrainManager terrain = m_ship.Context.TerrainManager;
            Tile2iAndIndex tile = terrain.ExtendTileIndex(m_active.TargetTile);
            HeightTilesF groundHeight = terrain.GetHeight(tile.Index);
            Vector3 origin = new Tile3f(
                (m_active.TargetTile.X + 0.5f).ToFix32(),
                (m_active.TargetTile.Y + 0.5f).ToFix32(),
                groundHeight.Value).ToVector3();

            // Start above the rendered ship rather than above the seabed. Sea level is
            // zero tile height; keep a two-tile reserve even if the ship rolls on waves.
            float heightAboveShip = new HeightTilesF(12.ToFix32()).ToUnityUnits();
            float minimumHeightAboveSea = new HeightTilesF(2.ToFix32()).ToUnityUnits();
            origin.y = Mathf.Max(
                m_root.transform.parent.position.y + heightAboveShip,
                HeightTilesF.Zero.ToUnityUnits() + minimumHeightAboveSea);
            m_root.transform.position = origin;
            m_root.transform.rotation = m_emitterRotation;

            // Same gravity-based lifetime calculation as StackerParticlesController.
            float fallHeight = origin.y - groundHeight.ToUnityUnits();
            float lifetime = Mathf.Sqrt(Mathf.Max(fallHeight + 10f, 10f) * 2f / 4.905f);
            for (int i = 0; i < m_systems.Length; i++) {
                ParticleSystem.MainModule main = m_systems[i].main;
                main.startLifetime = lifetime;
            }
        }

        /// <summary>
        /// Rainbow discharge: emit from the bow nozzle muzzle along the barrel and pick the launch
        /// speed so the ballistic arc lands on the dump tile (sea surface or ground).
        /// </summary>
        private bool TryAimRainbow() {
            if (m_muzzle == null || m_pitch == null) {
                if (m_rigSearched) return false;
                m_rigSearched = true;
                Transform shipRoot = m_root.transform.parent;
                foreach (Transform t in shipRoot.GetComponentsInChildren<Transform>(true)) {
                    if (t.name == LandfillShipVisualPatches.NozzleMuzzleName) m_muzzle = t;
                    else if (t.name == LandfillShipVisualPatches.NozzlePitchName) m_pitch = t;
                }
                if (m_muzzle == null || m_pitch == null) {
                    Log.Warning("LandfillShip: nozzle muzzle not found; using the vertical dump emitter");
                    return false;
                }
                ConfigureForNozzle();
            }

            Vector3 origin = m_muzzle.position;
            Vector3 barrel = (m_muzzle.position - m_pitch.position).normalized;
            Vector3 target = LandfillShipVisualPatches.TargetWorldPoint(m_ship, m_active.TargetTile);
            float cosA = new Vector3(barrel.x, 0f, barrel.z).magnitude;
            if (cosA < 0.05f) return false;
            float tanA = barrel.y / cosA;

            // The nozzle holds still for small target drift (simulation deadband); the stream bends
            // the rest of the way: azimuth straight at the target, elevation from the barrel.
            Vector3 toTarget = target - origin;
            Vector3 flatToTarget = new Vector3(toTarget.x, 0f, toTarget.z);
            float distance = Mathf.Max(flatToTarget.magnitude, 2f);
            Vector3 azimuth = flatToTarget.sqrMagnitude > 1e-4f
                ? flatToTarget.normalized
                : new Vector3(barrel.x, 0f, barrel.z) / cosA;
            barrel = azimuth * cosA + Vector3.up * barrel.y;
            float drop = toTarget.y;
            float g = Mathf.Max(Physics.gravity.magnitude, 0.1f);
            float denominator = 2f * cosA * cosA * (distance * tanA - drop);
            if (denominator < 0.01f) denominator = 0.01f;
            float speed = Mathf.Clamp(Mathf.Sqrt(g * distance * distance / denominator), 2f, 80f);
            float flightTime = distance / (speed * cosA);

            m_root.transform.position = origin;
            m_root.transform.rotation = Quaternion.LookRotation(barrel, Vector3.up);
            for (int i = 0; i < m_systems.Length; i++) {
                ParticleSystem.MainModule main = m_systems[i].main;
                main.startSpeed = speed;
                main.startLifetime = flightTime;
            }
            return true;
        }

        private void ConfigureForNozzle() {
            for (int i = 0; i < m_systems.Length; i++) {
                ParticleSystem system = m_systems[i];
                system.transform.localPosition = Vector3.zero;
                system.transform.localRotation = Quaternion.identity;
                ParticleSystem.MainModule main = system.main;
                main.simulationSpace = ParticleSystemSimulationSpace.World;
                main.gravityModifier = 1f;
                ParticleSystem.ShapeModule shape = system.shape;
                shape.enabled = true;
                shape.shapeType = ParticleSystemShapeType.Cone;
                shape.angle = 2.5f;
                shape.radius = 0.35f;
                shape.radiusThickness = 1f;
                shape.position = Vector3.zero;
                shape.rotation = Vector3.zero;
                shape.scale = Vector3.one;
                ParticleSystem.VelocityOverLifetimeModule velocity = system.velocityOverLifetime;
                velocity.enabled = false;
                ParticleSystem.ForceOverLifetimeModule force = system.forceOverLifetime;
                force.enabled = false;
                ParticleSystem.LimitVelocityOverLifetimeModule limit = system.limitVelocityOverLifetime;
                limit.enabled = false;
                ParticleSystem.InheritVelocityModule inherit = system.inheritVelocity;
                inherit.enabled = false;
                ParticleSystem.CollisionModule collision = system.collision;
                collision.enabled = false;
            }
            Log.Info($"LandfillShip: rainbow nozzle emitter configured ({m_systems.Length} particle systems: "
                + string.Join(", ", m_systems.Select(s => s.name)) + ")");
        }

        public void RenderUpdate(GameTime time) {
            if (time.IsGamePaused) {
                if (m_systems.Length > 0 && m_systems[0].isEmitting) {
                    m_pendingUnpause = true;
                    for (int i = 0; i < m_systems.Length; i++) {
                        m_systems[i].Pause(withChildren: false);
                    }
                }
                return;
            }
            if (m_pendingUnpause) {
                m_pendingUnpause = false;
                for (int i = 0; i < m_systems.Length; i++) {
                    m_systems[i].Play(withChildren: false);
                }
            }

            for (int i = 0; i < m_systems.Length; i++) {
                if (m_active.IsActive) {
                    if (!m_systems[i].isEmitting) {
                        m_systems[i].Play(withChildren: false);
                    }
                } else if (m_systems[i].isEmitting) {
                    m_systems[i].Stop(withChildren: false, ParticleSystemStopBehavior.StopEmitting);
                }
            }
        }
    }
}

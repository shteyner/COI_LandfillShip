using System;
using System.Collections.Generic;
using Mafi;
using Mafi.Collections;
using Mafi.Core;
using Mafi.Core.Buildings.Cargo;
using Mafi.Core.Buildings.Cargo.Modules;
using Mafi.Core.Buildings.Cargo.Ships;
using Mafi.Core.Buildings.Cargo.Ships.Modules;
using Mafi.Core.Entities.Static;
using Mafi.Core.Products;
using Mafi.Unity;
using Mafi.Unity.Entities;
using Mafi.Unity.Particles;
using UnityEngine;

namespace LandfillShip;

/// <summary>
/// Drives the Stacker T2 tower on the landfill depot pier like a working vanilla stacker tower:
/// <list type="bullet">
/// <item>no ship near, or its hold is full, or it was sent away: it parks, carriage at the tower, boom along the rail;</item>
/// <item>the depot's ship (hold not full) comes close or is docked: the boom swings out over the berth;</item>
/// <item>cargo moves from the yard to the hold: the carriage crawls along the hold and back while the cart
/// shuttles between the near and the far side of the hold, and the stream falls from the cart (the tower's own
/// WasteParticles, coloured by the dominant material).</item>
/// </list>
/// The carriage (base_), boom (rotate_) and cart (move_) are moved like StackerTowerMb does, with the vanilla
/// Stacker T2 speeds and accelerations, one step per simulation tick, interpolated between syncs. Purely visual:
/// nothing is saved, after a load the tower starts from where the state machine puts it.
/// </summary>
[GlobalDependency(RegistrationMode.AsAllInterfaces, false, false)]
public sealed class LandfillDepotStacker : IParticlesControllerFactory {
    // ---- vanilla Stacker T2 (StackerData), per tick, metres (1 tile = 2 m) / degrees --------------------------
    private const float PivotMaxSpeed = 0.1f, PivotAcceleration = 0.002f;
    private const float CartMaxSpeed = 1f, CartAcceleration = 0.02f;
    private const float RotationMaxSpeed = 3f, RotationAcceleration = 0.01f;
    private const float CartMax = 40f, CartMin = 12f;
    /// <summary>How fast the dump point walks along the hold while loading (half the carriage top speed).</summary>
    private const float ScanSpeed = 0.05f;

    // ---- geometry: depot space (CargoDepotMb), see landfill-depot-geometry -------------------------------------
    /// <summary>The docked ship's hold opening (centre x -45, z 5; opening 79.5 x 18.9 m).</summary>
    private const float HoldNearX = -35.55f, HoldFarX = -54.45f, HoldZ0 = -34.75f, HoldZ1 = 44.75f;
    private const float HoldMargin = 2.5f;
    private static readonly Vector3 DockedShipCentre = new Vector3(-45f, 0f, 5f);
    /// <summary>The ship counts as "coming" inside this distance from its berth.</summary>
    private const float ApproachDistance = 160f;
    /// <summary>Carriage travel on the three rail segments (rail end at tower x 75, carriage half length 3).</summary>
    private const float PivotTravel = 72f;
    /// <summary>Hold cargo surface, depot y, from empty to full (for the stream's fall time).</summary>
    private const float HoldBottomY = -6f, HoldTopY = 1f;

    private const string PivotName = "base_16ppm_LOD0", BoomName = "rotate_16ppm_LOD0", CartName = "move_16ppm_LOD0";
    private const string ParticlesName = "WasteParticles";
    private const int LoadingHoldSteps = 15;
    /// <summary>A hold filled to this share counts as full (the last tick's crumbs may not fit).</summary>
    private const float ShipFullFill = 0.98f;

    private sealed class Activity {
        public volatile int LastStep = int.MinValue;
        public volatile CargoDepotModule Yard;
    }
    private static readonly Dictionary<int, Activity> s_activity = new Dictionary<int, Activity>();

    /// <summary>Simulation side: the yard moved cargo into the docked ship this tick.</summary>
    internal static void MarkLoading(CargoDepotModule yard) {
        CargoDepot depot = yard.Depot.ValueOrNull;
        if (depot == null) return;
        Activity a;
        lock (s_activity) {
            if (!s_activity.TryGetValue(depot.Id.Value, out a)) s_activity[depot.Id.Value] = a = new Activity();
        }
        a.Yard = yard;
        a.LastStep = yard.Context.SimLoopEvents.CurrentStep.Value;
    }

    private static Activity ActivityOf(CargoDepot depot) {
        lock (s_activity) {
            return s_activity.TryGetValue(depot.Id.Value, out Activity a) ? a : null;
        }
    }

    public bool TryCreate(EntityMb entityMb, out IParticlesController controller) {
        controller = null;
        if (!(entityMb.Entity is CargoDepot depot) || depot.Prototype.Id != LandfillShipIds.Depot) return false;
        controller = new Controller(depot, entityMb.transform);
        return true;
    }

    public void Remove(EntityMb entityMb) {
        if (entityMb.Entity is CargoDepot depot) lock (s_activity) s_activity.Remove(depot.Id.Value);
    }

    /// <summary>Port of StackerTower.calcSpeed: accelerate to the top speed, brake in time to stop at the target.</summary>
    private static float CalcSpeed(float delta, float speed, float maxSpeed, float acceleration) {
        float braking = speed * speed / (2f * acceleration);
        float wanted = Mathf.Abs(delta) <= braking ? 0f : Mathf.Sign(delta) * maxSpeed;
        if (Mathf.Abs(delta) < acceleration && Mathf.Abs(speed) <= acceleration) return delta; // settle exactly
        return wanted > speed ? Mathf.Min(speed + acceleration, wanted) : Mathf.Max(speed - acceleration, wanted);
    }

    private struct Pose {
        public float Pivot, Angle, Cart;
    }

    private struct Snapshot {
        public int Step;
        public bool HasShip, Docked, Loading, Departing;
        public Vector2 ShipPosition;
        public float ShipFill;
        public Color? StreamColor;
    }

    private sealed class Controller : IParticlesController {
        private readonly CargoDepot m_depot;
        private readonly Transform m_root;
        private Snapshot m_prepared, m_active;
        private int m_colorCountdown;
        private Color? m_lastColor;
        private readonly Dict<ProductProto, Quantity> m_breakdown = new Dict<ProductProto, Quantity>();

        // render side
        private bool m_bound, m_bindFailed;
        private int m_bindAttempts;
        private Transform[] m_pivots, m_booms, m_carts;
        private float[] m_pivotY, m_cartY;
        private ParticleSystem m_stream;
        private float m_streamBaseSpeed = 1f, m_lastSpeedMult = -1f;
        private bool m_pausedByGame;
        private Color? m_appliedColor;
        private Transform m_tower;
        // hold and berth in tower space: along = tower x (rail), across = tower z (towards the sea)
        private float m_alongMin, m_alongMax, m_acrossNear, m_acrossFar, m_parkAngle;
        private Vector3 m_berthWorld;

        // state machine (ticks)
        private int m_lastStep = int.MinValue;
        private Pose m_pose, m_posePrev;
        private float m_pivotSpeed, m_angleSpeed, m_cartSpeed;
        private float m_dumpAlong, m_scanDir = 1f;
        private bool m_cartToFar = true;

        public Controller(CargoDepot depot, Transform root) {
            m_depot = depot;
            m_root = root;
        }

        public void SimEndUpdate() {
            var snap = new Snapshot { Step = m_depot.Context.SimLoopEvents.CurrentStep.Value, StreamColor = m_prepared.StreamColor };
            CargoShipV2 ship = m_depot.CargoShip.ValueOrNull;
            if (ship != null) {
                snap.HasShip = true;
                snap.Docked = ship.IsDocked;
                snap.Departing = ship.DepartureRequestedByPlayer;
                snap.ShipPosition = ship.Position2f.ToVector2();
                long q = 0, c = 0;
                for (int i = 0; i < ship.Modules.Count; i++) {
                    CargoShipModule m = ship.Modules[i].ValueOrNull;
                    if (m == null) continue;
                    q += m.Quantity.Value;
                    c += m.Capacity.Value;
                }
                snap.ShipFill = c > 0 ? Mathf.Clamp01(q / (float)c) : 0f;
            }
            Activity activity = ActivityOf(m_depot);
            if (activity != null) {
                snap.Loading = snap.Docked && snap.Step - activity.LastStep <= LoadingHoldSteps;
                if (snap.Loading && m_colorCountdown-- <= 0) {
                    m_colorCountdown = 30;
                    snap.StreamColor = DominantColor(activity.Yard) ?? snap.StreamColor;
                }
            }
            m_prepared = snap;
        }

        /// <summary>The particle colour of the material the yard holds most of.</summary>
        private Color? DominantColor(CargoDepotModule yard) {
            if (yard?.Buffer.ValueOrNull is IMixedProductBuffer mixed) {
                m_breakdown.Clear();
                mixed.GetMixedBreakdown(m_breakdown);
                ProductProto best = null;
                Quantity bestQ = Quantity.Zero;
                foreach (KeyValuePair<ProductProto, Quantity> pair in m_breakdown)
                    if (pair.Value > bestQ) { best = pair.Key; bestQ = pair.Value; }
                if (best is LooseProductProto loose && loose.TerrainMaterial.HasValue)
                    m_lastColor = loose.TerrainMaterial.Value.Graphics.ParticleColor.AsColor();
            }
            return m_lastColor;
        }

        public void SyncUpdate() {
            m_active = m_prepared;
        }

        public void RenderUpdateAfterSync(GameTime time) {
            if (!m_bound && !TryBind()) return;
            int steps = m_lastStep == int.MinValue ? 1 : Mathf.Clamp(m_active.Step - m_lastStep, 0, 60);
            m_lastStep = m_active.Step;
            m_posePrev = m_pose;
            for (int i = 0; i < steps; i++) Step();
            UpdateStreamParams(time);
        }

        public void RenderUpdate(GameTime time) {
            if (!m_bound) return;
            float t = Mathf.Clamp01(time.AbsoluteT);
            Apply(new Pose {
                Pivot = Mathf.Lerp(m_posePrev.Pivot, m_pose.Pivot, t),
                Angle = Mathf.LerpAngle(m_posePrev.Angle, m_pose.Angle, t),
                Cart = Mathf.Lerp(m_posePrev.Cart, m_pose.Cart, t),
            });
            UpdateStream(time);
        }

        // ---------------------------------------------------------------------------------------------------
        private bool TryBind() {
            if (m_bindFailed) return false;
            if (m_bindAttempts++ > 600) {
                m_bindFailed = true;
                Log.Warning("LandfillShip: depot stacker tower parts not found; it stays still");
                return false;
            }
            Transform pivot = null, boom = null, cart = null;
            var pivots = new List<Transform>();
            var booms = new List<Transform>();
            var carts = new List<Transform>();
            foreach (Transform t in m_root.GetComponentsInChildren<Transform>(true)) {
                if (t.name.StartsWith("base_", StringComparison.Ordinal)) { pivots.Add(t); if (t.name == PivotName) pivot = t; }
                else if (t.name.StartsWith("rotate_", StringComparison.Ordinal)) { booms.Add(t); if (t.name == BoomName) boom = t; }
                else if (t.name.StartsWith("move_", StringComparison.Ordinal)) { carts.Add(t); if (t.name == CartName) cart = t; }
            }
            if (pivot == null || boom == null || cart == null || pivot.parent == null || pivot.parent.parent == null) return false;
            m_tower = pivot.parent.parent; // StackerTower root (body is at its origin)
            m_pivots = pivots.ToArray();
            m_booms = booms.ToArray();
            m_carts = carts.ToArray();
            m_pivotY = Array.ConvertAll(m_pivots, p => p.localPosition.y);
            m_cartY = Array.ConvertAll(m_carts, c => c.localPosition.y);

            // The stream: the LOD0 cart's WasteParticles; the other LODs' copies stay off.
            foreach (ParticleSystem ps in m_root.GetComponentsInChildren<ParticleSystem>(true)) {
                if (ps.name != ParticlesName) continue;
                ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                if (ps.transform.parent == cart && m_stream == null) {
                    m_stream = ps;
                    var r = ps.GetComponent<Renderer>();
                    if (r != null) r.enabled = true; // OnlyLod0 turned it off with the lower LOD meshes
                    m_streamBaseSpeed = ps.main.simulationSpeed;
                }
            }

            // Hold and berth, depot space -> tower space.
            Vector3 L(float x, float z) => m_tower.InverseTransformPoint(m_root.TransformPoint(new Vector3(x, 0f, z)));
            Vector3 a = L(HoldNearX - HoldMargin, HoldZ0 + HoldMargin), b = L(HoldFarX + HoldMargin, HoldZ1 - HoldMargin);
            m_alongMin = Mathf.Min(a.x, b.x);
            m_alongMax = Mathf.Max(a.x, b.x);
            float near = Mathf.Abs(a.z) < Mathf.Abs(b.z) ? a.z : b.z, far = Mathf.Abs(a.z) < Mathf.Abs(b.z) ? b.z : a.z;
            m_acrossNear = near;
            // The cart reaches 40 m from the boom axis; the far part of the hold beyond that gets the far row.
            m_acrossFar = Mathf.Sign(far) * Mathf.Min(Mathf.Abs(far), CartMax - 0.5f);
            m_parkAngle = 0f; // boom along the rail, over the pier
            m_berthWorld = m_root.TransformPoint(DockedShipCentre);

            m_pose = new Pose { Pivot = 0f, Angle = m_parkAngle, Cart = CartMax };
            m_posePrev = m_pose;
            m_dumpAlong = Mathf.Clamp(0f, m_alongMin, m_alongMax);
            m_bound = true;
            Log.Info($"LandfillShip: depot stacker bound (hold along {m_alongMin:F1}..{m_alongMax:F1}, across {m_acrossNear:F1}..{m_acrossFar:F1} m, stream {(m_stream != null)})");
            return true;
        }

        private enum Mode { Park, Ready, Load }

        private Mode CurrentMode() {
            if (m_active.Loading) return Mode.Load;
            // Done (hold full) or sent away: back to the parking pose, also while the ship still lies at the berth.
            if (!m_active.HasShip || m_active.Departing || m_active.ShipFill >= ShipFullFill) return Mode.Park;
            if (m_active.Docked) return Mode.Ready;
            Vector2 berth = new Vector2(m_berthWorld.x, m_berthWorld.z);
            return (m_active.ShipPosition - berth).magnitude <= ApproachDistance ? Mode.Ready : Mode.Park;
        }

        /// <summary>One simulation tick of the tower.</summary>
        private void Step() {
            Mode mode = CurrentMode();
            float pivotTarget, angleTarget, cartTarget;
            if (mode == Mode.Park) {
                pivotTarget = 0f;
                angleTarget = m_parkAngle;
                cartTarget = CartMax;
            } else {
                if (mode == Mode.Load) {
                    m_dumpAlong += m_scanDir * ScanSpeed;
                    if (m_dumpAlong >= m_alongMax) { m_dumpAlong = m_alongMax; m_scanDir = -1f; }
                    else if (m_dumpAlong <= m_alongMin) { m_dumpAlong = m_alongMin; m_scanDir = 1f; }
                } else {
                    m_dumpAlong = Mathf.Clamp(m_pose.Pivot, m_alongMin, m_alongMax);
                }
                float across = mode == Mode.Load ? (m_cartToFar ? m_acrossFar : m_acrossNear) : (m_acrossNear + m_acrossFar) * 0.5f;
                pivotTarget = Mathf.Clamp(m_dumpAlong, 0f, PivotTravel);
                // aim from where the carriage is now, like a real crane would
                float dx = m_dumpAlong - m_pose.Pivot;
                angleTarget = Mathf.Atan2(-across, dx) * Mathf.Rad2Deg; // Unity yaw: +x rotated by a -> (cos a, -sin a)
                cartTarget = Mathf.Clamp(Mathf.Sqrt(dx * dx + across * across), CartMin, CartMax);
                // The cart shuttles only once the boom is out over the hold.
                if (Mathf.Abs(Mathf.DeltaAngle(m_pose.Angle, angleTarget)) > 5f) cartTarget = m_pose.Cart;
                else if (mode == Mode.Load && Mathf.Abs(cartTarget - m_pose.Cart) < 0.3f && Mathf.Abs(m_cartSpeed) < 0.05f) m_cartToFar = !m_cartToFar;
            }

            m_pivotSpeed = CalcSpeed(pivotTarget - m_pose.Pivot, m_pivotSpeed, PivotMaxSpeed, PivotAcceleration);
            m_pose.Pivot = Mathf.Clamp(m_pose.Pivot + m_pivotSpeed, 0f, PivotTravel);
            m_angleSpeed = CalcSpeed(Mathf.DeltaAngle(m_pose.Angle, angleTarget), m_angleSpeed, RotationMaxSpeed, RotationAcceleration);
            m_pose.Angle = Mathf.Repeat(m_pose.Angle + m_angleSpeed + 180f, 360f) - 180f;
            m_cartSpeed = CalcSpeed(cartTarget - m_pose.Cart, m_cartSpeed, CartMaxSpeed, CartAcceleration);
            m_pose.Cart = Mathf.Clamp(m_pose.Cart + m_cartSpeed, CartMin, CartMax);
        }

        private void Apply(Pose pose) {
            for (int i = 0; i < m_pivots.Length; i++)
                m_pivots[i].localPosition = new Vector3(pose.Pivot, m_pivotY[i], 0f);
            Quaternion yaw = Quaternion.Euler(0f, pose.Angle, 0f);
            foreach (Transform boom in m_booms) boom.localRotation = yaw;
            for (int i = 0; i < m_carts.Length; i++)
                m_carts[i].localPosition = new Vector3(pose.Cart, m_cartY[i], m_carts[i].localPosition.z);
        }

        private void UpdateStreamParams(GameTime time) {
            if (m_stream == null) return;
            ParticleSystem.MainModule main = m_stream.main;
            if (m_active.StreamColor.HasValue && m_appliedColor != m_active.StreamColor) {
                m_appliedColor = m_active.StreamColor;
                main.startColor = m_appliedColor.Value;
            }
            if (m_lastSpeedMult != time.GameSpeedMult) {
                m_lastSpeedMult = time.GameSpeedMult;
                main.simulationSpeed = m_streamBaseSpeed * Mathf.Max(m_lastSpeedMult, 0.01f);
            }
            // vanilla: lifetime = sqrt(2 * fall / g), fall in tiles; here down to the cargo in the hold
            float surface = m_root.TransformPoint(new Vector3(0f, Mathf.Lerp(HoldBottomY, HoldTopY, m_active.ShipFill), 0f)).y;
            float fallTiles = (m_stream.transform.position.y - surface) / 2f;
            main.startLifetime = Mathf.Sqrt(Mathf.Max(fallTiles + 1f, 2f) * 2f / 4.905f);
        }

        private void UpdateStream(GameTime time) {
            if (m_stream == null) return;
            if (time.IsGamePaused) {
                if (m_stream.isEmitting) { m_pausedByGame = true; m_stream.Pause(true); }
                return;
            }
            if (m_pausedByGame) { m_pausedByGame = false; m_stream.Play(true); }
            // the stream runs while cargo moves and the cart is out over the hold
            bool over = m_active.Loading && m_pose.Cart >= Mathf.Abs(m_acrossNear) - 1f;
            if (over) { if (!m_stream.isEmitting) m_stream.Play(true); }
            else if (m_stream.isEmitting) m_stream.Stop(true, ParticleSystemStopBehavior.StopEmitting);
        }
    }
}

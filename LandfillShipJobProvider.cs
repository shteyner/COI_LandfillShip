using System;
using System.Reflection;
using Mafi;
using Mafi.Base;
using Mafi.Collections;
using Mafi.Core;
using Mafi.Core.Buildings.Cargo;
using Mafi.Core.Buildings.Cargo.Ships;
using Mafi.Core.Buildings.Cargo.Ships.Modules;
using Mafi.Core.Buildings.Mine;
using Mafi.Core.Entities.Static;
using Mafi.Core.PathFinding;
using Mafi.Core.Products;
using Mafi.Core.Terrain;
using Mafi.Core.Terrain.Designation;
using Mafi.Core.UiState;
using Mafi.Localization;
using Mafi.Numerics;
using Mafi.Serialization;

namespace LandfillShip;

/// <summary>
/// Loads real mixed mined material through vanilla cargo-depot modules, navigates
/// offshore, dumps its actual loose members at range, and returns for another load.
/// </summary>
public sealed class LandfillShipJobProvider : ICargoShipJobProvider, ICargoShipJobProviderReadonly {
    private enum State {
        WaitingForDesignation,
        Navigating,
        Dumping,
        Done,
        Loading
    }

    private const int DumpQuantityPerSecond = 105;
    private const int DumpIntervalTicks = 4;
    private const int DumpBatchQuantity = DumpQuantityPerSecond * DumpIntervalTicks / 60;
    private const int ExtendedStateMask = 0x10000000;
    private const int NavigationFailureMask = 0x0fffffff;
    private const int SeawardAxisMask = 0x20000000;
    private const int SeawardDirectionMask = 0x40000000;
    private const int NavigationRetryTicks = 120;
    private const int FullZoneStableTicks = 7;
    private const int MaxNavigationFailures = 5;
    private const int MinimumImmediateDumpDistance = 20;
    private const int FuelAccumulatorPerUnit = 3600;
    private const int DrivingFuelPerMinute = 5;
    private const int DumpingFuelPerMinute = 12;
    private const int LowFuelReturnThreshold = 25;
    private const int DepartureFuelPercent = 35;
    private const int FuelConsumptionDisplayRefreshTicks = 60;
    public const int DumpRangeTiles = 60;

    private static readonly Action<object, BlobWriter> s_serializeDataDelayedAction;
    private static readonly Action<object, BlobReader> s_deserializeDataDelayedAction;
    private static readonly FieldInfo s_bufferField =
        typeof(CargoShipModule).GetField("m_buffer", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(CargoShipModule).FullName, "m_buffer");

    private CargoShipV2 m_ship;
    private LooseProductProto m_mixedMaterial;
    private LandfillShipMaintenanceAdapter m_maintenanceAdapter;
    private int m_fuelConsumptionAccumulator;

    [DoNotSave]
    private long m_drivingFuelTicks;

    [DoNotSave]
    private long m_dumpingFuelTicks;

    [DoNotSave]
    private TerrainManager m_terrainManager;

    [DoNotSave]
    private ITerrainDumpingManager m_dumpingManager;

    [DoNotSave]
    private ShipsClearancePathabilityProvider m_pathabilityProvider;

    [DoNotSave]
    private MineTowersManager m_towersManager;

    private Option<TerrainDesignation> m_designation;
    private TerrainMaterialProto m_visualMaterial;

    [DoNotSave]
    private string m_dumpingWarning;

    [DoNotSave]
    private string m_lastRouteDecision = "No route selection yet";

    [DoNotSave]
    private int m_lastDumpConsumed;

    [DoNotSave]
    private int m_lastDumpTilesAffected;

    [DoNotSave]
    private Tile2i m_lastDumpCoord;

    [DoNotSave]
    private string m_lastDumpHeights = "none";

    [DoNotSave]
    private long m_dumpSequence;

    [DoNotSave]
    private int m_displayedFuelConsumptionPerMinute;

    [DoNotSave]
    private int m_fuelConsumptionDisplayTicks;

    internal LandfillShipMaintenanceAdapter MaintenanceAdapter => m_maintenanceAdapter;
    /// <summary>In units of the current fuel (hydrogen burns more units for the same work).</summary>
    internal int CurrentFuelConsumptionPerMinute => LandfillShipFuelPatches.ScaleForFuel(m_ship, m_displayedFuelConsumptionPerMinute);

    public bool IsDumpingVisualActive =>
        m_state == State.Dumping && m_visualMaterial != null && m_designation.HasValue && m_nozzleAligned;

    // ---- Bow rainbow nozzle (simulated, so it stops on pause and scales with game speed) ----
    /// <summary>Nozzle yaw relative to the bow, degrees counter-clockwise in tile space (Unity local yaw = -angle).</summary>
    internal float NozzleAngleDeg => m_nozzleAngleDeg;
    internal bool NozzleAligned => m_nozzleAligned;
    private const float NozzleTurnDegPerTick = 1.5f;
    // Hysteresis: hold the nozzle while the target stays within the deadband (the stream bends
    // instead); once it drifts further, turn until aimed within NozzleSettleDeg, then hold again.
    private const float NozzleDeadbandDeg = 8f;
    private const float NozzleSettleDeg = 0.5f;
    private bool m_nozzleTurning;
    private const float NozzleAccelDegPerTick2 = 0.05f; // 0 -> 1.5 deg/tick in 3 s of game time
    private float m_nozzleSpeed;
    private const float NozzleOffsetTiles = 26.3f; // Nozzle_Yaw is 52.6 m ahead of the ship centre.
    private float m_nozzleAngleDeg;
    private bool m_nozzleAligned;

    private void updateNozzle() {
        float target = 0f;
        bool aiming = m_state == State.Dumping && m_designation.HasValue;
        if (aiming) {
            float heading = m_ship.Direction.Degrees.ToFloat();
            float headingRad = heading * UnityEngine.Mathf.Deg2Rad;
            float nozzleX = m_ship.Position2f.X.ToFloat() + NozzleOffsetTiles * UnityEngine.Mathf.Cos(headingRad);
            float nozzleY = m_ship.Position2f.Y.ToFloat() + NozzleOffsetTiles * UnityEngine.Mathf.Sin(headingRad);
            Tile2i center = OceanDumpingUtility.GetDesignationCenter(m_designation.Value);
            float dx = center.X + 0.5f - nozzleX;
            float dy = center.Y + 0.5f - nozzleY;
            target = dx * dx + dy * dy > 1f
                ? UnityEngine.Mathf.DeltaAngle(0f, UnityEngine.Mathf.Atan2(dy, dx) * UnityEngine.Mathf.Rad2Deg - heading)
                : m_nozzleAngleDeg;
        }
        float error = UnityEngine.Mathf.Abs(UnityEngine.Mathf.DeltaAngle(m_nozzleAngleDeg, target));
        if (!aiming) {
            m_nozzleTurning = error > NozzleSettleDeg; // stow forward
        } else if (error > NozzleDeadbandDeg) {
            m_nozzleTurning = true;
        } else if (error <= NozzleSettleDeg) {
            m_nozzleTurning = false;
        }
        if (m_nozzleTurning) {
            // Trapezoid profile: accelerate gently, cap at the max rate, and brake so it stops on target.
            float brakeSpeed = UnityEngine.Mathf.Sqrt(2f * NozzleAccelDegPerTick2 * error);
            float wanted = UnityEngine.Mathf.Min(NozzleTurnDegPerTick, brakeSpeed);
            m_nozzleSpeed = UnityEngine.Mathf.MoveTowards(m_nozzleSpeed, wanted, NozzleAccelDegPerTick2);
            m_nozzleAngleDeg = UnityEngine.Mathf.DeltaAngle(0f,
                UnityEngine.Mathf.MoveTowardsAngle(m_nozzleAngleDeg, target, UnityEngine.Mathf.Max(m_nozzleSpeed, 0.01f)));
        } else {
            m_nozzleSpeed = 0f;
        }
        m_nozzleAligned = aiming && !m_nozzleTurning;
    }

    public TerrainMaterialProto VisualMaterial => m_visualMaterial;

    public Tile2i VisualTargetTile => m_designation.HasValue
        ? OceanDumpingUtility.GetDesignationCenter(m_designation.Value)
        : default;

    public bool HasDesignation => m_designation.HasValue;

    public Tile2i DesignationOrigin => m_designation.HasValue
        ? m_designation.Value.OriginTileCoord
        : default;

    public string GetZoneUiText() {
        if (m_designation.IsNone) {
            return LandfillStrings.ZoneNone.TranslatedString;
        }
        Tile2i origin = m_designation.Value.OriginTileCoord;
        return LandfillStrings.Zone.Format(origin.X.ToString(), origin.Y.ToString()).Value;
    }

    // Kept in the 0.6.1 serialized layout. This obsolete cargo field now stores
    // the selected tower ID; zero means that all towers have equal priority.
    private PartialQuantity m_remainingDirt;
    private State m_state;
    private int m_ticks;
    private int m_retryTicks;
    // Not saved: only throttles retries after a failed attempt to sail off the map for a fuel switch.
    private int m_fuelSwitchRetryTicks;
    // Continuous discharge after a "full" zone settled again (deep water: material slides off the edges).
    private int m_topUpTicks;
    private const int SettleTopUpTicks = 240;
    private int m_navigationFailures;

    private int routeDirection {
        get => (m_navigationFailures & int.MinValue) != 0 ? -1 : 1;
        set => m_navigationFailures = value < 0
            ? m_navigationFailures | int.MinValue
            : m_navigationFailures & ~int.MinValue;
    }

    private RelTile2i seawardStep {
        get {
            int direction = (m_navigationFailures & SeawardDirectionMask) != 0 ? -1 : 1;
            return (m_navigationFailures & SeawardAxisMask) != 0
                ? new RelTile2i(direction, 0)
                : new RelTile2i(0, direction);
        }
        set {
            m_navigationFailures &= ~(SeawardAxisMask | SeawardDirectionMask);
            if (value.X != 0) {
                m_navigationFailures |= SeawardAxisMask;
                if (value.X < 0) {
                    m_navigationFailures |= SeawardDirectionMask;
                }
            } else if (value.Y < 0) {
                m_navigationFailures |= SeawardDirectionMask;
            }
        }
    }

    private int navigationFailureCount {
        get => m_navigationFailures & NavigationFailureMask;
        set => m_navigationFailures = (m_navigationFailures & ~NavigationFailureMask)
            | (value & NavigationFailureMask);
    }

    public LandfillShipJobProvider(
        CargoShipV2 ship,
        TerrainManager terrainManager,
        ITerrainDumpingManager dumpingManager,
        ShipsClearancePathabilityProvider pathabilityProvider,
        MineTowersManager towersManager,
        LooseProductProto mixedMaterial) {
        m_ship = ship;
        m_terrainManager = terrainManager;
        m_dumpingManager = dumpingManager;
        m_pathabilityProvider = pathabilityProvider;
        m_towersManager = towersManager;
        m_mixedMaterial = mixedMaterial;
        m_remainingDirt = PartialQuantity.Zero;
        m_state = State.Loading;
        LandfillShipFuelPatches.NormalizeFuel(ship);
        m_maintenanceAdapter = new LandfillShipMaintenanceAdapter(ship);
    }

    public bool IsValid() {
        if (m_ship == null || m_ship.IsDestroyed || m_ship.Prototype.Id != LandfillShipIds.Ship) {
            return false;
        }
        CargoDepot depot = m_ship.AssignedDepot.ValueOrNull;
        return depot != null
            && !depot.IsDestroyed
            && depot.Prototype.Id == LandfillShipIds.Depot
            && depot.CargoShip.ValueOrNull == m_ship;
    }

    public bool IsDepartNowAvailable(out LocStrFormatted reason) {
        reason = LandfillStrings.DepartOnlyFull;
        return false;
    }

    public LocStrFormatted GetShipStatus(out StateForUi state) {
        state = m_state == State.Done ? StateForUi.Warning : StateForUi.Positive;
        if (m_ship.HasJobs && m_ship.CurrentJob.HasValue) {
            return m_ship.CurrentJob.Value.JobInfo;
        }
        if (m_dumpingWarning != null) {
            state = StateForUi.Warning;
            return m_dumpingWarning.AsLoc();
        }

        switch (m_state) {
            case State.Loading:
                return LandfillStrings.Loading.Format(getMixedMaterialQuantity().ToString(), getMixedMaterialCapacity().ToString());
            case State.WaitingForDesignation:
                if (m_designation.IsNone) {
                    state = StateForUi.Warning;
                    return LandfillStrings.NeedDesignation;
                }
                if (m_retryTicks > 0) {
                    state = StateForUi.Warning;
                    return LandfillStrings.WaitingRetry;
                }
                return LandfillStrings.Preparing;
            case State.Navigating:
                return LandfillStrings.SailingTo.Format(GetZoneUiText());
            case State.Dumping:
                return LandfillStrings.Dumping.Format(DumpQuantityPerSecond.ToString(), getMixedMaterialQuantity().ToString());
            case State.Done:
                return LandfillStrings.Stopped;
            default:
                return LocStrFormatted.Empty;
        }
    }

    public MineTower GetPriorityTower() {
        int towerId = m_remainingDirt.Value.IntegerPart;
        if (towerId == 0 || m_towersManager == null) {
            return null;
        }
        for (int i = 0; i < m_towersManager.Towers.Count; i++) {
            MineTower tower = m_towersManager.Towers[i];
            if (tower.Id.Value == towerId && !tower.IsDestroyed) {
                return tower;
            }
        }
        return null;
    }

    public void SetPriorityTower(MineTower tower) {
        m_remainingDirt = new PartialQuantity(tower?.Id.Value ?? 0);
        LandfillShipZoneReservations.Release(m_ship.Id.Value);
        m_designation = Option<TerrainDesignation>.None;
        restartDesignationSelection();
        Log.Info(
            $"LandfillShip SHIP #{m_ship.Id.Value}: dumping route priority set to " +
            (tower == null ? "all towers" : $"tower #{tower.Id.Value}"));
    }

    private void restartDesignationSelection() {
        m_state = State.WaitingForDesignation;
        m_ticks = 0;
        m_retryTicks = 0;
        m_navigationFailures = 0;
        m_visualMaterial = null;
    }

    public void Destroy() {
        LandfillShipZoneReservations.Release(m_ship.Id.Value);
        m_designation = Option<TerrainDesignation>.None;
    }

    public void SimUpdate() {
        ensureCurrentZoneReservation();
        m_maintenanceAdapter.UpdateMaintenanceMode();
        updateFuelConsumptionDisplay();
        consumeFuelForCurrentTick();
        updateNozzle();
        updateCargoComposition();
        if (m_state == State.Done || m_ship.HasJobs) {
            return;
        }
        if (m_ship.PendingFuelToChangeTo.HasValue && !m_ship.IsAtWorld && leaveToSwitchFuel()) {
            return;
        }
        if (m_ship.IsAtWorld) {
            m_ship.SetAtHomeAtMapEdge(m_ship.AssignedDockEntity);
            return;
        }

        switch (m_state) {
            case State.Loading:
                updateLoading();
                break;
            case State.WaitingForDesignation:
                updateWaiting();
                break;
            case State.Navigating:
                updateNavigating();
                break;
            case State.Dumping:
                updateDumping();
                break;
        }
    }

    /// <summary>
    /// A fuel switch ordered in the ship's menu is applied by vanilla once the ship is off the map with no jobs, as
    /// for a cargo ship. Sail off now; the ship is then brought back to the map edge (see SimUpdate) and returns to
    /// the depot, keeping its saved dumping route. Returns false if the ship cannot leave right now.
    /// </summary>
    private bool leaveToSwitchFuel() {
        if (m_fuelSwitchRetryTicks > 0) {
            m_fuelSwitchRetryTicks--;
            return false;
        }
        if (m_ship.LeaveToWorld().HasValue) {
            m_fuelConsumptionAccumulator = 0;
            returnToPort(null);
            Log.Info(
                $"LandfillShip SHIP #{m_ship.Id.Value}: sailing off the map to switch fuel from {m_ship.FuelProto.Id} " +
                $"to {m_ship.PendingFuelToChangeTo.Value.Id}");
            return true;
        }
        // No way off the map (e.g. a closed lake): switch at the depot instead so the paid switch is not stuck.
        m_fuelSwitchRetryTicks = 600;
        CargoDepot depot = m_ship.AssignedDepot.ValueOrNull;
        if (depot != null && m_ship.IsDocked && m_ship.DockedAt.ValueOrNull == depot) {
            ProductProto oldFuel = m_ship.FuelProto;
            LandfillShipFuelPatches.ApplyPendingFuelChange(m_ship);
            m_fuelConsumptionAccumulator = 0;
            Log.Warning(
                $"LandfillShip SHIP #{m_ship.Id.Value}: cannot sail off the map; fuel switched from {oldFuel.Id} " +
                $"to {m_ship.FuelProto.Id} at the depot");
        }
        return false;
    }

    private void updateFuelConsumptionDisplay() {
        if (m_fuelConsumptionDisplayTicks > 0) {
            m_fuelConsumptionDisplayTicks--;
            return;
        }
        m_displayedFuelConsumptionPerMinute = getCurrentFuelConsumptionPerMinute();
        m_fuelConsumptionDisplayTicks = FuelConsumptionDisplayRefreshTicks - 1;
    }

    private int getCurrentFuelConsumptionPerMinute() {
        if (m_ship.IsDocked) {
            return 0;
        }
        if (m_ship.HasJobs && m_ship.IsMoving) {
            return DrivingFuelPerMinute;
        }
        if (m_state == State.Dumping && !m_ship.HasJobs) {
            return DumpingFuelPerMinute;
        }
        return 0;
    }

    private void consumeFuelForCurrentTick() {
        int consumptionPerMinute = getCurrentFuelConsumptionPerMinute();
        m_fuelConsumptionAccumulator += consumptionPerMinute;
        if (consumptionPerMinute == DrivingFuelPerMinute) {
            m_drivingFuelTicks++;
        } else if (consumptionPerMinute == DumpingFuelPerMinute) {
            m_dumpingFuelTicks++;
        }
        // Rates are in diesel units; one unit of a less energy-dense fuel lasts proportionally shorter.
        int accumulatorPerUnit = LandfillShipFuelPatches.AccumulatorPerUnit(m_ship, FuelAccumulatorPerUnit);
        while (m_fuelConsumptionAccumulator >= accumulatorPerUnit) {
            if (m_ship.FuelBuffer.Quantity.IsPositive) {
                m_ship.ConsumeFuel(1.Quantity());
            }
            m_fuelConsumptionAccumulator -= accumulatorPerUnit;
        }

        Quantity fuel = m_ship.FuelBuffer.Quantity;
        if (m_state != State.Loading && m_state != State.Done && fuel <= LandfillShipFuelPatches.ScaleForFuel(m_ship, LowFuelReturnThreshold).Quantity()) {
            string reason = fuel.IsNotPositive
                ? LandfillStrings.FuelEmpty.TranslatedString
                : LandfillStrings.FuelLow.Format(fuel.ToString(), m_ship.FuelBuffer.Capacity.ToString()).Value;
            returnToPort(reason);
            Log.Info(
                $"LandfillShip SHIP #{m_ship.Id.Value}: low {m_ship.FuelProto.Id} reserve {fuel}/{m_ship.FuelBuffer.Capacity}; " +
                "returning to depot before continuing the saved dumping route");
        }
    }

    private void returnToPort(string reason) {
        m_visualMaterial = null;
        m_dumpingWarning = reason;
        m_state = State.Loading;
        m_ticks = 0;
        m_retryTicks = 0;
    }

    private void updateLoading() {
        CargoDepot depot = m_ship.AssignedDepot.ValueOrNull;
        if (depot == null || depot.IsDestroyed) {
            return;
        }
        if (!m_ship.IsDocked) {
            m_ship.NavigateToDock(depot);
            return;
        }
        if (m_ship.DockedAt.ValueOrNull != depot) {
            Log.Warning($"LandfillShip SHIP #{m_ship.Id.Value}: docked at an unexpected entity");
            return;
        }
        if (depot.IsUnloadingCargo()) {
            return;
        }

        Quantity capacity = getMixedMaterialCapacity();
        Quantity quantity = getMixedMaterialQuantity();
        Quantity target = capacity;
        if (capacity.IsNotPositive || quantity < target) {
            if (m_retryTicks++ >= 600) {
                m_retryTicks = 0;
                Log.Info(
                    $"LandfillShip SHIP #{m_ship.Id.Value}: waiting for real mixed mined material {quantity}/{target}. " +
                    "Assign mixed mined material to loose modules of the dedicated landfill depot.");
            }
            return;
        }

        Quantity fuel = m_ship.FuelBuffer.Quantity;
        Quantity fuelCapacity = m_ship.FuelBuffer.Capacity;
        // Leave as soon as the tank holds more than 35 %; the depot keeps refuelling until then.
        if ((long)fuel.Value * 100L <= (long)fuelCapacity.Value * DepartureFuelPercent) {
            if (m_retryTicks++ >= 600) {
                m_retryTicks = 0;
                Log.Info(
                    $"LandfillShip SHIP #{m_ship.Id.Value}: waiting for the landfill depot to refill {m_ship.FuelProto.Id} " +
                    $"{fuel}/{fuelCapacity} above {DepartureFuelPercent}% before resuming the saved dumping route.");
            }
            return;
        }

        m_retryTicks = 0;
        m_dumpingWarning = null;
        Log.Info(
            $"LandfillShip SHIP #{m_ship.Id.Value}: mixed material {quantity}/{capacity}, " +
            $"{m_ship.FuelProto.Id} {fuel}/{fuelCapacity}; resuming the saved dumping route");
        m_state = State.WaitingForDesignation;
    }

    private bool isZoneAvailable(TerrainDesignation designation) {
        return LandfillShipZoneReservations.IsAvailable(designation, m_ship.Id.Value);
    }

    private void ensureCurrentZoneReservation() {
        TerrainDesignation designation = m_designation.ValueOrNull;
        if (designation == null) {
            return;
        }
        if (!OceanDumpingUtility.IsEligible(designation)) {
            LandfillShipZoneReservations.Release(m_ship.Id.Value);
            m_designation = Option<TerrainDesignation>.None;
            m_visualMaterial = null;
            if (m_state != State.Loading) {
                m_state = State.WaitingForDesignation;
            }
            return;
        }
        if (LandfillShipZoneReservations.IsReservedBy(designation, m_ship.Id.Value)
            || LandfillShipZoneReservations.TryReserve(designation, m_ship.Id.Value)) {
            return;
        }

        int owner = LandfillShipZoneReservations.GetOwner(designation);
        m_lastRouteDecision =
            $"zone-conflict: zone {designation.OriginTileCoord} is reserved by ship #{owner}";
        m_dumpingWarning = LandfillStrings.ZoneReservedBy.Format(owner.ToString()).Value;
        m_designation = Option<TerrainDesignation>.None;
        m_visualMaterial = null;
        m_retryTicks = 0;
        if (m_state != State.Loading) {
            m_state = State.WaitingForDesignation;
        }
    }

    private bool isCurrentDesignationUsable() {
        TerrainDesignation designation = m_designation.ValueOrNull;
        return OceanDumpingUtility.IsEligible(designation)
            && LandfillShipZoneReservations.IsReservedBy(designation, m_ship.Id.Value)
            && OceanDumpingUtility.HasUsefulDumpingWork(m_terrainManager, designation);
    }

    /// <summary>
    /// Open-sea mode: used only when no shore route can start (no usable zone touches land).
    /// Without a shore normal there is no seaward step; alongshore stepping then walks along X.
    /// </summary>
    private TerrainDesignation findOpenSeaFallback(Tile2f from) {
        TerrainDesignation zone = OceanDumpingUtility.FindOpenSeaZone(
            m_dumpingManager, m_terrainManager, from, GetPriorityTower(), isZoneAvailable);
        if (zone != null) {
            seawardStep = default;
            routeDirection = 1;
        }
        return zone;
    }

    private void selectNextDesignation() {
        TerrainDesignation current = m_designation.ValueOrNull;
        TerrainDesignation next;
        string decision;
        if (current == null) {
            decision = "route-start";
            next = OceanDumpingUtility.FindRouteStart(
                m_dumpingManager,
                m_terrainManager,
                m_ship.Position2f,
                GetPriorityTower(),
                out int newRouteDirection,
                out RelTile2i newSeawardStep,
                isZoneAvailable);
            routeDirection = newRouteDirection;
            seawardStep = newSeawardStep;
            if (next == null) {
                next = findOpenSeaFallback(m_ship.Position2f);
                if (next != null) {
                    decision = "open-sea-start";
                }
            }
        } else {
            int newRouteDirection = routeDirection;
            next = null;
            if (!OceanDumpingUtility.HasUsefulDumpingWork(m_terrainManager, current)) {
                next = OceanDumpingUtility.FindSettlementRepairZone(
                    m_dumpingManager,
                    m_terrainManager,
                    current,
                    routeDirection,
                    seawardStep,
                    isZoneAvailable);
            }
            if (next != null) {
                decision = "settlement-repair";
            } else {
                next = OceanDumpingUtility.FindNextRouteZone(
                    m_dumpingManager,
                    m_terrainManager,
                    current,
                    ref newRouteDirection,
                    seawardStep,
                    out string routeStep,
                    isZoneAvailable);
                decision = routeStep;
            }
            if (next == null) {
                TerrainDesignation disconnected = OceanDumpingUtility.FindRouteStart(
                    m_dumpingManager,
                    m_terrainManager,
                    m_ship.Position2f,
                    GetPriorityTower(),
                    out int disconnectedDirection,
                    out RelTile2i disconnectedSeawardStep,
                    isZoneAvailable);
                if (disconnected != null) {
                    next = disconnected;
                    decision = "disconnected-route-start";
                    newRouteDirection = disconnectedDirection;
                    seawardStep = disconnectedSeawardStep;
                }
            }
            if (next == null) {
                // No zone touches land: keep filling open-sea zones, nearest to the one just finished.
                next = findOpenSeaFallback(OceanDumpingUtility.GetDesignationCenter(current).CenterTile2f);
                if (next != null) {
                    decision = "open-sea-next";
                    newRouteDirection = 1;
                }
            }
            routeDirection = newRouteDirection;
        }

        if (next == null) {
            m_retryTicks = 600;
            if (current == null) {
                m_lastRouteDecision = "route-start-wait: no eligible unreserved zone; retry in 600 ticks";
                m_dumpingWarning = LandfillStrings.NoFreeZone.TranslatedString;
                m_designation = Option<TerrainDesignation>.None;
                return;
            }

            Tile2i origin = current.OriginTileCoord;
            m_lastRouteDecision =
                $"route-complete-wait: holding {origin}; waiting for the next unreserved alongshore/seaward zone";
            m_dumpingWarning = LandfillStrings.RoutePassDone.Format(origin.X.ToString(), origin.Y.ToString()).Value;
            m_designation = Option<TerrainDesignation>.Create(current);
            return;
        }

        if (!LandfillShipZoneReservations.TryReserve(next, m_ship.Id.Value)) {
            m_retryTicks = NavigationRetryTicks;
            m_lastRouteDecision = $"reservation-conflict: {next.OriginTileCoord}; retry in {NavigationRetryTicks} ticks";
            m_dumpingWarning = LandfillStrings.ZoneTaken.TranslatedString;
            return;
        }

        m_retryTicks = 0;
        m_topUpTicks = 0;
        m_dumpingWarning = null;
        m_lastRouteDecision = $"{decision}: reserved {next.OriginTileCoord}";
        m_designation = Option<TerrainDesignation>.Create(next);
    }

    private void updateWaiting() {
        if (m_retryTicks > 0) {
            m_retryTicks--;
            return;
        }
        if (getMixedMaterialQuantity().IsNotPositive) {
            m_state = State.Loading;
            return;
        }
        if (!isCurrentDesignationUsable()) {
            TerrainDesignation current = m_designation.ValueOrNull;
            if (current != null
                && OceanDumpingUtility.IsEligible(current)
                && !OceanDumpingUtility.HasUsefulDumpingWork(m_terrainManager, current)) {
                // Match the vanilla seven-tick settling checks. A single full
                // reading is not enough: restart the short stable interval
                // whenever any required vertex drops again.
                m_ticks++;
                if (m_ticks <= FullZoneStableTicks) {
                    return;
                }
            }
            m_ticks = 0;
            selectNextDesignation();
            if (m_retryTicks > 0) {
                if (!m_ship.IsDocked) {
                    returnToPort(m_dumpingWarning ?? LandfillStrings.NoWork.TranslatedString);
                }
                return;
            }
        }
        if (m_designation.IsNone) {
            return;
        }

        if (canDumpFromHere()) {
            if (m_ticks > 0) {
                // The zone read full and then dropped again while settling: keep the stream running
                // for a few seconds instead of one batch per settle check.
                m_ticks = 0;
                m_topUpTicks = SettleTopUpTicks;
                m_state = State.Dumping;
                updateDumpVisual();
                return;
            }
            startDumping("zone reachable from the current position");
            return;
        }
        if (!tryFindDumpingPosition(out Tile2i target)) {
            m_retryTicks = NavigationRetryTicks;
            Log.Warning($"LandfillShip SHIP #{m_ship.Id.Value}: no pathable offshore dumping position found");
            return;
        }

        m_ship.GoTo(target);
        m_state = State.Navigating;
        Log.Info(
            $"LandfillShip SHIP #{m_ship.Id.Value}: navigating to offshore dumping position {target}; " +
            $"route direction={routeDirection}, seaward step={seawardStep}, range limit={DumpRangeTiles} tiles");
    }

    private void updateNavigating() {
        if (!isCurrentDesignationUsable()) {
            m_state = State.WaitingForDesignation;
            return;
        }
        if (canDumpFromHere()) {
            startDumping("arrived at offshore dumping position");
            return;
        }

        if (m_staging) {
            m_staging = false;
            Log.Info($"LandfillShip SHIP #{m_ship.Id.Value}: reached staging point {m_ship.Position2f}; lining up on the zone");
            m_state = State.WaitingForDesignation;
            return;
        }
        navigationFailureCount = navigationFailureCount + 1;
        if (navigationFailureCount >= MaxNavigationFailures) {
            m_state = State.Done;
            Log.Error($"LandfillShip SHIP #{m_ship.Id.Value}: navigation failed {navigationFailureCount} times; stopping");
            return;
        }

        Log.Warning($"LandfillShip SHIP #{m_ship.Id.Value}: outside dumping range, retry {navigationFailureCount}");
        m_retryTicks = NavigationRetryTicks;
        m_state = State.WaitingForDesignation;
    }

    private void startDumping(string reason) {
        m_state = State.Dumping;
        m_ticks = 0;
        m_dumpingWarning = null;
        navigationFailureCount = 0;
        updateDumpVisual();
        Log.Info(
            $"LandfillShip SHIP #{m_ship.Id.Value}: {reason} at {m_ship.Position2f}; " +
            $"real mixed mined material={getMixedMaterialQuantity()}, range={DumpRangeTiles}, " +
            $"rate={DumpQuantityPerSecond}/s");
    }

    private void updateDumping() {
        if (!isCurrentDesignationUsable() && m_topUpTicks <= 0) {
            m_state = State.WaitingForDesignation;
            m_visualMaterial = null;
            return;
        }
        if (!canDumpFromHere()) {
            m_state = State.WaitingForDesignation;
            m_visualMaterial = null;
            m_topUpTicks = 0;
            return;
        }

        if (getMixedMaterialQuantity().IsNotPositive) {
            // Keep the last zone and route direction so the next full load resumes
            // the same pass instead of choosing a new closest zone at the depot.
            m_state = State.Loading;
            m_visualMaterial = null;
            Log.Info($"LandfillShip SHIP #{m_ship.Id.Value}: real mixed mined material exhausted; returning to depot");
            return;
        }

        // Discharge only once the bow nozzle points at the zone.
        if (!m_nozzleAligned) {
            m_ticks = 0;
            return;
        }

        // Match Stacker T2: seven-unit batches every four ticks, averaging 105 units/s.
        m_ticks++;
        if (m_ticks < DumpIntervalTicks) {
            return;
        }
        m_ticks = 0;
        Quantity consumed = dumpMixedBatch();
        if (consumed.IsNotPositive && m_topUpTicks > 0) {
            // Nothing below target any more: end the top-up and re-run the settle check.
            m_topUpTicks = 0;
            m_retryTicks = 7;
            m_state = State.WaitingForDesignation;
        } else if (consumed.IsNotPositive) {
            Tile2i origin = m_designation.Value.OriginTileCoord;
            m_dumpingWarning = LandfillStrings.DumpingPaused.Format(origin.X.ToString(), origin.Y.ToString(), m_lastDumpHeights?.ToString() ?? "").Value;
            Log.Warning(
                $"LandfillShip SHIP #{m_ship.Id.Value}: zero-progress dumping batch at zone {origin}; " +
                $"{m_lastDumpHeights}; skipping to the next route zone");
            m_state = State.WaitingForDesignation;
            selectNextDesignation();
        } else {
            m_dumpingWarning = null;
            if (m_topUpTicks > 0) {
                m_topUpTicks -= DumpIntervalTicks;
            } else if (!isCurrentDesignationUsable()) {
                // Terrain can settle after the initial dump. Hold the zone and
                // restore the required base or five target vertices before advancing.
                m_retryTicks = 7;
                m_state = State.WaitingForDesignation;
            }
        }
        updateDumpVisual();
    }

    private void updateDumpVisual() {
        m_visualMaterial = null;
        for (int i = 0; i < m_ship.NonEmptyModules.Count; i++) {
            CargoShipModule module = m_ship.NonEmptyModules[i];
            if (module.StoredProduct.ValueOrNull != m_mixedMaterial) {
                continue;
            }
            IMixedProductBuffer buffer = getMixedBuffer(module);
            if (buffer == null) {
                continue;
            }
            var members = new Lyst<ProductQuantity>();
            buffer.GetMixedBreakdown(members);
            for (int j = 0; j < members.Count; j++) {
                LooseProductProto looseProduct = members[j].Product as LooseProductProto;
                if (looseProduct != null && looseProduct.TerrainMaterial.HasValue) {
                    m_visualMaterial = looseProduct.TerrainMaterial.Value;
                    return;
                }
            }
        }
    }

    /// <summary>
    /// Removes real members from mixed cargo buffers, dumps each member as its own
    /// terrain material, and returns anything that did not fit in the designation.
    /// </summary>
    private Quantity dumpMixedBatch() {
        Quantity remainingBatch = DumpBatchQuantity.Quantity();
        Quantity totalConsumed = Quantity.Zero;
        int totalTilesAffected = 0;
        Tile2i lastCoord = default;
        HeightTilesF lastBefore = default;
        HeightTilesF lastAfter = default;
        HeightTilesF lastTarget = default;
        string lastFailureReason = null;

        for (int i = 0; i < m_ship.NonEmptyModules.Count && remainingBatch.IsPositive; i++) {
            CargoShipModule module = m_ship.NonEmptyModules[i];
            if (module.StoredProduct.ValueOrNull != m_mixedMaterial) {
                continue;
            }
            IMixedProductBuffer buffer = getMixedBuffer(module);
            if (buffer == null) {
                continue;
            }

            var members = new Lyst<ProductQuantity>();
            buffer.GetMixedBreakdown(members);
            for (int j = 0; j < members.Count && remainingBatch.IsPositive; j++) {
                ProductQuantity member = members[j];
                LooseProductProto looseProduct = member.Product as LooseProductProto;
                if (looseProduct == null
                    || looseProduct.TerrainMaterial.IsNone
                    || member.Quantity.IsNotPositive) {
                    continue;
                }

                Quantity requested = member.Quantity.Min(remainingBatch);
                Quantity removed = buffer.RemoveAsMuchAs(member.Product, requested);
                if (removed.IsNotPositive) {
                    continue;
                }

                Quantity notDumped = removed;
                OceanDumpingUtility.TryDumpBatch(
                    m_terrainManager,
                    m_designation.Value,
                    looseProduct.TerrainMaterial.Value,
                    ref notDumped,
                    remainingBatch,
                    out Tile2i coord,
                    out HeightTilesF before,
                    out HeightTilesF after,
                    out HeightTilesF target,
                    out Quantity consumed,
                    out int tilesAffected,
                    out string failureReason);

                if (notDumped.IsPositive) {
                    Quantity refused = buffer.StoreAsMuchAs(member.Product, notDumped);
                    if (refused.IsPositive) {
                        Log.Error(
                            $"LandfillShip SHIP #{m_ship.Id.Value}: failed to restore {refused} of {member.Product.Id}");
                    }
                }
                if (consumed.IsNotPositive) {
                    lastFailureReason = failureReason;
                    continue;
                }

                remainingBatch -= consumed;
                totalConsumed += consumed;
                totalTilesAffected += tilesAffected;
                lastCoord = coord;
                lastBefore = before;
                lastAfter = after;
                lastTarget = target;
            }
        }

        m_dumpSequence++;
        m_lastDumpConsumed = totalConsumed.Value;
        m_lastDumpTilesAffected = totalTilesAffected;
        m_lastDumpCoord = lastCoord;
        m_lastDumpHeights = totalConsumed.IsPositive
            ? $"{lastBefore} -> {lastAfter}; target {lastTarget}"
            : $"zero progress: {lastFailureReason ?? "no removable dumpable cargo"}";
        if (totalConsumed.IsPositive) {
            Log.Info(
                $"LandfillShip SHIP DUMP #{m_ship.Id.Value}: tiles={totalTilesAffected}, lastTile={lastCoord}, " +
                $"lastHeight={lastBefore}->{lastAfter}, target={lastTarget}, consumed={totalConsumed}, " +
                $"remaining={getMixedMaterialQuantity()}");
        }
        return totalConsumed;
    }

    // ---- Hold cargo composition for rendering (published from the sim thread) ----
    internal sealed class CargoComposition {
        public readonly ProductProto PileProduct;
        public readonly System.Collections.Generic.KeyValuePair<ProductSlimId, Quantity>[] Members;
        public readonly int Count;
        public readonly int Version;
        public CargoComposition(ProductProto pileProduct,
            System.Collections.Generic.KeyValuePair<ProductSlimId, Quantity>[] members, int count, int version) {
            PileProduct = pileProduct; Members = members; Count = count; Version = version;
        }
    }

    private const int CargoCompositionRefreshTicks = 20;
    private volatile CargoComposition m_cargoComposition;
    private int m_cargoCompositionTicks;
    private int m_cargoCompositionVersion;
    private Lyst<ProductQuantity> m_compositionScratch; // lazy: providers can be created without field initializers on load

    /// <summary>Latest aggregated mixed-cargo breakdown (immutable snapshot, safe to read while rendering).</summary>
    internal CargoComposition VisualCargoComposition => m_cargoComposition;

    private void updateCargoComposition() {
        if (m_cargoCompositionTicks-- > 0) {
            return;
        }
        m_cargoCompositionTicks = CargoCompositionRefreshTicks - 1;
        var totals = new System.Collections.Generic.Dictionary<ProductProto, int>();
        for (int i = 0; i < m_ship.NonEmptyModules.Count; i++) {
            CargoShipModule module = m_ship.NonEmptyModules[i];
            if (module.StoredProduct.ValueOrNull != m_mixedMaterial) {
                continue;
            }
            IMixedProductBuffer buffer = getMixedBuffer(module);
            if (buffer == null) {
                continue;
            }
            if (m_compositionScratch == null) m_compositionScratch = new Lyst<ProductQuantity>();
            m_compositionScratch.Clear();
            buffer.GetMixedBreakdown(m_compositionScratch);
            for (int j = 0; j < m_compositionScratch.Count; j++) {
                ProductQuantity member = m_compositionScratch[j];
                if (member.Quantity.IsNotPositive) {
                    continue;
                }
                totals.TryGetValue(member.Product, out int sum);
                totals[member.Product] = sum + member.Quantity.Value;
            }
        }
        CargoComposition previous = m_cargoComposition;
        if (previous != null && previous.Count == totals.Count) {
            bool same = true;
            for (int i = 0; i < previous.Count && same; i++) {
                var kv = previous.Members[i];
                same = false;
                foreach (var t in totals) {
                    if (t.Key.SlimId.Equals(kv.Key)) {
                        same = t.Value == kv.Value.Value;
                        break;
                    }
                }
            }
            if (same) {
                return;
            }
        }
        var members = new System.Collections.Generic.KeyValuePair<ProductSlimId, Quantity>[Math.Max(totals.Count, 1)];
        int count = 0;
        foreach (var t in totals) {
            members[count++] = new System.Collections.Generic.KeyValuePair<ProductSlimId, Quantity>(t.Key.SlimId, t.Value.Quantity());
        }
        m_cargoComposition = new CargoComposition(m_mixedMaterial, members, count, ++m_cargoCompositionVersion);
    }

    private IMixedProductBuffer getMixedBuffer(CargoShipModule module) {
        var buffer = (Option<ProductBuffer>)s_bufferField.GetValue(module);
        return buffer.ValueOrNull;
    }

    private Quantity getMixedMaterialQuantity() {
        Quantity result = Quantity.Zero;
        for (int i = 0; i < m_ship.NonEmptyModules.Count; i++) {
            CargoShipModule module = m_ship.NonEmptyModules[i];
            if (module.StoredProduct.ValueOrNull == m_mixedMaterial) {
                result += module.Quantity;
            }
        }
        return result;
    }

    private Quantity getMixedMaterialCapacity() {
        Quantity result = Quantity.Zero;
        for (int i = 0; i < m_ship.Modules.Count; i++) {
            CargoShipModule module = m_ship.Modules[i].ValueOrNull;
            if (module != null && module.StoredProduct.ValueOrNull == m_mixedMaterial) {
                result += module.Capacity;
            }
        }
        return result;
    }

    // Ship footprint in tiles (118.6 m x 22 m, 1 tile = 2 m) for the "not under the hull" check.
    private const float HullHalfLengthTiles = 29.7f;
    private const float HullClearanceTiles = 9f; // half beam 5.5 + half zone ~2.8 + margin

    /// <summary>
    /// True when the current zone can be worked from where the ship is: within range of the ship
    /// centre or the bow nozzle, and clear of the hull. Avoids needless repositioning between
    /// neighbouring zones.
    /// </summary>
    private bool canDumpFromHere() {
        if (m_designation.IsNone) {
            return false;
        }
        Tile2i zone = OceanDumpingUtility.GetDesignationCenter(m_designation.Value);
        float headingRad = m_ship.Direction.Degrees.ToFloat() * UnityEngine.Mathf.Deg2Rad;
        return canDumpFrom(m_ship.Position2f.X.ToFloat(), m_ship.Position2f.Y.ToFloat(), headingRad,
            zone.X + 0.5f, zone.Y + 0.5f);
    }

    // The stream must not pass over the ship: everything aft of the turret (pump house, hold,
    // superstructure) spans along -29.7..24 tiles, half beam 5.5 tiles (+1 margin).
    private const float StreamBlockAftTiles = -HullHalfLengthTiles;
    private const float StreamBlockFwdTiles = 24f;
    private const float StreamBlockHalfBeamTiles = 6.5f;

    /// <summary>
    /// Whether a zone centred at (cx, cy) can be worked by a ship at (px, py) with the given heading:
    /// within range of the bow nozzle, not under the hull, and the nozzle-to-zone line clear of the deck.
    /// </summary>
    private static bool canDumpFrom(float px, float py, float headingRad, float cx, float cy) {
        float hx = UnityEngine.Mathf.Cos(headingRad), hy = UnityEngine.Mathf.Sin(headingRad);
        float rx = cx - px, ry = cy - py;
        float along = rx * hx + ry * hy;
        float lateral = -rx * hy + ry * hx;
        float clampedAlong = UnityEngine.Mathf.Clamp(along, -HullHalfLengthTiles, HullHalfLengthTiles);
        float dAlong = along - clampedAlong;
        if (dAlong * dAlong + lateral * lateral < HullClearanceTiles * HullClearanceTiles) {
            return false;
        }
        float nAlong = along - NozzleOffsetTiles;
        if (nAlong * nAlong + lateral * lateral > (float)DumpRangeTiles * DumpRangeTiles) {
            return false;
        }
        return !segmentHitsRect(NozzleOffsetTiles, 0f, along, lateral,
            StreamBlockAftTiles, StreamBlockFwdTiles, -StreamBlockHalfBeamTiles, StreamBlockHalfBeamTiles);
    }

    /// <summary>Liang-Barsky: does the segment (x0,y0)-(x1,y1) touch the axis-aligned rectangle?</summary>
    private static bool segmentHitsRect(float x0, float y0, float x1, float y1,
        float minX, float maxX, float minY, float maxY) {
        float t0 = 0f, t1 = 1f;
        float dx = x1 - x0, dy = y1 - y0;
        float[] p = { -dx, dx, -dy, dy };
        float[] q = { x0 - minX, maxX - x0, y0 - minY, maxY - y0 };
        for (int i = 0; i < 4; i++) {
            if (UnityEngine.Mathf.Abs(p[i]) < 1e-6f) {
                if (q[i] < 0f) return false;
                continue;
            }
            float t = q[i] / p[i];
            if (p[i] < 0f) {
                if (t > t1) return false;
                if (t > t0) t0 = t;
            } else {
                if (t < t0) return false;
                if (t < t1) t1 = t;
            }
        }
        return t0 <= t1;
    }


    private Fix64 getDistanceSqrToDesignation() {
        if (m_designation.IsNone) {
            return Fix64.MaxValue;
        }
        Tile2f center = OceanDumpingUtility.GetDesignationCenter(m_designation.Value).CenterTile2f;
        return m_ship.Position2f.DistanceSqrTo(center);
    }

    // A ship only keeps a predictable heading after a straight run of about one hull length; shorter hops
    // must already work with the heading it has now.
    private const float MinStraightRunTiles = 30f;
    // Bow-on stop: zone straight ahead, nozzle ~14 tiles short of it, hull well clear.
    private const float LineUpDistanceTiles = 40f;
    // The current navigation target is a staging point, not a dumping stop (not a failure on arrival).
    private bool m_staging;

    private bool tryFindDumpingPosition(out Tile2i result) {
        Tile2i center = OceanDumpingUtility.GetDesignationCenter(m_designation.Value);
        UInt128 mask = m_ship.Prototype.PathFindingParams.PathabilityQueryMask;
        float zx = center.X + 0.5f, zy = center.Y + 0.5f;
        float sx = m_ship.Position2f.X.ToFloat(), sy = m_ship.Position2f.Y.ToFloat();
        float shipHeading = m_ship.Direction.Degrees.ToFloat() * UnityEngine.Mathf.Deg2Rad;
        int[] radii = { 24, 32, 40, 48, 56, 64, 72, 80 };
        bool found = false;
        Fix64 bestDistance = Fix64.Zero;
        m_staging = false;
        bool anyPathable = false;
        Tile2i nearestPathable = default;
        Fix64 nearestDistance = Fix64.Zero;
        result = default;

        foreach (int radius in radii) {
            for (int step = 0; step < 32; step++) {
                double angle = step * (2.0 * Math.PI / 32.0);
                var offset = new RelTile2i(
                    (int)Math.Round(Math.Cos(angle) * radius),
                    (int)Math.Round(Math.Sin(angle) * radius));
                Tile2i candidate = ShipsClearancePathabilityProvider.GetFineChunkCornerTile(center + offset);
                if (!m_pathabilityProvider.IsTileInBoundsAndFullyPathable(candidate, mask)) {
                    continue;
                }
                Fix64 distance = candidate.CenterTile2f.DistanceSqrTo(m_ship.Position2f);
                if (!anyPathable || distance < nearestDistance) {
                    anyPathable = true;
                    nearestDistance = distance;
                    nearestPathable = candidate;
                }
                if (!isGoodStop(candidate.X + 0.5f, candidate.Y + 0.5f, sx, sy, shipHeading, zx, zy)) {
                    continue;
                }
                if (!found || distance < bestDistance) {
                    found = true;
                    bestDistance = distance;
                    result = candidate;
                }
            }
            if (found) {
                return true;
            }
        }
        if (!anyPathable) {
            return false;
        }
        // No stop works with the heading the ship would arrive with (it is too close, or beside the zone):
        // back off to a staging point on the line through the zone, so the next leg runs straight at it
        // and ends bow-on at the line-up distance.
        if (tryFindStagingPoint(center, sx, sy, shipHeading, mask, out result)) {
            m_lastRouteDecision = $"staging: backing off to {result} to approach zone {center} bow-on";
            m_staging = true;
            return true;
        }
        result = nearestPathable;
        return true;
    }

    /// <summary>Would the ship, sailing from (sx, sy) to (px, py), be able to work the zone on arrival?</summary>
    private static bool isGoodStop(float px, float py, float sx, float sy, float shipHeading, float zx, float zy) {
        float ax = px - sx, ay = py - sy;
        float run = UnityEngine.Mathf.Sqrt(ax * ax + ay * ay);
        if (run < 2f) {
            return canDumpFrom(px, py, shipHeading, zx, zy);
        }
        float approach = UnityEngine.Mathf.Atan2(ay, ax);
        if (!canDumpFrom(px, py, approach, zx, zy)) {
            return false;
        }
        // Short hop: the ship may end up keeping (or swinging back to) its current heading.
        return run >= MinStraightRunTiles || canDumpFrom(px, py, shipHeading, zx, zy);
    }

    private bool tryFindStagingPoint(Tile2i center, float sx, float sy, float shipHeading, UInt128 mask, out Tile2i result) {
        float zx = center.X + 0.5f, zy = center.Y + 0.5f;
        float dx = sx - zx, dy = sy - zy;
        float baseAngle = dx * dx + dy * dy > 1f
            ? UnityEngine.Mathf.Atan2(dy, dx)
            : shipHeading + UnityEngine.Mathf.PI;
        float[] turns = { 0f, 0.4f, -0.4f, 0.8f, -0.8f, 1.2f, -1.2f, 1.6f, -1.6f, 2.0f, -2.0f, 2.6f, -2.6f, UnityEngine.Mathf.PI };
        float stagingRadius = LineUpDistanceTiles + MinStraightRunTiles + 8f;
        foreach (float turn in turns) {
            float angle = baseAngle + turn;
            float cx = UnityEngine.Mathf.Cos(angle), cy = UnityEngine.Mathf.Sin(angle);
            var staging = ShipsClearancePathabilityProvider.GetFineChunkCornerTile(new Tile2i(
                (int)Math.Round(zx + cx * stagingRadius), (int)Math.Round(zy + cy * stagingRadius)));
            var lineUp = ShipsClearancePathabilityProvider.GetFineChunkCornerTile(new Tile2i(
                (int)Math.Round(zx + cx * LineUpDistanceTiles), (int)Math.Round(zy + cy * LineUpDistanceTiles)));
            if (!m_pathabilityProvider.IsTileInBoundsAndFullyPathable(staging, mask)
                || !m_pathabilityProvider.IsTileInBoundsAndFullyPathable(lineUp, mask)) {
                continue;
            }
            float rx = staging.X + 0.5f - sx, ry = staging.Y + 0.5f - sy;
            if (rx * rx + ry * ry < 16f) {
                continue;   // already there: the line-up stop itself must have failed, try another side
            }
            result = staging;
            return true;
        }
        result = default;
        return false;
    }

    public static void Serialize(LandfillShipJobProvider value, BlobWriter writer) {
        if (writer.TryStartClassSerialization(value)) {
            writer.EnqueueDataSerialization(value, s_serializeDataDelayedAction);
        }
    }

    private void SerializeData(BlobWriter writer) {
        CargoShipV2.Serialize(m_ship, writer);
        writer.WriteGeneric(m_mixedMaterial);
        Option<TerrainDesignation>.Serialize(m_designation, writer);
        PartialQuantity.Serialize(m_remainingDirt, writer);
        writer.WriteInt((int)m_state);
        writer.WriteInt(m_ticks);
        writer.WriteInt(m_retryTicks);
        writer.WriteInt(m_navigationFailures | ExtendedStateMask);
        writer.WriteInt(m_fuelConsumptionAccumulator);
        writer.WriteGeneric(m_maintenanceAdapter);
    }

    public static LandfillShipJobProvider Deserialize(BlobReader reader) {
        if (reader.TryStartClassDeserialization(out LandfillShipJobProvider obj)) {
            reader.EnqueueDataDeserialization(obj, s_deserializeDataDelayedAction);
        }
        return obj;
    }

    private void DeserializeData(BlobReader reader) {
        reader.SetField(this, "m_ship", CargoShipV2.Deserialize(reader));
        reader.SetField(this, "m_mixedMaterial", reader.ReadGenericAs<LooseProductProto>());
        m_designation = Option<TerrainDesignation>.Deserialize(reader);
        m_remainingDirt = PartialQuantity.Deserialize(reader);
        m_state = (State)reader.ReadInt();
        m_ticks = reader.ReadInt();
        m_retryTicks = reader.ReadInt();
        // Route flags occupy the high bits. The extension marker is optional so
        // 0.14.0 and older saves still end after the original navigation integer.
        int serializedNavigation = reader.ReadInt();
        bool hasExtendedState = (serializedNavigation & ExtendedStateMask) != 0;
        m_navigationFailures = serializedNavigation & ~ExtendedStateMask;
        if (hasExtendedState) {
            m_fuelConsumptionAccumulator = reader.ReadInt();
            m_maintenanceAdapter = reader.ReadGenericAs<LandfillShipMaintenanceAdapter>();
        }
        reader.RegisterResolvedMember(this, "m_terrainManager", typeof(TerrainManager), isField: true);
        reader.RegisterResolvedMember(this, "m_dumpingManager", typeof(ITerrainDumpingManager), isField: true);
        reader.RegisterResolvedMember(this, "m_pathabilityProvider", typeof(ShipsClearancePathabilityProvider), isField: true);
        reader.RegisterResolvedMember(this, "m_towersManager", typeof(MineTowersManager), isField: true);
        reader.RegisterInitAfterLoad(this, "initAfterLoad", InitPriority.High);
    }

    private void initAfterLoad(int saveVersion) {
        // Saves made by 0.4.0 serialized Dirt here; always switch the provider to the new resource.
        m_mixedMaterial = m_ship.Context.ProtosDb.GetOrThrow<LooseProductProto>(Ids.Products.MixedMinedMaterial);
        LandfillShipFuelPatches.NormalizeFuel(m_ship);
        if (m_maintenanceAdapter == null) {
            m_maintenanceAdapter = new LandfillShipMaintenanceAdapter(m_ship);
        } else {
            m_maintenanceAdapter.UpdateMaintenanceMode(force: true);
        }
        if (m_state == State.Done || (m_state == State.Navigating && !m_ship.HasJobs)) {
            if (m_state == State.Done) {
                navigationFailureCount = 0;
            }
            m_state = State.WaitingForDesignation;
        }
    }

    static LandfillShipJobProvider() {
        s_serializeDataDelayedAction = (obj, writer) => ((LandfillShipJobProvider)obj).SerializeData(writer);
        s_deserializeDataDelayedAction = (obj, reader) => ((LandfillShipJobProvider)obj).DeserializeData(reader);
    }
}

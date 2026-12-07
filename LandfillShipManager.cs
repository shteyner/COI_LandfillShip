using System;
using Mafi;
using Mafi.Collections;
using Mafi.Core.Buildings.Cargo;
using Mafi.Core.Buildings.Cargo.Ships;
using Mafi.Core.Buildings.Mine;
using Mafi.Core.Buildings.Cargo.Modules;
using Mafi.Core.Entities;
using Mafi.Core.Entities.Static.Commands;
using Mafi.Core.Input;
using Mafi.Core.PathFinding;
using Mafi.Core.Products;
using Mafi.Core.Simulation;
using Mafi.Core.Terrain;
using Mafi.Core.Terrain.Designation;
using Mafi.Core.World.Contracts;

namespace LandfillShip;

/// <summary>Configures only the dedicated landfill depot and its custom T4 ship.</summary>
public sealed class LandfillShipManager : IDisposable {
    private static readonly System.Reflection.FieldInfo s_jobProviderField =
        typeof(CargoShipV2).GetField("m_jobProvider", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(CargoShipV2).FullName, "m_jobProvider");

    private readonly EntitiesManager m_entitiesManager;
    private readonly ITerrainDumpingManager m_dumpingManager;
    private readonly ShipsClearancePathabilityProvider m_pathabilityProvider;
    private readonly ISimLoopEvents m_simLoopEvents;
    private readonly TerrainManager m_terrainManager;
    private readonly MineTowersManager m_towersManager;
    private readonly LooseProductProto m_mixedMaterial;
    private readonly ContractProto m_mixedMaterialContract;
    private readonly IInputScheduler m_inputScheduler;
    private readonly CargoDepotModuleProto m_yardProto;
    /// <summary>Depots whose yard was requested, with the scan count left before asking again.</summary>
    private readonly Dict<int, int> m_yardRequests = new Dict<int, int>();
    private int m_ticks;

    public LandfillShipManager(
        EntitiesManager entitiesManager,
        ITerrainDumpingManager dumpingManager,
        ShipsClearancePathabilityProvider pathabilityProvider,
        ISimLoopEvents simLoopEvents,
        TerrainManager terrainManager,
        MineTowersManager towersManager,
        LooseProductProto mixedMaterial,
        ContractProto mixedMaterialContract,
        IInputScheduler inputScheduler,
        CargoDepotModuleProto yardProto) {
        m_inputScheduler = inputScheduler;
        m_yardProto = yardProto;
        m_entitiesManager = entitiesManager;
        m_dumpingManager = dumpingManager;
        m_pathabilityProvider = pathabilityProvider;
        m_simLoopEvents = simLoopEvents;
        m_terrainManager = terrainManager;
        m_towersManager = towersManager;
        m_mixedMaterial = mixedMaterial;
        m_mixedMaterialContract = mixedMaterialContract;
        LandfillShipZoneReservations.Clear();
        ((IEventNonSaveable)m_simLoopEvents.Update).AddNonSaveable<LandfillShipManager>(this, OnSimUpdate);
    }

    public void Dispose() {
        ((IEventNonSaveable)m_simLoopEvents.Update).RemoveNonSaveable<LandfillShipManager>(this, OnSimUpdate);
        LandfillShipZoneReservations.Clear();
    }

    /// <summary>
    /// The yard is part of the landfill depot: when its only slot is empty, place the yard there (it is then
    /// built like any module). Asked again after 10 scans if the slot stays empty.
    /// </summary>
    private void ensureYard(CargoDepot depot) {
        if (depot.SlotCount == 0 || depot.GetModule(0).HasValue) {
            m_yardRequests.Remove(depot.Id.Value);
            return;
        }
        if (m_yardRequests.TryGetValue(depot.Id.Value, out int wait) && wait > 0) {
            m_yardRequests[depot.Id.Value] = wait - 1;
            return;
        }
        m_yardRequests[depot.Id.Value] = 10;
        m_inputScheduler.ScheduleInputCmd(new CreateStaticEntityCmd(m_yardProto.Id, depot.GetModuleTransform(0, m_yardProto)));
        Log.Info($"LandfillShip: placing the yard into dedicated depot #{depot.Id.Value}");
    }

    private void OnSimUpdate() {
        m_ticks++;
        if (m_ticks < 60) {
            return;
        }
        m_ticks = 0;

        foreach (CargoDepot depot in m_entitiesManager.GetAllEntitiesOfType<CargoDepot>()) {
            if (depot.Prototype.Id != LandfillShipIds.Depot) {
                continue;
            }
            ensureYard(depot);
            if (depot.ContractAssigned.ValueOrNull != m_mixedMaterialContract) {
                if (depot.ContractAssigned.HasValue) {
                    depot.ClearContract();
                }
                depot.AssignContract(m_mixedMaterialContract);
                Log.Info($"LandfillShip: assigned internal mixed-material contract to dedicated depot #{depot.Id.Value}");
            }
            // The yard holds only mixed mined material.
            CargoDepotModule yard = depot.Modules.Length > 0 ? depot.Modules[0].ValueOrNull : null;
            if (LandfillYardProductPatches.IsYard(yard) && yard.StoredProduct.ValueOrNull != m_mixedMaterial && yard.AssignProduct(m_mixedMaterial)) {
                Log.Info($"LandfillShip: assigned mixed mined material to the yard of depot #{depot.Id.Value}");
            }
        }

        foreach (CargoShipV2 ship in m_entitiesManager.GetAllEntitiesOfType<CargoShipV2>()) {
            if (ship.Prototype.Id != LandfillShipIds.Ship || ship.AssignedDepot.IsNone) {
                continue;
            }
            CargoDepot depot = ship.AssignedDepot.Value;
            if (depot.Prototype.Id != LandfillShipIds.Depot || ship.JobProvider is LandfillShipJobProvider) {
                continue;
            }

            var provider = new LandfillShipJobProvider(
                ship,
                m_terrainManager,
                m_dumpingManager,
                m_pathabilityProvider,
                m_towersManager,
                m_mixedMaterial);
            s_jobProviderField.SetValue(ship, provider);
            Log.Info($"LandfillShip: attached real-cargo landfill logic to dedicated T4 ship #{ship.Id.Value}");
        }
    }
}

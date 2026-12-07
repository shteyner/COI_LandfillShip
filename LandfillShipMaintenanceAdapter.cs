using System;
using Mafi;
using Mafi.Base;
using Mafi.Core;
using Mafi.Core.Buildings.Cargo.Ships;
using Mafi.Core.Entities;
using Mafi.Core.Entities.Priorities;
using Mafi.Core.Maintenance;
using Mafi.Core.Products;
using Mafi.Localization;
using Mafi.Serialization;

namespace LandfillShip;

/// <summary>
/// Gives the custom ship a real MaintenanceManager consumer without replacing
/// CargoShipV2. Entity callbacks and observers are forwarded to the actual ship.
/// </summary>
public sealed class LandfillShipMaintenanceAdapter : IMaintainedEntity {
    private static readonly Action<object, BlobWriter> s_serializeDataDelayedAction;
    private static readonly Action<object, BlobReader> s_deserializeDataDelayedAction;

    private CargoShipV2 m_ship;
    private bool m_modeInitialized;
    private bool m_wasDocked;

    public IEntityMaintenanceProvider Maintenance { get; private set; }
    internal CargoShipV2 Ship => m_ship;

    public MaintenanceCosts MaintenanceCosts => new(
        m_ship.Context.ProtosDb.GetOrThrow<VirtualProductProto>(Ids.Products.MaintenanceT1),
        4.Quantity(),
        Duration.Zero,
        Percent.Zero);

    public bool IsIdleForMaintenance => false;
    public EntityId Id => m_ship.Id;
    public EntityProto Prototype => m_ship.Prototype;
    public EntityContext Context => m_ship.Context;
    public bool IsEnabled => m_ship.IsEnabled;
    public bool IsPaused => m_ship.IsPaused;
    public bool CanBePaused => m_ship.CanBePaused;
    public bool IsDestroyed => m_ship.IsDestroyed;
    public LocStrFormatted DefaultTitle => m_ship.DefaultTitle;
    public int GeneralPriority => m_ship.GeneralPriority;
    public bool IsGeneralPriorityVisible => m_ship.IsGeneralPriorityVisible;
    public bool IsCargoAffectedByGeneralPriority => m_ship.IsCargoAffectedByGeneralPriority;

    public LandfillShipMaintenanceAdapter(CargoShipV2 ship) {
        m_ship = ship;
        Maintenance = ship.Context.EntityMaintenanceProvidersFactory.CreateFor(this);
        UpdateMaintenanceMode(force: true);
    }

    public void UpdateIsEnabled() => m_ship.UpdateIsEnabled();
    public void UpdateIsBroken() => m_ship.UpdateIsBroken();
    public void UpdateProperties() => m_ship.UpdateProperties();
    public void SetPaused(bool isPaused) => m_ship.SetPaused(isPaused);
    public void AddObserver(IEntityObserver observer) => m_ship.AddObserver(observer);
    public void RemoveObserver(IEntityObserver observer) => m_ship.RemoveObserver(observer);

    internal void UpdateMaintenanceMode(bool force = false) {
        bool isDocked = m_ship.IsDocked;
        if (!force && m_modeInitialized && m_wasDocked == isDocked) {
            return;
        }
        m_modeInitialized = true;
        m_wasDocked = isDocked;
        Maintenance.SetDynamicExtraMultiplier(isDocked ? Percent.Hundred : 750.Percent());
        Maintenance.RefreshMaintenanceCost();
    }

    public static void Serialize(LandfillShipMaintenanceAdapter value, BlobWriter writer) {
        if (writer.TryStartClassSerialization(value)) {
            writer.EnqueueDataSerialization(value, s_serializeDataDelayedAction);
        }
    }

    private void SerializeData(BlobWriter writer) {
        CargoShipV2.Serialize(m_ship, writer);
        EntityMaintenanceProvider.Serialize((EntityMaintenanceProvider)Maintenance, writer);
    }

    public static LandfillShipMaintenanceAdapter Deserialize(BlobReader reader) {
        if (reader.TryStartClassDeserialization(out LandfillShipMaintenanceAdapter obj)) {
            reader.EnqueueDataDeserialization(obj, s_deserializeDataDelayedAction);
        }
        return obj;
    }

    private void DeserializeData(BlobReader reader) {
        reader.SetField(this, "m_ship", CargoShipV2.Deserialize(reader));
        Maintenance = EntityMaintenanceProvider.Deserialize(reader);
    }

    static LandfillShipMaintenanceAdapter() {
        s_serializeDataDelayedAction = (obj, writer) => ((LandfillShipMaintenanceAdapter)obj).SerializeData(writer);
        s_deserializeDataDelayedAction = (obj, reader) => ((LandfillShipMaintenanceAdapter)obj).DeserializeData(reader);
    }
}

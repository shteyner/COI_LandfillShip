using System;
using Mafi;
using Mafi.Core;
using Mafi.Core.Buildings.Cargo.Ships;
using Mafi.Core.Buildings.Mine;
using Mafi.Core.Entities;
using Mafi.Core.Input;
using Mafi.Serialization;

namespace LandfillShip;

/// <summary>Sets the optional mine tower whose dumping zones have route priority.</summary>
public sealed class LandfillShipSetPriorityTowerCmd : InputCommand {
    public readonly EntityId ShipId;
    public readonly int TowerId;

    private static readonly Action<object, BlobWriter> s_serializeDataDelayedAction;
    private static readonly Action<object, BlobReader> s_deserializeDataDelayedAction;

    public LandfillShipSetPriorityTowerCmd(CargoShipV2 ship, MineTower tower)
        : this(ship.Id, tower?.Id.Value ?? 0) {
    }

    public LandfillShipSetPriorityTowerCmd(EntityId shipId, int towerId) {
        ShipId = shipId;
        TowerId = towerId;
    }

    public static void Serialize(LandfillShipSetPriorityTowerCmd value, BlobWriter writer) {
        if (writer.TryStartClassSerialization(value)) {
            writer.EnqueueDataSerialization(value, s_serializeDataDelayedAction);
        }
    }

    protected override void SerializeData(BlobWriter writer) {
        base.SerializeData(writer);
        EntityId.Serialize(ShipId, writer);
        writer.WriteInt(TowerId);
    }

    public new static LandfillShipSetPriorityTowerCmd Deserialize(BlobReader reader) {
        if (reader.TryStartClassDeserialization(out LandfillShipSetPriorityTowerCmd obj)) {
            reader.EnqueueDataDeserialization(obj, s_deserializeDataDelayedAction);
        }
        return obj;
    }

    protected override void DeserializeData(BlobReader reader) {
        base.DeserializeData(reader);
        reader.SetField(this, "ShipId", EntityId.Deserialize(reader));
        reader.SetField(this, "TowerId", reader.ReadInt());
    }

    static LandfillShipSetPriorityTowerCmd() {
        s_serializeDataDelayedAction = (obj, writer) => ((LandfillShipSetPriorityTowerCmd)obj).SerializeData(writer);
        s_deserializeDataDelayedAction = (obj, reader) => ((LandfillShipSetPriorityTowerCmd)obj).DeserializeData(reader);
    }
}

[GlobalDependency(RegistrationMode.AsAllInterfaces, false, false)]
internal sealed class LandfillShipSetPriorityTowerCmdProcessor :
    ICommandProcessor<LandfillShipSetPriorityTowerCmd>,
    IAction<LandfillShipSetPriorityTowerCmd> {

    private readonly IEntitiesManager m_entitiesManager;
    private readonly MineTowersManager m_towersManager;

    public LandfillShipSetPriorityTowerCmdProcessor(
        IEntitiesManager entitiesManager,
        MineTowersManager towersManager) {
        m_entitiesManager = entitiesManager;
        m_towersManager = towersManager;
    }

    public void Invoke(LandfillShipSetPriorityTowerCmd cmd) {
        if (!m_entitiesManager.TryGetEntity<CargoShipV2>(cmd.ShipId, out CargoShipV2 ship)
            || ship.Prototype.Id != LandfillShipIds.Ship
            || !(ship.JobProvider is LandfillShipJobProvider provider)) {
            cmd.SetResultError("The landfill ship is no longer available.");
            return;
        }

        MineTower tower = null;
        if (cmd.TowerId != 0) {
            for (int i = 0; i < m_towersManager.Towers.Count; i++) {
                MineTower candidate = m_towersManager.Towers[i];
                if (candidate.Id.Value == cmd.TowerId && !candidate.IsDestroyed) {
                    tower = candidate;
                    break;
                }
            }
            if (tower == null) {
                cmd.SetResultError("The selected dispatch tower is no longer available.");
                return;
            }
        }

        provider.SetPriorityTower(tower);
        cmd.SetResultSuccess();
    }
}

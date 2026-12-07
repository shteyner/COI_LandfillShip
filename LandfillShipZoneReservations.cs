using System.Collections.Generic;
using Mafi;
using Mafi.Core.Terrain;
using Mafi.Core.Terrain.Designation;

namespace LandfillShip;

/// <summary>
/// Runtime-only ownership of dumping zones. Reservations are rebuilt from each
/// ship's saved current designation when a game starts simulating.
/// </summary>
internal static class LandfillShipZoneReservations {
    private static readonly Dictionary<Tile2i, int> s_ownersByOrigin = new();
    private static readonly Dictionary<int, Tile2i> s_originsByShip = new();

    internal static int Count => s_ownersByOrigin.Count;

    internal static void Clear() {
        s_ownersByOrigin.Clear();
        s_originsByShip.Clear();
    }

    internal static bool IsAvailable(TerrainDesignation designation, int shipId) {
        if (!OceanDumpingUtility.IsEligible(designation)) {
            return false;
        }
        return !s_ownersByOrigin.TryGetValue(designation.OriginTileCoord, out int owner)
            || owner == shipId;
    }

    internal static bool IsReservedBy(TerrainDesignation designation, int shipId) {
        return OceanDumpingUtility.IsEligible(designation)
            && s_ownersByOrigin.TryGetValue(designation.OriginTileCoord, out int owner)
            && owner == shipId;
    }

    internal static bool TryReserve(TerrainDesignation designation, int shipId) {
        if (!IsAvailable(designation, shipId)) {
            return false;
        }
        Release(shipId);
        s_ownersByOrigin[designation.OriginTileCoord] = shipId;
        s_originsByShip[shipId] = designation.OriginTileCoord;
        return true;
    }

    internal static void Release(int shipId) {
        if (!s_originsByShip.TryGetValue(shipId, out Tile2i origin)) {
            return;
        }
        s_originsByShip.Remove(shipId);
        if (s_ownersByOrigin.TryGetValue(origin, out int owner) && owner == shipId) {
            s_ownersByOrigin.Remove(origin);
        }
    }

    internal static int GetOwner(TerrainDesignation designation) {
        return designation != null
            && s_ownersByOrigin.TryGetValue(designation.OriginTileCoord, out int owner)
            ? owner
            : 0;
    }
}

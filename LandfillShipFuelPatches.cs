using System;
using System.Reflection;
using HarmonyLib;
using Mafi;
using Mafi.Base;
using Mafi.Core.Buildings.Cargo.Ships;
using Mafi.Core.Economy;
using Mafi.Core.Entities.Static;
using Mafi.Core.Products;

namespace LandfillShip;

/// <summary>
/// Keeps the landfill ship's custom fuel reserve fixed; vanilla ships are untouched. The reserve and the
/// consumption rates are set in diesel units and scaled for hydrogen by the vanilla hydrogen/diesel ratio.
/// </summary>
internal static class LandfillShipFuelPatches {
    /// <summary>Tank size in diesel units.</summary>
    internal const int FuelCapacity = 250;
    /// <summary>Hydrogen units per diesel unit, in percent (TrucksData.HYDROGEN_DIESEL_ENERGY_RATIO, also used for the T4 ship).</summary>
    private const int HydrogenPerDieselPercent = 125;

    private static readonly FieldInfo s_fuelBufferField =
        typeof(CargoShipV2).GetField("m_fuelBuffer", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(CargoShipV2).FullName, "m_fuelBuffer");
    // While the fuel is being switched, m_fuelData already names the new fuel but the buffer still holds the old one.
    private static readonly FieldInfo s_fuelDataField =
        typeof(CargoShipV2).GetField("m_fuelData", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(CargoShipV2).FullName, "m_fuelData");

    private static readonly MethodInfo s_setNewFuelMethod =
        AccessTools.Method(typeof(CargoShipV2), "setNewFuel")
        ?? throw new MissingMethodException(typeof(CargoShipV2).FullName, "setNewFuel");
    private static readonly FieldInfo s_pendingFuelChangeCostField =
        typeof(CargoShipV2).GetField("m_pendingFuelChangeCost", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(CargoShipV2).FullName, "m_pendingFuelChangeCost");

    /// <summary>
    /// Vanilla applies a pending fuel switch only once the ship has sailed off the map, which the landfill ship
    /// never does. The job provider calls this instead while the ship is docked at its depot. The switch cost
    /// was already taken when the switch was ordered, as in vanilla.
    /// </summary>
    internal static void ApplyPendingFuelChange(CargoShipV2 ship) {
        if (ship.PendingFuelToChangeTo.IsNone) {
            return;
        }
        ProductProto fuel = ship.PendingFuelToChangeTo.Value;
        s_setNewFuelMethod.Invoke(ship, new object[] { fuel });
        ship.PendingFuelToChangeTo = Option<ProductProto>.None;
        s_pendingFuelChangeCostField.SetValue(ship, AssetValue.Empty);
    }

    internal static void Apply(Harmony harmony) {
        MethodInfo getReserve = AccessTools.Method(typeof(CargoShipV2), "GetFuelReserveNeeded")
            ?? throw new MissingMethodException(typeof(CargoShipV2).FullName, "GetFuelReserveNeeded");
        harmony.Patch(getReserve, prefix: new HarmonyMethod(
            typeof(LandfillShipFuelPatches), nameof(GetFuelReserveNeededPrefix)));
    }

    private static int PercentFor(ProductProto fuel) =>
        fuel != null && fuel.Id == Ids.Products.Hydrogen ? HydrogenPerDieselPercent : 100;

    /// <summary>A quantity given in diesel units, in units of the ship's current fuel (rounded up).</summary>
    internal static int ScaleForFuel(CargoShipV2 ship, int dieselUnits) =>
        (dieselUnits * PercentFor(ship.FuelProto) + 99) / 100;

    /// <summary>Consumption accumulator per unit of the ship's current fuel (a hydrogen unit lasts shorter).</summary>
    internal static int AccumulatorPerUnit(CargoShipV2 ship, int perDieselUnit) =>
        perDieselUnit * 100 / PercentFor(ship.FuelProto);

    private static Quantity CapacityFor(ProductProto fuel) =>
        ((FuelCapacity * PercentFor(fuel) + 99) / 100).Quantity();

    private static bool GetFuelReserveNeededPrefix(CargoShipV2 __instance, ref Quantity __result) {
        if (__instance.Prototype.Id != LandfillShipIds.Ship) {
            return true;
        }
        ProductProto fuel = (s_fuelDataField.GetValue(__instance) as CargoShipProto.FuelData)?.FuelProto
            ?? __instance.FuelProto;
        __result = CapacityFor(fuel);
        return false;
    }

    internal static void NormalizeFuel(CargoShipV2 ship) {
        bool available = false;
        foreach (CargoShipProto.FuelData fuel in ship.Prototype.AvailableFuels) {
            if (fuel.FuelProto == ship.FuelProto) { available = true; break; }
        }
        if (!available) {
            ship.SetFuelType(ship.Context.ProtosDb.GetOrThrow<ProductProto>(Ids.Products.Diesel));
        }

        var buffer = (ProductBuffer)s_fuelBufferField.GetValue(ship);
        Quantity capacity = CapacityFor(buffer.Product);
        Quantity excess = buffer.Quantity - capacity;
        if (excess.IsPositive) {
            // During initAfterLoad the air-pollution manager is not ready yet, so
            // ConsumeFuel is unsafe here. Clear only the migrated surplus instead.
            Quantity removed = buffer.RemoveAsMuchAs(excess);
            ship.Context.ProductsManager.ProductClearedNoChecks(buffer.Product, removed);
        }
        buffer.ForceNewCapacityTo(capacity);
    }
}

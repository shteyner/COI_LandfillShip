using System;
using System.Reflection;
using HarmonyLib;
using Mafi;
using Mafi.Base;
using Mafi.Core.Buildings.Cargo.Ships;
using Mafi.Core.Entities.Static;
using Mafi.Core.Products;

namespace LandfillShip;

/// <summary>Keeps the landfill ship's custom fuel reserve fixed; vanilla ships are untouched.</summary>
internal static class LandfillShipFuelPatches {
    internal const int FuelCapacity = 250;

    private static readonly FieldInfo s_fuelBufferField =
        typeof(CargoShipV2).GetField("m_fuelBuffer", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(CargoShipV2).FullName, "m_fuelBuffer");

    internal static void Apply(Harmony harmony) {
        MethodInfo getReserve = AccessTools.Method(typeof(CargoShipV2), "GetFuelReserveNeeded")
            ?? throw new MissingMethodException(typeof(CargoShipV2).FullName, "GetFuelReserveNeeded");
        harmony.Patch(getReserve, prefix: new HarmonyMethod(
            typeof(LandfillShipFuelPatches), nameof(GetFuelReserveNeededPrefix)));
    }

    private static bool GetFuelReserveNeededPrefix(CargoShipV2 __instance, ref Quantity __result) {
        if (__instance.Prototype.Id != LandfillShipIds.Ship) {
            return true;
        }
        __result = FuelCapacity.Quantity();
        return false;
    }

    internal static void NormalizeFuel(CargoShipV2 ship) {
        ProductProto diesel = ship.Context.ProtosDb.GetOrThrow<ProductProto>(Ids.Products.Diesel);
        if (ship.FuelProto != diesel) {
            ship.SetFuelType(diesel);
        }

        var buffer = (ProductBuffer)s_fuelBufferField.GetValue(ship);
        Quantity excess = buffer.Quantity - FuelCapacity.Quantity();
        if (excess.IsPositive) {
            // During initAfterLoad the air-pollution manager is not ready yet, so
            // ConsumeFuel is unsafe here. Clear only the migrated surplus instead.
            Quantity removed = buffer.RemoveAsMuchAs(excess);
            ship.Context.ProductsManager.ProductClearedNoChecks(buffer.Product, removed);
        }
        buffer.ForceNewCapacityTo(FuelCapacity.Quantity());
    }
}

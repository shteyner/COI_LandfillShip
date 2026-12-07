using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Mafi;
using Mafi.Base;
using Mafi.Core;
using Mafi.Core.Buildings.Cargo;
using Mafi.Core.Buildings.Cargo.Modules;
using Mafi.Core.Buildings.Cargo.Ships.Modules;
using Mafi.Core.Buildings.Storages;
using Mafi.Core.Entities.Static;
using Mafi.Core.Factory.ElectricPower;
using Mafi.Core.Products;

namespace LandfillShip;

/// <summary>
/// Adds mixed-member handling only to the dedicated landfill depot. Vanilla cargo
/// depots keep their original single-product port and crane exchange behavior.
/// </summary>
internal static class LandfillDepotPatches {
    private static readonly FieldInfo s_shipBufferField =
        typeof(CargoShipModule).GetField("m_buffer", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(CargoShipModule).FullName, "m_buffer");
    private static readonly AccessTools.FieldRef<CargoDepotModule, IElectricityConsumer> s_consumer =
        AccessTools.FieldRefAccess<CargoDepotModule, IElectricityConsumer>("m_electricityConsumer");
    private static readonly AccessTools.FieldRef<CargoDepotModule, bool> s_canWorkOnLowPower =
        AccessTools.FieldRefAccess<CargoDepotModule, bool>("m_canWorkOnLowPower");
    private static readonly AccessTools.FieldRef<CargoDepotModule, bool> s_lacksPower =
        AccessTools.FieldRefAccess<CargoDepotModule, bool>("m_lacksPower");
    private static readonly MethodInfo s_isOperational =
        AccessTools.PropertyGetter(typeof(CargoDepotModule), "IsOperational")
        ?? throw new MissingMethodException(typeof(CargoDepotModule).FullName, "IsOperational");
    /// <summary>Loading credit per yard module (not saved: at most one tick of cargo is lost on load).</summary>
    private static readonly Dictionary<int, float> s_loadCredit = new Dictionary<int, float>();
    /// <summary>Sim step of the last tick each yard moved cargo into the ship.</summary>
    private static readonly Dictionary<int, int> s_lastLoadStep = new Dictionary<int, int>();
    private const int LoadingHoldSteps = 10;

    private static bool IsLoading(CargoDepotModule module) {
        lock (s_lastLoadStep) {
            return s_lastLoadStep.TryGetValue(module.Id.Value, out int step)
                && module.Context.SimLoopEvents.CurrentStep.Value - step <= LoadingHoldSteps;
        }
    }

    private static void IsMovingCargoPostfix(CargoDepotModule __instance, ref bool __result) {
        if (!__result && __instance.Prototype.Id == LandfillShipIds.Yard && IsLoading(__instance)) __result = true;
    }

    private static void IsIdleForMaintenancePostfix(CargoDepotModule __instance, ref bool __result) {
        if (__result && __instance.Prototype.Id == LandfillShipIds.Yard && IsLoading(__instance)) __result = false;
    }

    public static void Apply(Harmony harmony) {
        MethodInfo receive = AccessTools.GetDeclaredMethods(typeof(CargoDepotModule))
            .FirstOrDefault(x => x.Name.EndsWith("ReceiveAsMuchAsFromPort"))
            ?? throw new MissingMethodException(typeof(CargoDepotModule).FullName, "ReceiveAsMuchAsFromPort");
        MethodInfo updateExchange = AccessTools.Method(typeof(CargoDepotModule), "UpdateProductExchange")
            ?? throw new MissingMethodException(typeof(CargoDepotModule).FullName, "UpdateProductExchange");

        harmony.Patch(receive, prefix: new HarmonyMethod(
            typeof(LandfillDepotPatches), nameof(ReceiveAsMuchAsFromPortPrefix)));
        harmony.Patch(updateExchange, prefix: new HarmonyMethod(
            typeof(LandfillDepotPatches), nameof(UpdateProductExchangePrefix)));
        // Working state, maintenance use and the "moving cargo" guards follow the paced loading.
        harmony.Patch(AccessTools.Method(typeof(CargoDepotModule), nameof(CargoDepotModule.IsMovingCargo)),
            postfix: new HarmonyMethod(typeof(LandfillDepotPatches), nameof(IsMovingCargoPostfix)));
        harmony.Patch(AccessTools.PropertyGetter(typeof(CargoDepotModule), nameof(CargoDepotModule.IsIdleForMaintenance)),
            postfix: new HarmonyMethod(typeof(LandfillDepotPatches), nameof(IsIdleForMaintenancePostfix)));
    }

    /// <summary>
    /// Converts no products: ProductBuffer records an incoming dirt/rock/etc. unit
    /// as that same member of the assigned mixed-mined-material category.
    /// </summary>
    private static bool ReceiveAsMuchAsFromPortPrefix(
        CargoDepotModule __instance,
        ProductQuantity pq,
        ref Quantity __result) {
        if (!isDedicatedMixedModule(__instance)) {
            return true;
        }

        LogisticsBuffer buffer = __instance.Buffer.ValueOrNull;
        if (__instance.IsNotEnabled || buffer == null || buffer.CleaningMode) {
            __result = pq.Quantity;
            return false;
        }

        // StoreAsMuchAs accepts category members and returns only the refused part.
        // Foreign products are refused in full by the vanilla buffer implementation.
        __result = buffer.StoreAsMuchAs(pq);
        if (__result < pq.Quantity) LandfillYardGfx.MarkReceived(__instance, pq.Product);
        return false;
    }

    /// <summary>
    /// The vanilla crane exchange names only the mixed placeholder and therefore
    /// cannot move its members. Replace it for this module with a proportional,
    /// component-preserving transfer between the two real buffers.
    /// </summary>
    private static bool UpdateProductExchangePrefix(CargoDepotModule __instance) {
        if (!isDedicatedMixedModule(__instance)) {
            return true;
        }
        s_lacksPower(__instance) = false;
        if (__instance.IsNotEnabled || !(bool)s_isOperational.Invoke(__instance, null)) {
            return false;
        }

        CargoShipModule shipModule = __instance.GetShipModule().ValueOrNull;
        if (shipModule == null
            || !shipModule.CargoShip.IsDocked
            || shipModule.CargoShip.DepartureRequestedByPlayer) {
            return false;
        }

        LogisticsBuffer source = __instance.Buffer.ValueOrNull;
        var target = (Option<ProductBuffer>)s_shipBufferField.GetValue(shipModule);
        if (source == null || target.IsNone || source.Product != target.Value.Product) {
            return false;
        }

        // Paced like the vanilla crane: QuantityPerExchange per DurationPerExchange (the module's shown
        // throughput), drawing power while it works. The stacker on the pier shows the stream.
        Quantity room = target.Value.UsableCapacity.Min(source.Quantity);
        int id = __instance.Id.Value;
        if (room.IsNotPositive) {
            s_loadCredit.Remove(id);
            return false;
        }
        bool lowPower = s_canWorkOnLowPower(__instance);
        if (!s_consumer(__instance).TryConsume(lowPower) && !lowPower) {
            s_lacksPower(__instance) = true;
            return false;
        }
        int ticks = Math.Max(__instance.Prototype.DurationPerExchange.Ticks, 1);
        float rate = __instance.Prototype.QuantityPerExchange.Value / (float)ticks;
        s_loadCredit.TryGetValue(id, out float credit);
        credit = Math.Min(credit + rate, rate * 2f + 1f);
        int whole = (int)credit;
        if (whole <= 0) {
            s_loadCredit[id] = credit;
            return false;
        }
        Quantity before = source.Quantity;
        source.TransferTo(target.Value, room.Min(new Quantity(whole)), doNotReport: false);
        Quantity moved = before - source.Quantity;
        s_loadCredit[id] = credit - moved.Value;
        if (moved.IsPositive) {
            lock (s_lastLoadStep) s_lastLoadStep[id] = __instance.Context.SimLoopEvents.CurrentStep.Value;
            LandfillDepotStacker.MarkLoading(__instance);
        }
        return false;
    }

    private static bool isDedicatedMixedModule(CargoDepotModule module) {
        CargoDepot depot = module.Depot.ValueOrNull;
        return depot != null
            && depot.Prototype.Id == LandfillShipIds.Depot
            && module.StoredProduct.ValueOrNull?.Id == Ids.Products.MixedMinedMaterial;
    }
}

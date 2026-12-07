using System.Linq;
using HarmonyLib;
using Mafi.Collections.ImmutableCollections;
using Mafi.Core.Buildings.Cargo;
using Mafi.Core.Buildings.Cargo.Modules;
using Mafi.Core.Entities.Static.Layout;

namespace LandfillShip;

/// <summary>
/// The yard fits only the landfill depot's single slot, and vanilla modules don't fit it: filters the slots the
/// slot-based placement validator offers (the slots of every depot, whatever the module).
/// </summary>
internal static class LandfillYardSlotPatches {
    public static void Apply(Harmony harmony) {
        harmony.Patch(
            AccessTools.Method("Mafi.Core.Buildings.Cargo.Modules.CargoDepotModulesSlotBasedValidator:GetAvailableSlots", new[] { typeof(CargoDepotModuleProto) }),
            postfix: new HarmonyMethod(typeof(LandfillYardSlotPatches), nameof(GetAvailableSlotsPostfix)));
    }

    private static void GetAvailableSlotsPostfix(object __instance, CargoDepotModuleProto proto,
            ref ImmutableArray<LayoutEntitySlot> __result) {
        var depots = Traverse.Create(__instance).Field("m_depots").GetValue<Mafi.Collections.Lyst<CargoDepot>>();
        if (depots == null) return;
        bool isYard = proto.Id == LandfillShipIds.Yard;
        var keep = new System.Collections.Generic.List<LayoutEntitySlot>();
        int k = 0;
        // GetAvailableSlots lists the slots depot by depot, slot by slot
        foreach (CargoDepot depot in depots) {
            foreach (var _ in depot.Prototype.ModuleSlots) {
                if (k < __result.Length && (depot.Prototype.Id == LandfillShipIds.Depot) == isYard) keep.Add(__result[k]);
                k++;
            }
        }
        if (keep.Count == __result.Length) return;
        __result = keep.ToImmutableArray();
        Traverse.Create(__instance).Field("m_availableSlots").SetValue(__result);
    }
}

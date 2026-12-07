using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Mafi;
using Mafi.Base;
using Mafi.Core;
using Mafi.Core.Buildings.Cargo.Modules;
using Mafi.Core.Entities;
using Mafi.Core.Products;
using Mafi.Core.World.Contracts;
using Mafi.Unity.Ui.Library.Inspectors;
using Mafi.Collections;
using Mafi.Core.Entities.Static;
using Mafi.Unity.Ui.Library;
using Mafi.Unity.UiToolkit;
using Mafi.Unity.UiToolkit.Component;
using Mafi.Unity.UiToolkit.Library;

namespace LandfillShip;

/// <summary>
/// The Landfill yard holds only mixed mined material. In the simulation, any other product assignment and
/// clearing the product are refused (the manager assigns the mixed material). In the vanilla module inspector,
/// shared with every cargo module, the product switch button, the assigned contract panel and the contract wizard and footer are hidden while a
/// yard is shown, and restored to what the vanilla logic last set for any other module.
/// </summary>
internal static class LandfillYardProductPatches {
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private sealed class InspectorParts {
        public object Closure;
        public UiComponent SwitchButton, WizardPanel, BufferPanel, AssignContractFooter, ContractPanel;
        public bool VanillaWizard, VanillaBuffer = true, VanillaFooter, VanillaContract;
        public bool? ShownAsYard;
        /// <summary>The mixed material members (icon + quantity), like the landfill ship's cargo panel.</summary>
        public Row MemberRow;
        public readonly List<ProductProto> MemberProducts = new List<ProductProto>();
        public readonly List<DisplayWithIcon> MemberDisplays = new List<DisplayWithIcon>();
    }

    private static readonly Dict<ProductProto, Quantity> s_breakdown = new Dict<ProductProto, Quantity>();
    private static readonly List<ProductQuantity> s_members = new List<ProductQuantity>();

    private static Type s_inspectorType;
    private static readonly Dictionary<object, InspectorParts> s_parts = new Dictionary<object, InspectorParts>();

    public static void Apply(Harmony harmony) {
        harmony.Patch(AccessTools.Method(typeof(CargoDepotModule), nameof(CargoDepotModule.AssignProduct)),
            prefix: new HarmonyMethod(typeof(LandfillYardProductPatches), nameof(AssignProductPrefix)));
        harmony.Patch(AccessTools.Method(typeof(CargoDepotModule), nameof(CargoDepotModule.ClearAssignedProduct)),
            prefix: new HarmonyMethod(typeof(LandfillYardProductPatches), nameof(ClearAssignedProductPrefix)));

        s_inspectorType = AccessTools.TypeByName("Mafi.Unity.Ui.Inspectors.CargoDepotModuleInspector")
            ?? throw new TypeLoadException("Mafi.Unity.Ui.Inspectors.CargoDepotModuleInspector");
        Type closure = s_inspectorType.GetNestedTypes(BindingFlags.NonPublic)
            .FirstOrDefault(t => t.GetField("productPicker", Flags) != null && t.GetField("assignContractFooter", Flags) != null)
            ?? throw new MissingFieldException(s_inspectorType.FullName, "productPicker closure");
        // The observer that sets the wizard / buffer panel / contract footer visibility from the contract state.
        MethodInfo visibility = closure.GetMethods(Flags).FirstOrDefault(m => m.Name.StartsWith("<.ctor>", StringComparison.Ordinal)
                && m.GetParameters().Length == 4 && m.GetParameters()[0].ParameterType == typeof(Option<ContractProto>))
            ?? throw new MissingMethodException(closure.FullName, "contract visibility observer");
        harmony.Patch(visibility, postfix: new HarmonyMethod(typeof(LandfillYardProductPatches), nameof(VisibilityPostfix)));
        // The observer that shows the "Contract assigned" panel when the depot has a contract.
        MethodInfo contractPanel = closure.GetMethods(Flags).FirstOrDefault(m => m.Name.StartsWith("<.ctor>", StringComparison.Ordinal)
                && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(Option<ContractProto>))
            ?? throw new MissingMethodException(closure.FullName, "contract panel observer");
        harmony.Patch(contractPanel, postfix: new HarmonyMethod(typeof(LandfillYardProductPatches), nameof(ContractPanelPostfix)));

        MethodInfo renderUpdate = AccessTools.GetDeclaredMethods(typeof(BaseInspector<CargoDepotModule>))
            .FirstOrDefault(m => m.Name == "RenderUpdate")
            ?? throw new MissingMethodException(typeof(BaseInspector<CargoDepotModule>).FullName, "RenderUpdate");
        harmony.Patch(renderUpdate, postfix: new HarmonyMethod(typeof(LandfillYardProductPatches), nameof(RenderUpdatePostfix)));
    }

    internal static bool IsYard(CargoDepotModule module) => module != null && module.Prototype.Id == LandfillShipIds.Yard;

    private static bool AssignProductPrefix(CargoDepotModule __instance, ProductProto product, ref bool __result) {
        if (!IsYard(__instance) || product?.Id == Ids.Products.MixedMinedMaterial) return true;
        __result = false;
        return false;
    }

    private static bool ClearAssignedProductPrefix(CargoDepotModule __instance) => !IsYard(__instance);

    private static void ContractPanelPostfix(object __instance, Option<ContractProto> contractMaybe) {
        InspectorParts parts = PartsOf(__instance);
        if (parts == null) return;
        parts.VanillaContract = contractMaybe.HasValue;
        parts.ShownAsYard = null;
    }

    private static void VisibilityPostfix(object __instance, Option<ContractProto> contract, bool anyContractUnlocked,
        bool hasDepotAnyProductAssigned, bool importReq) {
        InspectorParts parts = PartsOf(__instance);
        if (parts == null) return;
        // Same as the vanilla observer.
        bool wizard = anyContractUnlocked && !contract.HasValue && !hasDepotAnyProductAssigned && !importReq;
        parts.VanillaWizard = wizard;
        parts.VanillaBuffer = !wizard;
        parts.VanillaFooter = anyContractUnlocked && !wizard && contract.IsNone;
        parts.ShownAsYard = null;
    }

    /// <summary>The UI parts of the inspector that owns this constructor closure.</summary>
    private static InspectorParts PartsOf(object __instance) {
        Type t = __instance.GetType();
        object outer = t.GetField("CS$<>8__locals1", Flags)?.GetValue(__instance);
        object inspector = outer?.GetType().GetField("<>4__this", Flags)?.GetValue(outer);
        if (inspector == null) return null;
        if (!s_parts.TryGetValue(inspector, out InspectorParts parts) || parts.Closure != __instance) {
            object picker = t.GetField("productPicker", Flags).GetValue(__instance);
            parts = new InspectorParts {
                Closure = __instance,
                SwitchButton = picker?.GetType().GetProperty("SwitchButton", Flags)?.GetValue(picker) as UiComponent,
                WizardPanel = t.GetField("wizardPanel", Flags).GetValue(__instance) as UiComponent,
                BufferPanel = t.GetField("bufferPanel", Flags).GetValue(__instance) as UiComponent,
                AssignContractFooter = t.GetField("assignContractFooter", Flags).GetValue(__instance) as UiComponent,
                ContractPanel = t.GetField("currentContractPanel", Flags).GetValue(__instance) as UiComponent,
            };
            s_parts[inspector] = parts;
        }
        return parts;
    }

    private static void RenderUpdatePostfix(object __instance) {
        if (__instance.GetType() != s_inspectorType || !s_parts.TryGetValue(__instance, out InspectorParts parts)) return;
        CargoDepotModule module = ((BaseInspector<CargoDepotModule>)__instance).Entity;
        bool yard = IsYard(module);
        if (yard) UpdateMembers(parts, module);
        if (parts.ShownAsYard == yard) return;
        parts.ShownAsYard = yard;
        parts.SwitchButton?.Visible(!yard);
        parts.WizardPanel?.Visible(!yard && parts.VanillaWizard);
        parts.BufferPanel?.Visible(yard || parts.VanillaBuffer);
        parts.AssignContractFooter?.Visible(!yard && parts.VanillaFooter);
        parts.ContractPanel?.Visible(!yard && parts.VanillaContract);
        if (!yard) parts.MemberRow?.Visible(false);
    }

    /// <summary>Shows what the yard's mixed material is made of, as the landfill ship does for its hold.</summary>
    private static void UpdateMembers(InspectorParts parts, CargoDepotModule module) {
        if (parts.MemberRow == null) {
            if (!(parts.BufferPanel is PanelWithHeader panel)) return;
            parts.MemberRow = new Row().Gap(2.pt()).Wrap(true).JustifyItemsCenter();
            panel.BodyAdd(parts.MemberRow);
        }
        s_breakdown.Clear();
        s_members.Clear();
        if (module.Buffer.ValueOrNull is IMixedProductBuffer mixed) mixed.GetMixedBreakdown(s_breakdown);
        foreach (KeyValuePair<ProductProto, Quantity> pair in s_breakdown)
            if (pair.Value.IsPositive) s_members.Add(new ProductQuantity(pair.Key, pair.Value));

        bool rebuild = parts.MemberProducts.Count != s_members.Count;
        for (int i = 0; !rebuild && i < s_members.Count; i++) rebuild = parts.MemberProducts[i] != s_members[i].Product;
        if (rebuild) {
            parts.MemberRow.Clear();
            parts.MemberProducts.Clear();
            parts.MemberDisplays.Clear();
            foreach (ProductQuantity pq in s_members) {
                DisplayWithIcon display = new DisplayWithIcon().SuperCompact().MinDigits(1).IconValue(pq.Product);
                parts.MemberRow.Add(display);
                parts.MemberProducts.Add(pq.Product);
                parts.MemberDisplays.Add(display);
            }
        }
        for (int i = 0; i < s_members.Count; i++) parts.MemberDisplays[i].Value(s_members[i].Quantity);
        parts.MemberRow.Visible(s_members.Count > 0);
    }
}

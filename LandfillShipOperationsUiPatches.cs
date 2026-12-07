using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Mafi;
using Mafi.Core;
using Mafi.Core.Buildings.Cargo.Ships;
using Mafi.Core.Maintenance;
using Mafi.Core.Syncers;
using Mafi.Core.World;
using Mafi.Localization;
using Mafi.Unity.Ui;
using Mafi.Unity.Ui.Inspectors;
using Mafi.Unity.Ui.Library;
using Mafi.Unity.Ui.Library.Inspectors;
using Mafi.Unity.UiToolkit;
using Mafi.Unity.UiToolkit.Component;
using Mafi.Unity.UiToolkit.Library;
using Mafi.Unity.UiToolkit.Library.FloatingPanel;

namespace LandfillShip;

/// <summary>
/// Gives only the landfill ship the compact maintenance and fuel displays used
/// by vehicles. The vanilla cargo-ship fuel panel is preserved for other ships.
/// </summary>
internal static class LandfillShipOperationsUiPatches {
    private static readonly Dictionary<CargoShipInspector, LandfillShipOperationsUi> s_uis = new();
    private static readonly Dictionary<CargoShipInspector, PanelWithHeader> s_fuelPanels = new();
    private static readonly Dictionary<CargoShipInspector, ButtonText[]> s_actionButtons = new();

    public static void Apply(Harmony harmony) {
        ConstructorInfo constructor = AccessTools.Constructor(
            typeof(CargoShipInspector),
            new[] { typeof(UiContext), typeof(WorldMapCargoManager) })
            ?? throw new MissingMethodException(typeof(CargoShipInspector).FullName, ".ctor");
        MethodInfo renderUpdate = AccessTools.GetDeclaredMethods(typeof(ShipInspector<CargoShipV2>))
            .FirstOrDefault(x => x.Name == "RenderUpdate")
            ?? throw new MissingMethodException(typeof(ShipInspector<CargoShipV2>).FullName, "RenderUpdate");
        MethodInfo addPanel = AccessTools.GetDeclaredMethods(typeof(BaseInspector<CargoShipV2>))
            .FirstOrDefault(x => x.Name == "AddPanelWithHeader"
                && x.GetParameters().Length == 1
                && x.GetParameters()[0].ParameterType == typeof(UiComponent[]))
            ?? throw new MissingMethodException(typeof(BaseInspector<CargoShipV2>).FullName, "AddPanelWithHeader");
        MethodInfo addActionPanel = AccessTools.GetDeclaredMethods(typeof(BaseInspector<CargoShipV2>))
            .FirstOrDefault(x => x.Name == "AddPanel"
                && x.GetParameters().Length == 1
                && x.GetParameters()[0].ParameterType == typeof(UiComponent[]))
            ?? throw new MissingMethodException(typeof(BaseInspector<CargoShipV2>).FullName, "AddPanel");
        MethodInfo embedStatus = AccessTools.GetDeclaredMethods(typeof(BaseInspector<CargoShipV2>))
            .FirstOrDefault(x => x.Name == "EmbedStatusToTheTop")
            ?? throw new MissingMethodException(typeof(BaseInspector<CargoShipV2>).FullName, "EmbedStatusToTheTop");

        harmony.Patch(embedStatus, prefix: new HarmonyMethod(
            typeof(LandfillShipOperationsUiPatches), nameof(SkipInitialStatusEmbed)));
        harmony.Patch(addPanel, postfix: new HarmonyMethod(
            typeof(LandfillShipOperationsUiPatches), nameof(OnPanelAdded)));
        harmony.Patch(addActionPanel, postfix: new HarmonyMethod(
            typeof(LandfillShipOperationsUiPatches), nameof(OnActionPanelAdded)));
        harmony.Patch(constructor, postfix: new HarmonyMethod(
            typeof(LandfillShipOperationsUiPatches), nameof(OnInspectorConstructed)));
        harmony.Patch(renderUpdate, postfix: new HarmonyMethod(
            typeof(LandfillShipOperationsUiPatches), nameof(OnInspectorRenderUpdate)));
    }

    private static bool SkipInitialStatusEmbed(BaseInspector<CargoShipV2> __instance) {
        // Vehicles keep BaseInspector's original, centered second status row.
        // Skip only the cargo-ship constructor's relocation; explicit calls made
        // later for vanilla ships have an assigned entity and remain allowed.
        return __instance.Entity != null;
    }

    private static void OnPanelAdded(
        BaseInspector<CargoShipV2> __instance,
        PanelWithHeader __result,
        UiComponent[] children) {
        if (__instance is CargoShipInspector inspector
            && children.Length > 0
            && children[0] is ProductBufferUi) {
            s_fuelPanels[inspector] = __result;
        }
    }

    private static void OnActionPanelAdded(
        BaseInspector<CargoShipV2> __instance,
        UiComponent[] children) {
        if (__instance is CargoShipInspector inspector
            && children.Length == 1
            && children[0] is Row row
            && row.ChildrenCount == 3
            && row[0] is ButtonText runOnLowFuel
            && row[1] is ButtonText forceDepart
            && row[2].GetType().Name == "CargoShipFuelReplaceUi") {
            s_actionButtons[inspector] = new[] { runOnLowFuel, forceDepart };
        }
    }

    private static void OnInspectorConstructed(CargoShipInspector __instance, UiContext context) {
        if (!s_uis.ContainsKey(__instance)) {
            s_fuelPanels.TryGetValue(__instance, out PanelWithHeader fuelPanel);
            s_actionButtons.TryGetValue(__instance, out ButtonText[] actionButtons);
            s_uis.Add(__instance, new LandfillShipOperationsUi(
                __instance, context, fuelPanel, actionButtons));
        }
    }

    private static void OnInspectorRenderUpdate(ShipInspector<CargoShipV2> __instance) {
        if (__instance is CargoShipInspector inspector
            && inspector.IsActive
            && s_uis.TryGetValue(inspector, out LandfillShipOperationsUi ui)) {
            ui.RenderUpdate();
        }
    }
}

internal sealed class LandfillShipOperationsUi {
    private static readonly FieldInfo s_topHeaderRowField =
        typeof(BaseInspector<CargoShipV2>).GetField(
            "m_topHeaderRow", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(BaseInspector<CargoShipV2>).FullName, "m_topHeaderRow");
    private static readonly FieldInfo s_statusLineField =
        typeof(BaseInspector<CargoShipV2>).GetField(
            "m_statusLine", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(BaseInspector<CargoShipV2>).FullName, "m_statusLine");
    private static readonly FieldInfo s_statusEmbeddedField =
        typeof(BaseInspector<CargoShipV2>).GetField(
            "m_statusEmbedded", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(BaseInspector<CargoShipV2>).FullName, "m_statusEmbedded");

    private readonly CargoShipInspector m_inspector;
    private readonly UiContext m_context;
    private readonly PanelWithHeader m_vanillaFuelPanel;
    private readonly ButtonText m_runOnLowFuel;
    private readonly ButtonText m_forceDepart;
    private readonly Row m_topHeaderRow;
    private readonly UiComponent m_statusLine;
    private readonly MaintenanceDemandUi m_maintenance;
    private readonly DisplayWithIcon m_fuel;
    private readonly ProductBufferUi m_fuelBuffer;
    private readonly DisplayWithIcon m_fuelConsumption;
    private readonly PanelWithHeader m_fuelDetail;
    private bool m_statusIsEmbedded;

    public LandfillShipOperationsUi(
        CargoShipInspector inspector,
        UiContext context,
        PanelWithHeader vanillaFuelPanel,
        ButtonText[] actionButtons) {
        m_inspector = inspector;
        m_context = context;
        m_vanillaFuelPanel = vanillaFuelPanel;
        m_runOnLowFuel = actionButtons?[0];
        m_forceDepart = actionButtons?[1];
        m_topHeaderRow = (Row)s_topHeaderRowField.GetValue(inspector);
        m_statusLine = (UiComponent)s_statusLineField.GetValue(inspector);

        m_maintenance = new MaintenanceDemandUi()
            .OnQuickRepairClick(onQuickRepair)
            .Visible(false);
        inspector.TopLeftDisplays.Add(m_maintenance);

        m_fuel = inspector.TopLeftDisplays.AddAndReturn(new DisplayWithIcon()).Visible(false);
        m_fuel.Add(new VerticalDivider());
        m_fuel.AddAndReturn(new Icon("Assets/Unity/UserInterface/General/FuelTank128.png")
            .Color(Theme.InactiveColor)
            .Size(16.px()));

        m_fuelBuffer = new ProductBufferUi(false).AlignSelfStretch().MinWidth(300.px());
        m_fuelConsumption = new DisplayWithIcon();
        m_fuelDetail = new PanelWithHeader(Tr.FuelTank_Title).BodyAdd(
            m_fuelBuffer,
            new Row(1.pt()) {
                new Label(Tr.Vehicle_FuelUsage),
                m_fuelConsumption,
                new Label("/ 60".AsLoc())
            });
        m_fuel.FloaterInteractive(() => m_fuelDetail);
    }

    public void RenderUpdate() {
        CargoShipV2 ship = m_inspector.Entity;
        LandfillShipJobProvider provider = ship != null
            && ship.Prototype.Id == LandfillShipIds.Ship
            && ship.JobProvider is LandfillShipJobProvider jobProvider
                ? jobProvider
                : null;
        bool isLandfillShip = provider != null;
        updateStatusLayout(!isLandfillShip);
        m_vanillaFuelPanel?.Visible(!isLandfillShip);
        m_runOnLowFuel?.Visible(!isLandfillShip);
        m_forceDepart?.Visible(!isLandfillShip);
        m_maintenance.Visible(isLandfillShip);
        m_fuel.Visible(isLandfillShip);
        if (!isLandfillShip) {
            return;
        }

        IEntityMaintenanceProvider maintenance = provider.MaintenanceAdapter.Maintenance;
        MaintenanceCosts costs = maintenance.Costs;
        MaintenanceStatus status = maintenance.Status;
        PartialQuantity currentCost = m_context.MaintenanceManager.GetCurrentMaintenanceFor(
            provider.MaintenanceAdapter);
        m_maintenance.SetData(
            costs.Product,
            status.MaintenancePointsCurrent,
            status.MaintenancePointsMax,
            currentCost,
            costs.MaintenancePerMonth,
            status.IsBroken,
            status.CurrentBreakdownChance,
            maintenance.QuickRepairCost);

        Quantity fuelQuantity = ship.FuelBuffer.Quantity;
        Quantity fuelCapacity = ship.FuelBuffer.Capacity;
        int consumption = provider.CurrentFuelConsumptionPerMinute;
        m_fuel.IconValue(ship.FuelProto);
        m_fuel.Value(Percent.FromRatio(fuelQuantity.Value, fuelCapacity.Value).Clamp0To100());
        if (fuelQuantity.IsNotPositive) {
            m_fuel.StateDanger();
        } else if (consumption == 0) {
            m_fuel.StateInactive();
        } else {
            m_fuel.StateImportant();
        }

        m_fuelBuffer.Values(ship.FuelProto, fuelQuantity, fuelCapacity);
        m_fuelConsumption.IconValue(ship.FuelProto);
        m_fuelConsumption.Value(consumption.Quantity().AsPartial);
        m_fuelConsumption.State(consumption > 0 ? DisplayState.Important : DisplayState.Inactive);
    }

    private void updateStatusLayout(bool embed) {
        if (embed == m_statusIsEmbedded) {
            return;
        }
        if (embed) {
            m_inspector.EmbedStatusToTheTop();
            m_statusIsEmbedded = true;
            return;
        }

        m_inspector.StatusRow.RemoveFromHierarchy();
        m_inspector.HeaderPanel.Body.Add(m_inspector.StatusRow);
        m_inspector.StatusRow.RelativePosition();
        m_inspector.StatusRow.JustifyItemsCenter();
        m_topHeaderRow.MinHeight(0.px());
        m_statusLine.Visible(true);
        s_statusEmbeddedField.SetValue(m_inspector, false);
        m_statusIsEmbedded = false;
    }

    private void onQuickRepair() {
        if (m_context.GameDifficultyConfig.CanQuickRepair && m_inspector.Entity != null) {
            m_inspector.ScheduleCommand(new QuickRepairEntityCmd(m_inspector.Entity.Id));
        }
    }
}

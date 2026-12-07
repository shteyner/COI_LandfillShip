using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core;
using Mafi.Core.Buildings.Cargo.Ships;
using Mafi.Core.Buildings.Cargo.Ships.Modules;
using Mafi.Core.Buildings.Mine;
using Mafi.Core.Entities;
using Mafi.Core.Entities.Static;
using Mafi.Core.Products;
using Mafi.Core.Syncers;
using Mafi.Core.World;
using Mafi.Localization;
using Mafi.Unity.Terrain;
using Mafi.Unity.Ui;
using Mafi.Unity.Ui.Inspectors;
using Mafi.Unity.Ui.Library;
using Mafi.Unity.UiToolkit;
using Mafi.Unity.UiToolkit.Component;
using Mafi.Unity.UiToolkit.Library;
using Mafi.Unity.UiStatic.Inspectors.Vehicles;
using UnityEngine;

namespace LandfillShip;

internal static class LandfillShipUiPatches {
    private static readonly Dictionary<CargoShipInspector, LandfillShipUiExtension> s_extensions = new();
    private static readonly Dictionary<CargoShipInspector, CargoGridAccessor> s_cargoGrids = new();
    private static MethodInfo s_populateCargoGrid;

    public static MineTowersManager TowersManager { get; set; }

    public static void Apply(Harmony harmony) {
        ConstructorInfo constructor = AccessTools.Constructor(
            typeof(CargoShipInspector),
            new[] { typeof(UiContext), typeof(WorldMapCargoManager) })
            ?? throw new MissingMethodException(typeof(CargoShipInspector).FullName, ".ctor");
        MethodInfo renderUpdate = AccessTools.GetDeclaredMethods(typeof(ShipInspector<CargoShipV2>))
            .FirstOrDefault(x => x.Name == "RenderUpdate")
            ?? throw new MissingMethodException(typeof(ShipInspector<CargoShipV2>).FullName, "RenderUpdate");
        MethodInfo onDeactivated = AccessTools.GetDeclaredMethods(typeof(CargoShipInspector))
            .FirstOrDefault(x => x.Name == "OnDeactivated")
            ?? throw new MissingMethodException(typeof(CargoShipInspector).FullName, "OnDeactivated");

        Type cargoClosure = typeof(CargoShipInspector)
            .GetNestedTypes(BindingFlags.NonPublic)
            .FirstOrDefault(x => x.GetField(
                "cargoGrid", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) != null)
            ?? throw new MissingFieldException(typeof(CargoShipInspector).FullName, "cargoGrid closure");
        s_populateCargoGrid = cargoClosure.GetMethod(
            "<.ctor>b__17", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(cargoClosure.FullName, "<.ctor>b__17");

        harmony.Patch(constructor, postfix: new HarmonyMethod(
            typeof(LandfillShipUiPatches), nameof(OnInspectorConstructed)));
        harmony.Patch(renderUpdate, postfix: new HarmonyMethod(
            typeof(LandfillShipUiPatches), nameof(OnInspectorRenderUpdate)));
        harmony.Patch(onDeactivated, postfix: new HarmonyMethod(
            typeof(LandfillShipUiPatches), nameof(OnInspectorDeactivated)));
        harmony.Patch(s_populateCargoGrid, postfix: new HarmonyMethod(
            typeof(LandfillShipUiPatches), nameof(OnCargoGridPopulated)));
    }

    internal static CargoGridAccessor GetCargoGrid(CargoShipInspector inspector) {
        return s_cargoGrids.TryGetValue(inspector, out CargoGridAccessor accessor) ? accessor : null;
    }

    private static void OnInspectorConstructed(CargoShipInspector __instance, UiContext context) {
        if (!s_extensions.ContainsKey(__instance)) {
            s_extensions.Add(__instance, new LandfillShipUiExtension(__instance, context));
        }
    }

    private static void OnInspectorRenderUpdate(ShipInspector<CargoShipV2> __instance) {
        if (__instance is CargoShipInspector inspector
            && inspector.IsActive
            && s_extensions.TryGetValue(inspector, out LandfillShipUiExtension extension)) {
            extension.RenderUpdate();
        }
    }

    private static void OnInspectorDeactivated(CargoShipInspector __instance) {
        if (s_extensions.TryGetValue(__instance, out LandfillShipUiExtension extension)) {
            extension.HideOverlays();
        }
    }

    private static void OnCargoGridPopulated(object __instance) {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        Type closureType = __instance.GetType();
        Grid grid = closureType.GetField("cargoGrid", flags)?.GetValue(__instance) as Grid;
        object outerClosure = closureType.GetField("CS$<>8__locals1", flags)?.GetValue(__instance);
        CargoShipInspector inspector = outerClosure?.GetType()
            .GetField("<>4__this", flags)?.GetValue(outerClosure) as CargoShipInspector;
        if (grid == null || inspector == null) {
            return;
        }

        s_cargoGrids[inspector] = new CargoGridAccessor(__instance, grid, s_populateCargoGrid);
        if (s_extensions.TryGetValue(inspector, out LandfillShipUiExtension extension)) {
            extension.OnCargoGridPopulated();
        }
    }
}

internal sealed class CargoGridAccessor {
    private readonly object m_closure;
    private readonly MethodInfo m_populate;

    public Grid Grid { get; }

    public CargoGridAccessor(object closure, Grid grid, MethodInfo populate) {
        m_closure = closure;
        Grid = grid;
        m_populate = populate;
    }

    public void RestoreStandard(int moduleCount) {
        Grid.Columns(2);
        m_populate.Invoke(m_closure, new object[] { moduleCount });
    }
}

internal sealed class LandfillShipUiExtension {
    private static readonly FieldInfo s_shipBufferField =
        typeof(CargoShipModule).GetField("m_buffer", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(CargoShipModule).FullName, "m_buffer");

    private readonly CargoShipInspector m_inspector;
    private readonly UiContext m_context;
    private readonly TerrainCircleRenderer m_rangeCircle;
    private readonly MultiLineOverlayRendererHelper m_zoneOutline;
    private readonly LineOverlayRendererHelper m_targetLine;
    private readonly PanelWithHeader m_panel;
    private readonly Label m_zoneLabel;
    private readonly Dropdown<MineTower> m_towerDropdown;
    private readonly Dict<ProductProto, Quantity> m_mixedBreakdown = new();
    private readonly List<ProductQuantity> m_members = new();
    private readonly List<MixedMemberUi> m_memberUis = new();
    private bool m_updatingTowerOptions;
    private bool m_showingAggregateCargo;
    private ProductBufferUi m_cargoSummary;
    private Row m_memberRow;

    public LandfillShipUiExtension(CargoShipInspector inspector, UiContext context) {
        m_inspector = inspector;
        m_context = context;
        m_rangeCircle = new TerrainCircleRenderer(context.LinesFactory);
        m_rangeCircle.SetColor(new Color(0.1f, 0.75f, 1f, 0.65f));
        m_rangeCircle.SetWidth(0.7f);
        m_zoneOutline = new MultiLineOverlayRendererHelper(context.LinesFactory);
        m_targetLine = LineOverlayRendererHelper.NewForVehicleGoal(context.LinesFactory);
        m_targetLine.SetColor(new Color(0.1f, 0.8f, 1f, 0.65f));

        m_zoneLabel = new Label();
        m_towerDropdown = new Dropdown<MineTower>((tower, index, inDropdown) => new Label(tower.GetTitle().AsLoc()))
            .IncludeClearOption(LandfillStrings.AllTowers)
            .SetSearchStringLookup(tower => tower.GetTitle())
            .OnValueChanged(onTowerSelected);
        m_panel = inspector.AddPanelWithHeader(m_zoneLabel, m_towerDropdown)
            .Title(LandfillStrings.RouteTitle);

        inspector.Observe(() => getProvider(inspector.Entity) != null)
            .Do(visible => m_panel.Visible(visible));
        inspector.Observe(() => getProvider(inspector.Entity)?.GetZoneUiText() ?? string.Empty)
            .Do(text => m_zoneLabel.Value(text.AsLoc()));
    }

    public void RenderUpdate() {
        LandfillShipJobProvider provider = getProvider(m_inspector.Entity);
        updateCargoPanel(provider);
        if (provider == null || m_inspector.Entity.IsDestroyed || !m_inspector.Entity.IsSpawned) {
            HideOverlays();
            return;
        }

        updateTowerOptions(provider);
        CargoShipV2 ship = m_inspector.Entity;
        m_rangeCircle.SetCircle(
            ship.Position2f,
            new RelTile1i(LandfillShipJobProvider.DumpRangeTiles),
            m_context.TerrainManager,
            128);
        m_rangeCircle.Show();

        m_zoneOutline.ClearLines();
        if (!provider.HasDesignation) {
            m_targetLine.HideLine();
            return;
        }

        Tile2i origin = provider.DesignationOrigin;
        Tile3f p00 = getOutlinePoint(origin);
        Tile3f p10 = getOutlinePoint(origin + new RelTile2i(4, 0));
        Tile3f p11 = getOutlinePoint(origin + new RelTile2i(4, 4));
        Tile3f p01 = getOutlinePoint(origin + new RelTile2i(0, 4));
        Color color = new Color(0.1f, 0.8f, 1f, 0.8f);
        m_zoneOutline.AddLine(p00, p10, 1.1f, color);
        m_zoneOutline.AddLine(p10, p11, 1.1f, color);
        m_zoneOutline.AddLine(p11, p01, 1.1f, color);
        m_zoneOutline.AddLine(p01, p00, 1.1f, color);

        Tile2i centerTile = origin + new RelTile2i(2, 2);
        Tile3f center = centerTile.CenterTile2f.ExtendHeight(
            m_context.TerrainManager.GetHeightOrJustAboveOceanSurfaceInclOutsideOfMap(centerTile));
        m_targetLine.SetColor(color);
        m_targetLine.ShowLine(ship.Position3f, center);
    }

    public void HideOverlays() {
        m_rangeCircle.Hide();
        m_zoneOutline.ClearLines();
        m_targetLine.HideLine();
    }

    public void OnCargoGridPopulated() {
        if (getProvider(m_inspector.Entity) != null) {
            // Vanilla has just recreated the per-module cells. Replace them once more.
            m_showingAggregateCargo = false;
            updateCargoPanel(getProvider(m_inspector.Entity));
        }
    }

    private void updateCargoPanel(LandfillShipJobProvider provider) {
        CargoGridAccessor accessor = LandfillShipUiPatches.GetCargoGrid(m_inspector);
        if (accessor == null) {
            return;
        }

        CargoShipV2 ship = m_inspector.Entity;
        if (provider == null) {
            if (m_showingAggregateCargo && ship != null) {
                m_showingAggregateCargo = false;
                m_cargoSummary = null;
                m_memberRow = null;
                m_memberUis.Clear();
                accessor.RestoreStandard(ship.Modules.Count);
            }
            return;
        }

        if (!m_showingAggregateCargo) {
            accessor.Grid.Columns(1);
            accessor.Grid.Clear();
            m_cargoSummary = new ProductBufferUi();
            m_memberRow = new Row().Gap(2.pt()).Wrap(true).JustifyItemsCenter();
            Column aggregateRoot = new Column {
                m_cargoSummary,
                m_memberRow
            }.Gap(1.pt());
            accessor.Grid.Add(aggregateRoot);
            m_showingAggregateCargo = true;
        }
        updateAggregateCargoValues(ship);
    }

    private void updateAggregateCargoValues(CargoShipV2 ship) {
        Quantity quantity = Quantity.Zero;
        Quantity capacity = Quantity.Zero;
        ProductProto mixedProduct = null;
        m_mixedBreakdown.Clear();

        for (int i = 0; i < ship.Modules.Count; i++) {
            CargoShipModule module = ship.Modules[i].ValueOrNull;
            ProductProto storedProduct = module?.StoredProduct.ValueOrNull;
            if (module == null || storedProduct == null) {
                continue;
            }
            if (mixedProduct == null) {
                mixedProduct = storedProduct;
            }
            if (storedProduct != mixedProduct) {
                continue;
            }

            quantity += module.Quantity;
            capacity += module.Capacity;
            IMixedProductBuffer buffer = getMixedBuffer(module);
            buffer?.GetMixedBreakdown(m_mixedBreakdown);
        }

        m_cargoSummary.Values(
            mixedProduct == null ? Option<ProductProto>.None : Option<ProductProto>.Create(mixedProduct),
            quantity,
            capacity);

        m_members.Clear();
        foreach (KeyValuePair<ProductProto, Quantity> pair in m_mixedBreakdown) {
            if (pair.Value.IsPositive) {
                m_members.Add(new ProductQuantity(pair.Key, pair.Value));
            }
        }

        bool rebuildMembers = m_memberUis.Count != m_members.Count;
        if (!rebuildMembers) {
            for (int i = 0; i < m_members.Count; i++) {
                if (m_memberUis[i].Product != m_members[i].Product) {
                    rebuildMembers = true;
                    break;
                }
            }
        }
        if (rebuildMembers) {
            m_memberRow.Clear();
            m_memberUis.Clear();
            for (int i = 0; i < m_members.Count; i++) {
                ProductProto product = m_members[i].Product;
                DisplayWithIcon display = new DisplayWithIcon()
                    .SuperCompact()
                    .MinDigits(1)
                    .IconValue(product);
                m_memberRow.Add(display);
                m_memberUis.Add(new MixedMemberUi(product, display));
            }
        }
        for (int i = 0; i < m_members.Count; i++) {
            m_memberUis[i].Display.Value(m_members[i].Quantity);
        }
        m_memberRow.Visible(m_members.Count > 0);
    }

    private static IMixedProductBuffer getMixedBuffer(CargoShipModule module) {
        var buffer = (Option<ProductBuffer>)s_shipBufferField.GetValue(module);
        return buffer.ValueOrNull;
    }

    private void updateTowerOptions(LandfillShipJobProvider provider) {
        MineTowersManager manager = LandfillShipUiPatches.TowersManager;
        if (manager == null) {
            return;
        }
        var towers = new List<MineTower>();
        for (int i = 0; i < manager.Towers.Count; i++) {
            MineTower tower = manager.Towers[i];
            if (!tower.IsDestroyed) {
                towers.Add(tower);
            }
        }

        bool optionsChanged = m_towerDropdown.OptionsCount != towers.Count;
        if (!optionsChanged) {
            for (int i = 0; i < towers.Count; i++) {
                if (!ReferenceEquals(m_towerDropdown.GetOptionAt(i), towers[i])) {
                    optionsChanged = true;
                    break;
                }
            }
        }

        m_updatingTowerOptions = true;
        if (optionsChanged) {
            m_towerDropdown.SetOptions(towers);
        }
        MineTower priorityTower = provider.GetPriorityTower();
        if (!ReferenceEquals(m_towerDropdown.SelectedValue, priorityTower)) {
            m_towerDropdown.SetValue(priorityTower);
        }
        m_updatingTowerOptions = false;
    }

    private void onTowerSelected(MineTower tower, int index) {
        if (m_updatingTowerOptions) {
            return;
        }
        CargoShipV2 ship = m_inspector.Entity;
        if (getProvider(ship) != null) {
            m_inspector.ScheduleCommand(new LandfillShipSetPriorityTowerCmd(ship, tower));
        }
    }

    private Tile3f getOutlinePoint(Tile2i tile) {
        return tile.CornerTile2f.ExtendHeight(
            m_context.TerrainManager.GetHeightOrJustAboveOceanSurfaceInclOutsideOfMap(tile));
    }

    private static LandfillShipJobProvider getProvider(CargoShipV2 ship) {
        return ship != null
            && ship.Prototype.Id == LandfillShipIds.Ship
            && ship.JobProvider is LandfillShipJobProvider provider
                ? provider
                : null;
    }

    private sealed class MixedMemberUi {
        public ProductProto Product { get; }
        public DisplayWithIcon Display { get; }

        public MixedMemberUi(ProductProto product, DisplayWithIcon display) {
            Product = product;
            Display = display;
        }
    }
}

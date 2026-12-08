using Mafi;
using Mafi.Base;
using Mafi.Core.Buildings.Cargo;
using Mafi.Core.Buildings.Cargo.Modules;
using Mafi.Core.Buildings.Cargo.Ships;
using Mafi.Core.Buildings.Cargo.Ships.Modules;
using Mafi.Collections.ImmutableCollections;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Entities.Static.Layout;
using Mafi.Core.Factory.Transports;
using Mafi.Core.Research;
using Mafi.Base.Prototypes.Research;
using Mafi.Core.Entities.Static;
using Mafi.Core.Mods;
using Mafi.Core.Products;
using Mafi.Core.Prototypes;
using Mafi.Core.World.Contracts;

namespace LandfillShip;

public static class LandfillShipIds {
    public static readonly DynamicEntityProto.ID Ship = new("LandfillShip_T4");
    public static readonly CargoDepotProto.ID Depot = new("LandfillShip_DepotT4");
    /// <summary>The depot's single built-in module: the open yard with the feeder and its four conveyor inputs.</summary>
    public static readonly CargoDepotModuleProto.ID Yard = new("LandfillShip_Yard");
    /// <summary>The ship's single hold, matching the yard.</summary>
    public static readonly Proto.ID Hold = new("LandfillShip_Hold");
    /// <summary>The research unlocking the landfill depot, after the Stacker tower.</summary>
    public static readonly ResearchNodeProto.ID Research = new("LandfillShip_Research");
    /// <summary>The yard replaces this many Loose module (M) slots, so it holds and moves this many times as much.</summary>
    public const int YardModuleCount = LandfillDepotLayout.VanillaSlots;
    public static readonly ContractProto.ID MixedMaterialContract = new("LandfillShip_InternalDirtContract");
}

internal sealed class LandfillShipData : IModData {
    /// <summary>Landfill yard storage capacity.</summary>
    internal const int YardCapacity = 12000;
    /// <summary>Landfill yard -> ship loading speed, per minute (shown in the module inspector).</summary>
    internal const int YardThroughputPerMinute = 1800;
    /// <summary>The yard costs as much to build as this many Loose storage III.</summary>
    private const int YardCostBunkers = 3;
    /// <summary>Stacker tower rail segments on the depot pier, paid for in the depot's construction cost.</summary>
    private const int DepotCostRailSegments = 3;
    /// <summary>The landfill research costs this much more than the Stacker tower research it follows.</summary>
    private const double ResearchCostFactor = 1.2;
    /// <summary>Vanilla T4 bow prefab; its "CargoShip" material (Mafi/Standard) is reused by the dredger model.</summary>
    internal static string VanillaFrontPrefabPath = "Assets/Base/Ships/CargoShip/CargoShip_Front.prefab";
    /// <summary>The dredger with its diesel bow and stern cut off (|x| &gt; 40), for the hydrogen fuel.</summary>
    internal const string HydrogenPrefabPath = "Assets/LandfillShip/Dredger_T4_H2_Game.prefab";
    /// <summary>Vanilla T4 hydrogen bow, added under the ship by the visual patches.</summary>
    internal static string VanillaHydrogenFrontPrefabPath = "Assets/Base/Ships/CargoShip/HydrogenFront.prefab";

    public void RegisterData(ProtoRegistrator registrator) {
        LooseProductProto mixedMaterial = registrator.PrototypesDb.GetOrThrow<LooseProductProto>(
            Ids.Products.MixedMinedMaterial);
        registrator.PrototypesDb.Add(new ContractProto(
            LandfillShipIds.MixedMaterialContract,
            mixedMaterial.WithQuantity(1.Quantity()),
            mixedMaterial.WithQuantity(1.Quantity()),
            Upoints.Zero,
            Upoints.Zero,
            0));

        CargoShipProto source = registrator.PrototypesDb.GetOrThrow<CargoShipProto>(Ids.Ships.CargoShipT4);
        if (!string.IsNullOrEmpty(source.Graphics.FrontPrefabPath)) VanillaFrontPrefabPath = source.Graphics.FrontPrefabPath;
        var shipStrings = new Proto.Str(LandfillStrings.ShipName, LandfillStrings.ShipDesc);

        // Diesel, and hydrogen like the vanilla T4 (same research lock, switch cost and fuel ratio). Hydrogen swaps
        // the model: the dredger with its ends cut off plus the vanilla hydrogen bow and stern (visual patches).
        CargoShipProto.FuelData dieselFuel = null, vanillaHydrogen = null;
        foreach (CargoShipProto.FuelData fuel in source.AvailableFuels) {
            if (fuel.FuelProto.Id == Ids.Products.Diesel) dieselFuel = fuel;
            else if (fuel.FuelProto.Id == Ids.Products.Hydrogen) vanillaHydrogen = fuel;
        }
        if (dieselFuel == null) {
            throw new System.InvalidOperationException("Cargo Ship T4 has no Diesel fuel data.");
        }

        // One hold instead of eight module sections: the vanilla loose section scaled to the eight slots.
        CargoShipLooseModuleProto looseSection = null;
        foreach (CargoShipModuleProto m in source.AvailableModules) {
            if (m is CargoShipLooseModuleProto loose) { looseSection = loose; break; }
        }
        if (looseSection == null) throw new System.InvalidOperationException("Cargo Ship T4 has no loose module.");
        CargoShipLooseModuleProto hold = registrator.PrototypesDb.Add(new CargoShipLooseModuleProto(
            LandfillShipIds.Hold,
            new Proto.Str(LandfillStrings.HoldName, LandfillStrings.HoldDesc),
            looseSection.Capacity * LandfillShipIds.YardModuleCount,
            looseSection.Graphics));

        var shipGraphics = new CargoShipProto.Gfx(
            "Assets/LandfillShip/Dredger_T4_Game.prefab",
            "EMPTY",
            "EMPTY",
            null,
            null,
            null,
            source.Graphics.ModuleSlotLength,
            source.Graphics.BasicBoxColliderSize,
            source.Graphics.IconPath);

        var fuels = new System.Collections.Generic.List<CargoShipProto.FuelData> { dieselFuel };
        if (vanillaHydrogen != null && vanillaHydrogen.CustomGraphics.HasValue) {
            CargoShipProto.Gfx vanillaH2 = vanillaHydrogen.CustomGraphics.Value;
            VanillaHydrogenFrontPrefabPath = vanillaH2.FrontPrefabPath;
            var hydrogenGraphics = new CargoShipProto.Gfx(
                HydrogenPrefabPath,
                vanillaH2.BackPrefabPath,   // placed by CargoShipMb (engine particles), moved to the stern by the visual patches
                "EMPTY",
                null,
                null,
                null,
                source.Graphics.ModuleSlotLength,
                source.Graphics.BasicBoxColliderSize,
                source.Graphics.IconPath);
            fuels.Add(new CargoShipProto.FuelData(
                vanillaHydrogen.FuelProto,
                vanillaHydrogen.FuelPerJourneyBase,
                vanillaHydrogen.FuelPerJourneyPerModule,
                vanillaHydrogen.LockingProto,
                vanillaHydrogen.CompatibleFuels,
                vanillaHydrogen.Cost,
                vanillaHydrogen.PollutionPercent,
                hydrogenGraphics));
        } else {
            Mafi.Log.Warning("LandfillShip: Cargo Ship T4 has no hydrogen fuel with its own graphics; hydrogen is not offered.");
        }

        registrator.PrototypesDb.Add(new CargoShipProto(
            LandfillShipIds.Ship,
            shipStrings,
            source.Costs,
            source.EntitySize,
            source.DrivingData,
            source.FuelTankProto,
            source.PathFindingParams,
            80.Seconds(),
            1,
            ImmutableArray.Create<CargoShipModuleProto>(hold),
            fuels.ToImmutableArray(),
            shipGraphics,
            source.CapacityMultiplier));

        CargoDepotProto sourceDepot = registrator.PrototypesDb.GetOrThrow<CargoDepotProto>(Ids.Buildings.CargoDepotT4);
        var depotStrings = new Proto.Str(LandfillStrings.DepotName, LandfillStrings.DepotDesc);
        // in the toolbar next to the stackers (Mining / quarry works), not with the cargo depots
        StackerTowerProto stackerTower = registrator.PrototypesDb.GetOrThrow<StackerTowerProto>(Ids.Transports.StackerTower);
        var depotGraphics = new LayoutEntityProto.Gfx(
            sourceDepot.Graphics.PrefabPath,
            sourceDepot.Graphics.PrefabOrigin,
            customIconPath: LandfillDepotVisuals.DepotIconPath,
            categories: stackerTower.Graphics.Categories);

        // The yard: the eight Loose module (M) bodies merged into one module filling one 40-row slot, with the
        // feeder's four conveyor inputs at the far end of the pier (LandfillDepotLayout).
        CargoDepotModuleProto looseModule = registrator.PrototypesDb.GetOrThrow<CargoDepotModuleProto>(Ids.Buildings.CargoDepotModuleLooseT2);
        StackerTowerRailProto stackerRail = registrator.PrototypesDb.GetOrThrow<StackerTowerRailProto>(Ids.Transports.StackerTowerRail);
        LayoutEntityProto bunkerT3 = registrator.PrototypesDb.GetOrThrow<LayoutEntityProto>(Ids.Buildings.StorageLooseT3);
        CargoDepotModuleProto yard = registrator.PrototypesDb.Add(new CargoDepotModuleProto(
            LandfillShipIds.Yard,
            new Proto.Str(LandfillStrings.YardName, LandfillStrings.YardDesc),
            registrator.LayoutParser.ParseLayoutOrThrow(LandfillDepotLayout.YardRows()),
            LooseProductProto.ProductType,
            new Quantity(YardCapacity),
            // loading speed: YardThroughputPerMinute (600 ticks a minute), paced per tick by LandfillDepotPatches
            new Quantity(looseModule.DurationPerExchange.Ticks * YardThroughputPerMinute / 600),
            looseModule.DurationPerExchange,
            // the loading Stacker T2 tower on the pier: its power and its maintenance, used while loading
            stackerTower.ElectricityConsumed,
            false,
            looseModule.PercentOfAnimationToDropCargoToShip,
            // built like YardCostBunkers loose storages III
            new EntityCosts(YardCostBunkers * bunkerT3.Costs.BaseConstructionCost, looseModule.Costs.DefaultPriority,
                looseModule.Costs.Workers, stackerTower.Costs.Maintenance),
            new CargoDepotModuleProto.Gfx(
                LandfillDepotVisuals.YardPrefabPath,
                looseModule.Graphics.PrefabOrigin,
                LandfillDepotVisuals.YardCranePrefabPath,
                LandfillDepotVisuals.YardIconPath,
                Mafi.ColorRgba.Empty,
                stackerTower.Graphics.Categories)));

        // One slot over all eight vanilla slots; same first origin and total width, so the ship docks where it did.
        var yardSlot = new CargoDepotProto.ModuleSlotPosition(
            LandfillDepotLayout.ModuleOrigin.AddY(LandfillDepotLayout.VanillaSlotWidth),
            new RelTile2i(LandfillDepotLayout.VanillaSlotLength, LandfillDepotLayout.YardSlotWidth));
        CargoDepotProto depot = registrator.PrototypesDb.Add(new CargoDepotProto(
            LandfillShipIds.Depot,
            depotStrings,
            sourceDepot.Layout,
            // built like the Cargo depot (8), the Stacker T2 tower and its rail segments on the pier
            new EntityCosts(
                sourceDepot.Costs.BaseConstructionCost + stackerTower.Costs.BaseConstructionCost
                    + DepotCostRailSegments * stackerRail.Costs.BaseConstructionCost,
                sourceDepot.Costs.DefaultPriority, sourceDepot.Costs.Workers, sourceDepot.Costs.Maintenance),
            ImmutableArray.Create(yardSlot),
            sourceDepot.InterfaceRange,
            sourceDepot.ArriveDuration,
            sourceDepot.DepartDuration,
            sourceDepot.DockOffset,
            LandfillShipIds.Ship,
            depotGraphics));

        // One toolbar button for both (like the Sorting plant I / II), without tier numerals.
        if (depot.TierData is TierData depotTiers && yard.TierData is TierData yardTiers) {
            depotTiers.SetNextTierIndirect(yard);
            depotTiers.TierNumberForUi = -1;
            yardTiers.TierNumberForUi = -1;
        }

        // Research: right after the Stacker tower, 1.2 times its cost; unlocks the depot (its yard comes with it).
        ResearchNodeProto stackerResearch = registrator.PrototypesDb.GetOrThrow<ResearchNodeProto>(Ids.Research.StackerT2);
        registrator.ResearchNodeProtoBuilder
            .Start(LandfillShipIds.Research, (int)System.Math.Round(ResearchCosts.StackerT2 * ResearchCostFactor))
            .UseNameFrom(LandfillShipIds.Depot)
            .AddLayoutEntityToUnlock(LandfillShipIds.Depot)
            .AddLayoutEntityToUnlock(LandfillShipIds.Yard, hideInUi: true)
            .AddParents(stackerResearch)
            .SetGridPosition(new Vector2i(68, 15))
            .BuildAndAdd();
    }
}

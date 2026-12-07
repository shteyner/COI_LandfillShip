using System;
using HarmonyLib;
using Mafi;
using Mafi.Base;
using Mafi.Collections;
using Mafi.Core;
using Mafi.Core.Buildings.Cargo.Ships;
using Mafi.Core.Buildings.Mine;
using Mafi.Core.Entities;
using Mafi.Core.Game;
using Mafi.Core.Mods;
using Mafi.Core.PathFinding;
using Mafi.Core.Products;
using Mafi.Core.Prototypes;
using Mafi.Core.Simulation;
using Mafi.Core.Terrain;
using Mafi.Core.Terrain.Designation;
using Mafi.Core.World.Contracts;

namespace LandfillShip;

public sealed class LandfillShipMod : IMod {
    public bool IsUiOnly => false;
    public ModManifest Manifest { get; }
    public Option<IConfig> ModConfig => default;
    public ModJsonConfig JsonConfig { get; }

    private readonly Harmony m_harmony = new("LandfillShip");
    private LandfillShipManager m_manager;

    public LandfillShipMod(ModManifest manifest) {
        Manifest = manifest;
        JsonConfig = new ModJsonConfig(this);
        LandfillDepotPatches.Apply(m_harmony);
        LandfillYardSlotPatches.Apply(m_harmony);
        LandfillYardProductPatches.Apply(m_harmony);
        LandfillDepotVisuals.Apply(m_harmony);
        LandfillShipFuelPatches.Apply(m_harmony);
        LandfillShipVisualPatches.Apply(m_harmony);
        LandfillShipUiPatches.Apply(m_harmony);
        LandfillShipOperationsUiPatches.Apply(m_harmony);
        Log.Info("LandfillShip: constructed; dedicated mixed-material depot and ship UI patches applied");
    }

    public void RegisterPrototypes(ProtoRegistrator registrator) {
        registrator.RegisterData<LandfillShipData>();
    }

    public void RegisterDependencies(
        DependencyResolverBuilder depBuilder,
        ProtosDb protosDb,
        bool gameWasLoaded) {
    }

    public void EarlyInit(DependencyResolver resolver) {
    }

    public void Initialize(DependencyResolver resolver, bool gameWasLoaded) {
        ProtosDb protosDb = resolver.Resolve<ProtosDb>();
        LooseProductProto mixedMaterial = protosDb.GetOrThrow<LooseProductProto>(Ids.Products.MixedMinedMaterial);
        ContractProto mixedMaterialContract = protosDb.GetOrThrow<ContractProto>(LandfillShipIds.MixedMaterialContract);
        m_manager = new LandfillShipManager(
            resolver.Resolve<EntitiesManager>(),
            resolver.Resolve<ITerrainDumpingManager>(),
            resolver.Resolve<ShipsClearancePathabilityProvider>(),
            resolver.Resolve<ISimLoopEvents>(),
            resolver.Resolve<TerrainManager>(),
            resolver.Resolve<MineTowersManager>(),
            mixedMaterial,
            mixedMaterialContract,
            resolver.Resolve<Mafi.Core.Input.IInputScheduler>(),
            protosDb.GetOrThrow<Mafi.Core.Buildings.Cargo.Modules.CargoDepotModuleProto>(LandfillShipIds.Yard));
        LandfillShipUiPatches.TowersManager = resolver.Resolve<MineTowersManager>();
        Log.Info("LandfillShip: ready; select a landfill ship to configure its dispatch-tower dumping route");
    }

    public void MigrateJsonConfig(VersionSlim savedVersion, Dict<string, object> savedValues) {
    }

    public void Dispose() {
        m_manager?.Dispose();
        m_manager = null;
        m_harmony.UnpatchAll("LandfillShip");
    }
}

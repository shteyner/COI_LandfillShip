using System;
using System.Collections.Generic;
using System.Reflection;
using Mafi;
using Mafi.Core.Factory;
using Mafi.Core.Products;
using Mafi.Unity.Terrain;
using UnityEngine;

namespace LandfillShip;

/// <summary>
/// Renders the hold cargo surfaces with the game's own mixed loose-pile shader (the one dump trucks,
/// train cars and loose storages use): each member's terrain texture is blended by its share of the mix.
/// Wraps the internal Mafi.Unity.Terrain.MixedLoosePileGfx through reflection.
/// </summary>
internal sealed class LandfillShipCargoGfx {
    /// <summary>Set by <see cref="LandfillShipParticlesFactory"/>, which the game constructs through DI.</summary>
    internal static LooseProductMaterialManager MaterialManager;

    private static readonly Type s_gfxType = Type.GetType("Mafi.Unity.Terrain.MixedLoosePileGfx, Mafi.Unity");
    private static readonly ConstructorInfo s_ctor = s_gfxType?.GetConstructor(
        new[] { typeof(LooseProductMaterialManager), typeof(Renderer), typeof(LoosePileTextureParams), typeof(bool) });
    private static readonly MethodInfo s_prepare = s_gfxType?.GetMethod("PrepareForSlots", BindingFlags.Public | BindingFlags.Static);
    private static readonly MethodInfo s_showPrepared = s_gfxType?.GetMethod("ShowPrepared", BindingFlags.Public | BindingFlags.Instance);
    private static readonly MethodInfo s_render = s_gfxType?.GetMethod("Render", BindingFlags.Public | BindingFlags.Instance);
    private static bool s_reportedMissing;

    private readonly object[] m_gfx;
    private readonly object[] m_showArgs = new object[3];
    private int m_appliedVersion = -1;

    private LandfillShipCargoGfx(object[] gfx) {
        m_gfx = gfx;
    }

    /// <summary>Creates one pile renderer per cargo stage; null if the game API is unavailable.</summary>
    internal static LandfillShipCargoGfx TryCreate(Transform[] stages) {
        if (MaterialManager == null || s_ctor == null || s_prepare == null || s_showPrepared == null || s_render == null) {
            if (!s_reportedMissing) {
                s_reportedMissing = true;
                Log.Warning($"LandfillShip: mixed pile renderer unavailable (manager={(MaterialManager != null)}, " +
                    $"type={(s_gfxType != null)}, ctor={(s_ctor != null)}); cargo keeps the static texture");
            }
            return null;
        }
        var gfx = new object[stages.Length];
        for (int i = 0; i < stages.Length; i++) {
            Renderer renderer = stages[i].GetComponent<Renderer>();
            // Mesh UVs are authored at the vanilla pile density (14 m per texture tile).
            gfx[i] = s_ctor.Invoke(new object[] { MaterialManager, renderer, LoosePileTextureParams.Default, false });
        }
        return new LandfillShipCargoGfx(gfx);
    }

    /// <summary>Pushes a new composition to every stage when the simulation published a newer one.</summary>
    internal void Apply(LandfillShipJobProvider.CargoComposition composition) {
        if (composition == null || composition.Count == 0 || composition.Version == m_appliedVersion) {
            return;
        }
        m_appliedVersion = composition.Version;
        var members = new KeyValuePair<ProductSlimId, Quantity>[Math.Max(composition.Members.Length, 1)];
        Array.Copy(composition.Members, members, composition.Count);
        int count = (int)s_prepare.Invoke(null, new object[] { members, composition.Count });
        m_showArgs[0] = composition.PileProduct;
        m_showArgs[1] = members;
        m_showArgs[2] = count;
        for (int i = 0; i < m_gfx.Length; i++) {
            s_showPrepared.Invoke(m_gfx[i], m_showArgs);
        }
    }

    internal void Render(int stage) {
        if (stage >= 0 && stage < m_gfx.Length) {
            s_render.Invoke(m_gfx[stage], null);
        }
    }
}

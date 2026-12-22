using System;
using System.Collections.Generic;
using Atlantis.Gameplay;

namespace Atlantis.Engine;

// Single level in a Renderer-native MeshLodGroup chain (Spec 0283 R5 / ADR 0320 D4).
public readonly record struct MeshLodLevelDesc(AssetGuid MeshGuid, float MinScreenHeight);

// Value-typed descriptor registering up to 4 screen-coverage LOD levels for a base LOD0 mesh.
public readonly record struct MeshLodGroupDesc(
    AssetGuid BaseMeshGuid,
    MeshLodLevelDesc Level0,
    MeshLodLevelDesc? Level1 = null,
    MeshLodLevelDesc? Level2 = null,
    MeshLodLevelDesc? Level3 = null,
    uint ShadowLodBias = 0u,
    float Hysteresis = 0.02f,
    float CullScreenHeight = 0.0f,
    float BoundingRadiusOverride = 0.0f)
{
    public uint LevelCount =>
        Level1 is null ? 1u :
        Level2 is null ? 2u :
        Level3 is null ? 3u : 4u;

    public static MeshLodGroupDesc Create(
        AssetGuid lod0Mesh,
        float lod0MinScreenHeight,
        AssetGuid lod1Mesh,
        float lod1MinScreenHeight,
        AssetGuid? lod2Mesh = null,
        float lod2MinScreenHeight = 0.0f,
        AssetGuid? lod3Mesh = null,
        float lod3MinScreenHeight = 0.0f,
        uint shadowLodBias = 0u,
        float hysteresis = 0.02f,
        float cullScreenHeight = 0.0f,
        float boundingRadiusOverride = 0.0f) =>
        new(
            BaseMeshGuid: lod0Mesh,
            Level0: new MeshLodLevelDesc(lod0Mesh, lod0MinScreenHeight),
            Level1: new MeshLodLevelDesc(lod1Mesh, lod1MinScreenHeight),
            Level2: lod2Mesh.HasValue ? new MeshLodLevelDesc(lod2Mesh.Value, lod2MinScreenHeight) : null,
            Level3: lod2Mesh.HasValue && lod3Mesh.HasValue ? new MeshLodLevelDesc(lod3Mesh.Value, lod3MinScreenHeight) : null,
            ShadowLodBias: shadowLodBias,
            Hysteresis: hysteresis,
            CullScreenHeight: cullScreenHeight,
            BoundingRadiusOverride: boundingRadiusOverride);
}

// Per-frame Renderer LOD selection diagnostics (zero managed allocations on query).
public readonly record struct LodStats(
    uint RegisteredGroups,
    uint Lod0Drawn,
    uint Lod1Drawn,
    uint Lod2Drawn,
    uint Lod3Drawn,
    uint PrimaryLodCulled,
    float GlobalLodBias,
    int ForcedLod)
{
    public static readonly LodStats Empty = new(0u, 0u, 0u, 0u, 0u, 0u, 0.0f, -1);
    public uint TotalLodDrawn => Lod0Drawn + Lod1Drawn + Lod2Drawn + Lod3Drawn;
}

// Renderer-native MeshLodGroup registration & telemetry surface exposed on IGameContext.Lod (Spec 0283 R5).
public interface ILodView
{
    int MaxLevels => 4;
    bool RegisterMeshGroup(in MeshLodGroupDesc group);
    bool UnregisterMeshGroup(AssetGuid baseMeshGuid);
    void SetGlobalBias(float lodBias, int forcedLod = -1);
    LodStats GetStats();
}

public sealed class EmptyLodView : ILodView
{
    public static readonly EmptyLodView Instance = new();
    private EmptyLodView() { }

    public bool RegisterMeshGroup(in MeshLodGroupDesc group) => false;
    public bool UnregisterMeshGroup(AssetGuid baseMeshGuid) => false;
    public void SetGlobalBias(float lodBias, int forcedLod = -1) { }
    public LodStats GetStats() => LodStats.Empty;
}

// Pure-managed deterministic recorder for ReplayRunner and headless unit tests (Spec 0283 R5).
public sealed class HeadlessLodView : ILodView
{
    private readonly Dictionary<AssetGuid, MeshLodGroupDesc> _groups = new();
    private float _globalLodBias;
    private int _forcedLod = -1;

    public IReadOnlyDictionary<AssetGuid, MeshLodGroupDesc> RegisteredGroups => _groups;
    public float GlobalLodBias => _globalLodBias;
    public int ForcedLod => _forcedLod;

    public bool RegisterMeshGroup(in MeshLodGroupDesc group)
    {
        if (group.BaseMeshGuid.IsNil || group.Level0.MeshGuid.IsNil) return false;
        if (group.ShadowLodBias >= 4u) return false;
        if (!float.IsFinite(group.Hysteresis) || group.Hysteresis < 0.0f || group.Hysteresis > 0.5f) return false;
        if (!float.IsFinite(group.CullScreenHeight) || group.CullScreenHeight < 0.0f) return false;
        if (!float.IsFinite(group.BoundingRadiusOverride) || group.BoundingRadiusOverride < 0.0f) return false;
        if (!float.IsFinite(group.Level0.MinScreenHeight) || group.Level0.MinScreenHeight < 0.0f) return false;

        float prev = group.Level0.MinScreenHeight;
        if (group.Level1 is { } l1)
        {
            if (l1.MeshGuid.IsNil || !float.IsFinite(l1.MinScreenHeight) || l1.MinScreenHeight < 0.0f || l1.MinScreenHeight > prev)
                return false;
            prev = l1.MinScreenHeight;
            if (group.Level2 is { } l2)
            {
                if (l2.MeshGuid.IsNil || !float.IsFinite(l2.MinScreenHeight) || l2.MinScreenHeight < 0.0f || l2.MinScreenHeight > prev)
                    return false;
                prev = l2.MinScreenHeight;
                if (group.Level3 is { } l3)
                {
                    if (l3.MeshGuid.IsNil || !float.IsFinite(l3.MinScreenHeight) || l3.MinScreenHeight < 0.0f || l3.MinScreenHeight > prev)
                        return false;
                }
            }
            else if (group.Level3 is not null)
            {
                return false;
            }
        }
        else if (group.Level2 is not null || group.Level3 is not null)
        {
            return false;
        }

        _groups[group.BaseMeshGuid] = group;
        return true;
    }

    public bool UnregisterMeshGroup(AssetGuid baseMeshGuid) => !baseMeshGuid.IsNil && _groups.Remove(baseMeshGuid);

    public void SetGlobalBias(float lodBias, int forcedLod = -1)
    {
        if (!float.IsFinite(lodBias) || lodBias < -8.0f || lodBias > 8.0f)
            throw new ArgumentOutOfRangeException(nameof(lodBias), "lodBias must be finite and within [-8, 8].");
        if (forcedLod < -1 || forcedLod >= 4)
            throw new ArgumentOutOfRangeException(nameof(forcedLod), "forcedLod must be in [-1, 3].");
        _globalLodBias = lodBias;
        _forcedLod = forcedLod;
    }

    public LodStats GetStats() => new((uint)_groups.Count, 0u, 0u, 0u, 0u, 0u, _globalLodBias, _forcedLod);

    public void Clear() => _groups.Clear();
}

using System;
using System.Collections.Generic;
using System.Numerics;
using Atlantis.Gameplay;

namespace Atlantis.Engine;

// Global per-frame vegetation wind state (Spec 0289 R3, R5 / ADR 0326 D3).
public readonly record struct GlobalWind(
    Vector2 DirectionXZ,
    float Strength = 0.0f,
    float TimeSeconds = 0.0f,
    float GustFrequency = 1.2f,
    float GustSpatialScale = 0.25f,
    float FlutterStrength = 0.15f,
    float HeightScale = 1.0f)
{
    public static readonly GlobalWind Calm = new(new Vector2(1.0f, 0.0f), 0.0f);
}

// AssetGuid-keyed vegetation wind profile inherited across MeshLodGroup LOD levels (Spec 0289 R3, R5).
public readonly record struct MeshWindProfile(
    AssetGuid BaseMeshGuid,
    float Amplitude,
    float HeightAnchor = 0.0f,
    float FrequencyScale = 1.0f);

// Vegetation wind control surface exposed on IGameContext.Wind (Spec 0289 R5).
public interface IWindView
{
    void SetGlobal(in GlobalWind wind);
    bool RegisterMeshProfile(in MeshWindProfile profile);
    bool UnregisterMeshProfile(AssetGuid baseMeshGuid);
}

public sealed class EmptyWindView : IWindView
{
    public static readonly EmptyWindView Instance = new();
    private EmptyWindView() { }

    public void SetGlobal(in GlobalWind wind) { }
    public bool RegisterMeshProfile(in MeshWindProfile profile) => false;
    public bool UnregisterMeshProfile(AssetGuid baseMeshGuid) => false;
}

// Pure-managed deterministic recorder for ReplayRunner and headless unit tests (Spec 0289 R5).
public sealed class HeadlessWindView : IWindView
{
    private readonly Dictionary<AssetGuid, MeshWindProfile> _profiles = new();
    private GlobalWind _globalWind = GlobalWind.Calm;

    public GlobalWind CurrentGlobalWind => _globalWind;
    public IReadOnlyDictionary<AssetGuid, MeshWindProfile> RegisteredProfiles => _profiles;

    public void SetGlobal(in GlobalWind wind)
    {
        if (!float.IsFinite(wind.DirectionXZ.X) || !float.IsFinite(wind.DirectionXZ.Y) ||
            !float.IsFinite(wind.Strength) || wind.Strength < 0.0f ||
            !float.IsFinite(wind.TimeSeconds) ||
            !float.IsFinite(wind.GustFrequency) || wind.GustFrequency < 0.0f ||
            !float.IsFinite(wind.GustSpatialScale) || wind.GustSpatialScale < 0.0f ||
            !float.IsFinite(wind.FlutterStrength) || wind.FlutterStrength < 0.0f ||
            !float.IsFinite(wind.HeightScale) || wind.HeightScale <= 0.0f)
        {
            throw new ArgumentOutOfRangeException(nameof(wind), "Invalid GlobalWind parameters.");
        }
        if (wind.Strength > 0.0f && wind.DirectionXZ.LengthSquared() <= 1e-8f)
        {
            throw new ArgumentOutOfRangeException(nameof(wind), "Active wind requires a non-zero DirectionXZ.");
        }
        _globalWind = wind;
    }

    public bool RegisterMeshProfile(in MeshWindProfile profile)
    {
        if (profile.BaseMeshGuid.IsNil) return false;
        if (!float.IsFinite(profile.Amplitude) || profile.Amplitude < 0.0f) return false;
        if (!float.IsFinite(profile.HeightAnchor)) return false;
        if (!float.IsFinite(profile.FrequencyScale) || profile.FrequencyScale <= 0.0f) return false;
        _profiles[profile.BaseMeshGuid] = profile;
        return true;
    }

    public bool UnregisterMeshProfile(AssetGuid baseMeshGuid) => !baseMeshGuid.IsNil && _profiles.Remove(baseMeshGuid);

    public void Clear()
    {
        _globalWind = GlobalWind.Calm;
        _profiles.Clear();
    }
}

using System;
using System.Collections.Generic;
using Atlantis.Gameplay;

namespace Atlantis.Engine;

public enum AssetLoadKind : byte
{
    Mesh = 0,
    Material = 1,
    Scene = 2,
}

public enum AssetLoadStatus : byte
{
    Invalid = 0,
    Pending = 1,
    Loading = 2,
    Ready = 3,
    Failed = 4,
    Cancelled = 5,
    Released = 6,
}

public readonly record struct AssetLoadHandle(ulong Id, AssetGuid AssetGuid, AssetLoadKind Kind)
{
    public bool IsValid => Id != 0UL && !AssetGuid.IsNil;
}

// Asynchronous background asset loader exposed on IGameContext.Assets (Spec 0232 R2).
public interface IAssetLoader
{
    AssetLoadHandle LoadMeshAsync(AssetGuid meshGuid, bool cancelOnSceneSwitch = true);
    AssetLoadHandle LoadMaterialAsync(AssetGuid materialGuid, bool cancelOnSceneSwitch = true);
    AssetLoadHandle PreloadSceneAsync(AssetGuid sceneGuid);
    AssetLoadStatus GetStatus(AssetLoadHandle handle);
    bool Cancel(AssetLoadHandle handle);
    bool Release(AssetLoadHandle handle);
    bool IsResident(AssetGuid assetGuid, AssetLoadKind kind);
    int Pump(int maxCommits = 4);
}

// Default no-op asset loader for custom IGameContext mocks (Spec 0232 R2).
public sealed class EmptyAssetLoader : IAssetLoader
{
    public static readonly EmptyAssetLoader Instance = new();
    private EmptyAssetLoader() { }

    public AssetLoadHandle LoadMeshAsync(AssetGuid meshGuid, bool cancelOnSceneSwitch = true) => default;
    public AssetLoadHandle LoadMaterialAsync(AssetGuid materialGuid, bool cancelOnSceneSwitch = true) => default;
    public AssetLoadHandle PreloadSceneAsync(AssetGuid sceneGuid) => default;
    public AssetLoadStatus GetStatus(AssetLoadHandle handle) => AssetLoadStatus.Invalid;
    public bool Cancel(AssetLoadHandle handle) => false;
    public bool Release(AssetLoadHandle handle) => false;
    public bool IsResident(AssetGuid assetGuid, AssetLoadKind kind) => false;
    public int Pump(int maxCommits = 4) => 0;
}

// Deterministic tick-driven asset loader for ReplayRunner and headless unit tests (Spec 0232 R2).
public sealed class HeadlessAssetLoader : IAssetLoader
{
    private sealed class RequestEntry
    {
        public ulong Id;
        public AssetGuid Guid;
        public AssetLoadKind Kind;
        public bool CancelOnSceneSwitch;
        public AssetLoadStatus Status;
        public int RemainingTicks;
        public bool WillFail;
    }

    private Dictionary<(AssetGuid, AssetLoadKind), int>? _registeredDelays;
    private HashSet<(AssetGuid, AssetLoadKind)>? _failingAssets;
    private Dictionary<(AssetGuid, AssetLoadKind), int>? _pinCounts;
    private Dictionary<ulong, RequestEntry>? _requests;
    private List<RequestEntry>? _inFlight;
    private readonly bool _requireRegistration;
    private readonly int _defaultDelayTicks;
    private ulong _nextId = 1UL;

    public HeadlessAssetLoader(int defaultDelayTicks = 1, bool requireRegistration = false)
    {
        if (defaultDelayTicks < 0) throw new ArgumentOutOfRangeException(nameof(defaultDelayTicks));
        _defaultDelayTicks = defaultDelayTicks;
        _requireRegistration = requireRegistration;
    }

    public void RegisterAsset(AssetGuid guid, AssetLoadKind kind, int delayTicks = -1, bool shouldFail = false)
    {
        if (guid.IsNil) throw new ArgumentException("Asset GUID must not be nil.", nameof(guid));
        var key = (guid, kind);
        (_registeredDelays ??= new())[key] = delayTicks >= 0 ? delayTicks : _defaultDelayTicks;
        if (shouldFail) (_failingAssets ??= new()).Add(key);
        else _failingAssets?.Remove(key);
    }

    public AssetLoadHandle LoadMeshAsync(AssetGuid meshGuid, bool cancelOnSceneSwitch = true) =>
        Enqueue(meshGuid, AssetLoadKind.Mesh, cancelOnSceneSwitch);

    public AssetLoadHandle LoadMaterialAsync(AssetGuid materialGuid, bool cancelOnSceneSwitch = true) =>
        Enqueue(materialGuid, AssetLoadKind.Material, cancelOnSceneSwitch);

    public AssetLoadHandle PreloadSceneAsync(AssetGuid sceneGuid) =>
        Enqueue(sceneGuid, AssetLoadKind.Scene, cancelOnSceneSwitch: false);

    public AssetLoadStatus GetStatus(AssetLoadHandle handle) =>
        handle.Id != 0UL && _requests is not null && _requests.TryGetValue(handle.Id, out RequestEntry? rec)
            ? rec.Status : AssetLoadStatus.Invalid;

    public bool Cancel(AssetLoadHandle handle)
    {
        if (handle.Id == 0UL || _requests is null || !_requests.TryGetValue(handle.Id, out RequestEntry? rec)) return false;
        if (rec.Status != AssetLoadStatus.Pending && rec.Status != AssetLoadStatus.Loading) return false;
        rec.Status = AssetLoadStatus.Cancelled;
        return true;
    }

    public bool Release(AssetLoadHandle handle)
    {
        if (handle.Id == 0UL || _requests is null || !_requests.TryGetValue(handle.Id, out RequestEntry? rec)) return false;
        if (rec.Status == AssetLoadStatus.Released) return false;
        if (rec.Status == AssetLoadStatus.Ready && _pinCounts is not null)
        {
            var key = (rec.Guid, rec.Kind);
            if (_pinCounts.TryGetValue(key, out int pins))
            {
                if (pins <= 1) _pinCounts.Remove(key);
                else _pinCounts[key] = pins - 1;
            }
        }
        rec.Status = AssetLoadStatus.Released;
        return true;
    }

    public bool IsResident(AssetGuid assetGuid, AssetLoadKind kind) =>
        !assetGuid.IsNil && _pinCounts is not null && _pinCounts.TryGetValue((assetGuid, kind), out int pins) && pins > 0;

    public int Pump(int maxCommits = 4)
    {
        if (_inFlight is null || _inFlight.Count == 0) return 0;
        int limit = maxCommits <= 0 ? int.MaxValue : maxCommits;
        int committed = 0;
        int write = 0;
        for (int i = 0; i < _inFlight.Count; ++i)
        {
            RequestEntry rec = _inFlight[i];
            if (rec.Status != AssetLoadStatus.Pending && rec.Status != AssetLoadStatus.Loading) continue;
            if (rec.RemainingTicks > 0)
            {
                rec.RemainingTicks--;
                if (rec.RemainingTicks > 0)
                {
                    rec.Status = AssetLoadStatus.Loading;
                    _inFlight[write++] = rec;
                    continue;
                }
            }
            if (committed >= limit)
            {
                rec.Status = AssetLoadStatus.Loading;
                _inFlight[write++] = rec;
                continue;
            }
            if (rec.WillFail)
            {
                rec.Status = AssetLoadStatus.Failed;
            }
            else
            {
                rec.Status = AssetLoadStatus.Ready;
                var key = (rec.Guid, rec.Kind);
                var pins = _pinCounts ??= new();
                pins.TryGetValue(key, out int cur);
                pins[key] = cur + 1;
                committed++;
            }
        }
        if (write < _inFlight.Count) _inFlight.RemoveRange(write, _inFlight.Count - write);
        return committed;
    }

    internal void OnSceneTransitionCommitted()
    {
        if (_inFlight is not null)
        {
            for (int i = 0; i < _inFlight.Count; ++i)
            {
                RequestEntry rec = _inFlight[i];
                if (rec.CancelOnSceneSwitch &&
                    (rec.Status == AssetLoadStatus.Pending || rec.Status == AssetLoadStatus.Loading))
                {
                    rec.Status = AssetLoadStatus.Cancelled;
                }
            }
        }
        if (_requests is not null)
        {
            foreach (RequestEntry rec in _requests.Values)
            {
                if (rec.CancelOnSceneSwitch && rec.Status == AssetLoadStatus.Ready)
                {
                    var key = (rec.Guid, rec.Kind);
                    if (_pinCounts is not null && _pinCounts.TryGetValue(key, out int pins))
                    {
                        if (pins <= 1) _pinCounts.Remove(key);
                        else _pinCounts[key] = pins - 1;
                    }
                    rec.Status = AssetLoadStatus.Released;
                }
            }
        }
    }

    private AssetLoadHandle Enqueue(AssetGuid guid, AssetLoadKind kind, bool cancelOnSceneSwitch)
    {
        if (guid.IsNil) throw new ArgumentException("Asset GUID must not be nil.", nameof(guid));
        ulong id = _nextId++;
        var key = (guid, kind);
        var requests = _requests ??= new();

        if (_pinCounts is not null && _pinCounts.TryGetValue(key, out int pins) && pins > 0)
        {
            _pinCounts[key] = pins + 1;
            requests[id] = new RequestEntry
            {
                Id = id,
                Guid = guid,
                Kind = kind,
                CancelOnSceneSwitch = cancelOnSceneSwitch,
                Status = AssetLoadStatus.Ready,
            };
            return new AssetLoadHandle(id, guid, kind);
        }

        int delay = 0;
        bool registered = _registeredDelays is not null && _registeredDelays.TryGetValue(key, out delay);
        bool willFail = (_failingAssets is not null && _failingAssets.Contains(key)) || (_requireRegistration && !registered);
        int ticks = registered ? delay : _defaultDelayTicks;

        var entry = new RequestEntry
        {
            Id = id,
            Guid = guid,
            Kind = kind,
            CancelOnSceneSwitch = cancelOnSceneSwitch,
            Status = AssetLoadStatus.Pending,
            RemainingTicks = ticks,
            WillFail = willFail,
        };
        requests[id] = entry;
        (_inFlight ??= new(8)).Add(entry);
        return new AssetLoadHandle(id, guid, kind);
    }
}

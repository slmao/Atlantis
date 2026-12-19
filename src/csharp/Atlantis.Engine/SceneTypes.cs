using System;
using System.Collections.Generic;
using Atlantis.Gameplay;

namespace Atlantis.Engine;

public enum SceneTransitionKind : byte
{
    Initial = 0,
    Switch = 1,
    Reload = 2,
}

public readonly record struct SceneTransitionInfo(
    AssetGuid PreviousSceneGuid,
    AssetGuid CurrentSceneGuid,
    ulong Generation,
    SceneTransitionKind Kind);

// Scene lifecycle manager queuing safe frame-boundary catalog scene switches and clean restarts (Spec 0215 R4).
public interface ISceneManager
{
    AssetGuid CurrentSceneGuid { get; }
    ulong SceneGeneration { get; }
    bool HasPendingTransition { get; }
    bool HasScene(AssetGuid sceneGuid);
    void LoadScene(AssetGuid sceneGuid);
    void ReloadCurrentScene();
}

// Pure-managed scene manager for headless ReplayRunner and unit tests (Spec 0215 R4).
public sealed class HeadlessSceneManager : ISceneManager
{
    private readonly HashSet<AssetGuid> _knownScenes = new();
    private readonly Action<SceneTransitionInfo>? _onApplyTransition;
    private AssetGuid? _pendingSceneGuid;
    private SceneTransitionKind _pendingKind;

    public HeadlessSceneManager(
        AssetGuid initialSceneGuid,
        IEnumerable<AssetGuid>? additionalScenes = null,
        Action<SceneTransitionInfo>? onApplyTransition = null)
    {
        if (initialSceneGuid.IsNil) throw new ArgumentException("initialSceneGuid must be non-nil.", nameof(initialSceneGuid));
        CurrentSceneGuid = initialSceneGuid;
        _knownScenes.Add(initialSceneGuid);
        if (additionalScenes is not null)
        {
            foreach (AssetGuid guid in additionalScenes)
            {
                if (!guid.IsNil) _knownScenes.Add(guid);
            }
        }
        _onApplyTransition = onApplyTransition;
    }

    public AssetGuid CurrentSceneGuid { get; private set; }
    public ulong SceneGeneration { get; private set; }
    public bool HasPendingTransition => _pendingSceneGuid.HasValue;

    public bool HasScene(AssetGuid sceneGuid) => !sceneGuid.IsNil && _knownScenes.Contains(sceneGuid);

    public void LoadScene(AssetGuid sceneGuid)
    {
        if (sceneGuid.IsNil || !_knownScenes.Contains(sceneGuid))
            throw new ArgumentException($"Scene '{sceneGuid}' is not registered in the headless scene catalog.", nameof(sceneGuid));
        _pendingSceneGuid = sceneGuid;
        _pendingKind = sceneGuid == CurrentSceneGuid ? SceneTransitionKind.Reload : SceneTransitionKind.Switch;
    }

    public void ReloadCurrentScene()
    {
        _pendingSceneGuid = CurrentSceneGuid;
        _pendingKind = SceneTransitionKind.Reload;
    }

    internal bool TryApplyPendingTransition(out SceneTransitionInfo info)
    {
        if (!_pendingSceneGuid.HasValue)
        {
            info = default;
            return false;
        }
        AssetGuid prev = CurrentSceneGuid;
        AssetGuid next = _pendingSceneGuid.Value;
        SceneTransitionKind kind = _pendingKind;
        _pendingSceneGuid = null;

        CurrentSceneGuid = next;
        SceneGeneration++;
        info = new SceneTransitionInfo(prev, next, SceneGeneration, kind);
        _onApplyTransition?.Invoke(info);
        return true;
    }
}

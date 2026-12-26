using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using Atlantis.Editor.Model;
using Atlantis.Editor.Model.VfxEditor;
using Atlantis.Gameplay;
using Atlantis.Vfx.Authoring;

namespace Atlantis.Editor;

// Scene Editor <-> VFX Studio co-editing bridge: project VFX asset index, jump-to-Studio,
// live in-memory draft hot-reload into Main Scene Viewport overlay, and Vulkan preview launcher (Spec 0314 R3).
public sealed partial class MainWindow
{
    private readonly ToggleButton _vfxPreviewToggle = new()
    {
        Content = "VFX Preview",
        IsChecked = true,
        IsVisible = false,
        Focusable = false,
    };

    private VfxProjectAssetIndex? _vfxProjectIndex;
    private readonly Dictionary<string, (DateTime WriteUtc, VfxEffectDocument Doc)> _vfxSceneDiskCache =
        new(StringComparer.OrdinalIgnoreCase);
    private DispatcherTimer? _vfxPreviewTimer;
    private bool _vfxWorkspaceSubscribed;
    private bool _vfxPreviewPlaying;
    private int _vfxPreviewTick;
    private Action? _refreshProjectVfxAssetsUi;

    private VfxProjectAssetIndex? EnsureVfxProjectIndex(bool forceRescan = false)
    {
        if (!HasStandaloneProject || _options.ProjectManifest is not { } manifest)
        {
            _vfxProjectIndex = null;
            return null;
        }
        if (forceRescan || _vfxProjectIndex is null ||
            !string.Equals(_vfxProjectIndex.ProjectRoot, manifest.ProjectRoot, StringComparison.OrdinalIgnoreCase))
        {
            _vfxSceneDiskCache.Clear();
            _vfxProjectIndex = VfxProjectAssetIndex.Scan(manifest.ProjectRoot, manifest.CatalogSourcePath);
            _refreshProjectVfxAssetsUi?.Invoke();
        }
        return _vfxProjectIndex;
    }

    private void ConfigureVfxPreviewToggle()
    {
        _vfxPreviewToggle.Classes.Add("workspace-command");
        _vfxPreviewToggle.IsVisible = HasStandaloneProject;
        AutomationProperties.SetName(_vfxPreviewToggle, "Toggle Scene VFX Preview");
        ToolTip.SetTip(_vfxPreviewToggle, "Toggle live Scene Viewport preview for attached VfxEmitter components");
        _vfxPreviewToggle.IsCheckedChanged += (_, _) =>
        {
            if (_vfxPreviewToggle.IsChecked == true)
            {
                _vfxPreviewPlaying = true;
                EnsureVfxPreviewTimerRunning();
                PushSceneVfxPreviewToWorker();
            }
            else
            {
                _vfxPreviewPlaying = false;
                _vfxPreviewTimer?.Stop();
                _worker?.SetSceneVfxPreview(null, 0, showParticles: false);
            }
        };
    }

    private void EnsureVfxWorkspaceSubscribed()
    {
        _vfxWorkspace ??= new VfxEditorWorkspaceModel();
        if (HasStandaloneProject && _options.ProjectManifest is { } manifest)
        {
            if (_vfxWorkspace.LoopbackServer is null)
            {
                _vfxWorkspace.StartLoopbackServer(
                    manifest.ProjectRoot,
                    Path.Combine(manifest.ProjectRoot, ".atlantis", "vfx-session.json"));
            }
            if (File.Exists(manifest.CatalogSourcePath) && _vfxWorkspace.CatalogMeshes.Count == 0)
            {
                _vfxWorkspace.LoadCatalogMeshes(manifest.CatalogSourcePath);
            }
        }
        if (_vfxWorkspaceSubscribed) return;
        _vfxWorkspaceSubscribed = true;
        _vfxWorkspace.StateChanged += OnSharedVfxWorkspaceChanged;
        _vfxWorkspace.DocumentSaved += OnSharedVfxDocumentSaved;
    }

    private void OnSharedVfxWorkspaceChanged()
    {
        if (_shuttingDown || !HasStandaloneProject) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_shuttingDown) return;
            if (_vfxPreviewToggle.IsChecked == true)
                PushSceneVfxPreviewToWorker();
        });
    }

    private void OnSharedVfxDocumentSaved(string savedPath)
    {
        if (_shuttingDown || !HasStandaloneProject) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_shuttingDown) return;
            EnsureVfxProjectIndex(forceRescan: true);
            if (_inspectorShown is { } shown && _selection.Nodes.Count == 1 && _selection.Node == shown.Subject)
                BuildInspector(shown);
            if (_vfxPreviewToggle.IsChecked == true)
                PushSceneVfxPreviewToWorker();
        });
    }

    private void OpenVfxAssetInStudio(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            _editLine.Text = $"VFX source file not found: '{filePath}'.";
            return;
        }
        EnsureVfxWorkspaceSubscribed();
        string? catalogPath = _options.ProjectManifest?.CatalogSourcePath;
        VfxEffectDocument doc = _vfxWorkspace!.OpenOrActivateProjectFile(filePath, catalogPath);
        OpenVfxEditorWindow();
        _editLine.Text = $"Opened VFX '{doc.Id}' in VFX Studio (live Scene Viewport sync active).";
        if (_vfxPreviewToggle.IsChecked == true)
            PushSceneVfxPreviewToWorker();
    }

    private void ToggleSceneVfxPreviewFromInspector()
    {
        _vfxPreviewToggle.IsChecked = !(_vfxPreviewToggle.IsChecked == true);
        if (_inspectorShown is { } shown && _selection.Nodes.Count == 1 && _selection.Node == shown.Subject)
            BuildInspector(shown);
    }

    private void ReplaySceneVfxPreviewFromInspector()
    {
        _vfxPreviewTick = 0;
        _vfxPreviewPlaying = true;
        if (_vfxPreviewToggle.IsChecked != true)
            _vfxPreviewToggle.IsChecked = true;
        EnsureVfxPreviewTimerRunning();
        PushSceneVfxPreviewToWorker();
        _editLine.Text = "Replayed scene VFX preview from tick 0.";
    }

    private void LaunchVfxVulkanPreviewFromInspector(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            _editLine.Text = "Select a valid project VFX asset before launching Vulkan Preview.";
            return;
        }
        try
        {
            VfxEffectDocument? doc = ResolveSceneVfxDocumentForPath(filePath, out _);
            if (doc is null)
            {
                _editLine.Text = $"Could not load '{filePath}' for Vulkan Preview.";
                return;
            }
            string outDir = Path.Combine(Path.GetTempPath(), "atlantis_vfx_scene_preview");
            string? projectRoot = _options.ProjectManifest?.ProjectRoot;
            string? catalogPath = _options.ProjectManifest?.CatalogSourcePath;
            (bool ok, string? avfxPath, string message) = VfxRuntimePreviewLauncher.WriteHotReloadAvfx(
                doc, outDir, projectRoot: projectRoot, catalogPath: catalogPath);
            if (!ok || string.IsNullOrWhiteSpace(avfxPath))
            {
                _editLine.Text = "Vulkan Preview compile failed: " + message;
                return;
            }
            _editLine.Text = $"Compiled '{doc.Id}' hot-reload preview artifact -> {Path.GetFileName(avfxPath)}.";
            OpenVfxAssetInStudio(filePath);
        }
        catch (Exception ex)
        {
            _editLine.Text = "Vulkan Preview failed: " + ex.Message;
        }
    }

    private bool IsVfxEffectOpenAsLiveDraft(AssetGuid effectGuid)
    {
        if (effectGuid.IsNil || _vfxWorkspace is null) return false;
        VfxProjectAssetIndex? index = EnsureVfxProjectIndex();
        VfxProjectAssetEntry? entry = null;
        index?.TryFindByGuid(effectGuid, out entry);
        if (entry is not null && _vfxWorkspace.TryGetOpenDocument(entry.DocumentId, entry.FullPath, out _, out _))
            return true;
        foreach (string openId in _vfxWorkspace.OpenDocumentIds)
        {
            if (_vfxWorkspace.TryGetOpenDocument(openId, null, out VfxEffectDocument? openDoc, out _) &&
                openDoc is not null && !string.IsNullOrWhiteSpace(openDoc.Id) &&
                VfxProjectAssetIndex.DeriveEffectGuid(openDoc.Id) == effectGuid)
            {
                return true;
            }
        }
        return false;
    }

    private void EnsureVfxPreviewTimerRunning()
    {
        if (_shuttingDown || !HasStandaloneProject || PlaytestActive) return;
        if (_vfxPreviewTimer is null)
        {
            _vfxPreviewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
            _vfxPreviewTimer.Tick += (_, _) =>
            {
                if (_shuttingDown || PlaytestActive || _vfxPreviewToggle.IsChecked != true || !_vfxPreviewPlaying)
                {
                    _vfxPreviewTimer?.Stop();
                    return;
                }
                _vfxPreviewTick = (_vfxPreviewTick + 2) % 3600;
                PushSceneVfxPreviewToWorker();
            };
        }
        if (!_vfxPreviewTimer.IsEnabled)
            _vfxPreviewTimer.Start();
    }

    private void SyncSceneVfxPreviewAfterComponentsChanged()
    {
        if (!HasStandaloneProject || _shuttingDown) return;
        if (PlaytestActive || _vfxPreviewToggle.IsChecked != true)
        {
            _vfxPreviewTimer?.Stop();
            _worker?.SetSceneVfxPreview(null, 0, showParticles: false);
            return;
        }

        IReadOnlyList<SceneVfxResolvedEmitter> snapshot = BuildSceneVfxEmitterSnapshots();
        if (snapshot.Count == 0)
        {
            _vfxPreviewPlaying = false;
            _vfxPreviewTimer?.Stop();
            _worker?.SetSceneVfxPreview(null, 0, showParticles: false);
            return;
        }

        _vfxPreviewPlaying = true;
        EnsureVfxPreviewTimerRunning();
        _worker?.SetSceneVfxPreview(snapshot, _vfxPreviewTick, showParticles: true);
    }

    private void PushSceneVfxPreviewToWorker()
    {
        if (_shuttingDown || _worker is null || !HasStandaloneProject || PlaytestActive || _vfxPreviewToggle.IsChecked != true)
        {
            _worker?.SetSceneVfxPreview(null, 0, showParticles: false);
            return;
        }
        IReadOnlyList<SceneVfxResolvedEmitter> snapshot = BuildSceneVfxEmitterSnapshots();
        if (snapshot.Count == 0)
        {
            _vfxPreviewTimer?.Stop();
            _worker.SetSceneVfxPreview(null, 0, showParticles: false);
            return;
        }
        _worker.SetSceneVfxPreview(snapshot, _vfxPreviewTick, showParticles: true);
    }

    private void ClearSceneVfxPreview()
    {
        _vfxPreviewPlaying = false;
        _vfxPreviewTimer?.Stop();
        _worker?.SetSceneVfxPreview(null, 0, showParticles: false);
    }

    private IReadOnlyList<SceneVfxResolvedEmitter> BuildSceneVfxEmitterSnapshots()
    {
        if (_gameplayComponentsSession is not { } session || session.ReadOnlyError)
            return Array.Empty<SceneVfxResolvedEmitter>();

        VfxProjectAssetIndex? index = EnsureVfxProjectIndex();
        var list = new List<SceneVfxResolvedEmitter>();
        foreach (var kv in session.CurrentDocument.Entities)
        {
            foreach (GameplayComponentData comp in kv.Value)
            {
                if (!string.Equals(comp.TypeName, GameplaySchemaInspectorModel.BuiltInVfxEmitterTypeName, StringComparison.Ordinal))
                    continue;

                bool enabled = !comp.Fields.TryGetValue("Enabled", out GameplayFieldValue enV) || enV.UIntValue != 0UL;
                if (!enabled) continue;

                AssetGuid effectGuid = comp.Fields.TryGetValue("EffectAsset", out GameplayFieldValue egV) ? egV.AssetGuidValue : default;
                Vector3 localOffset = comp.Fields.TryGetValue("LocalOffset", out GameplayFieldValue loV)
                    ? new Vector3(loV.VectorValue.X, loV.VectorValue.Y, loV.VectorValue.Z)
                    : Vector3.Zero;
                float scale = comp.Fields.TryGetValue("Scale", out GameplayFieldValue scV) && double.IsFinite(scV.FloatValue) && scV.FloatValue > 0.0
                    ? (float)scV.FloatValue
                    : 1.0f;
                uint seed = comp.Fields.TryGetValue("Seed", out GameplayFieldValue sdV) ? (uint)sdV.UIntValue : 0u;
                bool loop = !comp.Fields.TryGetValue("Loop", out GameplayFieldValue lpV) || lpV.UIntValue != 0UL;
                bool followRot = comp.Fields.TryGetValue("FollowRotation", out GameplayFieldValue frV) && frV.UIntValue != 0UL;
                bool selected = _selection.Nodes.Contains(kv.Key);

                VfxEffectDocument? doc = ResolveSceneVfxDocument(effectGuid, index, out bool isLiveDraft);
                list.Add(new SceneVfxResolvedEmitter(
                    kv.Key,
                    effectGuid,
                    localOffset,
                    scale,
                    seed,
                    loop,
                    followRot,
                    enabled,
                    selected,
                    doc?.Clone(),
                    isLiveDraft));
            }
        }
        return list;
    }

    private VfxEffectDocument? ResolveSceneVfxDocument(AssetGuid effectGuid, VfxProjectAssetIndex? index, out bool isLiveDraft)
    {
        isLiveDraft = false;
        if (effectGuid.IsNil) return null;

        VfxProjectAssetEntry? entry = null;
        index?.TryFindByGuid(effectGuid, out entry);

        if (_vfxWorkspace is not null)
        {
            if (entry is not null && _vfxWorkspace.TryGetOpenDocument(entry.DocumentId, entry.FullPath, out VfxEffectDocument? openDoc, out _) && openDoc is not null)
            {
                isLiveDraft = true;
                return openDoc;
            }
            foreach (string openId in _vfxWorkspace.OpenDocumentIds)
            {
                if (_vfxWorkspace.TryGetOpenDocument(openId, null, out VfxEffectDocument? byId, out _) &&
                    byId is not null && !string.IsNullOrWhiteSpace(byId.Id) &&
                    VfxProjectAssetIndex.DeriveEffectGuid(byId.Id) == effectGuid)
                {
                    isLiveDraft = true;
                    return byId;
                }
            }
        }

        if (entry is null || !string.IsNullOrEmpty(entry.ParseError) || !File.Exists(entry.FullPath))
            return null;
        return ResolveSceneVfxDocumentForPath(entry.FullPath, out _);
    }

    private VfxEffectDocument? ResolveSceneVfxDocumentForPath(string fullPath, out bool isLiveDraft)
    {
        isLiveDraft = false;
        if (_vfxWorkspace is not null && _vfxWorkspace.TryGetOpenDocument(null, fullPath, out VfxEffectDocument? openDoc, out _) && openDoc is not null)
        {
            isLiveDraft = true;
            return openDoc;
        }
        try
        {
            DateTime mtime = File.GetLastWriteTimeUtc(fullPath);
            if (_vfxSceneDiskCache.TryGetValue(fullPath, out var cached) && cached.WriteUtc == mtime)
                return cached.Doc;
            VfxEffectDocument parsed = VfxEffectDocument.Deserialize(File.ReadAllText(fullPath, Encoding.UTF8));
            _vfxSceneDiskCache[fullPath] = (mtime, parsed);
            return parsed;
        }
        catch (Exception)
        {
            return null;
        }
    }
}

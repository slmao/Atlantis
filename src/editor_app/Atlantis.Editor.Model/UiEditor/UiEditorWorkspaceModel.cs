using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Atlantis.Ui.Authoring;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Animations;
using Atlantis.Ui.Core.Bindings;
using Atlantis.Ui.Core.Components;
using Atlantis.Ui.Core.Controllers;
using Atlantis.Ui.Core.Layout;
using Atlantis.Ui.Core.Runtime;
using Atlantis.Ui.Core.Text;

namespace Atlantis.Editor.Model.UiEditor;

public sealed record UiPreviewActionEntry(ulong Frame, string Action, string NodeId);

public enum UiAiAuthorizationMode : byte
{
    PreviewOnly = 0,
    SelectedTarget = 1,
    CurrentDocument = 2,
}

public sealed record UiOpenDocumentTab(
    string DocumentId,
    string DisplayName,
    string? BackingPath,
    ulong Revision,
    bool HasUnsavedChanges,
    bool IsActive);

public sealed record UiRequiredBindingCandidate(
    string BindingPort,
    UiBindingSemantic Semantic,
    IReadOnlyList<UiCatalogDataPort> CompatiblePorts,
    string? UniqueDefaultPort,
    string? DeclaredDefaultPort = null)
{
    public bool RequiresExplicitChoice => UniqueDefaultPort is null;
}

public enum UiOpenFileConflictKind : byte
{
    None = 0,
    DirtyProjectSwitch = 1,
    DuplicateDocumentId = 2,
}

public sealed record UiOpenFileImpact(
    UiOpenFileConflictKind ConflictKind,
    string? CandidateDocumentId,
    string? ExistingPath,
    int DirtyTabCount);

// Headless desktop UI editor workspace owning single-writer session, Core preview, snap drag, and Playtest state.
public sealed class UiEditorWorkspaceModel : IUiUndoTarget, IDisposable
{
    private sealed class TabState
    {
        public required string DocumentId { get; init; }
        public string? ProjectKey { get; set; }
        public string? BackingPath { get; set; }
        public ulong LastSavedRevision { get; set; }
        public string? SelectedNodeId { get; set; }
        public List<string> SelectedNodeIds { get; } = new();
        public ulong LastGoodRevision { get; set; }
    }

    private readonly UiAuthoringSession _session;
    private readonly UiDragSnapController _drag = new();
    private readonly UiFontRegistry _fonts;
    private readonly CombinedUndoRouter? _undoRouter;
    private readonly Dictionary<string, string> _mockData = new(StringComparer.Ordinal);
    private readonly List<UiPreviewActionEntry> _previewActions = new();
    private readonly List<UiDiagnostic> _diagnostics = new();
    private readonly UiDataContext _previewData = new();
    private readonly UiEditorTextureRegistry _textureRegistry = new();
    private readonly Dictionary<string, TabState> _tabs = new(StringComparer.Ordinal);
    private readonly List<string> _tabOrder = new();
    private readonly List<string> _selectedNodeIds = new();
    private string? _selectionAnchorId;
    private readonly UiReviewHandoffQueue _reviewQueue = new();
    private int _diagnosticCursor = -1;

    private UiProjectCatalog? _projectCatalog;
    private string? _loadedCatalogDir;
    private readonly List<string> _projectScreenFiles = new();
    private Action<Action>? _uiDispatcher;
    private UiAuthoringServer? _server;
    private string? _documentId;
    private UiDocument? _cachedDocument;
    private UiLockSet _cachedLocks = new();
    private ulong _revision;
    private ulong _lastSavedRevision;
    private UiInstance? _previewInstance;
    private UiBatchFrame? _lastGoodBatches;
    private ulong _lastGoodRevision;
    private string? _previewError;
    private ulong _previewFrame;
    private ulong _reqCounter;
    private UiEditorPlaytestSnapshot? _playtestSnapshot;
    private bool _disposed;

    public UiEditorWorkspaceModel(
        UiWidgetCatalog? catalog = null,
        UiPortCatalog? ports = null,
        UiFontRegistry? fonts = null,
        CombinedUndoRouter? undoRouter = null)
    {
        _session = new UiAuthoringSession((catalog ?? UiWidgetCatalog.Default).CloneWithExtensions(), ports);
        _fonts = fonts ?? new UiFontRegistry();
        _undoRouter = undoRouter;
    }

    public event Action? StateChanged;

    public UiAuthoringSession Session => _session;
    public UiReviewHandoffQueue ReviewQueue => _reviewQueue;
    public bool SharedTemplateWritesAuthorized => RunSession(s => s.Policy.AllowSharedTemplateWrites);
    public UiProjectCatalog? ProjectCatalog => _projectCatalog;
    public UiFontRegistry Fonts => _fonts;
    public UiDragSnapController Drag => _drag;
    public UiAuthoringServer? LoopbackServer => _server;

    public string? DocumentId => _documentId;
    public UiDocument? Document => _cachedDocument;
    public UiLockSet Locks => _cachedLocks;
    public ulong Revision => _revision;
    public string? BackingPath => _documentId is null ? null : RunSession(s => s.GetBackingPath(_documentId));
    public bool HasUnsavedChanges => _documentId is not null && _revision != _lastSavedRevision;
    public bool HasAnyUnsavedChanges => GetOpenTabs().Any(static t => t.HasUnsavedChanges);
    public string? SelectedNodeId { get; private set; }
    public IReadOnlyList<string> SelectedNodeIds => _selectedNodeIds;
    public string? HighlightedDiagnosticProperty { get; private set; }
    public UiAiAuthorizationMode AiAuthorizationMode { get; private set; } = UiAiAuthorizationMode.PreviewOnly;
    public bool AiDiskSaveAuthorized => RunSession(s => s.Policy.AllowAiDiskSave);
    public string? AiAuthorizedDocumentId => RunSession(s => s.Policy.AuthorizedDocumentId);
    public string? AiAuthorizedDocumentPath => RunSession(s => s.Policy.AuthorizedDocumentPath);
    public string? AiAuthorizedTargetSummary { get; private set; }
    public UiEditorMode Mode { get; private set; } = UiEditorMode.Edit;
    public UiViewportPreset ViewportPreset { get; private set; } = UiViewportPreset.Hd720;
    public bool ShowSafeAreaOverlay { get; private set; } = true;
    public bool SnapEnabled { get; private set; } = true;
    public bool ShowGrid { get; private set; } = true;
    public double? ZoomFactor { get; private set; }
    public string Locale { get; private set; } = "en";
    public IReadOnlyList<string> ProjectScreenFiles => _projectScreenFiles;
    public bool IsPlaytestActive => _playtestSnapshot is not null;

    public UiInstance? PreviewInstance => _previewInstance;
    public UiBatchFrame? LastGoodBatches => _lastGoodBatches;
    public ulong LastGoodRevision => _lastGoodRevision;
    public string? PreviewError => _previewError;
    public IReadOnlyList<UiDiagnostic> Diagnostics => _diagnostics;
    public IReadOnlyDictionary<string, string> MockData => _mockData;
    public IReadOnlyList<UiPreviewActionEntry> PreviewActions => _previewActions;
    public string? ActivePreviewAnimation { get; private set; }
    public float PreviewAnimationTime { get; private set; }
    public float PreviewAnimationDuration { get; private set; }
    public UiInputDeviceKind PreviewInputDevice => _previewInstance?.ActiveInputDevice ?? UiInputDeviceKind.MouseKeyboard;
    public string PreviewInputDeviceName => _previewInstance?.LastInputDeviceName ?? "MouseKeyboard";
    public UiDragState PreviewDragState => _previewInstance?.DragState ?? default;

    // Switches active input device on the live preview instance for Editor device-parity verification (Spec 0264 R5).
    public void SetPreviewInputDevice(UiInputDeviceKind device, string? deviceName = null)
    {
        if (_previewInstance is null) return;
        _previewInstance.SetActiveInputDevice(device, deviceName);
        _lastGoodBatches = _previewInstance.BuildBatches();
        NotifyChanged();
    }

    // Test hook allowing deterministic simulation of a failing preview evaluation while retaining LastGoodBatches.
    public Func<UiDocument, string?>? PreviewValidatorOverride { get; set; }

    public bool CanUndo => _documentId is not null && RunSession(s => s.GetUndoRedoState(_documentId).CanUndo);
    public bool CanRedo => _documentId is not null && RunSession(s => s.GetUndoRedoState(_documentId).CanRedo);
    public int UndoDepth => _documentId is not null ? RunSession(s => s.GetUndoRedoState(_documentId).UndoDepth) : 0;
    public int RedoDepth => _documentId is not null ? RunSession(s => s.GetUndoRedoState(_documentId).RedoDepth) : 0;
    public string UndoLabel => _documentId is not null ? RunSession(s => s.GetUndoRedoState(_documentId).UndoLabel) : "";
    public string RedoLabel => _documentId is not null ? RunSession(s => s.GetUndoRedoState(_documentId).RedoLabel) : "";

    public bool TryGetTexturePath(uint handle, out string path) => _textureRegistry.TryGetPath(handle, out path);

    // Installs host UI-thread dispatcher so background loopback events marshal safely without Avalonia coupling in Model (Spec 0249 R2).
    public void SetUiThreadDispatcher(Action<Action>? dispatcher) => _uiDispatcher = dispatcher;

    public bool LoadProjectCatalog(string uiDir, out IReadOnlyList<UiDiagnostic> diagnostics)
    {
        string fullDir = Path.GetFullPath(uiDir);
        var (cat, diags) = UiProjectCatalog.LoadFromDirectory(fullDir);
        diagnostics = diags;
        // Reject malformed/failed catalogs transactionally without polluting active workspace state (Spec 0252 R7).
        if (cat is null || diags.Any(static d => d.Severity == UiDiagnosticSeverity.Error))
            return false;

        ApplyLoadedCatalog(cat, fullDir);
        RebuildPreview();
        NotifyChanged();
        return true;
    }

    private void ApplyLoadedCatalog(UiProjectCatalog cat, string fullDir)
    {
        _projectCatalog = cat;
        _loadedCatalogDir = fullDir;
        _projectScreenFiles.Clear();
        if (Directory.Exists(fullDir))
        {
            foreach (string f in Directory.GetFiles(fullDir, "*.ui.json", SearchOption.TopDirectoryOnly).OrderBy(static p => p, StringComparer.OrdinalIgnoreCase))
                _projectScreenFiles.Add(f);
        }
        _mockData.Clear();
        RunSession(s =>
        {
            s.ProjectRoot = fullDir;
            s.AttachProjectCatalog(cat);
            return true;
        });
        foreach (UiCatalogDataPort dp in cat.DataPorts.Values)
            if (dp.SampleValue is not null && !_mockData.ContainsKey(dp.Name))
                _mockData[dp.Name] = dp.SampleValue;
    }

    public void ClearProjectCatalog()
    {
        _projectCatalog = null;
        _loadedCatalogDir = null;
        _projectScreenFiles.Clear();
        _mockData.Clear();
        RunSession(s => { s.ClearProjectCatalog(); return true; });
    }

    public void StartLoopbackServer(string? projectRoot = null, string? discoveryFilePath = null)
    {
        if (_server is not null) return;
        string? effectiveRoot = projectRoot ?? _loadedCatalogDir;
        RunSession(s => { if (!string.IsNullOrWhiteSpace(effectiveRoot)) s.ProjectRoot = effectiveRoot; return true; });
        _server = new UiAuthoringServer(_session, effectiveRoot, discoveryFilePath, _reviewQueue)
        {
            EditorContextProvider = () => (_documentId, SelectedNodeId),
        };
        _server.DocumentChanged += OnExternalDocumentChanged;
        _server.DocumentSaved += OnExternalDocumentSaved;
        _server.ReviewProposalStaged += OnExternalReviewProposalStaged;
        NotifyChanged();
    }

    public void StopLoopbackServer()
    {
        if (_server is null) return;
        _server.EditorContextProvider = null;
        _server.DocumentChanged -= OnExternalDocumentChanged;
        _server.DocumentSaved -= OnExternalDocumentSaved;
        _server.ReviewProposalStaged -= OnExternalReviewProposalStaged;
        _server.Dispose();
        _server = null;
        if (!_disposed) NotifyChanged();
    }

    // Grants or revokes live AI authorization bound to current project, document path/ID, target, and operation set (Specs 0254, 0269).
    public bool SetAiAuthorization(
        UiAiAuthorizationMode mode,
        bool allowDiskSave = false,
        IReadOnlySet<UiOpKind>? allowedOperations = null)
    {
        if (mode == UiAiAuthorizationMode.PreviewOnly)
        {
            AiAuthorizationMode = UiAiAuthorizationMode.PreviewOnly;
            AiAuthorizedTargetSummary = null;
            RunSession(s =>
            {
                s.Policy = s.Policy with
                {
                    AllowAiDraftWrites = false,
                    AllowAiDiskSave = false,
                    AiScopeCeiling = null,
                    AuthorizedDocumentId = null,
                    AuthorizedDocumentPath = null,
                    AuthorizedProjectRoot = null,
                    AllowedOperations = null,
                };
                return true;
            });
            NotifyChanged();
            return true;
        }

        if (_documentId is null || _cachedDocument is null) return false;

        UiEditScope? ceiling = null;
        string targetSummary;
        if (mode == UiAiAuthorizationMode.SelectedTarget)
        {
            string targetId = SelectedNodeId ?? _cachedDocument.Root.Id;
            ceiling = new UiEditScope(AllowedNodeIds: new HashSet<string>(StringComparer.Ordinal) { targetId });
            targetSummary = targetId;
        }
        else
        {
            targetSummary = _documentId;
        }

        string? projectRoot = _loadedCatalogDir ?? _server?.Discovery.ProjectRoot ?? RunSession(s => s.ProjectRoot);
        string? docPath = BackingPath is { Length: > 0 } bp ? Path.GetFullPath(bp) : null;
        AiAuthorizationMode = mode;
        AiAuthorizedTargetSummary = targetSummary;
        RunSession(s =>
        {
            s.ProjectRoot = projectRoot ?? s.ProjectRoot;
            s.Policy = s.Policy with
            {
                AllowAiDraftWrites = true,
                AllowAiDiskSave = allowDiskSave,
                AiScopeCeiling = ceiling,
                AuthorizedDocumentId = _documentId,
                AuthorizedDocumentPath = docPath,
                AuthorizedProjectRoot = projectRoot,
                AllowedOperations = allowedOperations,
            };
            return true;
        });
        NotifyChanged();
        return true;
    }

    // Toggles only the AI disk-save flag without re-reading current selection or widening AiScopeCeiling (Spec 0269 R3).
    public bool SetAiDiskSaveAllowed(bool allowDiskSave)
    {
        UiSessionPolicy pol = RunSession(s => s.Policy);
        if (!pol.AllowAiDraftWrites && allowDiskSave) return false;
        RunSession(s =>
        {
            s.Policy = s.Policy with { AllowAiDiskSave = allowDiskSave };
            return true;
        });
        NotifyChanged();
        return true;
    }

    public void RevokeAiAuthorization() => SetAiAuthorization(UiAiAuthorizationMode.PreviewOnly, allowDiskSave: false);

    public bool IsAiAuthorizedOnActiveDocument
    {
        get
        {
            UiSessionPolicy pol = RunSession(s => s.Policy);
            if (!pol.AllowAiDraftWrites || _documentId is null) return false;
            return pol.IsDocumentAuthorizedForAi(_documentId, _loadedCatalogDir ?? _server?.Discovery.ProjectRoot, out _, BackingPath);
        }
    }

    public string GetAiAuthorizationSummary()
    {
        UiSessionPolicy pol = RunSession(s => s.Policy);
        if (!pol.AllowAiDraftWrites && !pol.AllowAiDiskSave) return "Preview-Only";
        if (_documentId is null || !pol.IsDocumentAuthorizedForAi(_documentId, _loadedCatalogDir ?? _server?.Discovery.ProjectRoot, out _, BackingPath))
            return $"Preview-Only (granted: {pol.AuthorizedDocumentId ?? "other"})";
        string scopeText = AiAuthorizationMode == UiAiAuthorizationMode.SelectedTarget && !string.IsNullOrWhiteSpace(AiAuthorizedTargetSummary)
            ? $"AI: {AiAuthorizedTargetSummary}"
            : "AI: Current Doc";
        return pol.AllowAiDiskSave ? $"{scopeText} + Save" : scopeText;
    }

    public IReadOnlyList<UiOpenDocumentTab> GetOpenTabs()
    {
        var list = new List<UiOpenDocumentTab>(_tabOrder.Count);
        foreach (string id in _tabOrder)
        {
            if (!_tabs.TryGetValue(id, out TabState? tab)) continue;
            ulong rev = RunSession(s => s.TryRead(id, out _, out ulong r, out _) ? r : 0UL);
            if (rev == 0) continue;
            string name = !string.IsNullOrWhiteSpace(tab.BackingPath) ? Path.GetFileName(tab.BackingPath) : id + ".ui.json";
            list.Add(new UiOpenDocumentTab(id, name, tab.BackingPath, rev, rev != tab.LastSavedRevision, string.Equals(id, _documentId, StringComparison.Ordinal)));
        }
        return list;
    }

    public bool TryGetOpenTabByPath(string path, out UiOpenDocumentTab? tab)
    {
        string full = Path.GetFullPath(path);
        foreach (UiOpenDocumentTab t in GetOpenTabs())
        {
            if (!string.IsNullOrWhiteSpace(t.BackingPath) &&
                string.Equals(Path.GetFullPath(t.BackingPath), full, StringComparison.OrdinalIgnoreCase))
            {
                tab = t;
                return true;
            }
        }
        tab = null;
        return false;
    }

    private void SaveActiveTabCursor()
    {
        if (_documentId is not null && _tabs.TryGetValue(_documentId, out TabState? cur))
        {
            cur.SelectedNodeId = SelectedNodeId;
            cur.SelectedNodeIds.Clear();
            cur.SelectedNodeIds.AddRange(_selectedNodeIds);
            cur.LastSavedRevision = _lastSavedRevision;
            cur.LastGoodRevision = _lastGoodRevision;
        }
    }

    public void NewDocument(string documentId, double referenceWidth = 1920, double referenceHeight = 1080, UiThemeRef? theme = null)
    {
        _drag.Cancel();
        SaveActiveTabCursor();
        var (doc, rev) = RunSession(s =>
        {
            string uniqueId = s.NextUniqueDocumentId(documentId);
            return s.NewDocument(uniqueId, new UiCanvas(referenceWidth, referenceHeight, UiCanvasFit.Contain, true), theme);
        });
        _documentId = doc.Id;
        _cachedDocument = doc;
        _cachedLocks = new UiLockSet();
        _revision = rev;
        _lastSavedRevision = 0;
        SelectedNodeId = doc.Root.Id;
        _selectedNodeIds.Clear();
        _selectedNodeIds.Add(doc.Root.Id);
        HighlightedDiagnosticProperty = null;
        var tab = new TabState
        {
            DocumentId = doc.Id,
            ProjectKey = _loadedCatalogDir,
            BackingPath = null,
            LastSavedRevision = 0,
            SelectedNodeId = SelectedNodeId,
            LastGoodRevision = rev,
        };
        _tabs[doc.Id] = tab;
        if (!_tabOrder.Contains(doc.Id)) _tabOrder.Add(doc.Id);
        _diagnostics.Clear();
        _previewActions.Clear();
        RebuildPreview();
        SaveActiveTabCursor();
        NotifyChanged();
    }

    // Switches to an already-open document tab without reloading disk or clearing draft/history (Spec 0254 R1).
    public bool SwitchToDocument(string documentId)
    {
        if (string.Equals(_documentId, documentId, StringComparison.Ordinal)) return true;
        if (!_tabs.TryGetValue(documentId, out TabState? targetTab)) return false;

        _drag.Cancel();
        SaveActiveTabCursor();

        UiDocument? doc = null;
        ulong rev = 0;
        UiLockSet? locks = null;
        bool ok = RunSession(s => s.TryRead(documentId, out doc, out rev, out locks));
        if (!ok || doc is null) return false;

        _documentId = documentId;
        _cachedDocument = doc;
        _cachedLocks = locks ?? new UiLockSet();
        _revision = rev;
        _lastSavedRevision = targetTab.LastSavedRevision;
        _lastGoodRevision = targetTab.LastGoodRevision;
        SelectedNodeId = targetTab.SelectedNodeId ?? doc.Root.Id;
        if (SelectedNodeId is not null &&
            _cachedDocument.Root.FindNode(SelectedNodeId) is null &&
            !UiComponentResolver.TryResolveExpandedPart(_cachedDocument, _projectCatalog?.Components, SelectedNodeId, out _))
            SelectedNodeId = _cachedDocument.Root.Id;
        _selectedNodeIds.Clear();
        foreach (string sid in targetTab.SelectedNodeIds)
        {
            if (_cachedDocument.Root.FindNode(sid) is not null ||
                UiComponentResolver.TryResolveExpandedPart(_cachedDocument, _projectCatalog?.Components, sid, out _))
                _selectedNodeIds.Add(sid);
        }
        if (_selectedNodeIds.Count == 0 && SelectedNodeId is not null) _selectedNodeIds.Add(SelectedNodeId);
        HighlightedDiagnosticProperty = null;

        _diagnostics.Clear();
        _previewActions.Clear();
        RebuildPreview();
        NotifyChanged();
        return true;
    }

    // Closes a tab cleanly; refuses dirty tabs unless forceDiscard is true so UI can prompt Save/Discard/Cancel (Spec 0254 R1).
    public bool CloseDocument(string documentId, bool forceDiscard = false)
    {
        if (!_tabs.TryGetValue(documentId, out TabState? tab)) return false;
        ulong curRev = RunSession(s => s.TryRead(documentId, out _, out ulong r, out _) ? r : 0UL);
        bool isDirty = curRev != 0 && curRev != tab.LastSavedRevision;
        if (isDirty && !forceDiscard) return false;

        _drag.Cancel();
        if (string.Equals(AiAuthorizedDocumentId, documentId, StringComparison.Ordinal))
            RevokeAiAuthorization();

        _tabs.Remove(documentId);
        _tabOrder.Remove(documentId);
        RunSession(s => s.CloseDocument(documentId));

        if (string.Equals(_documentId, documentId, StringComparison.Ordinal))
        {
            string? nextId = _tabOrder.Count > 0 ? _tabOrder[^1] : null;
            if (nextId is not null)
            {
                _documentId = null;
                SwitchToDocument(nextId);
            }
            else
            {
                _documentId = null;
                _cachedDocument = null;
                _cachedLocks = new UiLockSet();
                _revision = 0;
                _lastSavedRevision = 0;
                SelectedNodeId = null;
                _previewInstance?.Dispose();
                _previewInstance = null;
                _lastGoodBatches = null;
                NotifyChanged();
            }
        }
        else
        {
            NotifyChanged();
        }
        return true;
    }

    public bool HasExternalDiskChange(out string? diskSha) =>
        _documentId is not null && HasExternalDiskChange(_documentId, out diskSha)
            ? true
            : (diskSha = null) is not null;

    public bool HasExternalDiskChange(string documentId, out string? diskSha)
    {
        string? sha = null;
        bool changed = RunSession(s => s.HasExternalDiskChange(documentId, out sha));
        diskSha = sha;
        return changed;
    }

    // Explicitly discards and closes all open tabs and revokes AI auth (used on confirmed window Discard All) (Spec 0269 R5).
    public void DiscardAllOpenDocuments()
    {
        _drag.Cancel();
        RevokeAiAuthorization();
        foreach (string id in _tabOrder.ToArray()) RunSession(s => s.CloseDocument(id));
        _tabs.Clear();
        _tabOrder.Clear();
        _documentId = null;
        _cachedDocument = null;
        _cachedLocks = new UiLockSet();
        _revision = 0;
        _lastSavedRevision = 0;
        SelectedNodeId = null;
        _selectedNodeIds.Clear();
        HighlightedDiagnosticProperty = null;
        _previewInstance?.Dispose();
        _previewInstance = null;
        _lastGoodBatches = null;
        _diagnostics.Clear();
        _previewActions.Clear();
        NotifyChanged();
    }

    // Pre-inspects whether opening a file will cross projects with dirty tabs or collide with an open same-ID file (Spec 0269 R1).
    public UiOpenFileImpact InspectOpenFileImpact(string path)
    {
        if (TryGetOpenTabByPath(path, out _)) return new(UiOpenFileConflictKind.None, null, null, 0);
        int dirtyCount = GetOpenTabs().Count(static t => t.HasUnsavedChanges);
        string? discoveredDir = UiProjectDiscovery.TryFindCatalogDirectory(path);
        bool catalogChanged = discoveredDir is not null
            ? !string.Equals(_loadedCatalogDir, Path.GetFullPath(discoveredDir), StringComparison.OrdinalIgnoreCase)
            : _loadedCatalogDir is not null;

        string? candId = null;
        if (File.Exists(path))
        {
            UiParseResult probe = UiDocumentCodec.Parse(File.ReadAllText(path));
            candId = probe.Document?.Id;
        }
        if (catalogChanged && dirtyCount > 0)
            return new(UiOpenFileConflictKind.DirtyProjectSwitch, candId, null, dirtyCount);
        if (!string.IsNullOrWhiteSpace(candId))
        {
            string? existingPath = null;
            if (RunSession(s => s.HasOpenDocumentIdAtDifferentPath(candId, path, out existingPath)))
                return new(UiOpenFileConflictKind.DuplicateDocumentId, candId, existingPath, dirtyCount);
        }
        return new(UiOpenFileConflictKind.None, candId, null, dirtyCount);
    }

    // Activates an already-open tab for the same file path, preserving unsaved draft and history (Spec 0254 R1).
    public bool OpenOrActivateFile(string path, out IReadOnlyList<UiDiagnostic> diagnostics)
    {
        if (TryGetOpenTabByPath(path, out UiOpenDocumentTab? existing) && existing is not null)
        {
            diagnostics = Array.Empty<UiDiagnostic>();
            return SwitchToDocument(existing.DocumentId);
        }
        return OpenFileInternal(path, forceReloadFromDisk: false, out diagnostics);
    }

    public bool OpenFile(string path, out IReadOnlyList<UiDiagnostic> diagnostics) =>
        OpenFileInternal(path, forceReloadFromDisk: false, out diagnostics);

    // Opens a file with explicit user conflict resolution for dirty project switches or same-ID copies (Spec 0269 R1).
    public bool OpenFileWithResolution(
        string path,
        bool allowDiscardDirtyOnProjectSwitch,
        bool allowReplaceSameDocumentId,
        out IReadOnlyList<UiDiagnostic> diagnostics) =>
        OpenFileInternal(path, forceReloadFromDisk: false, out diagnostics, allowDiscardDirtyOnProjectSwitch, allowReplaceSameDocumentId);

    // Opens a same-ID file at another path under a freshly allocated unique document ID with zero inherited auth (Spec 0269 R1).
    public bool OpenFileAsUniqueCopy(string path, out IReadOnlyList<UiDiagnostic> diagnostics)
    {
        _drag.Cancel();
        if (!File.Exists(path))
        {
            diagnostics = new[] { UiDiagnostic.Error(UiErrorCode.InvalidDocument, $"UI document not found: {path}") };
            return false;
        }
        string raw = File.ReadAllText(path);
        UiParseResult probe = UiDocumentCodec.Parse(raw);
        if (probe.Document is null || probe.HasErrors)
        {
            diagnostics = probe.Diagnostics;
            return false;
        }
        SaveActiveTabCursor();
        string uniqueId = RunSession(s => s.NextUniqueDocumentId(probe.Document.Id));
        probe.Document.Id = uniqueId;
        string rewritten = UiDocumentCodec.Serialize(probe.Document);
        var (doc, rev, diags) = RunSession(s => s.OpenJson(rewritten, backingPath: null, fileSha256: null));
        diagnostics = diags;
        if (doc is null) return false;

        _documentId = doc.Id;
        _cachedDocument = doc;
        _cachedLocks = new UiLockSet();
        _revision = rev;
        _lastSavedRevision = 0;
        SelectedNodeId = doc.Root.Id;
        _selectedNodeIds.Clear();
        _selectedNodeIds.Add(doc.Root.Id);
        HighlightedDiagnosticProperty = null;
        _tabs[doc.Id] = new TabState
        {
            DocumentId = doc.Id,
            ProjectKey = _loadedCatalogDir,
            BackingPath = null,
            LastSavedRevision = 0,
            SelectedNodeId = SelectedNodeId,
            LastGoodRevision = rev,
        };
        if (!_tabOrder.Contains(doc.Id)) _tabOrder.Add(doc.Id);
        _diagnostics.Clear();
        _diagnostics.AddRange(diagnostics);
        _previewActions.Clear();
        RebuildPreview();
        NotifyChanged();
        return true;
    }

    private bool OpenFileInternal(
        string path,
        bool forceReloadFromDisk,
        out IReadOnlyList<UiDiagnostic> diagnostics,
        bool allowDiscardDirtyOnProjectSwitch = false,
        bool allowReplaceSameDocumentId = false)
    {
        _drag.Cancel();
        if (!forceReloadFromDisk && TryGetOpenTabByPath(path, out UiOpenDocumentTab? openTab) && openTab is not null)
        {
            diagnostics = Array.Empty<UiDiagnostic>();
            return SwitchToDocument(openTab.DocumentId);
        }

        // Stage project catalog switch atomically; on malformed target catalog keep previous workspace untouched (Spec 0252 R7).
        string? discoveredDir = UiProjectDiscovery.TryFindCatalogDirectory(path);
        UiProjectCatalog? stagedCatalog = _projectCatalog;
        string? stagedCatalogDir = _loadedCatalogDir;
        bool catalogChanged = false;
        var catalogDiags = new List<UiDiagnostic>();

        if (discoveredDir is not null)
        {
            string fullDiscovered = Path.GetFullPath(discoveredDir);
            if (!string.Equals(_loadedCatalogDir, fullDiscovered, StringComparison.OrdinalIgnoreCase))
            {
                var (cat, cDiags) = UiProjectCatalog.LoadFromDirectory(fullDiscovered);
                catalogDiags.AddRange(cDiags);
                if (cat is null || cDiags.Any(static d => d.Severity == UiDiagnosticSeverity.Error))
                {
                    diagnostics = catalogDiags;
                    _diagnostics.Clear();
                    _diagnostics.AddRange(catalogDiags);
                    NotifyChanged();
                    return false;
                }
                stagedCatalog = cat;
                stagedCatalogDir = fullDiscovered;
                catalogChanged = true;
            }
        }
        else if (_loadedCatalogDir is not null)
        {
            stagedCatalog = null;
            stagedCatalogDir = null;
            catalogChanged = true;
        }

        // Guard dirty drafts before switching projects so unsaved work is never silently discarded (Spec 0269 R1).
        if (catalogChanged && HasAnyUnsavedChanges && !allowDiscardDirtyOnProjectSwitch)
        {
            diagnostics = new[]
            {
                UiDiagnostic.Error(
                    UiErrorCode.InvalidDocument,
                    "Cannot switch projects while open UI drafts have unsaved changes. Save or discard dirty tabs first.",
                    currentRevision: _revision),
            };
            _diagnostics.Clear();
            _diagnostics.AddRange(diagnostics);
            NotifyChanged();
            return false;
        }

        // Validate candidate document JSON before committing any catalog or workspace mutation.
        if (!File.Exists(path))
        {
            diagnostics = new[] { UiDiagnostic.Error(UiErrorCode.InvalidDocument, $"UI document not found: {path}") };
            _diagnostics.Clear();
            _diagnostics.AddRange(diagnostics);
            NotifyChanged();
            return false;
        }
        UiParseResult probeParse = UiDocumentCodec.Parse(File.ReadAllText(path));
        if (probeParse.Document is null || probeParse.HasErrors)
        {
            diagnostics = probeParse.Diagnostics;
            _diagnostics.Clear();
            _diagnostics.AddRange(diagnostics);
            NotifyChanged();
            return false;
        }

        // Prevent same-ID files at another path from silently overwriting an open tab or inheriting AI auth (Spec 0269 R1).
        string? existingSameIdPath = null;
        bool hasSameIdDiffPath = !forceReloadFromDisk && !catalogChanged &&
            RunSession(s => s.HasOpenDocumentIdAtDifferentPath(probeParse.Document.Id, path, out existingSameIdPath));
        if (hasSameIdDiffPath)
        {
            bool existingDirty = _tabs.TryGetValue(probeParse.Document.Id, out TabState? exTab) &&
                RunSession(s => s.TryRead(probeParse.Document.Id, out _, out ulong er, out _) && er != exTab.LastSavedRevision);
            if (!allowReplaceSameDocumentId || (existingDirty && !allowDiscardDirtyOnProjectSwitch))
            {
                diagnostics = new[]
                {
                    UiDiagnostic.Error(
                        UiErrorCode.DuplicateNodeId,
                        $"Document ID '{probeParse.Document.Id}' is already open from '{existingSameIdPath ?? "(unsaved draft)"}'. Resolve the conflict explicitly before opening '{path}'.",
                        currentRevision: _revision),
                };
                _diagnostics.Clear();
                _diagnostics.AddRange(diagnostics);
                NotifyChanged();
                return false;
            }
            if (string.Equals(AiAuthorizedDocumentId, probeParse.Document.Id, StringComparison.Ordinal))
                RevokeAiAuthorization();
        }
        else if (forceReloadFromDisk && string.Equals(AiAuthorizedDocumentId, probeParse.Document.Id, StringComparison.Ordinal))
        {
            RevokeAiAuthorization();
        }

        SaveActiveTabCursor();
        if (catalogChanged)
        {
            // Switching projects clears old project's tabs and revokes prior project authorization.
            RevokeAiAuthorization();
            foreach (string oldId in _tabOrder.ToArray()) RunSession(s => s.CloseDocument(oldId));
            _tabs.Clear();
            _tabOrder.Clear();
            if (stagedCatalog is not null && stagedCatalogDir is not null)
                ApplyLoadedCatalog(stagedCatalog, stagedCatalogDir);
            else
                ClearProjectCatalog();
        }

        var (doc, rev, diags) = RunSession(s => s.OpenFile(path));
        if (catalogDiags.Count > 0)
        {
            var merged = new List<UiDiagnostic>(catalogDiags.Count + diags.Count);
            merged.AddRange(catalogDiags);
            merged.AddRange(diags);
            diagnostics = merged;
        }
        else
        {
            diagnostics = diags;
        }
        if (doc is null)
        {
            _diagnostics.Clear();
            _diagnostics.AddRange(diagnostics);
            NotifyChanged();
            return false;
        }
        _documentId = doc.Id;
        _cachedDocument = doc;
        _cachedLocks = new UiLockSet();
        _revision = rev;
        _lastSavedRevision = rev;
        SelectedNodeId = doc.Root.Id;
        _selectedNodeIds.Clear();
        _selectedNodeIds.Add(doc.Root.Id);
        HighlightedDiagnosticProperty = null;
        var newTab = new TabState
        {
            DocumentId = doc.Id,
            ProjectKey = _loadedCatalogDir,
            BackingPath = Path.GetFullPath(path),
            LastSavedRevision = rev,
            SelectedNodeId = SelectedNodeId,
            LastGoodRevision = rev,
        };
        _tabs[doc.Id] = newTab;
        if (!_tabOrder.Contains(doc.Id)) _tabOrder.Add(doc.Id);
        _diagnostics.Clear();
        _diagnostics.AddRange(diagnostics);
        _previewActions.Clear();
        RebuildPreview();
        NotifyChanged();
        return true;
    }

    public UiSaveResult Save(string? path = null, bool forceOverwrite = false)
    {
        if (_documentId is null)
            return new(false, "", 0, null, null, new[] { UiDiagnostic.Error(UiErrorCode.InvalidDocument, "No active UI document.") });
        UiSaveResult res = RunSession(s => s.Save(_documentId, path, forceOverwrite));
        if (res.Ok)
        {
            _lastSavedRevision = res.Revision;
            if (_tabs.TryGetValue(_documentId, out TabState? tab))
            {
                tab.LastSavedRevision = res.Revision;
                if (!string.IsNullOrWhiteSpace(res.Path)) tab.BackingPath = Path.GetFullPath(res.Path);
            }
        }
        else
        {
            _diagnostics.Clear();
            _diagnostics.AddRange(res.Diagnostics);
        }
        NotifyChanged();
        return res;
    }

    public bool ReloadFromDisk(out IReadOnlyList<UiDiagnostic> diagnostics)
    {
        string? path = BackingPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            diagnostics = new[] { UiDiagnostic.Error(UiErrorCode.InvalidDocument, "Document has no backing file on disk.") };
            return false;
        }
        return OpenFileInternal(path, forceReloadFromDisk: true, out diagnostics);
    }

    public UiCommitReceipt CommitOperations(IReadOnlyList<UiOperation> ops, string summary)
    {
        if (_documentId is null)
            return new(false, "", "", 0, false, Array.Empty<UiDiffEntry>(), new[] { UiDiagnostic.Error(UiErrorCode.InvalidDocument, "No active UI document.") }, new Dictionary<string, string>());

        ulong curRev = RunSession(s => { s.TryRead(_documentId, out _, out ulong r, out _); return r; });
        return CommitOperationsAtRevision(curRev, ops, summary);
    }

    // Commits strictly against an explicit baseline revision (used by canvas drag OCC per Spec 0249 R4).
    public UiCommitReceipt CommitOperationsAtRevision(ulong expectedRevision, IReadOnlyList<UiOperation> ops, string summary)
    {
        if (_documentId is null)
            return new(false, "", "", 0, false, Array.Empty<UiDiffEntry>(), new[] { UiDiagnostic.Error(UiErrorCode.InvalidDocument, "No active UI document.") }, new Dictionary<string, string>());

        string reqId = $"editor-{++_reqCounter}";
        UiCommitReceipt receipt = RunSession(s =>
            s.Commit(new UiCommitRequest(_documentId, expectedRevision, reqId, ops, UiActorKind.Human, summary)));
        ApplyReceipt(receipt, recordUndoLane: true);
        return receipt;
    }

    public UiCommitReceipt InsertWidget(string parentId, string widgetType, Dictionary<string, UiPropValue>? props = null, string? slot = null)
    {
        var defaultProps = props ?? DefaultInsertProps(widgetType);
        UiCommitReceipt receipt = CommitOperations(
            new[] { new UiOperation { Op = UiOpKind.Insert, Parent = parentId, NodeType = widgetType, Ref = "$new", Props = defaultProps, Slot = slot } },
            $"Insert {widgetType}");
        if (receipt.Ok && receipt.MintedRefs.TryGetValue("$new", out string? mintedId))
        {
            SelectedNodeId = mintedId;
            SaveActiveTabCursor();
        }
        NotifyChanged();
        return receipt;
    }

    // Returns declared slot names for a component instance (or its enclosing instance if a part is selected) per Spec 0252 R4.
    public IReadOnlyList<string> GetAvailableSlots(string? nodeId)
    {
        if (_cachedDocument is null || _projectCatalog is null) return Array.Empty<string>();
        string targetId = nodeId ?? SelectedNodeId ?? _cachedDocument.Root.Id;
        if (targetId.Contains('/')) targetId = targetId.Substring(0, targetId.IndexOf('/'));
        UiNode? node = _cachedDocument.Root.FindNode(targetId) ?? _cachedDocument.Root;
        if (!node.IsComponentInstance || node.Component is null) return Array.Empty<string>();
        if (!_projectCatalog.Components.TryGet(node.Component.Specifier, out UiComponentDefinition? def) || def is null)
            return Array.Empty<string>();
        return def.Slots.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToList();
    }

    // Returns required binding ports and compatible candidates via shared Authoring resolver (Specs 0254, 0269 R4).
    public IReadOnlyList<UiRequiredBindingCandidate> GetRequiredBindingCandidates(string componentSpecifier)
    {
        IReadOnlyList<UiRequiredBindingCandidateInfo> shared = UiBindingCandidateResolver.ResolveRequiredCandidates(_projectCatalog, componentSpecifier);
        if (shared.Count == 0) return Array.Empty<UiRequiredBindingCandidate>();
        var result = new List<UiRequiredBindingCandidate>(shared.Count);
        foreach (UiRequiredBindingCandidateInfo info in shared)
            result.Add(new UiRequiredBindingCandidate(info.BindingPort, info.Semantic, info.CompatiblePorts, info.UniqueDefaultPort, info.DeclaredDefaultPort));
        return result;
    }

    // Inserts a reusable project component into a container or slot, requiring explicit choice for ambiguous bindings (Spec 0254 R3).
    public UiCommitReceipt InsertComponent(
        string parentId,
        string componentSpecifier,
        Dictionary<string, UiPropValue>? props = null,
        string? slot = null,
        IReadOnlyDictionary<string, string>? bindings = null)
    {
        string resolvedParent = parentId.Contains('/') ? parentId.Substring(0, parentId.IndexOf('/')) : parentId;
        string? resolvedSlot = slot;
        if (string.IsNullOrEmpty(resolvedSlot) && _cachedDocument is not null && _projectCatalog is not null &&
            _cachedDocument.Root.FindNode(resolvedParent) is { IsComponentInstance: true, Component: not null } parentInst &&
            _projectCatalog.Components.TryGet(parentInst.Component.Specifier, out UiComponentDefinition? parentDef) && parentDef is not null)
        {
            resolvedSlot = parentDef.Slots
                .OrderBy(static kv => kv.Key, StringComparer.Ordinal)
                .FirstOrDefault(kv => kv.Value.AllowedTypes is null || kv.Value.AllowedTypes.Contains(componentSpecifier, StringComparer.Ordinal))
                .Key;
        }

        var ops = new List<UiOperation>
        {
            new UiOperation { Op = UiOpKind.Insert, Parent = resolvedParent, Component = componentSpecifier, Ref = "$new", Props = props, Slot = resolvedSlot },
        };
        var boundPorts = new HashSet<string>(StringComparer.Ordinal);
        if (bindings is not null)
        {
            foreach (var kv in bindings)
            {
                ops.Add(new UiOperation { Op = UiOpKind.BindData, Target = "$new", Port = kv.Key, Source = kv.Value });
                boundPorts.Add(kv.Key);
            }
        }

        IReadOnlyList<UiRequiredBindingCandidate> reqCandidates = GetRequiredBindingCandidates(componentSpecifier);
        var missingDiags = new List<UiDiagnostic>();
        foreach (UiRequiredBindingCandidate cand in reqCandidates)
        {
            if (boundPorts.Contains(cand.BindingPort)) continue;
            if (!string.IsNullOrEmpty(cand.UniqueDefaultPort))
            {
                ops.Add(new UiOperation { Op = UiOpKind.BindData, Target = "$new", Port = cand.BindingPort, Source = cand.UniqueDefaultPort });
                boundPorts.Add(cand.BindingPort);
                continue;
            }
            string candidateList = cand.CompatiblePorts.Count > 0
                ? string.Join(", ", cand.CompatiblePorts.Select(static p => p.Name))
                : "none";
            missingDiags.Add(UiDiagnostic.Error(
                UiErrorCode.MissingBinding,
                $"Component '{componentSpecifier}' requires explicit binding for '{cand.BindingPort}' (compatible ports: {candidateList}).",
                nodeId: resolvedParent,
                property: cand.BindingPort,
                currentRevision: _revision));
        }
        if (missingDiags.Count > 0)
        {
            _diagnostics.Clear();
            _diagnostics.AddRange(missingDiags);
            NotifyChanged();
            return new UiCommitReceipt(false, _documentId ?? "", "", _revision, false, Array.Empty<UiDiffEntry>(), missingDiags, new Dictionary<string, string>());
        }

        UiCommitReceipt receipt = CommitOperations(ops, $"Insert {componentSpecifier}");
        if (receipt.Ok && receipt.MintedRefs.TryGetValue("$new", out string? mintedId))
        {
            SelectedNodeId = mintedId;
            SaveActiveTabCursor();
        }
        NotifyChanged();
        return receipt;
    }

    // Allocates a project-wide unique component ID avoiding both registered catalog names and on-disk component files (Spec 0269 R2).
    public string SuggestUniqueComponentId(string baseName, string? baseDir = null)
    {
        string clean = new string((baseName ?? string.Empty).Where(char.IsLetterOrDigit).ToArray());
        if (string.IsNullOrEmpty(clean)) clean = "CustomComponent";
        string stem = char.ToUpperInvariant(clean[0]) + clean[1..];
        string? dir = baseDir ?? _loadedCatalogDir ?? (BackingPath is not null ? Path.GetDirectoryName(BackingPath) : null);
        string? compDir = string.IsNullOrEmpty(dir) ? null : Path.Combine(dir, "components");

        bool IsTaken(string candidate)
        {
            if (_projectCatalog is not null && _projectCatalog.Components.FindByName(candidate).Count > 0) return true;
            if (compDir is not null && File.Exists(Path.Combine(compDir, $"{candidate}.ui_component.json"))) return true;
            return false;
        }

        if (!IsTaken(stem)) return stem;
        for (int n = 2; n < 10000; ++n)
        {
            string candidate = $"{stem}{n}";
            if (!IsTaken(candidate)) return candidate;
        }
        return $"{stem}{Guid.NewGuid():N}"[..24];
    }

    // Lists all instances of componentId across currently open documents for shared-template collision reporting (Spec 0269 R2).
    public IReadOnlyList<(string DocumentId, string NodeId, string Specifier)> FindComponentInstancesAcrossOpenDocuments(string componentId)
    {
        var hits = new List<(string, string, string)>();
        foreach (string docId in _tabOrder)
        {
            if (RunSession(s => s.TryRead(docId, out UiDocument? d, out _, out _) ? d : null) is not { } doc) continue;
            CollectComponentInstancesRecursive(doc.Root, docId, componentId, hits);
        }
        return hits;
    }

    private static void CollectComponentInstancesRecursive(UiNode node, string docId, string componentId, List<(string, string, string)> hits)
    {
        if (node.IsComponentInstance && node.Component is not null)
        {
            int at = node.Component.Specifier.IndexOf('@');
            string compName = at > 0 ? node.Component.Specifier[..at] : node.Component.Specifier;
            if (string.Equals(compName, componentId, StringComparison.OrdinalIgnoreCase))
                hits.Add((docId, node.Id, node.Component.Specifier));
        }
        foreach (UiNode child in node.Children) CollectComponentInstancesRecursive(child, docId, componentId, hits);
        foreach (var list in node.Slots.Values)
            foreach (UiNode child in list) CollectComponentInstancesRecursive(child, docId, componentId, hits);
    }

    // Extracts a selected authored node subtree into a reusable .ui_component.json with collision guard, param/event exposure, and full rollback (Specs 0252, 0269 R2).
    public bool ExtractSelectionToComponent(
        string nodeId,
        string componentId,
        string version,
        bool replaceWithInstance,
        out string? savedPath,
        out IReadOnlyList<UiDiagnostic> diagnostics,
        IReadOnlyList<string>? exposedSlots = null,
        bool allowOverwriteExistingTemplate = false,
        IReadOnlyList<string>? exposedParameters = null)
    {
        savedPath = null;
        if (_cachedDocument is null)
        {
            diagnostics = new[] { UiDiagnostic.Error(UiErrorCode.InvalidDocument, "No active UI document.") };
            return false;
        }
        if (string.IsNullOrWhiteSpace(componentId))
        {
            diagnostics = new[] { UiDiagnostic.Error(UiErrorCode.InvalidDocument, "Component ID must be non-empty.") };
            return false;
        }
        UiNode? srcNode = _cachedDocument.Root.FindNode(nodeId);
        if (srcNode is null)
        {
            diagnostics = new[] { UiDiagnostic.Error(UiErrorCode.NodeNotFound, $"Cannot extract '{nodeId}': node not found in authored document.") };
            return false;
        }

        string? baseDir = _loadedCatalogDir ?? (BackingPath is not null ? Path.GetDirectoryName(BackingPath) : null);
        if (string.IsNullOrEmpty(baseDir))
        {
            diagnostics = new[] { UiDiagnostic.Error(UiErrorCode.InvalidDocument, "Save document or load a project catalog before extracting a component.") };
            return false;
        }

        string trimmedId = componentId.Trim();
        string trimmedVer = string.IsNullOrWhiteSpace(version) ? "1.0.0" : version.Trim();
        string compDir = Path.Combine(baseDir, "components");
        string filePath = Path.Combine(compDir, $"{trimmedId}.ui_component.json");
        bool fileExists = File.Exists(filePath);
        bool registeredExists = _projectCatalog is not null && _projectCatalog.Components.FindByName(trimmedId).Count > 0;
        if (fileExists || registeredExists)
        {
            IReadOnlyList<(string DocId, string NodeId, string Spec)> affected = FindComponentInstancesAcrossOpenDocuments(trimmedId);
            string affectedSummary = affected.Count > 0
                ? string.Join(", ", affected.Select(static a => $"{a.DocId}:{a.NodeId} ({a.Spec})"))
                : "none open";
            if (!allowOverwriteExistingTemplate)
            {
                diagnostics = new[]
                {
                    UiDiagnostic.Error(
                        UiErrorCode.DuplicateNodeId,
                        $"Component '{trimmedId}' already exists ({Path.GetFileName(filePath)}; affected instances: {affectedSummary}). Use a unique component ID or explicitly authorize shared-template overwrite.",
                        nodeId: nodeId,
                        currentRevision: _revision),
                };
                _diagnostics.Clear();
                _diagnostics.AddRange(diagnostics);
                NotifyChanged();
                return false;
            }
            if (!SharedTemplateWritesAuthorized)
            {
                diagnostics = new[]
                {
                    UiDiagnostic.Error(
                        UiErrorCode.AuthorizationRequired,
                        $"Overwriting shared component template '{trimmedId}@{trimmedVer}' requires separate shared-template authorization (affected instances: {affectedSummary}).",
                        nodeId: nodeId,
                        currentRevision: _revision),
                };
                _diagnostics.Clear();
                _diagnostics.AddRange(diagnostics);
                NotifyChanged();
                return false;
            }
        }

        var def = new UiComponentDefinition
        {
            Id = trimmedId,
            Version = trimmedVer,
            Root = srcNode.DeepClone(),
        };
        CollectComponentParts(def.Root, def.Parts);
        PopulateExtractedParametersAndEvents(def, srcNode, exposedParameters);
        if (exposedSlots is not null)
            foreach (string sl in exposedSlots)
                if (!string.IsNullOrWhiteSpace(sl)) def.Slots[sl.Trim()] = new UiSlotSchema(sl.Trim(), int.MaxValue, null);
        def.Digest = def.ComputeCanonicalDigest();

        string catPath = Path.Combine(baseDir, "ui_catalog.json");
        bool hadCatalog = File.Exists(catPath);
        string? prevCatalogText = hadCatalog ? File.ReadAllText(catPath) : null;
        byte[]? prevTemplateBytes = fileExists ? File.ReadAllBytes(filePath) : null;
        var backups = new List<(string Dest, bool Existed, byte[]? Bytes)> { (filePath, fileExists, prevTemplateBytes) };

        try
        {
            Directory.CreateDirectory(compDir);
            File.WriteAllText(filePath, UiComponentResolver.SerializeComponent(def), new System.Text.UTF8Encoding(false));
            EnsureProjectCatalogFile(baseDir);
            RegisterCatalogArrayEntry(baseDir, "components", $"components/{def.Id}.ui_component.json");

            if (!LoadProjectCatalog(baseDir, out diagnostics))
            {
                RollbackImport(backups, catPath, hadCatalog, prevCatalogText);
                if (hadCatalog) LoadProjectCatalog(baseDir, out _);
                return false;
            }

            if (replaceWithInstance && !string.Equals(nodeId, _cachedDocument.Root.Id, StringComparison.Ordinal) &&
                _cachedDocument.Root.TryFindParent(nodeId, out UiNode? parent, out string? slotName, out int oldIdx) && parent is not null)
            {
                Dictionary<string, UiPropValue>? instProps = null;
                foreach (string layoutKey in new[] { "anchor", "inset", "size", "labelKey", "textKey", "titleKey" })
                {
                    if (srcNode.Props.TryGetValue(layoutKey, out UiPropValue? pv) && def.Parameters.ContainsKey(layoutKey))
                    {
                        instProps ??= new Dictionary<string, UiPropValue>(StringComparer.Ordinal);
                        instProps[layoutKey] = pv.DeepClone();
                    }
                }
                Dictionary<string, string>? instBindings = srcNode.Bindings.Count > 0 ? new Dictionary<string, string>(srcNode.Bindings, StringComparer.Ordinal) : null;
                Dictionary<string, string>? instEvents = srcNode.Events.Count > 0
                    ? srcNode.Events.ToDictionary(static kv => kv.Key, static kv => kv.Value.Action, StringComparer.Ordinal)
                    : null;

                var ops = new List<UiOperation>
                {
                    new UiOperation { Op = UiOpKind.Delete, Target = nodeId },
                    new UiOperation
                    {
                        Op = UiOpKind.Insert,
                        Parent = parent.Id,
                        Slot = slotName,
                        Index = oldIdx,
                        Component = def.Specifier,
                        Ref = "$extracted",
                        Props = instProps,
                        Bindings = instBindings,
                        Events = instEvents,
                    },
                };
                UiCommitReceipt receipt = CommitOperations(ops, $"Extract {def.Specifier}");
                if (!receipt.Ok)
                {
                    RollbackImport(backups, catPath, hadCatalog, prevCatalogText);
                    if (hadCatalog) LoadProjectCatalog(baseDir, out _);
                    else ClearProjectCatalog();
                    diagnostics = receipt.Diagnostics;
                    return false;
                }
                if (receipt.MintedRefs.TryGetValue("$extracted", out string? minted))
                {
                    SelectedNodeId = minted;
                    _selectedNodeIds.Clear();
                    _selectedNodeIds.Add(minted);
                    SaveActiveTabCursor();
                }
                NotifyChanged();
            }
            savedPath = filePath;
            return true;
        }
        catch (Exception ex)
        {
            RollbackImport(backups, catPath, hadCatalog, prevCatalogText);
            if (hadCatalog) LoadProjectCatalog(baseDir, out _);
            else ClearProjectCatalog();
            diagnostics = new[] { UiDiagnostic.Error(UiErrorCode.InvalidDocument, $"Component extraction failed: {ex.Message}", nodeId: nodeId, currentRevision: _revision) };
            _diagnostics.Clear();
            _diagnostics.AddRange(diagnostics);
            NotifyChanged();
            return false;
        }
    }

    private static void PopulateExtractedParametersAndEvents(UiComponentDefinition def, UiNode srcNode, IReadOnlyList<string>? explicitParams)
    {
        UiWidgetCatalog.Default.TryGetWidget(srcNode.Type ?? string.Empty, out UiWidgetSchema? rootWs);
        var paramNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (string key in srcNode.Props.Keys) paramNames.Add(key);
        if (explicitParams is not null)
            foreach (string ep in explicitParams)
                if (!string.IsNullOrWhiteSpace(ep)) paramNames.Add(ep.Trim());

        foreach (string std in new[] { "anchor", "inset", "size", "visible", "opacity", "disabled", "label", "labelKey", "text", "textKey", "title", "titleKey", "source", "tint", "fontSize" })
        {
            if (rootWs is not null && rootWs.Properties.ContainsKey(std)) paramNames.Add(std);
        }

        foreach (string pName in paramNames.OrderBy(static k => k, StringComparer.Ordinal))
        {
            UiPropSchema? wsProp = rootWs is not null && rootWs.Properties.TryGetValue(pName, out UiPropSchema? ps) ? ps : null;
            UiPropValue? defVal = srcNode.Props.TryGetValue(pName, out UiPropValue? authored) ? authored.DeepClone() : null;
            UiPropKind kind = wsProp?.Kind ?? defVal?.Kind ?? UiPropKind.String;
            def.Parameters[pName] = new UiPropSchema(pName, kind, DefaultValue: defVal, AllowedEnums: wsProp?.AllowedEnums);
        }

        foreach (string ev in srcNode.Events.Keys) def.Events.Add(ev);
        if (srcNode.Type == "Button") def.Events.Add("click");
        else if (srcNode.Type is "Toggle" or "Slider" or "Dropdown") def.Events.Add("change");
        else if (srcNode.Type == "InputField") { def.Events.Add("change"); def.Events.Add("submit"); }
    }

    // Updates active document theme via unified undoable transaction history so 1 Undo reverts only the theme (Spec 0269 R5).
    public bool SetDocumentTheme(string? themeSpecifier)
    {
        if (_documentId is null || _cachedDocument is null) return false;
        UiThemeRef? themeRef = null;
        if (!string.IsNullOrWhiteSpace(themeSpecifier))
        {
            if (!UiThemeRef.TryParse(themeSpecifier.Trim(), null, out themeRef)) return false;
        }
        if (string.Equals(_cachedDocument.Theme?.Specifier, themeRef?.Specifier, StringComparison.Ordinal))
            return false;
        var op = new UiOperation { Op = UiOpKind.SetTheme, Theme = themeRef?.Specifier ?? string.Empty };
        UiCommitReceipt receipt = CommitOperations(new[] { op }, $"Theme {themeRef?.Specifier ?? "(none)"}");
        return receipt.Ok;
    }

    // Transactionally imports a font (.afont.json + all atlas PNG pages) or image into the project catalog with rollback on error (Spec 0254 R4).
    public bool ImportAssetFile(string sourcePath, string targetSubdir, out string? relativePath, out string? error)
    {
        bool Fail(string msg, out string? err)
        {
            err = msg;
            _diagnostics.Clear();
            _diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidDocument, msg, currentRevision: _revision));
            NotifyChanged();
            return false;
        }

        relativePath = null;
        error = null;
        if (!File.Exists(sourcePath)) return Fail($"Asset not found: {sourcePath}", out error);
        string? baseDir = _loadedCatalogDir ?? (BackingPath is not null ? Path.GetDirectoryName(BackingPath) : null);
        if (string.IsNullOrEmpty(baseDir)) return Fail("Load a project catalog or save the document before importing assets.", out error);

        string ext = Path.GetExtension(sourcePath);
        if (string.Equals(ext, ".ttf", StringComparison.OrdinalIgnoreCase) || string.Equals(ext, ".otf", StringComparison.OrdinalIgnoreCase))
            return Fail($"Raw font '{Path.GetFileName(sourcePath)}' must be baked with atlantis_font_baker into a .afont.json + PNG atlas before importing.", out error);

        string fileName = Path.GetFileName(sourcePath);
        bool isAfont = fileName.EndsWith(".afont.json", StringComparison.OrdinalIgnoreCase);
        string cleanSub = string.IsNullOrWhiteSpace(targetSubdir) ? (isAfont ? "fonts" : "images") : targetSubdir.Trim().Trim('/', '\\');
        string destDir = Path.Combine(baseDir, cleanSub);

        var filesToCopy = new List<(string Src, string Dest)>();
        if (isAfont)
        {
            UiFontAsset parsedFont;
            try { parsedFont = UiFontAsset.LoadFromFile(sourcePath); }
            catch (Exception ex) { return Fail($"Invalid font manifest '{fileName}': {ex.Message}", out error); }
            if (parsedFont.Pages.Count == 0)
                return Fail($"Font manifest '{fileName}' declares no atlas pages.", out error);
            string srcDir = Path.GetDirectoryName(Path.GetFullPath(sourcePath)) ?? string.Empty;
            filesToCopy.Add((Path.GetFullPath(sourcePath), Path.Combine(destDir, fileName)));
            foreach (string page in parsedFont.Pages)
            {
                string pageSrc = Path.Combine(srcDir, page);
                if (!File.Exists(pageSrc))
                    return Fail($"Missing font atlas page '{page}' referenced by '{fileName}'.", out error);
                string pageDest = Path.Combine(destDir, page);
                filesToCopy.Add((Path.GetFullPath(pageSrc), Path.GetFullPath(pageDest)));
            }
        }
        else
        {
            filesToCopy.Add((Path.GetFullPath(sourcePath), Path.Combine(destDir, fileName)));
        }

        string catPath = Path.Combine(baseDir, "ui_catalog.json");
        bool hadCatalog = File.Exists(catPath);
        string? prevCatalogText = hadCatalog ? File.ReadAllText(catPath) : null;
        var backups = new List<(string Dest, bool Existed, byte[]? Bytes)>();

        try
        {
            foreach (var (src, dest) in filesToCopy)
            {
                string? dDir = Path.GetDirectoryName(dest);
                if (!string.IsNullOrEmpty(dDir)) Directory.CreateDirectory(dDir);
                bool existed = File.Exists(dest);
                backups.Add((dest, existed, existed ? File.ReadAllBytes(dest) : null));
                if (!string.Equals(src, dest, StringComparison.OrdinalIgnoreCase))
                    File.Copy(src, dest, overwrite: true);
            }

            string rel = $"{cleanSub.Replace('\\', '/')}/{fileName}";
            if (isAfont)
            {
                EnsureProjectCatalogFile(baseDir);
                RegisterCatalogArrayEntry(baseDir, "fonts", rel);
            }

            if (File.Exists(catPath))
            {
                if (!LoadProjectCatalog(baseDir, out IReadOnlyList<UiDiagnostic> reloadDiags))
                {
                    RollbackImport(backups, catPath, hadCatalog, prevCatalogText);
                    if (hadCatalog) LoadProjectCatalog(baseDir, out _);
                    else ClearProjectCatalog();
                    string msg = reloadDiags.FirstOrDefault(static d => d.Severity == UiDiagnosticSeverity.Error)?.Message
                        ?? $"Catalog validation failed after importing '{fileName}'.";
                    return Fail(msg, out error);
                }
            }

            relativePath = rel;
            return true;
        }
        catch (Exception ex)
        {
            RollbackImport(backups, catPath, hadCatalog, prevCatalogText);
            if (hadCatalog) LoadProjectCatalog(baseDir, out _);
            else ClearProjectCatalog();
            return Fail($"Asset import failed: {ex.Message}", out error);
        }
    }

    private static void RollbackImport(List<(string Dest, bool Existed, byte[]? Bytes)> backups, string catPath, bool hadCatalog, string? prevCatalogText)
    {
        for (int i = backups.Count - 1; i >= 0; --i)
        {
            var (dest, existed, bytes) = backups[i];
            try
            {
                if (existed && bytes is not null) File.WriteAllBytes(dest, bytes);
                else if (File.Exists(dest)) File.Delete(dest);
            }
            catch { }
        }
        try
        {
            if (hadCatalog && prevCatalogText is not null)
                File.WriteAllText(catPath, prevCatalogText, new System.Text.UTF8Encoding(false));
            else if (!hadCatalog && File.Exists(catPath))
                File.Delete(catPath);
        }
        catch { }
    }

    private static void EnsureProjectCatalogFile(string baseDir)
    {
        string catPath = Path.Combine(baseDir, "ui_catalog.json");
        if (File.Exists(catPath)) return;
        Directory.CreateDirectory(baseDir);
        const string emptyCatalog = "{\n  \"schema\": \"atlantis.ui_catalog/1\",\n  \"fonts\": [],\n  \"components\": [],\n  \"themes\": [],\n  \"dataPorts\": {},\n  \"actions\": {},\n  \"localization\": {}\n}\n";
        File.WriteAllText(catPath, emptyCatalog, new System.Text.UTF8Encoding(false));
    }

    // Adds or updates a document state controller via an undoable single-writer authoring transaction (Spec 0259 R2).
    public UiCommitReceipt SetControllerOperation(UiControllerDefinition controller) =>
        CommitOperations(new[] { new UiOperation { Op = UiOpKind.SetController, Controller = controller.DeepClone() } }, $"Controller {controller.Name}");

    public UiCommitReceipt RemoveControllerOperation(string controllerName) =>
        CommitOperations(new[] { new UiOperation { Op = UiOpKind.RemoveController, ControllerName = controllerName } }, $"Remove controller {controllerName}");

    // Adds or updates a keyframe animation timeline via an undoable single-writer transaction (Spec 0262 R3).
    public UiCommitReceipt SetAnimation(UiAnimationDefinition animation) =>
        CommitOperations(new[] { new UiOperation { Op = UiOpKind.SetAnimation, Animation = animation.DeepClone() } }, $"Animation {animation.Name}");

    public UiCommitReceipt RemoveAnimation(string animationName) =>
        CommitOperations(new[] { new UiOperation { Op = UiOpKind.RemoveAnimation, AnimationName = animationName } }, $"Remove animation {animationName}");

    public UiCommitReceipt SetTransition(UiTransitionDefinition transition) =>
        CommitOperations(new[] { new UiOperation { Op = UiOpKind.SetTransition, Transition = transition.DeepClone() } }, $"Transition {transition.Name}");

    public UiCommitReceipt RemoveTransition(string transitionName) =>
        CommitOperations(new[] { new UiOperation { Op = UiOpKind.RemoveTransition, TransitionName = transitionName } }, $"Remove transition {transitionName}");

    // Scrubs preview to exact animation timestamp using Core UiInstance.SampleAnimation for start/mid/end parity (Spec 0262 R4).
    public bool ScrubAnimation(string animationName, float timeSeconds)
    {
        if (_previewInstance is null || !_previewInstance.TryGetAnimationDuration(animationName, out float dur)) return false;
        float clamped = Math.Clamp(timeSeconds, 0f, dur);
        if (!_previewInstance.SampleAnimation(animationName, clamped)) return false;
        ActivePreviewAnimation = animationName;
        PreviewAnimationTime = clamped;
        PreviewAnimationDuration = dur;
        RebuildPreviewBatchesOnly();
        NotifyChanged();
        return true;
    }

    public bool PlayPreviewAnimation(string animationName)
    {
        if (_previewInstance is null || !_previewInstance.TryGetAnimationDuration(animationName, out float dur)) return false;
        if (!_previewInstance.PlayAnimation(animationName)) return false;
        ActivePreviewAnimation = animationName;
        PreviewAnimationTime = 0f;
        PreviewAnimationDuration = dur;
        RebuildPreviewBatchesOnly();
        NotifyChanged();
        return true;
    }

    public bool AdvancePreviewAnimation(float dtSeconds)
    {
        if (_previewInstance is null || dtSeconds <= 0f) return false;
        bool changed = _previewInstance.AdvanceAnimations(dtSeconds);
        if (changed)
        {
            PreviewAnimationTime = Math.Clamp(PreviewAnimationTime + dtSeconds, 0f, MathF.Max(PreviewAnimationDuration, 0.0001f));
            RebuildPreviewBatchesOnly();
            NotifyChanged();
        }
        return changed;
    }

    public void StopPreviewAnimation()
    {
        if (_previewInstance is null) return;
        _previewInstance.StopAllAnimations();
        ActivePreviewAnimation = null;
        PreviewAnimationTime = 0f;
        PreviewAnimationDuration = 0f;
        RebuildPreviewBatchesOnly();
        NotifyChanged();
    }

    public UiUpgradeReport PreviewComponentUpgrade(string instanceNodeId, string targetSpecifier, string? expectedDigest = null) =>
        _documentId is null
            ? new(false, instanceNodeId, "", targetSpecifier, Array.Empty<string>(), new[] { UiDiagnostic.Error(UiErrorCode.InvalidDocument, "No active UI document.") })
            : RunSession(s => s.PreviewComponentUpgrade(_documentId, instanceNodeId, targetSpecifier, expectedDigest));

    // Upgrades a component instance as a dedicated undoable transaction separate from template edits (Spec 0259 R3).
    public UiCommitReceipt UpgradeComponentInstance(string instanceNodeId, string targetSpecifier, string? expectedDigest = null) =>
        CommitOperations(new[] { new UiOperation { Op = UiOpKind.UpgradeComponent, Target = instanceNodeId, Component = targetSpecifier, Digest = expectedDigest } }, $"Upgrade {instanceNodeId} -> {targetSpecifier}");

    public UiCommitReceipt InsertIntoSlot(string instanceNodeId, string slotName, string widgetType, Dictionary<string, UiPropValue>? props = null) =>
        CommitOperations(new[] { new UiOperation { Op = UiOpKind.Insert, Parent = instanceNodeId, Slot = slotName, NodeType = widgetType, Ref = "$new", Props = props ?? DefaultInsertProps(widgetType) } }, $"Insert {widgetType} in {instanceNodeId}.{slotName}");

    // Persists a shared component template separately from document instance edits without mutating pinned instances (Spec 0259 R3).
    public bool SaveComponentTemplate(UiComponentDefinition definition, out string? savedPath, out IReadOnlyList<UiDiagnostic> diagnostics)
    {
        savedPath = null;
        string? baseDir = _loadedCatalogDir ?? (BackingPath is not null ? Path.GetDirectoryName(BackingPath) : null);
        if (string.IsNullOrEmpty(baseDir))
        {
            diagnostics = new[] { UiDiagnostic.Error(UiErrorCode.InvalidDocument, "Load a project catalog or save the document before saving a component template.") };
            return false;
        }
        definition.Digest = definition.ComputeCanonicalDigest();
        string compDir = Path.Combine(baseDir, "components");
        Directory.CreateDirectory(compDir);
        string safeVer = definition.Version.Replace('.', '_');
        string fileName = $"{definition.Id}_{safeVer}.ui_component.json";
        string filePath = Path.Combine(compDir, fileName);
        File.WriteAllText(filePath, UiComponentResolver.SerializeComponent(definition), new System.Text.UTF8Encoding(false));
        RegisterCatalogArrayEntry(baseDir, "components", $"components/{fileName}");
        savedPath = filePath;
        return LoadProjectCatalog(baseDir, out diagnostics);
    }

    // Adds or updates a document state controller (e.g., saveState with noSave/hasSave) inside the single-writer session (Spec 0254 R4).
    public bool SetControllerDefinition(UiControllerDefinition controller)
    {
        if (_documentId is null) return false;
        bool ok = RunSession(s => s.SetControllerDefinition(_documentId, controller, out _));
        if (!ok) return false;
        SyncFromSession();
        return true;
    }

    public bool RemoveController(string controllerName)
    {
        if (_documentId is null) return false;
        bool ok = RunSession(s => s.RemoveController(_documentId, controllerName, out _));
        if (!ok) return false;
        SyncFromSession();
        return true;
    }

    // Upserts a bilingual localization entry in ui_catalog.json and reloads the catalog (Scenario A minimal menu authoring).
    public bool SetCatalogLocalizationEntry(string locale, string key, string value, out string? error)
    {
        error = null;
        string? baseDir = _loadedCatalogDir ?? (BackingPath is not null ? Path.GetDirectoryName(BackingPath) : null);
        if (string.IsNullOrEmpty(baseDir)) { error = "Load a project catalog or save the document first."; return false; }
        string catPath = Path.Combine(baseDir, "ui_catalog.json");
        if (!File.Exists(catPath))
            File.WriteAllText(catPath, """{"schema":"atlantis.ui_catalog/1","dataPorts":[],"actions":[],"localization":{}}""" + "\n", new System.Text.UTF8Encoding(false));
        string prevText = File.ReadAllText(catPath);
        try
        {
            JsonNode? root = JsonNode.Parse(prevText);
            if (root is not JsonObject obj) { error = "Invalid ui_catalog.json root object."; return false; }
            if (obj["localization"] is not JsonObject locObj)
            {
                locObj = new JsonObject();
                obj["localization"] = locObj;
            }
            if (locObj[locale] is not JsonObject langObj)
            {
                langObj = new JsonObject();
                locObj[locale] = langObj;
            }
            langObj[key] = value;
            File.WriteAllText(catPath, obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n", new System.Text.UTF8Encoding(false));
            if (!LoadProjectCatalog(baseDir, out var diags))
            {
                File.WriteAllText(catPath, prevText, new System.Text.UTF8Encoding(false));
                error = diags.FirstOrDefault()?.Message ?? "Catalog reload failed.";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            File.WriteAllText(catPath, prevText, new System.Text.UTF8Encoding(false));
            error = ex.Message;
            return false;
        }
    }

    private static void RegisterCatalogArrayEntry(string baseDir, string arrayKey, string relativePath)
    {
        string catPath = Path.Combine(baseDir, "ui_catalog.json");
        if (!File.Exists(catPath)) return;
        JsonNode? root = JsonNode.Parse(File.ReadAllText(catPath));
        if (root is not JsonObject obj) return;
        if (obj[arrayKey] is not JsonArray arr)
        {
            arr = new JsonArray();
            obj[arrayKey] = arr;
        }
        foreach (JsonNode? item in arr)
            if (item is JsonValue v && string.Equals(v.GetValue<string>(), relativePath, StringComparison.OrdinalIgnoreCase))
                return;
        arr.Add(relativePath);
        File.WriteAllText(catPath, obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n", new System.Text.UTF8Encoding(false));
    }

    public IReadOnlyDictionary<string, IReadOnlyList<string>> GetPreviewControllers()
    {
        var map = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        if (_previewInstance is null) return map;
        foreach (UiControllerDefinition ctrl in _previewInstance.ResolvedDocument.Controllers)
            map[ctrl.Name] = ctrl.Pages;
        return map;
    }

    public bool SetPreviewControllerPage(string controllerName, string pageName)
    {
        if (_previewInstance is null) return false;
        bool ok = _previewInstance.SetControllerPage(controllerName, pageName);
        if (ok)
        {
            _previewInstance.UpdateLayout();
            RebuildPreviewBatchesOnly();
            NotifyChanged();
        }
        return ok;
    }

    private static void CollectComponentParts(UiNode node, Dictionary<string, UiComponentPartSchema> parts)
    {
        if (!string.IsNullOrEmpty(node.Type))
        {
            var exposed = new HashSet<string>(StringComparer.Ordinal) { "anchor", "inset", "size", "visible", "opacity" };
            if (node.Type is "Text" or "Button")
            {
                exposed.Add("text"); exposed.Add("textKey");
                exposed.Add("label"); exposed.Add("labelKey");
                exposed.Add("fontSize"); exposed.Add("disabled");
            }
            else if (node.Type == "Image")
            {
                exposed.Add("source"); exposed.Add("tint");
            }
            parts[node.Id] = new UiComponentPartSchema(node.Id, node.Type, exposed);
        }
        foreach (UiNode child in node.Children) CollectComponentParts(child, parts);
    }

    public UiCommitReceipt DeleteNode(string nodeId)
    {
        UiCommitReceipt receipt = CommitOperations(new[] { new UiOperation { Op = UiOpKind.Delete, Target = nodeId } }, $"Delete {nodeId}");
        if (receipt.Ok && string.Equals(SelectedNodeId, nodeId, StringComparison.Ordinal))
        {
            SelectedNodeId = _cachedDocument?.Root.Id;
            SaveActiveTabCursor();
        }
        NotifyChanged();
        return receipt;
    }

    public UiCommitReceipt ReorderNode(string nodeId, int newIndex) =>
        CommitOperations(new[] { new UiOperation { Op = UiOpKind.Reorder, Target = nodeId, Index = newIndex } }, $"Reorder {nodeId}");

    public UiCommitReceipt SetProperty(string nodeId, string property, UiPropValue value, string? partId = null)
    {
        (string target, string? resolvedPart) = ResolveTargetAndPart(nodeId, partId);
        return CommitOperations(new[] { new UiOperation { Op = UiOpKind.SetProperty, Target = target, Property = property, Value = value, PartId = resolvedPart } }, $"Set {nodeId}.{property}");
    }

    public UiCommitReceipt ResetProperty(string nodeId, string property, string? partId = null)
    {
        (string target, string? resolvedPart) = ResolveTargetAndPart(nodeId, partId);
        return CommitOperations(new[] { new UiOperation { Op = UiOpKind.ClearOverride, Target = target, Property = property, PartId = resolvedPart } }, $"Reset {nodeId}.{property}");
    }

    public UiCommitReceipt SetBinding(string nodeId, string port, string source)
    {
        (string target, string? resolvedPart) = ResolveTargetAndPart(nodeId, null);
        string qualifiedPort = resolvedPart is null || port.Contains('.') ? port : $"{resolvedPart}.{port}";
        return CommitOperations(new[] { new UiOperation { Op = UiOpKind.BindData, Target = target, Port = qualifiedPort, Source = source } }, $"Bind {nodeId}.{port}");
    }

    public UiCommitReceipt SetAction(string nodeId, string eventName, string action)
    {
        (string target, string? resolvedPart) = ResolveTargetAndPart(nodeId, null);
        string qualifiedEvent = resolvedPart is null || eventName.Contains('.') ? eventName : $"{resolvedPart}.{eventName}";
        return CommitOperations(new[] { new UiOperation { Op = UiOpKind.BindAction, Target = target, Event = qualifiedEvent, Action = action } }, $"Action {nodeId}.{eventName}");
    }

    private (string Target, string? PartId) ResolveTargetAndPart(string nodeId, string? explicitPartId)
    {
        if (!string.IsNullOrEmpty(explicitPartId) || _cachedDocument is null) return (nodeId, explicitPartId);
        if (_cachedDocument.Root.FindNode(nodeId) is not null) return (nodeId, null);
        if (UiComponentResolver.TryResolveExpandedPart(_cachedDocument, _projectCatalog?.Components, nodeId, out UiExpandedPartTarget? part) && part is not null)
            return (part.InstanceNode.Id, part.PartId);
        return (nodeId, null);
    }

    public UiCommitReceipt SetLock(string nodeId, UiLockScope scope, bool locked) =>
        CommitOperations(new[] { new UiOperation { Op = UiOpKind.SetLock, Target = nodeId, LockScope = scope, Locked = locked } }, $"{(locked ? "Lock" : "Unlock")} {nodeId}.{scope}");

    public bool BeginCanvasDrag(string nodeId, float pointerScreenX, float pointerScreenY, out string? refusalReason)
    {
        refusalReason = null;
        if (Mode != UiEditorMode.Edit || _cachedDocument is null || _previewInstance is null)
        {
            refusalReason = "Canvas drag is only available in Edit mode with an open document.";
            return false;
        }
        bool ok = _drag.TryBeginDrag(_cachedDocument, _previewInstance, _session.Catalog, _cachedLocks, nodeId, pointerScreenX, pointerScreenY, out refusalReason, _revision, _projectCatalog?.Components);
        if (!ok && refusalReason is not null)
        {
            _diagnostics.Clear();
            _diagnostics.Add(UiDiagnostic.Error(UiErrorCode.LayoutControlledProperty, refusalReason, nodeId: nodeId, currentRevision: _revision));
        }
        NotifyChanged();
        return ok;
    }

    public UiDragPreviewState? UpdateCanvasDrag(float pointerScreenX, float pointerScreenY)
    {
        if (!_drag.IsDragging || _previewInstance is null) return null;
        UiDragPreviewState? preview = _drag.UpdateDrag(_previewInstance.ViewportTransform, pointerScreenX, pointerScreenY, SnapEnabled);
        NotifyChanged();
        return preview;
    }

    public UiCommitReceipt? CommitCanvasDrag()
    {
        if (!_drag.IsDragging) return null;
        string nodeId = _drag.Current?.NodeId ?? "";
        ulong baseRev = _drag.BaseRevision;
        IReadOnlyList<UiOperation> ops = _drag.BuildCommitOperations();
        _drag.Cancel();
        if (ops.Count == 0)
        {
            NotifyChanged();
            return null;
        }
        return CommitOperationsAtRevision(baseRev > 0 ? baseRev : _revision, ops, $"Move {nodeId}");
    }

    public void CancelCanvasDrag()
    {
        _drag.Cancel();
        NotifyChanged();
    }

    public bool Undo(out string label)
    {
        label = "";
        if (_documentId is null) return false;
        string reqId = $"editor-undo-{++_reqCounter}";
        UiCommitReceipt receipt = RunSession(s =>
        {
            s.TryRead(_documentId, out _, out ulong curRev, out _);
            return s.Undo(_documentId, curRev, reqId);
        });
        ApplyReceipt(receipt, recordUndoLane: false);
        label = receipt.Ok ? $"Undo UI (r{receipt.Revision})" : "";
        return receipt.Ok;
    }

    public bool Redo(out string label)
    {
        label = "";
        if (_documentId is null) return false;
        string reqId = $"editor-redo-{++_reqCounter}";
        UiCommitReceipt receipt = RunSession(s =>
        {
            s.TryRead(_documentId, out _, out ulong curRev, out _);
            return s.Redo(_documentId, curRev, reqId);
        });
        ApplyReceipt(receipt, recordUndoLane: false);
        label = receipt.Ok ? $"Redo UI (r{receipt.Revision})" : "";
        return receipt.Ok;
    }

    public void SelectNode(string? nodeId)
    {
        if (string.Equals(SelectedNodeId, nodeId, StringComparison.Ordinal) &&
            (_selectedNodeIds.Count == (nodeId is null ? 0 : 1))) return;
        SelectedNodeId = nodeId;
        _selectionAnchorId = nodeId;
        _selectedNodeIds.Clear();
        if (!string.IsNullOrEmpty(nodeId)) _selectedNodeIds.Add(nodeId);
        HighlightedDiagnosticProperty = null;
        SaveActiveTabCursor();
        NotifyChanged();
    }

    // Replaces multi-selection with a deduplicated ordered node list (Spec 0268 R1).
    public void SelectNodes(IEnumerable<string> nodeIds)
    {
        _selectedNodeIds.Clear();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string id in nodeIds)
            if (!string.IsNullOrWhiteSpace(id) && seen.Add(id)) _selectedNodeIds.Add(id);
        SelectedNodeId = _selectedNodeIds.Count > 0 ? _selectedNodeIds[0] : null;
        _selectionAnchorId = SelectedNodeId;
        HighlightedDiagnosticProperty = null;
        SaveActiveTabCursor();
        NotifyChanged();
    }

    public void ToggleSelectNode(string nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId)) return;
        int idx = _selectedNodeIds.FindIndex(id => string.Equals(id, nodeId, StringComparison.Ordinal));
        if (idx >= 0) _selectedNodeIds.RemoveAt(idx);
        else _selectedNodeIds.Add(nodeId);
        SelectedNodeId = _selectedNodeIds.Count > 0 ? _selectedNodeIds[0] : null;
        if (_selectedNodeIds.Count <= 1) _selectionAnchorId = SelectedNodeId;
        HighlightedDiagnosticProperty = null;
        SaveActiveTabCursor();
        NotifyChanged();
    }

    // Selects contiguous visible hierarchy range between anchor and target for Shift+Click (Spec 0275 R1).
    public void SelectNodeRange(IReadOnlyList<string> orderedVisibleIds, string targetNodeId)
    {
        if (string.IsNullOrWhiteSpace(targetNodeId)) return;
        string anchor = _selectionAnchorId ?? SelectedNodeId ?? targetNodeId;
        int aIdx = -1, tIdx = -1;
        for (int i = 0; i < orderedVisibleIds.Count; ++i)
        {
            if (aIdx < 0 && string.Equals(orderedVisibleIds[i], anchor, StringComparison.Ordinal)) aIdx = i;
            if (tIdx < 0 && string.Equals(orderedVisibleIds[i], targetNodeId, StringComparison.Ordinal)) tIdx = i;
        }
        if (aIdx < 0 || tIdx < 0)
        {
            SelectNode(targetNodeId);
            return;
        }
        int start = Math.Min(aIdx, tIdx);
        int end = Math.Max(aIdx, tIdx);
        _selectedNodeIds.Clear();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = start; i <= end; ++i)
            if (seen.Add(orderedVisibleIds[i])) _selectedNodeIds.Add(orderedVisibleIds[i]);
        SelectedNodeId = _selectedNodeIds.Count > 0 ? _selectedNodeIds[0] : null;
        _selectionAnchorId = anchor;
        HighlightedDiagnosticProperty = null;
        SaveActiveTabCursor();
        NotifyChanged();
    }

    public void ClearSelection()
    {
        _selectedNodeIds.Clear();
        SelectedNodeId = null;
        _selectionAnchorId = null;
        HighlightedDiagnosticProperty = null;
        SaveActiveTabCursor();
        NotifyChanged();
    }

    // M10.1 atomic batch authoring operations: 1 atomic transaction & 1 Undo per document (Spec 0268 R1).
    public UiCommitReceipt AlignSelected(UiAlignMode mode, IReadOnlyList<string>? targetNodeIds = null)
    {
        if (_cachedDocument is null || _previewInstance is null)
            return FailBatch("Align", "No active UI document.");
        _previewInstance.UpdateLayout();
        IReadOnlyList<string> ids = targetNodeIds ?? _selectedNodeIds;
        UiBatchBuildResult built = UiBatchEditOperations.BuildAlign(_cachedDocument, _previewInstance, _session.Catalog, _cachedLocks, ids, mode);
        return CommitBatchResult(built);
    }

    public UiCommitReceipt DistributeSelected(UiDistributeAxis axis, IReadOnlyList<string>? targetNodeIds = null)
    {
        if (_cachedDocument is null || _previewInstance is null)
            return FailBatch("Distribute", "No active UI document.");
        _previewInstance.UpdateLayout();
        IReadOnlyList<string> ids = targetNodeIds ?? _selectedNodeIds;
        UiBatchBuildResult built = UiBatchEditOperations.BuildDistribute(_cachedDocument, _previewInstance, _session.Catalog, _cachedLocks, ids, axis);
        return CommitBatchResult(built);
    }

    public UiCommitReceipt BatchSetProperty(string property, UiPropValue value, string? partId = null, IReadOnlyList<string>? targetNodeIds = null)
    {
        if (_cachedDocument is null) return FailBatch("BatchSetProperty", "No active UI document.");
        IReadOnlyList<string> ids = targetNodeIds ?? _selectedNodeIds;
        UiBatchBuildResult built = UiBatchEditOperations.BuildBatchSetProperty(_cachedDocument, _cachedLocks, ids, property, value, partId);
        return CommitBatchResult(built);
    }

    public UiCommitReceipt BatchResetProperty(string property, string? partId = null, IReadOnlyList<string>? targetNodeIds = null)
    {
        if (_cachedDocument is null) return FailBatch("BatchResetProperty", "No active UI document.");
        IReadOnlyList<string> ids = targetNodeIds ?? _selectedNodeIds;
        UiBatchBuildResult built = UiBatchEditOperations.BuildBatchClearOverride(_cachedDocument, _cachedLocks, ids, property, partId);
        return CommitBatchResult(built);
    }

    public UiCommitReceipt BatchBindData(string port, string dataSource, string? partId = null, IReadOnlyList<string>? targetNodeIds = null)
    {
        if (_cachedDocument is null) return FailBatch("BatchBindData", "No active UI document.");
        IReadOnlyList<string> ids = targetNodeIds ?? _selectedNodeIds;
        UiBatchBuildResult built = UiBatchEditOperations.BuildBatchBindData(_cachedDocument, _cachedLocks, ids, port, dataSource, partId);
        return CommitBatchResult(built);
    }

    public IReadOnlyList<UiComponentInstanceMatch> FindComponentInstances(string componentIdOrSpecifier, bool allOpenDocuments = false)
    {
        if (!allOpenDocuments)
            return _cachedDocument is null ? Array.Empty<UiComponentInstanceMatch>() : UiBatchEditOperations.FindComponentInstances(_cachedDocument, componentIdOrSpecifier);
        var all = new List<UiComponentInstanceMatch>();
        foreach (string tabId in _tabOrder)
        {
            UiDocument? doc = null;
            if (RunSession(s => s.TryRead(tabId, out doc, out _, out _)) && doc is not null)
                all.AddRange(UiBatchEditOperations.FindComponentInstances(doc, componentIdOrSpecifier));
        }
        return all;
    }

    public UiCommitReceipt BatchReplaceComponent(string targetSpecifier, IReadOnlyList<string>? instanceNodeIds = null, string? expectedDigest = null)
    {
        if (_cachedDocument is null) return FailBatch("BatchReplaceComponent", "No active UI document.");
        IReadOnlyList<string> ids = instanceNodeIds ?? _selectedNodeIds;
        UiBatchBuildResult built = UiBatchEditOperations.BuildBatchReplaceComponent(_cachedDocument, _cachedLocks, _projectCatalog, ids, targetSpecifier, expectedDigest);
        return CommitBatchResult(built);
    }

    // Jumps editor selection & property highlight directly to a diagnostic target across open tabs (Spec 0268 R1).
    public bool JumpToDiagnostic(UiDiagnostic diagnostic, string? documentId = null)
    {
        if (!string.IsNullOrWhiteSpace(documentId) && !string.Equals(documentId, _documentId, StringComparison.Ordinal))
            if (!SwitchToDocument(documentId)) return false;
        if (string.IsNullOrWhiteSpace(diagnostic.NodeId)) return false;
        SelectedNodeId = diagnostic.NodeId;
        _selectedNodeIds.Clear();
        _selectedNodeIds.Add(diagnostic.NodeId);
        HighlightedDiagnosticProperty = diagnostic.Property;
        SaveActiveTabCursor();
        NotifyChanged();
        return true;
    }

    public bool JumpToDiagnostic(int index)
    {
        if (index < 0 || index >= _diagnostics.Count) return false;
        _diagnosticCursor = index;
        return JumpToDiagnostic(_diagnostics[index]);
    }

    public bool JumpToNextDiagnostic()
    {
        if (_diagnostics.Count == 0) return false;
        for (int offset = 1; offset <= _diagnostics.Count; ++offset)
        {
            int idx = (_diagnosticCursor + offset) % _diagnostics.Count;
            if (!string.IsNullOrWhiteSpace(_diagnostics[idx].NodeId))
            {
                _diagnosticCursor = idx;
                return JumpToDiagnostic(_diagnostics[idx]);
            }
        }
        return false;
    }

    private UiCommitReceipt CommitBatchResult(UiBatchBuildResult built)
    {
        if (!built.Ok)
        {
            var fail = new UiCommitReceipt(false, _documentId ?? "", "", _revision, false, Array.Empty<UiDiffEntry>(), built.Diagnostics, new Dictionary<string, string>());
            ApplyReceipt(fail, recordUndoLane: false);
            return fail;
        }
        if (built.Operations.Count == 0)
            return new UiCommitReceipt(true, _documentId ?? "", "", _revision, false, Array.Empty<UiDiffEntry>(), Array.Empty<UiDiagnostic>(), new Dictionary<string, string>());
        return CommitOperations(built.Operations, built.Summary);
    }

    private UiCommitReceipt FailBatch(string summary, string message) =>
        new(false, _documentId ?? "", "", _revision, false, Array.Empty<UiDiffEntry>(),
            new[] { UiDiagnostic.Error(UiErrorCode.InvalidDocument, $"{summary}: {message}") },
            new Dictionary<string, string>());

    // Pure hit test without mutating selection so Canvas Ctrl/Shift multi-select preserves ordered selection (Spec 0275 R1).
    public string? HitTestNodeAtScreenPoint(float screenX, float screenY)
    {
        if (_previewInstance is null) return null;
        _previewInstance.UpdateLayout();
        if (!_previewInstance.ViewportTransform.TryScreenToCanvas(screenX, screenY, out float cx, out float cy)) return null;
        return HitTestEditable(_previewInstance.Root, cx, cy)?.Id;
    }

    public string? PickNodeAtScreenPoint(float screenX, float screenY)
    {
        string? hitId = HitTestNodeAtScreenPoint(screenX, screenY);
        if (hitId is not null) SelectNode(hitId);
        return hitId;
    }

    public void SetViewportPreset(UiViewportPreset preset)
    {
        ViewportPreset = preset;
        if (_previewInstance is not null)
        {
            _previewInstance.AttachViewport(preset.Width, preset.Height, preset.SafeArea);
            RebuildPreview();
        }
        NotifyChanged();
    }

    public void SetMode(UiEditorMode mode)
    {
        if (Mode == mode) return;
        _drag.Cancel();
        Mode = mode;
        RebuildPreview();
        SaveActiveTabCursor();
        NotifyChanged();
    }

    public void SetShowSafeAreaOverlay(bool show)
    {
        ShowSafeAreaOverlay = show;
        NotifyChanged();
    }

    public void SetSnapEnabled(bool enabled)
    {
        SnapEnabled = enabled;
        NotifyChanged();
    }

    public void SetShowGrid(bool show)
    {
        if (ShowGrid == show) return;
        ShowGrid = show;
        NotifyChanged();
    }

    public void SetZoomFactor(double? zoom)
    {
        double? clamped = zoom.HasValue ? Math.Clamp(zoom.Value, 0.25, 2.0) : null;
        if (ZoomFactor == clamped) return;
        ZoomFactor = clamped;
        NotifyChanged();
    }

    public void SetLocale(string locale)
    {
        string normalized = string.IsNullOrWhiteSpace(locale) ? "en" : locale.Trim();
        if (string.Equals(Locale, normalized, StringComparison.Ordinal)) return;
        Locale = normalized;
        RebuildPreview();
        SaveActiveTabCursor();
        NotifyChanged();
    }

    public void SetMockData(string key, string value)
    {
        _mockData[key] = value;
        ApplyMockDataToPreview();
        RebuildPreviewBatchesOnly();
        NotifyChanged();
    }

    public UiInputResult DispatchPreviewInput(in UiInputSnapshot input)
    {
        if (Mode != UiEditorMode.InteractivePreview || _previewInstance is null) return default;
        UiInputResult res = _previewInstance.ProcessInput(in input, ++_previewFrame);
        while (_previewInstance.Actions.TryDequeue(out UiActionEvent ev))
            _previewActions.Add(new UiPreviewActionEntry(ev.FrameIndex, ev.ActionId, ev.SourceNodeId));
        RebuildPreviewBatchesOnly();
        NotifyChanged();
        return res;
    }

    public UiEditorPlaytestSnapshot BeginPlaytest()
    {
        _drag.Cancel();
        _playtestSnapshot = new UiEditorPlaytestSnapshot(
            _documentId, _revision, SelectedNodeId, Mode, ViewportPreset, ShowSafeAreaOverlay, SnapEnabled, HasUnsavedChanges);
        NotifyChanged();
        return _playtestSnapshot;
    }

    public UiEditorPlaytestSnapshot? EndPlaytest()
    {
        UiEditorPlaytestSnapshot? snap = _playtestSnapshot;
        if (snap is null) return null;
        _playtestSnapshot = null;
        if (!string.IsNullOrEmpty(snap.DocumentId) &&
            !string.Equals(_documentId, snap.DocumentId, StringComparison.Ordinal) &&
            _tabs.ContainsKey(snap.DocumentId))
            SwitchToDocument(snap.DocumentId);

        string? restoredSel = snap.SelectedNodeId;
        if (_cachedDocument is not null)
        {
            bool validInActive = restoredSel is not null &&
                (_cachedDocument.Root.FindNode(restoredSel) is not null ||
                 UiComponentResolver.TryResolveExpandedPart(_cachedDocument, _projectCatalog?.Components, restoredSel, out _));
            SelectedNodeId = validInActive ? restoredSel : _cachedDocument.Root.Id;
            _selectedNodeIds.Clear();
            if (SelectedNodeId is not null) _selectedNodeIds.Add(SelectedNodeId);
        }
        else
        {
            SelectedNodeId = null;
            _selectedNodeIds.Clear();
        }
        Mode = snap.Mode;
        ViewportPreset = snap.ViewportPreset;
        ShowSafeAreaOverlay = snap.ShowSafeAreaOverlay;
        SnapEnabled = snap.SnapEnabled;
        SaveActiveTabCursor();
        RebuildPreview();
        NotifyChanged();
        return snap;
    }

    public void SyncFromSession(ulong minRevision = 0)
    {
        if (_documentId is null || _disposed) return;
        bool ok = RunSession(s =>
        {
            if (!s.TryRead(_documentId, out UiDocument? doc, out ulong rev, out UiLockSet? locks) || doc is null) return false;
            if (minRevision > 0 && rev < _revision) return false;
            _cachedDocument = doc;
            _revision = rev;
            _cachedLocks = locks ?? new UiLockSet();
            return true;
        });
        if (!ok) return;
        if (_cachedDocument is not null)
        {
            _selectedNodeIds.RemoveAll(id =>
                _cachedDocument.Root.FindNode(id) is null &&
                !UiComponentResolver.TryResolveExpandedPart(_cachedDocument, _projectCatalog?.Components, id, out _));
            if (SelectedNodeId is not null &&
                _cachedDocument.Root.FindNode(SelectedNodeId) is null &&
                !UiComponentResolver.TryResolveExpandedPart(_cachedDocument, _projectCatalog?.Components, SelectedNodeId, out _))
            {
                SelectedNodeId = _selectedNodeIds.Count > 0 ? _selectedNodeIds[0] : _cachedDocument.Root.Id;
                if (_selectedNodeIds.Count == 0 && SelectedNodeId is not null) _selectedNodeIds.Add(SelectedNodeId);
            }
        }
        RebuildPreview();
        SaveActiveTabCursor();
        NotifyChanged();
    }

    public IReadOnlyList<UiHierarchyItem> GetHierarchy() =>
        _cachedDocument is null ? Array.Empty<UiHierarchyItem>() : UiInspectorProjection.BuildHierarchy(_cachedDocument, _cachedLocks, _diagnostics, _projectCatalog?.Components);

    public UiInspectorSnapshot? GetSelectedInspector() =>
        _cachedDocument is null ? null : UiInspectorProjection.BuildInspector(_cachedDocument, _cachedLocks, _session.Catalog, SelectedNodeId, _projectCatalog?.Components, _previewInstance?.Controllers.ActivePages);

    public UiBatchInspectorSnapshot? GetBatchInspector(IReadOnlyList<string>? nodeIds = null) =>
        _cachedDocument is null ? null : UiInspectorProjection.BuildBatchInspector(_cachedDocument, _cachedLocks, _session.Catalog, nodeIds ?? _selectedNodeIds, _projectCatalog?.Components, _previewInstance?.Controllers.ActivePages);

    public UiResolvedLayoutInfo? GetSelectedLayoutInfo() =>
        SelectedNodeId is not null && _previewInstance?.FindNode(SelectedNodeId) is { } rn ? rn.LayoutInfo : null;

    public string? GetSelectedLayoutSummary() =>
        SelectedNodeId is not null && _previewInstance?.FindNode(SelectedNodeId) is { } rn ? FormatLayoutSummary(rn) : null;

    // Formats concise per-axis size source, clamp flags, grid column count, and conflict marker for canvas/inspector (Spec 0258 R4).
    public static string FormatLayoutSummary(UiRuntimeNode node)
    {
        UiResolvedLayoutInfo li = node.LayoutInfo;
        string wClamp = li.WidthClampedMin ? "↑min" : (li.WidthClampedMax ? "↓max" : string.Empty);
        string hClamp = li.HeightClampedMin ? "↑min" : (li.HeightClampedMax ? "↓max" : string.Empty);
        string text = string.Format(
            CultureInfo.InvariantCulture,
            "W:{0}{1}({2:0}) H:{3}{4}({5:0})",
            li.WidthSource, wClamp, node.CanvasRect.Width,
            li.HeightSource, hClamp, node.CanvasRect.Height);
        if (li.EffectiveGridColumns > 0) text += $" · {li.EffectiveGridColumns} cols";
        if (li.HasConflict) text += " · CONFLICT";
        return text;
    }

    public IReadOnlyList<UiTransactionRecord> GetHistory() =>
        _documentId is null ? Array.Empty<UiTransactionRecord>() : RunSession(s => s.GetHistory(_documentId).ToList());

    // M10.3 per-document/group review queue & separate shared-template authorization controls (Spec 0268 R3).
    public void SetSharedTemplateWriteAuthorization(bool allow)
    {
        RunSession(s => { s.Policy = s.Policy with { AllowSharedTemplateWrites = allow }; return true; });
        NotifyChanged();
    }

    public UiReviewProposal StageReviewProposal(
        string groupId,
        IReadOnlyList<UiOperation> operations,
        string? documentId = null,
        UiActorKind actor = UiActorKind.Ai,
        string? summary = null,
        bool touchesSharedTemplate = false,
        UiEditScope? scope = null)
    {
        string docId = documentId ?? _documentId ?? string.Empty;
        UiReviewProposal prop = RunSession(s =>
        {
            s.TryRead(docId, out _, out ulong rev, out _);
            var req = new UiCommitRequest(docId, rev, $"stage_{groupId}_{++_reqCounter}", operations, actor, summary ?? groupId, scope);
            return _reviewQueue.Stage(s, groupId, req, touchesSharedTemplate, locale: Locale);
        });
        NotifyChanged();
        return prop;
    }

    public UiCommitReceipt AcceptReviewProposal(string proposalId)
    {
        UiCommitReceipt receipt = RunSession(s => _reviewQueue.Accept(s, proposalId, humanApproved: true));
        if (string.Equals(receipt.DocumentId, _documentId, StringComparison.Ordinal))
            ApplyReceipt(receipt, recordUndoLane: true);
        else
            NotifyChanged();
        return receipt;
    }

    public bool RejectReviewProposal(string proposalId)
    {
        bool ok = _reviewQueue.Reject(proposalId);
        if (ok) NotifyChanged();
        return ok;
    }

    public UiCommitReceipt UndoReviewProposal(string proposalId)
    {
        UiCommitReceipt receipt = RunSession(s => _reviewQueue.UndoAccepted(s, proposalId));
        if (string.Equals(receipt.DocumentId, _documentId, StringComparison.Ordinal))
            ApplyReceipt(receipt, recordUndoLane: false);
        else
            NotifyChanged();
        return receipt;
    }

    public UiCommitReceipt RedoReviewProposal(string proposalId)
    {
        UiCommitReceipt receipt = RunSession(s => _reviewQueue.Redo(s, proposalId));
        if (string.Equals(receipt.DocumentId, _documentId, StringComparison.Ordinal))
            ApplyReceipt(receipt, recordUndoLane: false);
        else
            NotifyChanged();
        return receipt;
    }

    public UiReviewProposal? RebaseReviewProposal(string proposalId)
    {
        UiReviewProposal? rebased = RunSession(s => _reviewQueue.RebaseProposal(s, proposalId, locale: Locale));
        if (rebased is not null) NotifyChanged();
        return rebased;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopLoopbackServer();
        _previewInstance?.Dispose();
        _previewInstance = null;
    }

    private void OnExternalDocumentChanged(string docId, ulong rev)
    {
        if (_disposed) return;
        if (string.Equals(docId, _documentId, StringComparison.Ordinal))
        {
            if (_uiDispatcher is { } dispatch) dispatch(() => SyncFromSession(rev));
            else SyncFromSession(rev);
        }
        else if (_tabs.ContainsKey(docId))
        {
            if (_uiDispatcher is { } dispatch) dispatch(NotifyChanged);
            else NotifyChanged();
        }
    }

    private void OnExternalReviewProposalStaged(UiReviewProposal proposal)
    {
        if (_disposed) return;
        if (_uiDispatcher is { } dispatch) dispatch(NotifyChanged);
        else NotifyChanged();
    }

    // Synchronizes tab saved revision & backing path when loopback ui.save persists a revision to disk (Spec 0269 R3).
    private void OnExternalDocumentSaved(string docId, ulong savedRev, string? path, string? sha256)
    {
        if (_disposed) return;
        void ApplySaveSync()
        {
            if (_disposed) return;
            if (_tabs.TryGetValue(docId, out TabState? tab))
            {
                if (savedRev > tab.LastSavedRevision) tab.LastSavedRevision = savedRev;
                if (!string.IsNullOrWhiteSpace(path)) tab.BackingPath = Path.GetFullPath(path);
            }
            if (string.Equals(docId, _documentId, StringComparison.Ordinal) && savedRev > _lastSavedRevision)
                _lastSavedRevision = savedRev;
            NotifyChanged();
        }
        if (_uiDispatcher is { } dispatch) dispatch(ApplySaveSync);
        else ApplySaveSync();
    }

    private void ApplyReceipt(UiCommitReceipt receipt, bool recordUndoLane)
    {
        if (receipt.Ok)
        {
            _diagnostics.Clear();
            _diagnostics.AddRange(receipt.Diagnostics);
            if (recordUndoLane) _undoRouter?.RecordUiEdit();
            SyncFromSession();
        }
        else
        {
            // Resync view on StaleRevision so designer sees concurrent edits while keeping refusal diagnostics visible.
            if (receipt.Diagnostics.Any(static d => d.Code == UiErrorCode.StaleRevision))
                SyncFromSession();
            _diagnostics.Clear();
            _diagnostics.AddRange(receipt.Diagnostics);
            NotifyChanged();
        }
    }

    private void RebuildPreview()
    {
        if (_cachedDocument is null) return;
        string? overrideError = PreviewValidatorOverride?.Invoke(_cachedDocument);
        if (!string.IsNullOrEmpty(overrideError))
        {
            _previewError = overrideError;
            _diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidDocument, overrideError, currentRevision: _revision));
            return;
        }

        try
        {
            UiFontRegistry activeFonts = _projectCatalog is { HasBakedFonts: true } ? _projectCatalog.Fonts : _fonts;
            _textureRegistry.SetCatalog(_projectCatalog);
            _previewInstance?.Dispose();
            _previewInstance = new UiInstance(_cachedDocument, activeFonts, _textureRegistry, _projectCatalog, _previewData, Locale);
            _previewInstance.AttachViewport(ViewportPreset.Width, ViewportPreset.Height, ViewportPreset.SafeArea);
            ApplyMockDataToPreview();
            _previewInstance.UpdateLayout();
            foreach (UiDiagnostic d in _previewInstance.Diagnostics) _diagnostics.Add(d);
            _lastGoodBatches = CloneBatches(_previewInstance.BuildBatches());
            _lastGoodRevision = _revision;
            _previewError = null;
        }
        catch (Exception ex)
        {
            _previewError = ex.Message;
            _diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidDocument, $"Preview failed: {ex.Message}", currentRevision: _revision));
        }
    }

    private void RebuildPreviewBatchesOnly()
    {
        if (_previewInstance is null) return;
        _lastGoodBatches = CloneBatches(_previewInstance.BuildBatches());
        _lastGoodRevision = _revision;
        _previewError = null;
    }

    private void ApplyMockDataToPreview()
    {
        if (_previewInstance is null || _cachedDocument is null || _mockData.Count == 0) return;
        foreach (var kv in _mockData)
        {
            UiPropKind kind = _projectCatalog is not null && _projectCatalog.DataPorts.TryGetValue(kv.Key, out UiCatalogDataPort? dp)
                ? dp.Kind
                : UiPropKind.String;
            UiPortId pid = _previewData.RegisterPort(kv.Key, kind);
            switch (kind)
            {
                case UiPropKind.Int when long.TryParse(kv.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long iv):
                    _previewData.SetInt(pid, iv); break;
                case UiPropKind.Double when double.TryParse(kv.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double dv):
                    _previewData.SetFloat(pid, dv); break;
                case UiPropKind.Bool when bool.TryParse(kv.Value, out bool bv):
                    _previewData.SetBool(pid, bv); break;
                case UiPropKind.StringList:
                {
                    string[] rawItems = kv.Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                    var items = new List<UiCollectionItem>(rawItems.Length);
                    for (int idx = 0; idx < rawItems.Length; ++idx)
                        items.Add(new UiCollectionItem($"item_{idx}", rawItems[idx]));
                    _previewData.SetItems(pid, items);
                    break;
                }
                default:
                    _previewData.SetString(pid, kv.Value); break;
            }
        }
        _previewInstance.SyncBindings();
    }

    private static UiBatchFrame CloneBatches(UiBatchFrame src)
    {
        var copy = new UiBatchFrame();
        copy.Clear(src.ViewportWidth, src.ViewportHeight);
        ReadOnlySpan<UiBatchVertex> verts = src.Vertices;
        ReadOnlySpan<uint> idxs = src.Indices;
        foreach (UiDrawBatch b in src.Batches)
        {
            UiRect clip = new(b.ClipX, b.ClipY, b.ClipWidth, b.ClipHeight);
            for (uint i = 0; i + 5 < b.IndexCount; i += 6)
            {
                UiBatchVertex v0 = verts[(int)idxs[(int)(b.FirstIndex + i)]];
                UiBatchVertex v2 = verts[(int)idxs[(int)(b.FirstIndex + i + 2)]];
                copy.AddQuad(v0.X, v0.Y, v2.X - v0.X, v2.Y - v0.Y, v0.U, v0.V, v2.U, v2.V, v0.R, v0.G, v0.B, v0.A, b.TextureHandle, b.BlendMode, clip);
            }
        }
        return copy;
    }

    private static UiRuntimeNode? HitTestEditable(UiRuntimeNode root, float cx, float cy)
    {
        // Match visual z-layer order when picking nodes in Edit mode (while still allowing Tooltip selection for authoring).
        var order = new List<UiRuntimeNode>(64);
        var overlays = new List<UiRuntimeNode>(8);
        CollectEditOverlays(root, root, overlays);
        overlays.Sort(static (a, b) =>
        {
            int c = (int)a.EffectiveLayer - (int)b.EffectiveLayer;
            if (c != 0) return c;
            c = a.EffectiveZIndex.CompareTo(b.EffectiveZIndex);
            if (c != 0) return c;
            c = a.OpenSequence.CompareTo(b.OpenSequence);
            return c != 0 ? c : a.TreeOrder.CompareTo(b.TreeOrder);
        });
        CollectEditSubtree(root, allowSelfOverlay: true, order);
        foreach (UiRuntimeNode ov in overlays)
            CollectEditSubtree(ov, allowSelfOverlay: true, order);

        for (int i = order.Count - 1; i >= 0; --i)
            if (order[i].CanvasRect.Contains(cx, cy)) return order[i];
        return null;
    }

    private static void CollectEditOverlays(UiRuntimeNode root, UiRuntimeNode node, List<UiRuntimeNode> dest)
    {
        if (!node.IsVisible) return;
        if (node.IsOverlayRoot && !ReferenceEquals(node, root)) dest.Add(node);
        for (int i = 0; i < node.Children.Count; ++i) CollectEditOverlays(root, node.Children[i], dest);
    }

    private static void CollectEditSubtree(UiRuntimeNode node, bool allowSelfOverlay, List<UiRuntimeNode> dest)
    {
        if (!node.IsVisible) return;
        if (node.IsOverlayRoot && !allowSelfOverlay) return;
        dest.Add(node);
        for (int i = 0; i < node.Children.Count; ++i) CollectEditSubtree(node.Children[i], allowSelfOverlay: false, dest);
    }

    private static Dictionary<string, UiPropValue> DefaultInsertProps(string widgetType) => widgetType switch
    {
        "Text" => new() { ["size"] = UiPropValue.FromVec2(240, 36), ["text"] = UiPropValue.FromString("New Text"), ["fontSize"] = UiPropValue.FromDouble(24) },
        "Button" => new() { ["size"] = UiPropValue.FromVec2(200, 48), ["label"] = UiPropValue.FromString("Button") },
        "ProgressBar" => new() { ["size"] = UiPropValue.FromVec2(260, 20), ["value"] = UiPropValue.FromDouble(0.5) },
        "Stack" => new() { ["size"] = UiPropValue.FromVec2(320, 220), ["direction"] = UiPropValue.FromString("vertical"), ["gap"] = UiPropValue.FromDouble(12) },
        "Image" => new() { ["size"] = UiPropValue.FromVec2(128, 128) },
        "Toggle" => new() { ["size"] = UiPropValue.FromVec2(220, 36), ["label"] = UiPropValue.FromString("Toggle Option"), ["checked"] = UiPropValue.FromBool(true) },
        "Slider" => new() { ["size"] = UiPropValue.FromVec2(240, 32), ["min"] = UiPropValue.FromDouble(0), ["max"] = UiPropValue.FromDouble(100), ["step"] = UiPropValue.FromDouble(5), ["value"] = UiPropValue.FromDouble(65) },
        "Dropdown" => new() { ["size"] = UiPropValue.FromVec2(220, 36), ["options"] = UiPropValue.FromStringList(new[] { "Low", "Medium", "High" }), ["selectedIndex"] = UiPropValue.FromInt(1) },
        "InputField" => new() { ["size"] = UiPropValue.FromVec2(260, 36), ["placeholder"] = UiPropValue.FromString("Search...") },
        "List" => new() { ["size"] = UiPropValue.FromVec2(300, 240), ["itemHeight"] = UiPropValue.FromDouble(44), ["gap"] = UiPropValue.FromDouble(4) },
        "Grid" => new() { ["size"] = UiPropValue.FromVec2(420, 320), ["columns"] = UiPropValue.FromInt(4), ["cellSize"] = UiPropValue.FromVec2(92, 92), ["columnGap"] = UiPropValue.FromDouble(8), ["rowGap"] = UiPropValue.FromDouble(8) },
        "Window" => new() { ["size"] = UiPropValue.FromVec2(420, 300), ["title"] = UiPropValue.FromString("Window"), ["open"] = UiPropValue.FromBool(true), ["closable"] = UiPropValue.FromBool(true) },
        "Popup" => new() { ["size"] = UiPropValue.FromVec2(260, 160), ["open"] = UiPropValue.FromBool(true), ["placement"] = UiPropValue.FromString("bottomStart") },
        "Modal" => new() { ["anchor"] = UiPropValue.FromString("center"), ["size"] = UiPropValue.FromVec2(420, 220), ["title"] = UiPropValue.FromString("Confirm"), ["open"] = UiPropValue.FromBool(true), ["dismissOnEscape"] = UiPropValue.FromBool(true) },
        "Tooltip" => new() { ["size"] = UiPropValue.FromVec2(220, 44), ["text"] = UiPropValue.FromString("Tooltip hint"), ["open"] = UiPropValue.FromBool(true), ["placement"] = UiPropValue.FromString("top") },
        _ => new() { ["size"] = UiPropValue.FromVec2(320, 180) },
    };

    private T RunSession<T>(Func<UiAuthoringSession, T> action) =>
        _server is not null ? _server.RunExclusive(action) : action(_session);

    private void NotifyChanged() => StateChanged?.Invoke();

    // Pure-managed texture path registry assigning deterministic handles for Editor Canvas atlas parity (Spec 0249 R7).
    private sealed class UiEditorTextureRegistry : IUiTextureResolver
    {
        private readonly Dictionary<string, (uint Handle, float Width, float Height)> _byKey = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<uint, string> _paths = new();
        private UiProjectCatalog? _catalog;
        private uint _nextHandle = 1u;

        public void SetCatalog(UiProjectCatalog? catalog)
        {
            if (ReferenceEquals(_catalog, catalog)) return;
            _catalog = catalog;
            _byKey.Clear();
            _paths.Clear();
            _nextHandle = 1u;
        }

        public bool TryGetPath(uint handle, out string path) => _paths.TryGetValue(handle, out path!);

        public uint ResolveFontPage(UiFontAsset font, int pageIndex)
        {
            string? path = _catalog?.ResolveFontPagePath(font, pageIndex);
            if (path is null) return 0u;
            return Register(path, font.AtlasWidth, font.AtlasHeight).Handle;
        }

        public uint ResolveImage(string imageSource, out float width, out float height)
        {
            width = 1f; height = 1f;
            string? path = _catalog?.ResolveAssetPath(imageSource);
            if (path is null) return 0u;
            (int w, int h) = ReadPngDimensions(path);
            var entry = Register(path, w, h);
            width = entry.Width;
            height = entry.Height;
            return entry.Handle;
        }

        private (uint Handle, float Width, float Height) Register(string path, float w, float h)
        {
            string full = Path.GetFullPath(path);
            if (_byKey.TryGetValue(full, out var existing)) return existing;
            uint id = _nextHandle++;
            var entry = (id, w > 0f ? w : 1f, h > 0f ? h : 1f);
            _byKey[full] = entry;
            _paths[id] = full;
            return entry;
        }

        private static (int Width, int Height) ReadPngDimensions(string path)
        {
            try
            {
                using FileStream fs = File.OpenRead(path);
                Span<byte> hdr = stackalloc byte[24];
                if (fs.Read(hdr) == 24 && hdr[0] == 137 && hdr[1] == 80 && hdr[2] == 78 && hdr[3] == 71)
                {
                    int w = (hdr[16] << 24) | (hdr[17] << 16) | (hdr[18] << 8) | hdr[19];
                    int h = (hdr[20] << 24) | (hdr[21] << 16) | (hdr[22] << 8) | hdr[23];
                    return (w, h);
                }
            }
            catch { }
            return (1, 1);
        }
    }
}

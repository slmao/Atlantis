using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Atlantis.Ui.Authoring;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Bindings;
using Atlantis.Ui.Core.Components;
using Atlantis.Ui.Core.Controllers;
using Atlantis.Ui.Core.Layout;
using Atlantis.Ui.Core.Runtime;
using Atlantis.Ui.Core.Text;

namespace Atlantis.Editor.Model.UiEditor;

public sealed record UiPreviewActionEntry(ulong Frame, string Action, string NodeId);

// Headless desktop UI editor workspace owning single-writer session, Core preview, snap drag, and Playtest state.
public sealed class UiEditorWorkspaceModel : IUiUndoTarget, IDisposable
{
    private readonly UiAuthoringSession _session;
    private readonly UiDragSnapController _drag = new();
    private readonly UiFontRegistry _fonts;
    private readonly CombinedUndoRouter? _undoRouter;
    private readonly Dictionary<string, string> _mockData = new(StringComparer.Ordinal);
    private readonly List<UiPreviewActionEntry> _previewActions = new();
    private readonly List<UiDiagnostic> _diagnostics = new();
    private readonly UiDataContext _previewData = new();
    private readonly UiEditorTextureRegistry _textureRegistry = new();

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
    public string? SelectedNodeId { get; private set; }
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
        _server = new UiAuthoringServer(_session, projectRoot, discoveryFilePath);
        _server.DocumentChanged += OnExternalDocumentChanged;
        NotifyChanged();
    }

    public void StopLoopbackServer()
    {
        if (_server is null) return;
        _server.DocumentChanged -= OnExternalDocumentChanged;
        _server.Dispose();
        _server = null;
        if (!_disposed) NotifyChanged();
    }

    public void NewDocument(string documentId, double referenceWidth = 1920, double referenceHeight = 1080, UiThemeRef? theme = null)
    {
        _drag.Cancel();
        var (doc, rev) = RunSession(s => s.NewDocument(documentId, new UiCanvas(referenceWidth, referenceHeight, UiCanvasFit.Contain, true), theme));
        _documentId = doc.Id;
        _cachedDocument = doc;
        _cachedLocks = new UiLockSet();
        _revision = rev;
        _lastSavedRevision = 0;
        SelectedNodeId = doc.Root.Id;
        _diagnostics.Clear();
        _previewActions.Clear();
        RebuildPreview();
        NotifyChanged();
    }

    public bool OpenFile(string path, out IReadOnlyList<UiDiagnostic> diagnostics)
    {
        _drag.Cancel();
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

        if (catalogChanged)
        {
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
        if (res.Ok) _lastSavedRevision = res.Revision;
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
        return OpenFile(path, out diagnostics);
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
        if (receipt.Ok && receipt.MintedRefs.TryGetValue("$new", out string? mintedId)) SelectedNodeId = mintedId;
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

    // Inserts a reusable project component instance into a container or slot, auto-resolving open slots & required bindings (Spec 0252 R4).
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
        if (_projectCatalog is not null &&
            _projectCatalog.Components.TryGet(componentSpecifier, out var def) && def is not null &&
            def.RequiredBindings.Count > 0 && _projectCatalog.DataPorts.Count > 0)
        {
            string? fallbackPort = _projectCatalog.DataPorts.Values
                .OrderBy(static p => p.Name, StringComparer.Ordinal)
                .FirstOrDefault()?.Name;
            foreach (string reqPort in def.RequiredBindings)
            {
                if (boundPorts.Contains(reqPort) || fallbackPort is null) continue;
                string chosen = _projectCatalog.DataPorts.Values
                    .OrderBy(static p => p.Name, StringComparer.Ordinal)
                    .FirstOrDefault(p => p.Kind is UiPropKind.Int or UiPropKind.Double)?.Name ?? fallbackPort;
                ops.Add(new UiOperation { Op = UiOpKind.BindData, Target = "$new", Port = reqPort, Source = chosen });
            }
        }

        UiCommitReceipt receipt = CommitOperations(ops, $"Insert {componentSpecifier}");
        if (receipt.Ok && receipt.MintedRefs.TryGetValue("$new", out string? mintedId)) SelectedNodeId = mintedId;
        NotifyChanged();
        return receipt;
    }

    // Extracts a selected authored node subtree into a reusable .ui_component.json under the project catalog (Spec 0252 R4).
    public bool ExtractSelectionToComponent(
        string nodeId,
        string componentId,
        string version,
        bool replaceWithInstance,
        out string? savedPath,
        out IReadOnlyList<UiDiagnostic> diagnostics,
        IReadOnlyList<string>? exposedSlots = null)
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

        var def = new UiComponentDefinition
        {
            Id = componentId.Trim(),
            Version = string.IsNullOrWhiteSpace(version) ? "1.0.0" : version.Trim(),
            Root = srcNode.DeepClone(),
        };
        CollectComponentParts(def.Root, def.Parts);
        if (exposedSlots is not null)
            foreach (string sl in exposedSlots)
                if (!string.IsNullOrWhiteSpace(sl)) def.Slots[sl.Trim()] = new UiSlotSchema(sl.Trim(), int.MaxValue, null);
        def.Digest = def.ComputeCanonicalDigest();

        string compDir = Path.Combine(baseDir, "components");
        Directory.CreateDirectory(compDir);
        string filePath = Path.Combine(compDir, $"{def.Id}.ui_component.json");
        File.WriteAllText(filePath, UiComponentResolver.SerializeComponent(def), new System.Text.UTF8Encoding(false));
        RegisterCatalogArrayEntry(baseDir, "components", $"components/{def.Id}.ui_component.json");
        savedPath = filePath;

        if (!LoadProjectCatalog(baseDir, out diagnostics))
            return false;

        if (replaceWithInstance && !string.Equals(nodeId, _cachedDocument.Root.Id, StringComparison.Ordinal) &&
            _cachedDocument.Root.TryFindParent(nodeId, out UiNode? parent, out string? slotName, out int oldIdx) && parent is not null)
        {
            var ops = new List<UiOperation>
            {
                new UiOperation { Op = UiOpKind.Delete, Target = nodeId },
                new UiOperation { Op = UiOpKind.Insert, Parent = parent.Id, Slot = slotName, Index = oldIdx, Component = def.Specifier, Ref = "$extracted" },
            };
            UiCommitReceipt receipt = CommitOperations(ops, $"Extract {def.Specifier}");
            if (!receipt.Ok)
            {
                diagnostics = receipt.Diagnostics;
                return false;
            }
            if (receipt.MintedRefs.TryGetValue("$extracted", out string? minted)) SelectedNodeId = minted;
            NotifyChanged();
        }
        return true;
    }

    // Updates active document theme inside the single-writer session and refreshes preview (Spec 0252 R4).
    public bool SetDocumentTheme(string? themeSpecifier)
    {
        if (_documentId is null) return false;
        UiThemeRef? themeRef = null;
        if (!string.IsNullOrWhiteSpace(themeSpecifier))
        {
            if (!UiThemeRef.TryParse(themeSpecifier.Trim(), null, out themeRef)) return false;
        }
        bool ok = RunSession(s => s.SetDocumentTheme(_documentId, themeRef, out _));
        if (!ok) return false;
        SyncFromSession();
        return true;
    }

    // Copies an external font or image asset into the project UI folder and reloads the project catalog (Spec 0252 R4).
    public bool ImportAssetFile(string sourcePath, string targetSubdir, out string? relativePath, out string? error)
    {
        relativePath = null;
        error = null;
        if (!File.Exists(sourcePath)) { error = $"Asset not found: {sourcePath}"; return false; }
        string? baseDir = _loadedCatalogDir ?? (BackingPath is not null ? Path.GetDirectoryName(BackingPath) : null);
        if (string.IsNullOrEmpty(baseDir)) { error = "Load a project catalog or save the document before importing assets."; return false; }

        string cleanSub = string.IsNullOrWhiteSpace(targetSubdir) ? "images" : targetSubdir.Trim().Trim('/', '\\');
        string destDir = Path.Combine(baseDir, cleanSub);
        Directory.CreateDirectory(destDir);
        string fileName = Path.GetFileName(sourcePath);
        string destPath = Path.Combine(destDir, fileName);
        if (!string.Equals(Path.GetFullPath(sourcePath), Path.GetFullPath(destPath), StringComparison.OrdinalIgnoreCase))
            File.Copy(sourcePath, destPath, overwrite: true);
        relativePath = $"{cleanSub.Replace('\\', '/')}/{fileName}";
        if (fileName.EndsWith(".afont.json", StringComparison.OrdinalIgnoreCase))
            RegisterCatalogArrayEntry(baseDir, "fonts", relativePath);
        if (_loadedCatalogDir is not null) LoadProjectCatalog(_loadedCatalogDir, out _);
        return true;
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
            if (node.Type is "Text" or "Button") { exposed.Add("text"); exposed.Add("label"); exposed.Add("fontSize"); }
            parts[node.Id] = new UiComponentPartSchema(node.Id, node.Type, exposed);
        }
        foreach (UiNode child in node.Children) CollectComponentParts(child, parts);
    }

    public UiCommitReceipt DeleteNode(string nodeId)
    {
        UiCommitReceipt receipt = CommitOperations(new[] { new UiOperation { Op = UiOpKind.Delete, Target = nodeId } }, $"Delete {nodeId}");
        if (receipt.Ok && string.Equals(SelectedNodeId, nodeId, StringComparison.Ordinal)) SelectedNodeId = _cachedDocument?.Root.Id;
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
        if (string.Equals(SelectedNodeId, nodeId, StringComparison.Ordinal)) return;
        SelectedNodeId = nodeId;
        NotifyChanged();
    }

    public string? PickNodeAtScreenPoint(float screenX, float screenY)
    {
        if (_previewInstance is null) return null;
        _previewInstance.UpdateLayout();
        if (!_previewInstance.ViewportTransform.TryScreenToCanvas(screenX, screenY, out float cx, out float cy)) return null;
        UiRuntimeNode? hit = HitTestEditable(_previewInstance.Root, cx, cy);
        if (hit is not null) SelectNode(hit.Id);
        return hit?.Id;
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
        SelectedNodeId = snap.SelectedNodeId;
        Mode = snap.Mode;
        ViewportPreset = snap.ViewportPreset;
        ShowSafeAreaOverlay = snap.ShowSafeAreaOverlay;
        SnapEnabled = snap.SnapEnabled;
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
        if (SelectedNodeId is not null &&
            _cachedDocument?.Root.FindNode(SelectedNodeId) is null &&
            !UiComponentResolver.TryResolveExpandedPart(_cachedDocument!, _projectCatalog?.Components, SelectedNodeId, out _))
            SelectedNodeId = _cachedDocument?.Root.Id;
        RebuildPreview();
        NotifyChanged();
    }

    public IReadOnlyList<UiHierarchyItem> GetHierarchy() =>
        _cachedDocument is null ? Array.Empty<UiHierarchyItem>() : UiInspectorProjection.BuildHierarchy(_cachedDocument, _cachedLocks, _diagnostics, _projectCatalog?.Components);

    public UiInspectorSnapshot? GetSelectedInspector() =>
        _cachedDocument is null ? null : UiInspectorProjection.BuildInspector(_cachedDocument, _cachedLocks, _session.Catalog, SelectedNodeId, _projectCatalog?.Components);

    public IReadOnlyList<UiTransactionRecord> GetHistory() =>
        _documentId is null ? Array.Empty<UiTransactionRecord>() : RunSession(s => s.GetHistory(_documentId).ToList());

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
        if (!string.Equals(docId, _documentId, StringComparison.Ordinal) || _disposed) return;
        if (_uiDispatcher is { } dispatch)
            dispatch(() => SyncFromSession(rev));
        else
            SyncFromSession(rev);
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

    private static UiRuntimeNode? HitTestEditable(UiRuntimeNode node, float cx, float cy)
    {
        if (!node.IsVisible) return null;
        for (int i = node.Children.Count - 1; i >= 0; --i)
        {
            UiRuntimeNode? childHit = HitTestEditable(node.Children[i], cx, cy);
            if (childHit is not null) return childHit;
        }
        return node.CanvasRect.Contains(cx, cy) ? node : null;
    }

    private static Dictionary<string, UiPropValue> DefaultInsertProps(string widgetType) => widgetType switch
    {
        "Text" => new() { ["size"] = UiPropValue.FromVec2(240, 36), ["text"] = UiPropValue.FromString("New Text"), ["fontSize"] = UiPropValue.FromDouble(24) },
        "Button" => new() { ["size"] = UiPropValue.FromVec2(200, 48), ["label"] = UiPropValue.FromString("Button") },
        "ProgressBar" => new() { ["size"] = UiPropValue.FromVec2(260, 20), ["value"] = UiPropValue.FromDouble(0.5) },
        "Stack" => new() { ["size"] = UiPropValue.FromVec2(320, 220), ["direction"] = UiPropValue.FromString("vertical"), ["gap"] = UiPropValue.FromDouble(12) },
        "Image" => new() { ["size"] = UiPropValue.FromVec2(128, 128) },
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

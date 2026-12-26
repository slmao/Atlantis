using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Atlantis.Vfx.Authoring;

namespace Atlantis.Editor.Model.VfxEditor;

public enum VfxPreviewMode
{
    DraftA = 0,
    SideBySideAB = 1,
    ProposalB = 2,
}

public enum VfxWorkspaceMode
{
    Author = 0,
    CompareAB = 1,
    Audit = 2,
}

public enum VfxInspectorSubTab
{
    Properties = 0,
    CurvesAndColor = 1,
    AiReview = 2,
}

public enum VfxBottomDrawerTab
{
    History = 0,
    Diagnostics = 1,
    ProtocolLog = 2,
}

public enum VfxAuditTier
{
    Desktop = 0,
    Mobile = 1,
}

public sealed record VfxOpenDocumentTabInfo(
    string DocumentId,
    int Revision,
    bool IsDirty,
    bool HasStagedProposal,
    int EmitterCount,
    bool HasGpuCompute);

public sealed record VfxAuditEntry(
    string TemplateName,
    string DocumentId,
    int EmitterCount,
    int PeakLiveParticles,
    double EstimatedPeakOverdraw,
    int GpuComputeEmitterCount,
    int CustomMeshEmitterCount,
    bool DesktopBudgetPass,
    bool MobileBudgetPass,
    int AvfxBytes,
    string SemanticHash,
    bool CompilePassed,
    string? FilePath = null);

public sealed record VfxProtocolLogEntry(
    string Timestamp,
    string Kind,
    string Method,
    string Detail);

public sealed record VfxBudgetSummary(
    int PeakLiveParticles,
    double EstimatedPeakOverdraw,
    int GpuComputeEmitterCount,
    int CustomMeshEmitterCount,
    bool DesktopBudgetPass,
    bool MobileBudgetPass);

public sealed record VfxColorStop(float Position, float R, float G, float B, float A);

// Headless Avalonia-free VFX co-editing workspace model (Spec 0278 R5 / ADR 0315 D5).
// Mirrors Atlantis_VFX_Coediting_Demo.html and Plan Section 5 over real VfxAuthoringSession + VfxCpuSimulator.
public sealed class VfxEditorWorkspaceModel : IDisposable
{
    public const int MaxTimelineTick = 72;

    public static readonly string[] ShowcaseTemplates =
    [
        "impact_metal",
        "gpu_ember_storm",
        "firework_burst",
        "arcane_vortex",
        "custom_mesh_barrage",
        "ribbon_trail",
        "debris_shatter",
    ];

    public static readonly string[] ExtraTemplates =
    [
        "muzzle_flash",
        "smoke_column",
        "fire_loop",
        "blank",
    ];

    private readonly VfxAuthoringSession _session = new();
    private VfxAuthoringServer? _loopbackServer;
    private int _humanEditSeq;
    private int _trialSeq;
    private IReadOnlyList<VfxCatalogAssetEntry> _catalogMeshes = Array.Empty<VfxCatalogAssetEntry>();
    private IReadOnlyList<VfxProjectTextureEntry> _projectTextures = Array.Empty<VfxProjectTextureEntry>();
    private string? _projectRoot;
    private readonly Dictionary<string, HashSet<string>> _hiddenEmittersByDoc = new(StringComparer.Ordinal);
    private readonly List<VfxAuditEntry> _auditEntries = [];
    private readonly List<VfxProtocolLogEntry> _protocolLog = [];

    public VfxAuthoringSession Session => _session;
    public VfxAuthoringServer? LoopbackServer => _loopbackServer;
    public string? ProjectRoot => _projectRoot;
    public IReadOnlyList<VfxCatalogAssetEntry> CatalogMeshes => _catalogMeshes;
    public IReadOnlyList<VfxProjectTextureEntry> ProjectTextures => _projectTextures;
    public IReadOnlyList<VfxAuditEntry> AuditEntries => _auditEntries;
    public VfxReleaseAuditReport? LastDirectoryAuditReport { get; private set; }
    public IReadOnlyList<VfxProtocolLogEntry> ProtocolLog => _protocolLog;
    public bool AutoHotReloadEnabled { get; set; }
    public string? HotReloadOutputDir { get; set; }
    public string? LastHotReloadAvfxPath { get; private set; }

    public VfxWorkspaceMode WorkspaceMode { get; private set; } = VfxWorkspaceMode.Author;
    public VfxInspectorSubTab InspectorSubTab { get; private set; } = VfxInspectorSubTab.Properties;
    public VfxBottomDrawerTab BottomDrawerTab { get; private set; } = VfxBottomDrawerTab.History;
    public bool BottomDrawerExpanded { get; private set; } = true;
    public VfxAuditTier AuditTier { get; private set; } = VfxAuditTier.Mobile;
    public VfxSelectiveUndoPolicy SelectiveUndoPolicy { get; private set; } = VfxSelectiveUndoPolicy.PreserveHumanOverlap;

    public VfxPreviewMode PreviewMode { get; set; } = VfxPreviewMode.SideBySideAB;
    public int CurrentTick { get; private set; } = 10;
    public float OrbitYaw { get; set; }
    public float OrbitPitch { get; set; } = 0.256f;
    public float OrbitZoom { get; private set; } = 1.0f;
    public float PlaybackSpeed { get; set; } = 0.5f;
    public bool LoopPlayback { get; private set; } = true;
    public bool ShowGrid { get; private set; } = true;
    public bool ShowBounds { get; private set; }
    public bool ShowOverdraw { get; private set; }
    public bool ShowLighting { get; private set; } = true;
    public bool ShowGizmos { get; private set; } = true;
    public bool ShowSubEmitters { get; private set; } = true;
    public string EmitterSearchFilter { get; private set; } = string.Empty;
    public bool IsPlaying { get; set; }
    public string SelectedEmitterId { get; private set; } = "smoke";
    public string StatusMessage { get; private set; } = "Loaded Impact_Metal with staged AI mobile budget proposal.";
    public bool StatusIsWarning { get; private set; }

    public event Action? StateChanged;
    public event Action<string>? DocumentSaved;
    private string? _loadedCatalogPath;

    public VfxEditorWorkspaceModel()
    {
        string? defaultCatalog = VfxCatalogAssetBrowser.FindDefaultCatalogPath();
        if (defaultCatalog is not null)
        {
            _catalogMeshes = VfxCatalogAssetBrowser.LoadMeshes(defaultCatalog);
        }
        LoadTemplate("impact_metal", stageDefaultMobileProposal: true);
    }

    public int LoadCatalogMeshes(string catalogPath)
    {
        _catalogMeshes = VfxCatalogAssetBrowser.LoadMeshes(catalogPath);
        _loadedCatalogPath = string.IsNullOrWhiteSpace(catalogPath) ? null : Path.GetFullPath(catalogPath);
        SetStatus($"Loaded {_catalogMeshes.Count} StaticMesh entries from catalog.", warning: false);
        StateChanged?.Invoke();
        return _catalogMeshes.Count;
    }

    // Spec 0316 R4: Discovers project .png / .atex textures & catalog type=texture entries for VFX Studio picker & preview.
    public int LoadProjectTextures(string? projectRoot, string? catalogPath = null, bool notify = true)
    {
        string? resolvedRoot = !string.IsNullOrWhiteSpace(projectRoot) && Directory.Exists(projectRoot)
            ? Path.GetFullPath(projectRoot)
            : InferProjectRootFromCatalog(catalogPath);
        if (resolvedRoot is not null)
        {
            _projectRoot = resolvedRoot;
        }

        string? resolvedCatalog = !string.IsNullOrWhiteSpace(catalogPath) && File.Exists(catalogPath)
            ? Path.GetFullPath(catalogPath)
            : (_projectRoot is not null && File.Exists(Path.Combine(_projectRoot, "assets", "asset_catalog.txt"))
                ? Path.Combine(_projectRoot, "assets", "asset_catalog.txt")
                : _loadedCatalogPath);

        if (resolvedCatalog is not null &&
            !string.Equals(_loadedCatalogPath, resolvedCatalog, StringComparison.OrdinalIgnoreCase))
        {
            _catalogMeshes = VfxCatalogAssetBrowser.LoadMeshes(resolvedCatalog);
            _loadedCatalogPath = resolvedCatalog;
        }

        _projectTextures = VfxCatalogAssetBrowser.DiscoverProjectTextures(_projectRoot, resolvedCatalog);
        if (notify)
        {
            SetStatus($"Discovered {_projectTextures.Count} VFX project texture(s).", warning: false);
            StateChanged?.Invoke();
        }
        return _projectTextures.Count;
    }

    public int RefreshProjectTextures() => LoadProjectTextures(_projectRoot, _loadedCatalogPath, notify: true);

    public string? ResolveEmitterTextureFilePath(VfxEmitterModel? emitter)
    {
        if (emitter is null) return null;
        string? normPath = string.IsNullOrWhiteSpace(emitter.TextureAssetPath)
            ? null
            : emitter.TextureAssetPath.Trim().Replace('\\', '/');
        string? normGuid = string.IsNullOrWhiteSpace(emitter.TextureAssetGuid)
            ? null
            : emitter.TextureAssetGuid.Trim().ToLowerInvariant();
        if (normPath is null && normGuid is null) return null;

        foreach (VfxProjectTextureEntry entry in _projectTextures)
        {
            if (normPath is not null && !string.IsNullOrWhiteSpace(entry.RelativePath) &&
                string.Equals(entry.RelativePath, normPath, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(entry.FullFilePath))
            {
                return entry.FullFilePath;
            }
            if (normGuid is not null && !string.IsNullOrWhiteSpace(entry.CatalogGuid) &&
                string.Equals(entry.CatalogGuid, normGuid, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(entry.FullFilePath))
            {
                return entry.FullFilePath;
            }
        }

        string? root = _projectRoot ?? InferProjectRootFromFile(ActiveDocumentPath);
        if (normPath is not null && root is not null && VfxPackageBuilder.IsSafeRelativePath(normPath))
        {
            string osRel = normPath.Replace('/', Path.DirectorySeparatorChar);
            string[] candidates =
            [
                Path.Combine(root, osRel),
                Path.Combine(root, "assets", osRel),
            ];
            foreach (string c in candidates)
            {
                string full = Path.GetFullPath(c);
                if (File.Exists(full)) return full;
            }
        }
        return null;
    }

    private static string? InferProjectRootFromCatalog(string? catalogPath)
    {
        if (string.IsNullOrWhiteSpace(catalogPath)) return null;
        DirectoryInfo? dir = new FileInfo(Path.GetFullPath(catalogPath)).Directory;
        if (dir is null) return null;
        return dir.Name.Equals("assets", StringComparison.OrdinalIgnoreCase) && dir.Parent is not null
            ? dir.Parent.FullName
            : dir.FullName;
    }

    private static string? InferProjectRootFromFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return null;
        DirectoryInfo? dir = new FileInfo(Path.GetFullPath(filePath)).Directory;
        for (int i = 0; dir is not null && i < 6; ++i, dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "atlantis.project.json")) ||
                Directory.Exists(Path.Combine(dir.FullName, "assets")))
            {
                return dir.FullName;
            }
        }
        return null;
    }

    // Spec 0296 R4 / Spec 0298 R7: Multi-stop RGBA gradient rasterizer -> 16-sample (64-float) ColorOverLifeLut.
    public static float[] BuildColorLutFromStops(IReadOnlyList<VfxColorStop> stops)
    {
        if (stops is null || stops.Count == 0)
        {
            return VfxEmitterModel.MakeIdentityColorLut();
        }
        return VfxEmitterModel.BuildColorLutFromStops(
            stops.Select(static s => new VfxGradientStop(s.Position, s.R, s.G, s.B, s.A)).ToArray());
    }

    public static List<VfxColorStop> ExtractStopsFromColorLut(float[]? lut64)
    {
        if (lut64 is null || lut64.Length != VfxEmitterModel.CurveSampleCount * 4)
        {
            return
            [
                new VfxColorStop(0.0f, 1.0f, 1.0f, 1.0f, 1.0f),
                new VfxColorStop(0.5f, 1.0f, 0.8f, 0.4f, 0.85f),
                new VfxColorStop(1.0f, 0.6f, 0.2f, 0.1f, 0.0f),
            ];
        }
        int[] indices = [0, 5, 10, 15];
        var stops = new List<VfxColorStop>(indices.Length);
        foreach (int idx in indices)
        {
            float pos = idx / (float)(VfxEmitterModel.CurveSampleCount - 1);
            stops.Add(new VfxColorStop(
                MathF.Round(pos, 2),
                Math.Clamp(lut64[idx * 4 + 0], 0.0f, 1.0f),
                Math.Clamp(lut64[idx * 4 + 1], 0.0f, 1.0f),
                Math.Clamp(lut64[idx * 4 + 2], 0.0f, 1.0f),
                Math.Clamp(lut64[idx * 4 + 3], 0.0f, 1.0f)));
        }
        return stops;
    }

    // Spec 0298 R7 / ADR 0333 D5: Returns lossless source stops when stored on the emitter, or peak-preserving adaptive stops for legacy LUT-only assets.
    public static List<VfxColorStop> GetEditableColorStops(VfxEmitterModel emitter)
    {
        if (emitter.ColorStops is { Count: >= 2 })
        {
            return emitter.ColorStops
                .Select(static s => new VfxColorStop(s.Position, s.R, s.G, s.B, s.A))
                .ToList();
        }
        return VfxEmitterModel.ExtractAdaptiveColorStops(emitter.ColorOverLifeLut, maxStops: 8)
            .Select(static s => new VfxColorStop(s.Position, s.R, s.G, s.B, s.A))
            .ToList();
    }

    public VfxEffectDocument ActiveDocument
    {
        get
        {
            _session.TryGetDocument(null, out VfxEffectDocument doc, out _, out _, out _);
            return doc;
        }
    }

    public int CurrentRevision
    {
        get
        {
            _session.TryGetDocument(null, out _, out int rev, out _, out _);
            return rev;
        }
    }

    public VfxProposalRecord? StagedProposal
    {
        get
        {
            _session.TryGetDocument(null, out _, out _, out _, out VfxProposalRecord? staged);
            return staged;
        }
    }

    public IReadOnlyList<VfxHistoryTransaction> History => _session.GetHistory();
    public IReadOnlyList<string> OpenDocumentIds => _session.DocumentIds;
    public bool IsActiveDocumentDirty => _session.IsDocumentDirty();

    public void StartLoopbackServer(string projectRoot, string discoveryPath)
    {
        _loopbackServer?.Dispose();
        _loopbackServer = new VfxAuthoringServer(_session, projectRoot, discoveryPath, _loadedCatalogPath);
        if (!string.IsNullOrWhiteSpace(projectRoot) && Directory.Exists(projectRoot))
        {
            LoadProjectTextures(projectRoot, notify: false);
        }
        AppendProtocolLog("ok", "vfx.listen", $"loopback 127.0.0.1:{_loopbackServer.Discovery.Port} ({VfxAuthoringServer.ProtocolVersion})");
        _loopbackServer.SessionMutated += () =>
        {
            AppendProtocolLog("ai", "vfx.session_mutated", $"external loopback mutation on {ActiveDocument.Id} (rev {CurrentRevision})");
            SyncSelection();
            StateChanged?.Invoke();
        };
    }

    // Spec 0298 R1 / ADR 0333 D1: Non-destructive template switching — activates already-open template draft instead of clobbering edits/history.
    public void LoadTemplate(string templateName, bool stageDefaultMobileProposal = false)
    {
        string defaultId = VfxEffectDocument.CreateFromTemplate(templateName).Id;
        if (_session.TryGetDocument(defaultId, out VfxEffectDocument existing, out int existingRev, out _, out VfxProposalRecord? existingStaged))
        {
            _session.ActivateDocument(defaultId);
            if (existing.FindEmitter(SelectedEmitterId) is null && existing.Emitters.Count > 0)
            {
                SelectedEmitterId = existing.FindEmitter("smoke") is not null ? "smoke" : existing.Emitters[0].Id;
            }
            IsPlaying = false;
            PreviewMode = existingStaged is not null ? VfxPreviewMode.SideBySideAB : VfxPreviewMode.DraftA;
            AppendProtocolLog("ok", "vfx.activate", $"asset={defaultId} rev={existingRev} emitters={existing.Emitters.Count}");
            SetStatus($"Activated open draft '{defaultId}' (rev {existingRev}, preserved unsaved edits & history).", warning: false);
            StateChanged?.Invoke();
            return;
        }

        VfxEffectDocument doc = _session.CreateFromTemplate(templateName);
        SelectedEmitterId = doc.FindEmitter("smoke") is not null ? "smoke" : doc.Emitters[0].Id;
        CurrentTick = 10;
        OrbitYaw = 0.0f;
        OrbitPitch = 0.256f;
        IsPlaying = false;
        PreviewMode = VfxPreviewMode.DraftA;
        AppendProtocolLog("ok", "vfx.describe", $"asset={doc.Id} rev={CurrentRevision} emitters={doc.Emitters.Count} seed={doc.Seed}");

        if (stageDefaultMobileProposal && doc.FindEmitter("smoke") is not null)
        {
            VfxOperationResult prop = _session.GenerateMobileBudgetProposal(doc.Id, $"impact-{++_trialSeq:000}");
            if (prop.Ok)
            {
                PreviewMode = VfxPreviewMode.SideBySideAB;
                AppendProtocolLog("ai", "vfx.propose", $"staged {prop.Proposal?.ProposalId} on {doc.Id} ({prop.Proposal?.Ops.Count ?? 0} ops)");
                SetStatus("Loaded template with validated AI mobile proposal ready for A/B review.", warning: false);
            }
        }
        else
        {
            SetStatus($"Created VFX draft '{doc.Id}' from template '{templateName}'.", warning: false);
        }
        StateChanged?.Invoke();
    }

    public VfxEffectDocument CreateVariantFromTemplate(string templateName)
    {
        VfxEffectDocument doc = _session.CreateFromTemplate(templateName);
        SelectedEmitterId = doc.FindEmitter("smoke") is not null ? "smoke" : doc.Emitters[0].Id;
        CurrentTick = 10;
        IsPlaying = false;
        PreviewMode = VfxPreviewMode.DraftA;
        SetStatus($"Created new VFX variant '{doc.Id}' from template '{templateName}'.", warning: false);
        StateChanged?.Invoke();
        return doc;
    }

    public VfxOperationResult ActivateDocument(string documentIdOrPath)
    {
        VfxOperationResult res = _session.ActivateDocument(documentIdOrPath);
        if (res.Ok)
        {
            SyncSelection();
            PreviewMode = StagedProposal is not null ? VfxPreviewMode.SideBySideAB : VfxPreviewMode.DraftA;
            SetStatus(res.Message, warning: false);
        }
        else
        {
            SetStatus($"{res.ErrorCode}: {res.Message}", warning: true);
        }
        StateChanged?.Invoke();
        return res;
    }

    public VfxOperationResult ResetActiveFromTemplate(string templateName, bool confirmDiscardUnsaved = false, bool stageDefaultMobileProposal = false)
    {
        VfxOperationResult res = _session.ResetDocumentFromTemplate(null, templateName, discardUnsaved: confirmDiscardUnsaved);
        if (!res.Ok)
        {
            SetStatus($"{res.ErrorCode}: {res.Message}", warning: true);
            StateChanged?.Invoke();
            return res;
        }

        VfxEffectDocument doc = ActiveDocument;
        SelectedEmitterId = doc.FindEmitter("smoke") is not null ? "smoke" : doc.Emitters[0].Id;
        CurrentTick = 10;
        IsPlaying = false;
        PreviewMode = VfxPreviewMode.DraftA;
        if (stageDefaultMobileProposal && doc.FindEmitter("smoke") is not null)
        {
            VfxOperationResult prop = _session.GenerateMobileBudgetProposal(res.DocumentId, $"impact-{++_trialSeq:000}");
            if (prop.Ok) PreviewMode = VfxPreviewMode.SideBySideAB;
        }
        SetStatus(res.Message, warning: false);
        StateChanged?.Invoke();
        return res;
    }

    public string? ActiveDocumentPath
    {
        get
        {
            _session.TryGetDocument(null, out _, out _, out string? path, out _);
            return path;
        }
    }

    public string? GetDocumentPath(string documentId) =>
        _session.TryGetDocument(documentId, out _, out _, out string? path, out _) ? path : null;

    public IReadOnlyList<string> GetDirtyDocumentIds() =>
        _session.DocumentIds.Where(id => _session.IsDocumentDirty(id)).ToList();

    public VfxEffectDocument OpenFile(string filePath, bool reload = false)
    {
        VfxEffectDocument doc = _session.OpenFile(filePath, reload);
        SyncSelection();
        PreviewMode = StagedProposal is not null ? VfxPreviewMode.SideBySideAB : VfxPreviewMode.DraftA;
        AppendProtocolLog("ok", "vfx.open", $"opened {doc.Id} from {filePath} (rev {CurrentRevision})");
        SetStatus($"Opened '{doc.Id}' from '{filePath}'.", warning: false);
        StateChanged?.Invoke();
        return doc;
    }

    // Spec 0314 R2 / Spec 0316 R4: Non-destructive jump from Scene Editor / Project Assets into VFX Studio (preserves dirty drafts).
    public VfxEffectDocument OpenOrActivateProjectFile(string filePath, string? catalogPath = null)
    {
        string? inferredRoot = InferProjectRootFromCatalog(catalogPath) ?? InferProjectRootFromFile(filePath);
        if (inferredRoot is not null || !string.IsNullOrWhiteSpace(catalogPath))
        {
            LoadProjectTextures(inferredRoot, catalogPath, notify: false);
        }
        return OpenFile(filePath, reload: false);
    }

    // Spec 0314 R2: Resolves an open in-memory draft (by canonical path first, then documentId) for live Scene Viewport hot-reload.
    public bool TryGetOpenDocument(string? documentId, string? filePath, out VfxEffectDocument? document, out bool isDirty)
    {
        string? fullPath = null;
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            try { fullPath = Path.GetFullPath(filePath); }
            catch (Exception) { fullPath = null; }
        }

        if (fullPath is not null)
        {
            foreach (string id in _session.DocumentIds)
            {
                if (_session.TryGetDocument(id, out VfxEffectDocument candidate, out _, out string? docPath, out _) &&
                    !string.IsNullOrWhiteSpace(docPath) &&
                    string.Equals(Path.GetFullPath(docPath), fullPath, StringComparison.OrdinalIgnoreCase))
                {
                    document = candidate;
                    isDirty = _session.IsDocumentDirty(id);
                    return true;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(documentId))
        {
            if (_session.TryGetDocument(documentId, out VfxEffectDocument exact, out _, out _, out _))
            {
                document = exact;
                isDirty = _session.IsDocumentDirty(documentId);
                return true;
            }
            foreach (string id in _session.DocumentIds)
            {
                if (_session.TryGetDocument(id, out VfxEffectDocument candidate, out _, out _, out _) &&
                    string.Equals(candidate.Id, documentId, StringComparison.Ordinal))
                {
                    document = candidate;
                    isDirty = _session.IsDocumentDirty(id);
                    return true;
                }
            }
        }

        document = null;
        isDirty = false;
        return false;
    }

    public VfxSaveResult SaveActive(string? targetPath = null, bool forceOverwrite = false, string? expectedTargetSha256 = null) =>
        SaveDocumentById(ActiveDocument.Id, targetPath, forceOverwrite, expectedTargetSha256);

    public VfxSaveResult SaveDocumentById(string documentId, string? targetPath = null, bool forceOverwrite = false, string? expectedTargetSha256 = null)
    {
        VfxSaveResult res = _session.Save(documentId, targetPath, VfxActorKind.Human, forceOverwrite, expectedTargetSha256);
        AppendProtocolLog(res.Ok ? "ok" : "warn", "vfx.save", res.Ok ? $"saved {documentId} -> {res.SavedPath} rev={res.Revision}" : $"{res.ErrorCode}: {res.Message}");
        SetStatus(res.Ok ? res.Message : $"{res.ErrorCode}: {res.Message}", warning: !res.Ok);
        StateChanged?.Invoke();
        if (res.Ok && !string.IsNullOrWhiteSpace(res.SavedPath))
            DocumentSaved?.Invoke(res.SavedPath);
        return res;
    }

    public VfxOperationResult AddEmitterFromPreset(string presetKind)
    {
        VfxEffectDocument doc = ActiveDocument;
        string prefix = (presetKind ?? "billboard").Trim().ToLowerInvariant() switch
        {
            "stretched" or "stretchedbillboard" => "sparks",
            "ribbon" => "ribbon",
            "mesh" or "3dmesh" => "mesh",
            "gpucompute" or "gpu" => "gpu_layer",
            _ => "glow",
        };
        string newId = prefix;
        int n = doc.Emitters.Count + 1;
        while (doc.FindEmitter(newId) is not null)
        {
            newId = $"{prefix}_{n++}";
        }

        VfxEmitterModel em = VfxEmitterModel.CreatePreset(presetKind ?? "Billboard", newId);
        int rev = CurrentRevision;
        string reqId = $"add-em-{++_humanEditSeq:0000}";
        VfxOperationResult res = _session.CommitAddEmitter(null, rev, reqId, em, VfxActorKind.Human, $"Add {presetKind} emitter '{newId}'");
        if (res.Ok)
        {
            SelectedEmitterId = newId;
            PreviewMode = VfxPreviewMode.DraftA;
            AppendProtocolLog("ok", "vfx.add_emitter", $"added {newId} ({em.RenderMode}/{em.SimulationTier}) rev={res.CurrentRevision}");
            SetStatus($"Added emitter '{newId}' (rev {res.CurrentRevision}).", warning: false);
            MaybeAutoHotReload();
        }
        else
        {
            AppendProtocolLog("warn", "vfx.add_emitter", $"{res.ErrorCode}: {res.Message}");
            SetStatus($"{res.ErrorCode}: {res.Message}", warning: true);
        }
        StateChanged?.Invoke();
        return res;
    }

    public VfxOperationResult DuplicateSelectedEmitter()
    {
        int rev = CurrentRevision;
        string reqId = $"dup-em-{++_humanEditSeq:0000}";
        VfxOperationResult res = _session.CommitDuplicateEmitter(null, rev, reqId, SelectedEmitterId, actor: VfxActorKind.Human);
        if (res.Ok)
        {
            string? addedId = res.Transaction?.Changes.FirstOrDefault()?.EmitterId;
            if (!string.IsNullOrWhiteSpace(addedId)) SelectedEmitterId = addedId;
            PreviewMode = VfxPreviewMode.DraftA;
            AppendProtocolLog("ok", "vfx.duplicate_emitter", $"duplicated -> {SelectedEmitterId} rev={res.CurrentRevision}");
            SetStatus($"Duplicated emitter as '{SelectedEmitterId}' (rev {res.CurrentRevision}).", warning: false);
            MaybeAutoHotReload();
        }
        else
        {
            AppendProtocolLog("warn", "vfx.duplicate_emitter", $"{res.ErrorCode}: {res.Message}");
            SetStatus($"{res.ErrorCode}: {res.Message}", warning: true);
        }
        StateChanged?.Invoke();
        return res;
    }

    public VfxOperationResult RemoveSelectedEmitter()
    {
        string targetId = SelectedEmitterId;
        int rev = CurrentRevision;
        string reqId = $"rem-em-{++_humanEditSeq:0000}";
        VfxOperationResult res = _session.CommitRemoveEmitter(null, rev, reqId, targetId, VfxActorKind.Human);
        if (res.Ok)
        {
            SyncSelection();
            PreviewMode = VfxPreviewMode.DraftA;
            AppendProtocolLog("warn", "vfx.remove_emitter", $"removed {targetId} rev={res.CurrentRevision}");
            SetStatus($"Removed emitter '{targetId}' (rev {res.CurrentRevision}).", warning: false);
            MaybeAutoHotReload();
        }
        else
        {
            AppendProtocolLog("warn", "vfx.remove_emitter", $"{res.ErrorCode}: {res.Message}");
            SetStatus($"{res.ErrorCode}: {res.Message}", warning: true);
        }
        StateChanged?.Invoke();
        return res;
    }

    public VfxOperationResult CommitRenderMode(string emitterId, VfxRenderKind mode) =>
        CommitHumanFieldEdit(emitterId, "renderMode", (double)mode);

    public VfxOperationResult CommitBlendMode(string emitterId, VfxBlendKind blend) =>
        CommitHumanFieldEdit(emitterId, "blendMode", (double)blend);

    public VfxOperationResult CommitSimulationTier(string emitterId, VfxSimulationTierKind tier) =>
        CommitHumanFieldEdit(emitterId, "simulationTier", (double)tier);

    public void SelectEmitter(string emitterId)
    {
        if (ActiveDocument.FindEmitter(emitterId) is null) return;
        SelectedEmitterId = emitterId;
        StateChanged?.Invoke();
    }

    public void SetPreviewMode(VfxPreviewMode mode)
    {
        if (mode != VfxPreviewMode.DraftA && StagedProposal is null) mode = VfxPreviewMode.DraftA;
        PreviewMode = mode;
        StateChanged?.Invoke();
    }

    public void SeekTick(int tick)
    {
        CurrentTick = Math.Clamp(tick, 0, MaxTimelineTick);
        StateChanged?.Invoke();
    }

    public void ResetCamera()
    {
        OrbitYaw = 0.0f;
        OrbitPitch = 0.256f;
        OrbitZoom = 1.0f;
        StateChanged?.Invoke();
    }

    public void SetWorkspaceMode(VfxWorkspaceMode mode)
    {
        WorkspaceMode = mode;
        if (mode == VfxWorkspaceMode.CompareAB && StagedProposal is not null)
        {
            PreviewMode = VfxPreviewMode.SideBySideAB;
        }
        else if (mode == VfxWorkspaceMode.Author && PreviewMode == VfxPreviewMode.ProposalB && StagedProposal is null)
        {
            PreviewMode = VfxPreviewMode.DraftA;
        }
        else if (mode == VfxWorkspaceMode.Audit && _auditEntries.Count == 0)
        {
            RunLocalTemplateAudit();
            return;
        }
        StateChanged?.Invoke();
    }

    public void SetInspectorSubTab(VfxInspectorSubTab tab)
    {
        InspectorSubTab = tab;
        StateChanged?.Invoke();
    }

    public void SetBottomDrawerTab(VfxBottomDrawerTab tab)
    {
        BottomDrawerTab = tab;
        BottomDrawerExpanded = true;
        StateChanged?.Invoke();
    }

    public void SetBottomDrawerExpanded(bool expanded)
    {
        BottomDrawerExpanded = expanded;
        StateChanged?.Invoke();
    }

    public void SetAuditTier(VfxAuditTier tier)
    {
        AuditTier = tier;
        StateChanged?.Invoke();
    }

    public void SetSelectiveUndoPolicy(VfxSelectiveUndoPolicy policy)
    {
        SelectiveUndoPolicy = policy;
        StateChanged?.Invoke();
    }

    public void SetShowGrid(bool show)
    {
        ShowGrid = show;
        StateChanged?.Invoke();
    }

    public void SetShowBounds(bool show)
    {
        ShowBounds = show;
        StateChanged?.Invoke();
    }

    public void SetShowOverdraw(bool show)
    {
        ShowOverdraw = show;
        StateChanged?.Invoke();
    }

    public void SetShowLighting(bool show)
    {
        ShowLighting = show;
        StateChanged?.Invoke();
    }

    public void SetShowGizmos(bool show)
    {
        ShowGizmos = show;
        StateChanged?.Invoke();
    }

    public void SetShowSubEmitters(bool show)
    {
        ShowSubEmitters = show;
        StateChanged?.Invoke();
    }

    public void SetLoopPlayback(bool loop)
    {
        LoopPlayback = loop;
        StateChanged?.Invoke();
    }

    public void SetOrbitZoom(float zoom)
    {
        OrbitZoom = Math.Clamp(zoom, 0.45f, 2.4f);
        StateChanged?.Invoke();
    }

    public void SetEmitterSearchFilter(string? filter)
    {
        EmitterSearchFilter = filter ?? string.Empty;
        StateChanged?.Invoke();
    }

    public bool IsEmitterVisible(string emitterId)
    {
        string docId = ActiveDocument.Id;
        return !_hiddenEmittersByDoc.TryGetValue(docId, out HashSet<string>? hidden) || !hidden.Contains(emitterId);
    }

    public bool ToggleEmitterVisibility(string emitterId)
    {
        if (ActiveDocument.FindEmitter(emitterId) is null) return false;
        string docId = ActiveDocument.Id;
        if (!_hiddenEmittersByDoc.TryGetValue(docId, out HashSet<string>? hidden))
        {
            hidden = new HashSet<string>(StringComparer.Ordinal);
            _hiddenEmittersByDoc[docId] = hidden;
        }
        bool nowVisible;
        if (!hidden.Remove(emitterId))
        {
            hidden.Add(emitterId);
            nowVisible = false;
        }
        else
        {
            nowVisible = true;
        }
        SetStatus($"Preview visibility: '{emitterId}' {(nowVisible ? "shown" : "muted")} (non-destructive).", warning: false);
        StateChanged?.Invoke();
        return nowVisible;
    }

    public IReadOnlyList<VfxOpenDocumentTabInfo> GetOpenDocumentTabs()
    {
        var list = new List<VfxOpenDocumentTabInfo>(_session.DocumentIds.Count);
        foreach (string id in _session.DocumentIds)
        {
            if (_session.TryGetDocument(id, out VfxEffectDocument doc, out int rev, out _, out VfxProposalRecord? staged))
            {
                bool dirty = _session.IsDocumentDirty(id);
                bool hasGpu = doc.Emitters.Any(static e => e.SimulationTier == VfxSimulationTierKind.GpuCompute);
                list.Add(new VfxOpenDocumentTabInfo(id, rev, dirty, staged is not null, doc.Emitters.Count, hasGpu));
            }
        }
        return list;
    }

    public IReadOnlyList<VfxAuditEntry> RunLocalTemplateAudit(IEnumerable<string>? templateNames = null)
    {
        string[] templates = templateNames?.ToArray() ?? ShowcaseTemplates;
        _auditEntries.Clear();
        int[] keyframes = [0, 6, 10, 18, 26, 36, 44, 54, MaxTimelineTick];
        foreach (string tpl in templates)
        {
            VfxEffectDocument seedDoc = VfxEffectDocument.CreateFromTemplate(tpl);
            VfxEffectDocument evalDoc = _session.TryGetDocument(seedDoc.Id, out VfxEffectDocument openDoc, out _, out _, out _)
                ? openDoc
                : seedDoc;
            VfxCompileResult compile = VfxBinaryCompiler.Compile(evalDoc, _session.Policy.MobileSmokeTickBudget);
            VfxSimulationSummary sim = VfxCpuSimulator.Simulate(evalDoc, MaxTimelineTick, keyframes);
            (double overdraw, int gpuCount, int customMeshCount, bool desktopPass, bool mobilePass) =
                VfxBatchVerifier.EvaluateBudget(evalDoc, sim);
            string hash = compile.SemanticHash is { Length: >= 8 } h ? h[..8] : "invalid";
            _auditEntries.Add(new VfxAuditEntry(
                tpl,
                evalDoc.Id,
                evalDoc.Emitters.Count,
                sim.PeakLiveParticles,
                overdraw,
                gpuCount,
                customMeshCount,
                desktopPass,
                mobilePass,
                compile.AvfxBytes?.Length ?? 0,
                hash,
                compile.IsOk));
        }

        int passCount = _auditEntries.Count(e => AuditTier == VfxAuditTier.Mobile ? e.MobileBudgetPass : e.DesktopBudgetPass);
        AppendProtocolLog(
            passCount == _auditEntries.Count ? "ok" : "warn",
            "vfx.audit",
            $"tier={AuditTier} evaluated={_auditEntries.Count} pass={passCount}/{_auditEntries.Count}");
        SetStatus($"Local release audit complete ({AuditTier}): {passCount}/{_auditEntries.Count} assets within budget.", warning: passCount < _auditEntries.Count);
        StateChanged?.Invoke();
        return _auditEntries;
    }

    // Spec 0310 R4 / ADR 0344 D3: Non-mutating project directory release audit over disk *.vfx.json assets.
    public VfxReleaseAuditReport RunDirectoryReleaseCheck(
        string directoryPath,
        string? catalogPath = null,
        VfxAuditTier? tierOverride = null,
        uint maxTick = MaxTimelineTick)
    {
        VfxAuditTier effectiveTier = tierOverride ?? AuditTier;
        if (tierOverride.HasValue)
        {
            AuditTier = tierOverride.Value;
        }
        string tierName = effectiveTier == VfxAuditTier.Mobile ? "mobile" : "desktop";
        VfxReleaseAuditReport report = VfxReleaseAuditor.RunReleaseAudit(directoryPath, catalogPath, maxTick, tierName);
        LastDirectoryAuditReport = report;

        _auditEntries.Clear();
        foreach (VfxReleaseAuditAssetResult asset in report.Assets)
        {
            string baseName = System.IO.Path.GetFileName(asset.FilePath);
            if (baseName.EndsWith(".vfx.json", StringComparison.OrdinalIgnoreCase))
            {
                baseName = baseName[..^".vfx.json".Length];
            }
            string shortHash = asset.AvfxSha256 is { Length: >= 8 } h ? h[..8] : "invalid";
            _auditEntries.Add(new VfxAuditEntry(
                baseName,
                asset.DocumentId,
                asset.EmitterCount,
                asset.PeakLiveParticles,
                asset.EstimatedPeakOverdraw,
                asset.GpuComputeEmitterCount,
                asset.CustomMeshEmitterCount,
                asset.DesktopBudgetPass,
                asset.MobileBudgetPass,
                asset.AvfxBytes,
                shortHash,
                asset.CompilePass,
                asset.FilePath));
        }

        AppendProtocolLog(
            report.Passed ? "ok" : "warn",
            "vfx.release_check",
            $"dir={directoryPath} tier={tierName} pass={report.PassedAssets}/{report.TotalAssets}");
        SetStatus(
            $"Directory release check ({tierName}): {report.PassedAssets}/{report.TotalAssets} VFX assets passed.",
            warning: !report.Passed);
        StateChanged?.Invoke();
        return report;
    }

    public void AppendProtocolLog(string kind, string method, string detail)
    {
        string ts = DateTime.Now.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        _protocolLog.Insert(0, new VfxProtocolLogEntry(ts, kind, method, detail));
        if (_protocolLog.Count > 64)
        {
            _protocolLog.RemoveAt(_protocolLog.Count - 1);
        }
    }

    public VfxOperationResult CommitHumanFieldEdit(string emitterId, string field, double value)
    {
        int rev = CurrentRevision;
        string reqId = $"human-{++_humanEditSeq:0000}";
        VfxOperationResult res = _session.CommitDirectEdit(
            null, rev, reqId, [new VfxEditOp("set", emitterId, field, value)],
            VfxActorKind.Human, summary: $"Human edit {emitterId}.{field} = {value:0.###}");
        if (res.Ok)
        {
            PreviewMode = VfxPreviewMode.DraftA;
            SetStatus($"Updated {emitterId}.{field} -> {value:0.###} (rev {res.CurrentRevision}). Stale proposal cleared.", warning: false);
            MaybeAutoHotReload();
        }
        else
        {
            SetStatus($"{res.ErrorCode}: {res.Message}", warning: true);
        }
        StateChanged?.Invoke();
        return res;
    }

    public VfxOperationResult CommitSizeCurve(string emitterId, float[] lut16)
    {
        int rev = CurrentRevision;
        string reqId = $"curve-{++_humanEditSeq:0000}";
        VfxOperationResult res = _session.CommitSizeCurveEdit(
            null, rev, reqId, emitterId, lut16, VfxActorKind.Human,
            summary: $"Edited {emitterId} Size-Over-Life curve");
        if (res.Ok)
        {
            PreviewMode = VfxPreviewMode.DraftA;
            SetStatus($"Committed {emitterId} Size-Over-Life curve (rev {res.CurrentRevision}, undoable).", warning: false);
            MaybeAutoHotReload();
        }
        else
        {
            SetStatus($"{res.ErrorCode}: {res.Message}", warning: true);
        }
        StateChanged?.Invoke();
        return res;
    }

    // Spec 0324 R2: Lossless 2-8 keyframe Size-over-Life curve commit + 16-sample LUT rasterization.
    public VfxOperationResult CommitSizeKeys(string emitterId, IReadOnlyList<VfxCurveKey> keys)
    {
        int rev = CurrentRevision;
        string reqId = $"curve-keys-{++_humanEditSeq:0000}";
        VfxCurveKey[] normalizedKeys = keys
            .Select(static k => new VfxCurveKey(
                Math.Clamp(float.IsFinite(k.Time) ? k.Time : 0.0f, 0.0f, 1.0f),
                Math.Clamp(float.IsFinite(k.Value) ? k.Value : 1.0f, 0.02f, 16.0f)))
            .OrderBy(static k => k.Time)
            .ToArray();
        float[] lut16 = VfxEmitterModel.BuildSizeLutFromKeys(normalizedKeys);
        VfxOperationResult res = _session.CommitSizeCurveEdit(
            null, rev, reqId, emitterId, lut16, VfxActorKind.Human,
            summary: $"Edited {emitterId} {normalizedKeys.Length}-key Size-Over-Life curve",
            sizeKeys: normalizedKeys);
        if (res.Ok)
        {
            PreviewMode = VfxPreviewMode.DraftA;
            SetStatus($"Committed {emitterId} {normalizedKeys.Length}-key size curve (rev {res.CurrentRevision}, lossless & undoable).", warning: false);
            MaybeAutoHotReload();
        }
        else
        {
            SetStatus($"{res.ErrorCode}: {res.Message}", warning: true);
        }
        StateChanged?.Invoke();
        return res;
    }

    public static List<VfxCurveKey> ExtractSizeKeysFromEmitter(VfxEmitterModel? emitter)
    {
        if (emitter is null)
        {
            return [new VfxCurveKey(0.0f, 1.0f), new VfxCurveKey(1.0f, 1.0f)];
        }
        if (emitter.SizeKeys is { Count: >= 2 })
        {
            return emitter.SizeKeys
                .Select(static k => k with { })
                .OrderBy(static k => k.Time)
                .ToList();
        }
        return VfxEmitterModel.ExtractAdaptiveSizeKeys(emitter.SizeOverLifeLut, maxKeys: 8);
    }

    // Spec 0324 R4: Computes emitter normalized age in [0, 1] at currentTick for synchronized curve/gradient playhead.
    public static float? ComputeEmitterNormalizedAge(VfxEmitterModel? emitter, int currentTick)
    {
        if (emitter is null || currentTick < (int)emitter.StartTick) return null;
        uint life = Math.Max(1u, Math.Max(emitter.LifeTicksMin, emitter.LifeTicksMax));
        uint elapsed = (uint)(currentTick - (int)emitter.StartTick);
        if (emitter.LoopCount != 1u && emitter.LoopPeriodTicks > 0u)
        {
            uint loopIdx = elapsed / emitter.LoopPeriodTicks;
            if (emitter.LoopCount == 0u || loopIdx < emitter.LoopCount)
            {
                elapsed %= emitter.LoopPeriodTicks;
            }
        }
        return Math.Clamp(elapsed / (float)life, 0.0f, 1.0f);
    }

    public VfxOperationResult CommitColorGradient(string emitterId, float[] lut64)
    {
        int rev = CurrentRevision;
        string reqId = $"grad-{++_humanEditSeq:0000}";
        VfxOperationResult res = _session.CommitColorGradientEdit(
            null, rev, reqId, emitterId, lut64, VfxActorKind.Human,
            summary: $"Edited {emitterId} Color-Over-Life gradient");
        if (res.Ok)
        {
            PreviewMode = VfxPreviewMode.DraftA;
            SetStatus($"Committed {emitterId} Color-Over-Life gradient (rev {res.CurrentRevision}, undoable).", warning: false);
            MaybeAutoHotReload();
        }
        else
        {
            SetStatus($"{res.ErrorCode}: {res.Message}", warning: true);
        }
        StateChanged?.Invoke();
        return res;
    }

    public VfxOperationResult CommitColorStops(string emitterId, IReadOnlyList<VfxColorStop> stops)
    {
        int rev = CurrentRevision;
        string reqId = $"grad-stops-{++_humanEditSeq:0000}";
        VfxGradientStop[] authoringStops = stops
            .Select(static s => new VfxGradientStop(s.Position, s.R, s.G, s.B, s.A))
            .ToArray();
        float[] lut64 = VfxEmitterModel.BuildColorLutFromStops(authoringStops);
        VfxOperationResult res = _session.CommitColorGradientEdit(
            null, rev, reqId, emitterId, lut64, VfxActorKind.Human,
            summary: $"Edited {emitterId} multi-stop Color-Over-Life gradient ({authoringStops.Length} stops)",
            colorStops: authoringStops);
        if (res.Ok)
        {
            PreviewMode = VfxPreviewMode.DraftA;
            SetStatus($"Committed {emitterId} {authoringStops.Length}-stop gradient (rev {res.CurrentRevision}, lossless & undoable).", warning: false);
            MaybeAutoHotReload();
        }
        else
        {
            SetStatus($"{res.ErrorCode}: {res.Message}", warning: true);
        }
        StateChanged?.Invoke();
        return res;
    }

    public VfxOperationResult CommitCustomMeshGuid(string emitterId, string? meshGuid)
    {
        int rev = CurrentRevision;
        string reqId = $"mesh-{++_humanEditSeq:0000}";
        VfxOperationResult res = _session.CommitCustomMeshGuidEdit(
            null, rev, reqId, emitterId, meshGuid, VfxActorKind.Human,
            summary: $"Picked {emitterId} StaticMesh = {meshGuid ?? "(procedural)"}");
        if (res.Ok)
        {
            PreviewMode = VfxPreviewMode.DraftA;
            SetStatus(res.Message, warning: false);
            MaybeAutoHotReload();
        }
        else
        {
            SetStatus($"{res.ErrorCode}: {res.Message}", warning: true);
        }
        StateChanged?.Invoke();
        return res;
    }

    // Spec 0316 R4: Transactional project texture binding, procedural mode, sampler filter, and Flipbook atlas controls.
    public VfxOperationResult CommitTextureBinding(
        string emitterId,
        string? relativePath,
        string? catalogGuid,
        bool autoSetTextureMode = true)
    {
        int rev = CurrentRevision;
        string reqId = $"tex-{++_humanEditSeq:0000}";
        VfxOperationResult res = _session.CommitTextureBindingEdit(
            null, rev, reqId, emitterId, relativePath, catalogGuid, autoSetTextureMode,
            VfxActorKind.Human,
            summary: $"Bind {emitterId} texture -> {relativePath ?? catalogGuid ?? "(none)"}");
        if (res.Ok)
        {
            PreviewMode = VfxPreviewMode.DraftA;
            SetStatus(res.Message, warning: false);
            MaybeAutoHotReload();
        }
        else
        {
            SetStatus($"{res.ErrorCode}: {res.Message}", warning: true);
        }
        StateChanged?.Invoke();
        return res;
    }

    public VfxOperationResult CommitProceduralShape(string emitterId, VfxProceduralKind shape) =>
        CommitHumanFieldEdit(emitterId, "proceduralShape", (double)shape);

    public VfxOperationResult CommitTextureNearestFilter(string emitterId, bool nearest) =>
        CommitHumanFieldEdit(emitterId, "textureNearestFilter", nearest ? 1.0 : 0.0);

    public VfxOperationResult CommitFlipbookSettings(string emitterId, byte cols, byte rows, float fps, bool blend)
    {
        int rev = CurrentRevision;
        string reqId = $"flip-{++_humanEditSeq:0000}";
        VfxEditOp[] ops =
        [
            new("set", emitterId, "flipbookCols", cols),
            new("set", emitterId, "flipbookRows", rows),
            new("set", emitterId, "flipbookFps", fps),
            new("set", emitterId, "flipbookBlend", blend ? 1.0 : 0.0),
        ];
        VfxOperationResult res = _session.CommitDirectEdit(
            null, rev, reqId, ops, VfxActorKind.Human,
            summary: $"Set {emitterId} flipbook {cols}x{rows} @ {fps:0.#} fps (blend={(blend ? "on" : "off")})");
        if (res.Ok)
        {
            PreviewMode = VfxPreviewMode.DraftA;
            SetStatus($"Updated {emitterId} flipbook {cols}x{rows} @ {fps:0.#} fps (rev {res.CurrentRevision}).", warning: false);
            MaybeAutoHotReload();
        }
        else
        {
            SetStatus($"{res.ErrorCode}: {res.Message}", warning: true);
        }
        StateChanged?.Invoke();
        return res;
    }

    public VfxOperationResult ToggleEmitterLock(string emitterId)
    {
        VfxEmitterModel? em = ActiveDocument.FindEmitter(emitterId);
        if (em is null) return new(false, "EmitterNotFound", $"Emitter '{emitterId}' not found.", CurrentRevision);
        bool nextLock = !em.AiLocked;
        VfxOperationResult res = _session.SetEmitterAiLock(null, emitterId, nextLock);
        AppendProtocolLog(res.Ok ? "warn" : "err", "vfx.set_lock", $"emitter={emitterId} locked={nextLock} ok={res.Ok}");
        SetStatus(res.Message, warning: !res.Ok);
        StateChanged?.Invoke();
        return res;
    }

    public VfxOperationResult GenerateMobileProposal()
    {
        VfxOperationResult res = _session.GenerateMobileBudgetProposal(null, $"impact-{++_trialSeq:000}");
        if (res.Ok)
        {
            PreviewMode = VfxPreviewMode.SideBySideAB;
            AppendProtocolLog("ai", "vfx.propose", $"staged mobile proposal on {ActiveDocument.Id} ({res.Proposal?.Ops.Count ?? 0} ops)");
            SetStatus("Validated AI mobile budget proposal on isolated copy; scrub timeline to compare A vs B.", warning: false);
        }
        else
        {
            AppendProtocolLog("warn", "vfx.propose", $"{res.ErrorCode}: {res.Message}");
            SetStatus($"{res.ErrorCode}: {res.Message}", warning: true);
        }
        StateChanged?.Invoke();
        return res;
    }

    // Validates and stages an arbitrary proposal JSON string (mirrors Demo HTML's JSON trial modal!).
    public VfxOperationResult TryStageProposalJson(string json)
    {
        try
        {
            using JsonDocument parsed = JsonDocument.Parse(json);
            JsonElement root = parsed.RootElement;
            string? docId = root.TryGetProperty("documentId", out JsonElement dEl) ? dEl.GetString() : null;
            int expectedRev = root.TryGetProperty("expectedRevision", out JsonElement rEl) ? rEl.GetInt32() : -1;
            string reqId = root.TryGetProperty("requestId", out JsonElement qEl) ? qEl.GetString() ?? "" : "";
            if (!root.TryGetProperty("ops", out JsonElement opsEl) || opsEl.ValueKind != JsonValueKind.Array)
            {
                SetStatus("InvalidOps: JSON must contain an 'ops' array.", warning: true);
                StateChanged?.Invoke();
                return new(false, "InvalidOps", "JSON must contain an 'ops' array.", CurrentRevision);
            }

            var ops = new List<VfxEditOp>();
            foreach (JsonElement item in opsEl.EnumerateArray())
            {
                string op = item.TryGetProperty("op", out JsonElement oEl) ? oEl.GetString() ?? "" : "";
                string em = item.TryGetProperty("emitterId", out JsonElement eEl) ? eEl.GetString() ?? "" : "";
                string fld = item.TryGetProperty("field", out JsonElement fEl) ? fEl.GetString() ?? "" : "";
                double val = item.TryGetProperty("value", out JsonElement vEl) && vEl.ValueKind == JsonValueKind.Number
                    ? vEl.GetDouble()
                    : double.NaN;
                ops.Add(new VfxEditOp(op, em, fld, val));
            }

            var scope = new VfxScope(
                AllowedEmitters: ActiveDocument.Emitters.Where(e => !e.AiLocked).Select(e => e.Id).ToHashSet(StringComparer.Ordinal),
                RequireSmokeBudgetReduction: ops.Any(o => o.EmitterId == "smoke"));
            VfxOperationResult res = _session.Propose(docId, expectedRev, reqId, ops, VfxActorKind.Agent, scope, "JSON trial proposal");
            if (res.Ok)
            {
                PreviewMode = VfxPreviewMode.SideBySideAB;
                AppendProtocolLog("ai", "vfx.propose", $"JSON trial staged {res.Proposal?.ProposalId} ({ops.Count} ops)");
                SetStatus("JSON proposal passed scope & budget validation; staged for A/B review.", warning: false);
            }
            else
            {
                AppendProtocolLog("warn", "vfx.propose", $"REJECTED {res.ErrorCode}: {res.Message}");
                SetStatus($"{res.ErrorCode}: {res.Message}", warning: true);
            }
            StateChanged?.Invoke();
            return res;
        }
        catch (Exception ex)
        {
            SetStatus($"JsonParseError: {ex.Message}", warning: true);
            StateChanged?.Invoke();
            return new(false, "JsonParseError", ex.Message, CurrentRevision);
        }
    }

    public string BuildDefaultProposalJson()
    {
        VfxProposalRecord? staged = StagedProposal;
        var payload = new
        {
            documentId = ActiveDocument.Id,
            expectedRevision = CurrentRevision,
            requestId = $"impact-{++_trialSeq:000}",
            ops = staged?.Ops.Select(o => new { op = o.Op, emitterId = o.EmitterId, field = o.Field, value = o.Value }).ToArray()
                  ??
                  [
                      new { op = "set", emitterId = "smoke", field = "count", value = 12.0 },
                      new { op = "set", emitterId = "smoke", field = "lifeTicks", value = 36.0 },
                  ],
        };
        return JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
    }

    public VfxOperationResult AcceptStagedProposal()
    {
        VfxProposalRecord? staged = StagedProposal;
        if (staged is null) return GenerateMobileProposal();
        VfxOperationResult res = _session.Review(null, staged.ProposalId, accept: true, VfxActorKind.Human);
        PreviewMode = VfxPreviewMode.DraftA;
        if (WorkspaceMode == VfxWorkspaceMode.CompareAB && res.Ok) WorkspaceMode = VfxWorkspaceMode.Author;
        AppendProtocolLog(res.Ok ? "ok" : "warn", "vfx.review", $"accept {staged.ProposalId} -> rev {res.CurrentRevision} ok={res.Ok}");
        SetStatus(res.Ok ? $"Accepted AI proposal as rev {res.CurrentRevision} (undoable)." : $"{res.ErrorCode}: {res.Message}", warning: !res.Ok);
        if (res.Ok) MaybeAutoHotReload();
        StateChanged?.Invoke();
        return res;
    }

    public VfxOperationResult RejectStagedProposal()
    {
        VfxProposalRecord? staged = StagedProposal;
        if (staged is null) return new(false, "NoPendingProposal", "No pending proposal.", CurrentRevision);
        VfxOperationResult res = _session.Review(null, staged.ProposalId, accept: false, VfxActorKind.Human);
        PreviewMode = VfxPreviewMode.DraftA;
        if (WorkspaceMode == VfxWorkspaceMode.CompareAB && res.Ok) WorkspaceMode = VfxWorkspaceMode.Author;
        AppendProtocolLog("warn", "vfx.review", $"reject {staged.ProposalId} ok={res.Ok}");
        SetStatus(res.Message, warning: !res.Ok);
        StateChanged?.Invoke();
        return res;
    }

    public VfxOperationResult Undo()
    {
        VfxOperationResult res = _session.UndoLast();
        PreviewMode = VfxPreviewMode.DraftA;
        SetStatus(res.Message, warning: !res.Ok);
        if (res.Ok) MaybeAutoHotReload();
        StateChanged?.Invoke();
        return res;
    }

    public VfxOperationResult Redo()
    {
        VfxOperationResult res = _session.Redo();
        PreviewMode = VfxPreviewMode.DraftA;
        SetStatus(res.Message, warning: !res.Ok);
        if (res.Ok) MaybeAutoHotReload();
        StateChanged?.Invoke();
        return res;
    }

    public VfxOperationResult SelectiveUndoLastAiTransaction(VfxSelectiveUndoPolicy policy = VfxSelectiveUndoPolicy.PreserveHumanOverlap)
    {
        VfxHistoryTransaction? lastAi = History.LastOrDefault(t => t.Actor == VfxActorKind.Agent && !t.Undone);
        if (lastAi is null)
        {
            SetStatus("No active AI transaction in history to selectively undo.", warning: true);
            StateChanged?.Invoke();
            return new(false, "TransactionNotFound", "No active AI transaction to selectively undo.", CurrentRevision);
        }
        return SelectiveUndoTransaction(lastAi.TransactionId, policy);
    }

    public VfxOperationResult SelectiveUndoTransaction(string transactionId, VfxSelectiveUndoPolicy policy = VfxSelectiveUndoPolicy.PreserveHumanOverlap)
    {
        VfxOperationResult res = _session.SelectiveUndo(null, transactionId, policy);
        PreviewMode = VfxPreviewMode.DraftA;
        AppendProtocolLog(res.Ok ? "ok" : "warn", "vfx.selective_undo", $"tx={transactionId} policy={policy} ok={res.Ok}");
        SetStatus(res.Message, warning: !res.Ok);
        if (res.Ok) MaybeAutoHotReload();
        StateChanged?.Invoke();
        return res;
    }

    public VfxCompileResult CompileActiveToAvfx()
    {
        VfxCompileResult res = VfxBinaryCompiler.Compile(ActiveDocument, _session.Policy.MobileSmokeTickBudget);
        AppendProtocolLog(res.IsOk ? "ok" : "warn", "vfx.compile",
            res.IsOk ? $"{ActiveDocument.Id} -> {res.AvfxBytes?.Length ?? 0} B .avfx (sha {res.SemanticHash?[..10]})" : $"failed ({res.Diagnostics.Count} diagnostics)");
        SetStatus(res.IsOk
            ? $"Compiled '{ActiveDocument.Id}' -> {res.AvfxBytes?.Length ?? 0} B .avfx (sha {res.SemanticHash?[..10]})."
            : $"Compile failed with {res.Diagnostics.Count} diagnostic(s).", warning: !res.IsOk);
        StateChanged?.Invoke();
        return res;
    }

    private string? ResolvePreviewProjectRoot() =>
        _projectRoot ?? InferProjectRootFromFile(ActiveDocumentPath);

    public (bool Ok, string? AvfxPath, string Message) PrepareVulkanPreviewAvfx(string? outputDir = null)
    {
        string dir = string.IsNullOrWhiteSpace(outputDir)
            ? System.IO.Path.Combine(System.IO.Path.GetTempPath(), "atlantis_vfx_preview")
            : outputDir;
        (bool ok, string? path, string msg) = VfxRuntimePreviewLauncher.WritePreviewAvfx(
            ActiveDocument, dir, ResolvePreviewProjectRoot(), _loadedCatalogPath);
        SetStatus(msg, warning: !ok);
        StateChanged?.Invoke();
        return (ok, path, msg);
    }

    public VfxVulkanPreviewLaunchResult LaunchLiveVulkanPreview(string? runtimeExecutable = null, string? outputDir = null)
    {
        VfxVulkanPreviewLaunchResult res = VfxRuntimePreviewLauncher.LaunchPreview(
            ActiveDocument,
            runtimeExecutable: runtimeExecutable,
            tempDir: outputDir,
            projectRoot: ResolvePreviewProjectRoot(),
            catalogPath: _loadedCatalogPath);
        SetStatus(res.Message, warning: !res.Ok);
        StateChanged?.Invoke();
        return res;
    }

    public (bool Ok, string? AvfxPath, string Message) ExportHotReloadAvfx(string? outputDir = null)
    {
        string dir = string.IsNullOrWhiteSpace(outputDir)
            ? (string.IsNullOrWhiteSpace(HotReloadOutputDir)
                ? System.IO.Path.Combine(System.IO.Path.GetTempPath(), "atlantis_vfx_preview")
                : HotReloadOutputDir)
            : outputDir;
        (bool ok, string? path, string msg) = VfxRuntimePreviewLauncher.WriteHotReloadAvfx(
            ActiveDocument, dir, ResolvePreviewProjectRoot(), _loadedCatalogPath);
        if (ok) LastHotReloadAvfxPath = path;
        SetStatus(msg, warning: !ok);
        StateChanged?.Invoke();
        return (ok, path, msg);
    }

    private void MaybeAutoHotReload()
    {
        if (!AutoHotReloadEnabled) return;
        string dir = string.IsNullOrWhiteSpace(HotReloadOutputDir)
            ? System.IO.Path.Combine(System.IO.Path.GetTempPath(), "atlantis_vfx_preview")
            : HotReloadOutputDir;
        (bool ok, string? path, _) = VfxRuntimePreviewLauncher.WriteHotReloadAvfx(
            ActiveDocument, dir, ResolvePreviewProjectRoot(), _loadedCatalogPath);
        if (ok) LastHotReloadAvfxPath = path;
    }

    public VfxBudgetSummary ComputeCurrentBudgetSummary()
    {
        VfxEffectDocument doc = ActiveDocument;
        VfxSimulationSummary sim = VfxCpuSimulator.Simulate(doc, MaxTimelineTick);
        (double overdraw, int gpuCount, int customMeshCount, bool desktopPass, bool mobilePass) =
            VfxBatchVerifier.EvaluateBudget(doc, sim);
        return new VfxBudgetSummary(
            sim.PeakLiveParticles, overdraw, gpuCount, customMeshCount, desktopPass, mobilePass);
    }

    public (VfxTickSnapshot Draft, VfxTickSnapshot? Candidate) EvaluateCurrentTick()
    {
        VfxTickSnapshot draft = VfxCpuSimulator.EvaluateAtTick(ActiveDocument, (uint)CurrentTick);
        VfxTickSnapshot? cand = StagedProposal is not null
            ? VfxCpuSimulator.EvaluateAtTick(StagedProposal.CandidateDocument, (uint)CurrentTick)
            : null;
        return (draft, cand);
    }

    public (VfxSimulationSummary Draft, VfxSimulationSummary? Candidate) SimulateSummaries()
    {
        VfxSimulationSummary draft = VfxCpuSimulator.Simulate(ActiveDocument, MaxTimelineTick);
        VfxSimulationSummary? cand = StagedProposal is not null
            ? VfxCpuSimulator.Simulate(StagedProposal.CandidateDocument, MaxTimelineTick)
            : null;
        return (draft, cand);
    }

    private void SyncSelection()
    {
        if (ActiveDocument.FindEmitter(SelectedEmitterId) is null && ActiveDocument.Emitters.Count > 0)
        {
            SelectedEmitterId = ActiveDocument.Emitters[0].Id;
        }
    }

    private void SetStatus(string message, bool warning)
    {
        StatusMessage = message;
        StatusIsWarning = warning;
    }

    public void Dispose()
    {
        _loopbackServer?.Dispose();
        _loopbackServer = null;
    }
}

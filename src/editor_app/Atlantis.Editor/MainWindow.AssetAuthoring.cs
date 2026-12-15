using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Atlantis.Gameplay;
using Atlantis.Gameplay.Remote;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Controls.Primitives;
using Avalonia.Automation;
using Avalonia.Media;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.VisualTree;
using Avalonia.Layout;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Atlantis.Editor.Model;
using Atlantis.Gameplay.Assets;
using Doc = Atlantis.Gameplay.Authoring;
using SceneAddress = Atlantis.Gameplay.Authoring.SceneAddress;
using SiblingDirection = Atlantis.Gameplay.Authoring.SiblingDirection;
using SiblingPlacement = Atlantis.Gameplay.Authoring.SiblingPlacement;
using PixelRect = Avalonia.PixelRect;  // the window's pixels; the model's PixelRect is the Viewport image's

namespace Atlantis.Editor;

public sealed partial class MainWindow
{
    private void ReadSelectedMaterial()
    {
        var target = _assetBrowser.State == "Ready" && _assetsList.SelectedItem is AssetSummary { Type: AssetType.Material } row
            ? row.Guid : (AssetGuid?)null;
        if (!_materialSupported || _materialReadTarget == target) { UpdateMaterialButtons(); return; }
        _materialReadTarget = target; _selectedMaterial = null;
        long epoch = ++_materialReadEpoch;
        UpdateMaterialButtons();
        if (target is not AssetGuid guid || _worker is not { } worker || _referenceSessionFailed) return;
        worker.ReadMaterial(guid, (result, legacy, packed, occlusion, combined) =>
        {
            if (!ReferenceEquals(_worker, worker) || _referenceSessionFailed || epoch != _materialReadEpoch ||
                _materialReadTarget != guid) return;
            _materialLegacy = legacy;
            _materialSupportsMetallicRoughness = packed;
            _materialSupportsOcclusion = occlusion;
            _materialSupportsCombinedMaps = combined;
            if (result.IsOk) _selectedMaterial = result.Value;
            else if (result.Error != MaterialError.Unsupported && !_materialSettlement.BlocksSave)
                ShowMaterialState("Selected material: " + result.Error);
            UpdateMaterialButtons();
        });
    }

    private void UpdateMaterialButtons()
    {
        bool connected = _worker is not null && !_referenceSessionFailed;
        bool open = connected && _materialWindow is null && _referenceWindow is null && _assetBrowser.State == "Ready";
        _newMaterial.IsEnabled = open && _materialCanWrite && !_materialSettlement.BlocksSave;
        _copyMaterial.IsEnabled = open && _materialCanWrite && !_materialSettlement.BlocksSave && _selectedMaterial is not null;
        _editMaterial.IsEnabled = _copyMaterial.IsEnabled && _selectedMaterial?.Editable == true;
        _materialRefresh.IsEnabled = connected && !_materialPolling && !_materialSettlement.AwaitingAdmission;
        _materialResume.IsVisible = _materialCanWrite && _materialSettlement.ResumableMaterial is not null;
        _materialResume.IsEnabled = _materialResume.IsVisible && !_materialSettlement.InFlight;
    }

    private void OpenMaterial(MaterialMode mode, Button origin)
    {
        if (!origin.IsEnabled || _materialWindow is not null) return;
        _assetDrag?.Cancel();
        var original = mode == MaterialMode.Create ? null : _selectedMaterial;
        if (mode != MaterialMode.Create && original is null) return;
        var name = _assetsList.SelectedItem is AssetSummary row ? EditorVisuals.AssetName(row) : "";
        ShowMaterialEditor(mode, origin, original, name, _materialLegacy, _materialSupportsMetallicRoughness != false,
            _materialSupportsOcclusion != false, _materialSupportsCombinedMaps != false);
    }

    private void ShowMaterialEditor(MaterialMode mode, Button origin, MaterialRead? original, string name,
        bool legacy, bool packed, bool occlusion, bool combined, LocatedMaterialBinding? binding = null)
    {
        if (_materialWindow is not null || !_materialCanWrite || _materialSettlement.BlocksSave) return;
        var dialog = new MaterialEditorWindow(--_materialSurface, new MaterialDraft(mode, original), name, _assetBrowser.Items,
            !legacy, packed, occlusion, combined, binding is null ? null : mode == MaterialMode.Edit
                ? "Publishing changes this shared material for every use after activation."
                : "Publishing creates a new material. This scene binding stays unchanged until you explicitly replace it.");
        if (binding is not null) dialog.SelectPreviewMesh(binding.Hit.Mesh);
        _materialWindow = dialog;
        dialog.DraftChanged += () => SyncPreviewSelection(invalidate: true);
        dialog.PreviewRequested += () =>
        {
            if (!_previewRequests.RequestDraft()) return;
            dialog.ShowPreview(null, "Rendering draft preview...");
            UpdatePreviewButton();
            StartNextPreview();
        };
        dialog.SaveRequested += request => SubmitMaterial(request, dialog.WithMaps, dialog.WithMetallicRoughness, dialog.WithOcclusion, dialog.WithCombinedMaps, binding);
        dialog.ResumeRequested += ResumeMaterial;
        dialog.Closed += (_, _) =>
        {
            if (_materialWindow != dialog) return;
            _materialWindow = null; SyncPreviewSelection(invalidate: true);
            UpdateMaterialButtons(); origin.Focus();
        };
        dialog.ShowSettlement("", false, false, false);
        SyncPreviewSelection(invalidate: true); UpdateMaterialButtons();
        _ = dialog.ShowDialog(this);
    }

    private void LoseTextureConnection()
    {
        foreach (var state in _textureImports)
        {
            if (state.Admission || state.Running) state.Unknown = true;
            state.Admission = state.Polling = state.Writable = false;
        }
        _texturePoll.Stop();
        RenderTextureStatus();
    }

    private void UpdateTextureButtons()
    {
        var state = SelectedTextureImport;
        var other = _textureImports.FirstOrDefault(entry => entry != state && entry.BlocksOtherWrites);
        bool connected = _worker is not null && !_referenceSessionFailed;
        bool ready = connected && state.Writable && !_textureRepair && other is null &&
            !state.Admission && !state.Polling && !state.Unknown && !state.Running &&
            state.Job?.State != RebuildState.Succeeded;
        _textureRegister.IsEnabled = ready && !state.Committed && Codec.ValidImportName(_textureName.Text);
        _textureResume.IsEnabled = ready && (state.Committed || Codec.ValidImportName(_textureName.Text));
        _textureRefresh.IsEnabled = connected && !state.Admission && !state.Polling;
    }

    private void StartTexture(ImportMode mode)
    {
        if (_worker is not { } worker || !(mode == ImportMode.Resume ? _textureResume : _textureRegister).IsEnabled)
            return;
        var state = SelectedTextureImport;
        string name = mode == ImportMode.Resume && state.Committed ? state.Job!.Name : _textureName.Text!;
        state.Target = (name, mode);
        long task = state.Task = _taskIssues.Begin(state.Kind + " " + mode, name);
        state.Admission = true;
        state.Error = null;
        RenderTextureStatus();
        worker.ImportTexture(name, mode, state.Mode, result =>
        {
            if (!ReferenceEquals(_worker, worker) || _referenceSessionFailed || state.Target != (name, mode)) return;
            state.Admission = false;
            if (result.IsOk && result.Value is { } job && (job.Name, job.Mode) == (name, mode))
                _taskIssues.Admit(task, AssetTaskReceipt.From(job));
            else
                _taskIssues.Admit(task, null, result.IsOk ? "The returned job did not match the import." : result.Error.ToString(),
                    result.IsOk ? TaskResult.Unknown : TaskResult.Refused);
            if (!result.IsOk)
            {
                _textureRepair |= result.Error == ImportError.WorkspaceNeedsRepair;
                state.Writable = result.Error is not (ImportError.Unsupported or ImportError.Unavailable);
                state.Error = result.Error;
            }
            else
            {
                state.Job = result.Value;
                _texturePoll.Start();
            }
            RenderTextureStatus();
        });
    }

    private void QueryTexture() => QueryTexture(SelectedTextureImport);

    private void QueryTexture(TextureImportView state)
    {
        if (_worker is not { } worker || _referenceSessionFailed || state.Polling || state.Admission) return;
        // Latest status can confirm active generation, but only an explicit ID can settle a known running job.
        var id = state.Running ? state.Job?.Id : null;
        long task = state.Task;
        var target = state.Target;
        state.Polling = true;
        UpdateTextureButtons();
        worker.QueryTexture(id, state.Mode, result =>
        {
            if (!ReferenceEquals(_worker, worker) || _referenceSessionFailed) return;
            state.Polling = false;
            if (state.Admission) { UpdateTextureButtons(); return; }
            ObserveImportTask(task, id, result, status => status.ActiveGeneration, status =>
                status.Job is { } job && target == (job.Name, job.Mode) ? AssetTaskReceipt.From(job) : null);
            if (result.IsOk && result.Value.WorkspaceNeedsRepair && state.Task == task)
                _taskIssues.NeedsRepair(task);
            if (!result.IsOk)
            {
                if (id is not null) state.Unknown = true;
                state.Writable = false;
                state.Error = result.Error;
            }
            else
            {
                var status = result.Value;
                _textureRepair = status.WorkspaceNeedsRepair;
                state.Writable = true;
                state.Error = null;
                if (id is not null)
                {
                    if (status.Job is { } job && job.Id == id && state.Job is { } previous &&
                        (job.Name, job.Mode) == (previous.Name, previous.Mode))
                    {
                        state.Job = job;
                        state.Unknown = false;
                    }
                    else
                    {
                        state.Unknown = true;
                    }
                }
                if (!state.Unknown && state.Job?.Generation is { } generation && generation == status.ActiveGeneration)
                {
                    state.Job = null;
                    state.Target = null;
                }
            }
            if (!_textureImports.Any(entry => entry.Running && !entry.Unknown))
                _texturePoll.Stop();
            RenderTextureStatus();
        });
    }

    private void RenderTextureStatus()
    {
        var state = SelectedTextureImport;
        var other = _textureImports.FirstOrDefault(entry => entry != state && entry.BlocksOtherWrites);
        _textureFormat.Text = state.Mode switch
        {
            TextureImportKind.MetallicRoughness => "PNG \u00b7 linear RGBA8 \u00b7 G roughness, B metallic",
            TextureImportKind.Occlusion => "PNG · linear RGBA8 · R occlusion for indirect light",
            TextureImportKind.Normal => "PNG \u00b7 linear RGBA8 \u00b7 tangent space +Y",
            _ => "PNG · sRGB · Base texture or Emissive texture"
        };
        string text = state.Error is { } error ? $"{state.Kind} import: {error}. " : "";
        if (state.Unknown)
        {
            text += $"{state.Kind} {state.Target?.Mode} outcome unknown for {state.Target?.Name}. " +
                    "Inspect the registered texture and complete generations and verify settlement before retrying.";
            if (state.Job is { } known) text += $" Retained job: {known.Id}.";
        }
        else if (state.Admission)
        {
            text += $"Requesting {state.Kind} {state.Target?.Mode} for {state.Target?.Name}…";
        }
        else if (state.Job is { } job)
        {
            text += $"{state.Kind} {job.Name} · job {job.Id} · {job.State}.";
            if (job.Generation is { } generation)
                text += $" Texture {job.RootGuid}. Restart Runtime with --asset-generation {generation}.";
            if (job.Failure is { } failure)
                text += $" {failure.Stage}/{failure.Code}: {failure.Diagnostic} Registration: {failure.Registration}." +
                        (failure.RegisteredRootGuid is { } guid ? $" Texture {guid}. Resume after correction." : "");
        }
        if (other is not null) text += $" View {other.Kind} to check its pending import or recovery.";
        if (_textureRepair) text += " Workspace needs repair before any new write.";
        _textureState.Text = text;
        _textureState.Foreground = state.Error is not null || state.Unknown || _textureRepair || state.Job?.Failure is not null
            ? EditorVisuals.Error : EditorVisuals.Muted;
        UpdateTextureButtons();
    }

    private void SubmitMaterial(MaterialSave request, bool withMaps, bool withMetallicRoughness, bool withOcclusion,
        bool withCombinedMaps, LocatedMaterialBinding? binding = null)
    {
        if (_worker is not { } worker || _referenceSessionFailed || !_materialCanWrite ||
            (_materialSettlement.BlocksSave && request is not MaterialSave.Resume)) return;
        if (binding is not null && !CanUseLocatedMaterial(binding))
        { ShowMaterialState("The material binding changed. Close the dialog and locate it again."); return; }
        if (request is not MaterialSave.Resume)
        {
            _materialCopyOrigin = request.Target.Mode == MaterialMode.Copy ? binding : null;
            _publishedMaterialCopy = null;
        }
        _materialSettlement.Begin(request.Target);
        var target = request.Target;
        long task = _materialTask = _taskIssues.Begin(target.Mode + " material",
            target.Name ?? target.Material?.ToString() ?? "Material", target.Mode == MaterialMode.Copy ? null : target.Material);
        ShowMaterialState();
        worker.SaveMaterial(request, withMaps, withMetallicRoughness, withOcclusion, withCombinedMaps, result =>
        {
            if (!ReferenceEquals(_worker, worker) || _referenceSessionFailed || _materialSettlement.Target != request.Target) return;
            if (result.IsOk && result.Value is { } job && job.Target == target)
                _taskIssues.Admit(task, AssetTaskReceipt.From(job));
            else
                _taskIssues.Admit(task, null, result.IsOk ? "The returned job did not match the material." : result.Error.ToString(),
                    result.IsOk ? TaskResult.Unknown : TaskResult.Refused);
            if (!result.IsOk)
            {
                _materialSettlement.Refused();
                if (withMaps && result.Error == MaterialError.Unsupported)
                {
                    if (withCombinedMaps) _materialSupportsCombinedMaps = false;
                    else if (withOcclusion) _materialSupportsOcclusion = false;
                    else if (withMetallicRoughness) _materialSupportsMetallicRoughness = false;
                    else _materialLegacy = true;
                    _materialWindow?.OfferLegacyEditing();
                    ShowMaterialState(withCombinedMaps
                        ? "This Runtime does not support combined map editing. Choose occlusion editing explicitly or reconnect."
                        : withOcclusion
                        ? "This Runtime does not support occlusion editing. Choose metallic-roughness editing explicitly or reconnect."
                        : withMetallicRoughness
                        ? "This Runtime does not support the metallic-roughness slot. Choose normal and emissive editing explicitly or reconnect."
                        : "This Runtime supports basic material editing. Choose basic editing explicitly or reconnect.");
                    return;
                }
                if (result.Error is MaterialError.Unsupported or MaterialError.Unavailable) _materialCanWrite = false;
                ShowMaterialState("Material save refused: " + result.Error);
                return;
            }
            if (!_materialSettlement.Admit(result.Value)) return;
            _materialResumeWithMetallicRoughness = withMetallicRoughness;
            _materialResumeWithOcclusion = withOcclusion;
            _materialResumeWithCombinedMaps = withCombinedMaps;
            ShowMaterialState(); _materialPoll.Start();
        }, binding, () =>
        {
            if (!ReferenceEquals(_worker, worker) || _materialSettlement.Target != target) return;
            _materialSettlement.Refused();
            _taskIssues.Admit(task, null, "The material binding changed before publication.", TaskResult.Refused);
            ShowMaterialState("The material binding changed. Close the dialog and locate it again.");
        });
    }

    private void ResumeMaterial()
    {
        if (_materialResume.IsEnabled && _materialSettlement.ResumableMaterial is AssetGuid saved)
            SubmitMaterial(new MaterialSave.Resume(saved), !_materialLegacy,
                _materialResumeWithMetallicRoughness || _materialSupportsMetallicRoughness != false,
                _materialResumeWithOcclusion || _materialSupportsOcclusion != false,
                _materialResumeWithCombinedMaps || _materialSupportsCombinedMaps != false);
    }

    private void QueryMaterial()
    {
        if (_materialPolling || _materialSettlement.AwaitingAdmission || _referenceSessionFailed || _worker is not { } worker) return;
        _materialPolling = true;
        var id = _materialSettlement.Id;
        long task = _materialTask;
        var target = _materialSettlement.Target;
        UpdateMaterialButtons();
        worker.QueryMaterial(id, result =>
        {
            if (!ReferenceEquals(_worker, worker) || _referenceSessionFailed) return;
            _materialPolling = false;
            if (id != _materialSettlement.Id) { UpdateMaterialButtons(); return; }
            if (result.IsOk) _taskIssues.ObserveActivation(result.Value.ActiveGeneration);
            if (id is MaterialJobId expected)
                _taskIssues.Observe(task, expected,
                    result.IsOk && result.Value.Job is { } job && job.Target == target ? AssetTaskReceipt.From(job) : null,
                    result.IsOk ? null : result.Error.ToString());
            if (result.IsOk && result.Value.WorkspaceNeedsRepair && task == _materialTask)
                _taskIssues.NeedsRepair(task);
            if (!result.IsOk)
            {
                _materialPoll.Stop();
                if (id is not null) _materialSettlement.LoseReceipt();
                _materialSupported = result.Error != MaterialError.Unsupported;
                _materialCanWrite = result.Error is not (MaterialError.Unavailable or MaterialError.Unsupported);
                ShowMaterialState(_materialSettlement.Unknown ? null : "Material status: " + result.Error);
                return;
            }
            var status = result.Value;
            _materialSupported = true;
            _materialCanWrite = !status.WorkspaceNeedsRepair;
            if (id is not null) _materialSettlement.Observe(status);
            if (_publishedMaterialCopy is null && _materialCopyOrigin is { } origin &&
                _materialSettlement.Job is { State: RebuildState.Succeeded, SavedMaterial: AssetGuid copy })
            {
                _publishedMaterialCopy = new(origin.Scene, origin.Hit.Entity, origin.Hit.Mesh, origin.Hit.Material, copy);
                _materialWindow?.ShowBindingReview(_publishedMaterialCopy.ToString());
            }
            if (_materialSettlement.Job?.Generation is GenerationId published && status.ActiveGeneration == published)
                _materialSettlement = new();
            if (_materialSettlement.InFlight) _materialPoll.Start(); else _materialPoll.Stop();
            if (id is null && _materialSettlement.Unknown && status.Job is { } latest)
            {
                ShowMaterialState($"Latest job {latest.Id} ({latest.State}) is only a hint. " +
                    "Verify the intended durable target and confirm settlement before retrying.");
                return;
            }
            ShowMaterialState(status.WorkspaceNeedsRepair && id is null ? "Material workspace needs repair." : null);
            ReadSelectedMaterial();
        });
    }

    private void ShowMaterialState(string? message = null)
    {
        var job = _materialSettlement.Job;
        bool error = _materialSettlement.Unknown || _materialSettlement.NeedsRepair || job?.Failure is not null || message is not null;
        string target = _materialSettlement.Target is { } subject ? subject.Name ?? subject.Material?.ToString() ?? "" : "";
        string text = message ?? (_materialSettlement.Unknown
            ? $"Material outcome unknown for {target}. " +
                (_materialSettlement.Id is MaterialJobId id ? $"Keep and query job {id}. " : "") +
                "Inspect durable source and generation and confirm settlement before retrying."
            : _materialSettlement.AwaitingAdmission ? $"Requesting material save for {target}..."
            : job is null ? "" : $"Material job {job.Id}: {job.State}.");
        if (message is null && !_materialSettlement.Unknown)
        {
            if (job?.Generation is GenerationId generation)
                text += $" Material {job.SavedMaterial}. Restart Runtime explicitly with --asset-generation {generation}.";
            if (job?.Failure is { } failure)
                text += $" {failure.Stage}/{failure.Code}: {failure.Diagnostic} Source: {failure.SourceState}." +
                    (failure.SavedMaterial is AssetGuid guid ? $" Material {guid}. Resume publication after correction." : "");
            if (job?.Failure?.SourceState == RegistrationState.NotCommitted &&
                _materialSettlement.ResumableMaterial is AssetGuid previous)
                text += $" The previous material {previous} is still committed. Resume publication after correction.";
            if (_materialSettlement.NeedsRepair) text += " Workspace needs repair before any further writes.";
        }
        _materialState.Text = text;
        _materialState.Foreground = error ? EditorVisuals.Error : EditorVisuals.Muted;
        UpdateMaterialButtons();
        _materialWindow?.ShowSettlement(text, _materialSettlement.BlocksSave || !_materialCanWrite,
            _materialResume.IsEnabled, error);
    }

    private void SyncPreviewSelection(bool invalidate = false)
    {
        var visibleMesh = !_projectVisible && _assetBrowser.State == "Ready" &&
            _assetsList.SelectedItem is AssetSummary { Type: AssetType.Mesh };
        _previewMaterial.IsVisible = _previewPair.IsVisible = visibleMesh;
        _previewMaterial.IsEnabled = visibleMesh && _referenceWindow is null && _previewSession is not null;
        AssetPreviewInputs? inputs = null;
        if (_previewSession is not null)
        {
            if (_materialWindow is { } materialWindow) inputs = materialWindow.Inputs;
            else if (_referenceWindow is { } chooser) inputs = chooser.PreviewInputs;
            else if (_assetTabs.SelectedIndex == 1 && visibleMesh && _assetsList.SelectedItem is AssetSummary mesh)
                inputs = new(mesh.Guid, (_previewMaterial.SelectedItem as AssetSummary)?.Guid);
        }
        if (_previewRequests.SetInputs(inputs, invalidate)) ClearPreview();
        UpdatePreviewButton();
        UpdateThumbnailView();
    }

    private void EndPreviewSession()
    {
        CancelMarquee();
        _previewSession = null;
        ResetThumbnails();
        _previewMaterial.SelectedItem = null;
        SyncPreviewSelection(invalidate: true);
    }

    private void ClearPreview()
    {
        static void Clear(Image image, TextBlock state)
        {
            var previous = image.Source as Bitmap;
            image.Source = null;
            image.IsVisible = false;
            previous?.Dispose();
            state.Text = "";
        }
        _materialWindow?.ClearPreview();
        Clear(_previewImage, _previewState);
        if (_referenceWindow is { } chooser) Clear(chooser.PreviewImage, chooser.PreviewState);
        _previewRetry = _previewUnavailable = false;
    }

    private void UpdatePreviewButton()
    {
        void Update(Button button, bool withMaterial, bool surfaceCurrent, string label)
        {
            bool currentMode = withMaterial == _previewWithMaterial;
            button.Content = currentMode && _previewRetry ? "Retry preview" : label;
            button.IsEnabled = surfaceCurrent && (!currentMode || !_previewUnavailable) &&
                _previewRequests.CanRequest(withMaterial);
        }
        Update(_previewMesh, false, _referenceWindow is null, "Preview geometry");
        Update(_previewPair, true, _referenceWindow is null, "Preview with material");
        if (_referenceWindow is { } chooser) Update(chooser.PreviewButton, true, true, "Preview with material");
        _materialWindow?.SetPreviewEnabled(_previewRequests.CanRequestDraft());
    }

    private void RequestPreview(bool withMaterial)
    {
        var chooser = _referenceWindow;
        var button = withMaterial ? chooser?.PreviewButton ?? _previewPair : _previewMesh;
        if (!button.IsEnabled || !_previewRequests.Request(withMaterial)) return;
        ClearPreview();
        _previewWithMaterial = withMaterial;
        var state = chooser?.PreviewState ?? _previewState;
        state.Text = withMaterial ? "Loading material preview…" : "Loading geometry preview…";
        UpdatePreviewButton();
        StartNextPreview();
    }

    private async void StartNextPreview()
    {
        if (_previewSession is not { } session) return;
        if (_previewRequests.TakeNext() is not { } intent)
        {
            ScheduleThumbnail();
            return;
        }
        // One worker owns each ordinary SDK connection from setup through disposal.
        // Window closure invalidates its intent without waiting on that worker.
        try
        {
            var result = await Task.Run(() => ReadPreview(session, intent));
            var chooser = _referenceWindow;
            if (!_previewRequests.CanSend(intent) || !ReferenceEquals(_previewSession, session) ||
                intent.Surface != (_materialWindow?.Surface ?? chooser?.Target.Request ?? 0)) return;
            if (_materialWindow is { } draftWindow)
            {
                draftWindow.ShowPreview(result.Png, result.Message);
                return;
            }
            var image = chooser?.PreviewImage ?? _previewImage;
            var state = chooser?.PreviewState ?? _previewState;
            if (result.Png is { } png)
            {
                try
                {
                    using var stream = new MemoryStream(png, writable: false);
                    image.Source = new Bitmap(stream);
                    image.IsVisible = true;
                    state.Text = intent.Material is AssetGuid material
                        ? $"Material preview · fixed lighting\nMesh: {intent.Guid}\nMaterial: {material}"
                        : "Geometry preview · unlit vertex colors";
                }
                catch (Exception error)
                {
                    ClearPreview();
                    state.Text = "Could not decode the preview. " + error.Message;
                    _previewRetry = true;
                }
            }
            else
            {
                state.Text = result.Message;
                _previewRetry = result.Retry;
                _previewUnavailable = !result.Retry;
            }
        }
        finally
        {
            _previewRequests.Settle(intent);
            UpdatePreviewButton();
            StartNextPreview();
        }
    }

    private (byte[]? Png, string? Message, bool Retry) ReadPreview(SessionInfo session, AssetPreviewIntent intent)
    {
        try
        {
            if (!_previewRequests.CanSend(intent)) return default;
            using var preview = RemoteSession.Connect(session);
            if (!_previewRequests.CanSend(intent)) return default;
            if (intent.Draft is MaterialRecipe recipe)
            {
                var draft = intent.WithCombinedMaps ? preview.Assets.PreviewMaterialDraftWithCombinedMaps(intent.Guid, recipe) :
                    intent.WithOcclusion ? preview.Assets.PreviewMaterialDraftWithOcclusion(intent.Guid, recipe) :
                    intent.WithMetallicRoughness ? preview.Assets.PreviewMaterialDraftWithMetallicRoughness(intent.Guid, recipe) :
                    intent.WithMaps ? preview.Assets.PreviewMaterialDraftWithMaps(intent.Guid, recipe)
                    : preview.Assets.PreviewMaterialDraft(intent.Guid, recipe);
                return draft.IsOk ? (draft.Value.PngBytes, null, false) :
                    (null, "Draft preview failed: " + draft.Error + ". Check the mesh and base texture or retry.", true);
            }
            if (intent.Material is AssetGuid material)
            {
                var pair = preview.Assets.PreviewMeshMaterial(intent.Guid, material);
                if (pair.IsOk) return (pair.Value.PngBytes, null, false);
                return pair.Error switch
                {
                    MeshMaterialPreviewError.Unsupported => (null, "Material preview requires an updated Runtime.", false),
                    MeshMaterialPreviewError.Unavailable => (null, "Runtime has no usable material preview context.", false),
                    MeshMaterialPreviewError.CatalogUnavailable => (null, "Catalog unavailable. Restart Runtime after repairing the build.", false),
                    MeshMaterialPreviewError.Busy => (null, "Runtime is busy with another preview. Retry when ready.", true),
                    MeshMaterialPreviewError.UnsupportedMaterial => (null, "UnsupportedMaterial. Choose an opaque base PBR material with one sRGB RGBA8 texture.", false),
                    MeshMaterialPreviewError.DependencyUnavailable => (null, "DependencyUnavailable. Repair the material's cooked base texture and retry.", true),
                    MeshMaterialPreviewError.TooLarge => (null, "TooLarge. Choose a smaller mesh or material texture.", false),
                    MeshMaterialPreviewError.UnknownMesh or MeshMaterialPreviewError.NotMesh => (null, "Select a mesh from this Runtime's catalog.", false),
                    MeshMaterialPreviewError.UnknownMaterial or MeshMaterialPreviewError.NotMaterial => (null, "Select a material from this Runtime's catalog.", false),
                    MeshMaterialPreviewError.InvalidMesh or MeshMaterialPreviewError.InvalidMaterial =>
                        (null, $"{pair.Error}. Repair the cooked asset and retry.", true),
                    MeshMaterialPreviewError.IncompatiblePair => (null, "IncompatiblePair. Choose a mesh that can be framed with its cooked UVs and normals.", false),
                    _ => (null, "Material preview failed: " + pair.Error + ". See the Runtime log and retry.", true),
                };
            }
            var result = preview.Assets.PreviewMesh(intent.Guid);
            if (result.IsOk) return (result.Value.PngBytes, null, false);
            return result.Error switch
            {
                PreviewError.Unsupported => (null, "Geometry preview requires an updated Runtime.", false),
                PreviewError.Unavailable => (null, "Runtime has no usable geometry preview context.", false),
                PreviewError.CatalogUnavailable => (null, "Catalog unavailable. Restart Runtime after repairing the build.", false),
                PreviewError.Busy => (null, "Runtime is busy with another preview. Retry when ready.", true),
                PreviewError.TooLarge => (null, "This mesh exceeds the geometry preview size limit.", false),
                _ => (null, "Geometry preview failed: " + result.Error + ". See the Runtime log for details.", true),
            };
        }
        catch (RemoteException error)
        {
            return (null, "Geometry preview connection failed: " + error.Message, true);
        }
    }

    private void UpdateRebuildButtons()
    {
        UpdateWorkspaceReset();
        bool available = _worker is not null && !_referenceSessionFailed && !_rebuildPending;
        UpdateStaticGroupReviewButton(available);
        _rebuildStart.IsEnabled = available && !_rebuildRunning && !_renameUnknown && _assetBrowser.State == "Ready" &&
                                  _assetsList.SelectedItem is AssetSummary;
        _rebuildRefresh.IsEnabled = available && (!_renameUnknown || _rebuildJob is not null);
        string? name = _assetBrowser.SelectionVisible
            ? AssetBrowser.RegisteredColorName(_assetsList.SelectedItem as AssetSummary) : null;
        _rebuildStart.Content = name is null ? "Rebuild selected" : "Reimport PNG";
        _reimportInput.IsVisible = name is not null;
        _reimportInput.Text = name is null ? "" : "Update inbox/" + name +
            "/source.png in the configured project. Use the active named generation.";
        UpdateReferences();
        bool editing = _assetBrowser.RenameIntent is not null && _renameDraftGeneration is not null;
        bool checkingRemoval = _assetBrowser.RemovalIntent is not null && !_referenceSessionFailed;
        if (!checkingRemoval)
        {
            _removalPoll.Stop();
            _removalReceipt = null;
            _removalQueryPending = false;
            _removalState.Text = "";
        }
        _removalState.IsVisible = checkingRemoval;
        bool moving = _assetBrowser.MoveIntent is not null;
        if (_moveEditor is not null) _moveEditor.IsVisible = moving && !_referenceSessionFailed;
        _moveTexture.IsVisible = name is not null && !editing && !checkingRemoval && !moving;
        _moveTexture.IsEnabled = available && !_rebuildRunning && !_renameUnknown && _moveTexture.IsVisible;
        _movePublish.IsEnabled = moving && _moveDraftGeneration is not null && available && !_rebuildRunning && !_renameUnknown &&
            _moveDestination.Text is string destination && Codec.ValidTextureLogicalPath(destination);
        _moveCancel.IsEnabled = moving && !_rebuildPending;
        _removeRegistration.IsVisible = name is not null && !editing && !checkingRemoval && !moving;
        _removeRegistration.IsEnabled = available && !_rebuildRunning && !_renameUnknown;
        _confirmRemoval.IsVisible = checkingRemoval && _removalReceipt?.State == TextureRemovalState.Ready;
        _confirmRemoval.IsEnabled = _confirmRemoval.IsVisible && available && !_rebuildRunning && !_renameUnknown;
        _cancelRemoval.IsVisible = checkingRemoval;
        _renameTexture.IsVisible = name is not null && !editing && !moving;
        _renameTexture.IsEnabled = available && !_rebuildRunning && !_renameUnknown && name is not null && !checkingRemoval && !moving;
        if (_renameEditor is not null) _renameEditor.IsVisible = editing && !_referenceSessionFailed;
        _renamePublish.IsEnabled = editing && available && !_rebuildRunning && !_renameUnknown && Codec.ValidImportName(_renameLabel.Text);
        _renameCancel.IsEnabled = editing;
    }

    private void BeginTextureRemoval()
    {
        if (!_removeRegistration.IsEnabled || _worker is not { } worker ||
            _assetBrowser.BeginRemoval() is not { } intent) return;
        _removalState.Text = "Checking project references…";
        UpdateRebuildButtons();
        worker.QueryRebuild(null, status =>
        {
            if (!ReferenceEquals(worker, _worker) || !intent.Intent.Current || _referenceSessionFailed) return;
            if (!status.IsOk || status.Value!.ActiveGeneration is not GenerationId generation)
            {
                _removalState.Text = "Removal requires a compatible Runtime and an active named generation.";
                return;
            }
            _activeAssetGeneration = generation;
            ReadTextureRemoval(worker, intent, generation, null);
        });
    }

    private void ReadTextureRemoval(EditorWorker worker, TextureRemovalIntent intent, GenerationId generation,
        TextureRemovalCheckId? id)
    {
        if (_removalQueryPending) return;
        _removalQueryPending = true;
        worker.CheckTextureRemoval(intent, generation, id, (result, diagnostic) =>
        {
            if (!ReferenceEquals(worker, _worker) || !intent.Intent.Current || _referenceSessionFailed) return;
            _removalQueryPending = false;
            if (result is not { IsOk: true } accepted || accepted.Value is not { } check ||
                check.Asset != intent.Asset.Guid || check.ExpectedGeneration != generation ||
                generation != _activeAssetGeneration || id is { } expected && check.Id != expected)
            {
                _removalReceipt = null;
                _removalPoll.Stop();
                _removalState.Text = diagnostic ?? "Cannot verify removal eligibility. Check again. " + result?.Error;
                UpdateRebuildButtons();
                return;
            }
            _removalReceipt = check;
            if (check.State == TextureRemovalState.Checking) _removalPoll.Start(); else _removalPoll.Stop();
            string png = "inbox/" + AssetBrowser.RegisteredColorName(intent.Asset) + "/source.png";
            _removalState.Text = check.State switch
            {
                TextureRemovalState.Checking => "Checking project references…",
                TextureRemovalState.Ready => $"Remove {EditorVisuals.AssetName(intent.Asset)} from the registry? The original {png} is kept.",
                TextureRemovalState.Referenced => "Removal refused. Referenced by:\n" +
                    string.Join("\n", check.Blockers.Select(blocker =>
                        blocker.Source + (blocker.Slot is { } slot ? $" ({slot})" : ""))) +
                    (check.Truncated ? "\nAdditional references omitted." : "") +
                    (check.Incomplete ? "\nThe check was incomplete." : ""),
                _ => "Removal refused. " + check.State + ". " + check.Diagnostic,
            };
            UpdateRebuildButtons();
        });
    }

    private void ConfirmTextureRemoval()
    {
        if (!_confirmRemoval.IsEnabled || _worker is not { } worker || _assetBrowser.RemovalIntent is not { } intent ||
            _removalReceipt is not { State: TextureRemovalState.Ready } check || check.Asset != intent.Asset.Guid ||
            check.ExpectedGeneration != _activeAssetGeneration) return;
        _rebuildPending = true;
        _rebuildJob = null;
        _assetWriteLabel = "Remove registration";
        _renameRequestContext = $"{check.Asset} in generation {check.ExpectedGeneration}";
        _rebuildState.Text = "Requesting removal…";
        long task = _rebuildTask = _taskIssues.Begin("Remove registration", EditorVisuals.AssetName(intent.Asset), check.Asset);
        UpdateRebuildButtons();
        worker.RemoveTexture(intent, check, (result, diagnostic, refusal, remoteError) =>
        {
            if (!ReferenceEquals(worker, _worker)) return;
            CompleteAssetMutation(task, check.Asset, result, remoteError?.ToString() ?? diagnostic, refusal);
            _rebuildPending = false;
            _assetBrowser.CancelRemoval();
            if (result is { IsOk: true } accepted) ShowRebuild(accepted.Value!);
            else
            {
                _renameUnknown = diagnostic?.Contains("outcome unknown", StringComparison.Ordinal) == true;
                _rebuildState.Text = diagnostic ?? "Removal refused. Check again. " + result?.Error;
                if (!_renameUnknown) _renameRequestContext = null;
            }
            UpdateRebuildButtons();
        });
    }

    private void BeginTextureRename()
    {
        if (!_renameTexture.IsEnabled || _worker is not { } worker || _assetBrowser.BeginRename() is not { } intent) return;
        _renameDraftGeneration = null;
        _rebuildPending = true;
        // Discovery and status come from the same worker connection.
        UpdateRebuildButtons();
        worker.QueryRebuild(null, status =>
        {
            if (!ReferenceEquals(worker, _worker) || _referenceSessionFailed) return;
            _rebuildPending = false;
            if (!intent.Intent.Current) { UpdateRebuildButtons(); return; }
            if (!status.IsOk || status.Value!.ActiveGeneration is not GenerationId generation)
            {
                _assetBrowser.CancelRename();
                _rebuildState.Text = status.IsOk ? "Rename requires an active named generation." :
                    "Rename requires a compatible managed Runtime: " + status.Error;
            }
            else if (status.Value.Job?.State == RebuildState.Running)
            {
                _assetBrowser.CancelRename();
                _rebuildState.Text = "A managed asset job is running. Check its status before renaming.";
            }
            else
            {
                _activeAssetGeneration = _renameDraftGeneration = generation;
                _renamePath.Text = "Original input: inbox/" + AssetBrowser.RegisteredColorName(intent.Asset) + "/source.png";
                _renameLabel.Text = EditorVisuals.AssetName(intent.Asset);
            }
            UpdateRebuildButtons();
            if (_renameEditor?.IsVisible == true) { _renameLabel.Focus(); _renameLabel.SelectAll(); }
        });
    }

    private void PublishTextureRename()
    {
        if (!_renamePublish.IsEnabled || _worker is not { } worker || _assetBrowser.RenameIntent is not { } intent ||
            _renameDraftGeneration is not GenerationId generation || _renameLabel.Text is not string label) return;
        _rebuildPending = true; _rebuildJob = null;
        _assetWriteLabel = "Rename";
        _renameRequestContext = $"{intent.Asset.Guid} in generation {generation} to '{label}'";
        _rebuildState.Text = "Requesting rename…";
        long task = _rebuildTask = _taskIssues.Begin("Rename texture", EditorVisuals.AssetName(intent.Asset) + " → " + label, intent.Asset.Guid);
        UpdateRebuildButtons();
        worker.RenameTexture(intent, generation, label, (result, diagnostic, refusal, remoteError) =>
        {
            if (!ReferenceEquals(worker, _worker)) return;
            CompleteAssetMutation(task, intent.Asset.Guid, result, remoteError?.ToString() ?? diagnostic, refusal);
            _rebuildPending = false;
            _assetBrowser.CancelRename();
            _renameDraftGeneration = null;
            if (result is { IsOk: true } accepted) ShowRebuild(accepted.Value!);
            else
            {
                _renameUnknown = diagnostic?.Contains("outcome unknown", StringComparison.Ordinal) == true;
                _rebuildState.Text = diagnostic ?? (result?.Error switch
                {
                    RenameTextureError.NameConflict => "Rename refused: NameConflict. Choose an unused display name.",
                    RenameTextureError.StaleSnapshot => "Rename refused: StaleSnapshot. Restart into the committed generation and check the asset.",
                    RenameTextureError.Unsupported => "Rename is unsupported by the connected Runtime.",
                    _ => "Rename refused: " + result?.Error,
                });
                if (!_renameUnknown) _renameRequestContext = null;
            }
            UpdateRebuildButtons();
        });
    }

    private void BeginTextureMove()
    {
        if (!_moveTexture.IsEnabled || _worker is not { } worker || _assetBrowser.BeginMove() is not { } intent) return;
        _moveDraftGeneration = null;
        _rebuildPending = true;
        // Discovery and status come from the same worker connection.
        UpdateRebuildButtons();
        worker.QueryRebuild(null, status =>
        {
            if (!ReferenceEquals(worker, _worker) || _referenceSessionFailed) return;
            _rebuildPending = false;
            if (!intent.Intent.Current) { UpdateRebuildButtons(); return; }
            if (!status.IsOk || status.Value!.ActiveGeneration is not GenerationId generation)
            {
                _assetBrowser.CancelMove();
                _rebuildState.Text = status.IsOk ? "Move requires an active named generation." :
                    "Move requires a compatible managed Runtime: " + status.Error;
            }
            else if (status.Value.Job?.State == RebuildState.Running)
            {
                _assetBrowser.CancelMove();
                _rebuildState.Text = "A managed asset job is running. Check its status before renaming.";
            }
            else
            {
                _activeAssetGeneration = _moveDraftGeneration = generation;
                _movePaths.Text = "Current Assets path: " + AssetBrowseProjection.EffectiveLogicalPath(intent.Asset) + "\nOriginal input: inbox/" + AssetBrowser.RegisteredColorName(intent.Asset) + "/source.png";
                _moveDestination.Text = AssetBrowseProjection.EffectiveLogicalPath(intent.Asset);
            }
            UpdateRebuildButtons();
            if (_moveEditor?.IsVisible == true) { _moveDestination.Focus(); _moveDestination.SelectAll(); }
        });
    }

    private void PublishTextureMove()
    {
        if (!_movePublish.IsEnabled || _worker is not { } worker || _assetBrowser.MoveIntent is not { } intent ||
            _moveDraftGeneration is not GenerationId generation || _moveDestination.Text is not string destination ||
            AssetBrowseProjection.EffectiveLogicalPath(intent.Asset) is not string expectedPath) return;
        _rebuildPending = true; _rebuildJob = null;
        _assetWriteLabel = "Move";
        _renameRequestContext = $"{intent.Asset.Guid} in generation {generation} to '{destination}'";
        _rebuildState.Text = "Requesting move…";
        long task = _rebuildTask = _taskIssues.Begin("Move texture", expectedPath + " → " + destination, intent.Asset.Guid);
        UpdateRebuildButtons();
        worker.MoveTexture(intent, generation, expectedPath, destination, (result, diagnostic, refusal, remoteError) =>
        {
            if (!ReferenceEquals(worker, _worker)) return;
            CompleteAssetMutation(task, intent.Asset.Guid, result, remoteError?.ToString() ?? diagnostic, refusal);
            _rebuildPending = false;
            _assetBrowser.CancelMove();
            _moveDraftGeneration = null;
            if (result is { IsOk: true } accepted) ShowRebuild(accepted.Value!);
            else
            {
                _renameUnknown = diagnostic?.Contains("outcome unknown", StringComparison.Ordinal) == true;
                _rebuildState.Text = diagnostic ?? (result?.Error switch
                {
                    MoveTextureError.PathConflict => "Move refused: PathConflict. Choose a vacant Assets path.",
                    MoveTextureError.StaleSnapshot => "Move refused: StaleSnapshot. Restart into the committed generation and check the asset.",
                    MoveTextureError.Unsupported => "Move is unsupported by the connected Runtime.",
                    _ => "Move refused: " + result?.Error,
                });
                if (!_renameUnknown) _renameRequestContext = null;
            }
            UpdateRebuildButtons();
        });
    }

    private void UpdateReferences()
    {
        bool eligible = _assetBrowser.CanScanReferences;
        bool scanning = _assetBrowser.DependentScan is not null;
        bool locating = _assetBrowser.ReferenceLocate is not null;
        bool available = _worker is not null && !_referenceSessionFailed;
        var result = _assetBrowser.DependentResult;
        _viewReferences.IsVisible = eligible;
        _viewReferences.Content = result is null ? "View References" : "Refresh References";
        _viewReferences.IsEnabled = eligible && available && !scanning;
        _cancelReferences.IsVisible = eligible && (scanning || locating);
        _referenceScope.IsVisible = eligible || result is not null;
        _referenceStatus.Text = _assetBrowser.ReferenceNotice ?? (scanning ? "Checking direct material references…" :
            locating ? "Verifying the material slot…" : result switch
            {
                { Complete: true, Matches.Count: 0 } => "No direct material references in this catalog.",
                { Complete: true } => "Check complete.",
                { Complete: false } => "Check incomplete. " + (result.Diagnostic ?? "Some material references could not be verified."),
                _ => "",
            });
        _referenceStatus.IsVisible = !string.IsNullOrEmpty(_referenceStatus.Text);
        _referenceResults.IsEnabled = eligible && available && !scanning;
        _referenceResults.IsVisible = result?.Matches.Count > 0;
        if (!ReferenceEquals(_referenceResults.ItemsSource, result?.Matches)) _referenceResults.ItemsSource = result?.Matches;

        var located = _assetBrowser.LocatedReference;
        if (!ReferenceEquals(_shownReference, located))
        {
            _shownReference = located;
            _locatedSlots.Children.Clear();
            if (located is not null) ShowLocatedSlots(located);
        }
    }

    private void ShowLocatedSlots(LocatedAssetReference located)
    {
        _locatedSlots.Children.Add(EditorVisuals.Heading("Material texture slots"));
        TextBox? target = null;
        foreach (var (slot, texture) in MaterialTextureReferences.Slots(located.Values))
        {
            if (texture is not AssetGuid guid || guid.IsNil) continue;
            var asset = _assetBrowser.Items.FirstOrDefault(item => item.Guid == guid);
            var row = EditorVisuals.ReadOnlyTextureSlot(slot, asset is null ? guid.ToString() : EditorVisuals.AssetName(asset), guid);
            _locatedSlots.Children.Add(row);
            if (slot == located.Slot) target = row;
        }
        if (target is null) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_shuttingDown || _assetTabs.SelectedIndex != 1 || !ReferenceEquals(_assetBrowser.LocatedReference, located)) return;
            target.BringIntoView();
            target.Focus();
        }, DispatcherPriority.Loaded);
    }

    private void ViewReferences()
    {
        if (!_viewReferences.IsEnabled || _worker is not { } worker ||
            _assetBrowser.BeginDependents(_activeAssetGeneration) is not { } scan) return;
        UpdateReferences();
        worker.ReadAffectedMaterials(scan, result =>
        {
            if (!_shuttingDown && ReferenceEquals(worker, _worker) && _assetBrowser.CompleteDependents(scan, result))
                UpdateReferences();
        });
    }

    private void LocateReference(AssetReferenceRow row)
    {
        if (_referenceSessionFailed || _worker is not { } worker ||
            _assetBrowser.BeginReferenceLocate(row, _activeAssetGeneration) is not { } locate) return;
        UpdateReferences();
        worker.LocateAssetReference(locate, read =>
        {
            if (_shuttingDown || !ReferenceEquals(worker, _worker) || _referenceSessionFailed ||
                !_assetBrowser.CompleteReferenceLocate(locate, read, out var located)) return;
            if (located is not null) RevealAsset(located.Material, located);
            else UpdateReferences();
        });
    }

    private void CompleteAssetMutation<TError>(long task, AssetGuid target, Outcome<RebuildJob, TError>? result,
        string? diagnostic, TaskResult refusal) where TError : struct, Enum
    {
        if (result is { IsOk: true, Value: { } job })
        {
            if (job.Asset == target) _taskIssues.Admit(task, AssetTaskReceipt.From(job));
            else _taskIssues.Admit(task, null, "The returned job did not match the asset.", TaskResult.Unknown);
        }
        else _taskIssues.Admit(task, null, diagnostic ?? result?.Error.ToString(), refusal);
    }

    private void StartAssetRebuild()
    {
        if (!_rebuildStart.IsEnabled || _worker is not { } worker ||
            _assetsList.SelectedItem is not AssetSummary selected) return;
        _assetBrowser.CancelRename();
        _renameRequestContext = null;
        _rebuildPending = true; _rebuildJob = null;
        long task = _rebuildTask = _taskIssues.Begin("Rebuild asset", EditorVisuals.AssetName(selected), selected.Guid);
        _rebuildState.Text = "Requesting rebuild…";
        UpdateRebuildButtons();
        worker.RebuildAsset(selected.Guid, result =>
        {
            if (!ReferenceEquals(worker, _worker) || _referenceSessionFailed) return;
            _rebuildPending = false;
            CompleteAssetMutation(task, selected.Guid, (Outcome<RebuildJob, RebuildError>?)result, null, TaskResult.Refused);
            if (result.IsOk) ShowRebuild(result.Value!);
            else
            {
                string guidance = AssetBrowser.RegisteredColorName(selected) is null ? "" : result.Error switch
                {
                    RebuildError.Unavailable => " Check the managed profile and activate the latest committed generation.",
                    RebuildError.UnsupportedProducer => " Use an active named generation and a Runtime that supports this registered color texture.",
                    RebuildError.WorkspaceNeedsRepair => " Keep using the previous generation and inspect the workspace offline.",
                    _ => "",
                };
                _rebuildState.Text = "Rebuild refused: " + result.Error + "." + guidance;
            }
            UpdateRebuildButtons();
        });
    }

    private void ReadRebuildStatus()
    {
        if (!_rebuildRefresh.IsEnabled || _worker is not { } worker) return;
        _rebuildPending = true;
        UpdateRebuildButtons();
        var id = _rebuildJob;
        long task = _rebuildTask;
        worker.QueryRebuild(id, result =>
        {
            if (!ReferenceEquals(worker, _worker) || _referenceSessionFailed) return;
            _rebuildPending = false;
            if (result.IsOk) _taskIssues.ObserveActivation(result.Value.ActiveGeneration);
            if (id is RebuildId expected)
                _taskIssues.Observe(task, expected, result.IsOk && result.Value.Job is { } observed &&
                    _taskIssues.Find(task)?.Asset == observed.Asset ? AssetTaskReceipt.From(observed) : null,
                    result.IsOk ? null : result.Error.ToString());
            if (result.IsOk)
            {
                _activeAssetGeneration = result.Value!.ActiveGeneration;
                _renameUnknown = false;
                if (_assetBrowser.RenameIntent is not null && _renameDraftGeneration != _activeAssetGeneration)
                    _assetBrowser.CancelRename();
                ShowRebuild(result.Value.Job);
            }
            else
            {
                _rebuildPoll.Stop(); _rebuildRunning = false;
                if (result.Error == RebuildError.UnknownJob && _renameRequestContext is string target && _rebuildJob is RebuildId id)
                {
                    _renameUnknown = true;
                    _rebuildState.Text = $"{_assetWriteLabel} {target}, job {id}: outcome unknown (record expired). Inspect the workspace before retrying.";
                }
                else
                {
                    if (result.Error == RebuildError.UnknownJob) _rebuildJob = null;
                    _rebuildState.Text = "Rebuild status: " + result.Error;
                }
            }
            UpdateRebuildButtons();
        });
    }

    private void ShowRebuild(RebuildJob? job)
    {
        _rebuildJob = job?.Id;
        _rebuildRunning = job?.State == RebuildState.Running;
        if (_rebuildRunning) _rebuildPoll.Start(); else _rebuildPoll.Stop();
        string action = _renameRequestContext is null ? "Rebuild" : _assetWriteLabel;
        string state = job is null ? "No admitted job" : $"{action} {job.Id} · {job.State}";
        if (job?.Failure is RebuildFailure failure)
            state += $" · {failure.Stage}/{failure.Code}: {failure.Diagnostic}";
        if (job?.Generation is GenerationId published)
            state += $" · published {published}. Restart Runtime explicitly with --asset-generation {published}.";
        if (_activeAssetGeneration is GenerationId active) state += $" Active generation: {active}.";
        _rebuildState.Text = state;
    }

    private void UpdateImportButtons()
    {
        bool available = _worker is not null && !_referenceSessionFailed && !_importPending;
        _importRefresh.IsEnabled = available;
        _importRegister.IsEnabled = _importResume.IsEnabled = available && !_importRunning && Codec.ValidImportName(_importName.Text);
    }

    private void StartImport(ImportMode mode)
    {
        if (!_importRegister.IsEnabled || _worker is not { } worker || _importName.Text is not { } name) return;
        _importPending = true;
        _importJob = null;
        long task = _importTask = _taskIssues.Begin(mode + " scene import", name);
        _importState.Text = "Requesting import…";
        UpdateImportButtons();
        worker.ImportAsset(name, mode, result =>
        {
            if (!ReferenceEquals(worker, _worker) || _referenceSessionFailed) return;
            _importPending = false;
            if (result.IsOk && result.Value is { } job && (job.Name, job.Mode) == (name, mode))
                _taskIssues.Admit(task, AssetTaskReceipt.From(job));
            else
                _taskIssues.Admit(task, null, result.IsOk ? "The returned job did not match the import." : result.Error.ToString(),
                    result.IsOk ? TaskResult.Unknown : TaskResult.Refused);
            if (result.IsOk) ShowImport(result.Value!);
            else _importState.Text = "Import refused: " + result.Error;
            UpdateImportButtons();
        });
    }

    private void ReadImportStatus()
    {
        if (!_importRefresh.IsEnabled || _worker is not { } worker) return;
        _importPending = true;
        UpdateImportButtons();
        var id = _importJob;
        long task = _importTask;
        worker.QueryImport(id, result =>
        {
            if (!ReferenceEquals(worker, _worker) || _referenceSessionFailed) return;
            _importPending = false;
            ObserveImportTask(task, id, result, status => status.ActiveGeneration, status =>
                status.Job is { } job && _taskIssues.Find(task) is { } row &&
                row.Target == job.Name && row.Operation == job.Mode + " scene import" ? AssetTaskReceipt.From(job) : null);
            if (result.IsOk) ShowImport(result.Value!.Job);
            else
            {
                _importPoll.Stop();
                _importRunning = false;
                _importState.Text = result.Error == ImportError.UnknownJob ? $"Import {_importJob} outcome unknown." :
                    "Import status refused: " + result.Error;
                if (result.Error == ImportError.UnknownJob) _importJob = null;
            }
            UpdateImportButtons();
        });
    }

    private void ShowImport(ImportJob? job)
    {
        _importJob = job?.Id;
        _importRunning = job?.State == RebuildState.Running;
        if (_importRunning) _importPoll.Start(); else _importPoll.Stop();
        string text = job is null ? "No admitted import" : $"Import {job.Name} ({job.Id}) · {job.State}";
        if (job?.Failure is ImportFailure failure)
        {
            text += $" · {failure.Stage}/{failure.Code}: {failure.Diagnostic} · registration {failure.Registration}";
            if (failure.RegisteredRootGuid is AssetGuid root) text += $" ({root}). Resume publication after correction.";
        }
        if (job?.Generation is GenerationId generation)
            text += $" · published {generation}. Restart Runtime explicitly with --asset-generation {generation}.";
        _importState.Text = text;
    }

}

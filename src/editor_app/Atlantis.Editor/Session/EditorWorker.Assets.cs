using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Atlantis.Gameplay;
using Atlantis.Gameplay.Authoring;
using Atlantis.Gameplay.Assets;
using Atlantis.Gameplay.Remote;
using W = Atlantis.Gameplay.World;
using Command = Atlantis.Gameplay.Authoring.Command;
using CommandFailure = Atlantis.Gameplay.Authoring.CommandFailure;
using Event = Atlantis.Gameplay.Authoring.Event;
using EventFilter = Atlantis.Gameplay.Authoring.EventFilter;
using SetProperty = Atlantis.Gameplay.Authoring.SetProperty;
using AddComponent = Atlantis.Gameplay.Authoring.AddComponent;
using RemoveComponent = Atlantis.Gameplay.Authoring.RemoveComponent;
using PropertyChanged = Atlantis.Gameplay.Authoring.PropertyChanged;
using ComponentAdded = Atlantis.Gameplay.Authoring.ComponentAdded;
using ComponentRemoved = Atlantis.Gameplay.Authoring.ComponentRemoved;
using Atlantis.Editor.Model;

namespace Atlantis.Editor;


public sealed partial class EditorWorker : IDisposable
{
    internal sealed record RenderLookReview(DocumentState Document, RenderLookSnapshot Snapshot, long Lifetime);

    private RenderLookReview? ReadRenderLook(RemoteSession session)
    {
        if (_document is not RemoteAuthoringDocument document ||
            ReadPersistence(session).State is not { Provenance: Provenance.HandAuthored } before ||
            document.ObserveEvents() is not { } opening) return null;
        long lifetime = MeshDocumentLifetime;
        PollDocument(session, opening, pollApply: false, refreshInspector: false);
        var snapshot = RenderLookSnapshot.Read(document, _tree);
        if (snapshot is null || document.ObserveEvents() is not { } closing) return null;
        PollDocument(session, closing, pollApply: false, refreshInspector: false);
        return before.Token == ReadPersistence(session).State?.Token && lifetime == MeshDocumentLifetime &&
            snapshot.Targets.All(target => target.IsCurrent(_tree, true))
            ? new(before, snapshot, lifetime) : null;
    }

    internal void RequestRenderLook(Action<RenderLookReview?, string> onRead) => Enqueue(session =>
    {
        RenderLookReview? review = null;
        string reason = "The active camera and complete light roster could not be verified.";
        try { review = ReadRenderLook(session); }
        catch (Exception error) when (error is GameplayException or IOException) { reason = error.Message; }
        _post(() => onRead(review, review is null ? reason : ""));
    });

    internal void CompareRenderLooks(RenderLookReview review, RenderLookPreset a, RenderLookPreset b,
        ViewportObservation view, string pathA, string pathB, Action<RenderLookCapturedPair?, string> onDone) => Enqueue(session =>
    {
        RenderLookCapturedPair? pair = null;
        string notice = "The document, projection, or look targets changed. Refresh before comparing.";
        bool awaitingCapture = false;
        ApplyProjection? Projection() => _document?.ApplyStatus().Value?.Projection;
        try
        {
            var status = session.Control.Status();
            if (!status.SupportsRenderLookCapture) notice = "This Runtime does not support render look capture.";
            else if (view.Extent != RenderLookExtent.Default && !status.SupportsRenderLookCaptureExtent)
                notice = "Update the Runtime to compare at this bookmark size.";
            else if (session.Control.ViewportVisibility().Value is { Owner: ViewportOwner.None, Presented: true } &&
                review.Lifetime == MeshDocumentLifetime &&
                ReadPersistence(session).State?.Token == review.Document.Token &&
                a.Matches(review.Snapshot.Basis) && b.Matches(review.Snapshot.Basis) &&
                Projection() is { } projection && projection.Generation == status.SceneGeneration &&
                projection.Receipt.DocumentRevision == review.Document.Token.DocumentRevision)
            {
                var pose = view.Pose();
                var request = new RenderLookCaptureRequest(new(review.Document.Token, review.Snapshot.Basis),
                    projection.Receipt.Id, projection.Generation,
                    new(pose.WorldMatrix, pose.Lens.FovYRadians, pose.Lens.NearZ, pose.Lens.FarZ), a.Values, b.Values, pathA, pathB)
                    { Extent = view.Extent };
                awaitingCapture = true;
                var result = session.Control.CaptureRenderLook(request);
                awaitingCapture = false;
                if (result.Pair is { } captured && review.Lifetime == MeshDocumentLifetime &&
                    ReadPersistence(session).State?.Token == review.Document.Token && Projection() == projection &&
                    session.Control.Status().SceneGeneration == projection.Generation &&
                    view.Matches(captured.A.Data.View, captured.A.Data.Projection) &&
                    view.Matches(captured.B.Data.View, captured.B.Data.Projection))
                {
                    pair = captured;
                    notice = "";
                }
                else if (result.Error is { } error) notice = "Comparison refused. " + error;
            }
        }
        catch (Exception error) when (error is GameplayException or IOException)
        { notice = awaitingCapture ? "Capture outcome unknown. Verify the current projection before retrying." : error.Message; }
        _post(() => onDone(pair, notice));
    });

    internal void AdoptRenderLook(RenderLookReview review, RenderLookPreset preset, Func<bool> intent,
        Action<string> onDone) => Enqueue(session =>
    {
        string notice = "The document or targets changed. Refresh and review the look again.";
        bool Current() => !_stopping && intent() && review.Lifetime == MeshDocumentLifetime &&
            !_dragActive && !_gizmoActive && !_batchSettling && !_postProcessingWriting;
        if (Current() && preset.Matches(review.Snapshot.Basis) && (_history, _historyTarget) is ({ } history, { } target))
        {
            var prior = review.Snapshot.Targets.ToDictionary(row => row.Address, row => row.Value!.Value);
            if (preset.Values.Count == prior.Count && preset.Values.All(write => prior.ContainsKey(write.Address)))
            {
                var writes = preset.Values.Where(write => prior[write.Address] != write.Value)
                    .Select(write => new PropertyWrite(write.Address, prior[write.Address], write.Value)).ToArray();
                if (writes.Length != 0)
                {
                    string label = "Adopt " + preset.Name;
                    var edit = new BatchPropertyEdit(label, review.Snapshot.Targets, writes);
                    _renderLookHistory.Add(edit, review.Snapshot.Basis);
                    var result = SettlePropertyBatch(session, edit, true, review.Lifetime,
                        expectedRevision: review.Document.Token.DocumentRevision, sendGuard: Current, directEdit: true);
                    notice = result.Notice;
                    if (result.State == BatchReplayState.Committed)
                    {
                        history.Record(new EditTransaction(label, writes, [edit]), target.Committed([]));
                        history.Update();
                        PostHistory(review.Lifetime);
                        notice = ApplyVerifiedEdit(review.Lifetime, notice, publishStatus: false);
                        PostApplyState(review.Lifetime);
                        PollDocument(session);
                    }
                }
                else notice = "The saved look already matches this document.";
            }
        }
        _post(() => onDone(notice));
    });
    private DocumentToken? _bistroLocatorDocument;
    private long _bistroLocatorObservation;
    private long _hierarchyObservation;
    private ulong? _hierarchyStartupRevision;
    private long _hierarchyStartupLifetime;
    private IReadOnlyDictionary<EntityGuid, HierarchyLightKind?>? _hierarchyLightKinds;
    private ulong _hierarchyLightRevision;
    public long MeshDocumentLifetime => Interlocked.Read(ref _meshDocumentLifetime);
    public event Action<HierarchySnapshot>? HierarchyChanged;

    public bool RenderDocAttached => _renderDocAttached;
    private bool _renderDocCaptureQueued;

    internal Task<bool> WaitRenderDocReady() => DocumentWork(session =>
    {
        bool attached = session.Control.Status().RenderDocAttached;
        _renderDocAttached = attached;
        return attached;
    }, false);

    internal bool CaptureRenderDoc(string? outputPathPrefix, string? title, bool withOverlay,
        EditorCamera? restoreCamera,
        Action<RenderDocCaptureResult?, string?> completed)
    {
        lock (_lock)
        {
            if (_stopping || _renderDocCaptureQueued) return false;
            _renderDocCaptureQueued = true;
            _work.Enqueue(session =>
            {
                RenderDocCaptureResult? outcome = null;
                string? transportError = null;
                try
                {
                    if (restoreCamera is not null)
                    {
                        session.Control.SetViewportCamera(SceneReader.ToViewportCamera(restoreCamera.Pose()));
                        _confirmedEditorCamera = restoreCamera;
                        _navigationUncertain = false;
                        // Wait for one frame boundary so the Runtime renders with the restored camera before capture.
                        _ = session.Control.Status();
                    }
                    outcome = session.Control.CaptureRenderDoc(
                        new RenderDocCaptureRequest(outputPathPrefix, title, withOverlay));
                }
                catch (Exception e) when (e is GameplayException or IOException)
                {
                    transportError = e.Message;
                }
                finally
                {
                    lock (_lock) _renderDocCaptureQueued = false;
                }
                _post(() => completed(outcome, transportError));
            });
            Monitor.Pulse(_lock);
            return true;
        }
    }

    public void LoadAssets(Action<Outcome<IReadOnlyList<Atlantis.Gameplay.Assets.AssetSummary>, Atlantis.Gameplay.Assets.AssetError>> done) =>
        Enqueue(session => { var result = session.Assets.ListAssets(); _post(() => done(result)); });
    public void ReadProjectScan(AssetGuid? scanId,
        Action<Outcome<Atlantis.Gameplay.Assets.ProjectScan, Atlantis.Gameplay.Assets.ProjectScanError>> done) =>
        Enqueue(session =>
        {
            var result = scanId is AssetGuid id ? session.Assets.ProjectScanStatus(id) : session.Assets.ScanProject();
            _post(() => done(result));
        });
    public void LoadReferenceAssets(long request, long listRequest,
        Action<Outcome<IReadOnlyList<Atlantis.Gameplay.Assets.AssetSummary>, Atlantis.Gameplay.Assets.AssetError>> done) =>
        Enqueue(session =>
        {
            if (_referencePicker is not { } picker || picker.Target.Request != request ||
                !picker.BeginList(listRequest)) return;
            var result = session.Assets.ListAssets();
            picker.CompleteList(listRequest, result);
            _post(() => done(result));
        });
    private sealed record AssetDetailWork(AssetGuid Guid,
        Action<Outcome<Atlantis.Gameplay.Assets.AssetDetails, Atlantis.Gameplay.Assets.AssetError>> Done, AssetDetailIntent? Intent);
    private readonly Dictionary<object, AssetDetailWork> _assetDetailWork = new();

    public void ReadAsset(AssetGuid guid, Action<Outcome<Atlantis.Gameplay.Assets.AssetDetails, Atlantis.Gameplay.Assets.AssetError>> done,
        AssetDetailIntent? intent = null, object? surface = null)
    {
        var work = new AssetDetailWork(guid, done, intent);
        if (surface is null) { Enqueue(session => ReadAsset(session, work)); return; }
        lock (_lock)
        {
            bool queued = _assetDetailWork.ContainsKey(surface);
            _assetDetailWork[surface] = work;
            if (queued) return;
            Enqueue(session =>
            {
                AssetDetailWork current;
                lock (_lock)
                {
                    current = _assetDetailWork[surface];
                    _assetDetailWork.Remove(surface);
                }
                ReadAsset(session, current);
            });
        }
    }

    private void ReadAsset(RemoteSession session, AssetDetailWork work)
    {
        if (work.Intent is not null && !work.Intent.Current) return;
        var result = session.Assets.GetAsset(work.Guid);
        _post(() => { if (work.Intent is null || work.Intent.Current) work.Done(result); });
    }
    public void ReadAffectedMaterials(AssetDependentScan scan, Action<AssetDependentResult> done)
    {
        var matches = new List<AssetReferenceRow>();
        bool complete = scan.RosterComplete;
        int next = 0;
        Continue(ReadDetail);

        void Continue(Action<AssetSession> slice) => Enqueue(session =>
        {
            if (!scan.Intent.Current) return;
            try { slice(session.Assets); }
            catch (RemoteException error)
            {
                complete = false;
                Finish(error.Message);
                throw;
            }
        });

        void ReadDetail(AssetSession assets)
        {
            if (next == scan.Candidates.Count) { Finish(); return; }
            var material = scan.Candidates[next++];
            var result = assets.GetAsset(material.Guid);
            if (!result.IsOk || result.Value is not { } detail || !MaterialTextureReferences.MatchesDetail(material, detail))
                complete = false;
            else if (detail.Dependencies.Contains(scan.Texture))
            {
                Continue(assets => ReadSlots(assets, material, detail));
                return;
            }
            Continue(ReadDetail);
        }

        void ReadSlots(AssetSession assets, AssetSummary material, AssetDetails detail)
        {
            Outcome<MaterialRead, MaterialError> result;
            try { result = assets.MaterialReadWithCombinedMaps(material.Guid); }
            catch (RemoteException error)
            {
                matches.Add(new(material, null, error.Message));
                throw;
            }
            if (result.IsOk && result.Value is { } read && MaterialTextureReferences.ProvesSlots(detail, read, scan.Generation))
                matches.AddRange(MaterialTextureReferences.Slots(read.Recipe.Values)
                    .Where(value => value.Texture == scan.Texture).Select(value => new AssetReferenceRow(material, value.Slot)));
            else
            {
                complete = false;
                matches.Add(new(material, null, result.IsOk ? "Material and catalog evidence disagree." : result.Error.ToString()));
            }
            Continue(ReadDetail);
        }

        void Finish(string? diagnostic = null)
        {
            var result = new AssetDependentResult(matches.ToArray(), complete, diagnostic);
            _post(() => { if (scan.Intent.Current) done(result); });
        }
    }

    public void LocateAssetReference(AssetReferenceLocate locate, Action<MaterialRead?> done) => Enqueue(session =>
    {
        if (!locate.Intent.Current) return;
        var material = locate.Row.Material;
        try
        {
            var result = session.Assets.GetAsset(material.Guid);
            if (!locate.Intent.Current) return;
            if (result.IsOk && result.Value is { } detail && MaterialTextureReferences.MatchesDetail(material, detail) &&
                detail.Dependencies.Contains(locate.Texture))
            {
                Enqueue(current =>
                {
                    if (!locate.Intent.Current) return;
                    try
                    {
                        var recipe = current.Assets.MaterialReadWithCombinedMaps(material.Guid);
                        Finish(recipe.IsOk && recipe.Value is { } read && MaterialTextureReferences.ProvesSlots(detail, read, locate.Generation)
                            ? read : null);
                    }
                    catch (RemoteException) { Finish(null); throw; }
                });
                return;
            }
        }
        catch (RemoteException) { Finish(null); throw; }
        Finish(null);

        void Finish(MaterialRead? read) => _post(() => { if (locate.Intent.Current) done(read); });
    });

    public void RenameTexture(TextureRenameIntent intent, Atlantis.Gameplay.Assets.GenerationId generation, string label,
        Action<Outcome<Atlantis.Gameplay.Assets.RebuildJob, Atlantis.Gameplay.Assets.RenameTextureError>?, string?, TaskResult, RemoteError?> done) =>
        Enqueue(session =>
        {
            if (!intent.Intent.Current) { _post(() => done(null, "Rename canceled before sending.", TaskResult.NotSent, null)); return; }
            try
            {
                var result = session.Assets.RenameTexture(intent.Asset.Guid, generation, label);
                _post(() => done(result, null, TaskResult.Refused, null));
            }
            catch (RemoteException error) { _post(() => done(null, error.Message, TaskResult.Unknown, error.Error)); }
        });

    public void MoveTexture(TextureMoveIntent intent, Atlantis.Gameplay.Assets.GenerationId generation, string expectedPath, string destination,
        Action<Outcome<Atlantis.Gameplay.Assets.RebuildJob, Atlantis.Gameplay.Assets.MoveTextureError>?, string?, TaskResult, RemoteError?> done) =>
        Enqueue(session =>
        {
            if (!intent.Intent.Current) { _post(() => done(null, "Move canceled before sending.", TaskResult.NotSent, null)); return; }
            try
            {
                var result = session.Assets.MoveTexture(intent.Asset.Guid, generation, expectedPath, destination);
                _post(() => done(result, null, TaskResult.Refused, null));
            }
            catch (RemoteException error) { _post(() => done(null, error.Message, TaskResult.Unknown, error.Error)); }
        });

    public void CheckTextureRemoval(TextureRemovalIntent intent, GenerationId generation, TextureRemovalCheckId? id,
        Action<Outcome<TextureRemovalCheck, TextureRemovalError>?, string?> done) =>
        Enqueue(session =>
        {
            if (!intent.Intent.Current) { _post(() => done(null, null)); return; }
            try
            {
                var result = id is { } checkId ? session.Assets.TextureRemovalCheckStatus(checkId)
                    : session.Assets.CheckTextureRemoval(intent.Asset.Guid, generation);
                _post(() => done(result, null));
            }
            catch (RemoteException error) { _post(() => done(null, error.Message)); }
        });

    public void RemoveTexture(TextureRemovalIntent intent, TextureRemovalCheck check,
        Action<Outcome<RebuildJob, TextureRemovalError>?, string?, TaskResult, RemoteError?> done) =>
        Enqueue(session =>
        {
            if (!intent.Intent.Current) { _post(() => done(null, "Removal canceled before sending.", TaskResult.NotSent, null)); return; }
            try
            {
                var result = session.Assets.RemoveTexture(intent.Asset.Guid, check.ExpectedGeneration, check.Id);
                _post(() => done(result, null, TaskResult.Refused, null));
            }
            catch (RemoteException error) { _post(() => done(null, error.Message, TaskResult.Unknown, error.Error)); }
        });

    public void ReviewStaticGroup(StaticGroupReviewMode mode, AssetGuid target, StaticGroupIntent intent,
        Action<Outcome<StaticGroupReview, RebuildError>?, string?> done) =>
        Enqueue(session =>
        {
            if (mode != StaticGroupReviewMode.Cancel && !intent.Current) { _post(() => done(null, null)); return; }
            try
            {
                var result = session.Assets.StaticGroupReimportReview(mode, target);
                _post(() => done(result, null));
            }
            catch (RemoteException error) { _post(() => done(null, error.Message)); }
        });

    public void ConfirmStaticGroupReimport(StaticGroupReview review, StaticGroupIntent intent,
        Action<Outcome<RebuildJob, RebuildError>?, string?, TaskResult> done) =>
        Enqueue(session =>
        {
            if (!intent.Current) { _post(() => done(null, "Reimport canceled before sending.", TaskResult.NotSent)); return; }
            try
            {
                var result = session.Assets.CommitStaticGroupReimport(review.Id);
                _post(() => done(result, null, TaskResult.Refused));
            }
            catch (RemoteException error) { _post(() => done(null, error.Message, TaskResult.Unknown)); }
        });

    public void RebuildAsset(AssetGuid guid, Action<Outcome<Atlantis.Gameplay.Assets.RebuildJob, Atlantis.Gameplay.Assets.RebuildError>> done) =>
        Enqueue(session => { var result = session.Assets.Rebuild(guid); _post(() => done(result)); });
    public void QueryRebuild(Atlantis.Gameplay.Assets.RebuildId? id,
        Action<Outcome<Atlantis.Gameplay.Assets.RebuildStatus, Atlantis.Gameplay.Assets.RebuildError>> done) =>
        Enqueue(session => { var result = session.Assets.RebuildStatus(id); _post(() => done(result)); });

    public void ImportAsset(string name, Atlantis.Gameplay.Assets.ImportMode mode,
        Action<Outcome<Atlantis.Gameplay.Assets.ImportJob, Atlantis.Gameplay.Assets.ImportError>> done) =>
        Enqueue(session => { var result = session.Assets.ImportAsset(name, mode); _post(() => done(result)); });
    public void QueryImport(Atlantis.Gameplay.Assets.ImportId? id,
        Action<Outcome<Atlantis.Gameplay.Assets.ImportStatus, Atlantis.Gameplay.Assets.ImportError>> done) =>
        Enqueue(session => { var result = session.Assets.ImportStatus(id); _post(() => done(result)); });

    public void ReadMaterial(AssetGuid guid, Action<Outcome<Atlantis.Gameplay.Assets.MaterialRead, Atlantis.Gameplay.Assets.MaterialError>, bool, bool, bool, bool> done) =>
        Enqueue(session =>
        {
            var result = session.Assets.MaterialReadWithCombinedMaps(guid);
            bool combined = result.IsOk || result.Error != Atlantis.Gameplay.Assets.MaterialError.Unsupported;
            if (combined)
            {
                _post(() => done(result, false, true, true, true));
                return;
            }
            result = session.Assets.MaterialReadWithOcclusion(guid);
            bool occlusion = result.IsOk || result.Error != Atlantis.Gameplay.Assets.MaterialError.Unsupported;
            if (!occlusion) result = session.Assets.MaterialReadWithMetallicRoughness(guid);
            bool packed = result.IsOk || result.Error != Atlantis.Gameplay.Assets.MaterialError.Unsupported;
            if (!packed) result = session.Assets.MaterialReadWithMaps(guid);
            bool basic = !result.IsOk && result.Error == Atlantis.Gameplay.Assets.MaterialError.Unsupported;
            if (basic) result = session.Assets.MaterialRead(guid);
            _post(() => done(result, basic, packed, occlusion, false));
        });

    internal void SaveMaterial(Atlantis.Gameplay.Assets.MaterialSave request, bool withMaps, bool withMetallicRoughness, bool withOcclusion, bool withCombinedMaps,
        Action<Outcome<Atlantis.Gameplay.Assets.MaterialJob, Atlantis.Gameplay.Assets.MaterialError>> done,
        LocatedMaterialBinding? binding = null, Action? expired = null) =>
        Enqueue(session =>
        {
            if (binding is not null && (request.Target.Material != binding.Hit.Material ||
                !RecheckMaterialBinding(session, binding)))
            { if (expired is not null) _post(expired); return; }
            var result = withCombinedMaps ? session.Assets.MaterialSaveWithCombinedMaps(request) :
                withOcclusion ? session.Assets.MaterialSaveWithOcclusion(request) :
                withMetallicRoughness ? session.Assets.MaterialSaveWithMetallicRoughness(request) :
                withMaps ? session.Assets.MaterialSaveWithMaps(request) : session.Assets.MaterialSave(request);
            _post(() => done(result));
        });

    internal void ImportTexture(string name, Atlantis.Gameplay.Assets.ImportMode mode, TextureImportKind kind,
        Action<Outcome<Atlantis.Gameplay.Assets.TextureImportJob, Atlantis.Gameplay.Assets.ImportError>> done) =>
        Enqueue(session =>
        {
            var result = kind switch
            {
                TextureImportKind.Occlusion => session.Assets.OcclusionImport(name, mode),
                TextureImportKind.MetallicRoughness => session.Assets.MetallicRoughnessImport(name, mode),
                TextureImportKind.Normal => session.Assets.NormalMapImport(name, mode),
                _ => session.Assets.TextureImport(name, mode)
            };
            _post(() => done(result));
        });

    internal void QueryTexture(Atlantis.Gameplay.Assets.TextureImportId? id, TextureImportKind kind,
        Action<Outcome<Atlantis.Gameplay.Assets.TextureImportStatus, Atlantis.Gameplay.Assets.ImportError>> done) =>
        Enqueue(session =>
        {
            var result = kind switch
            {
                TextureImportKind.Occlusion => session.Assets.OcclusionImportStatus(id),
                TextureImportKind.MetallicRoughness => session.Assets.MetallicRoughnessImportStatus(id),
                TextureImportKind.Normal => session.Assets.NormalMapImportStatus(id),
                _ => session.Assets.TextureImportStatus(id)
            };
            _post(() => done(result));
        });

    public void QueryMaterial(Atlantis.Gameplay.Assets.MaterialJobId? id,
        Action<Outcome<Atlantis.Gameplay.Assets.MaterialStatus, Atlantis.Gameplay.Assets.MaterialError>> done) =>
        Enqueue(session => { var result = session.Assets.MaterialStatus(id); _post(() => done(result)); });

    private bool MaterialViewCurrentLocked(long lifetime, long camera, ulong extent) =>
        !_stopping && lifetime == MeshDocumentLifetime && camera == _cameraIntent && extent == _viewportExtentRevision &&
        !_navigationUncertain && !_visibilityUnknown && !_dragActive && !_gizmoActive && _queuedGizmoBegins == 0 &&
        _requestedGroup is null && !_groupSettling && _alignment is null && _placementOverlay is null;

    private bool MaterialBindingCurrentLocked(LocatedMaterialBinding binding) =>
        MaterialViewCurrentLocked(binding.Lifetime, binding.Camera, binding.Extent) &&
        _bistroLocatorObservation == binding.Observation &&
        (_hostedVisibility is null ||
         (_hostedVisibility.Owner == ViewportOwner.None && _hostedVisibility.Stamp == binding.Request.Viewport));

    internal bool MaterialBindingCurrent(LocatedMaterialBinding binding)
    {
        lock (_lock) return MaterialBindingCurrentLocked(binding);
    }

    internal void LocateMaterialBinding(Ray ray, float clipNear, float clipFar, ulong selection, long camera,
        Action<LocatedMaterialBinding?, string?> completed)
    {
        long lifetime = MeshDocumentLifetime;
        ulong extent;
        lock (_lock) extent = _viewportExtentRevision;
        Enqueue(session =>
        {
            void Refuse(string reason) => _post(() => completed(null, reason));
            bool Current()
            {
                lock (_lock) return MaterialViewCurrentLocked(lifetime, camera, extent) &&
                    _requestedSelectionGeneration == selection;
            }
            if (!Current() || ReadAlignmentStamp(session) is not { } stamp ||
                _document is not RemoteAuthoringDocument document)
            { Refuse("Apply the current editable document and let the viewport settle before locating a material."); return; }

            var visibility = session.Control.ViewportVisibility().Value;
            if (visibility is not { Presented: true, Owner: ViewportOwner.None } ||
                visibility.Stamp.SceneGeneration != stamp.Generation)
            { Refuse("Restore viewport visibility and wait for its presentation before locating a material."); return; }
            var request = new MaterialBindingPickRequest(ray, clipNear, clipFar, stamp.Generation, visibility.Stamp);
            var outcome = session.Control.PickMaterialBinding(request);
            if (outcome.Value is not { } hit)
            { Refuse("Material location refused: " + outcome.Error + "."); return; }
            var material = SceneSchema.AddressOf(document.Schema, hit.Entity, "Renderable", "materialAsset");
            var mesh = SceneSchema.AddressOf(document.Schema, hit.Entity, "Renderable", "meshAsset");
            if (material is not SceneAddress field || mesh is not SceneAddress meshField ||
                document.GetProperties([meshField, field]) is not [PropertyValue actualMesh, PropertyValue actualMaterial] ||
                actualMesh != PropertyValue.FromAsset(hit.Mesh) || actualMaterial != PropertyValue.FromAsset(hit.Material))
            { Refuse("The Runtime material and the authoring binding disagree. Refresh and pick again."); return; }

            var asset = session.Assets.GetAsset(hit.Material);
            if (!asset.IsOk || asset.Value is not { Type: AssetType.Material } details || details.Guid != hit.Material)
            { Refuse("The material could not be verified in the active catalog."); return; }

            const int nodeLimit = 8192;
            var uses = new List<string>();
            bool complete = _tree.OrderSynchronized && _tree.Order.Count == _tree.Count && _tree.Count <= nodeLimit;
            var candidates = _tree.Order.Take(nodeLimit).Where(node => node != hit.Entity &&
                _tree.ComponentsOf(node).Contains(field.Component));
            foreach (var chunk in candidates.Chunk(64))
            {
                var addresses = chunk.Select(node => new SceneAddress(node, field.Component, field.Field)).ToArray();
                var values = document.GetProperties(addresses);
                if (values.Count != addresses.Length) { complete = false; continue; }
                for (int i = 0; i < chunk.Length; ++i)
                {
                    if (values[i] is null) complete = false;
                    else if (values[i] == actualMaterial) uses.Add(_tree.Label(chunk[i], document.Schema) + " · " + chunk[i]);
                }
            }
            if (ReadAlignmentStamp(session) != stamp || !Current() ||
                _tree.IncarnationOf(hit.Entity) is not { } nodeId ||
                _tree.ComponentIncarnationOf(field) is not { } componentId)
            { Refuse("The material location expired. Pick the surface again."); return; }

            ObserveBistroLocatorDocument(stamp.Document);
            var target = new BatchPropertyTarget(field, actualMaterial, nodeId, componentId, _tree.PropertyStamp(field));
            var result = new LocatedMaterialBinding(request, hit, session.Scene, stamp.Document, stamp.Apply, lifetime, camera,
                extent, _bistroLocatorObservation, target, details.DisplayName ?? details.Source, uses.AsReadOnly(), complete);
            _post(() =>
            {
                if (!Current() || !MaterialBindingCurrent(result)) completed(null, "The material location expired. Pick again.");
                else completed(result, null);
            });
        });
    }

    private bool RecheckMaterialBinding(RemoteSession session, LocatedMaterialBinding binding)
    {
        if (!MaterialBindingCurrent(binding) || ReadAlignmentStamp(session) is not { } stamp ||
            stamp.Document != binding.Document || stamp.Apply != binding.Apply ||
            !binding.Target.IsCurrent(_tree, checkStamp: true) ||
            session.Control.PickMaterialBinding(binding.Request).Value is not { } hit ||
            hit.Entity != binding.Hit.Entity || hit.Mesh != binding.Hit.Mesh || hit.Material != binding.Hit.Material ||
            _document?.GetProperty(binding.Target.Address) != PropertyValue.FromAsset(hit.Material)) return false;
        return ReadAlignmentStamp(session) == stamp && MaterialBindingCurrent(binding) &&
            binding.Target.IsCurrent(_tree, checkStamp: true);
    }

    internal void CaptureGlassAtBookmark(ViewportObservation view, uint x, uint y, long camera,
        DocumentToken expectedDocument, ulong generation, string normalPath, string alphaPath,
        Action<GlassDiagnosticPair?, string?, string> completed)
    {
        const string expired = "The glass location expired. Return to the bookmark and pick again.";
        long lifetime = MeshDocumentLifetime;
        ulong extent;
        lock (_lock) extent = _viewportExtentRevision;
        Enqueue(session =>
        {
            long checkedObservation = -1;
            string? name = null;
            GlassDiagnosticPair? pair = null;
            string message = expired;
            bool Current()
            {
                lock (_lock) return MaterialViewCurrentLocked(lifetime, camera, extent) && _pendingCamera is null &&
                    _viewportExtent == ((int)view.Extent.Width, (int)view.Extent.Height) &&
                    NavigationGeneration == generation;
            }
            void Verify()
            {
                if (!Current() || _document is not RemoteAuthoringDocument document ||
                    ReadAlignmentStamp(session) is not { } stamp || stamp.Document != expectedDocument ||
                    stamp.Generation != generation) return;
                if (!session.Control.Status().SupportsGlassDiagnosticCapture)
                { message = "Update the Runtime to use Locate Glass."; return; }
                var visibility = session.Control.ViewportVisibility().Value;
                if (visibility is not { Presented: true, Owner: ViewportOwner.None } ||
                    visibility.Stamp.SceneGeneration != generation)
                { message = "Restore viewport visibility and wait for the view to settle."; return; }
                var pose = view.Pose();
                var basis = new GlassObservation(stamp.Document, stamp.Apply, generation,
                    new ViewportCamera(pose.WorldMatrix, pose.Lens.FovYRadians, pose.Lens.NearZ, pose.Lens.FarZ),
                    view.Extent, x, y, visibility.Stamp);
                if (!Current()) return;
                var pick = session.Control.PickGlassMaterialBinding(basis);
                if (pick.Value is not { } hit)
                { message = $"Glass location refused ({pick.Error}). Adjust the viewpoint or pick another part of the pane."; return; }
                var field = SceneSchema.AddressOf(document.Schema, hit.Target.Entity, "Renderable", "materialAsset");
                var mesh = SceneSchema.AddressOf(document.Schema, hit.Target.Entity, "Renderable", "meshAsset");
                if (field is not SceneAddress fieldAddress || mesh is not SceneAddress meshAddress ||
                    _tree.IncarnationOf(hit.Target.Entity) is not { } node ||
                    _tree.ComponentIncarnationOf(fieldAddress) is not { } component) return;
                var target = new BatchPropertyTarget(fieldAddress, PropertyValue.FromAsset(hit.Target.Material),
                    node, component, _tree.PropertyStamp(fieldAddress));
                bool Recheck() => ReadAlignmentStamp(session) == stamp && Current() &&
                    target.IsCurrent(_tree, checkStamp: true) &&
                    document.GetProperties([meshAddress, fieldAddress]) is [PropertyValue currentMesh, PropertyValue currentMaterial] &&
                    currentMesh == PropertyValue.FromAsset(hit.Target.Mesh) &&
                    currentMaterial == PropertyValue.FromAsset(hit.Target.Material) &&
                    session.Control.ViewportVisibility().Value is { Presented: true, Owner: ViewportOwner.None } currentVisibility &&
                    currentVisibility.Stamp == visibility.Stamp;
                if (!Recheck()) return;
                name = _tree.Label(hit.Target.Entity, document.Schema);
                var captured = session.Control.CaptureGlassDiagnostic(new(basis, hit.Target, normalPath, alphaPath));
                if (captured.Pair is not { } result)
                { message = $"Glass capture refused ({captured.Error}). Return to the bookmark and pick again."; return; }
                if (!view.Matches(result.Normal.Data.View, result.Normal.Data.Projection) ||
                    !view.Matches(result.BlendAlpha.Data.View, result.BlendAlpha.Data.Projection) || !Recheck()) return;

                ObserveBistroLocatorDocument(stamp.Document);
                checkedObservation = _bistroLocatorObservation;
                pair = result;
                message = "Glass diagnostic captured.";
            }

            try { Verify(); }
            catch (Exception error) when (error is GameplayException or IOException) { message = error.Message; }
            _post(() =>
            {
                bool current;
                lock (_lock)
                    current = Current() && checkedObservation == _bistroLocatorObservation &&
                        _hostedVisibility is { Owner: ViewportOwner.None } hosted && hosted.Stamp == pair?.Observation.Viewport;
                completed(current ? pair : null, name, !current && pair is not null ? expired : message);
            });
        });
    }

    internal void CaptureMaterialDiagnostic(LocatedMaterialBinding binding, ViewportObservation view, string normalPath,
        string colorPath, Action<MaterialDiagnosticPair?, string> completed) =>
        CaptureLocatedDiagnostic(binding, view, status => status.SupportsMaterialDiagnosticCapture,
            "Update the Runtime to compare material base color.",
            (session, camera, target) =>
            {
                var request = new MaterialDiagnosticRequest(binding.Document, binding.Apply, binding.Request.SceneGeneration,
                    camera, view.Extent, target, normalPath, colorPath, binding.Request.Viewport);
                var captured = session.Control.CaptureMaterialDiagnostic(request);
                return (captured.Pair is { } pair &&
                    view.Matches(pair.Normal.Data.View, pair.Normal.Data.Projection) &&
                    view.Matches(pair.BaseColor.Data.View, pair.BaseColor.Data.Projection) ? pair : null, captured.Error);
            }, completed);

    internal void CaptureNormalRoughnessDiagnostic(LocatedMaterialBinding binding, ViewportObservation view,
        string shadedPath, string normalPath, string roughnessPath, Action<NormalRoughnessDiagnosticTriplet?, string> completed) =>
        CaptureLocatedDiagnostic(binding, view, status => status.SupportsNormalRoughnessDiagnosticCapture,
            "Update the Runtime to compare shading normal and roughness.",
            (session, camera, target) =>
            {
                var request = new NormalRoughnessDiagnosticRequest(binding.Document, binding.Apply, binding.Request.SceneGeneration,
                    camera, view.Extent, target, shadedPath, normalPath, roughnessPath, binding.Request.Viewport);
                var captured = session.Control.CaptureNormalRoughnessDiagnostic(request);
                return (captured.Triplet is { } set &&
                    view.Matches(set.Shaded.Data.View, set.Shaded.Data.Projection) &&
                    view.Matches(set.ShadingNormal.Data.View, set.ShadingNormal.Data.Projection) &&
                    view.Matches(set.Roughness.Data.View, set.Roughness.Data.Projection) ? set : null, captured.Error);
            }, completed);

    internal void CaptureMetallicEnvironmentDiagnostic(LocatedMaterialBinding binding, ViewportObservation view,
        string normalPath, string controlPath, string metallicPath, Action<MetallicEnvironmentDiagnosticTriplet?, string> completed) =>
        CaptureLocatedDiagnostic(binding, view, status => status.SupportsMetallicEnvironmentDiagnosticCapture,
            "Update the Runtime to compare metallic and environment specular.",
            (session, camera, target) =>
            {
                var request = new MetallicEnvironmentDiagnosticRequest(binding.Document, binding.Apply, binding.Request.SceneGeneration,
                    camera, view.Extent, target, normalPath, controlPath, metallicPath, binding.Request.Viewport);
                var captured = session.Control.CaptureMetallicEnvironmentDiagnostic(request);
                return (captured.Triplet is { } set &&
                    view.Matches(set.Normal.Data.View, set.Normal.Data.Projection) &&
                    view.Matches(set.WithoutTargetEnvironmentSpecular.Data.View, set.WithoutTargetEnvironmentSpecular.Data.Projection) &&
                    view.Matches(set.Metallic.Data.View, set.Metallic.Data.Projection) ? set : null, captured.Error);
            }, completed);

    private void CaptureLocatedDiagnostic<T>(LocatedMaterialBinding binding, ViewportObservation view,
        Func<RuntimeStatus, bool> supported, string upgrade,
        Func<RemoteSession, ViewportCamera, MaterialDiagnosticTarget, (T? Result, RenderLookCaptureError? Error)> capture,
        Action<T?, string> completed) where T : class => Enqueue(session =>
    {
        T? result = null;
        string message = "The binding or projection changed. Return to the bookmark and pick again.";
        try
        {
            var status = session.Control.Status();
            if (!supported(status)) message = upgrade;
            else if (!status.Paused && RecheckMaterialBinding(session, binding))
            {
                var pose = view.Pose();
                var camera = new ViewportCamera(pose.WorldMatrix, pose.Lens.FovYRadians, pose.Lens.NearZ, pose.Lens.FarZ);
                var target = new MaterialDiagnosticTarget(binding.Hit.Entity, binding.Hit.Mesh, binding.Hit.Material);
                var captured = capture(session, camera, target);
                if (captured.Result is { } value && RecheckMaterialBinding(session, binding)) result = value;
                else if (captured.Error is { } error) message = "Material diagnostic refused. " + error;
            }
        }
        catch (Exception error) when (error is GameplayException or IOException) { message = error.Message; }
        _post(() =>
        {
            bool current = MaterialBindingCurrent(binding) && NavigationGeneration == binding.Request.SceneGeneration;
            completed(current ? result : null, message);
        });
    });

    internal void RecheckMaterialBinding(LocatedMaterialBinding binding, Action<bool> completed) => Enqueue(session =>
    {
        bool current = RecheckMaterialBinding(session, binding);
        _post(() => completed(current && MaterialBindingCurrent(binding)));
    });

    internal void ReplaceLocatedMaterial(LocatedMaterialBinding binding, AssetGuid replacement, ulong selection,
        Action<string> completed) => Enqueue(session =>
    {
        const string expired = "The material binding changed. Locate it again before replacing.";
        void Report(string message) => _post(() => completed(message));
        if (replacement.IsNil || replacement == binding.Hit.Material)
        { Report("Choose the verified published copy."); return; }
        var candidate = session.Assets.GetAsset(replacement);
        if (!candidate.IsOk || candidate.Value is not { Type: AssetType.Material } details || details.Guid != replacement)
        { Report("The copy is unavailable in the active catalog. Activate it explicitly."); return; }
        var recipe = session.Assets.MaterialReadWithCombinedMaps(replacement);
        if (!recipe.IsOk || recipe.Value.Material != replacement)
        { Report("The destination is not a supported opaque material in the active catalog."); return; }
        if (!RecheckMaterialBinding(session, binding))
        { Report(expired); return; }

        var write = new PropertyWrite(binding.Target.Address, PropertyValue.FromAsset(binding.Hit.Material), PropertyValue.FromAsset(replacement));
        var edit = new BatchPropertyEdit("Replace material binding", [binding.Target], [write]);
        var settled = SettlePropertyBatch(session, edit, true, binding.Lifetime, selection,
            expectedRevision: binding.Document.DocumentRevision,
            sendGuard: () => MaterialBindingCurrentLocked(binding) && binding.Target.IsCurrent(_tree, checkStamp: true),
            uncertaintyDetail: $" Intended {binding.Hit.Entity}: {binding.Hit.Material} to {replacement}.");
        string notice = settled.Notice;
        if (settled.State == BatchReplayState.Committed && binding.Lifetime == MeshDocumentLifetime &&
            _history is { } history && _historyTarget is { } historyTarget)
        {
            history.Record(new EditTransaction(edit.Field, [write], new EditEntry[] { edit }),
                historyTarget.Committed(Array.Empty<CommandFailure>()));
            history.Update();
            PostHistory(binding.Lifetime);
            notice = ApplyVerifiedEdit(binding.Lifetime, notice, publishStatus: false);
        }
        else PostHistory(binding.Lifetime);
        Report(notice);
        PostApplyState(binding.Lifetime);
        PollDocument(session, pollApply: false, refreshInspector: false);
        PostInspector();
    });

    private bool PlacementViewCurrent(PlacementRay sample) =>
        !_stopping && !_navigationUncertain && _cameraIntent == sample.CameraIntent &&
        _viewportExtent == (sample.Width, sample.Height) && sample.VisibilityIntent == _visibilityIntent &&
        !_visibilityUnknown && !_gizmoActive && _groupGrab is null;

    private bool ProjectionAvailable(ApplySnapshot? snapshot) =>
        snapshot is { CurrentDocumentRevision: not null } && snapshot.Request?.State != ApplyState.Pending &&
        _apply?.Status is not (ApplyStatus.Applying or ApplyStatus.PendingPaused or ApplyStatus.Unknown);

    private bool PlacementRevisionCurrent(RemoteAuthoringDocument document, ulong revision)
    {
        var result = document.ApplyStatus();
        return result.IsOk && ProjectionAvailable(result.Value) && result.Value?.CurrentDocumentRevision == revision;
    }

    public void PreviewMeshPlacement(MeshPlacementGesture gesture, PlacementRay sample,
        Action<MeshPlacementHit?, string?> completion) => Enqueue(session =>
    {
        void Reject(string? reason)
        {
            _post(() => completion(null, reason));
            if (_placementOverlay is { } old && ReferenceEquals(old.Hit.Gesture, gesture))
            {
                _placementOverlay = null;
                SendOverlay(session);
            }
        }
        bool Current()
        {
            lock (_lock) return gesture.Drag.Lifetime == MeshDocumentLifetime &&
                PlacementViewCurrent(sample) && gesture.IsHover(sample);
        }
        if (!Current()) { Reject(null); return; }
        if (_document is not RemoteAuthoringDocument document || _taskDocument?.Provenance != Provenance.HandAuthored)
        { Reject("Open a hand-authored scene."); return; }
        var status = document.ApplyStatus();
        if (!status.IsOk || !ProjectionAvailable(status.Value) || status.Value?.CurrentDocumentRevision is not ulong revision)
        { Reject("Wait for the Runtime projection to settle."); return; }
        if (document.ObserveEvents() is not { } events)
        { Reject("The document could not be verified."); return; }
        PollDocument(session, events, pollApply: false, refreshInspector: false, refreshOverlay: false, refreshHierarchy: false);
        if (!Current()) { Reject(null); return; }
        ulong generation = session.Control.Status().SceneGeneration;
        var hit = ViewportRaycast(session, new Ray(sample.Ray.Origin, sample.Ray.Direction));
        if (session.Control.Status().SceneGeneration != generation || !PlacementRevisionCurrent(document, revision))
        { Reject("The surface changed. Move to preview again."); return; }
        if (hit.Error is { } error) { Reject("Placement ray: " + error); return; }
        if (hit.Hit is not { } surface || ViewportMeshPlacement.HitPosition(sample, surface) is not Vector3 point)
        { Reject("No mesh surface here."); return; }
        if (_tree.IncarnationOf(surface.Entity) is not { } identity || !Current())
        { Reject("The surface is no longer current."); return; }

        var candidate = new MeshPlacementHit(gesture, sample, surface.Entity, identity, surface.Distance, point, revision, generation);
        _placementOverlay = (candidate, completion);
        if (!ReferenceEquals(SendOverlay(session), candidate))
        {
            if (_placementOverlay?.Hit == candidate) _placementOverlay = null;
            Reject(Current() ? "Placement marker unavailable." : null);
            return;
        }
        _post(() => completion(Current() ? candidate : null, null));
    });

    public void ClearMeshPlacement(MeshPlacementGesture gesture) => Enqueue(session =>
    {
        if (_placementOverlay is not { } active || !ReferenceEquals(active.Hit.Gesture, gesture) ||
            gesture.IsHover(active.Hit.Sample)) return;
        _placementOverlay = null;
        SendOverlay(session);
    });

    public void DropAsset(AssetDragIntent drag, AssetDropField? target,
        Action<EntityGuid?, bool, string, bool> settled, MeshPlacementHit? placement = null) => Enqueue(session =>
    {
        long lifetime = drag.Lifetime;
        bool SameDocument() => lifetime == MeshDocumentLifetime;
        bool Ready() => !_stopping && SameDocument() && !_gizmoActive && _gizmo?.Dragging != true &&
            (target is null || target.IsCurrent(_tree, _requestedSelectionGeneration, lifetime)) &&
            (placement is null || PlacementViewCurrent(placement.Sample) &&
                placement.Gesture.IsReleased(placement.Sample) &&
                ReferenceEquals(placement.SurfaceIdentity, _tree.IncarnationOf(placement.Surface)));
        void Report(EntityGuid? created, bool edited, string text, bool finished = true) =>
            _post(() => { if (SameDocument()) settled(created, edited, text, finished); });
        if (_document is not RemoteAuthoringDocument document || _apply is not { } apply)
        {
            Report(null, false, "Drop refused: no authoring document.");
            return;
        }

        bool Observe(bool refresh = false)
        {
            if (!SameDocument() || document.ObserveEvents() is not { } events) return false;
            PollDocument(session, events, pollApply: false, refreshInspector: refresh,
                refreshOverlay: refresh, refreshHierarchy: refresh);
            return SameDocument();
        }

        void RefuseTarget(string reason)
        {
            Report(null, false, "Drop refused: " + reason);
            // The guard consumed events without refreshing the view. Publish
            // the current field so the next gesture can bind a fresh target.
            if (target is not null) PostInspector();
        }

        EntityGuid? node = target is null ? new EntityGuid(Guid.NewGuid()) : null;
        object subject = placement is not null ? $"{node!.Value} (mesh {drag.Asset.Guid})" :
            (object?)target?.Field.Address ?? node!.Value;
        bool sent = false, committed = false, recorded = false;
        void Unverified(bool disconnected = false)
        {
            // Outcome reporting must not depend on an overlay refresh on
            // the connection that just lost the transaction reply.
            Report(null, false, committed
                ? $"Drop committed for {subject}. History unavailable; inspect and Apply the current document explicitly."
                : $"Drop outcome unknown for {subject}. Confirm the previous request ended and inspect the document before retrying.");
            if (SameDocument())
            {
                apply.RequireExplicitApply("asset drop could not be verified");
                if (committed) _history?.DiscardRedo();
                PostHistory(lifetime);
                PostApplyState(lifetime, refreshOverlay: !disconnected);
            }
        }

        try
        {
            var result = session.Assets.GetAsset(drag.Asset.Guid);
            if (!result.IsOk || result.Value is not { } details || details.Guid != drag.Asset.Guid ||
                details.Type != drag.Asset.Type || (target is null ? details.Type != AssetType.Mesh : !target.Accepts(details.Type)))
            {
                Report(null, false, "Drop refused: the asset is unavailable or has the wrong type.");
                return;
            }

            if (!Observe() || !Ready())
            {
                RefuseTarget("the document or displayed target changed.");
                return;
            }

            EditPlan plan;
            if (target is not null && _inspector is { } inspector)
            {
                inspector.Refresh(target.Field.Address.Node);
                var field = AssetReferencePicker.CurrentField(inspector, target.Field);
                if (field is null)
                {
                    RefuseTarget("the reference field changed or cannot be read.");
                    return;
                }
                plan = inspector.Commit(field.Path, drag.Asset.Guid.ToString());
            }
            else if (node is EntityGuid add && document.Info()?.Provenance == Provenance.HandAuthored)
                plan = HierarchyCommands.AddMesh(document.Schema, (ulong)_tree.Count, add, drag.Asset.Guid, placement?.Position);
            else
            {
                Report(null, false, "Drop refused: open a compatible authoring document.");
                return;
            }

            if (placement is { } release)
            {
                bool SameProjection() => session.Control.Status().SceneGeneration == release.SceneGeneration;
                if (!PlacementRevisionCurrent(document, release.DocumentRevision) || !SameProjection())
                { RefuseTarget("the placement projection changed."); return; }
                var ray = release.Sample.Ray;
                var fresh = ViewportRaycast(session, new Ray(ray.Origin, ray.Direction)).Hit;
                if (fresh is null || fresh.Entity != release.Surface || fresh.Distance != release.Distance ||
                    !SameProjection() || !Observe() || !PlacementRevisionCurrent(document, release.DocumentRevision))
                { RefuseTarget("the placement surface changed."); return; }
            }

            if (plan.Refusal is "unchanged")
            {
                Report(null, false, "The reference is unchanged.");
                return;
            }
            if (plan.Refusal is { } refusal) { Report(null, false, "Drop refused: " + refusal); return; }
            var parameters = RemoteAuthoringDocument.EncodeTransaction(plan.Commands);
            if (!Observe() || !Ready() ||
                (target is null && plan.Commands.FirstOrDefault() is CreateNode create && create.Position != (ulong)_tree.Count))
            {
                RefuseTarget("the document or displayed target changed.");
                return;
            }

            // The chooser uses the same edit plan, but drop must verify the
            // transaction before it can request a Runtime reload.
            ulong? request;
            lock (_lock)
                request = Ready() ? drag.Send(() =>
                {
                    sent = true;
                    return session.Send("authoring.submitTransaction", parameters);
                }) : null;
            if (request is null) { RefuseTarget("the drop expired before sending."); return; }

            var ticket = RemoteAuthoringDocument.ReadSentTransaction(session, request.Value);
            var failures = document.DrainFailures().Where(failure => ticket.Contains(failure.Ticket)).ToArray();
            if (ticket.Count != (ulong)plan.Commands.Count ||
                ticket.First.Value > ulong.MaxValue - (ticket.Count - 1))
            {
                Unverified();
                return;
            }
            if (failures.Length != 0) { Report(null, false, "Drop refused: " + failures[0].Error); return; }
            committed = true;

            if (!Observe()) { Unverified(); return; }
            EditTransaction? historyEdit = null;
            if (target is not null && plan.Commands is [SetProperty write] &&
                target.Identity.IsCurrent(_tree, checkStamp: false))
            {
                var stamp = _tree.PropertyStamp(write.Address);
                if (document.GetProperties(new[] {write.Address}) is [PropertyValue actual] &&
                    actual.Equals(write.Value) && Observe() && ReferenceEquals(stamp, _tree.PropertyStamp(write.Address)) &&
                    target.Identity.IsCurrent(_tree, checkStamp: false))
                    historyEdit = new EditTransaction(plan.Label,
                        new[] { new PropertyWrite(write.Address, target.Field.Before, write.Value) });
            }
            else if (node is EntityGuid created && _tree.IncarnationOf(created) is { } identity)
            {
                var state = new DocumentView(document, _tree).ReadNode(created);
                if (Observe() && ReferenceEquals(identity, _tree.IncarnationOf(created)))
                    historyEdit = HierarchyCommands.AddedMeshHistory(document.Schema, state, drag.Asset.Guid, placement?.Position);
            }

            if (historyEdit is null || _history is not { } history || _historyTarget is not { } historyTarget)
            {
                Unverified();
                return;
            }

            history.Record(historyEdit, historyTarget.Committed(failures));
            history.Update();
            recorded = true;
            PostHistory(lifetime);
            // Refresh can fail independently; publish the verified outcome first.
            string notice = node is EntityGuid added ? $"Added {added}." : "Assigned " + target!.Field.Label + ".";
            Report(null, false, notice, finished: false);
            try
            {
                try
                {
                    if (!Observe(refresh: true))
                    {
                        if (SameDocument())
                        {
                            apply.RequireExplicitApply("document unavailable after asset drop");
                            PostApplyState(lifetime, refreshOverlay: false);
                        }
                        return;
                    }
                    PostInspector();
                }
                catch (Exception error) when (error is GameplayException or IOException)
                {
                    if (SameDocument())
                    {
                        apply.RequireExplicitApply("document refresh failed after asset drop");
                        PostApplyState(lifetime, refreshOverlay: false);
                    }
                    throw;
                }

                if (!SameDocument()) return;
                try
                {
                    apply.AfterLocalEdit(true);
                }
                catch (Exception error) when (error is GameplayException or IOException)
                {
                    apply.LostApplyAcceptance();
                    PostApplyState(lifetime, refreshOverlay: false);
                    throw;
                }
                // This can also refresh the overlay. Failure there must not
                // reclassify an already accepted Apply receipt.
                PostApplyState(lifetime);
            }
            finally { Report(node, true, notice); }
        }
        catch (Exception error) when (error is GameplayException or IOException)
        {
            if (sent && !recorded) Unverified(disconnected: true);
            else if (!sent) Report(null, false, "Drop refused before sending: " + error.Message);
            throw;
        }
    });

}

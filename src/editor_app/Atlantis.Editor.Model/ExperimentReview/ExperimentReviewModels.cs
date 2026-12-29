using System.Collections.Generic;
using Atlantis.Experiment.Authoring;

namespace Atlantis.Editor.Model.ExperimentReview;

// Immutable candidate queue projection combining persisted manifest with live active-version staleness (Spec 0349 R2).
public sealed record ExperimentCandidateView(
    CandidateManifest Manifest,
    bool IsStale,
    bool CanAccept);

public sealed record ExperimentEntityOverlayMarker(
    string EntityGuid,
    int NodeId,
    string Label,
    string ProtectionMode,
    bool IsChanged,
    float WorldX,
    float WorldY,
    float WorldZ,
    float? GhostWorldX,
    float? GhostWorldY,
    float? GhostWorldZ,
    IReadOnlyList<string> Locks,
    IReadOnlyList<string> AllowedFields,
    bool HasAnomaly = false);

public sealed record ExperimentOverlayEdge(
    string ParentEntityGuid,
    string ChildEntityGuid,
    float ParentX,
    float ParentZ,
    float ChildX,
    float ChildZ,
    bool IsLockedHierarchy);

// Deterministic 2D top-down XZ protection and candidate-diff overlay projection (Avalonia-free).
public sealed record ExperimentProtectionOverlayModel(
    float MinX,
    float MaxX,
    float MinZ,
    float MaxZ,
    int LockedCount,
    int WritableCount,
    int ChangedCount,
    IReadOnlyList<ExperimentEntityOverlayMarker> Markers,
    IReadOnlyList<ExperimentOverlayEdge> Edges,
    int AnomalyCount = 0);

public sealed record ExperimentReviewActionResult(
    bool Ok,
    string Code,
    string Message,
    int? ActiveVersion = null,
    string? CandidateId = null,
    string? FieldPath = null,
    string? ConflictEntity = null);
